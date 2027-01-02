using Avalonia.Controls;
using Avalonia.Media;

namespace AgentReview.Desktop;

/// <summary>A built-in rail destination. Destinations aren't catalog workspaces and are never saved.</summary>
public interface IDiscoveryDestination
{
    string Name { get; }
    string Icon { get; }
}

/// <summary>The data a discovery page shows. Each provider returns its own subtype.</summary>
public abstract record DiscoverySnapshot
{
    public abstract bool IsEmpty { get; }
}

public abstract record DiscoveryResult
{
    private DiscoveryResult()
    {
    }

    /// <summary>When the page should load again by itself while it stays shown; null for never.</summary>
    public DateTimeOffset? NextPoll { get; init; }

    /// <summary>
    /// The GitHub.com account the load verified its sign-in as, or null when it couldn't tell. A load that verifies a
    /// different account than earlier loads resets every page instead of showing what it found.
    /// </summary>
    public string? AccountKey { get; init; }

    public sealed record Loaded(DiscoverySnapshot Snapshot) : DiscoveryResult;

    /// <param name="DiscardSnapshot">
    /// Drops what the page showed instead of keeping it as stale, for data that's no longer the current account's.
    /// </param>
    public sealed record Failed(string Message, bool DiscardSnapshot = false) : DiscoveryResult;
}

/// <summary>What a load runs against. A load for an earlier account epoch never publishes.</summary>
/// <param name="Current">The snapshot the page showed when the load started, if any.</param>
/// <param name="Visit">Counts the times the page was shown, so a provider can renew what it holds for each visit.</param>
public sealed record DiscoveryContext(long AccountEpoch, DiscoverySnapshot? Current = null, long Visit = 0);

/// <summary>The page hosting a provider's content.</summary>
public interface IDiscoveryHost
{
    /// <summary>Requests a refresh on the UI thread. Requests while the page is hidden or closed are ignored.</summary>
    void Refresh();

    /// <summary>
    /// Reports, on the UI thread, the GitHub.com account content on screen verified its sign-in as, by
    /// <c>GitHubAccount.Key</c>. One different from the account earlier loads verified resets every page.
    /// </summary>
    void GitHubAccountSeen(string accountKey);

    /// <summary>
    /// How many loads the page has started, counted as each starts, so content can tell one load from the next rather
    /// than each time it's shown.
    /// </summary>
    long Showing { get; }

    /// <summary>
    /// How many times the page has been shown after being away, as when it's chosen again or Settings or an opened item
    /// stops covering it. Each visit asks again for what can change while the page is away, as a sign-in can.
    /// </summary>
    long Visit { get; }

    /// <summary>
    /// Canceled once the current visit ends, as when the page is left, covered or closed, or pages are reset for another
    /// account. It's already canceled while the page isn't shown.
    /// </summary>
    CancellationToken VisitLifetime { get; }

    /// <summary>The window's account epoch now; it advances whenever pages are reset for another account.</summary>
    long AccountEpoch { get; }

    /// <summary>
    /// Raised on the UI thread once a load that ended while the page is shown has been published. Content still on screen
    /// then was kept, as when the load failed, and can ask again for what it gave up while the page was covered.
    /// </summary>
    event Action? LoadEnded;
}

/// <summary>
/// Supplies one discovery page's data and content. The app owns navigation and lifetimes: it runs
/// <see cref="LoadAsync"/> off the UI thread and calls <see cref="CreateContent"/> on it.
/// </summary>
public interface IDiscoveryProvider
{
    string Kind { get; }
    string Name { get; }
    string Icon { get; }
    Task<DiscoveryResult> LoadAsync(DiscoveryContext context, CancellationToken cancellationToken);
    Control CreateContent(DiscoverySnapshot snapshot, IDiscoveryHost host);
}

public abstract class DiscoveryProvider<TSnapshot> : IDiscoveryProvider where TSnapshot : DiscoverySnapshot
{
    public abstract string Kind { get; }
    public abstract string Name { get; }
    public abstract string Icon { get; }
    public abstract Task<DiscoveryResult> LoadAsync(DiscoveryContext context, CancellationToken cancellationToken);
    protected abstract Control CreateContent(TSnapshot snapshot, IDiscoveryHost host);

    Control IDiscoveryProvider.CreateContent(DiscoverySnapshot snapshot, IDiscoveryHost host) =>
        CreateContent((TSnapshot)snapshot, host);
}

internal sealed record PlaceholderSnapshot(string Message) : DiscoverySnapshot
{
    public override bool IsEmpty => false;
}

internal sealed class PlaceholderDiscoveryProvider(string kind, string name, string icon, string message)
    : DiscoveryProvider<PlaceholderSnapshot>
{
    internal static IDiscoveryProvider[] BuiltIn =>
    [
        new PlaceholderDiscoveryProvider("notifications", "Notifications", "N", "Notifications will appear here."),
        Insertions,
    ];

    internal static IDiscoveryProvider Insertions =>
        new PlaceholderDiscoveryProvider("insertions", "Insertions and flows", "I", "Insertions and flows will appear here.");

    public override string Kind => kind;
    public override string Name => name;
    public override string Icon => icon;

    public override Task<DiscoveryResult> LoadAsync(DiscoveryContext context, CancellationToken cancellationToken) =>
        Task.FromResult<DiscoveryResult>(new DiscoveryResult.Loaded(new PlaceholderSnapshot(message)));

    protected override Control CreateContent(PlaceholderSnapshot snapshot, IDiscoveryHost host) =>
        new SelectableTextBlock { Text = snapshot.Message, TextWrapping = TextWrapping.Wrap, Classes = { "muted" } };
}
