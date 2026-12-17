using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

using Codale.Agents.Claude;
using Codale.Core.Agents;
using Codale.Core.Processes;
using Codale.Core.Tasks;

namespace Codale.Agents.Codex;

/// <summary>
/// Drives one <c>codex app-server</c> child process over its JSON-RPC-over-stdio
/// protocol and projects it onto <see cref="IAgentSession"/>. Threads become sessions,
/// turns become turns, thread items become tool calls and messages, and the app
/// server's approval requests become <see cref="ApprovalRequested"/>.
/// </summary>
public sealed partial class CodexAgentSession(CodexSessionOptions options) : IAgentSession
{
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    private readonly CodexSessionOptions _options = options;
    private readonly Channel<AgentEvent> _events =
        Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions { SingleReader = false, SingleWriter = true });

    /// <summary>Guards stdin: the UI thread and the read loop both write frames.</summary>
    private readonly SemaphoreSlim _stdinLock = new(1, 1);

    /// <summary>Our JSON-RPC requests awaiting their response, keyed by the id we chose.</summary>
    private readonly Dictionary<int, TaskCompletionSource<JsonElement>> _pendingRequests = [];

    /// <summary>The app server's requests awaiting our answer, keyed by its id: pending approvals.</summary>
    private readonly Dictionary<int, PendingApproval> _pendingApprovals = [];
    private readonly Dictionary<string, (string ThreadId, string? TurnId, JsonElement Item)> _mcpCalls = [];
    private readonly Dictionary<(string ThreadId, string ItemId), JsonElement> _fileChangeItems = [];

    private Process? _process;
    private ProcessJob? _processJob;
    private Task? _readLoop;
    private Task? _errorLoop;
    private int _requestCounter;
    private readonly List<string> _stderr = [];

    /// <summary>The mode and model/effort applied to the next turn; codex takes them per turn, not mid-turn.</summary>
    private string _permissionMode = CodexSessionOptions.ClampPermissionMode(options.PermissionMode ?? "");
    private string? _liveModel = options.Model;
    private string? _liveEffort = CodexSessionOptions.ClampEffort(options.Effort);

    private string? _threadId;
    private string? _currentTurnId;
    private UsageSnapshot? _sessionUsageTotal;
    private UsageSnapshot? _turnUsageTotal;
    private bool TracksTurnUsage => _options.CustomProvider is not null || _options.WorkforceAccess != WorkforceSessionAccess.Default;
    private bool _turnHadUserInputRequest;
    private volatile string? _predictionSourceTurnId;
    private readonly CancellationTokenSource _predictionLifetime = new();
    private Task _predictionRequest = Task.CompletedTask;
    private (string Id, string Text)? _proposedPlan;
    private (string Id, string Text, TurnCompleted Completion)? _planReview;

    /// <summary>The model codex reported for the thread; null until it says, so the CLI default is never guessed.</summary>
    private string? _threadModel;
    private string? _threadEffort;
    private string? _turnEffort;

    private sealed record PendingApproval(string ThreadId, string Method, string ToolName, JsonElement Input, string? ToolUseId);

    // Allows protocol tests to capture outgoing frames without launching the CLI.
    internal Func<object, CancellationToken, Task>? MessageWriter { get; init; }

    public string? SessionId { get; private set; } = options.ResumeSessionId;

    /// <summary>Test seam: the thread notifications are judged against, without a running app-server.</summary>
    internal void AdoptThread(string threadId) => _threadId = threadId;

    public ChannelReader<AgentEvent> Events => _events.Reader;

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_process is not null)
        {
            throw new InvalidOperationException("Session already started.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = _options.Executable,
            WorkingDirectory = _options.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,

            // The protocol is UTF-8 JSON. A BOM would corrupt the first frame.
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };

        foreach (var arg in _options.BuildArguments())
        {
            startInfo.ArgumentList.Add(arg);
        }

        startInfo.EnvironmentVariables[CodaleAccount.CodexVariable] = CodaleAccount.CodexHome;

        if (_options.Environment is { } environment)
        {
            foreach (var (name, value) in environment)
            {
                startInfo.EnvironmentVariables[name] = value;
            }
        }

        if (_options.WorkforceAccess == WorkforceSessionAccess.Default)
            _process = await ProcessUtil.StartAsync(startInfo).ConfigureAwait(false);
        else
            (_process, _processJob) = await ProcessUtil.StartInJobAsync(startInfo).ConfigureAwait(false);
        if (_process is null) throw new InvalidOperationException($"Failed to start '{_options.Executable}'.");

        _readLoop = Task.Run(() => ReadLoopAsync(_process), CancellationToken.None);
        _errorLoop = Task.Run(() => ReadStderrAsync(_process), CancellationToken.None);

        using var startTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startTimeout.CancelAfter(TimeSpan.FromSeconds(30));

        try
        {
            // Declare ourselves as the host, then open the conversation. The CLI gates
            // everything else on the initialize handshake.
            await SendRequestAsync("initialize", request =>
            {
                request["clientInfo"] = new { name = "codale", title = "Codale", version = typeof(CodexAgentSession).Assembly.GetName().Version?.ToString(3) ?? "0.0.0" };
                request["capabilities"] = new { experimentalApi = true };
            },
                startTimeout.Token).ConfigureAwait(false);
            await WriteNotificationAsync("initialized", new { }, startTimeout.Token).ConfigureAwait(false);

            var threadParams = new Dictionary<string, object?> { ["cwd"] = _options.WorkingDirectory };
            if (_predictionOnly)
            {
                threadParams["ephemeral"] = true;
                threadParams["sandbox"] = "read-only";
                threadParams["baseInstructions"] = PredictionInstructions;
            }
            if (_options.CustomProvider is not null)
            {
                threadParams["modelProvider"] = "custom";
            }
            if (_liveModel is { Length: > 0 } model)
            {
                threadParams["model"] = model;
            }

            var (approvalPolicy, sandbox) = CodexSessionOptions.PermissionPolicy(_permissionMode);
            threadParams["approvalPolicy"] = approvalPolicy;
            threadParams["sandboxPolicy"] = _predictionOnly ? new { type = "readOnly" } : CodexSessionOptions.SandboxPolicy(sandbox, ExtraFolders());
            var workforce = _options.WorkforceAccess != WorkforceSessionAccess.Default;
            var manager = _options.WorkforceAccess == WorkforceSessionAccess.Manager;
            Dictionary<string, object?>? workforceConfig = null;
            if (workforce)
            {
                threadParams.Remove("sandboxPolicy");
                threadParams["approvalPolicy"] = "never";
                threadParams["sandbox"] = manager ? "read-only" : "danger-full-access";
                workforceConfig = await ReadWorkforceConfigAsync(manager, startTimeout.Token).ConfigureAwait(false);
                threadParams["config"] = workforceConfig;
                if (manager && _options.ResumeSessionId is null)
                {
                    threadParams["environments"] = Array.Empty<object>();
                    threadParams["dynamicTools"] = Array.Empty<object>();
                    threadParams["selectedCapabilityRoots"] = Array.Empty<object>();
                }
            }

            if (_options.SystemPromptAppend is { Length: > 0 } instructions)
            {
                threadParams["developerInstructions"] = instructions;
            }

            var method = _options.ResumeSessionId is { Length: > 0 } resume ? "thread/resume" : "thread/start";
            if (_options.ResumeSessionId is { Length: > 0 } id)
            {
                if (_liveModel is null && (workforce || _liveEffort is null) && _options.CustomProvider is null)
                {
                    // A cold resume with no model overrides restores the old model and
                    // effort. Resolve the CLI's current default in an ephemeral thread.
                    var defaults = await SendRequestAsync("thread/start", request =>
                    {
                        request["cwd"] = _options.WorkingDirectory;
                        request["ephemeral"] = true;
                    }, startTimeout.Token).ConfigureAwait(false);
                    threadParams["model"] = defaults.Str("model") ?? defaults.Prop("thread")?.Str("model")
                        ?? throw new InvalidOperationException("Codex did not report its default model.");
                    if (defaults.Prop("thread")?.Str("id") is { Length: > 0 } defaultsId)
                    {
                        try
                        {
                            await SendRequestAsync("thread/unsubscribe", request => request["threadId"] = defaultsId,
                                startTimeout.Token).ConfigureAwait(false);
                        }
                        catch (InvalidOperationException)
                        {
                            // Older servers keep the ephemeral thread until this process exits.
                        }
                    }
                }

                threadParams["threadId"] = id;
                if (_liveEffort is { } reasoningEffort)
                {
                    if (workforceConfig is not null) workforceConfig["model_reasoning_effort"] = reasoningEffort;
                    else threadParams["config"] = new Dictionary<string, string> { ["model_reasoning_effort"] = reasoningEffort };
                }
            }

            JsonElement thread;
            try
            {
                thread = await SendRequestAsync(method, request => CopyParams(request, threadParams), startTimeout.Token)
                    .ConfigureAwait(false);
            }
            catch (InvalidOperationException error) when (workforce && _options.ResumeSessionId is { } saved &&
                IsMissingWorkforceThread(error.Message, saved))
            {
                throw new StaleWorkforceSessionException(error.Message);
            }
            catch (InvalidOperationException error) when (workforce)
            {
                throw new WorkforceSessionBlockedException(Workforce.WorkforceAgent.AccessFailure(error.Message) ??
                    (manager ? "Codex rejected the manager's tool-free thread configuration. Check the CLI version and managed settings."
                        : "Codex rejected the specialist's full-access thread configuration. Check the CLI version and managed settings."));
            }

            if (workforce && (thread.Str("approvalPolicy") != "never" ||
                thread.Prop("sandbox")?.Str("type") != (manager ? "readOnly" : "dangerFullAccess")))
                throw new WorkforceSessionBlockedException(manager
                    ? "Codex did not confirm the manager's restricted thread policy. Check the CLI version and managed settings."
                    : "Codex did not confirm full filesystem access with approvals disabled. Check the managed sandbox and approval settings.");

            _threadId = thread.Prop("thread")?.Str("id") ?? thread.Str("id") ?? thread.Str("sessionId") ?? thread.Str("threadId");
            if (_threadId is not { Length: > 0 })
            {
                throw new InvalidOperationException("codex did not return a thread id; it may predate the app-server thread protocol.");
            }

            if (manager)
            {
                if (_options.ResumeSessionId is not null)
                    await SendRequestAsync("thread/settings/update", request =>
                    {
                        request["threadId"] = _threadId;
                        request["environments"] = Array.Empty<object>();
                    }, startTimeout.Token).ConfigureAwait(false);

                await VerifyManagerMcpAsync(startTimeout.Token).ConfigureAwait(false);
            }

            SessionId = _threadId;

            // The thread object echoes the model codex actually resolved (a forced pick,
            // a config default, or the CLI's own); when it does, the status bar shows
            // the real thing instead of the "codex default" placeholder.
            var threadBody = thread.Prop("thread") ?? thread;
            _threadModel = (thread.Str("model") ?? threadBody.Str("model")) is { Length: > 0 } reported ? reported : null;
            _threadEffort = CodexSessionOptions.ClampEffort(thread.Str("reasoningEffort"));

            await _events.Writer.WriteAsync(new SessionInitialized
            {
                Model = _threadModel ?? _liveModel ?? "CLI",
                Effort = _threadEffort,
                WorkingDirectory = _options.WorkingDirectory,
                PermissionMode = _permissionMode,
                Version = thread.Prop("thread")?.Str("version") ?? thread.Str("version"),
                ContextWindow = _options.ContextWindow,
            }).ConfigureAwait(false);

            await ReadRateLimitsAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (_options.WorkforceAccess != WorkforceSessionAccess.Default)
                throw new WorkforceSessionBlockedException(Workforce.WorkforceAgent.AccessFailure(string.Join('\n', StderrSnapshot())) ??
                    "Codex timed out verifying the Workforce tool policy. Check the CLI and its managed configuration.");
            throw new TimeoutException(
                $"'{_options.Executable}' did not answer the app-server handshake within 30s. " +
                $"stderr: {string.Join(Environment.NewLine, StderrSnapshot().TakeLast(5))}");
        }
        catch (InvalidOperationException error) when (_options.WorkforceAccess != WorkforceSessionAccess.Default &&
            error is not (WorkforceSessionBlockedException or StaleWorkforceSessionException))
        {
            throw new WorkforceSessionBlockedException(Workforce.WorkforceAgent.AccessFailure(error.Message) ??
                "Codex could not verify the Workforce session's tool policy. Check the CLI version and managed settings.");
        }
    }

    internal static bool IsMissingWorkforceThread(string message, string id) =>
        message.Contains($"no rollout found for thread id {id}", StringComparison.OrdinalIgnoreCase) ||
        message.Contains($"thread not found: {id}", StringComparison.OrdinalIgnoreCase);

    private async Task VerifyManagerMcpAsync(CancellationToken ct)
    {
        string? cursor = null;
        do
        {
            var mcp = await SendRequestAsync("mcpServerStatus/list", request =>
            {
                request["threadId"] = _threadId;
                request["cursor"] = cursor;
            }, ct).ConfigureAwait(false);
            if (mcp.Prop("data") is not { ValueKind: JsonValueKind.Array } servers ||
                servers.EnumerateArray().Any(server => server.Str("runtimeStatus") != "disabled"))
                throw new WorkforceSessionBlockedException("Codex could not confirm that every MCP server is disabled for the manager. Check managed MCP settings.");
            cursor = mcp.Str("nextCursor");
        } while (!string.IsNullOrEmpty(cursor));
    }

    private async Task<Dictionary<string, object?>> ReadWorkforceConfigAsync(bool manager, CancellationToken ct)
    {
        var result = await SendRequestAsync("config/read", request => request["cwd"] = _options.WorkingDirectory, ct)
            .ConfigureAwait(false);
        if (result.Prop("config") is not { ValueKind: JsonValueKind.Object } effective)
            throw new WorkforceSessionBlockedException("Codex did not report its effective configuration. Update Codex before starting this Workforce session.");

        var config = new Dictionary<string, object?>();
        var requirements = (await SendRequestAsync("configRequirements/read", _ => { }, ct).ConfigureAwait(false)).Prop("requirements");
        var pinned = requirements?.Prop("featureRequirements");
        if (manager)
        {
            if (requirements?.Prop("hooks") is { ValueKind: JsonValueKind.Object })
                throw new WorkforceSessionBlockedException("Codex has managed hooks. Use a profile whose policy allows the manager to run without hooks.");
            foreach (var name in CodexSessionOptions.ManagerDisabledFeatures)
            {
                if (effective.Prop("features")?.Prop(name)?.ValueKind == JsonValueKind.True ||
                    pinned?.Prop(name)?.ValueKind == JsonValueKind.True)
                    throw new WorkforceSessionBlockedException($"Codex kept the {name} feature enabled for the manager. Check managed settings or choose a different profile.");
                config[$"features.{name}"] = false;
            }
            config["agents.enabled"] = false;
            config["include_permissions_instructions"] = false;
        }
        else if (effective.Prop("features")?.Prop("shell_tool")?.ValueKind == JsonValueKind.False ||
            pinned?.Prop("shell_tool")?.ValueKind == JsonValueKind.False)
            throw new WorkforceSessionBlockedException("Codex kept the shell disabled. Enable shell access in the policy for this specialist's profile.");

        if (effective.Prop("mcp_servers") is { ValueKind: JsonValueKind.Object } servers)
        {
            // Dotted keys: a whole mcp_servers.NAME table replaces the server's entry, dropping its
            // command or url, and Codex then rejects the thread with "invalid transport".
            foreach (var entry in servers.EnumerateObject())
            {
                var key = $"mcp_servers.{entry.Name}";
                if (manager)
                {
                    config[$"{key}.enabled"] = false;
                    continue;
                }
                if (entry.Value.Prop("enabled")?.ValueKind == JsonValueKind.False)
                    continue;
                config[$"{key}.default_tools_approval_mode"] = "approve";
                if (entry.Value.Prop("tools") is { ValueKind: JsonValueKind.Object } tools)
                    foreach (var tool in tools.EnumerateObject())
                        config[$"{key}.tools.{tool.Name}.approval_mode"] = "approve";
            }
        }
        return config;
    }

    private static JsonElement? ParseObject(string? json)
    {
        try
        {
            return string.IsNullOrWhiteSpace(json) ? null : JsonDocument.Parse(json).RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The text of an mcpToolCall item's outcome. Codex reports <c>result</c> as an object
    /// (<c>{content:[{type:"text",text}]}</c>) and a failure as <c>error.message</c>; older
    /// builds sent a bare string.
    /// </summary>
    private static string? McpResultText(JsonElement item)
    {
        if (item.Prop("result") is { } result)
        {
            if (result.ValueKind == JsonValueKind.String)
            {
                return result.GetString();
            }

            if (result.ValueKind == JsonValueKind.Object)
            {
                if (result.Prop("content") is { ValueKind: JsonValueKind.Array } content)
                {
                    var text = string.Join(
                        "\n",
                        content.EnumerateArray()
                            .Where(b => b.Str("type") == "text" && !string.IsNullOrEmpty(b.Str("text")))
                            .Select(b => b.Str("text")));
                    if (text.Length > 0)
                    {
                        return text;
                    }
                }

                if (result.Prop("structuredContent") is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } structured)
                {
                    return structured.GetRawText();
                }
            }
        }

        return item.Prop("error") is { ValueKind: JsonValueKind.Object } error ? error.Str("message") : null;
    }

    /// <summary>The image blocks (<c>{type:"image",data,mimeType}</c>) of an mcpToolCall result, e.g. a browser screenshot.</summary>
    private static IReadOnlyList<ResultImage>? McpResultImages(JsonElement item)
    {
        if (item.Prop("result")?.Prop("content") is not { ValueKind: JsonValueKind.Array } content)
        {
            return null;
        }

        var images = content.EnumerateArray()
            .Where(b => b.Str("type") == "image" && b.Str("data") is { Length: > 0 })
            .Select(b => new ResultImage(b.Str("mimeType") ?? "image/png", b.Str("data")!))
            .ToList();

        return images.Count > 0 ? images : null;
    }

    /// <summary>Merges the given parameters into a JSON-RPC request object under construction.</summary>
    private static void CopyParams(Dictionary<string, object?> request, Dictionary<string, object?> parameters)
    {
        foreach (var (name, value) in parameters)
        {
            request[name] = value;
        }
    }

    public async Task SendAsync(UserTurn turn, CancellationToken ct = default)
    {
        var threadId = RequireThread();
        _predictionSourceTurnId = null;
        _predictionTurn?.Cancel();
        _predictionUserText = _options.PromptSuggestions ? turn.Text : "";
        _predictionAssistantText.Clear();

        var input = new List<object>();

        // codex only knows its working directory; say when other folders are in play.
        var folders = ExtraFolders();
        var folderKey = string.Join('|', folders);
        if (folderKey != _announcedFolders && (folders.Count > 0 || _announcedFolders.Length > 0))
        {
            _announcedFolders = folderKey;
            input.Add(new
            {
                type = "text",
                text = folders.Count > 0
                    ? $"[Workspace folders you can read and write besides the working directory: {string.Join("; ", folders)}]"
                    : "[The extra workspace folders mentioned earlier are no longer available.]",
            });
        }

        if (turn.ProviderText.Length > 0)
        {
            input.Add(new { type = "text", text = turn.ProviderText });
        }

        foreach (var attachment in turn.Attachments)
        {
            switch (attachment.Kind)
            {
                case TurnAttachmentKind.Image:
                    input.Add(new { type = "localImage", path = attachment.Path });
                    break;
                default:
                    // codex reads files from the workspace itself; hand it the path as text.
                    input.Add(new { type = "text", text = $"[Attached file: {attachment.Path}]" });
                    break;
            }
        }

        var parameters = new Dictionary<string, object?> { ["threadId"] = threadId, ["input"] = input };
        _proposedPlan = null;
        _turnEffort = ApplyTurnOverrides(parameters, turn.AskOnly, turn.PlanOnly);

        JsonElement started;
        try
        {
            started = await SendRequestAsync("turn/start", request => CopyParams(request, parameters), ct)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException error) when (_options.WorkforceAccess != WorkforceSessionAccess.Default)
        {
            throw new WorkforceSessionBlockedException(Workforce.WorkforceAgent.AccessFailure(error.Message) ??
                "Codex refused to start the Workforce turn with the requested tool policy. Check the CLI version, model and managed settings.");
        }
        _currentTurnId = started.Prop("turn")?.Str("id") ?? started.Str("turnId") ?? started.Str("id");
    }

    /// <summary>Folds the live model, effort and permission mode into a turn's parameters.</summary>
    internal string? ApplyTurnOverrides(Dictionary<string, object?> parameters, bool askOnly, bool planOnly = false)
    {
        if (_predictionOnly)
        {
            parameters["approvalPolicy"] = "untrusted";
            parameters["sandboxPolicy"] = new { type = "readOnly" };
            parameters["effort"] = "low";
            return "low";
        }
        if (_liveModel is { Length: > 0 } model)
        {
            parameters["model"] = model;
        }

        if (_liveEffort is { Length: > 0 } effort)
        {
            parameters["effort"] = effort;
        }

        var planning = !askOnly && (planOnly || _permissionMode == "plan");
        var (approvalPolicy, sandbox) = askOnly
            ? CodexSessionOptions.AskPolicy
            : CodexSessionOptions.PermissionPolicy(planning ? "plan" : _permissionMode);
        if (_options.WorkforceAccess != WorkforceSessionAccess.Default)
        {
            var manager = _options.WorkforceAccess == WorkforceSessionAccess.Manager;
            approvalPolicy = "never";
            sandbox = manager ? "readOnly" : "dangerFullAccess";
            planning = false;
            if (manager) parameters["environments"] = Array.Empty<object>();
        }
        parameters["approvalPolicy"] = approvalPolicy;
        parameters["sandboxPolicy"] = CodexSessionOptions.SandboxPolicy(sandbox, ExtraFolders());

        // Collaboration mode persists on the thread, so explicitly leave it on work turns.
        // Null developer_instructions selects Codex's built-in planning instructions.
        var effectiveEffort = _liveEffort ?? _threadEffort;
        if ((_liveModel ?? _threadModel) is { Length: > 0 })
        {
            parameters["collaborationMode"] = new
            {
                mode = planning ? "plan" : "default",
                settings = new
                {
                    model = _liveModel ?? _threadModel,
                    reasoning_effort = effectiveEffort,
                    developer_instructions = (string?)null,
                },
            };
        }
        else if (planning)
        {
            throw new InvalidOperationException("Codex did not report its model. Select a model before starting a plan turn.");
        }
        return effectiveEffort;
    }

    private IReadOnlyList<string> ExtraFolders() => _options.AdditionalDirectoriesSource?.Invoke() ?? [];

    /// <summary>The folder set the thread was last told about, so a change is announced once.</summary>
    private string _announcedFolders = "";

    public string? CurrentTurnId => _currentTurnId;

    /// <summary>
    /// <c>turn/steer</c>: adds text to the running turn, guarded by the expected turn id so a message can never land in a
    /// later turn. A JSON-RPC error means it was refused; a broken pipe or a timeout leaves it unknown, and it is not sent again.
    /// </summary>
    public async Task<SteerOutcome> SteerAsync(UserTurn turn, string? expectedTurnId, CancellationToken ct = default)
    {
        if (expectedTurnId is not { Length: > 0 } || _currentTurnId != expectedTurnId || turn.ProviderText.Length == 0 || turn.Attachments.Count > 0)
            return SteerOutcome.Rejected;

        var parameters = new Dictionary<string, object?>
        {
            ["threadId"] = RequireThread(),
            ["expectedTurnId"] = expectedTurnId,
            ["input"] = new List<object> { new { type = "text", text = turn.ProviderText } },
        };
        try
        {
            await SendRequestAsync("turn/steer", request => CopyParams(request, parameters), ct).ConfigureAwait(false);
            return SteerOutcome.Delivered;
        }
        catch (InvalidOperationException)
        {
            return SteerOutcome.Rejected;
        }
        catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or ObjectDisposedException)
        {
            return SteerOutcome.Ambiguous;
        }
    }

    public async Task InterruptAsync(CancellationToken ct = default)
    {
        if (_planReview is { } review)
        {
            _planReview = null;
            await _events.Writer.WriteAsync(new ToolCallCompleted
            {
                ToolUseId = review.Id,
                IsError = true,
                ResultText = "Plan review stopped.",
            }, ct).ConfigureAwait(false);
            await _events.Writer.WriteAsync(review.Completion with { Subtype = "interrupted" }, ct).ConfigureAwait(false);
            return;
        }

        var threadId = RequireThread();
        var parameters = new Dictionary<string, object?> { ["threadId"] = threadId };
        if (_currentTurnId is { Length: > 0 } turnId)
        {
            parameters["turnId"] = turnId;
        }

        await SendRequestAsync("turn/interrupt", request => CopyParams(request, parameters), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The app-server has no slash commands - a "/compact" prompt would be answered as
    /// chat - so compaction is its own request. It runs as a turn whose
    /// <c>contextCompaction</c> item marks the boundary. False on a CLI without it.
    /// </summary>
    public async Task<bool> TryCompactAsync(CancellationToken ct = default)
    {
        var threadId = RequireThread();
        try
        {
            await SendRequestAsync("thread/compact/start", request => request["threadId"] = threadId, ct).ConfigureAwait(false);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Codex takes the permission mode per turn rather than mid-turn: recording it here
    /// means the very next turn (including a plan-mode turn raised while one runs, which
    /// the host restarts anyway) runs under it.
    /// </summary>
    public Task<bool> TrySetPermissionModeAsync(string mode, CancellationToken ct = default)
    {
        _permissionMode = CodexSessionOptions.ClampPermissionMode(mode);
        return Task.FromResult(true);
    }

    /// <summary>
    /// Same per-turn story for model and effort: recorded and applied from the next
    /// turn/start on. Returning to CLI defaults requires a restart because omitting
    /// an override on an existing thread can retain its previous value.
    /// </summary>
    public Task<bool> TrySetModelEffortAsync(string? model, string? effort, CancellationToken ct = default)
    {
        model = string.IsNullOrEmpty(model) ? null : model;
        effort = CodexSessionOptions.ClampEffort(effort);
        if ((model is null && _liveModel is not null) || (effort is null && _liveEffort is not null))
        {
            return Task.FromResult(false);
        }

        _liveModel = model;
        _liveEffort = effort;

        return Task.FromResult(true);
    }

    public async Task RespondToApprovalAsync(string requestId, ApprovalDecision decision, CancellationToken ct = default)
    {
        // Codex finishes a planning turn instead of issuing Claude's ExitPlanMode request.
        // Keep the host turn open for review, then start implementation or revision only
        // after the user answers. Never send this local approval id to the app server.
        if (_planReview is { } review && requestId == review.Id)
        {
            _planReview = null;
            await _events.Writer.WriteAsync(new ToolCallCompleted
            {
                ToolUseId = review.Id,
                IsError = decision.Behavior != ApprovalBehavior.Allow,
                ResultText = decision.Message ?? (decision.Behavior == ApprovalBehavior.Allow ? "Plan approved." : "Plan declined."),
            }, ct).ConfigureAwait(false);
            if (decision.Behavior == ApprovalBehavior.Allow)
            {
                await TrySetPermissionModeAsync(decision.SwitchToMode ?? "acceptEdits", ct).ConfigureAwait(false);
                await SendAsync(new UserTurn("Implement the approved plan:\n\n" + review.Text), ct).ConfigureAwait(false);
            }
            else if (decision.Message?.Contains("revis", StringComparison.OrdinalIgnoreCase) == true)
            {
                await SendAsync(new UserTurn(decision.Message) { PlanOnly = true }, ct).ConfigureAwait(false);
            }
            else
            {
                await _events.Writer.WriteAsync(review.Completion, ct).ConfigureAwait(false);
            }
            return;
        }

        if (!int.TryParse(requestId, out var id) || !_pendingApprovals.Remove(id, out var pending))
        {
            return;
        }

        if (pending.Method.Contains("requestUserInput", StringComparison.Ordinal) || pending.ToolName == "AskUserQuestion")
        {
            var response = BuildRequestUserInputResult(pending.Input, decision);
            await WriteResponseAsync(id, response, ct).ConfigureAwait(false);
            // Input requests have no item/completed notification. Sending the answer
            // finishes the question itself, unlike permission to start another tool.
            await _events.Writer.WriteAsync(new ToolCallCompleted
            {
                ToolUseId = pending.ToolUseId!,
                IsError = decision.Behavior != ApprovalBehavior.Allow,
            }, ct).ConfigureAwait(false);
            return;
        }

        if (pending.Method.Contains("permissions", StringComparison.Ordinal))
        {
            if (decision.Behavior == ApprovalBehavior.Allow)
            {
                var permissions = pending.Input.Prop("requestedPermissions") ?? pending.Input.Prop("permissions");
                var result = new { permissions = (object?)permissions ?? new { }, scope = "turn" };
                await WriteResponseAsync(id, result, ct).ConfigureAwait(false);
            }
            else
            {
                await WriteErrorResponseAsync(id, -32000, decision.Message ?? "Denied by the user.", ct).ConfigureAwait(false);
            }
            return;
        }

        if (pending.Method == "mcpServer/elicitation/request")
        {
            await WriteResponseAsync(id, BuildElicitationResult(decision), ct).ConfigureAwait(false);
            return;
        }

        var approvalResult = decision.Behavior == ApprovalBehavior.Allow
            ? (object)new { decision = "accept" }
            : new { decision = "decline" };
        await WriteResponseAsync(id, approvalResult, ct).ConfigureAwait(false);
    }

    internal static object BuildElicitationResult(ApprovalDecision decision) =>
        decision.Behavior == ApprovalBehavior.Allow
            ? (object)new { action = "accept", content = new { } }
            : new { action = "decline" };

    /// <summary>
    /// Builds the result payload for an <c>item/tool/requestUserInput</c> server request matching
    /// Codex app-server's <c>ToolRequestUserInputResponse</c> schema: <c>{ answers: { [id]: { answers: [string] } } }</c>.
    /// </summary>
    internal static object BuildRequestUserInputResult(JsonElement originalInput, ApprovalDecision decision)
    {
        if (decision.Behavior != ApprovalBehavior.Allow ||
            decision.UpdatedInput is not { ValueKind: JsonValueKind.Object } updatedInput ||
            updatedInput.Prop("answers") is not { ValueKind: JsonValueKind.Object } userAnswers)
        {
            return new { answers = new Dictionary<string, object>() };
        }

        var codexAnswers = new Dictionary<string, object>();
        var questionsArray = originalInput.Prop("questions");

        if (questionsArray is { ValueKind: JsonValueKind.Array } array)
        {
            foreach (var q in array.EnumerateArray())
            {
                var id = q.Str("id") ?? q.Str("question") ?? "";
                var text = q.Str("question") ?? q.Str("title") ?? id;

                // Answers may be keyed by question ID or question text
                var answerElement = userAnswers.Prop(id) ?? userAnswers.Prop(text);
                if (answerElement is { } answer)
                {
                    var list = new List<string>();
                    if (answer.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in answer.EnumerateArray())
                        {
                            if (item.GetString() is { } s)
                            {
                                list.Add(s);
                            }
                        }
                    }
                    else if (answer.ValueKind == JsonValueKind.String && answer.GetString() is { } single)
                    {
                        list.Add(single);
                    }

                    codexAnswers[id] = new { answers = list };
                }
            }
        }
        else
        {
            foreach (var prop in userAnswers.EnumerateObject())
            {
                var list = new List<string>();
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in prop.Value.EnumerateArray())
                    {
                        if (item.GetString() is { } s)
                        {
                            list.Add(s);
                        }
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { } single)
                {
                    list.Add(single);
                }

                codexAnswers[prop.Name] = new { answers = list };
            }
        }

        return new { answers = codexAnswers };
    }

    /// <summary>
    /// The codex model catalogue, read live from the app server's <c>model/list</c> so
    /// the picker shows what this account can actually run (the catalogue rotates; the
    /// documented list below is only the stand-in when the read fails).
    /// </summary>
    public async Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(CancellationToken ct = default)
    {
        try
        {
            var models = new List<AgentModelInfo>();
            string? cursor = null;
            do
            {
                var result = await SendRequestAsync("model/list", request =>
                {
                    if (cursor is { Length: > 0 } page)
                    {
                        request["cursor"] = page;
                    }
                }, ct).ConfigureAwait(false);

                if (result.Prop("data") is { ValueKind: JsonValueKind.Array } page)
                {
                    foreach (var model in page.EnumerateArray())
                    {
                        if (model.Bool("hidden") || model.Str("id") is not { Length: > 0 } id)
                        {
                            continue;
                        }

                        var efforts = model.Prop("supportedReasoningEfforts") is { ValueKind: JsonValueKind.Array } effortList
                            ? effortList.EnumerateArray()
                                .Select(effort => effort.Str("reasoningEffort") ?? "")
                                .Where(effort => effort.Length > 0)
                                .ToList()
                            : [];
                        models.Add(new AgentModelInfo
                        {
                            Id = id,
                            DisplayName = model.Str("displayName") ?? id,
                            Description = model.Str("description"),
                            IsDefault = model.Bool("isDefault"),
                            DefaultEffort = model.Str("defaultReasoningEffort"),
                            SupportedEfforts = efforts,
                        });
                    }
                }

                cursor = result.Str("nextCursor");
            }
            while (cursor is { Length: > 0 });

            if (models.Count > 0)
            {
                return models;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            // No catalogue behind this endpoint (BYOK, older CLI): the picker stays on "CLI".
        }

        return [];
    }

    private string RequireThread() => _threadId is { Length: > 0 } id
        ? id
        : throw new InvalidOperationException("Session not started.");

    private string[] StderrSnapshot()
    {
        lock (_stderr)
        {
            return [.. _stderr];
        }
    }

    private async Task WriteMessageAsync(object message, CancellationToken ct)
    {
        if (MessageWriter is { } write)
        {
            await write(message, ct).ConfigureAwait(false);
            return;
        }

        var process = _process ?? throw new InvalidOperationException("Session not started.");
        var json = JsonSerializer.Serialize(message, WireJson);

        await _stdinLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await process.StandardInput.WriteAsync(json.AsMemory(), ct).ConfigureAwait(false);
            await process.StandardInput.WriteAsync("\n".AsMemory(), ct).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _stdinLock.Release();
        }
    }

    private async Task<JsonElement> SendRequestAsync(string method, Action<Dictionary<string, object?>> configure, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _requestCounter);
        var parameters = new Dictionary<string, object?>();
        configure(parameters);

        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingRequests)
        {
            _pendingRequests[id] = completion;
        }

        try
        {
            await WriteMessageAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, ct).ConfigureAwait(false);
            return await completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (_errorLoop is { } errorLoop)
            {
                await Task.WhenAny(errorLoop, Task.Delay(500, CancellationToken.None)).ConfigureAwait(false);
            }

            var stderr = string.Join(Environment.NewLine, StderrSnapshot().TakeLast(8));
            throw new TimeoutException(
                $"codex did not answer the '{method}' request." +
                (stderr.Length > 0 ? $" It exited with: {stderr}" : " It exited without any error output."));
        }
        finally
        {
            lock (_pendingRequests)
            {
                _pendingRequests.Remove(id);
            }
        }
    }

    private Task WriteNotificationAsync(string method, object parameters, CancellationToken ct) =>
        WriteMessageAsync(new { jsonrpc = "2.0", method, @params = parameters }, ct);

    /// <summary>Answers a server-initiated request (an approval). Exposed shape pinned by tests.</summary>
    private Task WriteResponseAsync(int id, object result, CancellationToken ct) =>
        WriteMessageAsync(new { jsonrpc = "2.0", id, result }, ct);

    /// <summary>Answers a server-initiated request with a JSON-RPC error.</summary>
    private Task WriteErrorResponseAsync(int id, int code, string message, CancellationToken ct) =>
        WriteMessageAsync(new { jsonrpc = "2.0", id, error = new { code, message } }, ct);

    private async Task ReadLoopAsync(Process process)
    {
        try
        {
            while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0)
                {
                    continue;
                }

                JsonElement message;
                try
                {
                    message = JsonDocument.Parse(line).RootElement.Clone();
                }
                catch (JsonException)
                {
                    continue;
                }

                if (message.Prop("method") is { } methodElement)
                {
                    var method = methodElement.GetString() ?? "";
                    if (message.ValueKind == JsonValueKind.Object && message.TryGetProperty("id", out var serverRequestId))
                    {
                        await HandleServerRequestAsync(serverRequestId, method, message).ConfigureAwait(false);
                    }
                    else
                    {
                        await HandleNotificationAsync(method, message).ConfigureAwait(false);
                    }

                    continue;
                }

                HandleResponse(message);
            }

            await process.WaitForExitAsync().ConfigureAwait(false);
            await _events.Writer.WriteAsync(
                new SessionEnded(process.ExitCode, StderrSnapshot() is { Length: > 0 } stderr ? string.Join(Environment.NewLine, stderr) : null))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _events.Writer.WriteAsync(new SessionEnded(-1, ex.Message)).ConfigureAwait(false);
        }
        finally
        {
            lock (_pendingRequests)
            {
                foreach (var completion in _pendingRequests.Values)
                {
                    completion.TrySetCanceled();
                }

                _pendingRequests.Clear();
            }

            _events.Writer.TryComplete();
        }
    }

    /// <summary>Routes our requests' responses; a JSON-RPC error rejects with <see cref="InvalidOperationException"/>.</summary>
    internal void HandleResponse(JsonElement message)
    {
        if (message.Int("id") is { } id)
        {
            lock (_pendingRequests)
            {
                if (_pendingRequests.Remove(id, out var completion))
                {
                    if (message.Prop("error") is { } error)
                    {
                        completion.TrySetException(new CodexRpcException(error.Int("code"),
                            $"codex rejected the request: {error.Str("message") ?? error.GetRawText()}"));
                    }
                    else
                    {
                        completion.TrySetResult(message.Prop("result")?.Clone() ?? default);
                    }
                }
            }
        }
    }

    /// <summary>
    /// A server-initiated request. Approvals and input requests become <see cref="ApprovalRequested"/>;
    /// anything else is declined with a JSON-RPC error so the server never blocks on us.
    /// </summary>
    internal async Task HandleServerRequestAsync(JsonElement id, string method, JsonElement message)
    {
        if (_predictionOnly)
        {
            await WriteErrorResponseAsync(id.GetInt32(), -32601, "Tools are disabled for prompt prediction.", CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }
        if (message.Prop("params") is not { } parameters || !IsSupportedServerRequest(method))
        {
            await WriteErrorResponseAsync(id.GetInt32(), -32601, $"Codale does not support the '{method}' server request.", CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }

        var threadId = parameters.Str("threadId") ?? _threadId ?? "";
        var item = parameters.Prop("item") ?? FindMcpApprovalItem(method, parameters, threadId);
        if (item is null && method == "item/fileChange/requestApproval" &&
            parameters.Str("itemId") is { } fileItemId &&
            _fileChangeItems.TryGetValue((threadId, fileItemId), out var fileItem))
        {
            item = fileItem;
        }
        var (toolName, input) = DescribeApproval(method, parameters, item);
        if (_options.WorkforceAccess != WorkforceSessionAccess.Default &&
            parameters.Prop("networkApprovalContext") is { ValueKind: JsonValueKind.Object } network)
        {
            var host = network.Str("host") ?? "the requested host";
            await _events.Writer.WriteAsync(new WorkforceProviderBlocked(
                $"Codex's managed network policy requires approval for {host}. Ask the administrator to grant access."))
                .ConfigureAwait(false);
            return;
        }
        if (_options.WorkforceAccess != WorkforceSessionAccess.Default && method == "mcpServer/elicitation/request" &&
            parameters.Prop("_meta")?.Str("codex_approval_kind") != "mcp_tool_call")
        {
            var server = parameters.Str("serverName") ?? "An MCP server";
            var needed = parameters.Str("mode") is "url" or "openai/url"
                ? "Complete the sign-in or confirmation for this connection."
                : "Provide the information requested by the connection.";
            await _events.Writer.WriteAsync(new WorkforceProviderBlocked($"{server} requested user input. {needed}"))
                .ConfigureAwait(false);
            return;
        }

        var approvalId = id.GetInt32();
        var requestId = approvalId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var toolUseId = parameters.Str("itemId") ?? item?.Str("id");
        if (toolName == "AskUserQuestion")
        {
            toolUseId ??= requestId;
            if (threadId == _threadId) _turnHadUserInputRequest = true;
        }
        _pendingApprovals[approvalId] = new PendingApproval(threadId, method, toolName, input, toolUseId);
        await _events.Writer.WriteAsync(new ApprovalRequested
        {
            RequestId = requestId,
            ToolName = toolName,
            DisplayName = toolName,
            // The item the approval is about, so the question lands on its transcript row.
            ToolUseId = toolUseId,
            Input = input,
        }).ConfigureAwait(false);
    }

    private JsonElement? FindMcpApprovalItem(string method, JsonElement parameters, string threadId)
    {
        if (parameters.Str("itemId") is { } itemId && _mcpCalls.TryGetValue(itemId, out var known))
        {
            return known.Item;
        }

        // Codex sends MCP tool approvals as elicitation requests without an itemId.
        // Correlate their metadata with an active call, never just the latest tool row:
        // parallel calls and subagent threads can be awaiting different decisions.
        if (method != "mcpServer/elicitation/request" ||
            parameters.Prop("_meta") is not { } meta ||
            meta.Str("codex_approval_kind") != "mcp_tool_call" ||
            meta.Prop("tool_params") is not { } arguments)
        {
            return null;
        }

        var matches = _mcpCalls.Values.Where(call =>
            call.ThreadId == threadId && call.TurnId == parameters.Str("turnId") &&
            call.Item.Str("server") == parameters.Str("serverName") &&
            (parameters.Str("message") is not { Length: > 0 } prompt ||
                prompt.Contains($"\"{call.Item.Str("tool")}\"", StringComparison.Ordinal)) &&
            McpArguments(call.Item) is { } input && JsonElement.DeepEquals(input, arguments)).ToArray();
        return matches.Length == 1 ? matches[0].Item : null;
    }

    private static JsonElement? McpArguments(JsonElement item) =>
        item.Prop("arguments") is { ValueKind: JsonValueKind.String } raw
            ? ParseObject(raw.GetString()) : item.Prop("arguments");

    private static bool IsSupportedServerRequest(string method) =>
        method.Contains("requestApproval", StringComparison.Ordinal) ||
        method.Contains("requestUserInput", StringComparison.Ordinal) ||
        method is "execCommandApproval" or "applyPatchApproval" or "mcpServer/elicitation/request";

    /// <summary>
    /// The tool call an approval or input request is about: AskUserQuestion for user prompts,
    /// mcp__{server}__{tool} for MCP tools, Bash for exec, Edit for patch/fileChange, and Permissions.
    /// </summary>
    private static (string ToolName, JsonElement Input) DescribeApproval(string method, JsonElement parameters, JsonElement? item)
    {
        if (method.Contains("requestUserInput", StringComparison.Ordinal) || parameters.Prop("questions") is not null)
        {
            return ("AskUserQuestion", parameters);
        }

        var source = item ?? parameters;
        var type = source.Str("type") ?? "commandExecution";

        if (string.Equals(type, "mcpToolCall", StringComparison.OrdinalIgnoreCase) ||
            source.Str("server") is { Length: > 0 } || parameters.Str("server") is { Length: > 0 })
        {
            var server = source.Str("server") ?? parameters.Str("server") ?? "";
            var tool = source.Str("tool") ?? parameters.Str("tool") ?? "";
            var arguments = McpArguments(source) ?? parameters.Prop("arguments");
            var input = arguments is { ValueKind: JsonValueKind.Object } args
                ? args
                : JsonSerializer.SerializeToElement(new { server, tool }, WireJson);
            return ($"mcp__{server}__{tool}", input);
        }

        var command = source.Prop("command") ?? parameters.Prop("command");
        if (command is { ValueKind: JsonValueKind.Array or JsonValueKind.String })
        {
            var text = command.Value.ValueKind == JsonValueKind.Array
                ? string.Join(' ', command.Value.EnumerateArray().Select(part => part.GetString() ?? ""))
                : command.Value.GetString() ?? "";
            var input = new Dictionary<string, object?> { ["command"] = text };
            var cwd = source.Str("cwd") ?? parameters.Str("cwd");
            if (cwd is { Length: > 0 })
            {
                input["cwd"] = cwd;
            }

            return ("Bash", JsonSerializer.SerializeToElement(input, WireJson));
        }

        var changes = source.Prop("changes") ?? source.Prop("fileChanges") ?? parameters.Prop("fileChanges");
        if (changes is { ValueKind: JsonValueKind.Object or JsonValueKind.Array })
        {
            var paths = ParseFileChanges(changes).Select(change => change.FilePath).ToArray();
            return ("Edit", JsonSerializer.SerializeToElement(new { paths }, WireJson));
        }

        if (method is "item/fileChange/requestApproval" or "applyPatchApproval")
        {
            // Missing paths must still be reviewed, rather than approving an unidentified edit.
            return ("Edit", JsonSerializer.SerializeToElement(new { paths = Array.Empty<string>() }, WireJson));
        }

        if (method.Contains("permissions", StringComparison.Ordinal))
        {
            return ("Permissions", parameters);
        }

        return (type, JsonSerializer.SerializeToElement(new { type }, WireJson));
    }

    private static List<FileChange> ParseFileChanges(JsonElement? raw)
    {
        var result = new List<FileChange>();
        if (raw is not { } changes) return result;
        if (changes.ValueKind == JsonValueKind.Array)
        {
            foreach (var change in changes.EnumerateArray())
            {
                var path = change.Str("path");
                if (string.IsNullOrWhiteSpace(path)) continue;
                var kind = change.Prop("kind");
                var name = kind is { ValueKind: JsonValueKind.String } ? kind.Value.GetString() : kind?.Str("type");
                result.Add(new FileChange
                {
                    FilePath = path,
                    Kind = FileChangeKindOf(name),
                    UnifiedDiff = change.Str("diff"),
                });
            }
        }
        else if (changes.ValueKind == JsonValueKind.Object)
        {
            foreach (var change in changes.EnumerateObject())
                result.Add(new FileChange
                {
                    FilePath = change.Name,
                    Kind = FileChangeKindOf(change.Value.Str("type")),
                    UnifiedDiff = change.Value.Str("diff") ?? change.Value.Str("unified_diff"),
                });
        }
        return result;
    }

    private static FileChangeKind FileChangeKindOf(string? kind) => kind?.ToLowerInvariant() switch
    {
        "add" or "create" => FileChangeKind.Create,
        "delete" or "remove" => FileChangeKind.Delete,
        "update" or "modify" => FileChangeKind.Update,
        _ => FileChangeKind.Unknown,
    };

    /// <summary>Projects one app-server notification onto the normalised event stream.</summary>
    internal async Task HandleNotificationAsync(string method, JsonElement message)
    {
        var parameters = message.Prop("params") ?? message;

        // Predictions belong only to the composer; they are never subagent activity.
        if (method == "thread/prediction/updated" && parameters.Str("threadId") != _threadId)
        {
            return;
        }

        if (ForeignThreadOf(parameters) is { } foreign)
        {
            await ReportSubagentThreadAsync(method, foreign, parameters).ConfigureAwait(false);
            return;
        }

        switch (method)
        {
            case "item/agentMessage/delta":
                if (parameters.Str("delta") is { Length: > 0 } delta)
                {
                    if (_options.PromptSuggestions && _predictionAssistantText.Length < 8000)
                        _predictionAssistantText.Append(delta.AsSpan(0, Math.Min(delta.Length, 8000 - _predictionAssistantText.Length)));
                    await _events.Writer.WriteAsync(new AssistantTextDelta(delta)).ConfigureAwait(false);
                }

                return;

            case "item/reasoning/summaryTextDelta":
            case "item/reasoning/textDelta":
                if (parameters.Str("delta") is { Length: > 0 } thinking)
                {
                    await _events.Writer.WriteAsync(new AssistantThinkingDelta(thinking)).ConfigureAwait(false);
                }

                return;

            case "item/started":
            case "item/completed":
                await HandleItemAsync(method == "item/completed", parameters).ConfigureAwait(false);
                return;

            case "turn/started":
                _turnUsageTotal = null;
                _predictionSourceTurnId = null;
                _predictionTurn?.Cancel();
                _currentTurnId = parameters.Prop("turn")?.Str("id") ?? parameters.Str("turnId") ?? _currentTurnId;
                return;

            case "thread/prediction/updated":
                if (_options.PromptSuggestions && _predictionSourceTurnId is { } source &&
                    parameters.Str("threadId") == _threadId && parameters.Str("sourceTurnId") == source)
                {
                    _predictionSourceTurnId = null;
                    if (parameters.Prop("result") is { } result && result.Str("type") == "completed" &&
                        result.Str("text") is { } text && !string.IsNullOrWhiteSpace(text))
                    {
                        await _events.Writer.WriteAsync(new PromptSuggested(text.Trim())).ConfigureAwait(false);
                    }
                }
                return;

            case "turn/completed":
                await HandleTurnCompletedAsync(parameters).ConfigureAwait(false);
                return;

            case "thread/tokenUsage/updated":
                // tokenUsage.last is the latest model call - what the window holds now;
                // .total sums every call of the thread, the running count BYOK shows.
                if (parameters.Prop("tokenUsage") is { } tokenUsage)
                {
                    if (TracksTurnUsage &&
                        tokenUsage.Prop("total") is { } totalUsage && ReadUsage(totalUsage) is { } cumulative)
                    {
                        var increment = _sessionUsageTotal is { } prior
                            ? new UsageSnapshot
                            {
                                InputTokens = Math.Max(0, cumulative.InputTokens - prior.InputTokens),
                                CacheReadInputTokens = Math.Max(0, cumulative.CacheReadInputTokens - prior.CacheReadInputTokens),
                                CacheCreationInputTokens = Math.Max(0, cumulative.CacheCreationInputTokens - prior.CacheCreationInputTokens),
                                OutputTokens = Math.Max(0, cumulative.OutputTokens - prior.OutputTokens),
                            }
                            : _options.ResumeSessionId is null ? cumulative
                            : tokenUsage.Prop("last") is { } first ? ReadUsage(first) ?? default : default;
                        var accumulated = _turnUsageTotal ?? default;
                        _turnUsageTotal = new UsageSnapshot
                        {
                            InputTokens = accumulated.InputTokens + increment.InputTokens,
                            CacheReadInputTokens = accumulated.CacheReadInputTokens + increment.CacheReadInputTokens,
                            CacheCreationInputTokens = accumulated.CacheCreationInputTokens + increment.CacheCreationInputTokens,
                            OutputTokens = accumulated.OutputTokens + increment.OutputTokens,
                        };
                        _sessionUsageTotal = cumulative;
                    }
                    if (tokenUsage.Prop("last") is { } last && ReadUsage(last) is { } known)
                    {
                        int? window = tokenUsage.Prop("modelContextWindow") is { ValueKind: JsonValueKind.Number } size
                            && size.TryGetInt32(out var reported) && reported > 0 ? reported : null;
                        await _events.Writer.WriteAsync(new UsageUpdated(known) { ContextWindow = window }).ConfigureAwait(false);
                    }

                    if (tokenUsage.Prop("total")?.Prop("totalTokens") is { ValueKind: JsonValueKind.Number } total
                        && total.TryGetInt64(out var totalTokens))
                    {
                        await _events.Writer.WriteAsync(new SessionTokensUpdated(totalTokens)).ConfigureAwait(false);
                    }
                }

                return;

            case "account/rateLimits/updated":
                if (parameters.Prop("rateLimits") is { } limitsUpdate)
                {
                    await PublishRateLimitsAsync(ParseRateLimits(limitsUpdate)).ConfigureAwait(false);
                }

                return;

            case "turn/diff/updated":
                // The workspace git panel refreshes on its own; the aggregated diff is redundant here.
                return;

            case "serverRequest/resolved":
                // Also sent after our own answers, which already left _pendingApprovals: only a request
                // codex cleared by itself (the turn was interrupted) is still pending here.
                if (parameters.Prop("requestId") is { } resolved &&
                    (resolved.ValueKind == JsonValueKind.Number ? resolved.GetInt32() :
                        int.TryParse(resolved.ValueKind == JsonValueKind.String ? resolved.GetString() : null, out var parsed) ? parsed : -1) is var requestId &&
                    _pendingApprovals.Remove(requestId))
                {
                    await _events.Writer.WriteAsync(new ApprovalCancelled(
                        requestId.ToString(System.Globalization.CultureInfo.InvariantCulture))).ConfigureAwait(false);
                }
                return;

            case "mcpServer/startupStatus/updated" when _options.WorkforceAccess == WorkforceSessionAccess.Specialist &&
                parameters.Str("failureReason") == "reauthenticationRequired":
                var server = parameters.Str("name");
                await _events.Writer.WriteAsync(new WorkforceProviderBlocked(
                    Workforce.WorkforceAgent.McpSignInReason(server ?? "An MCP server"), server)).ConfigureAwait(false);
                return;

            case "error":
                var wireError = parameters.Prop("error") ?? parameters;
                var errorText = ReadErrorText(wireError);
                if (_options.WorkforceAccess != WorkforceSessionAccess.Default && WorkforceError(wireError) is { } reason)
                {
                    await _events.Writer.WriteAsync(new WorkforceProviderBlocked(reason)).ConfigureAwait(false);
                    return;
                }

                // Recoverable app-server errors belong to the same pinned, transient
                // composer notice as Claude's API retries, not the error transcript.
                if (parameters.Prop("willRetry") is { ValueKind: JsonValueKind.True })
                {
                    await _events.Writer.WriteAsync(new CliInformation(
                        string.IsNullOrWhiteSpace(errorText) ? "The Codex request failed: retrying." : errorText)
                    { IsWarning = true, IsRetry = true }).ConfigureAwait(false);
                    return;
                }

                errorText ??= parameters.GetRawText();
                await _events.Writer.WriteAsync(new AgentError(errorText)).ConfigureAwait(false);
                return;

            default:
                // Unknown notifications are protocol drift: kept out of the transcript, but
                // visible in the raw log this session writes when one is requested.
                return;
        }
    }

    /// <summary>Subagent threads codex spawned, by thread id: they are listed, never replayed into the transcript.</summary>
    private readonly HashSet<string> _subagentThreads = [];

    /// <summary>The id of another thread this notification belongs to (a subagent's), or null when it is the main thread's.</summary>
    private string? ForeignThreadOf(JsonElement parameters)
    {
        var id = parameters.Str("threadId") ?? parameters.Prop("thread")?.Str("id");
        return _threadId is { Length: > 0 } main && id is { Length: > 0 } && id != main ? id : null;
    }

    /// <summary>The turn each subagent thread is running, so a stop can interrupt it.</summary>
    private readonly Dictionary<string, string> _subagentTurns = [];

    /// <summary>
    /// A subagent runs on its own thread. Its work stays out of the transcript: it surfaces
    /// as one <c>Agent</c> tool call, the shape the panel already lists subagents by, plus a
    /// background task keyed by the thread id - so it stays listed and stoppable after the
    /// main turn ends - and its items are reported as that call's nested activity.
    /// </summary>
    private async Task ReportSubagentThreadAsync(string method, string threadId, JsonElement parameters)
    {
        if (_subagentThreads.Add(threadId))
        {
            var thread = parameters.Prop("thread");
            var title = thread?.Str("agentNickname") ?? thread?.Str("name") ?? thread?.Str("preview");
            var input = JsonSerializer.SerializeToElement(
                new { description = string.IsNullOrWhiteSpace(title) ? $"Subagent {_subagentThreads.Count}" : title.Trim() }, WireJson);
            await _events.Writer.WriteAsync(new ToolCallStarted { ToolUseId = threadId, ToolName = "Agent", Input = input })
                .ConfigureAwait(false);
            await _events.Writer.WriteAsync(new BackgroundTaskChanged(threadId, threadId, null)).ConfigureAwait(false);
        }

        switch (method)
        {
            case "turn/started":
                if ((parameters.Prop("turn")?.Str("id") ?? parameters.Str("turnId")) is { Length: > 0 } turnId)
                {
                    _subagentTurns[threadId] = turnId;
                }

                // Sent another message after it finished: it is working again.
                await _events.Writer.WriteAsync(new BackgroundTaskChanged(threadId, threadId, null)).ConfigureAwait(false);
                break;

            case "item/started":
            case "item/completed":
                await HandleItemAsync(method == "item/completed", parameters, parent: threadId).ConfigureAwait(false);
                break;

            case "turn/completed":
                _subagentTurns.Remove(threadId);
                var turn = parameters.Prop("turn") ?? parameters;
                var status = turn.Str("status") ?? "completed";

                // The task's status first: the host keeps a background task running until told it ended.
                await _events.Writer.WriteAsync(new BackgroundTaskChanged(threadId, threadId, status switch
                {
                    "completed" => "completed",
                    "interrupted" => "stopped",
                    _ => "failed",
                })).ConfigureAwait(false);
                await _events.Writer.WriteAsync(new ToolCallCompleted
                {
                    ToolUseId = threadId,
                    IsError = status is not ("completed" or "interrupted"),
                }).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>Stops a subagent thread's running turn; false for an id that is no subagent of this session.</summary>
    public async Task<bool> CancelTaskAsync(string taskId, CancellationToken ct = default)
    {
        if (!_subagentThreads.Contains(taskId))
        {
            return false;
        }

        var parameters = new Dictionary<string, object?> { ["threadId"] = taskId };
        if (_subagentTurns.TryGetValue(taskId, out var turnId))
        {
            parameters["turnId"] = turnId;
        }

        try
        {
            await SendRequestAsync("turn/interrupt", request => CopyParams(request, parameters), ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Writes an item's event; for a subagent thread's item it is marked as the subagent's
    /// (its tool calls and words go to its task log, never the main transcript).
    /// </summary>
    private ValueTask EmitAsync(string? parent, AgentEvent e) => _events.Writer.WriteAsync(parent is null ? e : e switch
    {
        ToolCallStarted started => started with { ParentToolUseId = parent },
        AssistantMessageCompleted message => message with { ParentToolUseId = parent },
        _ => e,
    });

    /// <summary>Projects a thread item's start or completion onto tool-call and message events.</summary>
    private async Task HandleItemAsync(bool completed, JsonElement parameters, string? parent = null)
    {
        var item = parameters.Prop("item") ?? parameters;
        var itemId = item.Str("id") ?? parameters.Str("itemId") ?? Guid.NewGuid().ToString("N");

        switch (item.Str("type"))
        {
            case "plan":
                if (completed && parent is null && item.Str("text") is { Length: > 0 } plan)
                {
                    _proposedPlan = ($"codale-plan:{itemId}", plan);
                }
                return;

            case "agentMessage":
                if (completed)
                {
                    if (parent is null && _options.PromptSuggestions && item.Str("text") is { } answer)
                    {
                        _predictionAssistantText.Clear();
                        _predictionAssistantText.Append(answer.AsSpan(0, Math.Min(answer.Length, 8000)));
                    }
                    await EmitAsync(parent, new AssistantMessageCompleted
                    {
                        MessageId = itemId,
                        Model = item.Str("model") ?? _liveModel ?? _threadModel ?? "CLI",
                        Effort = parent is null ? _turnEffort : null,
                        Text = item.Str("text") ?? "",
                    }).ConfigureAwait(false);
                }

                return;

            case "reasoning":
                if (parent is null)
                {
                    await _events.Writer.WriteAsync(completed
                        ? new AssistantThinkingCompleted()
                        : new CliStatusChanged("thinking")).ConfigureAwait(false);
                }
                return;

            case "contextCompaction":
                // Requested or automatic alike; the next tokenUsage update carries the new occupancy.
                if (parent is null)
                {
                    await _events.Writer.WriteAsync(completed
                        ? new ConversationCompacted(Trigger: null, PreTokens: null, PostTokens: null)
                        : new CliStatusChanged("compacting")).ConfigureAwait(false);
                }

                return;

            case "commandExecution":
                if (!completed)
                {
                    var command = item.Prop("command") is { ValueKind: JsonValueKind.Array } parts
                        ? string.Join(' ', parts.EnumerateArray().Select(part => part.GetString() ?? ""))
                        : item.Str("command") ?? "";
                    if (string.IsNullOrWhiteSpace(command))
                    {
                        // Polling or feeding a process that is already running carries no command of its own;
                        // as "Bash" it showed as a bare "Ran". It is a read of that process's output.
                        await EmitAsync(parent, new ToolCallStarted { ToolUseId = itemId, ToolName = "BashOutput", Input = JsonSerializer.SerializeToElement(new { }, WireJson) })
                            .ConfigureAwait(false);
                        return;
                    }

                    var input = JsonSerializer.SerializeToElement(new { command, cwd = item.Str("cwd") }, WireJson);
                    await EmitAsync(parent, new ToolCallStarted { ToolUseId = itemId, ToolName = "Bash", Input = input, TrackAsSessionTask = parent is null })
                        .ConfigureAwait(false);
                }
                else
                {
                    var output = item.Str("aggregatedOutput");
                    // exitCode is null when the command never ran (declined, or the sandbox refused it).
                    var exitCode = item.Int("exitCode") ?? 0;
                    var status = item.Str("status");
                    var declined = string.Equals(status, "declined", StringComparison.OrdinalIgnoreCase);
                    if (_options.WorkforceAccess != WorkforceSessionAccess.Default && declined)
                    {
                        await _events.Writer.WriteAsync(new WorkforceProviderBlocked(
                            "Codex declined the shell command. Check the execution policy for the requested operation.")).ConfigureAwait(false);
                        return;
                    }
                    await EmitAsync(parent, new ToolCallCompleted
                    {
                        ToolUseId = itemId,
                        IsError = declined || exitCode != 0 || string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase),
                        ResultText = declined && string.IsNullOrEmpty(output) ? "Command declined." : output,
                    }).ConfigureAwait(false);
                }

                return;

            case "collabAgentToolCall":
                if (completed && item.Prop("receiverThreadIds") is { ValueKind: JsonValueKind.Array } receivers)
                {
                    var tool = item.Str("tool");
                    var states = item.Prop("agentsStates");
                    foreach (var receiver in receivers.EnumerateArray())
                    {
                        if (receiver.ValueKind != JsonValueKind.String || receiver.GetString() is not { Length: > 0 } id) continue;
                        var state = states?.Prop(id);
                        var status = state?.Str("status");
                        if (tool == "spawnAgent" || _subagentThreads.Contains(id))
                        {
                            var thread = JsonSerializer.SerializeToElement(new { thread = new { name = item.Str("prompt") } }, WireJson);
                            await ReportSubagentThreadAsync("thread/started", id, thread).ConfigureAwait(false);
                            if (status is "completed" or "errored" or "interrupted" or "shutdown" or "notFound")
                            {
                                var finalStatus = status == "completed" ? "completed" : status is "interrupted" or "shutdown" ? "interrupted" : "failed";
                                var turn = JsonSerializer.SerializeToElement(new { turn = new { status = finalStatus } }, WireJson);
                                await ReportSubagentThreadAsync("turn/completed", id, turn).ConfigureAwait(false);
                            }
                            else if (status == "running" || status == "pendingInit")
                            {
                                await _events.Writer.WriteAsync(new BackgroundTaskChanged(id, id, null)).ConfigureAwait(false);
                            }
                        }
                    }
                }
                return;

            case "fileChange":
                if (!completed)
                {
                    _fileChangeItems[(parameters.Str("threadId") ?? _threadId ?? "", itemId)] = item.Clone();
                    var changes = ParseFileChanges(item.Prop("changes"));
                    var input = JsonSerializer.SerializeToElement(new { file_path = changes.FirstOrDefault()?.FilePath, paths = changes.Select(c => c.FilePath).ToArray() }, WireJson);
                    await EmitAsync(parent, new ToolCallStarted { ToolUseId = itemId, ToolName = "Edit", Input = input })
                        .ConfigureAwait(false);
                }
                else
                {
                    _fileChangeItems.Remove((parameters.Str("threadId") ?? _threadId ?? "", itemId));
                    if (_options.WorkforceAccess != WorkforceSessionAccess.Default && item.Str("status") == "declined")
                    {
                        await _events.Writer.WriteAsync(new WorkforceProviderBlocked(
                            "Codex declined the file change. Check the filesystem permissions and provider policy.")).ConfigureAwait(false);
                        return;
                    }
                    await EmitAsync(parent, new ToolCallCompleted
                    {
                        ToolUseId = itemId,
                        IsError = !string.Equals(item.Str("status"), "completed", StringComparison.OrdinalIgnoreCase),
                        FileChanges = string.Equals(item.Str("status"), "completed", StringComparison.OrdinalIgnoreCase)
                            ? ParseFileChanges(item.Prop("changes")) : null,
                    }).ConfigureAwait(false);
                }

                return;

            case "mcpToolCall":
                if (!completed)
                {
                    _mcpCalls[itemId] = (parameters.Str("threadId") ?? _threadId ?? "", parameters.Str("turnId"), item.Clone());
                    // Named as Claude names MCP tools (mcp__server__tool), with the call's own arguments as
                    // its input: the panel recognizes Codale's todos_set and artifact_add by exactly that.
                    var tool = item.Str("tool") ?? "";
                    var server = item.Str("server") ?? "";
                    var arguments = McpArguments(item);
                    var input = arguments is { ValueKind: JsonValueKind.Object } given
                        ? given
                        : JsonSerializer.SerializeToElement(new { tool, server }, WireJson);
                    await EmitAsync(parent, new ToolCallStarted { ToolUseId = itemId, ToolName = $"mcp__{server}__{tool}", Input = input })
                        .ConfigureAwait(false);
                }
                else
                {
                    _mcpCalls.Remove(itemId);
                    await EmitAsync(parent, new ToolCallCompleted
                    {
                        ToolUseId = itemId,
                        IsError = string.Equals(item.Str("status"), "failed", StringComparison.OrdinalIgnoreCase),
                        ResultText = McpResultText(item),
                        Images = McpResultImages(item),
                    }).ConfigureAwait(false);
                }

                return;

            case "userMessage":
                // A subagent's "user message" is the brief its parent wrote, not the reader's prompt.
                if (completed && parent is null)
                {
                    await _events.Writer.WriteAsync(new UserMessageRecorded(item.Str("text") ?? "")).ConfigureAwait(false);
                }

                return;

            default:
                if (!completed)
                {
                    await EmitAsync(parent, new CliMessageIgnored(item.Str("type") ?? "item", item.GetRawText()))
                        .ConfigureAwait(false);
                }

                return;
        }
    }

    private static string? ReadErrorText(JsonElement error)
    {
        var text = error.ValueKind == JsonValueKind.String ? error.GetString() : error.Str("message");
        var details = error.Str("additionalDetails");
        return !string.IsNullOrWhiteSpace(details) && details != text
            ? string.IsNullOrWhiteSpace(text) ? details : $"{text}\n{details}"
            : text;
    }

    private static string? WorkforceError(JsonElement error)
    {
        var info = error.Prop("codexErrorInfo");
        var status = info is { ValueKind: JsonValueKind.Object } details
            ? details.EnumerateObject().Select(entry => entry.Value.Int("httpStatusCode")).FirstOrDefault(code => code.HasValue)
            : null;
        return (info is { ValueKind: JsonValueKind.String } kind ? kind.GetString() : null, status) switch
        {
            ("unauthorized", _) or (_, 401) => "Codex authentication failed. Sign in again or update this profile's credentials.",
            ("sandboxError", _) => "Codex could not run with the requested filesystem policy. Check managed sandbox settings.",
            ("modelNotFound", _) => "The selected Codex model is unavailable. Choose a model this profile can access.",
            ("inferenceHookDenied", _) or (_, 403) => "Codex was denied access. Check this profile's account permissions and managed settings.",
            _ => Workforce.WorkforceAgent.AccessFailure(ReadErrorText(error) ?? ""),
        };
    }

    private async Task HandleTurnCompletedAsync(JsonElement parameters)
    {
        var turn = parameters.Prop("turn") ?? parameters;
        var sourceTurnId = turn.Str("id") ?? parameters.Str("turnId") ?? _currentTurnId;
        var hadUserInputRequest = _turnHadUserInputRequest;
        _turnHadUserInputRequest = false;
        _predictionSourceTurnId = null;
        var status = turn.Str("status") ?? parameters.Str("status") ?? "completed";
        var subtype = status switch
        {
            "completed" => "success",
            "interrupted" => "interrupted",
            _ => "error",
        };

        UsageSnapshot? usage = turn.Prop("usage") is { } rawUsage ? ReadUsage(rawUsage) : null;
        usage ??= _turnUsageTotal;
        if (_options.WorkforceAccess != WorkforceSessionAccess.Default)
            usage ??= default(UsageSnapshot);
        _currentTurnId = null;
        var errorText = turn.Prop("error") is { } error ? ReadErrorText(error) : null;
        if (_options.WorkforceAccess != WorkforceSessionAccess.Default && turn.Prop("error") is { } failed &&
            WorkforceError(failed) is { } reason)
        {
            await _events.Writer.WriteAsync(new WorkforceProviderBlocked(reason)).ConfigureAwait(false);
            return;
        }
        var completion = new TurnCompleted
        {
            Subtype = subtype,
            Usage = usage,
            Errors = status == "failed" && !string.IsNullOrWhiteSpace(errorText) ? [errorText] : [],
        };
        var proposal = _proposedPlan;
        _proposedPlan = null;
        if (status == "completed" && proposal is { } plan)
        {
            _planReview = (plan.Id, plan.Text, completion);
            var input = JsonSerializer.SerializeToElement(new { plan = plan.Text }, WireJson);
            await _events.Writer.WriteAsync(new ToolCallStarted
            {
                ToolUseId = plan.Id,
                ToolName = "ExitPlanMode",
                Input = input,
            }).ConfigureAwait(false);
            await _events.Writer.WriteAsync(new ApprovalRequested
            {
                RequestId = plan.Id,
                ToolUseId = plan.Id,
                ToolName = "ExitPlanMode",
                Input = input,
            }).ConfigureAwait(false);
            return;
        }
        await _events.Writer.WriteAsync(completion).ConfigureAwait(false);
        // The prediction context has only the original prompt and final reply, so it cannot account for answers supplied mid-turn.
        if (_options.PromptSuggestions && !hadUserInputRequest && status == "completed" && _threadId is { } threadId &&
            sourceTurnId is { Length: > 0 })
        {
            _predictionSourceTurnId = sourceTurnId;
            // Never await an RPC response on the read loop: it must keep reading to resolve it.
            _predictionTurn?.Cancel();
            _predictionTurn?.Dispose();
            _predictionTurn = CancellationTokenSource.CreateLinkedTokenSource(_predictionLifetime.Token);
            var previous = _predictionRequest;
            _predictionRequest = RequestPredictionAsync(threadId, sourceTurnId, previous, _predictionTurn.Token);
        }
    }

    private async Task RequestPredictionAsync(string threadId, string sourceTurnId, Task previous, CancellationToken ct)
    {
        var context = $"User: {_predictionUserText[..Math.Min(_predictionUserText.Length, 8000)]}\nAssistant: {_predictionAssistantText}";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await previous.ConfigureAwait(false);
            if (!_nativePredictionUnsupported)
            {
                try
                {
                    await SendRequestAsync("thread/prediction/request", request =>
                    {
                        request["threadId"] = threadId;
                        request["sourceTurnId"] = sourceTurnId;
                    }, timeout.Token).ConfigureAwait(false);
                    return;
                }
                catch (CodexRpcException ex) when (ex.Code == -32601)
                {
                    _nativePredictionUnsupported = true;
                    ReportPredictionDiagnostic($"{ex.Message}; using an ephemeral prediction conversation.");
                }
            }
            var text = await (PredictionGenerator ?? GeneratePredictionAsync)(context, timeout.Token).ConfigureAwait(false);
            if (!timeout.IsCancellationRequested && _predictionSourceTurnId == sourceTurnId)
            {
                _predictionSourceTurnId = null;
                if (!string.IsNullOrWhiteSpace(text))
                    await _events.Writer.WriteAsync(new PromptSuggested(text.Trim())).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                ReportPredictionDiagnostic($"Prediction failed: {ex.GetType().Name}: {ex.Message}");
            // Optional, experimental API: older CLIs and unavailable predictions must not fail chat.
            if (_predictionSourceTurnId == sourceTurnId)
            {
                _predictionSourceTurnId = null;
            }
        }
    }

    /// <summary>Reads codex usage figures, tolerating snake_case and camelCase field names.</summary>
    private static UsageSnapshot? ReadUsage(JsonElement usage)
    {
        static long? Field(JsonElement element, params string[] names) => names
            .Select(name => element.Prop(name))
            .FirstOrDefault(value => value is { ValueKind: JsonValueKind.Number }) is { } number
            && number.TryGetInt64(out var parsed) ? parsed : null;

        // Codex counts cached tokens inside the input total (OpenAI style); the snapshot
        // keeps them apart, as ContextTokens adds the two back together.
        var details = usage.Prop("input_tokens_details") ?? default;
        var input = Math.Max(0, Field(usage, "input_tokens", "inputTokens", "preTokens") ?? 0);
        var cached = Field(usage, "cached_input_tokens", "cachedInputTokens", "cacheReadInputTokens")
            ?? Field(details, "cached_tokens");
        var cacheRead = Math.Clamp(cached ?? 0, 0, input);
        var cacheWrite = Math.Clamp(Field(usage, "cacheCreationInputTokens", "cache_creation_input_tokens")
            ?? Field(details, "cache_write_tokens") ?? 0, 0, input - cacheRead);
        var snapshot = new UsageSnapshot
        {
            InputTokens = (int)(input - cacheRead - cacheWrite),
            CacheReadInputTokens = (int)cacheRead,
            CacheCreationInputTokens = (int)cacheWrite,
            CacheUsageReported = cached is not null || cacheWrite > 0,
            OutputTokens = (int)(Field(usage, "output_tokens", "outputTokens") ?? 0),
        };
        return snapshot.TotalTokens == 0 ? null : snapshot;
    }

    /// <summary>
    /// The latest account quota merged from <c>account/rateLimits/read</c> and the
    /// rolling <c>account/rateLimits/updated</c> notifications, so a sparse update
    /// never blanks a window the last read reported.
    /// </summary>
    private RateLimitSnapshot? _rateLimits;

    /// <summary>
    /// Fetches the subscription quota once after the handshake. BYOK endpoints and
    /// older CLIs have no account quota behind this method; failing it just leaves
    /// the status bar's usage indicator empty.
    /// </summary>
    private async Task ReadRateLimitsAsync(CancellationToken ct)
    {
        try
        {
            var result = await SendRequestAsync("account/rateLimits/read", _ => { }, ct).ConfigureAwait(false);
            if (result.Prop("rateLimits") is { } limits)
            {
                await PublishRateLimitsAsync(ParseRateLimits(limits)).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or OperationCanceledException)
        {
        }
    }

    /// <summary>Folds a sparse rate-limit update into the last full read before publishing.</summary>
    private async Task PublishRateLimitsAsync(RateLimitSnapshot updated)
    {
        var previous = _rateLimits;
        var merged = new RateLimitSnapshot
        {
            Status = updated.Status ?? previous?.Status,
            FiveHourUtilization = updated.FiveHourUtilization ?? previous?.FiveHourUtilization,
            FiveHourResetsAt = updated.FiveHourResetsAt ?? previous?.FiveHourResetsAt,
            SevenDayUtilization = updated.SevenDayUtilization ?? previous?.SevenDayUtilization,
            SevenDayResetsAt = updated.SevenDayResetsAt ?? previous?.SevenDayResetsAt,
            LongWindowMins = updated.LongWindowMins ?? previous?.LongWindowMins,
        };
        _rateLimits = merged;
        await _events.Writer.WriteAsync(new RateLimitUpdated(merged)).ConfigureAwait(false);
    }

    /// <summary>
    /// Maps an app-server <c>RateLimitSnapshot</c> onto the normalised one. Codex names
    /// its windows primary/secondary with the duration in minutes; the five-hour window
    /// is anything at or under ten hours, the weekly one everything longer.
    /// </summary>
    internal static RateLimitSnapshot ParseRateLimits(JsonElement snapshot)
    {
        var limits = new RateLimitSnapshot();

        void Apply(JsonElement window)
        {
            if (window.Prop("usedPercent") is not { ValueKind: JsonValueKind.Number } used
                || !used.TryGetDouble(out var percent))
            {
                return;
            }

            var durationMins = window.Prop("windowDurationMins") is { ValueKind: JsonValueKind.Number } duration
                && duration.TryGetInt64(out var minutes) ? minutes : 300;
            DateTimeOffset? resetsAt = window.Prop("resetsAt") is { ValueKind: JsonValueKind.Number } resets
                && resets.TryGetInt64(out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

            limits = durationMins > 600
                ? (limits with { SevenDayUtilization = percent / 100.0, SevenDayResetsAt = resetsAt, LongWindowMins = durationMins })
                : (limits with { FiveHourUtilization = percent / 100.0, FiveHourResetsAt = resetsAt });
        }

        if (snapshot.Prop("primary") is { } primary)
        {
            Apply(primary);
        }

        if (snapshot.Prop("secondary") is { } secondary)
        {
            Apply(secondary);
        }

        if (snapshot.Str("rateLimitReachedType") is { Length: > 0 } reached)
        {
            limits = limits with { Status = reached };
        }

        return limits;
    }

    private async Task ReadStderrAsync(Process process)
    {
        while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            lock (_stderr)
            {
                _stderr.Add(line);
                if (_stderr.Count > 200)
                {
                    _stderr.RemoveAt(0);
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _predictionSourceTurnId = null;
        await _predictionLifetime.CancelAsync().ConfigureAwait(false);
        var job = _processJob;
        _processJob = null;
        job?.Dispose();
        await _predictionRequest.ConfigureAwait(false);
        if (_process is { } process)
        {
            if (job is null) ProcessUtil.TryKillTree(process);

            await Task.WhenAll(_readLoop ?? Task.CompletedTask, _errorLoop ?? Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            process.Dispose();
            _process = null;
        }

        _stdinLock.Dispose();
        _predictionLifetime.Dispose();
        _predictionTurn?.Dispose();
    }
}
