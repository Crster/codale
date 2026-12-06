using System.Text.Json;

using Codale.Agents.History;
using Codale.Core.Agents;
using Codale.Core.Helper;

namespace Codale.Agents.Tests;

public sealed class FeatureLogTests : IDisposable
{
    [Fact]
    public void LogsUseTheComposedWorkspaceHistoryLifetime()
    {
        using var data = new Codale.Workspace.WorkspaceDataFactory(_ => _directory);
        var workspace = data.Open("project");
        var log = new FeatureLog(workspace.History, "feature", "chat");
        log.AppendUser("saved request");
        Assert.NotEmpty(log.ReadAllSnapshot().Entries);
        data.Dispose();
        Assert.Throws<ObjectDisposedException>(() => log.ReadAllSnapshot());
    }

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "codale-featurelog-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        // The workspace database lets go a moment after its last use.
        for (var attempt = 0; attempt < 30 && Directory.Exists(_directory); attempt++)
        {
            try
            {
                Directory.Delete(_directory, recursive: true);
            }
            catch (IOException)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Deleting_history_prevents_open_and_late_writers_from_recreating_its_log()
    {
        var first = new FeatureLog(_directory, "f", "first");
        var second = new FeatureLog(_directory, "f", "second");
        first.AppendUser("saved request");

        first.Delete();
        second.AppendUser("in-flight request");
        first.EndTurn("success");
        new FeatureLog(_directory, "f", "late").Attach("codex");

        Assert.Empty(first.ReadTail(10, out _));
        Assert.Empty(second.ReadAllSnapshot().Entries);
    }

    [Fact]
    public void Rebuild_snapshot_includes_archives_and_preserves_new_progress_when_compacted()
    {
        var log = new FeatureLog(_directory, "f", "chat");
        log.AppendUser("archived request");
        log.EndTurn("success");
        log.Archive();
        log.AppendUser("current request");
        var (entries, length) = log.ReadAllSnapshot();

        Assert.Equal(["archived request", "success", "current request"], entries.Select(e => e.Text));
        log.AppendUser("arrived during rebuild");
        log.ArchiveUpTo(length);

        Assert.Equal("arrived during rebuild", Assert.Single(log.ReadSince(0).Entries).Text);
        Assert.Equal(4, log.ReadAllSnapshot().Entries.Count);
    }

    [Fact]
    public void Legacy_history_ignores_context_and_reads_replies_without_effort()
    {
        var store = new Codale.Workspace.HistoryStore(_directory);
        store.Append("legacy", "{\"type\":\"user\",\"text\":\"saved request\"}");
        store.Append("legacy", "{\"type\":\"context\",\"summary\":\"Context gathered\",\"details\":\"old hint\"}");
        store.Append("legacy", """{"type":"assistant","id":"old","model":"old-model","text":"old reply"}""");

        var events = new FeatureLog(store, "legacy").ReadTail(10, out var hasMore);

        Assert.False(hasMore);
        Assert.Collection(events,
            item => Assert.Equal("saved request", Assert.IsType<UserMessageRecorded>(item).Text),
            item => Assert.Null(Assert.IsType<AssistantMessageCompleted>(item).Effort));
    }

    private FeatureLog Recorded()
    {
        var log = new FeatureLog(_directory, "f");
        log.Attach("claude");
        log.AppendUser("fix the build");
        log.Append(new ToolCallStarted { ToolUseId = "t1", ToolName = "Edit", Input = Json("{\"file_path\":\"a.cs\"}") });
        log.Append(new ToolCallCompleted { ToolUseId = "t1" });
        log.Append(new AssistantMessageCompleted { MessageId = "m1", Model = "m", Effort = "high", Text = "done" });
        return log;
    }

    [Fact]
    public void A_recorded_feature_reads_back_in_order()
    {
        var events = Recorded().ReadTail(100, out var hasMore);

        Assert.False(hasMore);
        Assert.Equal(
            [typeof(UserMessageRecorded), typeof(ToolCallStarted), typeof(ToolCallCompleted), typeof(AssistantMessageCompleted)],
            events.Select(e => e.GetType()).ToArray());
        Assert.Equal("a.cs", ((ToolCallStarted)events[1]).Input.GetProperty("file_path").GetString());
        Assert.Equal("high", Assert.IsType<AssistantMessageCompleted>(events[3]).Effort);
    }

    [Fact]
    public void Compaction_boundaries_are_replayed_and_thinking_only_events_are_omitted()
    {
        var log = new FeatureLog(_directory, "f");
        log.Append(new ToolCallStarted { ToolUseId = "t1", ToolName = "Read" });
        log.Append(new AssistantThinkingCompleted());
        log.Append(new AssistantMessageCompleted { MessageId = "m1", Model = "model", HasThinking = true });
        log.Append(new ConversationCompacted("auto", 367543, 20636));
        log.Append(new ToolCallCompleted { ToolUseId = "t1" });

        Assert.Collection(log.ReadTail(10, out _),
            e => Assert.IsType<ToolCallStarted>(e),
            e => Assert.Equal(20636L, Assert.IsType<ConversationCompacted>(e).PostTokens),
            e => Assert.IsType<ToolCallCompleted>(e));
    }

    [Fact]
    public void Subagent_activity_is_not_recorded()
    {
        var log = new FeatureLog(_directory, "f");
        log.AppendUser("go");
        log.Append(new AssistantMessageCompleted { MessageId = "m", Model = "m", Text = "sub", ParentToolUseId = "t0" });
        log.Append(new ToolCallStarted { ToolUseId = "t9", ToolName = "Read", ParentToolUseId = "t0" });
        log.Append(new ToolCallCompleted { ToolUseId = "t9" });

        Assert.Single(log.ReadTail(100, out _));
    }

    [Fact]
    public void The_progress_since_an_offset_is_what_the_summary_has_not_seen()
    {
        var log = Recorded();
        var offset = log.Length;
        log.AppendUser("now the tests");
        log.Append(new AssistantMessageCompleted { MessageId = "m2", Model = "m", Text = "tests added" });

        var (entries, turns) = log.ReadSince(offset);

        Assert.Equal(1, turns);
        Assert.Equal(
            [(HandoffRole.User, "now the tests"), (HandoffRole.Assistant, "tests added")],
            [.. entries.Select(e => (e.Role, e.Text))]);
    }

    [Fact]
    public void The_latest_task_list_is_found_for_a_reopened_feature()
    {
        var log = new FeatureLog(_directory, "f");
        log.Append(new ToolCallStarted
        {
            ToolUseId = "todo1",
            ToolName = "mcp__codale-tasks__todos_set",
            Input = Json("""{"todos":[{"content":"first","status":"completed"}]}"""),
        });
        log.Append(new ToolCallStarted
        {
            ToolUseId = "todo2",
            ToolName = "mcp__codale-tasks__todos_set",
            Input = Json("""{"todos":[{"content":"second","status":"in_progress"}]}"""),
        });

        var latest = log.LatestTodoUpdate();

        Assert.NotNull(latest);
        Assert.Equal("second", TodoParser.FromToolInput(latest!.Input).Single().Content);
    }

    [Fact]
    public void The_tail_is_limited_and_says_when_there_is_more()
    {
        var log = new FeatureLog(_directory, "f");
        for (var i = 0; i < 10; i++)
        {
            log.AppendUser($"message {i}");
        }

        var tail = log.ReadTail(3, out var hasMore);

        Assert.True(hasMore);
        Assert.Equal(["message 7", "message 8", "message 9"], tail.OfType<UserMessageRecorded>().Select(u => u.Text));
    }

    [Fact]
    public void Archiving_starts_a_fresh_log_and_the_tail_reaches_back_into_the_archive()
    {
        var log = new FeatureLog(_directory, "f");
        log.AppendUser("before");
        log.Archive();
        log.AppendUser("after");

        Assert.Equal(1, log.Generation);
        Assert.Equal(["before", "after"], log.ReadTail(10, out _).OfType<UserMessageRecorded>().Select(u => u.Text));
        Assert.Equal(1, log.ReadSince(0).Turns);
    }

    [Fact]
    public void Each_record_names_the_chat_that_wrote_it_and_a_chat_can_leave_its_own_out()
    {
        var a = new FeatureLog(_directory, "f", "chat-a");
        var b = new FeatureLog(_directory, "f", "chat-b");
        a.AppendUser("add retries");
        b.AppendUser("rename the key");
        b.Append(new AssistantMessageCompleted { MessageId = "m", Model = "m", Text = "renamed" });
        b.EndTurn("success");

        var (all, turns) = new FeatureLog(_directory, "f").ReadSince(0);
        var others = a.ReadSince(0, excludeChat: "chat-a").Entries;

        Assert.Equal(2, turns);
        Assert.Equal(["chat-a", "chat-b", "chat-b", "chat-b"], [.. all.Select(e => e.Chat ?? "")]);
        Assert.Equal(HandoffRole.TurnEnd, all[^1].Role);
        Assert.DoesNotContain(others, e => e.Chat == "chat-a");
        Assert.Equal("rename the key", others[0].Text);
    }

    [Fact]
    public void Archiving_up_to_an_offset_carries_later_lines_into_the_new_log()
    {
        var log = new FeatureLog(_directory, "f", "a");
        log.AppendUser("summarised");
        var offset = log.Length;
        new FeatureLog(_directory, "f", "b").AppendUser("written while the summary was made");

        log.ArchiveUpTo(offset);

        Assert.Equal(["written while the summary was made"], log.ReadSince(0).Entries.Select(e => e.Text));
        Assert.Equal(1, log.Generation);
        Assert.Equal(
            ["summarised", "written while the summary was made"],
            log.ReadTail(10, out _).OfType<UserMessageRecorded>().Select(u => u.Text));
    }

    [Fact]
    public void A_position_survives_archiving()
    {
        var log = new FeatureLog(_directory, "f", "a");
        log.AppendUser("old");
        var seen = log.Position;
        new FeatureLog(_directory, "f", "b").AppendUser("after the position");
        log.Archive();
        new FeatureLog(_directory, "f", "b").AppendUser("after the archive");

        var since = log.ReadSince(seen, excludeChat: "a").Entries.Select(e => e.Text);

        Assert.Equal(["after the position", "after the archive"], since);
    }

    [Fact]
    public void An_unwritten_feature_has_an_empty_log()
    {
        var log = new FeatureLog(_directory, "f");

        Assert.Equal(0, log.Length);
        Assert.Empty(log.ReadTail(10, out _));
    }

    [Fact]
    public void A_tool_result_and_the_thinking_are_kept_for_showing_the_step_again()
    {
        var log = new FeatureLog(_directory, "f");
        log.AppendUser("list files");
        log.Append(new ToolCallStarted { ToolUseId = "t1", ToolName = "Bash", Input = Json("{\"command\":\"ls\"}") });
        log.Append(new ToolCallCompleted { ToolUseId = "t1", ResultText = "a.cs\nb.cs" });
        log.Append(new AssistantMessageCompleted { MessageId = "m", Model = "m", Text = "two files", Thinking = "look at ls" });

        var events = log.ReadTail(10, out _);

        Assert.Equal("a.cs\nb.cs", events.OfType<ToolCallCompleted>().Single().ResultText);
        Assert.Equal("look at ls", events.OfType<AssistantMessageCompleted>().Single().Thinking);
    }
}
