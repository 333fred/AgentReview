using System.Collections.Immutable;
using System.Globalization;
using AgentReview.Core.Notifications;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgentReview.Desktop;

/// <summary>One notification row, with its text prepared off the UI thread.</summary>
internal sealed record NotificationItem(NotificationRow Row, string Details, string? Status);

internal sealed record NotificationsSnapshot(ImmutableArray<NotificationItem> Items) : DiscoverySnapshot
{
    // The page says itself that nothing is unread, which is clearer than the generic empty text.
    public override bool IsEmpty => false;
}

/// <summary>
/// The GitHub.com unread notifications of the account gh signs in as. One credential is used for each visit to the
/// page, so a renewed sign-in takes effect the next time the page is shown, or on retry after a sign-in failure.
/// </summary>
internal sealed class NotificationsProvider(GitHubCredentialSource credentials, NotificationSession session, TimeProvider time)
    : DiscoveryProvider<NotificationsSnapshot>
{
    private readonly Lock _lock = new();
    private (long Epoch, long Visit) _bound = (-1, -1);
    private Task<GitHubCredential>? _credential;
    private long _generation;
    private int _failures;
    private NotificationsSnapshot? _last;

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
            var prepared = Prepare(session.Rows);
            lock (_lock)
                _failures = 0;
            return new DiscoveryResult.Loaded(prepared)
            {
                NextPoll = NotificationPollPolicy.AfterSuccess(time.GetUtcNow(), snapshot.PollInterval),
            };
        }
        catch (GitHubNotificationsException failure)
        {
            int failures;
            lock (_lock)
            {
                failures = ++_failures;
                if (failure.Kind == NotificationFailureKind.Auth && _credential == credential)
                    _credential = null;
            }
            return new DiscoveryResult.Failed(Describe(failure))
            {
                NextPoll = NotificationPollPolicy.AfterFailure(time.GetUtcNow(), failure, failures),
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
    private NotificationsSnapshot Prepare(ImmutableArray<NotificationRow> rows)
    {
        var items = rows.Select(row => new NotificationItem(row,
            string.Join(" · ", new[]
            {
                row.Thread.RepositoryFullName, row.Thread.SubjectType, row.Thread.Reason,
                row.Thread.UpdatedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
            }.Where(part => !string.IsNullOrEmpty(part))),
            row.Mark switch
            {
                NotificationMarkState.Marking => "Marking as read...",
                NotificationMarkState.Failed => $"Couldn't mark as read. {row.Error}",
                _ => null,
            })).ToImmutableArray();
        lock (_lock)
        {
            if (_last is { } last && last.Items.SequenceEqual(items))
                return last;
            return _last = new(items);
        }
    }

    protected override Control CreateContent(NotificationsSnapshot snapshot, IDiscoveryHost host)
    {
        if (snapshot.Items.IsEmpty)
            return new SelectableTextBlock { Text = "No unread notifications.", Classes = { "muted" } };
        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new ItemsControl
            {
                ItemsSource = snapshot.Items,
                ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
                ItemTemplate = new FuncDataTemplate<NotificationItem>((item, _) => Row(item)),
            },
        };
    }

    private static Control Row(NotificationItem item)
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
        return row;
    }
}
