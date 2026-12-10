using Codale.Core.Agents;
using Codale.Core.Projects;
using Codale.Workspace;
using Codale.Mcp;
using Codale.Settings;

namespace Codale.App.Services;

/// <summary>
/// Which of Codale's built-in MCP servers a project's agents get: a browser the agent
/// can drive to test and verify what it built, and desktop control (screenshots, mouse,
/// keyboard) for everything a browser cannot reach, and an Android phone (adb) to build and
/// test mobile apps on. Each is Block, CLI Default (the CLI's own equivalent) or Allow (Codale's
/// server). The browser is a global preference that defaults to Allow; desktop and phone control
/// act on real hardware, so they are per project and default to Block. Like <see cref="CliEndpointSettings"/>
/// the values are re-read on every access, so a change applies to the next session start.
/// </summary>
public sealed class McpServerSettings(string projectPath, ApplicationDatabase database, IWorkspaceData data, string? baseDirectory = null)
{
    // Named for what they do, so an agent reading its tool list knows each server's purpose.
    public const string BrowserName = "browser-use";
    public const string ComputerName = "computer-use";
    public const string PhoneName = "phone-use";

    /// <summary>Server names Codale owns in a CLI's config (stale ones are dropped on rewrite), besides <c>codale-*</c>.</summary>
    private static readonly HashSet<string> OwnedNames = [with(StringComparer.Ordinal), BrowserName, ComputerName, PhoneName];

    private const string BrowserKey = "mcp.browser.enabled";
    private const string ComputerKey = "mcp.computer.enabled";
    private const string PhoneKey = "mcp.phone.enabled";

    /// <summary>The Claude CLI's own browser server (Claude in Chrome), switched by <c>--chrome</c> / <c>--no-chrome</c>.</summary>
    public const string ClaudeChromeServer = McpToolPolicy.ClaudeChromeServer;

    /// <summary>The Claude CLI's own desktop-control server, when the user has one.</summary>
    public const string ClaudeComputerServer = McpToolPolicy.ClaudeComputerServer;

    private readonly string _projectPath = projectPath;
    private readonly ApplicationDatabase _database = database;
    private readonly string _worktreeKey = ProjectPaths.InstanceKey(projectPath);
    private readonly McpHostExecutables _hosts = new(baseDirectory ?? AppContext.BaseDirectory, StagingRoot());
    private readonly AgentExtensionSettings _extensions = new(database);

    /// <summary>
    /// Runs the browser sign-in again for a server added in Settings with browser sign-in, keeping its connection. False when
    /// no such server is set up any more (removed, disabled, or not a browser sign-in).
    /// </summary>
    public async Task<bool> ReconnectAsync(string name, CancellationToken ct)
    {
        var server = _extensions.Servers.FirstOrDefault(s => s.Name == name && s.Enabled && s.OAuthConnection is not null);
        if (server is null) return false;
        // The stored tokens are the ones that stopped working: drop them so the sign-in asks the browser again.
        _extensions.ClearMcpLogin(server.OAuthConnection);
        await _extensions.ConnectServerAsync(server, ct);
        return true;
    }

    /// <summary>Allow unless the user changed it; a global preference.</summary>
    public AgentToolMode BrowserMode
    {
        get
        {
            return ParseMode(_database.GetSetting(BrowserKey), AgentToolMode.Allow);
        }
        set
        {
            _database.SetSetting(BrowserKey, FormatMode(value));
        }
    }

    /// <summary>Block unless the user changed it for this project: it acts on the real desktop.</summary>
    public AgentToolMode ComputerMode
    {
        get
        {
            return ParseMode(data.Config.Get(ComputerKey + ":" + _worktreeKey), AgentToolMode.Block);
        }
        set
        {
            data.Config.Set(ComputerKey + ":" + _worktreeKey, FormatMode(value));
        }
    }

