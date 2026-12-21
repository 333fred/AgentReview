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
                using var catalog = new WorkspaceCatalogStore(_store.FilePath, _store.LegacyFilePath);
                cache.Prune(catalog.Load);
            });
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            Status.Text = $"Couldn't prune the metadata cache: {OneLine(error.Message)}";
        }
    }

    private async Task<CachedReview?> ReadCacheAsync(string? checkout, string? repository)
    {
        if (checkout is null && repository is null)
        {
            return null;
        }

        var observation = await AwaitQueuedWritesAsync();
        try
        {
            return await Task.Run(() => _metadataCache.Load(checkout, repository)) is { } cached
                ? cached with { Workspace = cached.Workspace with { PullRequests = cached.Workspace.PullRequests
                    .Select(request => Cached(request, observation)).ToArray() } }
                : null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Waits for the cache writes queued so far, returning a head observation that orders what's read next after them.
    /// </summary>
    private async Task<long> AwaitQueuedWritesAsync()
    {
        var observation = ReviewService.NextHeadObservation();
        await _backgroundWrites.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        return observation;
    }

    private static PullRequest Cached(PullRequest request, long observation) =>
        request with { HeadObservation = observation, HeadIsCached = true };

    private async Task<Dictionary<int, object>> ReadPinnedCacheAsync(string repository, WorkspaceItemKind kind,
        IReadOnlyList<int> numbers)
    {
        var observation = await AwaitQueuedWritesAsync();
        try
        {
            return await Task.Run(() => kind == WorkspaceItemKind.PullRequest
                ? _metadataCache.LoadPullRequestDetails(repository, numbers)
                    .ToDictionary(pair => pair.Key, pair => (object)Cached(pair.Value, observation))
                : _metadataCache.LoadIssueDetails(repository, numbers).ToDictionary(pair => pair.Key, pair => (object)pair.Value));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return [];
        }
    }

    private void ForgetListing(string? checkout, string? repository) =>
        QueueBackgroundWrite(() => _metadataCache.Forget(checkout, repository), "Couldn't update the metadata cache");

    private void CacheListing(string? checkout, ReviewWorkspace workspace)
    {
        var fetched = DateTimeOffset.UtcNow;
        QueueBackgroundWrite(() => _metadataCache.Save(checkout, workspace, fetched), "Couldn't update the metadata cache");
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
        var slug = target.Repository?.Slug;
        if (directory is null && slug is null)
        {
            LoadOtherRepositories();
            DisplayItemTabs();
            return;
        }

        Task<ReviewWorkspace> Open(CancellationToken token) =>
            directory is not null ? _reviews.OpenAsync(directory, token) : _reviews.OpenRemoteAsync(slug!, token);

        var cached = await ReadCacheAsync(directory, slug);
        if (generation != _primaryGeneration)
        {
            return;
        }

        string? age = null;
        if (cached is not null)
        {
            DisplayReview(cached.Workspace);
            age = Age(cached.FetchedAt, DateTimeOffset.UtcNow);
        }

        await RefreshPrimaryAsync(directory, Open, age);
    }

    /// <summary>
    /// Fetches the primary lists in their own slot so listing and opening documents can't cancel one another.
    /// </summary>
    private async Task RefreshPrimaryAsync(string? directory, Func<CancellationToken, Task<ReviewWorkspace>> open,
        string? age)
    {
        _primaryRefresh?.Cancel();
        using var load = new CancellationTokenSource();
        _primaryRefresh = load;
        if (!ShowingDocumentStatus)
        {
            Status.Text = age is null ? "Loading pull requests and issues..."
                : $"Showing pull requests and issues listed {age}. Refreshing…";
        }
        SetLoading(true);
        try
        {
            var fresh = await Task.Run(() => open(load.Token), load.Token);
            if (_primaryRefresh == load)
            {
                fresh = Reconcile(fresh, _workspace);
                DisplayReview(fresh);
                CacheListing(directory, fresh);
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
                    Status.Text = age is null
                        ? error is GitHubAuthException ? "GitHub sign-in expired." : OneLine(error.Message)
                        : "Couldn't refresh pull requests and issues: "
                            + $"{(error is GitHubAuthException ? "GitHub sign-in expired" : OneLine(error.Message))}. "
                            + $"Showing the lists from {age}.";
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
