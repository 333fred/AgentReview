using AgentReview.Core.AzureDevOps;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private const string CodeflowChecking = "Checking your GitHub.com sign-in; showing earlier codeflow results.";

    private static string Runs(int count, string run) => $"[{string.Join(',', Enumerable.Repeat(run, count))}]";

    private const string Passed = """{"status":"COMPLETED","conclusion":"SUCCESS"}""";

    [TestMethod]
    [DataRow("passed", "100 passed · more checks not read")]
    [DataRow("failed", "Checks failed: 1/100 · more checks not read")]
    [DataRow("running", "Checks running: 1/100 · more checks not read")]
    [DataRow("queued", "Checks queued: 99/100 passed · more checks not read")]
    [DataRow("statuses", "No checks read · more checks not read")]
    [DataRow("unsaid", null)]
    [DataRow("all", "All 100 checks passed")]
    public Task CodeflowSaysWhenGitHubHasMoreChecksThanItRead(string read, string? summary) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(30, "from dotnet/arcade")];
        var id = CodeflowId("dotnet/roslyn", 30);
        github.Runs[id] = read switch
        {
            "failed" => $"[{"""{"status":"COMPLETED","conclusion":"FAILURE"}"""},{Runs(99, Passed)[1..]}",
            "running" => $"[{"""{"status":"IN_PROGRESS","conclusion":null}"""},{Runs(99, Passed)[1..]}",
            "queued" => $"[{"""{"status":"QUEUED","conclusion":null}"""},{Runs(99, Passed)[1..]}",
            "statuses" => Runs(100, "{}"),
            _ => Runs(100, Passed),
        };
        github.MoreChecks[id] = read switch
        {
            "all" => false,
            "unsaid" => null,
            _ => true,
        };
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await CodeflowRead(opened, "dotnet/roslyn");
            StringAssert.Contains(github.ChecksQueries.Single(), "contexts(first:100){pageInfo{hasNextPage} nodes{");
            var texts = ContentTexts(window);
            if (summary is null)
            {
                // Without page information, whether more checks were left out can't be told, so nothing is summarized.
                Assert.AreEqual("Couldn't load codeflow PRs. GitHub returned something AgentReview couldn't read.",
                    GroupOf(window, "dotnet/roslyn").Codeflow);
                Assert.IsFalse(texts.Any(text => text.StartsWith("PR dotnet/roslyn#30", StringComparison.Ordinal)), string.Join("\n", texts));
            }
            else
            {
                CollectionAssert.Contains(texts, $"PR dotnet/roslyn#30 · open · {summary}", string.Join("\n", texts));
            }
            AssertEveryFavoriteShowsItsCodeflow(window);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public Task ASignInChangedWhileThePageWasAwayIsCheckedOnReturn(bool otherAccount, bool probeFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1")]);
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github,
            notifications: api.Provider(Time));
        try
        {
            var window = opened.Window;
            var notifications = Page(window, "Notifications");
            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7, window);
            var content = InsertionsContent(window);
            await ShowNotifications(window, notifications);
            var epoch = window.AccountEpochForTesting;

            // gh now signs in as another account, whose codeflow PR is another one.
            if (otherAccount)
            {
                github.AccountId = 2;
                github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(9, "from dotnet/arcade")];
            }
            var probe = github.Hold("user");
            var refresh = opened.Tokens.Next("x", gated: true, error: new AdoFailureException(AdoFailure.Expired))!;
            var reset = otherAccount ? opened.Tokens.Next("x", gated: true) : null;
            SelectDestination(window, opened.Page.Name);
            await WaitFor(() => github.Count("user") == 2, window);
            await WaitForSignal(probe.Reached.Task);
            await IdleAsync(window);
            Assert.AreSame(content, InsertionsContent(window));
            Assert.AreEqual(CodeflowChecking, FlowsOf(window).GitHubStatus);
            Assert.AreEqual(7, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"), "Earlier results stay while it's checked.");
            AssertEveryFavoriteShowsItsCodeflow(window);

            if (!probeFirst)
            {
                refresh.SetResult();
                await opened.Page.CurrentLoad;
                await IdleAsync(window);
                Assert.AreEqual(DiscoveryState.Stale, opened.Page.State);
                Assert.AreEqual(2, github.Count("user"), "The load ending shares the check under way.");
            }
            probe.Answer.SetResult(null);
            if (!otherAccount)
            {
                await WaitFor(() => FlowsOf(window).GitHubStatus is null, window);
                Assert.AreEqual(epoch, window.AccountEpochForTesting);
                Assert.AreSame(content, InsertionsContent(window));
                Assert.AreEqual(7, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
                Assert.AreEqual((2, 2, 1), (github.TokenRuns, github.Count("user"), github.Searches), "Every favorite is final.");
                refresh.TrySetResult();
                return true;
            }

            await WaitFor(() => window.AccountEpochForTesting == epoch + 1, window);
            await IdleAsync(window);
            Assert.IsNull(InsertionsContent(window), "Nothing of the earlier account is shown.");
            Assert.IsNull(notifications.Snapshot, "Every page is reset.");
            refresh.TrySetResult();
            reset!.SetResult();
            await opened.Page.CurrentLoad;
            await WaitFor(() => InsertionsContent(window) is not null
                && ListItems(window).OfType<InsertionsProvider.FlowsRow>().Any(row => row.Codeflow?.Primary?.Number == 9), window);
            Assert.AreEqual(9, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            // Like Notifications, the page shown after the reset gets a sign-in of its own.
            Assert.AreEqual((3, 3), (github.TokenRuns, github.Count("user")));
            CollectionAssert.AreEqual(new[] { "token1", "token3" },
                github.Sent.Where(sent => sent.Key.StartsWith("search:", StringComparison.Ordinal)).Select(sent => sent.Token).ToArray());
            Assert.AreEqual(epoch + 1, window.AccountEpochForTesting);
            AssertEveryFavoriteShowsItsCodeflow(window);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task ASignInAskedForInAnEarlierVisitNeverReplacesALaterOne(bool earlierRegistersFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1")]);
        var github = new FakeCodeflow { ProbeClock = new ProbeClock { HoldCall = 2 } };
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        // Were the first visit's sign-in to report, it would be another account, which would reset the page.
        github.AccountByToken["token1"] = 2;
        var clock = github.ProbeClock;
        var token = github.HoldToken();
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github,
            notifications: api.Provider(Time));
        try
        {
            var window = opened.Window;
            var notifications = Page(window, "Notifications");
            var credentials = github.Credentials;

            // Visit 1's sign-in is running gh, which holds every later acquisition behind it.
            await WaitForSignal(token.Reached.Task);
            Assert.AreEqual(1, github.TokenRuns);
            var g0 = credentials.LatestGenerationForTesting;
            Assert.IsNotNull(g0);

            // Visit 2's sign-in is held before it asks for a credential.
            await ShowAgain(opened, leave: true, notifications);
            var epoch = window.AccountEpochForTesting;
            await WaitForSignal(clock.Reached.Task);
            StringAssert.Contains(clock.HeldStack, "CodeflowSource.ProbeAsync");
            Assert.AreEqual(1L, credentials.AcquireCallsForTesting);
            Assert.AreEqual(g0, credentials.LatestGenerationForTesting);

            // Visit 3's asks for one, which waits behind visit 1's.
            await ShowAgain(opened, leave: true, notifications);
            await WaitFor(() => credentials.AcquireCallsForTesting == 2 && credentials.LatestGenerationForTesting > g0, window);
            var g2 = credentials.LatestGenerationForTesting;
            Assert.AreEqual(1, github.TokenRuns);

            if (earlierRegistersFirst)
            {
                // Visit 2's asks while visit 3's hasn't started.
                clock.Release();
                await WaitFor(() => credentials.AcquireCallsForTesting == 3, window);
                Assert.AreEqual(g2, credentials.LatestGenerationForTesting, "Visit 2's sign-in took over visit 3's.");
                token.Answer.SetResult();
            }
            else
            {
                // Visit 2's asks once visit 3's has started.
                token.Answer.SetResult();
                await WaitFor(() => github.TokenRuns == 2, window);
                clock.Release();
                await WaitFor(() => credentials.AcquireCallsForTesting == 3, window);
                Assert.AreEqual(g2, credentials.LatestGenerationForTesting, "Visit 2's sign-in started an acquisition after visit 3's.");
            }

            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7, window);
            await IdleAsync(window);
            Assert.AreEqual(2, github.TokenRuns);
            CollectionAssert.AreEqual(new[] { "token2" },
                github.Sent.Where(sent => sent.Key.StartsWith("search:", StringComparison.Ordinal)).Select(sent => sent.Token).ToArray());
            Assert.AreEqual(epoch, window.AccountEpochForTesting, "Earlier visits' sign-ins report nothing.");
            Assert.IsNull(FlowsOf(window).GitHubError);
            AssertEveryFavoriteShowsItsCodeflow(window);
            return true;
        }
        finally
        {
            clock.Release();
            token.Answer.TrySetResult();
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ASignInCheckUnderWayWhenSettingsCoversThePageIsAskedForAgainOnReturn() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        var stale = github.Hold("user");
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            var signInsEnded = 0;
            opened.Provider.SignInEndedForTesting = () => signInsEnded++;
            await WaitForSignal(stale.Reached.Task);
            var epoch = window.AccountEpochForTesting;
            ToggleSettings(window, open: true);
            await IdleAsync(window);
            opened.Tokens.Next("x", error: new AdoFailureException(AdoFailure.Expired));
            ToggleSettings(window, open: false);
            await opened.Page.CurrentLoad;
            await WaitForSignal(stale.Canceled.Task);

            // The return asks again without waiting for the earlier check, which may never answer.
            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7, window);
            Assert.AreEqual((2, 2), (github.TokenRuns, github.Count("user")));
            CollectionAssert.AreEqual(new[] { "token2" },
                github.Sent.Where(sent => sent.Key.StartsWith("search:", StringComparison.Ordinal)).Select(sent => sent.Token).ToArray());

            var ended = github.Ended.Count;
            stale.Answer.SetResult(FakeCodeflow.User(2));
            await WaitFor(() => signInsEnded == 2, window);
            await IdleAsync(window);
            Assert.AreEqual(epoch, window.AccountEpochForTesting, "The earlier check reports nothing.");
            Assert.AreEqual(ended, github.Ended.Count, "No read waited for it.");
            Assert.AreEqual(7, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            Assert.AreEqual(1, github.Searches);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ContentReplacingContentInTheSameVisitSharesItsSignInCheck() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        var probe = github.Hold("user");
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(probe.Reached.Task);
            var replaced = InsertionsContent(window);
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            Assert.AreNotSame(replaced, InsertionsContent(window));
            await IdleAsync(window);
            Assert.AreEqual(1, github.Count("user"));
            Assert.IsFalse(probe.Canceled.Task.IsCompleted, "Content replaced in the same visit keeps its check.");
            probe.Answer.SetResult(null);
            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7, window);
            Assert.AreEqual((1, 1, 1), (github.TokenRuns, github.Count("user"), github.Searches));
            Assert.IsFalse(probe.Canceled.Task.IsCompleted);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task ASignInAskedForInAnEarlierVisitReportsNothing(bool earlierAnswersFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1")]);
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        var stale = github.Hold("user");
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github,
            notifications: api.Provider(Time));
        try
        {
            var window = opened.Window;
            var signInsEnded = 0;
            opened.Provider.SignInEndedForTesting = () => signInsEnded++;
            await WaitForSignal(stale.Reached.Task);
            var current = github.Hold("user");
            await ShowAgain(opened, leave: true, Page(window, "Notifications"));
            await WaitForSignal(current.Reached.Task);
            var epoch = window.AccountEpochForTesting;
            var content = InsertionsContent(window);

            if (earlierAnswersFirst)
            {
                stale.Answer.SetResult(FakeCodeflow.User(2));
                await WaitFor(() => signInsEnded == 1, window);
                await IdleAsync(window);
                Assert.AreEqual(epoch, window.AccountEpochForTesting);
                Assert.AreSame(content, InsertionsContent(window));
                current.Answer.SetResult(null);
                await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7, window);
            }
            else
            {
                current.Answer.SetResult(null);
                await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7, window);
                stale.Answer.SetResult(FakeCodeflow.User(2));
                await WaitFor(() => signInsEnded == 2, window);
                await IdleAsync(window);
            }
            Assert.AreEqual(epoch, window.AccountEpochForTesting);
            Assert.AreSame(content, InsertionsContent(window));
            Assert.AreEqual((2, 2, 1), (github.TokenRuns, github.Count("user"), github.Searches));
            AssertEveryFavoriteShowsItsCodeflow(window);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task InsertionsAndFlowsShowWhileAReturnChecksTheSignIn() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1")]);
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github,
            notifications: api.Provider(Time));
        try
        {
            var window = opened.Window;
            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7, window);
            await ShowNotifications(window, Page(window, "Notifications"));
            var probe = github.Hold("user");
            opened.Tokens.Next("x");
            SelectDestination(window, opened.Page.Name);
            await WaitForSignal(probe.Reached.Task);
            await opened.Page.CurrentLoad;
            await FlowsSettled(window);
            Assert.AreEqual(DiscoveryState.Populated, opened.Page.State);
            Assert.IsNotEmpty(ListRows(window));
            Assert.IsNotNull(RowOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            Assert.IsFalse(probe.Answer.Task.IsCompleted);

            var rows = ListRows(window);
            probe.Answer.SetResult(FakeCodeflow.Unauthorized());
            await WaitFor(() => FlowsOf(window).GitHubError is not null, window);
            await IdleAsync(window);
            CollectionAssert.AreEqual(rows, ListRows(window));
            Assert.AreEqual(DiscoveryState.Populated, opened.Page.State);
            AssertEveryFavoriteShowsItsCodeflow(window);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task FinalCodeflowIsCheckedAgainWhenSettingsStopsCoveringThePage() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7, window);
            var epoch = window.AccountEpochForTesting;
            ToggleSettings(window, open: true);
            await IdleAsync(window);
            var probe = github.Hold("user");
            opened.Tokens.Next("x", error: new AdoFailureException(AdoFailure.Expired));
            ToggleSettings(window, open: false);
            await opened.Page.CurrentLoad;
            await WaitForSignal(probe.Reached.Task);
            await IdleAsync(window);
            Assert.AreEqual(CodeflowChecking, FlowsOf(window).GitHubStatus);
            Assert.AreEqual(7, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            AssertEveryFavoriteShowsItsCodeflow(window);

            probe.Answer.SetResult(null);
            await WaitFor(() => FlowsOf(window).GitHubStatus is null, window);
            Assert.AreEqual(epoch, window.AccountEpochForTesting);
            Assert.AreEqual(7, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            Assert.AreEqual((2, 2, 1), (github.TokenRuns, github.Count("user"), github.Searches));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task ASignInWaitingForGhEndsWhenThePageIsLeftOrClosedAndNeverAsksGitHub(bool close) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1")]);
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        // Were the sign-in to report, it would be another account than Notifications', which would reset every page.
        github.AccountByToken["token1"] = 2;
        var token = github.HoldToken();
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github,
            notifications: api.Provider(Time));
        var closed = false;
        try
        {
            var window = opened.Window;
            var signInsEnded = 0;
            opened.Provider.SignInEndedForTesting = () => signInsEnded++;
            await WaitForSignal(token.Reached.Task);
            var epoch = window.AccountEpochForTesting;
            if (close)
            {
                var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                window.Closed += (_, _) => gone.TrySetResult();
                window.Close();
                await WaitForSignal(gone.Task);
                closed = true;
            }
            else
            {
                await ShowNotifications(window, Page(window, "Notifications"));
            }

            // The sign-in stops waiting for gh, which is shared and keeps running.
            await WaitFor(() => signInsEnded == 1);
            Assert.IsFalse(token.Finished.Task.IsCompleted);
            Assert.AreEqual((1, 0), (github.TokenRuns, github.Count("user")));

            token.Answer.SetResult();
            await WaitForSignal(token.Finished.Task);
            await IdleAsync(window);
            Assert.AreEqual((1, 0, 1), (github.TokenRuns, github.Count("user"), signInsEnded));
            Assert.AreEqual(epoch, window.AccountEpochForTesting, "The sign-in reports nothing.");
            return true;
        }
        finally
        {
            token.Answer.TrySetResult();
            if (!closed)
                await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ASignInCheckingItsAccountWhenThePageIsLeftIsCanceled() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1")]);
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        github.AccountByToken["token1"] = 2;
        var probe = github.Hold("user");
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github,
            notifications: api.Provider(Time));
        try
        {
            var window = opened.Window;
            var signInsEnded = 0;
            opened.Provider.SignInEndedForTesting = () => signInsEnded++;
            await WaitForSignal(probe.Reached.Task);
            var epoch = window.AccountEpochForTesting;
            await ShowNotifications(window, Page(window, "Notifications"));

            await WaitForSignal(probe.Canceled.Task);
            probe.Answer.SetResult(null);
            await WaitFor(() => signInsEnded == 1, window);
            await IdleAsync(window);
            Assert.AreEqual(epoch, window.AccountEpochForTesting, "The sign-in reports nothing.");
            Assert.AreEqual((1, 1, 0), (github.TokenRuns, github.Count("user"), github.Searches));
            return true;
        }
        finally
        {
            probe.Answer.TrySetResult(null);
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ASignInHeldBeforeAskingForACredentialWhenThePageIsLeftNeverRunsGh() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1")]);
        var github = new FakeCodeflow { ProbeClock = new ProbeClock { HoldCall = 1 } };
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        github.AccountByToken["token1"] = 2;
        var clock = github.ProbeClock;
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github,
            notifications: api.Provider(Time));
        try
        {
            var window = opened.Window;
            var credentials = github.Credentials;
            var signInsEnded = 0;
            opened.Provider.SignInEndedForTesting = () => signInsEnded++;
            await WaitForSignal(clock.Reached.Task);
            StringAssert.Contains(clock.HeldStack, "CodeflowSource.ProbeAsync");
            Assert.AreEqual(0L, credentials.AcquireCallsForTesting);
            var epoch = window.AccountEpochForTesting;
            await ShowNotifications(window, Page(window, "Notifications"));

            clock.Release();
            await WaitFor(() => signInsEnded == 1, window);
            await IdleAsync(window);
            // It asked, and was turned away before anything was registered or run.
            Assert.AreEqual(1L, credentials.AcquireCallsForTesting);
            Assert.IsNull(credentials.LatestGenerationForTesting);
            Assert.AreEqual((0, 0), (github.TokenRuns, github.Count("user")));
            Assert.AreEqual(epoch, window.AccountEpochForTesting);
            return true;
        }
        finally
        {
            clock.Release();
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);
}
