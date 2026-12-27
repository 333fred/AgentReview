using Avalonia.Automation;
using Avalonia.Interactivity;

namespace AgentReview.Desktop;

public sealed partial class ReviewWindow
{
    private readonly CancellationTokenSource _discoveryLifetime = new();
    private DiscoveryDestination[] _discoveryPages = [];
    private DiscoveryDestination? _discovery;
    // Bumped when the signed-in account may have changed, so nothing loaded for the previous one is shown.
    private long _accountEpoch;

    internal IReadOnlyList<DiscoveryDestination> DiscoveryPagesForTesting => _discoveryPages;

    private void InitializeDiscovery(IEnumerable<IDiscoveryProvider> providers)
    {
        _discoveryPages = [.. providers.Select(provider =>
            new DiscoveryDestination(provider, () => _accountEpoch, _discoveryLifetime.Token))];
        foreach (var page in _discoveryPages)
        {
            page.Changed += changed =>
            {
                if (changed == _discovery)
                    RenderDiscovery();
            };
        }
        DiscoveryRail.ContainerPrepared += (_, args) =>
        {
            if (DiscoveryRail.Items[args.Index] is IDiscoveryDestination destination)
                AutomationProperties.SetName(args.Container, destination.Name);
        };
        DiscoveryRail.ItemsSource = _discoveryPages;
        Closed += (_, _) => CloseDiscovery();
    }

    /// <summary>Ends every page's lifetime once shutdown can no longer be abandoned.</summary>
    private void CloseDiscovery()
    {
        if (_discoveryLifetime.IsCancellationRequested)
            return;
        foreach (var page in _discoveryPages)
            page.Close();
        _discoveryLifetime.Cancel();
    }

    /// <summary>The only way the shown destination changes, so leaving a page always abandons its load.</summary>
    private void SetDiscovery(DiscoveryDestination? page)
    {
        if (_discovery == page)
            return;
        _discovery?.Leave();
        _discovery = page;
        if (!SettingsPage.IsVisible)
            page?.Show();
    }

    private void AdvanceAccountEpoch()
    {
        _accountEpoch++;
        foreach (var page in _discoveryPages)
            page.ResetForAccount();
        if (!SettingsPage.IsVisible)
            _discovery?.Show();
    }

    private void RefreshDiscovery(object? sender, RoutedEventArgs args) => _discovery?.Refresh();

    private void RenderDiscovery()
    {
        if (_discovery is not { } page)
            return;
        DiscoveryTitle.Text = page.Name;
        var earlierShown = page.Content is not null;
        DiscoveryMessage.Text = page.State switch
        {
            DiscoveryState.Loading => "Loading...",
            DiscoveryState.Refreshing => "Refreshing...",
            DiscoveryState.Empty => "Nothing to show yet.",
            DiscoveryState.Stale when !earlierShown => "Nothing to show yet.",
            _ => null,
        };
        DiscoveryMessage.IsVisible = DiscoveryMessage.Text is not null;
        DiscoveryError.IsVisible = page.State is DiscoveryState.Failed or DiscoveryState.Stale;
        DiscoveryErrorText.Text = page.State switch
        {
            DiscoveryState.Stale when earlierShown => $"Couldn't refresh {page.Name}; showing earlier results. {page.Error}",
            DiscoveryState.Stale => $"Couldn't refresh {page.Name}. {page.Error}",
            _ => $"Couldn't load {page.Name}. {page.Error}",
        };
        DiscoveryContent.Content = page.Content;
    }
}
