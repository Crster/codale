using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

using Codale.Core.Agents;
using Codale.Core.Processes;
using Codale.Core.Tasks;

namespace Codale.Agents.Claude;

/// <summary>
/// Drives one <c>claude</c> child process over the stream-json protocol and
/// projects it onto <see cref="IAgentSession"/>.
/// </summary>
public sealed class ClaudeAgentSession(ClaudeSessionOptions options) : IAgentSession
{
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    private readonly ClaudeSessionOptions _options = options;
    private readonly ClaudeStreamParser _parser = new() { WorkforceAccess = options.WorkforceAccess };
    private volatile string? _liveEffort = ClaudeSessionOptions.ClampEffort(options.Effort);
    private readonly Channel<AgentEvent> _events =
        Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions { SingleReader = false, SingleWriter = true });

    /// <summary>Guards stdin: the UI thread and the read loop both write control frames.</summary>
    private readonly SemaphoreSlim _stdinLock = new(1, 1);

    /// <summary>Control requests awaiting their response, keyed by the request_id we chose.</summary>
    private readonly Dictionary<string, TaskCompletionSource<JsonElement>> _pendingControl = [];

    private Process? _process;
    private ProcessJob? _processJob;
    private Task? _readLoop;
    private Task? _errorLoop;
    private int _controlRequestCounter;
    private readonly List<string> _stderr = [];

    public string? SessionId { get; private set; } = options.ResumeSessionId ?? options.SessionId?.ToString();

    public ChannelReader<AgentEvent> Events => _events.Reader;

    /// <summary>Slash commands the CLI reported during the initialize handshake.</summary>
    public IReadOnlyList<string> SlashCommands { get; private set; } = [];

    /// <summary>The account's model catalogue, as the initialize handshake reported it.</summary>
    private IReadOnlyList<AgentModelInfo> _initModels = [];

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_process is not null)
        {
            throw new InvalidOperationException("Session already started.");
        }

        string? systemPromptAppendPath = null;
        try
        {
            if (_options.SystemPromptAppend is { Length: > 0 } append)
            {
                // Workforce instructions can exceed Windows' command-line limit.
                systemPromptAppendPath = Path.GetTempFileName();
                await File.WriteAllTextAsync(systemPromptAppendPath, append, ct).ConfigureAwait(false);
            }

            await StartProcessAsync(systemPromptAppendPath, ct).ConfigureAwait(false);
        }
        finally
        {
            // Claude reads the file at startup, before answering initialize.
            if (systemPromptAppendPath is not null)
            {
                try { File.Delete(systemPromptAppendPath); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private async Task StartProcessAsync(string? systemPromptAppendPath, CancellationToken ct)
    {
        // A cmd.exe shim re-parses the command line, so a model name carrying `&` or `%` would run as a command.
        if (CliLocator.IsShim(_options.Executable) && _options.Model is { } model &&
            model.IndexOfAny(['&', '|', '<', '>', '^', '%', '"', '\r', '\n']) >= 0)
        {
            throw new InvalidOperationException($"The model name '{model}' cannot be passed through '{_options.Executable}'.");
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

        foreach (var arg in _options.BuildArguments(systemPromptAppendPath))
        {
            startInfo.ArgumentList.Add(arg);
        }

        // The CLI gates suggestions behind a rollout flag and an interactive-terminal check that a
        // stream-json host fails; this env var is its explicit opt-in that skips both.
        startInfo.EnvironmentVariables["CLAUDE_CODE_ENABLE_PROMPT_SUGGESTION"] = _options.PromptSuggestions ? "1" : "0";

        startInfo.EnvironmentVariables[CodaleAccount.ClaudeVariable] = CodaleAccount.ClaudeHome;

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

        // Declare ourselves as the host. The CLI replies with the slash command list.
        using var initTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        initTimeout.CancelAfter(TimeSpan.FromSeconds(30));
        JsonElement init;

        try
        {
            init = await SendControlRequestAsync(
                "initialize",
                request =>
                {
                    if (_options.PromptSuggestions)
                    {
                        request["promptSuggestions"] = true;
                    }
                },
                initTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (_options.WorkforceAccess != WorkforceSessionAccess.Default &&
            !ct.IsCancellationRequested && error is IOException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            if (_errorLoop is { } stderrReader)
                await Task.WhenAny(stderrReader, Task.Delay(500, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var detail = error.Message + "\n" + string.Join('\n', StderrSnapshot());
            if (_options.ResumeSessionId is { } saved && IsMissingWorkforceSession(detail, saved))
                throw new StaleWorkforceSessionException("Claude could not find the saved conversation.");
            throw new WorkforceSessionBlockedException(Workforce.WorkforceAgent.AccessFailure(detail) ??
                "Claude could not initialize the requested Workforce policy. Check the CLI version, account and managed settings.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"'{_options.Executable}' did not answer the initialize handshake within 30s. " +
                $"stderr: {string.Join(Environment.NewLine, StderrSnapshot().TakeLast(5))}");
        }

        _initModels = ParseModelCatalog(init);

        JsonElement workforceSettings = default;
        if (_options.WorkforceAccess != WorkforceSessionAccess.Default)
        {
            try
            {
                workforceSettings = await SendControlRequestAsync("get_settings", _ => { }, initTimeout.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (!ct.IsCancellationRequested &&
                error is InvalidOperationException or IOException or TimeoutException or OperationCanceledException)
            {
                throw new WorkforceSessionBlockedException("Claude did not report the effective Workforce settings. Update the CLI before continuing.");
            }
        }

        if (_options.WorkforceAccess == WorkforceSessionAccess.Manager)
        {
            if (workforceSettings.Prop("effective") is not { ValueKind: JsonValueKind.Object } effective ||
                effective.Prop("disableAllHooks")?.ValueKind != JsonValueKind.True ||
                effective.Prop("hooks") is { ValueKind: JsonValueKind.Object } hooks && hooks.EnumerateObject().Any())
                throw new WorkforceSessionBlockedException("Claude could not confirm that hooks are disabled for the manager. Check managed hooks or choose a different profile.");

            JsonElement mcp;
            try
            {
                mcp = await SendControlRequestAsync("mcp_status", _ => { }, initTimeout.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (!ct.IsCancellationRequested &&
                error is InvalidOperationException or IOException or TimeoutException or OperationCanceledException)
            {
                throw new WorkforceSessionBlockedException("Claude did not expose the manager's MCP inventory. Check the CLI version before continuing.");
            }
            if (init.Str("current_permission_mode") != "dontAsk" ||
                mcp.Prop("mcpServers") is not { ValueKind: JsonValueKind.Array } servers ||
                servers.EnumerateArray().Any(server => server.Str("status") != "disabled"))
                throw new WorkforceSessionBlockedException("Claude could not verify the manager's tool-free policy. Check managed MCP and permission settings.");
        }
        else if (_options.WorkforceAccess == WorkforceSessionAccess.Specialist)
        {
            if (init.Str("current_permission_mode") != "bypassPermissions")
                throw new WorkforceSessionBlockedException("Claude would not enable bypass permissions. Enable it in the CLI policy for this specialist's profile.");
            if (init.Prop("sandbox_enabled")?.ValueKind != JsonValueKind.False)
                throw new WorkforceSessionBlockedException("Claude did not confirm unrestricted shell access. Check the CLI version and managed sandbox settings.");
            var applied = workforceSettings.Prop("applied");
            if (applied?.Prop("outsideFileToolReadsBlocked")?.ValueKind != JsonValueKind.False ||
                applied?.Prop("outsideFileToolWritesBlocked")?.ValueKind != JsonValueKind.False)
                throw new WorkforceSessionBlockedException("Claude did not confirm unrestricted file access. Check the settings that block reading or writing outside working directories.");
        }

        SlashCommands = init.Prop("commands") is { } cmds
            ? cmds.EnumerateArray().Select(c => c.Str("name")).OfType<string>().ToList()
            : [];
    }

    internal static bool IsMissingWorkforceSession(string message, string id) =>
        message.Contains($"No conversation found with session ID: {id}", StringComparison.OrdinalIgnoreCase) ||
        message.Contains($"No conversation found with session ID {id}", StringComparison.OrdinalIgnoreCase);

    public Task SendAsync(UserTurn turn, CancellationToken ct = default) =>
        SendAsync(turn, File.ReadAllBytesAsync, ct);

    /// <summary>Sends the user frame, reading attachment bytes through <paramref name="readAllBytes"/> (injected for tests).</summary>
    internal async Task SendAsync(UserTurn turn, Func<string, CancellationToken, Task<byte[]>> readAllBytes, CancellationToken ct = default)
    {
        var payloads = new List<AttachmentPayload>(turn.Attachments.Count);
        foreach (var attachment in turn.Attachments)
        {
            if (attachment.Kind == TurnAttachmentKind.Text && new FileInfo(attachment.Path).Length > 32_768)
            {
                payloads.Add(new AttachmentPayload(attachment, []));
                continue;
            }
            var bytes = await readAllBytes(attachment.Path, ct).ConfigureAwait(false);
            payloads.Add(new AttachmentPayload(attachment, bytes));
        }

        await WriteLineAsync(BuildUserMessageFrame(turn.ProviderText, payloads), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The Claude CLI folds a user message written while a turn runs into that turn (one result closes both), which is how
    /// the chat steers. It gives no turn id to guard with, so the caller checks the running task itself; a broken pipe leaves
    /// the outcome unknown and the message is not sent again.
    /// </summary>
    public async Task<SteerOutcome> SteerAsync(UserTurn turn, string? expectedTurnId, CancellationToken ct = default)
    {
        try
        {
            await SendAsync(turn, ct).ConfigureAwait(false);
            return SteerOutcome.Delivered;
        }
        catch (InvalidOperationException)
        {
            return SteerOutcome.Rejected;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
            return SteerOutcome.Ambiguous;
        }
    }

    public Task InterruptAsync(CancellationToken ct = default) =>
        SendControlRequestAsync("interrupt", _ => { }, ct);

    /// <summary>Stops a background task (a subagent that outlived its turn); false when the CLI refuses.</summary>
    public async Task<bool> CancelTaskAsync(string taskId, CancellationToken ct = default)
    {
        try
        {
            await SendControlRequestAsync("stop_task", request => request["task_id"] = taskId, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// The stream-json control channel can switch the permission mode of a running
    /// session - the same switch the CLI's own plan-mode toggle uses - so a turn can
    /// run as plan without restarting the process.
    /// </summary>
    public async Task<bool> TrySetPermissionModeAsync(string mode, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await SendControlRequestAsync("set_permission_mode", request => request["mode"] = mode, timeout.Token)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Older CLI without the subtype, or the process is gone; the caller phrases the request instead.
            return false;
        }
    }

    /// <summary>The efforts apply_flag_settings accepts; "max" exists only as a spawn flag.</summary>
    private static readonly HashSet<string> LiveSwitchEfforts =
    [
with(StringComparer.Ordinal),         "low", "medium", "high", "xhigh",
    ];

    /// <summary>
    /// Live model and effort switches over the control channel: <c>set_model</c> for the
    /// model (omitting it resets to the CLI default), <c>apply_flag_settings</c> with an
    /// <c>effortLevel</c> for the effort - the same session-scoped toggle the CLI's own
    /// /model and /effort pickers use. Effort "max" (spawn-only) or an older CLI that
    /// rejects the subtypes returns false so the caller restarts instead.
    /// </summary>
    public async Task<bool> TrySetModelEffortAsync(string? model, string? effort, CancellationToken ct = default)
    {
        if (effort is { Length: > 0 } && !LiveSwitchEfforts.Contains(effort))
        {
            return false;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));

        try
        {
            await SendControlRequestAsync(id => BuildSetModelFrame(id, model), timeout.Token)
                .ConfigureAwait(false);

            if (effort is { Length: > 0 })
            {
                await SendControlRequestAsync(id => BuildApplyEffortFrame(id, effort), timeout.Token)
                    .ConfigureAwait(false);
                _liveEffort = effort;
            }

            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException)
        {
            // Older CLI without the subtypes, or the process is gone; the caller restarts with new spawn arguments.
            return false;
        }
    }

    /// <summary>
    /// Builds the <c>set_model</c> control frame. An absent model resets to the session
    /// default - the CLI documents omitted, null and "default" as equivalent. Exposed
    /// for the regression test that pins the shape.
    /// </summary>
    public static object BuildSetModelFrame(string requestId, string? model) =>
        BuildControlRequestFrame(requestId, "set_model", request =>
        {
            if (model is { Length: > 0 } picked)
            {
                request["model"] = picked;
            }
        });

    /// <summary>
    /// Builds the <c>apply_flag_settings</c> frame that switches effort live - the
    /// session-scoped toggle behind the CLI's own /effort picker. Exposed for the
    /// regression test that pins the shape.
    /// </summary>
    public static object BuildApplyEffortFrame(string requestId, string effort) =>
        BuildControlRequestFrame(requestId, "apply_flag_settings", request =>
            request["settings"] = new Dictionary<string, object?> { ["effortLevel"] = effort });

    /// <summary>An attachment with its raw bytes, encoded for the wire by the frame builder.</summary>
    public readonly record struct AttachmentPayload(TurnAttachment Attachment, byte[] Bytes);

    /// <summary>
    /// Builds the <c>user</c> frame: the text block plus one content block per
    /// attachment - <c>image</c> for pictures, <c>document</c> for PDFs and text
    /// files - in API content-block shape, which is what stream-json input forwards.
    /// Images and PDFs travel base64; text documents take a plain-text source with
    /// the raw UTF-8 in <c>data</c>, which is what the API expects for text/plain.
    /// Exposed for the regression test that pins the shape.
    /// </summary>
    public static object BuildUserMessageFrame(string text, IReadOnlyList<AttachmentPayload> payloads)
    {
        var content = new List<object>();
        var remainingTextBytes = 32_768;

        if (text.Length > 0)
        {
            content.Add(new { type = "text", text });
        }

        foreach (var payload in payloads)
        {
            switch (payload.Attachment.Kind)
            {
                case TurnAttachmentKind.Image:
                    var imageType = MediaTypes.TryGetValue(
                        System.IO.Path.GetExtension(payload.Attachment.Path).ToLowerInvariant(), out var image) ? image : "image/png";
                    content.Add(new
                    {
                        type = "image",
                        source = new { type = "base64", media_type = imageType, data = Convert.ToBase64String(payload.Bytes) },
                    });
                    break;

                case TurnAttachmentKind.Pdf:
                    content.Add(new
                    {
                        type = "document",
                        source = new { type = "base64", media_type = "application/pdf", data = Convert.ToBase64String(payload.Bytes) },
                    });
                    break;

                default: // Text
                    if (payload.Bytes.Length == 0 || payload.Bytes.Length > remainingTextBytes)
                    {
                        content.Add(new { type = "text", text = $"[Attached file: {System.Text.Json.JsonSerializer.Serialize(payload.Attachment.Path)}]\nFile content was not embedded to preserve context space. Read this local file with tools in bounded sections as needed; avoid dumping the entire file, especially embedded base64 data in HTML." });
                        break;
                    }
                    remainingTextBytes -= payload.Bytes.Length;
                    content.Add(new
                    {
                        type = "document",
                        source = new { type = "text", media_type = "text/plain", data = Encoding.UTF8.GetString(payload.Bytes) },
                    });
                    break;
            }
        }

        return new
        {
            type = "user",
            message = new { role = "user", content },
        };
    }

    /// <summary>The image formats the API's base64 image source accepts.</summary>
    private static readonly Dictionary<string, string> MediaTypes = new(StringComparer.Ordinal)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
    };

    public Task RespondToApprovalAsync(string requestId, ApprovalDecision decision, CancellationToken ct = default) =>
        WriteLineAsync(BuildApprovalResponse(requestId, decision), ct);

    /// <summary>
    /// Builds the <c>control_response</c> frame that answers a <c>can_use_tool</c> request.
    /// </summary>
    /// <remarks>
    /// The CLI validates this shape strictly and wants exactly
    /// <c>{behavior:'allow', updatedInput?: object}</c> or <c>{behavior:'deny', message: string}</c>.
    /// Sending <c>updatedInput: null</c> is rejected — and the rejection surfaces only as a
    /// tool_result error inside the transcript, so the key must be omitted unless the user
    /// actually edited the tool input. Exposed for the regression test that pins this.
    /// </remarks>
    public static object BuildApprovalResponse(string requestId, ApprovalDecision decision)
    {
        var payload = new Dictionary<string, object?>();

        if (decision.Behavior == ApprovalBehavior.Allow)
        {
            payload["behavior"] = "allow";

            if (decision.UpdatedInput is { ValueKind: JsonValueKind.Object } updated)
            {
                payload["updatedInput"] = updated;
            }

            // An accepted shortcut ("allow access to src", "always allow npm test") goes back as
            // the CLI's own permission update, so it applies beyond this one call. Mode changes
            // are applied host-side (the session switches mode), so they need no update here.
            if (decision.AcceptedSuggestion is { Type: not "setMode", Raw: { ValueKind: JsonValueKind.Object } raw })
            {
                payload["updatedPermissions"] = new[] { raw };
            }
        }
        else
        {
            payload["behavior"] = "deny";
            payload["message"] = decision.Message ?? "Denied by the user.";
        }

        return new
        {
            type = "control_response",
            response = new
            {
                subtype = "success",
                request_id = requestId,
                response = payload,
            },
        };
    }

    /// <summary>
    /// The request id and subtype of a CLI-to-host <c>control_request</c> this host has
    /// no handler for - anything but <c>can_use_tool</c> (hook callbacks, SDK MCP
    /// messages, MCP elicitations...) - or null for every other line.
    /// </summary>
    public static (string RequestId, string Subtype)? UnsupportedControlRequest(string line)
    {
        if (!line.Contains("\"control_request\"", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (root.Str("type") != "control_request" ||
                root.Str("request_id") is not { Length: > 0 } requestId ||
                root.Prop("request") is not { } request)
            {
                return null;
            }

            var subtype = request.Str("subtype") ?? "unknown";
            return subtype == "can_use_tool" ? null : (requestId, subtype);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The error <c>control_response</c> that tells the CLI a request is not supported here.</summary>
    public static object BuildUnsupportedControlResponse(string requestId, string subtype) => new
    {
        type = "control_response",
        response = new
        {
            subtype = "error",
            request_id = requestId,
            error = $"Codale does not support the '{subtype}' control request.",
        },
    };

    /// <summary>Serialises a frame exactly as it is written to the CLI's stdin.</summary>
    public static string SerializeFrame(object frame) => JsonSerializer.Serialize(frame, WireJson);

    /// <summary>
    /// Sends a <c>control_request</c> and awaits its <c>control_response</c>, returning the
    /// success payload (empty for subtypes the CLI merely acknowledges). Throws
    /// <see cref="InvalidOperationException"/> when the CLI answers with an error - e.g.
    /// an older build without the subtype.
    /// </summary>
    private Task<JsonElement> SendControlRequestAsync(
        string subtype, Action<Dictionary<string, object?>> configure, CancellationToken ct) =>
        SendControlRequestAsync(id => BuildControlRequestFrame(id, subtype, configure), ct);

    private async Task<JsonElement> SendControlRequestAsync(Func<string, object> buildFrame, CancellationToken ct)
    {
        var id = $"codale_{Interlocked.Increment(ref _controlRequestCounter)}";
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_pendingControl)
        {
            _pendingControl[id] = completion;
        }

        try
        {
            await WriteLineAsync(buildFrame(id), ct).ConfigureAwait(false);

            return await completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The read loop failed the request (process died); surface it as a timeout.
            // Give the stderr reader a moment to drain: the exit reason is usually the only clue.
            if (_errorLoop is { } errorLoop)
            {
                await Task.WhenAny(errorLoop, Task.Delay(500, CancellationToken.None)).ConfigureAwait(false);
            }

            var stderr = string.Join(Environment.NewLine, StderrSnapshot().TakeLast(8));
            throw new TimeoutException(
                $"claude did not answer the '{id}' control request." +
                (stderr.Length > 0 ? $" It exited with: {stderr}" : " It exited without any error output."));
        }
        finally
        {
            lock (_pendingControl)
            {
                _pendingControl.Remove(id);
            }
        }
    }

    /// <summary>Builds a <c>control_request</c> envelope. Exposed for the regression tests that pin frame shapes.</summary>
    public static object BuildControlRequestFrame(string requestId, string subtype, Action<Dictionary<string, object?>>? configure = null)
    {
        var request = new Dictionary<string, object?> { ["subtype"] = subtype };
        configure?.Invoke(request);

        return new { type = "control_request", request_id = requestId, request };
    }

    private string[] StderrSnapshot()
    {
        lock (_stderr)
        {
            return [.. _stderr];
        }
    }

    private async Task WriteLineAsync(object frame, CancellationToken ct)
    {
        var process = _process ?? throw new InvalidOperationException("Session not started.");
        var json = JsonSerializer.Serialize(frame, WireJson);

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

    private async Task ReadLoopAsync(Process process)
    {
        try
        {
            while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                HandleControlResponse(line);

                if (UnsupportedControlRequest(line) is var (requestId, subtype))
                {
                    if (_options.WorkforceAccess != WorkforceSessionAccess.Default &&
                        (subtype.Contains("elicitation", StringComparison.OrdinalIgnoreCase) ||
                            subtype.Contains("input", StringComparison.OrdinalIgnoreCase)))
                    {
                        await _events.Writer.WriteAsync(new WorkforceProviderBlocked(
                            $"Claude requested user input through {subtype}. Complete the required sign-in or provide the requested information."))
                            .ConfigureAwait(false);
                        return;
                    }
                    // The CLI blocks until every control request is answered. One the
                    // host has no handler for used to be dropped silently, which froze
                    // the turn for good; an error reply lets the CLI carry on.
                    await WriteLineAsync(BuildUnsupportedControlResponse(requestId, subtype), CancellationToken.None)
                        .ConfigureAwait(false);
                    await _events.Writer.WriteAsync(new AgentError(
                        $"The CLI asked Codale for \"{subtype}\", which Codale does not support yet; it was declined so the turn can continue."))
                        .ConfigureAwait(false);
                    continue;
                }

                foreach (var e in _parser.Parse(line))
                {
                    if (e is SessionInitialized initialized && _options.WorkforceAccess != WorkforceSessionAccess.Default)
                    {
                        var reason = _options.WorkforceAccess switch
                        {
                            WorkforceSessionAccess.Manager when initialized.Tools.Count != 0 =>
                                "Claude exposed tools to the manager. Check managed settings or choose a profile that permits tool-free coordination.",
                            WorkforceSessionAccess.Specialist when initialized.PermissionMode != "bypassPermissions" =>
                                "Claude started without bypass permissions. Enable it in the CLI policy for this specialist's profile.",
                            _ => null,
                        };
                        if (reason is not null)
                        {
                            await _events.Writer.WriteAsync(new WorkforceProviderBlocked(reason)).ConfigureAwait(false);
                            return;
                        }
                    }
                    if (e.SessionId is { Length: > 0 } id)
                    {
                        SessionId = id;
                    }

                    var published = e is AssistantMessageCompleted { ParentToolUseId: null } reply
                        ? reply with { Effort = _liveEffort }
                        : e;
                    await _events.Writer.WriteAsync(published).ConfigureAwait(false);
                }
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
            lock (_pendingControl)
            {
                foreach (var completion in _pendingControl.Values)
                {
                    completion.TrySetCanceled();
                }

                _pendingControl.Clear();
            }

            _events.Writer.TryComplete();
        }
    }

    /// <summary>
    /// Routes a <c>control_response</c> to its awaiting sender. The envelope carries
    /// <c>subtype:"success"</c> with the payload under <c>response</c>, or
    /// <c>subtype:"error"</c> with a human-readable <c>error</c> string.
    /// </summary>
    private void HandleControlResponse(string line)
    {
        if (!line.Contains("\"control_response\"", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (root.Str("type") != "control_response" || root.Prop("response") is not { } response)
            {
                return;
            }

            var requestId = response.Str("request_id");

            lock (_pendingControl)
            {
                if (requestId is null || !_pendingControl.Remove(requestId, out var completion))
                {
                    return;
                }

                if (response.Str("subtype") == "error")
                {
                    completion.TrySetException(new InvalidOperationException(
                        $"claude rejected the control request: {response.Str("error") ?? "unknown error"}"));
                }
                else
                {
                    completion.TrySetResult(
                        response.Prop("response") is { } payload ? payload.Clone() : default);
                }
            }
        }
        catch (JsonException)
        {
            // Not our frame; the parser will classify it.
        }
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

    public async Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(CancellationToken ct = default)
    {
        // Newer CLIs answer a list_models control request with the same catalogue their
        // own /model picker shows - provider-backed custom models included. The response
        // shape is undocumented, so parsing is optional-tolerant and anything the CLI
        // cannot supply falls back to the documented aliases.
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));

            var catalog = await SendControlRequestAsync("list_models", _ => { }, timeout.Token)
                .ConfigureAwait(false);

            var listed = ParseModelCatalog(catalog);
            return listed.Count > 0 ? listed : _initModels;
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            // Older CLI without the subtype: the handshake's own catalogue, if it carried one.
            return _initModels;
        }
    }

    /// <summary>
    /// Reads <c>{models:[{id,name,...}]}</c>-shaped catalogues, tolerating field renames.
    /// Exposed for the regression test that pins the tolerant parsing.
    /// </summary>
    public static List<AgentModelInfo> ParseModelCatalog(JsonElement catalog)
    {
        var models = new List<AgentModelInfo>();

        if (catalog.ValueKind is not JsonValueKind.Object ||
            catalog.Prop("models") is not { ValueKind: JsonValueKind.Array } entries)
        {
            return models;
        }

        foreach (var entry in entries.EnumerateArray())
        {
            var id = entry.Str("id") ?? entry.Str("model") ?? entry.Str("value");
            if (id is not { Length: > 0 })
            {
                continue;
            }

            var efforts = new List<string>();
            if ((entry.Prop("supportedReasoningEfforts") ?? entry.Prop("supportedEfforts") ?? entry.Prop("supportedEffortLevels"))
                is { ValueKind: JsonValueKind.Array } effortList)
            {
                efforts.AddRange(effortList.EnumerateArray()
                    .Select(e => e.Str("reasoningEffort") ?? e.Str("effort") ?? e.GetString())
                    .OfType<string>());
            }

            models.Add(new AgentModelInfo
            {
                Id = id,
                DisplayName = entry.Str("displayName") ?? entry.Str("name") ?? entry.Str("label") ?? id,
                Description = entry.Str("description"),
                IsDefault = entry.Bool("isDefault") || entry.Bool("default"),
                DefaultEffort = entry.Str("defaultReasoningEffort") ?? entry.Str("defaultEffort"),
                SupportedEfforts = efforts,
            });
        }

        return models;
    }

    public async ValueTask DisposeAsync()
    {
        if (_process is { } process)
        {
            if (_processJob is { } job)
            {
                job.Dispose();
                _processJob = null;
            }
            else ProcessUtil.TryKillTree(process);

            await Task.WhenAll(_readLoop ?? Task.CompletedTask, _errorLoop ?? Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            process.Dispose();
            _process = null;
        }

        _stdinLock.Dispose();
    }
}
