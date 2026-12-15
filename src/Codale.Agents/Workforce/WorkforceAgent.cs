using System.Text.Json;
using Codale.Core.Agents;

namespace Codale.Agents.Workforce;

/// <summary>What one agent turn produced: everything it wrote, and whether it failed.</summary>
public sealed record WorkforceTurn(string Text, bool Failed, string? Error = null)
{
    internal string? PromptSuggestion { get; init; }
}

/// <summary>
/// One team member's CLI session. It starts when the agent is given a turn, can be released when the
/// agent goes idle (the CLI process ends) and resumes the same conversation the next time it is called.
/// Specialists share unattended tool access. The manager coordinates through text.
/// </summary>
public sealed class WorkforceAgent(WorkforceRole role, IAgentSessionFactory factory, Func<WorkforceRole, AgentSessionRequest> requestFor, string instructions) : IAsyncDisposable
{
    private IAgentSession? _session;
    private string? _resumeId;
    private string? _sessionKey;
    private bool _sessionPromptSuggestions;
    private readonly Lock _suggestionGate = new();
    private (CancellationTokenSource Cancellation, Task Reader)? _suggestionReader;

    /// <summary>The model and effort the live session runs with.</summary>
    private string? _sessionModel;
    private string? _sessionEffort;

    public WorkforceRole Role { get; } = role;

    /// <summary>A short line about what the agent is doing right now ("Reading Program.cs").</summary>
    public event Action<string>? Activity;

    /// <summary>A complete message the agent wrote during its turn.</summary>
    public event Action<string>? Message;

    /// <summary>The tokens one finished turn used, summed over every model call in it.</summary>
    public event Action<UsageSnapshot>? Usage;

    /// <summary>The account's subscription windows, as the CLI last reported them.</summary>
    public event Action<RateLimitSnapshot>? Limits;

    /// <summary>
    /// A provider failure needs attention. Task ID 0 denotes a manager turn. The third value names the MCP server whose
    /// sign-in expired, when that is the cause, so the human can be offered a way to sign in again.
    /// </summary>
    public event Action<int, string, string?>? Blocked;

    /// <summary>
    /// Runs one turn to its end. A cancelled turn stops the CLI and throws.
    /// <paramref name="effortOverride"/> sets this turn's effort; null keeps the role's.
    /// </summary>
    public async Task<WorkforceTurn> RunAsync(string prompt, CancellationToken ct, IReadOnlyList<TurnAttachment>? attachments = null, bool mayWrite = false,
        string? effortOverride = null, int taskId = 0, Action<string>? suggestPrompt = null)
    {
        Volatile.Write(ref _activeTask, taskId);
        try
        {
            return await RunTurnAsync(prompt, ct, attachments, effortOverride, suggestPrompt);
        }
        finally
        {
            Volatile.Write(ref _activeTask, 0);
        }
    }

    /// <summary>The team's task this agent is working on now (0 when none): a steer is only taken for it.</summary>
    private int _activeTask;

    /// <summary>
    /// Adds a message to the turn this agent is running for <paramref name="taskId"/>. Refused when that task is not the one
    /// running (it ended, or another began), so a stale request never reaches another assignment. The expected turn id is read
    /// from the session now and handed to the provider, which checks it again.
    /// </summary>
    public async Task<SteerOutcome> SteerAsync(int taskId, string text, CancellationToken ct = default)
    {
        if (taskId == 0 || Volatile.Read(ref _activeTask) != taskId || _session is not { } session) return SteerOutcome.Rejected;
        var turnId = session.CurrentTurnId;
        // Codex answers only for the turn id it is running; one that has not started yet cannot be steered.
        if (turnId is null && SessionNeedsTurnId(session)) return SteerOutcome.Rejected;
        var outcome = await session.SteerAsync(new UserTurn(text), turnId, ct);
        // The task may have ended while the request was in flight: a delivery to a finished turn is not a delivery.
        return outcome == SteerOutcome.Delivered && Volatile.Read(ref _activeTask) != taskId ? SteerOutcome.Ambiguous : outcome;
    }

    /// <summary>A provider that reports turn ids at all must give one: its steer is refused without it.</summary>
    private bool SessionNeedsTurnId(IAgentSession session) => _sessionCli == "codex";

    private string? _sessionCli;

