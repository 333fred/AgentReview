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
