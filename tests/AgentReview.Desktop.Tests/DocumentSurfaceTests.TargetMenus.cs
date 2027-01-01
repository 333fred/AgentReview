using AgentReview.Core;
using AgentReview.Desktop.Editor;
using AgentReview.Desktop.Input;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private const string NewTargetWorkspace = "New workspace from this item…";

    private static ContextMenu TargetTabMenu(ReviewWindow window)
    {
        var tabs = window.FindControl<ListBox>("ItemTabs")!;
        var row = tabs.ContainerFromIndex(0)!.GetVisualDescendants().OfType<Control>()
            .First(control => control.ContextMenu is not null);
        row.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = row });
        return row.ContextMenu!;
    }

    private static ContextMenu TargetHeaderMenu(ReviewWindow window)
    {
        var button = window.FindControl<Button>("ItemMenuButton")!;
        Assert.IsTrue(button.IsEffectivelyVisible, "The opened item offers its workspace actions.");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        return window.OpenedPopups.Select(popup => popup.Child).OfType<ContextMenu>().Single(menu => menu.IsOpen);
    }

    private static MenuItem TargetMenuChoice(ContextMenu menu, string choice)
    {
        var add = menu.Items.OfType<MenuItem>().SingleOrDefault(item => Equals(item.Header, "Add to workspace"));
        Assert.IsNotNull(add, "The opened item offers Add to workspace.");
        return add.Items.OfType<MenuItem>().Single(item => Equals(item.Header, choice));
    }

    private static void InvokeTargetMenu(MenuItem choice) => choice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public Task OpenedTargetMenuUsesTheCurrentRepositoryAndLinkedIssues(bool create, bool cataloged) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        // A cataloged repository also has the shown pull request's links to issue 7, loaded under the name 902 took since.
        var (known, record) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", GitHubId: 901));
        var home = new WorkspaceRecord(Guid.NewGuid(), "Home", [WorkspaceItem.ForRepository(record.Id)]);
        var seeded = cataloged ? known.AddWorkspace(home) : WorkspaceCatalog.Empty;
        var (window, database) = TargetWindow(github, create ? seeded : seeded.AddWorkspace(dest));
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            var before = StoreBytes(database);
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(42, host: "GITHUB.COM"))).Outcome);
            await IdleAsync(window);
            Assert.AreEqual(before, StoreBytes(database), "Opening the target doesn't save it.");

            var commands = github.Commands.Count;
            var menu = create ? TargetHeaderMenu(window) : TargetTabMenu(window);
            var choice = TargetMenuChoice(menu, create ? NewTargetWorkspace : dest.Name);
            Assert.AreEqual(commands, github.Commands.Count, "Preparing the menu doesn't resolve the target.");
            Assert.AreEqual(before, StoreBytes(database), "Preparing the menu doesn't save the target.");
            github.Overrides["repositories/901"] = () => Task.FromResult("""{"id":901,"full_name":"else/current"}""");
            github.Overrides["repositories/902"] = github.Overrides["repos/else/renamed"] =
                () => Task.FromResult("""{"id":902,"full_name":"else/renamed"}""");
            github.Overrides["repos/else/current"] = github.Overrides["repositories/901"];
            github.Overrides["pr view 42 --repo else/current --json closingIssuesReferences"] =
                github.Overrides["pr view 42 --repo github.com/else/current --json closingIssuesReferences"] =
                () => Task.FromResult("""{"closingIssuesReferences":[{"url":"https://github.com/else/current/issues/11"}]}""");

            InvokeTargetMenu(choice);
            menu.Close();
            await IdleAsync(window);

            var handoff = github.Commands.Skip(commands).ToArray();
            Assert.EndsWith("gh api --hostname github.com repositories/901", handoff[0]);
            Assert.IsTrue(handoff.Any(command => command.EndsWith("repos/else/current/issues/42", StringComparison.Ordinal)));
            Assert.IsTrue(handoff.Any(command => command.EndsWith("repos/else/current", StringComparison.Ordinal)));
            Assert.IsTrue(handoff.Any(command => command.EndsWith("else/current --json closingIssuesReferences", StringComparison.Ordinal)));
            Assert.IsFalse(handoff.Any(command => command.EndsWith("repositories/902", StringComparison.Ordinal)
                || command.EndsWith("repos/else/renamed", StringComparison.Ordinal)
                || command.EndsWith("repos/else/renamed/issues/42", StringComparison.Ordinal)));
            var saved = Saved(database);
            var repository = saved.Repositories.Single();
            Assert.AreEqual("github.com/else/current", repository.Slug);
            Assert.AreEqual(901L, repository.GitHubId);
            if (cataloged)
                Assert.AreEqual(record.Id, repository.Id, "The catalog's record of the repository is kept.");
            var workspace = saved.Workspaces.Single(entry => entry.Id != home.Id);
            Assert.AreEqual(create ? "Item 42" : dest.Name, workspace.Name);
            if (!create)
                Assert.AreEqual(dest.Id, workspace.Id);
            CollectionAssert.AreEquivalent(new (WorkspaceItemKind, Guid?, int?)[]
            {
                (WorkspaceItemKind.Repository, repository.Id, null),
                (WorkspaceItemKind.PullRequest, repository.Id, 42),
                (WorkspaceItemKind.Issue, repository.Id, 11),
            }, Items(saved, workspace.Id));
            Assert.AreEqual(Snapshot(saved), Snapshot(window.CatalogForTesting));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task TwoOpenedTargetMenusAddOnceThenTheCatalogedMenuCanRemove() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database) = TargetWindow(github, WorkspaceCatalog.Empty.AddWorkspace(dest));
        var second = (Waiting: Signal(), Release: Signal());
        var lookups = 0;
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target())).Outcome);
            await IdleAsync(window);
            var menu = TargetTabMenu(window);
            var firstChoice = TargetMenuChoice(menu, dest.Name);
            menu.Close();
            menu = TargetTabMenu(window);
            var secondChoice = TargetMenuChoice(menu, dest.Name);
            menu.Close();
            github.Overrides["repositories/901"] = async () =>
            {
                if (Interlocked.Increment(ref lookups) == 2)
                {
                    second.Waiting.TrySetResult();
                    await second.Release.Task;
                }
                return """{"id":901,"full_name":"else/renamed"}""";
            };

            InvokeTargetMenu(firstChoice);
            await IdleAsync(window);
            var added = Snapshot(Saved(database));
            Assert.AreEqual(9, Saved(database).Workspaces.Single().Items.Single(item => item.Kind == WorkspaceItemKind.Issue).Number);
            InvokeTargetMenu(secondChoice);
            await WaitForSignal(second.Waiting.Task);
            second.Release.SetResult();
            await IdleAsync(window);
            Assert.AreEqual("Issue else/renamed#9 is already in Destination.", window.FindControl<TextBlock>("Status")!.Text);
            Assert.AreEqual(added, Snapshot(Saved(database)));
            Assert.AreEqual(added, Snapshot(window.CatalogForTesting));

            menu = TargetTabMenu(window);
            var membership = TargetMenuChoice(menu, dest.Name);
            Assert.IsTrue(membership.IsChecked);
            InvokeTargetMenu(membership);
            menu.Close();
            await IdleAsync(window);
            Assert.IsFalse(Saved(database).Workspaces.Single().Items.Any(item => item.Kind == WorkspaceItemKind.Issue));
            return true;
        }
        finally
        {
            second.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false, "transfer")]
    [DataRow(true, "transfer")]
    [DataRow(false, "save")]
    [DataRow(true, "save")]
    public Task OpenedTargetMenuFailureDoesNotSave(bool create, string failure) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var database = SeedCatalog(WorkspaceCatalog.Empty.AddWorkspace(dest));
        if (failure == "save")
        {
            using var seed = new WorkspaceCatalogStore(database);
            seed.Load();
            seed.ExecuteForTesting($"CREATE TRIGGER fail_save BEFORE INSERT ON {(create ? "workspaces" : "workspace_items")} "
                + "BEGIN SELECT RAISE(ABORT, 'disk full'); END");
        }
        var window = new ReviewWindow(null, github.Service(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target())).Outcome);
            await IdleAsync(window);
            var before = Snapshot(Saved(database));
            if (failure == "transfer")
                github.Overrides["repos/else/renamed/issues/9"] = () => Task.FromResult(
                    """{"number":9,"title":"Item 9","html_url":"https://github.com/else/third/issues/9"}""");

            var menu = TargetTabMenu(window);
            InvokeTargetMenu(TargetMenuChoice(menu, create ? NewTargetWorkspace : dest.Name));
            menu.Close();
            await IdleAsync(window);

            Assert.AreEqual(failure == "transfer" ? "else/renamed#9 has moved or isn't the item this page listed."
                : "Couldn't add else/renamed#9 from github.com.", window.FindControl<TextBlock>("Status")!.Text);
            Assert.IsTrue(TargetViewShown(window));
            Assert.AreEqual(before, Snapshot(Saved(database)));
            Assert.AreEqual(before, Snapshot(window.CatalogForTesting));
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
    public Task OpenedTargetMenuAndDestinationRemovalRespectCommitOrder(bool removeFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", []);
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database) = TargetWindow(github, WorkspaceCatalog.Empty.AddWorkspace(main).AddWorkspace(dest));
        var lookup = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target())).Outcome);
            await IdleAsync(window);
            github.Overrides["repositories/901"] = async () =>
            {
                lookup.Waiting.TrySetResult();
                await lookup.Release.Task;
                return """{"id":901,"full_name":"else/renamed"}""";
            };
            var menu = TargetTabMenu(window);
            InvokeTargetMenu(TargetMenuChoice(menu, dest.Name));
            menu.Close();
            await WaitForSignal(lookup.Waiting.Task);

            if (!removeFirst)
            {
                lookup.Release.SetResult();
                await IdleAsync(window);
                Assert.AreEqual(9, Saved(database).Workspaces.Single(workspace => workspace.Id == dest.Id).Items
                    .Single(item => item.Kind == WorkspaceItemKind.Issue).Number);
                Assert.AreEqual("Added issue else/renamed#9 to Destination.", window.FindControl<TextBlock>("Status")!.Text);
            }

            var settings = window.FindControl<ListBox>("SavedWorkspaces")!;
            settings.SelectedItem = settings.Items.OfType<WorkspaceEntry>().Single(entry => entry.Id == dest.Id);
            window.FindControl<Button>("RemoveWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForSignal(window.CatalogEditsForTesting);
            Assert.AreEqual(main.Id, Saved(database).Workspaces.Single().Id);
            if (removeFirst)
                lookup.Release.SetResult();
            await IdleAsync(window);

            var saved = Saved(database);
            Assert.AreEqual(main.Id, saved.Workspaces.Single().Id);
            Assert.IsEmpty(saved.Workspaces.Single().Items);
            Assert.AreEqual(Snapshot(saved), Snapshot(window.CatalogForTesting));
            if (removeFirst)
            {
                Assert.AreEqual("Couldn't add issue else/renamed#9: Destination was removed.", window.FindControl<TextBlock>("Status")!.Text);
                Assert.IsEmpty(saved.Repositories, "The failed add leaves no repository.");
            }
            return true;
        }
        finally
        {
            lookup.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task OpenedTargetMenuReportsADestinationRemovedWhileLinkedIssuesLoad() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", []);
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database) = TargetWindow(github, WorkspaceCatalog.Empty.AddWorkspace(main).AddWorkspace(dest));
        var linked = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(42))).Outcome);
            await IdleAsync(window);
            github.Overrides["pr view 42 --repo else/renamed --json closingIssuesReferences"] =
                github.Overrides["pr view 42 --repo github.com/else/renamed --json closingIssuesReferences"] = async () =>
                {
                    linked.Waiting.TrySetResult();
                    await linked.Release.Task;
                    return """{"closingIssuesReferences":[]}""";
                };
            var menu = TargetTabMenu(window);
            InvokeTargetMenu(TargetMenuChoice(menu, dest.Name));
            menu.Close();
            await WaitForSignal(linked.Waiting.Task);

            var settings = window.FindControl<ListBox>("SavedWorkspaces")!;
            settings.SelectedItem = settings.Items.OfType<WorkspaceEntry>().Single(entry => entry.Id == dest.Id);
            window.FindControl<Button>("RemoveWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForSignal(window.CatalogEditsForTesting);
            Assert.AreEqual(main.Id, Saved(database).Workspaces.Single().Id);
            linked.Release.SetResult();
            await IdleAsync(window);

            var saved = Saved(database);
            Assert.AreEqual(main.Id, saved.Workspaces.Single().Id);
            Assert.IsEmpty(saved.Workspaces.Single().Items);
            Assert.IsEmpty(saved.Repositories, "The failed add leaves no repository.");
            Assert.AreEqual(Snapshot(saved), Snapshot(window.CatalogForTesting));
            Assert.AreEqual("Couldn't add pull request else/renamed#42: Destination was removed.",
                window.FindControl<TextBlock>("Status")!.Text);
            return true;
        }
        finally
        {
            linked.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task AnOpenedTargetMenuCannotActAfterItsViewEnds(bool reopen) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database) = TargetWindow(github, WorkspaceCatalog.Empty.AddWorkspace(dest));
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target())).Outcome);
            await IdleAsync(window);
            var menu = TargetHeaderMenu(window);
            var choice = TargetMenuChoice(menu, dest.Name);
            menu.Close();
            KeyInput.Send(window.FindControl<ListBox>("ItemTabs")!, "<M-Left>");
            await IdleAsync(window);
            Assert.AreEqual("Notifications", ShownDestination(window));
            Assert.IsFalse(window.FindControl<Button>("ItemMenuButton")!.IsVisible);
            if (reopen)
            {
                Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target())).Outcome);
                await IdleAsync(window);
            }

            var before = Snapshot(Saved(database));
            var commands = github.Commands.Count;
            var status = window.FindControl<TextBlock>("Status")!;
            var text = status.Text;
            InvokeTargetMenu(choice);
            await IdleAsync(window);
            Assert.AreEqual(commands, github.Commands.Count, "An old menu can't start a new resolution.");
            Assert.AreEqual(before, Snapshot(Saved(database)));
            Assert.AreEqual(before, Snapshot(window.CatalogForTesting));
            Assert.AreEqual(text, status.Text);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(42, "else/third", 42)]
    [DataRow(9, "else/third", 9)]
    [DataRow(9, "else/renamed", 10)]
    public Task LinkedIssueDoesNotInheritTheOpenedTargetMenu(int opened, string repository, int linked) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub { LinkedIssues = """[{"url":"https://github.com/else/third/issues/42"}]""" };
        if (opened == 42)
            github.Overrides["repos/else/third/issues/42"] = () => Task.FromResult(
                """{"number":42,"title":"Linked issue","html_url":"https://github.com/else/third/issues/42"}""");
        else
            github.Overrides["issue view 9 --repo github.com/else/renamed --json id,number,title,author,labels,state,stateReason,body,comments,createdAt,closedAt,assignees,milestone,reactionGroups"] =
                () => Task.FromResult($$"""{"number":9,"title":"Item 9","state":"OPEN","body":"[Linked](https://github.com/{{repository}}/issues/{{linked}})"}""");
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, _) = TargetWindow(github, WorkspaceCatalog.Empty.AddWorkspace(dest));
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(opened))).Outcome);
            await IdleAsync(window);
            var button = window.FindControl<Button>("ItemMenuButton")!;
            Assert.IsTrue(button.IsEffectivelyVisible);

            var link = opened == 42
                ? await Find<Button>(window.FindControl<ReviewOverviewView>("ReviewOverview")!,
                    button => button.Content is TextBlock { Text: "else/third #42" })
                : await Find<Button>(window.FindControl<StackPanel>("IssueContent")!, button => Equals(button.Content, "Linked"));
            Click(link);
            await IdleAsync(window);
            Assert.AreEqual($"#{linked} Item {linked}", window.FindControl<TextBlock>("IssueTitle")!.Text);
            Assert.IsTrue(TargetViewShown(window));
            Assert.IsFalse(button.IsVisible, "The linked issue can't hand off the original target.");
            var menu = TargetTabMenu(window);
            InvokeTargetMenu(TargetMenuChoice(menu, dest.Name));
            menu.Close();
            await IdleAsync(window);

            var saved = window.CatalogForTesting;
            Assert.AreEqual(opened, saved.Workspaces.Single().Items
                .Single(item => item.Kind == (opened == 42 ? WorkspaceItemKind.PullRequest : WorkspaceItemKind.Issue)).Number);
            Assert.AreEqual($"#{linked} Item {linked}", window.FindControl<TextBlock>("IssueTitle")!.Text);
            Assert.AreEqual(repository == "else/renamed", button.IsVisible,
                "The linked issue gets the ordinary menu when its own repository enters the catalog.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}
