using System.Collections.Immutable;

namespace AgentReview.Core.Notifications;

public enum NotificationMarkState { None, Marking, Failed }

/// <summary>A thread to show, with the state of marking it read.</summary>
public sealed record NotificationRow(NotificationThread Thread, NotificationMarkState Mark, string? Error);

/// <summary>The rows to show, with the account change they belong to, so rows are never paired with another account.</summary>
public sealed record NotificationRows(ImmutableArray<NotificationRow> Rows, long AccountEpoch);

/// <summary>
/// The notifications of the verified account, with the marks made from them. Load starts and mark settlements share one
/// sequence, so a load that started before a mark settled can't undo it: a read thread stays hidden, or shown as read when
/// the feed includes read threads, and a failure stays
/// shown, until a load that started later says otherwise. Entries belong to one verified account and are dropped when it
/// changes; a completion from before that change is ignored.
/// </summary>
public sealed class NotificationSession(NotificationFeed feed, GitHubNotificationsClient client)
{
    private enum MarkStatus { InFlight, Succeeded, Failed, Uncertain }

    /// <param name="Clicked">The thread's last update when it was marked, so later activity shows it again.</param>
    /// <param name="Thread">The thread as it was shown, so it stays shown while marking it is unsettled.</param>
    private sealed record Entry(NotificationThread Thread, MarkStatus Status, DateTimeOffset Clicked, long Settled, long Generation,
        string? Error);

    internal const string UnconfirmedMessage = "Couldn't confirm the notification was marked as read; GitHub didn't answer.";
    internal const string NotSentMessage = "Couldn't mark as read. Couldn't reach GitHub.";
    internal const string PermissionMessage =
        "Couldn't mark as read: GitHub didn't allow it. The sign-in needs the notifications or repo scope.";

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _marks = new(StringComparer.Ordinal);
    private long _sequence;
    private long _accountEpoch;
    private long _generation;
    private GitHubAccount? _account;
    private NotificationSnapshot? _latest;
    private long _loadStart;

    public ImmutableArray<NotificationRow> Rows => Current.Rows;

    /// <summary>Changes only together with <see cref="Rows"/>, in one value.</summary>
    public NotificationRows Current { get; private set; } = new([], 0);

    /// <summary>Raised after <see cref="Rows"/> changes, on whatever thread made the change.</summary>
    public event Action? Changed;

    /// <summary>
    /// Loads every thread the feed lists. Only the latest load started with the current sign-in, and not cancelled, changes what's
    /// shown.
    /// </summary>
    public async Task<NotificationSnapshot> LoadAsync(GitHubCredential credential, CancellationToken cancellationToken)
    {
        long start;
        lock (_lock)
        {
            start = _loadStart = ++_sequence;
            _generation = Math.Max(_generation, credential.Generation);
        }
        bool Latest() => !cancellationToken.IsCancellationRequested && start == _loadStart && credential.Generation == _generation;
        NotificationSnapshot snapshot;
        try
        {
            snapshot = await feed.LoadAsync(credential, cancellationToken).ConfigureAwait(false);
        }
        // What was shown belongs to another account, even though this account's threads couldn't be loaded. Only the
        // latest load with the current sign-in may decide that.
        catch (GitHubNotificationsException failure) when (failure.Account is { } verified)
        {
            Update(() =>
            {
                if (!Latest() || _account is not { } shown || shown.Id == verified.Id)
                    return;
                _marks.Clear();
                _accountEpoch++;
                _account = verified;
                _latest = null;
                failure.AccountChanged = true;
            });
            throw;
        }
        Update(() =>
        {
            if (!Latest())
                return;
            if (_account?.Id != snapshot.Account.Id)
            {
                _marks.Clear();
                _accountEpoch++;
            }
            _account = snapshot.Account;
            _latest = snapshot;
            var present = snapshot.Threads.ToDictionary(thread => thread.Id, StringComparer.Ordinal);
            foreach (var (id, entry) in _marks.ToArray())
            {
                var newer = present.TryGetValue(id, out var thread) && thread.UpdatedAt > entry.Clicked;
                var later = start > entry.Settled;
                var settled = entry.Status switch
                {
                    MarkStatus.InFlight => false,
                    MarkStatus.Succeeded => newer || later && (thread is null || !thread.Unread),
                    // An error stays until a load that started after it shows it no longer applies.
                    MarkStatus.Failed => later && (newer || thread is null || !thread.Unread),
                    _ => newer || later,
                };
                if (settled)
                    _marks.Remove(id);
            }
        });
        return snapshot;
    }

