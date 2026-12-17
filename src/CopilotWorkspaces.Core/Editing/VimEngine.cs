namespace CopilotWorkspaces.Core.Editing;

/// <summary>
/// A modal editing engine with Vim semantics over an <see cref="IVimBuffer"/>. Keys arrive in Vim notation
/// (<c>d</c>, <c>&lt;Esc&gt;</c>, <c>&lt;C-r&gt;</c>); typed text arrives through <see cref="InsertText"/>.
/// The supported subset is listed in docs/vim.md.
/// </summary>
public sealed partial class VimEngine
{
    private readonly List<string> _keys = [];
    private readonly Dictionary<char, VimRegister> _registers = [];
    private readonly Dictionary<char, VimPosition> _marks = [];
    private VimPosition _cursor;
    private VimPosition _anchor;
    private int _preferredColumn;
    private bool _replaying;

    public VimEngine(IVimBuffer buffer, IVimHost host, VimOptions? options = null)
    {
        Buffer = buffer;
        Host = host;
        Options = options ?? new VimOptions();
    }

    public IVimBuffer Buffer { get; }
    public IVimHost Host { get; }
    public VimOptions Options { get; }
    public VimMode Mode { get; private set; }

    /// <summary>Raised when the mode, cursor, selection, or pending command changes.</summary>
    public event Action? StateChanged;

    public VimPosition Cursor
    {
        get => _cursor;
        set
        {
            _cursor = Clamp(value, Mode is VimMode.Insert or VimMode.Replace);
            _preferredColumn = DisplayColumn(_cursor);
            StateChanged?.Invoke();
        }
    }

    /// <summary>The other end of the Visual selection.</summary>
    public VimPosition Anchor => _anchor;

    public bool IsVisual => Mode is VimMode.Visual or VimMode.VisualLine or VimMode.VisualBlock;

    /// <summary>True while a command is partly typed, so the next keys belong to the engine.</summary>
    public bool IsPending => _keys.Count > 0 || _search is not null || _insertRegister || _pendingClipboard;

    /// <summary>The keys typed so far for a pending command, for showcmd-style display.</summary>
    public string PendingKeys => string.Concat(_keys);

    /// <summary>The selected range in Visual mode, from the start to the end (inclusive for characterwise).</summary>
    public (VimPosition Start, VimPosition End) Selection => (VimPosition.Min(_anchor, _cursor), VimPosition.Max(_anchor, _cursor));

    /// <summary>Handles one key; false means the engine has no use for it and the host may.</summary>
    public bool Handle(string key)
    {
        if (_pendingClipboard && key is "<Esc>" or "<C-c>")
        {
            CancelClipboard();
            StateChanged?.Invoke();
            return true;
        }

        if (_search is not null)
            return HandleSearchKey(key);

        if (Mode is VimMode.Insert or VimMode.Replace)
            return HandleInsertKey(key);

        _keys.Add(key);
        var result = IsVisual ? ExecuteVisual() : ExecuteNormal();
        if (result == Parse.NeedMore)
        {
            StateChanged?.Invoke();
            return true;
        }

        var consumed = result == Parse.Done || _keys.Count > 1;
        _keys.Clear();
        StateChanged?.Invoke();
        return consumed;
    }

