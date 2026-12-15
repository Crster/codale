using Codale.Core.Agents;

namespace Codale.Agents.Workforce;

public enum WorkforceAgentState
{
    Idle,
    Working,
    Done,
    Failed,
}

/// <summary>Something the team did, for the tab to show. Raised on background threads.</summary>
public abstract record WorkforceEvent;

/// <summary>An agent started, changed what it is doing, or stopped.</summary>
public sealed record WorkforceAgentChanged(string AgentId, WorkforceAgentState State, string Detail, string? Task = null) : WorkforceEvent;

/// <summary>The manager wrote to the human.</summary>
public sealed record WorkforceManagerSaid(string Text) : WorkforceEvent;
public sealed record WorkforcePromptSuggestionChanged(long MessageId, string? Text) : WorkforceEvent;

/// <summary>A specialist started a task the manager (or the schedule) handed it.</summary>
public sealed record WorkforceDelegated(string AgentId, string Task, int TaskId = 0) : WorkforceEvent;

/// <summary>
/// The manager took the human's waiting messages (by the ids they were sent with) into its turn, in the order sent.
/// </summary>
public sealed record WorkforceMessagesTaken(IReadOnlyList<long> Ids) : WorkforceEvent;

/// <summary>A task waits for its agent to finish its work first.</summary>
public sealed record WorkforceQueued(string AgentId, int TaskId, string Task) : WorkforceEvent;

/// <summary>A specialist reported back to the manager.</summary>
public sealed record WorkforceReported(string AgentId, string Report, bool Failed) : WorkforceEvent;

public sealed record WorkforceMemorySaved(string AgentId, string Title, WorkforceMemoryScope Scope = WorkforceMemoryScope.Global) : WorkforceEvent;

/// <summary>An agent finished a turn: the tokens it used.</summary>
public sealed record WorkforceUsed(string AgentId, Codale.Core.Agents.UsageSnapshot Tokens) : WorkforceEvent;

/// <summary>The CLI reported how much of the agent's account quota is used.</summary>
public sealed record WorkforceQuotaChanged(string AgentId, Codale.Core.Agents.RateLimitSnapshot Limits) : WorkforceEvent;

/// <summary>Something went wrong outside any agent's own report. With a manager block, it is the block's reason, shown at once.</summary>
public sealed record WorkforceNotice(string Text) : WorkforceEvent;

/// <summary>The team started working (something is running or waiting for the manager), or has nothing left to do.</summary>
public sealed record WorkforceBusyChanged(bool Busy) : WorkforceEvent;

/// <summary>The checklist changed, or who is working on one of its items did: every todo, in the order they were added.</summary>
public sealed record WorkforceTodosChanged(IReadOnlyList<WorkforceTodo> Todos) : WorkforceEvent;

/// <summary>Scheduled tasks were added, cancelled, or ran: every task still scheduled.</summary>
public sealed record WorkforceScheduleChanged(IReadOnlyList<WorkforceScheduledTask> Tasks) : WorkforceEvent;

/// <summary>A scheduled task came due and was started.</summary>
public sealed record WorkforceScheduleFired(WorkforceScheduledTask Task) : WorkforceEvent;

/// <summary>
/// A task stopped because it cannot go on: access or a permission is missing, the human must answer, or the project's knowledge is
/// needed. Shown to the human at once; its todo is blocked and nothing retries it.
/// </summary>
public sealed record WorkforceBlockedTask(string AgentId, int TaskId, string Kind, string Reason) : WorkforceEvent
{
    /// <summary>The MCP server whose sign-in expired, when that is why the task stopped (Kind is then "auth"); the human can sign in again.</summary>
    public string? McpServer { get; init; }
}

/// <summary>A specialist asks to change something. Its task waits for the manager's clearance, keeping its conversation.</summary>
public sealed record WorkforceClearanceRequested(string AgentId, int TaskId, string Action, IReadOnlyList<string> Files, string Risk, bool NeedsHuman) : WorkforceEvent;

/// <summary>A specialist asks the manager for something its brief does not say. Its task waits for the answer, keeping its conversation.</summary>
public sealed record WorkforceQuestionAsked(string AgentId, int TaskId, string Question) : WorkforceEvent;

/// <summary>
/// The manager wrote to the human and nothing can move until they answer: every task out is waiting on a clearance or a
/// question that is still open. Raised once per such manager turn.
/// </summary>
public sealed record WorkforceWaitingForHuman(string Text) : WorkforceEvent;

/// <summary>
/// Runs the team. The human may write at any time: messages wait in the manager's inbox with the team's
/// reports, blockers, clearance requests and due reminders, and the manager takes everything waiting in one turn. Tasks it
/// delegates run in the background, so the manager is free for the next message while they work. Each agent takes its own
/// tasks one after another, in the order given; agents otherwise run side by side. A specialist is cleared for the change
/// its brief describes; when its work grows beyond that, or needs the human's authority, it asks the manager for clearance,
/// and its task waits (keeping its conversation) until the answer; a clearance whose files
/// overlap work in progress is queued until they are free. A blocked task stops at once, and the human hears of it at once.
/// A task may wait for other tasks (after): it starts when they have reported, with their reports in its brief. A specialist that
/// lacks something asks the manager, and its task waits for the answer the same way it waits for a clearance.
/// Work set for later is kept in the schedule and started when it comes due. Each agent recalls its own memory before a task
/// and may add to it after.
/// </summary>
public sealed class WorkforceOrchestrator : IAsyncDisposable
{
    /// <summary>
    /// The manager may hand out work this many times in a row on the team's reports alone; then it is going in circles: the team
    /// is paused and the human is asked, once. Turns that only clear, answer or read do not count. A message from the human (or a
    /// reminder) starts the count again and lifts the pause.
    /// </summary>
    public const int MaxRounds = 30;

    /// <summary>How often the schedule is checked for due tasks.</summary>
    private static readonly TimeSpan ClockTick = TimeSpan.FromSeconds(15);

    /// <summary>A specialist with nothing to do for this long has its CLI process ended, to give its memory and CPU back.</summary>
    public static readonly TimeSpan IdleClose = TimeSpan.FromMinutes(3);

    /// <summary>Closed todos kept on the list, newest; older ones drop off.</summary>
    private const int ClosedTodosKept = 20;

    private readonly IWorkforceMemory _memory;
    private readonly IWorkforceSchedule _schedule;
    private readonly IWorkforceTodos? _todoStore;
    private readonly TimeProvider _time;
    private readonly string _project;
    private readonly string _projectPath;
    private readonly Dictionary<string, WorkforceAgent> _agents = [with(StringComparer.Ordinal)];
    private readonly ITimer _clock;
    private int _checking;

    private readonly Lock _gate = new();

    // Everything below is guarded by _gate.
    private readonly List<InboxItem> _inbox = [];
    private readonly List<string> _notes = [];

    /// <summary>The files the human attached during the current job: specialists see them with their briefs. Cleared when the team is idle.</summary>
    private readonly List<TurnAttachment> _jobFiles = [];
    private readonly SortedDictionary<int, WorkforceTaskStatus> _tasks = [];

    // The scheduler's state (see ScheduleLocked): jobs by task number, those waiting to start in the order given, the roles that
    // hold their agent (a running task, or its reset after the team went idle).
    private readonly Dictionary<int, Job> _jobs = [];
    private readonly List<Job> _queue = [];
    private readonly HashSet<string> _busyRoles = [with(StringComparer.Ordinal)];
    private readonly HashSet<string> _resetAgain = [with(StringComparer.Ordinal)];
    private readonly List<Task> _workers = [];
    private readonly List<Task> _resets = [];
    private readonly HashSet<string> _resetting = [with(StringComparer.Ordinal)];

    // The checklist, in the order added; the todos each specialist's conversation has worked on (it is kept while one is open);
    // and since when each specialist has had nothing to do.
    private readonly List<WorkforceTodo> _todos = [];
    private readonly Dictionary<string, HashSet<string>> _holding = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, DateTimeOffset> _idleSince = [with(StringComparer.Ordinal)];
    private int _nextTodo;

    /// <summary>The manager was already asked about todos nobody is working on; a message from the human lets it be asked again.</summary>
    private bool _nudged;
    private readonly Lock _todoGate = new();
    private WorkforceTodo[] _shownTodos = [];

    /// <summary>A block the provider reported for the manager's current turn, announced at once; the turn's failure does not repeat it.</summary>
    private string? _managerBlock;
    private readonly Dictionary<string, WorkforceScheduledTask> _scheduled = [with(StringComparer.OrdinalIgnoreCase)];
    private CancellationTokenSource _cts = new();
    private Task _pump = Task.CompletedTask;
    private bool _pumping;
    private bool _busy;
    private TaskCompletionSource? _idle;
    private int _nextTask;
    private int _nextSchedule;
    private int _roundsOnReports;

    /// <summary>The round limit was reached and the human was told: until they write, new tasks are not started and the notice is not repeated.</summary>
    private bool _loopPaused;
    private bool _disposed;

    private abstract record InboxItem;

    /// <summary>A message from the human. <paramref name="Id"/> is the sender's own, so it can follow or take back the message; 0 when untracked.</summary>
    private sealed record HumanItem(string Text, IReadOnlyList<TurnAttachment> Attachments, long Id = 0) : InboxItem;

    private sealed record ReportsItem(IReadOnlyList<WorkforceTaskReport> Reports) : InboxItem;

    private sealed record ReminderItem(WorkforceScheduledTask Task) : InboxItem;

    /// <summary>Something Codale must tell the manager that cannot wait for its next turn (a schedule it got wrong).</summary>
    private sealed record NoteItem(string Text) : InboxItem;

    /// <summary>A task was blocked: the manager hears of it at once, whatever its batch.</summary>
    private sealed record BlockerItem(WorkforceBlocker Blocker) : InboxItem;

    /// <summary>A task waits for the manager's clearance of a change.</summary>
    private sealed record ClearanceItem(WorkforceClearanceRequest Request) : InboxItem;

    /// <summary>A task waits for the manager's answer to a question.</summary>
    private sealed record QuestionItem(WorkforceQuestion Question) : InboxItem;

    /// <summary>The tasks of one manager reply: their reports go back together (those marked early, or stopped, come back alone).</summary>
    private sealed class Batch(int count, CancellationToken token)
    {
        /// <summary>Tasks of the batch whose outcome has not been counted yet.</summary>
        public int Remaining = count;
        public readonly List<WorkforceTaskReport> Reports = [];
        public CancellationToken Token { get; } = token;
    }

    private enum JobState
    {
        Queued,
        Running,

        /// <summary>Removed before it started (stopped by the manager or by Stop).</summary>
        Cancelled,
    }

    /// <summary>The manager's verdict on a clearance request: approved (with the manager's note) or refused (with its reason).</summary>
    private sealed record ClearanceDecision(bool Approved, string Text);

