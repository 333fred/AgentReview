using System.Globalization;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using CopilotWorkspaces.Core;
using CopilotWorkspaces.Core.Text;

namespace CopilotWorkspaces.Desktop.Editor;

public sealed partial class DraftEditor : Control, IDisposable
{
    private const double LineHeight = 21;
    private const double Inset = 6;
    private static readonly IBrush ForegroundBrush = Brush.Parse("#C0C5CE");
    private static readonly IBrush SelectionBrush = Brush.Parse("#3F5570");
    private static readonly IBrush PlaceholderBrush = Brush.Parse("#65737E");
    private static readonly Pen CaretPen = new(Brush.Parse("#96B5B4"), 1.5);
    private readonly Typeface _font = new(new FontFamily(
        "Monaspace Neon NF,Monaspace Neon,Cascadia Mono,DejaVu Sans Mono,Menlo,Consolas"));
    private readonly Dictionary<int, TextLayout> _layouts = [];
    private readonly InputClient _input;
    private TextSnapshot _snapshot;
    private TextSnapshot _display;
    private BlockHeightIndex _heights;
    private int _caret;
    private VersionedDocument.UndoGroup? _typing;
    private int _anchor;
    private double _width;
    private double _scrollY;
    private double? _preferredX;
    private bool _dragging;
    private bool _disposed;
    private string _preedit = "";
    private int _preeditCursor;
    private int _compositionStart;
    private int _compositionLength;

    public DraftEditor(VersionedDocument document)
    {
        Document = document;
        _snapshot = document.Current;
        _display = _snapshot;
        _heights = new(Enumerable.Repeat(LineHeight, _display.LineCount));
        _input = new(this);
        Focusable = true;
        ClipToBounds = true;
        Cursor = new(StandardCursorType.Ibeam);
        AddHandler(TextInputMethodClientRequestedEvent, (_, e) => e.Client = _input);
        Document.Changed += OnDocumentChanged;
        InitializeVim();
    }

    public VersionedDocument Document { get; }
    public int CaretIndex => _caret;
    public int SelectionStart => Math.Min(_anchor, _caret);
    public int SelectionEnd => Math.Max(_anchor, _caret);
    public string SelectedText => _snapshot.GetText(SelectionStart, SelectionEnd - SelectionStart);
    public event Action<string>? StatusChanged;

    public string Text
    {
        get => Document.Text;
        set => Document.Text = value;
    }

    /// <summary>Shown while the draft is empty.</summary>
    public string? Placeholder
    {
        get => _placeholder;
        set
        {
            _placeholder = value;
            InvalidateVisual();
        }
    }

    /// <summary>While read-only, as during a send, edits do nothing and Insert mode ends.</summary>
    public bool IsReadOnly
    {
        get => _vimBuffer.IsReadOnly;
        set
        {
            if (_vimBuffer.IsReadOnly == value)
                return;
            _vimBuffer.IsReadOnly = value;
            if (value)
            {
                EndTyping();
                _vim.Reset();
            }

            InvalidateVisual();
        }
    }

    /// <summary>Inserts <paramref name="text"/> as one undo step and puts the caret at <paramref name="caretAfter"/>.</summary>
    public void Insert(int offset, string text, int caretAfter)
    {
        if (IsReadOnly)
            return;
        EndTyping();
        _vim.EditAsSeparateStep(() =>
        {
            using (var group = Document.BeginUndoGroup(_caret))
            {
                Document.Replace(offset, 0, text);
                group.CaretAfter = caretAfter;
            }

            Select(caretAfter, caretAfter);
        });
    }

    /// <summary>When set, the editor is as tall as its text, up to the height it is given, as in a composer.</summary>
    public bool GrowsWithContent { get; init; }

    /// <summary>Enters Insert mode at the caret, ready for typing.</summary>
    public void StartInsert() => _vim.StartInsertMode();

