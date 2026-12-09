using System.Diagnostics;

using Codale.App.Services;
using Codale.Search;
using Codale.Search.Engine;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Microsoft.UI.Dispatching;

namespace Codale.App.ViewModels;

/// <summary>
/// One code slice of a result. A wrapper rather than binding <see cref="DiscoveredRange"/>
/// directly: records with init-only collections trip the XAML type-info generator (see
/// PreviewLine), and x:DataType cannot name a nested class.
/// </summary>
public sealed class SearchRangeItem
{
    public SyntaxSelection Syntax { get; init; } = null!;
    public string Code { get; init; } = "";

    /// <summary>Line numbers down the gutter, one per code line.</summary>
    public string Gutter { get; init; } = "";

    /// <summary>Search keywords, newline separated, for KeywordHighlight.</summary>
    public string Terms { get; init; } = "";

    /// <summary>0-based indexes of the matched lines within <see cref="Code"/>, comma separated.</summary>
    public string MatchLines { get; init; } = "";

    public string FilePath { get; init; } = "";

    /// <summary>What this slice highlights in the editor: its matched lines, or the whole slice.</summary>
    public LineSpan Span { get; init; } = new(1, 1);

    /// <summary>Exact matching rows, excluding the context between separated matches.</summary>
    public IReadOnlyList<LineSpan> MatchSpans { get; init; } = [];
}

/// <summary>A result the editor should open, with the spans it should highlight - current one first.</summary>
public sealed record SearchOpenRequest(string FilePath, IReadOnlyList<LineSpan> Spans, int Current = 0, string Terms = "", string Reason = "");

/// <summary>One discovered file: its path and the slices that matched.</summary>
public sealed class SearchFileItem
{
    public string FilePath { get; init; } = "";

    public string RelativePath { get; init; } = "";

    /// <summary>The file's name, shown first and bold in the result header.</summary>
    public string FileName => System.IO.Path.GetFileName(RelativePath.Replace('\\', '/').TrimEnd('/')) is { Length: > 0 } name ? name : RelativePath;

    /// <summary>The folder it sits in, shown dimmed after the name; "" at the root.</summary>
    public string Folder
    {
        get
        {
            var path = RelativePath.Replace('\\', '/').TrimEnd('/');
            var slash = path.LastIndexOf('/');
            return slash > 0 ? path[..slash] : "";
        }
    }

    /// <summary>"4 matches", or "" for a file found by its name.</summary>
    public string Detail { get; init; } = "";

    public IReadOnlyList<SearchRangeItem> Ranges { get; init; } = [];

    /// <summary>What this item was built from, so a later progress tick with the same file and terms can keep it.</summary>
    internal DiscoveredFile? Source { get; init; }

    internal string Terms { get; init; } = "";

    public SearchOpenRequest OpenRequest(SearchRangeItem? at = null)
    {
        var current = 0;
        if (at is not null)
        {
            for (var i = 0; i < Ranges.Count; i++)
            {
                if (ReferenceEquals(Ranges[i], at))
                {
                    current = Ranges.Take(i).Sum(r => r.MatchSpans.Count > 0 ? r.MatchSpans.Count : 1);
                    break;
                }
            }
        }

        return new(FilePath, [.. Ranges.SelectMany(r => r.MatchSpans.Count > 0 ? r.MatchSpans : [r.Span])], current, Terms, Source?.Reason ?? "");
    }

    /// <summary>True when <paramref name="file"/> would build the very item this is.</summary>
    internal bool IsSameAs(DiscoveredFile file, string terms)
    {
        if (Source is not { } source || Terms != terms || source.FilePath != file.FilePath ||
            source.Reason != file.Reason || source.MatchCount != file.MatchCount || source.Ranges.Count != file.Ranges.Count)
        {
            return false;
        }

        for (var i = 0; i < source.Ranges.Count; i++)
        {
            if (source.Ranges[i].StartLine != file.Ranges[i].StartLine ||
                source.Ranges[i].EndLine != file.Ranges[i].EndLine ||
                source.Ranges[i].Code != file.Ranges[i].Code ||
                !source.Ranges[i].MatchLines.SequenceEqual(file.Ranges[i].MatchLines))
            {
                return false;
            }
        }

        return true;
    }

