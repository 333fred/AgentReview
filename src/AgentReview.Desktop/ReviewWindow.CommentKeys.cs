using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AgentReview.Core;
using AgentReview.Desktop.Input;

namespace AgentReview.Desktop;

/// <summary>The <c>\c</c> review comment keys, ported from the git-review.nvim mappings.</summary>
public sealed partial class ReviewWindow
{
    private static void MapCommentKeys()
    {
        KeyMap.Map<Control>("diff", "\\ca", "Add comment", (_, request) => WindowOf(request)?.StartNewCommentFromKey() ?? false);
        KeyMap.Map<Control>("diff", "\\cf", "Add file comment", (_, request) => WindowOf(request)?.StartNewCommentFromKey(file: true) ?? false);
        KeyMap.Map<Control>("diff", "\\co", "Open comment thread", (_, request) => WindowOf(request)?.OpenThreadsAtCursor() ?? false);
        KeyMap.Map<Control>("diff", "\\ct", "Toggle comment threads", (_, request) => WindowOf(request)?.ToggleAllThreads() ?? false);
        KeyMap.Map<Control>("diff", "\\cj", "Next comment", (_, request) => WindowOf(request)?.MoveToThread(forward: true) ?? false);
        KeyMap.Map<Control>("diff", "\\ck", "Previous comment", (_, request) => WindowOf(request)?.MoveToThread(forward: false) ?? false);
        KeyMap.Map<Control>("diff", "\\cr", "Resolve comment thread", (_, request) => WindowOf(request)?.ResolveThreadAtCursor(resolved: true) ?? false);
        KeyMap.Map<Control>("diff", "\\cR", "Reopen comment thread", (_, request) => WindowOf(request)?.ResolveThreadAtCursor(resolved: false) ?? false);
    }

    private bool StartNewCommentFromKey(bool file = false)
    {
        if (_shownReview is not { ActivePage.IsOverview: false })
            return false;

        StartNewComment(file);
        return true;
    }

    /// <summary>The threads with a mark on the diff cursor's line, and the document they belong to.</summary>
    private (ReviewDocument Document, IReadOnlyList<ReviewThread> Threads)? ThreadsAtCursor()
    {
        if (_shownReview is not { ActivePage: { IsOverview: false } page } document)
            return null;

        var ids = Diff.MarksAtCursor().Select(mark => mark.Key).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return (document, ThreadsFor(document, page).Where(thread => ids.Contains(thread.Id)).ToArray());
    }

    /// <summary>Expands the cursor line's threads and moves focus into the first, like opening its comment window.</summary>
    private bool OpenThreadsAtCursor()
    {
        if (ThreadsAtCursor() is not { } found)
            return false;
        if (found.Threads.Count == 0)
        {
            SetReviewKeyStatus("No comment at cursor.");
            return true;
        }

        var closed = found.Threads.Where(thread => !IsThreadOpen(found.Document, thread)).Select(thread => thread.Id).ToArray();
        if (closed.Length > 0)
            ToggleThreads(found.Document, closed);
        var first = found.Threads[0].Id;
        Dispatcher.UIThread.Post(() =>
        {
            if (Diff.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(button => Equals(button.Tag, first) && button.IsEffectivelyVisible) is { } target)
                target.Focus(NavigationMethod.Directional);
        }, DispatcherPriority.Loaded);
        return true;
    }

    /// <summary>Minimizes every thread in the file when any is open, and otherwise expands them all.</summary>
    private bool ToggleAllThreads()
    {
        if (_shownReview is not { ActivePage: { IsOverview: false } page } document)
            return false;

        var threads = ThreadsFor(document, page);
        if (threads.Count == 0)
        {
            SetReviewKeyStatus("No comments on this file.");
            return true;
        }

        var open = threads.Any(thread => IsThreadOpen(document, thread));
        ToggleThreads(document, threads.Where(thread => IsThreadOpen(document, thread) == open).Select(thread => thread.Id));
        if (open)
            Diff.Focus();
        return true;
    }

    private bool MoveToThread(bool forward)
    {
        if (_shownReview is not { ActivePage.IsOverview: false })
            return false;

        if (!Diff.MoveToMark(forward))
            SetReviewKeyStatus(forward ? "No more comments below." : "No more comments above.");
        return true;
    }

    private bool ResolveThreadAtCursor(bool resolved)
    {
        if (ThreadsAtCursor() is not { } found)
            return false;

        var thread = found.Threads.FirstOrDefault(thread => thread.IsResolved != resolved
            && (resolved ? thread.ViewerCanResolve : thread.ViewerCanUnresolve));
        if (thread is null)
        {
            SetReviewKeyStatus(found.Threads.Count == 0 ? "No comment at cursor."
                : resolved ? "No thread here that you can resolve." : "No thread here that you can reopen.");
            return true;
        }

        Track(WriteReviewFromKeyAsync(found.Document, _ => SetThreadResolvedAsync(found.Document, thread, resolved)));
        return true;
    }
}
