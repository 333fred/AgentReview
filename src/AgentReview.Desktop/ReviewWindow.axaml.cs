using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Automation;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AgentReview.Core;
using AgentReview.Core.Hotlist;
using AgentReview.Core.Layout;
using AgentReview.Desktop.Editor;

namespace AgentReview.Desktop;

public sealed partial class ReviewWindow : Window
{
    private readonly ReviewService _reviews;
    private readonly Core.FileWatching.FileWatchService _watchers;
    private readonly TimeProvider _time;
    private readonly BackgroundWork _work = new();
    private readonly List<Debounce> _debounces = [];
    private bool _debouncesDisposed;
    private ReviewWorkspace? _workspace;
    private readonly LatestOnly _load = new();
    private ReviewDocument? _shownReview;
    private readonly Dictionary<string, ReviewSnapshot> _reviewCache = new(WorkspaceStore.PathComparer);
    private static string? ReviewCacheKey(RepositoryRecord? repository, string? directory) =>
        repository?.GitHubIdentity is { } identity && directory is not null
            ? identity + "\n" + RepositoryRecord.NormalizePath(directory) : null;

    private void ForgetReviewCache(RepositoryRecord? repository, string? directory)
    {
        if (ReviewCacheKey(repository, directory) is { } key)
            _reviewCache.Remove(key);
    }
    private long _accessOrder;
    private bool _showDiffHint = true;

    public ReviewWindow() : this(null)
    {
    }

    public ReviewWindow(string? checkout)
        : this(checkout, HotlistRulesStore.CreateDefault())
    {
    }

    // The editor and the hotlist share one store, so a save is what the next load reads.
    private ReviewWindow(string? checkout, HotlistRulesStore hotlistRules)
        : this(checkout, new ReviewService(), WorkspaceCatalogStore.CreateDefault(), ReviewStateStore.CreateDefault(),
            MetadataCacheStore.CreateDefault(), layouts: WorkspaceLayoutStore.CreateDefault(),
            discovery: [NotificationsProvider.Create(TimeProvider.System, hotlistRules), new InsertionsProvider(InsertionProducts.CreateDefault())],
            hotlistRules: hotlistRules)
    {
    }

    internal ReviewWindow(string? checkout, ReviewService reviews, WorkspaceCatalogStore store,
        ReviewStateStore? reviewState = null, MetadataCacheStore? metadataCache = null, SessionCatalog? sessions = null,
        WorkspaceLayoutStore? layouts = null, Core.FileWatching.FileWatchService? watchers = null, TimeProvider? time = null,
        IReadOnlyList<IDiscoveryProvider>? discovery = null, HotlistRulesStore? hotlistRules = null)
    {
        _hotlistRules = hotlistRules ?? new HotlistRulesStore(Path.ChangeExtension(store.FilePath, ".hotlist-rules.json"));
        _reviews = reviews;
        _watchers = watchers ?? Core.FileWatching.FileWatchService.Shared;
        _time = time ?? TimeProvider.System;
        _sessionCatalog = sessions ?? SessionCatalog.CreateDefault();
        _store = store;
        _reviewState = reviewState ?? new ReviewStateStore(Path.ChangeExtension(store.FilePath, ".review-state.db"));
        _metadataCache = metadataCache ?? new MetadataCacheStore(Path.ChangeExtension(store.FilePath, ".cache.db"));
        _layouts = layouts ?? new WorkspaceLayoutStore(Path.ChangeExtension(store.FilePath, ".layouts.db"));
        using var statusVersion = _statusVersion.Begin();
        ReserveItemChange();
        InitializeComponent();
        InitializeDocking();
        InitializeDiscovery(discovery ?? PlaceholderDiscoveryProvider.BuiltIn);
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
        AddHandler(GotFocusEvent, (_, args) => _lastFocused = args.Source as Avalonia.Visual, RoutingStrategies.Bubble, handledEventsToo: true);

        Diff.HighlightRun = Chat.HighlightRun = OutputView.HighlightRun = GoTo.CodePreview.HighlightRun = _reviews.Run;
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
        Diff.LostFocus += (_, args) =>
        {
            if (args.Source == Diff)
                _composerFocus = null;
        };
        InitializeEditing();
        Closing += BeginClose;
        InitializeCodeServices();
        InitializeMonitoring();
        Chat.StatusChanged += message => Status.Text = message;
        UpdatePullRequestView();
        Closed += (_, _) =>
        {
            Prompt.Shutdown();
            CancelLoad();
            CancelIssueLoad();
            _viewerReviewLoad?.Cancel();
            _conversationLoad?.Cancel();
            CancelPrimaryRefresh();
            _navigation.Invalidate();
            _targetOpen.Invalidate();
            _itemChangeStatus.Invalidate();
            _authFlow?.Cancel();
            _sessionLoad?.Cancel();
            CancelTranscript();
            _debouncesDisposed = true;
            foreach (var debounce in _debounces)
                debounce.Dispose();
        };
        Opened += async (_, _) =>
        {
            using var busy = _work.Begin();
            var startup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _startupStoreActivity = startup.Task;
            await InitializeWorkspacesAsync(checkout, startup);
        };
    }