    /// <summary>
    /// One task handed to an agent. It starts when its agent is free (<see cref="ScheduleLocked"/>), and may pause for a clearance
    /// request, then resume on the same conversation, or end blocked. <paramref name="early"/>: its report comes back alone.
    /// </summary>
    private sealed class Job(int id, WorkforceRole role, string brief, Batch batch, string? scheduleId, string? effort, bool early, string? todo)
    {
        public int Id { get; } = id;
        public WorkforceRole Role { get; } = role;
        public string Brief { get; } = brief;
        public Batch Batch { get; } = batch;
        public string? ScheduleId { get; } = scheduleId;
        public string? Todo { get; } = todo;
        public string? Effort { get; } = effort;
        public bool Early { get; } = early;
        public bool Consult { get; init; }
        public JobState State;

        /// <summary>
        /// A junior's exploration added before the senior's or the designer's task: its report goes only into that task's brief, never to the
        /// manager, and when it fails the task it explored for starts without it.
        /// </summary>
        public bool Exploration;

        /// <summary>The manager asked to stop it: its outcome is reported on its own and says so.</summary>
        public bool Stopping;

        /// <summary>Stops this task alone: linked to the reply's token, so a global Stop reaches it too.</summary>
        public CancellationTokenSource Cts { get; } = CancellationTokenSource.CreateLinkedTokenSource(batch.Token);

        /// <summary>Completed when the scheduler lets it run, or when it is removed from the queue.</summary>
        public TaskCompletionSource Start { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The agent's turn in progress. Cut short (not stopped) to pause the task for a blocker or a clearance request.</summary>
        public CancellationTokenSource? Attempt;

        /// <summary>Set when the task is blocked: it ends with this reason and is never retried.</summary>
        public WorkforceBlocker? Blocker;

        /// <summary>The clearance request the task waits on, or null when it is not waiting.</summary>
        public WorkforceClearanceRequest? Clearance;

        /// <summary>Completed with the manager's verdict on <see cref="Clearance"/>.</summary>
        public TaskCompletionSource<ClearanceDecision>? Decision;

        /// <summary>The approval text when the manager approved while other work held the files: granted once they are free. Null when none waits.</summary>
        public string? QueuedApproval;

        /// <summary>The files this task may change now: granted by a clearance and not yet released (normalized).</summary>
        public HashSet<string> Claims { get; } = new(StringComparer.Ordinal);

        /// <summary>Every message the task wrote, in order: its report is built from them.</summary>
        public List<string> Written { get; } = [];

        /// <summary>The tasks it waits for before it may start (their numbers). Empty when it waits for none.</summary>
        public HashSet<int> After { get; } = [];

        /// <summary>The reports of the tasks it waited for: they open its brief.</summary>
        public List<WorkforceTaskReport> Inputs { get; } = [];

        /// <summary>Why it was never started, when a task it waited for did not succeed.</summary>
        public string? NotStarted;

        /// <summary>Its exploration already answered it in full: this is reported in its place, and the task itself never runs.</summary>
        public WorkforceTaskReport? AnsweredBy;

        /// <summary>The change the manager cleared when it delegated (its files; none means what the brief describes), or null.</summary>
        public IReadOnlyList<string>? Cleared;

        /// <summary>The question the task waits on, or null when it is not asking.</summary>
        public WorkforceQuestion? Question;

        /// <summary>Completed with the manager's answer to <see cref="Question"/>.</summary>
        public TaskCompletionSource<string>? Answer;

        /// <summary>It waits on the manager (or, through it, the human): a clearance or a question that is still open.</summary>
        public bool WaitsForAnswer => Decision is { Task.IsCompleted: false } || Answer is { Task.IsCompleted: false };
    }

