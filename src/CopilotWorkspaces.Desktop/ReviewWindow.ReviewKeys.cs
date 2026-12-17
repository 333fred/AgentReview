using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.LogicalTree;
using CopilotWorkspaces.Core;
using CopilotWorkspaces.Desktop.Input;

namespace CopilotWorkspaces.Desktop;

/// <summary>The <c>\r</c> review keys, following the user's Neovim review workflow.</summary>
public sealed partial class ReviewWindow
{
    private static readonly TimeSpan ConfirmWindow = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A review write that the same key, pressed again soon for the same pull request, confirms. The state records
    /// what the prompt described, so a refresh that changes it asks again.
    /// </summary>
    private (ReviewDocument Document, string Keys, string State, long Armed)? _armedReviewKey;
    private bool _reviewKeyWriting;

    private static void MapReviewKeys()
    {
        static void Map(string keys, string description, Func<ReviewWindow, ReviewDocument, bool> action) =>
            KeyMap.Map<ReviewWindow>("global", keys, description, (window, _) =>
            {
                if (window.ReviewForKeys() is not { } document)
                    return false;
                if (window._armedReviewKey is { } armed && (armed.Document != document || armed.Keys != keys))
                    window._armedReviewKey = null;
                return action(window, document);
            });

        Map("\\rp", "All PR changes", (window, document) => window.SelectIterationsFromKey(document, []));
        Map("\\rP", "Since last review", (window, document) => window.SinceReviewFromKey(document));
        Map("\\rl", "Uncommitted changes", (window, document) => window.UncommittedFromKey(document));
        Map("\\rc", "Choose iterations", (window, _) => window.FocusIterationsFromKey());
        Map("\\ru", "Submit review", (window, document) => window.FinishReviewFromKey(document));
        Map("\\ra", "Approve (twice)", (window, document) => window.ApproveFromKey(document));
        Map("\\rd", "Discard review (twice)", (window, document) => window.DiscardReviewFromKey(document));
        Map("\\rm", "Mark file viewed", (window, document) => window.ToggleViewed(document.ActivePage));
        Map("\\rt", "Toggle read-only", (window, document) => window.ToggleReviewReadOnly(document));
    }

    private ReviewDocument? ReviewForKeys() => IsWorkspaceShown && DiffPane.IsVisible ? _shownReview : null;

    private bool SelectIterationsFromKey(ReviewDocument document, IEnumerable<int> iterations)
    {
        if (!IterationBar.IsVisible || !IterationBar.IsEnabled)
        {
            Status.Text = "The pull request's iterations are still loading.";
            return true;
        }

        _ = SelectIterationsAsync(document, iterations);
        return true;
    }

    private bool SinceReviewFromKey(ReviewDocument document)
    {
        if (document.ReviewIterations.Count == 0)
        {
            Status.Text = document.ReviewIterationHint ?? "There are no iterations since your last review.";
            return true;
        }

        return SelectIterationsFromKey(document, document.ReviewIterations);
    }

    private bool UncommittedFromKey(ReviewDocument document)
    {
        if (document.RangeIterations.FirstOrDefault(iteration => iteration.Commit == PullRequestIterations.WorkingTree) is not { } local)
        {
            Status.Text = "This pull request's checkout has no uncommitted changes.";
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

    private bool FinishReviewFromKey(ReviewDocument document)
    {
        if (document.Conversation is null)
        {
            Status.Text = "Your review status is still loading.";
            return true;
        }

        document.ActivePage = ReviewBrowserItem.Overview;
        DisplayReviewPage(document);
        UpdateReviewFiles();
        ReviewOverview.FocusReviewSummary();
        return true;
    }

    private bool ApproveFromKey(ReviewDocument document)
    {
        if (document.Conversation is not { } conversation)
        {
            Status.Text = "Your review status is still loading.";
            return true;
        }

        if (string.Equals(conversation.Viewer, document.Request.Author, StringComparison.OrdinalIgnoreCase))
        {
            Status.Text = "You can't approve your own pull request.";
            return true;
        }

        var key = ReviewSummaryKey(document);
        var summary = _drafts.GetValueOrDefault(key, "");
        if (!Confirmed(document, "\\ra", $"{conversation.Pending?.Id}|{conversation.Pending?.CommentCount}|{document.Details.Head}|{summary}"))
        {
            Status.Text = $"Press \\ra again within {ConfirmWindow.TotalSeconds:0} seconds to approve #{document.Request.Number}"
                + (summary.Length > 0 ? " with your review summary." : ".");
            return true;
        }

        _ = WriteReviewFromKeyAsync(document, async () =>
        {
            await SubmitReviewAsync(document, ReviewEvent.Approve, summary);
            if (_drafts.GetValueOrDefault(key) == summary)
                _drafts.Remove(key);
        });
        return true;
    }

    private bool DiscardReviewFromKey(ReviewDocument document)
    {
        if (document.Conversation?.Pending is not { } pending)
        {
            Status.Text = document.Conversation is null ? "Your review status is still loading." : "You have no pending review.";
            return true;
        }

        if (!Confirmed(document, "\\rd", $"{pending.Id}|{pending.CommentCount}"))
        {
            Status.Text = pending.CommentCount switch
            {
                0 => "Press \\rd again to discard your pending review.",
                1 => "Press \\rd again to discard your pending review and delete its unpublished comment.",
                _ => $"Press \\rd again to discard your pending review and delete its {pending.CommentCount} unpublished comments.",
            };
            return true;
        }

        _ = WriteReviewFromKeyAsync(document, async () =>
        {
            await WriteAsync(document, (directory, repository, token) => _reviews.DiscardReviewAsync(directory, repository, pending.Id, token));
            Status.Text = "Discarded your pending review.";
        });
        return true;
    }

    private bool Confirmed(ReviewDocument document, string keys, string state)
    {
        var now = Environment.TickCount64;
        if (_armedReviewKey is { } armed && armed.Document == document && armed.Keys == keys && armed.State == state
            && now - armed.Armed <= ConfirmWindow.TotalMilliseconds)
        {
            _armedReviewKey = null;
            return true;
        }

        _armedReviewKey = (document, keys, state, now);
        return false;
    }

    private async Task WriteReviewFromKeyAsync(ReviewDocument document, Func<Task> write)
    {
        if (_reviewKeyWriting)
        {
            Status.Text = "Your previous review update is still being sent.";
            return;
        }

        _reviewKeyWriting = true;
        try
        {
            await write();
            if (_shownReview == document)
                await LoadConversationAsync(document, reloadDetails: true);
        }
        catch (Exception error) when (Editor.CommentSurface.IsExpected(error))
        {
            if (error is GitHubAuthException auth)
                ShowAuthExpired(auth.Host);
            Status.Text = error is System.Text.Json.JsonException
                ? "GitHub's response couldn't be read, so the update may have been applied. Refresh to check."
                : OneLine(error.Message);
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
        Status.Text = document.IsReadOnly ? "Review files are read-only. Press \\rt to edit them again."
            : "Review files are editable where they match the checkout.";
        return true;
    }
}
