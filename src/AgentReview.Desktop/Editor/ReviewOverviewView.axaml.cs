using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AgentReview.Core;

namespace AgentReview.Desktop.Editor;

/// <summary>What the overview can do once the viewer's review state and reactions have loaded.</summary>
internal sealed record OverviewActions(IReadOnlyDictionary<string, IReadOnlyList<ReactionState>>? Reactions,
    PendingReview? Pending, bool ViewerIsAuthor, Func<string, Task> Comment, Func<ReviewEvent, string, Task> Submit,
    Func<Task>? Discard, string? Notice = null);

/// <summary>The pull request's review threads, and how to show one in its file's diff.</summary>
internal sealed record OverviewThreads(IReadOnlyList<ReviewThread> Threads, Action<ReviewThread> Open);

/// <summary>A pull request's conversation as GitHub shows it: one timeline, oldest first, beside its metadata.</summary>
public sealed partial class ReviewOverviewView : UserControl
{
    private const int ContextLines = 4;
    private readonly HashSet<string> _expandedThreads = new(StringComparer.Ordinal);

    public ReviewOverviewView()
    {
        InitializeComponent();
        OpenOnGitHub.Click += async (_, _) =>
        {
            if (OpenOnGitHub.Tag is Func<Task> open)
                await open();
        };
    }

    internal void UpdateRepositoryName(string repository) => RepositoryText.Text = repository;