    /// <summary>Waits until all the work the window started has finished, then throws the first failure in it.</summary>
    internal Task IdleAsync() => _work.IdleAsync();

    private void Track(Task task) => _work.Track(task);

    private T Tracked<T>(T task) where T : Task
    {
        _work.Track(task);
        return task;
    }

    /// <summary>A debounce the window disposes when it closes.</summary>
    private Debounce Debounced(int milliseconds, Action tick)
    {
        var debounce = new Debounce(_time, _work, TimeSpan.FromMilliseconds(milliseconds), tick);
        // Debounces created lazily after the window closed are never armed.
        if (_debouncesDisposed)
            debounce.Dispose();
        else
            _debounces.Add(debounce);
        return debounce;
    }

    private async Task SwitchWorkspaceAsync(WorkspaceEntry? previous, WorkspaceEntry? target,
        bool preserveStatusAuthority = false, bool publishStatus = true)
    {
        if (_closing)
        {
            _workspaceSwitchDeferred = true;
            return;
        }
        if (_closed)
            return;
        ReserveNavigation(preserveStatusAuthority);
        // A cached listing that is still opening isn't kept, so returning lists the repository again.
        if (_workspace is not null && previous is { Directory: { } currentDirectory }
            && !IsOpeningPrimary(currentDirectory) &&
            _savedWorkspaces.Any(workspace => WorkspaceStore.PathComparer.Equals(workspace.Directory, currentDirectory)))
        {
            if (ReviewCacheKey(previous.Repository, currentDirectory) is { } key)
            _reviewCache[key] = new(
                _workspace, ItemTabs.SelectedItem is PullRequest selected && ReviewFor(selected.RepositoryIdentity) == _workspace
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
        UpdateFinishedItemFilter(ShownWorkspaceRecord?.HideFinishedItems == true);
        _workspaceSwitchedTo = target is not null;
        UpdateDestinationVisibility();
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
                LoadOtherRepositories();
                DisplayItemTabs();
                Track(LoadSessionsAsync(SessionRoots()));
                return;
            }

            Track(LoadSessionsAsync(SessionRoots()));
            await StartPrimaryAsync(target, publishStatus);
            return;
        }


        Track(LoadSessionsAsync(SessionRoots()));
        if (ReviewCacheKey(target.Repository, directory) is { } cacheKey && _reviewCache.TryGetValue(cacheKey, out var cached))
        {
            var preserveNotice = !publishStatus || _itemChangeStatusWorkspace == target.Id
                && _itemChangeStatusText is not null && _itemChangeStatusText == Status.Text;
            var preservedNotice = preserveNotice ? Status.Text : null;
            bool CanPublishResumedStatus() => publishStatus && (preservedNotice is null
                || _itemChangeStatusWorkspace != target.Id
                || _itemChangeStatusText != preservedNotice
                || Status.Text != preservedNotice);
            DisplayReview(cached.Workspace with { IsLive = false }, !preserveNotice);
            var revalidation = RefreshRepositoryItemsAsync(publishSuccess: !preserveNotice);
            Track(revalidation);
            ItemTabs.SelectedItem = ItemTabs.Items.OfType<PullRequest>().FirstOrDefault(request =>
                request.Number == cached.RequestNumber
                && request.RepositoryIdentity == cached.Workspace.RepositoryIdentity);
            if (cached.Document is { } document && UsesSameCheckout(document.Request, document.ItemCheckout, document.CheckoutDirectory))
            {
                DisplayPullRequest(document, !preserveNotice, deferConversationUntilVerified: true);
                SelectItemTab(document.Request);
                Diff.RestoreCursor(cached.Cursor);
                RecordCurrentVisit();
                if (publishStatus && ReviewVisible)
                {
                    RestoreStatusAuthority(document.StateReadRestorable ? document.StateReadStatus : null,
                        preserveItemChangeNotice: preserveNotice);
                    if (document.StateRead == ReviewStateRead.Settled && _reviewStatusAuthority.IsCurrent)
                        UpdateDiffStatus(document);
                }
                var returnStatus = CaptureStatus();
                if (document.FilesStale || document.Current.Loaded && (!document.Current.Expanded || !document.Highlighted)
                    || !document.Current.Loaded && document.Diff is not null)
                {
                    await revalidation;
                    if (_shownReview != document || _activeWorkspaceId != target.Id
                        || ReviewFor(document.Workspace?.RepositoryIdentity) is not { IsLive: true })
                        return;
                }
                if (document.FilesStale)
                {
                    await RefreshReviewFilesAsync(document, CanPublishResumedStatus);
                }
                else if (document.Current.Loaded && (!document.Current.Expanded || !document.Highlighted))
                {
                    await RunLoadAsync("Highlighting diff...", document.Origin, (load, authority) =>
                        FinishFileSetAsync(document, document.Current, load.Token, authority),
                        statusAuthority: CaptureStatus(CanPublishResumedStatus));
                }
                else if (!document.Current.Loaded && document.Diff is not null)
                {
                    await SelectIterationsAsync(document, CaptureStatus(CanPublishResumedStatus));
                }
                if (publishStatus && returnStatus.IsCurrent)
                    ShowReviewStateError(document);
            }
        }
        else
        {
            await StartPrimaryAsync(target, publishStatus);
        }
    }

