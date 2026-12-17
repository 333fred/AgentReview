namespace CopilotWorkspaces.Core.Editing;

public sealed partial class VimEngine
{
    private enum MotionKind
    {
        Exclusive,
        Inclusive,
        Linewise,
    }

    private readonly record struct Motion(VimPosition Target, MotionKind Kind, bool Jump = false, bool KeepColumn = false,
        bool NoAdjust = false);

    private (char Char, char Kind)? _lastFind;

    /// <summary>
    /// Parses a motion at <paramref name="index"/>. Returns the motion, or null with <paramref name="result"/> set to
    /// <see cref="Parse.NeedMore"/> or <see cref="Parse.Invalid"/>.
    /// </summary>
    private Motion? ParseMotion(ref int index, int count, bool hasCount, char? op, out Parse result)
    {
        result = Parse.Done;
        var key = _keys[index++];
        var pending = op is not null;
        switch (key)
        {
            case "h" or "<Left>" or "<BS>":
                return Horizontal(-count, wrap: key == "<BS>", pending);
            case "l" or "<Right>" or "<Space>":
                return Horizontal(count, wrap: key == "<Space>", pending);
            case "j" or "<Down>" or "<C-n>" or "<C-j>":
                return Vertical(count);
            case "k" or "<Up>" or "<C-p>":
                return Vertical(-count);
            case "+" or "<CR>" or "<C-m>":
                return LineStart(_cursor.Line + count);
            case "-":
                return LineStart(_cursor.Line - count);
            case "_":
                return LineStart(_cursor.Line + count - 1);
            case "0" or "<Home>":
                return new Motion(_cursor with { Column = 0 }, MotionKind.Exclusive);
            case "^":
                return new Motion(_cursor with { Column = VimText.FirstNonBlank(CurrentLine) }, MotionKind.Exclusive);
            case "$" or "<End>":
                {
                    var line = Math.Min(LastLine, _cursor.Line + count - 1);
                    if (_cursor.Line + count - 1 > LastLine)
                        return null;
                    var text = Line(line);
                    // With an operator, $ reaches the end of the last line without taking its line break.
                    return pending
                        ? new Motion(new(line, text.Length), MotionKind.Exclusive, KeepColumn: true)
                        : new Motion(new(line, VimText.LastGrapheme(text)), MotionKind.Inclusive, KeepColumn: true);
                }
            case "|":
                return new Motion(_cursor with { Column = ColumnForDisplay(_cursor.Line, count - 1) }, MotionKind.Exclusive);
            case "w" or "W":
                return WordForward(count, key == "W", op);
            case "b" or "B":
                return WordBackward(count, key == "B");
            case "e" or "E":
                return WordEnd(count, key == "E", stop: false);
            case "G":
                return LineJump(hasCount ? count - 1 : LastLine);
            case "f" or "F" or "t" or "T":
                if (index >= _keys.Count)
                {
                    result = Parse.NeedMore;
                    return null;
                }

                if (CharArgument(_keys[index++]) is not { } target)
                {
                    result = Parse.Invalid;
                    return null;
                }

                _lastFind = (target, key[0]);
                return Find(target, key[0], count, pending);
            case ";" or ",":
                if (_lastFind is not { } last)
                    return null;
                var kind = key == ";" ? last.Kind : char.IsUpper(last.Kind) ? char.ToLowerInvariant(last.Kind) : char.ToUpperInvariant(last.Kind);
                return Find(last.Char, kind, count, pending, repeat: true);
            case "%":
                return hasCount ? LineJump((count * LastLine + 99) / 100) : MatchPair();
            case "}":
                return Paragraph(count, forward: true);
            case "{":
                return Paragraph(count, forward: false);
            case "H":
                return LineStartJump(Math.Min(Host.VisibleLines.Last, Math.Max(0, Host.VisibleLines.First) + count - 1));
            case "L":
                return LineStartJump(Math.Max(Host.VisibleLines.First, Math.Min(LastLine, Host.VisibleLines.Last) - count + 1));
            case "M":
                {
                    var (first, bottom) = Host.VisibleLines;
                    bottom = Math.Min(LastLine, bottom);
                    return LineStartJump(Math.Max(0, first) + (bottom - Math.Max(0, first)) / 2);
                }
            case "n" or "N":
                return SearchAgain(key == "N", count);
            case "*" or "#":
                return SearchWord(forward: key == "*", whole: true, count);
            case "'" or "`":
                if (index >= _keys.Count)
                {
                    result = Parse.NeedMore;
                    return null;
                }

                return MarkMotion(_keys[index++], linewise: key == "'");
            case "[" or "]":
                if (index >= _keys.Count)
                {
                    result = Parse.NeedMore;
                    return null;
                }

                return UnmatchedBracket(_keys[index++], forward: key == "]", count);
            case "g":
                if (index >= _keys.Count)
                {
                    result = Parse.NeedMore;
                    return null;
                }

                switch (_keys[index++])
                {
                    case "g":
                        return LineJump(hasCount ? count - 1 : 0);
                    case "e":
                        return WordEndBackward(count, bigWord: false);
                    case "E":
                        return WordEndBackward(count, bigWord: true);
                    case "_":
                        {
                            var line = _cursor.Line + count - 1;
                            if (line > LastLine)
                                return null;
                            var text = Line(line);
                            var column = text.Length;
                            while (column > 0 && text[column - 1] is ' ' or '\t')
                                column--;
                            return new Motion(new(line, Math.Max(0, VimText.PreviousGrapheme(text, column))), MotionKind.Inclusive);
                        }
                    case "j" or "<Down>":
                        return DisplayVertical(count);
                    case "k" or "<Up>":
                        return DisplayVertical(-count);
                    case "0" or "<Home>":
                        return new Motion(_cursor with { Column = 0 }, MotionKind.Exclusive);
                    case "$" or "<End>":
                        return new Motion(_cursor with { Column = VimText.LastGrapheme(CurrentLine) }, MotionKind.Inclusive);
                    case "*":
                        return SearchWord(forward: true, whole: false, count);
                    case "#":
                        return SearchWord(forward: false, whole: false, count);
                    default:
                        index--;
                        result = Parse.Invalid;
                        return null;
                }
        }

        index--;
        result = Parse.Invalid;
        return null;
    }

