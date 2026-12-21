using System.Text.Json;
using AgentReview.Core;
using AgentReview.Desktop.Palette;

namespace AgentReview.Desktop;

/// <summary>Adds pull requests and issues to a workspace from a pasted URL or <c>owner/repo#123</c>.</summary>
public sealed partial class ReviewWindow
{
    /// <summary>
    /// Resolves the reference through gh and adds the item, with its repository, to the workspace. A repository the
    /// catalog doesn't know joins it as remote-only.
    /// </summary>
    /// <returns>Whether the item was added, and what to tell the user either way.</returns>
    internal async Task<(bool Added, string Message)> AddReferenceAsync(Guid workspaceId, string text,
        CancellationToken cancellationToken)
    {
        if (!ItemReference.TryParse(text, out var reference, out var error))
            return (false, error);

        // gh hands an inherited enterprise token to whatever host a command names, so a pasted address alone mustn't
        // choose one.
        var host = reference.Repository[..reference.Repository.IndexOf('/')];
        if (!IsChosenHost(host))
            return (false, $"Couldn't add {reference.Display}: {host} isn't a GitHub host you work with yet. "
                + $"Register a local checkout from {host} first, then add items from it by reference.");

        ResolvedItem resolved;
        try
        {
            resolved = await Task.Run(() => _reviews.ResolveReferenceAsync(reference, cancellationToken), cancellationToken);
        }
        catch (Exception failure) when (failure is CommandException or IOException or JsonException)
        {
            if (failure is GitHubAuthException auth)
                ShowAuthExpired(auth.Host);
            return (false, $"Couldn't add {reference.Display}: {OneLine(failure.Message)}");
        }

        var parts = resolved.Repository.Split('/');
        RepositoryRecord? known;
        try
        {
            known = _catalog.FindRepositoryBySlug(resolved.Repository)
                ?? await FindRenamedRepositoryAsync(resolved.Repository, cancellationToken);
        }
        catch (Exception failure) when (failure is CommandException or IOException)
        {
            if (failure is GitHubAuthException auth)
                ShowAuthExpired(auth.Host);
            return (false, $"Couldn't add {reference.Display}: {OneLine(failure.Message)}");
        }

        // Closing the dialog cancels a slow lookup, which mustn't then add the item anyway.
        cancellationToken.ThrowIfCancellationRequested();
        var repository = known ?? new RepositoryRecord(Guid.NewGuid(), parts[0], parts[1], parts[2]);
        var item = resolved.Kind == WorkspaceItemKind.PullRequest
            ? WorkspaceItem.ForPullRequest(repository.Id, resolved.Number)
            : WorkspaceItem.ForIssue(repository.Id, resolved.Number);
        var display = new ItemReference(repository.Slug!, resolved.Number, resolved.Kind).Display;
        var label = $"{(resolved.Kind == WorkspaceItemKind.PullRequest ? "pull request" : "issue")} {display}";
        var workspace = _catalog.Workspaces.FirstOrDefault(workspace => workspace.Id == workspaceId);
        if (workspace is null)
            return (false, "The workspace was removed.");
        if (Contains(workspace, item))
            return (false, $"{char.ToUpperInvariant(label[0])}{label[1..]} is already in {workspace.Name}.");

        var message = await SetWorkspaceItemAsync(workspaceId, new ItemTarget(item, repository.Id, label, resolved.Title,
            known is null ? repository : null, resolved.Repository), include: true, cancellationToken: cancellationToken,
            wait: true);
        var saved = _catalog.Workspaces.FirstOrDefault(workspace => workspace.Id == workspaceId);
        var added = saved is not null
            && (known is not null ? _catalog.FindRepository(known.Id) : _catalog.FindRepositoryBySlug(resolved.Repository)) is { } kept
            && Contains(saved, item with { RepositoryId = kept.Id });
        return (added, message ?? Status.Text ?? "");
    }

