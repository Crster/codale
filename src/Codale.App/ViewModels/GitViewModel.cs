using System.Collections.ObjectModel;
using System.Text;

using Codale.App.Services;
using Codale.Git;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Microsoft.UI.Dispatching;

namespace Codale.App.ViewModels;

/// <summary>
/// Branches, working-tree changes and the history graph for the left panel, plus the
/// everyday writes on top of them: staging, committing and switching branch.
/// </summary>
/// <remarks>
/// Refreshed on a timer and after every agent turn: the whole point of the panel is to
/// show what the agent just did to the working tree, and git is the authority on that
/// even when the event stream misses something. Write operations refresh immediately
/// rather than waiting for the next tick, and raise <see cref="WorkingTreeChanged"/> so
/// the rest of the workspace (the diff panel, the file tree colours) follows git's new
/// state.
/// </remarks>
public sealed partial class GitViewModel : ObservableObject, IDisposable
{
    private readonly string _projectPath;

    /// <summary>The repository the panel shows and writes to; the switcher changes it.</summary>
    private IGitRepository _repository;
    private readonly IGitRepositoryFactory _repositories;
    private readonly WorkspaceFolders? _folders;

    /// <summary>One repository object per folder: each caches its own root.</summary>
    private readonly Dictionary<string, IGitRepository> _repositoryCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Set when the workspace's folders changed, so the next refresh looks for repositories again.</summary>
    private bool _repositoriesStale = true;
    private int _refreshesSinceDiscovery;
    private readonly SmartExperienceHost _smart;
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private readonly DispatcherQueueTimer _timer;
    private readonly SemaphoreSlim _refreshing = new(1, 1);

    /// <summary>Fingerprint of the snapshot currently applied; null until one is.</summary>
    private int? _lastFingerprint;
    private CancellationTokenSource? _smartCommit;
    private long _messageRevision;
    partial void OnCommitMessageChanged(string value) => _messageRevision++;

    [ObservableProperty]
    public partial bool IsGeneratingCommitMessage { get; set; }

    [RelayCommand]
    private async Task GenerateCommitMessageAsync()
    {
        if (IsGeneratingCommitMessage || IsBusy) return;
        if (_smart.Instance.Status.State != Codale.Smart.SmartState.Ready || !_smart.Settings.SmartFeatureEnabled("commit"))
        { ActionError = "Choose a General model in Settings > Smart Features before generating a commit message."; return; }
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        _smartCommit = cancel;
        IsGeneratingCommitMessage = true;
        ActionError = null;
        var revision = _messageRevision;
        try
        {
            var snapshot = await _repository.GetStagedDiffAsync(cancel.Token);
            if (string.IsNullOrWhiteSpace(snapshot.Diff)) { ActionError = "Stage changes before generating a commit message."; return; }
            var result = await _smart.Instance.CommitMessageAsync(new(_projectPath, ActiveRepositoryPath, "commit"), cancel.Token);
            var message = result?.Value;
            if (string.IsNullOrWhiteSpace(message)) { ActionError = "Could not generate a commit message. Try again."; return; }
            var current = await _repository.GetStagedDiffAsync(cancel.Token);
            if (revision != _messageRevision || current.TreeId != snapshot.TreeId)
            { ActionError = "The message or staged changes changed during generation. Generate again."; return; }
            if (_smart.Settings.SmartFeatureEnabled("commit")) CommitMessage = message;
        }
        catch (OperationCanceledException) { ActionError = "Commit-message generation timed out or was cancelled."; }
        catch (Exception ex) { ActionError = $"Commit-message generation failed: {ex.Message}"; }
        finally { _smartCommit = null; IsGeneratingCommitMessage = false; }
    }

