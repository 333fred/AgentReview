using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CopilotWorkspaces.Core;
using CopilotWorkspaces.Desktop.Editor;

namespace CopilotWorkspaces.Desktop;

public sealed partial class ReviewWindow : Window
{
    private readonly ReviewService _reviews = new();
    private ReviewWorkspace? _workspace;
    private CancellationTokenSource? _load;
    private ListBox? _pendingG;
    private ListBox? _pendingZ;
    private ReviewDocument? _shownDiff;
    private readonly Dictionary<string, ReviewSnapshot> _reviewCache = new(WorkspaceStore.PathComparer);
    private readonly ListRefresh _requestsRefresh = new();
    private readonly ListRefresh _issuesRefresh = new();
    private long _accessOrder;

    public ReviewWindow() : this(null)
    {
    }

    public ReviewWindow(string? checkout)
    {
        InitializeComponent();
        RepositoryName.TextChanged += (_, _) => UpdateRepositoryActions();
        Requests.AddHandler(KeyDownEvent, OnListKey, RoutingStrategies.Tunnel);
        Sessions.AddHandler(KeyDownEvent, OnListKey, RoutingStrategies.Tunnel);
        Issues.AddHandler(KeyDownEvent, OnListKey, RoutingStrategies.Tunnel);
        Diff.StatusChanged += message => Status.Text = message;
        Chat.StatusChanged += message => Status.Text = message;
        Closed += (_, _) =>
        {
            CancelLoad();
            CancelListRefreshes();
            _authFlow?.Cancel();
            _sessionLoad?.Cancel();
            CancelTranscript();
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
                _workspace, Requests.SelectedIndex, _shownDiff, Diff.CursorPosition, ++_accessOrder);
            if (_reviewCache.Count > 4)
            {
                _reviewCache.Remove(_reviewCache.MinBy(entry => entry.Value.AccessOrder).Key);
            }
        }

        CancelLoad();
        SetLoading(false);
        ResetReview();
        CancelTranscript();
        Chat.SetBlocks([]);
        _showingChat = false;
        UpdateDocumentPane();
        _activeWorkspace = target;
        WorkspacePage.IsVisible = target is not null;
        Welcome.IsVisible = target is null;
        UpdateSidebarVisibility();
        if (target is null)
        {
            _sessionLoad?.Cancel();
            return;
        }

        WorkspaceTitle.Text = target.Name;
        RepositoryLabel.Text = target.Directory;
        if (Prototype.IsVisible)
        {
            _ = Prototype.OpenWorkspaceAsync(target.Directory);
        }

