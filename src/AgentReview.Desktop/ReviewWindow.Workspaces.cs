using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using AgentReview.Core;

namespace AgentReview.Desktop;

public sealed partial class ReviewWindow
{
    private readonly WorkspaceCatalogStore _store;
    private readonly SessionCatalog _sessionCatalog;
    private CancellationTokenSource? _sessionLoad;
    private WorkspaceCatalog _catalog = WorkspaceCatalog.Empty;
    private WorkspaceEntry[] _savedWorkspaces = [];
    // The workspace page shows only a workspace whose layout and items have been switched to, not one still deferred.
    private bool _workspaceSwitchedTo;
    private Guid? _activeWorkspaceId;
    private WorkspaceEntry? _activeWorkspace => _activeWorkspaceId is { } id
        && _catalog.Workspaces.FirstOrDefault(workspace => workspace.Id == id) is { } workspace
            ? new WorkspaceEntry(workspace, _catalog.PrimaryRepository(workspace)) : null;
    private long _workspaceSelectionVersion;
    private bool _startupWorkspacePending = true;
    private WorkspaceEntry? _deferredWorkspace;
    private bool _settingsReady;
    private bool _updatingLists;
    private bool _catalogLoadSettled;

    private async Task InitializeWorkspacesAsync(string? checkout, TaskCompletionSource startup)
    {
        UpdateSettingsActions();
        try
        {
            await LoadSeenHeadsAsync();
            if (_closed || _catalogEditsSealed)
                return;
            var catalog = await Task.Run(_store.Load);
            if (_catalogEditsSealed)
                return;
            Track(PruneCacheAsync());
            _settingsReady = true;
            _catalogLoadSettled = true;
            var first = catalog.Workspaces.FirstOrDefault()?.Id;
            // Both rails stay disabled until now, so nothing the user chose can be overridden here.
            SetDiscovery(first is null ? _discoveryPages.FirstOrDefault() : null);
            SetWorkspaceLists(catalog, first, first);
            WelcomeMessage.Text = "Add a local Git checkout in Settings to start reviewing pull requests.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or InvalidDataException)
        {
            WelcomeMessage.Text = "Saved workspaces couldn't be loaded. See Settings for details.";
            SettingsStatus.Text = $"Couldn't load workspace settings from {_store.FilePath}: {error.Message}";
            _catalogLoadSettled = true;
            UpdateSettingsActions();
            return;
        }
        finally
        {
            startup.TrySetResult();
        }

        if (checkout is not null)
        {
            var added = await ReportSettingsErrorsAsync(() => AddCheckoutAsync(checkout));
            if (_closing)
            {
                _workspaceSwitchDeferred = true;
                return;
            }
            if (_closed)
                return;
            if (!added)
            {
                ShowSettings(true);
            }
        }

        if (_closing)
        {
            _workspaceSwitchDeferred = true;
            return;
        }
        if (_closed)
            return;
        _startupWorkspacePending = false;
        ResumeDeferredWorkspaceSwitch(initial: true);
    }

    private void SetWorkspaceLists(WorkspaceCatalog catalog, Guid? active, Guid? selected, bool keepName = false,
        StatusAuthority? reloadStatusAuthority = null, Func<bool>? switchMayPublish = null)
    {
        // A create or add that took the selection from the shown target replaces it.
        if (_discovery is null)
            LeaveTarget(restore: false);
        var previous = _activeWorkspace;
        var previousSelection = SavedWorkspaces.SelectedItem as WorkspaceEntry;
        ReplaceCatalog(catalog);
        var nextActive = catalog.Workspaces.Any(workspace => workspace.Id == active)
            ? active : catalog.Workspaces.FirstOrDefault()?.Id;
        // A target view has no active workspace; leaving it picks the workspace to return to.
        _activeWorkspaceId = _target is null ? nextActive : null;
        PrunePinnedDetails();
        var workspaces = WorkspaceEntry.From(catalog);
        _savedWorkspaces = workspaces;
        _updatingLists = true;
        try
        {
            WorkspaceRail.ItemsSource = workspaces;
            WorkspaceRail.SelectedItem = _discovery is null
                ? workspaces.FirstOrDefault(workspace => workspace.Id == _activeWorkspaceId) : null;
            DiscoveryRail.SelectedItem = _discovery;
            SavedWorkspaces.ItemsSource = workspaces;
            SavedWorkspaces.SelectedItem = workspaces.FirstOrDefault(workspace => workspace.Id == selected);
            SavedWorkspacesHint.IsVisible = workspaces.Length == 0;
            SetRepositoryList(catalog);
        }
        finally
        {
            _updatingLists = false;
        }
        UpdateDestinationVisibility();

        if (keepName || previousSelection?.Id == selected && selected is not null)
        {
            UpdateSettingsActions();
        }
        else
        {
            UpdateNameField();
        }
        ReconcileWorkspace(previous, reloadStatusAuthority: reloadStatusAuthority, switchMayPublish: switchMayPublish);
    }

    private static bool SameWorkspaceSource(WorkspaceEntry? left, WorkspaceEntry? right) =>
        left?.Id == right?.Id && left?.Repository?.Id == right?.Repository?.Id
        && WorkspaceStore.PathComparer.Equals(left?.Directory, right?.Directory)
        && (left?.Directory is not null || string.Equals(left?.Repository?.GitHubIdentity, right?.Repository?.GitHubIdentity,
            StringComparison.OrdinalIgnoreCase));

    private Task? _catalogWorkspaceSwitch;
    private (Task Reload, bool FrontReloads)? _catalogItemReload;

    private void ReconcileWorkspace(WorkspaceEntry? previous, bool initial = false, StatusAuthority? reloadStatusAuthority = null,
        Func<bool>? switchMayPublish = null)
    {
        var current = _activeWorkspace;
        if (_closing || _startupWorkspacePending)
        {
            if (_closing && !_startupWorkspacePending && !_workspaceSwitchDeferred
                && current is not null && SameWorkspaceSource(previous, current))
                RefreshShownItems();
            if (!_workspaceSwitchDeferred)
                _deferredWorkspace = previous;
            _workspaceSwitchDeferred = true;
            return;
        }
        if (_closed)
            return;
        if (!SameWorkspaceSource(previous, current))
        {
            if (previous?.Directory is { } oldDirectory && current?.Directory is { } newDirectory
                && WorkspaceStore.PathComparer.Equals(oldDirectory, newDirectory)
                && previous.Repository?.Id != current.Repository?.Id)
                ForgetReviewCache(previous.Repository, oldDirectory);
            var publishStatus = initial || switchMayPublish?.Invoke() == true;
            _catalogWorkspaceSwitch = SwitchWorkspaceAsync(previous, current,
                preserveStatusAuthority: !publishStatus, publishStatus: publishStatus);
            Track(_catalogWorkspaceSwitch);
        }
        else if (current is not null)
        {
            WorkspaceTitle.Text = current.Name;
            if (current.Directory is null)
                RepositoryLabel.Text = current.Detail;
            UpdateFinishedItemFilter(current.Workspace.HideFinishedItems);
            RefreshShownItems();
            _catalogItemReload = ReloadChangedItemCheckouts(reloadStatusAuthority);
            Track(_catalogItemReload.Value.Reload);
            InvalidateCheckoutSearch();
        }
    }

    private void ResumeDeferredWorkspaceSwitch(bool initial = false)
    {
        if (!_workspaceSwitchDeferred || _closing || _closed || _startupWorkspacePending)
            return;
        var previous = _deferredWorkspace;
        _deferredWorkspace = null;
        _workspaceSwitchDeferred = false;
        ReconcileWorkspace(previous, initial);
    }
    private void DiscoverySelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (_updatingLists || DiscoveryRail.SelectedItem is not DiscoveryDestination destination)
            return;
        // Choosing a destination is a selection, so a workspace being created or added doesn't take it over.
        var changed = _discovery != destination;
        if (changed)
            _workspaceSelectionVersion++;
        SetDiscovery(destination);
        SetRailSelection(WorkspaceRail, null);
        ShowSettings(false);
        if (changed)
            LeaveTarget(restore: true);
        UpdateDestinationVisibility();
    }

