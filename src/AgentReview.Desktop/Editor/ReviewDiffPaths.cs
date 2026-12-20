using System.Text;

namespace AgentReview.Desktop.Editor;

public enum FileChange { Modified, Added, Deleted, Renamed, Copied }

internal static class ReviewDiffPaths
{
    public static string DisplayPath(DiffBlock block) => DisplayPath(block.Metadata) ?? block.Title;

    public static string? SidePath(DiffBlock block, bool right) => SidePath(block.Metadata, right);

    public static string? DisplayPath(IReadOnlyList<string> metadata) =>
        SidePath(metadata, right: true) ?? SidePath(metadata, right: false)
            ?? HeaderValue(metadata, "rename to ") ?? HeaderValue(metadata, "copy to ") ?? UnchangedPath(metadata);

    /// <summary>The decoded path a file that survives the change has at the head, including patches with no hunks.</summary>
    public static string? HeadPath(DiffBlock block) =>
        SidePath(block.Metadata, right: true) ?? HeaderValue(block.Metadata, "rename to ")
            ?? HeaderValue(block.Metadata, "copy to ") ?? UnchangedPath(block.Metadata);

    private static string? UnchangedPath(IReadOnlyList<string> metadata)
    {
        // Binary and mode-only patches may have no side markers. Without a rename/copy
        // the two spellings in the file header have the same length, even with spaces.
        const string prefix = "diff --git ";
        if (metadata.Count > 0 && metadata[0].StartsWith(prefix, StringComparison.Ordinal))
        {
            var pair = metadata[0].AsSpan(prefix.Length);
            var separator = pair.Length / 2;
            if (pair.Length % 2 == 1 && pair[separator] == ' ')
            {
                var left = StripSide(Decode(pair[..separator]), "a/");
                var right = StripSide(Decode(pair[(separator + 1)..]), "b/");
                if (right is not null && left == right)
                {
                    return right;
                }
            }
        }

        return null;
    }

    public static string? SidePath(IReadOnlyList<string> metadata, bool right) =>
        StripSide(HeaderValue(metadata, right ? "+++ " : "--- "), right ? "b/" : "a/");

    public static FileChange Change(DiffBlock block) =>
        block.Metadata.Any(line => line.StartsWith("new file mode ", StringComparison.Ordinal)) ? FileChange.Added
        : block.Metadata.Any(line => line.StartsWith("deleted file mode ", StringComparison.Ordinal)) ? FileChange.Deleted
        : block.Metadata.Any(line => line.StartsWith("rename from ", StringComparison.Ordinal)) ? FileChange.Renamed
        : block.Metadata.Any(line => line.StartsWith("copy from ", StringComparison.Ordinal)) ? FileChange.Copied
        : FileChange.Modified;

    /// <summary>The source path of a rename or copy.</summary>
    public static string? OriginalPath(DiffBlock block) =>
        HeaderValue(block.Metadata, "rename from ") ?? HeaderValue(block.Metadata, "copy from ");

    /// <summary>Describes a file change that has no text hunks to show.</summary>
    public static string EmptyChange(IReadOnlyList<string> metadata) =>
        metadata.Any(line => line.StartsWith("Binary files ", StringComparison.Ordinal)
            || line.StartsWith("GIT binary patch", StringComparison.Ordinal)) ? "Binary file changed."
        : metadata.Any(line => line.StartsWith("rename from ", StringComparison.Ordinal)) ? "File renamed without content changes."
        : metadata.Any(line => line.StartsWith("copy from ", StringComparison.Ordinal)) ? "File copied without content changes."
        : metadata.Any(line => line.StartsWith("new file mode ", StringComparison.Ordinal)) ? "Empty file added."
        : metadata.Any(line => line.StartsWith("deleted file mode ", StringComparison.Ordinal)) ? "Empty file deleted."
        : metadata.Any(line => line.StartsWith("new mode ", StringComparison.Ordinal)) ? "File mode changed."
        : "No content changes.";

    private static string? StripSide(string? value, string side) =>
        value?.StartsWith(side, StringComparison.Ordinal) == true ? value[side.Length..] : null;

    private static string? HeaderValue(IReadOnlyList<string> metadata, string prefix)
    {
        foreach (var line in metadata)
        {
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                var path = line.AsSpan(prefix.Length);
                return Decode(prefix is "+++ " or "--- " ? path.TrimEnd('\t') : path);
            }
        }

        return null;
    }

    private static string Decode(ReadOnlySpan<char> path)
    {
        if (path.Length <= 1 || path[0] != '"' || path[^1] != '"')
        {
            return path.ToString();
        }

        var decoded = new StringBuilder();
        var escapedBytes = new List<byte>();
        for (var i = 1; i < path.Length - 1; i++)
        {
            var c = path[i];
            if (c == '\\' && i + 1 < path.Length - 1)
            {
                c = path[++i];
                if (c is >= '0' and <= '3' && i + 2 < path.Length - 1
                    && path[i + 1] is >= '0' and <= '7' && path[i + 2] is >= '0' and <= '7')
                {
                    escapedBytes.Add((byte)(((c - '0') << 6) | ((path[i + 1] - '0') << 3) | (path[i + 2] - '0')));
                    i += 2;
                    continue;
                }

                c = c switch
                {
                    'a' => '\a', 'b' => '\b', 't' => '\t', 'n' => '\n',
                    'v' => '\v', 'f' => '\f', 'r' => '\r', _ => c,
                };
            }

            FlushBytes();
            decoded.Append(c);
        }

        FlushBytes();
        return decoded.ToString();

        void FlushBytes()
        {
            if (escapedBytes.Count > 0)
            {
                decoded.Append(Encoding.UTF8.GetString(escapedBytes.ToArray()));
                escapedBytes.Clear();
            }
        }
    }
}
