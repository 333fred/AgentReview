using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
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
}
