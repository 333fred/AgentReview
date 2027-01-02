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
            Assert.AreSame(PullRequestReviewState.Empty, store.Load("github.com/101", 42));
            Assert.IsFalse(File.Exists(path), "Reading state that was never written doesn't create the database.");

            store.SetSeenHead("github.com/101", 42, "abc");
            store.SetViewed("GitHub.com/101", 42, [("src/a.cs", "1"), ("src/b.cs", "2")]);
            store.SetViewed("github.com/101", 42, [("src/a.cs", "3"), ("src/b.cs", null)]);
            store.SetViewed("github.com/101", 43, [("src/a.cs", "9")]);
            store.SetSeenHead("github.com/101", 42, "def");
        }

        using var reopened = new ReviewStateStore(path);
        var state = reopened.Load("GitHub.com/101", 42);
        Assert.AreEqual("def", state.SeenHead);
        CollectionAssert.AreEquivalent(new Dictionary<string, string> { ["src/a.cs"] = "3" },
            state.ViewedFiles.ToDictionary(), "Host names compare case-insensitively, and null clears a file.");
        var other = reopened.Load("github.com/101", 43);
        Assert.IsNull(other.SeenHead);
        Assert.AreEqual("9", other.ViewedFiles["src/a.cs"]);
        Assert.AreEqual(0, reopened.Load("github.com/202", 42).ViewedFiles.Count);
    }

    [TestMethod]
    public void BaseFormatReviewStateKeepsGitHubDotComAndLeavesOtherRowsAlone()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "review-state.db");
        using (var store = new ReviewStateStore(path))
            store.SetSeenHead("github.com/42", 7, "abc");
        using (var database = new SqliteDatabase(path, "review state"))
        {
            database.Connect(create: false);
            database.Exec("INSERT INTO pull_requests (repository, number, seen_head) VALUES ('ghe.example.com/42', 7, 'foreign')");
        }

        using (var store = new ReviewStateStore(path))
        {
            Assert.AreEqual("abc", store.Load("github.com/42", 7).SeenHead);
            store.SetViewed("github.com/42", 7, [("src/a.cs", "1")]);
            Assert.ThrowsExactly<ArgumentException>(() => store.Load("ghe.example.com/42", 7));
            Assert.ThrowsExactly<ArgumentException>(() => store.SetSeenHead("ghe.example.com/42", 7, "x"));
            Assert.ThrowsExactly<ArgumentException>(() => store.Load("GITHUB.COM/042", 7));
        }

        using var reopened = new ReviewStateStore(path);
        var state = reopened.Load("github.com/42", 7);
        Assert.AreEqual(("abc", "1"), (state.SeenHead, state.ViewedFiles["src/a.cs"]));
        var heads = reopened.LoadSeenHeads();
        Assert.AreEqual("foreign", heads[("ghe.example.com/42", 7)], "Another host's row isn't rewritten.");
        Assert.AreEqual("abc", heads[("github.com/42", 7)]);
    }

    [TestMethod]
    public void CheckoutsAreRememberedAfterAnOldDatabaseIsDiscarded()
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
        var state = store.Load("github.com/101", 7);
        Assert.IsNull(state.SeenHead);
        Assert.IsNull(state.Checkout);

        store.SetSeenHead("github.com/101", 7, "new");
        store.SetCheckout("github.com/101", 7, @"D:\src\pr-7");
        store.SetCheckout("github.com/101", 8, @"D:\src\pr-8");
        Assert.AreEqual(@"D:\src\pr-7", store.Load("github.com/101", 7).Checkout);
        Assert.AreEqual("new", store.Load("github.com/101", 7).SeenHead);
        store.SetCheckout("github.com/101", 8, null);
        Assert.IsNull(store.Load("github.com/101", 8).Checkout);
    }

    [TestMethod]
    public void ConcurrentStoresShareTheLatestWrites()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "review-state.db");
        using var first = new ReviewStateStore(path);
        using var second = new ReviewStateStore(path);
        first.SetViewed("github.com/101", 1, [("a", "1")]);
        Assert.AreEqual("1", second.Load("github.com/101", 1).ViewedFiles["a"]);
        second.SetViewed("github.com/101", 1, [("b", "2")]);
        first.SetSeenHead("github.com/101", 1, "head");
        var state = second.Load("github.com/101", 1);
        Assert.AreEqual("head", state.SeenHead);
        Assert.HasCount(2, state.ViewedFiles);
    }
}
