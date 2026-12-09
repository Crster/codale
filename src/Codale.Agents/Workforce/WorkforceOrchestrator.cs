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

/// <summary>Scheduled tasks were added, cancelled, or ran: every task still scheduled.</summary>
public sealed record WorkforceScheduleChanged(IReadOnlyList<WorkforceScheduledTask> Tasks) : WorkforceEvent;

/// <summary>A scheduled task came due and was started.</summary>
public sealed record WorkforceScheduleFired(WorkforceScheduledTask Task) : WorkforceEvent;

/// <summary>
/// Runs the team. The human may write at any time: messages wait in the manager's inbox with the team's
/// reports and due reminders, and the manager takes everything waiting in one turn. Tasks it delegates run
/// in the background, so the manager is free for the next message while they work. Agents that change
/// files share one queue and run one after another; every other agent has its own queue and runs side by
/// side. The reports for the tasks of one manager reply go back together once all of them are done.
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

    private const string WritersLane = "writes";

    private readonly IWorkforceMemory _memory;
    private readonly IWorkforceSchedule _schedule;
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
    private readonly Dictionary<string, Task> _lanes = [with(StringComparer.Ordinal)];
    private readonly SortedDictionary<int, WorkforceTaskStatus> _tasks = [];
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

    /// <summary>The tasks of one manager reply: their reports go back together.</summary>
    private sealed class Batch(int count, CancellationToken token)
    {
        public int Remaining = count;
        public readonly List<WorkforceTaskReport> Reports = [];
        public CancellationToken Token { get; } = token;
    }

    public WorkforceOrchestrator(IAgentSessionFactory factory, IWorkforceMemory memory, string projectPath, IReadOnlyList<string> extraRoots,
        Func<WorkforceRole, AgentSessionRequest> requestFor, IWorkforceSchedule? schedule = null, TimeProvider? time = null)
    {
        _memory = memory;
        _schedule = schedule ?? new InMemoryWorkforceSchedule();
        _time = time ?? TimeProvider.System;
        _projectPath = projectPath;
        _project = Path.GetFileName(projectPath.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : projectPath;
        foreach (var role in WorkforceRole.All)
        {
            var agent = new WorkforceAgent(role, factory, requestFor,
                role.IsManager ? WorkforceProtocol.ManagerInstructions(_project) : WorkforceProtocol.SpecialistInstructions(role, _project));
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

        // Tasks that came due while Codale was closed run soon after the tab opens.
        _clock = _time.CreateTimer(_ => CheckSchedule(), null, TimeSpan.FromSeconds(3), ClockTick);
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
        lock (_gate)
        {
            _roundsOnReports = human.Length > 0 || reminders.Length > 0 ? 0 : _roundsOnReports + 1;
            rounds = _roundsOnReports;
            status = [.. _tasks.Values];
            scheduled = [.. _scheduled.Values];
            foreach (var file in files)
            {
                if (!_jobFiles.Any(j => string.Equals(j.Path, file.Path, StringComparison.OrdinalIgnoreCase))) _jobFiles.Add(file);
            }
        }

        var body = WorkforceProtocol.ManagerMessage(human, reports, reminders, notes, status, scheduled, _time.GetUtcNow(), _time.LocalTimeZone);
        var query = string.Join('\n', human.Concat(reminders.Select(r => r.Task)));
        var prompt = query.Length > 0 ? WorkforceProtocol.WithMemory(body, Recall(manager.Role.Id, query), "") : body;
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

    private static string LaneOf(WorkforceRole role) => role.Writes ? WritersLane : role.Id;

    /// <summary>The next step of a lane: it starts when the one before has ended, whatever way it ended.</summary>
    private static Task Chain(Task previous, Func<Task> next) =>
        previous.ContinueWith(_ => next(), CancellationToken.None, TaskContinuationOptions.DenyChildAttach, TaskScheduler.Default).Unwrap();

    /// <summary>Queues each task on its agent's lane. They start at once unless their lane is busy.</summary>
    private void Dispatch(IReadOnlyList<WorkforceDelegation> delegations, string? scheduleId, CancellationToken ct)
    {
        var queued = new List<WorkforceQueued>();
        var batch = new Batch(delegations.Count, ct);
        lock (_gate)
        {
            if (ct.IsCancellationRequested || _disposed) return;
            foreach (var delegation in delegations)
            {
                var id = ++_nextTask;
                var role = WorkforceRole.Find(delegation.AgentId);
                if (role is null or { IsManager: true })
                {
                    AddReportLocked(batch, new(id, WorkforceRole.Manager, new("", true,
                        $"There is no team member \"{delegation.AgentId}\". Use one of: {string.Join(", ", WorkforceRole.Specialists.Select(r => r.Id))}.")));
                    continue;
                }

                // Spillover coding for a read-only role runs on that agent's own lane, beside the agents that change files.
                var writes = delegation.Writes && role.EditsWhenAsked;
                var lane = LaneOf(role);
                var previous = _lanes.GetValueOrDefault(lane) ?? Task.CompletedTask;
                if (!previous.IsCompleted) queued.Add(new WorkforceQueued(role.Id, id, delegation.Task));
                _tasks[id] = new(id, role.Id, delegation.Task, Running: false, writes);
                // The manager may set the junior's effort per task; every other role keeps its own.
                var effort = role.Id == "junior" ? delegation.Effort : null;
                _lanes[lane] = Chain(previous, () => RunTaskAsync(id, role, delegation.Task, batch, scheduleId, writes, effort));
            }
        }

        foreach (var item in queued) Raise(item);
        UpdateBusy();
    }

    private async Task RunTaskAsync(int id, WorkforceRole role, string task, Batch batch, string? scheduleId, bool writes, string? effort)
    {
        WorkforceTurn? turn = null;
        try
        {
            if (batch.Token.IsCancellationRequested) return;
            lock (_gate)
            {
                if (_tasks.TryGetValue(id, out var status)) _tasks[id] = status with { Running = true };
            }

            turn = await RunSpecialistAsync(role, task, id, batch.Token, writes, effort);
        }
        catch (OperationCanceledException)
        {
            // Stopped: no report.
        }
        catch (Exception e)
        {
            turn = new("", true, e.Message);
            Raise(new WorkforceReported(role.Id, e.Message, true));
            Raise(new WorkforceAgentChanged(role.Id, WorkforceAgentState.Failed, e.Message));
        }
        finally
        {
            lock (_gate)
            {
                // The report reaches the inbox before the task leaves the list, so the team never looks idle in between.
                if (turn is not null) AddReportLocked(batch, new(id, role, turn, scheduleId));
                _tasks.Remove(id);
            }

            UpdateBusy();
        }
    }

    private void AddReportLocked(Batch batch, WorkforceTaskReport report)
    {
        if (batch.Token.IsCancellationRequested) return;
        batch.Reports.Add(report);
        if (--batch.Remaining > 0) return;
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
        var prompt = WorkforceProtocol.WithMemory(task, Recall(role.Id, task), header);
        IReadOnlyList<TurnAttachment> files;
        lock (_gate) files = [.. _jobFiles];
        var turn = await _agents[role.Id].RunAsync(prompt, ct, files, writes, effort);
        var reply = WorkforceProtocol.Parse(turn.Text);
        Remember(role, reply);
        var report = new WorkforceTurn(reply.Text, turn.Failed, turn.Error);
        Raise(new WorkforceReported(role.Id, report.Text.Length > 0 ? report.Text : report.Error ?? "(no report)", report.Failed));
        Raise(new WorkforceAgentChanged(role.Id, report.Failed ? WorkforceAgentState.Failed : WorkforceAgentState.Done,
            report.Failed ? report.Error ?? "Failed" : "Reported to the manager"));
        return report;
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
        Task idle;
        lock (_gate)
        {
            busy = !_disposed && (_pumping || _inbox.Count > 0 || _tasks.Count > 0);
            changed = busy != _busy;
            _busy = busy;
            if (busy) _idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            else if (changed)
            {
                (done, _idle) = (_idle, null);
                _jobFiles.Clear();
            }
            idle = _idle?.Task ?? Task.CompletedTask;
        }

        if (changed)
        {
            Raise(new WorkforceBusyChanged(busy));
            if (!busy) _ = SettleAsync(done);
        }
        return idle;
    }

    /// <summary>
    /// With nothing left to do the specialists' CLI processes end; the manager stays on for the human. Each release
    /// runs on its agent's lane, so a task given meanwhile waits for it instead of losing its session.
    /// </summary>
    private async Task SettleAsync(TaskCompletionSource? done)
    {
        var releases = new List<Task>();
        lock (_gate)
        {
            foreach (var agent in _agents.Values.Where(a => !a.Role.IsManager))
            {
                var lane = LaneOf(agent.Role);
                var release = Chain(_lanes.GetValueOrDefault(lane) ?? Task.CompletedTask, agent.ReleaseAsync);
                _lanes[lane] = release;
                releases.Add(release);
            }
        }

        try { await Task.WhenAll(releases); }
        catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException) { }
        done?.TrySetResult();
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
                if (_memory.Save(role.Id, title, text, _projectPath, scope) is { } saved) Raise(new WorkforceMemorySaved(role.Id, saved.Title, saved.Scope));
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
            work = [_pump, .. _lanes.Values];
            _lanes.Clear();
        }

        stopped.Cancel();
        try { await Task.WhenAll(work); }
        catch (OperationCanceledException) { }

        if (anything)
        {
            foreach (var agent in _agents.Values)
                Raise(new WorkforceAgentChanged(agent.Role.Id, WorkforceAgentState.Idle, agent.Role.IsManager ? "Stopped. Waiting for you" : "Stopped"));
        }

        await UpdateBusy();
        // Not disposed: a batch that was stopped may still read its token.
    }

    /// <summary>Each agent's CLI conversation, to save with the session so it continues after the tab or Codale closes.</summary>
    public IReadOnlyList<WorkforceSavedSession> SavedSessions() => [.. _agents.Values.Select(agent => agent.Saved).OfType<WorkforceSavedSession>()];

    public void RestoreSessions(IEnumerable<WorkforceSavedSession> sessions)
    {
        foreach (var saved in sessions)
        {
            if (!IsBusy && _agents.TryGetValue(saved.AgentId, out var agent)) agent.Restore(saved);
        }
    }

    public Task ReleaseAgentAsync(string agentId) =>
        !IsBusy && _agents.TryGetValue(agentId, out var agent) ? agent.ReleaseAsync() : Task.CompletedTask;

    /// <summary>Starts everyone over: no agent continues its earlier conversation. Memory and the schedule are kept.</summary>
    public async Task ResetAsync()
    {
        await StopAsync();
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
