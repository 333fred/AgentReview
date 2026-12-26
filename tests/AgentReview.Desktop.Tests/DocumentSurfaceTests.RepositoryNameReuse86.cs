using AgentReview.Core;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    [TestMethod]
    public Task RenamedRepositoryAndReusedNameKeepTheirOwnItemsAcrossRestart() => s_session.Dispatch<bool>(async () =>
    {
        const string firstIdentity = "github.com/101";
        const string secondIdentity = "github.com/202";
        const string oldName = "github.com/org/parser";
        const string newName = "github.com/org/renamed";
        var firstHead = new string('a', 40);
        var secondHead = new string('c', 40);
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"name-reuse-86-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(root, "catalog.db");
        var cachePath = Path.ChangeExtension(database, ".cache.db");
        var statePath = Path.ChangeExtension(database, ".review-state.db");
        var (catalog, original) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "parser", GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Review",
            [WorkspaceItem.ForRepository(original.Id), WorkspaceItem.ForPullRequest(original.Id, 42),
                WorkspaceItem.ForIssue(original.Id, 7)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }
        using (var state = new ReviewStateStore(statePath))
        {
            state.SetSeenHead(firstIdentity, 42, firstHead);
            state.SetViewed(firstIdentity, 42, [("shared.cs", "first-fingerprint")]);
            state.SetSeenHead(secondIdentity, 42, new string('b', 40));
            state.SetViewed(secondIdentity, 42, [("shared.cs", "second-fingerprint")]);
        }

        var renamed = 0;
        var offline = 0;
        var commands = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var service = new ReviewService((_, program, args, _) =>
        {
            commands.Enqueue($"{program} {string.Join(' ', args)}");
            if (Volatile.Read(ref offline) != 0)
                return Task.FromException<string>(new CommandException("offline"));

            var isRenamed = Volatile.Read(ref renamed) != 0;
            return (program, args) switch
            {
                ("gh", ["api", "--hostname", "github.com", "repositories/101"]) =>
                    Task.FromResult(isRenamed
                        ? """{"id":101,"full_name":"org/renamed"}"""
                        : """{"id":101,"full_name":"org/parser"}"""),
                ("gh", ["api", "--hostname", "github.com", "repositories/202"]) =>
                    Task.FromResult("""{"id":202,"full_name":"org/parser"}"""),
                ("gh", ["api", "--hostname", "github.com", "repos/org/parser"]) =>
                    Task.FromResult("""{"id":202,"full_name":"org/parser"}"""),
                ("gh", ["api", "--hostname", "github.com", "repos/org/parser/issues/42"]) =>
                    Task.FromResult("""{"number":42,"title":"Second PR","html_url":"https://github.com/org/parser/pull/42","pull_request":{}}"""),
                ("gh", ["api", "--hostname", "github.com", "repos/org/parser/issues/7"]) =>
                    Task.FromResult("""{"number":7,"title":"Second issue","html_url":"https://github.com/org/parser/issues/7"}"""),
                ("gh", ["pr", "view", "42", .., "closingIssuesReferences"]) =>
                    Task.FromResult("""{"closingIssuesReferences":[]}"""),
                ("gh", ["pr", "list", "--repo", var name, ..]) =>
                    Task.FromResult(Request(name, isRenamed)),
                ("gh", ["issue", "list", "--repo", var name, ..]) =>
                    Task.FromResult(IssueList(name, isRenamed)),
                ("gh", ["pr", "view", "42", "--repo", var name, ..]) =>
                    Task.FromResult(Request(name, isRenamed)[1..^1]),
                ("gh", ["issue", "view", "7", "--repo", var name, ..]) =>
                    Task.FromResult(IssueList(name, isRenamed)[1..^1]),
                _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
            };
        });

        ReviewWindow OpenWindow()
        {
            var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
                sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
            window.Show();
            return window;
        }

        var window = OpenWindow();
        try
        {
            await IdleAsync(window);
            AssertTabs(window, ("First PR", firstIdentity, false), ("First issue", firstIdentity, false));

            Volatile.Write(ref renamed, 1);
            window.GetVisualDescendants().OfType<Button>()
                .Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            using (var store = new WorkspaceCatalogStore(database))
            {
                var refreshed = store.Load();
                Assert.AreEqual(newName, refreshed.FindRepository(original.Id)!.Slug);
                Assert.AreEqual(firstIdentity, refreshed.FindRepository(original.Id)!.GitHubIdentity);
            }
            AssertTabs(window, ("First PR", firstIdentity, false), ("First issue", firstIdentity, false));

            var addedPr = await window.AddReferenceAsync(workspace.Id, "org/parser#42", TestContext.CancellationToken);
            var addedIssue = await window.AddReferenceAsync(workspace.Id, "org/parser#7", TestContext.CancellationToken);
            Assert.IsTrue(addedPr.Added, addedPr.Message);
            Assert.IsTrue(addedIssue.Added, addedIssue.Message);
            await IdleAsync(window);
            AssertPersisted();
            AssertTabs(window, ("First PR", firstIdentity, false), ("First issue", firstIdentity, false),
                ("Second PR", secondIdentity, true), ("Second issue", secondIdentity, false));
        }
        finally
        {
            await CloseAsync(window);
        }

        Volatile.Write(ref offline, 1);
        window = OpenWindow();
        try
        {
            await IdleAsync(window);
            AssertPersisted();
            AssertTabs(window, ("First PR", firstIdentity, false), ("First issue", firstIdentity, false),
                ("Second PR", secondIdentity, true), ("Second issue", secondIdentity, false));
            commands.Clear();
            var cachedIssue = window.FindControl<ListBox>("ItemTabs")!.Items.OfType<Issue>()
                .Single(issue => issue.RepositoryIdentity == firstIdentity);
            await window.OpenIssueAsync(cachedIssue);
            Assert.IsEmpty(commands, "An unsuccessful identity refresh must not query an issue by its stale name.");
            StringAssert.Contains(window.FindControl<TextBlock>("Status")!.Text!, "Refresh this repository");
        }
        finally
        {
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
        return true;

        string Request(string name, bool isRenamed)
        {
            var first = name == newName || !isRenamed && name == oldName;
            var title = first ? "First PR" : "Second PR";
            var head = first ? firstHead : secondHead;
            return $$"""[{"number":42,"title":"{{title}}","author":{"login":"dev"},"isDraft":false,"state":"OPEN","headRefOid":"{{head}}"}]""";
        }

        static string IssueList(string name, bool isRenamed)
        {
            var title = name == newName || !isRenamed && name == oldName ? "First issue" : "Second issue";
            return $$"""[{"number":7,"title":"{{title}}","author":{"login":"dev"},"labels":[],"state":"OPEN"}]""";
        }

        void AssertPersisted()
        {
            using var store = new WorkspaceCatalogStore(database);
            var saved = store.Load();
            var first = saved.FindRepositoryByIdentity("github.com", 101)!;
            var second = saved.FindRepositoryByIdentity("github.com", 202)!;
            Assert.AreEqual(original.Id, first.Id);
            Assert.AreNotEqual(first.Id, second.Id);
            Assert.AreEqual(newName, first.Slug);
            Assert.AreEqual(oldName, second.Slug);
            CollectionAssert.AreEquivalent(
                new[] { (first.Id, WorkspaceItemKind.Repository, (int?)null), (first.Id, WorkspaceItemKind.PullRequest, 42),
                    (first.Id, WorkspaceItemKind.Issue, 7), (second.Id, WorkspaceItemKind.Repository, null),
                    (second.Id, WorkspaceItemKind.PullRequest, 42), (second.Id, WorkspaceItemKind.Issue, 7) },
                saved.Workspaces.Single().Items.Select(item => (item.RepositoryId!.Value, item.Kind, item.Number)).ToArray());
            using var cache = new MetadataCacheStore(cachePath);
            Assert.AreEqual("First PR", cache.Load(null, firstIdentity)!.Workspace.PullRequests.Single().Title);
            Assert.AreEqual("First issue", cache.Load(null, firstIdentity)!.Workspace.Issues.Single().Title);
            Assert.AreEqual("Second PR", cache.Load(null, secondIdentity)!.Workspace.PullRequests.Single().Title);
            Assert.AreEqual("Second issue", cache.Load(null, secondIdentity)!.Workspace.Issues.Single().Title);
            using var state = new ReviewStateStore(statePath);
            Assert.AreEqual(firstHead, state.Load(firstIdentity, 42).SeenHead);
            Assert.AreEqual("first-fingerprint", state.Load(firstIdentity, 42).ViewedFiles["shared.cs"]);
            Assert.AreEqual(new string('b', 40), state.Load(secondIdentity, 42).SeenHead);
            Assert.AreEqual("second-fingerprint", state.Load(secondIdentity, 42).ViewedFiles["shared.cs"]);
        }

        static void AssertTabs(ReviewWindow window, params (string Title, string? Identity, bool NewPushes)[] expected)
        {
            var items = window.FindControl<ListBox>("ItemTabs")!.Items.Cast<object>()
                .Select(item => item switch
                {
                    PullRequest pr => (pr.Title, pr.RepositoryIdentity, pr.HasNewPushes),
                    Issue issue => (issue.Title, issue.RepositoryIdentity, false),
                    _ => throw new AssertFailedException($"Unexpected item: {item}"),
                }).ToArray();
            CollectionAssert.AreEquivalent(expected, items);
        }
    }, TestContext.CancellationToken);
}
