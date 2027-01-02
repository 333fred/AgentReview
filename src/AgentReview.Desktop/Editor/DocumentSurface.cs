using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;
using Avalonia.VisualTree;
using AgentReview.Core;
using AgentReview.Desktop.Input;

namespace AgentReview.Desktop.Editor;

public sealed partial class DocumentSurface : Control, ILogicalScrollable
{
    private const double HeaderHeight = 36;
    private const double LineHeight = 21;
    private const double Gap = 14;
    private const double Padding = 18;
    private const double TranscriptMargin = 4;
    private const double TextInset = 14;
    private const double FrameBodyPadding = 8;
    private const double Gutter = 58;
    private const int WindowCharacters = 512;
    private static readonly IBrush BackgroundBrush = Brush.Parse("#252932");
    private static readonly IBrush HeaderBrush = Brush.Parse("#21252D");
    private static readonly IBrush UserIslandBrush = Brush.Parse("#354252");
    private static readonly IBrush ForegroundBrush = Brush.Parse("#C0C5CE");
    private static readonly IBrush MutedBrush = Brush.Parse("#65737E");
    private static readonly IBrush ChangedGutterBrush = Brush.Parse("#A7ADBA");
    private static readonly IBrush AccentBrush = Brush.Parse("#8FA1B3");
    private static readonly IBrush SelectionBrush = Brush.Parse("#3F5570");
    private static readonly IBrush AddedBrush = Brush.Parse("#304038");
    private static readonly IBrush RemovedBrush = Brush.Parse("#442F35");
    private static readonly IBrush AddedChangeBrush = Brush.Parse("#3D6B4B");
    private static readonly IBrush RemovedChangeBrush = Brush.Parse("#7A3E48");

    private static readonly Pen BorderPen = new(Brush.Parse("#1A1D23"));
    private readonly Typeface _codeFont = new(new FontFamily(
        "Monaspace Neon NF,Monaspace Neon,Cascadia Mono,DejaVu Sans Mono,Menlo,Consolas"));
    private readonly Dictionary<SurfaceBlock, TextLayout> _proseLayouts = [];
    private readonly Dictionary<(int Block, int Row, int Side, int Start), TextLayout> _lineLayouts = [];
    private readonly Dictionary<(int Block, int Row, int Side, int Start), TextLayout> _markerLayouts = [];
    private readonly Dictionary<DraftBlock, DraftControls> _drafts = [];
    private readonly HashSet<Control> _annotations = [];
    private readonly Dictionary<Control, double> _annotationTops = [];
    private IReadOnlyList<SurfaceBlock> _roots = [];
    private IReadOnlyList<SurfaceBlock> _blocks = [];
    private BlockHeightIndex _heights = new([]);
    private Vector _offset;
    private Size _viewport;
    private double _contentWidth;
    private double _characterWidth = 8;
    private Position _cursor;
    private Position _anchor;
    private int _cursorColumn;
    private int _anchorColumn;
    private SelectionMode _selectionMode;
    private int? _diffSelectionSide;
    private bool _showKeyboardCursor;
    private bool _dragging;
    private bool _followTailOnMeasure;
    private bool _showWhitespace;

    /// <summary>The selection side of an inline diff row, which shows one text across the block.</summary>
    private const int InlineSide = 2;

    private static readonly IBrush MarkedRowBrush = new SolidColorBrush(Color.FromArgb(0x30, 0xEB, 0xCB, 0x8B));
    private (SurfaceBlock Block, int Row)? _markedRow;

    public DocumentSurface()
    {
        Focusable = true;
        ClipToBounds = true;
        KeyRouter.SetContext(this, "document");
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None && IsDraftSource(e.Source))
            {
                Focus();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        AutomationProperties.SetName(this, "Composite document. Selectable read-only text; Enter edits drafts.");
        using var sample = CreateText("M", ForegroundBrush);
        _characterWidth = sample.Width;
    }

    public IReadOnlyList<SurfaceBlock> Blocks => _blocks;
    /// <summary>Runs Tree-sitter for code blocks' syntax colors; null runs it as a process.</summary>
    internal RunCommand? HighlightRun { get; set; }
    public int RenderedLines { get; private set; }
    public int CachedLines => _lineLayouts.Count;
    public bool CanHorizontallyScroll { get; set; } = true;
    public bool CanVerticallyScroll { get; set; } = true;
    public bool IsLogicalScrollEnabled => true;
    public Size ScrollSize => new(_characterWidth * 3, LineHeight * 3);
    public Size PageScrollSize => Viewport;
    public Size Extent => new(Math.Max(_contentWidth, Viewport.Width), _heights.TotalHeight);
    public Size Viewport => _viewport;
    public event EventHandler? ScrollInvalidated;
    public event Action<string>? StatusChanged;
    public event Action<DraftBlock, string>? DraftSubmitted;

    public Vector Offset
    {
        get => _offset;
        set
        {
            var next = new Vector(
                Math.Clamp(value.X, 0, Math.Max(0, Extent.Width - Viewport.Width)),
                Math.Clamp(value.Y, 0, Math.Max(0, Extent.Height - Viewport.Height)));
            if (next != _offset)
            {
                _followTailOnMeasure = false;
                _offset = next;
                InvalidateMeasure();
                InvalidateVisual();
                RaiseScrollInvalidated(EventArgs.Empty);
            }
        }
    }

    public void SetBlocks(IReadOnlyList<SurfaceBlock> blocks, bool preservePosition = false)
    {
        var oldAnchor = CaptureScrollAnchor();
        var anchoredBlock = oldAnchor.Index >= 0 ? _blocks[oldAnchor.Index] : null;
        var cursorBlock = _cursor.Block < _blocks.Count ? _blocks[_cursor.Block] : null;
        var selectionBlock = _anchor.Block < _blocks.Count ? _blocks[_anchor.Block] : null;
        var cursorRow = _cursor.Row;
        var anchorRow = _anchor.Row;
        var (cursorColumn, anchorColumn) = (_cursorColumn, _anchorColumn);
        var preserveRows = preservePosition && _selectionMode == SelectionMode.Rows;
        ClearLayouts();
        _roots = blocks;
        _blocks = blocks.Any(block => block is ActivityBlock) ? VisibleBlocks(blocks).ToArray() : blocks;
        _cursor = _anchor = default;
        _cursorColumn = _anchorColumn = 0;
        _selectionMode = SelectionMode.None;
        _dragging = false;
        StopRediff();
        foreach (var diff in _blocks.OfType<DiffBlock>())
            diff.SyncFile();
        LinesChanged();
        if (!preservePosition)
        {
            _showKeyboardCursor = false;
        }

        _offset = default;
        foreach (var removed in _drafts.Keys.Where(draft => !_blocks.Contains(draft)).ToArray())
        {
            var controls = _drafts[removed];
            RemoveChild(controls.Editor);
            RemoveChild(controls.Submit);
            RemoveChild(controls.Resize);
            controls.Editor.Dispose();
            _drafts.Remove(removed);
        }

        foreach (var draft in _blocks.OfType<DraftBlock>().Where(draft => !_drafts.ContainsKey(draft)))
        {
            AddDraft(draft);
        }

        SyncAnnotations();
        RebuildHeights();
        if (preservePosition && anchoredBlock is not null && IndexOf(anchoredBlock) is var index && index >= 0)
        {
            RestoreScrollAnchor((index, oldAnchor.Within));
        }

        if (preservePosition && cursorBlock is not null && IndexOf(cursorBlock) is var cursorIndex && cursorIndex >= 0)
        {
            _cursor = new(cursorIndex, Math.Min(cursorRow, LastRow(cursorIndex)));
            _cursorColumn = _anchorColumn = cursorColumn;
        }

        if (preservePosition && selectionBlock is not null && IndexOf(selectionBlock) is var anchorIndex && anchorIndex >= 0)
        {
            _anchor = new(anchorIndex, Math.Min(anchorRow, LastRow(anchorIndex)));
            _anchorColumn = anchorColumn;
            if (preserveRows && cursorBlock is not null && IndexOf(cursorBlock) >= 0)
            {
                _selectionMode = SelectionMode.Rows;
            }
        }

        BlocksChanged?.Invoke();
    }

    private static IEnumerable<SurfaceBlock> VisibleBlocks(IReadOnlyList<SurfaceBlock> blocks)
    {
        foreach (var block in blocks)
        {
            yield return block;
            if (block is ActivityBlock { IsCollapsed: false } activity)
            {
                foreach (var child in VisibleBlocks(activity.Children))
                {
                    yield return child;
                }
            }
        }
    }

    public void ContentChanged(SurfaceBlock block, bool followTail = false)
    {
        if (_proseLayouts.Remove(block, out var layout))
        {
            layout.Dispose();
        }

        var index = IndexOf(block);
        if (index >= 0)
        {
            // Text arriving below the cursor, as while a transcript streams, leaves the engine's lines where they were.
            _linesStale = true;
            if (index <= Math.Max(Math.Max(_cursor.Block, _anchor.Block), _caret.Block))
                _engineStale = true;
            var anchor = CaptureScrollAnchor();
            _heights.SetHeight(index, EstimateHeight(block));
            RestoreScrollAnchor(anchor);
            OverviewInvalidated();
            if (followTail)
            {
                Offset = new(Offset.X, Math.Max(0, Extent.Height - Viewport.Height));
                _followTailOnMeasure = true;
            }

            InvalidateMeasure();
            InvalidateVisual();
            RaiseScrollInvalidated(EventArgs.Empty);
        }
    }

    public bool IsAtEnd => Extent.Height - Viewport.Height - Offset.Y < LineHeight * 2;

    /// <summary>Raised when a gutter mark is clicked, with the keys of the marks on that row and side.</summary>
    internal event Action<DiffBlock, IReadOnlyList<object>>? MarkActivated;

    /// <summary>Shows controls between a diff's rows and marks in its gutter, replacing any it had.</summary>
    internal void SetAnnotations(DiffBlock block, IReadOnlyList<DiffAnnotation> annotations, IReadOnlyList<DiffMark> marks)
    {
        // Keep the measured heights of controls that stay, so the rows don't jump until they're measured again.
        var lines = block.Annotations.ToDictionary(annotation => annotation.Control, annotation => annotation.Lines);
        foreach (var annotation in annotations)
        {
            if (lines.TryGetValue(annotation.Control, out var known))
                annotation.Lines = known;
        }

        var anchor = CaptureRowAnchor();
        block.SetAnnotations(annotations, marks);
        SyncAnnotations();
        if (IndexOf(block) is var index and >= 0)
        {
            _heights.SetHeight(index, EstimateHeight(block));
            RestoreRowAnchor(anchor);
            OverviewInvalidated();
            RaiseScrollInvalidated(EventArgs.Empty);
        }

        InvalidateMeasure();
        InvalidateArrange();
        InvalidateVisual();
    }

