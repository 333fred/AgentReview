using System.Net;
using AgentReview.Core.AzureDevOps;
using AgentReview.Desktop;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using FlowsRow = AgentReview.Desktop.InsertionsProvider.FlowsRow;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    /// <summary>
    /// Refreshed content shows the account's earlier flows until its own read ends. Codeflow isn't read against those, so
    /// each favorite says why it shows no codeflow PRs, through a failed page refresh that keeps the content, until a
    /// refresh that succeeds reads them again.
    /// </summary>
    [TestMethod]
    [DataRow("subscriptions")]
    [DataRow("identity")]
    public Task ANewContentsFailedFlowsReadSaysWhyEachFavoriteHasNoCodeflow(string failing) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        var ado = ArcadeIntoRoslyn();
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 3000, github: github,
            prepareMaestro: failing == "identity" ? maestro => { maestro.Next("x"); maestro.Next(null); } : null);
        int users = 0, searches = 0;
        try
        {
            var window = opened.Window;
            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7, window);
            (users, searches) = (github.Count("user"), github.Searches);
            var first = opened.Page.Snapshot;

            opened.Tokens.Next("x");
            var held = failing == "subscriptions" ? ado.Hold("maestro:subscriptions") : null;
            await RefreshInsertions(opened);
            Assert.AreNotSame(first, opened.Page.Snapshot, "The refresh replaced the content.");
            if (held is not null)
            {
                await WaitForSignal(held.Reached.Task);
                await IdleAsync(window);
                AssertEarlierFlowsWithoutCodeflow(window, CodeflowData.FlowsPendingNote, failed: false);
                held.Answer.SetResult(Status(HttpStatusCode.InternalServerError));
            }
            await WaitFor(() => FlowsOf(window).Failed, window);
            StringAssert.Contains(FlowsOf(window).Status, failing == "identity" ? MaestroText.UnknownAccount : MaestroText.For(AdoFailure.NetworkFailure));
            AssertEarlierFlowsWithoutCodeflow(window, CodeflowData.FlowsFailedNote, failed: true);

            // A refresh that fails keeps the content, which still says why without reading its flows again. With the
            // Maestro token expired, reading them again would have to ask for another, and could find the identity.
            var failed = opened.Page.Snapshot;
            var (identities, maestroRequests) = (opened.Maestro.Count, ado.MaestroRequests.Count);
            opened.Clock.Now += TimeSpan.FromHours(2);
            opened.Tokens.Next("x", error: new AdoFailureException(AdoFailure.Expired));
            await RefreshInsertions(opened);
            Assert.AreSame(failed, opened.Page.Snapshot);
            await IdleAsync(window);
            Assert.AreEqual(identities, opened.Maestro.Count, "Failed flows wait for a refresh that replaces the content.");
            Assert.AreEqual(maestroRequests, ado.MaestroRequests.Count);
            AssertEarlierFlowsWithoutCodeflow(window, CodeflowData.FlowsFailedNote, failed: true);

            // Content a refresh replaces reads its flows, then codeflow, with the visit's sign-in.
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            Assert.AreNotSame(failed, opened.Page.Snapshot);
            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7, window);
            Assert.IsNull(GroupOf(window, "dotnet/roslyn").Codeflow);
            Assert.IsFalse(GroupOf(window, "dotnet/roslyn").CodeflowFailed);
            AssertEveryFavoriteShowsItsCodeflow(window);
            Assert.AreEqual(users, github.Count("user"));
            Assert.AreEqual(searches + 1, github.Searches);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }

        void AssertEarlierFlowsWithoutCodeflow(ReviewWindow window, string text, bool failed)
        {
            CollectionAssert.AreEqual(new[] { "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|C|enabled" }, FlowTexts(window));
            Assert.IsTrue(ListItems(window).OfType<FlowsRow>().All(row => row.Codeflow is null), "No PR or its actions show.");
            Assert.AreEqual(text, GroupOf(window, "dotnet/roslyn").Codeflow);
            Assert.AreEqual(failed, GroupOf(window, "dotnet/roslyn").CodeflowFailed);
            Assert.AreEqual(failed, FlowsOf(window).Failed, "The section says why flows aren't the content's own.");
            AssertEveryFavoriteShowsItsCodeflow(window);
            Assert.AreEqual(searches, github.Searches, "Nothing is searched for against the earlier flows.");
            Assert.AreEqual(users, github.Count("user"));
        }
    }, TestContext.CancellationToken);

    /// <summary>
    /// Content left while its flows load, then shown again by choosing the page over an item another page opened, reads
    /// its flows even when the page's refresh fails and keeps it.
    /// </summary>
    [TestMethod]
    public Task ContentShownAgainOverAnOpenedItemReadsTheFlowsItWasLeftWithout() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load("60", [IssueThread("5", "Nine")]);
        var gh = new TargetGitHub();
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        var ado = ArcadeIntoRoslyn();
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 3000, github: github, reviews: gh.Service(),
            notifications: api.Provider(Time));
        try
        {
            var window = opened.Window;
            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7, window);

            opened.Tokens.Next("x");
            var held = ado.Hold("maestro:subscriptions");
            await RefreshInsertions(opened);
            await WaitForSignal(held.Reached.Task);
            await IdleAsync(window);
            var content = InsertionsContent(window);
            Assert.AreEqual(CodeflowData.FlowsPendingNote, GroupOf(window, "dotnet/roslyn").Codeflow);

            var notifications = Page(window, "Notifications");
            await ShowNotifications(window, notifications);
            Assert.IsTrue(held.Token.IsCancellationRequested, "Leaving the page ended its flows read.");
            held.Answer.SetResult(Status(HttpStatusCode.InternalServerError));
            await WaitForSignal(held.Answered.Task);
            ClickRow(window, "Open Nine");
            await WaitFor(() => TargetViewShown(window), window);
            await IdleAsync(window);

            var subscriptions = ado.MaestroRequests.Count(request => request == "maestro:subscriptions");
            var restarted = ado.Hold("maestro:subscriptions");
            opened.Tokens.Next("x", error: new AdoFailureException(AdoFailure.Expired));
            SelectDestination(window, opened.Page.Name);
            await opened.Page.CurrentLoad;
            await IdleAsync(window);
            Assert.IsFalse(TargetViewShown(window));
            Assert.AreEqual(opened.Page.Name, ShownDestination(window));
            Assert.AreSame(content, InsertionsContent(window), "The failed refresh kept the content.");
            Assert.IsTrue(InsertionsContent(window)!.IsEffectivelyVisible);
            Assert.AreEqual(DiscoveryState.Stale, opened.Page.State);
            Assert.AreEqual(CodeflowData.FlowsPendingNote, GroupOf(window, "dotnet/roslyn").Codeflow);
            Assert.IsFalse(GroupOf(window, "dotnet/roslyn").CodeflowFailed);
            Assert.IsFalse(FlowsOf(window).Failed);
            AssertEveryFavoriteShowsItsCodeflow(window);

            await WaitFor(() => restarted.Reached.Task.IsCompleted, window, condition: "the content shown again to read its flows");
            Assert.AreEqual(subscriptions + 1, SubscriptionReads());
            (int users, int searches, int identities) = (github.Count("user"), github.Searches, opened.Maestro.Count);

            // The page keeping the content through another load doesn't read the flows again while they're being read. With
            // the earlier Maestro token expired, a second read would also have to ask for the identity again.
            opened.Clock.Now += TimeSpan.FromHours(2);
            opened.Tokens.Next("x", error: new AdoFailureException(AdoFailure.Expired));
            await RefreshInsertions(opened);
            Assert.AreSame(content, InsertionsContent(window));
            Assert.AreEqual(DiscoveryState.Stale, opened.Page.State);
            await IdleAsync(window);
            Assert.AreEqual(identities, opened.Maestro.Count, "The Maestro identity isn't asked for again.");
            Assert.AreEqual(subscriptions + 1, SubscriptionReads(), "Flows being read aren't read twice.");
            Assert.AreEqual(CodeflowData.FlowsPendingNote, GroupOf(window, "dotnet/roslyn").Codeflow);
            AssertEveryFavoriteShowsItsCodeflow(window);

            // Settings covering the page doesn't end the read; the flows it brings apply, but codeflow waits to be seen.
            var settings = window.FindControl<ToggleButton>("SettingsButton")!;
            settings.IsChecked = true;
            settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.IsFalse(InsertionsContent(window)!.IsEffectivelyVisible);
            Assert.IsFalse(restarted.Token.IsCancellationRequested);
            restarted.Answer.SetResult(null);
            await WaitForSignal(restarted.Answered.Task);
            await WaitFor(() => GroupOf(window, "dotnet/roslyn").Codeflow != CodeflowData.FlowsPendingNote, window);
            await IdleAsync(window);
            CollectionAssert.AreEqual(new[] { "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|C|enabled" }, FlowTexts(window));
            Assert.AreEqual(users, github.Count("user"));
            Assert.AreEqual(searches, github.Searches, "Covered content doesn't search.");
            // The read's own default channels request asked for a token in place of the expired one.
            Assert.AreEqual(identities + 1, opened.Maestro.Count);
            identities = opened.Maestro.Count;

            opened.Tokens.Next("x", error: new AdoFailureException(AdoFailure.Expired));
            settings.IsChecked = false;
            settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await opened.Page.CurrentLoad;
            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7, window);
            Assert.AreSame(content, InsertionsContent(window));
            await WaitFor(() => RowButton(window, "Open codeflow PR dotnet/roslyn#7") is not null, window);
            Assert.AreEqual(subscriptions + 1, SubscriptionReads(), "Flows read while covered aren't read again.");
            Assert.AreEqual(identities, opened.Maestro.Count);
            Assert.AreEqual(searches + 1, github.Searches);
            AssertEveryFavoriteShowsItsCodeflow(window);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }

        int SubscriptionReads() => ado.MaestroRequests.Count(request => request == "maestro:subscriptions");
    }, TestContext.CancellationToken);

    /// <summary>Content whose flows read found another account asks nothing more of Maestro when the page is chosen again.</summary>
    [TestMethod]
    public Task ContentThatFoundAnotherAccountReadsNoFlowsWhenChosenAgain() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load("60", [IssueThread("5", "Nine")]);
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        var ado = ArcadeIntoRoslyn();
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 3000, github: github, notifications: api.Provider(Time));
        try
        {
            var window = opened.Window;
            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7, window);

            opened.Tokens.Next("x");
            var asked = opened.Maestro.Count;
            var other = opened.Maestro.Next("y", gated: true)!;
            await RefreshInsertions(opened);
            await WaitFor(() => opened.Maestro.Count == asked + 1, window);
            var shown = ShownInsertions(window)!;

            var settings = window.FindControl<ToggleButton>("SettingsButton")!;
            settings.IsChecked = true;
            settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            other.SetResult();
            await WaitFor(() => shown.AccountChangeSeen, window);

            await ShowNotifications(window, Page(window, "Notifications"));
            // With the earlier token expired, any read would have to ask Azure CLI for another.
            opened.Clock.Now += TimeSpan.FromHours(2);
            var maestro = opened.Maestro.Count;
            var subscriptions = ado.MaestroRequests.Count(request => request == "maestro:subscriptions");
            SelectDestination(window, opened.Page.Name);
            await opened.Page.CurrentLoad;
            await IdleAsync(window);
            Assert.AreEqual(DiscoveryState.Failed, opened.Page.State);
            Assert.AreNotSame(shown, ShownInsertions(window), "The page dropped the earlier account's content.");
            Assert.AreEqual(maestro, opened.Maestro.Count, "Nothing is asked of Maestro as the earlier account.");
            Assert.AreEqual(subscriptions, ado.MaestroRequests.Count(request => request == "maestro:subscriptions"));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);
}
