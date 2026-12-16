namespace CopilotWorkspaces.Core;

/// <summary>A row in a flattened directory tree. <see cref="Item"/> is the caller's index for file rows.</summary>
public sealed record PathTreeRow(string Path, string Name, int Depth, bool IsDirectory, bool IsExpanded, int Item);

public static class PathTree
{
    /// <summary>
    /// Flattens '/'-separated paths into directory and file rows, directories first, with single-child
    /// directory chains merged into one row. Rows under a collapsed directory are omitted unless
    /// <paramref name="expandAll"/> is set, which callers use while filtering.
    /// </summary>
    public static IReadOnlyList<PathTreeRow> Flatten(
        IReadOnlyList<string> paths, IReadOnlySet<string> collapsed, bool expandAll = false)
    {
        var root = new Node("", "");
        for (var i = 0; i < paths.Count; i++)
        {
            var node = root;
            var parts = paths[i].Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var p = 0; p < parts.Length - 1; p++)
            {
                var path = string.Join('/', parts.AsSpan(0, p + 1).ToArray());
                if (!node.Directories.TryGetValue(parts[p], out var child))
                {
                    node.Directories.Add(parts[p], child = new(parts[p], path));
                }

                node = child;
            }

            node.Files.Add((parts.Length == 0 ? paths[i] : parts[^1], paths[i], i));
        }

        var rows = new List<PathTreeRow>();
        Add(root, 0);
        return rows;

        void Add(Node node, int depth)
        {
            foreach (var directory in node.Directories.Values.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                var merged = directory;
                var name = merged.Name;
                while (merged.Files.Count == 0 && merged.Directories.Count == 1)
                {
                    merged = merged.Directories.Values.Single();
                    name += "/" + merged.Name;
                }

                var expanded = expandAll || !collapsed.Contains(merged.Path);
                rows.Add(new(merged.Path, name, depth, true, expanded, -1));
                if (expanded)
                {
                    Add(merged, depth + 1);
                }
            }

            foreach (var (name, path, item) in node.Files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            {
                rows.Add(new(path, name, depth, false, false, item));
            }
        }
    }

    private sealed class Node(string name, string path)
    {
        public string Name { get; } = name;
        public string Path { get; } = path;
        public SortedDictionary<string, Node> Directories { get; } = new(StringComparer.Ordinal);
        public List<(string Name, string Path, int Item)> Files { get; } = [];
    }
}
