using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AgentReview.Core;
using AgentReview.Desktop.Palette;

namespace AgentReview.Desktop;

/// <summary>
/// The sidebar shows the pull requests, issues, and sessions added to the workspace.
/// </summary>
public sealed partial class ReviewWindow
{
    private readonly Dictionary<(Guid Repository, WorkspaceItemKind Kind, int Number), (object Item, bool NeedsRefresh)> _pinnedDetails = [];
    private readonly Dictionary<(Guid Repository, WorkspaceItemKind Kind, int Number), List<int>> _pinnedLoading = [];
    private IReadOnlyList<CopilotSession> _listedSessions = [];
    private readonly Dictionary<string, CopilotSession> _startingChats = new(StringComparer.Ordinal);
    private string? _sessionFailure;
    private WorkspaceItem? _activeItemTab;

    private WorkspaceRecord? ShownWorkspaceRecord =>
        _activeWorkspace is { } shown ? _catalog.Workspaces.FirstOrDefault(workspace => workspace.Id == shown.Id) : null;

    private int[] PinnedNumbers(WorkspaceItemKind kind, Guid repository) =>
        ShownWorkspaceRecord is { } workspace
            ? [.. workspace.Items.Where(item => item.Kind == kind && item.RepositoryId == repository)
                .Select(item => item.Number!.Value)]
            : [];

    private string[] PinnedSessionIds() => ShownWorkspaceRecord is { } workspace
        ? [.. workspace.Items.Where(item => item.Kind == WorkspaceItemKind.Session).Select(item => item.SessionId!)]
        : [];

    private IReadOnlyList<PullRequest> ComposeRequests(ReviewWorkspace workspace, Guid? repository) =>
        WithSessionCounts(ComposePinned(workspace, repository, workspace.PullRequests, WorkspaceItemKind.PullRequest, request => request.Number,
            request => WithPushNotice(request with { IsPinned = true, Repository = workspace.Repository,
                RepositoryIdentity = workspace.RepositoryIdentity }),
            number => new PullRequest(number, $"Loading pull request #{number}...", "…", false)
                { IsPinned = true, Repository = workspace.Repository, RepositoryIdentity = workspace.RepositoryIdentity },
            number => new PullRequest(number, $"Couldn't load pull request #{number}", "…", false)
                { IsPinned = true, Repository = workspace.Repository, RepositoryIdentity = workspace.RepositoryIdentity },
            async (review, number, token) => (await _reviews.LoadPullRequestAsync(review.Directory, review.Repository, number, token))
                with { RepositoryIdentity = review.RepositoryIdentity }));

    private IReadOnlyList<Issue> ComposeIssues(ReviewWorkspace workspace, Guid? repository) =>
        ComposePinned(workspace, repository, workspace.Issues, WorkspaceItemKind.Issue, issue => issue.Number,
            issue => issue with { IsPinned = true, Repository = workspace.Repository,
                RepositoryIdentity = workspace.RepositoryIdentity },
            number => new Issue(number, $"Loading issue #{number}...", "…", [])
                { IsPinned = true, Repository = workspace.Repository, RepositoryIdentity = workspace.RepositoryIdentity },
            number => new Issue(number, $"Couldn't load issue #{number}", "…", [])
                { IsPinned = true, Repository = workspace.Repository, RepositoryIdentity = workspace.RepositoryIdentity },
            async (review, number, token) => (await _reviews.LoadIssueAsync(review.Directory, review.Repository, number, token))
                with { RepositoryIdentity = review.RepositoryIdentity });

    /// <summary>Resolves a repository's pinned items without showing unrelated listings.</summary>
    private List<T> ComposePinned<T>(ReviewWorkspace workspace, Guid? repositoryId, IReadOnlyList<T> listed,
        WorkspaceItemKind kind, Func<T, int> number, Func<T, T> pin, Func<int, T> loading, Func<int, T> failed,
        Func<ReviewWorkspace, int, CancellationToken, Task<T>> load) where T : class
    {
        if (repositoryId is not { } repository)
        {
            return [];
        }

        var pinned = PinnedNumbers(kind, repository);
        var byNumber = listed.ToDictionary(number);
        var missing = new List<int>();
        var items = new List<T>(pinned.Length);
        List<object>? reopened = null;
        foreach (var pinnedNumber in pinned)
        {
            var key = (repository, kind, pinnedNumber);
            var hasDetails = _pinnedDetails.TryGetValue(key, out var previous);
            var wasFinished = hasDetails && IsFinished(previous.Item);
            if (byNumber.TryGetValue(pinnedNumber, out var item) &&
                (!wasFinished || StateObservation(item) > StateObservation(previous.Item)))
            {
                items.Add(pin(item));
                // A newer open listing supersedes finished details, even if an earlier detail request is still in flight.
                var observation = StateObservation(item);
                if (wasFinished || observation > 0 && (!hasDetails ||
                    _pinnedLoading.ContainsKey(key) && observation > StateObservation(previous.Item)))
                {
                    _pinnedDetails[key] = (item, true);
                }
                if (wasFinished)
                    (reopened ??= []).Add(item);
            }
            else
            {
                items.Add(hasDetails ? pin((T)previous.Item) : loading(pinnedNumber));
                if ((!hasDetails || previous.NeedsRefresh && workspace.IsLive) && _pinnedLoading.TryAdd(key, missing))
                {
                    missing.Add(pinnedNumber);
                }
            }
        }

        if (missing.Count > 0)
        {
            Track(LoadPinnedAsync(workspace, repository, kind, missing, failed, load));
        }

        if (reopened is not null)
            CachePinnedDetails(workspace.RepositoryIdentity!, reopened);

        return items;
    }

