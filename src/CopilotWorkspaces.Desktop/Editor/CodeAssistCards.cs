using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using CopilotWorkspaces.Core.Language;

namespace CopilotWorkspaces.Desktop.Editor;

/// <summary>
/// The floating cards language services show beside the caret, in the colors of the user's Neovim floats:
/// <c>NormalFloat</c> for hover and signatures, and <c>Pmenu</c> for completions.
/// </summary>
internal static class CodeAssistCards
{
    internal static readonly IBrush FloatBackground = Brush.Parse("#252932");
    internal static readonly IBrush FloatBorder = Brush.Parse("#1A1D23");
    internal static readonly IBrush FloatForeground = Brush.Parse("#C0C5CE");
    internal static readonly IBrush MenuForeground = Brush.Parse("#8FA1B3");
    internal static readonly IBrush MenuSelectedBackground = Brush.Parse("#343D46");
    internal static readonly IBrush MenuSelectedForeground = Brush.Parse("#EFF1F5");
    private static readonly IBrush ParameterBrush = Brush.Parse("#EBCB8B");

    internal static FontFamily CodeFont => Application.Current?.FindResource("CodeFont") as FontFamily ?? FontFamily.Default;

    public static Border Card(Control content, double maxWidth = 640) => new()
    {
        Background = FloatBackground,
        BorderBrush = FloatBorder,
        BorderThickness = new(1),
        CornerRadius = new(4),
        Padding = new(10, 6),
        MaxWidth = maxWidth,
        BoxShadow = BoxShadows.Parse("0 6 18 0 #60000000"),
        Child = content,
        Focusable = false,
    };

    /// <summary>Markdown with its code fences highlighted once they're classified.</summary>
    public static StackPanel Markdown(string markdown)
    {
        var fences = new List<MarkdownCodeFence>();
        var body = MarkdownContent.Render(markdown, fences: fences);
        _ = MarkdownCodeFence.HighlightAsync(fences, CancellationToken.None);
        return body;
    }

    /// <summary>A hover's Markdown, scrolling when it's taller than the card.</summary>
    public static Border Hover(string markdown)
    {
        var body = Markdown(markdown);
        return Card(new ScrollViewer
        {
            Content = body,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Focusable = false,
        });
    }

    /// <summary>Lines of text, each in its own color, such as a line's diagnostics.</summary>
    public static Border Lines(IEnumerable<(string Text, IBrush Brush)> lines)
    {
        var panel = new StackPanel { Spacing = 4 };
        foreach (var (text, brush) in lines)
            panel.Children.Add(new SelectableTextBlock { Text = text, Foreground = brush, TextWrapping = TextWrapping.Wrap });
        return Card(panel);
    }

    /// <summary>The active signature, with the parameter being typed highlighted, and its documentation.</summary>
    public static Border Signature(SignatureHelpInfo help)
    {
        var signature = help.Signatures[help.ActiveSignature];
        var label = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, Foreground = FloatForeground };
        label.FontFamily = CodeAssistCards.CodeFont;
        var active = signature.ActiveParameter >= 0 && signature.ActiveParameter < signature.Parameters.Count
            ? signature.Parameters[signature.ActiveParameter] : ((int Start, int Length)?)null;
        if (active is { } parameter && parameter.Start + parameter.Length <= signature.Label.Length)
        {
            label.Inlines =
            [
                new Run(signature.Label[..parameter.Start]),
                new Run(signature.Label.Substring(parameter.Start, parameter.Length))
                {
                    Foreground = ParameterBrush, FontWeight = FontWeight.Bold, TextDecorations = TextDecorations.Underline,
                },
                new Run(signature.Label[(parameter.Start + parameter.Length)..]),
            ];
        }
        else
        {
            label.Text = signature.Label;
        }

        var panel = new StackPanel { Spacing = 6, Children = { label } };
        if (help.Signatures.Count > 1)
            panel.Children.Add(new TextBlock
            {
                Text = $"{help.ActiveSignature + 1} of {help.Signatures.Count}",
                Foreground = MenuForeground,
                FontSize = 11,
            });
        if (signature.Documentation is { } documentation)
            panel.Children.Add(Markdown(documentation));
        return Card(panel);
    }

    public static string KindName(int kind) => kind switch
    {
        1 => "Text",
        2 => "Method",
        3 => "Function",
        4 => "Constructor",
        5 => "Field",
        6 => "Variable",
        7 => "Class",
        8 => "Interface",
        9 => "Module",
        10 => "Property",
        11 => "Unit",
        12 => "Value",
        13 => "Enum",
        14 => "Keyword",
        15 => "Snippet",
        16 => "Color",
        17 => "File",
        18 => "Reference",
        19 => "Folder",
        20 => "EnumMember",
        21 => "Constant",
        22 => "Struct",
        23 => "Event",
        24 => "Operator",
        25 => "TypeParameter",
        _ => "",
    };
}

/// <summary>
/// The completion menu: a window of rows around the selected one, each with its label and kind, and the selected
/// row's details beside it. It never takes focus; the editor sends it the keys that move and accept.
/// </summary>
internal sealed class CompletionCard : Border
{
    private const int VisibleRows = 10;

