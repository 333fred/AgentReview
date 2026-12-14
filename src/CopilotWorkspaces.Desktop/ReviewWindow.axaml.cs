using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CopilotWorkspaces.Core;

namespace CopilotWorkspaces.Desktop;

public sealed partial class ReviewWindow : Window
{
    private readonly ReviewService _reviews = new();
    private ReviewWorkspace? _workspace;
    private CancellationTokenSource? _load;
    private ListBox? _pendingG;
    private IReadOnlyList<DiffRow>? _diffRows;
    private string? _shownDiffTitle;
    private readonly Dictionary<string, ReviewSnapshot> _reviewCache = new(WorkspaceStore.PathComparer);
    private long _accessOrder;

    public ReviewWindow() : this(null)
    {
    }

    public ReviewWindow(string? checkout)
    {
        InitializeComponent();
        RepositoryName.TextChanged += (_, _) => UpdateRepositoryActions();
        Requests.AddHandler(KeyDownEvent, OnListKey, RoutingStrategies.Tunnel);
        Diff.AddHandler(KeyDownEvent, OnListKey, RoutingStrategies.Tunnel);
        Sessions.AddHandler(KeyDownEvent, OnListKey, RoutingStrategies.Tunnel);
        Closed += (_, _) =>
        {
            CancelLoad();
            _sessionLoad?.Cancel();
        };
        Opened += async (_, _) => await InitializeWorkspacesAsync(checkout);
        AddHandler(KeyDownEvent, OnWindowKey, RoutingStrategies.Tunnel);
    }

    private async Task SwitchWorkspaceAsync(SavedWorkspace? target)
    {
        if (target is not null && WorkspaceStore.PathComparer.Equals(_activeWorkspace?.Directory, target.Directory))
        {
            _activeWorkspace = target;
            WorkspaceTitle.Text = target.Name;
            return;
        }

        if (_workspace is not null && _activeWorkspace is { } current &&
            _savedWorkspaces.Any(workspace => WorkspaceStore.PathComparer.Equals(workspace.Directory, current.Directory)))
        {
            _reviewCache[current.Directory] = new(
                _workspace, Requests.SelectedIndex, _shownDiffTitle, _diffRows, Diff.SelectedIndex, ++_accessOrder);
            if (_reviewCache.Count > 4)
            {
                _reviewCache.Remove(_reviewCache.MinBy(entry => entry.Value.AccessOrder).Key);
            }
        }

        CancelLoad();
        SetLoading(false);
        ResetReview();
        _activeWorkspace = target;
        WorkspacePage.IsVisible = target is not null;
        Welcome.IsVisible = target is null;
        if (target is null)
        {
            _sessionLoad?.Cancel();
            return;
        }

        WorkspaceTitle.Text = target.Name;
        RepositoryLabel.Text = target.Directory;
        _ = LoadSessionsAsync(target);
        if (_reviewCache.TryGetValue(target.Directory, out var cached))
        {
            DisplayReview(cached.Workspace);
            Requests.SelectedIndex = cached.RequestIndex;
            if (cached.Rows is { } rows && cached.DiffTitle is { } title)
            {
                DisplayDiff(title, rows);
                Diff.SelectedIndex = cached.DiffIndex;
                if (cached.DiffIndex >= 0)
                {
                    Diff.ScrollIntoView(cached.DiffIndex);
                }
            }
        }
        else
        {
            await LoadCheckoutAsync(target.Directory);
        }
    }

    private async void RefreshReviews(object? sender, RoutedEventArgs args)
    {
        if (_activeWorkspace is { } active)
        {
            _reviewCache.Remove(active.Directory);
            await LoadCheckoutAsync(active.Directory);
        }
    }

    private void ResetReview()
    {
        _workspace = null;
        Requests.ItemsSource = null;
        OpenDiffButton.IsEnabled = false;
        _diffRows = null;
        _shownDiffTitle = null;
        Diff.ItemsSource = null;
        DiffTitle.Text = "Diff";
        DiffHint.Text = "Select a pull request and open its diff.";
        DiffHint.IsVisible = true;
    }

    private Task LoadCheckoutAsync(string directory)
    {
        ResetReview();
        return LoadAsync("Loading pull requests...", token => _reviews.OpenAsync(directory, token), DisplayReview);
    }

