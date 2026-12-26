namespace AgentReview.Core;

/// <summary>Keeps reads of checkout files inside the checkout.</summary>
public static class CheckoutPaths
{
    /// <summary>
    /// The full path of <paramref name="relativePath"/> under <paramref name="root"/>, or null when it leaves the
    /// checkout lexically or passes through a symbolic link or junction, which could point anywhere.
    /// </summary>
    public static string? Resolve(string root, string relativePath)
    {
        if (Combine(root, relativePath) is not { } full)
        {
            return null;
        }

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        for (var path = full; path.Length > fullRoot.Length; path = Path.GetDirectoryName(path)!)
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            if (info.Exists && info.LinkTarget is not null)
            {
                return null;
            }
        }

        return full;
    }

    /// <summary>
    /// The full path <see cref="Resolve"/> returns for <paramref name="relativePath"/>, computed without touching the
    /// disk, or null when it leaves the checkout lexically. Links aren't checked, so this only names files.
    /// </summary>
    public static string? Combine(string root, string relativePath)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
        var relative = Path.GetRelativePath(fullRoot, full);
        return Path.IsPathRooted(relative) || relative == ".." || relative == "."
            || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            ? null : full;
    }

    /// <summary>Reads a checkout file's text, failing when it's outside the checkout or larger than <paramref name="maximumBytes"/>.</summary>
    public static async Task<string> ReadTextAsync(
        string root, string relativePath, int maximumBytes, CancellationToken cancellationToken)
    {
        var bytes = await ReadBytesAsync(root, relativePath, maximumBytes, cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(new MemoryStream(bytes), System.Text.Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads a checkout file, failing when it's outside the checkout or larger than <paramref name="maximumBytes"/>.</summary>
    public static async Task<byte[]> ReadBytesAsync(
        string root, string relativePath, int maximumBytes, CancellationToken cancellationToken)
    {
        var full = Resolve(root, relativePath) ?? throw new IOException("The file is outside its checkout.");
        await using var stream = OpenRead(full);
        // Bound the read itself, not just the initial length: a running process may grow the file.
        var bytes = new byte[Math.Min(stream.Length, maximumBytes) + 1];
        var count = 0;
        while (count < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(count), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            count += read;
            if (count == bytes.Length && count <= maximumBytes)
            {
                Array.Resize(ref bytes, Math.Min(bytes.Length * 2, maximumBytes + 1));
            }
        }

        if (count > maximumBytes)
        {
            throw new IOException("This file is too large to show.");
        }

        Array.Resize(ref bytes, count);
        return bytes;
    }

    internal static FileStream OpenRead(string fullPath) =>
        new(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
}