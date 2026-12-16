using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CopilotWorkspaces.Core.Tests;

[TestClass]
public sealed class MetadataCacheStoreTests
{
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
            store.Save(checkout, parser with { PullRequests = [], Issues = [] }, fetched.AddDays(-1));
            store.Save(checkout, parser, fetched);
            store.Save(null, docs, fetched);
        }

        using var reopened = new MetadataCacheStore(path);
        var cached = reopened.Load(checkout + Path.DirectorySeparatorChar, null)!;
        Assert.AreEqual(fetched, cached.FetchedAt);
        Assert.AreEqual(parser.Directory, cached.Workspace.Directory);
        Assert.AreEqual("upstream", cached.Workspace.Remote);
        Assert.IsTrue(cached.Workspace.HasCheckout);
        CollectionAssert.AreEqual(parser.PullRequests.ToArray(), cached.Workspace.PullRequests.ToArray());
        CollectionAssert.AreEqual(new[] { "bug", "needs: triage" }, cached.Workspace.Issues[0].Labels.ToArray());
        Assert.AreEqual("Docs", cached.Workspace.Issues[1].Title);
        Assert.IsEmpty(cached.Workspace.Issues[1].Labels);

        var remote = reopened.Load(null, "GitHub.com/example/docs")!;
        Assert.IsFalse(remote.Workspace.HasCheckout);
        Assert.AreEqual(12, remote.Workspace.PullRequests.Single().Number);
        Assert.IsNull(reopened.Load(null, "github.com/example/parser"), "A checkout's listing is cached by its path.");
    }

    [TestMethod]
    public void PinnedDetailsRoundTripByRepositoryAndNumber()
    {
        using var directory = new TemporaryDirectory();
        using var store = new MetadataCacheStore(Path.Combine(directory.Root, "cache.db"));
        Assert.IsEmpty(store.LoadPullRequestDetails("github.com/example/parser", [1]));
        store.SaveDetails("github.com/example/parser",
            [new(1, "Old", "octocat", false, "CLOSED"), new(2, "Fork", "hubot", true, "MERGED") { HeadBranch = "fix", HeadOwner = "hubot" }],
            [new(1, "Same number", "monalisa", ["bug", "docs"], "CLOSED")]);
        store.SaveDetails("GitHub.com/Example/Parser", [new(1, "Renamed", "octocat", false, "CLOSED")], []);

        var requests = store.LoadPullRequestDetails("github.com/example/parser", [1, 2, 3]);
        CollectionAssert.AreEquivalent(new[] { 1, 2 }, requests.Keys.ToArray());
        Assert.AreEqual("Renamed", requests[1].Title);
        Assert.AreEqual(new PullRequest(2, "Fork", "hubot", true, "MERGED")
            { Repository = "github.com/example/parser", HeadBranch = "fix", HeadOwner = "hubot" }, requests[2]);
        var issue = store.LoadIssueDetails("github.com/example/parser", [1])[1];
        Assert.AreEqual("Same number", issue.Title);
        CollectionAssert.AreEqual(new[] { "bug", "docs" }, issue.Labels.ToArray());
        Assert.IsEmpty(store.LoadIssueDetails("github.com/example/docs", [1]));

        store.Forget(null, "github.com/example/parser");
        Assert.IsEmpty(store.LoadPullRequestDetails("github.com/example/parser", [1, 2]));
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
        store.Save(checkout, parser, DateTimeOffset.UnixEpoch);
        store.Save(null, docs, DateTimeOffset.UnixEpoch);

        store.Forget(checkout, "github.com/example/docs");

        Assert.IsNull(store.Load(checkout, null));
        Assert.IsNull(store.Load(null, "github.com/example/docs"));
    }

    [TestMethod]
    public void AnotherSchemaVersionIsAMissAndIsReplacedOnSave()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "cache.db");
        var docs = new ReviewWorkspace(Path.GetTempPath(), "", "github.com/example/docs", [], [], HasCheckout: false);
        using (var store = new MetadataCacheStore(path))
        {
            store.Save(null, docs, DateTimeOffset.UnixEpoch);
        }

        using (var raw = new WorkspaceCatalogStore(path))
        {
            raw.ExecuteForTesting("PRAGMA user_version = 7");
        }

        using var cache = new MetadataCacheStore(path);
        Assert.IsNull(cache.Load(null, "github.com/example/docs"));
        cache.Save(null, docs, DateTimeOffset.UnixEpoch);
        Assert.IsNotNull(cache.Load(null, "github.com/example/docs"));
    }
}