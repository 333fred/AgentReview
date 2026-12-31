using Avalonia.Controls;
using Avalonia.Threading;
using AgentReview.Core;

namespace AgentReview.Desktop;

internal enum DiscoveryState { Idle, Loading, Populated, Empty, Failed, Refreshing, Stale, Closed }

/// <summary>Opens what a page lists, in the window showing the page. Neither adds anything to a workspace.</summary>
internal interface IDiscoveryOpener
{
    Task<TargetOpenResult> OpenAsync(GitHubItemTarget target);

    /// <summary>Opens a link in the browser, only when it's on <paramref name="host"/>.</summary>
    Task<TargetOpenResult> OpenInBrowserAsync(string host, Uri? webUrl, string label);
}

/// <summary>Hands what a page lists to workspaces, with the same handoff every page uses.</summary>
internal interface IDiscoveryWorkspaces
{
    /// <summary>The workspaces there are now.</summary>
    IReadOnlyList<(Guid Id, string Name)> Workspaces { get; }

    Task<DiscoveryHandoffResult> AddAsync(Guid workspace, GitHubItemTarget target);

    Task<DiscoveryHandoffResult> CreateWorkspaceAsync(GitHubItemTarget target);
}

/// <summary>
/// The app-owned lifetime of one built-in discovery page. Only the UI thread may use it. A load publishes only while it
/// is the page's latest, the page is open, and the account it started under is still current.
/// </summary>
internal sealed class DiscoveryDestination(IDiscoveryProvider provider, Func<long> accountEpoch, CancellationToken windowLifetime,
    TimeProvider time, Action<string> accountSeen, IDiscoveryOpener opener, IDiscoveryWorkspaces workspaces)
    : IDiscoveryDestination, IDiscoveryHost, IDiscoveryOpener, IDiscoveryWorkspaces
{
    // Timers can't wait longer than about 49 days, so a later poll waits again.
    private static readonly TimeSpan s_longestWait = TimeSpan.FromDays(1);
    private readonly LatestOnly _load = new();
    private bool _shown;
    private ITimer? _poll;
    private long _visit;
    private CancellationTokenSource? _visitLifetime;
    private long _snapshotVisit;
    private DiscoverySnapshot? _contentSnapshot;
    private Control? _content;

    public string Kind => provider.Kind;
    public string Name => provider.Name;
    public string Icon => provider.Icon;
    public IDiscoveryProvider Provider => provider;
    public DiscoveryState State { get; private set; }
    public DiscoverySnapshot? Snapshot { get; private set; }
    public string? Error { get; private set; }
    public DateTimeOffset? LoadedAt { get; private set; }

    /// <summary>Whether the snapshot was loaded before the page was last shown, and nothing has replaced it since.</summary>
    public bool IsFromEarlierVisit => Snapshot is not null && _snapshotVisit < _visit;
    public Task CurrentLoad { get; private set; } = Task.CompletedTask;
    public long Showing { get; private set; }
    public long Visit => _visit;
    public CancellationToken VisitLifetime => _visitLifetime?.Token ?? new CancellationToken(canceled: true);
    public long AccountEpoch => accountEpoch();
    public event Action<DiscoveryDestination>? Changed;
    public event Action? LoadEnded;

    /// <summary>The provider's content for the current snapshot, or null when it's empty.</summary>
    public Control? Content => ReferenceEquals(Snapshot, _contentSnapshot) ? _content : null;

    public void Show()
    {
        if (State == DiscoveryState.Closed)
            return;
        if (!_shown)
        {
            _visit++;
            EndVisit();
            _visitLifetime = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime);
        }
        _shown = true;
        if (!_load.IsRunning)
            Refresh();
    }

    public void Refresh()
    {
        if (!_shown)
            return;
        StopPolling();
        Showing++;
        var lease = _load.Begin(windowLifetime);
        State = Snapshot is null ? DiscoveryState.Loading : DiscoveryState.Refreshing;
        CurrentLoad = RunAsync(lease, new DiscoveryContext(accountEpoch(), Snapshot, _visit));
        Changed?.Invoke(this);
    }

    /// <summary>Abandons the load in flight; the page keeps what it last showed.</summary>
    public void Leave()
    {
        _shown = false;
        EndVisit();
        StopPolling();
        if (!_load.IsRunning)
            return;
        _load.Invalidate();
        State = Settled();
        Changed?.Invoke(this);
    }

    /// <summary>Drops everything loaded under the previous account.</summary>
    public void ResetForAccount()
    {
        if (State == DiscoveryState.Closed)
            return;
        EndVisit();
        _load.Invalidate();
        StopPolling();
        Snapshot = _contentSnapshot = null;
        _content = null;
        LoadedAt = null;
        Error = null;
        State = DiscoveryState.Idle;
        Changed?.Invoke(this);
    }

    public void Close()
    {
        _shown = false;
        EndVisit();
        State = DiscoveryState.Closed;
        Snapshot = null;
        _load.Invalidate();
        StopPolling();
    }

    private void EndVisit()
    {
        if (_visitLifetime is not { } lifetime)
            return;
        _visitLifetime = null;
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private async Task RunAsync(LatestOnly.Lease lease, DiscoveryContext context)
    {
        using (lease)
        {
            var token = lease.Token;
            DiscoveryResult? result;
            try
            {
                result = await Task.Run(() => provider.LoadAsync(context, token), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            // A provider failing in any other way, including canceling on its own, is a failure the page shows.
            catch (Exception error)
            {
                result = new DiscoveryResult.Failed(error.Message);
            }

            if (State == DiscoveryState.Closed || context.AccountEpoch != accountEpoch())
                return;
            lease.TryApply(() =>
            {
                // A load that verified another account resets every page, this one included, rather than showing it.
                if (result?.AccountKey is { } account)
                    accountSeen(account);
                if (context.AccountEpoch == accountEpoch())
                    Publish(result, context.Visit);
            });
        }
    }

    Task<TargetOpenResult> IDiscoveryOpener.OpenAsync(GitHubItemTarget target) => opener.OpenAsync(target);

    public void GitHubAccountSeen(string accountKey)
    {
        if (State != DiscoveryState.Closed)
            accountSeen(accountKey);
    }

    Task<TargetOpenResult> IDiscoveryOpener.OpenInBrowserAsync(string host, Uri? webUrl, string label) =>
        opener.OpenInBrowserAsync(host, webUrl, label);

    IReadOnlyList<(Guid Id, string Name)> IDiscoveryWorkspaces.Workspaces => workspaces.Workspaces;

    Task<DiscoveryHandoffResult> IDiscoveryWorkspaces.AddAsync(Guid workspace, GitHubItemTarget target) =>
        workspaces.AddAsync(workspace, target);

    Task<DiscoveryHandoffResult> IDiscoveryWorkspaces.CreateWorkspaceAsync(GitHubItemTarget target) =>
        workspaces.CreateWorkspaceAsync(target);

    private void Publish(DiscoveryResult? result, long visit)
    {
        switch (result)
        {
            case DiscoveryResult.Loaded { Snapshot: { } snapshot }:
                // Content is built before the snapshot is committed, so a provider that can't render it keeps what
                // the page showed before.
                var current = _load.Capture();
                // A provider returns the same snapshot when nothing changed, and the page keeps the content it has.
                var reused = ReferenceEquals(snapshot, _contentSnapshot);
                Control? content = reused ? _content : null;
                string? renderError = null;
                try
                {
                    if (!snapshot.IsEmpty && !reused)
                        content = provider.CreateContent(snapshot, this);
                }
                catch (Exception error)
                {
                    renderError = error.Message;
                }
                // Content may refresh the page while it's built, which supersedes this result.
                if (!current.IsCurrent)
                    return;
                if (renderError is not null)
                {
                    Error = renderError;
                    break;
                }
                Snapshot = _contentSnapshot = snapshot;
                _content = content;
                LoadedAt = time.GetUtcNow();
                _snapshotVisit = visit;
                Error = null;
                break;
            case DiscoveryResult.Failed failed:
                if (failed.DiscardSnapshot)
                {
                    Snapshot = _contentSnapshot = null;
                    _content = null;
                }
                Error = failed.Message;
                break;
            default:
                Error = $"{Name} returned no result.";
                break;
        }
        State = Settled();
        if (_shown && result?.NextPoll is { } next)
            PollAt(next);
        Changed?.Invoke(this);
        // After Changed, so content the load replaced is already off screen.
        if (_shown)
            LoadEnded?.Invoke();
    }

    /// <summary>Loads again at <paramref name="at"/>, unless the page is refreshed, left, or reset first.</summary>
    private void PollAt(DateTimeOffset at)
    {
        ITimer? timer = null;
        var wait = at - time.GetUtcNow();
        timer = time.CreateTimer(_ => Dispatcher.UIThread.Post(() =>
        {
            if (_poll != timer)
                return;
            _poll = null;
            if (time.GetUtcNow() < at)
                PollAt(at);
            else if (!_load.IsRunning)
                Refresh();
        }), null, wait < TimeSpan.Zero ? TimeSpan.Zero : wait < s_longestWait ? wait : s_longestWait, Timeout.InfiniteTimeSpan);
        _poll = timer;
    }

    private void StopPolling()
    {
        _poll?.Dispose();
        _poll = null;
    }

    private DiscoveryState Settled() => Snapshot switch
    {
        null => Error is null ? DiscoveryState.Idle : DiscoveryState.Failed,
        _ when Error is not null => DiscoveryState.Stale,
        { IsEmpty: true } => DiscoveryState.Empty,
        _ => DiscoveryState.Populated,
    };
}
