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

/// <summary>A specialist started a task the manager (or the schedule) handed it.</summary>
public sealed record WorkforceDelegated(string AgentId, string Task, int TaskId = 0) : WorkforceEvent;

/// <summary>
/// The manager took the human's waiting messages (by the ids they were sent with) into its turn, in the order sent.
/// </summary>
public sealed record WorkforceMessagesTaken(IReadOnlyList<long> Ids) : WorkforceEvent;

/// <summary>A task waits for its agent, or for another agent that changes files, to finish first.</summary>
public sealed record WorkforceQueued(string AgentId, int TaskId, string Task) : WorkforceEvent;

/// <summary>A specialist reported back to the manager.</summary>
public sealed record WorkforceReported(string AgentId, string Report, bool Failed) : WorkforceEvent;

public sealed record WorkforceMemorySaved(string AgentId, string Title, WorkforceMemoryScope Scope = WorkforceMemoryScope.Global) : WorkforceEvent;

/// <summary>An agent finished a turn: the tokens it used.</summary>
public sealed record WorkforceUsed(string AgentId, Codale.Core.Agents.UsageSnapshot Tokens) : WorkforceEvent;

/// <summary>The CLI reported how much of the agent's account quota is used.</summary>
public sealed record WorkforceQuotaChanged(string AgentId, Codale.Core.Agents.RateLimitSnapshot Limits) : WorkforceEvent;

/// <summary>Something went wrong outside any agent's own report.</summary>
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
/// Runs the team. The human may write at any time: messages wait in the manager's inbox with the team's
/// reports and due reminders, and the manager takes everything waiting in one turn. Tasks it delegates run
/// in the background, so the manager is free for the next message while they work. Agents that only edit
/// files (the juniors, the designer) work side by side; one that runs commands (the tester, devops, the
/// senior on a coding task) has the checkout to itself; one that only reads runs beside anyone. The reports
/// for the tasks of one manager reply go back together once all of them are done. What the human asked for
/// is kept as a checklist of todos the manager maintains. A specialist keeps its conversation while a todo it
/// worked on is open, starts fresh once that work is closed, and its CLI process ends after a few idle minutes.
/// Work set for later is kept in the schedule and started when it comes due. Each agent recalls its own
/// memory before a task and may add to it after.
/// </summary>
public sealed class WorkforceOrchestrator : IAsyncDisposable
{
    /// <summary>
    /// The manager may delegate this many times in a row on reports alone; then it is going in circles and the
    /// human is asked. A message from the human (or a reminder) starts the count again.
    /// </summary>
    private const int MaxRounds = 16;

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
    // hold their agent (a running task, or its reset after the team went idle), and whether an agent is changing the checkout.
    private readonly Dictionary<int, Job> _jobs = [];
    private readonly List<Job> _queue = [];
    private readonly HashSet<string> _busyRoles = [with(StringComparer.Ordinal)];
    private readonly HashSet<string> _resetAgain = [with(StringComparer.Ordinal)];
    private readonly List<Task> _workers = [];
    private readonly List<Task> _resets = [];
    private readonly HashSet<string> _resetting = [with(StringComparer.Ordinal)];
    private int _editorsRunning;
    private bool _exclusiveRunning;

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
    private readonly Dictionary<string, WorkforceScheduledTask> _scheduled = [with(StringComparer.OrdinalIgnoreCase)];
    private CancellationTokenSource _cts = new();
    private Task _pump = Task.CompletedTask;
    private bool _pumping;
    private bool _busy;
    private TaskCompletionSource? _idle;
    private int _nextTask;
    private int _nextSchedule;
    private int _roundsOnReports;
    private bool _disposed;

    private abstract record InboxItem;

    /// <summary>A message from the human. <paramref name="Id"/> is the sender's own, so it can follow or take back the message; 0 when untracked.</summary>
    private sealed record HumanItem(string Text, IReadOnlyList<TurnAttachment> Attachments, long Id = 0) : InboxItem;

    private sealed record ReportsItem(IReadOnlyList<WorkforceTaskReport> Reports) : InboxItem;

    private sealed record ReminderItem(WorkforceScheduledTask Task) : InboxItem;

    /// <summary>Something Codale must tell the manager that cannot wait for its next turn (a schedule it got wrong).</summary>
    private sealed record NoteItem(string Text) : InboxItem;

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

    /// <summary>How a task shares the checkout with the others.</summary>
    private enum Lane
    {
        /// <summary>Only reads: runs beside anyone.</summary>
        Reads,

        /// <summary>Edits files and runs nothing: runs beside other editors, never beside a task that runs commands.</summary>
        Edits,

