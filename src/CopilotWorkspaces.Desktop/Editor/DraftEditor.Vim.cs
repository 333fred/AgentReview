using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using CopilotWorkspaces.Core.Editing;
using CopilotWorkspaces.Desktop.Input;

namespace CopilotWorkspaces.Desktop.Editor;

/// <summary>Vim editing: the engine owns modes and commands, and the editor keeps its selection in step with it.</summary>
public sealed partial class DraftEditor : IKeySink
{
    private static readonly IBrush BlockCaretBrush = new SolidColorBrush(Color.Parse("#96B5B4"), 0.55);
    private static readonly IBrush ModeBrush = Brush.Parse("#8FA1B3");
    private VimDocumentBuffer _vimBuffer = null!;
    private VimEngine _vim = null!;
    private int _engineDepth;
    private string? _swallowText;
    private int _vimCaret;
    private double _characterWidth;

    internal VimEngine Vim => _vim;

    /// <summary>The mode and any partly typed command or search, as Vim's status line shows them.</summary>
    internal string ModeText => _vim.CommandLine ?? (_vim.Mode switch
    {
        VimMode.Insert => "INSERT",
        VimMode.Replace => "REPLACE",
        VimMode.Visual => "VISUAL",
        VimMode.VisualLine => "V-LINE",
        VimMode.VisualBlock => "V-BLOCK",
        _ => "NORMAL",
    } + (_vim.PendingKeys.Length > 0 ? "  " + _vim.PendingKeys : ""));

    /// <summary>Handles Esc in Normal mode with nothing pending, such as by closing a composer.</summary>
    public Action? EscapeInNormal { get; set; }

    /// <summary>Runs ex commands the engine leaves to its host, such as <c>:w</c> and <c>:q</c>; false reports them as unknown.</summary>
    public Func<VimCommand, bool>? CommandHandler { get; set; }

    /// <summary>Sees each key before the engine, even mid-command, and returns true for keys it handled, such as submit shortcuts.</summary>
    public Func<string, bool>? KeyOverride { get; set; }

    private bool InInsertMode => _vim.Mode is VimMode.Insert or VimMode.Replace;

    bool IKeySink.IsKeySinkActive => !_disposed;

    KeyMode IKeySink.Mode => InInsertMode ? KeyMode.Insert : KeyMode.Normal;

    bool IKeySink.IsPending => _vim.IsPending;

    bool IKeySink.HandleKey(string key) => HandleVimKey(key);

    private void InitializeVim()
    {
        _vimBuffer = new VimDocumentBuffer(Document);
        _vim = new VimEngine(_vimBuffer, new VimHost(this),
            new VimOptions { UseSystemClipboard = true, SemicolonOpensCommandLine = true });
        _vim.StateChanged += SyncFromEngine;
        // Drafts open ready for typing, like Neovim's comment buffers with startinsert.
        _vim.StartInsertMode();
    }

    private bool HandleVimKey(string key)
    {
        _swallowText = null;
        if (_disposed || _preedit.Length > 0)
            return false;

        // A selection made with the mouse or Ctrl+A in Insert mode is replaced the usual way.
        if (InInsertMode && SelectionStart != SelectionEnd && key is "<BS>" or "<Del>" or "<CR>" or "<Tab>")
            return false;

        if (KeyOverride?.Invoke(key) == true)
            return true;

        if (key == "<Esc>" && _vim.Mode == VimMode.Normal && !_vim.IsPending && EscapeInNormal is { } escape)
        {
            escape();
            return true;
        }

        bool handled;
        _engineDepth++;
        try
        {
            EndTyping();
            // j and k move by displayed line when nothing is pending, like the user's Neovim mappings.
            if (!InInsertMode && !_vim.IsPending && key is "j" or "k" or "<Down>" or "<Up>")
            {
                _vim.Handle("g");
                handled = _vim.Handle(key is "j" or "<Down>" ? "j" : "k");
            }
            else
            {
                handled = _vim.Handle(key);
            }
        }
        finally
        {
            _engineDepth--;
        }

        // The key's text input, which follows the key press, was part of the command.
        if (handled && (!key.StartsWith('<') || key is "<Space>" or "<lt>"))
            _swallowText = key switch { "<Space>" => " ", "<lt>" => "<", _ => key };
        SyncFromEngine();
        return handled;
    }