    /// <summary>Block unless the user changed it for this project: it acts on a real attached device.</summary>
    public AgentToolMode PhoneMode
    {
        get
        {
            return ParseMode(data.Config.Get(PhoneKey + ":" + _worktreeKey), AgentToolMode.Block);
        }
        set
        {
            data.Config.Set(PhoneKey + ":" + _worktreeKey, FormatMode(value));
        }
    }

    /// <summary>Stored values; "1" and "0" are what the old on/off toggles wrote.</summary>
    internal static AgentToolMode ParseMode(string? stored, AgentToolMode fallback) => McpToolPolicy.ParseMode(stored, fallback);

    internal static string FormatMode(AgentToolMode mode) => McpToolPolicy.FormatMode(mode);

    /// <summary>
    /// The CLI's own browser: on for CLI Default, off for Block, and off for Allow so the agent has one
    /// browser - Codale's. Null leaves the CLI's own setting alone (Allow without Codale's server).
    /// </summary>
    public bool? NativeBrowser() => Native(BrowserMode, BrowserAvailable);

    private static bool? Native(AgentToolMode mode, bool codaleAvailable) => McpToolPolicy.Native(mode, codaleAvailable);

    /// <summary>Claude in Chrome: <c>--chrome</c> / <c>--no-chrome</c>.</summary>
    public bool? ClaudeChrome() => McpToolPolicy.ClaudeChrome(BrowserMode, BrowserAvailable);

    /// <summary>Codex feature flags (<c>-c features.NAME=bool</c>) that carry the Browser Use and Computer Use choices.</summary>
    public IReadOnlyDictionary<string, bool> CodexFeatures() =>
        McpToolPolicy.CodexFeatures(BrowserMode, BrowserAvailable, ComputerMode, ComputerAvailable);

    /// <summary>The Claude CLI's own tools a Block setting takes away (comma-separated), or null.</summary>
    public string? ClaudeDisallowedTools() => McpToolPolicy.ClaudeDisallowedTools(BrowserMode, ComputerMode);

    /// <summary>The three modes in one string, so a session can tell when they changed since it started.</summary>
    public string ModesKey() => McpToolPolicy.ModesKey(BrowserMode, ComputerMode, PhoneMode);

    /// <summary>
    /// What the agent is told about the tools it was given; null when none of them is on. Pass the servers already
    /// computed for the session to skip a second scan.
    /// </summary>
    public string? Directive(IReadOnlyList<McpServerSpec>? servers = null) =>
        McpConfigText.Directive(servers ?? Servers(), BrowserName, ComputerName, PhoneName);

    public bool PhoneAvailable => File.Exists(ExePath("Codale.Mcp.Phone"));

    public bool BrowserAvailable => File.Exists(ExePath("Codale.Mcp.Browser"));

    public bool ComputerAvailable => File.Exists(ExePath("Codale.Mcp.Computer"));

    /// <summary>
    /// Long-running commands are run by Codale itself, so the workspace servers ship with
    /// the app and are not a user preference: without them the agent's own background
    /// shells stay allowed, because blocking them would leave no way to run a dev server.
    /// </summary>
    public bool TasksAvailable => File.Exists(ExePath("Codale.Mcp.Tasks"));

    private bool HasSkills => TasksAvailable && _extensions.Skills.Any(s => s.Enabled);

    private IReadOnlyList<AgentMcpServer> EnabledServers() => [.. _extensions.Servers.Where(s => s.Enabled)];

    private static string ExtensionKey(IReadOnlyList<AgentMcpServer> servers, bool skills) =>
        System.Text.Json.JsonSerializer.Serialize(new { servers, skills });

    public string ExtensionsKey() => ExtensionKey(EnabledServers(), HasSkills);

