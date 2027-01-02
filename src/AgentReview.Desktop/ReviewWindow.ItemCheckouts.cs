using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using AgentReview.Core;
using AgentReview.Desktop.Palette;

namespace AgentReview.Desktop;

public sealed partial class ReviewWindow
{
    private WorkspaceItem? SavedItem(WorkspaceItem target) => ShownWorkspaceRecord?.Items
        .FirstOrDefault(item => WorkspaceCatalog.SameTarget(item, target));

    private WorkspaceItem? RepositoryItem(RepositoryRecord repository) =>
        SavedItem(new WorkspaceItem(Guid.Empty, WorkspaceItemKind.Repository, repository.Id));

    private string? OtherRepositoryDirectory(RepositoryRecord repository) =>
        RepositoryItem(repository)?.ResolveCheckout(repository) ?? repository.LocalPath;

    private string? RepositoryCheckoutNotice(RepositoryRecord? repository) =>
        repository is null ? null : ItemCheckoutNotice(RepositoryItem(repository), repository);

    private static string? ItemCheckoutNotice(WorkspaceItem? item, RepositoryRecord repository) =>
        item?.CheckoutMissingFrom(repository) != true ? null
        : repository.LocalPath is { } primary
            ? $"Saved checkout is no longer registered; using primary checkout {OneLine(primary)}."
            : "Saved checkout is no longer registered; no primary checkout is available.";

    private static string WithCheckoutNotice(string message, string? notice) =>
        notice is null ? message : $"{notice} · {message}";

    private string? RepositoryCheckoutNotices()
    {
        var notices = OtherRepositories().Prepend(_activeWorkspace?.Repository).OfType<RepositoryRecord>()
            .Select(repository => RepositoryCheckoutNotice(repository) is { } notice
                ? $"{RepositoryTitle(repository)}: {notice}" : null)
            .OfType<string>().ToArray();
        return notices.Length == 0 ? null : string.Join(" · ", notices);
    }

    private ItemCheckout? ResolveItemCheckout(object row)
    {
        if (DescribeItem(row) is not { Repository: { } id } target || SavedItem(target.Item) is not { } item
            || _catalog.FindRepository(id) is not { } repository)
            return null;

        return new(item.ResolveCheckout(repository), ItemCheckoutNotice(item, repository), item.Checkout is not null);
    }

    private sealed record ItemCheckout(string? Directory, string? Notice, bool IsAssigned);

    private WorkspaceItem? UnassignedWorktreeItem(ItemTarget target) =>
        SavedItem(target.Item) is { Checkout: null, Kind: WorkspaceItemKind.PullRequest or WorkspaceItemKind.Issue } item
            ? item : null;

    private bool CheckoutWorkspaceItemFromKey(ListBox list)
    {
        if (list.SelectedItem is not { } row || DescribeItem(row) is not { } target ||
            ShownWorkspaceRecord is not { } workspace || UnassignedWorktreeItem(target) is not { } item)
            return false;

        Track(CheckoutWorkspaceItemAsync(workspace.Id, item, target));
        return true;
    }

    private bool _creatingItemWorktree;

    /// <summary>Counts key and pointer presses in any of the app's windows, dialogs, and menus.</summary>
    private static int s_userInput;

    /// <summary>
    /// The press that started the running work. It flows through awaits, so status that work writes later is still
    /// attributed to that press rather than to whatever the user pressed since.
    /// </summary>
    private static readonly AsyncLocal<int> s_inputGeneration = new();

    private static bool s_countingUserInput;

    /// <summary>The newest press whose work has written to the status bar.</summary>
    private int _statusInput;

    /// <summary>
    /// A checkout's outcome. Status from work that started before the checkout shows after it rather than replacing
    /// it until the user presses anything; status from anything the user started since the checkout replaces it.
    /// </summary>
    private (string Message, int Input, int Shown, Guid Workspace)? _heldStatus;

    /// <summary>Counts writes to the status bar, so a checkout can tell whether anything reported while it ran.</summary>
    private int _statusWrites;

    private bool _showingHeldStatus;

