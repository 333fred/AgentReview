using System.Text;
using Avalonia.Input;

namespace CopilotWorkspaces.Desktop.Input;

/// <summary>
/// Converts key presses to Vim key notation (<c>j</c>, <c>G</c>, <c>\</c>, <c>&lt;C-s&gt;</c>, <c>&lt;M-h&gt;</c>), and
/// mapping strings to sequences of those keys.
/// </summary>
internal static class VimKeys
{
    /// <summary>
    /// The notation for a key press, or null for keys that are only modifiers. Printable keys use the character the
    /// layout produced, so <c>,</c>, <c>;</c>, and <c>\</c> match on any layout. When no character is reported, as in
    /// headless input, a US layout is assumed.
    /// </summary>
    public static string? From(Key key, KeyModifiers modifiers, string? symbol)
    {
        if (key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LWin or Key.RWin or Key.None or Key.ImeProcessed or Key.DeadCharProcessed)
            return null;

        // Meta chords belong to the system and the app's native shortcuts, not to Vim bindings.
        if (modifiers.HasFlag(KeyModifiers.Meta))
            return null;

        var printable = symbol is { Length: > 0 } && !char.IsControl(symbol, 0) ? symbol : null;
        // AltGr reports Ctrl+Alt; the character it produced is the key the user meant.
        if (printable is not null && modifiers.HasFlag(KeyModifiers.Control) && modifiers.HasFlag(KeyModifiers.Alt))
            modifiers &= ~(KeyModifiers.Control | KeyModifiers.Alt);

        var shift = modifiers.HasFlag(KeyModifiers.Shift);
        var control = modifiers.HasFlag(KeyModifiers.Control);
        var alt = modifiers.HasFlag(KeyModifiers.Alt);
        if (s_named.GetValueOrDefault(key) is { } name)
            return Wrap(name, control, alt, shift);

        if (!control && !alt)
        {
            return (printable ?? Fallback(key, shift)) switch
            {
                null => null,
                " " => "<Space>",
                "<" => "<lt>",
                var text => text,
            };
        }

        // Ctrl and Alt name the unshifted key, as Vim does; Shift stays explicit.
        var baseKey = Fallback(key, shift: false) ?? printable?.ToLowerInvariant();
        return baseKey is null ? null : Wrap(baseKey == " " ? "Space" : baseKey, control, alt, shift);
    }

    public static string? From(KeyEventArgs args) => From(args.Key, args.KeyModifiers, args.KeySymbol);

    /// <summary>Splits a mapping such as <c>\ca</c> or <c>&lt;C-w&gt;j</c> into its keys.</summary>
    public static IReadOnlyList<string> Parse(string keys)
    {
        var result = new List<string>();
        for (var i = 0; i < keys.Length; i++)
        {
            var end = keys[i] == '<' ? keys.IndexOf('>', i + 2) : -1;
            if (end > 0)
            {
                result.Add(Canonical(keys[i..(end + 1)]));
                i = end;
            }
            else
            {
                result.Add(keys[i] == ' ' ? "<Space>" : keys[i].ToString());
            }
        }

        return result;
    }

    /// <summary>Keys as they read in hints, with named keys spelled the way people say them.</summary>
    public static string Display(IEnumerable<string> keys)
    {
        var builder = new StringBuilder();
        foreach (var key in keys)
            builder.Append(key switch { "<lt>" => "<", "<Space>" => "Space", "<CR>" => "Enter", "<Esc>" => "Esc", _ => key });
        return builder.ToString();
    }

    private static string Canonical(string token)
    {
        var inner = token[1..^1];
        if (inner.Equals("lt", StringComparison.OrdinalIgnoreCase))
            return "<lt>";

        // <c-S-v> and <C-s-v> are the same key; normalize modifier case and order.
        var parts = inner.Split('-');
        if (parts.Length == 1)
            return $"<{NamedCase(inner)}>";

        var (control, alt, shift) = (false, false, false);
        foreach (var modifier in parts[..^1])
        {
            switch (modifier.ToUpperInvariant())
            {
                case "C":
                    control = true;
                    break;
                case "M" or "A":
                    alt = true;
                    break;
                case "S":
                    shift = true;
                    break;
            }
        }

        var name = parts[^1].Length == 0 ? "-" : parts[^1];
        return Wrap(name.Length == 1 ? name.ToLowerInvariant() : NamedCase(name), control, alt, shift);
    }

    private static string NamedCase(string name) => name.Equals("Space", StringComparison.OrdinalIgnoreCase) ? "Space"
        : s_named.Values.FirstOrDefault(known => known.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name;

    private static string Wrap(string name, bool control, bool alt, bool shift)
    {
        if (!control && !alt && !shift)
            return name.Length == 1 ? name : $"<{name}>";

        return $"<{(control ? "C-" : "")}{(alt ? "M-" : "")}{(shift ? "S-" : "")}{name}>";
    }

    private static readonly Dictionary<Key, string> s_named = new()
    {
        [Key.Escape] = "Esc",
        [Key.Enter] = "CR",
        [Key.Tab] = "Tab",
        [Key.Back] = "BS",
        [Key.Delete] = "Del",
        [Key.Insert] = "Insert",
        [Key.Up] = "Up",
        [Key.Down] = "Down",
        [Key.Left] = "Left",
        [Key.Right] = "Right",
        [Key.Home] = "Home",
        [Key.End] = "End",
        [Key.PageUp] = "PageUp",
        [Key.PageDown] = "PageDown",
        [Key.F1] = "F1",
        [Key.F2] = "F2",
        [Key.F3] = "F3",
        [Key.F4] = "F4",
        [Key.F5] = "F5",
        [Key.F6] = "F6",
        [Key.F7] = "F7",
        [Key.F8] = "F8",
        [Key.F9] = "F9",
        [Key.F10] = "F10",
        [Key.F11] = "F11",
        [Key.F12] = "F12",
    };

    private static string? Fallback(Key key, bool shift) => key switch
    {
        >= Key.A and <= Key.Z => ((char)((shift ? 'A' : 'a') + (key - Key.A))).ToString(),
        >= Key.D0 and <= Key.D9 => shift ? ")!@#$%^&*("[key - Key.D0].ToString() : ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => ((char)('0' + (key - Key.NumPad0))).ToString(),
        Key.Space => " ",
        Key.OemComma => shift ? "<" : ",",
        Key.OemPeriod => shift ? ">" : ".",
        Key.OemSemicolon => shift ? ":" : ";",
        Key.OemQuestion => shift ? "?" : "/",
        Key.OemPipe or Key.OemBackslash => shift ? "|" : "\\",
        Key.OemMinus => shift ? "_" : "-",
        Key.OemPlus => shift ? "+" : "=",
        Key.OemOpenBrackets => shift ? "{" : "[",
        Key.OemCloseBrackets => shift ? "}" : "]",
        Key.OemQuotes => shift ? "\"" : "'",
        Key.OemTilde => shift ? "~" : "`",
        _ => null,
    };
}
