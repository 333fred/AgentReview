using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CopilotWorkspaces.Core;
using CopilotWorkspaces.Desktop.Editor;

namespace CopilotWorkspaces.Desktop;

/// <summary>
/// The viewer's view of a pull request's conversation; each part is null when GitHub couldn't return it.
/// <see cref="PendingKnown"/> separates "no pending review" from "couldn't check".
/// </summary>
internal sealed record PullRequestConversation(string? Viewer, PendingReview? Pending, bool PendingKnown,
    IReadOnlyList<ReviewThread>? Threads, IReadOnlyDictionary<string, IReadOnlyList<ReactionState>>? Reactions);

/// <summary>A new review comment being written on <see cref="Page"/> against the diff of <see cref="Head"/>.</summary>
internal sealed record NewReviewComment(ReviewCommentTarget Target, string Page, string Head);

public sealed partial class ReviewWindow
{
    private CancellationTokenSource? _conversationLoad;
    private object? _commentsPaneKey;

    private void ShowOverview(ReviewDocument document)
    {
        var repository = document.Workspace?.Repository ?? _workspace?.Repository ?? "Pull request";
        var surface = PullRequestComments(document);
        OverviewActions? actions = null;
        if (document.Conversation is { } conversation && surface.React is not null)
        {
            actions = new(conversation.Reactions, conversation.Pending,
                string.Equals(conversation.Viewer, document.Request.Author, StringComparison.OrdinalIgnoreCase),
                text => WriteAsync(document, (directory, repo, token) =>
                    _reviews.AddCommentAsync(directory, repo, document.Details.Id!, text, token)),
                (kind, text) => SubmitReviewAsync(document, kind, text),
                conversation.Pending is { } pending
                    ? () => WriteAsync(document, (directory, repo, token) => _reviews.DiscardReviewAsync(directory, repo, pending.Id, token))
                    : null,
                document.ConversationError);
        }

        ReviewOverview.Display(document.Request, document.Details, repository, surface, actions);
    }

    private CommentSurface PullRequestComments(ReviewDocument document)
    {
        var workspace = document.Workspace ?? _workspace;
        var repository = workspace?.Repository;
        Func<string, Func<Task>?> links = href => repository is null ? null : IssueLink(href, repository);
        if (workspace is null || document.Conversation is null)
            return new(message => Status.Text = message, _drafts) { ResolveLink = links };

        return Comments(workspace.Directory, workspace.Repository, () => _shownReview == document
                ? LoadConversationAsync(document, reloadDetails: true) : Task.CompletedTask,
            links, null);
    }

    private async Task SubmitReviewAsync(ReviewDocument document, ReviewEvent kind, string text)
    {
        var conversation = document.Conversation;
        var pending = conversation?.Pending;
        if (pending is null && conversation?.PendingKnown != true)
            throw new CommandException("GitHub didn't say whether you have a pending review. Refresh and try again.");

        // A review records what was read, so it must target the revision on screen, not one pushed since.
        var head = document.Diff?.Head;
        if (head is null || !string.Equals(head, document.Details.Head, StringComparison.OrdinalIgnoreCase))
            throw new CommandException("The pull request has new commits. Reopen it to review the latest code.");

        await WriteAsync(document, (directory, repository, token) => pending is not null
            ? _reviews.SubmitReviewAsync(directory, repository, pending.Id, kind, text, token)
            : _reviews.SubmitNewReviewAsync(directory, repository, document.Details.Id!, head, kind, text, token));
        Status.Text = kind switch
        {
            ReviewEvent.Approve => "Approved the pull request.",
            ReviewEvent.RequestChanges => "Requested changes.",
            _ => "Submitted your review.",
        };
    }

    /// <summary>Runs a write for the pull request. The comment surface refreshes afterward; failures reach the caller.</summary>
    private Task WriteAsync(ReviewDocument document, Func<string, string, CancellationToken, Task> write) =>
        (document.Workspace ?? _workspace) is { } workspace
            ? write(workspace.Directory, workspace.Repository, CancellationToken.None)
            : throw new InvalidOperationException("The pull request's repository isn't available.");

