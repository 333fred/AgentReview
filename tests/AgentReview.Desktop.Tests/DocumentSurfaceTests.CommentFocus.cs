using System.Collections.Concurrent;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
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

        /// <summary>
        /// The pull request's number, and the repository it's in, which a workspace lists it from while
        /// <see cref="Listed"/>.
        /// </summary>
        public int Number = 42;
        public string Repository = "org/main";
        public bool Listed;
        private string NumberText => Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        public bool FailDetails;
        public bool FailPending;

        /// <summary>A local checkout of the pull request at its head, so the diff's right side is editable.</summary>
        public string? Worktree;
        public const string HeadText = "one\nextra\nkeep\ntwo\nnew\nthree\n";

        /// <summary>Lines after <see cref="HeadText"/> that the pull request doesn't change, beyond its hunk's context.</summary>
        public string Tail = "";

        /// <summary>While set, every check of which commit the checkout is at waits for it, then fails with <see cref="FailCheckout"/>.</summary>
        public TaskCompletionSource? CheckoutGate;
        public readonly TaskCompletionSource CheckoutAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool FailCheckout;
        public readonly ConcurrentQueue<GraphQLCall> Writes = [];
        private readonly ConcurrentDictionary<string, (TaskCompletionSource Entered, TaskCompletionSource Release)> _holds = new();
        private bool _resolved;

        /// <summary>Holds the next <paramref name="step"/> (details, load, start, thread, comment, or resolve) until released.</summary>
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

        public ReviewService Service() => FixtureService(Run);

        public async Task<string> Run(string directory, string program, IReadOnlyList<string> args, CancellationToken token)
        {
            if (GraphQLCall.From(args) is { } call)
            {
                if (call.Query.Contains("reviews(states: PENDING", StringComparison.Ordinal))
                {
                    await Step("load");
                    if (FailPending)
                        throw new CommandException("GitHub is unavailable.");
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

                if (call.Is("unresolveReviewThread"))
                {
                    _resolved = false;
                    return """{"data":{"unresolveReviewThread":{"thread":{"id":"PRRT_0","isResolved":false}}}}""";
                }

                if (call.Is("resolveReviewThread"))
                {
                    await Step("resolve");
                    _resolved = true;
                    return """{"data":{"resolveReviewThread":{"thread":{"id":"PRRT_0","isResolved":true}}}}""";
                }
            }

            if (program == "gh" && args is ["pr", "view", var viewed, ..] && viewed == NumberText)
            {
                await Step("details");
                if (FailDetails)
                    throw new CommandException("GitHub is unavailable.");
            }

            if (program == "git" && Worktree is { } worktree)
            {
                var head = new string('b', 40);
                switch (args)
                {
                    case ["worktree", "list", "--porcelain", "-z"]:
                        return $"worktree {worktree}\0HEAD {head}\0\0";
                    case ["rev-parse", "HEAD"]:
                        if (CheckoutGate is { } gate)
                        {
                            CheckoutAsked.TrySetResult();
                            await gate.Task;
                        }

                        if (FailCheckout)
                            throw new CommandException("Git couldn't read the checkout.");
                        return head + "\n";
                    case ["cat-file", "-e", _]:
                        return "";
                    case ["cat-file", "-t", _]:
                        return "commit\n";
                    case ["merge-base", _, _]:
                        return new string('a', 40);
                    case ["status", ..]:
                        return "";
                    case ["ls-files", "-z", "--cached", ..]:
                        return "src/app.txt\0other.txt\0";
                    case ["ls-files", ..]:
                        return "";
                    case ["show", var file] when file == $"{head}:src/app.txt":
                        return HeadText + Tail;
                    case ["diff", ..]:
                        args = ["pr", "diff", NumberText];
                        program = "gh";
                        break;
                }
            }

            return (program, args) switch
            {
                ("gh", ["pr", "view", var shown, ..]) when shown == NumberText => $$"""
                    {"id":"PR_{{NumberText}}","number":{{NumberText}},"title":"Fix the build","author":{"login":"author"},"isDraft":false,
                     "baseRefOid":"{{new string('a', 40)}}","headRefOid":"{{new string('b', 40)}}",
                     "baseRefName":"main","headRefName":"topic","state":"OPEN","body":"Fix."}
                    """,
                ("gh", ["pr", "diff", var diffed, ..]) when diffed == NumberText => """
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
                ("gh", ["pr", "list", ..]) when Listed => $$"""[{"number":{{NumberText}},"title":"Fix the build","author":{"login":"author"},"headRefOid":"{{new string('b', 40)}}"}]""",
                ("gh", ["pr" or "issue", "list", ..]) => "[]",
                ("git", ["rev-parse", "--show-toplevel"]) when Listed && Worktree is not null => Worktree + "\n",
                ("git", ["remote"]) when Listed => "origin\n",
                ("git", ["remote", "get-url", "origin"]) when Listed => $"https://github.com/{Repository}.git\n",
                ("gh", ["api", "--hostname", "github.com", "user", "--jq", ".login"]) => "dev",
                _ => throw new CommandException($"Unexpected command: {program} {string.Join(' ', args)}"),
            };
        }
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

        /// <summary>The diff row the new comment's card shows under, as last laid out.</summary>
        public int? CardRow
        {
            get
            {
                window.UpdateLayout();
                return ((DiffBlock)Diff.Blocks.Single()).Annotations
                    .SingleOrDefault(annotation => annotation.Control.GetVisualDescendants().OfType<DraftEditor>().Any())?.Row;
            }
        }

        /// <summary>
        /// Keeps an edit in the diff from being matched by the pause timer, as when saving comes sooner than the pause.
        /// <see cref="DocumentSurface.RediffNow"/>, which the timer runs, still matches it.
        /// </summary>
        public void HoldRediffTimer() =>
            ((DispatcherTimer?)typeof(DocumentSurface).GetField("_rediffTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Diff))?.Stop();

        /// <summary>Where the cursor was each time the shown diff was diffed again.</summary>
        public List<(int Block, int Row)> CountRediffs()
        {
            List<(int Block, int Row)> rediffs = [];
            var block = Block;
            Diff.DiffRediffed += diff =>
            {
                if (diff == block)
                    rediffs.Add(Diff.CursorPosition);
            };
            return rediffs;
        }

        /// <summary>Edits the diff's right side, the file on disk, with Vim keys from <paramref name="row"/>.</summary>
        public void EditAt(int row, string keys, string text = "")
        {
            ReadSide(left: false);
            Diff.RestoreCursor((0, row));
            KeyInput.Send(Diff, keys);
            if (text.Length > 0)
            {
                KeyInput.Type(Diff, text);
                KeyInput.Send(Diff, "<Esc>");
            }
        }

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
        await OpenFixturePullRequestAsync(window, new(github.Worktree ?? "checkout", "origin", "github.com/org/main", [], []),
            new(42, "Fix the build", "author", false));
        await WaitFor(() => review.Files.Items.Cast<ReviewBrowserItem>().Any(item => item.Path == "src/app.txt"), window);
        review.OpenFile("src/app.txt");
        if (loaded)
            await IdleAsync(window);
        await WaitFor(() => review.Diff.Blocks is [DiffBlock { Title: "src/app.txt" }], window);
        Assert.IsTrue(github.Worktree is not null || review.CommentedRow is not (5 or 7 or < 0),
            "The commented row's index differs from its line numbers.");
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
        (Task Entered, TaskCompletionSource Release)? refresh = null;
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
            refresh = github.Hold("load");
            KeyInput.Send(box, "<C-CR>");
            await WaitForSignal(refresh.Value.Entered);
            review.AssertOnCommentedLine(left, "while the refresh after saving loads");
            refresh.Value.Release.SetResult();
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
            refresh?.Release.TrySetResult();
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

    private sealed class CommentFocusWorktree : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("comment-focus-").FullName;

        public CommentFocusWorktree(string tail = "")
        {
            Directory.CreateDirectory(Path.Combine(Root, "src"));
            File.WriteAllText(Path.Combine(Root, "src", "app.txt"), CommentFocusGitHub.HeadText + tail);
            File.WriteAllText(Path.Combine(Root, "other.txt"), "after\n");
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    /// <summary>
    /// Comments on old line 6 or new line 5 of a checkout at the head, optionally with the line above too, then inserts a
    /// line at the top of the file on disk, which moves the new side's lines but not the old side's.
    /// </summary>
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public Task NewCommentFollowsItsLineWhenUncommittedChangesMoveIt(bool left, bool upward) => s_session.Dispatch(async Task<bool> () =>
    {
        using var worktree = new CommentFocusWorktree();
        var github = new CommentFocusGitHub { Worktree = worktree.Root, PendingId = "PRR_1" };
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            var block = (DiffBlock)review.Diff.Blocks.Single();
            var line = left ? 6 : 5;
            review.ReadSide(left);
            review.Diff.RestoreCursor((0, block.RowOf(line, left)));
            if (upward)
                KeyInput.Route(review.Window, review.Diff, "Vk");
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Moved");

            review.EditAt(0, "o", "added");
            await WaitFor(() => !block.NeedsRediff, review.Window);
            await IdleAsync(review.Window);
            if (!left)
                Assert.AreEqual(6, block.Anchors?.ToLocal(line), "The insert moved the new side's commented line down.");
            else
                Assert.AreNotEqual(line, block.Anchors?.ToLocal(line), "Mapping the old side's line as a head line would move it.");
            var row = block.RowOf(left ? line : 6, left);
            Assert.AreEqual(left ? "two" : "new", left ? block.Lines[row].Left : block.Lines[row].Right);
            Assert.AreEqual(row, review.CardRow, "The card moves with its line.");

            var rediffs = review.CountRediffs();
            box.Focus();
            KeyInput.Send(box, "<C-CR>");
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.AreEqual(0, rediffs.Count, "Saving doesn't diff an already matched edit again.");
            Assert.AreSame(review.Diff, review.Focused);
            Assert.AreEqual((0, row), review.Diff.CursorPosition, "Saving returns to where the card showed.");
            Assert.AreEqual(left ? 0 : 1, review.Diff.DiffSelection?.Side);
            var thread = github.Written("addPullRequestReviewThread").Single();
            Assert.AreEqual(line.ToString(System.Globalization.CultureInfo.InvariantCulture), thread.Variables["line"]);
        }
        finally
        {
            await CloseAsync(review.Window);
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>
    /// Deletes the commented line on disk, after inserting one above it so its nearest surviving line isn't at its old
    /// number, or deletes the file's last line.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task NewCommentOnADeletedLineShowsAndReturnsToTheNextLine(bool last) => s_session.Dispatch(async Task<bool> () =>
    {
        using var worktree = new CommentFocusWorktree();
        var github = new CommentFocusGitHub { Worktree = worktree.Root, PendingId = "PRR_1" };
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            var block = (DiffBlock)review.Diff.Blocks.Single();
            var line = last ? 6 : 4;
            review.ReadSide(left: false);
            review.Diff.RestoreCursor((0, block.RowOf(line, false)));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Gone");

            if (!last)
                review.EditAt(0, "o", "added");
            review.EditAt(block.RowOf(last ? line : line + 1, false), "dd");
            await WaitFor(() => !block.NeedsRediff, review.Window);
            await IdleAsync(review.Window);
            Assert.IsNull(block.Anchors!.ToLocal(line), "The commented line was deleted on disk.");
            var nearest = block.Anchors.NearestLocal(line);
            Assert.AreEqual(5, nearest);
            Assert.IsTrue(last || nearest != line, "The nearest line isn't at the commented line's number.");
            var row = block.RowOf(nearest, false);
            Assert.AreEqual("new", block.Lines[row].Right);
            Assert.AreEqual(row, review.CardRow, "The card shows under the nearest line.");

            box.Focus();
            KeyInput.Send(box, "<C-CR>");
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.AreSame(review.Diff, review.Focused);
            Assert.AreEqual((0, row), review.Diff.CursorPosition, "Saving returns to where the card showed.");
            Assert.AreEqual(1, review.Diff.DiffSelection?.Side);
        }
        finally
        {
            await CloseAsync(review.Window);
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>
    /// Saves after an edit above the comment, sooner than the pause that matches the edit to the head, staying in the
    /// composer or moving to the sidebar while the comment posts.
    /// </summary>
    [TestMethod]
    [DataRow("stay")]
    [DataRow("sidebar")]
    public Task SavingBeforeAnEditIsMatchedMatchesItToReturnToTheLine(string move) => s_session.Dispatch(async Task<bool> () =>
    {
        using var worktree = new CommentFocusWorktree();
        var github = new CommentFocusGitHub { Worktree = worktree.Root, PendingId = "PRR_1" };
        var review = await OpenCommentFocusReviewAsync(github);
        (Task Entered, TaskCompletionSource Release)? write = null;
        try
        {
            var block = (DiffBlock)review.Diff.Blocks.Single();
            review.ReadSide(left: false);
            review.Diff.RestoreCursor((0, block.RowOf(5, false)));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Soon");

            review.EditAt(0, "o", "added");
            review.HoldRediffTimer();
            Assert.IsTrue(block.NeedsRediff && block.Anchors?.Unavailable is not null, "The edit awaits matching.");
            var rediffs = review.CountRediffs();
            box.Focus();
            write = github.Hold("thread");
            KeyInput.Send(box, "<C-CR>");
            await WaitForSignal(write.Value.Entered);
            if (move == "sidebar")
                review.FocusFiles();
            var before = review.Diff.CursorPosition;
            write.Value.Release.SetResult();
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();

            if (move == "sidebar")
            {
                Assert.IsTrue(review.Files.IsKeyboardFocusWithin, "Focus stays where the user moved it.");
                Assert.AreEqual(0, rediffs.Count, "Saving after the user moved on doesn't match the edit.");
                Assert.IsTrue(block.NeedsRediff);
                Assert.AreEqual(before, review.Diff.CursorPosition, "The diff's cursor stays.");
                return true;
            }

            var row = block.RowOf(6, false);
            Assert.AreEqual("new", block.Lines[row].Right, "Matching the edit moved the commented line down.");
            Assert.AreEqual(1, rediffs.Count, "Saving matches the edit once.");
            Assert.AreNotEqual((0, row), rediffs[0], "The edit is matched before the cursor returns.");
            Assert.AreSame(review.Diff, review.Focused);
            Assert.AreEqual((0, row), review.Diff.CursorPosition, "Saving returns to the commented line.");
            Assert.AreEqual(1, review.Diff.DiffSelection?.Side, "Saving reads the commented side.");
            Assert.IsNull(review.Composer, "The composer closes.");

            // The pause's timer runs this, and finds nothing left to match.
            review.Diff.RediffNow();
            Assert.AreEqual(1, rediffs.Count, "The pause doesn't match the edit again.");
        }
        finally
        {
            write?.Release.TrySetResult();
            await CloseAsync(review.Window);
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>
    /// A review starting while an edit above the comment awaits matching replaces the comment's card, as when it was
    /// started on GitHub. The new card shows where the old one did, not at the top, until the match places it, which
    /// waits for focus to leave the text box.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task NewCommentCardReplacedWhileAnEditAwaitsMatchingStaysPut(bool askedAgain) => s_session.Dispatch(async Task<bool> () =>
    {
        using var worktree = new CommentFocusWorktree();
        var github = new CommentFocusGitHub { Worktree = worktree.Root };
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            var block = (DiffBlock)review.Diff.Blocks.Single();
            review.ReadSide(left: false);
            review.Diff.RestoreCursor((0, block.RowOf(5, false)));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Soon");
            Assert.IsTrue(review.HasButton("Start a review"));
            if (askedAgain)
            {
                KeyInput.Send(box, "<Esc>");
                review.ReadSide(left: false);
                review.Diff.RestoreCursor((0, block.RowOf(5, false)));
                KeyInput.Route(review.Window, review.Diff, "\\ca");
                await CommentFocusReview.Drain();
                Assert.AreSame(box, review.Composer, "Asking again keeps the card.");
            }

            review.EditAt(0, "o", "added");
            review.HoldRediffTimer();
            Assert.IsTrue(block.NeedsRediff && block.Anchors?.Unavailable is not null, "The edit awaits matching.");
            var held = review.CardRow;
            var matched = block.RowOf(6, false);
            Assert.IsTrue(held is > 0 && held != matched, "The card shows neither at the top nor at its matched line yet.");
            box.Focus();

            github.PendingId = "PRR_2";
            await review.Reload();
            await CommentFocusReview.Drain();
            var replacement = review.Composer;
            Assert.IsTrue(replacement is not null && replacement != box && review.HasButton("Add to review"),
                "The started review replaces the card.");
            Assert.AreSame(replacement, review.Focused, "The replacing card's text box takes focus.");
            Assert.AreEqual("Soon", replacement!.Text);
            Assert.AreEqual(held, review.CardRow, "The replacing card shows where the card did.");

            review.Diff.RediffNow();
            await CommentFocusReview.Drain();
            Assert.AreSame(replacement, review.Focused);
            Assert.AreEqual(held, review.CardRow, "While focus is in the text box, the card waits to move.");

            review.Diff.Focus();
            await CommentFocusReview.Drain();
            Assert.AreEqual(matched, review.CardRow, "Leaving the text box moves the card to its line.");
        }
        finally
        {
            await CloseAsync(review.Window);
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>
    /// Comments on a line the pull request doesn't change, beyond its hunk, which posts as a file comment naming the
    /// line, then inserts a line above it on disk.
    /// </summary>
    [TestMethod]
    public Task NewCommentOutsideTheDiffFollowsItsLine() => s_session.Dispatch(async Task<bool> () =>
    {
        const string tail = "a\nb\nc\nd\ne\n";
        using var worktree = new CommentFocusWorktree(tail);
        var github = new CommentFocusGitHub { Worktree = worktree.Root, Tail = tail, PendingId = "PRR_1" };
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            var block = (DiffBlock)review.Diff.Blocks.Single();
            await WaitFor(() => block.RowOf(10, false) >= 0, review.Window);
            review.ReadSide(left: false);
            review.Diff.RestoreCursor((0, block.RowOf(10, false)));
            Assert.AreEqual("d", block.Lines[block.RowOf(10, false)].Right);
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            Assert.IsTrue(review.Shows("GitHub only accepts line comments inside the diff's changed hunks, so this is posted as a file comment that links to the lines."),
                "The line is outside the diff.");
            KeyInput.Type(box, "Outside");

            review.EditAt(0, "o", "added");
            await WaitFor(() => !block.NeedsRediff, review.Window);
            await IdleAsync(review.Window);
            Assert.AreEqual(11, block.Anchors?.ToLocal(10), "The insert moved the commented line down.");
            var row = block.RowOf(11, false);
            Assert.AreEqual("d", block.Lines[row].Right);
            Assert.AreEqual(row, review.CardRow, "The card moves with its line.");

            box.Focus();
            KeyInput.Send(box, "<C-CR>");
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.AreSame(review.Diff, review.Focused);
            Assert.AreEqual((0, row), review.Diff.CursorPosition, "Saving returns to the commented line.");
            Assert.AreEqual(1, review.Diff.DiffSelection?.Side);
            Assert.AreEqual(1, github.Writes.Count(call => call.Body?.Contains("Outside", StringComparison.Ordinal) == true),
                "The comment posts.");
        }
        finally
        {
            await CloseAsync(review.Window);
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>
    /// Edits the diff while returning to its file re-checks the checkout, which then fails, so the diff stops editing the
    /// file with the edit still unmatched. Saving can't place a head line, so the cursor stays where it is; a base line
    /// doesn't move with edits, so saving returns to it.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task SavingAfterTheFileDetachesWithAnUnmatchedEditLeavesTheCursor(bool left) => s_session.Dispatch(async Task<bool> () =>
    {
        using var worktree = new CommentFocusWorktree();
        var github = new CommentFocusGitHub { Worktree = worktree.Root, PendingId = "PRR_1" };
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            var block = (DiffBlock)review.Diff.Blocks.Single();
            await WaitFor(() => block.File is not null, review.Window);
            review.ReadSide(left);
            review.Diff.RestoreCursor((0, left ? block.RowOf(6, true) : block.RowOf(5, false)));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Detached");

            review.OpenFile("other.txt");
            await WaitFor(() => review.Diff.Blocks is [DiffBlock { Title: "other.txt" }], review.Window);
            github.CheckoutGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            review.OpenFile("src/app.txt");
            await WaitFor(() => review.Diff.Blocks is [DiffBlock { Title: "src/app.txt" }], review.Window);
            await WaitForSignal(github.CheckoutAsked.Task);
            Assert.AreSame(block, review.Diff.Blocks.Single());
            Assert.IsNotNull(block.File, "The diff edits the file while the checkout is checked.");

            review.EditAt(block.RowOf(5, false), "o", "below");
            review.HoldRediffTimer();
            Assert.IsTrue(block.NeedsRediff && block.Anchors?.Unavailable is not null, "The edit awaits matching.");
            github.FailCheckout = true;
            github.CheckoutGate.SetResult();
            await WaitFor(() => block.File is null, review.Window);
            await CommentFocusReview.Drain();
            Assert.IsTrue(block.NeedsRediff && block.Anchors?.Unavailable is not null, "The edit can no longer be matched.");

            var before = review.Diff.CursorPosition;
            Assert.AreNotEqual(0, before.Row);
            var baseRow = block.RowOf(6, true);
            Assert.AreNotEqual(baseRow, before.Row, "The cursor is away from the base line.");
            var composer = review.Composer!;
            composer.Focus();
            KeyInput.Send(composer, "<C-CR>");
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.IsNull(review.Composer, "The comment saved.");
            Assert.AreSame(review.Diff, review.Focused, "Saving returns focus to the changes pane.");
            if (!left)
            {
                Assert.AreEqual(before, review.Diff.CursorPosition, "The cursor stays rather than jumping to the first line.");
                return true;
            }

            Assert.AreEqual((0, baseRow), review.Diff.CursorPosition, "Saving returns to the commented base line.");
            Assert.AreEqual(6, block.Lines[baseRow].LeftNumber);
            Assert.AreEqual(0, review.Diff.DiffSelection?.Side);
        }
        finally
        {
            await CloseAsync(review.Window);
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>
    /// Asks for a comment on another line while an edit above the first awaits matching. The new comment is refused until
    /// the match, and its card shows at the top, not where the first comment's card was.
    /// </summary>
    [TestMethod]
    public Task AnotherCommentWhileAnEditAwaitsMatchingShowsAtTheTop() => s_session.Dispatch(async Task<bool> () =>
    {
        using var worktree = new CommentFocusWorktree();
        var github = new CommentFocusGitHub { Worktree = worktree.Root, PendingId = "PRR_1" };
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            var block = (DiffBlock)review.Diff.Blocks.Single();
            review.ReadSide(left: false);
            review.Diff.RestoreCursor((0, block.RowOf(5, false)));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "First");

            review.EditAt(0, "o", "added");
            review.HoldRediffTimer();
            var held = review.CardRow;
            Assert.IsTrue(held is > 0, "The first comment's card shows under its line.");

            review.Diff.RestoreCursor((0, block.RowOf(3, false)));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            await CommentFocusReview.Drain();
            const string refusal = "Still matching your edits to the pull request head. Try again in a moment.";
            Assert.IsTrue(review.Shows(refusal), "The new comment waits for the match.");
            review.Window.UpdateLayout();
            var card = block.Annotations.Single(annotation =>
                annotation.Control.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == refusal));
            Assert.AreEqual((null, -1), (card.Line, card.Row), "The refused comment's card shows above the first line.");
        }
        finally
        {
            await CloseAsync(review.Window);
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>
    /// Reloads the conversation while an edit above the comment awaits matching, before or after the edit is matched.
    /// The card stays where it shows until the match places it, and its text box keeps focus, caret, and mode.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task NewCommentCardWaitsForAnEditToBeMatched(bool matchFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        using var worktree = new CommentFocusWorktree();
        var github = new CommentFocusGitHub { Worktree = worktree.Root, PendingId = "PRR_1" };
        var review = await OpenCommentFocusReviewAsync(github);
        (Task Entered, TaskCompletionSource Release)? load = null;
        try
        {
            var block = (DiffBlock)review.Diff.Blocks.Single();
            review.ReadSide(left: false);
            review.Diff.RestoreCursor((0, block.RowOf(5, false)));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Soon");

            review.EditAt(0, "o", "added");
            review.HoldRediffTimer();
            Assert.IsTrue(block.NeedsRediff && block.Anchors?.Unavailable is not null, "The edit awaits matching.");
            var held = review.CardRow;
            var matched = block.RowOf(6, false);
            Assert.AreNotEqual(matched, held, "Matching the edit moves the card.");
            box.Focus();
            KeyInput.Send(box, "<Left><Left>");
            var caret = (box.Vim.Mode, box.CaretIndex);

            if (matchFirst)
            {
                load = github.Hold("load");
                var reload = review.Reload();
                await WaitForSignal(load.Value.Entered);
                review.Diff.Focus();
                review.Diff.RediffNow();
                await CommentFocusReview.Drain();
                Assert.AreEqual(matched, review.CardRow, "Matching the edit moves the card to its line.");
                box.Focus();
                load.Value.Release.SetResult();
                await reload;
                await CommentFocusReview.Drain();
                Assert.AreEqual(matched, review.CardRow, "A reload after the match keeps the card on its line.");
            }
            else
            {
                await review.Reload();
                await CommentFocusReview.Drain();
                Assert.AreEqual(held, review.CardRow, "A reload before the match leaves the card where it shows.");
                Assert.AreSame(box, review.Composer);
                Assert.AreSame(box, review.Focused);
                Assert.AreEqual(caret, (box.Vim.Mode, box.CaretIndex));
                review.Diff.Focus();
                review.Diff.RediffNow();
                await CommentFocusReview.Drain();
                Assert.AreEqual(matched, review.CardRow, "Matching the edit moves the card to its line.");
                box.Focus();
            }

            Assert.AreSame(box, review.Composer);
            Assert.AreSame(box, review.Focused);
            Assert.AreEqual(caret, (box.Vim.Mode, box.CaretIndex));
            KeyInput.Type(box, "X");
            Assert.AreEqual("SoXon", box.Text);
        }
        finally
        {
            load?.Release.TrySetResult();
            await CloseAsync(review.Window);
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>
    /// Matches one edit above the comment, moving its card off the line it was asked for, then reloads while a second
    /// edit awaits matching, with the same pending review or a newly started one that replaces the card. The card stays
    /// where it last showed rather than going back to where it was asked for.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task NewCommentCardMovedByAMatchStaysThereWhileTheNextEditAwaitsMatching(bool replaced) => s_session.Dispatch(async Task<bool> () =>
    {
        using var worktree = new CommentFocusWorktree();
        var github = new CommentFocusGitHub { Worktree = worktree.Root };
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            var block = (DiffBlock)review.Diff.Blocks.Single();
            review.ReadSide(left: false);
            review.Diff.RestoreCursor((0, block.RowOf(5, false)));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Moved");

            review.EditAt(0, "o", "first");
            review.Diff.RediffNow();
            await CommentFocusReview.Drain();
            Assert.AreEqual(block.RowOf(6, false), review.CardRow, "Matching the edit moves the card to its line.");

            review.EditAt(0, "o", "second");
            review.HoldRediffTimer();
            Assert.IsTrue(block.NeedsRediff && block.Anchors?.Unavailable is not null, "The edit awaits matching.");
            var held = review.CardRow;
            Assert.AreNotEqual(block.RowOf(5, false), held, "The card no longer shows where it was asked for.");

            if (replaced)
                github.PendingId = "PRR_2";
            await review.Reload();
            await CommentFocusReview.Drain();
            Assert.AreEqual(replaced, !ReferenceEquals(box, review.Composer), "Only a newly started review replaces the card.");
            Assert.AreEqual(replaced, review.HasButton("Add to review"));
            Assert.AreEqual(held, review.CardRow, "A reload before the match leaves the card where it shows.");
            Assert.AreEqual("Moved", review.Composer?.Text);

            review.Diff.RediffNow();
            await CommentFocusReview.Drain();
            Assert.AreEqual(block.RowOf(7, false), review.CardRow, "Matching the edit moves the card to its line.");
        }
        finally
        {
            await CloseAsync(review.Window);
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>
    /// Asks for a comment while the conversation loads, then edits above it, so the card first shows while the edit
    /// awaits matching. It shows on the line the comment was asked for, not the top, until the match places it.
    /// </summary>
    [TestMethod]
    [DataRow("stays")]
    [DataRow("sidebar")]
    [DataRow("asked again")]
    public Task NewCommentAskedForBeforeTheConversationLoadsShowsWhereItWasAskedFor(string change) => s_session.Dispatch(async Task<bool> () =>
    {
        using var worktree = new CommentFocusWorktree();
        var github = new CommentFocusGitHub { Worktree = worktree.Root, PendingId = "PRR_1" };
        var load = github.Hold("load");
        var review = await OpenCommentFocusReviewAsync(github, loaded: false);
        try
        {
            await WaitForSignal(load.Entered);
            await WaitFor(() => review.Diff.Blocks is [DiffBlock { File: not null }], review.Window);
            var block = (DiffBlock)review.Diff.Blocks.Single();
            review.ReadSide(left: false);
            if (change == "asked again")
            {
                review.Diff.RestoreCursor((0, block.RowOf(3, false)));
                KeyInput.Route(review.Window, review.Diff, "\\ca");
            }

            review.Diff.RestoreCursor((0, block.RowOf(5, false)));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            await CommentFocusReview.Drain();
            Assert.IsNull(review.Composer, "The composer waits for the conversation.");

            review.EditAt(0, "o", "added");
            review.HoldRediffTimer();
            Assert.IsTrue(block.NeedsRediff && block.Anchors?.Unavailable is not null, "The edit awaits matching.");
            var requested = block.RowOf(5, false);
            var matched = block.RowOf(6, false);
            Assert.IsTrue(requested > 1 && requested != matched, "The asked-for row is neither the top nor the matched line.");
            if (change == "sidebar")
                review.FocusFiles();
            var focused = review.Focused;

            load.Release.SetResult();
            await WaitFor(() => review.Composer is not null, review.Window);
            await CommentFocusReview.Drain();
            var box = review.Composer!;
            Assert.AreEqual(requested, review.CardRow, "The card shows where the comment was asked for.");
            if (change == "sidebar")
            {
                Assert.AreSame(focused, review.Focused, "Focus stays in the sidebar.");
                review.Diff.RediffNow();
                await CommentFocusReview.Drain();
                Assert.AreEqual(matched, review.CardRow, "Matching the edit moves the card to its line.");
                Assert.AreSame(focused, review.Focused, "Focus stays in the sidebar after the match.");
                return true;
            }

            Assert.AreSame(box, review.Focused, "The composer takes focus once the conversation loads.");
            KeyInput.Type(box, "Here");
            review.Diff.RediffNow();
            await CommentFocusReview.Drain();
            Assert.AreSame(box, review.Focused);
            Assert.AreEqual(requested, review.CardRow, "While focus is in the text box, the card waits to move.");

            review.Diff.Focus();
            await CommentFocusReview.Drain();
            Assert.AreEqual(matched, review.CardRow, "Leaving the text box moves the card to its line.");

            box.Focus();
            KeyInput.Send(box, "<C-CR>");
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.IsNull(review.Composer, "The comment saved.");
            Assert.AreSame(review.Diff, review.Focused);
            Assert.AreEqual((0, matched), review.Diff.CursorPosition, "Saving returns to the commented line.");
            Assert.AreEqual(1, review.Diff.DiffSelection?.Side);
        }
        finally
        {
            load.Release.TrySetResult();
            await CloseAsync(review.Window);
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>
    /// Asks for a comment while the conversation loads, after an edit above it was matched, so the line it's on differs
    /// from its line at the head; then edits above it again. The card shows on the line the comment was asked for.
    /// </summary>
    [TestMethod]
    public Task NewCommentAskedForAfterAMatchedEditShowsOnItsLocalLine() => s_session.Dispatch(async Task<bool> () =>
    {
        using var worktree = new CommentFocusWorktree();
        var github = new CommentFocusGitHub { Worktree = worktree.Root, PendingId = "PRR_1" };
        var load = github.Hold("load");
        var review = await OpenCommentFocusReviewAsync(github, loaded: false);
        try
        {
            await WaitForSignal(load.Entered);
            await WaitFor(() => review.Diff.Blocks is [DiffBlock { File: not null }], review.Window);
            var block = (DiffBlock)review.Diff.Blocks.Single();
            review.EditAt(0, "o", "first");
            review.Diff.RediffNow();
            await CommentFocusReview.Drain();
            Assert.IsTrue(!block.NeedsRediff && block.Anchors is { Unavailable: null } && block.Anchors.ToLocal(5) == 6,
                "The matched edit moved head line 5 to line 6.");

            review.ReadSide(left: false);
            review.Diff.RestoreCursor((0, block.RowOf(6, false)));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            await CommentFocusReview.Drain();
            Assert.IsNull(review.Composer, "The composer waits for the conversation.");

            review.EditAt(0, "o", "second");
            review.HoldRediffTimer();
            Assert.IsTrue(block.NeedsRediff && block.Anchors?.Unavailable is not null, "The second edit awaits matching.");
            var requested = block.RowOf(6, false);
            var matched = block.RowOf(7, false);
            Assert.IsTrue(requested > 1 && requested != block.RowOf(5, false) && requested != matched,
                "The asked-for row is neither the top, the head line's row, nor the matched line.");

            load.Release.SetResult();
            await WaitFor(() => review.Composer is not null, review.Window);
            await CommentFocusReview.Drain();
            var box = review.Composer!;
            Assert.AreEqual(requested, review.CardRow, "The card shows on the line the comment was asked for.");
            Assert.AreSame(box, review.Focused);
            KeyInput.Type(box, "Here");

            review.Diff.RediffNow();
            review.Diff.Focus();
            await CommentFocusReview.Drain();
            Assert.AreEqual(matched, review.CardRow, "Matching the edit moves the card to its line.");

            box.Focus();
            KeyInput.Send(box, "<C-CR>");
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.IsNull(review.Composer, "The comment saved.");
            Assert.AreSame(review.Diff, review.Focused);
            Assert.AreEqual((0, matched), review.Diff.CursorPosition, "Saving returns to the commented line.");
            Assert.AreEqual(1, review.Diff.DiffSelection?.Side);
        }
        finally
        {
            load.Release.TrySetResult();
            await CloseAsync(review.Window);
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>
    /// Two workspaces, each reviewing a pull request at the same head of a different repository checked out at it, so
    /// comments on the same line of each are equal.
    /// </summary>
    private sealed class CommentFocusWorkspaces : IAsyncDisposable
    {
        private readonly CommentFocusWorktree _first = new();
        private readonly CommentFocusWorktree _second = new();
        private readonly string _database;
        public CommentFocusGitHub First { get; }
        public CommentFocusGitHub Second { get; }
        public CommentFocusReview Review { get; }
        private ReviewWindow Window => Review.Window;

        public CommentFocusWorkspaces(Func<ReviewService, WorkspaceCatalogStore, ReviewWindow> create)
        {
            First = new() { Worktree = _first.Root, Listed = true, PendingId = "PRR_1" };
            Second = new() { Worktree = _second.Root, Listed = true, Number = 43, Repository = "org/other", PendingId = "PRR_2" };
            _database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
            var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(
                new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", _first.Root, GitHubId: 101));
            (catalog, var other) = catalog.AddRepository(
                new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "other", _second.Root, GitHubId: 111));
            using (var store = new WorkspaceCatalogStore(_database))
            {
                store.Load();
                store.Save(catalog
                    .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "First",
                        [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]))
                    .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Second",
                        [WorkspaceItem.ForRepository(other.Id), WorkspaceItem.ForPullRequest(other.Id, 43)])));
            }

            var second = _second.Root;
            var service = FixtureService((directory, program, args, token) =>
                (directory.StartsWith(second, StringComparison.OrdinalIgnoreCase) ? Second : First).Run(directory, program, args, token));
            Review = new(create(service, new WorkspaceCatalogStore(_database)));

        }

        /// <summary>Shows workspace <paramref name="index"/>, opening its pull request's <c>src/app.txt</c> the first time.</summary>
        public async Task ShowAsync(int index, bool open)
        {
            var rail = Window.FindControl<ListBox>("WorkspaceRail")!;
            var name = index == 0 ? "First" : "Second";
            rail.SelectedIndex = index;
            await WaitFor(() => Window.FindControl<TextBlock>("WorkspaceTitle")!.Text == name, Window);
            var github = index == 0 ? First : Second;
            if (open)
            {
                // A repository's pull requests open only once it has listed them.
                await WaitFor(() => Window.FindControl<TextBlock>("Status")!.Text?.Contains("open pull requests", StringComparison.Ordinal) == true
                    && Window.FindControl<ListBox>("ItemTabs")!.Items.OfType<PullRequest>().Any(), Window);
                await OpenFixturePullRequestAsync(Window,
                    new(github.Worktree!, "origin", $"github.com/{github.Repository}", [], []),
                    Window.FindControl<ListBox>("ItemTabs")!.Items.OfType<PullRequest>().Single());
                await WaitFor(() => Review.Files.Items.Cast<ReviewBrowserItem>().Any(item => item.Path == "src/app.txt"), Window,
                    TimeSpan.FromSeconds(40));
                Review.OpenFile("src/app.txt");
            }

            await WaitFor(() => Review.Diff.Blocks is [DiffBlock { Title: "src/app.txt", File: not null }], Window);
        }

        public async ValueTask DisposeAsync()
        {
            await CloseAsync(Window);
            _first.Dispose();
            _second.Dispose();
        }
    }

    /// <summary>
    /// Asks for a comment in one workspace while its conversation loads, then in another workspace, then returns and
    /// edits above the first comment before its conversation loads. The second comment's card doesn't take away where
    /// the first was asked for.
    /// </summary>
    [TestMethod]
    public Task NewCommentAskedForInAnotherWorkspaceLeavesWhereTheFirstWasAskedFor() => s_session.Dispatch(async Task<bool> () =>
    {
        var workspaces = OpenCommentFocusWorkspaces();
        var review = workspaces.Review;
        var load = workspaces.First.Hold("load");
        (Task Entered, TaskCompletionSource Release)? resumed = null;
        try
        {
            review.Window.Show();
            await IdleAsync(review.Window);
            await workspaces.ShowAsync(0, open: true);
            await WaitForSignal(load.Entered);
            var first = CurrentReviewDocument(review.Window);
            var block = (DiffBlock)review.Diff.Blocks.Single();
            review.ReadSide(left: false);
            review.Diff.RestoreCursor((0, block.RowOf(5, false)));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            await CommentFocusReview.Drain();
            Assert.IsNull(review.Composer, "The composer waits for the conversation.");

            await workspaces.ShowAsync(1, open: true);
            var other = (DiffBlock)review.Diff.Blocks.Single();
            review.ReadSide(left: false);
            review.Diff.RestoreCursor((0, other.RowOf(3, false)));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            await WaitFor(() => review.Composer is { } box && box.IsAttachedToVisualTree(), review.Window);
            Assert.AreEqual(other.RowOf(3, false), review.CardRow, "The second comment is on another line.");
            Assert.AreNotSame(first, CurrentReviewDocument(review.Window));
            Assert.IsFalse(load.Release.Task.IsCompleted, "The first workspace's conversation is still loading.");

            resumed = workspaces.First.Hold("load");
            await workspaces.ShowAsync(0, open: false);
            Assert.AreSame(first, CurrentReviewDocument(review.Window), "Returning shows the first document again.");
            await WaitForSignal(resumed.Value.Entered);
            block = (DiffBlock)review.Diff.Blocks.Single();
            Assert.IsNull(review.Composer, "The first comment waits for its conversation.");
            review.EditAt(0, "o", "added");
            review.HoldRediffTimer();
            Assert.IsTrue(block.NeedsRediff && block.Anchors?.Unavailable is not null, "The edit awaits matching.");
            var requested = block.RowOf(5, false);
            Assert.IsTrue(requested > 1 && requested != block.RowOf(6, false) && requested != block.RowOf(3, false));

            load.Release.SetResult();
            resumed.Value.Release.SetResult();
            await WaitFor(() => review.Composer is not null, review.Window);
            await CommentFocusReview.Drain();
            Assert.AreEqual(requested, review.CardRow, "The first comment's card shows where it was asked for.");
        }
        finally
        {
            load.Release.TrySetResult();
            resumed?.Release.TrySetResult();
            await workspaces.DisposeAsync();
        }

        return true;
    }, TestContext.CancellationToken);

    private CommentFocusWorkspaces OpenCommentFocusWorkspaces() => new((service, store) =>
        new ReviewWindow(null, service, store, sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 });

    private static NewReviewComment? NewCommentOf(object document) =>
        (NewReviewComment?)document.GetType().GetProperty("NewComment")!.GetValue(document);

    /// <summary>
    /// Shows a comment's card in one workspace, then asks for an equal comment in another while its conversation loads and
    /// edits above it. The second comment gets its own card, where it was asked for, and saves to its own pull request.
    /// </summary>
    [TestMethod]
    public Task EqualNewCommentInAnotherWorkspaceGetsItsOwnCard() => s_session.Dispatch(async Task<bool> () =>
    {
        var workspaces = OpenCommentFocusWorkspaces();
        var review = workspaces.Review;
        (Task Entered, TaskCompletionSource Release)? load = null;
        try
        {
            review.Window.Show();
            await IdleAsync(review.Window);
            await workspaces.ShowAsync(0, open: true);
            await IdleAsync(review.Window);
            var first = (DiffBlock)review.Diff.Blocks.Single();
            review.ReadSide(left: false);
            review.Diff.RestoreCursor((0, first.RowOf(5, false)));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            var firstBox = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(firstBox, "From first");
            var firstComment = NewCommentOf(CurrentReviewDocument(review.Window));
            var firstRow = review.CardRow;

            load = workspaces.Second.Hold("load");
            await workspaces.ShowAsync(1, open: true);
            await WaitForSignal(load.Value.Entered);
            var block = (DiffBlock)review.Diff.Blocks.Single();
            review.ReadSide(left: false);
            review.Diff.RestoreCursor((0, block.RowOf(5, false)));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            await CommentFocusReview.Drain();
            Assert.IsNull(review.Composer, "The composer waits for the conversation.");
            var secondComment = NewCommentOf(CurrentReviewDocument(review.Window));
            Assert.IsTrue(secondComment is not null && secondComment == firstComment && !ReferenceEquals(secondComment, firstComment),
                "The comments are equal but distinct.");
            var cached = typeof(ReviewWindow).GetField("_newCommentCard", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(review.Window) as System.Runtime.CompilerServices.ITuple;
            Assert.IsTrue(cached?[^1] is Avalonia.Visual card && card.GetVisualDescendants().Contains(firstBox),
                "The first comment's card is still cached.");

            review.EditAt(0, "o", "added");
            review.HoldRediffTimer();
            Assert.IsTrue(block.NeedsRediff && block.Anchors?.Unavailable is not null, "The edit awaits matching.");
            var requested = block.RowOf(5, false);
            var matched = block.RowOf(6, false);
            Assert.IsTrue(requested > 1 && requested != matched);

            load.Value.Release.SetResult();
            await WaitFor(() => review.Composer is not null, review.Window);
            await CommentFocusReview.Drain();
            var box = review.Composer!;
            Assert.AreNotSame(firstBox, box, "The second comment gets its own composer.");
            Assert.AreEqual(requested, review.CardRow, "The second comment's card shows where it was asked for.");
            Assert.AreSame(box, review.Focused);
            KeyInput.Type(box, "From second");

            review.Diff.RediffNow();
            review.Diff.Focus();
            await CommentFocusReview.Drain();
            Assert.AreEqual(matched, review.CardRow, "Matching the edit moves the card to its line.");
            box.Focus();
            KeyInput.Send(box, "<C-CR>");
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.IsNull(review.Composer, "The comment saved.");
            Assert.AreSame(review.Diff, review.Focused);
            Assert.AreEqual((0, matched), review.Diff.CursorPosition, "Saving returns to the commented line.");
            Assert.AreEqual(1, review.Diff.DiffSelection?.Side);
            Assert.AreEqual(1, workspaces.Second.Writes.Count(call => call.Body?.Contains("From second", StringComparison.Ordinal) == true),
                "The comment posts to its own pull request.");
            Assert.IsFalse(workspaces.First.Writes.Any(), "Nothing posts to the other pull request.");

            await workspaces.ShowAsync(0, open: false);
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.AreEqual("From first", review.Composer?.Text, "The first comment keeps its draft.");
            Assert.AreEqual(firstRow, review.CardRow, "The first comment's card stays on its line.");
        }
        finally
        {
            load?.Release.TrySetResult();
            await workspaces.DisposeAsync();
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>
    /// Saves a comment, then asks for one on another line while it posts, and, in one case, for the first line's again,
    /// which shows the same draft posting. Asking for the first line's comment after the save gets a new, empty text box
    /// whose undo can't bring back what was posted.
    /// </summary>
    [TestMethod]
    [DataRow("only another")]
    [DataRow("back before the save")]
    public Task NewCommentAskedForAfterAnotherWhileItsDraftPostsStartsEmpty(string order) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new CommentFocusGitHub { PendingId = "PRR_1" };
        var review = await OpenCommentFocusReviewAsync(github);
        (Task Entered, TaskCompletionSource Release)? thread = null;
        try
        {
            review.StartComment(left: false);
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Posted");
            thread = github.Hold("thread");
            KeyInput.Send(box, "<C-CR>");
            await WaitForSignal(thread.Value.Entered);

            review.Diff.Focus();
            review.Diff.RestoreCursor((0, review.CommentedRow + 1));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            await CommentFocusReview.Drain();
            var other = review.Composer;
            Assert.IsTrue(other is { Text: "", IsReadOnly: false } && other != box && !box.IsAttachedToVisualTree(),
                "The other line's comment gets its own card.");
            DraftEditor? again = null;
            if (order == "back before the save")
            {
                review.StartComment(left: false);
                await CommentFocusReview.Drain();
                again = review.Composer;
                Assert.IsTrue(again is { Text: "Posted", IsReadOnly: true } && again != box && review.Posting,
                    "Asking for the first line's comment again shows its draft posting.");
            }

            thread.Value.Release.SetResult();
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.AreEqual(1, github.Written("addPullRequestReviewThread").Length);
            if (again is not null)
                Assert.IsNull(review.Composer, "Saving closes the card that showed it posting.");

            review.StartComment(left: false);
            await CommentFocusReview.Drain();
            var next = review.Composer;
            Assert.IsTrue(next is not null && next != box && next != again, "The next comment gets a new text box.");
            Assert.AreEqual("", next.Text);
            KeyInput.Send(next, "<Esc>u");
            Assert.AreEqual("", next.Text, "Undo can't bring back the posted comment.");
        }
        finally
        {
            thread?.Release.TrySetResult();
            review.Window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>
    /// Saves a comment, then, while it posts, matches an edit above it and asks for the same line's comment where the
    /// line now is. On the added side that describes it as a line at the pull request head, so it isn't equal to the
    /// first, but it shares its draft and shows it posting. Saving returns to the line and closes it; asking again
    /// afterward gets a new, empty text box whose undo can't bring back what was posted.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task NewCommentAskedForWhereAnEditMovedItWhileItsDraftPostsStartsEmpty(bool left) => s_session.Dispatch(async Task<bool> () =>
    {
        using var worktree = new CommentFocusWorktree();
        var github = new CommentFocusGitHub { Worktree = worktree.Root, PendingId = "PRR_1" };
        var review = await OpenCommentFocusReviewAsync(github);
        (Task Entered, TaskCompletionSource Release)? thread = null;
        try
        {
            var block = (DiffBlock)review.Diff.Blocks.Single();
            int Row(int right) => left ? block.RowOf(7, true) : block.RowOf(right, false);
            object? Comment() => CurrentReviewDocument(review.Window).GetType().GetProperty("NewComment")!.GetValue(CurrentReviewDocument(review.Window));
            review.ReadSide(left);
            review.Diff.RestoreCursor((0, Row(5)));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            var first = Comment();
            KeyInput.Type(box, "Posted");
            thread = github.Hold("thread");
            KeyInput.Send(box, "<C-CR>");
            await WaitForSignal(thread.Value.Entered);

            review.EditAt(0, "o", "added");
            review.Diff.RediffNow();
            await CommentFocusReview.Drain();
            Assert.IsTrue(!block.NeedsRediff && block.Anchors is { Unavailable: null } && block.Anchors.ToLocal(5) == 6,
                "The matched edit moved head line 5 to line 6.");
            review.ReadSide(left);
            review.Diff.RestoreCursor((0, Row(6)));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            await CommentFocusReview.Drain();
            var again = review.Composer;
            Assert.IsTrue(again is { Text: "Posted", IsReadOnly: true } && (left || again != box) && Equals(again.Tag, box.Tag) && review.Posting,
                "Asking for the line's comment again shows its draft posting.");
            Assert.AreSame(again, review.Focused);
            Assert.AreEqual(left, Equals(first, Comment()), "Only the added side's line is described at the pull request head.");

            thread.Value.Release.SetResult();
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.AreEqual(1, github.Written("addPullRequestReviewThread").Length);
            Assert.IsNull(review.Composer, "Saving closes the card that showed it posting.");
            Assert.AreSame(review.Diff, review.Focused, "Saving returns to the changes pane.");
            Assert.AreEqual((0, Row(6)), review.Diff.CursorPosition, "Saving returns to the commented line.");
            Assert.AreEqual(left ? 0 : 1, review.Diff.DiffSelection?.Side);

            KeyInput.Route(review.Window, review.Diff, "\\ca");
            await CommentFocusReview.Drain();
            var next = review.Composer;
            Assert.IsTrue(next is not null && next != box && next != again, "The next comment gets a new text box.");
            Assert.AreEqual("", next.Text);
            KeyInput.Send(next, "<Esc>u");
            Assert.AreEqual("", next.Text, "Undo can't bring back the posted comment.");
        }
        finally
        {
            thread?.Release.TrySetResult();
            await CloseAsync(review.Window);
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>
    /// Saves a file comment, then, while it posts, asks for a comment on a line of the same file that has uncommitted
    /// changes, which is refused, with focus on the refusal's Dismiss button or in the diff. Both name the file without a
    /// line, yet the save neither closes the refusal nor takes focus or the cursor from it, and Dismiss still closes it.
    /// </summary>
    [TestMethod]
    [DataRow("dismiss")]
    [DataRow("diff")]
    public Task RefusalShownWhileAFileCommentPostsStays(string focus) => s_session.Dispatch(async Task<bool> () =>
    {
        using var worktree = new CommentFocusWorktree();
        var github = new CommentFocusGitHub { Worktree = worktree.Root, PendingId = "PRR_1" };
        var review = await OpenCommentFocusReviewAsync(github);
        (Task Entered, TaskCompletionSource Release)? thread = null;
        try
        {
            var block = (DiffBlock)review.Diff.Blocks.Single();
            object? Comment() => CurrentReviewDocument(review.Window).GetType().GetProperty("NewComment")!.GetValue(CurrentReviewDocument(review.Window));
            int Column() => (int)typeof(DocumentSurface).GetField("_caretColumn", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(review.Diff)!;
            review.ReadSide(left: false);
            KeyInput.Route(review.Window, review.Diff, "\\cf");
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "File");
            thread = github.Hold("thread");
            KeyInput.Send(box, "<C-CR>");
            await WaitForSignal(thread.Value.Entered);

            review.EditAt(block.RowOf(5, false), "A", "x");
            review.Diff.RediffNow();
            await CommentFocusReview.Drain();
            Assert.IsTrue(!block.NeedsRediff && block.Anchors is { Unavailable: null } && block.Anchors.ToHead(5) is null,
                "Line 5 has uncommitted changes.");
            review.ReadSide(left: false);
            review.Diff.RestoreCursor((0, block.RowOf(5, false)));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            await CommentFocusReview.Drain();
            const string refusal = "Line 5 has uncommitted changes, so the pull request doesn't have it yet. Comment on lines that "
                + "match the pull request head, or push your changes first.";
            Assert.IsTrue(review.Shows(refusal) && review.Composer is null, "The comment on line 5 is refused.");
            var refused = Comment();
            var dismiss = await FindButtonWhileHeld(review.Diff, "Dismiss");
            if (focus == "dismiss")
                dismiss.Focus();
            else
                review.Diff.Focus();
            var focused = review.Focused;
            Assert.AreSame(focus == "dismiss" ? dismiss : review.Diff, focused);
            var cursor = (review.Diff.CursorPosition, Column(), review.Diff.DiffSelection?.Side);

            thread.Value.Release.SetResult();
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.AreEqual(1, github.Written("addPullRequestReviewThread").Length);
            Assert.IsTrue(review.Shows(refusal) && dismiss.IsEffectivelyVisible && ReferenceEquals(refused, Comment()),
                "Saving the file comment leaves the refusal showing.");
            Assert.IsNull(review.Composer);
            Assert.AreSame(focused, review.Focused, "Saving the file comment leaves focus where it was.");
            Assert.AreEqual(cursor, (review.Diff.CursorPosition, Column(), review.Diff.DiffSelection?.Side),
                "Saving the file comment leaves the cursor where it was.");

            review.Window.UpdateLayout();
            var center = dismiss.TranslatePoint(new Point(dismiss.Bounds.Width / 2, dismiss.Bounds.Height / 2), review.Window)!.Value;
            review.Window.MouseDown(center, MouseButton.Left, RawInputModifiers.None);
            review.Window.MouseUp(center, MouseButton.Left, RawInputModifiers.None);
            await CommentFocusReview.Drain();
            Assert.IsTrue(!review.Shows(refusal) && Comment() is null, "Dismiss closes the refusal.");
            Assert.AreSame(review.Diff, review.Focused, "Dismissing returns to the changes pane.");
        }
        finally
        {
            thread?.Release.TrySetResult();
            await CloseAsync(review.Window);
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>
    /// Asks for a comment again on the same line, then saves it while a reload replaces its card. Asking once more after
    /// the save gets a new, empty text box whose undo can't bring back what was posted.
    /// </summary>
    [TestMethod]
    public Task NewCommentAskedAgainAndSavedAcrossARebuildStartsEmpty() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new CommentFocusGitHub();
        var review = await OpenCommentFocusReviewAsync(github);
        (Task Entered, TaskCompletionSource Release)? thread = null;
        try
        {
            review.StartComment(left: false);
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Posted");
            KeyInput.Send(box, "<Esc>");
            review.StartComment(left: false);
            await CommentFocusReview.Drain();
            Assert.AreSame(box, review.Composer, "Asking again keeps the card.");
            Assert.AreSame(box, review.Focused);

            thread = github.Hold("thread");
            KeyInput.Send(box, "<C-CR>");
            await WaitForSignal(thread.Value.Entered);
            await review.Reload();
            await CommentFocusReview.Drain();
            var replacement = review.Composer;
            Assert.IsTrue(replacement is not null && replacement != box && !box.IsAttachedToVisualTree() && review.HasButton("Add to review"),
                "The started review replaces the card while its comment posts.");
            thread.Value.Release.SetResult();
            await WaitFor(() => review.Composer is null, review.Window);
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.AreEqual(1, github.Written("addPullRequestReviewThread").Length);

            review.StartComment(left: false);
            var next = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            Assert.AreNotSame(replacement, next, "The next comment gets a new text box.");
            Assert.AreEqual("", next.Text);
            KeyInput.Send(next, "<Esc>u");
            Assert.AreEqual("", next.Text, "Undo can't bring back the posted comment.");
        }
        finally
        {
            thread?.Release.TrySetResult();
            review.Window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>
    /// While a comment posts, moves to the diff and then clicks another thread's Resolve, which disables it and leaves
    /// focus nowhere. The resolve finishes, with its refresh, before or after the comment does. Saving doesn't take focus
    /// or the cursor back from where the user went.
    /// </summary>
    [TestMethod]
    [DataRow("resolve first")]
    [DataRow("write first")]
    public Task SavingDoesNotTakeFocusFromAnotherThreadsResolve(string order) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new CommentFocusGitHub { PendingId = "PRR_1" };
        var review = await OpenCommentFocusReviewAsync(github);
        (Task Entered, TaskCompletionSource Release)? thread = null;
        (Task Entered, TaskCompletionSource Release)? resolving = null;
        (Task Entered, TaskCompletionSource Release)? reload = null;
        try
        {
            review.StartComment(left: false);
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Why?");
            var resolve = await FindButton(review.Diff, "Resolve");
            box.Focus();
            thread = github.Hold("thread");
            KeyInput.Send(box, "<C-CR>");
            await WaitForSignal(thread.Value.Entered);

            review.Diff.Focus();
            KeyInput.Route(review.Window, review.Diff, "gg");
            Assert.AreEqual((0, 0), review.Diff.CursorPosition);
            var side = review.Diff.DiffSelection?.Side;
            resolve.Focus();
            Assert.AreSame(resolve, review.Focused);
            if (order == "resolve first")
            {
                reload = github.Hold("load");
                Click(resolve);
                await WaitForSignal(reload.Value.Entered);
                Assert.AreEqual(1, github.Written("resolveReviewThread").Length);
                reload.Value.Release.SetResult();
                await WaitFor(() => !resolve.IsAttachedToVisualTree(), review.Window);
            }
            else
            {
                resolving = github.Hold("resolve");
                Click(resolve);
                await WaitForSignal(resolving.Value.Entered);
            }

            await CommentFocusReview.Drain();
            Assert.IsTrue(review.Focused is null or TopLevel, "The disabled Resolve leaves focus nowhere.");
            thread.Value.Release.SetResult();
            await WaitFor(() => review.Composer is null, review.Window);
            await CommentFocusReview.Drain();
            AssertStayed("after the comment posts");
            if (resolving is { } held)
            {
                held.Release.SetResult();
                await IdleAsync(review.Window);
                await CommentFocusReview.Drain();
                AssertStayed("after the resolve and its refresh");
            }

            Assert.AreEqual(1, github.Written("addPullRequestReviewThread").Length);

            void AssertStayed(string when)
            {
                Assert.AreNotSame(review.Diff, review.Focused, $"Saving doesn't take focus back {when}.");
                Assert.AreEqual((0, 0), review.Diff.CursorPosition, $"The cursor stays where the user left it {when}.");
                Assert.AreEqual(side, review.Diff.DiffSelection?.Side);
            }
        }
        finally
        {
            thread?.Release.TrySetResult();
            resolving?.Release.TrySetResult();
            reload?.Release.TrySetResult();
            await CloseAsync(review.Window);
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>
    /// Saves by clicking Add to review, which disables the button and leaves focus nowhere, then a reload replaces the card
    /// before the comment posts. Focus never moved elsewhere, so saving returns to the commented line.
    /// </summary>
    [TestMethod]
    public Task ClickedSaveAcrossARebuildReturnsToTheCommentedLine() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new CommentFocusGitHub { PendingId = "PRR_1" };
        var review = await OpenCommentFocusReviewAsync(github);
        (Task Entered, TaskCompletionSource Release)? thread = null;
        try
        {
            review.StartComment(left: false);
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Clicked");
            var add = await FindButton(review.Diff, "Add to review");
            thread = github.Hold("thread");
            add.Focus();
            Assert.AreSame(add, review.Focused);
            Click(add);
            await WaitForSignal(thread.Value.Entered);
            Assert.IsTrue(review.Focused is null or TopLevel, "The disabled button leaves focus nowhere.");
            var card = box.GetVisualAncestors().OfType<Border>().First(border => border.Classes.Contains("composer-card"));

            github.PendingId = "PRR_2";
            await review.Reload();
            await CommentFocusReview.Drain();
            var replacement = review.Composer;
            Assert.IsTrue(replacement is not null && replacement != box && !card.IsAttachedToVisualTree(), "The reload replaces the card.");
            var rebuilt = replacement.GetVisualAncestors().OfType<Border>().First(border => border.Classes.Contains("composer-card"));
            var buttons = rebuilt.GetVisualDescendants().OfType<Button>().ToList();
            Assert.IsTrue(buttons.Count > 0 && buttons.All(button => !button.IsEnabled), "The rebuilt card's buttons are disabled while it posts.");
            Assert.IsTrue(replacement.IsReadOnly);
            Assert.IsTrue(rebuilt.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "Posting…" && text.IsVisible),
                "The rebuilt card shows it's posting.");
            Assert.IsTrue(review.Focused is null or TopLevel, "Focus is still nowhere.");

            thread.Value.Release.SetResult();
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.AreEqual(1, github.Written("addPullRequestReviewThread").Length);
            review.AssertOnCommentedLine(left: false, "after a clicked save across a rebuild");
        }
        finally
        {
            thread?.Release.TrySetResult();
            await CloseAsync(review.Window);
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>
    /// Saves by clicking Add to review, then leaves for another file, after a reload replaced the card or not, before the
    /// comment posts. Saving leaves focus and the cursor where they are in the other file.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task ClickedSaveAfterLeavingTheFileLeavesFocusThere(bool rebuilt) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new CommentFocusGitHub { PendingId = "PRR_1" };
        var review = await OpenCommentFocusReviewAsync(github);
        (Task Entered, TaskCompletionSource Release)? thread = null;
        try
        {
            review.StartComment(left: false);
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Away");
            var add = await FindButton(review.Diff, "Add to review");
            thread = github.Hold("thread");
            add.Focus();
            Click(add);
            await WaitForSignal(thread.Value.Entered);
            var card = box.GetVisualAncestors().OfType<Border>().First(border => border.Classes.Contains("composer-card"));
            DraftEditor? replacement = null;
            if (rebuilt)
            {
                github.PendingId = "PRR_2";
                await review.Reload();
                await CommentFocusReview.Drain();
                replacement = review.Composer;
                Assert.IsTrue(replacement is not null && replacement != box && !card.IsAttachedToVisualTree(), "The reload replaces the card.");
            }

            review.OpenFile("other.txt");
            await WaitFor(() => review.Diff.Blocks is [DiffBlock { Title: "other.txt" }], review.Window);
            await CommentFocusReview.Drain();
            Assert.IsFalse(card.IsAttachedToVisualTree() || replacement?.IsAttachedToVisualTree() == true, "No card for the comment shows.");
            var (focused, cursor) = (review.Focused, review.Diff.CursorPosition);

            thread.Value.Release.SetResult();
            await WaitFor(() => github.Written("addPullRequestReviewThread").Length == 1, review.Window);
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.AreSame(focused, review.Focused, "Saving leaves focus where it is in the other file.");
            Assert.AreEqual(cursor, review.Diff.CursorPosition);
            Assert.AreEqual("other.txt", review.Diff.Blocks.Single().Title);
        }
        finally
        {
            thread?.Release.TrySetResult();
            await CloseAsync(review.Window);
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>
    /// Saves by clicking Add to review, then switches to another workspace's pull request before the comment posts.
    /// Saving leaves focus and the cursor where they are there.
    /// </summary>
    [TestMethod]
    public Task ClickedSaveAfterLeavingTheWorkspaceLeavesFocusThere() => s_session.Dispatch(async Task<bool> () =>
    {
        var workspaces = OpenCommentFocusWorkspaces();
        var review = workspaces.Review;
        (Task Entered, TaskCompletionSource Release)? thread = null;
        try
        {
            review.Window.Show();
            await IdleAsync(review.Window);
            await workspaces.ShowAsync(0, open: true);
            await IdleAsync(review.Window);
            var block = (DiffBlock)review.Diff.Blocks.Single();
            review.ReadSide(left: false);
            review.Diff.RestoreCursor((0, block.RowOf(5, false)));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Away");
            var add = await FindButton(review.Diff, "Add to review");
            thread = workspaces.First.Hold("thread");
            add.Focus();
            Click(add);
            await WaitForSignal(thread.Value.Entered);
            var card = box.GetVisualAncestors().OfType<Border>().First(border => border.Classes.Contains("composer-card"));

            await workspaces.ShowAsync(1, open: true);
            await CommentFocusReview.Drain();
            Assert.AreNotSame(block, review.Diff.Blocks.Single());
            Assert.IsFalse(card.IsAttachedToVisualTree(), "The comment's card doesn't show.");
            var (focused, cursor) = (review.Focused, review.Diff.CursorPosition);

            thread.Value.Release.SetResult();
            await WaitFor(() => workspaces.First.Written("addPullRequestReviewThread").Length == 1, review.Window);
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.AreSame(focused, review.Focused, "Saving leaves focus where it is in the other workspace.");
            Assert.AreEqual(cursor, review.Diff.CursorPosition);
            Assert.IsFalse(workspaces.Second.Writes.Any());
        }
        finally
        {
            thread?.Release.TrySetResult();
            await workspaces.DisposeAsync();
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>Edits the file above the comment in an editor split off beside the diff, which shares its buffer.</summary>
    [TestMethod]
    public Task SavingAfterAnEditBesideTheDiffReturnsToTheLine() => s_session.Dispatch(async Task<bool> () =>
    {
        using var worktree = new CommentFocusWorktree();
        var github = new CommentFocusGitHub { Worktree = worktree.Root, PendingId = "PRR_1" };
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            var block = (DiffBlock)review.Diff.Blocks.Single();
            review.ReadSide(left: false);
            review.Diff.RestoreCursor((0, block.RowOf(5, false)));
            KeyInput.Route(review.Window, review.Diff, "\\ca");
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Beside");

            review.Diff.Focus();
            KeyInput.Route(review.Window, review.Diff, ":vsplit<CR>");
            await WaitFor(() => review.Focused is DocumentSurface surface && surface != review.Diff, review.Window);
            var beside = (DocumentSurface)review.Focused!;
            Assert.IsTrue(beside.Blocks is [CodeBlock code] && ReferenceEquals(code, block.File), "The editor shares the diff's buffer.");
            var rediffs = review.CountRediffs();
            KeyInput.Send(beside, "ggOadded<Esc>");
            Assert.AreEqual(1, rediffs.Count, "The diff matches an edit made beside it right away.");
            Assert.IsFalse(block.NeedsRediff);
            Assert.AreEqual(6, block.Anchors?.ToLocal(5));

            box.Focus();
            KeyInput.Send(box, "<C-CR>");
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.AreEqual(1, rediffs.Count, "Saving doesn't diff the matched edit again.");
            var row = block.RowOf(6, false);
            Assert.AreEqual("new", block.Lines[row].Right);
            Assert.AreSame(review.Diff, review.Focused);
            Assert.AreEqual((0, row), review.Diff.CursorPosition, "Saving returns to the commented line.");
            Assert.AreEqual(1, review.Diff.DiffSelection?.Side);
        }
        finally
        {
            await CloseAsync(review.Window);
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NewCommentKeyOnADraftInNormalModeTypesIntoIt() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new CommentFocusGitHub();
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            review.StartComment(left: false);
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Why?");
            KeyInput.Send(box, "<Esc>");
            Assert.AreEqual((VimMode.Normal, 3), (box.Vim.Mode, box.CaretIndex));

            await review.Reload();
            await CommentFocusReview.Drain();
            Assert.AreSame(box, review.Composer, "A reload keeps the draft's text box.");
            Assert.AreSame(box, review.Focused);
            Assert.AreEqual((VimMode.Normal, 3), (box.Vim.Mode, box.CaretIndex), "A reload leaves the draft in Normal mode.");

            review.StartComment(left: false);
            await CommentFocusReview.Drain();
            Assert.AreSame(box, review.Composer, "Asking again for the same comment keeps its draft.");
            Assert.AreSame(box, review.Focused);
            Assert.AreEqual((VimMode.Insert, 3), (box.Vim.Mode, box.CaretIndex));
            KeyInput.Type(box, "X");
            Assert.AreEqual("WhyX?", box.Text);
        }
        finally
        {
            review.Window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task SavingAReopenedPullRequestsEarlierCommentLeavesTheNewComposerInCharge() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new CommentFocusGitHub { PendingId = "PRR_1" };
        var review = await OpenCommentFocusReviewAsync(github);
        (Task Entered, TaskCompletionSource Release)? write = null;
        try
        {
            review.StartComment(left: false);
            var first = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            var earlier = CurrentReviewDocument(review.Window);
            KeyInput.Type(first, "First");
            write = github.Hold("thread");
            KeyInput.Send(first, "<C-CR>");
            await WaitForSignal(write.Value.Entered);

            await OpenFixturePullRequestAsync(review.Window, new("checkout", "origin", "github.com/org/main", [], []),
                new(42, "Fix the build", "author", false));
            await WaitFor(() => review.Files.Items.Cast<ReviewBrowserItem>().Any(item => item.Path == "src/app.txt"), review.Window);
            review.OpenFile("src/app.txt");
            await WaitFor(() => review.Diff.Blocks is [DiffBlock { Title: "src/app.txt" }], review.Window);
            Assert.AreNotSame(earlier, CurrentReviewDocument(review.Window), "Reopening the pull request makes a new document.");
            Assert.IsFalse(write.Value.Release.Task.IsCompleted, "The earlier comment's write is still held.");

            review.StartComment(left: false);
            await WaitFor(() => review.Composer is not null, review.Window);
            var box = review.Composer!;
            await CommentFocusReview.Drain();
            Assert.AreSame(box, review.Focused);
            Assert.IsTrue(box is { Text: "First", IsReadOnly: true } && review.Posting, "The reopened composer shows the earlier write.");

            write.Value.Release.SetResult();
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            Assert.AreSame(box, review.Focused, "Saving the earlier comment doesn't take focus from the new one.");
            Assert.AreEqual("", box.Text);
            KeyInput.Type(box, "Second");

            await review.Reload();
            await CommentFocusReview.Drain();
            Assert.AreSame(box, review.Composer, "A reload keeps the new comment's composer.");
            Assert.AreSame(box, review.Focused, "A reload keeps focus in the new comment's composer.");

            KeyInput.Send(box, "<C-CR>");
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            CollectionAssert.AreEqual(new[] { "First", "Second" }, github.Written("addPullRequestReviewThread").Select(call => call.Body).ToArray());
            review.AssertOnCommentedLine(left: false, "after saving the new comment");
        }
        finally
        {
            write?.Release.TrySetResult();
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

    private const string UnknownPending =
        "GitHub didn't say whether you have a pending review. Refresh before commenting so this doesn't start a second one.";

    /// <summary>Resolves or reopens the thread on the first line with Vim keys, which refreshes the conversation.</summary>
    private static async Task RefreshByResolvingAsync(CommentFocusReview review, bool resolved)
    {
        review.ReadSide(left: false);
        var block = (DiffBlock)review.Diff.Blocks.Single();
        review.Diff.RestoreCursor((0, block.Lines.ToList().FindIndex(line => line.RightNumber == 1)));
        KeyInput.Route(review.Window, review.Diff, resolved ? "\\cr" : "\\cR");
        await IdleAsync(review.Window);
        await CommentFocusReview.Drain();
    }

    private static void AssertUnknownPendingCard(CommentFocusReview review, string when)
    {
        Assert.IsTrue(review.Shows(UnknownPending), $"The card asks for a refresh {when}.");
        Assert.IsNull(review.Composer, $"The card has no text box {when}.");
        Assert.IsFalse(review.HasButton("Start a review") || review.HasButton("Comment now") || review.HasButton("Add to review"),
            $"The card offers no way to post {when}.");
    }

    private static void AssertNoPendingComposer(CommentFocusReview review, string when)
    {
        Assert.IsFalse(review.Shows(UnknownPending), $"The card no longer asks for a refresh {when}.");
        Assert.IsNotNull(review.Composer, $"The card has a text box {when}.");
        Assert.IsTrue(review.HasButton("Start a review") && review.HasButton("Comment now"), $"The card can start a review {when}.");
    }

    [TestMethod]
    public Task NewCommentKeyFocusesTheComposerARefreshBroughtBack() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new CommentFocusGitHub { FailPending = true };
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            review.StartComment(left: false);
            await IdleAsync(review.Window);
            await CommentFocusReview.Drain();
            AssertUnknownPendingCard(review, "while GitHub didn't say");

            github.FailPending = false;
            await RefreshByResolvingAsync(review, resolved: true);
            Assert.AreEqual(1, github.Written("resolveReviewThread").Length);
            AssertNoPendingComposer(review, "once GitHub says there's no pending review");

            review.StartComment(left: false);
            await CommentFocusReview.Drain();
            var box = review.Composer!;
            Assert.AreSame(box, review.Focused, "\\ca focuses the text box the refresh brought.");
            KeyInput.Type(box, "Why?");
            Assert.AreEqual("Why?", box.Text, "The text box is ready for typing.");
        }
        finally
        {
            review.Window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task FailedPendingCheckHidesTheComposerUntilARefreshBringsItBack() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new CommentFocusGitHub();
        var review = await OpenCommentFocusReviewAsync(github);
        try
        {
            review.StartComment(left: false);
            var box = await Find<DraftEditor>(review.Diff, box => box.Placeholder == "Write a review comment (Markdown)");
            KeyInput.Type(box, "Why?");
            AssertNoPendingComposer(review, "before the failed check");

            github.FailPending = true;
            await RefreshByResolvingAsync(review, resolved: true);
            Assert.AreEqual(1, github.Written("resolveReviewThread").Length);
            AssertUnknownPendingCard(review, "after GitHub didn't say");

            github.FailPending = false;
            await RefreshByResolvingAsync(review, resolved: false);
            Assert.AreEqual(1, github.Written("unresolveReviewThread").Length);
            AssertNoPendingComposer(review, "once GitHub says again");
            Assert.AreEqual("Why?", review.Composer!.Text, "The draft survives the failed check.");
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