    /// <summary>
    /// Marks the thread read for the account it was loaded for. A thread already being marked isn't marked again.
    /// Retrying a failure keeps the update time from the first attempt.
    /// </summary>
    /// <returns>Whether GitHub refused the sign-in permission to mark it, so retrying needs a renewed sign-in.</returns>
    public async Task<bool> MarkReadAsync(NotificationThread thread, GitHubCredential credential, CancellationToken cancellationToken)
    {
        GitHubAccount? account = null;
        long epoch = 0;
        Update(() =>
        {
            if (_account is not { } current || Shown(thread.Id) is not { } shown
                || _marks.TryGetValue(thread.Id, out var existing) && existing.Status is MarkStatus.InFlight or MarkStatus.Succeeded)
                return;
            account = current;
            epoch = _accountEpoch;
            _generation = Math.Max(_generation, credential.Generation);
            _marks[thread.Id] = new(shown, MarkStatus.InFlight, existing?.Clicked ?? shown.UpdatedAt, long.MaxValue,
                credential.Generation, null);
        });
        if (account is null)
            return false;

        MarkStatus status;
        string? error = null;
        var sent = false;
        try
        {
            // A renewed sign-in may not have loaded yet; marking with it needs to know it's still the same account.
            await client.VerifyAsync(credential, cancellationToken).ConfigureAwait(false);
            sent = true;
            await client.MarkReadAsync(credential, account, thread.Id, cancellationToken).ConfigureAwait(false);
            status = MarkStatus.Succeeded;
        }
        // Whether GitHub saw a request the user abandoned is unknown until a later load.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            status = MarkStatus.Uncertain;
        }
        // Only a mark GitHub didn't answer might have been applied. Failing to check the sign-in means none was sent.
        catch (Exception failure) when (sent && failure is OperationCanceledException or GitHubNotificationsException { Unanswered: true })
        {
            (status, error) = (MarkStatus.Failed, UnconfirmedMessage);
        }
        catch (OperationCanceledException)
        {
            (status, error) = (MarkStatus.Failed, NotSentMessage);
        }
        catch (GitHubNotificationsException failure) when (failure.Kind == NotificationFailureKind.Permission)
        {
            (status, error) = (MarkStatus.Failed, PermissionMessage);
        }
        catch (GitHubNotificationsException failure)
        {
            (status, error) = (MarkStatus.Failed, $"Couldn't mark as read. {failure.Message}");
        }

        Update(() =>
        {
            if (epoch != _accountEpoch || !_marks.TryGetValue(thread.Id, out var entry) || entry.Status != MarkStatus.InFlight)
                return;
            // Credentials were renewed meanwhile, so a success is as unknown as an interrupted mark. A refusal is
            // still the answer GitHub gave, and stays to be retried.
            if (entry.Generation != _generation && status == MarkStatus.Succeeded)
                status = MarkStatus.Uncertain;
            _marks[thread.Id] = entry with { Status = status, Settled = ++_sequence, Error = status == MarkStatus.Failed ? error : null };
        });
        return error == PermissionMessage;
    }

    /// <summary>Shows that the thread couldn't be marked without asking GitHub, as a failure that can be retried.</summary>
    public void RecordMarkFailure(NotificationThread thread, string message) => Update(() =>
    {
        if (_account is null || Shown(thread.Id) is not { } shown
            || _marks.TryGetValue(thread.Id, out var existing) && existing.Status is MarkStatus.InFlight or MarkStatus.Succeeded)
            return;
        _marks[thread.Id] = new(shown, MarkStatus.Failed, existing?.Clicked ?? shown.UpdatedAt, ++_sequence, _generation, message);
    });

    private void Update(Action change)
    {
        bool changed;
        lock (_lock)
        {
            change();
            var rows = ShownThreads()
                .Select(thread => _marks.GetValueOrDefault(thread.Id) switch
                {
                    // A feed with read threads keeps listing a thread once it's read.
                    { Status: MarkStatus.Succeeded } => feed.All
                        ? new NotificationRow(thread with { Unread = false }, NotificationMarkState.None, null) : null,
                    { Status: MarkStatus.InFlight } => new NotificationRow(thread, NotificationMarkState.Marking, null),
                    { Status: MarkStatus.Failed, Error: var error } => new NotificationRow(thread, NotificationMarkState.Failed, error),
                    _ => new NotificationRow(thread, NotificationMarkState.None, null),
                })
                .OfType<NotificationRow>()
                .ToImmutableArray();
            changed = !rows.SequenceEqual(Current.Rows) || Current.AccountEpoch != _accountEpoch;
            if (changed)
                Current = new(rows, _accountEpoch);
        }
        if (changed)
            Changed?.Invoke();
    }

    /// <summary>
    /// The latest load's threads, then threads it left out whose marking hasn't settled: a load that started earlier
    /// can't tell whether a failure still applies.
    /// </summary>
    private IEnumerable<NotificationThread> ShownThreads()
    {
        var latest = _latest?.Threads ?? [];
        var ids = latest.Select(thread => thread.Id).ToHashSet(StringComparer.Ordinal);
        return latest.Concat(_marks.Values
            .Where(entry => entry.Status is MarkStatus.InFlight or MarkStatus.Failed && !ids.Contains(entry.Thread.Id))
            .OrderByDescending(entry => entry.Thread.UpdatedAt)
            .ThenBy(entry => entry.Thread.Id, StringComparer.Ordinal)
            .Select(entry => entry.Thread));
    }

    private NotificationThread? Shown(string id) => ShownThreads().FirstOrDefault(thread => thread.Id == id);
}
