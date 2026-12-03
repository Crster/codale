using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Codale.Agents;
using Codale.Agents.Claude;
using Codale.App.Services;
using Codale.Core.Agents;
using Codale.Core.Helper;
using Codale.Core.Shell;
using Codale.Core.Tasks;
using Codale.Core.Text;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Codale.App.ViewModels;

/// <summary>
/// Owns one agent session and projects its event stream onto the transcript.
/// All mutation happens on the UI thread; the session raises events on a reader task.
/// </summary>
public sealed partial class ChatViewModel : ObservableObject, IAsyncDisposable
{
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private readonly IAgentSessionFactory _agentSessions;
    private readonly string _artifactsDirectory;
    private readonly SmartExperienceHost _smart;
    private readonly ISmartDecider _decider;

    /// <summary>The project this chat works in; relative "@file" mentions resolve under it.</summary>
    public string ProjectPath { get; }

    private IAgentSession? _session;
    private AssistantMessageItem? _streaming;

    /// <summary>
    /// The main thread's most recent assistant-message usage: the true context-window
    /// reading. The result event's usage is the turn's cumulative total instead, so the
    /// meter must not take its context number from there.
    /// </summary>
    private UsageSnapshot? _lastMessageUsage;

    /// <summary>
    /// Tokens per API request this session, by message id, for the BYOK usage bar on a CLI
    /// with no running total (Claude). Keyed because one request can land as several
    /// messages repeating its usage; each id counts once, at its latest reading.
    /// </summary>
    private readonly Dictionary<string, long> _messageTokens = [];
    private readonly Dictionary<string, ToolCallItem> _toolCalls = [];
    private readonly Dictionary<string, TaskCompletionSource<ApprovalDecision>> _approvals = [];

    /// <summary>
    /// The user chose "Allow for this turn" on a confirmation: every later confirmation in the
    /// same turn is answered yes without asking. Cleared when the turn ends or the session goes.
    /// </summary>
    private bool _allowRestOfTurn;

    /// <summary>The timeline of the turn in flight: steps land here while it runs, and it folds when it lands.</summary>
    private TurnActivityItem? _activeTurn;

    /// <summary>The active turn's one task-list row, updated in place as the list moves.</summary>
    private TodoStepItem? _turnTodo;

    /// <summary>The plan document the active turn wrote, which its ExitPlanMode proposes.</summary>
    private SessionArtifact? _turnPlanFile;

    /// <summary>Tool calls tracked but kept out of the timeline: task bookkeeping and CLI plumbing.</summary>
    private readonly HashSet<string> _hiddenCalls = [];

    /// <summary>Ticks the active turn's clock; UI-thread timer, so ticks touch items freely.</summary>
    private readonly DispatcherQueueTimer _turnTimer;

    private DateTimeOffset _turnStarted;
    private string? _preparingTask;

    /// <summary>The effort override applied to the running session.</summary>
    private string? _liveEffort;
    private string? _sessionModel;
    private string? _reportedEffort;

    /// <summary>
    /// Plan turns restore the previous permission mode when they finish. The session is
    /// captured with the mode so a session replaced mid-turn is never touched.
    /// </summary>
    private readonly TemporaryModeRestore<IAgentSession> _modeRestore = new();
    private readonly PlanEffortOverride _planEffort = new();
    private int _modeSelectionVersion;

    /// <summary>Relative workspace paths for @-references, built on first use per connect.</summary>
    private IReadOnlyList<string>? _workspaceFiles;

    /// <summary>The query token the suggestion popup was last built from.</summary>
    private string? _lastSuggestionKey;
    private bool _loadingWorkspaceFiles;

    /// <summary>Set when the user pressed Stop, cleared when the turn ends.</summary>
    private bool _interruptPending;

    /// <summary>Set when auto mode's safety check stopped the turn for want of a verdict, cleared when the turn ends.</summary>
    private bool _autoModeUnavailable;

    /// <summary>Endpoint overrides (proxy/gateway) the user configured; null keeps the CLI defaults.</summary>
    private readonly CliEndpointSettings? _endpointSettings;

    /// <summary>Which built-in MCP servers (browser, desktop control) sessions get; null attaches none.</summary>
    private readonly McpServerSettings? _mcpSettings;

    /// <summary>Extra folders granted to the agent next to the project; null grants none.</summary>
    public WorkspaceFolders? ExtraFolders { get; init; }

    /// <summary>The added folders as shell-risk roots: commands there are not "outside the working directory".</summary>
    private IReadOnlyList<string> ExtraRoots => ExtraFolders?.Folders ?? [];

    /// <summary>The added folders the running Claude CLI was started with; it only reads --add-dir at spawn.</summary>
    private IReadOnlyList<string> _connectedFolders = [];

    /// <summary>
    /// The CLI this chat's panel session runs: "claude" (the default) or "codex",
    /// picked by the button that opened the chat ("Claude chat" / "Codex chat").
    /// Terminal-CLI chats are unaffected. Settable until the session connects.
    /// </summary>
    private string _cliId = "claude";

    public string CliId
    {
        get => _cliId;
        set
        {
            if (_cliId != value)
            {
                _cliId = value;
                OnPropertyChanged(nameof(CliId));
                OnPropertyChanged(nameof(SessionCli));
                OnPropertyChanged(nameof(ProviderName));
                OnPropertyChanged(nameof(TabTitle));

                // Provider and tier are per CLI: the constructor read them for the default CLI.
                ReloadCliDefaults();
            }
        }
    }

    /// <summary>
    /// Re-reads Settings' provider and tier for <see cref="CliId"/> while nothing is
    /// connected yet; a live session keeps what it was started with.
    /// </summary>
    public void ReloadCliDefaults()
    {
        if (IsConnected || IsConnecting)
        {
            return;
        }

        var provider = _smart.Settings.CliProviderFor(CliId);
        if (!string.Equals(EndpointName, provider, StringComparison.OrdinalIgnoreCase))
        {
            EndpointName = provider;
            OnPropertyChanged(nameof(EndpointName));
        }

        RestoreModelPreference();
    }

    private string _selectedTier = "cli";

    private void RestoreModelPreference()
    {
        (_selectedTier, RequestedModel, RequestedEffort) = DefaultModelSelection();
        NotifyModelDisplays();
    }

    private (string Tier, string? Model, string? Effort) DefaultModelSelection()
    {
        var tier = _smart.Settings.DefaultTierFor(CliId);
        var saved = _smart.Settings.ModelPreferenceFor(CliId);
        var (model, effort) = tier == "cli" && saved.HasValue ? (saved.Model, saved.Effort) : TierConfig(tier);
        return (tier, model, effort);
    }

    public Task ApplyDefaultModelSelectionAsync()
    {
        if (!CanChangeMode) return Task.CompletedTask;
        var (tier, model, effort) = DefaultModelSelection();
        return UpdateTierAsync(tier, model, effort);
    }

    /// <summary>The CLI descriptor behind <see cref="CliId"/>.</summary>
    public Codale.Agents.CliDescriptor SessionCli =>
        Codale.Agents.CliLocator.KnownClis.FirstOrDefault(cli => cli.Id == CliId) ?? Codale.Agents.CliLocator.ActiveCli;

    /// <summary>True when this chat's panel session is a Codex CLI session.</summary>
    private bool IsCodexSession => TerminalCli is null && SessionCli.Id == "codex";

