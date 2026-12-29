using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private static string[] HotlistThreads(int count, int first) =>
        [.. Enumerable.Range(first, count).Select(number => HotlistThread((100 + number).ToString(System.Globalization.CultureInfo.InvariantCulture),
            $"PR {number}", $"https://api.github.com/repos/else/renamed/pulls/{number}",
            updated: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(-number).ToString("O")))];

    /// <summary>Queues a load of <paramref name="count"/> pull requests, answering every GraphQL batch with all of them.</summary>
    private static void QueueLongHotlist(FakeNotificationsApi api, int count, int first = 1)
    {
        var prs = string.Join(',', Enumerable.Range(first, count).Select(number => $"\"p{number}\":{HotlistPr(number)}"));
        QueueHotlistLoad(api, prs, HotlistThreads(count, first));
        for (var batch = 25; batch < count; batch += 25)
            api.On(FakeNotificationsApi.GraphQL, () => Task.FromResult(HotlistAnswer(prs)));
    }

    private static TextBox FilterOf(ReviewWindow window) =>
        window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<TextBox>()
            .Single(box => Avalonia.Automation.AutomationProperties.GetName(box) == "Filter notifications");

    private static ScrollViewer HotlistScrollOf(ReviewWindow window) =>
        HotlistSectionOf(window)!.GetVisualDescendants().OfType<ScrollViewer>().First();

    private static ScrollViewer InboxScrollOf(ReviewWindow window) =>
        window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<ScrollViewer>()
            .Single(scroll => !scroll.GetVisualAncestors().Contains(HotlistSectionOf(window)!) && scroll.Content is ItemsControl);

    private static Rect InWindow(Visual visual, ReviewWindow window) =>
        new(visual.TranslatePoint(default, window)!.Value, visual.Bounds.Size);

    private static Grid PageOf(ReviewWindow window) => (Grid)window.FindControl<ContentControl>("DiscoveryContent")!.Content!;

    private static Control PageRow(ReviewWindow window, int row) => PageOf(window).Children.Single(child => Grid.GetRow(child) == row);

    /// <summary>The space under the whole filter, its margin included, that the hotlist and the inbox share.</summary>
    private static double Remaining(ReviewWindow window)
    {
        var filter = PageRow(window, 0);
        return PageOf(window).Bounds.Height - filter.Bounds.Height - filter.Margin.Bottom;
    }

    /// <summary>
    /// Scrolls to the end and checks the last item is then inside the scroller's viewport and inside the window, so a
    /// scroller taller than the page can't pass.
    /// </summary>
    private static async Task AssertLastReachable(ScrollViewer scroll, Func<Visual?> last, ReviewWindow window, string what)
    {
        scroll.Offset = new(0, scroll.Extent.Height);
        await IdleAsync(window);
        var item = last();
        Assert.IsNotNull(item, $"The last {what} was never realized.");
        var shown = InWindow(item, window);
        var viewport = InWindow(scroll, window);
        var content = InWindow(window.FindControl<ContentControl>("DiscoveryContent")!, window);
        Assert.IsTrue(shown.Top >= viewport.Top - 1 && shown.Bottom <= viewport.Bottom + 1,
            $"The last {what} at {shown} is outside its scroller at {viewport}.");
        Assert.IsTrue(shown.Top >= 0 && shown.Bottom <= Math.Min(content.Bottom, window.ClientSize.Height) + 1,
            $"The last {what} at {shown} is outside the page at {content} in a {window.ClientSize.Height} window.");
    }

    private static Task AssertEverythingReachable(ReviewWindow window) =>
        AssertLastReachable(HotlistScrollOf(window), () => HotlistSectionOf(window)!.GetVisualDescendants().OfType<SelectableTextBlock>()
            .LastOrDefault(text => text.Text == "PR 40"), window, "hotlist entry").ContinueWith(_ => AssertLastReachable(InboxScrollOf(window),
            () => InboxScrollOf(window).GetVisualDescendants().OfType<SelectableTextBlock>().LastOrDefault(text => text.Text == "PR 40"),
            window, "notification"), TaskScheduler.FromCurrentSynchronizationContext()).Unwrap();

    private static void AssertBudget(ReviewWindow window)
    {
        var remaining = Remaining(window);
        var region = HotlistSectionOf(window)!;
        var filter = InWindow(FilterOf(window), window);
        var content = InWindow(window.FindControl<ContentControl>("DiscoveryContent")!, window);
        var inbox = InWindow(PageRow(window, 2), window);
        Assert.IsTrue(filter.Top >= 0 && filter.Bottom <= window.ClientSize.Height, $"The filter at {filter} is outside the window.");
        Assert.IsTrue(filter.Bottom <= InWindow(region, window).Top + 1, "The filter comes before the hotlist.");
        // The approved budget: half of the page under the filter's own bounds.
        var budget = (PageOf(window).Bounds.Height - PageRow(window, 0).Bounds.Height) / 2;
        Assert.IsTrue(region.Bounds.Height <= budget + 1, $"The hotlist is {region.Bounds.Height} for a budget of {budget}.");
        Assert.IsTrue(inbox.Bottom <= content.Bottom + 1, $"The inbox at {inbox} runs past the page at {content}.");
        // Everything under the filter's row that the hotlist, at its limit and with its 16px margin, leaves.
        Assert.IsTrue(inbox.Height >= remaining - (budget + 16) - 1, $"The inbox is {inbox.Height} of {remaining}.");
    }

    [TestMethod]
    public Task HotlistLeavesTheFilterFirstAndEverythingReachable() => s_session.Dispatch(async Task<bool> () =>
    {
        var shortApi = new FakeNotificationsApi();
        QueueLongHotlist(shortApi, 1);
        var (small, smallPage, _) = HotlistWindow(shortApi);
        var api = new FakeNotificationsApi();
        QueueLongHotlist(api, 40);
        ReviewWindow? window = null;
        try
        {
            await ShowNotifications(small, smallPage);
            var filterTop = InWindow(FilterOf(small), small).Top;
            Assert.IsTrue(HotlistSectionOf(small)!.Bounds.Height < Remaining(small) / 4, "A short hotlist is only as tall as its rows.");

            (window, var page, _) = HotlistWindow(api);
            await ShowNotifications(window, page);
            Assert.AreEqual(filterTop, InWindow(FilterOf(window), window).Top, 0.5, "The filter stays put however long the hotlist is.");
            AssertBudget(window);
            await AssertEverythingReachable(window);

            window.Height = 600;
            await IdleAsync(window);
            Assert.AreEqual(filterTop, InWindow(FilterOf(window), window).Top, 0.5);
            AssertBudget(window);
            await AssertEverythingReachable(window);

            Assert.AreEqual(HotlistScrollOf(small).Extent.Height, HotlistScrollOf(small).Viewport.Height, 1,
                "A short hotlist isn't padded out to its limit.");
            return true;
        }
        finally
        {
            await CloseAsync(small);
            if (window is not null)
                await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task HotlistKeepsItsScrollPositionAsAMarkChanges() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueLongHotlist(api, 40, first: 3);
        var (window, page, _) = HotlistWindow(api);
        try
        {
            await ShowNotifications(window, page);
            api.On(MarkUrl("142"), () => new HttpResponseMessage(HttpStatusCode.BadGateway));
            var scroll = HotlistScrollOf(window);
            scroll.Offset = new(0, scroll.Extent.Height);
            await IdleAsync(window);
            ClickHotlist(window, "Open PR 42");
            await WaitFor(() => TargetViewShown(window) && Marks(api, "142") == 1, window);
            QueueLongHotlist(api, 40, first: 3);
            ClickShownDestination(window);
            await Settle(window, page);
            await WaitFor(() => HotlistTexts(window).Contains("Couldn't mark as read. GitHub returned HTTP 502."), window);

            scroll = HotlistScrollOf(window);
            scroll.Offset = new(0, scroll.Extent.Height);
            await IdleAsync(window);
            var offset = scroll.Offset.Y;
            Assert.IsTrue(offset > 0);
            var patch = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.On(MarkUrl("142"), () => patch.Task);
            ClickHotlist(window, "Retry marking PR 42 as read");
            await WaitFor(() => HotlistTexts(window).Contains("Marking as read..."), window);
            await IdleAsync(window);
            Assert.AreSame(scroll, HotlistScrollOf(window), "The hotlist keeps its scroller as marks change.");
            Assert.AreEqual(offset, scroll.Offset.Y, 1, "Marking doesn't move the hotlist.");

            patch.SetResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            await WaitFor(() => HotlistTexts(window).Contains("Couldn't mark as read. GitHub returned HTTP 502."), window);
            await IdleAsync(window);
            Assert.AreEqual(offset, scroll.Offset.Y, 1, "A failed mark doesn't move the hotlist.");

            api.On(MarkUrl("142"), () => new HttpResponseMessage(HttpStatusCode.ResetContent));
            ClickHotlist(window, "Retry marking PR 42 as read");
            await WaitFor(() => Marks(api, "142") == 3 && !HotlistTexts(window).Contains("Marking as read..."), window);
            await IdleAsync(window);
            // The failure line is gone, so the content is shorter and an offset at its end can only clamp to the new end.
            Assert.AreEqual(Math.Min(offset, scroll.Extent.Height - scroll.Viewport.Height), scroll.Offset.Y, 1,
                "A successful retry doesn't move the hotlist.");
            Assert.IsTrue(scroll.Offset.Y > 0);
            var title = HotlistSectionOf(window)!.GetVisualDescendants().OfType<SelectableTextBlock>().Last(text => text.Text == "PR 42");
            var top = title.TranslatePoint(default, scroll)!.Value.Y;
            Assert.IsTrue(top >= 0 && top + title.Bounds.Height <= scroll.Viewport.Height + 1, "The marked row stays in view.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}