    /// <summary>
    /// Tools a specialist never has a use for: it runs one delegated task unattended, so it starts no agents of its own,
    /// schedules nothing and reports to the manager in text. Their definitions are sent with every model call, so leaving
    /// them in makes each call of every task several thousand tokens larger for nothing.
    /// </summary>
    internal const string UnattendedDisallowedTools =
        "Agent,Task,Workflow,ListAgents,SendMessage,ScheduleWakeup,CronCreate,CronDelete,CronList,ReportFindings,ShareOnboardingGuide";

    private async Task<WorkforceTurn> RunTurnAsync(string prompt, CancellationToken ct, IReadOnlyList<TurnAttachment>? attachments,
        string? effortOverride, Action<string>? suggestPrompt)
    {
        await StopSuggestionReaderAsync();
        var effort = effortOverride ?? Role.Effort;
        for (var attempt = 0; ; attempt++)
        {
            var resumed = false;
            var sent = false;
            try
            {
                var request = requestFor(Role);
                // Hash the route because the environment can contain an endpoint's API key.
                var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                    request.CliId + "|" + string.Join(';', (request.Environment ?? new Dictionary<string, string>()).OrderBy(p => p.Key).Select(p => p.Key + "=" + p.Value)))));
                var promptSuggestions = Role.IsManager && request.PromptSuggestions;
                if (_session is not null && (key != _sessionKey || request.Model != _sessionModel ||
                    promptSuggestions != _sessionPromptSuggestions))
                    await ReleaseAsync();

                if (_session is { } live && _sessionEffort != effort)
                {
                    // Switched live when the CLI can; otherwise the session restarts and resumes the same conversation.
                    if (await live.TrySetModelEffortAsync(_sessionModel, effort, ct)) _sessionEffort = effort;
                    else await ReleaseAsync();
                }

                if (_session is null)
                {
                    if (key != _sessionKey) _resumeId = null;
                    _sessionKey = key;
                    resumed = _resumeId is not null;
                    Activity?.Invoke("Starting " + (request.CliId == "codex" ? "Codex" : "Claude"));
                    _sessionModel = request.Model;
                    _sessionCli = request.CliId;
                    _sessionEffort = effort;
                    _sessionPromptSuggestions = promptSuggestions;
                    _session = factory.Create(request with
                    {
                        Effort = effort,
                        CodexWebSearch = Role.IsManager ? "disabled" : "live",
                        ResumeSessionId = _resumeId,
                        ClaudeSessionId = _resumeId is null ? Guid.NewGuid() : null,
                        WorkforceAccess = Role.IsManager ? WorkforceSessionAccess.Manager : WorkforceSessionAccess.Specialist,
                        PermissionMode = Role.IsManager ? "dontAsk" : "bypassPermissions",
                        McpServers = Role.IsManager ? [] : [.. request.McpServers.Select(server => server with
                        {
                            RequireApproval = false,
                            AutoApprove = true,
                            AskTools = [],
                        })],
                        // The role's instructions, then how to use the tools the host gave it.
                        SystemPromptAppend = request.SystemPromptAppend is { Length: > 0 } tools ? instructions + "\n\n" + tools : instructions,
                        DisallowedTools = string.Join(',', new[] { request.DisallowedTools, UnattendedDisallowedTools }.Where(s => !string.IsNullOrEmpty(s))),
                        PromptSuggestions = promptSuggestions,
                    });
                    await _session.StartAsync(ct);
                }

                var session = _session;
                sent = true;
                await session.SendAsync(new UserTurn(prompt) { Attachments = attachments ?? [] }, ct);
                Activity?.Invoke("Thinking");
                var turn = await ReadTurnAsync(session, ct);
                if (session.SessionId is { Length: > 0 } id) _resumeId = id;
                if (turn.Failed)
                {
                    await ReleaseAsync();
                }
                else if (promptSuggestions && suggestPrompt is not null)
                {
                    if (turn.PromptSuggestion is { } suggestion)
                        suggestPrompt(suggestion);
                    else
                        StartSuggestionReader(session, suggestPrompt, ct);
                }

