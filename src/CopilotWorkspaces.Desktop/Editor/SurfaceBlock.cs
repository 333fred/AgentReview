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

public sealed class DiffBlock(string title, IReadOnlyList<ProjectedDiffLine> lines) : SurfaceBlock(title)
{
    public IReadOnlyList<ProjectedDiffLine> Lines { get; } = lines;
    public int MaximumColumns { get; } = lines.Select(line => Math.Max(line.Left.Length, line.Right.Length))
        .DefaultIfEmpty(0).Max();
    public override int RowCount => Math.Max(1, Lines.Count);
    public override string GetRow(int row)
    {
        if (Lines.Count == 0)
        {
            return "No tracked changes against HEAD.";
        }

        var line = Lines[row];
        return line.IsHeader ? line.Left
            : line.LeftKind == DiffKind.Context && line.RightKind == DiffKind.Context ? $" {line.Left}"
            : $"{(line.LeftNumber.HasValue ? $"-{line.Left}" : "")}{(line.LeftNumber.HasValue && line.RightNumber.HasValue ? "\n" : "")}{(line.RightNumber.HasValue ? $"+{line.Right}" : "")}";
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
