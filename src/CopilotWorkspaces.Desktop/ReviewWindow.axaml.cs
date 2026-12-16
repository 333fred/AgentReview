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
    private readonly ReviewService _reviews;
    private ReviewWorkspace? _workspace;
    private CancellationTokenSource? _load;
    private ListBox? _pendingG;
    private ListBox? _pendingZ;
    private ReviewDocument? _shownReview;
    private readonly Dictionary<string, ReviewSnapshot> _reviewCache = new(WorkspaceStore.PathComparer);
    private readonly ListRefresh _requestsRefresh = new();
    private readonly ListRefresh _issuesRefresh = new();
    private long _accessOrder;
    private bool _showDiffHint = true;

    public ReviewWindow() : this(null)
    {
    }

    public ReviewWindow(string? checkout)
        : this(checkout, new ReviewService(), WorkspaceCatalogStore.CreateDefault(), ReviewStateStore.CreateDefault())
    {
    }

    internal ReviewWindow(string? checkout, ReviewService reviews, WorkspaceCatalogStore store,
        ReviewStateStore? reviewState = null)
    {
        _reviews = reviews;
        _store = store;
        _reviewState = reviewState ?? new ReviewStateStore(Path.ChangeExtension(store.FilePath, ".review-state.db"));
        InitializeComponent();
        WorkspaceName.TextChanged += (_, _) => UpdateSettingsActions();
        Requests.AddHandler(KeyDownEvent, OnListKey, RoutingStrategies.Tunnel);
        Sessions.AddHandler(KeyDownEvent, OnListKey, RoutingStrategies.Tunnel);
        Issues.AddHandler(KeyDownEvent, OnListKey, RoutingStrategies.Tunnel);
        ReviewFiles.AddHandler(KeyDownEvent, OnListKey, RoutingStrategies.Tunnel);
        foreach (var list in (ListBox[])[Requests, Issues, Sessions, RepositoryList])
        {
            list.AddHandler(ContextRequestedEvent, PrepareItemMenu, RoutingStrategies.Tunnel | RoutingStrategies.Bubble,
                handledEventsToo: true);
        }
        foreach (var list in (ListBox[])[Requests, Issues])
        {
            list.ContainerPrepared += (_, args) => args.Container.IsEnabled = list.Items[args.Index] is not RepositoryHeading;
        }

        foreach (var list in (ListBox[])[Requests, Issues, Sessions, WorkspaceRail])
        {
            RegisterItemDrag(list);
        }

        Deactivated += (_, _) => EndItemDrag();

        Diff.StatusChanged += message => Status.Text = message;
        Chat.StatusChanged += message => Status.Text = message;
        UpdatePullRequestView();
        Closed += (_, _) =>
        {
            CancelLoad();
            CancelListRefreshes();
            _authFlow?.Cancel();
            _sessionLoad?.Cancel();
            CancelTranscript();
            _ = Task.Run(_store.Dispose);

            // Viewed markers are saved in the background; give pending writes a moment to land.
            _reviewStateWrites.Wait(TimeSpan.FromSeconds(2));
            _ = Task.Run(_reviewState.Dispose);
        };
        Opened += async (_, _) => await InitializeWorkspacesAsync(checkout);
        AddHandler(KeyDownEvent, OnWindowKey, RoutingStrategies.Tunnel);
    }

    private async Task SwitchWorkspaceAsync(WorkspaceEntry? target)
    {
        if (target is not null && _activeWorkspace is { } shown && shown.Id == target.Id
            && shown.Repository?.Id == target.Repository?.Id
            && WorkspaceStore.PathComparer.Equals(shown.Directory, target.Directory))
        {
            _activeWorkspace = target;
            WorkspaceTitle.Text = target.Name;
            if (target.Directory is null)
            {
                RepositoryLabel.Text = target.Detail;
            }

            // The workspace's other repositories may have changed.
            RefreshShownItems();
            return;
        }

        if (_workspace is not null && _activeWorkspace is { Directory: { } currentDirectory } &&
            _savedWorkspaces.Any(workspace => WorkspaceStore.PathComparer.Equals(workspace.Directory, currentDirectory)))
        {
            _reviewCache[currentDirectory] = new(
                _workspace, Requests.SelectedItem is PullRequest selected && ReviewFor(selected.Repository) == _workspace
                    ? selected.Number : null,
                _shownReview is { Diff: not null } review ? review : null,
                Diff.CursorPosition, ++_accessOrder);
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
        _shownSession = null;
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
        RepositoryLabel.Text = target.Detail;
        if (target.Directory is not { } directory)
        {
            if (target.Repository?.Slug is null)
            {
                _sessionLoad?.Cancel();
                ShowWithoutCheckout();
                return;
            }

            _ = LoadSessionsAsync(SessionRoots());
            await LoadPrimaryAsync(target);
            return;
        }

        if (Prototype.IsVisible)
        {
            _ = Prototype.OpenWorkspaceAsync(directory);
        }

        _ = LoadSessionsAsync(SessionRoots());
        if (_reviewCache.TryGetValue(directory, out var cached))
        {
            DisplayReview(cached.Workspace);
            Requests.SelectedItem = Requests.Items.OfType<PullRequest>().FirstOrDefault(request =>
                request.Number == cached.RequestNumber && ReviewFor(request.Repository) == cached.Workspace);
            if (cached.Document is { } document)
            {
                DisplayPullRequest(document);
                Diff.RestoreCursor(cached.Cursor);
                if (document.Current.Loaded && (!document.Current.Expanded || !document.Highlighted))
                {
                    await LoadAsync("Highlighting diff...", _ => Task.FromResult(document), _ => { },
                        afterDisplay: (document, token) => FinishFileSetAsync(document, document.Current, token));
                }
                else if (!document.Current.Loaded && document.Diff is not null)
                {
                    await SelectIterationsAsync(document);
                }
            }
        }
        else
        {
            await LoadPrimaryAsync(target);
        }
    }

    /// <summary>Shows a workspace that has no repository with a checkout or remote, which has nothing to list.</summary>
    private void ShowWithoutCheckout()
    {
        var hint = _activeWorkspace?.Repository is null
            ? "This workspace is empty. Add a repository from Settings, or add items from another workspace's sidebar."
            : "Locate this workspace's repository in Settings to list its items.";
        RemoteBadge.Text = "";
        RequestsHint.Text = IssuesHint.Text = SessionsHint.Text = hint;
        _listedSessions = [];
        Sessions.ItemsSource = null;
        SessionsCount.Text = "–";
        SessionsHint.IsVisible = true;
    }

    private async void RefreshRequests(object? sender, RoutedEventArgs args)
    {
        ForgetPinnedDetails(WorkspaceItemKind.PullRequest);
        RefreshOtherRepositories();
        await RefreshListAsync(_requestsRefresh, RequestsCount, "pull requests",
            (workspace, token) => _reviews.ListPullRequestsAsync(workspace.Directory, workspace.Repository, token),
            (workspace, items) => workspace with { PullRequests = items }, DisplayRequests);
    }

    private async void RefreshIssues(object? sender, RoutedEventArgs args)
    {
        ForgetPinnedDetails(WorkspaceItemKind.Issue);
        RefreshOtherRepositories();
        await RefreshListAsync(_issuesRefresh, IssuesCount, "issues",
            (workspace, token) => _reviews.ListIssuesAsync(workspace.Directory, workspace.Repository, token),
            (workspace, items) => workspace with { Issues = items }, DisplayIssues);
    }

    /// <summary>Lists the other repositories again. Their current items stay visible until the new lists arrive.</summary>
    private void RefreshOtherRepositories()
    {
        foreach (var id in _otherSources.Keys.Where(id => !_otherLoading.Contains(id)).ToArray())
        {
            if (_catalog.FindRepository(id) is { } repository && _otherLoading.Add(id))
            {
                _ = LoadOtherRepositoryAsync(repository, (_otherLoad ??= new()).Token);
            }
        }

        LoadOtherRepositories();
    }

    /// <summary>Refreshes one sidebar list in the background, leaving the current items visible until it finishes.</summary>
    private async Task RefreshListAsync<T>(ListRefresh refresh, TextBlock count, string noun,
        Func<ReviewWorkspace, CancellationToken, Task<T>> fetch,
        Func<ReviewWorkspace, T, ReviewWorkspace> update, Action<ReviewWorkspace> display)
    {
        if (_workspace is not { } workspace)
        {
            if (_activeWorkspace is { } shown)
            {
                await LoadPrimaryAsync(shown);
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
                && WorkspaceStore.PathComparer.Equals(current.Directory, workspace.Directory)
                && string.Equals(current.Repository, workspace.Repository, StringComparison.OrdinalIgnoreCase))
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
        ResetOtherRepositories();
        _primaryFailure = null;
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
        ClearPullRequest();
        UpdateHeaderControls();
        Diff.SetBlocks([]);
        DiffTitle.Text = "Diff";
        DiffHint.Text = "Open a pull request or Copilot session from the sidebar.";
        DiffHint.IsVisible = true;
    }

    /// <summary>Lists the repository a workspace opens, from its checkout or, without one, from GitHub.</summary>
    private Task LoadPrimaryAsync(WorkspaceEntry target)
    {
        ResetReview();
        var directory = target.Directory;
        var slug = target.Repository?.Slug;
        if (directory is null && slug is null)
        {
            ShowWithoutCheckout();
            return Task.CompletedTask;
        }

        return LoadAsync("Loading pull requests and issues...",
            token => directory is not null ? _reviews.OpenAsync(directory, token) : _reviews.OpenRemoteAsync(slug!, token),
            DisplayReview, () =>
            {
                _primaryFailure = Status.Text;
                RequestsHint.Text = "Couldn't load pull requests.";
                IssuesHint.Text = "Couldn't load issues.";
                LoadOtherRepositories();
            });
    }

    private void DisplayReview(ReviewWorkspace workspace)
    {
        _workspace = workspace;
        DisplayRequests(workspace);
        DisplayIssues(workspace);
        RepositoryLabel.Text = OtherRepositories() is { Length: > 0 } others
            ? $"{workspace.Repository} and {others.Length} more"
            : workspace.HasCheckout ? workspace.Repository : $"{workspace.Repository} · no local checkout";
        RemoteBadge.Text = workspace.HasCheckout ? workspace.Remote.ToUpperInvariant() : "GITHUB";
        UpdateReviewStatus();
        ClearAuthExpired(workspace.Repository);
        LoadOtherRepositories();
        _ = RecordRepositoryIdentityAsync(workspace);
    }

    private void DisplayRequests(ReviewWorkspace? workspace)
    {
        var selected = Requests.SelectedItem as PullRequest;
        var focused = Requests.IsKeyboardFocusWithin;
        var rows = ComposeSections(workspace, ComposeRequests);
        var count = rows.Count(row => row is PullRequest);
        Requests.ItemsSource = rows;
        Requests.SelectedItem = rows.OfType<PullRequest>().FirstOrDefault(request =>
            request.Number == selected?.Number && request.Repository == selected.Repository);
        if (focused)
        {
            RestoreFocus(Requests);
        }
        RequestsCount.Text = CountText(count);
        if (workspace is not null)
        {
            RequestsHint.Text = "No open pull requests.";
        }

        RequestsHint.IsVisible = rows.Count == 0;
    }

    private void DisplayIssues(ReviewWorkspace? workspace)
    {
        var selected = Issues.SelectedItem as Issue;
        var focused = Issues.IsKeyboardFocusWithin;
        var rows = ComposeSections(workspace, ComposeIssues);
        var count = rows.Count(row => row is Issue);
        Issues.ItemsSource = rows;
        Issues.SelectedItem = rows.OfType<Issue>().FirstOrDefault(issue =>
            issue.Number == selected?.Number && issue.Repository == selected.Repository);
        if (focused)
        {
            RestoreFocus(Issues);
        }
        IssuesCount.Text = CountText(count);
        if (workspace is not null)
        {
            IssuesHint.Text = "No open issues.";
        }

        IssuesHint.IsVisible = rows.Count == 0;
    }

    private void UpdateReviewStatus()
    {
        if (_workspace is { } workspace)
        {
            var reviews = _otherReviews.Values.Prepend(workspace).ToArray();
            Status.Text = $"{reviews.Sum(review => review.PullRequests.Count)} open pull requests · "
                + $"{reviews.Sum(review => review.Issues.Count)} open issues"
                + (reviews.Length > 1 ? $" in {reviews.Length} repositories" : "");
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

    private Task OpenSelectedDiffAsync() =>
        Requests.SelectedItem is PullRequest request && ReviewFor(request.Repository) is { } workspace
            ? OpenPullRequestAsync(workspace, request)
            : Task.CompletedTask;

    internal async Task OpenPullRequestAsync(ReviewWorkspace workspace, PullRequest request)
    {
        var title = $"#{request.Number} {request.Title}";
        ClearPullRequest();
        UpdateHeaderControls();
        DiffTitle.Text = title;
        DiffHint.Text = "Loading pull request...";
        DiffHint.IsVisible = true;
        Diff.SetBlocks([]);
        ShowDocument(chat: false);
        Diff.Focus();
        await LoadAsync($"Loading pull request #{request.Number}...", async token =>
        {
            var details = await _reviews.LoadPullRequestDetailsAsync(workspace, request.Number, token);
            return new ReviewDocument(title, request, details) { Workspace = workspace };
        }, document =>
        {
            DisplayPullRequest(document);
            _ = LoadReviewStateAsync(document);
            if (DiffPane.IsVisible)
            {
                FocusList(ReviewFiles);
            }
        }, () =>
        {
            if (_shownReview is null)
            {
                DiffHint.Text = "Couldn't load the pull request.";
            }
            else if (_shownReview.Diff is null)
            {
                _shownReview.FileSets[""].Failed = true;
                UpdateReviewFiles();
            }
        }, (document, token) => LoadReviewFilesAsync(workspace, request.Number, document, token));
    }

    private async Task LoadReviewFilesAsync(
        ReviewWorkspace workspace, int number, ReviewDocument document, CancellationToken token,
        (string? Path, bool Reopen) reopen = default)
    {
        var (diff, files, fingerprints) = await Task.Run(async () =>
        {
            var diff = await _reviews.LoadPullRequestDiffAsync(workspace, number, document.Details, token);
            var files = DocumentComposition.Review(diff.Rows, token)
                .Select(block => ReviewBrowserItem.ForChange(block, OneLine(ReviewDiffPaths.DisplayPath(block))))
                .OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
            return (diff, files, Fingerprints(files));
        }, token);
        token.ThrowIfCancellationRequested();
        document.Workspace = workspace;
        document.Diff = diff;
        document.Fingerprints = fingerprints;
        var whole = document.FileSets[""];
        whole.Files = files;
        whole.Runs = [(diff, files.Select(file => file.Block).OfType<DiffBlock>().ToArray())];
        whole.Loaded = true;
        UpdateIterationBar();
        if (document.Current != whole)
        {
            return;
        }

        if (reopen.Reopen)
        {
            ShowFileSet(document, reopen.Path);
        }
        else
        {
            UpdateReviewFiles();
        }

        _ = EnsureAllFilesAsync(document);
        UpdateHeaderControls();
        if (DiffPane.IsVisible)
        {
            UpdateDiffStatus(document);
        }

        await FinishFileSetAsync(document, whole, token);
    }

    /// <summary>Expands and then highlights a file set's diffs, resuming whichever step an earlier load didn't finish.</summary>
    private async Task FinishFileSetAsync(ReviewDocument document, ReviewFileSet set, CancellationToken token)
    {
        if (!set.Loaded)
        {
            return;
        }

        if (!set.Expanded && document.Workspace is { } workspace)
        {
            await ExpandReviewFilesAsync(workspace, document, set, token);
        }

        if (!set.Highlighted)
        {
            await HighlightDiffAsync(document, set, token);
        }
    }

    private async Task ExpandReviewFilesAsync(
        ReviewWorkspace workspace, ReviewDocument document, ReviewFileSet set, CancellationToken token)
    {
        var blocks = set.Runs.SelectMany(run => run.Blocks.Where(block => block.SourceLines.Count > 0)
            .Select(block => (Block: block, run.Diff))).ToArray();
        var expanded = new System.Collections.Concurrent.ConcurrentDictionary<DiffBlock, IReadOnlyList<ProjectedDiffLine>>();
        await Task.Run(() => Parallel.ForEachAsync(blocks,
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = token }, async (target, cancel) =>
            {
                var (block, diff) = target;
                try
                {
                    // Added and deleted files are already complete in the patch.
                    var head = ReviewDiffPaths.SidePath(block, right: true) is not { } path ? ""
                        : ReviewDiffPaths.SidePath(block, right: false) is null
                            ? string.Concat(block.SourceLines.Where(line => line.RightNumber.HasValue).Select(line => line.Right + '\n'))
                            : await _reviews.ReadPullRequestFileAsync(workspace, diff, path, cancel);
                    if (head.Length <= WorkspaceFiles.MaximumFileBytes && !head.Contains('\0')
                        && DiffProjection.ExpandToFile(block.SourceLines, head, cancel) is { } lines)
                    {
                        expanded[block] = lines;
                    }
                }
                catch (CommandException) when (!cancel.IsCancellationRequested)
                {
                }
            }), token);
        token.ThrowIfCancellationRequested();
        foreach (var (block, lines) in expanded)
        {
            block.ShowWholeFile(lines);
        }

        var partial = blocks.Length - expanded.Count;
        set.Expanded = true;
        set.Highlighted &= expanded.IsEmpty;
        set.ExpandNotice = partial == 0 ? null
            : $"{partial:N0} {(partial == 1 ? "file shows" : "files show")} changed lines only.";
        if (_shownReview == document && document.Current == set
            && document.ActivePage.Blocks.Any(expanded.ContainsKey))
        {
            Diff.SetBlocks(document.ActivePage.Blocks);
        }

        if (_shownReview == document && document.Current == set && DiffPane.IsVisible)
        {
            UpdateDiffStatus(document);
        }
    }

    private void ClearPullRequest()
    {
        CancelFileLoad();
        _shownReview?.AllFilesLoad?.Cancel();
        _shownReview = null;
        _showDiffHint = true;
        ReviewFiles.ItemsSource = null;
        ReviewFileSearch.Text = "";
        ReviewBrowser.IsVisible = ReviewBrowserSplitter.IsVisible = false;
        ReviewOverview.IsVisible = false;
        DiffScroll.IsVisible = true;
    }

    private void DisplayPullRequest(ReviewDocument document)
    {
        _shownReview = document;
        _showDiffHint = false;
        DiffTitle.Text = document.Title;
        DiffHint.IsVisible = false;
        ReviewBrowser.IsVisible = ReviewBrowserSplitter.IsVisible = true;
        ReviewFileSearch.Text = document.Filter;
        UpdateReviewBrowserHeading(document);
        _ = EnsureAllFilesAsync(document);
        ReviewOverview.Display(document.Request, document.Details,
            document.Workspace?.Repository ?? _workspace?.Repository ?? "Pull request");
        UpdateReviewFiles();
        DisplayReviewPage(document);
        UpdateItemMenuButton();
    }

    private void ReviewFileSearchChanged(object? sender, TextChangedEventArgs args) => UpdateReviewFiles();

    private void UpdateReviewFiles(string? selectDirectory = null)
    {
        if (_shownReview is not { } document)
        {
            return;
        }

        document.Filter = ReviewFileSearch.Text ?? "";
        var query = document.Filter.Trim();
        var source = document.ShowAllFiles ? document.AllFiles ?? [] : document.Files;
        var files = source.Where(file => file.Path.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        var rows = PathTree.Flatten(files.Select(file => file.Path).ToArray(), document.Collapsed,
            expandAll: query.Length > 0);
        var items = rows.Select(row => row.IsDirectory
            ? ReviewBrowserItem.ForDirectory(row.Path, row.Name, row.Depth, row.IsExpanded)
            : files[row.Item].InTree(row.Name, row.Depth));
        var hadFocus = ReviewFiles.IsKeyboardFocusWithin;
        var shown = new[] { ReviewBrowserItem.Overview }.Concat(items).ToArray();
        ShowViewedState(document, shown);
        ReviewFiles.ItemsSource = shown;
        ReviewFiles.SelectedItem = selectDirectory is not null
            ? shown.FirstOrDefault(item => item.IsDirectory && item.Path == selectDirectory)
            : document.ActivePage.IsOverview || files.Contains(document.ActivePage) ? document.ActivePage : null;
        if (hadFocus)
        {
            FocusList(ReviewFiles);
        }

        ReviewFilesHint.Text = document.FileLoadFailed ? "Couldn't load changed files."
            : document.Diff is null || !document.Current.Loaded ? "Loading changed files..."
            : document.ShowAllFiles && document.AllFiles is null
                ? document.AllFilesFailed ? "Couldn't load repository files." : "Loading repository files..."
            : source.Length == 0 ? document.ShowAllFiles ? "No files." : "No changed files."
            : files.Length == 0 ? "No matching files."
            : document.ShowAllFiles && document.AllPathsTruncated
                ? "GitHub truncated this repository's file list, so some files are missing. Check out the pull request locally to see them all." : "";
        ReviewFilesHint.IsVisible = ReviewFilesHint.Text.Length != 0;
    }

    private void ReviewFileTapped(object? sender, TappedEventArgs args)
    {
        if (args.Source is Avalonia.Visual visual
            && visual.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not null)
        {
            OpenSelectedReviewPage();
        }
    }

    private void OpenSelectedReviewPage()
    {
        if (_shownReview is not { } document || ReviewFiles.SelectedItem is not ReviewBrowserItem page)
        {
            return;
        }

        if (page.IsDirectory)
        {
            SetDirectoryExpanded(document, page, !page.IsExpanded);
        }
        else if (document.ActivePage != page)
        {
            document.ActivePage = page;
            DisplayReviewPage(document);
        }
    }

    private void SetDirectoryExpanded(ReviewDocument document, ReviewBrowserItem directory, bool expanded)
    {
        // Filtering shows every match, so folding only applies to the unfiltered tree.
        if (directory.IsExpanded == expanded || document.Filter.Trim().Length > 0)
        {
            return;
        }

        if (expanded)
        {
            document.Collapsed.Remove(directory.Path);
        }
        else
        {
            document.Collapsed.Add(directory.Path);
        }

        UpdateReviewFiles(selectDirectory: directory.Path);
    }

    /// <summary>Handles h/l in the file tree: collapse a directory or move to its parent, and expand a directory.</summary>
    private bool MoveInReviewTree(bool expand)
    {
        if (_shownReview is not { } document || ReviewFiles.SelectedItem is not ReviewBrowserItem item
            || item.IsOverview)
        {
            return false;
        }

        if (item.IsDirectory && item.IsExpanded != expand && document.Filter.Trim().Length == 0)
        {
            SetDirectoryExpanded(document, item, expand);
            return true;
        }

        if (!expand && item.Depth > 0)
        {
            var items = ReviewFiles.Items.Cast<ReviewBrowserItem>().ToList();
            var parent = items.Take(items.IndexOf(item)).LastOrDefault(row => row.IsDirectory && row.Depth == item.Depth - 1);
            if (parent is not null)
            {
                ReviewFiles.SelectedItem = parent;
                ReviewFiles.ScrollIntoView(parent);
                FocusList(ReviewFiles);
            }
        }

        return true;
    }

    private void DisplayReviewPage(ReviewDocument document)
    {
        CancelFileLoad();
        if (document.ActivePage.Blocks is { Count: > 0 } blocks)
        {
            foreach (var block in blocks)
            {
                block.SetView(_diffView);
            }

            Diff.SetBlocks(blocks);
        }
        else if (!document.ActivePage.IsOverview)
        {
            _ = ShowUnchangedFileAsync(document, document.ActivePage);
        }

        UpdatePullRequestView();
        UpdateDiffStatus(document);
        UpdateHeaderControls();
    }

    private void UpdatePullRequestView()
    {
        var showingOverview = DiffPane.IsVisible && _shownReview is { ActivePage.IsOverview: true };
        ReviewOverview.IsVisible = showingOverview;
        DiffScroll.IsVisible = DiffPane.IsVisible && _shownReview is not { ActivePage.IsOverview: true };
        DiffHint.IsVisible = DiffPane.IsVisible && _shownReview is null && _showDiffHint;
    }

    private async void EnableRoslyn(object? sender, RoutedEventArgs args)
    {
        if (_shownReview is not { CanEnableRoslyn: true } document)
        {
            return;
        }

        document.EnableRoslyn = true;
        foreach (var set in document.FileSets.Values)
        {
            set.Highlighted = false;
        }

        UpdateHeaderControls();
        await LoadAsync("Highlighting diff with Roslyn...", _ => Task.FromResult(document), _ => { },
            afterDisplay: (document, token) => FinishFileSetAsync(document, document.Current, token));
    }

    private void UpdateHeaderControls()
    {
        EnableRoslynButton.IsVisible = DiffPane.IsVisible && _shownReview is { CanEnableRoslyn: true };
        UpdateItemMenuButton();
        UpdateDiffViewBar();
        UpdateIterationBar();
    }

    private async Task HighlightDiffAsync(ReviewDocument document, ReviewFileSet set, CancellationToken token)
    {
        var enableRoslyn = document.EnableRoslyn;
        string? notice = null;
        foreach (var (diff, blocks) in set.Runs)
        {
            var highlight = await Task.Run(() => ReviewDiffHighlighting.HighlightAsync(
                _reviews, diff, blocks, enableRoslyn, token), token);
            token.ThrowIfCancellationRequested();
            foreach (var (block, spans) in highlight.Files)
            {
                block.Highlight = spans;
            }

            notice ??= highlight.Notice;
        }

        set.Highlighted = true;
        set.HighlightNotice = notice;
        if (_shownReview != document || document.Current != set)
        {
            return;
        }

        Diff.RefreshSyntaxHighlighting();
        if (DiffPane.IsVisible)
        {
            UpdateDiffStatus(document);
        }
    }

    private void UpdateDiffStatus(ReviewDocument document)
    {
        if (document.Diff is not { } diff)
        {
            return;
        }

        var origin = diff.IsLocalPatch ? $"Local checkout {diff.Head[..12]}" : "GitHub patch";
        var iterations = document.Current.Label.Length == 0 ? null : IterationsLabel(document.Current);
        var location = document.ActivePage.IsOverview ? $"{document.Files.Length:N0} changed files" : document.ActivePage.Path;
        Status.Text = string.Join(" · ", new[] { origin, iterations, location, document.VisitNotice, diff.Notice, document.ExpandNotice, document.HighlightNotice }
            .OfType<string>().Select(OneLine));
    }

    private async Task LoadAsync<T>(string message, Func<CancellationToken, Task<T>> work, Action<T> display,
        Action? onFailure = null, Func<T, CancellationToken, Task>? afterDisplay = null)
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
                if (afterDisplay is not null)
                {
                    await afterDisplay(result, load.Token);
                }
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

        if (list == ReviewFiles && args.Key == Key.Enter && args.KeyModifiers == KeyModifiers.None)
        {
            args.Handled = true;
            OpenSelectedReviewPage();
            return;
        }

        if (list == ReviewFiles && args.KeyModifiers == KeyModifiers.None
            && (args.Key is Key.H or Key.L
                || (pendingZ && args.Key == Key.A && ReviewFiles.SelectedItem is ReviewBrowserItem { IsDirectory: true })))
        {
            if (args.Key == Key.A)
            {
                OpenSelectedReviewPage();
                args.Handled = true;
            }
            else
            {
                args.Handled = MoveInReviewTree(expand: args.Key == Key.L);
            }

            return;
        }

        if (list == ReviewFiles && args.Key == Key.V && args.KeyModifiers == KeyModifiers.None)
        {
            args.Handled = ToggleViewedFromKey();
            return;
        }

        if (list == ReviewFiles && args.Key == Key.Z && args.KeyModifiers == KeyModifiers.None)
        {
            _pendingZ = list;
            args.Handled = true;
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

        if (args.Key == Key.P && args.KeyModifiers == KeyModifiers.None && TogglePinnedFromKey(list))
        {
            args.Handled = true;
            return;
        }

        if ((args.Key is Key.J or Key.K) && args.KeyModifiers == KeyModifiers.Shift && SectionExpander(list) is not null
            && IsPinned(list.SelectedItem))
        {
            args.Handled = true;
            await MovePinnedAsync(list, list.SelectedItem!, args.Key == Key.J ? 1 : -1);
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
                index = SelectableIndex(list, Math.Min(last, list.SelectedIndex + 1), 1);
                break;
            case (Key.K, KeyModifiers.None):
                index = SelectableIndex(list, Math.Max(0, list.SelectedIndex - 1), -1);
                break;
            case (Key.G, KeyModifiers.Shift):
                index = SelectableIndex(list, last, -1);
                break;
            case (Key.G, KeyModifiers.None) when pendingG:
                index = SelectableIndex(list, 0, 1);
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

    private sealed record ReviewDocument(string Title, PullRequest Request, PullRequestDetails Details)
    {
        public ReviewBrowserItem ActivePage { get; set; } = ReviewBrowserItem.Overview;
        public HashSet<string> Collapsed { get; } = new(StringComparer.Ordinal);
        public ReviewWorkspace? Workspace { get; set; }
        public IReadOnlyList<PullRequestIteration> Iterations { get; } = PullRequestIterations.FromDetails(Details);

        /// <summary>The selected iteration numbers; empty selects the whole pull request.</summary>
        public SortedSet<int> SelectedIterations { get; } = [];
        public Dictionary<string, ReviewFileSet> FileSets { get; } = new(StringComparer.Ordinal) { [""] = new("", []) };
        public ReviewFileSet Current { get => _current ??= FileSets[""]; set => _current = value; }
        private ReviewFileSet? _current;
        public ReviewBrowserItem[] Files => Current.Files;
        public bool ShowAllFiles { get; set; }
        public IReadOnlyList<string>? AllPaths { get; set; }
        public bool AllPathsTruncated { get; set; }
        public ReviewBrowserItem[]? AllFiles => AllPaths is null ? null
            : Current.Loaded ? Current.AllFiles ??= AllFilesFor(AllPaths, Current.Files) : AllFilesFor(AllPaths, []);
        public CancellationTokenSource? AllFilesLoad { get; set; }
        public bool AllFilesFailed { get; set; }
        public Dictionary<string, SurfaceBlock> FileContents { get; } = new(StringComparer.Ordinal);

        /// <summary>Each changed file's whole-pull-request change fingerprint, by path.</summary>
        public Dictionary<string, string> Fingerprints { get; set; } = new(StringComparer.Ordinal);

        /// <summary>The fingerprints the reviewer marked viewed, by path.</summary>
        public Dictionary<string, string> Viewed { get; set; } = new(StringComparer.Ordinal);
        public bool StateLoaded { get; set; }
        public HashSet<int> NewIterations { get; set; } = [];
        public string? VisitNotice { get; set; }

        /// <summary>The whole pull request's diff, which also locates its head for unchanged files.</summary>
        public PullRequestDiff? Diff { get; set; }
        public string Filter { get; set; } = "";
        public bool FileLoadFailed => Current.Failed;
        public bool Highlighted => Current.Highlighted;
        public string? HighlightNotice => Current.HighlightNotice;
        public string? ExpandNotice => Current.ExpandNotice;
        public bool EnableRoslyn { get; set; }
        public bool CanEnableRoslyn => !EnableRoslyn && Diff?.Worktree is not null
            && Files.Any(file => file.Block is { } block && ReviewDiffHighlighting.HasCSharpHead(block));

        private static ReviewBrowserItem[] AllFilesFor(IReadOnlyList<string> paths, ReviewBrowserItem[] files)
        {
            // A type change can split one path into a deletion and an addition; the head side wins.
            var changed = files.Where(file => file.Change != FileChange.Deleted)
                .GroupBy(file => file.Path, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            return paths.Select(path => changed.GetValueOrDefault(path) ?? ReviewBrowserItem.ForFile(path))
                .OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
        }
    }

    /// <summary>The changed files of one iteration selection, each run diffed against its own revisions.</summary>
    private sealed class ReviewFileSet(string label, IReadOnlyList<IterationRange> ranges)
    {
        /// <summary>The selection's iteration label, such as "2, 4–5", or empty for the whole pull request.</summary>
        public string Label { get; } = label;
        public IReadOnlyList<IterationRange> Ranges { get; } = ranges;
        public ReviewBrowserItem[] Files { get; set; } = [];
        public IReadOnlyList<(PullRequestDiff Diff, IReadOnlyList<DiffBlock> Blocks)> Runs { get; set; } = [];
        public ReviewBrowserItem[]? AllFiles { get; set; }
        public bool Loaded { get; set; }
        public bool Failed { get; set; }
        public bool Expanded { get; set; }
        public bool Highlighted { get; set; }
        public string? ExpandNotice { get; set; }
        public string? HighlightNotice { get; set; }
    }

    private sealed record ReviewSnapshot(ReviewWorkspace Workspace, int? RequestNumber, ReviewDocument? Document,
        (int Block, int Row) Cursor, long AccessOrder);

    private sealed class ListRefresh
    {
        public CancellationTokenSource? Load { get; set; }
    }
}