    /// <summary>Clears any partly typed command, as Esc does.</summary>
    public void Cancel()
    {
        _keys.Clear();
        _search = null;
        _insertRegister = false;
        CancelClipboard();
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Returns to Normal mode without finishing anything: closes an open Insert session's undo step as it is, leaves
    /// Visual mode, and drops partly typed commands. Hosts call it when they stop editing, or the text becomes
    /// read-only.
    /// </summary>
    public void Reset()
    {
        _keys.Clear();
        _search = null;
        _insertRegister = false;
        CancelClipboard();
        if (IsVisual)
            ExitVisual();
        if (Mode is VimMode.Insert or VimMode.Replace)
        {
            Mode = VimMode.Normal;
            CloseInsertChange();
        }

        _cursor = Clamp(_cursor, allowEnd: false);
        StateChanged?.Invoke();
    }

    private void CancelClipboard()
    {
        _clipboardRequest++;
        _pendingClipboard = false;
    }

    public VimRegister GetRegister(char name) =>
        _registers.GetValueOrDefault(char.ToLowerInvariant(name == '"' ? Unnamed : name), VimRegister.Empty);

    public void SetRegister(char name, VimRegister value) => _registers[char.ToLowerInvariant(name)] = value;

    private enum Parse
    {
        NeedMore,
        Done,
        Invalid,
    }

    private const char Unnamed = '"';

    private string Line(int line) => Buffer.GetLine(line);

    private string CurrentLine => Buffer.GetLine(_cursor.Line);

    private int LastLine => Buffer.LineCount - 1;

    /// <summary>Keeps a position inside the text; Normal mode can't rest past the last character.</summary>
    private VimPosition Clamp(VimPosition position, bool allowEnd)
    {
        var line = Math.Clamp(position.Line, 0, LastLine);
        var text = Line(line);
        var column = Math.Clamp(position.Column, 0, text.Length);
        column = VimText.GraphemeStart(text, column);
        if (!allowEnd && column >= text.Length)
            column = VimText.LastGrapheme(text);
        return new(line, column);
    }

    private void MoveTo(VimPosition position, bool keepPreferred = false)
    {
        _cursor = Clamp(position, Mode is VimMode.Insert or VimMode.Replace || IsVisual);
        if (!keepPreferred)
            _preferredColumn = DisplayColumn(_cursor);
    }

    /// <summary>The screen column, counting graphemes and expanding tabs, used to keep j/k in a column.</summary>
    private int DisplayColumn(VimPosition position)
    {
        var text = Line(position.Line);
        var column = 0;
        foreach (var start in VimText.GraphemeStarts(text))
        {
            if (start >= position.Column || start >= text.Length)
                break;
            column = text[start] == '\t' ? (column / Options.TabStop + 1) * Options.TabStop : column + 1;
        }

        return column;
    }

    private int ColumnForDisplay(int line, int display)
    {
        var text = Line(line);
        var column = 0;
        var starts = VimText.GraphemeStarts(text);
        for (var i = 0; i < starts.Length - 1; i++)
        {
            var next = text[starts[i]] == '\t' ? (column / Options.TabStop + 1) * Options.TabStop : column + 1;
            if (next > display)
                return starts[i];
            column = next;
        }

        return text.Length;
    }

    private bool RequireEditable()
    {
        if (!Buffer.IsReadOnly)
            return true;

        Host.ShowMessage("This text is read-only.");
        return false;
    }

    private void Fail() => _keys.Clear();

    // Line numbers that :global and :normal still have to visit, kept pointing at the same lines as edits happen.
    private readonly List<List<int>> _trackedLines = [];

    /// <summary>Edits the buffer, moving tracked line numbers past the change and dropping the ones it deletes.</summary>
    private void ReplaceText(VimPosition start, VimPosition end, string text)
    {
        Buffer.Replace(start, end, text);
        if (_trackedLines.Count == 0)
            return;

        var added = text.Count(c => c == '\n');
        // Whole lines replaced (or lines inserted before a line) delete the lines in the range; an edit that starts
        // mid-line keeps its first line and deletes the lines it joins into it.
        var wholeLines = start.Column == 0 && end.Column == 0 && (end.Line > start.Line || text.EndsWith('\n'));
        var firstDeleted = wholeLines ? start.Line : start.Line + 1;
        var removed = end.Line - start.Line;
        foreach (var lines in _trackedLines)
        {
            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (line < firstDeleted)
                    continue;
                lines[i] = line < end.Line + (wholeLines ? 0 : 1) ? -1 : line + added - removed;
            }
        }
    }

