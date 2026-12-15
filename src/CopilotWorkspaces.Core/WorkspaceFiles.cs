using System.Text;

namespace CopilotWorkspaces.Core;

public sealed record WorkspaceFile(string Path, string Text, IReadOnlyList<DiffRow> Changes, string? DiffError = null);

public sealed class WorkspaceFiles(RunCommand run)
{
    public const int MaximumFileBytes = 2 * 1024 * 1024;

    public WorkspaceFiles() : this(CommandRunner.RunAsync)
    {
    }

    public async Task<IReadOnlyList<string>> ListAsync(string root, CancellationToken cancellationToken)
    {
        var output = await run(root, "git",
            ["ls-files", "-z", "--cached", "--others", "--exclude-standard"], cancellationToken).ConfigureAwait(false);
        return output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task<WorkspaceFile> OpenAsync(string root, string path, CancellationToken cancellationToken)
    {
        var fullRoot = System.IO.Path.GetFullPath(root);
        var fullPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(fullRoot, path));
        var relative = System.IO.Path.GetRelativePath(fullRoot, fullPath);
        if (System.IO.Path.IsPathRooted(relative) || relative == ".."
            || relative.StartsWith($"..{System.IO.Path.DirectorySeparatorChar}", StringComparison.Ordinal))
        {
            throw new IOException("Select a file within the workspace.");
        }

        await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > MaximumFileBytes)
        {
            throw new IOException("The composition prototype opens text files up to 2 MiB.");
        }

        // Bound the read as well as the initial length: a running process may grow the file.
        var bytes = new byte[MaximumFileBytes + 1];
        var count = 0;
        while (count < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(count), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            count += read;
        }

        if (count > MaximumFileBytes)
        {
            throw new IOException("The composition prototype opens text files up to 2 MiB.");
        }

        using var reader = new StreamReader(new MemoryStream(bytes, 0, count), Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true);
        var text = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        if (text.Contains('\0'))
        {
            throw new IOException("This file is binary; the composition prototype displays text only.");
        }

        try
        {
            var diff = await run(fullRoot, "git",
                ["--literal-pathspecs", "diff", "--no-ext-diff", "--no-textconv", "--color=never", "HEAD", "--", relative],
                cancellationToken).ConfigureAwait(false);
            return new(path, text, DiffProjection.Parse(diff, cancellationToken));
        }
        catch (CommandException error)
        {
            return new(path, text, [], error.Message);
        }
    }
}