    private async void RefreshWorkspaceItems(object? sender, RoutedEventArgs args)
    {
        using var busy = _work.Begin();
        if (_activeWorkspace is not null)
            await Task.WhenAll(RefreshRepositoryItemsAsync(), LoadSessionsAsync(SessionRoots()));
    }

    private Task RefreshRepositoryItemsAsync(bool publishSuccess = true)
    {
        var directory = _activeWorkspace?.Directory;
        var opening = _openingPrimary;
        var openingForActiveWorkspace = opening is { } current && !current.Task.IsCompleted
            && directory is not null && current.Directory is { } openingDirectory
            && WorkspaceStore.PathComparer.Equals(openingDirectory, directory);
        var continuesOpening = _workspace is null || openingForActiveWorkspace;
        var task = RefreshRepositoryItemsCoreAsync(publishSuccess);
        PrimaryListingTask = task;
        if (continuesOpening)
            _openingPrimary = new(directory, task);
        return task;
    }

    private bool IsOpeningPrimary(string? directory) =>
        directory is not null && _openingPrimary is { } opening && !opening.Task.IsCompleted
            && opening.Directory is { } openingDirectory
            && WorkspaceStore.PathComparer.Equals(openingDirectory, directory);

    private async Task RefreshRepositoryItemsCoreAsync(bool publishSuccess)
    {
        MarkPinnedDetailsForRefresh();
        RefreshOtherRepositories();
        if (_workspace is null)
        {
            if (_activeWorkspace is { } shown && (shown.Directory is not null || shown.Repository?.Slug is not null))
                await LoadPrimaryAsync(shown);
            return;
        }

        if (_activeWorkspace?.Repository is not { GitHubIdentity: not null } repository)
            return;
        var directory = _activeWorkspace.Directory;
        _workspace = _workspace with { IsLive = false };
        DisplayItemTabs();
        using var load = _primary.Begin();
        var navigation = _navigation.Capture();
        var status = _itemChangeStatus.Capture();
        var statusNavigation = _statusNavigation.Capture();
        try
        {
            var source = await Task.Run(() => _reviews.VerifyRepositoryAsync(repository, directory, load.Token), load.Token);
            var applied = false;
            if (!load.TryApply(() =>
            {
                if (_workspace is { } current && current.RepositoryIdentity == source.RepositoryIdentity)
                {
                    _workspace = source with { PullRequests = current.PullRequests, Issues = current.Issues };
                    DisplayItemTabs();
                    UpdateVerifiedRepositoryDisplay(source);
                    ResumeVerifiedConversation(source);
                    Track(RecordRepositoryNameAsync(repository.Id, source));
                    applied = true;
                }
            }) || !applied)
                return;

            await Task.WhenAll(
                RefreshListAsync(load, navigation, status, statusNavigation, source, "pull requests", publishSuccess,
                    async (workspace, token) => (await _reviews.ListPullRequestsAsync(workspace.Directory, workspace.Repository, token))
                        .Select(item => item with { RepositoryIdentity = workspace.RepositoryIdentity }).ToArray(),
                    (workspace, items) => workspace with { PullRequests = items }),
                RefreshListAsync(load, navigation, status, statusNavigation, source, "issues", publishSuccess,
                    async (workspace, token) => (await _reviews.ListIssuesAsync(workspace.Directory, workspace.Repository, token))
                        .Select(item => item with { RepositoryIdentity = workspace.RepositoryIdentity }).ToArray(),
                    (workspace, items) => workspace with { Issues = items }));
        }
        catch (OperationCanceledException) when (load.Token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is CommandException or IOException or JsonException or UnauthorizedAccessException)
        {
            load.TryApply(() =>
            {
                if (navigation.IsCurrent && status.IsCurrent && statusNavigation.IsCurrent)
                    Status.Text = $"Couldn't refresh repository: {OneLine(error.Message)}";
                if (error is GitHubAuthException auth)
                    ShowAuthExpired(auth.Host);
            });
        }
        finally
        {
            load.TryApply(() => SetLoading(_load.IsRunning || _issueLoad.IsRunning));
        }
    }

