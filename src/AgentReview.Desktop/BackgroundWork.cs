using Avalonia.Threading;

namespace AgentReview.Desktop;

/// <summary>
/// The work a window starts without awaiting it: fire-and-forget tasks, running <c>async void</c> handlers, and
/// callbacks posted to the UI thread. Production never waits on it; tests wait until it's all done before asserting,
/// rather than polling for its effects.
/// </summary>
internal sealed class BackgroundWork(Action<Action>? enqueue = null, TaskScheduler? continuationScheduler = null)
{
    private const int MaximumRounds = 100;

    private readonly Action<Action> _enqueue = enqueue ?? (action => Dispatcher.UIThread.Post(action));
    private readonly TaskScheduler _continuationScheduler = continuationScheduler ?? TaskScheduler.Default;
    private readonly Lock _gate = new();
    private readonly HashSet<Task> _pending = [];
    private int _handlers;
    private TaskCompletionSource? _handlersDone;
    private int _posted;
    private TaskCompletionSource? _postedDone;
    private long _generation;
    private Exception? _firstFault;
    private int _otherFaults;

    public void Track(Task task)
    {
        bool pending;
        lock (_gate)
        {
            _generation++;
            pending = !task.IsCompleted;
            if (pending)
                _pending.Add(task);
            else
                RecordFault(task);
        }

        if (pending)
            task.ContinueWith(Completed, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, _continuationScheduler);
    }

    /// <summary>Counts an <c>async void</c> handler as running until the result is disposed.</summary>
    public IDisposable Begin()
    {
        lock (_gate)
        {
            _generation++;
            _handlers++;
        }

        return new Handler(this);
    }

    /// <summary>
    /// Waits on the user, as a modal dialog does, without counting the handler that waits as busy meanwhile. Only a
    /// handler counted by <see cref="Begin"/> may call this.
    /// </summary>
    public async Task ForUserAsync(Task wait)
    {
        EndHandler();
        try
        {
            await wait;
        }
        finally
        {
            lock (_gate)
            {
                _generation++;
                _handlers++;
            }
        }
    }

    private void EndHandler()
    {
        TaskCompletionSource? done = null;
        lock (_gate)
        {
            if (--_handlers == 0)
                (done, _handlersDone) = (_handlersDone, null);
        }

        done?.TrySetResult();
    }

    /// <summary>Runs <paramref name="action"/> on the UI thread, counting it as work until it has run.</summary>
    public void Post(Action action)
    {
        lock (_gate)
        {
            _generation++;
            _posted++;
        }

        var ended = 0;
        void Finish()
        {
            if (Interlocked.Exchange(ref ended, 1) == 0)
                EndPost();
        }

        try
        {
            _enqueue(() =>
            {
                try
                {
                    action();
                }
                finally
                {
                    Finish();
                }
            });
        }
        catch
        {
            Finish();
            throw;
        }
    }

    private void EndPost()
    {
        TaskCompletionSource? done = null;
        lock (_gate)
        {
            if (--_posted == 0)
                (done, _postedDone) = (_postedDone, null);
        }

        done?.TrySetResult();
    }

    /// <summary>
    /// Waits until all tracked work has finished and the UI thread has run everything queued, including work that
    /// work started, then throws the first fault any of it recorded.
    /// </summary>
    public async Task IdleAsync()
    {
        for (var round = 0; ; round++)
        {
            Task[] pending;
            Task handlers;
            Task posted;
            long generation;
            lock (_gate)
            {
                if (round == MaximumRounds)
                    throw new InvalidOperationException(
                        $"Background work kept starting more work after {MaximumRounds} rounds: {_pending.Count} tasks, "
                        + $"{_handlers} handlers, and {_posted} posted callbacks are still pending.");
                pending = [.. _pending];
                handlers = _handlers == 0 ? Task.CompletedTask : (_handlersDone ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                posted = _posted == 0 ? Task.CompletedTask : (_postedDone ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                generation = _generation;
            }

            await Task.WhenAll([.. pending, handlers, posted])
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.SystemIdle);

            lock (_gate)
            {
                foreach (var task in _pending.Where(task => task.IsCompleted).ToArray())
                {
                    if (_pending.Remove(task))
                        RecordFault(task);
                }

                if (_generation == generation && _pending.Count == 0 && _handlers == 0 && _posted == 0)
                    break;
            }
        }

        Exception? fault;
        int others;
        lock (_gate)
        {
            (fault, others) = (_firstFault, _otherFaults);
            (_firstFault, _otherFaults) = (null, 0);
        }

        if (fault is not null)
            throw new InvalidOperationException(
                $"Background work failed{(others > 0 ? $", along with {others} other {(others == 1 ? "fault" : "faults")}" : "")}: {fault.Message}",
                fault);
    }

    private void Completed(Task task)
    {
        lock (_gate)
        {
            if (_pending.Remove(task))
                RecordFault(task);
        }
    }

    private void RecordFault(Task task)
    {
        if (!task.IsFaulted)
            return;

        if (_firstFault is null)
            _firstFault = task.Exception!.InnerExceptions.Count == 1 ? task.Exception.InnerException : task.Exception;
        else
            _otherFaults++;
    }

    private sealed class Handler(BackgroundWork owner) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            owner.EndHandler();
        }
    }
}

/// <summary>
/// Runs an action on the UI thread once restarts stop for its delay. Its tick counts as background work; while it's
/// only waiting, nothing does.
/// </summary>
internal sealed class Debounce : IDisposable
{
    private readonly TimeProvider _time;
    private readonly BackgroundWork _work;
    private readonly TimeSpan _delay;
    private readonly Action _tick;
    private ITimer? _timer;
    private int _version;
    private bool _disposed;

    public Debounce(TimeProvider time, BackgroundWork work, TimeSpan delay, Action tick)
    {
        _time = time;
        _work = work;
        _delay = delay;
        _tick = tick;
    }

    public void Restart()
    {
        if (_disposed)
            return;
        _timer?.Dispose();
        // Each start gets its own timer and version, so a callback from an earlier start that's already running on the
        // timer thread can't take this start's version and tick early.
        var version = ++_version;
        _timer = _time.CreateTimer(_ => Fire(version), null, _delay, Timeout.InfiniteTimeSpan);
    }

    public void Stop()
    {
        if (_disposed)
            return;
        _version++;
        _timer?.Dispose();
        _timer = null;
    }

    private void Fire(int version) => _work.Post(() =>
    {
        // A restart or stop after the timer fired, or closing the window, supersedes this tick.
        if (!_disposed && version == _version)
            _tick();
    });

    public void Dispose()
    {
        _disposed = true;
        _timer?.Dispose();
    }
}
