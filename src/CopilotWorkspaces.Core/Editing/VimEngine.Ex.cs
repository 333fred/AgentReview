using System.Text;
using System.Text.RegularExpressions;

namespace CopilotWorkspaces.Core.Editing;

/// <summary>An ex command the engine leaves to its host, such as <c>:w</c> or <c>:q</c>.</summary>
/// <param name="Name">The full command name for the ones the engine knows (<c>write</c>, <c>quit</c>, <c>wq</c>,
/// <c>xit</c>, <c>edit</c>), otherwise the name as typed.</param>
public sealed record VimCommand(string Name, bool Bang, string Argument);

/// <summary>The <c>:</c> command line: ranges, <c>:s</c>, <c>:g</c>/<c>:v</c>, <c>:d</c>, <c>:y</c>, <c>:normal</c>,
/// <c>:noh</c>, <c>:set</c>, <c>:u</c>/<c>:red</c>, and line numbers. Anything else goes to the host.</summary>
public sealed partial class VimEngine
{
    private readonly List<string> _commandHistory = [];
    private readonly List<string> _searchHistory = [];
    private int _historyIndex;
    private string? _historyPrefix;
    private string? _lastSubstitutePattern;
    private string? _lastReplacement;
    private bool _inGlobal;

    private sealed class ExException(string message) : Exception(message);

    private void BeginCommandLine(string initial)
    {
        _search = new StringBuilder(initial);
        _prompt = ':';
        _historyIndex = _commandHistory.Count;
        _historyPrefix = null;
    }

    /// <summary>Runs an ex command as if typed after <c>:</c>, for hosts and tests.</summary>
    public void ExecuteCommandLine(string text)
    {
        if (text.Length == 0)
            return;
        try
        {
            RunEx(text);
        }
        catch (ExException error)
        {
            Host.ShowMessage(error.Message);
        }
        catch (RegexMatchTimeoutException)
        {
            Host.ShowMessage("The pattern took too long to match.");
        }

        StateChanged?.Invoke();
    }

    private void RecallHistory(int direction)
    {
        var history = _prompt == ':' ? _commandHistory : _searchHistory;
        var search = _search!;
        _historyPrefix ??= search.ToString();
        for (var i = _historyIndex + direction; i >= 0 && i <= history.Count; i += direction)
        {
            if (i == history.Count)
            {
                _historyIndex = i;
                search.Clear().Append(_historyPrefix);
                return;
            }

            if (history[i].StartsWith(_historyPrefix, StringComparison.Ordinal))
            {
                _historyIndex = i;
                search.Clear().Append(history[i]);
                return;
            }
        }
    }

    private static void Remember(List<string> history, string entry)
    {
        history.Remove(entry);
        history.Add(entry);
        if (history.Count > 100)
            history.RemoveAt(0);
    }

