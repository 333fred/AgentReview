using System.Collections.Concurrent;
using System.Net;
using AgentReview.Core;
using AgentReview.Core.Notifications;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";

    /// <summary>Issue 9 of repository 901, which the gh fake knows as <c>else/renamed</c>.</summary>
    private static string IssueThread(string id, string title) => FakeNotificationsApi.Thread(id, "Issue", "else/renamed", title,
        901, "https://api.github.com/repos/else/renamed/issues/9");

    private static string MarkUrl(string id) => $"https://api.github.com/notifications/threads/{id}";

    private int Marks(FakeNotificationsApi api, string? id = null) => api.Sent.Count(url => id is null
        ? url.StartsWith("https://api.github.com/notifications/threads/", StringComparison.Ordinal) : url == MarkUrl(id));

    private (ReviewWindow Window, DiscoveryDestination Page) NotificationTargetsWindow(FakeNotificationsApi api, TargetGitHub github,
        ConcurrentQueue<Uri> launched)
    {
        var window = new ReviewWindow(null, github.Service(), new WorkspaceCatalogStore(SeedCatalog(WorkspaceCatalog.Empty)),
            sessions: Sessions, watchers: Watches.Service, time: Time, discovery: [api.Provider(Time)])
        {
            Width = 1000,
            Height = 700,
            LaunchTargetUri = uri =>
            {
                launched.Enqueue(uri);
                return Task.FromResult(true);
            },
        };
        window.Show();
        return (window, Page(window, "Notifications"));
    }

    private static Button? RowButton(ReviewWindow window, string name) =>
        window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<Button>()
            .SingleOrDefault(button => AutomationProperties.GetName(button) == name);

    private static void ClickRow(ReviewWindow window, string name) =>
        RowButton(window, name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    /// <summary>Clicks the selected destination, which returns from the target it shows to its list.</summary>
    private static void ClickShownDestination(ReviewWindow window)
    {
        var row = window.FindControl<ListBox>("DiscoveryRail")!.GetVisualDescendants().OfType<ListBoxItem>().First(item => item.IsSelected);
        var center = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
        window.MouseDown(center, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(center, MouseButton.Left, RawInputModifiers.None);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task NotificationsOpenTheChosenThreadThenMarkOnlyIt(bool opens) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load("60", [FakeNotificationsApi.Thread("3", title: "Other"), IssueThread("5", "Nine")]);
        var github = new TargetGitHub();
        if (!opens)
            github.Overrides["repositories/901"] = () => throw new CommandException("gh failed");
        var (window, page) = NotificationTargetsWindow(api, github, new());
        try
        {
            await IdleAsync(window);
            await page.CurrentLoad;
            await IdleAsync(window);
            CollectionAssert.AreEqual(new[] { "3", "5" }, ShownThreadIds(window));
            api.On(MarkUrl("5"), () => new HttpResponseMessage(HttpStatusCode.BadGateway));
            // Filtered, the thread is the list's first row rather than its second.
            await TypeQuery(window, "nine");
            CollectionAssert.AreEqual(new[] { "5" }, ShownThreadIds(window));

            ClickRow(window, "Open Nine");
            if (!opens)
            {
                await WaitFor(() => DiscoveryStatusOf(window)?.StartsWith("Couldn't open", StringComparison.Ordinal) == true, window);
                await IdleAsync(window);
                Assert.IsFalse(TargetViewShown(window));
                Assert.AreEqual(0, Marks(api), "A thread whose subject didn't open stays unread.");
                CollectionAssert.AreEqual(new[] { "5" }, ShownThreadIds(window));
                await TypeQuery(window, "");
                CollectionAssert.AreEqual(new[] { "3", "5" }, ShownThreadIds(window));
                Assert.AreEqual(NotificationMarkState.None, RealizedRows(window).Single(row => row.Item.Row.Thread.Id == "5").Item.Row.Mark);
                return true;
            }

            await WaitFor(() => TargetViewShown(window) && Marks(api, "5") == 1, window);
            await IdleAsync(window);
            Assert.IsTrue(TargetViewShown(window), "A failed mark leaves what it opened shown.");
            Assert.AreEqual("#9 Item 9", window.FindControl<TextBlock>("IssueTitle")!.Text);
            Assert.AreEqual(0, Marks(api, "3"));

            // The target covers the page, so it doesn't poll until the window returns to it.
            var sent = api.Sent.Count;
            await AdvanceAsync(window, TimeSpan.FromMinutes(10));
            Assert.AreEqual(sent, api.Sent.Count);

            // Closing Settings over the target goes back to the target, which still covers the page.
            var settings = window.FindControl<ToggleButton>("SettingsButton")!;
            var covered = page.CurrentLoad;
            settings.IsChecked = true;
            settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            settings.IsChecked = false;
            settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.IsTrue(TargetViewShown(window));
            Assert.AreSame(covered, page.CurrentLoad, "Closing Settings over a target doesn't start a load.");
            Assert.AreEqual(sent, api.Sent.Count);
            await AdvanceAsync(window, TimeSpan.FromMinutes(10));
            Assert.AreEqual(sent, api.Sent.Count, "Nor does the page poll under the target.");

            api.Load("60", [FakeNotificationsApi.Thread("3", title: "Other"), IssueThread("5", "Nine")]);
            var loads = api.Sent.Count(url => url == FakeNotificationsApi.Page(1));
            ClickShownDestination(window);
            await WaitFor(() => !TargetViewShown(window) && page.State == DiscoveryState.Populated, window);
            await IdleAsync(window);
            Assert.AreEqual(loads + 1, api.Sent.Count(url => url == FakeNotificationsApi.Page(1)), "Returning loads the page once.");
            Assert.AreEqual("nine", QueryInput(window).Text);
            CollectionAssert.AreEqual(new[] { "5" }, ShownThreadIds(window));
            AssertCountShowsRows(window);
            await TypeQuery(window, "");
            CollectionAssert.AreEqual(new[] { "3", "5" }, ShownThreadIds(window));
            CollectionAssert.AreEqual(new[] { "5" }, ShownThreadIds(window, NotificationMarkState.Failed));
            Assert.IsNotNull(RowButton(window, "Retry marking Nine as read"));
            Assert.IsNull(RowButton(window, "Retry marking Other as read"));
            Assert.AreEqual(1, Marks(api));

            api.Load("60", [FakeNotificationsApi.Thread("3", title: "Other"), IssueThread("5", "Nine")]);
            await AdvanceAsync(window, TimeSpan.FromSeconds(60));
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.Page(1)) == loads + 2, window);
            await page.CurrentLoad;
            Assert.AreEqual(loads + 2, api.Sent.Count(url => url == FakeNotificationsApi.Page(1)), "Polling resumes once returned.");

            // Retrying from the filtered list marks the same thread, which then leaves the list as any read thread does.
            await IdleAsync(window);
            await TypeQuery(window, "nine");
            api.On(MarkUrl("5"), () => new HttpResponseMessage(HttpStatusCode.ResetContent));
            ClickRow(window, "Retry marking Nine as read");
            await WaitFor(() => Marks(api, "5") == 2 && ShownThreadIds(window).Length == 0, window);
            await IdleAsync(window);
            Assert.Contains("No unread notifications match.", ContentTexts(window));
            Assert.AreEqual(0, Marks(api, "3"));
            await TypeQuery(window, "");
            CollectionAssert.AreEqual(new[] { "3" }, ShownThreadIds(window));
            AssertCountShowsRows(window);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsRetryMarksTheSameThreadWithoutOpeningItAgain() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("3", title: "Other"),
            FakeNotificationsApi.Thread("4", "Commit", title: "Change", subject: $"https://api.github.com/repos/octo/repo/commits/{Sha}")]);
        var launched = new ConcurrentQueue<Uri>();
        var (window, page) = NotificationTargetsWindow(api, new TargetGitHub(), launched);
        try
        {
            await IdleAsync(window);
            await page.CurrentLoad;
            await IdleAsync(window);
            api.On(MarkUrl("4"), () => new HttpResponseMessage(HttpStatusCode.BadGateway));

            ClickRow(window, "Open Change");
            await WaitFor(() => RowButton(window, "Retry marking Change as read") is not null, window);
            CollectionAssert.AreEqual(new[] { new Uri($"https://github.com/octo/repo/commit/{Sha}") }, launched.ToArray());
            Assert.AreEqual($"Opened commit in octo/repo in your browser because it can't be shown in the app.", DiscoveryStatusOf(window));
            Assert.AreEqual("Couldn't mark as read. GitHub returned HTTP 502.",
                RealizedRows(window).Single(row => row.Item.Row.Thread.Id == "4").Texts[3]);
            CollectionAssert.AreEquivalent(new[] { ("3", "Pull request/PullRequestIcon", true), ("4", "Commit/RepositoryIcon", false) }, RowMarkers(window),
                "A row whose mark failed shows its error instead of the unread dot.");
            Assert.IsNull(RowButton(window, "Retry marking Other as read"));

            api.On(MarkUrl("4"), () => new HttpResponseMessage(HttpStatusCode.ResetContent));
            ClickRow(window, "Retry marking Change as read");
            Assert.Contains("2 notifications", ContentTexts(window));
            await WaitFor(() => ShownThreadIds(window).SequenceEqual(["3"]), window);
            Assert.HasCount(1, launched, "Retrying only marks the thread read.");
            await IdleAsync(window);
            Assert.Contains("1 notification", ContentTexts(window));
            Assert.AreEqual(2, Marks(api, "4"));
            Assert.AreEqual(2, Marks(api));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsRetryAfterAPermissionFailureUsesTheRenewedSignIn() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.User();
        api.On(FakeNotificationsApi.Page(1), () => new HttpResponseMessage(HttpStatusCode.Forbidden));
        var (window, page) = NotificationTargetsWindow(api, new TargetGitHub(), new());
        try
        {
            await IdleAsync(window);
            await page.CurrentLoad;
            await IdleAsync(window);
            StringAssert.Contains(DiscoveryFailure(window), "The sign-in needs the notifications or repo scope.");
            Assert.AreEqual(1, api.TokenRuns);

            // The user renews the sign-in in gh, then retries.
            api.Load(null, [FakeNotificationsApi.Thread("3", title: "Other")]);
            ClickNamed(window, "DiscoveryRetry");
            await page.CurrentLoad;
            await IdleAsync(window);
            Assert.AreEqual(2, api.TokenRuns);
            Assert.AreEqual("token2", api.Authorized.Last(request => request.Url == FakeNotificationsApi.Page(1)).Token);
            Assert.IsNull(DiscoveryFailure(window));
            CollectionAssert.AreEqual(new[] { "3" }, ShownThreadIds(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsMarkRefusedForPermissionRetriesWithTheReloadedSignIn() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        string[] threads = [FakeNotificationsApi.Thread("3", title: "Other"),
            FakeNotificationsApi.Thread("4", "Commit", title: "Change", subject: $"https://api.github.com/repos/octo/repo/commits/{Sha}")];
        api.Load(null, threads);
        var (window, page) = NotificationTargetsWindow(api, new TargetGitHub(), new());
        try
        {
            await IdleAsync(window);
            await page.CurrentLoad;
            await IdleAsync(window);
            api.On(MarkUrl("4"), () => new HttpResponseMessage(HttpStatusCode.Forbidden));
            ClickRow(window, "Open Change");
            await WaitFor(() => RowButton(window, "Retry marking Change as read") is not null, window);
            Assert.AreEqual(NotificationSession.PermissionMessage,
                RealizedRows(window).Single(row => row.Item.Row.Thread.Id == "4").Texts[3]);

            // The refused sign-in is dropped, so retrying before a reload asks for one instead of sending it again.
            ClickRow(window, "Retry marking Change as read");
            await WaitFor(() => ContentTexts(window).Contains(NotificationsProvider.NoSignInMessage), window);
            Assert.AreEqual(1, Marks(api));

            api.Load(null, threads);
            page.Refresh();
            await page.CurrentLoad;
            await IdleAsync(window);
            Assert.AreEqual(2, api.TokenRuns);

            api.On(MarkUrl("4"), () => new HttpResponseMessage(HttpStatusCode.ResetContent));
            ClickRow(window, "Retry marking Change as read");
            await WaitFor(() => ShownThreadIds(window).SequenceEqual(["3"]), window);
            Assert.AreEqual(2, Marks(api, "4"));
            Assert.AreEqual(2, Marks(api));
            Assert.AreEqual("token2", api.Authorized.Last(request => request.Url == MarkUrl("4")).Token);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsSubjectWithoutALinkOpensItsRepositoryAndStaysUnread() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("6", "Discussion", title: "Talk"),
            FakeNotificationsApi.Thread("7", "Issue", "not a name", "Broken"),
            FakeNotificationsApi.Thread("4", "Commit", title: "Change", subject: $"https://api.github.com/repos/octo/repo/commits/{Sha}")]);
        var launched = new ConcurrentQueue<Uri>();
        var (window, page) = NotificationTargetsWindow(api, new TargetGitHub(), launched);
        try
        {
            await IdleAsync(window);
            await page.CurrentLoad;
            await IdleAsync(window);
            Assert.AreEqual("Open repository", RowButton(window, "Open Talk")!.Content);
            Assert.IsNull(RowButton(window, "Open Broken"), "Nothing safe to open, so it says why instead.");
            var rows = RealizedRows(window);
            Assert.AreEqual("GitHub didn't give a safe link for this notification.",
                rows.Single(row => row.Item.Row.Thread.Id == "7").Texts[3]);
            // Only pull requests and issues found by ID can be added, and each row says why it can't.
            Assert.AreEqual("Without a safe link, it can't be added to a workspace.",
                rows.Single(row => row.Item.Row.Thread.Id == "7").Texts[^1]);
            foreach (var id in new[] { "6", "4" })
                Assert.AreEqual("Only pull requests and issues can be added to a workspace.",
                    rows.Single(row => row.Item.Row.Thread.Id == id).Texts[^1]);
            foreach (var title in new[] { "Talk", "Broken", "Change" })
            {
                Assert.IsNull(RowButton(window, $"Add {title} to a workspace"));
                Assert.IsNull(RowButton(window, $"Create a workspace from {title}"));
            }

            ClickRow(window, "Open Talk");
            await WaitFor(() => !launched.IsEmpty, window);
            await IdleAsync(window);
            CollectionAssert.AreEqual(new[] { new Uri("https://github.com/octo/repo") }, launched.ToArray());
            Assert.AreEqual(0, Marks(api), "The repository isn't what the notification is about.");
            CollectionAssert.AreEqual(new[] { "6", "7", "4" }, ShownThreadIds(window));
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
    public Task NotificationsPollFindingAnotherAccountResetsAndLoadsOnce(bool loads) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load("60", [IssueThread("5", "Nine")]);
        var github = new TargetGitHub();
        var (window, page) = NotificationTargetsWindow(api, github, new());
        try
        {
            await IdleAsync(window);
            await page.CurrentLoad;
            await IdleAsync(window);

            // An open waits on gh while the page, still shown, polls and finds another account.
            var (resolving, resolve) = (new TaskCompletionSource(), new TaskCompletionSource());
            github.Overrides["repositories/901"] = async () =>
            {
                resolving.TrySetResult();
                await resolve.Task;
                return """{"id":901,"full_name":"else/renamed"}""";
            };
            ClickRow(window, "Open Nine");
            await resolving.Task;
            api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":2,"login":"other"}"""));
            api.On(FakeNotificationsApi.Page(1), () => loads
                ? FakeNotificationsApi.Json($"[{FakeNotificationsApi.Thread("8", title: "Found by the poll")}]")
                : new HttpResponseMessage(HttpStatusCode.InternalServerError));
            api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":2,"login":"other"}"""));
            var reloaded = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.On(FakeNotificationsApi.Page(1), () => reloaded.Task);
            var pages = api.Sent.Count(url => url == FakeNotificationsApi.Page(1));
            await AdvanceAsync(window, TimeSpan.FromSeconds(60));
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.Page(1)) == pages + 2, window);
            await IdleAsync(window);

            // What the poll found is for an account the page hadn't shown, so the page starts over rather than show it.
            Assert.IsNull(page.Snapshot);
            Assert.AreEqual(DiscoveryState.Loading, page.State);
            Assert.IsNull(DiscoveryFailure(window));
            Assert.IsEmpty(ShownThreadIds(window));
            resolve.SetResult();
            await IdleAsync(window);
            Assert.IsFalse(TargetViewShown(window), "An open begun for the earlier account doesn't show.");

            reloaded.SetResult(FakeNotificationsApi.Json($"[{FakeNotificationsApi.Thread("9", title: "Other account")}]"));
            await WaitFor(() => page.State == DiscoveryState.Populated, window);
            await IdleAsync(window);
            CollectionAssert.AreEqual(new[] { "9" }, ShownThreadIds(window));
            Assert.AreEqual(pages + 2, api.Sent.Count(url => url == FakeNotificationsApi.Page(1)));
            Assert.AreEqual(0, Marks(api));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}
