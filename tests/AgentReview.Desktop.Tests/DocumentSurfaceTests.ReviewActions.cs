using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AgentReview.Core;
using AgentReview.Desktop.Editor;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    /// <summary>A GraphQL call made through the fake GitHub CLI, with its body file read before it's deleted.</summary>
    private sealed record GraphQLCall(string Query, Dictionary<string, string> Variables, string? Body)
    {
        public static GraphQLCall? From(IReadOnlyList<string> args)
        {
            if (args is not ["api", "graphql", ..])
                return null;

            string query = "";
            string? body = null;
            var variables = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 4; i + 1 < args.Count; i += 2)
            {
                var (name, value) = (args[i + 1][..args[i + 1].IndexOf('=')], args[i + 1][(args[i + 1].IndexOf('=') + 1)..]);
                if (name == "query")
                    query = value;
                else if (name == "body" && value.StartsWith('@'))
                    body = File.ReadAllText(value[1..]);
                else
                    variables[name] = value;
            }

            return new(query, variables, body);
        }

        public bool Is(string mutation) => Query.Contains($"{mutation}(", StringComparison.Ordinal);
    }

    [TestMethod]
    public Task IssueCommentsReactionsEditsAndCloseWriteToGitHub() => s_session.Dispatch<bool>(async () =>
    {
        var writes = new List<GraphQLCall>();
        var comments = new List<string> { """{"id":"IC_1","viewerDidAuthor":true,"author":{"login":"dev"},"body":"Mine","createdAt":"2026-12-15T00:00:00Z"}""" };
        var failNextComment = true;
        var failState = false;
        var state = "OPEN";
        var service = FixtureService((_, program, args, _) =>
        {
            if (program == "gh" && args is ["issue", "view", "7", ..])
            {
                return Task.FromResult($$"""
                    {"number":7,"id":"I_7","title":"Rendering bug","author":{"login":"reporter"},"state":"{{state}}",
                     "body":"Broken.","comments":[{{string.Join(',', comments)}}]}
                    """);
            }

            if (GraphQLCall.From(args) is not { } call)
                return Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}"));

            if (call.Query.Contains("reactionGroups { content viewerHasReacted", StringComparison.Ordinal))
                return Task.FromResult("""{"data":{"nodes":[{"id":"I_7","reactionGroups":[{"content":"THUMBS_UP","viewerHasReacted":true,"reactors":{"totalCount":1}}]}]}}""");

            if (call.Is("addComment") && failNextComment)
            {
                failNextComment = false;
                return Task.FromException<string>(new CommandException("GraphQL: Something went wrong\nmore detail"));
            }

            if (call.Is("reopenIssue") && failState)
                return Task.FromException<string>(new CommandException("GraphQL: Could not reopen"));

            writes.Add(call);
            if (call.Is("closeIssue"))
                state = "CLOSED";
            if (call.Is("addComment"))
            {
                comments.Add($$"""{"id":"IC_{{comments.Count + 1}}","author":{"login":"dev"},"body":"{{call.Body}}","createdAt":"2026-12-16T00:00:00Z"}""");
                return Task.FromResult("""{"data":{"addComment":{"commentEdge":{"node":{"id":"IC_2"}}}}}""");
            }

            return Task.FromResult("""{"data":{"closeIssue":{"issue":{"id":"I_7"}}}}""");
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db")));
        try
        {
            await window.OpenIssueAsync(new Issue(7, "Rendering bug", "reporter", []) { Repository = RepoId("github.com/org/docs") });
            var content = window.FindControl<StackPanel>("IssueContent")!;
            var composer = await Find<DraftEditor>(content, box => box.Placeholder == "Leave a comment (Markdown)");
            composer.Text = "Thanks";
            Click(await FindButton(content, "Comment"));
            var error = await Find<SelectableTextBlock>(content, block => block.Classes.Contains("composer-error") && block.IsVisible);
            Assert.AreEqual("GraphQL: Something went wrong", error.Text);
            Assert.AreEqual("Thanks", composer.Text, "A failed write keeps the draft.");

            Click(await FindButton(content, "Comment"));
            await WaitFor(() => content.GetVisualDescendants().OfType<SelectableTextBlock>().Any(block => block.Inlines?.Text == "Thanks"));
            var posted = writes.Single(call => call.Is("addComment"));
            Assert.AreEqual("I_7", posted.Variables["subject"]);
            Assert.AreEqual("Thanks", posted.Body);
            Assert.AreEqual("", (await Find<DraftEditor>(content, box => box.Placeholder == "Leave a comment (Markdown)")).Text);

            var reaction = await Find<ToggleButton>(content, button => Equals(button.Content, "👍 1"));
            Assert.IsTrue(reaction.IsChecked);
            Click(reaction);
            await WaitFor(() => writes.Any(call => call.Is("removeReaction")));
            var removed = writes.Single(call => call.Is("removeReaction"));
            Assert.AreEqual(("I_7", "THUMBS_UP"), (removed.Variables["subject"], removed.Variables["content"]));

            Click(await FindButton(content, "Edit"));
            var edit = await Find<DraftEditor>(content, box => box.Placeholder == "Edit comment");
            Assert.AreEqual("Mine", edit.Text);
            KeyInput.Send(edit, "<Esc>:q");
            KeyInput.Send(edit, "<CR>");
            edit = await Find<DraftEditor>(content, box => box.Placeholder == "Edit comment");
            Assert.AreEqual("Mine", edit.Text, ":q keeps a draft with text open.");
            KeyInput.Send(edit, ":q!<CR>");
            await WaitFor(() => !content.GetVisualDescendants().OfType<DraftEditor>().Any(box => box.Placeholder == "Edit comment"));
            Assert.IsFalse(writes.Any(call => call.Is("updateIssueComment")), ":q! cancels without saving.");

            Click(await FindButton(content, "Edit"));
            edit = await Find<DraftEditor>(content, box => box.Placeholder == "Edit comment");
            KeyInput.Send(edit, "<Esc><Esc>");
            await WaitFor(() => !content.GetVisualDescendants().OfType<DraftEditor>().Any(box => box.Placeholder == "Edit comment"));
            Assert.IsFalse(writes.Any(call => call.Is("updateIssueComment")), "Esc in Normal mode cancels without saving.");

            Click(await FindButton(content, "Edit"));
            edit = await Find<DraftEditor>(content, box => box.Placeholder == "Edit comment");
            edit.Text = "Mine, edited";
            KeyInput.Send(edit, "<C-s>");
            await WaitFor(() => writes.Any(call => call.Is("updateIssueComment")));
            var updated = writes.Single(call => call.Is("updateIssueComment"));
            Assert.AreEqual(("IC_1", "Mine, edited"), (updated.Variables["id"], updated.Body));

            var delete = await FindButton(content, "Delete");
            Click(delete);
            Assert.AreEqual("Confirm delete", delete.Content, "Deleting asks for confirmation first.");
            Assert.IsFalse(writes.Any(call => call.Is("deleteIssueComment")));
            Click(delete);
            await WaitFor(() => writes.Any(call => call.Is("deleteIssueComment")));

            Click(await FindButton(content, "Close as completed"));
            await WaitFor(() => writes.Any(call => call.Is("closeIssue")));
            var closed = writes.Single(call => call.Is("closeIssue"));
            Assert.AreEqual(("I_7", "COMPLETED"), (closed.Variables["issue"], closed.Variables["reason"]));
            Assert.AreEqual(1, writes.Count(call => call.Is("addComment")), "Closing without text posts no comment.");

            failState = true;
            var reopen = await FindButton(content, "Reopen");
            composer = await Find<DraftEditor>(content, box => box.Placeholder == "Leave a comment (Markdown)");
            composer.Text = "Reopening note";
            Click(reopen);
            Click(reopen);
            var status = window.FindControl<TextBlock>("Status")!;
            await WaitFor(() => status.Text?.StartsWith("Your comment was posted", StringComparison.Ordinal) == true);
            Assert.AreEqual(1, writes.Count(call => call.Is("addComment") && call.Body == "Reopening note"),
                "A second click while writing, or a failed state change, doesn't post the comment again.");
            Assert.AreEqual("", (await Find<DraftEditor>(content, box => box.Placeholder == "Leave a comment (Markdown)")).Text);
        }
        finally
        {
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DiffCommentStartsReviewAndOverviewSubmitsIt() => s_session.Dispatch<bool>(async () =>
    {
        var head = new string('b', 40);
        var writes = new List<GraphQLCall>();
        var pending = "";
        var service = FixtureService((_, program, args, _) =>
        {
            if (GraphQLCall.From(args) is { } call)
            {
                if (call.Query.Contains("reviews(states: PENDING", StringComparison.Ordinal))
                    return Task.FromResult("""{"data":{"repository":{"pullRequest":{"reviews":{"nodes":[""" + pending + "]}}}}}");
                if (call.Query.Contains("reviewThreads(first: 100", StringComparison.Ordinal))
                    return Task.FromResult("""{"data":{"repository":{"pullRequest":{"reviewThreads":{"pageInfo":{"hasNextPage":false},"nodes":[]}}}}}""");
                if (call.Query.Contains("reactionGroups { content viewerHasReacted", StringComparison.Ordinal))
                    return Task.FromResult("""{"data":{"nodes":[]}}""");

                writes.Add(call);
                if (call.Is("addPullRequestReview"))
                {
                    pending = """{"id":"PRR_9","viewerDidAuthor":true,"comments":{"totalCount":0}}""";
                    return Task.FromResult("""{"data":{"addPullRequestReview":{"pullRequestReview":{"id":"PRR_9"}}}}""");
                }

                if (call.Is("addPullRequestReviewThread"))
                {
                    pending = """{"id":"PRR_9","viewerDidAuthor":true,"comments":{"totalCount":1}}""";
                    return Task.FromResult("""{"data":{"addPullRequestReviewThread":{"thread":{"id":"PRRT_1"}}}}""");
                }

                return Task.FromResult("""{"data":{"submitPullRequestReview":{"pullRequestReview":{"id":"PRR_9"}}}}""");
            }

            return (program, args) switch
            {
                ("gh", ["pr", "view", "42", ..]) => Task.FromResult($$"""
                    {"id":"PR_42","baseRefOid":"{{new string('a', 40)}}","headRefOid":"{{head}}","baseRefName":"main",
                     "headRefName":"topic","state":"OPEN","body":"Fix."}
                    """),
                ("gh", ["pr", "diff", "42", ..]) => Task.FromResult("""
                    diff --git a/src/app.txt b/src/app.txt
                    index 1111111..2222222 100644
                    --- a/src/app.txt
                    +++ b/src/app.txt
                    @@ -1,3 +1,3 @@
                     one
                    -old
                    +new
                     three
                    """),
                ("gh", ["api", "--hostname", "github.com", "user", "--jq", ".login"]) => Task.FromResult("dev"),
                _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
            };
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db")));
        try
        {
            await window.OpenPullRequestAsync(new("checkout", "origin", RepoId("github.com/org/main"), [], []),
                new(42, "Fix the build", "author", false));
            var overview = window.FindControl<ReviewOverviewView>("ReviewOverview")!.FindControl<StackPanel>("TimelineItems")!;
            await FindButton(overview, "Approve");
            var browser = window.FindControl<ListBox>("ReviewFiles")!;
            browser.SelectedIndex = browser.Items.Cast<ReviewBrowserItem>().ToList().FindIndex(item => item.Path == "src/app.txt");
            browser.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            var diff = window.FindControl<DocumentSurface>("Diff")!;
            await WaitFor(() => diff.Blocks.SingleOrDefault() is DiffBlock);
            var block = (DiffBlock)diff.Blocks.Single();
            var row = block.Lines.ToList().FindIndex(line => line.RightNumber == 2);
            diff.RestoreCursor((0, row));
            KeyInput.Route(window, diff, "\\ca");

            // The composer opens inline, under the commented line.
            var pane = diff;
            Assert.AreEqual(1, block.Annotations.Count);
            Assert.AreEqual(2, block.Annotations[0].Line);
            Assert.IsTrue(pane.GetVisualDescendants().OfType<SelectableTextBlock>().Any(text => text.Text == "Comment on src/app.txt, line 2"));
            var commentBox = await Find<DraftEditor>(pane, box => box.Placeholder == "Write a review comment (Markdown)");
            commentBox.Text = "Why?";
            commentBox.Select(4, 4);
            Click(await FindButton(pane, "± Suggest change"));
            Assert.AreEqual("Why?\n```suggestion\nnew\n```\n", commentBox.Text, "The suggestion starts from the commented line.");
            Click(await FindButton(pane, "Start a review"));
            await WaitFor(() => writes.Any(call => call.Is("addPullRequestReviewThread")));
            var start = writes.Single(call => call.Is("addPullRequestReview"));
            Assert.AreEqual(("PR_42", head), (start.Variables["pr"], start.Variables["commit"]));
            var thread = writes.Single(call => call.Is("addPullRequestReviewThread"));
            Assert.AreEqual(("PRR_9", "src/app.txt", "2", "Why?\n```suggestion\nnew\n```\n"),
                (thread.Variables["review"], thread.Variables["path"], thread.Variables["line"], thread.Body));
            StringAssert.Contains(thread.Query, "side: RIGHT");
            await WaitFor(() => window.FindControl<TextBlock>("PendingReviewText")!.Text == "Pending review · 1 unpublished comment");
            Assert.IsTrue(window.FindControl<StackPanel>("PendingReviewBar")!.IsVisible);

            browser.SelectedIndex = 0;
            browser.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Assert.IsTrue(overview.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Any(text => text.Text == "Your pending review has 1 comment. Submitting it publishes the comment."));
            (await Find<DraftEditor>(overview, box => box.Placeholder?.StartsWith("Review summary", StringComparison.Ordinal) == true)).Text = "Ship it";
            Click(await FindButton(overview, "Approve"));
            await WaitFor(() => writes.Any(call => call.Is("submitPullRequestReview")));
            var submit = writes.Single(call => call.Is("submitPullRequestReview"));
            Assert.AreEqual(("PRR_9", "APPROVE", "Ship it"), (submit.Variables["review"], submit.Variables["event"], submit.Body));
        }
        finally
        {
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task OverviewDraftsFollowTheRepositoryIdNotItsName() => s_session.Dispatch<bool>(async () =>
    {
        var id = RepoId("github.com/org/drafted");
        var number = id.Split('/')[1];
        var service = FixtureService((_, program, args, _) =>
        {
            if (GraphQLCall.From(args) is { } call)
            {
                if (call.Query.Contains("reviews(states: PENDING", StringComparison.Ordinal))
                    return Task.FromResult("""{"data":{"repository":{"pullRequest":{"reviews":{"nodes":[]}}}}}""");
                if (call.Query.Contains("reviewThreads(first: 100", StringComparison.Ordinal))
                    return Task.FromResult("""{"data":{"repository":{"pullRequest":{"reviewThreads":{"pageInfo":{"hasNextPage":false},"nodes":[]}}}}}""");
                if (call.Query.Contains("reactionGroups { content viewerHasReacted", StringComparison.Ordinal))
                    return Task.FromResult("""{"data":{"nodes":[]}}""");
            }

            return (program, args) switch
            {
                ("gh", ["pr", "view", "42", ..]) => Task.FromResult($$"""
                    {"id":"PR_42","number":42,"title":"Fix the build","author":{"login":"author"},"isDraft":false,
                     "baseRefOid":"{{new string('a', 40)}}","headRefOid":"{{new string('b', 40)}}",
                     "baseRefName":"main","headRefName":"topic","state":"OPEN","body":"Fix.","closingIssuesReferences":[]}
                    """),
                ("gh", ["pr", "diff", "42", ..]) => Task.FromResult(""),
                ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
                ("gh", ["api", "--hostname", "github.com", "repos/org/drafted/issues/42"]) =>
                    Task.FromResult("""{"number":42,"title":"Fix the build","pull_request":{}}"""),
                ("gh", ["api", "--hostname", "github.com", "user", "--jq", ".login"]) => Task.FromResult("dev"),
                _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
            };
        }, (endpoint, _) => endpoint == "repos/org/renamed"
            ? Task.FromResult($$"""{"id":{{number}},"full_name":"org/renamed"}""")
            : null);
        var store = new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db"));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Drafts",
            [WorkspaceItem.ForRepository(id), WorkspaceItem.ForPullRequest(id, 42)]);
        store.Load();
        store.Save(new([new(id, "org", "drafted")], [workspace]));
        var window = new ReviewWindow(null, service, store) { Width = 1200, Height = 800 };
        var overview = window.FindControl<ReviewOverviewView>("ReviewOverview")!;
        var request = new PullRequest(42, "Fix the build", "author", false) { Repository = id };
        try
        {
            window.Show();
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Drafts");
            await window.OpenPullRequestAsync(new("checkout", "origin", id, [], []), request);
            (await Composer("Leave a comment (Markdown)")).Text = "Comment draft";
            (await Composer("Review summary")).Text = "Summary draft";

            var renamed = await window.AddReferenceAsync(workspace.Id, "org/renamed#42", CancellationToken.None);
            StringAssert.Contains(renamed.Message, "already in Drafts");
            await window.OpenPullRequestAsync(new("checkout", "origin", id, [], []), request);
            await WaitFor(() => overview.FindControl<SelectableTextBlock>("RepositoryText")!.Text == "github.com/org/renamed");
            Assert.AreEqual("Comment draft", (await Composer("Leave a comment (Markdown)")).Text, "A rename keeps the drafts.");
            Assert.AreEqual("Summary draft", (await Composer("Review summary")).Text);
        }
        finally
        {
            window.Close();
        }

        return true;

        Task<DraftEditor> Composer(string placeholder) =>
            Find<DraftEditor>(overview, box => box.Placeholder?.StartsWith(placeholder, StringComparison.Ordinal) == true);
    }, TestContext.CancellationToken);
    [TestMethod]
    public Task RebuiltReviewCommentStaysLockedDuringPost() => s_session.Dispatch(async Task<bool> () =>
    {
        var firstPost = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var posts = 0;
        var service = FixtureService((_, program, args, _) =>
        {
            if (GraphQLCall.From(args) is { } call)
            {
                if (call.Query.Contains("reviews(states: PENDING", StringComparison.Ordinal))
                    return Task.FromResult("""{"data":{"repository":{"pullRequest":{"reviews":{"nodes":[]}}}}}""");
                if (call.Query.Contains("reviewThreads(first: 100", StringComparison.Ordinal))
                    return Task.FromResult("""{"data":{"repository":{"pullRequest":{"reviewThreads":{"pageInfo":{"hasNextPage":false},"nodes":[]}}}}}""");
                if (call.Query.Contains("reactionGroups { content viewerHasReacted", StringComparison.Ordinal))
                    return Task.FromResult("""{"data":{"nodes":[]}}""");
                if (call.Is("addPullRequestReview"))
                    return ++posts == 1 ? firstPost.Task
                        : Task.FromResult("""{"data":{"addPullRequestReview":{"pullRequestReview":{"id":"PRR_9"}}}}""");
            }

            return (program, args) switch
            {
                ("gh", ["pr", "view", "42", ..]) => Task.FromResult($$"""
                    {"id":"PR_42","baseRefOid":"{{new string('a', 40)}}","headRefOid":"{{new string('b', 40)}}",
                     "baseRefName":"main","headRefName":"topic","state":"OPEN","body":"Fix."}
                    """),
                ("gh", ["pr", "diff", "42", ..]) => Task.FromResult("""
                    diff --git a/app.txt b/app.txt
                    index 1111111..2222222 100644
                    --- a/app.txt
                    +++ b/app.txt
                    @@ -1 +1 @@
                    -old
                    +new
                    diff --git a/other.txt b/other.txt
                    index 3333333..4444444 100644
                    --- a/other.txt
                    +++ b/other.txt
                    @@ -1 +1 @@
                    -before
                    +after
                    """),
                ("gh", ["api", "--hostname", "github.com", "user", "--jq", ".login"]) => Task.FromResult("dev"),
                _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
            };
        });
        var store = new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db"));
        store.Save(store.Load().AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review test", [])));
        var window = new ReviewWindow(null, service, store) { Width = 1200, Height = 800 };
        var browser = window.FindControl<ListBox>("ReviewFiles")!;
        var diff = window.FindControl<DocumentSurface>("Diff")!;
        Task<DraftEditor> Composer() => Find<DraftEditor>(diff, box => box.Placeholder == "Write a review comment (Markdown)");
        void OpenFile(string path)
        {
            browser.SelectedItem = browser.Items.Cast<ReviewBrowserItem>().Single(item => item.Path == path);
            browser.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        }

        try
        {
            window.Show();
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await window.OpenPullRequestAsync(new("checkout", "origin", RepoId("github.com/org/main"), [], []),
                new(42, "Fix the build", "author", false));
            var overview = window.FindControl<ReviewOverviewView>("ReviewOverview")!.FindControl<StackPanel>("TimelineItems")!;
            await FindButton(overview, "Approve");
            OpenFile("app.txt");
            await WaitFor(() => diff.Blocks.SingleOrDefault() is DiffBlock);
            KeyInput.Route(window, diff, "\\ca");
            var original = await Composer();
            original.Text = "Why?";
            Click(await FindButton(diff, "Comment now"));
            await WaitFor(() => posts == 1);

            OpenFile("other.txt");
            Assert.AreEqual("other.txt", diff.Blocks.Single().Title);
            OpenFile("app.txt");
            var rebuilt = await Composer();
            Assert.AreNotSame(original, rebuilt);
            Assert.AreEqual("Why?", rebuilt.Text);
            Assert.IsTrue(rebuilt.IsReadOnly, "The rebuilt draft must stay read-only during its write.");
            Assert.IsTrue(diff.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Any(text => text.IsVisible && text.Text == "Posting…"));
            var send = await Find<Button>(diff, button => Equals(button.Content, "Comment now"));
            Assert.IsFalse(send.IsEnabled);
            Assert.IsFalse((await Find<Button>(diff, button => Equals(button.Content, "Cancel"))).IsEnabled);
            Click(send);
            KeyInput.Send(rebuilt, "<C-CR>");
            Assert.AreEqual(1, posts);

            firstPost.SetException(new CommandException("Could not post the comment."));
            await WaitFor(() => !rebuilt.IsReadOnly && send.IsEnabled);
            Assert.AreEqual("Why?", rebuilt.Text);
            Assert.IsFalse(diff.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Any(text => text.IsVisible && text.Text == "Posting…"));
            Assert.IsTrue(diff.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Any(text => text.IsVisible && text.Text == "Could not post the comment."));
            Click(send);
            await WaitFor(() => posts == 2 && !diff.GetVisualDescendants().OfType<DraftEditor>().Any());
        }
        finally
        {
            firstPost.TrySetException(new CommandException("Could not post the comment."));
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public void CommentTargetsAnchorInsideHunksAndFallBackToFileCommentsOutside()
    {
        var lines = Enumerable.Range(1, 20).Select(i => new ProjectedDiffLine($"l{i}", i == 10 ? "changed" : $"l{i}", i, i,
            i == 10 ? DiffKind.Removed : DiffKind.Context, i == 10 ? DiffKind.Added : DiffKind.Context)).ToList();
        var block = new DiffBlock("src/a b.cs", lines, ["diff --git a/src/a b.cs b/src/a b.cs", "--- a/src/a b.cs", "+++ b/src/a b.cs"]);

        var range = ReviewCommentTarget.From(block, 7, 9, side: null);
        Assert.AreEqual(new ReviewAnchor("src/a b.cs", 10, 8), range.Anchor);
        Assert.AreEqual("Comment on src/a b.cs, lines 8–10", range.Description);

        var removed = ReviewCommentTarget.From(block, 9, 9, side: 0);
        Assert.AreEqual(new ReviewAnchor("src/a b.cs", 10, null, LeftSide: true), removed.Anchor);

        var outside = ReviewCommentTarget.From(block, 17, 18, side: null);
        Assert.IsFalse(outside.InDiff);
        Assert.IsTrue(outside.Anchor.IsFileLevel);
        Assert.AreEqual("https://github.com/org/main/blob/head/src/a%20b.cs#L18-L19", outside.Reference("github.com/org/main", "head"));
        var outsideRemoved = ReviewCommentTarget.From(block, 17, 17, side: 0);
        Assert.IsTrue(outsideRemoved.Anchor.LeftSide);
        Assert.AreEqual("On removed lines L18 of `src/a b.cs`:", outsideRemoved.Reference("github.com/org/main", "head"));
    }

    [TestMethod]
    public void CommentTargetsOnUncommittedChangesAnchorToTheHeadOrRefuse()
    {
        var baseLines = Enumerable.Range(1, 20).Select(i => $"l{i}").ToArray();
        var head = baseLines.Select((line, i) => i == 9 ? "changed" : line).ToArray();
        string[] local = ["new", .. head];
        var headDiff = LineDiff.Rows(baseLines, head);
        var block = new DiffBlock("a.cs", LineDiff.Rows(baseLines, local), ["diff --git a/a.cs b/a.cs", "--- a/a.cs", "+++ b/a.cs"])
        {
            Anchors = new HeadAnchors(head, local, headDiff),
        };
        int Row(int localLine) => block.Lines.ToList().FindIndex(line => line.RightNumber == localLine);

        var added = ReviewCommentTarget.From(block, Row(1), Row(1), side: 1);
        StringAssert.Contains(added.Refusal, "uncommitted changes");

        var changed = ReviewCommentTarget.From(block, Row(11), Row(11), side: 1);
        Assert.IsNull(changed.Refusal);
        Assert.AreEqual(new ReviewAnchor("a.cs", 10, null, false), changed.Anchor);
        Assert.AreEqual("Comment on a.cs, line 10 at the pull request head", changed.Description);
        CollectionAssert.AreEqual(new[] { "changed" }, ReviewCommentTarget.HeadLines(block, 10, 10)!.ToArray());

        var outside = ReviewCommentTarget.From(block, Row(20), Row(20), side: 1);
        Assert.IsFalse(outside.InDiff, "Head line 19 is outside the pull request's hunks.");
        Assert.AreEqual(19, outside.Line);
        Assert.AreEqual(11, block.Anchors.ToLocal(10));
        Assert.IsNull(block.Anchors.ToHead(1));

        string[] removed = [.. head.Take(10), .. head.Skip(11)];
        var gap = new DiffBlock("a.cs", LineDiff.Rows(baseLines, removed), ["diff --git a/a.cs b/a.cs", "--- a/a.cs", "+++ b/a.cs"])
        {
            Anchors = new HeadAnchors(head, removed, headDiff),
        };
        var rows = gap.Lines.ToList();
        var spanning = ReviewCommentTarget.From(gap, rows.FindIndex(line => line.RightNumber == 10),
            rows.FindIndex(line => line.RightNumber == 11), side: 1);
        StringAssert.Contains(spanning.Refusal, "removed", "Head line 11 was deleted locally, so 10–12 isn't what was selected.");

        gap.Anchors = new HeadAnchors(head, null, headDiff, unavailable: "Reload the pull request.");
        StringAssert.Contains(ReviewCommentTarget.From(gap, 0, 0, side: 0).Refusal, "Reload");
    }

    [TestMethod]
    public Task SuggestedChangesRenderAsReplacementsOfTheCommentedLines() => s_session.Dispatch<bool>(() =>
    {
        static string[] Sides(StackPanel content) => content.GetVisualDescendants().OfType<Border>()
            .Where(border => border.Classes.Contains("markdown-suggestion-lines"))
            .Select(border => $"{border.Classes.Last()}:{((SelectableTextBlock)border.Child!).Text}").ToArray();

        var markdown = "Try this:\n\n```suggestion\nvar total = a + b;\nreturn total;\n```";
        CollectionAssert.AreEqual(new[] { "removed:- return a+b;", "added:+ var total = a + b;\n+ return total;" },
            Sides(MarkdownContent.Render(markdown, suggestionBase: ["return a+b;"])));
        CollectionAssert.AreEqual(new[] { "added:+ var total = a + b;\n+ return total;" }, Sides(MarkdownContent.Render(markdown)),
            "Without the commented lines, only the replacement is shown.");
        CollectionAssert.AreEqual(new[] { "removed:- return a+b;" },
            Sides(MarkdownContent.Render("```suggestion\n```", suggestionBase: ["return a+b;"])), "An empty suggestion deletes the lines.");

        var block = new DiffBlock("a.cs", [new("x", "y", 4, 4, DiffKind.Removed, DiffKind.Added), new("z", "z", 5, 5, DiffKind.Context, DiffKind.Context)], []);
        CollectionAssert.AreEqual(new[] { "y", "z" }, ReviewCommentTarget.HeadLines(block, 4, 5)!.ToArray());
        Assert.IsNull(ReviewCommentTarget.HeadLines(block, 4, 6), "Lines missing from the diff can't be suggested against.");
        return Task.FromResult(true);
    }, TestContext.CancellationToken);

    private static void Click(Control control) => control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static Task<Button> FindButton(Control root, string label) =>
        Find<Button>(root, button => Equals(button.Content, label) && button.IsEffectivelyEnabled);

    private static async Task<T> Find<T>(Control root, Func<T, bool> match) where T : Control
    {
        T? found = null;
        await WaitFor(() => (found = root.GetVisualDescendants().OfType<T>().FirstOrDefault(match)) is not null);
        return found!;
    }
}
