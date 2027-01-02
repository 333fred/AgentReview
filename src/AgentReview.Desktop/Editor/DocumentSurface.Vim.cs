using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AgentReview.Core;
using AgentReview.Core.Editing;
using AgentReview.Core.Text;
using AgentReview.Desktop.Input;

namespace AgentReview.Desktop.Editor;

/// <summary>
/// Drives the surface with the Vim engine. The engine sees the surface as one buffer: a line per code row and per diff
/// row (the text of the side being read), a line per line of prose, and a block's title while it's folded. The buffer is
/// read-only unless the surface shows a single editable checkout file.
/// </summary>
public sealed partial class DocumentSurface : IKeySink
{
    private static readonly IBrush CaretBrush = new SolidColorBrush(Color.Parse("#96B5B4"), 0.55);

    private readonly List<LineRef> _lines = [];
    private int[] _blockFirstLine = [];
    private VimEngine? _vim;
    private bool _linesStale = true;
    private bool _engineStale = true;
    private int _engineDepth;
    private int _readSide = 1;
    private string? _shownCommandLine;
    private string? _swallowText;
    private bool _commandLineReported;
    private Position _caret;
    private int _caretColumn;
    private VimDocumentBuffer? _editBuffer;
    private bool _diffEdited;
    private string? _shownMode;

    /// <summary>A buffer line: the block and row it shows, and for prose, where the line starts in the block's text.</summary>
    private readonly record struct LineRef(int Block, int Row, int Offset, int Length);

    internal VimEngine Vim => _vim ??= CreateEngine();

    /// <summary>Runs ex commands the engine leaves to its host, such as <c>:w</c>; false reports them as unknown.</summary>
    public Func<VimCommand, bool>? CommandHandler { get; set; }

    /// <summary>Raised after the engine edits <see cref="EditableFile"/>, including by undo and redo.</summary>
    public event Action<CodeBlock>? CodeEdited;

    /// <summary>The checkout file being edited: the only block, when it's editable and shown in full.</summary>
    internal CodeBlock? EditableCode =>
        !_readOnly && _blocks is [CodeBlock { IsEditable: true, IsCollapsed: false, MaximumRows: int.MaxValue } code] ? code : null;

    private bool _readOnly;

    /// <summary>Keeps files that could be edited read-only, so reading them can't change them by accident.</summary>
    public bool IsReadOnly
    {
        get => _readOnly;
        set
        {
            if (_readOnly == value)
                return;
            _readOnly = value;
            ClearLayouts();
            LinesChanged();
            RebuildHeights();
        }
    }

    /// <summary>
    /// The diff whose right side edits its working-tree file: the only block, read from the right or inline. As in
    /// Vim's diff mode, the engine then sees the file's lines and skips rows that only show the left side.
    /// </summary>
    internal DiffBlock? EditableDiff =>
        !_readOnly && _blocks is [DiffBlock { IsEditable: true, IsCollapsed: false } diff] && ReadSide(diff) != 0 ? diff : null;

    /// <summary>The file buffer the engine edits, shown on its own or as a diff's right side.</summary>
    internal CodeBlock? EditableFile => EditableCode ?? EditableDiff?.File;

    /// <summary>Raised when an edited diff is diffed again after a pause, which re-pairs its changed lines.</summary>
    public event Action<DiffBlock>? DiffRediffed;

    // Marks a buffer line that is a line of an editable diff's file; its Offset is the zero-based line number.
    private const int FileLine = -2;
    private int[] _editRowLine = [];
    private DispatcherTimer? _rediffTimer;
    private DiffBlock? _rediffBlock;
    private long _rediffDeadline;

    private bool InInsertMode => _vim?.Mode is VimMode.Insert or VimMode.Replace;

    bool IKeySink.IsKeySinkActive => HasRows;

    KeyMode IKeySink.Mode => InInsertMode ? KeyMode.Insert : KeyMode.Normal;

    bool IKeySink.IsPending => _vim?.IsPending == true;

    bool IKeySink.HidesOuterScopes => false;

