using System.Text;

namespace CopilotWorkspaces.Core.Editing;

public sealed partial class VimEngine
{
    /// <summary>The keys of the last change, and the insert-mode input typed as part of it, for <c>.</c>.</summary>
    private (List<string> Keys, List<(bool IsText, string Value)> Inserted)? _lastChange;

    private (VimPosition Anchor, VimPosition Cursor, VimMode Mode)? _lastVisual;

    private static bool IsDigit(string key, bool allowZero) => key.Length == 1 && char.IsAsciiDigit(key[0]) && (allowZero || key[0] != '0');

    private Parse ParseCount(ref int index, out int count, out bool hasCount)
    {
        count = 0;
        hasCount = false;
        while (index < _keys.Count && IsDigit(_keys[index], allowZero: hasCount))
        {
            count = Math.Min(count * 10 + (_keys[index][0] - '0'), 99_999);
            hasCount = true;
            index++;
        }

        if (!hasCount)
            count = 1;
        return index >= _keys.Count ? Parse.NeedMore : Parse.Done;
    }

    private Parse ExecuteNormal()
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
        if (OperatorAt(index, out var opLength) is { } op)
        {
            if (index + opLength >= _keys.Count)
                return Parse.NeedMore;
            return ExecuteOperator(op, index + opLength, register, count, hasCount, command);
        }

        var single = ExecuteCommand(key, index, register, count, hasCount, command);
        if (single != Parse.Invalid)
            return single;

