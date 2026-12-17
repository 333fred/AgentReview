using System.Globalization;
using System.Text;

namespace CopilotWorkspaces.Core.Editing;

/// <summary>Text rules shared by motions: grapheme boundaries and Vim's character classes.</summary>
internal static class VimText
{
    [ThreadStatic]
    private static string? s_cachedLine;

    [ThreadStatic]
    private static int[]? s_cachedStarts;

    /// <summary>The start of every grapheme in <paramref name="line"/>, followed by the line's length.</summary>
    public static int[] GraphemeStarts(string line)
    {
        if (ReferenceEquals(line, s_cachedLine) && s_cachedStarts is { } cached)
            return cached;

        var starts = new List<int>(line.Length + 1);
        var index = 0;
        while (index < line.Length)
        {
            starts.Add(index);
            index += Math.Max(1, StringInfo.GetNextTextElementLength(line, index));
        }

        starts.Add(line.Length);
        s_cachedLine = line;
        return s_cachedStarts = starts.ToArray();
    }

    /// <summary>The start of the grapheme containing <paramref name="column"/>.</summary>
    public static int GraphemeStart(string line, int column)
    {
        if (column <= 0)
            return 0;
        if (column >= line.Length)
            return line.Length;

        var starts = GraphemeStarts(line);
        var index = Array.BinarySearch(starts, column);
        return index >= 0 ? column : starts[~index - 1];
    }

    public static int NextGrapheme(string line, int column)
    {
        if (column >= line.Length)
            return line.Length;

        var starts = GraphemeStarts(line);
        var index = Array.BinarySearch(starts, column);
        return starts[(index >= 0 ? index : ~index - 1) + 1];
    }

    public static int PreviousGrapheme(string line, int column)
    {
        if (column <= 0)
            return 0;

        var starts = GraphemeStarts(line);
        var index = Array.BinarySearch(starts, Math.Min(column, line.Length));
        return starts[Math.Max(0, (index >= 0 ? index : ~index) - 1)];
    }

    /// <summary>The column of the last grapheme, where Normal mode puts the cursor at the end of a line.</summary>
    public static int LastGrapheme(string line) => line.Length == 0 ? 0 : PreviousGrapheme(line, line.Length);

    public static int GraphemeCount(string line) => GraphemeStarts(line).Length - 1;

    /// <summary>Vim's character class: 0 for blanks, 1 for punctuation, 2 for keyword characters, and more for scripts
    /// such as CJK and emoji that form words of their own.</summary>
    public static int Class(string line, int column)
    {
        if (column >= line.Length)
            return 0;

        var rune = Rune.GetRuneAt(line, column);
        var value = rune.Value;
        if (value is ' ' or '\t' or 0x3000 or 0xA0)
            return 0;
        if (value < 0x100)
            return char.IsAsciiLetterOrDigit((char)value) || value == '_' || value >= 0xC0 ? 2 : 1;

        switch (value)
        {
            case >= 0x3040 and <= 0x309F:
                return 0x3040;
            case >= 0x30A0 and <= 0x30FF:
                return 0x30A0;
            case >= 0x4E00 and <= 0x9FFF or >= 0x3400 and <= 0x4DBF:
                return 0x4E00;
            case >= 0xAC00 and <= 0xD7A3:
                return 0xAC00;
            case >= 0x1F000 and <= 0x1FAFF or >= 0x2600 and <= 0x27BF:
                return 3;
        }

        return Rune.GetUnicodeCategory(rune) switch
        {
            UnicodeCategory.SpaceSeparator => 0,
            UnicodeCategory.ConnectorPunctuation or UnicodeCategory.DashPunctuation or UnicodeCategory.OpenPunctuation
                or UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation
                or UnicodeCategory.FinalQuotePunctuation or UnicodeCategory.OtherPunctuation
                or UnicodeCategory.MathSymbol or UnicodeCategory.CurrencySymbol or UnicodeCategory.ModifierSymbol
                or UnicodeCategory.OtherSymbol => 1,
            _ => 2,
        };
    }

    public static bool IsBlank(string line, int column) => column < line.Length && line[column] is ' ' or '\t';

    /// <summary>The column of the first non-blank character, or the end of the line.</summary>
    public static int FirstNonBlank(string line)
    {
        var column = 0;
        while (column < line.Length && line[column] is ' ' or '\t')
            column++;
        return column;
    }

    public static bool IsKeyword(string line, int column) => Class(line, column) >= 2;
}
