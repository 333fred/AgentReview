using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Core.Tests;

[TestClass]
public sealed class MetadataCacheStoreTests
{
    [TestMethod]
    public void CachedListingsRoundTripByRepositoryId()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "cache.db");
        var checkout = Path.Combine(directory.Root, "parser");
        var fetched = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);
        var parser = new ReviewWorkspace(checkout, "upstream", "github.com/1",
            [new(40, "Spans", "octocat", false) { Repository = "github.com/1", HeadBranch = "spans" },
                new(42, "Tokenizer", "hubot", true) { Repository = "github.com/1", HeadBranch = "main", HeadOwner = "hubot" }],
            [new(3, "Crash", "monalisa", ["bug", "needs: triage"]) { Repository = "github.com/1" },
                new(4, "Docs", "octocat", []) { Repository = "github.com/1" }]);
        var docs = new ReviewWorkspace(Path.GetTempPath(), "", "github.com/2",
            [new(12, "Guide", "octocat", false) { Repository = "github.com/2" }], [], HasCheckout: false);
        using (var store = new MetadataCacheStore(path))
        {
            Assert.IsNull(store.Load(parser.Repository));
            Assert.IsFalse(File.Exists(path));
            store.Save(parser with { PullRequests = [], Issues = [] }, fetched.AddDays(-1));
            store.Save(parser, fetched);
            store.Save(docs, fetched);
        }

        using var reopened = new MetadataCacheStore(path);
        var cached = reopened.Load(parser.Repository)!;
        Assert.AreEqual(fetched, cached.FetchedAt);
        Assert.AreEqual(parser.Repository, cached.Workspace.Repository);
        Assert.IsFalse(cached.Workspace.HasCheckout);
        CollectionAssert.AreEqual(parser.PullRequests.ToArray(), cached.Workspace.PullRequests.ToArray());
        CollectionAssert.AreEqual(new[] { "bug", "needs: triage" }, cached.Workspace.Issues[0].Labels.ToArray());
        Assert.AreEqual("Docs", cached.Workspace.Issues[1].Title);
        Assert.IsEmpty(cached.Workspace.Issues[1].Labels);

        var remote = reopened.Load("github.com/2")!;
        Assert.IsFalse(remote.Workspace.HasCheckout);
        Assert.AreEqual(12, remote.Workspace.PullRequests.Single().Number);
    }

    [TestMethod]
    public void PinnedDetailsRoundTripByRepositoryAndNumber()
    {
        using var directory = new TemporaryDirectory();
        using var store = new MetadataCacheStore(Path.Combine(directory.Root, "cache.db"));
        Assert.IsEmpty(store.LoadPullRequestDetails("github.com/1", [1]));
        store.SaveDetails("github.com/1",
            [new(1, "Old", "octocat", false, "CLOSED"), new(2, "Fork", "hubot", true, "MERGED") { HeadBranch = "fix", HeadOwner = "hubot" }],
            [new(1, "Same number", "monalisa", ["bug", "docs"], "CLOSED")]);
        store.SaveDetails("github.com/1", [new(1, "Renamed", "octocat", false, "CLOSED")], []);

        var requests = store.LoadPullRequestDetails("github.com/1", [1, 2, 3]);
        CollectionAssert.AreEquivalent(new[] { 1, 2 }, requests.Keys.ToArray());
        Assert.AreEqual("Renamed", requests[1].Title);
        Assert.AreEqual(new PullRequest(2, "Fork", "hubot", true, "MERGED")
            { Repository = "github.com/1", HeadBranch = "fix", HeadOwner = "hubot" }, requests[2]);
        var issue = store.LoadIssueDetails("github.com/1", [1])[1];
        Assert.AreEqual("Same number", issue.Title);
        CollectionAssert.AreEqual(new[] { "bug", "docs" }, issue.Labels.ToArray());
        Assert.IsEmpty(store.LoadIssueDetails("github.com/2", [1]));

        store.Forget("github.com/1");
        Assert.IsEmpty(store.LoadPullRequestDetails("github.com/1", [1, 2]));
    }

    [TestMethod]
    public void PruneKeepsCatalogListingsAndOnlyDetailsPinnedInAnyWorkspace()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "cache.db");
        var checkout = Path.Combine(directory.Root, "Parser");
        var worktree = Path.Combine(directory.Root, "worktree");
        var removedCheckout = Path.Combine(directory.Root, "removed");
        var parser = new RepositoryRecord("github.com/1", "Example", "Parser", checkout)
        {
            OtherCheckouts = [worktree],
        };
        var docs = new RepositoryRecord("github.com/2", "example", "docs");
        const string parserSlug = "github.com/1";
        const string upstreamSlug = "github.com/3";
        const string removedSlug = "github.com/4";
        var catalog = new WorkspaceCatalog([parser, docs],
            [new(Guid.NewGuid(), "Review", [WorkspaceItem.ForPullRequest(parser.Id, 1)]),
                new(Guid.NewGuid(), "Triage", [WorkspaceItem.ForIssue(docs.Id, 1)])]);
        var listing = new ReviewWorkspace(checkout, "origin", parserSlug, [new(10, "Open", "octocat", false)], []);
        var cachedCheckout = OperatingSystem.IsWindows() ? checkout.ToLowerInvariant() : checkout;
        using (var seed = new MetadataCacheStore(path))
        {
            foreach (var local in new[] { cachedCheckout, worktree, removedCheckout })
            {
                var repository = local == cachedCheckout ? upstreamSlug : local == worktree ? parserSlug : removedSlug;
                seed.Save(listing with { Directory = local, Repository = repository }, DateTimeOffset.UnixEpoch);
            }

            foreach (var repository in new[] { docs.Id, removedSlug })
            {
                seed.Save(listing with { Repository = repository, HasCheckout = false }, DateTimeOffset.UnixEpoch);
            }

            foreach (var repository in new[] { parserSlug, upstreamSlug, docs.Id, removedSlug })
            {
                seed.SaveDetails(repository, [new(1, "Closed PR", "octocat", false), new(2, "Unpinned PR", "octocat", false)],
                    [new(1, "Closed issue", "octocat", [])]);
            }
        }

        using (var prune = new MetadataCacheStore(path))
        {
            prune.Prune(() => catalog);
        }

        using var cache = new MetadataCacheStore(path);
        Assert.AreEqual(10, cache.Load(parser.Id)!.Workspace.PullRequests.Single().Number);
        Assert.AreEqual(10, cache.Load(docs.Id)!.Workspace.PullRequests.Single().Number);
        Assert.IsNull(cache.Load(upstreamSlug));
        Assert.IsNull(cache.Load(removedSlug));
        CollectionAssert.AreEqual(new[] { 1 }, cache.LoadPullRequestDetails(parserSlug, [1, 2]).Keys.ToArray());
        Assert.IsEmpty(cache.LoadIssueDetails(parserSlug, [1]));
        Assert.IsEmpty(cache.LoadPullRequestDetails(upstreamSlug, [1, 2]));
        Assert.IsEmpty(cache.LoadIssueDetails(upstreamSlug, [1]));
        Assert.IsEmpty(cache.LoadPullRequestDetails(docs.Id, [1, 2]));
        CollectionAssert.AreEqual(new[] { 1 }, cache.LoadIssueDetails(docs.Id, [1]).Keys.ToArray());
        Assert.IsEmpty(cache.LoadPullRequestDetails(removedSlug, [1, 2]));
        Assert.IsEmpty(cache.LoadIssueDetails(removedSlug, [1]));
    }

    [TestMethod]
    public void AnotherSchemaVersionIsAMissAndIsReplacedOnSave()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "cache.db");
        var docs = new ReviewWorkspace(Path.GetTempPath(), "", "github.com/2", [], [], HasCheckout: false);
        using (var store = new MetadataCacheStore(path))
        {
            store.Save(docs, DateTimeOffset.UnixEpoch);
        }

        using (var raw = new WorkspaceCatalogStore(path))
        {
            raw.ExecuteForTesting("PRAGMA user_version = 7");
        }

        using var cache = new MetadataCacheStore(path);
        Assert.IsNull(cache.Load("github.com/2"));
        cache.Save(docs, DateTimeOffset.UnixEpoch);
        Assert.IsNotNull(cache.Load("github.com/2"));
    }
}