using Avalonia.Controls;
using Avalonia.Input;
using AgentReview.Desktop.Input;

namespace AgentReview.Desktop.Tests;

internal static class KeyInput
{
    /// <summary>Raises key presses for a Vim-notation sequence such as <c>\ca</c> or <c>&lt;C-b&gt;</c> on <paramref name="source"/>.</summary>
    public static void Send(Control source, string keys)
    {
        foreach (var key in VimKeys.Parse(keys))
        {
            var (physical, modifiers, symbol) = Translate(key);
            source.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = physical,
                KeyModifiers = modifiers,
                KeySymbol = symbol,
                Source = source,
            });
        }
    }

    /// <summary>Raises text input, as typing printable characters does after their key presses.</summary>
    public static void Type(Control source, string text) =>
        source.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = text, Source = source });

    /// <summary>Feeds keys to a window's router directly, for controls an unshown window hasn't connected to its root yet.</summary>
    public static void Route(TopLevel window, Control source, string keys)
    {
        var router = KeyRouter.For(window);
        foreach (var key in VimKeys.Parse(keys))
            router.Handle(key, source, KeyMode.Normal);
    }

    private static (Key Key, KeyModifiers Modifiers, string? Symbol) Translate(string key)
    {
        if (key.Length == 1)
            return (char.IsAsciiLetter(key[0]) ? Key.A + (char.ToLowerInvariant(key[0]) - 'a') : Key.OemBackslash,
                char.IsAsciiLetterUpper(key[0]) ? KeyModifiers.Shift : KeyModifiers.None, key);

        var inner = key[1..^1];
        var modifiers = KeyModifiers.None;
        while (inner.Length > 2 && inner[1] == '-')
        {
            modifiers |= inner[0] switch { 'C' => KeyModifiers.Control, 'M' => KeyModifiers.Alt, _ => KeyModifiers.Shift };
            inner = inner[2..];
        }

        var physical = inner switch
        {
            "CR" => Key.Enter,
            "Esc" => Key.Escape,
            "BS" => Key.Back,
            "Space" => Key.Space,
            "Up" => Key.Up,
            "Down" => Key.Down,
            "Left" => Key.Left,
            _ when inner.Length == 1 && char.IsAsciiLetter(inner[0]) => Key.A + (char.ToLowerInvariant(inner[0]) - 'a'),
            _ => throw new ArgumentException($"Unsupported key {key}.", nameof(key)),
        };
        return (physical, modifiers, null);
    }
}