    // Registers ------------------------------------------------------------------------------------------------

    private static bool IsRegisterName(string key) => key.Length == 1 && (char.IsAsciiLetterOrDigit(key[0]) || key[0] is '"' or '-' or '_' or '+' or '*' or '.' or '/' or ':');

    /// <summary>Stores yanked or deleted text the way Vim does: the named register, or "0 for yanks and "1-"9 or "- for
    /// deletes, and always the unnamed register.</summary>
    private void Store(char? register, VimRegister value, bool delete, bool forceNumbered = false)
    {
        var name = register ?? Unnamed;
        if (name == '_')
            return;

        if (name is '+' or '*')
        {
            Host.SetClipboard(value.Text, value.Kind == VimRegisterKind.Linewise);
            _lastClipboard = value;
            _registers[name] = value;
            _registers[Unnamed] = value;
            return;
        }

        if (char.IsAsciiLetterUpper(name))
        {
            var lower = char.ToLowerInvariant(name);
            var existing = _registers.GetValueOrDefault(lower, VimRegister.Empty);
            var kind = existing.Kind == VimRegisterKind.Linewise || value.Kind == VimRegisterKind.Linewise
                ? VimRegisterKind.Linewise : VimRegisterKind.Characterwise;
            var joined = existing.Kind == VimRegisterKind.Linewise && value.Kind != VimRegisterKind.Linewise
                ? existing.Text + value.Text + "\n"
                : existing.Kind != VimRegisterKind.Linewise && value.Kind == VimRegisterKind.Linewise && existing.Text.Length > 0
                    ? existing.Text + "\n" + value.Text
                    : existing.Text + value.Text;
            value = new(joined, kind);
            name = lower;
        }

        if (name != Unnamed)
        {
            _registers[name] = value;
            _registers[Unnamed] = value;
            return;
        }

        _registers[Unnamed] = value;
        if (Options.UseSystemClipboard)
        {
            Host.SetClipboard(value.Text, value.Kind == VimRegisterKind.Linewise);
            _lastClipboard = value;
        }
        if (!delete)
        {
            _registers['0'] = value;
            return;
        }

        if (value.Kind == VimRegisterKind.Linewise || value.Text.Contains('\n') || forceNumbered)
        {
            for (var i = '9'; i > '1'; i--)
            {
                if (_registers.TryGetValue((char)(i - 1), out var older))
                    _registers[i] = older;
            }

            _registers['1'] = value;
        }
        else
        {
            _registers['-'] = value;
        }
    }

    /// <summary>Reads a register for a put; the clipboard registers may answer later.</summary>
    private void Fetch(char? register, Action<VimRegister?> received)
    {
        var name = char.ToLowerInvariant(register ?? Unnamed);
        var unnamed = name == Unnamed ? _registers.GetValueOrDefault(Unnamed) : null;
        if (name == Unnamed && Options.UseSystemClipboard)
            name = '+';
        if (name is '+' or '*')
        {
            _pendingClipboard = true;
            var request = ++_clipboardRequest;
            Host.ReadClipboard(text =>
            {
                // Escape, Reset, or a newer request abandons this one.
                if (request != _clipboardRequest)
                    return;
                _pendingClipboard = false;
                text = text?.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
                // Text this engine put on the clipboard keeps its kind, such as a blockwise yank.
                var value = text is null ? unnamed
                    : _lastClipboard is { } last && last.Text == text ? last
                    : text.EndsWith('\n') ? new(text, VimRegisterKind.Linewise) : new(text, VimRegisterKind.Characterwise);
                if (value is not null && RequireEditable())
                    received(value);
                StateChanged?.Invoke();
            });
            return;
        }

        received(name == '_' ? null : _registers.GetValueOrDefault(name));
    }

    private bool _pendingClipboard;
    private VimRegister? _lastClipboard;
    private int _clipboardRequest;
}
