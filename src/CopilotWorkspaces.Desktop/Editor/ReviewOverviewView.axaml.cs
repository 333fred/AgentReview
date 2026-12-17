using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using CopilotWorkspaces.Core;

namespace CopilotWorkspaces.Desktop.Editor;

public sealed partial class ReviewOverviewView : UserControl
{
    public ReviewOverviewView()
    {
        InitializeComponent();
    }

    internal void Display(PullRequest request, PullRequestDetails details, string repository,
        Func<string, Func<Task>?>? resolveLink = null)
    {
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
        var activity = (details.Comments ?? []).Where(comment => !comment.IsMinimized)
            .Select(comment => (Author: Author(comment.Author), State: (string?)null, comment.Body, Date: (DateTimeOffset?)comment.CreatedAt))
            .Concat(reviews.Where(review => review.SubmittedAt.HasValue)
                .Select(review => (Author: Author(review.Author), State: (string?)FormatState(review.State),
                    review.Body, Date: review.SubmittedAt)))
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Body))
            .OrderByDescending(entry => entry.Date)
            .ToArray();
        if (activity.Length == 0)
        {
            ActivityItems.Children.Add(Muted("No comments or reviews yet."));
        }
        else
        {
            foreach (var entry in activity)
            {
                var heading = entry.State is null ? entry.Author : $"{entry.Author} · {entry.State}";
                var item = new StackPanel();
                item.Children.Add(new Border
                {
                    Classes = { "comment-header" },
                    Child = new SelectableTextBlock
                    {
                        Text = $"{heading} · {entry.Date?.ToLocalTime():g}",
                        FontSize = 12,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = Brush.Parse("#A7ADBA"),
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    },
                });
                var body = MarkdownContent.Render(entry.Body!, resolveLink);
                body.Margin = new Thickness(14, 12);
                item.Children.Add(body);
                ActivityItems.Children.Add(new Border
                {
                    Classes = { "card", "comment" },
                    Child = item,
                });
            }
        }
    }

    private static TextBlock Muted(string text) => new()
    {
        Text = text,
        Classes = { "muted" },
        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
    };

    private static string Author(GitHubAuthor? author) =>
        string.IsNullOrWhiteSpace(author?.Login) ? "[deleted]" : author.Login;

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