    public IReadOnlyList<McpServerSpec> ExtensionServers(out string key)
    {
        var enabled = EnabledServers();
        var skills = HasSkills;
        key = ExtensionKey(enabled, skills);
        var servers = enabled.Where(s => s.OAuthConnection is null || TasksAvailable)
            .Select(s => s.ToSpec(s.OAuthConnection is null ? null : RunnablePath("Codale.Mcp.Tasks"), _database.Folder)).ToList();
        if (skills)
        {
            servers.Add(new McpServerSpec
            {
                Name = CodaleServers.Skills,
                Command = RunnablePath("Codale.Mcp.Tasks"),
                Args = ["--server", CodaleServers.Skills],
                PreferDeferred = true,
                AutoApprove = true,
                Env = new Dictionary<string, string> { [CodalePaths.DataRootVariable] = _database.Folder },
            });
        }

        return servers;
    }

    /// <summary>
    /// Codale's workspace servers (<see cref="CodaleServers"/>: panel, command, terminal, memory, todo), each
    /// the same exe started with <c>--server NAME</c> and wired to this chat's pipe. Empty when the exe did not ship.
    /// </summary>
    /// <param name="runDirectory">Where the chat's tasks run; the command list itself is always the project's.</param>
    /// <param name="pushToPanel">For an agent CLI in a terminal, whose tool stream the app cannot read: todos_set and artifact_add are sent over the pipe.</param>
    public IReadOnlyList<McpServerSpec> TaskServerSpecs(string pipeName, string token, string? runDirectory = null, bool pushToPanel = false)
    {
        if (!TasksAvailable)
        {
            return [];
        }

        var command = RunnablePath("Codale.Mcp.Tasks");
        return [.. CodaleServers.All.Select(name => new McpServerSpec
        {
            Name = name,
            Command = command,
            Args = ["--server", name],

            // Codale's own servers: no approval prompt, except for the tools that run commands or save them.
            AutoApprove = true,
            AskTools = CodaleServers.AskTools(name),
            Env = new Dictionary<string, string>
            {
                ["CODALE_TASKS_PIPE"] = pipeName,
                ["CODALE_TASKS_TOKEN"] = token,
                ["CODALE_PROJECT_DIR"] = _projectPath,
                ["CODALE_RUN_DIR"] = runDirectory ?? _projectPath,
                ["CODALE_PANEL_PUSH"] = pushToPanel ? "1" : "0",
                [CodalePaths.DataRootVariable] = CodaleDataRoot(),
            },
        })];
    }

    /// <summary>The CLI's own task-list tools, switched off when todos_set is available so the panel has one source.</summary>
    public const string NativeTodoTools = "TodoWrite,TaskCreate,TaskUpdate,TaskList,TaskGet";

    /// <summary>The PreToolUse hook command that refuses background shells.</summary>
    public string? TasksGuardCommand() => !TasksAvailable
        ? null
        : TasksHook("--pretooluse-hook");

    /// <summary>A hook command line for the tasks exe. Forward slashes and quotes: the CLI runs hooks through a shell that eats backslashes.</summary>
    private string TasksHook(string arguments) => $"\"{RunnablePath("Codale.Mcp.Tasks").Replace('\\', '/')}\" {arguments}";

    /// <summary>Standing instruction that sends long-running commands to the task tools.</summary>
    /// <remarks>
    /// It rides in the system prompt of every request a session makes, so every word is paid
    /// for on each call (at the cache-read price at best): facts only, no rationale.
    /// </remarks>
    public const string TasksDirective =
        "Background shells are refused here (run_in_background, &, Start-Job, nohup). For a dev server, watcher or any command " +
        "that keeps running, call mcp__codale-terminal__run_in_terminal: it opens a terminal tab the user watches (read_terminal follows its output, " +
        "stop_terminal ends it); quick commands run normally. Saved project commands: mcp__codale-command__list_commands, add_command (saves only), " +
        "run_command (runs one by name in a terminal tab). The user's own terminals: list_terminals then read_terminal (read-only). " +
        "Project memory: use codale-memory memory_search before work or repeated questions; automatically memory_save user-stated preferences, " +
        "accepted decisions and verified durable conventions. Search first, update the same title for corrections, memory_forget stale notes. " +
        "Never remember unaccepted suggestions, progress, source-code facts or secrets. Current user instructions override memories. User todos: use codale-todo to list and verify unfinished items; complete only after they are satisfied. " +
        "MANDATORY when a request needs tools: your FIRST action is mcp__codale-panel__todos_set with the whole list (2-6 short steps, one in_progress), " +
        "called again as each step starts and when the last finishes. TodoWrite, TaskCreate and TaskUpdate are off; do not look for them. " +
        "Deliverables that are not project source (report, document, image, data) go to mcp__codale-panel__artifact_add (a path or markdown). " +
        "If these tools are not loaded, load them with one ToolSearch (select:mcp__codale-panel__todos_set,mcp__codale-panel__artifact_add).";

