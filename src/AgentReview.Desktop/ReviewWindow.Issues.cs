using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using AgentReview.Core;
using AgentReview.Desktop.Editor;

namespace AgentReview.Desktop;

public sealed partial class ReviewWindow
{
    private Issue? _shownIssue;
    private ItemCheckout? _shownIssueCheckout;
    private string? _shownIssueDirectory;
    private string? _shownIssueStatus;

    /// <summary>Whether the shown issue's latest load failed, so its status is an error rather than the issue's own.</summary>
    private bool _shownIssueFailed;
    private string? _issueNotice;
    private readonly CommentDrafts _drafts = new();

    private sealed record IssueView(GitHubIssue Details, IReadOnlyDictionary<string, IReadOnlyList<ReactionState>>? Reactions);

    internal Task OpenIssueAsync(Issue issue) => ShowIssueAsync(issue, refresh: false);

    private async Task ShowIssueAsync(Issue issue, bool refresh, bool activate = true, bool foreground = true,
        Func<bool>? canPublishStatus = null)
    {
        if (issue.Repository is not { } repository)
            return;

        var checkout = ResolveItemCheckout(issue);
        var checkoutDirectory = CheckoutDirectory(issue, checkout);
        var loading = refresh ? "Refreshing issue..." : $"Loading issue #{issue.Number}...";
        _shownIssueFailed = false;
        if (canPublishStatus?.Invoke() != false)
            SetIssueStatus(WithCheckoutNotice(loading, checkout?.Notice));
        var offset = IssuePane.Offset;
        if (!refresh)
        {
            if (foreground)
                ReserveNavigation();
            if (activate)
            {
                _showingChat = false;
                _showingIssue = true;
            }
            _shownIssue = issue;
            _shownIssueCheckout = checkout;
            _shownIssueDirectory = checkoutDirectory;
            IssueTitle.Text = $"#{issue.Number} {issue.Title}";
            IssueContent.Children.Clear();
            IssueContent.Children.Add(IssueText("Loading issue..."));
            IssuePane.Offset = default;
            UpdateDocumentPane(activate);
            if (activate)
                SelectItemTab(issue);
            InvalidateCheckoutSearch();
        }

        List<MarkdownCodeFence> fences = [];
        var directory = checkout is not null ? checkout.Directory ?? Path.GetTempPath()
            : ReviewFor(repository)?.Directory ?? _catalog.FindRepositoryBySlug(repository)?.LocalPath ?? Path.GetTempPath();
        async Task<IssueView> Fetch(CancellationToken token)
        {
            var details = await _reviews.LoadIssueDocumentAsync(directory, repository, issue.Number, token);
            return new IssueView(details, await TryLoadReactionsAsync(directory, repository,
                [details.Id, .. (details.Comments ?? []).Select(comment => comment.Id)], token));
        }

        Action<IssueView> display = view =>
            {
                if (_shownIssue?.Number != issue.Number || _shownIssue.Repository != repository)
                    return;

                var details = view.Details;
                _shownIssue = issue with { Title = details.Title };
                IssueTitle.Text = $"#{issue.Number} {details.Title}";
                IssueContent.Children.Clear();
                var heading = IssueText($"{details.Title} #{issue.Number}", 24);
                heading.FontWeight = FontWeight.SemiBold;
                var open = new Button
                {
                    Classes = { "ghost" },
                    Padding = new Avalonia.Thickness(4, 2),
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
                    Margin = new Avalonia.Thickness(0, 8, 0, 0),
                    Content = new TextBlock { Text = "Open on GitHub ↗", FontSize = 12 },
                };
                open[!Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty] = new DynamicResourceExtension("Base03");
                ToolTip.SetTip(open, "Open this issue in your browser");
                open.Click += OpenIssueOnGitHub;
                var top = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 16 };
                top.Children.Add(heading);
                Grid.SetColumn(open, 1);
                top.Children.Add(open);
                IssueContent.Children.Add(top);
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

                var refreshIssue = () =>
                {
                    // A write can finish after the user moved on; reloading then would cancel the item they opened.
                    if (_shownIssue?.Number == issue.Number && _shownIssue.Repository == repository
                        && UsesSameCheckout(issue, checkout, checkoutDirectory))
                        return ShowIssueAsync(issue, refresh: true);
                    _issueNotice = null;
                    return Task.CompletedTask;
                };
                var surface = Comments(directory, repository, refreshIssue, href => IssueLink(href, repository), fences);
                IssueContent.Children.Add(surface.Card(new(
                    PostHeading(details.Author?.Login, "opened this issue", details.CreatedAt, null, false),
                    details.Body, details.Id, ReactionsFor(view.Reactions, details.Id, details.Reactions))));
                foreach (var comment in comments)
                {
                    IssueContent.Children.Add(surface.Card(new(
                        PostHeading(comment.Author?.Login, "commented", comment.CreatedAt, comment.AuthorAssociation, comment.Edited),
                        comment.Body, comment.Id, ReactionsFor(view.Reactions, comment.Id, comment.Reactions),
                        comment.ViewerDidAuthor ? comment.Id : null)));
                }

                if (details.Id is { } subject)
                    IssueContent.Children.Add(IssueComposer(surface, directory, repository, subject, details.State == "OPEN"));
                SetIssueStatus(WithCheckoutNotice(_issueNotice ?? $"Issue #{issue.Number} · {repository}", checkout?.Notice),
                    _issueStatusAuthority?.IsCurrent == true);
                _issueNotice = null;
                if (refresh)
                {
                    var authority = _issueLoad.Capture();
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (authority.IsCurrent)
                            IssuePane.Offset = offset;
                    }, DispatcherPriority.Background);
                }
            };

        await RunLoadAsync(loading, async (load, authority) =>
        {
            var (applied, _) = await FetchAsync(load, Fetch, display);
            if (!applied || !authority.IsCurrent)
                return;
            var notice = await MarkdownCodeFence.HighlightAsync(fences, load.Token, _reviews.Run);
            if (!load.Token.IsCancellationRequested && authority.IsCurrent && notice is not null)
                SetIssueStatus(WithCheckoutNotice(notice, checkout?.Notice), _issueStatusAuthority?.IsCurrent == true);
        }, onFailure: () =>
            {
                if (refresh || _shownIssue?.Number != issue.Number)
                    return;
                IssueContent.Children.Clear();
                IssueContent.Children.Add(IssueText(_shownIssueStatus ?? "Couldn't load the issue."));
            }, issueSlot: true, checkoutNotice: checkout?.Notice, showStatus: () => _showingIssue, onErrorStatus: failure =>
            {
                _shownIssueFailed = true;
                SetIssueStatus(failure, _issueStatusAuthority?.IsCurrent == true);
            }, statusAuthority: canPublishStatus is null ? null : CaptureStatus(canPublishStatus));
    }

    private void SetIssueStatus(string? message, bool publish = true)
    {
        _shownIssueStatus = message;
        if (_showingIssue && publish)
            Status.Text = message;
    }

    private Border IssueComposer(CommentSurface surface, string directory, string repository, string subject, bool open)
    {
        var key = $"issue:{repository}:{subject}";
        List<ComposerAction> actions = [new("Comment",
            text => _reviews.AddCommentAsync(directory, repository, subject, text, CancellationToken.None),
            Accent: true, Tip: "Post this comment (Ctrl+Enter)")];
        if (open)
        {
            actions.Add(new("Close as completed", text => CloseAsync(text, "COMPLETED"), AllowEmpty: true,
                Tip: "Post any comment you wrote, then close the issue as completed"));
            actions.Add(new("Close as not planned", text => CloseAsync(text, "NOT_PLANNED"), AllowEmpty: true,
                Tip: "Post any comment you wrote, then close the issue as not planned"));
        }
        else
        {
            actions.Add(new("Reopen", text => CloseAsync(text, null), AllowEmpty: true,
                Tip: "Post any comment you wrote, then reopen the issue"));
        }

        return new Border
        {
            Classes = { "composer-card" },
            Child = surface.Composer(key, "Leave a comment (Markdown)", actions),
        };

        async Task CloseAsync(string text, string? reason)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                await _reviews.SetIssueStateAsync(directory, repository, subject, reason, CancellationToken.None);
                return;
            }

            await _reviews.AddCommentAsync(directory, repository, subject, text, CancellationToken.None);
            // The comment is posted, so retrying must not post it again; report a state failure in the status bar.
            _drafts.Text.Remove(key);
            try
            {
                await _reviews.SetIssueStateAsync(directory, repository, subject, reason, CancellationToken.None);
            }
            catch (CommandException error)
            {
                _issueNotice = $"Your comment was posted, but the issue state didn't change: {CommentSurface.Describe(error)}";
            }
        }
    }

    /// <summary>Creates the comment surface for one GitHub conversation; every write refreshes it afterward.</summary>
    private CommentSurface Comments(string directory, string repository, Func<Task> refresh,
        Func<string, Func<Task>?>? resolveLink, List<MarkdownCodeFence>? fences) =>
        new(message => Status.Text = message, _drafts, _work)
        {
            ResolveLink = resolveLink,
            Fences = fences,
            Refresh = refresh,
            React = (subject, content, add) =>
                _reviews.SetReactionAsync(directory, repository, subject, content, add, CancellationToken.None),
            Edit = (comment, body) => _reviews.UpdateCommentAsync(directory, repository, comment, body, CancellationToken.None),
            Delete = comment => _reviews.DeleteCommentAsync(directory, repository, comment, CancellationToken.None),
        };

    /// <summary>Reactions are secondary, so failing to read the viewer's own reactions shouldn't hide the conversation.</summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlyList<ReactionState>>?> TryLoadReactionsAsync(string directory,
        string repository, IEnumerable<string?> subjects, CancellationToken cancellationToken)
    {
        var ids = subjects.OfType<string>().ToArray();
        if (ids.Length == 0)
            return null;
        try
        {
            return await _reviews.LoadReactionsAsync(directory, repository, ids, cancellationToken);
        }
        catch (Exception error) when (error is CommandException or JsonException or IOException)
        {
            return null;
        }
    }

    internal static IReadOnlyList<ReactionState> ReactionsFor(IReadOnlyDictionary<string, IReadOnlyList<ReactionState>>? loaded,
        string? subject, GitHubReaction[]? fallback) =>
        subject is not null && loaded?.TryGetValue(subject, out var reactions) == true
            ? reactions
            : (fallback ?? []).Select(reaction => new ReactionState(reaction.Content, reaction.Users?.TotalCount ?? 0, false)).ToArray();

    internal static string PostHeading(string? login, string action, DateTimeOffset? date, string? association, bool edited) =>
        JoinDetails($"{login ?? "[deleted]"} {action}",
            date?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
            association is null or "NONE" ? null : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(association.ToLowerInvariant().Replace('_', ' ')),
            edited ? "Edited" : null);

    private static string JoinDetails(params string?[] details) => string.Join(" · ", details.OfType<string>());

    private async void OpenIssueOnGitHub(object? sender, RoutedEventArgs args)
    {
        using var busy = _work.Begin();
        if (_shownIssue is { Repository: { } repository } issue
            && !await Launcher.LaunchUriAsync(new Uri($"https://{repository}/issues/{issue.Number}")))
            Status.Text = "Couldn't open the issue in your browser.";
    }

    private static SelectableTextBlock IssueText(string text, double size = 13) =>
        new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };

    // Links are clicked in controls outside the window, which don't count the work they start.
    private Func<Task>? IssueLink(string href, string repository) =>
        TryIssueReference(href, repository, out var target, out var number)
            ? () => Tracked(OpenIssueAsync(new Issue(number, "Issue", "", []) { Repository = target }))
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
