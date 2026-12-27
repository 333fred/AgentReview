using System.Text.Json;
using AgentReview.Core;
using AgentReview.Desktop.Input;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace AgentReview.Desktop;

internal enum TargetOpenOutcome { Opened, External, Failed, Superseded }

internal sealed record TargetOpenResult(TargetOpenOutcome Outcome, string Message);

/// <summary>
/// Opens a GitHub issue or pull request that a discovery destination points at, in a view that destination owns. The
/// repository context lives only as long as the view, so opening never adds to the catalog, layouts or caches.
/// </summary>
public sealed partial class ReviewWindow
{
    private sealed class TargetView(IDiscoveryDestination destination, ReviewWorkspace source, object item, Guid? returnTo,
        string host, string label)
    {
        public IDiscoveryDestination Destination { get; } = destination;
        public ReviewWorkspace Source { get; } = source;
        /// <summary>The item as listed until its details load, then as GitHub describes it.</summary>
        public object Item { get; set; } = item;
        public Guid? ReturnTo { get; } = returnTo;
        public string Host { get; } = host;
        public string Label { get; } = label;
    }

    /// <summary>What a load in a target view is of, taken from validated values before the load starts.</summary>
    private sealed record TargetSubject(TargetView View, string Label);

    private readonly LatestOnly _targetOpen = new();
    private TargetView? _target;
    // Item loads started so far, and the failure of the latest one in the target view, worded without gh's own output.
    private int _itemLoads;
    private (int Load, string Message)? _targetLoadFailure;

    internal Func<Uri, Task<bool>>? LaunchTargetUri { get; init; }

    internal async Task<TargetOpenResult> OpenGitHubTargetAsync(GitHubItemTarget target)
    {
        var label = TargetLabel(target);
        if (BeginTargetOpen() is not { } open)
            return new(TargetOpenOutcome.Failed, $"Couldn't open {label}: no discovery page is shown.");
        using var lease = open.Lease;
        // gh hands an inherited enterprise token to whatever host a command names, so only a host already chosen is asked.
        if (!IsChosenHost(target.Host))
            return await LaunchTargetAsync(open, target.Host, target.WebUrl, label,
                $"{target.Host} isn't a GitHub host you work with yet");

        ShowTargetOutcome(open, $"Opening {label}...");
        RepositoryRecord repository;
        ResolvedItem item;
        try
        {
            (repository, item) = await Task.Run(() => _reviews.ResolveTargetAsync(target, lease.Token), lease.Token);
        }
        catch (Exception error) when (error is CommandException or IOException or JsonException or OperationCanceledException)
        {
            return TargetFailed(open, error, target.Host, label);
        }
        if (!open.IsCurrent)
            return Superseded(open);

        var source = new ReviewWorkspace(Path.GetTempPath(), "", repository.Slug!, [], [], false)
        {
            RepositoryIdentity = repository.GitHubIdentity,
            IsLive = true,
        };
        // Only a cataloged repository with the same host and ID lends its checkout, and only once its remote is verified.
        if (_catalog.FindRepositoryByIdentity(repository.Host!, repository.GitHubId!.Value)?.LocalPath is { } checkout)
        {
            try
            {
                source = await Task.Run(() => _reviews.UseCheckoutAsync(source, checkout, lease.Token), lease.Token);
            }
            catch (Exception error) when (error is CommandException or IOException or JsonException or OperationCanceledException)
            {
                // A checkout that fails for any other reason leaves the target GitHub-only.
                if (!open.IsCurrent || error is OperationCanceledException or GitHubAuthException)
                    return TargetFailed(open, error, target.Host, label);
            }
            if (!open.IsCurrent)
                return Superseded(open);
        }

        object shown = item.Kind == WorkspaceItemKind.PullRequest
            ? new PullRequest(item.Number, item.Title, "", false) { Repository = source.Repository, RepositoryIdentity = source.RepositoryIdentity }
            : new Issue(item.Number, item.Title, "", []) { Repository = source.Repository, RepositoryIdentity = source.RepositoryIdentity };
        var verified = TargetSubjectLabel(target.Host, source.Repository, item.Number, null);
        if (verified != LinkedItem)
            label = verified;
        var view = new TargetView(open.Destination, source, shown, _activeWorkspaceId, target.Host, label);
        var previous = _activeWorkspace;
        if (!lease.TryApply(() =>
            {
                _activeWorkspaceId = null;
                _target = view;
                DiscoveryStatus.Text = null;
            }))
            return Superseded(open);
        await SwitchWorkspaceAsync(previous, null);
        WorkspaceTitle.Text = view.Destination.Name;
        RepositoryLabel.Text = source.Repository;
        DisplayItemTabs();
        NameDiscoveryRows();
        var ownLoad = _itemLoads + 1;
        if (shown is PullRequest request)
            await OpenPullRequestAsync(source, request);
        else
            await ShowIssueAsync((Issue)shown, refresh: false, referenceSource: source);
        // An item load started in the view since owns it, whichever finishes first.
        if (_target != view || _itemLoads != ownLoad)
            return Superseded();
        // Details can load and the diff after them still fail, which is a failed open, not a shown one.
        if (_targetLoadFailure is { } failure && failure.Load == ownLoad)
        {
            LeaveTarget(restore: true);
            DiscoveryStatus.Text = failure.Message;
            return new(TargetOpenOutcome.Failed, failure.Message);
        }
        var loaded = shown is PullRequest
            ? _shownReview?.Request is { } opened && opened.Number == item.Number && opened.RepositoryIdentity == source.RepositoryIdentity
            : _shownIssue?.Number == item.Number && !_shownIssueFailed;
        return loaded ? new(TargetOpenOutcome.Opened, $"Opened {label}.") : Superseded();
    }

