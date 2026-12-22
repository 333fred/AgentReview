using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Core.Tests;

[TestClass]
public sealed class ReviewStateStoreTests
{
    private static readonly GitHubRepositoryKey s_parser = new("github.com", 11);

    [TestMethod]
    public void ReviewStateRoundTripsPerPullRequestWithoutCreatingTheFileOnRead()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "review-state.db");
        using (var store = new ReviewStateStore(path))
        {
            Assert.AreSame(PullRequestReviewState.Empty, store.Load(s_parser, 42));
            Assert.IsFalse(File.Exists(path), "Reading state that was never written doesn't create the database.");

            store.SetSeenHead(s_parser, 42, "abc");
            store.SetViewed(new("GitHub.com", 11), 42, [("src/a.cs", "1"), ("src/b.cs", "2")]);
            store.SetViewed(s_parser, 42, [("src/a.cs", "3"), ("src/b.cs", null)]);
            store.SetViewed(s_parser, 43, [("src/a.cs", "9")]);
            store.SetSeenHead(s_parser, 42, "def");
        }

        using var reopened = new ReviewStateStore(path);
        var state = reopened.Load(new("GITHUB.COM", 11), 42);
        Assert.AreEqual("def", state.SeenHead);
        CollectionAssert.AreEquivalent(new Dictionary<string, string> { ["src/a.cs"] = "3" },
            state.ViewedFiles.ToDictionary(), "Hosts compare case-insensitively, and null clears a file.");
        var other = reopened.Load(s_parser, 43);
        Assert.IsNull(other.SeenHead);
        Assert.AreEqual("9", other.ViewedFiles["src/a.cs"]);
        Assert.AreEqual(0, reopened.Load(new("github.com", 12), 42).ViewedFiles.Count);
        Assert.AreEqual(0, reopened.Load(new("ghe.example.com", 11), 42).ViewedFiles.Count);
    }

    [TestMethod]
    public void StateKeyedByRepositoryNameIsDiscarded()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "review-state.db");
        using (var database = new SqliteDatabase(path, "review state"))
        {
            database.Connect(create: true);
            database.Exec("""
                CREATE TABLE pull_requests (id INTEGER PRIMARY KEY, repository TEXT NOT NULL, number INTEGER NOT NULL,
                    seen_head TEXT, checkout TEXT, UNIQUE (repository, number));
                CREATE TABLE viewed_files (pull_request INTEGER NOT NULL REFERENCES pull_requests (id) ON DELETE CASCADE,
                    path TEXT NOT NULL, fingerprint TEXT NOT NULL, PRIMARY KEY (pull_request, path));
                INSERT INTO pull_requests (repository, number, seen_head) VALUES ('github.com/example/parser', 7, 'old');
                PRAGMA user_version = 2;
                """);
        }

        using var store = new ReviewStateStore(path);
        Assert.AreSame(PullRequestReviewState.Empty, store.Load(s_parser, 7));
        Assert.AreEqual(0, store.LoadSeenHeads().Count);

        store.SetCheckout(s_parser, 7, @"D:\src\pr-7");
        store.SetCheckout(s_parser, 8, @"D:\src\pr-8");
        store.SetSeenHead(s_parser, 7, "new");
        Assert.AreEqual(@"D:\src\pr-7", store.Load(s_parser, 7).Checkout, "Recording a visit keeps the checkout.");
        store.SetCheckout(s_parser, 8, null);
        Assert.IsNull(store.Load(s_parser, 8).Checkout);
        Assert.AreEqual("new", store.LoadSeenHeads()[(s_parser, 7)]);
    }

    [TestMethod]
    public void ConcurrentStoresShareTheLatestWrites()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "review-state.db");
        using var first = new ReviewStateStore(path);
        using var second = new ReviewStateStore(path);
        first.SetViewed(s_parser, 1, [("a", "1")]);
        Assert.AreEqual("1", second.Load(s_parser, 1).ViewedFiles["a"]);
        second.SetViewed(s_parser, 1, [("b", "2")]);
        first.SetSeenHead(s_parser, 1, "head");
        var state = second.Load(s_parser, 1);
        Assert.AreEqual("head", state.SeenHead);
        Assert.HasCount(2, state.ViewedFiles);
    }
}