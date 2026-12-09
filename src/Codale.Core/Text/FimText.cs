namespace Codale.Core.Text;

/// <summary>Turns a completion model's raw output into the text the caret gets: the rest of a line, or a whole block.</summary>
public static class FimText
{
    private static readonly System.Buffers.SearchValues<char> Punctuation =
        System.Buffers.SearchValues.Create(")]}>;,.:'\"` ");

    /// <summary>
    /// The first line of <paramref name="raw"/>, without any part of it that is already written right after
    /// the caret: a model often re-emits the closing <c>);</c> it was shown in the suffix.
    /// </summary>
    /// <param name="prefix">The text before the caret: when its line already ends in whitespace (an indent, a space after
    /// <c>=</c>), the proposal's own leading whitespace would double it and is dropped.</param>
    public static string FirstLine(string raw, string suffix, string? prefix = null)
    {
        // A model asked to fill an empty line often opens with a line break; the proposal is the first line with text.
        var text = raw.Replace("\r\n", "\n").TrimStart('\n');
        var newline = text.IndexOf('\n');
        if (newline >= 0)
        {
            text = text[..newline];
        }

        text = text.TrimEnd();
        if (prefix is { Length: > 0 } && prefix[^1] is ' ' or '\t')
        {
            text = text.TrimStart(' ', '\t');
        }
        if (text.Trim().Length == 0)
        {
            return "";
        }

        // The rest of the caret's line, as it stands: whatever the proposal ends with that this starts with is a repeat.
        var after = suffix.Replace("\r\n", "\n");
        var end = after.IndexOf('\n');
        var restOfLine = (end >= 0 ? after[..end] : after).TrimEnd();
        if (restOfLine.Length > 0)
        {
            for (var length = Math.Min(text.Length, restOfLine.Length); length > 0; length--)
            {
                // A short overlap of letters is as likely chance ("a + b" before "b)") as a repeat;
                // closing punctuation ("));") never is.
                var overlap = restOfLine.AsSpan(0, length);
                if (string.CompareOrdinal(text, text.Length - length, restOfLine, 0, length) == 0 &&
                    (length >= 3 || !overlap.ContainsAnyExcept(Punctuation)))
                {
                    text = text[..^length].TrimEnd();
                    break;
                }
            }
        }

        return text.Trim().Length == 0 ? "" : text;
    }

    /// <summary>The marker that stands for the caret when code goes to a chat (instruct) model.</summary>
    public const string CursorMarker = "<CURSOR>";

    /// <summary>
    /// The code around the caret as one file with <see cref="CursorMarker"/> in its place, for an instruct model.
    /// Raw text, not JSON: a JSON string escapes quotes and brackets (<c>"</c>), and models copy the escapes back.
    /// </summary>
    public static string CursorDocument(string? fileName, string prefix, string suffix) =>
        $"File: {(string.IsNullOrWhiteSpace(fileName) ? "(unsaved)" : fileName.Replace('\\', '/'))}\n<code>\n{prefix}{CursorMarker}{suffix}\n</code>";

