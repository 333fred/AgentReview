using CopilotWorkspaces.Core;
using CopilotWorkspaces.Core.Text;

namespace CopilotWorkspaces.Desktop.Editor;

internal sealed record TranscriptAppearance(
    string? Speaker, bool IsUser = false, int Depth = 0, bool IsOutput = false,
    bool StartsUserMessage = false, bool EndsUserMessage = false);

public abstract class SurfaceBlock(string title)
{
    public string Title { get; internal set; } = title;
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

    /// <summary>An editable checkout file: its document is the file's text and <c>:w</c> saves it.</summary>
    public CodeBlock(LocalTextFile file) : this(file.Path, file.Text)
    {
        File = file;
        SavedRevision = Document.Revision;
    }

    public VersionedDocument Document { get; }
    public int MaximumColumns { get; internal set; }
    public int MaximumRows { get; } = int.MaxValue;

    /// <summary>The checkout file this block edits, or null when it's read-only.</summary>
    public LocalTextFile? File { get; }

    /// <summary>The document revision that matches the file on disk.</summary>
    public long SavedRevision { get; internal set; }

    public bool IsEditable => File is not null;

    /// <summary>True when the text differs from the file as loaded or last saved, including after undoing back to it.</summary>
    public bool IsDirty
    {
        get
        {
            if (File is null || Document.Revision == SavedRevision)
                return false;
            if (_dirtyRevision != Document.Revision)
            {
                _dirtyRevision = Document.Revision;
                _dirty = Document.TextLength != File.Text.Length || Document.Text != File.Text;
            }

            return _dirty;
        }
    }

    private long _dirtyRevision = -1;
    private bool _dirty;
    public override int RowCount => Math.Min(Document.LineCount, MaximumRows);
    public CodeBlock Excerpt(int rows) => new(
        $"{Title}  /  first {Math.Min(rows, RowCount)} of {RowCount:N0} lines", this, rows);
    public override string GetRow(int row)
    {
        var line = Document.GetLineByNumber(row + 1);
        return Document.GetText(line.Offset, line.Length);
    }
}

/// <summary>How diff blocks present their rows. Changed-only folds unchanged runs; inline stacks removed and added lines.</summary>
public sealed record DiffViewOptions(bool ChangedOnly = false, bool Inline = false)
{
    public const int Context = 3;
}

