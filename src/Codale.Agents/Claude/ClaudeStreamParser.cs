using System.Text.Json;

using Codale.Core.Agents;
using Codale.Core.Text;

namespace Codale.Agents.Claude;

/// <summary>
/// Maps one line of <c>claude --output-format stream-json</c> onto zero or more
/// <see cref="AgentEvent"/>s.
/// </summary>
/// <remarks>
/// Keep one parser per stream so turn results can be matched to the main model.
/// Recorded streams can be replayed without a CLI. See <c>tests/fixtures/claude/</c>.
/// </remarks>
public sealed class ClaudeStreamParser
{
    private string? _mainModel;
    internal WorkforceSessionAccess WorkforceAccess { get; init; }

    /// <summary>
    /// System subtypes that are real protocol members but carry nothing the UI needs.
    /// Listed explicitly so anything genuinely new still surfaces as <see cref="UnknownEvent"/>.
    /// The task_* family is the CLI's background-task lifecycle (spawned shells, queued
    /// jobs) - chatter, not transcript material; file changes arrive as tool results.
    /// </summary>
    private static readonly HashSet<string> IgnoredSystemSubtypes =
    [
        "hook_started",
        "thinking_tokens",
        "background_tasks_changed",
        "task_updated",
        "task_progress",

        // Lifecycle pings: hook streaming, session-state transitions and file
        // persistence bookkeeping. None of them changes what the transcript shows.
        "hook_progress",
        "session_state_changed",
        "files_persisted",
        "post_turn_summary",
        "permission_check_status",
    ];

    /// <summary>
    /// Message types that are real protocol members but carry nothing the UI needs.
    /// <c>tool_progress</c> streams a running tool's intermediate state; the tool row
    /// already shows a running state, and the finished result arrives on its own.
    /// </summary>
    private static readonly HashSet<string> IgnoredMessageTypes = ["tool_progress", "command_lifecycle"];

