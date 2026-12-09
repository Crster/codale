using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Codale.Agents.History;
using Codale.Commands;
using Codale.Core.Tasks;
using Codale.Workspace;

namespace Codale.Mcp.Tasks;

/// <summary>
/// The tools of Codale's workspace servers (<see cref="CodaleServers"/>): the session panel, commands and
/// the background tasks Codale runs for the agent, the user's terminals, workspace memory and secrets.
/// </summary>
public static class TaskTools
{
    private static readonly Lock CommandsFileLock = new();

    /// <param name="tasks">Where started commands run.</param>
    /// <param name="projectRoot">
    /// The project whose command list the command tools read and write; null leaves those
    /// tools out (a server started without it has no project to talk about).
    /// </param>
    /// <param name="runDirectory">What a command's relative working directory resolves against; defaults to the project root.</param>
    /// <param name="server">One of <see cref="CodaleServers"/>: only that server's tools. Null for every tool.</param>
    /// <param name="linkedFolders">
    /// The folders linked to the project (path and short label), read on every call so a folder linked
    /// after the session started counts too; null for none.
    /// </param>
    public static IReadOnlyList<McpTool> Create(
        ITaskService tasks, string? projectRoot = null, string? runDirectory = null, string? server = null, IProjectCommandService? commands = null,
        Func<IReadOnlyList<(string Path, string Label)>>? linkedFolders = null) =>
    [
        .. new[]
        {
            TerminalTools(tasks),
            string.IsNullOrWhiteSpace(projectRoot) ? [] : CommandTools(tasks, projectRoot, runDirectory ?? projectRoot, commands ?? new ProjectCommandService(), linkedFolders ?? (() => [])),
            string.IsNullOrWhiteSpace(projectRoot) ? [] : WorkspaceTools(projectRoot),
            Panel(tasks),
        }.SelectMany(tools => tools).Where(tool => server is null || CodaleServers.Of(tool.Name) == server),
    ];

    /// <summary>
    /// The session panel's tools. They only validate and acknowledge: Codale reads the
    /// call itself from the agent's tool stream, so the panel is filled from a fixed
    /// schema of ours instead of the CLI's own task tools, whose shape varies by version.
    /// </summary>
    /// <summary>
    /// Set by the host in the environment of a server handed to an agent CLI running in a terminal.
    /// Codale cannot read such a CLI's tool stream, so its panel calls are sent over the pipe instead.
    /// </summary>
    private static bool PushesToPanel(ITaskService tasks) =>
        tasks is TaskPipeClient && Environment.GetEnvironmentVariable("CODALE_PANEL_PUSH") == "1";

    /// <summary>
    /// Sends a panel call to the app when this server runs for a terminal CLI; null when it was
    /// delivered (or is not pushed at all), otherwise why not.
    /// </summary>
    private static Task<string?> PublishAsync(ITaskService tasks, string kind, System.Text.Json.JsonElement input, CancellationToken ct) =>
        PushesToPanel(tasks)
            ? ((TaskPipeClient)tasks).PublishPanelAsync(kind, input, ct)
            : Task.FromResult<string?>(null);

