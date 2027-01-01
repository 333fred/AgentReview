using System.Collections.Concurrent;
using AgentReview.Core;
using AgentReview.Desktop.Input;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private const string Repository901 = """{"id":901,"full_name":"else/renamed"}""";

    /// <summary>How every page of the verified linked-issue query for pull request 42 ends, whatever repository it names.</summary>
    private const string LinkedIssuesOf42 = "-F number=42";

    /// <summary>A GitHub answer or catalog save that waits until the test releases it, optionally with a failure.</summary>
    private sealed class Held
    {
        private readonly TaskCompletionSource<Exception?> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Waiting { get; } = Signal();
        public void Release(Exception? failure = null) => _release.TrySetResult(failure);

        public async Task<string> Run(string answer)
        {
            Waiting.TrySetResult();
            if (await _release.Task is { } failure)
                throw failure;
            return answer;
        }
    }

    /// <summary>Answers each call in turn from its step, or at once for a null step or once the steps run out.</summary>
    private static Func<Task<string>> InOrder(string answer, params Held?[] steps)
    {
        var next = -1;
        return () => Interlocked.Increment(ref next) is var index && index < steps.Length && steps[index] is { } step
            ? step.Run(answer) : Task.FromResult(answer);
    }

    /// <summary>Holds the next catalog save that changes anything, after its edit can no longer be given up.</summary>
    private static Held HoldNextSave(ReviewWindow window)
    {
        var held = new Held();
        var first = 1;
        window.BeforeCatalogSaveForTesting = () => Interlocked.Exchange(ref first, 0) == 1 ? held.Run("") : Task.CompletedTask;
        return held;
    }

    private static string? StatusText(ReviewWindow window) => window.FindControl<TextBlock>("Status")!.Text;

    private static Guid? SelectedWorkspace(ReviewWindow window) =>
        (window.FindControl<ListBox>("WorkspaceRail")!.SelectedItem as WorkspaceEntry)?.Id;

    /// <summary>The created workspace is shown, and its listing, not an add given up or reported before it, has the status bar.</summary>
    private static void AssertCreatedShown(ReviewWindow window, DiscoveryHandoffResult created)
    {
        Assert.AreEqual(created.Workspace, SelectedWorkspace(window));
        Assert.AreEqual(created.Message, window.FindControl<TextBlock>("SettingsStatus")!.Text);
        Assert.DoesNotContain("Destination", StatusText(window) ?? "");
    }

    private static void ClickTarget(ContextMenu menu, string choice)
    {
        InvokeTargetMenu(TargetMenuChoice(menu, choice));
        menu.Close();
    }

    private async Task<(ReviewWindow Window, string Database, ConcurrentQueue<DiscoveryHandoffResult> Results)> OpenTargetAsync(
        TargetGitHub github, WorkspaceCatalog catalog, int number = 9)
    {
        var (window, database) = TargetWindow(github, catalog);
        var results = new ConcurrentQueue<DiscoveryHandoffResult>();
        window.TargetHandoffFinishedForTesting = results.Enqueue;
        await IdleAsync(window);
        SelectDestination(window, "Notifications");
        await IdleAsync(window);
        var opened = await window.OpenGitHubTargetAsync(Target(number));
        Assert.AreEqual(TargetOpenOutcome.Opened, opened.Outcome, opened.Message);
        await IdleAsync(window);
        return (window, database, results);
    }

    private static WorkspaceCatalog Cataloged(out RepositoryRecord repository, params WorkspaceRecord[] workspaces)
    {
        var (catalog, record) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", GitHubId: 901));
        repository = record;
        foreach (var workspace in workspaces)
            catalog = catalog.AddWorkspace(workspace);
        return catalog;
    }

    private static int[] Issues(WorkspaceCatalog catalog, Guid workspace) =>
        [.. catalog.Workspaces.Single(entry => entry.Id == workspace).Items
            .Where(item => item.Kind == WorkspaceItemKind.Issue).Select(item => item.Number!.Value)];

    [TestMethod]
    [DataRow("tab")]
    [DataRow("header")]
    public Task CatalogedTargetMenuRowsDoWhatTheyShowedWhenBuilt(string surface) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database, results) = await OpenTargetAsync(github, Cataloged(out _, dest));
        try
        {
            ContextMenu Menu() => surface == "tab" ? TargetTabMenu(window) : TargetHeaderMenu(window);
            var menu = Menu();
            var staleAdd = TargetMenuChoice(menu, dest.Name);
            Assert.IsFalse(staleAdd.IsChecked);
            menu.Close();
            ClickTarget(Menu(), dest.Name);
            await WaitFor(() => results.Count == 1, window);
            await IdleAsync(window);
            Assert.AreEqual(DiscoveryHandoffOutcome.Added, results.Last().Outcome);
            var added = Snapshot(Saved(database));

            var commands = github.Commands.Count;
            InvokeTargetMenu(staleAdd);
            await WaitFor(() => results.Count == 2, window);
            await IdleAsync(window);
            Assert.AreEqual(DiscoveryHandoffOutcome.AlreadyPresent, results.Last().Outcome);
            Assert.IsTrue(github.Commands.Skip(commands).First().EndsWith("repositories/901", StringComparison.Ordinal),
                "A row built before the item was added still goes by the repository ID.");
            Assert.AreEqual("Issue else/renamed#9 is already in Destination.", StatusText(window));
            Assert.AreEqual(added, Snapshot(Saved(database)));

            menu = Menu();
            var staleRemove = TargetMenuChoice(menu, dest.Name);
            Assert.IsTrue(staleRemove.IsChecked);
            menu.Close();
            ClickTarget(Menu(), dest.Name);
            await IdleAsync(window);
            CollectionAssert.AreEqual(Array.Empty<int>(), Issues(Saved(database), dest.Id));
            var removed = Snapshot(Saved(database));

            commands = github.Commands.Count;
            InvokeTargetMenu(staleRemove);
            await IdleAsync(window);
            Assert.AreEqual(commands, github.Commands.Count, "Removing needs no lookup.");
            Assert.AreEqual(removed, Snapshot(Saved(database)), "A row built while the item was there doesn't add it back.");
            Assert.AreEqual(removed, Snapshot(window.CatalogForTesting));
            Assert.AreEqual(2, results.Count);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("lookup")]
    [DataRow("linked")]
    public Task LeavingTheTargetGivesUpAPendingAdd(string pending) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database, results) = await OpenTargetAsync(github, WorkspaceCatalog.Empty.AddWorkspace(dest), 42);
        var held = new Held();
        try
        {
            if (pending == "lookup")
                github.Overrides["repositories/901"] = InOrder(Repository901, held);
            else
                github.Overrides[LinkedIssuesOf42] = InOrder(LinkedIssuesPage(901, 42, [(901, "else/renamed", 9)]), held);
            var before = StoreBytes(database);
            ClickTarget(TargetTabMenu(window), dest.Name);
            await WaitForSignal(held.Waiting.Task);

            KeyInput.Send(window.FindControl<ListBox>("ItemTabs")!, "<M-Left>");
            Assert.AreEqual("Notifications", ShownDestination(window));
            var status = StatusText(window);
            var commands = github.Commands.Count;
            held.Release();
            await WaitFor(() => !results.IsEmpty, window);
            await IdleAsync(window);

            Assert.AreEqual(DiscoveryHandoffOutcome.Cancelled, results.Single().Outcome);
            Assert.AreEqual(commands, github.Commands.Count, "Nothing after the given-up step asks GitHub anything.");
            Assert.AreEqual(before, StoreBytes(database));
            Assert.AreEqual(status, StatusText(window));
            return true;
        }
        finally
        {
            held.Release();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task LeavingTheTargetGivesUpAnAddQueuedBehindAnotherSave() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var first = new WorkspaceRecord(Guid.NewGuid(), "First", []);
        var second = new WorkspaceRecord(Guid.NewGuid(), "Second", []);
        var (window, database, results) = await OpenTargetAsync(github, WorkspaceCatalog.Empty.AddWorkspace(first).AddWorkspace(second));
        var save = HoldNextSave(window);
        try
        {
            ClickTarget(TargetTabMenu(window), first.Name);
            await WaitForSignal(save.Waiting.Task);
            var saving = window.CatalogEditsForTesting;
            ClickTarget(TargetTabMenu(window), second.Name);
            await WaitFor(() => !ReferenceEquals(saving, window.CatalogEditsForTesting), window);

            KeyInput.Send(window.FindControl<ListBox>("ItemTabs")!, "<M-Left>");
            save.Release();
            await WaitFor(() => results.Count == 2, window);
            await IdleAsync(window);

            CollectionAssert.AreEquivalent(new[] { DiscoveryHandoffOutcome.Added, DiscoveryHandoffOutcome.Cancelled },
                results.Select(result => result.Outcome).ToArray());
            var saved = Saved(database);
            CollectionAssert.AreEqual(new[] { 9 }, Issues(saved, first.Id), "The save already under way lands.");
            Assert.IsEmpty(saved.Workspaces.Single(workspace => workspace.Id == second.Id).Items);
            Assert.AreEqual(Snapshot(saved), Snapshot(window.CatalogForTesting));
            Assert.IsFalse(StatusText(window)?.Contains("Added", StringComparison.Ordinal) == true);
            return true;
        }
        finally
        {
            save.Release();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("back")]
    [DataRow("discovery")]
    [DataRow("rail")]
    [DataRow("reopen")]
    public Task AnAddWhoseSaveStartedLandsAfterTheTargetIsLeft(string leave) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", []);
        var (window, database, results) = await OpenTargetAsync(github, WorkspaceCatalog.Empty.AddWorkspace(main).AddWorkspace(dest));
        var save = HoldNextSave(window);
        try
        {
            ClickTarget(TargetTabMenu(window), dest.Name);
            await WaitForSignal(save.Waiting.Task);

            switch (leave)
            {
                case "discovery":
                    SelectDestination(window, "Insertions and flows");
                    break;
                case "rail":
                    SelectWorkspace(window, main.Id);
                    break;
                default:
                    KeyInput.Send(window.FindControl<ListBox>("ItemTabs")!, "<M-Left>");
                    break;
            }
            Task<TargetOpenResult>? reopening = leave == "reopen" ? window.OpenGitHubTargetAsync(Target()) : null;
            save.Release();
            await WaitFor(() => !results.IsEmpty, window);
            if (reopening is not null)
                Assert.AreEqual(TargetOpenOutcome.Opened, (await WaitForSignal(reopening)).Outcome);
            await IdleAsync(window);

            Assert.AreEqual(DiscoveryHandoffOutcome.Added, results.Single().Outcome);
            var saved = Saved(database);
            CollectionAssert.AreEqual(new[] { 9 }, Issues(saved, dest.Id));
            Assert.AreEqual(Snapshot(saved), Snapshot(window.CatalogForTesting));
            Assert.IsFalse(StatusText(window)?.Contains("Added", StringComparison.Ordinal) == true,
                "The ended view's add doesn't report where the window went.");
            if (leave == "reopen")
            {
                Assert.IsTrue(TargetViewShown(window));
                Assert.IsTrue(TargetMenuChoice(TargetTabMenu(window), dest.Name).IsChecked);
            }
            return true;
        }
        finally
        {
            save.Release();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ARemovalUnderWayFinishesAfterTheTargetIsLeft() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var catalog = Cataloged(out var repository);
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination",
            [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForIssue(repository.Id, 9)]);
        var (window, database, _) = await OpenTargetAsync(github, catalog.AddWorkspace(dest));
        var save = HoldNextSave(window);
        try
        {
            var menu = TargetTabMenu(window);
            Assert.IsTrue(TargetMenuChoice(menu, dest.Name).IsChecked);
            ClickTarget(menu, dest.Name);
            await WaitForSignal(save.Waiting.Task);
            KeyInput.Send(window.FindControl<ListBox>("ItemTabs")!, "<M-Left>");
            save.Release();
            await IdleAsync(window);

            var saved = Saved(database);
            CollectionAssert.AreEqual(Array.Empty<int>(), Issues(saved, dest.Id));
            Assert.AreEqual(Snapshot(saved), Snapshot(window.CatalogForTesting));
            return true;
        }
        finally
        {
            save.Release();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ClosingTheWindowGivesUpAPendingAdd() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database, results) = await OpenTargetAsync(github, WorkspaceCatalog.Empty.AddWorkspace(dest));
        var held = new Held();
        github.Overrides["repositories/901"] = InOrder(Repository901, held);
        try
        {
            var before = Snapshot(Saved(database));
            ClickTarget(TargetTabMenu(window), dest.Name);
            await WaitForSignal(held.Waiting.Task);
            // Not CloseAsync, which waits for the held add.
            var closed = Signal();
            window.Closed += (_, _) => closed.TrySetResult();
            window.Close();
            await WaitForSignal(closed.Task);
            var commands = github.Commands.Count;
            held.Release();
            await WaitFor(() => !results.IsEmpty);
            await IdleAsync(window);

            Assert.AreEqual(DiscoveryHandoffOutcome.Cancelled, results.Single().Outcome);
            Assert.AreEqual(commands, github.Commands.Count);
            Assert.AreEqual(before, Snapshot(Saved(database)));
            return true;
        }
        finally
        {
            held.Release();
            if (window.IsVisible)
                await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task ANewWorkspaceFromTheTargetGivesUpItsPendingAdds(bool addFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database, results) = await OpenTargetAsync(github, WorkspaceCatalog.Empty.AddWorkspace(dest));
        var (earlier, later) = (new Held(), new Held());
        github.Overrides["repositories/901"] = InOrder(Repository901, earlier, later);
        var (add, create) = addFirst ? (earlier, later) : (later, earlier);
        try
        {
            ClickTarget(TargetTabMenu(window), addFirst ? dest.Name : NewTargetWorkspace);
            await WaitForSignal(earlier.Waiting.Task);
            ClickTarget(TargetTabMenu(window), addFirst ? NewTargetWorkspace : dest.Name);
            await WaitForSignal(later.Waiting.Task);

            create.Release();
            await WaitFor(() => !results.IsEmpty, window);
            var created = results.Single();
            Assert.AreEqual(DiscoveryHandoffOutcome.Created, created.Outcome, "Leaving the target as it commits doesn't undo it.");
            Assert.AreEqual(created.Workspace, SelectedWorkspace(window), "The new workspace replaces the target.");
            add.Release();
            await WaitFor(() => results.Count == 2, window);
            await IdleAsync(window);

            Assert.AreEqual(DiscoveryHandoffOutcome.Cancelled, results.Last().Outcome);
            var saved = Saved(database);
            Assert.IsEmpty(saved.Workspaces.Single(workspace => workspace.Id == dest.Id).Items);
            CollectionAssert.AreEqual(new[] { 9 }, Issues(saved, created.Workspace!.Value));
            Assert.AreEqual(Snapshot(saved), Snapshot(window.CatalogForTesting));
            AssertCreatedShown(window, created);
            return true;
        }
        finally
        {
            earlier.Release();
            later.Release();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ANewWorkspaceFollowsAnAddWhoseSaveStarted() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database, results) = await OpenTargetAsync(github, WorkspaceCatalog.Empty.AddWorkspace(dest));
        var save = HoldNextSave(window);
        try
        {
            ClickTarget(TargetTabMenu(window), dest.Name);
            await WaitForSignal(save.Waiting.Task);
            var saving = window.CatalogEditsForTesting;
            ClickTarget(TargetTabMenu(window), NewTargetWorkspace);
            await WaitFor(() => !ReferenceEquals(saving, window.CatalogEditsForTesting), window);
            save.Release();
            await WaitFor(() => results.Count == 2, window);
            await IdleAsync(window);

            CollectionAssert.AreEqual(new[] { DiscoveryHandoffOutcome.Added, DiscoveryHandoffOutcome.Created },
                results.Select(result => result.Outcome).ToArray());
            var created = results.Last();
            var saved = Saved(database);
            CollectionAssert.AreEqual(new[] { 9 }, Issues(saved, dest.Id));
            CollectionAssert.AreEqual(new[] { 9 }, Issues(saved, created.Workspace!.Value));
            Assert.AreEqual(Snapshot(saved), Snapshot(window.CatalogForTesting));
            AssertCreatedShown(window, created);
            return true;
        }
        finally
        {
            save.Release();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AnAddThenANewWorkspaceBothReport() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database, results) = await OpenTargetAsync(github, WorkspaceCatalog.Empty.AddWorkspace(dest));
        var create = new Held();
        github.Overrides["repositories/901"] = InOrder(Repository901, create);
        try
        {
            ClickTarget(TargetTabMenu(window), NewTargetWorkspace);
            await WaitForSignal(create.Waiting.Task);
            ClickTarget(TargetTabMenu(window), dest.Name);
            await WaitFor(() => !results.IsEmpty, window);
            Assert.AreEqual(DiscoveryHandoffOutcome.Added, results.Single().Outcome);
            Assert.AreEqual("Added issue else/renamed#9 to Destination.", StatusText(window),
                "A pending new workspace doesn't take the status bar from the add.");
            create.Release();
            await WaitFor(() => results.Count == 2, window);
            await IdleAsync(window);

            var created = results.Last();
            Assert.AreEqual(DiscoveryHandoffOutcome.Created, created.Outcome);
            AssertCreatedShown(window, created);
            var saved = Saved(database);
            CollectionAssert.AreEqual(new[] { 9 }, Issues(saved, dest.Id));
            CollectionAssert.AreEqual(new[] { 9 }, Issues(saved, created.Workspace!.Value));
            return true;
        }
        finally
        {
            create.Release();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("add fails after new fails")]
    [DataRow("new fails after add fails")]
    [DataRow("add succeeds after new fails")]
    public Task AFailedNewWorkspaceLeavesThePendingAddItsStatus(string order) => s_session.Dispatch(async Task<bool> () =>
    {
        const string Missing = "else/renamed#9 doesn't exist, or you don't have access to it.";
        const string Moved = "else/renamed#9 has moved or isn't the item this page listed.";
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database, results) = await OpenTargetAsync(github, WorkspaceCatalog.Empty.AddWorkspace(dest));
        var (earlier, later) = (new Held(), new Held());
        github.Overrides["repositories/901"] = InOrder(Repository901, earlier, later);
        var newFirst = order == "new fails after add fails";
        var (add, create) = newFirst ? (later, earlier) : (earlier, later);
        try
        {
            var before = Snapshot(Saved(database));
            ClickTarget(TargetTabMenu(window), newFirst ? NewTargetWorkspace : dest.Name);
            await WaitForSignal(earlier.Waiting.Task);
            ClickTarget(TargetTabMenu(window), newFirst ? dest.Name : NewTargetWorkspace);
            await WaitForSignal(later.Waiting.Task);

            if (newFirst)
            {
                add.Release(LeakyFailure("moved"));
                await WaitFor(() => results.Count == 1, window);
                Assert.AreEqual(Moved, StatusText(window));
                create.Release(LeakyFailure("missing"));
                await WaitFor(() => results.Count == 2, window);
                await IdleAsync(window);
                Assert.AreEqual(Missing, StatusText(window));
            }
            else
            {
                create.Release(LeakyFailure("missing"));
                await WaitFor(() => results.Count == 1, window);
                Assert.AreEqual(Missing, StatusText(window));
                Assert.IsTrue(TargetViewShown(window));
                add.Release(order == "add succeeds after new fails" ? null : LeakyFailure("moved"));
                await WaitFor(() => results.Count == 2, window);
                await IdleAsync(window);
                Assert.AreEqual(order == "add succeeds after new fails" ? "Added issue else/renamed#9 to Destination." : Moved,
                    StatusText(window));
            }

            var saved = Saved(database);
            if (order == "add succeeds after new fails")
                CollectionAssert.AreEqual(new[] { 9 }, Issues(saved, dest.Id));
            else
                Assert.AreEqual(before, Snapshot(saved));
            Assert.AreEqual(Snapshot(saved), Snapshot(window.CatalogForTesting));
            Assert.AreEqual(1, saved.Workspaces.Length, "No workspace was created.");
            return true;
        }
        finally
        {
            earlier.Release();
            later.Release();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("failed")]
    [DataRow("added")]
    [DataRow("already present")]
    public Task FollowingALinkedItemKeepsItsStatusFromAPendingAdd(string outcome) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        github.Overrides["issue view 9 --repo github.com/else/renamed --json id,number,title,author,labels,state,stateReason,body,comments,createdAt,closedAt,assignees,milestone,reactionGroups"] =
            () => Task.FromResult("""{"number":9,"title":"Item 9","state":"OPEN","body":"[Linked](https://github.com/else/renamed/issues/10)"}""");
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database, results) = await OpenTargetAsync(github, WorkspaceCatalog.Empty.AddWorkspace(dest));
        var held = new Held();
        try
        {
            MenuItem pending;
            if (outcome == "already present")
            {
                var stale = TargetTabMenu(window);
                pending = TargetMenuChoice(stale, dest.Name);
                stale.Close();
                ClickTarget(TargetTabMenu(window), dest.Name);
                await WaitFor(() => results.Count == 1, window);
                await IdleAsync(window);
                github.Overrides["repositories/901"] = InOrder(Repository901, held);
                InvokeTargetMenu(pending);
            }
            else
            {
                github.Overrides["repositories/901"] = InOrder(Repository901, held);
                ClickTarget(TargetTabMenu(window), dest.Name);
            }
            await WaitForSignal(held.Waiting.Task);
            var before = Snapshot(Saved(database));

            var link = await FindWhileHeld<Button>(window.FindControl<StackPanel>("IssueContent")!, button => Equals(button.Content, "Linked"));
            Click(link);
            await WaitFor(() => window.FindControl<TextBlock>("IssueTitle")!.Text == "#10 Item 10", window);
            var linkedStatus = StatusText(window);
            var done = results.Count;
            held.Release(outcome == "failed" ? LeakyFailure("missing") : null);
            await WaitFor(() => results.Count == done + 1, window);
            await IdleAsync(window);

            Assert.AreEqual(outcome switch
            {
                "failed" => DiscoveryHandoffOutcome.Failed,
                "added" => DiscoveryHandoffOutcome.Added,
                _ => DiscoveryHandoffOutcome.AlreadyPresent,
            }, results.Last().Outcome);
            Assert.AreEqual(linkedStatus, StatusText(window), "The linked item's newer status stays.");
            Assert.AreEqual("#10 Item 10", window.FindControl<TextBlock>("IssueTitle")!.Text);
            var saved = Saved(database);
            if (outcome == "added")
            {
                Assert.AreEqual(901L, saved.Repositories.Single().GitHubId);
                CollectionAssert.AreEqual(new[] { 9 }, Issues(saved, dest.Id));
            }
            else
                Assert.AreEqual(before, Snapshot(saved));
            Assert.AreEqual(Snapshot(saved), Snapshot(window.CatalogForTesting));
            return true;
        }
        finally
        {
            held.Release();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AFailedCheckoutLeavesThePendingAddItsStatus() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database, results) = await OpenTargetAsync(github, WorkspaceCatalog.Empty.AddWorkspace(dest));
        var held = new Held();
        github.Overrides["repositories/901"] = InOrder(Repository901, held);
        var root = Directory.CreateTempSubdirectory("target-checkout-").FullName;
        try
        {
            var before = Snapshot(Saved(database));
            ClickTarget(TargetTabMenu(window), dest.Name);
            await WaitForSignal(held.Waiting.Task);
            // The checkout button is on Settings, which covers the target without leaving it.
            var settings = window.FindControl<ToggleButton>("SettingsButton")!;
            settings.IsChecked = true;
            settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            github.Overrides["rev-parse --show-toplevel"] = () => Task.FromException<string>(
                new CommandException("fatal: not a git repository", null, 128, ""));
            await Assert.ThrowsAsync<CommandException>(() => window.AddCheckoutAsync(root));
            held.Release(LeakyFailure("moved"));
            await WaitFor(() => !results.IsEmpty, window);
            settings.IsChecked = false;
            settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);

            Assert.AreEqual(DiscoveryHandoffOutcome.Failed, results.Single().Outcome);
            Assert.IsTrue(TargetViewShown(window));
            Assert.AreEqual("else/renamed#9 has moved or isn't the item this page listed.", StatusText(window));
            Assert.AreEqual(before, Snapshot(Saved(database)));
            return true;
        }
        finally
        {
            held.Release();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("lookup")]
    [DataRow("save")]
    public Task SettingsOverTheTargetKeepsAPendingAddsFailure(string failure) => s_session.Dispatch(async Task<bool> () =>
    {
        const string Failed = "Couldn't add else/renamed#9 from github.com.";
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var database = SeedCatalog(WorkspaceCatalog.Empty.AddWorkspace(dest));
        if (failure == "save")
        {
            using var seed = new WorkspaceCatalogStore(database);
            seed.Load();
            seed.ExecuteForTesting("CREATE TRIGGER fail_save BEFORE INSERT ON workspace_items BEGIN SELECT RAISE(ABORT, 'disk full'); END");
        }
        var window = new ReviewWindow(null, github.Service(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        var results = new ConcurrentQueue<DiscoveryHandoffResult>();
        window.TargetHandoffFinishedForTesting = results.Enqueue;
        window.Show();
        var held = new Held();
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target())).Outcome);
            await IdleAsync(window);
            github.Overrides["repositories/901"] = InOrder(Repository901, held);
            var before = Snapshot(Saved(database));
            ClickTarget(TargetTabMenu(window), dest.Name);
            await WaitForSignal(held.Waiting.Task);
            var settings = window.FindControl<ToggleButton>("SettingsButton")!;
            settings.IsChecked = true;
            settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.IsTrue(window.FindControl<Grid>("SettingsPage")!.IsVisible);

            held.Release(failure == "lookup" ? LeakyFailure("other") : null);
            await WaitFor(() => !results.IsEmpty, window);
            Assert.AreEqual(DiscoveryHandoffOutcome.Failed, results.Single().Outcome, "Covering the target doesn't give up the add.");
            Assert.AreEqual(Failed, StatusText(window));
            if (failure == "save")
                Assert.AreEqual(Failed, window.FindControl<TextBlock>("SettingsStatus")!.Text, "A failed save shows on Settings too.");
            settings.IsChecked = false;
            settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);

            Assert.IsTrue(TargetViewShown(window));
            Assert.IsTrue(window.FindControl<TextBlock>("Status")!.IsEffectivelyVisible);
            Assert.AreEqual(Failed, StatusText(window));
            Assert.AreEqual(before, Snapshot(Saved(database)));
            Assert.AreEqual(before, Snapshot(window.CatalogForTesting));
            return true;
        }
        finally
        {
            held.Release();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ReopeningTheTargetGivesUpTheEarlierViewsAdd() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database, results) = await OpenTargetAsync(github, WorkspaceCatalog.Empty.AddWorkspace(dest));
        var held = new Held();
        github.Overrides["repositories/901"] = InOrder(Repository901, held);
        try
        {
            var before = Snapshot(Saved(database));
            ClickTarget(TargetTabMenu(window), dest.Name);
            await WaitForSignal(held.Waiting.Task);
            KeyInput.Send(window.FindControl<ListBox>("ItemTabs")!, "<M-Left>");
            Assert.AreEqual(TargetOpenOutcome.Opened, (await WaitForSignal(window.OpenGitHubTargetAsync(Target()))).Outcome);
            held.Release();
            await WaitFor(() => !results.IsEmpty, window);
            await IdleAsync(window);
            Assert.AreEqual(DiscoveryHandoffOutcome.Cancelled, results.Single().Outcome);
            Assert.AreEqual(before, Snapshot(Saved(database)));

            ClickTarget(TargetTabMenu(window), dest.Name);
            await WaitFor(() => results.Count == 2, window);
            await IdleAsync(window);
            Assert.AreEqual(DiscoveryHandoffOutcome.Added, results.Last().Outcome, "The reopened view's own menu still works.");
            Assert.AreEqual("Added issue else/renamed#9 to Destination.", StatusText(window));
            CollectionAssert.AreEqual(new[] { 9 }, Issues(Saved(database), dest.Id));
            return true;
        }
        finally
        {
            held.Release();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}