    private static char? CharArgument(string key) => key switch
    {
        "<Space>" => ' ',
        "<lt>" => '<',
        "<Tab>" => '\t',
        "<Bslash>" => '\\',
        "<Bar>" => '|',
        _ when key.Length == 1 => key[0],
        _ when key.Length == 2 && char.IsSurrogatePair(key[0], key[1]) => null,
        _ => null,
    };

    private Motion? Horizontal(int delta, bool wrap, bool pending)
    {
        var position = _cursor;
        var moved = false;
        for (var i = 0; i < Math.Abs(delta); i++)
        {
            var text = Line(position.Line);
            if (delta > 0)
            {
                var limit = pending ? text.Length : VimText.LastGrapheme(text);
                if (position.Column < limit)
                {
                    position = position with { Column = VimText.NextGrapheme(text, position.Column) };
                    if (!pending && position.Column >= text.Length && wrap && position.Line < LastLine)
                        position = new(position.Line + 1, 0);
                }
                else if (wrap && position.Line < LastLine)
                {
                    position = new(position.Line + 1, 0);
                }
                else
                {
                    break;
                }
            }
            else if (position.Column > 0)
            {
                position = position with { Column = VimText.PreviousGrapheme(text, position.Column) };
            }
            else if (wrap && position.Line > 0)
            {
                var previous = Line(position.Line - 1);
                position = new(position.Line - 1, pending ? previous.Length : VimText.LastGrapheme(previous));
            }
            else
            {
                break;
            }

            moved = true;
        }

        return moved ? new Motion(position, MotionKind.Exclusive) : null;
    }

