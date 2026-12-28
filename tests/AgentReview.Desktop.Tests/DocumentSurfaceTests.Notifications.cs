using System.Collections.Concurrent;
using System.Net;
using System.Text;
using AgentReview.Core;
using AgentReview.Core.Notifications;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    /// <summary>A fake api.github.com where each URL answers from its own queue.</summary>
    private sealed class FakeNotificationsApi : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, ConcurrentQueue<Func<Task<HttpResponseMessage>>>> _routes = new();
        public ConcurrentQueue<string> Sent { get; } = new();
        public int TokenRuns => Volatile.Read(ref _tokenRuns);
        private int _tokenRuns;

        public static string Page(int page) => $"https://api.github.com/notifications?per_page=50&page={page}";

        public void On(string url, Func<Task<HttpResponseMessage>> respond) => _routes.GetOrAdd(url, _ => new()).Enqueue(respond);

        public void On(string url, Func<HttpResponseMessage> respond) => On(url, () => Task.FromResult(respond()));

        public void User() => On("https://api.github.com/user", () => Json("""{"id":1,"login":"octo"}"""));

        /// <summary>Queues one complete load of <paramref name="pages"/>, each page's threads given as JSON.</summary>
        public void Load(string? poll, params string[][] pages)
        {
            User();
            for (var page = 1; page <= pages.Length; page++)
            {
                var (number, threads) = (page, pages[page - 1]);
                On(Page(number), () => Json($"[{string.Join(',', threads)}]", $"\"p{number}\"",
                    number < pages.Length ? Page(number + 1) : null, number == 1 ? poll : null));
            }
            if (pages.Length > 1)
                On(Page(1), () => new HttpResponseMessage(HttpStatusCode.NotModified));
        }

        public NotificationsProvider Provider(TimeProvider time)
        {
            var client = new GitHubNotificationsClient(new HttpClient(this), time);
            var credentials = new GitHubCredentialSource((_, _, _, _) =>
            {
                Interlocked.Increment(ref _tokenRuns);
                return Task.FromResult("token");
            });
            return new(credentials, new NotificationSession(new NotificationFeed(client), client), time);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.OriginalString;
            Sent.Enqueue(url);
            return _routes.TryGetValue(url, out var queue) && queue.TryDequeue(out var respond)
                ? respond()
                : Task.FromResult(new HttpResponseMessage((HttpStatusCode)599));
        }

        public static HttpResponseMessage Json(string json, string? etag = null, string? next = null, string? poll = null)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            if (etag is not null)
                response.Headers.ETag = new(etag);
            if (next is not null)
                response.Headers.TryAddWithoutValidation("Link", $"<{next}>; rel=\"next\"");
            if (poll is not null)
                response.Headers.TryAddWithoutValidation("X-Poll-Interval", poll);
            return response;
        }

        public static string Thread(string id, string type = "PullRequest", string repository = "octo/repo", string title = "Title")
        {
            var url = type == "PullRequest" ? $"\"https://api.github.com/repos/{repository}/pulls/{id}\"" : "null";
            return $$$"""{"id":"{{{id}}}","reason":"mention","updated_at":"2026-01-01T00:00:00Z","subject":{"title":"{{{title}}}","url":{{{url}}},"type":"{{{type}}}"},"repository":{"id":7,"full_name":"{{{repository}}}"}}""";
        }
    }

    private (ReviewWindow Window, DiscoveryDestination Page, WorkspaceRecord Workspace) OpenNotificationsWindow(FakeNotificationsApi api) =>
        OpenNotificationsWindow(api, api.Provider(Time));

    private (ReviewWindow Window, DiscoveryDestination Page, WorkspaceRecord Workspace) OpenNotificationsWindow(FakeNotificationsApi api,
        NotificationsProvider provider)
    {
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "W", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [workspace]));
        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time, discovery: [provider]) { Width = 1000, Height = 700 };
        window.Show();
        return (window, Page(window, "Notifications"), workspace);
    }

    private static string[] ContentTexts(ReviewWindow window) =>
        [.. window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<SelectableTextBlock>()
            .Select(text => text.Text ?? "")];

    private static async Task ShowNotifications(ReviewWindow window, DiscoveryDestination page)
    {
        await IdleAsync(window);
        SelectDestination(window, "Notifications");
        await page.CurrentLoad;
        await IdleAsync(window);
    }

    [TestMethod]
    public Task NotificationsShowLoadingThenEveryUnreadThreadWithItsRepositoryAndSubject() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.User();
        api.On(FakeNotificationsApi.Page(1), () => held.Task);
        api.On(FakeNotificationsApi.Page(2), () => FakeNotificationsApi.Json(
            $"[{FakeNotificationsApi.Thread("3", "Release", "octo/other", "Version 2")}]", "\"p2\""));
        api.On(FakeNotificationsApi.Page(1), () => new HttpResponseMessage(HttpStatusCode.NotModified));
        var (window, page, _) = OpenNotificationsWindow(api);
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            Assert.AreEqual("Loading...", DiscoveryStatus(window));

            held.SetResult(FakeNotificationsApi.Json($"[{FakeNotificationsApi.Thread("1", title: "Fix the parser")},"
                + $"{FakeNotificationsApi.Thread("2", "Discussion", title: "Ideas")}]", "\"p1\"", FakeNotificationsApi.Page(2)));
            await page.CurrentLoad;
            await IdleAsync(window);

            var texts = ContentTexts(window);
            CollectionAssert.AreEqual(new[] { "Fix the parser", "Ideas", "Version 2" },
                texts.Where((_, index) => index % 2 == 0).ToArray());
            StringAssert.StartsWith(texts[1], "octo/repo · PullRequest · mention · ");
            StringAssert.StartsWith(texts[3], "octo/repo · Discussion · mention · ");
            StringAssert.StartsWith(texts[5], "octo/other · Release · mention · ");
            Assert.IsNull(DiscoveryStatus(window));
            Assert.IsNull(DiscoveryFailure(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsSayWhenNothingIsUnread() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, Array.Empty<string>());
        var (window, page, _) = OpenNotificationsWindow(api);
        try
        {
            await ShowNotifications(window, page);
            CollectionAssert.AreEqual(new[] { "No unread notifications." }, ContentTexts(window));
            Assert.IsNull(DiscoveryFailure(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(401, "", "GitHub rejected the sign-in for github.com.")]
    [DataRow(403, "", "GitHub didn't allow reading notifications. The sign-in needs the notifications or repo scope.")]
    [DataRow(502, "", "GitHub returned HTTP 502.")]
    [DataRow(429, "120", "GitHub asked to wait before more requests. Try again after ")]
    public Task NotificationsFailuresAreEachShownAsTheirOwnError(int status, string retryAfter, string expected) =>
        s_session.Dispatch(async Task<bool> () =>
        {
            var api = new FakeNotificationsApi();
            api.User();
            api.On(FakeNotificationsApi.Page(1), () =>
            {
                var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("") };
                if (retryAfter.Length > 0)
                    response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
                return response;
            });
            var (window, page, _) = OpenNotificationsWindow(api);
            try
            {
                await ShowNotifications(window, page);
                StringAssert.StartsWith(DiscoveryFailure(window), $"Couldn't load Notifications. {expected}");
                Assert.IsNull(DiscoveryStatus(window));
                Assert.IsEmpty(ContentTexts(window));
                return true;
            }
            finally
            {
                await CloseAsync(window);
            }
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsKeepTheLastCompleteListWhenALaterPageFails() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1", title: "One")], [FakeNotificationsApi.Thread("2", title: "Two")]);
        var (window, page, _) = OpenNotificationsWindow(api);
        try
        {
            await ShowNotifications(window, page);
            var shown = window.FindControl<ContentControl>("DiscoveryContent")!.Content;

            api.User();
            api.On(FakeNotificationsApi.Page(1), () => FakeNotificationsApi.Json(
                $"[{FakeNotificationsApi.Thread("4", title: "New")}]", "\"q1\"", FakeNotificationsApi.Page(2)));
            api.On(FakeNotificationsApi.Page(2), () => new HttpResponseMessage(HttpStatusCode.InternalServerError));
            Time.Advance(TimeSpan.FromMinutes(1));
            page.Refresh();
            await page.CurrentLoad;
            await IdleAsync(window);

            Assert.AreSame(shown, window.FindControl<ContentControl>("DiscoveryContent")!.Content);
            Assert.AreEqual("Couldn't refresh Notifications; showing results from 1 minute ago. GitHub returned HTTP 500.",
                DiscoveryFailure(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsReloadThatChangesNothingKeepsTheListItHas() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1")]);
        var (window, page, _) = OpenNotificationsWindow(api);
        try
        {
            await ShowNotifications(window, page);
            var shown = window.FindControl<ContentControl>("DiscoveryContent")!.Content;

            api.User();
            api.On(FakeNotificationsApi.Page(1), () => new HttpResponseMessage(HttpStatusCode.NotModified));
            page.Refresh();
            await page.CurrentLoad;
            await IdleAsync(window);

            Assert.AreSame(shown, window.FindControl<ContentControl>("DiscoveryContent")!.Content);
            Assert.AreEqual(2, api.Sent.Count(url => url == FakeNotificationsApi.Page(1)));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsPollAtGitHubsIntervalWithOneSignInPerVisit() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load("120", [FakeNotificationsApi.Thread("1")]);
        var (window, page, workspace) = OpenNotificationsWindow(api);
        try
        {
            await ShowNotifications(window, page);
            var sent = api.Sent.Count;

            await AdvanceAsync(window, TimeSpan.FromSeconds(119));
            Assert.AreEqual(sent, api.Sent.Count);
            api.Load("120", [FakeNotificationsApi.Thread("1")]);
            await AdvanceAsync(window, TimeSpan.FromSeconds(1));
            await page.CurrentLoad;
            Assert.AreEqual(sent + 2, api.Sent.Count);
            Assert.AreEqual(1, api.TokenRuns, "Polling uses the visit's sign-in.");

            SelectWorkspace(window, workspace.Id);
            await IdleAsync(window);
            api.On("https://api.github.com/user", () => new HttpResponseMessage(HttpStatusCode.Unauthorized));
            await ShowNotifications(window, page);
            Assert.AreEqual(2, api.TokenRuns, "Each visit gets the sign-in gh uses now.");
            StringAssert.Contains(DiscoveryFailure(window), "GitHub rejected the sign-in for github.com.");

            sent = api.Sent.Count;
            await AdvanceAsync(window, TimeSpan.FromDays(1));
            Assert.AreEqual(sent, api.Sent.Count, "A rejected sign-in stops polling.");

            api.Load(null, [FakeNotificationsApi.Thread("1")]);
            page.Refresh();
            await page.CurrentLoad;
            Assert.AreEqual(3, api.TokenRuns, "Retrying after a rejected sign-in asks gh again.");
            Assert.IsNull(DiscoveryFailure(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsListOfTenThousandOnlyRealizesTheRowsInView() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [.. Enumerable.Range(0, NotificationFeed.MaxPages).Select(page =>
            Enumerable.Range(page * 50, 50).Select(id => FakeNotificationsApi.Thread($"{id + 1}")).ToArray())]);
        var (window, page, _) = OpenNotificationsWindow(api);
        try
        {
            await ShowNotifications(window, page);
            var list = window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<ItemsControl>().Single();

            Assert.AreEqual(10_000, list.ItemCount);
            Assert.IsLessThan(100, list.GetRealizedContainers().Count());
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    private static NotificationThread ShownThread(ReviewWindow window, string id) =>
        window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<ItemsControl>().Single()
            .Items.OfType<NotificationItem>().Single(item => item.Row.Thread.Id == id).Row.Thread;

    [TestMethod]
    public Task NotificationsRowShowsItsMarkAsItHappensWithoutALoad() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1", title: "One"), FakeNotificationsApi.Thread("2", title: "Two")]);
        var provider = api.Provider(Time);
        var (window, page, _) = OpenNotificationsWindow(api, provider);
        try
        {
            await ShowNotifications(window, page);
            var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.On("https://api.github.com/notifications/threads/1", () => held.Task);
            var loads = api.Sent.Count(url => url == FakeNotificationsApi.Page(1));

            var mark = provider.MarkReadAsync(ShownThread(window, "1"));
            await WaitFor(() => ContentTexts(window).Contains("Marking as read..."), window);
            held.SetResult(new HttpResponseMessage(HttpStatusCode.ResetContent));
            await mark;
            await WaitFor(() => ContentTexts(window) is var texts && !texts.Contains("One") && texts.Contains("Two"), window);
            Assert.AreEqual(loads, api.Sent.Count(url => url == FakeNotificationsApi.Page(1)), "No load was needed.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task NotificationsMarkSettlesAfterLeavingThePage(bool succeeds) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1", title: "One"), FakeNotificationsApi.Thread("2", title: "Two")]);
        var provider = api.Provider(Time);
        var (window, page, workspace) = OpenNotificationsWindow(api, provider);
        try
        {
            await ShowNotifications(window, page);
            var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.On("https://api.github.com/notifications/threads/1", () => held.Task);
            var mark = provider.MarkReadAsync(ShownThread(window, "1"));
            await WaitFor(() => api.Sent.Contains("https://api.github.com/notifications/threads/1"), window);

            SelectWorkspace(window, workspace.Id);
            await IdleAsync(window);
            held.SetResult(new HttpResponseMessage(succeeds ? HttpStatusCode.ResetContent : HttpStatusCode.BadGateway));
            await mark;

            // The return's load is held, so what's shown is what the mark settled to.
            api.User();
            var page1 = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.On(FakeNotificationsApi.Page(1), () => page1.Task);
            SelectDestination(window, "Notifications");
            await WaitFor(() => ContentTexts(window) is var texts && texts.Contains("Two") && (succeeds
                ? !texts.Contains("One")
                : texts.Contains("One") && texts.Contains("Couldn't mark as read. GitHub returned HTTP 502.")), window);
            page1.SetResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            await page.CurrentLoad;
            await IdleAsync(window);
            Assert.AreEqual(succeeds, !ContentTexts(window).Contains("One"));
            Assert.AreEqual(1, api.Sent.Count(url => url == "https://api.github.com/notifications/threads/1"));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}