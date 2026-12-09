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

/// <summary>The manager handed a task to a specialist.</summary>
public sealed record WorkforceDelegated(string AgentId, string Task) : WorkforceEvent;

/// <summary>A specialist reported back to the manager.</summary>
public sealed record WorkforceReported(string AgentId, string Report, bool Failed) : WorkforceEvent;

public sealed record WorkforceMemorySaved(string AgentId, string Title, WorkforceMemoryScope Scope = WorkforceMemoryScope.Global) : WorkforceEvent;

/// <summary>An agent finished a turn: the tokens it used.</summary>
public sealed record WorkforceUsed(string AgentId, Codale.Core.Agents.UsageSnapshot Tokens) : WorkforceEvent;

/// <summary>The CLI reported how much of the agent's account quota is used.</summary>
public sealed record WorkforceQuotaChanged(string AgentId, Codale.Core.Agents.RateLimitSnapshot Limits) : WorkforceEvent;

/// <summary>Something went wrong outside any agent's own report.</summary>
public sealed record WorkforceNotice(string Text) : WorkforceEvent;

/// <summary>
/// Runs a job the way the team works: the human's message goes to the manager; the manager's
/// delegations start the specialists; their reports go back to the manager; and that repeats until
/// the manager answers the human without delegating. Agents that change files run one after another,
/// the rest side by side. Each agent recalls its own memory before a task and may add to it after.
/// </summary>
public sealed class WorkforceOrchestrator : IAsyncDisposable
{
    /// <summary>A job that still delegates after this many manager turns is stopped: it is going in circles.</summary>
    private const int MaxRounds = 16;

    private readonly IWorkforceMemory _memory;
    private readonly string _project;
    private readonly string _projectPath;
    private readonly Dictionary<string, WorkforceAgent> _agents = [with(StringComparer.Ordinal)];
    private CancellationTokenSource? _job;
    private Task? _running;

    public WorkforceOrchestrator(IAgentSessionFactory factory, IWorkforceMemory memory, string projectPath, IReadOnlyList<string> extraRoots,
        Func<WorkforceRole, AgentSessionRequest> requestFor)
    {
        _memory = memory;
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
    }

    public event Action<WorkforceEvent>? Event;

    public bool IsBusy => _running is { IsCompleted: false };

    private void Raise(WorkforceEvent item) => Event?.Invoke(item);

    /// <summary>Gives the human's message to the manager and runs the job to its end. Never throws.</summary>
    public Task SendAsync(string text)
    {
        if (IsBusy) throw new InvalidOperationException("The team is still working.");
        _job?.Dispose();
        _job = new CancellationTokenSource();
        return _running = Task.Run(() => RunJobAsync(text, _job.Token));
    }

    private async Task RunJobAsync(string human, CancellationToken ct)
    {
        var manager = _agents[WorkforceRole.ManagerId];
        try
        {
            var prompt = WorkforceProtocol.WithMemory(human, Recall(manager.Role.Id, human), "[Message from the human]");
            for (var round = 0; ; round++)
            {
                var turn = await manager.RunAsync(prompt, ct);
                var reply = WorkforceProtocol.Parse(turn.Text);
                Remember(manager.Role, reply);
                if (turn.Failed)
                {
                    Raise(new WorkforceAgentChanged(manager.Role.Id, WorkforceAgentState.Failed, turn.Error ?? "The manager's turn failed."));
                    Raise(new WorkforceNotice("The manager could not finish: " + (turn.Error ?? "unknown error") + " Check its CLI and account, then send your message again."));
                    return;
                }

                if (reply.Delegations.Count == 0)
                {
                    Raise(new WorkforceAgentChanged(manager.Role.Id, WorkforceAgentState.Idle, "Waiting for you"));
                    return;
                }

                if (round >= MaxRounds)
                {
                    Raise(new WorkforceNotice($"Stopped after {MaxRounds} rounds of delegation without a final answer. Tell the manager how to proceed."));
                    Raise(new WorkforceAgentChanged(manager.Role.Id, WorkforceAgentState.Idle, "Waiting for you"));
                    return;
                }

                Raise(new WorkforceAgentChanged(manager.Role.Id, WorkforceAgentState.Working, "Waiting for the team"));
                var reports = await RunDelegationsAsync(reply.Delegations, ct);
                prompt = WorkforceProtocol.ReportsMessage(reports);
            }
        }
        catch (OperationCanceledException)
        {
            foreach (var agent in _agents.Values)
                Raise(new WorkforceAgentChanged(agent.Role.Id, WorkforceAgentState.Idle, agent.Role.IsManager ? "Stopped. Waiting for you" : "Stopped"));
        }
        catch (Exception e)
        {
            Raise(new WorkforceNotice("The job stopped: " + e.Message));
            Raise(new WorkforceAgentChanged(manager.Role.Id, WorkforceAgentState.Failed, e.Message));
        }
        finally
        {
            // Specialists exist only while called; the manager stays on for the human.
            foreach (var agent in _agents.Values.Where(a => !a.Role.IsManager))
                await agent.ReleaseAsync();
        }
    }