    /// <summary>
    /// The ghost text for a model's raw insertion at the caret, with no limit on its length.
    /// <list type="bullet">
    /// <item>With code after the caret on its line, only that line is finished (a block cannot go in mid-line).</item>
    /// <item>Otherwise (the end of a line, or an empty line) the whole block the model proposes is kept: the rest of the
    /// statement and every line after it, up to where it starts repeating the code that already follows the caret or
    /// closes a scope that the code after the caret already closes.</item>
    /// </list>
    /// Indentation the caret already has, a restatement of the caret's line and a repeat of the rest of the line are
    /// dropped. Empty when nothing is left.
    /// </summary>
    public static string Tidy(string raw, string prefix, string suffix)
    {
        var text = raw.Replace("\r\n", "\n").Replace(CursorMarker, "", StringComparison.Ordinal);
        prefix = prefix.Replace("\r\n", "\n");
        suffix = suffix.Replace("\r\n", "\n");
        var caretLine = prefix[(prefix.LastIndexOf('\n') + 1)..];
        var midLine = caretLine.Trim().Length > 0;
        var lineEnd = suffix.IndexOf('\n');
        var codeAfter = (lineEnd >= 0 ? suffix[..lineEnd] : suffix).Trim().Length > 0;

        if (codeAfter)
        {
            // A reply that starts on a new line says the caret's line is finished: its next line does not belong here.
            if (text.TrimStart(' ', '\t').StartsWith('\n'))
            {
                return "";
            }

            text = FirstLine(text, suffix, prefix);
            return midLine ? WithoutRestatedLine(caretLine, WithoutLeakedIndent(text)) : text;
        }

        var lines = text.Split('\n').Select(l => l.TrimEnd()).ToList();
        if (midLine)
        {
            // The first line continues the caret's line; an empty one means the block starts on the next line.
            var first = lines[0];
            if (first.Trim().Length > 0)
            {
                if (caretLine[^1] is ' ' or '\t')
                {
                    first = first.TrimStart(' ', '\t');
                }

                first = WithoutRestatedLine(caretLine, WithoutLeakedIndent(first));
            }

            lines[0] = first;
        }
        else
        {
            // On an empty line the proposal starts at its first line of code, and the caret already sits on the indent.
            while (lines.Count > 0 && lines[0].Trim().Length == 0)
            {
                lines.RemoveAt(0);
            }

            if (lines.Count > 0 && caretLine.Length > 0)
            {
                lines[0] = lines[0].TrimStart(' ', '\t');
            }
        }

        lines = WithoutFollowingCode(lines, prefix, suffix, firstLineContinues: midLine);
        while (lines.Count > 0 && lines[^1].Trim().Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var block = string.Join("\n", lines);
        return block.Trim().Length == 0 ? "" : block;
    }

    /// <summary>The caret's own indentation copied into the middle of a line ("(" + "        cards[j]").</summary>
    private static string WithoutLeakedIndent(string text) =>
        text.Length > 1 && char.IsWhiteSpace(text[0]) && char.IsWhiteSpace(text[1]) ? text.TrimStart(' ', '\t') : text;

    /// <summary>
    /// The proposal's lines up to where it runs into the code after the caret: a line that repeats one of the next
    /// statements below, or a closing brace that closes a scope the code below already closes.
    /// </summary>
    private static List<string> WithoutFollowingCode(List<string> lines, string prefix, string suffix, bool firstLineContinues)
    {
        // The lines of real code after the caret's line: a model that has finished the block goes on to write them.
        var following = suffix.Split('\n').Skip(1).Select(l => l.Trim()).Where(l => l.Length > 0).Take(8).ToList();
        var anchors = following.Take(2).Where(l => l.Any(char.IsLetterOrDigit)).ToHashSet(StringComparer.Ordinal);

        // Scopes opened before the caret whose closing brace is not in the code after it: the proposal may close those.
        var closable = Math.Max(0, BraceDelta(prefix) - UnmatchedClosers(suffix));
        var kept = new List<string>();
        var depth = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if ((i > 0 || !firstLineContinues) && anchors.Contains(line.Trim()))
            {
                break;
            }

            // Brace by brace, so "} else {" and "})" are cut only past the closer that overshoots.
            var (open, close, cut) = (0, 0, -1);
            foreach (var (c, at) in Braces(line))
            {
                if (c == '{')
                {
                    open++;
                }
                else if (depth + open - ++close < -closable)
                {
                    cut = at;
                    break;
                }
            }

            if (cut >= 0)
            {
                var head = line[..cut].TrimEnd();
                if (head.Trim().Length > 0)
                {
                    kept.Add(head);
                }

                return kept;
            }

            depth += open - close;
            kept.Add(line);
        }

        // An opening line the code below already starts with ("if (a)" + "\n{" before a "{" that is there): drop it.
        // Closing lines stay: whether they belong is the brace count's call above.
        for (var overlap = Math.Min(kept.Count - (firstLineContinues ? 1 : 0), following.Count); overlap > 0; overlap--)
        {
            var tail = kept.Skip(kept.Count - overlap).Select(l => l.Trim()).ToList();
            if (tail.SequenceEqual(following.Take(overlap), StringComparer.Ordinal) && !tail.Any(l => l.Contains('}')))
            {
                kept.RemoveRange(kept.Count - overlap, overlap);
                break;
            }
        }

        return kept;
    }

