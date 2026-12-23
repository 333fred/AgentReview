using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AgentReview.Core;
using AgentReview.Core.Layout;
using AgentReview.Desktop.Editor;

namespace AgentReview.Desktop;

public sealed partial class ReviewWindow : Window
{
    private readonly ReviewService _reviews;
    private ReviewWorkspace? _workspace;
    private CancellationTokenSource? _load;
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
        : this(checkout, new ReviewService(), WorkspaceCatalogStore.CreateDefault(), ReviewStateStore.CreateDefault(),
            MetadataCacheStore.CreateDefault(), layouts: WorkspaceLayoutStore.CreateDefault())
    {
    }

    internal ReviewWindow(string? checkout, ReviewService reviews, WorkspaceCatalogStore store,
        ReviewStateStore? reviewState = null, MetadataCacheStore? metadataCache = null, SessionCatalog? sessions = null,
        WorkspaceLayoutStore? layouts = null)
    {
        _reviews = reviews;
        _sessionCatalog = sessions ?? SessionCatalog.CreateDefault();
        _store = store;
        _reviewState = reviewState ?? new ReviewStateStore(Path.ChangeExtension(store.FilePath, ".review-state.db"));
        _metadataCache = metadataCache ?? new MetadataCacheStore(Path.ChangeExtension(store.FilePath, ".cache.db"));
        _layouts = layouts ?? new WorkspaceLayoutStore(Path.ChangeExtension(store.FilePath, ".layouts.db"));
        InitializeComponent();
        InitializeDocking();
        InitializeEditors();
        DiffRuler.Surface = Diff;
        WorkspaceName.TextChanged += (_, _) => UpdateSettingsActions();
        InitializeKeys();
        InitializeCheckoutStatus();
        foreach (var list in (ListBox[])[ItemTabs, RepositoryList])
        {
            list.AddHandler(ContextRequestedEvent, PrepareItemMenu, RoutingStrategies.Tunnel | RoutingStrategies.Bubble,
                handledEventsToo: true);
        }
        ItemTabs.ContainerPrepared += (_, args) => MarkActiveTab(args.Container, ItemTabs.Items[args.Index]);
        ReviewFiles.ContainerPrepared += (_, args) => MarkActiveReviewFile(args.Container, ReviewFiles.Items[args.Index]);
        RegisterItemDrag(ItemTabs);
        RegisterItemDrag(WorkspaceRail);

        Deactivated += (_, _) => EndItemDrag();

        Diff.StatusChanged += message => Status.Text = message;
        Diff.MarkActivated += ThreadMarkActivated;
        Diff.GotFocus += (_, args) =>
        {
            if (args.Source == Diff && _inlineCommentsStale)
            {
                _inlineCommentsStale = false;
                UpdateInlineComments(force: true);
            }
        };
        InitializeEditing();
        InitializeCodeServices();
        InitializeMonitoring();
        Chat.StatusChanged += message => Status.Text = message;
        UpdatePullRequestView();
        Closed += (_, _) =>
        {
            CancelLoad();
            CancelIssueLoad();
            _viewerReviewLoad?.Cancel();
            _conversationLoad?.Cancel();
            CancelListRefreshes();
            CancelPrimaryRefresh();
            _authFlow?.Cancel();
            _sessionLoad?.Cancel();
            CancelTranscript();
            _ = Task.Run(_store.Dispose);

            // Viewed markers and the cache are saved in the background; give pending writes a moment to land.
            _backgroundWrites.Wait(TimeSpan.FromSeconds(2));
            _ = Task.Run(_reviewState.Dispose);
            _ = Task.Run(_metadataCache.Dispose);
            _ = Task.Run(_layouts.Dispose);
        };
        Opened += async (_, _) => await InitializeWorkspacesAsync(checkout);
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
                SetRepositoryLabel(target.Detail);
            }

