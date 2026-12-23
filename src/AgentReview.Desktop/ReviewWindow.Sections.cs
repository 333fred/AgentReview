using System.Text.Json;
using AgentReview.Core;

namespace AgentReview.Desktop;

/// <summary>
/// Loads the workspace's additional repositories from their checkouts or from GitHub.
/// </summary>
public sealed partial class ReviewWindow
{
    private readonly Dictionary<Guid, ReviewWorkspace> _otherReviews = [];
    private readonly Dictionary<Guid, (RepositoryRecord Repository, string? Directory)> _otherSources = [];
    private readonly HashSet<Guid> _otherLoading = [];
    /// <summary>Repositories a refresh asked for while they were being listed, which are listed again afterwards.</summary>
    private readonly HashSet<Guid> _otherRefreshAgain = [];
    private CancellationTokenSource? _otherLoad;
    private IReadOnlyList<string> _sessionRoots = [];
    private HashSet<string> _sessionPins = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Guid> _sessionRootRepositories = new(WorkspaceStore.PathComparer);

    /// <summary>The shown workspace's repositories other than the one its review opens, in item order.</summary>
    private RepositoryRecord[] OtherRepositories()
    {
        if (ShownWorkspaceRecord is not { } workspace)
        {
            return [];
        }

        var primary = _activeWorkspace?.Repository?.Id;
        return [.. workspace.Items.Select(item => item.RepositoryId).OfType<Guid>().Distinct()
            .Where(id => id != primary).Select(_catalog.FindRepository).OfType<RepositoryRecord>()];
    }

    private void ResetOtherRepositories()
    {
        _otherLoad?.Cancel();
        _otherLoad = null;
        _otherReviews.Clear();
        _otherSources.Clear();
        _otherLoading.Clear();
        _otherRefreshAgain.Clear();
    }

    /// <summary>
    /// Forgets listings of repositories that left the workspace or whose checkout or remote changed, then starts listing
    /// the repositories that haven't been listed yet.
    /// </summary>
    private void LoadOtherRepositories()
    {
        var current = OtherRepositories();
        foreach (var (id, source) in _otherSources.ToArray())
        {
            if (!current.Contains(source.Repository)
                || !WorkspaceStore.PathComparer.Equals(OtherRepositoryDirectory(source.Repository), source.Directory))
            {
                _otherReviews.Remove(id);
                _otherSources.Remove(id);
            }
        }

        _otherLoad ??= new CancellationTokenSource();
        var token = _otherLoad.Token;
        foreach (var repository in current)
        {
            if (!_otherSources.ContainsKey(repository.Id) && _otherLoading.Add(repository.Id))
            {
                _ = LoadOtherRepositoryAsync(repository, token);
            }
        }
    }

    private async Task LoadOtherRepositoryAsync(RepositoryRecord repository, CancellationToken token)
    {
        var directory = OtherRepositoryDirectory(repository);
        var statusAtStart = Status.Text;
        bool IsCurrent() => OtherRepositories().Contains(repository)
            && WorkspaceStore.PathComparer.Equals(directory, OtherRepositoryDirectory(repository));

        ReviewWorkspace? review = null;
        string? failure = null;
        if (await ReadCacheAsync(directory, directory is null ? repository.GitHubKey : null) is { } cached
            && !token.IsCancellationRequested
            && IsCurrent() && !_otherReviews.ContainsKey(repository.Id)
            && FetchedUnderCurrentName(repository, cached.Workspace.Repository))
        {
            _otherReviews[repository.Id] = Stamp(cached.Workspace, repository);
            // Recording its source lets a checkout change drop the cached listing before the refresh finishes.
            _otherSources[repository.Id] = (repository, directory);
            DisplayItemTabs();
        }

        await CheckRepositoryNamesAsync(repository);
        if (token.IsCancellationRequested)
        {
            return;
        }

        // A renamed repository is listed under its new name.
        repository = _catalog.FindRepository(repository.Id) ?? repository;
        try
        {
            var (slug, key) = (repository.Slug, repository.GitHubKey);
            review = await Task.Run(() => directory is { } local ? _reviews.OpenAsync(local, slug, key, token)
                : slug is not null ? _reviews.OpenRemoteAsync(slug, token)
                : throw new CommandException("It has neither a checkout nor a GitHub remote."), token);
            review = review with { RepositoryKey = key };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error) when (error is CommandException or IOException or JsonException or UnauthorizedAccessException)
        {
            failure = error is GitHubAuthException ? "GitHub sign-in expired." : OneLine(error.Message);
            if (!token.IsCancellationRequested && error is GitHubAuthException auth)
            {
                ShowAuthExpired(auth.Host);
            }
        }

        if (token.IsCancellationRequested)
        {
            return;
        }

        _otherLoading.Remove(repository.Id);
        var again = _otherRefreshAgain.Remove(repository.Id);
        if (review is not null && !FetchedUnderCurrentName(repository, review.Repository))
        {
            // Renamed while it was listed, so the name may belong to another repository now.
            review = null;
            again = true;
        }
        if (!IsCurrent())
        {
            // The repository left the workspace or changed while it was listed.
            _otherReviews.Remove(repository.Id);
            LoadOtherRepositories();
            return;
        }

        _otherSources[repository.Id] = (repository, directory);
        if (review is not null)
        {
            MarkListedLive(repository.Id);
            review = Observe(Stamp(review, repository));
            _otherReviews[repository.Id] = review;
            ClearAuthExpired(review.Repository);
            CacheListing(directory, review);
        }
        DisplayItemTabs();
        // The listing runs in the background, so a message shown since it started, such as an item change's, stays.
        if (!ShowingDocumentStatus)
        {
            if (failure is not null && (Status.Text == statusAtStart || Status.Text == _reviewSummary))
                Status.Text = WithCheckoutNotice($"Couldn't refresh {repository.Slug ?? repository.LocalPath}: {failure}",
                    RepositoryCheckoutNotices());
            else if (failure is null)
                UpdateReviewStatus(keepNewer: Status.Text != statusAtStart);
        }

        // The listing started before the refresh, so it may be from before a rename the refresh checks for.
        if (again && _catalog.FindRepository(repository.Id) is { } refreshed && _otherLoading.Add(repository.Id))
            _ = LoadOtherRepositoryAsync(refreshed, token);
    }