    /// <summary>Opening minus closing braces in code, outside strings, character literals and comments.</summary>
    private static int BraceDelta(string code) => Braces(code).Sum(b => b.Brace == '{' ? 1 : -1);

    /// <summary>Closing braces in <paramref name="code"/> that close a scope opened before it.</summary>
    private static int UnmatchedClosers(string code)
    {
        int depth = 0, unmatched = 0;
        foreach (var (c, _) in Braces(code))
        {
            if (c == '{')
            {
                depth++;
            }
            else if (depth > 0)
            {
                depth--;
            }
            else
            {
                unmatched++;
            }
        }

        return unmatched;
    }

    /// <summary>The braces of <paramref name="code"/> with their offsets, skipping strings, character literals and comments.</summary>
    private static IEnumerable<(char Brace, int At)> Braces(string code)
    {
        var results = new List<(char, int)>();
        for (var i = 0; i < code.Length; i++)
        {
            var c = code[i];
            if (c == '/' && i + 1 < code.Length && code[i + 1] == '/')
            {
                var end = code.IndexOf('\n', i);
                if (end < 0)
                {
                    break;
                }

                i = end;
            }
            else if (c == '/' && i + 1 < code.Length && code[i + 1] == '*')
            {
                var end = code.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    break;
                }

                i = end + 1;
            }
            else if (c is '"' or '\'' or '`')
            {
                // A literal ends at its closing quote on the same line (a template literal may span lines). A quote with
                // no partner there is no literal: an apostrophe in a comment, a Rust lifetime.
                var j = i + 1;
                while (j < code.Length && code[j] != c && (c == '`' || code[j] != '\n'))
                {
                    j += code[j] == '\\' ? 2 : 1;
                }

                if (j < code.Length && code[j] == c)
                {
                    i = j;
                }
            }
            else if (c is '{' or '}')
            {
                results.Add((c, i));
            }
        }

        return results;
    }

    /// <summary>
    /// Drops the start of <paramref name="completion"/> when it restates the end of the caret's line
    /// ("var j = " + "j = random.Next(i + 1);"): the longest overlap that is at least three characters and starts a token.
    /// </summary>
    private static string WithoutRestatedLine(string caretLine, string completion)
    {
        var line = caretLine.TrimStart();
        for (var length = Math.Min(line.Length, completion.Length); length >= 3; length--)
        {
            var start = line.Length - length;
            var startsToken = start == 0 || !IsWord(line[start - 1]) || !IsWord(line[start]);
            if (startsToken && string.CompareOrdinal(line, start, completion, 0, length) == 0)
            {
                var rest = completion[length..];
                return rest.Trim().Length == 0 ? "" : rest;
            }
        }

        return completion;

        static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_';
    }

    /// <summary>
    /// True when <paramref name="completion"/> reads as a chat reply rather than code: an instruct model sometimes
    /// answers the caret with "It looks like you're...". Such text is never shown as a completion.
    /// </summary>
    public static bool LooksLikeProse(string completion)
    {
        var text = completion.Trim();
        if (text.Length == 0)
        {
            return false;
        }

        string[] markers = ["it looks like", "you're", "you are", "i'll", "i can", "here's", "here is", "let me", "sure,", "this is", "i notice", "based on", "<think>", "```"];
        if (markers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 6 && (text.EndsWith(':') || text.Contains(". ", StringComparison.Ordinal) || text.EndsWith('.'));
    }

    /// <summary>
    /// <paramref name="text"/> cut to at most <paramref name="maxChars"/> from its end (or start, with
    /// <paramref name="fromEnd"/> false), at a line boundary where one is near, so the model never sees
    /// half a line it cannot place.
    /// </summary>
    public static string Clip(string text, int maxChars, bool fromEnd)
    {
        if (text.Length <= maxChars)
        {
            return text;
        }

        if (fromEnd)
        {
            var cut = text.IndexOf('\n', text.Length - maxChars);
            return cut < 0 ? text[^maxChars..] : text[(cut + 1)..];
        }

        var last = text.LastIndexOf('\n', maxChars - 1);
        return last <= 0 ? text[..maxChars] : text[..last];
    }
}