    public ChatViewModel(string projectPath, string artifactsDirectory, StatusViewModel status, CliEndpointSettings? endpointSettings, McpServerSettings? mcpSettings, IAgentSessionFactory agentSessions, SmartExperienceHost smart, ISmartDecider decider)
    {
        _agentSessions = agentSessions;
        _smart = smart;
        _cliId = smart.Settings.DefaultChatCli;
        PermissionMode = smart.Settings.DefaultModeFor(CliId);
        _decider = decider;
        ProjectPath = projectPath;
        _artifactsDirectory = artifactsDirectory;
        Status = status;
        _endpointSettings = endpointSettings;
        _mcpSettings = mcpSettings;
        EndpointName = _smart.Settings.CliProviderFor(CliId);

        // A new chat starts where the user last left this CLI: the saved tier (resolved
        // to model/effort), or the CLI's own default when nothing has been chosen yet.
        RestoreModelPreference();

        // Editing the Flash/Pro model in Settings re-resolves the chosen tier and, when a
        // session is running, switches it (or restarts the CLI) to the new model.
        _smart.Settings.Changed += OnSettingsModelChanged;

        // The session panel shows its live sections (tasks, changes, subagents) only once
        // there is a conversation; a chat opened empty from history gains one later.
        Items.CollectionChanged += (_, e) =>
        {
            if (e.NewItems is not null)
                foreach (ChatItem item in e.NewItems) item.TextSettings = _smart.Settings;
            OnPropertyChanged(nameof(HasConversation));
        };

        _turnTimer = _dispatcher.CreateTimer();
        _turnTimer.Interval = TimeSpan.FromMilliseconds(1000);
        _turnTimer.Tick += (_, _) =>
        {
            if (_activeTurn is { HasClock: true } turn)
            {
                turn.Elapsed = DateTimeOffset.Now - _turnStarted;
                WorkingElapsed = ToolKinds.FormatElapsed(turn.Elapsed);
            }

            // A new line of nonsense every 10 seconds (10 one-second ticks) keeps the wait feeling alive.
            if (++_workingTicks % 10 == 0)
            {
                WorkingMessage = WorkingPhrases.Next(WorkingMessage);
            }
            if (_activeTurn is { } live)
            {
                live.LiveMessage = WorkingMessage;
                if (_preparingTask is { } preparingTask)
                {
                    var activity = _smart.Instance.Activities(ProjectPath)
                        .FirstOrDefault(a => a.Context.ChatId == _chatId && a.StartedAt >= _turnStarted.ToUniversalTime()
                            && a.Context.Task == preparingTask && a.State is "queued" or "exploring" or "finalizing");
                    if (activity is not null)
                        live.LiveStage = activity.Tools?.LastOrDefault() is { Tool: "run_shell", State: "running" } ? "Running shell"
                            : activity.Context.Task == "routing" ? "Routing"
                            : activity.State == "exploring" ? "Exploring context"
                            : activity.State == "finalizing" ? "Finalizing" : "Waiting for smart model";
                }
            }
        };

        Attachments.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasAttachments));
    }

    /// <summary>The transcript entry for the compaction under way, finished by <see cref="ConversationCompacted"/>.</summary>
    private CompactItem? _compactItem;

    /// <summary>A compaction that never finished leaves no "compacting" entry behind.</summary>
    private void DropCompactItem()
    {
        if (_compactItem is { } item)
        {
            _compactItem = null;
            Items.Remove(item);
            Reflow();
        }
    }

    /// <summary>Whether a prompt is the compact command, which Codex runs as a protocol request rather than a prompt.</summary>
    private static bool IsCompactCommand(string text) =>
        text.Trim() is var command && (command.Equals("/compact", StringComparison.OrdinalIgnoreCase) ||
            command.StartsWith("/compact ", StringComparison.OrdinalIgnoreCase));

    public ObservableCollection<ChatItem> Items { get; } = [];

    /// <summary>This conversation's own status: model, context, cost and the files it changed.</summary>
    public StatusViewModel Status { get; }

    /// <summary>
    /// A name for the conversation's tab: the history entry's title. Null until the chat
    /// is on one - the tab shows "{provider}: New session".
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TabTitle))]
    public partial string? Title { get; set; }

    public string TabTitle => Title is { Length: > 0 } title ? title : $"{ProviderName}: New session";

    /// <summary>
    /// True once the chat holds a conversation worth keeping - a prompt was sent, a
    /// session is being resumed, or a turn is running. Opening another session from
    /// history then gets a tab of its own instead of replacing this one.
    /// </summary>
    public bool HasConversation =>
        IsBusy || ResumeSessionId is not null || Items.Any(i => i is UserMessageItem or TurnActivityItem);

    private int _workingTicks;

    /// <summary>The playful line in the bottom status while a turn runs; it changes every few seconds.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WorkingStatusMessage))]
    public partial string WorkingMessage { get; set; } = "";

    /// <summary>How long the running turn has taken so far, e.g. "1m 04s".</summary>
    [ObservableProperty]
    public partial string WorkingElapsed { get; set; } = "";

    /// <summary>The turn is blocked on the reader: a question or a permission is open.</summary>
    public bool IsWaitingForYou => _approvals.Count > 0 || _specialists.Any(s => s.HasQuestions || s.CanApprove);

    public bool IsWorkingOnItsOwn => !IsWaitingForYou;

    // Separate runs keep the two status colors while sharing the timer/detail baseline.
    public string WorkingStatusMessage => IsWorkingOnItsOwn ? HasRunningSpecialist ? "Thinking…" : WorkingMessage : "";

    public string WaitingStatusMessage => IsWaitingForYou ? "Action required" : "";

    private void OnApprovalsChanged()
    {
        OnPropertyChanged(nameof(IsWaitingForYou));
        OnPropertyChanged(nameof(IsWorkingOnItsOwn));
        OnPropertyChanged(nameof(ShowStatusLine));
        OnPropertyChanged(nameof(WorkingStatusMessage));
        OnPropertyChanged(nameof(WaitingStatusMessage));
        OnPropertyChanged(nameof(IsBusyWorking));
    }

    /// <summary>The agent's task list, as of its last todos_set.</summary>
    public RangeObservableCollection<TodoItem> Todos { get; } = [];

    /// <summary>Background shells and subagents this conversation started, oldest first.</summary>
    public ObservableCollection<RunningTaskItem> RunningTasks { get; } = [];

    /// <summary>Session-panel tasks grouped by running subagent, running shell, and finished, newest first.</summary>
    public ObservableCollection<RunningTaskItem> SortedTasks { get; } = [];

    private static readonly TimeSpan TaskCaptureDelay = TimeSpan.FromSeconds(10);
    private DispatcherQueueTimer? _taskCaptureTimer;

    private void ResortTasks()
    {
        var now = DateTimeOffset.Now;
        var wanted = RunningTasks.Where(t => SortedTasks.Contains(t) ||
                (t.IsRunning && now - t.StartedAt >= TaskCaptureDelay))
            .OrderBy(t => !t.IsRunning ? 2 : t.Kind == RunningTaskKind.Subagent ? 0 : 1)
            .ThenByDescending(t => t.StartedAt).ToList();
        for (var i = SortedTasks.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(SortedTasks[i]))
            {
                SortedTasks.RemoveAt(i);
            }
        }

        for (var i = 0; i < wanted.Count; i++)
        {
            var at = SortedTasks.IndexOf(wanted[i]);
            if (at < 0)
            {
                SortedTasks.Insert(i, wanted[i]);
            }
            else if (at != i)
            {
                SortedTasks.Move(at, i);
            }
        }

        string? previousCategory = null;
        foreach (var task in SortedTasks)
        {
            var category = !task.IsRunning ? "Finished" : task.Kind == RunningTaskKind.Subagent ? "Subagent" : "Shell";
            task.CategoryHeading = category == previousCategory ? "" : category;
            previousCategory = category;
        }

        SyncActiveTasks();
    }

    /// <summary>The todos still open, for the tray above the composer.</summary>
    public RangeObservableCollection<TodoItem> OpenTodos { get; } = [];

    public bool HasOpenTodos => OpenTodos.Count > 0;

    /// <summary>The background tasks still running, for the tray above the composer (same capture delay as the panel).</summary>
    public ObservableCollection<RunningTaskItem> ActiveTasks { get; } = [];

    public bool HasActiveTasks => ActiveTasks.Count > 0;

    /// <summary>True while the tray above the composer has anything to show.</summary>
    public bool HasComposerTray => HasOpenTodos || HasActiveTasks;

    private void SyncActiveTasks()
    {
        var wanted = SortedTasks.Where(t => t.IsRunning).ToList();
        if (wanted.SequenceEqual(ActiveTasks))
        {
            return;
        }

        var had = ActiveTasks.Count > 0;
        for (var i = ActiveTasks.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(ActiveTasks[i]))
            {
                ActiveTasks.RemoveAt(i);
            }
        }

        for (var i = 0; i < wanted.Count; i++)
        {
            var at = ActiveTasks.IndexOf(wanted[i]);
            if (at < 0)
            {
                ActiveTasks.Insert(i, wanted[i]);
            }
            else if (at != i)
            {
                ActiveTasks.Move(at, i);
            }
        }

        if (had != ActiveTasks.Count > 0)
        {
            OnPropertyChanged(nameof(HasActiveTasks));
            OnPropertyChanged(nameof(HasComposerTray));
        }
    }

    private readonly Dictionary<string, RunningTaskItem> _tasksByToolUse = [];

    // The pipe Codale's workspace MCP servers reach this chat through (terminals, commands, the panel).
    // One per chat, kept across session restarts (DisposeSessionAsync); it ends with the chat (DisposeAsync),
    // or when the conversation is reset. MCP commands are tracked as background tasks here.
    private TaskPipeServer? _taskPipe;

    /// <summary>The workspace's terminal tabs, readable by the agent's terminal tools; null for a chat without a workspace.</summary>
    public ITerminalSource? Terminals { get; set; }

    /// <summary>Runs an MCP terminal without opening a tab; its output is available in the task peek pane.</summary>
    public void StartBackgroundTerminal(TerminalViewModel terminal)
    {
        var task = new RunningTaskItem
        {
            ToolUseId = "mcp-terminal-" + terminal.Id,
            IsWorkspaceTerminal = true,
            ShellId = terminal.Id,
            Kind = RunningTaskKind.Shell,
            Title = terminal.CommandText ?? "Terminal",
            Description = terminal.CommandName ?? "",
            Header = RunningTaskItem.CommandHeader(terminal.CommandText ?? ""),
        };

        void OnOutput(object? sender, string output) => task.AppendOutput(output);
        void Detach()
        {
            terminal.OutputReceived -= OnOutput;
            terminal.PropertyChanged -= OnChanged;
        }
        void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(TerminalViewModel.Activity) || terminal.Activity == TerminalActivity.Busy) return;
            task.Status = terminal.Activity == TerminalActivity.Error
                ? RunningTaskStatus.Failed : RunningTaskStatus.Completed;
            Detach();
        }

        task.Cancel = () =>
        {
            Detach();
            terminal.Close();
            task.Status = RunningTaskStatus.Ended;
        };
        terminal.OutputReceived += OnOutput;
        terminal.PropertyChanged += OnChanged;
        AddTask(task);
        // MCP runs are explicitly background tasks, so pin them immediately rather than
        // waiting for the CLI's long-running-task capture threshold.
        SortedTasks.Add(task);
        ResortTasks();
        terminal.Toggle();
    }

    /// <summary>The workspace's localhost folder servers, started from the Agent tools flyout.</summary>
    public Codale.Core.Serving.FolderServerHost? FolderServers { get; init; }

    /// <summary>The most recent user prompt in this chat.</summary>
    public string? LastUserPrompt { get =>
        field ?? Items.OfType<UserMessageItem>().LastOrDefault(m => !string.IsNullOrWhiteSpace(m.Text))?.Text; private set;
    }

    /// <summary>The pipe and secret Codale's workspace MCP servers use to reach this chat, created on first use.</summary>
    private (string Pipe, string Token)? EnsureTaskHost()
    {
        if (_taskPipe is null)
        {
            _taskPipe = new TaskPipeServer(new LocalTaskService(Terminals))
            {
                // An agent CLI in a terminal reports its task list and artifacts here (see ServersForTerminalCli).
                PanelPublished = (kind, input) => _dispatcher.TryEnqueue(() =>
                    {
                        if (kind == "todos")
                        {
                            ApplyTodos(input);
                        }
                        else if (kind == "artifact")
                        {
                            RecordAgentArtifact(input);
                        }
                    })
            };
            _taskPipe.Start();
        }

        return (_taskPipe!.PipeName, _taskPipe.Token);
    }

    /// <summary>
    /// The servers an agent CLI running in a terminal gets: the browser and computer servers plus
    /// the tasks server wired to this chat's host, so tasks the CLI starts are listed in the panel.
    /// </summary>
    public IReadOnlyList<McpServerSpec> ServersForTerminalCli()
    {
        if (_mcpSettings is null)
        {
            return [];
        }

        IReadOnlyList<McpServerSpec> servers = WithBrowserControl([.. _mcpSettings.Servers(), .. _mcpSettings.ExtensionServers(out _)]);
        var workingDirectory = ProjectPath;
        if (_mcpSettings.TasksAvailable &&
            EnsureTaskHost() is { } host &&
            _mcpSettings.TaskServerSpecs(host.Pipe, host.Token, workingDirectory, pushToPanel: true) is { Count: > 0 } tasks)
        {
            servers = [.. servers, .. tasks];
        }

        return servers;
    }

    private void StopTaskHost()
    {
        _taskPipe?.Dispose();
        _taskPipe = null;
    }

    /// <summary>The tracked subagent a nested event belongs to, if any.</summary>
    private RunningTaskItem? OwnerOf(string? parentToolUseId) =>
        parentToolUseId is not null && _tasksByToolUse.TryGetValue(parentToolUseId, out var owner) ? owner : null;

    /// <summary>
    /// A subagent is still working: the main agent is waiting on it (or it outlived the turn),
    /// so the composer keeps offering Stop and a stop reaches it.
    /// </summary>
    private bool HasActiveSubagents =>
        RunningTasks.Any(t => t.Kind == RunningTaskKind.Subagent && t.IsRunning);

    /// <summary>Subagents still working, for the status bar.</summary>
    public int ActiveSubagentCount =>
        RunningTasks.Count(t => t.Kind == RunningTaskKind.Subagent && t.IsRunning);

    public string ActiveSubagentText => ActiveSubagentCount == 1 ? "1 agent" : $"{ActiveSubagentCount} agents";

    /// <summary>True while the turn runs or a subagent is still going: the composer shows Stop.</summary>
    public bool ShowStop => IsBusy || HasActiveSubagents || HasRunningSpecialist;

    private void WatchTask(RunningTaskItem task) =>
        task.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(RunningTaskItem.Status) or nameof(RunningTaskItem.IsRunning))
            {
                // A task may finish between timer ticks after crossing the threshold.
                if (!task.IsRunning && DateTimeOffset.Now - task.StartedAt >= TaskCaptureDelay && !SortedTasks.Contains(task))
                {
                    SortedTasks.Add(task);
                }
                ResortTasks();
                NotifySubagents();
                RefreshTaskStatusLine(task);
            }
            else if (e.PropertyName == nameof(RunningTaskItem.LastLine))
            {
                RefreshTaskStatusLine(task);
            }
        };

    private RunningTaskItem? _liveTask;

    /// <summary>"[Task 2] finding file x.png": the newest message from a running task, streamed in the status bar.</summary>
    [ObservableProperty]
    public partial string TaskStatusLine { get; set; } = "";

    private void RefreshTaskStatusLine(RunningTaskItem changed)
    {
        if (changed.IsRunning && changed.LastLine.Length > 0)
        {
            _liveTask = changed;
        }
        else if (ReferenceEquals(_liveTask, changed) && !changed.IsRunning)
        {
            _liveTask = RunningTasks.LastOrDefault(t => t.IsRunning && t.LastLine.Length > 0);
        }

        var index = _liveTask is null ? -1 : RunningTasks.IndexOf(_liveTask);
        TaskStatusLine = index < 0 || _liveTask is null ? "" : $"[Task {index + 1}] {_liveTask.LastLine}";
    }

    private void NotifySubagents()
    {
        OnPropertyChanged(nameof(ShowStop));
        OnPropertyChanged(nameof(ActiveSubagentCount));
        OnPropertyChanged(nameof(ActiveSubagentText));
    }

    private void TrackTaskStart(ToolCallStarted started, ToolCallItem item)
    {
        if (_tasksByToolUse.TryGetValue(started.ParentToolUseId ?? "", out var parent))
        {
            // Streamed and read back from the transcript alike: log each call once.
            if (parent.HasCall(started.ToolUseId))
            {
                return;
            }

            // A subagent's own tool calls are its visible activity.
            parent.AppendOutput($"\n> {item.Verb} {item.Target}".TrimEnd() + "\n");
            parent.AddCall(started.ToolUseId, item.Kind, $"{item.Verb} {item.Target}");
            _subagentCalls[started.ToolUseId] = parent;
            return;
        }

        if (BackgroundTaskDetector.IsSubagentTool(started.ToolName))
        {
            var title = started.Input.ValueKind == JsonValueKind.Object
                && started.Input.TryGetProperty("description", out var d)
                && d.ValueKind == JsonValueKind.String
                ? d.GetString()! : "Subagent";

            var prompt = started.Input.ValueKind == JsonValueKind.Object
                && started.Input.TryGetProperty("prompt", out var p)
                && p.ValueKind == JsonValueKind.String
                ? p.GetString()! : "";

            AddTask(new RunningTaskItem
            {
                ToolUseId = started.ToolUseId,
                Kind = RunningTaskKind.Subagent,
                Title = title,
                StartedAt = started.Timestamp ?? DateTimeOffset.Now,
                Header = string.IsNullOrWhiteSpace(prompt) ? "" : RunningTaskItem.PromptHeader(prompt),
                Prompt = prompt.Trim(),
            });
        }
        else if (started.TrackAsSessionTask || BackgroundTaskDetector.IsBackgroundLaunch(started.ToolName, started.Input))
        {
            AddTask(new RunningTaskItem
            {
                ToolUseId = started.ToolUseId,
                Kind = RunningTaskKind.Shell,
                Title = item.Command.Trim(),
                Description = started.Input.ValueKind == JsonValueKind.Object
                    && started.Input.TryGetProperty("description", out var shellDescription)
                    && shellDescription.ValueKind == JsonValueKind.String
                    ? shellDescription.GetString()!.Trim() : "",
                StartedAt = started.Timestamp ?? DateTimeOffset.Now,
                Header = RunningTaskItem.CommandHeader(item.Command),
            });
        }
        else if (started.ToolName == "KillShell" && FindShell(BackgroundTaskDetector.ShellIdOf(started.Input)) is { } killed)
        {
            killed.Status = RunningTaskStatus.Ended;
        }
    }

    /// <summary>Claude streams a background task's output to a tasks folder under %TEMP%/claude; its events never name the file.</summary>
    private static string? FindClaudeTaskOutput(string taskId)
    {
        try
        {
            var root = Path.Combine(Path.GetTempPath(), "claude");
            return taskId.Length == 0 || taskId.IndexOfAny(['/', '\\', '.']) >= 0 || !Directory.Exists(root)
                ? null
                : Directory.EnumerateFiles(root, taskId + ".output", SearchOption.AllDirectories)
                .Where(f => Path.GetFileName(Path.GetDirectoryName(f)) == "tasks")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The CLI's own id for a background task lets it be stopped, and its notification is what ends it.</summary>
    private void ApplyBackgroundTask(BackgroundTaskChanged changed)
    {
        RunningTaskItem? task = null;
        if (changed.ToolUseId is { Length: > 0 } toolUseId && _tasksByToolUse.TryGetValue(toolUseId, out var byTool))
        {
            task = byTool;
        }

        task ??= RunningTasks.FirstOrDefault(t => t.RuntimeId == changed.TaskId);

        // A shell the CLI moved to the background by itself (a long build) was launched by an
        // ordinary tool call; that call carries the command the peek pane should show.
        var command = changed.ToolUseId is { } launchId
            && _toolCalls.TryGetValue(launchId, out var launch)
            && BackgroundTaskDetector.IsShellTool(launch.ToolName)
            && !string.IsNullOrWhiteSpace(launch.Command)
            ? launch.Command.Trim() : null;

        if (task is null)
        {
            task = new RunningTaskItem
            {
                ToolUseId = changed.ToolUseId ?? $"task:{changed.TaskId}",
                Kind = RunningTaskKind.Shell,
                Title = command ?? (string.IsNullOrWhiteSpace(changed.Prompt) ? $"Task {changed.TaskId}" : changed.Prompt.Trim()),
                StartedAt = DateTimeOffset.Now,
                Header = command is not null ? RunningTaskItem.CommandHeader(command)
                    : string.IsNullOrWhiteSpace(changed.Prompt) ? "" : RunningTaskItem.PromptHeader(changed.Prompt),
                Prompt = changed.Prompt?.Trim() ?? "",
                RuntimeId = changed.TaskId,
                LaunchedInBackground = true,
            };
            AddTask(task);
        }

        task.RuntimeId = changed.TaskId;
        task.LaunchedInBackground = true;

        // A subagent's .output file stays empty; its transcript is what shows its work.
        if (task.IsShell)
        {
            task.OutputPath ??= FindClaudeTaskOutput(changed.TaskId);
        }
        else
        {
            WatchSubagentTranscripts();
        }

        if (task.Header.Length == 0 && command is not null)
        {
            task.Header = RunningTaskItem.CommandHeader(command);
        }
        else if (changed.Prompt is { Length: > 0 } prompt && task.Header.Length == 0)
        {
            task.Header = RunningTaskItem.PromptHeader(prompt);
            task.Prompt = prompt.Trim();
        }

        task.Status = changed.Status switch
        {
            null => RunningTaskStatus.Running,
            "completed" => RunningTaskStatus.Completed,
            "failed" => RunningTaskStatus.Failed,
            _ => RunningTaskStatus.Ended,
        };
    }

    /// <summary>Tool calls a subagent made, so their results land in its log.</summary>
    private readonly Dictionary<string, RunningTaskItem> _subagentCalls = [];

    private void TrackTaskCompleted(ToolCallCompleted completed)
    {
        if (_subagentCalls.Remove(completed.ToolUseId, out var owner) && !string.IsNullOrWhiteSpace(completed.ResultText))
        {
            var result = completed.ResultText.Trim();
            var shown = result.Length > 1500 ? result[..1500] + "\n… (truncated)" : result;
            owner.AppendOutput(shown + "\n");
            owner.CompleteCall(completed.ToolUseId, shown, completed.IsError);
        }
        else
        {
            owner?.CompleteCall(completed.ToolUseId, null, completed.IsError);
        }

        if (_tasksByToolUse.TryGetValue(completed.ToolUseId, out var task))
        {
            // A backgrounded subagent's tool result is only the launch receipt; its notification ends it.
            if (!task.IsShell && !completed.IsError
                && (task.LaunchedInBackground || completed.ResultText?.StartsWith("Async agent launched", StringComparison.Ordinal) == true))
            {
                // The receipt names the agent: enough to stop it and read its transcript
                // even if the CLI's task_started event never arrives.
                task.LaunchedInBackground = true;
                task.RuntimeId ??= BackgroundTaskDetector.ParseAgentId(completed.ResultText);
                if (task.RuntimeId is not null && !IsCodexSession)
                {
                    WatchSubagentTranscripts();
                }

                return;
            }

            if (task.IsShell && IsCodexSession && !task.LaunchedInBackground)
            {
                task.Status = completed.IsError ? RunningTaskStatus.Failed : RunningTaskStatus.Completed;
                if (completed.ResultText is { Length: > 0 } output)
                    task.AppendOutput(output);
            }
            else if (task.IsShell)
            {
                // Completion of a background launch only means it started.
                var (id, path) = BackgroundTaskDetector.ParseLaunchResult(completed.ResultText);
                task.ShellId = id;
                task.OutputPath = path;
                if (completed.IsError)
                {
                    task.Status = RunningTaskStatus.Failed;
                }
            }
            else
            {
                task.Status = completed.IsError ? RunningTaskStatus.Failed : RunningTaskStatus.Completed;
                if (completed.ResultText is { Length: > 0 } summary)
                {
                    task.AppendOutput("\n" + summary);
                    task.AddText(summary);
                }
            }

            return;
        }

        // BashOutput results feed a shell's log when there is no file to tail.
        if (_toolCalls.TryGetValue(completed.ToolUseId, out var call)
            && call.ToolName == "BashOutput"
            && FindShell(BackgroundTaskDetector.ShellIdOf(call.Input)) is { OutputPath: null } shell
            && completed.ResultText is { Length: > 0 } text)
        {
            shell.AppendOutput(text + "\n");
        }
    }

    /// <summary>A subagent's prose or reasoning, into its log once however many ways it arrives.</summary>
    private static void LogSubagentWords(RunningTaskItem subagent, string? words, bool isThinking)
    {
        if (string.IsNullOrWhiteSpace(words) || !subagent.MarkTextSeen((isThinking ? "[thinking] " : "") + words))
        {
            return;
        }

        if (isThinking)
        {
            subagent.AppendOutput($"\n[thinking] {words.Trim()}\n");
        }
        else
        {
            subagent.AppendOutput($"\n{words.Trim()}\n");
            subagent.AddText(words);
        }
    }

    private DispatcherQueueTimer? _transcriptTimer;

    /// <summary>
    /// Claude's background subagents stream nothing to the parent session: their tool calls
    /// and words are read back from their transcripts, once a second, while any of them runs.
    /// </summary>
    private void WatchSubagentTranscripts()
    {
        if (IsCodexSession)
        {
            return;
        }

        if (_transcriptTimer is null)
        {
            _transcriptTimer = _dispatcher.CreateTimer();
            _transcriptTimer.Interval = TimeSpan.FromSeconds(1);
            _transcriptTimer.Tick += (_, _) => FeedSubagentTranscripts();
        }

        if (!_transcriptTimer.IsRunning)
        {
            _transcriptTimer.Start();
        }
    }

    private void FeedSubagentTranscripts()
    {
        var pending = RunningTasks
            .Where(t => t is { Kind: RunningTaskKind.Subagent, LaunchedInBackground: true, RuntimeId: not null, TranscriptDrained: false })
            .ToList();

        if (pending.Count == 0 || _session?.SessionId is not { Length: > 0 } sessionId)
        {
            _transcriptTimer?.Stop();
            return;
        }

        foreach (var task in pending)
        {
            // Sampled before the read: a task that ended gets one last full read, then rests.
            var ended = !task.IsRunning;
            task.TranscriptPath ??= SubagentTranscript.Find(CodaleAccount.ClaudeHome, sessionId, task.RuntimeId!);
            if (task.TranscriptPath is { } path)
            {
                foreach (var line in ReadNewTranscriptLines(task, path))
                {
                    foreach (var step in SubagentTranscript.Parse(line))
                    {
                        ApplySubagentStep(task, step);
                    }
                }
            }

            task.TranscriptDrained = ended;
        }
    }

    /// <summary>Complete lines appended since the last read; a half-written last line waits for the next.</summary>
    private static List<string> ReadNewTranscriptLines(RunningTaskItem task, string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length <= task.TranscriptOffset)
            {
                return [];
            }

            stream.Seek(task.TranscriptOffset, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
            var text = task.TranscriptRemainder + reader.ReadToEnd();
            task.TranscriptOffset = stream.Length;

            var cut = text.LastIndexOf('\n');
            task.TranscriptRemainder = cut < 0 ? text : text[(cut + 1)..];
            return cut < 0 ? [] : [.. text[..cut].Split('\n', StringSplitOptions.RemoveEmptyEntries)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private void ApplySubagentStep(RunningTaskItem task, SubagentStep step)
    {
        switch (step)
        {
            case SubagentToolUse use:
                var started = new ToolCallStarted
                {
                    ToolUseId = use.Id,
                    ToolName = use.Name,
                    Input = use.Input,
                    ParentToolUseId = task.ToolUseId,
                };
                TrackTaskStart(started, CreateToolCall(use.Id, use.Name, use.Input));
                break;

            case SubagentToolResult result when _subagentCalls.ContainsKey(result.Id):
                TrackTaskCompleted(new ToolCallCompleted { ToolUseId = result.Id, ResultText = result.Text, IsError = result.IsError });
                break;

            case SubagentText words:
                LogSubagentWords(task, words.Text, words.IsThinking);
                break;
        }
    }

    /// <summary>
    /// Sessions whose runtime tracks its own tasks are asked for the list
    /// every couple of seconds: their detached shells announce themselves in no event,
    /// and a shell that exits or is killed elsewhere would otherwise stay "running".
    /// </summary>
    private async Task PollTasksAsync(IAgentSession session)
    {
        var everSeen = false;
        var idleDelayMs = 2000;
        var failures = 0;

        while (ReferenceEquals(_session, session))
        {
            try
            {
                // The collection belongs to the UI thread; read it there.
                var watchedNow = await OnUiAsync(() => RunningTasks
                    .Where(t => t.IsPeeked && t.OutputPath is null && t.RuntimeId is not null)
                    .ToList()) ?? [];

                // Quicker while someone is watching a log.
                await Task.Delay(watchedNow.Count > 0 ? 1000 : idleDelayMs);

                // SessionEnded clears IsConnected for good: a dead session has nothing to list.
                if (!ReferenceEquals(_session, session) || !IsConnected)
                {
                    break;
                }

                var list = await session.ListTasksAsync();

                // Shells with no log file (PTY-attached) only expose a rolling tail.
                foreach (var watched in watchedNow)
                {
                    if (await session.GetTaskOutputAsync(watched.RuntimeId!) is { } snapshot)
                    {
                        _dispatcher.TryEnqueue(() => watched.SetSnapshot(snapshot));
                    }
                }

                failures = 0;

                // Nothing tracked, nothing ever tracked: back the idle probe off to 8s so a
                // session that never starts anything stops costing two calls a second for
                // the tab's whole life. Discovery latency of a few seconds is fine for a
                // detached shell announcing itself.
                if (list.Count == 0 && !everSeen)
                {
                    idleDelayMs = Math.Min(idleDelayMs * 2, 8000);
                    continue;
                }

                everSeen = true;
                idleDelayMs = 2000;
                _dispatcher.TryEnqueue(() =>
                {
                    if (ReferenceEquals(_session, session))
                    {
                        ApplyRuntimeTasks(list);
                    }
                });
            }
            catch (Exception)
            {
                // The session was dying under the call, or the CLI stopped answering: a few
                // failures in a row end the poll rather than spin on a dead pipe.
                if (++failures >= 5)
                {
                    break;
                }
            }
        }
    }

    private Task<T> OnUiAsync<T>(Func<T> read)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = _dispatcher.TryEnqueue(() =>
        {
            try
            {
                done.SetResult(read());
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        });

        if (!queued)
        {
            done.SetResult(default!);
        }

        return done.Task;
    }

    private void ApplyRuntimeTasks(IReadOnlyList<AgentTaskInfo> list)
    {
        var listed = new HashSet<string>();

        foreach (var info in list)
        {
            var task = RunningTasks.FirstOrDefault(t => t.RuntimeId == info.Id)
                ?? (info.ToolCallId is { } call && _tasksByToolUse.TryGetValue(call, out var byCall) ? byCall : null);

            if (task is null)
            {
                var kind = info.Kind == AgentTaskKind.Shell ? RunningTaskKind.Shell : RunningTaskKind.Subagent;
                var trimmedTitle = info.Title.Trim();
                task = RunningTasks.FirstOrDefault(t => !t.IsWorkspaceTerminal && t.IsRunning && t.Kind == kind && t.Title == trimmedTitle && t.RuntimeId is null);
            }

            if (task is null)
            {
                task = new RunningTaskItem
                {
                    ToolUseId = info.ToolCallId ?? $"runtime:{info.Id}",
                    Kind = info.Kind == AgentTaskKind.Shell ? RunningTaskKind.Shell : RunningTaskKind.Subagent,
                    Title = info.Title.Trim(),
                    StartedAt = info.StartedAt,
                };
                if (task.IsShell)
                {
                    var launched = info.ToolCallId is { } callId
                        && _toolCalls.TryGetValue(callId, out var launch)
                        && BackgroundTaskDetector.IsShellTool(launch.ToolName)
                        && !string.IsNullOrWhiteSpace(launch.Command)
                        ? launch.Command : task.Title;
                    task.Header = RunningTaskItem.CommandHeader(launched);
                }

                AddTask(task);
            }

            listed.Add(info.Id);
            task.RuntimeId = info.Id;
            task.Pid = info.Pid;
            task.ShellId ??= info.Kind == AgentTaskKind.Shell ? info.Id : null;
            task.OutputPath ??= info.LogPath;

            task.Status = info.State switch
            {
                AgentTaskState.Running => RunningTaskStatus.Running,
                AgentTaskState.Completed => RunningTaskStatus.Completed,
                AgentTaskState.Failed => RunningTaskStatus.Failed,
                _ => RunningTaskStatus.Ended,
            };

            if (info.Kind == AgentTaskKind.Subagent && info.LatestText is { Length: > 0 } text && task.LastRuntimeText != text)
            {
                task.LastRuntimeText = text;
                task.AppendOutput("\n" + text);
                task.AddText(text);
            }
        }

        // A task the runtime no longer lists has been removed or has exited.
        foreach (var gone in RunningTasks.Where(t => t.IsRunning && t.RuntimeId is { } id && !listed.Contains(id)))
        {
            gone.Status = RunningTaskStatus.Ended;
        }
    }

    /// <summary>
    /// Stops a task through the runtime; if it refuses, kills the shell's process tree
    /// directly. Background shells outlive Stop (which only ends the turn), so this is
    /// the way to end a dev server without asking the agent to.
    /// </summary>
    public async Task StopTaskAsync(RunningTaskItem task)
    {
        if (task.Cancel is { } cancel)
        {
            cancel();
            return;
        }

        if (task.RuntimeId is not { } id || _session is not { } session || !task.IsRunning)
        {
            return;
        }

        task.IsStopping = true;
        var stopped = await session.CancelTaskAsync(id);

        if (!stopped && task.Pid is { } pid)
        {
            stopped = KillTaskProcess(pid, task.StartedAt);
        }

        if (stopped)
        {
            task.Status = RunningTaskStatus.Ended;
        }

        task.IsStopping = false;
    }

    /// <summary>
    /// Kills the process a task was listed with. Pids are recycled, so a process that
    /// started after the task did is somebody else's and is left alone. True when the
    /// task's process is gone afterwards.
    /// </summary>
    private static bool KillTaskProcess(int pid, DateTimeOffset taskStartedAt)
    {
        try
        {
            using var process = Process.GetProcessById(pid);

            // Slack for the CLI's clock against the process creation time.
            if (process.StartTime > taskStartedAt.LocalDateTime.AddSeconds(30))
            {
                return true;
            }

            process.Kill(entireProcessTree: true);
            return true;
        }
        catch (ArgumentException)
        {
            // Already gone: that is the outcome asked for.
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private RunningTaskItem? FindShell(string? shellId) =>
        shellId is null ? null : RunningTasks.FirstOrDefault(t => t.IsShell && t.ShellId == shellId);

    private void AddTask(RunningTaskItem task)
    {
        _tasksByToolUse[task.ToolUseId] = task;
        RunningTasks.Add(task);
        ResortTasks();
        WatchTask(task);
        if (_taskCaptureTimer is null)
        {
            _taskCaptureTimer = _dispatcher.CreateTimer();
            _taskCaptureTimer.Interval = TimeSpan.FromSeconds(1);
            _taskCaptureTimer.Tick += (_, _) =>
            {
                ResortTasks();
                if (!RunningTasks.Any(t => t.IsRunning && !SortedTasks.Contains(t)))
                {
                    _taskCaptureTimer.Stop();
                }
            };
        }
        _taskCaptureTimer.Start();
        NotifySubagents();
    }

    /// <summary>Whatever was still running has lost its process: mark it ended.</summary>
    private void EndAllTasks()
    {
        foreach (var t in RunningTasks.Where(t => t.IsRunning && !t.IsWorkspaceTerminal))
        {
            t.Status = RunningTaskStatus.Ended;
        }
    }

    private void ClearTasks()
    {
        foreach (var task in RunningTasks.ToList())
        {
            if (task.IsWorkspaceTerminal && task.IsRunning) task.Cancel?.Invoke();
            RunningTasks.Remove(task);
            ResortTasks();
            _tasksByToolUse.Remove(task.ToolUseId);
            if (ReferenceEquals(_liveTask, task))
            {
                _liveTask = null;
            }
        }

        _liveTask ??= RunningTasks.LastOrDefault(t => t.IsRunning && t.LastLine.Length > 0);
        TaskStatusLine = _liveTask is null ? "" : $"[Task {RunningTasks.IndexOf(_liveTask) + 1}] {_liveTask.LastLine}";
    }

    /// <summary>Plans this conversation produced - proposed in chat or written to disk - newest first.</summary>
    public ObservableCollection<SessionArtifact> Artifacts { get; } = [];

    /// <summary>
    /// A proposal took over a listed plan's entry (the plan-file takeover): raised so a
    /// view showing the old plan - the artifact tab - can follow the replacement.
    /// </summary>
    public event EventHandler<(SessionArtifact OldPlan, SessionArtifact NewPlan)>? PlanReplaced;

    /// <summary>Files staged in the composer for the next turn.</summary>
    public ObservableCollection<ComposerAttachment> Attachments { get; } = [];

    /// <summary>Rows for the composer's autocomplete popup, recomputed from the draft.</summary>
    public ObservableCollection<SuggestionItem> Suggestions { get; } = [];

    public bool HasAttachments => Attachments.Count > 0;

    /// <summary>Slash commands both the Claude and Codex CLIs understand, with what each does.</summary>
    public static IReadOnlyList<(string Name, string Description)> SlashCommands { get; } =
    [
        ("clear", "Start a fresh conversation and clear the context"),
        ("compact", "Summarize the conversation to free up context"),
        ("diff", "Show the changes made in the working tree"),
        ("init", "Create an AGENTS.md / CLAUDE.md guide for this project"),
        ("mcp", "List the connected MCP servers and their tools"),
        ("model", "Choose the model for this session"),
        ("permissions", "View or change what the agent may do without asking"),
        ("resume", "Pick up a previous conversation"),
        ("review", "Review the current changes for problems"),
        ("status", "Show session, model and usage details"),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TaskSummary))]
    public partial int TasksDone { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TaskSummary))]
    public partial int TasksTotal { get; set; }

    /// <summary>Progress line for the status bar, e.g. "2/5 tasks".</summary>
    public string TaskSummary => TasksTotal == 0 ? "no tasks" : $"{TasksDone}/{TasksTotal} tasks";

    /// <summary>What the agent says it is working on right now, for the status bar tooltip.</summary>
    public string? ActiveTask => Todos.FirstOrDefault(t => t.Status == TodoStatus.InProgress)?.Content;

    /// <summary>
    /// What the agent is doing this moment - "Thinking", "Running dotnet build",
    /// "Loading tools" - for the bottom status line. Null between steps.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusDetail))]
    public partial string? CurrentActivity { get; set; }

    /// <summary>The call <see cref="CurrentActivity"/> describes, so its result can clear it.</summary>
    private string? _activityToolId;

    /// <summary>The status line's detail: the step in flight, else the task the agent says it is on.</summary>
    public string? StatusDetail => _preparingTask is not null ? null
        : _activeTurn is { LiveStage.Length: > 0 } turn ? turn.LiveStage
        : CurrentActivity is { Length: > 0 } activity ? activity : ActiveTask;

    private void SetActivity(string? activity, string? toolUseId)
    {
        CurrentActivity = activity is { Length: > 90 } ? activity[..90] + "…" : activity;
        _activityToolId = toolUseId;
    }

    /// <summary>Raised after every completed turn, so git and the diff can be refreshed.</summary>
    public event EventHandler? TurnFinished;

    /// <summary>
    /// Raised when a prompt is sent, before the agent can act on it: the workspace notes the
    /// working tree, so edits the agent makes through the shell (which report no FileChange)
    /// are still listed under this prompt at turn end.
    /// </summary>
    public event EventHandler? PromptStarted;

    /// <summary>
    /// Raised mid-turn whenever a tool reports a file change, so the file tree can
    /// pick up creations while the turn is still running - turn end would be too
    /// late to feel responsive.
    /// </summary>
    public event EventHandler? FilesChanged;

    /// <summary>Raised when the session id or running state changes, for persistence.</summary>
    public event EventHandler? SessionStateChanged;

    [ObservableProperty]
    public partial string Draft { get; set; } = "";

    /// <summary>
    /// Notice pinned above the composer (denials and the like): it must sit where the
    /// reader is looking, not at the bottom of the transcript. Null when dismissed;
    /// cleared on the next send.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasComposerNotice))]
    public partial NoticeItem? ComposerNotice { get; set; }

    public bool HasComposerNotice => ComposerNotice is not null;


    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusyWorking))]
    [NotifyPropertyChangedFor(nameof(ShowStatusLine))]
    [NotifyPropertyChangedFor(nameof(ShowStop))]
    [NotifyPropertyChangedFor(nameof(CanChangeMode))]
    [NotifyPropertyChangedFor(nameof(CanPickModel))]
    [NotifyPropertyChangedFor(nameof(HasConversation))]
    public partial bool IsBusy { get; set; }

    /// <summary>
    /// The agent CLI running in a terminal tab that this headless session stands for, or null for a real chat.
    /// It never connects to the Claude CLI and has no tab: it only holds what the CLI reports (tasks, artifacts,
    /// changes) so the panel can mirror it, with the model, effort, mode and provider choices locked.
    /// </summary>
    public Codale.Agents.CliDescriptor? TerminalCli { get; init; }

    internal string TerminalLaunchKey { get; } = Guid.NewGuid().ToString("N");

    /// <summary>True for a terminal CLI's session, which gets the simple panel.</summary>
    public bool IsTerminalSession => TerminalCli is not null;

    /// <summary>Chat configuration can change between turns and outside connection setup.</summary>
    public bool CanChangeMode => !IsBusy && !IsTerminalSession && !IsConnecting && !IsPreparingTurn;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeMode))]
    [NotifyPropertyChangedFor(nameof(CanPickModel))]
    public partial bool IsPreparingTurn { get; private set; }

    /// <summary>
    /// True once a CLI-reported model catalogue is in hand. The model and effort pickers
    /// stay disabled until then, so a click never shows the documented stand-in list
    /// instead of the models this CLI can actually run.
    /// </summary>
    public bool HasModelCatalog { get; private set; }

    /// <summary>The model and effort chips unlock when the session can take changes and the catalogue has landed.</summary>
    public bool CanPickModel => CanChangeMode;

    /// <summary>Running a turn without waiting on anyone: the tab's blue dot. Waiting shows amber instead.</summary>
    public bool IsBusyWorking => (IsBusy || HasRunningSpecialist) && !IsWaitingForYou;

    /// <summary>The status line above the composer: while a turn runs or waits on the reader.</summary>
    public bool ShowStatusLine => IsBusy || HasRunningSpecialist || IsWaitingForYou;

    [ObservableProperty]
    public partial bool IsConnected { get; set; }

    public const string DefaultPlaceholder = "Ask anything…  / for commands, @ to mention a file";

    /// <summary>The CLI's guess at the next prompt; shown as the composer's placeholder until the user types or sends.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ComposerPlaceholder))]
    [NotifyPropertyChangedFor(nameof(ShowSuggestionHint))]
    public partial string? NextPromptSuggestion { get; set; }

    public string ComposerPlaceholder => NextPromptSuggestion is { Length: > 0 } s ? s : DefaultPlaceholder;

    /// <summary>The "Tab" cue beside a suggestion: only while the composer is empty, so typing hides it.</summary>
    public bool ShowSuggestionHint => NextPromptSuggestion is { Length: > 0 } && Draft.Length == 0;

    partial void OnDraftChanged(string value)
    {
        OnPropertyChanged(nameof(ShowSuggestionHint));


    }

    /// <summary>Puts the suggestion into the composer for editing or sending; false when there is none or the user already typed.</summary>
    public bool AcceptSuggestion()
    {
        if (NextPromptSuggestion is not { Length: > 0 } suggestion || Draft.Length > 0)
        {
            return false;
        }

        Draft = suggestion;
        NextPromptSuggestion = null;
        return true;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModeDisplayText))]
    public partial string PermissionMode { get; set; } = "auto";

    /// <summary>The mode a fresh chat starts in when Settings does not say otherwise: Auto.</summary>
    public const string DefaultMode = "auto";

    /// <summary>
    /// The host's own mode: the agent explains and changes nothing. No CLI has it, so
    /// the session runs in <see cref="CliMode"/>'s "manual" - every acting tool comes to
    /// the host for approval - and the host denies each one; turns carry the
    /// explain-only instruction (<see cref="UserTurn.AskOnly"/>).
    /// </summary>
    public const string AskMode = AgentModePolicy.Ask;

    public bool IsAskMode => PermissionMode == AskMode;

    /// <summary>Full is YOLO: the agent runs unattended, and nothing it does waits for a confirmation.</summary>
    public bool IsFullMode => AgentModePolicy.IsFullMode(PermissionMode);

    /// <summary>
    /// Codale's own automatic mode: the CLI runs with edits accepted and Codale answers its approvals.
    /// </summary>
    // NOTE: the CLI's own "auto" classifier is not used. The CLI runs on acceptEdits and Codale
    // answers its approvals: reads and edits pass, shell goes through the host's risk analyzer
    // (safe runs, risky asks), MCP tools through the MCP risk notes (see CliMode).
    public const string AutomaticMode = AgentModePolicy.Automatic;

    public bool IsAutomaticMode => PermissionMode == AutomaticMode;

    /// <summary>Modes only the host knows; the CLI is handed <see cref="CliMode"/> instead.</summary>
    public static bool IsHostMode(string mode) => AgentModePolicy.IsHostMode(mode);

    /// <summary>
    /// What to hand the CLI for a host mode: ask and automatic run on "manual", and
    /// Full (stored as "auto" or "dontAsk") on "bypassPermissions" - Claude's own "auto" is a
    /// classifier that can still deny or ask, which Full must never do.
    /// </summary>
    public static string CliMode(string mode) => AgentModePolicy.ToCli(mode);

    /// <summary>True when the CLI reporting <paramref name="reported"/> is just the CLI half of host mode <paramref name="hostMode"/>.</summary>
    private static bool RidesOn(string hostMode, string reported) => AgentModePolicy.RepresentsHostMode(hostMode, reported);

    /// <summary>The chip label for the raw CLI mode vocabulary.</summary>
    public string ModeDisplayText => ModeDisplay(PermissionMode);

    /// <summary>Human words for the CLI's mode names; unknown ids stay as they are.</summary>
    public static string ModeDisplay(string mode) => mode switch
    {
        AskMode => "Ask",
        AutomaticMode => "Auto",
        "" => "Default",
        "plan" => "Plan",
        "manual" or "default" => "Interactive",
        "acceptEdits" => "Accept edits",
        "auto" or "dontAsk" or "bypassPermissions" => "Full",
        _ => mode,
    };

    /// <summary>The mode chip's icon: a speech bubble, a lightbulb, a map, a hand, a pencil, a bolt.</summary>
    public string ModeGlyph => PermissionMode switch
    {
        AskMode => "\uE8BD",
        AutomaticMode => "\uE82F",
        "" => "",
        "plan" => "\uE707",
        "manual" or "default" => "\uE7C9",
        "acceptEdits" => "\uE70F",
        _ => "\uE945",
    };

    partial void OnPermissionModeChanged(string value)
    {
        // A mode Codale does not offer (the CLI's acceptEdits, from an old default or a CLI
        // suggestion) would show a chip the menu has no entry for: it becomes Interactive.
        if (AgentModePolicy.ToSupported(value) is var supported && supported != value)
        {
            PermissionMode = supported;
            return;
        }

        // Leaving ask in any direction ends Auto's hold on it.
        if (value != AskMode)
        {
            _modeRestore.AskTurnFromAuto = false;
        }

        OnPropertyChanged(nameof(IsAskMode));
        OnPropertyChanged(nameof(IsAutomaticMode));
        OnPropertyChanged(nameof(ModeGlyph));
        OnPropertyChanged(nameof(ModeDisplayText));
    }

    /// <summary>
    /// Records a permission mode and applies it to the current CLI when connected.
    /// </summary>
    public Task SetPermissionModeAsync(string mode, bool remember = false)
    {
        if (!CanChangeMode) return Task.CompletedTask;
        mode = IsHostMode(mode) ? mode : AgentModePolicy.ToSupported(AgentPermissionMode.Normalize(mode));

        // An explicit pick supersedes any pending restore, even when the chip already shows it.
        _modeSelectionVersion++;
        _modeRestore.Clear();
        _modeRestore.AskTurnFromAuto = false;
        if (remember) _smart.Settings.SetDefaultMode(CliId, mode);

        var previous = CliMode(PermissionMode);
        PermissionMode = mode;
        return previous == CliMode(mode) ? Task.CompletedTask : QueuePermissionModeSwitch(mode);
    }

    private Task QueuePermissionModeSwitch(string mode, bool restartOnFailure = true) => QueueSessionConfigurationAsync(async session =>
    {
        var cliMode = CliMode(mode);
        if (cliMode != CliMode(PermissionMode)) return;
        try
        {
            if (await session.TrySetPermissionModeAsync(cliMode)) return;
        }
        catch (Exception)
        {
            // Reconnect with the selected mode when the live control request fails.
        }
        if (restartOnFailure && !IsBusy && ReferenceEquals(session, _session) && cliMode == CliMode(PermissionMode))
        {
            await RestartWithCurrentConfigAsync();
        }
    });

    private Task _sessionConfiguration = Task.CompletedTask;

    // All callers run on the UI thread. Keep provider control requests in selection order.
    private Task QueueSessionConfigurationAsync(Func<IAgentSession, Task> apply)
    {
        var session = _session;
        if (!IsConnected || session is null) return Task.CompletedTask;
        return _sessionConfiguration = ApplyAsync(_sessionConfiguration);

        async Task ApplyAsync(Task previous)
        {
            await previous;
            if (!ReferenceEquals(session, _session)) return;
            try
            {
                await apply(session);
            }
            catch (Exception ex)
            {
                ShowCliNotice(new NoticeItem { Text = $"Could not update the session: {ex.Message}", Severity = NoticeSeverity.Error });
            }
        }
    }

    private async Task WaitForSessionConfigurationAsync()
    {
        while (_sessionConfiguration is { IsCompleted: false } pending) await pending;
    }

    /// <summary>
    /// Model the user picked in the session card: an alias or a full id. Null hands the
    /// choice to the CLI's own default. Passed to the CLI on every connect.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModelDisplay))]
    [NotifyPropertyChangedFor(nameof(CurrentTier))]
    public partial string? RequestedModel { get; set; }

    /// <summary>
    /// Reasoning effort the user picked. Null means the CLI default; the CLI only
    /// accepts its own vocabulary, so connects clamp through the option records.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentTier))]
    public partial string? RequestedEffort { get; set; }

    /// <summary>
    /// Shows the model and effort configured for the next turn.
    /// </summary>
    public string ModelDisplay => FormatModelSelection(
        _session is null ? RequestedModel : _sessionModel,
        _session is null ? ClampEffort(RequestedEffort) : _liveEffort ?? _reportedEffort);

    private static string FormatModelSelection(string? model, string? effort) =>
        $"{(string.IsNullOrWhiteSpace(model) ? "CLI" : model)} · {(string.IsNullOrWhiteSpace(effort) ? "CLI effort" : effort)}";

    /// <summary>
    /// The model or effort to hand the CLI: the pick, else null so the CLI uses its own
    /// default (including a settings.json model or effortLevel).
    /// </summary>
    private static string? LaunchValue(string? requested) =>
        requested is { Length: > 0 } ? requested : null;

    private string? ClampEffort(string? effort) => IsCodexSession
        ? Codale.Agents.Codex.CodexSessionOptions.ClampEffort(effort)
        : ClaudeSessionOptions.ClampEffort(effort);

    /// <summary>Models the session reports, for the session card's picker.</summary>
    public IReadOnlyList<AgentModelInfo> AvailableModels { get; private set; } = [];

    /// <summary>
    /// The model picker's tiers. Lite and Flash run the fast ("flash") model, Pro and
    /// Plus the capable ("pro") one, each at its tier's effort; CLI hands the choice to
    /// the CLI. Which model plays flash and pro comes from settings, guessed from the
    /// catalogue when unset.
    /// </summary>
    public static readonly string[] ModelTiers = ["cli", "lite", "flash", "pro", "plus"];

    public static string TierTitle(string tier) => tier switch
    {
        "lite" => "Lite",
        "flash" => "Flash",
        "pro" => "Pro",
        "plus" => "Plus",
        _ => "CLI",
    };

    /// <summary>The model id playing the fast tier for this CLI: the setting, else a guess from the catalogue.</summary>
    public string? FlashModel => ModelForTier("flash");

    /// <summary>The model id playing the capable tier for this CLI: the setting, else a guess from the catalogue.</summary>
    public string? ProModel => ModelForTier("pro");

    private string? ModelForTier(string tier)
    {
        // A BYOK provider serves only its own flash / pro models: the CLI's tier settings and
        // catalogue name models it rejects ("Unknown Model"). Pro falls back to flash.
        if (_endpointSettings?.IsActive(EndpointName, openAiCompatible: IsCodexSession) == true)
        {
            var models = EndpointModels();
            var pick = tier == "pro" ? models.FirstOrDefault(m => !m.IsDefault) : null;
            return (pick ?? models.FirstOrDefault())?.Id;
        }

        // The CLI's own login is an account entry; signed-in accounts carry an AccountId, so prefer
        // the id-less one but accept any account of this CLI rather than dropping the Flash/Pro pick.
        var account = _smart.Settings.FindByok(EndpointName)
            ?? _smart.Settings.ByokProviders.FirstOrDefault(p => p.IsAccount && p.CliId == CliId && p.AccountId.Length == 0)
            ?? _smart.Settings.ByokProviders.FirstOrDefault(p => p.IsAccount && p.CliId == CliId);
        var configured = account is { IsAccount: true } ? account.ModelForTier(tier) : null;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        string[] fastHints = ["flash", "lite", "mini", "haiku", "luna", "small"];
        string[] proHints = ["pro", "max", "opus", "ultra", "big"];
        var hints = tier == "flash" ? fastHints : proHints;

        static string Name(AgentModelInfo model) => $"{model.Id} {model.DisplayName}";
        var hinted = AvailableModels.FirstOrDefault(model => hints.Any(hint => Name(model).Contains(hint, StringComparison.OrdinalIgnoreCase)));
        if (hinted is not null)
        {
            return hinted.Id;
        }

        // No name hints: flash stays on the CLI's own model; pro takes the catalogue's default.
        return tier == "pro"
            ? (AvailableModels.FirstOrDefault(m => m.IsDefault) ?? AvailableModels.FirstOrDefault())?.Id
            : null;
    }

    /// <summary>The (model, effort) a tier hands the CLI. Null model keeps the CLI's own pick.</summary>
    public (string? Model, string? Effort) TierConfig(string tier) => tier switch
    {
        "lite" => (FlashModel, "low"),
        "flash" => (FlashModel, "medium"),
        "pro" => (ProModel, "medium"),
        "plus" => (ProModel, "high"),
        _ => (null, null),
    };

    /// <summary>The user's tier choice, independent of temporary planning effort or profile fallback.</summary>
    public string CurrentTier => _selectedTier;
    public string ModelTierDisplay => TierTitle(CurrentTier);

    /// <summary>
    /// Applies a tier pick: the model/effort it resolves to goes to the running session
    /// live when it can, a restart when it cannot, and it becomes this CLI's new default.
    /// </summary>
    public Task ApplyTierAsync(string tier)
    {
        if (!CanChangeMode) return Task.CompletedTask;
        if (_planEffort.IsRaised) _planEffort.Restore();
        var (model, effort) = TierConfig(tier);
        _smart.Settings.SetModelTierPreference(CliId, tier, model, effort);
        return UpdateTierAsync(tier, model, effort);
    }

    private Task UpdateTierAsync(string tier, string? model, string? effort)
    {
        if (_selectedTier == tier && RequestedModel == model && RequestedEffort == effort)
        {
            return Task.CompletedTask;
        }

        Status.PrepareCache(CacheContinuationPlan.Create(CliId, EndpointName, "", CliId, EndpointName, "", modelChanged: true).Explanation);
        _selectedTier = tier;
        RequestedModel = model;
        RequestedEffort = effort;
        NotifyModelDisplays();

        return QueueSessionConfigurationAsync(async session =>
        {
            if (RequestedModel != model || RequestedEffort != effort) return;
            if (await TryApplyModelEffortLiveAsync(model, effort)) return;
            if (ReferenceEquals(session, _session) && RequestedModel == model && RequestedEffort == effort)
            {
                await RestartWithCurrentConfigAsync();
            }
        });
    }

    private bool _tierRefreshQueued;

    private void OnSettingsModelChanged(object? sender, EventArgs e)
    {
        if (_tierRefreshQueued) return;
        _tierRefreshQueued = true;
        _dispatcher.TryEnqueue(async () =>
        {
            try
            {
                // Wait out a running turn or connect; give up after a minute.
                for (var i = 0; i < 60 && !CanChangeMode && !IsTerminalSession; i++) await Task.Delay(1000);
                if (_selectedTier == "cli" || !CanChangeMode || _planEffort.IsRaised) return;
                var (model, effort) = TierConfig(_selectedTier);
                _ = UpdateTierAsync(_selectedTier, model, effort);
            }
            catch (Exception)
            {
                // A failed refresh keeps the current session; the next launch re-resolves anyway.
            }
            finally
            {
                _tierRefreshQueued = false;
            }
        });
    }

    /// <summary>Everything the chips show that depends on the catalogue or the model/effort pick.</summary>
    private void NotifyModelDisplays()
    {
        OnPropertyChanged(nameof(ModelDisplay));
        OnPropertyChanged(nameof(CurrentTier));
        OnPropertyChanged(nameof(ModelTierDisplay));
        OnPropertyChanged(nameof(FlashModel));
        OnPropertyChanged(nameof(ProModel));
    }

    partial void OnRequestedModelChanged(string? value) => NotifyModelDisplays();

    partial void OnRequestedEffortChanged(string? value) => OnPropertyChanged(nameof(ModelDisplay));

    /// <summary>
    /// The catalogues the CLIs reported, fetched once per CLI run and reused: a new chat
    /// starts from its CLI's list, so the picker is populated the moment the tab appears
    /// instead of after the CLI has connected and answered; the live answer then replaces
    /// it only if it differs. Also feeds the settings page's tier-model pickers.
    /// </summary>
    private static readonly Dictionary<string, IReadOnlyList<AgentModelInfo>> CachedModels = [with(StringComparer.Ordinal)];

    /// <summary>The catalogue <paramref name="cliId"/> reported this run, or null before its first chat connected.</summary>
    public static IReadOnlyList<AgentModelInfo>? KnownCatalogue(string cliId, string? accountId = null) =>
        CachedModels.TryGetValue(CatalogueKey(cliId, accountId), out var models) ? models : null;

    private static string CatalogueKey(string cliId, string? accountId) => string.IsNullOrEmpty(accountId) ? cliId : cliId + ":" + accountId;

    /// <summary>Drops <paramref name="cliId"/>'s cached catalogue: the account changed, and with it the plan's models.</summary>
    public static void ForgetCatalogue(string cliId)
    {
        foreach (var key in CachedModels.Keys.Where(k => k == cliId || k.StartsWith(cliId + ":", StringComparison.Ordinal)).ToArray()) CachedModels.Remove(key);
    }

    /// <summary>
    /// Asks the CLI itself for its model list by starting a throwaway session, caches the
    /// answer and returns it. Empty when the CLI is missing, signed out or too old to say.
    /// </summary>
    public static async Task<IReadOnlyList<AgentModelInfo>> FetchCatalogueAsync(IAgentSessionFactory agentSessions, string cliId, string? accountId = null)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        IAgentSession? session = null;
        try
        {
            // A signed-out CLI still answers with a generic list that ignores the plan; caching
            // it would keep offering models the account cannot use after the login.
            if ((cliId == "codex" || !EnvironmentOverridesEndpoint() || accountId is not null) && !await CodaleAccountCli.IsSignedInAsync(cliId, accountId: accountId))
            {
                CachedModels.Remove(CatalogueKey(cliId, accountId));
                return [];
            }

            var environment = new Dictionary<string, string>
            {
                [cliId == "codex" ? CodaleAccount.CodexVariable : CodaleAccount.ClaudeVariable] = CodaleAccount.ProfileHome(cliId, accountId),
            };
            session = agentSessions.Create(new AgentSessionRequest
            {
                CliId = cliId,
                WorkingDirectory = home,
                Environment = environment,
            });
            await session.StartAsync();
            // StartAsync returns once the CLI answered its handshake; it can still be loading
            // its catalogue, so ask again until it answers instead of giving up on one reply.
            IReadOnlyList<AgentModelInfo> models = [];
            for (var attempt = 0; attempt < 4 && models.Count == 0; attempt++)
            {
                if (attempt > 0)
                {
                    await Task.Delay(2000);
                }

                models = await session.ListModelsAsync();
            }

            if (models.Count > 0)
            {
                CachedModels[CatalogueKey(cliId, accountId)] = models;
            }
            else
            {
            }

            return models;
        }
        catch (Exception)
        {
            return [];
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// The CLI answered that it has no credentials ("Not logged in", "401 Unauthorized", etc.).
    /// Logging in is interactive, so the page offers a terminal for it.
    /// </summary>
    public event EventHandler<string?>? LoginRequired;
    private NoticeItem? _loginNotice;

    // The CLI's local status can still report a login after the server rejects its token.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Cli, string Account), byte> RejectedAccounts = new();

    internal static bool IsAccountRejected(string cli, string accountId) => RejectedAccounts.ContainsKey((cli, accountId));
    internal static void ClearAccountRejection(string cli, string accountId) => RejectedAccounts.TryRemove((cli, accountId), out _);

    /// <summary>
    /// The conversation needs the reader: a question or permission is open, or the turn
    /// ended. The page decides whether that is worth a taskbar flash and a notification
    /// (it is when the window is not in front).
    /// </summary>
    public event EventHandler<AttentionRequest>? AttentionNeeded;

    private void CheckLoginRequired(string? text)
    {
        if (!Status.ExpectsSubscriptionUsage || string.IsNullOrEmpty(text))
        {
            return;
        }

        if (text.Contains("Not logged in", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Please run /login", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("codex login", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("401 Unauthorized", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("OAuth token has expired", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("refresh token was already used", StringComparison.OrdinalIgnoreCase) ||
            (IsCodexSession && text.Contains("Missing bearer or basic authentication", StringComparison.OrdinalIgnoreCase)))
        {
            RejectedAccounts.TryAdd((CliId, _smart.Settings.FindByok(EndpointName)?.AccountId ?? ""), 0);
            Status.IsAccountSignedOut = true;
            Status.FiveHourUtilization = null;
            Status.SevenDayUtilization = null;
            LoginRequired?.Invoke(this, IsCodexSession ? "Codex" : ProviderName);
        }
    }

    public string ProviderName => TerminalCli?.DisplayName ?? SessionCli.DisplayName;

    /// <summary>Provider-assigned id of the live session, once it has started.</summary>
    public string? SessionId => _session?.SessionId;

    /// <summary>
    /// Resume an existing conversation instead of starting a new one. Set before
    /// <see cref="ConnectAsync"/>; this is what crash recovery uses.
    /// </summary>
    public string? ResumeSessionId
    {
        get;
        set
        {
            field = value;
            OnPropertyChanged(nameof(HasConversation));
        }
    }

    /// <summary>
    /// Standing instruction appended to every Claude session's system prompt: the task
    /// panel and the "N/M tasks" counter can only show steps the CLI emits as task
    /// tools, and models don't volunteer them - so every session is told to plan its
    /// work out loud before starting it. System prompt, not a per-turn prefix, so the
    /// conversation the user reads back stays clean.
    /// </summary>
    /// <remarks>
    /// It must never be able to block the work: an earlier wording ("create them ...
    /// before running any other tool") left a model on a CLI without either task tool
    /// searching for them over and over, never starting the actual request. So the
    /// list is conditional on the tool existing, the lookup is capped at one search,
    /// and the fallback is simply to get on with it.
    /// </remarks>
    public const string AlwaysPlanDirective =
        "When a request needs tools, first break it into 2-6 short, concrete steps, e.g. for \"commit all " +
        "changes\": \"Check git status\", \"Draft the commit message\", \"Commit the changes\". Requests that need no tools need no list.";

    public bool IsConnecting { get; private set; }

    [ObservableProperty]
    public partial bool IsSwitchingProfile { get; private set; }

    [ObservableProperty]
    public partial bool IsLoadingSubscriptionUsage { get; private set; }

    /// <summary>The BYOK provider the live session was spawned with ("" for Default); null before the first connect.</summary>
    private string? _connectedProvider;
    private string? _connectedAccountId;

    /// <summary>
    /// The BYOK provider this chat uses ("" for Default). Each chat has its own; a new one starts
    /// on the provider last picked. A change reaches the CLI through <see cref="SetEndpointAsync"/>.
    /// </summary>
    public string EndpointName { get; private set; } = "";

    private string SelectedProviderName() => _smart.Settings.FindByok(EndpointName)?.Key ?? "";

    public async Task ConnectAsync()
    {
        if (IsConnecting || (IsConnected && _session is not null))
        {
            return;
        }

        IsConnecting = true;
        OnPropertyChanged(nameof(IsConnecting));
        OnPropertyChanged(nameof(CanChangeMode));
        OnPropertyChanged(nameof(CanPickModel));
        try
        {
            await ConnectCoreAsync();
        }
        finally
        {
            IsConnecting = false;
            OnPropertyChanged(nameof(IsConnecting));
            OnPropertyChanged(nameof(CanChangeMode));
            OnPropertyChanged(nameof(CanPickModel));
        }
    }

    /// <summary>
    /// The chat's own profile has no login. Moves it (before the CLI starts) to another signed-in
    /// account of the same CLI, a configured endpoint, or the other CLI's account. False when nothing is usable.
    /// </summary>
    private async Task<bool> TrySwitchToAvailableProfileAsync()
    {
        var current = IsCodexSession ? "codex" : "claude";
        foreach (var cli in new[] { current, current == "claude" ? "codex" : "claude" })
        {
            var accounts = await CodaleAccountCli.DiscoverAccountsAsync(cli);
            var candidates = new List<string>();
            foreach (var account in accounts)
            {
                if (account.AccountId.Length == 0) candidates.Add("");
                else if (_smart.Settings.ByokProviders.FirstOrDefault(p => p.Supports(cli) && p.IsAccount && p.AccountId == account.AccountId) is { } profile)
                    candidates.Add(profile.Key);
            }

            candidates.AddRange(_smart.Settings.ByokProviders.Where(p => p.Supports(cli) && !p.IsAccount).Select(p => p.Key));

            foreach (var name in candidates)
            {
                if (cli == current && string.Equals(name, EndpointName, StringComparison.OrdinalIgnoreCase)) continue;
                var continuation = CacheContinuationPlan.Create(CliId, EndpointName,
                    _smart.Settings.FindByok(EndpointName)?.AccountId ?? "", cli, name,
                    _smart.Settings.FindByok(name)?.AccountId ?? "");
                Status.PrepareCache(continuation.Explanation);
                if (!continuation.ResumeNative)
                {
                    CaptureHandoff();
                    ResumeSessionId = null;
                }
                if (cli != CliId)
                {
                    CliId = cli;
                    AvailableModels = [];
                    RestoreModelPreference();
                    HasModelCatalog = false;
                    OnPropertyChanged(nameof(AvailableModels));
                    OnPropertyChanged(nameof(HasModelCatalog));
                    OnPropertyChanged(nameof(CanPickModel));
                }

                EndpointName = name;
                OnPropertyChanged(nameof(EndpointName));
                return true;
            }
        }

        return false;
    }

    private async Task ConnectCoreAsync()
    {
        // Never leave the mode to the CLI's own default (it asks about every edit and run):
        // an unset mode is Auto, so --permission-mode auto is always spelled out for it.
        if (PermissionMode.Length == 0)
        {
            PermissionMode = DefaultMode;
        }

        var permissionMode = CliMode(PermissionMode);
        if (permissionMode != PermissionMode && !IsHostMode(PermissionMode))
        {
            PermissionMode = permissionMode;
        }

        // With a custom endpoint the catalogue's Anthropic ids mean nothing to the
        // gateway (it answers "issue with the selected model"): the picker offers the
        // endpoint's own default / pro model and a session starts with the default.
        // Codex talks to the OpenAI-compatible base URL, Claude to the Anthropic one.
        IReadOnlyDictionary<string, string>? endpointEnv;
        try
        {
            endpointEnv = IsCodexSession ? CodexEndpointEnvironment() : ClaudeEndpointEnvironment();
        }
        catch (InvalidOperationException ex)
        {
            // The provider cannot serve this CLI (e.g. OpenAI-only for Claude): say so rather than fall back to a login.
            ShowCliNotice(new NoticeItem { Text = $"Could not start {ProviderName}: {ex.Message}", Severity = NoticeSeverity.Error });
            return;
        }

        // Codale's own account must be signed in before the CLI is started; a provider or an
        // ANTHROPIC_* override brings its own credentials and needs no login.
        var cliId = IsCodexSession ? "codex" : "claude";
        var needsAccount = ConnectPreflight.NeedsAccountCheck(endpointEnv is not null, IsCodexSession, EnvironmentOverridesEndpoint());
        // Missing quota data does not turn an account login into a dollar-billed endpoint.
        // Set this before preflight, which may return early for a signed-out account.
        Status.ExpectsSubscriptionUsage = needsAccount;
        Status.IsAccountSignedOut = false;
        if (needsAccount &&
            !await CodaleAccountCli.IsSignedInAsync(cliId, accountId: _smart.Settings.FindByok(EndpointName)?.AccountId))
        {
            Status.IsAccountSignedOut = true;
            // Use whatever else is available before bothering the user.
            if (await TrySwitchToAvailableProfileAsync())
            {
                await ConnectCoreAsync();
                return;
            }

            if (_loginNotice is not null) Items.Remove(_loginNotice);
            _loginNotice = new NoticeItem { Text = $"Sign in to {ProviderName} from the account picker to continue.", Severity = NoticeSeverity.Warning };
            Add(_loginNotice);
            LoginRequired?.Invoke(this, IsCodexSession ? "Codex" : ProviderName);
            return;
        }

        _smart.Settings.RememberProfile(CliId, EndpointName);
        _connectedProvider = SelectedProviderName();
        Status.IsCustomProvider = endpointEnv is not null;
        var endpointModels = endpointEnv is not null ? EndpointModels() : [];
        if (endpointModels.Count > 0)
        {
            AvailableModels = endpointModels;
            HasModelCatalog = endpointModels.Count > 0;
            OnPropertyChanged(nameof(AvailableModels));
            OnPropertyChanged(nameof(HasModelCatalog));
            OnPropertyChanged(nameof(CanPickModel));
            NotifyModelDisplays();
        }

        // Resolve availability for this profile without changing the user's saved choice.
        var catalogue = endpointEnv is not null ? endpointModels
            : KnownCatalogue(CliId, _smart.Settings.FindByok(EndpointName)?.AccountId)
                ?? await FetchCatalogueAsync(_agentSessions, CliId, _smart.Settings.FindByok(EndpointName)?.AccountId);
        if (endpointEnv is null)
        {
            AvailableModels = catalogue;
            HasModelCatalog = catalogue.Count > 0;
            OnPropertyChanged(nameof(AvailableModels));
            OnPropertyChanged(nameof(HasModelCatalog));
            OnPropertyChanged(nameof(CanPickModel));
        }
        // Tier picks made before the CLI catalogue arrived may have persisted a null
        // model. Resolve them again now that the fast/pro catalogue choices are known;
        // otherwise Claude starts on its own default (often Opus) while the UI says Lite.
        // The tier is the source of truth: settings hold the real model names, so a chosen tier
        // is re-resolved from them at every launch instead of trusting a stale saved model.
        var tierDriven = _selectedTier != "cli";
        if (tierDriven)
        {
            var (tierModel, tierEffort) = TierConfig(_selectedTier);
            RequestedModel = tierModel;
            if (!_planEffort.IsRaised) RequestedEffort = tierEffort;
        }
        var configuredTierModel = tierDriven ? RequestedModel : null;
        var model = LaunchValue(RequestedModel);
        if (endpointEnv is not null)
        {
            model = _smart.Settings.FindByok(EndpointName)?.ResolveEndpointModel(model);
            if (model is null)
            {
                Add(new NoticeItem { Text = $"Set a Flash or Pro model for {ProviderName} in Settings → AI & Providers before starting a chat.", Severity = NoticeSeverity.Error });
                return;
            }
        }
        else if (model is not null && catalogue.Count > 0 && configuredTierModel is null &&
            !catalogue.Any(m => string.Equals(m.Id, model, StringComparison.OrdinalIgnoreCase)))
        {
            model = null;
        }
        NotifyModelDisplays();

        var effort = ClampEffort(RequestedEffort);
        _liveEffort = effort;
        _sessionModel = model;
        _reportedEffort = null;
        _workspaceFiles = null;

        IAgentSession? starting = null;
        try
        {
            var workingDirectory = ProjectPath;
            IReadOnlyList<McpServerSpec> mcpServers = _mcpSettings is null ? [] : await Task.Run(_mcpSettings.Servers);
            if (_mcpSettings is { } mcpSettings)
                mcpServers = [.. mcpServers, .. mcpSettings.ExtensionServers(out _sessionExtensionsKey)];

            // Long-running commands go through Codale's own task server; only when it
            // shipped are the agent's background shells refused (there'd be no other way).
            string? shellGuard = null;
            var environment = endpointEnv is null ? new Dictionary<string, string>() : new Dictionary<string, string>(endpointEnv);
            var tasksHost = _mcpSettings is { TasksAvailable: true } ? EnsureTaskHost() : null;
            if (tasksHost is { } host &&
                _mcpSettings?.TaskServerSpecs(host.Pipe, host.Token, workingDirectory) is { Count: > 0 } taskServers)
            {
                mcpServers = [.. mcpServers, .. taskServers];
                shellGuard = _mcpSettings.TasksGuardCommand();
            }

            mcpServers = WithBrowserControl(mcpServers);
            _sessionMcpServers = mcpServers;
            _sessionToolModes = _mcpSettings?.ModesKey();

            if (endpointEnv is not null)
            {
            }

            _connectedFolders = ExtraRoots;

            var activeCli = SessionCli;
            var cliExecutable = activeCli.ResolvedPath ?? activeCli.Executable;
            var cliName = $"{activeCli.DisplayName} CLI";
            if (Status.CliName != cliName)
            {
                // Context and subscription windows belong to the CLI that reported them;
                // switching Claude <-> Codex must not carry the other one's readings over.
                Status.ResetCliReadings();
            }

            Status.CliName = cliName;

            var accountId = _smart.Settings.FindByok(EndpointName)?.AccountId;
            environment[IsCodexSession ? CodaleAccount.CodexVariable : CodaleAccount.ClaudeVariable] =
                CodaleAccount.ProfileHome(CliId, accountId);

            var connectedRequest = new AgentSessionRequest
            {
                CliId = IsCodexSession ? "codex" : "claude",
                WorkingDirectory = workingDirectory,
                Executable = cliExecutable,
                Model = model,
                ContextWindow = IsCodexSession ? _endpointSettings?.ContextWindowFor(EndpointName, model) : null,
                Effort = effort,
                PermissionMode = permissionMode,
                McpServers = mcpServers,
                CodexFeatures = IsCodexSession ? _mcpSettings?.CodexFeatures() : null,
                AdditionalDirectories = _connectedFolders,
                AdditionalDirectoriesSource = () => ExtraRoots,
                SystemPromptAppend = IsCodexSession
                    ? (mcpServers.Count > 0 ? WithMcpDirective("", mcpServers).Trim() : null)
                    : WithMcpDirective(shellGuard is null ? AlwaysPlanDirective : "", mcpServers).Trim(),
                BackgroundShellGuardCommand = shellGuard,
                DisallowedTools = IsCodexSession ? null : JoinTools(shellGuard is not null ? McpServerSettings.NativeTodoTools : null, _mcpSettings?.ClaudeDisallowedTools()),
                Chrome = IsCodexSession ? null : _mcpSettings?.ClaudeChrome(),
                ResumeSessionId = ResumeSessionId,
                ClaudeSessionId = ResumeSessionId is null ? Guid.NewGuid() : null,
                Environment = environment.Count == 0 ? null : environment,
                CodexProvider = IsCodexSession ? _endpointSettings?.CodexProvider(EndpointName) : null,
                PromptSuggestions = _smart.Settings.SuggestNextPrompt,
            };

            _connectedRequest = connectedRequest;
            IAgentSession session = starting = _agentSessions.Create(connectedRequest);
            _connectedAccountId = accountId;
            _session = session;

            await session.StartAsync();
            ResetSentContext();

            IsConnected = true;
            NotifyModelDisplays();
            RestoreSpecialists();
            if (_loginNotice is not null) { Items.Remove(_loginNotice); _loginNotice = null; }

            SessionStateChanged?.Invoke(this, EventArgs.Empty);

            RunInBackground(() => PumpAsync(session));
            RunInBackground(() => PollTasksAsync(session));

            // Usage otherwise arrives only with a turn's rate_limit_event; a BYOK endpoint or
            // an inherited ANTHROPIC_* override has no Claude subscription behind it.
            // ANTHROPIC_* / Bedrock / Vertex variables redirect the Claude CLI only; Codex is
            // overridden solely by its own configured provider (endpointEnv).
            var overrideCli = endpointEnv is not null || (!IsCodexSession && EnvironmentOverridesEndpoint());
            Status.IsOverrideCli = overrideCli;
            // The usage endpoint is Claude's; Codex reports its own windows through its session.
            if (!overrideCli && !IsCodexSession)
            {
                RefreshSubscriptionUsage(session, initialLoad: true);
            }
        }
        catch (Exception ex)
        {
            // The CLI has no stored conversation for the id (the session died before its first
            // turn was saved, or ran under another provider): start a fresh one instead.
            var resumeLost = ConnectPreflight.IsResumeLost(ResumeSessionId is not null, ex.Message);

            if (!resumeLost)
            {
                ShowCliNotice(new NoticeItem { Text = $"Could not start {ProviderName}: {ex.Message}", Severity = NoticeSeverity.Error });
                CheckLoginRequired(ex.Message);
            }

            // A session that never started is not this chat's session: leaving it in place
            // would make the chat look connected-less but unreplaceable, and keep its process.
            if (ReferenceEquals(_session, starting))
            {
                _session = null;
                OnPropertyChanged(nameof(ModelDisplay));
            }

            if (starting is not null)
            {
                try
                {
                    await starting.DisposeAsync();
                }
                catch (Exception)
                {
                }
            }

            if (resumeLost)
            {
                CaptureHandoff();
                Status.PrepareCache("Native resume was unavailable. A fresh session receives a transcript handoff; previous cache reuse is not assumed.");
                ResumeSessionId = null;
                Add(new NoticeItem { Text = "The previous CLI conversation could not be resumed; started a new one.", Severity = NoticeSeverity.Info });
                await ConnectCoreAsync();
            }
        }
    }

    /// <summary>
    /// Reads the subscription usage of the account this chat signed in with: shown as soon as the
    /// chat is open, and refreshed after each turn, since a turn's rate_limit_event often carries no windows.
    /// </summary>
    private void RefreshSubscriptionUsage(IAgentSession session, bool initialLoad = false)
    {
        // Usage belongs to the account that started this session, even if settings have since changed.
        var accountId = _connectedAccountId;
        var home = CodaleAccount.ProfileHome("claude", accountId);
        if (initialLoad) IsLoadingSubscriptionUsage = true;

        RunInBackground(async () =>
        {
            RateLimitSnapshot? limits = null;
            bool? signedOut = null;
            try
            {
                limits = await ClaudeUsageClient.FetchAsync(home).ConfigureAwait(false);
                signedOut = limits is null && !await CodaleAccountCli.IsSignedInAsync("claude", accountId: accountId).ConfigureAwait(false);
            }
            finally
            {
                _dispatcher.TryEnqueue(() =>
                {
                    if (!ReferenceEquals(_session, session)) return;

                    if (signedOut is { } isSignedOut && Status.ExpectsSubscriptionUsage)
                    {
                        Status.IsAccountSignedOut = isSignedOut;
                        if (limits is { } reading)
                        {
                            Status.Apply(reading);
                        }
                        else if (isSignedOut)
                        {
                            Status.FiveHourUtilization = null;
                            Status.SevenDayUtilization = null;
                        }
                    }

                    if (initialLoad) IsLoadingSubscriptionUsage = false;
                });
            }
        });
    }

    /// <summary>Starts long-lived work off the UI thread; a failure is logged, never left unobserved.</summary>
    private static void RunInBackground(Func<Task> work)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await work();
            }
            catch (Exception)
            {
            }
        });
    }

    /// <summary>Whether the running session has the large-file read guard, whose refusals are redirects.</summary>

    /// <summary>The MCP servers the running session was started with; their auto-approved tools skip the prompt outside Manual.</summary>
    private IReadOnlyList<McpServerSpec> _sessionMcpServers = [];

    /// <summary>The endpoint's default and pro model as a catalogue; empty when it is off or has no names.</summary>
    private IReadOnlyList<AgentModelInfo> EndpointModels() => _endpointSettings?.Models(EndpointName) ?? [];

    /// <summary>The endpoint as Claude's spawn environment, or null when it is off.</summary>
    private IReadOnlyDictionary<string, string>? ClaudeEndpointEnvironment() => _endpointSettings?.ClaudeEnvironment(EndpointName);

    private IReadOnlyDictionary<string, string>? CodexEndpointEnvironment() => _endpointSettings?.CodexEnvironment(EndpointName);

    /// <summary>
    /// True when the ambient environment points the CLI away from Anthropic - an
    /// ANTHROPIC_BASE_URL (or an auth override) set outside Codale, e.g. a Z.ai-style
    /// session override CLI. The spawn environment Codale builds never contains them,
    /// so this reads only what the app itself was launched with.
    /// </summary>
    private static bool EnvironmentOverridesEndpoint()
    {
        static bool Flag(string name) =>
            Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));

        return Environment.GetEnvironmentVariable("ANTHROPIC_BASE_URL") is { Length: > 0 }
            || Environment.GetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN") is { Length: > 0 }
            || Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") is { Length: > 0 }
            || Flag("CLAUDE_CODE_USE_BEDROCK")
            || Flag("CLAUDE_CODE_USE_VERTEX");
    }

    /// <summary>The standing instruction followed by the enabled MCP servers' usage note, when there is one.</summary>
    /// <summary>The modes (<see cref="McpServerSettings.ModesKey"/>) the running session started with.</summary>
    private string? _sessionToolModes;
    private string? _sessionExtensionsKey;

    /// <summary>Two comma-separated tool lists as one, or null when both are empty.</summary>
    private static string? JoinTools(string? a, string? b) =>
        string.Join(',', new[] { a, b }.Where(t => t is { Length: > 0 })) is { Length: > 0 } joined ? joined : null;

    private string WithMcpDirective(string directive, IReadOnlyList<McpServerSpec> servers)
    {
        var text = servers.Count > 0 && _mcpSettings?.Directive(servers) is { Length: > 0 } note ? $"{directive} {note}" : directive;
        if (servers.Any(s => s.Name == Codale.Mcp.CodaleServers.Skills))
            text += " Search codale-skills for relevant registered skills when starting a task or when a skill is named; open and follow matching skills.";
        var tasks = IsCodexSession ? McpServerSettings.TasksDirectiveGeneric : McpServerSettings.TasksDirective;
        return servers.Any(s => s.Name == Codale.Mcp.CodaleServers.Panel) ? $"{text} {tasks}" : text;
    }

    /// <summary>
    /// Pumps one session's events onto the transcript. Scoped to the session instance:
    /// once it has been replaced (resume, restart), its
    /// trailing events - the killed process's SessionEnded, say - must not touch the
    /// new session's transcript or state, so the pump walks away instead.
    /// </summary>
    private async Task PumpAsync(IAgentSession session)
    {
        await foreach (var e in session.Events.ReadAllAsync())
        {
            if (!ReferenceEquals(_session, session))
            {
                return;
            }

            // Chatter the UI never shows (thinking_tokens arrives per token, thousands a
            // turn) is logged from here instead of queueing a UI-thread callback each;
            // thinking_tokens is not logged at all, or it rotates the trace out in one turn.
            if (e is CliMessageIgnored ignored)
            {
                if (ignored.Kind != "system/thinking_tokens")
                {
                }

                continue;
            }

            var captured = e;

            // The swap can also happen between the enqueue and the dispatch, so the
            // handler guard repeats the check.
            _dispatcher.TryEnqueue(() =>
            {
                if (ReferenceEquals(_session, session))
                {
                    HandleSafely(captured);
                }
            });
        }
    }

    /// <summary>
    /// One event's handler must not take the app down (an exception in a dispatcher
    /// callback is unhandled): the failure is logged and shown above the composer, and the
    /// next event is handled normally.
    /// </summary>
    private void HandleSafely(AgentEvent e)
    {
        try
        {
            Handle(e);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Session event {e.GetType().Name} failed: {ex}");
            ShowCliNotice(new NoticeItem
            {
                Text = $"Codale could not show a {e.GetType().Name} from the session: {ex.Message}",
                Severity = NoticeSeverity.Error,
            });
        }
    }

    /// <summary>The "retry 1 of 10" notice on show, if any: cleared once the retry has worked.</summary>
    private NoticeItem? _retryNotice;

    /// <summary>CLI diagnostics stay above the composer, outside conversation history.</summary>
    private void ShowCliNotice(NoticeItem notice)
    {
        ComposerNotice = notice;
        _retryNotice = null;
    }

    /// <summary>Optional storage work must leave the live session and transcript usable.</summary>
    private void TrySessionStorage(Action action, string message)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportSessionStorageError(message, ex);
        }
    }

    private void ReportSessionStorageError(string message, Exception error)
    {
        Trace.TraceWarning($"{message} {error}");
        if (ComposerNotice?.Severity != NoticeSeverity.Error)
            ShowCliNotice(new NoticeItem { Text = message, Severity = NoticeSeverity.Warning });
    }

    /// <summary>
    /// The model answering (text, thinking, a tool call) or the turn completing means the
    /// retry went through; its notice is stale, so it goes. A notice that has since been
    /// replaced by something else is left alone, and a failed turn keeps it as the explanation.
    /// </summary>
    private void ClearRetryNoticeOnProgress(AgentEvent e)
    {
        if (_retryNotice is null)
        {
            return;
        }

        var succeeded = e is AssistantTextDelta or AssistantThinkingDelta or AssistantMessageCompleted or ToolCallStarted
            || e is TurnCompleted { IsError: false };
        if (!succeeded && e is not TurnCompleted and not SessionEnded)
        {
            return;
        }

        if (succeeded && ReferenceEquals(ComposerNotice, _retryNotice))
        {
            ComposerNotice = null;
        }

        _retryNotice = null;
    }

    private void Handle(AgentEvent e)
    {
        TrackBrowserViewport(e);
        ResumeUnpromptedTurn(e);
        ClearRetryNoticeOnProgress(e);

        TrySessionStorage(() => RecordFeatureEvent(e), "Could not save this session event to history.");

        var browserHandoff = IsBrowserHandoff(e);
        if (browserHandoff)
        {
            AttentionNeeded?.Invoke(this, new AttentionRequest(AttentionKind.BrowserHandoff,
                "Complete the requested step in Codale Browser so the agent can continue."));
        }

        switch (e)
        {
            case SessionInitialized init:
                Status.Model = init.Model;
                if (init.Model is not ("" or "CLI" or "unknown"))
                {
                    _sessionModel = init.Model;
                }
                _reportedEffort = init.Effort;
                if (init.ContextWindow is int contextWindow && contextWindow > 0)
                {
                    Status.ContextWindow = contextWindow;
                }

                // The selection belongs to the chat. A CLI's startup report must
                // not replace it when switching providers or reconnecting.
                if (!RidesOn(PermissionMode, init.PermissionMode) &&
                    CliMode(PermissionMode) != CliMode(init.PermissionMode) && !IsBusy && !IsPreparingTurn)
                {
                    _ = QueuePermissionModeSwitch(PermissionMode, restartOnFailure: false);
                }

                NotifyModelDisplays();

                // The CLI names the session only now (the first message makes it say
                // so): the history list and the persisted record need the real id.
                SessionStateChanged?.Invoke(this, EventArgs.Empty);
                break;

            case AssistantTextDelta sub when OwnerOf(sub.ParentToolUseId) is not null:
            case AssistantThinkingDelta subThought when OwnerOf(subThought.ParentToolUseId) is not null:
                // A subagent's stream lands in its own log (on completion), never in the main reply.
                break;

            case AssistantTextDelta delta:
                Streaming().Append(delta.Text);
                SetActivity("Writing", toolUseId: null);
                break;

            case AssistantThinkingDelta thought:
                // Nothing lands in the transcript while the model thinks; the status
                // line is the one place that shows the turn is alive.
                SetActivity("Thinking", toolUseId: null);
                break;

            case AssistantMessageCompleted done:
                // Codex reports its own session total (SessionTokensUpdated); Claude's has
                // to be summed here, subagents' requests included.
                if (done.Usage is { } spent)
                {
                    CountMessageTokens(done.MessageId, spent);
                }

                if (done.ParentToolUseId is { } owner && _tasksByToolUse.TryGetValue(owner, out var subagent))
                {
                    // A subagent's own words belong in its log, not in the main transcript.
                    LogSubagentWords(subagent, done.Thinking, isThinking: true);
                    LogSubagentWords(subagent, done.Text, isThinking: false);
                    break;
                }

                // Only the CLI's own messages ("<synthetic>": its login and API errors) can
                // mean signed out. A model's reply that quotes "Not logged in" or
                // "codex login" - reading Codale's own source, say - is just conversation.
                if (done.Model == "<synthetic>")
                {
                    CheckLoginRequired(done.Text);
                }

                CompleteStreaming(done);
                FoldTurnSteps();
                break;

            case ToolCallStarted nested when OwnerOf(nested.ParentToolUseId) is not null:
                // A subagent's own tool calls are its log's business, not main-transcript rows.
                TrackTaskStart(nested, CreateToolCall(nested.ToolUseId, nested.ToolName, nested.Input));
                break;

            case ToolCallStarted started:
                // The agent reports its task list and artifacts through Codale's own
                // todos_set / artifact_add tools (codale-panel), whose schema is ours.
                if (TodoParser.IsTodosTool(started.ToolName))
                {
                    ApplyTodos(started.Input);
                }
                else if (TodoParser.IsArtifactTool(started.ToolName))
                {
                    RecordAgentArtifact(started.Input);
                }

                var item = CreateToolCall(started.ToolUseId, started.ToolName, started.Input);
                _toolCalls[started.ToolUseId] = item;
                TrackTaskStart(started, item);

                // Task-list bookkeeping is one quiet row per turn - the panel has the
                // list itself - and the CLI's own plumbing (loading deferred tools) is
                // no step of the work at all: those calls are tracked, never shown.
                if (ToolKinds.IsTodo(started.ToolName))
                {
                    _hiddenCalls.Add(started.ToolUseId);
                    UpdateTodoStep();
                }
                else if (ToolKinds.IsPlumbing(started.ToolName))
                {
                    _hiddenCalls.Add(started.ToolUseId);
                }
                else
                {
                    AddToolStep(item);
                }

                if (item.IsPlan)
                {
                    RecordPlanArtifact(item);
                }

                // Hidden calls still count as activity: the status line names them, so
                // a turn busy with plumbing never looks like it is doing nothing.
                SetActivity(
                    browserHandoff ? "Waiting for your input in Codale Browser"
                    : ToolKinds.IsPlumbing(started.ToolName) ? "Loading tools"
                    : ToolKinds.IsTodo(started.ToolName) ? "Updating tasks"
                    : $"{item.Verb} {item.Target}".Trim(),
                    started.ToolUseId);


                break;

            case ToolCallCompleted nestedDone when _subagentCalls.ContainsKey(nestedDone.ToolUseId):
                TrackTaskCompleted(nestedDone);
                break;

            case ToolCallCompleted completed:

                if (_activityToolId == completed.ToolUseId)
                {
                    SetActivity(null, toolUseId: null);
                }

                TrackTaskCompleted(completed);

                if (_toolCalls.TryGetValue(completed.ToolUseId, out var call))
                {
                    // A refused call stays refused: its "result" is only the refusal echoed back.
                    call.Status = call.Status == ToolCallStatus.Denied && completed.IsError
                        ? ToolCallStatus.Denied
                        : completed.IsError ? ToolCallStatus.Failed : ToolCallStatus.Succeeded;
                    call.Duration = DateTimeOffset.Now - call.Timestamp;

                    // A result is a terminal page, not a sentence: keep its shape and
                    // cap it. Flattening newlines turned a directory table into one
                    // unwrapped-in-any-language line of text.
                    call.Output = CapOutput(completed.ResultText);

                    // A question's raw result is one long "q"="a" line; the step shows each
                    // question with its answer instead, for when the reader reopens it.
                    if (call.Kind == ToolKind.Ask && !completed.IsError &&
                        AskTranscript(call, completed.ResultText) is { } asked)
                    {
                        call.Output = CapOutput(asked);
                    }

                    // The plan card already shows the plan itself; the ExitPlanMode
                    // result only echoes "the user approved the plan" back, so it
                    // would read as the same plan twice. The decision is what the
                    // step's status says - and what the plan's panel entry records.
                    if (call.IsPlan)
                    {
                        call.Output = null;
                        SetPlanStatus(call.ToolUseId, completed.IsError ? SessionArtifactStatus.Revised : SessionArtifactStatus.Accepted);
                    }

                    if (completed.Images is { Count: > 0 } images)
                    {
                        RecordImageArtifacts(call, images);
                    }

                    var changes = completed.FileChanges ?? (completed.FileChange is { } single ? [single] : []);
                    foreach (var change in changes)
                    {
                        // The CLI's own patch beats the input preview: real line numbers.
                        var diff = ToolDiffs.FromChange(change, call.Diff);
                        if (diff is not null && (call.Diff is null || changes.Count == 1))
                            call.Diff = diff;

                        var resolved = change with { FilePath = ResolvePath(change.FilePath) };
                        TrackPlanFile(resolved);

                        Status.RecordFileChange(resolved, diff);
                        IndexWrittenFile(resolved.FilePath);
                        FilesChanged?.Invoke(this, EventArgs.Empty);
                    }

                    // The step is done: fold it to its one-line row.
                    call.AutoCollapse();

                    // The result and the built diff outlive the need for the raw input.
                    call.ReleaseInput();
                }
                break;

            case ApprovalRequested approval:
                _ = HandleApprovalAsync(approval);
                break;

            case ApprovalCancelled cancelled:
                WithdrawApproval(cancelled.RequestId);
                break;

            case AgentError error:
                CheckLoginRequired(error.Message);
                ShowCliNotice(new NoticeItem { Text = error.Message, Severity = NoticeSeverity.Error });
                break;

            case PermissionDenied denied:
                MarkDenied(denied.ToolUseId);

                // Pinned above the composer rather than appended to the transcript: it
                // always lands last in the chat, where the reader is about to type.
                // An outage's message is written for the model; the reader gets a plain line.
                _autoModeUnavailable |= denied.EndsTurn;
                ComposerNotice = new NoticeItem
                {
                    Text = denied.IsClassifierOutage
                        ? $"Auto mode's safety check isn't responding, so {denied.ToolName.Split("__")[^1]} didn't run. Claude may try again."
                        : denied.Message ?? $"{denied.ToolName} was denied.",
                    Severity = NoticeSeverity.Warning,
                };
                break;

            case RateLimitUpdated limits:
                Status.Apply(limits.Limits);
                break;

            case SessionTokensUpdated tokens:
                Status.SessionTokens = tokens.Total;
                break;

            case UsageUpdated usage:
                if (usage.ParentToolUseId is null) Status.ObserveCache(usage.Usage);
                // A Claude stream's message_delta: the request's own usage (the only real
                // one a Z.ai-style endpoint sends). A subagent's request fills a different
                // context, but its tokens are still spent.
                if (usage.MessageId is { } usageMessageId)
                {
                    CountMessageTokens(usageMessageId, usage.Usage);
                    if (usage.ParentToolUseId is not null)
                    {
                        break;
                    }

                    _lastMessageUsage = usage.Usage;
                }

                // Mid-turn context readings (one after every model
                // call), so the meter moves while the turn runs, not just when it lands.
                Status.Apply(usage.Usage);

                // Codex reports the effective window for each request, which can change
                // after a live model switch. Other CLIs only fill in a missing window.
                if (usage.ContextWindow is > 0 and int reportedWindow &&
                    (IsCodexSession || Status.ContextWindow <= 0))
                {
                    Status.ContextWindow = reportedWindow;
                }
                break;

            case TurnCompleted turn:
                if (turn.Usage is { } cacheTotal) Status.ObserveCacheTurnTotal(cacheTotal);
                // Prefer per-request telemetry. Cumulative turn totals cannot establish
                // whether the first request after a resume or switch hit the cache.
                Status.EndCacheTurn();
                IsBusy = false;
                _allowRestOfTurn = false;
                SetActivity(null, toolUseId: null);

                Status.Apply(turn);

                // The context window reading comes from the last assistant message, not
                // from the result: the result's usage sums every request of the turn
                // (inputs re-counted, cache reads included), so taking it directly made
                // the meter climb toward full no matter how much context was really left.
                if (_lastMessageUsage is { } last)
                {
                    Status.Apply(last);
                }
                else if (turn.Usage is { } usage)
                {
                    // No message seen this turn; an inflated reading beats none.
                    Status.Apply(usage);
                }

                AbandonPendingApprovals();

                var turnEnd = TurnResolution.Resolve(turn.Subtype, turn.Errors.Count > 0 ? turn.Errors[0] : null, _interruptPending, _autoModeUnavailable);
                var outcome = turnEnd.Ending switch
                {
                    TurnEnding.Completed => TurnOutcome.Completed,
                    TurnEnding.Stopped => TurnOutcome.Stopped,
                    _ => TurnOutcome.Failed,
                };

                switch (turnEnd.Notice)
                {
                    case TurnNotice.Interrupted:
                        // What an interrupted turn looks like (see interrupt.jsonl) - expected,
                        // not a failure.
                        Add(new NoticeItem { Text = turnEnd.NoticeText, Severity = NoticeSeverity.Info });
                        break;

                    case TurnNotice.Paused:
                        ShowCliNotice(new NoticeItem
                        {
                            Text = turnEnd.NoticeText,
                            Severity = NoticeSeverity.Warning,
                            ActionText = "Retry",
                            Action = () => IsBusy ? Task.CompletedTask
                                : SendRoutedAsync("Auto mode's safety check is available again. Continue where you left off.", [], RouteIntent.Act),
                        });
                        break;

                    case TurnNotice.Failed:
                        // The CLI may send the detailed error before a bare failed turn.
                        // Keep that explanation instead of replacing it with "Turn ended: error".
                        if (turn.Errors.Count > 0 || ComposerNotice?.Severity != NoticeSeverity.Error)
                        {
                            ShowCliNotice(new NoticeItem { Text = turnEnd.NoticeText, Severity = NoticeSeverity.Error });
                        }
                        break;
                }

                _interruptPending = false;
                _autoModeUnavailable = false;
                EndTurn(outcome);

                DropCompactItem();
                TrySessionStorage(RestoreAfterPlanTurn, "Could not restore the session options.");
                if (!IsCodexSession && !Status.IsOverrideCli && _session is { } session)
                    RefreshSubscriptionUsage(session);

                // The agent is done and the next move is the reader's.
                if (outcome is TurnOutcome.Completed or TurnOutcome.Failed || turnEnd.Notice == TurnNotice.Paused)
                {
                    var answer = Items.OfType<AssistantMessageItem>().LastOrDefault()?.Text;
                    AttentionNeeded?.Invoke(this, outcome == TurnOutcome.Completed
                        ? new AttentionRequest(AttentionKind.TurnFinished, answer is { Length: > 0 } ? Shorten(answer, 140) : "Finished.")
                        : turnEnd.Notice == TurnNotice.Paused ? new AttentionRequest(AttentionKind.TurnFailed, "Paused: auto mode's safety check isn't responding.")
                        : new AttentionRequest(AttentionKind.TurnFailed, $"The turn ended with an error ({turn.Errors.FirstOrDefault() ?? turn.Subtype})."));
                }
                TurnFinished?.Invoke(this, EventArgs.Empty);
                SessionStateChanged?.Invoke(this, EventArgs.Empty);
                break;

            case SessionEnded ended:
                AbandonFeatureTurn();
                IsBusy = false;
                IsConnected = false;
                AbandonPendingApprovals();
                EndAllTasks();

                // A session dying mid-turn never sends TurnCompleted; the clock has to
                // stop and the line has to settle anyway, or it runs forever.
                EndTurn(TurnOutcome.Stopped);
                SessionStateChanged?.Invoke(this, EventArgs.Empty);
                ShowCliNotice(new NoticeItem
                {
                    Text = ended.Error is { Length: > 0 } err
                        ? $"Session ended ({ended.ExitCode}): {err}"
                        : $"Session ended ({ended.ExitCode}).",
                    Severity = NoticeSeverity.Warning,
                });
                break;

            case BackgroundTaskChanged changed:
                ApplyBackgroundTask(changed);
                break;

            case DevIntentDetected { Kind: "android_app" }:
                OfferPhoneTools();
                break;

            case CliMessageIgnored ignored:
                break;

            case HookFailed hook:
                ComposerNotice = new NoticeItem
                {
                    Text = $"Hook {hook.HookName} failed" +
                        (hook.ExitCode is { } exit ? $" (exit {exit})" : "") +
                        (string.IsNullOrWhiteSpace(hook.Detail) ? "." : $": {hook.Detail.Trim()}"),
                    Severity = NoticeSeverity.Warning,
                };
                break;

            case CliStatusChanged cliStatus when IsBusy:
                switch (cliStatus.Status)
                {
                    case "requesting":
                        SetActivity("Waiting for the model", toolUseId: null);
                        break;
                    case "compacting":
                        SetActivity("Compacting the conversation", toolUseId: null);
                        break;
                    case "retrying":
                        SetActivity("Retrying", toolUseId: null);
                        break;
                }

                break;

            case CliInformation info:
                // A notification about the CLI itself, not part of the conversation: pinned
                // above the composer, where it can be dismissed.
                ComposerNotice = new NoticeItem { Text = info.Text, Severity = info.IsWarning ? NoticeSeverity.Warning : NoticeSeverity.Info };
                _retryNotice = info.IsRetry ? ComposerNotice : null;
                break;

            case CommandsChanged:
            case HookFailed or CliStatusChanged or CliInformation:
                break;

            case VcsStateChanged:
                // Same refresh a file edit triggers: git status and the diff are stale.
                FilesChanged?.Invoke(this, EventArgs.Empty);
                break;

            case PromptSuggested suggested:
                // Only between turns: a suggestion that lands mid-turn would be stale.
                if (!IsBusy)
                {
                    NextPromptSuggestion = suggested.Text;
                }

                break;

            case ConversationReset:
                AbandonFeatureTurn();
                ClearFeature();
                // A reset is not a turn the CLI finishes - no result event follows it -
                // so the turn the /clear prompt opened ends here, busy flag included.
                IsBusy = false;
                NextPromptSuggestion = null;
                ComposerNotice = null;
                // /clear: the CLI has dropped its own history, so the transcript
                // follows - same process, fresh conversation.
                EndTurn(TurnOutcome.Stopped);
                Items.Clear();
                _toolCalls.Clear();
                _hiddenCalls.Clear();
                ClearTasks();
                AbandonPendingApprovals();
                _streaming = null;
                ShowTodos([]);
                Artifacts.Clear();
                Status.ClearSessionChanges();
                break;

            case ConversationCompacted compacted:
                ResetSentContext();
                // The boundary carries the window's new occupancy, and the turn it sits in
                // ends with no assistant message: the stale pre-compact reading below would
                // otherwise be re-applied at turn end and the meter would never drop.
                _lastMessageUsage = null;
                if (compacted.PostTokens is { } post and > 0)
                {
                    Status.Apply(new UsageSnapshot { InputTokens = (int)Math.Min(post, int.MaxValue) });
                }

                var compactItem = _compactItem;
                _compactItem = null;
                if (compactItem is null)
                {
                    compactItem = new CompactItem { Reason = compacted.Trigger == "auto" ? "Compacted automatically" : null };
                    Add(compactItem);
                }
                else
                {
                    // Started by Codale, so its row has been up since the compaction began.
                    compactItem.Elapsed = DateTimeOffset.Now - compactItem.Timestamp;
                }

                compactItem.BeforeTokens = compacted.PreTokens ?? compactItem.BeforeTokens;
                compactItem.AfterTokens = compacted.PostTokens;
                compactItem.IsDone = true;
                break;

            case UnknownEvent unknown:
                // Surfaced rather than swallowed: this is how CLI protocol drift becomes visible.
                // It goes to the notice above the composer, not the transcript: the same
                // message can repeat every turn, and one notice replaces the last instead of
                // stacking. A notice that is already showing something else is left alone.
                var unrecognised = $"Unrecognised message from the CLI: {unknown.RawType}";
                if (ComposerNotice is null || ComposerNotice.Text.StartsWith("Unrecognised message from the CLI", StringComparison.Ordinal))
                {
                    ComposerNotice = new NoticeItem { Text = unrecognised, Severity = NoticeSeverity.Warning };
                }

                break;
        }
    }

    /// <summary>
    /// Folds the turn's finished tool cards to their summary lines - the agent has
    /// replied in prose or the turn has landed, so the steps before it are history.
    /// </summary>
    private void FoldTurnSteps()
    {
        foreach (var step in _activeTurn?.AllTools ?? [])
        {
            step.AutoCollapse();
        }
    }

    private static string? TaskParameterId(JsonElement input)
    {
        return BackgroundTaskDetector.ShellIdOf(input);
    }

    /// <summary>Finds the task owned or referenced by a history entry.</summary>
    public RunningTaskItem? TaskForCall(ToolCallItem call)
    {
        return call.ParameterTaskId is { } id
            ? RunningTasks.FirstOrDefault(t => t.RuntimeId == id || t.ShellId == id)
            : _tasksByToolUse.GetValueOrDefault(call.ToolUseId)
            ?? RunningTasks.FirstOrDefault(t => t.ToolUseId == call.ToolUseId);
    }

    /// <summary>
    /// Builds a tool call's step. What opens by default depends on what the body shows:
    /// a command about to run, a diff being made, a question or a plan are worth seeing
    /// live; a read or a search is not - its row says it all.
    /// </summary>
    private ToolCallItem CreateToolCall(string toolUseId, string toolName, JsonElement input, DateTimeOffset? startedAt = null)
    {
        var plan = ToolCallItem.PlanInput(toolName, input);

        // Newer CLIs send ExitPlanMode without the text: the plan is the file this turn wrote.
        if (plan is null && toolName == "ExitPlanMode" && _turnPlanFile?.Markdown is { Length: > 0 } written)
        {
            plan = written;
        }

        var kind = ToolKinds.Of(toolName);

        return new ToolCallItem
        {
            ToolUseId = toolUseId,
            ToolName = toolName,
            Input = input.ValueKind == JsonValueKind.Undefined ? default : input.Clone(),
            ParameterTaskId = TaskParameterId(input),
            Summary = ToolCallItem.Describe(toolName, input),
            Command = ToolCallItem.CommandInput(toolName, input) ?? "",
            PlanText = plan,
            Files = ToolCallItem.FileInputs(toolName, input),
            Diff = ToolDiffs.FromInput(toolName, input),
            // Output stays folded from the start: opening it while the call runs and folding it
            // when it lands made fast calls flash. A call that needs an answer reopens itself.
            IsExpanded = plan is not null || kind is ToolKind.Ask,
            Timestamp = startedAt ?? DateTimeOffset.Now,
        };
    }

    /// <summary>
    /// Adds a tool call to the running turn's timeline. Look-around calls in a row
    /// fold together: the second one turns the first into an "Explored" group, later
    /// ones join it, and anything else in between - prose, an edit - ends the run.
    /// </summary>
    private void AddToolStep(ToolCallItem item)
    {
        if (_activeTurn is not { } turn)
        {
            Add(item);
            return;
        }

        AddStep(turn, item);
    }

    private static void AddStep(TurnActivityItem turn, ToolCallItem item)
    {
        var steps = turn.Steps;

        if (ToolKinds.IsExplore(item.Kind))
        {
            switch (steps.LastOrDefault())
            {
                case ExploreGroupStep group:
                    group.Add(item);
                    return;

                case ToolCallItem previous when ToolKinds.IsExplore(previous.Kind) && !previous.IsAwaitingApproval:
                    var merged = new ExploreGroupStep { Timestamp = previous.Timestamp };
                    steps[^1] = merged;
                    merged.Add(previous);
                    merged.Add(item);
                    return;
            }
        }

        steps.Add(item);
    }

    /// <summary>The turn's task-list row: created on the first list update, then kept current.</summary>
    private void UpdateTodoStep()
    {
        if (_activeTurn is not { } turn)
        {
            return;
        }

        if (_turnTodo is null)
        {
            _turnTodo = new TodoStepItem();
            turn.Steps.Add(_turnTodo);
        }

        _turnTodo.Done = TasksDone;
        _turnTodo.Total = TasksTotal;
        _turnTodo.ActiveTask = ActiveTask;
    }

    /// <summary>
    /// A turn that lands with its list still half-open reads as stuck halfway: the
    /// model often ends without a closing todos_set, most often when its execution
    /// changed mid-flight and the closing update never came. On a completed turn the
    /// work is done, so whatever is left unchecked settles to done - the panel and the
    /// turn's row move together. A stopped or failed turn keeps the model's statuses:
    /// unchecked is then what actually happened, and the next turn's list replaces it.
    /// </summary>
    private void SettleTodos(TurnOutcome outcome)
    {
        // Only a list this turn set: one carried over from history or an earlier turn is
        // not this turn's work, and settling it gave a task-less turn a "Tasks n/n done" row.
        if (outcome == TurnOutcome.Stopped && OpenTodos.Count > 0)
        {
            // A stopped turn has no one working the list: close the composer panel but keep
            // Todos (and the statuses) for the session panel and persistence.
            OpenTodos.Clear();
            OnPropertyChanged(nameof(HasOpenTodos));
            OnPropertyChanged(nameof(HasComposerTray));
            return;
        }

        if (_turnTodo is null || outcome != TurnOutcome.Completed || TasksTotal == 0 || TasksDone == TasksTotal)
        {
            return;
        }

        ShowTodos([.. Todos.Select(t => t.IsDone ? t : t with { Status = TodoStatus.Completed })]);
        UpdateTodoStep();
    }

    /// <summary>Tool paths may be relative to the agent's working directory; the panel wants them whole.</summary>
    private string ResolvePath(string path)
    {
        try
        {
            // Normalized either way (Codex reports "X:/a/b.cs"): the change lists match rows by path.
            return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(ProjectPath, path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    /// <summary>
    /// What the next plan is a revision of: the plan the reader annotated, its text at
    /// that moment (the agent may overwrite the plan file before re-proposing, so the
    /// old wording is snapshot here rather than read back later), and what was asked.
    /// </summary>
    private (SessionArtifact Plan, string PreviousMarkdown, IReadOnlyList<PlanAnnotation> Notes)? _pendingRevision;

    /// <summary>
    /// The turn the revision request rides on: the one blocked on the refused approval,
    /// the running turn a steered message joined, or the next turn to begin. When that
    /// turn ends without proposing a plan, the request is spent - a plan the agent
    /// proposes much later, unprompted, is not a revision of it.
    /// </summary>
    private TurnActivityItem? _revisionTurn;

    private void NoteRevisionRequest(ToolCallItem call, ApprovalDecision decision)
    {
        if (!call.IsPlan || decision.Behavior != ApprovalBehavior.Deny ||
            Artifacts.FirstOrDefault(a => a.ToolUseId == call.ToolUseId) is not { } plan)
        {
            return;
        }

        IReadOnlyList<PlanAnnotation> notes = plan.SentNotes is { Count: > 0 } sent
            ? sent
            : decision.Message is { Length: > 0 } message ? [new PlanAnnotation("", message)] : [];
        plan.SentNotes = null;
        _pendingRevision = (plan, plan.Markdown, notes);
        _revisionTurn = _activeTurn;
    }

    /// <summary>
    /// An ExitPlanMode plan joins the session's plans the moment it is proposed. Plan mode
    /// writes the plan to a file under .claude/plans first, then proposes that same text:
    /// the file's entry is taken over rather than listed beside it, so one plan is one row.
    /// </summary>
    private void RecordPlanArtifact(ToolCallItem item)
    {
        if (Artifacts.Any(a => a.ToolUseId == item.ToolUseId))
        {
            return;
        }

        var asked = _pendingRevision;
        var source = PlanSourceOf(item);
        var plan = new SessionArtifact
        {
            Kind = SessionArtifactKind.Plan,
            ToolUseId = item.ToolUseId,
            SourcePath = source?.SourcePath,
            Markdown = item.PlanText ?? "",
            UpdatedAt = item.Timestamp,
            Status = SessionArtifactStatus.Proposed,
            Revision = asked is { } from ? new PlanRevision(from.PreviousMarkdown, from.Notes) : null,
        };
        _pendingRevision = null;
        _revisionTurn = null;

        if (source is not null)
        {
            var at = Artifacts.IndexOf(source);
            Artifacts.RemoveAt(at);
            if (ReferenceEquals(_turnPlanFile, source))
            {
                _turnPlanFile = plan;
            }
        }

        Artifacts.Insert(0, plan);

        // Views showing the plan this one replaced follow it: the file row it took over,
        // and - when that is another row - the plan the annotations were sent on.
        if (source is not null && !ReferenceEquals(source, plan))
        {
            PlanReplaced?.Invoke(this, (source, plan));
        }

        if (asked?.Plan is { } annotated && !ReferenceEquals(annotated, source) && !ReferenceEquals(annotated, plan))
        {
            PlanReplaced?.Invoke(this, (annotated, plan));
        }

        PlanProposed?.Invoke(this, plan);
    }

    /// <summary>A plan was just proposed live: the workspace shows it beside the chat.</summary>
    public event EventHandler<SessionArtifact>? PlanProposed;

    /// <summary>
    /// The listed plan document (or earlier proposal of it) a proposal came from: the file
    /// ExitPlanMode names, else one holding the same text, else the plan file this turn wrote.
    /// </summary>
    private SessionArtifact? PlanSourceOf(ToolCallItem item)
    {
        var candidates = Artifacts
            .Where(a => a.SourcePath is not null && a.Kind is SessionArtifactKind.PlanFile or SessionArtifactKind.Plan)
            .ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        if (item.Input.ValueKind == JsonValueKind.Object &&
            item.Input.TryGetProperty("planFilePath", out var named) &&
            named.ValueKind == JsonValueKind.String &&
            named.GetString() is { Length: > 0 } namedPath)
        {
            var full = ResolvePath(namedPath);
            if (candidates.FirstOrDefault(a => string.Equals(a.SourcePath, full, StringComparison.OrdinalIgnoreCase)) is { } byPath)
            {
                return byPath;
            }
        }

        static string Normalize(string? text) => (text ?? "").Replace("\r\n", "\n").Trim();
        var proposed = Normalize(item.PlanText);
        if (candidates.FirstOrDefault(a => Normalize(a.Markdown) == proposed) is { } byText)
        {
            return byText;
        }

        // Edited after it was written (or read back with different whitespace): the plan
        // file touched this turn is still the one being proposed.
        return _turnPlanFile is { } written && candidates.Contains(written) ? written : null;
    }

    /// <summary>Where saved tool images and agent-written markdown documents live.</summary>

    /// <summary>Saved tool images are only session artifacts; a week is long enough to reopen one. Documents saved beside them (.md) are left alone.</summary>
    private static void PruneOldImages(string dir)
    {
        var cutoff = DateTime.UtcNow.AddDays(-7);
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            if (Path.GetExtension(file).ToLowerInvariant() is not (".png" or ".jpg"))
            {
                continue;
            }

            try
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use or locked: it is picked up next time.
            }
        }
    }

    /// <summary>Screenshots and other images a tool returned are kept on disk and listed with the session artifacts.</summary>
    private void RecordImageArtifacts(ToolCallItem call, IReadOnlyList<ResultImage> images)
    {
        var title = call.ToolName.Contains("screenshot", StringComparison.OrdinalIgnoreCase)
            || call.ToolName.Contains("responsive", StringComparison.OrdinalIgnoreCase)
            ? "Browser screenshot"
            : "Image";

        _ = SaveImageArtifactsAsync(call, title, [.. images]);
    }

    /// <summary>Decodes and writes the images off the UI thread (a full-page screenshot is megabytes), then lists them.</summary>
    private async Task SaveImageArtifactsAsync(ToolCallItem call, string title, List<ResultImage> images)
    {
        try
        {
            var paths = await Task.Run(() =>
            {
                var dir = _artifactsDirectory;
                Directory.CreateDirectory(dir);
                PruneOldImages(dir);

                var saved = new List<string>();
                for (var i = 0; i < images.Count; i++)
                {
                    var ext = images[i].MediaType.Contains("jpeg", StringComparison.OrdinalIgnoreCase) ? ".jpg" : ".png";
                    var path = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{i}{ext}");
                    File.WriteAllBytes(path, Convert.FromBase64String(images[i].Base64));
                    saved.Add(path);
                }

                return saved;
            });

            foreach (var path in paths)
            {
                call.AddImage(path);
                Artifacts.Insert(0, new SessionArtifact
                {
                    Kind = SessionArtifactKind.Image,
                    SourcePath = path,
                    ToolUseId = call.ToolUseId,
                    Title = title,
                    Status = SessionArtifactStatus.Saved,
                });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
        }
    }

    private void SetPlanStatus(string toolUseId, SessionArtifactStatus status)
    {
        if (Artifacts.FirstOrDefault(a => a.ToolUseId == toolUseId) is { } artifact)
        {
            // A plan set aside is answered with a denial, whose result must not read as "revised".
            if (artifact.Status == SessionArtifactStatus.Pending && status == SessionArtifactStatus.Revised)
            {
                return;
            }

            artifact.Status = status;
            if (status is SessionArtifactStatus.Accepted or SessionArtifactStatus.Revised)
            {
                _featureLog?.EndPlan(toolUseId, artifact.StatusText);
            }
        }
    }

    /// <summary>
    /// A new prompt while a plan still waits for approval ends that plan's turn: it is denied
    /// (so the agent does not carry on with it) and kept in the list as pending.
    /// </summary>
    private void SetAsidePendingPlan()
    {
        foreach (var call in _toolCalls.Values.Where(c => c.Approval is { IsPlan: true } a && _approvals.ContainsKey(a.RequestId)).ToList())
        {
            SetPlanStatus(call.ToolUseId, SessionArtifactStatus.Pending);
            RespondToApproval(
                call.Approval!.RequestId,
                ApprovalDecision.Deny("The user set this plan aside to send a new request. Do not revise or implement the plan; it stays pending for later. Answer the new message."));
        }
    }

    /// <summary>Puts the feature's plan nobody decided on back in the list as pending, e.g. one stopped on in an earlier session.</summary>
    private void RestorePendingPlan()
    {
        if (_featureLog?.LatestOpenPlan() is { } open &&
            ToolCallItem.PlanInput(open.ToolName, open.Input) is { Length: > 0 } markdown &&
            Artifacts.All(a => a.ToolUseId != open.ToolUseId))
        {
            Artifacts.Insert(0, new SessionArtifact
            {
                Kind = SessionArtifactKind.Plan,
                ToolUseId = open.ToolUseId,
                Markdown = markdown,
                UpdatedAt = open.Timestamp ?? DateTimeOffset.Now,
                Status = SessionArtifactStatus.Pending,
            });
        }
    }

    /// <summary>
    /// The agent registered an artifact through artifact_add: a file it wrote, or markdown
    /// it wants kept as a document. Images and other files open as they do elsewhere.
    /// </summary>
    private void RecordAgentArtifact(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        var title = Str(input, "title");
        var path = Str(input, "path") is { Length: > 0 } p ? ResolvePath(p) : null;
        var markdown = Str(input, "markdown");

        if (path is null && markdown is { Length: > 0 })
        {
            try
            {
                Directory.CreateDirectory(_artifactsDirectory);
                path = Path.Combine(_artifactsDirectory, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}.md");
                File.WriteAllText(path, markdown);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }
        }

        if (path is null)
        {
            return;
        }

        var ext = Path.GetExtension(path).ToLowerInvariant();
        var kind = ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" ? SessionArtifactKind.Image
            : ext == ".md" ? SessionArtifactKind.PlanFile
            : SessionArtifactKind.File;

        var existing = Artifacts.FirstOrDefault(a => a.SourcePath is not null && string.Equals(a.SourcePath, path, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.UpdatedAt = DateTimeOffset.Now;
            Artifacts.Move(Artifacts.IndexOf(existing), 0);
            return;
        }

        Artifacts.Insert(0, new SessionArtifact
        {
            Kind = kind,
            SourcePath = path,
            Title = string.IsNullOrWhiteSpace(title) ? Path.GetFileName(path) : title.Trim(),
            Status = SessionArtifactStatus.Saved,
        });
    }

    /// <summary>
    /// A markdown file written under a plans folder is a plan document: it joins the
    /// session's plans (once per path), and later writes refresh it.
    /// </summary>
    private void TrackPlanFile(FileChange change)
    {
        if (change.Kind == FileChangeKind.Delete)
        {
            return;
        }

        // Other agent-written files are listed only when the agent adds them (artifact_add).
        var isPlan = SessionArtifact.IsPlanPath(change.FilePath);
        var existing = Artifacts.Any(a => a.SourcePath is not null && string.Equals(a.SourcePath, change.FilePath, StringComparison.OrdinalIgnoreCase));
        if (!isPlan && !existing)
        {
            return;
        }

        var content = change.NewContent;
        if (content is null)
        {
            try
            {
                content = File.Exists(change.FilePath) ? File.ReadAllText(change.FilePath) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                content = null;
            }
        }

        var artifact = Artifacts.FirstOrDefault(a =>
            a.SourcePath is not null && a.Kind != SessionArtifactKind.Image && string.Equals(a.SourcePath, change.FilePath, StringComparison.OrdinalIgnoreCase));

        if (artifact is null)
        {
            artifact = new SessionArtifact
            {
                Kind = isPlan ? SessionArtifactKind.PlanFile : SessionArtifactKind.File,
                SourcePath = change.FilePath,
                Title = isPlan ? "Plan" : Path.GetFileName(change.FilePath),
                Status = SessionArtifactStatus.Saved,
            };
            Artifacts.Insert(0, artifact);
        }
        else if (Artifacts.IndexOf(artifact) > 0)
        {
            Artifacts.Move(Artifacts.IndexOf(artifact), 0);
        }

        if (isPlan)
        {
            artifact.Markdown = content ?? artifact.Markdown;
            _turnPlanFile = artifact;
        }

        artifact.UpdatedAt = DateTimeOffset.Now;
    }

    /// <summary>Why ask mode turned a tool down, in words the model acts on.</summary>
    private const string AskModeDenial =
        "Ask mode is on: the user wants an explanation only, so nothing may be edited, created, " +
        "deleted or run. Reading files and searching the project or the web are fine. Answer in chat " +
        "instead - describe the change and show the code.";

    /// <summary>
    /// Shows the approval and relays the answer. Runs detached from the event handler, so
    /// a failure is dealt with here: the request is denied (the CLI would otherwise wait
    /// for an answer forever) and the transcript says why.
    /// </summary>
    private async Task HandleApprovalAsync(ApprovalRequested approval)
    {
        try
        {
            await HandleApprovalCoreAsync(approval);
        }
        catch (Exception ex)
        {
            _approvals.Remove(approval.RequestId);
            OnApprovalsChanged();
            Add(new NoticeItem { Text = $"Could not ask about {approval.ToolName}: {ex.Message}", Severity = NoticeSeverity.Error });

            if (_session is { } session)
            {
                try
                {
                    await session.RespondToApprovalAsync(approval.RequestId, ApprovalDecision.Deny("Codale could not show this request."));
                }
                catch (Exception)
                {
                }
            }
        }
    }

    /// <summary>
    /// The risk of the shell command an approval is for, with a one-line "why" for the card.
    /// <summary>
    /// Assessments for a shell command approval: deterministic risk check plus baseline description.
    /// Anything that is not a shell command with a readable command line counts as <see cref="ShellRisk.Caution"/>,
    /// so it is never auto-approved by mistake.
    /// </summary>
    private ShellAssessment ShellApprovalAssessment(ApprovalRequested approval, out string? command, out string? hint)
    {
        command = ToolCallItem.CommandInput(approval.ToolName, approval.Input);
        hint = approval.Input.ValueKind == JsonValueKind.Object &&
            approval.Input.TryGetProperty("description", out var desc) &&
            desc.ValueKind == JsonValueKind.String
                ? desc.GetString()?.Trim()
                : null;

        if (!ToolCallItem.IsShellName(approval.ToolName) || string.IsNullOrWhiteSpace(command))
        {
            return new ShellAssessment("", ShellRisk.Caution, "");
        }

        var assessment = ShellCommandAnalyzer.Assess(command, ProjectPath, hint, ExtraRoots);
        if (assessment.Risk == ShellRisk.Safe)
        {
            var kind = ShellCommandClassifier.Classify(command, ProjectPath, ExtraRoots);
            if (kind.Class is ShellClass.Write or ShellClass.Delete or ShellClass.Unknown)
            {
                assessment = assessment with { Risk = ShellRisk.Caution, Reason = kind.Reason };
            }
            else if (kind.Class == ShellClass.Danger)
            {
                assessment = assessment with { Risk = ShellRisk.Danger, Reason = kind.Reason };
            }
        }

        return assessment;
    }

    private bool _phoneOffered;

    /// <summary>
    /// The CLI recognised an Android project: offer, once per chat, to switch the Phone tools
    /// on for it. Nothing is offered when they are already on or their server did not ship.
    /// </summary>
    private void OfferPhoneTools()
    {
        if (_phoneOffered || _mcpSettings is not { PhoneAvailable: true } settings || settings.PhoneMode == AgentToolMode.Allow)
        {
            return;
        }

        _phoneOffered = true;
        Add(new NoticeItem
        {
            Text = "This looks like an Android project. Allow Phone Use so the agent can install, launch and inspect the app on a device or emulator?",
            ActionText = "Allow Phone Use",
            Action = () =>
            {
                settings.PhoneMode = AgentToolMode.Allow;
                Add(new NoticeItem { Text = "Phone Use is allowed. It starts with the next session; installing, clearing data and shell commands on the device still ask first." });
                return Task.CompletedTask;
            },
        });
    }

    /// <summary>Why a high-risk MCP tool asks, and what approving it does, so the reader can judge the risk.</summary>
    private static (string Why, string Effect)? McpRiskNote(string toolName) => toolName[(toolName.LastIndexOf("__", StringComparison.Ordinal) + 1)..].TrimStart('_') switch
    {
        "phone_install" => ("Installs an app on the connected phone.", "Risk: medium. Adds software to the device; it can be uninstalled later."),
        "phone_uninstall" => ("Removes an app from the connected phone.", "Risk: high. The app and its data are deleted."),
        "phone_clear_data" => ("Wipes an app's data on the connected phone.", "Risk: high. Logins, settings and saved files of that app are erased and cannot be undone."),
        "phone_push" => ("Copies a file from the project onto the phone.", "Risk: medium. Can overwrite an existing file on the device."),
        "phone_shell" => ("Runs a shell command on the phone.", "Risk: high. The command can change device settings or delete files."),
        "computer_type" => ("Types text on your desktop into the focused window.", "Risk: medium. The text goes wherever focus is, such as a terminal or form."),
        "computer_key" => ("Presses keys or shortcuts on your desktop.", "Risk: medium. Shortcuts can close windows, submit forms or trigger commands."),
        "browser_upload" => ("Uploads a project file through the browser.", "Risk: medium. The file is sent to the website open in the page."),
        "browser_evaluate" => ("Runs JavaScript inside the current web page.", "Risk: medium. The script can read or change page data and act as your logged-in session."),
        _ => null,
    };

    /// <summary>Files the user attached this session (picked ones live anywhere on disk); the agent may read them.</summary>
    private readonly HashSet<string> _attachedPaths = [with(StringComparer.OrdinalIgnoreCase)];

    private bool IsReadOfAttachedFile(ApprovalRequested approval) =>
        approval.ToolName == "Read" &&
        approval.Input.ValueKind == JsonValueKind.Object &&
        approval.Input.TryGetProperty("file_path", out var path) &&
        path.ValueKind == JsonValueKind.String &&
        path.GetString() is { Length: > 0 } file &&
        _attachedPaths.Contains(Path.GetFullPath(file));

    private async Task HandleApprovalCoreAsync(ApprovalRequested approval)
    {
        // The order of the first checks lives in ApprovalRouting. Each allow answers yes; the governed
        // modes consult ApprovalPolicy below; everything else continues to the shell and planning checks.
        var step = ApprovalRouting.Route(PermissionMode, approval.ToolName,
            IsReadOfAttachedFile(approval), McpServerSpec.RunsUnasked(_sessionMcpServers, approval.ToolName));
        if (step is ApprovalStep.AllowAttachedRead or ApprovalStep.AllowUnasked or ApprovalStep.AllowEdit)
        {
            if (_session is { } allowing)
            {
                await allowing.RespondToApprovalAsync(approval.RequestId, ApprovalDecision.Allow());
            }

            return;
        }

        var governed = ApprovalPolicy.Governs(PermissionMode);
        if (governed)
        {
            var policyCommand = ToolCallItem.CommandInput(approval.ToolName, approval.Input);
            var plan = ApprovalPolicy.Decide(PermissionMode, approval.ToolName, policyCommand, approval.Input,
                ProjectPath, ExtraRoots, McpRiskNote(approval.ToolName) is not null);
            if (plan.Verdict != ApprovalVerdict.Ask)
            {
                if (plan.Verdict == ApprovalVerdict.Deny && _toolCalls.TryGetValue(approval.ToolUseId ?? "", out var blocked))
                {
                    blocked.Status = ToolCallStatus.Denied;
                }

                if (_session is { } deciding)
                {
                    await deciding.RespondToApprovalAsync(approval.RequestId, plan.Verdict == ApprovalVerdict.Allow
                        ? ApprovalDecision.Allow()
                        : ApprovalDecision.Deny(plan.Reason));
                }

                return;
            }
        }

        // A shell command that trips no risk rule runs without asking; one that does is shown with
        // why, so the reader decides it knowing what it touches.
        var shellAssessment = ShellApprovalAssessment(approval, out var shellCommand, out var shellHint);
        // Windows may request approval even for reads in Codex's planning sandbox.
        // Risk "Safe" is insufficient here: it also includes builds and unknown programs.
        var requiresPlanApproval = PermissionMode == "plan" &&
            approval.ToolName is "Edit" or "Write" or "MultiEdit" or "NotebookEdit" or "Bash" or "PowerShell" or "Permissions";
        if (!governed && await PlanningApproval.TryApproveInspectionAsync(
            PermissionMode, IsAutomaticMode, approval.ToolName, shellCommand, async () =>
            {
                if (_session is { } planning)
                    await planning.RespondToApprovalAsync(approval.RequestId, ApprovalDecision.Allow());
            }))
        {
            return;
        }

        if (!governed && !requiresPlanApproval && PermissionMode is not ("manual" or "default") &&
            shellAssessment.Risk == ShellRisk.Safe && _smart.Settings.AutoApproveSafeShell)
        {

            if (_session is { } running)
            {
                await running.RespondToApprovalAsync(approval.RequestId, ApprovalDecision.Allow());
            }

            return;
        }

        // Shell commands are often just reads (listing, searching), and a CLI that cannot
        // sandbox them - codex on Windows - asks about every one: the reader decides those.
        if (!governed && IsAskMode && approval.ToolName is not ("AskUserQuestion" or "Bash"))
        {
            if (_toolCalls.TryGetValue(approval.ToolUseId ?? "", out var refused))
            {
                refused.Status = ToolCallStatus.Denied;
            }


            if (_session is { } asking)
            {
                await asking.RespondToApprovalAsync(approval.RequestId, ApprovalDecision.Deny(AskModeDenial));
            }

            return;
        }

        // Full mode never stops to confirm: the CLI still asks for MCP servers with ask rules and for
        // protected paths even under bypassPermissions, and those go through here. So does everything
        // after "Allow for this turn". Questions and plans are not confirmations - they need the reader's
        // answer - so they are still shown.
        if (!requiresPlanApproval && (IsFullMode || _allowRestOfTurn) && !NeedsReaderAnswer(approval.ToolName))
        {

            if (_session is { } unattended)
            {
                await unattended.RespondToApprovalAsync(approval.RequestId, ApprovalDecision.Allow());
            }

            return;
        }

        if (!_toolCalls.TryGetValue(approval.ToolUseId ?? "", out var pending))
        {
            // An approval with no transcript row yet: give it a row of its own, so
            // the question is visible and answerable regardless.
            pending = CreateToolCall(approval.ToolUseId ?? approval.RequestId, approval.ToolName, approval.Input);

            if (approval.ToolUseId is { Length: > 0 } id)
            {
                _toolCalls[id] = pending;
            }

            AddToolStep(pending);
        }
        else if (_hiddenCalls.Remove(pending.ToolUseId))
        {
            // A call normally kept out of the timeline now needs an answer: it has to
            // be on screen for that.
            AddToolStep(pending);
        }

        pending.Status = ToolCallStatus.AwaitingApproval;
        pending.Diff ??= ToolDiffs.FromInput(approval.ToolName, approval.Input);

        // The question has to be on screen to be answered, so the step reopens - and
        // its explore group and the turn's timeline with it - even if the reader had
        // folded any of them.
        pending.ReopenForApproval();
        if (_activeTurn is { } turn)
        {
            turn.IsExpanded = true;
        }

        // The question lives on the transcript row; the click answers here.
        var answered = new TaskCompletionSource<ApprovalDecision>();
        _approvals[approval.RequestId] = answered;
        OnApprovalsChanged();
        var mcpRisk = McpRiskNote(approval.ToolName);
        var approvalItem = new ApprovalRequestItem
        {
            RequestId = approval.RequestId,
            ToolName = approval.ToolName,
            Input = approval.Input,
            IsPlan = string.Equals(approval.ToolName, "ExitPlanMode", StringComparison.Ordinal),
            Description = mcpRisk is { } known ? known.Why : shellAssessment.Description,
            Risk = shellAssessment.Risk,
            RiskNote = mcpRisk is { } noted ? noted.Effect : ToolCallItem.IsShellName(approval.ToolName) ? shellAssessment.FormatRiskNote() : "",
            Questions = ApprovalRequestItem.ParseQuestions(approval.Input),
            // No shortcut into a mode Codale does not offer ("Allow all edits this session" = acceptEdits).
            Suggestions = [.. approval.Suggestions
                .Where(s => !string.Equals(s.Type, "addRules", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(s.Type, "addRule", StringComparison.OrdinalIgnoreCase) &&
                            !(s.Type == "setMode" && s.Mode is { } suggested && AgentModePolicy.ToSupported(suggested) != suggested))
                .Select(s => new SuggestionOption { RequestId = approval.RequestId, Suggestion = s })],
        };
        pending.Approval = approvalItem;

        // Show the deterministic assessment immediately. Optional local inference only
        // improves a visible confirmation; it never changes automatic approval decisions.
        using var assessmentDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        if (mcpRisk is null && ToolCallItem.IsShellName(approval.ToolName) &&
            shellCommand is { Length: > 0 and <= 12000 } && _smart.Settings.SmartFeatureEnabled("assess") &&
            (_decider.IsAvailable || _smart.Instance.Status.State == Codale.Smart.SmartState.Ready))
            _ = EnhanceConfirmationAsync(pending, approvalItem, answered.Task, shellCommand, shellAssessment, assessmentDeadline.Token);

        // The turn is blocked on the reader from here: say so, in case they are elsewhere.
        AttentionNeeded?.Invoke(this, pending.Approval switch
        {
            { IsAskUserQuestion: true } ask => new AttentionRequest(
                AttentionKind.Question, ask.Questions[0].Text),
            { IsPlan: true } => new AttentionRequest(
                AttentionKind.Plan, pending.Summary is { Length: > 0 } headline ? headline : "A plan is ready for review."),
            var permission => new AttentionRequest(
                AttentionKind.Permission,
                $"{permission.QuestionHeader} {(permission.Description.Length > 0 ? permission.Description : pending.Target)}".Trim()),
        });

        ApprovalDecision decision;
        try { decision = await answered.Task; }
        finally { assessmentDeadline.Cancel(); }

        _approvals.Remove(approval.RequestId);
        OnApprovalsChanged();
        pending.Approval = null;

        // The CLI withdrew the question (the turn was interrupted): the tool never ran, and the CLI
        // is no longer waiting for an answer, so none is sent.
        if (_withdrawnApprovals.Remove(approval.RequestId))
        {
            pending.Status = ToolCallStatus.Failed;
            pending.Duration ??= DateTimeOffset.Now - pending.Timestamp;
            pending.AutoCollapse();
            return;
        }
        NoteRevisionRequest(pending, decision);
        pending.Status = decision.Behavior == ApprovalBehavior.Allow
            ? ToolCallStatus.Running
            : ToolCallStatus.Denied;

        if (decision.AcceptedSuggestion is { Mode: { Length: > 0 } mode })
        {
            PermissionMode = mode;
        }

        var approvalSession = _session;
        var approvalModeVersion = _modeSelectionVersion;
        if (approvalSession is not null)
        {
            // The session gets the CLI half of the chosen mode: codex starts implementing an approved
            // plan inside this answer, and the host id for Full ("auto") would run it on-request -
            // asking about every command - instead of never.
            await approvalSession.RespondToApprovalAsync(approval.RequestId, decision.SwitchToMode is { Length: > 0 } switchTo
                ? decision with { SwitchToMode = CliMode(switchTo) }
                : decision);
        }

        if (decision.SwitchToMode is { Length: > 0 } chosen && approvalModeVersion == _modeSelectionVersion &&
            ReferenceEquals(approvalSession, _session))
        {
            // An Auto-routed plan uses the chosen work mode for this turn, then
            // returns to Auto. Other starting modes keep the user's chosen mode.
            // "chosen" is a host mode id; the CLI half goes through CliMode, so Auto
            // ("automatic") lands on the CLI's "auto" and Full on "bypassPermissions".
            if (_modeRestore.RestoreMode != AutomaticMode)
            {
                _modeRestore.Clear();
            }
            PermissionMode = chosen;
            RestorePlanEffort();

            await QueuePermissionModeSwitch(chosen, restartOnFailure: false);
        }
    }

    /// <summary>
    /// The user answered an inline approval card. Completing here resumes the
    /// handler waiting above on the UI thread; an unknown id (session gone, answer
    /// twice) is simply dropped.
    /// </summary>
    public void RespondToApproval(string requestId, ApprovalDecision decision)
    {
        if (_approvals.TryGetValue(requestId, out var answered))
        {
            answered.TrySetResult(decision);
        }
    }

    /// <summary>Approvals the CLI took back before they were answered; see <see cref="WithdrawApproval"/>.</summary>
    private readonly HashSet<string> _withdrawnApprovals = [];

    /// <summary>Closes the card of an approval the CLI withdrew (<see cref="ApprovalCancelled"/>).</summary>
    private void WithdrawApproval(string requestId)
    {
        if (_approvals.TryGetValue(requestId, out var answered))
        {
            _withdrawnApprovals.Add(requestId);
            answered.TrySetResult(ApprovalDecision.Deny("Withdrawn by the CLI."));
        }
    }

    /// <summary>A question or a plan: an answer only the reader can give, never auto-allowed.</summary>
    private static bool NeedsReaderAnswer(string toolName) => toolName is "AskUserQuestion" or "ExitPlanMode";

    /// <summary>
    /// "Allow for this turn": allows this confirmation and every other one waiting now, and answers
    /// yes to the rest of the turn's confirmations without asking. Questions and plans still wait.
    /// </summary>
    public void AllowRestOfTurn(string requestId)
    {
        _allowRestOfTurn = true;
        var waiting = _toolCalls.Values
            .Select(c => c.Approval)
            .Where(a => a is not null && !a.IsAskUserQuestion && !a.IsPlan && _approvals.ContainsKey(a.RequestId))
            .Select(a => a!.RequestId)
            .Append(requestId)
            .Distinct()
            .ToList();

        foreach (var id in waiting)
        {
            RespondToApproval(id, ApprovalDecision.Allow());
        }
    }

    /// <summary>The currently pending approval awaiting user response, if any.</summary>
    public ApprovalRequestItem? ActiveApproval =>
        _toolCalls.Values
            .Select(c => c.Approval)
            .LastOrDefault(a => a is not null && _approvals.ContainsKey(a.RequestId));

    /// <summary>Accepts the currently active approval prompt (Enter accelerator / keyboard shortcut).</summary>
    public bool AcceptActiveApproval()
    {
        if (ActiveApproval is not { } approval)
        {
            return false;
        }

        if (approval.IsAskUserQuestion)
        {
            if (approval.IsLast && approval.CanSubmit)
            {
                RespondToAskUserQuestion(approval);
                return true;
            }

            if (!approval.IsLast && approval.CanAdvance)
            {
                approval.Next();
                return true;
            }

            return false;
        }

        if (approval.IsPlan)
        {
            RespondToApproval(
                approval.RequestId,
                new ApprovalDecision { Behavior = ApprovalBehavior.Allow, SwitchToMode = "manual" });
            return true;
        }

        RespondToApproval(approval.RequestId, ApprovalDecision.Allow());
        return true;
    }

    /// <summary>Declines the currently active approval prompt (Esc accelerator / keyboard shortcut).</summary>
    public bool DeclineActiveApproval()
    {
        if (ActiveApproval is not { } approval)
        {
            return false;
        }

        if (approval.IsAskUserQuestion)
        {
            RespondToApproval(
                approval.RequestId,
                ApprovalDecision.Deny("The user chose not to answer. Continue with your best judgement."));
            return true;
        }

        if (approval.IsPlan)
        {
            RespondToApproval(
                approval.RequestId,
                ApprovalDecision.Deny("The user declined this plan from Codale."));
            return true;
        }

        RespondToApproval(
            approval.RequestId,
            ApprovalDecision.Deny("The user denied this from Codale."));
        return true;
    }

    /// <summary>
    /// Annotations sent back on a plan. While the plan still awaits approval the turn is
    /// blocked on it, so the annotations answer that approval as a revision (the old plan
    /// is replaced and the turn carries on). Otherwise they go out as a new plan turn.
    /// </summary>
    /// <param name="annotated">The plan the annotations were taken on, when the sender knows it.</param>
    public Task SendPlanRevisionAsync(string message, SessionArtifact? annotated = null)
    {
        var pending = _toolCalls.Values
            .Select(c => c.Approval)
            .FirstOrDefault(a => a is { IsPlan: true } && _approvals.ContainsKey(a.RequestId));

        if (pending is null)
        {
            // No approval to answer: the annotated plan's turn is over, so the revision
            // travels as a fresh plan turn. Remember what is being revised - the plan and
            // its text as it stands now, before the agent overwrites the file - or the
            // next proposal arrives with no Revision and shows no markers. The request
            // rides the turn this message joins: the running one when it steers, else
            // the turn it opens (BeginTurn binds that one).
            if (annotated is { } plan)
            {
                IReadOnlyList<PlanAnnotation> notes = plan.SentNotes is { Count: > 0 } sent
                    ? sent
                    : [.. plan.Annotations];
                _pendingRevision = (plan, plan.Markdown, notes);
                _revisionTurn = IsBusy && _activeTurn is not null ? _activeTurn : null;
            }

            return SendRoutedAsync(message, [], RouteIntent.Plan);
        }

        RespondToApproval(
            pending.RequestId,
            ApprovalDecision.Deny($"The user reviewed the plan and asked for revisions. {message}\n\nRevise the plan and present it again."));
        return Task.CompletedTask;
    }

    /// <summary>
    /// AskUserQuestion is the one tool where a bare "allow" is meaningless: the CLI
    /// reads the user's selections out of <c>updatedInput.answers</c> - a map of
    /// question text to the chosen label (an array for multi-select) - and reports
    /// "the user did not answer" when they are missing. The updated input must be
    /// the original fields verbatim plus answers; anything else is rejected.
    /// </summary>
    public void RespondToAskUserQuestion(ApprovalRequestItem approval)
    {
        var answers = new Dictionary<string, object?>();

        foreach (var question in approval.Questions)
        {
            // Picked labels plus the typed "Other" answer, which the CLI takes as
            // one more label - a free-text answer is still an answer.
            var selected = question.Answers;

            if (selected.Count > 0)
            {
                var val = question.MultiSelect ? selected : (object)selected[0];
                answers[question.Text] = val;
                if (question.Id is { Length: > 0 } id && id != question.Text)
                {
                    answers[id] = val;
                }
            }
        }

        // The step folds to what was answered, so the timeline reads "Asked you ·
        // Auth method → OAuth" rather than repeating the question.
        if (_toolCalls.Values.FirstOrDefault(c => ReferenceEquals(c.Approval, approval)) is { } call)
        {
            call.AskedAnswers = [.. approval.Questions.Select(q => new AskedQuestion(q.Header, q.Text, q.IsAnswered ? string.Join(", ", q.Answers) : null))];
            call.AnswerSummary = string.Join("  ·  ", approval.Questions
                .Where(q => q.IsAnswered)
                .Select(q => $"{(q.HasHeader ? q.Header : Shorten(q.Text, 48))} → {string.Join(", ", q.Answers)}"));
        }

        var decision = new ApprovalDecision
        {
            Behavior = ApprovalBehavior.Allow,
            UpdatedInput = BuildAnsweredInput(approval.Input, answers),
        };

        RespondToApproval(approval.RequestId, decision);
    }

    /// <summary>
    /// The question-and-answer record of a finished AskUserQuestion call: the answers the reader
    /// submitted here, or - read back from a transcript - the ones its result text quotes. Null when
    /// neither names an answer, so an unfamiliar result shape still shows as the CLI wrote it.
    /// </summary>
    private static string? AskTranscript(ToolCallItem call, string? resultText)
    {
        var asked = call.AskedAnswers is { Count: > 0 } live ? live : AskedQuestions.Read(call.Input, resultText);
        return asked.Any(q => q.Answer is { Length: > 0 }) ? AskedQuestions.Format(asked) : null;
    }

    private static string Shorten(string text, int max)
    {
        var single = text.ReplaceLineEndings(" ").Trim();
        return single.Length > max ? single[..max].TrimEnd() + "…" : single;
    }

    private static JsonElement? BuildAnsweredInput(
        JsonElement input, Dictionary<string, object?> answers)
    {
        if (input.ValueKind != JsonValueKind.Object || answers.Count == 0)
        {
            return null;
        }

        if (JsonNode.Parse(input.GetRawText()) is not JsonObject node)
        {
            return null;
        }

        node["answers"] = JsonSerializer.SerializeToNode(answers);
        return JsonSerializer.SerializeToElement(node);
    }

    /// <summary>The session is gone; nothing is coming to answer the open questions.</summary>
    private void AbandonPendingApprovals()
    {
        _allowRestOfTurn = false;
        foreach (var answered in _approvals.Values)
        {
            answered.TrySetResult(ApprovalDecision.Deny("The session ended before this was answered."));
        }

        _approvals.Clear();
        OnApprovalsChanged();
    }

    [RelayCommand]
    private Task SendAsync() => SendCoreAsync(planOnly: false);

    /// <summary>Ctrl+Enter: send a temporary plan turn, promoting Lite to Flash.</summary>
    [RelayCommand]
    private Task SendPlanAsync() => SendCoreAsync(planOnly: true);

    private async Task SendCoreAsync(bool planOnly)
    {
        // A WinUI TextBox stores line breaks as a bare \r, pasted \r\n included;
        // the CLI and the transcript expect \n.
        var text = Draft.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        var attachments = Attachments.Select(a => a.ToTurnAttachment()).ToList();

        if (text.Length == 0 && attachments.Count == 0) return;
        await WaitForSessionConfigurationAsync();
        if (_session is null || !IsConnected || IsConnecting || IsPreparingTurn || _briefing is not null)
        {
            return;
        }

        // Both providers use the same explicit boundary: leave the old session intact for resume.
        // A new history entry is allocated only when the next prompt is submitted.
        if (attachments.Count == 0 &&
            text.Equals("/clear", StringComparison.OrdinalIgnoreCase))
        {
            Draft = "";
            await DisposeSessionAsync();
            ResetForNewSession();
            await ConnectAsync();
            return;
        }

        if (HasRunningSpecialist)
        {
            var activeSpecialist = _specialists.LastOrDefault(s => s.Session.IsRunning);
            if (activeSpecialist is not null) SpecialistDetailsRequested?.Invoke(this, activeSpecialist);
            ComposerNotice = new NoticeItem { Text = "Continue this answer or planning session in the pane on the right, or stop it before sending another request.", Severity = NoticeSeverity.Info };
            return;
        }

        // A mid-turn message belongs to the running prompt; only a fresh one starts a new segment.
        if (!IsBusy)
        {
            Status.BeginPrompt();

            // Every fresh prompt in Auto is read on its own: an ask turn Auto routed
            // earlier that never handed the mode back is undone before this one goes out.
            await ReturnFromRoutedAskAsync();
        }

        if (IsAutomaticMode && !IsBusy && !planOnly && !text.StartsWith('/'))
        {
            using var preparation = new CancellationTokenSource();
            using var stopped = new CancellationTokenSource();
            using var routing = CancellationTokenSource.CreateLinkedTokenSource(preparation.Token, stopped.Token);
            _briefing = stopped;

            // Show the prompt at once; routing and context retrieval happen under it.
            var composerAttachments = Attachments.ToList();
            var shown = new UserMessageItem { Text = text, Attachments = attachments };
            Draft = "";
            Attachments.Clear();
            Add(shown);
            TrimTranscript();
            _preShown = (shown, composerAttachments);
            // Reserve the routing row before the activity block. That block grows in
            // place as tools run, so appending the result later puts it after the work.
            var routingStatus = new NoticeItem { Text = "Auto Mode · Routing…" };
            Add(routingStatus);
            BeginTurn();
            _preparingTask = "routing";
            _activeTurn!.LiveStage = "Routing";
            try
            {
                await RouteAndSendAsync();
            }
            finally
            {
                // Never reached the turn (stopped, or setup failed): put it back in the composer.
                if (_preShown is { } unsent)
                {
                    _preShown = null;
                    _preparingTask = null;
                    var abandoned = _activeTurn;
                    EndTurn(TurnOutcome.NotSent);
                    if (abandoned is not null) Items.Remove(abandoned);
                    Items.Remove(unsent.Item);
                    Reflow();
                    Draft = text;
                    foreach (var attachment in unsent.Composer) Attachments.Add(attachment);
                }
            }
            return;

            async Task RouteAndSendAsync()
            {
                // The auto mode enhancer (ChatViewModel.Routing.cs): the mode for the turn, and whether the prompt belongs to another session.
                var decision = MessageRouting.RouteWithoutModel(text);
                var routingClock = System.Diagnostics.Stopwatch.StartNew();
                TopicRedirect? redirect = null;
                try
                {
                    (decision, redirect) = await RouteSmartAsync(text, shown, routing.Token);
                }
                catch (OperationCanceledException) { if (stopped.IsCancellationRequested) return; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Trace.TraceWarning($"Could not load context for automatic routing: {ex}");
                    _autoAssessment = null;
                    OnPropertyChanged(nameof(AutoRoutingDetails));
                }
                finally
                {
                    routingClock.Stop();
                    // Routed on: the row goes. Stopped or held back: the row is finished in place, and it stays.
                    if (!stopped.IsCancellationRequested && redirect is null) RemovePreparationNotice(routingStatus);
                    else CompletePreparationNotice(routingStatus,
                        $"Auto Mode · {routingClock.Elapsed.TotalSeconds:0.00}s · {(stopped.IsCancellationRequested ? "Stopped" : "Suggested another session")} · {_autoAssessment?.Source ?? "Local"}");
                    _briefing = null;
                }
                if (stopped.IsCancellationRequested) return;
                // Held back, not sent: the prompt returns to the composer while the user picks its session.
                if (redirect is not null) { OfferRedirect(redirect); return; }
                if (!IsAutomaticMode)
                {
                    await SendTurnAsync(text, attachments, planOnly: PermissionMode == "plan", askOnly: IsAskMode, preparation.Token);
                    return;
                }
                if (await TryApplyAutoConfigurationAsync(text, attachments)) return;
                if (_autoAssessment?.Topic == "current" && _specialists.LastOrDefault() is { } pendingPlanner &&
                    pendingPlanner.Session.Snapshot.Planner && !pendingPlanner.Session.Snapshot.HandedOff &&
                    !pendingPlanner.Status.StartsWith("Stopped")) decision = decision with { Intent = RouteIntent.Plan };
                if (decision.Intent is RouteIntent.Ask or RouteIntent.Plan)
                    await StartSpecialistAsync(text, attachments, decision.Intent, preparation.Token);
                else
                {
                    _answerSpecialist = null;
                    await SendRoutedAsync(text, attachments, decision.Intent, preparation.Token);
                }
            }
        }
        await SendTurnAsync(text, attachments, planOnly, askOnly: IsAskMode && !planOnly);
    }

    /// <summary>
    /// Sends a message the router already read: a plan turn, an explain-only turn, or
    /// a plain one - each in its own mode for the turn, back to Automatic after.
    /// </summary>
    public async Task SendRoutedAsync(string text, IReadOnlyList<TurnAttachment> attachments, RouteIntent intent, CancellationToken preparationToken = default)
    {
        if (_session is null || !IsConnected)
        {
            // Nothing to send it to (a new session that failed to start): it waits in the composer.
            Draft = text;
            return;
        }

        await SendRoutedCoreAsync(text, attachments, intent, preparationToken);
    }

    private async Task SendRoutedCoreAsync(string text, IReadOnlyList<TurnAttachment> attachments, RouteIntent intent, CancellationToken preparationToken)
    {
        switch (intent)
        {
            case RouteIntent.Plan:
                await SendTurnAsync(text, attachments, planOnly: true, askOnly: false, preparationToken);
                break;

            case RouteIntent.Ask:
                await SendTurnAsync(text, attachments, planOnly: false, askOnly: true, preparationToken);
                break;

            default:
                await SendTurnAsync(text, attachments, planOnly: false, askOnly: false, preparationToken);
                break;
        }
    }

    /// <summary>Sends the CLI's /compact, leaving whatever the user was typing in the composer.</summary>
    public async Task CompactAsync()
    {
        if (_session is null || !IsConnected || IsBusy)
        {
            return;
        }

        Features?.Knowledge.Warm(ProjectPath);
        var draft = Draft;
        var attachments = Attachments.ToList();
        await SendTurnAsync("/compact", [], planOnly: false, askOnly: false);
        Draft = draft;
        foreach (var attachment in attachments)
        {
            Attachments.Add(attachment);
        }
    }

    private async Task<bool> PrepareSessionForTurnAsync(bool planOnly, bool askOnly)
    {
        if (IsPreparingTurn) return false;
        IsPreparingTurn = true;
        try
        {
            await WaitForSessionConfigurationAsync();
            await _browserViewportRestore;
            if (_selectedTier != "cli" && !_planEffort.IsRaised)
            {
                var (model, effort) = TierConfig(_selectedTier);
                await UpdateTierAsync(_selectedTier, model, effort);
            }

            // MCP settings and Claude's extra directories are read when the CLI starts.
            var toolsChanged = _mcpSettings is not null &&
                (_sessionToolModes != _mcpSettings.ModesKey() ||
                _sessionExtensionsKey != _mcpSettings.ExtensionsKey() ||
                !_sessionMcpServers.Where(s => s.Name is McpServerSettings.BrowserName or McpServerSettings.ComputerName or McpServerSettings.PhoneName)
                    .Select(s => s.Name).OrderBy(n => n, StringComparer.Ordinal)
                    .SequenceEqual(_mcpSettings.Servers().Select(s => s.Name).OrderBy(n => n, StringComparer.Ordinal), StringComparer.Ordinal));
            var effortChanged = _liveEffort != ClampEffort(RequestedEffort);
            if (_session is not null && (toolsChanged ||
                (!IsCodexSession && !_connectedFolders.SequenceEqual(ExtraRoots, StringComparer.OrdinalIgnoreCase)) ||
                (effortChanged && !await TryApplyModelEffortLiveAsync(RequestedModel, RequestedEffort))))
            {
                await RestartWithCurrentConfigAsync();
            }

            _preparingTask = null;
            if (planOnly && _activeTurn is { } planning) planning.LiveStage = "Entering plan mode";
            if (planOnly) return await EnterPlanModeAsync();
            if (askOnly && IsAutomaticMode) return EnterAskTurn();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportSessionStorageError("Could not read the session configuration. Try sending again.", ex);
            return false;
        }
        finally
        {
            IsPreparingTurn = false;
        }
    }

    private async Task SendTurnAsync(string text, IReadOnlyList<TurnAttachment> attachments, bool planOnly, bool askOnly, CancellationToken preparationToken = default, string? displayText = null)
    {
        var compact = IsCompactCommand(text);

        // A message sent while a turn runs steers it: the CLI folds it into the running
        // turn (one result closes both), so it must not stop or restart anything here.
        if (IsBusy && _activeTurn is not null && _session is { } running)
        {
            SetAsidePendingPlan();
            await SteerTurnAsync(running, text, attachments);
            return;
        }

        if (!await PrepareSessionForTurnAsync(planOnly, askOnly)) return;
        var session = _session;
        if (session is null || !IsConnected) return;

        var pre = _preShown;
        _preShown = null;
        var composerAttachments = pre?.Composer ?? [.. Attachments];
        Draft = "";
        NextPromptSuggestion = null;
        Attachments.Clear();
        ComposerNotice = null;
        IsBusy = true;
        LastUserPrompt = text;
        if (!compact)
        {
            Status.BeginPrompt(displayText ?? text);
            PromptStarted?.Invoke(this, EventArgs.Empty);
        }
        // displayText: what the chat and its history show when the prompt is long machine text (an approved plan).
        var sent = pre?.Item ?? new UserMessageItem { Text = displayText ?? text, Attachments = attachments };
        sent.SentAsPlan = planOnly;
        if (pre is null)
        {
            Add(sent);
            TrimTranscript();
        }

        if (_activeTurn is null) BeginTurn();
        if (!compact) MarkNewTopic(text, sent);
        _preparingTask = compact ? "context" : null;
        _activeTurn!.LiveStage = compact ? "Compacting" : "";
        if (compact && _compactItem is null)
        {
            _compactItem = new CompactItem { BeforeTokens = Status.ContextTokens };
            Items.Insert(Items.IndexOf(_activeTurn), _compactItem);
        }

        Reflow();

        if (!compact)
        {
            RecordUserTurn(displayText ?? text);
        }

        try
        {
            preparationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            if (!ReferenceEquals(session, _session)) return;
            // Stopped before anything went out: the message goes back to the composer.
            EndFeatureTurn("not sent");
            _preparingTask = null;
            var abandoned = _activeTurn;
            EndTurn(TurnOutcome.NotSent);
            if (abandoned is not null) Items.Remove(abandoned);
            if (compact) DropCompactItem();
            Items.Remove(sent);
            Reflow();
            IsBusy = false;
            RestoreAfterPlanTurn();
            Draft = text;
            foreach (var attachment in composerAttachments)
            {
                Attachments.Add(attachment);
            }

            return;
        }

        // "/compact" is housekeeping, not part of the conversation a resumed history replays.
        _preparingTask = null;
        if (_activeTurn is { } ready) ready.LiveStage = "";

        try
        {
            var context = !compact ? TakeHandoffContext() : null;
            IReadOnlyList<Codale.Workspace.MemoryNote> notes = [];
            string? specialists = null;
            if (!compact)
            {
                notes = RelevantMemory(text).Where(n => !_sentMemoryNotes.TryGetValue(n.Id, out var savedAt) || savedAt != n.SavedAt).ToArray();
                specialists = SpecialistContext();
                var children = specialists == _sentSpecialistContext ? "" : specialists;
                if (notes.Count > 0 || children.Length > 0)
                    context = SessionBriefing.ConversationBlock(SessionBriefing.StripContext(context ?? "") + "\n" + FormatMemory(notes) + "\n" + children);
            }

            Status.BeginCacheTurn();
            if (compact && await session.TryCompactAsync())
            {
                // Started as the provider's own request; its turn reports back like any other.
            }
            else if (compact && IsCodexSession)
            {
                // Sent as a prompt, codex would answer "/compact" as chat and grow the context instead.
                throw new InvalidOperationException("this Codex CLI cannot compact a conversation; update it to use /compact.");
            }
            else
            {
                await session.SendAsync(new UserTurn(text) { Attachments = attachments, PlanOnly = planOnly, AskOnly = askOnly, ContextPrefix = context });
                foreach (var note in notes) _sentMemoryNotes[note.Id] = note.SavedAt;
                _sentSpecialistContext = specialists;
            }
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(session, _session)) return;
            EndFeatureTurn("not sent");
            IsBusy = false;
            RestoreAfterPlanTurn();
            EndTurn(TurnOutcome.NotSent);
            if (compact) DropCompactItem();
            ShowCliNotice(new NoticeItem { Text = $"Send failed: {ex.Message}", Severity = NoticeSeverity.Error });
        }
    }

    /// <summary>
    /// Inserts a prompt into the turn in flight. The prompt joins the running timeline as
    /// a step, in order, and the agent's work carries on below it - nothing folds, the
    /// clock keeps running. Busy stays on: the CLI answers both in the one turn.
    /// </summary>
    private async Task SteerTurnAsync(IAgentSession session, string text, IReadOnlyList<TurnAttachment> attachments)
    {
        var turn = _activeTurn;
        if (turn is null)
        {
            await SendTurnAsync(text, attachments, planOnly: false, askOnly: IsAskMode);
            return;
        }

        Draft = "";
        NextPromptSuggestion = null;
        Attachments.Clear();
        ComposerNotice = null;
        var sent = new UserMessageItem { Text = text, Attachments = attachments, IsSteer = true };

        // Shown at once, inside the timeline. The narration in progress closes here so
        // the agent's next words open a fresh step below the steer, not above it.
        if (_streaming is { } open)
        {
            open.PublishPending();
            open.IsStreaming = false;
            _streaming = null;
        }

        turn.Steps.Add(sent);

        MarkNewTopic(text, sent);
        if (!ReferenceEquals(session, _session)) return;
        // A turn may finish while the lookup runs. Send as a fresh turn in that case,
        // preserving its mode and session rather than leaving a new prompt looking idle.
        if (!IsBusy || !ReferenceEquals(_activeTurn, turn))
        {
            turn.Steps.Remove(sent);
            await SendTurnAsync(text, attachments, planOnly: false, askOnly: IsAskMode);
            return;
        }
        LastUserPrompt = text;
        RecordUserTurn(text, steer: true);
        try
        {
            await session.SendAsync(new UserTurn(text)
            {
                Attachments = attachments,
            });
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(session, _session))
                ShowCliNotice(new NoticeItem { Text = $"Send failed: {ex.Message}", Severity = NoticeSeverity.Error });
        }
    }

    /// <summary>
    /// The CLI starts some turns by itself: a background agent's or command's
    /// task-notification is queued as a prompt and answered with no Send from here.
    /// The first main-session output while idle is the only sign of such a turn, so it
    /// reopens the busy state and a turn of its own - without one the stop button
    /// stays a send button and the closing result has no turn to settle (todos included).
    /// </summary>
    private void ResumeUnpromptedTurn(AgentEvent e)
    {
        if (IsBusy)
        {
            return;
        }

        var mainSessionOutput = e switch
        {
            AssistantTextDelta delta => delta.ParentToolUseId is null,
            AssistantThinkingDelta thought => thought.ParentToolUseId is null,
            ToolCallStarted started => started.ParentToolUseId is null,
            AssistantMessageCompleted done => done.ParentToolUseId is null,
            _ => false,
        };

        if (!mainSessionOutput)
        {
            return;
        }

        NextPromptSuggestion = null;
        IsBusy = true;
        BeginTurn();
    }

    /// <summary>
    /// Opens the turn's status line under the prompt just sent. The clock starts here
    /// and stays at the top of the turn's block - prompt, status line, tool calls,
    /// replies - until the turn lands, whatever happens in between.
    /// </summary>
    private void BeginTurn()
    {
        // A second prompt while a turn is still open: the CLI interleaves them, but
        // the older turn is over as a unit, so its timeline settles rather than
        // dangling. A stored transcript has no turn results at all - the next prompt
        // is the only sign a turn ended - so a replayed turn ends as completed.
        if (_activeTurn is not null)
        {
            EndTurn(TurnOutcome.Stopped);
        }

        _turnStarted = DateTimeOffset.Now;
        _turnTodo = null;
        _turnPlanFile = null;

        _activeTurn = new TurnActivityItem { HasClock = true };
        _activeTurn.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TurnActivityItem.LiveStage))
            {
                OnPropertyChanged(nameof(StatusDetail));
            }
        };

        // A revision request that has not met its plan yet rides on this new turn; an
        // older one not bound to a turn (its plan's turn ended long ago) does not.
        if (_pendingRevision is not null && _revisionTurn is null)
        {
            _revisionTurn = _activeTurn;
        }

        Add(_activeTurn);

        _workingTicks = 0;
        WorkingElapsed = "";
        WorkingMessage = WorkingPhrases.Next(WorkingMessage);
        _activeTurn.LiveMessage = WorkingMessage;
        _turnTimer.Start();
    }

    /// <summary>
    /// Applies a model/effort pick to the live session without a restart when the CLI
    /// can switch mid-session: Claude has set_model / apply_flag_settings control requests.
    /// Returns false when the live switch is unavailable or rejected - the caller
    /// then restarts - and never throws.
    /// </summary>
    public async Task<bool> TryApplyModelEffortLiveAsync(string? model, string? effort)
    {
        var session = _session;
        if (session is null || !IsConnected)
        {
            return false;
        }

        try
        {
            model = LaunchValue(model);
            if (Status.IsCustomProvider)
            {
                model = _smart.Settings.FindByok(EndpointName)?.ResolveEndpointModel(model);
                if (model is null)
                {
                    return false;
                }
            }
            effort = ClampEffort(effort);
            // Claude's effort control only accepts explicit levels. Spawn without the
            // override when resetting to the configured CLI default.
            if (!IsCodexSession && effort is null && _liveEffort is not null) return false;
            var applied = await session.TrySetModelEffortAsync(model, effort);

            if (applied && ReferenceEquals(session, _session))
            {
                _liveEffort = effort;
                _sessionModel = model ?? _sessionModel;
                OnPropertyChanged(nameof(ModelDisplay));
                if (_endpointSettings?.ContextWindowFor(EndpointName, model) is { } window && window > 0)
                {
                    Status.ContextWindow = window;
                }
            }

            return applied;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Restarts the CLI so spawn-time settings (model, effort) take effect, resuming
    /// onto the same conversation. The fallback for picks the live session cannot
    /// switch (e.g. Claude effort "max", or an older CLI without the control requests).
    /// </summary>
    public async Task RestartWithCurrentConfigAsync()
    {
        Status.ResetCacheObservation();
        var resumeId = Items.Any(i => i is UserMessageItem or TurnActivityItem) ? SessionId : null;

        // The session only: a dev server Codale runs for the agent outlives a model switch.
        await DisposeSessionAsync();
        IsConnected = false;
        // The transcript stays: the CLI resumes the same conversation, so the view must too.
        EndTurn(TurnOutcome.Stopped);
        _streaming = null;
        ResumeSessionId = resumeId;

        await ConnectAsync();
    }

    /// <summary>
    /// Moves this chat onto the named provider ("" for Default). The provider is part of the
    /// CLI's spawn environment, so a connected CLI restarts and resumes the same conversation.
    /// The picker is disabled while a turn runs, so a turn is never cut off here.
    /// Nothing connected: the next connect reads the choice anyway.
    /// </summary>
    public async Task SetProfileAsync(string cli, string name)
    {
        name = name.Trim();
        if (IsSwitchingProfile || (cli == CliId && string.Equals(EndpointName, name, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        IsSwitchingProfile = true;
        try
        {
            // Let the picker close and publish its loading state before preparing the handoff.
            await Task.Yield();
            await WaitForSessionConfigurationAsync();
            if (!CanChangeMode) return;
            if (cli == CliId) await SetEndpointCoreAsync(name);
            else await SwitchCliAsync(cli, name);
        }
        finally
        {
            IsSwitchingProfile = false;
        }
    }

    private async Task SwitchCliAsync(string cli, string name)
    {
        var continuation = CacheContinuationPlan.Create(CliId, EndpointName, "", cli, name, "");
        Status.PrepareCache(continuation.Explanation);
        CaptureHandoff();
        await DisposeSessionAsync();
        Status.ResetCliReadings();
        IsConnected = false;
        EndTurn(TurnOutcome.Stopped);
        _streaming = null;
        ResumeSessionId = continuation.ResumeNative ? SessionId : null;
        CliId = cli;
        EndpointName = name;
        OnPropertyChanged(nameof(EndpointName));
        // CliId loaded this CLI's last model pick; ConnectAsync resolves it against the new profile.
        var accountId = _smart.Settings.FindByok(name)?.AccountId;
        AvailableModels = KnownCatalogue(cli, accountId)
            ?? await FetchCatalogueAsync(_agentSessions, cli, accountId);
        HasModelCatalog = AvailableModels.Count > 0;
        OnPropertyChanged(nameof(AvailableModels));
        OnPropertyChanged(nameof(HasModelCatalog));
        OnPropertyChanged(nameof(CanPickModel));
        NotifyModelDisplays();
        await ConnectAsync();
    }

    public Task SetEndpointAsync(string name) => SetProfileAsync(CliId, name);

    private async Task SetEndpointCoreAsync(string name)
    {
        var continuation = CacheContinuationPlan.Create(CliId, EndpointName,
            _smart.Settings.FindByok(EndpointName)?.AccountId ?? "", CliId, name,
            _smart.Settings.FindByok(name)?.AccountId ?? "");
        Status.PrepareCache(continuation.Explanation);
        EndpointName = name;
        OnPropertyChanged(nameof(EndpointName));

        if (!continuation.ResumeNative)
        {
            CaptureHandoff();
            await DisposeSessionAsync();
            // The previous account's subscription windows are not this one's.
            Status.ResetCliReadings();
            IsConnected = false;
            EndTurn(TurnOutcome.Stopped);
            _streaming = null;
            ResumeSessionId = null;
        }

        if (!IsConnected || _session is null || IsConnecting)
        {
            if (!IsConnected && !IsConnecting)
            {
                AvailableModels = [];
                HasModelCatalog = false;
                OnPropertyChanged(nameof(AvailableModels));
                OnPropertyChanged(nameof(HasModelCatalog));
                OnPropertyChanged(nameof(CanPickModel));
                await ConnectAsync();
            }
            return;
        }

        if (_connectedProvider == SelectedProviderName())
        {
            return;
        }

        // Refresh availability while retaining the preferred model for a later return.
        AvailableModels = [];
        HasModelCatalog = false;
        OnPropertyChanged(nameof(AvailableModels));
        OnPropertyChanged(nameof(HasModelCatalog));
        OnPropertyChanged(nameof(CanPickModel));

        await RestartWithCurrentConfigAsync();

        if (IsConnected)
        {
            var defaultLogin = $"the {ProviderName} login";
            var targetName = _smart.Settings.FindByok(EndpointName) is { } profile ? profile.Email ?? profile.Name : defaultLogin;
            var text = Items.Any(i => i is UserMessageItem or TurnActivityItem)
                ? $"Switched to {targetName}. The conversation continues."
                : $"Switched to {targetName}.";
            Add(new NoticeItem
            {
                Text = text,
                Severity = NoticeSeverity.Info,
            });
        }
    }

    /// <summary>Stages a picked file for the next turn. Returns false (with a notice) when it cannot be used.</summary>
    public bool TryAddAttachment(string path)
    {
        if (Attachments.Count >= MaxAttachments)
        {
            ComposerNotice = new NoticeItem { Text = $"Up to {MaxAttachments} attachments per message.", Severity = NoticeSeverity.Warning };
            return false;
        }

        var kind = TurnAttachment.KindOf(path);
        if (kind is null)
        {
            ComposerNotice = new NoticeItem { Text = "Only images (png, jpg, gif, webp), PDFs, and text or code files can be attached.", Severity = NoticeSeverity.Warning };
            return false;
        }

        var info = new FileInfo(path);
        if (!info.Exists)
        {
            ComposerNotice = new NoticeItem { Text = $"{Path.GetFileName(path)} no longer exists.", Severity = NoticeSeverity.Warning };
            return false;
        }

        if (info.Length > MaxAttachmentBytes)
        {
            ComposerNotice = new NoticeItem { Text = $"{Path.GetFileName(path)} is larger than 20 MB.", Severity = NoticeSeverity.Warning };
            return false;
        }

        if (Attachments.Any(a => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        Attachments.Add(new ComposerAttachment { Kind = kind.Value, Name = Path.GetFileName(path), Path = path });
        _attachedPaths.Add(Path.GetFullPath(path));
        return true;
    }

    /// <summary>At most six files per turn keeps the base64 payload inside a sane request size.</summary>
    public const int MaxAttachments = 6;

    private const long MaxAttachmentBytes = 20 * 1024 * 1024;

    public void RemoveAttachment(ComposerAttachment attachment) => Attachments.Remove(attachment);

    private int _suggestionCaret = int.MaxValue;

    /// <summary>
    /// Recomputes autocomplete rows from the token at the caret: "/token" matches the
    /// CLI's slash commands, an "@token" matches workspace files. The view owns the
    /// popup itself - open while rows exist.
    /// </summary>
    public void UpdateSuggestions(int? caret = null)
    {
        var draft = Draft ?? "";
        if (caret.HasValue) _suggestionCaret = caret.Value;
        var token = ComposerCompletion.FindToken(draft, Math.Min(_suggestionCaret, draft.Length));
        var key = token is { } active ? $"{active.Trigger}:{active.Query}" : "";
        if (key == _lastSuggestionKey && (Suggestions.Count > 0 || key.Length == 0))
        {
            return;
        }
        _lastSuggestionKey = key;

        // Clear raises a Reset even on an empty list, and the list control rebuilds on each one.
        if (Suggestions.Count > 0)
        {
            Suggestions.Clear();
        }

        if (token is { Trigger: '/' } command)
        {
            // "/" alone lists everything; from the second character on it filters.
            var typed = command.Query;

            foreach (var (name, description) in SlashCommands.Where(c => c.Name.StartsWith(typed, StringComparison.OrdinalIgnoreCase)))
            {
                Suggestions.Add(new SuggestionItem
                {
                    Title = "/" + name,
                    Detail = description,
                    Insert = "/" + name,
                    IsCommand = true,
                });
            }

            return;
        }

        if (token is not { Trigger: '@' } reference || reference.Query.Length > 260)
        {
            return;
        }

        var query = reference.Query;

        // The index is built in the background on first use; rows appear once it lands.
        _ = EnsureWorkspaceFilesAsync();

        foreach (var file in MatchWorkspaceFiles(query).Take(12))
        {
            Suggestions.Add(new SuggestionItem
            {
                Title = file,
                Detail = Path.GetDirectoryName(file)?.Replace('\\', '/') ?? "",
                Insert = file,
            });
        }
    }

    private IEnumerable<string> MatchWorkspaceFiles(string query)
    {
        if (_workspaceFiles is not { Count: > 0 } files)
        {
            yield break;
        }

        // One pass instead of three: each path's file name is taken once, each candidate
        // is bucketed into the strongest tier, and the first 12 wins short-circuit the
        // rest of the index.
        var prefix = new List<string>();
        var nameContains = new List<string>();
        var pathContains = new List<string>();

        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            {
                // Twelve rows are all the popup shows; a full prefix tier makes the
                // rest of the index irrelevant.
                if (prefix.Count < 12)
                {
                    prefix.Add(file);
                }

                continue;
            }

            if (name.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                nameContains.Add(file);
            }
            else if (file.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                pathContains.Add(file);
            }
        }

        foreach (var file in prefix)
        {
            yield return file;
        }

        foreach (var file in nameContains.Take(12 - Math.Min(prefix.Count, 12)))
        {
            yield return file;
        }

        var shown = prefix.Count + Math.Min(nameContains.Count, Math.Max(0, 12 - prefix.Count));
        if (shown < 12)
        {
            foreach (var file in pathContains.Take(12 - shown))
            {
                yield return file;
            }
        }
    }

    private async Task EnsureWorkspaceFilesAsync()
    {
        if (_workspaceFiles is not null || _loadingWorkspaceFiles)
        {
            return;
        }

        _loadingWorkspaceFiles = true;
        try
        {
            var root = ProjectPath;
            var files = await Task.Run(() => WorkspaceFileIndex.Enumerate(root));

            _workspaceFiles ??= files;
        }
        catch (Exception)
        {
        }
        finally
        {
            _loadingWorkspaceFiles = false;
        }

        if (_workspaceFiles is { Count: > 0 })
        {
            UpdateSuggestions();
        }
    }

    [RelayCommand]
    private async Task InterruptAsync()
    {
        if (HasRunningSpecialist) { await StopSpecialistsAsync(); return; }
        if (_session is null || !ShowStop)
        {
            return;
        }

        // The background model is still writing the feature's brief: nothing reached the CLI yet.
        if (_briefing is { } briefing)
        {
            await briefing.CancelAsync();
            return;
        }

        // Stopping the main agent cascades: every subagent still running goes with it.
        var running = RunningTasks
            .Where(t => t.Kind == RunningTaskKind.Subagent && t.IsRunning)
            .ToList();

        if (!IsBusy)
        {
            // Only subagents left (the turn is parked waiting on them): stop those.
            foreach (var task in running)
            {
                await StopTaskAsync(task);
            }

            return;
        }

        // Verified against the CLI (tests/fixtures/claude/interrupt.jsonl): the CLI acks
        // the interrupt and closes the turn with subtype error_during_execution - which
        // the handler below shows as an interruption, not a failure.
        _interruptPending = true;

        try
        {
            await _session.InterruptAsync();
            foreach (var task in running.Where(t => t.IsRunning && t.RuntimeId is not null))
            {
                await StopTaskAsync(task);
            }
        }
        catch (Exception ex)
        {
            _interruptPending = false;
            ComposerNotice = new NoticeItem { Text = $"Interrupt failed: {ex.Message}", Severity = NoticeSeverity.Warning };
        }
    }

    private void ApplyTodos(JsonElement input)
    {
        // A malformed call keeps the last good list rather than blanking the panel.
        if (TodoParser.FromToolInput(input) is { Count: > 0 } todos)
        {
            ShowTodos(todos);
            UpdateTodoStep();
        }
    }

    private void ShowTodos(IReadOnlyList<TodoItem> todos)
    {
        Todos.ReplaceAll(todos);
        OpenTodos.ReplaceAll([.. todos.Where(t => !t.IsDone)]);

        TasksDone = todos.Count(t => t.IsDone);
        TasksTotal = todos.Count;
        OnPropertyChanged(nameof(HasOpenTodos));
        OnPropertyChanged(nameof(HasComposerTray));
        OnPropertyChanged(nameof(ActiveTask));
        OnPropertyChanged(nameof(StatusDetail));

        TrySessionStorage(() => TodosChanged?.Invoke(this, todos), "Could not save the session's task list.");
    }

    /// <summary>Raised so the workspace can persist the list.</summary>
    public event EventHandler<IReadOnlyList<TodoItem>>? TodosChanged;

    /// <summary>
    /// Drops the conversation entirely: transcript, tool state, todos and any resume
    /// id. The next <see cref="ConnectAsync"/> spawns a brand-new session; the old
    /// one stays reachable through the session list.
    /// </summary>
    public void ResetForNewSession()
    {
        Status.PrepareCache("New conversation. Awaiting provider cache usage; no previous session cache is assumed.");
        EndTurn(TurnOutcome.Stopped);
        Items.Clear();
        _toolCalls.Clear();
        _hiddenCalls.Clear();
        StopTaskHost();
        ClearTasks();
        AbandonPendingApprovals();
        _streaming = null;
        Title = null;
        ShowTodos([]);
        Artifacts.Clear();
        Status.ClearSessionChanges();
        _messageTokens.Clear();
        Status.SessionTokens = 0;
        Status.SessionCostUsd = 0;
        Status.EstimatedCostUsd = 0;
        Status.ResetFallbackUsage();
        ResumeSessionId = null;
        ClearFeature();
    }

    /// <summary>The prose being streamed: a narration step in the running turn, or a bare message outside one.</summary>
    private AssistantMessageItem Streaming()
    {
        if (_streaming is null)
        {
            _streaming = new AssistantMessageItem();

            if (_activeTurn is { } turn)
            {
                turn.Steps.Add(_streaming);
            }
            else
            {
                Add(_streaming);
            }
        }

        return _streaming;
    }

    /// <summary>Takes an item out of wherever it sits: the running turn's timeline or the transcript.</summary>
    private void RemoveItem(ChatItem item)
    {
        if (_activeTurn?.Steps.Remove(item) != true)
        {
            Items.Remove(item);
            Reflow();
        }
    }

    /// <summary>
    /// Adds a Claude request's tokens to the override's session total, once per message:
    /// the CLI repeats a message, and its stream's message_delta reports it again. The
    /// larger reading wins, so a later partial one never takes tokens back.
    /// Codex reports its own session total (SessionTokensUpdated).
    /// </summary>
    private void CountMessageTokens(string messageId, UsageSnapshot usage)
    {
        if (!Status.IsOverrideCli || IsCodexSession)
        {
            return;
        }

        _messageTokens.TryGetValue(messageId, out var counted);
        if (usage.TotalTokens > counted)
        {
            _messageTokens[messageId] = usage.TotalTokens;
            Status.SessionTokens += usage.TotalTokens - counted;
        }
    }

    private void CompleteStreaming(AssistantMessageCompleted done)
    {
        // Every assistant message carries the usage of its own API request: fresh input
        // plus cache reads/creation is exactly what the context window holds at that
        // moment. Recorded for the end of the turn, because the result event's usage is
        // the turn's CUMULATIVE total - every request's tokens summed, the number the
        // CLI builds total_cost_usd from - which is not what the window holds now.
        // Subagent messages (they carry a parent tool use) read a different context.
        if (done.ParentToolUseId is null && done.Usage is { } usage)
        {
            _lastMessageUsage = usage;
            Status.Apply(usage);
            Status.ObserveCache(usage);
        }

        // A message that was only a tool call has no text worth a bubble.
        if (_streaming is null && string.IsNullOrWhiteSpace(done.Text))
        {
            return;
        }

        var item = _streaming ?? Streaming();
        item.Model = done.Model;
        item.Effort = done.Effort;
        item.Complete(done.Text);
        item.HasThinking = done.HasThinking;
        _streaming = null;

        if (string.IsNullOrWhiteSpace(item.Text) && !item.HasThinking)
        {
            RemoveItem(item);
        }
    }

    private void MarkDenied(string? toolUseId)
    {
        if (toolUseId is not null && _toolCalls.TryGetValue(toolUseId, out var call))
        {
            call.Status = ToolCallStatus.Denied;
            call.Duration ??= DateTimeOffset.Now - call.Timestamp;
            call.AutoCollapse();

            if (call.IsPlan)
            {
                SetPlanStatus(call.ToolUseId, SessionArtifactStatus.Revised);
            }
        }
    }

    private void Add(ChatItem item)
    {
        Items.Add(item);
        Reflow();
    }

    /// <summary>
    /// Finishes a preparation row without changing its position or original time. The row is
    /// removed and reinserted rather than replaced in place: the transcript keeps drawing the
    /// old row for a replaced item, which left "Routing…" on screen after the routing ended.
    /// </summary>
    private NoticeItem CompletePreparationNotice(NoticeItem pending, string text)
    {
        var index = Items.IndexOf(pending);
        if (index < 0) return pending;

        var completed = new NoticeItem { Text = text, Timestamp = pending.Timestamp };
        Items.RemoveAt(index);
        Items.Insert(index, completed);
        Reflow();
        return completed;
    }

    /// <summary>Takes a preparation row out of the transcript, wherever it has moved to.</summary>
    private void RemovePreparationNotice(NoticeItem pending)
    {
        if (!Items.Remove(pending)) return;
        Reflow();
    }

    /// <summary>
    /// Prompts whose tool activity the transcript keeps in full. Every turn stays in the history,
    /// but older turns have long scrolled out of view: their tool calls and activity timelines are
    /// dropped so a long session does not grow without bound. Prompts and answers remain.
    /// </summary>
    private const int KeptPrompts = 2;

    /// <summary>
    /// Drops the tool calls and activity timelines of every turn before the
    /// <see cref="KeptPrompts"/>th-latest prompt (steers join their turn and do not count).
    /// Anything still waiting on the user - a running call, an approval or plan not yet
    /// decided - stays, with everything after it.
    /// </summary>
    private void TrimTranscript()
    {
        var cut = -1;
        var prompts = 0;
        for (var i = Items.Count - 1; i >= 0; i--)
        {
            if (Items[i] is UserMessageItem { IsSteer: false } && ++prompts == KeptPrompts)
            {
                cut = i;
                break;
            }
        }

        for (var i = 0; i < cut; i++)
        {
            if (ToolsOf(Items[i]).Any(IsStillLive))
            {
                cut = i;
                break;
            }
        }

        if (cut <= 0)
        {
            return;
        }

        var cutoff = Items[cut].Timestamp;
        var removed = false;
        for (var i = cut - 1; i >= 0; i--)
        {
            // A block the reader loaded back stays; the rest is replaced by a collapsed summary that holds no tool state.
            if (Items[i] is TurnActivityItem { Loaded: false } or ToolCallItem)
            {
                var calls = ToolsOf(Items[i]).ToList();
                var activity = Items[i] as TurnActivityItem;
                var summary = activity?.HeaderText
                    ?? (calls.FirstOrDefault()?.Duration is { } duration
                        ? $"Worked for {ToolKinds.FormatElapsed(duration)}" : "Worked");
                Items.RemoveAt(i);
                removed = true;
                if (calls.Count > 0)
                {
                    Items.Insert(i, new HiddenActivityItem
                    {
                        FirstToolUseId = calls[0].ToolUseId,
                        Calls = calls.Count,
                        Summary = summary,
                        Outcome = activity?.Outcome ?? TurnOutcome.Completed,
                        Timestamp = calls[0].Timestamp,
                    });
                }
            }
        }

        if (!removed)
        {
            return;
        }

        // The dropped turns' calls, subagent children included: the lookup is all that still holds them.
        foreach (var (id, call) in _toolCalls.ToList())
        {
            if (call.Timestamp < cutoff && !IsStillLive(call))
            {
                _toolCalls.Remove(id);
                _hiddenCalls.Remove(id);
            }
        }

        Reflow();

        static IEnumerable<ToolCallItem> ToolsOf(ChatItem item) => item switch
        {
            ToolCallItem tool => [tool],
            TurnActivityItem turn => turn.AllTools,
            _ => [],
        };
    }

    private bool IsStillLive(ToolCallItem call) =>
        call.Status is ToolCallStatus.Running or ToolCallStatus.AwaitingApproval ||
        (call.Approval is { } approval && _approvals.ContainsKey(approval.RequestId));

    /// <summary>
    /// Neighbor-aware transcript spacing: rows of one block - the tool run, the prose
    /// answer - sit close together, and a boundary between blocks gets room to breathe.
    /// Recomputed over the whole list after every transcript mutation; the list is short,
    /// and a margin set is a no-op when the neighborhood did not change.
    /// </summary>
    private void Reflow()
    {
        for (var i = 0; i < Items.Count; i++)
        {
            Items[i].SetRowMargin(RowMargin(i > 0 ? Items[i - 1] : null, Items[i]));
        }
    }

    /// <summary>The gap table: everything answers to the user's prompt, otherwise block against block.</summary>
    private static Thickness RowMargin(ChatItem? above, ChatItem item)
    {
        var top = above is null ? 0 : (above.Block, item.Block) switch
        {
            (_, TranscriptBlock.User) => 16,                       // room before the next prompt
            (TranscriptBlock.Notice, TranscriptBlock.Notice) => 4,
            (_, TranscriptBlock.Notice) => 6,                      // notices hug what they annotate
            (TranscriptBlock.User, _) => 10,
            (TranscriptBlock.Notice, _) => 6,
            (TranscriptBlock.Tool, TranscriptBlock.Tool) => 4,     // the tool run reads as one block
            (TranscriptBlock.Tool, TranscriptBlock.Prose) => 16,   // the tool run, then the answer
            (TranscriptBlock.Prose, TranscriptBlock.Tool) => 12,
            (TranscriptBlock.Prose, TranscriptBlock.Prose) => 8,
            _ => 8,
        };

        return new Thickness(item.RowInset.Left, top, item.RowInset.Right, 0);
    }

    [GeneratedRegex("\u001B\\[[0-9;]*[A-Za-z]")]
    private static partial Regex AnsiCodes();

    private const int MaxOutputLines = 80;

    /// <summary>
    /// Tool output keeps the shape it arrived in: newlines and the column runs of a
    /// table stay put, tabs widen to spaces (a terminal convention the mono block
    /// cannot reproduce otherwise), ANSI colouring is stripped, and only sheer size
    /// is capped - a tail note says how much was dropped.
    /// </summary>
    private static string? CapOutput(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        // Trailing blank lines are dropped; the cap then scans for the 80th line break
        // instead of splitting the whole output into lines first.
        var clean = AnsiCodes().Replace(text, "").ReplaceLineEndings("\n").TrimEnd('\n');
        var totalLines = clean.AsSpan().Count('\n') + 1;

        string body;
        if (totalLines <= MaxOutputLines)
        {
            body = clean.Replace("\t", "    ");
        }
        else
        {
            var cut = -1;
            for (var i = 0; i < MaxOutputLines; i++)
            {
                cut = clean.IndexOf('\n', cut + 1);
            }

            body = clean[..cut].Replace("\t", "    ") + $"\n… {totalLines - MaxOutputLines} more lines";
        }

        return body.Length > 12000 ? TextClip.Truncate(body, 12000) + "\n…" : body;
    }

    /// <summary>
    /// Ends the chat: the session, and the tasks Codale runs for it. Used when the tab
    /// closes; <see cref="DisposeSessionAsync"/> is the part a restart wants.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        foreach (var task in RunningTasks.Where(t => t.IsWorkspaceTerminal && t.IsRunning).ToList())
            task.Cancel?.Invoke();
        _taskCaptureTimer?.Stop();
        StopTaskHost();

        // The session goes first, so a turn cut off by the close is marked as ended before the summary reads the log.
        _smart.Settings.Changed -= OnSettingsModelChanged;
        await DisposeSessionAsync();
        if (_watchingFeatures && Features is not null)
        {
            Features.Changed -= OnFeaturesChanged;
            _watchingFeatures = false;
        }

        HoldIndexForTurn(false);
        Features?.ClearChatActivity(_chatId);
    }

    /// <summary>
    /// Stops the CLI session only, leaving the task host (and its dev servers) running:
    /// a model switch restarts the session and resumes the same conversation.
    /// </summary>
    public async ValueTask DisposeSessionAsync()
    {
        await StopSpecialistsAsync();
        _briefing?.Cancel();
        _smart.Instance.CancelOwner(ProjectPath, _chatId);
        // A tab closed mid-turn would otherwise leave the 500ms timer ticking forever,
        // keeping this view model and its whole transcript rooted.
        _turnTimer.Stop();

        // Nobody is left to answer an open question once the session goes.
        AbandonPendingApprovals();

        // The pump drops the dying session's SessionEnded, so a turn in flight has to be
        // closed here, or the busy pulses and the stop button animate forever.
        if (IsBusy)
        {
            AbandonFeatureTurn();
            IsBusy = false;
            EndTurn(TurnOutcome.Stopped);
        }

        if (_session is { } session)
        {
            RestoreBrowserViewport();
            await _browserViewportRestore;

            // Detach first: the dying process's SessionEnded (and its stderr, e.g. a failed
            // default-login connect) then reaches a pump that no longer owns it and is dropped.
            _session = null;
            IsLoadingSubscriptionUsage = false;
            OnPropertyChanged(nameof(ModelDisplay));
            await session.DisposeAsync();
        }
    }
}