public sealed class DiffBlock(string title, IReadOnlyList<ProjectedDiffLine> lines,
    IReadOnlyList<string>? metadata = null, string emptyText = "No tracked changes against HEAD.") : SurfaceBlock(title)
{
    private int _wrapColumns = -1;
    private int _fullColumns = -1;
    private int _inlineColumns = -1;
    private int[] _rowTops = [];
    private IReadOnlyList<ProjectedDiffLine>? _lines;
    private (int Source, int Side)[] _sources = [];

    internal DiffHighlight? Highlight { get; set; }

    /// <summary>Maps this diff's right side to the pull request head when it shows a worktree's uncommitted changes.</summary>
    internal HeadAnchors? Anchors { get; set; }

    /// <summary>File-level patch lines (paths, modes, renames) that precede the first hunk and aren't displayed.</summary>
    public IReadOnlyList<string> Metadata { get; } = metadata ?? [];

    /// <summary>The paired lines of the file or patch, independent of <see cref="View"/>; syntax spans index these.</summary>
    public IReadOnlyList<ProjectedDiffLine> SourceLines { get; private set; } = lines;

    /// <summary>The rows as displayed under <see cref="View"/>. Inline rows carry only one side unless unchanged.</summary>
    public IReadOnlyList<ProjectedDiffLine> Lines => _lines ??= Project();
    public bool IsWholeFile { get; private set; }
    public DiffViewOptions View { get; private set; } = new();
    public bool IsInline => View.Inline;
    public override int RowCount => Math.Max(1, Lines.Count);

    internal void ShowWholeFile(IReadOnlyList<ProjectedDiffLine> lines)
    {
        SourceLines = lines;
        IsWholeFile = true;
        Highlight = null;
        Invalidate();
    }

    internal void SetView(DiffViewOptions view)
    {
        if (view != View)
        {
            View = view;
            Invalidate();
        }
    }

    /// <summary>The syntax spans for a displayed row's side (0 left, 1 right).</summary>
    internal IReadOnlyList<SyntaxSpan>? Syntax(int row, int side)
    {
        _ = Lines;
        if (Highlight is not { } highlight || row >= _sources.Length || _sources[row].Source < 0)
        {
            return null;
        }

        return (side == 0 ? highlight.Left : highlight.Right).GetValueOrDefault(_sources[row].Source);
    }

    /// <summary>The source line a displayed row comes from, or -1 for a folded gap.</summary>
    internal int SourceRow(int row)
    {
        _ = Lines;
        return row < _sources.Length ? _sources[row].Source : -1;
    }

    /// <summary>The displayed row closest to a source line, for keeping position across view changes.</summary>
    internal int DisplayRow(int sourceRow)
    {
        _ = Lines;
        for (var row = 0; row < _sources.Length; row++)
        {
            if (_sources[row].Source >= sourceRow)
            {
                return row;
            }
        }

        return Math.Max(0, _sources.Length - 1);
    }

    private void Invalidate()
    {
        _lines = null;
        _wrapColumns = -1;
    }

    private List<ProjectedDiffLine> Project()
    {
        var source = SourceLines;
        // A file without changed lines (a pure rename, say) stays whole rather than folding away.
        var fold = View.ChangedOnly && source.Any(line => !IsUnchanged(line));
        var keep = new bool[source.Count];
        for (var i = 0; i < source.Count; i++)
        {
            if (!fold || !IsUnchanged(source[i]))
            {
                for (var k = Math.Max(0, i - (fold ? DiffViewOptions.Context : 0));
                     k <= Math.Min(source.Count - 1, i + (fold ? DiffViewOptions.Context : 0)); k++)
                {
                    keep[k] = true;
                }
            }
        }

        var result = new List<ProjectedDiffLine>(source.Count);
        var sources = new List<(int, int)>(source.Count);
        var hidden = 0;
        var removed = new List<int>();
        var added = new List<int>();
        for (var i = 0; i < source.Count; i++)
        {
            if (!keep[i])
            {
                hidden++;
                continue;
            }

            if (hidden > 0)
            {
                AddGap();
            }

            var line = source[i];
            if (View.Inline && !line.IsHeader && !IsUnchanged(line))
            {
                if (line.LeftNumber.HasValue)
                {
                    removed.Add(i);
                }

                if (line.RightNumber.HasValue)
                {
                    added.Add(i);
                }

                continue;
            }

            FlushInline();
            result.Add(line);
            sources.Add((i, -1));
        }

        FlushInline();
        if (hidden > 0)
        {
            AddGap();
        }

        _sources = [.. sources];
        return result;

        void AddGap()
        {
            FlushInline();
            var text = hidden == 1 ? "⋯ 1 unchanged line" : $"⋯ {hidden:N0} unchanged lines";
            result.Add(new(text, "", null, null, DiffKind.Header, DiffKind.Header));
            sources.Add((-1, -1));
            hidden = 0;
        }

        void FlushInline()
        {
            foreach (var i in removed)
            {
                var line = source[i];
                result.Add(new(line.Left, "", line.LeftNumber, null, line.LeftKind, DiffKind.Context));
                sources.Add((i, 0));
            }

            foreach (var i in added)
            {
                var line = source[i];
                result.Add(new("", line.Right, null, line.RightNumber, DiffKind.Context, line.RightKind));
                sources.Add((i, 1));
            }

            removed.Clear();
            added.Clear();
        }
    }

    private static bool IsUnchanged(ProjectedDiffLine line) =>
        !line.IsHeader && line.LeftKind == DiffKind.Context && line.RightKind == DiffKind.Context;

    /// <summary>The text an inline row shows: its single side, or the shared text of an unchanged line.</summary>
    internal static string InlineText(ProjectedDiffLine line) => line.RightNumber.HasValue ? line.Right : line.Left;

    internal int[] RowTops(int columns, int fullColumns) => RowTops(columns, fullColumns, fullColumns);

    /// <summary>
    /// Visual-line offsets of each row when sides wrap at <paramref name="columns"/>, inline rows at
    /// <paramref name="inlineColumns"/>, and full-width rows at <paramref name="fullColumns"/>; the last entry is the total.
    /// </summary>
    internal int[] RowTops(int columns, int fullColumns, int inlineColumns)
    {
        if (columns != _wrapColumns || fullColumns != _fullColumns || inlineColumns != _inlineColumns)
        {
            var tops = new int[RowCount + 1];
            for (var row = 0; row < RowCount; row++)
            {
                tops[row + 1] = tops[row] + VisualLines(row, columns, fullColumns, inlineColumns);
            }

            _rowTops = tops;
            _wrapColumns = columns;
            _fullColumns = fullColumns;
            _inlineColumns = inlineColumns;
        }

        return _rowTops;
    }

    private int VisualLines(int row, int columns, int fullColumns, int inlineColumns)
    {
        if (Lines.Count == 0 || Lines[row].IsHeader)
        {
            return TextWrap.Segments(GetRow(row), fullColumns).Count;
        }

        var line = Lines[row];
        return IsInline ? TextWrap.Segments(InlineText(line), inlineColumns).Count
            : Math.Max(TextWrap.Segments(line.Left, columns).Count, TextWrap.Segments(line.Right, columns).Count);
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
