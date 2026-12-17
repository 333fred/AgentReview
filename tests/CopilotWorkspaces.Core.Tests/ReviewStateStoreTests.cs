using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CopilotWorkspaces.Core.Tests;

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
            Assert.AreSame(PullRequestReviewState.Empty, store.Load("github.com/example/parser", 42));
            Assert.IsFalse(File.Exists(path), "Reading state that was never written doesn't create the database.");

            store.SetSeenHead("github.com/example/parser", 42, "abc");
            store.SetViewed("github.com/Example/Parser", 42, [("src/a.cs", "1"), ("src/b.cs", "2")]);
            store.SetViewed("github.com/example/parser", 42, [("src/a.cs", "3"), ("src/b.cs", null)]);
            store.SetViewed("github.com/example/parser", 43, [("src/a.cs", "9")]);
            store.SetSeenHead("github.com/example/parser", 42, "def");
        }

        using var reopened = new ReviewStateStore(path);
        var state = reopened.Load("GitHub.com/example/parser", 42);
        Assert.AreEqual("def", state.SeenHead);
        CollectionAssert.AreEquivalent(new Dictionary<string, string> { ["src/a.cs"] = "3" },
            state.ViewedFiles.ToDictionary(), "Repository names compare case-insensitively, and null clears a file.");
        var other = reopened.Load("github.com/example/parser", 43);
        Assert.IsNull(other.SeenHead);
        Assert.AreEqual("9", other.ViewedFiles["src/a.cs"]);
        Assert.AreEqual(0, reopened.Load("github.com/example/docs", 42).ViewedFiles.Count);
    }

    [TestMethod]
    public void CheckoutsAreRememberedAndVersionOneDatabasesUpgradeOnRead()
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
        var upgraded = store.Load("github.com/example/parser", 7);
        Assert.AreEqual("old", upgraded.SeenHead);
        Assert.IsNull(upgraded.Checkout);

        store.SetCheckout("github.com/example/parser", 7, @"D:\src\pr-7");
        store.SetCheckout("github.com/example/parser", 8, @"D:\src\pr-8");
        Assert.AreEqual(@"D:\src\pr-7", store.Load("github.com/example/parser", 7).Checkout);
        Assert.AreEqual("old", store.Load("github.com/example/parser", 7).SeenHead, "Remembering a checkout keeps the visit.");
        store.SetCheckout("github.com/example/parser", 8, null);
        Assert.IsNull(store.Load("github.com/example/parser", 8).Checkout);
    }

    [TestMethod]
    public void ConcurrentStoresShareTheLatestWrites()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "review-state.db");
        using var first = new ReviewStateStore(path);
        using var second = new ReviewStateStore(path);
        first.SetViewed("github.com/example/parser", 1, [("a", "1")]);
        Assert.AreEqual("1", second.Load("github.com/example/parser", 1).ViewedFiles["a"]);
        second.SetViewed("github.com/example/parser", 1, [("b", "2")]);
        first.SetSeenHead("github.com/example/parser", 1, "head");
        var state = second.Load("github.com/example/parser", 1);
        Assert.AreEqual("head", state.SeenHead);
        Assert.HasCount(2, state.ViewedFiles);
    }
}
