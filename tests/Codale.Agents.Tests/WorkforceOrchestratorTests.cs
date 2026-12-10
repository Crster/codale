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
        memory.Save("junior", "House style", "Use file-scoped namespaces when you build.", @"C:\work\old-project", WorkforceMemoryScope.Global);
        memory.Save("junior", "Unrelated trivia", "Lunch is at noon.", @"C:\work\old-project", WorkforceMemoryScope.Global);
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
        Assert.Contains("<report task=\"1\" from=\"senior\" status=\"done\">", managerPrompts[1]);
        Assert.Contains("<report task=\"2\" from=\"junior\" status=\"done\">\nResult: built.", managerPrompts[1]);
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
        // Only notes that match the task reach a specialist.
        Assert.DoesNotContain("Unrelated trivia", factory.Prompts("junior")[0]);
        // A lesson with no scope is the project's: it stays with this workspace, not the agent's global memory.
        Assert.Contains(memory.List("junior", @"C:\work\shop"), note => note is { Title: "Build command", Project: "shop", Scope: WorkforceMemoryScope.Project });
        Assert.DoesNotContain(memory.List("junior"), note => note.Title == "Build command");

        // Specialists end with the job; the manager stays on for the human.
        Assert.All(factory.Sessions.Where(s => s.Role != "manager"), s => Assert.True(s.Disposed));
        Assert.False(factory.Sessions.Single(s => s.Role == "manager").Disposed);
        Assert.Contains(events.OfType<WorkforceAgentChanged>(), e => e is { AgentId: "manager", State: WorkforceAgentState.Idle });
    }

    [Fact]
    public async Task Saved_and_restored_sessions_keep_manager_context_and_ignore_legacy_specialist_ids()
    {
        var factory = new ScriptedFactory((role, prompt) => role == "manager" ? "Manager context retained." : "Specialist report.");
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        await team.SendAsync("Remember this decision");
        var manager = Assert.Single(team.SavedSessions());
        Assert.Equal("manager", manager.AgentId);

        var restoredFactory = new ScriptedFactory((_, _) => "Follow-up answered.");
        await using var restored = new WorkforceOrchestrator(restoredFactory, new FakeMemory(), @"C:\work\shop", [], Request);
        restored.RestoreSessions([manager, new("junior", "legacy-specialist-session", manager.Key)]);
        await restored.SendAsync("Continue with the decision");

        Assert.Contains("Remember this decision", Assert.Single(restoredFactory.Prompts("manager")));
        Assert.DoesNotContain(restoredFactory.Sessions, session => session.Role == "junior");
        Assert.Equal("manager", Assert.Single(restored.SavedSessions()).AgentId);
    }

    [Fact]
    public async Task Dispatch_during_idle_reset_waits_for_reset_and_starts_a_fresh_specialist_session()
    {
        var resetGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role == "manager"
            ? prompt.Contains("First request") ? "<delegate to=\"junior\">First task</delegate>" : "Second manager reply"
            : "Completed.") { ResetGate = resetGate.Task };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        await team.SendAsync("First request");
        await team.WhenIdleAsync();
        var oldSessions = factory.Sessions.Where(s => s.Role == "junior").ToArray();
        Assert.Single(oldSessions);

        var second = team.SendAsync("Second request");
        await Until(() => factory.Prompts("manager").Count == 2);
        await Task.Delay(40);
        Assert.Single(factory.Sessions.Where(s => s.Role == "junior"));
        resetGate.SetResult();
        await second;
        await team.WhenIdleAsync();

        Assert.Equal(2, factory.Sessions.Count(s => s.Role == "junior"));
        Assert.All(oldSessions, session => Assert.True(session.Disposed));
        Assert.Contains("First task", factory.Prompts("junior")[0]);
    }

    [Fact]
    public async Task Rejected_saved_resume_retries_with_a_fresh_session()
    {
        var factory = new ScriptedFactory((_, _) => "Done.");
        await using var first = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        await first.SendAsync("Seed saved manager context");
        var saved = Assert.Single(first.SavedSessions());

        var attempts = 0;
        var resumedFactory = new ScriptedFactory((role, _) => role == "manager" && Interlocked.Increment(ref attempts) == 1 ? null : "Recovered fresh.")
        { RejectResumeOnce = true };
        await using var resumed = new WorkforceOrchestrator(resumedFactory, new FakeMemory(), @"C:\work\shop", [], Request);
        resumed.RestoreSessions([saved]);
        await resumed.SendAsync("Continue after restart");

        var sessions = resumedFactory.Sessions.Where(s => s.Role == "manager").ToArray();
        Assert.Equal(2, sessions.Length);
        Assert.Null(sessions[0].Request.ResumeSessionId);
        Assert.Equal(saved.SessionId, sessions[1].Request.ResumeSessionId);
        Assert.Contains("Continue after restart", Assert.Single(sessions[1].Prompts));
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
    public async Task Tools_that_would_ask_run_only_for_the_roles_that_need_them()
    {
        static JsonElement Input(string json) => JsonDocument.Parse(json).RootElement;
        var empty = Input("{}");
        var factory = new ScriptedFactory((role, prompt) => role == "manager" && prompt.Contains("[Message from the human]")
            ? "<delegate to=\"tester\">Test it.</delegate><delegate to=\"junior\">Build it.</delegate><delegate to=\"senior\">Review it.</delegate>" : "ok")
        {
            Approvals = role => role switch
            {
                "tester" => [("mcp__computer-use__computer_type", empty), ("mcp__phone-use__phone_install", empty), ("mcp__phone-use__phone_shell", empty),
                    ("mcp__computer-use__computer_screenshot", empty)],
                "junior" => [("mcp__browser-use__browser_evaluate", empty), ("mcp__computer-use__computer_type", empty)],
                "senior" => [("mcp__browser-use__browser_evaluate", empty), ("mcp__browser-use__browser_screenshot", empty)],
                _ => [],
            },
        };
        AgentSessionRequest WithTools(WorkforceRole role) => Request(role) with
        {
            McpServers =
            [
                new() { Name = "browser-use", Command = "b", AutoApprove = true, AskTools = ["browser_upload", "browser_evaluate"] },
                new() { Name = "computer-use", Command = "c", AutoApprove = true, AskTools = ["computer_type", "computer_key"] },
                new() { Name = "phone-use", Command = "p", AutoApprove = true, AskTools = ["phone_install", "phone_shell"] },
            ],
        };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], WithTools);

        await team.SendAsync("Ship it");

        ApprovalBehavior[] Of(string role) => [.. factory.Sessions.Single(s => s.Role == role).Decisions.Select(d => d.Behavior)];
        // The tester drives the app and installs builds, but never gets a raw phone shell.
        Assert.Equal([ApprovalBehavior.Allow, ApprovalBehavior.Allow, ApprovalBehavior.Deny, ApprovalBehavior.Allow], Of("tester"));
        // The juniors and the senior have full access to the MCP tools, those that would ask in a chat included.
        Assert.Equal([ApprovalBehavior.Allow, ApprovalBehavior.Allow], Of("junior"));
        Assert.Equal([ApprovalBehavior.Allow, ApprovalBehavior.Allow], Of("senior"));
    }

    [Fact]
    public async Task Only_devops_runs_source_control_and_package_commands()
    {
        static JsonElement Input(string json) => JsonDocument.Parse(json).RootElement;
        var factory = new ScriptedFactory((role, prompt) => role == "manager" && prompt.Contains("[Message from the human]")
            ? "<delegate to=\"junior\">Fix.</delegate><delegate to=\"devops\">Commit.</delegate>" : "ok")
        {
            Approvals = role => role switch
            {
                "junior" => [("Bash", Input("""{"command":"dotnet build"}""")), ("Bash", Input("""{"command":"git commit -am fix"}""")),
                    ("Bash", Input("""{"command":"npm install left-pad"}""")), ("Bash", Input("""{"command":"npx prisma generate"}"""))],
                "devops" => [("Bash", Input("""{"command":"git commit -am fix"}"""))],
                _ => [],
            },
        };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        await team.SendAsync("Fix and commit");

        // The junior runs nothing at all: a build is the tester's, the rest is DevOps work.
        var junior = factory.Sessions.Single(s => s.Role == "junior").Decisions;
        Assert.Equal([ApprovalBehavior.Deny, ApprovalBehavior.Deny, ApprovalBehavior.Deny, ApprovalBehavior.Deny], junior.Select(d => d.Behavior));
        Assert.Equal([ApprovalBehavior.Allow], factory.Sessions.Single(s => s.Role == "devops").Decisions.Select(d => d.Behavior));
    }

    [Fact]
    public async Task The_senior_coding_task_waits_for_the_junior_instead_of_sharing_the_checkout_and_may_edit_only_then()
    {
        static JsonElement Input(string json) => JsonDocument.Parse(json).RootElement;
        var junior = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nBuild checkout") => "<delegate to=\"junior\">Build checkout.</delegate>",
            "manager" when prompt.Contains("[Message from the human]\nFix the footer") =>
                "<delegate to=\"senior\" writes=\"true\">Fix the footer in Footer.cs.</delegate><delegate to=\"senior\">Review the plan.</delegate>",
            "manager" => "Noted.",
            _ => "Result: " + role + " finished.",
        })
        {
            Hold = (role, _) => role == "junior" ? junior.Task : Task.CompletedTask,
            Approvals = role => role == "senior" ? [("Edit", Input("""{"file_path":"C:\\work\\shop\\Footer.cs"}"""))] : [],
        };
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        var first = team.SendAsync("Build checkout");
        await Until(() => factory.Prompts("junior").Count == 1);
        var second = team.SendAsync("Fix the footer");

        // A coding task changes the shared checkout, so it waits for the junior like any other writer: it does not start beside it.
        await Until(() => events.OfType<WorkforceQueued>().Any(e => e.AgentId == "senior"));
        Assert.Empty(factory.Prompts("senior"));
        junior.SetResult();
        await first;
        await second;
        var seniorPrompts = factory.Prompts("senior");
        Assert.StartsWith(WorkforceProtocol.OverflowHeader, seniorPrompts[0]);
        Assert.StartsWith("[Task from the Manager]", seniorPrompts[1]);

        // Only the coding task may edit files; the senior thinks hard on both, so nothing is switched.
        var session = factory.Sessions.Single(s => s.Role == "senior");
        Assert.Equal([ApprovalBehavior.Allow, ApprovalBehavior.Deny], session.Decisions.Select(d => d.Behavior));
        Assert.Equal("high", session.SpawnEffort);
        Assert.Empty(session.EffortSwitches);
        Assert.Equal("low", factory.Sessions.Single(s => s.Role == "junior").SpawnEffort);
    }

    [Fact]
    public async Task A_senior_task_that_only_reads_runs_beside_a_writer()
    {
        var junior = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nBuild checkout") => "<delegate to=\"junior\">Build checkout.</delegate>",
            "manager" when prompt.Contains("[Message from the human]\nReview") => "<delegate to=\"senior\">Review the plan.</delegate>",
            "manager" => "Noted.",
            _ => "Result: " + role + " finished.",
        })
        { Hold = (role, _) => role == "junior" ? junior.Task : Task.CompletedTask };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        var first = team.SendAsync("Build checkout");
        await Until(() => factory.Prompts("junior").Count == 1);
        var second = team.SendAsync("Review");

        // Its read-only limit is enforced by the approval policy, so it needs no turn at the checkout.
        await Until(() => factory.Prompts("manager").Any(p => p.Contains("from=\"senior\"")));
        Assert.False(first.IsCompleted);
        junior.SetResult();
        await first;
        await second;
    }

    [Fact]
    public async Task A_busy_role_does_not_hold_the_checkout_for_writers_behind_it()
    {
        // Two senior tasks: the coding one waits for the junior, so the designer, given after it, must not wait behind it.
        var junior = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var senior = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nStart") =>
                "<delegate to=\"senior\">Research.</delegate><delegate to=\"senior\" writes=\"true\">Fix Footer.cs.</delegate><delegate to=\"designer\">Tidy the card.</delegate>",
            "manager" => "Noted.",
            _ => "Result: " + role + " finished.",
        })
        { Hold = (role, prompt) => role == "senior" && prompt.Contains("Research") ? senior.Task : Task.CompletedTask };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        var job = team.SendAsync("Start");

        // The senior's second task waits for its first (one conversation), and does not reserve the checkout meanwhile.
        await Until(() => factory.Prompts("designer").Count == 1);
        Assert.Single(factory.Prompts("senior"));
        senior.SetResult();
        junior.SetResult();
        await job;
        Assert.Equal(2, factory.Prompts("senior").Count);
    }

    [Fact]
    public async Task The_manager_stops_a_queued_task_which_is_removed_without_starting_and_reported_once()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nBuild both") => "<delegate to=\"junior\">Build A.</delegate><delegate to=\"junior\">Build B.</delegate>",
            "manager" when prompt.Contains("[Message from the human]\nCancel B") => "<stop task=\"2\" to=\"junior\"/>Cancelled.",
            "manager" => "Noted.",
            _ => "Result: done.",
        })
        { Hold = (role, prompt) => role == "junior" && prompt.Contains("Build A") ? gate.Task : Task.CompletedTask };
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        _ = team.SendAsync("Build both");
        await Until(() => factory.Prompts("junior").Count == 1);
        await Until(() => events.OfType<WorkforceQueued>().Any(e => e.TaskId == 2));
        _ = team.SendAsync("Cancel B");

        // Its outcome comes back alone, while task 1 still runs.
        await Until(() => factory.Prompts("manager").Any(p => p.Contains("<report task=\"2\"") && p.Contains("Stopped by the manager before it started")));
        Assert.Single(factory.Prompts("junior"));

        gate.SetResult();
        await team.WhenIdleAsync();
        Assert.Single(factory.Prompts("junior"));
        Assert.Single(factory.Prompts("manager"), p => p.Contains("<report task=\"2\""));
        Assert.Single(factory.Prompts("manager"), p => p.Contains("<report task=\"1\""));
    }

    [Fact]
    public async Task The_manager_stops_a_running_task_without_stopping_its_siblings()
    {
        var never = new TaskCompletionSource();
        var senior = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nStart") => "<delegate to=\"junior\">Build A.</delegate><delegate to=\"senior\">Research B.</delegate>",
            "manager" when prompt.Contains("[Message from the human]\nStop junior") => "<stop task=\"1\" to=\"junior\"/>Stopping it.",
            "manager" => "Noted.",
            _ => "Result: " + role + " finished.",
        })
        { Hold = (role, _) => role == "junior" ? never.Task : role == "senior" ? senior.Task : Task.CompletedTask };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        _ = team.SendAsync("Start");
        await Until(() => factory.Prompts("junior").Count == 1 && factory.Prompts("senior").Count == 1);
        _ = team.SendAsync("Stop junior");

        await Until(() => factory.Prompts("manager").Any(p => p.Contains("<report task=\"1\"") && p.Contains("Stopped by the manager while it was working")));
        // The junior's process was torn down; the senior still works and has not reported.
        Assert.True(factory.Sessions.Single(s => s.Role == "junior").Disposed);
        Assert.True(team.IsBusy);
        Assert.DoesNotContain(factory.Prompts("manager"), p => p.Contains("from=\"senior\""));

        senior.SetResult();
        await team.WhenIdleAsync();
        Assert.Single(factory.Prompts("manager"), p => p.Contains("from=\"senior\""));
        Assert.Single(factory.Prompts("manager"), p => p.Contains("<report task=\"1\""));
    }

    [Fact]
    public async Task A_stop_or_steer_that_names_a_missing_task_or_the_wrong_agent_changes_nothing()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nBuild") => "<delegate to=\"junior\">Build A.</delegate>",
            "manager" when prompt.Contains("[Message from the human]\nMess up") =>
                "<stop task=\"9\" to=\"junior\"/><stop task=\"1\" to=\"tester\"/><stop task=\"1\"/><steer task=\"9\" to=\"junior\">Hello.</steer>",
            "manager" => "Noted.",
            _ => "Result: done.",
        })
        { Hold = (role, _) => role == "junior" ? gate.Task : Task.CompletedTask };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        _ = team.SendAsync("Build");
        await Until(() => factory.Prompts("junior").Count == 1);
        _ = team.SendAsync("Mess up");

        string Notes() => string.Join('\n', factory.Prompts("manager").Skip(2));
        await Until(() => Notes().Contains("say which agent owns task 1") && Notes().Contains("task 1 belongs to junior, not tester") && Notes().Contains("task 9 was not in the status"));
        var notes = Notes();
        Assert.Contains("task 9 was not in the status you were shown", notes);
        Assert.Contains("task 1 belongs to junior, not tester", notes);
        Assert.Contains("say which agent owns task 1", notes);
        // The junior was never touched.
        Assert.False(factory.Sessions.Single(s => s.Role == "junior").Disposed);
        Assert.Empty(factory.Sessions.Single(s => s.Role == "junior").Steers);

        gate.SetResult();
        await team.WhenIdleAsync();
        Assert.DoesNotContain(factory.Prompts("manager"), p => p.Contains("Stopped by the manager"));
    }

    [Theory]
    [InlineData(SteerOutcome.Delivered, "was delivered to junior")]
    [InlineData(SteerOutcome.Rejected, "was NOT delivered")]
    [InlineData(SteerOutcome.Unsupported, "cannot take a message while it works")]
    [InlineData(SteerOutcome.Ambiguous, "It will NOT be sent again")]
    public async Task A_steer_reaches_only_the_running_task_once_and_the_manager_is_told_the_outcome(SteerOutcome outcome, string expected)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nBuild") => "<delegate to=\"junior\">Build A.</delegate>",
            "manager" when prompt.Contains("[Message from the human]\nUse tabs") => "<steer task=\"1\" to=\"junior\">Use tabs.</steer>",
            "manager" => "Noted.",
            _ => "Result: done.",
        })
        { Hold = (role, _) => role == "junior" ? gate.Task : Task.CompletedTask, SteerResult = outcome };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        _ = team.SendAsync("Build");
        await Until(() => factory.Prompts("junior").Count == 1);
        _ = team.SendAsync("Use tabs");

        await Until(() => factory.Prompts("manager").Any(p => p.Contains(expected)));
        var junior = factory.Sessions.Single(s => s.Role == "junior");
        // Sent once to the junior's own session, with the turn id it had, and never again whatever the answer.
        var steer = Assert.Single(junior.Steers);
        Assert.Contains("Use tabs.", steer.Text);
        Assert.Equal("turn-1", steer.Expected);
        Assert.Single(factory.Prompts("manager"), p => p.Contains("Steer for task 1"));

        gate.SetResult();
        await team.WhenIdleAsync();
        Assert.Single(junior.Steers);
    }

    [Fact]
    public async Task An_early_report_comes_back_alone_and_the_rest_of_the_batch_reports_once()
    {
        var junior = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") =>
                "<delegate to=\"senior\" early=\"true\">Research A.</delegate><delegate to=\"junior\">Build B.</delegate><delegate to=\"tester\">Test C.</delegate>",
            "manager" => "Noted.",
            _ => "Result: " + role + " finished.",
        })
        { Hold = (role, _) => role == "junior" ? junior.Task : Task.CompletedTask };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        var job = team.SendAsync("Start");
        await Until(() => factory.Prompts("manager").Any(p => p.Contains("from=\"senior\"")));
        Assert.DoesNotContain(factory.Prompts("manager"), p => p.Contains("from=\"junior\""));

        junior.SetResult();
        await job;
        var reports = factory.Prompts("manager").Where(p => p.Contains("[Reports from your team]")).ToArray();
        Assert.Equal(2, reports.Length);
        Assert.Single(reports, p => p.Contains("from=\"senior\""));
        Assert.Single(reports, p => p.Contains("from=\"junior\"") && p.Contains("from=\"tester\"") && !p.Contains("from=\"senior\""));
    }

    [Fact]
    public void Stop_steer_and_early_are_read_from_the_managers_reply_and_removed_from_what_the_human_sees()
    {
        var reply = WorkforceProtocol.Parse(
            "Done. <stop task=\"7\" to=\"Junior\"/> <stop task=\"#8\"/> <stop task=\"x\"/> <steer task=\"3\" to=\"tester\">Run it again.</steer> " +
            "<delegate to=\"senior\" early=\"true\">Look.</delegate>");

        Assert.Equal([new WorkforceStop(7, "junior"), new WorkforceStop(8, null)], reply.Stops);
        Assert.Equal([new WorkforceSteer(3, "tester", "Run it again.")], reply.Steers);
        Assert.True(reply.Delegations.Single().Early);
        Assert.Equal("Done.", reply.Text.Trim());
    }

    [Fact]
    public async Task The_designer_implements_directly_on_medium_effort()
    {
        static JsonElement Input(string json) => JsonDocument.Parse(json).RootElement;
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nTidy the card") =>
                "<delegate to=\"designer\">Tidy the card in Card.xaml.</delegate>",
            "manager" => "Done.",
            _ => "Result: " + role + " finished.",
        })
        {
            Approvals = role => role == "designer" ? [("Edit", Input("""{"file_path":"C:\\work\\shop\\Card.xaml"}"""))] : [],
        };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        await team.SendAsync("Tidy the card");

        // One task, no planning step: it may edit at once, on medium effort.
        Assert.Single(factory.Prompts("designer"));
        var session = factory.Sessions.Single(s => s.Role == "designer");
        Assert.Equal([ApprovalBehavior.Allow], session.Decisions.Select(d => d.Behavior));
        Assert.Equal("medium", session.SpawnEffort);
        Assert.Empty(session.EffortSwitches);
    }

    [Fact]
    public async Task Senior_and_devops_are_grounded_in_live_web_search()
    {
        var factory = new ScriptedFactory((role, prompt) => role == "manager" && prompt.Contains("[Message from the human]")
            ? "<delegate to=\"senior\">Pick a queue library.</delegate><delegate to=\"devops\">Set up CI.</delegate><delegate to=\"junior\">Build it.</delegate>"
            : "Done.");
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        await team.SendAsync("Add a job queue");

        foreach (var role in new[] { "senior", "devops" })
        {
            var request = factory.Sessions.Single(s => s.Role == role).Request;
            Assert.Equal("live", request.CodexWebSearch);
            Assert.Contains("Search grounding:", request.SystemPromptAppend);
        }

        var junior = factory.Sessions.Single(s => s.Role == "junior").Request;
        Assert.Null(junior.CodexWebSearch);
        Assert.DoesNotContain("Search grounding:", junior.SystemPromptAppend);
    }

    [Fact]
    public void A_delegation_can_be_marked_as_a_coding_task()
    {
        var reply = WorkforceProtocol.Parse("<delegate to='senior' writes=\"true\">Fix it.</delegate><delegate writes=\"no\" to=\"junior\">Build it.</delegate>");
        Assert.Equal([new("senior", "Fix it.", Writes: true), new("junior", "Build it.")], reply.Delegations);
        Assert.Equal("", reply.Text);
    }

    [Fact]
    public void A_delegation_can_set_the_junior_effort_and_a_bad_value_keeps_the_default()
    {
        var reply = WorkforceProtocol.Parse(
            "<delegate to=\"junior\" effort=\"high\">Refactor.</delegate>" +
            "<delegate to=\"junior\" effort=\"max\">Unknown level.</delegate>" +
            "<delegate to=\"junior\" effort=' Medium '>Ordinary change.</delegate>" +
            "<delegate to=\"junior\">No level.</delegate>");
        Assert.Equal(
            [new("junior", "Refactor.", Effort: "high"), new("junior", "Unknown level."), new("junior", "Ordinary change.", Effort: "medium"), new("junior", "No level.")],
            reply.Delegations);
    }

    [Fact]
    public async Task The_junior_runs_each_task_at_the_effort_the_manager_set_and_back_to_its_default()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nBuild it") => "<delegate to=\"junior\" effort=\"high\">Build it.</delegate>",
            "manager" when prompt.Contains("[Message from the human]\nBuild again") => "<delegate to=\"junior\">Build again.</delegate>",
            "manager" => "Done.",
            _ => "Result: " + role + " finished.",
        });
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        await team.SendAsync("Build it");
        await team.SendAsync("Build again");

        // Once the team is idle the junior's CLI ends, so each job starts its own session: one at the manager's level and one at the default.
        // The factory keeps its sessions in a bag, so the levels are compared sorted.
        var levels = factory.Sessions.Where(s => s.Role == "junior").Select(s => s.SpawnEffort).Order().ToList();
        Assert.Equal(["high", "low"], levels);
    }

    [Fact]
    public async Task A_failed_specialist_is_reported_to_the_manager_not_thrown()
    {
        var factory = new ScriptedFactory((role, prompt) => role == "manager"
            ? prompt.Contains("[Message from the human]") ? "<delegate to=\"devops\">Count users.</delegate>" : "The database could not be reached."
            : null);
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        await team.SendAsync("How many users?");

        Assert.Contains("status=\"failed\"", factory.Prompts("manager")[1]);
        Assert.Contains(events.OfType<WorkforceReported>(), e => e is { AgentId: "devops", Failed: true });
        Assert.Equal("The database could not be reached.", events.OfType<WorkforceManagerSaid>().Last().Text);
    }

    [Fact]
    public async Task A_new_message_is_handled_while_the_team_works_and_runs_alongside()
    {
        var senior = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nPlan the billing rewrite") => "Senior is on it.<delegate to=\"senior\">Plan the billing rewrite.</delegate>",
            "manager" when prompt.Contains("[Message from the human]\nDraw a logo") => "Designer is on it.<delegate to=\"designer\">Draw a logo.</delegate>",
            "manager" => "Noted.",
            _ => "Result: " + role + " finished.",
        })
        { Hold = (role, _) => role == "senior" ? senior.Task : Task.CompletedTask };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        var first = team.SendAsync("Plan the billing rewrite");
        await Until(() => factory.Prompts("senior").Count == 1);
        Assert.True(team.IsBusy);
        var second = team.SendAsync("Draw a logo");

        // The manager takes the second message while the senior still works, and the designer reports first.
        await Until(() => factory.Prompts("manager").Any(p => p.Contains("from=\"designer\"")));
        var manager = factory.Prompts("manager");
        Assert.Contains("Draw a logo", manager[1]);
        Assert.Contains("task 1, senior, running", manager[1]);
        Assert.DoesNotContain(manager, p => p.Contains("from=\"senior\""));
        Assert.False(first.IsCompleted);

        senior.SetResult();
        await first;
        await second;
        Assert.Contains(factory.Prompts("manager"), p => p.Contains("<report task=\"1\" from=\"senior\" status=\"done\">"));
        Assert.False(team.IsBusy);
        Assert.Single(factory.Prompts("senior"));
        Assert.Single(factory.Prompts("designer"));
    }

    [Fact]
    public async Task A_waiting_message_can_be_taken_back_until_the_manager_reads_it()
    {
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((_, _) => "Noted.")
        { Hold = (role, prompt) => role == "manager" && prompt.Contains("First") ? busy.Task : Task.CompletedTask };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        var taken = new System.Collections.Concurrent.ConcurrentQueue<long>();
        team.Event += e => { if (e is WorkforceMessagesTaken t) foreach (var id in t.Ids) taken.Enqueue(id); };

        var done = team.SendAsync("First", id: 1);
        await Until(() => factory.Prompts("manager").Count == 1);
        _ = team.SendAsync("Second", id: 2);
        _ = team.SendAsync("Third", id: 3);

        // The manager is still on the first: the second can be taken back, the first no longer.
        Assert.True(team.Withdraw(2));
        Assert.False(team.Withdraw(1));
        busy.SetResult();
        await done;
        await team.WhenIdleAsync();

        Assert.Equal([1L, 3L], taken.ToArray());
        var prompts = factory.Prompts("manager");
        Assert.Equal(2, prompts.Count);
        Assert.Contains("Third", prompts[1]);
        Assert.DoesNotContain(prompts, p => p.Contains("Second"));
    }

    [Fact]
    public async Task Tasks_for_agents_that_change_files_queue_behind_each_other()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nFirst") => "<delegate to=\"junior\">Build A.</delegate>",
            "manager" when prompt.Contains("[Message from the human]\nSecond") => "<delegate to=\"devops\">Deploy B.</delegate>",
            "manager" => "Done.",
            _ => "Result: done.",
        })
        { Hold = (role, prompt) => role == "junior" && prompt.Contains("Build A") ? gate.Task : Task.CompletedTask };
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        _ = team.SendAsync("First");
        await Until(() => factory.Prompts("junior").Count == 1);
        _ = team.SendAsync("Second");

        // DevOps changes files too: it waits for the junior instead of running beside it.
        await Until(() => events.OfType<WorkforceQueued>().Any());
        Assert.Contains(events.OfType<WorkforceQueued>(), e => e is { AgentId: "devops", TaskId: 2 });
        Assert.Empty(factory.Prompts("devops"));

        gate.SetResult();
        await team.WhenIdleAsync();
        Assert.Single(factory.Prompts("devops"));
        var order = events.ToList();
        Assert.True(order.FindIndex(e => e is WorkforceReported { AgentId: "junior" }) < order.FindIndex(e => e is WorkforceDelegated { AgentId: "devops" }));
    }

    [Fact]
    public async Task Editors_work_side_by_side_and_the_tester_waits_for_the_wave_and_never_edits()
    {
        static JsonElement Input(string json) => JsonDocument.Parse(json).RootElement;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") =>
                "<delegate to=\"junior\">Edit A.cs.</delegate><delegate to=\"junior2\">Edit B.cs.</delegate><delegate to=\"designer\">Restyle C.xaml.</delegate><delegate to=\"tester\">Build and test.</delegate>",
            "manager" => "Done.",
            _ => "Result: done.",
        })
        {
            Hold = (role, _) => role is "junior" or "junior2" or "designer" ? gate.Task : Task.CompletedTask,
            Approvals = role => role switch
            {
                "tester" => [("Bash", Input("""{"command":"dotnet test"}""")), ("Edit", Input("""{"file_path":"C:\\work\\shop\\A.cs"}"""))],
                "junior2" => [("Edit", Input("""{"file_path":"C:\\work\\shop\\B.cs"}""")), ("Bash", Input("""{"command":"dotnet build"}""")),
                    ("Bash", Input("""{"command":"git status"}"""))],
                "manager" => [("Read", Input("""{"file_path":"C:\\work\\shop\\A.cs"}"""))],
                _ => [],
            },
        };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        var sent = team.SendAsync("Three changes");

        // All three editors hold their task at the same moment; the tester has not started.
        await Until(() => factory.Prompts("junior").Count == 1 && factory.Prompts("junior2").Count == 1 && factory.Prompts("designer").Count == 1);
        Assert.Empty(factory.Prompts("tester"));
        gate.SetResult();
        await sent;

        Assert.Single(factory.Prompts("tester"));
        ApprovalBehavior[] Of(string role) => [.. factory.Sessions.First(s => s.Role == role).Decisions.Select(d => d.Behavior)];
        // The tester runs and never edits; a junior edits, runs no build, and may still run a read-only command; the manager has no tools.
        Assert.Equal([ApprovalBehavior.Allow, ApprovalBehavior.Deny], Of("tester"));
        Assert.Equal([ApprovalBehavior.Allow, ApprovalBehavior.Deny, ApprovalBehavior.Allow], Of("junior2"));
        Assert.All(Of("manager"), behavior => Assert.Equal(ApprovalBehavior.Deny, behavior));
        // Both juniors read and add to one memory.
        Assert.Equal("junior", WorkforceRole.Find("junior2")!.MemoryId);
    }

    [Fact]
    public async Task Todos_are_tracked_and_an_agent_keeps_its_conversation_until_its_todo_is_closed()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nFix login") =>
                "On it.<todo id=\"Login-Bug\">Fix the login redirect</todo><todo>Write the docs</todo><delegate to=\"junior\" todo=\"login-bug\">Fix it.</delegate>",
            "manager" when prompt.Contains("from=\"junior\"") && !prompt.Contains("from=\"tester\"") && prompt.Contains("task=\"1\"") =>
                "<delegate to=\"tester\" todo=\"login-bug\">Test it.</delegate>",
            "manager" when prompt.Contains("from=\"tester\"") => "<delegate to=\"junior\" todo=\"login-bug\">Fix what the tester found.</delegate>",
            "manager" when prompt.Contains("task=\"3\"") => "Fixed.<todo id=\"login-bug\" status=\"done\"/><todo id=\"t1\" status=\"blocked\">Needs the outline from the human</todo>",
            "manager" => "Noted.",
            _ => "Result: done.",
        });
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        await team.SendAsync("Fix login");

        // The human never sees the blocks, and the list ends with one done and one waiting for them.
        Assert.Equal(["On it.", "Fixed."], events.OfType<WorkforceManagerSaid>().Select(e => e.Text));
        Assert.Equal(
            [("login-bug", "Fix the login redirect", WorkforceTodoState.Done, ""), ("t1", "Write the docs", WorkforceTodoState.Blocked, "Needs the outline from the human")],
            team.Todos.Select(t => (t.Id, t.Title, t.State, t.Note)));
        // While the junior worked the todo said so.
        Assert.Contains(events.OfType<WorkforceTodosChanged>(), e => e.Todos.Any(t => t is { Id: "login-bug", State: WorkforceTodoState.Doing } &&
            t.Work.Any(w => w is { AgentId: "junior", Running: true })));
        // The manager is shown the open todos with its status.
        Assert.Contains("- login-bug [doing] Fix the login redirect", factory.Prompts("manager")[1]);
        Assert.Contains("- t1 [pending] Write the docs: NOBODY IS WORKING ON IT", factory.Prompts("manager")[1]);
        // The fix after testing went to the same junior conversation: one session took both briefs.
        var junior = Assert.Single(factory.Sessions, s => s.Role == "junior");
        Assert.Equal(2, junior.Prompts.Count);
        Assert.True(junior.Disposed);
    }

    [Fact]
    public async Task The_manager_is_asked_once_about_todos_nobody_is_working_on()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") => "Noted.<todo id=\"a\">Do A</todo>",
            "manager" when prompt.Contains("neither done nor blocked: a") => "Still thinking.",
            _ => "ok",
        });
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        await team.SendAsync("Do A");

        // Asked once, not in a loop; the human can take the item off, and the manager is told with the next message.
        Assert.Equal(2, factory.Prompts("manager").Count);
        Assert.True(team.RemoveTodo("a"));
        Assert.Empty(team.Todos);
        await team.SendAsync("Next");
        Assert.Contains("The human removed todo a", factory.Prompts("manager")[2]);
    }

    [Fact]
    public async Task An_idle_specialist_is_closed_after_three_minutes_and_keeps_its_context_only_while_its_todo_is_open()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nStart") =>
                "<todo id=\"a\">A</todo><delegate to=\"junior\" todo=\"a\" early=\"true\">Edit A.</delegate><delegate to=\"senior\">Research for a long time.</delegate>",
            "manager" when prompt.Contains("[Message from the human]\nAgain") => "<delegate to=\"junior\" todo=\"a\">Edit A again.</delegate>",
            "manager" => "Waiting.",
            _ => "Result: done.",
        })
        { Hold = (role, _) => role == "senior" ? gate.Task : Task.CompletedTask };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request, time: clock);

        _ = team.SendAsync("Start");
        await Until(() => factory.Prompts("manager").Count == 2);
        var first = Assert.Single(factory.Sessions, s => s.Role == "junior");

        // Not yet: it only just finished.
        clock.Now += TimeSpan.FromMinutes(1);
        team.CloseIdleAgents();
        await Task.Delay(30);
        Assert.False(first.Disposed);

        // Three idle minutes: the process ends, but todo "a" is open, so the conversation is resumed for the follow-up.
        clock.Now += WorkforceOrchestrator.IdleClose;
        team.CloseIdleAgents();
        await Until(() => first.Disposed);
        _ = team.SendAsync("Again");
        await Until(() => factory.Sessions.Count(s => s.Role == "junior") == 2);
        Assert.NotNull(factory.Sessions.Single(s => s.Role == "junior" && !ReferenceEquals(s, first)).Request.ResumeSessionId);

        gate.SetResult();
        await team.WhenIdleAsync();
    }

    [Fact]
    public async Task Stop_drops_running_and_queued_work_and_the_next_message_still_gets_through()
    {
        var never = new TaskCompletionSource();
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nBuild") => "<delegate to=\"junior\">Build A.</delegate><delegate to=\"tester\">Test A.</delegate>",
            "manager" when prompt.Contains("[Message from the human]") => "Hello.",
            "manager" => "Reported.",
            _ => "Done.",
        })
        { Hold = (role, _) => role == "junior" ? never.Task : Task.CompletedTask };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        var job = team.SendAsync("Build it");
        await Until(() => factory.Prompts("junior").Count == 1);
        await team.StopAsync();
        await job;

        Assert.False(team.IsBusy);
        Assert.Empty(factory.Prompts("tester"));
        await team.SendAsync("Hi");
        Assert.Equal(2, factory.Prompts("manager").Count);
        Assert.Contains("No task is running or queued.", factory.Prompts("manager")[1]);
    }

    [Fact]
    public async Task Scheduled_work_runs_when_it_is_due_and_reminders_come_back_to_the_manager()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero));
        var schedule = new InMemoryWorkforceSchedule();
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nDeploy tonight") =>
                "Scheduled.<schedule to=\"devops\" at=\"2026-12-09 12:00\">Deploy the release.</schedule><schedule in=\"30m\">Check the deploy plan.</schedule>",
            "manager" => "Ok.",
            _ => "Deployed.",
        });
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request, schedule, clock);
        team.Event += events.Enqueue;

        await team.SendAsync("Deploy tonight");

        Assert.Equal(["Scheduled."], events.OfType<WorkforceManagerSaid>().Select(e => e.Text));
        Assert.Collection(team.Scheduled,
            reminder => Assert.Equal(("s2", "manager", clock.Now.AddMinutes(30)), (reminder.Id, reminder.AgentId, reminder.Due)),
            deploy => Assert.Equal(("s1", "devops", clock.Now.AddHours(2)), (deploy.Id, deploy.AgentId, deploy.Due)));
        Assert.Equal(2, schedule.LoadSchedule(@"C:\work\shop").Count);

        // Not due yet: nothing happens.
        team.CheckSchedule();
        Assert.False(team.IsBusy);

        clock.Now = clock.Now.AddMinutes(31);
        team.CheckSchedule();
        await team.WhenIdleAsync();
        var reminderPrompt = factory.Prompts("manager")[1];
        Assert.Contains("[Scheduled reminder s2", reminderPrompt);
        Assert.Contains("Check the deploy plan.", reminderPrompt);
        Assert.Contains("[Codale] Scheduled task s1 is set for 2026-12-09 12:00", reminderPrompt);
        Assert.Contains("- s1, devops, 2026-12-09 12:00", reminderPrompt);
        Assert.Empty(factory.Prompts("devops"));

        clock.Now = clock.Now.AddHours(2);
        team.CheckSchedule();
        await team.WhenIdleAsync();
        Assert.Contains("Deploy the release.", Assert.Single(factory.Prompts("devops")));
        Assert.Contains("from=\"devops\" status=\"done\" scheduled=\"s1\"", factory.Prompts("manager")[2]);
        Assert.Empty(team.Scheduled);
        Assert.Empty(schedule.LoadSchedule(@"C:\work\shop"));
        Assert.Equal(2, events.OfType<WorkforceScheduleFired>().Count());
    }

    [Fact]
    public async Task Repeating_tasks_keep_their_rhythm_and_can_be_cancelled()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero));
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nTest daily") => "Every day at 9.<schedule to=\"tester\" at=\"09:00\" every=\"1d\">Run the tests.</schedule>",
            "manager" when prompt.Contains("[Message from the human]\nStop that") => "Done.<unschedule id=\"s1\"/>",
            "manager" => "Ok.",
            _ => "All green.",
        });
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request, null, clock);

        await team.SendAsync("Test daily");
        Assert.Equal(clock.Now.AddHours(1), Assert.Single(team.Scheduled).Due);

        // Three days pass with Codale closed: it runs once, then keeps to 09:00.
        clock.Now = clock.Now.AddDays(3);
        team.CheckSchedule();
        await team.WhenIdleAsync();
        Assert.Single(factory.Prompts("tester"));
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero), Assert.Single(team.Scheduled).Due);

        await team.SendAsync("Stop that");
        Assert.Empty(team.Scheduled);
    }

    [Fact]
    public async Task A_schedule_the_manager_got_wrong_goes_back_to_it()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero));
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") => "Scheduled.<schedule to=\"devops\" at=\"2026-12-01 09:00\">Deploy.</schedule><schedule to=\"nobody\" in=\"1h\">X</schedule>",
            "manager" => "Sorry, that time has passed.",
            _ => "Done.",
        });
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request, null, clock);
        team.Event += events.Enqueue;

        await team.SendAsync("Deploy last week");

        Assert.Empty(team.Scheduled);
        var correction = factory.Prompts("manager")[1];
        Assert.Contains("[Codale] Not scheduled: 2026-12-01 09:00 (Tue) is in the past", correction);
        Assert.Contains("there is no team member \"nobody\"", correction);
        Assert.Contains(events.OfType<WorkforceNotice>(), n => n.Text.Contains("in the past"));
        Assert.Equal(2, factory.Prompts("manager").Count);
    }

    [Theory]
    [InlineData("30m", 30)]
    [InlineData("2h", 120)]
    [InlineData("1d 4h", 1680)]
    [InlineData("1w", 10080)]
    [InlineData("90 minutes", 90)]
    [InlineData("daily", 1440)]
    [InlineData("01:30:00", 90)]
    public void Durations_are_read_in_the_forms_the_manager_writes(string text, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), WorkforceTime.ParseDuration(text));

    [Theory]
    [InlineData("")]
    [InlineData("soon")]
    [InlineData("0m")]
    public void Durations_that_mean_nothing_are_refused(string text) => Assert.Null(WorkforceTime.ParseDuration(text));

    [Fact]
    public void Times_are_local_and_a_bare_clock_time_is_the_next_one()
    {
        var now = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2026, 12, 24, 18, 0, 0, TimeSpan.Zero), WorkforceTime.ParseAt("2026-12-24 18:00", now, TimeZoneInfo.Utc));
        Assert.Equal(new DateTimeOffset(2026, 12, 9, 17, 30, 0, TimeSpan.Zero), WorkforceTime.ParseAt("17:30", now, TimeZoneInfo.Utc));
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero), WorkforceTime.ParseAt("09:00", now, TimeZoneInfo.Utc));
        Assert.Equal(new DateTimeOffset(2026, 12, 24, 18, 0, 0, TimeSpan.FromHours(8)), WorkforceTime.ParseAt("2026-12-24T18:00:00+08:00", now, TimeZoneInfo.Utc));
        Assert.Null(WorkforceTime.ParseAt("whenever", now, TimeZoneInfo.Utc));
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The condition was never met.");
            await Task.Delay(10);
        }
    }

    /// <summary>A clock the test moves by hand, in UTC, whose timers never fire: the test checks the schedule itself.</summary>
    private sealed class FakeClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new Still();

        private sealed class Still : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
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
        public Task? ResetGate { get; init; }
        public bool RejectResumeOnce { get; init; }
        private int _resumeRejected;
        public Func<string, (string Tool, JsonElement Input)[]> Approvals { get; init; } = _ => [];

        /// <summary>Holds a turn until the task it returns completes: (role, prompt).</summary>
        public Func<string, string, Task>? Hold { get; init; }

        /// <summary>What every session answers to a steer.</summary>
        public SteerOutcome SteerResult { get; init; } = SteerOutcome.Delivered;

        public IReadOnlyList<string> Prompts(string role) => Sessions.Where(s => s.Role == role).SelectMany(s => { lock (s.Prompts) return s.Prompts.ToArray(); }).ToArray();

        public IAgentSession Create(AgentSessionRequest request)
        {
            // The role is recognised by its instructions, the way the CLI would be told who it is.
            var instructions = request.SystemPromptAppend ?? "";
            var role = WorkforceRole.All.First(r => instructions.StartsWith(r.Instructions, StringComparison.Ordinal)).Id;
            Assert.Equal("manual", request.PermissionMode);
            var session = new ScriptedSession(role, reply, Approvals(role)) { Hold = Hold, ResetGate = ResetGate,
                RejectResume = request.ResumeSessionId is not null && RejectResumeOnce && Interlocked.Exchange(ref _resumeRejected, 1) == 0,
                SpawnEffort = request.Effort, Request = request, SteerResult = SteerResult };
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
        public async Task StartAsync(CancellationToken ct = default)
        {
            if (ResetGate is not null && Request.ResumeSessionId is null && role != "manager") await ResetGate.WaitAsync(ct);
        }

        public Func<string, string, Task>? Hold { get; init; }
        public Task? ResetGate { get; init; }
        private bool _rejectResume;
        public bool RejectResume { get => _rejectResume; init => _rejectResume = value; }

        /// <summary>The effort the session was started with, then each one it was switched to.</summary>
        public string? SpawnEffort { get; init; }
        public AgentSessionRequest Request { get; init; } = null!;
        public List<string?> EffortSwitches { get; } = [];

        public Task SendAsync(UserTurn turn, CancellationToken ct = default)
        {
            lock (Prompts) Prompts.Add(turn.Text);
            if (_rejectResume)
            {
                _rejectResume = false;
                _events.Writer.TryWrite(new TurnCompleted { Subtype = "error", Errors = ["saved session not found"] });
                return Task.CompletedTask;
            }
            if (Hold is { } hold)
                _ = Task.Run(async () => { await hold(role, turn.Text); Answer(turn.Text); });
            else
                Answer(turn.Text);
            return Task.CompletedTask;
        }

        private void Answer(string prompt)
        {
            for (var i = 0; i < approvals.Length; i++)
                _events.Writer.TryWrite(new ApprovalRequested { RequestId = i.ToString(), ToolName = approvals[i].Tool, Input = approvals[i].Input });
            if (reply(role, prompt) is { } text)
            {
                _events.Writer.TryWrite(new AssistantMessageCompleted { MessageId = "m", Model = "test", Text = text });
                _events.Writer.TryWrite(new TurnCompleted { Subtype = "success" });
            }
            else
            {
                _events.Writer.TryWrite(new TurnCompleted { Subtype = "error", Errors = ["connection refused"] });
            }
        }

        public SteerOutcome SteerResult { get; init; } = SteerOutcome.Delivered;
        public List<(string Text, string? Expected)> Steers { get; } = [];
        public string? CurrentTurnId => "turn-" + Prompts.Count;

        public Task<SteerOutcome> SteerAsync(UserTurn turn, string? expectedTurnId, CancellationToken ct = default)
        {
            lock (Steers) Steers.Add((turn.Text, expectedTurnId));
            return Task.FromResult(SteerResult);
        }

        public Task InterruptAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> TrySetPermissionModeAsync(string mode, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> TrySetModelEffortAsync(string? model, string? effort, CancellationToken ct = default) { EffortSwitches.Add(effort); return Task.FromResult(true); }
        public Task RespondToApprovalAsync(string requestId, ApprovalDecision decision, CancellationToken ct = default) { Decisions.Add(decision); return Task.CompletedTask; }
        public Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AgentModelInfo>>([]);
        public ValueTask DisposeAsync() { Disposed = true; _events.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }
}
