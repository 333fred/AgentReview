using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AgentReview.Core;
using AgentReview.Desktop.Editor;
using AgentReview.Desktop.Palette;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task PickerWorktreeForExistingPrSkipsAddPreparation(bool removeFirst) => s_session.Dispatch<bool>(async () =>
    {
        const string slug = "github.com/org/main";
        var root = Directory.CreateTempSubdirectory("picker-existing-pr-").FullName;
        var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
        var created = Path.Combine(root, "pr-42");
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", primary, GitHubId: 101));
        var item = WorkspaceItem.ForPullRequest(repository.Id, 42);
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Review", [WorkspaceItem.ForRepository(repository.Id), item]);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(catalog.AddWorkspace(workspace));
        }

        var linkedLookups = 0;
        var worktreeCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = FixtureService((directory, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(directory),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult($"https://{slug}.git\n"),
            ("git", ["fetch", ..]) => Task.FromResult(""),
            ("git", ["worktree", "add", "--detach", "--", var destination, "refs/agent-review/pull/42"])
                when destination == created => CreateWorktree(),
            ("git", ["worktree", "list", "--porcelain", "-z"]) => Task.FromResult(""),
            ("gh", ["pr", "list", ..]) => Task.FromResult("""[{"number":42,"title":"Fix rendering"}]"""),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["pr", "view", "42", .., "closingIssuesReferences"]) => Linked(),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time)
        {
            PickWorkspaceItemFolder = (_, _) => Task.FromResult<string?>(root),
        };
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            window.FindControl<Button>("AddWorkspaceItemsButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            var picker = window.WorkspaceItemPicker!;
            picker.FindControl<ListBox>("PickerKind")!.SelectedItem = "Pull requests";
            await IdleAsync(window);
            var worktree = picker.FindControl<Button>("PickerWorktree")!;
            Assert.IsTrue(worktree.IsEnabled);

            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var priorTarget = removeFirst
                ? new ReviewWindow.ItemTarget(item, repository.Id, "PR #42", "Pull request", ReviewWindow.LoadOrigin.Ordinary)
                : new ReviewWindow.ItemTarget(WorkspaceItem.ForIssue(repository.Id, 7), repository.Id, "issue #7", "Issue", ReviewWindow.LoadOrigin.Ordinary);
            var prior = window.SetWorkspaceItemAsync(workspace.Id, priorTarget, include: !removeFirst);
            Assert.IsFalse(prior.IsCompleted);
            var before = window.CatalogEditsForTesting;
            worktree.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForSignal(worktreeCreated.Task);
            await WaitFor(() => !ReferenceEquals(before, window.CatalogEditsForTesting), window);
            Assert.IsFalse(window.CatalogEditsForTesting.IsCompleted);
            Assert.AreEqual(0, Volatile.Read(ref linkedLookups));

            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(prior);
            await IdleAsync(window);
            Assert.AreEqual(0, Volatile.Read(ref linkedLookups));
            var hint = picker.FindControl<TextBlock>("PickerHint")!.Text!;
            using var saved = new WorkspaceCatalogStore(database);
            var committed = saved.Load();
            var savedItem = committed.Workspaces.Single().Items.FirstOrDefault(entry => entry.Id == item.Id);
            if (removeFirst)
            {
                Assert.IsNull(savedItem);
                Assert.IsFalse(committed.FindRepository(repository.Id)!.HasCheckout(created));
                StringAssert.Contains(hint, "worktree created", StringComparison.OrdinalIgnoreCase);
                StringAssert.Contains(hint, "wasn't added");
                StringAssert.Contains(hint, "item was removed");
            }
            else
            {
                Assert.IsNotNull(savedItem);
                Assert.AreEqual(created, savedItem.Checkout);
                Assert.IsTrue(committed.FindRepository(repository.Id)!.HasCheckout(created));
                StringAssert.StartsWith(hint, "Worktree created at");
            }
        }
        finally
        {
            if (transaction)
            {
                blocker.ExecuteForTesting("ROLLBACK");
                await IdleAsync(window);
            }
            window.WorkspaceItemPicker?.Close();
            await CloseAsync(window);
        }
        return true;

        Task<string> CreateWorktree()
        {
            Directory.CreateDirectory(created);
            worktreeCreated.TrySetResult();
            return Task.FromResult(created);
        }

        Task<string> Linked()
        {
            Interlocked.Increment(ref linkedLookups);
            return Task.FromResult("""{"closingIssuesReferences":[]}""");
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("legacy PR")]
    [DataRow("add open PR")]
    [DataRow("add open PR, reload fails")]
    [DataRow("add open PR behind a chat")]
    [DataRow("add open PR behind a chat, refresh error recurs")]
    [DataRow("add open PR behind an issue, after a refresh error")]
    [DataRow("add open PR, reopened during reload")]
    [DataRow("change open PR checkout behind a chat")]
    [DataRow("new PR")]
    [DataRow("check out existing PR")]
    [DataRow("start existing issue branch")]
    [DataRow("check out open PR from its menu")]
    [DataRow("check out open PR in a renamed repository")]
    [DataRow("check out open issue with its shortcut")]
    [DataRow("check out open issue with an existing branch")]
    [DataRow("check out open PR at a taken path")]
    [DataRow("check out open PR at a path taken during fetch")]
    [DataRow("check out open PR without a repository listing")]
    [DataRow("check out open PR while its checkout changes")]
    [DataRow("check out open PR when its diff finishes before fetch fails")]
    [DataRow("check out open PR when its diff and file list finish after fetch fails")]
    [DataRow("check out open PR when its initial diff finishes before fetch fails")]
    [DataRow("check out open PR when a key press precedes its initial diff finishing before fetch fails")]
    [DataRow("check out open PR when its initial diff finishes after fetch fails")]
    [DataRow("check out open PR during refresh at a taken path")]
    [DataRow("check out open PR when an unchanged file finishes after fetch fails")]
    [DataRow("check out unopened PR while its listing refreshes")]
    [DataRow("check out PR while its load fails")]
    [DataRow("check out PR while its load fails after a key press")]
    [DataRow("check out open PR when its reload on the worktree fails")]
    [DataRow("resume PR after its expansion was interrupted")]
    [DataRow("add open PR through palette while its reload is held")]
    [DataRow("add open PR through palette behind a chat while its reload is held")]
    public Task PrWorktreeDiscoveryAndPickerAssignments(string scenario) => s_session.Dispatch<bool>(async () =>
    {
        const string catalogName = "main";
        var renamedRepository = scenario == "check out open PR in a renamed repository";
        var remoteName = renamedRepository ? "renamed" : catalogName;
        var slug = $"github.com/org/{remoteName}";
        var addsOpenPr = scenario.StartsWith("add open PR", StringComparison.Ordinal);
        var paletteAdd = scenario.StartsWith("add open PR through palette", StringComparison.Ordinal);
        var changesCheckout = scenario.StartsWith("change open PR", StringComparison.Ordinal);
        var behindChat = scenario.Contains("behind a chat", StringComparison.Ordinal);
        var behindIssue = scenario.Contains("behind an issue", StringComparison.Ordinal);
        var directCheckout = scenario.StartsWith("check out open ", StringComparison.Ordinal);
        var existingBranch = scenario.EndsWith("existing branch", StringComparison.Ordinal);
        var takenPath = scenario.EndsWith("taken path", StringComparison.Ordinal);
        var lateCollision = scenario.EndsWith("taken during fetch", StringComparison.Ordinal);
        var missingListing = scenario.EndsWith("without a repository listing", StringComparison.Ordinal);
        var changedAssignment = scenario.EndsWith("checkout changes", StringComparison.Ordinal);
        var fetchFails = scenario.EndsWith("fetch fails", StringComparison.Ordinal);
        var diffFinishesFirst = scenario.EndsWith("before fetch fails", StringComparison.Ordinal);
        var initialDiff = scenario.Contains("initial diff", StringComparison.Ordinal);
        var refreshDiff = scenario.Contains("during refresh", StringComparison.Ordinal);
        var loadingUnchangedFile = scenario.Contains("unchanged file", StringComparison.Ordinal);
        var refreshBehindPicker = scenario == "check out unopened PR while its listing refreshes";
        var failingLoad = scenario.StartsWith("check out PR while its load fails", StringComparison.Ordinal);
        var pressAfterFailure = scenario.EndsWith("after a key press", StringComparison.Ordinal);
        var reloadFails = scenario == "check out open PR when its reload on the worktree fails";
        var resumedDiff = scenario == "resume PR after its expansion was interrupted";
        var gitHubPatch = fetchFails || resumedDiff;
        var root = Directory.CreateTempSubdirectory("item-worktrees-").FullName;
        var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
        var remembered = Directory.CreateDirectory(Path.Combine(root, "remembered")).FullName;
        var path = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", catalogName, primary, GitHubId: 101));
        if (addsOpenPr || changesCheckout || changedAssignment)
            (catalog, repository) = catalog.AddRepository(repository with { LocalPath = remembered });
        var item = scenario == "start existing issue branch" || scenario.StartsWith("check out open issue", StringComparison.Ordinal)
            ? WorkspaceItem.ForIssue(repository.Id, 7)
            : WorkspaceItem.ForPullRequest(repository.Id, 42);
        var created = Path.Combine(root, item.Kind == WorkspaceItemKind.PullRequest ? "pr-42" : "issue-7");
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Review",
            [WorkspaceItem.ForRepository(repository.Id), .. scenario == "new PR" || addsOpenPr ? [] : new[] { item }]);
        var sessionState = Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName;
        if (behindIssue)
            workspace = workspace with { Items = [.. workspace.Items, WorkspaceItem.ForIssue(repository.Id, 7)] };
        if (behindChat)
        {
            Directory.CreateDirectory(Path.Combine(sessionState, "chat"));
            File.WriteAllText(Path.Combine(sessionState, "chat", "workspace.yaml"),
                $"id: chat\ncwd: {primary}\nbranch: main\nrepository: org/main\nname: Side chat\n");
            workspace = workspace with { Items = [.. workspace.Items, WorkspaceItem.ForSession("chat", repository.Id)] };
        }
        using (var seed = new WorkspaceCatalogStore(path))
        {
            seed.Load();
            seed.Save(resumedDiff
                ? catalog.AddWorkspace(workspace).AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Other", []))
                : catalog.AddWorkspace(workspace));
        }

        using (var state = new ReviewStateStore(Path.ChangeExtension(path, ".review-state.db")))
            state.SetCheckout("github.com/101", 42, remembered);

        var @base = new string('a', 40);
        var head = new string('b', 40);
        var diffDirectory = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var issueDirectory = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reopenedOnWorktree = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewLoads = 0;
        var diffLoads = 0;
        var failListing = missingListing ? 1 : 0;
        TaskCompletionSource? holdReviews = null;
        var fetchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expansionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeExpansion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeList = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var diffStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeDiff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fileStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeFile = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worktreeUpdated = 0;
        const string fetchError = "Could not fetch the pull request head.";
        const string patch = "diff --git a/app.txt b/app.txt\n--- a/app.txt\n+++ b/app.txt\n@@ -1 +1 @@\n-old\n+new\n";
        var service = FixtureService((directory, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(directory),
            ("git", ["rev-parse", "HEAD"]) when refreshDiff => Task.FromResult(@base),
            ("git", ["symbolic-ref", "-q", "--short", "HEAD"]) when refreshDiff =>
                Task.FromException<string>(new CommandException("HEAD is detached.", exitCode: 1, diagnostics: "")),
            ("git", ["checkout", "--detach", "--quiet", var revision]) when refreshDiff && revision == head => UpdateFixtureCheckout(),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult($"https://{slug}.git\n"),
            ("git", ["fetch", "--", "origin", "+refs/pull/42/head:refs/agent-review/pull/42"])
                when lateCollision || changedAssignment || fetchFails => HoldFetch(),
            ("git", ["fetch", "--", not "origin", "+refs/pull/42/head:refs/agent-review/pull/42"]) =>
                Task.FromException<string>(new CommandException("Missing the repository's fetch remote.")),
            ("git", ["fetch", ..]) => Task.FromResult(""),
            ("git", ["worktree", "add", "--detach", "--", var destination, "refs/agent-review/pull/42"])
                when destination == created && item.Kind == WorkspaceItemKind.PullRequest =>
                Task.FromResult(Directory.CreateDirectory(destination).FullName),
            ("git", ["worktree", "add", "-b", "issue-7", "--", var destination, "HEAD"]) when destination == created && existingBranch =>
                Task.FromException<string>(new CommandException("fatal: a branch named 'issue-7' already exists")),
            ("git", ["worktree", "add", "-b", "issue-7", "--", var destination, "HEAD"])
                when destination == created && item.Kind == WorkspaceItemKind.Issue =>
                Task.FromResult(Directory.CreateDirectory(destination).FullName),
            ("git", ["worktree", "list", "--porcelain", "-z"]) => Task.FromResult(
                $"worktree {primary}\0HEAD {@base}\0\0worktree {remembered}\0HEAD {(refreshDiff && Volatile.Read(ref worktreeUpdated) == 0 ? @base : head)}\0\0"
                + (Directory.Exists(created) ? $"worktree {created}\0HEAD {head}\0\0" : "")),
            ("git", ["merge-base", ..]) => Task.FromResult(@base),
            ("git", ["show", var file]) when gitHubPatch && file == $"{head}:app.txt" => HoldExpansion(),
            ("git", ["show", var file]) when loadingUnchangedFile && file == $"{head}:readme.md" => HoldFile(),
            ("git", ["ls-tree", "-r", "--name-only", "-z", _]) when fetchFails => HoldList(),
            ("git", ["cat-file", "-t", _]) => Task.FromResult("commit\n"),
            ("git", ["cat-file", "-e", ..]) or ("git", ["status", ..]) or ("git", ["ls-tree", ..]) => Task.FromResult(""),
            ("git", ["diff", ..]) when initialDiff || refreshDiff => HoldDiff(),
            ("git", ["diff", ..]) when gitHubPatch => Task.FromException<string>(new CommandException("Use the fixture's GitHub patch.")),
            ("git", ["diff", ..]) => CountDiff(directory),
            ("gh", ["pr", "list", ..]) when Volatile.Read(ref failListing) != 0 =>
                Task.FromException<string>(new CommandException("GitHub is unavailable.")),
            ("gh", ["pr", "list", ..]) => Task.FromResult("""[{"number":42,"title":"Fix rendering"}]"""),
            ("gh", ["issue", "list", ..]) => Task.FromResult("""[{"number":7,"title":"Rendering bug"}]"""),
            ("gh", ["pr", "view", "42", .., "--json", "closingIssuesReferences"]) =>
                Task.FromResult("""{"closingIssuesReferences":[]}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/42"]) =>
                Task.FromResult("""{"number":42,"title":"Fix rendering","html_url":"https://github.com/org/main/pull/42","pull_request":{}}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main"]) =>
                Task.FromResult("""{"id":101,"full_name":"org/main"}"""),
            ("gh", ["pr", "view", "42", .., "--json", "headRefOid"]) =>
                Task.FromResult($$"""{"headRefOid":"{{head}}"}"""),
            ("gh", ["pr", "view", "42", .., "--json", var fields])
                when reloadFails && directory == created && fields.StartsWith("id,baseRefOid,", StringComparison.Ordinal) =>
                Task.FromException<string>(new CommandException("GitHub is unavailable.")),
            ("gh", ["pr", "view", "42", .., "--json", var fields]) when fields.StartsWith("id,baseRefOid,", StringComparison.Ordinal) =>
                CountReviewLoad($$"""{"baseRefOid":"{{@base}}","headRefOid":"{{head}}","state":"OPEN","body":""}"""),
            ("gh", ["pr", "view", "42", ..]) => Task.FromResult("""{"number":42,"title":"Fix rendering"}"""),
            ("gh", ["issue", "view", "7", .., "--json", var fields]) when fields.StartsWith("id,", StringComparison.Ordinal) =>
                Record(directCheckout && directory == created ? reopenedOnWorktree : issueDirectory, directory,
                    """{"number":7,"title":"Rendering bug","body":"Broken.","state":"OPEN"}"""),
            ("gh", ["issue", "view", "7", ..]) => Task.FromResult("""{"number":7,"title":"Rendering bug"}"""),
            ("gh", ["pr", "diff", ..]) => Task.FromResult(gitHubPatch ? patch : ""),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        }, (endpoint, _) => renamedRepository && endpoint is "repositories/101" or "repos/org/renamed"
            ? Task.FromResult("""{"id":101,"full_name":"org/renamed"}""") : null);
        Func<Window, string, Task<string?>> pickFolder = (_, _) => Task.FromResult<string?>(root);
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(path),
            sessions: new SessionCatalog(sessionState, _ => false), watchers: Watches.Service, time: Time)
        {
            PickWorkspaceItemFolder = (owner, title) => pickFolder(owner, title),
        };
        window.Show();
        try
        {
            var status = window.FindControl<TextBlock>("Status")!;
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            await IdleAsync(window);
            Assert.IsTrue(status.Text?.Contains(missingListing ? "GitHub is unavailable" : "1 open pull requests",
                StringComparison.Ordinal) == true);
            object row = item.Kind == WorkspaceItemKind.PullRequest
                ? new PullRequest(42, "Fix rendering", "dev", false) { Repository = slug, RepositoryIdentity = FixtureIdentity(slug) }
                : new Issue(7, "Rendering bug", "dev", []) { Repository = slug, RepositoryIdentity = FixtureIdentity(slug) };
            if (refreshBehindPicker || failingLoad || resumedDiff || reloadFails)
            {
                const string takenReason = "The worktree destination already exists";
                await IdleAsync(window);
                Assert.IsTrue(tabs.Items.OfType<PullRequest>().Any());
                tabs.SelectedItem = tabs.Items.OfType<PullRequest>().Single();
                var target = window.DescribeItem(row)!;
                MenuItem CheckOut() => window.BuildItemMenu(target, pinnable: true, row).OfType<MenuItem>()
                    .Single(entry => Equals(entry.Header, "Check out"));
                if (reloadFails)
                {
                    KeyInput.Send(tabs, "<CR>");
                    await IdleAsync(window);
                    Assert.IsTrue(status.Text?.Contains("Local checkout", StringComparison.Ordinal) == true);
                    CheckOut().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    await IdleAsync(window);
                    Assert.IsTrue(status.Text?.StartsWith("Worktree created at", StringComparison.Ordinal) == true);
                    StringAssert.Contains(status.Text, "GitHub is unavailable.",
                        "The open item's failure to reload on the worktree stays beside the checkout's outcome.");
                    using var saved = new WorkspaceCatalogStore(path);
                    Assert.AreEqual(created, saved.Load().Workspaces.Single().Items.Single(entry => entry.Kind == item.Kind).Checkout);
                    return true;
                }
                if (resumedDiff)
                {
                    var rail = window.FindControl<ListBox>("WorkspaceRail")!;
                    var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
                    _ = OpenFixturePullRequestAsync(window, new(primary, "origin", slug, [], []), (PullRequest)row);
                    await WaitForSignal(expansionStarted.Task);
                    rail.SelectedIndex = 1;
                    await IdleAsync(window);
                    Assert.IsTrue(title.Text == "Other");
                    rail.SelectedIndex = 0;
                    await Expect(() => title.Text == "Review" && status.Text == "Highlighting diff...");
                    resumeExpansion.TrySetResult();
                    await IdleAsync(window);
                    Assert.IsTrue(status.Text?.Contains("shows changed lines only", StringComparison.Ordinal) == true);
                    StringAssert.StartsWith(status.Text, "GitHub patch", "A resumed diff ends on its own status.");
                    return true;
                }

                if (refreshBehindPicker)
                {
                    var refresh = window.GetVisualDescendants().OfType<Button>()
                        .Single(button => Equals(ToolTip.GetTip(button), "Refresh workspace items"));
                    pickFolder = async (_, _) =>
                    {
                        // The listing's summary is written while the picker is open, before the checkout's outcome.
                        status.Text = "";
                        refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await WaitFor(() => status.Text?.Contains("1 open pull requests", StringComparison.Ordinal) == true, window);
                        File.WriteAllText(created, "Not a worktree");
                        return root;
                    };
                    CheckOut().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    await IdleAsync(window);
                    Assert.IsTrue(status.Text?.StartsWith("Couldn't check out item:", StringComparison.Ordinal) == true);
                    StringAssert.Contains(status.Text, takenReason);

                    // Presses in the Add items dialog are the user's too, so its status replaces the checkout's outcome.
                    window.FindControl<Button>("AddWorkspaceItemsButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await IdleAsync(window);
                    Assert.IsTrue(window.WorkspaceItemPicker is { IsVisible: true });
                    var picker = window.WorkspaceItemPicker!;
                    picker.FindControl<ListBox>("PickerKind")!.SelectedItem = "Issues";
                    var pickItems = picker.FindControl<ListBox>("PickerItems")!;
                    await IdleAsync(window);
                    Assert.IsTrue(pickItems.ItemCount == 1);
                    KeyInput.Send(pickItems, "<Down>");
                    var add = picker.FindControl<Button>("PickerAdd")!;
                    Assert.IsTrue(add.IsEnabled);
                    add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await IdleAsync(window);
                    Assert.IsTrue(status.Text?.Contains("Added", StringComparison.Ordinal) == true);
                    StringAssert.StartsWith(status.Text, "Added");
                    picker.Close();
                    return true;
                }

                var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref holdReviews, hold);
                var loads = Volatile.Read(ref reviewLoads);
                KeyInput.Send(tabs, "<CR>");
                await Expect(() => Volatile.Read(ref reviewLoads) > loads);
                File.WriteAllText(created, "Not a worktree");
                CheckOut().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await Expect(() => status.Text?.StartsWith("Couldn't check out item:", StringComparison.Ordinal) == true);
                Volatile.Write(ref holdReviews, null);
                if (pressAfterFailure)
                {
                    // Any press ends the hold, even one that writes no status of its own.
                    KeyInput.Send(tabs, "j");
                    hold.SetException(new CommandException("GitHub is unavailable."));
                    await IdleAsync(window);
                    Assert.IsTrue(status.Text?.Contains("GitHub is unavailable.", StringComparison.Ordinal) == true);
                    Assert.IsFalse(status.Text!.Contains("Couldn't check out item", StringComparison.Ordinal),
                        $"A press since the checkout's outcome ends its hold: {status.Text}");
                    return true;
                }

                hold.SetException(new CommandException("GitHub is unavailable."));
                await IdleAsync(window);
                Assert.IsTrue(status.Text?.Contains("GitHub is unavailable.", StringComparison.Ordinal) == true);
                StringAssert.StartsWith(status.Text, $"Couldn't check out item: {takenReason}",
                    "The open that was already running when the checkout failed doesn't replace its reason.");

                KeyInput.Send(tabs, "<CR>");
                await IdleAsync(window);
                Assert.IsTrue(status.Text?.Contains("Local checkout", StringComparison.Ordinal) == true);
                Assert.IsFalse(status.Text!.Contains("Couldn't check out item", StringComparison.Ordinal),
                    $"Opening the item again is newer than the checkout's outcome: {status.Text}");
                return true;
            }

            if (directCheckout)
            {
                await IdleAsync(window);
                Assert.IsTrue(tabs.Items.Cast<object>().Any(entry => entry.GetType() == row.GetType()));
                tabs.SelectedItem = tabs.Items.Cast<object>().Single(entry => entry.GetType() == row.GetType());
                Task opening = Task.CompletedTask;
                if (fetchFails)
                    opening = OpenFixturePullRequestAsync(window, new(primary, "origin", slug, [], []), (PullRequest)row);
                else
                    KeyInput.Send(tabs, "<CR>");
                var openStatus = initialDiff ? "Loading pull request" : fetchFails || refreshDiff ? "GitHub patch"
                    : item.Kind == WorkspaceItemKind.PullRequest ? "Local checkout" : "Issue #7";
                await Expect(() => status.Text?.Contains(openStatus, StringComparison.Ordinal) == true);

                if (fetchFails)
                {
                    await WaitForSignal(initialDiff ? diffStarted.Task : expansionStarted.Task);
                    if (!diffFinishesFirst && !initialDiff)
                    {
                        var allFiles = window.FindControl<ToggleButton>("AllFilesToggle")!;
                        allFiles.IsChecked = true;
                        allFiles.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await WaitForSignal(listStarted.Task);
                        if (loadingUnchangedFile)
                        {
                            resumeExpansion.TrySetResult();
                            resumeList.TrySetResult();
                            await WaitForSignal(opening);
                            var files = window.FindControl<ListBox>("ReviewFiles")!;
                            await IdleAsync(window);
                            Assert.IsTrue(files.Items.OfType<ReviewBrowserItem>().Any(file => file.Path == "readme.md"));
                            files.SelectedItem = files.Items.OfType<ReviewBrowserItem>().Single(file => file.Path == "readme.md");
                            KeyInput.Send(files, "<CR>");
                            await WaitForSignal(fileStarted.Task);
                        }
                    }
                }

                if (takenPath)
                    File.WriteAllText(created, "Not a worktree");
                if (refreshDiff)
                {
                    var update = window.FindControl<Button>("UpdateCheckoutButton")!;
                    Assert.IsTrue(update.IsVisible);
                    update.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForSignal(diffStarted.Task);
                }
                var target = window.DescribeItem(row)!;
                var checkout = window.BuildItemMenu(target, pinnable: true, row).OfType<MenuItem>()
                    .Single(entry => Equals(entry.Header, "Check out"));
                if (scenario.EndsWith("shortcut", StringComparison.Ordinal))
                {
                    await IdleAsync(window);
                    Assert.IsTrue(tabs.ContainerFromIndex(tabs.SelectedIndex) is not null);
                    tabs.ContainerFromIndex(tabs.SelectedIndex)!.Focus();
                    KeyInput.Send(tabs, ",?");
                    Assert.IsTrue(window.FindControl<WrapPanel>("KeyHintsItems")!.GetVisualDescendants().OfType<TextBlock>()
                        .Any(text => text.Text == "Check out item"));
                    KeyInput.Send(tabs, "<Esc>");
                    KeyInput.Send(tabs, ",c");
                }
                else
                    checkout.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

                if (renamedRepository)
                {
                    await IdleAsync(window);
                    Assert.IsTrue(status.Text?.StartsWith("Worktree created at", StringComparison.Ordinal) == true
                        || status.Text?.StartsWith("Couldn't check out item:", StringComparison.Ordinal) == true);
                    StringAssert.StartsWith(status.Text, "Worktree created at");
                }

                if (lateCollision || changedAssignment || fetchFails)
                {
                    try
                    {
                        await WaitForSignal(fetchStarted.Task);
                        if (lateCollision)
                            Directory.CreateDirectory(created);
                        else if (changedAssignment)
                        {
                            ChooseCheckout(remembered);
                            await Expect(() => status.Text?.StartsWith("Item checkout:", StringComparison.Ordinal) == true);
                            ChooseCheckout(null);
                            await Expect(() => status.Text == "Item checkout assignment cleared.");
                        }
                        else if (diffFinishesFirst)
                        {
                            // A press that writes no status doesn't make older work's status the user's.
                            if (scenario.Contains("key press", StringComparison.Ordinal))
                                KeyInput.Send(tabs, "j");
                            resumeDiff.TrySetResult();
                            resumeExpansion.TrySetResult();
                            var refinement = initialDiff ? "Local checkout" : "shows changed lines only";
                            await Expect(() => status.Text?.Contains(refinement, StringComparison.Ordinal) == true);
                        }
                    }
                    finally
                    {
                        resumeFetch.TrySetResult();
                    }
                }

                if (changedAssignment)
                {
                    await IdleAsync(window);
                    // A second attempt can report a path collision only once the old attempt has finished
                    // and the item is still unassigned.
                    KeyInput.Send(tabs, ",c");
                    await IdleAsync(window);
                    Assert.Contains("The worktree destination already exists", status.Text ?? "");
                }
                else if (existingBranch || takenPath || lateCollision || fetchFails)
                {
                    var reason = existingBranch ? "a branch named 'issue-7' already exists"
                        : fetchFails ? fetchError : "The worktree destination already exists";
                    await Expect(() => status.Text?.StartsWith("Couldn't check out item:", StringComparison.Ordinal) == true);
                    if (fetchFails)
                    {
                        resumeDiff.TrySetResult();
                        resumeExpansion.TrySetResult();
                        resumeList.TrySetResult();
                        await WaitForSignal(opening);
                        if (!diffFinishesFirst && !initialDiff)
                            await Expect(() => window.FindControl<ListBox>("ReviewFiles")!.Items.OfType<ReviewBrowserItem>()
                                .Any(file => file.Path == "readme.md"));
                        if (loadingUnchangedFile)
                        {
                            resumeFile.TrySetResult();
                            await IdleAsync(window);
                            Assert.IsTrue(window.FindControl<DocumentSurface>("Diff")!.Blocks.OfType<CodeBlock>().Any());
                        }
                    }
                    else if (refreshDiff)
                    {
                        resumeDiff.TrySetResult();
                        await IdleAsync(window);
                        Assert.IsTrue(window.FindControl<ListBox>("ReviewFiles")!.Items.OfType<ReviewBrowserItem>()
                            .Any(file => file.Path == "app.txt"));
                    }
                    StringAssert.Contains(status.Text, reason);
                }
                else
                {
                    Assert.AreEqual(created, await WaitForSignal(reopenedOnWorktree.Task),
                        "The open item must reload on the new worktree without another open action.");
                    await IdleAsync(window);
                    Assert.IsTrue(status.Text?.Contains(openStatus, StringComparison.Ordinal) == true);
                    Assert.IsFalse(window.BuildItemMenu(target, pinnable: true, row).OfType<MenuItem>()
                        .Any(entry => Equals(entry.Header, "Check out")));
                }

                using var reader = new WorkspaceCatalogStore(path);
                var saved = reader.Load().Workspaces.Single().Items.Single(entry => entry.Kind == item.Kind);
                Assert.AreEqual(item.Id, saved.Id);
                Assert.AreEqual(existingBranch || takenPath || lateCollision || changedAssignment || fetchFails ? null : created, saved.Checkout);
                return true;

                void ChooseCheckout(string? directory)
                {
                    var choices = window.BuildItemMenu(target, pinnable: true, row).OfType<MenuItem>()
                        .Single(entry => Equals(entry.Header, "Item checkout")).Items.OfType<MenuItem>();
                    choices.Single(choice => directory is null ? Equals(choice.Header, "Find PR checkout automatically")
                        : Equals(ToolTip.GetTip(choice), directory)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                }
            }
            var usesCreated = scenario is "check out existing PR" or "start existing issue branch";
            if (scenario != "legacy PR" && !addsOpenPr && !changesCheckout)
            {
                var hint = await PickAsync();
                if (usesCreated)
                    StringAssert.Contains(hint, $"Worktree created at {created}.");
            }

            using (var reader = new WorkspaceCatalogStore(path))
            {
                var saved = reader.Load().Workspaces.Single().Items.SingleOrDefault(entry => entry.Kind == item.Kind);
                if (addsOpenPr)
                    Assert.IsNull(saved);
                else
                    Assert.AreEqual(usesCreated ? created : null, saved!.Checkout, "A remembered path must be registered before it is assigned.");
                if (scenario != "new PR" && !addsOpenPr)
                    Assert.AreEqual(item.Id, saved!.Id, "Checking out an existing item must retain its identity.");
            }

            TaskCompletionSource? paletteReload = null;
            var paletteReloads = 0;
            var paletteDiffs = 0;
            if (paletteAdd)
            {
                await OpenFixturePullRequestAsync(window, new(primary, "origin", slug, [], []), (PullRequest)row);
                await IdleAsync(window);
                if (behindChat)
                {
                    tabs.SelectedItem = tabs.Items.OfType<CopilotSession>().Single();
                    KeyInput.Send(tabs, "<CR>");
                    await IdleAsync(window);
                }
                paletteReloads = Volatile.Read(ref reviewLoads);
                paletteDiffs = Volatile.Read(ref diffLoads);
                paletteReload = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref holdReviews, paletteReload);
                var palette = window.FindControl<GoToPalette>("GoTo")!;
                Assert.IsTrue(window.OpenGoTo(GoToSources.All));
                palette.Query.Text = "org/main#42";
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>()
                    .Any(entry => entry.Text == "Add org/main#42 to Review"), window);
                KeyInput.Send(palette.Query, "<CR>");
                await WaitFor(() => Volatile.Read(ref reviewLoads) > paletteReloads, window);
                if (behindChat)
                {
                    await WaitFor(() => status.Text?.StartsWith("Added", StringComparison.Ordinal) == true, window);
                    StringAssert.StartsWith(status.Text, "Added",
                        "An open PR reloading behind the chat must not replace the add's result.");
                }
                else
                {
                    Assert.IsNotNull(window.ItemChangeMessage, "The palette add should not wait for the open PR reload.");
                }
            }
            else if (addsOpenPr)
            {
                await OpenFixturePullRequestAsync(window, new(primary, "origin", slug, [], []), (PullRequest)row);
            }
            else
            {
                await IdleAsync(window);
                Assert.IsTrue(tabs.Items.Cast<object>().Any(entry => entry.GetType() == row.GetType()));
                tabs.SelectedItem = tabs.Items.Cast<object>().Single(entry => entry.GetType() == row.GetType());
                KeyInput.Send(tabs, "<CR>");
            }

            var opened = item.Kind == WorkspaceItemKind.PullRequest ? diffDirectory : issueDirectory;
            Assert.AreEqual(usesCreated ? created : remembered,
                await WaitForSignal(opened.Task));
            if (!paletteAdd)
            {
                await IdleAsync(window);
                Assert.IsTrue(status.Text?.Contains(
                    item.Kind == WorkspaceItemKind.PullRequest ? "Local checkout" : "Issue #7", StringComparison.Ordinal) == true);
                Assert.IsFalse(status.Text?.Contains("no longer registered", StringComparison.Ordinal) == true);
            }
            if (scenario == "legacy PR")
            {
                var loads = Volatile.Read(ref reviewLoads);
                var target = window.DescribeItem(row)!;
                await window.SetWorkspaceItemAsync(workspace.Id, target, include: false, pin: true);
                StringAssert.StartsWith(status.Text, "Unpinned");
                await window.SetWorkspaceItemAsync(workspace.Id, target, include: true, pin: true);
                StringAssert.StartsWith(status.Text, "Pinned");
                Assert.AreEqual(loads, Volatile.Read(ref reviewLoads), "Pinning an unassigned PR doesn't change its checkout.");
            }
            else if (scenario == "start existing issue branch")
            {
                // Unpinning drops the worktree assignment, so the open issue reloads in the primary checkout.
                await window.SetWorkspaceItemAsync(workspace.Id, window.DescribeItem(row)!, include: false, pin: true);
                Assert.IsNotNull(window.ItemChangeMessage);
                await window.ItemChangeMessage;
                StringAssert.StartsWith(status.Text, "Unpinned", "The change's message follows the issue's reload.");
            }
            else if (changesCheckout)
            {
                tabs.SelectedItem = tabs.Items.OfType<CopilotSession>().Single();
                KeyInput.Send(tabs, "<CR>");
                await IdleAsync(window);
                Assert.IsTrue(window.FindControl<TextBlock>("ChatTitle")!.Text == "Chat / Side chat");
                var loads = Volatile.Read(ref reviewLoads);
                var diffs = Volatile.Read(ref diffLoads);
                var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref holdReviews, hold);
                var pr = tabs.Items.OfType<PullRequest>().Single();
                window.BuildItemMenu(window.DescribeItem(pr)!, pinnable: true, pr)
                    .OfType<MenuItem>().Single(entry => Equals(entry.Header, "Item checkout"))
                    .Items.OfType<MenuItem>().Single(choice => Equals(ToolTip.GetTip(choice), remembered))
                    .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await Expect(() => Volatile.Read(ref reviewLoads) > loads);
                await Expect(() => status.Text?.StartsWith("Item checkout:", StringComparison.Ordinal) == true);
                hold.SetResult();
                await IdleAsync(window);
                Assert.IsTrue(Volatile.Read(ref diffLoads) > diffs);
                StringAssert.StartsWith(status.Text, "Item checkout:", "A reload behind the chat leaves its status to the change's message.");
            }
            else if (addsOpenPr)
            {
                if (paletteAdd)
                {
                    if (!behindChat)
                        Assert.IsFalse(window.ItemChangeMessage!.IsCompleted,
                            "The palette add's status completion must wait for the open PR reload.");
                    paletteReload!.SetResult();
                    if (window.ItemChangeMessage is { } itemMessage)
                        await itemMessage;
                    await IdleAsync(window);
                    Assert.IsTrue(Volatile.Read(ref diffLoads) > paletteDiffs);
                    StringAssert.StartsWith(status.Text, "Added",
                        "The generic checkout reload must not inherit the palette lookup's placeholder ownership.");
                    return true;
                }

                var refresh = window.GetVisualDescendants().OfType<Button>()
                    .Single(button => Equals(ToolTip.GetTip(button), "Refresh workspace items"));
                const string refreshError = "Couldn't refresh pull requests: GitHub is unavailable.";
                async Task FailRefreshAsync()
                {
                    Volatile.Write(ref failListing, 1);
                    status.Text = "";
                    refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Expect(() => status.Text?.Contains(refreshError, StringComparison.Ordinal) == true);
                    Volatile.Write(ref failListing, 0);
                }

                if (behindChat)
                {
                    tabs.SelectedItem = tabs.Items.OfType<CopilotSession>().Single();
                    KeyInput.Send(tabs, "<CR>");
                    await IdleAsync(window);
                    Assert.IsTrue(window.FindControl<TextBlock>("ChatTitle")!.Text == "Chat / Side chat");
                }

                if (behindIssue)
                {
                    tabs.SelectedItem = tabs.Items.OfType<Issue>().Single();
                    KeyInput.Send(tabs, "<CR>");
                    await IdleAsync(window);
                    Assert.IsTrue(status.Text?.Contains("Issue #7", StringComparison.Ordinal) == true);
                }

                if (scenario.Contains("refresh error", StringComparison.Ordinal))
                    await FailRefreshAsync();

                var loads = Volatile.Read(ref reviewLoads);
                var diffs = Volatile.Read(ref diffLoads);
                var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref holdReviews, hold);
                StringAssert.StartsWith(await PickAsync(), "Added", "The reload's progress must not replace the change's message.");
                await Expect(() => Volatile.Read(ref reviewLoads) > loads);
                if (behindChat || behindIssue)
                {
                    StringAssert.StartsWith(status.Text, "Added", "Behind another pane the change's message shows without waiting for the reload.");
                }
                else
                {
                    Assert.IsFalse(window.ItemChangeMessage!.IsCompleted, "The add must not wait for the open PR to reload.");
                }

                if (scenario == "add open PR, reload fails")
                {
                    hold.SetException(new CommandException("GitHub is unavailable."));
                    await window.ItemChangeMessage!;
                    StringAssert.Contains(status.Text, "GitHub is unavailable.", "A failed reload's error is newer than the change's message.");
                    return true;
                }

                if (scenario == "add open PR behind a chat, refresh error recurs")
                    await FailRefreshAsync();

                if (scenario == "add open PR, reopened during reload")
                {
                    Volatile.Write(ref holdReviews, null);
                    await OpenFixturePullRequestAsync(window, new(primary, "origin", slug, [], []), (PullRequest)row);
                }

                hold.SetResult();
                await IdleAsync(window);
                Assert.IsTrue(Volatile.Read(ref diffLoads) > diffs);
                if (window.ItemChangeMessage is { } pending)
                    await pending;
                if (scenario == "add open PR behind a chat, refresh error recurs")
                    StringAssert.Contains(status.Text, refreshError, "A refresh error written since the change is newer news.");
                else if (scenario == "add open PR, reopened during reload")
                    Assert.IsFalse(status.Text?.StartsWith("Added", StringComparison.Ordinal) == true,
                        $"The reopened PR's status is newer than the change's message: {status.Text}");
                else if (behindChat || behindIssue)
                    StringAssert.StartsWith(status.Text, "Added", "A reload behind another pane leaves its status to the change's message.");
                using var reader = new WorkspaceCatalogStore(path);
                Assert.AreEqual(remembered, reader.Load().Workspaces.Single().Items.Single(entry => entry.Kind == item.Kind).Checkout);
            }

            async Task<string?> PickAsync()
            {
                window.FindControl<Button>("AddWorkspaceItemsButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await IdleAsync(window);
                Assert.IsTrue(window.WorkspaceItemPicker is { IsVisible: true });
                var picker = window.WorkspaceItemPicker!;
                picker.FindControl<ListBox>("PickerKind")!.SelectedItem = item.Kind == WorkspaceItemKind.PullRequest
                    ? "Pull requests" : "Issues";
                var pickItems = picker.FindControl<ListBox>("PickerItems")!;
                await IdleAsync(window);
                Assert.IsTrue(pickItems.ItemCount == 1);
                var add = picker.FindControl<Button>("PickerAdd")!;
                var worktree = picker.FindControl<Button>("PickerWorktree")!;
                var action = usesCreated ? worktree : add;
                Assert.AreEqual(!usesCreated, add.IsEnabled);
                Assert.IsTrue(action.IsEnabled);
                action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Expect(() => picker.FindControl<Button>("PickerDone")!.IsEnabled && !add.IsEnabled);
                var hint = picker.FindControl<TextBlock>("PickerHint")!.Text;
                picker.Close();
                await Expect(() => window.WorkspaceItemPicker is null);
                return hint;
            }

            // Whether a request the scenario holds may still be unanswered, so the window can't finish its work yet.
            bool Held() => holdReviews is { Task.IsCompleted: false }
                || (lateCollision || changedAssignment || fetchFails) && !resumeFetch.Task.IsCompleted
                || gitHubPatch && !resumeExpansion.Task.IsCompleted
                || fetchFails && !resumeList.Task.IsCompleted
                || (initialDiff || refreshDiff) && !resumeDiff.Task.IsCompleted
                || loadingUnchangedFile && !resumeFile.Task.IsCompleted;

            async Task Expect(Func<bool> done, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(done))] string condition = "")
            {
                if (Held())
                {
                    await WaitFor(done, window, condition: condition);
                    return;
                }

                await IdleAsync(window);
                Assert.IsTrue(done(), condition);
            }
        }
        finally
        {
            resumeDiff.TrySetResult();
            resumeExpansion.TrySetResult();
            resumeList.TrySetResult();
            resumeFile.TrySetResult();
            window.WorkspaceItemPicker?.Close();
            window.Close();
        }
        return true;

        static Task<string> Record(TaskCompletionSource<string> signal, string directory, string result)
        {
            signal.TrySetResult(directory);
            return Task.FromResult(result);
        }

        async Task<string> HoldFetch()
        {
            fetchStarted.TrySetResult();
            await resumeFetch.Task.WaitAsync(TestContext.CancellationToken);
            if (fetchFails)
                throw new CommandException(fetchError);
            return "";
        }

        async Task<string> HoldExpansion()
        {
            expansionStarted.TrySetResult();
            await resumeExpansion.Task.WaitAsync(TestContext.CancellationToken);
            throw new CommandException("Could not read the file.");
        }

        async Task<string> HoldList()
        {
            listStarted.TrySetResult();
            await resumeList.Task.WaitAsync(TestContext.CancellationToken);
            return "app.txt\0readme.md\0";
        }

        async Task<string> HoldDiff()
        {
            diffStarted.TrySetResult();
            await resumeDiff.Task.WaitAsync(TestContext.CancellationToken);
            return refreshDiff ? patch : "";
        }

        async Task<string> HoldFile()
        {
            fileStarted.TrySetResult();
            await resumeFile.Task.WaitAsync(TestContext.CancellationToken);
            return "An unchanged file.\n";
        }

        Task<string> UpdateFixtureCheckout()
        {
            Volatile.Write(ref worktreeUpdated, 1);
            return Task.FromResult("");
        }

        Task<string> CountDiff(string directory)
        {
            Interlocked.Increment(ref diffLoads);
            return Record(directCheckout && directory == created ? reopenedOnWorktree : diffDirectory, directory, "");
        }

        Task<string> CountReviewLoad(string result)
        {
            Interlocked.Increment(ref reviewLoads);
            return Volatile.Read(ref holdReviews) is { } hold
                ? hold.Task.ContinueWith(held => { held.GetAwaiter().GetResult(); return result; }, TaskScheduler.Default)
                : Task.FromResult(result);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task WorkspaceItemsOpenInTheirSharedCheckoutAfterReload() => s_session.Dispatch<bool>(async () =>
    {
        const string slug = "github.com/org/main";
        var root = Directory.CreateTempSubdirectory("item-checkouts-").FullName;
        var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
        var shared = Directory.CreateDirectory(Path.Combine(root, "shared checkout")).FullName;
        File.WriteAllText(Path.Combine(shared, "SharedOnly.txt"), "shared checkout");
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", primary, GitHubId: 101));
        (catalog, repository) = catalog.AddRepository(repository with { LocalPath = shared });
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Review and triage",
            [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForIssue(repository.Id, 7)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        using (var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db")))
            state.SetCheckout(FixtureIdentity(slug), 42, shared);

        var commands = new ConcurrentQueue<(string Directory, string Command)>();
        var reviewStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseSharedReview = 0;
        var refreshed = 0;
        var head = new string('b', 40);
        var @base = new string('a', 40);
        var service = FixtureService((directory, program, args, token) =>
        {
            return (program, args) switch
            {
                ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(directory),
                ("git", ["remote"]) => Task.FromResult("origin\n"),
                ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/main.git\n"),
                ("gh", ["pr", "list", ..]) when Volatile.Read(ref refreshed) == 2 =>
                    Task.FromException<string>(new CommandException("Listing unavailable.")),
                ("gh", ["pr", "list", ..]) => Task.FromResult(Volatile.Read(ref refreshed) == 1
                    ? """[{"number":42,"title":"Fix rendering after refresh","author":{"login":"dev"}}]"""
                    : """[{"number":42,"title":"Fix rendering","author":{"login":"dev"}}]"""),
                ("gh", ["issue", "list", ..]) when Volatile.Read(ref refreshed) == 1 =>
                    Task.FromResult("""[{"number":7,"title":"Rendering bug after refresh","author":{"login":"tester"}}]"""),
                ("gh", ["issue", "list", ..]) => Log(directory, "list issues",
                    """[{"number":7,"title":"Rendering bug","author":{"login":"tester"}}]"""),
                ("gh", ["pr", "view", "42", .., "--json", "closingIssuesReferences"]) =>
                    Task.FromResult("""{"closingIssuesReferences":[]}"""),
                ("gh", ["pr", "view", "42", .., "--json", var fields]) when fields.StartsWith("id,baseRefOid,", StringComparison.Ordinal)
                    && directory == shared && Interlocked.Exchange(ref pauseSharedReview, 0) != 0 => PauseReviewAsync(token),
                ("gh", ["pr", "view", "42", .., "--json", var fields]) when fields.StartsWith("id,baseRefOid,", StringComparison.Ordinal) =>
                    Log(directory, "review", $$"""{"baseRefOid":"{{@base}}","headRefOid":"{{head}}","state":"OPEN","body":""}"""),
                ("gh", ["issue", "view", "7", .., "--json", var fields]) when fields.StartsWith("id,", StringComparison.Ordinal) =>
                    Log(directory, "issue", """{"number":7,"title":"Rendering bug","body":"Broken.","state":"OPEN","author":{"login":"tester"}}"""),
                ("gh", ["issue", "view", "7", ..]) =>
                    Task.FromResult("""{"number":7,"title":"Rendering bug","state":"OPEN","author":{"login":"tester"}}"""),
                ("git", ["worktree", "list", "--porcelain", "-z"]) =>
                    Task.FromResult($"worktree {primary}\0HEAD {head}\0\0worktree {shared}\0HEAD {head}\0\0"),
                ("git", ["merge-base", ..]) => Task.FromResult(@base),
                ("git", ["cat-file", "-t", _]) => Task.FromResult("commit\n"),
                ("git", ["cat-file", "-e", ..]) or ("git", ["status", ..]) => Task.FromResult(""),
                ("git", ["diff", ..]) => Log(directory, "diff", ""),
                ("git", ["ls-tree", ..]) => Task.FromResult(""),
                ("git", ["ls-files", ..]) => Task.FromResult(directory == shared ? "SharedOnly.txt\0" : ""),
                _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
            };
        });

        var window = ShowWorkspace();
        try
        {
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            await IdleAsync(window);
            Assert.IsTrue(tabs.Items.OfType<Issue>().Any(issue => issue.Title == "Rendering bug") && commands.Contains((primary, "list issues")));
            var issue = tabs.Items.OfType<Issue>().Single();
            tabs.SelectedItem = issue;
            await IdleAsync(window);
            Assert.IsTrue(tabs.ContainerFromIndex(0) is not null);
            tabs.ContainerFromIndex(0)!.Focus();
            KeyInput.Send(tabs, ",?");
            Assert.IsTrue(window.FindControl<WrapPanel>("KeyHintsItems")!.GetVisualDescendants().OfType<TextBlock>()
                .Any(text => text.Text == "Choose item checkout"));
            KeyInput.Send(tabs, "<Esc>");
            ChooseCheckout(window, issue, shared);
            await IdleAsync(window);
            Assert.IsTrue(StatusOf(window).StartsWith("Item checkout:", StringComparison.Ordinal));
            await window.SetWorkspaceItemAsync(workspace.Id, window.DescribeItem(new PullRequest(42, "Fix rendering", "dev", false)
                { Repository = slug, RepositoryIdentity = FixtureIdentity(slug) })!, include: true);
        }
        finally
        {
            await CloseAsync(window);
        }

        window = ShowWorkspace();
        try
        {
            await OpenAsync(window, row => row is PullRequest, "diff", shared);
            await IdleAsync(window);
            Assert.IsTrue(StatusOf(window).Contains("Local checkout", StringComparison.Ordinal));
            Assert.IsTrue(commands.Contains((shared, "review")));
            Assert.IsFalse(commands.Contains((primary, "diff")), "Another worktree at the head must not take over a pinned review.");
            Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            await IdleAsync(window);
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>().Any(item => item.Text == "SharedOnly.txt"), window);
            KeyInput.Send(palette.Query, "<Esc>");
            await OpenAsync(window, row => row is Issue, "issue", shared);
            await IdleAsync(window);
            Assert.IsTrue(StatusOf(window).Contains("Issue #7", StringComparison.Ordinal));
            Assert.IsFalse(commands.Contains((primary, "issue")));

            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            var request = tabs.Items.OfType<PullRequest>().Single();
            Volatile.Write(ref pauseSharedReview, 1);
            tabs.SelectedItem = request;
            KeyInput.Send(tabs, "<CR>");
            await WaitForSignal(reviewStarted.Task);
            ChooseCheckout(window, request, primary);
            await WaitForSignal(reviewCanceled.Task);
            await IdleAsync(window);
            Assert.IsTrue(commands.Contains((primary, "diff")));
        }
        finally
        {
            await CloseAsync(window);
        }

        commands.Clear();
        using (var store = new WorkspaceCatalogStore(database))
        {
            var loaded = store.Load();
            var request = loaded.Workspaces.Single().Items.Single(item => item.Kind == WorkspaceItemKind.PullRequest);
            store.Save(loaded.SetItemCheckout(workspace.Id, request.Id, shared).RemoveCheckout(repository.Id, shared));
        }
        window = ShowWorkspace();
        try
        {
            await OpenAsync(window, row => row is Issue, "issue", primary);
            await IdleAsync(window);
            Assert.IsTrue(StatusOf(window).Contains($"using primary checkout {primary}", StringComparison.Ordinal));
            await OpenAsync(window, row => row is PullRequest, "diff", primary);
            await IdleAsync(window);
            Assert.IsTrue(StatusOf(window).Contains($"using primary checkout {primary}", StringComparison.Ordinal)
                && StatusOf(window).Contains("Local checkout", StringComparison.Ordinal));
            Volatile.Write(ref refreshed, 1);
            var refresh = window.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(ToolTip.GetTip(button), "Refresh workspace items"));
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            await IdleAsync(window);
            Assert.IsTrue(tabs.Items.OfType<PullRequest>().SingleOrDefault()?.Title == "Fix rendering after refresh"
                && tabs.Items.OfType<Issue>().SingleOrDefault()?.Title == "Rendering bug after refresh");
            StringAssert.Contains(StatusOf(window), $"using primary checkout {primary}");
            Volatile.Write(ref refreshed, 2);
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.IsTrue(StatusOf(window).Contains("Couldn't refresh pull requests: Listing unavailable.", StringComparison.Ordinal));
            StringAssert.Contains(StatusOf(window), $"using primary checkout {primary}");
        }
        finally
        {
            window.Close();
        }

        return true;

        Task<string> Log(string directory, string command, string result)
        {
            commands.Enqueue((directory, command));
            return Task.FromResult(result);
        }

        async Task<string> PauseReviewAsync(CancellationToken token)
        {
            reviewStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("The delay should only complete by cancellation.");
            }
            finally
            {
                reviewCanceled.TrySetResult();
            }
        }

        ReviewWindow ShowWorkspace()
        {
            var view = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
            view.Show();
            return view;
        }

        static string StatusOf(ReviewWindow view) => view.FindControl<TextBlock>("Status")!.Text ?? "";

        static void ChooseCheckout(ReviewWindow view, object row, string path)
        {
            var choices = view.BuildItemMenu(view.DescribeItem(row)!, pinnable: row is not RepositoryEntry, row)
                .OfType<MenuItem>().Single(entry => Equals(entry.Header, "Item checkout"));
            choices.Items.OfType<MenuItem>().Single(choice => Equals(choice.Header, Path.GetFileName(path))
                && Equals(ToolTip.GetTip(choice), path))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        }

        async Task OpenAsync(ReviewWindow view, Func<object, bool> match, string command, string checkout)
        {
            var tabs = view.FindControl<ListBox>("ItemTabs")!;
            await IdleAsync(view);
            Assert.IsTrue(tabs.Items.Cast<object>().Any(match));
            tabs.SelectedItem = tabs.Items.Cast<object>().Single(match);
            KeyInput.Send(tabs, "<CR>");
            await IdleAsync(view);
            Assert.IsTrue(commands.Contains((checkout, command)));
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ChangingAHiddenPullRequestsCheckoutKeepsItsPushUnseen() => s_session.Dispatch<bool>(async () =>
    {
        const string slug = "github.com/org/main";
        static string Sha(char c) => new(c, 40);
        var root = Directory.CreateTempSubdirectory("hidden-checkout-visit-").FullName;
        var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
        var shared = Directory.CreateDirectory(Path.Combine(root, "shared")).FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", primary, GitHubId: 101));
        (catalog, repository) = catalog.AddRepository(repository with { LocalPath = shared });
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Review",
            [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 42), WorkspaceItem.ForIssue(repository.Id, 7)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        var commands = new ConcurrentQueue<(string Directory, string Command)>();
        var head = Sha('1');
        var @base = Sha('a');
        var service = FixtureService((directory, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(directory),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/main.git\n"),
            ("gh", ["pr", "list", ..]) => Task.FromResult(
                $$"""[{"number":42,"title":"Iterate","author":{"login":"dev"},"headRefOid":"{{Volatile.Read(ref head)}}"}]"""),
            ("gh", ["issue", "list", ..]) => Task.FromResult("""[{"number":7,"title":"Rendering bug","author":{"login":"tester"}}]"""),
            ("gh", ["pr", "view", "42", .., "--json", "closingIssuesReferences"]) => Task.FromResult("""{"closingIssuesReferences":[]}"""),
            ("gh", ["pr", "view", "42", .., "--json", var fields]) when fields.StartsWith("id,baseRefOid,", StringComparison.Ordinal) =>
                Log(directory, "review", $$"""{"baseRefOid":"{{@base}}","headRefOid":"{{Volatile.Read(ref head)}}","state":"OPEN","body":""}"""),
            ("gh", ["issue", "view", "7", .., "--json", var fields]) when fields.StartsWith("id,", StringComparison.Ordinal) =>
                Task.FromResult("""{"number":7,"title":"Rendering bug","body":"Broken.","state":"OPEN","author":{"login":"tester"}}"""),
            ("gh", ["issue", "view", "7", ..]) => Task.FromResult("""{"number":7,"title":"Rendering bug","state":"OPEN","author":{"login":"tester"}}"""),
            ("git", ["worktree", "list", "--porcelain", "-z"]) =>
                Task.FromResult($"worktree {primary}\0HEAD {@base}\0\0worktree {shared}\0HEAD {@base}\0\0"),
            ("git", ["merge-base", ..]) => Task.FromResult(@base),
            ("git", ["cat-file", "-t", _]) => Task.FromResult("commit\n"),
            ("git", ["cat-file", "-e", ..]) or ("git", ["status", ..]) => Task.FromResult(""),
            ("git", ["diff", ..]) or ("gh", ["pr", "diff", "42", ..]) => Log(directory, "diff", ""),
            ("git", ["ls-tree", ..]) or ("git", ["ls-files", ..]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            var status = window.FindControl<TextBlock>("Status")!;
            using var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
            await IdleAsync(window);
            Assert.IsTrue(tabs.Items.OfType<PullRequest>().Any() && tabs.Items.OfType<Issue>().Any());
            tabs.SelectedItem = tabs.Items.OfType<PullRequest>().Single();
            KeyInput.Send(tabs, "<CR>");
            await IdleAsync(window);
            Assert.IsTrue(state.Load(FixtureIdentity(slug), 42).SeenHead == Sha('1') && commands.Contains((primary, "diff")));

            Volatile.Write(ref head, Sha('2'));
            window.GetVisualDescendants().OfType<Button>().Single(button => Equals(ToolTip.GetTip(button), "Refresh workspace items"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.IsTrue(Marked());

            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            tabs.SelectedItem = tabs.Items.OfType<Issue>().Single();
            KeyInput.Send(tabs, "<CR>");
            await IdleAsync(window);
            Assert.IsTrue(status.Text?.Contains("Issue #7", StringComparison.Ordinal) == true);
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            await IdleAsync(window);
            Assert.IsTrue(dock.FocusedPane == ReviewWindow.Panes.Issue);

            // Behind the issue, the pull request reloads in its new checkout at the push the reviewer hasn't seen.
            var request = tabs.Items.OfType<PullRequest>().Single();
            window.BuildItemMenu(window.DescribeItem(request)!, pinnable: true, request)
                .OfType<MenuItem>().Single(entry => Equals(entry.Header, "Item checkout"))
                .Items.OfType<MenuItem>().Single(choice => Equals(ToolTip.GetTip(choice), shared))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await IdleAsync(window);
            Assert.IsTrue(commands.Contains((shared, "review")) && commands.Contains((shared, "diff")));
            Assert.AreEqual(Sha('1'), state.Load(FixtureIdentity(slug), 42).SeenHead, "Reloading behind the issue doesn't visit the new push.");
            Assert.IsTrue(Marked(), "The push stays marked until the pull request is shown.");

            // Returning to the pull request's loaded pane shows the push.
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            await IdleAsync(window);
            Assert.IsTrue(state.Load(FixtureIdentity(slug), 42).SeenHead == Sha('2') && !Marked());
            return true;

            bool Marked() => tabs.Items.OfType<PullRequest>().SingleOrDefault() is { HasNewPushes: true } listed
                && tabs.ContainerFromIndex(tabs.Items.IndexOf(listed))?
                    .GetVisualDescendants().OfType<TextBlock>().Any(text => text.IsVisible && text.Text == "New pushes") == true;
        }
        finally
        {
            await CloseAsync(window);
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }

        Task<string> Log(string directory, string command, string result)
        {
            commands.Enqueue((directory, command));
            return Task.FromResult(result);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("unsaved")]
    [DataRow("unsaved, cached listing during refresh")]
    [DataRow("missing checkout")]
    [DataRow("chosen issue branch")]
    [DataRow("failed open, then another checkout")]
    [DataRow("file search after an issue file")]
    public Task PullRequestsWithoutAChosenCheckoutFollowTheirRepository(string scenario) => s_session.Dispatch<bool>(async () =>
    {
        const string slug = "github.com/org/docs";
        var unsaved = scenario.StartsWith("unsaved", StringComparison.Ordinal);
        var searchesFiles = scenario == "file search after an issue file";
        var root = Directory.CreateTempSubdirectory("item-checkouts-").FullName;
        var main = Directory.CreateDirectory(Path.Combine(root, "main")).FullName;
        var docs = Directory.CreateDirectory(Path.Combine(root, "docs")).FullName;
        var shared = Directory.CreateDirectory(Path.Combine(root, "docs shared")).FullName;
        File.WriteAllText(Path.Combine(shared, "SharedOnly.txt"), "shared checkout\n");
        var database = Path.Combine(root, "catalog.db");
        var (catalog, mainRepository) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", main, GitHubId: 101));
        (catalog, var docsRepository) = catalog.AddRepository(new(Guid.NewGuid(), "github.com", "org", "docs", docs, GitHubId: 102));
        (catalog, docsRepository) = catalog.AddRepository(docsRepository with { LocalPath = shared });
        var pinned = searchesFiles ? WorkspaceItem.ForIssue(docsRepository.Id, 7) : WorkspaceItem.ForPullRequest(docsRepository.Id, 9);
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Docs", [WorkspaceItem.ForRepository(mainRepository.Id),
            WorkspaceItem.ForRepository(docsRepository.Id), .. unsaved ? [] : new[] { pinned }]);
        catalog = catalog.AddWorkspace(workspace);
        if (!unsaved)
            catalog = catalog.SetItemCheckout(workspace.Id, pinned.Id, shared);
        if (scenario == "missing checkout")
            catalog = catalog.RemoveCheckout(docsRepository.Id, shared);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog);
        }

        var holdListing = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (scenario == "unsaved, cached listing during refresh")
        {
            using var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db"));
            cache.Save(docs, new ReviewWorkspace(docs, "origin", slug, [], [])
                { RepositoryIdentity = FixtureIdentity(slug) }, DateTimeOffset.UtcNow);
        }
        else
        {
            holdListing.SetResult("[]");
        }

        var commands = new ConcurrentQueue<(string Directory, string Command)>();
        var head = new string('b', 40);
        // A branch built on the head, which only a checkout chosen for the pull request reviews locally.
        var stacked = new string('c', 40);
        var worktrees = scenario switch
        {
            "missing checkout" => $"worktree {docs}\0HEAD {stacked}\0branch refs/heads/stacked\0\0",
            "chosen issue branch" => $"worktree {docs}\0HEAD {new string('d', 40)}\0branch refs/heads/main\0\0"
                + $"worktree {shared}\0HEAD {stacked}\0branch refs/heads/issue-7\0\0",
            // A detached checkout at the commit an earlier "Checkout in worktree" fetched, which needs the head fetched to compare.
            _ => $"worktree {docs}\0HEAD {new string('d', 40)}\0branch refs/heads/main\0\0worktree {shared}\0HEAD {stacked}\0\0",
        };
        var @base = new string('a', 40);
        var service = FixtureService((directory, program, args, token) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(directory),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult(directory == main ? "https://github.com/org/main.git\n"
                : directory == shared && scenario == "failed open, then another checkout" ? "https://github.com/org/other.git\n"
                : "https://github.com/org/docs.git\n"),
            ("gh", ["pr", "list", ..]) when directory == docs => LogThen(directory, "list", holdListing.Task),
            ("gh", ["pr", "list", ..]) => Log(directory, "list", "[]"),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["issue", "view", "7", .., "--json", var fields]) when fields.StartsWith("id,", StringComparison.Ordinal) =>
                Log(directory, "issue", """{"number":7,"title":"Docs bug","body":"Broken.","state":"OPEN","author":{"login":"tester"}}"""),
            ("gh", ["issue", "view", "7", ..]) => Task.FromResult("""{"number":7,"title":"Docs bug","state":"OPEN","author":{"login":"tester"}}"""),
            ("gh", ["pr", "view", "9", .., "--json", "closingIssuesReferences"]) => Task.FromResult("""{"closingIssuesReferences":[]}"""),
            ("gh", ["pr", "view", "9", .., "--json", "headRefOid"]) => Task.FromResult($$"""{"headRefOid":"{{head}}"}"""),
            ("gh", ["pr", "view", "9", .., "--json", var fields]) when fields.StartsWith("id,baseRefOid,", StringComparison.Ordinal) =>
                Log(directory, "review", $$"""{"baseRefOid":"{{@base}}","headRefOid":"{{head}}","headRefName":"topic","state":"OPEN","body":""}"""),
            ("gh", ["pr", "diff", "9", ..]) => Log(directory, "remote diff", ""),
            ("git", ["worktree", "list", "--porcelain", "-z"]) => Task.FromResult(worktrees),
            ("git", ["merge-base", var local, var other]) => Task.FromResult(local == stacked && other == head ? head : @base),
            ("git", ["rev-parse", "-q", "--verify", var reference]) when reference.StartsWith("refs/agent-review/pull/9", StringComparison.Ordinal) =>
                Task.FromResult(stacked),
            ("git", ["fetch", "--quiet", "--no-tags", "--", var remote, _]) => Log(directory, $"fetch from '{remote}'", ""),
            ("git", ["cat-file", "-e", var commit]) when unsaved && commit.StartsWith(head, StringComparison.Ordinal) =>
                Task.FromException<string>(new CommandException("Not fetched.", exitCode: 1, diagnostics: "")),
            ("git", ["cat-file", "-t", _]) => Task.FromResult("commit\n"),
            ("git", ["cat-file", "-e", ..]) or ("git", ["status", ..]) => Task.FromResult(""),
            ("git", ["diff", ..]) => Log(directory, "diff", ""),
            ("git", ["ls-files", ..]) => Task.FromResult(directory == shared ? "SharedOnly.txt\0" : directory == docs ? "Docs.txt\0" : "Main.txt\0"),
            ("git", ["ls-tree", ..]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await Expect(() => commands.Contains((docs, "list")));
            var request = new PullRequest(9, "Docs fix", "dev", false) { Repository = slug, RepositoryIdentity = FixtureIdentity(slug) };
            if (searchesFiles)
            {
                // An issue's file from its own checkout, then a pull request without one: searching must not stay in the issue's.
                var tabs = window.FindControl<ListBox>("ItemTabs")!;
                await Expect(() => tabs.Items.OfType<Issue>().Any());
                tabs.SelectedItem = tabs.Items.OfType<Issue>().Single();
                KeyInput.Send(tabs, "<CR>");
                await Expect(() => commands.Contains((shared, "issue")));
                var palette = window.FindControl<GoToPalette>("GoTo")!;
                Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
                palette.Query.Text = "SharedOnly";
                await IdleAsync(window);
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == "SharedOnly.txt", window);
                KeyInput.Send(palette.Query, "<CR>");
                var status = window.FindControl<TextBlock>("Status")!;
                await IdleAsync(window);
                Assert.IsTrue(status.Text?.Contains(Path.Combine(shared, "SharedOnly.txt"), StringComparison.Ordinal) == true);

                await OpenFixturePullRequestAsync(window, new ReviewWorkspace(docs, "origin", slug, [], []), request);
                await Expect(() => commands.Any(command => command.Command is "diff" or "remote diff"));
                Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
                palette.Query.Text = "";
                await IdleAsync(window);
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>().Any(item => item.Text == "Docs.txt")
                    && palette.Results.Items.OfType<GoToItem>().Any(item => item.Text == "Main.txt"), window);
                Assert.IsFalse(palette.Results.Items.OfType<GoToItem>().Any(item => item.Text == "SharedOnly.txt"),
                    "The issue's file is no longer shown, so its checkout isn't searched for the pull request.");
                KeyInput.Send(palette.Query, "<Esc>");
                return true;
            }

            await OpenFixturePullRequestAsync(window, new ReviewWorkspace(docs, "origin", slug, [], []), request);
            if (scenario == "failed open, then another checkout")
            {
                var status = window.FindControl<TextBlock>("Status")!;
                await Expect(() => status.Text?.Contains("github.com/org/other", StringComparison.Ordinal) == true);
                window.BuildItemMenu(window.DescribeItem(request)!, pinnable: true, request)
                    .OfType<MenuItem>().Single(item => Equals(item.Header, "Item checkout"))
                    .Items.OfType<MenuItem>().Single(choice => Equals(ToolTip.GetTip(choice), docs) && choice.Header is not "Find PR checkout automatically")
                    .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await Expect(() => commands.Contains((docs, "review")));
                return true;
            }
            if (scenario == "missing checkout")
            {
                await Expect(() => commands.Contains((docs, "remote diff")));
                Assert.IsFalse(commands.Contains((docs, "diff")), "The fallback checkout's other branch isn't the review's local side.");
                return true;
            }

            if (scenario == "chosen issue branch")
            {
                await Expect(() => commands.Contains((shared, "diff")));
                window.BuildItemMenu(window.DescribeItem(request)!, pinnable: true, request)
                    .OfType<MenuItem>().Single(item => Equals(item.Header, "Item checkout"))
                    .Items.OfType<MenuItem>().Single(choice => Equals(choice.Header, "Find PR checkout automatically"))
                    .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                // The issue branch was chosen for the pull request, so finding its checkout automatically doesn't return to it.
                await Expect(() => commands.Contains((docs, "remote diff")));
                return true;
            }

            await Expect(() => commands.Contains((docs, "review")));
            var repositories = window.FindControl<ListBox>("RepositoryList")!;
            await Expect(() => repositories.Items.OfType<RepositoryEntry>().Any(entry => entry.Id == docsRepository.Id));
            var entry = repositories.Items.OfType<RepositoryEntry>().Single(entry => entry.Id == docsRepository.Id);
            window.BuildItemMenu(window.DescribeItem(entry)!, pinnable: false, entry)
                .OfType<MenuItem>().Single(item => Equals(item.Header, "Item checkout"))
                .Items.OfType<MenuItem>().Single(choice => Equals(ToolTip.GetTip(choice), shared))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Expect(() => commands.Contains((shared, "review")));
            // The reload starts before the repository lists again, and still fetches from the checkout's remote.
            await Expect(() => commands.Contains((shared, "fetch from 'origin'")));
        }
        finally
        {
            holdListing.TrySetResult("[]");
            window.Close();
        }

        return true;

        async Task<string> LogThen(string directory, string command, Task<string> result)
        {
            commands.Enqueue((directory, command));
            return await result;
        }

        // The cached listing scenario holds the listing open, so its waits can only watch for the state they expect.
        async Task Expect(Func<bool> done, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(done))] string condition = "")
        {
            if (!holdListing.Task.IsCompleted)
            {
                await WaitFor(done, window, condition: condition);
                return;
            }

            await IdleAsync(window);
            Assert.IsTrue(done(), condition);
        }

        Task<string> Log(string directory, string command, string result)
        {
            commands.Enqueue((directory, command));
            return Task.FromResult(result);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("navigation")]
    [DataRow("review key")]
    public Task ItemCheckoutNoticeDoesNotReplaceNewerForegroundStatus(string newerStatus) => s_session.Dispatch<bool>(async () =>
    {
        const string slug = "github.com/org/main";
        var gitOutput = OutputChannels.Shared.Get("Git");
        var gitOutputLineCount = gitOutput.Lines.Count;
        var root = Directory.CreateTempSubdirectory("checkout-status-authority-").FullName;
        var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
        var shared = Directory.CreateDirectory(Path.Combine(root, "shared")).FullName;
        File.WriteAllText(Path.Combine(primary, "visible.txt"), "visible");
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", primary, GitHubId: 101));
        (catalog, repository) = catalog.AddRepository(repository with { LocalPath = shared });
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 7)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        var window = new ReviewWindow(null, new MovingPullRequest { Checkout = primary }.Service(),
            new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window, new(primary, "origin", slug, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = slug, RepositoryIdentity = FixtureIdentity(slug) });
            await IdleAsync(window);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var beforeSave = window.CatalogEditsForTesting;
            var target = new PullRequest(7, "Other", "dev", false) { Repository = slug, RepositoryIdentity = FixtureIdentity(slug) };
            window.BuildItemMenu(window.DescribeItem(target)!, pinnable: true, target)
                .OfType<MenuItem>().Single(entry => Equals(entry.Header, "Item checkout"))
                .Items.OfType<MenuItem>().Single(choice => Equals(ToolTip.GetTip(choice), shared))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitFor(() => !ReferenceEquals(beforeSave, window.CatalogEditsForTesting), window);
            Assert.IsFalse(window.CatalogEditsForTesting.IsCompleted);

            var status = window.FindControl<TextBlock>("Status")!;
            string expected;
            if (newerStatus == "review key")
            {
                KeyInput.Send(window.FindControl<DocumentSurface>("Diff")!, "\\rt");
                expected = "Review files are read-only. Press \\rt to edit them again.";
            }
            else
            {
                await window.OpenCheckoutFileAsync(primary, "visible.txt");
                expected = Path.Combine(primary, "visible.txt");
            }

            Assert.AreEqual(expected, status.Text);
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await IdleAsync(window);
            using var saved = new WorkspaceCatalogStore(database);
            Assert.AreEqual(shared, saved.Load().Workspaces.Single().Items
                .Single(item => item.Kind == WorkspaceItemKind.PullRequest && item.Number == 7).Checkout);
            Assert.AreEqual(expected, status.Text);
            if (newerStatus == "navigation")
                Assert.IsTrue(gitOutput.Lines.Skip(gitOutputLineCount)
                    .Any(line => line.Contains("Couldn't verify the Git directory", StringComparison.Ordinal)));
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
    public Task RepositoryCheckoutSaveDoesNotClaimStatusAfterWorkspaceNavigation() => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("checkout-workspace-status-").FullName;
        var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
        var shared = Directory.CreateDirectory(Path.Combine(root, "shared")).FullName;
        File.WriteAllText(Path.Combine(primary, "visible.txt"), "visible");
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(
            Guid.NewGuid(), "github.com", "org", "main", primary, GitHubId: 101) { OtherCheckouts = [shared] });
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(repository.Id)]);
        var other = new WorkspaceRecord(Guid.NewGuid(), "Other", []);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace).AddWorkspace(other));
        }

        var window = new ReviewWindow(null, new MovingPullRequest { Checkout = primary }.Service(),
            new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var repositories = window.FindControl<ListBox>("RepositoryList")!;
            var entry = repositories.Items.OfType<RepositoryEntry>().Single();
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var beforeSave = window.CatalogEditsForTesting;
            window.BuildItemMenu(window.DescribeItem(entry)!, pinnable: false, entry)
                .OfType<MenuItem>().Single(item => Equals(item.Header, "Item checkout"))
                .Items.OfType<MenuItem>().Single(choice => Equals(ToolTip.GetTip(choice), shared))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitFor(() => !ReferenceEquals(beforeSave, window.CatalogEditsForTesting), window);
            Assert.IsFalse(window.CatalogEditsForTesting.IsCompleted);

            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            rail.SelectedItem = rail.Items.OfType<WorkspaceEntry>().Single(item => item.Id == other.Id);
            await WaitFor(() => title.Text == "Other", window);
            rail.SelectedItem = rail.Items.OfType<WorkspaceEntry>().Single(item => item.Id == workspace.Id);
            await WaitFor(() => title.Text == "Main", window);
            var status = window.FindControl<TextBlock>("Status")!;
            await WaitFor(() => status.Text == "0 open pull requests · 0 open issues", window);
            var navigationStatus = Path.Combine(primary, "visible.txt");
            await window.OpenCheckoutFileAsync(primary, "visible.txt");
            await WaitFor(() => status.Text == navigationStatus, window);

            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await IdleAsync(window);

            using var saved = new WorkspaceCatalogStore(database);
            Assert.AreEqual(shared, saved.Load().Workspaces.Single(item => item.Id == workspace.Id)
                .Items.Single(item => item.Kind == WorkspaceItemKind.Repository).Checkout);
            Assert.AreEqual(workspace.Id, ((WorkspaceEntry)rail.SelectedItem!).Id);
            Assert.AreEqual(shared, ((WorkspaceEntry)rail.SelectedItem!).Directory);
            Assert.AreEqual("Main", title.Text);
            Assert.AreEqual(navigationStatus, status.Text,
                "The older checkout save must not replace status from navigation after switching workspaces.");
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
    public Task QueuedItemCheckoutDoesNotReplaceNewerNavigationStatus() => s_session.Dispatch<bool>(async () =>
    {
        const string slug = "github.com/org/main";
        var root = Directory.CreateTempSubdirectory("queued-checkout-status-").FullName;
        var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
        var shared = Directory.CreateDirectory(Path.Combine(root, "shared")).FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "old-name", primary, GitHubId: 101) { OtherCheckouts = [shared] });
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 42)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        var quietWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQuiet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new ReviewWindow(null, new MovingPullRequest { Checkout = primary }.Service(),
            new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time)
        {
            BeforeRepositoryIdentitySave = async () =>
            {
                quietWaiting.TrySetResult();
                await releaseQuiet.Task.WaitAsync(TestContext.CancellationToken);
            },
        };
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await WaitForSignal(quietWaiting.Task);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var beforeQuiet = window.CatalogEditsForTesting;
            releaseQuiet.SetResult();
            await WaitFor(() => !ReferenceEquals(beforeQuiet, window.CatalogEditsForTesting), window);
            var quietSave = window.CatalogEditsForTesting;
            Assert.IsFalse(quietSave.IsCompleted);
            var target = new PullRequest(42, "Iterate", "author", false) { Repository = slug, RepositoryIdentity = FixtureIdentity(slug) };
            window.BuildItemMenu(window.DescribeItem(target)!, pinnable: true, target)
                .OfType<MenuItem>().Single(entry => Equals(entry.Header, "Item checkout"))
                .Items.OfType<MenuItem>().Single(choice => Equals(ToolTip.GetTip(choice), shared))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitFor(() => !ReferenceEquals(quietSave, window.CatalogEditsForTesting), window);
            Assert.IsFalse(window.CatalogEditsForTesting.IsCompleted);

            await window.OpenCheckoutFileAsync(primary, "missing.txt");
            var status = window.FindControl<TextBlock>("Status")!;
            StringAssert.Contains(status.Text, "Couldn't open missing.txt");
            var goToFailure = status.Text;

            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await IdleAsync(window);

            using var saved = new WorkspaceCatalogStore(database);
            Assert.AreEqual(shared, saved.Load().Workspaces.Single().Items
                .Single(item => item.Kind == WorkspaceItemKind.PullRequest && item.Number == 42).Checkout);
            Assert.AreEqual(goToFailure, status.Text,
                "An item-checkout change queued before navigation must not publish its status after waiting for a quiet save.");
        }
        finally
        {
            releaseQuiet.TrySetResult();
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
            blocker.Dispose();
            Directory.Delete(root, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("checkout")]
    [DataRow("pin")]
    public Task QueuedItemChangeReloadKeepsNewerReadOnlyStatus(string change) => s_session.Dispatch<bool>(async () =>
    {
        const string slug = "github.com/org/main";
        const string notice = "Review files are read-only. Press \\rt to edit them again.";
        var root = Directory.CreateTempSubdirectory("queued-item-reload-status-").FullName;
        var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
        var shared = Directory.CreateDirectory(Path.Combine(root, "shared")).FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "old-name", primary, GitHubId: 101) { OtherCheckouts = [shared] });
        var item = WorkspaceItem.ForPullRequest(repository.Id, 42) with { Checkout = change == "pin" ? shared : null };
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(repository.Id), item]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        var quietWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQuiet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reloadWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = primary, HasIssue = true };
        var inner = review.Service();
        var holdReload = false;
        var service = FixtureService((directory, program, args, token) =>
            Volatile.Read(ref holdReload) && program == "gh" && args is ["pr", "view", "42", .., "--json", var fields]
                && fields.StartsWith("id,baseRefOid,", StringComparison.Ordinal)
                ? HoldReloadAsync(directory, program, args, token)
                : inner.Run(directory, program, args, token));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time)
        {
            Width = 1200,
            Height = 800,
            BeforeRepositoryIdentitySave = async () =>
            {
                quietWaiting.TrySetResult();
                await releaseQuiet.Task.WaitAsync(TestContext.CancellationToken);
            },
        };
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await WaitForSignal(quietWaiting.Task);
            await WaitForSignal(window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = slug, RepositoryIdentity = FixtureIdentity(slug) }));
            var request = new PullRequest(42, "Iterate", "author", false) { Repository = slug, RepositoryIdentity = FixtureIdentity(slug) };
            await WaitForSignal(OpenFixturePullRequestAsync(window, new(primary, "origin", slug, [], []), request));
            await WaitFor(() => App()?.Blocks.Any(block => block.Lines.Any(line => line.Right == "3")) == true, window);
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));

            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var beforeQuiet = window.CatalogEditsForTesting;
            releaseQuiet.SetResult();
            await WaitFor(() => !ReferenceEquals(beforeQuiet, window.CatalogEditsForTesting), window);
            var quietSave = window.CatalogEditsForTesting;
            Assert.IsFalse(quietSave.IsCompleted);
            var target = new ReviewWindow.ItemTarget(WorkspaceItem.ForPullRequest(repository.Id, 42),
                repository.Id, "pull request #42", "Iterate", ReviewWindow.LoadOrigin.Ordinary);
            Task itemChange = change == "checkout"
                ? window.ChangeItemCheckoutAsync(workspace.Id, item.Id, shared)
                : window.SetWorkspaceItemAsync(workspace.Id, target, include: false, pin: true,
                    cancellationToken: TestContext.CancellationToken);
            await WaitFor(() => !ReferenceEquals(quietSave, window.CatalogEditsForTesting), window);
            Assert.IsFalse(window.CatalogEditsForTesting.IsCompleted);
            Assert.IsFalse(itemChange.IsCompleted);
            review.Head = '4';
            Volatile.Write(ref holdReload, true);
            KeyInput.Send(window.FindControl<DocumentSurface>("Diff")!, "\\rt");
            var status = window.FindControl<TextBlock>("Status")!;
            Assert.AreEqual(notice, status.Text);

            blocker.ExecuteForTesting("COMMIT");
            transaction = false;

            await WaitForSignal(reloadWaiting.Task);
            Assert.AreEqual(notice, status.Text, "The queued change's blocked reload must not replace the newer notice.");
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            StringAssert.Contains(status.Text, "Issue #7", "The already-loaded issue pane should publish its own status.");
            var issueStatus = status.Text;
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            Assert.AreEqual(issueStatus, status.Text, "Restoring the document pane must not revive a stale notice.");
            releaseReload.TrySetResult();
            await WaitForSignal(itemChange);
            await IdleAsync(window).WaitAsync(TestContext.CancellationToken);
            Assert.AreEqual(issueStatus, status.Text, "The old PR reload must not regain status authority after pane restore.");
            Assert.IsTrue(App()?.Blocks.Any(block => block.Lines.Any(line => line.Right == "4")) == true,
                "The reloaded pull request's new diff must be applied.");
            using var saved = new WorkspaceCatalogStore(database);
            var items = saved.Load().Workspaces.Single().Items;
            if (change == "checkout")
                Assert.AreEqual(shared, items.Single(entry => entry.Id == item.Id).Checkout);
            else
                Assert.IsFalse(items.Any(entry => entry.Id == item.Id));
        }
        finally
        {
            releaseQuiet.TrySetResult();
            releaseReload.TrySetResult();
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
            blocker.Dispose();
            Directory.Delete(root, recursive: true);
        }
        return true;

        ReviewBrowserItem? App() => window.FindControl<ListBox>("ReviewFiles")!.Items
            .OfType<ReviewBrowserItem>().SingleOrDefault(entry => entry.Path == "app.txt");

        async Task<string> HoldReloadAsync(string directory, string program, IReadOnlyList<string> args, CancellationToken token)
        {
            reloadWaiting.TrySetResult();
            await releaseReload.Task.WaitAsync(TestContext.CancellationToken);
            return await inner.Run(directory, program, args, token);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("checkout", false)]
    [DataRow("checkout", true)]
    [DataRow("pin", false)]
    [DataRow("pin", true)]
    public Task PaneRoundTripDuringQueuedItemReloadPublishesCompletion(string change, bool fail) =>
        s_session.Dispatch<bool>(async () =>
    {
        const string slug = "github.com/org/main";
        var root = Directory.CreateTempSubdirectory("pane-item-reload-status-").FullName;
        var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
        var shared = Directory.CreateDirectory(Path.Combine(root, "shared")).FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "old-name", primary, GitHubId: 101) { OtherCheckouts = [shared] });
        var item = WorkspaceItem.ForPullRequest(repository.Id, 42) with { Checkout = change == "pin" ? shared : null };
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(repository.Id), item]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        var quietWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQuiet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reloadWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = primary, HasIssue = true };
        var inner = review.Service();
        var holdReload = false;
        var service = FixtureService((directory, program, args, token) =>
            Volatile.Read(ref holdReload) && program == "gh" && args is ["pr", "view", "42", .., "--json", var fields]
                && fields.StartsWith("id,baseRefOid,", StringComparison.Ordinal)
                ? HoldReloadAsync(directory, program, args, token)
                : inner.Run(directory, program, args, token));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time)
        {
            Width = 1200,
            Height = 800,
            BeforeRepositoryIdentitySave = async () =>
            {
                quietWaiting.TrySetResult();
                await releaseQuiet.Task.WaitAsync(TestContext.CancellationToken);
            },
        };
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await WaitForSignal(quietWaiting.Task);
            var request = new PullRequest(42, "Iterate", "author", false) { Repository = slug, RepositoryIdentity = FixtureIdentity(slug) };
            await WaitForSignal(OpenFixturePullRequestAsync(window, new(primary, "origin", slug, [], []), request));
            await WaitFor(() => App()?.Blocks.Any(block => block.Lines.Any(line => line.Right == "3")) == true, window);
            await WaitForSignal(window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = slug, RepositoryIdentity = FixtureIdentity(slug) }));
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));

            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var beforeQuiet = window.CatalogEditsForTesting;
            releaseQuiet.SetResult();
            await WaitFor(() => !ReferenceEquals(beforeQuiet, window.CatalogEditsForTesting), window);
            var quietSave = window.CatalogEditsForTesting;
            Assert.IsFalse(quietSave.IsCompleted);
            var target = new ReviewWindow.ItemTarget(WorkspaceItem.ForPullRequest(repository.Id, 42),
                repository.Id, "pull request #42", "Iterate", ReviewWindow.LoadOrigin.Ordinary);
            Task itemChange = change == "checkout"
                ? window.ChangeItemCheckoutAsync(workspace.Id, item.Id, shared)
                : window.SetWorkspaceItemAsync(workspace.Id, target, include: false, pin: true,
                    cancellationToken: TestContext.CancellationToken);
            await WaitFor(() => !ReferenceEquals(quietSave, window.CatalogEditsForTesting), window);
            Assert.IsFalse(window.CatalogEditsForTesting.IsCompleted);
            Assert.IsFalse(itemChange.IsCompleted);
            review.Head = '4';
            Volatile.Write(ref holdReload, true);
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;

            await WaitForSignal(reloadWaiting.Task);
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            releaseReload.TrySetResult();
            await WaitForSignal(itemChange);
            await IdleAsync(window).WaitAsync(TestContext.CancellationToken);

            var status = window.FindControl<TextBlock>("Status")!;
            if (fail)
                Assert.AreEqual("Review unavailable", status.Text);
            else
            {
                StringAssert.StartsWith(status.Text, "GitHub patch");
                Assert.IsFalse(status.Text.StartsWith("Loading pull request #42", StringComparison.Ordinal));
                Assert.IsTrue(App()?.Blocks.Any(block => block.Lines.Any(line => line.Right == "4")) == true,
                    "The successful queued reload must apply the updated diff.");
            }

            using var saved = new WorkspaceCatalogStore(database);
            var items = saved.Load().Workspaces.Single().Items;
            if (change == "checkout")
                Assert.AreEqual(shared, items.Single(entry => entry.Id == item.Id).Checkout);
            else
                Assert.IsFalse(items.Any(entry => entry.Id == item.Id));
        }
        finally
        {
            releaseQuiet.TrySetResult();
            releaseReload.TrySetResult();
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
            blocker.Dispose();
            Directory.Delete(root, recursive: true);
        }
        return true;

        ReviewBrowserItem? App() => window.FindControl<ListBox>("ReviewFiles")!.Items
            .OfType<ReviewBrowserItem>().SingleOrDefault(entry => entry.Path == "app.txt");

        async Task<string> HoldReloadAsync(string directory, string program, IReadOnlyList<string> args, CancellationToken token)
        {
            reloadWaiting.TrySetResult();
            await releaseReload.Task.WaitAsync(TestContext.CancellationToken);
            if (fail)
                throw new CommandException("Review unavailable");
            return await inner.Run(directory, program, args, token);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("checkout", false)]
    [DataRow("checkout", true)]
    [DataRow("pin", false)]
    [DataRow("pin", true)]
    public Task StaleIssueCheckoutReloadDoesNotRegainAuthorityOnPaneReturn(string change, bool fail) => s_session.Dispatch<bool>(async () =>
    {
        const string slug = "github.com/org/main";
        var root = Directory.CreateTempSubdirectory("stale-issue-reload-").FullName;
        var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
        var shared = Directory.CreateDirectory(Path.Combine(root, "shared")).FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "old-name", primary, GitHubId: 101) { OtherCheckouts = [shared] });
        var item = WorkspaceItem.ForIssue(repository.Id, 7) with { Checkout = change == "pin" ? shared : null };
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(repository.Id), item]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        var quietWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQuiet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reloadWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = primary, HasIssue = true };
        var inner = review.Service();
        var holdReload = false;
        var service = FixtureService((directory, program, args, token) =>
            program == "gh" && args is ["issue", "view", "7", ..]
                ? Volatile.Read(ref holdReload) ? LoadIssue() : Task.FromResult(IssueJson("Original"))
                : inner.Run(directory, program, args, token));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time)
        {
            Width = 1200,
            Height = 800,
            BeforeRepositoryIdentitySave = async () =>
            {
                quietWaiting.TrySetResult();
                await releaseQuiet.Task.WaitAsync(TestContext.CancellationToken);
            },
        };
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await WaitForSignal(quietWaiting.Task);
            await WaitForSignal(window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = slug, RepositoryIdentity = FixtureIdentity(slug) }));
            await WaitForSignal(OpenFixturePullRequestAsync(window, new(primary, "origin", slug, [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = slug, RepositoryIdentity = FixtureIdentity(slug) }));
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var beforeQuiet = window.CatalogEditsForTesting;
            releaseQuiet.SetResult();
            await WaitFor(() => !ReferenceEquals(beforeQuiet, window.CatalogEditsForTesting), window);
            var quietSave = window.CatalogEditsForTesting;
            Assert.IsFalse(quietSave.IsCompleted);
            var target = new ReviewWindow.ItemTarget(WorkspaceItem.ForIssue(repository.Id, 7),
                repository.Id, "issue #7", "Issue", ReviewWindow.LoadOrigin.Ordinary);
            Task itemChange = change == "checkout"
                ? window.ChangeItemCheckoutAsync(workspace.Id, item.Id, shared)
                : window.SetWorkspaceItemAsync(workspace.Id, target, include: false, pin: true,
                    cancellationToken: TestContext.CancellationToken);
            await WaitFor(() => !ReferenceEquals(quietSave, window.CatalogEditsForTesting), window);
            Assert.IsFalse(window.CatalogEditsForTesting.IsCompleted);
            Assert.IsFalse(itemChange.IsCompleted);
            Volatile.Write(ref holdReload, true);
            KeyInput.Send(window.FindControl<DocumentSurface>("Diff")!, "\\rt");
            var status = window.FindControl<TextBlock>("Status")!;
            Assert.AreEqual("Review files are read-only. Press \\rt to edit them again.", status.Text);
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(reloadWaiting.Task);
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            var paneStatus = status.Text;
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            Assert.AreEqual(paneStatus, status.Text);
            releaseReload.TrySetResult();
            await WaitForSignal(itemChange);
            await IdleAsync(window);
            Assert.AreEqual(paneStatus, status.Text, "A stale background reload must not regain status authority.");
            if (!fail)
                Assert.AreEqual("#7 Reloaded", window.FindControl<TextBlock>("IssueTitle")!.Text);
            using var saved = new WorkspaceCatalogStore(database);
            var items = saved.Load().Workspaces.Single().Items;
            if (change == "checkout")
                Assert.AreEqual(shared, items.Single(entry => entry.Id == item.Id).Checkout);
            else
                Assert.IsFalse(items.Any(entry => entry.Id == item.Id));
        }
        finally
        {
            releaseQuiet.TrySetResult();
            releaseReload.TrySetResult();
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
            blocker.Dispose();
            Directory.Delete(root, recursive: true);
        }
        return true;

        async Task<string> LoadIssue()
        {
            reloadWaiting.TrySetResult();
            await releaseReload.Task.WaitAsync(TestContext.CancellationToken);
            if (fail)
                throw new CommandException("Issue reload unavailable");
            return IssueJson("Reloaded");
        }

        static string IssueJson(string title) =>
            $$$"""{"number":7,"title":"{{{title}}}","body":"Text","state":"OPEN","author":{"login":"dev"}}""";
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task HeldPullRequestReloadDoesNotOverwriteForegroundIssueStatus() => s_session.Dispatch<bool>(async () =>
    {
        const string slug = "github.com/org/main";
        var root = Directory.CreateTempSubdirectory("foreground-issue-item-reload-").FullName;
        var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
        var shared = Directory.CreateDirectory(Path.Combine(root, "shared")).FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "old-name", primary, GitHubId: 101) { OtherCheckouts = [shared] });
        var item = WorkspaceItem.ForPullRequest(repository.Id, 42);
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(repository.Id), item]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        var quietWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQuiet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reloadWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new MovingPullRequest { Checkout = primary, HasIssue = true };
        var inner = review.Service();
        var holdReload = false;
        var service = FixtureService((directory, program, args, token) =>
            Volatile.Read(ref holdReload) && program == "gh" && args is ["pr", "view", "42", .., "--json", var fields]
                && fields.StartsWith("id,baseRefOid,", StringComparison.Ordinal)
                ? HoldReloadAsync(directory, program, args, token)
                : inner.Run(directory, program, args, token));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time)
        {
            Width = 1200,
            Height = 800,
            BeforeRepositoryIdentitySave = async () =>
            {
                quietWaiting.TrySetResult();
                await releaseQuiet.Task.WaitAsync(TestContext.CancellationToken);
            },
        };
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await WaitForSignal(quietWaiting.Task);
            var request = new PullRequest(42, "Iterate", "author", false) { Repository = slug, RepositoryIdentity = FixtureIdentity(slug) };
            await WaitForSignal(OpenFixturePullRequestAsync(window, new(primary, "origin", slug, [], []), request));
            await WaitFor(() => App()?.Blocks.Any(block => block.Lines.Any(line => line.Right == "3")) == true, window);

            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var beforeQuiet = window.CatalogEditsForTesting;
            releaseQuiet.SetResult();
            await WaitFor(() => !ReferenceEquals(beforeQuiet, window.CatalogEditsForTesting), window);
            var quietSave = window.CatalogEditsForTesting;
            Assert.IsFalse(quietSave.IsCompleted);
            var itemChange = window.ChangeItemCheckoutAsync(workspace.Id, item.Id, shared);
            await WaitFor(() => !ReferenceEquals(quietSave, window.CatalogEditsForTesting), window);
            Assert.IsFalse(window.CatalogEditsForTesting.IsCompleted);
            Assert.IsFalse(itemChange.IsCompleted);
            review.Head = '4';
            Volatile.Write(ref holdReload, true);
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(reloadWaiting.Task);

            var openingIssue = window.OpenIssueAsync(new Issue(7, "Issue", "dev", []) { Repository = slug, RepositoryIdentity = FixtureIdentity(slug) });
            await WaitForSignal(openingIssue);
            var status = window.FindControl<TextBlock>("Status")!;
            StringAssert.Contains(status.Text, "Issue #7");
            var issueStatus = status.Text;

            releaseReload.TrySetResult();
            await WaitForSignal(itemChange);
            await IdleAsync(window).WaitAsync(TestContext.CancellationToken);
            Assert.AreEqual(issueStatus, status.Text,
                "The old PR reload must not replace the status from the foreground issue navigation.");

            using var saved = new WorkspaceCatalogStore(database);
            Assert.AreEqual(shared, saved.Load().Workspaces.Single().Items
                .Single(entry => entry.Id == item.Id).Checkout);
        }
        finally
        {
            releaseQuiet.TrySetResult();
            releaseReload.TrySetResult();
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
            blocker.Dispose();
            Directory.Delete(root, recursive: true);
        }
        return true;

        ReviewBrowserItem? App() => window.FindControl<ListBox>("ReviewFiles")!.Items
            .OfType<ReviewBrowserItem>().SingleOrDefault(entry => entry.Path == "app.txt");

        async Task<string> HoldReloadAsync(string directory, string program, IReadOnlyList<string> args, CancellationToken token)
        {
            reloadWaiting.TrySetResult();
            await releaseReload.Task.WaitAsync(TestContext.CancellationToken);
            return await inner.Run(directory, program, args, token);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("checkout", false)]
    [DataRow("checkout", true)]
    [DataRow("pin", false)]
    [DataRow("pin", true)]
    public Task QueuedItemChangeDoesNotInvalidateNewerWorkspaceListing(string change, bool listingFinishesFirst) =>
        s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/main";
        var root = Directory.CreateTempSubdirectory("queued-item-listing-").FullName;
        var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
        var shared = Directory.CreateDirectory(Path.Combine(root, "shared")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, record) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "old-name", primary, GitHubId: 101)
            { OtherCheckouts = [shared] });
        (catalog, var otherRecord) = catalog.AddRepository(new(Guid.NewGuid(), "github.com", "org", "other", other, GitHubId: 111));
        var primaryWorkspace = new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(record.Id), WorkspaceItem.ForPullRequest(record.Id, 42)]);
        var otherWorkspace = new WorkspaceRecord(Guid.NewGuid(), "Other", [WorkspaceItem.ForRepository(otherRecord.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(primaryWorkspace).AddWorkspace(otherWorkspace));
        }

        var quietWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQuiet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listingWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseListing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = FixtureService((directory, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(directory),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult(directory == other
                ? "https://github.com/org/other.git\n" : "https://github.com/org/main.git\n"),
            ("gh", ["pr", "list", ..]) when directory == other => ListOtherPullRequestsAsync(),
            ("gh", ["pr", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["pr", "view", "43", .., "closingIssuesReferences"]) => Task.FromResult("""{"closingIssuesReferences":[]}"""),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time)
        {
            BeforeRepositoryIdentitySave = async () =>
            {
                quietWaiting.TrySetResult();
                await releaseQuiet.Task.WaitAsync(TestContext.CancellationToken);
            },
        };
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await WaitForSignal(quietWaiting.Task);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var beforeQuiet = window.CatalogEditsForTesting;
            releaseQuiet.SetResult();
            await WaitFor(() => !ReferenceEquals(beforeQuiet, window.CatalogEditsForTesting), window);
            var quietSave = window.CatalogEditsForTesting;
            Assert.IsFalse(quietSave.IsCompleted);
            Task? itemChange = null;
            if (change == "pin")
            {
                var target = window.DescribeItem(new PullRequest(43, "Queued", "dev", false)
                    { Repository = repository, RepositoryIdentity = FixtureIdentity(repository) })!;
                itemChange = window.SetWorkspaceItemAsync(primaryWorkspace.Id, target, include: true, pin: true);
            }
            else
            {
                itemChange = window.ChangeItemCheckoutAsync(primaryWorkspace.Id,
                    primaryWorkspace.Items.Single(item => item.Kind == WorkspaceItemKind.PullRequest).Id, shared);
            }

            await WaitFor(() => !ReferenceEquals(quietSave, window.CatalogEditsForTesting), window);
            var itemSave = window.CatalogEditsForTesting;
            Assert.IsFalse(itemSave.IsCompleted);
            Assert.IsFalse(itemChange.IsCompleted);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            rail.SelectedItem = rail.Items.OfType<WorkspaceEntry>().Single(item => item.Id == otherWorkspace.Id);
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            await WaitFor(() => title.Text == "Other", window);
            await WaitForSignal(listingWaiting.Task);
            var listing = window.PrimaryListingTask!;
            var status = window.FindControl<TextBlock>("Status")!;
            await WaitFor(() => status.Text == "Loading pull requests and issues...", window);

            if (listingFinishesFirst)
            {
                releaseListing.SetResult();
                await WaitForSignal(listing);
                Assert.AreEqual("0 open pull requests · 0 open issues", status.Text);
                Assert.IsFalse(itemSave.IsCompleted);
                blocker.ExecuteForTesting("COMMIT");
                transaction = false;
                await WaitForSignal(itemChange);
            }
            else
            {
                blocker.ExecuteForTesting("COMMIT");
                transaction = false;
                await WaitForSignal(itemChange);
                Assert.AreEqual("Loading pull requests and issues...", status.Text,
                    "The queued item change must leave the newer workspace's in-flight listing authoritative.");
                releaseListing.SetResult();
                await WaitForSignal(listing);
            }

            await IdleAsync(window);
            Assert.AreEqual("Other", title.Text);
            Assert.AreEqual("0 open pull requests · 0 open issues", status.Text);
            using var saved = new WorkspaceCatalogStore(database);
            var savedWorkspace = saved.Load().Workspaces.Single(workspace => workspace.Id == primaryWorkspace.Id);
            if (change == "pin")
            {
                Assert.IsTrue(savedWorkspace.Items.Any(item =>
                    item.Kind == WorkspaceItemKind.PullRequest && item.Number == 43));
            }
            else
            {
                Assert.AreEqual(shared, savedWorkspace.Items.Single(item =>
                    item.Kind == WorkspaceItemKind.PullRequest && item.Number == 42).Checkout);
            }
        }
        finally
        {
            releaseQuiet.TrySetResult();
            releaseListing.TrySetResult();
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
            blocker.Dispose();
            Directory.Delete(root, recursive: true);
        }

        return true;

        async Task<string> ListOtherPullRequestsAsync()
        {
            listingWaiting.TrySetResult();
            await releaseListing.Task.WaitAsync(TestContext.CancellationToken);
            return "[]";
        }

    }, TestContext.CancellationToken);
}
