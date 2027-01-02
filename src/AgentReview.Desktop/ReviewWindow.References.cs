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

        var result = await AddResolvedAsync(workspaceId, null, repository, resolved, LoadOrigin.Ordinary, cancellationToken,
            statusAuthority, statusNavigation.Value);
        return (result.Outcome == DiscoveryHandoffOutcome.Added, result.Message);
    }

    /// <summary>
    /// Adds a pull request or issue GitHub has resolved, with its repository. A repository the catalog knows by the same
    /// host and ID keeps its record, whatever it's called now.
    /// </summary>
    /// <param name="workspaceName">
    /// The destination's name when a discovery page asked, to explain its removal since and to name the item if saving
    /// fails. Null for pasted references, which keep the workspace-level failure text.
    /// </param>
    private async Task<(DiscoveryHandoffOutcome Outcome, string Message)> AddResolvedAsync(Guid workspaceId, string? workspaceName,
        RepositoryRecord repository, ResolvedItem resolved, LoadOrigin origin, CancellationToken cancellationToken,
        StatusAuthority statusAuthority, LatestOnly.Stamp statusNavigation, bool verified = false)
    {
        // Closing the dialog cancels a slow lookup, which mustn't then add the item anyway.
        cancellationToken.ThrowIfCancellationRequested();
        var target = TargetFor(repository, resolved, origin, verified);
        var workspace = _catalog.Workspaces.FirstOrDefault(workspace => workspace.Id == workspaceId);
        if (workspace is null)
            return (DiscoveryHandoffOutcome.Failed, workspaceName is null ? "The workspace was removed."
                : $"Couldn't add {target.Label}: {workspaceName} was removed.");
        var result = await SetWorkspaceItemResultAsync(workspaceId, target, include: true, pin: false,
            cancellationToken: cancellationToken, statusAuthority: statusAuthority,
            capturedStatusNavigation: statusNavigation, nameItemInFailure: workspaceName is not null);
        return result.Changed ? (DiscoveryHandoffOutcome.Added, result.Message!)
            : result.Message is { } failure ? (DiscoveryHandoffOutcome.Failed, failure)
            : (DiscoveryHandoffOutcome.AlreadyPresent,
                $"{char.ToUpperInvariant(target.Label[0])}{target.Label[1..]} is already in {workspace.Name}.");
    }

    private ItemTarget TargetFor(RepositoryRecord repository, ResolvedItem resolved, LoadOrigin origin, bool verified = false)
    {
        if (_catalog.FindRepositoryByIdentity(repository.Host!, repository.GitHubId!.Value) is { } known)
            repository = repository with { Id = known.Id };
        var item = resolved.Kind == WorkspaceItemKind.PullRequest
            ? WorkspaceItem.ForPullRequest(repository.Id, resolved.Number)
            : WorkspaceItem.ForIssue(repository.Id, resolved.Number);
        var display = new ItemReference(repository.Slug!, resolved.Number, resolved.Kind).Display;
        var label = $"{(resolved.Kind == WorkspaceItemKind.PullRequest ? "pull request" : "issue")} {display}";
        // The repository was looked up after the item, so its name is the newer one if it was renamed in between.
        return new ItemTarget(item, repository.Id, label, resolved.Title, origin.For(repository.Slug, resolved.Number), repository,
            repository.Slug, verified ? repository.GitHubId : null);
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
