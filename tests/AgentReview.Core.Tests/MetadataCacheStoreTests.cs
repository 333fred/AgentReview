using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Core.Tests;

[TestClass]
public sealed class MetadataCacheStoreTests
{
    private static readonly GitHubRepositoryKey s_parser = new("github.com", 11);
    private static readonly GitHubRepositoryKey s_docs = new("github.com", 12);

    [TestMethod]
    public void CachedListingsRoundTripPerCheckoutOrRepository()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "cache.db");
        var checkout = Path.Combine(directory.Root, "parser");
        var fetched = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);
        var parser = new ReviewWorkspace(checkout, "upstream", "github.com/example/parser",
            [new(40, "Spans", "octocat", false) { Repository = "github.com/example/parser", HeadBranch = "spans" },
                new(42, "Tokenizer", "hubot", true) { Repository = "github.com/example/parser", HeadBranch = "main", HeadOwner = "hubot" }],
            [new(3, "Crash", "monalisa", ["bug", "needs: triage"]) { Repository = "github.com/example/parser" },
                new(4, "Docs", "octocat", []) { Repository = "github.com/example/parser" }]);
        var docs = new ReviewWorkspace(Path.GetTempPath(), "", "github.com/example/docs",
            [new(12, "Guide", "octocat", false) { Repository = "github.com/example/docs" }], [], HasCheckout: false);
        using (var store = new MetadataCacheStore(path))
        {
            Assert.IsNull(store.Load(checkout, null));
            Assert.IsFalse(File.Exists(path));
            store.Save(checkout, null, parser with { PullRequests = [], Issues = [] }, fetched.AddDays(-1));
            store.Save(checkout, null, parser, fetched);
            store.Save(null, s_docs, docs, fetched);
        }

        using var reopened = new MetadataCacheStore(path);
        var cached = reopened.Load(checkout + Path.DirectorySeparatorChar, null)!;
        Assert.AreEqual(fetched, cached.FetchedAt);
        Assert.AreEqual(parser.Directory, cached.Workspace.Directory);
        Assert.AreEqual("", cached.Workspace.Remote, "The checkout's remote is checked again before anything is fetched through it.");
        Assert.IsTrue(cached.Workspace.HasCheckout);
        CollectionAssert.AreEqual(parser.PullRequests.ToArray(), cached.Workspace.PullRequests.ToArray());
        CollectionAssert.AreEqual(new[] { "bug", "needs: triage" }, cached.Workspace.Issues[0].Labels.ToArray());
        Assert.AreEqual("Docs", cached.Workspace.Issues[1].Title);
        Assert.IsEmpty(cached.Workspace.Issues[1].Labels);

        var remote = reopened.Load(null, new("GitHub.com", 12))!;
        Assert.IsFalse(remote.Workspace.HasCheckout);
        Assert.AreEqual(12, remote.Workspace.PullRequests.Single().Number);
        Assert.IsNull(reopened.Load(null, s_parser), "A checkout's listing is cached by its path.");
    }

    [TestMethod]
    public void NewerHeadsUpdateListingsOfTheirRepositoryButNotOneThatHadItsName()
    {
        using var directory = new TemporaryDirectory();
        using var store = new MetadataCacheStore(Path.Combine(directory.Root, "cache.db"));
        const string name = "github.com/org/old";
        var (old, now, newer) = (new string('a', 40), new string('b', 40), new string('c', 40));
        ReviewWorkspace Listing(string path) => new(path, "origin", name,
            [new(5, "Fix", "octocat", false) { Repository = name, HeadCommit = old }], []);
        // Repository 11 was listed as org/old before its rename, repository 12 has that name now, and one listing's
        // repository couldn't be identified.
        var renamed = Path.Combine(directory.Root, "renamed");
        var unidentified = Path.Combine(directory.Root, "unidentified");
        store.Save(renamed, s_parser, Listing(renamed), DateTimeOffset.UnixEpoch);
        store.Save(null, s_docs, Listing(Path.GetTempPath()) with { HasCheckout = false }, DateTimeOffset.UnixEpoch);
        store.Save(unidentified, null, Listing(unidentified), DateTimeOffset.UnixEpoch);

        store.SetLatestHeads(name, new("GitHub.com", 12), [(5, now)]);
        store.SetLatestHeads(name, null, [(5, newer)]);

        Assert.AreEqual(old, Head(store.Load(renamed, null)), "Another repository's push doesn't change a listing with its name.");
        Assert.AreEqual(now, Head(store.Load(null, s_docs)));
        Assert.AreEqual(newer, Head(store.Load(unidentified, null)), "A push seen by name alone only changes unidentified listings.");

        static string? Head(CachedReview? cached) => cached!.Workspace.PullRequests.Single().HeadCommit;
    }

    [TestMethod]
    public void PinnedDetailsRoundTripByRepositoryAndNumber()
    {
        using var directory = new TemporaryDirectory();
        using var store = new MetadataCacheStore(Path.Combine(directory.Root, "cache.db"));
        Assert.IsEmpty(store.LoadPullRequestDetails(s_parser, "github.com/example/parser", [1]));
        store.SaveDetails(s_parser,
            [new(1, "Old", "octocat", false, "CLOSED"), new(2, "Fork", "hubot", true, "MERGED") { HeadBranch = "fix", HeadOwner = "hubot" }],
            [new(1, "Same number", "monalisa", ["bug", "docs"], "CLOSED")]);
        store.SaveDetails(new("GitHub.com", 11), [new(1, "Renamed", "octocat", false, "CLOSED")], []);

        var requests = store.LoadPullRequestDetails(s_parser, "github.com/example/lexer", [1, 2, 3]);
        CollectionAssert.AreEquivalent(new[] { 1, 2 }, requests.Keys.ToArray());
        Assert.AreEqual("Renamed", requests[1].Title);
        Assert.AreEqual(new PullRequest(2, "Fork", "hubot", true, "MERGED")
            { Repository = "github.com/example/lexer", HeadBranch = "fix", HeadOwner = "hubot" }, requests[2],
            "Details are returned under the repository's name now.");
        var issue = store.LoadIssueDetails(s_parser, "github.com/example/parser", [1])[1];
        Assert.AreEqual("Same number", issue.Title);
        CollectionAssert.AreEqual(new[] { "bug", "docs" }, issue.Labels.ToArray());
        Assert.IsEmpty(store.LoadIssueDetails(s_docs, "github.com/example/parser", [1]));

        store.Forget(null, s_parser);
        Assert.IsEmpty(store.LoadPullRequestDetails(s_parser, "github.com/example/parser", [1, 2]));
    }

    [TestMethod]
    public void ForgettingDropsCheckoutAndRepositoryListings()
    {
        using var directory = new TemporaryDirectory();
        var checkout = Path.Combine(directory.Root, "parser");
        var parser = new ReviewWorkspace(checkout, "origin", "github.com/example/parser", [], []);
        var docs = new ReviewWorkspace(Path.GetTempPath(), "", "github.com/example/docs", [], [], HasCheckout: false);
        using var store = new MetadataCacheStore(Path.Combine(directory.Root, "cache.db"));
        store.Forget(checkout, null);
        store.Save(checkout, null, parser, DateTimeOffset.UnixEpoch);
        store.Save(null, s_docs, docs, DateTimeOffset.UnixEpoch);

        store.Forget(checkout, s_docs);

        Assert.IsNull(store.Load(checkout, null));
        Assert.IsNull(store.Load(null, s_docs));
    }

    [TestMethod]
    public void PruneKeepsCatalogListingsAndOnlyDetailsPinnedInAnyWorkspace()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "cache.db");
        var checkout = Path.Combine(directory.Root, "Parser");
        var worktree = Path.Combine(directory.Root, "worktree");
        var removedCheckout = Path.Combine(directory.Root, "removed");
        var parser = new RepositoryRecord(Guid.NewGuid(), "GitHub.com", "Example", "Parser", checkout)
        {
            GitHubId = s_parser.Id,
            OtherCheckouts = [worktree],
        };
        var docs = new RepositoryRecord(Guid.NewGuid(), "github.com", "example", "docs") { GitHubId = s_docs.Id };
        var unverified = new RepositoryRecord(Guid.NewGuid(), "github.com", "example", "unverified");
        GitHubRepositoryKey removed = new("github.com", 13);
        var catalog = new WorkspaceCatalog([parser, docs, unverified],
            [new(Guid.NewGuid(), "Review", [WorkspaceItem.ForPullRequest(parser.Id, 1), WorkspaceItem.ForPullRequest(unverified.Id, 1)]),
                new(Guid.NewGuid(), "Triage", [WorkspaceItem.ForIssue(docs.Id, 1)])]);
        var listing = new ReviewWorkspace(checkout, "origin", "github.com/example/parser", [new(10, "Open", "octocat", false)], []);
        var cachedCheckout = OperatingSystem.IsWindows() ? checkout.ToLowerInvariant() : checkout;
        using (var seed = new MetadataCacheStore(path))
        {
            foreach (var local in new[] { cachedCheckout, worktree, removedCheckout })
            {
                seed.Save(local, null, listing with { Directory = local }, DateTimeOffset.UnixEpoch);
            }

            foreach (var repository in new[] { s_docs, removed })
            {
                seed.Save(null, repository, listing with { HasCheckout = false }, DateTimeOffset.UnixEpoch);
            }

            foreach (var repository in new[] { s_parser, s_docs, removed })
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
        Assert.AreEqual(10, cache.Load(cachedCheckout, null)!.Workspace.PullRequests.Single().Number);
        Assert.AreEqual(10, cache.Load(worktree, null)!.Workspace.PullRequests.Single().Number);
        Assert.AreEqual(10, cache.Load(null, s_docs)!.Workspace.PullRequests.Single().Number);
        Assert.IsNull(cache.Load(removedCheckout, null));
        Assert.IsNull(cache.Load(null, removed));
        CollectionAssert.AreEqual(new[] { 1 }, cache.LoadPullRequestDetails(s_parser, "", [1, 2]).Keys.ToArray());
        Assert.IsEmpty(cache.LoadIssueDetails(s_parser, "", [1]));
        Assert.IsEmpty(cache.LoadPullRequestDetails(s_docs, "", [1, 2]));
        CollectionAssert.AreEqual(new[] { 1 }, cache.LoadIssueDetails(s_docs, "", [1]).Keys.ToArray());
        Assert.IsEmpty(cache.LoadPullRequestDetails(removed, "", [1, 2]));
        Assert.IsEmpty(cache.LoadIssueDetails(removed, "", [1]));
    }
    [TestMethod]
    public void AnotherSchemaVersionIsAMissAndIsReplacedOnSave()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "cache.db");
        var docs = new ReviewWorkspace(Path.GetTempPath(), "", "github.com/example/docs", [], [], HasCheckout: false);
        using (var store = new MetadataCacheStore(path))
        {
            store.Save(null, s_docs, docs, DateTimeOffset.UnixEpoch);
        }

        using (var raw = new WorkspaceCatalogStore(path))
        {
            raw.ExecuteForTesting("PRAGMA user_version = 7");
        }

        using var cache = new MetadataCacheStore(path);
        Assert.IsNull(cache.Load(null, s_docs));
        cache.Save(null, s_docs, docs, DateTimeOffset.UnixEpoch);
        Assert.IsNotNull(cache.Load(null, s_docs));
    }
}