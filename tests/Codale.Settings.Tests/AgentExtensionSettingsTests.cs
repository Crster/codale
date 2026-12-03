using System.Text.Json;

namespace Codale.Settings.Tests;

public sealed class AgentExtensionSettingsTests
{
    [Fact]
    public void OAuthServerUsesCodaleHostAndPassesOnlyConnectionId()
    {
        using var root = new TempDatabase();
        var settings = new AgentExtensionSettings(root.Database);
        var id = Guid.NewGuid();
        var server = new AgentMcpServer("remote", "", [], "https://example.test/mcp", true) { OAuthConnection = id };
        settings.SaveServer(server);

        var spec = Assert.Single(settings.Servers).ToSpec("Codale.Mcp.Tasks.exe", root.Database.Folder);
        Assert.Null(spec.Url);
        Assert.Null(spec.Headers);
        Assert.Equal("Codale.Mcp.Tasks.exe", spec.Command);
        Assert.Equal(new[] { "--remote-mcp", id.ToString("N") }, spec.Args);
        Assert.Equal(root.Database.Folder, Assert.Single(spec.Env!).Value);
        Assert.True(spec.RequireApproval);
        Assert.Throws<InvalidDataException>(() => settings.SaveServer(server with { Url = "http://example.test/mcp" }, server.Name));
        Assert.Throws<InvalidDataException>(() => settings.SaveServer(server with { Headers = new() { ["Authorization"] = "Bearer token" } }, server.Name));
    }

    [Fact]
    public void ExistingServerAndCustomValuesSurviveEdits()
    {
        var root = Directory.CreateTempSubdirectory("codale-mcp-settings-").FullName;
        try
        {
            using var database = new ApplicationDatabase(root);
            database.SetSetting("agent.extensions.mcp", """[{"Name":"server","Command":"node","Args":[],"Url":null,"Enabled":true}]""");
            var settings = new AgentExtensionSettings(database);
            var existing = Assert.Single(settings.Servers);
            Assert.Null(existing.Environment);
            settings.SaveServer(existing with { Environment = new() { ["API_KEY"] = "value" } }, existing.Name);
            settings.SetServerEnabled(existing.Name, false);
            Assert.Equal("value", Assert.Single(settings.Servers).ToSpec().Env!["API_KEY"]);
            var remote = new AgentMcpServer("remote", "", [], "https://example.test/mcp", true)
                { Headers = new() { ["X-Token"] = "value" } };
            settings.SaveServer(remote);
            Assert.Equal("value", settings.Servers.Single(s => s.Name == "remote").ToSpec().Headers!["X-Token"]);
            Assert.Throws<InvalidDataException>(() => settings.SaveServer(remote with { Headers = new() { ["bad header"] = "value" } }, remote.Name));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class TempDatabase : IDisposable
    {
        public ApplicationDatabase Database { get; } = new(Directory.CreateTempSubdirectory("codale-mcp-settings-").FullName);

        public void Dispose()
        {
            Database.Dispose();
            Directory.Delete(Database.Folder, recursive: true);
        }
    }
}
