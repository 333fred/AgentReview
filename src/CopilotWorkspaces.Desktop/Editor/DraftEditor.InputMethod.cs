using Avalonia;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using CopilotWorkspaces.Core;

namespace CopilotWorkspaces.Desktop.Editor;

public sealed partial class DraftEditor
{
    private void SetPreedit(string? text, int? cursor)
    {
        if (string.IsNullOrEmpty(text))
        {
            ClearPreedit();
        }
        else
        {
            if (_preedit.Length == 0)
            {
                _compositionStart = SelectionStart;
                _compositionLength = SelectionEnd - SelectionStart;
            }

            _preedit = text;
            _preeditCursor = Math.Clamp(cursor ?? text.Length, 0, text.Length);
            _display = _snapshot.Replace(_compositionStart, _compositionLength, text);
            ClearLayouts();
            _heights = new BlockHeightIndex(Enumerable.Repeat(LineHeight, _display.LineCount));
        }

        RevealCaret();
        InvalidateMeasure();
        InvalidateVisual();
        _input.NotifySelection();
    }

    private void ClearPreedit()
    {
        if (_preedit.Length > 0)
        {
            _preedit = "";
            _preeditCursor = 0;
            _display = _snapshot;
            ClearLayouts();
            _heights = new(Enumerable.Repeat(LineHeight, _snapshot.LineCount));
        }
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        RevealCaret();
        _input.NotifyText();
        InvalidateVisual();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        EndTyping();
        _vim.BreakUndo();
        ClearPreedit();
        base.OnLostFocus(e);
        InvalidateMeasure();
        InvalidateVisual();
    }

    private sealed class InputClient(DraftEditor owner) : TextInputMethodClient
    {
        private CopilotWorkspaces.Core.Text.DocumentLine Line => owner._snapshot.GetLineByOffset(owner._caret);
        public override Visual TextViewVisual => owner;
        public override bool SupportsPreedit => true;
        public override bool SupportsSurroundingText => true;
        public override string SurroundingText => owner._snapshot.GetText(Line.Offset, Line.Length);
        public override Rect CursorRectangle => owner.GetCaretRectangle();
        public override TextSelection Selection
        {
            get
            {
                var line = Line;
                return new(Math.Clamp(owner._anchor - line.Offset, 0, line.Length),
                    Math.Clamp(owner._caret - line.Offset, 0, line.Length));
            }
            set
            {
                var line = Line;
                owner.Select(line.Offset + Math.Clamp(value.Start, 0, line.Length),
                    line.Offset + Math.Clamp(value.End, 0, line.Length));
            }
        }

        public override void SetPreeditText(string? preeditText) => owner.SetPreedit(preeditText, null);
        public override void SetPreeditText(string? preeditText, int? cursorPos) =>
            owner.SetPreedit(preeditText, cursorPos);

        public override void ExecuteContextMenuAction(ContextMenuAction action)
        {
            if (action == ContextMenuAction.SelectAll)
            {
                owner.Select(0, owner._snapshot.TextLength);
                return;
            }

            var key = action switch
            {
                ContextMenuAction.Copy => Key.C,
                ContextMenuAction.Cut => Key.X,
                ContextMenuAction.Paste => Key.V,
                _ => throw new ArgumentOutOfRangeException(nameof(action)),
            };
            _ = owner.ClipboardCommandAsync(key);
        }

        public void NotifySelection()
        {
            RaiseSelectionChanged();
            RaiseCursorRectangleChanged();
        }

        public void NotifyText()
        {
            RaiseSurroundingTextChanged();
            NotifySelection();
        }

        public void ResetComposition() => RequestReset();
    }
}