    /// <summary>
    /// Loads the viewer's pending review, review threads, and reactions for <paramref name="document"/>. These are
    /// secondary to the diff, so failures are reported without disturbing what's shown.
    /// </summary>
    private async Task LoadConversationAsync(ReviewDocument document, bool reloadDetails = false)
    {
        if ((document.Workspace ?? _workspace) is not { } workspace)
            return;

        _conversationLoad?.Cancel();
        using var load = new CancellationTokenSource();
        _conversationLoad = load;
        var token = load.Token;
        try
        {
            var details = reloadDetails
                ? await Task.Run(() => _reviews.LoadPullRequestDetailsAsync(workspace, document.Request.Number, token), token)
                : document.Details;
            var conversation = await Task.Run(() => LoadConversationCoreAsync(workspace, document.Request.Number, details, token), token);
            if (_conversationLoad != load)
                return;

            var moved = details.Head != document.Details.Head || details.Base != document.Details.Base;
            document.Details = details;
            document.Conversation = conversation;
            // Threads anchor to the new head, so the diff they're placed on has to be the new head's too.
            if (moved)
            {
                document.FilesStale = true;
                if (_shownReview == document)
                    _ = RefreshReviewFilesAsync(document);
            }
            document.ConversationError = conversation.Viewer is null || conversation.Threads is null || !conversation.PendingKnown
                ? "Some review state couldn't be loaded from GitHub. Refresh to try again." : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error) when (CommentSurface.IsExpected(error))
        {
            if (_conversationLoad != load)
                return;
            document.ConversationError = $"Couldn't load review state: {CommentSurface.Describe(error)}";
        }
        finally
        {
            if (_conversationLoad == load)
                _conversationLoad = null;
        }

        if (_shownReview == document)
        {
            ShowOverview(document);
            UpdateCommentsPane(force: true);
        }
    }

    private async Task<PullRequestConversation> LoadConversationCoreAsync(ReviewWorkspace workspace, int number,
        PullRequestDetails details, CancellationToken token)
    {
        var directory = workspace.Directory;
        var repository = workspace.Repository;
        var viewer = Optional(() => _reviews.ViewerLoginAsync(directory, repository, token));
        var pending = Known(() => _reviews.LoadPendingReviewAsync(directory, repository, number, token));
        var threads = Optional(() => _reviews.LoadReviewThreadsAsync(workspace, number, token));
        await Task.WhenAll(viewer, pending, threads);
        var subjects = new[] { details.Id }
            .Concat((details.Comments ?? []).Select(comment => comment.Id))
            .Concat((details.Reviews ?? []).Select(review => review.Id))
            .Concat((threads.Result ?? []).SelectMany(thread => thread.Comments).Select(comment => comment.NodeId));
        var reactions = await TryLoadReactionsAsync(directory, repository, subjects, token);
        return new(viewer.Result, pending.Result.Value, pending.Result.Known, threads.Result, reactions);

        static async Task<T?> Optional<T>(Func<Task<T>> load) where T : class? => (await Known(load)).Value;

        static async Task<(T? Value, bool Known)> Known<T>(Func<Task<T>> load) where T : class?
        {
            try
            {
                return (await load(), true);
            }
            catch (Exception error) when (error is CommandException or JsonException or IOException)
            {
                return (null, false);
            }
        }
    }

    private void CommentsToggled(object? sender, RoutedEventArgs args) => UpdateCommentsPane(force: true);

    /// <summary>Opens a comment composer for the diff's selected lines, or the cursor's line.</summary>
    private void StartNewComment()
    {
        if (_shownReview is not { ActivePage: { IsOverview: false } page } document)
            return;
        if (document.Diff is { HasLocalChanges: true } && document.SelectedIterations.Count == 0 && !document.FileSets[""].Anchored)
        {
            Status.Text = "Still matching your uncommitted changes to the pull request head. Try again in a moment.";
            return;
        }

        var target = Diff.DiffSelection is { } selection
            ? ReviewCommentTarget.From(selection.Block, selection.StartRow, selection.EndRow, selection.Side)
            : new(new(page.Path, null), $"File comment on {page.Path}", null, null, false);
        document.NewComment = new(target, page.Path, document.Diff?.Head ?? document.Details.Head);
        CommentsToggle.IsChecked = true;
        UpdateCommentsPane(force: true);
        FocusComposer(DraftKey(document, document.NewComment), top: true);
    }