    /// <summary>
    /// Whether the user has already chosen to work with this host: GitHub.com, the host gh is set up for, or one a
    /// cataloged repository comes from.
    /// </summary>
    private bool IsChosenHost(string host) =>
        string.Equals(host, ItemReference.DefaultHost, StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, Environment.GetEnvironmentVariable("GH_HOST"), StringComparison.OrdinalIgnoreCase)
        || _catalog.Repositories.Any(repository => string.Equals(repository.Host, host, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Cataloged repositories by the name GitHub knows them by now, for those found under a name from before a rename.
    /// </summary>
    private readonly Dictionary<string, Guid> _renamedRepositories = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The cataloged repository GitHub now knows by this name, which the catalog may still call by its name before a
    /// rename. That name keeps working, since GitHub redirects it, and review state is kept under it, so the record
    /// keeps it too. A repository an item was transferred from doesn't match.
    /// </summary>
    private async Task<RepositoryRecord?> FindRenamedRepositoryAsync(string repository, CancellationToken cancellationToken)
    {
        // A remembered match is checked again, since the repository may have been renamed once more and its former name
        // taken by another; checking one repository is still cheaper than checking them all.
        if (_renamedRepositories.TryGetValue(repository, out var id))
        {
            _renamedRepositories.Remove(repository);
            if (_catalog.FindRepository(id) is { Slug: { } slug }
                && await Task.Run(() => _reviews.FindRenamedFromAsync([slug], repository, cancellationToken), cancellationToken) is not null)
            {
                _renamedRepositories[repository] = id;
                return _catalog.FindRepository(id);
            }
        }

        // Only matches are remembered, since a repository can be renamed to this name at any time.
        var host = repository[..repository.IndexOf('/')];
        var candidates = _catalog.Repositories.Where(candidate => candidate.Slug is not null
            && string.Equals(candidate.Host, host, StringComparison.OrdinalIgnoreCase)).ToArray();
        var renamed = await Task.Run(() => _reviews.FindRenamedFromAsync(
            [.. candidates.Select(candidate => candidate.Slug!)], repository, cancellationToken), cancellationToken);
        if (Array.Find(candidates, candidate => candidate.Slug == renamed) is not { } match)
            return null;
        _renamedRepositories[repository] = match.Id;
        return _catalog.FindRepository(match.Id);
    }

    /// <summary>A reference typed into the palette, with why it can't be added when it can't.</summary>
    private sealed record GoToReference(string Text, ItemReference? Reference, string? Error);

    /// <summary>Offers to add a pull request or issue reference typed into the palette when it searches those.</summary>
    private IReadOnlyList<GoToItem> GoToReferenceItems(string query, GoToSources sources)
    {
        if ((sources & (GoToSources.PullRequests | GoToSources.Issues)) == 0 || !ItemReference.LooksLikeReference(query)
            || _activeWorkspace is not { } workspace)
            return [];

        var text = query.Trim();
        return ItemReference.TryParse(text, out var reference, out var error)
            ? [new(GoToSources.None, $"Add {reference.Display} to {workspace.Name}", "GitHub",
                new GoToReference(text, reference, null), new GoToIcon("Green", Glyph: "+"))]
            : [new(GoToSources.None, $"Can't add {text}", error, new GoToReference(text, null, error),
                new GoToIcon("Red", Glyph: "!"))];
    }

    private GoToControlPreview ReferencePreview(string title, GoToReference reference) => new(title, () => PreviewCard(title,
        [reference.Error ?? "Press Enter to look it up with the GitHub CLI and add it to this workspace, with its repository."],
        null));

    private async Task OpenGoToReferenceAsync(GoToReference reference)
    {
        // Adding opens nothing, so focus goes back where it was, whether or not the add works.
        _goToRestoreFocus?.Invoke();
        if (reference.Error is not null || _activeWorkspace is not { } workspace)
        {
            Status.Text = reference.Error ?? "Open a workspace to add items to it.";
            return;
        }

        Status.Text = $"Looking up {reference.Reference!.Display}…";
        try
        {
            Status.Text = (await AddReferenceAsync(workspace.Id, reference.Text, _goToLifetime.Token)).Message;
        }
        catch (OperationCanceledException) when (_goToLifetime.IsCancellationRequested)
        {
        }
    }
}
