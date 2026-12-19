using System.Text;
using System.Text.RegularExpressions;

namespace CopilotWorkspaces.Core.Editing;

/// <summary>Translates the commonly used subset of Vim's regular expressions to .NET ones.</summary>
public static class VimRegex
{
    /// <summary>
    /// Converts a Vim pattern. Supports magic and very magic (<c>\v</c>) syntax, <c>\c</c>/<c>\C</c>, <c>\&lt;</c>
    /// and <c>\&gt;</c>, groups, alternation, <c>\{n,m}</c>, <c>\=</c>/<c>\?</c>, <c>\+</c>, and the <c>\s \S \d \D
    /// \w \W \a \l \u \x</c> classes. Returns null when the pattern can't be translated.
    /// </summary>
    public static Regex? Translate(string pattern, bool ignoreCase, bool smartCase)
    {
        var builder = new StringBuilder();
        var veryMagic = false;
        bool? caseOverride = null;
        var hasUpper = false;
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length)
            {
                var next = pattern[++i];
                switch (next)
                {
                    case 'v':
                        veryMagic = true;
                        continue;
                    case 'm' or 'M' or 'V':
                        veryMagic = false;
                        continue;
                    case 'c':
                        caseOverride = true;
                        continue;
                    case 'C':
                        caseOverride = false;
                        continue;
                    case '<':
                        builder.Append(veryMagic ? "<" : @"\b(?=\w)");
                        continue;
                    case '>':
                        builder.Append(veryMagic ? ">" : @"\b(?<=\w)");
                        continue;
                    case 's' or 'S' or 'd' or 'D' or 'w' or 'W':
                        builder.Append('\\').Append(next);
                        continue;
                    case 'a':
                        builder.Append("[A-Za-z]");
                        continue;
                    case 'l':
                        builder.Append("[a-z]");
                        continue;
                    case 'u':
                        builder.Append("[A-Z]");
                        continue;
                    case 'x':
                        builder.Append("[0-9A-Fa-f]");
                        continue;
                    case 'n':
                        builder.Append(@"\n");
                        continue;
                    case 't':
                        builder.Append(@"\t");
                        continue;
                }

                if (!veryMagic)
                {
                    switch (next)
                    {
                        case '(':
                            builder.Append('(');
                            continue;
                        case ')':
                            builder.Append(')');
                            continue;
                        case '|':
                            builder.Append('|');
                            continue;
                        case '+':
                            builder.Append('+');
                            continue;
                        case '=' or '?':
                            builder.Append('?');
                            continue;
                        case '{':
                            if (!AppendBraces(pattern, ref i, builder))
                                return null;
                            continue;
                    }
                }

                if (char.IsAsciiDigit(next))
                {
                    builder.Append('\\').Append(next);
                    continue;
                }

                builder.Append(Regex.Escape(next.ToString()));
                continue;
            }

            hasUpper |= char.IsUpper(c);
            switch (c)
            {
                case '~':
                    builder.Append(@"\~");
                    break;
                case '(' or ')' or '|' or '+' or '?' when !veryMagic:
                    builder.Append('\\').Append(c);
                    break;
                case '=' when veryMagic:
                    builder.Append('?');
                    break;
                case '{' when veryMagic:
                    if (!AppendBraces(pattern, ref i, builder))
                        return null;
                    break;
                case '{' or '}':
                    builder.Append('\\').Append(c);
                    break;
                case '<' or '>' when veryMagic:
                    builder.Append(c == '<' ? @"\b(?=\w)" : @"\b(?<=\w)");
                    break;
                case '[':
                    var end = pattern.IndexOf(']', i + 2);
                    if (end < 0)
                    {
                        builder.Append(@"\[");
                        break;
                    }

                    builder.Append(pattern, i, end - i + 1);
                    i = end;
                    break;
                default:
                    builder.Append(c);
                    break;
            }
        }

        var insensitive = caseOverride ?? (ignoreCase && !(smartCase && hasUpper));
        try
        {
            return new Regex(builder.ToString(),
                RegexOptions.CultureInvariant | RegexOptions.Multiline | (insensitive ? RegexOptions.IgnoreCase : 0),
                TimeSpan.FromMilliseconds(250));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // \{n,m} in magic mode ({n,m} in very magic); a leading "-" (non-greedy) is supported.
    private static bool AppendBraces(string pattern, ref int i, StringBuilder builder)
    {
        var close = pattern.IndexOf('}', i + 1);
        if (close < 0)
            return false;

        var body = pattern[(i + 1)..close];
        if (body.EndsWith('\\'))
            body = body[..^1];
        var lazy = body.StartsWith('-');
        if (lazy)
            body = body[1..];
        builder.Append('{').Append(body.Length == 0 ? "0," : body.StartsWith(',') ? "0" + body : body).Append('}');
        if (lazy)
            builder.Append('?');
        i = close;
        return true;
    }
}

