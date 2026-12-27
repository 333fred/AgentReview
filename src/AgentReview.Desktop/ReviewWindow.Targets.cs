using System.Text.Json;
using AgentReview.Core;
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
    private sealed record TargetView(IDiscoveryDestination Destination, ReviewWorkspace Source, object Item, Guid? ReturnTo,
        string Host, string Label);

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
        var view = new TargetView(open.Destination, source, shown, _activeWorkspaceId, target.Host, label);
        var previous = _activeWorkspace;
        if (!lease.TryApply(() =>
            {
                // Opening a target is a choice, so a workspace being created or added doesn't take it over.
                _workspaceSelectionVersion++;
                _activeWorkspaceId = null;
                _target = view;
                DiscoveryStatus.Text = null;
            }))
            return Superseded(open);
        await SwitchWorkspaceAsync(previous, null);
        WorkspaceTitle.Text = view.Destination.Name;
        RepositoryLabel.Text = source.Repository;
        DisplayItemTabs();
        var ownLoad = _itemLoads + 1;
        if (shown is PullRequest request)
            await OpenPullRequestAsync(source, request);
        else
            await ShowIssueAsync((Issue)shown, refresh: false, referenceSource: source);
        // An item load started in the view since owns it, whichever finishes first.
        if (_target != view || _itemLoads != ownLoad)
            return Superseded();
        var loaded = shown is PullRequest
            ? _shownReview?.Request is { } opened && opened.Number == item.Number && opened.RepositoryIdentity == source.RepositoryIdentity
            : _shownIssue?.Number == item.Number && !_shownIssueFailed;
        if (loaded)
            return new(TargetOpenOutcome.Opened, $"Opened {label}.");
        if (_targetLoadFailure is not { } failure || failure.Load != ownLoad)
            return Superseded();
        LeaveTarget(restore: true);
        DiscoveryStatus.Text = failure.Message;
        return new(TargetOpenOutcome.Failed, failure.Message);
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
        return new(this, destination, lease, _targetOpen.Capture(), _workspaceSelectionVersion);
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
        return ShowTargetOutcome(open, TargetFailureMessage(error, host, label, $"Couldn't reach {host} to open {label}."),
            TargetOpenOutcome.Failed);
    }

    /// <summary>
    /// What a target failure was, never gh's own output, which can name tokens or internal hosts.
    /// </summary>
    private static string TargetFailureMessage(Exception error, string host, string label, string otherwise)
    {
        return error switch
        {
            GitHubAuthException => $"Sign in to {host} again to open {label}.",
            GitHubTargetMismatchException => $"{label} has moved or isn't the item this page listed.",
            JsonException => $"GitHub gave an unexpected answer for {label}.",
            _ when Mentions(error, "rate limit") => $"GitHub's rate limit was reached, so {label} couldn't open. Try again later.",
            _ when Mentions(error, "(HTTP 404)") || Mentions(error, "Could not resolve to") =>
                $"{label} doesn't exist, or you don't have access to it.",
            _ => otherwise,
        };

        static bool Mentions(Exception? error, string text) =>
            error is not null && (error.Message.Contains(text, StringComparison.OrdinalIgnoreCase) || Mentions(error.InnerException, text));
    }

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

    private static string TargetLabel(GitHubItemTarget target) =>
        $"{(target.RepositoryHint is { } hint ? OneLine(hint) : target.Kind == WorkspaceItemKind.PullRequest ? "pull request " : "issue ")}#{target.Number}";

    /// <summary>Ends a target open or view, returning the window to the workspace that was active before the view.</summary>
    /// <param name="restore">Whether to switch back to that workspace; false when the caller switches somewhere itself.</param>
    private void LeaveTarget(bool restore)
    {
        _targetOpen.Invalidate();
        DiscoveryStatus.Text = null;
        if (_target is not { } view)
            return;
        _target = null;
        if (!restore)
            return;
        _activeWorkspaceId = _catalog.Workspaces.Any(workspace => workspace.Id == view.ReturnTo) ? view.ReturnTo : null;
        Track(SwitchWorkspaceAsync(null, _activeWorkspace));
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
}
