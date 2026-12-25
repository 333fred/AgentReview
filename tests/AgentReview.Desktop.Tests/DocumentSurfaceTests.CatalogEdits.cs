using AgentReview.Core;
using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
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
            var target = new ReviewWindow.ItemTarget(WorkspaceItem.ForSession("fixture-chat"), null, "chat", "Chat");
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
    public Task CloseRejectsAnItemStillPreparingAndDrainsAcceptedEdits() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main"));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(repository.Id)]);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(catalog.AddWorkspace(workspace));
        }

        var linksWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLinks = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new ReviewService(async (_, program, args, token) =>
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
            var acceptedTarget = new ReviewWindow.ItemTarget(WorkspaceItem.ForSession("fixture-chat"), null, "chat", "Chat");
            var accepted = window.SetWorkspaceItemAsync(workspace.Id, acceptedTarget, include: true);
            Assert.IsFalse(accepted.IsCompleted);
            var lateTarget = new ReviewWindow.ItemTarget(WorkspaceItem.ForPullRequest(repository.Id, 7), repository.Id,
                "pull request #7", "Review");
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
            var target = new ReviewWindow.ItemTarget(WorkspaceItem.ForSession("fixture-chat"), null, "chat", "Chat");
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
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(first);
            await IdleAsync(window);
            Assert.IsFalse(closed);
            Assert.IsTrue(window.IsVisible);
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