    private static IReadOnlyList<McpTool> Panel(ITaskService tasks) =>
    [
        new McpTool(
            "todos_set",
            "Replace the step list shown in Codale's session panel, the user's progress view of this chat. This is the ONLY way to show " +
            "progress: the built-in TodoWrite/TaskCreate/TaskUpdate tools are disabled here. Pass the COMPLETE list every call, not just " +
            "the changed item: 2-6 short imperative steps, at most one in_progress, finished steps completed. Call it when you start a piece " +
            "of work, each time you move to the next step, and when the last step finishes. Not for notes, questions or results; the panel shows steps only.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["todos"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["description"] = "The complete step list, in order; it replaces whatever was shown before.",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["content"] = new JsonObject { ["type"] = "string", ["description"] = "The step, imperative and short, e.g. \"Add the HexViewer control\"." },
                                ["status"] = new JsonObject
                                {
                                    ["type"] = "string",
                                    ["enum"] = new JsonArray("pending", "in_progress", "completed"),
                                },
                            },
                            ["required"] = new JsonArray("content", "status"),
                        },
                    },
                },
                ["required"] = new JsonArray("todos"),
            },
            async (a, ct) =>
            {
                var list = a.RequiredArray("todos");
                var done = list.Count(t => t.TryGetProperty("status", out var s) && s.GetString() == "completed");
                var failure = await PublishAsync(tasks, "todos", a.Raw, ct);
                return await McpTool.Text(failure is null
                    ? $"Task list updated: {done}/{list.Count} done."
                    : $"Task list NOT shown in Codale's panel: {failure}");
            }),

        new McpTool(
            "artifact_add",
            "List a deliverable you produced in the Artifacts section of Codale's session panel so the user can open it with one click. " +
            "Only for output that is not project source: a report, an analysis, a generated document, an exported image, a data file. " +
            "Pass path for a file you already wrote, or markdown to have Codale save the text as a document. " +
            "Do not add source files you edited, plans, or browser screenshots: those are listed automatically.",
            McpTool.Schema(
                [
                    ("title", "string", "Short name shown in the panel, e.g. \"Dependency audit\"."),
                    ("path", "string", "Path of a file you already wrote. Give this or markdown."),
                    ("markdown", "string", "Markdown text to save as a document when there is no file. Give this or path."),
                ],
                "title"),
            async (a, ct) =>
            {
                if (a.String("path") is null && a.String("markdown") is null)
                {
                    throw new McpToolException("Give either 'path' or 'markdown'.");
                }

                var failure = await PublishAsync(tasks, "artifact", a.Raw, ct);
                return await McpTool.Text(failure is null
                    ? "Added to the session panel's artifacts."
                    : $"NOT added to Codale's panel: {failure}");
            }),
    ];

    /// <summary>Every command of the workspace: the project's, then each linked folder's as "label: name".</summary>
    private static IReadOnlyList<ProjectCommand> AllCommands(IProjectCommandService commands, string projectRoot, Func<IReadOnlyList<(string Path, string Label)>> linkedFolders)
    {
        IReadOnlyList<(string Path, string Label)> linked;
        try
        {
            linked = linkedFolders();
        }
        catch (Exception)
        {
            // The settings store is busy or unreadable: the project's own commands still answer.
            linked = [];
        }

        return ProjectCommandRun.ForWorkspace(commands, commands.Discover(projectRoot), linked);
    }

    private static IReadOnlyList<McpTool> CommandTools(ITaskService tasks, string projectRoot, string runDirectory, IProjectCommandService commands,
        Func<IReadOnlyList<(string Path, string Label)>> linkedFolders) =>
    [
        new McpTool(
            "list_commands",
            "Show the project's saved and auto-detected run commands: the entries in Codale's commands menu (saved in the workspace database, not in a project file), " +
            ".claude/launch.json, VS Code tasks.json/launch.json, package.json scripts, and detected project files (.NET, Gradle, Maven, Python, Cargo, Go, Composer, Laravel, Makefile, Justfile, Taskfile, Docker Compose, Prisma, etc.). One line each: name, source, command line. " +
            "When the workspace links other folders (a backend beside an app), their commands follow under a heading, named \"label: name\" and run in that folder. " +
            "Read-only. Call it before run_command to get the exact name, or before add_command to avoid saving a duplicate.",
            McpTool.Schema(),
            async (_, _) =>
            {
                var all = AllCommands(commands, projectRoot, linkedFolders);
                if (all.Count == 0)
                {
                    return await McpTool.Text("No commands saved. Use add_command to save one.");
                }

                static string Line(ProjectCommand c) =>
                    $"{c.Name}  [{c.SourceLabel}]  {c.Command}{(c.WorkingDirectory is { } d ? $"  (in {d})" : "")}";

                var sections = all.GroupBy(c => c.Folder ?? "")
                    .Select(group => group.Key.Length == 0
                        ? string.Join('\n', group.Select(Line))
                        : $"# {group.First().FolderLabel} ({group.Key})\n" + string.Join('\n', group.Select(Line)));
                return await McpTool.Text(string.Join("\n\n", sections));
            }),

        new McpTool(
            "add_command",
            "Save a reusable run command (build, test, dev server, lint...) to the project's commands menu (in the workspace database, not in a project file) " +
            "so the user can run it later with one click. It only saves; nothing runs. Use run_command to run it afterwards. " +
            "Saving a name that already exists replaces that entry. Not for one-off commands: run those with the shell tool or run_in_terminal.",
            McpTool.Schema(
                [
                    ("name", "string", "Short label shown in the menu, e.g. \"dev server\" or \"run tests\"."),
                    ("command", "string", "The command line to run (PowerShell syntax on Windows), e.g. \"npm run dev\"."),
                    ("cwd", "string", "Optional working directory, relative to the project root (or to folder when given). Omit to run at the root."),
                    ("folder", "string", "Optional linked folder to run in, by its label as list_commands shows it (e.g. \"app\") or its path. Omit for the project itself."),
                ],
                "name",
                "command"),
            async (a, _) =>
            {
                try
                {
                    var (name, command, cwd) = (a.RequiredString("name"), a.RequiredString("command"), a.String("cwd"));
                    if (a.String("folder") is { Length: > 0 } folderName)
                    {
                        // Saved with the project, running in the linked folder: the working directory is made absolute.
                        var folder = linkedFolders().FirstOrDefault(f =>
                            string.Equals(f.Label, folderName.Trim(), StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(Path.GetFullPath(f.Path).TrimEnd('\\'), Path.GetFullPath(folderName.Trim()).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
                        if (folder.Path is null)
                        {
                            throw new ArgumentException($"No linked folder \"{folderName}\". Linked: {string.Join(", ", linkedFolders().Select(f => f.Label))}.");
                        }

                        cwd = string.IsNullOrWhiteSpace(cwd) ? folder.Path : Path.GetFullPath(Path.Combine(folder.Path, cwd));
                    }

                    ProjectCommand saved;
                    lock (CommandsFileLock)
                    {
                        // Calls run concurrently and Add rewrites the whole file: take turns.
                        saved = commands.Add(projectRoot, name, command, cwd);
                    }

                    return await McpTool.Text($"Saved \"{saved.Name}\" to {saved.SourcePath}.");
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    throw new McpToolException(e.Message);
                }
            }),

        new McpTool(
            "run_command",
            "Run one of the project's saved commands (see list_commands) by name as a Codale background terminal task. " +
            "The user can click its pinned task to watch output in the side pane. Returns the terminal id and the first seconds of output; follow it with read_terminal " +
            "and end it with stop_terminal (codale-terminal). Use this for a saved command; use run_in_terminal for an arbitrary command line.",
            McpTool.Schema(
                [
                    ("name", "string", "The command's name exactly as list_commands shows it; a unique partial name also works."),
                    ("wait_seconds", "integer", "Seconds to wait for early output before returning (default 3, max 60). Raise it for a server that takes a while to print its URL."),
                ],
                "name"),
            async (a, ct) =>
            {
                var command = Resolve(AllCommands(commands, projectRoot, linkedFolders), a.RequiredString("name"));
                return Format(await Call(() => tasks.RunInTerminalAsync(
                    InDirectory(command, runDirectory), command.Name, a.Int("wait_seconds") ?? 3, ct)));
            }),
    ];

    private static Dictionary<(string Session, string Turn), (string? Request, string? Reply, DateTimeOffset? At)> ReadRecallExcerpts(
        string directory, IReadOnlyList<Codale.Search.ProjectKnowledgeIndex.SessionRecall> matches)
    {
        var excerpts = new Dictionary<(string, string), (string?, string?, DateTimeOffset?)>();
        foreach (var session in matches.GroupBy(match => match.Session))
        {
            var wanted = session.Select(match => match.Turn).ToHashSet(StringComparer.Ordinal);
            var log = new FeatureLog(directory, session.Key);
            var pending = new Dictionary<string, (string? Request, string? Reply)>(StringComparer.Ordinal);
            var position = default(LogPosition);
            for (var page = 0; page < 64 && wanted.Count > 0; page++)
            {
                var (next, records) = log.ReadIndexPage(position, 128);
                foreach (var record in records)
                {
                    var chat = ReadText(record, "chat") ?? "";
                    var turn = pending.GetValueOrDefault(chat);
                    switch (ReadText(record, "type"))
                    {
                        case "user":
                            var request = RecallExcerpt(ReadText(record, "text"), 400);
                            if (record.TryGetProperty("steer", out var steer) && steer.ValueKind == JsonValueKind.True)
                                pending[chat] = (turn.Request ?? request, turn.Reply);
                            else
                                pending[chat] = (request, null);
                            break;
                        case "assistant":
                            var reply = RecallExcerpt(ReadText(record, "text"), 1200);
                            if (reply is not null) pending[chat] = (turn.Request, reply);
                            break;
                        case "turnEnd":
                            if (ReadText(record, "turnId") is { } id && wanted.Remove(id))
                                excerpts[(session.Key, id)] = (turn.Request, turn.Reply,
                                    DateTimeOffset.TryParse(ReadText(record, "at"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null);
                            pending.Remove(chat);
                            break;
                    }
                }
                if (next == position) break;
                position = next;
            }
        }
        return excerpts;
    }

    private static string? ReadText(JsonElement record, string key) =>
        record.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? RecallExcerpt(string? text, int limit)
    {
        if (string.IsNullOrWhiteSpace(text) || MemoryCapture.ContainsSecret(text)) return null;
        text = text.Trim();
        return text.Length <= limit ? text : text[..limit].TrimEnd() + "…";
    }

    /// <summary>
    /// The workspace database's memory and secrets. The database is Codale's own, outside the project, and one
    /// process at a time opens it, so a busy answer is reported rather than waited on forever.
    /// </summary>
    private static IReadOnlyList<McpTool> WorkspaceTools(string projectRoot)
    {
        var directory = WorkspaceDb.DirectoryFor(projectRoot);
        var memory = new MemoryStore(directory);
        var todos = new UserTodoStore(directory);

        static async Task<IReadOnlyList<McpContent>> Guarded(Func<string> work)
        {
            try
            {
                return await McpTool.Text(work());
            }
            catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                throw new McpToolException(e.Message);
            }
        }

        static string Show(MemoryNote note)
        {
            var kind = note.Category switch
            {
                "preference" => "User preference",
                "decision" => "Project decision",
                "project-fact" => "Project fact",
                _ => "Saved note",
            };
            return $"{note.Title}\n{kind}\n\n{note.Text.Trim()}\n\nNote ID: {note.Id}";
        }

        return
        [
            new McpTool(
                "memory_save",
                "Remember something about this workspace for later conversations: a decision and why, a convention, where something lives, " +
                "how to build or test, a preference the user stated. Write it so it stands alone later: the rule or fact first, then why, then when it applies; " +
                "name exact commands, paths and tools. Call memory_search first: saving under an existing title, or with near-identical text, updates that note " +
                "instead of adding one, so correct a stale memory by saving it again. Save when the user states or corrects a preference, accepts a decision, " +
                "or you verify a convention by running it; not for the current task's progress, guesses, or anything the code already says.",
                McpTool.Schema(
                    [
                        ("title", "string", "A short name that identifies the note, e.g. \"Test command\"."),
                        ("text", "string", "What to remember, a few sentences at most: fact or rule, then \"Why:\" and \"Applies to:\" when known."),
                        ("tags", "string", "Optional comma-separated tags, e.g. \"build, ci\"."),
                        ("category", "string", "Optional preference, decision or project-fact; only user-stated, explicitly accepted or verified knowledge."),
                    ],
                    "title",
                    "text"),
                (a, _) => Guarded(() =>
                {
                    var text = a.RequiredString("text");
                    if (MemoryCapture.ContainsSecret(text) || MemoryCapture.ContainsSecret(a.RequiredString("title")) || MemoryCapture.ContainsSecret(a.String("tags") ?? "")) throw new ArgumentException("Do not save credentials or secrets in project memory.");
                    var category = a.String("category");
                    if (category is not (null or "preference" or "decision" or "project-fact"))
                        throw new ArgumentException("Memory category must be preference, decision or project-fact.");
                    var note = memory.Save(a.RequiredString("title"), text,
                        a.String("tags")?.Split(',') ?? [], category,
                        new MemorySource(null, "agent-tool", text, DateTimeOffset.UtcNow));
                    return $"Remembered as [{note.Id}].";
                })),

            new McpTool(
                "memory_search",
                "Look up what is known about this workspace. Returns up to three relevant saved memories first, then up to two clearly relevant earlier chat turns " +
                "(with the date, the request, the reply, the matched words and the files read or edited); weak matches are left out, so either part may be empty. " +
                "Pass a few specific keywords (a topic, a command, a tool name), " +
                "not a whole sentence of the task. Check it at the start of a task that depends on project conventions, and before asking the user " +
                "something they may already have told you. If nothing comes back, try one different keyword before concluding nothing is known.",
                McpTool.Schema(
                    [
                        ("query", "string", "What you want to recall."),
                    ],
                    "query"),
                (a, _) => Guarded(() =>
                {
                    var query = a.RequiredString("query");
                    var found = memory.Search(query, 3);
                    var sessions = WorkspaceDb.Use(directory, db =>
                    {
                        using var knowledge = new Codale.Search.ProjectKnowledgeIndex(db);
                        return knowledge.RecallSessions(projectRoot, query, 2);
                    });
                    if (found.Count == 0 && sessions.Count == 0) return "No matching saved memories or indexed chat turns.";

                    var sections = new List<string>();
                    if (found.Count > 0) sections.Add("Saved memories\n" + string.Join("\n\n", found.Select(Show)));
                    if (sessions.Count > 0)
                    {
                        var excerpts = ReadRecallExcerpts(directory, sessions);
                        sections.Add("Indexed chat history (historical context)\n" + string.Join("\n\n", sessions.Select(turn =>
                        {
                            var (request, reply, at) = excerpts.GetValueOrDefault((turn.Session, turn.Turn));
                            reply ??= RecallExcerpt(turn.Reply, 1200);
                            return
                            $"[Session {turn.Session}, turn {turn.Turn}{(at is { } date ? $" · {date:yyyy-MM-dd}" : "")}]\n" +
                            (request is null ? "" : $"User asked: {request}\n") +
                            (reply is null ? "" : $"Assistant reported: {reply}\n") +
                            (turn.Matched.Length == 0 ? "" : $"Matched: {string.Join(", ", turn.Matched)}\n") +
                            (turn.Files.Length == 0 ? "" : "Files: " + string.Join(", ", turn.Files.OrderByDescending(file => file.Edited).Take(8)
                                .Select(file => $"{file.Path} ({(file.Edited ? "edited" : "read")})")));
                        })));
                    }
                    return string.Join("\n\n", sections);
                })),

            new McpTool(
                "memory_list",
                "List every note remembered about this workspace, newest first: id, title and tags, one line each.",
                McpTool.Schema(),
                (_, _) => Guarded(() =>
                {
                    var all = memory.List();
                    return all.Count == 0
                        ? "Nothing remembered yet."
                        : string.Join('\n', all.Select(n => $"[{n.Id}] {n.Title}{(n.Tags.Count > 0 ? $"  ({string.Join(", ", n.Tags)})" : "")}"));
                })),

            new McpTool(
                "memory_forget",
                "Delete a remembered note that is wrong or no longer true. Use the id memory_list or memory_search shows.",
                McpTool.Schema([("id", "string", "The note's id.")], "id"),
                (a, _) => Guarded(() => memory.Forget(a.RequiredString("id")) ? "Forgotten." : "No such note.")),

            new McpTool(
                "todo_list",
                "List unfinished todos added by the user for this workspace, with their ids. Verify and fix relevant items before completing them.",
                McpTool.Schema(),
                (_, _) => Guarded(() =>
                {
                    var items = todos.List();
                    return items.Count == 0 ? "No unfinished todos." : string.Join('\n', items.Select(item => $"[{item.Id}] {item.Text}"));
                })),

            new McpTool(
                "todo_complete",
                "Remove a user todo after verifying it is satisfied and fixing it if needed. Never complete an unfinished or unverified todo.",
                McpTool.Schema([("id", "string", "The todo id from todo_list.")], "id"),
                (a, _) => Guarded(() => todos.Complete(a.RequiredString("id")) ? "Todo completed and removed." : "No such unfinished todo.")),

        ];
    }

    /// <summary>The saved command a name refers to; see <see cref="ProjectCommandRun.Resolve"/>.</summary>
    private static ProjectCommand Resolve(IReadOnlyList<ProjectCommand> all, string name)
    {
        try
        {
            return ProjectCommandRun.Resolve(all, name);
        }
        catch (InvalidOperationException e)
        {
            throw new McpToolException(e.Message);
        }
    }

    /// <summary>The command line, prefixed with a directory change when the entry names a working directory.</summary>
    private static string InDirectory(ProjectCommand command, string runDirectory)
    {
        if (string.IsNullOrWhiteSpace(command.WorkingDirectory) && command.Folder is null)
        {
            return command.Command;
        }

        var dir = ProjectCommandRun.WorkingDirectoryFor(command, runDirectory);
        return $"Set-Location -LiteralPath '{dir.Replace("'", "''")}'; {command.Command}";
    }

    /// <summary>The workspace's terminal tabs: the user's (read-only) and the ones the agent opens for long-running commands.</summary>
    private static IReadOnlyList<McpTool> TerminalTools(ITaskService tasks) =>
    [
        new McpTool(
            "run_in_terminal",
            "Run a command line as a Codale background terminal task, for anything that keeps running or takes long: a dev server, a file watcher, " +
            "a build in watch mode, a long test suite. It stays hidden until the user clicks its pinned task to watch output in the side pane. Returns the terminal id and the first seconds of output; " +
            "then read_terminal to follow it and stop_terminal when you are done with it. The shell tools' background modes " +
            "(run_in_background, &, Start-Job, nohup) are blocked here: use this instead. A quick command that finishes in seconds " +
            "still belongs in the normal shell tool. To run one of the project's saved commands, use run_command (codale-command).",
            McpTool.Schema(
                [
                    ("command", "string", "The command line to run (PowerShell syntax on Windows), started in the project directory, e.g. \"npm run dev\"."),
                    ("name", "string", "Optional short title for the task, e.g. \"dev server\"."),
                    ("wait_seconds", "integer", "Seconds to wait for early output before returning (default 3, max 60). Raise it for a server that takes a while to print its URL."),
                ],
                "command"),
            async (a, ct) => Format(await Call(() => tasks.RunInTerminalAsync(
                a.RequiredString("command"), a.String("name"), a.Int("wait_seconds") ?? 3, ct)))),

        new McpTool(
            "list_terminals",
            "List the terminals in Codale: the user's own (plain shells and commands run from the commands menu) and the background tasks " +
            "you opened with run_in_terminal or run_command, with id, state (running, idle or exited), exit code and the command line. " +
            "Use it to find a terminal id you no longer have, to see what is still running before starting another on the same port, or " +
            "when the user says a command in their terminal failed; then read_terminal to diagnose the output.",
            McpTool.Schema(),
            async (_, ct) =>
            {
                var all = await Call(() => tasks.ListTerminalsAsync(ct));
                return await McpTool.Text(all.Count == 0
                    ? "No terminals open."
                    : string.Join('\n', all.Select(t => $"{t.Id}  {t.State}{(t.ExitCode is { } c ? $" (exit {c})" : "")}  {t.Name}")));
            }),

        new McpTool(
            "read_terminal",
            "Read what a terminal printed, as plain text, with its state and exit code: a background task you started (is the server up, did the " +
            "build finish) or one of the user's (diagnose a failed build, test run or server they ran themselves). Pass the next_offset " +
            "from the previous reply as since to get only newer output; tail_chars caps the size of the reply (default 8000, the end of " +
            "the output is what you usually want).",
            McpTool.Schema(
                [
                    ("id", "string", "The terminal id from run_in_terminal, run_command or list_terminals."),
                    ("since", "integer", "Return only output after this offset: the next_offset from the previous read of this terminal."),
                    ("tail_chars", "integer", "Cap the reply to the last N characters (default 8000)."),
                ],
                "id"),
            async (a, ct) =>
            {
                var since = a.Int("since");
                return Format(await Call(() => tasks.ReadTerminalAsync(a.RequiredString("id"), since, a.Int("tail_chars"), ct)));
            }),

        new McpTool(
            "stop_terminal",
            "Stop the command running in a background terminal task you started (run_in_terminal or run_command), as Ctrl+C would; the task keeps " +
            "its output. Use it when the user is done with a server or watcher you started, and before starting a replacement that needs " +
            "the same port. The user's own terminals cannot be stopped.",
            McpTool.Schema([("id", "string", "The terminal id from run_in_terminal, run_command or list_terminals.")], "id"),
            async (a, ct) => Format(await Call(() => tasks.StopTerminalAsync(a.RequiredString("id"), ct)))),
    ];

    private static async Task<T> Call<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (TaskServiceException e)
        {
            throw new McpToolException(e.Message);
        }
    }

    private static IReadOnlyList<McpContent> Format(TaskSnapshot t)
    {
        var text = new StringBuilder()
            .Append("terminal ").Append(t.Id).Append(" (").Append(t.Name).Append("): ").Append(t.State);

        if (t.ExitCode is { } code)
        {
            text.Append(", exit code ").Append(code);
        }

        text.Append("\nnext_offset: ").Append(t.NextOffset);
        text.Append(t.Output.Length == 0 ? "\n(no output yet)" : "\n--- output ---\n" + t.Output.TrimEnd());
        return [McpContent.FromText(text.ToString())];
    }
}