    public static SearchFileItem From(DiscoveredFile file, string terms, SyntaxSelection syntax) => new()
    {
        Source = file,
        Terms = terms,
        FilePath = file.FilePath,
        RelativePath = file.RelativePath.Replace('\\', '/'),
        // A related file is listed for what it is to the matches, not for a count.
        Detail = file.Reason.Length > 0 ? file.Reason : file.MatchCount switch
        {
            0 => "",
            1 => "1 match",
            var n => $"{n} matches",
        },
        Ranges = [.. file.Ranges.Select(r => new SearchRangeItem
        {
            Syntax = syntax,
            Code = r.Code,
            Gutter = string.Join("\n", Enumerable.Range(r.StartLine, r.EndLine - r.StartLine + 1)),
            Terms = terms,
            MatchLines = string.Join(",", r.MatchLines.Select(n => n - r.StartLine)),
            FilePath = file.FilePath,
            MatchSpans = [.. r.MatchLines.Select(n => new LineSpan(n, n))],

            // The matched lines, not the context padding around them.
            Span = r.MatchLines.Count > 0
                ? new LineSpan(r.MatchLines.Min(), r.MatchLines.Max())
                : new LineSpan(r.StartLine, r.EndLine),
        })],
    };
}

/// <summary>
/// Code discovery, driven from the title bar box. Keywords search the source index
/// directly. <see cref="SourceExplorer"/> ranks the project's source index.
/// </summary>
public sealed partial class SearchViewModel : ObservableObject
{
    private readonly SourceIndex _index;
    private readonly SyntaxSelection _syntax;
    private readonly ProjectKnowledgeIndex? _knowledge;
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();

    private CancellationTokenSource? _inFlight;

    private readonly string _projectPath;

    private readonly SmartExperienceHost _smart;

    public SearchViewModel(string projectPath, SmartExperienceHost smart, SyntaxSelection syntax, ProjectKnowledgeIndex? knowledge = null)
    {
        _knowledge = knowledge;
        _smart = smart;
        _syntax = syntax;
        _projectPath = projectPath;

        _index = SourceIndex.For(projectPath);
        if (knowledge is null || !knowledge.HasSavedIndex(projectPath)) _index.Warm();
    }

    /// <summary>The workspace's linked folders; each is searched with its own source index beside the project.</summary>
    public Func<IReadOnlyList<string>>? LinkedRoots { get; init; }

    private readonly Dictionary<string, SourceIndex> _linkedIndexes = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<SourceIndex> LinkedIndexes()
    {
        var list = new List<SourceIndex>();
        foreach (var root in LinkedRoots?.Invoke() ?? [])
        {
            if (!_linkedIndexes.TryGetValue(root, out var index))
            {
                index = SourceIndex.For(root);
                index.Warm();
                _linkedIndexes[root] = index;
            }

            list.Add(index);
        }

        return list;
    }

