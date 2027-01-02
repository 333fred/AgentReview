using AgentReview.Core;
using AgentReview.Core.Layout;
using AgentReview.Desktop.Editor;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    [TestMethod]
    [DataRow("listing", false)]
    [DataRow("listing", true)]
    [DataRow("pin", false)]
    [DataRow("pin", true)]
    public Task CloseCoordinatesMetadataCacheReads(string path, bool heldInStore) => s_session.Dispatch<bool>(async () =>
    {
        const string slug = "github.com/org/cache";
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "cache", GitHubId: 103));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(repository.Id)]);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(catalog.AddWorkspace(workspace));
        }
        var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db"));
        cache.SaveDetails(slug, [], [new Issue(88, "Cached", "dev", []) { Repository = slug }]);
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), metadataCache: cache,
            sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDelayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseHeld = new ManualResetEventSlim();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        if (path == "listing")
            ArmRead();
        window.Show();
        try
        {
            Task<string?>? pin = null;
            if (path == "pin")
            {
                await IdleAsync(window);
                ArmRead();
                blocker.ExecuteForTesting("BEGIN IMMEDIATE");
                transaction = true;
                var target = new ReviewWindow.ItemTarget(WorkspaceItem.ForIssue(repository.Id, 7), repository.Id,
                    "issue #7", "Issue", ReviewWindow.LoadOrigin.Ordinary);
                pin = window.SetWorkspaceItemAsync(workspace.Id, target, include: true, pin: true);
                Assert.IsFalse(pin.IsCompleted);
            }
            else
                await WaitForSignal(waiting.Task);

            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            window.Close();
            if (transaction)
            {
                blocker.ExecuteForTesting("COMMIT");
                transaction = false;
                Assert.AreEqual("Pinned issue #7 to Main.", await WaitForSignal(pin!));
                await WaitForSignal(waiting.Task);
            }
            if (heldInStore)
            {
                var responsive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Dispatcher.UIThread.Post(() => responsive.TrySetResult());
                await WaitForSignal(responsive.Task);
                Assert.IsFalse(closed.Task.IsCompleted);
                releaseHeld.Set();
                await WaitForSignal(closed.Task);
            }
            else
            {
                await WaitForSignal(closed.Task);
                releaseDelayed.SetResult();
            }
            await IdleAsync(window);
            if (pin is not null)
            {
                using var saved = new WorkspaceCatalogStore(database);
                Assert.IsTrue(saved.Load().Workspaces.Single().Items
                    .Any(item => item.Kind == WorkspaceItemKind.Issue && item.Number == 7));
            }
        }
        finally
        {
            releaseDelayed.TrySetResult();
            releaseHeld.Set();
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            if (window.IsVisible)
                await CloseAsync(window);
        }
        return true;

        void ArmRead()
        {
            if (heldInStore)
            {
                cache.BeforeReadForTesting = () =>
                {
                    waiting.TrySetResult();
                    if (!releaseHeld.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException("Metadata read was not released.");
                };
            }
            else
            {
                window.BeforeCacheReadForTesting = async () =>
                {
                    waiting.TrySetResult();
                    await releaseDelayed.Task.WaitAsync(TestContext.CancellationToken);
                };
            }
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CloseWaitsForAnActiveReviewStateReadWithoutBlockingUi() => s_session.Dispatch<bool>(async () =>
    {
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"close-reader-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(repository.Id)])));
        }
        var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
        state.SetSeenHead("github.com/101", 42, "old");
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var review = new MovingPullRequest { Checkout = checkout };
        var window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database), reviewState: state,
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.BeforeReviewStateRead = () =>
        {
            state.BeforeLoadForTesting = () =>
            {
                waiting.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("Review state read was not released.");
            };
            return Task.CompletedTask;
        };
        window.Show();
        try
        {
            await IdleAsync(window);
            var opening = OpenFixturePullRequestAsync(window, new(checkout, "origin", "github.com/org/main", [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = "github.com/org/main" });
            await WaitForSignal(waiting.Task);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            window.Close();
            var responsive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Dispatcher.UIThread.Post(() => responsive.TrySetResult());
            await WaitForSignal(responsive.Task);
            Assert.IsFalse(closed.Task.IsCompleted);
            release.Set();
            await WaitForSignal(closed.Task);
            await WaitForSignal(opening);
            await IdleAsync(window);
        }
        finally
        {
            release.Set();
            if (window.IsVisible)
                await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CloseWhileReviewStateReadWaitsDoesNotUseDisposedStore() => s_session.Dispatch<bool>(async () =>
    {
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"close-state-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(repository.Id)])));
        }
        var readWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = checkout };
        var window = new ReviewWindow(null, review.Service(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.BeforeReviewStateRead = async () =>
        {
            readWaiting.TrySetResult();
            await releaseRead.Task.WaitAsync(TestContext.CancellationToken);
        };
        window.Show();
        try
        {
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", "github.com/org/main", [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = "github.com/org/main" });
            await WaitForSignal(readWaiting.Task);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            window.Close();
            await WaitForSignal(closed.Task);
            releaseRead.SetResult();
            await IdleAsync(window);
        }
        finally
        {
            releaseRead.TrySetResult();
            if (window.IsVisible)
                await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CloseDuringStartupCheckoutLookupStopsBeforeSwitching() => s_session.Dispatch<bool>(async () =>
    {
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"close-startup-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Existing", []);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(new WorkspaceCatalog([], [workspace]));
        }
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = FixtureService(async (_, program, args, _) =>
        {
            if (program == "git" && args is ["rev-parse", "--show-toplevel"])
            {
                waiting.TrySetResult();
                await release.Task.WaitAsync(TestContext.CancellationToken);
                return checkout;
            }
            throw new CommandException($"Unexpected command: {program} {string.Join(' ', args)}");
        });
        var window = new ReviewWindow(checkout, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await WaitForSignal(waiting.Task);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            window.Close();
            await WaitForSignal(closed.Task);
            release.SetResult();
            await IdleAsync(window);
            using var saved = new WorkspaceCatalogStore(database);
            Assert.AreEqual("Existing", saved.Load().Workspaces.Single().Name);
        }
        finally
        {
            release.TrySetResult();
            if (window.IsVisible)
                await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task CloseDuringWorkspaceRemovalDoesNotWaitForLayoutOnUiThread(bool failLayout) => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var layoutDatabase = Path.ChangeExtension(database, ".layouts.db");
        var workspaces = new[] { "A", "B" }.Select(name => new WorkspaceRecord(Guid.NewGuid(), name, [])).ToArray();
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(new WorkspaceCatalog([], workspaces));
        }
        var layouts = new WorkspaceLayoutStore(layoutDatabase);
        layouts.Save(workspaces[1].Id, ReviewWindow.DefaultLayout());
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            sessions: Sessions, layouts: layouts, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        using var watchdogCancel = new CancellationTokenSource();
        Task? watchdog = null;
        try
        {
            await IdleAsync(window);
            layouts.BeforeSaveForTesting = () =>
            {
                waiting.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("Layout save was not released.");
                if (failLayout)
                    throw new IOException("Layout write failed.");
            };
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            dock.Commit(dock.Layout.Equalize());
            Time.Advance(TimeSpan.FromSeconds(1));
            await WaitForSignal(waiting.Task);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var previous = window.CatalogEditsForTesting;
            window.FindControl<Button>("RemoveWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => !ReferenceEquals(previous, window.CatalogEditsForTesting), window);
            var removal = window.CatalogEditsForTesting;
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            window.Close();
            watchdog = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), watchdogCancel.Token);
                    release.Set();
                }
                catch (OperationCanceledException) when (watchdogCancel.IsCancellationRequested)
                {
                }
            });
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(removal);
            Assert.IsFalse(release.IsSet, "Publishing the removal must not wait for the layout store on the UI thread.");
            Assert.IsFalse(closed.Task.IsCompleted);
            using (var saved = new WorkspaceCatalogStore(database))
                Assert.AreEqual("B", saved.Load().Workspaces.Single().Name);
            release.Set();
            if (failLayout)
            {
                await IdleAsync(window);
                Assert.IsFalse(closed.Task.IsCompleted);
                Assert.IsTrue(window.IsVisible);
                Assert.AreEqual("B", window.FindControl<TextBlock>("WorkspaceTitle")!.Text);
                layouts.BeforeSaveForTesting = null;
                await CloseAsync(window);
            }
            else
                await WaitForSignal(closed.Task);
        }
        finally
        {
            release.Set();
            watchdogCancel.Cancel();
            if (watchdog is not null)
                await watchdog;
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            if (window.IsVisible)
                await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("shown")]
    [DataRow("other")]
    [DataRow("duplicate")]
    public Task UnpinSkipsLookupAndPrecedesLaterCatalogEdit(string destination) => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "queue", GitHubId: 104));
        WorkspaceRecord Workspace(string name) => new(Guid.NewGuid(), name,
            [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 3)]);
        var main = Workspace("Main");
        var other = Workspace("Other");
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(catalog.AddWorkspace(main).AddWorkspace(other));
            seed.ExecuteForTesting("""
                CREATE TRIGGER require_unpin_before_reorder BEFORE UPDATE OF position ON workspaces
                WHEN (SELECT count(*) FROM workspace_items WHERE kind = 1 AND number = 3) > 1
                BEGIN SELECT RAISE(FAIL, 'unpin must precede reorder'); END;
                """);
        }

        var unexpectedLookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishLookup = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "list", ..]) => Task.FromResult("""
                [{"number":3,"title":"Fix","author":{"login":"dev"},"isDraft":false}]
                """),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["pr", "view", "3", .., "closingIssuesReferences"]) => Lookup(),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            var request = tabs.Items.OfType<PullRequest>().Single(pr => pr.Number == 3);
            tabs.SelectedItem = request;
            if (destination == "duplicate")
            {
                var duplicate = window.SetWorkspaceItemAsync(main.Id, window.DescribeItem(request)!, include: true);
                Assert.IsTrue(duplicate.IsCompleted, "A known duplicate must not require an add lookup.");
                Assert.IsNull(await duplicate);
                Assert.IsFalse(unexpectedLookup.Task.IsCompleted);
                return true;
            }
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var entries = rail.Items.OfType<WorkspaceEntry>().ToDictionary(entry => entry.Name);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var before = window.CatalogEditsForTesting;
            if (destination == "shown")
                KeyInput.Send(tabs, ",p");
            else
            {
                var menu = window.BuildItemMenu(window.DescribeItem(request)!, pinnable: true, request)
                    .OfType<MenuItem>().Single(item => Equals(item.Header, "Add to workspace"));
                menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Other"))
                    .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            }
            var unpin = window.CatalogEditsForTesting;
            Assert.AreNotSame(before, unpin, "Removal must enter the queue synchronously.");
            Assert.IsFalse(unpin.IsCompleted);
            Assert.IsFalse(unexpectedLookup.Task.IsCompleted);

            var reorder = window.MoveWorkspaceAsync(entries["Other"], entries["Main"], after: false);
            Assert.IsFalse(reorder.IsCompleted);
            Assert.AreNotSame(unpin, window.CatalogEditsForTesting);
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(reorder);
            await IdleAsync(window);
            Assert.IsFalse(unexpectedLookup.Task.IsCompleted, "Unpinning must not look up linked issues.");
            using var saved = new WorkspaceCatalogStore(database);
            var committed = saved.Load();
            CollectionAssert.AreEqual(new[] { "Other", "Main" }, committed.Workspaces.Select(entry => entry.Name).ToArray());
            var removedFrom = destination == "shown" ? main.Id : other.Id;
            Assert.IsFalse(committed.Workspaces.Single(entry => entry.Id == removedFrom).Items
                .Any(item => item.Kind == WorkspaceItemKind.PullRequest && item.Number == 3));
            if (destination == "shown")
                Assert.IsFalse(tabs.Items.OfType<PullRequest>().Any(item => item.Number == 3));
            else
            {
                var menu = window.BuildItemMenu(window.DescribeItem(request)!, pinnable: true, request)
                    .OfType<MenuItem>().Single(item => Equals(item.Header, "Add to workspace"));
                Assert.IsFalse(menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Other")).IsChecked);
            }
        }
        finally
        {
            finishLookup.TrySetResult("""{"closingIssuesReferences":[]}""");
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
        }
        return true;

        Task<string> Lookup()
        {
            unexpectedLookup.TrySetResult();
            return finishLookup.Task;
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ReferenceUsesRememberedCheckoutForLinkedIssues() => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("linked-checkout-").FullName;
        var primary = Path.Combine(root, "missing");
        var remembered = Directory.CreateDirectory(Path.Combine(root, "remembered")).FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "queue", primary, GitHubId: 104) { OtherCheckouts = [remembered] });
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(repository.Id)]);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(catalog.AddWorkspace(workspace));
        }
        using (var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db")))
            state.SetCheckout("github.com/104", 3, remembered);

        var linkedDirectory = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = FixtureService((directory, program, args, _) => (program, args) switch
        {
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["api", "--hostname", "github.com", "repos/org/queue/issues/3"]) => Task.FromResult("""
                {"number":3,"title":"Fix","html_url":"https://github.com/org/queue/pull/3","pull_request":{}}
                """),
            ("gh", ["pr", "view", "3", .., "closingIssuesReferences"]) => Linked(directory),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            window.FindControl<Button>("AddWorkspaceItemsButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => window.WorkspaceItemPicker is { IsVisible: true }, window);
            var picker = window.WorkspaceItemPicker!;
            picker.GetVisualDescendants().OfType<TextBox>().Single(control => control.Name == "PickerReference").Text = "org/queue#3";
            picker.GetVisualDescendants().OfType<Button>().Single(control => control.Name == "PickerReferenceAdd")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.AreEqual(remembered, await WaitForSignal(linkedDirectory.Task));
            await IdleAsync(window);
            using var saved = new WorkspaceCatalogStore(database);
            var items = saved.Load().Workspaces.Single().Items;
            Assert.AreEqual(remembered, items.Single(item => item.Kind == WorkspaceItemKind.PullRequest).Checkout);
            Assert.IsTrue(items.Any(item => item.Kind == WorkspaceItemKind.Issue && item.Number == 4));
        }
        finally
        {
            window.WorkspaceItemPicker?.Close();
            await CloseAsync(window);
        }
        return true;

        Task<string> Linked(string directory)
        {
            linkedDirectory.TrySetResult(directory);
            return Task.FromResult("""{"closingIssuesReferences":[{"url":"https://github.com/org/queue/issues/4"}]}""");
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("reorder")]
    [DataRow("toggle")]
    [DataRow("pull-request-toggle")]
    [DataRow("reference")]
    public Task QueuedItemCommandsUseLatestMembershipAndOrder(string command) => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "queue", GitHubId: 104));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForIssue(repository.Id, 1),
             WorkspaceItem.ForIssue(repository.Id, 2), command == "pull-request-toggle"
                 ? WorkspaceItem.ForPullRequest(repository.Id, 3) : WorkspaceItem.ForIssue(repository.Id, 3)]);
        var other = new WorkspaceRecord(Guid.NewGuid(), "Other", []);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(catalog.AddWorkspace(workspace).AddWorkspace(other));
        }

        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["issue", "list", ..]) => Task.FromResult("""
                [{"number":1,"title":"One","author":{"login":"dev"},"labels":[]},
                 {"number":2,"title":"Two","author":{"login":"dev"},"labels":[]},
                 {"number":3,"title":"Three","author":{"login":"dev"},"labels":[]}]
                """),
            ("gh", ["pr", "list", ..]) => Task.FromResult(command == "pull-request-toggle"
                ? """[{"number":3,"title":"Fix","author":{"login":"dev"},"isDraft":false}]""" : "[]"),
            ("gh", ["pr", "view", "3", .., "closingIssuesReferences"]) =>
                Task.FromResult("""{"closingIssuesReferences":[{"url":"https://github.com/org/queue/issues/4"}]}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/queue/issues/3"]) => Task.FromResult("""
                {"number":3,"title":"Three","html_url":"https://github.com/org/queue/issues/3"}
                """),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            tabs.SelectedItem = command == "pull-request-toggle"
                ? tabs.Items.OfType<PullRequest>().Single(request => request.Number == 3)
                : tabs.Items.OfType<Issue>().Single(issue => issue.Number == 3);
            if (command == "reference")
            {
                window.FindControl<Button>("AddWorkspaceItemsButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitFor(() => window.WorkspaceItemPicker is { IsVisible: true }, window);
            }

            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var entries = rail.Items.OfType<WorkspaceEntry>().ToDictionary(entry => entry.Name);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var first = window.MoveWorkspaceAsync(entries["Other"], entries["Main"], after: false);
            Assert.IsFalse(first.IsCompleted);
            var before = window.CatalogEditsForTesting;
            KeyInput.Send(tabs, command == "reorder" ? ",K" : ",p");
            var next = window.CatalogEditsForTesting;
            Assert.AreNotSame(before, next);
            Assert.IsFalse(next.IsCompleted);
            if (command == "reference")
            {
                var picker = window.WorkspaceItemPicker!;
                picker.GetVisualDescendants().OfType<TextBox>().Single(control => control.Name == "PickerReference").Text = "org/queue#3";
                picker.GetVisualDescendants().OfType<Button>().Single(control => control.Name == "PickerReferenceAdd")
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitFor(() => !ReferenceEquals(next, window.CatalogEditsForTesting), window);
            }
            else
            {
                KeyInput.Send(tabs, command == "reorder" ? ",K" : ",p");
                await WaitFor(() => !ReferenceEquals(next, window.CatalogEditsForTesting), window);
            }

            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(first);
            await IdleAsync(window);
            using var saved = new WorkspaceCatalogStore(database);
            if (command == "pull-request-toggle")
            {
                var items = saved.Load().Workspaces.Single(entry => entry.Id == workspace.Id).Items;
                Assert.IsTrue(items.Any(item => item.Kind == WorkspaceItemKind.PullRequest && item.Number == 3));
                Assert.IsTrue(items.Any(item => item.Kind == WorkspaceItemKind.Issue && item.Number == 4));
                return true;
            }
            var expected = command == "reorder" ? new[] { 3, 1, 2 } : new[] { 1, 2, 3 };
            CollectionAssert.AreEqual(expected, saved.Load().Workspaces.Single(entry => entry.Id == workspace.Id).Items
                .Where(item => item.Kind == WorkspaceItemKind.Issue).Select(item => item.Number!.Value).ToArray());
            CollectionAssert.AreEqual(expected, tabs.Items.OfType<Issue>().Select(issue => issue.Number).ToArray());
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            window.WorkspaceItemPicker?.Close();
            await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("duplicate")]
    [DataRow("canceled")]
    public Task UnchangedOrCanceledItemDoesNotStealEarlierStatus(string later) => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", []);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(WorkspaceCatalog.Empty.AddWorkspace(workspace));
        }

        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var target = new ReviewWindow.ItemTarget(WorkspaceItem.ForSession("fixture-chat"), null, "chat", "Chat", ReviewWindow.LoadOrigin.Ordinary);
            var first = window.SetWorkspaceItemAsync(workspace.Id, target, include: true, pin: true);
            Assert.IsFalse(first.IsCompleted);
            Task<string?>? duplicate = null;
            if (later == "duplicate")
            {
                duplicate = window.SetWorkspaceItemAsync(workspace.Id, target, include: true, pin: true);
                Assert.IsFalse(duplicate.IsCompleted);
            }
            else
            {
                await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => window.SetWorkspaceItemAsync(
                    workspace.Id, target, include: true, pin: true, cancellationToken: new CancellationToken(true)));
            }

            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            Assert.AreEqual("Pinned chat to Main.", await WaitForSignal(first));
            if (duplicate is not null)
                Assert.IsNull(await WaitForSignal(duplicate));
            await IdleAsync(window);
            Assert.AreEqual("Pinned chat to Main.", window.FindControl<TextBlock>("Status")!.Text);
            using var saved = new WorkspaceCatalogStore(database);
            Assert.AreEqual(1, saved.Load().Workspaces.Single().Items.Count(item => item.Kind == WorkspaceItemKind.Session));
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task QueuedPinsKeepStatusAndFinalPinState() => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("queued-pins-").FullName;
        var database = Path.Combine(root, "catalog.db");
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForSession("chat-b")]);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(WorkspaceCatalog.Empty.AddWorkspace(workspace));
        }

        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var repositoryId = workspace.Items.Single().RepositoryId;
            var chatA = new ReviewWindow.ItemTarget(
                WorkspaceItem.ForSession("chat-a", repositoryId), repositoryId, "chat a", "Chat A", ReviewWindow.LoadOrigin.Ordinary);
            var chatB = new ReviewWindow.ItemTarget(
                WorkspaceItem.ForSession("chat-b", repositoryId), repositoryId, "chat b", "Chat B", ReviewWindow.LoadOrigin.Ordinary);
            var pinA = window.SetWorkspaceItemAsync(workspace.Id, chatA, include: true, pin: true);
            var unpinB = window.SetWorkspaceItemAsync(workspace.Id, chatB, include: false, pin: true);
            var pinB = window.SetWorkspaceItemAsync(workspace.Id, chatB, include: true, pin: true);
            Assert.IsFalse(pinA.IsCompleted);
            Assert.IsFalse(unpinB.IsCompleted);
            Assert.IsFalse(pinB.IsCompleted);

            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(pinA);
            await WaitForSignal(unpinB);
            await WaitForSignal(pinB);
            await IdleAsync(window);

            string?[] pinned;
            using (var saved = new WorkspaceCatalogStore(database))
                pinned = saved.Load().Workspaces.Single().Items
                    .Where(item => item.Kind == WorkspaceItemKind.Session).Select(item => item.SessionId).ToArray();
            CollectionAssert.AreEquivalent(new[] { "chat-a", "chat-b" }, pinned);
            Assert.AreEqual("Pinned chat b to Main.", window.FindControl<TextBlock>("Status")!.Text);
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
            blocker.Dispose();
            Directory.Delete(root, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task QueuedActiveRemovalShowsFirstRemainingWorkspaceSource() => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("queued-open-").FullName;
        var secondCheckout = Directory.CreateDirectory(Path.Combine(root, "second")).FullName;
        var alternateCheckout = Directory.CreateDirectory(Path.Combine(root, "alternate")).FullName;
        var thirdCheckout = Directory.CreateDirectory(Path.Combine(root, "third")).FullName;
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (catalog, firstRepository) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "first", GitHubId: 105));
        (catalog, var secondRepository) = catalog.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "second", secondCheckout, GitHubId: 106)
                { OtherCheckouts = [alternateCheckout] });
        (catalog, var thirdRepository) = catalog.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "third", thirdCheckout, GitHubId: 107));
        var first = new WorkspaceRecord(Guid.NewGuid(), "First",
            [WorkspaceItem.ForRepository(firstRepository.Id), WorkspaceItem.ForPullRequest(firstRepository.Id, 1)]);
        var secondItem = WorkspaceItem.ForRepository(secondRepository.Id);
        var second = new WorkspaceRecord(Guid.NewGuid(), "Second",
            [secondItem, WorkspaceItem.ForPullRequest(secondRepository.Id, 2)]);
        var third = new WorkspaceRecord(Guid.NewGuid(), "Third", [WorkspaceItem.ForRepository(thirdRepository.Id)]);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(catalog.AddWorkspace(first).AddWorkspace(second).AddWorkspace(third));
        }
        var lists = 0;
        var alternateLists = 0;
        var diffs = 0;
        var diffStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDiff = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = FixtureService((directory, program, args, token) => (program, args) switch
        {
            ("gh", ["pr", "list", "--repo", "github.com/org/first", ..]) =>
                Task.FromResult("""[{"number":1,"title":"First review","author":{"login":"dev"}}]"""),
            ("gh", ["pr", "list", "--repo", "github.com/org/second", ..]) =>
                SecondList(directory),
            ("gh", ["pr", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["pr", "view", "2", ..]) => Task.FromResult("""
                {"number":2,"title":"Second review","author":{"login":"dev"},
                 "baseRefOid":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                 "headRefOid":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                 "baseRefName":"main","headRefName":"topic","state":"OPEN","body":""}
                """),
            ("gh", ["pr", "diff", "2", ..]) => Diff(token),
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(directory),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult(
                WorkspaceStore.PathComparer.Equals(directory, thirdCheckout)
                    ? "https://github.com/org/third.git\n" : "https://github.com/org/second.git\n"),
            ("git", ["worktree", ..]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var saved = window.FindControl<ListBox>("SavedWorkspaces")!;
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            var entries = rail.Items.OfType<WorkspaceEntry>().ToDictionary(entry => entry.Name);
            Assert.AreEqual("github.com/org/first", tabs.Items.OfType<PullRequest>().Single().Repository);

            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var reorder = window.MoveWorkspaceAsync(entries["Second"], entries["First"], after: false);
            Assert.IsFalse(reorder.IsCompleted);
            var firstTail = window.CatalogEditsForTesting;
            var opening = window.AddCheckoutAsync(thirdCheckout);
            await WaitFor(() => !ReferenceEquals(firstTail, window.CatalogEditsForTesting), window);
            var openingTail = window.CatalogEditsForTesting;
            Assert.IsFalse(openingTail.IsCompleted);
            rail.SelectedItem = entries["Second"];
            rail.SelectedItem = entries["First"];
            saved.SelectedItem = saved.Items.OfType<WorkspaceEntry>().Single(entry => entry.Id == first.Id);
            window.FindControl<Button>("RemoveWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var removalTail = window.CatalogEditsForTesting;
            Assert.AreNotSame(openingTail, removalTail);
            Assert.IsFalse(removalTail.IsCompleted);

            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(reorder);
            await WaitForSignal(opening);
            await WaitForSignal(removalTail);
            await IdleAsync(window);

            using var committed = new WorkspaceCatalogStore(database);
            CollectionAssert.AreEqual(new[] { second.Id, third.Id }, committed.Load().Workspaces.Select(item => item.Id).ToArray());
            Assert.AreEqual(second.Id, ((WorkspaceEntry)rail.SelectedItem!).Id);
            Assert.AreEqual("Second", window.FindControl<TextBlock>("WorkspaceTitle")!.Text);
            var review = tabs.Items.OfType<PullRequest>().Single();
            Assert.AreEqual("github.com/org/second", review.Repository);
            Assert.AreEqual("Second review", review.Title);
            var openingReview = OpenFixturePullRequestAsync(window, new(secondCheckout, "origin", "github.com/org/second", [], []), review);
            await WaitForSignal(diffStarted.Task);
            var originalLists = Volatile.Read(ref lists);
            var originalDiffs = Volatile.Read(ref diffs);
            Assert.IsGreaterThan(0, originalLists);
            Assert.IsGreaterThan(0, originalDiffs);
            entries = rail.Items.OfType<WorkspaceEntry>().ToDictionary(entry => entry.Name);
            await window.MoveWorkspaceAsync(entries["Third"], entries["Second"], after: false);
            rail.RaiseEvent(new SelectionChangedEventArgs(SelectingItemsControl.SelectionChangedEvent,
                Array.Empty<object>(), Array.Empty<object>()));
            releaseDiff.TrySetResult("");
            await WaitForSignal(openingReview);
            await IdleAsync(window);
            Assert.AreEqual(second.Id, ((WorkspaceEntry)rail.SelectedItem!).Id);
            var overview = window.FindControl<ReviewOverviewView>("ReviewOverview")!;
            Assert.IsTrue(overview.IsVisible);
            Assert.AreEqual("github.com/org/second", overview.FindControl<SelectableTextBlock>("RepositoryText")!.Text);
            Assert.AreEqual(originalLists, Volatile.Read(ref lists));
            Assert.AreEqual(originalDiffs, Volatile.Read(ref diffs));

            await window.ChangeItemCheckoutAsync(second.Id, secondItem.Id, alternateCheckout);
            await IdleAsync(window);
            Assert.AreEqual(second.Id, ((WorkspaceEntry)rail.SelectedItem!).Id);
            Assert.AreEqual("Alternate review", tabs.Items.OfType<PullRequest>().Single().Title);
            Assert.IsGreaterThan(0, Volatile.Read(ref alternateLists));
        }
        finally
        {
            releaseDiff.TrySetResult("");
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
        }
        return true;

        Task<string> SecondList(string directory)
        {
            Interlocked.Increment(ref lists);
            var alternate = WorkspaceStore.PathComparer.Equals(directory, alternateCheckout);
            if (alternate)
                Interlocked.Increment(ref alternateLists);
            var title = alternate ? "Alternate review" : "Second review";
            return Task.FromResult($$$"""[{"number":2,"title":"{{{title}}}","author":{"login":"dev"}}]""");
        }

        Task<string> Diff(CancellationToken token)
        {
            Interlocked.Increment(ref diffs);
            diffStarted.TrySetResult();
            return releaseDiff.Task.WaitAsync(token);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task QueuedRailCreationKeepsNewerWorkspaceStatusAndDoesNotOpenPicker() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", GitHubId: 101));
        var first = new WorkspaceRecord(Guid.NewGuid(), "First", []);
        var second = new WorkspaceRecord(Guid.NewGuid(), "Second", [WorkspaceItem.ForRepository(repository.Id)]);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(catalog.AddWorkspace(first).AddWorkspace(second));
        }

        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "list", ..]) => Task.FromException<string>(new CommandException("gh: listing failed")),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var createButton = window.FindControl<Button>("CreateWorkspaceButton")!;
            var initialTail = window.CatalogEditsForTesting;
            createButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => !ReferenceEquals(initialTail, window.CatalogEditsForTesting), window);
            var createTail = window.CatalogEditsForTesting;
            Assert.IsFalse(createTail.IsCompleted);

            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            rail.SelectedItem = rail.Items.OfType<WorkspaceEntry>().Single(entry => entry.Id == second.Id);
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Second", window);
            await WaitForSignal(window.PrimaryListingTask!);
            var status = window.FindControl<TextBlock>("Status")!;
            Assert.AreEqual("gh: listing failed", status.Text);

            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitFor(() => window.FindControl<TextBlock>("SettingsStatus")!.Text?.StartsWith(
                "Created New workspace.", StringComparison.Ordinal) == true, window);
            await WaitForSignal(createTail);
            await IdleAsync(window);

            Assert.AreEqual(second.Id, ((WorkspaceEntry)rail.SelectedItem!).Id);
            Assert.AreEqual("Second", window.FindControl<TextBlock>("WorkspaceTitle")!.Text);
            Assert.AreEqual("gh: listing failed", status.Text);
            Assert.IsNull(window.WorkspaceItemPicker);
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            window.WorkspaceItemPicker?.Close();
            await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task SameWorkspaceSelectionEchoDoesNotCancelQueuedRailCreation() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "First", []);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(WorkspaceCatalog.Empty.AddWorkspace(workspace));
        }

        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var initialTail = window.CatalogEditsForTesting;
            window.FindControl<Button>("CreateWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => !ReferenceEquals(initialTail, window.CatalogEditsForTesting), window);
            var createTail = window.CatalogEditsForTesting;
            Assert.IsFalse(createTail.IsCompleted);

            rail.RaiseEvent(new SelectionChangedEventArgs(SelectingItemsControl.SelectionChangedEvent,
                Array.Empty<object>(), Array.Empty<object>()));

            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(createTail);
            await WaitFor(() => window.WorkspaceItemPicker is { IsVisible: true }, window);
            await IdleAsync(window);

            Assert.AreEqual(2, rail.ItemCount);
            Assert.AreNotEqual(workspace.Id, ((WorkspaceEntry)rail.SelectedItem!).Id);
            Assert.AreEqual("New workspace", ((WorkspaceEntry)rail.SelectedItem!).Name);
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            window.WorkspaceItemPicker?.Close();
            await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task QueuedActiveRemovalDoesNotInvalidateLaterRailCreation() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var first = new WorkspaceRecord(Guid.NewGuid(), "First", []);
        var second = new WorkspaceRecord(Guid.NewGuid(), "Second", []);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(WorkspaceCatalog.Empty.AddWorkspace(first).AddWorkspace(second));
        }

        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            Assert.AreEqual(first.Id, ((WorkspaceEntry)rail.SelectedItem!).Id);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;

            var beforeRemoval = window.CatalogEditsForTesting;
            window.FindControl<Button>("RemoveWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => !ReferenceEquals(beforeRemoval, window.CatalogEditsForTesting), window);
            var removal = window.CatalogEditsForTesting;
            Assert.IsFalse(removal.IsCompleted);

            var beforeCreation = window.CatalogEditsForTesting;
            window.FindControl<Button>("CreateWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => !ReferenceEquals(beforeCreation, window.CatalogEditsForTesting), window);
            var creation = window.CatalogEditsForTesting;
            Assert.IsFalse(creation.IsCompleted);

            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(creation);
            await WaitFor(() => window.WorkspaceItemPicker is { IsVisible: true }, window);
            await IdleAsync(window);

            Assert.AreEqual("New workspace", ((WorkspaceEntry)rail.SelectedItem!).Name);
            Assert.AreNotEqual(first.Id, ((WorkspaceEntry)rail.SelectedItem!).Id);
            using var committed = new WorkspaceCatalogStore(database);
            var saved = committed.Load();
            CollectionAssert.AreEqual(new[] { second.Id, ((WorkspaceEntry)rail.SelectedItem!).Id },
                saved.Workspaces.Select(item => item.Id).ToArray());
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            window.WorkspaceItemPicker?.Close();
            await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CreatingWorkspaceFromItemPublishesPrimaryListingFailure() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", GitHubId: 101));
        var existing = new WorkspaceRecord(Guid.NewGuid(), "Existing", []);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(catalog.AddWorkspace(existing));
        }

        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "list", ..]) => Task.FromException<string>(new CommandException("gh: listing failed")),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await IdleAsync(window);
            var target = new ReviewWindow.ItemTarget(
                WorkspaceItem.ForIssue(repository.Id, 3), repository.Id, "issue #3", "From issue", ReviewWindow.LoadOrigin.Ordinary);
            var createdId = await window.CreateWorkspaceAsync(target);
            Assert.IsNotNull(createdId);
            await WaitForSignal(window.PrimaryListingTask!);
            await IdleAsync(window);

            Assert.AreEqual(createdId, ((WorkspaceEntry)window.FindControl<ListBox>("WorkspaceRail")!.SelectedItem!).Id);
            Assert.IsTrue(window.FindControl<TextBlock>("SettingsStatus")!.Text?.StartsWith(
                "Created From issue.", StringComparison.Ordinal) == true);
            Assert.AreEqual("gh: listing failed", window.FindControl<TextBlock>("Status")!.Text);
        }
        finally
        {
            await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task OpeningKnownCheckoutDoesNotOverrideNewerWorkspaceSelection() => s_session.Dispatch<bool>(async () =>
    {
        var checkout = Directory.CreateTempSubdirectory("known-workspace-").FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var first = new WorkspaceRecord(Guid.NewGuid(), "First", [WorkspaceItem.ForRepository(repository.Id)]);
        var second = new WorkspaceRecord(Guid.NewGuid(), "Second", []);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(catalog.AddWorkspace(first).AddWorkspace(second));
        }
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(checkout),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/main.git\n"),
            ("git", ["worktree", ..]) => Task.FromResult(""),
            ("gh", ["pr", "list", ..] or ["issue", "list", ..]) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var entries = rail.Items.OfType<WorkspaceEntry>().ToDictionary(entry => entry.Name);
            rail.SelectedItem = entries["Second"];
            await IdleAsync(window);
            await window.AddCheckoutAsync(checkout);
            await IdleAsync(window);
            Assert.AreEqual(first.Id, ((WorkspaceEntry)rail.SelectedItem!).Id);

            entries = rail.Items.OfType<WorkspaceEntry>().ToDictionary(entry => entry.Name);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var reorder = window.MoveWorkspaceAsync(entries["Second"], entries["First"], after: false);
            var firstTail = window.CatalogEditsForTesting;
            var opening = window.AddCheckoutAsync(checkout);
            await WaitFor(() => !ReferenceEquals(firstTail, window.CatalogEditsForTesting), window);
            Assert.IsFalse(window.CatalogEditsForTesting.IsCompleted);
            rail.SelectedItem = entries["Second"];
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(reorder);
            await WaitForSignal(opening);
            await IdleAsync(window);
            Assert.AreEqual(second.Id, ((WorkspaceEntry)rail.SelectedItem!).Id);
            Assert.AreEqual("Second", window.FindControl<TextBlock>("WorkspaceTitle")!.Text);
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task FailedCloseReconcilesActiveRemovalAcrossLaterQueuedEdit() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (catalog, firstRepository) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "first", GitHubId: 105));
        (catalog, var secondRepository) = catalog.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "second", GitHubId: 106));
        (catalog, var thirdRepository) = catalog.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "third", GitHubId: 107));
        var first = new WorkspaceRecord(Guid.NewGuid(), "First", [WorkspaceItem.ForRepository(firstRepository.Id)]);
        var second = new WorkspaceRecord(Guid.NewGuid(), "Second", [WorkspaceItem.ForRepository(secondRepository.Id)]);
        var third = new WorkspaceRecord(Guid.NewGuid(), "Third",
            [WorkspaceItem.ForRepository(thirdRepository.Id), WorkspaceItem.ForPullRequest(thirdRepository.Id, 3)]);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(catalog.AddWorkspace(first).AddWorkspace(second).AddWorkspace(third));
        }
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "list", "--repo", "github.com/org/third", ..]) =>
                Task.FromResult("""[{"number":3,"title":"Third review","author":{"login":"dev"}}]"""),
            ("gh", ["pr", "list", ..] or ["issue", "list", ..]) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var layouts = new WorkspaceLayoutStore(Path.ChangeExtension(database, ".layouts.db"));
        var layoutWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseLayout = new ManualResetEventSlim();
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, layouts: layouts, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            layouts.BeforeSaveForTesting = () =>
            {
                layoutWaiting.TrySetResult();
                if (!releaseLayout.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("Layout save was not released.");
                throw new IOException("Layout write failed.");
            };
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            dock.Commit(dock.Layout.Equalize());
            Time.Advance(TimeSpan.FromSeconds(1));
            await WaitForSignal(layoutWaiting.Task);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var saved = window.FindControl<ListBox>("SavedWorkspaces")!;
            var entries = rail.Items.OfType<WorkspaceEntry>().ToDictionary(entry => entry.Name);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var reorder = window.MoveWorkspaceAsync(entries["Third"], entries["Second"], after: false);
            var prior = window.CatalogEditsForTesting;
            saved.SelectedItem = saved.Items.OfType<WorkspaceEntry>().Single(entry => entry.Id == first.Id);
            window.FindControl<Button>("RemoveWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.AreNotSame(prior, window.CatalogEditsForTesting);
            prior = window.CatalogEditsForTesting;
            var laterReorder = window.MoveWorkspaceAsync(entries["Second"], entries["Third"], after: false);
            var last = window.CatalogEditsForTesting;
            Assert.AreNotSame(prior, last);
            Assert.IsFalse(last.IsCompleted);
            window.Close();
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(reorder);
            await WaitForSignal(last);
            await WaitForSignal(laterReorder);
            Assert.IsFalse(dock.IsEnabled);
            releaseLayout.Set();
            await IdleAsync(window);
            Assert.IsTrue(window.IsVisible);
            Assert.IsTrue(dock.IsEnabled);
            Assert.AreEqual(third.Id, ((WorkspaceEntry)rail.SelectedItem!).Id);
            Assert.AreEqual("Third", window.FindControl<TextBlock>("WorkspaceTitle")!.Text);
            Assert.AreEqual("github.com/org/third", window.FindControl<ListBox>("ItemTabs")!
                .Items.OfType<PullRequest>().Single().Repository);
            using var committed = new WorkspaceCatalogStore(database);
            CollectionAssert.AreEqual(new[] { second.Id, third.Id }, committed.Load().Workspaces.Select(item => item.Id).ToArray());
        }
        finally
        {
            releaseLayout.Set();
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            layouts.BeforeSaveForTesting = null;
            if (window.IsVisible)
                await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task WaitingEditsPublishTheCurrentWorkspaceSelection() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var workspaces = new[] { "A", "B", "C", "D" }
            .Select(name => new WorkspaceRecord(Guid.NewGuid(), name, [])).ToArray();
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(new WorkspaceCatalog([], workspaces));
        }

        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var entries = rail.Items.OfType<WorkspaceEntry>().ToDictionary(entry => entry.Name);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var first = window.MoveWorkspaceAsync(entries["D"], entries["A"], after: false);
            Assert.IsFalse(first.IsCompleted);
            rail.SelectedItem = entries["C"];
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "C", window);
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(first);
            await IdleAsync(window);
            Assert.AreEqual(workspaces[2].Id, ((WorkspaceEntry)rail.SelectedItem!).Id);
            Assert.AreEqual("C", window.FindControl<TextBlock>("WorkspaceTitle")!.Text);
            using var saved = new WorkspaceCatalogStore(database);
            var actual = saved.Load().Workspaces;
            CollectionAssert.AreEqual(new[] { "D", "A", "B", "C" }, actual.Select(w => w.Name).ToArray());
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task QueuedRenamePreservesNewWorkspaceSelectionAndNameDraft() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var workspaces = new[] { "A", "B", "C" }
            .Select(name => new WorkspaceRecord(Guid.NewGuid(), name, [])).ToArray();
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(new WorkspaceCatalog([], workspaces));
        }

        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            var saved = window.FindControl<ListBox>("SavedWorkspaces")!;
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var entries = saved.Items.OfType<WorkspaceEntry>().ToDictionary(entry => entry.Name);
            saved.SelectedItem = entries["A"];
            var name = window.FindControl<TextBox>("WorkspaceName")!;
            name.Text = "A renamed";
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var prior = window.CatalogEditsForTesting;
            window.FindControl<Button>("RenameWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => !ReferenceEquals(prior, window.CatalogEditsForTesting), window);
            Assert.IsFalse(window.CatalogEditsForTesting.IsCompleted);

            var b = entries["B"];
            rail.SelectedItem = b;
            saved.SelectedItem = b;
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "B", window);
            name.Text = "B unsaved draft";
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await IdleAsync(window);

            Assert.AreEqual(workspaces[1].Id, ((WorkspaceEntry)rail.SelectedItem!).Id);
            Assert.AreEqual(workspaces[1].Id, ((WorkspaceEntry)saved.SelectedItem!).Id);
            Assert.AreEqual("B unsaved draft", name.Text);
            using var committed = new WorkspaceCatalogStore(database);
            Assert.AreEqual("A renamed", committed.Load().Workspaces.Single(workspace => workspace.Id == workspaces[0].Id).Name);
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task QueuedWorkspaceRemovalKeepsNewerSelection() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var workspaces = new[] { "A", "B", "C" }
            .Select(name => new WorkspaceRecord(Guid.NewGuid(), name, [])).ToArray();
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(new WorkspaceCatalog([], workspaces));
        }

        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            var saved = window.FindControl<ListBox>("SavedWorkspaces")!;
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var entries = saved.Items.OfType<WorkspaceEntry>().ToDictionary(entry => entry.Name);
            saved.SelectedItem = entries["B"];
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var prior = window.CatalogEditsForTesting;
            window.FindControl<Button>("RemoveWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => !ReferenceEquals(prior, window.CatalogEditsForTesting), window);
            Assert.IsFalse(window.CatalogEditsForTesting.IsCompleted);

            rail.SelectedItem = entries["C"];
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "C", window);
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await IdleAsync(window);

            Assert.AreEqual(workspaces[2].Id, ((WorkspaceEntry)rail.SelectedItem!).Id);
            Assert.AreEqual(workspaces[2].Id, ((WorkspaceEntry)saved.SelectedItem!).Id);
            Assert.AreEqual("C", window.FindControl<TextBlock>("WorkspaceTitle")!.Text);
            using var committed = new WorkspaceCatalogStore(database);
            Assert.IsFalse(committed.Load().Workspaces.Any(workspace => workspace.Id == workspaces[1].Id));
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task FailedFinishedFilterSaveRestoresCommittedCheckbox() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "fixture", "failed-filter", GitHubId: 109));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 1)]);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(catalog.AddWorkspace(workspace));
            seed.ExecuteForTesting("""
                CREATE TABLE hide_finished_items (
                    workspace_id BLOB PRIMARY KEY NOT NULL REFERENCES workspaces (id) ON DELETE CASCADE
                ) WITHOUT ROWID;
                CREATE TRIGGER reject_finished_filter BEFORE INSERT ON hide_finished_items
                BEGIN SELECT RAISE(FAIL, 'filter rejected'); END;
                """);
        }

        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "list", ..]) => Task.FromResult("""
                [{"number":1,"title":"Finished item","author":{"login":"dev"},"isDraft":false}]
                """),
            ("gh", ["pr", "view", "1", ..]) => Task.FromResult("""
                {"number":1,"title":"Finished item","author":{"login":"dev"},"isDraft":false,"state":"MERGED"}
                """),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await IdleAsync(window);
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            Assert.AreEqual("Finished item", (tabs.Items.Single() as PullRequest)?.Title);
            var filter = window.FindControl<CheckBox>("HideFinishedItems")!;
            filter.IsChecked = true;
            filter.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);

            Assert.IsFalse(filter.IsChecked);
            Assert.IsFalse(window.FindControl<TextBlock>("HiddenItemCount")!.IsVisible);
            Assert.AreEqual("Finished item", (tabs.Items.Single() as PullRequest)?.Title);
            using var committed = new WorkspaceCatalogStore(database);
            Assert.IsFalse(committed.Load().Workspaces.Single().HideFinishedItems);
        }
        finally
        {
            await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ClosingDisablesDockUntilFinalLayoutWriteFinishes() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var layoutDatabase = Path.ChangeExtension(database, ".layouts.db");
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", []);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(new WorkspaceCatalog([], [workspace]));
        }

        var layouts = new WorkspaceLayoutStore(layoutDatabase);
        layouts.Save(workspace.Id, ReviewWindow.DefaultLayout());
        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            sessions: Sessions, layouts: layouts, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceLayoutStore(layoutDatabase);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            var pending = dock.Layout.Equalize();
            dock.Commit(pending);
            blocker.Save(workspace.Id, dock.Layout);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            window.Close();
            var responsive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Dispatcher.UIThread.Post(() => responsive.TrySetResult());
            await WaitForSignal(responsive.Task);

            Assert.IsFalse(dock.IsEnabled);
            Assert.IsFalse(closed.Task.IsCompleted);
            Assert.IsFalse(window.BackgroundWritesForTesting.IsCompleted);
            var before = dock.Layout.ToJson();
            var sidebar = window.FindControl<ToggleButton>("SidebarToggle")!;
            Assert.IsFalse(sidebar.IsEnabled);
            KeyInput.Send(window, "<C-b>");
            KeyInput.Send(window, ",o");
            Assert.AreEqual(before, dock.Layout.ToJson());
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(closed.Task);
            Assert.AreEqual(pending.ToJson(), blocker.Load(workspace.Id)?.ToJson());
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            if (window.IsVisible)
                await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CloseRejectsAnItemStillPreparingAndDrainsAcceptedEdits() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(repository.Id)]);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(catalog.AddWorkspace(workspace));
        }

        var linksWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLinks = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = FixtureService(async (_, program, args, token) =>
        {
            if (program == "gh" && args is ["pr", "view", "7", .., "closingIssuesReferences"])
            {
                linksWaiting.TrySetResult();
                await releaseLinks.Task.WaitAsync(token);
                return """{"closingIssuesReferences":[]}""";
            }
            throw new CommandException($"Unexpected command: {program} {string.Join(' ', args)}");
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var acceptedTarget = new ReviewWindow.ItemTarget(WorkspaceItem.ForSession("fixture-chat"), null, "chat", "Chat", ReviewWindow.LoadOrigin.Ordinary);
            var accepted = window.SetWorkspaceItemAsync(workspace.Id, acceptedTarget, include: true);
            Assert.IsFalse(accepted.IsCompleted);
            var lateTarget = new ReviewWindow.ItemTarget(WorkspaceItem.ForPullRequest(repository.Id, 7), repository.Id,
                "pull request #7", "Review", ReviewWindow.LoadOrigin.Ordinary);
            var late = window.SetWorkspaceItemAsync(workspace.Id, lateTarget, include: true);
            await WaitForSignal(linksWaiting.Task);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            window.Close();
            releaseLinks.SetResult();
            StringAssert.Contains(await WaitForSignal(late), "Workspace settings are not available for editing.");
            Assert.IsFalse(closed.Task.IsCompleted);
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            Assert.AreEqual("Added chat to Main.", await WaitForSignal(accepted));
            await WaitForSignal(closed.Task);
            using var saved = new WorkspaceCatalogStore(database);
            var items = saved.Load().Workspaces.Single().Items;
            Assert.IsTrue(items.Any(item => item.SessionId == "fixture-chat"));
            Assert.IsFalse(items.Any(item => item.Kind == WorkspaceItemKind.PullRequest && item.Number == 7));
        }
        finally
        {
            releaseLinks.TrySetResult();
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            if (window.IsVisible)
                await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public Task CatalogEditsSaveInSubmissionOrder(bool reverse, bool close) => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var workspaces = new[] { "A", "B", "C", "D" }
            .Select(name => new WorkspaceRecord(Guid.NewGuid(), name, [])).ToArray();
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(new WorkspaceCatalog([], workspaces));
        }

        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var entries = rail.Items.OfType<WorkspaceEntry>().ToDictionary(entry => entry.Name);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var first = window.MoveWorkspaceAsync(entries["D"], entries["A"], after: false);
            var second = reverse
                ? window.MoveWorkspaceAsync(entries["C"], entries["B"], after: false)
                : window.MoveWorkspaceAsync(entries["B"], entries["D"], after: false);
            var third = reverse
                ? window.MoveWorkspaceAsync(entries["B"], entries["D"], after: false)
                : window.MoveWorkspaceAsync(entries["C"], entries["B"], after: false);
            var target = new ReviewWindow.ItemTarget(WorkspaceItem.ForSession("fixture-chat"), null, "chat", "Chat", ReviewWindow.LoadOrigin.Ordinary);
            var pin = window.SetWorkspaceItemAsync(workspaces[0].Id, target, include: true, pin: true);
            Assert.IsFalse(first.IsCompleted);
            Assert.IsFalse(second.IsCompleted);
            Assert.IsFalse(third.IsCompleted);
            Assert.IsFalse(pin.IsCompleted);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            if (close)
            {
                window.Close();
                var responsive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Dispatcher.UIThread.Post(() => responsive.SetResult());
                await WaitForSignal(responsive.Task);
                Assert.IsFalse(closed.Task.IsCompleted);
            }

            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(Task.WhenAll(first, second, third, pin));
            if (close)
                await WaitForSignal(closed.Task);

            var expected = reverse ? new[] { "B", "D", "A", "C" } : ["C", "B", "D", "A"];
            using var saved = new WorkspaceCatalogStore(database);
            var actual = saved.Load().Workspaces;
            CollectionAssert.AreEqual(expected, actual.Select(workspace => workspace.Name).ToArray());
            Assert.IsTrue(actual.Single(workspace => workspace.Id == workspaces[0].Id).Items.Any(item => item.SessionId == "fixture-chat"));
            CollectionAssert.AreEqual(expected, rail.Items.OfType<WorkspaceEntry>().Select(entry => entry.Name).ToArray());
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            if (window.IsVisible)
                await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CatalogSaveFailureDoesNotStopLaterEdits() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var workspaces = new[] { "A", "B", "C" }
            .Select(name => new WorkspaceRecord(Guid.NewGuid(), name, [])).ToArray();
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(new WorkspaceCatalog([], workspaces));
            seed.ExecuteForTesting("""
                CREATE TRIGGER reject_first_move BEFORE UPDATE OF position ON workspaces
                WHEN OLD.name = 'C' AND NEW.position = 0
                BEGIN SELECT RAISE(FAIL, 'first move rejected'); END;
                """);
        }
        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var entries = rail.Items.OfType<WorkspaceEntry>().ToDictionary(entry => entry.Name);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var first = window.MoveWorkspaceAsync(entries["C"], entries["A"], after: false);
            var second = window.MoveWorkspaceAsync(entries["B"], entries["A"], after: false);
            Assert.IsFalse(first.IsCompleted);
            Assert.IsFalse(second.IsCompleted);
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(Task.WhenAll(first, second));
            using var saved = new WorkspaceCatalogStore(database);
            CollectionAssert.AreEqual(new[] { "B", "A", "C" },
                saved.Load().Workspaces.Select(workspace => workspace.Name).ToArray());
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task FailedSaveDuringCloseKeepsWindowOpenAndAcceptsAnotherEdit() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var workspaces = new[] { "A", "B", "C" }
            .Select(name => new WorkspaceRecord(Guid.NewGuid(), name, [])).ToArray();
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(new WorkspaceCatalog([], workspaces));
            seed.ExecuteForTesting("""
                CREATE TRIGGER reject_first_move BEFORE UPDATE OF position ON workspaces
                WHEN OLD.name = 'C' AND NEW.position = 0
                BEGIN SELECT RAISE(FAIL, 'first move rejected'); END;
                """);
        }
        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var entries = rail.Items.OfType<WorkspaceEntry>().ToDictionary(entry => entry.Name);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var first = window.MoveWorkspaceAsync(entries["C"], entries["A"], after: false);
            var closed = false;
            window.Closed += (_, _) => closed = true;
            window.Close();
            Assert.IsFalse(window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!.IsEnabled);
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(first);
            await IdleAsync(window);
            Assert.IsFalse(closed);
            Assert.IsTrue(window.IsVisible);
            Assert.IsTrue(window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!.IsEnabled);
            Assert.IsTrue(window.FindControl<ToggleButton>("SidebarToggle")!.IsEnabled);
            StringAssert.Contains(window.FindControl<TextBlock>("Status")!.Text, "first move rejected");
            await WaitForSignal(window.MoveWorkspaceAsync(entries["B"], entries["A"], after: false));
            using var saved = new WorkspaceCatalogStore(database);
            CollectionAssert.AreEqual(new[] { "B", "A", "C" },
                saved.Load().Workspaces.Select(workspace => workspace.Name).ToArray());
            await CloseAsync(window);
            Assert.IsTrue(closed);
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            if (window.IsVisible)
                await CloseAsync(window);
        }
        return true;
    }, TestContext.CancellationToken);
}