    private readonly StackPanel _rows = new();
    private readonly Border _details;
    private readonly StackPanel _detailsBody = new() { Spacing = 6 };
    private IReadOnlyList<CompletionEntry> _items = [];
    private readonly Dictionary<CompletionEntry, CompletionEntry> _resolved = new(ReferenceEqualityComparer.Instance);
    private int _first;

    public CompletionCard()
    {
        Background = CodeAssistCards.FloatBackground;
        BorderBrush = CodeAssistCards.FloatBorder;
        BorderThickness = new(1);
        CornerRadius = new(4);
        BoxShadow = BoxShadows.Parse("0 6 18 0 #60000000");
        Focusable = false;
        _details = new Border
        {
            BorderBrush = CodeAssistCards.FloatBorder,
            BorderThickness = new(1, 0, 0, 0),
            Padding = new(10, 6),
            Width = 340,
            Child = new ScrollViewer { Content = _detailsBody, Focusable = false },
            IsVisible = false,
        };
        var layout = new Grid { ColumnDefinitions = new("Auto,Auto") };
        layout.Children.Add(new Border { Child = _rows, Padding = new(0, 3), MinWidth = 260, MaxWidth = 460 });
        Grid.SetColumn(_details, 1);
        layout.Children.Add(_details);
        Child = layout;
    }

    public int Selected { get; private set; } = -1;

    public int Count => _items.Count;

    public CompletionEntry? SelectedItem => Selected >= 0 && Selected < _items.Count ? _items[Selected] : null;

    /// <summary>The item Enter or Tab accepts: the selected one, or the first, as Neovim's <c>noselect</c> menus do.</summary>
    public CompletionEntry? Accepted => SelectedItem ?? (_items.Count > 0 ? _items[0] : null);

    /// <summary>The item as resolved, with its documentation, if it has been.</summary>
    public CompletionEntry? Resolved(CompletionEntry item) => _resolved.GetValueOrDefault(item);

    public void SetResolved(CompletionEntry item, CompletionEntry resolved)
    {
        _resolved[item] = resolved;
        ShowDetails(item, resolved);
    }

    public void SetItems(IReadOnlyList<CompletionEntry> items)
    {
        _items = items;
        Selected = -1;
        _first = 0;
        Render();
    }

    public void Move(int delta)
    {
        if (_items.Count == 0)
            return;
        Selected = Selected < 0 ? (delta > 0 ? 0 : _items.Count - 1) : (Selected + delta + _items.Count) % _items.Count;
        if (Selected < _first)
            _first = Selected;
        else if (Selected >= _first + VisibleRows)
            _first = Selected - VisibleRows + 1;
        Render();
    }

    /// <summary>Shows details for an item while it's selected, such as once it's resolved.</summary>
    public void ShowDetails(CompletionEntry item, CompletionEntry details)
    {
        if (!ReferenceEquals(SelectedItem, item))
            return;
        var entry = details;
        _detailsBody.Children.Clear();
        if (entry.Detail is { Length: > 0 } detail)
        {
            var code = new SelectableTextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, Foreground = CodeAssistCards.FloatForeground };
            code.FontFamily = CodeAssistCards.CodeFont;
            _detailsBody.Children.Add(code);
        }

        if (entry.Documentation is { } documentation)
            _detailsBody.Children.Add(CodeAssistCards.Markdown(documentation));
        _details.IsVisible = _detailsBody.Children.Count > 0;
    }

    private void Render()
    {
        _rows.Children.Clear();
        for (var index = _first; index < Math.Min(_items.Count, _first + VisibleRows); index++)
        {
            var item = _items[index];
            var selected = index == Selected;
            var row = new Grid { ColumnDefinitions = new("*,Auto") };
            var label = new TextBlock
            {
                Text = item.Label,
                Foreground = selected ? CodeAssistCards.MenuSelectedForeground : CodeAssistCards.FloatForeground,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            label.FontFamily = CodeAssistCards.CodeFont;
            row.Children.Add(label);
            var kind = new TextBlock
            {
                Text = item.Description ?? CodeAssistCards.KindName(item.Kind),
                Foreground = CodeAssistCards.MenuForeground,
                Margin = new(16, 0, 0, 0),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(kind, 1);
            row.Children.Add(kind);
            _rows.Children.Add(new Border
            {
                Background = selected ? CodeAssistCards.MenuSelectedBackground : Brushes.Transparent,
                Padding = new(8, 1),
                Child = row,
            });
        }

        if (_items.Count > VisibleRows)
            _rows.Children.Add(new TextBlock
            {
                Text = $"{(Selected < 0 ? 0 : Selected + 1)}/{_items.Count}",
                Foreground = CodeAssistCards.MenuForeground,
                FontSize = 11,
                Margin = new(8, 2, 8, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
            });

        if (SelectedItem is { } chosen)
            ShowDetails(chosen, _resolved.GetValueOrDefault(chosen) ?? chosen);
        else
            _details.IsVisible = false;
    }
}
