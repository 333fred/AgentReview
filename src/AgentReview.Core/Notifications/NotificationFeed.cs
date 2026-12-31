using System.Collections.Immutable;
using System.Globalization;

namespace AgentReview.Core.Notifications;

/// <summary>
/// Assembles every thread from a complete chain of pages: unread ones, or with <paramref name="all"/> read ones too. Each
/// page is cached for the verified account with the validators from the response it was parsed from, so a 304 reuses
/// exactly that page. GitHub's numbered pages aren't a
/// point-in-time snapshot: rows that shift between requests may be missed until the next load, though duplicates and a
/// changed first page are detected and retried once. Loads never overlap.
/// </summary>
public sealed class NotificationFeed(GitHubNotificationsClient client, bool all = false)
{
    internal const int MaxPages = 200;

    private readonly SemaphoreSlim _running = new(1, 1);
    private long _accountId;
    private Dictionary<int, NotificationPage> _pages = [];

    /// <summary>Whether read threads are included.</summary>
    public bool All => all;

    public async Task<NotificationSnapshot> LoadAsync(GitHubCredential credential, CancellationToken cancellationToken)
    {
        await _running.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var account = await client.GetAccountAsync(credential, cancellationToken).ConfigureAwait(false);
            if (account.Id != _accountId)
            {
                _pages = [];
                _accountId = account.Id;
            }

            // GitHub may ask any response for a longer wait, including one from an attempt that had to be retried.
            var poll = GitHubNotificationsClient.MinimumWait;
            void Wait(TimeSpan interval) => poll = Max(poll, interval);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var threads = await LoadChainAsync(credential, account, Wait, cancellationToken).ConfigureAwait(false);
                    return new(account, threads, client.Time.GetUtcNow(), poll);
                }
                catch (GitHubNotificationsException error) when (error.Kind == NotificationFailureKind.Inconsistent && attempt == 0)
                {
                }
                catch (GitHubNotificationsException error)
                {
                    error.Account = account;
                    error.PollInterval = Max(poll, error.PollInterval ?? TimeSpan.Zero);
                    throw;
                }
            }
        }
        finally
        {
            _running.Release();
        }
    }

    private async Task<ImmutableArray<NotificationThread>> LoadChainAsync(GitHubCredential credential, GitHubAccount account,
        Action<TimeSpan> wait, CancellationToken cancellationToken)
    {
        var threads = ImmutableArray.CreateBuilder<NotificationThread>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var page = 1;
        for (; ; page++)
        {
            if (page > MaxPages)
                throw new GitHubNotificationsException(NotificationFailureKind.TooMany,
                    $"There are more than {(MaxPages * GitHubNotificationsClient.PageSize).ToString("N0", CultureInfo.InvariantCulture)} {(all ? "" : "unread ")}notifications, too many to show completely.");
            var result = await FetchAsync(credential, account, page, wait, cancellationToken).ConfigureAwait(false);
            foreach (var thread in result.Page.Threads)
            {
                if (!seen.Add(thread.Id))
                    throw GitHubNotificationsClient.Inconsistent();
                threads.Add(thread);
            }
            if (!result.Page.HasNext)
                break;
        }

        foreach (var stale in _pages.Keys.Where(number => number > page).ToArray())
            _pages.Remove(stale);

        // Best effort: activity during a longer chain usually changes the first page.
        if (page > 1)
        {
            var first = _pages[1];
            var recheck = await FetchAsync(credential, account, 1, wait, cancellationToken).ConfigureAwait(false);
            if (!recheck.NotModified && (recheck.Page.HasNext != first.HasNext
                || !recheck.Page.Threads.Select(Version).SequenceEqual(first.Threads.Select(Version))))
                throw GitHubNotificationsClient.Inconsistent();
        }

        return threads.ToImmutable();
    }

    /// <summary>Fetches one page and caches it with its validators.</summary>
    /// <remarks>Folds the wait of every response GitHub sent, including one rejected as inconsistent.</remarks>
    private async Task<NotificationPageResult> FetchAsync(GitHubCredential credential, GitHubAccount account, int page,
        Action<TimeSpan> wait, CancellationToken cancellationToken)
    {
        try
        {
            var result = await client.GetPageAsync(credential, account, page, _pages.GetValueOrDefault(page), cancellationToken, all)
                .ConfigureAwait(false);
            wait(result.PollInterval);
            _pages[page] = result.Page;
            return result;
        }
        catch (GitHubNotificationsException error) when (error.Kind == NotificationFailureKind.Inconsistent)
        {
            if (error.PollInterval is { } interval)
                wait(interval);
            // Resending the same validators would get the same contradictory reply, so the next request is unconditional.
            _pages.Remove(page);
            throw;
        }
    }

    private static (string, DateTimeOffset) Version(NotificationThread thread) => (thread.Id, thread.UpdatedAt);

    private static TimeSpan Max(TimeSpan first, TimeSpan second) => first > second ? first : second;
}

/// <summary>When to poll next. Auth and permission failures suspend polling until the user acts.</summary>
public static class NotificationPollPolicy
{
    public static readonly TimeSpan MaximumBackoff = TimeSpan.FromMinutes(15);

    public static DateTimeOffset AfterSuccess(DateTimeOffset now, TimeSpan pollInterval) =>
        now + (pollInterval > GitHubNotificationsClient.MinimumWait ? pollInterval : GitHubNotificationsClient.MinimumWait);

    /// <param name="consecutiveFailures">Failures in a row, including this one.</param>
    /// <returns>Null when polling is suspended.</returns>
    public static DateTimeOffset? AfterFailure(DateTimeOffset now, GitHubNotificationsException failure, int consecutiveFailures)
    {
        if (failure.Kind is NotificationFailureKind.Auth or NotificationFailureKind.Permission)
            return null;
        var backoff = GitHubNotificationsClient.MinimumWait * Math.Pow(2, Math.Clamp(consecutiveFailures - 1, 0, 10));
        var wait = backoff < MaximumBackoff ? backoff : MaximumBackoff;
        // GitHub's interval isn't capped: the backoff limit bounds only our own waiting.
        if (failure.PollInterval is { } interval && interval > wait)
            wait = interval;
        var next = now + wait;
        return failure.NotBefore is { } notBefore && notBefore > next ? notBefore : next;
    }
}