    private void InitializeCheckoutStatus()
    {
        if (!s_countingUserInput)
        {
            s_countingUserInput = true;
            foreach (var press in (RoutedEvent[])[KeyDownEvent, PointerPressedEvent, PointerReleasedEvent])
                press.AddClassHandler(typeof(TopLevel), (_, _) => s_inputGeneration.Value = ++s_userInput,
                    RoutingStrategies.Tunnel, handledEventsToo: true);
        }

        Status.PropertyChanged += (_, args) =>
        {
            if (args.Property != TextBlock.TextProperty || _showingHeldStatus)
                return;
            var generation = s_inputGeneration.Value;
            _statusWrites++;
            _statusInput = Math.Max(_statusInput, generation);
            if (_heldStatus is not { } held)
                return;
            if (generation > held.Input || s_userInput > held.Shown || _activeWorkspace?.Id != held.Workspace)
            {
                _heldStatus = null;
                return;
            }

            _showingHeldStatus = true;
            try
            {
                Status.Text = Status.Text is { Length: > 0 } text ? $"{held.Message} · {text}" : held.Message;
            }
            finally
            {
                _showingHeldStatus = false;
            }
        };
    }

    private async Task CheckoutWorkspaceItemAsync(Guid workspaceId, WorkspaceItem item, ItemTarget target)
    {
        if (_creatingItemWorktree || _activeWorkspace?.Id != workspaceId || !ReferenceEquals(UnassignedWorktreeItem(target), item))
            return;

        var input = s_userInput;
        var writes = _statusWrites;
        void Report(string message)
        {
            // Status from something the user started since is newer; status from older work isn't.
            if (_statusInput > input || _activeWorkspace?.Id != workspaceId)
                return;
            // What reported while the checkout ran, such as the open item failing to reload, stays after its outcome.
            var keep = (FrontPaneShowsItsOwnStatus() || _statusWrites != writes) && Status.Text is { Length: > 0 };
            Status.Text = keep ? $"{message} · {Status.Text}" : message;
            _heldStatus = (message, input, s_userInput, workspaceId);
        }

        using var lifetime = new CancellationTokenSource();
        void Cancel(object? sender, EventArgs args) => lifetime.Cancel();
        _creatingItemWorktree = true;
        Closed += Cancel;
        try
        {
            var repository = target.Repository is { } id ? _catalog.FindRepository(id) : null;
            if (repository is null || (ListingFor(repository.Id) ?? ItemSource(repository)) is not { HasCheckout: true } source)
            {
                Report("Couldn't check out item: Register an existing Git checkout for this repository first.");
                return;
            }

            var path = await PickWorkspaceItemWorktreePathAsync(this, target);
            if (path is not null)
                Report(await CreateWorkspaceItemWorktreeAsync(workspaceId, target, source, path, lifetime.Token, item));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException
            or InvalidOperationException or NotSupportedException)
        {
            Report($"Couldn't check out item: {OneLine(error.Message)}");
        }
        finally
        {
            Closed -= Cancel;
            _creatingItemWorktree = false;
        }
    }

    /// <summary>
    /// The directory a view of the row opened with <paramref name="checkout"/> uses now. Without a saved item, that's its
    /// repository's listing directory, which a repository item's checkout can change.
    /// </summary>
    private string? CheckoutDirectory(object row, ItemCheckout? checkout) => checkout is not null ? checkout.Directory
        : (row switch { PullRequest request => request.RepositoryIdentity, Issue issue => issue.RepositoryIdentity, _ => null }) is { } identity
            ? ReviewFor(identity) is { HasCheckout: true } source ? RepositoryRecord.NormalizePath(source.Directory)
                : _catalog.Repositories.FirstOrDefault(repository => repository.GitHubIdentity == identity)?.LocalPath
            : null;

    /// <summary>
    /// Whether opening the row now would use the same directory, notice, and worktree discovery as a view opened with
    /// <paramref name="shown"/> in <paramref name="shownDirectory"/>.
    /// </summary>
    private bool UsesSameCheckout(object row, ItemCheckout? shown, string? shownDirectory)
    {
        var current = ResolveItemCheckout(row);
        return (current?.IsAssigned ?? false) == (shown?.IsAssigned ?? false)
            && current?.Notice == shown?.Notice
            && WorkspaceStore.PathComparer.Equals(CheckoutDirectory(row, current), shownDirectory);
    }

