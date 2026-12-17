using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using CopilotWorkspaces.Desktop.Input;

namespace CopilotWorkspaces.Desktop.Editor;

public sealed partial class DraftEditor
{
    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (!e.Handled && !string.IsNullOrEmpty(e.Text))
        {
            HandleTextInput(e.Text);
            e.Handled = true;
        }
    }

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled)
        {
            return;
        }

        // Without a window router (or when it already offered the key), the engine sees keys here first.
        if (!KeyRouter.WasRouted(e) && VimKeys.From(e) is { } key && HandleVimKey(key))
        {
            e.Handled = true;
            return;
        }

        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var command = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
        if (_preedit.Length > 0 && !command)
        {
            return;
        }

        if (command)
        {
            switch (e.Key)
            {
                case Key.A:
                    Select(0, _snapshot.TextLength);
                    break;
                case Key.Z or Key.Y when IsReadOnly:
                    break;
                case Key.Z when shift:
                case Key.Y:
                    EndTyping();
                    RestoreCaret(Document.Redo());
                    break;
                case Key.Z:
                    EndTyping();
                    RestoreCaret(Document.Undo());
                    break;
                case Key.X or Key.V when IsReadOnly:
                    break;
                case Key.C or Key.X or Key.V:
                    e.Handled = true;
                    await ClipboardCommandAsync(e.Key);
                    return;
                case Key.Home:
                    MoveTo(0, shift);
                    break;
                case Key.End:
                    MoveTo(_snapshot.TextLength, shift);
                    break;
                default:
                    return;
            }

            e.Handled = true;
            return;
        }

        // Outside Insert mode, unmapped keys don't edit.
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt) || !InInsertMode || IsReadOnly)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Back:
                if (SelectionStart == SelectionEnd)
                {
                    _anchor = AdjacentGrapheme(_caret, forward: false);
                }

                ReplaceSelection("");
                break;
            case Key.Delete:
                if (SelectionStart == SelectionEnd)
                {
                    _anchor = AdjacentGrapheme(_caret, forward: true);
                }

                ReplaceSelection("");
                break;
            case Key.Enter:
                ReplaceSelection(Environment.NewLine);
                break;
            case Key.Tab when !shift:
                ReplaceSelection("    ");
                break;
            case Key.Left:
                MoveTo(!shift && SelectionStart != SelectionEnd ? SelectionStart
                    : AdjacentGrapheme(_caret, forward: false), shift);
                break;
            case Key.Right:
                MoveTo(!shift && SelectionStart != SelectionEnd ? SelectionEnd
                    : AdjacentGrapheme(_caret, forward: true), shift);
                break;
            case Key.Home:
                MoveTo(_snapshot.GetLineByOffset(_caret).Offset, shift);
                break;
            case Key.End:
                var line = _snapshot.GetLineByOffset(_caret);
                MoveTo(line.Offset + line.Length, shift);
                break;
            case Key.Up or Key.Down:
                var rect = GetCaretRectangle();
                var x = _preferredX ?? rect.X;
                MoveTo(HitPosition(new(x, rect.Y + LineHeight * (e.Key == Key.Up ? -0.5 : 1.5))), shift);
                _preferredX = x;
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void MoveTo(int position, bool extend)
    {
        EndTyping();
        ClearPreedit();
        _input.ResetComposition();
        Select(extend ? _anchor : position, position);
    }

    private async Task ClipboardCommandAsync(Key command)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            StatusChanged?.Invoke("The clipboard is unavailable.");
            return;
        }

        var version = Document.CaptureSnapshot();
        var start = SelectionStart;
        var end = SelectionEnd;
        try
        {
            if (command == Key.V)
            {
                var text = await clipboard.TryGetTextAsync();
                if (text is null)
                {
                    StatusChanged?.Invoke("The clipboard does not contain text.");
                }
                else if (!_disposed && Document.IsCurrent(version) && IsFocused
                    && SelectionStart == start && SelectionEnd == end)
                {
                    ReplaceSelection(text);
                }
                else
                {
                    StatusChanged?.Invoke("The draft or selection changed before paste completed. Paste again.");
                }
            }
            else
            {
                await clipboard.SetTextAsync(version.Text.GetText(start, end - start));
                if (command == Key.X)
                {
                    if (!_disposed && !IsReadOnly && IsFocused && Document.IsCurrent(version)
                        && SelectionStart == start && SelectionEnd == end)
                    {
                        EndTyping();
                        Document.Replace(start, end - start, "");
                        Select(start, start);
                    }
                    else
                    {
                        StatusChanged?.Invoke("The draft or selection changed before cut completed. Cut again.");
                    }
                }
            }
        }
        catch (Exception error) when (error is IOException or System.Runtime.InteropServices.COMException)
        {
            StatusChanged?.Invoke($"Couldn't access the clipboard: {error.Message}");
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            Focus();
            ClearPreedit();
            var position = HitPosition(e.GetPosition(this));
            MoveTo(position, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            _dragging = true;
            e.Pointer.Capture(this);
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragging)
        {
            Select(_anchor, HitPosition(e.GetPosition(this)));
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragging)
        {
            _dragging = false;
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _dragging = false;
        base.OnPointerCaptureLost(e);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var previous = _scrollY;
        _scrollY = Math.Clamp(_scrollY - e.Delta.Y * LineHeight * 3, 0,
            Math.Max(0, _heights.TotalHeight + Inset * 2 - Bounds.Height));
        if (_scrollY != previous)
        {
            InvalidateMeasure();
            InvalidateVisual();
            _input.NotifySelection();
            e.Handled = true;
        }
    }
}
