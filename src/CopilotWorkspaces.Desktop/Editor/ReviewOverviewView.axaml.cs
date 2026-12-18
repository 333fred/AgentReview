using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CopilotWorkspaces.Core;

namespace CopilotWorkspaces.Desktop.Editor;

/// <summary>What the overview can do once the viewer's review state and reactions have loaded.</summary>
internal sealed record OverviewActions(IReadOnlyDictionary<string, IReadOnlyList<ReactionState>>? Reactions,
    PendingReview? Pending, bool ViewerIsAuthor, Func<string, Task> Comment, Func<ReviewEvent, string, Task> Submit,
    Func<Task>? Discard, string? Notice = null);

public sealed partial class ReviewOverviewView : UserControl
{
    public ReviewOverviewView()
    {
        InitializeComponent();
    }

    internal void Display(PullRequest request, PullRequestDetails details, string repository, CommentSurface surface,
        OverviewActions? actions)
    {
        var resolveLink = surface.ResolveLink;
        var state = request.IsDraft ? "Draft" : FormatState(details.State);
        StateText.Text = state;
        StatePill.Background = Brush.Parse(details.State == "CLOSED" ? "#BF616A"
            : request.IsDraft ? "#4F5B66" : "#A3BE8C");
        RepositoryText.Text = repository;
        TitleText.Text = $"{request.Title}  #{request.Number}";
        BranchText.Text = $"Opened by {request.Author} · {details.HeadBranch} → {details.BaseBranch}";
        var description = MarkdownContent.Render(
            string.IsNullOrWhiteSpace(details.Body) ? "No description provided." : details.Body, resolveLink);
        foreach (var reference in details.LinkedIssues ?? [])
        {
            if (reference.Url is { } href && resolveLink?.Invoke(href) is { } open
                && ReviewWindow.TryIssueReference(href, repository, out var issueRepository, out var number))
            {
                var button = new Button { Content = $"Linked issue: {issueRepository[(issueRepository.IndexOf('/') + 1)..]} #{number}" };
                button.Click += async (_, _) => await open();
                description.Children.Add(button);
            }
        }

        if (details.Id is { } subject && surface.React is not null)
        {
            description.Children.Add(surface.Reactions(subject, ReviewWindow.ReactionsFor(actions?.Reactions, subject, null)));
        }

        DescriptionBody.Content = description;

        var checks = details.Checks ?? [];
        var passed = checks.Count(check => IsPassing(CheckState(check)));
        var failed = checks.Count(check => IsFailing(CheckState(check)));
        var pending = checks.Length - passed - failed;
        var comments = (details.Comments ?? []).Count(comment => !comment.IsMinimized);
        var reviews = details.Reviews ?? [];
        var approvals = (details.LatestReviews ?? []).Count(review => review.State == "APPROVED");
        var decision = FormatDecision(details.ReviewDecision);
        ReviewDecisionText.Text = decision;
        ReadinessText.Text = checks.Length == 0 && approvals == 0
            ? "No checks or approvals have been reported."
            : failed > 0 ? "Some checks need attention."
            : decision == "Changes requested" ? "Changes were requested in review."
            : "Review and status signals for this pull request.";
        ChecksSummary.Text = checks.Length == 0 ? "No checks reported"
            : $"{passed} passing · {failed} failing · {pending} pending";
        ConversationSummary.Text = comments == 0 ? "No general comments" : $"{comments} general comments";
        ApprovalsSummary.Text = approvals == 0 ? "No approvals" : $"{approvals} approval{(approvals == 1 ? "" : "s")}";

        ReviewerItems.Children.Clear();
        var latestReviews = (details.LatestReviews ?? [])
            .Where(review => !string.IsNullOrWhiteSpace(review.Author?.Login))
            .GroupBy(review => review.Author!.Login, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        if (latestReviews.Length == 0)
        {
            ReviewerItems.Children.Add(Muted("No review activity yet."));
        }
        else
        {
            foreach (var review in latestReviews)
            {
                ReviewerItems.Children.Add(new SelectableTextBlock
                {
                    Text = $"{review.Author?.Login}: {FormatState(review.State)}",
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Foreground = Brush.Parse(review.State == "APPROVED" ? "#A3BE8C"
                        : review.State == "CHANGES_REQUESTED" ? "#BF616A" : "#C0C5CE"),
                });
            }
        }

        LabelItems.Children.Clear();
        foreach (var label in details.Labels ?? [])
        {
            LabelItems.Children.Add(new Border
            {
                Background = Brush.Parse("#343D46"),
                CornerRadius = new CornerRadius(10),
                Padding = new Avalonia.Thickness(8, 3),
                Margin = new Avalonia.Thickness(0, 0, 6, 6),
                Child = new SelectableTextBlock
                {
                    Text = label.Name,
                    FontSize = 12,
                    Foreground = Brush.Parse("#DFE1E8"),
                },
            });
        }

        if (LabelItems.Children.Count == 0)
        {
            LabelItems.Children.Add(Muted("No labels"));
        }

        CheckItems.Children.Clear();
        if (checks.Length == 0)
        {
            CheckItems.Children.Add(Muted("No checks reported."));
        }
        else
        {
            foreach (var check in checks)
            {
                var stateText = FormatState(CheckState(check));
                CheckItems.Children.Add(new SelectableTextBlock
                {
                    Text = $"{CheckName(check)} · {stateText}",
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Foreground = Brush.Parse(IsPassing(CheckState(check)) ? "#A3BE8C"
                        : IsFailing(CheckState(check)) ? "#BF616A" : "#EBCB8B"),
                });
            }
        }

        ActivityItems.Children.Clear();
        var entries = (details.Comments ?? []).Where(comment => !comment.IsMinimized)
            .Select(comment => (Date: (DateTimeOffset?)comment.CreatedAt, Card: new CommentCardModel(
                ReviewWindow.PostHeading(comment.Author?.Login, "commented", comment.CreatedAt, comment.AuthorAssociation, comment.Edited),
                comment.Body, comment.Id, ReviewWindow.ReactionsFor(actions?.Reactions, comment.Id, comment.Reactions),
                comment.ViewerDidAuthor ? comment.Id : null)))
            .Concat(reviews.Where(review => review.SubmittedAt.HasValue && !string.IsNullOrWhiteSpace(review.Body))
                .Select(review => (Date: review.SubmittedAt, Card: new CommentCardModel(
                    ReviewWindow.PostHeading(review.Author?.Login, "reviewed", review.SubmittedAt, null, false),
                    review.Body, review.Id, ReviewWindow.ReactionsFor(actions?.Reactions, review.Id, null),
                    Badge: FormatReviewState(review.State)))))
            .OrderBy(entry => entry.Date)
            .ToArray();
        if (entries.Length == 0)
        {
            ActivityItems.Children.Add(Muted("No comments or reviews yet."));
        }

        foreach (var entry in entries)
        {
            ActivityItems.Children.Add(surface.Card(entry.Card));
        }

        if (actions is null)
        {
            ActivityItems.Children.Add(Muted("Loading comment and review actions…"));
            return;
        }

        if (actions.Notice is { } notice)
        {
            ActivityItems.Children.Add(Muted(notice));
        }

        if (details.Id is null)
        {
            return;
        }

        ActivityItems.Children.Add(new Border
        {
            Classes = { "composer-card" },
            Child = surface.Composer($"pr:{repository}#{request.Number}", "Leave a comment (Markdown)",
                [new("Comment", actions.Comment, Accent: true, Tip: "Post this comment to the conversation (Ctrl+Enter)")]),
        });
        ActivityItems.Children.Add(ReviewCard(surface, actions, $"review:{repository}#{request.Number}"));
    }

    /// <summary>Scrolls to the review card's summary and focuses it, once the overview has been laid out.</summary>
    public void FocusReviewSummary() => Dispatcher.UIThread.Post(() =>
    {
        if (ActivityItems.GetVisualDescendants().OfType<DraftEditor>()
            .FirstOrDefault(box => box.Tag is string key && key.StartsWith("review:", StringComparison.Ordinal)) is { } box)
        {
            var card = box.GetVisualAncestors().OfType<Border>().FirstOrDefault(border => border.Classes.Contains("composer-card"));
            (card ?? (Control)box).BringIntoView();
            box.Focus();
        }
    }, DispatcherPriority.Loaded);

    private static Border ReviewCard(CommentSurface surface, OverviewActions actions, string key)
    {
        var pending = actions.Pending;
        var hasComments = pending is { CommentCount: > 0 };
        var title = new TextBlock
        {
            Text = pending is null ? "Review" : "Finish your review",
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
        };
        var summary = CommentSurface.Muted(pending switch
        {
            null => "Submit a review with a summary. Add line comments from the diff with \\ca, or file comments with \\cf.",
            { CommentCount: 0 } => "You have a pending review with no comments yet.",
            { CommentCount: 1 } => "Your pending review has 1 comment. Submitting it publishes the comment.",
            _ => $"Your pending review has {pending.CommentCount} comments. Submitting it publishes them.",
        }, 12.5);
        List<ComposerAction> buttons =
        [
            new("Submit review", text => actions.Submit(ReviewEvent.Comment, text),
                Accent: true, AllowEmpty: hasComments,
                Tip: hasComments ? "Publish the review without approving or requesting changes"
                    : "Publish the summary as a review without approving or requesting changes"),
        ];
        if (!actions.ViewerIsAuthor)
        {
            buttons.Add(new("Approve", text => actions.Submit(ReviewEvent.Approve, text), AllowEmpty: true,
                Tip: "Publish the review and approve the pull request"));
            buttons.Add(new("Request changes", text => actions.Submit(ReviewEvent.RequestChanges, text),
                AllowEmpty: hasComments, Tip: "Publish the review and request changes before merging"));
        }

        var composer = surface.Composer(key,
            actions.ViewerIsAuthor ? "Review summary (Markdown)" : "Review summary (Markdown, optional when approving)", buttons);
        var panel = new StackPanel { Spacing = 8, Children = { title, summary, composer } };
        if (pending is not null && actions.Discard is { } discard)
        {
            var button = new Button { Classes = { "ghost", "danger" }, Content = "Discard pending review" };
            ToolTip.SetTip(button, "Delete your pending review and its unpublished comments");
            button.Click += async (_, _) =>
            {
                // Discarding deletes unpublished comments, so the first click only arms it.
                if (button.Tag is null)
                {
                    button.Tag = true;
                    button.Content = $"Confirm: delete {pending.CommentCount} pending comment{(pending.CommentCount == 1 ? "" : "s")}";
                    return;
                }

                await surface.Run(button, discard);
            };
            panel.Children.Add(button);
        }

        return new Border { Classes = { "composer-card" }, Child = panel };
    }

    private static string FormatReviewState(string state) => state switch
    {
        "APPROVED" => "Approved",
        "CHANGES_REQUESTED" => "Changes requested",
        "COMMENTED" => "Commented",
        "DISMISSED" => "Dismissed",
        _ => FormatState(state),
    };

    private static TextBlock Muted(string text) => new()
    {
        Text = text,
        Classes = { "muted" },
        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
    };

    private static string CheckName(GitHubCheck check) => check.Context ??
        (string.IsNullOrEmpty(check.Workflow) ? check.Name ?? "Unnamed check" : $"{check.Workflow} / {check.Name}");

    private static string? CheckState(GitHubCheck check) => check.State ??
        (check.Status == "COMPLETED" && !string.IsNullOrEmpty(check.Conclusion) ? check.Conclusion : check.Status);

    private static bool IsPassing(string? state) => state is "SUCCESS" or "SUCCESSFUL" or "NEUTRAL" or "SKIPPED";
    private static bool IsFailing(string? state) => state is "FAILURE" or "ERROR" or "TIMED_OUT" or "STARTUP_FAILURE";

    private static string FormatDecision(string? decision) => decision switch
    {
        "APPROVED" => "Approved",
        "CHANGES_REQUESTED" => "Changes requested",
        "REVIEW_REQUIRED" => "Review required",
        _ => "No decision reported",
    };

    private static string FormatState(string? state) => string.IsNullOrWhiteSpace(state)
        ? "Unknown" : state.Replace('_', ' ').ToLowerInvariant();
}