    public GitViewModel(string projectPath, IGitRepositoryFactory repositories, SmartExperienceHost smart, WorkspaceFolders? folders = null)
    {
        _projectPath = projectPath;
        _repositories = repositories;
        _smart = smart;
        _folders = folders;
        _repository = RepositoryAt(projectPath);
        ActiveRepositoryPath = projectPath;

        _timer = _dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(_smart.Settings.GitPollSeconds);
        _timer.Tick += (_, _) => _ = RefreshAsyncSafe();

        folders?.Changed += (_, _) =>
        {
            _repositoriesStale = true;
            _dispatcher.TryEnqueue(() => _ = RefreshAsyncSafe());
        };
    }

    /// <summary>
    /// Every repository of the workspace: the project's, each linked folder's, and those one level
    /// inside a root that is not a repository itself. The switcher above the panel lists them.
    /// </summary>
    public ObservableCollection<GitRepositoryItem> Repositories { get; } = [];

    /// <summary>True when the workspace holds more than one repository, so the switcher shows.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveRepositoryLabel))]
    public partial bool HasMultipleRepositories { get; set; }

    /// <summary>The repository the panel shows; picking another one in the switcher moves every list and action to it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveRepositoryLabel))]
    public partial GitRepositoryItem? ActiveRepository { get; set; }

    /// <summary>"app:" before the status bar's branch when the workspace has several repositories; null otherwise.</summary>
    public string? ActiveRepositoryLabel => HasMultipleRepositories && ActiveRepository is { } active ? active.Label + ":" : null;

    /// <summary>The folder of the repository the panel shows; the project folder until another is picked.</summary>
    public string ActiveRepositoryPath { get; private set; }

    partial void OnActiveRepositoryChanged(GitRepositoryItem? oldValue, GitRepositoryItem? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsActive = false;
        }

        if (newValue is null)
        {
            return;
        }