    /// <summary>
    /// Fetches pinned items that aren't listed, keeping their last known details until newer ones arrive.
    /// </summary>
    private async Task LoadPinnedAsync<T>(ReviewWorkspace workspace, Guid repository, WorkspaceItemKind kind,
        List<int> numbers, Func<int, T> failed, Func<ReviewWorkspace, int, CancellationToken, Task<T>> load)
        where T : class
    {
        var fetches = workspace.IsLive ? numbers.Select(number => Task.Run(async () =>
        {
            try
            {
                return (number, Item: await load(workspace, number, CancellationToken.None), Fetched: true);
            }
            catch (Exception error) when (error is CommandException or IOException or System.Text.Json.JsonException)
            {
                return (number, Item: failed(number), Fetched: false);
            }
        })).ToArray() : [];

        var cacheRead = await ReadPinnedCacheAsync(workspace.RepositoryIdentity!, workspace.Repository, kind, numbers);
        if (cacheRead.State == CacheReadState.Closed)
            return;
        var cached = cacheRead.State == CacheReadState.Hit ? cacheRead.Value : null;
        if (cached is not null)
        {
            foreach (var (number, item) in cached)
            {
                var key = (repository, kind, number);
                if (IsCurrent(number))
                    _pinnedDetails.TryAdd(key, (item, !workspace.IsLive));
            }
        }

        if (cached is { Count: > 0 })
        {
            ShowPinned(repository);
        }

        if (!workspace.IsLive)
        {
            foreach (var number in numbers)
            {
                var key = (repository, kind, number);
                if (IsCurrent(number))
                {
                    _pinnedLoading.Remove(key);
                    _pinnedDetails.TryAdd(key, (failed(number), true));
                }
            }
            ShowPinned(repository);
            return;
        }

        var fetchedItems = (await Task.WhenAll(fetches)).Where(result => IsCurrent(result.number)).ToArray();
        var observed = Observe(workspace.RepositoryIdentity!, fetchedItems.Where(result => result.Fetched)
                .Select(result => result.Item).OfType<PullRequest>())
            .ToDictionary(request => request.Number);
        var saved = new List<object>();
        foreach (var (number, item, fetched) in fetchedItems)
        {
            var key = (repository, kind, number);
            _pinnedLoading.Remove(key);
            var hasDetails = _pinnedDetails.TryGetValue(key, out var previous);
            object current = fetched && observed.TryGetValue(number, out var request) ? request : item;
            if (fetched && hasDetails && IsFinished(item) != IsFinished(previous.Item)
                && StateObservation(item) < StateObservation(previous.Item))
            {
                continue;
            }

            _pinnedDetails[key] = (!fetched && hasDetails ? previous.Item : current, false);

            if (fetched)
                saved.Add(current);
        }

        if (saved.Count > 0)
            CachePinnedDetails(workspace.RepositoryIdentity!, saved);

        ShowPinned(repository);

        bool IsCurrent(int number) => _pinnedLoading.GetValueOrDefault((repository, kind, number)) == numbers;
    }

    private void CachePinnedDetails(string repository, List<object> items) =>
        QueueBackgroundWrite(() => _metadataCache.SaveDetails(repository, items.OfType<PullRequest>(), items.OfType<Issue>()),
            "Couldn't update the metadata cache");

    private void ShowPinned(Guid repository)
    {
        if (_activeWorkspace?.Repository?.Id == repository || OtherRepositories().Any(record => record.Id == repository))
        {
            DisplayItemTabs();
        }
    }

    private void MarkPinnedDetailsForRefresh()
    {
        foreach (var (key, details) in _pinnedDetails)
        {
            _pinnedDetails[key] = (details.Item, true);
        }
    }

    private void PrunePinnedDetails()
    {
        if (_pinnedDetails.Count == 0 && _pinnedLoading.Count == 0)
            return;

        var pins = _catalog.Workspaces.SelectMany(workspace => workspace.Items)
            .Where(item => item.RepositoryId is not null && item.Number is not null)
            .Select(item => (item.RepositoryId!.Value, item.Kind, item.Number!.Value)).ToHashSet();
        foreach (var key in _pinnedDetails.Keys.Concat(_pinnedLoading.Keys).Where(key => !pins.Contains(key)).ToArray())
        {
            _pinnedDetails.Remove(key);
            _pinnedLoading.Remove(key);
        }
    }