    /// <summary>Focuses the Comments pane's composer for <paramref name="key"/> once the pane has been laid out.</summary>
    private void FocusComposer(string key, bool top = false) => Dispatcher.UIThread.Post(() =>
    {
        if (CommentsContent.GetVisualDescendants().OfType<DraftEditor>().FirstOrDefault(box => Equals(box.Tag, key)) is { } box)
        {
            box.Focus();
            if (top)
                CommentsScroll.Offset = default;
            else
                box.BringIntoView();
        }
    }, DispatcherPriority.Loaded);

    private string DraftKey(ReviewDocument document, NewReviewComment comment)
    {
        var anchor = comment.Target.Anchor;
        var side = anchor.LeftSide ? "L" : "R";
        return $"thread:{(document.Workspace ?? _workspace)?.Repository}#{document.Request.Number.ToString(CultureInfo.InvariantCulture)}:{comment.Head}:{anchor.Path}:{side}{comment.Target.StartLine?.ToString(CultureInfo.InvariantCulture)}-{comment.Target.Line?.ToString(CultureInfo.InvariantCulture)}";
    }

    private void UpdateCommentsPane(bool force = false)
    {
        var document = DiffPane.IsVisible ? _shownReview : null;
        var page = document?.ActivePage is { IsOverview: false } active ? active : null;
        var threads = page is null ? [] : ThreadsFor(document!, page);
        CommentsToggle.Content = threads.Count == 0 ? "Comments" : $"Comments ({threads.Count.ToString(CultureInfo.CurrentCulture)})";
        CommentsPane.IsVisible = page is not null && CommentsToggle.IsChecked == true;
        if (!CommentsPane.IsVisible)
        {
            _commentsPaneKey = null;
            return;
        }

        // Rebuilding would drop focus from a composer, so only rebuild when what the pane shows changed.
        var key = (document, page, document!.Conversation, document.NewComment, document.Details);
        if (!force && Equals(_commentsPaneKey, key))
            return;
        _commentsPaneKey = key;

        var offset = CommentsScroll.Offset;
        CommentsContent.Children.Clear();
        CommentsContent.Children.Add(new TextBlock { Classes = { "eyebrow" }, Text = "REVIEW COMMENTS" });
        CommentsContent.Children.Add(CommentSurface.Muted(page!.Path, 12));
        var conversation = document.Conversation;
        if (conversation is null)
        {
            CommentsContent.Children.Add(CommentSurface.Muted(document.ConversationError ?? "Loading review threads…"));
            return;
        }

        var surface = PullRequestComments(document);
        if (conversation.Pending is { } pending)
            CommentsContent.Children.Add(PendingBanner(document, pending));

        CommentsContent.Children.Add(NewCommentArea(document, page, surface));
        if (conversation.Threads is null)
            CommentsContent.Children.Add(CommentSurface.Muted("GitHub didn't return this pull request's review threads."));
        else if (threads.Count == 0)
            CommentsContent.Children.Add(CommentSurface.Muted("No review threads on this file."));

        foreach (var thread in threads)
            CommentsContent.Children.Add(ThreadCard(document, page, thread, surface));

        Dispatcher.UIThread.Post(() => CommentsScroll.Offset = offset, DispatcherPriority.Background);
    }

    private static IReadOnlyList<ReviewThread> ThreadsFor(ReviewDocument document, ReviewBrowserItem page)
    {
        if (document.Conversation?.Threads is not { } threads)
            return [];

        var paths = new HashSet<string>(StringComparer.Ordinal) { page.Path };
        if (page.Block is DiffBlock block && ReviewDiffPaths.SidePath(block, right: false) is { } left)
            paths.Add(left);
        return threads.Where(thread => paths.Contains(thread.Path))
            .OrderBy(thread => thread.IsResolved)
            .ThenBy(thread => thread.Line ?? thread.OriginalLine ?? 0)
            .ToArray();
    }