    /// <summary>Routes typed text: inserted in Insert mode or a search, and otherwise already run as a command.</summary>
    private void HandleTextInput(string text)
    {
        var swallow = _swallowText;
        _swallowText = null;
        if (text == swallow)
            return;

        if (_vim.CommandLine is null && !InInsertMode)
            return;

        if (_vim.CommandLine is null && SelectionStart != SelectionEnd)
        {
            ReplaceSelection(text);
            return;
        }

        ClearPreedit();
        _engineDepth++;
        try
        {
            _vim.InsertText(text);
        }
        finally
        {
            _engineDepth--;
        }

        SyncFromEngine();
    }

    /// <summary>Shows the engine's cursor, selection, and mode.</summary>
    private void SyncFromEngine()
    {
        if (_disposed)
            return;

        var cursor = _vimBuffer.ToOffset(_vim.Cursor);
        _vimCaret = cursor;
        int anchor, caret;
        if (_vim.IsVisual)
        {
            var (start, end) = _vim.Selection;
            int from, to;
            if (_vim.Mode == VimMode.VisualLine)
            {
                from = _vimBuffer.ToOffset(start with { Column = 0 });
                to = _vimBuffer.ToOffset(end with { Column = int.MaxValue });
            }
            else
            {
                var line = _vimBuffer.GetLine(end.Line);
                from = _vimBuffer.ToOffset(start);
                to = _vimBuffer.ToOffset(end with { Column = end.Column < line.Length ? VimText.NextGrapheme(line, end.Column) : line.Length });
            }

            (anchor, caret) = _vim.Cursor >= _vim.Anchor ? (from, to) : (to, from);
        }
        else if (InInsertMode && cursor == _caret)
        {
            (anchor, caret) = (_anchor, _caret);
        }
        else
        {
            (anchor, caret) = (cursor, cursor);
        }

        SetSelection(Math.Clamp(anchor, 0, _snapshot.TextLength), Math.Clamp(caret, 0, _snapshot.TextLength));
    }

    /// <summary>Moves the engine to a selection made outside it, with the mouse or by the app.</summary>
    private void SyncToEngine()
    {
        if (_engineDepth > 0 || _disposed)
            return;

        var anchor = _vimBuffer.ToPosition(_anchor);
        var caret = _caret;
        // Visual selections include the character under the cursor, so the cursor sits on the last selected one.
        if (!InInsertMode && _caret > _anchor)
            caret = PreviousGrapheme(_caret);
        _engineDepth++;
        try
        {
            _vim.SetSelection(anchor, _vimBuffer.ToPosition(caret));
        }
        finally
        {
            _engineDepth--;
        }

        _vimCaret = _vimBuffer.ToOffset(_vim.Cursor);
        InvalidateVisual();
    }

    private int PreviousGrapheme(int offset)
    {
        var position = _vimBuffer.ToPosition(offset);
        var line = _vimBuffer.GetLine(position.Line);
        return position.Column == 0 ? offset : offset - (position.Column - VimText.PreviousGrapheme(line, position.Column));
    }

    private void RenderVim(DrawingContext context)
    {
        if (!IsFocused)
            return;

        if (!InInsertMode && _preedit.Length == 0)
        {
            var line = _display.GetLineByOffset(Math.Clamp(_vimCaret, 0, _display.TextLength));
            var row = line.Number - 1;
            var column = _vimCaret - line.Offset;
            var text = _display.GetText(line.Offset, line.Length);
            var length = column < text.Length ? VimText.NextGrapheme(text, column) - column : 0;
            var layout = GetLayout(row);
            var top = _heights.GetTop(row) + Inset - _scrollY;
            var rect = length > 0
                ? layout.HitTestTextRange(column, length).FirstOrDefault()
                : new Rect(layout.HitTestTextPosition(column).Position, new Size(CharacterWidth, LineHeight));
            context.FillRectangle(BlockCaretBrush, rect.Translate(new(Inset, top)).WithHeight(Math.Max(rect.Height, LineHeight)));
        }

        using var mode = new TextLayout(ModeText, _font, 11, ModeBrush);
        mode.Draw(context, new Point(Bounds.Width - mode.WidthIncludingTrailingWhitespace - Inset,
            Bounds.Height - mode.Height - 2));
    }