    private async Task RefreshListAsync<T>(LatestOnly.Lease load, LatestOnly.Stamp navigation, LatestOnly.Stamp status,
        LatestOnly.Stamp statusNavigation, ReviewWorkspace source, string noun, bool publishSuccess,
        Func<ReviewWorkspace, CancellationToken, Task<T>> fetch, Func<ReviewWorkspace, T, ReviewWorkspace> update)
    {
        try
        {
            var items = await Task.Run(() => fetch(source, load.Token), load.Token);
            load.TryApply(() =>
            {
                if (_workspace is not { IsLive: true } current || current.RepositoryIdentity != source.RepositoryIdentity
                    || !WorkspaceStore.PathComparer.Equals(current.Directory, source.Directory))
                    return;
                var authority = _primary.Capture();
                _workspace = Observe(update(current, items));
                DisplayItemTabs();
                if (!authority.IsCurrent)
                    return;
                CacheListing(_activeWorkspace?.Directory, _workspace, () => authority.IsCurrent && navigation.IsCurrent
                    && status.IsCurrent && statusNavigation.IsCurrent);
                if (publishSuccess && navigation.IsCurrent && status.IsCurrent && statusNavigation.IsCurrent && !ShowingDocumentStatus)
                    UpdateReviewStatus();
                ClearAuthExpired(current.Repository);
            });
        }
        catch (OperationCanceledException) when (load.Token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is CommandException or IOException or JsonException or UnauthorizedAccessException)
        {
            load.TryApply(() =>
            {
                var message = error is GitHubAuthException
                    ? $"Couldn't refresh {noun}: GitHub sign-in expired."
                    : $"Couldn't refresh {noun}: {OneLine(error.Message)}";
                var notice = _showingIssue ? _shownIssueCheckout?.Notice
                    : DocumentShown ? (_openingReview?.Checkout ?? _shownReview?.ItemCheckout)?.Notice : null;
                if (navigation.IsCurrent && status.IsCurrent && statusNavigation.IsCurrent)
                    Status.Text = WithCheckoutNotice(message, notice);
                if (error is GitHubAuthException auth)
                    ShowAuthExpired(auth.Host);
            });
        }
    }

    /// <summary>Lists the other repositories again. Their current items stay visible until the new lists arrive.</summary>
    private void RefreshOtherRepositories()
    {
        foreach (var id in _otherSources.Keys.Where(id => !_otherLoading.ContainsKey(id)).ToArray())
        {
            if (_catalog.FindRepository(id) is { } repository)
            {
                if (_otherReviews.TryGetValue(id, out var previous))
                    _otherReviews[id] = previous with { IsLive = false };
                StartOtherRepository(repository, (_otherLoad ??= new()).Token);
            }
        }

        LoadOtherRepositories();
    }