    internal void Display(PullRequest request, PullRequestDetails details, string repository, CommentSurface surface,
        OverviewActions? actions, OverviewThreads? threads, Func<Task> openOnGitHub, string? linkedIssuesUnavailable = null)
    {
        var resolveLink = surface.ResolveLink;
        StateText.Text = request.IsDraft ? "Draft" : details.State switch
        {
            "OPEN" => "Open",
            "MERGED" => "Merged",
            "CLOSED" => "Closed",
            _ => FormatState(details.State),
        };
        StatePill.Background = Brush.Parse(details.State == "MERGED" ? "#B48EAD" : details.State == "CLOSED" ? "#BF616A"
            : request.IsDraft ? "#4F5B66" : "#A3BE8C");
        TitleText.Inlines = [new Avalonia.Controls.Documents.Run(request.Title),
            new Avalonia.Controls.Documents.Run($"  #{request.Number}") { Foreground = Brush.Parse("#65737E"), FontWeight = FontWeight.Normal }];
        RepositoryText.Text = repository;
        var commits = details.Commits ?? [];
        BranchText.Text = $"{request.Author} wants to merge {commits.Length} commit{(commits.Length == 1 ? "" : "s")} into {details.BaseBranch} from {details.HeadBranch}";
        OpenOnGitHub.Tag = openOnGitHub;
        OpenOnGitHub.IsVisible = request.RepositoryIdentity is not null;

        ShowSidebar(details, repository, resolveLink, linkedIssuesUnavailable);

        TimelineItems.Children.Clear();
        TimelineItems.Children.Add(surface.Card(new CommentCardModel(
            ReviewWindow.PostHeading(request.Author, "opened this pull request", details.CreatedAt, null, false),
            string.IsNullOrWhiteSpace(details.Body) ? "No description provided." : details.Body, details.Id,
            ReviewWindow.ReactionsFor(actions?.Reactions, details.Id, null))));

        var allThreads = threads?.Threads ?? [];
        var reviews = details.Reviews ?? [];
        var reviewIds = reviews.Where(review => review.SubmittedAt.HasValue && review.Id is not null)
            .Select(review => review.Id!).ToHashSet(StringComparer.Ordinal);
        var byReview = allThreads.Select(thread => (Thread: thread, First: thread.Comments.FirstOrDefault(comment => !comment.IsPending)))
            .Where(entry => entry.First is not null)
            .GroupBy(entry => entry.First!.ReviewId is { } id && reviewIds.Contains(id) ? id : "")
            .ToDictionary(group => group.Key, group => group.OrderBy(entry => entry.First!.CreatedAt).Select(entry => entry.Thread).ToArray());

        List<(DateTimeOffset? Date, Func<Control> Build)> entries = [];
        foreach (var comment in (details.Comments ?? []).Where(comment => !comment.IsMinimized))
        {
            entries.Add((comment.CreatedAt, () => surface.Card(new CommentCardModel(
                ReviewWindow.PostHeading(comment.Author?.Login, "commented", comment.CreatedAt, comment.AuthorAssociation, comment.Edited),
                comment.Body, comment.Id, ReviewWindow.ReactionsFor(actions?.Reactions, comment.Id, comment.Reactions),
                comment.ViewerDidAuthor ? comment.Id : null))));
        }

        foreach (var review in reviews.Where(review => review.SubmittedAt.HasValue))
        {
            var reviewThreads = review.Id is { } id && byReview.TryGetValue(id, out var found) ? found : [];
            if (string.IsNullOrWhiteSpace(review.Body) && reviewThreads.Length == 0 && review.State == "COMMENTED")
                continue;
            entries.Add((review.SubmittedAt, () => Review(review, reviewThreads)));
        }

        // Threads whose review GitHub didn't list still belong in the conversation, at the time they started.
        foreach (var thread in byReview.GetValueOrDefault("") ?? [])
            entries.Add((thread.Comments.First(comment => !comment.IsPending).CreatedAt, () => Thread(thread)));

        // Commits group as GitHub groups them: consecutive ones on the same day, with nothing else between them.
        var timeline = entries.Select(entry => (entry.Date, entry.Build, Commit: (GitHubCommit?)null))
            .Concat(commits.Where(commit => commit.CommittedAt.HasValue).Select(commit => (Date: commit.CommittedAt, Build: (Func<Control>)null!, Commit: (GitHubCommit?)commit)))
            .OrderBy(entry => entry.Date ?? DateTimeOffset.MinValue)
            .ToArray();
        List<GitHubCommit> run = [];
        foreach (var entry in timeline)
        {
            if (entry.Commit is { } commit)
            {
                if (run.Count > 0 && run[^1].CommittedAt!.Value.ToLocalTime().Date != commit.CommittedAt!.Value.ToLocalTime().Date)
                    FlushCommits();
                run.Add(commit);
                continue;
            }

            FlushCommits();
            TimelineItems.Children.Add(entry.Build());
        }

        FlushCommits();

        TimelineItems.Children.Add(MergeBox(details));

        if (actions is null)
        {
            TimelineItems.Children.Add(Muted("Loading comment and review actions…"));
            return;
        }

        if (actions.Notice is { } notice)
            TimelineItems.Children.Add(Muted(notice));

        if (details.Id is null)
            return;

        TimelineItems.Children.Add(new Border
        {
            Classes = { "composer-card" },
            Child = surface.Composer($"pr:{request.RepositoryIdentity}#{request.Number}", "Leave a comment (Markdown)",
                [new("Comment", actions.Comment, Accent: true, Tip: "Post this comment to the conversation (Ctrl+Enter)")]),
        });
        TimelineItems.Children.Add(ReviewCard(surface, actions, $"review:{request.RepositoryIdentity}#{request.Number}",
            allThreads.Where(thread => thread.Comments.Any(comment => comment.IsPending)).ToArray(), Context,
            thread => Location(thread, thread.Comments[0].IsPending ? "" : "Reply on ")));

        void FlushCommits()
        {
            if (run.Count == 0)
                return;
            TimelineItems.Children.Add(Commits([.. run]));
            run.Clear();
        }

        Control Review(GitHubReview review, IReadOnlyList<ReviewThread> reviewThreads)
        {
            var panel = new StackPanel { Spacing = 10 };
            var action = review.State switch
            {
                "APPROVED" => "approved these changes",
                "CHANGES_REQUESTED" => "requested changes",
                "DISMISSED" => "reviewed (dismissed)",
                _ => "reviewed",
            };
            if (string.IsNullOrWhiteSpace(review.Body))
            {
                panel.Children.Add(Event(ReviewWindow.PostHeading(review.Author?.Login, action, review.SubmittedAt, null, false),
                    review.State));
            }
            else
            {
                panel.Children.Add(surface.Card(new CommentCardModel(
                    ReviewWindow.PostHeading(review.Author?.Login, action, review.SubmittedAt, null, false),
                    review.Body, review.Id, ReviewWindow.ReactionsFor(actions?.Reactions, review.Id, null),
                    Badge: FormatReviewState(review.State))));
            }

            if (reviewThreads.Count > 0)
            {
                var nested = new StackPanel { Spacing = 10, Margin = new Thickness(24, 0, 0, 0) };
                foreach (var thread in reviewThreads)
                    nested.Children.Add(Thread(thread));
                panel.Children.Add(nested);
            }

            return panel;
        }

        Control Thread(ReviewThread thread)
        {
            var panel = new StackPanel();
            var card = new Border { Classes = { "timeline-thread" }, Child = panel };
            var collapsed = thread.IsResolved && !_expandedThreads.Contains(thread.Id);
            var header = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
            header.Children.Add(Location(thread, ""));
            var tags = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            if (thread.IsOutdated)
                tags.Children.Add(ThreadTag("Outdated"));
            if (thread.IsResolved)
            {
                tags.Children.Add(ThreadTag("Resolved"));
                var toggle = new Button { Classes = { "link" }, Content = new TextBlock { Text = collapsed ? "Show" : "Hide", FontSize = 12, Foreground = Brush.Parse("#8FA1B3") } };
                ToolTip.SetTip(toggle, collapsed ? "Show this resolved conversation" : "Hide this resolved conversation");
                toggle.Click += (_, _) =>
                {
                    if (!_expandedThreads.Remove(thread.Id))
                        _expandedThreads.Add(thread.Id);
                    var parent = (Panel)card.Parent!;
                    parent.Children[parent.Children.IndexOf(card)] = Thread(thread);
                };
                tags.Children.Add(toggle);
            }

            Grid.SetColumn(tags, 1);
            header.Children.Add(tags);
            panel.Children.Add(new Border
            {
                Classes = { "thread-header" },
                CornerRadius = collapsed ? new CornerRadius(6) : new CornerRadius(6, 6, 0, 0),
                Child = header,
            });
            if (!collapsed)
            {
                if (Context(thread) is { } context)
                    panel.Children.Add(context);
                var comments = new StackPanel { Spacing = 8, Margin = new Thickness(10) };
                foreach (var comment in thread.Comments.Where(comment => !comment.IsPending))
                {
                    comments.Children.Add(surface.Card(new CommentCardModel(
                        ReviewWindow.PostHeading(comment.Author, "commented", comment.CreatedAt, null, false),
                        comment.Body, comment.NodeId, ReviewWindow.ReactionsFor(actions?.Reactions, comment.NodeId, null),
                        comment.ViewerDidAuthor ? comment.NodeId : null)));
                }

                panel.Children.Add(comments);
            }

            return card;
        }

        Control Location(ReviewThread thread, string prefix)
        {
            var line = thread.IsFileLevel ? null : thread.Line ?? thread.OriginalLine;
            var start = thread.StartLine is { } first && first != line ? $"{first}-" : "";
            var text = new TextBlock
            {
                Text = prefix + (line is null ? thread.Path : $"{thread.Path}:{start}{line}"),
                FontWeight = FontWeight.SemiBold,
                FontSize = 12.5,
                TextTrimming = TextTrimming.PathSegmentEllipsis,
            };
            text.Bind(TextBlock.FontFamilyProperty, this.GetResourceObservable("CodeFont"));
            if (threads is null)
                return text;

            var button = new Button { Classes = { "link" }, Content = text, HorizontalAlignment = HorizontalAlignment.Left };
            ToolTip.SetTip(button, "Open the diff at this comment");
            button.Click += (_, _) => threads.Open(thread);
            return button;
        }
    }