    private void RunEx(string text)
    {
        var p = 0;
        while (p < text.Length && (text[p] == ':' || char.IsWhiteSpace(text[p])))
            p++;
        if (p == text.Length)
            return;

        var range = ParseRange(text, ref p);
        while (p < text.Length && text[p] == ' ')
            p++;

        var nameStart = p;
        if (p < text.Length && char.IsAsciiLetter(text[p]))
        {
            // "s" and "g" take a delimiter right after them, which may itself be a letter-like character only
            // if it isn't alphanumeric, so reading letters is safe.
            while (p < text.Length && char.IsAsciiLetter(text[p]))
                p++;
        }
        else if (p < text.Length && text[p] is '&' or '<' or '>' or '~')
        {
            p++;
        }

        var name = text[nameStart..p];
        var bang = p < text.Length && text[p] == '!' && !Abbreviates(name, "substitute", 1);
        if (bang)
            p++;
        var argument = text[p..];

        if (name.Length == 0)
        {
            if (argument.Trim().Length > 0)
                throw new ExException($"Not an editor command: {text.Trim()}");
            if (range is { } target)
                GoToLine(target.End);
            return;
        }

        // "s" followed by its flags without a delimiter, like ":sg", isn't supported; "substitute" abbreviations are.
        if (Abbreviates(name, "substitute", 1) || name is "&" or "&&")
        {
            Substitute(range ?? (_cursor.Line, _cursor.Line), name.StartsWith('&') ? "&" + argument.TrimStart() : argument);
            return;
        }

        if (Abbreviates(name, "global", 1) || Abbreviates(name, "vglobal", 1))
        {
            Global(range ?? (0, LastLine), argument, invert: bang || name[0] == 'v');
            return;
        }

        if (Abbreviates(name, "delete", 1))
        {
            DeleteLines(range ?? (_cursor.Line, _cursor.Line), argument, yankOnly: false);
            return;
        }

        if (Abbreviates(name, "yank", 1))
        {
            DeleteLines(range ?? (_cursor.Line, _cursor.Line), argument, yankOnly: true);
            return;
        }

        if (Abbreviates(name, "join", 1))
        {
            Join(range, argument.Trim(), spaces: !bang);
            return;
        }

        if (Abbreviates(name, "normal", 4))
        {
            Normal(range, argument.TrimStart(' '));
            return;
        }

        if (Abbreviates(name, "nohlsearch", 3))
        {
            ClearSearchHighlight();
            return;
        }

        if (Abbreviates(name, "set", 2))
        {
            Set(argument);
            return;
        }

        if (Abbreviates(name, "undo", 1) || Abbreviates(name, "redo", 3))
        {
            Undo(1, redo: name[0] == 'r');
            return;
        }

        var full = Abbreviates(name, "write", 1) ? "write"
            : Abbreviates(name, "quit", 1) ? "quit"
            : name == "wq" ? "wq"
            : Abbreviates(name, "xit", 1) || Abbreviates(name, "exit", 3) ? "xit"
            : Abbreviates(name, "edit", 1) ? "edit"
            : Abbreviates(name, "split", 2) ? "split"
            : Abbreviates(name, "vsplit", 2) ? "vsplit"
            : name;
        // The host's commands act on the whole text, so a range or :global can't narrow them.
        if (range is not null || _batchDepth > 0)
            throw new ExException($"Not supported with a range or in :global or :normal: {name}");
        if (!Host.RunCommand(new VimCommand(full, bang, argument.Trim())))
            throw new ExException($"Not an editor command: {text.Trim()}");
    }

    /// <summary>Makes an ex command's edits one undo step that restores the cursor it started from.</summary>
    private void AsOneChange(Action edit)
    {
        _batchDepth++;
        try
        {
            using (Buffer.BeginChange(_cursor))
            {
                edit();
                Buffer.SetChangeCaret(_cursor);
            }
        }
        finally
        {
            _batchDepth--;
        }
    }

    // Undo inside an ex command's own undo step would undo part of it.
    private int _batchDepth;

    private static bool Abbreviates(string name, string full, int shortest) =>
        name.Length >= shortest && name.Length <= full.Length && full.StartsWith(name, StringComparison.Ordinal);

    // With nostartofline, line jumps keep the column the cursor wants.
    private void GoToLine(int line)
    {
        _marks['\''] = _cursor;
        MoveTo(new(line, ColumnForDisplay(line, _preferredColumn)), keepPreferred: true);
    }

    // Ranges -----------------------------------------------------------------------------------------------------

    private (int Start, int End)? ParseRange(string text, ref int p)
    {
        if (p < text.Length && text[p] == '%')
        {
            p++;
            return (0, LastLine);
        }

        if (ParseAddress(text, ref p) is not { } first)
            return null;

        var second = first;
        if (p < text.Length && text[p] is ',' or ';')
        {
            var saved = _cursor;
            if (text[p] == ';')
                _cursor = Clamp(new(first, 0), allowEnd: false);
            p++;
            second = ParseAddress(text, ref p) ?? _cursor.Line;
            if (text[p - 1] != ';')
                _cursor = saved;
        }

        if (first > LastLine || second > LastLine || first < 0 || second < 0)
            throw new ExException("Invalid range.");
        return first <= second ? (first, second) : (second, first);
    }

