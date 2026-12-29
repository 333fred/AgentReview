using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Net;
using AgentReview.Core.Notifications;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private static ObservableCollection<NotificationItem> ShownItems(ReviewWindow window) =>
        (ObservableCollection<NotificationItem>)window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants()
            .OfType<ItemsControl>().Single().ItemsSource!;

    // Preparation runs inline and posts its result at normal priority, so a background flush runs after that post.
    private static async Task PrepareQueued(HeldScheduler preparation)
    {
        foreach (var task in preparation.Queued)
        {
            preparation.Run(task);
            await task;
        }
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    [TestMethod]
    public Task NotificationsRowsOfAnotherAccountNeverJoinTheShownList() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1", title: "One")]);
        var preparation = new HeldScheduler();
        var (window, page, _) = OpenNotificationsWindow(api, api.Provider(Time, preparation));
        using var hold = new ManualResetEventSlim();
        using var blocked = new ManualResetEventSlim();
        var armed = 0;
        try
        {
            await ShowNotifications(window, page);
            await PrepareQueued(preparation);
            await IdleAsync(window);
            // A query the other account's rows also match, so the list would show them if it took them.
            await TypeQuery(window, "repo:octo/repo");
            var shown = ShownItems(window);
            var added = new List<string>();
            shown.CollectionChanged += (_, args) =>
            {
                if (args.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Replace)
                    added.AddRange(args.NewItems!.OfType<NotificationItem>().Select(item => item.Row.Thread.Id));
            };

            api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":2,"login":"other"}"""));
            var other = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.On(FakeNotificationsApi.Page(1), () => other.Task);
            api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":2,"login":"other"}"""));
            api.On(FakeNotificationsApi.Page(1), () => FakeNotificationsApi.Json($"[{FakeNotificationsApi.Thread("9", title: "Nine")}]"));
            var pages = api.Sent.Count(url => url == FakeNotificationsApi.Page(1));
            page.Refresh();
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.Page(1)) == pages + 1, window);

            // Runs after the list's own handler, holding the other account's load until the test lets it finish, so
            // the list is offered its rows before the page can reset.
            api.Session.Changed += () =>
            {
                if (Interlocked.Exchange(ref armed, 0) == 1)
                {
                    blocked.Set();
                    hold.Wait();
                }
            };
            armed = 1;
            other.SetResult(FakeNotificationsApi.Json($"[{FakeNotificationsApi.Thread("9", title: "Nine")}]"));
            await WaitFor(() => blocked.IsSet, window);
            Assert.IsNotEmpty(preparation.Queued, "The list was offered the other account's rows.");
            await PrepareQueued(preparation);
            Assert.AreSame(shown, ShownItems(window), "The page hasn't reset yet.");
            CollectionAssert.AreEqual(new[] { "1" }, shown.Select(item => item.Row.Thread.Id).ToArray());

            hold.Set();
            await WaitFor(() =>
            {
                foreach (var task in preparation.Queued)
                    preparation.Run(task);
                return page.State == DiscoveryState.Populated && ShownThreadIds(window).SequenceEqual(["9"]);
            }, window);
            await IdleAsync(window);
            Assert.IsEmpty(added, "Another account's rows never joined the earlier account's list.");
            Assert.AreEqual("", QueryInput(window).Text ?? "", "A query belongs to the account it was typed for.");
            AssertCountShowsRows(window);
            Assert.AreEqual(pages + 2, api.Sent.Count(url => url == FakeNotificationsApi.Page(1)), "The page reloads once as the other account.");
            return true;
        }
        finally
        {
            hold.Set();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsRowsPreparedLateDontRebuildAnUnchangedList() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        string[] threads = [.. Enumerable.Range(1, 40).Select(id => FakeNotificationsApi.Thread($"{id}", title: $"Row {id}"))];
        api.Load(null, threads);
        var preparation = new HeldScheduler();
        var provider = api.Provider(Time, preparation);
        var (window, page, _) = OpenNotificationsWindow(api, provider);
        async Task Prepare(Task task)
        {
            preparation.Run(task);
            await task;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
        try
        {
            await ShowNotifications(window, page);
            foreach (var task in preparation.Queued)
                await Prepare(task);
            var content = window.FindControl<ContentControl>("DiscoveryContent")!;
            ScrollViewer Scroller() => content.GetVisualDescendants().OfType<ScrollViewer>().Single(scroller => scroller.Content is ItemsControl);
            Scroller().Offset = new(0, 600);
            await IdleAsync(window);
            var offset = Scroller().Offset;
            Assert.AreNotEqual(0, offset.Y);
            var realized = RealizedRows(window);
            var (marked, title) = (realized[1].Item.Row.Thread.Id, realized[1].Item.Row.Thread.Title);
            var focused = content.GetVisualDescendants().OfType<SelectableTextBlock>().Single(text => text.Text == realized[3].Item.Row.Thread.Title);
            focused.Focus();

            var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.On($"https://api.github.com/notifications/threads/{marked}", () => held.Task);
            var mark = provider.MarkReadAsync(ShownThread(window, marked));
            await WaitFor(() => preparation.Queued.Length == 1, window);
            var marking = preparation.Queued.Single();
            held.SetResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            await mark;
            await WaitFor(() => preparation.Queued.Length == 2, window);
            var failed = preparation.Queued.Single(task => task != marking);

            // The failure is shown first; the older Marking rows are prepared after it.
            const string error = "Couldn't mark as read. GitHub returned HTTP 502.";
            await Prepare(failed);
            await Prepare(marking);
            var list = content.Content;

            api.Load(null, threads);
            page.Refresh();
            await page.CurrentLoad;
            await IdleAsync(window);

            Assert.AreSame(list, content.Content, "An unchanged list isn't rebuilt.");
            Assert.AreEqual(offset, Scroller().Offset);
            Assert.AreSame(focused, window.FocusManager!.GetFocusedElement());
            Assert.AreEqual(error, RealizedRows(window).Single(row => row.Item.Row.Thread.Id == marked).Texts[^1]);
            Assert.IsNotNull(RowButton(window, $"Retry marking {title} as read"));
            Assert.DoesNotContain("Marking as read...", ContentTexts(window));
            AssertRowsShowTheirItems(window);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}
