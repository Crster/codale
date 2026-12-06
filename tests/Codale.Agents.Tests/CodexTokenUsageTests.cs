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