        /// <summary>Builds, tests or runs commands: alone on the checkout, so nothing changes under it.</summary>
        Alone,
    }

    /// <summary>
    /// One task handed to an agent. <paramref name="lane"/> says who it may run beside.
    /// <paramref name="coding"/>: a coding task of a read-only role.
    /// </summary>
    private sealed class Job(int id, WorkforceRole role, string brief, Batch batch, string? scheduleId, bool coding, Lane lane, string? effort, bool early, string? todo)
    {
        public int Id { get; } = id;
        public WorkforceRole Role { get; } = role;
        public string Brief { get; } = brief;
        public Batch Batch { get; } = batch;
        public string? ScheduleId { get; } = scheduleId;
        public bool Coding { get; } = coding;
        public Lane Lane { get; } = lane;
        public string? Todo { get; } = todo;
        public string? Effort { get; } = effort;
        public bool Early { get; } = early;
        public JobState State;

        /// <summary>The manager asked to stop it: its outcome is reported on its own and says so.</summary>
        public bool Stopping;

        /// <summary>Stops this task alone: linked to the reply's token, so a global Stop reaches it too.</summary>
        public CancellationTokenSource Cts { get; } = CancellationTokenSource.CreateLinkedTokenSource(batch.Token);

        /// <summary>Completed when the scheduler lets it run, or when it is removed from the queue.</summary>
        public TaskCompletionSource Start { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public WorkforceOrchestrator(IAgentSessionFactory factory, IWorkforceMemory memory, string projectPath, IReadOnlyList<string> extraRoots,
        Func<WorkforceRole, AgentSessionRequest> requestFor, IWorkforceSchedule? schedule = null, TimeProvider? time = null, IWorkforceTodos? todos = null)
    {
        _memory = memory;
        _todoStore = todos;
        _schedule = schedule ?? new InMemoryWorkforceSchedule();
        _time = time ?? TimeProvider.System;
        _projectPath = projectPath;
        _project = Path.GetFileName(projectPath.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : projectPath;
        foreach (var role in WorkforceRole.All)
        {
            var agent = new WorkforceAgent(role, factory, requestFor,
                role.IsManager ? WorkforceProtocol.ManagerInstructions(_project, Overview(projectPath)) : WorkforceProtocol.SpecialistInstructions(role, _project));
            agent.SetRoots(projectPath, extraRoots);
            agent.Activity += detail => Raise(new WorkforceAgentChanged(role.Id, WorkforceAgentState.Working, detail));
            agent.Usage += tokens => Raise(new WorkforceUsed(role.Id, tokens));
            agent.Limits += limits => Raise(new WorkforceQuotaChanged(role.Id, limits));
            if (role.IsManager)
                agent.Message += text => { if (WorkforceProtocol.Visible(text) is { Length: > 0 } visible) Raise(new WorkforceManagerSaid(visible)); };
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

        UpdateBusy();
    }

    private async Task ManagerTurnAsync(InboxItem[] items, string[] notes, CancellationToken ct)
    {
        var manager = _agents[WorkforceRole.ManagerId];
        var human = items.OfType<HumanItem>().Select(h => h.Text).ToArray();
        var files = items.OfType<HumanItem>().SelectMany(h => h.Attachments).ToArray();
        var reports = items.OfType<ReportsItem>().SelectMany(r => r.Reports).ToArray();
        var reminders = items.OfType<ReminderItem>().Select(r => r.Task).ToArray();
        notes = [.. notes, .. items.OfType<NoteItem>().Select(n => n.Text)];

        int rounds;
        IReadOnlyList<WorkforceTaskStatus> status;
        IReadOnlyList<WorkforceScheduledTask> scheduled;
        IReadOnlyList<WorkforceTodo> todos;
        lock (_gate)
        {
            _roundsOnReports = human.Length > 0 || reminders.Length > 0 ? 0 : _roundsOnReports + 1;
            if (human.Length > 0) _nudged = false;
            rounds = _roundsOnReports;
            status = [.. _tasks.Values];
            scheduled = [.. _scheduled.Values];
            todos = [.. _todos];
            foreach (var file in files)
            {
                if (!_jobFiles.Any(j => string.Equals(j.Path, file.Path, StringComparison.OrdinalIgnoreCase))) _jobFiles.Add(file);
            }
        }

        var body = WorkforceProtocol.ManagerMessage(human, reports, reminders, notes, status, scheduled, _time.GetUtcNow(), _time.LocalTimeZone, todos);
        var query = string.Join('\n', human.Concat(reminders.Select(r => r.Task)));
        var prompt = query.Length > 0 ? WorkforceProtocol.WithMemory(body, Recall(manager.Role.MemoryId, query), "") : body;
        Raise(new WorkforceAgentChanged(manager.Role.Id, WorkforceAgentState.Working,
            human.Length > 1 ? $"Reading your {human.Length} messages" : human.Length == 1 ? "Reading your message"
            : reminders.Length > 0 ? "A scheduled task is due" : "Reading the team's reports"));

        try
        {
            var turn = await manager.RunAsync(prompt, ct, files);
            var reply = WorkforceProtocol.Parse(turn.Text);
            Remember(manager.Role, reply);
            if (turn.Failed)
            {
                Raise(new WorkforceAgentChanged(manager.Role.Id, WorkforceAgentState.Failed, turn.Error ?? "The manager's turn failed."));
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
                if (rounds > MaxRounds)
                    Raise(new WorkforceNotice($"The manager delegated {MaxRounds} times in a row without answering you, so its last tasks were not started. Tell it how to proceed."));
                else
                    Dispatch(reply.Delegations, null, ct);
            }

            int running;
            lock (_gate) running = _tasks.Count;
            Raise(running > 0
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
    /// Hands each task to the scheduler. A task whose agent is free and which the checkout allows starts at once; the rest wait
    /// (<see cref="ScheduleLocked"/> says in what order). The tasks of one reply report together unless marked early.
    /// </summary>
    private void Dispatch(IReadOnlyList<WorkforceDelegation> delegations, string? scheduleId, CancellationToken ct)
    {
        var queued = new List<WorkforceQueued>();
        lock (_gate)
        {
            if (ct.IsCancellationRequested || _disposed) return;
            var batch = new Batch(delegations.Count(d => !d.Early), ct);
            var added = new List<Job>();
            _workers.RemoveAll(worker => worker.IsCompleted);
            foreach (var delegation in delegations)
            {
                var id = ++_nextTask;
                var role = WorkforceRole.Find(delegation.AgentId);
                if (role is null or { IsManager: true })
                {
                    DeliverLocked(batch, new(id, WorkforceRole.Manager, new("", true,
                        $"There is no team member \"{delegation.AgentId}\". Use one of: {string.Join(", ", WorkforceRole.Specialists.Select(r => r.Id))}.")),
                        delegation.Early, counted: !delegation.Early);
                    continue;
                }

                // A read-only role may change files for a coding task. Whoever runs commands is alone on the checkout;
                // those who only edit share it; the rest only read.
                var coding = delegation.Writes && role.EditsWhenAsked;
                var lane = role.Runs || coding ? Lane.Alone : role.Writes ? Lane.Edits : Lane.Reads;
                var todo = delegation.Todo is { } named ? WorkOnTodoLocked(named, delegation.Task) : null;
                // The manager may set a junior's effort per task; every other role keeps its own.
                var job = new Job(id, role, delegation.Task, batch, scheduleId, coding, lane,
                    effort: role.PerTaskEffort ? delegation.Effort : null, delegation.Early, todo);
                _jobs[id] = job;
                _queue.Add(job);
                _tasks[id] = new(id, role.Id, delegation.Task, Running: false, coding) { Todo = todo };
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
    /// Starts every queued job that may start now, in the order the manager gave them. A job starts when
    /// - its agent is free (an agent has one conversation, so its own tasks run one after another, in order), and
    /// - the checkout allows it: a job that runs commands needs it alone (nobody editing, nobody else running), a job that
    ///   only edits needs nobody running commands, and a job that only reads always may.
    /// A job that waits to be alone holds back the editors queued after it, so it is not starved; editors queued before it go
    /// first, which is how a wave of edits ends before the tester looks at it. A job waiting only for its busy agent holds
    /// nothing back.
    /// </summary>
    private void ScheduleLocked()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var aloneWaits = false;
        foreach (var job in _queue.ToArray())
        {
            if (job.State != JobState.Queued) continue;
            // Behind an earlier task for the same agent, whether that one is running or still waiting.
            if (!seen.Add(job.Role.Id) || _busyRoles.Contains(job.Role.Id)) continue;
            if (job.Lane == Lane.Alone)
            {
                if (_exclusiveRunning || _editorsRunning > 0 || aloneWaits)
                {
                    aloneWaits = true;
                    continue;
                }

                _exclusiveRunning = true;
            }
            else if (job.Lane == Lane.Edits)
            {
                if (_exclusiveRunning || aloneWaits) continue;
                _editorsRunning++;
            }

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
            if (job.State == JobState.Cancelled)
            {
                // Removed from the queue: it never started, and its outcome is this one report.
                turn = new("", true, job.Stopping ? "Stopped by the manager before it started." : "Stopped before it started.");
                if (job.Stopping) Raise(new WorkforceReported(job.Role.Id, turn.Error!, true));
                return;
            }

            job.Cts.Token.ThrowIfCancellationRequested();
            RaiseTodos();
            turn = await RunSpecialistAsync(job.Role, job.Brief, job.Id, job.Cts.Token, job.Coding, job.Effort).ConfigureAwait(false);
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
                // The agent and the checkout are released only now, after the agent's process has been torn down.
                if (turn is not null) DeliverLocked(job.Batch, new(job.Id, job.Role, turn, job.ScheduleId), job.Early || job.Stopping, counted: !job.Early);
                _tasks.Remove(job.Id);
                _jobs.Remove(job.Id);
                _queue.Remove(job);
                if (job.State == JobState.Running)
                {
                    _busyRoles.Remove(job.Role.Id);
                    if (job.Lane == Lane.Alone) _exclusiveRunning = false;
                    else if (job.Lane == Lane.Edits) _editorsRunning--;
                    _idleSince[job.Role.Id] = _time.GetUtcNow();
                    // Its todo was closed while it worked and nothing else waits for it: that work is finished, so it starts fresh.
                    if (job.Todo is not null && !HoldsOpenLocked(job.Role.Id) && !_queue.Any(q => q.Role.Id == job.Role.Id))
                        StartResetLocked(_agents[job.Role.Id], forget: true);
                }

                ScheduleLocked();
            }

            job.Cts.Dispose();
            RaiseTodos();
            UpdateBusy();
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

    private async Task<WorkforceTurn> RunSpecialistAsync(WorkforceRole role, string task, int taskId, CancellationToken ct, bool writes, string? effort)
    {
        Raise(new WorkforceDelegated(role.Id, task, taskId));
        var (starting, header) = writes
            ? ("Starting a coding task", WorkforceProtocol.OverflowHeader)
            : ("Starting", "[Task from the Manager]");
        Raise(new WorkforceAgentChanged(role.Id, WorkforceAgentState.Working, starting, task));
        // A specialist sees only the few notes that really match its task, so old lessons do not crowd the brief.
        var notes = WorkforceProtocol.RelevantNotes(Recall(role.MemoryId, task), task, WorkforceProtocol.SpecialistMemoryNotes, WorkforceProtocol.SpecialistMemoryChars);
        var prompt = WorkforceProtocol.WithMemory(task, notes, header);
        IReadOnlyList<TurnAttachment> files;
        lock (_gate) files = [.. _jobFiles];
        var turn = await _agents[role.Id].RunAsync(prompt, ct, files, writes, effort, taskId);
        var reply = WorkforceProtocol.Parse(turn.Text);
        Remember(role, reply);
        var report = new WorkforceTurn(reply.Text, turn.Failed, turn.Error);
        Raise(new WorkforceReported(role.Id, report.Text.Length > 0 ? report.Text : report.Error ?? "(no report)", report.Failed));
        Raise(new WorkforceAgentChanged(role.Id, report.Failed ? WorkforceAgentState.Failed : WorkforceAgentState.Done,
            report.Failed ? report.Error ?? "Failed" : "Reported to the manager"));
        return report;
    }

    #endregion

    #region Controls

    /// <summary>
    /// Applies the manager's stop and steer requests. Each is checked against the status the manager was shown at the start of
    /// this turn (<paramref name="shown"/>), so it can only name a task it could see, with the agent that owned it, and against the
    /// task as it is now. Anything else is refused with one note back to the manager. Nothing is guessed from a partial match.
    /// </summary>
    private void ApplyControls(WorkforceReply reply, IReadOnlyList<WorkforceTaskStatus> shown)
    {
        foreach (var stop in reply.Stops) StopTask(stop, shown);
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

    /// <summary>Reads the notes that relate to this task from the database, now: nothing is kept between turns.</summary>
    private IReadOnlyList<WorkforceMemoryNote> Recall(string agentId, string query)
    {
        try
        {
            return _memory.Recall(agentId, _projectPath, query, RecallLimit);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException or TimeoutException or UnauthorizedAccessException)
        {
            // A memory that cannot be read must not stop the job: the agent works without it this turn.
            return [];
        }
    }

    private void Remember(WorkforceRole role, WorkforceReply reply)
    {
        foreach (var (title, text, scope) in reply.Memories)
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
            // and the checkout back as each is torn down.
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
    }
}
