using System.Collections.Concurrent;
using System.Net;
using System.Text;
using AgentReview.Core;
using AgentReview.Core.Hotlist;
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
        /// <summary>Each request with the token it was sent with; gh gives each run its own token, token1 first.</summary>
        public ConcurrentQueue<(string Url, string? Token)> Authorized { get; } = new();
        /// <summary>Each GraphQL query sent, in order.</summary>
        public ConcurrentQueue<string> GraphQLQueries { get; } = new();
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

        /// <summary>The session of the last provider made.</summary>
        public NotificationSession Session { get; private set; } = null!;

        /// <summary>The read and unread session of the last provider made with hotlist rules.</summary>
        public NotificationSession Hotlist { get; private set; } = null!;

        public const string GraphQL = "https://api.github.com/graphql";

        public static string AllPage(int page) => $"https://api.github.com/notifications?all=true&per_page=50&page={page}";

        public NotificationsProvider Provider(TimeProvider time, TaskScheduler? preparation = null, HotlistRulesStore? rules = null)
        {
            var client = new GitHubNotificationsClient(new HttpClient(this), time);
            var credentials = new GitHubCredentialSource((_, _, _, _) =>
            {
                return Task.FromResult($"token{Interlocked.Increment(ref _tokenRuns)}");
            });
            Session = new NotificationSession(new NotificationFeed(client), client);
            HotlistSources? hotlist = null;
            if (rules is not null)
            {
                Hotlist = new NotificationSession(new NotificationFeed(client, all: true), client);
                hotlist = new(Hotlist, new GitHubHotlistClient(client), rules.Load);
            }
            return LastProvider = new(credentials, Session, time, preparation, hotlist);
        }

        /// <summary>The last provider made, for awaiting a mark its buttons would start without returning.</summary>
        public NotificationsProvider LastProvider { get; private set; } = null!;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.OriginalString;
            Sent.Enqueue(url);
            Authorized.Enqueue((url, request.Headers.Authorization?.Parameter));
            if (request.Content is { } content)
                GraphQLQueries.Enqueue(System.Text.Json.JsonDocument.Parse(content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult())
                    .RootElement.GetProperty("query").GetString()!);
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

        public static string Thread(string id, string type = "PullRequest", string repository = "octo/repo", string title = "Title",
            long repositoryId = 7, string? subject = null, string reason = "mention", string ownerType = "User",
            string updated = "2026-01-01T00:00:00Z", bool unread = true)
        {
            var url = subject is not null ? $"\"{subject}\""
                : type == "PullRequest" ? $"\"https://api.github.com/repos/{repository}/pulls/{id}\"" : "null";
            return $$$$"""{"id":"{{{{id}}}}","unread":{{{{(unread ? "true" : "false")}}}},"reason":"{{{{reason}}}}","updated_at":"{{{{updated}}}}","subject":{"title":"{{{{title}}}}","url":{{{{url}}}},"type":"{{{{type}}}}"},"repository":{"id":{{{{repositoryId}}}},"full_name":"{{{{repository}}}}","owner":{"type":"{{{{ownerType}}}}"}}}""";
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
            .Where(text => text.IsEffectivelyVisible).Select(text => text.Text ?? "")];

    /// <summary>
    /// Each realized row's thread, the subject type its icon names with the app icon it draws, and whether it shows as unread.
    /// </summary>
    private static (string Id, string Type, bool Unread)[] RowMarkers(ReviewWindow window)
    {
        var list = window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<ItemsControl>().Single();
        string[] icons = ["PullRequestIcon", "IssueIcon", "ChatIcon", "RepositoryIcon"];
        return [.. list.GetRealizedContainers().Where(container => container.IsVisible)
            .Select(container =>
            {
                var icon = container.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single();
                var drawn = icons.Single(key => ReferenceEquals(Avalonia.Application.Current!.FindResource(key), icon.Data));
                return (((NotificationItem)list.ItemFromContainer(container)!).Row.Thread.Id,
                    $"{Avalonia.Automation.AutomationProperties.GetName(icon)}/{drawn}",
                    container.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>().Single().IsVisible);
            })];
    }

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

            var rows = RealizedRows(window);
            CollectionAssert.AreEqual(new[] { "octo/repo", "octo/repo", "octo/other" }, rows.Select(row => row.Texts[1]).ToArray());
            CollectionAssert.AreEqual(new[] { "Fix the parser", "Ideas", "Version 2" }, rows.Select(row => row.Texts[2]).ToArray());
            foreach (var row in rows)
                StringAssert.Matches(row.Texts[0], new System.Text.RegularExpressions.Regex("^mention · .* ago$"));
            Assert.HasCount(3, rows[0].Texts, "A pull request opens in the app, so it needs no reason.");
            Assert.AreEqual("GitHub has no direct link for this Discussion notification.", rows[1].Texts[3]);
            Assert.AreEqual("GitHub has no direct link for this Release notification.", rows[2].Texts[3]);
            CollectionAssert.AreEqual(new[] { ("1", "Pull request/PullRequestIcon", true), ("2", "Discussion/ChatIcon", true), ("3", "Release/RepositoryIcon", true) },
                RowMarkers(window));
            Assert.Contains("3 notifications", ContentTexts(window));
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
            CollectionAssert.AreEqual(new[] { NotificationQuery.Help, "No unread notifications." }, ContentTexts(window));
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
            await TypeQuery(window, "One");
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
            Assert.AreEqual("One", QueryInput(window).Text);
            CollectionAssert.AreEqual(new[] { "1" }, ShownThreadIds(window), "The last complete rows stay filtered.");
            AssertCountShowsRows(window);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsRetryAfterALaterPageFailsWaitsForGitHubsInterval() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.User();
        api.On(FakeNotificationsApi.Page(1), () => FakeNotificationsApi.Json(
            $"[{FakeNotificationsApi.Thread("1")}]", "\"p1\"", FakeNotificationsApi.Page(2), "300"));
        api.On(FakeNotificationsApi.Page(2), () => new HttpResponseMessage(HttpStatusCode.BadGateway));
        var (window, page, _) = OpenNotificationsWindow(api);
        try
        {
            await ShowNotifications(window, page);
            StringAssert.StartsWith(DiscoveryFailure(window), "Couldn't load Notifications. GitHub returned HTTP 502.");
            var sent = api.Sent.Count;

            await AdvanceAsync(window, TimeSpan.FromSeconds(299));
            Assert.AreEqual(sent, api.Sent.Count, "GitHub asked to wait 300 seconds, even though a later page failed.");

            api.Load(null, [FakeNotificationsApi.Thread("2")]);
            await AdvanceAsync(window, TimeSpan.FromSeconds(1));
            await page.CurrentLoad;
            await IdleAsync(window);
            Assert.IsGreaterThan(sent, api.Sent.Count);
            Assert.IsNull(DiscoveryFailure(window));
            CollectionAssert.AreEqual(new[] { "2" }, ShownThreadIds(window));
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
    /// <summary>Runs the rows' preparation only when a test says so, in the order it chooses.</summary>
    private sealed class HeldScheduler : TaskScheduler
    {
        private readonly List<Task> _queued = [];

        public Task[] Queued { get { lock (_queued) return [.. _queued]; } }

        public void Run(Task task)
        {
            lock (_queued)
                _queued.Remove(task);
            TryExecuteTask(task);
        }

        protected override void QueueTask(Task task)
        {
            lock (_queued)
                _queued.Add(task);
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        protected override IEnumerable<Task> GetScheduledTasks() => Queued;
    }

    /// <summary>Each realized row's item with the text its row shows.</summary>
    private static (NotificationItem Item, string[] Texts)[] RealizedRows(ReviewWindow window)
    {
        var list = window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<ItemsControl>().Single();
        return [.. list.GetRealizedContainers().Where(container => container.IsVisible)
            .Select(container => ((NotificationItem)list.ItemFromContainer(container)!,
                container.GetVisualDescendants().OfType<SelectableTextBlock>().Select(text => text.Text ?? "").ToArray()))];
    }

    private static void AssertRowsShowTheirItems(ReviewWindow window)
    {
        var rows = RealizedRows(window);
        Assert.IsNotEmpty(rows);
        foreach (var (item, texts) in rows)
            CollectionAssert.AreEqual(new[] { item.Row.Thread.RepositoryFullName, item.Row.Thread.Title }
                .Concat(item.Status is { } status ? [status] : [])
                .Concat(NotificationsProvider.WorkspaceUnavailableReason(item.Row.Thread) is { } reason ? [reason] : [])
                .Concat(item.Handoff is { } handoff ? [handoff.Text] : []).ToArray(), texts[1..]);
    }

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

    [TestMethod]
    [DataRow(502, "Couldn't mark as read. GitHub returned HTTP 502.")]
    [DataRow(403, NotificationSession.PermissionMessage)]
    [DataRow(205, null)]
    public Task NotificationsMarkSettlingAfterReturningKeepsARefusal(int status, string? error) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1", title: "One"), FakeNotificationsApi.Thread("2", title: "Two")]);
        var provider = api.Provider(Time);
        var (window, page, workspace) = OpenNotificationsWindow(api, provider);
        const string mark1 = "https://api.github.com/notifications/threads/1";
        try
        {
            await ShowNotifications(window, page);
            var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.On(mark1, () => held.Task);
            var mark = provider.MarkReadAsync(ShownThread(window, "1"));
            await WaitFor(() => api.Sent.Contains(mark1), window);

            // The return renews the sign-in and loads before the mark settles.
            SelectWorkspace(window, workspace.Id);
            await IdleAsync(window);
            api.Load(null, [FakeNotificationsApi.Thread("1", title: "One"), FakeNotificationsApi.Thread("2", title: "Two")]);
            await ShowNotifications(window, page);
            Assert.AreEqual(2, api.TokenRuns);
            Assert.IsNull(DiscoveryFailure(window));
            held.SetResult(new HttpResponseMessage((HttpStatusCode)status));
            await mark;

            if (error is null)
            {
                // Whether that success was for this sign-in is unknown, so the row shows as unread until a later load.
                await WaitFor(() => ShownThreadIds(window, NotificationMarkState.Marking).Length == 0, window);
                CollectionAssert.AreEqual(new[] { "1", "2" }, ShownThreadIds(window));
                Assert.IsEmpty(ShownThreadIds(window, NotificationMarkState.Failed));
                return true;
            }
            await WaitFor(() => ContentTexts(window).Contains(error), window);
            CollectionAssert.AreEqual(new[] { "1" }, ShownThreadIds(window, NotificationMarkState.Failed));

            api.On(mark1, () => new HttpResponseMessage(HttpStatusCode.ResetContent));
            await provider.MarkReadAsync(ShownThread(window, "1"));
            await WaitFor(() => ShownThreadIds(window).SequenceEqual(["2"]), window);
            Assert.AreEqual(2, api.Sent.Count(url => url == mark1));
            Assert.AreEqual(2, api.Sent.Count(url => url.StartsWith("https://api.github.com/notifications/threads/", StringComparison.Ordinal)));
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
    public Task NotificationsMarkWithoutASignInShowsAnErrorUntilReloaded(bool sameAccount) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1", title: "One"), FakeNotificationsApi.Thread("2", title: "Two")]);
        var provider = api.Provider(Time);
        var (window, page, _) = OpenNotificationsWindow(api, provider);
        const string mark1 = "https://api.github.com/notifications/threads/1";
        try
        {
            await ShowNotifications(window, page);
            api.On("https://api.github.com/user", () => new HttpResponseMessage(HttpStatusCode.Unauthorized));
            page.Refresh();
            await page.CurrentLoad;
            await IdleAsync(window);
            StringAssert.Contains(DiscoveryFailure(window), "GitHub rejected the sign-in for github.com.");

            await provider.MarkReadAsync(ShownThread(window, "1"));
            await WaitFor(() => ContentTexts(window).Contains(NotificationsProvider.NoSignInMessage), window);
            Assert.AreEqual(1, ContentTexts(window).Count(text => text == NotificationsProvider.NoSignInMessage));
            CollectionAssert.IsSubsetOf(new[] { "One", "Two" }, ContentTexts(window));
            Assert.AreEqual(0, api.Sent.Count(url => url.StartsWith("https://api.github.com/notifications/threads/", StringComparison.Ordinal)));

            if (!sameAccount)
            {
                // The other account resets the page, whose one new load shows that account's list.
                api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":2,"login":"other"}"""));
                api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":2,"login":"other"}"""));
                api.On(FakeNotificationsApi.Page(1), () => FakeNotificationsApi.Json($"[{FakeNotificationsApi.Thread("1", title: "One")},{FakeNotificationsApi.Thread("2", title: "Two")}]"));
            }
            api.Load(null, [FakeNotificationsApi.Thread("1", title: "One"), FakeNotificationsApi.Thread("2", title: "Two")]);
            page.Refresh();
            await page.CurrentLoad;
            await IdleAsync(window);
            if (!sameAccount)
            {
                await WaitFor(() => page.State == DiscoveryState.Populated && !ContentTexts(window).Contains(NotificationsProvider.NoSignInMessage), window);
                Assert.IsNull(DiscoveryFailure(window));
                CollectionAssert.IsSubsetOf(new[] { "One", "Two" }, ContentTexts(window));
                Assert.AreEqual(0, api.Sent.Count(url => url.StartsWith("https://api.github.com/notifications/threads/", StringComparison.Ordinal)));
                return true;
            }
            Assert.Contains(NotificationsProvider.NoSignInMessage, ContentTexts(window), "Reloading doesn't hide the error.");

            api.On(mark1, () => new HttpResponseMessage(HttpStatusCode.ResetContent));
            await provider.MarkReadAsync(ShownThread(window, "1"));
            await WaitFor(() => ContentTexts(window) is var texts && !texts.Contains("One") && texts.Contains("Two"), window);
            Assert.AreEqual(1, api.Sent.Count(url => url.StartsWith("https://api.github.com/notifications/threads/", StringComparison.Ordinal)));
            Assert.AreEqual(1, api.Sent.Count(url => url == mark1));
            Assert.DoesNotContain(NotificationsProvider.NoSignInMessage, ContentTexts(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsMarkKeepsTheListsScrollPositionAndFocus() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [.. Enumerable.Range(1, 40).Select(id => FakeNotificationsApi.Thread($"{id}", title: $"Row {id}"))]);
        var provider = api.Provider(Time);
        var (window, page, _) = OpenNotificationsWindow(api, provider);
        try
        {
            await ShowNotifications(window, page);
            var content = window.FindControl<ContentControl>("DiscoveryContent")!;
            ScrollViewer Scroller() => content.GetVisualDescendants().OfType<ScrollViewer>().Single(scroller => scroller.Content is ItemsControl);
            Scroller().Offset = new(0, 600);
            await IdleAsync(window);
            var offset = Scroller().Offset;
            Assert.AreNotEqual(0, offset.Y);
            var realized = RealizedRows(window);
            var marked = realized[1].Item.Row.Thread.Id;
            var focused = content.GetVisualDescendants().OfType<SelectableTextBlock>().Single(text => text.Text == realized[3].Item.Row.Thread.Title);
            focused.Focus();
            Assert.AreSame(focused, window.FocusManager!.GetFocusedElement());

            var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.On($"https://api.github.com/notifications/threads/{marked}", () => held.Task);
            var mark = provider.MarkReadAsync(ShownThread(window, marked));
            await WaitFor(() => ContentTexts(window).Contains("Marking as read..."), window);
            Assert.AreEqual(offset, Scroller().Offset);
            Assert.AreSame(focused, window.FocusManager!.GetFocusedElement());

            held.SetResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            await mark;
            await WaitFor(() => ContentTexts(window).Contains("Couldn't mark as read. GitHub returned HTTP 502."), window);
            Assert.AreEqual(offset, Scroller().Offset);
            Assert.AreSame(focused, window.FocusManager!.GetFocusedElement());
            AssertRowsShowTheirItems(window);

            // Reloading rows the list was already updated to keeps it, while the page records the new load.
            var list = content.Content;
            Time.Advance(TimeSpan.FromMinutes(2));
            api.User();
            api.On(FakeNotificationsApi.Page(1), () => new HttpResponseMessage(HttpStatusCode.InternalServerError));
            page.Refresh();
            await page.CurrentLoad;
            await IdleAsync(window);
            Assert.AreEqual("Couldn't refresh Notifications; showing results from 2 minutes ago. GitHub returned HTTP 500.",
                DiscoveryFailure(window));
            api.Load("60", [.. Enumerable.Range(1, 40).Select(id => FakeNotificationsApi.Thread($"{id}", title: $"Row {id}"))]);
            page.Refresh();
            await page.CurrentLoad;
            await IdleAsync(window);
            Assert.IsNull(DiscoveryFailure(window));
            Assert.AreEqual(Time.GetUtcNow(), page.LoadedAt);
            Assert.AreSame(list, content.Content);
            Assert.AreEqual(offset, Scroller().Offset);
            Assert.AreSame(focused, window.FocusManager!.GetFocusedElement());
            Assert.Contains("Couldn't mark as read. GitHub returned HTTP 502.", ContentTexts(window));
            var sent = api.Sent.Count;
            api.Load(null, [.. Enumerable.Range(1, 40).Select(id => FakeNotificationsApi.Thread($"{id}", title: $"Row {id}"))]);
            await AdvanceAsync(window, TimeSpan.FromSeconds(59));
            Assert.AreEqual(sent, api.Sent.Count);
            await AdvanceAsync(window, TimeSpan.FromSeconds(1));
            await page.CurrentLoad;
            Assert.IsGreaterThan(sent, api.Sent.Count, "The reused load's poll interval still applies.");

            // Rows scrolled out and back show the item they now hold.
            Scroller().Offset = new(0, Scroller().Extent.Height);
            await IdleAsync(window);
            AssertRowsShowTheirItems(window);
            Assert.Contains("Row 40", ContentTexts(window));
            Scroller().Offset = offset;
            await IdleAsync(window);
            AssertRowsShowTheirItems(window);
            Assert.AreEqual("Couldn't mark as read. GitHub returned HTTP 502.",
                RealizedRows(window).Single(row => row.Item.Row.Thread.Id == marked).Texts[^1]);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task NotificationsReloadDuringAMarkKeepsItOnItsThread(bool orderOnly) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [.. Enumerable.Range(1, 40).Select(id => FakeNotificationsApi.Thread($"{id}", title: $"Row {id}"))]);
        var provider = api.Provider(Time);
        var (window, page, _) = OpenNotificationsWindow(api, provider);
        try
        {
            await ShowNotifications(window, page);
            var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.On("https://api.github.com/notifications/threads/16", () => held.Task);
            var mark = provider.MarkReadAsync(ShownThread(window, "16"));
            await WaitFor(() => ShownThreadIds(window, NotificationMarkState.Marking).SequenceEqual(["16"]), window);

            // Either the same threads in reverse, or one thread above arrives and one below goes.
            var reloaded = orderOnly
                ? Enumerable.Range(1, 40).Reverse().Select(id => $"{id}").ToArray()
                : new[] { 0 }.Concat(Enumerable.Range(1, 40)).Where(id => id != 20).Select(id => $"{id}").ToArray();
            api.Load(null, [.. reloaded.Select(id => FakeNotificationsApi.Thread(id, title: $"Row {id}"))]);
            page.Refresh();
            await page.CurrentLoad;
            await WaitFor(() => ShownThreadIds(window).SequenceEqual(reloaded), window);
            CollectionAssert.AreEqual(new[] { "16" }, ShownThreadIds(window, NotificationMarkState.Marking));
            AssertRowsShowTheirItems(window);

            held.SetResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            await mark;
            await WaitFor(() => ShownThreadIds(window, NotificationMarkState.Failed).Length > 0, window);
            CollectionAssert.AreEqual(new[] { "16" }, ShownThreadIds(window, NotificationMarkState.Failed));
            Assert.IsEmpty(ShownThreadIds(window, NotificationMarkState.Marking));
            CollectionAssert.AreEqual(reloaded, ShownThreadIds(window));
            CollectionAssert.AreEqual(new[] { "https://api.github.com/notifications/threads/16" },
                api.Sent.Where(url => url.StartsWith("https://api.github.com/notifications/threads/", StringComparison.Ordinal)).ToArray());
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    private static string[] ShownThreadIds(ReviewWindow window, NotificationMarkState? mark = null) =>
        [.. window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<ItemsControl>()
            .SelectMany(list => list.Items.OfType<NotificationItem>())
            .Where(item => mark is null || item.Row.Mark == mark).Select(item => item.Row.Thread.Id)];
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task NotificationsRowsPreparedEarlierDontReplaceNewerOnes(bool newerFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1", title: "One"), FakeNotificationsApi.Thread("2", title: "Two")]);
        var preparation = new HeldScheduler();
        var provider = api.Provider(Time, preparation);
        var (window, page, _) = OpenNotificationsWindow(api, provider);
        async Task Prepare(Task task)
        {
            preparation.Run(task);
            await task;
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(20);
                await IdleAsync(window);
            }
        }
        try
        {
            await ShowNotifications(window, page);
            foreach (var task in preparation.Queued)
                await Prepare(task);
            await TypeQuery(window, "One");
            var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.On("https://api.github.com/notifications/threads/1", () => held.Task);

            var mark = provider.MarkReadAsync(ShownThread(window, "1"));
            await WaitFor(() => preparation.Queued.Length == 1, window);
            var marking = preparation.Queued.Single();
            held.SetResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            await mark;
            await WaitFor(() => preparation.Queued.Length == 2, window);
            var failed = preparation.Queued.Single(task => task != marking);

            const string error = "Couldn't mark as read. GitHub returned HTTP 502.";
            if (newerFirst)
            {
                await Prepare(failed);
                Assert.Contains(error, ContentTexts(window));
                await Prepare(marking);
            }
            else
            {
                await Prepare(marking);
                Assert.DoesNotContain("Marking as read...", ContentTexts(window), "Rows prepared before the latest change are dropped.");
                await Prepare(failed);
            }
            Assert.Contains(error, ContentTexts(window));
            Assert.DoesNotContain("Marking as read...", ContentTexts(window));
            CollectionAssert.AreEqual(new[] { "1" }, ShownThreadIds(window), "Rows prepared later are still filtered by the query.");
            AssertCountShowsRows(window);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsFailingAsAnotherAccountDropsTheEarlierRowsAndRetries() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1", title: "One")]);
        var provider = api.Provider(Time);
        var (window, page, _) = OpenNotificationsWindow(api, provider);
        try
        {
            await ShowNotifications(window, page);
            Assert.Contains("One", ContentTexts(window));

            // The failure verified another account, so every page resets and loads once more, as that account.
            api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":2,"login":"other"}"""));
            api.On(FakeNotificationsApi.Page(1), () => new HttpResponseMessage(HttpStatusCode.InternalServerError));
            api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":2,"login":"other"}"""));
            api.On(FakeNotificationsApi.Page(1), () => new HttpResponseMessage(HttpStatusCode.InternalServerError));
            var sent = api.Sent.Count;
            page.Refresh();
            await WaitFor(() => api.Sent.Count == sent + 4 && DiscoveryFailure(window) is not null, window);
            await page.CurrentLoad;
            await IdleAsync(window);
            Assert.AreEqual(sent + 4, api.Sent.Count, "The same account failing again doesn't reset the page again.");
            Assert.IsNull(page.Snapshot);
            Assert.DoesNotContain("One", ContentTexts(window));
            Assert.AreEqual("Couldn't load Notifications. GitHub returned HTTP 500.", DiscoveryFailure(window));

            api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":2,"login":"other"}"""));
            api.On(FakeNotificationsApi.Page(1), () => FakeNotificationsApi.Json($"[{FakeNotificationsApi.Thread("9", title: "Nine")}]"));
            page.Refresh();
            await page.CurrentLoad;
            await IdleAsync(window);
            Assert.IsNull(DiscoveryFailure(window));
            Assert.Contains("Nine", ContentTexts(window));
            Assert.DoesNotContain("One", ContentTexts(window));
            Assert.AreEqual(0, api.Sent.Count(url => url.StartsWith("https://api.github.com/notifications/threads/", StringComparison.Ordinal)));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}