    private void SetRailSelection(ListBox rail, object? item)
    {
        _updatingLists = true;
        try
        {
            rail.SelectedItem = item;
        }
        finally
        {
            _updatingLists = false;
        }
    }

    private async void WorkspaceSelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        using var busy = _work.Begin();
        if (!_updatingLists && WorkspaceRail.SelectedItem is WorkspaceEntry target)
        {
            var leavingDiscovery = _discovery is not null;
            LeaveTarget(restore: false);
            SetDiscovery(null);
            SetRailSelection(DiscoveryRail, null);
            ShowSettings(false);
            var previous = _activeWorkspace;
            // Returning from a destination to the active workspace is still a choice that a pending create must respect.
            if (leavingDiscovery || _activeWorkspaceId != target.Id)
            {
                _activeWorkspaceId = target.Id;
                _workspaceSelectionVersion++;
            }
            UpdateDestinationVisibility();
            if (_closing || _startupWorkspacePending)
            {
                ReconcileWorkspace(previous);
                return;
            }
            if (!SameWorkspaceSource(previous, target))
                await SwitchWorkspaceAsync(previous, target);
        }
    }

    private void WorkspaceTapped(object? sender, TappedEventArgs args)
    {
        if (args.Source is Avalonia.Visual visual &&
            visual.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { IsSelected: true })
        {
            ShowSettings(false);
        }
    }

    private void ToggleSettings(object? sender, RoutedEventArgs args) =>
        ShowSettings(SettingsButton.IsChecked == true);

    private void OpenSettings(object? sender, RoutedEventArgs args) => ShowSettings(true);
    private void CloseSettings(object? sender, RoutedEventArgs args) => ShowSettings(false);

    private void ShowSettings(bool visible)
    {
        CancelRemovalConfirmation();
        var leavingSettings = SettingsPage.IsVisible && !visible;
        if (visible && !SettingsPage.IsVisible)
            _settingsShowings++;
        if (visible)
            EnsureHotlistEditor();
        SettingsButton.IsChecked = visible;
        SettingsPage.IsVisible = visible;
        ReviewPage.IsVisible = !visible;
        // Settings covers the destination, so its load stops until the destination is shown again.
        RunDiscovery();
        UpdateSidebarVisibility();
        if (visible && SavedWorkspaces.SelectedItem is null)
        {
            SavedWorkspaces.SelectedItem = _savedWorkspaces.FirstOrDefault(workspace => workspace.Id == _activeWorkspaceId)
                ?? _savedWorkspaces.FirstOrDefault();
        }
        if (leavingSettings)
            QueueCurrentVisit();
    }

    private void UpdateSidebarVisibility()
    {
        Sidebar.IsVisible = _activeWorkspace is not null || _target is not null;
        SidebarToggle.IsChecked = !Dock.Layout.IsClosed(Panes.Items);
    }

    // The workspace page hides its panes without making them unavailable, so the dock keeps a maximized group.
    private void UpdateDestinationVisibility()
    {
        var workspaceWasShown = WorkspacePage.IsVisible;
        var targetShown = _target is not null;
        DiscoveryPage.IsVisible = _discovery is not null && !targetShown;
        RenderDiscovery();
        WorkspacePage.IsVisible = targetShown || _discovery is null && _workspaceSwitchedTo;
        Welcome.IsVisible = !targetShown && _discovery is null && !_workspaceSwitchedTo;
        AddWorkspaceItemsButton.IsVisible = HideFinishedItems.IsVisible = !targetShown;
        UpdateSidebarVisibility();
        if (!workspaceWasShown && WorkspacePage.IsVisible)
            QueueCurrentVisit();
    }

    private static void FocusList(ListBox list)
    {
        if (list.SelectedIndex < 0 && list.ItemCount > 0)
        {
            list.SelectedIndex = 0;
        }

        if (list.SelectedIndex >= 0)
        {
            list.ScrollIntoView(list.SelectedIndex);
            if (list.ContainerFromIndex(list.SelectedIndex) is { } container)
            {
                container.Focus(NavigationMethod.Directional);
                return;
            }
        }

        list.Focus(NavigationMethod.Directional);
    }

    /// <summary>Puts keyboard focus back on a list whose items were replaced, without changing its selection.</summary>
    private static void RestoreFocus(ListBox list)
    {
        if (list.SelectedIndex >= 0)
        {
            list.ScrollIntoView(list.SelectedIndex);
            if (list.ContainerFromIndex(list.SelectedIndex) is { } container)
            {
                container.Focus(NavigationMethod.Directional);
                return;
            }
        }

        list.Focus(NavigationMethod.Directional);
    }

    private void FocusSidebar() => Dock.FocusPane(Panes.Items);

    /// <summary>Loads pinned sessions and resolves their checkout roots for repository linking.</summary>
    private async Task LoadSessionsAsync(IReadOnlyList<string> directories)
    {
        var previous = _sessionLoad;
        previous?.Cancel();
        _sessionRoots = directories;
        var pinned = PinnedSessionIds().ToHashSet(StringComparer.Ordinal);
        _sessionPins = pinned;
        _sessionFailure = null;
        if (pinned.Count == 0)
        {
            _sessionLoad = null;
            _sessionRootRepositories.Clear();
            _listedSessions = [];
            DisplayItemTabs();
            return;
        }

        using var load = new CancellationTokenSource();
        _sessionLoad = load;
        if (ItemTabs.ItemCount == 0)
        {
            ItemTabsHint.Text = "Loading chats...";
            ItemTabsHint.IsVisible = true;
        }
        try
        {
            var repositories = directories.ToDictionary(directory => directory,
                directory => _catalog.FindRepositoryByPath(directory)?.Id, WorkspaceStore.PathComparer);
            var (sessions, rootRepositories) = await Task.Run(async () =>
            {
                var roots = new Dictionary<string, Guid?>(WorkspaceStore.PathComparer);
                foreach (var directory in directories)
                {
                    roots[directory] = repositories[directory];
                    try
                    {
                        foreach (var worktree in await _reviews.ListWorktreesAsync(directory, load.Token))
                        {
                            roots.TryAdd(worktree, repositories[directory]);
                        }
                    }
                    catch (CommandException)
                    {
                    }
                }

                return (await _sessionCatalog.ListAsync([], load.Token, pinned), roots);
            }, load.Token);
            if (_sessionLoad != load)
            {
                return;
            }

            _sessionRootRepositories.Clear();
            foreach (var (root, repository) in rootRepositories)
            {
                if (repository is { } id)
                {
                    _sessionRootRepositories[root] = id;
                }
            }

            _listedSessions = sessions;
            foreach (var session in sessions)
                _startingChats.Remove(session.Id);
            _sessionLoad = null;
            DisplayItemTabs();
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (_sessionLoad == load)
            {
                _sessionLoad = null;
                _sessionFailure = $"Couldn't read Copilot sessions: {error.Message}";
                DisplayItemTabs();
            }
        }
        finally
        {
            if (_sessionLoad == load)
            {
                _sessionLoad = null;
            }
        }
    }


    private async void AddCheckout(object? sender, RoutedEventArgs args)
    {
        using var busy = _work.Begin();
        await ReportSettingsErrorsAsync(async () =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new() { Title = "Create a workspace from a checkout" });
            if (folders.Count == 0)
            {
                return;
            }

            var path = folders[0].TryGetLocalPath()
                ?? throw new CommandException("Select a checkout on the local filesystem.");
            await AddCheckoutAsync(path);
        });
    }

    internal async Task AddCheckoutAsync(string path)
    {
        // Adding a checkout can show a workspace, so asking for it is a rail choice that older requests yield to.
        var selectionVersion = ++_workspaceSelectionVersion;
        YieldPendingTargetOpen();
        var repository = await IdentifyCheckoutAsync(path);
        var id = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        await EditCatalogAsync(LoadOrigin.Ordinary, catalog =>
        {
            var known = catalog.FindRepositoryByPath(repository.LocalPath!);
            var (updated, added) = known is not null ? (catalog, known) : catalog.AddRepository(repository);
            var existing = updated.Workspaces.FirstOrDefault(workspace => updated.PrimaryRepository(workspace)?.Id == added.Id)
                ?? updated.WorkspacesContaining(WorkspaceItemKind.Repository, added.Id).FirstOrDefault();
            if (existing is not null)
                return (updated, (existing.Id, known is not null ? $"{existing.Name} is already saved."
                    : $"Added {repository.LocalPath} as another checkout of {RepositoryTitle(added)}."));
            var folder = Path.GetFileName(added.LocalPath);
            var workspace = new WorkspaceRecord(id, string.IsNullOrWhiteSpace(folder) ? added.LocalPath! : folder,
                [new WorkspaceItem(itemId, WorkspaceItemKind.Repository, added.Id)]);
            return (updated.AddWorkspace(workspace), (id, $"Added {workspace.Name}."));
        }, result =>
        {
            if (selectionVersion == _workspaceSelectionVersion
                && (_discovery is not null || _activeWorkspaceId != result.Item1))
            {
                SetDiscovery(null);
                SetWorkspaceLists(_catalog, result.Item1, result.Item1);
            }
            SettingsStatus.Text = result.Item2;
        }, result =>
        {
            if (selectionVersion == _workspaceSelectionVersion)
            {
                SetDiscovery(null);
                return (result.Item1, result.Item1);
            }
            return (_activeWorkspaceId, (SavedWorkspaces.SelectedItem as WorkspaceEntry)?.Id);
        });
    }

    private async void RenameWorkspace(object? sender, RoutedEventArgs args)
    {
        using var busy = _work.Begin();
        if (SavedWorkspaces.SelectedItem is not WorkspaceEntry selected
            || WorkspaceName.Text?.Trim() is not { Length: > 0 } name || name == selected.Name)
        {
            return;
        }

        await ReportSettingsErrorsAsync(async () =>
        {
            await EditCatalogAsync(LoadOrigin.Ordinary, catalog =>
            {
                var existing = catalog.Workspaces.FirstOrDefault(workspace => workspace.Id == selected.Id)
                    ?? throw new InvalidOperationException("The workspace was removed.");
                return existing.Name == name ? (catalog, false)
                    : (catalog.UpdateWorkspace(selected.Id, workspace => workspace with { Name = name }), true);
            }, _ =>
            {
                SettingsStatus.Text = $"Renamed workspace to {name}.";
            });
        });
    }

    private async void RemoveWorkspace(object? sender, RoutedEventArgs args)
    {
        using var busy = _work.Begin();
        if (SavedWorkspaces.SelectedItem is not WorkspaceEntry selected)
        {
            return;
        }

        await ReportSettingsErrorsAsync(async () =>
        {
            await EditCatalogAsync(LoadOrigin.Ordinary, catalog =>
            {
                if (catalog.Workspaces.All(workspace => workspace.Id != selected.Id))
                    throw new InvalidOperationException("The workspace was removed.");
                var next = catalog.RemoveWorkspace(selected.Id);
                return (next, (Removed: selected.Id, Fallback: next.Workspaces.FirstOrDefault()?.Id));
            }, _ =>
            {
                if (selected.Directory is { } directory)
                    ForgetReviewCache(selected.Repository, directory);
                SettingsStatus.Text = $"Removed {selected.Name} from the app. Its checkout was not changed.";
            }, result =>
            {
                var active = _activeWorkspaceId;
                if (active == result.Removed)
                    active = result.Fallback;
                var selectedWorkspace = (SavedWorkspaces.SelectedItem as WorkspaceEntry)?.Id;
                if (selectedWorkspace == result.Removed || selectedWorkspace is null)
                    selectedWorkspace = active ?? result.Fallback;
                return (active, selectedWorkspace);
            });
        });
    }

    internal Func<Task>? BeforeRepositoryIdentitySave { get; set; }

    private async Task RecordRepositoryNameAsync(Guid id, ReviewWorkspace review)
    {
        if (review.RepositoryIdentity is null || review.Repository.Split('/') is not [_, var owner, var name])
            return;

        if (BeforeRepositoryIdentitySave is { } beforeSave)
            await beforeSave();
        await ReportSettingsErrorsAsync(async () =>
        {
            await EditCatalogAsync(LoadOrigin.Ordinary, catalog =>
            {
                var current = catalog.FindRepository(id);
                if (current is null || current.GitHubIdentity != review.RepositoryIdentity)
                    return (catalog, false);
                return (catalog.ReplaceRepository(current with { Owner = owner, Name = name }), true);
            }, keepName: true);
        });
    }

    private async Task<bool> ReportSettingsErrorsAsync(Func<Task> change)
    {
        if (!_settingsReady || _catalogEditsSealed)
        {
            SettingsStatus.Text = "Workspace settings are not available for editing.";
            return false;
        }

        try
        {
            await change();
            return true;
        }
        catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException
            or NotSupportedException or InvalidDataException or InvalidOperationException or ArgumentException or JsonException)
        {
            SettingsStatus.Text = error.Message;
            return false;
        }
    }

    private void SavedWorkspaceSelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (!_updatingLists)
        {
            UpdateNameField();
        }
    }

    private void UpdateNameField()
    {
        WorkspaceName.Text = (SavedWorkspaces.SelectedItem as WorkspaceEntry)?.Name;
        UpdateSettingsActions();
    }

    private void UpdateSettingsActions()
    {
        var canChange = _settingsReady && !_catalogEditsSealed;
        var selected = SavedWorkspaces.SelectedItem as WorkspaceEntry;
        WorkspaceRail.IsEnabled = canChange;
        DiscoveryRail.IsEnabled = _catalogLoadSettled && !_catalogEditsSealed;
        HideFinishedItems.IsEnabled = canChange;
        CreateWorkspaceButton.IsEnabled = AddCheckoutButton.IsEnabled = NewWorkspaceButton.IsEnabled = canChange;
        RemoveWorkspaceButton.IsEnabled = canChange && selected is not null;
        WorkspaceName.IsEnabled = RemoveWorkspaceButton.IsEnabled;
        RenameWorkspaceButton.IsEnabled = WorkspaceName.IsEnabled
            && WorkspaceName.Text?.Trim() is { Length: > 0 } name && name != selected?.Name;

        var repository = RepositoryList.SelectedItem as RepositoryEntry;
        if (_confirmingRemoval is { } confirming && confirming != repository?.Id)
        {
            CancelRemovalConfirmation();
        }

        AddRepositoryButton.IsEnabled = canChange;
        LocateRepositoryButton.IsEnabled = RemoveRepositoryButton.IsEnabled = canChange && repository is not null;
    }
}