    private Border PendingBanner(ReviewDocument document, PendingReview pending)
    {
        var finish = new Button { Content = "Finish review" };
        ToolTip.SetTip(finish, "Open the overview to submit or discard your pending review");
        finish.Click += (_, _) =>
        {
            document.ActivePage = ReviewBrowserItem.Overview;
            DisplayReviewPage(document);
            UpdateReviewFiles();
            ReviewOverview.FocusReviewSummary();
        };
        var text = CommentSurface.Text(pending.CommentCount switch
        {
            0 => "Pending review · no comments yet",
            1 => "Pending review · 1 unpublished comment",
            _ => $"Pending review · {pending.CommentCount.ToString(CultureInfo.CurrentCulture)} unpublished comments",
        }, 12.5);
        text.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
        var grid = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8, Children = { text, finish } };
        Grid.SetColumn(finish, 1);
        return new Border { Classes = { "composer-card", "pending" }, Padding = new(12, 8), Child = grid };
    }

    private Control NewCommentArea(ReviewDocument document, ReviewBrowserItem page, CommentSurface surface)
    {
        if (document.SelectedIterations.Count > 0)
        {
            return CommentSurface.Muted(
                "Comments anchor to the pull request head. Select All iterations to comment on these lines.", 12.5);
        }

        var head = document.Diff?.Head ?? document.Details.Head;
        if (!string.Equals(head, document.Details.Head, StringComparison.OrdinalIgnoreCase))
        {
            return CommentSurface.Muted(
                "The pull request has new commits. Reopen it to comment on the latest code.", 12.5);
        }

        if (document.NewComment is not { } comment || comment.Page != page.Path || comment.Head != head)
        {
            var start = new Button { Content = "Comment on selected lines" };
            ToolTip.SetTip(start, "Comment on the diff's cursor line or selection (c)");
            start.Click += (_, _) => StartNewComment();
            return start;
        }

        var target = comment.Target;
        if (target.Refusal is { } refusal)
        {
            var refused = new StackPanel { Spacing = 6 };
            var title = CommentSurface.Text(target.Description, 12.5);
            title.FontWeight = FontWeight.SemiBold;
            refused.Children.Add(title);
            refused.Children.Add(CommentSurface.Muted(refusal, 12.5));
            var retry = new Button { Content = "Comment on selected lines" };
            ToolTip.SetTip(retry, "Comment on the diff's cursor line or selection (c)");
            retry.Click += (_, _) => StartNewComment();
            var dismiss = new Button { Classes = { "ghost" }, Content = "Dismiss" };
            dismiss.Click += (_, _) =>
            {
                document.NewComment = null;
                UpdateCommentsPane(force: true);
            };
            refused.Children.Add(new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6, Children = { retry, dismiss },
            });
            return new Border { Classes = { "composer-card" }, Child = refused };
        }

        var workspace = (document.Workspace ?? _workspace)!;
        var conversation = document.Conversation!;
        if (conversation.Pending is null && !conversation.PendingKnown)
        {
            return CommentSurface.Muted(
                "GitHub didn't say whether you have a pending review. Refresh before commenting so this doesn't start a second one.",
                12.5);
        }

        var reference = target.InDiff ? null : target.Reference(workspace.Repository, head);
        string Body(string text) => reference is null ? text : $"{reference}\n\n{text}";
        var key = DraftKey(document, comment);
        List<ComposerAction> actions = [];
        if (conversation.Pending is { } pending)
        {
            actions.Add(new("Add to review", text => AddThreadAsync(pending.Id, text), Accent: true,
                Tip: "Add this comment to your pending review (Ctrl+Enter)"));
        }
        else
        {
            actions.Add(new("Start a review", async text =>
            {
                // A retry after the thread failed reuses the review this started rather than starting another.
                var review = document.Conversation?.Pending
                    ?? await _reviews.StartReviewAsync(workspace.Directory, workspace.Repository, document.Details.Id!, head,
                        CancellationToken.None);
                if (document.Conversation is { } current)
                    document.Conversation = current with { Pending = review };
                await AddThreadAsync(review.Id, text);
            }, Accent: true, Tip: "Start a pending review with this comment; nothing is published until you submit (Ctrl+Enter)"));
            actions.Add(new("Comment now", text => WriteAsync(document, async (directory, repository, token) =>
            {
                await _reviews.CommentNowAsync(directory, repository, document.Details.Id!, head, target.Anchor, Body(text), token);
                Finish();
            }), Tip: "Publish this comment immediately"));
        }

        actions.Add(new("Cancel", _ =>
        {
            Finish();
            _drafts.Remove(key);
            UpdateCommentsPane(force: true);
            return Task.CompletedTask;
        }, AllowEmpty: true, Writes: false));
        var note = target.InDiff || target.Line is null ? null
            : "GitHub only accepts line comments inside the diff's changed hunks, so this is posted as a file comment that "
              + (target.Anchor.LeftSide ? "names the removed lines." : "links to the lines.");
        var panel = new StackPanel { Spacing = 6 };
        var heading = CommentSurface.Text(target.Description, 12.5);
        heading.FontWeight = FontWeight.SemiBold;
        panel.Children.Add(heading);
        panel.Children.Add(surface.Composer(key, "Write a review comment (Markdown)", actions, note,
            SuggestionBase(page, target.InDiff && !target.Anchor.LeftSide, target.StartLine, target.Line)));
        return new Border { Classes = { "composer-card" }, Child = panel };

        void Finish()
        {
            if (document.NewComment == comment)
                document.NewComment = null;
        }

        Task AddThreadAsync(string review, string text) => WriteAsync(document, async (directory, repository, token) =>
        {
            await _reviews.AddReviewThreadAsync(directory, repository, review, target.Anchor, Body(text), token);
            Finish();
        });
    }

    private Border ThreadCard(ReviewDocument document, ReviewBrowserItem page, ReviewThread thread, CommentSurface surface)
    {
        var conversation = document.Conversation!;
        var line = thread.Line ?? thread.OriginalLine;
        var location = thread.IsFileLevel ? "File"
            : line is null ? "Line unknown"
            : thread.StartLine is { } start && start != line
                ? $"Lines {start.ToString(CultureInfo.CurrentCulture)}–{line.Value.ToString(CultureInfo.CurrentCulture)}"
                : $"Line {line.Value.ToString(CultureInfo.CurrentCulture)}";
        var anchors = page.Block is DiffBlock { Anchors: { } map } && !thread.IsLeftSide && !thread.IsOutdated ? map : null;
        var changedLocally = anchors is not null && thread.Line is { } last
            && Enumerable.Range(thread.StartLine ?? last, Math.Max(1, last - (thread.StartLine ?? last) + 1))
                .Any(line => anchors.ToLocal(line) is null);
        var states = new[] { thread.IsResolved ? "Resolved" : null, thread.IsOutdated ? "Outdated" : null,
            thread.IsLeftSide ? "Removed side" : null, changedLocally ? "Changed locally" : null }.OfType<string>();
        var header = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 6 };
        var title = CommentSurface.Text(string.Join(" · ", states.Prepend(location)), 12.5);
        title.FontWeight = FontWeight.SemiBold;
        title.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
        header.Children.Add(title);
        var tools = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 2 };
        Grid.SetColumn(tools, 1);
        header.Children.Add(tools);
        if (!thread.IsFileLevel && thread.Line is { } current && page.Block is DiffBlock block)
        {
            var go = new Button { Classes = { "ghost", "cardTool" }, Content = "Go to line" };
            go.Click += (_, _) =>
            {
                if (anchors is null)
                {
                    RevealLine(block, current, thread.IsLeftSide);
                    return;
                }

                RevealLine(block, anchors.ToLocal(current) ?? anchors.NearestLocal(current), left: false);
                if (changedLocally)
                    Status.Text = "This thread's lines have uncommitted changes; showing where they are now.";
            };
            if (changedLocally)
                ToolTip.SetTip(go, "Your uncommitted changes edited these lines since the pull request head");
            tools.Children.Add(go);
        }

        if (thread.IsResolved ? thread.ViewerCanUnresolve : thread.ViewerCanResolve)
        {
            var resolve = new Button { Classes = { "ghost", "cardTool" }, Content = thread.IsResolved ? "Unresolve" : "Resolve" };
            resolve.Click += async (_, _) => await surface.Run(resolve, () => WriteAsync(document,
                (directory, repository, token) => _reviews.SetThreadResolvedAsync(directory, repository, thread.Id, !thread.IsResolved, token)));
            tools.Children.Add(resolve);
        }

        var panel = new StackPanel { Spacing = 8, Children = { header } };
        // Resolved threads stay collapsed to their header, as on GitHub, until reopened from the header.
        var comments = new StackPanel { Spacing = 8, IsVisible = !thread.IsResolved || document.OpenReplies.Contains(thread.Id) };
        if (thread.IsResolved)
        {
            var show = new Button { Classes = { "ghost", "cardTool" }, Content = comments.IsVisible ? "Hide" : "Show" };
            show.Click += (_, _) =>
            {
                if (!document.OpenReplies.Remove(thread.Id))
                    document.OpenReplies.Add(thread.Id);
                UpdateCommentsPane(force: true);
            };
            tools.Children.Insert(0, show);
        }

        var suggestionBase = SuggestionBase(page, !thread.IsFileLevel && !thread.IsLeftSide && !thread.IsOutdated,
            thread.StartLine, thread.Line);
        foreach (var comment in thread.Comments)
        {
            comments.Children.Add(surface.Card(new(
                JoinDetails(comment.Author, comment.CreatedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)),
                comment.Body, comment.NodeId, ReactionsFor(conversation.Reactions, comment.NodeId, null),
                comment.ViewerDidAuthor ? comment.NodeId : null, comment.IsPending ? "Pending" : null, comment.IsPending,
                suggestionBase)));
        }

        if (thread.ViewerCanReply)
            comments.Children.Add(ReplyArea(document, thread, surface, conversation.Pending, suggestionBase));
        panel.Children.Add(comments);
        return new Border { Classes = { "composer-card" }, Padding = new(10), Child = panel };
    }

    private Control ReplyArea(ReviewDocument document, ReviewThread thread, CommentSurface surface, PendingReview? pending,
        IReadOnlyList<string>? suggestionBase)
    {
        if (pending is null && document.Conversation?.PendingKnown != true)
            return CommentSurface.Muted("Refresh to reply: GitHub didn't say whether you have a pending review.", 12);

        var key = $"reply:{thread.Id}";
        if (!_drafts.ContainsKey(key) && !document.OpenReplies.Contains(key))
        {
            var reply = new Button { Content = "Reply…" };
            reply.Click += (_, _) =>
            {
                document.OpenReplies.Add(key);
                UpdateCommentsPane(force: true);
                FocusComposer(key);
            };
            return reply;
        }

        return surface.Composer(key, ReplyPlaceholder,
        [
            new(pending is null ? "Reply" : "Add reply to review", text => WriteAsync(document, async (directory, repository, token) =>
            {
                await _reviews.ReplyAsync(directory, repository, thread.Id, pending?.Id, text, token);
                document.OpenReplies.Remove(key);
            }), Accent: true, Tip: pending is null ? "Publish this reply (Ctrl+Enter)"
                : "GitHub allows one pending review, so the reply joins it and publishes when you submit (Ctrl+Enter)"),
            new("Cancel", _ =>
            {
                document.OpenReplies.Remove(key);
                _drafts.Remove(key);
                UpdateCommentsPane(force: true);
                return Task.CompletedTask;
            }, AllowEmpty: true, Writes: false),
        ], suggestion: suggestionBase);
    }

    private const string ReplyPlaceholder = "Reply to this thread (Markdown)";

    /// <summary>
    /// The head lines a suggested change on <paramref name="start"/>–<paramref name="line"/> replaces. GitHub only
    /// applies suggestions to current lines on the head side, so other comments get none.
    /// </summary>
    private static IReadOnlyList<string>? SuggestionBase(ReviewBrowserItem page, bool applies, int? start, int? line) =>
        applies && line is { } end && page.Block is DiffBlock block
            ? ReviewCommentTarget.HeadLines(block, start ?? end, end)
            : null;

    private void RevealLine(DiffBlock block, int line, bool left)
    {
        var lines = block.Lines;
        for (var row = 0; row < lines.Count; row++)
        {
            if ((left ? lines[row].LeftNumber : lines[row].RightNumber) == line)
            {
                Diff.RevealRow(block, row);
                Diff.Focus();
                return;
            }
        }

        Status.Text = $"Line {line.ToString(CultureInfo.CurrentCulture)} isn't shown. Turn off Changed lines to see the whole file.";
    }
}