            // The workspace's other repositories may have changed.
            RefreshShownItems();
            await ReloadChangedItemCheckoutAsync();
            InvalidateCheckoutSearch();
            return;
        }

        // A cached listing that is still refreshing isn't kept, so returning lists the repository again.
        if (_workspace is not null && _primaryRefresh is null && _activeWorkspace is { Directory: { } currentDirectory } &&
            _savedWorkspaces.Any(workspace => WorkspaceStore.PathComparer.Equals(workspace.Directory, currentDirectory)))
        {
            _reviewCache[currentDirectory] = new(
                _workspace, ItemTabs.SelectedItem is PullRequest selected && selected.RecordId == _workspace.RecordId
                    ? selected.Number : null,
                _shownReview is { Diff: not null } review ? review : null,
                Diff.CursorPosition, ++_accessOrder);
            if (_reviewCache.Count > 4)
            {
                _reviewCache.Remove(_reviewCache.MinBy(entry => entry.Value.AccessOrder).Key);
            }
        }

        CancelLoad();

        CancelIssueLoad();
        SetLoading(false);
        ResetReview();
        CancelTranscript();
        CloseEditors();
        Chat.SetBlocks([]);
        _showingChat = false;
        _showingIssue = false;
        _shownIssue = null;
        _shownIssueStatus = null;
        _shownSession = null;
        _shownCheckoutFile = null;
        _shownCheckoutBlock = null;
        _activeItemTab = null;
        _sessionLoad?.Cancel();
        _sessionLoad = null;
        _listedSessions = [];
        _sessionFailure = null;
        ItemTabs.ItemsSource = null;
        UpdateDocumentPane();
        LoadLayout(target?.Id);
        _activeWorkspace = target;
        UpdateFinishedItemFilter(ShownWorkspaceRecord?.HideFinishedItems == true);
        WorkspacePage.IsVisible = target is not null;
        Welcome.IsVisible = target is null;
        UpdateSidebarVisibility();
        if (target is null)
        {
            _sessionLoad?.Cancel();
            return;
        }

        WorkspaceTitle.Text = target.Name;
        SetRepositoryLabel(target.Detail);
        if (target.Directory is not { } directory)
        {
            if (target.Repository?.Slug is null)
            {
                LoadOtherRepositories();
                DisplayItemTabs();
                _ = LoadSessionsAsync(SessionRoots());
                return;
            }

            _ = LoadSessionsAsync(SessionRoots());
            await LoadPrimaryAsync(target);
            return;
        }


        _ = LoadSessionsAsync(SessionRoots());
        if (_reviewCache.TryGetValue(directory, out var cached)
            && FetchedUnderCurrentName(RecordOf(cached.Workspace.RecordId), cached.Workspace.Repository))
        {
            DisplayReview(cached.Workspace);
            ItemTabs.SelectedItem = ItemTabs.Items.OfType<PullRequest>().FirstOrDefault(request =>
                request.Number == cached.RequestNumber && request.RecordId == cached.Workspace.RecordId);
            if (cached.Document is { } document && UsesSameCheckout(document.Request, document.ItemCheckout, document.CheckoutDirectory))
            {
                DisplayPullRequest(document);
                SelectItemTab(document.Request);
                Diff.RestoreCursor(cached.Cursor);
                RecordCurrentVisit();
                if (document.FilesStale)
                {
                    await RefreshReviewFilesAsync(document);
                }
                else if (document.Current.Loaded && (!document.Current.Expanded || !document.Highlighted))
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

    private async void RefreshWorkspaceItems(object? sender, RoutedEventArgs args)
    {
        if (_activeWorkspace is not null)
        {
            // A repository may have been renamed, and its name taken by another, since its name was last checked.
            foreach (var record in OtherRepositories().Prepend(_activeWorkspace.Repository).OfType<RepositoryRecord>())
                ForgetRepositoryCheck(record.Id);
            await Task.WhenAll(RefreshRepositoryItemsAsync(), LoadSessionsAsync(SessionRoots()));
        }
    }

    private async Task RefreshRepositoryItemsAsync()
    {
        MarkPinnedDetailsForRefresh();
        RefreshOtherRepositories();
        if (_workspace is null)
        {
            if (_activeWorkspace is { } shown && (shown.Directory is not null || shown.Repository?.Slug is not null))
                await LoadPrimaryAsync(shown);
            return;
        }

        // Lists under the name the repository has now, which a rename found by the check moves the listing to.
        var (shownId, shownDirectory) = (_activeWorkspace?.Id, _activeWorkspace?.Directory);
        await CheckRepositoryNamesAsync(_activeWorkspace?.Repository);
        if (_workspace is null || _activeWorkspace?.Id != shownId
            || !WorkspaceStore.PathComparer.Equals(_activeWorkspace?.Directory, shownDirectory))
            return;

        // A checkout that wasn't used, or a name that couldn't be checked, is checked again rather than listed as before,
        // and a renamed repository is listed under its new name.
        if (_activeWorkspace is { } active
            && (active.Directory is not null && (!_workspace.HasCheckout || _workspace.Notice is not null)
                || active.Repository is { } record && (_failedChecks.Contains(record.Id)
                    || !FetchedUnderCurrentName(record, _workspace.Repository))))
        {
            await RefreshPrimaryAsync(active.Directory, token => OpenPrimaryAsync(active, token), "earlier");
            return;
        }

        await Task.WhenAll(
            RefreshListAsync(_requestsRefresh, "pull requests",
                (workspace, token) => _reviews.ListPullRequestsAsync(workspace.Directory, workspace.Repository, token),
                (workspace, items) => workspace with { PullRequests = items }),
            RefreshListAsync(_issuesRefresh, "issues",
                (workspace, token) => _reviews.ListIssuesAsync(workspace.Directory, workspace.Repository, token),
                (workspace, items) => workspace with { Issues = items }));
    }

    /// <summary>Lists the other repositories again. Their current items stay visible until the new lists arrive.</summary>
    private void RefreshOtherRepositories()
    {
        // One being listed now started before the refresh, so it's listed again once it's done.
        _otherRefreshAgain.UnionWith(_otherLoading);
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
    private async Task RefreshListAsync<T>(ListRefresh refresh, string noun,
        Func<ReviewWorkspace, CancellationToken, Task<T>> fetch,
        Func<ReviewWorkspace, T, ReviewWorkspace> update)
    {
        if (_workspace is not { } workspace)
        {
            return;
        }

        refresh.Load?.Cancel();
        using var load = new CancellationTokenSource();
        refresh.Load = load;
        try
        {
            var items = await Task.Run(() => fetch(workspace, load.Token), load.Token);
            // A list fetched under a name the repository has lost since may be another repository's.
            if (refresh.Load == load && _workspace is { } current
                && WorkspaceStore.PathComparer.Equals(current.Directory, workspace.Directory)
                && current.RecordId == workspace.RecordId
                && string.Equals(current.Repository, workspace.Repository, StringComparison.OrdinalIgnoreCase)
                && FetchedUnderCurrentName(RecordOf(workspace.RecordId), workspace.Repository))
            {
                _workspace = Observe(Stamp(update(current, items), RecordOf(current.RecordId)));
                DisplayItemTabs();
                CacheListing(_activeWorkspace?.Directory, _workspace);
                if (!ShowingDocumentStatus)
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
                var message = error is GitHubAuthException
                    ? $"Couldn't refresh {noun}: GitHub sign-in expired."
                    : $"Couldn't refresh {noun}: {OneLine(error.Message)}";
                var notice = _showingIssue ? _shownIssueCheckout?.Notice
                    : DocumentShown ? (_openingReview?.Checkout ?? _shownReview?.ItemCheckout)?.Notice : null;
                Status.Text = WithCheckoutNotice(message, notice);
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
        CancelPrimaryRefresh();
        ResetOtherRepositories();
        _workspace = null;
        RemoteBadge.Text = "";
        ClearPullRequest();
        UpdateHeaderControls();
        Diff.SetBlocks([]);
        SetDocumentTitle("Diff");
        DiffHint.Text = "Open a workspace item from the sidebar.";
        DiffHint.IsVisible = true;
    }

    /// <summary>Shows the subtitle, whose tooltip also has the whole notice it may only summarize.</summary>
    private void SetRepositoryLabel(string? text, string? notice = null)
    {
        RepositoryLabel.Text = text;
        ToolTip.SetTip(RepositoryLabel, notice is null ? text : $"{text}{Environment.NewLine}{notice}");
    }

    private void DisplayReview(ReviewWorkspace workspace)
    {
        _workspace = workspace;
        DisplayItemTabs();
        SetRepositoryLabel(OtherRepositories() is { Length: > 0 } others
            ? $"{workspace.Repository} and {others.Length} more"
            : workspace.HasCheckout ? workspace.Repository
            : $"{workspace.Repository} · {workspace.NoticeSummary ?? "no local checkout"}", workspace.Notice);
        RemoteBadge.Text = workspace.HasCheckout ? workspace.Remote.ToUpperInvariant() : "GITHUB";
        if (!ShowingDocumentStatus)
            UpdateReviewStatus();
        ClearAuthExpired(workspace.Repository);
        LoadOtherRepositories();
        _ = RecordRepositoryIdentityAsync(workspace);
    }

    /// <param name="keepNewer">
    /// Whether something shown since the caller started, such as an item change's message, is newer news that stays
    /// unless a summary is shown.
    /// </param>
    private void UpdateReviewStatus(bool keepNewer = false)
    {
        var notices = RepositoryCheckoutNotices();
        var replace = !keepNewer || Status.Text == _reviewSummary;
        if (_workspace is { } workspace)
        {
            var reviews = _otherReviews.Values.Prepend(workspace).ToArray();
            _reviewSummary = WithCheckoutNotice($"{reviews.Sum(review => review.PullRequests.Count)} open pull requests · "
                + $"{reviews.Sum(review => review.Issues.Count)} open issues"
                + (reviews.Length > 1 ? $" in {reviews.Length} repositories" : ""), notices);
            if (replace)
                Status.Text = _reviewSummary;
        }
        else if (notices is not null && replace)
            Status.Text = notices;
    }

    /// <summary>The last listing summary shown, which an item change's message may replace again.</summary>
    private string? _reviewSummary;

    internal string? ReviewSummary => _reviewSummary;

    private static string OneLine(string message) => message.ReplaceLineEndings(" ");

    private sealed record OpeningReview(PullRequest Request, ItemCheckout? Checkout, string? Directory);
    private OpeningReview? _openingReview;
    private string? _reviewLoadStatus;

    internal async Task OpenPullRequestAsync(ReviewWorkspace workspace, PullRequest request, bool activate = true)
    {
        var checkout = ResolveItemCheckout(request);
        var checkoutDirectory = CheckoutDirectory(request, checkout);
        var title = $"#{request.Number} {request.Title}";
        ClearPullRequest();
        var opening = _openingReview = new(request, checkout, checkoutDirectory);
        var loading = $"Loading pull request #{request.Number}...";
        _reviewLoadStatus = WithCheckoutNotice(loading, checkout?.Notice);
        UpdateHeaderControls();
        SetDocumentTitle(title);
        DiffHint.Text = "Loading pull request...";
        DiffHint.IsVisible = true;
        Diff.SetBlocks([]);
        if (activate)
        {
            ShowDocument(chat: false);
            SelectItemTab(request);
            Diff.Focus();
        }

        // The pull request is its record's, which is checked first; it's fetched under the name the record has then, and
        // the checkout's remote is checked again under it. A rename found later opens it again.
        var record = RecordOf(request.RecordId ?? workspace.RecordId)
            ?? (workspace.HasCheckout ? _catalog.FindRepositoryByPath(workspace.Directory) : null);
        var check = CheckRepositoryNamesAsync(record);
        if (!check.IsCompleted)
        {
            CancelLoad();
            await check;
            if (!ReferenceEquals(_openingReview, opening))
                return;
        }

        record = CurrentRecord(record);
        if (record?.Slug is { } current && !string.Equals(current, workspace.Repository, StringComparison.OrdinalIgnoreCase))
            workspace = workspace with { Repository = current, Remote = "" };
        if (record is not null)
        {
            workspace = workspace with { RepositoryKey = record.GitHubKey, RecordId = record.Id };
            request = request with { RecordId = record.Id };
            // The pull request is fetched by the record's name, which may belong to another repository by now if it
            // couldn't be checked.
            MarkListedLive(record.Id);
        }
        var stateKey = ConfirmedKey(record);
        await LoadAsync(loading, async token =>
        {
            var source = checkout switch
            {
                // A repository that hasn't listed yet has no remote, which fetching the pull request needs.
                null when workspace.HasCheckout && workspace.Remote.Length == 0 =>
                    await WithRemoteAsync(workspace, token),
                null => workspace,
                { Directory: null } => workspace with { Directory = Path.GetTempPath(), Remote = "", HasCheckout = false },
                { Directory: var directory } when !workspace.HasCheckout || workspace.Remote.Length == 0
                    || !WorkspaceStore.PathComparer.Equals(RepositoryRecord.NormalizePath(workspace.Directory), directory) =>
                    await _reviews.UseCheckoutAsync(workspace, directory, token),
                _ => workspace,
            };
            var details = await _reviews.LoadPullRequestDetailsAsync(source, request.Number, token);
            return new ReviewDocument(title, request, details)
            {
                Workspace = source, ItemCheckout = checkout, CheckoutDirectory = checkoutDirectory, StateKey = stateKey,
            };
        }, document =>
        {
            DisplayPullRequest(document);
            if (ReviewVisible)
                RecordVisitHead(document, document.Workspace!.Repository);
            else
                ObserveDocumentHead(document, document.Workspace!.Repository);
            _ = LoadReviewStateAsync(document);
            if (activate && DocumentShown)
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
        }, (document, token) => Task.WhenAll(LoadReviewFilesAsync(document.Workspace!, request.Number, document, token),
            LoadViewerReviewAsync(document.Workspace!, document)), checkoutNotice: checkout?.Notice,
            showStatus: () => DocumentShown, onErrorStatus: failure => _reviewLoadStatus = failure);
        // A failed open keeps its request, so choosing a working checkout for it tries again.
        if (ReferenceEquals(_openingReview, opening) && _shownReview is not null)
            _openingReview = null;
    }

    /// <summary>
    /// The checkout with its GitHub remote, or as it was when it has none to fetch from. A remote naming another
    /// repository fails, so nothing is fetched through it.
    /// </summary>
    private async Task<ReviewWorkspace> WithRemoteAsync(ReviewWorkspace workspace, CancellationToken token)
    {
        try
        {
            return await _reviews.UseCheckoutAsync(workspace, RepositoryRecord.NormalizePath(workspace.Directory), token);
        }
        catch (CommandException error) when (error is not RemoteMismatchException && !token.IsCancellationRequested)
        {
            return workspace;
        }
    }

    private async Task LoadReviewFilesAsync(
        ReviewWorkspace workspace, int number, ReviewDocument document, CancellationToken token,
        (string? Path, bool Reopen) reopen = default)
    {
        var key = StateKey(document);
        var details = document.Details;
        var (diff, files, fingerprints, remembered) = await Task.Run(async () =>
        {
            var remembered = RememberedCheckout(key, number);
            var checkout = document.ItemCheckout;
            var diff = await _reviews.LoadPullRequestDiffAsync(workspace, number, details, token, remembered,
                onlyWorkspaceCheckout: checkout?.IsAssigned == true,
                // A saved checkout that's no longer registered falls back to the primary one, which nobody chose.
                chosenCheckout: checkout is { IsAssigned: true, Notice: null });
            var files = DocumentComposition.Review(diff.Rows, token)
                .Select(block => ReviewBrowserItem.ForChange(block, OneLine(ReviewDiffPaths.DisplayPath(block))))
                .OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
            // Viewed marks track the pull request's changes, which uncommitted edits shouldn't reset.
            var reviewed = diff.HeadRows is null ? files : DocumentComposition.Review(diff.HeadRows, token)
                .Select(block => ReviewBrowserItem.ForChange(block, OneLine(ReviewDiffPaths.DisplayPath(block))));
            return (diff, files, Fingerprints(reviewed), remembered);
        }, token);
        token.ThrowIfCancellationRequested();
        // A diff fetched under a name the repository has lost since may be another repository's; the rename opens the
        // pull request again.
        if (!FetchedUnderCurrentName(RecordOf(document.Request.RecordId), workspace.Repository))
            return;
        // Review state is shared by every workspace, so it only remembers a checkout that automatic discovery would accept.
        if (diff.Checkout is { State: not CheckoutState.Elsewhere } found && found.FollowsPullRequest(details) && key is { } stateKey
            && !string.Equals(found.Path, remembered, StringComparison.OrdinalIgnoreCase))
            QueueReviewStateWrite(store => store.SetCheckout(stateKey, number, found.Path));
        document.Workspace = workspace;
        document.Diff = diff;
        document.Fingerprints = fingerprints;
        if (_shownReview == document)
            ReconcileMonitors();
        var whole = document.FileSets[""];
        whole.Files = files;
        whole.Runs = [(diff, files.Select(file => file.Block).OfType<DiffBlock>().ToArray())];
        whole.Loaded = true;
        // The head may have moved again while this loaded, and then another reload is due.
        if (details.Head == document.Details.Head && details.Base == document.Details.Base)
            document.FilesStale = false;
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
        var anchors = new System.Collections.Concurrent.ConcurrentDictionary<DiffBlock, HeadAnchors>();
        // Uncommitted changes, whether in the whole pull request or their own iteration, map to the head for threads.
        var headRows = document.Diff?.HeadRows;
        var headDiffs = (headRows is null ? [] : DocumentComposition.Review(headRows, token))
            .GroupBy(block => ReviewDiffPaths.SidePath(block, right: true) ?? ReviewDiffPaths.DisplayPath(block), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().SourceLines, StringComparer.Ordinal);
        await Task.Run(() => Parallel.ForEachAsync(set.Runs.SelectMany(run => run.Blocks.Select(block => (Block: block, run.Diff))),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = token }, async (target, cancel) =>
            {
                var (block, diff) = target;
                var path = ReviewDiffPaths.SidePath(block, right: true);
                string? local = null;
                try
                {
                    if (block.SourceLines.Count > 0)
                    {
                        // Added and deleted files are already complete in the patch.
                        local = path is null ? ""
                            : ReviewDiffPaths.SidePath(block, right: false) is null
                                ? string.Concat(block.SourceLines.Where(line => line.RightNumber.HasValue).Select(line => line.Right + '\n'))
                                : await _reviews.ReadPullRequestFileAsync(workspace, diff, path, cancel);
                        if (local.Length <= WorkspaceFiles.MaximumFileBytes && !local.Contains('\0')
                            && DiffProjection.ExpandToFile(block.SourceLines, local, cancel) is { } lines)
                        {
                            expanded[block] = lines;
                        }
                    }
                }
                catch (Exception error) when (error is CommandException or IOException or InvalidDataException
                    or UnauthorizedAccessException && !cancel.IsCancellationRequested)
                {
                    local = null;
                }

                // Mapping a read that no longer matches the displayed rows could put a comment on a neighboring head line.
                var stale = diff.IsWorkingTree && block.SourceLines.Count > 0 && !expanded.ContainsKey(block);
                if (headRows is not null && diff.IsWorkingTree
                    && await HeadAnchorsAsync(diff, block, path, stale ? null : local, stale, headDiffs, cancel) is { } map)
                {
                    anchors[block] = map;
                }
            }), token);
        token.ThrowIfCancellationRequested();
        foreach (var (block, lines) in expanded)
        {
            block.ShowWholeFile(lines);
        }

        foreach (var (block, map) in anchors)
        {
            block.Anchors = map;
        }

        if (!anchors.IsEmpty && _shownReview == document && document.Current == set)
        {
            if (IsEditingInlineComment)
                _inlineCommentsStale = true;
            else
                UpdateInlineComments(force: true);
        }

        var partial = blocks.Length - expanded.Count;
        set.Expanded = true;
        set.Anchored = true;
        set.Highlighted &= expanded.IsEmpty;
        set.ExpandNotice = partial == 0 ? null
            : $"{partial:N0} {(partial == 1 ? "file shows" : "files show")} changed lines only.";
        if (_shownReview == document && document.Current == set
            && document.ActivePage.Blocks.Any(expanded.ContainsKey))
        {
            // Whole files have other rows, so a cursor still on the first change moves to it in the expanded file.
            var atFirstChange = Diff.FirstChange() is { } first && first == Diff.CursorPosition;
            Diff.SetBlocks(document.ActivePage.Blocks);
            if (atFirstChange)
                Diff.FocusFirstChange();
            _ = AttachEditableFileAsync(document, document.ActivePage);
        }

        if (_shownReview == document && document.Current == set && DiffPane.IsVisible)
        {
            UpdateDiffStatus(document);
        }
    }

    /// <summary>
    /// Maps a file with uncommitted changes to the pull request head, or returns null when the file on disk matches it.
    /// <paramref name="local"/> is null when the file on disk couldn't be read, which leaves no local line commentable.
    /// </summary>
    private async Task<HeadAnchors?> HeadAnchorsAsync(PullRequestDiff diff, DiffBlock block, string? path, string? local,
        bool stale, IReadOnlyDictionary<string, IReadOnlyList<ProjectedDiffLine>> headDiffs, CancellationToken token)
    {
        var headPath = path ?? ReviewDiffPaths.SidePath(block, right: false);
        string? head = null;
        if (headPath is not null && diff.Worktree is { } worktree)
        {
            try
            {
                head = await _reviews.ReadCommitFileAsync(worktree, diff.Head, headPath, token);
            }
            catch (CommandException) when (!token.IsCancellationRequested)
            {
            }
        }

        var headLines = head is null ? null : HeadAnchors.Lines(head);
        var localLines = local is null ? null : HeadAnchors.Lines(local);
        if (!stale && headLines is not null && localLines is not null && headLines.SequenceEqual(localLines, StringComparer.Ordinal))
        {
            return null;
        }

        return new HeadAnchors(headLines, localLines,
            headPath is null ? null : headDiffs.GetValueOrDefault(headPath), token,
            stale ? "This file on disk no longer matches the diff, or is too large to compare, so its lines can't be matched "
                + "to the pull request head. Reload the pull request to comment on it." : null);
    }

    private void ClearPullRequest()
    {
        _openingReview = null;
        _reviewLoadStatus = null;
        _viewerReviewLoad?.Cancel();
        CancelFileLoad();
        _shownReview?.AllFilesLoad?.Cancel();
        _shownReview = null;
        _reviewFileRows.Clear();
        _showDiffHint = true;
        ReviewFiles.ItemsSource = null;
        ReviewFileSearch.Text = "";
        ReviewBrowser.IsVisible = false;
        ReviewOverview.IsVisible = false;
        DiffScroll.IsVisible = true;
    }

    private void DisplayPullRequest(ReviewDocument document)
    {
        _shownReview = document;
        _showDiffHint = false;
        SetDocumentTitle(document.Title);
        DiffHint.IsVisible = false;
        ReviewBrowser.IsVisible = true;
        ReviewFileSearch.Text = document.Filter;
        UpdateReviewBrowserHeading(document);
        _ = EnsureAllFilesAsync(document);
        ShowOverview(document);
        _ = LoadConversationAsync(document);
        UpdateReviewFiles();
        DisplayReviewPage(document);
        UpdateItemMenuButton();
        ReconcileMonitors();
        InvalidateCheckoutSearch();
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
        IndexReviewFileRows(document, shown);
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
        MarkActiveReviewFile();
    }

    private void MarkActiveReviewFile()
    {
        foreach (var container in ReviewFiles.GetRealizedContainers())
            MarkActiveReviewFile(container, ReviewFiles.ItemFromContainer(container));
    }

    private void MarkActiveReviewFile(Control container, object? item) =>
        container.Classes.Set("active", _shownReview is { } document && ReferenceEquals(item, document.ActivePage));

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
            return;
        }

        var focusDocument = RevealDocument();
        if (document.ActivePage != page)
        {
            document.ActivePage = page;
            DisplayReviewPage(document);
        }

        // The overview the document showed had focus; the page replacing it takes it.
        if (focusDocument)
            FocusPane(Panes.Document);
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
        MarkActiveReviewFile();
        _shownDiffHighlight?.Cancel();
        CancelFileLoad();
        if (document.ActivePage.Blocks is { Count: > 0 } blocks)
        {
            foreach (var block in blocks)
            {
                block.SetView(_diffView);
            }

            Diff.IsReadOnly = document.IsReadOnly;
            Diff.SetBlocks(blocks);
            Diff.FocusFirstChange();
            _ = AttachEditableFileAsync(document, document.ActivePage);
            HighlightSemantically(document);
        }
        else if (!document.ActivePage.IsOverview)
        {
            _ = ShowUnchangedFileAsync(document, document.ActivePage);
        }

        UpdatePullRequestView();
        UpdateFileTitle();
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

    private void EnableRoslyn(object? sender, RoutedEventArgs args)
    {
        if (_shownReview is not { CanEnableRoslyn: true } document)
        {
            return;
        }

        document.EnableRoslyn = true;
        _languages.Trust(document.Diff!.Worktree!);
        UpdateHeaderControls();
        HighlightSemantically(document);
    }

    /// <summary>
    /// Asks the language server of a trusted checkout to classify the shown diffs. Tree-sitter colors them first, so
    /// a server that's still loading the checkout doesn't hold up highlighting.
    /// </summary>
    private void HighlightSemantically(ReviewDocument document)
    {
        if (!document.EnableRoslyn)
            return;
        var blocks = Diff.Blocks.OfType<DiffBlock>()
            .Where(block => ReviewDiffPaths.SidePath(block, right: true) is { } path && Core.Language.LanguageServerDefinition.For(path) is not null)
            .ToArray();
        if (blocks.Length > 0)
            _ = HighlightShownDiffAsync(blocks);
    }

    private void UpdateHeaderControls()
    {
        EnableRoslynButton.IsVisible = DocumentShown && _shownReview is { CanEnableRoslyn: true };
        UpdateCheckoutButton.IsVisible = DocumentShown && _shownReview is { Diff.Checkout.State: CheckoutState.Behind };
        if (_shownReview is { Diff.Checkout: { State: CheckoutState.Behind } checkout } shown)
            ToolTip.SetTip(UpdateCheckoutButton, checkout.Branch is null
                ? $"Check out head {shown.Details.Head[..12]} in {checkout.Path}"
                : $"Fast-forward {checkout.Branch} to head {shown.Details.Head[..12]} in {checkout.Path}");
        UpdateItemMenuButton();
        UpdateDiffViewBar();
        UpdateIterationBar();
    }

    private async Task HighlightDiffAsync(ReviewDocument document, ReviewFileSet set, CancellationToken token)
    {
        string? notice = null;
        foreach (var (diff, blocks) in set.Runs)
        {
            var before = blocks.ToDictionary(block => block, block => block.SourceLines);
            var highlight = await Task.Run(() => ReviewDiffHighlighting.HighlightAsync(
                _reviews, diff, blocks, null, token), token);
            token.ThrowIfCancellationRequested();
            foreach (var (block, spans) in highlight.Files)
            {
                // Spans index rows, so a file edited while it was highlighted keeps its own spans.
                if (ReferenceEquals(block.SourceLines, before[block]))
                {
                    block.Highlight = spans;
                }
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
        HighlightSemantically(document);
        if (DiffPane.IsVisible)
        {
            UpdateDiffStatus(document);
        }
    }

    private void UpdateDiffStatus(ReviewDocument document)
    {
        if (DiffStatusText(document) is { } text)
        {
            Status.Text = text;
        }
    }

    private string? DiffStatusText(ReviewDocument document)
    {
        if (!DocumentShown || document.Diff is not { } diff)
        {
            return null;
        }

        var origin = diff is { IsWorkingTree: true, Checkout.State: CheckoutState.Ahead } ? $"Working tree at {diff.LocalHead![..12]}, ahead of head {diff.Head[..12]}"
            : diff.HasLocalChanges ? $"Working tree with uncommitted changes · head {diff.Head[..12]}"
            : diff.IsLocalPatch ? $"Local checkout {diff.Head[..12]}" : "GitHub patch";
        var iterations = document.Current.Label.Length == 0 ? null : IterationsLabel(document.Current);
        var location = document.ActivePage.IsOverview ? $"{document.Files.Length:N0} changed files" : document.ActivePage.Path;
        return string.Join(" · ", new[] { document.ItemCheckout?.Notice, origin, iterations, location, document.VisitNotice, diff.Notice, document.ExpandNotice, document.HighlightNotice }
            .OfType<string>().Select(OneLine));
    }

    /// <summary>
    /// Loads an item in the background and displays it unless something newer replaced the load. Issues load in their
    /// own slot, since their pane can sit beside the pull request's, so neither cancels the other.
    /// </summary>
    private async Task LoadAsync<T>(string message, Func<CancellationToken, Task<T>> work, Action<T> display,
        Action? onFailure = null, Func<T, CancellationToken, Task>? afterDisplay = null, bool issueSlot = false,
        string? checkoutNotice = null, Func<bool>? showStatus = null, Action<string>? onErrorStatus = null)
    {
        if (issueSlot)
            CancelIssueLoad();
        else
            CancelLoad();
        using var load = new CancellationTokenSource();
        if (issueSlot)
            _issueLoad = load;
        else
            _load = load;
        bool Current() => (issueSlot ? _issueLoad : _load) == load;
        if (showStatus?.Invoke() != false)
            Status.Text = WithCheckoutNotice(message, checkoutNotice);
        SetLoading(true);
        try
        {
            var result = await Task.Run(() => work(load.Token), load.Token);
            if (Current())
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
            if (Current())
            {
                var failure = WithCheckoutNotice(error is GitHubAuthException ? "GitHub sign-in expired." : OneLine(error.Message),
                    checkoutNotice);
                if (showStatus?.Invoke() != false)
                    Status.Text = failure;
                onErrorStatus?.Invoke(failure);
                onFailure?.Invoke();
                if (error is GitHubAuthException auth)
                {
                    ShowAuthExpired(auth.Host);
                }
            }
        }
        finally
        {
            if (Current())
            {
                if (issueSlot)
                    _issueLoad = null;
                else
                    _load = null;
                SetLoading(_primaryRefresh is not null || _load is not null || _issueLoad is not null);
            }
        }
    }

    private void SetLoading(bool loading)
    {
        Loading.Opacity = loading ? 1 : 0;
        Loading.IsIndeterminate = loading;
    }

    // Bumped whenever the shown item changes, so slower opens started earlier can tell they've been superseded.
    private int _navigation;

    private void CancelLoad()
    {
        _navigation++;
        var previous = _load;
        _load = null;
        previous?.Cancel();
    }

    private CancellationTokenSource? _issueLoad;

    private void CancelIssueLoad()
    {
        var previous = _issueLoad;
        _issueLoad = null;
        previous?.Cancel();
    }

    private sealed record ReviewDocument(string Title, PullRequest Request, PullRequestDetails Details)
    {
        /// <summary>The pull request, under the name its repository has now if it's been renamed since it opened.</summary>
        public PullRequest Request { get; set; } = Request;
        /// <summary>
        /// GitHub's id for the repository the pull request was opened from, which keys its review state even if the
        /// repository is renamed while it's open.
        /// </summary>
        public GitHubRepositoryKey? StateKey { get; init; }

        /// <summary>The latest details; replaced when a write refreshes the conversation.</summary>
        public PullRequestDetails Details
        {
            get => _details;
            set
            {
                var previous = RangeIterations;
                _details = value;
                _iterations = null;
                _withWorkingTree = null;
                CarryIterations(previous);
            }
        }

        private PullRequestDetails _details = Details;

        /// <summary>
        /// Renumbers iteration state by commit after the details change, dropping iterations that no longer exist and
        /// marking newly pushed ones unseen.
        /// </summary>
        private void CarryIterations(IReadOnlyList<PullRequestIteration> previous)
        {
            var numbers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var iteration in Iterations)
                numbers.TryAdd(iteration.Commit, iteration.Number);
            var known = previous.Select(iteration => iteration.Commit).ToHashSet(StringComparer.OrdinalIgnoreCase);

            int? Map(int number) => number < 1 || number > previous.Count ? null
                : previous[number - 1].Commit == PullRequestIterations.WorkingTree ? Iterations.Count + 1
                : numbers.TryGetValue(previous[number - 1].Commit, out var mapped) ? mapped : null;

            var selected = SelectedIterations.Select(Map).OfType<int>().ToArray();
            SelectedIterations.Clear();
            SelectedIterations.UnionWith(selected);
            IterationAnchor = IterationAnchor is { } anchor ? Map(anchor) : null;
            UpdateReviewIterations();
            NewIterations = [.. NewIterations.Select(Map).OfType<int>(),
                .. previous.Count == 0 ? [] : Iterations.Where(iteration => !known.Contains(iteration.Commit)).Select(iteration => iteration.Number)];
        }
        public PullRequestConversation? Conversation { get; set; }
        public string? ConversationError { get; set; }
        public NewReviewComment? NewComment { get; set; }
        public HashSet<string> OpenReplies { get; } = new(StringComparer.Ordinal);

        /// <summary>Threads shown otherwise than they start: minimized open ones, and expanded resolved ones.</summary>
        public HashSet<string> ToggledThreads { get; } = new(StringComparer.Ordinal);
        public ReviewBrowserItem ActivePage { get; set; } = ReviewBrowserItem.Overview;
        public HashSet<string> Collapsed { get; } = new(StringComparer.Ordinal);
        public ReviewWorkspace? Workspace { get; set; }
        public ItemCheckout? ItemCheckout { get; init; }

        /// <summary>The directory the pull request opened in, to notice when its item or repository moves elsewhere.</summary>
        public string? CheckoutDirectory { get; init; }
        public IReadOnlyList<PullRequestIteration> Iterations => _iterations ??= PullRequestIterations.FromDetails(Details);
        private IReadOnlyList<PullRequestIteration>? _iterations;

        /// <summary>The iterations the bar offers, ending with uncommitted changes when the worktree has some.</summary>
        public IReadOnlyList<PullRequestIteration> RangeIterations => Diff is { HasLocalChanges: true }
            ? _withWorkingTree ??= PullRequestIterations.WithWorkingTree(Iterations) : Iterations;
        private IReadOnlyList<PullRequestIteration>? _withWorkingTree;

        /// <summary>The selected iteration numbers; empty selects the whole pull request.</summary>
        public SortedSet<int> SelectedIterations { get; } = [];
        public Dictionary<string, ReviewFileSet> FileSets { get; } = new(StringComparer.Ordinal) { [""] = new("", []) };
        public ReviewFileSet Current { get => _current ??= FileSets[""]; set => _current = value; }
        private ReviewFileSet? _current;
        public ReviewBrowserItem[] Files => Current.Files;
        public bool ShowAllFiles { get; set; }

        /// <summary>Keeps the review's checkout files from being edited (`\rt`).</summary>
        public bool IsReadOnly { get; set; }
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

        /// <summary>Whether the saved state has been read, so a visit's head can be saved without hiding the last one's.</summary>
        public bool StateRead { get; set; }

        /// <summary>The head last recorded as visited from this document.</summary>
        public string? VisitedHead { get; set; }

        /// <summary>Whether the head moved while another item was shown, so the files need reloading when it's back.</summary>
        public bool FilesStale { get; set; }
        public HashSet<int> NewIterations { get; set; } = [];
        public int? IterationAnchor { get; set; }
        public HashSet<int> ReviewIterations { get; set; } = [];

        /// <summary>The commit of the viewer's last submitted review, which <see cref="ReviewIterations"/> follow.</summary>
        public string? ReviewedCommit { get; set; }

        /// <summary>Selects the iterations after <see cref="ReviewedCommit"/>, so pushes and rewrites since then count.</summary>
        public void UpdateReviewIterations()
        {
            if (ReviewedCommit is not { } oid)
                return;

            ReviewIterations = [];
            if (string.Equals(oid, Details.Head, StringComparison.OrdinalIgnoreCase))
                ReviewIterationHint = "No commits since your last review.";
            else if (Iterations.FirstOrDefault(i => string.Equals(i.Commit, oid, StringComparison.OrdinalIgnoreCase)) is { } baseline)
            {
                ReviewIterations = [.. Iterations.Skip(baseline.Number).Select(i => i.Number)];
                ReviewIterationHint = $"Select {ReviewIterations.Count} new iteration(s) since your last review.";
            }
            else
                ReviewIterationHint = "Your last reviewed commit isn't in the available iteration history.";
        }
        public string ReviewIterationHint { get; set; } = "Looking up your last submitted review…";
        public string? VisitNotice { get; set; }

        /// <summary>The whole pull request's diff, which also locates its head for unchanged files.</summary>
        public PullRequestDiff? Diff
        {
            get => _diff;
            set
            {
                _diff = value;
                _withWorkingTree = null;
            }
        }

        private PullRequestDiff? _diff;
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
            // A type change can split one path into a deletion and an addition, and a selection can delete a file and
            // recreate it in a later run; the head side wins. Rows show their path on one line, so they're matched to
            // the listing by the head side's real path.
            var changed = new Dictionary<string, ReviewBrowserItem>(StringComparer.Ordinal);
            foreach (var file in files)
                if (file.Blocks.FirstOrDefault(block => ReviewDiffPaths.Change(block) != FileChange.Deleted) is { } head)
                    changed.TryAdd(ReviewDiffPaths.HeadPath(head) ?? file.Path, file);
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

        /// <summary>Whether each block that shows uncommitted changes knows how its lines map to the pull request head.</summary>
        public bool Anchored { get; set; }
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
