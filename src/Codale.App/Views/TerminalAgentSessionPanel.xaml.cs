using System.Collections.ObjectModel;
using System.ComponentModel;

using Codale.Agents;
using Codale.Agents.Claude;
using Codale.Agents.Codex;
using Codale.Agents.History;
using Codale.App.ViewModels;
using Codale.Core.Agents;

using CommunityToolkit.Mvvm.ComponentModel;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;

namespace Codale.App.Views;

/// <summary>One stored conversation of the panel's CLI, shown in the History view.</summary>
public sealed class TerminalHistoryRow(TranscriptSummary summary, bool canResume)
{
    public TranscriptSummary Summary { get; set; } = summary;

    public bool CanResume { get; set; } = canResume;

    public string Title => Summary.Title;

    public string Meta => $"{Summary.UserTurns} {(Summary.UserTurns == 1 ? "turn" : "turns")} · {Summary.UpdatedAt.ToLocalTime():g}";

    public string Tip => Summary.FirstPrompt ?? Summary.Title;

    public Visibility ResumeVisibility => CanResume ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>
/// The side panel of a terminal tab that hosts an agent CLI. The TUI owns the conversation, so this
/// panel only mirrors what Codale can see around it: the CLI's todos, file changes and artifacts, how
/// full its context and usage windows are, and the CLI's own past conversations, each resumable
/// natively. It shares nothing with <see cref="AgentSessionPanel"/>, which drives Codale's own chat.
/// </summary>
public sealed partial class TerminalAgentSessionPanel : UserControl, INotifyPropertyChanged
{
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(10);
    private const int UsageEveryTicks = 30;

    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _elapsedTimer;
    private ICliHistoryReader? _reader;
    private int _ticks;
    private bool _probing;
    private string? _codexSessionId;
    private bool _statusLineLimits;
    private bool _forceUsage;
    private FileSystemWatcher? _watcher;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _historyDebounce;

