using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.LogicalTree;
using AgentReview.Core;
using AgentReview.Desktop.Input;

namespace AgentReview.Desktop;

/// <summary>The <c>\r</c> review keys, following the user's Neovim review workflow.</summary>
public sealed partial class ReviewWindow
{
    private bool _reviewKeyWriting;

    private static void MapReviewKeys()
    {
        static void Map(string keys, string description, Func<ReviewWindow, ReviewDocument, bool> action) =>
            KeyMap.Map<ReviewWindow>("global", keys, description, (window, _) =>
            {
                return window.ReviewForKeys() is { } document && action(window, document);
            });

        Map("\\rp", "All PR changes", (window, document) => window.SelectIterationsFromKey(document, []));
        Map("\\rP", "Since last review", (window, document) => window.SinceReviewFromKey(document));
        Map("\\rl", "Uncommitted changes", (window, document) => window.UncommittedFromKey(document));
        Map("\\rc", "Choose iterations", (window, _) => window.FocusIterationsFromKey());
        Map("\\rs", "Start review", (window, document) => window.StartReviewFromKey(document));
        Map("\\ru", "Submit review", (window, document) => window.SubmitReviewFromKey(document));
        Map("\\ra", "Approve PR", (window, document) => window.ApproveFromKey(document));
        Map("\\rd", "Discard review (confirm)", (window, document) => window.DiscardReviewFromKey(document));
        Map("\\rm", "Mark file viewed", (window, document) => window.ToggleViewed(document.ActivePage));
        Map("\\rt", "Toggle read-only", (window, document) => window.ToggleReviewReadOnly(document));
    }

    private ReviewDocument? ReviewForKeys() => IsWorkspaceShown && DocumentShown ? _shownReview : null;

    private bool SelectIterationsFromKey(ReviewDocument document, IEnumerable<int> iterations)
    {
        if (!IterationBar.IsVisible || !IterationBar.IsEnabled)
        {
            SetReviewKeyStatus("The pull request's iterations are still loading.");
            return true;
        }

        Track(SelectIterationsAsync(document, iterations));
        return true;
    }

    private bool SinceReviewFromKey(ReviewDocument document)
    {
        if (document.ReviewIterations.Count == 0)
        {
            SetReviewKeyStatus(document.ReviewIterationHint ?? "There are no iterations since your last review.");
            return true;
        }

        return SelectIterationsFromKey(document, document.ReviewIterations);
    }

    private bool UncommittedFromKey(ReviewDocument document)
    {
        if (document.RangeIterations.FirstOrDefault(iteration => iteration.Commit == PullRequestIterations.WorkingTree) is not { } local)
        {
            SetReviewKeyStatus("This pull request's checkout has no uncommitted changes.");
            return true;
        }

        return SelectIterationsFromKey(document, [local.Number]);
    }

    private bool FocusIterationsFromKey()
    {
        if (!IterationBar.IsVisible)
            return false;

        var buttons = IterationBar.GetLogicalDescendants().OfType<ToggleButton>().Where(button => button.IsEffectivelyVisible).ToList();
        var target = buttons.FirstOrDefault(button => button.IsChecked == true) ?? buttons.FirstOrDefault();
        return target?.Focus(NavigationMethod.Directional) ?? false;
    }

    private bool StartReviewFromKey(ReviewDocument document)
    {
        if (document.Conversation is not { } conversation)
        {
            SetReviewKeyStatus("Your review status is still loading.");
            return true;
        }

        if (conversation.Pending is not null)
        {
            SetReviewKeyStatus("Review already started.");
            return true;
        }

        if (document.Diff?.Head is not { } head || !string.Equals(head, document.Details.Head, StringComparison.OrdinalIgnoreCase))
        {
            SetReviewKeyStatus("The pull request has new commits. Reopen it to review the latest code.");
            return true;
        }

        Track(WriteReviewFromKeyAsync(document, async status =>
        {
            await WriteAsync(document, (directory, repository, token) =>
                _reviews.StartReviewAsync(directory, repository, document.Details.Id!, head, token));
            PublishReviewKeyStatus(status, "Review started. Comments are held until you submit it with \\ru.");
        }));
        return true;
    }

    /// <summary>Asks how to submit the pending review; approving submits it, and the others ask for a summary first.</summary>
    private bool SubmitReviewFromKey(ReviewDocument document)
    {
        if (document.Conversation is not { } conversation)
        {
            SetReviewKeyStatus("Your review status is still loading.");
            return true;
        }

        if (conversation.Pending is not { } pending)
        {
            SetReviewKeyStatus("No review started. Use \\rs to start one.");
            return true;
        }

        Track(SubmitReviewFromKeyAsync(document, pending));
        return true;
    }

