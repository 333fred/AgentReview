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
        catch (GitHubAuthException failure)
        {
            ShowAuthExpired(failure.Host);
            return (false, $"Couldn't add {reference.Display}: {OneLine(failure.Message)}");
        }

        // A remote-only record takes the new name, so either name finds it later. A checkout's name comes from its
        // remote, which other lookups compare it with, so it keeps that.
        if (known is { LocalPath: null } stale
            && !string.Equals(stale.Slug, resolved.Repository, StringComparison.OrdinalIgnoreCase))
        {
            if (!await RunSettingsChangeAsync(async () =>
                {
                    var current = _catalog.FindRepository(stale.Id) ?? throw new InvalidOperationException(
                        $"{reference.Display} refers to a repository that was removed.");
                    await SaveCatalogAsync(_catalog.ReplaceRepository(current with
                    {
                        Host = parts[0], Owner = parts[1], Name = parts[2],
                    }), _activeWorkspace?.Id, (SavedWorkspaces.SelectedItem as WorkspaceEntry)?.Id);
                    _activeWorkspace = _savedWorkspaces.FirstOrDefault(entry => entry.Id == _activeWorkspace?.Id);
                }))
                return (false, $"Couldn't record the new name of {stale.Slug}: {SettingsStatus.Text}");
            known = _catalog.FindRepository(stale.Id);
        }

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

        await SetWorkspaceItemAsync(workspaceId, new ItemTarget(item, repository.Id, label, resolved.Title,
            known is null ? repository : null), include: true);
        var saved = _catalog.Workspaces.FirstOrDefault(workspace => workspace.Id == workspaceId);
        var added = saved is not null
            && (known is not null ? _catalog.FindRepository(known.Id) : _catalog.FindRepositoryBySlug(resolved.Repository)) is { } kept
            && Contains(saved, item with { RepositoryId = kept.Id });
        return (added, Status.Text ?? "");
    }

    /// <summary>The names GitHub knows cataloged repositories by now, by the names the catalog has.</summary>
    private readonly Dictionary<string, string> _currentRepositoryNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The cataloged repository GitHub now knows by this name, which a checkout's remote or an earlier reference may
    /// still call by its name before a rename. A repository an item was transferred from doesn't match.
    /// </summary>
    private async Task<RepositoryRecord?> FindRenamedRepositoryAsync(string repository, CancellationToken cancellationToken)
    {
        var host = repository[..repository.IndexOf('/')];
        var candidates = _catalog.Repositories.Where(candidate => candidate.Slug is not null
            && string.Equals(candidate.Host, host, StringComparison.OrdinalIgnoreCase)).ToArray();
        var names = await Task.WhenAll(candidates.Select(async candidate =>
        {
            var slug = candidate.Slug!;
            if (_currentRepositoryNames.TryGetValue(slug, out var cached))
                return cached;
            var name = await Task.Run(() => _reviews.FindCurrentNameAsync(slug, cancellationToken), cancellationToken);
            if (name is not null)
                _currentRepositoryNames[slug] = name;
            return name;
        }));
        var match = Array.FindIndex(names, name => string.Equals(name, repository, StringComparison.OrdinalIgnoreCase));
        return match < 0 ? null : _catalog.FindRepository(candidates[match].Id);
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