    /// <summary>The directive for a CLI with no ToolSearch (Codex): tool names vary by client, and a missing checklist tool must never block the work.</summary>
    public const string TasksDirectiveGeneric =
        "Background shells are refused here (run_in_background, &, Start-Job, nohup). For a dev server, watcher or any command " +
        "that keeps running, call the codale-terminal run_in_terminal tool: it opens a terminal tab the user watches (read_terminal follows its output, " +
        "stop_terminal ends it); quick commands run normally. Saved project commands: the codale-command list_commands, add_command (saves only) and " +
        "run_command (runs one by name in a terminal tab) tools. The user's own terminals: list_terminals then read_terminal (read-only). " +
        "Project memory: use codale-memory memory_search before work or repeated questions; automatically memory_save user-stated preferences, " +
        "accepted decisions and verified durable conventions. Search first, update the same title for corrections, memory_forget stale notes. " +
        "Never remember unaccepted suggestions, progress, source-code facts or secrets. Current user instructions override memories. User todos: use codale-todo to list and verify unfinished items; complete only after they are satisfied. " +
        "When a request needs tools, report the step list with the codale-panel todos_set tool (2-6 short steps, one in_progress) as each step starts and when the last finishes. " +
        "If todos_set is not available, skip it and do the work anyway: never stop or refuse because a checklist tool is missing. " +
        "Deliverables that are not project source go to the codale-panel artifact_add tool when available.";

    /// <summary>The servers to attach to a session started now; a server whose exe did not ship is left out.</summary>
    public IReadOnlyList<McpServerSpec> Servers()
    {
        var servers = new List<McpServerSpec>();

        if (BrowserMode == AgentToolMode.Allow && BrowserAvailable)
        {
            servers.Add(new McpServerSpec
            {
                Name = BrowserName,
                Command = RunnablePath("Codale.Mcp.Browser"),
                AutoApprove = true,

                // Uploads and script evaluation reach beyond the sandbox, so these still ask.
                AskTools = ["browser_upload", "browser_evaluate"],

                // The project root selects the browser profile and confines browser_upload to that folder.
                Env = new Dictionary<string, string> { ["CODALE_PROJECT_DIR"] = _projectPath, [CodalePaths.DataRootVariable] = CodaleDataRoot() },
            });
        }

        if (ComputerMode == AgentToolMode.Allow && ComputerAvailable)
        {
            servers.Add(new McpServerSpec
            {
                Name = ComputerName,
                Command = RunnablePath("Codale.Mcp.Computer"),
                AutoApprove = true,

                // Looking, moving the pointer and clicking run unasked; typing and key presses can enter commands or data,
                // and opening programs, closing windows and the clipboard reach beyond the screen, so those ask.
                // The chat adds its pipe (WithComputerControl) so Codale can step aside and the pill's Stop works.
                AskTools = ["computer_type", "computer_key", "computer_open", "computer_close_window", "computer_clipboard"],
                Env = new Dictionary<string, string> { [CodalePaths.DataRootVariable] = CodaleDataRoot() },
            });
        }

        if (PhoneMode == AgentToolMode.Allow && PhoneAvailable)
        {
            servers.Add(new McpServerSpec
            {
                Name = PhoneName,
                Command = RunnablePath("Codale.Mcp.Phone"),
                AutoApprove = true,

                // Only what changes or erases device state, writes to it, or runs arbitrary commands asks.
                AskTools = ["phone_install", "phone_uninstall", "phone_clear_data", "phone_push", "phone_shell"],

                // phone_install, phone_push and phone_pull are confined to this folder and refuse without it.
                Env = new Dictionary<string, string> { ["CODALE_PROJECT_DIR"] = _projectPath, [CodalePaths.DataRootVariable] = CodaleDataRoot() },
            });
        }

        return servers;
    }