    private double CharacterWidth
    {
        get
        {
            if (_characterWidth <= 0)
            {
                using var probe = new TextLayout("0", _font, 13, ForegroundBrush);
                _characterWidth = Math.Max(1, probe.WidthIncludingTrailingWhitespace);
            }

            return _characterWidth;
        }
    }

    private VimPosition? MoveByDisplayLines(VimPosition from, int lines, int preferredColumn)
    {
        if (_width <= Inset * 2)
            return null;

        var offset = _vimBuffer.ToOffset(from);
        var line = _display.GetLineByOffset(offset);
        var row = line.Number - 1;
        var rect = GetLayout(row).HitTestTextPosition(offset - line.Offset);
        var y = _heights.GetTop(row) + rect.Y + LineHeight / 2 + lines * LineHeight;
        y = Math.Clamp(y, LineHeight / 2, Math.Max(LineHeight / 2, _heights.TotalHeight - LineHeight / 2));
        var target = Math.Clamp(_heights.FindBlock(y), 0, _display.LineCount - 1);
        var layout = GetLayout(target);
        var wrapWidth = Math.Max(CharacterWidth, _width - Inset * 2);
        var x = preferredColumn == int.MaxValue ? double.MaxValue / 2 : preferredColumn * CharacterWidth % wrapWidth;
        var hit = layout.HitTestPoint(new(x, Math.Max(0, y - _heights.GetTop(target))));
        var targetLine = _display.GetLineByNumber(target + 1);
        return new VimPosition(target, Math.Clamp(hit.TextPosition, 0, targetLine.Length));
    }

    private void ScrollBy(double delta)
    {
        _scrollY = Math.Clamp(_scrollY + delta, 0, Math.Max(0, _heights.TotalHeight + Inset * 2 - Bounds.Height));
        InvalidateMeasure();
        InvalidateVisual();
        _input.NotifySelection();
    }

    private sealed class VimHost(DraftEditor owner) : IVimHost
    {
        public void SetClipboard(string text, bool linewise)
        {
            if (TopLevel.GetTopLevel(owner)?.Clipboard is not { } clipboard)
            {
                owner.StatusChanged?.Invoke("The clipboard is unavailable.");
                return;
            }

            _ = SetAsync();

            async Task SetAsync()
            {
                try
                {
                    await clipboard.SetTextAsync(text);
                }
                catch (Exception error) when (error is IOException or System.Runtime.InteropServices.COMException)
                {
                    owner.StatusChanged?.Invoke($"Couldn't access the clipboard: {error.Message}");
                }
            }
        }

        public void ReadClipboard(Action<string?> received)
        {
            if (TopLevel.GetTopLevel(owner)?.Clipboard is not { } clipboard)
            {
                owner.StatusChanged?.Invoke("The clipboard is unavailable.");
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

                if (owner._disposed)
                    return;
                owner._engineDepth++;
                try
                {
                    received(text);
                }
                finally
                {
                    owner._engineDepth--;
                }

                owner.SyncFromEngine();
            }
        }

        public void ShowMessage(string message) => owner.StatusChanged?.Invoke(message);

        public bool RunCommand(VimCommand command) => owner.CommandHandler?.Invoke(command) ?? false;

        public VimPosition? MoveByDisplayLines(VimPosition from, int lines, int preferredColumn) =>
            owner.MoveByDisplayLines(from, lines, preferredColumn);

        public (int First, int Last) VisibleLines =>
            (Math.Max(0, owner._heights.FindBlock(owner._scrollY)),
                Math.Max(0, owner._heights.FindBlock(owner._scrollY + Math.Max(0, owner.Bounds.Height - Inset * 2 - 1))));

        public void Scroll(int lines) => owner.ScrollBy(lines * LineHeight);

        public void ScrollTo(int line, VimScrollAnchor anchor)
        {
            var row = Math.Clamp(line, 0, owner._display.LineCount - 1);
            var top = owner._heights.GetTop(row);
            var height = owner._heights[row];
            var target = anchor switch
            {
                VimScrollAnchor.Top => top,
                VimScrollAnchor.Middle => top - (owner.Bounds.Height - height) / 2,
                _ => top + height + Inset * 2 - owner.Bounds.Height,
            };
            owner.ScrollBy(target - owner._scrollY);
        }
    }
}