    public WorkforceOrchestrator(IAgentSessionFactory factory, IWorkforceMemory memory, string projectPath, IReadOnlyList<string> extraRoots,
        Func<WorkforceRole, AgentSessionRequest> requestFor, IWorkforceSchedule? schedule = null, TimeProvider? time = null, IWorkforceTodos? todos = null)
    {
        _memory = memory;
        _todoStore = todos;
        _schedule = schedule ?? new InMemoryWorkforceSchedule();
        _time = time ?? TimeProvider.System;
        _projectPath = projectPath;
        RemoveDrafts(projectPath);
        _project =Path.GetFileName(projectPath.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : projectPath;
        foreach (var role in WorkforceRole.All)
        {
            var agent = new WorkforceAgent(role, factory, requestFor,
                role.IsManager ? WorkforceProtocol.ManagerInstructions(_project, Overview(projectPath)) : WorkforceProtocol.SpecialistInstructions(role, _project));
            agent.SetRoots(projectPath, extraRoots);
            agent.Activity += detail => Raise(new WorkforceAgentChanged(role.Id, WorkforceAgentState.Working, detail));
            agent.Usage += tokens => Raise(new WorkforceUsed(role.Id, tokens));
            agent.Limits += limits => Raise(new WorkforceQuotaChanged(role.Id, limits));
            agent.Message += text =>
            {
                if (!role.IsManager) OnSpecialistMessage(role, text);
                else if (WorkforceProtocol.Visible(text) is { Length: > 0 } visible) Raise(new WorkforceManagerSaid(visible));
            };
            agent.Blocked += (taskId, reason, mcpServer) => OnAgentBlocked(role, taskId, reason, mcpServer);
            _agents[role.Id] = agent;
        }

        try
        {
            foreach (var task in _schedule.LoadSchedule(projectPath))
            {
                // A task for a role that no longer exists comes back to the manager.
                var role = WorkforceRole.Find(task.AgentId);
                _scheduled[task.Id] = role is null ? task with { AgentId = WorkforceRole.ManagerId } : task with { AgentId = role.Id };
                if (ScheduleNumber(task.Id) is { } number) _nextSchedule = Math.Max(_nextSchedule, number);
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException)
        {
            // An unreadable schedule must not keep the team from working.
        }

        try
        {
            // Nobody is working yet: what was in progress when Codale closed is waiting again.
            foreach (var todo in _todoStore?.LoadTodos(projectPath) ?? [])
                _todos.Add(todo with { Work = [], State = todo.State == WorkforceTodoState.Doing ? WorkforceTodoState.Pending : todo.State });
            _shownTodos = [.. _todos];
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException)
        {
            // An unreadable checklist must not keep the team from working.
        }

        // Tasks that came due while Codale was closed run soon after the tab opens.
        _clock = _time.CreateTimer(_ =>
        {
            CheckSchedule();
            CloseIdleAgents();
        }, null, TimeSpan.FromSeconds(3), ClockTick);
    }

    /// <summary>The project's top-level folders and files, so the manager, who cannot look, knows the shape of the workspace.</summary>
    private static string? Overview(string projectPath)
    {
        try
        {
            if (!Directory.Exists(projectPath)) return null;
            string[] skip = ["bin", "obj", "node_modules", "dist", "build", "out", "target", "packages"];
            var folders = Directory.EnumerateDirectories(projectPath).Select(Path.GetFileName).OfType<string>()
                .Where(name => !name.StartsWith('.') && !skip.Contains(name, StringComparer.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase).Take(40).Select(name => name + "/");
            var files = Directory.EnumerateFiles(projectPath).Select(Path.GetFileName).OfType<string>()
                .Where(name => !name.StartsWith('.')).Order(StringComparer.OrdinalIgnoreCase).Take(30);
            var text = string.Join(", ", folders.Concat(files));
            return text.Length > 0 ? text : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    public event Action<WorkforceEvent>? Event;

    /// <summary>Something is running, queued, or waiting for the manager. Tasks scheduled for later do not count.</summary>
    public bool IsBusy
    {
        get { lock (_gate) return _busy; }
    }

    /// <summary>Every task waiting for its time, soonest first.</summary>
    public IReadOnlyList<WorkforceScheduledTask> Scheduled
    {
        get { lock (_gate) return [.. _scheduled.Values.OrderBy(t => t.Due)]; }
    }

    private void Raise(WorkforceEvent item) => Event?.Invoke(item);

    /// <summary>Completes when the team has nothing left to do (at once when it has nothing now).</summary>
    public Task WhenIdleAsync()
    {
        lock (_gate) return _idle?.Task ?? Task.CompletedTask;
    }

    #region Inbox and the manager

    /// <summary>
    /// Gives the human's message to the manager, now or as soon as it finishes its turn: it never waits for the team.
    /// The task completes when the team next has nothing left to do. Never throws.
    /// </summary>
    /// <param name="id">The sender's id for the message: <see cref="WorkforceMessagesTaken"/> names it when the manager reads it, and <see cref="Withdraw"/> takes it back until then.</param>
    public Task SendAsync(string text, IReadOnlyList<TurnAttachment>? attachments = null, long id = 0) => Post(new HumanItem(text, attachments ?? [], id));

    /// <summary>
    /// Takes back a message the manager has not read yet. False when it already has (or the message is unknown).
    /// </summary>
    public bool Withdraw(long id)
    {
        bool removed;
        lock (_gate)
        {
            removed = id != 0 && _inbox.RemoveAll(item => item is HumanItem human && human.Id == id) > 0;
        }

        if (removed) UpdateBusy();
        return removed;
    }

    private Task Post(InboxItem item)
    {
        lock (_gate)
        {
            if (_disposed) return Task.CompletedTask;
            _inbox.Add(item);
            StartPumpLocked();
        }

        return UpdateBusy();
    }

    /// <summary>Adds an item for the manager and starts its turn if none is running. Call with the gate held.</summary>
    private void EnqueueLocked(InboxItem item)
    {
        _inbox.Add(item);
        StartPumpLocked();
    }

    private void StartPumpLocked()
    {
        if (_pumping || _inbox.Count == 0 || _disposed) return;
        _pumping = true;
        var ct = _cts.Token;
        _pump = Task.Run(() => PumpAsync(ct));
    }

    /// <summary>Gives the manager everything waiting for it, one turn at a time, until nothing is left.</summary>
    private async Task PumpAsync(CancellationToken ct)
    {
        while (true)
        {
            InboxItem[] items;
            string[] notes;
            lock (_gate)
            {
                if (_inbox.Count == 0 || ct.IsCancellationRequested)
                {
                    _pumping = false;
                    // Stopped while a new message came in: that message gets a manager of its own, on the new token.
                    StartPumpLocked();
                    break;
                }

                items = [.. _inbox];
                _inbox.Clear();
                notes = [.. _notes];
                _notes.Clear();
            }

            if (items.OfType<HumanItem>().Where(h => h.Id != 0).Select(h => h.Id).ToArray() is { Length: > 0 } taken)
                Raise(new WorkforceMessagesTaken(taken));

            await ManagerTurnAsync(items, notes, ct);
        }

        _ = UpdateBusy();
    }

    private long _latestHumanMessageId;
    private long _managerTurn;

    private async Task ManagerTurnAsync(InboxItem[] items, string[] notes, CancellationToken ct)
    {
        var manager = _agents[WorkforceRole.ManagerId];
        var messages = items.OfType<HumanItem>().ToArray();
        var human = messages.Select(h => h.Text).ToArray();
        var files = messages.SelectMany(h => h.Attachments).ToArray();
        foreach (var message in messages)
            _latestHumanMessageId = Math.Max(_latestHumanMessageId, message.Id);
        var messageId = _latestHumanMessageId;
        var managerTurn = Interlocked.Increment(ref _managerTurn);
        if (messageId != 0) Raise(new WorkforcePromptSuggestionChanged(messageId, null));
        var reports = items.OfType<ReportsItem>().SelectMany(r => r.Reports).ToArray();
        var reminders = items.OfType<ReminderItem>().Select(r => r.Task).ToArray();
        var blockers = items.OfType<BlockerItem>().Select(b => b.Blocker).ToArray();
        var clearances = items.OfType<ClearanceItem>().Select(c => c.Request).ToArray();
        var questions = items.OfType<QuestionItem>().Select(q => q.Question).ToArray();
        notes = [.. notes, .. items.OfType<NoteItem>().Select(n => n.Text)];

        IReadOnlyList<WorkforceTaskStatus> status;
        IReadOnlyList<WorkforceScheduledTask> scheduled;
        IReadOnlyList<WorkforceTodo> todos;
        lock (_gate)
        {
            if (human.Length > 0 || reminders.Length > 0) (_roundsOnReports, _loopPaused) = (0, false);
            if (human.Length > 0) _nudged = false;
            status = [.. _tasks.Values];
            scheduled = [.. _scheduled.Values];
            todos = [.. _todos];
            foreach (var file in files)
            {
                if (!_jobFiles.Any(j => string.Equals(j.Path, file.Path, StringComparison.OrdinalIgnoreCase))) _jobFiles.Add(file);
            }
        }

        var body = WorkforceProtocol.ManagerMessage(human, reports, reminders, notes, status, scheduled, _time.GetUtcNow(), _time.LocalTimeZone, todos,
            blockers, clearances, questions);
        var query = string.Join('\n', human.Concat(reminders.Select(r => r.Task)));
        // Short follow-ups ("also on mobile") can omit every term that identifies the feature.
        // Use a single open outcome for memory ranking only. Leave ambiguous references to the manager.
        if (human.Length > 0 && todos.Where(t => t.IsOpen).Take(2).ToArray() is [var outcome])
            query += "\n" + outcome.Title;
        var prompt = query.Length > 0 ? WorkforceProtocol.WithMemory(body, Recall(manager.Role.MemoryId, query), "") : body;
        Raise(new WorkforceAgentChanged(manager.Role.Id, WorkforceAgentState.Working,
            human.Length > 1 ? $"Reading your {human.Length} messages" : human.Length == 1 ? "Reading your message"
            : reminders.Length > 0 ? "A scheduled task is due"
            : blockers.Length + clearances.Length + questions.Length > 0 ? "Reading the team's blockers, questions and clearance requests" : "Reading the team's reports"));

        try
        {
            var turn = await manager.RunAsync(prompt, ct, files, suggestPrompt: messageId == 0 ? null : text =>
            {
                if (!ct.IsCancellationRequested && managerTurn == Volatile.Read(ref _managerTurn))
                    Raise(new WorkforcePromptSuggestionChanged(messageId, text));
            });
            var reply = WorkforceProtocol.Parse(turn.Text);
            Remember(manager.Role, reply);
            string? announced;
            lock (_gate)
            {
                announced = _managerBlock;
                _managerBlock = null;
            }

            if (turn.Failed)
            {
                Raise(new WorkforceAgentChanged(manager.Role.Id, WorkforceAgentState.Failed, turn.Error ?? "The manager's turn failed."));
                // A block the provider already announced at once is not announced a second time.
                if (announced is null || announced != turn.Error)
                    Raise(new WorkforceNotice("The manager could not finish: " + (turn.Error ?? "unknown error") +
                        " Check its CLI and account, then send your message again."));
                return;
            }

            ApplySchedule(reply);
            // Before the tasks go out, so a task can name a todo written in the same reply.
            ApplyTodos(reply);
            // Checked against the status this turn was shown, before anything new is dispatched: a control can only name an old task.
            if (!ct.IsCancellationRequested) ApplyControls(reply, status);
            if (reply.Delegations.Count > 0)
            {
                // Only a reply that hands out work on the team's reports alone counts as a round: the human did not ask for it.
                bool start, first;
                lock (_gate)
                {
                    start = !_loopPaused && (human.Length > 0 || reminders.Length > 0 || ++_roundsOnReports <= MaxRounds);
                    first = !start && !_loopPaused;
                    _loopPaused = !start;
                }

                if (start) Dispatch(reply.Delegations, null, ct);
                else
                {
                    var dropped = string.Join("; ", reply.Delegations.Select(d => $"{d.AgentId}: {TodoTitle(d.Task)}"));
                    var note = $"Paused: you handed out work {MaxRounds} times in a row without the human, so the tasks of your last reply were NOT started ({dropped}). " +
                        "Do not delegate again until the human writes. Tell the human in simple words what is done and what is still open, and ask whether you should go on.";
                    if (first)
                    {
                        // Said to the human once; the manager gets a turn to say in its own words what is open.
                        Raise(new WorkforceNotice($"Codale paused the team: the manager handed out work {MaxRounds} times in a row without checking with you. " +
                            "Its newest tasks were not started, and nothing is lost. Send any message, such as \"continue\", to let it go on, or tell it what to change."));
                        _ = Post(new NoteItem(note));
                    }
                    else
                    {
                        lock (_gate) _notes.Add(note);
                    }
                }
            }

            int running;
            bool stalled;
            lock (_gate)
            {
                running = _tasks.Count;
                // Nothing can move without the human: the manager spoke, nothing waits for it, and every task that runs waits on an
                // open clearance or question (tasks behind those wait with them).
                var active = _jobs.Values.Where(job => job.State == JobState.Running).ToArray();
                stalled = reply.Text.Length > 0 && _inbox.Count == 0 && active.Length > 0 && active.All(job => job.Blocker is null && job.WaitsForAnswer);
            }

            if (stalled)
            {
                Raise(new WorkforceAgentChanged(manager.Role.Id, WorkforceAgentState.Working, "Waiting for you"));
                Raise(new WorkforceWaitingForHuman(reply.Text));
            }
            else Raise(running > 0
                ? new WorkforceAgentChanged(manager.Role.Id, WorkforceAgentState.Working, running == 1 ? "Waiting for the team (1 task)" : $"Waiting for the team ({running} tasks)")
                : new WorkforceAgentChanged(manager.Role.Id, WorkforceAgentState.Idle, "Waiting for you"));
        }
        catch (OperationCanceledException)
        {
            // Stopped: StopAsync says so.
        }
        catch (Exception e)
        {
            Raise(new WorkforceNotice("The manager's turn stopped: " + e.Message));
            Raise(new WorkforceAgentChanged(manager.Role.Id, WorkforceAgentState.Failed, e.Message));
        }
    }

    #endregion

    #region Specialists

    /// <summary>
    /// Hands each task to the scheduler. A task whose agent is free starts at once; the rest wait behind that agent's earlier tasks
    /// (<see cref="ScheduleLocked"/>). The tasks of one reply report together unless marked early.
    /// </summary>
    private void Dispatch(IReadOnlyList<WorkforceDelegation> delegations, string? scheduleId, CancellationToken ct)
    {
        var queued = new List<WorkforceQueued>();
        lock (_gate)
        {
            if (ct.IsCancellationRequested || _disposed) return;
            var batch = new Batch(delegations.Count(d => !d.Early), ct);
            var added = new List<Job>();
            // The labels of this reply's earlier tasks: the task each became, or null when it was not started.
            var labels = new Dictionary<string, int?>(StringComparer.Ordinal);
            _workers.RemoveAll(worker => worker.IsCompleted);
            foreach (var delegation in delegations)
            {
                var id = ++_nextTask;
                if (delegation.Label is { } label) labels.TryAdd(label, null);
                var role = WorkforceRole.Find(delegation.AgentId);
                if (role is null or { IsManager: true })
                {
                    DeliverLocked(batch, new(id, WorkforceRole.Manager, new("", true,
                        $"There is no team member \"{delegation.AgentId}\". Use one of: {string.Join(", ", WorkforceRole.Specialists.Select(r => r.Id))}.")),
                        delegation.Early, counted: !delegation.Early);
                    continue;
                }

                // A blocked todo is never retried by a new delegation alone: the manager sets it back to doing first (its todo blocks
                // were applied before this, so a todo set to doing in the same reply is not blocked here).
                if (delegation.Todo is { } blockedTodo && _todos.Any(t => t.Id == blockedTodo && t.State == WorkforceTodoState.Blocked))
                {
                    DeliverLocked(batch, new(id, role, new("", true,
                        $"Not started: todo {blockedTodo} is blocked. Tell the human what it needs, then set the todo to doing before you delegate again.")),
                        delegation.Early, counted: !delegation.Early);
                    continue;
                }

                // What it waits for: an earlier task of this reply by its label, or a task already out by its number. A name that is
                // neither is one that has already ended (or was never there), so nothing is waited for, and the manager is told.
                var after = new List<Job>();
                string? broken = null;
                foreach (var name in delegation.After)
                {
                    if (labels.TryGetValue(name, out var labelled))
                    {
                        if (labelled is { } earlier) after.Add(_jobs[earlier]);
                        else broken ??= name;
                    }
                    else if (int.TryParse(name, out var number) && _jobs.TryGetValue(number, out var existing) && number != id) after.Add(existing);
                    else _notes.Add($"Task {id} ({role.Id}) names after=\"{name}\", which is not an earlier task of that reply nor a task still out, so it did not wait for it.");
                }

                if (broken is not null)
                {
                    DeliverLocked(batch, new(id, role, new("", true, $"Not started: the task \"{broken}\" it waits for was not started.")),
                        delegation.Early, counted: !delegation.Early);
                    continue;
                }

                var todo = delegation.Todo is { } named ? WorkOnTodoLocked(named, delegation.Task) : null;
                // The manager sets every specialist's effort per task; the role's own is the fallback when it names none.
                var job = new Job(id, role, delegation.Task, batch, scheduleId, delegation.Effort, delegation.Early, todo)
                {
                    Consult = delegation.Consult,
                    Cleared = delegation.Cleared,
                };
                foreach (var earlier in after) job.After.Add(earlier.Id);
                // When the manager asks for it, a junior gathers the code first and the heavy role's task starts with its findings in
                // the brief. Not when the task builds on other reports. It costs a whole agent turn, so it is never added unasked.
                if (role.PrefersGuides && delegation.Explore && after.Count == 0 && delegation.After.Count == 0)
                    job.After.Add(AddExplorationLocked(role, delegation.Task, batch, scheduleId, todo, added));
                if (delegation.Label is { } own) labels[own] = id;
                _jobs[id] = job;
                _queue.Add(job);
                _tasks[id] = new(id, role.Id, delegation.Task, Running: false) { Todo = todo, Consult = job.Consult, After = [.. job.After.Order()] };
                added.Add(job);
                _workers.Add(Task.Run(() => RunJobAsync(job)));
            }

            ScheduleLocked();
            foreach (var job in added.Where(j => j.State == JobState.Queued)) queued.Add(new WorkforceQueued(job.Role.Id, job.Id, job.Brief));
        }

        foreach (var item in queued) Raise(item);
        RaiseTodos();
        UpdateBusy();
    }

    /// <summary>
    /// Queues a junior's read-only exploration for the senior's or the designer's task and returns its number. It goes to the junior with the
    /// least work ahead of it, and is not counted in the batch: its report is for the task that waits on it alone.
    /// </summary>
    private int AddExplorationLocked(WorkforceRole forRole, string task, Batch batch, string? scheduleId, string? todo, List<Job> added)
    {
        var junior = new[] { WorkforceRole.Find("junior")!, WorkforceRole.Find(WorkforceRole.Junior2Id)! }
            .OrderBy(r => (_busyRoles.Contains(r.Id) ? 1 : 0) + _queue.Count(q => q.Role.Id == r.Id))
            .First();
        var id = ++_nextTask;
        var brief = WorkforceProtocol.ExplorationBrief(forRole, task);
        var job = new Job(id, junior, brief, batch, scheduleId, null, early: false, todo) { Exploration = true };
        _jobs[id] = job;
        _queue.Add(job);
        _tasks[id] = new(id, junior.Id, brief, Running: false) { Todo = todo };
        added.Add(job);
        _workers.Add(Task.Run(() => RunJobAsync(job)));
        return id;
    }

    /// <summary>
    /// Starts every queued task whose agent is free, in the order the manager gave them. An agent has one conversation, so its own
    /// tasks run one after another (per-agent FIFO), and nothing else holds the checkout: which files a task may change is decided by
    /// the manager's clearance (see <see cref="Approve"/>), not by the role.
    /// </summary>
    private void ScheduleLocked()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var job in _queue.ToArray())
        {
            // Waiting for another task's report: it holds nobody back meanwhile, and takes its turn when that report is in.
            if (job.State != JobState.Queued || job.After.Count > 0) continue;
            // Behind an earlier task for the same agent, whether that one is running or still waiting.
            if (!seen.Add(job.Role.Id) || _busyRoles.Contains(job.Role.Id)) continue;
            job.State = JobState.Running;
            _busyRoles.Add(job.Role.Id);
            _idleSince.Remove(job.Role.Id);
            _queue.Remove(job);
            if (job.Todo is { } todo)
            {
                if (!_holding.TryGetValue(job.Role.Id, out var held)) _holding[job.Role.Id] = held = [with(StringComparer.Ordinal)];
                held.Add(todo);
            }

            if (_tasks.TryGetValue(job.Id, out var status)) _tasks[job.Id] = status with { Running = true };
            job.Start.TrySetResult();
        }
    }

    private async Task RunJobAsync(Job job)
    {
        WorkforceTurn? turn = null;
        try
        {
            await job.Start.Task.ConfigureAwait(false);
            if (job.State == JobState.Cancelled && job.AnsweredBy is { } answer)
            {
                // The junior's exploration was the whole answer: it is the report, and the heavy role is not called.
                turn = answer.Turn;
                return;
            }
            if (job.State == JobState.Cancelled)
            {
                // Removed from the queue: it never started, and its outcome is this one report.
                turn = new("", true, job.Stopping ? "Stopped by the manager before it started." : job.NotStarted ?? "Stopped before it started.");
                if (job.Stopping || job.NotStarted is not null) Raise(new WorkforceReported(job.Role.Id, turn.Error!, true));
                return;
            }

            job.Cts.Token.ThrowIfCancellationRequested();
            RaiseTodos();
            turn = await RunSpecialistAsync(job).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopped. A global Stop gives no report; the manager's own stop does, once, and frees the agent.
            if (job.Stopping)
            {
                turn = new("", true, "Stopped by the manager while it was working.");
                Raise(new WorkforceReported(job.Role.Id, turn.Error!, true));
                Raise(new WorkforceAgentChanged(job.Role.Id, WorkforceAgentState.Idle, "Stopped by the manager"));
            }
        }
        catch (Exception e)
        {
            turn = new("", true, e.Message);
            Raise(new WorkforceReported(job.Role.Id, e.Message, true));
            Raise(new WorkforceAgentChanged(job.Role.Id, WorkforceAgentState.Failed, e.Message));
        }
        finally
        {
            lock (_gate)
            {
                // The report reaches the inbox before the task leaves the list, so the team never looks idle in between.
                // The agent is released only now, after the agent's process has been torn down.
                // An exploration reports to the task it explored for, not to the manager.
                if (turn is not null && !job.Exploration)
                    DeliverLocked(job.Batch, new(job.Id, job.AnsweredBy?.Role ?? job.Role, turn, job.ScheduleId)
                    {
                        Todo = job.Todo,
                        Consult = job.Consult,
                    }, job.Early || job.Stopping, counted: !job.Early);
                _tasks.Remove(job.Id);
                _jobs.Remove(job.Id);
                _queue.Remove(job);
                // Tasks that waited for this one: they take its report into their brief, or are not started when it did not succeed
                // (each then tells its own followers the same way, when its worker ends).
                foreach (var follower in _queue.Where(q => q.State == JobState.Queued && q.After.Contains(job.Id)).ToArray())
                {
                    if (job.Exploration && turn is { Failed: false } && !job.Stopping && WorkforceProtocol.ExplorationAnswer(turn.Text) is { } answer)
                    {
                        // A question the exploration answered completely: the senior or designer is not called for it.
                        if (WorkforceProtocol.WorkspaceFacts(turn.Text) is { } answerFacts)
                            _notes.Add($"[Workspace facts from an exploration] {job.Role.Id} answered task {follower.Id} for the {follower.Role.Id}. Save what is durable:\n{answerFacts}");
                        follower.AnsweredBy = new(job.Id, job.Role, turn with
                        {
                            Text = $"[Answered by {job.Role.Id}'s exploration; the {follower.Role.Id} was not needed]\n{answer}",
                        });
                        follower.State = JobState.Cancelled;
                        _queue.Remove(follower);
                        follower.Start.TrySetResult();
                    }
                    else if (turn is { Failed: false })
                    {
                        // The exploration's report stays with the task it was made for; its workspace facts go to the manager, who keeps them.
                        if (job.Exploration && WorkforceProtocol.WorkspaceFacts(turn.Text) is { } facts)
                            _notes.Add($"[Workspace facts from an exploration] {job.Role.Id} explored for task {follower.Id} ({follower.Role.Id}). Save what is durable:\n{facts}");
                        follower.After.Remove(job.Id);
                        follower.Inputs.Add(new(job.Id, job.Role, turn) { Exploration = job.Exploration, Consult = job.Consult });
                        if (_tasks.TryGetValue(follower.Id, out var waiting)) _tasks[follower.Id] = waiting with { After = [.. follower.After.Order()] };
                    }
                    else if (job.Exploration && turn is not null && !job.Stopping)
                    {
                        // A failed exploration does not hold the work up: the task starts without it, and reads what it needs itself.
                        follower.After.Remove(job.Id);
                        _notes.Add($"The exploration for task {follower.Id} ({follower.Role.Id}) failed, so it started without it: {turn.Error}");
                        if (_tasks.TryGetValue(follower.Id, out var waiting)) _tasks[follower.Id] = waiting with { After = [.. follower.After.Order()] };
                    }
                    else
                    {
                        follower.NotStarted = $"Not started: task {job.Id} ({job.Role.Id}), which it waits for, {(job.Stopping || turn is null ? "was stopped" : "failed")}.";
                        follower.State = JobState.Cancelled;
                        _queue.Remove(follower);
                        follower.Start.TrySetResult();
                    }
                }

                // Its files are released with it: an approval that waited for them may now start.
                job.Claims.Clear();
                if (job.State == JobState.Running)
                {
                    _busyRoles.Remove(job.Role.Id);
                    _idleSince[job.Role.Id] = _time.GetUtcNow();
                    // Its todo was closed while it worked and nothing else waits for it: that work is finished, so it starts fresh.
                    if (job.Todo is not null && !HoldsOpenLocked(job.Role.Id) && !_queue.Any(q => q.Role.Id == job.Role.Id))
                        StartResetLocked(_agents[job.Role.Id], forget: true);
                }

                GrantQueuedLocked();
                ScheduleLocked();
            }

            job.Cts.Dispose();
            RaiseTodos();
            _ = UpdateBusy();
        }
    }

    /// <summary>
    /// Puts a finished task's report in the manager's inbox. Together with the rest of its batch, or at once when
    /// <paramref name="early"/>; <paramref name="counted"/> says the task is one the batch is waiting for, so it is
    /// counted off exactly once and the batch's own report goes out when the last one is in.
    /// </summary>
    private void DeliverLocked(Batch batch, WorkforceTaskReport report, bool early, bool counted)
    {
        if (batch.Token.IsCancellationRequested) return;
        if (early) _inbox.Add(new ReportsItem([report]));
        else batch.Reports.Add(report);
        if (counted && --batch.Remaining == 0 && batch.Reports.Count > 0)
            _inbox.Add(new ReportsItem([.. batch.Reports.OrderBy(r => r.TaskId)]));
        StartPumpLocked();
    }

    /// <summary>
    /// Runs a task on its agent. A blocker or a clearance request read in the agent's text cuts its turn short, so nothing more
    /// is done before the answer: a clearance waits for the manager's verdict on the same conversation (the agent is held meanwhile),
    /// then the turn goes on with that verdict; a blocker ends the task.
    /// </summary>
    private async Task<WorkforceTurn> RunSpecialistAsync(Job job)
    {
        var role = job.Role;
        Raise(new WorkforceDelegated(role.Id, job.Brief, job.Id));
        Raise(new WorkforceAgentChanged(role.Id, WorkforceAgentState.Working, "Starting", job.Brief));
        // A specialist sees only the few notes that really match its task, so old lessons do not crowd the brief.
        var notes = WorkforceProtocol.RelevantNotes(Recall(role.MemoryId, job.Brief), job.Brief, WorkforceProtocol.SpecialistMemoryNotes, WorkforceProtocol.SpecialistMemoryChars);
        IReadOnlyList<TurnAttachment> files;
        WorkforceTaskReport[] inputs;
        var cleared = false;
        lock (_gate)
        {
            files = [.. _jobFiles];
            inputs = [.. job.Inputs];
            // Cleared in advance: it holds those files from the start, with no round trip to the manager. When other work holds
            // them it is not cleared, and asks like any task (its request then queues behind that work).
            if (job.Cleared is { } scope && ConflictLocked(job, scope) is null)
            {
                foreach (var claim in ScopesOf(scope)) job.Claims.Add(claim);
                cleared = true;
            }
        }

        // The brief, then the reports of the tasks it waited for: with its memory, that is all the specialist knows.
        var brief = job.Consult ? WorkforceProtocol.ConsultationBrief(role, job.Brief) : job.Brief;
        var prompt = WorkforceProtocol.WithMemory(
            (cleared ? WorkforceProtocol.ClearedInAdvance(job.Cleared!) : "") + WorkforceProtocol.BriefWithResults(brief, inputs, role), notes, "[Task from the Manager]");

        while (true)
        {
            var attempt = CancellationTokenSource.CreateLinkedTokenSource(job.Cts.Token);
            WorkforceTurn? turn = null;
            lock (_gate) job.Attempt = attempt;
            try
            {
                turn = await _agents[role.Id].RunAsync(prompt, attempt.Token, files, effortOverride: job.Effort, taskId: job.Id).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!job.Cts.IsCancellationRequested)
            {
                // Paused: OnSpecialistMessage cut this attempt short for a blocker or a clearance request. A stop is not caught here.
            }
            finally
            {
                lock (_gate) job.Attempt = null;
                attempt.Dispose();
            }

            WorkforceBlocker? blocked;
            WorkforceClearanceRequest? waiting;
            TaskCompletionSource<ClearanceDecision>? decision;
            TaskCompletionSource<string>? answer;
            lock (_gate)
            {
                blocked = job.Blocker;
                waiting = job.Clearance;
                decision = job.Decision;
                answer = job.Question is null ? null : job.Answer;
            }

            if (blocked is null && answer is not null)
            {
                // Like a clearance: the conversation is kept and the agent is held until the manager answers.
                var text = await answer.Task.WaitAsync(job.Cts.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    job.Question = null;
                    job.Answer = null;
                    if (_tasks.TryGetValue(job.Id, out var status)) _tasks[job.Id] = status with { Asking = null };
                }

                Raise(new WorkforceAgentChanged(role.Id, WorkforceAgentState.Working, "Got the manager's answer"));
                prompt = WorkforceProtocol.QuestionAnswer(text);
                continue;
            }

            if (blocked is null && waiting is not null && decision is not null)
            {
                // The conversation is kept and the agent is held until the verdict. A stop reaches this wait through the job's token.
                var verdict = await decision.Task.WaitAsync(job.Cts.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    job.Clearance = null;
                    job.Decision = null;
                    if (_tasks.TryGetValue(job.Id, out var status)) _tasks[job.Id] = status with { Waiting = null };
                }

                Raise(new WorkforceAgentChanged(role.Id, WorkforceAgentState.Working, verdict.Approved ? "Clearance granted" : "Clearance refused"));
                prompt = WorkforceProtocol.ClearanceAnswer(waiting, verdict.Approved, verdict.Text);
                continue;
            }

            return Finish(job, turn, blocked);
        }
    }

    /// <summary>
    /// The task's report: everything it wrote, including what it wrote before any pause, parsed for memory and shown without the
    /// protocol blocks. A blocked task fails with its reason; it is reported once, like any other.
    /// </summary>
    private WorkforceTurn Finish(Job job, WorkforceTurn? turn, WorkforceBlocker? blocked)
    {
        string all;
        lock (_gate) all = job.Written.Count > 0 ? string.Join("\n\n", job.Written) : turn?.Text ?? "";
        var reply = WorkforceProtocol.Parse(all);
        Remember(job.Role, reply);
        var failed = blocked is not null || turn is null || turn.Failed;
        var error = blocked?.Reason ?? turn?.Error ?? (turn is null ? "The task was interrupted." : null);
        var report = new WorkforceTurn(reply.Text, failed, error);
        Raise(new WorkforceReported(job.Role.Id, report.Text.Length > 0 ? report.Text : report.Error ?? "(no report)", report.Failed));
        Raise(new WorkforceAgentChanged(job.Role.Id, report.Failed ? WorkforceAgentState.Failed : WorkforceAgentState.Done,
            report.Failed ? report.Error ?? "Failed" : "Reported to the manager"));
        return report;
    }

    #endregion

    #region Controls

    /// <summary>
    /// Applies the manager's stop, approval, refusal and steer requests. Each is checked against the status the manager was shown at
    /// the start of this turn (<paramref name="shown"/>), so it can only name a task it could see, with the agent that owned it, and
    /// against the task as it is now. Anything else is refused with one note back to the manager. Nothing is guessed from a partial match.
    /// </summary>
    private void ApplyControls(WorkforceReply reply, IReadOnlyList<WorkforceTaskStatus> shown)
    {
        foreach (var stop in reply.Stops) StopTask(stop, shown);
        foreach (var approval in reply.Approvals) Approve(approval, shown);
        foreach (var refusal in reply.Refusals) Refuse(refusal, shown);
        foreach (var answer in reply.Answers) Answer(answer, shown);
        foreach (var steer in reply.Steers)
        {
            lock (_gate) _workers.Add(SteerTaskAsync(steer, shown));
        }
    }

    /// <summary>The task the request names, or why it cannot be that one. Call with the gate held.</summary>
    private (Job? Job, string? Problem) ResolveLocked(int taskId, string? roleId, IReadOnlyList<WorkforceTaskStatus> shown, string verb)
    {
        if (roleId is null) return (null, $"Not done: say which agent owns task {taskId} (to=\"...\") to {verb} it.");
        var role = WorkforceRole.Find(roleId);
        var seen = shown.FirstOrDefault(s => s.TaskId == taskId);
        if (seen is null) return (null, $"Not done: task {taskId} was not in the status you were shown, so nothing was changed. Take the number from [Team status].");
        if (role is null || !string.Equals(seen.AgentId, role.Id, StringComparison.Ordinal))
            return (null, $"Not done: task {taskId} belongs to {seen.AgentId}, not {roleId}.");
        if (!_jobs.TryGetValue(taskId, out var job) || job.Role.Id != role.Id) return (null, $"Nothing to do: task {taskId} has already ended.");
        return (job, null);
    }

    private void StopTask(WorkforceStop stop, IReadOnlyList<WorkforceTaskStatus> shown)
    {
        string? problem;
        CancellationTokenSource? running = null;
        lock (_gate)
        {
            var (job, why) = ResolveLocked(stop.TaskId, stop.AgentId, shown, "stop");
            problem = why;
            if (job is not null)
            {
                if (job.Stopping)
                {
                    problem = $"Task {stop.TaskId} is already being stopped.";
                }
                else
                {
                    job.Stopping = true;
                    if (job.State == JobState.Queued)
                    {
                        // Never started, never will: its worker reports it once.
                        job.State = JobState.Cancelled;
                        _queue.Remove(job);
                        job.Start.TrySetResult();
                    }
                    else
                    {
                        running = job.Cts;
                    }
                }
            }
        }

        // The running task's agent is stopped on its own; the others keep working. Its report says when it has ended.
        try { running?.Cancel(); }
        catch (ObjectDisposedException) { }
        if (problem is not null) Post(new NoteItem(problem));
    }

    /// <summary>
    /// Clears a task's change. A change that needs the human's authority is never cleared by the manager, whatever the reply
    /// says: it stays pending until the human answers through <see cref="ResolveHumanClearance"/>. A change whose files other
    /// work holds is queued, and granted by <see cref="GrantQueuedLocked"/> once they are free.
    /// </summary>
    private void Approve(WorkforceApprovalDraft approval, IReadOnlyList<WorkforceTaskStatus> shown)
    {
        string? problem = null;
        lock (_gate)
        {
            var (job, why) = ResolveLocked(approval.TaskId, approval.AgentId, shown, "approve");
            var request = job?.Clearance;
            if (job is null) problem = why;
            else if (request is null || job.Decision is null || job.Decision.Task.IsCompleted)
                problem = $"Not approved: task {approval.TaskId} is not waiting for clearance.";
            else if (job.Stopping) problem = $"Not approved: task {approval.TaskId} is being stopped.";
            else if (request.NeedsHuman)
                problem = $"Not approved: task {approval.TaskId}'s change needs the human's authority, and only the human can give it. It stays pending. Tell the human what it would do.";
            else if (ConflictLocked(job, request.Files) is { } busy)
            {
                job.QueuedApproval = approval.Text;
                problem = $"Approved, but queued: task {approval.TaskId} waits until task {busy.Job.Id} ({busy.Job.Role.Id}) releases {busy.Claim}. It goes on then.";
            }
            else GrantLocked(job, approval.Text);
        }

        if (problem is not null) Post(new NoteItem(problem));
    }

    /// <summary>
    /// The human's answer to a clearance that needs their authority. Only the human can give it: the app calls this from an
    /// action the human takes, and the manager never does (its own approval of such a change is refused). Returns false when
    /// no such request is waiting. The manager is told the answer, and the task goes on with it, or queues behind files in use.
    /// </summary>
    public bool ResolveHumanClearance(int taskId, bool approved, string text)
    {
        var answer = text.Trim();
        string note;
        lock (_gate)
        {
            if (!_jobs.TryGetValue(taskId, out var job) || job.Stopping) return false;
            var request = job.Clearance;
            if (request is null || !request.NeedsHuman || job.Decision is null || job.Decision.Task.IsCompleted) return false;
            if (!approved)
            {
                job.QueuedApproval = null;
                job.Decision.TrySetResult(new(false, answer));
                note = $"The human did not approve task {taskId} ({job.Role.Id})" + (answer.Length > 0 ? ": " + answer : ".");
            }
            else if (ConflictLocked(job, request.Files) is { } busy)
            {
                job.QueuedApproval = answer;
                note = $"The human approved task {taskId} ({job.Role.Id}), but it waits until task {busy.Job.Id} ({busy.Job.Role.Id}) releases {busy.Claim}.";
            }
            else
            {
                GrantLocked(job, answer);
                note = $"The human approved task {taskId} ({job.Role.Id}). It goes on.";
            }

            EnqueueLocked(new NoteItem(note));
        }

        _ = UpdateBusy();
        return true;
    }

    /// <summary>
    /// The changes waiting for the human's decision now, oldest task first: those that need their authority and that they have
    /// not answered yet. One the human approved that waits only for files in use is not listed: it is already answered.
    /// </summary>
    public IReadOnlyList<WorkforceClearanceRequest> PendingHumanClearances()
    {
        lock (_gate)
        {
            return [.. _jobs.Values
                .Where(j => !j.Stopping && j.QueuedApproval is null && j.Clearance is { NeedsHuman: true }
                    && j.Decision is { Task.IsCompleted: false })
                .OrderBy(j => j.Id)
                .Select(j => j.Clearance!)];
        }
    }

    /// <summary>The manager refuses a task's change: the task is told, and carries on without it.</summary>
    private void Refuse(WorkforceRefusalDraft refusal, IReadOnlyList<WorkforceTaskStatus> shown)
    {
        string? problem = null;
        lock (_gate)
        {
            var (job, why) = ResolveLocked(refusal.TaskId, refusal.AgentId, shown, "refuse");
            if (job is null) problem = why;
            else if (job.Clearance is null || job.Decision is null || job.Decision.Task.IsCompleted)
                problem = $"Not refused: task {refusal.TaskId} is not waiting for clearance.";
            else
            {
                job.QueuedApproval = null;
                job.Decision.TrySetResult(new(false, refusal.Text));
            }
        }

        if (problem is not null) Post(new NoteItem(problem));
    }

    /// <summary>The manager answers a task's question: the task is told, and carries on.</summary>
    private void Answer(WorkforceAnswerDraft answer, IReadOnlyList<WorkforceTaskStatus> shown)
    {
        string? problem = null;
        lock (_gate)
        {
            var (job, why) = ResolveLocked(answer.TaskId, answer.AgentId, shown, "answer");
            if (job is null) problem = why;
            else if (job.Question is null || job.Answer is null || job.Answer.Task.IsCompleted)
                problem = $"Not sent: task {answer.TaskId} is not waiting for an answer. To change what a running task does, steer it.";
            else job.Answer.TrySetResult(answer.Text);
        }

        if (problem is not null) Post(new NoteItem(problem));
    }

    private async Task SteerTaskAsync(WorkforceSteer steer, IReadOnlyList<WorkforceTaskStatus> shown)
    {
        Job? job;
        string? problem;
        lock (_gate)
        {
            (job, problem) = ResolveLocked(steer.TaskId, steer.AgentId, shown, "steer");
            if (job is not null && job.Stopping) (job, problem) = (null, $"Not done: task {steer.TaskId} is being stopped.");
            else if (job is { State: not JobState.Running })
                (job, problem) = (null, $"Not sent: task {steer.TaskId} has not started, so it cannot take a message. Stop it and delegate it again with the new brief.");
        }

        if (job is null)
        {
            await Post(new NoteItem(problem!)).ConfigureAwait(false);
            return;
        }

        SteerOutcome outcome;
        try
        {
            outcome = await _agents[job.Role.Id].SteerAsync(job.Id, "[Message from the Manager about your current task]\n" + steer.Text, job.Cts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
        {
            // Cut off while sending: whether it arrived is unknown.
            outcome = SteerOutcome.Ambiguous;
        }

        var text = outcome switch
        {
            SteerOutcome.Delivered => $"Steer for task {steer.TaskId} was delivered to {job.Role.Id}. It is not repeated.",
            SteerOutcome.Rejected => $"Steer for task {steer.TaskId} was NOT delivered: that task is not at a point where it can take a message (it may have just ended). Nothing was added.",
            SteerOutcome.Unsupported => $"Steer for task {steer.TaskId} was NOT delivered: {job.Role.Id}'s CLI cannot take a message while it works. Stop the task and delegate it again with the new instructions.",
            _ => $"Steer for task {steer.TaskId} may or may not have reached {job.Role.Id}. It will NOT be sent again. Read the report, or stop the task and delegate it again.",
        };
        await Post(new NoteItem(text)).ConfigureAwait(false);
    }

    #endregion

    #region Clearance and blockers

    /// <summary>
    /// A specialist's complete message. A blocker in it ends the task (it is cut short, then reported once); a clearance request or a
    /// question in it pauses the task until the manager answers. The manager hears of each at once.
    /// </summary>
    private void OnSpecialistMessage(WorkforceRole role, string text)
    {
        var reply = WorkforceProtocol.Parse(text);
        WorkforceBlocker? blocker = null;
        WorkforceClearanceRequest? request = null;
        WorkforceQuestion? question = null;
        CancellationTokenSource? attempt = null;
        lock (_gate)
        {
            var job = RunningJobLocked(role.Id);
            if (job is null) return;
            // Every message of the task is kept, in order, so its report holds all of it, whatever pauses came between.
            job.Written.Add(text);
            if (reply.Blockers.Count == 0 && reply.Clearances.Count == 0 && reply.Questions.Count == 0) return;
            if (job.Stopping || job.Blocker is not null || job.Clearance is not null || job.Question is not null) return;
            if (reply.Blockers.Count > 0)
            {
                var draft = reply.Blockers[0];
                blocker = new(job.Id, role.Id, draft.Kind, draft.Reason);
                job.Blocker = blocker;
                MarkTodoBlockedLocked(job, draft.Reason);
                EnqueueLocked(new BlockerItem(blocker));
            }
            else if (reply.Questions.Count > 0)
            {
                // Asked first, cleared after: a message with both waits for the answer, and asks for clearance again once it knows.
                // It keeps the files it was cleared for: it goes on with the same change when the answer comes.
                question = new(job.Id, role.Id, string.Join("\n", reply.Questions));
                job.Question = question;
                job.Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_tasks.TryGetValue(job.Id, out var status)) _tasks[job.Id] = status with { Asking = question.Text };
                EnqueueLocked(new QuestionItem(question));
            }
            else
            {
                var draft = reply.Clearances[0];
                var pending = new WorkforceClearanceRequest(job.Id, role.Id, draft.Action, draft.Files, draft.Risk, draft.NeedsHuman);
                job.Clearance = pending;
                job.Decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (job.Consult)
                {
                    job.Decision.TrySetResult(new(false, "This consultation is read-only. Report the recommendation and checks instead."));
                }
                else if (role.PrefersGuides && !draft.NeedsHuman && draft.Files.Count > WorkforceRole.HeavyMaxFiles)
                {
                    // A heavy role changes at most a short edit itself. Refused at once, without a manager turn:
                    // the agent reports what the work needs, and the manager gives it to a junior from that report.
                    job.Decision.TrySetResult(new(false, WorkforceProtocol.HeavyEditRefusal(draft.Files.Count)));
                }
                else
                {
                    request = pending;
                    if (_tasks.TryGetValue(job.Id, out var status)) _tasks[job.Id] = status with { Waiting = draft.Action };
                    EnqueueLocked(new ClearanceItem(request));
                }
            }

            if (question is null)
            {
                // Whatever it held is free while it waits: an approval that was queued for those files may now start.
                job.Claims.Clear();
                GrantQueuedLocked();
            }

            attempt = job.Attempt;
        }

        try { attempt?.Cancel(); }
        catch (ObjectDisposedException) { }

        if (blocker is not null)
        {
            Raise(new WorkforceBlockedTask(role.Id, blocker.TaskId, blocker.Kind, blocker.Reason));
            Raise(new WorkforceAgentChanged(role.Id, WorkforceAgentState.Failed, "Blocked: " + blocker.Reason));
        }
        else if (request is not null)
        {
            Raise(new WorkforceClearanceRequested(role.Id, request.TaskId, request.Action, request.Files, request.Risk, request.NeedsHuman));
            Raise(new WorkforceAgentChanged(role.Id, WorkforceAgentState.Working, "Waiting for clearance: " + request.Action));
        }
        else if (question is not null)
        {
            Raise(new WorkforceQuestionAsked(role.Id, question.TaskId, question.Text));
            Raise(new WorkforceAgentChanged(role.Id, WorkforceAgentState.Working, "Asked the manager: " + TodoTitle(question.Text)));
        }

        RaiseTodos();
        UpdateBusy();
    }

    /// <summary>
    /// The provider reports that a turn cannot go on. For a task it blocks the task (it is reported once, when its turn ends, and
    /// nothing retries it). For the manager (task 0) the reason is announced to the human at once.
    /// </summary>
    private void OnAgentBlocked(WorkforceRole role, int taskId, string reason, string? mcpServer = null)
    {
        var kind = mcpServer is null ? "provider" : "auth";
        if (taskId == 0)
        {
            lock (_gate) _managerBlock = reason;
            Raise(new WorkforceNotice(reason));
            return;
        }

        lock (_gate)
        {
            if (!_jobs.TryGetValue(taskId, out var job) || job.Role.Id != role.Id || job.State != JobState.Running || job.Blocker is not null) return;
            job.Blocker = new(taskId, role.Id, kind, reason);
            MarkTodoBlockedLocked(job, reason);
            job.Claims.Clear();
            GrantQueuedLocked();
            EnqueueLocked(new BlockerItem(job.Blocker));
        }

        Raise(new WorkforceBlockedTask(role.Id, taskId, kind, reason) { McpServer = mcpServer });
        Raise(new WorkforceAgentChanged(role.Id, WorkforceAgentState.Failed, "Blocked: " + reason));
        RaiseTodos();
        UpdateBusy();
    }

    /// <summary>The job of the agent that is running now (an agent runs one task at a time), or null. Call with the gate held.</summary>
    private Job? RunningJobLocked(string roleId) =>
        _jobs.Values.FirstOrDefault(job => job.State == JobState.Running && job.Role.Id == roleId);

    /// <summary>Makes a task's clearance: its files are claimed and its agent goes on with the verdict. Call with the gate held.</summary>
    private static void GrantLocked(Job job, string text)
    {
        job.QueuedApproval = null;
        if (job.Clearance is { } request)
        {
            foreach (var scope in ScopesOf(request.Files)) job.Claims.Add(scope);
        }

        job.Decision?.TrySetResult(new(true, text));
    }

    /// <summary>Grants the approvals that waited for files other work held, once those files are free. Call with the gate held.</summary>
    private void GrantQueuedLocked()
    {
        foreach (var job in _jobs.Values.Where(j => j.QueuedApproval is not null).OrderBy(j => j.Id).ToArray())
        {
            var request = job.Clearance;
            if (request is null || ConflictLocked(job, request.Files) is not null) continue;
            GrantLocked(job, job.QueuedApproval ?? "");
            EnqueueLocked(new NoteItem($"The approval for task {job.Id} ({job.Role.Id}) now applies: its files are free, so it goes on."));
        }
    }

    /// <summary>The other task whose claimed files overlap these files, with the claim that overlaps; null when none. Call with the gate held.</summary>
    private (Job Job, string Claim)? ConflictLocked(Job asking, IReadOnlyList<string> files)
    {
        var scopes = ScopesOf(files);
        foreach (var other in _jobs.Values)
        {
            if (ReferenceEquals(other, asking) || other.Claims.Count == 0) continue;
            foreach (var scope in scopes)
            {
                foreach (var claim in other.Claims)
                {
                    if (Overlaps(scope, claim)) return (other, claim);
                }
            }
        }

        return null;
    }

    /// <summary>The scope a change that names no file claims: every file, so it waits for all other work and blocks it.</summary>
    private const string WholeCheckout = "*";

    /// <summary>The normalized scopes a clearance claims: its files, or the whole checkout when it names none.</summary>
    private static string[] ScopesOf(IReadOnlyList<string> files) =>
        files.Count == 0 ? [WholeCheckout] : files.Select(NormalizeScope).ToArray();

    /// <summary>A file, folder or resource as it is compared: forward slashes, lower case, no trailing slash.</summary>
    private static string NormalizeScope(string file) => file.Trim().Replace('\\', '/').TrimEnd('/').ToLowerInvariant();

    /// <summary>Two normalized scopes overlap when they are the same, one is a folder that holds the other, or either is the whole checkout.</summary>
    private static bool Overlaps(string scope, string claim) =>
        scope == WholeCheckout || claim == WholeCheckout || scope == claim ||
        scope.StartsWith(claim + "/", StringComparison.Ordinal) || claim.StartsWith(scope + "/", StringComparison.Ordinal);

    /// <summary>The todo a blocked task was given for is blocked, with the reason. Call with the gate held.</summary>
    private void MarkTodoBlockedLocked(Job job, string reason)
    {
        if (job.Todo is not { } id) return;
        var index = _todos.FindIndex(t => t.Id == id);
        if (index < 0) return;
        _todos[index] = _todos[index] with { State = WorkforceTodoState.Blocked, Note = TodoTitle(reason), UpdatedAt = _time.GetUtcNow() };
        TodosChangedLocked();
    }

    #endregion

    #region Busy and idle

    /// <summary>
    /// Raises <see cref="WorkforceBusyChanged"/> when the team starts or runs out of work, and returns the task that
    /// completes when it next runs out.
    /// </summary>
    private Task UpdateBusy()
    {
        bool busy, changed;
        TaskCompletionSource? done = null;
        List<Task> resets = [];
        Task idle;
        lock (_gate)
        {
            busy = !_disposed && (_pumping || _inbox.Count > 0 || _tasks.Count > 0);
            if (!busy && _busy && !_disposed && !_nudged &&
                _todos.Where(t => t.State is WorkforceTodoState.Pending or WorkforceTodoState.Doing).Select(t => t.Id).ToArray() is { Length: > 0 } stalled)
            {
                // The team would stop with work on the checklist that nobody holds: the manager is asked once, so nothing is left silently.
                _nudged = true;
                _inbox.Add(new NoteItem("The team has nothing running, but these todos are neither done nor blocked: " + string.Join(", ", stalled) +
                    ". For each one: delegate its next step, mark it done if it was validated or answered, or mark it blocked and tell the human what you need."));
                StartPumpLocked();
                busy = true;
            }

            changed = busy != _busy;
            _busy = busy;
            if (busy) _idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            else if (changed)
            {
                (done, _idle) = (_idle, null);
                _jobFiles.Clear();
                // Each specialist is held for its reset while the gate is held: work dispatched from now on takes the gate after
                // this, finds the agent busy and waits for the reset, so it starts on a fresh conversation and is never wiped
                // under. (Nothing runs now: the team is idle.)
                _resets.RemoveAll(reset => reset.IsCompleted);
                // One whose todo is still open (blocked on the human, say) keeps its conversation for the follow-up; its process
                // ends after a few idle minutes (CloseIdleAgents).
                foreach (var agent in _agents.Values.Where(a => !a.Role.IsManager && !HoldsOpenLocked(a.Role.Id)))
                {
                    if (StartResetLocked(agent, forget: true) is { } reset) resets.Add(reset);
                }
            }
            idle = _idle?.Task ?? Task.CompletedTask;
        }

        if (changed)
        {
            Raise(new WorkforceBusyChanged(busy));
            if (!busy) _ = SettleAsync(done, resets);
        }
        return idle;
    }

    /// <summary>The specialist's conversation has worked on a todo that is still open: it is kept for the follow-up.</summary>
    private bool HoldsOpenLocked(string roleId) =>
        _holding.TryGetValue(roleId, out var held) && held.Any(id => _todos.Any(t => t.Id == id && t.IsOpen));

    /// <summary>
    /// Ends a free specialist's CLI process, holding its agent meanwhile so a task given now waits and is never wiped under.
    /// <paramref name="forget"/> also drops its conversation, so its next task starts fresh; without it the conversation is
    /// resumed. Null when the agent is working (the end of its task decides) or already being reset. Call with the gate held.
    /// </summary>
    private Task? StartResetLocked(WorkforceAgent agent, bool forget)
    {
        var id = agent.Role.Id;
        if (_resetting.Contains(id))
        {
            // Still being reset: once more, forgetting, when that ends.
            if (forget) _resetAgain.Add(id);
            return null;
        }

        if (!_busyRoles.Add(id)) return null;
        _resetting.Add(id);
        _idleSince.Remove(id);
        if (forget) _holding.Remove(id);
        _resets.RemoveAll(reset => reset.IsCompleted);
        var task = Task.Run(() => ResetRoleAsync(agent, forget));
        _resets.Add(task);
        return task;
    }

    /// <summary>Resets one specialist while its agent is held; then frees it for the next task (or resets again if asked meanwhile).</summary>
    private async Task ResetRoleAsync(WorkforceAgent agent, bool forget)
    {
        var id = agent.Role.Id;
        var live = agent.IsLive;
        while (true)
        {
            try
            {
                if (forget) await agent.ResetAsync().ConfigureAwait(false);
                else await agent.ReleaseAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException) { }

            lock (_gate)
            {
                if (_resetAgain.Remove(id))
                {
                    forget = true;
                    _holding.Remove(id);
                    continue;
                }

                _resetting.Remove(id);
                _busyRoles.Remove(id);
                ScheduleLocked();
                // A task that was waiting for the reset has the agent now: it says what the agent is doing.
                if (_busyRoles.Contains(id)) live = false;
            }

            if (live) Raise(new WorkforceAgentChanged(id, WorkforceAgentState.Idle, forget ? "Idle · session closed" : "Idle · process closed, context kept"));
            RaiseTodos();
            return;
        }
    }

    /// <summary>
    /// Ends the CLI process of every specialist that has had nothing to do for <see cref="IdleClose"/>. One whose work is
    /// still open (a todo it worked on waits for testing or for the human) keeps its conversation and resumes it; the
    /// others start fresh. The clock calls it; it may be called any time.
    /// </summary>
    public void CloseIdleAgents()
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var agent in _agents.Values.Where(a => !a.Role.IsManager))
            {
                var id = agent.Role.Id;
                if (!_idleSince.TryGetValue(id, out var since) || now - since < IdleClose) continue;
                if (_busyRoles.Contains(id) || _queue.Any(job => job.Role.Id == id)) continue;
                StartResetLocked(agent, forget: !HoldsOpenLocked(id));
            }
        }
    }

    /// <summary>
    /// With nothing left to do the specialists' CLI processes end and their conversations are forgotten, so the next
    /// job starts fresh and carries no old context; the manager stays on for the human, with its conversation. Each agent
    /// was held for its reset when the team went idle, so a task given meanwhile waits for it.
    /// </summary>
    private async Task SettleAsync(TaskCompletionSource? done, IReadOnlyList<Task> resets)
    {
        try { await Task.WhenAll(resets); }
        catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException) { }
        done?.TrySetResult();
    }

