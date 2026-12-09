using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Codale.Agents.Workforce;
using Codale.Core.Agents;

namespace Codale.Agents.Tests;

public sealed class WorkforceOrchestratorTests
{
    [Fact]
    public void Reply_parsing_takes_delegations_and_memories_out_of_the_visible_text()
    {
        var reply = WorkforceProtocol.Parse(
            "I'll get this built.\n<delegate to=\"Junior\">Add the endpoint.</delegate>\n<delegate to='tester'>Test it.</delegate>\n" +
            "<memory title=\"Build\">Use dotnet build.</memory><memory>No title here, just a lesson.</memory>" +
            "<memory scope='global' title=\"Prefers tabs\">The human prefers tabs.</memory>");

        Assert.Equal("I'll get this built.", reply.Text);
        Assert.Equal([new("junior", "Add the endpoint."), new("tester", "Test it.")], reply.Delegations);
        Assert.Equal(new WorkforceMemoryDraft("Build", "Use dotnet build.", WorkforceMemoryScope.Project), reply.Memories[0]);
        Assert.Equal("No title here, just a lesson.", reply.Memories[1].Title);
        Assert.Equal(new WorkforceMemoryDraft("Prefers tabs", "The human prefers tabs.", WorkforceMemoryScope.Global), reply.Memories[2]);
    }