    private void ResetReview()
    {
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

    private void DisplayReview(ReviewWorkspace workspace, bool updateStatus = true)
    {
        _workspace = workspace;
        DisplayItemTabs();
        UpdateRepositoryLabel(workspace);
        RemoteBadge.Text = workspace.HasCheckout ? workspace.Remote.ToUpperInvariant() : "GITHUB";
        if (updateStatus && !ShowingDocumentStatus)
            UpdateReviewStatus();
        ClearAuthExpired(workspace.Repository);
        LoadOtherRepositories();
    }

    private void UpdateRepositoryLabel(ReviewWorkspace workspace)
    {
        RepositoryLabel.Text = OtherRepositories() is { Length: > 0 } others
            ? $"{workspace.Repository} and {others.Length} more"
            : workspace.HasCheckout ? workspace.Repository : $"{workspace.Repository} · no local checkout";
    }

    private void UpdateVerifiedRepositoryDisplay(ReviewWorkspace source)
    {
        if (_workspace?.RepositoryIdentity == source.RepositoryIdentity)
            UpdateRepositoryLabel(source);
        if (_shownReview?.Request.RepositoryIdentity == source.RepositoryIdentity)
            ReviewOverview.UpdateRepositoryName(source.Repository);
    }

    private void UpdateReviewStatus()
    {
        var notices = RepositoryCheckoutNotices();
        if (_workspace is { } workspace)
        {
            var reviews = _otherReviews.Values.Prepend(workspace).ToArray();
            Status.Text = _reviewSummary = WithCheckoutNotice($"{reviews.Sum(review => review.PullRequests.Count)} open pull requests · "
                + $"{reviews.Sum(review => review.Issues.Count)} open issues"
                + (reviews.Length > 1 ? $" in {reviews.Length} repositories" : ""), notices);
        }
        else if (notices is not null)
            Status.Text = notices;
    }

    /// <summary>The last listing summary shown, which an item change's message may replace again.</summary>
    private string? _reviewSummary;

    private static string OneLine(string message) => message.ReplaceLineEndings(" ");

    private sealed record OpeningReview(PullRequest Request, ItemCheckout? Checkout, string? Directory);
    private OpeningReview? _openingReview;
    private string? _reviewLoadStatus;

    internal async Task OpenPullRequestAsync(ReviewWorkspace workspace, PullRequest request, LoadOrigin origin,
        bool activate = true, bool foreground = true, StatusAuthority? statusAuthority = null)
    {
        var subject = origin.Subject;
        if (request.RepositoryIdentity != workspace.RepositoryIdentity
            || ReviewFor(workspace.RepositoryIdentity) is not { IsLive: true } current)
        {
            if (statusAuthority?.IsCurrent != false && (activate || DocumentShown))
                Status.Text = "Refresh this repository successfully before opening its cached pull requests.";
            return;
        }
        workspace = workspace with
        {
            Repository = current.Repository,
            Remote = workspace.HasCheckout && current.HasCheckout
                && WorkspaceStore.PathComparer.Equals(RepositoryRecord.NormalizePath(workspace.Directory),
                    RepositoryRecord.NormalizePath(current.Directory)) ? current.Remote : "",
            IsLive = true,
        };
        if (foreground)
            ReserveNavigation();
        var checkout = ResolveItemCheckout(request);
        var checkoutDirectory = CheckoutDirectory(request, checkout);
        var title = $"#{request.Number} {request.Title}";
        ClearPullRequest();
        var opening = _openingReview = new(request, checkout, checkoutDirectory);
        var loading = $"Loading pull request #{request.Number}...";
        if (statusAuthority?.IsCurrent != false)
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
        await RunLoadAsync(loading, origin, async (load, authority) =>
        {
            var (applied, document) = await FetchAsync(load, async token =>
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
                // A target's tab starts as the page listed it, so it takes the pull request's state from its details.
                var shown = subject is null ? request : request with { State = details.State, IsDraft = details.IsDraft };
                return new ReviewDocument(title, shown, details, origin) { Workspace = source, ItemCheckout = checkout, CheckoutDirectory = checkoutDirectory };
            }, document =>
            {
                DisplayPullRequest(document, _reviewStatusAuthority.IsCurrent);
                if (subject?.View is { Item: PullRequest listed } view && _target == view
                    && listed.Number == request.Number && listed.RepositoryIdentity == request.RepositoryIdentity)
                {
                    view.Item = document.Request;
                    DisplayItemTabs();
                }
                if (document.Workspace!.RepositoryIdentity is { } identity)
                {
                    if (ReviewVisible)
                        RecordVisitHead(document, identity);
                    else
                        ObserveDocumentHead(document, identity);
                }
                Track(LoadReviewStateAsync(document, _reviewStatusAuthority));
                if (activate && DocumentShown)
                    FocusList(ReviewFiles);
            });
            if (applied && authority.IsCurrent)
                await Task.WhenAll(LoadReviewFilesAsync(document.Workspace!, request.Number, document, load.Token, authority),
                    LoadViewerReviewAsync(document.Workspace!, document));
        }, onFailure: () =>
        {
            if (_shownReview is null)
            {
                DiffHint.Text = "Couldn't load the pull request.";
            }
            else if (_shownReview.Diff is null)
            {
                _shownReview.FileSets[""].State = FileSetState.Failed;
                UpdateReviewFiles();
            }
        }, checkoutNotice: checkout?.Notice,
            showStatus: () => DocumentShown, onErrorStatus: failure =>
            {
                _reviewLoadStatus = failure;
            }, statusAuthority: statusAuthority, itemLoad: true);
        // A failed open keeps its request, so choosing a working checkout for it tries again.
        if (ReferenceEquals(_openingReview, opening) && _shownReview is not null)
            _openingReview = null;
    }

    /// <summary>The checkout with its GitHub remote, or as it was when it has none to fetch from.</summary>
    private async Task<ReviewWorkspace> WithRemoteAsync(ReviewWorkspace workspace, CancellationToken token)
    {
        return await _reviews.UseCheckoutAsync(workspace, RepositoryRecord.NormalizePath(workspace.Directory), token);
    }