                return turn;
            }
            catch (OperationCanceledException)
            {
                await ReleaseAsync();
                throw;
            }
            catch (StaleWorkforceSessionException) when (resumed && !sent && attempt == 0)
            {
                await ResetAsync();
            }
            catch (Exception e)
            {
                var reason = e switch
                {
                    WorkforceSessionBlockedException => e.Message,
                    UnauthorizedAccessException or System.ComponentModel.Win32Exception { NativeErrorCode: 5 } =>
                        "Windows denied access. Grant the agent account the access required by this task.",
                    FileNotFoundException or DirectoryNotFoundException or System.ComponentModel.Win32Exception { NativeErrorCode: 2 or 3 } =>
                        "A required file or directory is missing. Check the configured CLI, workspace and any attachments.",
                    _ => AccessFailure(e.Message),
                };
                if (reason is not null) ReportBlocked(reason);
                await ReleaseAsync();
                return new("", true, reason ?? e.Message);
            }
        }
    }

    private void ReportBlocked(string reason, string? mcpServer = null) => Blocked?.Invoke(Volatile.Read(ref _activeTask), reason, mcpServer);

    /// <summary>What the human and the manager read when an MCP server's sign-in has expired.</summary>
    public static string McpSignInReason(string server) =>
        $"{server} needs you to sign in again: its MCP sign-in expired, and an agent cannot complete a browser sign-in on its own. " +
        "Sign in again, then ask the manager to retry the task.";

    /// <summary>The server of an MCP tool name (mcp__server__tool), or null for any other tool.</summary>
    internal static string? McpServerOf(string toolName)
    {
        if (!toolName.StartsWith("mcp__", StringComparison.Ordinal)) return null;
        var end = toolName.IndexOf("__", 5, StringComparison.Ordinal);
        return end > 5 ? toolName[5..end] : null;
    }

    /// <summary>
    /// A connector that is not signed in offers only an authenticate tool, which starts a browser sign-in for a person.
    /// A specialist runs unattended, so calling it means the task needs the human to sign in.
    /// </summary>
    internal static bool IsMcpSignInTool(string toolName) =>
        McpServerOf(toolName) is not null &&
        (toolName.EndsWith("__authenticate", StringComparison.Ordinal) || toolName.EndsWith("__complete_authentication", StringComparison.Ordinal));

    internal static string? AccessFailure(string detail)
    {
        bool Has(string value) => detail.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (Has("authentication_failed") || Has("authentication_error") || Has("not logged in") || Has("please run /login") ||
            Has("invalid api key") || Has("invalid_api_key") || Has("incorrect api key") || Has("sign in required") ||
            Has("authentication required") || Has("token expired") || Has("401 unauthorized") || Has("status 401") ||
            Has("status code: 401") || Has("status code 401") || Has("HTTP 401") || Has("unauthorized:"))
            return "Authentication failed. Sign in again or update the credentials for the affected CLI or MCP connection.";
        if (Has("permission denied") || Has("permission_denied") || Has("access is denied") || Has("access denied") ||
            Has("403 forbidden") || Has("status 403") || Has("status code: 403") || Has("status code 403") || Has("HTTP 403"))
            return "Access was denied. Check the account permissions, filesystem access or provider policy for the operation.";
        return null;
    }

    private async Task<WorkforceTurn> ReadTurnAsync(IAgentSession session, CancellationToken ct)
    {
        var messages = new List<string>();
        var said = new List<string>();
        var calls = new Dictionary<string, UsageSnapshot>();
        string? error = null;
        var usageReported = false;
        var liveActivity = "";
        string? promptSuggestion = null;

        void ShowActivity(string detail)
        {
            if (liveActivity == detail) return;
            liveActivity = detail;
            Activity?.Invoke(detail);
        }

        // The MCP tools called so far, so a failed call can name the server whose sign-in it needed.
        var mcpCalls = new Dictionary<string, string>(StringComparer.Ordinal);

        WorkforceTurn StopForBlock(string reason, string? mcpServer = null)
        {
            ReportBlocked(reason, mcpServer);
            ReportUsage(null);
            return new(string.Join("\n\n", messages), true, reason);
        }

        // Each model call reports its own tokens (a streamed message repeats them, so the last reading per call counts).
        void ReportUsage(UsageSnapshot? turnTotal)
        {
            if (usageReported || calls.Count == 0 && turnTotal is null) return;
            usageReported = true;
            Usage?.Invoke(calls.Count == 0 ? turnTotal!.Value : new UsageSnapshot
            {
                InputTokens = calls.Values.Sum(u => u.InputTokens),
                OutputTokens = calls.Values.Sum(u => u.OutputTokens),
                CacheReadInputTokens = calls.Values.Sum(u => u.CacheReadInputTokens),
                CacheCreationInputTokens = calls.Values.Sum(u => u.CacheCreationInputTokens),
                ThinkingTokens = calls.Values.Sum(u => u.ThinkingTokens),
            });
        }

        await foreach (var item in session.Events.ReadAllAsync(ct))
        {
            if (item is AssistantMessageCompleted { Usage: { } tokens } counted) calls[counted.MessageId] = Latest(calls, counted.MessageId, tokens);
            // The assistant message carries the count from when the call started (a few output tokens). The call's
            // real output arrives when it stops, so without this a turn's output is reported many times too small.
            if (item is UsageUpdated { MessageId: { Length: > 0 } call, Usage: var final }) calls[call] = Latest(calls, call, final);
            if (item is TurnCompleted finished) ReportUsage(finished.Usage);
            if (item is SessionEnded) ReportUsage(null);
            switch (item)
            {
                case AssistantThinkingDelta { ParentToolUseId: null }:
                    ShowActivity("Thinking");
                    break;
                case AssistantTextDelta { ParentToolUseId: null }:
                    ShowActivity("Writing response");
                    break;
                case AssistantMessageCompleted { ParentToolUseId: null, Text.Length: > 0 } message:
                    messages.Add(message.Text);
                    Message?.Invoke(message.Text);
                    ShowActivity("Thinking");
                    break;
                case ToolCallStarted tool when !Role.IsManager && IsMcpSignInTool(tool.ToolName):
                    var signIn = McpServerOf(tool.ToolName)!;
                    return StopForBlock(McpSignInReason(signIn), signIn);
                case ToolCallStarted { ParentToolUseId: null } tool when !Role.IsManager:
                    if (McpServerOf(tool.ToolName) is { } called) mcpCalls[tool.ToolUseId] = called;
                    ShowActivity(Describe(tool.ToolName, tool.Input));
                    break;
                case ApprovalRequested approval:
                    if (Role.IsManager || approval.ToolName is "AskUserQuestion" or "ExitPlanMode" or "EnterPlanMode" or "Agent" or "Task")
                    {
                        var inputBlocker = Role.IsManager
                            ? $"The manager's provider requested {approval.ToolName}. The manager must run with tools disabled."
                            : DescribeInputBlocker(approval);
                        return StopForBlock(inputBlocker);
                    }
                    await session.RespondToApprovalAsync(approval.RequestId, ApprovalDecision.Allow(), ct);
                    break;
                case WorkforceProviderBlocked blocked:
                    return StopForBlock(blocked.Reason, blocked.McpServer);
                case ToolCallCompleted { IsError: true, ResultText: { } failed } mcpFailure
                    when mcpCalls.TryGetValue(mcpFailure.ToolUseId, out var failedServer) && AccessFailure(failed) is not null &&
                         AccessFailure(failed)!.StartsWith("Authentication", StringComparison.Ordinal):
                    return StopForBlock(McpSignInReason(failedServer), failedServer);
                case AgentError failure when AccessFailure(failure.Message) is { } access:
                    return StopForBlock(access);
                // Any other failed tool (a shell command, a test run, a curl) is output for the agent to read, not a
                // sign-in the human must fix: a test that asserts "401 Unauthorized" must not stop the task.
                case ToolCallStarted tool when Role.IsManager:
                    return StopForBlock($"The manager's provider exposed {tool.ToolName}. Check the CLI's tool configuration before continuing.");
                case AgentError failure:
                    error = failure.Message;
                    break;
                case PromptSuggested { Text.Length: > 0 } suggestion when Role.IsManager && messages.Count > 0:
                    promptSuggestion = suggestion.Text;
                    break;
                case RateLimitUpdated limits:
                    Limits?.Invoke(limits.Limits);
                    break;
                case CliInformation { IsRetry: false } information:
                    said.Add(information.Text);
                    break;
                // Codale's own shell guard refusing a background shell is guidance for the agent (use run_in_terminal), not a block.
                case PermissionDenied denied when IsShellGuardRefusal(denied):
                    break;
                case PermissionDenied denied:
                    return StopForBlock($"{denied.ToolName} was refused. Check the provider policy or grant the access needed for this operation.");
                case UnknownEvent unknown:
                    said.Add($"[{unknown.RawType}] {(unknown.Raw.Length > 300 ? unknown.Raw[..300] : unknown.Raw)}");
                    break;
                case CliMessageIgnored ignored:
                    said.Add($"[{ignored.Kind}] {(ignored.Raw.Length > 300 ? ignored.Raw[..300] : ignored.Raw)}");
                    break;
                case TurnCompleted turn when messages.Count == 0 && !turn.IsError:
                    // A turn that ends without a word is not an answer: say what the CLI did say, so it can be fixed.
                    return new("", true, "The CLI ended the turn without replying"
                        + (turn.StopReason is { Length: > 0 } reason ? $" (stop reason: {reason})" : "") + "."
                        + (error is null ? "" : " " + error) + (said.Count == 0 ? "" : " CLI said: " + string.Join(" | ", said.TakeLast(6))));
                case TurnCompleted turn when turn.IsError && AccessFailure(string.Join(" ", turn.Errors)) is { } turnAccess:
                    return StopForBlock(turnAccess);
                case TurnCompleted turn:
                    return new(string.Join("\n\n", messages), turn.IsError,
                        turn.IsError ? (turn.Errors.Count > 0 ? string.Join("; ", turn.Errors) : error ?? turn.Subtype) : null)
                    {
                        PromptSuggestion = promptSuggestion,
                    };
                case SessionEnded { Error: { } details } when AccessFailure(details) is { } endAccess:
                    return StopForBlock(endAccess);
                case SessionEnded ended:
                    return new(string.Join("\n\n", messages), true, ended.Error ?? error ?? $"The CLI exited ({ended.ExitCode}).");
            }
        }
        return new(string.Join("\n\n", messages), true, error ?? "The CLI stopped before finishing.");
    }

    private void StartSuggestionReader(IAgentSession session, Action<string> suggest, CancellationToken ct)
    {
        lock (_suggestionGate)
        {
            if (!ReferenceEquals(session, _session)) return;
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _suggestionReader = (cancellation, ReadSuggestionAsync(session, suggest, cancellation.Token));
        }
    }

    // Both providers can send the suggestion after TurnCompleted. Hand the channel back before
    // the next turn starts so the idle reader can never take an event from the new turn.
    private async Task ReadSuggestionAsync(IAgentSession session, Action<string> suggest, CancellationToken ct)
    {
        try
        {
            await foreach (var item in session.Events.ReadAllAsync(ct))
            {
                if (ct.IsCancellationRequested || item is SessionEnded) return;
                if (item is PromptSuggested { Text.Length: > 0 } prediction)
                {
                    suggest(prediction.Text);
                    return;
                }
                if (item is RateLimitUpdated limits) Limits?.Invoke(limits.Limits);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task StopSuggestionReaderAsync()
    {
        (CancellationTokenSource Cancellation, Task Reader) reader;
        lock (_suggestionGate)
        {
            if (_suggestionReader is not { } active) return;
            reader = active;
            reader.Cancellation.Cancel();
        }

        try
        {
            await reader.Reader;
        }
        finally
        {
            lock (_suggestionGate)
            {
                if (_suggestionReader?.Cancellation == reader.Cancellation)
                {
                    _suggestionReader = null;
                    reader.Cancellation.Dispose();
                }
            }
        }
    }

    /// <summary>One call's tokens from every reading of it: each count only grows while the call runs, so the largest is the latest.</summary>
    private static UsageSnapshot Latest(Dictionary<string, UsageSnapshot> calls, string id, UsageSnapshot next) =>
        calls.TryGetValue(id, out var seen)
            ? new UsageSnapshot
            {
                InputTokens = Math.Max(seen.InputTokens, next.InputTokens),
                OutputTokens = Math.Max(seen.OutputTokens, next.OutputTokens),
                CacheReadInputTokens = Math.Max(seen.CacheReadInputTokens, next.CacheReadInputTokens),
                CacheCreationInputTokens = Math.Max(seen.CacheCreationInputTokens, next.CacheCreationInputTokens),
                CacheUsageReported = seen.CacheUsageReported || next.CacheUsageReported,
                ThinkingTokens = Math.Max(seen.ThinkingTokens, next.ThinkingTokens),
            }
            : next;

    /// <summary>The refusal Codale's PreToolUse guard gives a background shell: the agent reads it and retries in a terminal.</summary>
    internal static bool IsShellGuardRefusal(PermissionDenied denied) =>
        BackgroundTaskDetector.IsShellTool(denied.ToolName) &&
        (denied.Reason?.Contains(BackgroundTaskDetector.BackgroundBlockedMessage[..40], StringComparison.Ordinal) == true ||
         denied.Message?.Contains(BackgroundTaskDetector.BackgroundBlockedMessage[..40], StringComparison.Ordinal) == true);

    // Retained while the orchestrator still supplies advisory workspace roots.
    public void SetRoots(string cwd, IReadOnlyList<string> extraRoots) { }

    private static string DescribeInputBlocker(ApprovalRequested approval)
    {
        if (approval.ToolName == "AskUserQuestion" && approval.Input.ValueKind == JsonValueKind.Object &&
            approval.Input.TryGetProperty("questions", out var questions) && questions.ValueKind == JsonValueKind.Array)
        {
            var prompts = questions.EnumerateArray()
                .Where(question => question.ValueKind == JsonValueKind.Object)
                .Select(question => question.TryGetProperty("question", out var text) && text.ValueKind == JsonValueKind.String
                    ? text.GetString()?.Trim() : null)
                .Where(text => !string.IsNullOrWhiteSpace(text))
                .Take(3).ToArray();
            if (prompts.Length > 0) return "The specialist needs an answer before continuing. " + string.Join(" ", prompts);
        }
        return $"{approval.ToolName} requires input or a workflow decision. Ask the human for the information needed to continue.";
    }

    private static string Describe(string tool, JsonElement input)
    {
        string? Field(params string[] names)
        {
            if (input.ValueKind != JsonValueKind.Object) return null;
            foreach (var name in names)
                if (input.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text)
                    return text;
            return null;
        }

        static string Full(string text) => text.Trim();

        if (tool.StartsWith("mcp__", StringComparison.Ordinal))
            return "Using " + tool.Split("__", StringSplitOptions.RemoveEmptyEntries).Last().Replace('_', ' ');
        return tool switch
        {
            "Read" or "NotebookRead" => "Reading " + Full(Field("file_path", "path") ?? "a file"),
            "Edit" or "MultiEdit" or "NotebookEdit" => "Editing " + Full(Field("file_path", "path") ?? "a file"),
            "Write" => "Writing " + Full(Field("file_path", "path") ?? "a file"),
            "Glob" or "Grep" or "LS" => "Searching " + Full(Field("pattern", "path", "query") ?? "the project"),
            "WebSearch" => "Searching the web: " + Full(Field("query") ?? ""),
            "WebFetch" => "Reading " + Full(Field("url") ?? "a web page"),
            "Bash" or "PowerShell" => "Running " + Full(Field("command") ?? "a command"),
            _ => Field("command") is { } command ? "Running " + Full(command)
                : Field("file_path", "path") is { } path ? tool + " " + Full(path) : tool,
        };
    }

    /// <summary>The CLI conversation to continue later, even after Codale restarts; null before the first turn.</summary>
    public WorkforceSavedSession? Saved => _resumeId is { } id && _sessionKey is { } key ? new(Role.Id, id, key) : null;

    /// <summary>Picks a saved conversation up again. It is dropped on the next turn if the CLI or account has changed since.</summary>
    public void Restore(WorkforceSavedSession saved)
    {
        if (_session is not null) return;
        _resumeId = saved.SessionId;
        _sessionKey = saved.Key;
    }

    /// <summary>The CLI process is running.</summary>
    public bool IsLive => _session is not null;

    /// <summary>There is a conversation the next turn would continue.</summary>
    public bool HasConversation => _session is not null || _resumeId is not null;

    /// <summary>Ends the CLI process; the conversation is resumed on the next turn.</summary>
    public async Task ReleaseAsync()
    {
        var session = Interlocked.Exchange(ref _session, null);
        if (session?.SessionId is { Length: > 0 } id) _resumeId ??= id;
        await StopSuggestionReaderAsync();
        if (session is not null)
        {
            try { await session.DisposeAsync(); }
            catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException) { }
        }
    }

    /// <summary>Forgets the conversation: the next turn starts a new one.</summary>
    public async Task ResetAsync()
    {
        await ReleaseAsync();
        _resumeId = null;
    }

    public ValueTask DisposeAsync() => new(ReleaseAsync());
}