public sealed partial class VimEngine
{
    private StringBuilder? _search;
    private char _prompt = '/';
    private bool _searchForward = true;
    private string? _lastPattern;
    private bool _lastSearchForward = true;
    private int _searchCount;
    private char? _searchOperator;
    private char? _searchRegister;
    private List<string>? _searchCommand;

    /// <summary>The command line being typed after /, ?, or :, including that character, or null.</summary>
    public string? CommandLine => _search is null ? null : _prompt + _search.ToString();

    /// <summary>The last search pattern, for highlighting; null after :noh-style clears.</summary>
    public Regex? SearchHighlight { get; private set; }

    public void ClearSearchHighlight()
    {
        SearchHighlight = null;
        StateChanged?.Invoke();
    }

    private void BeginSearch(bool forward, int count, char? op, char? register, List<string> command)
    {
        _search = new StringBuilder();
        _prompt = forward ? '/' : '?';
        _historyIndex = _searchHistory.Count;
        _historyPrefix = null;
        _searchForward = forward;
        _searchCount = count;
        _searchOperator = op;
        _searchRegister = register;
        _searchCommand = command;
    }

    private bool HandleSearchKey(string key)
    {
        var search = _search!;
        switch (key)
        {
            case "<Esc>" or "<C-c>":
                _search = null;
                break;
            case "<CR>" when _prompt == ':':
                _search = null;
                if (search.Length > 0)
                    Remember(_commandHistory, search.ToString());
                ExecuteCommandLine(search.ToString());
                return true;
            case "<Up>" or "<Down>" or "<S-Up>" or "<S-Down>" or "<C-p>" or "<C-n>":
                RecallHistory(key is "<Up>" or "<S-Up>" or "<C-p>" ? -1 : 1);
                break;
            case "<C-w>" or "<C-BS>":
                {
                    var typed = search.ToString();
                    var start = typed.Length;
                    while (start > 0 && typed[start - 1] == ' ')
                        start--;
                    if (start > 0)
                    {
                        var word = VimText.IsKeyword(typed, start - 1);
                        while (start > 0 && typed[start - 1] != ' ' && VimText.IsKeyword(typed, start - 1) == word)
                            start--;
                    }

                    search.Remove(start, typed.Length - start);
                    break;
                }

            case "<CR>":
                _search = null;
                var pattern = search.Length == 0 ? _lastPattern : search.ToString();
                if (search.Length > 0)
                    Remember(_searchHistory, search.ToString());
                if (pattern is null)
                {
                    Host.ShowMessage("No previous search pattern.");
                    break;
                }

                _lastPattern = pattern;
                _lastSearchForward = _searchForward;
                var command = _searchCommand!;
                // Replays feed the pattern one character at a time, so a "<" in it isn't read as a key name.
                foreach (var ch in pattern)
                    command.Add(ch == '<' ? "<lt>" : ch == ' ' ? "<Space>" : ch.ToString());
                command.Add("<CR>");
                if (SearchMotion(pattern, _searchForward, _searchCount) is { } motion)
                    RunMotionOrOperator(motion, _searchOperator, _searchRegister, _searchCount, command);
                break;
            case "<BS>" or "<C-h>":
                if (search.Length == 0)
                    _search = null;
                else
                    search.Remove(search.Length - 1, 1);
                break;
            case "<C-u>":
                search.Clear();
                break;
            case "<C-v>" when Options.CtrlVPastes:
                PasteInPrompt(search);
                break;
            default:
                if (CharArgument(key) is { } c)
                    search.Append(c);
                else if (key.Length > 1 && !key.StartsWith('<'))
                    search.Append(key);
                break;
        }

        StateChanged?.Invoke();
        return true;
    }

    /// <summary>Text typed while searching, such as pasted or IME-composed text.</summary>
    private void AppendSearchText(string text)
    {
        _search?.Append(text);
        StateChanged?.Invoke();
    }

    /// <summary>Ctrl+V on the command line or a search prompt: appends the clipboard's first line.</summary>
    private void PasteInPrompt(StringBuilder search)
    {
        _pendingClipboard = true;
        var request = ++_clipboardRequest;
        Host.ReadClipboard(text =>
        {
            if (request != _clipboardRequest)
                return;
            _pendingClipboard = false;
            if (text is not null && ReferenceEquals(_search, search))
                search.Append(text.Split(['\r', '\n'], 2)[0]);
            StateChanged?.Invoke();
        });
    }

