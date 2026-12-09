using Codale.Agents.Workforce;

namespace Codale.Settings.Tests;

public sealed class WorkforceStoreTests
{
    [Fact]
    public void Each_agent_keeps_its_own_memory_and_settings_in_the_global_database()
    {
        var root = Path.Combine(Path.GetTempPath(), "codale-workforce-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var database = new ApplicationDatabase(root))
            {
                var store = new WorkforceStore(database);
                Assert.NotNull(store.Save("junior", "Build command", "Run dotnet build before reporting.", "shop"));
                Assert.NotNull(store.Save("junior", "Build command", "Run dotnet build -c Debug before reporting.", "blog"));
                Assert.NotNull(store.Save("tester", "Flaky test", "Retry the socket test once.", "shop"));
                Assert.Null(store.Save("database", "Password", "password=hunter2secretvalue", "shop"));
                store.SaveConfig([new("manager", "codex", "work", "gpt-5", "high")]);
            }

            // A second open is another session of the app: everything is still there.
            using var reopened = new ApplicationDatabase(root);
            var later = new WorkforceStore(reopened);
            var junior = Assert.Single(later.List("junior"));
            Assert.Equal("Run dotnet build -c Debug before reporting.", junior.Text);
            Assert.Equal("blog", junior.Project);
            Assert.Single(later.Recall("tester", "socket test fails", 5));
            Assert.Empty(later.List("database"));
            Assert.Equal(new WorkforceAgentConfig("manager", "codex", "work", "gpt-5", "high"), Assert.Single(later.LoadConfig()));

            later.Clear("junior");
            Assert.Empty(later.List("junior"));
            Assert.Single(later.List("tester"));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Usage_adds_up_across_opens_and_a_session_comes_back_per_project()
    {
        var root = Path.Combine(Path.GetTempPath(), "codale-workforce-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var database = new ApplicationDatabase(root))
            {
                var store = new WorkforceStore(database);
                store.AddUsage(null, 0, 0, 0, 1);
                store.AddUsage("senior", 1000, 50, 1, 0);
                store.SaveSession(@"C:\work\shop", new(DateTimeOffset.Now,
                    [new("manager", "Human", "You", "Build it", false, "human", ""), new("senior", "Report", "Senior Developer", new string('x', 20000), false, "senior", "")],
                    [new("manager", "session-1", "KEY")]));
            }

            using var reopened = new ApplicationDatabase(root);
            var later = new WorkforceStore(reopened);
            var usage = later.AddUsage("senior", 500, 25, 1, 0);
            Assert.Equal((1500L, 75L, 1, 2), (usage.Input, usage.Output, usage.Jobs, usage.Turns));
            Assert.Equal(new WorkforceAgentUsage(1575, 2), usage.Agents["senior"]);
            Assert.Equal(DateTime.Now.ToString("yyyy-MM-dd"), later.LoadUsage().Day);

            // The same folder, written another way, is the same project; another project has no session.
            var session = later.LoadSession("c:/work/shop/".Replace('/', '\\'));
            Assert.NotNull(session);
            Assert.Equal(2, session.Lines.Count);
            Assert.True(session.Lines[1].Text.Length < 13000);
            Assert.Equal(new WorkforceSavedSession("manager", "session-1", "KEY"), Assert.Single(session.Sessions));
            Assert.Null(later.LoadSession(@"C:\work\blog"));

            later.DeleteSession(@"C:\work\shop");
            Assert.Null(later.LoadSession(@"C:\work\shop"));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}
