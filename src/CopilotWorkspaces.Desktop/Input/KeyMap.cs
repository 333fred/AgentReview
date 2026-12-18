namespace CopilotWorkspaces.Desktop.Input;

internal enum KeyMode
{
    Normal,

    /// <summary>A text box has focus; only bindings meant to work while typing apply.</summary>
    Insert,
}

/// <summary>What a command is run against.</summary>
/// <param name="Target">The element that declared the binding's context.</param>
/// <param name="Count">The typed count, or 1.</param>
internal readonly record struct KeyRequest(Avalonia.Controls.Control Target, int Count, bool HasCount, KeyRouter Router);

/// <param name="Context">The <see cref="KeyRouter.ContextProperty"/> name the binding applies in.</param>
/// <param name="Run">Runs the command; false means it doesn't apply here, and outer contexts are tried.</param>
/// <param name="TargetType">The element type the binding runs against; other elements with the context don't see it.</param>
internal sealed record KeyBinding(string Context, KeyMode Mode, IReadOnlyList<string> Keys, string Description,
    Type TargetType, Func<KeyRequest, bool> Run);

/// <summary>One entry in a which-key list.</summary>
internal sealed record KeyHint(string Keys, string Description, bool IsGroup);

/// <param name="Prefix">The keys typed so far, or empty when listing every binding.</param>
internal sealed record KeyHints(string Prefix, string? Group, IReadOnlyList<KeyHint> Items);

/// <summary>
/// Every key binding in the app, by context. Surfaces register their own commands; the router and the which-key hints
/// read them from here, so a binding and its description can't drift apart.
/// </summary>
internal static class KeyMap
{
    private static readonly List<KeyBinding> s_bindings = [];
    private static readonly Lock s_gate = new();

    /// <summary>Which-key group names for prefixes, following the user's Neovim configuration.</summary>
    private static readonly Dictionary<string, string> s_groups = new(StringComparer.Ordinal)
    {
        [","] = "Editor",
        [",c"] = "Code",
        ["\\"] = "Git/review",
        ["\\r"] = "Reviews",
        ["\\c"] = "Comments",
        ["\\p"] = "Pull requests",
        ["\\i"] = "Issues",
        ["\\d"] = "Diffs",
        ["\\h"] = "Hunks",
        ["\\g"] = "Git",
        ["\\x"] = "Merge conflicts",
        [",w"] = "Windows",
        ["<C-w>"] = "Windows",
        ["g"] = "Go to",
        ["z"] = "Folds",
    };

    public static IReadOnlyList<KeyBinding> Bindings
    {
        get
        {
            lock (s_gate)
                return s_bindings.ToArray();
        }
    }

    /// <summary>Adds or replaces the binding for <paramref name="keys"/> in <paramref name="context"/>.</summary>
    public static void Map<T>(string context, string keys, string description, Func<T, KeyRequest, bool> run,
        KeyMode mode = KeyMode.Normal) where T : Avalonia.Controls.Control
    {
        var parsed = VimKeys.Parse(keys);
        var binding = new KeyBinding(context, mode, parsed, description, typeof(T),
            request => request.Target is T target && run(target, request));
        lock (s_gate)
        {
            s_bindings.RemoveAll(existing => existing.Context == context && existing.Mode == mode
                && existing.Keys.SequenceEqual(parsed));
            s_bindings.Add(binding);
        }
    }

    public static void Map<T>(string context, string keys, string description, Action<T, KeyRequest> run,
        KeyMode mode = KeyMode.Normal) where T : Avalonia.Controls.Control =>
        Map<T>(context, keys, description, (target, request) =>
        {
            run(target, request);
            return true;
        }, mode);

    public static string? GroupName(IReadOnlyList<string> prefix) => s_groups.GetValueOrDefault(string.Concat(prefix));
}