    private async Task<IReadOnlyList<(WorkforceRole Role, WorkforceTurn Turn)>> RunDelegationsAsync(IReadOnlyList<WorkforceDelegation> delegations, CancellationToken ct)
    {
        var results = new (WorkforceRole Role, WorkforceTurn Turn)?[delegations.Count];

        // One lane for every agent that changes files (in the manager's order), and one per other agent.
        var lanes = delegations.Select((delegation, index) => (delegation, index, role: WorkforceRole.Find(delegation.AgentId)))
            .GroupBy(item => item.role is null or { IsManager: true } ? "?" + item.index : item.role.Writes ? "writes" : item.role.Id);

        await Task.WhenAll(lanes.Select(async lane =>
        {
            foreach (var (delegation, index, role) in lane)
            {
                ct.ThrowIfCancellationRequested();
                if (role is null or { IsManager: true })
                {
                    results[index] = (WorkforceRole.Manager, new("", true,
                        $"There is no team member \"{delegation.AgentId}\". Use one of: {string.Join(", ", WorkforceRole.Specialists.Select(r => r.Id))}."));
                    continue;
                }

                results[index] = (role, await RunSpecialistAsync(role, delegation.Task, ct));
            }
        }));

        return [.. results.Select(r => r!.Value)];
    }

    private async Task<WorkforceTurn> RunSpecialistAsync(WorkforceRole role, string task, CancellationToken ct)
    {
        Raise(new WorkforceDelegated(role.Id, task));
        Raise(new WorkforceAgentChanged(role.Id, WorkforceAgentState.Working, "Starting", task));
        var prompt = WorkforceProtocol.WithMemory(task, Recall(role.Id, task), "[Task from the Manager]");
        var turn = await _agents[role.Id].RunAsync(prompt, ct);
        var reply = WorkforceProtocol.Parse(turn.Text);
        Remember(role, reply);
        var report = new WorkforceTurn(reply.Text, turn.Failed, turn.Error);
        Raise(new WorkforceReported(role.Id, report.Text.Length > 0 ? report.Text : report.Error ?? "(no report)", report.Failed));
        Raise(new WorkforceAgentChanged(role.Id, report.Failed ? WorkforceAgentState.Failed : WorkforceAgentState.Done,
            report.Failed ? report.Error ?? "Failed" : "Reported to the manager"));
        return report;
    }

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

    /// <summary>Stops the running job; the manager keeps its conversation.</summary>
    public async Task StopAsync()
    {
        _job?.Cancel();
        if (_running is { } running)
        {
            try { await running; }
            catch (OperationCanceledException) { }
        }
    }

    /// <summary>An agent's CLI, account or model changed: its next turn starts with the new settings.</summary>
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

    /// <summary>Starts everyone over: no agent continues its earlier conversation. Memory is kept.</summary>
    public async Task ResetAsync()
    {
        await StopAsync();
        foreach (var agent in _agents.Values) await agent.ResetAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        foreach (var agent in _agents.Values) await agent.DisposeAsync();
        _job?.Dispose();
    }
}
