using System.Text.Json;
using Codale.Core.Agents;
using Codale.Core.Shell;

namespace Codale.Agents.Workforce;

/// <summary>What one agent turn produced: everything it wrote, and whether it failed.</summary>
public sealed record WorkforceTurn(string Text, bool Failed, string? Error = null);

/// <summary>
/// One team member's CLI session. It starts when the agent is given a turn, can be released when the
/// agent goes idle (the CLI process ends) and resumes the same conversation the next time it is called.
/// Nobody is asked for approval: the host answers every tool request by the role's own rules.
/// </summary>
public sealed class WorkforceAgent(WorkforceRole role, IAgentSessionFactory factory, Func<WorkforceRole, AgentSessionRequest> requestFor, string instructions) : IAsyncDisposable
{
    private IAgentSession? _session;
    private string? _resumeId;
    private string? _sessionKey;

    /// <summary>The model and effort the live session runs with: effort follows the turn (the senior codes on less).</summary>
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

    /// <summary>This turn may change files although the role is read-only: an overflow coding task.</summary>
    private volatile bool _mayWrite;

    /// <summary>
    /// Runs one turn to its end. A cancelled turn stops the CLI and throws. <paramref name="mayWrite"/> lets a read-only
    /// role change files for this turn only. <paramref name="effortOverride"/> sets this turn's effort; null keeps the role's.
    /// </summary>
    public async Task<WorkforceTurn> RunAsync(string prompt, CancellationToken ct, IReadOnlyList<TurnAttachment>? attachments = null, bool mayWrite = false,
        string? effortOverride = null, int taskId = 0)
    {
        Volatile.Write(ref _activeTask, taskId);
        try
        {
            return await RunTurnAsync(prompt, ct, attachments, mayWrite, effortOverride);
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

    private async Task<WorkforceTurn> RunTurnAsync(string prompt, CancellationToken ct, IReadOnlyList<TurnAttachment>? attachments, bool mayWrite,
        string? effortOverride)
    {
        _mayWrite = mayWrite && !Role.IsManager;
        var effort = effortOverride ?? Role.EffortFor(_mayWrite);
        for (var attempt = 0; ; attempt++)
        {
            var resumed = false;
            try
            {
                if (_session is { } live && _sessionEffort != effort)
                {
                    // Switched live when the CLI can; otherwise the session restarts and resumes the same conversation.
                    if (await live.TrySetModelEffortAsync(_sessionModel, effort, ct)) _sessionEffort = effort;
                    else await ReleaseAsync();
                }

                if (_session is null)
                {
                    var request = requestFor(Role);
                    _askTools = AskToolsOf(request.McpServers);
                    // A different CLI or account cannot continue the earlier conversation.
                    // Hashed, since the environment can hold an endpoint's API key and this key is saved with the session.
                    var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                        request.CliId + "|" + string.Join(';', (request.Environment ?? new Dictionary<string, string>()).OrderBy(p => p.Key).Select(p => p.Key + "=" + p.Value)))));
                    if (key != _sessionKey) _resumeId = null;
                    _sessionKey = key;
                    resumed = _resumeId is not null;
                    Activity?.Invoke("Starting " + (request.CliId == "codex" ? "Codex" : "Claude"));
                    _sessionModel = request.Model;
                    _sessionCli = request.CliId;
                    _sessionEffort = effort;
                    _session = factory.Create(request with
                    {
                        Effort = effort,
                        CodexWebSearch = Role.SearchGrounded ? "live" : request.CodexWebSearch,
                        ResumeSessionId = _resumeId,
                        ClaudeSessionId = _resumeId is null ? Guid.NewGuid() : null,
                        PermissionMode = "manual",
                        // The role's instructions, then how to use the tools the host gave it.
                        SystemPromptAppend = request.SystemPromptAppend is { Length: > 0 } tools ? instructions + "\n\n" + tools : instructions,
                        DisallowedTools = string.Join(',', new[] { request.DisallowedTools, "Agent,Task" }.Where(s => !string.IsNullOrEmpty(s))),
                        PromptSuggestions = false,
                    });
                    await _session.StartAsync(ct);
                }

                var session = _session;
                await session.SendAsync(new UserTurn(prompt) { Attachments = attachments ?? [] }, ct);
                Activity?.Invoke("Thinking");
                var turn = await ReadTurnAsync(session, ct);
                if (session.SessionId is { Length: > 0 } id) _resumeId = id;
                if (turn.Failed && turn.Text.Length == 0 && resumed && attempt == 0)
                {
                    // The saved conversation could not be continued: start a new one.
                    // Reset, not release: a release would keep the id the CLI just rejected.
                    await ResetAsync();
                    continue;
                }
                if (turn.Failed) await ReleaseAsync();
                return turn;
            }
            catch (OperationCanceledException)
            {
                await ReleaseAsync();
                throw;
            }
            catch (Exception e)
            {
                if (resumed && attempt == 0) { await ResetAsync(); continue; }
                await ReleaseAsync();
                return new("", true, e.Message);
            }
        }
    }

    private async Task<WorkforceTurn> ReadTurnAsync(IAgentSession session, CancellationToken ct)
    {
        var messages = new List<string>();
        var said = new List<string>();
        var calls = new Dictionary<string, UsageSnapshot>();
        string? error = null;

        // Each model call reports its own tokens (a streamed message repeats them, so the last reading per call counts).
        void ReportUsage(UsageSnapshot? turnTotal)
        {
            if (calls.Count == 0 && turnTotal is null) return;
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
            if (item is AssistantMessageCompleted { Usage: { } tokens } counted) calls[counted.MessageId] = tokens;
            if (item is TurnCompleted finished) ReportUsage(finished.Usage);
            if (item is SessionEnded) ReportUsage(null);
            switch (item)
            {
                case AssistantMessageCompleted { ParentToolUseId: null, Text.Length: > 0 } message:
                    messages.Add(message.Text);
                    Message?.Invoke(message.Text);
                    Activity?.Invoke("Thinking");
                    break;
                case ToolCallStarted { ParentToolUseId: null } tool:
                    Activity?.Invoke(Describe(tool.ToolName, tool.Input));
                    break;
                case ApprovalRequested approval:
                    await session.RespondToApprovalAsync(approval.RequestId, Decide(approval), ct);
                    break;
                case AgentError failure:
                    error = failure.Message;
                    break;
                case RateLimitUpdated limits:
                    Limits?.Invoke(limits.Limits);
                    break;
                case CliInformation { IsRetry: false } information:
                    said.Add(information.Text);
                    break;
                case PermissionDenied denied:
                    said.Add($"{denied.ToolName} was refused: {denied.Reason ?? denied.Message}");
                    break;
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
                case TurnCompleted turn:
                    return new(string.Join("\n\n", messages), turn.IsError,
                        turn.IsError ? (turn.Errors.Count > 0 ? string.Join("; ", turn.Errors) : error ?? turn.Subtype) : null);
                case SessionEnded ended:
                    return new(string.Join("\n\n", messages), true, ended.Error ?? error ?? $"The CLI exited ({ended.ExitCode}).");
            }
        }
        return new(string.Join("\n\n", messages), true, error ?? "The CLI stopped before finishing.");
    }

    private string _cwd = "";
    private IReadOnlyList<string> _roots = [];

    /// <summary>Where the agent may work; the approval rules judge paths against these.</summary>
    public void SetRoots(string cwd, IReadOnlyList<string> extraRoots)
    {
        _cwd = cwd;
        _roots = extraRoots;
    }

    /// <summary>The full names (mcp__server__tool) of the tools the session's servers mark as asking the human first.</summary>
    private IReadOnlySet<string> _askTools = new HashSet<string>();

    private static HashSet<string> AskToolsOf(IReadOnlyList<McpServerSpec> servers) =>
        new(servers.SelectMany(s => s.AskTools.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => McpServerSpec.PrefixOf(s.Name) + t.Trim())),
            StringComparer.Ordinal);

    /// <summary>
    /// A tool that would ask the human in a chat (typing on the desktop, a page script, a phone shell): the role's trusted
    /// ones run, the rest are refused, since nobody is here to answer. Null for every other tool.
    /// </summary>
    private ApprovalDecision? DecideAskTool(string name)
    {
        if (!_askTools.Contains(name)) return null;
        var tool = name[(name.LastIndexOf("__", StringComparison.Ordinal) + 2)..];
        if (Role.TrustedTools.Contains(tool) && !(Role.ReadOnly && !_mayWrite)) return ApprovalDecision.Allow();
        return ApprovalDecision.Deny(
            $"Not run: {tool} needs the human's approval in a chat, and your role does not use it unattended. " +
            "Use screenshots and the safe tools instead, or list what you needed under Open in your report.");
    }

    private ApprovalDecision Decide(ApprovalRequested approval)
    {
        var name = approval.ToolName;
        // Full MCP access: Codale's servers and the CLI's own, the tools that would ask in a chat included.
        if (Role.FullMcp && name.StartsWith("mcp__", StringComparison.Ordinal)) return ApprovalDecision.Allow();
        if (DecideAskTool(name) is { } asked) return asked;
        if (name is "AskUserQuestion")
            return ApprovalDecision.Deny(Role.IsManager
                ? "Ask the human in plain text in your reply instead; it ends your turn and they will answer."
                : "You cannot ask questions mid-task. State your assumption, or report what you need to the Manager.");
        if (name is "ExitPlanMode" or "EnterPlanMode" or "Agent" or "Task")
            return ApprovalDecision.Deny("Not available here. " + (Role.IsManager ? "Delegate with a <delegate> block." : "Do the task yourself and report back."));
        if (!Role.UsesTools)
            return ApprovalDecision.Deny("Not run: you have no tools. You route work: send a junior to look and report back (a <delegate> block), " +
                "or answer from your memory and the team's reports.");

        var command = approval.Input.ValueKind == JsonValueKind.Object && approval.Input.TryGetProperty("command", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        // Source control, packages, databases, deployment and other risky work belong to DevOps alone.
        if (Role.Id != WorkforceRole.DevOpsId && !Role.IsManager && WorkforceDevOpsWork.IsDevOpsCommand(command))
            return ApprovalDecision.Deny(WorkforceDevOpsWork.Refusal);
        // What the role may do this turn: edit files, and run commands that change things. Reading is open to every specialist.
        var edits = Role.Writes || _mayWrite;
        var runs = Role.Runs || _mayWrite;
        var shell = name is "Bash" or "PowerShell";
        var edit = name is "Edit" or "Write" or "MultiEdit" or "NotebookEdit";
        // Each kind of tool is judged by its own permission: an editor's shell is read-only, the tester's edits are refused.
        var allowed = shell ? runs : edit ? edits : edits || runs;
        var plan = ApprovalPolicy.Decide(allowed ? ApprovalPolicy.AutomaticMode : ApprovalPolicy.AskMode, name, command, approval.Input, _cwd, _roots);
        return plan.Verdict switch
        {
            ApprovalVerdict.Allow => ApprovalDecision.Allow(),
            // Research tools from the user's own MCP servers are fine for a read-only specialist.
            ApprovalVerdict.Ask when !allowed && name.StartsWith("mcp__", StringComparison.Ordinal) => ApprovalDecision.Allow(),
            _ when !allowed && shell && edits => ApprovalDecision.Deny(
                "Not run: your role edits files but does not run builds, tests, scripts or programs (read-only commands are fine). " +
                "Do not try another way. Finish your edits, check them by reading, and list under Open what must be built or run: the Tester does it."),
            _ when !allowed && edit && runs => ApprovalDecision.Deny(
                "Not done: the Tester does not change files. Do not work around it from the shell. Report the failure with the command, " +
                "its output and the file and line, so the Manager hands the fix to a developer."),
            ApprovalVerdict.Ask when !allowed => ApprovalDecision.Deny("Your role is read-only: this was not run. Describe the change in your reply instead."),
            ApprovalVerdict.Ask => ApprovalDecision.Deny(
                "Not run: this reaches outside the project or could lose data, and the team works without human approval. " +
                "Find a safer way inside the project, or explain in your report why it is needed so the human can run it."),
            _ when !allowed => ApprovalDecision.Deny("Your role is read-only: this was not run. Describe the change in your reply instead."),
            _ => ApprovalDecision.Deny(plan.Reason.Length > 0 ? plan.Reason : "Not allowed for your role."),
        };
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

        static string Short(string text)
        {
            text = text.ReplaceLineEndings(" ").Trim();
            return text.Length > 70 ? text[..70] + "…" : text;
        }

        static string FileName(string path) => Path.GetFileName(path.TrimEnd('/', '\\')) is { Length: > 0 } name ? name : path;

        if (tool.StartsWith("mcp__", StringComparison.Ordinal))
            return "Using " + tool.Split("__", StringSplitOptions.RemoveEmptyEntries).Last().Replace('_', ' ');
        return tool switch
        {
            "Read" or "NotebookRead" => "Reading " + FileName(Field("file_path", "path") ?? "a file"),
            "Edit" or "MultiEdit" or "NotebookEdit" => "Editing " + FileName(Field("file_path", "path") ?? "a file"),
            "Write" => "Writing " + FileName(Field("file_path", "path") ?? "a file"),
            "Glob" or "Grep" or "LS" => "Searching " + Short(Field("pattern", "path", "query") ?? "the project"),
            "WebSearch" => "Searching the web: " + Short(Field("query") ?? ""),
            "WebFetch" => "Reading " + Short(Field("url") ?? "a web page"),
            "Bash" or "PowerShell" => "Running " + Short(Field("command") ?? "a command"),
            _ => Field("command") is { } command ? "Running " + Short(command)
                : Field("file_path", "path") is { } path ? tool + " " + FileName(path) : tool,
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
        if (_session is { } session)
        {
            _session = null;
            if (session.SessionId is { Length: > 0 } id) _resumeId ??= id;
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