    /// <summary>The marks on the cursor's row of a diff, on the side being read when the diff is split.</summary>
    internal IReadOnlyList<DiffMark> MarksAtCursor() =>
        _cursor.Block < _blocks.Count && _blocks[_cursor.Block] is DiffBlock { IsCollapsed: false } diff
            ? MarksOn(diff, _cursor.Row).Where(mark => diff.IsInline || mark.Left == (_readSide == 0)).ToArray() : [];

    /// <summary>
    /// The top visible diff row and how far into it the view is scrolled, so annotations that change size above it
    /// don't move the text being read.
    /// </summary>
    private (int Block, int Row, double Within)? CaptureRowAnchor()
    {
        var index = _heights.FindBlock(_offset.Y);
        if (index < 0 || _blocks[index] is not DiffBlock { IsCollapsed: false } diff)
            return null;

        var y = _offset.Y - _heights.GetTop(index) - BodyInset(diff);
        if (y < 0)
            return null;

        var tops = DiffTops(diff);
        var row = RowAtVisualLine(tops, (int)Math.Floor(y / LineHeight));
        return (index, row, y - tops[row] * LineHeight);
    }

    private void RestoreRowAnchor((int Block, int Row, double Within)? anchor)
    {
        if (anchor is not var (index, row, within) || index >= _blocks.Count || _blocks[index] is not DiffBlock diff
            || row >= diff.RowCount)
            return;

        var tops = DiffTops(diff);
        var y = _heights.GetTop(index) + BodyInset(diff) + tops[row] * LineHeight
            + Math.Min(within, (tops[row + 1] - tops[row]) * LineHeight - 1);
        _offset = new(_offset.X, Math.Clamp(y, 0, Math.Max(0, Extent.Height - Viewport.Height)));
    }

    private IReadOnlyList<DiffMark> MarksOn(DiffBlock diff, int row)
    {
        _ = DiffTops(diff);
        return diff.Marks.Where(mark => mark.Row == row).ToArray();
    }

    /// <summary>Moves the cursor to the next or previous row with a gutter mark; false when there's none that way.</summary>
    internal bool MoveToMark(bool forward)
    {
        if (_cursor.Block >= _blocks.Count || _blocks[_cursor.Block] is not DiffBlock { IsCollapsed: false } diff)
            return false;

        _ = DiffTops(diff);
        var rows = diff.Marks.Where(mark => mark.Row >= 0).Select(mark => mark.Row).Distinct().Order().ToArray();
        int? target = forward ? rows.Where(row => row > _cursor.Row).Cast<int?>().FirstOrDefault()
            : rows.Where(row => row < _cursor.Row).Cast<int?>().LastOrDefault();
        if (target is not { } row)
            return false;

        // A split row's threads are read from their side, which the comment keys then act on.
        if (!diff.IsInline && diff.Marks.Where(mark => mark.Row == row).Select(mark => mark.Left).Distinct().ToArray() is [var left])
            SwitchReadSide(left ? 0 : 1);
        _showKeyboardCursor = true;
        RestoreCursor((_cursor.Block, row));
        InvalidateVisual();
        return true;
    }

    /// <summary>Hosts the controls of the shown diffs' annotations, and only those.</summary>
    private void SyncAnnotations()
    {
        var wanted = _blocks.OfType<DiffBlock>().SelectMany(diff => diff.Annotations).Select(annotation => annotation.Control)
            .ToHashSet();
        foreach (var control in _annotations.Where(control => !wanted.Contains(control)).ToArray())
        {
            RemoveChild(control);
            _annotations.Remove(control);
            _annotationTops.Remove(control);
        }

        foreach (var control in wanted.Where(control => _annotations.Add(control)))
            AddChild(control);
    }

    private const double AnnotationInset = 12;
    private const double AnnotationGap = 6;

    internal (int Block, int Row) CursorPosition => (_cursor.Block, _cursor.Row);

    /// <summary>
    /// The diff block under the cursor and the selected display rows inside it, with the side the selection was
    /// started on (0 left, 1 right, 2 inline) when it was made with the mouse.
    /// </summary>
    internal (DiffBlock Block, int StartRow, int EndRow, int? Side)? DiffSelection
    {
        get
        {
            if (_cursor.Block >= _blocks.Count || _blocks[_cursor.Block] is not DiffBlock diff)
                return null;

            var (start, end) = _selectionMode == SelectionMode.None ? (_cursor, _cursor) : Selection();
            var first = start.Block == _cursor.Block ? start.Row : 0;
            var last = end.Block == _cursor.Block ? end.Row : LastRow(_cursor.Block);
            return (diff, first, last, _diffSelectionSide);
        }
    }

    internal void RevealRow(SurfaceBlock block, int row)
    {
        var index = IndexOf(block);
        if (index < 0)
            return;

        _showKeyboardCursor = true;
        RestoreCursor((index, row));
        InvalidateVisual();
    }

    /// <summary>Moves the cursor to a line of one side of a diff, reading that side when the diff is split.</summary>
    internal void RevealLine(DiffBlock block, int line, bool left)
    {
        RevealRow(block, block.RowOf(line, left));
        if (IndexOf(block) >= 0)
            SwitchReadSide(left ? 0 : 1);
    }

    /// <summary>Moves the cursor to a code row and scrolls it to the middle of the viewport, like Vim's <c>zz</c>.</summary>
    /// <param name="mark">Also highlights the row, as previews do for the line they were asked to show.</param>
    internal void CenterRow(CodeBlock block, int row, bool mark = false)
    {
        _markedRow = mark ? (block, row) : null;
        RevealRow(block, row);
        var index = IndexOf(block);
        if (index < 0 || block.IsCollapsed)
            return;

        var y = _heights.GetTop(index) + BodyInset(block) + _cursor.Row * LineHeight;
        Offset = new(Offset.X, y - (Viewport.Height - LineHeight) / 2);
    }

    internal void RestoreCursor((int Block, int Row) cursor)
    {
        if (cursor.Block >= 0 && cursor.Block < _blocks.Count)
        {
            _cursor = _anchor = new(cursor.Block, Math.Clamp(cursor.Row, 0, LastRow(cursor.Block)));
            _cursorColumn = _anchorColumn = 0;
            _selectionMode = SelectionMode.None;
            SurfaceMoved();
            RevealCursor();
        }
    }

    /// <summary>Reprojects shown diffs, keeping the top visible source line and the cursor's source line in place.</summary>
    public void SetDiffView(IReadOnlyList<DiffBlock> blocks, DiffViewOptions view)
    {
        if (!blocks.Any(block => block.View != view && IndexOf(block) >= 0))
        {
            foreach (var block in blocks)
            {
                block.SetView(view);
            }

            return;
        }

        var anchorIndex = _heights.FindBlock(Offset.Y);
        var anchor = anchorIndex >= 0 && _blocks[anchorIndex] is DiffBlock top && blocks.Contains(top) ? top : null;
        var withinBlock = anchor is null ? 0 : Offset.Y - _heights.GetTop(anchorIndex);
        var line = anchor is null ? 0 : (withinBlock - BodyOffset(anchor)) / LineHeight;
        int[] tops = anchor is null ? [] : DiffTops(anchor);
        var topRow = anchor is not null && line > 0 ? RowAtVisualLine(tops, (int)Math.Floor(line)) : -1;
        var topSource = topRow >= 0 ? NearestSource(anchor!, topRow) : -1;
        var withinRow = topRow >= 0 ? line - tops[topRow] : 0;
        var cursorBlock = _cursor.Block < _blocks.Count && _blocks[_cursor.Block] is DiffBlock current
            && blocks.Contains(current) ? current : null;
        var cursorSource = cursorBlock is null ? -1 : NearestSource(cursorBlock, _cursor.Row);
        var showCursor = _showKeyboardCursor;

        foreach (var block in blocks)
        {
            block.SetView(view);
        }

        SetBlocks(_roots);
        _showKeyboardCursor = showCursor;
        if (cursorBlock is not null && cursorSource >= 0)
        {
            _cursor = _anchor = new(IndexOf(cursorBlock), cursorBlock.DisplayRow(cursorSource));
            SurfaceMoved();
        }

        if (anchor is not null && IndexOf(anchor) is var index and >= 0)
        {
            var blockTop = _heights.GetTop(index);
            if (topSource >= 0)
            {
                tops = DiffTops(anchor);
                var row = anchor.DisplayRow(topSource);
                Offset = new(Offset.X, blockTop + BodyOffset(anchor)
                    + (tops[row] + Math.Min(withinRow, tops[row + 1] - tops[row])) * LineHeight);
            }
            else
            {
                Offset = new(Offset.X, blockTop + Math.Min(withinBlock, _heights[index] - 1));
            }
        }

        InvalidateVisual();

        static int NearestSource(DiffBlock diff, int row)
        {
            for (var r = row; r < diff.Lines.Count; r++)
            {
                if (diff.SourceRow(r) is var source and >= 0)
                {
                    return source;
                }
            }

            return -1;
        }
    }

    public void ScrollToBlock(SurfaceBlock block)
    {
        var index = IndexOf(block);
        if (index >= 0)
        {
            _cursor = _anchor = new(index, 0);
            _cursorColumn = _anchorColumn = 0;
            _selectionMode = SelectionMode.None;
            SurfaceMoved();
            Offset = new(Offset.X, _heights.GetTop(index));
            InvalidateVisual();
        }
    }

    public string GetSelectedText()
    {
        if (_blocks.Count == 0 || _selectionMode == SelectionMode.None)
        {
            return "";
        }

        if (EngineSelectedText() is { } selected)
            return selected;

        var (start, end) = Selection();
        var text = new StringBuilder();
        var firstRow = true;
        for (var b = start.Block; b <= end.Block; b++)
        {
            var block = _blocks[b];
            var first = b == start.Block ? start.Row : 0;
            var last = b == end.Block ? end.Row : LastRow(b);
            for (var row = first; row <= last; row++)
            {
                var position = new Position(b, row);
                var line = _selectionMode == SelectionMode.Text ? SelectionText(position) : block.GetRow(row);
                if (line is null)
                {
                    continue;
                }

                if (!firstRow)
                {
                    text.AppendLine();
                }

                if (_selectionMode == SelectionMode.Text)
                {
                    var (left, right) = SelectedColumns(position, line.Length);
                    text.Append(line.AsSpan(left, right - left));
                }
                else
                {
                    text.Append(line);
                }

                firstRow = false;
            }
        }

        return text.ToString();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : 800,
            double.IsFinite(availableSize.Height) ? availableSize.Height : 600);
        var widthChanged = Math.Abs(_viewport.Width - size.Width) > 0.5;
        var oldAnchor = CaptureScrollAnchor();
        var rowAnchor = CaptureRowAnchor();
        var annotationsResized = false;
        _viewport = size;
        if (widthChanged)
        {
            ClearLayouts();
            RebuildHeights(invalidate: false);
        }

