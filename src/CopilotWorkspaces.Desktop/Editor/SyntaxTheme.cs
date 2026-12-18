using Avalonia.Media;
using CopilotWorkspaces.Core;

namespace CopilotWorkspaces.Desktop.Editor;

/// <summary>How each <see cref="SyntaxKind"/> looks: base16-ocean as Neovim's Ocean theme overrides show it.</summary>
internal static class SyntaxTheme
{
    private static readonly IReadOnlyDictionary<SyntaxKind, (IBrush Brush, bool Bold)> s_styles = new Dictionary<SyntaxKind, (IBrush, bool)>
    {
        [SyntaxKind.Comment] = (Avalonia.Media.Brush.Parse("#65737E"), false),
        [SyntaxKind.Keyword] = (Avalonia.Media.Brush.Parse("#B48EAD"), false),
        [SyntaxKind.ControlKeyword] = (Avalonia.Media.Brush.Parse("#B48EAD"), true),
        [SyntaxKind.String] = (Avalonia.Media.Brush.Parse("#A3BE8C"), false),
        [SyntaxKind.Number] = (Avalonia.Media.Brush.Parse("#D08770"), false),
        [SyntaxKind.Type] = (Avalonia.Media.Brush.Parse("#EBCB8B"), false),
        [SyntaxKind.ValueType] = (Avalonia.Media.Brush.Parse("#AB7976"), false),
        [SyntaxKind.Function] = (Avalonia.Media.Brush.Parse("#8FA1B3"), false),
        [SyntaxKind.Member] = (Avalonia.Media.Brush.Parse("#8FA1B3"), true),
        [SyntaxKind.Constant] = (Avalonia.Media.Brush.Parse("#D08770"), true),
        [SyntaxKind.Variable] = (Avalonia.Media.Brush.Parse("#E0E2EA"), false),
        [SyntaxKind.Special] = (Avalonia.Media.Brush.Parse("#96B5B4"), false),
        [SyntaxKind.Attribute] = (Avalonia.Media.Brush.Parse("#BF616A"), false),
    };

    public static IBrush Brush(SyntaxKind kind) => s_styles[kind].Brush;

    public static FontWeight Weight(SyntaxKind kind) => s_styles[kind].Bold ? FontWeight.Bold : FontWeight.Normal;
}
