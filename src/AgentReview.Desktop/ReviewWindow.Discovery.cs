using System.Text.Json;
using AgentReview.Core;
using AgentReview.Core.Hotlist;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgentReview.Desktop;

internal enum DiscoveryHandoffOutcome
{
    Added,
    AlreadyPresent,
    Created,
    Cancelled,
    Failed,
}

/// <param name="Message">What happened, for the page that asked to show; null when cancelled.</param>
/// <param name="Workspace">The workspace created, when one was.</param>
internal sealed record DiscoveryHandoffResult(DiscoveryHandoffOutcome Outcome, string? Message, Guid? Workspace = null);

/// <summary>Discovery pages, and adding the pull requests and issues they find to workspaces.</summary>
public sealed partial class ReviewWindow : IDiscoveryOpener, IDiscoveryWorkspaces
{
    private readonly CancellationTokenSource _discoveryLifetime = new();
    private DiscoveryDestination[] _discoveryPages = [];
    private DiscoveryDestination? _discovery;
    private DiscoveryDestination? _lastShownDiscovery;
    // The page that's loading and polling: the chosen one, only while no target or Settings covers it.
    private DiscoveryDestination? _runningDiscovery;
    // Bumped when the signed-in account may have changed, so nothing loaded for the previous one is shown.
    private long _accountEpoch;
    // The GitHub.com account discovery loads last verified, so one that verifies another resets every page.
    private string? _discoveryAccount;
    private readonly HotlistRulesStore _hotlistRules;
    private HotlistRulesEditor? _hotlistEditor;

    internal HotlistRulesEditor? HotlistEditorForTesting => _hotlistEditor;

    internal IReadOnlyList<DiscoveryDestination> DiscoveryPagesForTesting => _discoveryPages;

    internal long AccountEpochForTesting => _accountEpoch;