    private MenuItem[] ItemCheckoutChoices(ItemTarget target)
    {
        if (target.Item.Kind == WorkspaceItemKind.Session || ShownWorkspaceRecord is not { } workspace
            || SavedItem(target.Item) is not { RepositoryId: { } id } item
            || _catalog.FindRepository(id) is not { LocalPath: { } primary } repository)
            return [];

        var checkouts = repository.Checkouts.Select(path => (Path: path, Label: CheckoutLabel(path))).ToArray();
        var automatic = item.Kind == WorkspaceItemKind.PullRequest ? "Find PR checkout automatically" : "Follow primary checkout";
        return [Choice(automatic, null, primary),
            .. checkouts.Select(entry => Choice(checkouts.Count(other => other.Label == entry.Label) > 1
                ? $"{entry.Label} · {OneLine(Path.GetDirectoryName(entry.Path) ?? entry.Path)}" : entry.Label, entry.Path, entry.Path))];

        static string CheckoutLabel(string path) => Path.GetFileName(path) is { Length: > 0 } folder ? OneLine(folder) : OneLine(path);

        MenuItem Choice(string title, string? path, string tooltip)
        {
            var choice = MenuAction(title, () => ChangeItemCheckoutAsync(workspace.Id, item.Id, path));
            choice.ToggleType = MenuItemToggleType.Radio;
            choice.IsChecked = WorkspaceStore.PathComparer.Equals(item.Checkout, path);
            ToolTip.SetTip(choice, tooltip);
            return choice;
        }
    }

    private bool ChooseItemCheckoutFromKey(ListBox list)
    {
        if (list.SelectedItem is not { } row || DescribeItem(row) is not { } target ||
            ItemCheckoutChoices(target) is not { Length: > 0 } choices)
            return false;

        var anchor = list.ContainerFromIndex(list.SelectedIndex) ?? (Control)list;
        var menu = new ContextMenu { Placement = PlacementMode.Bottom };
        foreach (var choice in choices)
            menu.Items.Add(choice);
        menu.Open(anchor);
        return true;
    }

    internal async Task ChangeItemCheckoutAsync(Guid workspaceId, Guid itemId, string? directory)
    {
        LatestOnly.Stamp? status = null;
        var reloadStatusAuthority = CaptureStatus();
        var statusNavigation = _statusNavigation.Capture();
        var navigationAtStart = _navigation.Capture();
        Task? switching = null;
        var frontReloads = false;
        var statusMayFollowSwitch = false;
        if (!await ReportSettingsErrorsAsync(async () =>
        {
            await EditCatalogAsync(LoadOrigin.Ordinary, catalog =>
            {
                var updated = catalog.SetItemCheckout(workspaceId, itemId, directory);
                var previous = catalog.Workspaces.First(workspace => workspace.Id == workspaceId).Items.First(item => item.Id == itemId);
                var current = updated.Workspaces.First(workspace => workspace.Id == workspaceId).Items.First(item => item.Id == itemId);
                if (WorkspaceStore.PathComparer.Equals(previous.Checkout, current.Checkout))
                    return (catalog, false);
                status = ReserveItemChange(navigationAtStart, statusNavigation);
                if (status is { } reservedStatus)
                    reloadStatusAuthority.RestoreItemChange(reservedStatus);
                return (updated, true);
            }, changed =>
            {
                if (!changed || _closing || _closed || _activeWorkspaceId != workspaceId)
                    return;
                frontReloads = ChangedItemCheckouts() is var (review, issue)
                    && ((DocumentShown && review) || (_showingIssue && issue));
                switching = _catalogWorkspaceSwitch;
                if (switching is not null && statusMayFollowSwitch)
                {
                    statusNavigation = _statusNavigation.Capture();
                    navigationAtStart = _navigation.Capture();
                    reloadStatusAuthority.RestoreNavigation(statusNavigation);
                    reloadStatusAuthority.RestoreStatusVersion(_statusVersion.Capture());
                }
                if (switching is null)
                    (switching, frontReloads) = _catalogItemReload ?? (Task.CompletedTask, false);
            }, reloadStatusAuthority: reloadStatusAuthority, switchMayPublish: () =>
                statusMayFollowSwitch = _activeWorkspaceId == workspaceId && status is { IsCurrent: true }
                    && statusNavigation.IsCurrent && navigationAtStart.IsCurrent);
        }))
        {
            if ((status is null || status.Value.IsCurrent)
                && statusNavigation.IsCurrent && navigationAtStart.IsCurrent)
                Status.Text = $"Couldn't change the item checkout: {SettingsStatus.Text}";
            return;
        }

        if (switching is null)
            return;

        var message = directory is null ? "Item checkout assignment cleared." : $"Item checkout: {OneLine(directory)}";
        var navigation = navigationAtStart;
        var statusMayShow = status is { IsCurrent: true } && statusNavigation is { IsCurrent: true }
            && navigationAtStart.IsCurrent;
        if (!statusMayShow || status is not { IsCurrent: true } currentStatus
            || statusNavigation is not { IsCurrent: true } currentStatusNavigation)
        {
            await switching;
            return;
        }
        SettingsStatus.Text = message;
        if (!frontReloads)
        {
            // Nothing in front reports a reload's progress, so the message shows now and anything written later wins.
            ShowItemChange(message, currentStatus, currentStatusNavigation, navigation, workspaceId,
                switching.IsCompleted ? null : switching);
            await switching;
            return;
        }

        await switching;
        if (_activeWorkspace?.Id == workspaceId && currentStatusNavigation.IsCurrent
            && navigation.IsCurrent && FrontPaneShowsItsOwnStatus())
            ShowItemChange(message, currentStatus, currentStatusNavigation, navigation, workspaceId, null);
    }

