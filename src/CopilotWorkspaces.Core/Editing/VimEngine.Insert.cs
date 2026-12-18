using System.Text;

namespace CopilotWorkspaces.Core.Editing;

public sealed partial class VimEngine
{
    private IDisposable? _insertChange;
    private int _insertCount = 1;
    private VimPosition _insertStart;
    private bool _insertRegister;
    private bool _stoppedAtInsertStart;
    private int? _autoIndentLine;
    private string _openLinePrefix = "";
    private readonly List<(bool IsText, string Value)> _session = [];

    /// <summary>Inserts typed text (from text input or an IME) in Insert mode, or into a search being typed.</summary>
    /// <returns>False outside Insert mode, where typed text isn't the engine's.</returns>
    public bool InsertText(string text)
    {
        if (_search is not null)
        {
            AppendSearchText(text);
            return true;
        }

        if (Mode is not (VimMode.Insert or VimMode.Replace) || text.Length == 0)
            return false;
        if (!RequireEditable())
            return true;

        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (text.Contains('\n'))
        {
            // Pasted or composed line breaks don't autoindent.
            InsertRaw(text);
        }
        else
        {
            InsertRaw(text);
        }

        Record(true, text);
        StateChanged?.Invoke();
        return true;
    }

    private void InsertRaw(string text)
    {
        ReplaceText(_cursor, _cursor, text);
        var lines = text.Split('\n');
        _cursor = lines.Length == 1 ? _cursor with { Column = _cursor.Column + text.Length }
            : new VimPosition(_cursor.Line + lines.Length - 1, lines[^1].Length);
        _preferredColumn = DisplayColumn(_cursor);
        _autoIndentLine = null;
    }

    private void Record(bool isText, string value)
    {
        _session.Add((isText, value));
        if (!_replaying && _lastChange is { } change)
            change.Inserted.Add((isText, value));
    }

    private Parse StartInsert(List<string> command, VimPosition position, int count)
    {
        if (!RequireEditable())
            return Parse.Done;

        RecordChange(command);
        _cursor = Clamp(position, allowEnd: true);
        EnterInsertMode(Buffer.BeginChange(_cursor), count);
        return Parse.Done;
    }

    private void BeginInsert(List<string> command, VimPosition position, int count) => StartInsert(command, position, count);

    private Parse OpenLine(bool below, int count, List<string> command)
    {
        if (!RequireEditable())
            return Parse.Done;

        RecordChange(command);
        var change = Buffer.BeginChange(_cursor);
        var text = CurrentLine;
        var indent = text[..VimText.FirstNonBlank(text)];
        if (below)
        {
            ReplaceText(_cursor with { Column = text.Length }, _cursor with { Column = text.Length }, "\n" + indent);
            _cursor = new(_cursor.Line + 1, indent.Length);
        }
        else
        {
            ReplaceText(_cursor with { Column = 0 }, _cursor with { Column = 0 }, indent + "\n");
            _cursor = _cursor with { Column = indent.Length };
        }

        EnterInsertMode(change, count);
        _openLinePrefix = "\n" + indent;
        _autoIndentLine = indent.Length > 0 ? _cursor.Line : null;
        return Parse.Done;
    }

    private void EnterInsertMode(IDisposable change, int count)
    {
        _insertChange = change;
        _insertCount = Math.Max(1, count);
        _insertStart = _cursor;
        _stoppedAtInsertStart = false;
        _openLinePrefix = "";
        _autoIndentLine = null;
        _session.Clear();
        Mode = VimMode.Insert;
        _preferredColumn = DisplayColumn(_cursor);
        StateChanged?.Invoke();
    }

