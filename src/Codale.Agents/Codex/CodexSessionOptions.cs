namespace Codale.Agents.Codex;

public sealed record CodexSessionOptions
{
    /// <summary>Working directory for the agent: the project root.</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>The CLI to launch: the located install (npm, ~/.local/bin, PATHEXT) or, failing that, the bare command name.</summary>
    public string Executable { get; init; } = CliLocator.Find("codex") ?? "codex";

    /// <summary>A model id the provider serves, passed per turn. Null uses the CLI default.</summary>
    public string? Model { get; init; }

    /// <summary>Total context size for the selected custom model, when the provider publishes it.</summary>
    public int? ContextWindow { get; init; }

    /// <summary>How hard the model thinks: low, medium, high or xhigh. Null uses the CLI default.</summary>
    public string? Effort { get; init; }

    /// <summary>The efforts turn/start accepts; codex has no "max".</summary>
    private static readonly HashSet<string> AllowedEfforts =
    [
with(StringComparer.Ordinal),         "low", "medium", "high", "xhigh",
    ];

    /// <summary>Anything foreign falls back to the model's own default, matching the Claude driver's clamping.</summary>
    public static string? ClampEffort(string? effort) =>
        effort is { Length: > 0 } && AllowedEfforts.Contains(effort) ? effort : null;

    /// <summary>Start mode, in Codale's cross-CLI vocabulary; mapped to codex approval/sandbox per turn. Null starts in the CLI default.</summary>
    public string? PermissionMode { get; init; } = Codale.Core.Agents.AgentPermissionMode.Default;
    public WorkforceSessionAccess WorkforceAccess { get; init; }

    // Match Codex's own tool-free structured threads, including features enabled through a profile.
    internal static IReadOnlyList<string> ManagerDisabledFeatures { get; } =
    [
        "apps", "browser_use", "browser_use_external", "code_mode", "code_mode_only", "computer_use",
        "context_management", "current_time_reminder", "deferred_executor", "enable_fanout",
        "goals", "hooks", "image_generation", "in_app_browser", "memories", "multi_agent", "multi_agent_v2",
        "plugins", "request_permissions_tool", "shell_snapshot", "shell_tool", "sleep_tool", "standalone_web_search",
        "token_budget", "tool_suggest", "view_image",
    ];

    /// <summary>The modes the rest of the app may hand us; anything else becomes the default.</summary>
    public static string ClampPermissionMode(string mode) => Codale.Core.Agents.AgentPermissionMode.Normalize(mode);

    /// <summary>
    /// Codex runs with no sandbox in every mode. Full never asks; every other mode uses "untrusted",
    /// which asks for everything but a few known-harmless reads, so Codale's approval policy
    /// (read-only in Ask and Plan, writes asked in Interactive and Auto) is the only gate.
    /// </summary>
    public static (string ApprovalPolicy, string SandboxType) PermissionPolicy(string? mode) => ClampPermissionMode(mode ?? "") switch
    {
        "bypassPermissions" or "dontAsk" => ("never", "dangerFullAccess"),
        _ => ("untrusted", "dangerFullAccess"),
    };

    /// <summary>Ask turns request approval for commands, which the host denies in ask mode.</summary>
    public static (string ApprovalPolicy, string SandboxType) AskPolicy => ("untrusted", "dangerFullAccess");

    /// <summary>
    /// The extra folders the agent may work in next to <see cref="WorkingDirectory"/>, read
    /// again for every turn - so a folder added mid-session applies without a restart.
    /// Null means none.
    /// </summary>
    public Func<IReadOnlyList<string>>? AdditionalDirectoriesSource { get; init; }

    /// <summary>
    /// The sandbox policy for a turn. workspaceWrite also lists the extra folders as writable
    /// roots; read-only already reads the whole disk and full access needs no list.
    /// </summary>
    public static object SandboxPolicy(string sandbox, IReadOnlyList<string> writableRoots) =>
        sandbox == "workspaceWrite" && writableRoots.Count > 0
            ? new { type = sandbox, writableRoots }
            : new { type = sandbox };

    /// <summary>Standing instructions for the thread (developer instructions), such as how to use the host's MCP tools.</summary>
    public string? SystemPromptAppend { get; init; }

    /// <summary>Resume an existing conversation (thread) instead of starting a new one.</summary>
    public string? ResumeSessionId { get; init; }

    /// <summary>Request next-prompt predictions after successful turns. Read when the session starts.</summary>
    public bool PromptSuggestions { get; init; }

    /// <summary>
    /// Host-provided MCP servers, passed as <c>-c mcp_servers.*</c> config overrides -
    /// the same rendering the terminal-CLI launcher uses.
    /// </summary>
    public IReadOnlyList<Codale.Core.Agents.McpServerSpec> McpServers { get; init; } = [];

    /// <summary>Codex feature flags to force on or off (<c>-c features.NAME=true|false</c>), such as its own browser and computer use.</summary>
    public IReadOnlyDictionary<string, bool>? Features { get; init; }

