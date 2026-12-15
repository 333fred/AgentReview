using CopilotWorkspaces.Core;

namespace CopilotWorkspaces.Desktop.Editor;

public static class DocumentComposition
{
    public static IReadOnlyList<SurfaceBlock> Transcript(
        IReadOnlyList<SessionEntry> entries, CancellationToken cancellationToken = default)
    {
        var blocks = new List<SurfaceBlock>();
        var inAssistantTurn = false;
        for (var i = 0; i < entries.Count;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = blocks.Count;
            var entry = entries[i++];
            var isAssistant = entry is not SessionMessage { IsAssistant: false };
            var speaker = isAssistant && !inAssistantTurn ? "Copilot" : null;
            if (entry is SessionMessage message)
            {
                AddMessage(message);
            }
            else
            {
                var start = i - 1;
                while (i < entries.Count && entries[i] is not SessionMessage)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    i++;
                }

                AddActivityGroup(start, i);
            }

            if (blocks.Count > first && blocks[first].Transcript is { } appearance)
            {
                blocks[first].Transcript = appearance with { Speaker = speaker, StartsUserMessage = !isAssistant };
                if (!isAssistant && blocks[^1].Transcript is { } tail)
                {
                    blocks[^1].Transcript = tail with { EndsUserMessage = true };
                }

                inAssistantTurn = isAssistant;
            }
        }

        return blocks;

        void AddActivityGroup(int start, int end)
        {
            var children = new List<SurfaceBlock>();
            var toolCount = 0;
            var hasThinking = false;
            for (var i = start; i < end; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (entries[i])
                {
                    case SessionThinking thinking:
                        hasThinking = true;
                        var thinkingTitle = thinking.RecordedAt is { } time
                            ? $"Thinking at {time.ToLocalTime():T}" : "Thinking";
                        children.Add(new ActivityBlock(thinkingTitle, 1,
                            [Detail(thinking.Summary ?? "No thinking summary was recorded.")]));
                        break;
                    case SessionTool tool:
                        toolCount++;
                        var status = tool.Succeeded switch { true => "Completed", false => "Failed", null => "Started" };
                        var toolTitle = $"{status}: {tool.Title}";
                        if (tool.Name is { } name && name != tool.Title)
                        {
                            toolTitle += $" ({name})";
                        }

                        SurfaceBlock output = tool.Output is { } text
                            ? new CodeBlock("", text) { Transcript = new(null, Depth: 2, IsOutput: true) }
                            : Detail(tool.Succeeded is null ? "No result was recorded." : "No text output was recorded.");
                        children.Add(new ActivityBlock(toolTitle, 1, [output]));
                        break;
                }
            }

            if (children.Count == 0)
            {
                return;
            }

            var toolSummary = toolCount == 1 ? "1 tool call" : $"{toolCount} tool calls";
            var title = toolCount == 0 ? "Thinking"
                : hasThinking ? $"Thinking · {toolSummary}" : toolSummary;
            blocks.Add(new ActivityBlock(title, 0, children));

            static ProseBlock Detail(string text) => new("", text) { Transcript = new(null, Depth: 2, IsOutput: true) };
        }

        void AddMessage(SessionMessage message)
        {
            var appearance = new TranscriptAppearance(null, IsUser: !message.IsAssistant);
            var lines = message.Text.ReplaceLineEndings("\n").Split('\n');
            var start = 0;
            for (var i = 0; i < lines.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fenceLength = FenceLength(lines[i], out var marker, out var info);
                if (fenceLength < 3 || (marker == '`' && info.Contains('`')))
                {
                    continue;
                }

                AddProse(start, i);
                var codeTitle = info.Trim().ToString();
                var firstCodeLine = ++i;
                while (i < lines.Length)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (FenceLength(lines[i], out var close, out var trailing) >= fenceLength
                        && close == marker && trailing.Trim().IsEmpty)
                    {
                        break;
                    }

                    i++;
                }

                blocks.Add(new CodeBlock(codeTitle.Length == 0 ? "Code" : codeTitle,
                    string.Join('\n', lines.AsSpan(firstCodeLine, i - firstCodeLine))) { Transcript = appearance });
                start = i + 1;
            }

            AddProse(start, lines.Length);

            void AddProse(int first, int end)
            {
                if (first >= end)
                {
                    return;
                }

                var prose = string.Join('\n', lines.AsSpan(first, end - first)).Trim('\n');
                if (!string.IsNullOrWhiteSpace(prose))
                {
                    blocks.Add(new ProseBlock("", prose) { Transcript = appearance });
                }
            }
        }
    }

    public static IReadOnlyList<DiffBlock> Review(
        IReadOnlyList<DiffRow> rows, CancellationToken cancellationToken = default)
    {
        const string fileHeader = "diff --git ";
        var blocks = new List<DiffBlock>();
        var slice = new List<DiffRow>();
        var title = "Diff";
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (row.Kind == DiffKind.Header && row.Text.StartsWith(fileHeader, StringComparison.Ordinal))
            {
                Flush();
                title = row.Text[fileHeader.Length..];
            }

            slice.Add(row);
        }

        Flush();
        return blocks;

        void Flush()
        {
            if (slice.Count > 0)
            {
                var hunks = slice.FindIndex(row => row.Kind != DiffKind.Header
                    || row.Text.StartsWith("@@", StringComparison.Ordinal));
                if (hunks < 0)
                {
                    hunks = slice.Count;
                }

                var metadata = slice.Take(hunks).Select(row => row.Text).ToArray();
                blocks.Add(new DiffBlock(ReviewDiffPaths.DisplayPath(metadata) ?? title,
                    DiffProjection.Split(slice[hunks..], cancellationToken), metadata,
                    ReviewDiffPaths.EmptyChange(metadata)));
                slice.Clear();
            }
        }
    }

    private static int FenceLength(ReadOnlySpan<char> line, out char marker, out ReadOnlySpan<char> info)
    {
        var rest = line.TrimStart(' ');
        var length = 0;
        marker = !rest.IsEmpty && line.Length - rest.Length <= 3 ? rest[0] : '\0';
        if (marker is '`' or '~')
        {
            while (length < rest.Length && rest[length] == marker)
            {
                length++;
            }
        }

        info = rest[length..];
        return length;
    }
}
