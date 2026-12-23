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

        RepositoryRecord? known;
        GitHubRepositoryIdentity? identity;
        try
        {
            identity = await Task.Run(() => _reviews.FindRepositoryAsync(resolved.Repository, cancellationToken), cancellationToken);

            // Records with the name are checked first, so one whose repository has been renamed away from it gets its
            // new name rather than the item, even if it was checked earlier in this run.
            var named = _catalog.Repositories.Where(repository =>
                string.Equals(repository.Slug, resolved.Repository, StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var stale in named.Where(repository => identity is not null && repository.GitHubKey is { } key && key != identity.Key))
                ForgetRepositoryCheck(stale.Id);
            await CheckRepositoryNamesAsync(named);
            known = identity is not null ? _catalog.FindRepository(identity.Key) : UnidentifiedRepository(resolved.Repository);
            // Without GitHub's id the name may be another repository's than a record with an id that holds it.
            if (identity is null && _catalog.Repositories.Any(repository => repository.GitHubKey is not null
                && string.Equals(repository.Slug, resolved.Repository, StringComparison.OrdinalIgnoreCase)))
                return (false, $"Couldn't add {reference.Display}: GitHub didn't confirm which repository {resolved.Repository} is.");
            if (known is not null && identity is not null
                && !string.Equals(known.Slug, identity.Repository, StringComparison.Ordinal))
            {
                await ApplyRepositoryIdentityAsync(known, identity);
                known = _catalog.FindRepository(known.Id);
            }
        }
        catch (Exception failure) when (failure is CommandException or IOException or JsonException)
        {
            if (failure is GitHubAuthException auth)
                ShowAuthExpired(auth.Host);
            return (false, $"Couldn't add {reference.Display}: {OneLine(failure.Message)}");
        }

        // Closing the dialog cancels a slow lookup, which mustn't then add the item anyway.
        cancellationToken.ThrowIfCancellationRequested();
        var name = identity?.Repository ?? resolved.Repository;
        var parts = name.Split('/');
        var repository = known ?? new RepositoryRecord(Guid.NewGuid(), parts[0], parts[1], parts[2]) { GitHubId = identity?.Id };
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
            known is null ? repository : null, name), include: true, cancellationToken: cancellationToken,
            wait: true);
        var saved = _catalog.Workspaces.FirstOrDefault(workspace => workspace.Id == workspaceId);
        var added = saved is not null
            && (known is not null ? _catalog.FindRepository(known.Id)
                : identity is not null ? _catalog.FindRepository(identity.Key) : UnidentifiedRepository(name)) is { } kept
            && Contains(saved, item with { RepositoryId = kept.Id });
        return (added, message ?? Status.Text ?? "");
    }

    /// <summary>
    /// A record GitHub hasn't identified yet with this name, which has nothing but the name to be found by.
    /// </summary>
    private RepositoryRecord? UnidentifiedRepository(string repository) => _catalog.Repositories.FirstOrDefault(record =>
        record.GitHubKey is null && string.Equals(record.Slug, repository, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether the user has already chosen to work with this host: GitHub.com, the host gh is set up for, or one a
    /// cataloged repository comes from.
    /// </summary>
    private bool IsChosenHost(string host) =>
        string.Equals(host, ItemReference.DefaultHost, StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, Environment.GetEnvironmentVariable("GH_HOST"), StringComparison.OrdinalIgnoreCase)
        || _catalog.Repositories.Any(repository => string.Equals(repository.Host, host, StringComparison.OrdinalIgnoreCase));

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
