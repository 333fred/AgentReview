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
                _repositoryChecks.TryGetValue(id, out var check) ? check : _repositoryChecks[id] = CheckRepositoryNameAsync(id, 0)));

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

    private async Task CheckRepositoryNameAsync(Guid id, int edits)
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

            if (_closed)
            {
                _repositoryChecks.Remove(id);
                _failedChecks.Add(id);
                return;
            }

            // The record was edited during the lookup, so the record as it is now is checked instead; callers waiting
            // on this check list by its name afterward. A record that keeps changing is left unconfirmed for now.
            if (_catalog.FindRepository(id) != record)
            {
                if (edits < 3)
                {
                    await CheckRepositoryNameAsync(id, edits + 1);
                }
                else
                {
                    _repositoryChecks.Remove(id);
                    _failedChecks.Add(id);
                }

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
            if (!string.Equals(record.Slug, identity.Repository, StringComparison.OrdinalIgnoreCase))
                ReloadRenamed(updated);
        }, quiet: true, wait: true);
        return applied;
    }

    /// <summary>
    /// Lists and opens again what was loaded for a renamed repository. What's loaded keeps the record's id, so it can't
    /// be taken for the repository that has the old name now; whatever was fetched under the old name is replaced.
    /// </summary>
    private void ReloadRenamed(RepositoryRecord record)
    {
        foreach (var (directory, _) in _reviewCache.Where(entry => entry.Value.Workspace.RecordId == record.Id).ToArray())
            _reviewCache.Remove(directory);

        foreach (var (pin, details) in _pinnedDetails.ToArray())
        {
            if (pin.Repository == record.Id)
                _pinnedDetails[pin] = (details.Item, true);
        }

        if (_otherSources.ContainsKey(record.Id) || _otherLoading.Contains(record.Id))
            RelistOther(record.Id);

        if (OpenReview() is { Request.RecordId: { } reviewRecord } review && reviewRecord == record.Id
            && ReviewFor(record.Id) is { } source)
            _ = OpenPullRequestAsync(source, review.Request, activate: DocumentShown);
        if (_shownIssue is { RecordId: { } issueRecord } issue && issueRecord == record.Id)
            _ = ShowIssueAsync(issue, refresh: false, activate: _showingIssue);

        if (_activeWorkspace is { Repository.Id: var primary } active && primary == record.Id && _workspace is not null)
            _ = RefreshPrimaryAsync(active.Directory, token => OpenPrimaryAsync(active, token), "earlier");
        else
            DisplayItemTabs();
    }

    /// <summary>The record an item or listing was loaded for.</summary>
    private RepositoryRecord? RecordOf(Guid? id) => id is { } known ? _catalog.FindRepository(known) : null;

    /// <summary>
    /// Whether a result fetched from GitHub under <paramref name="name"/> is the record's: it isn't once the record's
    /// repository has been renamed, since another repository may have that name now. Such results are fetched again.
    /// </summary>
    private bool FetchedUnderCurrentName(RepositoryRecord? record, string? name) =>
        CurrentRecord(record)?.Slug is not { } current || string.Equals(current, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The listing, and its items, marked as the record's, with GitHub's id on its pull requests when the record's name
    /// has been checked, which their heads are recorded under.
    /// </summary>
    private ReviewWorkspace Stamp(ReviewWorkspace listing, RepositoryRecord? record)
    {
        if (CurrentRecord(record) is not { } current)
            return listing;
        var key = ConfirmedKey(current);
        return listing with
        {
            RecordId = current.Id, RepositoryKey = current.GitHubKey,
            PullRequests = [.. listing.PullRequests.Select(request => request with { RecordId = current.Id, RepositoryKey = key })],
            Issues = [.. listing.Issues.Select(issue => issue with { RecordId = current.Id })],
        };
    }

    /// <summary>An item marked as the record's, as <see cref="Stamp(ReviewWorkspace, RepositoryRecord?)"/> marks a listing's.</summary>
    private T Stamp<T>(T item, RepositoryRecord? record) where T : class => CurrentRecord(record) is not { } current ? item
        : item switch
        {
            PullRequest request => (T)(object)(request with { RecordId = current.Id, RepositoryKey = ConfirmedKey(current) }),
            Issue issue => (T)(object)(issue with { RecordId = current.Id }),
            _ => item,
        };

    /// <summary>
    /// A cataloged repository with this <c>host/owner/name</c>, for names that come without GitHub's id, such as a
    /// Copilot session's repository. Review state is never found this way.
    /// </summary>
    private RepositoryRecord? RepositoryNamed(string? repository) => repository is null ? null
        : _catalog.Repositories.Where(record => string.Equals(record.Slug, repository, StringComparison.OrdinalIgnoreCase))
            .OrderBy(record => _checkedRepositories.Contains(record.Id) ? 0 : 1).FirstOrDefault();

    /// <summary>The record's GitHub id, unless its name couldn't be checked.</summary>
    private GitHubRepositoryKey? ConfirmedKey(RepositoryRecord? record) =>
        record is not null && !_unconfirmedRepositories.Contains(record.Id) ? record.GitHubKey : null;
}