    /// <summary>
    /// The servers as handed to a CLI in a terminal: each sends its usage instructions at connect
    /// (<see cref="McpInstructions"/>), which the panel's own session gets through its system prompt instead.
    /// </summary>
    private static IReadOnlyList<McpServerSpec> ForTerminal(IReadOnlyList<McpServerSpec> servers) =>
        [.. servers.Select(s => s with
        {
            Env = new Dictionary<string, string>(s.Env ?? new Dictionary<string, string>())
            {
                [McpInstructions.EnvironmentVariable] = "1",
            },
        })];

    /// <summary>Arguments that run a CLI's housekeeping (setup, updates, its own MCP management) rather than a session.</summary>
    private static readonly HashSet<string> NonSessionArgs =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "mcp", "config", "update", "upgrade", "doctor", "install", "migrate-installer", "setup-token", "plugin", "plugins",
        "agents", "models", "changelog", "help", "login", "logout", "auth", "extensions",
        "-v", "--version", "-h", "--help", "--mcp-config", "--additional-mcp-config",
    ];

    /// <summary>True when the prompt line starts an agent CLI session: a known CLI, plain arguments, no housekeeping subcommand.</summary>
    public static bool IsSessionLaunch(string promptLine)
    {
        return Codale.Agents.CliLocator.DetectLaunch(promptLine) is (_, var rest) && rest.IndexOfAny(['|', ';', '&', '<', '>', '`', '$']) < 0 &&
            !rest.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(NonSessionArgs.Contains);
    }

    /// <summary>
    /// For a line typed at a shell prompt that starts an agent CLI session, the command to run instead:
    /// the same launch with Codale's servers attached the way that CLI takes them at startup, so nothing
    /// is written into the project. Null to run the line as typed (other commands, housekeeping
    /// subcommands and pipes).
    /// </summary>
    /// <remarks>
    /// Claude and Codex also publish the active terminal's context telemetry through session-local settings.
    /// Claude: <c>--mcp-config</c>. Copilot: <c>--additional-mcp-config</c>. Codex: <c>-c mcp_servers.*</c> overrides.
    /// Gemini CLI and Qwen Code: a system settings file named by <c>GEMINI_CLI_SYSTEM_SETTINGS_PATH</c> /
    /// <c>QWEN_CODE_SYSTEM_SETTINGS_PATH</c>, built on the machine's own system settings so none are lost.
    /// OpenCode: a config file named by <c>OPENCODE_CONFIG</c>, merged with the user's and project's.
    /// </remarks>
    /// <param name="folders">The workspace's linked folders: Claude and Codex are granted them with <c>--add-dir</c>, as a chat tab's session is.</param>
    public string? RewriteCliLaunch(string promptLine, IReadOnlyList<McpServerSpec> sessionServers, string key, bool powershell, IReadOnlyList<string>? folders = null)
    {
        try
        {
            if (!IsSessionLaunch(promptLine) ||
                Codale.Agents.CliLocator.DetectLaunch(promptLine) is not ({ } cli, var rest))
            {
                return null;
            }

            var servers = ForTerminal(sessionServers);
            if (servers.Count == 0 && cli.Id is not ("claude" or "codex"))
            {
                return null;
            }

            var tail = rest.TrimEnd();
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

            // One --add-dir per linked folder (each with a leading space); both CLIs take the flag repeated.
            var addDirs = string.Concat((folders ?? []).Where(Directory.Exists)
                .Select(folder => " --add-dir " + McpConfigText.Quote(powershell, folder)));

            return cli.Id switch
            {
                // Last, because --mcp-config takes any number of values and would swallow a trailing prompt.
                "claude" => StageClaude(key, servers, tail + addDirs, powershell),
                "copilot" => $"copilot --additional-mcp-config {McpConfigText.Quote(powershell, "@" + Stage("copilot", key, McpConfigText.CopilotConfig(servers)))}{tail}",
                "codex" => $"codex -c {McpConfigText.Quote(powershell, "tui.terminal_title=['session-id']")} " +
                    McpConfigText.CodexOverrides(powershell, servers) +
                    (servers.Count > 0 ? McpConfigText.CodexFeatureOverrides(powershell, CodexFeatures()) : "") + addDirs + tail,
                "gemini" => McpConfigText.WithEnv(powershell, "GEMINI_CLI_SYSTEM_SETTINGS_PATH",
                    StageSettings("gemini", key, servers, Path.Combine(programData, "gemini-cli", "settings.json"), "GEMINI_CLI_SYSTEM_SETTINGS_PATH"),
                    "gemini" + tail),
                "qwen" => McpConfigText.WithEnv(powershell, "QWEN_CODE_SYSTEM_SETTINGS_PATH",
                    StageSettings("qwen", key, servers, Path.Combine(programData, "qwen-code", "settings.json"), "QWEN_CODE_SYSTEM_SETTINGS_PATH"),
                    "qwen" + tail),
                "opencode" => McpConfigText.WithEnv(powershell, "OPENCODE_CONFIG", StageOpenCode(key, servers), "opencode" + tail),
                _ => null,
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Writes a launch config for one CLI session into Codale's staging folder, outside the project.</summary>
    private string Stage(string cli, string key, string content)
    {
        var path = StagedPath(cli, key);
        File.WriteAllText(path, content);
        return path;
    }

    private string StageClaude(string key, IReadOnlyList<McpServerSpec> servers, string tail, bool powershell)
    {
        var settings = System.Text.Json.Nodes.JsonNode.Parse(McpServerSpec.ToClaudeSettings(servers, new ClaudeHookSettings()) ?? "{}")!.AsObject();
        settings["statusLine"] = System.Text.Json.JsonSerializer.SerializeToNode(new
        {
            type = "command",
            command = Codale.Agents.Claude.ClaudeContextProbe.StatusLineCommand(ClaudeTerminalContextPath(key)),
        });
        var settingsPath = Stage("claude-settings", key, settings.ToJsonString());

        var sb = new System.Text.StringBuilder();
        sb.Append("claude");
        sb.Append(tail);
        if (McpServerSpec.ToClaudeConfig(servers) is { } config)
        {
            sb.Append(" --mcp-config ");
            sb.Append(McpConfigText.Quote(powershell, Stage("claude", key, config)));
        }

        sb.Append(" --settings ");
        sb.Append(McpConfigText.Quote(powershell, settingsPath));
        if (ClaudeChrome() is { } chrome)
        {
            sb.Append(chrome ? " --chrome" : " --no-chrome");
        }

        if (ClaudeDisallowedTools() is { } disallowed)
        {
            sb.Append(" --disallowedTools ");
            sb.Append(McpConfigText.Quote(powershell, disallowed));
        }

        return sb.ToString();
    }

    public string ClaudeTerminalContextPath(string key) => StagedPath("claude-context", key);

    /// <summary>One file per project and session: each CLI carries its own pipe and token, so two launches must not share one.</summary>
    private string StagedPath(string cli, string key)
    {
        Directory.CreateDirectory(data.Directory);
        return Path.Combine(data.Directory, $"launch-{key}-{cli}.json");
    }

    /// <summary>Removes what a session's launch staged once the session has ended.</summary>
    public void ClearStaged(string key)
    {
        try
        {
            if (Directory.Exists(data.Directory))
                foreach (var file in Directory.EnumerateFiles(data.Directory, $"launch-{key}-*.json"))
                    File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// A system settings file for Gemini CLI or Qwen Code: the machine's own (where the variable already
    /// points, else the default location) with Codale's servers merged in, since this one replaces it.
    /// </summary>
    private string StageSettings(string cli, string key, IReadOnlyList<McpServerSpec> servers, string defaultSystemPath, string variable)
    {
        var path = StagedPath(cli, key);
        var system = Environment.GetEnvironmentVariable(variable) is { Length: > 0 } set ? set : defaultSystemPath;
        if (File.Exists(system) && !string.Equals(Path.GetFullPath(system), path, StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(system, path, overwrite: true);
        }
        else if (File.Exists(path))
        {
            File.Delete(path);
        }

        MergeServers(path, servers, McpFileFormat.Gemini);
        return path;
    }

    private string StageOpenCode(string key, IReadOnlyList<McpServerSpec> servers)
    {
        var path = StagedPath("opencode", key);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        MergeServers(path, servers, McpFileFormat.OpenCode);
        return path;
    }

    /// <summary>Copilot CLI's MCP document: <c>mcpServers</c> entries of <c>type: local</c> with every tool allowed.</summary>

    /// <summary>
    /// Codex's per-launch config overrides, one <c>-c key=value</c> per field. Values are TOML literal
    /// strings ('...'), so Windows paths need no escaping.
    /// </summary>

    /// <summary>The Browser Use and Computer Use choices as Codex <c>-c features.*</c> overrides, each with a leading space.</summary>

    /// <summary>One argument, quoted for the shell the line was typed into.</summary>

    /// <summary>
    /// Runs <paramref name="command"/> with one environment variable set for it alone. PowerShell sets
    /// variables for the whole shell, so it is taken back when the CLI exits (finally runs on Ctrl+C too).
    /// </summary>

    /// <summary>
    /// Writes <paramref name="servers"/> into the MCP map of a CLI's JSON config,
    /// keeping every other key and every server not owned by Codale. Stale <c>codale-*</c>
    /// entries are dropped; a file Codale created and left empty is deleted.
    /// </summary>
    private static void MergeServers(string path, IReadOnlyList<McpServerSpec> servers, McpFileFormat format)
    {
        try
        {
            var existed = File.Exists(path);
            if (!existed && servers.Count == 0)
            {
                return;
            }

            System.Text.Json.Nodes.JsonObject doc;
            if (existed)
            {
                try
                {
                    doc = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path), documentOptions: new System.Text.Json.JsonDocumentOptions
                    {
                        CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                        AllowTrailingCommas = true,
                    }) as System.Text.Json.Nodes.JsonObject ?? [];
                }
                catch (System.Text.Json.JsonException)
                {
                    // The user's file is malformed; leave it alone rather than overwrite it.
                    return;
                }
            }
            else
            {
                doc = [];
            }

            McpFileMerge.Apply(doc, servers, format, OwnedNames);

            if (doc.Count == 0)
            {
                if (existed)
                {
                    File.Delete(path);
                }

                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, doc.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// A standing instruction for the enabled servers, appended to the agent's system prompt; null when none.
    /// Pass the <paramref name="servers"/> already computed for the session to skip a second scan.
    /// </summary>

    private string ExePath(string name) => _hosts.SourcePath(name);

    /// <summary>
    /// The exe as a spawned agent can launch it. A package's install folder
    /// (WindowsApps) cannot be executed by processes outside the package, and the agent
    /// CLI spawns MCP servers itself (<c>spawn EPERM</c>), so a packaged server is first
    /// copied to a plain folder, once per build, and run from there.
    /// </summary>
    private string RunnablePath(string name) => _hosts.Runnable(name);

    /// <summary>
    /// The global Codale data directory in the user's local application data folder:
    /// <c>%LOCALAPPDATA%\Codale</c>.
    /// </summary>
    public static string CodaleDataRoot() => Codale.Core.Projects.CodalePaths.DataRoot;

    /// <summary>
    /// A physical folder other processes see at the same path. A packaged app's
    /// %LOCALAPPDATA% is virtualised, so it is not that; the package's local cache is.
    /// </summary>
    private static string StagingRoot() => Path.Combine(CodaleDataRoot(), "mcp");
}
