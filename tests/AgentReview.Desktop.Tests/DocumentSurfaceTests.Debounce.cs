using Avalonia.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    [TestMethod]
    public Task BackgroundWorkWaitsForPostPausedBeforeDispatcherEnqueue() => s_session.Dispatch<bool>(async () =>
    {
        var enteredEnqueue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseEnqueue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = new BackgroundWork(callback =>
        {
            enteredEnqueue.TrySetResult();
            releaseEnqueue.Task.GetAwaiter().GetResult();
            Dispatcher.UIThread.Post(callback);
        });

        var ran = false;
        var followUpRan = false;
        var poster = Task.Run(() => work.Post(() =>
        {
            ran = true;
            Dispatcher.UIThread.Post(() => followUpRan = true, DispatcherPriority.Background);
        }), TestContext.CancellationToken);
        try
        {
            await WaitForSignal(enteredEnqueue.Task);

            var idle = work.IdleAsync();
            // Hold the gap past BackgroundWork's 100-round cap so polling SystemIdle without awaiting _postedDone fails deterministically.
            for (var round = 0; round <= 105; round++)
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.SystemIdle);
            Assert.IsFalse(idle.IsFaulted, $"IdleAsync faulted while post was pending: {idle.Exception}");
            Assert.IsFalse(idle.IsCompleted, "IdleAsync must wait for the pending post instead of completing or spinning out.");

            releaseEnqueue.TrySetResult();
            await WaitForSignal(poster);
            await WaitForSignal(idle);
            Assert.IsTrue(ran);
            Assert.IsTrue(followUpRan);
        }
        finally
        {
            releaseEnqueue.TrySetResult();
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task BackgroundWorkCleansUpFailedAndCanceledPosts() => s_session.Dispatch<bool>(async () =>
    {
        // Enqueue canceled while IdleAsync is already waiting on the registration/enqueue gap.
        var enteredEnqueue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseEnqueue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = new BackgroundWork(_ =>
        {
            enteredEnqueue.TrySetResult();
            releaseEnqueue.Task.GetAwaiter().GetResult();
            throw new OperationCanceledException("enqueue canceled");
        });
        var poster = Task.Run(() => work.Post(() => { }), TestContext.CancellationToken);
        try
        {
            await WaitForSignal(enteredEnqueue.Task);
            var idle = work.IdleAsync();
            for (var round = 0; round <= 105; round++)
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.SystemIdle);
            Assert.IsFalse(idle.IsFaulted, $"IdleAsync faulted while post was pending: {idle.Exception}");
            Assert.IsFalse(idle.IsCompleted);

            releaseEnqueue.TrySetResult();
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => WaitForSignal(poster));
            await WaitForSignal(idle);
        }
        finally
        {
            releaseEnqueue.TrySetResult();
        }

        // Synchronous enqueue where the callback throws must only decrement once.
        var syncWork = new BackgroundWork(callback => callback());
        Assert.ThrowsExactly<InvalidOperationException>(() => syncWork.Post(() => throw new InvalidOperationException("sync boom")));
        await WaitForSignal(syncWork.IdleAsync());

        // Callback throwing on the dispatcher still propagates to the dispatcher and releases IdleAsync.
        InvalidOperationException? dispatched = null;
        var failingCallbackWork = new BackgroundWork(callback => Dispatcher.UIThread.Post(() =>
        {
            try
            {
                callback();
            }
            catch (InvalidOperationException error)
            {
                dispatched = error;
            }
        }));
        failingCallbackWork.Post(() => throw new InvalidOperationException("callback boom"));
        await WaitForSignal(failingCallbackWork.IdleAsync());
        Assert.AreEqual("callback boom", dispatched?.Message);

        // Posted callbacks starting canceled vs faulted tracked work preserve cancellation/fault reporting.
        var trackedWork = new BackgroundWork();
        trackedWork.Post(() => trackedWork.Track(Task.FromCanceled(new CancellationToken(canceled: true))));
        await WaitForSignal(trackedWork.IdleAsync());

        trackedWork.Post(() => trackedWork.Track(Task.FromException(new InvalidOperationException("tracked boom"))));
        var fault = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => WaitForSignal(trackedWork.IdleAsync()));
        Assert.AreEqual("tracked boom", fault.InnerException?.Message);
        await WaitForSignal(trackedWork.IdleAsync());
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task BackgroundWorkDoesNotExhaustRoundsWhileTaskCompletionContinuationIsQueued() =>
        s_session.Dispatch<bool>(async () =>
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var continuationScheduler = new HeldTaskScheduler();
            var work = new BackgroundWork(continuationScheduler: continuationScheduler);
            work.Track(completion.Task);
            try
            {
                var idle = work.IdleAsync();
                completion.SetResult();
                await WaitForSignal(continuationScheduler.Queued.Task);

                for (var round = 0; round <= 105 && !idle.IsCompleted; round++)
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.SystemIdle);

                Assert.IsFalse(idle.IsFaulted,
                    $"IdleAsync exhausted its rounds while the task completion continuation was queued: {idle.Exception}");
                await WaitForSignal(idle);
            }
            finally
            {
                continuationScheduler.RunQueuedTasks();
            }

            return true;
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task DebounceIgnoresACallbackFromBeforeItsRestart() => s_session.Dispatch<bool>(async () =>
    {
        var time = new HeldTimers();
        var work = new BackgroundWork();
        var ticks = 0;
        using var debounce = new Debounce(time, work, TimeSpan.FromMilliseconds(100), () => ticks++);
        debounce.Restart();
        var early = time.Callbacks[^1];
        debounce.Restart();

        // The first start's timer fired on its own thread just as the restart ran on the UI thread.
        early();
        await work.IdleAsync();
        Assert.AreEqual(0, ticks, "A callback from before the restart doesn't tick before the restarted delay.");

        time.Callbacks[^1]();
        await work.IdleAsync();
        Assert.AreEqual(1, ticks);
        return true;
    }, TestContext.CancellationToken);

    /// <summary>A clock whose timers only fire when the test calls their callbacks, even after they're disposed.</summary>
    private sealed class HeldTimers : TimeProvider
    {
        public List<Action> Callbacks { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Callbacks.Add(() => callback(state));
            return new Timer();
        }

        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class HeldTaskScheduler : TaskScheduler
    {
        private readonly Queue<Task> _queuedTasks = new();

        public TaskCompletionSource Queued { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override IEnumerable<Task>? GetScheduledTasks()
        {
            lock (_queuedTasks)
                return _queuedTasks.ToArray();
        }

        protected override void QueueTask(Task task)
        {
            lock (_queuedTasks)
                _queuedTasks.Enqueue(task);
            Queued.TrySetResult();
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        public void RunQueuedTasks()
        {
            while (true)
            {
                Task? task;
                lock (_queuedTasks)
                    task = _queuedTasks.TryDequeue(out var queued) ? queued : null;
                if (task is null)
                    return;
                TryExecuteTask(task);
            }
        }
    }
}
