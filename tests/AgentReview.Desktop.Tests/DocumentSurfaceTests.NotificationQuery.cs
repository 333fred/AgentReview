using System.Net;
using AgentReview.Core.Notifications;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private static TextBox QueryInput(ReviewWindow window) =>
        window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == "Filter notifications");

    /// <summary>Clicks into the query input and replaces what it holds by typing, as a user does.</summary>
    private static async Task TypeQuery(ReviewWindow window, string text)
    {
        var input = QueryInput(window);
        if (!input.IsFocused)
        {
            // A click hit-tests against the last rendered frame, which the first tick may lay out before rendering.
            Pump();
            Pump();
            var point = input.TranslatePoint(new Point(input.Bounds.Width / 2, input.Bounds.Height / 2), window)!.Value;
            Assert.IsTrue(window.InputHitTest(point) is Visual hit && (hit == input || input.IsVisualAncestorOf(hit)),
                "The click should land on the query input.");
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Assert.IsTrue(input.IsFocused);
        }
        window.KeyPress(Key.End, RawInputModifiers.None, default, null);
        for (var i = 0; i < 200 && input.Text is { Length: > 0 }; i++)
            window.KeyPress(Key.Back, RawInputModifiers.None, default, null);
        if (text.Length > 0)
            window.KeyTextInput(text);
        Assert.AreEqual(text, input.Text);
        await IdleAsync(window);
    }

    private static SelectableTextBlock? QueryError(ReviewWindow window) =>
        QueryInput(window).GetVisualAncestors().OfType<StackPanel>().First().GetVisualChildren().OfType<SelectableTextBlock>()
            .SingleOrDefault(text => text.IsEffectivelyVisible && text.Text != NotificationQuery.Help);

    /// <summary>Checks the list's count says how many rows it shows, and that a list too short to scroll realizes each.</summary>
    private static void AssertCountShowsRows(ReviewWindow window)
    {
        var ids = ShownThreadIds(window);
        var counts = ContentTexts(window).Where(text => text.EndsWith(" notification", StringComparison.Ordinal)
            || text.EndsWith(" notifications", StringComparison.Ordinal)).ToArray();
        if (ids.Length == 0)
        {
            Assert.IsEmpty(counts);
            Assert.IsFalse(window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<ItemsControl>()
                .Any(list => list.IsEffectivelyVisible), "No list is shown.");
            return;
        }
        CollectionAssert.AreEqual(new[] { ids.Length == 1 ? "1 notification" : $"{ids.Length} notifications" }, counts);
        var realized = RealizedRows(window).Select(row => row.Item.Row.Thread.Id).ToArray();
        Assert.IsNotEmpty(realized);
        CollectionAssert.AreEqual(ids.Take(realized.Length).ToArray(), realized);
    }

    [TestMethod]
    public Task NotificationsQueryAboveTheListFiltersTheCompleteInbox() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null,
            [
                FakeNotificationsApi.Thread("1", title: "Fix the parser", reason: "review_requested"),
                FakeNotificationsApi.Thread("2", repository: "octo/other", title: "Fix docs", reason: "review_requested"),
                FakeNotificationsApi.Thread("3", "Issue", title: "Fix 😀 Émoji", reason: "mention"),
            ],
            [
                FakeNotificationsApi.Thread("4", title: "Fix later", reason: "review_requested"),
                FakeNotificationsApi.Thread("5", "Release", title: "Release notes", reason: "review_requested"),
                FakeNotificationsApi.Thread("6", "Discussion", "acme/tools", "Fix review_requested", ownerType: "Organization"),
                // Repositories whose names start with the ones queried, which repo: and org: must not match.
                FakeNotificationsApi.Thread("7", repository: "octo/repo-two", title: "Fix elsewhere", reason: "review_requested"),
                FakeNotificationsApi.Thread("8", "Discussion", "acmecorp/x", "Fix elsewhere", ownerType: "Organization"),
            ]);
        var (window, page, _) = OpenNotificationsWindow(api);
        try
        {
            await ShowNotifications(window, page);
            var input = QueryInput(window);
            var title = window.FindControl<SelectableTextBlock>("DiscoveryTitle")!;
            var firstRow = RealizedRows(window)[0];
            var row = window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<ItemsControl>().Single()
                .ContainerFromIndex(0)!;
            double Top(Visual visual) => visual.TranslatePoint(default, window)!.Value.Y;
            Assert.IsGreaterThanOrEqualTo(Top(title) + title.Bounds.Height, Top(input), "The query is beneath the heading.");
            Assert.IsLessThanOrEqualTo(Top(row), Top(input) + input.Bounds.Height, "The query is above the list.");
            Assert.AreEqual("1", firstRow.Item.Row.Thread.Id);
            Assert.Contains(NotificationQuery.Help, ContentTexts(window));

            (string Query, string[] Ids)[] cases =
            [
                ("repo:Octo/Repo reason:review-requested", ["1", "4", "5"]),
                ("reason:review-requested repo:octo/repo   fix", ["1", "4"]),
                ("REVIEW_REQUESTED", ["6"]),
                ("émoji 😀", ["3"]),
                ("org:ACME", ["6"]),
                ("org:octo", []),
                ("is:issue", ["1", "2", "3", "4", "7"]),
                ("is:pr", ["1", "2", "3", "4", "7"]),
                ("is:pull-request", ["1", "2", "3", "4", "7"]),
                ("is:issue-or-pull-request repo:octo/other", ["2"]),
                ("is:release", ["5"]),
                ("is:discussion org:acme", ["6"]),
                ("", ["1", "2", "3", "4", "5", "6", "7", "8"]),
            ];
            foreach (var (query, ids) in cases)
            {
                await TypeQuery(window, query);
                Assert.AreSame(input, QueryInput(window));
                CollectionAssert.AreEqual(ids, ShownThreadIds(window), query);
                AssertCountShowsRows(window);
                Assert.IsNull(QueryError(window), query);
                if (ids.Length == 0)
                    Assert.Contains("No unread notifications match.", ContentTexts(window));
            }
            Assert.DoesNotContain("No unread notifications match.", ContentTexts(window));
            Assert.AreEqual(0, api.Sent.Count(url => !url.StartsWith("https://api.github.com/notifications?", StringComparison.Ordinal)
                && url != "https://api.github.com/user"), "Filtering asks GitHub for nothing.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("author:octocat")]
    [DataRow("is:read")]
    [DataRow("is:unread")]
    [DataRow("is:done")]
    [DataRow("is:saved")]
    [DataRow("label:bug")]
    [DataRow("is:wiki")]
    [DataRow("is:gist")]
    [DataRow("repo:octo")]
    [DataRow("repo:octo/repo/x")]
    [DataRow("repo:")]
    [DataRow("org:")]
    [DataRow("reason:")]
    [DataRow("is:")]
    [DataRow("reason:bogus")]
    [DataRow("reason:participating")]
    [DataRow("-repo:octo/repo")]
    [DataRow("fix repo:octo/repo author:octocat")]
    [DataRow("-wip")]
    [DataRow("-Fix")]
    [DataRow("fix -parser")]
    [DataRow("org:acme/tools")]
    [DataRow("org:acme:tools")]
    [DataRow("repo:octo:x/repo")]
    [DataRow("repo:octo/repo:x")]
    public Task NotificationsUnsupportedQueryIsAnErrorThatSurvivesRefresh(string query) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1", title: "Fix one")]);
        var (window, page, _) = OpenNotificationsWindow(api);
        try
        {
            await ShowNotifications(window, page);
            await TypeQuery(window, query);
            void AssertError()
            {
                var error = QueryError(window);
                Assert.IsNotNull(error, query);
                Assert.IsFalse(string.IsNullOrWhiteSpace(error.Text));
                error.SelectAll();
                Assert.AreEqual(error.Text, error.SelectedText, "The error is selectable text.");
                Assert.IsEmpty(ShownThreadIds(window));
                AssertCountShowsRows(window);
                Assert.DoesNotContain("No unread notifications match.", ContentTexts(window));
                Assert.DoesNotContain("No unread notifications.", ContentTexts(window));
                Assert.AreEqual(query, QueryInput(window).Text);
            }
            AssertError();

            api.Load(null, [FakeNotificationsApi.Thread("1", title: "Fix one"), FakeNotificationsApi.Thread("2", title: "Fix two")]);
            page.Refresh();
            await page.CurrentLoad;
            await IdleAsync(window);
            Assert.AreEqual(DiscoveryState.Populated, page.State);
            AssertError();

            await TypeQuery(window, "repo:octo/repo");
            Assert.IsNull(QueryError(window));
            CollectionAssert.AreEqual(new[] { "1", "2" }, ShownThreadIds(window));
            AssertCountShowsRows(window);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsQuerySurvivesRefreshAndAppliesOnlyToCompleteSnapshots() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1", title: "Alpha"), FakeNotificationsApi.Thread("2", repository: "octo/other", title: "Beta")]);
        var (window, page, _) = OpenNotificationsWindow(api);
        try
        {
            await ShowNotifications(window, page);
            await TypeQuery(window, "repo:octo/repo");
            var input = QueryInput(window);
            input.CaretIndex = 5;
            CollectionAssert.AreEqual(new[] { "1" }, ShownThreadIds(window));

            // Nothing changed, so the same input keeps its text, caret and focus.
            api.User();
            api.On(FakeNotificationsApi.Page(1), () => new HttpResponseMessage(HttpStatusCode.NotModified));
            page.Refresh();
            await page.CurrentLoad;
            await IdleAsync(window);
            Assert.AreSame(input, QueryInput(window));
            Assert.IsTrue(input.IsFocused);
            Assert.AreEqual(("repo:octo/repo", 5), (input.Text, input.CaretIndex));
            CollectionAssert.AreEqual(new[] { "1" }, ShownThreadIds(window));

            // A refresh with new rows waits on its second page while the query changes; only complete rows are filtered.
            var second = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.User();
            api.On(FakeNotificationsApi.Page(1), () => FakeNotificationsApi.Json(
                $"[{FakeNotificationsApi.Thread("1", title: "Alpha")},{FakeNotificationsApi.Thread("4", repository: "octo/other", title: "Gamma")}]",
                "\"r1\"", FakeNotificationsApi.Page(2)));
            api.On(FakeNotificationsApi.Page(2), () => second.Task);
            api.On(FakeNotificationsApi.Page(1), () => new HttpResponseMessage(HttpStatusCode.NotModified));
            var pages = api.Sent.Count(url => url == FakeNotificationsApi.Page(2));
            page.Refresh();
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.Page(2)) == pages + 1, window);
            await TypeQuery(window, "repo:octo/repo a");
            CollectionAssert.AreEqual(new[] { "1" }, ShownThreadIds(window), "Rows of the unfinished load aren't shown.");
            AssertCountShowsRows(window);
            await TypeQuery(window, "repo:octo/repo Delta");
            CollectionAssert.AreEqual(Array.Empty<string>(), ShownThreadIds(window));

            second.SetResult(FakeNotificationsApi.Json($"[{FakeNotificationsApi.Thread("3", title: "Delta")}]", "\"r2\""));
            await page.CurrentLoad;
            await IdleAsync(window);
            Assert.AreEqual("repo:octo/repo Delta", QueryInput(window).Text);
            CollectionAssert.AreEqual(new[] { "3" }, ShownThreadIds(window));
            AssertCountShowsRows(window);

            await TypeQuery(window, "");
            CollectionAssert.AreEqual(new[] { "1", "4", "3" }, ShownThreadIds(window), "Clearing shows the whole latest inbox.");
            AssertCountShowsRows(window);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}
