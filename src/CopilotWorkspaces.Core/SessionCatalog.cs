using System.Globalization;
using System.Text;

namespace CopilotWorkspaces.Core;

public sealed record CopilotSession(
    string Id, string Title, string Directory, string? Branch, DateTimeOffset UpdatedAt, bool IsActive)
{
    public string Detail => Branch is null ? RelativeTime : $"{Branch} · {RelativeTime}";

    public string RelativeTime
    {
        get
        {
            var age = DateTimeOffset.UtcNow - UpdatedAt;
            return age.TotalMinutes < 1 ? "just now"
                : age.TotalHours < 1 ? $"{(int)age.TotalMinutes}m ago"
                : age.TotalDays < 1 ? $"{(int)age.TotalHours}h ago"
                : age.TotalDays < 30 ? $"{(int)age.TotalDays}d ago"
                : UpdatedAt.ToLocalTime().ToString("MMM d, yyyy", CultureInfo.CurrentCulture);
        }
    }
}

/// <summary>Reads the Copilot CLI's local session state to find the sessions that ran in a workspace.</summary>
public sealed class SessionCatalog(string stateDirectory, Func<int, bool> isProcessRunning)
{
    public SessionCatalog(string stateDirectory) : this(stateDirectory, IsRunning)
    {
    }

    public static SessionCatalog CreateDefault() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot", "session-state"));

    /// <param name="roots">The workspace checkout and any linked worktrees.</param>
    public async Task<IReadOnlyList<CopilotSession>> ListAsync(
        IReadOnlyCollection<string> roots, CancellationToken cancellationToken)
    {
        string[] directories;
        try
        {
            directories = Directory.GetDirectories(stateDirectory);
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }

        var sessions = new List<CopilotSession>();
        foreach (var directory in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string text;
            try
            {
                text = await File.ReadAllTextAsync(Path.Combine(directory, "workspace.yaml"), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException
                or UnauthorizedAccessException)
            {
                continue;
            }

            var values = ParseTopLevel(text);
            if (!values.TryGetValue("id", out var id) || !values.TryGetValue("cwd", out var cwd)
                || !roots.Any(root => IsWithin(values.GetValueOrDefault("git_root") ?? cwd, root)))
            {
                continue;
            }

            var title = FirstLine(values.GetValueOrDefault("name"))
                ?? FirstLine(values.GetValueOrDefault("summary"))
                ?? $"Session {id[..Math.Min(8, id.Length)]}";
            var updated = values.GetValueOrDefault("updated_at") ?? values.GetValueOrDefault("created_at");
            var updatedAt = DateTimeOffset.TryParse(updated, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : DateTimeOffset.MinValue;
            sessions.Add(new(id, title, cwd, values.GetValueOrDefault("branch"), updatedAt, HasLiveLock(directory)));
        }

        return sessions.OrderByDescending(session => session.IsActive)
            .ThenByDescending(session => session.UpdatedAt).ToArray();
    }

    private bool HasLiveLock(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "inuse.*.lock"))
        {
            var name = Path.GetFileName(file);
            if (int.TryParse(name.AsSpan(6, name.Length - 11), NumberStyles.None, CultureInfo.InvariantCulture,
                    out var pid) && isProcessRunning(pid))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsWithin(string path, string root)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        path = Path.TrimEndingDirectorySeparator(path);
        root = Path.TrimEndingDirectorySeparator(root);
        return path.Equals(root, comparison)
            || (path.StartsWith(root, comparison) && path[root.Length] is '/' or '\\');
    }

    private static string? FirstLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.AsSpan().Trim();
        var newline = text.IndexOfAny('\r', '\n');
        return (newline < 0 ? text : text[..newline]).Trim().ToString();
    }

    /// <summary>Parses the top-level scalar keys that the Copilot CLI writes to workspace.yaml.</summary>
    internal static Dictionary<string, string> ParseTopLevel(string yaml)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var lines = yaml.ReplaceLineEndings("\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var colon = line.IndexOf(':');
            if (line.Length == 0 || char.IsWhiteSpace(line[0]) || line[0] == '#' || colon <= 0)
            {
                continue;
            }

            var key = line[..colon];
            var raw = line[(colon + 1)..].Trim();
            if (raw.Length > 0 && raw[0] is '|' or '>')
            {
                var block = new StringBuilder();
                while (i + 1 < lines.Length && (lines[i + 1].Length == 0 || char.IsWhiteSpace(lines[i + 1][0])))
                {
                    block.Append(raw[0] == '>' && block.Length > 0 ? " " : block.Length > 0 ? "\n" : "")
                        .Append(lines[++i].Trim());
                }

                values[key] = block.ToString().Trim();
            }
            else if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'')
            {
                values[key] = raw[1..^1].Replace("''", "'", StringComparison.Ordinal);
            }
            else if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
            {
                values[key] = Unescape(raw.AsSpan(1, raw.Length - 2));
            }
            else if (raw is not ("" or "null" or "~"))
            {
                values[key] = raw;
            }
        }

        return values;
    }

    private static string Unescape(ReadOnlySpan<char> text)
    {
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                builder.Append(text[++i] switch { 'n' => '\n', 't' => '\t', var other => other });
            }
            else
            {
                builder.Append(text[i]);
            }
        }

        return builder.ToString();
    }
}