        var motionIndex = index;
        var motion = ParseMotion(ref motionIndex, count, hasCount, op: null, out var result);
        if (result == Parse.NeedMore)
            return Parse.NeedMore;
        if (result == Parse.Invalid)
            return Parse.Invalid;
        if (motion is { } found)
            ApplyMotion(found);
        return Parse.Done;
    }

    /// <summary>The operator starting at <paramref name="index"/>, if any, and how many keys it takes.</summary>
    private char? OperatorAt(int index, out int length)
    {
        length = 1;
        switch (_keys[index])
        {
            case "d":
                return 'd';
            case "c":
                return 'c';
            case "y":
                return 'y';
            case ">":
                return '>';
            case "<lt>":
                return '<';
            case "g" when index + 1 < _keys.Count:
                length = 2;
                return _keys[index + 1] switch
                {
                    "~" => '~',
                    "u" => 'u',
                    "U" => 'U',
                    "q" => 'q',
                    _ => null,
                };
            default:
                return null;
        }
    }

    private static string OperatorKey(char op) => op switch
    {
        '<' => "<lt>",
        '~' => "~",
        'u' => "u",
        'U' => "U",
        'q' => "q",
        _ => op.ToString(),
    };

    private Parse ExecuteOperator(char op, int index, char? register, int count, bool hasCount, List<string> command)
    {
        if (ParseCount(ref index, out var count2, out var hasCount2) == Parse.NeedMore)
            return Parse.NeedMore;
        var total = count * count2;
        var anyCount = hasCount || hasCount2;

        // A doubled operator (dd, d2d, >>, gUU, gUgU) works on lines.
        var doubled = _keys[index] == OperatorKey(op)
            || (op is '~' or 'u' or 'U' or 'q' && _keys[index] == "g" && index + 1 < _keys.Count && _keys[index + 1] == OperatorKey(op));
        if (op is '~' or 'u' or 'U' or 'q' && _keys[index] == "g" && index + 1 >= _keys.Count)
            return Parse.NeedMore;

        if (doubled)
        {
            var last = _cursor.Line + total - 1;
            if (last > LastLine)
                return Parse.Invalid;
            RunOperator(op, _cursor, new(last, 0), MotionKind.Linewise, register, total, command);
            return Parse.Done;
        }

        if (_keys[index] is "i" or "a")
        {
            if (index + 1 >= _keys.Count)
                return Parse.NeedMore;
            if (ParseTextObject(_keys[index], _keys[index + 1], total, out var objectResult) is not { } textObject)
                return objectResult == Parse.Invalid ? Parse.Invalid : Parse.Done;
            if (textObject.Kind == MotionKind.Exclusive && textObject.Start == textObject.End)
            {
                // An empty object, like "ci(" on "()", changes nothing but can still insert.
                if (op == 'c' && RequireEditable())
                {
                    _cursor = textObject.Start;
                    BeginInsert(command, textObject.Start, 1);
                }

                return Parse.Done;
            }

            RunOperator(op, textObject.Start, textObject.End, textObject.Kind, register, total, command);
            return Parse.Done;
        }

        if (_keys[index] is "/" or "?")
        {
            BeginSearch(_keys[index] == "/", total, op, register, command);
            return Parse.Done;
        }

        var motion = ParseMotion(ref index, total, anyCount, op, out var result);
        if (result != Parse.Done)
            return result;
        if (motion is { } found)
            RunMotionOrOperator(found, op, register, total, command);
        return Parse.Done;
    }

    private void RunMotionOrOperator(Motion motion, char? op, char? register, int count, List<string> command)
    {
        if (op is not { } operation)
        {
            if (IsVisual)
                MoveVisual(motion);
            else
                ApplyMotion(motion);
            return;
        }

        var start = VimPosition.Min(_cursor, motion.Target);
        var end = VimPosition.Max(_cursor, motion.Target);
        var kind = motion.Kind;
        var adjusted = false;

        // Vim's exclusive adjustment: an exclusive motion that ends in column 0 of a later line stops at the end of the
        // line before, and works on whole lines when it also starts in the indent.
        if (kind == MotionKind.Exclusive && end.Column == 0 && end.Line > start.Line && !motion.NoAdjust)
        {
            end = new(end.Line - 1, 0);
            adjusted = true;
            if (start.Column <= VimText.FirstNonBlank(Line(start.Line)))
            {
                kind = MotionKind.Linewise;
            }
            else
            {
                var text = Line(end.Line);
                end = end with { Column = text.Length == 0 ? 0 : VimText.LastGrapheme(text) };
                kind = text.Length == 0 ? MotionKind.Exclusive : MotionKind.Inclusive;
            }
        }

        if (motion.Jump)
            _marks['\''] = _cursor;
        RunOperator(operation, start, end, kind, register, count, command, cursorStart: motion.Target < _cursor, endAdjusted: adjusted);
    }

    private void ApplyMotion(Motion motion)
    {
        if (motion.Jump)
            _marks['\''] = _cursor;
        MoveTo(motion.Target, keepPreferred: motion.KeepColumn);
        if (motion.KeepColumn && motion.Kind == MotionKind.Inclusive && motion.Target.Column >= VimText.LastGrapheme(CurrentLine))
            _preferredColumn = int.MaxValue;
    }

    /// <summary>Runs one of the commands that isn't an operator or motion.</summary>
    private Parse ExecuteCommand(string key, int index, char? register, int count, bool hasCount, List<string> command)
    {
        switch (key)
        {
            case "<Esc>":
                if (SearchHighlight is null)
                    return Parse.Invalid;
                ClearSearchHighlight();
                return Parse.Done;
            case "x" or "<Del>":
                return Delete("l", register, count, command);
            case "X":
                return Delete("h", register, count, command);
            case "D":
                return Delete("$", register, count, command);
            case "C":
                return Rerun(command, index, "c$");
            case "s":
                return Rerun(command, index, "cl");
            case "S":
                return Rerun(command, index, "cc");
            case "Y":
                return Rerun(command, index, "y$");
            case "i" or "<Insert>":
                return StartInsert(command, _cursor, count);
            case "a":
                return StartInsert(command, CurrentLine.Length == 0 ? _cursor : _cursor with { Column = VimText.NextGrapheme(CurrentLine, _cursor.Column) }, count);
            case "I":
                return StartInsert(command, _cursor with { Column = VimText.FirstNonBlank(CurrentLine) }, count);
            case "A":
                return StartInsert(command, _cursor with { Column = CurrentLine.Length }, count);
            case "o" or "O":
                return OpenLine(key == "o", count, command);
            case "p" or "P":
                return Put(register, count, after: key == "p", moveAfter: false, command);
            case "J":
                return Join(Math.Max(2, count), spaces: true, command);
            case "~":
                return ToggleCase(count, command);
            case "r":
                if (index + 1 >= _keys.Count)
                    return Parse.NeedMore;
                return ReplaceChars(_keys[index + 1], count, command);
            case "u":
                return Undo(count, redo: false);
            case "<C-r>":
                return Undo(count, redo: true);
            case ".":
                return Repeat(hasCount ? count : null);
            case "v" or "V":
                EnterVisual(key == "v" ? VimMode.Visual : VimMode.VisualLine);
                return Parse.Done;
            case "<C-v>" when Options.CtrlVPastes:
                return Put('+', count, after: false, moveAfter: false, command);
            case "<C-v>":
                Host.ShowMessage("Visual block mode isn't supported yet.");
                return Parse.Done;
            case "/" or "?":
                BeginSearch(key == "/", count, null, register, command);
                return Parse.Done;
            case ":":
            case ";" when Options.SemicolonOpensCommandLine:
                BeginCommandLine(hasCount ? count == 1 ? "." : $".,.+{count - 1}" : "");
                return Parse.Done;
            case "&":
                ExecuteCommandLine("s");
                return Parse.Done;
            case "m":
                if (index + 1 >= _keys.Count)
                    return Parse.NeedMore;
                if (_keys[index + 1] is not [var name] || !char.IsAsciiLetter(name))
                    return Parse.Invalid;
                _marks[name] = _cursor;
                return Parse.Done;
            case "<C-d>" or "<C-u>" or "<C-f>" or "<C-b>":
                return ScrollPage(key);
            case "<C-e>" or "<C-y>":
                Host.Scroll(key == "<C-e>" ? count : -count);
                return Parse.Done;
            case "z":
                if (index + 1 >= _keys.Count)
                    return Parse.NeedMore;
                switch (_keys[index + 1])
                {
                    case "t" or "<CR>":
                        Host.ScrollTo(_cursor.Line, VimScrollAnchor.Top);
                        break;
                    case "z" or ".":
                        Host.ScrollTo(_cursor.Line, VimScrollAnchor.Middle);
                        break;
                    case "b" or "-":
                        Host.ScrollTo(_cursor.Line, VimScrollAnchor.Bottom);
                        break;
                    default:
                        return Parse.Invalid;
                }

                if (_keys[index + 1] is "<CR>" or "." or "-")
                    MoveTo(_cursor with { Column = VimText.FirstNonBlank(CurrentLine) });
                return Parse.Done;
            case "g":
                if (index + 1 >= _keys.Count)
                    return Parse.NeedMore;
                switch (_keys[index + 1])
                {
                    case "J":
                        return Join(Math.Max(2, count), spaces: false, command);
                    case "p" or "P":
                        return Put(register, count, after: _keys[index + 1] == "p", moveAfter: true, command);
                    case "v":
                        if (_lastVisual is not { } last)
                            return Parse.Done;
                        _anchor = Clamp(last.Anchor, true);
                        Mode = last.Mode;
                        MoveTo(last.Cursor);
                        return Parse.Done;
                    case "I":
                        return StartInsert(command, _cursor with { Column = 0 }, count);
                    case "i":
                        return StartInsert(command, _marks.TryGetValue('^', out var mark) ? Clamp(mark, true) : _cursor, count);
                    default:
                        return Parse.Invalid;
                }
        }

        return Parse.Invalid;
    }

    /// <summary>Runs <paramref name="replacement"/> in place of the command at <paramref name="index"/>, so "C" acts as "c$".</summary>
    private Parse Rerun(List<string> command, int index, string replacement)
    {
        var keys = _keys.Take(index).Concat(replacement.Select(c => c.ToString())).ToList();
        _keys.Clear();
        _keys.AddRange(keys);
        var result = ExecuteNormal();
        return result == Parse.NeedMore ? Parse.Invalid : result;
    }

    private Parse Delete(string motion, char? register, int count, List<string> command)
    {
        var keys = new List<string>();
        if (register is { } name)
            keys.AddRange(["\"", name.ToString()]);
        keys.AddRange(count.ToString(System.Globalization.CultureInfo.InvariantCulture).Select(c => c.ToString()));
        keys.Add("d");
        keys.Add(motion);
        _keys.Clear();
        _keys.AddRange(keys);
        var result = ExecuteNormal();
        return result == Parse.NeedMore ? Parse.Invalid : Parse.Done;
    }

    // Operators -----------------------------------------------------------------------------------------------

    private void RunOperator(char op, VimPosition start, VimPosition end, MotionKind kind, char? register, int count,
        List<string> command, bool cursorStart = true, int shiftLevels = 1, bool endAdjusted = false)
    {
        if (op != 'y' && !RequireEditable())
            return;

        // Linewise deletes keep the cursor column ('nostartofline') unless Vim adjusted the motion's end.
        var toFirstNonBlank = endAdjusted;

        // "d" on a characterwise range across lines that's only blank outside it deletes whole lines.
        if (op == 'd' && kind != MotionKind.Linewise && start.Line != end.Line
            && start.Column <= VimText.FirstNonBlank(Line(start.Line))
            && (kind == MotionKind.Inclusive ? VimText.NextGrapheme(Line(end.Line), end.Column) : end.Column) >= Line(end.Line).TrimEnd().Length)
        {
            kind = MotionKind.Linewise;
            toFirstNonBlank = true;
        }

        var endExclusive = kind switch
        {
            MotionKind.Inclusive => InclusiveEnd(end),
            MotionKind.Exclusive => end,
            _ => end,
        };

        switch (op)
        {
            case 'y':
                {
                    var value = RegisterValue(start, endExclusive, kind);
                    Store(register, value, delete: false);
                    if (kind != MotionKind.Linewise)
                        MoveTo(start);
                    else if (start.Line != _cursor.Line)
                        MoveTo(new(start.Line, ColumnForDisplay(start.Line, _preferredColumn)), keepPreferred: true);
                    return;
                }

            case 'd' or 'c':
                {
                    var value = RegisterValue(start, endExclusive, kind);
                    Store(register, value, delete: true);
                    RecordChange(command);
                    var before = _cursor;
                    if (op == 'c')
                    {
                        var change = Buffer.BeginChange(before);
                        if (kind == MotionKind.Linewise)
                        {
                            var indent = Line(start.Line)[..VimText.FirstNonBlank(Line(start.Line))];
                            ReplaceText(new(start.Line, 0), new(end.Line, Line(end.Line).Length), indent);
                            _cursor = new(start.Line, indent.Length);
                        }
                        else
                        {
                            ReplaceText(start, endExclusive, "");
                            _cursor = start;
                        }

                        EnterInsertMode(change, 1);
                        return;
                    }

                    using (Buffer.BeginChange(before))
                    {
                        if (kind == MotionKind.Linewise)
                        {
                            DeleteLines(start.Line, end.Line);
                            var line = Math.Min(start.Line, LastLine);
                            if (toFirstNonBlank)
                                MoveTo(new(line, VimText.FirstNonBlank(Line(line))));
                            else
                                MoveTo(new(line, ColumnForDisplay(line, _preferredColumn)), keepPreferred: true);
                        }
                        else
                        {
                            ReplaceText(start, endExclusive, "");
                            MoveTo(start);
                        }

                        Buffer.SetChangeCaret(_cursor);
                    }

                    return;
                }

            case '>' or '<':
                RecordChange(command);
                using (Buffer.BeginChange(_cursor))
                {
                    for (var line = start.Line; line <= end.Line; line++)
                        Shift(line, op == '>' ? shiftLevels : -shiftLevels);
                    MoveTo(new(start.Line, ColumnForDisplay(start.Line, _preferredColumn)), keepPreferred: true);
                    Buffer.SetChangeCaret(_cursor);
                }

                return;

            case 'q':
                RecordChange(command);
                // Vim leaves the cursor on the last line it formatted.
                MoveTo(new(end.Line, VimText.FirstNonBlank(Line(end.Line))));
                if (!Host.FormatLines(start.Line, end.Line))
                    Host.ShowMessage("Nothing formats this text.");
                return;

            case '~' or 'u' or 'U':
                RecordChange(command);
                using (Buffer.BeginChange(_cursor))
                {
                    var from = kind == MotionKind.Linewise ? new VimPosition(start.Line, 0) : start;
                    var to = kind == MotionKind.Linewise ? new VimPosition(end.Line, Line(end.Line).Length) : endExclusive;
                    var text = GetText(from, to);
                    var changed = op switch
                    {
                        'u' => text.ToLowerInvariant(),
                        'U' => text.ToUpperInvariant(),
                        _ => ToggleCaseText(text),
                    };
                    if (changed != text)
                        ReplaceText(from, to, changed);
                    MoveTo(kind == MotionKind.Linewise ? new(start.Line, cursorStart ? _cursor.Column : start.Column) : start);
                    Buffer.SetChangeCaret(_cursor);
                }

                return;
        }
    }

    private VimPosition InclusiveEnd(VimPosition end)
    {
        var text = Line(end.Line);
        if (end.Column < text.Length)
            return end with { Column = VimText.NextGrapheme(text, end.Column) };
        return end.Line < LastLine ? new(end.Line + 1, 0) : end with { Column = text.Length };
    }

    private VimRegister RegisterValue(VimPosition start, VimPosition endExclusive, MotionKind kind)
    {
        if (kind != MotionKind.Linewise)
            return new(GetText(start, endExclusive), VimRegisterKind.Characterwise);

        var end = endExclusive.Line;
        var builder = new StringBuilder();
        for (var line = start.Line; line <= end; line++)
            builder.Append(Line(line)).Append('\n');
        return new(builder.ToString(), VimRegisterKind.Linewise);
    }

    private string GetText(VimPosition start, VimPosition end)
    {
        if (start.Line == end.Line)
            return Line(start.Line)[start.Column..Math.Max(start.Column, end.Column)];

        var builder = new StringBuilder(Line(start.Line)[start.Column..]);
        for (var line = start.Line + 1; line < end.Line; line++)
            builder.Append('\n').Append(Line(line));
        builder.Append('\n').Append(Line(end.Line)[..end.Column]);
        return builder.ToString();
    }

    private void DeleteLines(int first, int last)
    {
        if (last < LastLine)
            ReplaceText(new(first, 0), new(last + 1, 0), "");
        else if (first > 0)
            ReplaceText(new(first - 1, Line(first - 1).Length), new(last, Line(last).Length), "");
        else
            ReplaceText(new(0, 0), new(last, Line(last).Length), "");
    }

    private void Shift(int line, int levels)
    {
        var text = Line(line);
        if (text.Length == 0 && levels > 0)
            return;

        var indentEnd = VimText.FirstNonBlank(text);
        var width = 0;
        foreach (var c in text.AsSpan(0, indentEnd))
            width = c == '\t' ? (width / Options.TabStop + 1) * Options.TabStop : width + 1;

        var target = Math.Max(0, width + levels * Options.ShiftWidth);
        var indent = Options.ExpandTab ? new string(' ', target)
            : new string('\t', target / Options.TabStop) + new string(' ', target % Options.TabStop);
        if (indent != text[..indentEnd])
            ReplaceText(new(line, 0), new(line, indentEnd), indent);
    }

    private static string ToggleCaseText(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
            builder.Append(char.IsUpper(c) ? char.ToLowerInvariant(c) : char.IsLower(c) ? char.ToUpperInvariant(c) : c);
        return builder.ToString();
    }

    // Simple changes ------------------------------------------------------------------------------------------

    private void RecordChange(List<string> command)
    {
        if (_replaying)
            return;
        _lastChange = (command, []);
    }

    private Parse ToggleCase(int count, List<string> command)
    {
        if (!RequireEditable())
            return Parse.Done;
        var text = CurrentLine;
        if (text.Length == 0)
            return Parse.Done;

        RecordChange(command);
        var end = _cursor.Column;
        for (var i = 0; i < count && end < text.Length; i++)
            end = VimText.NextGrapheme(text, end);
        using (Buffer.BeginChange(_cursor))
        {
            var part = text[_cursor.Column..end];
            var toggled = ToggleCaseText(part);
            if (toggled != part)
                ReplaceText(_cursor, _cursor with { Column = end }, toggled);
            MoveTo(_cursor with { Column = Math.Min(end, VimText.LastGrapheme(CurrentLine)) });
            Buffer.SetChangeCaret(_cursor);
        }

        return Parse.Done;
    }

    private Parse ReplaceChars(string key, int count, List<string> command)
    {
        if (!RequireEditable())
            return Parse.Done;
        var text = CurrentLine;
        var end = _cursor.Column;
        for (var i = 0; i < count; i++)
        {
            if (end >= text.Length)
                return Parse.Invalid;
            end = VimText.NextGrapheme(text, end);
        }

        string replacement;
        if (key == "<CR>")
        {
            replacement = "\n";
        }
        else if (CharArgument(key) is { } c)
        {
            replacement = new string(c, count);
        }
        else if (key.Length > 1 && !key.StartsWith('<'))
        {
            replacement = string.Concat(Enumerable.Repeat(key, count));
        }
        else
        {
            return Parse.Invalid;
        }

        RecordChange(command);
        using (Buffer.BeginChange(_cursor))
        {
            ReplaceText(_cursor, _cursor with { Column = end }, replacement);
            if (key == "<CR>")
                MoveTo(new(_cursor.Line + 1, 0));
            else
                MoveTo(_cursor with { Column = VimText.PreviousGrapheme(CurrentLine, _cursor.Column + replacement.Length) });
            Buffer.SetChangeCaret(_cursor);
        }

        return Parse.Done;
    }

    private Parse Join(int count, bool spaces, List<string> command)
    {
        if (!RequireEditable())
            return Parse.Done;
        if (_cursor.Line >= LastLine)
            return Parse.Invalid;

        RecordChange(command);
        using (Buffer.BeginChange(_cursor))
        {
            JoinLines(_cursor.Line, Math.Min(LastLine, _cursor.Line + count - 1), spaces);
            Buffer.SetChangeCaret(_cursor);
        }

        return Parse.Done;
    }

    /// <summary>Joins lines like J (or gJ without <paramref name="spaces"/>), leaving the cursor where the last join happened.</summary>
    private void JoinLines(int first, int last, bool spaces)
    {
        var column = 0;
        for (var i = first; i < last; i++)
        {
            var current = Line(first);
            var next = Line(first + 1);
            var trimmed = spaces ? next.TrimStart(' ', '\t') : next;
            var separator = spaces && trimmed.Length > 0 && current.Length > 0 && !current.EndsWith(' ')
                && !current.EndsWith('\t') && !trimmed.StartsWith(')') ? " " : "";
            column = current.Length;
            ReplaceText(new(first, current.Length), new(first + 1, next.Length - trimmed.Length), separator);
        }

        MoveTo(new(first, column));
    }
    private Parse Undo(int count, bool redo)
    {
        if (!RequireEditable())
            return Parse.Done;
        if (_batchDepth > 0)
        {
            Host.ShowMessage("Undo isn't available inside :global or :normal.");
            return Parse.Done;
        }

        VimPosition? caret = null;
        var applied = 0;
        for (var i = 0; i < count; i++)
        {
            VimPosition? result;
            if (!(redo ? Buffer.Redo(out result) : Buffer.Undo(out result)))
                break;
            applied++;
            caret = result ?? caret;
        }

        if (applied == 0)
            Host.ShowMessage(redo ? "Already at newest change." : "Already at oldest change.");
        // An edit made outside the engine has no caret to restore; the old cursor may no longer exist.
        MoveTo(caret ?? _cursor);
        return Parse.Done;
    }

    private Parse Repeat(int? count)
    {
        if (_lastChange is not { } change)
            return Parse.Done;

        var keys = change.Keys;
        // Repeating a put from a numbered register uses the next one, so "1p... walks back through deletes.
        if (keys is ["\"", [>= '1' and <= '8'] digit, ..])
        {
            keys = ["\"", ((char)(digit[0] + 1)).ToString(), .. keys.Skip(2)];
            _lastChange = (keys, change.Inserted);
        }

        if (count is { } newCount && keys is not ["v" or "V", ..])
        {
            // A count given to "." replaces the original one.
            var index = 0;
            var prefix = new List<string>();
            if (keys.Count > 1 && keys[0] == "\"")
            {
                prefix.AddRange(keys.Take(2));
                index = 2;
            }

            while (index < keys.Count && IsDigit(keys[index], allowZero: index > prefix.Count))
                index++;
            keys = [.. prefix, .. newCount.ToString(System.Globalization.CultureInfo.InvariantCulture).Select(c => c.ToString()), .. keys.Skip(index)];
        }

        _replaying = true;
        try
        {
            _keys.Clear();
            foreach (var key in keys)
                Handle(key);
            if (Mode is VimMode.Insert or VimMode.Replace)
            {
                foreach (var (isText, value) in change.Inserted)
                {
                    if (isText)
                        InsertText(value);
                    else
                        HandleInsertKey(value);
                }

                HandleInsertKey("<Esc>");
            }
        }
        finally
        {
            _replaying = false;
        }

        _keys.Clear();
        return Parse.Done;
    }

    private Parse ScrollPage(string key)
    {
        var (first, last) = Host.VisibleLines;
        last = Math.Min(last, LastLine);
        var height = Math.Max(1, last - Math.Max(0, first) + 1);
        var amount = key is "<C-d>" or "<C-u>" ? Math.Max(1, height / 2) : Math.Max(1, height - 2);
        var direction = key is "<C-d>" or "<C-f>" ? 1 : -1;
        Host.Scroll(direction * amount);
        var line = Math.Clamp(_cursor.Line + direction * amount, 0, LastLine);
        MoveTo(new(line, ColumnForDisplay(line, _preferredColumn)), keepPreferred: true);
        return Parse.Done;
    }

    // Puts ----------------------------------------------------------------------------------------------------

    private Parse Put(char? register, int count, bool after, bool moveAfter, List<string> command)
    {
        if (!RequireEditable())
            return Parse.Done;

        RecordChange(command);
        Fetch(register, value =>
        {
            if (value is null || value.Text.Length == 0)
            {
                Host.ShowMessage($"Register {register ?? '"'} is empty.");
                return;
            }

            using (Buffer.BeginChange(_cursor))
            {
                PutValue(value, count, after, moveAfter);
                Buffer.SetChangeCaret(_cursor);
            }
        });
        return Parse.Done;
    }

    private void PutValue(VimRegister value, int count, bool after, bool moveAfter)
    {
        var text = value.Text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (value.Kind == VimRegisterKind.Linewise)
        {
            var body = text.EndsWith('\n') ? text[..^1] : text;
            var repeated = string.Join('\n', Enumerable.Repeat(body, count));
            var lineCount = repeated.Count(c => c == '\n') + 1;
            int first;
            if (after)
            {
                first = _cursor.Line + 1;
                ReplaceText(new(_cursor.Line, Line(_cursor.Line).Length), new(_cursor.Line, Line(_cursor.Line).Length), "\n" + repeated);
            }
            else
            {
                first = _cursor.Line;
                ReplaceText(new(_cursor.Line, 0), new(_cursor.Line, 0), repeated + "\n");
            }

            if (moveAfter)
                MoveTo(new(Math.Min(LastLine, first + lineCount), 0));
            else
                MoveTo(new(first, VimText.FirstNonBlank(Line(first))));
            return;
        }

        var inserted = string.Concat(Enumerable.Repeat(text, count));
        var line = CurrentLine;
        var at = after && line.Length > 0 ? _cursor with { Column = VimText.NextGrapheme(line, _cursor.Column) } : _cursor;
        ReplaceText(at, at, inserted);
        var lines = inserted.Split('\n');
        var end = lines.Length == 1 ? at with { Column = at.Column + inserted.Length }
            : new VimPosition(at.Line + lines.Length - 1, lines[^1].Length);
        if (moveAfter)
        {
            _cursor = Clamp(end, allowEnd: true);
            if (lines.Length > 1 || end.Column < Line(end.Line).Length)
                MoveTo(end);
            else
                _cursor = end;
        }
        else if (lines.Length > 1)
        {
            MoveTo(at);
        }
        else
        {
            MoveTo(end with { Column = VimText.PreviousGrapheme(Line(end.Line), end.Column) });
        }
    }
}
