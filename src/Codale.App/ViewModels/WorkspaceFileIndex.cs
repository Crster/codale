namespace Codale.App.ViewModels;

/// <summary>
/// Builds the flat relative-path list behind the composer's @-file references.
/// A shallow, dependency-free walk: good enough to point the agent at a file (it
/// reads the real contents itself), and rebuilt per connect so worktree switches
/// stay honest.
/// </summary>
public static class WorkspaceFileIndex
{
    /// <summary>Directories that never belong in a mention list.</summary>
    private static readonly HashSet<string> SkippedDirectories =
    [
        with(StringComparer.OrdinalIgnoreCase),
        ".git",
        ".vs",
        ".idea",
        ".codale",
        ".nuget",
        "node_modules",
        "bin",
        "obj",
        "packages",
        "dist",
        "out",
        "build",
        ".pytest_cache",
        ".venv",
        "venv",
    ];

    private const int MaxFiles = 2000;
    private const int MaxDepth = 12;

    /// <summary>Every file under <paramref name="root"/>, as '/'-separated relative paths, ordered for a stable popup.</summary>
    public static IReadOnlyList<string> Enumerate(string root)
    {
        if (!Directory.Exists(root))
        {
            return [];
        }

        var files = new List<string>(MaxFiles);
        var pending = new Stack<(string path, int depth)>();
        pending.Push((root, 0));

        while (pending.Count > 0 && files.Count < MaxFiles)
        {
            var (directory, depth) = pending.Pop();

            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(directory);
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                var name = Path.GetFileName(entry);

                if (name.StartsWith('.'))
                {
                    continue;
                }

                if (Directory.Exists(entry))
                {
                    if (depth < MaxDepth && !SkippedDirectories.Contains(name))
                    {
                        pending.Push((entry, depth + 1));
                    }

                    continue;
                }

                files.Add(Path.GetRelativePath(root, entry).Replace('\\', '/'));

                if (files.Count >= MaxFiles)
                {
                    break;
                }
            }
        }

        // Case-insensitive so the suggestion popup's grouping (name matches before
        // path matches) reads the way the user typed.
        return [.. files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// The composer's @-file ranking, shared by the chat and the Multi Agent composer: names that start with the query,
    /// then names that contain it, then paths that contain it. At most <paramref name="limit"/> rows.
    /// </summary>
    public static IEnumerable<string> Match(IReadOnlyList<string> files, string query, int limit = 12)
    {
        if (files is not { Count: > 0 })
        {
            yield break;
        }

        // One pass instead of three: each path's file name is taken once, each candidate
        // is bucketed into the strongest tier, and the first <limit> wins short-circuit the
        // rest of the index.
        var prefix = new List<string>();
        var nameContains = new List<string>();
        var pathContains = new List<string>();

        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            {
                // A full prefix tier makes the rest of the index irrelevant.
                if (prefix.Count < limit)
                {
                    prefix.Add(file);
                }

                continue;
            }

            if (name.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                nameContains.Add(file);
            }
            else if (file.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                pathContains.Add(file);
            }
        }

        foreach (var file in prefix)
        {
            yield return file;
        }

        foreach (var file in nameContains.Take(limit - Math.Min(prefix.Count, limit)))
        {
            yield return file;
        }

        var shown = prefix.Count + Math.Min(nameContains.Count, Math.Max(0, limit - prefix.Count));
        if (shown < limit)
        {
            foreach (var file in pathContains.Take(limit - shown))
            {
                yield return file;
            }
        }
    }
}