    private bool HandleInsertKey(string key)
    {
        if (Buffer.IsReadOnly && key is not ("<Esc>" or "<C-c>" or "<C-[>"))
            return !RequireEditable();

        if (_insertRegister)
        {
            _insertRegister = false;
            if (key.Length == 1 && IsRegisterName(key))
            {
                Fetch(key[0], value =>
                {
                    if (value is not null && Mode == VimMode.Insert)
                    {
                        var text = value.Text;
                        InsertRaw(text);
                        Record(true, text);
                    }
                });
            }

            StateChanged?.Invoke();
            return true;
        }

        switch (key)
        {
            case "<Esc>" or "<C-c>" or "<C-[>":
                LeaveInsert();
                return true;
            case "<CR>" or "<C-m>" or "<C-j>":
                InsertNewline();
                Record(false, key);
                break;
            case "<BS>":
                Backspace();
                Record(false, key);
                break;
            case "<Del>":
                DeleteForward();
                Record(false, key);
                break;
            case "<Tab>":
                {
                    var text = Options.ExpandTab
                        ? new string(' ', Options.ShiftWidth - DisplayColumn(_cursor) % Options.ShiftWidth)
                        : "\t";
                    InsertRaw(text);
                    Record(true, text);
                    break;
                }

            case "<C-w>" or "<C-BS>":
                DeleteBefore(word: true);
                Record(false, key);
                break;
            case "<C-u>":
                DeleteBefore(word: false);
                Record(false, key);
                break;
            case "<C-r>":
                _insertRegister = true;
                break;
            case "<C-v>" when Options.CtrlVPastes:
                PasteInInsert();
                break;
            case "<Left>" or "<Right>" or "<Up>" or "<Down>" or "<Home>" or "<End>":
                MoveInInsert(key);
                Record(false, key);
                break;
            default:
                return false;
        }

        StateChanged?.Invoke();
        return true;
    }

    /// <summary>Ctrl+V in Insert or Replace mode: inserts the clipboard as its own undo step, without autoindent.</summary>
    private void PasteInInsert()
    {
        Fetch('+', value =>
        {
            if (value is not { Text.Length: > 0 } || Mode is not (VimMode.Insert or VimMode.Replace))
                return;

            CloseInsertChange();
            using (Buffer.BeginChange(_cursor))
            {
                InsertRaw(value.Text);
                Buffer.SetChangeCaret(_cursor);
            }

            BreakInsert();
            _insertChange = Buffer.BeginChange(_cursor);
            Record(true, value.Text);
        });
    }

    private void MoveInInsert(string key)
    {
        var text = CurrentLine;
        switch (key)
        {
            case "<Left>":
                if (_cursor.Column > 0)
                    _cursor = _cursor with { Column = VimText.PreviousGrapheme(text, _cursor.Column) };
                break;
            case "<Right>":
                if (_cursor.Column < text.Length)
                    _cursor = _cursor with { Column = VimText.NextGrapheme(text, _cursor.Column) };
                break;
            case "<Home>":
                _cursor = _cursor with { Column = 0 };
                break;
            case "<End>":
                _cursor = _cursor with { Column = text.Length };
                break;
            default:
                var line = Math.Clamp(_cursor.Line + (key == "<Down>" ? 1 : -1), 0, LastLine);
                _cursor = new(line, ColumnForDisplay(line, _preferredColumn));
                return;
        }

        _preferredColumn = DisplayColumn(_cursor);
        BreakInsert();
    }

    /// <summary>
    /// Starts a new undo step and insert within the same Insert session, as moving the cursor does: a count no longer
    /// repeats what came before, and Ctrl+W and Ctrl+U stop at the new start.
    /// </summary>
    private void BreakInsert()
    {
        if (_replaying)
            return;
        _insertStart = _cursor;
        _stoppedAtInsertStart = false;
        _insertCount = 1;
        _openLinePrefix = "";
        _session.Clear();
        if (_insertChange is not null)
        {
            CloseInsertChange();
            _insertChange = Buffer.BeginChange(_cursor);
        }
    }

    /// <summary>
    /// Runs an edit the host makes, such as inserting a template, as its own undo step, apart from any typing in an
    /// open Insert mode. The edit should leave the cursor where typing continues.
    /// </summary>
    public void EditAsSeparateStep(Action edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (_insertChange is null)
        {
            edit();
            return;
        }

        CloseInsertChange();
        try
        {
            edit();
        }
        finally
        {
            BreakInsert();
            _insertChange = Buffer.BeginChange(_cursor);
        }
    }

