using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AgentReview.Core;
using AgentReview.Desktop.Palette;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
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
    public Task PrWorktreeDiscoveryAndPickerAssignments(string scenario) => s_session.Dispatch<bool>(async () =>
    {
        const string slug = "github.com/org/main";
        var addsOpenPr = scenario.StartsWith("add open PR", StringComparison.Ordinal);
        var changesCheckout = scenario.StartsWith("change open PR", StringComparison.Ordinal);
        var behindChat = scenario.Contains("behind a chat", StringComparison.Ordinal);
        var behindIssue = scenario.Contains("behind an issue", StringComparison.Ordinal);
        var root = Directory.CreateTempSubdirectory("item-worktrees-").FullName;
        var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
        var remembered = Directory.CreateDirectory(Path.Combine(root, "remembered")).FullName;
        var path = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", primary));
        if (addsOpenPr || changesCheckout)
            (catalog, repository) = catalog.AddRepository(repository with { LocalPath = remembered });
        var item = scenario == "start existing issue branch" ? WorkspaceItem.ForIssue(repository.Id, 7)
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
            seed.Save(catalog.AddWorkspace(workspace));
        }

        using (var state = new ReviewStateStore(Path.ChangeExtension(path, ".review-state.db")))
            state.SetCheckout(slug, 42, remembered);

        var @base = new string('a', 40);
        var head = new string('b', 40);
        var diffDirectory = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var issueDirectory = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewLoads = 0;
        var diffLoads = 0;
        var failListing = 0;
        TaskCompletionSource? holdReviews = null;
        var service = new ReviewService((directory, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(directory),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/main.git\n"),
            ("git", ["fetch", ..]) => Task.FromResult(""),
            ("git", ["worktree", "add", "--detach", "--", var destination, "refs/agent-review/pull/42"])
                when destination == created && item.Kind == WorkspaceItemKind.PullRequest =>
                Task.FromResult(Directory.CreateDirectory(destination).FullName),
            ("git", ["worktree", "add", "-b", "issue-7", "--", var destination, "HEAD"])
                when destination == created && item.Kind == WorkspaceItemKind.Issue =>
                Task.FromResult(Directory.CreateDirectory(destination).FullName),
            ("git", ["worktree", "list", "--porcelain", "-z"]) => Task.FromResult(
                $"worktree {primary}\0HEAD {@base}\0\0worktree {remembered}\0HEAD {head}\0\0"
                + (Directory.Exists(created) ? $"worktree {created}\0HEAD {head}\0\0" : "")),
            ("git", ["merge-base", ..]) => Task.FromResult(@base),
            ("git", ["cat-file", "-e", ..]) or ("git", ["status", ..]) or ("git", ["ls-tree", ..]) => Task.FromResult(""),
            ("git", ["diff", ..]) => CountDiff(directory),
            ("gh", ["pr", "list", ..]) when Volatile.Read(ref failListing) != 0 =>
                Task.FromException<string>(new CommandException("GitHub is unavailable.")),
            ("gh", ["pr", "list", ..]) => Task.FromResult("""[{"number":42,"title":"Fix rendering"}]"""),
            ("gh", ["issue", "list", ..]) => Task.FromResult("""[{"number":7,"title":"Rendering bug"}]"""),
            ("gh", ["pr", "view", "42", .., "--json", "closingIssuesReferences"]) =>
                Task.FromResult("""{"closingIssuesReferences":[]}"""),
            ("gh", ["pr", "view", "42", .., "--json", var fields]) when fields.StartsWith("id,baseRefOid,", StringComparison.Ordinal) =>
                CountReviewLoad($$"""{"baseRefOid":"{{@base}}","headRefOid":"{{head}}","state":"OPEN","body":""}"""),
            ("gh", ["pr", "view", "42", ..]) => Task.FromResult("""{"number":42,"title":"Fix rendering"}"""),
            ("gh", ["issue", "view", "7", .., "--json", var fields]) when fields.StartsWith("id,", StringComparison.Ordinal) =>
                Record(issueDirectory, directory, """{"number":7,"title":"Rendering bug","body":"Broken.","state":"OPEN"}"""),
            ("gh", ["issue", "view", "7", ..]) => Task.FromResult("""{"number":7,"title":"Rendering bug"}"""),
            ("gh", ["pr", "diff", ..]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(path),
            sessions: new SessionCatalog(sessionState, _ => false))
        {
            PickWorkspaceItemFolder = (_, _) => Task.FromResult<string?>(root),
        };
        window.Show();
        try
        {
            var status = window.FindControl<TextBlock>("Status")!;
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            await WaitFor(() => status.Text?.Contains("1 open pull requests", StringComparison.Ordinal) == true);
            object row = item.Kind == WorkspaceItemKind.PullRequest
                ? new PullRequest(42, "Fix rendering", "dev", false) { Repository = slug }
                : new Issue(7, "Rendering bug", "dev", []) { Repository = slug };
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

            if (addsOpenPr)
            {
                await window.OpenPullRequestAsync(new(primary, "origin", slug, [], []), (PullRequest)row);
            }
            else
            {
                await WaitFor(() => tabs.Items.Cast<object>().Any(entry => entry.GetType() == row.GetType()));
                tabs.SelectedItem = tabs.Items.Cast<object>().Single(entry => entry.GetType() == row.GetType());
                KeyInput.Send(tabs, "<CR>");
            }

            var opened = item.Kind == WorkspaceItemKind.PullRequest ? diffDirectory : issueDirectory;
            Assert.AreEqual(usesCreated ? created : remembered,
                await opened.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
            await WaitFor(() => status.Text?.Contains(
                item.Kind == WorkspaceItemKind.PullRequest ? "Local checkout" : "Issue #7", StringComparison.Ordinal) == true);
            Assert.IsFalse(status.Text?.Contains("no longer registered", StringComparison.Ordinal) == true);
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
                await WaitFor(() => window.FindControl<TextBlock>("ChatTitle")!.Text == "Chat / Side chat");
                var loads = Volatile.Read(ref reviewLoads);
                var diffs = Volatile.Read(ref diffLoads);
                var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref holdReviews, hold);
                var pr = tabs.Items.OfType<PullRequest>().Single();
                window.BuildItemMenu(window.DescribeItem(pr)!, pinnable: true, pr)
                    .OfType<MenuItem>().Single(entry => Equals(entry.Header, "Item checkout"))
                    .Items.OfType<MenuItem>().Single(choice => Equals(ToolTip.GetTip(choice), remembered))
                    .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await WaitFor(() => Volatile.Read(ref reviewLoads) > loads);
                await WaitFor(() => status.Text?.StartsWith("Item checkout:", StringComparison.Ordinal) == true);
                hold.SetResult();
                await WaitFor(() => Volatile.Read(ref diffLoads) > diffs);
                StringAssert.StartsWith(status.Text, "Item checkout:", "A reload behind the chat leaves its status to the change's message.");
            }
            else if (addsOpenPr)
            {
                var refresh = window.GetVisualDescendants().OfType<Button>()
                    .Single(button => Equals(ToolTip.GetTip(button), "Refresh workspace items"));
                const string refreshError = "Couldn't refresh pull requests: GitHub is unavailable.";
                async Task FailRefreshAsync()
                {
                    Volatile.Write(ref failListing, 1);
                    status.Text = "";
                    refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitFor(() => status.Text?.Contains(refreshError, StringComparison.Ordinal) == true);
                    Volatile.Write(ref failListing, 0);
                }

                if (behindChat)
                {
                    tabs.SelectedItem = tabs.Items.OfType<CopilotSession>().Single();
                    KeyInput.Send(tabs, "<CR>");
                    await WaitFor(() => window.FindControl<TextBlock>("ChatTitle")!.Text == "Chat / Side chat");
                }

                if (behindIssue)
                {
                    tabs.SelectedItem = tabs.Items.OfType<Issue>().Single();
                    KeyInput.Send(tabs, "<CR>");
                    await WaitFor(() => status.Text?.Contains("Issue #7", StringComparison.Ordinal) == true);
                }

                if (scenario.Contains("refresh error", StringComparison.Ordinal))
                    await FailRefreshAsync();

                var loads = Volatile.Read(ref reviewLoads);
                var diffs = Volatile.Read(ref diffLoads);
                var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref holdReviews, hold);
                StringAssert.StartsWith(await PickAsync(), "Added", "The reload's progress must not replace the change's message.");
                await WaitFor(() => Volatile.Read(ref reviewLoads) > loads);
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
                    await window.OpenPullRequestAsync(new(primary, "origin", slug, [], []), (PullRequest)row);
                }

                hold.SetResult();
                await WaitFor(() => Volatile.Read(ref diffLoads) > diffs);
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
                await WaitFor(() => window.WorkspaceItemPicker is { IsVisible: true });
                var picker = window.WorkspaceItemPicker!;
                picker.FindControl<ListBox>("PickerKind")!.SelectedItem = item.Kind == WorkspaceItemKind.PullRequest
                    ? "Pull requests" : "Issues";
                var pickItems = picker.FindControl<ListBox>("PickerItems")!;
                await WaitFor(() => pickItems.ItemCount == 1);
                var add = picker.FindControl<Button>("PickerAdd")!;
                var worktree = picker.FindControl<Button>("PickerWorktree")!;
                var action = usesCreated ? worktree : add;
                Assert.AreEqual(!usesCreated, add.IsEnabled);
                Assert.IsTrue(action.IsEnabled);
                action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitFor(() => picker.FindControl<Button>("PickerDone")!.IsEnabled && !add.IsEnabled);
                var hint = picker.FindControl<TextBlock>("PickerHint")!.Text;
                picker.Close();
                await WaitFor(() => window.WorkspaceItemPicker is null);
                return hint;
            }
        }
        finally
        {
            window.WorkspaceItemPicker?.Close();
            window.Close();
        }
        return true;

        static Task<string> Record(TaskCompletionSource<string> signal, string directory, string result)
        {
            signal.TrySetResult(directory);
            return Task.FromResult(result);
        }

        Task<string> CountDiff(string directory)
        {
            Interlocked.Increment(ref diffLoads);
            return Record(diffDirectory, directory, "");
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
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", primary));
        (catalog, repository) = catalog.AddRepository(repository with { LocalPath = shared });
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Review and triage",
            [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForIssue(repository.Id, 7)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        using (var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db")))
            state.SetCheckout(slug, 42, shared);

        var commands = new ConcurrentQueue<(string Directory, string Command)>();
        var reviewStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseSharedReview = 0;
        var refreshed = 0;
        var head = new string('b', 40);
        var @base = new string('a', 40);
        var service = new ReviewService((directory, program, args, token) =>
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
            await WaitFor(() => tabs.Items.OfType<Issue>().Any(issue => issue.Title == "Rendering bug") && commands.Contains((primary, "list issues")));
            var issue = tabs.Items.OfType<Issue>().Single();
            tabs.SelectedItem = issue;
            await WaitFor(() => tabs.ContainerFromIndex(0) is not null);
            tabs.ContainerFromIndex(0)!.Focus();
            KeyInput.Send(tabs, ",?");
            Assert.IsTrue(window.FindControl<WrapPanel>("KeyHintsItems")!.GetVisualDescendants().OfType<TextBlock>()
                .Any(text => text.Text == "Choose item checkout"));
            KeyInput.Send(tabs, "<Esc>");
            ChooseCheckout(window, issue, shared);
            await WaitFor(() => StatusOf(window).StartsWith("Item checkout:", StringComparison.Ordinal));
            await window.SetWorkspaceItemAsync(workspace.Id, window.DescribeItem(new PullRequest(42, "Fix rendering", "dev", false)
                { Repository = slug })!, include: true);
        }
        finally
        {
            window.Close();
        }

        window = ShowWorkspace();
        try
        {
            await OpenAsync(window, row => row is PullRequest, "diff", shared);
            await WaitFor(() => StatusOf(window).Contains("Local checkout", StringComparison.Ordinal));
            Assert.IsTrue(commands.Contains((shared, "review")));
            Assert.IsFalse(commands.Contains((primary, "diff")), "Another worktree at the head must not take over a pinned review.");
            Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>().Any(item => item.Text == "SharedOnly.txt"));
            KeyInput.Send(palette.Query, "<Esc>");
            await OpenAsync(window, row => row is Issue, "issue", shared);
            await WaitFor(() => StatusOf(window).Contains("Issue #7", StringComparison.Ordinal));
            Assert.IsFalse(commands.Contains((primary, "issue")));

            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            var request = tabs.Items.OfType<PullRequest>().Single();
            Volatile.Write(ref pauseSharedReview, 1);
            tabs.SelectedItem = request;
            KeyInput.Send(tabs, "<CR>");
            await reviewStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
            ChooseCheckout(window, request, primary);
            await reviewCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
            await WaitFor(() => commands.Contains((primary, "diff")));
        }
        finally
        {
            window.Close();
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
            await WaitFor(() => StatusOf(window).Contains($"using primary checkout {primary}", StringComparison.Ordinal));
            await OpenAsync(window, row => row is PullRequest, "diff", primary);
            await WaitFor(() => StatusOf(window).Contains($"using primary checkout {primary}", StringComparison.Ordinal)
                && StatusOf(window).Contains("Local checkout", StringComparison.Ordinal));
            Volatile.Write(ref refreshed, 1);
            var refresh = window.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(ToolTip.GetTip(button), "Refresh workspace items"));
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            await WaitFor(() => tabs.Items.OfType<PullRequest>().SingleOrDefault()?.Title == "Fix rendering after refresh"
                && tabs.Items.OfType<Issue>().SingleOrDefault()?.Title == "Rendering bug after refresh");
            StringAssert.Contains(StatusOf(window), $"using primary checkout {primary}");
            Volatile.Write(ref refreshed, 2);
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => StatusOf(window).Contains("Couldn't refresh pull requests: Listing unavailable.", StringComparison.Ordinal));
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
            var view = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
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
            await WaitFor(() => tabs.Items.Cast<object>().Any(match));
            tabs.SelectedItem = tabs.Items.Cast<object>().Single(match);
            KeyInput.Send(tabs, "<CR>");
            await WaitFor(() => commands.Contains((checkout, command)));
        }
    }, TestContext.CancellationToken);
}
