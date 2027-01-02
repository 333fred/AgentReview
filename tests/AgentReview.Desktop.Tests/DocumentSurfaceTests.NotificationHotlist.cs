using System.Net;
using AgentReview.Core;
using AgentReview.Core.Hotlist;
using AgentReview.Core.Notifications;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private const string Pr42 = "https://api.github.com/repos/else/renamed/pulls/42";
    private const string Pr43 = "https://api.github.com/repos/else/renamed/pulls/43";

    private static string HotlistThread(string id, string title, string subject = Pr42, string updated = "2026-01-01T00:00:00Z",
        bool unread = true, string reason = "subscribed") =>
        FakeNotificationsApi.Thread(id, "PullRequest", "else/renamed", title, 901, subject, reason, updated: updated, unread: unread);

    private static string HotlistConnection(string nodes = "") =>
        """{"pageInfo":{"hasNextPage":false,"endCursor":null,"hasPreviousPage":false,"startCursor":null},"nodes":[""" + nodes + "]}";

    private static string HotlistPr(int number, string reviews = "") =>
        $$"""{"id":"PR_{{number}}","state":"OPEN","title":"t","bodyHTML":"","author":{"login":"author"},"reviews":{{HotlistConnection(reviews)}},"comments":{{HotlistConnection()}},"timelineItems":{{HotlistConnection()}},"reviewThreads":{{HotlistConnection()}}}""";

    /// <summary>A GraphQL answer about pull requests in else/renamed, with the rule team's members a and b.</summary>
    private static HttpResponseMessage HotlistAnswer(string prs, string errors = "") => FakeNotificationsApi.Json(
        """{"data":{"r0":{"databaseId":901,""" + prs + """},"t0":{"team":{"id":"T","members":"""
        + HotlistConnection("""{"login":"a"},{"login":"b"}""") + "}}}" + errors + "}");

    private static readonly string SettledPr = HotlistPr(42, """{"author":{"login":"a"},"state":"APPROVED","bodyHTML":""},{"author":{"login":"b"},"state":"APPROVED","bodyHTML":""}""");

    /// <summary>Queues one load of the page: both feeds list <paramref name="threads"/>, then GraphQL answers.</summary>
    private static void QueueHotlistLoad(FakeNotificationsApi api, Func<Task<HttpResponseMessage>> answer, string[] threads,
        string user = """{"id":1,"login":"octo"}""")
    {
        api.On("https://api.github.com/user", () => FakeNotificationsApi.Json(user));
        api.On("https://api.github.com/user", () => FakeNotificationsApi.Json(user));
        api.On(FakeNotificationsApi.Page(1), () => FakeNotificationsApi.Json($"[{string.Join(',', threads)}]"));
        api.On(FakeNotificationsApi.AllPage(1), () => FakeNotificationsApi.Json($"[{string.Join(',', threads)}]"));
        api.On(FakeNotificationsApi.GraphQL, answer);
    }

    private static void QueueHotlistLoad(FakeNotificationsApi api, string prs, params string[] threads) =>
        QueueHotlistLoad(api, () => Task.FromResult(HotlistAnswer(prs)), threads);

    private static TaskCompletionSource<HttpResponseMessage> HoldHotlistLoad(FakeNotificationsApi api, string[] threads,
        string user = """{"id":1,"login":"octo"}""")
    {
        var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        QueueHotlistLoad(api, () => held.Task, threads, user);
        return held;
    }

    /// <param name="others">How many more rule sets to save, for repositories with no notifications.</param>
    private static HotlistRulesStore HotlistRulesIn(string database, string team = "org/team", int others = 0)
    {
        var rules = new HotlistRulesStore(Path.ChangeExtension(database, ".hotlist-rules.json"));
        rules.Save(HotlistRules.Create([HotlistRuleSet.Create("github.com", 901, "else/renamed", team, [], [], out _)!,
            .. Enumerable.Range(1, others).Select(other => HotlistRuleSet.Create("github.com", 901 + other, $"else/other{other}", team, [], [], out _)!)],
            out _)!);
        return rules;
    }

    private (ReviewWindow Window, DiscoveryDestination Page, WorkspaceRecord Workspace) HotlistWindow(FakeNotificationsApi api,
        string team = "org/team", int otherRuleSets = 0)
    {
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "W", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [workspace]));
        var rules = HotlistRulesIn(database, team, otherRuleSets);
        var window = new ReviewWindow(null, new TargetGitHub().Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time, discovery: [api.Provider(Time, rules: rules)], hotlistRules: rules)
        {
            Width = 1000,
            Height = 900,
            LaunchTargetUri = _ => Task.FromResult(true),
        };
        window.Show();
        return (window, Page(window, "Notifications"), workspace);
    }

    /// <summary>The "Show hotlist" checkbox beside the filter, when the page offers a hotlist.</summary>
    private static CheckBox? HotlistToggle(ReviewWindow window) =>
        window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<CheckBox>()
            .SingleOrDefault(box => AutomationProperties.GetName(box) == "Show hotlist" && box.IsEffectivelyVisible);

    /// <summary>Checks or clears the "Show hotlist" checkbox, switching what the list shows.</summary>
    private static void ShowHotlist(ReviewWindow window, bool shown = true)
    {
        HotlistToggle(window)!.IsChecked = shown;
        Pump();
    }

    /// <summary>The list showing the hotlist, switched to with its checkbox when the inbox is shown.</summary>
    private static Control? ShownHotlist(ReviewWindow window)
    {
        if (HotlistToggle(window) is not { } toggle)
            return null;
        if (toggle.IsChecked != true)
            ShowHotlist(window);
        return window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<Control>()
            .Single(control => control.Classes.Contains("hotlistView"));
    }

    /// <summary>Edits and saves the hotlist rules where the app offers them, in Settings, then returns to the page.</summary>
    private static void SaveHotlistRules(ReviewWindow window, Action<HotlistRulesEditor>? edit = null)
    {
        var settings = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SettingsButton")!;
        settings.IsChecked = true;
        settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.IsTrue(window.FindControl<Grid>("SettingsPage")!.IsVisible);
        var editor = window.HotlistEditorForTesting!;
        edit?.Invoke(editor);
        editor.Save();
        settings.IsChecked = false;
        settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.IsFalse(window.FindControl<Grid>("SettingsPage")!.IsVisible);
    }

    private static string[] HotlistTexts(ReviewWindow window) =>
        ShownHotlist(window) is { } section
            ? [.. section.GetVisualDescendants().OfType<SelectableTextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text ?? "")]
            : [];

    private static int HotlistDots(ReviewWindow window) =>
        ShownHotlist(window)!.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>().Count(dot => dot.IsVisible);

    /// <summary>Whether the hotlist row titled <paramref name="title"/> shows the unread dot.</summary>
    private static bool HotlistRowDot(ReviewWindow window, string title) =>
        ShownHotlist(window)!.GetVisualDescendants().OfType<SelectableTextBlock>().Single(text => text.Text == title)
            .GetVisualAncestors().OfType<Grid>().First(grid => grid.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>().Any())
            .GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>().Single().IsVisible;

    private static void ClickHotlist(ReviewWindow window, string name) =>
        ShownHotlist(window)!.GetVisualDescendants().OfType<Button>().Single(button => AutomationProperties.GetName(button) == name)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task Settle(ReviewWindow window, DiscoveryDestination page)
    {
        await page.CurrentLoad;
        await IdleAsync(window);
    }

    [TestMethod]
    public Task HotlistOpensAndMarksOnlyTheNewestThreadAndRetriesAFailedMark() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        string[] threads =
        [
            HotlistThread("10", "Oldest", updated: "2026-01-01T00:00:00Z"),
            HotlistThread("11", "Newest", updated: "2026-01-02T00:00:00Z"),
            HotlistThread("12", "Hidden", Pr43),
        ];
        QueueHotlistLoad(api, () => Task.FromResult(HotlistAnswer($"\"p42\":{HotlistPr(42)},\"p43\":null",
            ""","errors":[{"type":"FORBIDDEN","message":"no","path":["r0","p43"]}]""")), threads);
        var (window, page, _) = HotlistWindow(api);
        try
        {
            await ShowNotifications(window, page);
            var texts = HotlistTexts(window);
            Assert.Contains("2 pull requests", ContentTexts(window), "The count is of the rows shown, the undecided one too, without saying it needs you.");
            CollectionAssert.IsSubsetOf(new[] { "Newest", "Hidden",
                "Can't tell yet whether this needs you. GitHub didn't allow reading this pull request's activity." }, texts);
            Assert.DoesNotContain("Oldest", texts, "A pull request's threads are one row, shown by its newest.");
            Assert.AreEqual(2, HotlistDots(window), "Unread entries and undecided rows both show the unread dot.");

            api.On(MarkUrl("11"), () => new HttpResponseMessage(HttpStatusCode.BadGateway));
            ClickHotlist(window, "Open Newest");
            await WaitFor(() => TargetViewShown(window) && Marks(api, "11") == 1, window);
            QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)},\"p43\":{HotlistPr(43)}", threads);
            ClickShownDestination(window);
            await Settle(window, page);
            await WaitFor(() => HotlistTexts(window).Contains("Couldn't mark as read. GitHub returned HTTP 502."), window);
            Assert.IsTrue(HotlistRowDot(window, "Newest"), "A failed mark leaves the thread unread, so its row still says so.");
            Assert.IsNotNull(ShownHotlist(window)!.GetVisualDescendants().OfType<Button>()
                .SingleOrDefault(button => AutomationProperties.GetName(button) == "Retry marking Newest as read"));

            api.On(MarkUrl("11"), () => new HttpResponseMessage(HttpStatusCode.ResetContent));
            ClickHotlist(window, "Retry marking Newest as read");
            await WaitFor(() => Marks(api, "11") == 2 && !api.Hotlist.Current.Rows.Single(row => row.Thread.Id == "11").Thread.Unread, window);
            await IdleAsync(window);
            Assert.IsFalse(HotlistRowDot(window, "Newest"), "Only a successful mark shows the row as read.");
            Assert.AreEqual(0, Marks(api, "10"), "Only the newest thread is marked.");
            Assert.AreEqual(0, Marks(api, "12"));
            Assert.Contains("Newest", HotlistTexts(window), "A read pull request stays on the hotlist.");
            Assert.DoesNotContain("Couldn't mark as read. GitHub returned HTTP 502.", HotlistTexts(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(0, "GitHub returned HTTP 502.", DisplayName = "HTTP failure")]
    [DataRow(1, "GitHub returned an unexpected pull request activity response.", DisplayName = "Malformed JSON")]
    [DataRow(2, "GitHub couldn't return pull request activity.", DisplayName = "Error without a path")]
    public Task HotlistThatCantBeRefreshedKeepsTheLastOneWithItsAge(int failure, string message) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        string[] threads = [HotlistThread("11", "Newest")];
        QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", threads);
        var (window, page, _) = HotlistWindow(api);
        try
        {
            await ShowNotifications(window, page);
            Assert.Contains("Newest", HotlistTexts(window));

            QueueHotlistLoad(api, () => Task.FromResult(failure switch
            {
                0 => new HttpResponseMessage(HttpStatusCode.BadGateway),
                1 => FakeNotificationsApi.Json("""{"data":{"r0":"""),
                // GitHub's data is present, but an error it can't attribute could affect any part of it.
                _ => HotlistAnswer($"\"p42\":{HotlistPr(42)}", ""","errors":[{"message":"Something went wrong"}]"""),
            }), threads);
            page.Refresh();
            await Settle(window, page);
            var texts = HotlistTexts(window);
            Assert.Contains($"Couldn't refresh the hotlist; showing results from less than a minute ago. {message}", texts);
            Assert.Contains("Newest", texts);
            Assert.IsNull(DiscoveryFailure(window), "The notifications themselves loaded.");

            QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", threads);
            ClickHotlist(window, "Retry loading the hotlist");
            await Settle(window, page);
            texts = HotlistTexts(window);
            Assert.IsFalse(texts.Any(text => text.StartsWith("Couldn't", StringComparison.Ordinal)));
            Assert.Contains("Newest", texts);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("60", "300", 0, 300, DisplayName = "The all-notifications feed asks to wait longer")]
    [DataRow("300", "60", 0, 300, DisplayName = "The unread feed asks to wait longer")]
    [DataRow("60", "300", 1, 300, DisplayName = "Pull request activity fails after the all-notifications feed loaded")]
    [DataRow("120", null, 2, 120, DisplayName = "The all-notifications feed fails")]
    public Task NotificationsWaitAsLongAsEitherFeedAsks(string unreadPoll, string? allPoll, int failure, int seconds) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        var threads = $"[{HotlistThread("11", "Newest")}]";
        api.User();
        api.User();
        api.On(FakeNotificationsApi.Page(1), () => FakeNotificationsApi.Json(threads, poll: unreadPoll));
        api.On(FakeNotificationsApi.AllPage(1), () => failure == 2
            ? new HttpResponseMessage(HttpStatusCode.BadGateway) : FakeNotificationsApi.Json(threads, poll: allPoll));
        api.On(FakeNotificationsApi.GraphQL, () => failure == 1
            ? new HttpResponseMessage(HttpStatusCode.BadGateway) : HotlistAnswer($"\"p42\":{HotlistPr(42)}"));
        var provider = api.Provider(Time, rules: HotlistRulesIn(SeedCatalog(new WorkspaceCatalog([], []))));
        var now = Time.GetUtcNow();

        var result = await provider.LoadAsync(new DiscoveryContext(0), TestContext.CancellationToken);
        var hotlist = ((NotificationsSnapshot)((DiscoveryResult.Loaded)result).Snapshot).Hotlist!;
        Assert.AreEqual(failure != 0, hotlist.Error is not null, "The load failed where it was meant to, and only there.");
        Assert.AreEqual(now + TimeSpan.FromSeconds(seconds), result.NextPoll);
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsWaitAsLongAsAFailedAllNotificationsPageAsked() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        var threads = $"[{HotlistThread("11", "Newest")}]";
        api.User();
        api.User();
        api.On(FakeNotificationsApi.Page(1), () => FakeNotificationsApi.Json(threads, poll: "60"));
        api.On(FakeNotificationsApi.AllPage(1), () => FakeNotificationsApi.Json(threads, next: FakeNotificationsApi.AllPage(2), poll: "300"));
        api.On(FakeNotificationsApi.AllPage(2), () => new HttpResponseMessage(HttpStatusCode.BadGateway));
        var (window, page, _) = HotlistWindow(api);
        try
        {
            await ShowNotifications(window, page);
            Assert.Contains("Couldn't load the hotlist. GitHub returned HTTP 502.", HotlistTexts(window));
            int Polls() => api.Sent.Count(url => url == FakeNotificationsApi.Page(1));
            Assert.AreEqual(1, Polls());

            // Lets an early poll reach the unread feed, where it's counted.
            api.User();
            Time.Advance(TimeSpan.FromSeconds(299));
            await IdleAsync(window);
            Assert.AreEqual(1, Polls(), "The first all-notifications page asked to wait 300 seconds before its page 2 failed.");
            Time.Advance(TimeSpan.FromSeconds(1));
            await WaitFor(() => Polls() == 2, window);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task HotlistThatKeepsFailingShowsItsResultsGettingOlder() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        string[] threads = [HotlistThread("11", "Newest")];
        QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", threads);
        var (window, page, _) = HotlistWindow(api);
        try
        {
            await ShowNotifications(window, page);
            Button OpenButton() => ShownHotlist(window)!.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == "Open Newest");
            Button? open = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                Time.Advance(TimeSpan.FromMinutes(attempt * 5));
                QueueHotlistLoad(api, () => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)), threads);
                page.Refresh();
                await Settle(window, page);
                open ??= OpenButton();
            }
            // The same failure again leaves the page as it was, but not how old it says its results are.
            await WaitFor(() => HotlistTexts(window).Contains(
                "Couldn't refresh the hotlist; showing results from 5 minutes ago. GitHub returned HTTP 502."), window);
            Assert.AreSame(open, OpenButton(), "The rows aren't rebuilt, so what's focused or selected in them stays.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task HotlistThatCantBeRefreshedAfterARulesSaveDropsTheOldResults() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        string[] threads = [HotlistThread("11", "Change")];
        QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", threads);
        var (window, page, _) = HotlistWindow(api, team: "org/a");
        try
        {
            await ShowNotifications(window, page);
            Assert.Contains("Change", HotlistTexts(window));

            QueueHotlistLoad(api, () => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)), threads);
            SaveHotlistRules(window, editor => editor.Drafts[0].EligibilityTeam = "org/b");
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.GraphQL) == 2, window);
            await Settle(window, page);
            var texts = HotlistTexts(window);
            Assert.Contains("Couldn't load the hotlist. GitHub returned HTTP 502.", texts);
            Assert.DoesNotContain("Change", texts, "It was found under rules that were saved over.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true, DisplayName = "Other account finishes first")]
    [DataRow(false, DisplayName = "Earlier account finishes first")]
    public Task HotlistLoadedForAnEarlierAccountIsNeverShown(bool otherFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", HotlistThread("11", "Mine"));
        var (window, page, _) = HotlistWindow(api);
        try
        {
            await ShowNotifications(window, page);
            var earlier = HoldHotlistLoad(api, [HotlistThread("11", "Mine")]);
            page.Refresh();
            var earlierLoad = page.CurrentLoad;
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.GraphQL) == 2, window);

            // The other account's first load resets the page, which loads once more.
            const string other = """{"id":2,"login":"other"}""";
            var first = HoldHotlistLoad(api, [HotlistThread("21", "Theirs")], other);
            QueueHotlistLoad(api, () => Task.FromResult(HotlistAnswer($"\"p42\":{HotlistPr(42)}")), [HotlistThread("21", "Theirs")], other);
            page.Refresh();
            var firstLoad = page.CurrentLoad;
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.GraphQL) == 3, window);
            Assert.IsFalse(earlierLoad.IsCompleted || firstLoad.IsCompleted, "Both loads are held until released.");
            if (otherFirst)
            {
                first.SetResult(HotlistAnswer($"\"p42\":{HotlistPr(42)}"));
                await firstLoad;
                await WaitFor(() => HotlistTexts(window).Contains("Theirs"), window);
                Assert.IsFalse(earlierLoad.IsCompleted);
                earlier.SetResult(HotlistAnswer($"\"p42\":{HotlistPr(42)}"));
                await earlierLoad;
            }
            else
            {
                earlier.SetResult(HotlistAnswer($"\"p42\":{HotlistPr(42)}"));
                await earlierLoad;
                Assert.IsFalse(firstLoad.IsCompleted);
                first.SetResult(HotlistAnswer($"\"p42\":{HotlistPr(42)}"));
                await firstLoad;
            }
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.GraphQL) == 4, window);
            await Settle(window, page);
            Assert.Contains("Theirs", HotlistTexts(window));
            Assert.DoesNotContain("Mine", HotlistTexts(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true, DisplayName = "Account changes first")]
    [DataRow(false, DisplayName = "Mark settles first")]
    public Task HotlistMarkSettlingAfterTheAccountChangedIsIgnored(bool accountFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        string[] threads = [HotlistThread("11", "Shared")];
        QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", threads);
        var (window, page, _) = HotlistWindow(api);
        try
        {
            await ShowNotifications(window, page);
            api.On(MarkUrl("11"), () => new HttpResponseMessage(HttpStatusCode.BadGateway));
            ClickHotlist(window, "Open Shared");
            await WaitFor(() => TargetViewShown(window) && Marks(api, "11") == 1, window);
            QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", threads);
            ClickShownDestination(window);
            await Settle(window, page);
            await WaitFor(() => HotlistTexts(window).Contains("Couldn't mark as read. GitHub returned HTTP 502."), window);

            // The Retry button starts this same mark; calling it directly lets the test await it.
            var patch = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.On(MarkUrl("11"), () => patch.Task);
            var retry = api.LastProvider.MarkReadAsync(api.Hotlist.Current.Rows.Single().Thread, api.Hotlist);
            await WaitFor(() => Marks(api, "11") == 2, window);

            // The other account's feed is held so the mark can settle before the session learns of the change.
            const string other = """{"id":2,"login":"other"}""";
            var feed = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.On("https://api.github.com/user", () => FakeNotificationsApi.Json(other));
            api.On("https://api.github.com/user", () => FakeNotificationsApi.Json(other));
            api.On(FakeNotificationsApi.Page(1), () => FakeNotificationsApi.Json($"[{string.Join(',', threads)}]"));
            api.On(FakeNotificationsApi.AllPage(1), () => feed.Task);
            api.On(FakeNotificationsApi.GraphQL, () => Task.FromResult(HotlistAnswer($"\"p42\":{HotlistPr(42)}")));
            QueueHotlistLoad(api, () => Task.FromResult(HotlistAnswer($"\"p42\":{HotlistPr(42)}")), threads, other);
            page.Refresh();
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.AllPage(1)) == 3, window);
            Assert.IsFalse(retry.IsCompleted, "The mark is held until released.");
            if (accountFirst)
            {
                feed.SetResult(FakeNotificationsApi.Json($"[{string.Join(',', threads)}]"));
                await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.GraphQL) == 4, window);
                await Settle(window, page);
                Assert.IsFalse(retry.IsCompleted);
                patch.SetResult(new HttpResponseMessage(HttpStatusCode.ResetContent));
                await retry;
            }
            else
            {
                patch.SetResult(new HttpResponseMessage(HttpStatusCode.ResetContent));
                await retry;
                Assert.IsFalse(api.Hotlist.Current.Rows.Single().Thread.Unread, "The mark succeeded for the account it was made for.");
                feed.SetResult(FakeNotificationsApi.Json($"[{string.Join(',', threads)}]"));
                await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.GraphQL) == 4, window);
                await Settle(window, page);
            }

            await IdleAsync(window);
            var row = api.Hotlist.Current.Rows.Single();
            Assert.IsTrue(row.Thread.Unread, "The other account's thread isn't marked by the earlier account's mark.");
            Assert.AreEqual(NotificationMarkState.None, row.Mark);
            Assert.DoesNotContain("Marking as read...", HotlistTexts(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("changed", DisplayName = "Team changed")]
    [DataRow("removed", DisplayName = "All rules removed")]
    [DataRow("unchanged", DisplayName = "Same rules saved")]
    public Task HotlistUnderReplacedRulesIsWithdrawnWhenTheRefreshFails(string save) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", HotlistThread("11", "Change"));
        var (window, page, _) = HotlistWindow(api);
        try
        {
            await ShowNotifications(window, page);
            Assert.Contains("Change", HotlistTexts(window));

            // The inbox itself can't be read, so the load never reaches the hotlist.
            api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":1,"login":"octo"}"""));
            api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":1,"login":"octo"}"""));
            api.On(FakeNotificationsApi.Page(1), () => new HttpResponseMessage(HttpStatusCode.BadGateway));
            var before = page.CurrentLoad;
            SaveHotlistRules(window, editor =>
            {
                if (save == "changed")
                    editor.Drafts[0].EligibilityTeam = "org/b";
                else if (save == "removed")
                    editor.Remove(editor.Drafts[0]);
            });
            Assert.AreNotSame(before, page.CurrentLoad, "Saving refreshes the page.");
            await Settle(window, page);
            Assert.AreEqual(DiscoveryState.Stale, page.State);
            Assert.Contains("GitHub returned HTTP 502.", window.FindControl<SelectableTextBlock>("DiscoveryErrorText")!.Text ?? "");

            string[] buttons = [.. ShownHotlist(window)!.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible)
                .Select(button => AutomationProperties.GetName(button) ?? "")];
            if (save == "unchanged")
            {
                Assert.Contains("Change", HotlistTexts(window), "Results under the same rules stay.");
                Assert.Contains("Open Change", buttons);
                Assert.DoesNotContain(NotificationsProvider.RulesChangedMessage, HotlistTexts(window));
                return true;
            }
            Assert.DoesNotContain("Change", HotlistTexts(window), "Results under other rules aren't offered.");
            Assert.DoesNotContain("Open Change", buttons);
            Assert.DoesNotContain("No pull requests need you.", HotlistTexts(window), "Withdrawn results aren't an empty hotlist.");
            Assert.Contains(NotificationsProvider.RulesChangedMessage, HotlistTexts(window));

            QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", HotlistThread("11", "Change"));
            before = page.CurrentLoad;
            ClickHotlist(window, "Retry loading the hotlist");
            Assert.AreNotSame(before, page.CurrentLoad, "Retry loads the page again.");
            await Settle(window, page);
            Assert.AreEqual(DiscoveryState.Populated, page.State);
            Assert.DoesNotContain(NotificationsProvider.RulesChangedMessage, HotlistTexts(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false, DisplayName = "Original rules' refresh fails")]
    [DataRow(true, DisplayName = "Original rules' refresh loads the same results")]
    public Task HotlistIsShownAgainWhenItsRulesAreSavedBack(bool loads) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        // The inbox is long enough to scroll; its other threads are in a repository the rules don't cover.
        string[] threads = [HotlistThread("11", "Change"), .. Enumerable.Range(100, 40).Select(id => FakeNotificationsApi.Thread($"{id}", title: $"Row {id}"))];
        QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", threads);
        var (window, page, _) = HotlistWindow(api);
        void FailInbox()
        {
            api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":1,"login":"octo"}"""));
            api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":1,"login":"octo"}"""));
            api.On(FakeNotificationsApi.Page(1), () => new HttpResponseMessage(HttpStatusCode.BadGateway));
        }
        string[] Buttons() => [.. ShownHotlist(window)!.GetVisualDescendants().OfType<Button>()
            .Where(button => button.IsEffectivelyVisible).Select(button => AutomationProperties.GetName(button) ?? "")];
        try
        {
            await ShowNotifications(window, page);
            Assert.Contains("Change", HotlistTexts(window));
            ScrollViewer Inbox() => window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<ScrollViewer>()
                .Single(scroller => scroller.Content is ItemsControl);

            FailInbox();
            var before = page.CurrentLoad;
            SaveHotlistRules(window, editor => editor.Drafts[0].EligibilityTeam = "org/b");
            Assert.AreNotSame(before, page.CurrentLoad);
            await Settle(window, page);
            Assert.Contains(NotificationsProvider.RulesChangedMessage, HotlistTexts(window));
            Assert.DoesNotContain("Change", HotlistTexts(window));

            if (loads)
                QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", threads);
            else
                FailInbox();
            before = page.CurrentLoad;
            SaveHotlistRules(window, editor => editor.Drafts[0].EligibilityTeam = "org/team");
            Assert.AreNotSame(before, page.CurrentLoad, "Saving the original rules refreshes the page.");
            await Settle(window, page);

            Assert.AreEqual(loads ? DiscoveryState.Populated : DiscoveryState.Stale, page.State);
            Assert.Contains("Change", HotlistTexts(window), "Results under the rules saved again are offered again.");
            Assert.Contains("Open Change", Buttons());
            Assert.DoesNotContain(NotificationsProvider.RulesChangedMessage, HotlistTexts(window));
            Assert.DoesNotContain("No pull requests need you.", HotlistTexts(window));
            if (!loads)
                return true;

            // With no save since, a refresh finding the same keeps the page as it was.
            ShowHotlist(window, false);
            var content = window.FindControl<ContentControl>("DiscoveryContent")!.Content;
            Inbox().Offset = new(0, 600);
            await IdleAsync(window);
            var offset = Inbox().Offset;
            Assert.AreNotEqual(0, offset.Y);
            // Results found later are the same results.
            Time.Advance(TimeSpan.FromSeconds(1));
            QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", threads);
            before = page.CurrentLoad;
            page.Refresh();
            Assert.AreNotSame(before, page.CurrentLoad);
            await Settle(window, page);
            Assert.AreSame(content, window.FindControl<ContentControl>("DiscoveryContent")!.Content, "The same results keep the page as it was.");
            Assert.AreEqual(offset, Inbox().Offset);
            Assert.Contains("Change", HotlistTexts(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task HotlistLoadedUnderRulesEditedOnDiskAfterASaveIsShown() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", HotlistThread("11", "Change"));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "W", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [workspace]));
        var rules = HotlistRulesIn(database);
        var window = new ReviewWindow(null, new TargetGitHub().Service(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time, discovery: [api.Provider(Time, rules: rules)], hotlistRules: rules)
        {
            Width = 1000,
            Height = 900,
            LaunchTargetUri = _ => Task.FromResult(true),
        };
        window.Show();
        var page = Page(window, "Notifications");
        int GraphQLs() => api.Sent.Count(url => url == FakeNotificationsApi.GraphQL);
        void AssertShown(string because, string title = "New")
        {
            Assert.Contains(title, HotlistTexts(window), because);
            Assert.DoesNotContain("Old", HotlistTexts(window), because);
            Assert.DoesNotContain(NotificationsProvider.RulesChangedMessage, HotlistTexts(window), because);
            string[] buttons = [.. ShownHotlist(window)!.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible)
                .Select(button => AutomationProperties.GetName(button) ?? "")];
            Assert.Contains($"Open {title}", buttons, because);
            Assert.DoesNotContain("Open Old", buttons, because);
        }
        try
        {
            await ShowNotifications(window, page);
            QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", HotlistThread("11", "Change"));
            SaveHotlistRules(window);
            await Settle(window, page);
            AssertShown("Saving the same rules keeps the results.", "Change");

            // This load reads the rules saved in the app, and is still running when they're edited on disk.
            // Its thread is apart from the later loads', so its results can't pass for theirs: a row shows the thread a load
            // found, or the session's latest copy of it.
            var old = HoldHotlistLoad(api, [HotlistThread("12", "Old")]);
            page.Refresh();
            var oldLoad = page.CurrentLoad;
            await WaitFor(() => GraphQLs() == 3, window);
            rules.Save(HotlistRules.Create([HotlistRuleSet.Create("github.com", 901, "else/renamed", "org/team", [],
                [new HotlistTitleEntry("Unrelated", HotlistTitleMatch.Prefix)], out _)!], out _)!);

            for (var refresh = 0; refresh < 2; refresh++)
            {
                QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", HotlistThread("11", "New"));
                page.Refresh();
                await Settle(window, page);
                AssertShown("Loaded under the rules on disk, which no save in the app replaced since.");
            }
            Assert.IsFalse(oldLoad.IsCompleted, "The load under the earlier rules is held until released.");
            Assert.IsFalse(old.Task.IsCompleted);
            old.SetResult(HotlistAnswer($"\"p42\":{HotlistPr(42)}"));
            await oldLoad;
            await IdleAsync(window);
            AssertShown("The superseded load isn't shown.");

            // The hotlist can't be refreshed, so it keeps what it last found under the rules on disk.
            QueueHotlistLoad(api, () => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)), [HotlistThread("11", "New")]);
            page.Refresh();
            await Settle(window, page);
            AssertShown("The results kept are from the rules on disk.");
            Assert.IsTrue(HotlistTexts(window).Any(text => text.StartsWith("Couldn't refresh the hotlist; showing results from", StringComparison.Ordinal)));
            Assert.IsTrue(ShownHotlist(window)!.GetVisualDescendants().OfType<Button>()
                .Any(button => button.IsEffectivelyVisible && AutomationProperties.GetName(button) == "Retry loading the hotlist"));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task HotlistLoadedUnderRulesEditedBackOnDiskAfterASaveIsShown() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", HotlistThread("11", "Change"));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "W", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [workspace]));
        var rules = HotlistRulesIn(database);
        var window = new ReviewWindow(null, new TargetGitHub().Service(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time, discovery: [api.Provider(Time, rules: rules)], hotlistRules: rules)
        {
            Width = 1000,
            Height = 900,
            LaunchTargetUri = _ => Task.FromResult(true),
        };
        window.Show();
        var page = Page(window, "Notifications");
        try
        {
            await ShowNotifications(window, page);
            Assert.Contains("Change", HotlistTexts(window));

            // Other rules are saved in the app, and the page can't load under them.
            api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":1,"login":"octo"}"""));
            api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":1,"login":"octo"}"""));
            api.On(FakeNotificationsApi.Page(1), () => new HttpResponseMessage(HttpStatusCode.BadGateway));
            SaveHotlistRules(window, editor => editor.Drafts[0].EligibilityTeam = "org/b");
            await Settle(window, page);
            Assert.Contains(NotificationsProvider.RulesChangedMessage, HotlistTexts(window));

            // The file is edited back to the first rules, and a refresh finds the same results under them.
            rules.Save(HotlistRules.Create([HotlistRuleSet.Create("github.com", 901, "else/renamed", "org/team", [], [], out _)!], out _)!);
            QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", HotlistThread("11", "Change"));
            var before = page.CurrentLoad;
            page.Refresh();
            Assert.AreNotSame(before, page.CurrentLoad);
            await Settle(window, page);

            Assert.AreEqual(DiscoveryState.Populated, page.State);
            Assert.Contains("Change", HotlistTexts(window), "Loaded under the rules on disk, which no save in the app replaced since.");
            Assert.Contains("Open Change", ShownHotlist(window)!.GetVisualDescendants().OfType<Button>()
                .Where(button => button.IsEffectivelyVisible).Select(button => AutomationProperties.GetName(button) ?? "").ToArray());
            Assert.DoesNotContain(NotificationsProvider.RulesChangedMessage, HotlistTexts(window));
            Assert.DoesNotContain("No pull requests need you.", HotlistTexts(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true, DisplayName = "New rules finish first")]
    [DataRow(false, DisplayName = "Old rules finish first")]
    public Task HotlistLoadedWithRulesSavedOverIsNeverShown(bool newFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        string[] threads = [HotlistThread("11", "Change")];
        var old = HoldHotlistLoad(api, threads);
        var (window, page, _) = HotlistWindow(api, team: "org/a");
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.GraphQL) == 1, window);
            var oldLoad = page.CurrentLoad;

            // Under the saved rules both approvers are on the team, so it's settled.
            var saved = HoldHotlistLoad(api, threads);
            SaveHotlistRules(window, editor => editor.Drafts[0].EligibilityTeam = "org/b");
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.GraphQL) == 2, window);
            var savedLoad = page.CurrentLoad;
            Assert.AreNotSame(oldLoad, savedLoad, "Saving started a load of its own.");
            Assert.IsFalse(oldLoad.IsCompleted || savedLoad.IsCompleted, "Both loads are held until released.");
            if (newFirst)
            {
                saved.SetResult(HotlistAnswer($"\"p42\":{SettledPr}"));
                await savedLoad;
                await WaitFor(() => HotlistTexts(window).Contains("No pull requests need you."), window);
                Assert.IsFalse(oldLoad.IsCompleted);
                old.SetResult(HotlistAnswer($"\"p42\":{HotlistPr(42)}"));
                await oldLoad;
            }
            else
            {
                old.SetResult(HotlistAnswer($"\"p42\":{HotlistPr(42)}"));
                await oldLoad;
                await IdleAsync(window);
                Assert.DoesNotContain("Change", HotlistTexts(window));
                Assert.IsFalse(savedLoad.IsCompleted);
                saved.SetResult(HotlistAnswer($"\"p42\":{SettledPr}"));
                await savedLoad;
            }
            await Settle(window, page);
            await IdleAsync(window);
            Assert.Contains("No pull requests need you.", HotlistTexts(window));
            Assert.DoesNotContain("Change", HotlistTexts(window));
            StringAssert.Contains(api.GraphQLQueries.Last(), "team(slug:\"b\")");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true, DisplayName = "Finishes while away")]
    [DataRow(false, DisplayName = "Finishes after returning")]
    public Task HotlistLoadAbandonedByLeavingIsNeverShown(bool whileAway) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        var abandoned = HoldHotlistLoad(api, [HotlistThread("11", "Abandoned")]);
        var (window, page, workspace) = HotlistWindow(api);
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.GraphQL) == 1, window);
            var abandonedLoad = page.CurrentLoad;
            SelectWorkspace(window, workspace.Id);
            await IdleAsync(window);
            Assert.IsFalse(abandonedLoad.IsCompleted, "The abandoned load is held until released.");

            QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", HotlistThread("12", "Returned"));
            if (whileAway)
            {
                abandoned.SetResult(HotlistAnswer($"\"p42\":{HotlistPr(42)}"));
                await abandonedLoad;
                await ShowNotifications(window, page);
            }
            else
            {
                await ShowNotifications(window, page);
                Assert.IsFalse(abandonedLoad.IsCompleted);
                abandoned.SetResult(HotlistAnswer($"\"p42\":{HotlistPr(42)}"));
                await abandonedLoad;
                await IdleAsync(window);
            }
            Assert.Contains("Returned", HotlistTexts(window));
            Assert.DoesNotContain("Abandoned", HotlistTexts(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task HotlistMarkSettlingWhileAwayIsShownOnReturning() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", HotlistThread("11", "Change"));
        // Only another discovery page replaces the page's content; a workspace just covers it.
        var database = SeedCatalog(new WorkspaceCatalog([], []));
        var rules = HotlistRulesIn(database);
        var window = new ReviewWindow(null, new TargetGitHub().Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time, discovery: [api.Provider(Time, rules: rules), PlaceholderDiscoveryProvider.Insertions],
            hotlistRules: rules)
        {
            Width = 1000,
            Height = 900,
            LaunchTargetUri = _ => Task.FromResult(true),
        };
        window.Show();
        var page = Page(window, "Notifications");
        try
        {
            await ShowNotifications(window, page);
            api.On(MarkUrl("11"), () => new HttpResponseMessage(HttpStatusCode.BadGateway));
            await api.LastProvider.MarkReadAsync(api.Hotlist.Current.Rows.Single().Thread, api.Hotlist);
            await WaitFor(() => HotlistTexts(window).Contains("Couldn't mark as read. GitHub returned HTTP 502."), window);

            // The Retry button starts this same mark; calling it directly lets the test await it.
            var patch = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.On(MarkUrl("11"), () => patch.Task);
            var retry = api.LastProvider.MarkReadAsync(api.Hotlist.Current.Rows.Single().Thread, api.Hotlist);
            await WaitFor(() => HotlistTexts(window).Contains("Marking as read..."), window);
            var content = window.FindControl<ContentControl>("DiscoveryContent")!.Content as Control;

            SelectDestination(window, "Insertions and flows");
            await IdleAsync(window);
            Assert.IsFalse(content!.IsAttachedToVisualTree(), "Another page's content replaced it.");
            Assert.IsFalse(retry.IsCompleted, "The retry is held until released.");
            patch.SetResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            await retry;
            await IdleAsync(window);

            QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", HotlistThread("11", "Change"));
            await ShowNotifications(window, page);
            await Settle(window, page);
            Assert.AreSame(content, window.FindControl<ContentControl>("DiscoveryContent")!.Content, "The same results keep the page as it was.");
            var texts = HotlistTexts(window);
            Assert.Contains("Couldn't mark as read. GitHub returned HTTP 502.", texts);
            Assert.DoesNotContain("Marking as read...", texts);
            Assert.IsTrue(HotlistRowDot(window, "Change"), "A failed mark leaves the thread unread.");
            var buttons = ShownHotlist(window)!.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible).ToArray();
            Assert.IsTrue(buttons.Single(button => AutomationProperties.GetName(button) == "Open Change").IsEnabled);
            Assert.ContainsSingle(buttons.Where(button => AutomationProperties.GetName(button) == "Retry marking Change as read"));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}
