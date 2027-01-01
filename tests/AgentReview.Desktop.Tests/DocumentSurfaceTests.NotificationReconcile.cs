using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Net;
using AgentReview.Core;
using AgentReview.Core.Notifications;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    /// <summary>Every change the inbox list is told of: its collection replaced, and each change to any collection it showed.</summary>
    private sealed class InboxChanges
    {
        public int Swaps { get; private set; }
        public List<NotifyCollectionChangedAction> Changes { get; } = [];

        public InboxChanges(ItemsControl list)
        {
            Watch(list.ItemsSource);
            list.PropertyChanged += (_, args) =>
            {
                if (args.Property != ItemsControl.ItemsSourceProperty)
                    return;
                Swaps++;
                Watch(args.NewValue);
            };
        }

        private void Watch(object? source)
        {
            if (source is INotifyCollectionChanged collection)
                collection.CollectionChanged += (_, args) => Changes.Add(args.Action);
        }
    }

    private static ItemsControl InboxOf(ReviewWindow window) =>
        window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<ItemsControl>().Single();

    /// <summary>
    /// Holds the next load that changes the session's rows, once they've changed and before the load finishes, so the list
    /// shown follows the new rows first and the load then keeps that list, rather than the load building another.
    /// </summary>
    private sealed class FollowFirst
    {
        private readonly ManualResetEventSlim _release = new();
        private TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;

        // Subscribed after the page, so the page hears of the change first.
        public FollowFirst(NotificationSession session) => session.Changed += () =>
        {
            if (Interlocked.Exchange(ref _armed, 0) == 0)
                return;
            _reached.TrySetResult();
            _release.Wait();
        };

        /// <summary>Holds the next change; the returned task completes once a load is held on it.</summary>
        public Task Arm()
        {
            _release.Reset();
            _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _armed, 1);
            return _reached.Task;
        }

        public void Release() => _release.Set();
    }

    /// <summary>Reloads the page and lets the load finish once <paramref name="followed"/> is done on the list.</summary>
    private async Task ReloadFollowingFirst(ReviewWindow window, DiscoveryDestination page, FollowFirst follow, Func<Task> followed)
    {
        var reached = follow.Arm();
        page.Refresh();
        await WaitForSignal(reached);
        try
        {
            await followed();
        }
        finally
        {
            follow.Release();
        }
        await page.CurrentLoad;
        await IdleAsync(window);
    }

    private static string RowThread(string id, string? repository = null) =>
        FakeNotificationsApi.Thread(id, "Commit", repository ?? "octo/repo", $"Row {id}",
            subject: $"https://api.github.com/repos/{repository ?? "octo/repo"}/commits/{id.PadLeft(40, '0')}");

    /// <summary>The inbox rows in its viewport, top first, with how far each is from the viewport's top.</summary>
    private static (string Thread, double Top)[] InboxViewport(ReviewWindow window)
    {
        var list = InboxOf(window);
        var scroller = InboxScrollOf(window);
        return [.. list.GetRealizedContainers().Where(container => container.IsVisible)
            .Select(container => (Item: (NotificationItem)list.ItemFromContainer(container)!, Top: container.TranslatePoint(default, scroller)!.Value.Y,
                container.Bounds.Height))
            .Where(row => row.Top + row.Height > 0 && row.Top < scroller.Viewport.Height)
            .OrderBy(row => row.Top).Select(row => (row.Item.Row.Thread.Id, row.Top))];
    }

    /// <summary>Checks the count above the list is of the rows it has, wherever it's scrolled to.</summary>
    private static void AssertCountOfRows(ReviewWindow window)
    {
        var count = ShownThreadIds(window).Length;
        Assert.Contains(count == 1 ? "1 notification" : $"{count.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)} notifications",
            ContentTexts(window));
    }

    private static double TopOf(ReviewWindow window, string thread) => InboxViewport(window).Single(row => row.Thread == thread).Top;

    /// <summary>The thread whose row holds the focused control, or null when focus isn't in the inbox.</summary>
    private static (string? Thread, Control? Control) InboxFocus(ReviewWindow window) =>
        window.FocusManager!.GetFocusedElement() is Control focused ? (RowThreadOf(window, focused), focused) : (null, null);

    /// <summary>The thread of the inbox row <paramref name="control"/> is in, if any.</summary>
    private static string? RowThreadOf(ReviewWindow window, Control control)
    {
        var list = InboxOf(window);
        var container = control.GetVisualAncestors().OfType<Control>().FirstOrDefault(ancestor => ItemsControl.ItemsControlFromItemContainer(ancestor) == list);
        return container is null ? null : (list.ItemFromContainer(container) as NotificationItem)?.Row.Thread.Id;
    }

    private static async Task Settle(ReviewWindow window)
    {
        await IdleAsync(window);
        // The page scrolls to what a list brings into view in a later job, which must not move it either.
        Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);
        await IdleAsync(window);
    }

    [TestMethod]
    public Task NotificationsSyncChangesOnlyTheRowsThatChanged() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        var ids = Enumerable.Range(1, 40).Select(id => $"{id}").ToList();
        api.Load(null, [.. ids.Select(id => RowThread(id))]);
        var preparation = new HeldScheduler();
        var provider = api.Provider(Time, preparation);
        var (window, page, _) = OpenNotificationsWindow(api, provider);
        async Task PrepareLatest()
        {
            // Only the latest preparation updates the list; older ones are run after it to show they don't.
            foreach (var task in preparation.Queued.Reverse())
            {
                preparation.Run(task);
                await task;
            }
            await IdleAsync(window);
        }
        FollowFirst? follow = null;
        async Task Reload(bool changed = true)
        {
            api.Load(null, [.. ids.Select(id => RowThread(id))]);
            if (changed)
                await ReloadFollowingFirst(window, page, follow!, PrepareLatest);
            else
            {
                page.Refresh();
                await page.CurrentLoad;
                await IdleAsync(window);
            }
        }
        try
        {
            await ShowNotifications(window, page);
            await PrepareLatest();
            follow = new(api.Session);
            var list = InboxOf(window);
            var source = list.ItemsSource;
            var changes = new InboxChanges(list);

            await Reload(changed: false);
            Assert.AreEqual(0, changes.Swaps);
            Assert.IsEmpty(changes.Changes, "Unchanged rows change nothing.");

            api.On(MarkUrl("5"), () => new HttpResponseMessage(HttpStatusCode.BadGateway));
            await provider.MarkReadAsync(ShownThread(window, "5"));
            await WaitFor(() => preparation.Queued.Length == 2, window);
            await PrepareLatest();
            CollectionAssert.AreEqual(new[] { NotifyCollectionChangedAction.Replace }, changes.Changes, "One row's change replaces only it.");
            CollectionAssert.AreEqual(new[] { "5" }, ShownThreadIds(window, NotificationMarkState.Failed));

            ids.Insert(0, "0");
            await Reload();
            ids.Remove("20");
            await Reload();
            CollectionAssert.AreEqual(new[] { NotifyCollectionChangedAction.Replace, NotifyCollectionChangedAction.Add, NotifyCollectionChangedAction.Remove },
                changes.Changes);
            Assert.AreEqual(0, changes.Swaps);
            Assert.AreSame(source, list.ItemsSource);
            CollectionAssert.AreEqual(ids, ShownThreadIds(window));
            CollectionAssert.AreEqual(new[] { "5" }, ShownThreadIds(window, NotificationMarkState.Failed));
            AssertRowsShowTheirItems(window);
            AssertCountShowsRows(window);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsReversedListIsSwappedInOnce() => s_session.Dispatch(async Task<bool> () =>
    {
        const int Count = 2000;
        string[][] Pages(IEnumerable<int> ids) => [.. ids.Select(id => RowThread($"{id}")).Chunk(50)];
        var api = new FakeNotificationsApi();
        api.Load(null, Pages(Enumerable.Range(1, Count)));
        var (window, page, _) = OpenNotificationsWindow(api);
        try
        {
            await ShowNotifications(window, page);
            var list = InboxOf(window);
            Assert.AreEqual(Count, list.ItemCount);
            var changes = new InboxChanges(list);
            var follow = new FollowFirst(api.Session);

            api.Load(null, Pages(Enumerable.Range(1, Count).Reverse()));
            await ReloadFollowingFirst(window, page, follow, () => WaitFor(() => changes.Swaps > 0, window));

            Assert.AreEqual(1, changes.Swaps);
            Assert.IsEmpty(changes.Changes, "No row is moved, added or removed one at a time.");
            var items = list.Items.OfType<NotificationItem>().ToArray();
            Assert.HasCount(Count, items);
            Assert.AreEqual("Row 2000", items[0].Row.Thread.Title);
            Assert.AreEqual("Row 1000", items[1000].Row.Thread.Title);
            Assert.AreEqual("Row 1", items[^1].Row.Thread.Title);
            AssertRowsShowTheirItems(window);
            AssertCountOfRows(window);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsFilteredListKeepsFollowingTheSessionAfterASwap() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        string Thread(int id) => RowThread($"{id}", id % 2 == 0 ? "octo/other" : "octo/repo");
        api.Load(null, [.. Enumerable.Range(1, 40).Select(Thread)]);
        var provider = api.Provider(Time);
        var (window, page, _) = OpenNotificationsWindow(api, provider);
        try
        {
            await ShowNotifications(window, page);
            await TypeQuery(window, "repo:octo/other");
            var input = QueryInput(window);
            Assert.AreSame(input, window.FocusManager!.GetFocusedElement());
            var changes = new InboxChanges(InboxOf(window));
            // Midway, so the rows shown are still midway once reversed, rather than past where the list can scroll.
            var scroller = InboxScrollOf(window);
            scroller.Offset = new(0, (scroller.Extent.Height - scroller.Viewport.Height) / 2);
            await Settle(window);
            var (anchor, top) = InboxViewport(window)[0];

            api.Load(null, [.. Enumerable.Range(1, 40).Reverse().Select(Thread)]);
            string[] reversed = [.. Enumerable.Range(1, 20).Reverse().Select(id => $"{id * 2}")];
            await ReloadFollowingFirst(window, page, new(api.Session), () => WaitFor(() => ShownThreadIds(window).SequenceEqual(reversed), window));
            await Settle(window);
            Assert.AreEqual(1, changes.Swaps);
            Assert.AreSame(input, window.FocusManager!.GetFocusedElement(), "The filter keeps focus.");
            Assert.AreEqual(top, TopOf(window, anchor), 1, "The row shown first stays where it was.");
            AssertCountOfRows(window);

            // The next change reaches the list shown, not the one it replaced.
            api.On(MarkUrl("12"), () => new HttpResponseMessage(HttpStatusCode.BadGateway));
            await provider.MarkReadAsync(ShownThread(window, "12"));
            await WaitFor(() => ShownThreadIds(window, NotificationMarkState.Failed).Length == 1, window);
            InboxOf(window).ScrollIntoView(Array.IndexOf(reversed, "12"));
            await WaitFor(() => RowButton(window, "Retry marking Row 12 as read") is not null, window);
            await IdleAsync(window);
            Assert.AreEqual(1, changes.Swaps);
            CollectionAssert.AreEqual(reversed, ShownThreadIds(window));
            CollectionAssert.AreEqual(new[] { "12" }, ShownThreadIds(window, NotificationMarkState.Failed));
            AssertRowsShowTheirItems(window);
            AssertCountOfRows(window);

            api.On(MarkUrl("12"), () => new HttpResponseMessage(HttpStatusCode.BadGateway));
            ClickRow(window, "Retry marking Row 12 as read");
            await WaitFor(() => Marks(api) == 2, window);
            await IdleAsync(window);
            Assert.AreEqual(2, Marks(api, "12"));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsReorderKeepsTheRowsShownAndFocusedByThread() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [.. Enumerable.Range(1, 40).Select(id => RowThread($"{id}"))]);
        var launched = new ConcurrentQueue<Uri>();
        var (window, page) = NotificationTargetsWindow(api, new TargetGitHub(), launched);
        try
        {
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            await ShowNotifications(window, page);
            await ExpandHotlistRules(window);
            var outer = PageScrollOf(window);
            Assert.IsTrue(outer.Extent.Height > outer.Viewport.Height + 1, "The page scrolls.");
            outer.Offset = new(0, Math.Min(40, outer.Extent.Height - outer.Viewport.Height));
            var inner = InboxScrollOf(window);
            inner.Offset = new(0, 600);
            await Settle(window);
            var shown = InboxViewport(window);
            Assert.IsGreaterThan(1, shown.Length, "More than one row is shown.");
            var focused = shown[^1].Thread;
            var open = RowButton(window, $"Open Row {focused}")!;
            open.Focus();
            await Settle(window);
            // Partly below the list's bottom edge, where focusing it again would scroll it into view.
            var bottom = open.TranslatePoint(new Point(0, open.Bounds.Height), inner)!.Value.Y;
            inner.Offset = new(0, inner.Offset.Y + bottom - inner.Viewport.Height - 4);
            await Settle(window);
            Assert.AreSame(open, window.FocusManager!.GetFocusedElement());
            Assert.IsGreaterThan(inner.Viewport.Height, open.TranslatePoint(new Point(0, open.Bounds.Height), inner)!.Value.Y);
            var (outerOffset, top) = (outer.Offset, TopOf(window, focused));
            Assert.IsGreaterThan(0, outerOffset.Y);
            Assert.AreNotEqual(0, inner.Offset.Y);

            string[] reversed = [.. Enumerable.Range(1, 40).Reverse().Select(id => $"{id}")];
            api.Load(null, [.. reversed.Select(id => RowThread(id))]);
            var list = InboxOf(window);
            await ReloadFollowingFirst(window, page, new(api.Session), () => WaitFor(() => ShownThreadIds(window).SequenceEqual(reversed), window));
            await Settle(window);
            Assert.AreSame(list, InboxOf(window), "The list shown followed the rows.");

            Assert.AreEqual(outerOffset, outer.Offset, "The page stays where it was.");
            Assert.AreEqual(top, TopOf(window, focused), 1, "The focused row stays where it was.");
            var (thread, control) = InboxFocus(window);
            Assert.AreEqual(focused, thread);
            Assert.AreEqual($"Open Row {focused}", AutomationProperties.GetName(control!));
            AssertRowsShowTheirItems(window);

            // Opening marks the row's own thread, and the Retry its failure adds doesn't take the focus.
            api.On(MarkUrl(focused), () => new HttpResponseMessage(HttpStatusCode.BadGateway));
            ClickRow(window, $"Open Row {focused}");
            await WaitFor(() => RowButton(window, $"Retry marking Row {focused} as read") is not null, window);
            await Settle(window);
            CollectionAssert.AreEqual(new[] { new Uri($"https://github.com/octo/repo/commit/{focused.PadLeft(40, '0')}") }, launched.ToArray());
            Assert.AreEqual(1, Marks(api));
            Assert.AreEqual(1, Marks(api, focused));
            (thread, control) = InboxFocus(window);
            Assert.AreEqual(focused, thread);
            Assert.AreEqual($"Open Row {focused}", AutomationProperties.GetName(control!));

            // A control whose text changed isn't the one that was focused, even in the same place on the row.
            const string failure = "Couldn't mark as read. GitHub returned HTTP 502.";
            window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Single(text => text.Text == failure && RowThreadOf(window, text) == focused).Focus();
            var retried = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.On(MarkUrl(focused), () => retried.Task);
            ClickRow(window, $"Retry marking Row {focused} as read");
            await WaitFor(() => ShownThreadIds(window, NotificationMarkState.Marking).SequenceEqual([focused]), window);
            await Settle(window);
            Assert.IsNull(window.FocusManager!.GetFocusedElement());
            retried.SetResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            await WaitFor(() => Marks(api) == 2 && ShownThreadIds(window, NotificationMarkState.Failed).SequenceEqual([focused]), window);
            await IdleAsync(window);
            Assert.AreEqual(2, Marks(api, focused));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsRemovingTheRowsShownAndFocusedKeepsTheNextAndFocusesNothing() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [.. Enumerable.Range(1, 40).Select(id => RowThread($"{id}"))]);
        var (window, page, _) = OpenNotificationsWindow(api);
        try
        {
            await ShowNotifications(window, page);
            InboxScrollOf(window).Offset = new(0, 600);
            await Settle(window);
            var shown = InboxViewport(window);
            var (anchor, next, focused) = (shown[0].Thread, shown[1].Thread, shown[2].Thread);
            var title = window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Single(text => text.Text == $"Row {focused}");
            title.Focus();
            await Settle(window);
            var top = TopOf(window, next);

            string[] kept = [.. Enumerable.Range(1, 40).Select(id => $"{id}").Where(id => id != anchor && id != focused)];
            api.Load(null, [.. kept.Select(id => RowThread(id))]);
            var list = InboxOf(window);
            await ReloadFollowingFirst(window, page, new(api.Session), () => WaitFor(() => ShownThreadIds(window).SequenceEqual(kept), window));
            await Settle(window);
            Assert.AreSame(list, InboxOf(window), "The list shown followed the rows.");

            Assert.AreEqual(top, TopOf(window, next), 1, "The next row shown takes the removed one's place.");
            Assert.IsNull(window.FocusManager!.GetFocusedElement(), "Focus doesn't move to another row.");
            AssertRowsShowTheirItems(window);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsHandoffAfterAReorderStaysOnItsThread() => s_session.Dispatch(async Task<bool> () =>
    {
        var database = SeedCatalog(WorkspaceCatalog.Empty);
        var lookups = new TargetLookups();
        lookups.Answer("repositories/113", """{"id":113,"full_name":"org/dest"}""");
        lookups.Answer("repos/org/dest/issues/5", ItemJson("org/dest", 5, "Row 5", pullRequest: true));
        var api = new FakeNotificationsApi();
        string Pull(int id) => PullThread($"{id}", 113, "org/dest", id, $"Row {id}");
        api.Load(null, [.. Enumerable.Range(1, 12).Select(Pull)]);
        var (window, page) = NotificationHandoffWindow(database, api, lookups);
        try
        {
            await ShowNotifications(window, page);
            var changes = new InboxChanges(InboxOf(window));
            string[] reversed = [.. Enumerable.Range(1, 12).Reverse().Select(id => $"{id}")];
            api.Load(null, [.. Enumerable.Range(1, 12).Reverse().Select(Pull)]);
            await ReloadFollowingFirst(window, page, new(api.Session), () => WaitFor(() => ShownThreadIds(window).SequenceEqual(reversed), window));
            Assert.AreEqual(1, changes.Swaps);

            ClickRow(window, "Create a workspace from Row 5");
            // Creating the workspace shows it over the page, so the rows are read from the list rather than the screen.
            NotificationItem[] Rows() => [.. InboxOf(window).Items.OfType<NotificationItem>()];
            await WaitFor(() => Rows().Single(item => item.Row.Thread.Id == "5").Handoff is { Pending: false }, window);
            await IdleAsync(window);
            Assert.AreEqual(new NotificationHandoff("Created Row 5.", Pending: false, Failed: false), Rows().Single(item => item.Row.Thread.Id == "5").Handoff);
            var saved = Saved(database);
            Assert.AreEqual(5, Items(saved, saved.Workspaces.Single().Id).Single(item => item.Item1 == WorkspaceItemKind.PullRequest).Item3);
            Assert.IsEmpty(Rows().Where(item => item.Row.Thread.Id != "5" && item.Handoff is not null));
            Assert.AreEqual(0, Marks(api));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}
