using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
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
                "On it.\n<delegate to=\"senior\" explored=\"true\">Plan it.</delegate><delegate to=\"junior\">Build it.</delegate><delegate to=\"tester\">Test it.</delegate><delegate to=\"nobody\">?</delegate>",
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

        // Work waits per agent, never per role: nothing is queued for the junior or the tester because of the other.
        Assert.DoesNotContain(events.OfType<WorkforceQueued>(), e => e.AgentId is "junior" or "tester");

        // Each agent recalls its own memory and adds to it; nobody else's notes reach it.
        Assert.Contains("House style", factory.Prompts("junior")[0]);
        Assert.DoesNotContain("House style", factory.Prompts("tester")[0]);
        // Only notes that match the task reach a specialist.
        Assert.DoesNotContain("Unrelated trivia", factory.Prompts("junior")[0]);
        // A specialist's memory is general knowledge: its lesson goes to its global memory, never this workspace's.
        Assert.Contains(memory.List("junior"), note => note is { Title: "Build command", Scope: WorkforceMemoryScope.Global });
        Assert.DoesNotContain(memory.List("junior", @"C:\work\shop"), note => note.Title == "Build command");

        // Specialists end with the job; the manager stays on for the human.
        Assert.All(factory.Sessions.Where(s => s.Role != "manager"), s => Assert.True(s.Disposed));
        Assert.False(factory.Sessions.Single(s => s.Role == "manager").Disposed);
        Assert.Contains(events.OfType<WorkforceAgentChanged>(), e => e is { AgentId: "manager", State: WorkforceAgentState.Idle });
    }

    [Fact]
    public async Task Only_the_manager_relays_a_next_prompt_after_its_turn_ends()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("Review the draft") && prompt.Contains("[Message from the human]") =>
                "I'll ask the team.\n<delegate to=\"senior\">Review the draft.</delegate>",
            "manager" => "The review is complete.",
            _ => "The draft is ready.",
        });
        var suggestions = new ConcurrentQueue<WorkforcePromptSuggestionChanged>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [],
            role => Request(role) with { PromptSuggestions = true });
        team.Event += item =>
        {
            if (item is WorkforcePromptSuggestionChanged suggestion) suggestions.Enqueue(suggestion);
        };

        await team.SendAsync("Review the draft", id: 1);
        var manager = Assert.Single(factory.Sessions, session => session.Role == "manager");
        var specialist = Assert.Single(factory.Sessions, session => session.Role == "senior");
        Assert.True(manager.Request.PromptSuggestions);
        Assert.False(specialist.Request.PromptSuggestions);

        manager.Emit(new PromptSuggested("Apply the review feedback."));
        await Until(() => suggestions.Contains(new(1, "Apply the review feedback.")));

        await team.SendAsync("Apply the review feedback.", id: 2);
        Assert.Equal(new WorkforcePromptSuggestionChanged(2, null), suggestions.Last());
        manager.Emit(new PromptSuggested("Check the revised draft."));
        await Until(() => suggestions.Contains(new(2, "Check the revised draft.")));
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

        // The conversation continues by its saved id: the restored manager resumes the CLI session rather than re-reading old text.
        var resumedManager = Assert.Single(restoredFactory.Sessions, s => s.Role == "manager");
        Assert.Equal(manager.SessionId, resumedManager.Request.ResumeSessionId);
        Assert.Contains("Continue with the decision", Assert.Single(restoredFactory.Prompts("manager")));
        Assert.DoesNotContain(restoredFactory.Sessions, session => session.Role == "junior");
        Assert.Equal("manager", Assert.Single(restored.SavedSessions()).AgentId);
    }

    [Fact]
    public async Task A_live_agent_uses_the_current_model_and_starts_fresh_when_its_route_changes()
    {
        var factory = new ScriptedFactory((_, _) => "Done.");
        var request = Request(WorkforceRole.Manager) with { Model = "first" };
        await using var agent = new WorkforceAgent(WorkforceRole.Manager, factory, _ => request, WorkforceRole.Manager.Instructions);

        Assert.False((await agent.RunAsync("First", CancellationToken.None)).Failed);
        var first = Assert.Single(factory.Sessions);

        request = request with { Model = "second" };
        Assert.False((await agent.RunAsync("New model", CancellationToken.None)).Failed);
        var second = factory.Sessions.Last();
        Assert.True(first.Disposed);
        Assert.Equal("second", second.Request.Model);
        Assert.Equal(first.SessionId, second.Request.ResumeSessionId);

        request = request with { Environment = new Dictionary<string, string> { [CodaleAccount.ClaudeVariable] = @"C:\new-account" } };
        Assert.False((await agent.RunAsync("New account", CancellationToken.None)).Failed);
        var third = factory.Sessions.Last();
        Assert.True(second.Disposed);
        Assert.Equal(request.Environment, third.Request.Environment);
        Assert.Null(third.Request.ResumeSessionId);

        request = request with { CliId = "codex" };
        Assert.False((await agent.RunAsync("New CLI", CancellationToken.None)).Failed);
        Assert.True(third.Disposed);
        Assert.Equal("codex", factory.Sessions.Last().Request.CliId);
        Assert.Null(factory.Sessions.Last().Request.ResumeSessionId);
    }

    [Fact]
    public async Task An_unavailable_saved_account_blocks_an_agent_with_a_live_session()
    {
        var factory = new ScriptedFactory((_, _) => "Done.");
        var available = true;
        await using var agent = new WorkforceAgent(WorkforceRole.Manager, factory,
            role => available ? Request(role) : throw new WorkforceSessionBlockedException("Saved profile unavailable."), WorkforceRole.Manager.Instructions);

        Assert.False((await agent.RunAsync("First", CancellationToken.None)).Failed);
        available = false;
        var blocked = await agent.RunAsync("Second", CancellationToken.None);

        Assert.True(blocked.Failed);
        Assert.Equal("Saved profile unavailable.", blocked.Error);
        var session = Assert.Single(factory.Sessions);
        Assert.True(session.Disposed);
        Assert.Equal("First", Assert.Single(session.Prompts));
    }

    [Fact]
    public async Task Dispatch_during_idle_reset_waits_for_reset_and_starts_a_fresh_specialist_session()
    {
        var resetGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role == "manager"
            ? prompt.Contains("First request") ? "<delegate to=\"junior\">First task</delegate>"
            : prompt.Contains("Second request") ? "<delegate to=\"junior\">Second task</delegate>"
            : "Manager noted."
            : "Completed.")
        {
            // Holds only the fresh session that follows the reset, so the test sees what is waiting for it.
            ResetGate = resetGate.Task,
        };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        await team.SendAsync("First request");
        await team.WhenIdleAsync();
        var oldSessions = factory.Sessions.Where(s => s.Role == "junior").ToArray();
        Assert.Single(oldSessions);

        var second = team.SendAsync("Second request");
        // The old conversation is closed first; the fresh one is created for the new task and waits at the gate, with nothing sent yet.
        await Until(() => factory.Sessions.Count(s => s.Role == "junior") == 2);
        Assert.All(oldSessions, session => Assert.True(session.Disposed));
        Assert.Single(factory.Prompts("junior"));

        resetGate.SetResult();
        await second;
        await team.WhenIdleAsync();

        Assert.Equal(2, factory.Sessions.Count(s => s.Role == "junior"));
        var fresh = factory.Sessions.Single(s => s.Role == "junior" && !oldSessions.Contains(s));
        Assert.Contains(oldSessions[0].Prompts, p => p.Contains("First task"));
        Assert.Contains(fresh.Prompts, p => p.Contains("Second task"));
    }

    [Fact]
    public async Task Rejected_saved_resume_retries_with_a_fresh_session()
    {
        var factory = new ScriptedFactory((_, _) => "Done.");
        await using var first = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        await first.SendAsync("Seed saved manager context");
        var saved = Assert.Single(first.SavedSessions());

        // The saved conversation is refused before anything is sent: the one failure the provider retries, once, with a fresh session.
        var resumedFactory = new ScriptedFactory((_, _) => "Recovered fresh.") { RejectResumeOnce = true };
        await using var resumed = new WorkforceOrchestrator(resumedFactory, new FakeMemory(), @"C:\work\shop", [], Request);
        resumed.RestoreSessions([saved]);
        await resumed.SendAsync("Continue after restart");

        var sessions = resumedFactory.Sessions.Where(s => s.Role == "manager").ToArray();
        Assert.Equal(2, sessions.Length);
        Assert.Equal(saved.SessionId, sessions[0].Request.ResumeSessionId);
        Assert.Empty(sessions[0].Prompts);
        Assert.Null(sessions[1].Request.ResumeSessionId);
        Assert.Contains("Continue after restart", Assert.Single(sessions[1].Prompts));
    }

    [Fact]
    public async Task Specialists_are_allowed_their_tools_and_a_question_to_the_human_stops_the_task_as_a_blocker()
    {
        static JsonElement Input(string json) => JsonDocument.Parse(json).RootElement;
        var factory = new ScriptedFactory((role, prompt) => role == "manager" && prompt.Contains("[Message from the human]")
            ? "<delegate to=\"senior\" explored=\"true\">Review.</delegate><delegate to=\"junior\">Fix.</delegate>" : "ok")
        {
            Approvals = role => role switch
            {
                "senior" => [("Read", Input("""{"file_path":"C:\\work\\shop\\a.cs"}""")), ("Edit", Input("""{"file_path":"C:\\work\\shop\\a.cs"}"""))],
                "junior" => [("Edit", Input("""{"file_path":"C:\\work\\shop\\a.cs"}""")), ("AskUserQuestion", Input("""{"questions":[]}""")),
                    ("Edit", Input("""{"file_path":"C:\\elsewhere\\b.cs"}"""))],
                _ => [],
            },
        };
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        await team.SendAsync("Fix the bug");

        // Specialists run unrestricted: the reads and edits are allowed, in any folder.
        var senior = factory.Sessions.Single(s => s.Role == "senior").Decisions;
        Assert.Equal([ApprovalBehavior.Allow, ApprovalBehavior.Allow], senior.Select(d => d.Behavior));
        // A question to the human is not answered by the policy: the junior's task stops there and is reported as blocked.
        var junior = factory.Sessions.Single(s => s.Role == "junior").Decisions;
        Assert.All(junior, d => Assert.Equal(ApprovalBehavior.Allow, d.Behavior));
        Assert.Contains(events.OfType<WorkforceBlockedTask>(), e => e.AgentId == "junior");
    }

    [Fact]
    public async Task Every_specialist_is_allowed_the_mcp_tools_that_would_ask_in_a_chat()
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
        // The tester drives the app, installs builds and gets the raw phone shell too: the tools are not gated by role.
        Assert.Equal([ApprovalBehavior.Allow, ApprovalBehavior.Allow, ApprovalBehavior.Allow, ApprovalBehavior.Allow], Of("tester"));
        // The juniors and the senior have the MCP tools, those that would ask in a chat included.
        Assert.Equal([ApprovalBehavior.Allow, ApprovalBehavior.Allow], Of("junior"));
        Assert.Equal([ApprovalBehavior.Allow, ApprovalBehavior.Allow], Of("senior"));
    }

    [Fact]
    public async Task Specialists_run_their_shell_commands_and_the_policy_does_not_split_them_by_role()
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

        // Shell commands are answered like any other tool: the junior's build, commit and installs are allowed. Who should run them is the manager's routing, not the policy's.
        var junior = factory.Sessions.Single(s => s.Role == "junior").Decisions;
        Assert.Equal([ApprovalBehavior.Allow, ApprovalBehavior.Allow, ApprovalBehavior.Allow, ApprovalBehavior.Allow], junior.Select(d => d.Behavior));
        Assert.Equal([ApprovalBehavior.Allow], factory.Sessions.Single(s => s.Role == "devops").Decisions.Select(d => d.Behavior));
    }

    [Fact]
    public async Task A_change_waits_for_the_managers_clearance_then_resumes_in_the_same_conversation()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Clearance request") => ApproveRequest(prompt),
            "manager" when prompt.Contains("[Message from the human]") => "<delegate to=\"devops\">Fix the footer.</delegate>",
            "manager" => "Noted.",
            "devops" when prompt.Contains("[Clearance from the Manager]") => "Footer fixed.",
            "devops" => "<clearance files=\"C:\\work\\shop\\Footer.cs\" risk=\"low\">Edit the footer in Footer.cs.</clearance>",
            _ => "Result: " + role + " finished.",
        });
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        await team.SendAsync("Fix the footer");

        // The devops asked before it changed anything; the manager cleared exactly that change.
        var asked = Assert.Single(events.OfType<WorkforceClearanceRequested>());
        Assert.Equal("devops", asked.AgentId);
        Assert.False(asked.NeedsHuman);
        Assert.Equal(@"C:\work\shop\Footer.cs", Assert.Single(asked.Files));

        // The same conversation went on with the verdict, and the report carries only what the devops wrote for the human.
        var devops = factory.Prompts("devops");
        Assert.Equal(2, devops.Count);
        Assert.StartsWith("[Task from the Manager]", devops[0]);
        Assert.StartsWith("[Clearance from the Manager] Approved: Edit the footer in Footer.cs.", devops[1]);
        Assert.Contains(factory.Prompts("manager"), p => p.Contains("<report task=\"1\" from=\"devops\" status=\"done\">\nFooter fixed."));
        Assert.DoesNotContain(factory.Prompts("manager"), p => p.Contains("<clearance"));
    }

    [Fact]
    public async Task A_change_that_needs_the_humans_authority_stays_pending_when_the_manager_approves_it()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            // The manager tries to clear it itself, claiming the human's authority. That claim alone is not authorization.
            "manager" when prompt.Contains("[Clearance request") => ApproveRequest(prompt, " human=\"yes\""),
            "manager" when prompt.Contains("[Message from the human]") => "<delegate to=\"devops\">Deploy the build.</delegate>",
            "manager" => "Noted.",
            "devops" when prompt.Contains("[Clearance from the Manager]") => "Deployed.",
            "devops" => "<clearance authority=\"human\" risk=\"high\">Push the build to production.</clearance>",
            _ => "Result: " + role + " finished.",
        });
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        var sent = team.SendAsync("Deploy");
        await Until(() => events.OfType<WorkforceClearanceRequested>().Any());
        var asked = events.OfType<WorkforceClearanceRequested>().Single();
        Assert.True(asked.NeedsHuman);

        // The manager's approval is refused, the manager is told why, and the devops is still waiting on the human.
        await Until(() => factory.Prompts("manager").Any(p => p.Contains("needs the human's authority, and only the human can give it")));
        Assert.Single(factory.Prompts("devops"));

        // The app can list it for the human, and the manager is told how the human answers it, not to answer it itself.
        Assert.Equal([asked.TaskId], team.PendingHumanClearances().Select(c => c.TaskId));
        Assert.Contains(factory.Prompts("manager"), p => p.Contains($"/approve {asked.TaskId}") && p.Contains("Approve and Refuse buttons"));

        // Only the human's answer, given in the app, clears it.
        Assert.True(team.ResolveHumanClearance(asked.TaskId, true, "Yes, push it."));
        Assert.Empty(team.PendingHumanClearances());
        await sent;
        var devops = factory.Prompts("devops");
        Assert.Equal(2, devops.Count);
        Assert.StartsWith("[Clearance from the Manager] Approved: Push the build to production.", devops[1]);
        Assert.Contains("Yes, push it.", devops[1]);
    }

    [Fact]
    public async Task The_human_can_refuse_a_change_that_needs_their_authority_and_the_task_is_told_once()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") => "<delegate to=\"devops\">Delete the old module.</delegate>",
            "manager" => "Noted.",
            "devops" when prompt.Contains("[Clearance from the Manager]") => "Left it in place.",
            "devops" => "<clearance authority=\"human\" risk=\"high\">Delete the old module.</clearance>",
            _ => "Done.",
        });
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        var sent = team.SendAsync("Clean up");
        await Until(() => events.OfType<WorkforceClearanceRequested>().Any());
        var asked = events.OfType<WorkforceClearanceRequested>().Single();

        Assert.True(team.ResolveHumanClearance(asked.TaskId, false, "Keep it for now."));
        await sent;
        var devops = factory.Prompts("devops");
        Assert.Equal(2, devops.Count);
        Assert.StartsWith("[Clearance from the Manager] Not approved: Keep it for now.", devops[1]);

        // The request is closed: a second answer finds nothing waiting.
        Assert.False(team.ResolveHumanClearance(asked.TaskId, true, "Actually yes."));
    }

    [Fact]
    public async Task A_change_that_names_no_files_claims_the_whole_checkout_and_waits_for_the_files_in_use()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Clearance request") => ApproveRequest(prompt),
            "manager" when prompt.Contains("[Message from the human]\nEdit A") => "<delegate to=\"junior\">Edit A.</delegate>",
            "manager" when prompt.Contains("[Message from the human]\nRefactor") => "<delegate to=\"devops\">Refactor everything.</delegate>",
            "manager" => "Noted.",
            "junior" when prompt.Contains("[Clearance from the Manager]") => "Edited A.",
            "junior" => "<clearance files=\"C:\\work\\shop\\A.cs\" risk=\"low\">Edit A.cs.</clearance>",
            "devops" when prompt.Contains("[Clearance from the Manager]") => "Refactored.",
            "devops" => "<clearance risk=\"high\">Refactor the whole checkout.</clearance>",
            _ => "Done.",
        })
        { Hold = (role, prompt) => role == "junior" && prompt.Contains("[Clearance from the Manager]") ? gate.Task : Task.CompletedTask };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        var first = team.SendAsync("Edit A");
        await Until(() => factory.Prompts("junior").Count == 2);
        var second = team.SendAsync("Refactor");

        // The junior holds A.cs, and a change with no files claims everything: the devops's approval is queued behind it.
        await Until(() => factory.Prompts("manager").Any(p => p.Contains("Approved, but queued: task 2")));
        Assert.Single(factory.Prompts("devops"));

        gate.SetResult();
        await first;
        await second;
        var devops = factory.Prompts("devops");
        Assert.Equal(2, devops.Count);
        Assert.StartsWith("[Clearance from the Manager] Approved: Refactor the whole checkout.", devops[1]);
    }

    [Theory]
    [InlineData("senior")]
    [InlineData("designer")]
    public async Task A_heavy_role_may_make_a_small_edit_once_the_manager_clears_it(string heavy)
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") => $"<delegate to=\"{heavy}\" explored=\"true\">Redesign the footer.</delegate>",
            "manager" when prompt.Contains("[Clearance request") => ApproveRequest(prompt),
            "manager" => "Noted.",
            _ when role == heavy && prompt.Contains("[Clearance from the Manager]") => "Result: footer edited.",
            _ when role == heavy => "<clearance files=\"C:\\work\\shop\\Footer.cs\" risk=\"low\">Edit the footer.</clearance>",
            _ => "Done.",
        });
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        await team.SendAsync("Redesign the footer");

        // A one-file edit reaches the manager, which is reminded of the role's boundary; the host still lets an approved edit through.
        Assert.Single(events.OfType<WorkforceClearanceRequested>());
        Assert.Contains(factory.Prompts("manager"), p => p.Contains(heavy == "senior"
            ? "The Senior Developer implements critical work that is short: approve this when it is that."
            : "The Designer advises and does not change project files: refuse this"));
        var prompts = factory.Prompts(heavy);
        Assert.Equal(2, prompts.Count);
        Assert.StartsWith("[Clearance from the Manager] Approved", prompts[1]);
    }

    [Theory]
    [InlineData("senior")]
    [InlineData("designer")]
    public async Task A_heavy_role_asking_to_change_many_files_is_refused_without_the_manager(string heavy)
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") => $"<delegate to=\"{heavy}\" explored=\"true\">Plan large uploads.</delegate>",
            "manager" when prompt.Contains("[Clearance request") => ApproveRequest(prompt),
            "manager" => "Noted.",
            _ when role == heavy && prompt.Contains("[Clearance from the Manager]") => "Result: hand-off written.\nOpen: three parts for a junior.",
            _ when role == heavy => "<clearance files=\"src/Upload.cs, src/Api.cs, src/View.xaml\" risk=\"low\">Implement large uploads.</clearance>",
            _ => "Done.",
        });
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        await team.SendAsync("Support large uploads");

        // Refused on the spot: the manager never sees the request, and the agent is told to report what the work needs instead.
        Assert.Empty(events.OfType<WorkforceClearanceRequested>());
        Assert.DoesNotContain(factory.Prompts("manager"), p => p.Contains("[Clearance request"));
        var prompts = factory.Prompts(heavy);
        Assert.Equal(2, prompts.Count);
        Assert.StartsWith("[Clearance from the Manager] Not approved: You asked to change 3 files.", prompts[1]);
        Assert.Contains("so the Manager can hand it to a junior", prompts[1]);
        Assert.Contains(factory.Prompts("manager"), p => p.Contains("hand-off written"));
    }

    [Fact]
    public async Task A_specialist_that_needs_an_expired_mcp_sign_in_is_blocked_with_the_server_named()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") => "<delegate to=\"junior\" todo=\"notes\">Read the spec in Notion.</delegate>",
            "manager" => "Noted.",
            _ => "Done.",
        })
        {
            Emits = role => role == "junior"
                ? [new ToolCallStarted { ToolUseId = "t1", ToolName = "mcp__claude_ai_Notion__authenticate" }]
                : [],
        };
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        await team.SendAsync("Summarise the Notion spec");

        var blocked = Assert.Single(events.OfType<WorkforceBlockedTask>());
        Assert.Equal("auth", blocked.Kind);
        Assert.Equal("claude_ai_Notion", blocked.McpServer);
        Assert.Contains("sign in again", blocked.Reason);
        // The manager hears of it too, so it can tell the human what the team is waiting for.
        Assert.Contains(factory.Prompts("manager"), p => p.Contains("claude_ai_Notion needs you to sign in again"));
    }

    [Fact]
    public async Task A_turn_counts_the_output_each_call_reports_when_it_stops()
    {
        // Claude's assistant message carries the count from the call's start; the real output comes with message_delta.
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") => "<delegate to=\"junior\">Audit the history.</delegate>",
            "manager" => "Noted.",
            _ => "Done.",
        })
        {
            Emits = role => role == "junior"
                ?
                [
                    new AssistantMessageCompleted { MessageId = "msg_1", Model = "test", Text = "", Usage = new UsageSnapshot { InputTokens = 2, OutputTokens = 3, CacheReadInputTokens = 1000, CacheCreationInputTokens = 400 } },
                    new UsageUpdated(new UsageSnapshot { InputTokens = 2, OutputTokens = 800, CacheReadInputTokens = 1000 }) { MessageId = "msg_1" },
                    new AssistantMessageCompleted { MessageId = "msg_2", Model = "test", Text = "", Usage = new UsageSnapshot { InputTokens = 2, OutputTokens = 1, CacheReadInputTokens = 1400 } },
                    new UsageUpdated(new UsageSnapshot { InputTokens = 2, OutputTokens = 250, CacheReadInputTokens = 1400 }) { MessageId = "msg_2" },
                ]
                : [],
        };
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        await team.SendAsync("Check the commits");

        var used = events.OfType<WorkforceUsed>().First(u => u.AgentId == "junior").Tokens;
        Assert.Equal(1050, used.OutputTokens);
        // Each call's input is counted once, however many readings it sent.
        Assert.Equal(4, used.InputTokens);
        Assert.Equal(2400, used.CacheReadInputTokens);
        Assert.Equal(400, used.CacheCreationInputTokens);
    }

    [Fact]
    public async Task Specialists_start_without_the_tools_an_unattended_task_never_uses()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") => "<delegate to=\"junior\">Audit the history.</delegate>",
            "manager" => "Noted.",
            _ => "Done.",
        });
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        await team.SendAsync("Check the commits");

        var disallowed = factory.Sessions.First(s => s.Role == "junior").Request.DisallowedTools!.Split(',');
        foreach (var tool in new[] { "Agent", "Task", "Workflow", "ScheduleWakeup", "ListAgents" }) Assert.Contains(tool, disallowed);
        // What a task does need stays: the shell, files, search, skills, and a question for the human.
        foreach (var tool in new[] { "Bash", "PowerShell", "Read", "Edit", "Grep", "Skill", "AskUserQuestion", "ToolSearch" }) Assert.DoesNotContain(tool, disallowed);
    }

    [Fact]
    public async Task An_mcp_tool_that_fails_authentication_blocks_the_task_on_that_server()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") => "<delegate to=\"devops\">List the issues.</delegate>",
            "manager" => "Noted.",
            _ => "Done.",
        })
        {
            Emits = role => role == "devops"
                ?
                [
                    new ToolCallStarted { ToolUseId = "t1", ToolName = "mcp__linear__list_issues" },
                    new ToolCallCompleted { ToolUseId = "t1", IsError = true, ResultText = "HTTP 401 Unauthorized: token expired" },
                ]
                : [],
        };
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        await team.SendAsync("List the issues");

        var blocked = Assert.Single(events.OfType<WorkforceBlockedTask>());
        Assert.Equal("linear", blocked.McpServer);
        Assert.Equal("auth", blocked.Kind);
    }

    [Fact]
    public async Task A_shell_command_whose_output_mentions_401_does_not_block_the_task()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") => "<delegate to=\"devops\">Run the server tests.</delegate>",
            "manager" => "Noted.",
            _ => "Done.",
        })
        {
            Emits = role => role == "devops"
                ?
                [
                    new ToolCallStarted { ToolUseId = "t1", ToolName = "Bash" },
                    new ToolCallCompleted { ToolUseId = "t1", IsError = true, ResultText = "Expected 200 but got HTTP 401 Unauthorized: token expired" },
                ]
                : [],
        };
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        await team.SendAsync("Run the server tests");

        Assert.Empty(events.OfType<WorkforceBlockedTask>());
    }

    [Fact]
    public void Each_kind_of_mcp_server_gets_its_own_way_to_sign_in()
    {
        var codale = McpSignIn.For("codale-custom-figma", "claude", @"C:\acct");
        Assert.Equal(McpSignInKind.Codale, codale.Kind);
        Assert.Equal("figma", codale.Display);

        var connector = McpSignIn.For("claude_ai_Notion", "claude", @"C:\acct");
        Assert.Equal(McpSignInKind.Connectors, connector.Kind);
        Assert.Equal(McpSignInRoute.ConnectorsUrl, connector.Url);
        Assert.StartsWith("Notion", connector.Display);
        Assert.Equal(McpSignInKind.Connectors, McpSignIn.For("claude.ai Notion", "claude", @"C:\acct").Kind);

        var codex = McpSignIn.For("linear", "codex", @"C:\acct");
        Assert.Equal(McpSignInKind.Terminal, codex.Kind);
        Assert.Equal("cmd /c \"set CODEX_HOME=C:\\acct&& codex mcp login linear\"", codex.Command);

        var claude = McpSignIn.For("linear", "claude", @"C:\acct");
        Assert.Contains("CLAUDE_CONFIG_DIR=C:\\acct", claude.Command);
        Assert.Contains("/mcp", claude.Steps);

        // A name that is not safe on a command line is never put on one.
        Assert.Null(McpSignIn.For("evil\" & calc", "codex", @"C:\acct").Command);
    }

    [Fact]
    public void The_heavy_roles_keep_their_file_limit_and_each_gets_its_own_way_of_working()
    {
        // Both may be explored for when the manager asks, and both are held to the two-file limit.
        Assert.True(WorkforceRole.Find("senior")!.PrefersGuides);
        Assert.True(WorkforceRole.Find("designer")!.PrefersGuides);
        Assert.False(WorkforceRole.Find("junior")!.PrefersGuides);
        Assert.Equal(2, WorkforceRole.HeavyMaxFiles);

        var senior = Instructions("senior");
        var designer = Instructions("designer");
        Assert.Contains("For implementation, make the simplest critical fix", senior);
        Assert.Contains("Edit at most two files", senior);
        Assert.Contains("A developer implements the approved direction", designer);
        Assert.DoesNotContain("Edit at most two files", designer);

        // The designer's exploration also says how to reach the screen, so a screenshot is one step.
        Assert.Contains("Reaching it:", WorkforceProtocol.ExplorationBrief(WorkforceRole.Find("designer")!, "Restyle the card."));
        Assert.Contains("does not read project files", WorkforceProtocol.ExplorationBrief(WorkforceRole.Find("designer")!, "Restyle the card."));
        Assert.DoesNotContain("Reaching it:", WorkforceProtocol.ExplorationBrief(WorkforceRole.Find("senior")!, "Fix the cache."));
        Assert.Contains("- Usages:", WorkforceProtocol.ExplorationBrief(WorkforceRole.Find("senior")!, "Fix the cache."));
    }

    private static string Instructions(string role) => WorkforceProtocol.SpecialistInstructions(WorkforceRole.Find(role)!, "shop");

    [Fact]
    public void Each_role_is_given_its_boundaries_in_its_assembled_instructions()
    {
        var senior = Instructions("senior");
        Assert.Contains("Research and review are read-only", senior);
        Assert.Contains("Use web search and browser tools", senior);
        Assert.Contains("Match the installed or target versions", senior);
        Assert.Contains("Edit at most two files", senior);

        foreach (var id in new[] { "junior", "junior2" })
        {
            var junior = Instructions(id);
            Assert.Contains("explore code for the Manager", junior);
            Assert.Contains("For discovery, stay read-only", junior);
            Assert.Contains("Implement approved handoffs as given", junior);
        }

        foreach (var id in new[] { "senior", "junior", "junior2" })
        {
            var developer = Instructions(id);
            Assert.Contains("Run a targeted build and the existing tests that cover your change once", developer);
            Assert.Contains("Write new tests only when asked", developer);
            Assert.Contains("Leave app startup and risky, security-sensitive or operational steps to DevOps", developer);
        }

        var designer = Instructions("designer");
        Assert.Contains("from the running app using browser, desktop or phone tools", designer);
        Assert.Contains("Do not read, search, edit or create project files", designer);
        Assert.Contains("start the app or request edit clearance", designer);
        Assert.Contains("Observed flows, Screenshots with state and saved path, Known preferences and ranked Suggestions", designer);
        Assert.Contains("explore distinct directions and recommend one", designer);
        Assert.Contains("quote relevant user words and label assumptions", designer);
        Assert.Contains("mark each approved criterion pass, mismatch or unverified with evidence", designer);
        Assert.Contains("A developer implements the approved direction", designer);
        Assert.Contains("Verdict: satisfied", designer);
        Assert.Contains("Verdict: not satisfied", designer);

        var tester = Instructions("tester");
        Assert.Contains("Build and run the new and relevant existing tests once after implementation", tester);
        Assert.Contains("For a parallel test-writing task, use the agreed contract and your own test files", tester);
        Assert.Contains("Change only test code", tester);
        Assert.Contains("Report each command and outcome", tester);
        Assert.Contains("Route security concerns and missing tools or packages to DevOps", tester);

        var devops = Instructions("devops");
        Assert.Contains("Own risky, security-sensitive and operational work", devops);
        Assert.Contains("Validate and fix reported security issues", devops);
        Assert.Contains("Use human clearance for destructive or production operations", devops);
    }

    [Fact]
    public void The_manager_routes_each_kind_of_work_to_the_role_that_owns_it()
    {
        var manager = WorkforceProtocol.ManagerInstructions("shop", "src/, tests/");
        Assert.Contains("You have no tools", manager);
        Assert.Contains("Workspace overview (top level): src/, tests/", manager);
        var steps = new[] { "1. Explore", "2. Plan", "3. Implement and verify", "4. Test and validate", "5. Close the todo", "6. Delegate requested commits" };
        var at = steps.Select(step => manager.IndexOf(step, StringComparison.Ordinal)).ToArray();
        Assert.DoesNotContain(-1, at);
        Assert.Equal(at.Order(), at);
        Assert.Contains("Explore independent areas together, read-only", manager);
        Assert.Contains("Own the plan yourself", manager);
        Assert.Contains("only after reading passing required reports", manager);
        Assert.Contains("Never chain release behind a pending review", manager);
        Assert.Contains("In every reply, start all independent work across free agents", manager);
        Assert.Contains("the tester can write tests in separate files in parallel", manager);
        Assert.Contains("A failed or stopped input prevents them from starting", manager);
        Assert.Contains("Give a concrete failure one focused correction", manager);
        Assert.Contains("- junior, junior2: read-only code discovery and implementation of any size", manager);
        Assert.Contains("Implements critical changes in at most two files", manager);
        Assert.Contains("read-only technical decisions, implementation reviews and online research", manager);
        Assert.Contains("pass only approved decisions, files, constraints, sources and checks", manager);
        Assert.Contains("A task is cleared for the scope in its brief", manager);
        Assert.Contains("Each developer builds, runs targeted existing tests and reviews their edit", manager);
        Assert.Contains("Send defects and exact output to the original developer to fix and rerun", manager);
        Assert.Contains("quoted Known preferences, audience and purpose, and app address and route", manager);
        Assert.Contains("Save explicitly stated or confirmed durable design preferences", manager);
        Assert.Contains("Read the critique before design-dependent implementation", manager);
        Assert.Contains("Review implemented designs in the updated running app, even for small changes", manager);
        Assert.Contains("Read the visual verdict before closing or releasing", manager);
        Assert.Contains("then have the designer recheck", manager);
        Assert.Contains("If necessary, chain after DevOps starts the app", manager);
        Assert.Contains("Use explore=\"true\" on a designer or senior task", manager);
        Assert.Contains("Refuse Designer edits", manager);
        Assert.Contains("- devops: all risky, security-sensitive and operational work", manager);
        Assert.Contains("Route security concerns and operational items under Open here", manager);
        Assert.Contains("cannot be granted by you or a chat reply", manager);
        Assert.Contains("A Senior request beyond two files is refused automatically", manager);
    }

    [Fact]
    public void The_manager_expands_short_requests_without_turning_every_message_into_a_change()
    {
        var instructions = WorkforceProtocol.ManagerInstructions("shop");
        Assert.Contains("recent chat, attachments, open todos and workspace facts", instructions);
        Assert.Contains("Distinguish questions, reviews and ideas", instructions);
        Assert.Contains("Never save guesses as preferences or infer permission", instructions);
        Assert.Contains("Ask one focused question", instructions);
        Assert.Contains("Skip consultations for clear routine work", instructions);
        Assert.Contains("turn accepted recommendations into checks", instructions);
        Assert.Contains(WorkforceProtocol.Parse(instructions).Delegations, d => d.Consult && d.AgentId == "senior");

        var message = WorkforceProtocol.ManagerMessage(["improve checkout", "actually, just review it"], [
            new WorkforceTaskReport(1, WorkforceRole.Find("designer")!, new("Try a shorter label.", false)) { Consult = true, Todo = "checkout" }
        ], [], [], [], [], DateTimeOffset.UtcNow, TimeZoneInfo.Utc);
        Assert.Contains("[Message from the human]\nimprove checkout\n\n[Message from the human]\nactually, just review it", message);
        Assert.Contains("Apply the latest human corrections before acting on reports", message);
        Assert.Contains("For questions and reviews, answer with findings", message);
    }

    [Fact]
    public async Task A_short_follow_up_uses_the_single_open_goal_for_recall_while_the_consultation_is_running()
    {
        var memory = new FakeMemory();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nreview checkout") =>
                "<todo id=\"cart\">Review checkout</todo><delegate to=\"designer\" todo=\"cart\" consult=\"true\">Inspect /cart.</delegate>",
            "manager" when prompt.Contains("also on mobile") => "<steer task=\"1\" to=\"designer\">Include narrow screens.</steer>",
            "manager" when prompt.Contains("[Reports from your team]") => "Reviewed.<todo id=\"cart\" status=\"done\"/>",
            "manager" => "Noted.",
            _ => "Result: checked.",
        }) { Hold = (role, _) => role == "designer" ? gate.Task : Task.CompletedTask };
        await using var team = new WorkforceOrchestrator(factory, memory, @"C:\work\shop", [], Request);
        var sent = team.SendAsync("review checkout");
        try
        {
            await Until(() => factory.Prompts("designer").Count == 1);
            _ = team.SendAsync("also on mobile");
            await Until(() => factory.Prompts("manager").Any(p => p.Contains("Steer for task 1 was delivered")));
            Assert.Contains("also on mobile\nReview checkout", memory.ManagerQueries);
            var followUp = factory.Prompts("manager")[1];
            Assert.Contains("[Message from the human]\nalso on mobile\n\n[Team status]", followUp);
            Assert.Contains("designer, consultation, running, todo cart", followUp);
        }
        finally { gate.TrySetResult(); }
        await sent;
        await team.SendAsync("something else");
        Assert.Equal("something else", memory.ManagerQueries.Last());
    }

    [Fact]
    public async Task Consultations_run_together_and_return_advice_for_the_manager_to_select_before_implementation()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") => """
                Checking checkout.
                <todo id="checkout">Improve checkout</todo>
                <delegate to="senior" todo="checkout" consult="true">What slows down checkout?</delegate>
                <delegate to="designer" todo="checkout" consult="true">Check pending states on /checkout.</delegate>
                <delegate to="devops" todo="checkout" consult="true">Review checkout data access.</delegate>
                """,
            "senior" => "Avoid repeated totals calls.",
            "designer" => "Pending state already visible.",
            "devops" => "Preserve the permission check.",
            "manager" when prompt.Contains("consult=\"true\"") => """
                <delegate to="junior" todo="checkout" id="fix">Remove the duplicate totals call. Preserve the permission check.</delegate>
                <delegate to="tester" todo="checkout" after="fix">Verify one totals call and unchanged permissions.</delegate>
                """,
            "manager" => "Checked.<todo id=\"checkout\" status=\"done\"/>",
            _ => "Result: passed.",
        })
        {
            Hold = (_, prompt) => prompt.Contains("[Consultation]") ? gate.Task : Task.CompletedTask,
        };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        var sent = team.SendAsync("improve checkout");
        try
        {
            await Until(() => new[] { "senior", "designer", "devops" }.All(role => factory.Prompts(role).Count == 1));
            Assert.Empty(factory.Prompts("junior"));
            Assert.Single(factory.Prompts("manager"));
            Assert.Contains("performance bottlenecks", factory.Prompts("senior")[0]);
            Assert.Contains("accessibility and missing states", factory.Prompts("designer")[0]);
            Assert.Contains("permissions, sensitive data", factory.Prompts("devops")[0]);
        }
        finally { gate.TrySetResult(); }
        await sent;

        var manager = factory.Prompts("manager");
        Assert.Equal(3, manager.Count);
        Assert.Equal(3, Regex.Count(manager[1], "todo=\"checkout\" consult=\"true\""));
        Assert.Contains("Avoid repeated totals calls.", manager[1]);
        Assert.Contains("Pending state already visible.", manager[1]);
        Assert.Contains("Preserve the permission check.", manager[1]);
        Assert.DoesNotContain("[Consultation]", Assert.Single(factory.Prompts("junior")));
        Assert.Contains("Verify one totals call", Assert.Single(factory.Prompts("tester")));
        Assert.Equal(WorkforceTodoState.Done, Assert.Single(team.Todos).State);
    }

    [Fact]
    public async Task Consultation_refuses_even_explicit_clearance_and_passes_advice_as_context_only()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") => """
                <delegate to="devops" id="risk" cleared="yes" consult="yes">Check the rollout risk.</delegate>
                <delegate to="senior" after="risk" consult="true">Review compatibility.</delegate>
                """,
            "devops" when prompt.Contains("[Consultation]") => "<clearance authority=\"human\">Deploy.</clearance>",
            "devops" => "Recommend a staging check.",
            _ => "Reviewed.",
        });
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        await team.SendAsync("review rollout").WaitAsync(TimeSpan.FromSeconds(10));

        var devops = factory.Prompts("devops");
        Assert.DoesNotContain("Approved in advance", devops[0]);
        Assert.Contains("Not approved: This consultation is read-only", devops[1]);
        Assert.Empty(events.OfType<WorkforceClearanceRequested>());
        Assert.Contains("[Advice from task 1 by devops: use only recommendations approved in your brief]\nRecommend a staging check.",
            Assert.Single(factory.Prompts("senior")));
        Assert.Equal(2, factory.Prompts("manager").Count);
    }

    [Fact]
    public async Task The_handoffs_between_the_roles_carry_each_report_to_the_role_that_acts_on_it()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            // Junior exploration -> manager planning: the plan is written only once the findings are in.
            "manager" when prompt.Contains("[Message from the human]") => "<delegate to=\"junior\" early=\"true\">Where is the cart total computed?</delegate>",
            "manager" when prompt.Contains("Found: src/Cart.cs:20 Total()") =>
                // Senior short critical edit and junior implementation, side by side.
                "<delegate to=\"senior\" id=\"fix\" explored=\"true\">Make Total() in src/Cart.cs use decimal.</delegate>" +
                "<delegate to=\"junior2\" id=\"page\">Show the total on the cart page in src/CartPage.xaml.</delegate>" +
                // Designer critique -> developer -> (optional) critique again -> developer.
                "<delegate to=\"designer\" id=\"look\" after=\"page\">Known preferences: large text. Reach it at http://localhost:5000/cart. Is the total easy to read?</delegate>" +
                "<delegate to=\"junior\" id=\"polish\" after=\"look\">Apply suggestion 1 of the designer's report.</delegate>" +
                "<delegate to=\"designer\" id=\"look2\" after=\"polish\">Second round: is suggestion 1 in as intended?</delegate>" +
                "<delegate to=\"junior\" id=\"polish2\" after=\"look2\">Apply the correction of the second critique.</delegate>" +
                // The tester, once, after the developers' last change.
                "<delegate to=\"tester\" id=\"check\" after=\"fix,polish2\">Write and run tests for the total and the cart page.</delegate>" +
                // Risky or security work -> devops.
                "<delegate to=\"devops\" after=\"check\">Review the cart endpoint's auth check, then commit.</delegate>",
            "manager" => "Done.",
            "junior" when prompt.Contains("Where is the cart total") => "Found: src/Cart.cs:20 Total() uses double.",
            "junior" when prompt.Contains("Apply the correction") => "Result: correction applied. Build passed.\nTesting: total text is 20px.",
            "senior" => "Result: Total() uses decimal. Build passed.\nTesting: rounding at .005, empty cart.",
            "junior2" => "Result: total shown.\nTesting: page shows two decimals.",
            "tester" => "Result: dotnet test, 12 passed. Cart page shows 10.00.\nOpen: endpoint has no auth check (devops).",
            "designer" when prompt.Contains("Second round") => "Result: Observed: suggestion 1 is in, but 18px. Correction: 20px.",
            "designer" => "Result: Observed: opened /cart. Suggestions: 1. Total text 14px -> 20px.",
            "devops" => "Result: auth check added, committed abc123.",
            _ => "Result: suggestion 1 applied.",
        });
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        await team.SendAsync("Fix the cart total and make it easy to read");

        // The manager planned from the exploration: no implementation went out before it reported.
        var manager = factory.Prompts("manager");
        Assert.Contains("from=\"junior\" status=\"done\">\nFound: src/Cart.cs:20 Total()", manager[1]);
        Assert.Contains("Make Total() in src/Cart.cs use decimal.", Assert.Single(factory.Prompts("senior")));

        // The designer starts from the manager's brief (preferences, the way in) and the developer's report, with no exploration added.
        var critiques = factory.Prompts("designer");
        Assert.Equal(2, critiques.Count);
        Assert.Contains("Known preferences: large text. Reach it at http://localhost:5000/cart.", critiques[0]);
        Assert.Contains("from junior2, which this task builds on]\nResult: total shown.", critiques[0]);
        Assert.DoesNotContain("[Exploration of task", critiques[0]);

        // A developer gets each critique as suggestions to implement where its brief approves them, and the designer sees its result again.
        var polish = factory.Prompts("junior").Single(p => p.Contains("Apply suggestion 1"));
        Assert.Contains("from designer: implement the ones your brief approves, with their exact values and copy; do not redesign or add your own]", polish);
        Assert.Contains("Total text 14px -> 20px", polish);
        Assert.Contains("Result: suggestion 1 applied.", critiques[1]);
        Assert.Contains("Correction: 20px.", factory.Prompts("junior").Single(p => p.Contains("Apply the correction")));

        // The tester runs once, after the developers' last change, and reads what each asks it to check.
        var tester = Assert.Single(factory.Prompts("tester"));
        Assert.Contains("from senior, which this task builds on]\nResult: Total() uses decimal. Build passed.\nTesting: rounding at .005, empty cart.", tester);
        Assert.Contains("Result: correction applied. Build passed.\nTesting: total text is 20px.", tester);

        // DevOps gets the tester's report, security concern included.
        var devops = Assert.Single(factory.Prompts("devops"));
        Assert.Contains("endpoint has no auth check", devops);
        Assert.Contains(manager, p => p.Contains("committed abc123") && p.Contains("12 passed"));
    }

    [Fact]
    public async Task A_design_preference_reaches_implementation_and_visual_review_then_a_correction_is_rechecked()
    {
        const string project = @"C:\work\shop";
        const string preference = "Keep full paths visible on activity cards.";
        var memory = new FakeMemory();
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") =>
                $"""
                <memory title="Design preferences: activity cards">{preference}</memory>
                <todo id="cards">Improve activity cards</todo>
                <delegate to="designer" todo="cards">Propose a direction for the activity board. Known preferences: {preference} Open /activity.</delegate>
                """,
            "manager" when prompt.Contains("Suggestion A:") =>
                $"""
                <delegate to="junior" id="build" todo="cards">Approved direction: Show the full path inline with its label. Known preferences: {preference} At 320px the path wraps without truncation.</delegate>
                <delegate to="designer" after="build" todo="cards">Review the updated /activity at 320px. Known preferences: {preference} The path must wrap without truncation.</delegate>
                """,
            "manager" when prompt.Contains("Verdict: not satisfied") =>
                """
                <delegate to="junior" id="fix" todo="cards">At 320px the path still clips. Fix wrapping on the activity card.</delegate>
                <delegate to="designer" after="fix" todo="cards">Recheck path wrapping at 320px on /activity.</delegate>
                """,
            "manager" when prompt.Contains("Verdict: satisfied") => """The full path wraps at 320px. <todo id="cards" status="done"/>""",
            "manager" => "Still checking.",
            "designer" when prompt.Contains("Recheck") => "Verified: at 320px the path wraps in full.\nVerdict: satisfied",
            "designer" when prompt.Contains("Review the updated") => "Verified: at 320px the path still clips.\nVerdict: not satisfied",
            "designer" => "Suggestion A: Show the full path inline with its label.",
            "junior" when prompt.Contains("Fix wrapping") => "Correction built.",
            _ => "Activity card built.",
        });
        await using var team = new WorkforceOrchestrator(factory, memory, project, [], Request);

        await team.SendAsync($"Improve the activity board. {preference} This is a standing preference.");

        Assert.Equal(preference, Assert.Single(memory.List("manager", project)).Text);
        var reviews = factory.Prompts("designer");
        Assert.Equal(3, reviews.Count);
        Assert.Contains(preference, reviews[0]);
        Assert.Contains(preference, factory.Prompts("junior")[0]);
        Assert.Contains(preference, reviews[1]);
        Assert.Contains("Activity card built.", reviews[1]);
        Assert.Contains("Correction built.", reviews[2]);
        Assert.Contains("Verdict: satisfied", factory.Prompts("manager")[^1]);
        Assert.Equal(WorkforceTodoState.Done, Assert.Single(team.Todos).State);
    }

    /// <summary>The manager's reply to a clearance request: it approves the task the request names, to the agent that asked.</summary>
    private static string ApproveRequest(string prompt, string extra = "")
    {
        var match = Regex.Match(prompt, @"task (\d+) from (\w+)");
        return $"<approve task=\"{match.Groups[1].Value}\" to=\"{match.Groups[2].Value}\"{extra}/>";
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

        // Reading needs no clearance, so the review does not wait for the junior's build.
        await Until(() => factory.Prompts("manager").Any(p => p.Contains("from=\"senior\"")));
        Assert.False(first.IsCompleted);
        junior.SetResult();
        await first;
        await second;
    }

    [Fact]
    public async Task A_busy_agent_does_not_hold_other_agents_behind_it()
    {
        // Two senior tasks: the second waits for the first (one conversation), and the designer, given after it, must not wait behind it.
        var senior = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nStart") =>
                "<delegate to=\"senior\" explored=\"true\">Research.</delegate><delegate to=\"senior\" explored=\"true\">Fix Footer.cs.</delegate><delegate to=\"designer\" explored=\"true\">Tidy the card.</delegate>",
            "manager" => "Noted.",
            _ => "Result: " + role + " finished.",
        })
        { Hold = (role, prompt) => role == "senior" && prompt.Contains("Research") ? senior.Task : Task.CompletedTask };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        var job = team.SendAsync("Start");

        // The senior's second task waits for its first (one conversation); the designer is not held behind it.
        await Until(() => factory.Prompts("designer").Count == 1);
        Assert.Single(factory.Prompts("senior"));
        senior.SetResult();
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
                "<delegate to=\"senior\" early=\"true\" explored=\"true\">Research A.</delegate><delegate to=\"junior\">Build B.</delegate><delegate to=\"tester\">Test C.</delegate>",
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
    public async Task The_designers_tools_stay_available_and_it_runs_on_medium_effort()
    {
        static JsonElement Input(string json) => JsonDocument.Parse(json).RootElement;
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nTidy the card") =>
                "<delegate to=\"designer\" explored=\"true\">Tidy the card in Card.xaml.</delegate>",
            "manager" => "Done.",
            _ => "Result: " + role + " finished.",
        })
        {
            Approvals = role => role == "designer" ? [("Edit", Input("""{"file_path":"C:\\work\\shop\\Card.xaml"}"""))] : [],
        };
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        await team.SendAsync("Tidy the card");

        // One task, on medium effort. Its role is kept by its instructions only: the host adds no tool restriction, so a tool call is still allowed.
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

        // Every specialist may search live; only the senior and DevOps are told to ground their answers in it.
        var junior = factory.Sessions.Single(s => s.Role == "junior").Request;
        Assert.Equal("live", junior.CodexWebSearch);
        Assert.DoesNotContain("Search grounding:", junior.SystemPromptAppend);
    }

    [Fact]
    public void Legacy_writes_attributes_are_read_and_change_nothing()
    {
        var reply = WorkforceProtocol.Parse("<delegate to='senior' writes=\"true\">Fix it.</delegate><delegate writes=\"no\" to=\"junior\">Build it.</delegate>");
        Assert.Equal([new("senior", "Fix it.", Writes: true), new("junior", "Build it.")], reply.Delegations);
        Assert.Equal("", reply.Text);
    }

    [Fact]
    public void A_delegation_can_set_an_effort_and_a_bad_value_keeps_the_default()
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
    public async Task Every_specialist_runs_each_task_at_the_effort_the_manager_set_or_its_own_default()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nBuild it") =>
                "<delegate to=\"senior\" explored=\"true\" effort=\"low\">Review it.</delegate><delegate to=\"junior\" effort=\"high\">Build it.</delegate>",
            "manager" when prompt.Contains("[Message from the human]\nBuild again") =>
                "<delegate to=\"senior\" explored=\"true\">Plan it.</delegate><delegate to=\"junior2\" effort=\"medium\">Build again.</delegate>",
            "manager" => "Done.",
            _ => "Result: " + role + " finished.",
        });
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        await team.SendAsync("Build it");
        await team.SendAsync("Build again");

        // Once the team is idle the senior's CLI ends, so each job starts its own session: one at the manager's level and one at its default.
        // The factory keeps its sessions in a bag, so the levels are compared sorted.
        var levels = factory.Sessions.Where(s => s.Role == "senior").Select(s => s.SpawnEffort).Order().ToList();
        Assert.Equal(["low", "medium"], levels);
        // The juniors take the manager's effort too.
        Assert.Equal("high", factory.Sessions.First(s => s.Role == "junior").SpawnEffort);
        Assert.Equal("medium", factory.Sessions.First(s => s.Role == "junior2").SpawnEffort);
        // The manager runs on medium.
        Assert.All(factory.Sessions.Where(s => s.Role == "manager"), s => Assert.Equal("medium", s.SpawnEffort));
    }

    [Fact]
    public async Task A_junior_explores_before_the_senior_and_the_designer_when_asked_and_its_findings_open_their_brief()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nPlan it") =>
                "<delegate to=\"senior\" effort=\"medium\" explore=\"true\">Plan the cache in src/Cache.cs.</delegate>" +
                "<delegate to=\"designer\" effort=\"low\" explore=\"true\">Restyle the card in Card.xaml.</delegate>",
            "manager" when prompt.Contains("[Message from the human]\nReview it") =>
                "<delegate to=\"senior\">Review this diff: ...</delegate>",
            "manager" => "Done.",
            "junior" or "junior2" when prompt.Contains("[Exploration for the Senior Developer]") => "Found: src/Cache.cs:12 class Cache { }",
            "junior" or "junior2" when prompt.Contains("[Exploration for the Designer]") => "Found: Card.xaml:4 <Border Padding=\"8\"/>",
            _ => "Result: " + role + " finished.",
        });
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        await team.SendAsync("Plan it");

        // Each heavy task had its own exploration, by the two juniors side by side, read-only.
        var explorations = factory.Prompts("junior").Concat(factory.Prompts("junior2")).Where(p => p.Contains("[Exploration for the")).ToList();
        Assert.Equal(2, explorations.Count);
        Assert.Contains(explorations, p => p.Contains("Plan the cache in src/Cache.cs."));
        Assert.Contains(explorations, p => p.Contains("Restyle the card in Card.xaml."));

        // The heavy roles start from the findings, and are told to work from them instead of exploring.
        var senior = Assert.Single(factory.Prompts("senior"));
        Assert.Contains(": the context this task needs, gathered for you. Start from it]\nFound: src/Cache.cs:12", senior);
        var designer = Assert.Single(factory.Prompts("designer"));
        Assert.Contains("Found: Card.xaml:4", designer);
        Assert.Contains("Start with named files and supplied junior exploration", factory.Sessions.First(s => s.Role == "senior").Request.SystemPromptAppend);

        // The manager reads only the heavy roles' reports, never the explorations.
        var manager = factory.Prompts("manager");
        Assert.DoesNotContain(manager, p => p.Contains("Found: src/Cache.cs") || p.Contains("from=\"junior"));
        Assert.Contains(manager, p => p.Contains("from=\"senior\"") && p.Contains("from=\"designer\""));

        // Both heavy roles run at the effort the manager picked.
        Assert.Equal("medium", factory.Sessions.First(s => s.Role == "senior").SpawnEffort);
        Assert.Equal("low", factory.Sessions.First(s => s.Role == "designer").SpawnEffort);

        // Nothing explores unasked: an exploration costs a whole agent turn.
        var before = factory.Prompts("junior").Count + factory.Prompts("junior2").Count;
        await team.SendAsync("Review it");
        Assert.Equal(before, factory.Prompts("junior").Count + factory.Prompts("junior2").Count);
        Assert.Equal(2, factory.Prompts("senior").Count);
    }

    [Fact]
    public async Task An_exploration_that_fully_answers_the_question_skips_the_senior()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") =>
                "<delegate to=\"senior\" effort=\"low\" id=\"q\" explore=\"true\">Where is the upload size limit set?</delegate>" +
                "<delegate to=\"junior2\" after=\"q\">Raise the limit the report names.</delegate>",
            "manager" => "Done.",
            "junior" or "junior2" when prompt.Contains("[Exploration for the Senior Developer]") =>
                "**" + WorkforceProtocol.ExplorationAnsweredMarker + "**\nThe limit is MaxUpload in src/Upload.cs:9.\nWorkspace:\n- Uploads live in src/Upload.cs",
            _ => "Result: " + role + " finished.",
        });
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        await team.SendAsync("Where is the upload limit?");

        // The senior never ran: the junior's answer is the task's report, and reaches what waited for it.
        Assert.Empty(factory.Prompts("senior"));
        var manager = factory.Prompts("manager");
        Assert.Contains(manager, p => p.Contains("The limit is MaxUpload in src/Upload.cs:9.") && p.Contains("the senior was not needed"));
        Assert.DoesNotContain(manager, p => p.Contains(WorkforceProtocol.ExplorationAnsweredMarker));
        Assert.Contains(factory.Prompts("junior2"), p => p.Contains("Raise the limit") && p.Contains("MaxUpload in src/Upload.cs:9"));
        Assert.Contains(manager, p => p.Contains("Uploads live in src/Upload.cs"));
    }

    [Fact]
    public async Task A_junior_after_the_senior_gets_its_research_as_a_hand_off_and_the_tester_gets_it_as_context()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") =>
                "<delegate to=\"senior\" id=\"plan\" explored=\"true\" effort=\"low\">Read-only research: check the SDK v3 docs for upload chunk limits. Report the recommended chunk size and source link.</delegate>" +
                "<delegate to=\"junior\" id=\"build\" after=\"plan\">Use the documented chunk size in src/Upload.cs. Keep the existing chunked upload contract.</delegate>" +
                "<delegate to=\"tester\" after=\"plan,build\">Check large uploads.</delegate>",
            "manager" => "Done.",
            "senior" => "Result: chunked, 8 MB chunks.\nFiles: none\nSources: https://example.com/sdk/v3/uploads",
            _ => "Result: " + role + " finished.",
        });
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [],
            role => Request(role) with { CliId = "codex" });

        await team.SendAsync("Support large uploads");

        var junior = Assert.Single(factory.Prompts("junior"));
        Assert.Contains("[Hand-off of task 1 from senior: follow the decisions approved by your brief", junior);
        Assert.Contains("chunked, 8 MB chunks", junior);
        Assert.Contains("https://example.com/sdk/v3/uploads", junior);
        var tester = Assert.Single(factory.Prompts("tester"));
        Assert.Contains("[Report of task 1 from senior, which this task builds on]", tester);
        var senior = Assert.Single(factory.Sessions, s => s.Role == "senior");
        Assert.Equal("low", senior.SpawnEffort);
        Assert.Equal("live", senior.Request.CodexWebSearch);

        var manager = WorkforceProtocol.ManagerInstructions("shop");
        Assert.Contains("goal, known files, approved decisions, constraints, relevant quotes and observable checks", manager);
        Assert.Contains("low for juniors and tester, medium for senior, designer and devops", manager);
        Assert.Contains("Stay in your role and scope", WorkforceProtocol.SpecialistInstructions(WorkforceRole.Find("senior")!, "shop"));
        Assert.Contains("Implement approved handoffs as given", WorkforceProtocol.SpecialistInstructions(WorkforceRole.Find("junior")!, "shop"));
    }

    [Fact]
    public void Leftover_drafts_are_removed_and_nothing_else_in_codale_is_touched()
    {
        var root = Directory.CreateTempSubdirectory("codale-drafts").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, ".codale", "drafts"));
            File.WriteAllText(Path.Combine(root, ".codale", "drafts", "upload-guide.md"), "guide");
            WorkforceOrchestrator.RemoveDrafts(root);
            Assert.False(Directory.Exists(Path.Combine(root, ".codale")));

            Directory.CreateDirectory(Path.Combine(root, ".codale", "drafts"));
            File.WriteAllText(Path.Combine(root, ".codale", "keep.json"), "{}");
            WorkforceOrchestrator.RemoveDrafts(root);
            Assert.False(Directory.Exists(Path.Combine(root, ".codale", "drafts")));
            Assert.True(File.Exists(Path.Combine(root, ".codale", "keep.json")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void No_role_is_told_to_write_guides_or_drafts_into_the_project()
    {
        foreach (var role in WorkforceRole.Specialists)
        {
            var instructions = WorkforceProtocol.SpecialistInstructions(role, "shop");
            Assert.DoesNotContain(WorkforceRole.DraftsFolder, instructions);
            Assert.Contains("Keep the workspace clean", instructions);
        }
        Assert.DoesNotContain("the exact code", WorkforceProtocol.ManagerInstructions("shop"));
        // The juniors build the UI; the designer advises on it and writes nothing.
        var manager = WorkforceProtocol.ManagerInstructions("shop");
        Assert.Contains("including UI on existing styles", manager);
        Assert.Contains("Leave only requested deliverables in the project", manager);
        Assert.DoesNotContain("Bring in the senior for hard thinking", manager);
        Assert.DoesNotContain("the designer writes the guide", manager);
        Assert.DoesNotContain("<delegate to=\"designer\"", manager);
    }

    [Fact]
    public void Only_a_report_that_opens_with_the_marker_counts_as_an_answer()
    {
        Assert.Null(WorkforceProtocol.ExplorationAnswer("Files:\n- src/A.cs"));
        Assert.Null(WorkforceProtocol.ExplorationAnswer("Files: src/A.cs\n" + WorkforceProtocol.ExplorationAnsweredMarker + "\nIt is in A."));
        Assert.Null(WorkforceProtocol.ExplorationAnswer(WorkforceProtocol.ExplorationAnsweredMarker));
        Assert.Equal("It is in A.", WorkforceProtocol.ExplorationAnswer("\r\n" + WorkforceProtocol.ExplorationAnsweredMarker + "\r\nIt is in A."));
    }

    [Fact]
    public async Task The_manager_keeps_the_workspace_knowledge_and_specialists_only_general_knowledge()
    {
        var memory = new FakeMemory();
        // A specialist's workspace note from before is no longer shown; its general one is.
        memory.Save("junior", "Old layout", "The cart lives in src/Cart.cs.", @"C:\work\shop", WorkforceMemoryScope.Project);
        memory.Save("junior", "Cart technique", "Debounce cart updates.", @"C:\work\old", WorkforceMemoryScope.Global);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") =>
                "<delegate to=\"junior\">Fix the cart total.</delegate><memory title=\"Cart\" scope=\"global\">The cart lives in src/Cart.cs.</memory>",
            "manager" => "Done.",
            _ => "Result: fixed.\n<memory title=\"Rounding\" scope=\"project\">Round money with decimal, never double.</memory>",
        });
        await using var team = new WorkforceOrchestrator(factory, memory, @"C:\work\shop", [], Request);

        await team.SendAsync("Fix the cart total");

        var junior = factory.Prompts("junior")[0];
        Assert.Contains("Debounce cart updates.", junior);
        Assert.DoesNotContain("src/Cart.cs", junior);
        // Whatever scope they write, the manager's notes are the workspace's and the specialist's are general.
        Assert.Contains(memory.List("manager", @"C:\work\shop"), n => n is { Title: "Cart", Scope: WorkforceMemoryScope.Project });
        Assert.DoesNotContain(memory.List("manager"), n => n.Title == "Cart");
        Assert.Contains(memory.List("junior"), n => n is { Title: "Rounding", Scope: WorkforceMemoryScope.Global });
        // Both are told so.
        Assert.Contains("Your memory is the workspace's knowledge", factory.Sessions.Single(s => s.Role == "manager").Request.SystemPromptAppend);
        Assert.Contains("Never save facts about this workspace", factory.Sessions.First(s => s.Role == "junior").Request.SystemPromptAppend);
    }

    [Fact]
    public async Task An_explorations_workspace_facts_reach_the_manager_but_not_the_rest_of_it()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") => "<delegate to=\"designer\" explore=\"true\">Restyle the card.</delegate>",
            "manager" => "Done.",
            "junior" or "junior2" => "Code:\nCard.xaml:4 <Border/>\nWorkspace:\n- Cards are styled in Themes/Cards.xaml\n- Run with dotnet run --project src/App\nGaps:\nnone",
            _ => "Result: guide written.",
        });
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        await team.SendAsync("Restyle the card");
        // One more turn, so the note the exploration left is read.
        await team.SendAsync("Thanks");

        var manager = string.Join("\n", factory.Prompts("manager"));
        Assert.Contains("[Workspace facts from an exploration]", manager);
        Assert.Contains("- Cards are styled in Themes/Cards.xaml", manager);
        Assert.DoesNotContain("Card.xaml:4 <Border/>", manager);
        Assert.DoesNotContain("Gaps:", manager);
    }

    [Fact]
    public void Workforce_standing_instructions_stay_compact_and_keep_the_coordination_protocol()
    {
        var manager = WorkforceProtocol.ManagerInstructions("shop");
        Assert.InRange(manager.Length, 1, 12_000);
        var protocol = WorkforceProtocol.Parse(manager);
        Assert.Contains(protocol.Delegations, task => task.After.SequenceEqual(["impl"]) && task.AgentId == "tester");
        Assert.NotEmpty(protocol.Schedules);
        Assert.NotEmpty(protocol.Unschedules);
        Assert.NotEmpty(protocol.Todos);
        Assert.NotEmpty(protocol.Steers);
        Assert.NotEmpty(protocol.Stops);
        Assert.NotEmpty(protocol.Approvals);
        Assert.NotEmpty(protocol.Refusals);
        Assert.NotEmpty(protocol.Answers);
        Assert.NotEmpty(protocol.Memories);

        foreach (var role in WorkforceRole.Specialists)
        {
            var instructions = WorkforceProtocol.SpecialistInstructions(role, "shop");
            Assert.InRange(instructions.Length, 1, 6_500);
            Assert.Contains("The brief clears work in its scope", instructions);
            Assert.Contains("authority=\"human\"", instructions);
            Assert.Contains("Never work around a refusal", instructions);
            Assert.Contains("Workspace: new durable project facts for the Manager", instructions);
            var specialistProtocol = WorkforceProtocol.Parse(instructions);
            Assert.NotEmpty(specialistProtocol.Clearances);
            Assert.NotEmpty(specialistProtocol.Questions);
            Assert.NotEmpty(specialistProtocol.Blockers);
            Assert.NotEmpty(specialistProtocol.Memories);
        }
    }

    [Theory]
    [InlineData("Result: x\nWorkspace:\n- A in a.cs\n- B in b.cs\nOpen: none", "- A in a.cs\n- B in b.cs")]
    [InlineData("- Workspace: build with make\n- Open: none", "build with make")]
    [InlineData("**Workspace:**\n- one\n\n## Testing\nnot needed", "- one")]
    [InlineData("Result: nothing to keep", null)]
    [InlineData("Workspace facts are kept by the manager.", null)]
    public void Workspace_facts_are_read_from_a_report(string report, string? expected) =>
        Assert.Equal(expected, WorkforceProtocol.WorkspaceFacts(report));

    [Fact]
    public async Task A_failed_exploration_does_not_hold_the_senior_up()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") => "<delegate to=\"senior\" explore=\"true\">Plan it.</delegate>",
            "manager" => "Done.",
            "junior" or "junior2" => null,
            _ => "Result: " + role + " finished.",
        });
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        await team.SendAsync("Plan it");

        var senior = Assert.Single(factory.Prompts("senior"));
        Assert.DoesNotContain("[Exploration of task", senior);
        Assert.Contains(factory.Prompts("manager"), p => p.Contains("from=\"senior\""));
    }

    [Fact]
    public void The_manager_dials_every_specialists_effort_and_runs_on_medium()
    {
        Assert.Equal("medium", WorkforceRole.Manager.Effort);
        var manager = WorkforceProtocol.ManagerInstructions("shop");
        Assert.Contains("Set effort=\"low|medium|high\" by task", manager);
        Assert.Contains("Low for clear edits, lookups and checks; medium for complex or risky changes", manager);
        Assert.Equal("medium", WorkforceProtocol.Parse("<delegate to=\"junior\" effort=\"medium\">Build.</delegate>").Delegations.Single().Effort);
        Assert.True(WorkforceProtocol.Parse("<delegate to=\"designer\" explored=\"yes\">Look.</delegate>").Delegations.Single().Explored);
        Assert.True(WorkforceProtocol.Parse("<delegate to=\"designer\" explore=\"yes\">Look.</delegate>").Delegations.Single().Explore);
        Assert.False(WorkforceProtocol.Parse("<delegate to=\"designer\" explored=\"yes\">Look.</delegate>").Delegations.Single().Explore);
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
    public async Task An_agent_that_is_busy_holds_only_its_own_next_task_and_others_start_at_once()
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

        // DevOps is not held for the junior's task: it starts while the junior still works, and nothing is queued for it.
        await Until(() => factory.Prompts("devops").Count == 1);
        Assert.DoesNotContain(events.OfType<WorkforceQueued>(), e => e.AgentId == "devops");
        Assert.Empty(factory.Prompts("junior").Skip(1));

        gate.SetResult();
        await team.WhenIdleAsync();
        Assert.Single(factory.Prompts("junior"));
        Assert.Single(factory.Prompts("devops"));
    }

    [Fact]
    public async Task Editors_and_the_tester_run_side_by_side_with_no_wave_and_each_tool_is_allowed()
    {
        static JsonElement Input(string json) => JsonDocument.Parse(json).RootElement;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") =>
                "<delegate to=\"junior\">Edit A.cs.</delegate><delegate to=\"junior2\">Edit B.cs.</delegate><delegate to=\"designer\" explored=\"true\">Restyle C.xaml.</delegate><delegate to=\"tester\">Build and test.</delegate>",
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
                _ => [],
            },
        };
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        var sent = team.SendAsync("Three changes");

        // Nothing waits for a wave: the three editors and the tester all hold or run their task at the same moment.
        await Until(() => factory.Prompts("junior").Count == 1 && factory.Prompts("junior2").Count == 1 &&
            factory.Prompts("designer").Count == 1 && factory.Prompts("tester").Count == 1);
        Assert.DoesNotContain(events.OfType<WorkforceQueued>(), e => e.AgentId is "junior" or "junior2" or "designer" or "tester");
        gate.SetResult();
        await sent;

        ApprovalBehavior[] Of(string role) => [.. factory.Sessions.First(s => s.Role == role).Decisions.Select(d => d.Behavior)];
        // Specialists are not gated by role: the tester may edit and build, and a junior may build and run git too.
        Assert.Equal([ApprovalBehavior.Allow, ApprovalBehavior.Allow], Of("tester"));
        Assert.Equal([ApprovalBehavior.Allow, ApprovalBehavior.Allow, ApprovalBehavior.Allow], Of("junior2"));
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
            // Two tasks for one agent: the first runs, the second waits behind it (per-agent FIFO).
            "manager" when prompt.Contains("[Message from the human]\nBuild") => "<delegate to=\"junior\">Build A.</delegate><delegate to=\"junior\">Build B.</delegate>",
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
        // The running task was cancelled and the queued one never started: the junior was sent only the first task.
        Assert.Single(factory.Prompts("junior"));
        Assert.Contains("Build A.", factory.Prompts("junior")[0]);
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

    [Fact]
    public void Chains_questions_and_answers_are_read_and_removed_from_what_the_human_sees()
    {
        var manager = WorkforceProtocol.Parse(
            "Started.<delegate to=\"junior\" id=\"API\">Build it.</delegate><delegate to=\"tester\" after=\"api, task 4\">Test it.</delegate>" +
            "<answer task=\"7\" to=\"Junior\">Use Postgres.</answer>");
        Assert.Equal("Started.", manager.Text);
        Assert.Equal("api", manager.Delegations[0].Label);
        Assert.Equal(["api", "4"], manager.Delegations[1].After);
        Assert.Equal(new WorkforceAnswerDraft(7, "junior", "Use Postgres."), Assert.Single(manager.Answers));

        var specialist = WorkforceProtocol.Parse("I looked.\n<ask>Postgres or SQLite?</ask>");
        Assert.Equal("I looked.", specialist.Text);
        Assert.Equal(["Postgres or SQLite?"], specialist.Questions);
    }

    [Fact]
    public async Task A_delegation_closed_with_its_recipient_waits_for_its_dependency_and_stays_out_of_chat()
    {
        const string response = """
            <delegate to="devops" id="devops">Start the app.</delegate>
            <delegate to="designer" after="devops" todo="free-search" effort="medium" explore="false">Review the Find inspiration modal.</designer>
            Visual review is queued.
            """;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") => response,
            "manager" => "Review complete.",
            "devops" => "Result: app is running.",
            _ => "Result: modal looks good.",
        })
        { Hold = (role, _) => role == "devops" ? gate.Task : Task.CompletedTask };
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:workshop", [], Request);
        team.Event += events.Enqueue;

        var sent = team.SendAsync("Check the updated modal");
        try
        {
            await Until(() => events.OfType<WorkforceQueued>().Any(e => e.AgentId == "designer"));
            Assert.Empty(factory.Prompts("designer"));
        }
        finally
        {
            gate.SetResult();
        }

        await sent;

        var designer = Assert.Single(factory.Prompts("designer"));
        Assert.Contains("Review the Find inspiration modal.", designer);
        Assert.Contains("Result: app is running.", designer);
        var messages = events.OfType<WorkforceManagerSaid>().Select(e => e.Text).ToArray();
        Assert.Equal("Visual review is queued.", messages[0]);
        Assert.Contains("Review complete.", messages);
        Assert.All(messages, message => Assert.DoesNotContain("delegate", message, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_wrong_recipient_closer_does_not_dispatch_or_consume_the_next_delegation()
    {
        var reply = WorkforceProtocol.Parse(
            """<delegate to="designer">Unclosed brief.</tester><delegate to="tester">Check the <button>label</button>.</delegate>""");

        Assert.Equal(new WorkforceDelegation("tester", "Check the <button>label</button>."), Assert.Single(reply.Delegations));
    }

    [Fact]
    public async Task A_chained_task_starts_when_what_it_waits_for_reports_and_reads_that_report()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") =>
                "<delegate to=\"junior\" id=\"api\">Build the endpoint.</delegate><delegate to=\"designer\" id=\"ui\" explored=\"true\">Add the button.</delegate>" +
                "<delegate to=\"tester\" after=\"api,ui\">Test the export.</delegate>",
            "manager" => "Done.",
            "junior" => "Result: endpoint in Export.cs.",
            "designer" => "Result: button in Orders.xaml.",
            _ => "Result: all green.",
        })
        { Hold = (role, _) => role == "junior" ? gate.Task : Task.CompletedTask };
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        var sent = team.SendAsync("Add an export");
        // The designer works beside the junior; the tester waits for both and holds nobody back.
        await Until(() => factory.Prompts("designer").Count == 1 && factory.Prompts("junior").Count == 1);
        await Until(() => events.OfType<WorkforceReported>().Any(e => e.AgentId == "designer"));
        Assert.Empty(factory.Prompts("tester"));

        gate.SetResult();
        await sent;

        var tester = Assert.Single(factory.Prompts("tester"));
        Assert.Contains("Test the export.", tester);
        Assert.Contains("[Report of task 1 from junior, which this task builds on]\nResult: endpoint in Export.cs.", tester);
        Assert.Contains("[Report of task 2 from designer, which this task builds on]\nResult: button in Orders.xaml.", tester);
        // The whole chain comes back to the manager as one wave.
        var managerPrompts = factory.Prompts("manager");
        Assert.Equal(2, managerPrompts.Count);
        Assert.Contains("<report task=\"3\" from=\"tester\" status=\"done\">", managerPrompts[1]);
    }

    [Fact]
    public async Task A_chained_task_is_not_started_when_what_it_waits_for_fails()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") =>
                "<delegate to=\"junior\" id=\"api\">Build the endpoint.</delegate><delegate to=\"tester\" after=\"api\">Test it.</delegate>" +
                "<delegate to=\"devops\" after=\"nothing\">Check the branch.</delegate>",
            "manager" => "It failed.",
            "junior" => null,
            _ => "Result: fine.",
        });
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);

        await team.SendAsync("Add an export");

        Assert.Empty(factory.Prompts("tester"));
        var report = factory.Prompts("manager")[1];
        Assert.Contains("Not started: task 1 (junior), which it waits for, failed.", report);
        // A name that is no task is not waited for, and the manager is told.
        Assert.Single(factory.Prompts("devops"));
        Assert.Contains(factory.Prompts("manager"), p => p.Contains("names after=\"nothing\""));
    }

    [Fact]
    public async Task A_specialist_asks_the_manager_and_goes_on_with_the_answer_and_the_human_is_told_when_only_they_can_answer()
    {
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]\nAdd storage") => "<delegate to=\"junior\">Add storage.</delegate>",
            "manager" when prompt.Contains("[Question: task 1 from junior]") => "Which database do you want, Postgres or SQLite?",
            "manager" when prompt.Contains("[Message from the human]\nPostgres") => "<answer task=\"1\" to=\"junior\">Use Postgres.</answer>",
            "manager" => "Storage is in.",
            "junior" when prompt.StartsWith("[Answer from the Manager]") => "Result: storage on Postgres.",
            _ => "I read the brief.\n<ask>Postgres or SQLite?</ask>",
        });
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        _ = team.SendAsync("Add storage");
        await Until(() => events.OfType<WorkforceWaitingForHuman>().Any());
        Assert.Equal("Postgres or SQLite?", Assert.Single(events.OfType<WorkforceQuestionAsked>()).Question);
        Assert.Equal("Which database do you want, Postgres or SQLite?", Assert.Single(events.OfType<WorkforceWaitingForHuman>()).Text);
        Assert.True(team.IsBusy);
        Assert.Contains("waiting for your answer (Postgres or SQLite?)", factory.Prompts("manager")[1]);

        await team.SendAsync("Postgres");

        var junior = factory.Prompts("junior");
        Assert.Equal(2, junior.Count);
        Assert.StartsWith("[Answer from the Manager]\nUse Postgres.", junior[1]);
        // Asked and answered in one conversation, and the report holds what it wrote on both sides of the question.
        Assert.Single(factory.Sessions, s => s.Role == "junior");
        Assert.Contains("I read the brief.", factory.Prompts("manager")[^1]);
        Assert.Contains("Result: storage on Postgres.", factory.Prompts("manager")[^1]);
        Assert.DoesNotContain("<ask>", factory.Prompts("manager")[^1]);
        Assert.Single(events.OfType<WorkforceWaitingForHuman>());
    }

    [Fact]
    public async Task A_manager_that_keeps_handing_out_work_is_paused_once_and_goes_on_when_the_human_writes()
    {
        // A manager that never answers: every report makes it hand the same work out again.
        var factory = new ScriptedFactory((role, _) => role == "manager" ? "Sent.<delegate to=\"junior\">Try again.</delegate>" : "Result: done.");
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        await team.SendAsync("Fix it");

        // The human's own request, then the rounds it may add by itself; the next ones are not started.
        Assert.Equal(1 + WorkforceOrchestrator.MaxRounds, factory.Prompts("junior").Count);
        // The human is told once, however often the manager tries again, and in words that say what to do.
        var notice = Assert.Single(events.OfType<WorkforceNotice>());
        Assert.Contains("Codale paused the team", notice.Text);
        Assert.Contains("Send any message, such as \"continue\"", notice.Text);
        // The manager is told its tasks were dropped, so it does not believe they are running.
        Assert.Contains(factory.Prompts("manager"), p => p.Contains("[Codale] Paused:") && p.Contains("were NOT started (junior: Try again.)"));

        // A message from the human lifts the pause and starts the count again.
        await team.SendAsync("continue");
        Assert.Equal(2 * (1 + WorkforceOrchestrator.MaxRounds), factory.Prompts("junior").Count);
        Assert.Equal(2, events.OfType<WorkforceNotice>().Count());
    }

    [Fact]
    public async Task Clearing_and_answering_do_not_count_as_rounds_of_handing_out_work()
    {
        // Far more report-only turns than the limit, but none of them hands out work: nothing is paused.
        var turns = 0;
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") => "<delegate to=\"junior\">Edit A.</delegate>",
            "manager" when prompt.Contains("[Question: task") => "<answer task=\"1\" to=\"junior\">Yes.</answer>",
            "manager" => "Done.",
            _ => ++turns <= WorkforceOrchestrator.MaxRounds + 5 ? "<ask>Really?</ask>" : "Result: done.",
        });
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        await team.SendAsync("Edit A");

        Assert.Empty(events.OfType<WorkforceNotice>());
        Assert.Contains(factory.Prompts("manager"), p => p.Contains("Result: done."));
    }

    [Fact]
    public async Task A_small_change_cleared_in_advance_is_done_in_two_manager_turns_without_a_clearance_round_trip()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((role, prompt) => role switch
        {
            "manager" when prompt.Contains("[Message from the human]") =>
                "On it.<delegate to=\"junior\" cleared=\"src/Title.cs\">Fix the typo in the title.</delegate>" +
                "<delegate to=\"junior2\" cleared=\"yes\">Rename the label.</delegate>",
            "manager" => "Fixed.",
            _ => "Result: done.\nTesting: not needed, one word changed.",
        })
        { Hold = (role, _) => role == "junior" ? gate.Task : Task.CompletedTask };
        var events = new ConcurrentQueue<WorkforceEvent>();
        await using var team = new WorkforceOrchestrator(factory, new FakeMemory(), @"C:\work\shop", [], Request);
        team.Event += events.Enqueue;

        var sent = team.SendAsync("Fix the title typo");
        await Until(() => factory.Prompts("junior2").Count == 1 && factory.Prompts("junior").Count == 1);
        gate.SetResult();
        await sent;

        // One names a file and the other the whole checkout, so they overlap: whichever started first holds its change, and the
        // other was not cleared and would ask as usual.
        var junior = Assert.Single(factory.Prompts("junior"));
        var junior2 = Assert.Single(factory.Prompts("junior2"));
        Assert.Single(new[] { junior, junior2 }, p => p.Contains("[Clearance from the Manager] Approved in advance: make the change this brief describes"));
        if (junior.Contains("Approved in advance")) Assert.Contains("describes, in src/Title.cs, without asking first.", junior);
        else Assert.Contains("describes, without asking first.", junior2);
        Assert.Equal(2, factory.Prompts("manager").Count);
        Assert.Empty(events.OfType<WorkforceClearanceRequested>());

        var reply = WorkforceProtocol.Parse("<delegate to=\"junior\" cleared=\"yes\">A.</delegate><delegate to=\"junior\">B.</delegate>");
        Assert.Empty(reply.Delegations[0].Cleared!);
        Assert.Null(reply.Delegations[1].Cleared);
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
        public ConcurrentQueue<string> ManagerQueries { get; } = new();
        public IReadOnlyList<WorkforceMemoryNote> Recall(string agentId, string projectPath, string query, int limit)
        {
            if (agentId == WorkforceRole.ManagerId) ManagerQueries.Enqueue(query);
            return [.. List(agentId, projectPath).Concat(List(agentId)).Take(limit)];
        }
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
        /// <summary>Every session created, in creation order.</summary>
        public ConcurrentQueue<ScriptedSession> Sessions { get; } = new();
        public Task? ResetGate { get; init; }
        public bool RejectResumeOnce { get; init; }
        private int _resumeRejected;
        public Func<string, (string Tool, JsonElement Input)[]> Approvals { get; init; } = _ => [];

        /// <summary>Events a role's session emits at the start of every turn, before its approvals and its answer.</summary>
        public Func<string, AgentEvent[]> Emits { get; init; } = _ => [];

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
            // Specialists run unrestricted and the orchestrator answers their tools; the manager runs with its tools off.
            Assert.Equal(role == "manager" ? "dontAsk" : "bypassPermissions", request.PermissionMode);
            // The reset gate holds only a fresh session that follows one already made for the role: the first session starts at once.
            var gated = ResetGate is not null && Sessions.Any(s => s.Role == role);
            var session = new ScriptedSession(role, reply, Approvals(role)) { Hold = Hold, ResetGate = gated ? ResetGate : null,
                RejectResume = request.ResumeSessionId is not null && RejectResumeOnce && Interlocked.Exchange(ref _resumeRejected, 1) == 0,
                SpawnEffort = request.Effort, Request = request, SteerResult = SteerResult, Emits = Emits(role) };
            Sessions.Enqueue(session);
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
            // A saved conversation the CLI no longer knows is refused before anything is sent: the one failure the provider retries.
            if (_rejectResume)
            {
                _rejectResume = false;
                throw new StaleWorkforceSessionException("The saved session was not found.");
            }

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
            if (Hold is { } hold)
                _ = Task.Run(async () => { await hold(role, turn.Text); Answer(turn.Text); });
            else
                Answer(turn.Text);
            return Task.CompletedTask;
        }

        public AgentEvent[] Emits { get; init; } = [];

        public void Emit(AgentEvent item) => _events.Writer.TryWrite(item);

        private void Answer(string prompt)
        {
            foreach (var item in Emits) _events.Writer.TryWrite(item);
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