    #endregion

    #region Todos

    /// <summary>The checklist as it stands, with who is working on each item.</summary>
    public IReadOnlyList<WorkforceTodo> Todos
    {
        get { lock (_gate) return TodosLocked(); }
    }

    private WorkforceTodo[] TodosLocked() =>
        [.. _todos.Select(todo => todo with
        {
            Work = [.. _tasks.Values.Where(t => t.Todo == todo.Id).Select(t => new WorkforceTodoWork(t.AgentId, t.TaskId, t.Running))],
        })];

    private static string TodoTitle(string text)
    {
        var line = text.Split('\n')[0].Trim();
        return line.Length > 120 ? line[..119] + "…" : line;
    }

    /// <summary>
    /// The todo a task was given for, now in progress; made from the brief's first line when the manager named one it never
    /// wrote. Returns its id. Call with the gate held.
    /// </summary>
    private string WorkOnTodoLocked(string id, string brief)
    {
        var now = _time.GetUtcNow();
        var index = _todos.FindIndex(t => t.Id == id);
        if (index < 0) _todos.Add(new(id, TodoTitle(brief), WorkforceTodoState.Doing, "", now, now));
        else if (_todos[index].State != WorkforceTodoState.Doing)
            _todos[index] = _todos[index] with { State = WorkforceTodoState.Doing, Note = "", UpdatedAt = now };
        return id;
    }