    /// <summary>Ends the current undo step without leaving Insert mode, like <c>i_CTRL-G_u</c>.</summary>
    public void BreakUndo()
    {
        if (Mode is VimMode.Insert or VimMode.Replace)
            BreakInsert();
    }

    /// <summary>Enters Insert mode at the cursor, as <c>:startinsert</c> does.</summary>
    public void StartInsertMode()
    {
        if (Mode is VimMode.Insert or VimMode.Replace)
            return;
        if (IsVisual)
            ExitVisual();
        _keys.Clear();
        if (!RequireEditable())
            return;
        EnterInsertMode(Buffer.BeginChange(_cursor), 1);
    }

    /// <summary>Selects text with the mouse: Visual mode from Normal mode, or just the cursor otherwise.</summary>
    public void SetSelection(VimPosition anchor, VimPosition cursor)
    {
        _keys.Clear();
        if (anchor == cursor || Mode is VimMode.Insert or VimMode.Replace)
        {
            if (IsVisual)
                ExitVisual();
            Cursor = cursor;
            return;
        }

        if (!IsVisual)
            Mode = VimMode.Visual;
        _anchor = Clamp(anchor, allowEnd: true);
        _cursor = Clamp(cursor, allowEnd: true);
        _preferredColumn = DisplayColumn(_cursor);
        StateChanged?.Invoke();
    }

    private void CloseInsertChange()
    {
        var change = _insertChange;
        _insertChange = null;
        if (change is null)
            return;
        Buffer.SetChangeCaret(_cursor);
        change.Dispose();
    }

    private void InsertNewline()
    {
        var text = CurrentLine;
        var indent = text[..Math.Min(VimText.FirstNonBlank(text), _cursor.Column)];
        var rest = _cursor.Column;
        while (rest < text.Length && text[rest] is ' ' or '\t')
            rest++;

        // A line holding only the indent this insert added loses it, as with 'autoindent'.
        if (_autoIndentLine == _cursor.Line && text.Trim().Length == 0)
        {
            ReplaceText(_cursor with { Column = 0 }, _cursor with { Column = text.Length }, "\n" + indent);
            _cursor = new(_cursor.Line + 1, indent.Length);
        }
        else
        {
            ReplaceText(_cursor, _cursor with { Column = rest }, "\n" + indent);
            _cursor = new(_cursor.Line + 1, indent.Length);
        }

        _autoIndentLine = indent.Length > 0 ? _cursor.Line : null;
        _preferredColumn = DisplayColumn(_cursor);
    }

    private void Backspace()
    {
        _autoIndentLine = null;
        var text = CurrentLine;
        if (_cursor.Column == 0)
        {
            if (_cursor.Line == 0)
                return;
            var previous = Line(_cursor.Line - 1);
            ReplaceText(new(_cursor.Line - 1, previous.Length), _cursor, "");
            _cursor = new(_cursor.Line - 1, previous.Length);
        }
        else
        {
            var start = VimText.PreviousGrapheme(text, _cursor.Column);
            if (Options.ExpandTab && text[start] == ' ')
            {
                // Like 'softtabstop': spaces back to the previous indent stop go together.
                var display = DisplayColumn(_cursor);
                var stop = (display - 1) / Options.ShiftWidth * Options.ShiftWidth;
                var column = _cursor.Column;
                while (column > 0 && text[column - 1] == ' ' && display > stop)
                {
                    column--;
                    display--;
                }

                start = column;
            }

            ReplaceText(_cursor with { Column = start }, _cursor, "");
            _cursor = _cursor with { Column = start };
        }

        _preferredColumn = DisplayColumn(_cursor);
    }

    private void DeleteForward()
    {
        var text = CurrentLine;
        if (_cursor.Column < text.Length)
            ReplaceText(_cursor, _cursor with { Column = VimText.NextGrapheme(text, _cursor.Column) }, "");
        else if (_cursor.Line < LastLine)
            ReplaceText(_cursor, new(_cursor.Line + 1, 0), "");
    }

