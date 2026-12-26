using System.Globalization;
using System.Text.Json;
using Avalonia.Threading;
using AgentReview.Core;

namespace AgentReview.Desktop;

/// <summary>
/// Loads repository lists independently of documents and shows cached items while fresh lists load.
/// </summary>
public sealed partial class ReviewWindow
{
    private readonly MetadataCacheStore _metadataCache;
    private readonly LatestOnly _primary = new();
    private OpeningPrimary? _openingPrimary;

    private enum CacheReadState
    {
        Hit,
        Miss,
        Failed,
        Closed,
    }

    private sealed record CacheRead<T>(CacheReadState State, T? Value, Exception? Error) where T : class
    {
        public static CacheRead<T> Hit(T value) => new(CacheReadState.Hit, value, null);

        public static CacheRead<T> Miss() => new(CacheReadState.Miss, null, null);

        public static CacheRead<T> Closed() => new(CacheReadState.Closed, null, null);

        public static CacheRead<T> Failed(Exception error)
        {
            OutputChannels.Shared.Get("Metadata cache").Write(
                $"Cache read failed ({error.GetType().Name}): {OneLine(error.Message)}");
            return new(CacheReadState.Failed, null, error);
        }
    }

    private sealed record OpeningPrimary(string? Directory, Task Task);
    internal Func<Task>? BeforeCacheReadForTesting { get; set; }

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

    private async Task<CacheRead<CachedReview>> ReadCacheAsync(string? checkout, string? repository)
    {
        if (checkout is null && repository is null)
        {
            return CacheRead<CachedReview>.Miss();
        }

        try
        {
            if (BeforeCacheReadForTesting is { } beforeRead)
                await beforeRead();
            var result = await Task.Run(() =>
            {
                lock (_metadataCache)
                {
                    if (Volatile.Read(ref _closed))
                        return CacheRead<CachedReview>.Closed();
                    var cached = _metadataCache.Load(checkout, repository);
                    return cached is null ? CacheRead<CachedReview>.Miss()
                        : CacheRead<CachedReview>.Hit(cached with { Workspace = cached.Workspace with
                        {
                            Directory = checkout ?? Path.GetTempPath(),
                            Remote = "",
                            HasCheckout = checkout is not null,
                            PullRequests = cached.Workspace.PullRequests.Select(Cached).ToArray(),
                        } });
                }
            });
            return _closed ? CacheRead<CachedReview>.Closed() : result;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return CacheRead<CachedReview>.Failed(error);
        }
    }

    private static PullRequest Cached(PullRequest request) => request with { HeadIsCached = true };

    private async Task<CacheRead<Dictionary<int, object>>> ReadPinnedCacheAsync(string repository, string name,
        WorkspaceItemKind kind, IReadOnlyList<int> numbers)
    {
        try
        {
            if (BeforeCacheReadForTesting is { } beforeRead)
                await beforeRead();
            var result = await Task.Run(() =>
            {
                lock (_metadataCache)
                {
                    if (Volatile.Read(ref _closed))
                        return CacheRead<Dictionary<int, object>>.Closed();
                    var cached = kind == WorkspaceItemKind.PullRequest
                        ? _metadataCache.LoadPullRequestDetails(repository, numbers, name)
                            .ToDictionary(pair => pair.Key, pair => (object)Cached(pair.Value))
                        : _metadataCache.LoadIssueDetails(repository, numbers, name).ToDictionary(pair => pair.Key, pair => (object)pair.Value);
                    return cached.Count == 0 ? CacheRead<Dictionary<int, object>>.Miss()
                        : CacheRead<Dictionary<int, object>>.Hit(cached);
                }
            });
            return _closed ? CacheRead<Dictionary<int, object>>.Closed() : result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return CacheRead<Dictionary<int, object>>.Failed(error);
        }
    }

    private void ForgetListing(string? checkout, string? repository) =>
        QueueBackgroundWrite(() => _metadataCache.Forget(checkout, repository), "Couldn't update the metadata cache");