    /// <summary>Opens an item the app can't show, such as a discussion, in the browser when its link is on its host.</summary>
    internal async Task<TargetOpenResult> OpenTargetInBrowserAsync(string host, Uri? webUrl, string label)
    {
        if (BeginTargetOpen() is not { } open)
            return new(TargetOpenOutcome.Failed, $"Couldn't open {label}: no discovery page is shown.");
        using var lease = open.Lease;
        return await LaunchTargetAsync(open, host, webUrl, label, "it can't be shown in the app");
    }

    private sealed record TargetOpen(ReviewWindow Window, IDiscoveryDestination Destination, LatestOnly.Lease Lease,
        LatestOnly.Stamp Stamp, long Selection)
    {
        public bool IsCurrent => Stamp.IsCurrent && Window._discovery == Destination && Window._target is null
            && Window._workspaceSelectionVersion == Selection && !Window._closing && !Window._closed;
    }

    private TargetOpen? BeginTargetOpen()
    {
        if (_discovery is not { } destination || _target is not null || _closing || _closed || !_catalogLoadSettled)
            return null;
        var lease = _targetOpen.Begin();
        // Opening a target is a choice, so a workspace whose creation began earlier doesn't take the window from it.
        return new(this, destination, lease, _targetOpen.Capture(), ++_workspaceSelectionVersion);
    }

    private async Task<TargetOpenResult> LaunchTargetAsync(TargetOpen open, string host, Uri? url, string label, string reason)
    {
        if (!open.IsCurrent)
            return Superseded();
        if (url is not { IsAbsoluteUri: true } || url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort
            || url.UserInfo.Length != 0 || !string.Equals(url.IdnHost, host, StringComparison.OrdinalIgnoreCase))
            return ShowTargetOutcome(open, $"Couldn't open {label}: {reason}, and it has no link on {host} to open instead.",
                TargetOpenOutcome.Failed);
        var launched = await (LaunchTargetUri?.Invoke(url) ?? Launcher.LaunchUriAsync(url));
        if (!open.IsCurrent)
            return Superseded();
        return launched
            ? ShowTargetOutcome(open, $"Opened {label} in your browser because {reason}.", TargetOpenOutcome.External)
            : ShowTargetOutcome(open, $"Couldn't open {label} in your browser.", TargetOpenOutcome.Failed);
    }

    private TargetOpenResult TargetFailed(TargetOpen open, Exception error, string host, string label)
    {
        if (!open.IsCurrent || error is OperationCanceledException)
            return Superseded(open);
        if (error is GitHubAuthException auth)
            ShowAuthExpired(auth.Host);
        return ShowTargetOutcome(open, TargetFailureMessage(error, host, label, "open"), TargetOpenOutcome.Failed);
    }

    private const string LinkedItem = "a linked item";

    /// <summary>
    /// What failed, from a closed set of sentences. The exception is read only to pick one, so gh's own output, which
    /// can name tokens or internal hosts, never shows; the host and label come from validated values.
    /// </summary>
    private static string TargetFailureMessage(Exception error, string host, string label, string verb)
    {
        return error switch
        {
            GitHubAuthException => $"Sign in to {host} again to {verb} {label}.",
            GitHubTargetMismatchException => $"{label} has moved or isn't the item this page listed.",
            JsonException => $"GitHub gave an unexpected answer for {label}.",
            _ when Mentions(error, "rate limit") => $"GitHub's rate limit was reached, so {label} couldn't {verb}. Try again later.",
            _ when Mentions(error, "(HTTP 404)") || Mentions(error, "Could not resolve to") =>
                $"{label} doesn't exist, or you don't have access to it.",
            _ => $"Couldn't {verb} {label} from {host}.",
        };

        static bool Mentions(Exception? error, string text) =>
            error is not null && (error.Message.Contains(text, StringComparison.OrdinalIgnoreCase) || Mentions(error.InnerException, text));
    }