    bool IKeySink.HandleKey(string key)
    {
        // Keys from a hosted control, such as a button in an annotation, move the text, so focus moves back to it.
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Visual focused && focused != this
            && this.IsVisualAncestorOf(focused))
            Focus();
        return HandleVimKey(key);
    }

    private VimEngine CreateEngine()
    {
        var engine = new VimEngine(new SurfaceBuffer(this), new SurfaceHost(this),
            new VimOptions { UseSystemClipboard = true, SemicolonOpensCommandLine = true, CtrlVPastes = true });
        engine.StateChanged += () =>
        {
            if (_engineDepth > 0)
                return;
            SyncFromEngine();
        };
        return engine;
    }

    /// <summary>Marks the surface's cursor or selection as changed outside the engine, which picks it up on the next key.</summary>
    private void SurfaceMoved() => _engineStale = true;

    private void LinesChanged()
    {
        _linesStale = true;
        _engineStale = true;
    }

    private bool HandleVimKey(string key)
    {
        if (!HasRows)
            return false;

        if (KeyFilter?.Invoke(key) == true)
            return true;

        var engine = Vim;
        bool handled;
        var inserting = InInsertMode;
        _engineDepth++;
        try
        {
            EnsureEngine();
            handled = engine.Handle(key);
        }
        finally
        {
            _engineDepth--;
        }

        // A typed character's text input follows its key press; the key already went to the command line.
        _swallowText = handled && (engine.CommandLine is not null || InInsertMode) && (!key.StartsWith('<') || key is "<Space>" or "<lt>")
            ? key switch { "<Space>" => " ", "<lt>" => "<", _ => key }
            : null;
        SyncFromEngine();
        ShowCommandLine();
        ShowMode();
        if (handled && inserting && InInsertMode && engine.CommandLine is null)
            HandledInInsert(key);
        return handled;
    }

    /// <summary>Shows Insert and Replace mode in the status bar, as Vim's showmode does.</summary>
    private void ShowMode()
    {
        var mode = _vim?.Mode switch
        {
            VimMode.Insert => "-- INSERT --",
            VimMode.Replace => "-- REPLACE --",
            _ => null,
        };
        if (mode == _shownMode || _vim?.CommandLine is not null)
            return;
        var left = _shownMode is not null;
        _shownMode = mode;
        if (mode is not null)
            StatusChanged?.Invoke(mode);
        else if (left)
            StatusChanged?.Invoke("");
    }

    /// <summary>Called before text from an input method is inserted in Insert mode, which typed keys reach through <c>KeyFilter</c>.</summary>
    internal Action? TypingText { get; set; }

    /// <summary>Text from an input method or a layout without key symbols goes to an open command line or Insert mode.</summary>
    protected override void OnTextInput(Avalonia.Input.TextInputEventArgs e)
    {
        var swallow = _swallowText;
        _swallowText = null;
        if (_vim is { } engine && (engine.CommandLine is not null || InInsertMode) && e.Text is { Length: > 0 } text)
        {
            if (text != swallow)
            {
                if (InInsertMode && engine.CommandLine is null)
                    TypingText?.Invoke();
                _engineDepth++;
                try
                {
                    engine.InsertText(text);
                }
                finally
                {
                    _engineDepth--;
                }

                SyncFromEngine();
                ShowCommandLine();
                // An input method can commit several characters at once; the last is the one that was just typed.
                if (InInsertMode && engine.CommandLine is null)
                    HandledInInsert(text[^1..]);
            }

            e.Handled = true;
        }

        base.OnTextInput(e);
    }

    /// <summary>Shows a / ? or : command line in the status bar while it's typed, as Vim's last line does.</summary>
    private void ShowCommandLine()
    {
        var line = _vim?.CommandLine;
        if (line == _shownCommandLine)
            return;

        var started = _shownCommandLine is null;
        _shownCommandLine = line;
        if (started)
            _commandLineReported = false;
        if (line is not null)
            StatusChanged?.Invoke(line);
        else if (!_commandLineReported)
            StatusChanged?.Invoke("");
    }

    private void EnsureEngine()
    {
        if (_linesStale)
            RebuildLines();
        if (!_engineStale)
            return;

        var engine = Vim;
        _engineStale = false;
        engine.Reset();
        switch (_selectionMode)
        {
            case SelectionMode.Rows:
                engine.Cursor = ToVim(_anchor, 0);
                engine.Handle("V");
                engine.Cursor = ToVim(_cursor, _cursorColumn);
                break;
            case SelectionMode.Text when _anchor != _cursor || _anchorColumn != _cursorColumn:
                // The surface's text selection ends after its last character; Visual mode includes it.
                var anchor = ToVim(_anchor, _anchorColumn);
                var cursor = ToVim(_cursor, _cursorColumn);
                if (cursor.CompareTo(anchor) > 0)
                    cursor = StepBack(cursor);
                else
                    anchor = StepBack(anchor);
                engine.Cursor = anchor;
                engine.Handle("v");
                engine.Cursor = cursor;
                break;
            default:
                engine.Cursor = ToVim(_cursor, _cursorColumn);
                break;
        }
    }

    private VimPosition StepBack(VimPosition position)
    {
        if (position.Column > 0)
            return position with { Column = VimText.PreviousGrapheme(LineText(position.Line), position.Column) };
        if (position.Line == 0)
            return position;
        // Ending at the start of a line selects the line break before it, which Visual mode shows past the line's end.
        return new(position.Line - 1, LineText(position.Line - 1).Length);
    }

    private void SyncFromEngine()
    {
        // An edit's caret is final once the engine finishes the key, not when a rediff it triggers syncs mid-command.
        var edited = _engineDepth == 0 && _diffEdited;
        if (_engineDepth == 0)
            _diffEdited = false;
        // The surface moved or replaced its blocks since the engine last saw them, as a command that reloads the file
        // does mid-key; the engine catches up on the next key rather than putting back where it was.
        if (_vim is not { } engine || _lines.Count == 0 || _engineStale)
            return;

        if (edited)
            KeepEditedLineOpen(engine.Cursor.Line);
        (_caret, _caretColumn) = FromVim(engine.Cursor);
        if (engine.Mode == VimMode.VisualLine && SameProse(engine.Anchor, engine.Cursor) is { } prose)
        {
            // Within one prose block, whole lines are a text range; rows would select the entire block.
            var forward = engine.Anchor.Line <= engine.Cursor.Line;
            var first = _lines[Math.Min(engine.Anchor.Line, engine.Cursor.Line)];
            var last = _lines[Math.Max(engine.Anchor.Line, engine.Cursor.Line)];
            var (start, end) = (first.Offset, last.Offset + last.Length);
            _anchor = _cursor = new(prose, 0);
            (_anchorColumn, _cursorColumn) = forward ? (start, end) : (end, start);
            _selectionMode = SelectionMode.Text;
        }
        else if (engine.Mode == VimMode.VisualLine)
        {
            (_anchor, _) = FromVim(engine.Anchor);
            _cursor = _caret;
            _cursorColumn = _caretColumn;
            _selectionMode = SelectionMode.Rows;
        }
        else if (engine.IsVisual)
        {
            var start = engine.Anchor.CompareTo(engine.Cursor) <= 0 ? engine.Anchor : engine.Cursor;
            var end = engine.Anchor.CompareTo(engine.Cursor) <= 0 ? engine.Cursor : engine.Anchor;
            var endText = LineText(end.Line);
            end = end with { Column = endText.Length == 0 ? 0 : VimText.NextGrapheme(endText, end.Column) };
            var (startPosition, startColumn) = FromVim(start);
            var (endPosition, endColumn) = FromVim(end);
            var forward = engine.Anchor.CompareTo(engine.Cursor) <= 0;
            (_anchor, _anchorColumn) = forward ? (startPosition, startColumn) : (endPosition, endColumn);
            (_cursor, _cursorColumn) = forward ? (endPosition, endColumn) : (startPosition, startColumn);
            _selectionMode = SelectionMode.Text;
        }
        else
        {
            _cursor = _anchor = _caret;
            _cursorColumn = _anchorColumn = _caretColumn;
            _selectionMode = SelectionMode.None;
        }

        _diffSelectionSide = _blocks[_cursor.Block] is DiffBlock diff ? ReadSide(diff) : null;
        _engineStale = false;
        _showKeyboardCursor = true;
        RevealCaret();
        CaretMoved?.Invoke();
    }

    private int? SameProse(VimPosition a, VimPosition b)
    {
        var block = _lines[a.Line].Block;
        return _blocks[block] is ProseBlock && _lines[b.Line].Block == block ? block : null;
    }

    /// <summary>
    /// Keeps the line an edit left the caret on open in changed-only folds, including once a rediff finds the edit put
    /// it back as it was in the base.
    /// </summary>
    private void KeepEditedLineOpen(int line)
    {
        if (_linesStale)
            RebuildLines();
        if (EditableDiff is not { } diff || _lines[Math.Clamp(line, 0, _lines.Count - 1)] is not { Length: FileLine } entry
            || !diff.KeepOpen(entry.Offset + 1))
            return;

        ClearLayouts();
        RebuildHeights();
        RebuildLines();
    }

    /// <summary>The keyboard selection as Vim sees it, which copies the same text <c>y</c> would.</summary>
    private string? EngineSelectedText()
    {
        if (_vim is not { IsVisual: true } engine || _engineStale || _linesStale)
            return null;

        var start = engine.Anchor.CompareTo(engine.Cursor) <= 0 ? engine.Anchor : engine.Cursor;
        var end = engine.Anchor.CompareTo(engine.Cursor) <= 0 ? engine.Cursor : engine.Anchor;
        if (engine.Mode == VimMode.VisualLine)
        {
            return string.Join(Environment.NewLine, Enumerable.Range(start.Line, end.Line - start.Line + 1).Select(LineText));
        }

        if (engine.Mode != VimMode.Visual)
            return null;

        var text = new System.Text.StringBuilder();
        for (var line = start.Line; line <= end.Line; line++)
        {
            var content = LineText(line);
            var from = line == start.Line ? Math.Min(start.Column, content.Length) : 0;
            // Visual mode includes the character under its end, or the line break when it's past the last one.
            var pastEnd = line < end.Line || end.Column >= content.Length;
            var to = pastEnd ? content.Length : VimText.NextGrapheme(content, end.Column);
            text.Append(content.AsSpan(from, Math.Max(0, to - from)));
            if (pastEnd && line + 1 < _lines.Count)
                text.Append(Environment.NewLine);
        }

        return text.ToString();
    }

    private void RebuildLines()
    {
        _linesStale = false;
        _lines.Clear();
        _blockFirstLine = new int[_blocks.Count];
        for (var b = 0; b < _blocks.Count; b++)
        {
            _blockFirstLine[b] = _lines.Count;
            var block = _blocks[b];
            if (block is ProseBlock prose && !block.IsCollapsed)
            {
                var text = prose.Document.Text;
                var start = 0;
                while (true)
                {
                    var newline = text.IndexOf('\n', start);
                    var end = newline < 0 ? text.Length : newline;
                    var length = end > start && text[end - 1] == '\r' ? end - start - 1 : end - start;
                    _lines.Add(new(b, 0, start, length));
                    if (newline < 0)
                        break;
                    start = newline + 1;
                }

                continue;
            }

            if (block is DiffBlock diff && ReferenceEquals(diff, EditableDiff))
            {
                AddFileLines(b, diff);
                continue;
            }

            for (var row = 0; row <= LastRow(b); row++)
                _lines.Add(new(b, row, 0, -1));
        }

        if (_lines.Count == 0)
            _lines.Add(new(0, 0, 0, 0));
    }

    /// <summary>
    /// Adds a buffer line per line of an editable diff's file, each shown on the row with its right-side number, or on
    /// the fold that hides it.
    /// </summary>
    private void AddFileLines(int block, DiffBlock diff)
    {
        var rows = diff.Lines;
        var count = diff.File!.Document.LineCount;
        var rowOfLine = new int[count];
        var next = 1;
        var fold = -1;
        for (var row = 0; row < rows.Count; row++)
        {
            if (rows[row].RightNumber is { } number && number <= count)
            {
                for (; next < number; next++)
                    rowOfLine[next - 1] = fold >= 0 ? fold : row;
                rowOfLine[number - 1] = row;
                next = number + 1;
                fold = -1;
            }
            else if (rows[row].IsHeader)
            {
                fold = row;
            }
        }

        for (; next <= count; next++)
            rowOfLine[next - 1] = fold >= 0 ? fold : Math.Max(0, rows.Count - 1);

        // A row without a right-side line, such as a removed line, puts the cursor on the next line of the file.
        _editRowLine = new int[Math.Max(1, rows.Count)];
        var line = 0;
        for (var row = 0; row < _editRowLine.Length; row++)
        {
            while (line < count - 1 && rowOfLine[line] < row)
                line++;
            _editRowLine[row] = _lines.Count + line;
        }

        for (var index = 0; index < count; index++)
            _lines.Add(new(block, rowOfLine[index], index, FileLine));
    }

    private string LineText(int line)
    {
        if (_linesStale)
            RebuildLines();
        if (_blocks.Count == 0)
            return "";

        var entry = _lines[Math.Clamp(line, 0, _lines.Count - 1)];
        var block = _blocks[entry.Block];
        if (block.IsCollapsed || block is ActivityBlock or DraftBlock)
            return OneLine(block.Title);

        switch (block)
        {
            case ProseBlock prose:
                return prose.Document.GetText(entry.Offset, entry.Length);
            case DiffBlock { File: { } file } when entry.Length == FileLine:
                return file.GetRow(entry.Offset);
            case DiffBlock diff when diff.Lines.Count > 0 && !diff.Lines[entry.Row].IsHeader:
                var row = diff.Lines[entry.Row];
                return ReadSide(diff) switch
                {
                    InlineSide => OneLine(DiffBlock.InlineText(row)),
                    0 => row.LeftNumber.HasValue ? row.Left : "",
                    _ => row.RightNumber.HasValue ? row.Right : "",
                };
            default:
                return OneLine(block.GetRow(entry.Row));
        }

        static string OneLine(string text) => text.Contains('\n') ? text.Replace("\r\n", " ").Replace('\n', ' ') : text;
    }

    private int ReadSide(DiffBlock diff) => diff.IsInline ? InlineSide : _readSide;

    private VimPosition ToVim(Position position, int column)
    {
        if (_linesStale)
            RebuildLines();
        if (_blocks.Count == 0)
            return default;

        var blockIndex = Math.Clamp(position.Block, 0, _blocks.Count - 1);
        var first = _blockFirstLine[blockIndex];
        if (_blocks[blockIndex] is ProseBlock && !_blocks[blockIndex].IsCollapsed)
        {
            var line = first;
            while (line + 1 < _lines.Count && _lines[line + 1].Block == blockIndex && _lines[line + 1].Offset <= column)
                line++;
            return new(line, Math.Max(0, column - _lines[line].Offset));
        }

        if (_lines[first].Length == FileLine)
            return new(_editRowLine[Math.Clamp(position.Row, 0, _editRowLine.Length - 1)], Math.Max(0, column));

        return new(Math.Min(first + Math.Clamp(position.Row, 0, LastRow(blockIndex)), _lines.Count - 1), Math.Max(0, column));
    }

    private (Position Position, int Column) FromVim(VimPosition position)
    {
        if (_linesStale)
            RebuildLines();
        var entry = _lines[Math.Clamp(position.Line, 0, _lines.Count - 1)];
        return (new(entry.Block, entry.Row), entry.Length == FileLine ? position.Column : entry.Offset + position.Column);
    }

    /// <summary>Reads the other side of split diffs, keeping the cursor's row.</summary>
    private bool SwitchReadSide(int side)
    {
        if (!HasRows || _blocks[_cursor.Block] is not DiffBlock { IsInline: false } || _readSide == side)
            return false;

        _readSide = side;
        // Reading the right side of an editable diff swaps its rows for its file's lines.
        _linesStale = true;
        _engineStale = true;
        if (_selectionMode != SelectionMode.Rows)
        {
            _selectionMode = SelectionMode.None;
            _anchor = _cursor;
            _anchorColumn = _cursorColumn;
        }

        _diffSelectionSide = side;
        InvalidateVisual();
        return true;
    }

    /// <summary>Where the block caret goes, in surface coordinates, or null when its row isn't on screen.</summary>
    private Rect? CaretRect()
    {
        if (!HasRows)
            return null;

        var (position, column) = _engineStale ? (_cursor, _cursorColumn) : (_caret, _caretColumn);
        if (position.Block >= _blocks.Count)
            return null;

        var block = _blocks[position.Block];
        if (block.IsCollapsed || block is ActivityBlock or DraftBlock)
            return null;

        var section = GetSectionBounds(position.Block);
        var bodyTop = section.Y + BodyOffset(block);
        switch (block)
        {
            case ProseBlock when _proseLayouts.TryGetValue(block, out var layout):
            {
                var origin = new Point(section.X + ProseInset(block), bodyTop + (HasFrame(block) ? 6 : 0));
                var length = ((ProseBlock)block).Document.TextLength;
                var at = layout.HitTestTextPosition(Math.Clamp(column, 0, length));
                var next = column < length ? layout.HitTestTextPosition(column + 1) : at;
                var width = next.Y == at.Y && next.X > at.X ? next.X - at.X : _characterWidth * 0.6;
                return new Rect(origin.X + at.X, origin.Y + at.Y, width, at.Height);
            }
            case CodeBlock code:
            {
                var row = Math.Min(position.Row, code.RowCount - 1);
                var text = code.GetRow(row);
                return new Rect(section.X + Gutter + (DisplayColumn(text, column) + InlayWidth(InlaysOn(code, row), column)) * _characterWidth - Offset.X,
                    bodyTop + position.Row * LineHeight, CaretWidth(text, column), LineHeight);
            }
            case DiffBlock diff:
            {
                var tops = DiffTops(diff);
                var rowY = bodyTop + tops[position.Row] * LineHeight;
                var header = diff.Lines.Count == 0 || diff.Lines[position.Row].IsHeader;
                var side = header ? -1 : ReadSide(diff);
                var line = header ? null : diff.Lines[position.Row];
                // An editable diff's buffer lines are the file's, not the rows', so the row's own text keeps the caret
                // on the segments the row draws.
                var text = line is null ? diff.GetRow(position.Row)
                    : side == InlineSide ? DiffBlock.InlineText(line)
                    : side == 0 ? (line.LeftNumber.HasValue ? line.Left : "")
                    : line.RightNumber.HasValue ? line.Right : "";
                var columns = header ? DiffFullColumns(diff, Viewport.Width)
                    : side == InlineSide ? DiffInlineColumns(diff, Viewport.Width) : DiffColumns(diff, Viewport.Width);
                var inlays = DiffInlaysOn(diff, position.Row, side);
                var segments = TextWrap.Segments(text, columns, inlays);
                var segment = segments.Count - 1;
                for (var i = 0; i < segments.Count; i++)
                {
                    if (column < segments[i].Start + segments[i].Length || i == segments.Count - 1)
                    {
                        segment = i;
                        break;
                    }
                }

                var (start, segmentLength) = segments[segment];
                var x = section.X + (header ? 12 : side == InlineSide ? 2 * Gutter : Gutter + side * section.Width / 2);
                var within = text.Substring(start, segmentLength);
                var drawnColumn = DisplayColumn(within, column - start)
                    + InlayWidth(inlays, column) - InlayWidth(inlays, start, end: true);
                return new Rect(x + drawnColumn * _characterWidth, rowY + segment * LineHeight,
                    CaretWidth(text, column), LineHeight);
            }
            default:
                return null;
        }
    }

    /// <summary>Where the block caret is drawn, in surface coordinates, or null when its row isn't on screen.</summary>
    internal Rect? CaretBounds() => CaretRect();

    /// <summary>The row the pointer would hit at a point of the surface.</summary>
    internal int? RowAt(Point point) => HitTest(point)?.Row;

    private double CaretWidth(string text, int column) =>
        column < text.Length && text[column] == '\t' ? TextWrap.TabWidth * _characterWidth : _characterWidth;

    private void RenderCaret(DrawingContext context)
    {
        if (!IsFocused || _selectionMode == SelectionMode.Rows || CaretRect() is not { } caret)
            return;
        context.FillRectangle(CaretBrush, InInsertMode ? caret.WithWidth(2) : caret);
    }

    /// <summary>Scrolls the caret into view, falling back to its row when it has no text position.</summary>
    private void RevealCaret()
    {
        if (CaretRect() is not { } caret)
        {
            RevealCursor();
            return;
        }

        var x = Offset.X;
        if (_blocks[_caret.Block] is CodeBlock)
        {
            var section = GetSectionBounds(_caret.Block);
            var left = section.X + Gutter;
            if (caret.X < left)
                x -= left - caret.X;
            else if (caret.Right > section.Right)
                x += caret.Right - section.Right + _characterWidth * 4;
        }

        var y = Offset.Y;
        var margin = ScrollMargin(caret.Height);
        if (caret.Y - margin < 0)
            y += caret.Y - margin;
        else if (caret.Bottom + margin > Viewport.Height)
            y += Math.Min(caret.Y - margin, caret.Bottom + margin - Viewport.Height);
        Offset = new(Math.Max(0, x), y);
        InvalidateVisual();
    }

    private (int First, int Last) VisibleLines()
    {
        if (_linesStale)
            RebuildLines();
        var first = LineAt(new Point(0, 0), 0);
        var last = LineAt(new Point(0, Math.Max(0, Viewport.Height - LineHeight)), _lines.Count - 1);
        return (first, Math.Max(first, last));

        int LineAt(Point point, int fallback)
        {
            if (HitTest(point) is not { } hit)
                return fallback;
            if (_blocks[hit.Block] is not ProseBlock || _blocks[hit.Block].IsCollapsed)
                return ToVim(hit, 0).Line;
            // Prose wraps, so find the line at this height in its layout.
            var section = GetSectionBounds(hit.Block);
            return ToVim(hit, HitTextColumn(hit, new Point(section.X + ProseInset(_blocks[hit.Block]) + 1, point.Y))).Line;
        }
    }

    /// <summary>Applies an engine edit to the editable file, keeping the buffer's lines and the surface's extent current.</summary>
    private void EditCode(Action<VimDocumentBuffer> edit)
    {
        var diff = EditableCode is null ? EditableDiff : null;
        var code = EditableCode ?? diff?.File ?? throw new InvalidOperationException("The document is read-only.");
        var document = code.Document;
        if (_editBuffer?.Document != document)
            _editBuffer = new VimDocumentBuffer(document);
        // The diff's rows must match the text before each edit patches them; pairing them properly can wait.
        diff?.SyncFile(repair: false);
        var revision = document.Revision;
        // Widen the horizontal extent for the lines each edit (or undo step) touches, without scanning the file.
        document.Changed += Widen;
        if (diff is not null)
            document.Changed += diff.ApplyEdit;
        try
        {
            edit(_editBuffer);
        }
        finally
        {
            document.Changed -= Widen;
            if (diff is not null)
                document.Changed -= diff.ApplyEdit;
        }

        // The engine is mid-command, so only the line map is rebuilt; resetting the engine would drop its mode.
        _linesStale = true;
        _diffEdited |= diff is not null && document.Revision != revision;
        // Row layouts are cached by row number, which an edit shifts.
        foreach (var layout in _lineLayouts.Values)
            layout.Dispose();
        _lineLayouts.Clear();
        RebuildHeights();
        if (diff is { NeedsRediff: true })
            ScheduleRediff(diff);
        CodeEdited?.Invoke(code);

        void Widen(DocumentEdit change)
        {
            var first = document.GetLineByOffset(Math.Min(change.Offset, document.TextLength)).Number;
            var last = Math.Min(document.LineCount, first + change.InsertedText.Count(c => c == '\n'));
            for (var line = first; line <= last; line++)
                code.MaximumColumns = Math.Max(code.MaximumColumns, document.GetLineByNumber(line).Length);
        }
    }

    /// <summary>
    /// Diffs an edited diff again once typing pauses, or at least every couple of seconds while it continues, so
    /// changed lines re-pair without diffing on every key.
    /// </summary>
    private void ScheduleRediff(DiffBlock diff)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!ReferenceEquals(_rediffBlock, diff))
        {
            _rediffBlock = diff;
            _rediffDeadline = now + 2 * System.Diagnostics.Stopwatch.Frequency;
        }

        if (now >= _rediffDeadline)
        {
            RediffNow();
            return;
        }

        _rediffTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => RediffNow());
        _rediffTimer.Stop();
        _rediffTimer.Start();
    }

    /// <summary>Diffs a pending edited diff now, such as before saving.</summary>
    internal void RediffNow()
    {
        _rediffTimer?.Stop();
        if (_rediffBlock is not { } diff)
            return;
        _rediffBlock = null;
        if (!diff.NeedsRediff || !_blocks.Contains(diff))
            return;

        diff.Rediff();
        foreach (var layout in _lineLayouts.Values)
            layout.Dispose();
        _lineLayouts.Clear();
        RebuildHeights();
        KeepCaretOnRows();
        InvalidateVisual();
        DiffRediffed?.Invoke(diff);
    }

    /// <summary>Puts the caret back on the rows after they were rebuilt, which can leave fewer rows than before.</summary>
    private void KeepCaretOnRows()
    {
        RebuildLines();
        if (EditableDiff is not null && _vim is not null && !_engineStale)
        {
            // The engine's lines are the file's, which a rediff doesn't change, so its cursor still holds.
            SyncFromEngine();
            return;
        }

        _caret = Clamp(_caret);
        _cursor = Clamp(_cursor);
        _anchor = Clamp(_anchor);
        _engineStale = true;

        Position Clamp(Position position) =>
            position.Block < _blocks.Count ? position with { Row = Math.Min(position.Row, _blocks[position.Block].RowCount - 1) } : position;
    }

    private void StopRediff()
    {
        _rediffTimer?.Stop();
        _rediffBlock = null;
    }

    /// <summary>
    /// Brings the surface up to date after a buffer it shows, on its own or as a diff's right side, was edited through
    /// another surface.
    /// </summary>
    internal void BufferEditedElsewhere(CodeBlock buffer)
    {
        var shown = _blocks.Contains(buffer);
        var rediffed = _blocks.OfType<DiffBlock>().Where(diff => ReferenceEquals(diff.File, buffer) && diff.SyncFile()).ToList();
        if (!shown && rediffed.Count == 0)
            return;

        _linesStale = true;
        _engineStale = true;
        // Row layouts are cached by row number, which the edit may have shifted.
        ClearLayouts();
        RebuildHeights();
        KeepCaretOnRows();
        InvalidateMeasure();
        InvalidateVisual();
        foreach (var diff in rediffed)
            DiffRediffed?.Invoke(diff);
    }

    /// <summary>Ends Insert or Replace mode, closing its undo step, as when another editor takes over the buffer.</summary>
    internal void StopInserting()
    {
        if (_vim is { Mode: VimMode.Insert or VimMode.Replace } engine)
        {
            engine.Reset();
            if (!_engineStale)
                SyncFromEngine();
        }
    }

    /// <summary>Picks up files attached to the shown diffs after they were displayed.</summary>
    internal void FilesAttached()
    {
        foreach (var diff in _blocks.OfType<DiffBlock>())
            diff.SyncFile();
        LinesChanged();
        ClearLayouts();
        RebuildHeights();
        KeepCaretOnRows();
        InvalidateVisual();
        BlocksChanged?.Invoke();
    }

    private sealed class SurfaceBuffer(DocumentSurface owner) : IVimBuffer
    {
        public int LineCount
        {
            get
            {
                if (owner._linesStale)
                    owner.RebuildLines();
                return owner._lines.Count;
            }
        }

        public string GetLine(int line) => owner.LineText(line);

        public bool IsReadOnly => owner.EditableFile is null;

        public void Replace(VimPosition start, VimPosition end, string text) =>
            owner.EditCode(buffer => buffer.Replace(start, end, text));

        public IDisposable BeginChange(VimPosition caret) =>
            owner.EditableFile is { } code ? Editable(code).BeginChange(caret) : new Empty();

        public void SetChangeCaret(VimPosition caret)
        {
            if (owner.EditableFile is { } code)
                Editable(code).SetChangeCaret(caret);
        }

        public bool Undo(out VimPosition? caret) => History(redo: false, out caret);

        public bool Redo(out VimPosition? caret) => History(redo: true, out caret);

        private bool History(bool redo, out VimPosition? caret)
        {
            caret = null;
            if (owner.EditableFile is null)
                return false;
            var done = false;
            VimPosition? moved = null;
            owner.EditCode(buffer => done = redo ? buffer.Redo(out moved) : buffer.Undo(out moved));
            caret = moved;
            return done;
        }

        private VimDocumentBuffer Editable(CodeBlock code) =>
            owner._editBuffer?.Document == code.Document ? owner._editBuffer : owner._editBuffer = new VimDocumentBuffer(code.Document);

        private sealed class Empty : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    private sealed class SurfaceHost(DocumentSurface owner) : IVimHost
    {
        public void SetClipboard(string text, bool linewise)
        {
            var lines = text.Count(c => c == '\n');
            var copied = text.Replace("\n", Environment.NewLine, StringComparison.Ordinal);
            _ = owner.CopyAsync(copied, linewise ? $"Copied {lines} line{(lines == 1 ? "" : "s")}." : "Copied selected text.");
        }

        public void ReadClipboard(Action<string?> received)
        {
            // Read-only text still pastes into the command line and search prompts.
            var code = owner.EditableFile;
            if (TopLevel.GetTopLevel(owner)?.Clipboard is not { } clipboard)
            {
                received(null);
                return;
            }

            _ = ReadAsync();

            async Task ReadAsync()
            {
                string? text = null;
                try
                {
                    text = await clipboard.TryGetTextAsync();
                }
                catch (Exception error) when (error is IOException or System.Runtime.InteropServices.COMException)
                {
                    owner.StatusChanged?.Invoke($"Couldn't access the clipboard: {error.Message}");
                }

                // The surface may show another file by now; the paste belongs to the one it was asked for.
                if (!ReferenceEquals(owner.EditableFile, code))
                    text = null;
                owner._engineDepth++;
                try
                {
                    received(text?.Replace("\r\n", "\n", StringComparison.Ordinal));
                }
                finally
                {
                    owner._engineDepth--;
                }

                owner.SyncFromEngine();
                owner.ShowCommandLine();
            }
        }

        public void ShowMessage(string message)
        {
            owner._commandLineReported = true;
            owner.StatusChanged?.Invoke(message);
        }

        public bool RunCommand(VimCommand command)
        {
            // The handler reports its own outcome, so closing the command line mustn't clear it.
            owner._commandLineReported = true;
            if (owner.CommandHandler?.Invoke(command) == true)
                return true;
            owner._commandLineReported = false;
            if (command.Name is not ("write" or "wq" or "xit") || owner.EditableFile is not null)
                return false;
            ShowMessage("This text is read-only.");
            return true;
        }

        public bool FormatLines(int first, int last) =>
            owner.CaretInCode() is { } caret && owner.FileLineOf(caret.Block, first) is { } from
            && owner.FileLineOf(caret.Block, last) is { } to && owner.FormatRequested?.Invoke(from, to) == true;

        public (int First, int Last) VisibleLines => owner.VisibleLines();

        public void Scroll(int lines) => owner.Offset += new Vector(0, lines * LineHeight);
    }
}
