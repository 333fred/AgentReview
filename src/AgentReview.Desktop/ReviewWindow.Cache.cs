using System.Globalization;
using System.Text.Json;
using AgentReview.Core;

namespace AgentReview.Desktop;

/// <summary>
/// Loads repository lists independently of documents and shows cached items while fresh lists load.
/// </summary>
public sealed partial class ReviewWindow
{
    private readonly MetadataCacheStore _metadataCache;
    private CancellationTokenSource? _primaryRefresh;
    private int _primaryGeneration;

    private async Task PruneCacheAsync()
    {
        try
        {
            // Separate connections let startup reads and shutdown proceed without waiting on maintenance.
            await Task.Run(() =>
            {
                using var cache = new MetadataCacheStore(_metadataCache.FilePath);
                using var catalog = new WorkspaceCatalogStore(_store.FilePath);
                cache.Prune(catalog.Load);
            });
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            Status.Text = $"Couldn't prune the metadata cache: {OneLine(error.Message)}";
        }
    }

    private async Task<CachedReview?> ReadCacheAsync(string repository)
    {
        try
        {
            return await Task.Run(() => _metadataCache.Load(repository)) is { } cached
                ? cached with { Workspace = cached.Workspace with { PullRequests = cached.Workspace.PullRequests
                    .Select(Cached).ToArray() } }
                : null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static PullRequest Cached(PullRequest request) => request with { HeadIsCached = true };

    /// <summary>
    /// A cached listing in the checkout it's listed from. The cache stores no checkout, and the empty remote makes opening
    /// an item verify the checkout before using it.
    /// </summary>
    private static ReviewWorkspace InCheckout(ReviewWorkspace cached, string? directory) => directory is null ? cached
        : cached with { Directory = directory, Remote = "", HasCheckout = true, CheckoutNotice = null };

    private async Task<Dictionary<int, object>> ReadPinnedCacheAsync(string repository, WorkspaceItemKind kind,
        IReadOnlyList<int> numbers)
    {
        try
        {
            return await Task.Run(() => kind == WorkspaceItemKind.PullRequest
                ? _metadataCache.LoadPullRequestDetails(repository, numbers)
                    .ToDictionary(pair => pair.Key, pair => (object)Cached(pair.Value))
                : _metadataCache.LoadIssueDetails(repository, numbers).ToDictionary(pair => pair.Key, pair => (object)pair.Value));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return [];
        }
    }

    private void ForgetListing(string repository) =>
        QueueBackgroundWrite(() => _metadataCache.Forget(repository), "Couldn't update the metadata cache");

    private void CacheListing(ReviewWorkspace workspace)
    {
        var fetched = DateTimeOffset.UtcNow;
        QueueBackgroundWrite(() => _metadataCache.Save(workspace, fetched), "Couldn't update the metadata cache");
    }

    private static string Age(DateTimeOffset fetched, DateTimeOffset now)
    {
        var age = now - fetched;
        return age < TimeSpan.FromMinutes(1) ? "just now"
            : age < TimeSpan.FromHours(1) ? Ago((int)age.TotalMinutes, "minute")
            : age < TimeSpan.FromDays(1) ? Ago((int)age.TotalHours, "hour")
            : Ago((int)age.TotalDays, "day");

        static string Ago(int count, string unit) =>
            $"{count.ToString(CultureInfo.CurrentCulture)} {unit}{(count == 1 ? "" : "s")} ago";
    }

    /// <summary>Lists the repository a workspace opens, from its checkout or, without one, from GitHub.</summary>
    private async Task LoadPrimaryAsync(WorkspaceEntry target)
    {
        ResetReview();
        var generation = _primaryGeneration;
        var directory = target.Directory;
        if (target.Repository is not { Host: not null } repository)
        {
            LoadOtherRepositories();
            DisplayItemTabs();
            return;
        }

        Task<ReviewWorkspace> Open(CancellationToken token) =>
            _reviews.OpenAsync(repository, directory, token);

        var cached = await ReadCacheAsync(repository.Id);
        if (generation != _primaryGeneration)
        {
            return;
        }

        string? age = null;
        if (cached is not null)
        {
            DisplayReview(InCheckout(cached.Workspace, directory));
            age = Age(cached.FetchedAt, DateTimeOffset.UtcNow);
        }

        await RefreshPrimaryAsync(Open, age);
    }

    /// <summary>
    /// Fetches the primary lists in their own slot so listing and opening documents can't cancel one another.
    /// </summary>
    private async Task RefreshPrimaryAsync(Func<CancellationToken, Task<ReviewWorkspace>> open,
        string? age)
    {
        _primaryRefresh?.Cancel();
        using var load = new CancellationTokenSource();
        _primaryRefresh = load;
        if (!ShowingDocumentStatus)
        {
            Status.Text = WithCheckoutNotice(age is null ? "Loading pull requests and issues..."
                : $"Showing pull requests and issues listed {age}. Refreshing…", RepositoryCheckoutNotices());
        }
        SetLoading(true);
        try
        {
            var fresh = await Task.Run(() => open(load.Token), load.Token);
            if (_primaryRefresh == load)
            {
                await RecordRepositoryNameAsync(fresh, load.Token);
                if (_primaryRefresh != load)
                    return;
                fresh = Observe(fresh);
                DisplayReview(fresh);
                CacheListing(fresh);
            }
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is CommandException or IOException or JsonException or UnauthorizedAccessException)
        {
            if (_primaryRefresh == load)
            {
                if (!ShowingDocumentStatus)
                {
                    Status.Text = WithCheckoutNotice(age is null
                        ? error is GitHubAuthException ? "GitHub sign-in expired." : OneLine(error.Message)
                        : "Couldn't refresh pull requests and issues: "
                            + $"{(error is GitHubAuthException ? "GitHub sign-in expired" : OneLine(error.Message))}. "
                            + $"Showing the lists from {age}.", RepositoryCheckoutNotices());
                }

                if (age is null)
                {
                    LoadOtherRepositories();
                    DisplayItemTabs();
                }

                if (error is GitHubAuthException auth)
                {
                    ShowAuthExpired(auth.Host);
                }
            }
        }
        finally
        {
            if (_primaryRefresh == load)
            {
                _primaryRefresh = null;
                SetLoading(_load is not null || _issueLoad is not null);
            }
        }
    }

    private bool ShowingDocumentStatus => !_showDiffHint || _shownIssue is not null || _load is not null || _issueLoad is not null;

    private void CancelPrimaryRefresh()
    {
        _primaryGeneration++;
        var previous = _primaryRefresh;
        _primaryRefresh = null;
        previous?.Cancel();
    }
}