    /// <summary>Ctrl+W and Ctrl+U: delete the word or the text before the cursor, stopping once at the insert start.</summary>
    private void DeleteBefore(bool word)
    {
        _autoIndentLine = null;
        var text = CurrentLine;
        if (_cursor.Column == 0)
        {
            Backspace();
            return;
        }

        int start;
        if (word)
        {
            start = _cursor.Column;
            while (start > 0 && text[start - 1] is ' ' or '\t')
                start--;
            if (start > 0)
            {
                var keyword = VimText.IsKeyword(text, VimText.PreviousGrapheme(text, start));
                while (start > 0)
                {
                    var previous = VimText.PreviousGrapheme(text, start);
                    if (VimText.IsBlank(text, previous) || VimText.IsKeyword(text, previous) != keyword)
                        break;
                    start = previous;
                }
            }
        }
        else
        {
            var indent = VimText.FirstNonBlank(text);
            start = _cursor.Column > indent ? indent : 0;
        }

        if (!_stoppedAtInsertStart && _insertStart.Line == _cursor.Line && _insertStart.Column < _cursor.Column
            && start < _insertStart.Column)
        {
            start = _insertStart.Column;
            _stoppedAtInsertStart = true;
        }

        ReplaceText(_cursor with { Column = start }, _cursor, "");
        _cursor = _cursor with { Column = start };
        _preferredColumn = DisplayColumn(_cursor);
    }

    private void LeaveInsert()
    {
        if (_insertCount > 1)
        {
            var tokens = _session.ToList();
            var replaying = _replaying;
            _replaying = true;
            try
            {
                for (var i = 1; i < _insertCount; i++)
                {
                    if (_openLinePrefix.Length > 0)
                    {
                        var end = CurrentLine.Length;
                        ReplaceText(_cursor with { Column = end }, _cursor with { Column = end }, _openLinePrefix);
                        _cursor = new(_cursor.Line + 1, _openLinePrefix.Length - 1);
                    }

                    foreach (var (isText, value) in tokens)
                    {
                        if (isText)
                            InsertRaw(value);
                        else
                            HandleInsertKey(value);
                    }
                }
            }
            finally
            {
                _replaying = replaying;
            }
        }

        if (_autoIndentLine == _cursor.Line && CurrentLine.Trim().Length == 0 && CurrentLine.Length > 0)
        {
            ReplaceText(_cursor with { Column = 0 }, _cursor with { Column = CurrentLine.Length }, "");
            _cursor = _cursor with { Column = 0 };
        }

        _marks['^'] = _cursor;
        Mode = VimMode.Normal;
        if (_cursor.Column > 0)
            _cursor = _cursor with { Column = VimText.PreviousGrapheme(CurrentLine, _cursor.Column) };
        _cursor = Clamp(_cursor, allowEnd: false);
        _preferredColumn = DisplayColumn(_cursor);
        CloseInsertChange();
        _insertCount = 1;
        _openLinePrefix = "";
        _autoIndentLine = null;
        StateChanged?.Invoke();
    }

    // Visual mode ---------------------------------------------------------------------------------------------

    private void EnterVisual(VimMode mode)
    {
        _anchor = _cursor;
        Mode = mode;
        StateChanged?.Invoke();
    }

    private void ExitVisual()
    {
        _lastVisual = (_anchor, _cursor, Mode);
        Mode = VimMode.Normal;
        _cursor = Clamp(_cursor, allowEnd: false);
    }

    private void MoveVisual(Motion motion)
    {
        if (motion.Jump)
            _marks['\''] = _cursor;
        _cursor = Clamp(motion.Target, allowEnd: true);
        if (!motion.KeepColumn)
            _preferredColumn = DisplayColumn(_cursor);
    }

    private (VimPosition Start, VimPosition End, MotionKind Kind) VisualRange()
    {
        var (start, end) = Selection;
        return Mode == VimMode.VisualLine
            ? (new(start.Line, 0), new(end.Line, 0), MotionKind.Linewise)
            : (start, end, MotionKind.Inclusive);
    }

