using System.Text.Json;

using Codale.Core.Projects;

namespace Codale.Settings;

/// <summary>One folder linked to a primary project: where it is, and the short name the panels show for it.</summary>
public sealed record LinkedFolder(string Path, string Label);

/// <summary>
/// The folders each project has linked beside it (a backend next to its app), kept in the global settings
/// so a workspace reopens with them, and so opening a linked folder on its own can point back to its
/// workspace: sessions live under the primary folder, and a second window there would split them.
/// </summary>
public sealed class LinkedWorkspaces(ApplicationDatabase database)
{
    private const string SettingName = "linkedWorkspaces";

    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = false };

    /// <summary>The folders linked to <paramref name="primaryPath"/>, in the order they were added.</summary>
    public IReadOnlyList<LinkedFolder> Load(string primaryPath)
    {
        var key = Key(primaryPath);
        return Parse(database.GetSetting(SettingName)).TryGetValue(key, out var folders) ? folders : [];
    }

    /// <summary>Replaces the folders linked to <paramref name="primaryPath"/>; an empty list forgets the workspace.</summary>
    public void Save(string primaryPath, IReadOnlyList<LinkedFolder> folders)
    {
        var key = Key(primaryPath);
        database.UpdateSetting(SettingName, previous =>
        {
            var all = Parse(previous);
            if (folders.Count == 0)
            {
                all.Remove(key);
            }
            else
            {
                all[key] = [.. folders.Select(f => f with { Path = ProjectPaths.Normalize(f.Path) })];
            }

            return JsonSerializer.Serialize(all, SerializerOptions);
        });
    }

    /// <summary>
    /// The primary project <paramref name="folderPath"/> is linked to, or null when it is linked to none
    /// (or is a primary itself). A folder inside a linked folder counts as linked too.
    /// </summary>
    public string? PrimaryFor(string folderPath)
    {
        var folder = ProjectPaths.Normalize(folderPath);
        var all = Parse(database.GetSetting(SettingName));
        if (all.ContainsKey(folder))
        {
            return null;
        }

        foreach (var (primary, folders) in all)
        {
            if (folders.Any(linked => ProjectPaths.IsInside(linked.Path, folder)))
            {
                return primary;
            }
        }

        return null;
    }

    private static string Key(string primaryPath) => ProjectPaths.Normalize(primaryPath);

    private static Dictionary<string, List<LinkedFolder>> Parse(string? json)
    {
        var result = new Dictionary<string, List<LinkedFolder>>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(json))
        {
            return result;
        }

        try
        {
            foreach (var (key, value) in JsonSerializer.Deserialize<Dictionary<string, List<LinkedFolder>>>(json) ?? [])
            {
                result[key] = value ?? [];
            }
        }
        catch (JsonException)
        {
            // A corrupt entry must not keep a project from opening.
        }

        return result;
    }
}
