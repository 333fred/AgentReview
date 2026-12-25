using AgentReview.Core;
using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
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
            Assert.IsFalse(first.IsCompleted);
            Assert.IsFalse(second.IsCompleted);
            Assert.IsFalse(third.IsCompleted);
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
            await WaitForSignal(Task.WhenAll(first, second, third));
            if (close)
                await WaitForSignal(closed.Task);

            var expected = reverse ? new[] { "B", "D", "A", "C" } : ["C", "B", "D", "A"];
            using var saved = new WorkspaceCatalogStore(database);
            CollectionAssert.AreEqual(expected, saved.Load().Workspaces.Select(workspace => workspace.Name).ToArray());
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
