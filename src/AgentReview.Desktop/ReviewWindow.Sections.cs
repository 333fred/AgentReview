using System.Text.Json;
using AgentReview.Core;

namespace AgentReview.Desktop;

/// <summary>
/// Loads the workspace's additional repositories from their checkouts or from GitHub.
/// </summary>
public sealed partial class ReviewWindow
{
    private readonly Dictionary<string, ReviewWorkspace> _otherReviews = [];
    private readonly Dictionary<string, string?> _otherSources = [];
    private readonly HashSet<string> _otherLoading = [];
    private CancellationTokenSource? _otherLoad;
    private IReadOnlyList<string> _sessionRoots = [];
    private HashSet<string> _sessionPins = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _sessionRootRepositories = new(WorkspaceStore.PathComparer);

    /// <summary>The shown workspace's repositories other than the one its review opens, in item order.</summary>
    private RepositoryRecord[] OtherRepositories()
    {
        if (ShownWorkspaceRecord is not { } workspace)
        {
            return [];
        }

        var primary = _activeWorkspace?.Repository?.Id;
        return [.. workspace.Items.Select(item => item.RepositoryId).OfType<string>().Distinct()
            .Where(id => id != primary).Select(_catalog.FindRepository).OfType<RepositoryRecord>()];
    }

    private void ResetOtherRepositories()
    {
        _otherLoad?.Cancel();
        _otherLoad = null;
        _otherReviews.Clear();
        _otherSources.Clear();
        _otherLoading.Clear();
    }

    /// <summary>
    /// Forgets listings of repositories that left the workspace or whose checkout or remote changed, then starts listing
    /// the repositories that haven't been listed yet.
    /// </summary>
    private void LoadOtherRepositories()
    {
        var current = OtherRepositories();
        foreach (var (id, directory) in _otherSources.ToArray())
        {
            if (Array.Find(current, repository => repository.Id == id) is not { } source
                || !WorkspaceStore.PathComparer.Equals(OtherRepositoryDirectory(source), directory))
            {
                _otherReviews.Remove(id);
                _otherSources.Remove(id);
            }
        }

        _otherLoad ??= new CancellationTokenSource();
        var token = _otherLoad.Token;
        foreach (var repository in current)
        {
            if (repository.Host is not null && !_otherSources.ContainsKey(repository.Id) && _otherLoading.Add(repository.Id))
            {
                _ = LoadOtherRepositoryAsync(repository, token);
            }
        }
    }

    private async Task LoadOtherRepositoryAsync(RepositoryRecord repository, CancellationToken token)
    {
        var directory = OtherRepositoryDirectory(repository);
        bool IsCurrent() => Array.Find(OtherRepositories(), current => current.Id == repository.Id) is { } current
            && WorkspaceStore.PathComparer.Equals(directory, OtherRepositoryDirectory(current));

        ReviewWorkspace? review = null;
        string? failure = null;
        if (await ReadCacheAsync(repository.Id) is { } cached && !token.IsCancellationRequested
            && IsCurrent() && !_otherReviews.ContainsKey(repository.Id))
        {
            _otherReviews[repository.Id] = InCheckout(cached.Workspace, directory);
            // Recording its source lets a checkout change drop the cached listing before the refresh finishes.
            _otherSources[repository.Id] = directory;
            DisplayItemTabs();
        }

        try
        {
            review = await Task.Run(() => _reviews.OpenAsync(repository, directory, token), token);
            await RecordRepositoryNameAsync(review, token);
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
        if (!IsCurrent())
        {
            // The repository left the workspace or changed while it was listed.
            _otherReviews.Remove(repository.Id);
            LoadOtherRepositories();
            return;
        }

        _otherSources[repository.Id] = directory;
        if (review is not null)
        {
            review = Observe(review);
            _otherReviews[repository.Id] = review;
            ClearAuthExpired(review.Repository);
            CacheListing(review);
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

    /// <summary>The review that lists a repository's items, by its repository ID.</summary>
    private ReviewWorkspace? ReviewFor(string? repository)
    {
        if (_workspace is { } primary
            && (repository is null || string.Equals(primary.Repository, repository, StringComparison.OrdinalIgnoreCase)))
        {
            return primary;
        }

        return (repository is null ? null : _otherReviews.GetValueOrDefault(repository))
            ?? ItemSource(repository is null ? _activeWorkspace?.Repository : _catalog.FindRepository(repository));
    }

    /// <summary>A repository's items before its listing loads, in the checkout its repository item uses.</summary>
    private ReviewWorkspace? ItemSource(RepositoryRecord? repository) =>
        repository is { Host: not null }
            ? OtherRepositoryDirectory(repository) is { } directory
                ? new ReviewWorkspace(directory, "", repository.Id, [], [], true) { RepositoryName = repository.Slug }
                : new ReviewWorkspace(Path.GetTempPath(), "", repository.Id, [], [], false) { RepositoryName = repository.Slug }
            : null;

    /// <summary>The catalog repository an item listed from <paramref name="repository"/> belongs to.</summary>
    private string? RepositoryIdFor(string? repository) =>
        repository is null ? _activeWorkspace?.Repository?.Id : _catalog.FindRepository(repository)?.Id;

    private string? RepositoryName(string? repository) => repository is null ? null
        : _catalog.FindRepository(repository)?.Slug ?? ReviewFor(repository)?.RepositoryName;

    /// <summary>The checkouts whose sessions the shown workspace lists.</summary>
    private string[] SessionRoots() =>
        [.. (_activeWorkspace?.Repository?.Checkouts ?? [])
            .Concat(OtherRepositories().SelectMany(repository => repository.Checkouts))
            .Distinct(WorkspaceStore.PathComparer)];

    /// <summary>The repository whose checkout, or a worktree of it, a session ran in.</summary>
    private string? SessionRepository(CopilotSession session)
    {
        return RootRepository(_sessionRootRepositories, session.Directory)
            ?? _catalog.FindRepositoryByPath(session.Directory)?.Id
            ?? ShownWorkspaceRecord?.Items.FirstOrDefault(item =>
                item.Kind == WorkspaceItemKind.Session && item.SessionId == session.Id)?.RepositoryId;
    }

    /// <summary>The repository of the innermost root that contains <paramref name="directory"/>.</summary>
    private static string? RootRepository(IEnumerable<KeyValuePair<string, string?>> roots, string directory)
    {
        directory = RepositoryRecord.NormalizePath(directory);
        string? best = null;
        var bestLength = -1;
        foreach (var (root, repository) in roots)
        {
            var normalized = RepositoryRecord.NormalizePath(root);
            if (repository is not null && normalized.Length > bestLength && (WorkspaceStore.PathComparer.Equals(directory, normalized)
                || directory.StartsWith(normalized.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            {
                best = repository;
                bestLength = normalized.Length;
            }
        }

        return best;
    }

}