    /// <summary>Adds and changes the todos the manager wrote, in order. Closing one frees the agents that worked on it.</summary>
    private void ApplyTodos(WorkforceReply reply)
    {
        if (reply.Todos.Count == 0) return;
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            foreach (var draft in reply.Todos)
            {
                var state = WorkforceProtocol.TodoStateOf(draft.Status);
                var index = draft.Id is null ? -1 : _todos.FindIndex(t => t.Id == draft.Id);
                if (index < 0)
                {
                    var id = draft.Id;
                    while (id is null || _todos.Any(t => t.Id == id)) id = "t" + ++_nextTodo;
                    var title = draft.Title is { Length: > 0 } given ? given : draft.Text.Length > 0 ? draft.Text : id;
                    _todos.Add(new(id, TodoTitle(title), state ?? WorkforceTodoState.Pending, "", now, now));
                    continue;
                }

                var todo = _todos[index];
                // With a status the text says why (what it waits for, how it ended); alone it is a new title.
                _todos[index] = todo with
                {
                    Title = draft.Title is { Length: > 0 } retitled ? TodoTitle(retitled) : state is null && draft.Text.Length > 0 ? TodoTitle(draft.Text) : todo.Title,
                    State = state ?? (todo.IsOpen ? todo.State : WorkforceTodoState.Pending),
                    Note = state is null ? todo.Note : TodoTitle(draft.Text),
                    UpdatedAt = now,
                };
            }

            TodosChangedLocked();
        }

