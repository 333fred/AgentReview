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

    private async Task<CachedReview?> ReadCacheAsync(string? checkout, GitHubRepositoryKey? repository)
    {
        if (checkout is null && repository is null)
        {
            return null;
        }

        try
        {
            return await Task.Run(() => _metadataCache.Load(checkout, repository)) is { } cached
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

    /// <summary>The record's cached details, which were saved under its id, returned under the name it's listed by.</summary>
    private async Task<Dictionary<int, object>> ReadPinnedCacheAsync(RepositoryRecord? record, string repository,
        WorkspaceItemKind kind, IReadOnlyList<int> numbers)
    {
        if (record?.GitHubKey is not { } key)
            return [];

        try
        {
            return await Task.Run(() => kind == WorkspaceItemKind.PullRequest
                ? _metadataCache.LoadPullRequestDetails(key, repository, numbers)
                    .ToDictionary(pair => pair.Key, pair => (object)Cached(pair.Value))
                : _metadataCache.LoadIssueDetails(key, repository, numbers)
                    .ToDictionary(pair => pair.Key, pair => (object)pair.Value));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return [];
        }
    }

    private void ForgetListing(string? checkout, GitHubRepositoryKey? repository) =>
        QueueBackgroundWrite(() => _metadataCache.Forget(checkout, repository), "Couldn't update the metadata cache");

    /// <summary>Caches a checkout's listing by its path, and a repository without one by GitHub's id, once that's known.</summary>
    private void CacheListing(string? checkout, ReviewWorkspace workspace)
    {
        // Nothing listed under a name that couldn't be checked is kept, since it may be another repository's.
        var record = RecordOf(workspace.RecordId);
        if (record is not null && (_unconfirmedRepositories.Contains(record.Id) || !FetchedUnderCurrentName(record, workspace.Repository)))
            return;
        var repository = record?.GitHubKey;
        if (checkout is null && repository is null)
            return;

        var fetched = DateTimeOffset.UtcNow;
        QueueBackgroundWrite(() => _metadataCache.Save(checkout, repository, workspace, fetched),
            "Couldn't update the metadata cache");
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
        if (directory is null && target.Repository?.Slug is null)
        {
            LoadOtherRepositories();
            DisplayItemTabs();
            return;
        }

        var cached = await ReadCacheAsync(directory, directory is null ? target.Repository?.GitHubKey : null);
        if (generation != _primaryGeneration)
        {
            return;
        }

        // A listing saved under a name the repository no longer has may be of another repository by now.
        string? age = null;
        if (cached is not null && FetchedUnderCurrentName(target.Repository, cached.Workspace.Repository))
        {
            DisplayReview(Stamp(cached.Workspace, target.Repository));
            age = Age(cached.FetchedAt, DateTimeOffset.UtcNow);
        }

        await RefreshPrimaryAsync(directory, token => OpenPrimaryAsync(target, token), age);
    }

    /// <summary>Lists the repository a workspace opens under the name GitHub has for it now.</summary>
    private async Task<ReviewWorkspace> OpenPrimaryAsync(WorkspaceEntry target, CancellationToken token)
    {
        await CheckRepositoryNamesAsync(target.Repository);
        token.ThrowIfCancellationRequested();
        var directory = target.Directory;
        var repository = CurrentRecord(target.Repository);
        var (slug, key) = (repository?.Slug, repository?.GitHubKey);
        var listed = await Task.Run(() => directory is not null ? _reviews.OpenAsync(directory, slug, key, token)
            : _reviews.OpenRemoteAsync(slug!, token), token);
        if (repository is not null)
            MarkListedLive(repository.Id);
        return Stamp(listed with { RepositoryKey = key }, repository);
    }

    private RepositoryRecord? CurrentRecord(RepositoryRecord? repository) =>
        repository is null ? null : _catalog.FindRepository(repository.Id) ?? repository;

    /// <summary>
    /// Fetches the primary lists in their own slot so listing and opening documents can't cancel one another.
    /// </summary>
    /// <param name="open">Lists the repository, starting on the UI thread.</param>
    private async Task RefreshPrimaryAsync(string? directory, Func<CancellationToken, Task<ReviewWorkspace>> open,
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
            var fresh = await open(load.Token);
            if (_primaryRefresh == load && !FetchedUnderCurrentName(RecordOf(fresh.RecordId), fresh.Repository))
            {
                // Renamed while it was listed, so it's listed again under the new name.
                _ = RefreshPrimaryAsync(directory, open, age);
                return;
            }

            if (_primaryRefresh == load)
            {
                fresh = Observe(fresh);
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
