using System.Text.Json;

using Codale.Core.Tasks;
using Codale.Mcp.Tasks;

namespace Codale.Mcp.Tests;

public sealed class TaskToolsTests
{
    private sealed class FakeTasks : ITaskService
    {
        public string? LastCommand;
        public int LastWait;

        public Task<TaskSnapshot> RunInTerminalAsync(string command, string? name, int waitSeconds, CancellationToken ct)
        {
            LastCommand = command;
            LastWait = waitSeconds;
            return Task.FromResult(new TaskSnapshot("term-1", name ?? command, command, "running", null, "ready on :5173\n", 15));
        }

        public Task<IReadOnlyList<TaskSnapshot>> ListTerminalsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TaskSnapshot>>([new TaskSnapshot("term-2", "build", "npm run build", "exited", 1, "", 0)]);

        public Task<TaskSnapshot> ReadTerminalAsync(string id, long? since, int? tailChars, CancellationToken ct) =>
            id == "term-2"
                ? Task.FromResult(new TaskSnapshot(id, "build", "npm run build", "exited", 1, "error TS2322\n", 13))
                : throw new TaskServiceException($"No terminal '{id}'.");

        public Task<TaskSnapshot> StopTerminalAsync(string id, CancellationToken ct) =>
            id == "term-1"
                ? Task.FromResult(new TaskSnapshot(id, "dev", "npm run dev", "idle", null, "", 15))
                : throw new TaskServiceException($"No terminal '{id}' that you opened.");
    }

