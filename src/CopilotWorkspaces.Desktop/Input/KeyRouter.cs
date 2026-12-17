using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CopilotWorkspaces.Desktop.Editor;

namespace CopilotWorkspaces.Desktop.Input;

/// <summary>
/// Resolves key presses in one window against <see cref="KeyMap"/>, Vim-style: counts, multi-key sequences, and the
/// innermost focused context first. Elements opt in with <see cref="ContextProperty"/>.
/// </summary>
internal sealed class KeyRouter
{
    /// <summary>Space-separated context names an element provides to the bindings run while focus is inside it.</summary>
    public static readonly AttachedProperty<string?> ContextProperty =
        AvaloniaProperty.RegisterAttached<KeyRouter, Control, string?>("Context");

    private static readonly AttachedProperty<KeyRouter?> RouterProperty =
        AvaloniaProperty.RegisterAttached<KeyRouter, TopLevel, KeyRouter?>("Router");

    /// <summary>
    /// Vim's <c>timeoutlen</c>, or null for <c>notimeout</c>: a sequence then waits, with its hints shown, until it
    /// completes a mapping, can't, or is cancelled with Escape.
    /// </summary>
    public static TimeSpan? Timeout { get; set; }

    private readonly List<string> _pending = [];
    private readonly List<string> _raw = [];
    private IKeySink? _pendingSink;
    private readonly DispatcherTimer _timer;
    private IReadOnlyList<(string Context, Control Target)> _pendingScopes = [];
    private int _count;
    private bool _showingAll;

    static KeyRouter() =>
        KeyMap.Map<TopLevel>("global", ",?", "Show available keymaps", (_, request) => request.Router.ShowAll());

    private KeyRouter(TopLevel top)
    {
        Top = top;
        _timer = new DispatcherTimer();
        _timer.Tick += (_, _) => TimedOut();
        top.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        // A sequence or count belongs to the element it was typed in; moving focus abandons it.
        top.AddHandler(InputElement.GotFocusEvent, (_, _) => Reset(), RoutingStrategies.Bubble, handledEventsToo: true);
        if (top is Window window)
            window.Deactivated += (_, _) => Reset();
    }

    public TopLevel Top { get; }

    private KeyEventArgs? _lastEvent;

