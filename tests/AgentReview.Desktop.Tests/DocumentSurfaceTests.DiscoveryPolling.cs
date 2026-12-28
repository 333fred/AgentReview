using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private DiscoveryResult Polled(GatedSnapshot snapshot, TimeSpan? after) =>
        new DiscoveryResult.Loaded(snapshot) { NextPoll = after is { } wait ? Time.GetUtcNow() + wait : null };

    [TestMethod]
    public Task DiscoveryPollsWhenTheProviderAsksAndStopsWhenSuspended() => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow();
        var (window, provider) = (opened.Window, opened.Notifications);
        try
        {
            await IdleAsync(window);
            var page = Page(window, "Notifications");
            var (first, firstHandled) = (await provider.NextAsync(), page.CurrentLoad);
            first.Gate.TrySetResult(Polled(new("First", 1), TimeSpan.FromSeconds(60)));
            await firstHandled;

            await AdvanceAsync(window, TimeSpan.FromSeconds(59));
            Assert.AreEqual(1, provider.CallCount);
            await AdvanceAsync(window, TimeSpan.FromSeconds(1));
            var (polled, polledHandled) = (await provider.NextAsync(), page.CurrentLoad);
            Assert.AreEqual(2, provider.CallCount);
            Assert.AreEqual(first.Context.Visit, polled.Context.Visit, "Polling is part of the same visit.");

            polled.Gate.TrySetResult(Polled(new("Polled", 1), null));
            await polledHandled;
            await AdvanceAsync(window, TimeSpan.FromDays(1));
            Assert.AreEqual(2, provider.CallCount, "A suspended page loads again only when asked.");
            return true;
        }
        finally
        {
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DiscoveryPollNeverOverlapsALoadAndCountsFromTheLoadThatFinished() => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow();
        var (window, provider) = (opened.Window, opened.Notifications);
        try
        {
            await IdleAsync(window);
            var page = Page(window, "Notifications");
            var (first, firstHandled) = (await provider.NextAsync(), page.CurrentLoad);
            first.Gate.TrySetResult(Polled(new("First", 1), TimeSpan.FromSeconds(60)));
            await firstHandled;

            await AdvanceAsync(window, TimeSpan.FromSeconds(30));
            var (manual, manualHandled) = await StartLoad(provider, page, () => ClickNamed(window, "DiscoveryRefresh"));
            await AdvanceAsync(window, TimeSpan.FromMinutes(5));
            Assert.AreEqual(2, provider.CallCount, "No poll starts while a load runs.");

            manual.Gate.TrySetResult(Polled(new("Manual", 1), TimeSpan.FromSeconds(60)));
            await manualHandled;
            await AdvanceAsync(window, TimeSpan.FromSeconds(59));
            Assert.AreEqual(2, provider.CallCount);
            await AdvanceAsync(window, TimeSpan.FromSeconds(1));
            await provider.NextAsync();
            Assert.AreEqual(3, provider.CallCount);
            return true;
        }
        finally
        {
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DiscoveryPollWaitsForADistantTimeWithoutLoadingEarly() => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow();
        var (window, provider) = (opened.Window, opened.Notifications);
        try
        {
            await IdleAsync(window);
            var page = Page(window, "Notifications");
            var (first, firstHandled) = (await provider.NextAsync(), page.CurrentLoad);
            first.Gate.TrySetResult(new DiscoveryResult.Failed("Wait") { NextPoll = Time.GetUtcNow() + TimeSpan.FromDays(3) });
            await firstHandled;

            await AdvanceAsync(window, TimeSpan.FromDays(3) - TimeSpan.FromSeconds(1));
            Assert.AreEqual(1, provider.CallCount);
            await AdvanceAsync(window, TimeSpan.FromSeconds(1));
            await provider.NextAsync();
            Assert.AreEqual(2, provider.CallCount);
            return true;
        }
        finally
        {
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DiscoveryStopsPollingWhenLeftAndReturnsShowingTheAgeOfWhatItHas() => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = OpenDiscoveryWindow(withWorkspace: true);
        var (window, provider) = (opened.Window, opened.Notifications);
        try
        {
            await IdleAsync(window);
            var page = Page(window, "Notifications");
            var (first, firstHandled) = await StartLoad(provider, page, () => SelectDestination(window, "Notifications"));
            var earlier = new GatedSnapshot("Earlier", 1);
            first.Gate.TrySetResult(Polled(earlier, TimeSpan.FromSeconds(60)));
            await firstHandled;

            SelectWorkspace(window, opened.Workspace!.Id);
            await AdvanceAsync(window, TimeSpan.FromHours(3));
            Assert.AreEqual(1, provider.CallCount, "A page that isn't shown doesn't poll.");

            var (returned, returnedHandled) = await StartLoad(provider, page, () => SelectDestination(window, "Notifications"));
            Assert.AreEqual(first.Context.Visit + 1, returned.Context.Visit);
            Assert.AreSame(earlier, ShownSnapshot(window));
            Assert.AreEqual("Refreshing; showing results from 3 hours ago.", DiscoveryStatus(window));

            returned.Gate.TrySetResult(new DiscoveryResult.Failed("boom"));
            await returnedHandled;
            Assert.AreEqual("Couldn't refresh Notifications; showing results from 3 hours ago. boom", DiscoveryFailure(window));
            return true;
        }
        finally
        {
            await CloseDiscoveryWindow(opened);
        }
    }, TestContext.CancellationToken);
}
