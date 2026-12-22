using System.Text.Json;
using AgentReview.Core;

namespace AgentReview.Desktop;

/// <summary>
/// Keeps cataloged repositories' names in step with GitHub. A record follows its repository through renames by GitHub's
/// id, so a repository that takes over its old name gets a record of its own.
/// </summary>
public sealed partial class ReviewWindow
{
    // Checks of each record's name against GitHub this run, finished or running.
    private readonly Dictionary<Guid, Task> _repositoryChecks = [];
    private readonly HashSet<Guid> _checkedRepositories = [];

    // Records whose last check failed, whose names may belong to another repository by now.
    private readonly HashSet<Guid> _failedChecks = [];

    // Records listed from GitHub by a name that couldn't be checked. Their cached items were stored by id, so only
    // items listed under such a name aren't attributed to the record.
    private readonly HashSet<Guid> _unconfirmedRepositories = [];

    /// <summary>
    /// Checks each record's name against its GitHub id, once a run, before the record is listed or matched by name.
    /// A failed check is tried again next time, and doesn't stop the listing that asked for it.
    /// </summary>
    private Task CheckRepositoryNamesAsync(params IEnumerable<RepositoryRecord?> repositories) =>
        Task.WhenAll(repositories.OfType<RepositoryRecord>().Where(repository => repository.Slug is not null)
            .Select(repository => repository.Id).Distinct().Select(id =>
                _repositoryChecks.TryGetValue(id, out var check) ? check : _repositoryChecks[id] = CheckRepositoryNameAsync(id)));

    /// <summary>Notes that the record's items came from GitHub by its name, which may not have been checked.</summary>
    private void MarkListedLive(Guid id)
    {
        if (_failedChecks.Contains(id))
            _unconfirmedRepositories.Add(id);
    }

    /// <summary>Has the record's name checked again next time, unless a check of it is still running.</summary>
    private void ForgetRepositoryCheck(Guid id)
    {
        if (_repositoryChecks.TryGetValue(id, out var check) && check.IsCompleted)
        {
            _repositoryChecks.Remove(id);
            _checkedRepositories.Remove(id);
        }
    }

    private async Task CheckRepositoryNameAsync(Guid id)
    {
        // Lets the caller record the check before it finishes.
        await Task.Yield();
        var record = _catalog.FindRepository(id);
        try
        {
            if (record?.Slug is not { } slug)
                return;

            var identity = await Task.Run(async () =>
            {
                var named = await _reviews.FindRepositoryAsync(slug, CancellationToken.None);
                // Without an id yet, the record is whichever repository has its name now.
                return record.GitHubKey is not { } key || named?.Key == key ? named
                    : await _reviews.FindRepositoryAsync(key, CancellationToken.None);
            });

            if (_closed || _catalog.FindRepository(id) != record)
            {
                _repositoryChecks.Remove(id);
                return;
            }

            // A repository GitHub won't show by its id may have lost its name to another one, so its name stays
            // unconfirmed and is checked again next time.
            if (identity is not null && await ApplyRepositoryIdentityAsync(record, identity))
            {
                _checkedRepositories.Add(id);
                _failedChecks.Remove(id);
                _unconfirmedRepositories.Remove(id);
            }
            else
            {
                _repositoryChecks.Remove(id);
                _failedChecks.Add(id);
            }
        }
        catch (Exception error) when (error is CommandException or IOException or JsonException)
        {
            _repositoryChecks.Remove(id);
            _failedChecks.Add(id);
        }
    }

    /// <summary>
    /// Gives the record the name GitHub has now for its repository, and GitHub's id when it had none, unless another
    /// record already has that id.
    /// </summary>
    /// <returns>Whether the record has the identity now.</returns>
    private async Task<bool> ApplyRepositoryIdentityAsync(RepositoryRecord record, GitHubRepositoryIdentity identity)
    {
        var parts = identity.Repository.Split('/');
        var updated = record with { Host = parts[0], Owner = parts[1], Name = parts[2], GitHubId = identity.Id };
        if (updated == record)
            return true;
        if (_catalog.FindRepository(identity.Key) is { } other && other.Id != record.Id)
            return true;

        var applied = false;
        await RunSettingsChangeAsync(async () =>
        {
            if (_catalog.FindRepository(record.Id) != record)
                return;

            var catalog = _catalog.ReplaceRepository(updated);
            await Task.Run(() => _store.Save(catalog));
            applied = true;

            // The user may have switched workspaces during the save, so keep whatever is selected now.
            var shown = _activeWorkspace?.Id;
            var selected = SavedWorkspaces.SelectedItem as WorkspaceEntry;
            SetWorkspaceLists(catalog, shown, selected?.Id, keepName: selected is not null);
            _activeWorkspace = _savedWorkspaces.FirstOrDefault(workspace => workspace.Id == shown);
            if (record.Slug is { } old && !string.Equals(old, identity.Repository, StringComparison.OrdinalIgnoreCase))
                RebindRenamed(updated, old);
        }, quiet: true, wait: true);
        return applied;
    }

