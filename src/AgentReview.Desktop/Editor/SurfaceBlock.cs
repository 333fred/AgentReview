using AgentReview.Core;
using AgentReview.Core.Text;

namespace AgentReview.Desktop.Editor;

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
        LanguagePath = source.LanguagePath;
    }

    /// <summary>An editable checkout file: its document is the file's text and <c>:w</c> saves it.</summary>
    public CodeBlock(LocalTextFile file) : this(file.Path, file.Text)
    {
        File = file;
        SavedRevision = Document.Revision;
        LanguagePath = file.Path;
    }

    /// <summary>The path that picks the block's language for syntax colors, or null for text that isn't a file.</summary>
    internal string? LanguagePath { get; init; }

    /// <summary>Colors by zero-based line, from <see cref="CodeHighlighter"/>; possibly for an earlier revision.</summary>
    internal IReadOnlyDictionary<int, List<SyntaxSpan>>? Syntax { get; set; }

    /// <summary>The language server's semantic colors for this buffer's text, or null when they aren't available.</summary>
    internal Func<string, CancellationToken, Task<IReadOnlyDictionary<int, List<SyntaxSpan>>?>>? Semantic { get; set; }

    internal long HighlightedRevision { get; set; } = -1;
    internal bool Highlighting { get; set; }
    internal bool HighlightAgain { get; set; }
    internal bool HighlightUnsupported { get; set; }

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
    private int[] _annotationLines = [];
    private IReadOnlyDictionary<int, IReadOnlyList<Inlay>>? _rightInlays;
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

    /// <summary>Controls shown between rows, such as review threads, each under the line it's anchored to.</summary>
    internal IReadOnlyList<DiffAnnotation> Annotations { get; private set; } = [];

    /// <summary>Gutter markers, such as the lines that have review threads.</summary>
    internal IReadOnlyList<DiffMark> Marks { get; private set; } = [];

    internal void SetAnnotations(IReadOnlyList<DiffAnnotation> annotations, IReadOnlyList<DiffMark> marks)
    {
        Annotations = annotations;
        Marks = marks;
        AnnotationsResized();
    }

    /// <summary>Recomputes row positions after an annotation's height changed.</summary>
    internal void AnnotationsResized() => _wrapColumns = -1;

    /// <summary>The visual lines annotations take up below <paramref name="row"/>, as of the last row layout.</summary>
    internal int AnnotationLines(int row) => row >= 0 && row < _annotationLines.Length ? _annotationLines[row] : 0;

    /// <summary>
    /// The displayed row showing <paramref name="line"/> of a side, or the closest row before it when the view folds
    /// it away.
    /// </summary>
    internal int RowOf(int line, bool left)
    {
        var lines = Lines;
        var before = 0;
        for (var row = 0; row < lines.Count; row++)
        {
            var number = left ? lines[row].LeftNumber : lines[row].RightNumber;
            if (number == line)
                return row;
            if (number < line)
                before = row;
        }

        return before;
    }

    internal void ShowWholeFile(IReadOnlyList<ProjectedDiffLine> lines)
    {
        SourceLines = lines;
        IsWholeFile = true;
        Highlight = null;
        Invalidate();
    }

    private long _fileRevision = -1;
    private (VersionedDocument Document, int Line, long Revision)? _opened;
    private string[] _leftLines = [];
    private HeadAnchors? _headAnchors;
    private bool _headAnchorsKnown;

    /// <summary>
    /// The working-tree file whose text the right side shows, shared with every other view of it, when that side is
    /// the newest content and can be edited.
    /// </summary>
    internal CodeBlock? File { get; private set; }

    /// <summary>Whether the right side edits <see cref="File"/>: it's the whole file, and the rows match its text.</summary>
    internal bool IsEditable => File is { IsEditable: true } && IsWholeFile;

    /// <summary>Shows <paramref name="file"/>'s buffer on the right, diffing it again when it has edits the rows lack.</summary>
    internal void AttachFile(CodeBlock file)
    {
        if (!IsWholeFile)
            return;

        File = file;
        _leftLines = [.. SourceLines.Where(line => line.LeftNumber.HasValue).Select(line => line.Left)];
        var document = file.Document;
        var right = SourceLines.Where(line => line.RightNumber.HasValue).Select(line => line.Right).ToList();
        if (right.Count == document.LineCount && right.Select((text, index) => (text, index)).All(line => line.text == LineText(document, line.index + 1)))
        {
            _fileRevision = document.Revision;
            // A line kept open in the previous buffer closes, though its revision may match this one's.
            Invalidate();
            return;
        }

        RememberHead();
        Rediff();
    }

    /// <summary>
    /// Diffs again when <see cref="File"/> was edited elsewhere since the rows were made, or with
    /// <paramref name="repair"/>, when edits await <see cref="Rediff"/>.
    /// </summary>
    internal bool SyncFile(bool repair = true)
    {
        if (File is not { } file || (_fileRevision == file.Document.Revision && !(repair && NeedsRediff)))
            return false;

        RememberHead();
        Rediff();
        return true;
    }

    /// <summary>Stops editing <see cref="File"/>, keeping the rows as they are; attaching a file diffs them again.</summary>
    internal void DetachFile() => File = null;

    /// <summary>
    /// Keeps a line of <see cref="File"/> and its context out of changed-only folds until the file is edited again, so
    /// an edit that leaves the line as it was in the base doesn't fold it away under the caret. True when rows changed.
    /// </summary>
    internal bool KeepOpen(int line)
    {
        _ = Lines;
        var before = _sources;
        _opened = (File!.Document, line, _fileRevision);
        _lines = null;
        _ = Lines;
        if (before.AsSpan().SequenceEqual(_sources))
            return false;
        _wrapColumns = -1;
        return true;
    }

    /// <summary>Whether edits since the last diff await <see cref="Rediff"/>, which pairs changed lines properly.</summary>
    internal bool NeedsRediff { get; private set; }

    /// <summary>Patches the rows for one edit of <see cref="File"/>, which has already happened.</summary>
    internal void ApplyEdit(DocumentEdit edit)
    {
        var document = File!.Document;
        RememberHead();
        var first = document.GetLineByOffset(Math.Min(edit.Offset, document.TextLength)).Number;
        var removed = edit.RemovedText.Count(c => c == '\n') + 1;
        var inserted = new string[edit.InsertedText.Count(c => c == '\n') + 1];
        for (var line = 0; line < inserted.Length; line++)
            inserted[line] = LineText(document, first + line);

        if (LineDiff.ReplaceRight(SourceLines, first, removed, inserted) is not { } patched)
        {
            Rediff();
            return;
        }

        var (rows, start, oldCount, newCount) = patched;

        if (Highlight is { } highlight)
        {
            // The left side's text doesn't change, so its spans follow their line; edited right lines wait for a new highlight.
            var regionLeft = new Dictionary<int, int>();
            for (var row = start; row < start + newCount; row++)
            {
                if (rows[row].LeftNumber is { } number)
                    regionLeft[number] = row;
            }

            Highlight = new(Shift(highlight.Left, keepRegion: true), Shift(highlight.Right, keepRegion: false));

            Dictionary<int, List<SyntaxSpan>> Shift(IReadOnlyDictionary<int, List<SyntaxSpan>> spans, bool keepRegion)
            {
                var result = new Dictionary<int, List<SyntaxSpan>>(spans.Count);
                foreach (var (row, value) in spans)
                {
                    if (row < start)
                        result[row] = value;
                    else if (row >= start + oldCount)
                        result[row + newCount - oldCount] = value;
                    else if (keepRegion && SourceLines[row].LeftNumber is { } number && regionLeft.TryGetValue(number, out var moved))
                        result[moved] = value;
                }

                return result;
            }
        }

        SourceLines = rows;
        _fileRevision = document.Revision;
        NeedsRediff = true;
        Anchors = _headAnchors?.Pending("Still matching your edits to the pull request head. Try again in a moment.");
        Invalidate();
    }

    /// <summary>Diffs the base with <see cref="File"/>'s text again, keeping syntax spans for lines that didn't change.</summary>
    internal void Rediff()
    {
        if (File is not { } file)
            return;

        var document = file.Document;
        var right = new string[document.LineCount];
        for (var line = 0; line < right.Length; line++)
            right[line] = LineText(document, line + 1);
        var rows = LineDiff.Rows(_leftLines, right);
        if (Highlight is { } highlight)
        {
            var left = new Dictionary<int, List<SyntaxSpan>>();
            var kept = new Dictionary<int, List<SyntaxSpan>>();
            var oldLeft = new Dictionary<int, int>();
            var oldRight = new Dictionary<int, int>();
            for (var row = 0; row < SourceLines.Count; row++)
            {
                if (SourceLines[row].LeftNumber is { } l)
                    oldLeft[l] = row;
                if (SourceLines[row].RightNumber is { } r)
                    oldRight[r] = row;
            }

            for (var row = 0; row < rows.Count; row++)
            {
                if (rows[row].LeftNumber is { } l && oldLeft.TryGetValue(l, out var from) && highlight.Left.TryGetValue(from, out var spans))
                    left[row] = spans;
                if (rows[row].RightNumber is { } r && oldRight.TryGetValue(r, out from) && SourceLines[from].Right == rows[row].Right
                    && highlight.Right.TryGetValue(from, out spans))
                    kept[row] = spans;
            }

            Highlight = new(left, kept);
        }

        SourceLines = rows;
        _fileRevision = document.Revision;
        NeedsRediff = false;
        if (_headAnchorsKnown)
            Anchors = _headAnchors?.WithLocal(right);
        Invalidate();
    }

    /// <summary>Keeps how the unedited file maps to the head, which every later mapping starts from.</summary>
    private void RememberHead()
    {
        if (_headAnchorsKnown)
            return;
        _headAnchorsKnown = true;
        // Without anchors the file matched the head, so its right side is the head's text and its rows the head's diff.
        _headAnchors = Anchors ?? new HeadAnchors(
            [.. SourceLines.Where(line => line.RightNumber.HasValue).Select(line => line.Right)],
            [.. SourceLines.Where(line => line.RightNumber.HasValue).Select(line => line.Right)], SourceLines);
    }

    private static string LineText(VersionedDocument document, int number)
    {
        var line = document.GetLineByNumber(number);
        return document.GetText(line.Offset, line.Length);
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

    private IReadOnlyList<ProjectedDiffLine>? _changesFor;
    private readonly Dictionary<int, IntralineRun?> _changeRuns = [];

    /// <summary>
    /// The characters that changed within a displayed row's side (0 left, 1 right). Runs are compared as they're
    /// first drawn, and not while edits await <see cref="Rediff"/>, when rows don't yet pair the edited lines.
    /// </summary>
    internal IReadOnlyList<IntralineChange>? Changes(int row, int side)
    {
        _ = Lines;
        if (NeedsRediff || row >= _sources.Length || _sources[row].Source < 0)
            return null;

        if (!ReferenceEquals(_changesFor, SourceLines))
        {
            _changeRuns.Clear();
            _changesFor = SourceLines;
        }

        var source = _sources[row].Source;
        if (!_changeRuns.TryGetValue(source, out var run))
        {
            run = IntralineDiff.Run(SourceLines, source);
            for (var covered = run?.Start ?? source; covered < (run?.End ?? source + 1); covered++)
                _changeRuns[covered] = run;
        }

        return run is null ? null : (side == 0 ? run.Left : run.Right).GetValueOrDefault(source);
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
        // A buffer reloaded or attached later restarts its revisions, so the line only stays open in the one it was opened in.
        var opened = fold && _opened is { } open && open.Revision == _fileRevision && ReferenceEquals(open.Document, File?.Document)
            ? open.Line : -1;
        for (var i = 0; i < source.Count; i++)
        {
            if (!fold || !IsUnchanged(source[i]) || source[i].RightNumber == opened)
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

    /// <summary>A right-side row's inlays, shortened by <see cref="TextWrap.FitInlays"/> to wrap at <paramref name="columns"/>.</summary>
    internal static IReadOnlyList<Inlay>? RightInlays(ProjectedDiffLine line, IReadOnlyDictionary<int, IReadOnlyList<Inlay>>? inlays,
        int columns) =>
        !line.IsHeader && line.RightNumber is { } number ? TextWrap.FitInlays(inlays?.GetValueOrDefault(number - 1), columns) : null;

    internal int[] RowTops(int columns, int fullColumns) => RowTops(columns, fullColumns, fullColumns);

    /// <summary>
    /// Visual-line offsets of each row when sides wrap at <paramref name="columns"/>, inline rows at
    /// <paramref name="inlineColumns"/>, and full-width rows at <paramref name="fullColumns"/>; the last entry is the total.
    /// </summary>
    internal int[] RowTops(int columns, int fullColumns, int inlineColumns,
        IReadOnlyDictionary<int, IReadOnlyList<Inlay>>? rightInlays = null)
    {
        if (columns != _wrapColumns || fullColumns != _fullColumns || inlineColumns != _inlineColumns
            || !ReferenceEquals(rightInlays, _rightInlays))
        {
            var tops = new int[RowCount + 1];
            var below = new int[RowCount];
            foreach (var annotation in Annotations)
            {
                annotation.Row = annotation.Line is { } line ? RowOf(line, annotation.Left) : -1;
                if (annotation.Row < 0)
                    tops[0] += annotation.Lines;
                else
                    below[annotation.Row] += annotation.Lines;
            }

            foreach (var mark in Marks)
                mark.Row = mark.Line is { } marked ? RowOf(marked, mark.Left) : -1;

            for (var row = 0; row < RowCount; row++)
            {
                tops[row + 1] = tops[row] + VisualLines(row, columns, fullColumns, inlineColumns, rightInlays) + below[row];
            }

            _annotationLines = below;

            _rowTops = tops;
            _wrapColumns = columns;
            _fullColumns = fullColumns;
            _inlineColumns = inlineColumns;
            _rightInlays = rightInlays;
        }

        return _rowTops;
    }

    private int VisualLines(int row, int columns, int fullColumns, int inlineColumns,
        IReadOnlyDictionary<int, IReadOnlyList<Inlay>>? rightInlays)
    {
        if (Lines.Count == 0 || Lines[row].IsHeader)
        {
            return TextWrap.Segments(GetRow(row), fullColumns).Count;
        }

        var line = Lines[row];
        var inlays = RightInlays(line, rightInlays, IsInline ? inlineColumns : columns);
        return IsInline ? TextWrap.Segments(InlineText(line), inlineColumns, inlays).Count
            : Math.Max(TextWrap.Segments(line.Left, columns).Count, TextWrap.Segments(line.Right, columns, inlays).Count);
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

    /// <summary>
    /// Shortens inlays so a character and the inlays that wrap with it (those before it, and at the line's end) fit on
    /// one wrapped line; a longer hint would push the text and caret past the clipped pane.
    /// </summary>
    public static IReadOnlyList<Inlay>? FitInlays(IReadOnlyList<Inlay>? inlays, int columns)
    {
        if (inlays is null)
            return null;
        var budget = Math.Max(1, (columns - TabWidth) / 2);
        if (inlays.GroupBy(inlay => inlay.Column).All(group => group.Sum(inlay => inlay.Text.Length) <= budget))
            return inlays;

        var fitted = new List<Inlay>(inlays.Count);
        foreach (var group in inlays.GroupBy(inlay => inlay.Column))
        {
            var left = budget;
            foreach (var inlay in group)
            {
                if (left == 0)
                    break;
                var text = inlay.Text.Length <= left ? inlay.Text : Shorten(inlay.Text, left - 1) + "…";
                fitted.Add(inlay with { Text = text });
                left -= text.Length;
            }
        }

        return fitted;

        static string Shorten(string text, int length) =>
            text[..(length > 0 && char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];
    }

    /// <summary>Greedy monospace wrap that prefers breaking after whitespace and never splits a surrogate pair.</summary>
    public static List<(int Start, int Length)> Segments(string text, int columns, IReadOnlyList<Inlay>? inlays = null)
    {
        columns = Math.Max(1, columns);
        var segments = new List<(int Start, int Length)>();
        var start = 0;
        var inlayStart = 0;
        while (true)
        {
            var column = 0;
            var index = start;
            var lastBreak = -1;
            var hint = inlayStart;
            while (index < text.Length)
            {
                var width = text[index] == '\t' ? TabWidth : 1;
                var next = index + (char.IsHighSurrogate(text[index]) && index + 1 < text.Length ? 2 : 1);
                // A hint stays with the character it precedes; end-of-line hints stay with the last character.
                while (inlays is not null && hint < inlays.Count && (inlays[hint].Column < next
                    || next == text.Length && inlays[hint].Column == next))
                    width += inlays[hint++].Text.Length;
                if (column + width > columns && index > start)
                {
                    break;
                }

                column += width;
                index = next;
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
            while (inlays is not null && inlayStart < inlays.Count && inlays[inlayStart].Column < start)
                inlayStart++;
        }
    }
}

public sealed class ProseBlock(string title, string text) : SurfaceBlock(title)
{
    public VersionedDocument Document { get; } = new(text);
    public override int RowCount => 1;
    public override string GetRow(int row) => Document.Text;
}

/// <summary>
/// A control shown in a diff under a line of one side, or above the first row when <see cref="Line"/> is null. It
/// takes whole visual lines so row positions stay on the line grid.
/// </summary>
internal sealed class DiffAnnotation(Avalonia.Controls.Control control, int? line, bool left)
{
    public Avalonia.Controls.Control Control { get; } = control;
    public int? Line { get; } = line;
    public bool Left { get; } = left;
    public int Lines { get; set; } = 1;
    public int Row { get; set; }
}

/// <summary>
/// A gutter marker on a line of one side, or in the file's header when <see cref="Line"/> is null; <see cref="Open"/>
/// draws it outlined rather than filled.
/// </summary>
internal sealed record DiffMark(int? Line, bool Left, bool Open, bool Muted, object Key)
{
    public int Row { get; set; }
}

public sealed class DraftBlock(string title, string text = "") : SurfaceBlock(title)
{
    public VersionedDocument Document { get; } = new(text);
    public double EditorHeight { get; set; } = 128;
    public override int RowCount => 1;
    public override string GetRow(int row) => Document.Text;
}
