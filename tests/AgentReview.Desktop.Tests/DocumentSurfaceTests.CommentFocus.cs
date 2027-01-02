using System.Collections.Concurrent;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AgentReview.Core;
using AgentReview.Core.Editing;
using AgentReview.Desktop.Editor;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    /// <summary>
    /// A pull request whose commented lines sit below deleted lines, so a diff row's index differs from both its line
    /// numbers, with one open thread to resolve.
    /// </summary>
    private sealed class CommentFocusGitHub
    {
        public string? PendingId;
        public bool FailDetails;
        public readonly ConcurrentQueue<GraphQLCall> Writes = [];
        private readonly ConcurrentDictionary<string, (TaskCompletionSource Entered, TaskCompletionSource Release)> _holds = new();
        private bool _resolved;

        /// <summary>Holds the next <paramref name="step"/> (details, load, start, thread, or comment) until released.</summary>
        public (Task Entered, TaskCompletionSource Release) Hold(string step)
        {
            var hold = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            _holds[step] = hold;
            return (hold.Item1.Task, hold.Item2);
        }

        public GraphQLCall[] Written(string mutation) => Writes.Where(call => call.Is(mutation)
            && (mutation != "addPullRequestReview" || !call.Query.Contains("event: COMMENT", StringComparison.Ordinal))).ToArray();

        private async Task Step(string step)
        {
            if (_holds.TryRemove(step, out var hold))
            {
                hold.Entered.SetResult();
                await hold.Release.Task;
            }
        }

        public ReviewService Service() => FixtureService(async (_, program, args, _) =>
        {
            if (GraphQLCall.From(args) is { } call)
            {
                if (call.Query.Contains("reviews(states: PENDING", StringComparison.Ordinal))
                {
                    await Step("load");
                    var pending = PendingId is { } id ? $$$"""{"id":"{{{id}}}","viewerDidAuthor":true,"comments":{"totalCount":0}}""" : "";
                    return """{"data":{"repository":{"pullRequest":{"reviews":{"nodes":[""" + pending + "]}}}}}";
                }

                if (call.Query.Contains("reviewThreads(first: 100", StringComparison.Ordinal))
                {
                    return """
                        {"data":{"repository":{"pullRequest":{"reviewThreads":{"pageInfo":{"hasNextPage":false},"nodes":[
                          {"id":"PRRT_0","path":"src/app.txt","isResolved":RESOLVED,"isOutdated":false,
                           "subjectType":"LINE","diffSide":"RIGHT","line":1,"originalLine":1,"viewerCanResolve":true,
                           "viewerCanUnresolve":true,"comments":{"nodes":[{"id":"C_0","databaseId":1,"author":{"login":"other"},
                           "body":"Earlier","createdAt":"2026-12-01T00:00:00Z"}]}}]}}}}}
                        """.Replace("RESOLVED", _resolved ? "true" : "false", StringComparison.Ordinal);
                }

                if (call.Query.Contains("reactionGroups { content viewerHasReacted", StringComparison.Ordinal))
                    return """{"data":{"nodes":[]}}""";

                Writes.Enqueue(call);
                if (call.Is("addPullRequestReview") && call.Query.Contains("event: COMMENT", StringComparison.Ordinal))
                {
                    await Step("comment");
                    return """{"data":{"addPullRequestReview":{"pullRequestReview":{"id":"PRR_C"}}}}""";
                }

                if (call.Is("addPullRequestReview"))
                {
                    await Step("start");
                    PendingId = "PRR_9";
                    return """{"data":{"addPullRequestReview":{"pullRequestReview":{"id":"PRR_9"}}}}""";
                }

                if (call.Is("addPullRequestReviewThread"))
                {
                    await Step("thread");
                    return """{"data":{"addPullRequestReviewThread":{"thread":{"id":"PRRT_1"}}}}""";
                }

                if (call.Is("resolveReviewThread"))
                {
                    _resolved = true;
                    return """{"data":{"resolveReviewThread":{"thread":{"id":"PRRT_0","isResolved":true}}}}""";
                }
            }

            if (program == "gh" && args is ["pr", "view", "42", ..])
            {
                await Step("details");
                if (FailDetails)
                    throw new CommandException("GitHub is unavailable.");
            }

            return (program, args) switch
            {
                ("gh", ["pr", "view", "42", ..]) => $$"""
                    {"id":"PR_42","baseRefOid":"{{new string('a', 40)}}","headRefOid":"{{new string('b', 40)}}",
                     "baseRefName":"main","headRefName":"topic","state":"OPEN","body":"Fix."}
                    """,
                ("gh", ["pr", "diff", "42", ..]) => """
                    diff --git a/src/app.txt b/src/app.txt
                    index 1111111..2222222 100644
                    --- a/src/app.txt
                    +++ b/src/app.txt
                    @@ -1,8 +1,6 @@
                     one
                    +extra
                     keep
                    -gone1
                    -gone2
                    -gone3
                     two
                    -old
                    +new
                     three
                    diff --git a/other.txt b/other.txt
                    index 3333333..4444444 100644
                    --- a/other.txt
                    +++ b/other.txt
                    @@ -1 +1 @@
                    -before
                    +after
                    """,
                ("gh", ["issue", "view", "7", ..]) => """
                    {"number":7,"id":"I_7","title":"Rendering bug","author":{"login":"reporter"},"state":"OPEN","body":"Broken.","comments":[]}
                    """,
                ("gh", ["pr" or "issue", "list", ..]) => "[]",
                ("gh", ["api", "--hostname", "github.com", "user", "--jq", ".login"]) => "dev",
                _ => throw new CommandException($"Unexpected command: {program} {string.Join(' ', args)}"),
            };
        });
    }

    private sealed class CommentFocusReview(ReviewWindow window)
    {
        public ReviewWindow Window => window;
        public DocumentSurface Diff => window.FindControl<DocumentSurface>("Diff")!;
        public ListBox Files => window.FindControl<ListBox>("ReviewFiles")!;
        public IInputElement? Focused => window.FocusManager?.GetFocusedElement();
        private DiffBlock Block => (DiffBlock)Diff.Blocks.Single();

        public DraftEditor? Composer => Diff.GetVisualDescendants().OfType<DraftEditor>()
            .FirstOrDefault(box => box.Placeholder == "Write a review comment (Markdown)");

        /// <summary>The row with old line 7 and new line 5, below an added line and three deleted lines.</summary>
        public int CommentedRow => Block.Lines.ToList().FindIndex(line => line.LeftNumber == 7 && line.RightNumber == 5);

        public bool Posting => Diff.GetVisualDescendants().OfType<TextBlock>().Any(text => text.IsEffectivelyVisible && text.Text == "Posting…");

        public bool Shows(string text) => Diff.GetVisualDescendants().OfType<TextBlock>().Any(block => block.IsEffectivelyVisible && block.Text == text);

        public bool HasButton(string label) => Diff.GetVisualDescendants().OfType<Button>().Any(button => Equals(button.Content, label));

        public void OpenFile(string path)
        {
            Files.SelectedItem = Files.Items.Cast<ReviewBrowserItem>().Single(item => item.Path == path);
            Files.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        }

        public void FocusFiles()
        {
            Files.GetRealizedContainers().First().Focus();
            Assert.IsTrue(Files.IsKeyboardFocusWithin);
        }

        public ScrollViewer IssuePane => window.FindControl<ScrollViewer>("IssuePane")!;

        public void FocusIssue() => FocusPane("issue");

        /// <summary>Opens an issue and splits it off to the right, so it and the diff both show.</summary>
        public async Task ShowIssueBesideAsync()
        {
            await window.OpenIssueAsync(new Issue(7, "Rendering bug", "reporter", [])
                { Repository = "github.com/org/main", RepositoryIdentity = FixtureIdentity("github.com/org/main") });
            await IdleAsync(window);
            FocusIssue();
            Assert.AreSame(IssuePane, Focused);
            KeyInput.Route(window, IssuePane, "<C-w>v");
            await IdleAsync(window);
            await Drain();
            FocusPane("document");
            await IdleAsync(window);
            Assert.IsTrue(IssuePane.IsEffectivelyVisible && Diff.IsEffectivelyVisible && Diff.Blocks is [DiffBlock { Title: "src/app.txt" }],
                "The issue shows beside the diff.");
        }

        private void FocusPane(string pane) => typeof(ReviewWindow).GetMethod("FocusPane", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(string)])!
            .Invoke(window, [pane]);

        /// <summary>Reads one side of the split diff, from the diff.</summary>
        public void ReadSide(bool left)
        {
            Diff.Focus();
            KeyInput.Route(window, Diff, left ? "<C-w>h" : "<C-w>l");
            // Reading the side the diff already reads moves to the neighboring pane instead.
            Diff.Focus();
        }

        /// <summary>
        /// Comments with <c>\ca</c> on the commented row, reading the given side of the split diff. With
        /// <paramref name="upward"/>, the comment covers the row above too, selected upward so the cursor ends away from
        /// the commented line.
        /// </summary>
        public void StartComment(bool left, bool upward = false)
        {
            ReadSide(left);
            Diff.RestoreCursor((0, CommentedRow));
            Assert.AreSame(Diff, Focused);
            if (upward)
            {
                KeyInput.Route(window, Diff, "Vk");
                Assert.AreEqual((0, CommentedRow - 1), Diff.CursorPosition);
            }

            KeyInput.Route(window, Diff, "\\ca");
        }

        /// <summary>Reloads the conversation, as a refresh after any write does.</summary>
        public Task Reload()
        {
            var document = typeof(ReviewWindow).GetField("_shownReview", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window);
            return (Task)typeof(ReviewWindow).GetMethod("LoadConversationAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, [document, true, false])!;
        }

        public string? ConversationError
        {
            get
            {
                var document = typeof(ReviewWindow).GetField("_shownReview", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
                return (string?)document.GetType().GetProperty("ConversationError")!.GetValue(document);
            }
        }

        /// <summary>Runs what the dispatcher has queued at layout priority or above, such as a posted focus change.</summary>
        public static async Task Drain() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

        public void AssertOnCommentedLine(bool left, string when)
        {
            Assert.AreSame(Diff, Focused, $"Focus returns to the changes pane {when}.");
            Assert.AreEqual((0, CommentedRow), Diff.CursorPosition, $"The cursor is on the commented line {when}.");
            Assert.AreEqual(left ? 0 : 1, Diff.DiffSelection?.Side, $"The diff reads the commented side {when}.");
            Assert.IsNull(Composer, $"The composer closes {when}.");
        }
    }

    private async Task<CommentFocusReview> OpenCommentFocusReviewAsync(CommentFocusGitHub github, bool loaded = true)
    {
        var store = new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db"));
        store.Save(store.Load().AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review test", [])));
        var window = new ReviewWindow(null, github.Service(), store, sessions: Sessions, watchers: Watches.Service, time: Time)
            { Width = 1200, Height = 800 };
        var review = new CommentFocusReview(window);
        window.Show();
        await IdleAsync(window);
        await OpenFixturePullRequestAsync(window, new("checkout", "origin", "github.com/org/main", [], []),
            new(42, "Fix the build", "author", false));
        await WaitFor(() => review.Files.Items.Cast<ReviewBrowserItem>().Any(item => item.Path == "src/app.txt"), window);
        review.OpenFile("src/app.txt");
        if (loaded)
            await IdleAsync(window);
        await WaitFor(() => review.Diff.Blocks is [DiffBlock { Title: "src/app.txt" }], window);
        Assert.IsTrue(review.CommentedRow is not (5 or 7 or < 0), "The commented row's index differs from its line numbers.");
        return review;
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public Task NewCommentKeyFocusesTheComposerAndSavingReturnsToTheCommentedLine(bool left, bool upward) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new CommentFocusGitHub { PendingId = "PRR_1" };
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            review.StartComment(left, upward);
            Assert.AreEqual(left ? 0 : 1, review.Diff.DiffSelection?.Side, "The comment is on the side the diff reads.");
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            Assert.AreSame(box, review.Focused, "\\ca focuses the new comment's text box.");

            // Reading the other side while writing, then clicking back into the composer.
            review.ReadSide(!left);
            Assert.AreEqual(left ? 1 : 0, review.Diff.DiffSelection?.Side, "The diff reads the other side before saving.");
            box.Focus();
            KeyInput.Type(box, "Why?");
            var refresh = github.Hold("load");
            KeyInput.Send(box, "<C-CR>");
            await WaitForSignal(refresh.Entered);
            review.AssertOnCommentedLine(left, "while the refresh after saving loads");
            refresh.Release.SetResult();
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            review.AssertOnCommentedLine(left, "after the refresh");

            var thread = github.Written("addPullRequestReviewThread").Single();
            Assert.AreEqual(("PRR_1", "Why?", left ? "7" : "5"), (thread.Variables["review"], thread.Body, thread.Variables["line"]));
            Assert.AreEqual(upward ? left ? "6" : "4" : null, thread.Variables.GetValueOrDefault("start"));
            StringAssert.Contains(thread.Query, left ? "side: LEFT" : "side: RIGHT");

            review.StartComment(left, upward);
            var next = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            Assert.AreNotSame(box, next, "A saved comment's composer isn't reused for the next one.");
            Assert.AreEqual("", next.Text);
            Assert.AreSame(next, review.Focused);
        }
        finally
        {
            review.Window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("stay")]
    [DataRow("sidebar")]
    [DataRow("page")]
    [DataRow("issue pane")]
    public Task CommentNowClickReturnsToTheCommentedLineUnlessFocusMovedDuringTheWrite(string move) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new CommentFocusGitHub();
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            if (move == "issue pane")
                await review.ShowIssueBesideAsync();
            review.StartComment(left: false);
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Now");
            var send = await FindButton(review.Diff, "Comment now");
            var write = github.Hold("comment");
            send.Focus();
            Assert.AreSame(send, review.Focused);
            Click(send);
            await WaitForSignal(write.Entered);

            if (move == "sidebar")
                review.FocusFiles();
            else if (move == "page")
                review.OpenFile("other.txt");
            else if (move == "issue pane")
            {
                review.FocusIssue();
                Assert.AreSame(review.IssuePane, review.Focused);
                Assert.IsTrue(review.Diff.IsEffectivelyVisible && review.Composer is not null, "The diff stays in view beside the issue.");
            }
            var moved = review.Focused;
            write.Release.SetResult();
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();

            Assert.AreEqual(1, github.Writes.Count(call => call.Query.Contains("event: COMMENT", StringComparison.Ordinal)));
            if (move == "stay")
            {
                review.AssertOnCommentedLine(left: false, "after a clicked save");
                return true;
            }

            Assert.AreSame(moved, review.Focused, $"A save doesn't take focus back from where the user moved it.");
            if (move == "sidebar")
                Assert.IsTrue(review.Files.IsKeyboardFocusWithin);
            else if (move == "page")
                Assert.AreEqual("other.txt", review.Diff.Blocks.Single().Title);
        }
        finally
        {
            review.Window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("reload first")]
    [DataRow("write first")]
    [DataRow("refresh fails")]
    public Task StartedReviewReturnsToTheCommentedLineWhicheverOfItsWriteAndAReloadFinishesFirst(string order) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new CommentFocusGitHub();
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            review.StartComment(left: false);
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Why?");
            var thread = github.Hold("thread");
            KeyInput.Send(box, "<C-CR>");
            await WaitForSignal(thread.Entered);
            Assert.AreEqual(1, github.Written("addPullRequestReview").Length);

            if (order == "reload first")
            {
                var (mode, caret) = (box.Vim.Mode, box.CaretIndex);
                await review.Reload();
                var replacement = review.Composer;
                Assert.IsNotNull(replacement);
                Assert.AreNotSame(box, replacement, "The started review changes the composer's actions, so it's rebuilt.");
                Assert.AreSame(replacement, review.Focused, "The replacement takes focus from the composer it replaced.");
                Assert.IsTrue(replacement.IsReadOnly && review.Posting, "The replacement shows the write it took over.");
                Assert.AreEqual(("Why?", mode, caret), (replacement.Text, replacement.Vim.Mode, replacement.CaretIndex));
                Assert.IsTrue(review.HasButton("Add to review") && !review.HasButton("Start a review"));
                thread.Release.SetResult();
                await WaitFor(() => review.Composer is null, review.Window);
                review.AssertOnCommentedLine(left: false, "once the write finishes after a reload");
            }
            else
            {
                var refresh = github.Hold(order == "refresh fails" ? "details" : "load");
                thread.Release.SetResult();
                await WaitForSignal(refresh.Entered);
                review.AssertOnCommentedLine(left: false, "before the refresh after saving finishes");
                if (order == "refresh fails")
                    refresh.Release.SetException(new CommandException("GitHub is unavailable."));
                else
                    refresh.Release.SetResult();
            }

            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            review.AssertOnCommentedLine(left: false, $"after the refresh ({order})");
            Assert.AreEqual(1, github.Written("addPullRequestReviewThread").Length);
            if (order == "refresh fails")
            {
                Assert.AreEqual("Couldn't load review state: GitHub is unavailable.", review.ConversationError,
                    "The refresh after saving failed.");
                review.StartComment(left: false);
                var next = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
                Assert.AreEqual("", next.Text, "The saved comment's draft was cleared.");
            }
        }
        finally
        {
            review.Window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task StartedReviewKeepsTheCommentWhenItsThreadFailsAcrossARebuild() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new CommentFocusGitHub();
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            review.StartComment(left: false);
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Why?");
            var thread = github.Hold("thread");
            KeyInput.Send(box, "<C-CR>");
            await WaitForSignal(thread.Entered);
            var (mode, caret) = (box.Vim.Mode, box.CaretIndex);
            await review.Reload();
            var replacement = review.Composer!;
            Assert.AreNotSame(box, replacement);
            Assert.AreSame(replacement, review.Focused);
            Assert.AreEqual(("Why?", mode, caret), (replacement.Text, replacement.Vim.Mode, replacement.CaretIndex));
            Assert.IsTrue(replacement.IsReadOnly && review.Posting);

            thread.Release.SetException(new CommandException("Could not add the thread."));
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.IsFalse(replacement.IsReadOnly);
            Assert.AreSame(replacement, review.Focused, "A failed save keeps the composer focused.");
            Assert.AreEqual("Why?", replacement.Text);
            Assert.AreEqual(box.Vim.Mode, replacement.Vim.Mode, "The replacement ends in the mode a failed save leaves.");
            Assert.IsTrue(review.Shows("Could not add the thread."));
            Assert.IsTrue(review.HasButton("Add to review") && !review.HasButton("Start a review"));

            KeyInput.Send(replacement, "<C-CR>");
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.AreEqual(1, github.Written("addPullRequestReview").Length, "The retry doesn't start a second review.");
            CollectionAssert.AreEqual(new[] { "PRR_9", "PRR_9" },
                github.Written("addPullRequestReviewThread").Select(call => call.Variables["review"]).ToArray());
            review.AssertOnCommentedLine(left: false, "after the retry");
        }
        finally
        {
            review.Window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ReloadsKeepTheNewCommentComposerAsTyped() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new CommentFocusGitHub();
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            review.StartComment(left: false);
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "abc def");
            KeyInput.Send(box, "<Esc>");
            KeyInput.Send(box, "b");
            KeyInput.Send(box, "i");
            Assert.AreEqual((VimMode.Insert, 4), (box.Vim.Mode, box.CaretIndex));

            var resolve = await FindButton(review.Diff, "Resolve");
            var reload = github.Hold("load");
            Click(resolve);
            await WaitForSignal(reload.Entered);
            reload.Release.SetResult();
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.IsTrue(github.Writes.Any(call => call.Is("resolveReviewThread")));
            Assert.AreSame(box, review.Composer, "A reload that changes nothing the composer shows keeps its editor.");
            Assert.AreSame(box, review.Focused);
            Assert.AreEqual((VimMode.Insert, 4), (box.Vim.Mode, box.CaretIndex));
            KeyInput.Type(box, "X");
            Assert.AreEqual("abc Xdef", box.Text);

            github.PendingId = "PRR_5";
            await review.Reload();
            await CommentFocusReview.Drain();
            var replacement = review.Composer!;
            Assert.AreNotSame(box, replacement, "A pending review changes the composer's actions, so it's rebuilt.");
            Assert.AreSame(replacement, review.Focused);
            Assert.AreEqual(("abc Xdef", VimMode.Insert, 8), (replacement.Text, replacement.Vim.Mode, replacement.CaretIndex));
            Assert.IsTrue(review.HasButton("Add to review") && !review.HasButton("Start a review"));
            KeyInput.Type(replacement, "!");
            Assert.AreEqual("abc Xdef!", replacement.Text);

            KeyInput.Send(replacement, "<C-CR>");
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            var thread = github.Written("addPullRequestReviewThread").Single();
            Assert.AreEqual(("PRR_5", "abc Xdef!"), (thread.Variables["review"], thread.Body));
            Assert.AreEqual(0, github.Written("addPullRequestReview").Length);
            review.AssertOnCommentedLine(left: false, "after saving from the replacement");
        }
        finally
        {
            review.Window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NewCommentKeyFromAThreadCardFocusesTheComposer() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new CommentFocusGitHub();
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            review.ReadSide(left: false);
            review.Diff.RestoreCursor((0, review.CommentedRow));
            var resolve = await FindButton(review.Diff, "Resolve");
            resolve.Focus();
            Assert.AreSame(resolve, review.Focused);

            // Starting the comment rebuilds the thread's card, removing the button that had focus.
            KeyInput.Route(review.Window, resolve, "\\ca");
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            await CommentFocusReview.Drain();
            Assert.AreSame(box, review.Focused, "\\ca from a thread's card focuses the new comment's text box.");
        }
        finally
        {
            review.Window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task RefreshLeavesFocusOnTheComposersButton() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new CommentFocusGitHub();
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            review.StartComment(left: false);
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Why?");
            var start = await FindButton(review.Diff, "Start a review");
            start.Focus();
            Assert.AreSame(start, review.Focused);

            await review.Reload();
            await CommentFocusReview.Drain();
            Assert.AreSame(box, review.Composer, "A refresh that changes nothing the composer shows keeps its editor.");
            Assert.AreSame(start, review.Focused, "A refresh leaves focus on the button the user moved to.");
        }
        finally
        {
            review.Window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task SavingAnEarlierCommentLeavesFocusInANewerOne() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new CommentFocusGitHub();
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            review.StartComment(left: false);
            var first = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(first, "First");
            var send = await FindButton(review.Diff, "Comment now");
            var write = github.Hold("comment");
            send.Focus();
            Click(send);
            await WaitForSignal(write.Entered);

            // While the first comment posts, the user comments on the line above it.
            review.Diff.Focus();
            review.Diff.RestoreCursor((0, review.CommentedRow - 1));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            var second = await FindWhileHeld<DraftEditor>(review.Diff,
                box => box.Placeholder == "Write a review comment (Markdown)" && box != first && review.Focused == box);
            KeyInput.Type(second, "Second");

            write.Release.SetResult();
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.AreEqual(1, github.Writes.Count(call => call.Query.Contains("event: COMMENT", StringComparison.Ordinal)));
            Assert.AreSame(second, review.Focused, "Saving the earlier comment doesn't take focus from the newer one.");
            Assert.AreEqual("Second", second.Text);
        }
        finally
        {
            review.Window.Close();
        }

        return true;
    }, TestContext.CancellationToken);
    [TestMethod]
    public Task RebuiltComposerLeavesFocusWhereTheUserMovedIt() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new CommentFocusGitHub();
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            review.StartComment(left: false);
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Why?");
            var reload = github.Hold("load");
            var loading = review.Reload();
            await WaitForSignal(reload.Entered);
            review.FocusFiles();
            var focused = review.Focused;
            github.PendingId = "PRR_5";
            reload.Release.SetResult();
            await loading;
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();

            var replacement = review.Composer!;
            Assert.AreNotSame(box, replacement, "A pending review changes the composer's actions, so it's rebuilt.");
            Assert.AreEqual("Why?", replacement.Text);
            Assert.AreSame(focused, review.Focused, "The rebuild doesn't take focus back from the sidebar.");
            Assert.IsTrue(review.Files.IsKeyboardFocusWithin);
        }
        finally
        {
            review.Window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("stays")]
    [DataRow("sidebar")]
    [DataRow("sidebar and back")]
    [DataRow("page")]
    [DataRow("overview")]
    [DataRow("moved as it applies")]
    [DataRow("stale first")]
    [DataRow("stale last")]
    [DataRow("failed")]
    public Task NewCommentKeyFocusesTheComposerOnceTheConversationLoadsUnlessFocusMoved(string change) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new CommentFocusGitHub();
        var first = github.Hold("load");
        var review = await OpenCommentFocusReviewAsync(github, loaded: false);
        try
        {
            await WaitForSignal(first.Entered);
            review.StartComment(left: false);
            await CommentFocusReview.Drain();
            Assert.IsNull(review.Composer, "The composer waits for the conversation.");
            Assert.AreSame(review.Diff, review.Focused);

            switch (change)
            {
                case "stays":
                    first.Release.SetResult();
                    await WaitFor(() => review.Composer is { } box && review.Focused == box, review.Window);
                    return true;
                case "sidebar":
                    review.FocusFiles();
                    break;
                case "sidebar and back":
                    review.FocusFiles();
                    review.Diff.Focus();
                    break;
                case "page":
                    review.OpenFile("other.txt");
                    review.OpenFile("src/app.txt");
                    review.Diff.Focus();
                    break;
                case "overview":
                    review.Files.SelectedItem = ReviewBrowserItem.Overview;
                    review.Files.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                    Assert.IsTrue(review.Window.FindControl<ReviewOverviewView>("ReviewOverview")!.IsVisible);
                    review.OpenFile("src/app.txt");
                    review.Diff.Focus();
                    break;
                case "moved as it applies":
                {
                    // The newer load applies and posts the composer's focus, which runs at layout priority; the user
                    // moves focus before it runs.
                    var newer = review.Reload();
                    await newer;
                    Assert.IsNotNull(review.Composer, "The newer load showed the composer.");
                    Assert.AreSame(review.Diff, review.Focused, "The composer's focus hasn't run yet.");
                    review.FocusFiles();
                    var moved = review.Focused;
                    await CommentFocusReview.Drain();
                    Assert.AreSame(moved, review.Focused, "Focus stays where the user moved it while the load applied.");
                    first.Release.SetResult();
                    await IdleAsync(review.Window);
                    await CommentFocusReview.Drain();
                    Assert.AreSame(moved, review.Focused, "The superseded load doesn't take focus either.");
                    return true;
                }
                case "stale first" or "stale last":
                {
                    var second = github.Hold("load");
                    var newer = review.Reload();
                    await WaitForSignal(second.Entered);
                    if (change == "stale first")
                    {
                        first.Release.SetResult();
                        await IdleAsync(review.Window);
                        await CommentFocusReview.Drain();
                        Assert.IsNull(review.Composer, "A superseded load doesn't show the conversation.");
                        Assert.AreSame(review.Diff, review.Focused);
                        second.Release.SetResult();
                        await newer;
                        await WaitFor(() => review.Composer is { } box && review.Focused == box, review.Window);
                    }
                    else
                    {
                        second.Release.SetResult();
                        await newer;
                        await WaitFor(() => review.Composer is { } box && review.Focused == box, review.Window);
                        var box = review.Composer;
                        first.Release.SetResult();
                        await IdleAsync(review.Window);
                        await CommentFocusReview.Drain();
                        Assert.AreSame(box, review.Composer);
                        Assert.AreSame(box, review.Focused);
                    }

                    return true;
                }
                case "failed":
                    github.FailDetails = true;
                    await review.Reload();
                    first.Release.SetResult();
                    await IdleAsync(review.Window);
                    await CommentFocusReview.Drain();
                    Assert.IsNull(review.Composer, "Neither the failed load nor the one it superseded shows the conversation.");
                    github.FailDetails = false;
                    await review.Reload();
                    await CommentFocusReview.Drain();
                    Assert.IsNotNull(review.Composer);
                    Assert.AreSame(review.Diff, review.Focused, "A load after a failed one doesn't pull focus into the composer.");
                    return true;
            }

            var focused = review.Focused;
            first.Release.SetResult();
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.IsNotNull(review.Composer, "The composer shows once the conversation loads.");
            Assert.AreSame(focused, review.Focused, "Focus stays where the user moved it.");
            Assert.IsNotInstanceOfType<DraftEditor>(review.Focused);
        }
        finally
        {
            review.Window.Close();
        }

        return true;
    }, TestContext.CancellationToken);
    [TestMethod]
    public Task NewCommentKeyDoesNotFocusTheComposerAfterTheWorkspaceIsLeftAndReturnedTo() => s_session.Dispatch(async Task<bool> () =>
    {
        var checkout = Directory.CreateTempSubdirectory("comment-focus-workspace-").FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog
                .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
                    [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]))
                .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Other", [])));
        }

        // Each hold is installed once the loads before it have finished, so it holds the load that follows.
        var holds = new ConcurrentQueue<(TaskCompletionSource Entered, TaskCompletionSource Release)>();
        (Task Entered, TaskCompletionSource Release) Hold()
        {
            var hold = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            holds.Enqueue(hold);
            return (hold.Item1.Task, hold.Item2);
        }

        var inner = new MovingPullRequest { Checkout = checkout, ListedHead = '3', HasIssue = true }.Service();
        var service = new ReviewService(async (directory, program, args, token) =>
        {
            if (GraphQLCall.From(args) is { } call && call.Query.Contains("reviews(states: PENDING", StringComparison.Ordinal)
                && holds.TryDequeue(out var hold))
            {
                hold.Entered.SetResult();
                await hold.Release.Task;
            }

            return await inner.Run(directory, program, args, token);
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        var review = new CommentFocusReview(window);
        var first = Hold();
        (Task Entered, TaskCompletionSource Release)? second = null;
        window.Show();
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", "github.com/org/main", [], []),
                window.FindControl<ListBox>("ItemTabs")!.Items.OfType<PullRequest>().Single());
            await WaitForSignal(first.Entered);
            var document = CurrentReviewDocument(window);
            await WaitFor(() => review.Files.Items.Cast<ReviewBrowserItem>().Any(item => item.Path == "app.txt"), window);
            review.OpenFile("app.txt");
            await WaitFor(() => review.Diff.Blocks is [DiffBlock { Title: "app.txt" }], window);
            var block = (DiffBlock)review.Diff.Blocks.Single();
            review.Diff.Focus();
            review.Diff.RestoreCursor((0, block.Lines.ToList().FindIndex(line => line.RightNumber == 1)));
            KeyInput.Route(window, review.Diff, "\\ca");
            await CommentFocusReview.Drain();
            Assert.IsNull(review.Composer, "The composer waits for the conversation.");
            Assert.AreSame(review.Diff, review.Focused);

            rail.SelectedIndex = 1;
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Other", window);
            // The first load isn't cancelled by leaving, so it applies to the cached document while it isn't shown.
            first.Release.SetResult();
            await IdleAsync(window);
            await CommentFocusReview.Drain();

            second = Hold();
            rail.SelectedIndex = 0;
            await WaitForSignal(second.Value.Entered);
            Assert.AreSame(document, CurrentReviewDocument(window), "Returning shows the same cached document.");
            await WaitFor(() => review.Diff.Blocks is [DiffBlock { Title: "app.txt" }], window);
            review.Diff.Focus();
            Assert.AreSame(review.Diff, review.Focused);
            second.Value.Release.SetResult();
            await IdleAsync(window);
            await CommentFocusReview.Drain();
            Assert.IsNotNull(review.Composer, "The resumed load shows the composer.");
            Assert.AreSame(review.Diff, review.Focused, "The resumed load doesn't pull focus into a composer asked for before leaving.");
        }
        finally
        {
            first.Release.TrySetResult();
            second?.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }

        return true;
    }, TestContext.CancellationToken);
}