namespace AgentReview.Core;

/// <summary>Owns one latest request. All operations must be serialized by the owner.</summary>
internal sealed class LatestOnly
{
    private Lease? _running;
    private Identity? _identity;

    public bool IsRunning => _running is not null;

    public Lease Begin(CancellationToken lifetime = default)
    {
        var previous = _running;
        var identity = new Identity(lifetime);
        var lease = new Lease(this, lifetime);
        _identity = identity;
        _running = lease;
        previous?.Cancel();
        return lease;
    }

    public void Invalidate()
    {
        var previous = _running;
        _identity = null;
        _running = null;
        previous?.Cancel();
    }

    public Stamp Capture() => new(this, _identity);

    internal sealed record Identity(CancellationToken Lifetime);

    internal readonly struct Stamp(LatestOnly owner, Identity? identity)
    {
        public bool IsCurrent => identity is not null && !identity.Lifetime.IsCancellationRequested
            && ReferenceEquals(owner._identity, identity);
    }

    internal sealed class Lease : IDisposable
    {
        private readonly LatestOnly _owner;
        private readonly CancellationTokenSource _cancellation;

        internal Lease(LatestOnly owner, CancellationToken lifetime)
        {
            _owner = owner;
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        }

        public CancellationToken Token => _cancellation.Token;

        public bool TryApply(Action commit)
        {
            if (!ReferenceEquals(_owner._running, this) || _cancellation.IsCancellationRequested)
                return false;
            commit();
            return true;
        }

        internal void Cancel() => _cancellation.Cancel();

        public void Dispose()
        {
            if (ReferenceEquals(_owner._running, this))
                _owner._running = null;
            _cancellation.Dispose();
        }
    }
}
