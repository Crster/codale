using Codale.Agents.Workforce;
using Codale.Workspace;

namespace Codale.Settings.Tests;

public sealed class WorkforceStoreTests
{
    private const string Shop = @"C:\work\shop";
    private const string Blog = @"C:\work\blog";

    /// <summary>A store whose workspace databases live under the test's own folder, one per project.</summary>
    private static WorkforceStore Store(ApplicationDatabase database, string root) =>
        new(database, project => Path.Combine(root, "workspaces", Path.GetFileName(project.TrimEnd('\\', '/')).ToLowerInvariant()));

    private static void InTemp(Action<string> test)
    {
        var root = Path.Combine(Path.GetTempPath(), "codale-workforce-" + Guid.NewGuid().ToString("N"));
        try
        {
            test(root);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void Global_memory_follows_an_agent_everywhere_and_project_memory_stays_in_its_workspace() => InTemp(root =>
    {
        using (var database = new ApplicationDatabase(root))
        {
            var store = Store(database, root);
            Assert.NotNull(store.Save("junior", "Build command", "Run dotnet build before reporting.", Shop, WorkforceMemoryScope.Global));
            Assert.NotNull(store.Save("junior", "Build command", "Run dotnet build -c Debug before reporting.", Blog, WorkforceMemoryScope.Global));
            Assert.NotNull(store.Save("junior", "Shop layout", "Handlers live in src/Api.", Shop, WorkforceMemoryScope.Project));
            Assert.NotNull(store.Save("tester", "Flaky test", "Retry the socket test once.", Shop, WorkforceMemoryScope.Global));
            Assert.Null(store.Save("database", "Password", "password=hunter2secretvalue", Shop, WorkforceMemoryScope.Project));
            store.SaveConfig([new("manager", "codex", "work", "gpt-5")]);
        }

        // A second open is another session of the app: everything is still there.
        using var reopened = new ApplicationDatabase(root);
        var later = Store(reopened, root);
        var junior = Assert.Single(later.List("junior"));
        Assert.Equal("Run dotnet build -c Debug before reporting.", junior.Text);
        Assert.Equal(("blog", WorkforceMemoryScope.Global), (junior.Project, junior.Scope));
        var layout = Assert.Single(later.List("junior", Shop));
        Assert.Equal(WorkforceMemoryScope.Project, layout.Scope);
        Assert.Empty(later.List("junior", Blog));
        Assert.Equal((1, 1, 0), (later.Count("junior"), later.Count("junior", Shop), later.Count("junior", Blog)));

        // A task in the shop sees both its project's notes and the global ones; in the blog, only the global ones.
        Assert.Equal(["Shop layout", "Build command"], later.Recall("junior", Shop, "where are the handlers", 5).Select(n => n.Title));
        Assert.Equal(["Build command"], later.Recall("junior", Blog, "anything", 5).Select(n => n.Title));
        Assert.Single(later.Recall("tester", Shop, "socket test fails", 5));
        Assert.Empty(later.List("database", Shop));
        Assert.Equal(new WorkforceAgentConfig("manager", "codex", "work", "gpt-5"), Assert.Single(later.LoadConfig()));

        later.Clear("junior");
        Assert.Empty(later.List("junior"));
        Assert.Single(later.List("junior", Shop));
        later.Clear("junior", Shop);
        Assert.Empty(later.List("junior", Shop));
        Assert.Single(later.List("tester"));
    });

    [Fact]
    public void Agent_settings_preserve_saved_choices_and_initialize_missing_roles_once() => InTemp(root =>
    {
        var manager = new WorkforceAgentConfig("manager", "codex", "work", "gpt-5");
        using (var database = new ApplicationDatabase(root))
        {
            var store = Store(database, root);
            store.SaveConfig([manager]);
            Assert.Equal(WorkforceRole.All.Count, store.LoadOrInitializeConfig("claude").Count);
        }

        using var reopened = new ApplicationDatabase(root);
        var saved = Store(reopened, root).LoadOrInitializeConfig("codex");
        Assert.Equal(manager, Assert.Single(saved, c => c.AgentId == manager.AgentId));
        Assert.All(saved.Where(c => c.AgentId != manager.AgentId), c => Assert.Equal("claude", c.CliId));
    });

    [Fact]
    public void Saving_one_agent_preserves_other_edits_and_rejects_a_stale_edit_of_the_same_agent() => InTemp(root =>
    {
        using var database = new ApplicationDatabase(root);
        var first = Store(database, root);
        var second = Store(database, root);
        var saved = first.LoadOrInitializeConfig("codex");
        var manager = Assert.Single(saved, c => c.AgentId == "manager");
        var junior = Assert.Single(saved, c => c.AgentId == "junior");
        var newManager = manager with { Model = "chosen-model" };
        var newJunior = junior with { CliId = "claude", Profile = "work" };

        first.UpdateAgentConfig(manager, newManager);
        second.UpdateAgentConfig(junior, newJunior);
        Assert.Throws<InvalidOperationException>(() => second.UpdateAgentConfig(manager, manager with { Profile = "old-window" }));
        Assert.Contains(newManager, first.LoadConfig());
        Assert.Contains(newJunior, first.LoadConfig());
    });

    [Fact]
    public void Invalid_saved_settings_are_preserved_for_recovery() => InTemp(root =>
    {
        using var database = new ApplicationDatabase(root);
        database.SetSetting("workforce.agents", "{");
        var store = Store(database, root);

        Assert.Throws<System.Text.Json.JsonException>(() => store.LoadOrInitializeConfig("codex"));
        Assert.Equal("{", database.GetSetting("workforce.agents"));
    });

    [Fact]
    public void Recall_prefers_related_notes_over_recent_ones() => InTemp(root =>
    {
        using var database = new ApplicationDatabase(root);
        var store = Store(database, root);
        for (var i = 0; i < 12; i++) store.Save("senior", "Note " + i, "Something unrelated number " + i, Shop, WorkforceMemoryScope.Global);
        store.Save("senior", "Payments", "The payments module talks to Stripe through a queue.", Shop, WorkforceMemoryScope.Project);

        var recalled = store.Recall("senior", Shop, "change how payments are sent", 3);

        Assert.Equal("Payments", recalled[0].Title);
        Assert.True(recalled.Count <= 3);
    });

    [Fact]
    public void Usage_adds_up_across_opens() => InTemp(root =>
    {
        using (var database = new ApplicationDatabase(root))
        {
            var store = Store(database, root);
            store.AddUsage(null, 0, 0, 0, 1);
            store.AddUsage("senior", 1000, 50, 1, 0);
        }

        using var reopened = new ApplicationDatabase(root);
        var usage = Store(reopened, root).AddUsage("senior", 500, 25, 1, 0);
        Assert.Equal((1500L, 75L, 1, 2), (usage.Input, usage.Output, usage.Jobs, usage.Turns));
        Assert.Equal(new WorkforceAgentUsage(1575, 2), usage.Agents["senior"]);
    });

    [Fact]
    public void A_session_is_written_line_by_line_to_its_workspace_and_read_back_a_page_at_a_time() => InTemp(root =>
    {
        using (var database = new ApplicationDatabase(root))
        {
            var store = Store(database, root);
            store.AppendLines(Shop, [.. Enumerable.Range(1, 30).Select(i => new WorkforceSavedLine("manager", "Manager", "Manager", "line " + i, false, "manager", "") { Seq = i })]);
            store.AppendLines(Shop,
            [
                new WorkforceSavedLine("senior", "Report", "Senior Developer", "Specialist report", false, "senior", "") { Seq = 31 },
                new WorkforceSavedLine("manager", "Step", "", "Manager tool call", false, "manager", "") { Seq = 32 },
            ]);
            store.SaveCliSessions(Shop, [new("manager", "session-1", "KEY")]);
        }

        using var reopened = new ApplicationDatabase(root);
        var later = Store(reopened, root);

        // The newest lines first, then earlier pages before the oldest one shown.
        var recent = later.RecentLines(Shop, "manager", 10);
        Assert.Equal(Enumerable.Range(21, 10).Select(i => "line " + i), recent.Select(l => l.Text));
        var earlier = later.LinesBefore(Shop, "manager", recent[0].Seq, 15);
        Assert.Equal(Enumerable.Range(6, 15).Select(i => "line " + i), earlier.Select(l => l.Text));
        Assert.Equal(5, later.LinesBefore(Shop, "manager", earlier[0].Seq, 15).Count);
        Assert.Empty(later.RecentLines(Shop, "senior", 10));
        Assert.Equal(new WorkforceSavedSession("manager", "session-1", "KEY"), Assert.Single(later.LoadCliSessions(Shop)));

        // Another project has its own, empty session.
        Assert.Empty(later.RecentLines(Blog, "manager", 10));
        Assert.Empty(later.LoadCliSessions(Blog));

        later.DeleteSession(Shop);
        Assert.Empty(later.RecentLines(Shop, "manager", 10));
        Assert.Empty(later.LoadCliSessions(Shop));
    });

    [Fact]
    public void Saving_sessions_keeps_only_the_manager_and_removes_legacy_specialist_ids() => InTemp(root =>
    {
        using var database = new ApplicationDatabase(root);
        var store = Store(database, root);
        store.SaveCliSessions(Shop,
        [
            new("manager", "manager-session", "manager-key"),
            new("junior", "old-junior-session", "junior-key"),
            new("senior", "old-senior-session", "senior-key"),
            new("designer", "old-designer-session", "designer-key"),
            new("tester", "old-tester-session", "tester-key"),
        ]);

        Assert.Equal(new WorkforceSavedSession("manager", "manager-session", "manager-key"), Assert.Single(store.LoadCliSessions(Shop)));

        store.SaveCliSessions(Shop, [new("junior", "legacy-only", "legacy-key")]);
        Assert.Equal(new WorkforceSavedSession("manager", "manager-session", "manager-key"), Assert.Single(store.LoadCliSessions(Shop)));
    });

    [Fact]
    public void Old_messages_are_dropped_once_the_manager_has_too_many() => InTemp(root =>
    {
        using var database = new ApplicationDatabase(root);
        var store = Store(database, root);
        var total = WorkforceStore.MaxStoredLines + 250;
        store.AppendLines(Shop, [.. Enumerable.Range(1, total).Select(i => new WorkforceSavedLine("manager", "Manager", "Manager", "reply " + i, false, "manager", "") { Seq = i })]);

        var all = store.RecentLines(Shop, "manager", int.MaxValue);
        Assert.Equal(WorkforceStore.MaxStoredLines, all.Count);
        Assert.Equal("reply " + total, all[^1].Text);
    });

    [Fact]
    public void Opening_an_existing_conversation_keeps_manager_messages_and_removes_old_activity() => InTemp(root =>
    {
        using var database = new ApplicationDatabase(root);
        var workspace = Path.Combine(root, "workspaces", "shop");
        WorkforceSavedLine[] lines =
        [
            new("manager", "Human", "You", "Build it", false, "human", "") { Seq = 1 },
            new("manager", "Report", "Senior reported back", "Details", true, "senior", "") { Seq = 2 },
            new("senior", "Step", "", "Read a file", false, "senior", "") { Seq = 3 },
            new("manager", "Manager", "Manager", "Done", false, "manager", "") { Seq = 4 },
        ];
        WorkspaceDb.Use(workspace, db => db.Record<WorkforceSavedLine>().PutMany(
            lines.Select(line => KeyValuePair.Create(FormattableString.Invariant($"{line.AgentId}/{line.Seq:D20}"), line))));

        var store = Store(database, root);
        var latest = Assert.Single(store.RecentLines(Shop, "manager", 1));
        Assert.Equal("Done", latest.Text);
        Assert.Equal("Build it", Assert.Single(store.LinesBefore(Shop, "manager", latest.Seq, 1)).Text);
        Assert.Equal(2, WorkspaceDb.Use(workspace, db => db.Record<WorkforceSavedLine>().Keys().Count));
    });

    [Fact]
    public void A_session_saved_the_old_way_moves_into_the_workspace_once() => InTemp(root =>
    {
        using var database = new ApplicationDatabase(root);
        var legacyKey = "workforce.session:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Shop.ToLowerInvariant())))[..32];
        database.SetSetting(legacyKey, System.Text.Json.JsonSerializer.Serialize(new
        {
            SavedAt = DateTimeOffset.Now,
            Lines = new[]
            {
                new WorkforceSavedLine("manager", "Human", "You", "Build it", false, "human", ""),
                new WorkforceSavedLine("manager", "Manager", "Manager", "Done", false, "manager", ""),
            },
            Sessions = new[] { new WorkforceSavedSession("manager", "session-1", "KEY") },
        }));
        var store = Store(database, root);

        Assert.True(store.ImportLegacySession(Shop));
        Assert.False(store.ImportLegacySession(Shop));

        Assert.Equal(["Build it", "Done"], store.RecentLines(Shop, "manager", 10).Select(l => l.Text));
        Assert.Single(store.LoadCliSessions(Shop));
        Assert.Equal("", database.GetSetting(legacyKey));
    });

    [Fact]
    public void Attachments_round_trip_and_legacy_rows_without_the_field_come_back_without_them() => InTemp(root =>
    {
        var file = new Codale.Core.Agents.TurnAttachment { Kind = Codale.Core.Agents.TurnAttachmentKind.Image, Name = "332c95.png", Path = @"C:\work\shop\332c95.png" };
        var legacyKey = "workforce.session:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Shop.ToLowerInvariant())))[..32];

        using (var database = new ApplicationDatabase(root))
        {
            var store = Store(database, root);
            store.AppendLines(Shop,
            [
                new WorkforceSavedLine("manager", "Human", "You", "@332c95.png look", false, "human", "", [file]) { Seq = 1 },
                new WorkforceSavedLine("manager", "Human", "You", "no files", false, "human", "") { Seq = 2 },
            ]);
            // A session saved before attachments were kept: its lines have no attachment field at all.
            database.SetSetting(legacyKey, """{"SavedAt":"2026-12-10T10:00:00+00:00","Lines":[{"AgentId":"manager","Kind":"Human","Title":"You","Text":"Attached: 332c95.png","Folded":false,"Accent":"human","Glyph":""}],"Sessions":[]}""");
        }

        using var reopened = new ApplicationDatabase(root);
        var later = Store(reopened, root);
        Assert.True(later.ImportLegacySession(Shop));

        var lines = later.RecentLines(Shop, "manager", 10);
        Assert.Equal(3, lines.Count);
        Assert.Equal(file, Assert.Single(Assert.Single(lines, l => l.Text == "@332c95.png look").Attachments!));
        Assert.Null(Assert.Single(lines, l => l.Text == "no files").Attachments);
        Assert.Null(Assert.Single(lines, l => l.Text == "Attached: 332c95.png").Attachments);
    });
}
