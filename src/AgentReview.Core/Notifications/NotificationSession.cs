using System.Collections.Immutable;

namespace AgentReview.Core.Notifications;

public enum NotificationMarkState { None, Marking, Failed }

/// <summary>A thread to show, with the state of marking it read.</summary>
public sealed record NotificationRow(NotificationThread Thread, NotificationMarkState Mark, string? Error);

/// <summary>The rows to show, with the account change they belong to, so rows are never paired with another account.</summary>
public sealed record NotificationRows(ImmutableArray<NotificationRow> Rows, long AccountEpoch);

/// <summary>
/// The notifications of the verified account, with the marks made from them. Load starts and mark settlements share one
/// sequence, so a load that started before a mark settled can't undo it: a read thread stays hidden, and a failure stays
/// shown, until a load that started later says otherwise. Entries belong to one verified account and are dropped when it
/// changes; a completion from before that change is ignored.
/// </summary>
public sealed class NotificationSession(NotificationFeed feed, GitHubNotificationsClient client)
{
    private enum MarkStatus { InFlight, Succeeded, Failed, Uncertain }

    /// <param name="Clicked">The thread's last update when it was marked, so later activity shows it again.</param>
    private sealed record Entry(MarkStatus Status, DateTimeOffset Clicked, long Settled, long Generation, string? Error);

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
    private long _latestStart = -1;
    private long _loadStart;

    public ImmutableArray<NotificationRow> Rows => Current.Rows;

    /// <summary>Changes only together with <see cref="Rows"/>, in one value.</summary>
    public NotificationRows Current { get; private set; } = new([], 0);

    /// <summary>Raised after <see cref="Rows"/> changes, on whatever thread made the change.</summary>
    public event Action? Changed;

    /// <summary>Loads every unread thread. A load that started before the latest one published changes nothing.</summary>
    public async Task<NotificationSnapshot> LoadAsync(GitHubCredential credential, CancellationToken cancellationToken)
    {
        long start;
        lock (_lock)
        {
            start = _loadStart = ++_sequence;
            _generation = Math.Max(_generation, credential.Generation);
        }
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
                if (start != _loadStart || credential.Generation != _generation || _account is not { } shown
                    || shown.Id == verified.Id)
                    return;
                _marks.Clear();
                _accountEpoch++;
                _account = verified;
                _latest = null;
                _latestStart = start;
                failure.AccountChanged = true;
            });
            throw;
        }
        Update(() =>
        {
            // Only the latest load with the current sign-in may replace what's shown.
            if (start < _latestStart || credential.Generation != _generation)
                return;
            if (_account?.Id != snapshot.Account.Id)
            {
                _marks.Clear();
                _accountEpoch++;
            }
            _account = snapshot.Account;
            _latest = snapshot;
            _latestStart = start;
            var present = snapshot.Threads.ToDictionary(thread => thread.Id, StringComparer.Ordinal);
            foreach (var (id, entry) in _marks.ToArray())
            {
                var newer = present.TryGetValue(id, out var thread) && thread.UpdatedAt > entry.Clicked;
                var later = start > entry.Settled;
                var settled = entry.Status switch
                {
                    MarkStatus.InFlight => false,
                    MarkStatus.Succeeded => newer || later && thread is null,
                    // An error stays until a load that started after it shows it no longer applies.
                    MarkStatus.Failed => later && (newer || thread is null),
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
            if (_account is not { } current || _latest?.Threads.Any(shown => shown.Id == thread.Id) != true
                || _marks.TryGetValue(thread.Id, out var existing) && existing.Status is MarkStatus.InFlight or MarkStatus.Succeeded)
                return;
            account = current;
            epoch = _accountEpoch;
            _generation = Math.Max(_generation, credential.Generation);
            _marks[thread.Id] = new(MarkStatus.InFlight, existing?.Clicked ?? thread.UpdatedAt, long.MaxValue,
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
        if (_account is null || _latest?.Threads.Any(shown => shown.Id == thread.Id) != true
            || _marks.TryGetValue(thread.Id, out var existing) && existing.Status is MarkStatus.InFlight or MarkStatus.Succeeded)
            return;
        _marks[thread.Id] = new(MarkStatus.Failed, existing?.Clicked ?? thread.UpdatedAt, ++_sequence, _generation, message);
    });

    private void Update(Action change)
    {
        bool changed;
        lock (_lock)
        {
            change();
            var rows = _latest is null ? [] : _latest.Threads
                .Select(thread => _marks.GetValueOrDefault(thread.Id) switch
                {
                    { Status: MarkStatus.Succeeded } => null,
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
}