    private Motion? Vertical(int delta)
    {
        var line = _cursor.Line + delta;
        if (delta == 0 || (delta > 0 ? _cursor.Line >= LastLine : _cursor.Line <= 0))
            return null;

        line = Math.Clamp(line, 0, LastLine);
        return new Motion(new(line, ColumnForDisplay(line, _preferredColumn)), MotionKind.Linewise, KeepColumn: true);
    }

    private Motion? DisplayVertical(int delta)
    {
        if (Host.MoveByDisplayLines(_cursor, delta, _preferredColumn) is { } moved)
            return moved == _cursor ? null : new Motion(moved, MotionKind.Exclusive, KeepColumn: true);
        return Vertical(delta);
    }

    private Motion? LineStart(int line)
    {
        if (line < 0 || line > LastLine)
            return null;
        return new Motion(new(line, VimText.FirstNonBlank(Line(line))), MotionKind.Linewise);
    }

    private Motion LineStartJump(int line)
    {
        line = Math.Clamp(line, 0, LastLine);
        return new Motion(new(line, VimText.FirstNonBlank(Line(line))), MotionKind.Linewise, Jump: true);
    }

    /// <summary>gg and G keep the column, as Neovim does with 'nostartofline'.</summary>
    private Motion LineJump(int line)
    {
        line = Math.Clamp(line, 0, LastLine);
        return new Motion(new(line, ColumnForDisplay(line, _preferredColumn)), MotionKind.Linewise, Jump: true, KeepColumn: true);
    }

    // Vim's inc()/dec(): step one character, including the end-of-line position. Returns -1 at the buffer's edge,
    // 1 when crossing to another line, 2 when stepping onto the end of the line, and 0 otherwise.
    private int Inc(ref VimPosition position)
    {
        var text = Line(position.Line);
        if (position.Column < text.Length)
        {
            position = position with { Column = VimText.NextGrapheme(text, position.Column) };
            return position.Column < text.Length ? 0 : 2;
        }

        if (position.Line < LastLine)
        {
            position = new(position.Line + 1, 0);
            return 1;
        }

        return -1;
    }

    private int Dec(ref VimPosition position)
    {
        if (position.Column > 0)
        {
            position = position with { Column = VimText.PreviousGrapheme(Line(position.Line), position.Column) };
            return 0;
        }

        if (position.Line > 0)
        {
            position = new(position.Line - 1, Line(position.Line - 1).Length);
            return 1;
        }

        return -1;
    }

    private int ClassAt(VimPosition position, bool bigWord)
    {
        var value = VimText.Class(Line(position.Line), position.Column);
        return bigWord && value != 0 ? 1 : value;
    }

    private bool EmptyLineAt(VimPosition position) => position.Column == 0 && Line(position.Line).Length == 0;

    private bool SkipChars(ref VimPosition position, int cls, bool forward, bool bigWord)
    {
        while (ClassAt(position, bigWord) == cls)
        {
            if ((forward ? Inc(ref position) : Dec(ref position)) == -1)
                return true;
        }

        return false;
    }

    private Motion? WordForward(int count, bool bigWord, char? op)
    {
        var start = _cursor;
        var position = _cursor;
        var eol = op is not null;

        // "cw" on a non-blank changes to the end of the word, like "ce".
        if (op == 'c' && position.Column < CurrentLine.Length && !VimText.IsBlank(CurrentLine, position.Column))
        {
            return WordEnd(count, bigWord, stop: true) is { } end
                ? end
                : new Motion(position, MotionKind.Inclusive);
        }

        var failed = false;
        while (count-- > 0)
        {
            var cls = ClassAt(position, bigWord);
            var lastLine = position.Line == LastLine;
            var step = Inc(ref position);
            if (step == -1 || (step >= 1 && lastLine))
            {
                failed = true;
                break;
            }

            if (step >= 1 && eol && count == 0)
                break;

            if (cls != 0)
            {
                var done = false;
                while (ClassAt(position, bigWord) == cls)
                {
                    step = Inc(ref position);
                    if (step == -1 || (step >= 1 && eol && count == 0))
                    {
                        done = true;
                        break;
                    }
                }

                if (done)
                    break;
            }

            var finished = false;
            while (ClassAt(position, bigWord) == 0)
            {
                if (EmptyLineAt(position))
                    break;

                step = Inc(ref position);
                if (step == -1 || (step >= 1 && eol && count == 0))
                {
                    finished = true;
                    break;
                }
            }

            if (finished)
                break;
        }

        if (failed && op is null && position == start)
            return null;

        // The cursor can't stay on the end of a line it moved onto; an operator then includes the last character.
        var kind = MotionKind.Exclusive;
        if (start < position && position.Column > 0 && position.Column >= Line(position.Line).Length)
        {
            position = position with { Column = VimText.PreviousGrapheme(Line(position.Line), position.Column) };
            kind = MotionKind.Inclusive;
        }

        return new Motion(position, kind);
    }

