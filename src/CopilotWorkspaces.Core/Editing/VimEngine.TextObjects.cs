namespace CopilotWorkspaces.Core.Editing;

public sealed partial class VimEngine
{
    /// <summary>A text object's range; <see cref="End"/> is inclusive unless the object is linewise.</summary>
    private readonly record struct TextObject(VimPosition Start, VimPosition End, MotionKind Kind);

    private TextObject? ParseTextObject(string kind, string key, int count, out Parse result)
    {
        result = Parse.Done;
        var inner = kind == "i";
        switch (key)
        {
            case "w" or "W":
                return WordObject(inner, key == "W", count);
            case "p":
                return ParagraphObject(inner, count);
            case "\"" or "'" or "`":
                return QuoteObject(key[0], inner);
            case "(" or ")" or "b":
                return BracketObject('(', ')', inner, count);
            case "[" or "]":
                return BracketObject('[', ']', inner, count);
            case "{" or "}" or "B":
                return BracketObject('{', '}', inner, count);
            case "<lt>" or ">":
                return BracketObject('<', '>', inner, count);
            default:
                result = Parse.Invalid;
                return null;
        }
    }

    private TextObject? WordObject(bool inner, bool bigWord, int count)
    {
        var text = CurrentLine;
        var line = _cursor.Line;
        if (text.Length == 0)
            return inner ? new TextObject(_cursor, _cursor, MotionKind.Exclusive) : null;

        var starts = VimText.GraphemeStarts(text);
        var index = Array.BinarySearch(starts, _cursor.Column);
        if (index < 0)
            index = ~index - 1;
        // Visual "$" rests past the last character; the word there is the last one.
        index = Math.Min(index, starts.Length - 2);

        int Cls(int i) => i < 0 || i >= starts.Length - 1 ? -1 : bigWord && VimText.Class(text, starts[i]) != 0 ? 1 : VimText.Class(text, starts[i]);

        int RunEnd(int i)
        {
            var cls = Cls(i);
            while (cls >= 0 && Cls(i + 1) == cls)
                i++;
            return i;
        }

        int RunStart(int i)
        {
            var cls = Cls(i);
            while (cls >= 0 && Cls(i - 1) == cls)
                i--;
            return i;
        }

        var first = RunStart(index);
        var last = index;
        var startedOnBlank = Cls(index) == 0;
        for (var n = 0; n < count; n++)
        {
            if (n == 0)
            {
                last = RunEnd(index);
                if (!inner)
                {
                    // "aw" adds the trailing blanks, or the leading ones when there are none after the word.
                    if (startedOnBlank)
                    {
                        if (Cls(last + 1) > 0)
                            last = RunEnd(last + 1);
                    }
                    else if (Cls(last + 1) == 0)
                    {
                        last = RunEnd(last + 1);
                    }
                    else if (Cls(first - 1) == 0)
                    {
                        first = RunStart(first - 1);
                    }
                }
            }
            else
            {
                if (Cls(last + 1) < 0)
                    return null;
                last = RunEnd(last + 1);
                if (!inner && Cls(last) != 0 && Cls(last + 1) == 0)
                    last = RunEnd(last + 1);
                else if (!inner && Cls(last) == 0 && Cls(last + 1) > 0)
                    last = RunEnd(last + 1);
            }
        }

        return new TextObject(new(line, starts[first]), new(line, starts[last]), MotionKind.Inclusive);
    }

    private TextObject? ParagraphObject(bool inner, int count)
    {
        var line = _cursor.Line;
        bool Blank(int l) => Line(l).Length == 0;
        var blank = Blank(line);
        var first = line;
        while (first > 0 && Blank(first - 1) == blank)
            first--;
        var last = line;
        for (var n = 0; n < count; n++)
        {
            if (n > 0)
            {
                if (last >= LastLine)
                    return null;
                last++;
            }

            var kind = Blank(last);
            while (last < LastLine && Blank(last + 1) == kind)
                last++;
            if (!inner && n == count - 1 && !kind)
            {
                // "ap" includes the blank lines after the paragraph, or before it at the end of the text.
                if (last < LastLine)
                {
                    while (last < LastLine && Blank(last + 1))
                        last++;
                }
                else
                {
                    while (first > 0 && Blank(first - 1))
                        first--;
                }
            }
        }

        return new TextObject(new(first, 0), new(last, 0), MotionKind.Linewise);
    }