    [Theory]
    [InlineData("codale-panel", new[] { "todos_set", "artifact_add" })]
    [InlineData("codale-command", new[] { "list_commands", "add_command", "run_command" })]
    [InlineData("codale-terminal", new[] { "list_terminals", "read_terminal", "run_in_terminal", "stop_terminal" })]
    [InlineData("codale-memory", new[] { "memory_save", "memory_search", "memory_list", "memory_forget" })]
    [InlineData("codale-todo", new[] { "todo_list", "todo_complete" })]
    public void Each_server_has_exactly_its_own_tools(string server, string[] expected)
    {
        var root = Directory.CreateTempSubdirectory("codale-servers-").FullName;
        try
        {
            var names = TaskTools.Create(new FakeTasks(), root, server: server).Select(t => t.Name).Order().ToArray();
            Assert.Equal(expected.Order().ToArray(), names);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Every_tool_belongs_to_a_server_and_none_is_a_task_or_serves_folders()
    {
        var root = Directory.CreateTempSubdirectory("codale-servers-").FullName;
        try
        {
            var all = TaskTools.Create(new FakeTasks(), root).Select(t => t.Name).ToList();
            Assert.All(all, name => Assert.NotNull(CodaleServers.Of(name)));
            Assert.DoesNotContain("serve_folder", all);
            Assert.DoesNotContain("stop_serving", all);
            Assert.DoesNotContain("list_served", all);
            Assert.DoesNotContain(all, name => name.EndsWith("_task", StringComparison.Ordinal) || name == "list_tasks");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static McpServer Server(FakeTasks fake, string? projectRoot = null) =>
        new("codale-test", "1.0", TaskTools.Create(fake, projectRoot));

    private static string Text(JsonElement result) => result.GetProperty("content")[0].GetProperty("text").GetString()!;

    private static async Task<JsonElement> Call(McpServer server, string tool, string args)
    {
        var reply = await server.HandleLineAsync(
            $$$"""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{args}}}}}""");
        return JsonDocument.Parse(reply!.ToJsonString()).RootElement.GetProperty("result");
    }

    [Fact]
    public async Task Memory_search_lists_relevant_notes_first_then_dated_chat_turns()
    {
        var root = Directory.CreateTempSubdirectory("codale-chat-recall-").FullName;
        try
        {
            var directory = Codale.Workspace.WorkspaceDb.DirectoryFor(root);
            var oldLog = new Codale.Agents.History.FeatureLog(directory, "older-chat", "chat-a");
            oldLog.AppendUser("Where is the retry policy implemented?");
            new Codale.Agents.History.FeatureLog(directory, "older-chat", "chat-b").AppendUser("Unrelated parallel request");
            oldLog.EndTurn("completed");
            var turnEnd = oldLog.ReadIndexPage(default, 10).Records.Single(record => record.GetProperty("type").GetString() == "turnEnd");
            var oldTurn = turnEnd.GetProperty("turnId").GetString()!;
            var turnDate = turnEnd.GetProperty("at").GetDateTimeOffset();
            Codale.Workspace.WorkspaceDb.Use(directory, db =>
            {
                using var knowledge = new Codale.Search.ProjectKnowledgeIndex(db);
                knowledge.RecordTurnTopic("earlier-chat", "turn-1", root, "retry policy", [],
                    reply: "Retry the request after a transient timeout.");
                knowledge.RecordTurnTopic("older-chat", oldTurn, root, "retry policy", [new("Retry.cs", true)]);
            });
            var server = Server(new FakeTasks(), root);
            const string query = """{"query":"retry policy"}""";
            await Call(server, "memory_save", """{"title":"Formatting","text":"Use four spaces for indentation."}""");
            var result = Text(await Call(server, "memory_search", query));
            Assert.DoesNotContain("Saved memories", result);
            Assert.DoesNotContain("Formatting", result);
            Assert.StartsWith("Indexed chat history", result);
            Assert.Contains("earlier-chat", result);
            Assert.Contains("Retry the request after a transient timeout.", result);
            Assert.Contains("Retry.cs (edited)", result);
            Assert.Contains("User asked: Where is the retry policy implemented?", result);
            Assert.Contains($"[Session older-chat, turn {oldTurn} · {turnDate:yyyy-MM-dd}]", result);
            Assert.Contains("Matched: retry, policy", result);
            Assert.DoesNotContain("Unrelated parallel request", result);
            Assert.DoesNotContain("Topics:", result);

            await Call(server, "memory_save", """{"title":"Retry policy","text":"Use a single retry for transient errors."}""");
            var saved = Text(await Call(server, "memory_search", query));
            Assert.StartsWith("Saved memories", saved);
            Assert.Contains("Use a single retry for transient errors.", saved);
            Assert.DoesNotContain("Use four spaces", saved);
            var history = saved.IndexOf("Indexed chat history", StringComparison.Ordinal);
            Assert.True(history > saved.IndexOf("Use a single retry", StringComparison.Ordinal));
            Assert.Contains("User asked: Where is the retry policy implemented?", saved[history..]);
            Assert.DoesNotContain("Unrelated parallel request", saved);

            Assert.Equal("No matching saved memories or indexed chat turns.",
                Text(await Call(server, "memory_search", """{"query":"translate this paragraph into French"}""")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Memory_tools_share_deduplicated_notes_and_refuse_secrets()
    {
        var root = Directory.CreateTempSubdirectory("codale-memory-tools-").FullName;
        try
        {
            var server = Server(new FakeTasks(), root);
            Assert.Contains("Remembered", Text(await Call(server, "memory_save", """{"title":"Spacing","text":"Use compact spacing","category":"preference"}""")));
            Assert.Contains("Remembered", Text(await Call(server, "memory_save", """{"title":"Layout","text":"Use compact spacing."}""")));
            var list = Text(await Call(server, "memory_list", "{}"));
            Assert.Contains("Spacing", list);
            Assert.DoesNotContain("Layout", list);
            var secret = await Call(server, "memory_save", """{"title":"Credential","text":"My password is test-only"}""");
            Assert.True(secret.GetProperty("isError").GetBoolean());
            Assert.DoesNotContain("Credential", Text(await Call(server, "memory_list", "{}")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task User_todos_are_listed_and_only_completed_by_id()
    {
        var root = Directory.CreateTempSubdirectory("codale-todo-tools-").FullName;
        try
        {
            var store = new Codale.Workspace.UserTodoStore(Codale.Workspace.WorkspaceDb.DirectoryFor(root));
            var first = store.Add("Verify login");
            var second = store.Add("Fix navigation");
            var server = Server(new FakeTasks(), root);
            Assert.Contains(first.Id, Text(await Call(server, "todo_list", "{}")));
            Assert.Contains("completed", Text(await Call(server, "todo_complete", $$"""{"id":"{{first.Id}}"}""")));
            var remaining = Text(await Call(server, "todo_list", "{}"));
            Assert.DoesNotContain(first.Id, remaining);
            Assert.Contains(second.Id, remaining);
            Assert.True((await Call(server, "todo_complete", """{"id":"../bad"}""")).GetProperty("isError").GetBoolean());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Run_in_terminal_passes_the_command_and_reports_output()
    {
        var fake = new FakeTasks();
        var text = Text(await Call(Server(fake), "run_in_terminal", """{"command":"npm run dev","wait_seconds":5}"""));

        Assert.Equal("npm run dev", fake.LastCommand);
        Assert.Equal(5, fake.LastWait);
        Assert.Contains("terminal term-1", text);
        Assert.Contains("ready on :5173", text);
        Assert.Contains("next_offset: 15", text);
    }

    [Fact]
    public async Task Missing_terminal_is_a_tool_error_not_a_crash()
    {
        var result = await Call(Server(new FakeTasks()), "read_terminal", """{"id":"zzz"}""");

        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("No terminal 'zzz'", Text(result));
    }

    [Fact]
    public async Task Exit_code_is_reported()
    {
        Assert.Contains("exit code 1", Text(await Call(Server(new FakeTasks()), "read_terminal", """{"id":"term-2"}""")));
    }

    [Fact]
    public async Task Only_a_terminal_the_agent_opened_can_be_stopped()
    {
        var server = Server(new FakeTasks());
        Assert.Contains("terminal term-1", Text(await Call(server, "stop_terminal", """{"id":"term-1"}""")));
        Assert.True((await Call(server, "stop_terminal", """{"id":"term-2"}""")).GetProperty("isError").GetBoolean());
    }

    [Fact]
    public async Task Command_tools_are_absent_without_a_project()
    {
        var reply = await Server(new FakeTasks()).HandleLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        var names = JsonDocument.Parse(reply!.ToJsonString()).RootElement.GetProperty("result").GetProperty("tools")
            .EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();

        Assert.Contains("run_in_terminal", names);
        Assert.DoesNotContain("add_command", names);
    }

    [Fact]
    public async Task Added_command_is_listed_and_runs_by_name()
    {
        var root = Directory.CreateTempSubdirectory("codale-cmds-").FullName;
        try
        {
            var fake = new FakeTasks();
            var server = Server(fake, root);

            var added = await Call(server, "add_command", """{"name":"dev server","command":"npm run dev"}""");
            Assert.False(added.TryGetProperty("isError", out var err) && err.GetBoolean());
            Assert.Contains("npm run dev", Text(await Call(server, "list_commands", "{}")));

            // Re-adding by name (any case) replaces the entry instead of duplicating it.
            await Call(server, "add_command", """{"name":"Dev Server","command":"npm start"}""");
            var listing = Text(await Call(server, "list_commands", "{}"));
            Assert.Single(listing.Split('\n'));
            Assert.Contains("npm start", listing);

            var run = await Call(server, "run_command", """{"name":"dev"}""");
            Assert.Equal("npm start", fake.LastCommand);
            Assert.Contains("terminal term-1", Text(run));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Run_command_with_an_unknown_name_lists_the_available_ones()
    {
        var root = Directory.CreateTempSubdirectory("codale-cmds-").FullName;
        try
        {
            var server = Server(new FakeTasks(), root);
            await Call(server, "add_command", """{"name":"build","command":"dotnet build"}""");

            var result = await Call(server, "run_command", """{"name":"deploy"}""");
            Assert.True(result.GetProperty("isError").GetBoolean());
            Assert.Contains("\"build\"", Text(result));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("""{"tool_name":"Bash","tool_input":{"command":"npm run dev","run_in_background":true}}""", true)]
    [InlineData("""{"tool_name":"PowerShell","tool_input":{"command":"npm run dev","run_in_background":true}}""", true)]
    [InlineData("""{"tool_name":"Bash","tool_input":{"command":"ls","run_in_background":false}}""", false)]
    [InlineData("""{"tool_name":"Bash","tool_input":{"command":"ls"}}""", false)]
    [InlineData("""{"tool_name":"Read","tool_input":{"run_in_background":true}}""", false)]
    [InlineData("not json", false)]
    public void Guard_denies_only_background_shells(string hookInput, bool denied)
    {
        var output = BackgroundShellGuard.Evaluate(hookInput);

        Assert.Equal(denied, output is not null);
        if (output is not null)
        {
            var decision = JsonDocument.Parse(output).RootElement.GetProperty("hookSpecificOutput");
            Assert.Equal("PreToolUse", decision.GetProperty("hookEventName").GetString());
            Assert.Equal("deny", decision.GetProperty("permissionDecision").GetString());
            Assert.Contains("run_in_terminal", decision.GetProperty("permissionDecisionReason").GetString());
        }
    }
}
