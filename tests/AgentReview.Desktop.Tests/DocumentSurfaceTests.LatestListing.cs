using AgentReview.Core;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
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
        var (catalog, docs) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "docs", checkout));
        catalog = catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Docs",
            [WorkspaceItem.ForRepository(docs.Id), WorkspaceItem.ForPullRequest(docs.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog);
        }
        using (var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db")))
            state.SetSeenHead(repository, 42, oldHead);
        using (var cache = new MetadataCacheStore(cachePath))
            cache.Save(checkout, new(checkout, "origin", repository,
                [new PullRequest(42, "Cached", "dev", false) { Repository = repository, HeadCommit = oldHead }], []),
                DateTimeOffset.UtcNow);

        var startupWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStartup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listings = 0;
        var service = new ReviewService((directory, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => StartupRoot(),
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
            Assert.AreEqual(newHead, saved.Load(checkout, repository)!.Workspace.PullRequests.Single().HeadCommit);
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
    public Task FailedPinDoesNotReplaceNewerNavigationStatus() => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/docs";
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"pin-navigation-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, docs) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "docs", checkout));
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
        var service = new ReviewService((_, program, args, _) => (program, args) switch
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
            var request = new PullRequest(42, "Review", "dev", false) { Repository = repository };
            var pin = window.SetWorkspaceItemAsync(workspace.Id, window.DescribeItem(request)!, include: true, pin: true);
            await WaitForSignal(linkedWaiting.Task);
            using (var other = new WorkspaceCatalogStore(database))
            {
                var changed = other.Load().AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Other", []));
                other.Save(changed);
            }

            var opening = window.OpenPullRequestAsync(new(checkout, "origin", repository, [], []), request);
            await WaitForSignal(detailsWaiting.Task);
            var status = window.FindControl<TextBlock>("Status")!;
            var newerStatus = status.Text;
            releaseLinked.SetResult();
            var failure = await WaitForSignal(pin);
            StringAssert.StartsWith(failure, "Couldn't update");
            Assert.AreEqual(newerStatus, status.Text);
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
}
