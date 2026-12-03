using System.Text.Json;

using Codale.Core.Features;
using Codale.Settings;

namespace Codale.Mcp.Tasks;

public static class SkillTools
{
    public static IReadOnlyList<McpTool> Create(AgentExtensionSettings settings) =>
    [
        new("skill_search", "Find Codale skills that match the current task. Search before loading a skill.",
            McpTool.Schema([("query", "string", "Skill name or keywords describing the current task")], "query"),
            (args, _) => Search(settings.Skills, args.RequiredString("query"))),
        new("skill_open", "Load the instructions for a skill selected from Codale skill search.",
            McpTool.Schema([("name", "string", "Registered skill name")], "name"),
            (args, ct) => OpenAsync(settings.Skills, args.RequiredString("name"), ct)),
    ];

    private static Task<IReadOnlyList<McpContent>> Search(IReadOnlyList<AgentSkill> skills, string query)
    {
        var enabled = skills.Where(s => s.Enabled).ToArray();
        var exact = enabled.FirstOrDefault(s => s.Name.Equals(query.Trim(), StringComparison.OrdinalIgnoreCase));
        var matches = exact is not null ? [exact] : TermRelevance.Rank([.. TermRelevance.Stems(query)],
            enabled.Select(s => new TermRelevance.Candidate<AgentSkill>(s, TermRelevance.Stems(s.Name),
                TermRelevance.Stems(s.Description))).ToArray(), 5).Select(r => r.Item).ToArray();
        return McpTool.Text(JsonSerializer.Serialize(matches.Select(s => new { s.Name, s.Description })));
    }


    private static async Task<IReadOnlyList<McpContent>> OpenAsync(IReadOnlyList<AgentSkill> skills, string name, CancellationToken ct)
    {
        var skill = skills.FirstOrDefault(s => s.Enabled && s.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new McpToolException("No enabled Codale skill has that name.");
        try
        {
            using var reader = File.OpenText(skill.Path);
            var buffer = new char[16_001];
            var count = await reader.ReadBlockAsync(buffer.AsMemory(), ct);
            var instructions = count < buffer.Length ? new string(buffer, 0, count)
                : "Read the skill file in sections using the path below.";
            return [McpContent.FromText(JsonSerializer.Serialize(new { skill.Path, Instructions = instructions }))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new McpToolException("Could not open the registered skill. Check its location in Codale Settings.");
        }
    }
}