    private void DisplayReview(ReviewWorkspace workspace)
    {
        _workspace = workspace;
        Requests.ItemsSource = workspace.PullRequests;
        RepositoryLabel.Text = $"{workspace.Repository} ({workspace.Remote})";
        Status.Text = workspace.PullRequests.Count switch
        {
            0 => "No open pull requests.",
            1 => "1 open pull request.",
            100 => "Showing the 100 most recent open pull requests.",
            var count => $"{count} open pull requests."
        };
    }

    private void RequestSelectionChanged(object? sender, SelectionChangedEventArgs args) =>
        OpenDiffButton.IsEnabled = _workspace is not null && Requests.SelectedItem is PullRequest;

    private async void OpenDiff(object? sender, RoutedEventArgs args) => await OpenSelectedDiffAsync();

    private async void RequestDoubleTapped(object? sender, TappedEventArgs args)
    {
        if (args.Source is Avalonia.Visual visual
            && visual.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not null)
        {
            await OpenSelectedDiffAsync();
        }
    }

    private async Task OpenSelectedDiffAsync()
    {
        if (_workspace is not { } workspace || Requests.SelectedItem is not PullRequest request)
        {
            return;
        }

        var title = $"#{request.Number} {request.Title}";
        _diffRows = null;
        _shownDiffTitle = null;
        DiffTitle.Text = title;
        DiffHint.Text = "Loading diff...";
        DiffHint.IsVisible = true;
        Diff.ItemsSource = null;
        Diff.Focus();
        await LoadAsync($"Loading diff for #{request.Number}...",
            token => _reviews.LoadDiffAsync(workspace, request.Number, token),
            rows => DisplayDiff(title, rows),
            () => DiffHint.Text = "Couldn't load the diff.");
    }

    private void DisplayDiff(string title, IReadOnlyList<DiffRow> rows)
    {
        _shownDiffTitle = title;
        _diffRows = rows;
        DiffTitle.Text = title;
        Diff.ItemsSource = rows;
        DiffHint.IsVisible = rows.Count == 0;
        DiffHint.Text = "This pull request has no diff.";
        if (rows.Count > 0)
        {
            Diff.SelectedIndex = 0;
        }

        Status.Text = rows.Count == 0 ? "This pull request has no diff." : $"{rows.Count:N0} diff lines.";
    }

    private async Task LoadAsync<T>(string message, Func<CancellationToken, Task<T>> work, Action<T> display,
        Action? onFailure = null)
    {
        CancelLoad();
        using var load = new CancellationTokenSource();
        _load = load;
        Status.Text = message;
        SetLoading(true);
        try
        {
            var result = await Task.Run(() => work(load.Token), load.Token);
            if (_load == load)
            {
                display(result);
            }
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is CommandException or IOException or JsonException or UnauthorizedAccessException)
        {
            if (_load == load)
            {
                Status.Text = error.Message;
                onFailure?.Invoke();
            }
        }
        finally
        {
            if (_load == load)
            {
                _load = null;
                SetLoading(false);
            }
        }
    }

    private void SetLoading(bool loading)
    {
        Loading.Opacity = loading ? 1 : 0;
        Loading.IsIndeterminate = loading;
    }

    private void CancelLoad()
    {
        var previous = _load;
        _load = null;
        previous?.Cancel();
    }

    private async void OnListKey(object? sender, KeyEventArgs args)
    {
        if (sender is not ListBox list)
        {
            return;
        }

        var pendingG = _pendingG == list;
        _pendingG = null;
        if (list == Requests && args.Key == Key.Enter && args.KeyModifiers == KeyModifiers.None)
        {
            args.Handled = true;
            await OpenSelectedDiffAsync();
            return;
        }

        var last = list.ItemCount - 1;
        if (last < 0)
        {
            return;
        }

        int index;
        switch (args.Key, args.KeyModifiers)
        {
            case (Key.J, KeyModifiers.None):
                index = Math.Min(last, list.SelectedIndex + 1);
                break;
            case (Key.K, KeyModifiers.None):
                index = Math.Max(0, list.SelectedIndex - 1);
                break;
            case (Key.G, KeyModifiers.Shift):
                index = last;
                break;
            case (Key.G, KeyModifiers.None) when pendingG:
                index = 0;
                break;
            case (Key.G, KeyModifiers.None):
                _pendingG = list;
                args.Handled = true;
                return;
            default:
                return;
        }

        list.SelectedIndex = index;
        list.ScrollIntoView(index);
        args.Handled = true;
    }

    private sealed record ReviewSnapshot(ReviewWorkspace Workspace, int RequestIndex, string? DiffTitle,
        IReadOnlyList<DiffRow>? Rows, int DiffIndex, long AccessOrder);
}
