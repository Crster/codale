namespace Codale.Core.Features;

/// <summary>
/// Word-based relevance of short documents (saved notes, earlier chat turns) to a prompt. A term counts for more the
/// fewer documents contain it, and for more again in a document's subject (a note's title and tags, a turn's request) than
/// in its body. A document is returned only when it answers enough of what the prompt asks: a single shared common word
/// is not enough, so an unrelated prompt returns nothing rather than the nearest noise.
/// </summary>
public static class TermRelevance
{
    /// <summary>A document to rank: its subject and body as stems (see <see cref="Stems"/>).</summary>
    public sealed record Candidate<T>(T Item, IReadOnlySet<string> Subject, IReadOnlySet<string> Body)
    {
        /// <summary>The whole query appears in the document verbatim: relevant whatever the term counts say.</summary>
        public bool Phrase { get; init; }

        /// <summary>A multiplier on the score, such as a small nudge for recency; 1 leaves the score alone.</summary>
        public double Boost { get; init; } = 1;
    }

    /// <summary>A document that cleared the bar, with the query terms it matched in query order.</summary>
    public sealed record Ranked<T>(T Item, double Score, IReadOnlyList<string> Matched);

    private const double SubjectWeight = 1.5;
    /// <summary>Coverage is measured against the strongest few terms, so a long prompt is not penalised for its length.</summary>
    private const int CoverageTerms = 8;
    /// <summary>The share of the prompt's strongest term weight any result must match.</summary>
    private const double MinCoverage = 0.25;
    /// <summary>The share a result with no term in its subject must match: body words alone need to say more.</summary>
    private const double BodyOnlyCoverage = 0.5;
    /// <summary>Results scoring below this share of the best are dropped as loosely related.</summary>
    private const double MinShareOfTop = 0.5;

    /// <summary>The stems of <paramref name="text"/> as documents are matched on: tokens and identifier parts, stop words dropped.</summary>
    public static HashSet<string> Stems(string text) =>
        [.. SearchText.Tokens(text).Where(t => t.Length >= 2 && !SearchText.IsStopWord(t)).Select(SearchText.Stem)];

    /// <summary>
    /// Whether a query stem and a document stem name the same word: equal, or the shorter (four letters or more) begins
    /// the longer and differs by at most three letters, so "cach" meets "cache" and "sett" meets "setting" while
    /// "context" stays apart from "control" and "data" from "database".
    /// </summary>
    public static bool Matches(string term, string word)
    {
        if (string.Equals(term, word, StringComparison.Ordinal)) return true;
        var (shorter, longer) = term.Length <= word.Length ? (term, word) : (word, term);
        return shorter.Length >= 4 && longer.Length - shorter.Length <= 3 && shorter.All(char.IsLetter)
            && longer.StartsWith(shorter, StringComparison.Ordinal);
    }

    private static bool Contains(IReadOnlySet<string> words, string term) =>
        words.Contains(term) || words.Any(word => Matches(term, word));

    /// <summary>
    /// The candidates relevant to <paramref name="terms"/> (stemmed query terms), best first, at most <paramref name="limit"/>;
    /// empty when none clears the bar. Ties keep the candidates' order.
    /// </summary>
    public static IReadOnlyList<Ranked<T>> Rank<T>(IReadOnlyList<string> terms, IReadOnlyList<Candidate<T>> candidates, int limit)
    {
        var query = terms.Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        if (query.Length == 0 || candidates.Count == 0 || limit <= 0) return [];

        // Where each term occurs in each candidate: 0 not at all, 1 in the body, 2 in the subject. A word that runs the
        // session ("commit", "continue") names a note's subject only in its title or tags, never in passing.
        var hits = candidates.Select(c => query.Select(t =>
            Contains(c.Subject, t) ? 2 : !SearchText.IsWorkflowWord(t) && Contains(c.Body, t) ? 1 : 0).ToArray()).ToArray();
        var n = candidates.Count;
        var idf = new double[query.Length];
        for (var i = 0; i < query.Length; i++)
        {
            var df = hits.Count(h => h[i] > 0);
            idf[i] = Math.Log(1 + (n - df + 0.5) / (df + 0.5));
        }

        // A term no candidate contains cannot tell candidates apart; coverage is measured over the terms some candidate has.
        var answerable = Enumerable.Range(0, query.Length).Where(i => hits.Any(h => h[i] > 0)).Select(i => idf[i])
            .OrderDescending().ToArray();
        if (answerable.Length == 0) return [];
        var reach = answerable.Take(CoverageTerms).Sum();
        var median = answerable.Length % 2 == 1
            ? answerable[answerable.Length / 2]
            : (answerable[answerable.Length / 2 - 1] + answerable[answerable.Length / 2]) / 2;

        var scored = new List<(int Order, Ranked<T> Result)>();
        for (var c = 0; c < candidates.Count; c++)
        {
            var hit = hits[c];
            var matched = Enumerable.Range(0, query.Length).Where(i => hit[i] > 0).ToArray();
            if (matched.Length == 0) continue;
            var inSubject = matched.Where(i => hit[i] == 2).ToArray();
            var coverage = matched.Sum(i => idf[i]) / reach;
            var relevant = candidates[c].Phrase || (coverage >= MinCoverage && (query.Length == 1 || (inSubject.Length > 0
                // A subject match needs a second term, or one rarer than the prompt's typical term.
                ? matched.Length >= 2 || idf[inSubject[0]] >= median
                // Body words alone must be several and cover much of the prompt.
                : matched.Length >= 2 && coverage >= BodyOnlyCoverage)));
            // One session word ("mode" in "continue in full permission mode") does not make "Auto mode" the subject.
            if (relevant && !candidates[c].Phrase && query.Length > 1 && matched.Length < 2
                && matched.All(i => SearchText.IsWorkflowWord(query[i]))) relevant = false;
            if (!relevant) continue;
            var score = matched.Sum(i => idf[i] * (hit[i] == 2 ? SubjectWeight : 1));
            if (candidates[c].Phrase) score += reach * 0.5;
            scored.Add((c, new Ranked<T>(candidates[c].Item, score * candidates[c].Boost, [.. matched.Select(i => query[i])])));
        }

        if (scored.Count == 0) return [];
        var top = scored.Max(s => s.Result.Score);
        return [.. scored.Where(s => s.Result.Score >= top * MinShareOfTop)
            .OrderByDescending(s => s.Result.Score).ThenBy(s => s.Order).Take(limit).Select(s => s.Result)];
    }
}