        RaiseTodos();
    }

    /// <summary>After todos closed or left the list: old closed ones drop off, and agents whose work is all closed start fresh. Call with the gate held.</summary>
    private void TodosChangedLocked()
    {
        foreach (var old in _todos.Where(t => !t.IsOpen).OrderByDescending(t => t.UpdatedAt).Skip(ClosedTodosKept).ToArray()) _todos.Remove(old);
        foreach (var agent in _agents.Values.Where(a => !a.Role.IsManager))
        {
            var id = agent.Role.Id;
            if (!_holding.TryGetValue(id, out var held) || held.Count == 0 || HoldsOpenLocked(id)) continue;
            // Free and with nothing waiting for it: its work is finished. (One that is working is looked at when its task ends.)
            if (!_queue.Any(job => job.Role.Id == id)) StartResetLocked(agent, forget: true);
        }
    }

    /// <summary>The human took a todo off the list. Work already given for it goes on; the manager is told. False when there is none with that id.</summary>
    public bool RemoveTodo(string id)
    {
        lock (_gate)
        {
            var index = _todos.FindIndex(t => t.Id == id);
            if (index < 0) return false;
            if (_todos[index].IsOpen) _notes.Add($"The human removed todo {id} (\"{_todos[index].Title}\") from the list: it is no longer wanted.");
            _todos.RemoveAt(index);
            TodosChangedLocked();
        }

        RaiseTodos();
        return true;
    }

