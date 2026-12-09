using Codale.Git;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Codale.App.ViewModels;

/// <summary>One uncommitted file of the workspace: its absolute path and git's diff of it.</summary>
/// <remarks>
/// Keyed by the absolute path: a workspace with linked folders holds several repositories, and two of
/// them can each have a <c>package.json</c> whose repository-relative paths are the same.
/// </remarks>
public sealed record WorkingTreeFile(string FullPath, FileDiff Diff)
{
    public int Added => Diff.Added;
    public int Removed => Diff.Removed;
    public bool IsNew => Diff.IsNew;
    public bool IsDeleted => Diff.IsDeleted;
}

/// <summary>
/// The review surface for what a session changed.
/// </summary>
/// <remarks>
/// Backed by <c>git diff</c> rather than by the agent's event stream. The events say
/// what the agent believes it did; git says what is actually on disk, which is what the
/// user is reviewing - and it stays correct when a tool call is missed, when the user
/// edits a file by hand, or when a change is reverted. Every repository of the workspace
/// is read (the project's and each linked folder's), so work in a linked folder counts too.
/// </remarks>
public sealed partial class DiffViewModel(Func<IReadOnlyList<(string Root, IGitRepository Repository)>> repositories, string fallbackRoot, IGitRepository fallback) : ObservableObject
{
    /// <summary>Every uncommitted file across the workspace's repositories.</summary>
    public RangeObservableCollection<WorkingTreeFile> Files { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary))]
    [NotifyPropertyChangedFor(nameof(HasChanges))]
    public partial int FileCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary))]
    public partial int AddedLines { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary))]
    public partial int RemovedLines { get; set; }

    [ObservableProperty]
    public partial WorkingTreeFile? Selected { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    public bool HasChanges => FileCount > 0;

    public string Summary => FileCount == 0
        ? "No uncommitted changes"
        : $"{FileCount} file{(FileCount == 1 ? "" : "s")} · +{AddedLines} −{RemovedLines}";

    [RelayCommand]
    public async Task RefreshAsync()
    {
        IsLoading = true;

        try
        {
            // Until Source Control has found the repositories, the project's own stands in.
            var sources = repositories();
            if (sources.Count == 0)
            {
                sources = [(fallbackRoot, fallback)];
            }

            var perRepository = await Task.WhenAll(sources.Select(async source =>
            {
                try
                {
                    var diffs = await source.Repository.GetWorkingTreeDiffAsync().ConfigureAwait(false);
                    return diffs.Select(diff => new WorkingTreeFile(FullPath(source.Root, diff.Path), diff)).ToList();
                }
                catch (Exception) when (sources.Count > 1)
                {
                    // One unreadable repository must not hide the others' changes.
                    return [];
                }
            })).ConfigureAwait(true);

            var files = perRepository.SelectMany(list => list).ToList();
            var previouslySelected = Selected?.FullPath;

            // A burst refresh usually re-reports the very same files; replacing the
            // collection then discards every realized row container for nothing.
            var unchanged = Files.Count == files.Count && Files.Zip(files, (oldRow, newRow) =>
                string.Equals(oldRow.FullPath, newRow.FullPath, StringComparison.OrdinalIgnoreCase) &&
                oldRow.Added == newRow.Added &&
                oldRow.Removed == newRow.Removed).All(same => same);

            if (!unchanged)
            {
                Files.ReplaceAll(files);
            }

            FileCount = files.Count;
            AddedLines = files.Sum(f => f.Added);
            RemovedLines = files.Sum(f => f.Removed);

            // Keep the user on the file they were reading across a refresh.
            Selected = Files.FirstOrDefault(f => string.Equals(f.FullPath, previouslySelected, StringComparison.OrdinalIgnoreCase)) ?? Files.FirstOrDefault();
        }
        catch (Exception)
        {
            // git missing, or the read timed out: the panel shows nothing rather than stale rows.
            Files.ReplaceAll([]);
            FileCount = 0;
        }
        finally
        {
            IsLoading = false;
        }
    }

    private static string FullPath(string root, string relative)
    {
        try
        {
            return Path.GetFullPath(Path.Combine(root, relative));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return relative;
        }
    }
}