    private Motion? SearchAgain(bool reverse, int count)
    {
        if (_lastPattern is null)
        {
            Host.ShowMessage("No previous search pattern.");
            return null;
        }

        return SearchMotion(_lastPattern, _lastSearchForward != reverse, count);
    }

    private Motion? SearchWord(bool forward, bool whole, int count)
    {
        var text = CurrentLine;
        var starts = VimText.GraphemeStarts(text);
        var last = starts.Length - 1;
        var index = Array.BinarySearch(starts, _cursor.Column);
        if (index < 0)
            index = ~index - 1;
        var keyword = index;
        while (keyword < last && !VimText.IsKeyword(text, starts[keyword]))
            keyword++;

        // Without a keyword after the cursor, Vim searches for the non-blank text under it instead, as is.
        Func<int, bool> inWord = i => VimText.IsKeyword(text, starts[i]);
        if (keyword >= last)
        {
            whole = false;
            while (index < last && VimText.IsBlank(text, starts[index]))
                index++;
            inWord = i => !VimText.IsBlank(text, starts[i]);
        }
        else
        {
            index = keyword;
        }

        if (index >= last)
        {
            Host.ShowMessage("No string under cursor.");
            return null;
        }

        var first = index;
        while (first > 0 && inWord(first - 1))
            first--;
        var end = index;
        while (end < last && inWord(end))
            end++;

        var start = starts[first];
        var raw = text[start..starts[end]];
        // .NET word boundaries only know \w characters; Vim's also separate emoji and other word classes.
        if (!raw.All(c => char.IsLetterOrDigit(c) || c == '_'))
            whole = false;
        var word = Regex.Escape(raw).Replace("~", @"\~", StringComparison.Ordinal);
        _lastPattern = whole ? $@"\<{word}\>" : word;
        _lastSearchForward = forward;
        // The search starts from the word's start, so "#" on a word skips it.
        var saved = _cursor;
        _cursor = _cursor with { Column = start };
        try
        {
            return SearchMotion(_lastPattern, forward, count);
        }
        finally
        {
            _cursor = saved;
        }
    }

    private Motion? SearchMotion(string pattern, bool forward, int count)
    {
        if (VimRegex.Translate(pattern, Options.IgnoreCase, Options.SmartCase) is not { } regex)
        {
            Host.ShowMessage($"Invalid search pattern: {pattern}");
            return null;
        }

        SearchHighlight = regex;
        var position = _cursor;
        var wrapped = false;
        for (var i = 0; i < count; i++)
        {
            if (FindMatch(regex, position, forward, ref wrapped) is not { } found)
            {
                Host.ShowMessage($"Pattern not found: {pattern}");
                return null;
            }

            position = found;
        }

        if (wrapped)
            Host.ShowMessage(forward ? "Search hit BOTTOM, continuing at TOP." : "Search hit TOP, continuing at BOTTOM.");
        return new Motion(position, MotionKind.Exclusive, Jump: true);
    }

    private VimPosition? FindMatch(Regex regex, VimPosition from, bool forward, ref bool wrapped)
    {
        var lines = Buffer.LineCount;
        for (var step = 0; step <= lines; step++)
        {
            var offset = forward ? step : -step;
            var line = from.Line + offset;
            if (line < 0 || line >= lines)
            {
                if (!Options.WrapScan)
                    return null;
                wrapped = true;
                line = (line % lines + lines) % lines;
            }

            var text = Line(line);
            if (forward)
            {
                var startAt = step == 0 ? VimText.NextGrapheme(text, from.Column) : 0;
                for (var match = startAt <= text.Length && (step > 0 || from.Column < text.Length) ? regex.Match(text, startAt) : Match.Empty;
                     match.Success; match = match.NextMatch())
                {
                    // Matches inside a grapheme (such as half of a surrogate pair) aren't positions the cursor can take.
                    if (VimText.GraphemeStart(text, match.Index) != match.Index)
                        continue;
                    return step == lines && match.Index > from.Column ? null : new VimPosition(line, match.Index);
                }
            }
            else
            {
                Match? best = null;
                foreach (Match match in regex.Matches(text))
                {
                    if (step == 0 && match.Index >= from.Column)
                        break;
                    if (step == lines && match.Index <= from.Column || VimText.GraphemeStart(text, match.Index) != match.Index)
                        continue;
                    best = match;
                }

                if (best is not null)
                    return new VimPosition(line, best.Index);
            }
        }

        return null;
    }
}