    /// <summary>Takes every done or dropped todo off the list.</summary>
    public void ClearClosedTodos()
    {
        lock (_gate) _todos.RemoveAll(t => !t.IsOpen);
        RaiseTodos();
    }

    /// <summary>Tells the tab, and saves, when the checklist or who works on it differs from what was last shown. Raised in order.</summary>
    private void RaiseTodos()
    {
        lock (_todoGate)
        {
            WorkforceTodo[] now;
            lock (_gate)
            {
                if (_disposed) return;
                now = TodosLocked();
            }

            if (now.SequenceEqual(_shownTodos)) return;
            var saved = !now.Select(t => t with { Work = [] }).SequenceEqual(_shownTodos.Select(t => t with { Work = [] }));
            _shownTodos = now;
            if (saved && _todoStore is not null)
            {
                try
                {
                    _todoStore.SaveTodos(_projectPath, [.. now.Select(t => t with { Work = [] })]);
                }
                catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException)
                {
                    // It is still shown and kept while this tab is open.
                }
            }

            Raise(new WorkforceTodosChanged(now));
        }
    }

    #endregion

    #region Schedule

    private static int? ScheduleNumber(string id) =>
        id.Length > 1 && id[0] is 's' or 'S' && int.TryParse(id.AsSpan(1), out var number) ? number : null;

    /// <summary>Adds and cancels what the manager asked for. What it got wrong goes back to it at once.</summary>
    private void ApplySchedule(WorkforceReply reply)
    {
        if (reply.Schedules.Count == 0 && reply.Unschedules.Count == 0) return;
        var now = _time.GetUtcNow();
        var zone = _time.LocalTimeZone;
        var problems = new List<string>();
        var saved = new List<WorkforceScheduledTask>();
        var deleted = new List<string>();
        lock (_gate)
        {
            foreach (var id in reply.Unschedules)
            {
                if (_scheduled.Remove(id, out var task))
                {
                    deleted.Add(task.Id);
                    _notes.Add($"Scheduled task {task.Id} is cancelled.");
                }
                else problems.Add($"There is no scheduled task \"{id}\" to cancel.");
            }

            foreach (var draft in reply.Schedules)
            {
                var role = WorkforceRole.Find(draft.AgentId ?? WorkforceRole.ManagerId);
                if (role is null)
                {
                    problems.Add($"Not scheduled: there is no team member \"{draft.AgentId}\".");
                    continue;
                }

                TimeSpan? every = null;
                if (draft.Every is { Length: > 0 } everyText)
                {
                    every = WorkforceTime.ParseDuration(everyText);
                    if (every is null || every < WorkforceTime.MinimumEvery)
                    {
                        problems.Add($"Not scheduled: every=\"{everyText}\" is not an interval of {WorkforceTime.MinimumEvery.TotalMinutes:0} minutes or more.");
                        continue;
                    }
                }

                DateTimeOffset? due = draft.At is { Length: > 0 } at ? WorkforceTime.ParseAt(at, now, zone)
                    : draft.In is { Length: > 0 } delay ? now + WorkforceTime.ParseDuration(delay)
                    : every is { } first ? now + first : null;
                if (due is null)
                {
                    problems.Add(draft.At is { Length: > 0 } || draft.In is { Length: > 0 }
                        ? $"Not scheduled: could not read the time in at=\"{draft.At}\" in=\"{draft.In}\". Use at=\"YYYY-MM-DD HH:mm\" or in=\"2h\"."
                        : "Not scheduled: say when, with at=\"YYYY-MM-DD HH:mm\" or in=\"2h\".");
                    continue;
                }

                if (due < now - TimeSpan.FromMinutes(1))
                {
                    if (every is not { } step)
                    {
                        problems.Add($"Not scheduled: {WorkforceTime.Format(due.Value, zone)} is in the past (now is {WorkforceTime.Format(now, zone)}).");
                        continue;
                    }
                    while (due <= now) due += step;
                }

                var task = new WorkforceScheduledTask("s" + ++_nextSchedule, role.Id, draft.Task, due.Value, every, now);
                _scheduled[task.Id] = task;
                saved.Add(task);
                _notes.Add($"Scheduled task {task.Id} is set for {WorkforceTime.Format(task.Due, zone)}" +
                    (every is { } repeat ? ", " + WorkforceTime.Describe(repeat) : "") + ".");
            }
        }

        Persist(saved, deleted);
        if (saved.Count > 0 || deleted.Count > 0) Raise(new WorkforceScheduleChanged(Scheduled));
        if (problems.Count > 0)
        {
            Raise(new WorkforceNotice(string.Join('\n', problems)));
            Post(new NoteItem(string.Join(' ', problems) + " Correct it, and tell the human if you already said it was scheduled."));
        }
    }

    /// <summary>Cancels a scheduled task from the tab. False when there is none with that id.</summary>
    public bool CancelScheduled(string id)
    {
        lock (_gate)
        {
            if (!_scheduled.Remove(id, out var task)) return false;
            _notes.Add($"The human cancelled scheduled task {task.Id}.");
        }

        Persist([], [id]);
        Raise(new WorkforceScheduleChanged(Scheduled));
        return true;
    }

    /// <summary>Starts every scheduled task that is due. The clock calls it; it may be called any time.</summary>
    public void CheckSchedule()
    {
        if (Interlocked.Exchange(ref _checking, 1) == 1) return;
        try
        {
            var now = _time.GetUtcNow();
            var due = new List<WorkforceScheduledTask>();
            var saved = new List<WorkforceScheduledTask>();
            var deleted = new List<string>();
            CancellationToken ct;
            lock (_gate)
            {
                if (_disposed) return;
                ct = _cts.Token;
                foreach (var task in _scheduled.Values.Where(t => t.Due <= now).OrderBy(t => t.Due).ToArray())
                {
                    due.Add(task);
                    if (task.Every is { } every)
                    {
                        // Missed runs (Codale was closed) are not made up: it runs once now and keeps its rhythm.
                        var next = task.Due;
                        while (next <= now) next += every;
                        saved.Add(_scheduled[task.Id] = task with { Due = next });
                    }
                    else
                    {
                        _scheduled.Remove(task.Id);
                        deleted.Add(task.Id);
                    }
                }
            }

            if (due.Count == 0) return;
            Persist(saved, deleted);
            Raise(new WorkforceScheduleChanged(Scheduled));
            foreach (var task in due)
            {
                Raise(new WorkforceScheduleFired(task));
                if (task.AgentId == WorkforceRole.ManagerId)
                    Post(new ReminderItem(task));
                else
                    Dispatch([new(task.AgentId, $"(Scheduled task {task.Id}, due {WorkforceTime.Format(task.Due, _time.LocalTimeZone)})\n{task.Task}")], task.Id, ct);
            }
        }
        finally
        {
            Volatile.Write(ref _checking, 0);
        }
    }

    private void Persist(IReadOnlyList<WorkforceScheduledTask> saved, IReadOnlyList<string> deleted)
    {
        try
        {
            foreach (var task in saved) _schedule.SaveScheduled(_projectPath, task);
            foreach (var id in deleted) _schedule.DeleteScheduled(_projectPath, id);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException)
        {
            Raise(new WorkforceNotice("The schedule could not be saved: " + e.Message + " It still runs while this tab is open."));
        }
    }

    #endregion

    #region Memory

    /// <summary>How many notes are put in front of a task: this project's and the global ones together.</summary>
    private const int RecallLimit = 10;

    /// <summary>
    /// Reads the notes that relate to this task from the database, now: nothing is kept between turns. The manager's memory is the workspace's knowledge (its global notes from before
    /// still count); a specialist's is general knowledge only, so its workspace notes from before are left out.
    /// </summary>
    private IReadOnlyList<WorkforceMemoryNote> Recall(string agentId, string query)
    {
        try
        {
            if (agentId == WorkforceRole.ManagerId) return _memory.Recall(agentId, _projectPath, query, RecallLimit);
            // Asked for more, since the workspace notes it may still hold are dropped here.
            return [.. _memory.Recall(agentId, _projectPath, query, RecallLimit * 2).Where(n => n.Scope == WorkforceMemoryScope.Global).Take(RecallLimit)];
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException or TimeoutException or UnauthorizedAccessException)
        {
            // A memory that cannot be read must not stop the job: the agent works without it this turn.
            return [];
        }
    }

    private void Remember(WorkforceRole role, WorkforceReply reply)
    {
        // Where a note goes is the role's, not the note's: the manager keeps this workspace's knowledge, a specialist general lessons.
        var scope = role.IsManager ? WorkforceMemoryScope.Project : WorkforceMemoryScope.Global;
        foreach (var (title, text, _) in reply.Memories)
        {
            try
            {
                if (_memory.Save(role.MemoryId, title, text, _projectPath, scope) is { } saved) Raise(new WorkforceMemorySaved(role.Id, saved.Title, saved.Scope));
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException or TimeoutException)
            {
                // A lesson that could not be stored must not fail the job.
            }
        }
    }

    #endregion

    /// <summary>
    /// Stops everything running or queued, and forgets messages the manager has not read yet. The manager keeps its
    /// conversation, and scheduled tasks stay scheduled.
    /// </summary>
    public async Task StopAsync()
    {
        CancellationTokenSource stopped;
        Task[] work;
        bool anything;
        lock (_gate)
        {
            anything = _busy;
            stopped = _cts;
            _cts = new CancellationTokenSource();
            _inbox.Clear();
            _tasks.Clear();
            // The human stopped the team: the manager is not sent back to the checklist until they write again.
            _nudged = true;
            // Waiting jobs are removed without starting; running ones are cancelled with the token below and give the agent
            // back as each is torn down.
            foreach (var job in _queue)
            {
                job.State = JobState.Cancelled;
                job.Start.TrySetResult();
            }

            _queue.Clear();
            work = [_pump, .. _workers, .. _resets];
        }

        stopped.Cancel();
        try { await Task.WhenAll(work); }
        catch (OperationCanceledException) { }

        if (anything)
        {
            foreach (var agent in _agents.Values)
                Raise(new WorkforceAgentChanged(agent.Role.Id, WorkforceAgentState.Idle, agent.Role.IsManager ? "Stopped. Waiting for you" : "Stopped"));
        }

        RaiseTodos();
        await UpdateBusy();
        // Not disposed: a batch that was stopped may still read its token.
    }

    /// <summary>Each agent's CLI conversation, to save with the session so it continues after the tab or Codale closes.</summary>
    public IReadOnlyList<WorkforceSavedSession> SavedSessions() =>
        [.. _agents.Values.Where(agent => agent.Role.IsManager).Select(agent => agent.Saved).OfType<WorkforceSavedSession>()];

    /// <summary>Only the manager continues its conversation; specialists start fresh, so a saved specialist session is ignored.</summary>
    public void RestoreSessions(IEnumerable<WorkforceSavedSession> sessions)
    {
        foreach (var saved in sessions)
        {
            if (!IsBusy && _agents.TryGetValue(saved.AgentId, out var agent) && agent.Role.IsManager) agent.Restore(saved);
        }
    }

    public Task ReleaseAgentAsync(string agentId) =>
        !IsBusy && _agents.TryGetValue(agentId, out var agent) ? agent.ReleaseAsync() : Task.CompletedTask;

    /// <summary>Starts everyone over: no agent continues its earlier conversation. Memory and the schedule are kept.</summary>
    public async Task ResetAsync()
    {
        await StopAsync();
        _latestHumanMessageId = 0;
        lock (_gate)
        {
            _todos.Clear();
            _holding.Clear();
            _idleSince.Clear();
        }

        RaiseTodos();
        foreach (var agent in _agents.Values) await agent.ResetAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _clock.DisposeAsync();
        await StopAsync();
        lock (_gate) _disposed = true;
        foreach (var agent in _agents.Values) await agent.DisposeAsync();
        RemoveDrafts(_projectPath);
    }

    /// <summary>
    /// Removes the drafts folder earlier versions let the heavy roles write in the project, and .codale itself when that leaves it empty,
    /// so nothing the team wrote for itself is committed or shipped. Best effort: a file in use stays until the next time.
    /// </summary>
    internal static void RemoveDrafts(string projectPath)
    {
        try
        {
            var drafts = Path.Combine(projectPath, WorkforceRole.DraftsFolder.Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(drafts)) Directory.Delete(drafts, recursive: true);
            var codale = Path.GetDirectoryName(drafts)!;
            if (Directory.Exists(codale) && !Directory.EnumerateFileSystemEntries(codale).Any()) Directory.Delete(codale);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
