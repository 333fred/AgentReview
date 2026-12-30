using System.Net;
using AgentReview.Core.AzureDevOps;
using AgentReview.Desktop;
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

            // A refresh that fails keeps the content, which still says why.
            var failed = opened.Page.Snapshot;
            opened.Tokens.Next("x", error: new AdoFailureException(AdoFailure.Expired));
            await RefreshInsertions(opened);
            Assert.AreSame(failed, opened.Page.Snapshot);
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
}
