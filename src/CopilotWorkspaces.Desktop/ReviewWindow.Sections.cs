using System.Text.Json;
using Avalonia.Controls;
using CopilotWorkspaces.Core;

namespace CopilotWorkspaces.Desktop;

/// <summary>A row that starts one repository's items in a sidebar section. It can't be selected.</summary>
public sealed record RepositoryHeading(string Title, string Detail);

/// <summary>
/// A workspace's repositories beyond the one it opens each get a group in the pull request and issue sections, listed
/// from their checkout, or from GitHub when they have none.
/// </summary>
public sealed partial class ReviewWindow
{
    private readonly Dictionary<Guid, ReviewWorkspace> _otherReviews = [];
    private readonly Dictionary<Guid, string> _otherFailures = [];
    private readonly Dictionary<Guid, RepositoryRecord> _otherSources = [];
    private readonly HashSet<Guid> _otherLoading = [];
    private CancellationTokenSource? _otherLoad;
    private string? _primaryFailure;
    private IReadOnlyList<string> _sessionRoots = [];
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
        _otherFailures.Clear();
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
        foreach (var (id, source) in _otherSources.ToArray())
        {
            if (!current.Contains(source))
            {
                _otherReviews.Remove(id);
                _otherFailures.Remove(id);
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
        ReviewWorkspace? review = null;
        string? failure = null;
        if (await ReadCacheAsync(repository.LocalPath, repository.Slug) is { } cached && !token.IsCancellationRequested
            && OtherRepositories().Contains(repository) && !_otherReviews.ContainsKey(repository.Id))
        {
            _otherReviews[repository.Id] = cached.Workspace;
            DisplayRequests(_workspace);
            DisplayIssues(_workspace);
            DisplaySessions();
        }

        try
        {
            review = await Task.Run(() => repository.LocalPath is { } local ? _reviews.OpenAsync(local, token)
                : repository.Slug is { } slug ? _reviews.OpenRemoteAsync(slug, token)
                : throw new CommandException("It has neither a checkout nor a GitHub remote."), token);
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
        if (!OtherRepositories().Contains(repository))
        {
            // The repository left the workspace or changed while it was listed.
            _otherReviews.Remove(repository.Id);
            LoadOtherRepositories();
            return;
        }

        _otherSources[repository.Id] = repository;
        if (review is not null)
        {
            _otherReviews[repository.Id] = review;
            _otherFailures.Remove(repository.Id);
            ClearAuthExpired(review.Repository);
            CacheListing(repository.LocalPath, review);
        }
        else
        {
            _otherFailures[repository.Id] = failure!;
        }

        DisplayRequests(_workspace);
        DisplayIssues(_workspace);
        DisplaySessions();
        if (_shownReview is null)
        {
            UpdateReviewStatus();
        }
    }
    /// <summary>
    /// Lists the primary repository's items, then a heading and the items of each other repository. A workspace with one
    /// repository has no headings.
    /// </summary>
    private List<object> ComposeSections<T>(ReviewWorkspace? primary, Func<ReviewWorkspace, Guid?, IReadOnlyList<T>> compose)
        where T : class
    {
        var rows = new List<object>();
        var others = OtherRepositories();
        if (others.Length > 0 && _activeWorkspace?.Repository is { } primaryRepository)
        {
            rows.Add(Heading(primaryRepository, primary is not null ? null
                : _primaryFailure is { } failure ? $"Couldn't load: {failure}" : "Loading…"));
        }

        if (primary is not null)
        {
            rows.AddRange(compose(primary, _activeWorkspace?.Repository?.Id));
        }

        foreach (var repository in others)
        {
            _otherReviews.TryGetValue(repository.Id, out var review);
            var failed = _otherFailures.TryGetValue(repository.Id, out var failure);
            rows.Add(Heading(repository, review is not null ? failed ? $"Showing cached items: {failure}" : null
                : failed ? $"Couldn't load: {failure}" : "Loading…"));
            if (review is not null)
            {
                rows.AddRange(compose(review, repository.Id));
            }
        }

        return rows;
    }

    private static RepositoryHeading Heading(RepositoryRecord repository, string? state)
    {
        var title = repository is { Owner: { } owner, Name: { } name } ? $"{owner}/{name}"
            : Path.GetFileName(repository.LocalPath) is { Length: > 0 } folder ? folder : "Repository";
        var detail = repository.LocalPath ?? $"{repository.Slug} · no local checkout";
        return state is null ? new(title, detail) : new($"{title} · {state}", state);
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
            string.Equals(review.Repository, repository, StringComparison.OrdinalIgnoreCase));
    }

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

            if (_workspace is { } primary && !string.Equals(primary.Repository, repository, StringComparison.OrdinalIgnoreCase))
            {
                return _catalog.FindRepositoryBySlug(repository)?.Id;
            }
        }

        return _activeWorkspace?.Repository?.Id;
    }

    /// <summary>The checkouts whose sessions the shown workspace lists.</summary>
    private string[] SessionRoots() =>
        [.. (_activeWorkspace?.Directory is { } directory ? [directory] : Array.Empty<string>())
            .Concat(_activeWorkspace?.Repository?.OtherCheckouts ?? [])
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

        return best ?? _catalog.FindRepositoryByPath(session.Directory)?.Id ?? _activeWorkspace?.Repository?.Id;
    }

    /// <summary>The nearest selectable row from <paramref name="index"/>, moving by <paramref name="step"/>.</summary>
    private static int SelectableIndex(ListBox list, int index, int step)
    {
        for (; index >= 0 && index < list.ItemCount; index += step)
        {
            if (list.Items[index] is not RepositoryHeading)
            {
                return index;
            }
        }

        return list.SelectedIndex;
    }
}