    private int? ParseAddress(string text, ref int p)
    {
        int? line = null;
        if (p < text.Length)
        {
            switch (text[p])
            {
                case >= '0' and <= '9':
                    line = Math.Max(0, ReadNumber(text, ref p) - 1);
                    break;
                case '.':
                    p++;
                    line = _cursor.Line;
                    break;
                case '$':
                    p++;
                    line = LastLine;
                    break;
                case '\'' when p + 1 < text.Length:
                    line = MarkLine(text[p + 1]);
                    p += 2;
                    break;
                case '/' or '?':
                    var delimiter = text[p];
                    var (pattern, end) = ReadDelimited(text, p + 1, delimiter);
                    p = end < text.Length ? end + 1 : end;
                    line = SearchLine(pattern.Length == 0 ? _lastPattern : pattern, delimiter == '/');
                    break;
            }
        }

        while (p < text.Length && text[p] is '+' or '-')
        {
            var sign = text[p] == '+' ? 1 : -1;
            p++;
            var amount = p < text.Length && char.IsAsciiDigit(text[p]) ? ReadNumber(text, ref p) : 1;
            line = (int)Math.Clamp((long)(line ?? _cursor.Line) + sign * amount, -MaxNumber, MaxNumber);
        }

        return line;
    }

    // Numbers past any buffer's size saturate, so they report an invalid range instead of overflowing.
    private const int MaxNumber = 1 << 28;

    private static int ReadNumber(string text, ref int p)
    {
        long value = 0;
        while (p < text.Length && char.IsAsciiDigit(text[p]))
            value = Math.Min(MaxNumber, value * 10 + (text[p++] - '0'));
        return (int)value;
    }

    /// <summary>A trailing count after a command: the range becomes that many lines from its end.</summary>
    private (int Start, int End) ApplyCount((int Start, int End) range, string rest)
    {
        if (rest.Length == 0)
            return range;
        var p = 0;
        var count = char.IsAsciiDigit(rest[0]) ? ReadNumber(rest, ref p) : 0;
        if (count <= 0 || p != rest.Length)
            throw new ExException($"Trailing characters: {rest}");
        return (range.End, Math.Min(LastLine, range.End + Math.Min(count, Buffer.LineCount) - 1));
    }

    private int MarkLine(char name)
    {
        switch (name)
        {
            case '<' or '>':
                if (_lastVisual is not { } visual)
                    throw new ExException("Mark not set.");
                return name == '<' ? Math.Min(visual.Anchor.Line, visual.Cursor.Line) : Math.Max(visual.Anchor.Line, visual.Cursor.Line);
            case '\'' or '`':
                return _marks.TryGetValue('\'', out var jump) ? jump.Line : 0;
            default:
                return _marks.TryGetValue(name, out var mark) ? mark.Line : throw new ExException("Mark not set.");
        }
    }

    private int SearchLine(string? pattern, bool forward)
    {
        if (pattern is null)
            throw new ExException("No previous regular expression.");
        var regex = Translate(pattern, null);
        _lastPattern = pattern;
        for (var step = 1; step <= Buffer.LineCount; step++)
        {
            var line = _cursor.Line + (forward ? step : -step);
            if (line < 0 || line > LastLine)
            {
                if (!Options.WrapScan)
                    break;
                line = (line % Buffer.LineCount + Buffer.LineCount) % Buffer.LineCount;
            }

            if (regex.IsMatch(Line(line)))
                return line;
        }

        throw new ExException($"Pattern not found: {pattern}");
    }

    /// <summary>Reads up to an unescaped <paramref name="delimiter"/>; an escaped delimiter loses its backslash.</summary>
    private static (string Text, int End) ReadDelimited(string text, int start, char delimiter)
    {
        var builder = new StringBuilder();
        var i = start;
        for (; i < text.Length && text[i] != delimiter; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                if (text[i + 1] != delimiter)
                    builder.Append('\\');
                builder.Append(text[++i]);
                continue;
            }

            builder.Append(text[i]);
        }