    /// <summary>
    /// A keyword search of each linked folder (no model, no semantic index: those cover the project),
    /// run beside the project's search. A folder that fails to search adds nothing.
    /// </summary>
    private static async Task<IReadOnlyList<DiscoveryResult>> SearchLinkedAsync(IReadOnlyList<SourceIndex> indexes, string query, CancellationToken ct)
    {
        var runs = indexes.Select(async index =>
        {
            try
            {
                return await new SourceExplorer(index, null) { ExactKeywordFirst = true, MaxRankedResults = 6 }.RunAsync(query, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return null;
            }
        });

        return [.. (await Task.WhenAll(runs).ConfigureAwait(false)).OfType<DiscoveryResult>()];
    }

    /// <summary>The project's result with the linked folders' files after its own.</summary>
    private static DiscoveryResult WithLinked(DiscoveryResult primary, IReadOnlyList<DiscoveryResult> linked) =>
        linked.Count == 0
            ? primary
            : primary with
            {
                Files = [.. primary.Files, .. linked.SelectMany(result => result.Files)
                    .Where(file => !primary.Files.Any(own => string.Equals(own.FilePath, file.FilePath, StringComparison.OrdinalIgnoreCase)))],
                Keywords = [.. primary.Keywords.Concat(linked.SelectMany(result => result.Keywords)).Distinct(StringComparer.OrdinalIgnoreCase)],
            };

    public RangeObservableCollection<SearchFileItem> Files { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQuery))]
    public partial string Query { get; set; } = "";

    public bool HasQuery => !string.IsNullOrWhiteSpace(Query);

    [ObservableProperty]
    public partial bool IsSearching { get; set; }

    /// <summary>"Searching…" while running; "3 files · 1.8s" after.</summary>
    [ObservableProperty]
    public partial string? Status { get; set; }

    [ObservableProperty]
    public partial bool HasFiles { get; set; }

    [RelayCommand]
    private Task RunAsync() => RunSearchAsync();

    private async Task RunSearchAsync(ReferenceQuery? reference = null)
    {
        var previous = _inFlight;
        var cts = new CancellationTokenSource();
        _inFlight = cts;
        var query = Query;
        var clock = Stopwatch.StartNew();

        try
        {
            if (previous is not null) await previous.CancelAsync();
            if (_inFlight != cts || cts.IsCancellationRequested) return;
            Files.ReplaceAll([]);
            HasFiles = false;
            Status = null;
            if (string.IsNullOrWhiteSpace(query)) return;
            IsSearching = true;
            Status = "Searching…";

            if (reference is not null)
            {
                var result = await new ReferenceSearch(_index, _knowledge).RunAsync(reference, cts.Token);
                if (_inFlight != cts || cts.IsCancellationRequested) return;
                Show(result);
                var locations = result.Files.Sum(f => f.MatchCount);
                Status = locations switch
                {
                    0 => "Nothing found",
                    1 => "1 location",
                    _ => $"{locations} locations",
                };
                return;
            }

            var wantsEditLocation = SearchQueryIntent.WantsEditLocation(query);
            var naturalLanguage = SearchQueryIntent.IsNaturalLanguage(query);
            ISearchModel? model = _smart.Settings.SmartFeatureEnabled("keywords")
                ? new SmartHelperModel(_projectPath, "keywords", TimeSpan.FromSeconds(20), _smart) : null;
            var discovery = new SourceExplorer(_index, model)
            {
                Knowledge = _knowledge,
                UseSemanticSearch = true,
                // Short code or a name typed as-is is ranked by keyword likeness in chain order over the
                // source and semantic indexes; anything else fuses their rankings by reciprocal rank.
                ExactKeywordFirst = true,
                FuseSemanticRanks = true,
                MaxRankedResults = 12,
                MaxRelated = naturalLanguage ? 4 : 0,
            };
            discovery.Progress += (_, result) => _dispatcher.TryEnqueue(() =>
            {
                if (_inFlight == cts)
                {
                    if (!IsSearching || cts.IsCancellationRequested) return;
                    Show(result);
                    Status = result.Round == 0 ? "Searching…" : $"Refining · round {result.Round}…";
                }
            });

            var linked = SearchLinkedAsync(LinkedIndexes(), query, cts.Token);
            var final = WithLinked(await discovery.RunAsync(query, cts.Token), await linked);
            if (_inFlight != cts || cts.IsCancellationRequested) return;
            Show(final);

            var count = final.Files.Count;
            var exact = final.IsExact;
            Status = (count switch
            {
                0 => "Nothing found",
                1 => "1 file",
                _ => $"{count} files",
            }) +
                     $" · {clock.Elapsed.TotalSeconds:0.0}s" +
                     (exact ? " · exact match" : model is null ? " · local search" : "") +
                     (wantsEditLocation && count > 0 && !final.Files.Any(f => f.Confirmed)
                         ? " · edit location not confirmed" : "");
        }
        catch (OperationCanceledException)
        {
            if (_inFlight == cts) Status = "Stopped.";
        }
        catch (Exception ex)
        {
            if (_inFlight == cts) Status = $"Search failed: {ex.Message}";
        }
        finally
        {
            if (_inFlight == cts)
            {
                IsSearching = false;
                _inFlight = null;
            }

            cts.Dispose();
        }
    }

    public void FindReferences(ReferenceQuery reference)
    {
        Query = reference.Text;
        _ = RunSearchAsync(reference);
    }

    [RelayCommand]
    private async Task StopAsync()
    {
        if (_inFlight is { } running)
        {
            await running.CancelAsync();
        }
    }

    /// <summary>
    /// Shows a result. Progress ticks arrive in bursts and mostly repeat files already
    /// listed, so those keep their items (and the list its scroll and selection); only a
    /// real change swaps the list, in one notification.
    /// </summary>
    private void Show(DiscoveryResult result)
    {
        var current = Files.ToLookup(item => item.FilePath, StringComparer.OrdinalIgnoreCase);

        var items = new List<SearchFileItem>(result.Files.Count);
        foreach (var file in result.Files)
        {
            var terms = string.Join("\n", file.Keywords.Count > 0 ? file.Keywords : result.Keywords);
            items.Add(current[file.FilePath].FirstOrDefault(item => item.IsSameAs(file, terms))
                ?? SearchFileItem.From(file, terms, _syntax));
        }

        if (items.Count != Files.Count || !items.SequenceEqual(Files))
        {
            Files.ReplaceAll(items);
        }

        HasFiles = Files.Count > 0;
    }

}