    /// <summary>
    /// Web search mode (<c>-c web_search=</c>): "live" fetches current pages, "cached" reads OpenAI's index (the CLI's
    /// default), "disabled" turns it off. Null keeps the configured one.
    /// </summary>
    public string? WebSearch { get; init; }

    /// <summary>
    /// Extra environment variables for the CLI process, layered over the inherited
    /// environment - how a custom API endpoint (OPENAI_BASE_URL and friends) reaches the CLI.
    /// Null leaves the environment untouched.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>
    /// Custom model provider settings for Codex CLI: overrides model_provider, base_url,
    /// env_key, and wire_api via -c flags so Codex connects to the custom endpoint.
    /// </summary>
    public CodexCustomProvider? CustomProvider { get; init; }

    /// <summary>The <c>-c</c> overrides that point Codex at a custom provider; shared with one-shot <c>codex exec</c> runs.</summary>
    internal static IReadOnlyList<string> ProviderArguments(CodexCustomProvider provider)
    {
        static string Literal(string value) => $"'{value}'";
        const string id = "custom";
        return
        [
            "-c", $"model_provider={Literal(id)}",
            "-c", $"model_providers.{id}.name={Literal(provider.Name)}",
            "-c", $"model_providers.{id}.base_url={Literal(provider.BaseUrl)}",
            "-c", $"model_providers.{id}.env_key={Literal(provider.EnvKey)}",
            "-c", $"model_providers.{id}.wire_api={Literal(provider.WireApi)}",
            "-c", $"model_providers.{id}.supports_websockets={(provider.SupportsWebsockets ? "true" : "false")}",
        ];
    }

    /// <summary>Builds the <c>codex app-server</c> argument list. Exposed for the tests that pin it.</summary>
    internal IReadOnlyList<string> BuildArguments()
    {
        // Config overrides come before the subcommand, as the CLI's own docs show.
        var args = new List<string>();

        if (CustomProvider is { } provider)
        {
            args.AddRange(ProviderArguments(provider));
        }

        if (Model is { Length: > 0 } model)
        {
            args.Add("-c");
            args.Add($"model='{model}'");
        }

        if (ContextWindow is > 0)
        {
            args.Add("-c");
            args.Add($"model_context_window={ContextWindow}");
        }

        // Set the default as well as per-turn policies so new and resumed threads
        // cannot silently fall back to Codex's configured sandbox.
        args.Add("-c");
        args.Add(WorkforceAccess == WorkforceSessionAccess.Manager
            ? "sandbox_mode='read-only'" : "sandbox_mode='danger-full-access'");

        if (WorkforceAccess != WorkforceSessionAccess.Default)
            args.AddRange(["-c", "approval_policy='never'"]);

        foreach (var (key, value) in McpOverrides(McpServers))
        {
            args.Add("-c");
            args.Add($"{key}={value}");
        }

        if (WebSearch is "live" or "cached" or "disabled")
        {
            args.Add("-c");
            args.Add($"web_search='{WebSearch}'");
        }

        foreach (var (name, on) in Features ?? new Dictionary<string, bool>())
        {
            args.Add("-c");
            args.Add($"features.{name}={(on ? "true" : "false")}");
        }

        if (WorkforceAccess == WorkforceSessionAccess.Manager)
        {
            foreach (var name in ManagerDisabledFeatures)
                args.AddRange(["-c", $"features.{name}=false"]);
            args.AddRange(["-c", "web_search='disabled'", "-c", "cloud.skills.enabled=false",
                "-c", "skills.include_instructions=false", "-c", "tools.experimental_request_user_input.enabled=false",
                "-c", "tools.update_plan.enabled=false",
                // The model catalog can select a subagent version itself; only this switch overrides it.
                "-c", "agents.enabled=false",
                // The sandbox note describes the manager's own tool-free thread; it reads it as "the team cannot write".
                "-c", "include_permissions_instructions=false"]);
        }
        else if (WorkforceAccess == WorkforceSessionAccess.Specialist)
            args.AddRange(["-c", "features.shell_tool=true"]);

        args.Add("app-server");
        return args;
    }

    /// <summary>
    /// MCP servers as TOML config override pairs: <c>mcp_servers.NAME.command</c>,
    /// <c>.args</c>, <c>.env</c>, and per-server tool approval modes, values as TOML
    /// literal strings. Exposed for the tests.
    /// </summary>
    public static IReadOnlyList<(string Key, string Value)> McpOverrides(IReadOnlyList<Codale.Core.Agents.McpServerSpec> servers) =>
        Codale.Core.Agents.McpConfigText.CodexOverrides(servers);
}

public sealed record CodexCustomProvider(
    string Name,
    string BaseUrl,
    string EnvKey = "OPENAI_API_KEY",
    string WireApi = "responses",
    bool SupportsWebsockets = false);
