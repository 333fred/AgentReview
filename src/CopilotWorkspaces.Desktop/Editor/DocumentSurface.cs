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
using Avalonia.VisualTree;
using CopilotWorkspaces.Core;

namespace CopilotWorkspaces.Desktop.Editor;

public sealed class DocumentSurface : Control, ILogicalScrollable
{
    private const double HeaderHeight = 36;
    private const double LineHeight = 21;
    private const double Gap = 14;
    private const double Padding = 18;
    private const double Gutter = 58;
    private const int WindowCharacters = 512;
    private static readonly IBrush BackgroundBrush = Brush.Parse("#252932");
    private static readonly IBrush HeaderBrush = Brush.Parse("#21252D");
    private static readonly IBrush ForegroundBrush = Brush.Parse("#C0C5CE");
    private static readonly IBrush MutedBrush = Brush.Parse("#65737E");
    private static readonly IBrush AccentBrush = Brush.Parse("#8FA1B3");
    private static readonly IBrush SelectionBrush = Brush.Parse("#3F5570");
    private static readonly IBrush AddedBrush = Brush.Parse("#304038");
    private static readonly IBrush RemovedBrush = Brush.Parse("#442F35");
    private static readonly Pen BorderPen = new(Brush.Parse("#1A1D23"));
    private readonly Typeface _codeFont = new(new FontFamily(
        "Monaspace Neon NF,Monaspace Neon,Cascadia Mono,DejaVu Sans Mono,Menlo,Consolas"));
    private readonly Dictionary<SurfaceBlock, TextLayout> _proseLayouts = [];
    private readonly Dictionary<(int Block, int Row, int Side, int Start), TextLayout> _lineLayouts = [];
    private readonly Dictionary<DraftBlock, DraftControls> _drafts = [];
    private IReadOnlyList<SurfaceBlock> _blocks = [];
    private BlockHeightIndex _heights = new([]);
    private Vector _offset;
    private Size _viewport;
    private double _contentWidth;
    private double _characterWidth = 8;
    private Position _cursor;
    private Position _anchor;
    private bool _dragging;
    private bool _pendingG;
    private bool _pendingZ;
    private bool _followTailOnMeasure;

    public DocumentSurface()
    {
        Focusable = true;
        ClipToBounds = true;
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None && IsDraftSource(e.Source))
            {
                Focus();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        AutomationProperties.SetName(this, "Composite document. Read-only text with line selection; Enter edits drafts.");
        using var sample = CreateText("M", ForegroundBrush);
        _characterWidth = sample.Width;
    }

    public IReadOnlyList<SurfaceBlock> Blocks => _blocks;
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
        ClearLayouts();
        _blocks = blocks;
        _cursor = _anchor = default;
        _offset = default;
        _pendingG = _pendingZ = false;
        foreach (var removed in _drafts.Keys.Where(draft => !blocks.Contains(draft)).ToArray())
        {
            var controls = _drafts[removed];
            RemoveChild(controls.Editor);
            RemoveChild(controls.Submit);
            RemoveChild(controls.Resize);
            controls.Editor.Dispose();
            _drafts.Remove(removed);
        }

        foreach (var draft in blocks.OfType<DraftBlock>().Where(draft => !_drafts.ContainsKey(draft)))
        {
            AddDraft(draft);
        }

        RebuildHeights();
        if (preservePosition && anchoredBlock is not null && IndexOf(anchoredBlock) is var index && index >= 0)
        {
            RestoreScrollAnchor((index, oldAnchor.Within));
        }

        if (preservePosition && cursorBlock is not null && IndexOf(cursorBlock) is var cursorIndex && cursorIndex >= 0)
        {
            _cursor = new(cursorIndex, Math.Min(cursorRow, LastRow(cursorIndex)));
        }