        _ = LoadSessionsAsync(target);
        if (_reviewCache.TryGetValue(target.Directory, out var cached))
        {
            DisplayReview(cached.Workspace);
            Requests.SelectedIndex = cached.RequestIndex;
            if (cached.Document is { } document)
            {
                DisplayDiff(document);
                Diff.RestoreCursor(cached.Cursor);
            }
        }
        else
        {
            await LoadCheckoutAsync(target.Directory);
        }
    }

    private async void RefreshRequests(object? sender, RoutedEventArgs args) =>
        await RefreshListAsync(_requestsRefresh, RequestsCount, "pull requests",
            (workspace, token) => _reviews.ListPullRequestsAsync(workspace.Directory, workspace.Repository, token),
            (workspace, items) => workspace with { PullRequests = items }, DisplayRequests);

    private async void RefreshIssues(object? sender, RoutedEventArgs args) =>
        await RefreshListAsync(_issuesRefresh, IssuesCount, "issues",
            (workspace, token) => _reviews.ListIssuesAsync(workspace.Directory, workspace.Repository, token),
            (workspace, items) => workspace with { Issues = items }, DisplayIssues);

    /// <summary>Refreshes one sidebar list in the background, leaving the current items visible until it finishes.</summary>
    private async Task RefreshListAsync<T>(ListRefresh refresh, TextBlock count, string noun,
        Func<ReviewWorkspace, CancellationToken, Task<T>> fetch,
        Func<ReviewWorkspace, T, ReviewWorkspace> update, Action<ReviewWorkspace> display)
    {
        if (_workspace is not { } workspace)
        {
            if (_activeWorkspace is { } active)
            {
                await LoadCheckoutAsync(active.Directory);
            }

            return;
        }

        refresh.Load?.Cancel();
        using var load = new CancellationTokenSource();
        refresh.Load = load;
        var shownCount = count.Text;
        count.Text = "…";
        try
        {
            var items = await Task.Run(() => fetch(workspace, load.Token), load.Token);
            if (refresh.Load == load && _workspace is { } current
                && WorkspaceStore.PathComparer.Equals(current.Directory, workspace.Directory))
            {
                _workspace = update(current, items);
                display(_workspace);
                UpdateReviewStatus();
                ClearAuthExpired(current.Repository);
            }
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is CommandException or IOException or JsonException or UnauthorizedAccessException)
        {
            if (refresh.Load == load)
            {
                count.Text = shownCount;
                Status.Text = error is GitHubAuthException
                    ? $"Couldn't refresh {noun}: GitHub sign-in expired."
                    : $"Couldn't refresh {noun}: {OneLine(error.Message)}";
                if (error is GitHubAuthException auth)
                {
                    ShowAuthExpired(auth.Host);
                }
            }
        }
        finally
        {
            if (refresh.Load == load)
            {
                refresh.Load = null;
            }
        }
    }

    private void CancelListRefreshes()
    {
        _requestsRefresh.Load?.Cancel();
        _issuesRefresh.Load?.Cancel();
    }

    private void ResetReview()
    {
        CancelListRefreshes();
        _workspace = null;
        Requests.ItemsSource = null;
        Issues.ItemsSource = null;
        RequestsCount.Text = "–";
        IssuesCount.Text = "–";
        RequestsHint.Text = "Loading pull requests...";
        IssuesHint.Text = "Loading issues...";
        RequestsHint.IsVisible = true;
        IssuesHint.IsVisible = true;
        RemoteBadge.Text = "";
        _shownDiff = null;
        Diff.SetBlocks([]);
        DiffTitle.Text = "Diff";
        DiffHint.Text = "Open a pull request or Copilot session from the sidebar.";
        DiffHint.IsVisible = true;
    }

    private Task LoadCheckoutAsync(string directory)
    {
        ResetReview();
        return LoadAsync("Loading pull requests and issues...", token => _reviews.OpenAsync(directory, token),
            DisplayReview, () =>
            {
                RequestsHint.Text = "Couldn't load pull requests.";
                IssuesHint.Text = "Couldn't load issues.";
            });
    }

    private void DisplayReview(ReviewWorkspace workspace)
    {
        _workspace = workspace;
        DisplayRequests(workspace);
        DisplayIssues(workspace);
        RepositoryLabel.Text = workspace.Repository;
        RemoteBadge.Text = workspace.Remote.ToUpperInvariant();
        UpdateReviewStatus();
        ClearAuthExpired(workspace.Repository);
    }

    private void DisplayRequests(ReviewWorkspace workspace)
    {
        var selected = (Requests.SelectedItem as PullRequest)?.Number;
        Requests.ItemsSource = workspace.PullRequests;
        Requests.SelectedItem = workspace.PullRequests.FirstOrDefault(request => request.Number == selected);
        RequestsCount.Text = CountText(workspace.PullRequests.Count);
        RequestsHint.Text = "No open pull requests.";
        RequestsHint.IsVisible = workspace.PullRequests.Count == 0;
    }

    private void DisplayIssues(ReviewWorkspace workspace)
    {
        var selected = (Issues.SelectedItem as Issue)?.Number;
        Issues.ItemsSource = workspace.Issues;
        Issues.SelectedItem = workspace.Issues.FirstOrDefault(issue => issue.Number == selected);
        IssuesCount.Text = CountText(workspace.Issues.Count);
        IssuesHint.Text = "No open issues.";
        IssuesHint.IsVisible = workspace.Issues.Count == 0;
    }

    private void UpdateReviewStatus()
    {
        if (_workspace is { } workspace)
        {
            Status.Text = $"{workspace.PullRequests.Count} open pull requests · {workspace.Issues.Count} open issues";
        }
    }

    private static string OneLine(string message) => message.ReplaceLineEndings(" ");

    // The list commands are capped at 100 items.
    private static string CountText(int count) =>
        count >= 100 ? "100+" : count.ToString(CultureInfo.CurrentCulture);

    private async void RequestTapped(object? sender, TappedEventArgs args)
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
        _shownDiff = null;
        DiffTitle.Text = title;
        DiffHint.Text = "Loading diff...";
        DiffHint.IsVisible = true;
        Diff.SetBlocks([]);
        ShowDocument(chat: false);
        Diff.Focus();
        await LoadAsync($"Loading diff for #{request.Number}...", async token =>
        {
            var rows = await _reviews.LoadDiffAsync(workspace, request.Number, token);
            return new ReviewDocument(title, DocumentComposition.Review(rows, token), rows.Count);
        }, DisplayDiff, () => DiffHint.Text = "Couldn't load the diff.");
    }

    private void DisplayDiff(ReviewDocument document)
    {
        _shownDiff = document;
        DiffTitle.Text = document.Title;
        Diff.SetBlocks(document.Blocks);
        DiffHint.IsVisible = document.RowCount == 0;
        DiffHint.Text = "This pull request has no diff.";
        Status.Text = document.RowCount == 0 ? "This pull request has no diff." : $"{document.RowCount:N0} diff lines.";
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
                Status.Text = error is GitHubAuthException ? "GitHub sign-in expired." : OneLine(error.Message);
                onFailure?.Invoke();
                if (error is GitHubAuthException auth)
                {
                    ShowAuthExpired(auth.Host);
                }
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
        var pendingZ = _pendingZ == list;
        _pendingG = null;
        _pendingZ = null;
        if (list == Requests && args.Key == Key.Enter && args.KeyModifiers == KeyModifiers.None)
        {
            args.Handled = true;
            await OpenSelectedDiffAsync();
            return;
        }

        if (list == Sessions && args.Key == Key.Enter && args.KeyModifiers == KeyModifiers.None)
        {
            args.Handled = true;
            await OpenSelectedSessionAsync();
            return;
        }

        if (args.Key == Key.Z && args.KeyModifiers == KeyModifiers.None && SectionExpander(list) is not null)
        {
            _pendingZ = list;
            args.Handled = true;
            return;
        }

        if (pendingZ && args.Key == Key.A && args.KeyModifiers == KeyModifiers.None
            && SectionExpander(list) is { } expander)
        {
            expander.IsChecked = false;
            UpdateSections();
            expander.Focus();
            args.Handled = true;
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

    private sealed record ReviewDocument(string Title, IReadOnlyList<SurfaceBlock> Blocks, int RowCount);

    private sealed record ReviewSnapshot(ReviewWorkspace Workspace, int RequestIndex, ReviewDocument? Document,
        (int Block, int Row) Cursor, long AccessOrder);

    private sealed class ListRefresh
    {
        public CancellationTokenSource? Load { get; set; }
    }
}
