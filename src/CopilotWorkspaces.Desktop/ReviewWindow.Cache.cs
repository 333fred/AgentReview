using System.Globalization;
using System.Text.Json;
using CopilotWorkspaces.Core;

namespace CopilotWorkspaces.Desktop;

/// <summary>
/// Shows each repository's last listed pull requests and issues while fresh lists load, so a workspace has content as
/// soon as it opens.
/// </summary>
public sealed partial class ReviewWindow
{
    private readonly MetadataCacheStore _metadataCache;
    private CancellationTokenSource? _primaryRefresh;
    private int _primaryGeneration;

    private async Task<CachedReview?> ReadCacheAsync(string? checkout, string? repository)
    {
        if (checkout is null && repository is null)
        {
            return null;
        }

        try
        {
            return await Task.Run(() => _metadataCache.Load(checkout, repository));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task<Dictionary<int, object>> ReadPinnedCacheAsync(string repository, WorkspaceItemKind kind,
        IReadOnlyList<int> numbers)
    {
        try
        {
            return await Task.Run(() => kind == WorkspaceItemKind.PullRequest
                ? _metadataCache.LoadPullRequestDetails(repository, numbers).ToDictionary(pair => pair.Key, pair => (object)pair.Value)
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
            ShowWithoutCheckout();
            return;
        }

        Task<ReviewWorkspace> Open(CancellationToken token) =>
            directory is not null ? _reviews.OpenAsync(directory, token) : _reviews.OpenRemoteAsync(slug!, token);

        var cached = await ReadCacheAsync(directory, slug);
        if (generation != _primaryGeneration)
        {
            return;
        }

        if (cached is null)
        {
            await LoadAsync("Loading pull requests and issues...", Open, workspace =>
            {
                DisplayReview(workspace);
                CacheListing(directory, workspace);
            }, () =>
            {
                _primaryFailure = Status.Text;
                RequestsHint.Text = "Couldn't load pull requests.";
                IssuesHint.Text = "Couldn't load issues.";
                LoadOtherRepositories();
            });
            return;
        }

        DisplayReview(cached.Workspace);
        var age = Age(cached.FetchedAt, DateTimeOffset.UtcNow);
        Status.Text = $"Showing pull requests and issues listed {age}. Refreshing…";
        await RefreshPrimaryAsync(directory, Open, age);
    }

    /// <summary>
    /// Replaces a cached listing with a fresh one. It runs apart from document loads, so opening a pull request from the
    /// cached list doesn't cancel it.
    /// </summary>
    private async Task RefreshPrimaryAsync(string? directory, Func<CancellationToken, Task<ReviewWorkspace>> open,
        string age)
    {
        _primaryRefresh?.Cancel();
        using var load = new CancellationTokenSource();
        _primaryRefresh = load;
        SetLoading(true);
        try
        {
            var fresh = await Task.Run(() => open(load.Token), load.Token);
            if (_primaryRefresh == load)
            {
                // The lists' counts don't replace the status of a pull request opened from the cached lists.
                var status = ShowingDocumentStatus ? Status.Text : null;
                DisplayReview(fresh);
                CacheListing(directory, fresh);
                if (status is not null)
                {
                    Status.Text = status;
                }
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
                    Status.Text = $"Couldn't refresh pull requests and issues: "
                        + $"{(error is GitHubAuthException ? "GitHub sign-in expired" : OneLine(error.Message))}. "
                        + $"Showing the lists from {age}.";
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
                SetLoading(_load is not null);
            }
        }
    }

    private bool ShowingDocumentStatus => _shownReview is not null || _load is not null;

    private void CancelPrimaryRefresh()
    {
        _primaryGeneration++;
        var previous = _primaryRefresh;
        _primaryRefresh = null;
        previous?.Cancel();
    }
}