    private void DisplayItemTabs()
    {
        var selected = (ItemTabs.SelectedItem is { } current ? DescribeItem(current) : null)?.Item;
        var remoteItems = new Dictionary<(Guid Repository, WorkspaceItemKind Kind, int Number), object>();
        if (_activeWorkspace?.Repository is { } primary && (_workspace ?? ItemSource(primary)) is { } review)
            AddRemoteItems(primary.Id, review);
        foreach (var repository in OtherRepositories())
            if ((_otherReviews.GetValueOrDefault(repository.Id) ?? ItemSource(repository)) is { } source)
                AddRemoteItems(repository.Id, source);
        var byId = _listedSessions.ToDictionary(session => session.Id, StringComparer.Ordinal);
        var workspace = ShownWorkspaceRecord;
        var tabs = _target is { } view ? new List<object> { view.Item } : (workspace?.Items ?? []).Select(Resolve).OfType<object>().ToList();
        var hideFinished = workspace?.HideFinishedItems == true;
        var hidden = hideFinished ? tabs.RemoveAll(IsFinished) : 0;
        UpdateFinishedItemFilter(hideFinished, hidden);
        if (!ItemTabs.Items.Cast<object>().SequenceEqual(tabs))
        {
            var focused = ItemTabs.IsKeyboardFocusWithin;
            ItemTabs.ItemsSource = tabs;
            ItemTabs.SelectedItem = _target?.Item ?? tabs.FirstOrDefault(row => MatchesTab(row, selected ?? _activeItemTab));
            if (focused)
                RestoreFocus(ItemTabs);
        }

        ItemTabsHint.Text = _sessionFailure ?? (_sessionLoad is not null ? "Loading chats..."
            : hidden > 0 ? "No visible items." : "Use Add items to build this workspace.");
        ItemTabsHint.IsVisible = tabs.Count == 0 || _sessionFailure is not null;
        _goTo?.Invalidate(GoToSources.PullRequests);
        _goTo?.Invalidate(GoToSources.Issues);
        _goTo?.Invalidate(GoToSources.Tabs);

        void AddRemoteItems(Guid repository, ReviewWorkspace source)
        {
            foreach (var request in ComposeRequests(source, repository))
                remoteItems[(repository, WorkspaceItemKind.PullRequest, request.Number)] = request;
            foreach (var issue in ComposeIssues(source, repository))
                remoteItems[(repository, WorkspaceItemKind.Issue, issue.Number)] = issue;
        }

        object? Resolve(WorkspaceItem item)
        {
            if (item.SessionId is { } id && (byId.GetValueOrDefault(id) ?? _startingChats.GetValueOrDefault(id)) is { } session)
                return session with { IsPinned = true, PullRequest = LinkedPullRequest(session)?.Number };

            return item.RepositoryId is { } repository && item.Number is { } number
                ? remoteItems.GetValueOrDefault((repository, item.Kind, number)) : null;
        }
    }

    private static bool IsFinished(object item) =>
        item is PullRequest { State: "MERGED" or "CLOSED" } or Issue { State: "CLOSED" };

    private static long StateObservation(object item) => item switch
    {
        PullRequest request => request.StateObservation,
        Issue issue => issue.StateObservation,
        _ => 0,
    };

    private void UpdateFinishedItemFilter(bool hideFinished, int? hidden = null)
    {
        HideFinishedItems.IsChecked = hideFinished;
        HiddenItemCount.Text = hidden is { } count ? $"{count} hidden" : null;
        HiddenItemCount.IsVisible = hideFinished && hidden is not null;
    }

