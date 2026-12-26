using System.Text.Json;
using Avalonia.Threading;
using AgentReview.Core;

namespace AgentReview.Desktop;

/// <summary>
/// Loads the workspace's additional repositories from their checkouts or from GitHub.
/// </summary>
public sealed partial class ReviewWindow
{
    private readonly Dictionary<Guid, ReviewWorkspace> _otherReviews = [];
    private readonly Dictionary<Guid, (RepositoryRecord Repository, string? Directory)> _otherSources = [];
    private sealed record OtherListing(RepositoryRecord Repository, string? Directory, TaskCompletionSource<bool> Verified);
    private readonly Dictionary<Guid, OtherListing> _otherLoading = [];
    private readonly Dictionary<Guid, OtherListing> _otherVersions = [];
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
        _otherVersions.Clear();
        foreach (var loading in _otherLoading.Values)
            loading.Verified.TrySetResult(false);
        _otherLoading.Clear();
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
            if (!current.Any(repository => SameOtherSource(repository, source.Repository, source.Directory)))
            {
                _otherReviews.Remove(id);
                _otherSources.Remove(id);
                _otherVersions.Remove(id);
            }
        }
        foreach (var (id, loading) in _otherLoading.ToArray())
        {
            if (!current.Any(repository => SameOtherSource(repository, loading.Repository, loading.Directory)))
            {
                loading.Verified.TrySetResult(false);
                _otherLoading.Remove(id);
                _otherVersions.Remove(id);
            }
        }

        _otherLoad ??= new CancellationTokenSource();
        var token = _otherLoad.Token;
        foreach (var repository in current)
        {
            if (!_otherSources.ContainsKey(repository.Id) && !_otherLoading.ContainsKey(repository.Id))
                StartOtherRepository(repository, token);
        }
    }

    private void StartOtherRepository(RepositoryRecord repository, CancellationToken token)
    {
        var directory = OtherRepositoryDirectory(repository);
        var loading = new OtherListing(repository, directory, new(TaskCreationOptions.RunContinuationsAsynchronously));
        _otherLoading[repository.Id] = loading;
        _otherVersions[repository.Id] = loading;
        Track(LoadOtherRepositoryAsync(loading, token));
    }

    private async Task LoadOtherRepositoryAsync(OtherListing loading, CancellationToken token)
    {
        var repository = loading.Repository;
        var directory = loading.Directory;
        bool IsCurrent() => _otherLoading.GetValueOrDefault(repository.Id) == loading
            && OtherRepositories().Any(current => SameOtherSource(current, repository, directory));
        ReviewWorkspace? review = null;
        string? failure = null;
        var cacheRead = await ReadCacheAsync(directory, repository.GitHubIdentity);
        if (cacheRead.State == CacheReadState.Closed)
        {
            loading.Verified.TrySetResult(false);
            return;
        }
        if (cacheRead.State == CacheReadState.Hit && cacheRead.Value is { } cached && !token.IsCancellationRequested
            && IsCurrent() && !_otherReviews.ContainsKey(repository.Id))
        {
            _otherReviews[repository.Id] = cached.Workspace;
            // Recording its source lets a checkout change drop the cached listing before the refresh finishes.
            _otherSources[repository.Id] = (repository, directory);
            DisplayItemTabs();
        }

        try
        {
            if (repository.GitHubIdentity is not null)
                review = await Task.Run(() => _reviews.OpenRepositoryAsync(repository, directory, token, async source =>
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!token.IsCancellationRequested && IsCurrent())
                        {
                            _otherReviews[repository.Id] = _otherReviews.TryGetValue(repository.Id, out var cached)
                                ? source with { PullRequests = cached.PullRequests, Issues = cached.Issues }
                                : source;
                            _otherSources[repository.Id] = (repository, directory);
                            DisplayItemTabs();
                            UpdateVerifiedRepositoryDisplay(source);
                            ResumeVerifiedConversation(source, () => !token.IsCancellationRequested
                                && _otherVersions.GetValueOrDefault(repository.Id) == loading);
                            loading.Verified.TrySetResult(true);
                        }
                    });
                }), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            loading.Verified.TrySetResult(false);
            return;
        }
        catch (Exception error) when (error is CommandException or IOException or JsonException or UnauthorizedAccessException)
        {
            failure = error is GitHubAuthException ? "GitHub sign-in expired." : OneLine(error.Message);
            if (!token.IsCancellationRequested && IsCurrent() && error is GitHubAuthException auth)
            {
                ShowAuthExpired(auth.Host);
            }
        }

        if (token.IsCancellationRequested)
        {
            loading.Verified.TrySetResult(false);
            return;
        }

        loading.Verified.TrySetResult(false);
        if (!IsCurrent())
            return;

        _otherLoading.Remove(repository.Id);

        _otherSources[repository.Id] = (repository, directory);
        if (review is not null)
        {
            review = Observe(review);
            _otherReviews[repository.Id] = review;
            ClearAuthExpired(review.Repository);
            CacheListing(directory, review);
            Track(RecordRepositoryNameAsync(repository.Id, review));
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
    }

    private bool SameOtherSource(RepositoryRecord current, RepositoryRecord previous, string? directory) =>
        current.Id == previous.Id && current.GitHubIdentity == previous.GitHubIdentity
        && WorkspaceStore.PathComparer.Equals(OtherRepositoryDirectory(current), directory);

    /// <summary>The review that lists a repository's items, by its GitHub identity.</summary>
    private ReviewWorkspace? ReviewFor(string? repository)
    {
        if (repository is null)
            return null;
        if (_workspace is { } primary
            && string.Equals(primary.RepositoryIdentity, repository, StringComparison.Ordinal))
        {
            return primary;
        }

        return _otherReviews.Values.FirstOrDefault(review =>
            string.Equals(review.RepositoryIdentity, repository, StringComparison.Ordinal))
            ?? ItemSource(_catalog.Repositories.FirstOrDefault(record => record.GitHubIdentity == repository));
    }

    private ReviewWorkspace CurrentLive(ReviewWorkspace source)
    {
        if (source.RepositoryIdentity is not { } identity || ReviewFor(identity) is not { IsLive: true } current)
            throw new CommandException("Refresh this repository successfully before using its GitHub items.");
        return source with
        {
            Repository = current.Repository,
            Remote = source.HasCheckout && current.HasCheckout
                && WorkspaceStore.PathComparer.Equals(RepositoryRecord.NormalizePath(source.Directory),
                    RepositoryRecord.NormalizePath(current.Directory)) ? current.Remote : source.Remote,
            IsLive = true,
        };
    }

    /// <summary>A repository's items before its listing loads, in the checkout its repository item uses.</summary>
    private ReviewWorkspace? ItemSource(RepositoryRecord? repository) =>
        repository?.Slug is { } slug
            ? OtherRepositoryDirectory(repository) is { } directory
                ? new(directory, "", slug, [], [], true) { RepositoryIdentity = repository.GitHubIdentity }
                : new(Path.GetTempPath(), "", slug, [], [], false) { RepositoryIdentity = repository.GitHubIdentity }
            : null;

    /// <summary>The catalog repository an item listed from <paramref name="repository"/> belongs to.</summary>
    private Guid? RepositoryIdFor(string? repository)
    {
        return repository is null ? null
            : _catalog.Repositories.FirstOrDefault(record => record.GitHubIdentity == repository)?.Id;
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
