using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using AgentReview.Core;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    [TestMethod]
    public Task RenamedRepositoryKeepsItsItemsAndReviewStateWhenItsOldNameIsReused() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        const string original = "github.com/51005";
        const string replacement = "github.com/51006";
        var checkout = Path.Combine(Path.GetTempPath(), "renamed-repository-checkout");
        static string Sha(char digit) => new(digit, 40);
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Review",
            [WorkspaceItem.ForRepository(original), WorkspaceItem.ForPullRequest(original, 42)]);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(new([new(original, "org", "old", checkout)], [workspace]));
        }
        using var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
        state.SetSeenHead(original, 42, Sha('a'));
        state.SetViewed(original, 42, [("src/a.cs", "original fingerprint")]);

        var repaired = 0;
        // Holding 51005's lookups keeps the catalog calling it org/old while org/old#42 is added.
        var renameFound = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> AfterRename(string output)
        {
            await renameFound.Task;
            return output;
        }

        var service = new ReviewService((_, tool, args, _) => (tool, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(checkout),
            ("git", ["remote"]) => Task.FromResult("origin"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult(Volatile.Read(ref repaired) == 1
                ? "https://github.com/org/renamed.git" : "https://user:test-secret@github.com/org/old.git"),
            ("gh", ["api", "--hostname", "github.com", "repositories/51005"]) =>
                AfterRename("""{"id":51005,"full_name":"org/renamed"}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/renamed"]) =>
                Task.FromResult("""{"id":51005,"full_name":"org/renamed"}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/old" or "repositories/51006"]) =>
                Task.FromResult("""{"id":51006,"full_name":"org/old"}"""),
            ("gh", ["api", "--hostname", "github.com", "repositories/51006/issues/42"]) =>
                Task.FromResult("""{"number":42,"title":"Replacement change","pull_request":{}}"""),
            ("gh", ["api", "--hostname", "github.com", "repositories/51005", "--jq", ".node_id"]) =>
                AfterRename("node-51005"),
            ("gh", ["api", "--hostname", "github.com", "repositories/51006", "--jq", ".node_id"]) =>
                Task.FromResult("node-51006"),
            ("gh", ["api", "--hostname", "github.com", "graphql", "-f", _, "-f", "id=node-51005", "--jq", ".data.node.pullRequests.nodes"]) =>
                Task.FromResult($$"""[{"number":42,"title":"Original change","headRefOid":"{{Sha('b')}}"}]"""),
            ("gh", ["api", "--hostname", "github.com", "graphql", "-f", _, "-f", "id=node-51006", "--jq", ".data.node.pullRequests.nodes"]) =>
                Task.FromResult($$"""[{"number":42,"title":"Replacement change","headRefOid":"{{Sha('c')}}"}]"""),
            ("gh", ["api", "--hostname", "github.com", "graphql", "-f", var query, "-f", "id=node-51006",
                "-F", "number=42", "--jq", _]) when query.Contains("closingIssuesReferences", StringComparison.Ordinal) =>
                Task.FromResult("""{"closingIssuesReferences":[]}"""),
            ("gh", ["api", "--hostname", "github.com", "graphql", "-f", _, "-f", _, "--jq", var projection])
                when projection.StartsWith(".data.node.issues.nodes", StringComparison.Ordinal) => Task.FromResult("[]"),
            _ => throw new AssertFailedException($"Unexpected command: {tool} {string.Join(' ', args)}"),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        try
        {
            window.Show();
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            await WaitFor(() => window.FindControl<ListBox>("WorkspaceRail")!.Items.OfType<WorkspaceEntry>().Any());
            var result = await window.AddReferenceAsync(workspace.Id, "org/old#42", CancellationToken.None);
            Assert.IsTrue(result.Added, result.Message);
            using (var beforeRename = new WorkspaceCatalogStore(database))
            {
                var added = beforeRename.Load();
                Assert.AreEqual("github.com/org/old", added.FindRepository(original)?.Slug,
                    "The add must happen while the catalog still calls the original repository by the reused name.");
                CollectionAssert.AreEquivalent(new[] { original, replacement }, added.Workspaces.Single().Items
                    .Where(item => item.Kind == WorkspaceItemKind.PullRequest).Select(item => item.RepositoryId!).ToArray());
            }

            renameFound.SetResult(true);
            await WaitFor(() => tabs.Items.OfType<PullRequest>().Any(pr => pr.Title == "Original change")
                && tabs.Items.OfType<PullRequest>().Any(pr => pr.Title == "Replacement change"));

            var listed = tabs.Items.OfType<PullRequest>().ToDictionary(pr => pr.Repository!);
            Assert.AreEqual("Original change", listed[original].Title);
            Assert.IsTrue(listed[original].HasNewPushes, "Only the original repository has a previously seen head.");
            Assert.AreEqual("Replacement change", listed[replacement].Title);
            Assert.IsFalse(listed[replacement].HasNewPushes);
            var status = window.FindControl<TextBlock>("Status")!;
            await WaitFor(() => status.Text?.Contains("Set 'origin' to the GitHub repository github.com/org/renamed",
                StringComparison.Ordinal) == true);
            Assert.DoesNotContain("test-secret", status.Text!);

            using var saved = new WorkspaceCatalogStore(database);
            var catalog = saved.Load();
            Assert.AreEqual("github.com/org/renamed", catalog.FindRepository(original)?.Slug);
            Assert.AreEqual("github.com/org/old", catalog.FindRepository(replacement)?.Slug);
            CollectionAssert.AreEquivalent(new[] { original, replacement }, catalog.Workspaces.Single().Items
                .Where(item => item.Kind == WorkspaceItemKind.PullRequest).Select(item => item.RepositoryId!).ToArray());
            Assert.AreEqual("original fingerprint", state.Load(original, 42).ViewedFiles["src/a.cs"]);
            Assert.IsEmpty(state.Load(replacement, 42).ViewedFiles);

            var refresh = window.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(ToolTip.GetTip(button), "Refresh workspace items"));
            Volatile.Write(ref repaired, 1);
            refresh.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => window.FindControl<TextBlock>("RemoteBadge")!.Text == "ORIGIN"
                && status.Text?.Contains("Set 'origin'", StringComparison.Ordinal) == false);
        }
        finally
        {
            window.Close();
        }
        return true;

    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ASlowListingDoesNotUndoANewerRename() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        const string id = "github.com/51007";
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Review", [WorkspaceItem.ForRepository(id), WorkspaceItem.ForPullRequest(id, 1)]);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(new([new(id, "org", "before")], [workspace]));
        }

        var renamed = 0;
        var listed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> Rename()
        {
            Volatile.Write(ref renamed, 1);
            return Task.FromResult("""{"id":51007,"full_name":"org/after"}""");
        }

        var service = new ReviewService((_, tool, args, _) => (tool, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", "repositories/51007"]) => Task.FromResult(Volatile.Read(ref renamed) == 1
                ? """{"id":51007,"full_name":"org/after"}""" : """{"id":51007,"full_name":"org/before"}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/after"]) => Rename(),
            ("gh", ["api", "--hostname", "github.com", "repositories/51007/issues/7"]) =>
                Task.FromResult("""{"number":7,"title":"Seven"}"""),
            ("gh", ["api", "--hostname", "github.com", "repositories/51007", "--jq", ".node_id"]) => Task.FromResult("node-51007"),
            ("gh", ["api", "--hostname", "github.com", "graphql", "-f", _, "-f", "id=node-51007", "--jq", ".data.node.pullRequests.nodes"]) =>
                listed.Task,
            ("gh", ["api", "--hostname", "github.com", "graphql", "-f", _, "-f", _, "--jq", var projection])
                when projection.StartsWith(".data.node.issues.nodes", StringComparison.Ordinal) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"No {tool} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        try
        {
            window.Show();
            await WaitFor(() => window.FindControl<ListBox>("WorkspaceRail")!.Items.OfType<WorkspaceEntry>().Any());
            var result = await window.AddReferenceAsync(workspace.Id, "org/after#7", CancellationToken.None);
            Assert.IsTrue(result.Added, result.Message);
            using (var added = new WorkspaceCatalogStore(database))
                Assert.AreEqual("github.com/org/after", added.Load().FindRepository(id)?.Slug);

            listed.SetResult("""[{"number":1,"title":"Listed"}]""");
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            await WaitFor(() => tabs.Items.OfType<PullRequest>().Any(pr => pr.Title == "Listed"));

            using var saved = new WorkspaceCatalogStore(database);
            Assert.AreEqual("github.com/org/after", saved.Load().FindRepository(id)?.Slug,
                "The listing asked for the name before the reference did, so its answer is older.");
        }
        finally
        {
            window.Close();
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task LocatingACheckoutDoesNotUndoANewerRename() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        const string id = "github.com/51009";
        var checkout = Path.Combine(Path.GetTempPath(), "located-before-rename");
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Review", [WorkspaceItem.ForRepository(id)]);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(new([new(id, "org", "before")], [workspace]));
        }

        var reads = 0;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> Before()
        {
            asked.TrySetResult();
            await answer.Task;
            return """{"id":51009,"full_name":"org/before"}""";
        }

        Task<string> Current()
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult("""{"id":51009,"full_name":"org/after"}""");
        }

        var service = new ReviewService((_, tool, args, _) => (tool, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(checkout),
            ("git", ["remote"]) => Task.FromResult("origin"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/before.git"),
            ("gh", ["api", "--hostname", "github.com", "repos/org/before"]) => Before(),
            ("gh", ["api", "--hostname", "github.com", "repositories/51009"]) => Current(),
            ("gh", ["api", "--hostname", "github.com", "repositories/51009", "--jq", ".node_id"]) => Task.FromResult("node-51009"),
            ("gh", ["api", "--hostname", "github.com", "graphql", "-f", _, "-f", "id=node-51009", "--jq", _]) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"No {tool} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        try
        {
            window.Show();
            var label = window.FindControl<TextBlock>("RepositoryLabel")!;
            await WaitFor(() => label.Text?.StartsWith("github.com/org/after", StringComparison.Ordinal) == true);

            // The checkout's remote is looked up before a later listing sees the current name.
            var locate = window.LocateRepositoryAsync(id, checkout);
            await asked.Task;
            var refresh = window.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(ToolTip.GetTip(button), "Refresh workspace items"));
            refresh.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => Volatile.Read(ref reads) >= 2);
            answer.SetResult();
            await locate;

            using var saved = new WorkspaceCatalogStore(database);
            var located = saved.Load().FindRepository(id)!;
            Assert.AreEqual(checkout, located.LocalPath);
            Assert.AreEqual("github.com/org/after", located.Slug, "The checkout's lookup is older than the listing's.");
        }
        finally
        {
            answer.TrySetResult();
            window.Close();
        }
        return true;
    }, TestContext.CancellationToken);

    private static readonly ConcurrentDictionary<string, long> s_ids = new(StringComparer.OrdinalIgnoreCase);
    private static long s_nextId;

    private static string RepoId(string slug)
    {
        var host = slug[..slug.IndexOf('/')].ToLowerInvariant();
        return $"{host}/{s_ids.GetOrAdd(slug, _ => Interlocked.Increment(ref s_nextId)).ToString(CultureInfo.InvariantCulture)}";
    }

    private static RepositoryRecord Repo(string host, string owner, string name, string? checkout = null) =>
        new(RepoId($"{host}/{owner}/{name}"), owner, name, checkout);

    private static ReviewService FixtureService(RunCommand run,
        Func<string, CancellationToken, Task<string>?>? resolveMetadata = null) => new(async (directory, tool, args, token) =>
    {
        if (tool == "gh" && args is ["api", "--hostname", var host, ..])
        {
            if (args is ["api", "--hostname", _, var metadata] && resolveMetadata?.Invoke(metadata, token) is { } result)
                return await result;
            if (args is ["api", "--hostname", _, "graphql", "-f", _, "-f", var node, "--jq", var projection]
                && node.StartsWith("id=node-", StringComparison.Ordinal))
            {
                var name = SlugForId($"{host}/{node["id=node-".Length..]}");
                var pr = projection == ".data.node.pullRequests.nodes";
                return await run(directory, tool, [pr ? "pr" : "issue", "list", "--repo", name, "--state", "open",
                    "--limit", "100", "--json", pr
                        ? "number,title,author,isDraft,headRefName,isCrossRepository,headRepositoryOwner,headRefOid"
                        : "number,title,author,labels"], token);
            }
            if (args is ["api", "--hostname", _, "graphql", "-f", var query, "-f", var itemNode, "-F", var number, "--jq", var itemProjection]
                && itemNode.StartsWith("id=node-", StringComparison.Ordinal))
            {
                var name = SlugForId($"{host}/{itemNode["id=node-".Length..]}");
                var pr = itemProjection.StartsWith(".data.node.pullRequest", StringComparison.Ordinal);
                var fields = query.Contains("{ body }", StringComparison.Ordinal) ? "body"
                    : query.Contains("{ headRefOid }", StringComparison.Ordinal) ? "headRefOid"
                    : query.Contains("baseRefOid", StringComparison.Ordinal)
                        ? "id,baseRefOid,headRefOid,baseRefName,headRefName,isCrossRepository,state,body,labels,comments,reviews,latestReviews,reviewDecision,statusCheckRollup,commits,closingIssuesReferences,createdAt,url"
                    : query.Contains("closingIssuesReferences", StringComparison.Ordinal) ? "closingIssuesReferences"
                    : query.Contains("stateReason", StringComparison.Ordinal)
                        ? "id,number,title,author,labels,state,stateReason,body,comments,createdAt,closedAt,assignees,milestone,reactionGroups"
                    : pr ? "number,title,author,isDraft,state,headRefName,isCrossRepository,headRepositoryOwner,headRefOid"
                    : "number,title,author,labels,state";
                return await run(directory, tool, [pr ? "pr" : "issue", "view", number["number=".Length..],
                    "--repo", name, "--json", fields], token);
            }
            for (var index = 3; index < args.Count; index++)
            {
                var endpoint = args[index];
                if (endpoint.StartsWith("repos/", StringComparison.Ordinal) && endpoint.Count(c => c == '/') == 2)
                {
                    var fullName = endpoint["repos/".Length..];
                    return RepoJson(RepoId($"{host}/{fullName}"), fullName);
                }
                if (!endpoint.StartsWith("repositories/", StringComparison.Ordinal))
                    continue;
                var address = endpoint["repositories/".Length..].Split('/', 2);
                var id = $"{host}/{address[0]}";
                var slug = SlugForId(id);
                var name = slug[(slug.IndexOf('/') + 1)..];
                if (address.Length == 1)
                    return args.Count > 4 ? $"node-{address[0]}" : RepoJson(id, name);
                if (args is ["api", "--hostname", _, "-H", "Accept: application/vnd.github.diff", _]
                    && address[1].Split('/') is ["pulls", var diffNumber])
                    return await run(directory, tool, ["pr", "diff", diffNumber, "--repo", slug, "--color", "never"], token);
                var rewritten = args.ToArray();
                rewritten[index] = $"repos/{name}/{address[1]}";
                args = rewritten;
                break;
            }
        }
        return await run(directory, tool, args, token);
    });

    private static string SlugForId(string id) =>
        s_ids.Single(pair => $"{pair.Key.Split('/')[0]}/{pair.Value}" == id).Key;

    private static string RepoJson(string id, string name) =>
        $"{{\"id\":{id[(id.IndexOf('/') + 1)..]},\"full_name\":{JsonSerializer.Serialize(name)}}}";
}
