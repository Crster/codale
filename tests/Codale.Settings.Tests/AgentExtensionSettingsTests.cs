using System.Text.Json;

namespace Codale.Settings.Tests;

public sealed class AgentExtensionSettingsTests
{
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
}
