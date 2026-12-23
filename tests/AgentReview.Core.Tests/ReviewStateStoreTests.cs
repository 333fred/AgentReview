using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Core.Tests;

[TestClass]
public sealed class ReviewStateStoreTests
{
    [TestMethod]
    public void ReviewStateRoundTripsPerPullRequestWithoutCreatingTheFileOnRead()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "review-state.db");
        using (var store = new ReviewStateStore(path))
        {
            Assert.AreSame(PullRequestReviewState.Empty, store.Load("github.com/1", 42));
            Assert.IsFalse(File.Exists(path), "Reading state that was never written doesn't create the database.");

            store.SetSeenHead("github.com/1", 42, "abc");
            store.SetViewed("github.com/1", 42, [("src/a.cs", "1"), ("src/b.cs", "2")]);
            store.SetViewed("github.com/1", 42, [("src/a.cs", "3"), ("src/b.cs", null)]);
            store.SetViewed("github.com/1", 43, [("src/a.cs", "9")]);
            store.SetSeenHead("github.com/1", 42, "def");
        }

        using var reopened = new ReviewStateStore(path);
        var state = reopened.Load("github.com/1", 42);
        Assert.AreEqual("def", state.SeenHead);
        CollectionAssert.AreEquivalent(new Dictionary<string, string> { ["src/a.cs"] = "3" },
            state.ViewedFiles.ToDictionary(), "Null clears a file.");
        var other = reopened.Load("github.com/1", 43);
        Assert.IsNull(other.SeenHead);
        Assert.AreEqual("9", other.ViewedFiles["src/a.cs"]);
        Assert.AreEqual(0, reopened.Load("github.com/2", 42).ViewedFiles.Count);
    }

    [TestMethod]
    public void CheckoutsAreRememberedAndOldStoresAreDiscarded()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "review-state.db");
        using (var database = new SqliteDatabase(path, "review state"))
        {
            database.Connect(create: true);
            database.Exec("""
                CREATE TABLE pull_requests (id INTEGER PRIMARY KEY, repository TEXT NOT NULL, number INTEGER NOT NULL,
                    seen_head TEXT, UNIQUE (repository, number));
                CREATE TABLE viewed_files (pull_request INTEGER NOT NULL REFERENCES pull_requests (id) ON DELETE CASCADE,
                    path TEXT NOT NULL, fingerprint TEXT NOT NULL, PRIMARY KEY (pull_request, path));
                INSERT INTO pull_requests (repository, number, seen_head) VALUES ('github.com/example/parser', 7, 'old');
                PRAGMA user_version = 1;
                """);
        }

        using var store = new ReviewStateStore(path);
        var upgraded = store.Load("github.com/1", 7);
        Assert.IsNull(upgraded.SeenHead);
        Assert.IsNull(upgraded.Checkout);

        store.SetSeenHead("github.com/1", 7, "new");
        store.SetCheckout("github.com/1", 7, @"D:\src\pr-7");
        store.SetCheckout("github.com/1", 8, @"D:\src\pr-8");
        Assert.AreEqual(@"D:\src\pr-7", store.Load("github.com/1", 7).Checkout);
        Assert.AreEqual("new", store.Load("github.com/1", 7).SeenHead, "Remembering a checkout keeps the visit.");
        store.SetCheckout("github.com/1", 8, null);
        Assert.IsNull(store.Load("github.com/1", 8).Checkout);
    }

    [TestMethod]
    public void ConcurrentStoresShareTheLatestWrites()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "review-state.db");
        using var first = new ReviewStateStore(path);
        using var second = new ReviewStateStore(path);
        first.SetViewed("github.com/1", 1, [("a", "1")]);
        Assert.AreEqual("1", second.Load("github.com/1", 1).ViewedFiles["a"]);
        second.SetViewed("github.com/1", 1, [("b", "2")]);
        first.SetSeenHead("github.com/1", 1, "head");
        var state = second.Load("github.com/1", 1);
        Assert.AreEqual("head", state.SeenHead);
        Assert.HasCount(2, state.ViewedFiles);
    }
}
