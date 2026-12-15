using CopilotWorkspaces.Core;
using CopilotWorkspaces.Core.Text;

namespace CopilotWorkspaces.Desktop.Editor;

internal sealed record TranscriptAppearance(
    string? Speaker, bool IsUser = false, int Depth = 0, bool IsOutput = false,
    bool StartsUserMessage = false, bool EndsUserMessage = false);

public abstract class SurfaceBlock(string title)
{
    public string Title { get; } = title;
    public bool IsCollapsed { get; set; }
    internal TranscriptAppearance? Transcript { get; set; }
    public abstract int RowCount { get; }
    public abstract string GetRow(int row);
}

internal sealed class ActivityBlock : SurfaceBlock
{
    public ActivityBlock(string title, int depth, IReadOnlyList<SurfaceBlock> children) : base(title)
    {
        Children = children;
        Transcript = new(null, Depth: depth);
        IsCollapsed = true;
    }

    public IReadOnlyList<SurfaceBlock> Children { get; }
    public override int RowCount => 1;
    public override string GetRow(int row) => Title;
}

public sealed class CodeBlock : SurfaceBlock
{
    public CodeBlock(string title, string text) : base(title)
    {
        Document = new(text);
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            MaximumColumns = Math.Max(MaximumColumns, line.Length);
        }
    }

    private CodeBlock(string title, CodeBlock source, int maximumRows) : base(title)
    {
        Document = source.Document;
        MaximumColumns = source.MaximumColumns;
        MaximumRows = maximumRows;
    }

    public VersionedDocument Document { get; }
    public int MaximumColumns { get; }
    public int MaximumRows { get; } = int.MaxValue;
    public override int RowCount => Math.Min(Document.LineCount, MaximumRows);
    public CodeBlock Excerpt(int rows) => new(
        $"{Title}  /  first {Math.Min(rows, RowCount)} of {RowCount:N0} lines", this, rows);
    public override string GetRow(int row)
    {
        var line = Document.GetLineByNumber(row + 1);
        return Document.GetText(line.Offset, line.Length);
    }
}

public sealed class DiffBlock(string title, IReadOnlyList<ProjectedDiffLine> lines,
    IReadOnlyList<string>? metadata = null, string emptyText = "No tracked changes against HEAD.") : SurfaceBlock(title)
{
    private int _wrapColumns = -1;
    private int _fullColumns = -1;
    private int[] _rowTops = [];

    internal DiffHighlight? Highlight { get; set; }

    /// <summary>File-level patch lines (paths, modes, renames) that precede the first hunk and aren't displayed.</summary>
    public IReadOnlyList<string> Metadata { get; } = metadata ?? [];
    public IReadOnlyList<ProjectedDiffLine> Lines { get; private set; } = lines;
    public bool IsWholeFile { get; private set; }
    public override int RowCount => Math.Max(1, Lines.Count);

    internal void ShowWholeFile(IReadOnlyList<ProjectedDiffLine> lines)
    {
        Lines = lines;
        IsWholeFile = true;
        Highlight = null;
        _wrapColumns = -1;
    }

    /// <summary>Visual-line offsets of each row when sides wrap at <paramref name="columns"/> and full-width rows at <paramref name="fullColumns"/>; the last entry is the total.</summary>
    internal int[] RowTops(int columns, int fullColumns)
    {
        if (columns != _wrapColumns || fullColumns != _fullColumns)
        {
            var tops = new int[RowCount + 1];
            for (var row = 0; row < RowCount; row++)
            {
                tops[row + 1] = tops[row] + VisualLines(row, columns, fullColumns);
            }

            _rowTops = tops;
            _wrapColumns = columns;
            _fullColumns = fullColumns;
        }

        return _rowTops;
    }

    private int VisualLines(int row, int columns, int fullColumns)
    {
        if (Lines.Count == 0 || Lines[row].IsHeader)
        {
            return TextWrap.Segments(GetRow(row), fullColumns).Count;
        }

        var line = Lines[row];
        return Math.Max(TextWrap.Segments(line.Left, columns).Count, TextWrap.Segments(line.Right, columns).Count);
    }

    public override string GetRow(int row)
    {
        if (Lines.Count == 0)
        {
            return emptyText;
        }

        var line = Lines[row];
        return line.IsHeader ? line.Left
            : line.LeftKind == DiffKind.Context && line.RightKind == DiffKind.Context ? $" {line.Left}"
            : $"{(line.LeftNumber.HasValue ? $"-{line.Left}" : "")}{(line.LeftNumber.HasValue && line.RightNumber.HasValue ? "\n" : "")}{(line.RightNumber.HasValue ? $"+{line.Right}" : "")}";
    }
}

internal static class TextWrap
{
    public const int TabWidth = 4;

    /// <summary>Greedy monospace wrap that prefers breaking after whitespace and never splits a surrogate pair.</summary>
    public static List<(int Start, int Length)> Segments(string text, int columns)
    {
        columns = Math.Max(1, columns);
        var segments = new List<(int Start, int Length)>();
        var start = 0;
        while (true)
        {
            var column = 0;
            var index = start;
            var lastBreak = -1;
            while (index < text.Length)
            {
                var width = text[index] == '\t' ? TabWidth : 1;
                if (column + width > columns && index > start)
                {
                    break;
                }

                column += width;
                index += char.IsHighSurrogate(text[index]) && index + 1 < text.Length ? 2 : 1;
                if (text[index - 1] is ' ' or '\t')
                {
                    lastBreak = index;
                }
            }

            if (index >= text.Length)
            {
                segments.Add((start, text.Length - start));
                return segments;
            }

            var end = lastBreak > start ? lastBreak : index;
            segments.Add((start, end - start));
            start = end;
        }
    }
}

public sealed class ProseBlock(string title, string text) : SurfaceBlock(title)
{
    public VersionedDocument Document { get; } = new(text);
    public override int RowCount => 1;
    public override string GetRow(int row) => Document.Text;
}

public sealed class DraftBlock(string title, string text = "") : SurfaceBlock(title)
{
    public VersionedDocument Document { get; } = new(text);
    public double EditorHeight { get; set; } = 128;
    public override int RowCount => 1;
    public override string GetRow(int row) => Document.Text;
}
