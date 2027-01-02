using System.Collections.Concurrent;
using AgentReview.Core;
using AgentReview.Core.Layout;
using AgentReview.Desktop.Docking;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private sealed record GatedSnapshot(string Label, int Count) : DiscoverySnapshot
    {
        public override bool IsEmpty => Count == 0;
    }

    /// <summary>One <see cref="IDiscoveryProvider.LoadAsync"/> call, held until the test releases it.</summary>
    private sealed class LoadCall(DiscoveryContext context, CancellationToken token, bool onUiThread)
    {
        public DiscoveryContext Context => context;
        public CancellationToken Token => token;
        public bool OnUiThread => onUiThread;
        public TaskCompletionSource<DiscoveryResult> Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<DiscoveryResult> Run { get; set; } = null!;
        public void Release(GatedSnapshot snapshot) => Gate.TrySetResult(new DiscoveryResult.Loaded(snapshot));
    }

    private sealed class GatedProvider(string kind, string name) : DiscoveryProvider<GatedSnapshot>
    {
        private readonly ConcurrentQueue<LoadCall> _calls = new();
        private readonly SemaphoreSlim _started = new(0);
        private readonly List<LoadCall> _all = [];
        public List<(GatedSnapshot Snapshot, bool OnUiThread)> Created { get; } = [];
        // A cooperative provider stops when asked to; otherwise it finishes even after cancellation.
        public bool Cooperative { get; set; }
        public Action<IDiscoveryHost>? WhileCreating { get; set; }
        public int CallCount => Volatile.Read(ref _callCount);
        private int _callCount;

        public override string Kind => kind;
        public override string Name => name;
        public override string Icon => name[..1];

        public override Task<DiscoveryResult> LoadAsync(DiscoveryContext context, CancellationToken cancellationToken)
        {
            var call = new LoadCall(context, cancellationToken, Dispatcher.UIThread.CheckAccess());
            call.Run = Cooperative ? call.Gate.Task.WaitAsync(cancellationToken) : call.Gate.Task;
            Interlocked.Increment(ref _callCount);
            lock (_all)
                _all.Add(call);
            _calls.Enqueue(call);
            _started.Release();
            return call.Run;
        }

        protected override Control CreateContent(GatedSnapshot snapshot, IDiscoveryHost host)
        {
            Created.Add((snapshot, Dispatcher.UIThread.CheckAccess()));
            WhileCreating?.Invoke(host);
            if (snapshot.Label == "Unrenderable")
                throw new InvalidOperationException("Can't render this.");
            return new SelectableTextBlock { Text = snapshot.Label, Tag = snapshot };
        }

        public async Task<LoadCall> NextAsync()
        {
            Assert.IsTrue(await _started.WaitAsync(TimeSpan.FromSeconds(30)), $"{name} was never asked to load.");
            Assert.IsTrue(_calls.TryDequeue(out var call));
            return call;
        }

        public void ReleaseAll()
        {
            lock (_all)
            {
                foreach (var call in _all)
                    call.Gate.TrySetResult(new DiscoveryResult.Failed("Released by the test."));
            }
        }
    }

    private sealed record DiscoveryWindow(ReviewWindow Window, GatedProvider Notifications, GatedProvider Insertions,
        WorkspaceRecord? Workspace, WorkspaceLayoutStore? Layouts, ReviewStateStore StateStore);

    private DiscoveryWindow OpenDiscoveryWindow(bool withWorkspace = false, bool trackLayouts = false)
    {
        var workspace = withWorkspace ? new WorkspaceRecord(Guid.NewGuid(), "W", []) : null;
        var database = SeedCatalog(workspace is null ? WorkspaceCatalog.Empty : new WorkspaceCatalog([], [workspace]));
        var layouts = trackLayouts ? new WorkspaceLayoutStore(Path.ChangeExtension(database, ".layouts.db")) : null;
        var notifications = new GatedProvider("notifications", "Notifications");
        var insertions = new GatedProvider("insertions", "Insertions and flows");
        var stateStore = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database), reviewState: stateStore,
            sessions: Sessions, layouts: layouts, watchers: Watches.Service, time: Time, discovery: [notifications, insertions]);
        window.Show();
        return new(window, notifications, insertions, workspace, layouts, stateStore);
    }

    private static async Task CloseDiscoveryWindow(DiscoveryWindow opened)
    {
        opened.Notifications.ReleaseAll();
        opened.Insertions.ReleaseAll();
        if (opened.Window.IsVisible)
            await CloseAsync(opened.Window);
    }

    private static DiscoveryDestination Page(ReviewWindow window, string name) =>
        window.DiscoveryPagesForTesting.Single(page => page.Name == name);

    /// <summary>The snapshot whose provider content is on screen, or null.</summary>
    private static object? ShownSnapshot(ReviewWindow window) =>
        window.FindControl<Border>("DiscoveryPage")!.IsVisible
            ? (window.FindControl<ContentControl>("DiscoveryContent")!.Content as Control)?.Tag : null;

    private static string? DiscoveryStatus(ReviewWindow window) =>
        window.FindControl<SelectableTextBlock>("DiscoveryMessage") is { IsVisible: true } message ? message.Text : null;

    private static string? DiscoveryFailure(ReviewWindow window) =>
        window.FindControl<Border>("DiscoveryError")!.IsVisible
            ? window.FindControl<SelectableTextBlock>("DiscoveryErrorText")!.Text : null;

    private static void ClickNamed(ReviewWindow window, string name) =>
        window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    /// <summary>Starts a load with <paramref name="start"/> and returns its call and the page's handling of it.</summary>
    private static async Task<(LoadCall Call, Task Handled)> StartLoad(GatedProvider provider, DiscoveryDestination page,
        Action start)
    {
        start();
        var handled = page.CurrentLoad;
        return (await provider.NextAsync(), handled);
    }

    private static async Task<GatedSnapshot> Populate(GatedProvider provider, DiscoveryDestination page, Action start,
        string label)
    {
        var (call, handled) = await StartLoad(provider, page, start);
        var snapshot = new GatedSnapshot(label, 1);
        call.Release(snapshot);
        await handled;
        return snapshot;
    }

    [TestMethod]
    public Task DiscoveryShowsLoadingPopulatedAndEmptyFromTheProvider() => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow();
        var (window, provider) = (opened.Window, opened.Notifications);
        try
        {
            await IdleAsync(window);
            var page = Page(window, "Notifications");
            var (first, firstHandled) = (await provider.NextAsync(), page.CurrentLoad);
            Assert.AreEqual("Loading...", DiscoveryStatus(window));
            Assert.IsNull(ShownSnapshot(window));
            Assert.IsFalse(first.OnUiThread, "Providers load off the UI thread.");

            var populated = new GatedSnapshot("Two things", 2);
            first.Release(populated);
            await firstHandled;
            Assert.AreSame(populated, ShownSnapshot(window));
            Assert.IsNull(DiscoveryStatus(window));
            Assert.IsTrue(provider.Created is [(_, true)], "Content is created once, on the UI thread.");

            var (second, secondHandled) = await StartLoad(provider, page, () => ClickNamed(window, "DiscoveryRefresh"));
            Assert.AreEqual("Refreshing...", DiscoveryStatus(window));
            Assert.AreSame(populated, ShownSnapshot(window));
            second.Release(new GatedSnapshot("Nothing", 0));
            await secondHandled;
            Assert.AreEqual("Nothing to show yet.", DiscoveryStatus(window));
            Assert.IsNull(ShownSnapshot(window));
            Assert.IsNull(DiscoveryFailure(window));
            return true;
        }
        finally
        {
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("failure")]
    [DataRow("unrequested cancellation")]
    [DataRow("exception")]
    public Task DiscoveryFirstLoadFailureIsVisibleAndRetries(string failure) => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow();
        var (window, provider) = (opened.Window, opened.Notifications);
        try
        {
            await IdleAsync(window);
            var page = Page(window, "Notifications");
            var (first, firstHandled) = (await provider.NextAsync(), page.CurrentLoad);
            _ = failure switch
            {
                "failure" => first.Gate.TrySetResult(new DiscoveryResult.Failed("boom")),
                "unrequested cancellation" => first.Gate.TrySetException(new OperationCanceledException("boom")),
                _ => first.Gate.TrySetException(new InvalidOperationException("boom")),
            };
            await firstHandled;
            StringAssert.Contains(DiscoveryFailure(window), "boom");
            Assert.IsTrue(window.FindControl<Button>("DiscoveryRetry")!.IsEffectivelyVisible);
            Assert.IsNull(DiscoveryStatus(window), "A failure must not read as empty or still loading.");
            Assert.IsNull(ShownSnapshot(window));

            var recovered = await Populate(provider, page, () => ClickNamed(window, "DiscoveryRetry"), "Recovered");
            Assert.AreSame(recovered, ShownSnapshot(window));
            Assert.IsNull(DiscoveryFailure(window));
            return true;
        }
        finally
        {
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task DiscoveryRefreshKeepsTheNewestResult(bool olderFinishesLast) => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow();
        var (window, provider) = (opened.Window, opened.Notifications);
        try
        {
            await IdleAsync(window);
            var page = Page(window, "Notifications");
            var (initial, initialHandled) = (await provider.NextAsync(), page.CurrentLoad);
            var current = new GatedSnapshot("Current", 1);
            initial.Release(current);
            await initialHandled;

            var (older, olderHandled) = await StartLoad(provider, page, () => ClickNamed(window, "DiscoveryRefresh"));
            var (newer, newerHandled) = await StartLoad(provider, page, () => ClickNamed(window, "DiscoveryRefresh"));
            Assert.IsTrue(older.Token.IsCancellationRequested, "A newer refresh cancels the older one.");
            Assert.IsFalse(newer.Token.IsCancellationRequested);
            var olderSnapshot = new GatedSnapshot("Older", 1);
            var newerSnapshot = new GatedSnapshot("Newer", 1);
            if (olderFinishesLast)
            {
                newer.Release(newerSnapshot);
                await newerHandled;
                Assert.AreSame(newerSnapshot, ShownSnapshot(window));
                older.Release(olderSnapshot);
                await olderHandled;
            }
            else
            {
                older.Release(olderSnapshot);
                await olderHandled;
                Assert.AreSame(current, ShownSnapshot(window));
                Assert.AreEqual("Refreshing...", DiscoveryStatus(window), "The older load must not end the newer one.");
                newer.Release(newerSnapshot);
                await newerHandled;
            }
            Assert.AreSame(newerSnapshot, ShownSnapshot(window));
            Assert.IsNull(DiscoveryStatus(window));
            Assert.IsFalse(provider.Created.Any(created => created.Snapshot == olderSnapshot));
            return true;
        }
        finally
        {
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task DiscoveryRefreshAbandonedByLeavingNeverLands(bool abandonedFinishesLast) => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow(withWorkspace: true);
        var (window, provider) = (opened.Window, opened.Notifications);
        try
        {
            await IdleAsync(window);
            var page = Page(window, "Notifications");
            var earlier = await Populate(provider, page, () => SelectDestination(window, "Notifications"), "Earlier");
            var (abandoned, abandonedHandled) = await StartLoad(provider, page, () => ClickNamed(window, "DiscoveryRefresh"));

            SelectWorkspace(window, opened.Workspace!.Id);
            await IdleAsync(window);
            Assert.IsTrue(abandoned.Token.IsCancellationRequested, "Leaving the page cancels its load.");

            Time.Advance(TimeSpan.FromMinutes(5));
            var (returned, returnedHandled) = await StartLoad(provider, page, () => SelectDestination(window, "Notifications"));
            Assert.AreSame(earlier, ShownSnapshot(window), "Returning shows what the page last loaded.");
            Assert.AreEqual("Refreshing; showing results from 5 minutes ago.", DiscoveryStatus(window));
            var abandonedSnapshot = new GatedSnapshot("Abandoned", 1);
            var returnedSnapshot = new GatedSnapshot("Returned", 1);
            if (abandonedFinishesLast)
            {
                returned.Release(returnedSnapshot);
                await returnedHandled;
                abandoned.Release(abandonedSnapshot);
                await abandonedHandled;
            }
            else
            {
                abandoned.Release(abandonedSnapshot);
                await abandonedHandled;
                Assert.AreSame(earlier, ShownSnapshot(window));
                Assert.AreEqual("Refreshing; showing results from 5 minutes ago.", DiscoveryStatus(window));
                returned.Release(returnedSnapshot);
                await returnedHandled;
            }
            Assert.AreSame(returnedSnapshot, ShownSnapshot(window));
            Assert.IsNull(DiscoveryStatus(window));
            return true;
        }
        finally
        {
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task DiscoveryLoadNeverLandsOnAnotherPage(bool leftFinishesFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow();
        var window = opened.Window;
        try
        {
            await IdleAsync(window);
            var notificationsPage = Page(window, "Notifications");
            var insertionsPage = Page(window, "Insertions and flows");
            var (initial, initialHandled) = (await opened.Notifications.NextAsync(), notificationsPage.CurrentLoad);
            var earlier = new GatedSnapshot("Earlier", 1);
            initial.Release(earlier);
            await initialHandled;

            var (left, leftHandled) = await StartLoad(opened.Notifications, notificationsPage,
                () => ClickNamed(window, "DiscoveryRefresh"));
            var (other, otherHandled) = await StartLoad(opened.Insertions, insertionsPage,
                () => SelectDestination(window, "Insertions and flows"));
            Assert.IsTrue(left.Token.IsCancellationRequested);
            Assert.AreEqual("Insertions and flows", ShownDestination(window));
            Assert.IsNull(ShownSnapshot(window), "The other page's content must not carry over.");

            var leftSnapshot = new GatedSnapshot("Left", 1);
            var otherSnapshot = new GatedSnapshot("Other", 1);
            if (leftFinishesFirst)
            {
                left.Release(leftSnapshot);
                await leftHandled;
                Assert.IsNull(ShownSnapshot(window));
                Assert.AreEqual("Loading...", DiscoveryStatus(window));
                other.Release(otherSnapshot);
                await otherHandled;
            }
            else
            {
                other.Release(otherSnapshot);
                await otherHandled;
                left.Release(leftSnapshot);
                await leftHandled;
            }
            Assert.AreSame(otherSnapshot, ShownSnapshot(window));

            var (back, backHandled) = await StartLoad(opened.Notifications, notificationsPage,
                () => SelectDestination(window, "Notifications"));
            Assert.AreSame(earlier, ShownSnapshot(window), "Each page keeps its own last result.");
            back.Release(new GatedSnapshot("Back", 1));
            await backHandled;
            Assert.IsFalse(opened.Notifications.Created.Any(created => created.Snapshot == leftSnapshot));
            return true;
        }
        finally
        {
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("workspace")]
    [DataRow("destination")]
    [DataRow("close")]
    public Task LeavingADiscoveryPageCancelsItsProvider(string leave) => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow(withWorkspace: true);
        var (window, provider) = (opened.Window, opened.Notifications);
        provider.Cooperative = true;
        try
        {
            await IdleAsync(window);
            var page = Page(window, "Notifications");
            var (load, handled) = await StartLoad(provider, page, () => SelectDestination(window, "Notifications"));
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            switch (leave)
            {
                case "workspace":
                    SelectWorkspace(window, opened.Workspace!.Id);
                    break;
                case "destination":
                    SelectDestination(window, "Insertions and flows");
                    break;
                default:
                    window.Close();
                    await WaitForSignal(closed.Task);
                    break;
            }

            Assert.IsTrue(load.Token.IsCancellationRequested);
            try
            {
                await load.Run;
                Assert.Fail("The provider should have been canceled.");
            }
            catch (OperationCanceledException)
            {
            }
            await handled;
            if (leave == "close")
            {
                Assert.AreEqual(1, provider.CallCount, "Closing must not start another load.");
                return true;
            }

            await IdleAsync(window);
            var (returned, returnedHandled) = await StartLoad(provider, page, () => SelectDestination(window, "Notifications"));
            Assert.IsNull(DiscoveryFailure(window), "A cancellation the app asked for isn't a failure.");
            Assert.AreEqual("Loading...", DiscoveryStatus(window));
            returned.Release(new GatedSnapshot("Returned", 1));
            await returnedHandled;
            return true;
        }
        finally
        {
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task ClosingDuringADiscoveryLoadPublishesNothing(bool closeAbandoned) => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow(withWorkspace: closeAbandoned, trackLayouts: closeAbandoned);
        var (window, provider) = (opened.Window, opened.Notifications);
        using var releaseLayout = new ManualResetEventSlim();
        try
        {
            await IdleAsync(window);
            var page = Page(window, "Notifications");
            if (closeAbandoned)
            {
                // A layout write that fails while closing makes the window stay open.
                var layoutWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                opened.Layouts!.BeforeSaveForTesting = () =>
                {
                    layoutWaiting.TrySetResult();
                    if (!releaseLayout.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException("Layout save was not released.");
                    throw new IOException("Layout write failed.");
                };
                var dock = window.FindControl<DockHost>("Dock")!;
                dock.Commit(dock.Layout.Equalize());
                Time.Advance(TimeSpan.FromSeconds(1));
                await WaitForSignal(layoutWaiting.Task);
            }
            var (load, handled) = closeAbandoned
                ? await StartLoad(provider, page, () => SelectDestination(window, "Notifications"))
                : (await provider.NextAsync(), page.CurrentLoad);

            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            window.Close();
            var snapshot = new GatedSnapshot("Late", 1);
            if (!closeAbandoned)
            {
                await WaitForSignal(closed.Task);
                Assert.IsTrue(load.Token.IsCancellationRequested);
                load.Release(snapshot);
                await handled;
                Assert.IsEmpty(provider.Created, "A closed page must not create content.");
                Assert.AreEqual(1, provider.CallCount, "Closing must not start another load.");
                return true;
            }

            releaseLayout.Set();
            await IdleAsync(window);
            Assert.IsTrue(window.IsVisible, "The failed save keeps the window open.");
            Assert.IsFalse(load.Token.IsCancellationRequested, "An abandoned close leaves the page's load running.");
            load.Release(snapshot);
            await handled;
            Assert.AreSame(snapshot, ShownSnapshot(window));
            var refreshed = await Populate(provider, page, () => ClickNamed(window, "DiscoveryRefresh"), "Refreshed");
            Assert.AreSame(refreshed, ShownSnapshot(window));
            opened.Layouts!.BeforeSaveForTesting = null;
            return true;
        }
        finally
        {
            releaseLayout.Set();
            if (opened.Layouts is { } layouts)
                layouts.BeforeSaveForTesting = null;
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task DiscoveryRefreshFailureKeepsTheEarlierResult(bool earlierEmpty) => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow();
        var (window, provider) = (opened.Window, opened.Notifications);
        try
        {
            await IdleAsync(window);
            var page = Page(window, "Notifications");
            var (initial, initialHandled) = (await provider.NextAsync(), page.CurrentLoad);
            var earlier = new GatedSnapshot("Earlier", earlierEmpty ? 0 : 1);
            initial.Release(earlier);
            await initialHandled;

            var (failing, failingHandled) = await StartLoad(provider, page, () => ClickNamed(window, "DiscoveryRefresh"));
            failing.Gate.TrySetResult(new DiscoveryResult.Failed("boom"));
            await failingHandled;
            var failure = DiscoveryFailure(window);
            StringAssert.Contains(failure, "boom");
            if (earlierEmpty)
            {
                Assert.IsNull(ShownSnapshot(window));
                Assert.AreEqual("Nothing to show yet.", DiscoveryStatus(window));
                Assert.IsFalse(failure!.Contains("showing results", StringComparison.Ordinal),
                    "Nothing earlier is on screen to point at.");
            }
            else
            {
                Assert.AreSame(earlier, ShownSnapshot(window));
                StringAssert.Contains(failure, "showing results from less than a minute ago");
                Assert.IsNull(DiscoveryStatus(window));
            }

            var recovered = await Populate(provider, page, () => ClickNamed(window, "DiscoveryRetry"), "Recovered");
            Assert.AreSame(recovered, ShownSnapshot(window));
            Assert.IsNull(DiscoveryFailure(window));
            return true;
        }
        finally
        {
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AccountChangeDropsAHiddenPagesResults() => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow();
        var window = opened.Window;
        try
        {
            await IdleAsync(window);
            var notifications = Page(window, "Notifications");
            var insertions = Page(window, "Insertions and flows");
            var (initial, initialHandled) = (await opened.Notifications.NextAsync(), notifications.CurrentLoad);
            initial.Release(new GatedSnapshot("Notifications", 1));
            await initialHandled;
            var oldAccount = await Populate(opened.Insertions, insertions,
                () => SelectDestination(window, "Insertions and flows"), "Old account");
            Assert.AreSame(oldAccount, ShownSnapshot(window));

            var (shown, shownHandled) = await StartLoad(opened.Notifications, notifications,
                () => SelectDestination(window, "Notifications"));
            shown.Release(new GatedSnapshot("Notifications again", 1));
            await shownHandled;
            var (signedIn, signedInHandled) = await StartLoad(opened.Notifications, notifications, window.ReloadAfterSignIn);
            signedIn.Release(new GatedSnapshot("Notifications, new account", 1));
            await signedInHandled;

            var (reload, reloadHandled) = await StartLoad(opened.Insertions, insertions,
                () => SelectDestination(window, "Insertions and flows"));
            Assert.IsNull(ShownSnapshot(window), "A page hidden during the account change must not keep its old result.");
            Assert.AreEqual("Loading...", DiscoveryStatus(window));
            var newAccount = new GatedSnapshot("New account", 1);
            reload.Release(newAccount);
            await reloadHandled;
            Assert.AreSame(newAccount, ShownSnapshot(window));
            return true;
        }
        finally
        {
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("during load, new account finishes first")]
    [DataRow("during load, old account finishes first")]
    [DataRow("after load")]
    public Task AccountChangeDropsDiscoveryResults(string scenario) => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow();
        var (window, provider) = (opened.Window, opened.Notifications);
        try
        {
            await IdleAsync(window);
            var page = Page(window, "Notifications");
            var (initial, initialHandled) = (await provider.NextAsync(), page.CurrentLoad);
            var oldAccount = new GatedSnapshot("Old account", 1);
            initial.Release(oldAccount);
            await initialHandled;

            (LoadCall Call, Task Handled)? inFlight = scenario == "after load"
                ? null : await StartLoad(provider, page, () => ClickNamed(window, "DiscoveryRefresh"));
            var (reload, reloadHandled) = await StartLoad(provider, page, window.ReloadAfterSignIn);
            Assert.IsTrue(inFlight is null || inFlight.Value.Call.Token.IsCancellationRequested);
            Assert.IsNull(ShownSnapshot(window), "Nothing loaded for the previous account stays on screen.");
            Assert.IsNull(DiscoveryFailure(window));
            Assert.AreEqual("Loading...", DiscoveryStatus(window));

            var newAccount = new GatedSnapshot("New account", 1);
            if (inFlight is { } old)
            {
                var stale = new GatedSnapshot("Old account, late", 1);
                if (scenario.Contains("new account finishes first", StringComparison.Ordinal))
                {
                    reload.Release(newAccount);
                    await reloadHandled;
                    old.Call.Release(stale);
                    await old.Handled;
                }
                else
                {
                    old.Call.Release(stale);
                    await old.Handled;
                    Assert.IsNull(ShownSnapshot(window));
                    Assert.AreEqual("Loading...", DiscoveryStatus(window));
                    reload.Release(newAccount);
                    await reloadHandled;
                }
                Assert.IsFalse(provider.Created.Any(created => created.Snapshot == stale));
            }
            else
            {
                reload.Release(newAccount);
                await reloadHandled;
            }
            Assert.AreSame(newAccount, ShownSnapshot(window));
            return true;
        }
        finally
        {
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task ContentRefreshingWhileBuiltSupersedesItsResult(bool renderFails) => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow();
        var (window, provider) = (opened.Window, opened.Notifications);
        try
        {
            await IdleAsync(window);
            var page = Page(window, "Notifications");
            var (first, firstHandled) = (await provider.NextAsync(), page.CurrentLoad);
            provider.WhileCreating = host =>
            {
                provider.WhileCreating = null;
                host.Refresh();
            };
            var superseded = new GatedSnapshot(renderFails ? "Unrenderable" : "Superseded", 1);
            first.Release(superseded);
            await firstHandled;
            var second = await provider.NextAsync();
            var secondHandled = page.CurrentLoad;
            Assert.IsNull(ShownSnapshot(window), "A result whose content asked for a refresh must not be committed.");
            Assert.IsNull(DiscoveryFailure(window));
            Assert.AreEqual("Loading...", DiscoveryStatus(window), "The newer load is still running.");

            var newer = new GatedSnapshot("Newer", 1);
            second.Release(newer);
            await secondHandled;
            Assert.AreSame(newer, ShownSnapshot(window));
            Assert.IsNull(DiscoveryStatus(window));
            return true;
        }
        finally
        {
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task DiscoveryContentThatFailsToRenderIsAVisibleFailure(bool earlierShown) => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow();
        var (window, provider) = (opened.Window, opened.Notifications);
        try
        {
            await IdleAsync(window);
            var page = Page(window, "Notifications");
            var (first, firstHandled) = (await provider.NextAsync(), page.CurrentLoad);
            GatedSnapshot? earlier = null;
            var failing = first;
            var failingHandled = firstHandled;
            if (earlierShown)
            {
                earlier = new GatedSnapshot("Earlier", 1);
                first.Release(earlier);
                await firstHandled;
                (failing, failingHandled) = await StartLoad(provider, page, () => ClickNamed(window, "DiscoveryRefresh"));
            }
            failing.Release(new GatedSnapshot("Unrenderable", 1));
            await failingHandled;
            StringAssert.Contains(DiscoveryFailure(window), "Can't render this.");
            Assert.IsTrue(window.FindControl<Button>("DiscoveryRetry")!.IsEffectivelyVisible);
            Assert.AreSame(earlier, ShownSnapshot(window), "A result that can't be shown doesn't replace the earlier one.");

            var recovered = await Populate(provider, page, () => ClickNamed(window, "DiscoveryRetry"), "Recovered");
            Assert.AreSame(recovered, ShownSnapshot(window));
            Assert.IsNull(DiscoveryFailure(window));
            return true;
        }
        finally
        {
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DiscoveryStopsOnceClosingCanNoLongerBeAbandoned() => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow();
        var (window, provider) = (opened.Window, opened.Notifications);
        using var holding = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        // Holding the review state's lock keeps the window's final store disposal from finishing.
        object stateLock = opened.StateStore;
        var holder = new System.Threading.Thread(() =>
        {
            lock (stateLock)
            {
                holding.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }
        });
        try
        {
            await IdleAsync(window);
            var page = Page(window, "Notifications");
            var (load, handled) = (await provider.NextAsync(), page.CurrentLoad);
            holder.Start();
            holding.Wait(TimeSpan.FromSeconds(30));
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            window.Close();
            await WaitFor(() => load.Token.IsCancellationRequested, window);
            Assert.IsFalse(closed.Task.IsCompleted, "Disposal is still held.");

            load.Release(new GatedSnapshot("Late", 1));
            await handled;
            Assert.IsEmpty(provider.Created, "Nothing publishes once shutdown is committed.");
            Assert.AreEqual(1, provider.CallCount);
            release.Set();
            await WaitForSignal(closed.Task);
            return true;
        }
        finally
        {
            release.Set();
            if (holder.IsAlive)
                holder.Join();
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task RetainedDiscoveryHostRefreshesOnlyWhileShown(bool coveredBySettings) => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow();
        var (window, provider) = (opened.Window, opened.Notifications);
        try
        {
            IDiscoveryHost? retainedHost = null;
            provider.WhileCreating = host => retainedHost ??= host;
            await IdleAsync(window);
            var page = Page(window, "Notifications");
            var (initial, initialHandled) = (await provider.NextAsync(), page.CurrentLoad);
            var earlier = new GatedSnapshot("Earlier", 1);
            initial.Release(earlier);
            await initialHandled;
            Assert.IsNotNull(retainedHost);
            Assert.AreSame(earlier, ShownSnapshot(window));

            var settings = window.FindControl<ToggleButton>("SettingsButton")!;
            LoadCall? otherLoad = null;
            Task? otherHandled = null;
            if (coveredBySettings)
            {
                settings.IsChecked = true;
                settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsTrue(window.FindControl<Grid>("SettingsPage")!.IsVisible);
                Assert.IsFalse(window.FindControl<Border>("DiscoveryPage")!.IsEffectivelyVisible);
            }
            else
            {
                (otherLoad, otherHandled) = await StartLoad(opened.Insertions, Page(window, "Insertions and flows"),
                    () => SelectDestination(window, "Insertions and flows"));
                Assert.AreEqual("Insertions and flows", ShownDestination(window));
            }
            retainedHost.Refresh();
            Assert.AreSame(initialHandled, page.CurrentLoad, "A hidden host must not schedule a load.");
            await IdleAsync(window);
            Assert.AreEqual(DiscoveryState.Populated, page.State);
            Assert.AreEqual(1, provider.CallCount);

            var (returned, returnedHandled) = await StartLoad(provider, page, () =>
            {
                if (coveredBySettings)
                {
                    settings.IsChecked = false;
                    settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                else
                {
                    SelectDestination(window, "Notifications");
                }
            });
            Assert.AreNotSame(initialHandled, returnedHandled);
            Assert.AreSame(earlier, ShownSnapshot(window));
            var fresh = new GatedSnapshot("Returned", 1);
            returned.Release(fresh);
            await returnedHandled;
            Assert.AreSame(fresh, ShownSnapshot(window));

            if (otherLoad is not null)
            {
                otherLoad.Release(new GatedSnapshot("Other destination", 1));
                await otherHandled!;
            }

            var refreshed = await Populate(provider, page, retainedHost.Refresh, "Refreshed");
            Assert.AreSame(refreshed, ShownSnapshot(window));
            Assert.AreEqual(3, provider.CallCount, "The ignored refresh must not be replayed.");
            return true;
        }
        finally
        {
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task SettingsCoversADiscoveryPageUntilItCloses(bool signInWhileOpen) => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow();
        var (window, provider) = (opened.Window, opened.Notifications);
        provider.Cooperative = true;
        try
        {
            await IdleAsync(window);
            var page = Page(window, "Notifications");
            var (load, handled) = (await provider.NextAsync(), page.CurrentLoad);
            var settings = window.FindControl<ToggleButton>("SettingsButton")!;
            settings.IsChecked = true;
            settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.IsTrue(load.Token.IsCancellationRequested, "Settings covering the page stops its load.");
            await handled;
            if (signInWhileOpen)
            {
                window.ReloadAfterSignIn();
                await IdleAsync(window);
            }
            Assert.AreEqual(1, provider.CallCount, "Nothing loads for a page Settings covers.");

            var (returned, returnedHandled) = await StartLoad(provider, page, () =>
            {
                settings.IsChecked = false;
                settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            Assert.AreEqual("Notifications", ShownDestination(window));
            Assert.AreEqual("Loading...", DiscoveryStatus(window));
            var shown = new GatedSnapshot("Shown", 1);
            returned.Release(shown);
            await returnedHandled;
            Assert.AreSame(shown, ShownSnapshot(window));
            return true;
        }
        finally
        {
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);

    /// <summary>Records each page's <see cref="DiscoveryDestination.Changed"/> and <see cref="DiscoveryDestination.LoadEnded"/>.</summary>
    private sealed class LoadEndedLog
    {
        public List<string> Events { get; } = [];
        public List<(DiscoveryState State, string? Error, object? Shown)> AtEnd { get; } = [];

        public LoadEndedLog(ReviewWindow window, params DiscoveryDestination[] pages)
        {
            foreach (var page in pages)
            {
                page.Changed += changed => Events.Add($"changed:{changed.Name}:{changed.State}");
                page.LoadEnded += () =>
                {
                    Events.Add($"ended:{page.Name}");
                    AtEnd.Add((page.State, page.Error, ShownSnapshot(window)));
                };
            }
        }

        public void AssertNone(string because)
        {
            Assert.IsFalse(Events.Any(entry => entry.StartsWith("ended:", StringComparison.Ordinal)), $"{because}: {string.Join(", ", Events)}");
            Events.Clear();
            AtEnd.Clear();
        }

        /// <summary>Exactly one load ended, on <paramref name="name"/>, raised after the page published it.</summary>
        public (DiscoveryState State, string? Error, object? Shown) AssertOnce(string name)
        {
            var events = string.Join(", ", Events);
            CollectionAssert.AreEqual(new[] { $"ended:{name}" }, Events.Where(entry => entry.StartsWith("ended:", StringComparison.Ordinal)).ToArray(), events);
            Assert.AreEqual($"ended:{name}", Events[^1], events);
            Assert.IsTrue(Events.Count >= 2 && Events[^2].StartsWith($"changed:{name}:", StringComparison.Ordinal)
                && !Events[^2].EndsWith(":Loading", StringComparison.Ordinal) && !Events[^2].EndsWith(":Refreshing", StringComparison.Ordinal),
                $"The published change comes first: {events}");
            var atEnd = AtEnd.Single();
            Events.Clear();
            AtEnd.Clear();
            return atEnd;
        }
    }

    [TestMethod]
    [DataRow("new")]
    [DataRow("reused")]
    [DataRow("render failure")]
    [DataRow("failed")]
    [DataRow("failed discarding")]
    [DataRow("no result")]
    public Task EachPublishedLoadEndsOnceOnItsOwnPageAfterItShows(string outcome) => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow();
        var (window, provider) = (opened.Window, opened.Notifications);
        var hosts = new List<IDiscoveryHost>();
        provider.WhileCreating = hosts.Add;
        opened.Insertions.WhileCreating = hosts.Add;
        try
        {
            await IdleAsync(window);
            var page = Page(window, "Notifications");
            var log = new LoadEndedLog(window, page, Page(window, "Insertions and flows"));
            var (first, firstHandled) = (await provider.NextAsync(), page.CurrentLoad);
            var current = new GatedSnapshot("Current", 1);
            first.Release(current);
            await firstHandled;
            Assert.AreSame(current, log.AssertOnce(page.Name).Shown);

            var (load, handled) = await StartLoad(provider, page, () => ClickNamed(window, "DiscoveryRefresh"));
            var replacement = new GatedSnapshot("Replacement", 1);
            _ = outcome switch
            {
                "new" => load.Gate.TrySetResult(new DiscoveryResult.Loaded(replacement)),
                "reused" => load.Gate.TrySetResult(new DiscoveryResult.Loaded(current)),
                "render failure" => load.Gate.TrySetResult(new DiscoveryResult.Loaded(new GatedSnapshot("Unrenderable", 1))),
                "failed" => load.Gate.TrySetResult(new DiscoveryResult.Failed("boom")),
                "failed discarding" => load.Gate.TrySetResult(new DiscoveryResult.Failed("boom", DiscardSnapshot: true)),
                _ => load.Gate.TrySetResult(null!),
            };
            await handled;
            var (state, error, shown) = log.AssertOnce(page.Name);
            Assert.AreEqual(page.State, state, "The page had settled when its load ended.");
            Assert.AreEqual(page.Error, error);
            // What content the page shows when the load ends is already what it published.
            Assert.AreSame(outcome switch
            {
                "new" => replacement,
                "failed discarding" => null,
                _ => current,
            }, shown);
            if (outcome is "new" or "reused")
                Assert.IsNull(error);
            else
                Assert.IsNotNull(error);
            Assert.IsTrue(hosts.All(host => ReferenceEquals(host, page)), "Content is given its own page as its host.");
            return true;
        }
        finally
        {
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("superseded")]
    [DataRow("left")]
    [DataRow("covered")]
    [DataRow("account reset")]
    public Task ALoadThatIsntPublishedEndsNothingAndTheNextShowingEndsOnce(string how) => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow();
        var (window, provider) = (opened.Window, opened.Notifications);
        try
        {
            await IdleAsync(window);
            var page = Page(window, "Notifications");
            var insertions = Page(window, "Insertions and flows");
            await Populate(provider, page, () => { }, "Current");
            page.GitHubAccountSeen("a");
            var log = new LoadEndedLog(window, page, insertions);

            var (old, oldHandled) = await StartLoad(provider, page, () => ClickNamed(window, "DiscoveryRefresh"));
            LoadCall next;
            Task nextHandled;
            switch (how)
            {
                case "superseded":
                    (next, nextHandled) = await StartLoad(provider, page, () => ClickNamed(window, "DiscoveryRefresh"));
                    break;
                case "left":
                    var (other, otherHandled) = await StartLoad(opened.Insertions, insertions, () => SelectDestination(window, insertions.Name));
                    other.Release(new GatedSnapshot("Insertions", 1));
                    await otherHandled;
                    log.AssertOnce(insertions.Name);
                    (next, nextHandled) = (null!, null!);
                    break;
                case "covered":
                    ToggleSettings(window, open: true);
                    (next, nextHandled) = (null!, null!);
                    break;
                default:
                    // Another account resets every page, then shows this one again with a load of its own.
                    (next, nextHandled) = await StartLoad(provider, page, () => page.GitHubAccountSeen("b"));
                    break;
            }

            old.Release(new GatedSnapshot("Old", 1));
            await oldHandled;
            await IdleAsync(window);
            log.AssertNone($"A {how} load");

            if (next is null)
            {
                (next, nextHandled) = await StartLoad(provider, page, () =>
                {
                    if (how == "covered")
                        ToggleSettings(window, open: false);
                    else
                        SelectDestination(window, page.Name);
                });
            }
            var shown = new GatedSnapshot("Next", 1);
            next.Release(shown);
            await nextHandled;
            Assert.AreSame(shown, log.AssertOnce(page.Name).Shown);
            return true;
        }
        finally
        {
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);
}