    private TextObject? QuoteObject(char quote, bool inner)
    {
        var text = CurrentLine;
        var column = _cursor.Column;
        var quotes = new List<int>();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == quote && (i == 0 || text[i - 1] != '\\'))
                quotes.Add(i);
        }

        int open = -1, close = -1;
        for (var i = 0; i + 1 < quotes.Count; i += 2)
        {
            if (column >= quotes[i] && column <= quotes[i + 1])
            {
                (open, close) = (quotes[i], quotes[i + 1]);
                break;
            }
        }

        if (open < 0)
        {
            // Before any pair on the line, Vim uses the next quoted string.
            var next = quotes.FindIndex(q => q > column);
            if (next < 0 || next + 1 >= quotes.Count || next % 2 != 0)
                return null;
            (open, close) = (quotes[next], quotes[next + 1]);
        }

        if (inner)
        {
            return close == open + 1
                ? new TextObject(new(_cursor.Line, close), new(_cursor.Line, close), MotionKind.Exclusive)
                : new TextObject(new(_cursor.Line, open + 1), new(_cursor.Line, close - 1), MotionKind.Inclusive);
        }

        var end = close;
        var start = open;
        if (end + 1 < text.Length && text[end + 1] is ' ' or '\t')
        {
            while (end + 1 < text.Length && text[end + 1] is ' ' or '\t')
                end++;
        }
        else
        {
            while (start > 0 && text[start - 1] is ' ' or '\t')
                start--;
        }

        return new TextObject(new(_cursor.Line, start), new(_cursor.Line, end), MotionKind.Inclusive);
    }

    private TextObject? BracketObject(char open, char close, bool inner, int count)
    {
        var position = _cursor;
        var text = CurrentLine;
        // On an opening bracket, that bracket's pair is the object; elsewhere, the enclosing one.
        VimPosition start;
        if (position.Column < text.Length && text[position.Column] == open)
        {
            start = position;
            count--;
        }
        else if (position.Column < text.Length && text[position.Column] == close)
        {
            if (FindOpen(position, open, close, 0) is not { } found)
                return null;
            start = found;
            count--;
        }
        else
        {
            start = position;
        }

        for (var i = 0; i < count; i++)
        {
            if (FindOpen(start, open, close, 0) is not { } found)
                return null;
            start = found;
        }

        if (FindClose(start, open, close) is not { } end)
            return null;

        if (!inner)
            return new TextObject(start, end, MotionKind.Inclusive);

        var innerStart = start;
        Inc(ref innerStart);
        if (innerStart.Column >= Line(innerStart.Line).Length && innerStart.Line < end.Line)
            innerStart = new(innerStart.Line + 1, 0);

        // When the closing bracket starts its line, the inner object ends with the line before it.
        if (start.Line < end.Line && Line(end.Line)[..end.Column].Trim().Length == 0)
        {
            if (innerStart.Line >= end.Line)
                return new TextObject(end, end, MotionKind.Exclusive);
            if (innerStart.Column == 0)
                return new TextObject(new(innerStart.Line, 0), new(end.Line - 1, 0), MotionKind.Linewise);
            var previous = Line(end.Line - 1);
            return new TextObject(innerStart, new(end.Line - 1, Math.Max(0, previous.Length - 1)), MotionKind.Inclusive);
        }

        var innerEnd = end;
        Dec(ref innerEnd);
        if (innerEnd.Column >= Line(innerEnd.Line).Length)
            innerEnd = innerEnd with { Column = VimText.LastGrapheme(Line(innerEnd.Line)) };
        return innerEnd < innerStart || innerStart >= end
            ? new TextObject(end, end, MotionKind.Exclusive)
            : new TextObject(innerStart, innerEnd, MotionKind.Inclusive);
    }
    private VimPosition? FindOpen(VimPosition from, char open, char close, int depth)
    {
        var position = from;
        while (Dec(ref position) != -1)
        {
            var text = Line(position.Line);
            if (position.Column >= text.Length)
                continue;
            if (text[position.Column] == close)
                depth++;
            else if (text[position.Column] == open && depth-- == 0)
                return position;
        }

        return null;
    }

    private VimPosition? FindClose(VimPosition from, char open, char close)
    {
        var position = from;
        var depth = 0;
        while (Inc(ref position) != -1)
        {
            var text = Line(position.Line);
            if (position.Column >= text.Length)
                continue;
            if (text[position.Column] == open)
                depth++;
            else if (text[position.Column] == close && depth-- == 0)
                return position;
        }

        return null;
    }
}
