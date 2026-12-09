using System.Text.Json;

using Codale.Core.Projects;
using Codale.Settings;
using Codale.Workspace;

namespace Codale.App.Services;

/// <summary>One root of the workspace: the project itself (primary) or a folder linked beside it.</summary>
public sealed record WorkspaceRoot(string Path, string Label, bool IsPrimary);

/// <summary>
/// The folders linked to a project beyond its root - a backend next to the frontend that is open.
/// Sessions, history and settings stay with the primary folder (the project); linked folders are
/// references the agent is granted with --add-dir, whose git repositories, commands and changes the
/// panels follow too. The list is saved, so the workspace reopens with them. A change reaches a
/// Claude chat on its next turn (the CLI restarts) and a Codex chat on its next turn.
/// </summary>
public sealed class WorkspaceFolders
{
    private readonly Lock _gate = new();
    private readonly List<LinkedFolder> _folders = [];
    private readonly string _projectPath;
    private readonly ConfigStore _config;
    private readonly LinkedWorkspaces? _store;

    public WorkspaceFolders(string projectPath, ConfigStore config, LinkedWorkspaces? store = null)
    {
        _projectPath = projectPath;
        _config = config;
        _store = store;

        try
        {
            foreach (var saved in store?.Load(projectPath) ?? [])
            {
                var path = ProjectPaths.Normalize(saved.Path);
                if (!IsCovered(path, _folders.Select(f => f.Path).Prepend(_projectPath)))
                {
                    _folders.Add(new LinkedFolder(path, string.IsNullOrWhiteSpace(saved.Label) ? DefaultLabel(path) : saved.Label));
                }
            }
        }
        catch (Exception)
        {
            // An unreadable setting must not keep the project from opening.
        }
    }

    public event EventHandler? Changed;

    /// <summary>The project folder: sessions, history and saved commands live with it.</summary>
    public string PrimaryPath => _projectPath;

    /// <summary>The linked folders that still exist on disk, in the order they were added.</summary>
    public IReadOnlyList<string> Folders
    {
        get
        {
            lock (_gate)
            {
                return [.. _folders.Select(f => f.Path).Where(Directory.Exists)];
            }
        }
    }

    /// <summary>Every root that exists, the primary first, each with the short name the panels show.</summary>
    public IReadOnlyList<WorkspaceRoot> Roots
    {
        get
        {
            lock (_gate)
            {
                return
                [
                    new WorkspaceRoot(_projectPath, DefaultLabel(_projectPath), IsPrimary: true),
                    .. _folders.Where(f => Directory.Exists(f.Path)).Select(f => new WorkspaceRoot(f.Path, f.Label, IsPrimary: false)),
                ];
            }
        }
    }

    /// <summary>The root holding <paramref name="path"/>, or null when it lies outside every root.</summary>
    public WorkspaceRoot? RootOf(string path) =>
        Roots.Where(root => ProjectPaths.IsInside(root.Path, path)).OrderByDescending(root => root.Path.Length).FirstOrDefault();

    /// <summary>The short name of the root holding <paramref name="path"/>; the folder's own name for the primary.</summary>
    public string? LabelOf(string path) => RootOf(path)?.Label;

    /// <summary>False for a folder that is missing, already covered by the project root or another added folder.</summary>
    public bool Add(string path, string? label = null)
    {
        var folder = ProjectPaths.Normalize(path);

        lock (_gate)
        {
            if (!Directory.Exists(folder) || IsCovered(folder, _folders.Select(f => f.Path).Prepend(_projectPath)))
            {
                return false;
            }

            // Adding a parent absorbs the folders beneath it.
            _folders.RemoveAll(existing => IsWithin(existing.Path, folder));
            _folders.Add(new LinkedFolder(folder, string.IsNullOrWhiteSpace(label) ? DefaultLabel(folder) : label.Trim()));
        }

        SaveAndNotify();
        return true;
    }

    public void Remove(string path)
    {
        var folder = ProjectPaths.Normalize(path);

        lock (_gate)
        {
            if (_folders.RemoveAll(existing => string.Equals(existing.Path, folder, StringComparison.OrdinalIgnoreCase)) == 0)
            {
                return;
            }
        }

        SaveAndNotify();
    }

    /// <summary>Renames a linked folder's label ("server", "app"); a blank label goes back to the folder's name.</summary>
    public bool Rename(string path, string? label)
    {
        var folder = ProjectPaths.Normalize(path);

        lock (_gate)
        {
            var index = _folders.FindIndex(existing => string.Equals(existing.Path, folder, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                return false;
            }

            _folders[index] = _folders[index] with { Label = string.IsNullOrWhiteSpace(label) ? DefaultLabel(folder) : label.Trim() };
        }

        SaveAndNotify();
        return true;
    }

    /// <summary>
    /// A short note for the agent naming the linked folders, so it knows the workspace spans them and
    /// what each one is; null when nothing is linked.
    /// </summary>
    public string? AgentContextNote()
    {
        var linked = Roots.Where(root => !root.IsPrimary).ToList();
        if (linked.Count == 0)
        {
            return null;
        }

        var lines = linked.Select(root => $"- {root.Label}: {root.Path}");
        return $"This workspace spans more than one folder. The working directory ({_projectPath}) is the primary one; " +
            "these linked folders are part of the same project and you may read, edit and run commands in them:\n" +
            string.Join("\n", lines);
    }

    private void SaveAndNotify()
    {
        List<LinkedFolder> snapshot;
        lock (_gate)
        {
            snapshot = [.. _folders];
        }

        try
        {
            _store?.Save(_projectPath, snapshot);
        }
        catch (Exception)
        {
            // Saving is best effort; the window keeps the folders either way.
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private const string RecentKey = "workspace.recent-cwds";

    /// <summary>Folders picked through "Choose folder…" for the status bar shell, newest first.</summary>
    public IReadOnlyList<string> RecentCwds
    {
        get
        {
            try
            {
                return _config.Get(RecentKey + ":" + ProjectPaths.InstanceKey(_projectPath)) is { Length: > 0 } json
                    ? (JsonSerializer.Deserialize<List<string>>(json) ?? []).Where(Directory.Exists).ToList()
                    : [];
            }
            catch (JsonException)
            {
                return [];
            }
        }
    }

    private static string DefaultLabel(string path) => ProjectPaths.DisplayName(path);

    private static bool IsCovered(string folder, IEnumerable<string> roots) =>
        roots.Any(root => IsWithin(folder, root));

    private static bool IsWithin(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative == "." || !(relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative));
    }
}