    private Motion? WordBackward(int count, bool bigWord)
    {
        var position = _cursor;
        while (count-- > 0)
        {
            if (Dec(ref position) == -1)
                return position == _cursor ? null : new Motion(position, MotionKind.Exclusive);

            var finished = false;
            while (ClassAt(position, bigWord) == 0)
            {
                if (EmptyLineAt(position))
                {
                    finished = true;
                    break;
                }

                if (Dec(ref position) == -1)
                    return new Motion(position, MotionKind.Exclusive);
            }

            if (finished)
                continue;

            if (SkipChars(ref position, ClassAt(position, bigWord), forward: false, bigWord))
                return new Motion(position, MotionKind.Exclusive);

            Inc(ref position);
        }

        return new Motion(position, MotionKind.Exclusive);
    }

    private Motion? WordEnd(int count, bool bigWord, bool stop)
    {
        var position = _cursor;
        while (count-- > 0)
        {
            var cls = ClassAt(position, bigWord);
            if (Inc(ref position) == -1)
                return null;

            if (ClassAt(position, bigWord) == cls && cls != 0)
            {
                if (SkipChars(ref position, cls, forward: true, bigWord))
                    return null;
            }
            else if (!stop || cls == 0)
            {
                while (ClassAt(position, bigWord) == 0)
                {
                    if (Inc(ref position) == -1)
                        return null;
                }

                if (SkipChars(ref position, ClassAt(position, bigWord), forward: true, bigWord))
                    return null;
            }

            Dec(ref position);
            stop = false;
        }

        return new Motion(position, MotionKind.Inclusive);
    }

    private Motion? WordEndBackward(int count, bool bigWord)
    {
        var position = _cursor;
        while (count-- > 0)
        {
            var cls = ClassAt(position, bigWord);
            if (Dec(ref position) == -1)
                return null;

            var done = false;
            if (cls != 0)
            {
                while (ClassAt(position, bigWord) == cls)
                {
                    if (Dec(ref position) == -1)
                    {
                        done = true;
                        break;
                    }
                }
            }

            if (done)
                break;

            while (ClassAt(position, bigWord) == 0)
            {
                if (EmptyLineAt(position))
                    break;
                if (Dec(ref position) == -1)
                {
                    done = true;
                    break;
                }
            }

            if (done)
                break;
        }

        position = position with { Column = Math.Min(position.Column, VimText.LastGrapheme(Line(position.Line))) };
        return new Motion(position, MotionKind.Inclusive);
    }

    private Motion? Find(char target, char kind, int count, bool pending, bool repeat = false)
    {
        var text = CurrentLine;
        var column = _cursor.Column;
        var forward = kind is 'f' or 't';
        var till = kind is 't' or 'T';
        var targetText = target.ToString();
        for (var i = 0; i < count; i++)
        {
            var from = column;
            // Repeating a till search that would stop where it is skips past the adjacent match, as Neovim does.
            if (till && repeat && i == 0)
                from = forward ? VimText.NextGrapheme(text, from) : VimText.PreviousGrapheme(text, from);

            var found = forward
                ? text.IndexOf(targetText, Math.Min(text.Length, VimText.NextGrapheme(text, from)), StringComparison.Ordinal)
                : from == 0 ? -1 : text.LastIndexOf(targetText, VimText.PreviousGrapheme(text, from), StringComparison.Ordinal);
            if (found < 0)
                return null;
            column = found;
        }

        if (till)
            column = forward ? VimText.PreviousGrapheme(text, column) : VimText.NextGrapheme(text, column);

        return new Motion(_cursor with { Column = column }, forward ? MotionKind.Inclusive : MotionKind.Exclusive);
    }