        // A block's measured height may move another block into the viewport.
        for (var pass = 0; pass < 3 && _blocks.Count > 0; pass++)
        {
            var first = _heights.FindBlock(_offset.Y);
            for (var i = first; i < _blocks.Count && _heights.GetTop(i) < _offset.Y + size.Height; i++)
            {
                var block = _blocks[i];
                if (!block.IsCollapsed && block is ProseBlock prose)
                {
                    if (!_proseLayouts.TryGetValue(block, out var layout))
                    {
                        var output = block.Transcript?.IsOutput == true;
                        layout = CreateText(prose.Document.Text, output ? AccentBrush : ForegroundBrush,
                            ProseWidth(block, size.Width), wrap: true, prose: true);
                        _proseLayouts.Add(block, layout);
                    }

                    _heights.SetHeight(i, ProseHeight(block, layout.Height));
                }
            }
        }

        for (var i = 0; i < _blocks.Count; i++)
        {
            if (_blocks[i] is not DiffBlock { Annotations.Count: > 0 } diff)
                continue;

            var resized = false;
            var width = Math.Max(40, BlockWidth(diff, size.Width) - 2 * AnnotationInset);
            foreach (var annotation in diff.Annotations)
            {
                annotation.Control.IsVisible = !diff.IsCollapsed;
                if (diff.IsCollapsed)
                    continue;

                annotation.Control.Measure(new Size(width, double.PositiveInfinity));
                var lines = Math.Max(1, (int)Math.Ceiling((annotation.Control.DesiredSize.Height + 2 * AnnotationGap) / LineHeight));
                if (lines != annotation.Lines)
                {
                    annotation.Lines = lines;
                    resized = true;
                }
            }

            if (resized)
            {
                diff.AnnotationsResized();
                _heights.SetHeight(i, EstimateHeight(diff));
                OverviewInvalidated();
                annotationsResized = true;
            }
        }

        RestoreScrollAnchor(oldAnchor);
        if (annotationsResized && !widthChanged)
            RestoreRowAnchor(rowAnchor);
        if (_followTailOnMeasure)
        {
            _offset = new(_offset.X, Math.Max(0, Extent.Height - Viewport.Height));
            _followTailOnMeasure = false;
        }
        foreach (var (draft, controls) in _drafts)
        {
            var index = IndexOf(draft);
            var top = _heights.GetTop(index);
            var visible = !draft.IsCollapsed && top + _heights[index] > _offset.Y
                && top < _offset.Y + size.Height;
            controls.Editor.IsVisible = controls.Submit.IsVisible = controls.Resize.IsVisible = visible;
            if (visible)
            {
                controls.Editor.Measure(new(Math.Max(40, size.Width - Padding * 2 - 24), draft.EditorHeight));
                controls.Submit.Measure(new(size.Width, 30));
                controls.Resize.Measure(new(size.Width, 30));
            }
        }

