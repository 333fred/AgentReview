using AgentReview.Core;
using AgentReview.Desktop.Editor;
using AgentReview.Desktop.Palette;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    [TestMethod]
    [DataRow("add", "target", "auth", "Sign in to github.com again to add else/fourth#11.")]
    [DataRow("add", "target", "missing", "else/fourth#11 doesn't exist, or you don't have access to it.")]
    [DataRow("add", "target", "rate limit", "Couldn't add else/fourth#11: GitHub's rate limit was reached. Try again later.")]
    [DataRow("add", "target", "other", "Couldn't add else/fourth#11 from github.com.")]
    [DataRow("create", "target", "auth", "Sign in to github.com again to add else/fourth#11.")]
    [DataRow("create", "target", "other", "Couldn't add else/fourth#11 from github.com.")]
    [DataRow("add", "target, then returned", "other", "Couldn't add else/fourth#11 from github.com.")]
    [DataRow("create", "target, then returned", "other", "Couldn't add else/fourth#11 from github.com.")]
    [DataRow("add", "page, then target opened", "other", null)]
    [DataRow("create", "page, then target opened", "other", null)]
    public Task HandoffResolutionIsWordedForWhereItStarted(string handoff, string origin, string kind, string? expected) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var lookup = (Waiting: Signal(), Release: Signal());
        var (catalog, main) = MainWithItems();
        var (window, _) = TargetWindow(github, catalog);
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            var fromTarget = origin.StartsWith("target", StringComparison.Ordinal);
            if (fromTarget)
                Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(9))).Outcome);
            await IdleAsync(window);
            github.Overrides["repositories/904"] = async () =>
            {
                lookup.Waiting.TrySetResult();
                await lookup.Release.Task;
                throw LeakyFailure(kind);
            };
            var target = Target(11, 904, hint: "else/fourth");
            Task<DiscoveryHandoffResult> handing = handoff == "add"
                ? window.AddDiscoveryItemAsync(main.Id, target, TestContext.CancellationToken)
                : window.CreateWorkspaceFromDiscoveryAsync(target, TestContext.CancellationToken);
            await WaitForSignal(lookup.Waiting.Task);

            // Where the window is when the lookup fails is not where the handoff started.
            if (origin == "target, then returned")
            {
                KeyInput.Send(window.FindControl<ListBox>("ItemTabs")!, "<M-Left>");
                await WaitFor(() => !TargetViewShown(window), window);
            }
            else if (!fromTarget)
                Assert.AreEqual(TargetOpenOutcome.Opened, (await WaitForSignal(window.OpenGitHubTargetAsync(Target(9)))).Outcome);
            lookup.Release.SetResult();
            var result = await WaitForSignal(handing);
            await IdleAsync(window);

            Assert.AreEqual(DiscoveryHandoffOutcome.Failed, result.Outcome, result.Message);
            if (expected is null)
            {
                StringAssert.StartsWith(result.Message, "Couldn't add else/fourth#11: dial tcp: no such host",
                    "A page's own handoff keeps its existing wording.");
                return true;
            }
            Assert.AreEqual(expected, result.Message);
            AssertNoSecretShown(window, result.Message);
            var workspaces = window.CatalogForTesting.Workspaces;
            Assert.AreEqual(1, workspaces.Length, "A failed create saves nothing.");
            Assert.AreEqual(main.Items.Length, workspaces[0].Items.Length, "A failed add saves nothing.");
            return true;
        }
        finally
        {
            lookup.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("Main")]
    [DataRow("New workspace from this item…")]
    public Task TargetTabMenuHandoffIsWordedForTheTarget(string choice) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var (catalog, renamed) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "else", "renamed", GitHubId: 901));
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(renamed.Id)]);
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(main));
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            var opened = await window.OpenGitHubTargetAsync(Target(42));
            Assert.AreEqual(TargetOpenOutcome.Opened, opened.Outcome, opened.Message);
            await IdleAsync(window);
            // The menu looks linked issues up again under the name verified by ID, so that lookup is what fails.
            github.Overrides[LinkedIssuesOf42] = () => Task.FromException<string>(LeakyFailure("other"));
            var statuses = new List<string?>();
            var status = window.FindControl<TextBlock>("Status")!;
            status.PropertyChanged += (_, change) =>
            {
                if (change.Property == TextBlock.TextProperty)
                    statuses.Add(status.Text);
            };

            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            var row = tabs.ContainerFromIndex(0)!.GetVisualDescendants().OfType<Control>().First(control => control.ContextMenu is not null);
            row.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = row });
            var add = row.ContextMenu!.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Add to workspace"));
            add.Items.OfType<MenuItem>().Single(item => Equals(item.Header, choice)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            row.ContextMenu.Close();
            await WaitFor(() => statuses.Any(text => text?.Contains("linked issues", StringComparison.Ordinal) == true), window);
            await IdleAsync(window);

            var reported = statuses.Last(text => text?.Contains("linked issues", StringComparison.Ordinal) == true)!;
            StringAssert.EndsWith(reported, " Couldn't load linked issues from github.com.");
            AssertNoSecretShown(window, [.. statuses]);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AllFilesFailureStaysShownInAWorkspace() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        github.Overrides[$"repos/else/renamed/git/trees/{TargetHead}?recursive=1"] =
            () => Task.FromException<string>(new CommandException("dial tcp: no such host", null, 1, ""));
        var (catalog, renamed) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "else", "renamed", GitHubId: 901));
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(renamed.Id), WorkspaceItem.ForPullRequest(renamed.Id, 42)]);
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(main));
        try
        {
            await IdleAsync(window);
            SelectWorkspace(window, main.Id);
            await IdleAsync(window);
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            tabs.SelectedItem = tabs.Items.OfType<PullRequest>().Single();
            KeyInput.Send(tabs, "<CR>");
            await IdleAsync(window);
            StringAssert.StartsWith(window.FindControl<TextBlock>("DiffTitle")!.Text, "#42 ");

            const string expected = "Couldn't list repository files: dial tcp: no such host";
            var status = window.FindControl<TextBlock>("Status")!;
            await Click(window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AllFilesToggle")!, () => status.Text == expected);
            await IdleAsync(window);

            Assert.AreEqual(expected, status.Text, "The failure isn't replaced by the diff's own summary.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("lookup finishes first")]
    [DataRow("diff fails first")]
    [DataRow("lookup fails")]
    public Task LinkedItemChosenDuringTheFirstDiffOwnsTheView(string order) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var (window, database) = TargetWindow(github, WorkspaceCatalog.Empty);
        var diff = (Waiting: Signal(), Release: Signal());
        var lookup = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            var before = StoreBytes(database);
            github.Moving.HoldNextPullRequestDiff(diff.Waiting, diff.Release, LeakyFailure("other"));
            var opening = window.OpenGitHubTargetAsync(Target(42));
            await WaitForSignal(diff.Waiting.Task);
            await IdleAsync(window);
            github.Overrides["repos/else/renamed"] = async () =>
            {
                lookup.Waiting.TrySetResult();
                await lookup.Release.Task;
                return order == "lookup fails" ? throw LeakyFailure("other") : """{"id":901,"full_name":"else/renamed"}""";
            };
            Click(await LinkedIssueButton(window.FindControl<ReviewOverviewView>("ReviewOverview")!));
            await WaitForSignal(lookup.Waiting.Task);

            if (order == "lookup finishes first")
            {
                lookup.Release.SetResult();
                await WaitFor(() => window.FindControl<TextBlock>("IssueTitle")!.Text == "#7 Item 7", window);
                diff.Release.SetResult();
            }
            else
            {
                diff.Release.SetResult();
                Assert.AreEqual(TargetOpenOutcome.Superseded, (await WaitForSignal(opening)).Outcome);
                Assert.IsTrue(TargetViewShown(window), "The linked item chosen since keeps the view.");
                lookup.Release.SetResult();
            }
            var result = await WaitForSignal(opening);
            var status = window.FindControl<TextBlock>("Status")!;
            if (order == "lookup fails")
                await WaitFor(() => status.Text == "Couldn't open else/renamed#7 from github.com.", window);
            else
                await WaitFor(() => window.FindControl<TextBlock>("IssueTitle")!.Text == "#7 Item 7", window);
            await IdleAsync(window);

            Assert.AreEqual(TargetOpenOutcome.Superseded, result.Outcome, result.Message);
            Assert.IsTrue(TargetViewShown(window));
            Assert.IsNull(DiscoveryStatusOf(window));
            Assert.AreEqual(before, StoreBytes(database));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            diff.Release.TrySetResult();
            lookup.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(9, "click", "first load fails first")]
    [DataRow(9, "click", "reopen finishes first")]
    [DataRow(9, "<CR>", "first load fails first")]
    [DataRow(9, "<CR>", "reopen finishes first")]
    [DataRow(42, "click", "first load fails first")]
    [DataRow(42, "click", "reopen finishes first")]
    [DataRow(42, "<CR>", "first load fails first")]
    [DataRow(42, "<CR>", "reopen finishes first")]
    [DataRow(9, "click twice", "first load fails first")]
    [DataRow(42, "click twice", "reopen finishes first")]
    public Task ReopeningTheTabDuringTheFirstLoadOwnsTheView(int number, string how, string order) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var first = (Waiting: Signal(), Release: Signal(), Failure: (Exception?)LeakyFailure("other"));
        var reopen = (Waiting: Signal(), Release: Signal(), Failure: (Exception?)null);
        var (window, database) = TargetWindow(github, WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            var before = StoreBytes(database);
            if (number == 42)
                github.Moving.HoldNextPullRequestDiff(first.Waiting, first.Release, first.Failure);
            else
            {
                github.ItemLoads.Enqueue(first);
                github.ItemLoads.Enqueue(reopen);
            }
            var opening = window.OpenGitHubTargetAsync(Target(number));
            await WaitForSignal(first.Waiting.Task);
            await IdleAsync(window);

            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            tabs.SelectedIndex = 0;
            for (var times = how == "click twice" ? 2 : 1; times > 0; times--)
                if (how == "<CR>")
                    KeyInput.Send(tabs, "<CR>");
                else
                {
                    var row = (ListBoxItem)tabs.ContainerFromIndex(0)!;
                    row.RaiseEvent(new TappedEventArgs(InputElement.TappedEvent, null!) { Source = row });
                }
            if (number == 9)
                await WaitForSignal(reopen.Waiting.Task);

            if (order == "first load fails first")
            {
                first.Release.SetResult();
                Assert.AreEqual(TargetOpenOutcome.Superseded, (await WaitForSignal(opening)).Outcome);
                Assert.IsTrue(TargetViewShown(window), "The reopened tab keeps the view.");
                reopen.Release.SetResult();
            }
            else
            {
                reopen.Release.SetResult();
                if (number == 42)
                    await WaitFor(() => window.FindControl<ListBox>("ReviewFiles")!.ItemCount > 1, window);
                else
                    await WaitFor(() => window.FindControl<TextBlock>("IssueTitle")!.Text == "#9 Item 9", window);
                first.Release.SetResult();
            }
            var result = await WaitForSignal(opening);
            await IdleAsync(window);

            Assert.AreEqual(TargetOpenOutcome.Superseded, result.Outcome, result.Message);
            Assert.IsTrue(TargetViewShown(window));
            Assert.AreEqual($"#{number} Item {number}", window.FindControl<TextBlock>(number == 42 ? "DiffTitle" : "IssueTitle")!.Text);
            Assert.IsNull(DiscoveryStatusOf(window));
            Assert.AreEqual(before, StoreBytes(database));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            first.Release.TrySetResult();
            reopen.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("overview")]
    [DataRow("all files")]
    public Task ChoosingWithinTheFirstPullRequestStillFailsIt(string choice) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var (catalog, main) = MainWithItems();
        var (window, database) = TargetWindow(github, catalog);
        var diff = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            var (mainTabs, mainLayout) = await ArrangeMainAsync(window, main);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            var before = StoreContents(database);
            github.Moving.HoldNextPullRequestDiff(diff.Waiting, diff.Release, LeakyFailure("other"));
            var opening = window.OpenGitHubTargetAsync(Target(42));
            await WaitForSignal(diff.Waiting.Task);
            await IdleAsync(window);

            if (choice == "overview")
            {
                var files = window.FindControl<ListBox>("ReviewFiles")!;
                files.SelectedItem = files.Items.Cast<ReviewBrowserItem>().First();
                files.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            }
            else
                Click(window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AllFilesToggle")!);
            await IdleAsync(window);
            diff.Release.SetResult();
            var result = await WaitForSignal(opening);
            await IdleAsync(window);

            const string expected = "Couldn't load else/renamed#42 from github.com.";
            Assert.AreEqual(TargetOpenOutcome.Failed, result.Outcome, result.Message);
            Assert.AreEqual(expected, result.Message);
            Assert.AreEqual(expected, DiscoveryStatusOf(window));
            Assert.IsFalse(TargetViewShown(window));
            Assert.IsFalse(EverythingShown(window, visibleOnly: true).Any(text => text?.Contains("Item 42", StringComparison.Ordinal) == true));
            AssertNoSecretShown(window);
            AssertMainRestored(window, main, mainTabs, mainLayout, "behind the page");
            Assert.AreEqual(before, StoreContents(database));
            return true;
        }
        finally
        {
            diff.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    /// <summary>Main with an issue of a repository it has no checkout of, or with a pull request in a checkout of one.</summary>
    private (WorkspaceCatalog Catalog, WorkspaceRecord Main, string? Root) MainWithShownItem(TargetGitHub github, bool checkout)
    {
        if (!checkout)
        {
            var (plain, main) = MainWithItems();
            return (plain, main, null);
        }
        var root = Directory.CreateTempSubdirectory("target-restore-").FullName;
        github.Remotes[root] = "https://github.com/else/third.git";
        var (catalog, third) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "else", "third", root, GitHubId: 903));
        var withCheckout = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(third.Id), WorkspaceItem.ForPullRequest(third.Id, 42)]);
        return (catalog.AddWorkspace(withCheckout), withCheckout, root);
    }

    private static object? SelectedTab(ReviewWindow window) => window.FindControl<ListBox>("ItemTabs")!.SelectedItem;

    private static void AssertFocusOnDestination(ReviewWindow window, string name)
    {
        var rail = window.FindControl<ListBox>("DiscoveryRail")!;
        var row = rail.ContainerFromItem(rail.Items.OfType<IDiscoveryDestination>().Single(page => page.Name == name));
        var focused = window.FocusManager!.GetFocusedElement();
        Assert.AreSame(row, focused, $"Focus is on {name}'s row, not {focused}.");
    }

    private static string? ShownItemTitle(ReviewWindow window, bool pullRequest) =>
        window.FindControl<TextBlock>(pullRequest ? "DiffTitle" : "IssueTitle")!.Text;

    [TestMethod]
    [DataRow(false, "failed open")]
    [DataRow(false, "alt-left")]
    [DataRow(false, "rail")]
    [DataRow(true, "failed open")]
    [DataRow(true, "alt-left")]
    public Task LeavingATargetReopensTheWorkspacesItem(bool checkout, string how) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var (catalog, main, root) = MainWithShownItem(github, checkout);
        var (window, database) = TargetWindow(github, catalog);
        try
        {
            await IdleAsync(window);
            SelectWorkspace(window, main.Id);
            await IdleAsync(window);
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            tabs.SelectedItem = checkout ? tabs.Items.OfType<PullRequest>().Single() : tabs.Items.OfType<Issue>().Single();
            KeyInput.Send(tabs, "<CR>");
            await IdleAsync(window);
            var title = ShownItemTitle(window, checkout)!;
            StringAssert.StartsWith(title, checkout ? "#42 " : "#10 ");
            var layout = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!.Layout.ToJson();
            var mainTabs = TabsOf(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            var before = StoreContents(database);

            if (how == "failed open")
                github.ItemFailure = LeakyFailure("other");
            var result = await window.OpenGitHubTargetAsync(Target(9));
            await IdleAsync(window);
            if (how == "alt-left")
                KeyInput.Send(window.FindControl<ListBox>("ItemTabs")!, "<M-Left>");
            else if (how == "rail")
            {
                var rail = window.FindControl<ListBox>("DiscoveryRail")!;
                var row = (ListBoxItem)rail.ContainerFromItem(rail.SelectedItem!)!;
                row.RaiseEvent(new TappedEventArgs(InputElement.TappedEvent, null!) { Source = row });
            }
            await IdleAsync(window);

            Assert.AreEqual(how == "failed open" ? TargetOpenOutcome.Failed : TargetOpenOutcome.Opened, result.Outcome, result.Message);
            Assert.AreEqual("Notifications", ShownDestination(window));
            if (how != "failed open")
                AssertFocusOnDestination(window, "Notifications");
            AssertMainRestored(window, main, mainTabs, layout, "behind the page");
            Assert.AreEqual(title, ShownItemTitle(window, checkout), "Main's item is shown again behind the page.");
            Assert.IsNotNull(SelectedTab(window));
            Assert.AreEqual(before, StoreContents(database));

            SelectWorkspace(window, main.Id);
            await IdleAsync(window);
            Assert.AreEqual("Main", ShownWorkspace(window));
            Assert.AreEqual(title, ShownItemTitle(window, checkout));
            Assert.IsTrue(window.FindControl<TextBlock>(checkout ? "DiffTitle" : "IssueTitle")!.IsEffectivelyVisible);
            Assert.AreEqual(title[1..title.IndexOf(' ')], SelectedTab(window) switch
            {
                Issue issue => issue.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                PullRequest request => request.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => null,
            });
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            await CloseAsync(window);
            if (root is not null)
                Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("item", "failed open")]
    [DataRow("item", "alt-left")]
    [DataRow("workspace", "failed open")]
    [DataRow("workspace", "alt-left")]
    public Task LeavingATargetSkipsWhatWasRemovedMeanwhile(string removed, string how) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var (catalog, main) = MainWithItems();
        var third = catalog.Repositories.Single();
        var (window, _) = TargetWindow(github, catalog);
        var load = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            SelectWorkspace(window, main.Id);
            await IdleAsync(window);
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            tabs.SelectedItem = tabs.Items.OfType<Issue>().Single();
            KeyInput.Send(tabs, "<CR>");
            await IdleAsync(window);
            Assert.AreEqual("#10 Item 10", ShownItemTitle(window, false));
            SelectDestination(window, "Notifications");
            await IdleAsync(window);

            github.ItemGate = load;
            if (how == "failed open")
                github.ItemFailure = LeakyFailure("other");
            var opening = window.OpenGitHubTargetAsync(Target(9));
            await WaitForSignal(load.Waiting.Task);
            if (removed == "item")
                Assert.AreEqual("Removed issue #10 from Main.", await window.SetWorkspaceItemAsync(main.Id, new ReviewWindow.ItemTarget(
                    WorkspaceItem.ForIssue(third.Id, 10), third.Id, "issue #10", "Item 10", ReviewWindow.LoadOrigin.Ordinary), include: false));
            else
            {
                var saved = window.FindControl<ListBox>("SavedWorkspaces")!;
                saved.SelectedItem = saved.Items.OfType<WorkspaceEntry>().Single();
                var previous = window.CatalogEditsForTesting;
                window.FindControl<Button>("RemoveWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitFor(() => !ReferenceEquals(previous, window.CatalogEditsForTesting), window);
                await WaitForSignal(window.CatalogEditsForTesting);
                Assert.AreEqual(0, window.CatalogForTesting.Workspaces.Length);
            }
            load.Release.SetResult();
            var result = await WaitForSignal(opening);
            await IdleAsync(window);
            if (how == "alt-left")
            {
                Assert.AreEqual(TargetOpenOutcome.Opened, result.Outcome, result.Message);
                KeyInput.Send(window.FindControl<ListBox>("ItemTabs")!, "<M-Left>");
                await IdleAsync(window);
            }
            else
                Assert.AreEqual(TargetOpenOutcome.Failed, result.Outcome, result.Message);

            Assert.AreEqual("Notifications", ShownDestination(window));
            var active = typeof(ReviewWindow).GetField("_activeWorkspaceId",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window);
            Assert.AreEqual(removed == "item" ? main.Id : null, active);
            Assert.IsFalse(window.FindControl<ListBox>("ItemTabs")!.Items.OfType<Issue>().Any(), "Nothing removed comes back.");
            Assert.IsNull(SelectedTab(window));
            if (removed == "item")
            {
                SelectWorkspace(window, main.Id);
                await IdleAsync(window);
                Assert.AreEqual("Main", ShownWorkspace(window));
            }
            var stale = EverythingShown(window, visibleOnly: true).Where(text => text?.Contains("Item 10", StringComparison.Ordinal) == true
                || text?.Contains("Item 9", StringComparison.Ordinal) == true).ToArray();
            Assert.AreEqual(0, stale.Length, "No document is left from before: " + string.Join("; ", stale));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            load.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("auth", "Sign in to github.com again to load else/renamed#9.")]
    [DataRow("other", "Couldn't load else/renamed#9 from github.com.")]
    [DataRow("not an object", "GitHub gave an unexpected answer for else/renamed#9.")]
    [DataRow("number body", "GitHub gave an unexpected answer for else/renamed#9.")]
    [DataRow("list body", "GitHub gave an unexpected answer for else/renamed#9.")]
    [DataRow("null body", "No description provided.")]
    public Task GoToPreviewInATargetIsWordedForIt(string kind, string expected) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var (window, _) = TargetWindow(github, WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(9))).Outcome);
            await IdleAsync(window);
            var answer = kind switch
            {
                "not an object" => $"""["token {TargetSecret}"]""",
                "number body" => $$"""{"note":"token {{TargetSecret}}","body":123}""",
                "list body" => $$"""{"note":"token {{TargetSecret}}","body":["token {{TargetSecret}}"]}""",
                "null body" => """{"body":null}""",
                _ => null,
            };
            github.Overrides["--json body"] = answer is not null ? () => Task.FromResult(answer)
                : () => Task.FromException<string>(LeakyFailure(kind));

            Assert.IsTrue(window.OpenGoTo(GoToSources.Tabs));
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            bool Shows(string text) => palette.RichPreview.IsVisible && palette.RichPreview.GetVisualDescendants().OfType<TextBlock>()
                .Any(shown => (shown.Text ?? shown.Inlines?.Text) == text);
            await WaitFor(() => Shows(expected), window);
            await IdleAsync(window);

            AssertNoSecretShown(window);
            Assert.IsFalse(Shows("Loading description…"), "The description doesn't stay loading.");
            if (kind is "not an object" or "number body" or "list body")
            {
                github.Overrides.TryRemove("--json body", out _);
                palette.Close(restoreFocus: false);
                Assert.IsTrue(window.OpenGoTo(GoToSources.Tabs));
                await WaitFor(() => Shows("Body"), window);
            }
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("alt-left")]
    [DataRow("rail <CR>")]
    [DataRow("rail <Space>")]
    [DataRow("rail tap")]
    public Task ReturningDuringACreateKeepsTheDestination(string how) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var gate = (Waiting: Signal(), Release: Signal());
        var (window, database) = TargetWindow(github, WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(9))).Outcome);
            await IdleAsync(window);
            github.Overrides["repositories/903"] = async () =>
            {
                gate.Waiting.TrySetResult();
                await gate.Release.Task;
                return """{"id":903,"full_name":"else/third"}""";
            };
            var creating = window.CreateWorkspaceFromDiscoveryAsync(Target(10, 903, hint: "else/third"), TestContext.CancellationToken);
            await WaitForSignal(gate.Waiting.Task);

            var rail = window.FindControl<ListBox>("DiscoveryRail")!;
            var row = (ListBoxItem)rail.ContainerFromItem(rail.SelectedItem!)!;
            if (how == "alt-left")
                KeyInput.Send(window.FindControl<ListBox>("ItemTabs")!, "<M-Left>");
            else if (how == "rail tap")
                row.RaiseEvent(new TappedEventArgs(InputElement.TappedEvent, null!) { Source = row });
            else
            {
                row.Focus();
                KeyInput.Send(row, how[5..]);
            }
            await IdleAsync(window);
            Assert.IsFalse(TargetViewShown(window));
            gate.Release.SetResult();
            var created = await WaitForSignal(creating);
            await IdleAsync(window);

            Assert.AreEqual(DiscoveryHandoffOutcome.Created, created.Outcome, created.Message);
            Assert.AreEqual("Notifications", ShownDestination(window), "Returning is newer than the create, so the page stays.");
            Assert.IsNull(ShownWorkspace(window));
            var workspaces = window.CatalogForTesting.Workspaces;
            Assert.AreEqual(1, workspaces.Length, "The created workspace is saved.");
            Assert.AreEqual(1, window.FindControl<ListBox>("WorkspaceRail")!.Items.OfType<WorkspaceEntry>().Count(entry => entry.Id == workspaces[0].Id),
                "It's listed once.");
            using var store = new WorkspaceCatalogStore(database);
            Assert.AreEqual(1, store.Load().Workspaces.Length);
            return true;
        }
        finally
        {
            gate.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("focus moved to Refresh")]
    [DataRow("another destination chosen")]
    [DataRow("another destination chosen while listing")]
    public Task ReturningKeepsWhatTheUserChoseWhileTheItemReopens(string meanwhile) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var (catalog, main, _) = MainWithShownItem(github, checkout: false);
        var (window, _) = TargetWindow(github, catalog);
        var reopen = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            SelectWorkspace(window, main.Id);
            await IdleAsync(window);
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            tabs.SelectedItem = tabs.Items.OfType<Issue>().Single();
            KeyInput.Send(tabs, "<CR>");
            await IdleAsync(window);
            Assert.AreEqual("#10 Item 10", ShownItemTitle(window, false));
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(9))).Outcome);
            await IdleAsync(window);

            // Holding the workspace's listing catches the reopen before it checks for a newer choice; holding the item, after.
            if (meanwhile.EndsWith("while listing", StringComparison.Ordinal))
                github.Overrides["repositories/903"] = async () =>
                {
                    reopen.Waiting.TrySetResult();
                    await reopen.Release.Task;
                    return """{"id":903,"full_name":"else/third"}""";
                };
            else
                github.ItemGate = reopen;
            KeyInput.Send(window.FindControl<ListBox>("ItemTabs")!, "<M-Left>");
            await WaitForSignal(reopen.Waiting.Task);
            Assert.AreEqual("Notifications", ShownDestination(window));
            AssertFocusOnDestination(window, "Notifications");
            var rail = window.FindControl<ListBox>("DiscoveryRail")!;
            var other = rail.Items.OfType<IDiscoveryDestination>().Single(page => page.Name == "Insertions and flows");
            Control chosen;
            if (meanwhile == "focus moved to Refresh")
            {
                chosen = window.FindControl<Button>("DiscoveryRefresh")!;
                chosen.Focus(NavigationMethod.Tab);
            }
            else
            {
                chosen = (ListBoxItem)rail.ContainerFromItem(other)!;
                chosen.Focus(NavigationMethod.Directional);
                KeyInput.Send(chosen, "<CR>");
            }
            // The held reopen keeps the window busy, so this waits for the choice itself rather than for idle.
            await WaitFor(() => ReferenceEquals(chosen, window.FocusManager!.GetFocusedElement())
                && (meanwhile == "focus moved to Refresh" || ShownDestination(window) == "Insertions and flows"), window);
            var commandsAtChoice = github.Commands.Count;
            reopen.Release.SetResult();
            await IdleAsync(window);

            Assert.AreEqual(meanwhile == "focus moved to Refresh" ? "Notifications" : "Insertions and flows", ShownDestination(window));
            Assert.AreSame(chosen, window.FocusManager!.GetFocusedElement(), "What the user chose meanwhile keeps focus.");
            if (meanwhile != "focus moved to Refresh")
                Assert.IsNull(DiscoveryStatusOf(window));
            if (meanwhile.EndsWith("while listing", StringComparison.Ordinal))
                Assert.IsFalse(github.Commands.Skip(commandsAtChoice).Any(command => command.Contains("issue view 10", StringComparison.Ordinal)),
                    "A reopen the newer choice replaced doesn't go on to load the item.");
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            reopen.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("add", "target", "save")]
    [DataRow("add", "target", "update")]
    [DataRow("create", "target", "save")]
    [DataRow("create", "target", "update")]
    [DataRow("add", "page", "save")]
    [DataRow("create", "page", "update")]
    public Task HandoffFailuresOfAnyKindAreWordedForWhereTheyStarted(string handoff, string origin, string failure) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var (catalog, main) = MainWithItems();
        var database = SeedCatalog(catalog);
        // Neither failure is gh's: a save the store rejects, and the window failing to show a saved change.
        if (failure == "save")
        {
            using var seed = new WorkspaceCatalogStore(database);
            seed.Load();
            seed.ExecuteForTesting($"""
                CREATE TRIGGER reject_{handoff} BEFORE INSERT ON {(handoff == "add" ? "workspace_items" : "workspaces")}
                BEGIN SELECT RAISE(FAIL, 'rejected token {TargetSecret}'); END;
                """);
        }
        var window = new ReviewWindow(null, github.Service(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time) { LaunchTargetUri = _ => Task.FromResult(true) };
        window.Show();
        try
        {
            await IdleAsync(window);
            SelectWorkspace(window, main.Id);
            await IdleAsync(window);
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            tabs.SelectedItem = tabs.Items.OfType<Issue>().Single();
            KeyInput.Send(tabs, "<CR>");
            await IdleAsync(window);
            Assert.AreEqual("#10 Item 10", ShownItemTitle(window, false));
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            if (origin == "target")
                Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(9))).Outcome);
            await IdleAsync(window);
            if (failure == "update")
                window.WorkspaceListsUpdatingForTesting = () =>
                {
                    window.WorkspaceListsUpdatingForTesting = null;
                    throw new InvalidOperationException($"render failed with token {TargetSecret}");
                };
            // The settings line is hidden and rewritten as the handoff settles, so every value it took counts.
            var settingsShown = new List<string?>();
            window.FindControl<TextBlock>("SettingsStatus")!.PropertyChanged += (_, change) =>
            {
                if (change.Property == TextBlock.TextProperty)
                    settingsShown.Add(change.NewValue as string);
            };

            var target = Target(11, 903, hint: "else/third");
            var result = handoff == "add"
                ? await window.AddDiscoveryItemAsync(main.Id, target, TestContext.CancellationToken)
                : await window.CreateWorkspaceFromDiscoveryAsync(target, TestContext.CancellationToken);
            await IdleAsync(window);

            var settings = window.FindControl<TextBlock>("SettingsStatus")!.Text;
            if (origin == "page")
            {
                StringAssert.Contains(result.Message, TargetSecret, "A page's own handoff keeps its existing wording.");
                return true;
            }
            Assert.AreEqual((handoff, failure) switch
            {
                (_, "save") => "Couldn't add else/third#11 from github.com.",
                ("add", _) => "Added issue else/third#11 to Main, but the window couldn't be updated.",
                _ => "Created Item 11, but the window couldn't be updated.",
            }, result.Message);
            Assert.AreEqual(failure == "save" ? DiscoveryHandoffOutcome.Failed
                : handoff == "add" ? DiscoveryHandoffOutcome.Added : DiscoveryHandoffOutcome.Created, result.Outcome);
            Assert.AreEqual(result.Message, settings);
            AssertNoSecretShown(window, [result.Message, settings, .. settingsShown]);
            if (failure == "save")
                return true;

            // The saved change stands while the target stays shown, with no workspace made active behind it.
            Assert.IsTrue(TargetViewShown(window));
            Assert.AreEqual("Notifications", (window.FindControl<ListBox>("DiscoveryRail")!.SelectedItem as IDiscoveryDestination)?.Name);
            Assert.AreEqual("#9 Item 9", ShownItemTitle(window, false));
            var third = catalog.Repositories.Single();
            bool Added(WorkspaceItem item) => item is { Kind: WorkspaceItemKind.Issue, Number: 11 } && item.RepositoryId == third.Id;
            using (var store = new WorkspaceCatalogStore(database))
                foreach (var saved in new[] { store.Load(), window.CatalogForTesting })
                {
                    Assert.AreEqual(handoff == "add" ? 1 : 2, saved.Workspaces.Length);
                    Assert.AreEqual(1, saved.Workspaces.SelectMany(workspace => workspace.Items).Count(Added),
                        "The handed-off issue is saved once.");
                    if (handoff == "add")
                        Assert.IsTrue(saved.Workspaces.Single().Items.Any(Added));
                }
            var refresh = window.GetVisualDescendants().OfType<Button>()
                .Single(button => Avalonia.Automation.AutomationProperties.GetName(button) == "Refresh workspace items");
            Assert.IsTrue(refresh.IsEffectivelyVisible && refresh.IsEffectivelyEnabled, "Refresh is there to click in the target view.");
            var commandsBeforeRefresh = github.Commands.Count;
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.AreEqual(commandsBeforeRefresh, github.Commands.Count, "Refresh doesn't list Main behind the target: "
                + string.Join("; ", github.Commands.Skip(commandsBeforeRefresh)));
            Assert.IsTrue(TargetViewShown(window));
            Assert.AreEqual("#9 Item 9", ShownItemTitle(window, false));
            AssertNoSecretShown(window);

            KeyInput.Send(window.FindControl<ListBox>("ItemTabs")!, "<M-Left>");
            await IdleAsync(window);
            Assert.AreEqual("Notifications", ShownDestination(window));
            Assert.IsFalse(TargetViewShown(window));
            var active = typeof(ReviewWindow).GetField("_activeWorkspaceId",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window);
            Assert.AreEqual(main.Id, active, "Main is restored behind the page, not the created workspace.");
            Assert.AreEqual("#10 Item 10", ShownItemTitle(window, false), "Main's item is reopened behind the page.");
            var rail = window.FindControl<ListBox>("WorkspaceRail")!.Items.OfType<WorkspaceEntry>().ToArray();
            // The window wasn't updated, so its lists are as they were; nothing in them is doubled.
            Assert.AreEqual(rail.Length, rail.Select(entry => entry.Id).Distinct().Count());
            Assert.AreEqual(1, rail.Count(entry => entry.Id == main.Id));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("target", "auth", "Sign in to github.com again to open else/third#10.")]
    [DataRow("target", "other", "Couldn't open else/third#10 from github.com.")]
    [DataRow("ordinary", "auth", null)]
    [DataRow("ordinary", "other", null)]
    public Task OpeningALinkedIssueOnGitHubIsWordedForWhereItsViewWasBuilt(string origin, string kind, string? expected) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        github.Overrides["issue view 9 --repo github.com/else/renamed --json id,number,title,author,labels,state,stateReason,body,comments,createdAt,closedAt,assignees,milestone,reactionGroups"] =
            () => Task.FromResult("""{"number":9,"title":"Item 9","state":"OPEN","body":"[Other](https://github.com/else/third/issues/10)"}""");
        var catalog = WorkspaceCatalog.Empty;
        WorkspaceRecord? main = null;
        if (origin == "ordinary")
        {
            (catalog, var renamed) = catalog.AddRepository(new(Guid.NewGuid(), "else", "renamed", GitHubId: 901));
            main = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(renamed.Id), WorkspaceItem.ForIssue(renamed.Id, 9)]);
            catalog = catalog.AddWorkspace(main);
        }
        var (window, _) = TargetWindow(github, catalog);
        try
        {
            await IdleAsync(window);
            if (main is not null)
            {
                SelectWorkspace(window, main.Id);
                await IdleAsync(window);
                var tabs = window.FindControl<ListBox>("ItemTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<Issue>().Single();
                KeyInput.Send(tabs, "<CR>");
            }
            else
                Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(9))).Outcome);
            await IdleAsync(window);
            var content = window.FindControl<StackPanel>("IssueContent")!;
            content.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Other"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.AreEqual("#10 Item 10", window.FindControl<TextBlock>("IssueTitle")!.Text);
            if (origin == "target")
                Assert.IsTrue(TargetViewShown(window), "The linked issue opens inside the target view.");

            // The linked issue's repository isn't the one shown, so opening it on GitHub reads its current name first.
            github.Overrides["repositories/903"] = () => Task.FromException<string>(LeakyFailure(kind));
            content.GetVisualDescendants().OfType<Button>().Single(button => button.Content is TextBlock { Text: "Open on GitHub ↗" })
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);

            var status = window.FindControl<TextBlock>("Status")!.Text;
            Assert.AreEqual(kind == "auth", window.FindControl<Border>("AuthBar")!.IsVisible, "Expired sign-in still offers to sign in again.");
            if (expected is null)
            {
                StringAssert.Contains(status, TargetSecret, "An ordinary view keeps its existing wording.");
                return true;
            }
            Assert.AreEqual(expected, status);
            AssertNoSecretShown(window, status, window.FindControl<TextBlock>("SettingsStatus")!.Text);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("string", "open")]
    [DataRow("null", "open")]
    [DataRow("string", "add from page")]
    [DataRow("null", "add from page")]
    [DataRow("string", "create from page")]
    [DataRow("null", "create from page")]
    [DataRow("string", "add from target")]
    [DataRow("null", "add from target")]
    [DataRow("string", "create from target")]
    [DataRow("null", "create from target")]
    public Task AnItemWhoseNumberIsntANumberFailsWhereItWasAsked(string shape, string path) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var (catalog, main) = MainWithItems();
        var (window, database) = TargetWindow(github, catalog);
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            if (path.EndsWith("from target", StringComparison.Ordinal))
                Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(9))).Outcome);
            await IdleAsync(window);
            var number = path == "open" ? 9 : 11;
            var repository = path == "open" ? "else/renamed" : "else/third";
            var malformed = $$"""{"number":{{(shape == "string" ? $"\"{number}\"" : "null")}},"title":"token {{TargetSecret}}"}""";
            var key = $"repos/{repository}/issues/{number}";
            github.Overrides[key] = () => Task.FromResult(malformed);
            var before = StoreContents(database);

            if (path == "open")
            {
                var opened = await WaitForSignal(window.OpenGitHubTargetAsync(Target(9)));
                await IdleAsync(window);
                Assert.AreEqual(TargetOpenOutcome.Failed, opened.Outcome, opened.Message);
                Assert.AreEqual("GitHub gave an unexpected answer for old/hint#9.", opened.Message);
                Assert.AreEqual(opened.Message, DiscoveryStatusOf(window), "The open's progress is replaced by its failure.");
                Assert.IsFalse(TargetViewShown(window));
                AssertNoSecretShown(window);

                // The failure leaves nothing behind that stops a later, valid open.
                github.Overrides.TryRemove(key, out _);
                var again = await window.OpenGitHubTargetAsync(Target(9));
                await IdleAsync(window);
                Assert.AreEqual(TargetOpenOutcome.Opened, again.Outcome, again.Message);
                Assert.AreEqual("#9 Item 9", ShownItemTitle(window, false));
                Assert.IsNull(DiscoveryStatusOf(window));
                Assert.AreEqual(before, StoreContents(database));
                return true;
            }

            var target = Target(11, 903, hint: "else/third");
            var result = path.StartsWith("add", StringComparison.Ordinal)
                ? await WaitForSignal(window.AddDiscoveryItemAsync(main.Id, target, TestContext.CancellationToken))
                : await WaitForSignal(window.CreateWorkspaceFromDiscoveryAsync(target, TestContext.CancellationToken));
            await IdleAsync(window);
            Assert.AreEqual(DiscoveryHandoffOutcome.Failed, result.Outcome, result.Message);
            Assert.AreEqual(path.EndsWith("from target", StringComparison.Ordinal)
                ? "GitHub gave an unexpected answer for else/third#11."
                : "Couldn't add else/third#11: GitHub CLI returned no pull request or issue.", result.Message);
            Assert.AreEqual(before, StoreContents(database), "Nothing is saved for an item that couldn't be read.");
            Assert.AreEqual(1, window.CatalogForTesting.Workspaces.Length);
            AssertNoSecretShown(window, result.Message, window.FindControl<TextBlock>("SettingsStatus")!.Text);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("target")]
    [DataRow("ordinary")]
    public Task APullRequestHeadThatIsntTextFailsItsLoad(string where) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        // Only the reread of the head after the patch loads is malformed; the details it's compared with are valid.
        github.Overrides["--json headRefOid"] = () => Task.FromResult($$"""{"headRefOid":12345,"note":"token {{TargetSecret}}"}""");
        WorkspaceCatalog catalog;
        WorkspaceRecord main;
        if (where == "target")
            (catalog, main) = MainWithItems();
        else
        {
            (catalog, var renamed) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "else", "renamed", GitHubId: 901));
            main = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(renamed.Id), WorkspaceItem.ForPullRequest(renamed.Id, 42)]);
            catalog = catalog.AddWorkspace(main);
        }
        var (window, _) = TargetWindow(github, catalog);
        try
        {
            await IdleAsync(window);
            var loading = window.FindControl<ProgressBar>("Loading")!;
            if (where == "ordinary")
            {
                SelectWorkspace(window, main.Id);
                await IdleAsync(window);
                var tabs = window.FindControl<ListBox>("ItemTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<PullRequest>().Single();
                KeyInput.Send(tabs, "<CR>");
                await WaitFor(() => window.FindControl<TextBlock>("Status")!.Text == "GitHub did not return a valid pull request head.", window);
                await IdleAsync(window);
                Assert.IsFalse(loading.IsIndeterminate, "The failed load stops loading.");
                return true;
            }

            var (mainTabs, mainLayout) = await ArrangeMainAsync(window, main);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            var result = await WaitForSignal(window.OpenGitHubTargetAsync(Target(42)));
            await IdleAsync(window);

            const string expected = "GitHub gave an unexpected answer for else/renamed#42.";
            Assert.AreEqual(TargetOpenOutcome.Failed, result.Outcome, result.Message);
            Assert.AreEqual(expected, result.Message);
            Assert.AreEqual(expected, DiscoveryStatusOf(window));
            Assert.IsFalse(TargetViewShown(window));
            Assert.IsFalse(loading.IsIndeterminate, "The failed load stops loading.");
            Assert.IsFalse(EverythingShown(window, visibleOnly: true).Any(text => text?.Contains("Item 42", StringComparison.Ordinal) == true));
            AssertMainRestored(window, main, mainTabs, mainLayout, "behind the page");
            AssertNoSecretShown(window);

            github.Overrides.TryRemove("--json headRefOid", out _);
            var again = await WaitForSignal(window.OpenGitHubTargetAsync(Target(42)));
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Opened, again.Outcome, again.Message);
            Assert.IsTrue(TargetViewShown(window));
            Assert.IsNull(DiscoveryStatusOf(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("preview", "auth", "target")]
    [DataRow("preview", "other", "target")]
    [DataRow("preview", "other", "ordinary")]
    [DataRow("symbols", "other", "target")]
    [DataRow("symbols", "other", "ordinary")]
    [DataRow("code", "other", "target")]
    [DataRow("code", "other", "ordinary")]
    public Task AFileReadFromGitHubIsWordedForWhereItWasShown(string surface, string kind, string where) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        // Only changed lines are in the patch, so code commands read the rest of the file from GitHub too.
        github.Overrides["--color never"] = () => Task.FromResult("""
            diff --git a/Parser.cs b/Parser.cs
            --- a/Parser.cs
            +++ b/Parser.cs
            @@ -10 +10 @@
            -class OldName {}
            +class NewName {}
            """);
        github.Overrides[$"repos/else/renamed/contents/Parser.cs?ref={TargetHead}"] = () => Task.FromException<string>(LeakyFailure(kind));
        var (catalog, renamed) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "else", "renamed", GitHubId: 901));
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(renamed.Id), WorkspaceItem.ForPullRequest(renamed.Id, 42)]);
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(main));
        try
        {
            await IdleAsync(window);
            if (where == "target")
            {
                SelectDestination(window, "Notifications");
                await IdleAsync(window);
                Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(42))).Outcome);
            }
            else
            {
                SelectWorkspace(window, main.Id);
                await IdleAsync(window);
                var tabs = window.FindControl<ListBox>("ItemTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<PullRequest>().Single();
                KeyInput.Send(tabs, "<CR>");
            }
            await IdleAsync(window);
            StringAssert.StartsWith(window.FindControl<TextBlock>("DiffTitle")!.Text, "#42 ");
            var files = window.FindControl<ListBox>("ReviewFiles")!;
            files.SelectedItem = files.Items.OfType<ReviewBrowserItem>().Single(item => item.Path == "Parser.cs");
            files.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await IdleAsync(window);

            var fixedWording = kind == "auth" ? "Sign in to github.com again to load a file of else/renamed."
                : "Couldn't load a file of else/renamed from github.com.";
            var (prefix, expected) = surface switch
            {
                "preview" => ("", fixedWording),
                "symbols" => ("Couldn't find symbols: ", fixedWording),
                _ => ("Couldn't show hover information: ", fixedWording),
            };
            var status = window.FindControl<TextBlock>("Status")!;
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            IEnumerable<string?> PaletteText() => palette.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible)
                .Select(text => text.Text ?? text.Inlines?.Text);
            Func<string?, bool> shows = where == "target"
                ? text => text == prefix + expected
                : text => text?.StartsWith(prefix + "dial tcp: no such host", StringComparison.Ordinal) == true;
            if (surface == "code")
            {
                var diff = window.FindControl<DocumentSurface>("Diff")!;
                diff.MoveCaretTo(diff.Blocks.OfType<DiffBlock>().Single(), 0, 0);
                diff.Focus();
                KeyInput.Send(diff, "K");
                await WaitFor(() => shows(status.Text), window);
            }
            else
            {
                Assert.IsTrue(window.OpenGoTo(surface == "preview" ? GoToSources.Files : GoToSources.DocumentSymbols));
                await WaitFor(() => PaletteText().Any(shows), window);
            }
            await IdleAsync(window);

            if (where == "target")
            {
                Assert.IsTrue(TargetViewShown(window));
                AssertNoSecretShown(window, status.Text, window.FindControl<TextBlock>("SettingsStatus")!.Text);
            }
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("""{}""")]
    [DataRow("""{"tree":null}""")]
    [DataRow("""{"tree":[null]}""")]
    [DataRow("""{"tree":[{"type":"blob"}]}""")]
    public Task AFileListThatIsntAListFailsItsLoad(string answer) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var key = $"repos/else/renamed/git/trees/{TargetHead}?recursive=1";
        var (window, _) = TargetWindow(github, WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(42))).Outcome);
            await IdleAsync(window);
            var leaky = answer == "{}" ? $$"""{"note":"token {{TargetSecret}}"}""" : answer.Insert(1, $"\"note\":\"token {TargetSecret}\",");
            github.Overrides[key] = () => Task.FromResult(leaky);
            var status = window.FindControl<TextBlock>("Status")!;
            var files = window.FindControl<ListBox>("ReviewFiles")!;
            var allFiles = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AllFilesToggle")!;

            const string expected = "GitHub gave an unexpected answer for the files of else/renamed.";
            await Click(allFiles, () => status.Text == expected);
            Assert.IsTrue(TargetViewShown(window));
            Assert.IsFalse(window.FindControl<ProgressBar>("Loading")!.IsIndeterminate, "The failed load stops loading.");
            Assert.IsFalse(EverythingShown(window).Any(text => text?.Contains("Loading repository files", StringComparison.Ordinal) == true),
                "The list doesn't stay loading.");
            AssertNoSecretShown(window, window.FindControl<TextBlock>("SettingsStatus")!.Text);

            github.Overrides[key] = () => Task.FromResult("""{"tree":[{"path":"app.txt","type":"blob"},{"path":"readme.md","type":"blob"}],"truncated":false}""");
            await Click(allFiles, () => allFiles.IsChecked == false);
            await Click(allFiles, () => files.Items.Cast<ReviewBrowserItem>().Any(item => item.Path == "readme.md"));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    private const string ParserContents = $"repos/else/renamed/contents/Parser.cs?ref={TargetHead}";

    /// <summary>
    /// gh whose pull request 42 changes one line of Parser.cs, so code commands read the rest from GitHub, and a Main
    /// holding both that pull request and another repository's issue.
    /// </summary>
    private static (TargetGitHub GitHub, WorkspaceCatalog Catalog, WorkspaceRecord Main) ParserFixture()
    {
        var github = new TargetGitHub();
        github.Overrides["--color never"] = () => Task.FromResult("""
            diff --git a/Parser.cs b/Parser.cs
            --- a/Parser.cs
            +++ b/Parser.cs
            @@ -10 +10 @@
            -class OldName {}
            +class NewName {}
            """);
        // Until a test says how, the rest of Parser.cs can't be read, so opening the pull request doesn't cache it.
        github.Overrides[ParserContents] = () => Task.FromException<string>(LeakyFailure("other"));
        var (catalog, third) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "else", "third", GitHubId: 903));
        (catalog, var renamed) = catalog.AddRepository(new(Guid.NewGuid(), "else", "renamed", GitHubId: 901));
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(third.Id), WorkspaceItem.ForIssue(third.Id, 10),
            WorkspaceItem.ForPullRequest(renamed.Id, 42)]);
        return (github, catalog.AddWorkspace(main), main);
    }

    private static string ParserHead => string.Concat(Enumerable.Repeat("\n", 9)) + "class NewName {}\n";

    /// <summary>
    /// Opens Parser.cs of the shown pull request, then asks for hover information at its changed line, reading the rest
    /// of the file with <paramref name="read"/>.
    /// </summary>
    private static async Task HoverInParserAsync(ReviewWindow window, TargetGitHub github, Func<Task<string>> read)
    {
        github.Overrides[ParserContents] = () => Task.FromException<string>(LeakyFailure("other"));
        var files = window.FindControl<ListBox>("ReviewFiles")!;
        await WaitFor(() => files.Items.OfType<ReviewBrowserItem>().Any(item => item.Path == "Parser.cs"), window);
        files.SelectedItem = files.Items.OfType<ReviewBrowserItem>().Single(item => item.Path == "Parser.cs");
        files.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await IdleAsync(window);
        github.Overrides[ParserContents] = read;
        var diff = window.FindControl<DocumentSurface>("Diff")!;
        diff.MoveCaretTo(diff.Blocks.OfType<DiffBlock>().Single(), 0, 0);
        diff.Focus();
        KeyInput.Send(diff, "K");
    }

    private static async Task OpenMainPullRequestAsync(ReviewWindow window)
    {
        var tabs = window.FindControl<ListBox>("ItemTabs")!;
        tabs.SelectedItem = tabs.Items.OfType<PullRequest>().Single();
        KeyInput.Send(tabs, "<CR>");
        await WaitFor(() => window.FindControl<TextBlock>("DiffTitle")!.Text?.StartsWith("#42 ", StringComparison.Ordinal) == true, window);
        await IdleAsync(window);
    }

    [TestMethod]
    [DataRow("back", "fails")]
    [DataRow("back", "succeeds")]
    [DataRow("rail", "fails")]
    [DataRow("rail", "succeeds")]
    public Task ACodeCommandOfALeftTargetEndsWithIt(string leave, string read) => s_session.Dispatch(async Task<bool> () =>
    {
        var (github, catalog, main) = ParserFixture();
        var (waiting, release) = (new TaskCompletionSource(), new TaskCompletionSource());
        var (window, _) = TargetWindow(github, catalog);
        try
        {
            await IdleAsync(window);
            var (mainTabs, mainLayout) = await ArrangeMainAsync(window, main);
            var status = window.FindControl<TextBlock>("Status")!;
            var mainStatus = status.Text;
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(42))).Outcome);
            await IdleAsync(window);
            await HoverInParserAsync(window, github, HeldOnce(waiting, release, ParserHead, read == "fails" ? LeakyFailure("other") : null));
            await WaitFor(() => waiting.Task.IsCompleted, window);

            if (leave == "back")
                KeyInput.Send(window.FindControl<ListBox>("ItemTabs")!, "<M-Left>");
            else
                SelectWorkspace(window, main.Id);
            // The window tracks the held command, so it isn't idle until the read is released.
            // Back shows the page with Main behind it; the rail shows Main itself.
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            await WaitFor(() => (leave == "back" ? !TargetViewShown(window) : title.Text == "Main") && status.Text == mainStatus, window);
            AssertMainRestored(window, main, mainTabs, mainLayout, "once the target is left");

            // The held read ignores cancellation, so it really does finish after the view is left.
            release.SetResult();
            await IdleAsync(window);

            Assert.AreEqual(mainStatus, status.Text, "The left target's command doesn't report in Main.");
            AssertMainRestored(window, main, mainTabs, mainLayout, "once the read finishes");
            AssertNoSecretShown(window, status.Text, window.FindControl<TextBlock>("SettingsStatus")!.Text);

            // Main's own commands still run and report. The file can't be read, so opening Main's pull request doesn't cache it.
            github.Overrides[ParserContents] = () => Task.FromException<string>(LeakyFailure("other"));
            await OpenMainPullRequestAsync(window);
            await HoverInParserAsync(window, github, () => Task.FromException<string>(LeakyFailure("other")));
            await WaitFor(() => status.Text?.StartsWith("Couldn't show hover information: dial tcp: no such host", StringComparison.Ordinal) == true, window);
            return true;
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AnOrdinaryCodeCommandOutlivesATargetVisit() => s_session.Dispatch(async Task<bool> () =>
    {
        var (github, catalog, main) = ParserFixture();
        var (waiting, release) = (new TaskCompletionSource(), new TaskCompletionSource());
        var (window, _) = TargetWindow(github, catalog);
        try
        {
            await IdleAsync(window);
            await ArrangeMainAsync(window, main);
            await OpenMainPullRequestAsync(window);
            await HoverInParserAsync(window, github, HeldOnce(waiting, release, ParserHead, LeakyFailure("other")));
            await WaitFor(() => waiting.Task.IsCompleted, window);
            var read = github.Tokens.Single(entry => entry.Key.EndsWith(ParserContents, StringComparison.Ordinal)).Value;

            // Main's command was asked for before the target was shown, so leaving the target doesn't end it. The window
            // tracks that command, so it isn't idle until the read is released.
            SelectDestination(window, "Notifications");
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(9))).Outcome);
            await WaitFor(() => TargetViewShown(window), window);
            KeyInput.Send(window.FindControl<ListBox>("ItemTabs")!, "<M-Left>");
            var loading = window.FindControl<ProgressBar>("Loading")!;
            var files = window.FindControl<ListBox>("ReviewFiles")!;
            // Main's pull request reopens behind the page; it finishes before the read does, so only the command reports last.
            await WaitFor(() => !TargetViewShown(window) && !loading.IsIndeterminate
                && window.FindControl<TextBlock>("DiffTitle")!.Text?.StartsWith("#42 ", StringComparison.Ordinal) == true
                && files.Items.OfType<ReviewBrowserItem>().Any(item => item.Path == "Parser.cs"), window);
            Assert.IsFalse(read.IsCancellationRequested, "Leaving the target doesn't end Main's command.");

            release.SetResult();
            await IdleAsync(window);
            StringAssert.StartsWith(window.FindControl<TextBlock>("Status")!.Text, "Couldn't show hover information: dial tcp: no such host");
            return true;
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("preview", "fails")]
    [DataRow("preview", "succeeds")]
    [DataRow("symbols", "fails")]
    [DataRow("symbols", "succeeds")]
    public Task ATargetsPaletteClosesWhenAnAccountChangeLeavesIt(string surface, string read) => s_session.Dispatch(async Task<bool> () =>
    {
        var (github, catalog, main) = ParserFixture();
        var (waiting, release) = (new TaskCompletionSource(), new TaskCompletionSource());
        var (window, _) = TargetWindow(github, catalog);
        try
        {
            await IdleAsync(window);
            var (mainTabs, mainLayout) = await ArrangeMainAsync(window, main);
            var status = window.FindControl<TextBlock>("Status")!;
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(42))).Outcome);
            await IdleAsync(window);
            var files = window.FindControl<ListBox>("ReviewFiles")!;
            await WaitFor(() => files.Items.OfType<ReviewBrowserItem>().Any(item => item.Path == "Parser.cs"), window);
            files.SelectedItem = files.Items.OfType<ReviewBrowserItem>().Single(item => item.Path == "Parser.cs");
            files.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await IdleAsync(window);

            github.Overrides[ParserContents] = HeldOnce(waiting, release, ParserHead, read == "fails" ? LeakyFailure("other") : null);
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            Assert.IsTrue(window.OpenGoTo(surface == "preview" ? GoToSources.Files : GoToSources.DocumentSymbols));
            await WaitFor(() => waiting.Task.IsCompleted, window);

            window.ReloadAfterSignIn();
            Assert.IsFalse(TargetViewShown(window));
            Assert.IsFalse(palette.IsOpen, "The palette listing the left target's files closes with it.");

            // The held read ignores cancellation, so it really does finish after the view is left.
            release.SetResult();
            await IdleAsync(window);

            Assert.IsFalse(palette.IsOpen);
            AssertMainRestored(window, main, mainTabs, mainLayout, "once the read finishes");
            Assert.IsFalse(status.Text?.Contains("symbols", StringComparison.Ordinal) == true);
            Assert.IsFalse(EverythingShown(window, visibleOnly: true).Any(text => text?.Contains("Couldn't", StringComparison.Ordinal) == true
                || text?.Contains("NewName", StringComparison.Ordinal) == true), "Nothing of the left target's read is shown.");
            AssertNoSecretShown(window, window.FindControl<TextBlock>("SettingsStatus")!.Text);
            return true;
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("target")]
    [DataRow("page")]
    public Task HandoffSaveFailingWhileClosingIsWordedForWhereItStarted(string origin) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var (catalog, main) = MainWithItems();
        var database = SeedCatalog(catalog);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.ExecuteForTesting($"""
                CREATE TRIGGER reject_add BEFORE INSERT ON workspace_items
                BEGIN SELECT RAISE(FAIL, 'rejected token {TargetSecret}'); END;
                """);
        }
        var window = new ReviewWindow(null, github.Service(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time) { LaunchTargetUri = _ => Task.FromResult(true) };
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            if (origin == "target")
                Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(9))).Outcome);
            await IdleAsync(window);
            string CatalogBytes() => string.Join(",", new[] { database, database + "-wal" }.Select(path =>
            {
                if (!File.Exists(path))
                    return "-";
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(copy.ToArray()));
            }));
            var before = CatalogBytes();
            var edits = typeof(ReviewWindow).GetField("_catalogEdits",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var idle = edits.GetValue(window);

            // The save waits behind another connection until the window has begun closing, then the store rejects it.
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var adding = window.AddDiscoveryItemAsync(main.Id, Target(11, 903, hint: "else/third"), TestContext.CancellationToken);
            await WaitFor(() => !ReferenceEquals(edits.GetValue(window), idle), window);
            var closed = false;
            window.Closed += (_, _) => closed = true;
            window.Close();
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            var result = await WaitForSignal(adding);
            var status = window.FindControl<TextBlock>("Status")!;
            await WaitFor(() => status.Text?.StartsWith("Couldn't save workspace settings", StringComparison.Ordinal) == true, window);
            await IdleAsync(window);

            Assert.IsFalse(closed, "A failed save keeps the window open.");
            Assert.IsTrue(window.IsVisible);
            Assert.AreEqual(DiscoveryHandoffOutcome.Failed, result.Outcome, result.Message);
            Assert.AreEqual(before, CatalogBytes(), "The rejected add saved nothing.");
            if (origin == "page")
            {
                StringAssert.Contains(status.Text, TargetSecret, "A page's own handoff keeps its existing wording.");
                return true;
            }
            Assert.AreEqual("Couldn't save workspace settings.", status.Text);
            Assert.AreEqual("Couldn't add else/third#11 from github.com.", result.Message);
            AssertNoSecretShown(window, result.Message, status.Text, window.FindControl<TextBlock>("SettingsStatus")!.Text);
            return true;
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    /// <summary>An answer whose first request signals and waits for release, then fails if given a failure; later ones pass.</summary>
    private static Func<Task<string>> HeldOnce(TaskCompletionSource waiting, TaskCompletionSource release, string answer,
        Exception? failure = null)
    {
        var first = 1;
        return async () =>
        {
            if (Interlocked.Exchange(ref first, 0) == 1)
            {
                waiting.TrySetResult();
                await release.Task;
                if (failure is not null)
                    throw failure;
            }
            return answer;
        };
    }

    [TestMethod]
    [DataRow("create", "succeeds")]
    [DataRow("create", "fails")]
    [DataRow("failing create", "succeeds")]
    [DataRow("failing create", "fails")]
    [DataRow("new workspace", "succeeds")]
    [DataRow("new workspace", "fails")]
    [DataRow("add checkout", "succeeds")]
    [DataRow("add checkout", "fails")]
    public Task ANewerChoiceEndsAPendingOpenAtOnce(string claim, string older) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var lookup = (Waiting: Signal(), Release: Signal());
        var root = Directory.CreateTempSubdirectory("target-claim-").FullName;
        github.Remotes[root] = "https://github.com/else/third.git";
        var (window, database) = TargetWindow(github, WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.Overrides["repositories/901"] = HeldOnce(lookup.Waiting, lookup.Release, """{"id":901,"full_name":"else/renamed"}""",
                older == "fails" ? LeakyFailure("other") : null);
            if (claim == "failing create")
                github.Overrides["repositories/903"] = () => Task.FromException<string>(new CommandException("gh: Not Found (HTTP 404)"));
            var opening = window.OpenGitHubTargetAsync(Target(9));
            await WaitForSignal(lookup.Waiting.Task);
            Assert.AreEqual("Opening old/hint#9...", DiscoveryStatusOf(window));
            var held = github.Tokens["gh api --hostname github.com repositories/901"];

            Task claiming = claim switch
            {
                "create" => window.CreateWorkspaceFromDiscoveryAsync(Target(10, 903, hint: "else/third"), TestContext.CancellationToken),
                "failing create" => window.CreateWorkspaceFromDiscoveryAsync(Target(10, 903, hint: "else/third"),
                    TestContext.CancellationToken),
                "add checkout" => window.AddCheckoutAsync(root),
                _ => ClickNewWorkspace(),
            };
            Task ClickNewWorkspace()
            {
                var previous = window.CatalogEditsForTesting;
                window.FindControl<Button>("NewWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                return WaitFor(() => !ReferenceEquals(previous, window.CatalogEditsForTesting), window);
            }
            // The newer choice takes the page's status back before anything it starts awaits, and gives up the open's work.
            Assert.IsNull(DiscoveryStatusOf(window), "The open's progress goes as soon as the newer choice is made.");
            Assert.IsTrue(held.IsCancellationRequested, "The replaced open's lookup is given up.");
            await WaitForSignal(claiming);
            await IdleAsync(window);
            var shownAfterClaim = ShownWorkspace(window);

            lookup.Release.SetResult();
            var result = await WaitForSignal(opening);
            await IdleAsync(window);

            Assert.AreEqual(TargetOpenOutcome.Superseded, result.Outcome, result.Message);
            Assert.IsNull(DiscoveryStatusOf(window));
            Assert.IsFalse(EverythingShown(window, visibleOnly: true).Any(text => text?.Contains("Item 9", StringComparison.Ordinal) == true));
            Assert.AreEqual(shownAfterClaim, ShownWorkspace(window), "The older open's end doesn't move the window.");
            if (claim == "failing create")
            {
                Assert.AreEqual("Notifications", ShownDestination(window));
                var failed = await (Task<DiscoveryHandoffResult>)claiming;
                Assert.AreEqual(DiscoveryHandoffOutcome.Failed, failed.Outcome);
                StringAssert.Contains(failed.Message, "Couldn't add else/third#10");
                Assert.AreEqual(0, window.CatalogForTesting.Workspaces.Length);
            }
            else
            {
                Assert.IsNull(ShownDestination(window));
                Assert.AreEqual(claim switch { "create" => "Item 10", "add checkout" => Path.GetFileName(root), _ => shownAfterClaim },
                    ShownWorkspace(window));
                Assert.IsNotNull(shownAfterClaim);
                Assert.AreEqual(1, window.CatalogForTesting.Workspaces.Length);
            }
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            lookup.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ANewerChoiceKeepsAFinishedOpensStatus() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var (window, _) = TargetWindow(github, WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.Overrides["repositories/901"] = () => Task.FromException<string>(new CommandException("gh: Not Found (HTTP 404)"));
            github.Overrides["repositories/903"] = github.Overrides["repositories/901"];
            var opened = await window.OpenGitHubTargetAsync(Target(9));
            Assert.AreEqual(TargetOpenOutcome.Failed, opened.Outcome, opened.Message);
            Assert.AreEqual(opened.Message, DiscoveryStatusOf(window));

            var created = await window.CreateWorkspaceFromDiscoveryAsync(Target(10, 903, hint: "else/third"),
                TestContext.CancellationToken);
            await IdleAsync(window);

            Assert.AreEqual(DiscoveryHandoffOutcome.Failed, created.Outcome);
            Assert.AreEqual("Notifications", ShownDestination(window));
            Assert.AreEqual(opened.Message, DiscoveryStatusOf(window), "Only an open still pending gives up the page's status.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ACreateLeavesAShownTargetLoading() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var details = (Waiting: Signal(), Release: Signal());
        var lookup = (Waiting: Signal(), Release: Signal());
        var (window, _) = TargetWindow(github, WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.ItemGate = details;
            var opening = window.OpenGitHubTargetAsync(Target(9));
            await WaitForSignal(details.Waiting.Task);
            Assert.IsTrue(TargetViewShown(window));
            github.Overrides["repositories/903"] = HeldOnce(lookup.Waiting, lookup.Release, """{"id":903,"full_name":"else/third"}""");
            var creating = window.CreateWorkspaceFromDiscoveryAsync(Target(10, 903, hint: "else/third"), TestContext.CancellationToken);
            await WaitForSignal(lookup.Waiting.Task);

            Assert.IsTrue(TargetViewShown(window), "A shown target isn't a pending open, so it stays.");
            details.Release.SetResult();
            var result = await WaitForSignal(opening);
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Opened, result.Outcome, result.Message);
            Assert.AreEqual("#9 Item 9", ShownItemTitle(window, false));

            lookup.Release.SetResult();
            var created = await WaitForSignal(creating);
            await IdleAsync(window);
            Assert.AreEqual(DiscoveryHandoffOutcome.Created, created.Outcome, created.Message);
            Assert.AreEqual("Item 10", ShownWorkspace(window), "The create was still chosen after the open, so it's shown.");
            return true;
        }
        finally
        {
            details.Release.TrySetResult();
            lookup.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("restore finishes first")]
    [DataRow("create finishes first")]
    public Task ACreateChosenBeforeAnAccountChangeStillWins(string order) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var (catalog, main, _) = MainWithShownItem(github, checkout: false);
        var (window, database) = TargetWindow(github, catalog);
        var lookup = (Waiting: Signal(), Release: Signal());
        var reopen = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            SelectWorkspace(window, main.Id);
            await IdleAsync(window);
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            tabs.SelectedItem = tabs.Items.OfType<Issue>().Single();
            KeyInput.Send(tabs, "<CR>");
            await IdleAsync(window);
            Assert.AreEqual("#10 Item 10", ShownItemTitle(window, false));
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(9))).Outcome);
            await IdleAsync(window);

            // The create's lookup is held; restoring Main behind the page asks for the same repository and isn't, though it
            // can be held listing Main's repository.
            github.Overrides["repositories/903"] = HeldOnce(lookup.Waiting, lookup.Release, """{"id":903,"full_name":"else/third"}""");
            var creating = window.CreateWorkspaceFromDiscoveryAsync(Target(11, 903, hint: "else/third"), TestContext.CancellationToken);
            await WaitForSignal(lookup.Waiting.Task);
            if (order == "create finishes first")
                github.Overrides["issue list --repo github.com/else/third --state open --limit 100 --json number,title,author,labels"] =
                    HeldOnce(reopen.Waiting, reopen.Release, "[]");

            window.ReloadAfterSignIn();
            if (order == "create finishes first")
                await WaitForSignal(reopen.Waiting.Task);
            else
                await IdleAsync(window);
            Assert.IsFalse(TargetViewShown(window), "What was opened for the previous account is left.");
            Assert.AreEqual("Notifications", ShownDestination(window));

            lookup.Release.SetResult();
            var created = await WaitForSignal(creating);
            // While the restore is held the window isn't idle, so wait for the create to show before letting the restore finish.
            if (order == "create finishes first")
                await WaitFor(() => ShownWorkspace(window) == "Item 11", window);
            else
                await IdleAsync(window);
            reopen.Release.TrySetResult();
            await IdleAsync(window);

            Assert.AreEqual(DiscoveryHandoffOutcome.Created, created.Outcome, created.Message);
            Assert.AreEqual("Item 11", ShownWorkspace(window), "The create was the latest choice, so it's shown.");
            Assert.IsNull(ShownDestination(window));
            var active = typeof(ReviewWindow).GetField("_activeWorkspaceId",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window);
            Assert.AreEqual(created.Workspace, active);
            using (var store = new WorkspaceCatalogStore(database))
                foreach (var saved in new[] { store.Load(), window.CatalogForTesting })
                {
                    Assert.AreEqual(2, saved.Workspaces.Length);
                    Assert.AreEqual(1, saved.Workspaces.SelectMany(workspace => workspace.Items)
                        .Count(item => item is { Kind: WorkspaceItemKind.Issue, Number: 11 }));
                }
            Assert.AreEqual(1, window.FindControl<ListBox>("WorkspaceRail")!.Items.OfType<WorkspaceEntry>().Count(entry => entry.Id == created.Workspace));
            var stale = EverythingShown(window, visibleOnly: true).Where(text => text?.Contains("Item 10", StringComparison.Ordinal) == true
                || text?.Contains("Item 9", StringComparison.Ordinal) == true).ToArray();
            Assert.AreEqual(0, stale.Length, "Nothing from before is shown: " + string.Join("; ", stale));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            lookup.Release.TrySetResult();
            reopen.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(9, "viewer")]
    [DataRow(9, "someone")]
    [DataRow(9, null)]
    [DataRow(42, "viewer")]
    [DataRow(42, "someone")]
    [DataRow(42, null)]
    public Task ATargetsAuthorComesFromItsLookup(int number, string? author) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub { ItemAuthor = author };
        var (window, _) = TargetWindow(github, WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(number))).Outcome);
            await IdleAsync(window);

            CollectionAssert.AreEqual(new[]
                {
                    "gh api --hostname github.com repositories/901",
                    $"gh api --hostname github.com repos/else/renamed/issues/{number}",
                    "gh api --hostname github.com repos/else/renamed",
                },
                github.Commands.Select(command => command[(command.IndexOf('|') + 1)..])
                    .Where(command => command.StartsWith("gh api --hostname github.com repo", StringComparison.Ordinal)).ToArray(),
                "The author comes from the lookup already made, with no other request.");
            var expected = author ?? "[deleted]";
            var tab = window.FindControl<ListBox>("ItemTabs")!.Items.Cast<object>().Single();
            Assert.AreEqual(expected, tab switch { Issue issue => issue.Author, PullRequest request => request.Author, _ => null });
            if (number != 42)
                return true;

            var branch = window.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "BranchText");
            StringAssert.StartsWith(branch.Text, $"{expected} wants to merge");
            if (author != "viewer")
                return true;
            // The viewer's own pull request isn't theirs to approve, so the key writes nothing.
            var status = window.FindControl<TextBlock>("Status")!;
            await WaitFor(() =>
            {
                KeyInput.Send(window.FindControl<DocumentSurface>("Diff")!, "\\ra");
                return status.Text == "You can't approve your own pull request.";
            }, window);
            await IdleAsync(window);
            Assert.IsFalse(github.Commands.Any(command => command.Contains("pr review", StringComparison.Ordinal)
                || command.Contains("addPullRequestReview", StringComparison.Ordinal)
                || command.Contains("submitPullRequestReview", StringComparison.Ordinal)), "No review was written.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}