    private Motion? MatchPair()
    {
        const string Pairs = "()[]{}";
        var text = CurrentLine;
        var column = _cursor.Column;
        while (column < text.Length && Pairs.IndexOf(text[column]) < 0)
            column++;
        if (column >= text.Length)
            return null;

        var bracket = text[column];
        var index = Pairs.IndexOf(bracket);
        var open = Pairs[index & ~1];
        var close = Pairs[index | 1];
        var forward = index % 2 == 0;
        var depth = 0;
        var position = _cursor with { Column = column };
        while (true)
        {
            var current = Line(position.Line);
            if (position.Column < current.Length)
            {
                var c = current[position.Column];
                if (c == open)
                    depth += forward ? 1 : -1;
                else if (c == close)
                    depth += forward ? -1 : 1;
                if (depth == 0)
                    return new Motion(position, MotionKind.Inclusive, Jump: true);
            }

            if ((forward ? Inc(ref position) : Dec(ref position)) == -1)
                return null;
        }
    }

    private Motion? UnmatchedBracket(string key, bool forward, int count)
    {
        var (open, close) = key switch
        {
            "(" or ")" => ('(', ')'),
            "{" or "}" => ('{', '}'),
            _ => ('\0', '\0'),
        };
        if (open == '\0' || (forward ? key is "(" or "{" : key is ")" or "}"))
            return null;

        var position = _cursor;
        for (var i = 0; i < count; i++)
        {
            var depth = 0;
            while (true)
            {
                if ((forward ? Inc(ref position) : Dec(ref position)) == -1)
                    return i == 0 ? null : new Motion(position, MotionKind.Exclusive, Jump: true);

                var text = Line(position.Line);
                if (position.Column >= text.Length)
                    continue;

                var c = text[position.Column];
                if (c == (forward ? open : close))
                    depth++;
                else if (c == (forward ? close : open) && depth-- == 0)
                    break;
            }
        }

        return new Motion(position, forward ? MotionKind.Inclusive : MotionKind.Exclusive, Jump: true);
    }

    private Motion? Paragraph(int count, bool forward)
    {
        var line = _cursor.Line;
        for (var i = 0; i < count; i++)
        {
            // Skip blank lines next to the cursor, then the paragraph, stopping on the next blank line.
            var step = forward ? 1 : -1;
            if ((forward && line >= LastLine) || (!forward && line <= 0))
            {
                if (i == 0 && _cursor == (forward ? new(LastLine, VimText.LastGrapheme(Line(LastLine))) : new VimPosition(0, 0)))
                    return null;
                break;
            }

            while (line + step >= 0 && line + step <= LastLine && Line(line + step).Length == 0)
                line += step;
            while (line + step >= 0 && line + step <= LastLine && Line(line + step).Length != 0)
                line += step;
            line = Math.Clamp(line + step, 0, LastLine);
        }

        var atEdge = Line(line).Length != 0;
        var column = atEdge && forward ? Line(line).Length : 0;
        return new Motion(new(line, column), MotionKind.Exclusive, Jump: true);
    }

    private Motion? MarkMotion(string key, bool linewise)
    {
        var name = key.Length == 1 ? key[0] : '\0';
        if (name is '\'' or '`')
            name = '\'';
        if (!_marks.TryGetValue(name, out var mark))
        {
            Host.ShowMessage("Mark not set.");
            return null;
        }

        mark = Clamp(mark, allowEnd: false);
        return linewise
            ? new Motion(new(mark.Line, VimText.FirstNonBlank(Line(mark.Line))), MotionKind.Linewise, Jump: true)
            : new Motion(mark, MotionKind.Exclusive, Jump: true);
    }
}
