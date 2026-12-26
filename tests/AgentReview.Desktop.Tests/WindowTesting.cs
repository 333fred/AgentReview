using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AgentReview.Core;
using AgentReview.Core.FileWatching;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

/// <summary>A clock that only moves when a test moves it, firing the timers that come due on the test's thread.</summary>
internal sealed class FakeTime : TimeProvider
{
    private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
    private readonly Lock _gate = new();
    private readonly List<Timer> _timers = [];
    private long _now = TimeSpan.TicksPerDay;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (_gate)
            return _now;
    }

    public override DateTimeOffset GetUtcNow() => _start + TimeSpan.FromTicks(GetTimestamp() - TimeSpan.TicksPerDay);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        lock (_gate)
            _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves the clock forward, firing each timer that comes due on the way.</summary>
    public void Advance(TimeSpan by)
    {
        long target;
        lock (_gate)
            target = _now + by.Ticks;
        while (FireNext(target))
        {
        }

        lock (_gate)
            _now = Math.Max(_now, target);
    }

    /// <summary>Moves the clock to the next timer and fires it, returning false when no timer is waiting.</summary>
    public bool AdvanceToNextTimer() => FireNext(long.MaxValue);

    /// <summary>Fires the timers already due, returning whether any were.</summary>
    public bool FireDue()
    {
        var fired = false;
        while (FireNext(GetTimestamp()))
            fired = true;
        return fired;
    }

    private bool FireNext(long limit)
    {
        Timer? next;
        lock (_gate)
        {
            next = _timers.Where(timer => timer.Due is { } due && due <= limit).MinBy(timer => timer.Due);
            if (next is null)
                return false;
            _now = Math.Max(_now, next.Due!.Value);
            next.Due = next.Period is { } period ? _now + Math.Max(period, 1) : null;
        }

        next.Fire();
        return true;
    }

    private sealed class Timer(FakeTime owner, TimerCallback callback, object? state) : ITimer
    {
        public long? Due { get; set; }
        public long? Period { get; set; }

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                if (!owner._timers.Contains(this))
                    return false;
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + Math.Max(dueTime.Ticks, 0);
                Period = period == Timeout.InfiniteTimeSpan || period == TimeSpan.Zero ? null : period.Ticks;
            }

            return true;
        }

        public void Dispose()
        {
            lock (owner._gate)
                owner._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>File watchers whose changes the test raises, instead of the file system.</summary>
internal sealed class FakeWatches
{
    private readonly Lock _gate = new();
    private readonly List<Source> _sources = [];

    public FakeWatches() => Service = new FileWatchService((path, recursive) =>
    {
        var source = new Source(this, path, recursive);
        lock (_gate)
            _sources.Add(source);
        return source;
    });

    public FileWatchService Service { get; }

    /// <summary>Reports a change to <paramref name="path"/> through the watchers that cover it.</summary>
    public void Raise(string path, FileChangeKind kind = FileChangeKind.Changed)
    {
        path = FileWatchService.Normalize(path);
        Source[] covering;
        lock (_gate)
            covering = [.. _sources.Where(source => source.Recursive
                ? FileWatchService.IsUnder(path, source.Path)
                : string.Equals(Path.GetDirectoryName(path), source.Path, StringComparison.OrdinalIgnoreCase))];
        Assert.IsNotEmpty(covering, $"Nothing watches {path}.");
        foreach (var source in covering)
            source.Raise(new(path, kind));
    }

    private sealed class Source(FakeWatches owner, string path, bool recursive) : WatchSource
    {
        public string Path { get; } = FileWatchService.Normalize(path);
        public bool Recursive { get; } = recursive;

        public void Raise(FileChange change) => OnChanged(change);

        public override void Dispose()
        {
            lock (owner._gate)
                owner._sources.Remove(this);
        }
    }
}

public sealed partial class DocumentSurfaceTests
{
    private static readonly TimeSpan s_waitLimit = TimeSpan.FromSeconds(10);

    private static ReviewWindow? s_lastWindow;

    /// <summary>The clock this test's windows debounce and coalesce with.</summary>
    private FakeTime Time { get; } = new();

    /// <summary>The watchers this test's windows follow checkouts with.</summary>
    private FakeWatches Watches { get; } = new();

    /// <summary>An empty session folder, so no test lists the machine's own Copilot sessions.</summary>
    private SessionCatalog Sessions { get; } = new(Path.Combine(Path.GetTempPath(), $"sessions-{Guid.NewGuid():N}"), _ => false);

    [ClassInitialize]
    public static void Initialize(TestContext _)
    {
        s_session = Avalonia.Headless.HeadlessUnitTestSession.StartNew(typeof(TestBootstrap));
        // So a failed wait can report the status of the window it was waiting on.
        s_session.Dispatch(() => Window.WindowOpenedEvent.AddClassHandler<ReviewWindow>((window, _) => s_lastWindow = window,
            RoutingStrategies.Direct), CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Waits for work the window doesn't track, such as an editor's own timers or the clipboard. Window work is waited
    /// for with <see cref="SettleAsync"/> instead.
    /// </summary>
    private static async Task WaitFor(Func<bool> done, ReviewWindow? window = null, TimeSpan? timeout = null,
        [CallerArgumentExpression(nameof(done))] string condition = "")
    {
        var limit = timeout ?? s_waitLimit;
        var elapsed = Stopwatch.StartNew();
        while (!done())
        {
            if (elapsed.Elapsed > limit)
                Assert.Fail($"Timed out after {elapsed.Elapsed.TotalSeconds:0.0} s waiting for {condition}. {StatusOf(window)}");
            await Task.Delay(10);
        }
    }

    /// <summary>Waits until the window has finished all the work it started, failing with any error in it.</summary>
    private static async Task IdleAsync(ReviewWindow window, TimeSpan? timeout = null)
    {
        var limit = timeout ?? s_waitLimit;
        var elapsed = Stopwatch.StartNew();
        try
        {
            await window.IdleAsync().WaitAsync(limit);
        }
        catch (TimeoutException)
        {
            Assert.Fail($"Timed out after {elapsed.Elapsed.TotalSeconds:0.0} s waiting for the window's background work. {StatusOf(window)}");
        }
    }

    /// <summary>
    /// Waits for a step the test's own fakes signal, or a task the test started, failing with what it waited for if it
    /// hangs. The bound is only a hang guard, so it's the same as <see cref="IdleAsync"/>'s.
    /// </summary>
    private async Task WaitForSignal(Task signal, [CallerArgumentExpression(nameof(signal))] string what = "")
    {
        var elapsed = Stopwatch.StartNew();
        try
        {
            await signal.WaitAsync(s_waitLimit, TestContext.CancellationToken);
        }
        catch (TimeoutException) when (!signal.IsCompleted)
        {
            await FailWaiting(what, elapsed);
        }
    }

    /// <inheritdoc cref="WaitForSignal(Task, string)"/>
    private async Task<T> WaitForSignal<T>(Task<T> signal, [CallerArgumentExpression(nameof(signal))] string what = "")
    {
        var elapsed = Stopwatch.StartNew();
        try
        {
            return await signal.WaitAsync(s_waitLimit, TestContext.CancellationToken);
        }
        catch (TimeoutException) when (!signal.IsCompleted)
        {
            await FailWaiting(what, elapsed);
            throw;
        }
    }

    private static async Task FailWaiting(string what, Stopwatch elapsed)
    {
        // Fakes wait off the UI thread, where the window's status can't be read directly.
        var status = Dispatcher.UIThread.CheckAccess() ? StatusOf(null) : await Dispatcher.UIThread.InvokeAsync(() => StatusOf(null));
        Assert.Fail($"Timed out after {elapsed.Elapsed.TotalSeconds:0.0} s waiting for {what}. {status}");
    }
    /// <summary>Closes the window, discarding unsaved edits, then waits for the work closing it started, such as disposing its stores.</summary>
    private static async Task CloseAsync(ReviewWindow window)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Close();
        // With unsaved edits, the first close only asks; closing again discards them.
        if (window.IsVisible)
            window.Close();
        await closed.Task.WaitAsync(s_waitLimit);
        await IdleAsync(window);
    }

    /// <summary>Waits until the window is idle and no timer it started is due.</summary>
    private async Task SettleAsync(ReviewWindow window)
    {
        for (var round = 0; ; round++)
        {
            Assert.IsLessThan(50, round, $"The window's timers kept coming due. {StatusOf(window)}");
            await IdleAsync(window);
            if (!Time.FireDue())
                return;
        }
    }

    /// <summary>Moves the clock past <paramref name="by"/>, then waits for what the timers that came due started.</summary>
    private async Task AdvanceAsync(ReviewWindow window, TimeSpan by)
    {
        await SettleAsync(window);
        Time.Advance(by);
        await SettleAsync(window);
    }

    private static string StatusOf(ReviewWindow? window)
    {
        window ??= s_lastWindow;
        return window is null ? "No window is shown." : $"The window's status is \"{window.FindControl<TextBlock>("Status")?.Text}\".";
    }
}
