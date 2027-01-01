using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using AgentReview.Core;
using AgentReview.Core.Hotlist;
using AgentReview.Core.Notifications;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgentReview.Desktop;

/// <summary>
/// One notification row, with its text prepared off the UI thread. How long ago it was updated is shown when the row is
/// built, so unchanged rows stay equal and the list isn't rebuilt as time passes.
/// </summary>
/// <param name="Handoff">Adding the thread's subject to a workspace: under way, or how it ended.</param>
internal sealed record NotificationItem(NotificationRow Row, string Reason, string? Status, NotificationHandoff? Handoff = null);

internal sealed record NotificationHandoff(string Text, bool Pending, bool Failed);

/// <param name="AccountEpoch">The session's account change the rows belong to.</param>
/// <param name="Hotlist">The hotlist loaded with the rows, when the page has one.</param>
internal sealed record NotificationsSnapshot(ImmutableArray<NotificationItem> Items, long AccountEpoch, HotlistPart? Hotlist = null)
    : DiscoverySnapshot
{
    /// <summary>Whether a list showing this snapshot may be updated in place to <paramref name="rows"/>.</summary>
    public bool Accepts(NotificationsSnapshot rows) => rows.AccountEpoch == AccountEpoch;

    public bool SameRows(NotificationsSnapshot other) => Accepts(other) && Items.SequenceEqual(other.Items) && Equals(Hotlist, other.Hotlist);

    // The page says itself that nothing is unread, which is clearer than the generic empty text.
    public override bool IsEmpty => false;
}

/// <summary>What the hotlist needs: a session over read and unread threads, the lookups, and the saved rules.</summary>
internal sealed record HotlistSources(NotificationSession Session, GitHubHotlistClient Client, Func<HotlistRulesLoad> Rules);

/// <summary>The hotlist as last loaded, or the last success with why it couldn't be refreshed.</summary>
/// <param name="Epoch">The hotlist session's account change the result belongs to.</param>
internal sealed record HotlistPart(HotlistResult? Result, long Epoch, DateTimeOffset? LoadedAt, string? Error)
{
    /// <summary>The rules the result was loaded under.</summary>
    public string? Rules { get; init; }

    /// <summary>How many times rules had been saved in the app before they were read for the result.</summary>
    public long Saves { get; init; }

    // A refresh that found the same hotlist keeps the page as it is; when it's current, its age isn't shown.
    public bool Equals(HotlistPart? other) => other is not null && Error == other.Error && Epoch == other.Epoch && Rules == other.Rules && Saves == other.Saves
        && (Error is null || LoadedAt == other.LoadedAt) && Signature().SequenceEqual(other.Signature());

    public override int GetHashCode() => HashCode.Combine(Error, Epoch);

    private IEnumerable<string> Signature() => Result is not { } result ? [] :
        result.Evaluation.Entries.Select(entry => $"{Describe(result, entry.Group)}|{entry.Group.Unread}|{entry.MentionedUnreviewed}")
            .Concat(result.Evaluation.Unresolved.Select(entry => $"{Describe(result, entry.Group)}|{result.Reason(entry)}"));

    private static string Describe(HotlistResult result, HotlistGroup group) =>
        $"{group.Key}|{group.Newest.ThreadId}|{group.UpdatedAt:O}|{result.Threads[group.Newest.ThreadId].Title}";
}