    [Fact]
    public async Task Manager_delegates_then_answers_once_the_reports_are_in()
    {
        var memory = new FakeMemory();
        memory.Save("junior", "House style", "Use file-scoped namespaces.", @"C:\work\old-project", WorkforceMemoryScope.Global);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") =>
                "On it.\n<delegate to=\"senior\">Plan it.</delegate><delegate to=\"junior\">Build it.</delegate><delegate to=\"tester\">Test it.</delegate><delegate to=\"nobody\">?</delegate>",
            "manager" => "All done and tested.",
            "junior" => "Result: built.\n<memory title=\"Build command\">dotnet build works here.</memory>",
            _ => "Result: " + role + " finished.",
        });
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, memory, @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        await team.SendAsync("Add a checkout endpoint");

        // The manager heard the human, then got every report in the order it delegated.
        var managerPrompts = factory.Prompts("manager");
        Assert.Equal(2, managerPrompts.Count);
        Assert.Contains("Add a checkout endpoint", managerPrompts[0]);
        Assert.Contains("<report from=\"senior\" status=\"done\">", managerPrompts[1]);
        Assert.Contains("<report from=\"junior\" status=\"done\">\nResult: built.", managerPrompts[1]);
        Assert.Contains("There is no team member \"nobody\"", managerPrompts[1]);
        Assert.DoesNotContain("<memory", managerPrompts[1]);

        // Only what the manager says to the human is shown, without the protocol blocks.
        Assert.Equal(["On it.", "All done and tested."], events.OfType<WorkforceManagerSaid>().Select(e => e.Text));
        Assert.Equal(3, events.OfType<WorkforceDelegated>().Count());
        Assert.Equal(3, events.OfType<WorkforceReported>().Count(e => !e.Failed));

        // Agents that change files never overlap: the tester starts after the junior has reported.
        var order = events.ToList();
        Assert.True(order.FindIndex(e => e is WorkforceReported { AgentId: "junior" }) < order.FindIndex(e => e is WorkforceDelegated { AgentId: "tester" }));

        // Each agent recalls its own memory and adds to it; nobody else's notes reach it.
        Assert.Contains("House style", factory.Prompts("junior")[0]);
        Assert.DoesNotContain("House style", factory.Prompts("tester")[0]);
        // A lesson with no scope is the project's: it stays with this workspace, not the agent's global memory.
        Assert.Contains(memory.List("junior", @"C:\work\shop"), note => note is { Title: "Build command", Project: "shop", Scope: WorkforceMemoryScope.Project });
        Assert.DoesNotContain(memory.List("junior"), note => note.Title == "Build command");

        // Specialists end with the job; the manager stays on for the human.
        Assert.All(factory.Sessions.Where(s => s.Role != "manager"), s => Assert.True(s.Disposed));
        Assert.False(factory.Sessions.Single(s => s.Role == "manager").Disposed);
        Assert.Contains(events.OfType<WorkforceAgentChanged>(), e => e is { AgentId: "manager", State: WorkforceAgentState.Idle });
    }

    [Fact]
    public async Task Tool_requests_are_answered_by_role_without_asking_anyone()
    {
        static JsonElement Input(string json) => JsonDocument.Parse(json).RootElement;
        var factory = new ScriptedFactory((role, prompt) => role == "manager" && prompt.Contains("[Message from the human]")
            ? "<delegate to=\"senior\">Review.</delegate><delegate to=\"junior\">Fix.</delegate>" : "ok")
        {
            Approvals = role => role switch
            {
                "senior" => [("Read", Input("""{"file_path":"C:\\work\\shop\\a.cs"}""")), ("Edit", Input("""{"file_path":"C:\\work\\shop\\a.cs"}"""))],
                "junior" => [("Edit", Input("""{"file_path":"C:\\work\\shop\\a.cs"}""")), ("AskUserQuestion", Input("""{"questions":[]}""")),
                    ("Edit", Input("""{"file_path":"C:\\elsewhere\\b.cs"}"""))],
                _ => [],
            },
        };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        await team.SendAsync("Fix the bug");

        var senior = factory.Sessions.Single(s => s.Role == "senior").Decisions;
        Assert.Equal([ApprovalBehavior.Allow, ApprovalBehavior.Deny], senior.Select(d => d.Behavior));
        var junior = factory.Sessions.Single(s => s.Role == "junior").Decisions;
        Assert.Equal([ApprovalBehavior.Allow, ApprovalBehavior.Deny, ApprovalBehavior.Deny], junior.Select(d => d.Behavior));
    }

    [Fact]
    public async Task A_failed_specialist_is_reported_to_the_manager_not_thrown()
    {
        var factory = new ScriptedFactory((role, prompt) => role == "manager"
            ? prompt.Contains("[Message from the human]") ? "<delegate to=\"database\">Count users.</delegate>" : "The database could not be reached."
            : null);
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        await team.SendAsync("How many users?");

        Assert.Contains("status=\"failed\"", factory.Prompts("manager")[1]);
        Assert.Contains(events.OfType<WorkforceReported>(), e => e is { AgentId: "database", Failed: true });
        Assert.Equal("The database could not be reached.", events.OfType<WorkforceManagerSaid>().Last().Text);
    }

    private static AgentSessionRequest Request(WorkforceRole role) => new() { CliId = "claude", WorkingDirectory = @"C:\work\shop" };

    private sealed class FakeMemory : IWorkforceMemory
    {
        private readonly List<(string? Path, WorkforceMemoryNote Note)> _notes = [];
        public IReadOnlyList<WorkforceMemoryNote> Recall(string agentId, string projectPath, string query, int limit) =>
            [.. List(agentId, projectPath).Concat(List(agentId)).Take(limit)];
        public WorkforceMemoryNote? Save(string agentId, string title, string text, string projectPath, WorkforceMemoryScope scope)
        {
            var note = new WorkforceMemoryNote(title, agentId, title, text, Path.GetFileName(projectPath), DateTimeOffset.Now) { Scope = scope };
            lock (_notes) _notes.Add((scope == WorkforceMemoryScope.Project ? projectPath : null, note));
            return note;
        }
        public IReadOnlyList<WorkforceMemoryNote> List(string agentId, string? projectPath = null)
        {
            lock (_notes) return [.. _notes.Where(n => n.Note.AgentId == agentId && n.Path == projectPath).Select(n => n.Note)];
        }
        public int Count(string agentId, string? projectPath = null) => List(agentId, projectPath).Count;
        public void Clear(string agentId, string? projectPath = null) { lock (_notes) _notes.RemoveAll(n => n.Note.AgentId == agentId && n.Path == projectPath); }
    }

    /// <summary>Sessions that answer each prompt from a script; a null answer fails the turn.</summary>
    private sealed class ScriptedFactory(Func<string, string, string?> reply) : IAgentSessionFactory
    {
        public ConcurrentBag<ScriptedSession> Sessions { get; } = [];
        public Func<string, (string Tool, JsonElement Input)[]> Approvals { get; init; } = _ => [];

        public IReadOnlyList<string> Prompts(string role) => Sessions.Where(s => s.Role == role).SelectMany(s => s.Prompts).ToArray();

        public IAgentSession Create(AgentSessionRequest request)
        {
            // The role is recognised by its instructions, the way the CLI would be told who it is.
            var instructions = request.SystemPromptAppend ?? "";
            var role = WorkforceRole.All.First(r => instructions.StartsWith(r.Instructions, StringComparison.Ordinal)).Id;
            Assert.Equal("manual", request.PermissionMode);
            var session = new ScriptedSession(role, reply, Approvals(role));
            Sessions.Add(session);
            return session;
        }
    }

    private sealed class ScriptedSession(string role, Func<string, string, string?> reply, (string Tool, JsonElement Input)[] approvals) : IAgentSession
    {
        private readonly Channel<AgentEvent> _events = Channel.CreateUnbounded<AgentEvent>();
        public string Role => role;
        public List<string> Prompts { get; } = [];
        public List<ApprovalDecision> Decisions { get; } = [];
        public bool Disposed { get; private set; }
        public string? SessionId => "session-" + role;
        public ChannelReader<AgentEvent> Events => _events.Reader;
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task SendAsync(UserTurn turn, CancellationToken ct = default)
        {
            Prompts.Add(turn.Text);
            for (var i = 0; i < approvals.Length; i++)
                _events.Writer.TryWrite(new ApprovalRequested { RequestId = i.ToString(), ToolName = approvals[i].Tool, Input = approvals[i].Input });
            if (reply(role, turn.Text) is { } text)
            {
                _events.Writer.TryWrite(new AssistantMessageCompleted { MessageId = "m", Model = "test", Text = text });
                _events.Writer.TryWrite(new TurnCompleted { Subtype = "success" });
            }
            else
            {
                _events.Writer.TryWrite(new TurnCompleted { Subtype = "error", Errors = ["connection refused"] });
            }
            return Task.CompletedTask;
        }

        public Task InterruptAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> TrySetPermissionModeAsync(string mode, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> TrySetModelEffortAsync(string? model, string? effort, CancellationToken ct = default) => Task.FromResult(true);
        public Task RespondToApprovalAsync(string requestId, ApprovalDecision decision, CancellationToken ct = default) { Decisions.Add(decision); return Task.CompletedTask; }
        public Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AgentModelInfo>>([]);
        public ValueTask DisposeAsync() { Disposed = true; _events.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }
}
