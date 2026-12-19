namespace CopilotWorkspaces.Core.Editing;

/// <summary>A position in a <see cref="IVimBuffer"/>: a zero-based line and a UTF-16 column within it.</summary>
public readonly record struct VimPosition(int Line, int Column) : IComparable<VimPosition>
{
    public int CompareTo(VimPosition other) => Line != other.Line ? Line.CompareTo(other.Line) : Column.CompareTo(other.Column);

    public static bool operator <(VimPosition left, VimPosition right) => left.CompareTo(right) < 0;
    public static bool operator >(VimPosition left, VimPosition right) => left.CompareTo(right) > 0;
    public static bool operator <=(VimPosition left, VimPosition right) => left.CompareTo(right) <= 0;
    public static bool operator >=(VimPosition left, VimPosition right) => left.CompareTo(right) >= 0;

    public static VimPosition Min(VimPosition left, VimPosition right) => left <= right ? left : right;
    public static VimPosition Max(VimPosition left, VimPosition right) => left >= right ? left : right;
}

public enum VimMode
{
    Normal,
    Insert,
    Visual,
    VisualLine,
    VisualBlock,
    Replace,
}

/// <summary>The text a <see cref="VimEngine"/> edits. Lines exclude their line breaks.</summary>
public interface IVimBuffer
{
    int LineCount { get; }

    string GetLine(int line);

    /// <summary>True when the text can't be edited; editing commands report that instead of changing it.</summary>
    bool IsReadOnly { get; }

    /// <summary>Replaces the text from <paramref name="start"/> up to (not including) <paramref name="end"/>.</summary>
    void Replace(VimPosition start, VimPosition end, string text);

    /// <summary>Groups the edits made until disposal into one undo step that restores <paramref name="caret"/>.</summary>
    IDisposable BeginChange(VimPosition caret);

    /// <summary>Sets the caret the open change restores on redo.</summary>
    void SetChangeCaret(VimPosition caret);

    /// <summary>Undoes one step, reporting the caret it recorded, if any; false when there's nothing to undo.</summary>
    bool Undo(out VimPosition? caret);

    /// <summary>Redoes one step, reporting the caret it recorded, if any; false when there's nothing to redo.</summary>
    bool Redo(out VimPosition? caret);
}

/// <summary>What the engine needs from the surface around it.</summary>
public interface IVimHost
{
    /// <summary>Writes the system clipboard (the <c>+</c> and <c>*</c> registers).</summary>
    void SetClipboard(string text, bool linewise);

    /// <summary>Reads the system clipboard and passes its text, or null, to <paramref name="received"/>; may complete later.</summary>
    void ReadClipboard(Action<string?> received);

    void ShowMessage(string message);

    /// <summary>Moves by displayed (wrapped) lines for <c>gj</c>/<c>gk</c>, or returns null to move by text lines.</summary>
    VimPosition? MoveByDisplayLines(VimPosition from, int lines, int preferredColumn) => null;

    /// <summary>The first and last text lines on screen, for <c>H</c>, <c>M</c>, <c>L</c>, and scrolling.</summary>
    (int First, int Last) VisibleLines => (0, int.MaxValue);

    /// <summary>Scrolls by <paramref name="lines"/> without moving the cursor (<c>&lt;C-e&gt;</c>, <c>&lt;C-y&gt;</c>).</summary>
    void Scroll(int lines)
    {
    }

    /// <summary>Scrolls so <paramref name="line"/> is at the top, middle, or bottom (<c>zt</c>, <c>zz</c>, <c>zb</c>).</summary>
    void ScrollTo(int line, VimScrollAnchor anchor)
    {
    }

    /// <summary>Runs an ex command the engine doesn't implement, such as <c>:w</c>; false reports it as unknown.</summary>
    bool RunCommand(VimCommand command) => false;

    /// <summary>
    /// Formats whole lines for <c>gq</c>, as Neovim's <c>formatexpr</c> does with a language server; false when
    /// nothing formats this text.
    /// </summary>
    bool FormatLines(int first, int last) => false;
}

public enum VimScrollAnchor
{
    Top,
    Middle,
    Bottom,
}

/// <summary>Settings that change how commands behave. Defaults follow the user's Neovim configuration.</summary>
public sealed class VimOptions
{
    public int ShiftWidth { get; set; } = 4;
    public int TabStop { get; set; } = 4;
    public bool ExpandTab { get; set; } = true;
    public bool IgnoreCase { get; set; }
    public bool SmartCase { get; set; }
    public bool WrapScan { get; set; } = true;

    /// <summary>Normal-mode <c>;</c> opens the command line, as the user's Neovim configuration maps it.</summary>
    public bool SemicolonOpensCommandLine { get; set; }

    /// <summary>Yanks, deletes, and puts without a register use the system clipboard too, like <c>clipboard=unnamedplus</c>.</summary>
    public bool UseSystemClipboard { get; set; }

    /// <summary>
    /// <c>Ctrl+V</c> pastes the system clipboard in every mode instead of starting Visual block mode, as editors
    /// outside Vim do. Hosts with their own paste leave it off.
    /// </summary>
    public bool CtrlVPastes { get; set; }
}

/// <summary>The contents of a register.</summary>
public sealed record VimRegister(string Text, VimRegisterKind Kind)
{
    public static VimRegister Empty { get; } = new("", VimRegisterKind.Characterwise);
}

public enum VimRegisterKind
{
    Characterwise,
    Linewise,
    Blockwise,
}
