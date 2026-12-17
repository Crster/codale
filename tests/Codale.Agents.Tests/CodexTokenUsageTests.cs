using System.Text.Json;

using Codale.Agents.Codex;
using Codale.Core.Agents;

namespace Codale.Agents.Tests;

/// <summary>thread/tokenUsage/updated feeds the context meter - the only source a BYOK endpoint has.</summary>
public sealed class CodexTokenUsageTests
{
    [Theory]
    [InlineData("", false, 0)]
    [InlineData(",\"cachedInputTokens\":0", true, 0)]
    [InlineData(",\"cachedInputTokens\":100", true, 100)]
    public async Task Cache_telemetry_handles_missing_miss_and_cached_only_input(string cache, bool reported, int cached)
    {
        var session = new CodexAgentSession(new CodexSessionOptions { WorkingDirectory = "." });
        session.AdoptThread("main");
        await session.HandleNotificationAsync("thread/tokenUsage/updated", Json(
            "{\"threadId\":\"main\",\"tokenUsage\":{\"last\":{\"inputTokens\":100" + cache + "}}}"));
        var usage = Assert.Single(Drain(session).OfType<UsageUpdated>()).Usage;
        Assert.Equal(reported, usage.CacheUsageReported);
        Assert.Equal(cached, usage.CacheReadInputTokens);
        Assert.Equal(100, usage.ContextTokens);
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static List<AgentEvent> Drain(CodexAgentSession session)
    {
        var events = new List<AgentEvent>();
        while (session.Events.TryRead(out var e))
        {
            events.Add(e);
        }

        return events;
    }

    [Fact]
    public async Task Token_usage_reports_the_last_calls_context_and_the_clis_window()
    {
        var session = new CodexAgentSession(new CodexSessionOptions { WorkingDirectory = "." });
        session.AdoptThread("main");

        // As codex 0.162 sends it for a custom (Z.ai) provider.
        await session.HandleNotificationAsync("thread/tokenUsage/updated", Json("""
            {"threadId":"main","turnId":"t1","tokenUsage":{
              "total":{"totalTokens":40000,"inputTokens":39000,"cachedInputTokens":20000,"outputTokens":1000,"reasoningOutputTokens":26},
              "last":{"totalTokens":27649,"inputTokens":27549,"cachedInputTokens":7000,"outputTokens":100,"reasoningOutputTokens":26},
              "modelContextWindow":258400}}
            """));

        var events = Drain(session);
        var usage = Assert.Single(events.OfType<UsageUpdated>());
        Assert.Equal(27549, usage.Usage.ContextTokens); // cached is part of the input, not added on top
        Assert.Equal(7000, usage.Usage.CacheReadInputTokens);
        Assert.True(usage.Usage.CacheUsageReported);
        Assert.Equal(258400, usage.ContextWindow);

        var running = Assert.Single(events.OfType<SessionTokensUpdated>());
        Assert.Equal(40000, running.Total);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Workforce_and_BYOK_use_deduplicated_cumulative_snapshots(bool byok)
    {
        var session = byok ? new CodexAgentSession(new CodexSessionOptions
        {
            WorkingDirectory = ".",
            CustomProvider = new("example", "https://example.test/v1"),
        }) : WorkforceSession();
        session.AdoptThread("main");

        await session.HandleNotificationAsync("turn/started", Json("""{"turnId":"t1"}"""));
        await Snapshot(session, "t1", 100, 20, 0);
        await Snapshot(session, "t1", 100, 20, 0); // repeated cumulative sample
        await Snapshot(session, "t1", 160, 35, 4);
        await session.HandleNotificationAsync("turn/completed", Json("""{"turnId":"t1","status":"completed"}"""));

        var completed = Assert.Single(Drain(session).OfType<TurnCompleted>());
        Assert.Equal(156, completed.Usage!.Value.InputTokens); // 160 total input includes 4 cached
        Assert.Equal(160, completed.Usage.Value.ContextTokens);
        Assert.Equal(35, completed.Usage.Value.OutputTokens);
        Assert.Equal(4, completed.Usage.Value.CacheReadInputTokens);
    }

    [Fact]
    public async Task A_resumed_BYOK_session_prices_new_usage_without_the_old_thread_total()
    {
        var session = new CodexAgentSession(new CodexSessionOptions
        {
            WorkingDirectory = ".",
            CustomProvider = new("example", "https://example.test/v1"),
            ResumeSessionId = "main",
        });
        session.AdoptThread("main");
        await session.HandleNotificationAsync("turn/started", Json("""{"turnId":"t1"}"""));
        await session.HandleNotificationAsync("thread/tokenUsage/updated", Json("""
            {"turnId":"t1","tokenUsage":{
              "total":{"inputTokens":100000,"outputTokens":500},
              "last":{"inputTokens":100,"outputTokens":20}}}
            """));
        await Snapshot(session, "t1", 100060, 515, 4);
        await session.HandleNotificationAsync("turn/completed", Json("""{"turnId":"t1","status":"completed"}"""));

        var usage = Assert.Single(Drain(session).OfType<TurnCompleted>()).Usage!.Value;
        Assert.Equal(160, usage.ContextTokens);
        Assert.Equal(35, usage.OutputTokens);
        Assert.Equal(4, usage.CacheReadInputTokens);
    }

    [Fact]
    public async Task Explicit_turn_usage_takes_precedence_over_snapshots()
    {
        var session = WorkforceSession();
        session.AdoptThread("main");
        await session.HandleNotificationAsync("turn/started", Json("""{"turnId":"t1"}"""));
        await Snapshot(session, "t1", 100, 20, 0);

        await session.HandleNotificationAsync("turn/completed", Json("""
            {"turnId":"t1","status":"completed","usage":{"inputTokens":7,"outputTokens":2}}
            """));

        var usage = Assert.Single(Drain(session).OfType<TurnCompleted>()).Usage!.Value;
        Assert.Equal(7, usage.InputTokens);
        Assert.Equal(2, usage.OutputTokens);
    }

    [Fact]
    public async Task Workforce_usage_is_reset_between_turns_and_missing_usage_is_zero()
    {
        var session = WorkforceSession();
        session.AdoptThread("main");
        await session.HandleNotificationAsync("turn/started", Json("""{"turnId":"t1"}"""));
        await Snapshot(session, "t1", 100, 20, 0);
        await session.HandleNotificationAsync("turn/completed", Json("""{"turnId":"t1","status":"completed"}"""));
        await session.HandleNotificationAsync("turn/started", Json("""{"turnId":"t2"}"""));
        await session.HandleNotificationAsync("turn/completed", Json("""{"turnId":"t2","status":"completed"}"""));

        var turns = Drain(session).OfType<TurnCompleted>().ToArray();
        Assert.Equal(100, turns[0].Usage!.Value.InputTokens);
        var secondUsage = Assert.IsType<UsageSnapshot>(turns[1].Usage);
        Assert.Equal(0, secondUsage.InputTokens);
        Assert.Equal(0, secondUsage.OutputTokens);
    }

    private static CodexAgentSession WorkforceSession() => new(new CodexSessionOptions
    {
        WorkingDirectory = ".",
        WorkforceAccess = WorkforceSessionAccess.Specialist,
    });

    private static Task Snapshot(CodexAgentSession session, string turnId, int input, int output, int cached) =>
        session.HandleNotificationAsync("thread/tokenUsage/updated", Json(JsonSerializer.Serialize(new
        {
            threadId = "main",
            turnId,
            tokenUsage = new
            {
                total = new { totalTokens = input + output, inputTokens = input, cachedInputTokens = cached, outputTokens = output },
                last = new { totalTokens = input + output, inputTokens = input, cachedInputTokens = cached, outputTokens = output },
            },
        })));

    [Fact]
    public async Task Context_compaction_item_reports_compacting_then_the_boundary()
    {
        var session = new CodexAgentSession(new CodexSessionOptions { WorkingDirectory = "." });
        session.AdoptThread("main");

        await session.HandleNotificationAsync("item/started", Json("""
            {"threadId":"main","turnId":"t2","item":{"type":"contextCompaction","id":"c1"}}
            """));
        await session.HandleNotificationAsync("item/completed", Json("""
            {"threadId":"main","turnId":"t2","item":{"type":"contextCompaction","id":"c1"}}
            """));

        var events = Drain(session);
        Assert.Equal("compacting", Assert.Single(events.OfType<CliStatusChanged>()).Status);
        Assert.Single(events.OfType<ConversationCompacted>());
    }

    [Fact]
    public async Task Reasoning_item_reports_thinking_and_then_completion()
    {
        var session = new CodexAgentSession(new CodexSessionOptions { WorkingDirectory = "." });
        session.AdoptThread("main");
        var item = Json("""
            {"threadId":"main","turnId":"t1","item":{"type":"reasoning","id":"r1"}}
            """);

        await session.HandleNotificationAsync("item/started", item);
        await session.HandleNotificationAsync("item/completed", item);

        Assert.Collection(Drain(session),
            e => Assert.Equal("thinking", Assert.IsType<CliStatusChanged>(e).Status),
            e => Assert.IsType<AssistantThinkingCompleted>(e));
    }
}