    /// <summary>
    /// Also routes keys raised under <paramref name="root"/> before it's connected to the window, as happens while a
    /// window hasn't been shown yet.
    /// </summary>
    public void Listen(Control root) => root.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);

    /// <summary>Raised with the keys that can follow a pending prefix, the full list for <c>,?</c>, or null to hide.</summary>
    public event Action<KeyHints?>? HintsChanged;

    public static void SetContext(Control control, string? context) => control.SetValue(ContextProperty, context);

    public static string? GetContext(Control control) => control.GetValue(ContextProperty);

    /// <summary>The window's router, created on first use.</summary>
    public static KeyRouter For(TopLevel top) => top.GetValue(RouterProperty) ?? Create(top);

    private static KeyRouter Create(TopLevel top)
    {
        var router = new KeyRouter(top);
        top.SetValue(RouterProperty, router);
        return router;
    }

    public bool IsPending => _pending.Count > 0 || _count > 0;

    [ThreadStatic]
    private static KeyEventArgs? s_routed;

    /// <summary>
    /// True when a router already offered this key press to the focused <see cref="IKeySink"/>, so the sink's own
    /// key handler shouldn't run it again.
    /// </summary>
    public static bool WasRouted(KeyEventArgs args) => ReferenceEquals(args, s_routed);

    private void OnKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Handled || ReferenceEquals(args, _lastEvent) || VimKeys.From(args) is not { } key)
            return;

        _lastEvent = args;
        var source = args.Source as Visual ?? Top;
        // Focused buttons keep their native Enter and Space activation.
        if (key is "<CR>" or "<Space>" && _pending.Count == 0 && _count == 0
            && (source as Control)?.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;

        var sink = SinkOf(source);
        var mode = sink?.Mode ?? (IsTextEntry(source) ? KeyMode.Insert : KeyMode.Normal);
        if (mode == KeyMode.Insert && IsPending)
            Reset();

        if (sink is not null)
            s_routed = args;
        if (Handle(key, source, mode, sink))
            args.Handled = true;
    }

    /// <summary>Feeds one key; true when it was consumed.</summary>
    internal bool Handle(string key, Visual source, KeyMode mode) => Handle(key, source, mode, SinkOf(source));

    private bool Handle(string key, Visual source, KeyMode mode, IKeySink? sink)
    {
        // A sink mid-command (an operator, a register, a search) or in Insert mode sees keys before any mapping.
        if (sink is not null && _pending.Count == 0 && _count == 0 && (sink.IsPending || sink.Mode == KeyMode.Insert))
        {
            if (sink.HandleKey(key))
                return true;
            if (sink.Mode != KeyMode.Insert)
                return false;
        }

        var scopes = _pending.Count > 0 ? _pendingScopes : Scopes(source);
        if (_pending.Count == 0)
            _pendingSink = sink;
        if (_showingAll && _pending.Count == 0)
        {
            HideAll();
            if (key == "<Esc>")
                return true;
        }

        if (mode == KeyMode.Normal && _pending.Count == 0 && key.Length == 1 && char.IsAsciiDigit(key[0])
            && (key[0] != '0' || _count > 0) && !StartsAnyBinding(key, scopes, mode))
        {
            _count = Math.Min(_count * 10 + (key[0] - '0'), 99_999);
            _raw.Add(key);
            return true;
        }

        if (key == "<Esc>" && IsPending)
        {
            Reset();
            return true;
        }

        var sequence = new List<string>(_pending) { key };
        var candidates = Candidates(sequence, scopes, mode);
        if (candidates.Count == 0)
        {
            // A mapping that's also the start of a longer one runs once the next key doesn't continue it, which
            // then starts over.
            if (_pending.Count > 0 && Complete(_pending, _pendingScopes) is { Count: > 0 } complete)
            {
                Run(complete);
                Handle(key, source, mode, SinkOf(source));
                return true;
            }

            if (_pendingSink is { } fallback)
                return FeedSink(fallback, key);

            if (_pending.Count == 0)
            {
                _count = 0;
                return false;
            }

            // An unmatched sequence is dropped, as in Vim, and its last key starts over.
            Reset();
            return Handle(key, source, mode, sink);
        }

        if (candidates.Any(candidate => candidate.Binding.Keys.Count > sequence.Count))
        {
            _raw.Add(key);
            _pending.Clear();
            _pending.AddRange(sequence);
            _pendingScopes = scopes;
            _timer.Stop();
            if (Timeout is { } timeout)
            {
                _timer.Interval = timeout;
                _timer.Start();
            }

            HintsChanged?.Invoke(Continuations(sequence, scopes, mode));
            return true;
        }

        _raw.Add(key);
        return Run(candidates);
    }

    private void TimedOut()
    {
        _timer.Stop();
        var candidates = Complete(_pending, _pendingScopes);
        if (candidates.Count > 0)
            Run(candidates);
        else if (_pendingSink is { } sink)
            FeedSink(sink, null);
        else
            Reset();
    }

    private bool Run(List<(KeyBinding Binding, Control Target)> candidates)
    {
        var count = _count;
        var sink = _pendingSink;
        var raw = _raw.ToList();
        Reset();
        foreach (var (binding, target) in candidates)
        {
            if (binding.Run(new(target, Math.Max(count, 1), count > 0, this)))
                return true;
        }

        // Every mapping declined, so the keys are the sink's, as if unmapped.
        return sink is not null && Feed(sink, raw);
    }

    /// <summary>Hands everything typed since the last command, plus <paramref name="key"/>, to the sink.</summary>
    private bool FeedSink(IKeySink sink, string? key)
    {
        var raw = _raw.ToList();
        if (key is not null)
            raw.Add(key);
        Reset();
        return Feed(sink, raw);
    }

    private static bool Feed(IKeySink sink, List<string> keys)
    {
        var handled = false;
        foreach (var key in keys)
            handled = sink.HandleKey(key);
        return handled;
    }

    private static IKeySink? SinkOf(Visual source)
    {
        for (Visual? visual = source; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is IKeySink { IsKeySinkActive: true } sink)
                return sink;
        }

        return null;
    }

    private void Reset()
    {
        _timer.Stop();
        var hadHints = _pending.Count > 0;
        _pending.Clear();
        _raw.Clear();
        _pendingSink = null;
        _pendingScopes = [];
        _count = 0;
        if (hadHints && !_showingAll)
            HintsChanged?.Invoke(null);
    }

    public bool ShowAll()
    {
        var scopes = Scopes(Top.FocusManager?.GetFocusedElement() as Visual ?? Top);
        var items = new List<KeyHint>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (binding, _) in Candidates([], scopes, KeyMode.Normal)
            .Concat(Candidates([], scopes, KeyMode.Insert)))
        {
            var keys = VimKeys.Display(binding.Keys);
            if (seen.Add(keys))
                items.Add(new(keys, binding.Description, false));
        }

        _showingAll = true;
        HintsChanged?.Invoke(new("", null, SortHints(items)));
        return true;
    }

    public bool HideAll()
    {
        if (!_showingAll)
            return false;

        _showingAll = false;
        HintsChanged?.Invoke(null);
        return true;
    }

    private static KeyHints Continuations(List<string> prefix, IReadOnlyList<(string Context, Control Target)> scopes,
        KeyMode mode)
    {
        var items = new List<KeyHint>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (binding, _) in Candidates(prefix, scopes, mode))
        {
            var next = binding.Keys[prefix.Count];
            if (binding.Keys.Count == prefix.Count + 1)
            {
                if (seen.Add(next))
                    items.Add(new(VimKeys.Display([next]), binding.Description, false));
            }
            else if (seen.Add(next))
            {
                var group = KeyMap.GroupName([.. prefix, next]);
                items.Add(new(VimKeys.Display([next]), group ?? "More", true));
            }
        }

        return new(VimKeys.Display(prefix), KeyMap.GroupName(prefix), SortHints(items));
    }

    /// <summary>Which-key order: alphabetical, with a lowercase key before its uppercase one.</summary>
    private static KeyHint[] SortHints(List<KeyHint> items) => items.OrderBy(item => item.Keys, StringComparer.OrdinalIgnoreCase)
        .ThenByDescending(item => item.Keys, StringComparer.Ordinal).ToArray();

    /// <summary>Bindings that start with <paramref name="sequence"/>, innermost context first.</summary>
    private static List<(KeyBinding Binding, Control Target)> Candidates(IReadOnlyList<string> sequence,
        IReadOnlyList<(string Context, Control Target)> scopes, KeyMode mode)
    {
        var bindings = KeyMap.Bindings;
        var result = new List<(KeyBinding, Control)>();
        foreach (var (context, target) in scopes)
        {
            foreach (var binding in bindings)
            {
                if (binding.Context == context && binding.Mode == mode && binding.TargetType.IsInstanceOfType(target)
                    && binding.Keys.Count >= sequence.Count
                    && binding.Keys.Take(sequence.Count).SequenceEqual(sequence))
                    result.Add((binding, target));
            }
        }

        return result;
    }

    private static List<(KeyBinding Binding, Control Target)> Complete(IReadOnlyList<string> sequence,
        IReadOnlyList<(string Context, Control Target)> scopes) =>
        Candidates(sequence, scopes, KeyMode.Normal).Where(candidate => candidate.Binding.Keys.Count == sequence.Count).ToList();

    private static bool StartsAnyBinding(string key, IReadOnlyList<(string Context, Control Target)> scopes, KeyMode mode) =>
        Candidates([key], scopes, mode).Count > 0;

    /// <summary>
    /// The contexts from the focused element outward, ending with the window's global bindings. A text editor sink hides
    /// the contexts around it, whose keys mean something else inside it.
    /// </summary>
    private IReadOnlyList<(string Context, Control Target)> Scopes(Visual source)
    {
        var scopes = new List<(string, Control)>();
        for (Visual? visual = source; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is Control control && GetContext(control) is { } contexts)
            {
                foreach (var context in contexts.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    scopes.Add((context, control));
            }

            if (visual is IKeySink { IsKeySinkActive: true, HidesOuterScopes: true } sink)
            {
                // An editor inside a modal overlay, such as a prompt's composer, is as cut off from the window as the overlay.
                if (sink.IsModal || visual.GetVisualAncestors().OfType<IKeySink>().Any(outer => outer is { IsKeySinkActive: true, IsModal: true }))
                    return scopes;
                break;
            }
        }

        scopes.Add(("global", Top));
        return scopes;
    }

    private static bool IsTextEntry(Visual source) =>
        source is TextBox || source.FindAncestorOfType<TextBox>() is not null;
}

/// <summary>A focused element with its own modal key handling, such as a Vim editor, that mappings fall back to.</summary>
internal interface IKeySink
{
    /// <summary>False while the element handles keys natively instead.</summary>
    bool IsKeySinkActive { get; }

    KeyMode Mode { get; }

    /// <summary>True mid-command, when the next keys belong to the sink rather than to mappings.</summary>
    bool IsPending { get; }

    bool HandleKey(string key);

    /// <summary>
    /// True for text editors, whose keys mean something else to the contexts around them. Read-only surfaces leave
    /// window bindings, such as review commands, in effect.
    /// </summary>
    bool HidesOuterScopes => true;

    /// <summary>True for overlays that own the keyboard while open, so even window-wide bindings don't apply.</summary>
    bool IsModal => false;
}
