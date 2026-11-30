using Codale.Agents.Claude;
using Codale.Core.Agents;

namespace Codale.Agents.Tests;

/// <summary>
/// Replays transcripts captured from a real <c>claude --output-format stream-json</c>
/// run. These are byte-for-byte recordings, so they pin the actual protocol rather
/// than our assumptions about it — and they run with no CLI, no network and no tokens.
/// </summary>
public sealed class ClaudeStreamParserTests
{
    [Theory]
    [InlineData("authentication_failed", "Please sign in again.")]
    [InlineData("rate_limit", "Usage limit reached. Try again later.")]
    [InlineData("billing_error", "Your credit balance is too low.")]
    public void Assistant_api_errors_become_cli_errors_instead_of_chat_replies(string category, string text)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            type = "assistant",
            error = category,
            message = new { id = "error-1", model = "claude", content = new[] { new { type = "text", text } } }
        });

        var e = Assert.Single(new ClaudeStreamParser().Parse(json));
        Assert.Equal(text, Assert.IsType<AgentError>(e).Message);
    }

    [Fact]
    public void Assistant_api_error_without_text_has_a_readable_cause()
    {
        var e = Assert.Single(new ClaudeStreamParser().Parse("""
            {"type":"assistant","error":"authentication_failed","message":{"content":[]}}
            """));
        Assert.Equal("Sign-in failed.", Assert.IsType<AgentError>(e).Message);
    }

    [Fact]
    public void Ordinary_assistant_text_mentioning_an_error_stays_a_reply()
    {
        var e = Assert.Single(new ClaudeStreamParser().Parse("""
            {"type":"assistant","message":{"id":"m1","model":"claude",
              "content":[{"type":"text","text":"I fixed the authentication error."}]}}
            """));
        Assert.Equal("I fixed the authentication error.", Assert.IsType<AssistantMessageCompleted>(e).Text);
    }

    [Theory]
    [InlineData("", false, 0)]
    [InlineData(",\"cache_read_input_tokens\":0", true, 0)]
    [InlineData(",\"cache_read_input_tokens\":800", true, 800)]
    public void Cache_telemetry_distinguishes_missing_zero_and_hits(string cache, bool reported, int read)
    {
        var events = new ClaudeStreamParser().Parse(
            "{\"type\":\"assistant\",\"message\":{\"id\":\"m\",\"model\":\"test\",\"content\":[],\"usage\":{\"input_tokens\":100" + cache + "}}}");
        var usage = Assert.Single(events.OfType<AssistantMessageCompleted>()).Usage!.Value;
        Assert.Equal(reported, usage.CacheUsageReported);
        Assert.Equal(read, usage.CacheReadInputTokens);
    }

    private static IReadOnlyList<AgentEvent> Replay(string fixtureName)
    {
        var parser = new ClaudeStreamParser();
        return [.. File.ReadLines(Fixtures.Path(fixtureName)).SelectMany(parser.Parse)];
    }

    [Fact]
    public void Approval_request_is_surfaced_with_its_tool_input_and_suggestions()
    {
        var approval = Replay("approval-allow.jsonl").OfType<ApprovalRequested>().Single();

        Assert.Equal("Write", approval.ToolName);
        Assert.Equal("Write", approval.DisplayName);
        Assert.False(string.IsNullOrEmpty(approval.RequestId));
        Assert.Equal("toolu_01TRpX19GY2tSrsqEeZafx3L", approval.ToolUseId);

        // The dialog needs the actual arguments to show what is about to happen.
        Assert.EndsWith("hello.txt", approval.Input.GetProperty("file_path").GetString());
        Assert.Equal("hi", approval.Input.GetProperty("content").GetString());

        var suggestion = Assert.Single(approval.Suggestions);
        Assert.Equal("setMode", suggestion.Type);
        Assert.Equal("acceptEdits", suggestion.Mode);
        Assert.Equal("Allow all edits this session", suggestion.ToDisplayLabel());
    }

    [Fact]
    public void Allowed_tool_call_produces_a_start_and_a_file_change()
    {
        var events = Replay("approval-allow.jsonl");

        var started = events.OfType<ToolCallStarted>().Single();
        Assert.Equal("Write", started.ToolName);

        var completed = events.OfType<ToolCallCompleted>().Single();
        Assert.Equal(started.ToolUseId, completed.ToolUseId);
        Assert.False(completed.IsError);

        var change = Assert.IsType<FileChange>(completed.FileChange);
        Assert.Equal(FileChangeKind.Create, change.Kind);
        Assert.EndsWith("hello.txt", change.FilePath);
        Assert.Equal("hi", change.NewContent);
    }

    [Fact]
    public void Turn_result_carries_cost_and_the_authoritative_context_window()
    {
        var turn = Replay("approval-allow.jsonl").OfType<TurnCompleted>().Last();

        Assert.False(turn.IsError);
        Assert.Equal("success", turn.Subtype);
        Assert.NotNull(turn.TotalCostUsd);
        Assert.True(turn.TotalCostUsd > 0);

        // Read from the CLI rather than a hardcoded per-model table.
        Assert.Equal(200_000, turn.ContextWindow);

        var usage = Assert.IsType<UsageSnapshot>(turn.Usage);
        Assert.True(usage.ContextTokens > 0);
        Assert.True(usage.OutputTokens > 0);
    }

    [Fact]
    public void Turn_context_window_follows_the_main_model_after_a_switch()
    {
        var parser = new ClaudeStreamParser();
        parser.Parse("""{"type":"system","subtype":"init","model":"claude-haiku-4-5"}""");
        parser.Parse("""
            {"type":"assistant","message":{"model":"claude-sonnet-5-5","usage":{"input_tokens":12000}}}
            """);
        parser.Parse("""
            {"type":"assistant","parent_tool_use_id":"subagent","message":{"model":"claude-haiku-4-5","usage":{"input_tokens":3000}}}
            """);

        var result = Assert.IsType<TurnCompleted>(Assert.Single(parser.Parse("""
            {"type":"result","subtype":"success","modelUsage":{
                "claude-sonnet-5-5-snapshot":{"canonicalModel":"claude-sonnet-5-5","contextWindow":1000000},
                "claude-haiku-4-5":{"contextWindow":200000}
            }}
            """)));

        Assert.Equal(1_000_000, result.ContextWindow);
    }

    [Fact]
    public void Rate_limit_event_drives_the_status_bar_remaining_indicator()
    {
        var limits = Replay("approval-denied.jsonl").OfType<RateLimitUpdated>().First().Limits;

        Assert.Equal("allowed", limits.Status);
        Assert.Equal("five_hour", limits.LimitType);
        Assert.False(limits.IsUsingOverage);
        Assert.Equal(0.69, limits.FiveHourUtilization!.Value, 3);
        Assert.Equal(0.10, limits.SevenDayUtilization!.Value, 3);
        Assert.Equal(0.69, limits.WorstUtilization!.Value, 3);
        Assert.NotNull(limits.FiveHourResetsAt);
    }

    [Fact]
    public void Without_a_host_approval_route_the_cli_denies_and_says_so()
    {
        var events = Replay("approval-denied.jsonl");

        // This fixture was captured without --permission-prompt-tool stdio.
        Assert.Empty(events.OfType<ApprovalRequested>());

        var denied = events.OfType<PermissionDenied>().Single();
        Assert.Equal("Write", denied.ToolName);
        Assert.Contains("haven't granted it yet", denied.Message);
    }

    [Fact]
    public void Session_init_describes_the_environment_the_ui_has_to_render()
    {
        var init = Replay("approval-denied.jsonl").OfType<SessionInitialized>().First();

        Assert.StartsWith("claude-haiku", init.Model);
        Assert.False(string.IsNullOrEmpty(init.WorkingDirectory));
        Assert.Contains("Write", init.Tools);
        Assert.Contains("Bash", init.Tools);
        Assert.NotEmpty(init.SlashCommands);
        Assert.NotEmpty(init.Agents);
        Assert.Equal("2.1.274", init.Version);
    }

    [Fact]
    public void Streaming_deltas_reconstruct_the_text_of_the_completed_message()
    {
        var events = Replay("approval-denied.jsonl");

        var streamed = string.Concat(events.OfType<AssistantTextDelta>().Select(d => d.Text));
        var completed = string.Concat(
            events.OfType<AssistantMessageCompleted>().Select(m => m.Text));

        Assert.False(string.IsNullOrWhiteSpace(streamed));

        // Deltas are a live preview of exactly what the completed messages contain.
        Assert.Equal(completed, streamed);
    }

    /// <summary>
    /// Thinking arrives as its own content block, but the recorded stream shows the
    /// text redacted: every thinking_delta carries "thinking":"" and only the
    /// accompanying signature_delta has a payload. So the UI can show *that* the model
    /// thought (and for how long) but must not promise to show what it thought.
    /// Empty deltas are dropped rather than emitted as blank bubbles.
    /// </summary>
    [Fact]
    public void Thinking_blocks_are_reported_but_their_text_is_redacted()
    {
        var events = Replay("approval-denied.jsonl");

        Assert.Contains(events.OfType<AssistantMessageCompleted>(), m => m.HasThinking);
        Assert.Empty(events.OfType<AssistantThinkingDelta>());
    }

    /// <summary>
    /// Canary for protocol drift: if a CLI update introduces a message we do not
    /// understand, this fails and names it instead of the UI silently dropping it.
    /// </summary>
    [Theory]
    [InlineData("approval-allow.jsonl")]
    [InlineData("approval-denied.jsonl")]
    public void Every_line_in_the_recorded_protocol_is_understood(string fixture)
    {
        var unknown = Replay(fixture).OfType<UnknownEvent>().Select(u => u.RawType).Distinct();
        Assert.Empty(unknown);
    }

    [Fact]
    public void A_prompt_suggestion_becomes_an_event()
    {
        var parser = new ClaudeStreamParser();

        var suggested = Assert.IsType<PromptSuggested>(Assert.Single(parser.Parse(
            "{\"type\":\"prompt_suggestion\",\"suggestion\":\" commit all of this \",\"uuid\":\"u\",\"session_id\":\"s\"}")));

        Assert.Equal("commit all of this", suggested.Text);
        Assert.Empty(parser.Parse("{\"type\":\"prompt_suggestion\",\"suggestion\":\"\"}"));
    }

    [Fact]
    public void A_withdrawn_permission_prompt_cancels_the_approval_instead_of_warning()
    {
        var parser = new ClaudeStreamParser();

        var cancelled = Assert.IsType<ApprovalCancelled>(Assert.Single(parser.Parse(
            "{\"type\":\"control_cancel_request\",\"request_id\":\"req-7\"}")));

        Assert.Equal("req-7", cancelled.RequestId);
        Assert.Empty(parser.Parse("{\"type\":\"control_cancel_request\"}"));
    }

    [Theory]
    [InlineData("Classifier unavailable", true, false)]
    [InlineData("Auto mode unavailable — stopped after repeated responses with no safety verdict", true, true)]
    [InlineData("The server-side auto mode classifier judged this action dangerous (it gave no explanation)", false, false)]
    public void A_classifier_outage_is_told_apart_from_a_refusal(string reason, bool outage, bool endsTurn)
    {
        var parser = new ClaudeStreamParser();

        var denied = Assert.IsType<PermissionDenied>(Assert.Single(parser.Parse(
            "{\"type\":\"system\",\"subtype\":\"permission_denied\",\"tool_name\":\"mcp__codale-tasks__read_task\",\"tool_use_id\":\"t\"," +
            $"\"decision_reason_type\":\"classifier\",\"decision_reason\":\"{reason}\",\"message\":\"m\"}}")));

        Assert.Equal(outage, denied.IsClassifierOutage);
        Assert.Equal(endsTurn, denied.EndsTurn);
    }

    [Fact]
    public void Result_errors_drop_diagnostics_and_repair_mojibake()
    {
        var parser = new ClaudeStreamParser();

        // Recorded: the CLI writes "—" in result errors as UTF-8 read back as Windows-1252.
        var turn = Assert.IsType<TurnCompleted>(Assert.Single(parser.Parse(
            "{\"type\":\"result\",\"subtype\":\"error_during_execution\",\"is_error\":true,\"errors\":[" +
            "\"[ede_diagnostic] result_type=user last_content_type=n/a stop_reason=tool_use\"," +
            "\"Auto mode is unavailable \\u00e2\\u20ac\\u201d the server returned no safety verdict\"]}")));

        Assert.Equal("Auto mode is unavailable — the server returned no safety verdict", Assert.Single(turn.Errors));
    }

    [Fact]
    public void Vcs_state_change_maps_to_its_own_event()
    {
        var parser = new ClaudeStreamParser();

        Assert.IsType<VcsStateChanged>(Assert.Single(parser.Parse("{\"type\":\"system\",\"subtype\":\"vcs_state_changed\"}")));
    }

    [Fact]
    public void Garbage_on_stdout_never_throws()
    {
        var parser = new ClaudeStreamParser();

        Assert.Empty(parser.Parse(""));
        Assert.Empty(parser.Parse("   "));
        Assert.IsType<UnknownEvent>(Assert.Single(parser.Parse("not json at all")));
        Assert.IsType<UnknownEvent>(Assert.Single(parser.Parse("{\"type\":\"brand_new_thing\"}")));
    }

    [Theory]
    [InlineData("background_tasks_changed")]
    [InlineData("task_started")]
    [InlineData("task_updated")]
    [InlineData("task_progress")]
    [InlineData("task_notification")]
    public void Background_task_lifecycle_chatter_is_recognised_but_not_shown(string subtype)
    {
        var parser = new ClaudeStreamParser();

        Assert.All(parser.Parse($"{{\"type\":\"system\",\"subtype\":\"{subtype}\"}}"), e => Assert.IsType<CliMessageIgnored>(e));
    }

    [Fact]
    public void Command_lifecycle_is_recognised_without_an_unknown_warning()
    {
        var parser = new ClaudeStreamParser();

        var ignored = Assert.IsType<CliMessageIgnored>(Assert.Single(parser.Parse(
            """{"type":"command_lifecycle","status":"started"}""")));
        Assert.Equal("command_lifecycle", ignored.Kind);
    }

    [Fact]
    public void Permission_check_status_ping_is_recognised_but_not_shown()
    {
        var parser = new ClaudeStreamParser();

        Assert.IsType<CliMessageIgnored>(Assert.Single(parser.Parse("""{"type":"system","subtype":"permission_check_status"}""")));
    }

    [Fact]
    public void Slash_command_discovery_ping_is_recognised_but_not_shown()
    {
        // commands_changed fires when the CLI's slash-command scan settles, usually
        // right after spawn - it carried nothing and used to surface as an
        // "Unrecognised message" warning at the top of every session.
        var parser = new ClaudeStreamParser();

        Assert.IsType<CliMessageIgnored>(Assert.Single(parser.Parse("""{"type":"system","subtype":"commands_changed"}""")));
    }

    [Fact]
    public void Commands_changed_with_a_list_replaces_the_slash_commands()
    {
        var parser = new ClaudeStreamParser();

        var changed = Assert.IsType<CommandsChanged>(Assert.Single(parser.Parse(
            """{"type":"system","subtype":"commands_changed","commands":[{"name":"review"},"init"]}""")));

        Assert.Equal(["review", "init"], changed.Commands);
    }

    [Fact]
    public void A_failing_hook_is_reported_and_a_passing_one_is_not()
    {
        var parser = new ClaudeStreamParser();

        var failed = Assert.IsType<HookFailed>(Assert.Single(parser.Parse(
            """{"type":"system","subtype":"hook_response","hook_name":"PreToolUse:Bash","hook_event":"PreToolUse","exit_code":2,"outcome":"error","stderr":"blocked"}""")));
        Assert.Equal("blocked", failed.Detail);
        Assert.Equal(2, failed.ExitCode);

        Assert.IsType<CliMessageIgnored>(Assert.Single(parser.Parse(
            """{"type":"system","subtype":"hook_response","hook_name":"SessionStart:startup","exit_code":0,"outcome":"success"}""")));
    }

    [Fact]
    public void Published_code_change_is_an_informational_notice()
    {
        var parser = new ClaudeStreamParser();
        var notice = Assert.IsType<CliInformation>(Assert.Single(parser.Parse(
            """{"type":"system","subtype":"code_change_published","provider":"github","url":"https://github.com/Hike-Footwear/atlas/pull/2","repo":"Hike-Footwear/atlas","identifier":"2","session_id":"session-1","uuid":"event-1"}""")));

        Assert.Equal("Code change published: https://github.com/Hike-Footwear/atlas/pull/2", notice.Text);
        Assert.False(notice.IsWarning);
        Assert.Equal("session-1", notice.SessionId);
        Assert.Equal("event-1", notice.Uuid);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"url\":null}")]
    [InlineData("{\"url\":\"   \"}")]
    public void Published_code_change_without_a_url_is_recognised(string fields)
    {
        var parser = new ClaudeStreamParser();
        var json = "{\"type\":\"system\",\"subtype\":\"code_change_published\",\"details\":" + fields + "}";
        using var document = System.Text.Json.JsonDocument.Parse(fields);
        if (document.RootElement.TryGetProperty("url", out var url))
            json = "{\"type\":\"system\",\"subtype\":\"code_change_published\",\"url\":" + url.GetRawText() + "}";

        var ignored = Assert.IsType<CliMessageIgnored>(Assert.Single(parser.Parse(json)));
        Assert.Equal("system/code_change_published", ignored.Kind);
    }

    [Fact]
    public void Status_and_informational_messages_map_to_events()
    {
        var parser = new ClaudeStreamParser();

        Assert.Equal("requesting", Assert.IsType<CliStatusChanged>(Assert.Single(parser.Parse(
            """{"type":"system","subtype":"status","status":"requesting"}"""))).Status);
        Assert.Equal("hello", Assert.IsType<CliInformation>(Assert.Single(parser.Parse(
            """{"type":"system","subtype":"informational","message":"hello"}"""))).Text);
    }

    [Fact]
    public void Api_retry_becomes_a_warning_notice()
    {
        var parser = new ClaudeStreamParser();

        var info = Assert.IsType<CliInformation>(Assert.Single(parser.Parse(
            """{"type":"system","subtype":"api_retry","attempt":2,"max_retries":10,"retry_delay_ms":4000,"error_status":529}""")));

        Assert.Equal("The API is overloaded (529): retry 2 of 10 in 4s.", info.Text);
        Assert.True(info.IsWarning);
        Assert.True(info.IsRetry);

        var bare = Assert.IsType<CliInformation>(Assert.Single(parser.Parse(
            """{"type":"system","subtype":"api_retry"}""")));
        Assert.Equal("The API request failed: retrying.", bare.Text);

        // The CLI's error category is never shown raw: "unknown" was printed as "unknown: retry 1 of 10".
        var unknown = Assert.IsType<CliInformation>(Assert.Single(parser.Parse(
            """{"type":"system","subtype":"api_retry","attempt":1,"max_retries":10,"retry_delay_ms":1000,"error":"unknown"}""")));
        Assert.Equal("The API request failed: retry 1 of 10 in 1s.", unknown.Text);
    }

    [Theory]
    [InlineData(null, "rate_limit", "Rate limited")]
    [InlineData(429, "rate_limit", "Rate limited (429)")]
    [InlineData(500, null, "The API had a server error (500)")]
    [InlineData(400, null, "API error 400")]
    [InlineData(null, "something_new", "The API request failed")]
    public void Retry_cause_is_put_in_words(int? status, string? category, string expected) =>
        Assert.Equal(expected, ClaudeStreamParser.RetryCause(status, category));

    [Theory]
    [InlineData("tool_progress")]
    public void Streaming_progress_messages_are_recognised_but_not_shown(string type)
    {
        var parser = new ClaudeStreamParser();

        Assert.IsType<CliMessageIgnored>(Assert.Single(parser.Parse($"{{\"type\":\"{type}\",\"tool_use_id\":\"t1\"}}")));
    }

    [Theory]
    [InlineData("\"type\":\"system\",\"subtype\":\"conversation_reset\"")]
    [InlineData("\"type\":\"conversation_reset\"")]
    public void Slash_clear_maps_to_a_conversation_reset(string body)
    {
        var parser = new ClaudeStreamParser();

        Assert.IsType<ConversationReset>(parser.Parse("{" + body + "}").Single());
    }

    [Fact]
    public void Zai_usage_is_read_from_message_delta_and_zero_placeholders_are_dropped()
    {
        // Recorded from a Claude CLI session on Z.ai: the assistant message and message_start
        // carry zeros; only message_delta has the request's real usage.
        var parser = new ClaudeStreamParser();

        var start = parser.Parse("""{"type":"stream_event","event":{"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"glm-5.3-flash","content":[],"usage":{"input_tokens":0,"output_tokens":0}}},"session_id":"s","parent_tool_use_id":null}""");
        Assert.Empty(start);

        var assistant = parser.Parse("""{"type":"assistant","message":{"id":"msg_1","type":"message","role":"assistant","model":"glm-5.3-flash","content":[{"type":"text","text":"hi"}],"usage":{"input_tokens":0,"output_tokens":0}},"session_id":"s","parent_tool_use_id":null}""");
        Assert.Null(assistant.OfType<AssistantMessageCompleted>().Single().Usage);

        var delta = parser.Parse("""{"type":"stream_event","event":{"type":"message_delta","delta":{"stop_reason":"tool_use","stop_sequence":null},"usage":{"input_tokens":11271,"output_tokens":332,"cache_read_input_tokens":35072,"server_tool_use":{"web_search_requests":0},"service_tier":"standard"}},"session_id":"s","parent_tool_use_id":null,"api_message_id":"msg_1"}""");
        var usage = Assert.IsType<UsageUpdated>(delta.Single());

        Assert.Equal("msg_1", usage.MessageId);
        Assert.Null(usage.ParentToolUseId);
        Assert.Equal(11271 + 35072, usage.Usage.ContextTokens);
        Assert.Equal(11271 + 35072 + 332, usage.Usage.TotalTokens);
    }
}
