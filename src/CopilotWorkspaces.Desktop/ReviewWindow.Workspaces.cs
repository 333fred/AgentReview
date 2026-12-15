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
    private readonly WorkspaceStore _store = WorkspaceStore.CreateDefault();
    private readonly SessionCatalog _sessionCatalog = SessionCatalog.CreateDefault();
    private CancellationTokenSource? _sessionLoad;
    private ToggleButton? _pendingZExpander;
    private SavedWorkspace[] _savedWorkspaces = [];
    private SavedWorkspace? _activeWorkspace;
    private bool _settingsReady;
    private bool _changingSettings;
    private bool _updatingLists;

    private async Task InitializeWorkspacesAsync(string? checkout)
    {
        UpdateRepositoryActions();
        try
        {
            var workspaces = await Task.Run(_store.LoadAsync);
            _settingsReady = true;
            SetWorkspaceLists(workspaces, workspaces.FirstOrDefault(), workspaces.FirstOrDefault());
            WelcomeMessage.Text = "Add a local Git checkout in Settings to start reviewing pull requests.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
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

        await SwitchWorkspaceAsync(WorkspaceRail.SelectedItem as SavedWorkspace);
    }

    private void SetWorkspaceLists(SavedWorkspace[] workspaces, SavedWorkspace? active, SavedWorkspace? selected)
    {
        _savedWorkspaces = workspaces;
        _updatingLists = true;
        try
        {
            WorkspaceRail.ItemsSource = workspaces;
            WorkspaceRail.SelectedItem = active;
            SavedRepositories.ItemsSource = workspaces;
            SavedRepositories.SelectedItem = selected;
            SavedRepositoriesHint.IsVisible = workspaces.Length == 0;
        }
        finally
        {
            _updatingLists = false;
        }

        UpdateNameField();
    }

    private async void WorkspaceSelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (!_updatingLists && WorkspaceRail.SelectedItem is SavedWorkspace target)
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
        SettingsButton.IsChecked = visible;
        SettingsPage.IsVisible = visible;
        ReviewPage.IsVisible = !visible;
        UpdateSidebarVisibility();
        if (visible && SavedRepositories.SelectedItem is null)
        {
            SavedRepositories.SelectedItem = _activeWorkspace ?? _savedWorkspaces.FirstOrDefault();
        }
    }

    private void ToggleSidebar(object? sender, RoutedEventArgs args) => UpdateSidebarVisibility();

    private void UpdateSidebarVisibility() =>
        Sidebar.IsVisible = !SettingsPage.IsVisible && _activeWorkspace is not null && SidebarToggle.IsChecked == true;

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
        if (_activeWorkspace is { } active)
        {
            await LoadSessionsAsync(active);
        }
    }

    private async Task LoadSessionsAsync(SavedWorkspace workspace)
    {
        var previous = _sessionLoad;
        previous?.Cancel();
        using var load = new CancellationTokenSource();
        _sessionLoad = load;
        Sessions.ItemsSource = null;
        SessionsCount.Text = "–";
        SessionsHint.Text = "Loading sessions...";
        SessionsHint.IsVisible = true;
        try
        {
            var sessions = await Task.Run(async () =>
            {
                IReadOnlyCollection<string> roots;
                try
                {
                    roots = [workspace.Directory, .. await _reviews.ListWorktreesAsync(workspace.Directory, load.Token)];
                }
                catch (CommandException)
                {
                    roots = [workspace.Directory];
                }

                return await _sessionCatalog.ListAsync(roots, load.Token);
            }, load.Token);
            if (_sessionLoad != load)
            {
                return;
            }

            Sessions.ItemsSource = sessions;
            SessionsCount.Text = sessions.Count.ToString(System.Globalization.CultureInfo.CurrentCulture);
            SessionsHint.Text = "No Copilot sessions have run in this workspace yet.";
            SessionsHint.IsVisible = sessions.Count == 0;
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (_sessionLoad == load)
            {
                SessionsHint.Text = $"Couldn't read Copilot sessions: {error.Message}";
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
                        FocusList(Diff);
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
        Prototype.IsVisible = PrototypeToggle.IsChecked == true;
        if (Prototype.IsVisible && _activeWorkspace is { } workspace)
        {
            await Prototype.OpenWorkspaceAsync(workspace.Directory);
        }
    }

    private async void AddRepository(object? sender, RoutedEventArgs args)
    {
        if (await RunSettingsChangeAsync(async () =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new() { Title = "Add a Git repository" });
            if (folders.Count == 0)
            {
                return;
            }

            var path = folders[0].TryGetLocalPath()
                ?? throw new CommandException("Select a checkout on the local filesystem.");
            await AddCheckoutAsync(path);
        }))
        {
            await SwitchWorkspaceAsync(WorkspaceRail.SelectedItem as SavedWorkspace);
        }
    }

    private async Task AddCheckoutAsync(string path)
    {
        var root = await Task.Run(() => _reviews.FindCheckoutAsync(path, CancellationToken.None));
        if (_savedWorkspaces.FirstOrDefault(workspace => WorkspaceStore.PathComparer.Equals(workspace.Directory, root))
            is { } existing)
        {
            SetWorkspaceLists(_savedWorkspaces, existing, existing);
            SettingsStatus.Text = $"{existing.Name} is already saved.";
            return;
        }

        var folder = Path.GetFileName(root);
        var workspace = new SavedWorkspace(root, string.IsNullOrWhiteSpace(folder) ? root : folder);
        await SaveWorkspacesAsync([.. _savedWorkspaces, workspace], workspace, workspace);
        SettingsStatus.Text = $"Added {workspace.Name}.";
    }

    private async void RenameRepository(object? sender, RoutedEventArgs args)
    {
        if (SavedRepositories.SelectedItem is not SavedWorkspace selected
            || RepositoryName.Text?.Trim() is not { Length: > 0 } name || name == selected.Name)
        {
            return;
        }

        var renamed = selected with { Name = name };
        if (await RunSettingsChangeAsync(async () =>
        {
            var workspaces = _savedWorkspaces.Select(workspace => workspace == selected ? renamed : workspace).ToArray();
            await SaveWorkspacesAsync(workspaces, _activeWorkspace == selected ? renamed : _activeWorkspace, renamed);
            SettingsStatus.Text = $"Renamed workspace to {name}.";
        }))
        {
            await SwitchWorkspaceAsync(WorkspaceRail.SelectedItem as SavedWorkspace);
        }
    }

    private async void RemoveRepository(object? sender, RoutedEventArgs args)
    {
        if (SavedRepositories.SelectedItem is not SavedWorkspace selected)
        {
            return;
        }

        if (await RunSettingsChangeAsync(async () =>
        {
            var workspaces = _savedWorkspaces.Where(workspace => workspace != selected).ToArray();
            var next = _activeWorkspace == selected ? workspaces.FirstOrDefault() : _activeWorkspace;
            await SaveWorkspacesAsync(workspaces, next, next);
            _reviewCache.Remove(selected.Directory);
            SettingsStatus.Text = $"Removed {selected.Name} from the app. Its checkout was not changed.";
        }))
        {
            await SwitchWorkspaceAsync(WorkspaceRail.SelectedItem as SavedWorkspace);
        }
    }

    private async Task SaveWorkspacesAsync(SavedWorkspace[] workspaces, SavedWorkspace? active, SavedWorkspace? selected)
    {
        await Task.Run(() => _store.SaveAsync(workspaces));
        SetWorkspaceLists(workspaces, active, selected);
    }

    private async Task<bool> RunSettingsChangeAsync(Func<Task> change)
    {
        if (!_settingsReady || _changingSettings)
        {
            return false;
        }

        _changingSettings = true;
        UpdateRepositoryActions();
        try
        {
            await change();
            return true;
        }
        catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            SettingsStatus.Text = error.Message;
            return false;
        }
        finally
        {
            _changingSettings = false;
            UpdateRepositoryActions();
        }
    }

    private void SavedRepositorySelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (!_updatingLists)
        {
            UpdateNameField();
        }
    }

    private void UpdateNameField()
    {
        RepositoryName.Text = (SavedRepositories.SelectedItem as SavedWorkspace)?.Name;
        UpdateRepositoryActions();
    }

    private void UpdateRepositoryActions()
    {
        var canChange = _settingsReady && !_changingSettings;
        var selected = SavedRepositories.SelectedItem as SavedWorkspace;
        WorkspaceRail.IsEnabled = canChange;
        AddRepositoryButton.IsEnabled = canChange;
        RemoveRepositoryButton.IsEnabled = canChange && selected is not null;
        RepositoryName.IsEnabled = RemoveRepositoryButton.IsEnabled;
        RenameRepositoryButton.IsEnabled = RepositoryName.IsEnabled
            && RepositoryName.Text?.Trim() is { Length: > 0 } name && name != selected?.Name;
    }
}
