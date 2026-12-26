using System.Text.Json;
using AgentReview.Core;
using AgentReview.Desktop.Palette;

namespace AgentReview.Desktop;

/// <summary>Adds pull requests and issues to a workspace from a pasted URL or <c>owner/repo#123</c>.</summary>
public sealed partial class ReviewWindow
{
    private readonly LatestOnly _paletteReferenceStatus = new();

    private LatestOnly.Stamp ReservePaletteReferenceStatus()
    {
        InvalidateStatusAuthority();
        using var request = _paletteReferenceStatus.Begin();
        return _paletteReferenceStatus.Capture();
    }

    /// <summary>
    /// Resolves the reference through gh and adds the item, with its repository, to the workspace. A repository the
    /// catalog doesn't know joins it as remote-only.
    /// </summary>
    /// <returns>Whether the item was added, and what to tell the user either way.</returns>
    internal async Task<(bool Added, string Message)> AddReferenceAsync(Guid workspaceId, string text,
        CancellationToken cancellationToken, StatusAuthority? statusAuthority = null,
        LatestOnly.Stamp? statusNavigation = null, Func<bool>? canShowAuth = null)
    {
        statusAuthority ??= CaptureStatus();
        statusNavigation ??= _statusNavigation.Capture();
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
            if (failure is GitHubAuthException auth && (canShowAuth?.Invoke() ?? statusAuthority.IsCurrent))
                ShowAuthExpired(auth.Host);
            return (false, $"Couldn't add {reference.Display}: {OneLine(failure.Message)}");
        }

        RepositoryRecord repository;
        try
        {
            repository = await Task.Run(() => _reviews.ResolveRepositoryAsync(resolved.Repository, cancellationToken),
                cancellationToken);
        }
        catch (Exception failure) when (failure is CommandException or IOException or JsonException)
        {
            if (failure is GitHubAuthException auth && (canShowAuth?.Invoke() ?? statusAuthority.IsCurrent))
                ShowAuthExpired(auth.Host);
            return (false, $"Couldn't add {reference.Display}: {OneLine(failure.Message)}");
        }

        // Closing the dialog cancels a slow lookup, which mustn't then add the item anyway.
        cancellationToken.ThrowIfCancellationRequested();
        var known = _catalog.FindRepositoryByIdentity(repository.Host!, repository.GitHubId!.Value);
        if (known is not null)
            repository = repository with { Id = known.Id };
        var item = resolved.Kind == WorkspaceItemKind.PullRequest
            ? WorkspaceItem.ForPullRequest(repository.Id, resolved.Number)
            : WorkspaceItem.ForIssue(repository.Id, resolved.Number);
        var display = new ItemReference(repository.Slug!, resolved.Number, resolved.Kind).Display;
        var label = $"{(resolved.Kind == WorkspaceItemKind.PullRequest ? "pull request" : "issue")} {display}";
        var workspace = _catalog.Workspaces.FirstOrDefault(workspace => workspace.Id == workspaceId);
        if (workspace is null)
            return (false, "The workspace was removed.");
        var result = await SetWorkspaceItemResultAsync(workspaceId, new ItemTarget(item, repository.Id, label, resolved.Title,
            repository, resolved.Repository), include: true, pin: false,
            cancellationToken: cancellationToken, statusAuthority: statusAuthority,
            capturedStatusNavigation: statusNavigation);
        return (result.Changed, result.Message ?? $"{char.ToUpperInvariant(label[0])}{label[1..]} is already in {workspace.Name}.");
    }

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

        var referenceStatus = ReservePaletteReferenceStatus();
        var lookupStatus = $"Looking up {reference.Reference!.Display}…";
        Status.Text = lookupStatus;
        var statusAuthority = CaptureStatus(() => referenceStatus.IsCurrent);
        var statusNavigation = _statusNavigation.Capture();
        var selectionVersion = _workspaceSelectionVersion;
        try
        {
            var result = await AddReferenceAsync(workspace.Id, reference.Text, _goToLifetime.Token,
                statusAuthority, statusNavigation, () => referenceStatus.IsCurrent && Status.Text == lookupStatus
                    && _activeWorkspaceId == workspace.Id && _workspaceSelectionVersion == selectionVersion);
            if (referenceStatus.IsCurrent && Status.Text == lookupStatus)
                Status.Text = result.Message;
        }
        catch (OperationCanceledException) when (_goToLifetime.IsCancellationRequested)
        {
        }
    }
}
