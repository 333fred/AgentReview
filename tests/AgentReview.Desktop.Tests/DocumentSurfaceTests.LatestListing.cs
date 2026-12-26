using AgentReview.Core;
using AgentReview.Desktop.Editor;
using AgentReview.Desktop.Palette;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    [TestMethod]
    public Task ReturningFromSettingsVisitsFreshForcePushPreviouslySeenInThisWorkspace() => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateTempSubdirectory("settings-force-push-").FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
                [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]))
                .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Other", [WorkspaceItem.ForPullRequest(main.Id, 42)])));
        }

        var review = new MovingPullRequest { Checkout = checkout, ListedHead = '3' };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var workspace = new ReviewWorkspace(checkout, "origin", repository, [], []);
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            using var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window, workspace, tabs.Items.OfType<PullRequest>().Single());
            await IdleAsync(window);
            Assert.AreEqual(new string('3', 40), state.Load(FixtureIdentity(repository), 42).SeenHead);

            review.Head = '4';
            review.ListedHead = '4';
            rail.SelectedIndex = 1;
            await WaitFor(() => title.Text == "Other"
                && tabs.Items.OfType<PullRequest>().SingleOrDefault()?.HeadCommit == new string('4', 40), window);
            await OpenFixturePullRequestAsync(window, workspace, tabs.Items.OfType<PullRequest>().Single());
            await IdleAsync(window);
            Assert.AreEqual(new string('4', 40), state.Load(FixtureIdentity(repository), 42).SeenHead);

            rail.SelectedIndex = 0;
            await IdleAsync(window);
            Assert.AreEqual("Main", title.Text);
            Assert.AreEqual(new string('4', 40), state.Load(FixtureIdentity(repository), 42).SeenHead);

            review.Head = '3';
            review.DetailsGate = release;
            var threads = review.ThreadLoads;
            var overview = window.FindControl<ReviewOverviewView>("ReviewOverview")!.FindControl<StackPanel>("TimelineItems")!;
            (await Find<DraftEditor>(overview, box => box.Placeholder == "Leave a comment (Markdown)" && !box.IsReadOnly)).Text = "Refresh";
            Click(await FindButton(overview, "Comment"));
            await WaitForSignal(review.DetailsWaiting.Task);
            var settings = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SettingsButton")!;
            settings.IsChecked = true;
            Click(settings);
            var settingsPage = window.FindControl<Grid>("SettingsPage")!;
            Assert.IsTrue(settingsPage.IsVisible);

            release.SetResult();
            await IdleAsync(window);
            Assert.IsGreaterThan(threads, review.ThreadLoads);
            Assert.AreEqual(new string('3', 40), tabs.Items.OfType<PullRequest>().Single().HeadCommit);
            Assert.IsTrue(tabs.Items.OfType<PullRequest>().Single().HasNewPushes);
            Assert.AreEqual(new string('4', 40), state.Load(FixtureIdentity(repository), 42).SeenHead,
                "A force-push fetched behind Settings is not yet visited.");

            Click(await FindButton(settingsPage, "Done"));
            await IdleAsync(window);
            Assert.IsFalse(settingsPage.IsVisible);
            Assert.AreEqual(new string('3', 40), state.Load(FixtureIdentity(repository), 42).SeenHead);
            Assert.IsFalse(tabs.Items.OfType<PullRequest>().Single().HasNewPushes);
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task HiddenCrossWorkspaceReloadPersistsObservedHeadForCachedStartup() => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateTempSubdirectory("hidden-observed-head-").FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var statePath = Path.ChangeExtension(database, ".review-state.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
                [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]))
                .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Other", [])));
        }

        var review = new MovingPullRequest { Checkout = checkout, ListedHead = '3' };
        var releaseDetails = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listingWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseListing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ReviewWindow? window = null;
        try
        {
            window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
                watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
            window.Show();
            await IdleAsync(window);
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            var workspace = new ReviewWorkspace(checkout, "origin", repository, [], []);
            await OpenFixturePullRequestAsync(window, workspace, tabs.Items.OfType<PullRequest>().Single());
            await IdleAsync(window);
            using (var state = new ReviewStateStore(statePath))
                Assert.AreEqual(new string('3', 40), state.Load(FixtureIdentity(repository), 42).SeenHead);

            review.Head = '4';
            review.DetailsGate = releaseDetails;
            var threads = review.ThreadLoads;
            var overview = window.FindControl<ReviewOverviewView>("ReviewOverview")!.FindControl<StackPanel>("TimelineItems")!;
            (await Find<DraftEditor>(overview, box => box.Placeholder == "Leave a comment (Markdown)" && !box.IsReadOnly)).Text = "Refresh";
            Click(await FindButton(overview, "Comment"));
            await WaitForSignal(review.DetailsWaiting.Task);
            window.FindControl<ListBox>("WorkspaceRail")!.SelectedIndex = 1;
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Other", window);
            releaseDetails.SetResult();
            await IdleAsync(window);
            Assert.IsGreaterThan(threads, review.ThreadLoads, "The hidden details reload must finish.");
            using (var state = new ReviewStateStore(statePath))
                Assert.AreEqual(new string('3', 40), state.Load(FixtureIdentity(repository), 42).SeenHead,
                    "A head fetched in another workspace was not visited.");
            await CloseAsync(window);
            window = null;

            // Hold revalidation so the assertion can only be satisfied by the persisted cached listing.
            review.HoldNextPullRequestList(listingWaiting, releaseListing);
            window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
                watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
            window.Show();
            await WaitForSignal(listingWaiting.Task);
            tabs = window.FindControl<ListBox>("ItemTabs")!;
            await WaitFor(() => tabs.Items.OfType<PullRequest>().Any() && tabs.ContainerFromIndex(0) is not null, window);
            var listed = tabs.Items.OfType<PullRequest>().Single();
            Assert.AreEqual(new string('4', 40), listed.HeadCommit, "The cached listing must retain the observed push.");
            Assert.IsTrue(listed.HasNewPushes);
            Assert.IsTrue(tabs.ContainerFromIndex(0)!.GetVisualDescendants().OfType<TextBlock>()
                .Any(text => text.IsVisible && text.Text == "New pushes"));
        }
        finally
        {
            releaseDetails.TrySetResult();
            releaseListing.TrySetResult();
            if (window is not null)
                await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task FreshForcePushVisitSupersedesEarlierVisitInEitherCompletionOrder(bool newerFirst) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateTempSubdirectory("force-push-visit-").FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var statePath = Path.ChangeExtension(database, ".review-state.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
                [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]))
                .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Other", [WorkspaceItem.ForPullRequest(main.Id, 42)])));
        }

        var review = new MovingPullRequest { Checkout = checkout, ListedHead = '3' };
        var releaseOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldCompleted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newWaiting = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNew = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdNextDetails = 0;
        var inner = review.Service();
        var service = FixtureService(async (directory, program, args, token) =>
        {
            var held = program == "gh" && args is ["pr", "view", "42", ..] && review.DetailsGate == releaseOld;
            var holdNew = program == "gh" && args is ["pr", "view", "42", .., "--json", var fields]
                && fields.StartsWith("id,baseRefOid,", StringComparison.Ordinal)
                && Interlocked.Exchange(ref holdNextDetails, 0) == 1;
            var result = await inner.Run(directory, program, args, token);
            if (held)
                oldCompleted.TrySetResult(result);
            if (holdNew)
            {
                newWaiting.TrySetResult(result);
                await releaseNew.Task;
            }
            return result;
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var workspace = new ReviewWorkspace(checkout, "origin", repository, [], []);
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            using var state = new ReviewStateStore(statePath);
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window, workspace, tabs.Items.OfType<PullRequest>().Single());
            await IdleAsync(window);
            Assert.AreEqual(new string('3', 40), state.Load(FixtureIdentity(repository), 42).SeenHead);

            // This reload captures A before the other workspace fetches B.
            review.DetailsGate = releaseOld;
            var oldThreads = review.ThreadLoads;
            var overview = window.FindControl<ReviewOverviewView>("ReviewOverview")!.FindControl<StackPanel>("TimelineItems")!;
            (await Find<DraftEditor>(overview, box => box.Placeholder == "Leave a comment (Markdown)" && !box.IsReadOnly)).Text = "Refresh";
            Click(await FindButton(overview, "Comment"));
            await WaitForSignal(review.DetailsWaiting.Task);
            review.Head = '4';
            review.ListedHead = '4';
            rail.SelectedIndex = 1;
            await WaitFor(() => title.Text == "Other"
                && tabs.Items.OfType<PullRequest>().SingleOrDefault()?.HeadCommit == new string('4', 40), window);

            Interlocked.Exchange(ref holdNextDetails, 1);
            var opening = OpenFixturePullRequestAsync(window, workspace, tabs.Items.OfType<PullRequest>().Single());
            StringAssert.Contains(await WaitForSignal(newWaiting.Task), $"\"headRefOid\":\"{new string('4', 40)}\"");
            Assert.IsFalse(oldCompleted.Task.IsCompleted, "Both A and B details requests must be in flight.");
            Assert.IsFalse(opening.IsCompleted);

            if (!newerFirst)
            {
                releaseOld.SetResult();
                StringAssert.Contains(await WaitForSignal(oldCompleted.Task), $"\"headRefOid\":\"{new string('3', 40)}\"");
                await WaitFor(() => review.ThreadLoads > oldThreads, window);
                Assert.IsFalse(opening.IsCompleted, "B remains held while A finishes.");
                Assert.AreEqual(new string('3', 40), state.Load(FixtureIdentity(repository), 42).SeenHead);
                Assert.IsTrue(tabs.Items.OfType<PullRequest>().Single().HasNewPushes);
            }

            releaseNew.SetResult();
            await WaitForSignal(opening);
            await WaitFor(() => state.Load(FixtureIdentity(repository), 42).SeenHead == new string('4', 40), window);
            if (newerFirst)
            {
                Assert.IsFalse(oldCompleted.Task.IsCompleted, "A remains held until B is visited.");
                var visited = tabs.Items.OfType<PullRequest>().Single();
                Assert.AreEqual(new string('4', 40), visited.HeadCommit);
                Assert.IsFalse(visited.HasNewPushes);
                releaseOld.SetResult();
                StringAssert.Contains(await WaitForSignal(oldCompleted.Task), $"\"headRefOid\":\"{new string('3', 40)}\"");
            }
            await IdleAsync(window);
            Assert.AreEqual(new string('4', 40), state.Load(FixtureIdentity(repository), 42).SeenHead,
                "The old A reload cannot undo the newer B visit.");
            var afterRace = tabs.Items.OfType<PullRequest>().Single();
            Assert.AreEqual(new string('4', 40), afterRace.HeadCommit);
            Assert.IsFalse(afterRace.HasNewPushes);

            rail.SelectedIndex = 0;
            await IdleAsync(window);
            Assert.AreEqual("Main", title.Text);
            Assert.AreEqual(new string('4', 40), tabs.Items.OfType<PullRequest>().Single().HeadCommit);
            Assert.AreEqual(new string('4', 40), state.Load(FixtureIdentity(repository), 42).SeenHead);

            // A fresh details response really returns to A, even though this document visited A before B.
            review.Head = '3';
            var threads = review.ThreadLoads;
            await review.CommentAsync(window, "Force push");
            await IdleAsync(window);
            Assert.IsGreaterThan(threads, review.ThreadLoads, "The fresh details reload must finish.");
            var listed = tabs.Items.OfType<PullRequest>().Single();
            Assert.AreEqual(new string('3', 40), listed.HeadCommit);
            Assert.AreEqual(new string('3', 40), state.Load(FixtureIdentity(repository), 42).SeenHead,
                "Showing the freshly fetched force-push must record A as the latest visit.");
            Assert.IsFalse(listed.HasNewPushes);
            Assert.IsFalse(tabs.ContainerFromIndex(0)!.GetVisualDescendants().OfType<TextBlock>()
                .Any(text => text.IsVisible && text.Text == "New pushes"));
        }
        finally
        {
            releaseOld.TrySetResult();
            releaseNew.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task NewerRefreshSupersedesPendingCacheRead(bool newerFirst) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/docs";
        var oldHead = new string('a', 40);
        var newHead = new string('b', 40);
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"latest-cache-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var cachePath = Path.ChangeExtension(database, ".cache.db");
        var (catalog, docs) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "docs", checkout, GitHubId: 102));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Docs",
                [WorkspaceItem.ForRepository(docs.Id), WorkspaceItem.ForPullRequest(docs.Id, 42)])));
        }
        using (var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db")))
            state.SetSeenHead(FixtureIdentity(repository), 42, oldHead);
        using (var cache = new MetadataCacheStore(cachePath))
            cache.Save(checkout, new(checkout, "origin", repository,
                [new PullRequest(42, "Cached A", "dev", false) { Repository = repository, HeadCommit = oldHead }], [])
                { RepositoryIdentity = FixtureIdentity(repository) },
                DateTimeOffset.UtcNow);

        var cacheWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCache = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(checkout),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/docs.git\n"),
            ("gh", ["pr", "list", ..]) => RefreshList(),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.BeforePrimaryCacheApply = async () =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                cacheWaiting.TrySetResult();
                await releaseCache.Task.WaitAsync(TestContext.CancellationToken);
            }
        };
        var sidebar = window.FindControl<ListBox>("ItemTabs")!;
        window.Show();
        try
        {
            await WaitForSignal(cacheWaiting.Task);
            var startup = window.PrimaryListingTask!;
            var button = window.GetVisualDescendants().OfType<Button>()
                .Single(item => ToolTip.GetTip(item) as string == "Refresh workspace items");
            Assert.IsTrue(button.IsVisible && button.IsEnabled);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForSignal(refreshWaiting.Task);
            var refresh = window.PrimaryListingTask!;
            Assert.AreNotSame(startup, refresh);
            if (newerFirst)
            {
                releaseRefresh.SetResult();
                await WaitForSignal(refresh);
                Assert.AreEqual("B", Listed()?.Title);
                releaseCache.SetResult();
                await WaitForSignal(startup);
            }
            else
            {
                releaseCache.SetResult();
                await WaitForSignal(startup);
                releaseRefresh.SetResult();
                await WaitForSignal(refresh);
            }

            await IdleAsync(window);
            Assert.AreEqual("B", Listed()?.Title);
            Assert.AreEqual(newHead, Listed()?.HeadCommit);
            Assert.IsTrue(Listed()?.HasNewPushes);
            Assert.IsTrue(sidebar.ContainerFromIndex(0)?.GetVisualDescendants().OfType<TextBlock>()
                .Any(text => text.IsVisible && text.Text == "New pushes") == true);
            using var saved = new MetadataCacheStore(cachePath);
            Assert.AreEqual(newHead, saved.Load(checkout, FixtureIdentity(repository))!.Workspace.PullRequests.Single().HeadCommit);
        }
        finally
        {
            releaseCache.TrySetResult();
            releaseRefresh.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;

        PullRequest? Listed() => sidebar.Items.OfType<PullRequest>().SingleOrDefault();
        async Task<string> RefreshList()
        {
            refreshWaiting.TrySetResult();
            await releaseRefresh.Task.WaitAsync(TestContext.CancellationToken);
            return $$"""[{"number":42,"title":"B","author":{"login":"dev"},"headRefOid":"{{newHead}}"}]""";
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task NewerListingWinsWhenStartupCompletesInEitherOrder(bool newerFirst) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/docs";
        var oldHead = new string('a', 40);
        var newHead = new string('b', 40);
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"latest-listing-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var cachePath = Path.ChangeExtension(database, ".cache.db");
        var (catalog, docs) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "docs", checkout, GitHubId: 102));
        catalog = catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Docs",
            [WorkspaceItem.ForRepository(docs.Id), WorkspaceItem.ForPullRequest(docs.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog);
        }
        using (var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db")))
            state.SetSeenHead(FixtureIdentity(repository), 42, oldHead);
        using (var cache = new MetadataCacheStore(cachePath))
            cache.Save(checkout, new(checkout, "origin", repository,
                [new PullRequest(42, "Cached", "dev", false) { Repository = repository, HeadCommit = oldHead }], [])
                { RepositoryIdentity = FixtureIdentity(repository) },
                DateTimeOffset.UtcNow);

        var startupWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStartup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listings = 0;
        var roots = 0;
        var service = FixtureService((directory, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) when Interlocked.Increment(ref roots) == 1 => StartupRoot(),
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(checkout),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/docs.git\n"),
            ("gh", ["pr", "list", ..]) => Interlocked.Increment(ref listings) == 1 ? RefreshList() : Task.FromResult(List("A", oldHead)),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        var sidebar = window.FindControl<ListBox>("ItemTabs")!;
        window.Show();
        try
        {
            await WaitForSignal(startupWaiting.Task);
            await WaitFor(() => Listed()?.Title == "Cached" && sidebar.ContainerFromIndex(0) is not null, window);
            var startup = window.PrimaryListingTask!;
            window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForSignal(refreshWaiting.Task);
            var refresh = window.PrimaryListingTask!;
            Assert.AreNotSame(startup, refresh);

            if (newerFirst)
            {
                releaseRefresh.SetResult();
                await WaitForSignal(refresh);
                Assert.AreEqual("B", Listed()?.Title);
                Assert.IsTrue(Listed()?.HasNewPushes);
                releaseStartup.SetResult();
                await WaitForSignal(startup);
            }
            else
            {
                releaseStartup.SetResult();
                await WaitForSignal(startup);
                Assert.AreEqual("Cached", Listed()?.Title);
                releaseRefresh.SetResult();
                await WaitForSignal(refresh);
            }

            await IdleAsync(window);
            Assert.AreEqual("B", Listed()?.Title);
            Assert.AreEqual(newHead, Listed()?.HeadCommit);
            Assert.IsTrue(Listed()?.HasNewPushes);
            Assert.IsTrue(sidebar.ContainerFromIndex(0)?.GetVisualDescendants().OfType<TextBlock>()
                .Any(text => text.IsVisible && text.Text == "New pushes") == true);
            using var saved = new MetadataCacheStore(cachePath);
            Assert.AreEqual(newHead, saved.Load(checkout, FixtureIdentity(repository))!.Workspace.PullRequests.Single().HeadCommit);
        }
        finally
        {
            releaseStartup.TrySetResult();
            releaseRefresh.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;

        PullRequest? Listed() => sidebar.Items.OfType<PullRequest>().SingleOrDefault();
        static string List(string title, string head) =>
            $$"""[{"number":42,"title":"{{title}}","author":{"login":"dev"},"headRefOid":"{{head}}"}]""";
        async Task<string> StartupRoot()
        {
            startupWaiting.TrySetResult();
            await releaseStartup.Task.WaitAsync(TestContext.CancellationToken);
            return checkout;
        }
        async Task<string> RefreshList()
        {
            refreshWaiting.TrySetResult();
            await releaseRefresh.Task.WaitAsync(TestContext.CancellationToken);
            return List("B", newHead);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public Task OlderListingCannotReplacePinStatus(bool startup, bool fail) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/docs";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"listing-status-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, docs) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "docs", checkout, GitHubId: 102));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Docs", [WorkspaceItem.ForRepository(docs.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }
        using (var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db")))
            cache.Save(checkout, new(checkout, "origin", repository, [], [])
                { RepositoryIdentity = FixtureIdentity(repository) }, DateTimeOffset.UtcNow);

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(checkout),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/docs.git\n"),
            ("gh", ["pr", "list", ..]) => List(),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            if (!startup)
            {
                await IdleAsync(window);
                window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            await WaitForSignal(waiting.Task);
            var listing = window.PrimaryListingTask!;
            var issue = new Issue(7, "Issue", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) };
            var pin = await window.SetWorkspaceItemAsync(workspace.Id, window.DescribeItem(issue)!, include: true, pin: true);
            StringAssert.StartsWith(pin, "Pinned");
            var status = window.FindControl<TextBlock>("Status")!;
            Assert.AreEqual(pin, status.Text);
            release.SetResult();
            await WaitForSignal(listing);
            await IdleAsync(window);
            Assert.AreEqual(pin, status.Text);
            if (!fail)
            {
                using var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db"));
                Assert.AreEqual("Fresh", cache.Load(checkout, FixtureIdentity(repository))!.Workspace.PullRequests.Single().Title);
            }
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;

        async Task<string> List()
        {
            var call = Interlocked.Increment(ref calls);
            if ((call == 1) != startup)
                return "[]";
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
            if (fail)
                throw new CommandException("Listing unavailable");
            return """[{"number":42,"title":"Fresh","author":{"login":"dev"}}]""";
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task OlderDocumentFailureCannotReplacePinStatus(bool issuePane) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/docs";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"document-status-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, docs) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "docs", checkout, GitHubId: 102));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Docs", [WorkspaceItem.ForRepository(docs.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(checkout),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/docs.git\n"),
            ("gh", ["pr", "list", ..]) or ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["pr", "view", ..]) or ("gh", ["issue", "view", ..]) => FailDocument(),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var opening = issuePane
                ? window.OpenIssueAsync(new Issue(42, "Old", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })
                : OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                    new PullRequest(42, "Old", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await WaitForSignal(waiting.Task);
            var issue = new Issue(7, "New", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) };
            var pin = await window.SetWorkspaceItemAsync(workspace.Id, window.DescribeItem(issue)!, include: true, pin: true);
            StringAssert.StartsWith(pin, "Pinned");
            var status = window.FindControl<TextBlock>("Status")!;
            Assert.AreEqual(pin, status.Text);
            release.SetResult();
            await WaitForSignal(opening);
            Assert.AreEqual(pin, status.Text);
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;

        async Task<string> FailDocument()
        {
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
            throw new CommandException("Document unavailable");
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task OlderDocumentSuccessCannotReplacePinStatus(bool issuePane) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"document-success-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stateWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseState = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout, HasIssue = true };
        var inner = review.Service();
        var service = FixtureService((directory, program, args, token) => (program, args) switch
        {
            ("gh", ["issue", "view", "7", ..]) => IssueDetails(),
            _ => inner.Run(directory, program, args, token),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.BeforeReviewStateRead = async () =>
        {
            stateWaiting.TrySetResult();
            await releaseState.Task.WaitAsync(TestContext.CancellationToken);
        };
        window.Show();
        try
        {
            await IdleAsync(window);
            review.DetailsGate = release;
            var opening = issuePane
                ? window.OpenIssueAsync(new Issue(7, "Old", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })
                : OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                    new PullRequest(42, "Old", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await WaitForSignal(issuePane ? waiting.Task : review.DetailsWaiting.Task);
            var pin = await window.SetWorkspaceItemAsync(workspace.Id,
                window.DescribeItem(new Issue(8, "New", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })!, include: true, pin: true);
            StringAssert.StartsWith(pin, "Pinned");
            release.SetResult();
            await WaitForSignal(opening);
            if (!issuePane)
                await WaitForSignal(stateWaiting.Task);
            releaseState.SetResult();
            await IdleAsync(window);
            Assert.AreEqual(pin, window.FindControl<TextBlock>("Status")!.Text);
            if (issuePane)
                Assert.AreEqual("#7 Loaded", window.FindControl<TextBlock>("IssueTitle")!.Text);
            else
                Assert.IsTrue(window.FindControl<ListBox>("ReviewFiles")!.Items.OfType<ReviewBrowserItem>().Any(item => item.Path == "app.txt"));
        }
        finally
        {
            release.TrySetResult();
            releaseState.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;

        async Task<string> IssueDetails()
        {
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
            return """{"number":7,"title":"Loaded","body":"Text","state":"OPEN","author":{"login":"dev"}}""";
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task FailedOrSupersededGoToDoesNotCancelReview(bool superseded) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"goto-review-{Guid.NewGuid():N}")).FullName;
        var file = Path.Combine(checkout, "target.txt");
        File.WriteAllText(file, "target");
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)])));
        }
        var review = new MovingPullRequest { Checkout = checkout, HasIssue = true };
        var inner = review.Service();
        var service = FixtureService((directory, program, args, token) =>
            program == "git" && args is ["ls-files", ..] ? Task.FromResult("target.txt\0")
                : inner.Run(directory, program, args, token));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var details = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.BeforeGoToRead = async () =>
        {
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
        };
        window.Show();
        try
        {
            await IdleAsync(window);
            review.DetailsGate = details;
            var opening = OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await WaitForSignal(review.DetailsWaiting.Task);
            Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>().Any(item => item.Text == "target.txt"), window);
            palette.Query.Text = "target";
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == "target.txt", window);
            KeyInput.Send(palette.Query, "<CR>");
            await WaitForSignal(waiting.Task);
            var goTo = window.GoToOpenTask!;
            if (superseded)
                await window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            else
                File.Delete(file);
            release.SetResult();
            await WaitForSignal(goTo);
            if (!superseded)
                StringAssert.Contains(window.FindControl<TextBlock>("Status")!.Text, "Couldn't open target.txt");
            details.SetResult();
            await WaitForSignal(opening);
            await WaitFor(() => window.FindControl<ListBox>("ReviewFiles")!.Items.OfType<ReviewBrowserItem>()
                .Any(item => item.Path == "app.txt"), window);
            if (superseded)
                Assert.AreEqual("#7 Rendering bug", window.FindControl<TextBlock>("IssueTitle")!.Text);
        }
        finally
        {
            release.TrySetResult();
            details.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task IterationSelectionSupersedesPendingGoTo(bool selectAll) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"goto-iteration-{Guid.NewGuid():N}")).FullName;
        File.WriteAllText(Path.Combine(checkout, "target.txt"), "target");
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)])));
        }
        var review = new MovingPullRequest { Checkout = checkout };
        var inner = review.Service();
        var service = FixtureService((directory, program, args, token) =>
            program == "git" && args is ["ls-files", ..] ? Task.FromResult("target.txt\0")
                : inner.Run(directory, program, args, token));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.BeforeGoToRead = async () =>
        {
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
        };
        window.Show();
        try
        {
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await IdleAsync(window);
            if (selectAll)
                await Click(MovingPullRequest.IterationButtons(window)[0], () => MovingPullRequest.Files(window).Contains("a1.txt"));
            Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>().Any(item => item.Text == "target.txt"), window);
            palette.Query.Text = "target";
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == "target.txt", window);
            KeyInput.Send(palette.Query, "<CR>");
            await WaitForSignal(waiting.Task);
            var goTo = window.GoToOpenTask!;
            var expected = selectAll ? "app.txt" : "a1.txt";
            var selection = selectAll
                ? window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AllIterationsToggle")!
                : MovingPullRequest.IterationButtons(window)[0];
            selection.IsChecked = selection.IsChecked != true;
            selection.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => MovingPullRequest.Files(window).Contains(expected), window);
            release.SetResult();
            await WaitForSignal(goTo);
            await IdleAsync(window);
            CollectionAssert.Contains(MovingPullRequest.Files(window), expected);
            CollectionAssert.AreEqual(selectAll ? new[] { false, false, false } : new[] { true, false, false },
                MovingPullRequest.Checked(window));
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task PendingGoToCannotReplaceNewerPinStatus(bool fail) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"goto-pin-{Guid.NewGuid():N}")).FullName;
        var file = Path.Combine(checkout, "target.txt");
        File.WriteAllText(file, "target");
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new ReviewWindow(null, new MovingPullRequest { Checkout = checkout }.Service(),
            new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.BeforeGoToRead = async () =>
        {
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
        };
        window.Show();
        try
        {
            await IdleAsync(window);
            var opening = window.OpenCheckoutFileAsync(checkout, "target.txt");
            await WaitForSignal(waiting.Task);
            var pin = await window.SetWorkspaceItemAsync(workspace.Id,
                window.DescribeItem(new Issue(8, "New", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })!, include: true, pin: true);
            StringAssert.StartsWith(pin, "Pinned");
            if (fail)
                File.Delete(file);
            release.SetResult();
            await WaitForSignal(opening);
            await IdleAsync(window);
            Assert.AreEqual(pin, window.FindControl<TextBlock>("Status")!.Text);
            if (!fail)
                Assert.IsTrue(window.FindControl<DocumentSurface>("Diff")!.Blocks.OfType<CodeBlock>().Any());
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task IterationSelectionKeepsPendingViewerReviewLookup() => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"review-lookup-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)])));
        }
        var review = new MovingPullRequest { Checkout = checkout, Reviewed = '2' };
        var inner = review.Service();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = FixtureService((directory, program, args, token) =>
            program == "gh" && args is ["api", "--hostname", _, "user", "--jq", ".login"]
                ? Lookup() : inner.Run(directory, program, args, token));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var opening = OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await WaitForSignal(waiting.Task);
            await WaitFor(() => MovingPullRequest.IterationButtons(window).Length == 3
                && window.FindControl<Border>("IterationBar")!.IsEnabled, window);
            var selection = MovingPullRequest.IterationButtons(window)[0];
            selection.IsChecked = true;
            selection.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => MovingPullRequest.Files(window).Contains("a1.txt"), window);
            release.SetResult();
            await WaitForSignal(opening);
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<Button>("SinceReviewButton")!.IsEnabled);
            Assert.IsTrue(MovingPullRequest.Checked(window)[0]);
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;

        async Task<string> Lookup()
        {
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
            return "viewer\n";
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task FailedGoToStatusSurvivesOlderReviewLoad(bool fail) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"goto-status-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)])));
        }
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout };
        var inner = review.Service();
        var service = FixtureService((directory, program, args, token) =>
            program == "gh" && args is ["pr", "view", "42", ..] ? Details(directory, program, args, token)
                : inner.Run(directory, program, args, token));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var opening = OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await WaitForSignal(waiting.Task);
            await window.OpenCheckoutFileAsync(checkout, "missing.txt");
            var status = window.FindControl<TextBlock>("Status")!;
            var error = status.Text;
            StringAssert.Contains(error, "Couldn't open missing.txt");
            release.SetResult();
            await WaitForSignal(opening);
            await IdleAsync(window);
            Assert.AreEqual(error, status.Text);
            if (!fail)
                Assert.IsTrue(MovingPullRequest.Files(window).Contains("app.txt"));
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;

        async Task<string> Details(string directory, string program, IReadOnlyList<string> args, CancellationToken token)
        {
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
            if (fail)
                throw new CommandException("Review unavailable");
            return await inner.Run(directory, program, args, token);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public Task PaneSwitchKeepsPendingReviewStatus(bool fail, bool completeWhileAway) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"pane-status-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)])));
        }
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout, HasIssue = true };
        var inner = review.Service();
        var service = FixtureService((directory, program, args, token) =>
            program == "gh" && args is ["pr", "view", "42", ..] ? Details(directory, program, args, token)
                : inner.Run(directory, program, args, token));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            await window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await IdleAsync(window);
            var opening = OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await WaitForSignal(waiting.Task);
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            var status = window.FindControl<TextBlock>("Status")!;
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            StringAssert.Contains(status.Text, "Issue #7");
            if (completeWhileAway)
            {
                var issueStatus = status.Text;
                release.SetResult();
                await WaitForSignal(opening);
                Assert.AreEqual(issueStatus, status.Text);
            }
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            if (!completeWhileAway)
            {
                release.SetResult();
                await WaitForSignal(opening);
            }
            await IdleAsync(window);
            if (fail)
                StringAssert.Contains(status.Text, "Review unavailable");
            else
            {
                StringAssert.Contains(status.Text, "GitHub patch");
                Assert.IsTrue(MovingPullRequest.Files(window).Contains("app.txt"));
            }
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;

        async Task<string> Details(string directory, string program, IReadOnlyList<string> args, CancellationToken token)
        {
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
            if (fail)
                throw new CommandException("Review unavailable");
            return await inner.Run(directory, program, args, token);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public Task PendingReviewPublishesStatusAfterForegroundIssueReturnsToReview(bool fail, bool settleWhileAway) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"review-after-issue-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)])));
        }

        var reviewWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReview = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var issueWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseIssue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout, HasIssue = true, DetailsGate = releaseReview };
        var inner = review.Service();
        var service = FixtureService((directory, program, args, token) => (program, args) switch
        {
            ("gh", ["issue", "view", "7", ..]) => IssueDetails(),
            ("gh", ["pr", "view", "42", ..]) when !args.Contains("closingIssuesReferences") =>
                ReviewDetails(directory, program, args, token),
            _ => inner.Run(directory, program, args, token),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var openingReview = OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await WaitForSignal(review.DetailsWaiting.Task);

            var openingIssue = window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await WaitForSignal(issueWaiting.Task);
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            var status = window.FindControl<TextBlock>("Status")!;
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            if (settleWhileAway)
            {
                releaseReview.SetResult();
                await WaitForSignal(openingReview);
            }
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));

            if (!settleWhileAway)
            {
                releaseReview.SetResult();
                await WaitForSignal(openingReview);
            }
            await IdleAsync(window);
            if (fail)
                StringAssert.Contains(status.Text, "Review unavailable");
            else
            {
                StringAssert.Contains(status.Text, "GitHub patch");
                Assert.IsTrue(MovingPullRequest.Files(window).Contains("app.txt"));
            }

            releaseIssue.SetResult();
            await WaitForSignal(openingIssue);
        }
        finally
        {
            releaseReview.TrySetResult();
            releaseIssue.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;

        async Task<string> IssueDetails()
        {
            issueWaiting.TrySetResult();
            await releaseIssue.Task.WaitAsync(TestContext.CancellationToken);
            return """{"number":7,"title":"Loaded","body":"Text","state":"OPEN","author":{"login":"dev"}}""";
        }

        async Task<string> ReviewDetails(string directory, string program, IReadOnlyList<string> args, CancellationToken token)
        {
            var details = await inner.Run(directory, program, args, token);
            if (fail)
                throw new CommandException("Review unavailable");
            return details;
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public Task PendingIssuePublishesStatusAfterForegroundReviewReturnsToIssue(bool fail, bool settleWhileAway) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"issue-after-review-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)])));
        }

        var issueWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseIssue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReview = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout, HasIssue = true, DetailsGate = releaseReview };
        var inner = review.Service();
        var service = FixtureService((directory, program, args, token) => (program, args) switch
        {
            ("gh", ["issue", "view", "7", ..]) => IssueDetails(),
            _ => inner.Run(directory, program, args, token),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var openingIssue = window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await WaitForSignal(issueWaiting.Task);

            var openingReview = OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await WaitForSignal(review.DetailsWaiting.Task);
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            var status = window.FindControl<TextBlock>("Status")!;
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            if (settleWhileAway)
            {
                releaseIssue.SetResult();
                await WaitForSignal(openingIssue);
            }
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));

            if (!settleWhileAway)
            {
                releaseIssue.SetResult();
                await WaitForSignal(openingIssue);
            }
            await IdleAsync(window);
            if (fail)
                StringAssert.Contains(status.Text, "Issue unavailable");
            else
                Assert.AreEqual($"Issue #7 · {repository}", status.Text);

            releaseReview.SetResult();
            await WaitForSignal(openingReview);
        }
        finally
        {
            releaseIssue.TrySetResult();
            releaseReview.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;

        async Task<string> IssueDetails()
        {
            issueWaiting.TrySetResult();
            await releaseIssue.Task.WaitAsync(TestContext.CancellationToken);
            if (fail)
                throw new CommandException("Issue unavailable");
            return """{"number":7,"title":"Loaded","body":"Text","state":"OPEN","author":{"login":"dev"}}""";
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(false, true, false)]
    [DataRow(true, false, false)]
    [DataRow(true, true, false)]
    [DataRow(false, false, true)]
    [DataRow(true, false, true)]
    public Task PendingIssueRestoresStatusAfterReviewNoticeAndPaneReturn(bool fail, bool settleWhileAway, bool pinAfterReturn) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"issue-return-notice-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout, HasIssue = true };
        var inner = review.Service();
        var service = FixtureService((directory, program, args, token) =>
            program == "gh" && args is ["issue", "view", "7", ..] ? LoadIssue()
                : inner.Run(directory, program, args, token));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await IdleAsync(window);
            var opening = window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await WaitForSignal(waiting.Task);
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            var status = window.FindControl<TextBlock>("Status")!;
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            KeyInput.Route(window, window.FindControl<DocumentSurface>("Diff")!, "\\rt");
            Assert.AreEqual("Review files are read-only. Press \\rt to edit them again.", status.Text);
            if (settleWhileAway)
            {
                release.SetResult();
                await WaitForSignal(opening);
                Assert.AreEqual("Review files are read-only. Press \\rt to edit them again.", status.Text);
            }

            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            string? pin = null;
            if (pinAfterReturn)
            {
                pin = await window.SetWorkspaceItemAsync(workspace.Id,
                    window.DescribeItem(new Issue(8, "Pinned", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })!, include: true, pin: true);
                StringAssert.StartsWith(pin, "Pinned");
                Assert.AreEqual(pin, status.Text);
            }
            if (!settleWhileAway)
            {
                release.SetResult();
                await WaitForSignal(opening);
            }
            await IdleAsync(window);
            if (pinAfterReturn)
                Assert.AreEqual(pin, status.Text);
            else
                StringAssert.Contains(status.Text, fail ? "Issue unavailable" : $"Issue #7 · {repository}");
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;

        async Task<string> LoadIssue()
        {
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
            if (fail)
                throw new CommandException("Issue unavailable");
            return """{"number":7,"title":"Loaded","body":"Text","state":"OPEN","author":{"login":"dev"}}""";
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ReturningToStaleItemPanesDoesNotReplacePinStatus() => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"pane-pin-status-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        var releaseReview = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout, HasIssue = true, DetailsGate = releaseReview };
        var inner = review.Service();
        var service = FixtureService((directory, program, args, token) =>
            program == "gh" && args is ["issue", "view", "7", ..]
                ? Task.FromResult("""{"number":7,"title":"Loaded","body":"Text","state":"OPEN","author":{"login":"dev"}}""")
                : inner.Run(directory, program, args, token));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            await window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await IdleAsync(window);
            var opening = OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await WaitForSignal(review.DetailsWaiting.Task);
            var pin = await window.SetWorkspaceItemAsync(workspace.Id,
                window.DescribeItem(new Issue(8, "Pinned", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })!, include: true, pin: true);
            StringAssert.StartsWith(pin, "Pinned");
            var status = window.FindControl<TextBlock>("Status")!;
            Assert.AreEqual(pin, status.Text);

            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            Assert.AreEqual(pin, status.Text);
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            Assert.AreEqual(pin, status.Text);

            releaseReview.SetResult();
            await WaitForSignal(opening);
            await IdleAsync(window);
            Assert.AreEqual(pin, status.Text);
        }
        finally
        {
            releaseReview.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ReturningToStaleIssuePaneDoesNotReplacePinStatus() => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"issue-pane-pin-status-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout, HasIssue = true };
        var inner = review.Service();
        var service = FixtureService((directory, program, args, token) =>
            program == "gh" && args is ["issue", "view", "7", ..] ? IssueDetails()
                : inner.Run(directory, program, args, token));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await IdleAsync(window);
            var opening = window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await WaitForSignal(waiting.Task);
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            var pin = await window.SetWorkspaceItemAsync(workspace.Id,
                window.DescribeItem(new Issue(8, "Pinned", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })!, include: true, pin: true);
            StringAssert.StartsWith(pin, "Pinned");
            var status = window.FindControl<TextBlock>("Status")!;
            Assert.AreEqual(pin, status.Text);
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            Assert.AreEqual(pin, status.Text);
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            Assert.AreEqual(pin, status.Text);

            release.SetResult();
            await WaitForSignal(opening);
            await IdleAsync(window);
            Assert.AreEqual(pin, status.Text);
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;

        async Task<string> IssueDetails()
        {
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
            return """{"number":7,"title":"Loaded","body":"Text","state":"OPEN","author":{"login":"dev"}}""";
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task PaneReturnRestoresCurrentStatusAfterPin(bool returnToReview) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"pane-pin-return-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }
        var review = new MovingPullRequest { Checkout = checkout, HasIssue = true };
        var inner = review.Service();
        var service = FixtureService((directory, program, args, token) =>
            program == "gh" && args is ["issue", "view", "7", ..]
                ? Task.FromResult("""{"number":7,"title":"Loaded","body":"Text","state":"OPEN","author":{"login":"dev"}}""")
                : inner.Run(directory, program, args, token));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await IdleAsync(window);
            await window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await IdleAsync(window);

            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            var status = window.FindControl<TextBlock>("Status")!;
            if (returnToReview)
            {
                Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
                Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            }
            else
            {
                Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            }
            var pin = await window.SetWorkspaceItemAsync(workspace.Id,
                window.DescribeItem(new Issue(8, "Pinned", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })!, include: true, pin: true);
            StringAssert.StartsWith(pin, "Pinned");
            Assert.AreEqual(pin, status.Text);

            if (returnToReview)
            {
                await window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
                await IdleAsync(window);
                StringAssert.Contains(status.Text, "Issue #7");
                Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
                Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
                StringAssert.Contains(status.Text, "GitHub patch");
            }
            else
            {
                await OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                    new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
                await IdleAsync(window);
                StringAssert.Contains(status.Text, "GitHub patch");
                Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
                StringAssert.Contains(status.Text, "Issue #7");
            }
        }
        finally
        {
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("visit")]
    [DataRow("failure-active")]
    [DataRow("failure-issue")]
    [DataRow("failure-return")]
    [DataRow("failure-review-key")]
    [DataRow("goto-visit")]
    [DataRow("goto-failure")]
    public Task StateReadSettlesAfterNavigation(string scenario) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"visit-read-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var statePath = Path.ChangeExtension(database, ".review-state.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
                [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)])));
        }
        using (var state = new ReviewStateStore(statePath))
            state.SetSeenHead(FixtureIdentity(repository), 42, new string('2', 40));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout, ListedHead = '3', HasIssue = true };
        var window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.BeforeReviewStateRead = async () =>
        {
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
            if (scenario is "failure-active" or "failure-issue" or "failure-return" or "failure-review-key" or "goto-failure")
                throw new IOException("State read failed");
        };
        window.Show();
        try
        {
            await IdleAsync(window);
            var opening = OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await WaitForSignal(waiting.Task);
            await WaitForSignal(opening);
            if (scenario is "visit" or "failure-issue" or "failure-return")
                await window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            if (scenario == "failure-return")
            {
                var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
                Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
                Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
                StringAssert.Contains(window.FindControl<TextBlock>("Status")!.Text, "GitHub patch");
            }
            if (scenario.StartsWith("goto-", StringComparison.Ordinal))
                await window.OpenCheckoutFileAsync(checkout, "missing.txt");
            var status = window.FindControl<TextBlock>("Status")!;
            if (scenario == "failure-review-key")
            {
                var files = window.FindControl<ListBox>("ReviewFiles")!;
                KeyInput.Send(files, "\\rm");
                Assert.AreEqual("Select a file or folder to mark it viewed.", status.Text);
            }
            var previous = status.Text;
            release.SetResult();
            await IdleAsync(window);
            if (scenario is "visit" or "goto-visit")
            {
                using var state = new ReviewStateStore(statePath);
                Assert.AreEqual(new string('3', 40), state.Load(FixtureIdentity(repository), 42).SeenHead);
                Assert.IsFalse(window.FindControl<ListBox>("ItemTabs")!.Items.OfType<PullRequest>()
                    .Single(item => item.Number == 42).HasNewPushes);
                if (scenario == "goto-visit")
                    Assert.AreEqual(previous, status.Text);
            }
            else if (scenario == "failure-active")
                StringAssert.Contains(status.Text, "Couldn't read review state: State read failed");
            else if (scenario == "failure-return")
                StringAssert.Contains(status.Text, "Couldn't read review state: State read failed");
            else if (scenario == "failure-review-key")
                Assert.AreEqual(previous, status.Text);
            else
                Assert.AreEqual(previous, status.Text);
        }
        finally
        {
            release.TrySetResult();
            await IdleAsync(window);
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task PaneReturnRestoresReviewStatusAfterNotice(bool stateReadFails) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"pane-review-status-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
                [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)])));
        }
        var readWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout, HasIssue = true };
        var window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        if (stateReadFails)
            window.BeforeReviewStateRead = async () =>
            {
                readWaiting.TrySetResult();
                await releaseRead.Task.WaitAsync(TestContext.CancellationToken);
                throw new IOException("State read failed");
            };
        window.Show();
        try
        {
            await IdleAsync(window);
            var opening = OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            if (stateReadFails)
            {
                await WaitForSignal(readWaiting.Task);
                await WaitForSignal(opening);
            }
            else
            {
                await WaitForSignal(opening);
            }
            var status = window.FindControl<TextBlock>("Status")!;

            KeyInput.Route(window, window.FindControl<DocumentSurface>("Diff")!, "\\rt");
            const string notice = "Review files are read-only. Press \\rt to edit them again.";
            Assert.AreEqual(notice, status.Text);
            await window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            StringAssert.Contains(status.Text, "Issue #7");
            if (stateReadFails)
            {
                releaseRead.SetResult();
                await IdleAsync(window);
                StringAssert.Contains(status.Text, "Issue #7", "A background state-read failure must not replace the issue status.");
            }
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));

            if (stateReadFails)
                StringAssert.Contains(status.Text, "Couldn't read review state: State read failed");
            else
                StringAssert.Contains(status.Text, "GitHub patch");
        }
        finally
        {
            releaseRead.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("return")]
    [DataRow("pin-before")]
    [DataRow("pin-after")]
    [DataRow("goto")]
    public Task FailedStateReadWhileIssueShownIsReportedOnReturn(string scenario) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"state-error-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var review = new MovingPullRequest { Checkout = checkout, HasIssue = true };
        var window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.BeforeReviewStateRead = async () =>
        {
            Interlocked.Increment(ref reads);
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
            throw new IOException("State read failed");
        };
        window.Show();
        try
        {
            await IdleAsync(window);
            var opening = OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await WaitForSignal(waiting.Task);
            await WaitForSignal(opening);
            var issue = new Issue(7, "Issue", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) };
            await window.OpenIssueAsync(issue);
            var status = window.FindControl<TextBlock>("Status")!;
            var expected = status.Text;
            if (scenario == "pin-before")
                expected = await PinAsync();
            release.SetResult();
            await IdleAsync(window);
            Assert.AreEqual(expected, status.Text, "The hidden review must not replace the current notice.");
            if (scenario == "pin-after")
                expected = await PinAsync();
            if (scenario == "goto")
            {
                await window.OpenCheckoutFileAsync(checkout, "missing.txt");
                Assert.IsFalse(status.Text?.Contains("Couldn't read review state", StringComparison.Ordinal) == true);
                return true;
            }
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            if (scenario.StartsWith("pin-", StringComparison.Ordinal))
            {
                Assert.AreEqual(expected, status.Text);
                await window.OpenIssueAsync(issue);
                Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
                Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            }
            StringAssert.Contains(status.Text, "Couldn't read review state: State read failed");
            Assert.AreEqual(1, reads, "Returning should report the existing failure, not retry the read.");
        }
        finally
        {
            release.TrySetResult();
            await IdleAsync(window);
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;

        async Task<string?> PinAsync() => await window.SetWorkspaceItemAsync(workspace.Id,
            window.DescribeItem(new Issue(8, "New", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })!, include: true, pin: true);
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public Task PendingStateReadRestoresStatusAfterNoticeAndPaneReturn(bool fail, bool noticeAfterReturn) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateTempSubdirectory("state-read-return-notice-").FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)])));
        }
        using (var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db")))
            state.SetSeenHead(FixtureIdentity(repository), 42, new string('2', 40));

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout, HasIssue = true };
        var window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.BeforeReviewStateRead = async () =>
        {
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
            if (fail)
                throw new IOException("State read failed");
        };
        window.Show();
        try
        {
            await IdleAsync(window);
            var opening = OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await WaitForSignal(waiting.Task);
            await WaitForSignal(opening);
            var status = window.FindControl<TextBlock>("Status")!;
            var diff = window.FindControl<DocumentSurface>("Diff")!;
            KeyInput.Send(diff, "\\rt");
            Assert.AreEqual("Review files are read-only. Press \\rt to edit them again.", status.Text);
            await window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            if (noticeAfterReturn)
            {
                KeyInput.Send(diff, "\\rt");
                Assert.AreEqual("Review files are editable where they match the checkout.", status.Text);
            }
            release.SetResult();
            await IdleAsync(window);
            if (noticeAfterReturn)
                Assert.AreEqual("Review files are editable where they match the checkout.", status.Text);
            else
                StringAssert.Contains(status.Text, fail ? "Couldn't read review state: State read failed" : "1 new iteration since your last visit");
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task StateReadStartedWithoutAuthorityDoesNotRegainItOnPaneReturn() => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateTempSubdirectory("stale-state-read-return-").FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        var releaseDetails = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout, HasIssue = true, DetailsGate = releaseDetails };
        var window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.BeforeReviewStateRead = async () =>
        {
            readWaiting.TrySetResult();
            await releaseRead.Task.WaitAsync(TestContext.CancellationToken);
            throw new IOException("Stale state read failed");
        };
        window.Show();
        try
        {
            await IdleAsync(window);
            var opening = OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await WaitForSignal(review.DetailsWaiting.Task);
            var pin = await window.SetWorkspaceItemAsync(workspace.Id,
                window.DescribeItem(new Issue(8, "Pinned", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })!, include: true, pin: true);
            StringAssert.StartsWith(pin, "Pinned");
            releaseDetails.SetResult();
            await WaitForSignal(readWaiting.Task);
            await WaitForSignal(opening);
            await window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            var status = window.FindControl<TextBlock>("Status")!;
            var before = status.Text;
            releaseRead.SetResult();
            await IdleAsync(window);
            Assert.AreEqual(before, status.Text, "A state read that started stale must not regain authority through the review load.");
        }
        finally
        {
            releaseDetails.TrySetResult();
            releaseRead.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("failure", false)]
    [DataRow("failure", true)]
    [DataRow("failure-pane", true)]
    [DataRow("success", true)]
    [DataRow("pin", true)]
    [DataRow("goto", true)]
    [DataRow("hidden", true)]
    [DataRow("settled-away", false)]
    [DataRow("settled-away-pin", false)]
    [DataRow("settled-away-other-pin", false)]
    public Task CachedReviewRestoresPendingStateReadStatus(string scenario, bool openOtherReview) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"cached-state-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var first = new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]);
        var pins = new WorkspaceRecord(Guid.NewGuid(), "Pins", [WorkspaceItem.ForPullRequest(main.Id, 42)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(first).AddWorkspace(pins));
        }
        using (var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db")))
            state.SetSeenHead(FixtureIdentity(repository), 42, new string('2', 40));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var review = new MovingPullRequest { Checkout = checkout, ListedHead = '3', HasIssue = true };
        var window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.BeforeReviewStateRead = async () =>
        {
            if (Interlocked.Increment(ref reads) != 1)
                throw new IOException("Other read failed");
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
            if (scenario != "success")
                throw new IOException("Cached read failed");
        };
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            var status = window.FindControl<TextBlock>("Status")!;
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            await IdleAsync(window);
            var opening = OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                tabs.Items.OfType<PullRequest>().Single());
            await WaitForSignal(waiting.Task);
            await WaitForSignal(opening);
            rail.SelectedIndex = 1;
            await WaitFor(() => title.Text == "Pins"
                && tabs.Items.OfType<PullRequest>().Any(item => item.Title == "Iterate"), window);
            if (openOtherReview)
            {
                var otherReviews = (Dictionary<Guid, ReviewWorkspace>)typeof(ReviewWindow)
                    .GetField("_otherReviews", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(window)!;
                await WaitFor(() => otherReviews.TryGetValue(main.Id, out var source) && source.IsLive, window);
                await OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                    tabs.Items.OfType<PullRequest>().Single());
                await WaitFor(() => Volatile.Read(ref reads) == 2, window);
            }
            string? heldNotice = null;
            if (scenario.StartsWith("settled-away", StringComparison.Ordinal))
            {
                var previousStatus = status.Text;
                release.SetResult();
                await IdleAsync(window);
                Assert.AreEqual(previousStatus, status.Text);
                if (scenario is "settled-away-pin" or "settled-away-other-pin")
                    heldNotice = await window.SetWorkspaceItemAsync(scenario == "settled-away-pin" ? first.Id : pins.Id,
                        window.DescribeItem(new Issue(8, "New", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })!, include: true, pin: true);
            }
            if (scenario != "hidden")
            {
                rail.SelectedIndex = 0;
                await WaitFor(() => title.Text == "Main"
                    && window.FindControl<ListBox>("ReviewFiles")!.Items.OfType<ReviewBrowserItem>().Any(item => item.Path == "app.txt"), window);
            }
            string? previous = null;
            if (scenario == "failure-pane")
            {
                await WaitForSignal(window.PrimaryListingTask!);
                await window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
                var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
                Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
                Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            }
            if (scenario == "pin")
                previous = await window.SetWorkspaceItemAsync(first.Id,
                    window.DescribeItem(new Issue(8, "New", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })!, include: true, pin: true);
            else if (scenario == "goto")
            {
                await window.OpenCheckoutFileAsync(checkout, "missing.txt");
                previous = status.Text;
            }
            else if (scenario == "hidden")
                previous = status.Text;
            release.TrySetResult();
            await IdleAsync(window);
            if (scenario is "failure" or "failure-pane" or "settled-away" or "settled-away-other-pin")
                StringAssert.Contains(status.Text, "Couldn't read review state: Cached read failed");
            else if (scenario == "success")
                StringAssert.Contains(status.Text, "1 new iteration since your last visit");
            else if (scenario == "settled-away-pin")
                Assert.AreEqual(heldNotice, status.Text);
            else
                Assert.AreEqual(previous, status.Text);
        }
        finally
        {
            release.TrySetResult();
            await IdleAsync(window);
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task CachedListingKeepsOnlyTargetWorkspaceNotice(bool noticeForTarget) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"cached-listing-notice-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var first = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]);
        var pins = new WorkspaceRecord(Guid.NewGuid(), "Pins", [WorkspaceItem.ForRepository(main.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(first).AddWorkspace(pins));
        }
        var review = new MovingPullRequest { Checkout = checkout, ListedHead = '3', HasIssue = true };
        var window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            var status = window.FindControl<TextBlock>("Status")!;
            rail.SelectedIndex = 1;
            await WaitFor(() => title.Text == "Pins", window);
            await IdleAsync(window);
            var notice = await window.SetWorkspaceItemAsync(noticeForTarget ? first.Id : pins.Id,
                window.DescribeItem(new Issue(8, "New", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })!, include: true, pin: true);
            Assert.AreEqual(notice, status.Text);
            rail.SelectedIndex = 0;
            await WaitFor(() => title.Text == "Main", window);
            await IdleAsync(window);
            if (noticeForTarget)
                Assert.AreEqual(notice, status.Text);
            else
                StringAssert.Contains(status.Text, "open pull requests");
        }
        finally
        {
            await IdleAsync(window);
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("pin")]
    [DataRow("navigation")]
    [DataRow("viewed")]
    [DataRow("readonly")]
    public Task ResumedCachedHighlightDoesNotReplaceNewerStatus(string scenario) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"cached-highlight-status-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var first = new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]);
        var pins = new WorkspaceRecord(Guid.NewGuid(), "Pins", []);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(first).AddWorkspace(pins));
        }

        var firstHighlightWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstHighlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumedHighlightWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResumedHighlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout, ListedHead = '3' };
        review.HoldNextHighlight(firstHighlightWaiting, releaseFirstHighlight);
        var window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            var status = window.FindControl<TextBlock>("Status")!;
            var request = window.FindControl<ListBox>("ItemTabs")!.Items.OfType<PullRequest>().Single();
            var opening = OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []), request);
            await WaitForSignal(firstHighlightWaiting.Task);

            rail.SelectedIndex = 1;
            await WaitFor(() => title.Text == "Pins", window);
            releaseFirstHighlight.SetResult();
            await WaitForSignal(opening);
            await IdleAsync(window);

            var notice = await window.SetWorkspaceItemAsync(first.Id,
                window.DescribeItem(new Issue(8, "New", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })!, include: true, pin: true);
            Assert.AreEqual(notice, status.Text);
            review.HoldNextHighlight(resumedHighlightWaiting, releaseResumedHighlight);
            rail.SelectedIndex = 0;
            await WaitFor(() => title.Text == "Main", window);
            await WaitForSignal(resumedHighlightWaiting.Task);
            Assert.AreEqual(notice, status.Text, "Resuming expansion/highlighting must not replace the target workspace's notice.");

            var expected = notice;
            if (scenario == "navigation")
            {
                await window.OpenCheckoutFileAsync(checkout, "missing.txt");
                expected = status.Text;
                Assert.IsTrue(expected?.StartsWith("Couldn't open missing.txt:", StringComparison.Ordinal) == true);
            }
            else if (scenario == "viewed")
            {
                var files = window.FindControl<ListBox>("ReviewFiles")!;
                files.SelectedItem = files.Items.OfType<ReviewBrowserItem>().Single(item => item.Path == "app.txt");
                KeyInput.Send(files, "\\rm");
                expected = status.Text;
                Assert.AreEqual("Marked app.txt viewed.", expected);
            }
            else if (scenario == "readonly")
            {
                KeyInput.Send(window.FindControl<DocumentSurface>("Diff")!, "\\rt");
                expected = status.Text;
                Assert.AreEqual("Review files are read-only. Press \\rt to edit them again.", expected);
            }

            releaseResumedHighlight.SetResult();
            await IdleAsync(window);
            Assert.AreEqual(expected, status.Text, "The resumed background load must not overwrite newer status.");
        }
        finally
        {
            releaseFirstHighlight.TrySetResult();
            releaseResumedHighlight.TrySetResult();
            await IdleAsync(window);
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("stale", "pin", "success")]
    [DataRow("stale", "navigation", "success")]
    [DataRow("stale", "uncommitted", "success")]
    [DataRow("iteration", "pin", "success")]
    [DataRow("iteration", "navigation", "success")]
    [DataRow("iteration", "uncommitted", "success")]
    [DataRow("stale", "pin", "failure")]
    [DataRow("stale", "navigation", "failure")]
    [DataRow("stale", "uncommitted", "failure")]
    [DataRow("iteration", "pin", "failure")]
    [DataRow("iteration", "navigation", "failure")]
    [DataRow("iteration", "uncommitted", "failure")]
    public Task ResumedCachedReloadDoesNotReplaceNewerStatus(string resumeKind, string newerStatus, string outcome) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"cached-resume-status-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var first = new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]);
        var pins = new WorkspaceRecord(Guid.NewGuid(), "Pins", []);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(first).AddWorkspace(pins));
        }

        var firstGateWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumedGateWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResumedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout, ListedHead = '3' };
        var window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            var status = window.FindControl<TextBlock>("Status")!;
            var request = window.FindControl<ListBox>("ItemTabs")!.Items.OfType<PullRequest>().Single();
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []), request);
            await IdleAsync(window);

            if (resumeKind == "stale")
            {
                review.HoldNextPullRequestDiff(firstGateWaiting, releaseFirstGate);
                var interrupted = window.RefreshCurrentReviewFilesAsync();
                await WaitForSignal(firstGateWaiting.Task);
                rail.SelectedIndex = 1;
                await WaitFor(() => title.Text == "Pins", window);
                releaseFirstGate.SetResult();
                await WaitForSignal(interrupted);
            }
            else
            {
                review.HoldNextIterationDiff(firstGateWaiting, releaseFirstGate);
                var iteration = MovingPullRequest.IterationButtons(window)[0];
                iteration.IsChecked = true;
                iteration.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitForSignal(firstGateWaiting.Task);
                rail.SelectedIndex = 1;
                await WaitFor(() => title.Text == "Pins", window);
                releaseFirstGate.SetResult();
            }

            await IdleAsync(window);
            var notice = await window.SetWorkspaceItemAsync(first.Id,
                window.DescribeItem(new Issue(8, "New", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })!, include: true, pin: true);
            Assert.AreEqual(notice, status.Text);

            if (resumeKind == "stale")
                review.HoldNextPullRequestDiff(resumedGateWaiting, releaseResumedGate,
                    outcome == "failure" ? new IOException("Gated diff failed") : null);
            else
                review.HoldNextIterationDiff(resumedGateWaiting, releaseResumedGate,
                    outcome == "failure" ? new IOException("Gated diff failed") : null);
            rail.SelectedIndex = 0;
            await WaitFor(() => title.Text == "Main", window);
            await WaitForSignal(resumedGateWaiting.Task);
            Assert.AreEqual(notice, status.Text, "Resumed work must not replace the still-visible pin notice.");

            var expected = notice;
            if (newerStatus == "navigation")
            {
                await window.OpenCheckoutFileAsync(checkout, "missing.txt");
                expected = status.Text;
                Assert.IsTrue(expected?.StartsWith("Couldn't open missing.txt:", StringComparison.Ordinal) == true);
            }
            else if (newerStatus == "uncommitted")
            {
                KeyInput.Send(window.FindControl<DocumentSurface>("Diff")!, "\\rl");
                expected = status.Text;
                Assert.AreEqual("This pull request's checkout has no uncommitted changes.", expected);
            }
            releaseResumedGate.SetResult();
            await IdleAsync(window);
            Assert.AreEqual(expected, status.Text, "Resumed work must not overwrite a newer navigation status.");
            var hint = window.FindControl<TextBlock>("ReviewFilesHint")!;
            if (outcome == "failure")
                Assert.AreEqual("Couldn't load changed files.", hint.Text, "A failed resumed load must settle the file set.");
            else
                Assert.IsTrue(window.FindControl<ListBox>("ReviewFiles")!.Items.OfType<ReviewBrowserItem>()
                    .Any(item => item.Path == "app.txt"), "A successful resumed load must display the loaded file.");
        }
        finally
        {
            releaseFirstGate.TrySetResult();
            releaseResumedGate.TrySetResult();
            await IdleAsync(window);
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ManualRefreshDoesNotDiscardCachedReviewOnWorkspaceSwitch() => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"manual-refresh-cache-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var first = new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]);
        var pins = new WorkspaceRecord(Guid.NewGuid(), "Pins", []);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(first).AddWorkspace(pins));
        }

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout, ListedHead = '3' };
        var window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            var request = window.FindControl<ListBox>("ItemTabs")!.Items.OfType<PullRequest>().Single();
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []), request);
            await IdleAsync(window);
            review.HoldNextPullRequestList(waiting, release);
            var refresh = window.GetVisualDescendants().OfType<Button>()
                .Single(item => ToolTip.GetTip(item) as string == "Refresh workspace items");
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForSignal(waiting.Task);

            rail.SelectedIndex = 1;
            await WaitFor(() => title.Text == "Pins", window);
            rail.SelectedIndex = 0;
            await WaitFor(() => title.Text == "Main"
                && window.FindControl<ListBox>("ReviewFiles")!.Items.OfType<ReviewBrowserItem>().Any(item => item.Path == "app.txt"), window);
            Assert.IsTrue(window.FindControl<Grid>("DiffPane")!.IsVisible, "Returning must restore the open review.");
        }
        finally
        {
            release.TrySetResult();
            await IdleAsync(window);
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ManualRefreshKeepsPendingStartupListingFromCachingStaleReview() => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"startup-refresh-cache-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var first = new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]);
        var pins = new WorkspaceRecord(Guid.NewGuid(), "Pins", []);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(first).AddWorkspace(pins));
        }
        using (var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db")))
            cache.Save(checkout, new(checkout, "origin", repository,
                [new PullRequest(42, "Cached A", "dev", false) { Repository = repository, HeadCommit = new string('2', 40) }], [])
                { RepositoryIdentity = FixtureIdentity(repository) },
                DateTimeOffset.UtcNow);

        var startupWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStartup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout, ListedHead = '3' };
        var window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        review.HoldNextPullRequestList(startupWaiting, releaseStartup);
        window.Show();
        try
        {
            await WaitForSignal(startupWaiting.Task);
            var startup = window.PrimaryListingTask!;
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            var request = tabs.Items.OfType<PullRequest>().Single();
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []), request);
            await WaitFor(() => window.FindControl<ListBox>("ReviewFiles")!.Items.OfType<ReviewBrowserItem>()
                .Any(item => item.Path == "app.txt"), window);

            review.HoldNextPullRequestList(refreshWaiting, releaseRefresh);
            var refresh = window.GetVisualDescendants().OfType<Button>()
                .Single(item => ToolTip.GetTip(item) as string == "Refresh workspace items");
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForSignal(refreshWaiting.Task);
            var manualRefresh = window.PrimaryListingTask!;

            rail.SelectedIndex = 1;
            await WaitFor(() => title.Text == "Pins", window);
            releaseStartup.SetResult();
            releaseRefresh.SetResult();
            await WaitForSignal(startup);
            await WaitForSignal(manualRefresh);
            rail.SelectedIndex = 0;
            await WaitFor(() => title.Text == "Main", window);
            await WaitFor(() => tabs.Items.OfType<PullRequest>().SingleOrDefault()?.Title == "Iterate", window);
            Assert.IsFalse(window.FindControl<ListBox>("ReviewFiles")!.Items.OfType<ReviewBrowserItem>()
                .Any(item => item.Path == "app.txt"), "An unfinished startup listing must not cache its open review.");
        }
        finally
        {
            releaseStartup.TrySetResult();
            releaseRefresh.TrySetResult();
            await IdleAsync(window);
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task OpeningAnotherWorkspaceDoesNotBlockCachedReviewSnapshot() => s_session.Dispatch<bool>(async () =>
    {
        const string mainRepository = "github.com/org/main";
        var mainCheckout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"cached-main-{Guid.NewGuid():N}")).FullName;
        var betaCheckout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"opening-beta-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(mainCheckout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", mainCheckout, GitHubId: 101));
        (catalog, var beta) = catalog.AddRepository(new(Guid.NewGuid(), "github.com", "org", "beta", betaCheckout, GitHubId: 110));
        var mainWorkspace = new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]);
        var betaWorkspace = new WorkspaceRecord(Guid.NewGuid(), "Beta", [WorkspaceItem.ForRepository(beta.Id)]);
        var pins = new WorkspaceRecord(Guid.NewGuid(), "Pins", []);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(mainWorkspace).AddWorkspace(betaWorkspace).AddWorkspace(pins));
        }

        var mainReview = new MovingPullRequest { Checkout = mainCheckout, ListedHead = '3' };
        var betaReview = new MovingPullRequest { Checkout = betaCheckout, ListedHead = '3' };
        var betaWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBeta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        betaReview.HoldNextPullRequestList(betaWaiting, releaseBeta);
        var mainService = mainReview.Service();
        var betaService = betaReview.Service();
        var service = FixtureService((directory, program, args, token) =>
            WorkspaceStore.PathComparer.Equals(directory, betaCheckout) && program == "git"
                && args is ["remote", "get-url", "origin"]
                ? Task.FromResult("https://github.com/org/beta.git\n")
            : WorkspaceStore.PathComparer.Equals(directory, betaCheckout)
                ? betaService.Run(directory, program, args, token)
                : mainService.Run(directory, program, args, token));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            var request = window.FindControl<ListBox>("ItemTabs")!.Items.OfType<PullRequest>().Single();
            await OpenFixturePullRequestAsync(window, new(mainCheckout, "origin", mainRepository, [], []), request);
            await IdleAsync(window);

            rail.SelectedIndex = 2;
            await WaitFor(() => title.Text == "Pins", window);
            rail.SelectedIndex = 0;
            await WaitFor(() => title.Text == "Main"
                && window.FindControl<ListBox>("ReviewFiles")!.Items.OfType<ReviewBrowserItem>().Any(item => item.Path == "app.txt"), window);

            rail.SelectedIndex = 1;
            await WaitForSignal(betaWaiting.Task);
            rail.SelectedIndex = 0;
            await WaitFor(() => title.Text == "Main"
                && window.FindControl<ListBox>("ReviewFiles")!.Items.OfType<ReviewBrowserItem>().Any(item => item.Path == "app.txt"), window);

            request = window.FindControl<ListBox>("ItemTabs")!.Items.OfType<PullRequest>().Single();
            await OpenFixturePullRequestAsync(window, new(mainCheckout, "origin", mainRepository, [], []), request);
            var files = window.FindControl<ListBox>("ReviewFiles")!;
            files.SelectedItem = files.Items.OfType<ReviewBrowserItem>().Single(item => item.Path == "app.txt");
            KeyInput.Send(files, "\\rm");
            Assert.AreEqual("Marked app.txt viewed.", window.FindControl<TextBlock>("Status")!.Text);

            rail.SelectedIndex = 2;
            await WaitFor(() => title.Text == "Pins", window);
            releaseBeta.SetResult();
            await IdleAsync(window);
            rail.SelectedIndex = 0;
            await WaitFor(() => title.Text == "Main"
                && window.FindControl<ListBox>("ReviewFiles")!.Items.OfType<ReviewBrowserItem>().Any(item => item.Path == "app.txt"), window);
            Assert.IsTrue(window.FindControl<ListBox>("ReviewFiles")!.Items.OfType<ReviewBrowserItem>()
                .Single(item => item.Path == "app.txt").IsViewed,
                "Switching away while another workspace is still opening must cache the newly opened document state.");
        }
        finally
        {
            releaseBeta.TrySetResult();
            await IdleAsync(window);
            await CloseAsync(window);
            Directory.Delete(mainCheckout, recursive: true);
            Directory.Delete(betaCheckout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task FailedListingRefreshDoesNotReplaceViewedStatus() => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"failed-refresh-status-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout, ListedHead = '3' };
        var window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var request = window.FindControl<ListBox>("ItemTabs")!.Items.OfType<PullRequest>().Single();
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []), request);
            await IdleAsync(window);
            review.HoldNextPullRequestList(waiting, release, new IOException("Gated list failed"));
            var refresh = window.GetVisualDescendants().OfType<Button>()
                .Single(item => ToolTip.GetTip(item) as string == "Refresh workspace items");
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForSignal(waiting.Task);

            var files = window.FindControl<ListBox>("ReviewFiles")!;
            files.SelectedItem = files.Items.OfType<ReviewBrowserItem>().Single(item => item.Path == "app.txt");
            KeyInput.Send(files, "\\rm");
            var status = window.FindControl<TextBlock>("Status")!;
            Assert.AreEqual("Marked app.txt viewed.", status.Text);
            release.SetResult();
            await IdleAsync(window);
            Assert.AreEqual("Marked app.txt viewed.", status.Text);
        }
        finally
        {
            release.TrySetResult();
            await IdleAsync(window);
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task ReturningToPendingIssueAfterPinIsSupersededRestoresLoadStatus(bool fail) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"issue-return-after-pin-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        var issueWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseIssue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout, HasIssue = true };
        var inner = review.Service();
        var service = FixtureService((directory, program, args, token) =>
            program == "gh" && args is ["issue", "view", "7", ..] ? LoadIssue()
                : program == "gh" && args is ["issue", "view", "8", ..]
                    ? Task.FromResult("""{"number":8,"title":"Pinned","body":"Text","state":"OPEN","author":{"login":"dev"}}""")
                    : inner.Run(directory, program, args, token));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await IdleAsync(window);
            var openingIssue = window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await WaitForSignal(issueWaiting.Task);
            Assert.IsTrue(window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!
                .FocusPane(ReviewWindow.Panes.Issue));

            var pin = await window.SetWorkspaceItemAsync(workspace.Id,
                window.DescribeItem(new Issue(8, "Pinned", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })!, include: true, pin: true);
            StringAssert.StartsWith(pin, "Pinned");
            Assert.AreEqual(pin, window.FindControl<TextBlock>("Status")!.Text);

            await OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await IdleAsync(window);
            Assert.IsFalse(string.Equals(pin, window.FindControl<TextBlock>("Status")!.Text, StringComparison.Ordinal));
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            Assert.AreEqual("Loading issue #7...", window.FindControl<TextBlock>("Status")!.Text);

            releaseIssue.SetResult();
            await WaitForSignal(openingIssue);
            await IdleAsync(window);
            var status = window.FindControl<TextBlock>("Status")!.Text;
            StringAssert.Contains(status, fail ? "Issue unavailable" : "Issue #7 ·");
            Assert.IsFalse(status.StartsWith("Loading issue", StringComparison.Ordinal));
        }
        finally
        {
            releaseIssue.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;

        async Task<string> LoadIssue()
        {
            issueWaiting.TrySetResult();
            await releaseIssue.Task.WaitAsync(TestContext.CancellationToken);
            if (fail)
                throw new CommandException("Issue unavailable");
            return """{"number":7,"title":"Loaded","body":"Text","state":"OPEN","author":{"login":"dev"}}""";
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task PinAfterNavigationKeepsItsEffectsAndNewerStatus(bool fail) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/docs";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"pin-navigation-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, docs) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "docs", checkout, GitHubId: 102));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Docs", [WorkspaceItem.ForRepository(docs.Id)]);
        catalog = catalog.AddWorkspace(workspace);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog);
        }

        var linkedWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLinked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detailsWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDetails = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(checkout),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/docs.git\n"),
            ("gh", ["pr", "list", ..]) => Task.FromResult("""[{"number":42,"title":"Review","author":{"login":"dev"}}]"""),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["pr", "view", ..]) when args.Contains("closingIssuesReferences") => Linked(),
            ("gh", ["pr", "view", ..]) => Details(),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var request = new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) };
            var pin = window.SetWorkspaceItemAsync(workspace.Id, window.DescribeItem(request)!, include: true, pin: true);
            await WaitForSignal(linkedWaiting.Task);
            if (fail)
            {
                using var other = new WorkspaceCatalogStore(database);
                var changed = other.Load().AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Other", []));
                other.Save(changed);
            }

            var otherRequest = new PullRequest(7, "Other", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) };
            var opening = OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []), otherRequest);
            await WaitForSignal(detailsWaiting.Task);
            var status = window.FindControl<TextBlock>("Status")!;
            var newerStatus = status.Text;
            releaseLinked.SetResult();
            var outcome = await WaitForSignal(pin);
            StringAssert.StartsWith(outcome, fail ? "Couldn't update" : "Pinned");
            Assert.AreEqual(newerStatus, status.Text);
            if (!fail)
            {
                await WaitFor(() => window.FindControl<ListBox>("ItemTabs")!.Items.OfType<PullRequest>()
                    .Any(item => item.Number == 42), window);
                using var saved = new WorkspaceCatalogStore(database);
                Assert.IsTrue(saved.Load().Workspaces.Single().Items.Any(item => item.Kind == WorkspaceItemKind.PullRequest && item.Number == 42));
            }
            releaseDetails.SetResult();
            await WaitForSignal(opening);
        }
        finally
        {
            releaseLinked.TrySetResult();
            releaseDetails.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;

        async Task<string> Linked()
        {
            linkedWaiting.SetResult();
            await releaseLinked.Task.WaitAsync(TestContext.CancellationToken);
            return """{"closingIssuesReferences":[]}""";
        }
        async Task<string> Details()
        {
            detailsWaiting.SetResult();
            await releaseDetails.Task.WaitAsync(TestContext.CancellationToken);
            throw new CommandException("Details unavailable");
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task ReopeningActiveOverviewKeepsPendingInitialDiffStatus(bool fail) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateTempSubdirectory("overview-no-op-status-").FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)])));
        }

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout };
        review.HoldNextPullRequestDiff(waiting, release, fail ? new IOException("Initial diff failed") : null);
        var window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var opening = OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await WaitForSignal(waiting.Task);
            var files = window.FindControl<ListBox>("ReviewFiles")!;
            files.SelectedItem = files.Items.OfType<ReviewBrowserItem>().Single(item => item.IsOverview);
            KeyInput.Send(files, "<CR>");

            var status = window.FindControl<TextBlock>("Status")!;
            Assert.AreEqual("Loading pull request #42...", status.Text);
            release.SetResult();
            await WaitForSignal(opening);
            await IdleAsync(window);
            if (fail)
                StringAssert.Contains(status.Text, "Initial diff failed");
            else
                Assert.IsTrue(status.Text?.Contains("1 changed files", StringComparison.Ordinal) == true
                    || status.Text?.Contains("GitHub patch", StringComparison.Ordinal) == true,
                    $"Unexpected success status: {status.Text}");
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("whole", false, "none")]
    [DataRow("whole", true, "none")]
    [DataRow("selected-whole", false, "none")]
    [DataRow("selected-whole", true, "none")]
    [DataRow("selected-iteration", false, "none")]
    [DataRow("selected-iteration", true, "none")]
    [DataRow("whole", false, "after")]
    [DataRow("whole", true, "after")]
    [DataRow("selected-whole", false, "after")]
    [DataRow("selected-whole", true, "after")]
    [DataRow("selected-iteration", false, "after")]
    [DataRow("selected-iteration", true, "after")]
    [DataRow("whole", false, "before")]
    [DataRow("whole", true, "before")]
    [DataRow("selected-whole", false, "before")]
    [DataRow("selected-whole", true, "before")]
    [DataRow("selected-iteration", false, "before")]
    [DataRow("selected-iteration", true, "before")]
    public Task ReturningToPendingReviewRefreshRestoresStatus(string stage, bool fail, string noticeTiming) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateTempSubdirectory("review-refresh-return-").FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)])));
        }

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout, HasIssue = true };
        var window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await IdleAsync(window);
            if (stage != "whole")
            {
                var selection = MovingPullRequest.IterationButtons(window)[0];
                await Click(selection, () => MovingPullRequest.Files(window).Contains("a1.txt"));
            }
            if (stage == "selected-iteration")
                review.HoldNextIterationDiff(waiting, release, fail ? new IOException("Refresh failed") : null);
            else
                review.HoldNextPullRequestDiff(waiting, release, fail ? new IOException("Refresh failed") : null);

            var refresh = window.RefreshCurrentReviewFilesAsync();
            await WaitForSignal(waiting.Task);
            var status = window.FindControl<TextBlock>("Status")!;
            const string notice = "Review files are read-only. Press \\rt to edit them again.";
            if (noticeTiming == "before")
            {
                KeyInput.Send(window.FindControl<DocumentSurface>("Diff")!, "\\rt");
                Assert.AreEqual(notice, status.Text);
            }
            await window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            if (noticeTiming == "after")
            {
                KeyInput.Send(window.FindControl<DocumentSurface>("Diff")!, "\\rt");
                Assert.AreEqual(notice, status.Text);
            }

            release.SetResult();
            await WaitForSignal(refresh);
            await IdleAsync(window);
            if (noticeTiming == "after")
                Assert.AreEqual(notice, status.Text);
            else
                StringAssert.Contains(status.Text, fail ? "Refresh failed" : "1 changed files");
            if (!fail)
                CollectionAssert.Contains(MovingPullRequest.Files(window), stage == "selected-whole" ? "a1.txt" : "app.txt");
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task SelectedIterationRefreshKeepsNewerReviewKeyStatus() => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateTempSubdirectory("iteration-refresh-status-").FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)])));
        }

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout };
        var window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await IdleAsync(window);
            var selection = MovingPullRequest.IterationButtons(window)[0];
            await Click(selection, () => MovingPullRequest.Files(window).Contains("a1.txt"));

            review.HoldNextPullRequestDiff(waiting, release);
            var refresh = window.RefreshCurrentReviewFilesAsync();
            await WaitForSignal(waiting.Task);
            KeyInput.Send(window.FindControl<DocumentSurface>("Diff")!, "\\rt");
            const string notice = "Review files are read-only. Press \\rt to edit them again.";
            Assert.AreEqual(notice, window.FindControl<TextBlock>("Status")!.Text);

            release.SetResult();
            await WaitForSignal(refresh);
            await IdleAsync(window);
            CollectionAssert.Contains(MovingPullRequest.Files(window), "a1.txt");
            Assert.IsTrue(MovingPullRequest.Checked(window)[0]);
            Assert.AreEqual(notice, window.FindControl<TextBlock>("Status")!.Text);
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task PendingGoToKeepsNewerReviewKeyStatus(bool fail) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateTempSubdirectory("goto-review-key-status-").FullName;
        var file = Path.Combine(checkout, "target.txt");
        File.WriteAllText(file, "target");
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)])));
        }

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new ReviewWindow(null, new MovingPullRequest { Checkout = checkout }.Service(),
            new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.BeforeGoToRead = async () =>
        {
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
        };
        window.Show();
        try
        {
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) });
            await IdleAsync(window);
            var opening = window.OpenCheckoutFileAsync(checkout, "target.txt");
            await WaitForSignal(waiting.Task);
            KeyInput.Send(window.FindControl<DocumentSurface>("Diff")!, "\\rd");
            const string notice = "No review started.";
            Assert.AreEqual(notice, window.FindControl<TextBlock>("Status")!.Text);

            if (fail)
                File.Delete(file);
            release.SetResult();
            await WaitForSignal(opening);
            await IdleAsync(window);
            if (!fail)
                Assert.AreEqual("target", window.FindControl<DocumentSurface>("Diff")!.Blocks.OfType<CodeBlock>()
                    .Single().Document.Text);
            Assert.AreEqual(notice, window.FindControl<TextBlock>("Status")!.Text);
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task PendingPinDoesNotReplaceNewerReviewKeyStatus() => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"pin-status-authority-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        var linkedWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLinked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout, ListedHead = '3' };
        var inner = review.Service();
        var service = FixtureService((directory, program, args, token) =>
            program == "gh" && args is ["pr", "view", "7", ..] && args.Contains("closingIssuesReferences") ? LoadLinked()
                : program == "gh" && args is ["pr", "view", "7", ..]
                    ? Task.FromResult("""{"number":7,"title":"Pinned","author":{"login":"dev"},"isDraft":false,"state":"OPEN"}""")
                : inner.Run(directory, program, args, token));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var request = window.FindControl<ListBox>("ItemTabs")!.Items.OfType<PullRequest>().Single();
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", repository, [], []), request);
            await IdleAsync(window);

            var pin = window.SetWorkspaceItemAsync(workspace.Id,
                window.DescribeItem(new PullRequest(7, "Pinned", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })!,
                include: true, pin: true);
            await WaitForSignal(linkedWaiting.Task);
            var diff = window.FindControl<DocumentSurface>("Diff")!;
            KeyInput.Send(diff, "\\rt");
            var status = window.FindControl<TextBlock>("Status")!;
            Assert.AreEqual("Review files are read-only. Press \\rt to edit them again.", status.Text);

            releaseLinked.SetResult();
            StringAssert.StartsWith(await WaitForSignal(pin), "Pinned");
            await IdleAsync(window);
            Assert.AreEqual("Review files are read-only. Press \\rt to edit them again.", status.Text,
                "A pending item change must not replace a newer foreground review-key notice.");
        }
        finally
        {
            releaseLinked.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;

        async Task<string> LoadLinked()
        {
            linkedWaiting.TrySetResult();
            await releaseLinked.Task.WaitAsync(TestContext.CancellationToken);
            return """{"issues":[]}""";
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task PinFromNewRepositoryDoesNotReplaceNewerGoToFailure() => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateTempSubdirectory("pin-new-repository-status-").FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", []);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        var linkedWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLinked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new MovingPullRequest { Checkout = checkout }.Service();
        var service = FixtureService((directory, program, args, token) =>
            program == "gh" && args is ["pr", "view", "7", ..] && args.Contains("closingIssuesReferences") ? LoadLinked()
                : program == "gh" && args is ["pr", "view", "7", ..]
                    ? Task.FromResult("""{"number":7,"title":"Pinned","author":{"login":"dev"},"isDraft":false,"state":"OPEN"}""")
                : inner.Run(directory, program, args, token));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var pin = window.SetWorkspaceItemAsync(workspace.Id,
                window.DescribeItem(new PullRequest(7, "Pinned", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })!,
                include: true, pin: true);
            await WaitForSignal(linkedWaiting.Task);

            await window.OpenCheckoutFileAsync(checkout, "missing.txt");
            var status = window.FindControl<TextBlock>("Status")!;
            StringAssert.Contains(status.Text, "Couldn't open missing.txt");
            var goToFailure = status.Text;

            releaseLinked.SetResult();
            var pinResult = await WaitForSignal(pin);
            Assert.AreEqual("Pinned pull request #7 to Main.", pinResult);
            await IdleAsync(window);
            Assert.AreEqual(goToFailure, status.Text,
                "Pinning a repository that changes the workspace source must not reauthorize its notice over newer navigation.");
            using var saved = new WorkspaceCatalogStore(database);
            var savedWorkspace = saved.Load().Workspaces.Single();
            Assert.IsTrue(savedWorkspace.Items.Any(item => item.Kind == WorkspaceItemKind.Repository && item.RepositoryId == main.Id));
            Assert.IsTrue(savedWorkspace.Items.Any(item =>
                item.Kind == WorkspaceItemKind.PullRequest && item.RepositoryId == main.Id && item.Number == 7));
        }
        finally
        {
            releaseLinked.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;

        async Task<string> LoadLinked()
        {
            linkedWaiting.TrySetResult();
            await releaseLinked.Task.WaitAsync(TestContext.CancellationToken);
            return """{"closingIssuesReferences":[]}""";
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task QueuedPinDoesNotReplaceStatusAfterWorkspaceSwitch() => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Directory.CreateTempSubdirectory("queued-pin-status-").FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var primary = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]);
        var pins = new WorkspaceRecord(Guid.NewGuid(), "Pins", [WorkspaceItem.ForRepository(main.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(primary).AddWorkspace(pins));
        }

        var linkedWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLinked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new MovingPullRequest { Checkout = checkout }.Service();
        var service = FixtureService((directory, program, args, token) =>
            program == "gh" && args is ["pr", "view", "8", ..] && args.Contains("closingIssuesReferences") ? LoadFirstLinks()
                : program == "gh" && args is ["pr", "view", "8", ..]
                    ? Task.FromResult("""{"number":8,"title":"First","author":{"login":"dev"},"isDraft":false,"state":"OPEN"}""")
                : program == "gh" && args is ["pr", "view", "7", .., "closingIssuesReferences"]
                    ? Task.FromResult("""{"closingIssuesReferences":[]}""")
                : program == "gh" && args is ["pr", "view", "7", ..]
                    ? Task.FromResult("""{"number":7,"title":"Queued","author":{"login":"dev"},"isDraft":false,"state":"OPEN"}""")
                : inner.Run(directory, program, args, token));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            var beforeFirst = window.CatalogEditsForTesting;
            var first = window.SetWorkspaceItemAsync(primary.Id,
                window.DescribeItem(new PullRequest(8, "First", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })!,
                include: true, pin: true);
            await WaitForSignal(linkedWaiting.Task);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            releaseLinked.SetResult();
            await WaitFor(() => !ReferenceEquals(beforeFirst, window.CatalogEditsForTesting), window);
            var firstSave = window.CatalogEditsForTesting;
            Assert.IsFalse(firstSave.IsCompleted);
            var queued = window.SetWorkspaceItemAsync(primary.Id,
                window.DescribeItem(new PullRequest(7, "Queued", "dev", false) { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })!,
                include: true, pin: true);
            await WaitFor(() => !ReferenceEquals(firstSave, window.CatalogEditsForTesting), window);
            Assert.IsFalse(queued.IsCompleted);

            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            rail.SelectedIndex = 1;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            await WaitFor(() => title.Text == "Pins", window);
            await WaitForSignal(window.PrimaryListingTask!);
            var status = window.FindControl<TextBlock>("Status")!;
            var pinsStatus = status.Text;

            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            StringAssert.StartsWith(await WaitForSignal(first), "Pinned pull request #8 to Main.");
            var queuedResult = await WaitForSignal(queued);
            StringAssert.StartsWith(queuedResult, "Pinned pull request #7 to Main.");
            await IdleAsync(window);

            Assert.AreEqual("Pins", title.Text);
            Assert.AreEqual(pinsStatus, status.Text,
                "A queued pin invoked before switching workspaces must not publish its old workspace notice afterward.");
            using var saved = new WorkspaceCatalogStore(database);
            Assert.IsTrue(saved.Load().Workspaces.Single(workspace => workspace.Id == primary.Id).Items.Any(item =>
                item.Kind == WorkspaceItemKind.PullRequest && item.RepositoryId == main.Id && item.Number == 7));
        }
        finally
        {
            releaseLinked.TrySetResult();
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
            blocker.Dispose();
            Directory.Delete(checkout, recursive: true);
        }
        return true;

        async Task<string> LoadFirstLinks()
        {
            linkedWaiting.TrySetResult();
            await releaseLinked.Task.WaitAsync(TestContext.CancellationToken);
            return """{"closingIssuesReferences":[]}""";
        }
    }, TestContext.CancellationToken);
}