        newValue.IsActive = true;
        if (string.Equals(newValue.Directory, ActiveRepositoryPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        ActiveRepositoryPath = newValue.Directory;
        _repository = RepositoryAt(newValue.Directory);
        _lastFingerprint = null;
        CommitMessage = "";
        ActionError = null;
        SelectedChange = null;
        Stashes.Clear();
        _ = SwitchedAsync();
    }

    private async Task SwitchedAsync()
    {
        try
        {
            await RefreshCoreAsync(waitForRunning: true).ConfigureAwait(true);
            ActiveRepositoryChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Raised after the switcher moved the panel to another repository and it has been read.</summary>
    public event EventHandler? ActiveRepositoryChanged;

    /// <summary>The repository object for a folder, made once and kept: it caches where its root is.</summary>
    public IGitRepository RepositoryAt(string directory)
    {
        lock (_repositoryCache)
        {
            if (!_repositoryCache.TryGetValue(directory, out var repository))
            {
                repository = _repositories.Create(directory);
                _repositoryCache[directory] = repository;
            }

            return repository;
        }
    }

    /// <summary>The known repository whose root holds <paramref name="fullPath"/>, the innermost one; null when none does.</summary>
    public GitRepositoryItem? RepositoryFor(string fullPath) =>
        Repositories
            .Where(item => item.Root is { } root && Codale.Core.Projects.ProjectPaths.IsInside(root, fullPath))
            .OrderByDescending(item => item.Root!.Length)
            .FirstOrDefault();

    /// <summary>Every repository found, with its root: the diff and change tracking read each one.</summary>
    public IReadOnlyList<(string Root, IGitRepository Repository)> KnownRepositories() => _known;

    /// <summary>The list <see cref="KnownRepositories"/> returns, replaced whole so other threads can read it.</summary>
    private volatile IReadOnlyList<(string Root, IGitRepository Repository)> _known = [];

    /// <summary>Working-tree changes not yet staged (untracked files included).</summary>
    public RangeObservableCollection<GitFileStatus> Changes { get; } = [];

    /// <summary>Entries with something in the index, ready for the next commit.</summary>
    public RangeObservableCollection<GitFileStatus> StagedChanges { get; } = [];

    public RangeObservableCollection<GitCommit> Log { get; } = [];

    public RangeObservableCollection<GitBranch> Branches { get; } = [];

    /// <summary>
    /// Raised on the UI thread after every refresh, carrying the fresh snapshot. The
    /// file tree listens to colour itself; the panel's own collections are updated
    /// before this fires.
    /// </summary>
    public event EventHandler<GitSnapshot>? SnapshotRefreshed;

    /// <summary>Snapshots of the repositories in the project's sub folders; empty when the project is itself one.</summary>
    public event EventHandler<IReadOnlyList<GitSnapshot>>? NestedSnapshotsRefreshed;

    /// <summary>
    /// Raised after a write (stage, commit, checkout...) actually changed the repository.
    /// The workspace refreshes the diff panel from it; the panel's own refresh happens
    /// before this fires.
    /// </summary>
    public event EventHandler? WorkingTreeChanged;

    [ObservableProperty]
    public partial bool IsRepository { get; set; }

    /// <summary>Absolute repository root; change paths are relative to it, so a diff tab needs it to open files.</summary>
    [ObservableProperty]
    public partial string? RepositoryRoot { get; set; }

    [ObservableProperty]
    public partial string BranchName { get; set; } = "";

    [ObservableProperty]
    public partial string? TrackingSummary { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChangeSummary))]
    public partial int ChangeCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusSummary))]
    [NotifyPropertyChangedFor(nameof(StatusDetail))]
    [NotifyPropertyChangedFor(nameof(CreatedCount))]
    public partial int AddedCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusSummary))]
    [NotifyPropertyChangedFor(nameof(StatusDetail))]
    public partial int ModifiedCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusSummary))]
    [NotifyPropertyChangedFor(nameof(StatusDetail))]
    public partial int DeletedCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusSummary))]
    [NotifyPropertyChangedFor(nameof(StatusDetail))]
    [NotifyPropertyChangedFor(nameof(CreatedCount))]
    public partial int UntrackedCount { get; set; }

    /// <summary>New files, staged or not: the status bar's "created" counter.</summary>
    public int CreatedCount => AddedCount + UntrackedCount;

    [ObservableProperty]
    public partial string? Error { get; set; }

    /// <summary>The change under the list's selection; the toolbar and menus act on it.</summary>
    [ObservableProperty]
    public partial GitFileStatus? SelectedChange { get; set; }

    /// <summary>The commit the user is about to create.</summary>
    [ObservableProperty]
    public partial string CommitMessage { get; set; } = "";

    /// <summary>True while a write (stage, commit, checkout) is running; buttons wait.</summary>
    [ObservableProperty]
    public partial bool IsBusy { get; set; }


    /// <summary>git's own explanation when a write failed, shown in the panel.</summary>
    [ObservableProperty]
    public partial string? ActionError { get; set; }

    /// <summary>How many paths are staged for the next commit.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StagedSummary))]
    public partial int StagedCount { get; set; }

    public string ChangeSummary => ChangeCount switch
    {
        0 => "No changes",
        1 => "1 change",
        _ => $"{ChangeCount} changes",
    };

    public string StagedSummary => StagedCount switch
    {
        0 => "nothing staged",
        1 => "1 staged",
        _ => $"{StagedCount} staged",
    };

    /// <summary>Compact per-kind counts for the status bar, e.g. "1A 2M 1D".</summary>
    public string StatusSummary
    {
        get
        {
            if (ChangeCount == 0)
            {
                return "clean";
            }

            var parts = new List<string>(4);

            if (AddedCount > 0)
            {
                parts.Add($"{AddedCount}A");
            }

            if (ModifiedCount > 0)
            {
                parts.Add($"{ModifiedCount}M");
            }

            if (DeletedCount > 0)
            {
                parts.Add($"{DeletedCount}D");
            }

            if (UntrackedCount > 0)
            {
                parts.Add($"{UntrackedCount}?");
            }

            return string.Join(" ", parts);
        }
    }

    /// <summary>Spells out what the letters mean, for the status bar tooltip.</summary>
    public string StatusDetail
    {
        get
        {
            if (ChangeCount == 0)
            {
                return "No changes";
            }

            var parts = new List<string>(4);

            if (AddedCount > 0)
            {
                parts.Add($"{AddedCount} added");
            }

            if (ModifiedCount > 0)
            {
                parts.Add($"{ModifiedCount} modified");
            }

            if (DeletedCount > 0)
            {
                parts.Add($"{DeletedCount} deleted");
            }

            if (UntrackedCount > 0)
            {
                parts.Add($"{UntrackedCount} untracked");
            }

            return string.Join(" · ", parts);
        }
    }

    public void Start()
    {
        _ = RefreshAsyncSafe();
        _timer.Start();
    }

    /// <summary>Re-reads the refresh interval from Settings; the Settings window changed it.</summary>
    public void ApplyPollInterval() => _timer.Interval = TimeSpan.FromSeconds(_smart.Settings.GitPollSeconds);

    private async Task RefreshAsyncSafe()
    {
        try
        {
            await RefreshAsync();
        }
        catch (OperationCanceledException)
        {
            // A git read that outlived its 30s timeout; the next tick tries again.
        }
        catch (Exception)
        {
        }
    }

    [RelayCommand]
    public Task RefreshAsync() => RefreshCoreAsync(waitForRunning: false);

    /// <summary>
    /// Overlapping refreshes would fight over the collections. A poll that finds one
    /// running skips - the next tick is a few seconds away - but a refresh that follows
    /// a write (<paramref name="waitForRunning"/>) must see the write's result, which a
    /// refresh already in flight may have read git before, so it waits its turn.
    /// </summary>
    private static List<string> NestedRepositoryFolders(string root)
    {
        try
        {
            return [.. Directory.EnumerateDirectories(root)
                .Where(folder => Directory.Exists(Path.Combine(folder, ".git")) || File.Exists(Path.Combine(folder, ".git")))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private async Task<GitSnapshot> SnapshotOfAsync(string directory)
    {
        try
        {
            return await RepositoryAt(directory).GetSnapshotAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new GitSnapshot { IsRepository = false, Error = ex.Message };
        }
    }

    /// <summary>
    /// Finds the workspace's repositories: each root that is one (or lies inside one), else those one
    /// level inside it. The project is always listed, so a project that is no repository can still be
    /// initialised. Two folders of the same repository are listed once.
    /// </summary>
    private async Task DiscoverRepositoriesAsync()
    {
        var roots = _folders?.Roots ?? [new WorkspaceRoot(_projectPath, Codale.Core.Projects.ProjectPaths.DisplayName(_projectPath), IsPrimary: true)];
        var found = new List<GitRepositoryItem>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
        {
            var snapshot = await SnapshotOfAsync(root.Path).ConfigureAwait(true);
            if (snapshot.IsRepository && snapshot.RepositoryRoot is { } repositoryRoot && !seenRoots.Add(repositoryRoot))
            {
                continue;
            }

            if (snapshot.IsRepository || root.IsPrimary)
            {
                found.Add(new GitRepositoryItem(root.Path, root.Label, root.IsPrimary) { Root = snapshot.IsRepository ? snapshot.RepositoryRoot : null });
            }

            if (snapshot.IsRepository)
            {
                continue;
            }

            var nested = NestedRepositoryFolders(root.Path);
            var nestedSnapshots = await Task.WhenAll(nested.Select(SnapshotOfAsync)).ConfigureAwait(true);
            for (var i = 0; i < nested.Count; i++)
            {
                if (nestedSnapshots[i] is { IsRepository: true, RepositoryRoot: { } nestedRoot } && seenRoots.Add(nestedRoot))
                {
                    found.Add(new GitRepositoryItem(nested[i], $"{root.Label}/{Path.GetFileName(nested[i])}", false) { Root = nestedRoot });
                }
            }
        }

        // Items keep their instance across a rediscovery, so the switcher's selection holds.
        var merged = found.Select(item =>
            Repositories.FirstOrDefault(existing => string.Equals(existing.Directory, item.Directory, StringComparison.OrdinalIgnoreCase)) is { } existing
                ? existing.Update(item)
                : item).ToList();

        if (!Repositories.SequenceEqual(merged))
        {
            Repositories.Clear();
            foreach (var item in merged)
            {
                Repositories.Add(item);
            }
        }

        HasMultipleRepositories = Repositories.Count > 1;
        _known = [.. Repositories.Where(item => item.Root is not null).Select(item => (item.Root!, RepositoryAt(item.Directory)))];

        // The panel stays on the repository it shows while it is still listed; otherwise it goes to the
        // project's, or - when the project is no repository - to the first repository there is.
        var active = Repositories.FirstOrDefault(item => string.Equals(item.Directory, ActiveRepositoryPath, StringComparison.OrdinalIgnoreCase));
        if (active is null || (ActiveRepository is null && active is { IsPrimary: true, Root: null }))
        {
            active = Repositories.FirstOrDefault(item => item is { IsPrimary: true, Root: not null })
                ?? Repositories.FirstOrDefault(item => item.Root is not null)
                ?? Repositories.FirstOrDefault();
        }

        if (active is not null && !ReferenceEquals(active, ActiveRepository))
        {
            active.IsActive = true;
            if (ActiveRepository is { } previous)
            {
                previous.IsActive = false;
            }

            // Set the backing state first, so the change handler does not start a second refresh.
            ActiveRepositoryPath = active.Directory;
            _repository = RepositoryAt(active.Directory);
            _lastFingerprint = null;
            ActiveRepository = active;
        }
    }

    private async Task RefreshCoreAsync(bool waitForRunning)
    {
        if (waitForRunning)
        {
            await _refreshing.WaitAsync().ConfigureAwait(true);
        }
        else if (!await _refreshing.WaitAsync(0).ConfigureAwait(true))
        {
            return;
        }

        try
        {
            // Folders change rarely; a repository can appear (git init, a clone) at any time, so the
            // search runs again every so often too.
            if (_repositoriesStale || ++_refreshesSinceDiscovery >= 12)
            {
                _repositoriesStale = false;
                _refreshesSinceDiscovery = 0;
                await DiscoverRepositoriesAsync().ConfigureAwait(true);
            }

            var items = Repositories.ToList();
            var others = items.Where(item => !string.Equals(item.Directory, ActiveRepositoryPath, StringComparison.OrdinalIgnoreCase)).ToList();
            var activeTask = _repository.GetSnapshotAsync();
            var otherSnapshots = await Task.WhenAll(others.Select(item => SnapshotOfAsync(item.Directory))).ConfigureAwait(true);
            var snapshot = await activeTask.ConfigureAwait(true);

            for (var i = 0; i < others.Count; i++)
            {
                others[i].Apply(otherSnapshots[i]);
            }

            ActiveRepository?.Apply(snapshot);

            // The file tree is coloured from every repository at once: the project's own as the
            // primary, the rest (linked folders, nested repositories) beside it.
            var all = others.Zip(otherSnapshots).Select(pair => (pair.First, Snapshot: pair.Second))
                .Append((First: ActiveRepository!, Snapshot: snapshot))
                .Where(pair => pair.First is not null)
                .ToList();
            var primary = all.FirstOrDefault(pair => pair.First.IsPrimary).Snapshot
                ?? (ActiveRepository is null ? snapshot : new GitSnapshot { IsRepository = false });
            var treeOthers = all.Where(pair => !pair.First.IsPrimary && pair.Snapshot.IsRepository).Select(pair => pair.Snapshot).ToList();
            var fingerprint = HashCode.Combine(
                ActiveRepositoryPath.ToUpperInvariant(),
                all.Aggregate(0, (hash, pair) => HashCode.Combine(hash, pair.Snapshot.IsRepository ? pair.Snapshot.Fingerprint : -1)));

            // The 5-second poll lands here too; when git's raw output is byte-identical
            // to last time in every repository, re-running the whole apply (and the
            // file-tree recolour hung off SnapshotRefreshed) is work for nothing.
            if (snapshot.IsRepository && fingerprint == _lastFingerprint)
            {
                return;
            }

            _lastFingerprint = snapshot.IsRepository ? fingerprint : null;

            IsRepository = snapshot.IsRepository;
            Error = snapshot.Error;
            RepositoryRoot = snapshot.RepositoryRoot;

            if (!snapshot.IsRepository)
            {
                Changes.Clear();
                StagedChanges.Clear();
                Log.Clear();
                Branches.Clear();
                ChangeCount = 0;
                AddedCount = ModifiedCount = DeletedCount = UntrackedCount = 0;
                StagedCount = 0;
                BranchName = "";
                SelectedChange = null;
            }
            else
            {
                BranchName = snapshot.Branch.Display;
                TrackingSummary = snapshot.Branch.TrackingSummary;
                ChangeCount = snapshot.Changes.Count;
                (AddedCount, ModifiedCount, DeletedCount, UntrackedCount) = CountKinds(snapshot.Changes);
                StagedCount = snapshot.Changes.Count(c => c.IsStaged);

                var previouslySelected = SelectedChange?.Path;

                // A file edited after staging belongs to both lists, as in `git status`.
                Replace(StagedChanges, [.. snapshot.Changes.Where(c => c.IsStaged && !c.IsConflicted)]);
                Replace(Changes, [.. snapshot.Changes.Where(c => c.IsConflicted || c.WorkTree is not GitChangeKind.Unmodified)]);

                // Selection is reference-based, and every refresh builds new records;
                // put it back on the same path so the toolbar keeps its target.
                SelectedChange = previouslySelected is null
                    ? null
                    : Changes.FirstOrDefault(c => c.Path == previouslySelected)
                        ?? StagedChanges.FirstOrDefault(c => c.Path == previouslySelected);

                Replace(Log, snapshot.Log, CommitKey);
                Replace(Branches, snapshot.Branches, b => b.Name);
            }

            SnapshotRefreshed?.Invoke(this, primary);
            NestedSnapshotsRefreshed?.Invoke(this, treeOthers);
        }
        finally
        {
            _refreshing.Release();
        }
    }

    /// <summary>Stages one change for the next commit.</summary>
    [RelayCommand]
    public async Task StageChangeAsync(GitFileStatus? change)
    {
        if (change is null)
        {
            return;
        }

        await RunWriteAsync(_repository.StageAsync(change.Path)).ConfigureAwait(true);
    }

    /// <summary>Stages everything, untracked files included.</summary>
    [RelayCommand]
    public async Task StageAllAsync()
    {
        await RunWriteAsync(_repository.StageAllAsync()).ConfigureAwait(true);
    }

    /// <summary>The stash stack, newest first; reloaded by <see cref="LoadStashesAsync"/>.</summary>
    public RangeObservableCollection<GitStash> Stashes { get; } = [];

    public async Task LoadStashesAsync()
    {
        Replace(Stashes, await _repository.GetStashesAsync().ConfigureAwait(true), s => s.Ref + s.Message);
    }

    /// <summary>Shelves all uncommitted changes, including untracked files.</summary>
    public async Task StashChangesAsync()
    {
        if (await RunWriteAsync(_repository.StashPushAsync(CommitMessage)).ConfigureAwait(true))
        {
            await LoadStashesAsync().ConfigureAwait(true);
        }
    }

    public async Task PopStashAsync(GitStash stash)
    {
        await RunWriteAsync(_repository.StashPopAsync(stash.Ref)).ConfigureAwait(true);
        await LoadStashesAsync().ConfigureAwait(true);
    }

    public async Task DropStashAsync(GitStash stash)
    {
        await RunWriteAsync(_repository.StashDropAsync(stash.Ref)).ConfigureAwait(true);
        await LoadStashesAsync().ConfigureAwait(true);
    }

    /// <summary>Takes one staged change back out of the index.</summary>
    [RelayCommand]
    public async Task UnstageChangeAsync(GitFileStatus? change)
    {
        if (change is null)
        {
            return;
        }

        await RunWriteAsync(_repository.UnstageAsync(change.Path)).ConfigureAwait(true);
    }

    /// <summary>
    /// Throws away one change. The caller confirms first: this deletes untracked files.
    /// </summary>
    public Task DiscardChangeAsync(GitFileStatus change) =>
        RunWriteAsync(_repository.DiscardAsync(change.Path));

    /// <summary>
    /// Adds one change's path to .gitignore so git stops listing it. A staged entry
    /// would keep showing up despite the rule, so it is taken back out of the index
    /// too, which leaves the working tree untouched.
    /// </summary>
    public Task IgnoreChangeAsync(GitFileStatus change) =>
        IgnoreChangePathAsync(change, change.Path);

    /// <summary>
    /// Ignores a whole folder (a relative path with a trailing slash) on behalf of one
    /// change, so every file under it drops out of the list at once.
    /// </summary>
    public Task IgnoreFolderAsync(GitFileStatus change, string folder) =>
        IgnoreChangePathAsync(change, folder);

    private async Task IgnoreChangePathAsync(GitFileStatus change, string path)
    {
        if (await RunWriteAsync(_repository.IgnoreAsync(path)).ConfigureAwait(true) &&
            change.IsStaged)
        {
            await RunWriteAsync(_repository.UnstageAsync(change.Path)).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Commits the staged changes. With nothing staged - the common case after an agent
    /// turn, since staging is optional - everything is staged first, so one button does
    /// the whole "commit my work" flow.
    /// </summary>
    [RelayCommand]
    public async Task CommitAsync()
    {
        if (string.IsNullOrWhiteSpace(CommitMessage))
        {
            ActionError = "Write a commit message first.";
            return;
        }

        IsBusy = true;
        ActionError = null;

        try
        {
            if (StagedCount == 0 && ChangeCount > 0)
            {
                var staged = await _repository.StageAllAsync().ConfigureAwait(true);
                if (!staged.Success)
                {
                    ActionError = staged.Error;
                    return;
                }
            }

            var result = await _repository.CommitAsync(CommitMessage).ConfigureAwait(true);
            if (!result.Success)
            {
                ActionError = result.Error;
                return;
            }

            CommitMessage = "";
            await RefreshCoreAsync(waitForRunning: true).ConfigureAwait(true);
            WorkingTreeChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>


    /// <summary>Switches the working tree to another branch.</summary>
    public async Task<bool> SwitchBranchAsync(GitBranch branch)
    {
        return branch.IsCurrent || await RunWriteAsync(_repository.CheckoutAsync(branch.Name)).ConfigureAwait(true);
    }

    /// <summary>Creates a branch at HEAD and switches to it. Returns false on failure.</summary>
    public async Task<bool> CreateBranchAsync(string name)
    {
        name = name.Trim();
        if (name.Length == 0)
        {
            ActionError = "Give the branch a name.";
            return false;
        }

        return await RunWriteAsync(_repository.CreateBranchAsync(name)).ConfigureAwait(true);
    }

    public Task<bool> CreateBranchAtAsync(string name, GitCommit commit) =>
        string.IsNullOrWhiteSpace(name)
            ? Task.FromResult(false)
            : RunWriteAsync(_repository.CreateBranchAtAsync(name.Trim(), commit.Sha));

    public Task<bool> CheckoutCommitAsync(GitCommit commit) =>
        RunWriteAsync(_repository.CheckoutCommitAsync(commit.Sha));

    public Task<bool> CherryPickAsync(GitCommit commit) =>
        RunWriteAsync(_repository.CherryPickAsync(commit.Sha));

    public Task<bool> RevertCommitAsync(GitCommit commit) =>
        RunWriteAsync(_repository.RevertAsync(commit.Sha));

    /// <summary>Resets the current branch to a commit; <paramref name="mode"/> is soft, mixed or hard.</summary>
    public Task<bool> ResetToAsync(GitCommit commit, string mode) =>
        RunWriteAsync(_repository.ResetAsync(commit.Sha, mode));

    /// <summary>Runs <c>git init</c> in the project folder when it is not a repository yet.</summary>
    [RelayCommand]
    public async Task InitRepositoryAsync()
    {
        try
        {
            _repositoriesStale = true;
            await RunWriteAsync(_repository.InitAsync()).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // Process.Start throws when git itself is missing from PATH.
            ActionError = ex.Message;
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task PushAsync()
    {
        var current = Branches.FirstOrDefault(b => b.IsCurrent);
        if (current is null)
        {
            return;
        }

        await RunWriteAsync(_repository.PushAsync(current.Name, current.Upstream is not null)).ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task PullAsync()
    {
        // A failed pull can still fetch commits and leave a merge to resolve.
        await RunWriteAsync(_repository.PullAsync(), refreshOnFailure: true).ConfigureAwait(true);
    }

    /// <summary>
    /// Runs one write, then brings the panel and everything listening to it up to date.
    /// Returns whether git accepted the operation.
    /// </summary>
    private async Task<bool> RunWriteAsync(Task<GitRepository.GitWriteResult> operation, bool refreshOnFailure = false)
    {
        IsBusy = true;
        ActionError = null;

        try
        {
            var result = await operation.ConfigureAwait(true);

            if (!result.Success)
            {
                ActionError = result.Error;
            }

            if (result.Success || refreshOnFailure)
            {
                await RefreshCoreAsync(waitForRunning: true).ConfigureAwait(true);
                WorkingTreeChanged?.Invoke(this, EventArgs.Empty);
            }

            return result.Success;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Sorts a status listing into the four buckets the status bar shows. A file lands
    /// in the first bucket its staged or unstaged state matches, so a rename with
    /// further edits reads as modified, and untracked files stay their own "?" group
    /// because "added" would imply git is already tracking them.
    /// </summary>
    private static (int Added, int Modified, int Deleted, int Untracked) CountKinds(
        IReadOnlyList<GitFileStatus> changes)
    {
        var added = 0;
        var modified = 0;
        var deleted = 0;
        var untracked = 0;

        foreach (var change in changes)
        {
            if (change.WorkTree == GitChangeKind.Untracked)
            {
                untracked++;
            }
            else if (change.Index == GitChangeKind.Deleted || change.WorkTree == GitChangeKind.Deleted)
            {
                deleted++;
            }
            else if (change.Index == GitChangeKind.Added || change.WorkTree == GitChangeKind.Added)
            {
                added++;
            }
            else
            {
                modified++;
            }
        }

        return (added, modified, deleted, untracked);
    }

    /// <summary>
    /// Identity of a graph row across refreshes: the commit plus where it sits now. A
    /// value-equality pass would rewrite the list every tick regardless, because each
    /// refresh re-parses the parent lists into fresh references.
    /// </summary>
    private static string CommitKey(GitCommit commit)
    {
        var builder = new StringBuilder(commit.Sha)
            .Append('|').Append(commit.Lane)
            .Append('|').Append(commit.LaneCount)
            .Append('|').Append(commit.Refs);

        foreach (var edge in commit.Edges)
        {
            builder.Append('|').Append(edge.From).Append('-').Append(edge.To);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Rewrites a collection in place only where it differs, so the ListView does not
    /// lose scroll position and selection on every five-second poll.
    /// </summary>
    private static void Replace<T>(RangeObservableCollection<T> target, IReadOnlyList<T> source)
    {
        if (target.Count == source.Count && target.SequenceEqual(source))
        {
            return;
        }

        target.ReplaceAll(source);
    }

    /// <summary>
    /// The same, for records whose equality is reference-based (list-typed members), or
    /// whose identity is only part of the record: rows are compared by their keys.
    /// </summary>
    private static void Replace<T>(RangeObservableCollection<T> target, IReadOnlyList<T> source, Func<T, object> key)
    {
        if (target.Count == source.Count &&
            target.Select(key).SequenceEqual(source.Select(key)))
        {
            return;
        }

        target.ReplaceAll(source);
    }

    public void Dispose()
    {
        _smartCommit?.Cancel();
        _timer.Stop();
        _refreshing.Dispose();
    }
}