        if (preservePosition && selectionBlock is not null && IndexOf(selectionBlock) is var anchorIndex && anchorIndex >= 0)
        {
            _anchor = new(anchorIndex, Math.Min(anchorRow, LastRow(anchorIndex)));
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
            var anchor = CaptureScrollAnchor();
            _heights.SetHeight(index, EstimateHeight(block));
            RestoreScrollAnchor(anchor);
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

    public void ScrollToBlock(SurfaceBlock block)
    {
        var index = IndexOf(block);
        if (index >= 0)
        {
            _cursor = _anchor = new(index, 0);
            Offset = new(Offset.X, _heights.GetTop(index));
            InvalidateVisual();
        }
    }

    public string GetSelectedText()
    {
        if (_blocks.Count == 0)
        {
            return "";
        }

        var (start, end) = Selection();
        var text = new StringBuilder();
        var firstRow = true;
        for (var b = start.Block; b <= end.Block; b++)
        {
            var block = _blocks[b];
            var first = b == start.Block ? start.Row : 0;
            var last = b == end.Block ? end.Row : block.RowCount - 1;
            for (var row = first; row <= last; row++)
            {
                if (!firstRow)
                {
                    text.AppendLine();
                }

                text.Append(block.GetRow(row));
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
        _viewport = size;
        if (widthChanged)
        {
            foreach (var layout in _proseLayouts.Values)
            {
                layout.Dispose();
            }

            _proseLayouts.Clear();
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
                        layout = CreateText(prose.Document.Text, ForegroundBrush,
                            Math.Max(40, size.Width - Padding * 2 - 28), wrap: true, prose: true);
                        _proseLayouts.Add(block, layout);
                    }

                    _heights.SetHeight(i, HeaderHeight + layout.Height + Padding * 2 + Gap);
                }
            }
        }

        RestoreScrollAnchor(oldAnchor);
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
    }

