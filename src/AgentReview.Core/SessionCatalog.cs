using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AgentReview.Core;

public sealed record CopilotSession(
    string Id, string Title, string Directory, string? Branch, DateTimeOffset UpdatedAt, bool IsActive)
{
    /// <summary>Whether the shown workspace pins this session rather than listing it as a recent one.</summary>
    public bool IsPinned { get; init; }

    /// <summary>The <c>owner/name</c> GitHub repository the Copilot CLI recorded for the session's checkout.</summary>
    public string? Repository { get; init; }

    /// <summary>
    /// The <c>host/repository-ID</c> that <see cref="Repository"/> named when the session was listed. In a fork's
    /// checkout this is the fork, while the checkout's catalog record is the upstream it reviews.
    /// </summary>
    public string? RecordedRepositoryId { get; init; }

    /// <summary>The open pull request whose head branch the session ran on.</summary>
    public int? PullRequest { get; init; }

    public string Detail => string.Join(" · ", new[]
        { PullRequest is { } number ? $"#{number}" : null, Branch, RelativeTime }.OfType<string>());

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

public abstract record SessionEntry;
public sealed record SessionMessage(bool IsAssistant, string Text) : SessionEntry;
public sealed record SessionThinking(DateTimeOffset? RecordedAt = null, string? Summary = null) : SessionEntry;
public sealed record SessionTool(string Title, bool? Succeeded = null, string? Name = null, string? Output = null)
    : SessionEntry;

/// <summary>Reads the Copilot CLI's local session state to find the sessions that ran in a workspace.</summary>
public sealed class SessionCatalog(string stateDirectory, Func<int, bool> isProcessRunning)
{
    public SessionCatalog(string stateDirectory) : this(stateDirectory, IsRunning)
    {
    }

    public static SessionCatalog CreateDefault() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot", "session-state"));

    /// <param name="roots">The workspace checkout and any linked worktrees, or null to discover all local sessions.</param>
    /// <param name="pinned">Session IDs to include wherever they ran.</param>
    public async Task<IReadOnlyList<CopilotSession>> ListAsync(
        IReadOnlyCollection<string>? roots, CancellationToken cancellationToken, IReadOnlySet<string>? pinned = null)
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
                || !(roots is null || pinned?.Contains(id) == true
                    || roots.Any(root => IsWithin(values.GetValueOrDefault("git_root") ?? cwd, root))))
            {
                continue;
            }

            var title = FirstLine(values.GetValueOrDefault("name"))
                ?? FirstLine(values.GetValueOrDefault("summary"))
                ?? $"Session {id[..Math.Min(8, id.Length)]}";
            var updated = values.GetValueOrDefault("updated_at") ?? values.GetValueOrDefault("created_at");
            var updatedAt = DateTimeOffset.TryParse(updated, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : DateTimeOffset.MinValue;
            sessions.Add(new(id, title, cwd, values.GetValueOrDefault("branch"), updatedAt, HasLiveLock(directory))
            {
                Repository = values.GetValueOrDefault("host_type") is null or "github" ? values.GetValueOrDefault("repository") : null,
            });
        }

        return sessions.OrderByDescending(session => session.IsActive)
            .ThenByDescending(session => session.UpdatedAt).ToArray();
    }

    public async Task<IReadOnlyList<SessionEntry>> ReadTranscriptAsync(
        CopilotSession session, CancellationToken cancellationToken)
    {
        if (session.Id.Length == 0 || !session.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            throw new InvalidDataException("Invalid Copilot session ID.");
        }

        var path = Path.Combine(stateDirectory, session.Id, "events.jsonl");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, useAsync: true);
        using var reader = new StreamReader(stream);
        var entries = new List<SessionEntry>();
        var tools = new Dictionary<string, int>(StringComparer.Ordinal);
        var thinkingIndex = -1;
        var summaries = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using var entry = JsonDocument.Parse(line);
            var root = entry.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String)
            {
                throw new JsonException("Invalid Copilot session event.");
            }

            var eventType = type.GetString();
            if (eventType is not ("user.message" or "assistant.message" or "tool.execution_start" or "tool.execution_complete"))
            {
                continue;
            }

            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("Copilot transcript event is missing its data.");
            }

            if (ReadText(data, "parentToolCallId") is not null)
            {
                continue;
            }

            if (eventType is "tool.execution_start" or "tool.execution_complete")
            {
                var callId = ReadText(data, "toolCallId");
                if (eventType == "tool.execution_start")
                {
                    if (callId is not null)
                    {
                        tools[callId] = entries.Count;
                    }

                    var name = ReadText(data, "toolName");
                    entries.Add(new SessionTool(ReadText(data, "toolTitle") ?? name ?? "Tool", Name: name));
                }
                else if (callId is not null && tools.Remove(callId, out var index) && entries[index] is SessionTool tool)
                {
                    entries[index] = tool with
                    {
                        Succeeded = data.TryGetProperty("success", out var success)
                            && success.ValueKind is JsonValueKind.True or JsonValueKind.False
                                ? success.GetBoolean() : null,
                        Output = ReadToolOutput(data),
                    };
                }

                continue;
            }

            var isAssistant = eventType == "assistant.message";
            if (!isAssistant)
            {
                thinkingIndex = -1;
                summaries.Clear();
            }
            else if (HasText(data, "reasoningText") || HasText(data, "reasoningOpaque")
                || data.TryGetProperty("reasoningBlocks", out var blocks)
                    && blocks.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                var summary = ReadThinkingSummary(data);
                if (thinkingIndex < 0)
                {
                    var recordedAt = root.TryGetProperty("timestamp", out var timestamp)
                        && timestamp.ValueKind == JsonValueKind.String
                        && timestamp.TryGetDateTimeOffset(out var time) ? time : (DateTimeOffset?)null;
                    thinkingIndex = entries.Count;
                    entries.Add(new SessionThinking(recordedAt, summary));
                    if (summary is not null)
                    {
                        summaries.Add(summary);
                    }
                }
                else if (summary is not null && summaries.Add(summary) && entries[thinkingIndex] is SessionThinking thinking)
                {
                    entries[thinkingIndex] = thinking with
                    {
                        Summary = thinking.Summary is { } previous ? $"{previous}\n\n{summary}" : summary,
                    };
                }
            }

            if (ReadText(data, "content") is { } text)
            {
                entries.Add(new SessionMessage(isAssistant, text));
            }
        }

        return entries;
    }

    private static bool HasText(JsonElement data, string key) =>
        data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && !value.ValueEquals(""u8);

    private static string? ReadText(JsonElement data, string key)
    {
        if (!data.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new JsonException($"Copilot transcript field '{key}' is not text.");
        }

        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static string? ReadThinkingSummary(JsonElement data)
    {
        if (!data.TryGetProperty("reasoningBlocks", out var reasoning) || reasoning.ValueKind != JsonValueKind.Object
            || !reasoning.TryGetProperty("blocks", out var blocks) || blocks.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var parts = blocks.EnumerateArray()
            .Where(block => block.ValueKind == JsonValueKind.Object && block.TryGetProperty("summary", out var summary)
                && summary.ValueKind == JsonValueKind.Array)
            .SelectMany(block => ReadTextParts(block.GetProperty("summary"), "summary_text")).ToArray();
        return parts.Length == 0 ? null : string.Join("\n\n", parts);
    }

    private static string? ReadToolOutput(JsonElement data)
    {
        string? output = null;
        if (data.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object)
        {
            output = ReadText(result, "detailedContent");
            if (output is null && result.TryGetProperty("contents", out var contents) && contents.ValueKind == JsonValueKind.Array)
            {
                var parts = ReadTextParts(contents, "text").ToArray();
                output = parts.Length == 0 ? null : string.Join('\n', parts);
            }

            output ??= ReadText(result, "content");
        }

        var errorMessage = data.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
            ? ReadText(error, "message") : null;
        return errorMessage is null || errorMessage == output ? output
            : output is null ? errorMessage : $"{errorMessage}\n\n{output}";
    }

    private static IEnumerable<string> ReadTextParts(JsonElement parts, string type)
    {
        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object && ReadText(part, "type") == type && ReadText(part, "text") is { } text)
            {
                yield return text;
            }
        }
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
