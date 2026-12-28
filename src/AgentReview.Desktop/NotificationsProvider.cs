using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using AgentReview.Core.Notifications;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgentReview.Desktop;

/// <summary>One notification row, with its text prepared off the UI thread.</summary>
internal sealed record NotificationItem(NotificationRow Row, string Details, string? Status);

/// <param name="AccountEpoch">The session's account change the rows belong to.</param>
internal sealed record NotificationsSnapshot(ImmutableArray<NotificationItem> Items, long AccountEpoch) : DiscoverySnapshot
{
    /// <summary>Whether a list showing this snapshot may be updated in place to <paramref name="rows"/>.</summary>
    public bool Accepts(NotificationsSnapshot rows) => rows.AccountEpoch == AccountEpoch;

    public bool SameRows(NotificationsSnapshot other) => Accepts(other) && Items.SequenceEqual(other.Items);

    // The page says itself that nothing is unread, which is clearer than the generic empty text.
    public override bool IsEmpty => false;
}

/// <summary>
/// The GitHub.com unread notifications of the account gh signs in as. One credential is used for each visit to the
/// page, so a renewed sign-in takes effect the next time the page is shown, or on retry after a sign-in or permission failure.
/// </summary>
internal sealed class NotificationsProvider(GitHubCredentialSource credentials, NotificationSession session, TimeProvider time,
    TaskScheduler? preparation = null)
    : DiscoveryProvider<NotificationsSnapshot>
{
    internal const string NoSignInMessage = "Couldn't mark as read: the GitHub sign-in isn't available. Reload notifications.";

    /// <summary>The page the app ships, signed in as gh is on this computer.</summary>
    internal static NotificationsProvider Create(TimeProvider time)
    {
        var client = new GitHubNotificationsClient();
        return new(new GitHubCredentialSource(), new NotificationSession(new NotificationFeed(client), client), time);
    }

    private readonly Lock _lock = new();
    private (long Epoch, long Visit) _bound = (-1, -1);
    private Task<GitHubCredential>? _credential;
    private long _generation;
    private int _failures;
    private NotificationsSnapshot? _last;
    // What each shown list was last updated to, by the snapshot it was created from.
    private readonly ConditionalWeakTable<NotificationsSnapshot, Synced> _synced = new();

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
            var snapshot = await session.LoadAsync(await credential.WaitAsync(cancellationToken).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
            var prepared = Prepare(session.Current);
            lock (_lock)
                _failures = 0;
            // A list already updated to these rows stays, rather than being built again with a new scroll and focus.
            if (context.Current is NotificationsSnapshot shown && _synced.TryGetValue(shown, out var synced)
                && synced.Rows.SameRows(prepared)
                && (synced.Epoch, synced.Visit) == (context.AccountEpoch, context.Visit))
                prepared = shown;
            return new DiscoveryResult.Loaded(prepared)
            {
                NextPoll = NotificationPollPolicy.AfterSuccess(time.GetUtcNow(), snapshot.PollInterval),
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

    private static string Describe(GitHubNotificationsException failure) => failure switch
    {
        { Kind: NotificationFailureKind.RateLimited, NotBefore: { } notBefore } when notBefore < DateTimeOffset.MaxValue.AddDays(-1) =>
            $"{failure.Message} Try again after {notBefore.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}.",
        _ => failure.Message,
    };

    /// <summary>Builds the rows' text, returning the last snapshot when nothing changed.</summary>
    private NotificationsSnapshot Prepare(NotificationRows rows)
    {
        var items = rows.Rows.Select(row => new NotificationItem(row,
            string.Join(" · ", new[]
            {
                row.Thread.RepositoryFullName, row.Thread.SubjectType, row.Thread.Reason,
                row.Thread.UpdatedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
            }.Where(part => !string.IsNullOrEmpty(part))),
            row.Mark switch
            {
                NotificationMarkState.Marking => "Marking as read...",
                NotificationMarkState.Failed => row.Error,
                _ => (row.Thread.Target as NotificationTarget.None)?.Message,
            })).ToImmutableArray();
        lock (_lock)
        {
            var prepared = new NotificationsSnapshot(items, rows.AccountEpoch);
            if (_last is { } last && last.SameRows(prepared))
                return last;
            return _last = prepared;
        }
    }

    protected override Control CreateContent(NotificationsSnapshot snapshot, IDiscoveryHost host)
    {
        var createdFrom = snapshot;
        var items = new ObservableCollection<NotificationItem>(snapshot.Items);
        var list = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new ItemsControl
            {
                ItemsSource = items,
                ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
                // Recycled containers can briefly have no item.
                ItemTemplate = new FuncDataTemplate<NotificationItem?>((item, _) => item is null ? new Panel() : Row(item, host as IDiscoveryOpener)),
            },
        };
        var empty = new SelectableTextBlock { Text = "No unread notifications.", Classes = { "muted" } };
        var shown = new ContentControl { Content = items.Count == 0 ? empty : list };
        // Marks change rows between loads, so the content follows the session while it's on screen. Rows are updated
        // in place so the list keeps its scroll position and focus.
        long version = 0;
        void Follow()
        {
            var mine = Interlocked.Increment(ref version);
            var rows = session.Current;
            _ = Task.Factory.StartNew(() => Prepare(rows), CancellationToken.None, TaskCreationOptions.None,
                preparation ?? TaskScheduler.Default).ContinueWith(prepared => Dispatcher.UIThread.Post(() =>
            {
                // Rows of another account wait for that account's own load, rather than appearing in this list.
                if (Interlocked.Read(ref version) != mine || ReferenceEquals(prepared.Result, snapshot)
                    || !createdFrom.Accepts(prepared.Result))
                    return;
                snapshot = prepared.Result;
                Sync(items, snapshot.Items);
                lock (_lock)
                    _synced.AddOrUpdate(createdFrom, new(snapshot, _bound.Epoch, _bound.Visit));
                shown.Content = items.Count == 0 ? empty : list;
            }), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        shown.AttachedToVisualTree += (_, _) =>
        {
            session.Changed += Follow;
            Follow();
        };
        shown.DetachedFromVisualTree += (_, _) => session.Changed -= Follow;
        return shown;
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
    internal async Task MarkReadAsync(NotificationThread thread)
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
        if (acquired is null)
            session.RecordMarkFailure(thread, NoSignInMessage);
        else if (await session.MarkReadAsync(thread, acquired, CancellationToken.None).ConfigureAwait(false))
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
    internal async Task OpenAsync(NotificationThread thread, IDiscoveryOpener opener)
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
            await MarkReadAsync(thread);
    }

    private static string Label(NotificationThread thread, string noun) =>
        ReviewWindow.TargetSubjectLabel("github.com", $"github.com/{thread.RepositoryFullName}", null, noun);

    private Control Row(NotificationItem item, IDiscoveryOpener? opener)
    {
        var row = new StackPanel { Spacing = 2, Margin = new(0, 0, 0, 12) };
        row.Children.Add(new SelectableTextBlock
        {
            Text = item.Row.Thread.Title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap,
        });
        row.Children.Add(new SelectableTextBlock { Text = item.Details, Classes = { "muted" }, TextWrapping = TextWrapping.Wrap });
        if (item.Status is { } status)
        {
            var text = new SelectableTextBlock { Text = status, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Left };
            if (item.Row.Mark == NotificationMarkState.Failed && Avalonia.Application.Current?.TryFindResource("Red", out var red) == true)
                text.Foreground = red as IBrush;
            else
                text.Classes.Add("muted");
            row.Children.Add(text);
        }
        if (opener is null)
            return row;

        var thread = item.Row.Thread;
        var idle = item.Row.Mark != NotificationMarkState.Marking;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new(0, 4, 0, 0) };
        if (thread.Target is not NotificationTarget.None { RepositoryPage: null })
        {
            var open = new Button
            {
                Content = thread.Target is NotificationTarget.None ? "Open repository" : "Open",
                IsEnabled = idle,
            };
            AutomationProperties.SetName(open, $"Open {thread.Title}");
            open.Click += async (_, _) => await OpenAsync(thread, opener);
            actions.Children.Add(open);
        }
        if (item.Row.Mark == NotificationMarkState.Failed)
        {
            // Retrying only marks it read again; what was opened stays as it is.
            var retry = new Button { Content = "Retry", IsEnabled = idle };
            AutomationProperties.SetName(retry, $"Retry marking {thread.Title} as read");
            retry.Click += async (_, _) => await MarkReadAsync(thread);
            actions.Children.Add(retry);
        }
        if (actions.Children.Count > 0)
            row.Children.Add(actions);
        return row;
    }
}