    private void CacheListing(string? checkout, ReviewWorkspace workspace, Func<bool>? mayReportFailure = null)
    {
        var fetched = _time.GetUtcNow();
        QueueBackgroundWrite(() => _metadataCache.Save(checkout, workspace, fetched), "Couldn't update the metadata cache",
            mayReportFailure);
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

    internal Task? PrimaryListingTask { get; private set; }
    internal Func<Task>? BeforePrimaryCacheApply { get; set; }

    private Task StartPrimaryAsync(WorkspaceEntry target, bool publishStatus = true)
    {
        var task = LoadPrimaryAsync(target, publishStatus);
        PrimaryListingTask = task;
        _openingPrimary = new(target.Directory, task);
        return task;
    }

    /// <summary>Lists the repository a workspace opens, from its checkout or, without one, from GitHub.</summary>
    private async Task LoadPrimaryAsync(WorkspaceEntry target, bool publishStatus = true)
    {
        ResetReview();
        using var load = _primary.Begin();
        var navigation = _navigation.Capture();
        var status = _itemChangeStatus.Capture();
        var statusNavigation = _statusNavigation.Capture();
        var directory = target.Directory;
        var repository = target.Repository;
        if (repository?.GitHubIdentity is null)
        {
            LoadOtherRepositories();
            DisplayItemTabs();
            return;
        }

        Task<ReviewWorkspace> Open(CancellationToken token) =>
            _reviews.OpenRepositoryAsync(repository, directory, token, source => VerifiedPrimaryAsync(source, load));

        var cacheRead = await ReadCacheAsync(directory, repository.GitHubIdentity);
        if (cacheRead.State == CacheReadState.Closed)
            return;
        var cached = cacheRead.State == CacheReadState.Hit ? cacheRead.Value : null;
        if (BeforePrimaryCacheApply is { } beforeApply)
            await beforeApply();
        string? age = null;
        if (!load.TryApply(() =>
        {
            if (cached is not null)
            {
                DisplayReview(cached.Workspace, publishStatus && navigation.IsCurrent && status.IsCurrent && statusNavigation.IsCurrent);
                age = Age(cached.FetchedAt, _time.GetUtcNow());
            }
        }))
            return;

        await RefreshPrimaryAsync(repository.Id, directory, Open, age, load, navigation, status, statusNavigation, publishStatus);
    }

    /// <summary>
    /// Fetches the primary lists in their own slot so listing and opening documents can't cancel one another.
    /// </summary>
    private async Task RefreshPrimaryAsync(Guid repositoryId, string? directory, Func<CancellationToken, Task<ReviewWorkspace>> open,
        string? age, LatestOnly.Lease load, LatestOnly.Stamp navigation, LatestOnly.Stamp status,
        LatestOnly.Stamp statusNavigation, bool publishStatus)
    {
        if (!load.TryApply(() =>
        {
            if (publishStatus && navigation.IsCurrent && status.IsCurrent && statusNavigation.IsCurrent && !ShowingDocumentStatus)
                Status.Text = WithCheckoutNotice(age is null ? "Loading pull requests and issues..."
                    : $"Showing pull requests and issues listed {age}. Refreshing…", RepositoryCheckoutNotices());
            SetLoading(true);
        }))
            return;
        try
        {
            var fresh = await Task.Run(() => open(load.Token), load.Token);
            load.TryApply(() =>
            {
                var authority = _primary.Capture();
                fresh = Observe(fresh);
                DisplayReview(fresh, publishStatus && navigation.IsCurrent && status.IsCurrent && statusNavigation.IsCurrent);
                Track(RecordRepositoryNameAsync(repositoryId, fresh));
                if (authority.IsCurrent)
                    CacheListing(directory, fresh, () => authority.IsCurrent && navigation.IsCurrent
                        && status.IsCurrent && statusNavigation.IsCurrent);
            });
        }
        catch (OperationCanceledException) when (load.Token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is CommandException or IOException or JsonException or UnauthorizedAccessException)
        {
            load.TryApply(() =>
            {
                if (publishStatus && navigation.IsCurrent && status.IsCurrent && statusNavigation.IsCurrent && !ShowingDocumentStatus)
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
            });
        }
        finally
        {
            load.TryApply(() =>
            {
                SetLoading(_load.IsRunning || _issueLoad.IsRunning);
            });
        }
    }

    private async Task VerifiedPrimaryAsync(ReviewWorkspace source, LatestOnly.Lease load)
    {
        await Dispatcher.UIThread.InvokeAsync(() => load.TryApply(() =>
        {
            if (_workspace is { } cached && cached.RepositoryIdentity == source.RepositoryIdentity)
            {
                _workspace = source with { PullRequests = cached.PullRequests, Issues = cached.Issues };
                DisplayItemTabs();
                UpdateVerifiedRepositoryDisplay(source);
                var verification = _primary.Capture();
                ResumeVerifiedConversation(source, () => verification.IsCurrent);
            }
            else if (_workspace is null)
            {
                DisplayReview(source, updateStatus: false);
            }
        }));
    }

    private bool ShowingDocumentStatus => !_showDiffHint || _shownIssue is not null || _load.IsRunning || _issueLoad.IsRunning;

    private void CancelPrimaryRefresh()
    {
        _openingPrimary = null;
        _primary.Invalidate();
    }
}