    public TerminalAgentSessionPanel()
    {
        InitializeComponent();
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = ProbeInterval;
        _timer.Tick += (_, _) => OnTick();
        _elapsedTimer = DispatcherQueue.CreateTimer();
        _elapsedTimer.Interval = TimeSpan.FromSeconds(1);
        _elapsedTimer.Tick += (_, _) =>
        {
            DeterminateRingSync.Refresh(UsageRing);
            foreach (var task in Session?.RunningTasks.Where(t => t.IsRunning).ToList() ?? [])
            {
                task.RefreshElapsed();
            }
        };
        CliUpdate.PropertyChanged += (_, _) => Raise(nameof(CliTip));
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>A file change was clicked: show its diff.</summary>
    public event EventHandler<string>? FileDiffRequested;

    /// <summary>An artifact was clicked.</summary>
    public event EventHandler<SessionArtifact>? ArtifactRequested;

    /// <summary>A running task was clicked.</summary>
    public event EventHandler<RunningTaskItem>? TaskPeekRequested;

    /// <summary>The CLI's update command should run in a new terminal.</summary>
    public event EventHandler<string>? UpdateCliRequested;

    /// <summary>A past conversation was picked: launch the CLI with the given arguments in a new tab.</summary>
    public event EventHandler<(CliDescriptor Cli, string Arguments)>? ResumeRequested;

    public CliUpdateViewModel CliUpdate { get; } = new();

    public string? ClaudeContextPath { get; set; }

    public ChatViewModel? Session
    {
        get;
        set
        {
            if (ReferenceEquals(field, value))
            {
                return;
            }

            if (field is not null)
            {
                Detach(field);
            }

            field = value;
            ((CollectionViewSource)Resources["GroupedBackgroundTasks"]).Source = value?.TaskGroups;
            _codexSessionId = null;
            _statusLineLimits = false;
            _reader = null;
            StopWatchingHistory();

            if (field is not null)
            {
                Attach(field);
                EnsureReader();
            }

            Raise(nameof(Session));
            Raise(nameof(CliName));
            Raise(nameof(CliTip));
            LoadCliIcon();
            RefreshVitals();
            _ = CliUpdate.RefreshAsync(Cli);
            _ = RefreshHistoryAsync();
        }
    }

    public WorkspaceViewModel? Workspace
    {
        get;
        set
        {
            field = value;
            EnsureReader();
            Raise(nameof(CliName));
            Raise(nameof(CliTip));
        }
    }

    /// <summary>Opens the history reader once there is a project path; Workspace can arrive after Session.</summary>
    private void EnsureReader()
    {
        if (Workspace is null || Session is null || _reader is not null || string.IsNullOrWhiteSpace(ProjectPath))
        {
            return;
        }

        _reader = Workspace.CliHistory.Create(Session.TerminalCli?.Id, ProjectPath);
        WatchHistory();
        _ = RefreshHistoryAsync();
    }

    public string CliName => Session?.TerminalCli?.DisplayName ?? "Agent";

    /// <summary>The CLI icon's tooltip: its name and version, or the update offer when one is waiting.</summary>
    public string CliTip => CliUpdate.UpdateAvailable ? CliUpdate.UpdateTip
        : CliUpdate.IsVersionKnown ? $"{CliName} {CliUpdate.VersionText}"
        : CliName;

    private string? _cliIconPath;

    /// <summary>
    /// Shows the CLI executable's own icon on the rail. An npm shim, or a binary built without an icon
    /// resource, keeps the terminal glyph rather than Windows' generic application icon.
    /// </summary>
    private async void LoadCliIcon()
    {
        var path = Session?.TerminalCli?.ResolvedPath;
        if (path == _cliIconPath)
        {
            return;
        }

        _cliIconPath = path;
        CliIconImage.Source = null;
        CliIconImage.Visibility = Visibility.Collapsed;
        CliIconFallback.Visibility = Visibility.Visible;
        if (path is null)
        {
            return;
        }

        try
        {
            if (!await Task.Run(() => HasIconResource(path)))
            {
                return;
            }

            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            using var thumbnail = await file.GetThumbnailAsync(Windows.Storage.FileProperties.ThumbnailMode.SingleItem, 48);
            if (thumbnail is null || _cliIconPath != path)
            {
                return;
            }

            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
            await bitmap.SetSourceAsync(thumbnail);
            if (_cliIconPath != path)
            {
                return;
            }

            CliIconImage.Source = bitmap;
            CliIconImage.Visibility = Visibility.Visible;
            CliIconFallback.Visibility = Visibility.Collapsed;
        }
        catch (Exception)
        {
        }
    }

    private static bool HasIconResource(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // nIconIndex -1 with no output arrays returns how many icons the file holds.
        return ExtractIconEx(path, -1, IntPtr.Zero, IntPtr.Zero, 0) > 0;
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int iconIndex, IntPtr large, IntPtr small, uint icons);

    /// <summary>How many past conversations the History flyout lists.</summary>
    public int HistoryCount { get; private set; }

    private CliDescriptor Cli => Session?.TerminalCli ?? CliLocator.ActiveCli;

    private string ProjectPath => Workspace?.ProjectPath ?? "";

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    // A task starting or finishing reorders the list: keep the running ones in view at the top.
    private void OnSortedTasksChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        DispatcherQueue.TryEnqueue(RaiseLive);
        if (Session?.SortedTasks.FirstOrDefault() is { } first)
        {
            DispatcherQueue.TryEnqueue(() => RunningTasksList.ScrollIntoView(first, ScrollIntoViewAlignment.Leading));
        }
    }

    private void Attach(ChatViewModel session)
    {
        session.Todos.CollectionChanged += OnLiveChanged;
        session.RunningTasks.CollectionChanged += OnLiveChanged;
        session.SortedTasks.CollectionChanged += OnSortedTasksChanged;
        session.Artifacts.CollectionChanged += OnLiveChanged;
        session.Status.Changes.CollectionChanged += OnLiveChanged;
        session.Status.PropertyChanged += OnStatusChanged;
    }

