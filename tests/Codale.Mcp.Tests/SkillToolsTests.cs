using System.Text.Json;

using Codale.Mcp.Tasks;
using Codale.Settings;

namespace Codale.Mcp.Tests;

public sealed class SkillToolsTests
{
    [Fact]
    public async Task RegistrationIsSharedAndInstructionsAreLoadedOnlyOnOpen()
    {
        var root = Directory.CreateTempSubdirectory("codale-skill-").FullName;
        try
        {
            var file = Path.Combine(root, "SKILL.md");
            const string instructions = "Verify the workbook formulas before exporting.";
            await File.WriteAllTextAsync(file, "---\nname: workbook-review\ndescription: >\n  Review spreadsheet formulas and output.\n---\n" + instructions);
            using var database = new ApplicationDatabase(root);
            var settings = new AgentExtensionSettings(database);
            settings.AddSkill(file);
            var reader = new AgentExtensionSettings(database);
            var server = new McpServer(CodaleServers.Skills, "1.0", SkillTools.Create(reader));

            Assert.DoesNotContain(instructions, (await server.HandleLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""))!.ToJsonString());
            var search = await Call(server, "skill_search", new { query = "spreadsheet formulas" });
            Assert.Contains("workbook-review", search);
            Assert.DoesNotContain(instructions, search);
            Assert.Contains(instructions, await Call(server, "skill_open", new { name = "workbook-review" }));
            Assert.Equal("[]", await Call(server, "skill_search", new { query = "firewall ports" }));

            settings.SetSkillEnabled(file, false);
            Assert.Equal("[]", await Call(server, "skill_search", new { query = "workbook-review" }));
            Assert.Contains("No enabled Codale skill", await Call(server, "skill_open", new { name = "workbook-review" }));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<string> Call(McpServer server, string name, object arguments)
    {
        var reply = await server.HandleLineAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments },
        }));
        return reply!["result"]!["content"]![0]!["text"]!.GetValue<string>();
    }
}