    private Parse ExecuteVisual()
    {
        var index = 0;
        char? register = null;
        if (_keys[0] == "\"")
        {
            if (_keys.Count < 2)
                return Parse.NeedMore;
            if (!IsRegisterName(_keys[1]))
                return Parse.Invalid;
            register = _keys[1][0];
            index = 2;
        }

        if (ParseCount(ref index, out var count, out var hasCount) == Parse.NeedMore)
            return Parse.NeedMore;

        var command = new List<string>(_keys);
        var key = _keys[index];
        switch (key)
        {
            case "<Esc>" or "<C-c>" or "<C-[>":
                ExitVisual();
                return Parse.Done;
            case "v" or "V":
                {
                    var mode = key == "v" ? VimMode.Visual : VimMode.VisualLine;
                    if (Mode == mode)
                        ExitVisual();
                    else
                        Mode = mode;
                    return Parse.Done;
                }

            case "<C-v>" when Options.CtrlVPastes:
                // The replaced text stays out of the registers, so pasting again puts the same text.
                return VisualPut('+', keepRegister: true, count, command);
            case "<C-v>":
                Host.ShowMessage("Visual block mode isn't supported yet.");
                return Parse.Done;
            case "o" or "O":
                (_anchor, _cursor) = (_cursor, _anchor);
                _preferredColumn = DisplayColumn(_cursor);
                return Parse.Done;
            case "d" or "x" or "<Del>":
                return VisualOperator('d', register, linewise: false, count, command);
            case "X" or "D":
                return VisualOperator('d', register, linewise: true, count, command);
            case "y":
                return VisualOperator('y', register, linewise: false, count, command);
            case "Y":
                return VisualOperator('y', register, linewise: true, count, command);
            case "c" or "s":
                return VisualOperator('c', register, linewise: false, count, command);
            case "C" or "S" or "R":
                return VisualOperator('c', register, linewise: true, count, command);
            case ">":
                return VisualOperator('>', register, linewise: true, count, command);
            case "<lt>":
                return VisualOperator('<', register, linewise: true, count, command);
            case "~":
                return VisualOperator('~', register, linewise: false, count, command);
            case "u":
                return VisualOperator('u', register, linewise: false, count, command);
            case "U":
                return VisualOperator('U', register, linewise: false, count, command);
            case "J":
                return VisualJoin(spaces: true, command);
            case "r":
                if (index + 1 >= _keys.Count)
                    return Parse.NeedMore;
                return VisualReplace(_keys[index + 1], command);
            case "p" or "P":
                return VisualPut(register, keepRegister: key == "P", count, command);
            case "i" or "a":
                {
                    if (index + 1 >= _keys.Count)
                        return Parse.NeedMore;

                    // A word object on a selection that already extends forward adds the next words after it.
                    var extending = _keys[index + 1] is "w" or "W" && _cursor > _anchor;
                    var saved = _cursor;
                    if (extending)
                    {
                        var text = CurrentLine;
                        if (_cursor.Column + 1 < text.Length && VimText.NextGrapheme(text, _cursor.Column) < text.Length)
                            _cursor = _cursor with { Column = VimText.NextGrapheme(text, _cursor.Column) };
                        else if (_cursor.Line < LastLine)
                            _cursor = new(_cursor.Line + 1, 0);
                        else
                            return Parse.Done;
                    }

                    var parsed = ParseTextObject(key, _keys[index + 1], count, out var result);
                    if (parsed is not { } textObject)
                    {
                        _cursor = saved;
                        return result == Parse.Invalid ? Parse.Invalid : Parse.Done;
                    }

                    if (extending)
                    {
                        _cursor = textObject.End;
                        _preferredColumn = DisplayColumn(_cursor);
                        return Parse.Done;
                    }
                    if (textObject.Kind == MotionKind.Exclusive && textObject.Start == textObject.End)
                        return Parse.Done;
                    if (_anchor == _cursor || textObject.Start < _anchor)
                        _anchor = textObject.Start;
                    _cursor = textObject.Kind == MotionKind.Linewise
                        ? new(textObject.End.Line, Line(textObject.End.Line).Length == 0 ? 0 : VimText.LastGrapheme(Line(textObject.End.Line)))
                        : textObject.End;
                    if (textObject.Kind == MotionKind.Linewise && Mode == VimMode.Visual)
                        Mode = VimMode.VisualLine;
                    _preferredColumn = DisplayColumn(_cursor);
                    return Parse.Done;
                }

            case "g":
                if (index + 1 >= _keys.Count)
                    return Parse.NeedMore;
                switch (_keys[index + 1])
                {
                    case "~":
                        return VisualOperator('~', register, linewise: false, count, command);
                    case "u":
                        return VisualOperator('u', register, linewise: false, count, command);
                    case "U":
                        return VisualOperator('U', register, linewise: false, count, command);
                    case "q":
                        return VisualOperator('q', register, linewise: true, count, command);
                    case "J":
                        return VisualJoin(spaces: false, command);
                    case "v":
                        if (_lastVisual is { } last)
                        {
                            var current = (_anchor, _cursor, Mode);
                            (_anchor, _cursor, Mode) = (Clamp(last.Anchor, true), Clamp(last.Cursor, true), last.Mode);
                            _lastVisual = current;
                        }

                        return Parse.Done;
                }

                break;
            case "/" or "?":
                BeginSearch(key == "/", count, null, register, command);
                return Parse.Done;
            case ":":
                ExitVisual();
                BeginCommandLine("'<,'>");
                return Parse.Done;
            case "$" or "<End>":
                {
                    // In Visual mode, $ selects through the end of the line.
                    var line = Math.Min(LastLine, _cursor.Line + count - 1);
                    _cursor = new(line, Line(line).Length);
                    _preferredColumn = int.MaxValue;
                    return Parse.Done;
                }
        }

        var motionIndex = index;
        var motion = ParseMotion(ref motionIndex, count, hasCount, op: null, out var parse);
        if (parse != Parse.Done)
            return parse;
        if (motion is { } found)
            MoveVisual(found);
        return Parse.Done;
    }