/// <summary>
/// The GitHub.com unread notifications of the account gh signs in as. One credential is used for each visit to the
/// page, so a renewed sign-in takes effect the next time the page is shown, or on retry after a sign-in or permission failure.
/// </summary>
internal sealed class NotificationsProvider(GitHubCredentialSource credentials, NotificationSession session, TimeProvider time,
    TaskScheduler? preparation = null, HotlistSources? hotlist = null)
    : DiscoveryProvider<NotificationsSnapshot>
{
    internal const string NoSignInMessage = "Couldn't mark as read: the GitHub sign-in isn't available. Reload notifications.";

    /// <summary>
    /// The room under the filter that the hotlist and the inbox keep however short the window: what they have below the
    /// unfiltered filter at the window's minimum size, so the page scrolls there before either list loses a row.
    /// </summary>
    private const double MinimumListsHeight = 175;

    /// <summary>The page the app ships, signed in as gh is on this computer.</summary>
    internal static NotificationsProvider Create(TimeProvider time, HotlistRulesStore rules)
    {
        var client = new GitHubNotificationsClient();
        return new(new GitHubCredentialSource(), new NotificationSession(new NotificationFeed(client), client), time, hotlist:
            new(new NotificationSession(new NotificationFeed(client, all: true), client), new GitHubHotlistClient(client), rules.Load));
    }

    private readonly Lock _lock = new();
    private (long Epoch, long Visit) _bound = (-1, -1);
    private Task<GitHubCredential>? _credential;
    private long _generation;
    private int _failures;
    private NotificationsSnapshot? _last;
    // The latest-started hotlist load that succeeded, so one that finishes later than a newer one can't replace it.
    private (long Start, long Account, string? Rules, HotlistPart? Part) _hotlistLast;
    private long _hotlistStarts;
    // What each shown list was last updated to, by the snapshot it was created from.
    private readonly ConditionalWeakTable<NotificationsSnapshot, Synced> _synced = new();
    // Handoffs belong to the thread and the item it was about, within one account, never to a row's place in the list.
    private readonly Dictionary<HandoffKey, NotificationHandoff> _handoffs = [];
    // The query typed on the page, for the account change it was typed in. Only the UI thread uses it.
    private (long AccountEpoch, string Text) _query = (-1, "");
    // The page's minimum as last measured, with the account and query it was measured for. Only the UI thread uses it.
    private (long AccountEpoch, string Query, double Height)? _pageMinimum;

    /// <summary>Raised on the UI thread when a handoff starts or ends.</summary>
    private event Action? HandoffsChanged;

    /// <summary>Raised after each hotlist load, so a hotlist kept as it was still shows how old its results are now.</summary>
    private event Action? HotlistLoaded;

    private event Action? HotlistRulesChanged;

    /// <summary>How many times rules were saved in the app, the last saved by <see cref="Signature"/>, or why they couldn't be read.</summary>
    private (long Saves, string? Signature, string? Error) _savedRules;

    private readonly record struct HandoffKey(long AccountEpoch, string Thread, string Host, long RepositoryId,
        WorkspaceItemKind Kind, int Number)
    {
        public HandoffKey(long epoch, string thread, GitHubItemTarget target)
            : this(epoch, thread, target.Host, target.RepositoryId, target.Kind, target.Number)
        {
        }
    }

    /// <summary>Rows a shown list was updated to, in the account epoch and visit that was current then.</summary>
    private sealed record Synced(NotificationsSnapshot Rows, long Epoch, long Visit);

    public override string Kind => "notifications";
    public override string Name => "Notifications";
    public override string Icon => "N";

    public override async Task<DiscoveryResult> LoadAsync(DiscoveryContext context, CancellationToken cancellationToken)
    {
        Task<GitHubCredential> credential;
        lock (_lock)
        {
            if (_credential is null || _bound != (context.AccountEpoch, context.Visit))
            {
                _bound = (context.AccountEpoch, context.Visit);
                // Not canceled with this load: the next one in the visit may still use it.
                _credential = credentials.AcquireAsync(++_generation, CancellationToken.None);
            }
            credential = _credential;
        }

        try
        {
            var acquired = await credential.WaitAsync(cancellationToken).ConfigureAwait(false);
            var snapshot = await session.LoadAsync(acquired, cancellationToken).ConfigureAwait(false);
            HotlistPart? part = null;
            var poll = TimeSpan.Zero;
            if (hotlist is not null)
                (part, poll) = await LoadHotlistAsync(hotlist, credential, acquired, snapshot.Account, cancellationToken).ConfigureAwait(false);
            var prepared = Prepare(session.Current, part);
            if (part is not null)
                HotlistLoaded?.Invoke();
            lock (_lock)
                _failures = 0;
            // A list already updated to these rows stays, rather than being built again with a new scroll and focus.
            if (context.Current is NotificationsSnapshot shown && _synced.TryGetValue(shown, out var synced)
                && synced.Rows.SameRows(prepared)
                && (synced.Epoch, synced.Visit) == (context.AccountEpoch, context.Visit))
                prepared = shown;
            return new DiscoveryResult.Loaded(prepared)
            {
                // Both feeds are walked again on the next poll, so it waits as long as either asked.
                NextPoll = NotificationPollPolicy.AfterSuccess(time.GetUtcNow(), poll > snapshot.PollInterval ? poll : snapshot.PollInterval),
                AccountKey = snapshot.Account.Key,
            };
        }
        catch (GitHubNotificationsException failure)
        {
            int failures;
            lock (_lock)
            {
                failures = ++_failures;
                // The user may renew a rejected or under-scoped sign-in, which a retry should then use.
                if ((failure.Kind is NotificationFailureKind.Auth or NotificationFailureKind.Permission) && _credential == credential)
                    _credential = null;
            }
            return new DiscoveryResult.Failed(Describe(failure), failure.AccountChanged)
            {
                NextPoll = NotificationPollPolicy.AfterFailure(time.GetUtcNow(), failure, failures),
                AccountKey = failure.Account?.Key,
            };
        }
    }

    /// <summary>
    /// Loads the hotlist with the rules saved now. When it can't, the last hotlist loaded for the same account under
    /// the same rules stays, with why it couldn't be refreshed. It never fails the page: the notifications themselves loaded.
    /// </summary>
    /// <returns>The hotlist, and how long GitHub asked to wait before the feed it read is read again.</returns>
    private async Task<(HotlistPart Part, TimeSpan Poll)> LoadHotlistAsync(HotlistSources sources, Task<GitHubCredential> credential,
        GitHubCredential acquired, GitHubAccount account, CancellationToken cancellationToken)
    {
        long start, saves;
        lock (_lock)
        {
            start = ++_hotlistStarts;
            saves = _savedRules.Saves;
        }
        string? error;
        string? signature = null;
        var poll = TimeSpan.Zero;
        try
        {
            var rules = sources.Rules();
            if (rules.Rules is { } loaded)
            {
                signature = Signature(loaded);
                poll = (await sources.Session.LoadAsync(acquired, cancellationToken).ConfigureAwait(false)).PollInterval;
                var rows = sources.Session.Current;
                var result = await sources.Client.LoadAsync(acquired, account, rows.Rows.Select(row => row.Thread), loaded,
                    cancellationToken).ConfigureAwait(false);
                var part = new HotlistPart(result, rows.AccountEpoch, time.GetUtcNow(), null) { Rules = signature, Saves = saves };
                lock (_lock)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (start > _hotlistLast.Start)
                        _hotlistLast = (start, account.Id, signature, part);
                }
                return (part, poll);
            }
            error = rules.Error;
        }
        catch (GitHubNotificationsException failure)
        {
            error = Describe(failure);
            if (failure.PollInterval > poll)
                poll = failure.PollInterval.Value;
            lock (_lock)
            {
                if (failure.Kind is NotificationFailureKind.Auth or NotificationFailureKind.Permission && _credential == credential)
                    _credential = null;
            }
        }
        lock (_lock)
        {
            // Results under rules since replaced, or under rules that can't be read now, would show the wrong pull requests.
            var last = _hotlistLast.Account == account.Id && signature is not null && _hotlistLast.Rules == signature
                ? _hotlistLast.Part : null;
            return (new(last?.Result, last?.Epoch ?? 0, last?.LoadedAt, error) { Rules = last?.Rules, Saves = last?.Saves ?? 0 }, poll);
        }
    }

    private static string Signature(HotlistRules rules) => string.Join('\n', rules.RuleSets.Select(set =>
        $"{set.Key} {set.EligibilityTeam} {string.Join(',', set.MentionAuthorTeams)} " +
        string.Concat(set.AutomatedTitles.Select(title => $"{title.Match}:{title.Text.Length}:{title.Text}"))));

    private static string Describe(GitHubNotificationsException failure) => failure switch
    {
        { Kind: NotificationFailureKind.RateLimited, NotBefore: { } notBefore } when notBefore < DateTimeOffset.MaxValue.AddDays(-1) =>
            $"{failure.Message} Try again after {notBefore.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}.",
        _ => failure.Message,
    };

    /// <summary>Builds the rows' text, returning the last snapshot when nothing changed.</summary>
    private NotificationsSnapshot Prepare(NotificationRows rows, HotlistPart? hotlistPart)
    {
        lock (_lock)
        {
            foreach (var key in _handoffs.Keys.Where(key => key.AccountEpoch < rows.AccountEpoch).ToArray())
                _handoffs.Remove(key);
            var items = rows.Rows.Select(row => new NotificationItem(row,
                row.Thread.Reason?.Replace('_', ' ') ?? "",
                row.Mark switch
                {
                    NotificationMarkState.Marking => "Marking as read...",
                    NotificationMarkState.Failed => row.Error,
                    _ => (row.Thread.Target as NotificationTarget.None)?.Message,
                },
                row.Thread.Target is NotificationTarget.Item { Target: var target }
                    ? _handoffs.GetValueOrDefault(new(rows.AccountEpoch, row.Thread.Id, target)) : null)).ToImmutableArray();
            var prepared = new NotificationsSnapshot(items, rows.AccountEpoch, hotlistPart);
            if (_last is { } last && last.SameRows(prepared))
                return last;
            return _last = prepared;
        }
    }

    /// <summary>
    /// Runs one handoff of the thread's item, shown on its row until another replaces it. It never marks the thread read.
    /// A result from before the account changed is dropped with the rows it was about.
    /// </summary>
    private async Task HandOffAsync(long accountEpoch, NotificationThread thread, GitHubItemTarget target, string pending,
        Func<Task<DiscoveryHandoffResult>> handoff)
    {
        var key = new HandoffKey(accountEpoch, thread.Id, target);
        var started = new NotificationHandoff(pending, Pending: true, Failed: false);
        lock (_lock)
        {
            // A second click can arrive before the row is rebuilt with its buttons disabled.
            if (_handoffs.TryGetValue(key, out var existing) && existing.Pending)
                return;
            _handoffs[key] = started;
        }
        HandoffsChanged?.Invoke();
        var result = await handoff();
        lock (_lock)
        {
            if (!_handoffs.TryGetValue(key, out var current) || !ReferenceEquals(current, started))
                return;
            if (result.Message is { } message)
                _handoffs[key] = new(message, Pending: false, result.Outcome == DiscoveryHandoffOutcome.Failed);
            else
                _handoffs.Remove(key);
        }
        HandoffsChanged?.Invoke();
    }

    protected override Control CreateContent(NotificationsSnapshot snapshot, IDiscoveryHost host)
    {
        var createdFrom = snapshot;
        var text = _query.AccountEpoch == snapshot.AccountEpoch ? _query.Text : "";
        var query = NotificationQuery.Parse(text);
        IEnumerable<NotificationItem> Matching(ImmutableArray<NotificationItem> all) =>
            query.IsEmpty ? all : all.Where(item => query.Matches(item.Row.Thread));
        var items = new ObservableCollection<NotificationItem>(Matching(snapshot.Items));
        var itemsControl = new ItemsControl
        {
            ItemsSource = items,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            // Recycled containers can briefly have no item.
            ItemTemplate = new FuncDataTemplate<NotificationItem?>((item, _) => item is null ? new Panel()
                : Row(item, host as IDiscoveryOpener, host as IDiscoveryWorkspaces, createdFrom.AccountEpoch)),
        };
        var list = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = itemsControl,
        };
        var empty = new Border
        {
            Padding = new(12, 10),
            Child = Muted(new SelectableTextBlock { Text = "No unread notifications." }),
        };
        var noMatch = new Border
        {
            Padding = new(12, 10),
            Child = Muted(new SelectableTextBlock { Text = "No unread notifications match." }),
        };
        var count = new SelectableTextBlock { FontWeight = FontWeight.SemiBold };
        var header = new Border { Padding = new(12, 8), Child = count, [DockPanel.DockProperty] = Dock.Top };
        header.Bind(Border.BackgroundProperty, header.GetResourceObservable("Base01"));
        header.Bind(Border.BorderBrushProperty, header.GetResourceObservable("Line"));
        header.BorderThickness = new(0, 0, 0, 1);
        var body = new ContentControl();
        // Laid out like GitHub's inbox: one bordered list with a header and a line between rows.
        var shown = new Border
        {
            BorderThickness = new(1),
            CornerRadius = new(6),
            ClipToBounds = true,
            // Sized to its rows, as GitHub's inbox is, while the page still bounds it so long lists scroll.
            VerticalAlignment = VerticalAlignment.Top,
            Child = new DockPanel { Children = { header, body } },
        };
        shown.Bind(Border.BorderBrushProperty, shown.GetResourceObservable("Line"));
        void ShowItems()
        {
            shown.IsVisible = query.Error is null;
            body.Content = items.Count > 0 ? list : query.IsEmpty ? empty : noMatch;
            header.IsVisible = items.Count > 0;
            count.Text = items.Count == 1 ? "1 notification" : $"{items.Count.ToString("N0", CultureInfo.CurrentCulture)} notifications";
        }
        ShowItems();

        var input = new TextBox { Text = text, PlaceholderText = "Filter notifications" };
        AutomationProperties.SetName(input, "Filter notifications");
        var error = new SelectableTextBlock { Text = query.Error, IsVisible = query.Error is not null, TextWrapping = TextWrapping.Wrap };
        error.Bind(TextBlock.ForegroundProperty, error.GetResourceObservable("Red"));
        var help = Muted(new SelectableTextBlock { Text = NotificationQuery.Help, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        var filter = new StackPanel
        {
            Spacing = 6,
            Margin = new(0, 0, 0, 12),
            [DockPanel.DockProperty] = Dock.Top,
            Children = { input, help, error },
        };
        input.TextChanged += (_, _) =>
        {
            _query = (createdFrom.AccountEpoch, input.Text ?? "");
            query = NotificationQuery.Parse(_query.Text);
            error.Text = query.Error;
            error.IsVisible = query.Error is not null;
            // A new collection resets the list once, rather than once for every row the query adds or removes.
            itemsControl.ItemsSource = items = new(Matching(snapshot.Items));
            ShowItems();
        };
        // Content built for a reload starts at the minimum last measured for the same account and query, so the window's
        // scroll position isn't clamped before this filter has been laid out; its own measurement replaces it.
        var page = new Grid
        {
            RowDefinitions = new("Auto,Auto,*"),
            MinHeight = _pageMinimum is { } known && known.AccountEpoch == createdFrom.AccountEpoch && known.Query == text ? known.Height : 0,
            Children = { filter },
        };
        // The window scrolls the page rather than squeezing the lists below this, so a taller filter or expanded rules
        // don't leave them too short to read.
        // Set from a query's change until the filter has been laid out for it, so its old size isn't recorded as the new
        // query's; content built meanwhile doesn't match the query last recorded, and starts without a minimum.
        var relabel = false;
        void Measured()
        {
            // Content that has been replaced or left the window no longer speaks for the query shown.
            if (filter.Bounds.Height <= 0 || TopLevel.GetTopLevel(filter) is null)
                return;
            relabel = false;
            page.MinHeight = filter.Bounds.Height + filter.Margin.Bottom + MinimumListsHeight;
            _pageMinimum = (createdFrom.AccountEpoch, input.Text ?? "", page.MinHeight);
        }
        filter.SizeChanged += (_, _) => Measured();
        input.TextChanged += (_, _) => relabel = true;
        // A query that leaves the filter's size alone is still the one the measurement belongs to once it's laid out.
        filter.LayoutUpdated += (_, _) =>
        {
            if (relabel && filter.IsMeasureValid && filter.IsArrangeValid)
                Measured();
        };
        shown[Grid.RowProperty] = 2;
        page.Children.Add(shown);
        if (snapshot.Hotlist is { } part && hotlist is { } sources)
        {
            // The rows are rebuilt as marks change, inside a scroller that stays, so its position does too.
            var rows = new StackPanel { Spacing = 6 };
            var heading = new SelectableTextBlock { Text = "Hotlist", FontWeight = FontWeight.SemiBold, Margin = new(0, 0, 0, 6),
                [DockPanel.DockProperty] = Dock.Top };
            var region = new DockPanel
            {
                Margin = new(0, 0, 0, 16),
                [Grid.RowProperty] = 1,
                Children =
                {
                    heading,
                    new ScrollViewer { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, Content = rows },
                },
            };
            // Half the space under the filter, from sizes the hotlist doesn't affect, so it never crowds out the inbox.
            void Budget(object? sender, SizeChangedEventArgs args) =>
                region.MaxHeight = Math.Max(0, (page.Bounds.Height - filter.Bounds.Height - filter.Margin.Bottom) / 2);
            page.SizeChanged += Budget;
            filter.SizeChanged += Budget;
            void ShowHotlist() => HotlistSection(rows, UnderSavedRules(part), sources.Session, host);
            void Marked() => Dispatcher.UIThread.Post(ShowHotlist);
            // Only the status's age changes, so nothing focused or selected in the rows is replaced.
            void Aged() => Dispatcher.UIThread.Post(() =>
            {
                foreach (var status in rows.Children.OfType<SelectableTextBlock>().Where(text => text.Tag is HotlistPart))
                    status.Text = HotlistStatus(UnderSavedRules(part));
            });
            ShowHotlist();
            page.Children.Add(region);
            page.AttachedToVisualTree += (_, _) =>
            {
                sources.Session.Changed += Marked;
                HotlistLoaded += Aged;
                HotlistRulesChanged += Marked;
                // Marks may have settled while the page was away.
                ShowHotlist();
            };
            page.DetachedFromVisualTree += (_, _) =>
            {
                sources.Session.Changed -= Marked;
                HotlistLoaded -= Aged;
                HotlistRulesChanged -= Marked;
            };
        }
        // Marks change rows between loads, so the content follows the session while it's on screen. Rows are updated
        // in place so the list keeps its scroll position and focus.
        long version = 0;
        void Follow()
        {
            var mine = Interlocked.Increment(ref version);
            var rows = session.Current;
            _ = Task.Factory.StartNew(() => Prepare(rows, createdFrom.Hotlist), CancellationToken.None, TaskCreationOptions.None,
                preparation ?? TaskScheduler.Default).ContinueWith(prepared => Dispatcher.UIThread.Post(() =>
            {
                // Rows of another account wait for that account's own load, rather than appearing in this list.
                if (Interlocked.Read(ref version) != mine || ReferenceEquals(prepared.Result, snapshot)
                    || !createdFrom.Accepts(prepared.Result))
                    return;
                snapshot = prepared.Result;
                Sync(items, [.. Matching(snapshot.Items)]);
                lock (_lock)
                    _synced.AddOrUpdate(createdFrom, new(snapshot, _bound.Epoch, _bound.Visit));
                ShowItems();
            }), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        page.AttachedToVisualTree += (_, _) =>
        {
            session.Changed += Follow;
            HandoffsChanged += Follow;
            Follow();
        };
        page.DetachedFromVisualTree += (_, _) =>
        {
            session.Changed -= Follow;
            HandoffsChanged -= Follow;
        };
        return page;
    }

    private static void Sync(ObservableCollection<NotificationItem> items, ImmutableArray<NotificationItem> target)
    {
        var wanted = target.Select(item => item.Row.Thread.Id).ToHashSet(StringComparer.Ordinal);
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(items[i].Row.Thread.Id))
                items.RemoveAt(i);
        }
        for (var i = 0; i < target.Length; i++)
        {
            var at = -1;
            for (var j = i; j < items.Count && at < 0; j++)
            {
                if (items[j].Row.Thread.Id == target[i].Row.Thread.Id)
                    at = j;
            }
            if (at < 0)
                items.Insert(i, target[i]);
            else
            {
                if (at != i)
                    items.Move(at, i);
                if (items[i] != target[i])
                    items[i] = target[i];
            }
        }
    }
    /// <summary>
    /// Marks the thread read with the sign-in of the current visit. Leaving the page doesn't cancel it, so a mark GitHub
    /// may already have received still settles, and its result shows when the page is next shown.
    /// </summary>
    internal async Task MarkReadAsync(NotificationThread thread, NotificationSession? marks = null)
    {
        Task<GitHubCredential>? credential;
        lock (_lock)
            credential = _credential;
        GitHubCredential? acquired = null;
        try
        {
            if (credential is not null)
                acquired = await credential.ConfigureAwait(false);
        }
        catch (Exception error) when (error is GitHubNotificationsException or OperationCanceledException)
        {
        }
        // Reloading gets a new sign-in.
        marks ??= session;
        if (acquired is null)
            marks.RecordMarkFailure(thread, NoSignInMessage);
        else if (await marks.MarkReadAsync(thread, acquired, CancellationToken.None).ConfigureAwait(false))
        {
            // The sign-in lacks permission, so a retry needs the renewed one that reloading gets.
            lock (_lock)
                if (_credential == credential)
                    _credential = null;
        }
    }

    /// <summary>
    /// Opens the thread's subject and, only once it opened, marks the thread read. A repository page shown in place of a
    /// subject GitHub gave no link for isn't the notification, so it never marks it read.
    /// </summary>
    internal async Task OpenAsync(NotificationThread thread, IDiscoveryOpener opener, NotificationSession? marks = null)
    {
        var result = thread.Target switch
        {
            NotificationTarget.Item { Target: var target } => await opener.OpenAsync(target),
            NotificationTarget.Commit { WebUrl: var url } =>
                await opener.OpenInBrowserAsync("github.com", url, Label(thread, "commit in")),
            NotificationTarget.None { RepositoryPage: var page } =>
                await opener.OpenInBrowserAsync("github.com", page, Label(thread, "repository")),
            _ => null,
        };
        if (thread.Target is not NotificationTarget.None
            && result?.Outcome is TargetOpenOutcome.Opened or TargetOpenOutcome.External)
            await MarkReadAsync(thread, marks);
    }

    private static string Label(NotificationThread thread, string noun) =>
        ReviewWindow.TargetSubjectLabel("github.com", $"github.com/{thread.RepositoryFullName}", null, noun);

    /// <summary>Why the thread's subject can't be added to a workspace, or null when it can.</summary>
    internal static string? WorkspaceUnavailableReason(NotificationThread thread) => thread.Target switch
    {
        NotificationTarget.Item => null,
        _ when thread.SubjectType is "PullRequest" or "Issue" => "Without a safe link, it can't be added to a workspace.",
        _ => "Only pull requests and issues can be added to a workspace.",
    };

    private Control Row(NotificationItem item, IDiscoveryOpener? opener, IDiscoveryWorkspaces? workspaces, long accountEpoch)
    {
        var thread = item.Row.Thread;
        var grid = new Grid { ColumnDefinitions = new("Auto,Auto,*,Auto"), ColumnSpacing = 10 };

        // Only a thread with no mark under way is shown as plainly unread; a mark's status says the rest.
        var dot = new Ellipse { Width = 8, Height = 8, IsVisible = item.Row.Mark == NotificationMarkState.None };
        dot.Bind(Shape.FillProperty, dot.GetResourceObservable("Blue"));
        grid.Children.Add(new Panel { Width = 8, Margin = new(0, 6, 0, 0), VerticalAlignment = VerticalAlignment.Top, Children = { dot } });

        var type = TypeLabel(thread.SubjectType);
        var icon = new Avalonia.Controls.Shapes.Path { Classes = { "itemIcon" }, VerticalAlignment = VerticalAlignment.Top, [Grid.ColumnProperty] = 1 };
        icon.Bind(Avalonia.Controls.Shapes.Path.DataProperty, icon.GetResourceObservable(thread.SubjectType switch
        {
            "PullRequest" => "PullRequestIcon",
            "Issue" => "IssueIcon",
            "Discussion" => "ChatIcon",
            _ => "RepositoryIcon",
        }));
        icon.Bind(Shape.StrokeProperty, icon.GetResourceObservable("Base04"));
        ToolTip.SetTip(icon, type);
        AutomationProperties.SetName(icon, type);
        grid.Children.Add(icon);

        // Added before the text so a row's status stays its last text.
        var side = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right, [Grid.ColumnProperty] = 3 };
        var age = ReviewWindow.Ago(time.GetUtcNow() - thread.UpdatedAt);
        var meta = Muted(new SelectableTextBlock
        {
            Text = item.Reason.Length == 0 ? age : $"{item.Reason} · {age}",
            FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right,
        });
        ToolTip.SetTip(meta, thread.UpdatedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));
        side.Children.Add(meta);
        grid.Children.Add(side);

        var text = new StackPanel { Spacing = 2, [Grid.ColumnProperty] = 2 };
        text.Children.Add(Muted(new SelectableTextBlock { Text = thread.RepositoryFullName, FontSize = 12 }));
        var title = new SelectableTextBlock { Text = thread.Title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        title.Bind(TextBlock.ForegroundProperty, title.GetResourceObservable("Base06"));
        text.Children.Add(title);
        if (item.Status is { } status)
        {
            var line = new SelectableTextBlock { Text = status, FontSize = 12, TextWrapping = TextWrapping.Wrap };
            if (item.Row.Mark == NotificationMarkState.Failed)
                line.Bind(TextBlock.ForegroundProperty, line.GetResourceObservable("Red"));
            else
                Muted(line);
            text.Children.Add(line);
        }
        if (workspaces is not null && WorkspaceUnavailableReason(thread) is { } reason)
            text.Children.Add(Muted(new SelectableTextBlock { Text = reason, FontSize = 12, TextWrapping = TextWrapping.Wrap }));
        if (item.Handoff is { } handoff)
        {
            var line = new SelectableTextBlock { Text = handoff.Text, FontSize = 12, TextWrapping = TextWrapping.Wrap };
            if (handoff.Failed)
                line.Bind(TextBlock.ForegroundProperty, line.GetResourceObservable("Red"));
            else
                Muted(line);
            text.Children.Add(line);
        }
        grid.Children.Add(text);

        var row = new Border { Padding = new(12, 10), BorderThickness = new(0, 0, 0, 1), Child = grid };
        row.Bind(Border.BorderBrushProperty, row.GetResourceObservable("Line"));
        if (opener is null)
            return row;

        var idle = item.Row.Mark != NotificationMarkState.Marking;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        if (thread.Target is not NotificationTarget.None { RepositoryPage: null })
        {
            var open = new Button
            {
                Content = thread.Target is NotificationTarget.None ? "Open repository" : "Open",
                IsEnabled = idle, Classes = { "ghost" }, FontSize = 12,
            };
            AutomationProperties.SetName(open, $"Open {thread.Title}");
            open.Click += async (_, _) => await OpenAsync(thread, opener);
            actions.Children.Add(open);
        }
        if (workspaces is not null && thread.Target is NotificationTarget.Item { Target: var target })
        {
            var free = item.Handoff is not { Pending: true };
            var add = new Button { Content = "Add to workspace", IsEnabled = free, Classes = { "ghost" }, FontSize = 12 };
            // Listed when clicked, so the choice is among the workspaces there are then. The menu is filled before it's
            // shown, since one filled while opening shows no items.
            add.Click += (_, _) =>
            {
                var menu = new MenuFlyout();
                foreach (var (id, name) in workspaces.Workspaces)
                {
                    // A text header, so underscores in the name aren't taken as access keys.
                    var choice = new MenuItem { Header = new TextBlock { Text = name } };
                    AutomationProperties.SetName(choice, $"Add to {name}");
                    choice.Click += async (_, _) => await HandOffAsync(accountEpoch, thread, target, $"Adding to {name}...",
                        () => workspaces.AddAsync(id, target));
                    menu.Items.Add(choice);
                }
                if (menu.Items.Count == 0)
                    menu.Items.Add(new MenuItem { Header = "No workspaces yet", IsEnabled = false });
                menu.ShowAt(add);
            };
            AutomationProperties.SetName(add, $"Add {thread.Title} to a workspace");
            actions.Children.Add(add);
            var create = new Button { Content = "New workspace", IsEnabled = free, Classes = { "ghost" }, FontSize = 12 };
            AutomationProperties.SetName(create, $"Create a workspace from {thread.Title}");
            create.Click += async (_, _) => await HandOffAsync(accountEpoch, thread, target, "Creating a workspace...",
                () => workspaces.CreateWorkspaceAsync(target));
            actions.Children.Add(create);
        }
        if (item.Row.Mark == NotificationMarkState.Failed)
        {
            // Retrying only marks it read again; what was opened stays as it is.
            var retry = new Button { Content = "Retry", IsEnabled = idle, Classes = { "ghost" }, FontSize = 12 };
            AutomationProperties.SetName(retry, $"Retry marking {thread.Title} as read");
            retry.Click += async (_, _) => await MarkReadAsync(thread);
            actions.Children.Add(retry);
        }
        if (actions.Children.Count > 0)
            side.Children.Add(actions);
        return row;
    }

    /// <summary>
    /// Fills <paramref name="section"/> with the hotlist: its status, the pull requests that need the viewer, then those
    /// that can't be decided yet. Opening one opens and marks only its newest thread.
    /// </summary>
    private void HotlistSection(StackPanel section, HotlistPart part, NotificationSession marks, IDiscoveryHost host)
    {
        var opener = host as IDiscoveryOpener;
        section.Children.Clear();
        Button Retry(string name, Func<Task> retry)
        {
            var button = new Button { Content = "Retry", Classes = { "ghost" }, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetName(button, name);
            button.Click += async (_, _) => await retry();
            return button;
        }
        SelectableTextBlock Line(string text, string color) => Colored(new SelectableTextBlock
        {
            Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap,
        }, color);
        if (part.Error is not null)
        {
            var status = Line(HotlistStatus(part), "Red");
            status.Tag = part;
            section.Children.Add(status);
            section.Children.Add(Retry("Retry loading the hotlist", () => { host.Refresh(); return Task.CompletedTask; }));
        }
        if (part.Result is not { } result)
            return;
        // Marks made since the hotlist loaded, for the account it loaded for.
        var current = marks.Current;
        var rows = current.AccountEpoch == part.Epoch
            ? current.Rows.ToDictionary(row => row.Thread.Id, StringComparer.Ordinal) : [];
        if (result.Evaluation.Entries.IsEmpty && result.Evaluation.Unresolved.IsEmpty)
            section.Children.Add(Line("No pull requests need you.", "Base04"));

        Control Row(HotlistGroup group, string? note, Control? action)
        {
            var row = rows.GetValueOrDefault(group.Newest.ThreadId);
            var thread = row?.Thread ?? result.Threads[group.Newest.ThreadId];
            var dot = new Ellipse { Width = 8, Height = 8,
                IsVisible = thread.Unread };
            dot.Bind(Shape.FillProperty, dot.GetResourceObservable("Blue"));
            var text = new StackPanel { Spacing = 2, [Grid.ColumnProperty] = 1 };
            text.Children.Add(Line($"{thread.RepositoryFullName}#{group.Key.Number.ToString(CultureInfo.InvariantCulture)} · "
                + ReviewWindow.Ago(time.GetUtcNow() - group.UpdatedAt), "Base04"));
            var title = new SelectableTextBlock { Text = thread.Title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
            text.Children.Add(Colored(title, "Base06"));
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, [Grid.ColumnProperty] = 2 };
            if (note is not null)
                text.Children.Add(Line(note, action is null ? "Yellow" : "Base04"));
            if (row is { Mark: NotificationMarkState.Marking })
                text.Children.Add(Line("Marking as read...", "Base04"));
            if (row is { Mark: NotificationMarkState.Failed, Error: var markError })
            {
                text.Children.Add(Line(markError ?? "", "Red"));
                actions.Children.Add(Retry($"Retry marking {thread.Title} as read", () => MarkReadAsync(thread, marks)));
            }
            if (action is not null)
                actions.Children.Add(action);
            else if (opener is not null && thread.Target is NotificationTarget.Item)
            {
                var open = new Button { Content = "Open", Classes = { "ghost" }, FontSize = 12,
                    IsEnabled = row?.Mark != NotificationMarkState.Marking };
                AutomationProperties.SetName(open, $"Open {thread.Title}");
                open.Click += async (_, _) => await OpenAsync(thread, opener, marks);
                actions.Children.Add(open);
            }
            var dotColumn = new Panel { Width = 8, Margin = new(0, 6, 0, 0), VerticalAlignment = VerticalAlignment.Top, Children = { dot } };
            return new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 10, Children = { dotColumn, text, actions } };
        }

        foreach (var entry in result.Evaluation.Entries)
            section.Children.Add(Row(entry.Group, entry.MentionedUnreviewed ? "Mentioned by the team before you reviewed." : null, null));
        foreach (var unresolved in result.Evaluation.Unresolved)
        {
            section.Children.Add(Row(unresolved.Group, $"Can't tell yet whether this needs you. {result.Reason(unresolved)}",
                Retry($"Retry checking {result.Threads[unresolved.Group.Newest.ThreadId].Title}",
                    () => { host.Refresh(); return Task.CompletedTask; })));
        }
    }

    private string HotlistStatus(HotlistPart part) => part switch
    {
        { LoadedAt: { } at } => $"Couldn't refresh the hotlist; showing results from {ReviewWindow.Ago(time.GetUtcNow() - at)}. {part.Error}",
        { Error: RulesChangedMessage } => RulesChangedMessage,
        _ => $"Couldn't load the hotlist. {part.Error}",
    };

    internal const string RulesChangedMessage = "The hotlist rules changed since it loaded. It shows pull requests again once it loads with the saved rules.";

    /// <summary>
    /// The loaded part as it may be shown under the rules saved now. Results under other rules, or rules that can't be
    /// read, would show the wrong pull requests. Only a save in the app after the rules were read for it can replace them.
    /// </summary>
    private HotlistPart UnderSavedRules(HotlistPart loaded)
    {
        (long Saves, string? Signature, string? Error) now;
        lock (_lock)
            now = _savedRules;
        if (loaded.Result is null || now.Saves <= loaded.Saves || now.Signature is not null && now.Signature == loaded.Rules)
            return loaded;
        return new(null, loaded.Epoch, null, now.Error ?? RulesChangedMessage);
    }

    /// <summary>Called when hotlist rules are saved, so a hotlist shown under other rules stops offering their results.</summary>
    internal void HotlistRulesSaved()
    {
        if (hotlist?.Rules() is not { } saved)
            return;
        lock (_lock)
            _savedRules = (_savedRules.Saves + 1, saved.Rules is { } rules ? Signature(rules) : null, saved.Rules is null ? saved.Error ?? RulesChangedMessage : null);
        HotlistRulesChanged?.Invoke();
    }

    private static SelectableTextBlock Colored(SelectableTextBlock text, string color)
    {
        text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable(color));
        return text;
    }

    // The window's muted style is keyed to TextBlock itself, so selectable text takes the color directly.
    private static SelectableTextBlock Muted(SelectableTextBlock text) => Colored(text, "Base04");

    /// <summary>"PullRequest" as "Pull request".</summary>
    private static string TypeLabel(string type)
    {
        if (type.Length == 0)
            return "Notification";
        var label = new System.Text.StringBuilder().Append(type[0]);
        foreach (var c in type.AsSpan(1))
            label.Append(char.IsUpper(c) ? $" {char.ToLowerInvariant(c)}" : c.ToString());
        return label.ToString();
    }
}
