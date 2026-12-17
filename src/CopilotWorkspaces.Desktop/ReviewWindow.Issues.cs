using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using CopilotWorkspaces.Core;
using CopilotWorkspaces.Desktop.Editor;

namespace CopilotWorkspaces.Desktop;

public sealed partial class ReviewWindow
{
    private Issue? _shownIssue;

    internal async Task OpenIssueAsync(Issue issue)
    {
        if (issue.Repository is not { } repository)
            return;

        CancelTranscript();
        _showingChat = false;
        _shownIssue = issue;
        IssueTitle.Text = $"#{issue.Number} {issue.Title}";
        IssueContent.Children.Clear();
        IssueContent.Children.Add(IssueText("Loading issue..."));
        IssuePane.Offset = default;
        PrototypeToggle.IsChecked = false;
        UpdateDocumentPane();
        SelectItemTab(issue);
        List<MarkdownCodeFence> fences = [];
        var directory = ReviewFor(repository)?.Directory ?? _catalog.FindRepositoryBySlug(repository)?.LocalPath ?? Path.GetTempPath();
        await LoadAsync($"Loading issue #{issue.Number}...",
            token => _reviews.LoadIssueDocumentAsync(directory, repository, issue.Number, token), details =>
            {
                if (_shownIssue != issue)
                    return;

                _shownIssue = issue with { Title = details.Title };
                IssueTitle.Text = $"#{issue.Number} {details.Title}";
                IssueContent.Children.Clear();
                var heading = IssueText($"{details.Title} #{issue.Number}", 24);
                heading.FontWeight = FontWeight.SemiBold;
                IssueContent.Children.Add(heading);
                var comments = (details.Comments ?? []).Where(comment => !comment.IsMinimized).ToArray();
                var state = details.State switch
                {
                    "OPEN" => "Open",
                    "CLOSED" when details.StateReason == "NOT_PLANNED" => "Closed as not planned",
                    "CLOSED" when details.StateReason == "DUPLICATE" => "Closed as duplicate",
                    "CLOSED" when details.StateReason == "COMPLETED" => "Closed as completed",
                    "CLOSED" => "Closed",
                    _ => null,
                };
                var summary = IssueText(JoinDetails(state, repository, $"{comments.Length} {(comments.Length == 1 ? "comment" : "comments")}",
                    details.ClosedAt is { } closed ? $"Closed {closed.ToLocalTime():g}" : null));
                summary.Bind(SelectableTextBlock.ForegroundProperty, new DynamicResourceExtension("Base04"));
                IssueContent.Children.Add(summary);
                List<string> metadata = [];
                if (details.Labels is { Length: > 0 } labels)
                    metadata.Add($"Labels: {string.Join(", ", labels.Select(label => label.Name))}");
                if (details.Assignees?.Select(author => author.Login).OfType<string>().ToArray() is { Length: > 0 } assignees)
                    metadata.Add($"Assignees: {string.Join(", ", assignees)}");
                if (details.Milestone?.Title is { Length: > 0 } milestone)
                    metadata.Add($"Milestone: {milestone}");
                if (metadata.Count > 0)
                    IssueContent.Children.Add(IssueText(string.Join(" · ", metadata)));
                IssueContent.Children.Add(Post(details.Author, "opened this issue", details.CreatedAt, null, false,
                    details.Body, details.Reactions));
                foreach (var comment in comments)
                    IssueContent.Children.Add(Post(comment.Author, "commented", comment.CreatedAt, comment.AuthorAssociation,
                        comment.Edited, comment.Body, comment.Reactions));
                Status.Text = $"Issue #{issue.Number} · {repository}";
            }, () =>
            {
                if (_shownIssue != issue)
                    return;
                IssueContent.Children.Clear();
                IssueContent.Children.Add(IssueText(Status.Text ?? "Couldn't load the issue."));
            }, async (_, token) =>
            {
                var notice = await MarkdownCodeFence.HighlightAsync(fences, token);
                if (!token.IsCancellationRequested && notice is not null)
                    Status.Text = notice;
            });

        Border Post(GitHubAuthor? author, string action, DateTimeOffset? date, string? association, bool edited,
            string? body, GitHubReaction[]? reactions)
        {
            var header = IssueText(JoinDetails($"{author?.Login ?? "[deleted]"} {action}",
                date?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
                association is null or "NONE" ? null : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(association.ToLowerInvariant().Replace('_', ' ')),
                edited ? "Edited" : null));
            header.FontWeight = FontWeight.SemiBold;
            var content = new StackPanel { Spacing = 10 };
            content.Children.Add(MarkdownContent.Render(string.IsNullOrWhiteSpace(body)
                ? "No text provided." : body, href => IssueLink(href, repository), fences));
            var counts = string.Join(" · ", (reactions ?? []).Where(reaction => reaction.Users is { TotalCount: > 0 })
                .Select(reaction => $"{ReactionName(reaction.Content)} {reaction.Users!.TotalCount}"));
            if (counts.Length > 0)
            {
                var text = IssueText(counts, 12);
                text.Bind(SelectableTextBlock.ForegroundProperty, new DynamicResourceExtension("Base04"));
                content.Children.Add(text);
            }
            var card = new Border
            {
                Classes = { "issue-post" },
                CornerRadius = new(7),
                BorderThickness = new(1),
                ClipToBounds = true,
                Child = new StackPanel
                {
                    Children =
                    {
                        new Border { Classes = { "issue-post-header" }, Child = header },
                        new Border { Classes = { "issue-post-body" }, Child = content },
                    },
                },
            };
            card.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Line"));
            return card;
        }
    }

    private static string JoinDetails(params string?[] details) => string.Join(" · ", details.OfType<string>());

    private static string ReactionName(string name) => name switch
    {
        "THUMBS_UP" => "👍", "THUMBS_DOWN" => "👎", "LAUGH" => "😄", "HOORAY" => "🎉",
        "CONFUSED" => "😕", "HEART" => "❤️", "ROCKET" => "🚀", "EYES" => "👀",
        _ => name,
    };

    private async void OpenIssueOnGitHub(object? sender, RoutedEventArgs args)
    {
        if (_shownIssue is { Repository: { } repository } issue
            && !await Launcher.LaunchUriAsync(new Uri($"https://{repository}/issues/{issue.Number}")))
            Status.Text = "Couldn't open the issue in your browser.";
    }

    private static SelectableTextBlock IssueText(string text, double size = 13) =>
        new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };

    private Func<Task>? IssueLink(string href, string repository) =>
        TryIssueReference(href, repository, out var target, out var number)
            ? () => OpenIssueAsync(new Issue(number, "Issue", "", []) { Repository = target })
            : null;

    internal static bool TryIssueReference(string? href, string context, out string repository, out int number)
    {
        repository = "";
        number = 0;
        if (string.IsNullOrWhiteSpace(href) || context.Split('/') is not [var host, _, _]
            || !Uri.TryCreate(new Uri($"https://{context}/"), href, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0
            || !string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.Trim('/').Split('/') is not [var owner, var name, "issues", var item]
            || !int.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out number) || number <= 0
            || !new RepositoryRecord(Guid.Empty, uri.Host, owner, name).HasValidIdentity)
            return false;

        repository = $"{uri.Host}/{owner}/{name}";
        return true;
    }
}
