using AgentReview.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Core.Tests;

[TestClass]
public sealed class LatestOnlyTests
{
    [TestMethod]
    public async Task OlderProducerFinishingWhileNewerRunsCannotPublishOrClearRunning()
    {
        var latest = new LatestOnly();
        string? result = null;
        var olderGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var older = latest.Begin();
        var olderTask = RunProducerAsync(older, olderGate.Task, "A", value => result = value);

        var newerGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newer = latest.Begin();
        var newerTask = RunProducerAsync(newer, newerGate.Task, "B", value => result = value);

        Assert.IsTrue(older.Token.IsCancellationRequested);
        olderGate.SetResult(true);
        await olderTask;

        Assert.IsNull(result);
        Assert.IsTrue(latest.IsRunning, "The older producer's finally block must not clear the newer lease.");

        newerGate.SetResult(true);
        await newerTask;

        Assert.AreEqual("B", result);
        Assert.IsFalse(latest.IsRunning);
    }

    [TestMethod]
    public async Task OlderProducerFinishingAfterNewerCannotReplaceNewerResult()
    {
        var latest = new LatestOnly();
        string? result = null;
        var olderGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var older = latest.Begin();
        var olderTask = RunProducerAsync(older, olderGate.Task, "A", value => result = value);

        var newerGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newer = latest.Begin();
        var newerTask = RunProducerAsync(newer, newerGate.Task, "B", value => result = value);

        newerGate.SetResult(true);
        await newerTask;
        Assert.AreEqual("B", result);

        olderGate.SetResult(true);
        await olderTask;

        Assert.AreEqual("B", result);
        Assert.IsFalse(latest.IsRunning);
    }

    [TestMethod]
    public void CompletedStampSurvivesCompletionButNotReplacementOrInvalidation()
    {
        var latest = new LatestOnly();
        using (latest.Begin())
        {
            var completed = latest.Capture();
            Assert.IsTrue(completed.IsCurrent);
        }

        var stamp = latest.Capture();
        Assert.IsTrue(stamp.IsCurrent);
        using var newer = latest.Begin();
        Assert.IsFalse(stamp.IsCurrent);
        var active = latest.Capture();
        latest.Invalidate();
        Assert.IsFalse(active.IsCurrent);
        Assert.IsFalse(latest.IsRunning);
        Assert.IsFalse(newer.TryApply(() => Assert.Fail("Invalidated work cannot publish.")));
    }

    [TestMethod]
    public void LifetimeCancellationRevokesCapturedAuthority()
    {
        var latest = new LatestOnly();
        using var lifetime = new CancellationTokenSource();
        using var lease = latest.Begin(lifetime.Token);
        var stamp = latest.Capture();
        lifetime.Cancel();

        Assert.IsFalse(stamp.IsCurrent);
        Assert.IsFalse(lease.TryApply(() => Assert.Fail("Canceled work cannot publish.")));
    }

    private static async Task RunProducerAsync(
        LatestOnly.Lease lease,
        Task gate,
        string value,
        Action<string> publish)
    {
        try
        {
            // Intentionally do not observe lease.Token: the producer may finish after cancellation.
            await gate;
            lease.TryApply(() => publish(value));
        }
        finally
        {
            lease.Dispose();
        }
    }
}
