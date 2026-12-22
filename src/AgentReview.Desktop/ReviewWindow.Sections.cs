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
        bool IsCurrent() => OtherRepositories().Contains(repository)
            && WorkspaceStore.PathComparer.Equals(directory, OtherRepositoryDirectory(repository));

        ReviewWorkspace? review = null;
        string? failure = null;
        if (await ReadCacheAsync(directory, directory is null ? repository.GitHubKey : null) is { } cached
            && !token.IsCancellationRequested
            && IsCurrent() && !_otherReviews.ContainsKey(repository.Id))
        {
            _otherReviews[repository.Id] = WithCurrentName(cached.Workspace, CurrentRecord(repository));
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
            review = Observe(review);
            _otherReviews[repository.Id] = review;
            ClearAuthExpired(review.Repository);
            CacheListing(directory, review);
        }
        DisplayItemTabs();
        if (!ShowingDocumentStatus)
        {
            if (failure is not null)
                Status.Text = WithCheckoutNotice($"Couldn't refresh {repository.Slug ?? repository.LocalPath}: {failure}",
                    RepositoryCheckoutNotices());
            else
                UpdateReviewStatus();
        }

        // The listing started before the refresh, so it may be from before a rename the refresh checks for.
        if (again && _catalog.FindRepository(repository.Id) is { } refreshed && _otherLoading.Add(repository.Id))
            _ = LoadOtherRepositoryAsync(refreshed, token);
    }

    /// <summary>The cataloged repository a listing came from, which a rename since doesn't change.</summary>
    private RepositoryRecord? ListingRepository(ReviewWorkspace workspace)
    {
        if (ReferenceEquals(workspace, _workspace) && _activeWorkspace?.Repository is { } primary)
            return primary;
        foreach (var (id, review) in _otherReviews)
        {
            if (ReferenceEquals(review, workspace))
                return _catalog.FindRepository(id);
        }

        return KnownRepository(workspace.Repository);
    }

    /// <summary>
    /// The cataloged repository whose listing or pinned items have the issue, which a name alone can't tell apart from
    /// another repository that has taken the name.
    /// </summary>
    private RepositoryRecord? IssueRecord(Issue issue)
    {
        bool Same(Issue? other) => other is not null && other.Number == issue.Number
            && string.Equals(other.Repository, issue.Repository, StringComparison.OrdinalIgnoreCase);

        if (_workspace is { } primary && primary.Issues.Any(Same) && _activeWorkspace?.Repository is { } active)
            return _catalog.FindRepository(active.Id) ?? active;
        foreach (var (id, review) in _otherReviews)
        {
            if (review.Issues.Any(Same))
                return _catalog.FindRepository(id);
        }

        foreach (var (key, details) in _pinnedDetails)
        {
            if (key.Kind == WorkspaceItemKind.Issue && Same(details.Item as Issue))
                return _catalog.FindRepository(key.Repository);
        }

        return RepositoryIdFor(issue.Repository) is { } listed ? _catalog.FindRepository(listed) : null;
    }

    /// <summary>The review that lists a repository's items, by its <c>host/owner/name</c>.</summary>
    private ReviewWorkspace? ReviewFor(string? repository)
    {
        if (_workspace is { } primary
            && (repository is null || string.Equals(primary.Repository, repository, StringComparison.OrdinalIgnoreCase)))
        {
            return primary;
        }

        return _otherReviews.Values.FirstOrDefault(review =>
            string.Equals(review.Repository, repository, StringComparison.OrdinalIgnoreCase))
            ?? ItemSource(repository is null ? _activeWorkspace?.Repository : KnownRepository(repository));
    }

    /// <summary>A repository's items before its listing loads, in the checkout its repository item uses.</summary>
    private ReviewWorkspace? ItemSource(RepositoryRecord? repository) =>
        repository?.Slug is { } slug
            ? OtherRepositoryDirectory(repository) is { } directory
                ? new(directory, "", slug, [], [], true) { RepositoryKey = repository.GitHubKey }
                : new(Path.GetTempPath(), "", slug, [], [], false) { RepositoryKey = repository.GitHubKey }
            : null;

    /// <summary>The catalog repository an item listed from <paramref name="repository"/> belongs to.</summary>
    private Guid? RepositoryIdFor(string? repository)
    {
        if (repository is not null)
        {
            foreach (var (id, review) in _otherReviews)
            {
                if (string.Equals(review.Repository, repository, StringComparison.OrdinalIgnoreCase))
                {
                    return id;
                }
            }

            if (KnownRepository(repository) is { } known)
                return known.Id;
            if (!string.Equals(_workspace?.Repository, repository, StringComparison.OrdinalIgnoreCase))
                return null;
        }

        return _activeWorkspace?.Repository?.Id;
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