    private async void HideFinishedItemsClicked(object? sender, RoutedEventArgs args)
    {
        using var busy = _work.Begin();
        if (ShownWorkspaceRecord is not { } shown)
            return;

        var hide = HideFinishedItems.IsChecked == true;
        try
        {
            await EditCatalogAsync(LoadOrigin.Ordinary, catalog =>
            {
                var current = catalog.Workspaces.FirstOrDefault(workspace => workspace.Id == shown.Id)
                    ?? throw new InvalidOperationException($"{shown.Name} was removed.");
                return current.HideFinishedItems == hide ? (catalog, false)
                    : (catalog.UpdateWorkspace(shown.Id, workspace => workspace with { HideFinishedItems = hide }), true);
            }, _ =>
            {
                DisplayItemTabs();
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or ArgumentException)
        {
            HideFinishedItems.IsChecked = ShownWorkspaceRecord?.HideFinishedItems ?? false;
            DisplayItemTabs();
            Status.Text = $"Couldn't update the finished-item filter for {shown.Name}: {error.Message}";
        }
    }

    private bool MatchesTab(object? row, WorkspaceItem? item) => (row, item) switch
    {
        (PullRequest request, { Kind: WorkspaceItemKind.PullRequest }) =>
            request.Number == item.Number && RepositoryIdFor(request.RepositoryIdentity) == item.RepositoryId,
        (Issue issue, { Kind: WorkspaceItemKind.Issue }) =>
            issue.Number == item.Number && RepositoryIdFor(issue.RepositoryIdentity) == item.RepositoryId,
        (CopilotSession session, { Kind: WorkspaceItemKind.Session }) => session.Id == item.SessionId,
        _ => false,
    };

    private void MarkActiveTab(Control container, object? item) =>
        container.Classes.Set("activeTab", MatchesTab(item, _activeItemTab));

    private void SelectItemTab(object item)
    {
        _activeItemTab = DescribeItem(item)?.Item;
        ItemTabs.SelectedItem = _target?.Item ?? ItemTabs.Items.Cast<object>().FirstOrDefault(row => MatchesTab(row, _activeItemTab));
        foreach (var row in ItemTabs.GetVisualDescendants().OfType<ListBoxItem>())
            MarkActiveTab(row, row.DataContext);
    }

    private async void ItemTabTapped(object? sender, TappedEventArgs args)
    {
        using var busy = _work.Begin();
        if (args.Source is Avalonia.Visual visual
            && visual.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { } row)
            await OpenItemTabAsync(row.DataContext);
    }

    private Task OpenItemTabAsync(object? item)
    {
        ClaimTargetNavigation();
        return item switch
        {
            PullRequest request when ReviewFor(request.RepositoryIdentity) is { } workspace =>
                OpenPullRequestAsync(workspace, request, OriginHere(workspace.Repository, request.Number)),
            Issue issue => OpenIssueAsync(issue),
            CopilotSession session => OpenSessionAsync(session),
            _ => Task.CompletedTask,
        };
    }

    /// <summary>A sidebar or settings entry as a workspace item, with the repository it belongs to.</summary>
    /// <param name="Origin">Where the entry was chosen, which a failure to add or open it is worded for.</param>
    /// <param name="NewRepository">
    /// A repository the catalog doesn't know yet, which <paramref name="Repository"/> names; adding the item adds it.
    /// </param>
    /// <param name="CurrentName">
    /// The slug GitHub now gives the item's repository when the catalog still knows it by its name from before a rename,
    /// so linked items GitHub lists under that name join the same record.
    /// </param>
    /// <param name="VerifiedRepositoryId">
    /// The ID a discovery handoff verified <paramref name="NewRepository"/>'s name against, whose linked issues are then
    /// listed in answers that confirm it again.
    /// </param>
    internal sealed record ItemTarget(WorkspaceItem Item, Guid? Repository, string Label, string WorkspaceName,
        LoadOrigin Origin, RepositoryRecord? NewRepository = null, string? CurrentName = null, long? VerifiedRepositoryId = null);

    internal ItemTarget? DescribeItem(object item)
    {
        return item switch
        {
            PullRequest request when RepositoryIdFor(request.RepositoryIdentity) is { } id => new(
                WorkspaceItem.ForPullRequest(id, request.Number), id, $"pull request #{request.Number}", request.Title,
                OriginHere(request.Repository, request.Number)),
            Issue issue when RepositoryIdFor(issue.RepositoryIdentity) is { } id => new(WorkspaceItem.ForIssue(id, issue.Number), id,
                $"issue #{issue.Number}", issue.Title, OriginHere(issue.Repository, issue.Number)),
            CopilotSession session when SessionRepository(session) is var repository => new(
                WorkspaceItem.ForSession(session.Id, repository), repository, session.Title, session.Title, OriginHere(null, null)),
            RepositoryEntry entry => new(WorkspaceItem.ForRepository(entry.Id), entry.Id, entry.Title, entry.Title,
                OriginHere(null, null)),
            _ => null,
        };
    }

    private static bool Contains(WorkspaceRecord workspace, WorkspaceItem item) =>
        workspace.Items.Any(candidate => WorkspaceCatalog.SameTarget(candidate, item));

    /// <summary>
    /// Builds an item's menu as it opens, since workspace membership changes while the menu is closed. The menu has
    /// no data context of its own before its first open, so the item comes from the control that was clicked.
    /// </summary>
    private void PrepareItemMenu(object? sender, ContextRequestedEventArgs args)
    {
        if ((args.Source as Avalonia.Visual)?.FindAncestorOfType<Control>(includeSelf: true) is not { } source)
        {
            return;
        }

        var owner = source.GetSelfAndVisualAncestors().OfType<Control>().FirstOrDefault(control => control.ContextMenu is not null);
        if (owner is not { ContextMenu: { } menu, DataContext: { } item })
        {
            return;
        }

        menu.Items.Clear();
        foreach (var entry in ItemMenuEntries(item))
        {
            menu.Items.Add(entry);
        }
    }

    private List<Control> ItemMenuEntries(object item)
    {
        var view = TargetMenuView(item);
        return DescribeItem(item) is { } target ? BuildItemMenu(target, pinnable: item is not RepositoryEntry, item, view)
            : view is not null ? [TargetAddMenu(view, null)] : [];
    }

    /// <param name="view">The target view the item is the verified subject of, whose choices go by its repository ID.</param>
    internal List<Control> BuildItemMenu(ItemTarget target, bool pinnable, object? item = null, TargetView? view = null)
    {
        var menu = new List<Control>([.. LinkMenuEntries(item), .. CheckoutMenuEntries(item)]);
        if (ShownWorkspaceRecord is { } workspace && UnassignedWorktreeItem(target) is { } unassigned)
            menu.Add(Action("Check out", () => CheckoutWorkspaceItemAsync(workspace.Id, unassigned, target)));
        if (ItemCheckoutChoices(target) is { Length: > 0 } choices)
        {
            var checkout = new MenuItem { Header = "Item checkout" };
            foreach (var choice in choices)
                checkout.Items.Add(choice);
            menu.Add(checkout);
        }
        if (menu.Count > 0)
        {
            menu.Add(new Separator());
        }

        var shown = ShownWorkspaceRecord;
        if (pinnable && shown is not null)
        {
            menu.Add(Action(Contains(shown, target.Item) ? "Unpin from workspace" : "Pin to workspace",
                () => TogglePinnedAsync(target)));
        }

        var others = _catalog.Workspaces.Where(workspace => !pinnable || workspace.Id != shown?.Id).ToArray();
        var add = view is not null ? TargetAddMenu(view, target) : new MenuItem { Header = "Add to workspace" };
        foreach (var choice in view is not null ? [] : (List<Control>)
        [
            .. others.Select(workspace =>
            {
                var contained = Contains(workspace, target.Item);
                var choice = Action(workspace.Name, () => SetWorkspaceItemResultAsync(workspace.Id, target, null, false, default));
                choice.ToggleType = MenuItemToggleType.CheckBox;
                choice.IsChecked = contained;
                return (Control)choice;
            }),
            .. others.Length > 0 ? (Control[])[new Separator()] : [],
            Action("New workspace from this item…", () => CreateWorkspaceAsync(target)),
        ])
        {
            add.Items.Add(choice);
        }

        menu.Add(add);

        var alsoIn = _catalog.Workspaces.Where(workspace => workspace.Id != shown?.Id && Contains(workspace, target.Item))
            .Select(workspace => workspace.Name).ToArray();
        if (alsoIn.Length > 0)
        {
            menu.Add(new Separator());
            menu.Add(new MenuItem { Header = $"Also in {string.Join(", ", alsoIn)}", IsEnabled = false });
        }

        return menu;

        MenuItem Action(string header, Func<Task> run)
        {
            var item = new MenuItem { Header = header };
            item.Click += async (_, _) =>
            {
                using var busy = _work.Begin();
                await run();
            };
            return item;
        }
    }

    internal Task TogglePinnedAsync(object item) =>
        DescribeItem(item) is { } target ? TogglePinnedAsync(target) : Task.CompletedTask;

    private Task TogglePinnedAsync(ItemTarget target) => ShownWorkspaceRecord is { } shown
        ? SetWorkspaceItemResultAsync(shown.Id, target, null, true, default)
        : Task.CompletedTask;

    /// <summary>
    /// Adds an item to a workspace or removes it. Adding a pull request, issue, or session also adds its repository
    /// when the workspace doesn't have it, so the item can be opened from that repository. Returns the outcome it
    /// reports, which the status bar may have replaced with newer news by the time the caller reads it, or null when
    /// there was nothing to change.
    /// </summary>
    internal async Task<string?> SetWorkspaceItemAsync(Guid workspaceId, ItemTarget target, bool include, bool pin = false,
        CancellationToken cancellationToken = default) =>
        (await SetWorkspaceItemResultAsync(workspaceId, target, include, pin, cancellationToken)).Message;

    private readonly List<(Guid Workspace, WorkspaceItem Item)> _pendingItemRemovals = [];

    private async Task<(bool Changed, string? Message)> SetWorkspaceItemResultAsync(Guid workspaceId, ItemTarget target,
        bool? include, bool pin, CancellationToken cancellationToken, StatusAuthority? statusAuthority = null,
        LatestOnly.Stamp? capturedStatusNavigation = null, bool nameItemInFailure = false)
    {
        var name = _catalog.Workspaces.FirstOrDefault(workspace => workspace.Id == workspaceId)?.Name ?? "the workspace";
        var operationStatusAuthority = statusAuthority ?? CaptureStatus();
        string? message = null;
        var statusNavigation = capturedStatusNavigation ?? _statusNavigation.Capture();
        LatestOnly.Stamp? status = null;
        var reloadStatusAuthority = operationStatusAuthority.ForkForReload();
        var statusMayFollowSwitch = false;
        var reservation = (Workspace: workspaceId, Item: target.Item);
        var reserved = false;

        try
        {
            var present = _catalog.Workspaces.FirstOrDefault(workspace => workspace.Id == workspaceId) is { } workspace
                && Contains(workspace, target.Item);
            var mayBeRemoved = _pendingItemRemovals.Any(pending => pending.Workspace == workspaceId
                && WorkspaceCatalog.SameTarget(pending.Item, target.Item));
            var needsPreparation = include != false && (!present || mayBeRemoved);
            var prepared = needsPreparation ? await PrepareItemAsync(target, cancellationToken) : null;
            cancellationToken.ThrowIfCancellationRequested();
            if (include != true)
            {
                _pendingItemRemovals.Add(reservation);
                reserved = true;
            }
            Exception? updateError = null;
            var saved = await EditCatalogAsync(target.Origin, catalog =>
            {
                var current = catalog.Workspaces.FirstOrDefault(workspace => workspace.Id == workspaceId)
                    ?? throw new WorkspaceRemovedException($"{name} was removed.");
                var matchingTarget = target.Item;
                if (target.NewRepository is { Host: { } host, GitHubId: { } githubId }
                    && catalog.FindRepositoryByIdentity(host, githubId) is { } kept)
                    matchingTarget = matchingTarget with { RepositoryId = kept.Id };
                var existing = current.Items.FirstOrDefault(item => WorkspaceCatalog.SameTarget(item, matchingTarget));
                var adding = include ?? existing is null;
                if (adding == (existing is not null))
                    return (catalog, (bool?)null);
                if (adding && existing is null)
                    catalog = AddPreparedItem(catalog, workspaceId, target, prepared
                        ?? throw new InvalidOperationException("The item changed before the workspace edit was applied."));
                else if (!adding && existing is not null)
                    catalog = catalog.RemoveItem(workspaceId, existing.Id);
                status = ReserveItemChange(statusNavigation);
                if (status is { } reservedStatus)
                {
                    if (operationStatusAuthority.IsCurrentExceptItemChange)
                    {
                        operationStatusAuthority.RestoreItemChange(reservedStatus);
                        reloadStatusAuthority.RestoreItemChange(reservedStatus);
                    }
                }
                return (catalog, (bool?)adding);
            }, outcome =>
            {
                if (outcome is not { } added)
                    return;
                message = Outcome(added) + "." + (added ? prepared?.Warning : null);
                PublishItemChange(message, workspaceId, status, statusNavigation, statusMayFollowSwitch, operationStatusAuthority,
                    reloadStatusAuthority);
            }, switchMayPublish: () =>
                statusMayFollowSwitch = _activeWorkspaceId == workspaceId && status is { IsCurrent: true }
                    && statusNavigation.IsCurrent && operationStatusAuthority.IsCurrentExceptItemChange,
            reloadStatusAuthorityFactory: () => reloadStatusAuthority, updateFailed: error => updateError = error,
            cancellationToken: cancellationToken);
            // The change is saved even though the window couldn't show it, so it isn't reported as nothing to change.
            if (saved is { } savedAdd && updateError is not null)
            {
                message = $"{Outcome(savedAdd)}, but the window couldn't be updated"
                    + (target.Origin.Subject is null ? $": {updateError.Message}" : ".")
                    + (savedAdd ? prepared?.Warning : null);
                if (target.Origin.Subject is not null)
                    SettingsStatus.Text = message;
                if (statusNavigation.IsCurrent && operationStatusAuthority.IsCurrentExceptItemChange)
                    Status.Text = message;
            }

            string Outcome(bool added) => (added, pin) switch
            {
                (true, true) => $"Pinned {target.Label} to {name}",
                (false, true) => $"Unpinned {target.Label} from {name}",
                (true, false) => $"Added {target.Label} to {name}",
                (false, false) => $"Removed {target.Label} from {name}",
            };
        }
        catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException
            or NotSupportedException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            // The removal message names only the workspace, so it needs none of the guarding gh's text does.
            var safe = error is WorkspaceRemovedException ? null : TargetHandoffFailure(target, error);
            SettingsStatus.Text = safe ?? error.Message;
            var failure = safe ?? (!nameItemInFailure || include != true ? $"Couldn't update {name}: {error.Message}"
                // Removal is reported the same whether it landed before or after the caller's own check.
                : error is WorkspaceRemovedException ? $"Couldn't add {target.Label}: {error.Message}"
                : $"Couldn't add {target.Label} to {name}: {error.Message}");
            if ((status is null || status.Value.IsCurrent) && statusNavigation.IsCurrent
                && operationStatusAuthority.IsCurrent)
            {
                Status.Text = _itemChangeStatusText = failure;
                _itemChangeStatusWorkspace = workspaceId;
            }
            return (false, failure);
        }
        finally
        {
            if (reserved)
                _pendingItemRemovals.Remove(reservation);
        }

        return (message is not null, message);
    }

    private void PublishItemChange(string message, Guid workspaceId, LatestOnly.Stamp? status,
        LatestOnly.Stamp statusNavigation, bool statusMayFollowSwitch, StatusAuthority? statusAuthority,
        StatusAuthority? reloadStatusAuthority)
    {
        if (_closing || _closed)
            return;

        var switching = _activeWorkspaceId == workspaceId ? _catalogWorkspaceSwitch : null;
        var reloadCheckouts = _activeWorkspaceId == workspaceId && switching is null;
        if (switching is not null)
        {
            if (statusMayFollowSwitch)
            {
                statusNavigation = _statusNavigation.Capture();
                statusAuthority?.RestoreNavigation(statusNavigation);
                statusAuthority?.RestoreStatusVersion(_statusVersion.Capture());
                reloadStatusAuthority?.RestoreNavigation(statusNavigation);
                reloadStatusAuthority?.RestoreStatusVersion(_statusVersion.Capture());
            }

            _itemSwitch = (workspaceId, switching);
        }
        else
        {
            // A listing an earlier change started would still replace this change's message.
            if (_itemSwitch is { } earlier && earlier.Workspace == workspaceId && !earlier.Switching.IsCompleted)
            {
                switching = earlier.Switching;
            }
        }

        // Whoever asked for the change doesn't wait for an open item to reload in the checkout it now uses.
        var (reload, frontReloads) = reloadCheckouts
            ? _catalogItemReload ?? (Task.CompletedTask, false)
            : (Task.CompletedTask, false);
        var statusMayShow = status is { IsCurrent: true } && statusNavigation is { IsCurrent: true }
            && statusAuthority?.IsCurrent != false;
        if (!statusMayShow || status is not { IsCurrent: true } currentStatus
            || statusNavigation is not { IsCurrent: true } currentStatusNavigation)
            return;

        // A reload of a pane that isn't in front doesn't report progress, so the message shows now and anything written
        // later wins.
        if (reload.IsCompleted || !frontReloads)
        {
            ShowItemChange(message, currentStatus, currentStatusNavigation, workspaceId, switching, statusAuthority);
        }
        else
        {
            Track(ItemChangeMessage = ShowAfterReloadAsync(reload, currentStatusNavigation, message,
                currentStatus, workspaceId, switching, statusAuthority));
        }
    }

    private void ShowItemChange(string message, LatestOnly.Stamp status, LatestOnly.Stamp statusNavigation,
        Guid workspaceId, Task? switching, StatusAuthority? statusAuthority = null)
    {
        if (!status.IsCurrent || !statusNavigation.IsCurrent || statusAuthority?.IsCurrent == false)
        {
            return;
        }

        Status.Text = SettingsStatus.Text = _itemChangeStatusText = message;
        _itemChangeStatusWorkspace = workspaceId;
        _reviewSummary = null;
        if (switching is not null)
        {
            Track(ItemChangeMessage = ShowAfterSwitchAsync(switching, message, status, statusNavigation,
                workspaceId, statusAuthority));
        }
    }

    private void ShowItemChange(string message, LatestOnly.Stamp status, LatestOnly.Stamp statusNavigation,
        LatestOnly.Stamp navigation, Guid workspaceId, Task? switching)
    {
        if (navigation.IsCurrent)
            ShowItemChange(message, status, statusNavigation, workspaceId, switching);
    }

    /// <summary>
    /// Shows an item change's message once the open item it moved to another checkout has reloaded there, so the
    /// reload's progress doesn't replace it. A failed reload, another item opened since, a chat brought to the front, or
    /// anything else the status bar shows instead of the reloaded pane's own settled status is newer news and stays.
    /// </summary>
    private async Task ShowAfterReloadAsync(Task reload, LatestOnly.Stamp statusNavigation, string message,
        LatestOnly.Stamp status, Guid workspaceId, Task? switching, StatusAuthority? statusAuthority)
    {
        await reload;
        if (statusNavigation.IsCurrent && _activeWorkspace?.Id == workspaceId && FrontPaneShowsItsOwnStatus()
            && statusAuthority?.IsCurrent != false)
        {
            ShowItemChange(message, status, statusNavigation, workspaceId, switching, statusAuthority);
        }
    }

    private readonly LatestOnly _itemChangeStatus = new();
    private string? _itemChangeStatusText;
    private Guid? _itemChangeStatusWorkspace;

    private LatestOnly.Stamp ReserveItemChange()
    {
        using var request = _itemChangeStatus.Begin();
        return _itemChangeStatus.Capture();
    }

    private LatestOnly.Stamp? ReserveItemChange(LatestOnly.Stamp statusNavigation)
    {
        if (!statusNavigation.IsCurrent)
            return null;
        return ReserveItemChange();
    }

    private LatestOnly.Stamp? ReserveItemChange(LatestOnly.Stamp navigation, LatestOnly.Stamp statusNavigation) =>
        navigation.IsCurrent ? ReserveItemChange(statusNavigation) : null;

    /// <summary>The latest workspace switch an item change started, which lists the workspace's new repository.</summary>
    private (Guid Workspace, Task Switching)? _itemSwitch;

    /// <summary>Shows the latest item change's message again once the listing it waits for is shown.</summary>
    internal Task? ItemChangeMessage { get; private set; }

    /// <summary>
    /// Shows an item change's message again once the repository listing it started has replaced it with its summary.
    /// Anything else shown since, such as a document's progress or the listing's failure, is newer news and stays,
    /// as does a later change's message or another workspace.
    /// </summary>
    private async Task ShowAfterSwitchAsync(Task switching, string message, LatestOnly.Stamp status,
        LatestOnly.Stamp statusNavigation, Guid workspaceId, StatusAuthority? statusAuthority)
    {
        await switching;
        if (status.IsCurrent && statusNavigation.IsCurrent && _activeWorkspace?.Id == workspaceId
            && _reviewSummary is not null && Status.Text == _reviewSummary && statusAuthority?.IsCurrent != false)
        {
            Status.Text = _itemChangeStatusText = message;
            _itemChangeStatusWorkspace = workspaceId;
        }
    }

    private void RefreshShownItems()
    {
        LoadOtherRepositories();
        DisplayItemTabs();
        if (_activeWorkspace is not null && (!SessionRoots().SequenceEqual(_sessionRoots, WorkspaceStore.PathComparer)
            || !_sessionPins.SetEquals(PinnedSessionIds())))
        {
            Track(LoadSessionsAsync(SessionRoots()));
        }
    }

    /// <summary>Creates a workspace, empty or holding one item and its repository, and shows it.</summary>
    internal async Task<Guid?> CreateWorkspaceAsync(ItemTarget? target) => (await CreateWorkspaceResultAsync(target)).Id;

    /// <param name="selectionVersion">
    /// The rail selection version this request claimed when the user asked, if that was before this call, such as
    /// before looking the item up. A later choice or request keeps the window where it is, and the new workspace is
    /// only listed.
    /// </param>
    /// <param name="statusAuthority">The status this request may still report in, if it claimed one when the user asked.</param>
    /// <param name="ownsView">
    /// Whether the view the request was made in is still shown, when it was made in one. Once the view ends, the new
    /// workspace is only listed and its outcome is only returned.
    /// </param>
    private async Task<(Guid? Id, string Message)> CreateWorkspaceResultAsync(ItemTarget? target, long? selectionVersion = null,
        CancellationToken cancellationToken = default, StatusAuthority? statusAuthority = null, Func<bool>? ownsView = null)
    {
        var id = Guid.NewGuid();
        // Asking for a workspace is itself a rail choice, so only the latest request shows its workspace or its outcome.
        var ownSelection = selectionVersion ?? ++_workspaceSelectionVersion;
        if (selectionVersion is null)
            YieldPendingTargetOpen();
        // A discovery page shows the returned message itself, so its outcome may give way to a newer choice. Other
        // callers drop the message, so the status bar is the only place a failure can show.
        bool MayShowOutcome() => (selectionVersion is null || ownSelection == _workspaceSelectionVersion)
            && (statusAuthority?.IsCurrentExceptItemChange ?? true) && (ownsView?.Invoke() ?? true);
        try
        {
            var prepared = target is not null ? await PrepareItemAsync(target, cancellationToken) : null;
            cancellationToken.ThrowIfCancellationRequested();
            var creationOwnsSelection = false;
            string? message = null;
            Exception? updateError = null;
            var created = await EditCatalogAsync(target?.Origin ?? LoadOrigin.Ordinary, catalog =>
            {
                var name = UniqueWorkspaceName(catalog, WorkspaceNameFor(target?.WorkspaceName));
                var workspace = new WorkspaceRecord(id, name, []);
                catalog = catalog.AddWorkspace(workspace);
                if (target is not null)
                    catalog = AddPreparedItem(catalog, id, target, prepared!);
                return (catalog, name);
            }, name =>
            {
                message = $"Created {name}." + prepared?.Warning;
                SettingsStatus.Text = message;
                if (creationOwnsSelection && _activeWorkspaceId == id)
                    Status.Text = message;
            }, _ =>
            {
                creationOwnsSelection = ownSelection == _workspaceSelectionVersion && (ownsView?.Invoke() ?? true);
                if (creationOwnsSelection)
                    SetDiscovery(null);
                return creationOwnsSelection
                    ? (id, id) : (_activeWorkspaceId, (SavedWorkspaces.SelectedItem as WorkspaceEntry)?.Id);
            }, switchMayPublish: () => creationOwnsSelection && _activeWorkspaceId == id,
            updateFailed: error => updateError = error, cancellationToken: cancellationToken);
            if (message is null)
            {
                message = $"Created {created}, but the window couldn't be updated"
                    + (target?.Origin.Subject is null ? $": {updateError?.Message}" : ".") + prepared?.Warning;
                if (target?.Origin.Subject is not null)
                    SettingsStatus.Text = message;
                // A creation that took the window has left the view it came from, but its outcome is still the window's.
                if (creationOwnsSelection || MayShowOutcome())
                    Status.Text = message;
            }
            return (id, message);
        }
        catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException
            or NotSupportedException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            var safe = TargetHandoffFailure(target, error);
            SettingsStatus.Text = safe ?? error.Message;
            var failure = safe ?? $"Couldn't create a workspace: {error.Message}";
            if (MayShowOutcome())
                Status.Text = failure;
            return (null, failure);
        }
    }

    /// <summary>A workspace name from an item's title, which may be blank or hold text a name can't.</summary>
    private static string WorkspaceNameFor(string? title)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Contains('\0'))
            return "New workspace";
        var text = new System.Globalization.StringInfo(title.Trim());
        // Cutting between text elements would split a surrogate pair or a combining sequence.
        return text.LengthInTextElements > 40 ? text.SubstringByTextElements(0, 40).TrimEnd() + "…" : text.String;
    }

    private static string UniqueWorkspaceName(WorkspaceCatalog catalog, string name)
    {
        var names = catalog.Workspaces.Select(workspace => workspace.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        var unique = name;
        for (var i = 2; names.Contains(unique); i++)
        {
            unique = $"{name} {i}";
        }

        return unique;
    }

    private async void NewWorkspace(object? sender, RoutedEventArgs args)
    {
        using var busy = _work.Begin();
        await CreateWorkspaceAsync(null);
        WorkspaceName.Focus();
        WorkspaceName.SelectAll();
    }
    private bool TogglePinnedFromKey(ListBox list)
    {
        if (list != ItemTabs || list.SelectedItem is not { } item)
        {
            return false;
        }

        Track(TogglePinnedAsync(item));
        return true;
    }
}
