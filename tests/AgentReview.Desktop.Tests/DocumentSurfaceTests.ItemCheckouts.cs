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
        var head = new string('b', 40);
        var @base = new string('a', 40);
        var service = new ReviewService((directory, program, args, token) =>
        {
            return (program, args) switch
            {
                ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(directory),
                ("git", ["remote"]) => Task.FromResult("origin\n"),
                ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/main.git\n"),
                ("gh", ["pr", "list", ..]) => Task.FromResult("""[{"number":42,"title":"Fix rendering","author":{"login":"dev"}}]"""),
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