    private Parse VisualOperator(char op, char? register, bool linewise, int count, List<string> command)
    {
        var (start, end, kind) = VisualRange();
        if (linewise)
        {
            kind = MotionKind.Linewise;
            start = start with { Column = 0 };
        }

        var cursorBefore = _cursor;
        command = RepeatableVisual(command, start, end, kind == MotionKind.Linewise);
        ExitVisual();
        _cursor = cursorBefore;
        if (kind == MotionKind.Inclusive && end.Column >= Line(end.Line).Length && Line(end.Line).Length > 0
            && end.Line == LastLine)
        {
            end = end with { Column = VimText.LastGrapheme(Line(end.Line)) };
        }

        RunOperator(op, start, end, kind, register, count, command, cursorStart: true, shiftLevels: count);
        if (op == 'y')
            MoveTo(kind == MotionKind.Linewise ? new(start.Line, Math.Min(VimPosition.Min(_anchor, cursorBefore).Column, VimText.LastGrapheme(Line(start.Line)))) : start);
        return Parse.Done;
    }

    /// <summary>
    /// Prefixes a Visual command with keys that reselect the same amount of text from the cursor, which is how "."
    /// repeats it: as many lines, and for one line as many characters.
    /// </summary>
    private List<string> RepeatableVisual(List<string> command, VimPosition start, VimPosition end, bool linewise)
    {
        var keys = new List<string> { linewise ? "V" : "v" };
        var lines = end.Line - start.Line;
        if (lines > 0)
        {
            keys.AddRange(Digits(lines));
            keys.Add("j");
        }

        if (!linewise)
        {
            var text = Line(end.Line);
            if (end.Column >= text.Length)
                keys.Add("$");
            else if (lines > 0)
            {
                keys.AddRange(Digits(DisplayColumn(end) + 1));
                keys.Add("|");
            }
            else
            {
                var characters = VimText.GraphemeCount(text[start.Column..VimText.NextGrapheme(text, end.Column)]);
                if (characters > 1)
                {
                    keys.AddRange(Digits(characters - 1));
                    keys.Add("l");
                }
            }
        }

        keys.AddRange(command);
        return keys;

        static IEnumerable<string> Digits(int value) =>
            value.ToString(System.Globalization.CultureInfo.InvariantCulture).Select(c => c.ToString());
    }

