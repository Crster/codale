using Codale.Git;

using CommunityToolkit.Mvvm.ComponentModel;

namespace Codale.App.ViewModels;

/// <summary>
/// The centre-panel diff tab: one file's uncommitted diff, or every file a commit
/// changed, with a file picker when there is more than one.
/// </summary>
/// <remarks>
/// One tab serves every diff request - each click replaces its contents - so reviewing
/// a working tree of thirty agent-touched files does not bury the tab strip.
/// </remarks>
public sealed partial class DiffViewerViewModel(Func<string> activeRepositoryPath, Func<string, IGitRepository> repositoryAt) : ObservableObject
{
    /// <summary>A viewer that always reads one repository.</summary>
    public DiffViewerViewModel(IGitRepository repository)
        : this(() => "", _ => repository)
    {
    }

    /// <summary>
    /// The folder of the repository the shown git diff came from. A workspace with linked folders holds
    /// several repositories, and a relative path in the diff is only meaningful against its own.
    /// </summary>
    public string? RepositoryPath { get; private set; }

    /// <summary>The repository at <paramref name="folder"/>, or the one the Source Control panel shows.</summary>
    private IGitRepository RepositoryFor(string? folder)
    {
        RepositoryPath = string.IsNullOrEmpty(folder) ? activeRepositoryPath() : folder;
        return repositoryAt(RepositoryPath);
    }

    public RangeObservableCollection<FileDiff> Files { get; } = [];

    [ObservableProperty]
    public partial FileDiff? Selected { get; set; }

    [ObservableProperty]
    public partial string Title { get; set; } = "Diff";

    /// <summary>Where the diff came from: the path, or the commit's sha and author.</summary>
    [ObservableProperty]
    public partial string? Subtitle { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    /// <summary>True when the left file has a copy on disk the editor can open.</summary>
    [ObservableProperty]
    public partial bool CanOpenFile { get; set; }

    [ObservableProperty]
    public partial string? Error { get; set; }

    /// <summary>Summarises the shown selection: "+12 −3", or "binary".</summary>
    public string Stat => Selected?.Stat ?? "";

    /// <summary>The commit behind the diff; null for a file or session diff.</summary>
    [ObservableProperty]
    public partial GitCommit? Commit { get; set; }

    public bool IsCommit => Commit is not null;

    public bool IsNotCommit => Commit is null;

    public string CommitDate => Commit is { } c ? c.Date.ToString("yyyy-MM-dd HH:mm") : "";

    /// <summary>Every file together: "23 files", with the line totals beside it.</summary>
    public string FilesSummary => Files.Count == 1 ? "1 file" : $"{Files.Count} files";

    public string TotalAddedText => $"+{Files.Sum(f => f.Added)}";

    public string TotalRemovedText => $"−{Files.Sum(f => f.Removed)}";

    partial void OnCommitChanged(GitCommit? value)
    {
        OnPropertyChanged(nameof(IsCommit));
        OnPropertyChanged(nameof(IsNotCommit));
        OnPropertyChanged(nameof(CommitDate));
    }

    private void RaiseTotals()
    {
        OnPropertyChanged(nameof(Stat));
        OnPropertyChanged(nameof(FilesSummary));
        OnPropertyChanged(nameof(TotalAddedText));
        OnPropertyChanged(nameof(TotalRemovedText));
    }

    /// <summary>Loads one file's uncommitted diff - everything not yet committed for it.</summary>
    /// <remarks><paramref name="repositoryPath"/> names the repository's folder; null means the one Source Control shows.</remarks>
    public async Task LoadFileAsync(string path, bool existsOnDisk, string? repositoryPath = null)
    {
        Commit = null;
        Title = Path.GetFileName(path);
        Subtitle = path;
        CanOpenFile = existsOnDisk;

        var repository = RepositoryFor(repositoryPath);
        await LoadAsync(async () => await repository.GetFileDiffAsync(path)).ConfigureAwait(true);
    }

    /// <summary>Loads every file a commit changed, first one selected.</summary>
    public async Task LoadCommitAsync(GitCommit commit, string? repositoryPath = null)
    {
        Commit = commit;
        Title = commit.Subject;
        Subtitle = $"{commit.ShortSha} · {commit.Author} · {commit.Date:yyyy-MM-dd HH:mm}";
        CanOpenFile = false;

        var repository = RepositoryFor(repositoryPath);
        await LoadAsync(async () => await repository.GetCommitDiffAsync(commit.Sha)).ConfigureAwait(true);
    }

    /// <summary>
    /// Shows diffs that did not come from git - one agent edit, or a file's whole
    /// session of changes - in the same tab the git views use.
    /// </summary>
    public void LoadDiffs(string title, string? subtitle, IReadOnlyList<FileDiff> diffs, bool canOpenFile)
    {
        Commit = null;
        Title = title;
        Subtitle = subtitle;
        CanOpenFile = canOpenFile;
        RepositoryPath = null;
        Error = null;
        IsLoading = false;

        Files.ReplaceAll(diffs);
        Selected = Files.FirstOrDefault();
        RaiseTotals();
    }

    private async Task LoadAsync(Func<Task<IReadOnlyList<FileDiff>>> load)
    {
        IsLoading = true;
        Error = null;

        try
        {
            var diffs = await load().ConfigureAwait(true);

            Files.ReplaceAll(diffs);
            Selected = Files.FirstOrDefault();
        }
        catch (Exception ex)
        {
            Files.ReplaceAll([]);
            Selected = null;
            Error = ex.Message;
        }
        finally
        {
            IsLoading = false;
            RaiseTotals();
        }
    }

    /// <summary>The selected file's hunks as one flat, virtualizable row list.</summary>
    [ObservableProperty]
    public partial DiffRowList Rows { get; set; } = DiffRowList.Empty;

    partial void OnSelectedChanged(FileDiff? value)
    {
        Rows = value is null ? DiffRowList.Empty : new DiffRowList(value.Hunks);
        OnPropertyChanged(nameof(Stat));
    }
}