    private async Task SubmitReviewFromKeyAsync(ReviewDocument document, PendingReview pending)
    {
        InvalidateStatusAuthority();
        var restore = FocusRestorer();
        var choice = await Prompt.SelectAsync("Submit review as:", ["Comment", "Approve", "Request changes"], restore);
        if (choice is null || !SameReview(document, pending))
            return;

        var kind = choice switch { 1 => ReviewEvent.Approve, 2 => ReviewEvent.RequestChanges, _ => ReviewEvent.Comment };
        if (kind == ReviewEvent.Approve)
        {
            Track(WriteReviewFromKeyAsync(document, status =>
                SubmitReviewAsync(document, ReviewEvent.Approve, "", status)));
            return;
        }

        var statusAuthority = BeginReviewKeyStatus();
        var surface = new Editor.CommentSurface(message => PublishReviewKeyStatus(statusAuthority, message), _drafts, _work)
        {
            Refresh = () => _shownReview == document ? LoadConversationAsync(document, reloadDetails: true) : Task.CompletedTask,
        };
        var label = kind == ReviewEvent.Comment ? "Submit review" : "Request changes";
        var composer = surface.Composer(ReviewSummaryKey(document), "Review summary (Markdown)",
            [new(label, async text =>
            {
                await SubmitReviewAsync(document, kind, text, statusAuthority);
                Prompt.Close();
            }, Accent: true, AllowEmpty: kind == ReviewEvent.Comment && pending.CommentCount > 0)]);
        // Esc leaves the summary as a draft, which the overview's review card shares.
        if (composer.GetLogicalDescendants().OfType<Editor.DraftEditor>().FirstOrDefault() is { } editor)
            editor.EscapeInNormal = () => Prompt.Close();
        Prompt.ShowContent($"{label} on #{document.Request.Number}", composer,
            "Ctrl+S or :w submit   Esc in Normal mode closes and keeps the draft", restore);
    }

    private bool ApproveFromKey(ReviewDocument document)
    {
        if (document.Conversation is not { } conversation)
        {
            SetReviewKeyStatus("Your review status is still loading.");
            return true;
        }

        if (string.Equals(conversation.Viewer, document.Request.Author, StringComparison.OrdinalIgnoreCase))
        {
            SetReviewKeyStatus("You can't approve your own pull request.");
            return true;
        }

        Track(WriteReviewFromKeyAsync(document, status => SubmitReviewAsync(document, ReviewEvent.Approve, "", status),
            $"Approving #{document.Request.Number}..."));
        return true;
    }

    private bool DiscardReviewFromKey(ReviewDocument document)
    {
        if (document.Conversation is not { } conversation)
        {
            SetReviewKeyStatus("Your review status is still loading.");
            return true;
        }

        if (conversation.Pending is not { } pending)
        {
            SetReviewKeyStatus("No review started.");
            return true;
        }

        Track(DiscardReviewFromKeyAsync(document, pending));
        return true;
    }

    private async Task DiscardReviewFromKeyAsync(ReviewDocument document, PendingReview pending)
    {
        var statusAuthority = BeginReviewKeyStatus();
        var comments = pending.CommentCount switch
        {
            0 => "",
            1 => " and its unpublished comment",
            _ => $" and its {pending.CommentCount} unpublished comments",
        };
        var choice = await Prompt.SelectAsync($"Discard your pending review of #{document.Request.Number}{comments}?",
            ["Confirm", "Cancel"], FocusRestorer());
        if (choice != 0)
            return;
        if (!SameReview(document, pending))
        {
            PublishReviewKeyStatus(statusAuthority, "The review changed; retry the action.");
            return;
        }

        Track(WriteReviewFromKeyAsync(document, async status =>
        {
            await WriteAsync(document, (directory, repository, token) => _reviews.DiscardReviewAsync(directory, repository, pending.Id, token));
            PublishReviewKeyStatus(status, "Review discarded.");
        }));
    }

    /// <summary>Whether <paramref name="document"/> is still shown with the pending review a prompt was opened for.</summary>
    private bool SameReview(ReviewDocument document, PendingReview pending) =>
        _shownReview == document && document.Conversation?.Pending is { } current && current.Id == pending.Id;

    private Action FocusRestorer()
    {
        var focused = FocusManager?.GetFocusedElement() as Control;
        return () =>
        {
            if (focused is not { IsEffectivelyVisible: true } || !focused.Focus(NavigationMethod.Directional))
                FocusPane(Panes.Document);
        };
    }

    private async Task WriteReviewFromKeyAsync(ReviewDocument document, Func<StatusAuthority, Task> write,
        string? startingStatus = null)
    {
        if (_reviewKeyWriting)
        {
            SetReviewKeyStatus("Your previous review update is still being sent.");
            return;
        }

        var status = BeginReviewKeyStatus(startingStatus);
        _reviewKeyWriting = true;
        try
        {
            await write(status);
            if (status.IsCurrent && _shownReview == document)
                await LoadConversationAsync(document, reloadDetails: true);
        }
        catch (Exception error) when (Editor.CommentSurface.IsExpected(error))
        {
            if (status.IsCurrent)
            {
                if (error is GitHubAuthException auth)
                    ShowAuthExpired(auth.Host);
                PublishReviewKeyStatus(status, error is System.Text.Json.JsonException
                    ? "GitHub's response couldn't be read, so the update may have been applied. Refresh to check."
                    : OneLine(error.Message));
            }
        }
        finally
        {
            _reviewKeyWriting = false;
        }
    }
    private string ReviewSummaryKey(ReviewDocument document) =>
        $"review:{document.Workspace?.Repository ?? _workspace?.Repository ?? "Pull request"}#{document.Request.Number}";

    private bool ToggleReviewReadOnly(ReviewDocument document)
    {
        document.IsReadOnly = Diff.IsReadOnly = !document.IsReadOnly;
        SetReviewKeyStatus(document.IsReadOnly ? "Review files are read-only. Press \\rt to edit them again."
            : "Review files are editable where they match the checkout.");
        return true;
    }

    private void SetReviewKeyStatus(string message) =>
        PublishReviewKeyStatus(BeginReviewKeyStatus(), message);

    private StatusAuthority BeginReviewKeyStatus(string? message = null)
    {
        InvalidateStatusAuthority();
        var authority = CaptureStatus();
        if (message is not null)
            PublishReviewKeyStatus(authority, message);
        return authority;
    }

    private void PublishReviewKeyStatus(StatusAuthority authority, string message)
    {
        if (authority.IsCurrent)
            Status.Text = message;
    }
}
