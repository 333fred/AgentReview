using System.Net;
using System.Reflection;
using AgentReview.Core;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private static string PullThread(string id, long repositoryId, string repository, int number, string title) =>
        FakeNotificationsApi.Thread(id, "PullRequest", repository, title, repositoryId,
            $"https://api.github.com/repos/{repository}/pulls/{number}");

    private (ReviewWindow Window, DiscoveryDestination Page) NotificationHandoffWindow(string database, FakeNotificationsApi api,
        TargetLookups lookups)
    {
        var window = HandoffWindow(database, lookups, notifications: api.Provider(Time));
        window.Width = 1000;
        window.Height = 700;
        window.Show();
        return (window, Page(window, "Notifications"));
    }

    /// <summary>
    /// Opens the row's menu with its button and chooses <paramref name="workspace"/> from what the open menu shows.
    /// </summary>
    private static async Task<string[]> AddFromRowAsync(ReviewWindow window, string title, string? workspace)
    {
        Button? add = null;
        var center = default(Point);
        // A row just laid out can be hit-tested as the list behind it until it renders, which would swallow the click.
        await WaitFor(() =>
        {
            add = RowButton(window, $"Add {title} to a workspace");
            if (add?.TranslatePoint(new Point(add.Bounds.Width / 2, add.Bounds.Height / 2), window) is not { } point)
                return false;
            center = point;
            return window.InputHitTest(center) is Visual hit && (hit == add || add.IsVisualAncestorOf(hit));
        }, window);
        Assert.IsTrue(add!.IsEnabled);
        // A real click, so the menu opens as it does for someone using the app.
        window.MouseDown(center, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(center, MouseButton.Left, RawInputModifiers.None);
        await IdleAsync(window);
        var presenter = window.GetVisualDescendants().OfType<MenuFlyoutPresenter>().Single();
        var choices = presenter.GetRealizedContainers().OfType<MenuItem>().Where(choice => choice.IsEffectivelyVisible).ToArray();
        var shown = choices.Select(choice => $"{(choice.Header as TextBlock)?.Text ?? choice.Header}{(choice.IsEnabled ? "" : " (disabled)")}")
            .ToArray();
        if (workspace is not null)
            choices.Single(choice => AutomationProperties.GetName(choice) == $"Add to {workspace}")
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        presenter.Close();
        await IdleAsync(window);
        Assert.IsEmpty(window.GetVisualDescendants().OfType<MenuFlyoutPresenter>(), "The menu closes.");
        return shown;
    }

    private static NotificationHandoff? HandoffOf(ReviewWindow window, string thread)
    {
        var (item, texts) = RealizedRows(window).Single(row => row.Item.Row.Thread.Id == thread);
        if (item.Handoff is { } handoff)
            Assert.AreEqual(handoff.Text, texts[^1], "The row shows its own handoff.");
        return item.Handoff;
    }

    // The list can be between renders while a handoff settles, so a row that isn't realized yet isn't settled yet.
    private static bool Settled(ReviewWindow window, string thread) =>
        Rendered(window, thread) && HandoffOf(window, thread) is { Pending: false };

    // Rows change in a background preparation the dispatcher doesn't wait for, so a row's state is only on screen once
    // its realized row shows it.
    private static bool ShownPending(ReviewWindow window, string thread) =>
        Rendered(window, thread) && HandoffOf(window, thread) is { Pending: true };

    private static bool Rendered(ReviewWindow window, string thread) =>
        window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<ItemsControl>().Count() == 1
        && RealizedRows(window).Count(row => row.Item.Row.Thread.Id == thread) == 1;

    [TestMethod]
    public Task NotificationsAddTheirPullRequestToTheChosenWorkspaceWithoutMarkingIt() => s_session.Dispatch(async Task<bool> () =>
    {
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main_work", []);
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [main, dest]));
        var lookups = new TargetLookups();
        lookups.Answer("repositories/113", """{"id":113,"full_name":"org/dest"}""");
        lookups.Answer("repos/org/dest/issues/7", ItemJson("org/dest", 7, "Fix", pullRequest: true));
        var api = new FakeNotificationsApi();
        api.Load(null, [PullThread("1", 113, "org/dest", 7, "Fix")]);
        var (window, page) = NotificationHandoffWindow(database, api, lookups);
        try
        {
            await ShowNotifications(window, page);
            var held = lookups.Hold("repositories/113");
            CollectionAssert.AreEqual(new[] { "Main_work", "Dest" }, await AddFromRowAsync(window, "Fix", "Dest"));
            await WaitForSignal(held.Waiting.Task);
            await WaitFor(() => ShownPending(window, "1"), window);
            Assert.AreEqual(new NotificationHandoff("Adding to Dest...", Pending: true, Failed: false), HandoffOf(window, "1"));
            Assert.IsFalse(RowButton(window, "Add Fix to a workspace")!.IsEnabled, "A pending handoff isn't started again.");
            Assert.IsFalse(RowButton(window, "Create a workspace from Fix")!.IsEnabled);

            held.Release.SetResult();
            await WaitFor(() => Settled(window, "1"), window);
            await IdleAsync(window);
            Assert.AreEqual(new NotificationHandoff("Added pull request org/dest#7 to Dest.", Pending: false, Failed: false),
                HandoffOf(window, "1"));
            var saved = Saved(database);
            var repository = saved.Repositories.Single();
            Assert.AreEqual(113L, repository.GitHubId);
            CollectionAssert.AreEqual(new (WorkspaceItemKind, Guid?, int?)[]
                { (WorkspaceItemKind.Repository, repository.Id, null), (WorkspaceItemKind.PullRequest, repository.Id, 7) },
                Items(saved, dest.Id));
            Assert.IsEmpty(Items(saved, main.Id));
            Assert.AreEqual("Notifications", ShownDestination(window));
            Assert.AreEqual(0, Marks(api), "Adding isn't reading it.");
            CollectionAssert.AreEqual(new[] { "1" }, ShownThreadIds(window));
            AssertRowsShowTheirItems(window);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationsCreateAWorkspaceFromTheirIssueWithoutMarkingIt() => s_session.Dispatch(async Task<bool> () =>
    {
        var database = SeedCatalog(WorkspaceCatalog.Empty);
        var lookups = new TargetLookups();
        lookups.Answer("repos/org/dest/issues/3", ItemJson("org/dest", 3, "Crash"));
        var api = new FakeNotificationsApi();
        string[] threads = [FakeNotificationsApi.Thread("2", "Issue", "org/dest", "Crash", 113,
            "https://api.github.com/repos/org/dest/issues/3")];
        api.Load(null, threads);
        var (window, page) = NotificationHandoffWindow(database, api, lookups);
        try
        {
            await ShowNotifications(window, page);
            CollectionAssert.AreEqual(new[] { "No workspaces yet (disabled)" }, await AddFromRowAsync(window, "Crash", null));

            ClickRow(window, "Create a workspace from Crash");
            await WaitFor(() => Saved(database).Workspaces.Any(), window);
            await IdleAsync(window);
            var saved = Saved(database);
            var created = saved.Workspaces.Single();
            var repository = saved.Repositories.Single();
            Assert.AreEqual(113L, repository.GitHubId);
            CollectionAssert.AreEqual(new (WorkspaceItemKind, Guid?, int?)[]
                { (WorkspaceItemKind.Repository, repository.Id, null), (WorkspaceItemKind.Issue, repository.Id, 3) },
                Items(saved, created.Id));
            Assert.AreEqual(created.Name, ShownWorkspace(window), "Nothing else was chosen meanwhile, so it's shown.");
            var status = window.FindControl<TextBlock>("Status")!.Text;

            api.Load(null, threads);
            await ShowNotifications(window, page);
            Assert.AreEqual(new NotificationHandoff("Created Crash.", Pending: false, Failed: false), HandoffOf(window, "2"));
            CollectionAssert.AreEqual(new[] { created.Name }, await AddFromRowAsync(window, "Crash", null),
                "Opening the menu again lists the workspaces there are now.");
            Assert.AreEqual(0, Marks(api), "Creating isn't reading it.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    /// <summary>
    /// Clicks through the headless window's own input entry, as a platform window delivers it. The public helpers run the
    /// dispatcher around each event, so two of their clicks can't arrive before the first one's row update.
    /// </summary>
    private static void RawClick(ReviewWindow window, Control control)
    {
        var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        var headless = typeof(HeadlessWindowExtensions).Assembly.GetType("Avalonia.Headless.IHeadlessWindow")
            ?? throw new MissingMemberException("Avalonia.Headless.IHeadlessWindow wasn't found.");
        var impl = typeof(TopLevel).GetProperty("PlatformImpl", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?.GetValue(window) ?? throw new MissingMemberException("The window has no platform implementation.");
        Assert.IsInstanceOfType(impl, headless);
        MethodInfo RawInput(string name) => headless.GetMethod(name, [typeof(Point), typeof(MouseButton), typeof(RawInputModifiers)])
            ?? throw new MissingMethodException(headless.FullName, name);
        RawInput("MouseDown").Invoke(impl, [center, MouseButton.Left, RawInputModifiers.None]);
        RawInput("MouseUp").Invoke(impl, [center, MouseButton.Left, RawInputModifiers.None]);
    }

    [TestMethod]
    public Task NotificationCreateClickedTwiceBeforeItsRowUpdatesCreatesOneWorkspace() => s_session.Dispatch(async Task<bool> () =>
    {
        var database = SeedCatalog(WorkspaceCatalog.Empty);
        var lookups = new TargetLookups();
        lookups.Answer("repos/org/dest/issues/3", ItemJson("org/dest", 3, "Crash"));
        var api = new FakeNotificationsApi();
        string[] threads = [FakeNotificationsApi.Thread("2", "Issue", "org/dest", "Crash", 113,
            "https://api.github.com/repos/org/dest/issues/3")];
        api.Load(null, threads);
        var (window, page) = NotificationHandoffWindow(database, api, lookups);
        try
        {
            await ShowNotifications(window, page);
            var first = lookups.Hold("repos/org/dest/issues/3");
            var second = lookups.Hold("repos/org/dest/issues/3");
            // Raw input skips the jobs and render tick the public helpers run, so settle layout and commit the
            // hit-test scene first, the same way those helpers do.
            for (var i = 0; i < 10; i++)
            {
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                if (!Dispatcher.UIThread.HasJobsWithPriority(DispatcherPriority.SystemIdle))
                    break;
            }
            var create = RowButton(window, "Create a workspace from Crash")!;
            var center = create.TranslatePoint(new Point(create.Bounds.Width / 2, create.Bounds.Height / 2), window)!.Value;
            var hit = window.InputHitTest(center) as Visual;
            Assert.IsTrue(hit is not null && (ReferenceEquals(hit, create) || create.IsVisualAncestorOf(hit)),
                $"The raw clicks would land on {hit?.GetType().Name ?? "nothing"}, not the create button.");
            // Nothing runs between the two clicks, so the second lands before the row is rebuilt.
            RawClick(window, create);
            RawClick(window, create);
            await WaitForSignal(first.Waiting.Task);
            await IdleAsync(window);
            Assert.IsFalse(second.Waiting.Task.IsCompleted, "The second click doesn't start another create.");

            first.Release.SetResult();
            second.Release.SetResult();
            await WaitFor(() => Saved(database).Workspaces.Any(), window);
            await WaitForSignal(window.CatalogEditsForTesting);
            await IdleAsync(window);
            Assert.IsFalse(second.Waiting.Task.IsCompleted);
            var saved = Saved(database);
            var created = saved.Workspaces.Single();
            Assert.AreEqual(113L, saved.Repositories.Single().GitHubId);
            Assert.AreEqual(created.Name, ShownWorkspace(window));
            Assert.AreEqual(0, Marks(api));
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
    public Task NotificationsWithTheSameNumberInDifferentRepositoriesAddSeparately(bool firstFinishesFirst) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [dest]));
        var lookups = new TargetLookups();
        lookups.Answer("repositories/113", """{"id":113,"full_name":"org/dest"}""");
        lookups.Answer("repositories/111", """{"id":111,"full_name":"org/other"}""");
        lookups.Answer("repos/org/dest/issues/7", ItemJson("org/dest", 7, "Fix A", pullRequest: true));
        lookups.Answer("repos/org/other/issues/7", ItemJson("org/other", 7, "Fix B", pullRequest: true));
        var api = new FakeNotificationsApi();
        // Repository 111 is org/other now; the notification still names it as it was.
        api.Load(null, [PullThread("1", 113, "org/dest", 7, "Fix A"), PullThread("2", 111, "old/other", 7, "Fix B")]);
        var (window, page) = NotificationHandoffWindow(database, api, lookups);
        try
        {
            await ShowNotifications(window, page);
            var first = lookups.Hold("repositories/113");
            var second = lookups.Hold("repositories/111");
            await AddFromRowAsync(window, "Fix A", "Dest");
            await WaitForSignal(first.Waiting.Task);
            // The first row grows to show it's pending, so the second click waits until that's laid out.
            await WaitFor(() => ShownPending(window, "1"), window);
            await IdleAsync(window);
            await AddFromRowAsync(window, "Fix B", "Dest");
            await WaitForSignal(second.Waiting.Task);
            await WaitFor(() => ShownPending(window, "2"), window);
            Assert.IsTrue(HandoffOf(window, "1")!.Pending);
            Assert.IsTrue(HandoffOf(window, "2")!.Pending);

            var (earlier, later) = firstFinishesFirst ? (first, second) : (second, first);
            var (earlierThread, laterThread) = firstFinishesFirst ? ("1", "2") : ("2", "1");
            earlier.Release.SetResult();
            await WaitFor(() => Settled(window, earlierThread), window);
            Assert.IsTrue(HandoffOf(window, laterThread)!.Pending, "The other row's handoff is still its own.");
            later.Release.SetResult();
            await WaitFor(() => Settled(window, laterThread), window);
            await WaitForSignal(window.CatalogEditsForTesting);
            await IdleAsync(window);

            Assert.AreEqual("Added pull request org/dest#7 to Dest.", HandoffOf(window, "1")!.Text);
            Assert.AreEqual("Added pull request org/other#7 to Dest.", HandoffOf(window, "2")!.Text);
            var saved = Saved(database);
            var destRepository = saved.FindRepositoryByIdentity(113)!;
            var otherRepository = saved.FindRepositoryByIdentity(111)!;
            CollectionAssert.AreEquivalent(new (WorkspaceItemKind, Guid?, int?)[]
            {
                (WorkspaceItemKind.Repository, destRepository.Id, null), (WorkspaceItemKind.PullRequest, destRepository.Id, 7),
                (WorkspaceItemKind.Repository, otherRepository.Id, null), (WorkspaceItemKind.PullRequest, otherRepository.Id, 7),
            }, Items(saved, dest.Id));
            Assert.AreEqual(0, Marks(api));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationAlreadyInTheWorkspaceUnderItsOldNameIsNotAddedAgain() => s_session.Dispatch(async Task<bool> () =>
    {
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "org", "other", GitHubId: 111));
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest",
            [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 7)]);
        var database = SeedCatalog(catalog.AddWorkspace(dest));
        var before = Snapshot(Saved(database));
        var lookups = new TargetLookups();
        lookups.Answer("repos/org/other/issues/7", ItemJson("org/other", 7, "Fix", pullRequest: true));
        var api = new FakeNotificationsApi();
        api.Load(null, [PullThread("2", 111, "old/other", 7, "Fix")]);
        var (window, page) = NotificationHandoffWindow(database, api, lookups);
        try
        {
            await ShowNotifications(window, page);
            await AddFromRowAsync(window, "Fix", "Dest");
            await WaitFor(() => Settled(window, "2"), window);
            await WaitForSignal(window.CatalogEditsForTesting);
            await IdleAsync(window);

            Assert.AreEqual(new NotificationHandoff("Pull request org/other#7 is already in Dest.", Pending: false, Failed: false),
                HandoffOf(window, "2"));
            Assert.AreEqual(before, Snapshot(Saved(database)));
            Assert.AreEqual(before, Snapshot(window.CatalogForTesting));
            Assert.AreEqual(0, Marks(api));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("lookup")]
    [DataRow("sign-in")]
    [DataRow("removed")]
    [DataRow("add save")]
    [DataRow("create save")]
    public Task NotificationHandoffThatFailsWhilePendingSaysSoOnItsRow(string failure) => s_session.Dispatch(async Task<bool> () =>
    {
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", []);
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [main, dest]));
        var lookups = new TargetLookups();
        lookups.Answer("repositories/113", """{"id":113,"full_name":"org/dest"}""");
        lookups.Answer("repos/org/dest/issues/7", ItemJson("org/dest", 7, "Fix", pullRequest: true));
        if (failure == "lookup")
            lookups.Fail("repositories/113", new CommandException("gh: connection reset"));
        else if (failure == "sign-in")
            lookups.Fail("repositories/113", new GitHubAuthException("HTTP 401: Bad credentials"));
        // The store refuses to save over changes from another connection, so the failing write is set up before it loads.
        if (failure.EndsWith("save", StringComparison.Ordinal))
        {
            using var seed = new WorkspaceCatalogStore(database);
            seed.Load();
            seed.ExecuteForTesting($"CREATE TRIGGER fail_save BEFORE INSERT ON {(failure == "create save" ? "workspaces" : "workspace_items")} "
                + "BEGIN SELECT RAISE(ABORT, 'disk full'); END");
        }
        var api = new FakeNotificationsApi();
        api.Load(null, [PullThread("1", 113, "org/dest", 7, "Fix")]);
        var (window, page) = NotificationHandoffWindow(database, api, lookups);
        try
        {
            await ShowNotifications(window, page);
            var before = Snapshot(window.CatalogForTesting);
            var held = lookups.Hold("repositories/113");
            if (failure == "create save")
                ClickRow(window, "Create a workspace from Fix");
            else
                await AddFromRowAsync(window, "Fix", "Dest");
            await WaitForSignal(held.Waiting.Task);
            if (failure == "removed")
            {
                var settings = window.FindControl<ListBox>("SavedWorkspaces")!;
                settings.SelectedItem = settings.Items.OfType<WorkspaceEntry>().Single(entry => entry.Id == dest.Id);
                window.FindControl<Button>("RemoveWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitForSignal(window.CatalogEditsForTesting);
                before = Snapshot(window.CatalogForTesting);
            }
            held.Release.SetResult();
            await WaitFor(() => Settled(window, "1"), window);
            await WaitForSignal(window.CatalogEditsForTesting);
            await IdleAsync(window);

            var handoff = HandoffOf(window, "1")!;
            Assert.IsTrue(handoff.Failed, handoff.Text);
            switch (failure)
            {
                case "lookup":
                    Assert.AreEqual("Couldn't add org/dest#7: gh: connection reset", handoff.Text);
                    break;
                case "sign-in":
                    StringAssert.StartsWith(handoff.Text, "Couldn't add ");
                    break;
                case "removed":
                    Assert.AreEqual("Couldn't add pull request org/dest#7: Dest was removed.", handoff.Text);
                    break;
                default:
                    StringAssert.StartsWith(handoff.Text, failure == "create save"
                        ? "Couldn't create a workspace: " : "Couldn't add pull request org/dest#7 to Dest: ");
                    StringAssert.Contains(handoff.Text, "disk full");
                    using (var cleanup = new WorkspaceCatalogStore(database))
                    {
                        cleanup.Load();
                        cleanup.ExecuteForTesting("DROP TRIGGER fail_save");
                    }
                    break;
            }
            var line = RealizedRows(window).Single(row => row.Item.Row.Thread.Id == "1").Texts[^1];
            Assert.AreEqual(handoff.Text, line);
            Assert.AreSame(Avalonia.Application.Current!.FindResource("Red"),
                window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<SelectableTextBlock>()
                    .Single(text => text.Text == handoff.Text).Foreground);
            Assert.AreEqual(before, Snapshot(window.CatalogForTesting), "Nothing was added.");
            Assert.AreEqual(before, Snapshot(Saved(database)));
            Assert.AreEqual("Notifications", ShownDestination(window));
            Assert.AreEqual(0, Marks(api));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NotificationHandoffFromAnEarlierAccountIsNotShownOnTheSameItemsRow() => s_session.Dispatch(async Task<bool> () =>
    {
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [dest]));
        var lookups = new TargetLookups();
        lookups.Answer("repositories/113", """{"id":113,"full_name":"org/dest"}""");
        lookups.Answer("repos/org/dest/issues/7", ItemJson("org/dest", 7, "Fix", pullRequest: true));
        var api = new FakeNotificationsApi();
        api.Load("60", [PullThread("5", 113, "org/dest", 7, "Fix")]);
        var (window, page) = NotificationHandoffWindow(database, api, lookups);
        try
        {
            await ShowNotifications(window, page);
            var held = lookups.Hold("repositories/113");
            await AddFromRowAsync(window, "Fix", "Dest");
            await WaitForSignal(held.Waiting.Task);

            // A poll finds another account, whose own thread is about the same pull request.
            for (var load = 0; load < 2; load++)
            {
                api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":2,"login":"other"}"""));
                api.On(FakeNotificationsApi.Page(1), () => FakeNotificationsApi.Json($"[{PullThread("9", 113, "org/dest", 7, "Fix")}]"));
            }
            await AdvanceAsync(window, TimeSpan.FromSeconds(60));
            await WaitFor(() => page.State == DiscoveryState.Populated && ShownThreadIds(window) is ["9"], window);
            Assert.IsNull(HandoffOf(window, "9"));

            // The old account's add is saved, then a later poll rebuilds the new account's rows. This shows the saved add
            // doesn't reach them; it can't show when the old handoff's own continuation ran.
            held.Release.SetResult();
            await WaitFor(() => Saved(database) is var saved
                && saved.Repositories.SingleOrDefault(known => known.GitHubId == 113) is { } repository
                && Items(saved, dest.Id).Contains(((WorkspaceItemKind, Guid?, int?))(WorkspaceItemKind.PullRequest, repository.Id, 7)),
                window);
            await WaitForSignal(window.CatalogEditsForTesting);
            await IdleAsync(window);
            for (var load = 0; load < 2; load++)
            {
                api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":2,"login":"other"}"""));
                api.On(FakeNotificationsApi.Page(1), () => FakeNotificationsApi.Json($"[{PullThread("9", 113, "org/dest", 7, "Fix")}]"));
            }
            var pages = api.Sent.Count(url => url == FakeNotificationsApi.Page(1));
            await AdvanceAsync(window, TimeSpan.FromSeconds(60));
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.Page(1)) > pages, window);
            await page.CurrentLoad;
            await IdleAsync(window);
            await WaitFor(() => page.State == DiscoveryState.Populated && ShownThreadIds(window) is ["9"] && Rendered(window, "9"),
                window);
            Assert.IsNull(HandoffOf(window, "9"), "The other account's row didn't ask for it.");
            Assert.AreEqual(0, Marks(api));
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
    public Task NotificationHandoffFromAnEarlierAccountIsNotShownOnTheSameThread(bool oldFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [dest]));
        var lookups = new TargetLookups();
        lookups.Answer("repositories/113", """{"id":113,"full_name":"org/dest"}""");
        lookups.Answer("repos/org/dest/issues/7", ItemJson("org/dest", 7, "Fix", pullRequest: true));
        var api = new FakeNotificationsApi();
        api.Load("60", [PullThread("5", 113, "org/dest", 7, "Fix")]);
        var (window, page) = NotificationHandoffWindow(database, api, lookups);
        try
        {
            await ShowNotifications(window, page);
            var held = lookups.Hold("repositories/113");
            await AddFromRowAsync(window, "Fix", "Dest");
            await WaitForSignal(held.Waiting.Task);

            async Task ReleaseAndSave()
            {
                held.Release.SetResult();
                await WaitFor(() => Saved(database) is var saved
                    && saved.Repositories.SingleOrDefault(known => known.GitHubId == 113) is { } repository
                    && Items(saved, dest.Id).Contains(((WorkspaceItemKind, Guid?, int?))(WorkspaceItemKind.PullRequest, repository.Id, 7)),
                    window);
                await WaitForSignal(window.CatalogEditsForTesting);
                await IdleAsync(window);
            }

            if (oldFirst)
                await ReleaseAndSave();

            // Another account's thread has the same ID and is about the same pull request, so only the account tells them apart.
            for (var load = 0; load < 2; load++)
            {
                api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":2,"login":"other"}"""));
                api.On(FakeNotificationsApi.Page(1), () => FakeNotificationsApi.Json($"[{PullThread("5", 113, "org/dest", 7, "Fix")}]"));
            }
            var users = api.Sent.Count(url => url == "https://api.github.com/user");
            await AdvanceAsync(window, TimeSpan.FromSeconds(60));
            await WaitFor(() => api.Sent.Count(url => url == "https://api.github.com/user") > users, window);
            await page.CurrentLoad;
            await IdleAsync(window);
            await WaitFor(() => page.State == DiscoveryState.Populated && ShownThreadIds(window) is ["5"] && Rendered(window, "5"),
                window);

            if (!oldFirst)
                await ReleaseAndSave();

            Assert.IsNull(HandoffOf(window, "5"), "The other account's row didn't ask for it.");
            Assert.AreEqual(0, Marks(api));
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
    public Task NotificationHandoffStaysWithItsThreadWhenTheListChanges(bool reloadFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [dest]));
        var lookups = new TargetLookups();
        lookups.Answer("repositories/113", """{"id":113,"full_name":"org/dest"}""");
        lookups.Answer("repos/org/dest/issues/7", ItemJson("org/dest", 7, "Fix", pullRequest: true));
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1", title: "Other"), PullThread("2", 113, "org/dest", 7, "Fix")]);
        var (window, page) = NotificationHandoffWindow(database, api, lookups);
        try
        {
            await ShowNotifications(window, page);
            var held = lookups.Hold("repositories/113");
            await AddFromRowAsync(window, "Fix", "Dest");
            await WaitForSignal(held.Waiting.Task);

            // The reload moves the thread to where another one was, beside a new thread about another pull request.
            var reloaded = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.User();
            api.On(FakeNotificationsApi.Page(1), () => reloaded.Task);
            page.Refresh();
            var reload = page.CurrentLoad;
            async Task Reload()
            {
                reloaded.SetResult(FakeNotificationsApi.Json(
                    $"[{PullThread("2", 113, "org/dest", 7, "Fix")},{FakeNotificationsApi.Thread("9", title: "New")}]"));
                await reload;
                await WaitFor(() => ShownThreadIds(window) is ["2", "9"], window);
            }
            if (reloadFirst)
            {
                await Reload();
                Assert.AreEqual(new NotificationHandoff("Adding to Dest...", Pending: true, Failed: false), HandoffOf(window, "2"));
            }
            held.Release.SetResult();
            await WaitFor(() => Settled(window, "2"), window);
            if (!reloadFirst)
                await Reload();
            await IdleAsync(window);

            Assert.AreEqual(new NotificationHandoff("Added pull request org/dest#7 to Dest.", Pending: false, Failed: false),
                HandoffOf(window, "2"));
            Assert.IsNull(HandoffOf(window, "9"));
            AssertRowsShowTheirItems(window);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}
