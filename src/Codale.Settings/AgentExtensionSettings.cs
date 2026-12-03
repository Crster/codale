using System.Text.Json;
using System.Text.RegularExpressions;

using Codale.Core.Agents;

namespace Codale.Settings;

public sealed record AgentMcpServer(string Name, string Command, string[] Args, string? Url, bool Enabled)
{
    public Dictionary<string, string>? Environment { get; init; }
    public Dictionary<string, string>? Headers { get; init; }

    public McpServerSpec ToSpec() => new()
    {
        Name = "codale-custom-" + Name,
        Command = Command,
        Args = Args,
        Url = Url,
        Env = Url is null ? Environment : null,
        Headers = Url is null ? null : Headers,
        PreferDeferred = true,
        RequireApproval = true,
    };
}

public sealed record AgentSkill(string Path, string Name, string Description, bool Enabled);

/// <summary>App-wide registrations for sessions Codale launches.</summary>
public sealed class AgentExtensionSettings(ApplicationDatabase database)
{
    private const string McpKey = "agent.extensions.mcp";
    private const string SkillsKey = "agent.extensions.skills";

    public IReadOnlyList<AgentMcpServer> Servers => Read<AgentMcpServer>(database.GetSetting(McpKey));
    public IReadOnlyList<AgentSkill> Skills => Read<AgentSkill>(database.GetSetting(SkillsKey));

    public void SaveServer(AgentMcpServer server, string? originalName = null)
    {
        if (server.Environment?.Any(e => !Regex.IsMatch(e.Key, "^[A-Za-z_][A-Za-z0-9_]*$") || e.Value is null || e.Value.Contains('\0')) == true)
            throw new InvalidDataException("Environment variable names must start with a letter or underscore and contain only letters, numbers and underscores.");
        if (server.Headers?.Any(e => !Regex.IsMatch(e.Key, "^[!#$%&'*+.^_`|~0-9A-Za-z-]+$") || e.Value is null || e.Value.Contains('\r') || e.Value.Contains('\n')) == true ||
            server.Headers?.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != server.Headers?.Count)
            throw new InvalidDataException("Enter unique HTTP header names and single-line string values.");
        if (!Regex.IsMatch(server.Name, "^[a-z0-9][a-z0-9_-]{0,47}$"))
            throw new InvalidDataException("Use up to 48 lowercase letters, numbers, dashes or underscores for the server name.");
        if (server.Url is { } url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("https" or "http") || endpoint.UserInfo.Length > 0)
                throw new InvalidDataException("Enter an HTTP or HTTPS endpoint URL.");
        }
        else if (string.IsNullOrWhiteSpace(server.Command))
        {
            throw new InvalidDataException("Enter the executable or command name.");
        }

        database.UpdateSetting(McpKey, json =>
        {
            var servers = Read<AgentMcpServer>(json);
            if (server.Name != originalName && servers.Any(s => s.Name == server.Name))
                throw new InvalidDataException("A server with that name already exists.");
            return JsonSerializer.Serialize(servers.Where(s => s.Name != originalName).Append(server).OrderBy(s => s.Name, StringComparer.Ordinal));
        });
    }

    public void RemoveServer(string name) => database.UpdateSetting(McpKey, json =>
        JsonSerializer.Serialize(Read<AgentMcpServer>(json).Where(s => s.Name != name)));

    public void SetServerEnabled(string name, bool enabled) => database.UpdateSetting(McpKey, json =>
        JsonSerializer.Serialize(Read<AgentMcpServer>(json).Select(s => s.Name == name ? s with { Enabled = enabled } : s)));

    public void AddSkill(string file)
    {
        var skill = ReadSkill(file);
        database.UpdateSetting(SkillsKey, json =>
        {
            var skills = Read<AgentSkill>(json);
            if (skills.Any(s => s.Path.Equals(skill.Path, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("This skill is already registered.");
            if (skills.Any(s => s.Name.Equals(skill.Name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("A skill with that name already exists.");
            return JsonSerializer.Serialize(skills.Append(skill).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase));
        });
    }

    public void SetSkillEnabled(string path, bool enabled) => database.UpdateSetting(SkillsKey, json =>
        JsonSerializer.Serialize(Read<AgentSkill>(json).Select(s => s.Path == path ? s with { Enabled = enabled } : s)));

    public void RemoveSkill(string path) => database.UpdateSetting(SkillsKey, json =>
        JsonSerializer.Serialize(Read<AgentSkill>(json).Where(s => s.Path != path)));

    private static T[] Read<T>(string? json) => json is null ? [] : JsonSerializer.Deserialize<T[]>(json) ?? [];

    private static AgentSkill ReadSkill(string file)
    {
        var path = Path.GetFullPath(file);
        if (!Path.GetFileName(path).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Select a SKILL.md file.");

        // Read only the frontmatter. The instructions stay on disk until an agent opens the skill.
        using var reader = File.OpenText(path);
        if (reader.ReadLine()?.Trim() != "---")
            throw new InvalidDataException("The skill needs frontmatter with a name and description.");

        var header = new List<string>();
        for (var i = 0; i < 100 && reader.ReadLine() is { } line; i++)
        {
            if (line.Trim() == "---")
            {
                var text = string.Join('\n', header);
                var name = Metadata(text, "name", 64);
                var description = Metadata(text, "description", 400);
                if (Regex.IsMatch(name, "^[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}$") && description.Length > 0)
                    return new(path, name, description, Enabled: true);
                break;
            }

            if (line.Length > 4096) break;
            header.Add(line);
        }

        throw new InvalidDataException("The skill needs a valid name and a short description in its frontmatter.");
    }

    private static string Metadata(string header, string key, int limit)
    {
        var match = Regex.Match(header, $"(?m)^{key}:[ \\t]*(.*(?:\\n[ \\t]+[^\\n]*)*)");
        var value = Regex.Replace(match.Groups[1].Value.Trim(), @"^[|>][-+]?\s*", "").Trim('"', '\'');
        value = Regex.Replace(value, @"\s+", " ");
        return value.Length <= limit ? value : value[..limit];
    }
}