        MeasureAssist(size);
        RaiseScrollInvalidated(EventArgs.Empty);
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var (draft, controls) in _drafts)
        {
            if (!controls.Editor.IsVisible)
            {
                continue;
            }

            var y = _heights.GetTop(IndexOf(draft)) - Offset.Y + HeaderHeight + 10;
            var width = Math.Max(40, finalSize.Width - Padding * 2 - 24);
            controls.Editor.Arrange(new Rect(Padding + 12, y, width, draft.EditorHeight));
            controls.Resize.Arrange(new Rect(Padding + 12, y + draft.EditorHeight + 6, 112, 30));
            controls.Submit.Arrange(new Rect(finalSize.Width - Padding - 142, y + draft.EditorHeight + 6, 130, 30));
        }

        for (var i = 0; i < _blocks.Count; i++)
        {
            if (_blocks[i] is not DiffBlock { Annotations.Count: > 0, IsCollapsed: false } diff)
                continue;

            var tops = DiffTops(diff);
            var bodyTop = _heights.GetTop(i) + BodyInset(diff);
            var (left, width) = BlockLayout(diff, finalSize.Width);
            var stacked = new Dictionary<int, int>();
            foreach (var annotation in diff.Annotations)
            {
                var start = annotation.Row < 0 ? 0 : tops[annotation.Row + 1] - diff.AnnotationLines(annotation.Row);
                var above = stacked.GetValueOrDefault(annotation.Row);
                stacked[annotation.Row] = above + annotation.Lines;
                var top = bodyTop + (start + above) * LineHeight + AnnotationGap;
                _annotationTops[annotation.Control] = top;
                annotation.Control.Arrange(new Rect(left + AnnotationInset, top - Offset.Y,
                    Math.Max(40, width - 2 * AnnotationInset), annotation.Control.DesiredSize.Height));
            }
        }

        ArrangeAssist(finalSize);
        return finalSize;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brush.Parse("#2B303B"), new Rect(Bounds.Size));
        RenderedLines = 0;
        var used = new HashSet<(int Block, int Row, int Side, int Start)>();
        var visible = new HashSet<SurfaceBlock>();
        if (_blocks.Count > 0)
        {
            for (var i = _heights.FindBlock(Offset.Y);
                 i < _blocks.Count && _heights.GetTop(i) < Offset.Y + Bounds.Height; i++)
            {
                visible.Add(_blocks[i]);
                RenderBlock(context, i, used);
            }

            RenderSticky(context);
            RenderCaret(context);
        }

        foreach (var block in _proseLayouts.Keys.Where(block => !visible.Contains(block)).ToArray())
        {
            _proseLayouts[block].Dispose();
            _proseLayouts.Remove(block);
        }

        foreach (var key in _lineLayouts.Keys.Where(key => !used.Contains(key)).ToArray())
        {
            _lineLayouts[key].Dispose();
            _lineLayouts.Remove(key);
        }

        foreach (var key in _markerLayouts.Keys.Where(key => !used.Contains(key) || !_showWhitespace).ToArray())
        {
            _markerLayouts[key].Dispose();
            _markerLayouts.Remove(key);
        }
    }

    private void RenderBlock(DrawingContext context, int index,
        HashSet<(int Block, int Row, int Side, int Start)> used)
    {
        var block = _blocks[index];
        var section = GetSectionBounds(index);
        var (x, width) = (section.X, section.Width);
        if (block.Transcript is { IsUser: true } user)
        {
            var topRadius = user.StartsUserMessage ? new Vector(8, 8) : default;
            var bottomRadius = user.EndsUserMessage ? new Vector(8, 8) : default;
            context.DrawRectangle(UserIslandBrush, null,
                new RoundedRect(GetUserCardSegmentBounds(index), topRadius, topRadius, bottomRadius, bottomRadius));
        }

        if (block.Transcript?.Speaker is { } speaker)
        {
            using var heading = CreateText(speaker, ForegroundBrush, prose: true);
            heading.Draw(context, new Point(x + TextInset, section.Y - LineHeight - 2 * TranscriptMargin));
        }

        var foldHeight = FoldHeaderHeight(block);
        if (foldHeight > 0)
        {
            var activity = block is ActivityBlock;
            if (activity)
            {
                if (IsSelected(index, 0))
                {
                    context.FillRectangle(SelectionBrush, section);
                }
            }
            else
            {
                context.DrawRectangle(BackgroundBrush, BorderPen, section, 5, 5);
                context.FillRectangle(HeaderBrush, new Rect(x, section.Y, width, foldHeight));
            }

            var header = LayOutHeader(block, section);
            using (header.Title)
            using (header.Dirty)
            {
                header.Title.Draw(context, header.TitleAt);
                header.Dirty?.Draw(context, header.DirtyAt);
            }

            if (header.MarkAt is { } markAt && block is DiffBlock headerDiff)
            {
                var fileMarks = headerDiff.Marks.Where(mark => mark.Line is null).ToArray();
                DrawMark(context, markAt.X, markAt.Y, fileMarks.Any(mark => mark.Open), fileMarks.All(mark => mark.Muted));
            }
        }

        if (_showKeyboardCursor && _selectionMode == SelectionMode.None && index == _cursor.Block)
        {
            var rowTop = block.IsCollapsed || block is ActivityBlock ? 0
                : BodyOffset(block) + (block is DiffBlock diffBlock ? DiffTops(diffBlock)[_cursor.Row] : _cursor.Row) * LineHeight;
            context.FillRectangle(AccentBrush, new Rect(x, section.Y + rowTop, 2, LineHeight));
        }

        if (block.IsCollapsed)
        {
            return;
        }

        var bodyTop = section.Y + BodyOffset(block);
        switch (block)
        {
            case ProseBlock proseBlock when _proseLayouts.TryGetValue(block, out var prose):
                if (IsSelected(index, 0))
                {
                    context.FillRectangle(SelectionBrush, new Rect(x + 1, bodyTop, width - 2, prose.Height));
                }

                var origin = new Point(x + ProseInset(block), bodyTop + (HasFrame(block) ? 6 : 0));
                if (_selectionMode == SelectionMode.Text)
                {
                    var (start, end) = SelectedColumns(new(index, 0), proseBlock.Document.TextLength);
                    DrawTextHighlight(context, prose, origin, start, end);
                }

                prose.Draw(context, origin);
                RenderedLines += prose.TextLines.Count;
                break;
            case CodeBlock code:
                CodeHighlighter.Request(code, HighlightRun);
                var codeSyntax = code.Syntax;
                var codeKey = DecorationKey(code);
                DrawRows(code.RowCount, (row, rowY) =>
                {
                    if (_markedRow is { } marked && marked.Block == code && marked.Row == row)
                        context.FillRectangle(MarkedRowBrush, new Rect(x + 1, rowY, width - 2, LineHeight));
                    DrawSelection(row, rowY);
                    DrawNumber(row + 1, x, rowY);
                    var (start, text, lineLength) = CodeWindow(code, row);
                    var decorations = LineDecorations(codeKey, row);
                    var inlays = InlaysOn(code, row);
                    DrawLine(row, 0, text,
                        x + Gutter + (start + InlayWidth(inlays, start, end: true)) * _characterWidth - Offset.X, rowY,
                        new Rect(x + Gutter, rowY, Math.Max(0, width - Gutter), LineHeight), start, lineLength,
                        codeSyntax?.GetValueOrDefault(row), decorations: decorations,
                        inlays: inlays is null ? null : new InlayLine(text, start, inlays));
                    if (decorations is not null)
                        DrawVirtualText(context, x + Gutter + (DisplayColumn(code.GetRow(row), lineLength) + InlayWidth(inlays, int.MaxValue) + 2)
                            * _characterWidth - Offset.X, rowY, decorations, x + width);
                });
                break;
            case DiffBlock diff:
                var tops = DiffTops(diff);
                var half = width / 2;
                var sideColumns = DiffColumns(diff, Viewport.Width);
                var fullColumns = DiffFullColumns(diff, Viewport.Width);
                var firstRow = RowAtVisualLine(tops, (int)Math.Floor(-bodyTop / LineHeight));
                for (var row = firstRow; row < diff.RowCount && bodyTop + tops[row] * LineHeight < Bounds.Height; row++)
                {
                    var rowY = bodyTop + tops[row] * LineHeight;
                    var rowHeight = (tops[row + 1] - tops[row] - diff.AnnotationLines(row)) * LineHeight;
                    RenderedLines++;
                    if (diff.Lines.Count == 0 || diff.Lines[row].IsHeader)
                    {
                        if (IsSelected(index, row))
                        {
                            context.FillRectangle(SelectionBrush, new Rect(x + 1, rowY, width - 2, rowHeight));
                        }

                        var header = diff.GetRow(row);
                        var segmentY = rowY;
                        foreach (var (start, length) in TextWrap.Segments(header, fullColumns))
                        {
                            DrawLine(row, -1, header.Substring(start, length), x + 12, segmentY,
                                new Rect(x + 1, segmentY, width - 2, LineHeight), start, header.Length);
                            segmentY += LineHeight;
                        }

                        continue;
                    }

                    var line = diff.Lines[row];
                    if (diff.IsInline)
                    {
                        var kind = line.RightNumber.HasValue ? line.RightKind : line.LeftKind;
                        if (kind is DiffKind.Added or DiffKind.Removed)
                        {
                            context.FillRectangle(kind == DiffKind.Added ? AddedBrush : RemovedBrush,
                                new Rect(x + 1, rowY, width - 2, rowHeight));
                        }

                        if (IsSelected(index, row))
                        {
                            context.FillRectangle(SelectionBrush, new Rect(x + 1, rowY, width - 2, rowHeight));
                        }

                        if (line.LeftNumber is { } oldNumber)
                        {
                            DrawNumber(oldNumber, x, rowY, kind is DiffKind.Added or DiffKind.Removed);
                        }

                        if (line.RightNumber is { } newNumber)
                        {
                            DrawNumber(newNumber, x + Gutter, rowY, kind is DiffKind.Added or DiffKind.Removed);
                        }

                        DrawMarks(row, rowY);
                        var inlineText = DiffBlock.InlineText(line);
                        var inlineSide = line.RightNumber.HasValue ? 1 : 0;
                        var inlineSyntax = diff.Syntax(row, inlineSide);
                        var inlineChanges = kind is DiffKind.Added or DiffKind.Removed ? diff.Changes(row, inlineSide) : null;
                        var inlineDecorations = line.RightNumber is { } inlineNumber ? LineDecorations(DecorationKey(diff), inlineNumber - 1) : null;
                        var inlineInlays = DiffInlaysOn(diff, row, InlineSide);
                        var inlineY = rowY;
                        foreach (var (start, length) in TextWrap.Segments(inlineText, DiffInlineColumns(diff, Viewport.Width), inlineInlays))
                        {
                            var segment = inlineText.Substring(start, length);
                            DrawLine(row, InlineSide, segment, x + 2 * Gutter, inlineY,
                                new Rect(x + 2 * Gutter, inlineY, Math.Max(0, width - 2 * Gutter - 2), LineHeight), start,
                                inlineText.Length, inlineSyntax, inlineChanges, kind == DiffKind.Added ? AddedChangeBrush : RemovedChangeBrush,
                                inlineDecorations, SegmentInlays(segment, start, inlineText.Length, inlineInlays));
                            inlineY += LineHeight;
                        }

                        continue;
                    }

                    DrawSide(line.Left, line.LeftNumber, line.LeftKind, 0, x);
                    DrawSide(line.Right, line.RightNumber, line.RightKind, 1, x + half);
                    DrawMarks(row, rowY);
                    context.DrawLine(BorderPen, new Point(x + half, rowY), new Point(x + half, rowY + rowHeight));
                    void DrawSide(string text, int? number, DiffKind kind, int side, double sideX)
                    {
                        if (kind is DiffKind.Added or DiffKind.Removed)
                        {
                            context.FillRectangle(kind == DiffKind.Added ? AddedBrush : RemovedBrush,
                                new Rect(sideX + 1, rowY, half - 2, rowHeight));
                        }

                        if (IsSelected(index, row))
                        {
                            context.FillRectangle(SelectionBrush, new Rect(sideX + 1, rowY, half - 2, rowHeight));
                        }

                        if (number.HasValue)
                        {
                            DrawNumber(number.Value, sideX, rowY, kind is DiffKind.Added or DiffKind.Removed);
                        }

                        var syntax = diff.Syntax(row, side);
                        var changes = kind is DiffKind.Added or DiffKind.Removed ? diff.Changes(row, side) : null;
                        var decorations = side == 1 && number is { } fileNumber ? LineDecorations(DecorationKey(diff), fileNumber - 1) : null;
                        var inlays = DiffInlaysOn(diff, row, side);
                        var segmentY = rowY;
                        foreach (var (start, length) in TextWrap.Segments(text, sideColumns, inlays))
                        {
                            var segment = text.Substring(start, length);
                            DrawLine(row, side, segment, sideX + Gutter, segmentY,
                                new Rect(sideX + Gutter, segmentY, Math.Max(0, half - Gutter - 2), LineHeight), start,
                                text.Length, syntax, changes, kind == DiffKind.Added ? AddedChangeBrush : RemovedChangeBrush, decorations,
                                SegmentInlays(segment, start, text.Length, inlays));
                            segmentY += LineHeight;
                        }
                    }
                }

                break;

                void DrawMarks(int row, double rowY)
                {
                    foreach (var mark in diff.Marks)
                    {
                        if (mark.Row == row)
                            DrawMark(context, MarkLeft(x, width, diff, mark.Left), rowY, mark.Open, mark.Muted);
                    }
                }
        }

        void DrawSelection(int row, double rowY)
        {
            if (IsSelected(index, row))
            {
                context.FillRectangle(SelectionBrush, new Rect(x + 1, rowY, width - 2, LineHeight));
            }
        }

        void DrawNumber(int number, double x, double rowY, bool changed = false)
        {
            using var layout = CreateText(number.ToString(System.Globalization.CultureInfo.InvariantCulture), changed ? ChangedGutterBrush : MutedBrush);
            layout.Draw(context, new Point(x + Gutter - layout.Width - 12, rowY));
        }

        void DrawRows(int count, Action<int, double> draw)
        {
            var first = Math.Clamp((int)Math.Floor(-bodyTop / LineHeight), 0, count - 1);
            var last = Math.Min(count - 1, (int)Math.Ceiling((Bounds.Height - bodyTop) / LineHeight));
            for (var row = first; row <= last; row++)
            {
                draw(row, bodyTop + row * LineHeight);
                RenderedLines++;
            }
        }

        void DrawLine(int row, int side, string text, double x, double rowY, Rect clip,
            int start = 0, int lineLength = 0, IReadOnlyList<SyntaxSpan>? syntax = null,
            IReadOnlyList<IntralineChange>? changes = null, IBrush? changeBrush = null, List<LineDecoration>? decorations = null,
            InlayLine? inlays = null)
        {
            var key = (index, row, side, start);
            used.Add(key);
            if (!_lineLayouts.TryGetValue(key, out var layout))
            {
                var display = text.Replace("\t", "    ");
                var styles = syntax is { Count: > 0 } ? SyntaxStyles(text, start, syntax) : null;
                if (inlays is not null)
                    (display, styles) = (inlays.Splice(display, blank: false), inlays.Styles(styles, InlayRun()));
                layout = CreateText(display, ForegroundBrush, styles: styles);
                _lineLayouts.Add(key, layout);
            }

            Func<int, bool, int> column = inlays is null ? (at, _) => DisplayColumn(text, at) : inlays.Map;
            using (context.PushClip(clip))
            {
                var origin = new Point(x, rowY);
                foreach (var change in changes ?? [])
                {
                    var from = Math.Max(change.Start, start) - start;
                    var to = Math.Min(change.Start + change.Length, start + text.Length) - start;
                    if (to > from)
                        DrawTextHighlight(context, layout, origin, column(from, false), column(to, true), changeBrush!);
                }

                foreach (var (inlayStart, inlayLength) in inlays?.Spans() ?? [])
                    DrawTextHighlight(context, layout, origin, inlayStart, inlayStart + inlayLength, InlayBackground);

                DrawDecorations(context, layout, origin, text, start, decorations, underlines: false, column);

                if (_selectionMode == SelectionMode.Text && lineLength > 0
                    && (block is not DiffBlock || (_diffSelectionSide is { } selectedSide
                        ? index == _anchor.Block && side == selectedSide
                        : new Position(index, row) == _anchor)))
                {
                    var (left, right) = SelectedColumns(new(index, row), lineLength);
                    DrawTextHighlight(context, layout, origin, column(left - start, false), column(right - start, true));
                }

                layout.Draw(context, origin);
                DrawDecorations(context, layout, origin, text, start, decorations, underlines: true, column);
                if (_showWhitespace && side >= 0 && text.AsSpan().ContainsAny(' ', '\t'))
                {
                    if (!_markerLayouts.TryGetValue(key, out var markers))
                    {
                        var shown = WhitespaceMarkers(text);
                        markers = CreateText(inlays is null ? shown : inlays.Splice(shown, blank: true), ChangedGutterBrush);
                        _markerLayouts.Add(key, markers);
                    }

                    markers.Draw(context, origin);
                }
            }
        }
    }

    internal void RefreshSyntaxHighlighting()
    {
        ClearLayouts();
        InvalidateVisual();
    }

    /// <summary>Draws a muted marker over each space and tab in code and diff text.</summary>
    public bool ShowWhitespace
    {
        get => _showWhitespace;
        set
        {
            if (_showWhitespace != value)
            {
                _showWhitespace = value;
                InvalidateVisual();
            }
        }
    }

    /// <summary>Text with the same display columns as <paramref name="text"/>, showing only whitespace markers.</summary>
    private static string WhitespaceMarkers(string text)
    {
        var markers = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            markers.Append(character switch
            {
                ' ' => "·",
                '\t' => "→   ",
                _ when char.IsLowSurrogate(character) => "",
                _ => " ",
            });
        }

        return markers.ToString();
    }

    private List<ValueSpan<TextRunProperties>> SyntaxStyles(string text, int start, IReadOnlyList<SyntaxSpan> syntax)
    {
        var styles = new List<ValueSpan<TextRunProperties>>();
        var previous = 0;
        foreach (var span in syntax.OrderBy(span => span.Start))
        {
            var first = Math.Max(previous, DisplayColumn(text, span.Start - start));
            var end = DisplayColumn(text, span.Start + span.Length - start);
            if (end > first)
            {
                var weight = SyntaxTheme.Weight(span.Kind);
                styles.Add(new(first, end - first, new GenericTextRunProperties(
                    weight == FontWeight.Normal ? _codeFont : new Typeface(_codeFont.FontFamily, weight: weight), 13,
                    foregroundBrush: SyntaxTheme.Brush(span.Kind))));
                previous = end;
            }
        }

        return styles;
    }

    private (int Start, string Text, int LineLength) CodeWindow(CodeBlock code, int row)
    {
        var line = code.Document.GetLineByNumber(row + 1);
        var first = Math.Max(0, (int)(Offset.X / _characterWidth) - 2);
        var start = Math.Min(line.Length, first);
        // Inlays before the window push it right, so it starts sooner to still cover the left of the view.
        var inlays = InlaysOn(code, row);
        while (start > 0 && start + InlayWidth(inlays, start, end: true) > first)
        {
            start--;
        }

        if (start > 0 && start < line.Length && char.IsLowSurrogate(code.Document.GetCharAt(line.Offset + start)))
        {
            start--;
        }

        var length = Math.Min(WindowCharacters, line.Length - start);
        if (length > 0 && char.IsHighSurrogate(code.Document.GetCharAt(line.Offset + start + length - 1)))
        {
            length--;
        }

        return (start, code.Document.GetText(line.Offset + start, length), line.Length);
    }

    private int HitTextColumn(Position position, Point point)
    {
        var block = _blocks[position.Block];
        var section = GetSectionBounds(position.Block);
        var x = section.X;
        var y = point.Y - section.Y - BodyOffset(block);
        if (block is ProseBlock prose)
        {
            var relativePoint = new Point(point.X - x - ProseInset(block), y - (HasFrame(block) ? 6 : 0));
            if (_proseLayouts.TryGetValue(block, out var layout))
            {
                return layout.HitTestPoint(relativePoint).TextPosition;
            }

            using var temporary = CreateText(prose.Document.Text, ForegroundBrush,
                ProseWidth(block, Viewport.Width), wrap: true, prose: true);
            return temporary.HitTestPoint(relativePoint).TextPosition;
        }

        if (block is DiffBlock diff)
        {
            var side = _diffSelectionSide;
            var text = SelectionText(position);
            if (text is null)
            {
                return 0;
            }

            var relativeY = y - DiffTops(diff)[position.Row] * LineHeight;
            var columns = side == InlineSide ? DiffInlineColumns(diff, Viewport.Width)
                : side.HasValue ? DiffColumns(diff, Viewport.Width) : DiffFullColumns(diff, Viewport.Width);
            var inlays = DiffInlaysOn(diff, position.Row, side ?? -1);
            var segments = TextWrap.Segments(text, columns, inlays);
            if (relativeY >= segments.Count * LineHeight)
            {
                return text.Length;
            }

            var visualLine = Math.Max(0, (int)Math.Floor(relativeY / LineHeight));
            var (start, length) = segments[visualLine];
            var inset = side == InlineSide ? 2 * Gutter : side.HasValue ? Gutter + side.Value * section.Width / 2 : 12;
            var segment = text.Substring(start, length);
            return HitLineColumn(position, side ?? -1, start, segment, point.X - x - inset,
                SegmentInlays(segment, start, text.Length, inlays));
        }

        var (codeStart, codeText, _) = CodeWindow((CodeBlock)block, position.Row);
        var codeInlays = InlaysOn((CodeBlock)block, position.Row);
        return HitLineColumn(position, 0, codeStart, codeText,
            point.X - x - Gutter - (codeStart + InlayWidth(codeInlays, codeStart, end: true)) * _characterWidth + Offset.X,
            codeInlays is null ? null : new InlayLine(codeText, codeStart, codeInlays));
    }

    private int HitLineColumn(Position position, int side, int start, string text, double x, InlayLine? inlays = null)
    {
        var point = new Point(x, LineHeight / 2);
        int display;
        if (_lineLayouts.TryGetValue((position.Block, position.Row, side, start), out var layout))
        {
            display = layout.HitTestPoint(point).TextPosition;
        }
        else
        {
            var shown = text.Replace("\t", "    ");
            using var temporary = CreateText(inlays is null ? shown : inlays.Splice(shown, blank: false), ForegroundBrush);
            display = temporary.HitTestPoint(point).TextPosition;
        }

        if (inlays is not null)
            display = inlays.Unmap(display);
        for (var i = 0; i < text.Length; i++)
        {
            var width = text[i] == '\t' ? TextWrap.TabWidth : 1;
            if (display < width)
            {
                return start + i + (display >= 2 ? 1 : 0);
            }

            display -= width;
        }

        return start + text.Length;
    }

    private string? SelectionText(Position position)
    {
        var block = _blocks[position.Block];
        if (block.IsCollapsed)
        {
            return null;
        }

        if (block is DiffBlock diff)
        {
            if (_anchor.Block != position.Block)
            {
                return null;
            }

            if (_diffSelectionSide is not { } side)
            {
                return position == _anchor ? diff.GetRow(position.Row) : null;
            }

            if (diff.Lines.Count == 0)
                return null;
            var line = diff.Lines[position.Row];
            return line.IsHeader ? null : side == InlineSide ? DiffBlock.InlineText(line) : side == 0
                ? (line.LeftNumber.HasValue ? line.Left : null)
                : (line.RightNumber.HasValue ? line.Right : null);
        }

        return block is CodeBlock or ProseBlock ? block.GetRow(position.Row) : null;
    }

    private (int Start, int End) SelectedColumns(Position position, int length)
    {
        var order = _anchor.CompareTo(_cursor);
        var (start, end) = Selection();
        if (position.CompareTo(start) < 0 || position.CompareTo(end) > 0)
        {
            return (0, 0);
        }

        if (order == 0)
        {
            return (Math.Clamp(Math.Min(_anchorColumn, _cursorColumn), 0, length),
                Math.Clamp(Math.Max(_anchorColumn, _cursorColumn), 0, length));
        }

        return (position == start ? Math.Clamp(order < 0 ? _anchorColumn : _cursorColumn, 0, length) : 0,
            position == end ? Math.Clamp(order < 0 ? _cursorColumn : _anchorColumn, 0, length) : length);
    }

    private static int DisplayColumn(string text, int sourceColumn)
    {
        var column = 0;
        foreach (var character in text.AsSpan(0, Math.Clamp(sourceColumn, 0, text.Length)))
        {
            column += character == '\t' ? TextWrap.TabWidth : 1;
        }

        return column;
    }

    private static void DrawTextHighlight(DrawingContext context, TextLayout layout, Point origin, int start, int end,
        IBrush? brush = null)
    {
        if (end > start)
        {
            foreach (var rect in layout.HitTestTextRange(start, end - start))
            {
                context.FillRectangle(brush ?? SelectionBrush, new Rect(origin + new Vector(rect.X, rect.Y), rect.Size));
            }
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || IsChildSource(e.Source))
        {
            return;
        }

        var point = e.GetPosition(this);
        var position = HitTest(point);
        if (position is { } marked && _blocks[marked.Block] is DiffBlock { IsCollapsed: false } markedDiff
            && MarksOn(markedDiff, marked.Row) is { Count: > 0 } rowMarks)
        {
            var markSection = GetSectionBounds(marked.Block);
            var hits = rowMarks.Where(mark => MarkLeft(markSection.X, markSection.Width, markedDiff, mark.Left) is var left
                && point.X >= left - 4 && point.X < left + 16).Select(mark => mark.Key).ToArray();
            if (hits.Length > 0)
            {
                e.Handled = true;
                MarkActivated?.Invoke(markedDiff, hits);
                return;
            }
        }

        Focus();
        _showKeyboardCursor = false;
        SurfaceMoved();
        if (position is not { } hit)
        {
            _selectionMode = SelectionMode.None;
            InvalidateVisual();
            return;
        }

        var block = _blocks[hit.Block];
        var section = GetSectionBounds(hit.Block);
        var headerY = point.Y - section.Y;
        var withinSection = point.X >= section.Left && point.X < section.Right;
        if (withinSection && headerY >= 0 && headerY < FoldHeaderHeight(block) && block is DiffBlock headerDiff
            && point.X >= section.Right - HeaderMarkInset - 4 && point.X < section.Right - HeaderMarkInset + 16
            && headerDiff.Marks.Where(mark => mark.Line is null).Select(mark => mark.Key).ToArray() is { Length: > 0 } fileKeys)
        {
            e.Handled = true;
            MarkActivated?.Invoke(headerDiff, fileKeys);
            return;
        }

        foreach (var text in _annotations.SelectMany(control => control.GetVisualDescendants()).OfType<SelectableTextBlock>())
            text.ClearSelection();
        if (withinSection && headerY >= 0 && headerY < FoldHeaderHeight(block))
        {
            ToggleBlock(hit.Block);
        }
        else if (withinSection && IsTextBody(block) && headerY >= BodyOffset(block))
        {
            int? side = block is DiffBlock diff && diff.Lines.Count > 0 && !diff.Lines[hit.Row].IsHeader
                ? diff.IsInline ? InlineSide : point.X < section.Center.X ? 0 : 1 : null;
            var extend = e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _selectionMode == SelectionMode.Text
                && _diffSelectionSide == side
                && (block is not DiffBlock ? _blocks[_anchor.Block] is not DiffBlock
                    : side.HasValue ? _anchor.Block == hit.Block : _anchor == hit);
            _cursor = hit;
            _diffSelectionSide = side;
            if (side is 0 or 1 && _readSide != side)
            {
                _readSide = side.Value;
                // Reading the right side of an editable diff swaps its rows for its file's lines.
                LinesChanged();
            }
            if (!extend)
            {
                _anchor = hit;
            }

            _cursorColumn = HitTextColumn(hit, point);
            if (!extend)
            {
                _anchorColumn = _cursorColumn;
            }

            _selectionMode = SelectionMode.Text;
            _dragging = true;
            e.Pointer.Capture(this);
        }
        else
        {
            _cursor = _anchor = hit;
            _selectionMode = SelectionMode.None;
        }

        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging)
        {
            return;
        }

        var point = e.GetPosition(this);
        if (_blocks[_anchor.Block] is DiffBlock diff)
        {
            var y = point.Y - GetSectionBounds(_anchor.Block).Y - BodyOffset(diff);
            _cursor = _diffSelectionSide.HasValue
                ? new(_anchor.Block, RowAtVisualLine(DiffTops(diff), (int)Math.Floor(y / LineHeight)))
                : _anchor;
        }
        else if (HitTest(point) is { } hit && IsTextBody(_blocks[hit.Block]) && _blocks[hit.Block] is not DiffBlock)
        {
            _cursor = hit;
        }
        else
        {
            return;
        }

        _cursorColumn = HitTextColumn(_cursor, point);
        SurfaceMoved();
        InvalidateVisual();
    }

    private static bool IsTextBody(SurfaceBlock block) =>
        !block.IsCollapsed && block is CodeBlock or ProseBlock or DiffBlock;

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragging)
        {
            _dragging = false;
            e.Pointer.Capture(null);
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _dragging = false;
        base.OnPointerCaptureLost(e);
    }

    private void CodeColorsChanged(CodeBlock block)
    {
        if (_blocks.Contains(block))
            RefreshSyntaxHighlighting();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CodeHighlighter.Changed += CodeColorsChanged;
        base.OnAttachedToVisualTree(e);
        if (TopLevel.GetTopLevel(this) is { } top)
            KeyRouter.For(top);
    }

    static DocumentSurface()
    {
        const string Context = "document";
        KeyMap.Map<DocumentSurface>(Context, "<PageDown>", "Scroll down a page", (surface, _) => surface.ScrollPage(1));
        KeyMap.Map<DocumentSurface>(Context, "<PageUp>", "Scroll up a page", (surface, _) => surface.ScrollPage(-1));
        KeyMap.Map<DocumentSurface>(Context, "za", "Toggle fold", (surface, _) => surface.ToggleFoldAtCursor());
        KeyMap.Map<DocumentSurface>(Context, "<Space>", "Toggle fold", (surface, _) => surface.ToggleFoldAtCursor());
        KeyMap.Map<DocumentSurface>(Context, "<CR>", "Expand activity or edit draft", (surface, _) => surface.ActivateAtCursor(edit: false));
        KeyMap.Map<DocumentSurface>(Context, "i", "Edit draft", (surface, _) => surface.ActivateAtCursor(edit: true));
        KeyMap.Map<DocumentSurface>(Context, "<C-c>", "Copy selection", (surface, _) => surface.CopySelection());
        KeyMap.Map<DocumentSurface>(Context, "<C-S-c>", "Copy selection", (surface, _) => surface.CopySelection());
        KeyMap.Map<DocumentSurface>(Context, "<C-w>h", "Read the diff's left side", (surface, _) => surface.SwitchReadSide(0));
        KeyMap.Map<DocumentSurface>(Context, "<C-w>l", "Read the diff's right side", (surface, _) => surface.SwitchReadSide(1));
        KeyMap.Map<DocumentSurface>(Context, "\\j", "Next change", (surface, request) => surface.MoveToChange(request.Count));
        KeyMap.Map<DocumentSurface>(Context, "\\k", "Previous change", (surface, request) => surface.MoveToChange(-request.Count));
    }

    private bool HasRows => _blocks.Count > 0;


    private bool ScrollPage(double pages)
    {
        if (!HasRows)
            return false;

        Offset += new Vector(0, (Viewport.Height - LineHeight) * pages);
        return true;
    }

    private bool ToggleFoldAtCursor()
    {
        if (!HasRows || (FoldHeaderHeight(_blocks[_cursor.Block]) <= 0 && _blocks[_cursor.Block] is not ActivityBlock))
            return false;

        ToggleBlock(_cursor.Block);
        _showKeyboardCursor = true;
        RevealCursor();
        return true;
    }

    private bool ActivateAtCursor(bool edit)
    {
        if (!HasRows)
            return false;

        switch (_blocks[_cursor.Block])
        {
            case ActivityBlock when !edit:
                return ToggleFoldAtCursor();
            case DraftBlock draft:
                if (draft.IsCollapsed)
                    ToggleBlock(_cursor.Block);
                UpdateLayout();
                _drafts[draft].Editor.Focus();
                return true;
            default:
                return false;
        }
    }

    private bool CopySelection()
    {
        // Text selected in a comment card is copied in preference to the diff's own selection.
        if (_annotations.SelectMany(control => control.GetVisualDescendants()).OfType<SelectableTextBlock>()
                .FirstOrDefault(block => !string.IsNullOrEmpty(block.SelectedText)) is { } card)
        {
            _ = CopyAsync(card.SelectedText, "Copied selected text.");
            return true;
        }

        var text = GetSelectedText();
        if (text.Length == 0)
            return true;

        _ = CopyAsync(text, "Copied selected text.");
        return true;
    }

    private async Task CopyAsync(string text, string message)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            StatusChanged?.Invoke("The clipboard is unavailable.");
            return;
        }

        try
        {
            await clipboard.SetTextAsync(text);
            StatusChanged?.Invoke(message);
        }
        catch (Exception error) when (error is IOException or System.Runtime.InteropServices.COMException)
        {
            StatusChanged?.Invoke($"Couldn't copy text: {error.Message}");
        }
    }

    /// <summary>Moves to the first row of the next (or, for negative counts, previous) run of changed diff lines.</summary>
    private bool MoveToChange(int count)
    {
        if (!HasRows)
            return false;

        var position = _cursor;
        var direction = Math.Sign(count);
        for (var found = 0; found < Math.Abs(count); found++)
        {
            if (FindChange(position, direction) is not { } next)
            {
                if (found == 0)
                {
                    StatusChanged?.Invoke(direction > 0 ? "No later changes." : "No earlier changes.");
                    return true;
                }

                break;
            }

            position = next;
        }

        _cursor = position;
        RevealChange(position);
        CursorMoved();
        return true;
    }

    /// <summary>
    /// Scrolls a run of changed rows to the middle of the viewport, or its first row to the scroll margin when it's
    /// taller than the viewport. A run already shown in the middle half stays put, so nearby changes don't make the
    /// view jump. This takes the place of the cursor's usual reveal, whose margin would undo centering in short views.
    /// </summary>
    private void RevealChange(Position start)
    {
        if (_blocks[start.Block] is not DiffBlock diff)
        {
            RevealCursor();
            return;
        }

        var last = start.Row;
        while (last + 1 <= LastRow(start.Block) && IsChangedRow(diff, last + 1))
            last++;

        var (top, firstHeight) = RowExtent(start.Block, start.Row);
        var (lastTop, lastHeight) = RowExtent(start.Block, last);
        var bottom = lastTop + lastHeight;
        var height = Viewport.Height;
        if (bottom - top > height)
            Offset = new(Offset.X, top - ScrollMargin(firstHeight));
        else if (top < Offset.Y + height / 4 || bottom > Offset.Y + height * 3 / 4)
            Offset = new(Offset.X, (top + bottom - height) / 2);

        InvalidateVisual();
    }

    private Position? FindChange(Position from, int direction)
    {
        var position = from;
        while (Step(ref position, direction))
        {
            if (IsChangeStart(position))
                return position;
        }

        return null;
    }

    private bool Step(ref Position position, int direction)
    {
        var row = position.Row + direction;
        if (row >= 0 && row <= LastRow(position.Block))
        {
            position = position with { Row = row };
            return true;
        }

        var block = position.Block + direction;
        if (block < 0 || block >= _blocks.Count)
            return false;

        position = new(block, direction > 0 ? 0 : LastRow(block));
        return true;
    }

    /// <summary>Raised when <see cref="OverviewMarks"/> may have changed, such as after an edit.</summary>
    internal event Action? OverviewChanged;

    private int _overviewStamp;
    private (int Stamp, double Width, IReadOnlyList<OverviewMark> Marks)? _overview;

    private void OverviewInvalidated()
    {
        _overviewStamp++;
        OverviewChanged?.Invoke();
    }

    /// <summary>
    /// Runs of added, removed, and modified rows where they lie in the document, for an overview of the whole of it
    /// beside the scroll position.
    /// </summary>
    internal IReadOnlyList<OverviewMark> OverviewMarks
    {
        get
        {
            if (_overview is { } cached && cached.Stamp == _overviewStamp && cached.Width == Viewport.Width)
                return cached.Marks;

            var marks = new List<OverviewMark>();
            for (var index = 0; index < _blocks.Count; index++)
            {
                if (_blocks[index] is not DiffBlock { IsCollapsed: false } diff)
                    continue;

                var lines = diff.Lines;
                var start = 0;
                OverviewKind? run = null;
                for (var row = 0; row <= lines.Count; row++)
                {
                    var kind = row < lines.Count ? ChangeKind(lines[row]) : null;
                    if (kind == run)
                        continue;
                    if (run is { } finished)
                        marks.Add(Mark(index, start, row - 1, finished));
                    run = kind;
                    start = row;
                }
            }

            AddDiagnosticMarks(marks);
            _overview = (_overviewStamp, Viewport.Width, marks);
            return marks;

            OverviewMark Mark(int block, int first, int last, OverviewKind kind)
            {
                var (top, _) = RowExtent(block, first);
                var (lastTop, lastHeight) = RowExtent(block, last);
                return new(block, first, top, lastTop + lastHeight - top, kind);
            }

            static OverviewKind? ChangeKind(ProjectedDiffLine line) => line.IsHeader ? null
                : (line.LeftKind == DiffKind.Removed, line.RightKind == DiffKind.Added) switch
                {
                    (true, true) => OverviewKind.Modified,
                    (true, false) => OverviewKind.Removed,
                    (false, true) => OverviewKind.Added,
                    _ => line.LeftKind == DiffKind.Added || line.RightKind == DiffKind.Added ? OverviewKind.Added
                        : line.RightKind == DiffKind.Removed ? OverviewKind.Removed : null,
                };
        }
    }

    /// <summary>Moves the cursor to the start of a run the overview ruler marks.</summary>
    internal void RevealMark(OverviewMark mark)
    {
        FocusRow(mark.Block, mark.Row);
        Focus();
    }

    /// <summary>Puts the cursor on a row and scrolls it to the middle of the viewport.</summary>
    internal void FocusRow(int block, int row)
    {
        if (block < 0 || block >= _blocks.Count)
            return;
        _cursor = _anchor = new(block, Math.Clamp(row, 0, LastRow(block)));
        _cursorColumn = _anchorColumn = 0;
        _selectionMode = SelectionMode.None;
        _showKeyboardCursor = true;
        SurfaceMoved();
        var (top, height) = RowExtent(block, _cursor.Row);
        Offset = new(Offset.X, top - (Viewport.Height - height) / 2);
        InvalidateVisual();
    }

    /// <summary>The first row of the first run of changed lines, or null when the shown diffs change nothing.</summary>
    internal (int Block, int Row)? FirstChange()
    {
        for (var block = 0; block < _blocks.Count; block++)
        {
            if (_blocks[block] is not DiffBlock { IsCollapsed: false })
                continue;
            for (var row = 0; row <= LastRow(block); row++)
            {
                if (IsChangeStart(new(block, row)))
                    return (block, row);
            }
        }

        return null;
    }

    /// <summary>Puts the cursor on the first change, scrolled to show a few lines of context above it.</summary>
    internal void FocusFirstChange()
    {
        if (FirstChange() is not { } change)
            return;

        _cursor = _anchor = new(change.Block, change.Row);
        _cursorColumn = _anchorColumn = 0;
        _selectionMode = SelectionMode.None;
        _showKeyboardCursor = true;
        SurfaceMoved();
        Offset = new(Offset.X, RowExtent(change.Block, change.Row).Top - ScrollOffLines * LineHeight);
        InvalidateVisual();
    }

    private bool IsChangeStart(Position position)
    {
        if (_blocks[position.Block] is not DiffBlock { IsCollapsed: false } diff)
            return false;

        return IsChangedRow(diff, position.Row) && (position.Row == 0 || !IsChangedRow(diff, position.Row - 1));
    }

    private static bool IsChangedRow(DiffBlock diff, int row) => row < diff.Lines.Count && diff.Lines[row] is { IsHeader: false } line
        && (line.LeftKind is DiffKind.Added or DiffKind.Removed || line.RightKind is DiffKind.Added or DiffKind.Removed);

    private void CursorMoved()
    {
        SurfaceMoved();
        if (_selectionMode != SelectionMode.Rows)
        {
            _anchor = _cursor;
            _selectionMode = SelectionMode.None;
        }

        _showKeyboardCursor = true;
        CaretMoved?.Invoke();
    }

    private void RevealCursor()
    {
        var (y, rowHeight) = RowExtent(_cursor.Block, _cursor.Row);
        var margin = ScrollMargin(rowHeight);
        if (y - margin < Offset.Y)
        {
            Offset = new(Offset.X, y - margin);
        }
        else if (y + rowHeight + margin > Offset.Y + Viewport.Height)
        {
            Offset = new(Offset.X, Math.Min(y - margin, y + rowHeight + margin - Viewport.Height));
        }

        InvalidateVisual();
    }

    /// <summary>
    /// The space kept visible above and below the cursor, like Vim's <c>scrolloff</c>, shrunk in short viewports so
    /// the cursor's row still fits. Scrolling stops at the document's ends, where the cursor can reach the edge.
    /// </summary>
    private double ScrollMargin(double rowHeight) =>
        Math.Clamp((Viewport.Height - rowHeight) / 2, 0, ScrollOffLines * LineHeight);

    private const int ScrollOffLines = 5;

    /// <summary>Where a display row lies in the document, in the same coordinates as <see cref="Offset"/>.</summary>
    internal (double Top, double Height) RowExtent(int blockIndex, int row)
    {
        var block = _blocks[blockIndex];
        if (block.IsCollapsed || block is ActivityBlock)
            return (_heights.GetTop(blockIndex) + TopContentInset(block), LineHeight);
        var (rowTop, rowHeight) = block is DiffBlock diff && DiffTops(diff) is var tops
            ? (tops[row] * LineHeight, (tops[row + 1] - tops[row] - diff.AnnotationLines(row)) * LineHeight)
            : (row * LineHeight, LineHeight);
        return (_heights.GetTop(blockIndex) + BodyInset(block) + rowTop, rowHeight);
    }


    private int LastRow(int block) => _blocks[block].IsCollapsed ? 0 : _blocks[block].RowCount - 1;

    private void ToggleBlock(int index)
    {
        var block = _blocks[index];
        block.IsCollapsed = !block.IsCollapsed;
        _cursor = _anchor = new(index, 0);
        _cursorColumn = _anchorColumn = 0;
        LinesChanged();
        _selectionMode = SelectionMode.None;
        if (block is ActivityBlock)
        {
            var horizontalOffset = Offset.X;
            SetBlocks(_roots, preservePosition: true);
            Offset = new(horizontalOffset, Offset.Y);
        }
        else
        {
            ContentChanged(block);
        }
    }

    private Position? HitTest(Point point)
    {
        var index = _heights.FindBlock(point.Y + Offset.Y);
        if (index < 0)
        {
            return null;
        }

        var y = point.Y + Offset.Y - _heights.GetTop(index) - BodyInset(_blocks[index]);
        if (_blocks[index] is DiffBlock { IsCollapsed: false } diff)
        {
            return new(index, Math.Clamp(RowAtVisualLine(DiffTops(diff), (int)Math.Floor(y / LineHeight)), 0, LastRow(index)));
        }

        var row = (int)Math.Floor(y / LineHeight);
        return new(index, Math.Clamp(row, 0, LastRow(index)));
    }

    private static int RowAtVisualLine(int[] tops, int line)
    {
        var found = Array.BinarySearch(tops, Math.Max(0, line));
        return Math.Clamp(found >= 0 ? found : ~found - 1, 0, Math.Max(0, tops.Length - 2));
    }

    private int DiffColumns(SurfaceBlock block, double surfaceWidth) =>
        Math.Max(8, (int)((BlockWidth(block, surfaceWidth) / 2 - Gutter - 4) / _characterWidth));

    private int DiffFullColumns(SurfaceBlock block, double surfaceWidth) =>
        Math.Max(8, (int)((BlockWidth(block, surfaceWidth) - 16) / _characterWidth));

    private int DiffInlineColumns(SurfaceBlock block, double surfaceWidth) =>
        Math.Max(8, (int)((BlockWidth(block, surfaceWidth) - 2 * Gutter - 4) / _characterWidth));

    private int[] DiffTops(DiffBlock diff) =>
        diff.RowTops(DiffColumns(diff, Viewport.Width), DiffFullColumns(diff, Viewport.Width),
            DiffInlineColumns(diff, Viewport.Width), DiffInlays(diff));

    private (Position Start, Position End) Selection() =>
        _anchor.CompareTo(_cursor) <= 0 ? (_anchor, _cursor) : (_cursor, _anchor);

    private bool IsSelected(int block, int row)
    {
        if (_selectionMode != SelectionMode.Rows)
        {
            return false;
        }

        var (start, end) = Selection();
        var position = new Position(block, row);
        return position.CompareTo(start) >= 0 && position.CompareTo(end) <= 0;
    }

    private void AddDraft(DraftBlock draft)
    {
        var editor = new DraftEditor(draft.Document);
        editor.StatusChanged += message => StatusChanged?.Invoke(message);
        AutomationProperties.SetName(editor, draft.Title);
        var resize = new Button { Content = "More space", FontSize = 12 };
        resize.Click += (_, _) =>
        {
            draft.EditorHeight = draft.EditorHeight >= 320 ? 128 : draft.EditorHeight + 96;
            resize.Content = draft.EditorHeight >= 320 ? "Less space" : "More space";
            ContentChanged(draft);
        };
        var submit = new Button { Content = "Keep locally", FontSize = 12 };
        submit.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(draft.Document.Text))
            {
                DraftSubmitted?.Invoke(draft, draft.Document.Text);
            }
        };
        AddChild(editor);
        AddChild(resize);
        AddChild(submit);
        _drafts.Add(draft, new(editor, submit, resize));
    }

    private static bool IsDraftSource(object? source) =>
        source is Visual visual && (visual is DraftEditor or Button
            || visual.FindAncestorOfType<DraftEditor>() is not null
            || visual.FindAncestorOfType<Button>() is not null);

    /// <summary>True for input aimed at a hosted control, such as a draft editor or an annotation, rather than the text.</summary>
    private bool IsChildSource(object? source) =>
        IsDraftSource(source) || source is Visual visual && visual != this && this.IsVisualAncestorOf(visual);

    /// <summary>A comment bubble in a line's gutter, outlined when its threads are open and dimmed when resolved.</summary>
    private static void DrawMark(DrawingContext context, double x, double rowY, bool open, bool muted)
    {
        var brush = muted ? MutedBrush : AccentBrush;
        var bubble = new Rect(x, rowY + 5, 12, 9);
        if (open)
            context.DrawRectangle(null, new Pen(brush, 1.2), bubble.Deflate(0.6), 2, 2);
        else
            context.DrawRectangle(brush, null, bubble, 2, 2);
        var tail = new StreamGeometry();
        using (var geometry = tail.Open())
        {
            geometry.BeginFigure(new Point(x + 3, rowY + 14), true);
            geometry.LineTo(new Point(x + 3, rowY + 17));
            geometry.LineTo(new Point(x + 6, rowY + 14));
            geometry.EndFigure(true);
        }

        context.DrawGeometry(brush, null, tail);
    }

    private const double HeaderMarkInset = 28;

    /// <summary>The space a file's comment bubble takes from the header title: the bubble and a gap before it.</summary>
    private const double HeaderMarkSpace = 16;

    /// <summary>
    /// Lays out a block's header: its title, trimmed when needed so the unsaved-changes marker and the file's comment
    /// bubble after it stay whole and don't overlap.
    /// </summary>
    private (TextLayout Title, TextLayout? Dirty, Point TitleAt, Point DirtyAt, Point? MarkAt) LayOutHeader(SurfaceBlock block, Rect section)
    {
        var (x, width) = (section.X, section.Width);
        var foldHeight = FoldHeaderHeight(block);
        var hasMark = block is DiffBlock diff && diff.Marks.Any(mark => mark.Line is null);
        var dirty = block is DiffBlock { File.IsDirty: true } or CodeBlock { IsDirty: true }
            ? CreateText(" [+]", AccentBrush) : null;
        var titleWidth = Math.Max(0, width - 2 * TextInset - (dirty?.WidthIncludingTrailingWhitespace ?? 0)
            - (hasMark ? HeaderMarkSpace : 0));
        var title = CreateText($"{(block.IsCollapsed ? "+" : "-")}  {block.Title}", AccentBrush, titleWidth,
            prose: block is ActivityBlock, trimming: dirty is null ? null : TextTrimming.CharacterEllipsis);
        var titleAt = new Point(x + 12, section.Y + (block.Transcript is null ? 9 : (foldHeight - title.Height) / 2));
        return (title, dirty, titleAt, titleAt.WithX(titleAt.X + Math.Min(titleWidth, title.WidthIncludingTrailingWhitespace)),
            hasMark ? new Point(x + width - HeaderMarkInset, section.Y + (foldHeight - 21) / 2) : null);
    }

    /// <summary>Where a block's header draws its title, unsaved-changes marker, and file comment bubble.</summary>
    internal (Rect Title, Rect? Dirty, Rect? Mark) HeaderBounds(int index)
    {
        var header = LayOutHeader(_blocks[index], GetSectionBounds(index));
        using (header.Title)
        using (header.Dirty)
        {
            var title = new Rect(header.TitleAt, new Size(header.Title.WidthIncludingTrailingWhitespace, header.Title.Height));
            Rect? dirty = header.Dirty is { } marker
                ? new Rect(header.DirtyAt, new Size(marker.WidthIncludingTrailingWhitespace, marker.Height)) : null;
            Rect? mark = header.MarkAt is { } at ? new Rect(at.X, at.Y + 5, 12, 12) : null;
            return (title, dirty, mark);
        }
    }

    /// <summary>The left edge of a gutter mark: the start of the left half for the left side of a split diff.</summary>
    private static double MarkLeft(double x, double width, DiffBlock diff, bool left) =>
        x + (diff.IsInline || left ? 3 : width / 2 + 3);

    private void AddChild(Control control)
    {
        VisualChildren.Add(control);
        LogicalChildren.Add(control);
    }

    private void RemoveChild(Control control)
    {
        LogicalChildren.Remove(control);
        VisualChildren.Remove(control);
    }

    private void RebuildHeights(bool invalidate = true)
    {
        OverviewInvalidated();
        _heights = new(_blocks.Select(EstimateHeight));
        _contentWidth = Math.Max(Viewport.Width, _blocks.Select(block => block switch
        {
            CodeBlock code => (code.MaximumColumns + InlayColumns(code)) * _characterWidth + Gutter
                + BlockLeft(code) + Padding + 2 * UserContentInset(code),
            DiffBlock => Viewport.Width,
            _ => Viewport.Width,
        }).DefaultIfEmpty(Viewport.Width).Max());
        if (invalidate)
        {
            InvalidateMeasure();
            InvalidateVisual();
            RaiseScrollInvalidated(EventArgs.Empty);
        }
    }

    private static bool HasFrame(SurfaceBlock block) =>
        block is not ActivityBlock && block.Transcript is not { IsOutput: true }
        && (block is not ProseBlock || block.Transcript is null);

    internal Rect GetSectionBounds(int index)
    {
        var block = _blocks[index];
        var (left, width) = BlockLayout(block, Bounds.Width);
        var side = UserContentInset(block);
        var top = TopContentInset(block);
        return new Rect(left + side, _heights.GetTop(index) - Offset.Y + top, Math.Max(1, width - 2 * side),
            _heights[index] - top - BottomContentInset(block));
    }

    internal Rect GetUserCardSegmentBounds(int index)
    {
        var block = _blocks[index];
        var (left, width) = BlockLayout(block, Bounds.Width);
        var top = block.Transcript?.StartsUserMessage == true ? TranscriptMargin : 0;
        var bottom = block.Transcript?.EndsUserMessage == true ? TranscriptMargin : 0;
        return new Rect(left, _heights.GetTop(index) - Offset.Y + top, width, _heights[index] - top - bottom);
    }

    internal static (double Left, double Width) BlockLayout(SurfaceBlock block, double surfaceWidth) =>
        (BlockLeft(block), BlockWidth(block, surfaceWidth));
    private static double BlockLeft(SurfaceBlock block) => block.Transcript switch
    {
        { IsUser: true } => Padding + 96,
        { } transcript => Padding + 36 + 18 * transcript.Depth,
        _ => Padding,
    };
    private static double BlockWidth(SurfaceBlock block, double width) =>
        Math.Max(1, width - BlockLeft(block) - Padding);
    private static double UserContentInset(SurfaceBlock block) =>
        block.Transcript?.IsUser == true ? TextInset : 0;
    private static double ProseInset(SurfaceBlock block) => TextInset - UserContentInset(block);
    private static double ProseWidth(SurfaceBlock block, double width) =>
        Math.Max(40, BlockWidth(block, width) - 2 * TextInset);
    private static double TopContentInset(SurfaceBlock block) => block.Transcript switch
    {
        { StartsUserMessage: true } => TranscriptMargin + TextInset,
        { Speaker: not null } => LineHeight + 3 * TranscriptMargin,
        not null => TranscriptMargin,
        _ => 0,
    };
    private static double BottomContentInset(SurfaceBlock block) => block.Transcript switch
    {
        { EndsUserMessage: true } => TranscriptMargin + TextInset,
        not null => TranscriptMargin,
        _ => Gap,
    };
    private static double FoldHeaderHeight(SurfaceBlock block) =>
        HasFrame(block) ? HeaderHeight : block is ActivityBlock ? 26 : 0;
    private static double BodyOffset(SurfaceBlock block) =>
        FoldHeaderHeight(block) + (HasFrame(block) ? FrameBodyPadding : 0);
    private static double BodyInset(SurfaceBlock block) =>
        TopContentInset(block) + BodyOffset(block);

    private static double ProseHeight(SurfaceBlock block, double textHeight) =>
        TopContentInset(block) + FoldHeaderHeight(block) + textHeight
        + (HasFrame(block) ? Padding * 2 : 0) + BottomContentInset(block);

    private double EstimateHeight(SurfaceBlock block) => block.IsCollapsed || block is ActivityBlock
        ? TopContentInset(block) + FoldHeaderHeight(block) + BottomContentInset(block) : block switch
    {
        ProseBlock prose when _proseLayouts.TryGetValue(prose, out var layout) =>
            ProseHeight(block, layout.Height),
        ProseBlock prose => ProseHeight(block, LineHeight
            * Math.Max(prose.Document.LineCount,
                Math.Ceiling(prose.Document.TextLength / (ProseWidth(block, Viewport.Width) / 8)))),
        DraftBlock draft => HeaderHeight + draft.EditorHeight + 56 + Gap,
        _ => TopContentInset(block) + FoldHeaderHeight(block)
            + (block is DiffBlock diff ? DiffTops(diff)[^1] : block.RowCount) * LineHeight
            + (HasFrame(block) ? 2 * FrameBodyPadding : 0) + BottomContentInset(block),
    };

    private (int Index, double Within) CaptureScrollAnchor()
    {
        var index = _heights.FindBlock(Offset.Y);
        return index < 0 ? (-1, 0) : (index, Offset.Y - _heights.GetTop(index));
    }

    private void RestoreScrollAnchor((int Index, double Within) anchor)
    {
        var y = anchor.Index >= 0 && anchor.Index < _heights.Count
            ? _heights.GetTop(anchor.Index) + Math.Min(anchor.Within, _heights[anchor.Index] - 1) : _offset.Y;
        _offset = new(Math.Clamp(_offset.X, 0, Math.Max(0, Extent.Width - Viewport.Width)),
            Math.Clamp(y, 0, Math.Max(0, Extent.Height - Viewport.Height)));
    }

    private int IndexOf(SurfaceBlock block)
    {
        for (var i = 0; i < _blocks.Count; i++)
        {
            if (ReferenceEquals(_blocks[i], block))
            {
                return i;
            }
        }

        return -1;
    }

    private TextLayout CreateText(string text, IBrush foreground, double width = double.PositiveInfinity,
        bool wrap = false, bool prose = false, IReadOnlyList<ValueSpan<TextRunProperties>>? styles = null,
        TextTrimming? trimming = null) =>
        new(text, prose ? Typeface.Default : _codeFont, prose ? 14 : 13, foreground,
            textWrapping: wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, maxWidth: width,
           lineHeight: LineHeight, textStyleOverrides: styles, textTrimming: trimming);

    private void ClearLayouts()
    {
        foreach (var layout in _proseLayouts.Values.Concat(_lineLayouts.Values).Concat(_markerLayouts.Values))
        {
            layout.Dispose();
        }

        _proseLayouts.Clear();
        _lineLayouts.Clear();
        _markerLayouts.Clear();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CodeHighlighter.Changed -= CodeColorsChanged;
        ClearLayouts();
        base.OnDetachedFromVisualTree(e);
    }

    public bool BringIntoView(Control target, Rect targetRect)
    {
        foreach (var control in _annotations)
        {
            if ((target == control || control.IsVisualAncestorOf(target)) && _annotationTops.TryGetValue(control, out var annotationTop)
                && target.TranslatePoint(targetRect.TopLeft, control) is { } within)
            {
                var before = Offset;
                var top = annotationTop + within.Y - 8;
                var bottom = annotationTop + within.Y + targetRect.Height + 8;
                if (top < Offset.Y)
                    Offset = new(Offset.X, top);
                else if (bottom > Offset.Y + Viewport.Height)
                    Offset = new(Offset.X, Math.Min(top, bottom - Viewport.Height));
                return before != Offset;
            }
        }

        foreach (var (draft, controls) in _drafts)
        {
            if (target == controls.Editor || controls.Editor.IsVisualAncestorOf(target)
                || target == controls.Submit || target == controls.Resize)
            {
                var before = Offset;
                var top = _heights.GetTop(IndexOf(draft)) + HeaderHeight;
                if (top < Offset.Y || top + draft.EditorHeight > Offset.Y + Viewport.Height)
                {
                    Offset = new(Offset.X, top - 8);
                }

                return before != Offset;
            }
        }

        return false;
    }

    public Control? GetControlInDirection(NavigationDirection direction, Control? from) => null;
    public void RaiseScrollInvalidated(EventArgs e) => ScrollInvalidated?.Invoke(this, e);

    private readonly record struct Position(int Block, int Row) : IComparable<Position>
    {
        public int CompareTo(Position other) => Block != other.Block
            ? Block.CompareTo(other.Block) : Row.CompareTo(other.Row);
    }

    private sealed record DraftControls(DraftEditor Editor, Button Submit, Button Resize);
    private enum SelectionMode { None, Text, Rows }
}