    private string? _placeholder;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FlowDirectionProperty)
        {
            ClearLayouts();
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    public void Select(int anchor, int caret)
    {
        SetSelection(anchor, caret);
        SyncToEngine();
    }

    private void SetSelection(int anchor, int caret)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(anchor);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(anchor, _snapshot.TextLength);
        ArgumentOutOfRangeException.ThrowIfNegative(caret);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(caret, _snapshot.TextLength);
        _anchor = anchor;
        _caret = caret;
        _preferredX = null;
        RevealCaret();
        _input.NotifySelection();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : 600;
        if (Math.Abs(_width - width) > 0.5)
        {
            _width = width;
            ClearLayouts();
            _heights = new(Enumerable.Repeat(LineHeight, _display.LineCount));
        }

        if (GrowsWithContent || !double.IsFinite(availableSize.Height))
        {
            for (var row = 0; row < _display.LineCount && _heights.GetTop(row) <= availableSize.Height; row++)
                GetLayout(row);
            // Composers keep a strip below the text for the mode label.
            var content = _heights.TotalHeight + Inset * 2 + (GrowsWithContent ? 14 : 0);
            if (content <= availableSize.Height || !double.IsFinite(availableSize.Height))
                return new(width, content);
        }

        MeasureVisible(availableSize.Height);
        return new(width, availableSize.Height);
    }

    private void MeasureVisible(double height)
    {
        var first = _heights.FindBlock(_scrollY);
        for (var i = Math.Max(0, first); i < _display.LineCount && _heights.GetTop(i) < _scrollY + height; i++)
        {
            GetLayout(i);
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brush.Parse("#2B303B"), new Rect(Bounds.Size));
        if (_snapshot.TextLength == 0 && _preedit.Length == 0 && _placeholder is { Length: > 0 } placeholder)
        {
            using var hint = new TextLayout(placeholder, _font, 13, PlaceholderBrush, textWrapping: TextWrapping.Wrap,
                maxWidth: Math.Max(1, _width - Inset * 2), lineHeight: LineHeight);
            hint.Draw(context, new(Inset, Inset - _scrollY));
        }
        var used = new HashSet<int>();
        var first = _heights.FindBlock(_scrollY);
        for (var row = Math.Max(0, first);
             row < _display.LineCount && _heights.GetTop(row) < _scrollY + Bounds.Height; row++)
        {
            used.Add(row);
            var line = _display.GetLineByNumber(row + 1);
            var layout = GetLayout(row);
            var y = _heights.GetTop(row) + Inset - _scrollY;
            if (_preedit.Length == 0)
            {
                var start = Math.Clamp(SelectionStart - line.Offset, 0, line.Length);
                var end = Math.Clamp(SelectionEnd - line.Offset, 0, line.Length);
                foreach (var rect in layout.HitTestTextRange(start, end - start))
                {
                    context.FillRectangle(SelectionBrush, rect.Translate(new(Inset, y)));
                }
            }

            layout.Draw(context, new(Inset, y));
            if (_preedit.Length > 0)
            {
                var preeditStart = Math.Clamp(_compositionStart - line.Offset, 0, line.Length);
                var preeditEnd = Math.Clamp(_compositionStart + _preedit.Length - line.Offset, 0, line.Length);
                foreach (var rect in layout.HitTestTextRange(preeditStart, preeditEnd - preeditStart))
                {
                    context.DrawLine(CaretPen, new(Inset + rect.Left, y + rect.Bottom - 1),
                        new(Inset + rect.Right, y + rect.Bottom - 1));
                }
            }
        }

        if (IsFocused && (InInsertMode || _preedit.Length > 0))
        {
            var caret = GetCaretRectangle();
            context.DrawLine(CaretPen, caret.TopLeft, caret.BottomLeft);
        }

        RenderVim(context);

        foreach (var row in _layouts.Keys.Where(row => !used.Contains(row)).ToArray())
        {
            _layouts[row].Dispose();
            _layouts.Remove(row);
        }
    }

    private TextLayout GetLayout(int row)
    {
        if (!_layouts.TryGetValue(row, out var layout))
        {
            var line = _display.GetLineByNumber(row + 1);
            var text = _display.GetText(line.Offset, line.Length);

            layout = new(text, _font, 13, ForegroundBrush, textWrapping: TextWrapping.Wrap,
                flowDirection: FlowDirection, maxWidth: Math.Max(1, _width - Inset * 2), lineHeight: LineHeight);
            _layouts.Add(row, layout);
            _heights.SetHeight(row, Math.Max(LineHeight, layout.Height));
        }

        return layout;
    }

    private Rect GetCaretRectangle()
    {
        var caret = _preedit.Length > 0 ? _compositionStart + _preeditCursor : _caret;
        var line = _display.GetLineByOffset(caret);
        var position = caret - line.Offset;
        var rect = GetLayout(line.Number - 1).HitTestTextPosition(position);
        return new(Inset + rect.X, Inset + _heights.GetTop(line.Number - 1) + rect.Y - _scrollY,
            1.5, Math.Max(LineHeight, rect.Height));
    }

    private void RevealCaret()
    {
        if (_width <= Inset * 2 || Bounds.Height <= 0)
        {
            return;
        }

        var rect = GetCaretRectangle();
        if (rect.Top < Inset)
        {
            _scrollY += rect.Top - Inset;
        }
        else if (rect.Bottom > Bounds.Height - Inset)
        {
            _scrollY += rect.Bottom - Bounds.Height + Inset;
        }

        _scrollY = Math.Clamp(_scrollY, 0, Math.Max(0, _heights.TotalHeight + Inset * 2 - Bounds.Height));
        InvalidateMeasure();
    }

    private int HitPosition(Point point)
    {
        var y = Math.Max(0, point.Y - Inset + _scrollY);
        var row = _heights.FindBlock(y);
        var line = _display.GetLineByNumber(row + 1);
        var hit = GetLayout(row).HitTestPoint(new(Math.Max(0, point.X - Inset), y - _heights.GetTop(row)));
        var position = line.Offset + Math.Clamp(hit.TextPosition, 0, line.Length);
        return _preedit.Length == 0 || position <= _compositionStart ? position
            : position >= _compositionStart + _preedit.Length
                ? position + _compositionLength - _preedit.Length : _compositionStart;
    }

    private void OnDocumentChanged(DocumentEdit change)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Post(() => OnDocumentChanged(change));
            return;
        }

        if (_disposed)
        {
            return;
        }

        ClearPreedit();
        var first = _snapshot.GetLineByOffset(change.Offset).Number - 1;
        var last = _snapshot.GetLineByOffset(change.Offset + change.RemovedText.Length).Number - 1;
        var delta = change.Snapshot.Text.LineCount - _snapshot.LineCount;
        var retained = _layouts.Where(item => item.Key < first || item.Key > last).ToArray();
        foreach (var row in _layouts.Keys.Where(row => row >= first && row <= last).ToArray())
        {
            _layouts[row].Dispose();
        }

        _layouts.Clear();
        foreach (var (row, layout) in retained)
        {
            _layouts.Add(row > last ? row + delta : row, layout);
        }

        _snapshot = change.Snapshot.Text;
        _display = _snapshot;
        if (delta != 0)
        {
            var previous = _heights;
            _heights = new(Enumerable.Range(0, _snapshot.LineCount).Select(row =>
                row < first ? previous[row]
                : row > last + delta ? previous[row - delta] : LineHeight));
        }
        else
        {
            for (var row = first; row <= last; row++)
            {
                _heights.SetHeight(row, LineHeight);
            }
        }

        if (GrowsWithContent)
            InvalidateMeasure();
        _caret = MapPosition(_caret);
        _anchor = MapPosition(_anchor);
        // Edits the engine didn't make, such as typing over a selection or an app change, move its cursor too.
        if (_engineDepth == 0)
            SyncToEngine();
        RevealCaret();
        _input.NotifyText();
        InvalidateMeasure();
        InvalidateVisual();

        int MapPosition(int position) => position < change.Offset ? position
            : position >= change.Offset + change.RemovedText.Length
                ? position + change.InsertedText.Length - change.RemovedText.Length
                : change.Offset + change.InsertedText.Length;
    }

    private void ReplaceSelection(string text)
    {
        if (IsReadOnly)
            return;
        var start = SelectionStart;
        var length = SelectionEnd - start;
        ClearPreedit();
        // Consecutive typing undoes as one step, like an Insert-mode session; moving the caret ends it.
        _typing ??= Document.BeginUndoGroup(_caret);
        Document.Replace(start, length, text);
        _typing.CaretAfter = start + text.Length;
        Select(start + text.Length, start + text.Length);
    }

    private void EndTyping()
    {
        _typing?.Dispose();
        _typing = null;
    }

    private void RestoreCaret(int? caret)
    {
        if (caret is { } position)
        {
            position = Math.Clamp(position, 0, _snapshot.TextLength);
            Select(position, position);
        }
    }

    private int AdjacentGrapheme(int position, bool forward)
    {
        var line = _snapshot.GetLineByOffset(position);
        var relative = position - line.Offset;
        if (forward && relative >= line.Length)
        {
            return Math.Min(_snapshot.TextLength, line.Offset + line.Length + line.DelimiterLength);
        }

        if (!forward && relative == 0)
        {
            if (line.Number == 1)
            {
                return 0;
            }

            var previous = _snapshot.GetLineByNumber(line.Number - 1);
            return previous.Offset + previous.Length;
        }

        var positions = StringInfo.ParseCombiningCharacters(_snapshot.GetText(line.Offset, line.Length));
        if (forward)
        {
            foreach (var next in positions)
            {
                if (next > relative)
                {
                    return line.Offset + next;
                }
            }

            return line.Offset + line.Length;
        }

        for (var i = positions.Length - 1; i >= 0; i--)
        {
            if (positions[i] < relative)
            {
                return line.Offset + positions[i];
            }
        }

        return line.Offset;
    }

    private void ClearLayouts()
    {
        foreach (var layout in _layouts.Values)
        {
            layout.Dispose();
        }

        _layouts.Clear();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new DraftPeer(this);

    public void Dispose()
    {
        if (!_disposed)
        {
            EndTyping();
            _vim.Reset();
            _vim.StateChanged -= SyncFromEngine;
            Document.Changed -= OnDocumentChanged;
            ClearLayouts();
            _disposed = true;
        }
    }

    private sealed class DraftPeer(DraftEditor owner) : ControlAutomationPeer(owner), IValueProvider
    {
        public bool IsReadOnly => owner.IsReadOnly;
        public string Value => owner.Document.Text;

        public void SetValue(string? value)
        {
            if (owner.IsReadOnly)
                throw new InvalidOperationException("The draft is read-only.");
            owner.Document.Text = value ?? "";
        }
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Edit;
    }
}
