using Avalonia.Controls;
using AgentReview.Core;

namespace AgentReview.Desktop;

internal enum DiscoveryState { Idle, Loading, Populated, Empty, Failed, Refreshing, Stale, Closed }

/// <summary>
/// The app-owned lifetime of one built-in discovery page. Only the UI thread may use it. A load publishes only while it
/// is the page's latest, the page is open, and the account it started under is still current.
/// </summary>
internal sealed class DiscoveryDestination(IDiscoveryProvider provider, Func<long> accountEpoch, CancellationToken windowLifetime)
    : IDiscoveryDestination, IDiscoveryHost
{
    private readonly LatestOnly _load = new();
    private bool _shown;
    private DiscoverySnapshot? _contentSnapshot;
    private Control? _content;

    public string Name => provider.Name;
    public string Icon => provider.Icon;
    public DiscoveryState State { get; private set; }
    public DiscoverySnapshot? Snapshot { get; private set; }
    public string? Error { get; private set; }
    public Task CurrentLoad { get; private set; } = Task.CompletedTask;
    public event Action<DiscoveryDestination>? Changed;

    /// <summary>The provider's content for the current snapshot, or null when it's empty.</summary>
    public Control? Content => ReferenceEquals(Snapshot, _contentSnapshot) ? _content : null;

    public void Show()
    {
        if (State == DiscoveryState.Closed)
            return;
        _shown = true;
        if (!_load.IsRunning)
            Refresh();
    }

    public void Refresh()
    {
        if (!_shown)
            return;
        var lease = _load.Begin(windowLifetime);
        State = Snapshot is null ? DiscoveryState.Loading : DiscoveryState.Refreshing;
        CurrentLoad = RunAsync(lease, new DiscoveryContext(accountEpoch(), Snapshot));
        Changed?.Invoke(this);
    }

    /// <summary>Abandons the load in flight; the page keeps what it last showed.</summary>
    public void Leave()
    {
        _shown = false;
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
        _load.Invalidate();
        Snapshot = null;
        Error = null;
        State = DiscoveryState.Idle;
        Changed?.Invoke(this);
    }

    public void Close()
    {
        _shown = false;
        State = DiscoveryState.Closed;
        Snapshot = null;
        _load.Invalidate();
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
            lease.TryApply(() => Publish(result));
        }
    }

    private void Publish(DiscoveryResult? result)
    {
        switch (result)
        {
            case DiscoveryResult.Loaded { Snapshot: { } snapshot }:
                // Content is built before the snapshot is committed, so a provider that can't render it keeps what
                // the page showed before.
                var current = _load.Capture();
                Control? content = null;
                string? renderError = null;
                try
                {
                    if (!snapshot.IsEmpty)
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
        Changed?.Invoke(this);
    }

    private DiscoveryState Settled() => Snapshot switch
    {
        null => Error is null ? DiscoveryState.Idle : DiscoveryState.Failed,
        _ when Error is not null => DiscoveryState.Stale,
        { IsEmpty: true } => DiscoveryState.Empty,
        _ => DiscoveryState.Populated,
    };
}