    private void RenderBlock(DrawingContext context, int index,
        HashSet<(int Block, int Row, int Side, int Start)> used)
    {
        var block = _blocks[index];
        var y = _heights.GetTop(index) - Offset.Y;
        var height = _heights[index] - Gap;
        var width = Math.Max(1, Bounds.Width - Padding * 2);
        context.DrawRectangle(BackgroundBrush, BorderPen, new Rect(Padding, y, width, height), 5, 5);
        context.FillRectangle(HeaderBrush, new Rect(Padding, y, width, HeaderHeight));
        using (var title = CreateText($"{(block.IsCollapsed ? "+" : "-")}  {block.Title}", AccentBrush, width - 28))
        {
            title.Draw(context, new Point(Padding + 12, y + 9));
        }

        if (block.IsCollapsed)
        {
            return;
        }

        var bodyTop = y + HeaderHeight + 8;
        switch (block)
        {
            case ProseBlock when _proseLayouts.TryGetValue(block, out var prose):
                if (IsSelected(index, 0))
                {
                    context.FillRectangle(SelectionBrush, new Rect(Padding + 1, bodyTop, width - 2, prose.Height));
                }

                prose.Draw(context, new Point(Padding + 14, bodyTop + 6));
                RenderedLines += prose.TextLines.Count;
                break;
            case CodeBlock code:
                DrawRows(code.RowCount, (row, rowY) =>
                {
                    DrawSelection(row, rowY);
                    DrawNumber(row + 1, Padding, rowY);
                    var line = code.Document.GetLineByNumber(row + 1);
                    var start = Math.Min(line.Length, Math.Max(0, (int)(Offset.X / _characterWidth) - 2));
                    if (start > 0 && start < line.Length && char.IsLowSurrogate(code.Document.GetCharAt(line.Offset + start)))
                    {
                        start--;
                    }

                    var length = Math.Min(WindowCharacters, line.Length - start);
                    if (length > 0 && char.IsHighSurrogate(code.Document.GetCharAt(line.Offset + start + length - 1)))
                    {
                        length--;
                    }

                    DrawLine(row, 0, code.Document.GetText(line.Offset + start, length),
                        Padding + Gutter + start * _characterWidth - Offset.X, rowY,
                        new Rect(Padding + Gutter, rowY, Math.Max(0, width - Gutter), LineHeight), start);
                });
                break;
            case DiffBlock diff:
                DrawRows(diff.RowCount, (row, rowY) =>
                {
                    var half = width / 2;
                    if (diff.Lines.Count == 0 || diff.Lines[row].IsHeader)
                    {
                        DrawSelection(row, rowY);
                        DrawLine(row, 0, diff.GetRow(row), Padding + 12, rowY,
                            new Rect(Padding + 1, rowY, width - 2, LineHeight));
                        return;
                    }

                    var line = diff.Lines[row];
                    DrawSide(line.Left, line.LeftNumber, line.LeftKind, 0, Padding);
                    DrawSide(line.Right, line.RightNumber, line.RightKind, 1, Padding + half);
                    context.DrawLine(BorderPen, new Point(Padding + half, rowY),
                        new Point(Padding + half, rowY + LineHeight));
                    void DrawSide(string text, int? number, DiffKind kind, int side, double x)
                    {
                        if (kind is DiffKind.Added or DiffKind.Removed)
                        {
                            context.FillRectangle(kind == DiffKind.Added ? AddedBrush : RemovedBrush,
                                new Rect(x + 1, rowY, half - 2, LineHeight));
                        }

                        if (IsSelected(index, row))
                        {
                            context.FillRectangle(SelectionBrush, new Rect(x + 1, rowY, half - 2, LineHeight));
                        }

                        if (number.HasValue)
                        {
                            DrawNumber(number.Value, x, rowY);
                        }

                        var start = Math.Min(text.Length, Math.Max(0, (int)(Offset.X / _characterWidth) - 2));
                        DrawLine(row, side, text.Substring(start, Math.Min(WindowCharacters, text.Length - start)),
                            x + Gutter + start * _characterWidth - Offset.X, rowY,
                            new Rect(x + Gutter, rowY, Math.Max(0, half - Gutter - 2), LineHeight), start);
                    }
                });
                break;
        }

        void DrawSelection(int row, double rowY)
        {
            if (IsSelected(index, row))
            {
                context.FillRectangle(SelectionBrush, new Rect(Padding + 1, rowY, width - 2, LineHeight));
            }
        }

        void DrawNumber(int number, double x, double rowY)
        {
            using var layout = CreateText(number.ToString(System.Globalization.CultureInfo.InvariantCulture), MutedBrush);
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

        void DrawLine(int row, int side, string text, double x, double rowY, Rect clip, int start = 0)
        {
            var key = (index, row, side, start);
            used.Add(key);
            if (!_lineLayouts.TryGetValue(key, out var layout))
            {
                layout = CreateText(text.Replace("\t", "    "), ForegroundBrush);
                _lineLayouts.Add(key, layout);
            }

            using (context.PushClip(clip))
            {
                layout.Draw(context, new Point(x, rowY));
            }
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || IsDraftSource(e.Source))
        {
            return;
        }

        Focus();
        var point = e.GetPosition(this);
        var position = HitTest(point);
        if (position is not { } hit)
        {
            return;
        }

        _cursor = hit;
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            _anchor = hit;
        }

        if (point.Y + Offset.Y - _heights.GetTop(hit.Block) < HeaderHeight)
        {
            ToggleBlock(hit.Block);
        }
        else
        {
            _dragging = true;
            e.Pointer.Capture(this);
        }

        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragging && HitTest(e.GetPosition(this)) is { } hit)
        {
            _cursor = hit;
            InvalidateVisual();
        }
    }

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

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (IsDraftSource(e.Source))
        {
            return;
        }

        if (_blocks.Count == 0)
        {
            return;
        }

        var pendingG = _pendingG;
        var pendingZ = _pendingZ;
        _pendingG = _pendingZ = false;
        if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                try
                {
                    await clipboard.SetTextAsync(GetSelectedText());
                    StatusChanged?.Invoke("Copied selected text.");
                }
                catch (Exception error) when (error is IOException or System.Runtime.InteropServices.COMException)
                {
                    StatusChanged?.Invoke($"Couldn't copy text: {error.Message}");
                }
            }
            else
            {
                StatusChanged?.Invoke("The clipboard is unavailable.");
            }

            return;
        }

        if (e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift))
        {
            return;
        }

        switch (e.Key)
        {
            case Key.J or Key.Down:
                Move(1);
                break;
            case Key.K or Key.Up:
                Move(-1);
                break;
            case Key.G when e.KeyModifiers == KeyModifiers.Shift:
                _cursor = new(_blocks.Count - 1, LastRow(_blocks.Count - 1));
                break;
            case Key.G when pendingG:
                _cursor = default;
                break;
            case Key.G:
                _pendingG = true;
                e.Handled = true;
                return;
            case Key.Z:
                _pendingZ = true;
                e.Handled = true;
                return;
            case Key.A when pendingZ:
                ToggleBlock(_cursor.Block);
                break;
            case Key.Enter or Key.I when _blocks[_cursor.Block] is DraftBlock draft:
                if (draft.IsCollapsed)
                {
                    ToggleBlock(_cursor.Block);
                    UpdateLayout();
                }

                UpdateLayout();
                _drafts[draft].Editor.Focus();
                e.Handled = true;
                return;
            case Key.PageDown:
                Offset += new Vector(0, Viewport.Height - LineHeight);
                e.Handled = true;
                return;
            case Key.PageUp:
                Offset -= new Vector(0, Viewport.Height - LineHeight);
                e.Handled = true;
                return;
            default:
                return;
        }

        if (e.KeyModifiers != KeyModifiers.Shift || e.Key == Key.G)
        {
            _anchor = _cursor;
        }

        var y = _heights.GetTop(_cursor.Block)
            + (_blocks[_cursor.Block].IsCollapsed ? 0 : HeaderHeight + 8 + _cursor.Row * LineHeight);
        if (y < Offset.Y)
        {
            Offset = new(Offset.X, y);
        }
        else if (y + LineHeight > Offset.Y + Viewport.Height)
        {
            Offset = new(Offset.X, y + LineHeight - Viewport.Height);
        }

        e.Handled = true;
        InvalidateVisual();
    }

    private void Move(int direction)
    {
        var row = _cursor.Row + direction;
        if (row < 0 && _cursor.Block > 0)
        {
            _cursor = new(_cursor.Block - 1, LastRow(_cursor.Block - 1));
        }
        else if (row > LastRow(_cursor.Block) && _cursor.Block + 1 < _blocks.Count)
        {
            _cursor = new(_cursor.Block + 1, 0);
        }
        else
        {
            _cursor = _cursor with { Row = Math.Clamp(row, 0, LastRow(_cursor.Block)) };
        }
    }

    private int LastRow(int block) => _blocks[block].IsCollapsed ? 0 : _blocks[block].RowCount - 1;

    private void ToggleBlock(int index)
    {
        var block = _blocks[index];
        block.IsCollapsed = !block.IsCollapsed;
        _cursor = _anchor = new(index, 0);
        ContentChanged(block);
    }

    private Position? HitTest(Point point)
    {
        var index = _heights.FindBlock(point.Y + Offset.Y);
        if (index < 0)
        {
            return null;
        }

        var row = (int)Math.Floor((point.Y + Offset.Y - _heights.GetTop(index) - HeaderHeight - 8) / LineHeight);
        return new(index, Math.Clamp(row, 0, LastRow(index)));
    }

    private (Position Start, Position End) Selection() =>
        _anchor.CompareTo(_cursor) <= 0 ? (_anchor, _cursor) : (_cursor, _anchor);

    private bool IsSelected(int block, int row)
    {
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
        _heights = new(_blocks.Select(EstimateHeight));
        _contentWidth = Math.Max(Viewport.Width, _blocks.Select(block => block switch
        {
            CodeBlock code => code.MaximumColumns * _characterWidth + Gutter + Padding * 2,
            DiffBlock diff => (diff.MaximumColumns * _characterWidth + Gutter) * 2 + Padding * 2,
            _ => Viewport.Width,
        }).DefaultIfEmpty(Viewport.Width).Max());
        if (invalidate)
        {
            InvalidateMeasure();
            InvalidateVisual();
            RaiseScrollInvalidated(EventArgs.Empty);
        }
    }

    private double EstimateHeight(SurfaceBlock block) => block.IsCollapsed ? HeaderHeight + Gap : block switch
    {
        ProseBlock prose when _proseLayouts.TryGetValue(prose, out var layout) =>
            HeaderHeight + layout.Height + Padding * 2 + Gap,
        ProseBlock prose => HeaderHeight + Padding * 2 + Gap + LineHeight
            * Math.Max(prose.Document.LineCount,
                Math.Ceiling(prose.Document.TextLength / Math.Max(1, (Viewport.Width - Padding * 2) / 8))),
        DraftBlock draft => HeaderHeight + draft.EditorHeight + 56 + Gap,
        _ => HeaderHeight + block.RowCount * LineHeight + 16 + Gap,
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
        bool wrap = false, bool prose = false) =>
        new(text, prose ? Typeface.Default : _codeFont, prose ? 14 : 13, foreground,
            textWrapping: wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, maxWidth: width,
            lineHeight: LineHeight);

    private void ClearLayouts()
    {
        foreach (var layout in _proseLayouts.Values.Concat(_lineLayouts.Values))
        {
            layout.Dispose();
        }

        _proseLayouts.Clear();
        _lineLayouts.Clear();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ClearLayouts();
        base.OnDetachedFromVisualTree(e);
    }

    public bool BringIntoView(Control target, Rect targetRect)
    {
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
}