    /// <summary>Whether the open review and issue would now open in a different checkout than they show.</summary>
    private (bool Review, bool Issue) ChangedItemCheckouts()
    {
        var review = OpenReview();
        return (review is not null && !UsesSameCheckout(review.Request, review.Checkout, review.Directory),
            _shownIssue is { } issue && !UsesSameCheckout(issue, _shownIssueCheckout, _shownIssueDirectory));
    }

    private OpeningReview? OpenReview() => _openingReview
        ?? (_shownReview is { } document ? new(document.Request, document.ItemCheckout, document.CheckoutDirectory) : null);

    /// <summary>Whether the pane in front settled and still shows its own status, so nothing newer has replaced it.</summary>
    private bool FrontPaneShowsItsOwnStatus() => DocumentShown
        ? _shownReview is { } document && DiffStatusText(document) is { } shown && Status.Text == shown
        : _showingIssue && !_issueLoad.IsRunning && !_shownIssueFailed && _shownIssueStatus is { } issue && Status.Text == issue;

    /// <summary>
    /// Reloads the open review and issue whose checkouts changed. Only a reload of the pane in front reports progress in
    /// the status bar, so callers learn whether that pane is one of them.
    /// </summary>
    private (Task Reload, bool FrontReloads) ReloadChangedItemCheckouts(StatusAuthority? reloadStatusAuthority = null)
    {
        var review = OpenReview();
        var (reloadReview, reloadIssue) = ChangedItemCheckouts();
        var issue = _shownIssue;
        var frontReloads = (DocumentShown && reloadReview) || (_showingIssue && reloadIssue);
        var reviewSource = reloadReview ? ReviewFor(review!.Request.RepositoryIdentity) : null;
        if (reloadReview && reviewSource is null)
        {
            CancelLoad();
            ClearPullRequest();
            SetDocumentTitle("Diff");
            Diff.SetBlocks([]);
            DiffHint.Text = "Open a workspace item from the sidebar.";
            DiffHint.IsVisible = true;
            UpdateHeaderControls();
            UpdateItemMenuButton();
            SetLoading(_primary.IsRunning || _issueLoad.IsRunning);
        }

        return (Task.WhenAll(
            reviewSource is not null ? ReloadReviewAsync(review!, reviewSource) : Task.CompletedTask,
            reloadIssue ? ReloadIssueAsync(issue!) : Task.CompletedTask), frontReloads);

        async Task ReloadReviewAsync(OpeningReview opening, ReviewWorkspace source)
        {
            var workspaceId = _activeWorkspace?.Id;
            var repositoryId = RepositoryIdFor(source.RepositoryIdentity);
            if (!source.IsLive && repositoryId is { } id && _otherLoading.TryGetValue(id, out var pending))
            {
                if (!await pending.Verified.Task || _activeWorkspace?.Id != workspaceId
                    || OpenReview()?.Request != opening.Request)
                    return;
                source = ReviewFor(source.RepositoryIdentity) ?? source;
            }

            await OpenPullRequestAsync(source, opening.Request, LoadOrigin.Ordinary, activate: DocumentShown, foreground: false,
                statusAuthority: reloadStatusAuthority);
        }

        async Task ReloadIssueAsync(Issue current)
        {
            var workspaceId = _activeWorkspace?.Id;
            var identity = current.RepositoryIdentity;
            var repositoryId = RepositoryIdFor(identity);
            if (ReviewFor(identity) is not { IsLive: true } && repositoryId is { } id
                && _otherLoading.TryGetValue(id, out var pending))
            {
                if (!await pending.Verified.Task || _activeWorkspace?.Id != workspaceId || _shownIssue != current)
                    return;
            }

            await ShowIssueAsync(current, LoadOrigin.Ordinary, refresh: false, activate: _showingIssue, foreground: false,
                statusAuthority: reloadStatusAuthority);
        }
    }

    private void InvalidateCheckoutSearch()
    {
        _goTo?.Invalidate(GoToSources.Files);
        _goTo?.Invalidate(GoToSources.Symbols);
    }
}
