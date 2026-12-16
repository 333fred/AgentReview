using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using CopilotWorkspaces.Core;

namespace CopilotWorkspaces.Desktop;

public sealed partial class ReviewWindow
{
    private readonly WorkspaceCatalogStore _store;
    private readonly SessionCatalog _sessionCatalog;
    private CancellationTokenSource? _sessionLoad;
    private ToggleButton? _pendingZExpander;
    private WorkspaceCatalog _catalog = WorkspaceCatalog.Empty;
    private WorkspaceEntry[] _savedWorkspaces = [];
    private WorkspaceEntry? _activeWorkspace;
    private bool _settingsReady;
    private bool _changingSettings;
    private Task? _quietChange;
    private bool _updatingLists;

    private async Task InitializeWorkspacesAsync(string? checkout)
    {
        UpdateSettingsActions();
        try
        {
            var catalog = await Task.Run(_store.Load);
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
        SettingsButton.IsChecked = visible;
        SettingsPage.IsVisible = visible;
        ReviewPage.IsVisible = !visible;
        UpdateSidebarVisibility();
        if (visible && SavedWorkspaces.SelectedItem is null)
        {
            SavedWorkspaces.SelectedItem = _activeWorkspace ?? _savedWorkspaces.FirstOrDefault();
        }
    }

    private void ToggleSidebar(object? sender, RoutedEventArgs args) => UpdateSidebarVisibility();

    private void UpdateSidebarVisibility() =>
        Sidebar.IsVisible = SidebarSplitter.IsVisible = !SettingsPage.IsVisible && _activeWorkspace is not null && SidebarToggle.IsChecked == true;

    private void SectionToggled(object? sender, RoutedEventArgs args) => UpdateSections();

    /// <summary>Expanded sections share the sidebar height; collapsed ones shrink to their header.</summary>
    private void UpdateSections()
    {
        var anyExpanded = false;
        foreach (var (row, expander, body) in SidebarSections())
        {
            var expanded = expander.IsChecked == true;
            body.IsVisible = expanded;
            Sections.RowDefinitions[row].Height = expanded ? GridLength.Star : GridLength.Auto;
            anyExpanded |= expanded;
        }

        Sections.RowDefinitions[^1].Height = anyExpanded ? new GridLength(0) : GridLength.Star;
    }

    private (int Row, ToggleButton Expander, Panel Body)[] SidebarSections() =>
    [
        (0, IssuesExpander, IssuesBody),
        (1, RequestsExpander, RequestsBody),
        (2, SessionsExpander, SessionsBody),
    ];

    private ToggleButton? SectionExpander(ListBox list) =>
        list == Sessions ? SessionsExpander : list == Requests ? RequestsExpander : list == Issues ? IssuesExpander : null;

    private ListBox SectionList(ToggleButton expander) =>
        expander == SessionsExpander ? Sessions : expander == RequestsExpander ? Requests : Issues;

    private static void FocusList(ListBox list)
    {
        if (list.SelectedIndex < 0 && list.ItemCount > 0)
        {
            list.SelectedIndex = SelectableIndex(list, 0, 1);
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

    private void FocusSidebar()
    {
        SidebarToggle.IsChecked = true;
        UpdateSidebarVisibility();
        var sections = SidebarSections();
        var target = sections.FirstOrDefault(section =>
                section.Expander.IsChecked == true && SectionList(section.Expander).SelectedIndex >= 0)
            .Expander ?? sections.FirstOrDefault(section => section.Expander.IsChecked == true).Expander;
        if (target is null)
        {
            SessionsExpander.Focus(NavigationMethod.Directional);
        }
        else
        {
            FocusList(SectionList(target));
        }
    }

    private async void RefreshSessions(object? sender, RoutedEventArgs args)
    {
        if (_activeWorkspace is not null)
        {
            await LoadSessionsAsync(SessionRoots());
        }
    }

    /// <summary>Lists the sessions that ran in the given checkouts or their worktrees, and the pinned sessions.</summary>
    private async Task LoadSessionsAsync(IReadOnlyList<string> directories)
    {
        var previous = _sessionLoad;
        previous?.Cancel();
        _sessionRoots = directories;
        var pinned = PinnedSessionIds().ToHashSet(StringComparer.Ordinal);
        using var load = new CancellationTokenSource();
        _sessionLoad = load;
        _listedSessions = [];
        Sessions.ItemsSource = null;
        SessionsCount.Text = "–";
        SessionsHint.Text = "Loading sessions...";
        _sessionFailure = null;
        SessionsHint.IsVisible = true;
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

                return (await _sessionCatalog.ListAsync(roots.Keys, load.Token, pinned), roots);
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
            RefreshLinks();
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (_sessionLoad == load)
            {
                SessionsHint.Text = _sessionFailure = $"Couldn't read Copilot sessions: {error.Message}";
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

    private void OnWindowKey(object? sender, KeyEventArgs args)
    {
        if (!ReviewPage.IsVisible || !WorkspacePage.IsVisible)
        {
            return;
        }

        if (args.KeyModifiers == KeyModifiers.Control)
        {
            switch (args.Key)
            {
                case Key.B:
                    SidebarToggle.IsChecked = SidebarToggle.IsChecked != true;
                    UpdateSidebarVisibility();
                    args.Handled = true;
                    return;
                case Key.H:
                    FocusSidebar();
                    args.Handled = true;
                    return;
                case Key.L:
                    if (Prototype.IsVisible)
                    {
                        Prototype.FocusDocument();
                    }
                    else
                    {
                        (_showingChat ? Chat : Diff).Focus();
                    }
                    args.Handled = true;
                    return;
            }
        }

        if (args.Source is ToggleButton expander && SidebarSections().Any(section => section.Expander == expander)
            && args.KeyModifiers == KeyModifiers.None)
        {
            var pendingZ = _pendingZExpander == expander;
            _pendingZExpander = null;
            switch (args.Key)
            {
                case Key.Z:
                    _pendingZExpander = expander;
                    args.Handled = true;
                    break;
                case Key.A when pendingZ:
                    expander.IsChecked = expander.IsChecked != true;
                    UpdateSections();
                    args.Handled = true;
                    break;
                case Key.L or Key.Enter when expander.IsChecked == true:
                    FocusList(SectionList(expander));
                    args.Handled = true;
                    break;
                case Key.J or Key.K:
                    var sections = SidebarSections();
                    var index = Array.FindIndex(sections, section => section.Expander == expander)
                        + (args.Key == Key.J ? 1 : -1);
                    if (index >= 0 && index < sections.Length)
                    {
                        sections[index].Expander.Focus(NavigationMethod.Directional);
                    }

                    args.Handled = true;
                    break;
            }
        }
    }

    private async void ToggleEditorPrototype(object? sender, RoutedEventArgs args)
    {
        UpdateDocumentPane();
        if (Prototype.IsVisible && _activeWorkspace?.Directory is { } directory)
        {
            await Prototype.OpenWorkspaceAsync(directory);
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

        // A checkout already in the catalog keeps its record, which may be local-only if an earlier build added it.
        var (catalog, added) = _catalog.FindRepositoryByPath(repository.LocalPath!) is { } known
            ? (_catalog, known)
            : _catalog.AddRepository(repository);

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
            if (selected.Directory is { } directory)
            {
                _reviewCache.Remove(directory);
            }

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

    /// <summary>
    /// Records the remote a checkout reviews against, so repositories imported from older settings gain the identity
    /// that pull request and issue items are keyed by.
    /// </summary>
    private async Task RecordRepositoryIdentityAsync(ReviewWorkspace review)
    {
        if (_activeWorkspace is not { Repository: { Slug: null, LocalPath: { } local } repository }
            || !WorkspaceStore.PathComparer.Equals(local, RepositoryRecord.NormalizePath(review.Directory))
            || review.Repository.Split('/') is not [var host, var owner, var name]
            || _catalog.FindRepositoryBySlug(review.Repository) is not null)
        {
            return;
        }

        await RunSettingsChangeAsync(async () =>
        {
            var (catalog, _) = _catalog.AddRepository(repository with { Host = host, Owner = owner, Name = name });
            await Task.Run(() => _store.Save(catalog));

            // The user may have switched workspaces during the save, so keep whatever is selected now.
            var shown = _activeWorkspace?.Id;
            var selected = SavedWorkspaces.SelectedItem as WorkspaceEntry;
            SetWorkspaceLists(catalog, shown, selected?.Id, keepName: selected is not null);
            _activeWorkspace = _savedWorkspaces.FirstOrDefault(workspace => workspace.Id == shown);
        }, quiet: true);
    }

    private async Task<bool> RunSettingsChangeAsync(Func<Task> change, bool quiet = false)
    {
        // A quiet change is a background save the user didn't ask for. It leaves the controls enabled, so a change the
        // user starts meanwhile waits for it instead of being dropped.
        while (!quiet && _quietChange is { } running)
        {
            await running;
        }

        if (!_settingsReady || _changingSettings)
        {
            return false;
        }

        _changingSettings = true;
        var quietDone = quiet ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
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
            SettingsStatus.Text = error.Message;
            return false;
        }
        finally
        {
            _changingSettings = false;
            if (quietDone is not null)
            {
                _quietChange = null;
                quietDone.SetResult();
            }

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
        AddCheckoutButton.IsEnabled = NewWorkspaceButton.IsEnabled = canChange;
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