    private async Task LoadReviewFilesAsync(
        ReviewWorkspace workspace, int number, ReviewDocument document, CancellationToken token, LatestOnly.Stamp authority,
        (string? Path, bool Reopen) reopen = default)
    {
        workspace = CurrentLive(workspace);
        var key = StateKey(document);
        var details = document.Details;
        var whole = document.FileSets[""];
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
        if (!authority.IsCurrent || _shownReview != document || !ReferenceEquals(document.FileSets.GetValueOrDefault(""), whole)
            || details.Head != document.Details.Head || details.Base != document.Details.Base)
            return;
        // Review state is shared by every workspace, so it only remembers a checkout that automatic discovery would accept.
        if (diff.Checkout is { State: not CheckoutState.Elsewhere } found && found.FollowsPullRequest(details) && key is not null
            && !string.Equals(found.Path, remembered, StringComparison.OrdinalIgnoreCase))
            QueueReviewStateWrite(store => store.SetCheckout(key, number, found.Path));
        document.Workspace = workspace;
        document.Diff = diff;
        document.Fingerprints = fingerprints;
        if (_shownReview == document)
            ReconcileMonitors();
        whole.Files = files;
        whole.Runs = [(diff, files.Select(file => file.Block).OfType<DiffBlock>().ToArray())];
        whole.State = FileSetState.Ready;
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
            ShowFileSet(document, reopen.Path, _reviewStatusAuthority.IsCurrent);
        }
        else
        {
            UpdateReviewFiles();
        }

        Track(EnsureAllFilesAsync(document));
        UpdateHeaderControls();
        if (DiffPane.IsVisible && _reviewStatusAuthority.IsCurrent)
        {
            UpdateDiffStatus(document);
        }

