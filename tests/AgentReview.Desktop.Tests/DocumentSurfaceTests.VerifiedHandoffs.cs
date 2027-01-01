using System.Collections.Concurrent;
using AgentReview.Core;
using AgentReview.Desktop.Input;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private const string LinkedIssuesPageOne = "-f owner=else -f name=renamed -F number=42";
    private const string LinkedIssuesPageTwo = "-f owner=else -f name=renamed -f cursor=c1 -F number=42";

    /// <summary>Hands pull request 42 off from its opened view's menu, or from the page it's listed on.</summary>
    private async Task<(ReviewWindow Window, string Database, Func<Task<DiscoveryHandoffResult>> Handoff)> HandoffSurface(
        TargetGitHub github, WorkspaceRecord dest, string surface)
    {
        if (surface.StartsWith("target", StringComparison.Ordinal))
        {
            var (window, database, results) = await OpenTargetAsync(github, WorkspaceCatalog.Empty.AddWorkspace(dest), 42);
            return (window, database, async () =>
            {
                ClickTarget(TargetTabMenu(window), surface.EndsWith("new", StringComparison.Ordinal) ? NewTargetWorkspace : dest.Name);
                await WaitFor(() => !results.IsEmpty, window);
                return results.Single();
            });
        }

        var (page, pageDatabase) = TargetWindow(github, WorkspaceCatalog.Empty.AddWorkspace(dest));
        await IdleAsync(page);
        SelectDestination(page, "Notifications");
        await IdleAsync(page);
        return (page, pageDatabase, () => surface.EndsWith("new", StringComparison.Ordinal)
            ? page.CreateWorkspaceFromDiscoveryAsync(Target(42), TestContext.CancellationToken)
            : page.AddDiscoveryItemAsync(dest.Id, Target(42), TestContext.CancellationToken));
    }

    [TestMethod]
    [DataRow("target add")]
    [DataRow("target new")]
    [DataRow("page add")]
    [DataRow("page new")]
    public Task HandoffsTakeLinkedIssuesAndTheirRepositoriesFromTheAnswersThatConfirmThePullRequest(string surface) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database, handoff) = await HandoffSurface(github, dest, surface);
        try
        {
            // Issue 5 is in repository 777, listed as org/linked, a name GitHub has since given repository 888.
            github.Overrides[LinkedIssuesPageOne] = () => Task.FromResult(LinkedIssuesPage(901, 42,
                [.. Enumerable.Range(1000, 99).Select(issue => (901L, "else/renamed", issue)), (777, "org/linked", 5)], next: "c1"));
            github.Overrides[LinkedIssuesPageTwo] = () => Task.FromResult(LinkedIssuesPage(901, 42,
                [(777, "org/linked", 6), (777, "org/linked", 5)]));
            github.Overrides["repos/org/linked"] = () => Task.FromResult("""{"id":888,"full_name":"org/linked"}""");
            var commands = github.Commands.Count;

            var result = await handoff();
            await IdleAsync(window);
            var asked = github.Commands.Skip(commands).Select(command => command[(command.IndexOf('|') + 1)..]).ToArray();

            Assert.AreEqual(surface.EndsWith("new", StringComparison.Ordinal) ? DiscoveryHandoffOutcome.Created : DiscoveryHandoffOutcome.Added,
                result.Outcome, result.Message);
            Assert.IsFalse(result.Message!.Contains("linked issues", StringComparison.Ordinal), result.Message);
            Assert.AreEqual(1, asked.Count(command => command.EndsWith(LinkedIssuesPageOne, StringComparison.Ordinal)));
            Assert.AreEqual(1, asked.Count(command => command.EndsWith(LinkedIssuesPageTwo, StringComparison.Ordinal)),
                "The second page starts where the first ended.");
            // Listing a workspace afterwards reads its repositories by ID, which is how 777 is known; the handoff never asks.
            Assert.IsFalse(asked.Any(command => command.EndsWith("repos/org/linked", StringComparison.Ordinal)
                || command.Contains("repositories/888", StringComparison.Ordinal)
                || command.EndsWith("--json closingIssuesReferences", StringComparison.Ordinal)),
                "Linked repositories aren't looked up by name: " + string.Join("\n", asked));

            var saved = Saved(database);
            var parent = saved.FindRepositoryByIdentity("github.com", 901)!;
            var linked = saved.FindRepositoryByIdentity("github.com", 777)!;
            Assert.AreEqual("github.com/org/linked", linked.Slug);
            Assert.IsNull(saved.FindRepositoryByIdentity("github.com", 888), "Nothing from the reused name is saved.");
            var workspace = saved.Workspaces.Single(entry => entry.Id == (result.Workspace ?? dest.Id));
            var issues = workspace.Items.Where(item => item.Kind == WorkspaceItemKind.Issue).ToArray();
            CollectionAssert.AreEquivalent(Enumerable.Range(1000, 99).ToArray(),
                issues.Where(item => item.RepositoryId == parent.Id).Select(item => item.Number!.Value).ToArray());
            CollectionAssert.AreEquivalent(new[] { 5, 6 },
                issues.Where(item => item.RepositoryId == linked.Id).Select(item => item.Number!.Value).ToArray());
            Assert.AreEqual(Snapshot(saved), Snapshot(window.CatalogForTesting));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("target add", "parent reused")]
    [DataRow("target new", "parent reused")]
    [DataRow("page add", "parent reused")]
    [DataRow("page new", "parent reused")]
    [DataRow("target add", "second page failed")]
    [DataRow("target add", "second page for another repository")]
    [DataRow("target new", "second page for another pull request")]
    [DataRow("target add", "second page malformed")]
    public Task LinkedIssuesAreDroppedUnlessEveryPageConfirmsThePullRequest(string surface, string failure) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database, handoff) = await HandoffSurface(github, dest, surface);
        try
        {
            // The pull request was verified as else/renamed in 901; by the time its links are listed, 902 may have that name.
            github.Overrides[LinkedIssuesPageOne] = () => Task.FromResult(failure == "parent reused"
                ? LinkedIssuesPage(902, 42, [(902, "else/renamed", 9)])
                : LinkedIssuesPage(901, 42, [(901, "else/renamed", 9)], next: "c1"));
            github.Overrides[LinkedIssuesPageTwo] = () => failure switch
            {
                "second page failed" => Task.FromException<string>(new CommandException("gh: HTTP 502")),
                "second page for another repository" => Task.FromResult(LinkedIssuesPage(902, 42, [(902, "else/renamed", 10)])),
                "second page for another pull request" => Task.FromResult(LinkedIssuesPage(901, 43, [(901, "else/renamed", 10)])),
                _ => Task.FromResult(LinkedIssuesPage(901, 42, [(901, "else/renamed/extra", 10)])),
            };

            var result = await handoff();
            await IdleAsync(window);

            Assert.AreEqual(surface.EndsWith("new", StringComparison.Ordinal) ? DiscoveryHandoffOutcome.Created : DiscoveryHandoffOutcome.Added,
                result.Outcome, "The verified pull request is kept without its links.");
            StringAssert.Contains(result.Message, surface.StartsWith("target", StringComparison.Ordinal)
                ? " Couldn't load linked issues from github.com." : " Couldn't add linked issues: ");
            var saved = Saved(database);
            var repository = saved.Repositories.Single();
            Assert.AreEqual(901L, repository.GitHubId, "Nothing from another repository is saved.");
            var workspace = saved.Workspaces.Single(entry => entry.Id == (result.Workspace ?? dest.Id));
            CollectionAssert.AreEquivalent(new[] { WorkspaceItemKind.Repository, WorkspaceItemKind.PullRequest },
                workspace.Items.Select(item => item.Kind).ToArray(), "No link from any page is kept.");
            Assert.AreEqual(Snapshot(saved), Snapshot(window.CatalogForTesting));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task PastedReferencesStillListLinksByName() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database) = TargetWindow(github, WorkspaceCatalog.Empty.AddWorkspace(dest));
        github.Overrides["github.com/else/renamed --json closingIssuesReferences"] =
            () => Task.FromResult("""{"closingIssuesReferences":[{"url":"https://github.com/else/renamed/issues/9"}]}""");
        try
        {
            await IdleAsync(window);
            var (added, message) = await window.AddReferenceAsync(dest.Id, "https://github.com/else/renamed/pull/42",
                TestContext.CancellationToken);
            await IdleAsync(window);

            Assert.IsTrue(added, message);
            var commands = github.Commands.Select(command => command[(command.IndexOf('|') + 1)..]).ToArray();
            Assert.IsTrue(commands.Any(command => command.EndsWith("--json closingIssuesReferences", StringComparison.Ordinal)));
            Assert.IsFalse(commands.Any(command => command.StartsWith("gh api graphql ", StringComparison.Ordinal)
                && command.Contains("closingIssuesReferences", StringComparison.Ordinal)), "A pasted reference has no verified ID.");
            CollectionAssert.AreEqual(new[] { 9 }, Issues(Saved(database), dest.Id));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("lookup", false, true)]
    [DataRow("lookup", true, true)]
    [DataRow("linked", false, true)]
    [DataRow("linked", true, true)]
    [DataRow("lookup", false, false)]
    [DataRow("lookup", true, false)]
    [DataRow("linked", false, false)]
    [DataRow("linked", true, false)]
    public Task AnExpiredSignInAfterTheTargetIsLeftIsGivenUp(string step, bool create, bool leave) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database, results) = await OpenTargetAsync(github, WorkspaceCatalog.Empty.AddWorkspace(dest), 42);
        var held = new Held();
        if (step == "lookup")
            github.Overrides["repositories/901"] = InOrder(Repository901, held);
        else
            github.Overrides[LinkedIssuesOf42] = InOrder(LinkedIssuesPage(901, 42, []), held);
        var authBar = window.FindControl<Border>("AuthBar")!;
        // A later request that succeeds, such as listing a created workspace, hides the bar again.
        var authShown = false;
        authBar.PropertyChanged += (_, change) =>
        {
            if (change.Property == Avalonia.Visual.IsVisibleProperty && authBar.IsVisible)
                authShown = true;
        };
        try
        {
            var before = Snapshot(Saved(database));
            ClickTarget(TargetTabMenu(window), create ? NewTargetWorkspace : dest.Name);
            await WaitForSignal(held.Waiting.Task);
            if (leave)
                KeyInput.Send(window.FindControl<ListBox>("ItemTabs")!, "<M-Left>");
            held.Release(LeakyFailure("auth"));
            await WaitFor(() => !results.IsEmpty, window);
            await IdleAsync(window);

            var result = results.Single();
            if (leave)
            {
                Assert.AreEqual(DiscoveryHandoffOutcome.Cancelled, result.Outcome, result.Message);
                Assert.IsFalse(authShown, "A given-up handoff doesn't ask to sign in.");
                Assert.AreEqual(before, Snapshot(Saved(database)));
                Assert.AreEqual(before, Snapshot(window.CatalogForTesting));
            }
            else
            {
                Assert.AreEqual(step == "lookup" ? DiscoveryHandoffOutcome.Failed
                    : create ? DiscoveryHandoffOutcome.Created : DiscoveryHandoffOutcome.Added, result.Outcome, result.Message);
                Assert.IsTrue(authShown, "The handoff still under way offers to sign in again.");
            }
            return true;
        }
        finally
        {
            held.Release();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("lookup after a linked item")]
    [DataRow("save after a linked item")]
    [DataRow("save under Settings")]
    public Task AFailedNewWorkspaceReportsOnlyWhileTheTargetHasTheStatus(string failure) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        github.Overrides["issue view 9 --repo github.com/else/renamed --json id,number,title,author,labels,state,stateReason,body,comments,createdAt,closedAt,assignees,milestone,reactionGroups"] =
            () => Task.FromResult("""{"number":9,"title":"Item 9","state":"OPEN","body":"[Linked](https://github.com/else/renamed/issues/10)"}""");
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var database = SeedCatalog(WorkspaceCatalog.Empty.AddWorkspace(dest));
        if (failure.StartsWith("save", StringComparison.Ordinal))
        {
            using var seed = new WorkspaceCatalogStore(database);
            seed.Load();
            seed.ExecuteForTesting("CREATE TRIGGER fail_save BEFORE INSERT ON workspaces BEGIN SELECT RAISE(ABORT, 'disk full'); END");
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
            ClickTarget(TargetTabMenu(window), NewTargetWorkspace);
            await WaitForSignal(held.Waiting.Task);

            var settings = window.FindControl<ToggleButton>("SettingsButton")!;
            string? status;
            if (failure == "save under Settings")
            {
                settings.IsChecked = true;
                settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                status = null;
            }
            else
            {
                var link = await FindWhileHeld<Button>(window.FindControl<StackPanel>("IssueContent")!, button => Equals(button.Content, "Linked"));
                Click(link);
                await WaitFor(() => window.FindControl<TextBlock>("IssueTitle")!.Text == "#10 Item 10", window);
                status = StatusText(window);
            }
            held.Release(failure.StartsWith("lookup", StringComparison.Ordinal) ? LeakyFailure("missing") : null);
            await WaitFor(() => !results.IsEmpty, window);
            await IdleAsync(window);

            var result = results.Single();
            Assert.AreEqual(DiscoveryHandoffOutcome.Failed, result.Outcome, result.Message);
            Assert.IsTrue(TargetViewShown(window));
            if (failure == "save under Settings")
                Assert.AreEqual(result.Message, StatusText(window), "Covering the target doesn't take its status.");
            else
            {
                Assert.AreEqual(status, StatusText(window), "The linked item's newer status stays.");
                Assert.AreEqual("#10 Item 10", window.FindControl<TextBlock>("IssueTitle")!.Text);
            }
            if (failure.StartsWith("save", StringComparison.Ordinal))
                Assert.AreEqual(result.Message, window.FindControl<TextBlock>("SettingsStatus")!.Text, "A failed save shows on Settings.");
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
    [DataRow("lookup")]
    [DataRow("save")]
    public Task AnAccountChangeEndsTheTargetsNewWorkspaceClaim(string pending) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database, results) = await OpenTargetAsync(github, WorkspaceCatalog.Empty.AddWorkspace(dest));
        var held = pending == "save" ? HoldNextSave(window) : new Held();
        if (pending == "lookup")
            github.Overrides["repositories/901"] = InOrder(Repository901, held);
        try
        {
            var before = Snapshot(Saved(database));
            ClickTarget(TargetTabMenu(window), NewTargetWorkspace);
            await WaitForSignal(held.Waiting.Task);
            window.ReloadAfterSignIn();
            await WaitFor(() => !TargetViewShown(window), window);
            held.Release();
            await WaitFor(() => !results.IsEmpty, window);
            await IdleAsync(window);

            var result = results.Single();
            var saved = Saved(database);
            if (pending == "lookup")
            {
                Assert.AreEqual(DiscoveryHandoffOutcome.Cancelled, result.Outcome);
                Assert.AreEqual(before, Snapshot(saved));
            }
            else
            {
                Assert.AreEqual(DiscoveryHandoffOutcome.Created, result.Outcome, "A save already under way lands and says so.");
                CollectionAssert.AreEqual(new[] { 9 }, Issues(saved, result.Workspace!.Value));
                Assert.AreNotEqual(result.Workspace, SelectedWorkspace(window), "The ended view's workspace is only listed.");
                Assert.AreEqual("Notifications", ShownDestination(window));
                Assert.AreEqual(1, window.FindControl<ListBox>("WorkspaceRail")!.Items.OfType<WorkspaceEntry>()
                    .Count(entry => entry.Id == result.Workspace));
                Assert.IsFalse(StatusText(window)?.Contains("Created", StringComparison.Ordinal) == true,
                    "The ended view's workspace doesn't report where the window went.");
            }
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
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public Task ATargetLookupAsksToSignInOnlyWhereItReportsItsFailure(bool create, bool linkedItem) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        github.Overrides["issue view 9 --repo github.com/else/renamed --json id,number,title,author,labels,state,stateReason,body,comments,createdAt,closedAt,assignees,milestone,reactionGroups"] =
            () => Task.FromResult("""{"number":9,"title":"Item 9","state":"OPEN","body":"[Linked](https://github.com/else/renamed/issues/10)"}""");
        var first = new WorkspaceRecord(Guid.NewGuid(), "First", []);
        var second = new WorkspaceRecord(Guid.NewGuid(), "Second", []);
        var (window, database, results) = await OpenTargetAsync(github, WorkspaceCatalog.Empty.AddWorkspace(first).AddWorkspace(second));
        var held = new Held();
        github.Overrides["repositories/901"] = InOrder(Repository901, held);
        var authBar = window.FindControl<Border>("AuthBar")!;
        // A later request that succeeds hides the bar again, so what matters is whether it was shown.
        var authShown = false;
        authBar.PropertyChanged += (_, change) =>
        {
            if (change.Property == Avalonia.Visual.IsVisibleProperty && authBar.IsVisible)
                authShown = true;
        };
        try
        {
            var workspaces = Saved(database).Workspaces.Length;
            ClickTarget(TargetTabMenu(window), create ? NewTargetWorkspace : first.Name);
            await WaitForSignal(held.Waiting.Task);
            // The sibling's save claims the item-change status while the first lookup is still under way.
            ClickTarget(TargetTabMenu(window), second.Name);
            await WaitFor(() => results.Count == 1, window);
            Assert.AreEqual(DiscoveryHandoffOutcome.Added, results.Single().Outcome);
            var status = "Added issue else/renamed#9 to Second.";
            await WaitFor(() => StatusText(window) == status, window);
            if (linkedItem)
            {
                Click(await FindWhileHeld<Button>(window.FindControl<StackPanel>("IssueContent")!, button => Equals(button.Content, "Linked")));
                await WaitFor(() => window.FindControl<TextBlock>("IssueTitle")!.Text == "#10 Item 10", window);
                status = StatusText(window);
            }
            authShown = false;
            held.Release(LeakyFailure("auth"));
            await WaitFor(() => results.Count == 2, window);
            await IdleAsync(window);

            var result = results.Last();
            Assert.AreEqual(DiscoveryHandoffOutcome.Failed, result.Outcome);
            Assert.AreEqual("Sign in to github.com again to add else/renamed#9.", result.Message);
            if (linkedItem)
            {
                Assert.AreEqual(status, StatusText(window), "The linked item's newer status stays.");
                Assert.IsFalse(authShown, "A failure that can't report itself doesn't ask to sign in either.");
            }
            else
            {
                Assert.AreEqual(result.Message, StatusText(window));
                Assert.IsTrue(authShown, "The failure that asks to sign in offers the way to.");
            }
            var saved = Saved(database);
            Assert.AreEqual(workspaces, saved.Workspaces.Length);
            CollectionAssert.AreEqual(Array.Empty<int>(), Issues(saved, first.Id));
            CollectionAssert.AreEqual(new[] { 9 }, Issues(saved, second.Id));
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
    public Task ATargetsNewWorkspaceThatTookTheWindowReportsAFailedUpdate() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Destination", []);
        var (window, database, results) = await OpenTargetAsync(github, WorkspaceCatalog.Empty.AddWorkspace(dest));
        var rail = window.FindControl<ListBox>("WorkspaceRail")!;
        var discovery = window.FindControl<ListBox>("DiscoveryRail")!;
        var destinationRow = (ListBoxItem)discovery.ContainerFromItem(discovery.SelectedItem!)!;
        var openName = AutomationProperties.GetName(destinationRow);
        var armed = false;
        string? nameWhenListing = null;
        // Listing the new workspace fails after the target has given the window to it. The product catches whatever
        // this throws, so the handler only records what it saw.
        rail.PropertyChanged += (_, change) =>
        {
            if (armed && change.Property == ItemsControl.ItemsSourceProperty)
            {
                armed = false;
                nameWhenListing = AutomationProperties.GetName(destinationRow);
                throw new InvalidOperationException("render failed");
            }
        };
        try
        {
            Assert.AreEqual("Back to Notifications", openName);
            armed = true;
            ClickTarget(TargetTabMenu(window), NewTargetWorkspace);
            await WaitFor(() => !results.IsEmpty, window);
            await IdleAsync(window);

            Assert.AreEqual("Notifications", nameWhenListing, "The target had ended before its new workspace was listed.");
            var result = results.Single();
            Assert.AreEqual(DiscoveryHandoffOutcome.Created, result.Outcome);
            Assert.AreEqual("Created Item 9, but the window couldn't be updated.", result.Message);
            // The failed listing leaves the rails as they were, so the destination row's name is what shows the target ended.
            Assert.AreEqual("Notifications", AutomationProperties.GetName(destinationRow));
            Assert.AreEqual(result.Message, StatusText(window));
            Assert.AreEqual(result.Message, window.FindControl<TextBlock>("SettingsStatus")!.Text);
            CollectionAssert.AreEqual(new[] { 9 }, Issues(Saved(database), result.Workspace!.Value));
            return true;
        }
        finally
        {
            armed = false;
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("fails after its sibling is added")]
    [DataRow("is added after its sibling fails")]
    [DataRow("fails under Settings after its sibling is added")]
    [DataRow("fails after its sibling is added and a linked item")]
    public Task TheLaterOfTwoTargetAddsReports(string order) => s_session.Dispatch(async Task<bool> () =>
    {
        const string Moved = "else/renamed#9 has moved or isn't the item this page listed.";
        var github = new TargetGitHub();
        github.Overrides["issue view 9 --repo github.com/else/renamed --json id,number,title,author,labels,state,stateReason,body,comments,createdAt,closedAt,assignees,milestone,reactionGroups"] =
            () => Task.FromResult("""{"number":9,"title":"Item 9","state":"OPEN","body":"[Linked](https://github.com/else/renamed/issues/10)"}""");
        var first = new WorkspaceRecord(Guid.NewGuid(), "First", []);
        var second = new WorkspaceRecord(Guid.NewGuid(), "Second", []);
        var (window, database, results) = await OpenTargetAsync(github, WorkspaceCatalog.Empty.AddWorkspace(first).AddWorkspace(second));
        var (earlier, later) = (new Held(), new Held());
        github.Overrides["repositories/901"] = InOrder(Repository901, earlier, later);
        var siblingFirst = order != "is added after its sibling fails";
        try
        {
            ClickTarget(TargetTabMenu(window), first.Name);
            await WaitForSignal(earlier.Waiting.Task);
            ClickTarget(TargetTabMenu(window), second.Name);
            await WaitForSignal(later.Waiting.Task);

            // The second add finishes first either way; the first one asked is the one reported last.
            later.Release(siblingFirst ? null : LeakyFailure("moved"));
            await WaitFor(() => results.Count == 1, window);
            var firstStatus = siblingFirst ? "Added issue else/renamed#9 to Second." : Moved;
            await WaitFor(() => StatusText(window) == firstStatus, window);
            string? status = null;
            if (order.Contains("Settings", StringComparison.Ordinal))
            {
                var settings = window.FindControl<ToggleButton>("SettingsButton")!;
                settings.IsChecked = true;
                settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            else if (order.EndsWith("linked item", StringComparison.Ordinal))
            {
                Click(await FindWhileHeld<Button>(window.FindControl<StackPanel>("IssueContent")!, button => Equals(button.Content, "Linked")));
                await WaitFor(() => window.FindControl<TextBlock>("IssueTitle")!.Text == "#10 Item 10", window);
                status = StatusText(window);
            }
            earlier.Release(siblingFirst ? LeakyFailure("moved") : null);
            await WaitFor(() => results.Count == 2, window);
            await IdleAsync(window);

            Assert.AreEqual(siblingFirst ? DiscoveryHandoffOutcome.Failed : DiscoveryHandoffOutcome.Added, results.Last().Outcome);
            Assert.AreEqual(status ?? (siblingFirst ? Moved : "Added issue else/renamed#9 to First."), StatusText(window),
                "The later result replaces the earlier one, but not a linked item's newer status.");
            var saved = Saved(database);
            CollectionAssert.AreEqual(siblingFirst ? Array.Empty<int>() : new[] { 9 }, Issues(saved, first.Id));
            CollectionAssert.AreEqual(siblingFirst ? new[] { 9 } : Array.Empty<int>(), Issues(saved, second.Id));
            Assert.AreEqual(Snapshot(saved), Snapshot(window.CatalogForTesting));
            return true;
        }
        finally
        {
            earlier.Release();
            later.Release();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}
