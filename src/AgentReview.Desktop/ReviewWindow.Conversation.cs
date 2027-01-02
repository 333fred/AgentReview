using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AgentReview.Core;
using AgentReview.Desktop.Editor;

namespace AgentReview.Desktop;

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
    private (ReviewDocument Document, Guid? WorkspaceId)? _deferredConversation;
    private object? _inlineCommentsKey;
    private int _inlineCommentsVersion;

    private void ResumeVerifiedConversation(ReviewWorkspace source)
    {
        if (_deferredConversation is not { } deferred
            || deferred.Document.Request.RepositoryIdentity != source.RepositoryIdentity)
            return;

        if (_activeWorkspaceId == deferred.WorkspaceId && _shownReview == deferred.Document)
            Track(LoadConversationAsync(deferred.Document, onlyWhileShown: true));
        else
            _deferredConversation = null;
    }

    private void ShowOverview(ReviewDocument document)
    {
        var repository = ReviewFor(document.Request.RepositoryIdentity)?.Repository
            ?? document.Workspace?.Repository ?? _workspace?.Repository ?? "Pull request";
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

        var threads = document.Conversation?.Threads is { } loaded
            ? new OverviewThreads(loaded, thread => Track(OpenThreadInDiffAsync(document, thread)))
            : null;
        ReviewOverview.Display(document.Request, document.Details, repository, surface, actions, threads,
            () => OpenPullRequestOnGitHubAsync(document),
            document.Origin.Subject is { View: var view } ? $"Couldn't load linked issues from {view.Host}." : null);
    }

    internal Func<Uri, Task<bool>>? LaunchPullRequestUri { get; init; }

    private async Task OpenPullRequestOnGitHubAsync(ReviewDocument document)
    {
        try
        {
            var source = document.Workspace ?? throw new CommandException("The pull request's repository isn't available.");
            var uri = new Uri($"https://{CurrentLive(source).Repository}/pull/{document.Request.Number}");
            if (!await (LaunchPullRequestUri?.Invoke(uri) ?? Launcher.LaunchUriAsync(uri)))
                Status.Text = "Couldn't open the pull request in your browser.";
        }
        catch (CommandException error)
        {
            Status.Text = OneLine(error.Message);
        }
    }

    /// <summary>Shows a thread open in its file's diff, as the overview's links to it ask.</summary>
    private async Task OpenThreadInDiffAsync(ReviewDocument document, ReviewThread thread)
    {
        // Threads are anchored to the pull request head, which only the whole pull request's diff shows.
        if (document.SelectedIterations.Count > 0)
            await SelectIterationsAsync(document, []);
        if (_shownReview != document)
            return;

        var page = document.Files.FirstOrDefault(item => !item.IsDirectory && !item.IsOverview && item.Path == thread.Path)
            ?? document.Files.FirstOrDefault(item => !item.IsDirectory && !item.IsOverview && item.Block is DiffBlock block
                && ReviewDiffPaths.SidePath(block, right: false) == thread.Path);
        if (page is null)
        {
            Status.Text = $"{thread.Path} isn't in the files this pull request shows.";
            return;
        }

        if (!IsThreadOpen(document, thread) && !document.ToggledThreads.Remove(thread.Id))
            document.ToggledThreads.Add(thread.Id);
        _inlineCommentsVersion++;
        document.ActivePage = page;
        UpdateReviewFiles();
        DisplayReviewPage(document);
        UpdateInlineComments(force: true);
        if (page.Block is DiffBlock diff)
        {
            var (line, left) = ThreadLocation(diff, thread);
            Diff.RevealRow(diff, line is { } shown ? Math.Max(0, diff.RowOf(shown, left)) : 0);
        }

        FocusPane(Panes.Document);
    }

    private CommentSurface PullRequestComments(ReviewDocument document)
    {
        var workspace = document.Workspace ?? _workspace;
        var repository = workspace?.Repository;
        Func<string, Func<Task>?> links = href => repository is null ? null
            : IssueLink(href, repository, workspace?.RepositoryIdentity, referenceSource: null);
        if (workspace is null || document.Conversation is null)
            return new(message => Status.Text = message, _drafts, _work) { ResolveLink = links };

        return Comments(workspace.Directory, workspace.Repository, workspace.RepositoryIdentity, () => _shownReview == document
                ? LoadConversationAsync(document, reloadDetails: true) : Task.CompletedTask,
            links, null);
    }

    private async Task SubmitReviewAsync(ReviewDocument document, ReviewEvent kind, string text,
        StatusAuthority? statusAuthority = null)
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
        if (statusAuthority?.IsCurrent != false)
        {
            Status.Text = kind switch
            {
                ReviewEvent.Approve => "Approved the pull request.",
                ReviewEvent.RequestChanges => "Requested changes.",
                _ => "Submitted your review.",
            };
        }
    }

    /// <summary>Runs a write for the pull request. The comment surface refreshes afterward; failures reach the caller.</summary>
    private Task WriteAsync(ReviewDocument document, Func<string, string, CancellationToken, Task> write) =>
        (document.Workspace ?? _workspace) is { } workspace
            ? write(workspace.Directory, CurrentLive(workspace).Repository, CancellationToken.None)
            : throw new InvalidOperationException("The pull request's repository isn't available.");

    /// <summary>
    /// Loads the viewer's pending review, review threads, and reactions for <paramref name="document"/>. These are
    /// secondary to the diff, so failures are reported without disturbing what's shown.
    /// </summary>
    private async Task LoadConversationAsync(ReviewDocument document, bool reloadDetails = false,
        bool onlyWhileShown = false)
    {
        if ((document.Workspace ?? _workspace) is not { } workspace)
            return;
        var subject = document.Origin.For(workspace.Repository, document.Request.Number).Subject;

        if (!onlyWhileShown)
            _deferredConversation = null;
        _conversationLoad?.Cancel();
        using var load = new CancellationTokenSource();
        _conversationLoad = load;
        var token = load.Token;
        var workspaceId = _activeWorkspaceId;
        bool CanApply() => _conversationLoad == load
            && (!onlyWhileShown || _activeWorkspaceId == workspaceId && _shownReview == document);
        try
        {
            workspace = CurrentLive(workspace);
            var details = reloadDetails
                ? await Task.Run(() => _reviews.LoadPullRequestDetailsAsync(workspace, document.Request.Number, token), token)
                : document.Details;
            var conversation = await Task.Run(() => LoadConversationCoreAsync(workspace, document.Request.Number, details, token), token);
            if (!CanApply())
                return;

            if (onlyWhileShown)
                _deferredConversation = null;
            var headMoved = details.Head != document.Details.Head;
            var moved = headMoved || details.Base != document.Details.Base;
            // A force-push can take this review back to a head it already visited.
            if (headMoved)
                document.VisitedHead = null;
            document.Details = details;
            document.Conversation = conversation;
            if (reloadDetails && workspace.RepositoryIdentity is { } identity)
                RecordMovedHead(document, identity);
            // Threads anchor to the new head, so the diff they're placed on has to be the new head's too.
            if (moved)
            {
                document.FilesStale = true;
                if (_shownReview == document)
                    Track(RefreshReviewFilesAsync(document));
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
            if (!CanApply())
                return;
            if (onlyWhileShown)
                _deferredConversation = null;
            if (subject is null)
                document.ConversationError = $"Couldn't load review state: {CommentSurface.Describe(error)}";
            else if (DescribeTargetFailure(subject, error) is { } failure)
                document.ConversationError = failure;
        }
        finally
        {
            if (_conversationLoad == load)
                _conversationLoad = null;
        }

        if (_shownReview == document)
        {
            ShowOverview(document);
            UpdateInlineComments(force: true);
        }

        // A composer waits for the conversation; a load that failed to bring it leaves nothing to focus later.
        if (_composerFocus?.Document == document && document.Conversation is null)
            _composerFocus = null;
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

    /// <summary>
    /// Opens a comment composer under the diff's selected lines, or the cursor's line; with <paramref name="file"/>, a
    /// comment on the whole file above its first line.
    /// </summary>
    private void StartNewComment(bool file = false)
    {
        if (_shownReview is not { ActivePage: { IsOverview: false } page } document)
            return;
        if (document.Diff is { HasLocalChanges: true } && document.SelectedIterations.Count == 0 && !document.FileSets[""].Anchored)
        {
            Status.Text = "Still matching your uncommitted changes to the pull request head. Try again in a moment.";
            return;
        }

        if (document.SelectedIterations.Count > 0)
        {
            Status.Text = "Comments anchor to the pull request head. Select All iterations to comment on these lines.";
            return;
        }

        if (!string.Equals(document.Diff?.Head ?? document.Details.Head, document.Details.Head, StringComparison.OrdinalIgnoreCase))
        {
            Status.Text = "The pull request has new commits. Reopen it to comment on the latest code.";
            return;
        }

        if (page.Block is not DiffBlock)
        {
            Status.Text = "Open a changed file to comment on it.";
            return;
        }

        var selection = file ? null : Diff.DiffSelection;
        var target = selection is { } selected
            ? ReviewCommentTarget.From(selected.Block, selected.StartRow, selected.EndRow, selected.Side)
            : new(new(page.Path, null), $"File comment on {page.Path}", null, null, false);
        document.NewComment = new(target, page.Path, document.Diff?.Head ?? document.Details.Head);
        _composerFocus = target.Refusal is null ? (document, page, document.NewComment, FocusManager?.GetFocusedElement()) : null;
        document.NewCommentShownLine = selection is { } at && target.Refusal is null ? NewCommentLine(at.Block, target) : null;
        UpdateInlineComments(force: true);
    }

    /// <summary>
    /// A new comment whose composer takes focus once it shows, which waits for the conversation to load. Moving focus
    /// or the page first cancels it, so a slow load doesn't pull focus back.
    /// </summary>
    private (ReviewDocument Document, ReviewBrowserItem Page, NewReviewComment Comment, IInputElement? Focused)? _composerFocus;

    /// <summary>
    /// The new comment's card, reused while what it was built from is unchanged so a reload doesn't replace its
    /// editor, which would lose its caret, mode, and undo.
    /// </summary>
    private (object Signature, ReviewDocument Document, NewReviewComment Comment, Border Card)? _newCommentCard;

    /// <summary>
    /// What last took focus, which tells whose control left focus nowhere when a write disables it: a new comment's save
    /// returns focus only when the disabled control was its own.
    /// </summary>
    private Avalonia.Visual? _lastFocused;

    private void FocusRequestedComposer(ReviewDocument document)
    {
        if (_composerFocus is not { } request || request.Document != document)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_composerFocus != request)
                return;
            _composerFocus = null;
            // Starting the comment rebuilds the thread cards, so focus on one of their buttons is cleared, not moved.
            var focused = FocusManager?.GetFocusedElement();
            var unmoved = focused == request.Focused
                || focused is null && request.Focused is Avalonia.Visual recorded && !recorded.IsAttachedToVisualTree();
            if (_shownReview == document && document.ActivePage == request.Page && document.NewComment == request.Comment
                && unmoved && _newCommentCard is { } card
                && card.Comment == request.Comment && card.Card.IsAttachedToVisualTree()
                && card.Card.GetVisualDescendants().OfType<DraftEditor>().FirstOrDefault() is { } box)
            {
                // Asking for a comment again, on a draft left in Normal mode, is for typing into it.
                box.Focus();
                box.StartInsert();
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Focuses the diff's inline composer for <paramref name="key"/> once it has been laid out.</summary>
    private void FocusComposer(string key) => Dispatcher.UIThread.Post(() =>
    {
        if (Diff.GetVisualDescendants().OfType<DraftEditor>().FirstOrDefault(box => Equals(box.Tag, key)) is { } box)
            box.Focus();
    }, DispatcherPriority.Loaded);

    private string DraftKey(ReviewDocument document, NewReviewComment comment)
    {
        var anchor = comment.Target.Anchor;
        var side = anchor.LeftSide ? "L" : "R";
        return $"thread:{(document.Workspace ?? _workspace)?.RepositoryIdentity}#{document.Request.Number.ToString(CultureInfo.InvariantCulture)}:{comment.Head}:{anchor.Path}:{side}{comment.Target.StartLine?.ToString(CultureInfo.InvariantCulture)}-{comment.Target.Line?.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// Shows the shown file's review threads inside its diff, under the lines they're on, with a gutter mark on each
    /// of those lines. Minimized threads, which resolved ones start as, leave only their mark.
    /// </summary>
    private void UpdateInlineComments(bool force = false)
    {
        var document = DiffPane.IsVisible ? _shownReview : null;
        var page = document?.ActivePage is { IsOverview: false } active ? active : null;
        UpdatePendingReviewBar(document, page);
        if (page?.Block is not DiffBlock block)
        {
            _inlineCommentsKey = null;
            return;
        }

        // Rebuilding would drop focus from a composer, so only rebuild when what the diff shows changed.
        var key = (document, page, document!.Conversation, document.NewComment, document.Details, _inlineCommentsVersion, block.Anchors);
        if (!force && Equals(_inlineCommentsKey, key))
            return;
        _inlineCommentsKey = key;

        List<DiffAnnotation> annotations = [];
        List<DiffMark> marks = [];
        // A card replaced while in use, as when the pending review changes, hands its focus to the one replacing it.
        var handOff = _newCommentCard is { Card.IsKeyboardFocusWithin: true } ? _newCommentCard : null;
        if (document.Conversation is not null)
        {
            var surface = PullRequestComments(document);
            foreach (var thread in ThreadsFor(document, page))
            {
                // Threads anchor to the pull request head, so an iteration's diff shows them at the top of the file.
                var (line, left) = document.SelectedIterations.Count > 0 ? (null, false) : ThreadLocation(block, thread);
                var open = IsThreadOpen(document, thread);
                marks.Add(new(line, left, open, thread.IsResolved, thread.Id));
                if (open)
                    annotations.Add(new(ThreadCard(document, page, thread, surface), line, left));
            }

            if (document.NewComment is { } comment && comment.Page == page.Path
                && NewCommentCard(document, page, surface) is { } card)
            {
                // Lines can't be mapped while edits await a rediff, so the card stays where it showed, or where it was
                // asked for, until the rediff refreshes it.
                var line = block.Anchors?.Unavailable is null ? NewCommentLine(block, comment.Target)
                    : document.NewCommentShownLine ?? NewCommentLine(block, comment.Target);
                document.NewCommentShownLine = line;
                annotations.Add(new(card, line, comment.Target.Anchor.LeftSide));
            }
        }

        Diff.SetAnnotations(block, annotations, marks);
        if (handOff is { } old && _newCommentCard is { } current && current.Card != old.Card
            && current.Card.GetVisualDescendants().OfType<DraftEditor>().FirstOrDefault() is { } replacement)
            replacement.Focus();
        if (document.Conversation is not null)
            FocusRequestedComposer(document);
    }

    /// <summary>
    /// The diff line a thread shows under, or null for one that shows above the first line: file comments, and
    /// outdated threads, whose lines are from a revision the diff doesn't show.
    /// </summary>
    private static (int? Line, bool Left) ThreadLocation(DiffBlock block, ReviewThread thread)
    {
        if (thread.IsFileLevel || thread.IsOutdated || thread.Line is not { } line)
            return (null, false);
        return (ShownLine(block, line, thread.IsLeftSide), thread.IsLeftSide);
    }

    /// <summary>The diff line a new comment shows under, or null for a file comment, which shows above the first line.</summary>
    private static int? NewCommentLine(DiffBlock block, ReviewCommentTarget target) =>
        target.Line is { } line ? ShownLine(block, line, target.Anchor.LeftSide) : null;

    /// <summary>
    /// Where a head line, or a base line when <paramref name="left"/>, is in the diff: uncommitted changes move head
    /// lines, and one changed locally shows at the nearest line after it.
    /// </summary>
    private static int ShownLine(DiffBlock block, int line, bool left) =>
        left || block.Anchors is not { } anchors ? line : anchors.ToLocal(line) ?? anchors.NearestLocal(line);

    /// <summary>Set when a refresh was skipped to keep focus in a thread, so it runs once focus returns to the diff.</summary>
    private bool _inlineCommentsStale;

    /// <summary>True while focus is in an inline thread or composer, which a rebuild would take it from.</summary>
    private bool IsEditingInlineComment => FocusManager?.GetFocusedElement() is Avalonia.Visual focused
        && focused != Diff && Diff.IsVisualAncestorOf(focused);

    private static bool IsThreadOpen(ReviewDocument document, ReviewThread thread) =>
        thread.IsResolved == document.ToggledThreads.Contains(thread.Id);

    /// <summary>Minimizes open threads and expands minimized ones.</summary>
    private void ToggleThreads(ReviewDocument document, IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            if (!document.ToggledThreads.Remove(id))
                document.ToggledThreads.Add(id);
        }

        _inlineCommentsVersion++;
        UpdateInlineComments(force: true);
    }

    private void ThreadMarkActivated(DiffBlock block, IReadOnlyList<object> keys)
    {
        if (_shownReview is { } document && document.ActivePage.Block == block)
            ToggleThreads(document, keys.OfType<string>());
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

    /// <summary>Shows a pending review in the iteration bar while a file is open, with a way to finish it.</summary>
    private void UpdatePendingReviewBar(ReviewDocument? document, ReviewBrowserItem? page)
    {
        if (document?.Conversation?.Pending is not { } pending || page is null)
        {
            PendingReviewBar.IsVisible = false;
            return;
        }

        PendingReviewText.Text = pending.CommentCount switch
        {
            0 => "Pending review · no comments yet",
            1 => "Pending review · 1 unpublished comment",
            _ => $"Pending review · {pending.CommentCount.ToString(CultureInfo.CurrentCulture)} unpublished comments",
        };
        PendingReviewBar.IsVisible = true;
    }

    private void FinishPendingReview(object? sender, RoutedEventArgs args)
    {
        if (_shownReview is not { } document)
            return;

        document.ActivePage = ReviewBrowserItem.Overview;
        DisplayReviewPage(document);
        UpdateReviewFiles();
        ReviewOverview.FocusReviewSummary();
    }

    /// <summary>The inline card for the new comment on <paramref name="page"/>, or null when it no longer applies.</summary>
    private Border? NewCommentCard(ReviewDocument document, ReviewBrowserItem page, CommentSurface surface)
    {
        var head = document.Diff?.Head ?? document.Details.Head;
        if (document.NewComment is not { } comment || comment.Page != page.Path || comment.Head != head
            || document.SelectedIterations.Count > 0 || !string.Equals(head, document.Details.Head, StringComparison.OrdinalIgnoreCase))
        {
            _newCommentCard = null;
            return null;
        }

        var conversation = document.Conversation!;
        var signature = (document, page, comment, conversation.Pending?.Id, conversation.PendingKnown, head);
        if (_newCommentCard is not { } card || !Equals(card.Signature, signature))
            _newCommentCard = card = (signature, document, comment, BuildNewCommentCard(document, page, comment, head, surface));
        return card.Card;
    }

    private Border BuildNewCommentCard(ReviewDocument document, ReviewBrowserItem page, NewReviewComment comment, string head,
        CommentSurface surface)
    {
        var target = comment.Target;
        if (target.Refusal is { } refusal)
        {
            var refused = new StackPanel { Spacing = 6 };
            var title = CommentSurface.Text(target.Description, 12.5);
            title.FontWeight = FontWeight.SemiBold;
            refused.Children.Add(title);
            refused.Children.Add(CommentSurface.Muted(refusal, 12.5));
            var dismiss = new Button { Classes = { "ghost" }, Content = "Dismiss" };
            dismiss.Click += (_, _) => Dismiss();
            refused.Children.Add(dismiss);
            return new Border { Classes = { "composer-card" }, Child = refused };
        }

        var workspace = (document.Workspace ?? _workspace)!;
        var conversation = document.Conversation!;
        if (conversation.Pending is null && !conversation.PendingKnown)
        {
            var unknown = new StackPanel { Spacing = 6 };
            unknown.Children.Add(CommentSurface.Muted(
                "GitHub didn't say whether you have a pending review. Refresh before commenting so this doesn't start a second one.",
                12.5));
            var dismiss = new Button { Classes = { "ghost" }, Content = "Dismiss" };
            dismiss.Click += (_, _) => Dismiss();
            unknown.Children.Add(dismiss);
            return new Border { Classes = { "composer-card" }, Child = unknown };
        }

        string Body(string text)
        {
            var reference = target.InDiff ? null : target.Reference(CurrentLive(workspace).Repository, head);
            return reference is null ? text : $"{reference}\n\n{text}";
        }
        var key = DraftKey(document, comment);
        Border? own = null;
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
                var review = document.Conversation?.Pending;
                if (review is null)
                {
                    await WriteAsync(document, async (directory, repository, token) =>
                        review = await _reviews.StartReviewAsync(directory, repository, document.Details.Id!, head, token));
                }
                if (document.Conversation is { } current)
                    document.Conversation = current with { Pending = review };
                await AddThreadAsync(review!.Id, text);
            }, Accent: true, Tip: "Start a pending review with this comment; nothing is published until you submit (Ctrl+Enter)"));
            actions.Add(new("Comment now", text => WriteAsync(document, async (directory, repository, token) =>
            {
                await _reviews.CommentNowAsync(directory, repository, document.Details.Id!, head, target.Anchor, Body(text), token);
                Saved();
            }), Tip: "Publish this comment immediately"));
        }

        actions.Add(new("Cancel", _ =>
        {
            _drafts.Text.Remove(key);
            Dismiss();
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
        own = new Border { Classes = { "composer-card" }, Child = panel };
        return own;

        // A comment asked for again shares this one's draft and write even when its description differs, so it is done too.
        // Another document can share the key, so only this document's is. A refusal has no draft or write, so it is only
        // done when it is this comment.
        void Finish()
        {
            var mine = DraftKey(document, comment);
            bool Same(NewReviewComment other) => other == comment
                || other.Target.Refusal is null && comment.Target.Refusal is null && DraftKey(document, other) == mine;
            if (document.NewComment is { } current && Same(current))
                document.NewComment = null;
            if (_newCommentCard is { } card && card.Document == document && Same(card.Comment))
                _newCommentCard = null;
        }

        // Saving returns to the commented line unless focus moved away from the card on screen, which may have replaced
        // this one. Saving from a button disables it, which leaves focus nowhere rather than somewhere the user chose,
        // unless the disabled button was another card's.
        void Saved()
        {
            var focused = FocusManager?.GetFocusedElement();
            var returning = _newCommentCard is { } live && live.Comment.Target.Refusal is null
                && DraftKey(live.Document, live.Comment) == key && live.Card.IsAttachedToVisualTree()
                && _shownReview == document && document.ActivePage.Path == comment.Page
                && (live.Card.IsKeyboardFocusWithin
                    || focused is null or TopLevel && _lastFocused is { } last && own?.IsVisualAncestorOf(last) == true);
            Finish();
            if (!returning)
                return;

            // Edits awaiting a rediff can't place a head line yet, so they're matched now; failing that, the caret stays.
            // Base lines don't move with edits.
            Diff.RediffNow();
            UpdateInlineComments(force: true);
            Diff.Focus();
            if (document.ActivePage.Block is DiffBlock block && (target.Anchor.LeftSide || block.Anchors?.Unavailable is null)
                && NewCommentLine(block, target) is { } line)
                Diff.RevealLine(block, line, target.Anchor.LeftSide);
        }

        void Dismiss()
        {
            Finish();
            UpdateInlineComments(force: true);
            Diff.Focus();
        }

        Task AddThreadAsync(string review, string text) => WriteAsync(document, async (directory, repository, token) =>
        {
            await _reviews.AddReviewThreadAsync(directory, repository, review, target.Anchor, Body(text), token);
            Saved();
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
        if (changedLocally)
            ToolTip.SetTip(title, "Your uncommitted changes edited these lines since the pull request head");

        if (thread.IsResolved ? thread.ViewerCanUnresolve : thread.ViewerCanResolve)
        {
            var resolve = new Button { Classes = { "ghost", "cardTool" }, Content = thread.IsResolved ? "Unresolve" : "Resolve" };
            ToolTip.SetTip(resolve, thread.IsResolved ? "Reopen this thread (\\cR)" : "Resolve this thread (\\cr)");
            resolve.Click += async (_, _) =>
            {
                using var busy = _work.Begin();
                await surface.Run(resolve, () => SetThreadResolvedAsync(document, thread, !thread.IsResolved));
            };
            tools.Children.Add(resolve);
        }

        var minimize = new Button { Classes = { "ghost", "cardTool" }, Content = "Minimize", Tag = thread.Id };
        ToolTip.SetTip(minimize, "Hide this thread, leaving its mark in the gutter (click the mark to show it again)");
        minimize.Click += (_, _) =>
        {
            ToggleThreads(document, [thread.Id]);
            Diff.Focus();
        };
        tools.Children.Add(minimize);

        var panel = new StackPanel { Spacing = 8, Children = { header } };
        var comments = new StackPanel { Spacing = 8 };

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
        if (!_drafts.Text.ContainsKey(key) && !document.OpenReplies.Contains(key))
        {
            var reply = new Button { Content = "Reply…" };
            reply.Click += (_, _) =>
            {
                document.OpenReplies.Add(key);
                UpdateInlineComments(force: true);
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
                _drafts.Text.Remove(key);
                UpdateInlineComments(force: true);
                Diff.Focus();
                return Task.CompletedTask;
            }, AllowEmpty: true, Writes: false),
        ], suggestion: suggestionBase);
    }

    private const string ReplyPlaceholder = "Reply to this thread (Markdown)";

    /// <summary>Resolves or reopens a thread, which then opens or minimizes as threads in that state start.</summary>
    private Task SetThreadResolvedAsync(ReviewDocument document, ReviewThread thread, bool resolved) =>
        WriteAsync(document, async (directory, repository, token) =>
        {
            await _reviews.SetThreadResolvedAsync(directory, repository, thread.Id, resolved, token);
            document.ToggledThreads.Remove(thread.Id);
        });

    /// <summary>
    /// The head lines a suggested change on <paramref name="start"/>–<paramref name="line"/> replaces. GitHub only
    /// applies suggestions to current lines on the head side, so other comments get none.
    /// </summary>
    private static IReadOnlyList<string>? SuggestionBase(ReviewBrowserItem page, bool applies, int? start, int? line) =>
        applies && line is { } end && page.Block is DiffBlock block
            ? ReviewCommentTarget.HeadLines(block, start ?? end, end)
            : null;

}