    /// <summary>
    /// The listing of the record's items, under the name the record has now, which GitHub and Git calls for its items use.
    /// A listing from before a rename has no checked remote under the new name, so its remote is checked again.
    /// </summary>
    private ReviewWorkspace? ReviewFor(Guid? id)
    {
        if (RecordOf(id) is not { } record || (ListingFor(record.Id) ?? ItemSource(record)) is not { } listing)
            return null;
        return record.Slug is { } name && !string.Equals(name, listing.Repository, StringComparison.OrdinalIgnoreCase)
            ? listing with { Repository = name, Remote = "", RepositoryKey = record.GitHubKey, RecordId = record.Id }
            : listing;
    }

    /// <summary>A repository's items before its listing loads, in the checkout its repository item uses.</summary>
    private ReviewWorkspace? ItemSource(RepositoryRecord? repository) =>
        repository?.Slug is { } slug
            ? OtherRepositoryDirectory(repository) is { } directory
                ? new(directory, "", slug, [], [], true) { RepositoryKey = repository.GitHubKey, RecordId = repository.Id }
                : new(Path.GetTempPath(), "", slug, [], [], false) { RepositoryKey = repository.GitHubKey, RecordId = repository.Id }
            : null;

    /// <summary>The record an item or listing was loaded for.</summary>
    private static Guid? RecordIdOf(object? item) => item switch
    {
        PullRequest request => request.RecordId,
        Issue issue => issue.RecordId,
        ReviewWorkspace review => review.RecordId,
        _ => null,
    };

    /// <summary>Lists one of the workspace's other repositories again, after any listing of it that's running.</summary>
    private void RelistOther(Guid id)
    {
        if (_otherLoading.Contains(id))
            _otherRefreshAgain.Add(id);
        else if (_catalog.FindRepository(id) is { } repository && _otherLoading.Add(id))
            _ = LoadOtherRepositoryAsync(repository, (_otherLoad ??= new()).Token);
    }

    /// <summary>The checkouts whose sessions the shown workspace lists.</summary>
    private string[] SessionRoots() =>
        [.. (_activeWorkspace?.Repository?.Checkouts ?? [])
            .Concat(OtherRepositories().SelectMany(repository => repository.Checkouts))
            .Distinct(WorkspaceStore.PathComparer)];

    /// <summary>The repository whose checkout, or a worktree of it, a session ran in.</summary>
    private Guid? SessionRepository(CopilotSession session)
    {
        var directory = RepositoryRecord.NormalizePath(session.Directory);
        Guid? best = null;
        var bestLength = -1;
        foreach (var (root, repository) in _sessionRootRepositories)
        {
            var normalized = RepositoryRecord.NormalizePath(root);
            if (normalized.Length > bestLength && (WorkspaceStore.PathComparer.Equals(directory, normalized)
                || directory.StartsWith(normalized.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            {
                best = repository;
                bestLength = normalized.Length;
            }
        }

        return best ?? _catalog.FindRepositoryByPath(session.Directory)?.Id
            ?? ShownWorkspaceRecord?.Items.FirstOrDefault(item =>
                item.Kind == WorkspaceItemKind.Session && item.SessionId == session.Id)?.RepositoryId;
    }

}