        return (builder.ToString(), i);
    }

    private Regex Translate(string pattern, bool? ignoreCase) =>
        VimRegex.Translate(pattern, ignoreCase ?? Options.IgnoreCase, ignoreCase is null && Options.SmartCase)
        ?? throw new ExException($"Invalid pattern: {pattern}");

    // :substitute -------------------------------------------------------------------------------------------------

    private void Substitute((int Start, int End) range, string argument)
    {
        string pattern, replacement, flags;
        if (argument.Length > 0 && !char.IsAsciiLetterOrDigit(argument[0]) && argument[0] is not ('&' or ' ' or '"' or '|' or '\\'))
        {
            var delimiter = argument[0];
            (pattern, var end) = ReadDelimited(argument, 1, delimiter);
            if (end < argument.Length)
            {
                (replacement, end) = ReadReplacement(argument, end + 1, delimiter);
                flags = end < argument.Length ? argument[(end + 1)..] : "";
            }
            else
            {
                replacement = "";
                flags = "";
            }

            if (pattern.Length == 0)
                pattern = _lastPattern ?? throw new ExException("No previous regular expression.");
            replacement = ExpandTilde(replacement);
        }
        else
        {
            // :s and :& repeat the last substitute; "&" keeps its flags, which aren't remembered here.
            pattern = _lastSubstitutePattern ?? throw new ExException("No previous substitute regular expression.");
            replacement = _lastReplacement ?? "";
            flags = argument.TrimStart('&').TrimStart();
        }

        _lastSubstitutePattern = pattern;
        _lastReplacement = replacement;
        _lastPattern = pattern;

        bool all = false, ignoreErrors = false, countOnly = false;
        bool? ignoreCase = null;
        var f = 0;
        for (; f < flags.Length && !char.IsAsciiDigit(flags[f]) && flags[f] != ' '; f++)
        {
            switch (flags[f])
            {
                case 'g':
                    all = !all;
                    break;
                case 'e':
                    ignoreErrors = true;
                    break;
                case 'i':
                    ignoreCase = true;
                    break;
                case 'I':
                    ignoreCase = false;
                    break;
                case 'n':
                    countOnly = true;
                    break;
                case '&' or 'r':
                    break;
                default:
                    throw new ExException($"Unsupported :s flag: {flags[f]}");
            }
        }

        range = ApplyCount(range, flags[f..].Trim());

        var regex = Translate(pattern, ignoreCase);
        SearchHighlight = regex;
        if (!countOnly && !RequireEditable())
            return;

        if (countOnly)
        {
            ReplaceMatches(regex, range, all, null, out var matches, out var lines, out _);
            if (matches == 0 && !ignoreErrors)
                throw new ExException($"Pattern not found: {pattern}");
            if (matches > 0)
                Host.ShowMessage($"{matches} {(matches == 1 ? "match" : "matches")} on {lines} {(lines == 1 ? "line" : "lines")}");
            return;
        }

        var parts = ParseReplacement(replacement);
        int substitutions = 0, changedLines = 0, lastLine = -1;
        AsOneChange(() =>
        {
            ReplaceMatches(regex, range, all, parts, out substitutions, out changedLines, out lastLine);
            if (substitutions > 0)
            {
                if (!_inGlobal)
                    _marks['\''] = _cursor;
                MoveTo(new(lastLine, VimText.FirstNonBlank(Line(lastLine))));
            }
        });

        if (substitutions == 0)
        {
            if (!ignoreErrors)
                throw new ExException($"Pattern not found: {pattern}");
            return;
        }

        if (substitutions > 2 && !_inGlobal)
            Host.ShowMessage($"{substitutions} substitutions on {changedLines} {(changedLines == 1 ? "line" : "lines")}");
    }

    /// <summary>Replaces (or with no <paramref name="parts"/>, counts) matches on each line of the range.</summary>
    private void ReplaceMatches(Regex regex, (int Start, int End) range, bool all, List<ReplacementPart>? parts,
        out int substitutions, out int changedLines, out int lastLine)
    {
        substitutions = 0;
        changedLines = 0;
        lastLine = -1;
        var end2 = range.End;
        for (var line = range.Start; line <= end2; line++)
        {
            var text = Line(line);
            var builder = new StringBuilder();
            var position = 0;
            var found = 0;
            foreach (var match in VimMatches(regex, text, all))
            {
                found++;
                if (parts is not null)
                    builder.Append(text, position, match.Index - position).Append(Expand(parts, match));
                position = match.Index + match.Length;
            }

            if (found == 0)
                continue;
            substitutions += found;
            changedLines++;
            lastLine = line;
            if (parts is null)
                continue;

            builder.Append(text, position, text.Length - position);
            var replaced = builder.ToString();
            ReplaceText(new(line, 0), new(line, text.Length), replaced);
            var added = replaced.Count(c => c == '\n');
            line += added;
            end2 += added;
            lastLine = line;
        }
    }

    /// <summary>
    /// The matches :s replaces, following Vim: an empty match right where the previous match ended doesn't count, and
    /// a match that reaches the end of the line is the last.
    /// </summary>
    private static IEnumerable<Match> VimMatches(Regex regex, string text, bool all)
    {
        var column = 0;
        var previousEnd = -1;
        while (true)
        {
            var match = regex.Match(text, column);
            if (!match.Success)
                yield break;
            if (match.Length == 0 && match.Index == column && column == previousEnd)
            {
                if (column >= text.Length)
                    yield break;
                column = VimText.NextGrapheme(text, column);
                if (column >= text.Length)
                    yield break;
                continue;
            }

            yield return match;
            column = previousEnd = match.Index + match.Length;
            if (!all || column >= text.Length)
                yield break;
        }
    }

    /// <summary>Reads a replacement up to an unescaped delimiter, keeping its escapes for <see cref="ParseReplacement"/>.</summary>
    private static (string Text, int End) ReadReplacement(string text, int start, char delimiter)
    {
        var builder = new StringBuilder();
        var i = start;
        for (; i < text.Length && text[i] != delimiter; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                if (text[i + 1] != delimiter)
                    builder.Append('\\');
                builder.Append(text[++i]);
                continue;
            }

            builder.Append(text[i]);
        }

        return (builder.ToString(), i);
    }

    // In a replacement, an unescaped ~ stands for the previous replacement.
    private string ExpandTilde(string replacement)
    {
        if (!replacement.Contains('~'))
            return replacement;
        var builder = new StringBuilder();
        for (var i = 0; i < replacement.Length; i++)
        {
            if (replacement[i] == '\\' && i + 1 < replacement.Length)
                builder.Append(replacement[i]).Append(replacement[++i]);
            else if (replacement[i] == '~')
                builder.Append(_lastReplacement ?? "");
            else
                builder.Append(replacement[i]);
        }

        return builder.ToString();
    }

    private abstract record ReplacementPart;

    private sealed record LiteralPart(string Text) : ReplacementPart;

    private sealed record GroupPart(int Group) : ReplacementPart;

    /// <summary>A case change: <c>u</c>/<c>l</c> for the next character, <c>U</c>/<c>L</c> until <c>E</c>.</summary>
    private sealed record CasePart(char Kind) : ReplacementPart;

    private static List<ReplacementPart> ParseReplacement(string replacement)
    {
        var parts = new List<ReplacementPart>();
        var literal = new StringBuilder();
        for (var i = 0; i < replacement.Length; i++)
        {
            var c = replacement[i];
            if (c == '&')
            {
                Flush();
                parts.Add(new GroupPart(0));
                continue;
            }

            if (c != '\\' || i + 1 >= replacement.Length)
            {
                literal.Append(c);
                continue;
            }

            var next = replacement[++i];
            switch (next)
            {
                case >= '0' and <= '9':
                    Flush();
                    parts.Add(new GroupPart(next - '0'));
                    break;
                case 'n' or 'r':
                    literal.Append('\n');
                    break;
                case 't':
                    literal.Append('\t');
                    break;
                case 'u' or 'l' or 'U' or 'L' or 'E' or 'e':
                    Flush();
                    parts.Add(new CasePart(next == 'e' ? 'E' : next));
                    break;
                default:
                    literal.Append(next);
                    break;
            }
        }

        Flush();
        return parts;

        void Flush()
        {
            if (literal.Length > 0)
                parts.Add(new LiteralPart(literal.ToString()));
            literal.Clear();
        }
    }

    private static string Expand(List<ReplacementPart> parts, Match match)
    {
        var builder = new StringBuilder();
        char? once = null;
        char? span = null;
        foreach (var part in parts)
        {
            switch (part)
            {
                case CasePart { Kind: 'u' or 'l' } single:
                    once = single.Kind;
                    break;
                case CasePart { Kind: 'E' }:
                    span = null;
                    break;
                case CasePart casePart:
                    span = casePart.Kind;
                    break;
                case LiteralPart literal:
                    Append(literal.Text);
                    break;
                case GroupPart group:
                    Append(match.Groups[group.Group].Value);
                    break;
            }
        }

        return builder.ToString();

        void Append(string text)
        {
            foreach (var c in text)
            {
                var value = span switch
                {
                    'U' => char.ToUpperInvariant(c),
                    'L' => char.ToLowerInvariant(c),
                    _ => c,
                };
                if (once is { } kind)
                {
                    value = kind == 'u' ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c);
                    once = null;
                }

                builder.Append(value);
            }
        }
    }

    // :global ---------------------------------------------------------------------------------------------------

    private void Global((int Start, int End) range, string argument, bool invert)
    {
        if (_inGlobal)
            throw new ExException("Can't nest :global.");
        if (argument.Length == 0 || char.IsAsciiLetterOrDigit(argument[0]) || argument[0] is '"' or '|' or '\\')
            throw new ExException("Use :g/pattern/command.");

        var delimiter = argument[0];
        var (pattern, end) = ReadDelimited(argument, 1, delimiter);
        if (pattern.Length == 0)
            pattern = _lastPattern ?? throw new ExException("No previous regular expression.");
        var command = end < argument.Length ? argument[(end + 1)..].TrimStart() : "";
        if (command.Length == 0)
            command = "p";

        var regex = Translate(pattern, null);
        _lastPattern = pattern;
        SearchHighlight = regex;
        var targets = new List<int>();
        for (var line = range.Start; line <= range.End; line++)
        {
            if (regex.IsMatch(Line(line)) != invert)
                targets.Add(line);
        }

        if (targets.Count == 0)
            throw new ExException(invert ? $"Pattern found in every line: {pattern}" : $"Pattern not found: {pattern}");

        if (command is "p" or "print")
        {
            Host.ShowMessage($"{targets.Count} matching {(targets.Count == 1 ? "line" : "lines")}");
            return;
        }

        _marks['\''] = _cursor;
        _inGlobal = true;
        string? firstError = null;
        try
        {
            ForEachTrackedLine(targets, () =>
            {
                try
                {
                    RunEx(command);
                }
                catch (ExException error)
                {
                    // Like Vim, a command that fails on one line doesn't stop the others.
                    firstError ??= error.Message;
                }
            });
        }
        finally
        {
            _inGlobal = false;
        }

        if (firstError is not null && !firstError.StartsWith("Pattern not found", StringComparison.Ordinal))
            Host.ShowMessage(firstError);
    }

    // :delete, :yank, :normal, :set ------------------------------------------------------------------------------

    private void DeleteLines((int Start, int End) range, string argument, bool yankOnly)
    {
        var rest = argument.Trim();
        char? register = null;
        if (rest.Length > 0 && !char.IsAsciiDigit(rest[0]))
        {
            if (!IsRegisterName(rest[0].ToString()))
                throw new ExException($"Invalid register: {rest[0]}");
            register = rest[0];
            rest = rest[1..].Trim();
        }

        range = ApplyCount(range, rest);

        var text = string.Join('\n', Enumerable.Range(range.Start, range.End - range.Start + 1).Select(Line)) + "\n";
        if (yankOnly)
        {
            Store(register, new VimRegister(text, VimRegisterKind.Linewise), delete: false);
            return;
        }

        if (!RequireEditable())
            return;

        Store(register, new VimRegister(text, VimRegisterKind.Linewise), delete: true);
        AsOneChange(() =>
        {
            if (range.End < LastLine)
                ReplaceText(new(range.Start, 0), new(range.End + 1, 0), "");
            else if (range.Start > 0)
                ReplaceText(new(range.Start - 1, Line(range.Start - 1).Length), new(range.End, Line(range.End).Length), "");
            else
                ReplaceText(new(0, 0), new(range.End, Line(range.End).Length), "");

            var line = Math.Min(range.Start, LastLine);
            MoveTo(new(line, ColumnForDisplay(line, _preferredColumn)), keepPreferred: true);
        });
    }

    private void Join((int Start, int End)? range, string rest, bool spaces)
    {
        // A single line, or none, joins with the line after it.
        var (start, end) = range ?? (_cursor.Line, _cursor.Line);
        (start, end) = ApplyCount((start, end), rest);
        if (start == end)
            end = start + 1;
        if (end > LastLine)
            return;
        if (!RequireEditable())
            return;

        AsOneChange(() =>
        {
            JoinLines(start, end, spaces);
            MoveTo(new(start, VimText.FirstNonBlank(Line(start))));
        });
    }

    private void Normal((int Start, int End)? range, string keys)
    {
        if (keys.Length == 0)
            throw new ExException("Argument required.");

        if (range is not { } r)
        {
            AsOneChange(() => RunNormalKeys(keys));
            return;
        }

        ForEachTrackedLine([.. Enumerable.Range(r.Start, r.End - r.Start + 1)], () => RunNormalKeys(keys));
    }

    /// <summary>
    /// Runs <paramref name="action"/> with the cursor on each line in turn, as one undo step. Lines are tracked through
    /// the edits, like Vim's marks, so a line an earlier run deleted is skipped.
    /// </summary>
    private void ForEachTrackedLine(List<int> lines, Action action)
    {
        _trackedLines.Add(lines);
        try
        {
            AsOneChange(() =>
            {
                for (var i = 0; i < lines.Count; i++)
                {
                    if (lines[i] < 0 || lines[i] > LastLine)
                        continue;
                    _cursor = new(lines[i], 0);
                    action();
                }
            });
        }
        finally
        {
            _trackedLines.Remove(lines);
        }
    }

    // Like Vim, :normal finishes an incomplete command as if Esc were typed.
    private void RunNormalKeys(string keys)
    {
        foreach (var c in keys)
        {
            var key = c switch
            {
                ' ' => "<Space>",
                '<' => "<lt>",
                _ => c.ToString(),
            };
            if (!Handle(key) && Mode is VimMode.Insert or VimMode.Replace)
                InsertText(c.ToString());
        }

        if (_search is not null)
            _search = null;
        if (Mode is VimMode.Insert or VimMode.Replace || IsVisual)
            Handle("<Esc>");
        if (_keys.Count > 0)
            _keys.Clear();
    }

    private void Set(string argument)
    {
        var settings = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (settings.Length == 0)
        {
            Host.ShowMessage(DescribeOptions());
            return;
        }

        foreach (var setting in settings)
        {
            var separator = setting.IndexOfAny(['=', ':']);
            var name = separator >= 0 ? setting[..separator] : setting.TrimEnd('?', '!');
            var value = separator >= 0 ? setting[(separator + 1)..] : null;
            var query = setting.EndsWith('?');
            var toggle = setting.EndsWith('!');
            bool? flag = true;
            if (value is null && !query && !toggle)
            {
                if (name.StartsWith("no", StringComparison.Ordinal) && IsBooleanOption(name[2..]))
                {
                    name = name[2..];
                    flag = false;
                }
                else if (name.StartsWith("inv", StringComparison.Ordinal) && IsBooleanOption(name[3..]))
                {
                    name = name[3..];
                    toggle = true;
                }
            }

            switch (name)
            {
                case "ignorecase" or "ic":
                    Options.IgnoreCase = SetBoolean(Options.IgnoreCase, "ignorecase");
                    break;
                case "smartcase" or "scs":
                    Options.SmartCase = SetBoolean(Options.SmartCase, "smartcase");
                    break;
                case "wrapscan" or "ws":
                    Options.WrapScan = SetBoolean(Options.WrapScan, "wrapscan");
                    break;
                case "expandtab" or "et":
                    Options.ExpandTab = SetBoolean(Options.ExpandTab, "expandtab");
                    break;
                case "shiftwidth" or "sw":
                    Options.ShiftWidth = SetNumber(Options.ShiftWidth, "shiftwidth", allowZero: true);
                    break;
                case "tabstop" or "ts":
                    Options.TabStop = SetNumber(Options.TabStop, "tabstop", allowZero: false);
                    break;
                default:
                    throw new ExException($"Unknown option: {name}");
            }

            bool SetBoolean(bool current, string fullName)
            {
                if (value is not null)
                    throw new ExException($"Invalid argument: {setting}");
                if (query)
                {
                    Host.ShowMessage(current ? fullName : "no" + fullName);
                    return current;
                }

                return toggle ? !current : flag!.Value;
            }

            int SetNumber(int current, string fullName, bool allowZero)
            {
                if (value is null)
                {
                    if (!query && flag == false)
                        throw new ExException($"Invalid argument: {setting}");
                    Host.ShowMessage($"{fullName}={current}");
                    return current;
                }

                if (!int.TryParse(value, out var number) || number < (allowZero ? 0 : 1) || number > 64)
                    throw new ExException($"Invalid argument: {setting}");
                return number;
            }
        }
    }

    private static bool IsBooleanOption(string name) =>
        name is "ignorecase" or "ic" or "smartcase" or "scs" or "wrapscan" or "ws" or "expandtab" or "et";

    private string DescribeOptions() =>
        $"{(Options.IgnoreCase ? "" : "no")}ignorecase {(Options.SmartCase ? "" : "no")}smartcase "
        + $"{(Options.WrapScan ? "" : "no")}wrapscan {(Options.ExpandTab ? "" : "no")}expandtab "
        + $"shiftwidth={Options.ShiftWidth} tabstop={Options.TabStop}";
}
