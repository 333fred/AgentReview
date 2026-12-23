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
    private WorkspaceEntry? _activeWorkspace;
    private bool _settingsReady;
    private bool _changingSettings;
    private Task? _quietChange;
    /// <summary>The settings change running now, quiet or not, for changes that wait for it.</summary>
    private Task? _settingsChange;
    /// <summary>Raised when a settings change finds another one running, before it waits or gives up, for tests.</summary>
    internal event Action? SettingsChangeBusy;
    /// <summary>Raised when a settings change takes the settings lock, for tests.</summary>
    internal event Action? SettingsChangeStarted;
    private bool _updatingLists;

    private async Task InitializeWorkspacesAsync(string? checkout)
    {
        UpdateSettingsActions();
        await LoadSeenHeadsAsync();
        if (_closed)
            return;
        try
        {
            var catalog = await Task.Run(_store.Load);
            _ = PruneCacheAsync();
            _settingsReady = true;
            var first = catalog.Workspaces.FirstOrDefault()?.Id;
            SetWorkspaceLists(catalog, first, first);
            WelcomeMessage.Text = "Add a local Git checkout in Settings to start reviewing pull requests.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or InvalidDataException)
        {
            WelcomeMessage.Text = "Saved workspaces couldn't be loaded. See Settings for details.";
            SettingsStatus.Text = $"Couldn't load workspace settings from {_store.FilePath}: {error.Message}";
            return;
        }

        if (checkout is not null)
        {
            if (!await RunSettingsChangeAsync(() => AddCheckoutAsync(checkout)))
            {
                ShowSettings(true);
            }
        }

        await SwitchWorkspaceAsync(WorkspaceRail.SelectedItem as WorkspaceEntry);
    }

    private void SetWorkspaceLists(WorkspaceCatalog catalog, Guid? active, Guid? selected, bool keepName = false)
    {
        _catalog = catalog;
        PrunePinnedDetails();
        var workspaces = WorkspaceEntry.From(catalog);
        _savedWorkspaces = workspaces;
        _updatingLists = true;
        try
        {
            WorkspaceRail.ItemsSource = workspaces;
            WorkspaceRail.SelectedItem = workspaces.FirstOrDefault(workspace => workspace.Id == active);
            SavedWorkspaces.ItemsSource = workspaces;
            SavedWorkspaces.SelectedItem = workspaces.FirstOrDefault(workspace => workspace.Id == selected);
            SavedWorkspacesHint.IsVisible = workspaces.Length == 0;
            SetRepositoryList(catalog);
        }
        finally
        {
            _updatingLists = false;
        }

        if (keepName)
        {
            UpdateSettingsActions();
        }
        else
        {
            UpdateNameField();
        }
    }
    private async void WorkspaceSelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (!_updatingLists && WorkspaceRail.SelectedItem is WorkspaceEntry target)
        {
            ShowSettings(false);
            await SwitchWorkspaceAsync(target);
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
        SettingsButton.IsChecked = visible;
        SettingsPage.IsVisible = visible;
        ReviewPage.IsVisible = !visible;
        UpdateSidebarVisibility();
        if (visible && SavedWorkspaces.SelectedItem is null)
        {
            SavedWorkspaces.SelectedItem = _activeWorkspace ?? _savedWorkspaces.FirstOrDefault();
        }
        if (leavingSettings)
            QueueCurrentVisit();
    }

    private void UpdateSidebarVisibility()
    {
        Sidebar.IsVisible = _activeWorkspace is not null;
        SidebarToggle.IsChecked = !Dock.Layout.IsClosed(Panes.Items);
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
            var pinnedRepositories = (ShownWorkspaceRecord?.Items ?? [])
                .Where(item => item.Kind == WorkspaceItemKind.Session && item.SessionId is not null && item.RepositoryId is not null)
                .GroupBy(item => item.SessionId!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().RepositoryId!, StringComparer.Ordinal);
            var (sessions, rootRepositories) = await Task.Run(async () =>
            {
                var roots = new Dictionary<string, string?>(WorkspaceStore.PathComparer);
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

                var listed = await _sessionCatalog.ListAsync([], load.Token, pinned);
                var resolved = new Dictionary<(string, string), string?>();
                var sessions = new List<CopilotSession>(listed.Count);
                foreach (var session in listed)
                {
                    // The repository the session ran in: its checkout's, or, once that checkout is gone, the one it
                    // was pinned under.
                    var repository = RootRepository(roots, session.Directory) ?? pinnedRepositories.GetValueOrDefault(session.Id);
                    string? branches = null;
                    if (repository is not null && !repository.StartsWith("local/", StringComparison.Ordinal))
                    {
                        // The Copilot CLI records only a name, which may be a fork of that repository.
                        if (session.Repository is not { Length: > 0 } name)
                        {
                            branches = repository;
                        }
                        else if (name.Split('/') is [var owner, var named]
                            && RepositoryRecord.IsComponent(owner) && RepositoryRecord.IsComponent(named))
                        {
                            if (!resolved.TryGetValue((repository, name), out branches))
                            {
                                branches = await _reviews.ResolveSessionRepositoryAsync(repository, name, load.Token);
                                resolved[(repository, name)] = branches;
                            }
                        }
                    }
                    sessions.Add(session with { BranchRepositoryId = branches });
                }

                return ((IReadOnlyList<CopilotSession>)sessions, roots);
            }, load.Token);
            if (_sessionLoad != load)
            {
                return;
            }

            _sessionRootRepositories.Clear();
            foreach (var (root, repository) in rootRepositories)
            {
                if (repository is not null)
                {
                    _sessionRootRepositories[root] = repository;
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
        if (await RunSettingsChangeAsync(async () =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new() { Title = "Create a workspace from a checkout" });
            if (folders.Count == 0)
            {
                return;
            }

            var path = folders[0].TryGetLocalPath()
                ?? throw new CommandException("Select a checkout on the local filesystem.");
            await AddCheckoutAsync(path);
        }))
        {
            await SwitchWorkspaceAsync(WorkspaceRail.SelectedItem as WorkspaceEntry);
        }
    }

    private async Task AddCheckoutAsync(string path)
    {
        var repository = await IdentifyCheckoutAsync(path);

        var (catalog, added) = _catalog.AddRepository(repository);

        // Another checkout of a repository opens a workspace that already has it.
        if ((_savedWorkspaces.FirstOrDefault(workspace => workspace.Repository?.Id == added.Id)
            ?? _savedWorkspaces.FirstOrDefault(workspace => catalog.WorkspacesContaining(WorkspaceItemKind.Repository, added.Id)
                .Any(record => record.Id == workspace.Id))) is { } existing)
        {
            if (added != _catalog.FindRepository(added.Id))
            {
                await SaveCatalogAsync(catalog, existing.Id, existing.Id);
                SettingsStatus.Text = $"Added {repository.LocalPath} as another checkout of {RepositoryTitle(added)}.";
            }
            else
            {
                SetWorkspaceLists(_catalog, existing.Id, existing.Id);
                SettingsStatus.Text = $"{existing.Name} is already saved.";
            }

            return;
        }

        var folder = Path.GetFileName(added.LocalPath);
        var workspace = new WorkspaceRecord(Guid.NewGuid(), string.IsNullOrWhiteSpace(folder) ? added.LocalPath! : folder,
            [WorkspaceItem.ForRepository(added.Id)]);
        await SaveCatalogAsync(catalog.AddWorkspace(workspace), workspace.Id, workspace.Id);
        SettingsStatus.Text = $"Added {workspace.Name}.";
    }

    private async void RenameWorkspace(object? sender, RoutedEventArgs args)
    {
        if (SavedWorkspaces.SelectedItem is not WorkspaceEntry selected
            || WorkspaceName.Text?.Trim() is not { Length: > 0 } name || name == selected.Name)
        {
            return;
        }

        if (await RunSettingsChangeAsync(async () =>
        {
            await SaveCatalogAsync(_catalog.UpdateWorkspace(selected.Id, workspace => workspace with { Name = name }),
                _activeWorkspace?.Id, selected.Id);
            SettingsStatus.Text = $"Renamed workspace to {name}.";
        }))
        {
            await SwitchWorkspaceAsync(WorkspaceRail.SelectedItem as WorkspaceEntry);
        }
    }

    private async void RemoveWorkspace(object? sender, RoutedEventArgs args)
    {
        if (SavedWorkspaces.SelectedItem is not WorkspaceEntry selected)
        {
            return;
        }

        if (await RunSettingsChangeAsync(async () =>
        {
            var catalog = _catalog.RemoveWorkspace(selected.Id);
            var next = _activeWorkspace?.Id == selected.Id ? catalog.Workspaces.FirstOrDefault()?.Id : _activeWorkspace?.Id;
            await SaveCatalogAsync(catalog, next, next);
            _reviewCache.Remove(selected.Id);

            SettingsStatus.Text = $"Removed {selected.Name} from the app. Its checkout was not changed.";
        }))
        {
            await SwitchWorkspaceAsync(WorkspaceRail.SelectedItem as WorkspaceEntry);
        }
    }

    private async Task SaveCatalogAsync(WorkspaceCatalog catalog, Guid? active, Guid? selected)
    {
        await Task.Run(() => _store.Save(catalog));
        SetWorkspaceLists(catalog, active, selected);
    }

    private Task RecordRepositoryNameAsync(ReviewWorkspace review, CancellationToken token) =>
        RecordRepositoryNameAsync(review.Repository, review.RepositoryName, review.RepositoryNameObservation, token);

    /// <summary>When the name each repository's record was last given was asked for.</summary>
    private readonly Dictionary<string, long> _repositoryNameObservations = new(StringComparer.Ordinal);

    /// <summary>
    /// only through here, in the order they were asked for, so a slow listing can't undo a newer rename.
    /// </summary>
    private async Task RecordRepositoryNameAsync(string repositoryId, string? slug, long observation, CancellationToken token)
    {
        if (slug?.Split('/') is not [_, var owner, var name]
            || _repositoryNameObservations.GetValueOrDefault(repositoryId) >= observation)
            return;
        _repositoryNameObservations[repositoryId] = observation;
        if (_catalog.FindRepository(repositoryId) is not { } known || known.Slug == slug)
            return;

        await RunSettingsChangeAsync(async () =>
        {
            if (_repositoryNameObservations.GetValueOrDefault(repositoryId) != observation
                || _catalog.FindRepository(repositoryId) is not { } repository || repository.Slug == slug)
                return;
            var catalog = _catalog.ReplaceRepository(repository with { Owner = owner, Name = name });
            await Task.Run(() => _store.Save(catalog));

            // The user may have switched workspaces during the save, so keep whatever is selected now.
            var shown = _activeWorkspace?.Id;
            var selected = SavedWorkspaces.SelectedItem as WorkspaceEntry;
            SetWorkspaceLists(catalog, shown, selected?.Id, keepName: selected is not null);
            _activeWorkspace = _savedWorkspaces.FirstOrDefault(workspace => workspace.Id == shown);
        }, quiet: true, wait: true, cancellationToken: token);
    }

    /// <param name="wait">
    /// Waits for a change the user already started instead of being dropped, for changes that don't come from controls
    /// the running change disables, such as adding a reference from the palette.
    /// </param>
    /// <param name="cancellationToken">Gives up on waiting, and on starting the change, once whoever asked for it has.</param>
    private async Task<bool> RunSettingsChangeAsync(Func<Task> change, bool quiet = false, bool wait = false,
        CancellationToken cancellationToken = default, Action<Exception>? reportError = null)
    {
        // A quiet change is a background save the user didn't ask for. It leaves the controls enabled, so a change the
        // user starts meanwhile waits for it instead of being dropped.
        while (true)
        {
            if (!quiet && _quietChange is { } running)
                await running.WaitAsync(cancellationToken);
            else if (_changingSettings && _settingsChange is { } other)
            {
                SettingsChangeBusy?.Invoke();
                if (!wait)
                    break;
                await other.WaitAsync(cancellationToken);
            }
            else
                break;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!_settingsReady || _changingSettings)
        {
            return false;
        }

        _changingSettings = true;
        SettingsChangeStarted?.Invoke();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _settingsChange = done.Task;
        var quietDone = quiet ? done : null;
        if (quietDone is not null)
        {
            _quietChange = quietDone.Task;
        }
        else
        {
            UpdateSettingsActions();
        }

        try
        {
            await change();
            return true;
        }
        catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException
            or NotSupportedException or InvalidDataException or InvalidOperationException)
        {
            if (reportError is null)
                SettingsStatus.Text = error.Message;
            else
                reportError(error);
            return false;
        }
        finally
        {
            _changingSettings = false;
            _settingsChange = null;
            if (quietDone is not null)
            {
                _quietChange = null;
            }

            done.SetResult();
            UpdateSettingsActions();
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
        var canChange = _settingsReady && !_changingSettings;
        var selected = SavedWorkspaces.SelectedItem as WorkspaceEntry;
        WorkspaceRail.IsEnabled = canChange;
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