    private Parse VisualJoin(bool spaces, List<string> command)
    {
        var (start, end) = Selection;
        command = RepeatableVisual(command, start, end, Mode == VimMode.VisualLine);
        ExitVisual();
        if (!RequireEditable())
            return Parse.Done;
        RecordChange(command);
        using (Buffer.BeginChange(_cursor))
        {
            JoinLines(start.Line, Math.Min(LastLine, Math.Max(end.Line, start.Line + 1)), spaces);
            Buffer.SetChangeCaret(_cursor);
        }

        return Parse.Done;
    }

    private Parse VisualReplace(string key, List<string> command)
    {
        var (start, end, kind) = VisualRange();
        command = RepeatableVisual(command, start, end, kind == MotionKind.Linewise);
        ExitVisual();
        if (!RequireEditable() || CharArgument(key) is not { } c)
            return Parse.Done;

        RecordChange(command);
        using (Buffer.BeginChange(start))
        {
            for (var line = start.Line; line <= end.Line; line++)
            {
                var text = Line(line);
                var from = kind == MotionKind.Linewise || line > start.Line ? 0 : start.Column;
                var to = kind == MotionKind.Linewise || line < end.Line ? text.Length : Math.Min(text.Length, VimText.NextGrapheme(text, end.Column));
                if (to <= from)
                    continue;
                var replaced = new StringBuilder();
                for (var i = 0; i < VimText.GraphemeCount(text[from..to]); i++)
                    replaced.Append(c);
                ReplaceText(new(line, from), new(line, to), replaced.ToString());
            }

            MoveTo(kind == MotionKind.Linewise ? new(start.Line, 0) : start);
            Buffer.SetChangeCaret(_cursor);
        }

        return Parse.Done;
    }

    private Parse VisualPut(char? register, bool keepRegister, int count, List<string> command)
    {
        var (start, end, kind) = VisualRange();
        command = RepeatableVisual(command, start, end, kind == MotionKind.Linewise);
        ExitVisual();
        if (!RequireEditable())
            return Parse.Done;

        RecordChange(command);
        Fetch(register, value =>
        {
            if (value is null)
                return;

            var endExclusive = kind == MotionKind.Linewise ? end : InclusiveEnd(end);
            var deleted = RegisterValue(start, endExclusive, kind);
            using (Buffer.BeginChange(_cursor))
            {
                var body = value.Kind == VimRegisterKind.Linewise
                    ? string.Join('\n', Enumerable.Repeat(value.Text.EndsWith('\n') ? value.Text[..^1] : value.Text, count))
                    : string.Concat(Enumerable.Repeat(value.Text, count));
                if (kind == MotionKind.Linewise)
                {
                    ReplaceText(new(start.Line, 0), new(end.Line, Line(end.Line).Length), body);
                    MoveTo(new(start.Line, VimText.FirstNonBlank(Line(start.Line))));
                }
                else if (value.Kind == VimRegisterKind.Linewise)
                {
                    ReplaceText(start, endExclusive, "\n" + body + "\n");
                    MoveTo(new(start.Line + 1, VimText.FirstNonBlank(Line(start.Line + 1))));
                }
                else
                {
                    ReplaceText(start, endExclusive, body);
                    var lines = body.Split('\n');
                    MoveTo(lines.Length > 1 ? start
                        : start with { Column = Math.Max(start.Column, start.Column + body.Length - 1) });
                }

                Buffer.SetChangeCaret(_cursor);
            }

            if (!keepRegister)
                Store(null, deleted, delete: true);
        });
        return Parse.Done;
    }
}