    /// <summary>
    /// Moves what's loaded for a renamed repository to its new name, so nothing is found, or fetched for it, by a name
    /// another repository may take.
    /// </summary>
    private void RebindRenamed(RepositoryRecord record, string old)
    {
        var name = record.Slug!;
        foreach (var (id, review) in _otherReviews.ToArray())
        {
            if (id == record.Id)
                _otherReviews[id] = Renamed(review);
        }

        foreach (var (pin, details) in _pinnedDetails.ToArray())
        {
            if (pin.Repository == record.Id)
                _pinnedDetails[pin] = (WithRepository(details.Item), details.NeedsRefresh);
        }

        // An open document is the record's if it was opened under its id, or under its old name while no other record
        // has that name.
        var onlyOwner = !_catalog.Repositories.Any(other => other.Id != record.Id
            && string.Equals(other.Slug, old, StringComparison.OrdinalIgnoreCase));
        bool Owns(string? repository, GitHubRepositoryKey? key) => key is { } id ? id == record.GitHubKey
            : onlyOwner && string.Equals(repository, old, StringComparison.OrdinalIgnoreCase);
        if (_shownReview is { Workspace: { } document } shownReview && Owns(document.Repository, shownReview.StateKey))
        {
            shownReview.Workspace = Renamed(document);
            shownReview.Request = shownReview.Request with { Repository = name };
        }
        if (_shownIssue is { } issue && Owns(issue.Repository, null))
        {
            // Its comment and reaction actions are bound to the name it loaded under, so it loads again.
            _shownIssue = issue with { Repository = name };
            _ = ShowIssueAsync(_shownIssue, refresh: true, activate: false);
        }

        if (_workspace is { } primary && _activeWorkspace?.Repository?.Id == record.Id)
            DisplayReview(Renamed(primary));
        else
            DisplayItemTabs();

        // Workspaces shown earlier are restored as they were, so they're listed again instead.
        foreach (var (directory, snapshot) in _reviewCache.ToArray())
        {
            if (record.Checkouts.Contains(directory, WorkspaceStore.PathComparer)
                || string.Equals(snapshot.Workspace.Repository, old, StringComparison.OrdinalIgnoreCase))
                _reviewCache.Remove(directory);
        }

        ReviewWorkspace Renamed(ReviewWorkspace review) => WithCurrentName(review, record);

        object WithRepository(object item) => item switch
        {
            PullRequest request => request with { Repository = name },
            Issue issue => issue with { Repository = name },
            _ => item,
        };
    }

    /// <summary>A listing of the record's repository under the name the record has now, which it may have been saved before.</summary>
    private static ReviewWorkspace WithCurrentName(ReviewWorkspace review, RepositoryRecord? record) =>
        record?.Slug is not { } name || string.Equals(name, review.Repository, StringComparison.Ordinal)
            ? review with { RepositoryKey = record?.GitHubKey ?? review.RepositoryKey }
            : review with
            {
                Repository = name, RepositoryKey = record.GitHubKey,
                PullRequests = [.. review.PullRequests.Select(request => request with { Repository = name })],
                Issues = [.. review.Issues.Select(issue => issue with { Repository = name })],
            };

    /// <summary>
    /// The cataloged repository listed under this <c>host/owner/name</c>, preferring one whose name was checked against
    /// GitHub this run over one that may still have a name from before a rename.
    /// </summary>
    private RepositoryRecord? KnownRepository(string? repository) => repository is null ? null
        : _catalog.Repositories.Where(record => string.Equals(record.Slug, repository, StringComparison.OrdinalIgnoreCase))
            .OrderBy(record => _checkedRepositories.Contains(record.Id) ? 0 : 1).FirstOrDefault();

    /// <summary>
    /// GitHub's id for the repository listed under this name, which review state and cached details use. None while the
    /// record's name couldn't be checked, so items listed under a name another repository may have taken aren't
    /// attributed to it.
    /// </summary>
    private GitHubRepositoryKey? RepositoryKey(string? repository) => ConfirmedKey(KnownRepository(repository));

    /// <summary>The record's GitHub id, unless its name couldn't be checked.</summary>
    private GitHubRepositoryKey? ConfirmedKey(RepositoryRecord? record) =>
        record is not null && !_unconfirmedRepositories.Contains(record.Id) ? record.GitHubKey : null;
}