    /// <summary>The last lines of the diff a thread is on, ending with the commented line.</summary>
    private Control? Context(ReviewThread thread)
    {
        if (thread.IsFileLevel || thread.Comments.FirstOrDefault()?.DiffHunk is not { Length: > 0 } hunk)
            return null;

        var lines = hunk.Replace("\r\n", "\n").Split('\n').Where(line => !line.StartsWith("@@", StringComparison.Ordinal))
            .ToArray();
        var count = Math.Max(ContextLines, thread.StartLine is { } start && thread.Line is { } end ? end - start + 1 : 0);
        var shown = lines.TakeLast(Math.Min(count, 20));
        var panel = new StackPanel { Background = Brush.Parse("#2B303B") };
        foreach (var line in shown)
        {
            var row = new SelectableTextBlock
            {
                Text = line.Length == 0 ? " " : line,
                FontSize = 12.5,
                Padding = new Thickness(10, 1),
                TextWrapping = TextWrapping.NoWrap,
            };
            row.Bind(TextBlock.FontFamilyProperty, this.GetResourceObservable("CodeFont"));
            var background = line.StartsWith('+') ? "DiffAdd" : line.StartsWith('-') ? "DiffDelete" : null;
            var border = new Border { Child = row };
            if (background is not null)
                border.Bind(Border.BackgroundProperty, this.GetResourceObservable(background));
            panel.Children.Add(border);
        }

        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = panel,
        };
    }

    /// <param name="linkedIssuesUnavailable">What to say instead of "No linked issues" when they weren't loaded, so it isn't claimed.</param>
    private void ShowSidebar(PullRequestDetails details, string repository, Func<string, Func<Task>?>? resolveLink,
        string? linkedIssuesUnavailable)
    {
        ReviewerItems.Children.Clear();
        var latestReviews = (details.LatestReviews ?? [])
            .Where(review => !string.IsNullOrWhiteSpace(review.Author?.Login))
            .GroupBy(review => review.Author!.Login, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        if (latestReviews.Length == 0)
            ReviewerItems.Children.Add(Muted("No reviews"));
        foreach (var review in latestReviews)
        {
            var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 6 };
            row.Children.Add(new SelectableTextBlock { Text = review.Author?.Login, TextTrimming = TextTrimming.CharacterEllipsis });
            var mark = new TextBlock
            {
                Text = review.State switch { "APPROVED" => "✓", "CHANGES_REQUESTED" => "±", "COMMENTED" => "💬", _ => "•" },
                Foreground = Brush.Parse(review.State == "APPROVED" ? "#A3BE8C"
                    : review.State == "CHANGES_REQUESTED" ? "#BF616A" : "#A7ADBA"),
            };
            ToolTip.SetTip(mark, FormatReviewState(review.State));
            Grid.SetColumn(mark, 1);
            row.Children.Add(mark);
            ReviewerItems.Children.Add(row);
        }

        LabelItems.Children.Clear();
        foreach (var label in details.Labels ?? [])
        {
            LabelItems.Children.Add(new Border
            {
                Background = Brush.Parse("#343D46"),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 3),
                Margin = new Thickness(0, 0, 6, 6),
                Child = new SelectableTextBlock { Text = label.Name, FontSize = 12, Foreground = Brush.Parse("#DFE1E8") },
            });
        }

        if (LabelItems.Children.Count == 0)
            LabelItems.Children.Add(Muted("None yet"));

        DevelopmentItems.Children.Clear();
        foreach (var reference in details.LinkedIssues ?? [])
        {
            if (reference.Url is { } href && resolveLink?.Invoke(href) is { } open
                && ReviewWindow.TryIssueReference(href, repository, out var issueRepository, out var number))
            {
                var button = new Button
                {
                    Classes = { "link" },
                    Content = new TextBlock { Text = $"{issueRepository[(issueRepository.IndexOf('/') + 1)..]} #{number}", Foreground = Brush.Parse("#8FA1B3") },
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                ToolTip.SetTip(button, "Open the issue this pull request closes");
                button.Click += async (_, _) => await open();
                DevelopmentItems.Children.Add(button);
            }
        }

        if (DevelopmentItems.Children.Count == 0)
            DevelopmentItems.Children.Add(Muted(details.LinkedIssues is null && linkedIssuesUnavailable is { } unavailable
                ? unavailable : "No linked issues"));
    }

    private Control Commits(IReadOnlyList<GitHubCommit> commits)
    {
        var author = commits[0].Authors?.FirstOrDefault() is { } first ? first.Login ?? first.Name : null;
        var panel = new StackPanel { Spacing = 4, Margin = new Thickness(8, 0) };
        panel.Children.Add(Event($"{author ?? "Someone"} added {commits.Count} commit{(commits.Count == 1 ? "" : "s")} · "
            + commits[0].CommittedAt!.Value.ToLocalTime().ToString("d", CultureInfo.CurrentCulture), null));
        foreach (var commit in commits)
        {
            var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 12, Margin = new Thickness(22, 0, 0, 0) };
            row.Children.Add(new SelectableTextBlock
            {
                Text = commit.Headline ?? "",
                FontSize = 12.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = Brush.Parse("#C0C5CE"),
            });
            var sha = new SelectableTextBlock { Text = commit.Oid[..Math.Min(7, commit.Oid.Length)], FontSize = 12, Foreground = Brush.Parse("#65737E") };
            sha.Bind(TextBlock.FontFamilyProperty, this.GetResourceObservable("CodeFont"));
            Grid.SetColumn(sha, 1);
            row.Children.Add(sha);
            panel.Children.Add(row);
        }

        return panel;
    }

    /// <summary>A one-line timeline event, such as a review without a summary.</summary>
    private static Control Event(string text, string? state)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8, 0) };
        row.Children.Add(new TextBlock
        {
            Text = state switch { "APPROVED" => "✓", "CHANGES_REQUESTED" => "±", null => "•", _ => "💬" },
            Foreground = Brush.Parse(state == "APPROVED" ? "#A3BE8C" : state == "CHANGES_REQUESTED" ? "#BF616A" : "#A7ADBA"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        row.Children.Add(new SelectableTextBlock { Text = text, Foreground = Brush.Parse("#A7ADBA"), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    private static Border ThreadTag(string text) => new()
    {
        Classes = { "thread-tag" },
        Child = new TextBlock { Text = text, FontSize = 11, Foreground = Brush.Parse("#A7ADBA") },
    };

    /// <summary>Where the pull request stands: its review decision and checks, as GitHub's merge box shows.</summary>
    private static Border MergeBox(PullRequestDetails details)
    {
        var checks = details.Checks ?? [];
        var passed = checks.Count(check => IsPassing(CheckState(check)));
        var failed = checks.Count(check => IsFailing(CheckState(check)));
        var pending = checks.Length - passed - failed;
        var approvals = (details.LatestReviews ?? []).Count(review => review.State == "APPROVED");
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(Row(details.ReviewDecision switch
        {
            "APPROVED" => ("✓", "#A3BE8C", "Changes approved", $"{approvals} approving review{(approvals == 1 ? "" : "s")}"),
            "CHANGES_REQUESTED" => ("±", "#BF616A", "Changes requested", "A reviewer requested changes."),
            "REVIEW_REQUIRED" => ("•", "#EBCB8B", "Review required", "At least one approving review is required."),
            _ => ("•", "#A7ADBA", "No review decision", approvals == 0 ? "No approvals yet." : $"{approvals} approval{(approvals == 1 ? "" : "s")}"),
        }));
        panel.Children.Add(new Border { Height = 1, Background = Brush.Parse("#1A1D23") });
        panel.Children.Add(Row(checks.Length == 0 ? ("•", "#A7ADBA", "No checks", "No checks have been reported.")
            : failed > 0 ? ("✕", "#BF616A", "Some checks were not successful", Counts())
            : pending > 0 ? ("•", "#EBCB8B", "Some checks haven't completed yet", Counts())
            : ("✓", "#A3BE8C", "All checks have passed", Counts())));
        foreach (var check in checks.OrderBy(check => IsPassing(CheckState(check))))
        {
            var state = CheckState(check);
            panel.Children.Add(new SelectableTextBlock
            {
                Text = $"{(IsPassing(state) ? "✓" : IsFailing(state) ? "✕" : "•")}  {CheckName(check)} · {FormatState(state)}",
                FontSize = 12.5,
                Margin = new Thickness(26, 0, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brush.Parse(IsPassing(state) ? "#A3BE8C" : IsFailing(state) ? "#BF616A" : "#EBCB8B"),
            });
        }

        return new Border { Classes = { "card" }, Padding = new Thickness(16), Child = panel };

        string Counts() => $"{passed} passing · {failed} failing · {pending} pending";

        static Control Row((string Mark, string Color, string Title, string Detail) row)
        {
            var grid = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 10 };
            grid.Children.Add(new TextBlock { Text = row.Mark, FontSize = 16, Foreground = Brush.Parse(row.Color), VerticalAlignment = VerticalAlignment.Top });
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(new SelectableTextBlock { Text = row.Title, FontWeight = FontWeight.SemiBold, Foreground = Brush.Parse("#DFE1E8") });
            text.Children.Add(new SelectableTextBlock { Text = row.Detail, FontSize = 12.5, Foreground = Brush.Parse("#A7ADBA"), TextWrapping = TextWrapping.Wrap });
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);
            return grid;
        }
    }

    /// <summary>Scrolls to the review card's summary and focuses it, once the overview has been laid out.</summary>
    public void FocusReviewSummary() => Dispatcher.UIThread.Post(() =>
    {
        if (TimelineItems.GetVisualDescendants().OfType<DraftEditor>()
            .FirstOrDefault(box => box.Tag is string key && key.StartsWith("review:", StringComparison.Ordinal)) is { } box)
        {
            var card = box.GetVisualAncestors().OfType<Border>().FirstOrDefault(border => border.Classes.Contains("composer-card"));
            (card ?? (Control)box).BringIntoView();
            box.Focus();
        }
    }, DispatcherPriority.Loaded);

    private static Border ReviewCard(CommentSurface surface, OverviewActions actions, string key,
        IReadOnlyList<ReviewThread> pendingThreads, Func<ReviewThread, Control?> context, Func<ReviewThread, Control> location)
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

        var panel = new StackPanel { Spacing = 8, Children = { title, summary } };
        if (pending is not null)
        {
            foreach (var thread in pendingThreads)
                panel.Children.Add(PendingComments(thread));
            var shown = pendingThreads.Sum(thread => thread.Comments.Count(comment => comment.IsPending));
            if (shown < pending.CommentCount)
            {
                var missing = pending.CommentCount - shown;
                var warning = CommentSurface.Muted($"{missing} pending comment{(missing == 1 ? "" : "s")} couldn't be loaded here; submitting publishes {(missing == 1 ? "it" : "them")} too.", 12.5);
                warning.Foreground = Brush.Parse("#EBCB8B");
                panel.Children.Add(warning);
            }
        }

        panel.Children.Add(surface.Composer(key,
            actions.ViewerIsAuthor ? "Review summary (Markdown)" : "Review summary (Markdown, optional when approving)", buttons));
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

        Control PendingComments(ReviewThread thread)
        {
            var stack = new StackPanel();
            stack.Children.Add(new Border { Classes = { "thread-header" }, Child = location(thread) });
            if (context(thread) is { } diff)
                stack.Children.Add(diff);
            var comments = new StackPanel { Spacing = 6, Margin = new Thickness(10, 8) };
            foreach (var comment in thread.Comments.Where(comment => comment.IsPending))
                comments.Children.Add(MarkdownContent.Render(comment.Body, surface.ResolveLink));
            stack.Children.Add(comments);
            return new Border { Classes = { "timeline-thread" }, Child = stack };
        }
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
        TextWrapping = TextWrapping.Wrap,
    };

    private static string CheckName(GitHubCheck check) => check.Context ??
        (string.IsNullOrEmpty(check.Workflow) ? check.Name ?? "Unnamed check" : $"{check.Workflow} / {check.Name}");

    private static string? CheckState(GitHubCheck check) => check.State ??
        (check.Status == "COMPLETED" && !string.IsNullOrEmpty(check.Conclusion) ? check.Conclusion : check.Status);

    private static bool IsPassing(string? state) => state is "SUCCESS" or "SUCCESSFUL" or "NEUTRAL" or "SKIPPED";
    private static bool IsFailing(string? state) => state is "FAILURE" or "ERROR" or "TIMED_OUT" or "STARTUP_FAILURE";

    private static string FormatState(string? state) => string.IsNullOrWhiteSpace(state)
        ? "Unknown" : state.Replace('_', ' ').ToLowerInvariant();
}