    /// <summary>
    /// The subject of a load starting now in the shown target view, or null when no target is shown and the load keeps
    /// its ordinary wording.
    /// </summary>
    private TargetSubject? CaptureTargetSubject(string? repository, int? number, string? noun = null) =>
        _target is { } view ? new(view, TargetSubjectLabel(view.Host, repository, number, noun)) : null;

    /// <summary>
    /// <c>owner/name#number</c>, or the noun applied to <c>owner/name</c>, when the repository is on the view's host and
    /// its name is plainly GitHub's; anything else is described without naming it.
    /// </summary>
    internal static string TargetSubjectLabel(string host, string? repository, int? number, string? noun)
    {
        if (repository?.Split('/') is not [var on, var owner, var name]
            || !string.Equals(on, host, StringComparison.OrdinalIgnoreCase) || !IsPlainName(owner) || !IsPlainName(name))
            return LinkedItem;
        return noun is not null ? $"{noun} {owner}/{name}" : number is { } item ? $"{owner}/{name}#{item}" : $"{owner}/{name}";
    }

    private static bool IsPlainName(string part) =>
        part.Length > 0 && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    /// <summary>
    /// The failure to show for a load in a target view, or null to drop it because the view it was for is gone.
    /// </summary>
    private string? DescribeTargetFailure(TargetSubject subject, Exception error, string verb = "load") =>
        _target == subject.View ? TargetFailureMessage(error, subject.View.Host, subject.Label, verb) : null;

    private TargetOpenResult ShowTargetOutcome(TargetOpen open, string message,
        TargetOpenOutcome outcome = TargetOpenOutcome.Opened)
    {
        if (open.IsCurrent)
            DiscoveryStatus.Text = message;
        return new(outcome, message);
    }

    private static TargetOpenResult Superseded() => new(TargetOpenOutcome.Superseded, "A newer choice replaced this one.");

    /// <summary>A replaced open that no newer open followed takes back its pending status, which nothing else replaces.</summary>
    private TargetOpenResult Superseded(TargetOpen open)
    {
        if (open.Stamp.IsCurrent && _target is null)
            DiscoveryStatus.Text = null;
        return Superseded();
    }

    // The hint is the page's display text, so it names the item only while it looks like a repository name.
    private static string TargetLabel(GitHubItemTarget target) =>
        target.RepositoryHint?.Split('/') is [var owner, var name] && IsPlainName(owner) && IsPlainName(name)
            ? $"{owner}/{name}#{target.Number}"
            : $"{(target.Kind == WorkspaceItemKind.PullRequest ? "pull request" : "issue")} #{target.Number}";

    /// <summary>Ends a target open or view, returning the window to the workspace that was active before the view.</summary>
    /// <param name="restore">Whether to switch back to that workspace; false when the caller switches somewhere itself.</param>
    private void LeaveTarget(bool restore)
    {
        _targetOpen.Invalidate();
        DiscoveryStatus.Text = null;
        if (_target is not { } view)
            return;
        _target = null;
        NameDiscoveryRows();
        if (!restore)
            return;
        _activeWorkspaceId = _catalog.Workspaces.Any(workspace => workspace.Id == view.ReturnTo) ? view.ReturnTo : null;
        Track(SwitchWorkspaceAsync(null, _activeWorkspace));
    }

    /// <summary>Returns from the shown target to the list of the destination that owns it, with focus on that destination.</summary>
    private bool ReturnFromTarget()
    {
        if (_target is null || _closing)
            return false;
        LeaveTarget(restore: true);
        RestoreFocus(DiscoveryRail);
        return true;
    }

    /// <summary>While a target is shown, its destination's row says that choosing it goes back to the list.</summary>
    private void NameDiscoveryRows()
    {
        foreach (var page in _discoveryPages)
            if (DiscoveryRail.ContainerFromItem(page) is { } row)
                AutomationProperties.SetName(row, _target?.Destination == page ? $"Back to {page.Name}" : page.Name);
    }

    private void DiscoveryTapped(object? sender, TappedEventArgs args)
    {
        WorkspaceTapped(sender, args);
        // Tapping the destination that owns the shown target returns to its list.
        if (_target is not null && DiscoveryRail.SelectedItem == _target.Destination
            && args.Source is Avalonia.Visual visual
            && visual.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { IsSelected: true })
            LeaveTarget(restore: true);
    }

    private static void MapTargetKeys()
    {
        // Normal mode only, so typing in a text box never leaves the target.
        KeyMap.Map<ReviewWindow>("global", "<M-Left>", "Back to the page's list", (window, _) => window.ReturnFromTarget());
        foreach (var key in (string[])["<CR>", "<Space>"])
            KeyMap.Map<ListBox>("discovery-rail", key, "Back to the page's list", (_, request) =>
                WindowOf(request) is { } window && window.DiscoveryRail.SelectedItem == window._target?.Destination
                && window.ReturnFromTarget());
    }
}