        await FinishFileSetAsync(document, whole, token, authority);
    }

    /// <summary>Expands and then highlights a file set's diffs, resuming whichever step an earlier load didn't finish.</summary>
    private async Task FinishFileSetAsync(ReviewDocument document, ReviewFileSet set, CancellationToken token,
        LatestOnly.Stamp authority)
    {
        if (!set.Loaded || !CurrentFileSet(document, set, authority))
        {
            return;
        }

        var details = document.Details;
        if (!set.Expanded && document.Workspace is { } workspace)
        {
            await ExpandReviewFilesAsync(workspace, document, set, token, authority);
        }

        if (!set.Highlighted && CurrentFileSet(document, set, authority)
            && details.Head == document.Details.Head && details.Base == document.Details.Base)
        {
            await HighlightDiffAsync(document, set, token, authority);
        }
    }

    private bool CurrentFileSet(ReviewDocument document, ReviewFileSet set, LatestOnly.Stamp authority) =>
        authority.IsCurrent && _shownReview == document && ReferenceEquals(document.FileSets.GetValueOrDefault(set.Label), set);

    private async Task ExpandReviewFilesAsync(
        ReviewWorkspace workspace, ReviewDocument document, ReviewFileSet set, CancellationToken token, LatestOnly.Stamp authority)
    {
        workspace = CurrentLive(workspace);
        var details = document.Details;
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
        if (!CurrentFileSet(document, set, authority)
            || details.Head != document.Details.Head || details.Base != document.Details.Base)
            return;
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
            Track(AttachEditableFileAsync(document, document.ActivePage));
        }

        if (_shownReview == document && document.Current == set && DiffPane.IsVisible && _reviewStatusAuthority.IsCurrent)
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
        _deferredConversation = null;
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

    private void DisplayPullRequest(ReviewDocument document, bool updateStatus = true, bool deferConversationUntilVerified = false)
    {
        _shownReview = document;
        _showDiffHint = false;
        SetDocumentTitle(document.Title);
        DiffHint.IsVisible = false;
        ReviewBrowser.IsVisible = true;
        ReviewFileSearch.Text = document.Filter;
        UpdateReviewBrowserHeading(document);
        Track(EnsureAllFilesAsync(document));
        ShowOverview(document);
        if (deferConversationUntilVerified && ReviewFor(document.Request.RepositoryIdentity) is not { IsLive: true })
        {
            _conversationLoad?.Cancel();
            _conversationLoad = null;
            _deferredConversation = (document, _activeWorkspaceId);
        }
        else
        {
            _deferredConversation = null;
            Track(LoadConversationAsync(document));
        }
        UpdateReviewFiles();
        DisplayReviewPage(document, updateStatus);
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

        var reopenActivePage = document.ActivePage == page;
        var reviewNavigationWasCurrent = reopenActivePage && _reviewStatusAuthority.IsNavigationCurrent;
        var stateReadNavigationWasCurrent = reopenActivePage
            && document is { StateReadStatus: { } stateReadStatus, StateReadRestorable: true }
            && stateReadStatus.IsNavigationCurrent;
        var focusDocument = RevealDocument();
        if (reopenActivePage)
        {
            var statusNavigation = _statusNavigation.Capture();
            if (reviewNavigationWasCurrent)
                _reviewStatusAuthority.RestoreNavigation(statusNavigation);
            if (stateReadNavigationWasCurrent)
                document.StateReadStatus?.RestoreNavigation(statusNavigation);
        }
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

    private void DisplayReviewPage(ReviewDocument document, bool updateStatus = true)
    {
        _composerFocus = null;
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
            Track(AttachEditableFileAsync(document, document.ActivePage));
            HighlightSemantically(document);
        }
        else if (!document.ActivePage.IsOverview)
        {
            Track(ShowUnchangedFileAsync(document, document.ActivePage));
        }

        UpdatePullRequestView();
        UpdateFileTitle();
        if (updateStatus)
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
            Track(HighlightShownDiffAsync(blocks));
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

    private async Task HighlightDiffAsync(ReviewDocument document, ReviewFileSet set, CancellationToken token,
        LatestOnly.Stamp authority)
    {
        var details = document.Details;
        string? notice = null;
        foreach (var (diff, blocks) in set.Runs)
        {
            var before = blocks.ToDictionary(block => block, block => block.SourceLines);
            var highlight = await Task.Run(() => ReviewDiffHighlighting.HighlightAsync(
                _reviews, diff, blocks, null, token), token);
            token.ThrowIfCancellationRequested();
            if (!CurrentFileSet(document, set, authority)
                || details.Head != document.Details.Head || details.Base != document.Details.Base)
                return;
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
        if (DiffPane.IsVisible && _reviewStatusAuthority.IsCurrent)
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
    private async Task RunLoadAsync(string message, LoadOrigin origin, Func<LatestOnly.Lease, LatestOnly.Stamp, Task> run,
        Action? onFailure = null, bool issueSlot = false,
        string? checkoutNotice = null, Func<bool>? showStatus = null, Action<string>? onErrorStatus = null,
        StatusAuthority? statusAuthority = null, bool itemLoad = false)
    {
        var slot = issueSlot ? _issueLoad : _load;
        using var load = slot.Begin();
        var subject = origin.Subject;
        var navigation = _targetNavigation;
        var authority = slot.Capture();
        var status = statusAuthority ?? CaptureStatus();
        if (!issueSlot)
        {
            _reviewStatusAuthority = status;
            _reviewStatusRestorable = status.IsCurrent;
        }
        else
        {
            _issueStatusAuthority = status;
            _issueStatusRestorable = status.IsCurrent;
        }
        if (status.IsCurrent && showStatus?.Invoke() != false)
            Status.Text = WithCheckoutNotice(message, checkoutNotice);
        SetLoading(true);
        try
        {
            await run(load, authority);
        }
        catch (OperationCanceledException) when (load.Token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is CommandException or IOException or JsonException or UnauthorizedAccessException)
        {
            load.TryApply(() =>
            {
                // A load in a target view is described only by its subject, and not at all once that view is gone.
                var described = subject is not null ? DescribeTargetFailure(subject, error)
                    : error is GitHubAuthException ? "GitHub sign-in expired." : OneLine(error.Message);
                if (described is null)
                    return;
                if (subject is not null && itemLoad)
                    _targetLoadFailure = (subject.View, navigation, described);
                var failure = WithCheckoutNotice(described, checkoutNotice);
                if (status.IsCurrent && showStatus?.Invoke() != false)
                    Status.Text = failure;
                onErrorStatus?.Invoke(failure);
                onFailure?.Invoke();
                if (error is GitHubAuthException auth)
                {
                    ShowAuthExpired(auth.Host);
                }
            });
        }
        finally
        {
            load.TryApply(() => SetLoading(_primary.IsRunning || (issueSlot ? _load.IsRunning : _issueLoad.IsRunning)));
        }
    }

    private static async Task<(bool Applied, T Result)> FetchAsync<T>(LatestOnly.Lease load,
        Func<CancellationToken, Task<T>> work, Action<T> display)
    {
        var result = await Task.Run(() => work(load.Token), load.Token);
        return (load.TryApply(() => display(result)), result);
    }

    private void SetLoading(bool loading)
    {
        Loading.Opacity = loading ? 1 : 0;
        Loading.IsIndeterminate = loading;
    }

    private readonly LatestOnly _navigation = new();
    private readonly LatestOnly _statusNavigation = new();
    private readonly LatestOnly _statusVersion = new();
    private StatusAuthority _reviewStatusAuthority = new(default, default, default);
    private bool _reviewStatusRestorable;
    private StatusAuthority? _issueStatusAuthority;
    private bool _issueStatusRestorable;

    internal sealed class StatusAuthority(
        LatestOnly.Stamp navigation, LatestOnly.Stamp itemChange, LatestOnly.Stamp statusVersion, Func<bool>? canPublish = null)
    {
        private LatestOnly.Stamp Navigation { get; set; } = navigation;
        private LatestOnly.Stamp ItemChange { get; set; } = itemChange;
        private LatestOnly.Stamp StatusVersion { get; set; } = statusVersion;

        public bool IsItemChangeCurrent => ItemChange.IsCurrent;
        public bool IsNavigationCurrent => Navigation.IsCurrent;
        public bool IsCurrentExceptItemChange => Navigation.IsCurrent && StatusVersion.IsCurrent
            && canPublish?.Invoke() != false;
        public bool IsCurrent => Navigation.IsCurrent && ItemChange.IsCurrent && StatusVersion.IsCurrent
            && canPublish?.Invoke() != false;

        public void RestoreNavigation(LatestOnly.Stamp navigation) => Navigation = navigation;
        public void RestoreItemChange(LatestOnly.Stamp itemChange) => ItemChange = itemChange;
        public void RestoreStatusVersion(LatestOnly.Stamp statusVersion) => StatusVersion = statusVersion;
        public StatusAuthority Fork() => new(Navigation, ItemChange, StatusVersion, canPublish);
        public StatusAuthority ForkForReload() => new(Navigation, ItemChange, StatusVersion);
    }

    private StatusAuthority CaptureStatus(Func<bool>? canPublish = null) =>
        new(_statusNavigation.Capture(), _itemChangeStatus.Capture(), _statusVersion.Capture(), canPublish);

    private void RestoreStatusAuthority(StatusAuthority? authority, StatusAuthority? other = null,
        bool preserveItemChangeNotice = true, bool restoreStatusVersion = false)
    {
        if (authority is null && other is null || preserveItemChangeNotice && _itemChangeStatusText == Status.Text)
            return;
        using var request = _statusNavigation.Begin();
        var navigation = _statusNavigation.Capture();
        var itemChange = _itemChangeStatus.Capture();
        authority?.RestoreNavigation(navigation);
        authority?.RestoreItemChange(itemChange);
        if (restoreStatusVersion)
            authority?.RestoreStatusVersion(_statusVersion.Capture());
        other?.RestoreNavigation(navigation);
        other?.RestoreItemChange(itemChange);
        if (restoreStatusVersion)
            other?.RestoreStatusVersion(_statusVersion.Capture());
    }

    private LatestOnly.Stamp ReserveNavigation(bool paneSwitch = false)
    {
        using var request = _navigation.Begin();
        if (!paneSwitch)
            InvalidateStatusNavigation();
        return _navigation.Capture();
    }

    private void InvalidateStatusAuthority()
    {
        InvalidateStatusNavigation();
        using var version = _statusVersion.Begin();
    }

    private void InvalidateStatusNavigation()
    {
        using var request = _statusNavigation.Begin();
    }

    private void CancelLoad()
    {
        _load.Invalidate();
    }

    private readonly LatestOnly _issueLoad = new();

    private void CancelIssueLoad()
    {
        _issueLoad.Invalidate();
    }

    private sealed class ReviewDocument(string title, PullRequest request, PullRequestDetails details, LoadOrigin origin)
    {
        public string Title { get; } = title;
        /// <summary>Where the pull request was opened, which its later loads are worded for.</summary>
        public LoadOrigin Origin { get; } = origin;
        public PullRequest Request { get; } = request;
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

        private PullRequestDetails _details = details;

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

        /// <summary>
        /// The diff line <see cref="NewComment"/>'s card last showed on, or was asked for before it first showed, which
        /// places the card while edits await matching and its line can't be mapped.
        /// </summary>
        public int? NewCommentShownLine { get; set; }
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
        public ReviewStateRead StateRead { get; set; }
        public StatusAuthority? StateReadStatus { get; set; }
        public bool StateReadRestorable { get; set; }
        public string? StateReadError { get; set; }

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

    private enum ReviewStateRead { NotStarted, Reading, Settled }
    private enum FileSetState { Pending, Ready, Failed }

    /// <summary>The changed files of one iteration selection, each run diffed against its own revisions.</summary>
    private sealed class ReviewFileSet(string label, IReadOnlyList<IterationRange> ranges)
    {
        /// <summary>The selection's iteration label, such as "2, 4–5", or empty for the whole pull request.</summary>
        public string Label { get; } = label;
        public IReadOnlyList<IterationRange> Ranges { get; } = ranges;
        public ReviewBrowserItem[] Files { get; set; } = [];
        public IReadOnlyList<(PullRequestDiff Diff, IReadOnlyList<DiffBlock> Blocks)> Runs { get; set; } = [];
        public ReviewBrowserItem[]? AllFiles { get; set; }
        public FileSetState State { get; set; }
        public bool Loaded => State == FileSetState.Ready;
        public bool Failed => State == FileSetState.Failed;
        public bool Expanded { get; set; }

        /// <summary>Whether each block that shows uncommitted changes knows how its lines map to the pull request head.</summary>
        public bool Anchored { get; set; }
        public bool Highlighted { get; set; }
        public string? ExpandNotice { get; set; }
        public string? HighlightNotice { get; set; }
    }

    private sealed record ReviewSnapshot(ReviewWorkspace Workspace, int? RequestNumber, ReviewDocument? Document,
        (int Block, int Row) Cursor, long AccessOrder);

}