    private void Detach(ChatViewModel session)
    {
        session.Todos.CollectionChanged -= OnLiveChanged;
        session.RunningTasks.CollectionChanged -= OnLiveChanged;
        session.SortedTasks.CollectionChanged -= OnSortedTasksChanged;
        session.Artifacts.CollectionChanged -= OnLiveChanged;
        session.Status.Changes.CollectionChanged -= OnLiveChanged;
        session.Status.PropertyChanged -= OnStatusChanged;
    }

    private void OnLiveChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        DispatcherQueue.TryEnqueue(RaiseLive);

    private void OnStatusChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StatusViewModel.ChangeCount))
        {
            DispatcherQueue.TryEnqueue(RaiseLive);
        }
        else if (e.PropertyName is nameof(StatusViewModel.ContextTokens)
            or nameof(StatusViewModel.ContextWindow)
            or nameof(StatusViewModel.FiveHourUtilization)
            or nameof(StatusViewModel.SevenDayUtilization)
            or nameof(StatusViewModel.FiveHourResetsAt)
            or nameof(StatusViewModel.SevenDayResetsAt)
            or nameof(StatusViewModel.SessionTokens))
        {
            DispatcherQueue.TryEnqueue(RefreshVitals);
        }
    }

    /// <summary>
    /// The sections' visibility binds to Session.*.Count, a nested path the binding does not
    /// re-read when only a collection changes (the Todos list shows only because it is replaced
    /// whole): raising Session re-evaluates every section, as AgentSessionPanel does.
    /// </summary>
    private void RaiseLive()
    {
        Raise(nameof(Session));
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Session is { } session)
        {
            Detach(session);
            Attach(session);
        }

        _ = CliUpdate.RefreshAsync(Cli);
        _ = RefreshHistoryAsync();
        WatchHistory();
        _ticks = UsageEveryTicks;
        _timer.Start();
        _elapsedTimer.Start();
        OnTick();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        _elapsedTimer.Stop();
        StopWatchingHistory();
        if (Session is { } session)
        {
            Detach(session);
        }
    }

    #region Vitals

    public void ObserveTerminalTitle(string title)
    {
        if (Session is not { TerminalCli.Id: "codex" } session ||
            CodexContextProbe.SessionIdFromTitle(title) is not { } id || id == _codexSessionId)
        {
            return;
        }

        _codexSessionId = id;
        session.Status.ContextTokens = 0;
        session.Status.ContextWindow = 0;
        OnTick();
    }

    /// <summary>
    /// Poll the active CLI's own context reading and the account's usage windows.
    /// </summary>
    private async void OnTick()
    {
        if (_probing || Session is not { TerminalCli.Id: "claude" or "codex" } session)
        {
            return;
        }

        _probing = true;
        Raise(nameof(CanRefreshUsage));
        try
        {
            if (session.TerminalCli.Id == "codex")
            {
                if (_codexSessionId is { } id &&
                    await Task.Run(() => CodexContextProbe.Read(Path.Combine(CodaleAccount.UserCodexHome, "sessions"), id)) is { } reading &&
                    ReferenceEquals(Session, session) && _codexSessionId == id)
                {
                    if (reading.ContextTokens is int tokens)
                    {
                        session.Status.ContextTokens = tokens;
                        session.Status.ContextWindow = reading.ContextWindow ?? 0;
                    }

                    if (reading.Limits is { } codexLimits)
                    {
                        session.Status.Apply(codexLimits);
                    }
                }

                // Before the session's first request (and between them) the plan's windows come from the backend.
                if (_ticks++ >= UsageEveryTicks)
                {
                    _ticks = 0;
                    if (await CodexUsageClient.FetchAsync(CodaleAccount.UserCodexHome) is { } limits &&
                        ReferenceEquals(Session, session))
                    {
                        session.Status.Apply(limits);
                    }
                }
            }
            else
            {
                if (ClaudeContextPath is { } path &&
                    await Task.Run(() => ClaudeContextProbe.Read(path)) is { } reading &&
                    ReferenceEquals(Session, session))
                {
                    session.Status.ContextTokens = reading.Tokens;
                    session.Status.ContextWindow = reading.ContextWindow;

                    // Claude Code 2.1.80+ hands the status line the rate limits of the account this very
                    // terminal is signed in to, fresh from each response: no endpoint call, no 429s.
                    if (reading.Limits is { } fromStatusLine)
                    {
                        session.Status.Apply(fromStatusLine);
                        _statusLineLimits = true;
                    }
                }

                // Before the first response, or on an older CLI, ask the usage endpoint (as /usage does).
                // The terminal's CLI runs on the user's own sign-in, not Codale's: its quota is that account's.
                if (_ticks++ >= UsageEveryTicks && (!_statusLineLimits || _forceUsage))
                {
                    _ticks = 0;
                    if (await ClaudeUsageClient.FetchAsync(CodaleAccount.UserClaudeHome) is { } limits &&
                        ReferenceEquals(Session, session))
                    {
                        session.Status.Apply(limits);
                    }
                }
            }

            RefreshVitals();
        }
        catch (Exception)
        {
        }
        finally
        {
            _forceUsage = false;
            _probing = false;
            Raise(nameof(CanRefreshUsage));
        }
    }

    /// <summary>The usage ring, its flyout and the shortcuts all read the session's status: re-read them together.</summary>
    private void RefreshVitals()
    {
        foreach (var name in new[]
        {
            nameof(UsagePercent), nameof(UsagePercentText), nameof(UsageTip), nameof(HasAnyUsage),
            nameof(UsageHint), nameof(UsageSource), nameof(HasSlashCommands), nameof(HasUsagePage), nameof(ClearTip),
        })
        {
            Raise(name);
        }
    }

    private StatusViewModel? Status => Session?.Status;

    private bool HasQuota => Status is { } s && (s.HasFiveHour || s.HasSevenDay);

    /// <summary>Whether the flyout has anything to show beyond its hint.</summary>
    public bool HasAnyUsage => HasQuota || Status?.HasContextWindow == true;

    /// <summary>
    /// The ring: the account window closest to its limit, as the chat panel's ring shows; the session's
    /// context when the account reports no quota (an API key, or a CLI Codale cannot read usage for).
    /// </summary>
    public double UsagePercent => Status is not { } s ? 0
        : s.HasFiveHour && s.HasSevenDay ? Math.Max(s.FiveHourPercent, s.SevenDayPercent)
        : s.HasFiveHour ? s.FiveHourPercent
        : s.HasSevenDay ? s.SevenDayPercent
        : s.HasContextWindow ? s.ContextPercent : 0;

    public string UsagePercentText => HasAnyUsage ? $"{UsagePercent:0}%" : "—";

    public string UsageTip
    {
        get
        {
            if (Status is not { } s || !HasAnyUsage)
            {
                return "Usage";
            }

            var lines = new List<string>();
            if (s.HasFiveHour) lines.Add($"5-hour limit: {s.FiveHourText} · {s.FiveHourResetText}");
            if (s.HasSevenDay) lines.Add($"{s.LongWindowLabel}: {s.SevenDayText} · {s.SevenDayResetText}");
            if (s.HasContextWindow) lines.Add($"Context: {s.ContextSummary}");
            return string.Join("\n", lines);
        }
    }

    /// <summary>Whose usage this is: the terminal's CLI runs on the user's own sign-in, not Codale's.</summary>
    public string UsageSource => $"{CliName} account";

    public string UsageHint => Session?.TerminalCli?.Id switch
    {
        "claude" or "codex" => "Usage shows here once the account and the session report it.",
        _ => $"Codale cannot read {CliName}'s usage. Its own /usage or /status command shows it in the terminal.",
    };

    /// <summary>Claude Code and Codex take /clear and /compact; other CLIs get only the keyboard shortcuts.</summary>
    public bool HasSlashCommands => Session?.TerminalCli?.Id is "claude" or "codex";

    public bool HasUsagePage => Session?.TerminalCli?.Id is "claude" or "codex";

    public bool CanRefreshUsage => !_probing;

    public string ClearTip => Session?.TerminalCli?.Id == "codex"
        ? "Start a new conversation (/new)"
        : "Start a new conversation (/clear)";

    /// <summary>A usage meter segment: a share of 0-100 as a star column width.</summary>
    public GridLength Star(double percent) => new(Math.Clamp(percent, 0, 100), GridUnitType.Star);

    /// <summary>The unfilled rest of a usage meter.</summary>
    public GridLength Remainder(double percent) => Star(100 - percent);

    private void OnUsageFlyoutOpening(object sender, object e)
    {
        _railFlyouts.Opening(sender);

        // Reset countdowns are computed when read; opening shows them fresh.
        Raise(nameof(Session));
        RefreshVitals();
    }

    private void OnRefreshUsageClick(object sender, RoutedEventArgs e)
    {
        _ticks = UsageEveryTicks;
        _forceUsage = true;
        OnTick();
    }

    private async void OnUsageDetailsClick(object sender, RoutedEventArgs e)
    {
        UsageFlyout.Hide();
        var url = Session?.TerminalCli?.Id == "codex"
            ? "https://chatgpt.com/codex/settings/usage"
            : "https://claude.ai/settings/usage";
        await Windows.System.Launcher.LaunchUriAsync(new Uri(url));
    }

    #endregion

    #region Shortcuts

    /// <summary>The terminal the CLI runs in, which the rail's shortcuts type into.</summary>
    public Controls.TerminalView? Terminal { get; set; }

    private void OnPasteClick(object sender, RoutedEventArgs e)
    {
        if (Terminal is { } terminal)
        {
            _ = terminal.PasteAsync();
            terminal.Focus(FocusState.Programmatic);
        }
    }

    // Esc is how Claude Code and Codex stop the running turn; it leaves the prompt alone.
    private void OnInterruptClick(object sender, RoutedEventArgs e) => _ = SendAsync("\x1b");

    private void OnClearConversationClick(object sender, RoutedEventArgs e)
    {
        Terminal?.ClearScrollbackOnAppClear();
        _ = SendCommandAsync(Session?.TerminalCli?.Id == "codex" ? "/new" : "/clear");
    }

    private void OnCompactClick(object sender, RoutedEventArgs e)
    {
        UsageFlyout.Hide();
        _ = SendCommandAsync("/compact");
    }

    private void OnClearScreenClick(object sender, RoutedEventArgs e)
    {
        if (Terminal is { } terminal)
        {
            terminal.Clear();
            terminal.Focus(FocusState.Programmatic);
        }
    }

    /// <summary>
    /// Types a slash command, then presses Enter a moment later: sent in one write, the TUIs read the
    /// burst as a paste and leave the command sitting in the prompt.
    /// </summary>
    private async Task SendCommandAsync(string command)
    {
        await SendAsync(command);
        await Task.Delay(150);
        await SendAsync("\r");
    }

    private async Task SendAsync(string text)
    {
        if (Terminal is not { } terminal)
        {
            return;
        }

        terminal.Focus(FocusState.Programmatic);
        await terminal.SendInputAsync(text);
    }

    #endregion

    #region Session

    private async void OnUpdateCliClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var cli = CliUpdate.Cli;
            if (cli != Cli || !CliUpdate.UpdateAvailable ||
                CliVersionCheck.UpdateCommand(cli) is not { } command)
            {
                return;
            }

            UpdateCliRequested?.Invoke(this, command);

            for (var i = 0; i < 36 && CliUpdate.UpdateAvailable && CliUpdate.Cli == cli; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
                await CliUpdate.RefreshAsync(cli);
            }
        }
        catch (Exception)
        {
        }
    }

    private void OnRunningTaskClick(object sender, ItemClickEventArgs e)
    {
        HideDetails();
        if (e.ClickedItem is RunningTaskItem task)
        {
            TaskPeekRequested?.Invoke(this, task);
        }
    }

    private async void OnStopTaskClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RunningTaskItem task } && Session is not null)
        {
            await Session.StopTaskAsync(task);
        }
    }

    private void OnChangeClick(object sender, ItemClickEventArgs e)
    {
        HideDetails();
        if (e.ClickedItem is SessionFileChange change)
        {
            FileDiffRequested?.Invoke(this, change.Path);
        }
    }

    private void OnArtifactClick(object sender, ItemClickEventArgs e)
    {
        HideDetails();
        if (e.ClickedItem is SessionArtifact artifact)
        {
            ArtifactRequested?.Invoke(this, artifact);
        }
    }

    #endregion

    #region History

    /// <summary>
    /// Refreshes the list when the CLI logs a turn: its history file or folder is watched, and a burst of
    /// writes collapses into one refresh a moment after the last.
    /// </summary>
    private void WatchHistory()
    {
        StopWatchingHistory();
        if (_reader?.HistorySourcePath is not { Length: > 0 } source)
        {
            return;
        }

        try
        {
            var isFile = File.Exists(source) || Path.HasExtension(source);
            var directory = isFile ? Path.GetDirectoryName(source) : source;
            if (directory is null || !Directory.Exists(directory))
            {
                return;
            }

            _historyDebounce ??= DispatcherQueue.CreateTimer();
            _historyDebounce.Interval = TimeSpan.FromSeconds(1.5);
            _historyDebounce.IsRepeating = false;
            _historyDebounce.Tick -= OnHistoryDebounced;
            _historyDebounce.Tick += OnHistoryDebounced;

            var watcher = new FileSystemWatcher(directory)
            {
                IncludeSubdirectories = !isFile,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };
            if (isFile)
            {
                watcher.Filter = Path.GetFileName(source);
            }

            watcher.Changed += OnHistoryFileChanged;
            watcher.Created += OnHistoryFileChanged;
            watcher.Renamed += OnHistoryFileChanged;
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
        }
    }

    private void StopWatchingHistory()
    {
        _historyDebounce?.Stop();
        if (_watcher is { } watcher)
        {
            _watcher = null;
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }
    }

    private void OnHistoryFileChanged(object sender, FileSystemEventArgs e)
    {
        if (_reader is { } reader && reader.IsSessionFile(e.FullPath))
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                _historyDebounce?.Stop();
                _historyDebounce?.Start();
            });
        }
    }

    private void OnHistoryDebounced(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => _ = RefreshHistoryAsync();

    private async Task RefreshHistoryAsync()
    {
        var reader = _reader;
        var cli = Session?.TerminalCli;
        if (cli is null)
        {
            return;
        }

        if (reader is null || !CliResume.IsSupported(cli.Id))
        {
            HistoryList.ItemsSource = null;
            SetHistoryCount(0);
            HistoryHint.Text = $"{cli.DisplayName} has no session id Codale can resume by, so its past conversations are not listed here.";
            return;
        }

        try
        {
            var rows = await Task.Run(() => reader.ListSessions());
            HistoryList.ItemsSource = rows.Select(r => new TerminalHistoryRow(r, true)).ToList();
            SetHistoryCount(rows.Count);
            HistoryHint.Text = rows.Count == 0
                ? $"No {cli.DisplayName} conversations in this project yet."
                : "Pick a conversation to resume it in a new tab, with its full context.";
        }
        catch (Exception)
        {
        }
    }

    private void SetHistoryCount(int count)
    {
        if (HistoryCount != count)
        {
            HistoryCount = count;
            Raise(nameof(HistoryCount));
        }
    }

    private void OnHistoryClick(object sender, ItemClickEventArgs e)
    {
        HistoryFlyout.Hide();
        if (e.ClickedItem is TerminalHistoryRow row &&
            Session?.TerminalCli is { } cli &&
            CliResume.Arguments(cli.Id, row.Summary.SessionId) is { } arguments)
        {
            ResumeRequested?.Invoke(this, (cli, arguments));
        }
    }

    #endregion

    // ---- Detail flyouts --------------------------------------------------------------------

    private readonly RailFlyoutState _railFlyouts = new();

    /// <summary>Marks the rail button as open and drops its tooltip, which would cover the flyout.</summary>
    private void OnDetailFlyoutOpening(object sender, object e) => _railFlyouts.Opening(sender);

    private void OnDetailFlyoutClosed(object sender, object e) => _railFlyouts.Closed(sender);

    private void HideDetails()
    {
        UsageFlyout.Hide();
        TasksFlyout.Hide();
        FilesFlyout.Hide();
        ArtifactsFlyout.Hide();
    }
}