    private void InitializeDiscovery(IEnumerable<IDiscoveryProvider> providers)
    {
        _discoveryPages = [.. providers.Select(provider =>
            new DiscoveryDestination(provider, () => _accountEpoch, _discoveryLifetime.Token, _time, DiscoveryAccountSeen, this, this))];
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
                AutomationProperties.SetName(args.Container,
                    _target?.Destination == destination ? $"Back to {destination.Name}" : destination.Name);
        };
        DiscoveryRail.ItemsSource = _discoveryPages;
        DiscoveryScroll.PropertyChanged += (_, args) =>
        {
            if (args.Property == ScrollViewer.ViewportProperty)
                FitDiscoveryContent();
        };
        foreach (var docked in DiscoveryLayout.Children.Where(child => child != DiscoveryContent))
        {
            docked.SizeChanged += (_, _) => FitDiscoveryContent();
            docked.PropertyChanged += (_, args) =>
            {
                if (args.Property == IsVisibleProperty)
                    FitDiscoveryContent();
            };
        }
        DiscoveryScroll.AddHandler(RequestBringIntoViewEvent, BringNestedIntoView, RoutingStrategies.Bubble, handledEventsToo: true);
        // While the page is scrolled, a message or banner coming and going above keeps what's shown below it still.
        DiscoveryScroll.TemplateApplied += (_, _) => DiscoveryScroll.RegisterAnchorCandidate(DiscoveryContent);
        // Settings fills its viewport, but below its minimum it scrolls rather than squeezing its lists and rules.
        SettingsScroll.PropertyChanged += (_, args) =>
        {
            if (args.Property == ScrollViewer.ViewportProperty)
                SettingsBody.Height = Math.Max(SettingsScroll.Viewport.Height, SettingsBody.MinHeight);
        };
        SettingsScroll.AddHandler(RequestBringIntoViewEvent, BringSettingsIntoView, RoutingStrategies.Bubble, handledEventsToo: true);
        Closed += (_, _) => CloseDiscovery();
    }

    /// <summary>
    /// Scrolls the page to what a list scrolled to, which it doesn't pass on once it has handled the request.
    /// </summary>
    /// <remarks>
    /// A request the page's own presenter handles is left to it. The page moves once the inner scroller has arranged at its
    /// new offset, so the target's position includes it; by then, a target that left the page, or a request from a showing of
    /// the page that has since ended, even one the same page was shown again after, is ignored.
    /// </remarks>
    private void BringNestedIntoView(object? sender, RequestBringIntoViewEventArgs args)
    {
        if (args.TargetObject is not { } target || DiscoveryScroll.Presenter is not ScrollContentPresenter outer
            || target.GetVisualAncestors().OfType<ScrollContentPresenter>().FirstOrDefault() is not { } inner || inner == outer)
            return;

        var rect = args.TargetRect;
        var visit = _runningDiscovery?.VisitLifetime ?? new CancellationToken(canceled: true);
        Dispatcher.UIThread.Post(() =>
        {
            if (!visit.IsCancellationRequested && DiscoveryScroll.IsVisualAncestorOf(target)
                && outer.Extent.Height > outer.Viewport.Height)
                outer.BringDescendantIntoView(target, rect);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>How many times Settings has been shown, so a request from an earlier showing is ignored.</summary>
    private long _settingsShowings;

    /// <summary>Scrolls Settings to what the rules' own scroller brought into view, which it doesn't pass on.</summary>
    private void BringSettingsIntoView(object? sender, RequestBringIntoViewEventArgs args)
    {
        if (args.TargetObject is not { } target || SettingsScroll.Presenter is not ScrollContentPresenter outer
            || target.GetVisualAncestors().OfType<ScrollContentPresenter>().FirstOrDefault() is not { } inner || inner == outer)
            return;

        var rect = args.TargetRect;
        var showing = _settingsShowings;
        Dispatcher.UIThread.Post(() =>
        {
            if (showing == _settingsShowings && SettingsPage.IsVisible && SettingsScroll.IsVisualAncestorOf(target)
                && outer.Extent.Height > outer.Viewport.Height)
                outer.BringDescendantIntoView(target, rect);
        }, DispatcherPriority.Loaded);
    }
    /// <summary>
    /// Gives the page's content the height its header leaves in the page's viewport, but never less than the
    /// content's own minimum; past that, the page scrolls.
    /// </summary>
    /// <remarks>
    /// The height is always finite, so the content's lists stay bounded and scroll on their own. It comes from the viewport
    /// and the docked parts, which the content's height doesn't affect, so it can't feed back on itself.
    /// </remarks>
    private void FitDiscoveryContent()
    {
        var docked = DiscoveryLayout.Children.Where(child => child != DiscoveryContent && child.IsVisible)
            .Sum(child => child.Bounds.Height + child.Margin.Top + child.Margin.Bottom);
        var room = Math.Floor(DiscoveryScroll.Viewport.Height - docked - DiscoveryContent.Margin.Top - DiscoveryContent.Margin.Bottom);
        DiscoveryContent.Height = Math.Max(Math.Max(0, room), (DiscoveryContent.Content as Control)?.MinHeight ?? 0);
    }

    private void DiscoveryContentMinHeightChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == MinHeightProperty)
            FitDiscoveryContent();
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
        _discovery = page;
        // Every page shares the page's scroll position, so a different page starts at its top; coming back to the last one
        // from a workspace keeps the place its lists are still at.
        if (page is not null && page != _lastShownDiscovery)
        {
            _lastShownDiscovery = page;
            DiscoveryScroll.Offset = default;
        }
        RunDiscovery();
    }

    /// <summary>
    /// Starts the chosen page when nothing covers it and stops any other, so a page loads and polls only while it can be
    /// seen. Call after anything that changes the chosen page, the target, or whether Settings is shown.
    /// </summary>
    private void RunDiscovery()
    {
        var runnable = _target is null && !SettingsPage.IsVisible ? _discovery : null;
        if (_runningDiscovery == runnable)
            return;
        _runningDiscovery?.Leave();
        _runningDiscovery = runnable;
        runnable?.Show();
    }

    private void AdvanceAccountEpoch()
    {
        _accountEpoch++;
        // The next showing is a new visit, so it gets the sign-in gh uses now.
        _runningDiscovery?.Leave();
        _runningDiscovery = null;
        foreach (var page in _discoveryPages)
            page.ResetForAccount();
        // A target opened, or opening, for the previous account is stale, like the pages' loads.
        LeaveTarget(restore: true);
        RunDiscovery();
    }

    private void DiscoveryAccountSeen(string account)
    {
        var known = _discoveryAccount;
        _discoveryAccount = account;
        if (known is not null && known != account)
            AdvanceAccountEpoch();
    }

    Task<TargetOpenResult> IDiscoveryOpener.OpenAsync(GitHubItemTarget target) => OpenGitHubTargetAsync(target);

    Task<TargetOpenResult> IDiscoveryOpener.OpenInBrowserAsync(string host, Uri? webUrl, string label) =>
        OpenTargetInBrowserAsync(host, webUrl, label);

    IReadOnlyList<(Guid Id, string Name)> IDiscoveryWorkspaces.Workspaces =>
        [.. _catalog.Workspaces.Select(workspace => (workspace.Id, workspace.Name))];

    Task<DiscoveryHandoffResult> IDiscoveryWorkspaces.AddAsync(Guid workspace, GitHubItemTarget target) =>
        AddDiscoveryItemAsync(workspace, target, _discoveryLifetime.Token);

    Task<DiscoveryHandoffResult> IDiscoveryWorkspaces.CreateWorkspaceAsync(GitHubItemTarget target) =>
        CreateWorkspaceFromDiscoveryAsync(target, _discoveryLifetime.Token);

    private void RefreshDiscovery(object? sender, RoutedEventArgs args) => _discovery?.Refresh();

    private void RenderDiscovery()
    {
        if (_discovery is not { } page)
            return;
        DiscoveryTitle.Text = page.Name;
        var earlierShown = page.Content is not null;
        var age = page.LoadedAt is { } loadedAt ? $"showing results from {Ago(_time.GetUtcNow() - loadedAt)}" : "";
        DiscoveryMessage.Text = page.State switch
        {
            DiscoveryState.Loading => "Loading...",
            DiscoveryState.Refreshing when page.IsFromEarlierVisit && earlierShown => $"Refreshing; {age}.",
            DiscoveryState.Refreshing => "Refreshing...",
            DiscoveryState.Empty => "Nothing to show yet.",
            DiscoveryState.Stale when !earlierShown => "Nothing to show yet.",
            _ => null,
        };
        DiscoveryMessage.IsVisible = DiscoveryMessage.Text is not null;
        DiscoveryError.IsVisible = page.State is DiscoveryState.Failed or DiscoveryState.Stale;
        DiscoveryErrorText.Text = page.State switch
        {
            DiscoveryState.Stale when earlierShown => $"Couldn't refresh {page.Name}; {age}. {page.Error}",
            DiscoveryState.Stale => $"Couldn't refresh {page.Name}. {page.Error}",
            _ => $"Couldn't load {page.Name}. {page.Error}",
        };
        if (DiscoveryContent.Content != page.Content)
        {
            if (DiscoveryContent.Content is Control earlier)
                earlier.PropertyChanged -= DiscoveryContentMinHeightChanged;
            DiscoveryContent.Content = page.Content;
            if (page.Content is Control content)
                content.PropertyChanged += DiscoveryContentMinHeightChanged;
            FitDiscoveryContent();
        }
    }

    /// <summary>
    /// Creates the hotlist rules editor the first time Settings is shown. It stays for the window, so an edit not yet
    /// saved is still there when Settings is shown again.
    /// </summary>
    private void EnsureHotlistEditor()
    {
        if (_hotlistEditor is not null)
            return;
        HotlistRulesScroll.Content = _hotlistEditor = new HotlistRulesEditor(_hotlistRules, _catalog.Repositories);
        // A load started under the old rules is superseded rather than shown, and what's shown stops offering them.
        _hotlistEditor.Saved += () =>
        {
            var hotlistPage = _discoveryPages.FirstOrDefault(destination => destination.Kind == "notifications");
            (hotlistPage?.Provider as NotificationsProvider)?.HotlistRulesSaved();
            hotlistPage?.Refresh();
        };
    }

    /// <summary>The only way the catalog changes, so the hotlist editor offers the repositories it has.</summary>
    private void ReplaceCatalog(WorkspaceCatalog catalog)
    {
        _catalog = catalog;
        _hotlistEditor?.SetCatalog(catalog.Repositories);
        if (_target is not null)
            UpdateItemMenuButton();
    }

    internal static string Ago(TimeSpan age) => age switch
    {
        { TotalMinutes: < 1 } => "less than a minute ago",
        { TotalMinutes: < 2 } => "1 minute ago",
        { TotalHours: < 1 } => $"{(int)age.TotalMinutes} minutes ago",
        { TotalHours: < 2 } => "1 hour ago",
        { TotalDays: < 1 } => $"{(int)age.TotalHours} hours ago",
        { TotalDays: < 2 } => "1 day ago",
        _ => $"{(int)age.TotalDays} days ago",
    };

    private sealed class WorkspaceRemovedException(string message) : InvalidOperationException(message);

    /// <summary>
    /// Adds the item, with its repository, to a workspace. The window stays where it is, on the discovery page or
    /// another workspace.
    /// </summary>
    /// <param name="ownsStatus">
    /// Whether the status bar is still this request's to report in, besides the newer status anything has claimed since.
    /// By default only until another page or workspace is chosen.
    /// </param>
    internal async Task<DiscoveryHandoffResult> AddDiscoveryItemAsync(Guid workspaceId, GitHubItemTarget target,
        CancellationToken cancellationToken, Func<bool>? ownsStatus = null)
    {
        // Another page or workspace chosen meanwhile owns the status bar, though the result still goes to this page.
        var selectionVersion = _workspaceSelectionVersion;
        var statusAuthority = CaptureStatus(ownsStatus ?? (() => _workspaceSelectionVersion == selectionVersion));
        var statusNavigation = _statusNavigation.Capture();
        var origin = HandoffOrigin(target);
        var workspaceName = _catalog.Workspaces.FirstOrDefault(workspace => workspace.Id == workspaceId)?.Name
            ?? "the workspace";
        try
        {
            var (resolved, failure, signInHost) = await ResolveDiscoveryTargetAsync(target, origin, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // In a view, another of its adds finishing first doesn't claim the status from this one, which is newer news.
            bool OwnsStatus() => ownsStatus is null ? statusAuthority.IsCurrent : statusAuthority.IsCurrentExceptItemChange;
            if (resolved is not { } found)
            {
                ShowLookupFailure(failure!, signInHost, OwnsStatus());
                return new(DiscoveryHandoffOutcome.Failed, failure);
            }

            var (outcome, message) = await AddResolvedAsync(workspaceId, workspaceName, found.Repository, found.Item, origin,
                cancellationToken, statusAuthority, statusNavigation, verified: true);
            // A successful add has already reported itself, and may be waiting for the workspace's listing to show it.
            if (outcome != DiscoveryHandoffOutcome.Added && OwnsStatus())
                Status.Text = message;
            return new(outcome, message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(DiscoveryHandoffOutcome.Cancelled, null);
        }
    }

    /// <summary>
    /// Creates a workspace holding the item and its repository. It's shown only if nothing else was chosen in the rail
    /// since this was asked; otherwise it's only listed.
    /// </summary>
    internal async Task<DiscoveryHandoffResult> CreateWorkspaceFromDiscoveryAsync(GitHubItemTarget target,
        CancellationToken cancellationToken)
    {
        // The lookup can take as long as GitHub does, and a choice or request made meanwhile is newer than this one.
        var selectionVersion = ++_workspaceSelectionVersion;
        YieldPendingTargetOpen();
        var statusAuthority = CaptureStatus(() => _workspaceSelectionVersion == selectionVersion);
        var origin = HandoffOrigin(target);
        // A view's linked items and sign-ins don't choose anything in the rail, but once the view ends its own menu's
        // request no longer speaks for it or gives it the window.
        var view = _target is { } shown && ReferenceEquals(shown.Handoff, target) ? shown : null;
        Func<bool>? ownsView = view is null ? null : () => _target == view;
        try
        {
            var (resolved, failure, signInHost) = await ResolveDiscoveryTargetAsync(target, origin, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (resolved is not { } found)
            {
                ShowLookupFailure(failure!, signInHost,
                    view is null ? statusAuthority.IsCurrent : statusAuthority.IsCurrentExceptItemChange && ownsView!());
                return new(DiscoveryHandoffOutcome.Failed, failure);
            }

            var (id, message) = await CreateWorkspaceResultAsync(TargetFor(found.Repository, found.Item, origin, verified: true),
                selectionVersion, cancellationToken, view is null ? null : statusAuthority, ownsView);
            return id is null ? new(DiscoveryHandoffOutcome.Failed, message) : new(DiscoveryHandoffOutcome.Created, message, id);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(DiscoveryHandoffOutcome.Cancelled, null);
        }
    }

    /// <summary>Where a handoff for the target starts, named from its validated host, hint and number.</summary>
    private LoadOrigin HandoffOrigin(GitHubItemTarget target) => _target is { } view && ReferenceEquals(view.Handoff, target)
        ? LoadOrigin.InTarget(new(view, view.Label))
        : OriginHere(target.RepositoryHint is { } hint ? $"{target.Host}/{hint}" : null, target.Number);

    /// <summary>
    /// Looks the item up by its repository's ID. A failure names the host that asked for a sign-in, which the caller shows
    /// together with the failure only if it still owns the status.
    /// </summary>
    private async Task<((RepositoryRecord Repository, ResolvedItem Item)? Resolved, string? Failure, string? SignInHost)>
        ResolveDiscoveryTargetAsync(GitHubItemTarget target, LoadOrigin origin, CancellationToken cancellationToken)
    {
        var repository = target.RepositoryHint is { } hint
            ? ItemReference.ShortRepository($"{target.Host}/{hint}")
            : $"{target.Host} repository {target.RepositoryId}";
        var display = $"{repository}#{target.Number}";
        // gh hands an inherited enterprise token to whatever host a command names, as for pasted references.
        if (!IsChosenHost(target.Host))
            return (null, $"Couldn't add {display}: {target.Host} isn't a GitHub host you work with yet. "
                + $"Register a local checkout from {target.Host} first.", null);
        try
        {
            return (await Task.Run(() => _reviews.ResolveTargetAsync(target, cancellationToken), cancellationToken), null, null);
        }
        catch (Exception failure) when (failure is CommandException or IOException or JsonException)
        {
            // Leaving the page gives the handoff up, including any sign-in GitHub asked for meanwhile.
            cancellationToken.ThrowIfCancellationRequested();
            return (null, origin.Subject is { } subject ? TargetFailureMessage(failure, target.Host, subject.Label, "add")
                : $"Couldn't add {display}: {OneLine(failure.Message)}", (failure as GitHubAuthException)?.Host);
        }
    }

    /// <summary>Shows a failed lookup, and the sign-in it asked for, only while the request still owns the status.</summary>
    private void ShowLookupFailure(string failure, string? signInHost, bool ownsStatus)
    {
        if (!ownsStatus)
            return;
        if (signInHost is not null)
            ShowAuthExpired(signInHost);
        Status.Text = failure;
    }
}