    public IEnumerable<AgentEvent> Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return [];
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            // The CLI also writes non-JSON noise on occasion; never let it kill the session.
            return [new UnknownEvent("unparseable", Truncate(line))];
        }

        using (doc)
        {
            // Events outlive the document, so the only element they keep (a tool's input) is cloned out of it.
            return [.. ParseRoot(doc.RootElement, line)];
        }
    }

    private IEnumerable<AgentEvent> ParseRoot(JsonElement root, string raw)
    {
        var type = root.Str("type");
        var sessionId = root.Str("session_id");
        var uuid = root.Str("uuid");
        var timestamp = root.Timestamp("timestamp");

        IEnumerable<AgentEvent> events = type switch
        {
            "system" => ParseSystem(root, raw),
            "assistant" => ParseAssistant(root),
            "user" => ParseUser(root),
            "stream_event" => ParseStreamEvent(root),
            "result" => ParseResultEvents(root),
            "rate_limit_event" => [ParseRateLimit(root)],
            "control_request" => ParseControlRequest(root),

            // The CLI takes back a control request of its own (an open permission prompt when the
            // turn is interrupted). Older builds nest the id under "request".
            "control_cancel_request" => (root.Str("request_id") ?? root.Prop("request")?.Str("request_id")) is { Length: > 0 } cancelled
                ? [new ApprovalCancelled(cancelled)]
                : [],

            // Tolerated at either level: some CLI builds wrap it in "system", some
            // send the bare type.
            "conversation_reset" => [new ConversationReset()],

            "prompt_suggestion" => root.Str("suggestion") is { Length: > 0 } suggestion ? [new PromptSuggested(suggestion.Trim())] : [],

            // Answers to our own control requests are correlated by the driver, not the UI.
            "control_response" => [],

            _ when type is not null && IgnoredMessageTypes.Contains(type) => [new CliMessageIgnored(type, Truncate(raw))],

            _ => [new UnknownEvent(type ?? "missing-type", Truncate(raw))],
        };

        foreach (var e in events)
        {
            if (e is SessionInitialized init)
            {
                _mainModel = init.Model;
            }
            else if (e is AssistantMessageCompleted { ParentToolUseId: null, Usage: not null } message &&
                message.Model is not ("unknown" or "<synthetic>"))
            {
                _mainModel = message.Model;
            }

            yield return e with { SessionId = sessionId, Uuid = uuid, Timestamp = timestamp };
        }
    }

    private IEnumerable<AgentEvent> ParseSystem(JsonElement root, string raw)
    {
        var subtype = root.Str("subtype");

        switch (subtype)
        {
            case "init":
                yield return new SessionInitialized
                {
                    Model = root.Str("model") ?? "unknown",
                    WorkingDirectory = root.Str("cwd") ?? "",
                    PermissionMode = root.Str("permissionMode") ?? "default",
                    Tools = root.StrArray("tools"),
                    SlashCommands = root.StrArray("slash_commands"),
                    Agents = root.StrArray("agents"),
                    Skills = root.StrArray("skills"),
                    Version = root.Str("claude_code_version"),
                };
                break;

            case "permission_denied":
                yield return new PermissionDenied
                {
                    ToolName = root.Str("tool_name") ?? "unknown",
                    ToolUseId = root.Str("tool_use_id"),
                    Message = root.Str("message"),
                    ReasonType = root.Str("decision_reason_type"),
                    Reason = root.Str("decision_reason"),
                };
                break;

            case "conversation_reset":
                yield return new ConversationReset();
                break;

            case "compact_boundary":
                var meta = root.Prop("compact_metadata");
                yield return new ConversationCompacted(
                    meta?.Str("trigger"),
                    meta?.Int("pre_tokens"),
                    meta?.Int("post_tokens"));
                break;

            case "hook_response":
                var outcome = root.Str("outcome");
                var exitCode = root.Int("exit_code");
                if ((exitCode is { } code && code != 0) || (outcome is not null && outcome != "success"))
                {
                    var stderr = root.Str("stderr");
                    yield return new HookFailed(
                        root.Str("hook_name") ?? "hook",
                        root.Str("hook_event"),
                        exitCode,
                        outcome,
                        string.IsNullOrWhiteSpace(stderr) ? root.Str("output") : stderr);
                }
                else
                {
                    yield return new CliMessageIgnored("system/hook_response", Truncate(raw));
                }

                break;

            case "status":
                if (root.Str("status") is { Length: > 0 } status)
                {
                    yield return new CliStatusChanged(status);
                }

                break;

            case "informational":
                yield return (root.Str("message") ?? root.Str("text") ?? root.Str("content")) is { Length: > 0 } info
                    ? new CliInformation(info.Trim())
                    : new CliMessageIgnored("system/informational", Truncate(raw));

                break;

            case "api_retry":
                // The CLI is backing off after a failed API call; say so rather than let
                // the turn look hung. Fields are optional across CLI builds.
                var attempt = root.Int("attempt");
                var maxRetries = root.Int("max_retries");
                var delayMs = root.Int("retry_delay_ms");
                var errorStatus = root.Int("error_status");
                if (WorkforceAccess != WorkforceSessionAccess.Default && errorStatus is 401 or 403)
                {
                    yield return new WorkforceProviderBlocked(errorStatus == 401
                        ? "Claude authentication failed. Sign in again or update this profile's credentials."
                        : "Claude was denied access. Check this profile's account permissions and managed settings.");
                    break;
                }
                var retry = attempt is { } n
                    ? maxRetries is { } max ? $"retry {n} of {max}" : $"retry {n}"
                    : "retrying";
                var cause = RetryCause(errorStatus, root.Str("error"));
                var wait = delayMs is { } ms and > 0 ? $" in {Math.Max(1, (int)Math.Round(ms / 1000.0))}s" : "";
                yield return new CliInformation($"{cause}: {retry}{wait}.") { IsWarning = true, IsRetry = true };
                break;

            case "commands_changed":
                var names = (root.Prop("commands") ?? root.Prop("slash_commands")) is { ValueKind: JsonValueKind.Array } list
                    ? list.EnumerateArray()
                        .Select(c => c.ValueKind == JsonValueKind.String ? c.GetString() : c.Str("name"))
                        .OfType<string>()
                        .ToList()
                    : [];

                yield return names.Count > 0
                    ? new CommandsChanged(names)
                    : new CliMessageIgnored("system/commands_changed", Truncate(raw));
                break;

            case "dev_intent":
                if (root.Str("kind") is { Length: > 0 } intentKind)
                {
                    yield return new DevIntentDetected(intentKind, root.Str("trigger"));
                }

                break;

            case "vcs_state_changed":
                yield return new VcsStateChanged();
                break;

            case "code_change_published":
                // The CLI detected a published review in command output. Its URL is
                // informational, not proof of a trusted host or a successful merge.
                yield return root.Str("url") is { } reviewUrl && !string.IsNullOrWhiteSpace(reviewUrl)
                    ? new CliInformation($"Code change published: {reviewUrl.Trim()}")
                    : new CliMessageIgnored("system/code_change_published", Truncate(raw));
                break;

            case "task_started" or "task_notification":
                if (root.Str("task_id") is { Length: > 0 } taskId)
                {
                    yield return new BackgroundTaskChanged(
                        taskId,
                        root.Str("tool_use_id"),
                        subtype == "task_started" ? null : root.Str("status") ?? "completed",
                        subtype == "task_started" ? root.Str("prompt") : null);
                }

                break;

            default:
                yield return subtype is not null && IgnoredSystemSubtypes.Contains(subtype)
                    ? new CliMessageIgnored($"system/{subtype}", Truncate(raw))
                    : new UnknownEvent($"system/{subtype ?? "?"}", Truncate(raw));

                break;
        }
    }

    private IEnumerable<AgentEvent> ParseAssistant(JsonElement root)
    {
        if (root.Prop("message") is not { } message)
        {
            yield break;
        }

        // Claude also wraps API failures as assistant messages. They are CLI
        // diagnostics, so never turn their text into a conversation reply.
        if (root.Str("error") is { Length: > 0 } error)
        {
            if (WorkforceAccess != WorkforceSessionAccess.Default && Workforce.WorkforceAgent.AccessFailure(error) is { } reason)
            {
                yield return new WorkforceProviderBlocked(reason);
                yield break;
            }
            var detail = ContentAsText(message.Prop("content"));
            yield return new AgentError(string.IsNullOrWhiteSpace(detail)
                ? RetryCause(null, error) + "."
                : RepairMojibake(detail));
            yield break;
        }

        var parentToolUseId = root.Str("parent_tool_use_id");
        var model = message.Str("model") ?? "unknown";
        var messageId = message.Str("id") ?? "";

        var text = new System.Text.StringBuilder();
        var hasThinking = false;
        var thinking = new System.Text.StringBuilder();

        foreach (var block in message.Items("content"))
        {
            switch (block.Str("type"))
            {
                case "text":
                    text.Append(block.Str("text"));
                    break;

                case "thinking":
                    hasThinking = true;
                    thinking.Append(block.Str("thinking"));
                    break;

                case "tool_use":
                    yield return new ToolCallStarted
                    {
                        ToolUseId = block.Str("id") ?? "",
                        ToolName = block.Str("name") ?? "unknown",
                        Input = CloneInput(block.Prop("input")),
                        ParentToolUseId = parentToolUseId,
                    };
                    break;
            }
        }

        yield return new AssistantMessageCompleted
        {
            MessageId = messageId,
            Model = model,
            Text = text.ToString(),
            HasThinking = hasThinking,
            Thinking = thinking.Length > 0 ? thinking.ToString() : null,
            Usage = ParseUsage(message.Prop("usage")),
            ParentToolUseId = parentToolUseId,
        };
    }

    private static IEnumerable<AgentEvent> ParseUser(JsonElement root)
    {
        if (root.Prop("message") is not { } message)
        {
            yield break;
        }

        // The structured result sits beside the message, not inside the content block.
        var fileChange = ParseFileChange(root.Prop("tool_use_result"));

        foreach (var block in message.Items("content"))
        {
            if (block.Str("type") != "tool_result")
            {
                continue;
            }

            yield return new ToolCallCompleted
            {
                ToolUseId = block.Str("tool_use_id") ?? "",
                IsError = block.Bool("is_error"),
                ResultText = ContentAsText(block.Prop("content")),
                FileChange = fileChange,
                Images = ImagesOf(block.Prop("content")),
            };
        }
    }

    private static IEnumerable<AgentEvent> ParseStreamEvent(JsonElement root)
    {
        if (root.Prop("event") is not { } ev)
        {
            yield break;
        }

        var parent = root.Str("parent_tool_use_id");

        // Z.ai-style endpoints put zeros on the assistant message and report the request's
        // real usage only here, when the message stops.
        if (ev.Str("type") == "message_delta")
        {
            if (ParseUsage(ev.Prop("usage")) is { } usage)
            {
                yield return new UsageUpdated(usage)
                {
                    MessageId = root.Str("api_message_id"),
                    ParentToolUseId = parent,
                };
            }

            yield break;
        }

        if (ev.Str("type") != "content_block_delta" || ev.Prop("delta") is not { } delta)
        {
            yield break;
        }

        switch (delta.Str("type"))
        {
            case "text_delta" when delta.Str("text") is { Length: > 0 } t:
                yield return new AssistantTextDelta(t) { ParentToolUseId = parent };
                break;

            case "thinking_delta" when delta.Str("thinking") is { Length: > 0 } t:
                yield return new AssistantThinkingDelta(t) { ParentToolUseId = parent };
                break;

                // signature_delta and input_json_delta carry no user-visible text.
        }
    }

    private IEnumerable<AgentEvent> ParseResultEvents(JsonElement root)
    {
        if (WorkforceAccess != WorkforceSessionAccess.Default &&
            root.Prop("permission_denials") is { ValueKind: JsonValueKind.Array } denials && denials.GetArrayLength() > 0)
        {
            var tool = denials[0].Str("tool_name") ?? "A Claude tool";
            yield return new WorkforceProviderBlocked($"{tool} was refused. Check the provider policy or grant access for the operation.");
        }
        yield return ParseResult(root);
    }

    private AgentEvent ParseResult(JsonElement root)
    {
        var usage = ParseUsage(root.Prop("usage"));

        return new TurnCompleted
        {
            Subtype = root.Str("subtype") ?? "unknown",
            TotalCostUsd = root.Dec("total_cost_usd"),
            ApiDuration = root.Int("duration_api_ms") is { } ms ? TimeSpan.FromMilliseconds(ms) : null,
            StopReason = root.Str("stop_reason"),
            Usage = usage,
            ContextWindow = ReadContextWindow(root),

            // "[ede_diagnostic] ..." entries are the CLI's debugging breadcrumbs, not reasons.
            Errors = [.. root.StrArray("errors").Where(e => !e.StartsWith('[')).Select(RepairMojibake)],
        };
    }

    private int? ReadContextWindow(JsonElement root)
    {
        if (root.Prop("modelUsage") is not { ValueKind: JsonValueKind.Object } modelUsage)
        {
            return null;
        }

        if (_mainModel is { Length: > 0 } model && modelUsage.TryGetProperty(model, out var exact))
        {
            return exact.Int("contextWindow") is > 0 and int window ? window : null;
        }

        // Result keys can include a snapshot date or a context variant. Accept a single
        // matching entry so a secondary model can never win by appearing later in JSON.
        var key = _mainModel is { Length: > 0 } main && main != "unknown" ? ModelKey(main) : null;
        var matches = modelUsage.EnumerateObject().Where(entry => key is null ||
            ModelKey(entry.Name) == key ||
            (entry.Value.Str("canonicalModel") is { } canonical && ModelKey(canonical) == key))
            .Take(2).ToArray();
        return matches.Length == 1 && matches[0].Value.Int("contextWindow") is > 0 and int matchedWindow
            ? matchedWindow
            : null;
    }

    private static string ModelKey(string model)
    {
        var bracket = model.IndexOf('[');
        return (bracket > 0 ? model[..bracket] : model).Trim().ToLowerInvariant();
    }

    /// <summary>
    /// The CLI has written result errors as UTF-8 read back as Windows-1252 ("â€”" for "—").
    /// Reversing that is lossless when it applies; text that does not round-trip is kept as is.
    /// </summary>
    private static string RepairMojibake(string text)
    {
        if (!text.Contains('â') && !text.Contains('Ã'))
        {
            return text;
        }

        try
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var bytes = System.Text.Encoding.GetEncoding(1252, System.Text.EncoderFallback.ExceptionFallback, System.Text.DecoderFallback.ExceptionFallback).GetBytes(text);
            return new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (Exception ex) when (ex is System.Text.EncoderFallbackException or System.Text.DecoderFallbackException or ArgumentException)
        {
            return text;
        }
    }

    private static AgentEvent ParseRateLimit(JsonElement root)
    {
        var info = root.Prop("rate_limit_info") ?? default;
        var windows = info.Prop("unifiedWindows");
        var fiveHour = windows?.Prop("five_hour");
        var sevenDay = windows?.Prop("seven_day");

        return new RateLimitUpdated(new RateLimitSnapshot
        {
            Status = info.Str("status"),
            LimitType = info.Str("rateLimitType"),
            IsUsingOverage = info.Bool("isUsingOverage"),
            FiveHourUtilization = fiveHour?.Dbl("utilization"),
            FiveHourResetsAt = fiveHour?.EpochSeconds("resetsAt"),
            SevenDayUtilization = sevenDay?.Dbl("utilization"),
            SevenDayResetsAt = sevenDay?.EpochSeconds("resetsAt"),
        });
    }

    private static IEnumerable<AgentEvent> ParseControlRequest(JsonElement root)
    {
        if (root.Prop("request") is not { } request || request.Str("subtype") != "can_use_tool")
        {
            yield break;
        }

        var suggestions = new List<PermissionSuggestion>();
        foreach (var s in request.Items("permission_suggestions"))
        {
            if (s.Str("type") is { } t)
            {
                suggestions.Add(new PermissionSuggestion
                {
                    Type = t,
                    Mode = s.Str("mode"),
                    Destination = s.Str("destination"),
                    Behavior = s.Str("behavior"),
                    Directories = [.. s.Items("directories")
                        .Where(d => d.ValueKind == JsonValueKind.String)
                        .Select(d => d.GetString()!)],
                    Rules = [.. s.Items("rules")
                        .Select(r => (Tool: r.Str("toolName") ?? "", Content: r.Str("ruleContent")))
                        .Where(r => r.Tool.Length > 0)],
                    Raw = s.Clone(),
                });
            }
        }

        yield return new ApprovalRequested
        {
            RequestId = root.Str("request_id") ?? "",
            ToolName = request.Str("tool_name") ?? "unknown",
            DisplayName = request.Str("display_name"),
            ToolUseId = request.Str("tool_use_id"),
            Input = CloneInput(request.Prop("input")),
            Suggestions = suggestions,
        };
    }

    private static UsageSnapshot? ParseUsage(JsonElement? usage)
    {
        if (usage is not { ValueKind: JsonValueKind.Object } u)
        {
            return null;
        }

        var snapshot = new UsageSnapshot
        {
            InputTokens = u.Int("input_tokens") ?? 0,
            OutputTokens = u.Int("output_tokens") ?? 0,
            CacheReadInputTokens = u.Int("cache_read_input_tokens") ?? 0,
            CacheCreationInputTokens = u.Int("cache_creation_input_tokens") ?? 0,
            CacheUsageReported = u.Int("cache_read_input_tokens") is not null,
            ThinkingTokens = u.Prop("output_tokens_details")?.Int("thinking_tokens") ?? 0,
        };

        // An all-zero block is a placeholder (Z.ai's assistant messages), not a reading:
        // taking it would empty the context meter.
        return snapshot.TotalTokens > 0 ? snapshot : null;
    }

    /// <summary>
    /// Reads a file tool's structured result. Write results say what they did in
    /// "type"; Edit and MultiEdit results carry no type at all - only the strings they
    /// swapped and the patch - so an edit-shaped result without one is an update.
    /// Shared with the transcript reader, whose stored "toolUseResult" is the same shape.
    /// </summary>
    internal static FileChange? ParseFileChange(JsonElement? result)
    {
        if (result is not { ValueKind: JsonValueKind.Object } r || r.Str("filePath") is not { } path)
        {
            return null;
        }

        var looksLikeEdit = r.Prop("oldString") is not null ||
                            r.Prop("edits") is not null ||
                            r.Prop("structuredPatch") is { ValueKind: JsonValueKind.Array };

        var kind = r.Str("type") switch
        {
            "create" => FileChangeKind.Create,
            "update" => FileChangeKind.Update,
            "delete" => FileChangeKind.Delete,
            _ when looksLikeEdit => FileChangeKind.Update,
            _ => FileChangeKind.Unknown,
        };

        return new FileChange
        {
            Kind = kind,
            FilePath = path,
            NewContent = r.Str("content"),
            OriginalContent = r.Str("originalFile") ?? r.Str("originalFileContents"),
            UserModified = r.Bool("userModified"),
            Patch = ParsePatch(r),
        };
    }

    /// <summary>
    /// <c>structuredPatch</c>: [{oldStart, oldLines, newStart, newLines, lines: ["-a", "+b", " c"]}].
    /// Null when absent or empty - a create has "[]", which says nothing a diff of the
    /// content would not.
    /// </summary>
    private static IReadOnlyList<FilePatchHunk>? ParsePatch(JsonElement result)
    {
        var hunks = new List<FilePatchHunk>();

        foreach (var hunk in result.Items("structuredPatch"))
        {
            var lines = hunk.StrArray("lines");
            if (lines.Count == 0)
            {
                continue;
            }

            hunks.Add(new FilePatchHunk
            {
                OldStart = hunk.Int("oldStart") ?? 1,
                NewStart = hunk.Int("newStart") ?? 1,
                Lines = lines,
            });
        }

        return hunks.Count > 0 ? hunks : null;
    }

    private static IReadOnlyList<ResultImage>? ImagesOf(JsonElement? content)
    {
        if (content is not { ValueKind: JsonValueKind.Array } blocks)
        {
            return null;
        }

        var images = new List<ResultImage>();
        foreach (var b in blocks.EnumerateArray())
        {
            if (b.Str("type") == "image" && b.Prop("source") is { } src && src.Str("data") is { Length: > 0 } data)
            {
                images.Add(new ResultImage(src.Str("media_type") ?? "image/png", data));
            }
        }

        return images.Count > 0 ? images : null;
    }

    /// <summary>tool_result content is either a bare string or an array of content blocks.</summary>
    private static string? ContentAsText(JsonElement? content) => content switch
    {
        { ValueKind: JsonValueKind.String } s => s.GetString(),
        { ValueKind: JsonValueKind.Array } a => string.Concat(
            a.EnumerateArray()
             .Where(b => b.Str("type") == "text")
             .Select(b => b.Str("text"))),
        _ => null,
    };

    private static JsonElement CloneInput(JsonElement? input) => input is { } element ? element.Clone() : default;

    private static string Truncate(string s, int max = 2000) => TextClip.Truncate(s, max);

    /// <summary>
    /// What went wrong before an API retry, in words. The CLI's <c>error</c> is a category
    /// ("unknown", "rate_limit", ...), not a message, so it is never shown raw.
    /// </summary>
    public static string RetryCause(int? status, string? category)
    {
        var known = (category ?? "").Trim().ToLowerInvariant() switch
        {
            "rate_limit" or "rate_limit_error" => "Rate limited",
            "overloaded" or "overloaded_error" => "The API is overloaded",
            "server_error" or "api_error" => "The API had a server error",
            "authentication_failed" or "authentication_error" => "Sign-in failed",
            "billing_error" => "Billing problem",
            "invalid_request" or "invalid_request_error" => "The API rejected the request",
            "timeout" or "request_timeout" => "The request timed out",
            "connection_error" or "network_error" => "Connection problem",
            _ => null,
        };

        return (known, status) switch
        {
            ({ } words, { } code) => $"{words} ({code})",
            ({ } words, null) => words,
            (null, 429) => "Rate limited (429)",
            (null, 529) => "The API is overloaded (529)",
            (null, { } code) when code >= 500 => $"The API had a server error ({code})",
            (null, { } code) => $"API error {code}",
            // "unknown" or missing: the request failed without an HTTP answer, usually the network.
            _ => "The API request failed",
        };
    }
}
