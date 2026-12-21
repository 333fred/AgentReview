using Avalonia.Controls;

namespace AgentReview.Desktop.Palette;

/// <summary>The kinds of things the go-to palette searches. Each one can be toggled while it's open.</summary>
[Flags]
internal enum GoToSources
{
    None = 0,
    Tabs = 1,
    Files = 2,
    DocumentSymbols = 4,
    Symbols = 8,
    PullRequests = 16,
    Issues = 32,
    All = Tabs | Files | DocumentSymbols | Symbols | PullRequests | Issues,

    /// <summary>A fixed list the palette was opened to choose from, such as a symbol's references.</summary>
    Results = 64,
}

/// <param name="Text">What the query is matched against, and what the row shows with the matches highlighted.</param>
/// <param name="Detail">Dimmed context after the text, such as the repository or a symbol's file.</param>
/// <param name="Target">The provider's own description of what to open.</param>
internal sealed record GoToItem(GoToSources Source, string Text, string Detail, object Target, GoToIcon Icon);

/// <summary>A row's icon: a geometry resource drawn as a stroke, or a short code-font glyph, in a brush resource.</summary>
internal sealed record GoToIcon(string Brush, string? Geometry = null, string? Glyph = null);

/// <summary>What the preview pane shows for the selected row.</summary>
internal abstract record GoToPreview(string Title);

/// <param name="Line">The zero-based line to center and mark, if any.</param>
internal sealed record GoToCodePreview(string Title, string Text, int? Line) : GoToPreview(Title);

internal sealed record GoToControlPreview(string Title, Func<Control> Content) : GoToPreview(Title);

/// <summary>Supplies the palette's items, previews, and open actions, so the palette stays independent of the window.</summary>
internal interface IGoToProvider
{
    /// <summary>The items known so far for one source. Sources that load in the background raise <see cref="Changed"/>.</summary>
    IReadOnlyList<GoToItem> Items(GoToSources source);

    /// <summary>A short note for a source that has nothing yet, such as that it's still loading.</summary>
    string? Status(GoToSources source);

    event Action<GoToSources>? Changed;

    /// <summary>Called as the query changes, for sources that search as the user types, such as a language server's symbols.</summary>
    void QueryChanged(string query, GoToSources sources)
    {
    }

    /// <summary>
    /// Rows that act on the query as a whole, such as a pasted reference, shown above the ranked matches. Their source
    /// is <see cref="GoToSources.None"/>, since they aren't matched against the query.
    /// </summary>
    IReadOnlyList<GoToItem> QueryItems(string query, GoToSources sources) => [];

    Task<GoToPreview?> PreviewAsync(GoToItem item, CancellationToken cancellationToken);

    Task OpenAsync(GoToItem item, GoToPlacement placement);
}

/// <summary>Where an item opens: in place of what's shown, or in a new editor beside it.</summary>
public enum GoToPlacement
{
    Here,
    Right,
    Below,
}
