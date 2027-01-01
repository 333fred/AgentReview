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

    internal Task OpenIssueAsync(Issue issue) => ShowIssueAsync(issue, OriginHere(issue.Repository, issue.Number), refresh: false);

    private async Task ShowIssueAsync(Issue issue, LoadOrigin origin, bool refresh, bool activate = true, bool foreground = true,
        StatusAuthority? statusAuthority = null, ReviewWorkspace? referenceSource = null, bool statusReserved = false)
    {
        var loadSubject = origin.Subject;
        if (issue.RepositoryIdentity is not { } identity)
        {
            if (statusAuthority?.IsCurrent != false && (activate || _showingIssue))
                Status.Text = "Refresh this repository successfully before opening its cached issues.";
            return;
        }
        var navigation = !refresh && foreground ? ReserveNavigation(paneSwitch: statusReserved) : _navigation.Capture();
        var sourceStatus = statusAuthority ?? CaptureStatus();
        // In a target view the load holds the status while it reads another repository, so a file chosen meanwhile takes
        // the status from it rather than being reported over once the load goes on.
        if (loadSubject is not null && !refresh && foreground)
        {
            _issueStatusAuthority = sourceStatus;
            _issueStatusRestorable = sourceStatus.IsCurrent;
            statusAuthority = sourceStatus;
        }
        ReviewWorkspace? source;
        try
        {
            source = await ResolveIssueSourceAsync(identity, referenceSource);
        }
        catch (Exception error) when (error is CommandException or IOException or JsonException or UnauthorizedAccessException)
        {
            if (navigation.IsCurrent && sourceStatus.IsCurrent && (activate || _showingIssue)
                && (loadSubject is null ? $"Couldn't open issue: {OneLine(error.Message)}" : DescribeTargetFailure(loadSubject, error, "open"))
                    is { } failure)
            {
                Status.Text = failure;
                if (error is GitHubAuthException auth)
                    ShowAuthExpired(auth.Host);
            }
            return;
        }
        if (!navigation.IsCurrent)
            return;
        if (source is null)
        {
            if (statusAuthority?.IsCurrent != false && (activate || _showingIssue))
                Status.Text = "Refresh this repository successfully before opening its cached issues.";
            return;
        }
        referenceSource = source;
        var repository = source.Repository;

        var checkout = ResolveItemCheckout(issue);
        var checkoutDirectory = CheckoutDirectory(issue, checkout);
        var loading = refresh ? "Refreshing issue..." : $"Loading issue #{issue.Number}...";
        _shownIssueFailed = false;
        if (statusAuthority?.IsCurrent != false)
            SetIssueStatus(WithCheckoutNotice(loading, checkout?.Notice));
        var offset = IssuePane.Offset;
        if (!refresh)
        {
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
            : source.Directory;
        async Task<IssueView> Fetch(CancellationToken token)
        {
            var details = await _reviews.LoadIssueDocumentAsync(directory, repository, issue.Number, token);
            return new IssueView(details, await TryLoadReactionsAsync(directory, repository,
                [details.Id, .. (details.Comments ?? []).Select(comment => comment.Id)], token));
        }

        // A newer issue can take the status slot before this load is cancelled, so the load reports only while its own status holds.
        StatusAuthority? loadStatus = null;
        Action<IssueView> display = view =>
            {
                if (_shownIssue?.Number != issue.Number || _shownIssue.RepositoryIdentity != identity)
                    return;

                var details = view.Details;
                _shownIssue = issue with { Title = details.Title };
                // A target's tab starts as the page listed it, so it takes the issue's state from its details.
                if (loadSubject?.View is { Item: Issue listed } target && _target == target
                    && listed.Number == issue.Number && listed.RepositoryIdentity == identity)
                {
                    target.Item = listed with { Title = details.Title, State = details.State };
                    DisplayItemTabs();
                }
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
                open.Click += async (_, _) => await OpenIssueOnGitHubAsync(identity, issue.Number, referenceSource, origin);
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
                    if (_shownIssue?.Number == issue.Number && _shownIssue.RepositoryIdentity == identity
                        && UsesSameCheckout(issue, checkout, checkoutDirectory))
                    {
                        ClaimTargetNavigation();
                        return ShowIssueAsync(issue, origin, refresh: true, referenceSource: referenceSource);
                    }
                    _issueNotice = null;
                    return Task.CompletedTask;
                };
                var surface = Comments(directory, repository, identity, refreshIssue,
                    href => IssueLink(href, repository, identity, referenceSource), fences,
                    referenceSource);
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
                    IssueContent.Children.Add(IssueComposer(surface, directory, identity, subject, details.State == "OPEN", referenceSource));
                SetIssueStatus(WithCheckoutNotice(_issueNotice ?? $"Issue #{issue.Number} · {repository}", checkout?.Notice),
                    loadStatus?.IsCurrent == true);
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

        await RunLoadAsync(loading, origin, async (load, authority) =>
        {
            loadStatus = _issueStatusAuthority;
            var (applied, _) = await FetchAsync(load, Fetch, display);
            if (!applied || !authority.IsCurrent)
                return;
            var notice = await MarkdownCodeFence.HighlightAsync(fences, load.Token, _reviews.Run);
            if (!load.Token.IsCancellationRequested && authority.IsCurrent && notice is not null)
                SetIssueStatus(WithCheckoutNotice(notice, checkout?.Notice), loadStatus?.IsCurrent == true);
        }, onFailure: () =>
            {
                if (refresh || _shownIssue?.Number != issue.Number)
                    return;
                IssueContent.Children.Clear();
                IssueContent.Children.Add(IssueText(_shownIssueStatus ?? "Couldn't load the issue."));
            }, issueSlot: true, checkoutNotice: checkout?.Notice, showStatus: () => _showingIssue, onErrorStatus: failure =>
            {
                _shownIssueFailed = true;
                SetIssueStatus(failure, loadStatus?.IsCurrent == true);
            }, statusAuthority: statusAuthority, itemLoad: true);
    }

    private void SetIssueStatus(string? message, bool publish = true)
    {
        _shownIssueStatus = message;
        if (_showingIssue && publish)
            Status.Text = message;
    }

    private Border IssueComposer(CommentSurface surface, string directory, string identity, string subject, bool open,
        ReviewWorkspace? referenceSource)
    {
        var key = $"issue:{identity}:{subject}";
        List<ComposerAction> actions = [new("Comment",
            async text => await _reviews.AddCommentAsync(directory, await CurrentLiveNameAsync(identity, referenceSource), subject, text, CancellationToken.None),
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
                await _reviews.SetIssueStateAsync(directory, await CurrentLiveNameAsync(identity, referenceSource), subject, reason, CancellationToken.None);
                return;
            }

            await _reviews.AddCommentAsync(directory, await CurrentLiveNameAsync(identity, referenceSource), subject, text, CancellationToken.None);
            // The comment is posted, so retrying must not post it again; report a state failure in the status bar.
            _drafts.Text.Remove(key);
            try
            {
                await _reviews.SetIssueStateAsync(directory, await CurrentLiveNameAsync(identity, referenceSource), subject, reason, CancellationToken.None);
            }
            catch (Exception error) when (CommentSurface.IsExpected(error))
            {
                _issueNotice = $"Your comment was posted, but the issue state didn't change: {CommentSurface.Describe(error)}";
            }
        }
    }

    /// <summary>Creates the comment surface for one GitHub conversation; every write refreshes it afterward.</summary>
    private CommentSurface Comments(string directory, string repository, string? identity, Func<Task> refresh,
        Func<string, Func<Task>?>? resolveLink, List<MarkdownCodeFence>? fences, ReviewWorkspace? referenceSource = null) =>
        new(message => Status.Text = message, _drafts, _work)
        {
            ResolveLink = resolveLink,
            Fences = fences,
            Refresh = refresh,
            React = async (subject, content, add) =>
                await _reviews.SetReactionAsync(directory, await CurrentLiveNameAsync(identity, referenceSource), subject, content, add, CancellationToken.None),
            Edit = async (comment, body) => await _reviews.UpdateCommentAsync(directory, await CurrentLiveNameAsync(identity, referenceSource), comment, body, CancellationToken.None),
            Delete = async comment => await _reviews.DeleteCommentAsync(directory, await CurrentLiveNameAsync(identity, referenceSource), comment, CancellationToken.None),
        };

    private bool IsActiveIssueRepository(string identity) =>
        _target?.Source.RepositoryIdentity == identity
            || _workspace?.RepositoryIdentity == identity || _activeWorkspace?.Repository?.GitHubIdentity == identity
            || OtherRepositories().Any(repository => repository.GitHubIdentity == identity);

    private async Task<ReviewWorkspace?> ResolveIssueSourceAsync(string identity, ReviewWorkspace? referenceSource)
    {
        if (IsActiveIssueRepository(identity))
            return ReviewFor(identity) is { IsLive: true } active ? active : null;
        if (referenceSource is not { IsLive: true } source || source.RepositoryIdentity != identity
            || identity.Split('/') is not [var host, var id] || !long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var githubId)
            || source.Repository.Split('/') is not [_, var owner, var name])
            return null;
        var record = new RepositoryRecord(Guid.Empty, host, owner, name, GitHubId: githubId);
        var current = await Task.Run(() => _reviews.ReadRepositoryAsync(record, CancellationToken.None));
        if (IsActiveIssueRepository(identity))
            return ReviewFor(identity) is { IsLive: true } active ? active : null;
        return source with { Repository = current.Slug! };
    }

    private async Task<string> CurrentLiveNameAsync(string? identity, ReviewWorkspace? referenceSource)
    {
        if (identity is null)
            throw new CommandException("The repository identity is unavailable.");
        return (await ResolveIssueSourceAsync(identity, referenceSource))?.Repository
            ?? throw new CommandException("Refresh this repository successfully before using its GitHub items.");
    }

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

    /// <param name="origin">Where the issue view was built; a target view's failure keeps only fixed wording.</param>
    private async Task OpenIssueOnGitHubAsync(string identity, int number, ReviewWorkspace? referenceSource, LoadOrigin origin)
    {
        using var busy = _work.Begin();
        var navigation = _navigation.Capture();
        var status = CaptureStatus();
        try
        {
            var repository = await CurrentLiveNameAsync(identity, referenceSource);
            if (!await Launcher.LaunchUriAsync(new Uri($"https://{repository}/issues/{number}")))
                Status.Text = "Couldn't open the issue in your browser.";
        }
        catch (Exception error) when (error is CommandException or IOException or JsonException or UnauthorizedAccessException)
        {
            if (navigation.IsCurrent && status.IsCurrent && _showingIssue
                && (origin.Subject is { } subject ? DescribeTargetFailure(subject, error, "open") : OneLine(error.Message)) is { } failure)
            {
                Status.Text = failure;
                if (error is GitHubAuthException auth)
                    ShowAuthExpired(auth.Host);
            }
        }
    }

    private static SelectableTextBlock IssueText(string text, double size = 13) =>
        new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };

    // Links are clicked in controls outside the window, which don't count the work they start.
    private Func<Task>? IssueLink(string href, string repository, string? identity, ReviewWorkspace? referenceSource)
    {
        if (!TryIssueReference(href, repository, out var target, out var number))
            return null;
        if (identity is not null && !href.StartsWith("//", StringComparison.Ordinal)
            && (href.StartsWith('/') || Uri.TryCreate(href, UriKind.Relative, out _))
            && string.Equals(target, repository, StringComparison.OrdinalIgnoreCase))
            return () =>
            {
                ClaimTargetNavigation();
                return Tracked(ShowIssueAsync(new Issue(number, "Issue", "", [])
                {
                    Repository = target,
                    RepositoryIdentity = identity,
                }, OriginHere(target, number), refresh: false, referenceSource: referenceSource));
            };
        return () =>
        {
            ClaimTargetNavigation();
            return Tracked(OpenIssueReferenceAsync(target, number, OriginHere(target, number)));
        };
    }

    private async Task OpenIssueReferenceAsync(string slug, int number, LoadOrigin origin)
    {
        var subject = origin.Subject;
        var navigation = ReserveNavigation();
        var status = CaptureStatus();
        // In a target view the link holds the status while its repository is looked up, so a file chosen meanwhile takes it.
        if (subject is not null)
        {
            _issueStatusAuthority = status;
            _issueStatusRestorable = status.IsCurrent;
        }
        try
        {
            var repository = await Task.Run(() => _reviews.ResolveRepositoryAsync(slug, CancellationToken.None));
            if (!navigation.IsCurrent)
                return;
            var source = new ReviewWorkspace(Path.GetTempPath(), "", repository.Slug!, [], [], false)
            {
                RepositoryIdentity = repository.GitHubIdentity,
                IsLive = true,
            };
            await ShowIssueAsync(new Issue(number, "Issue", "", [])
            {
                Repository = repository.Slug,
                RepositoryIdentity = repository.GitHubIdentity,
            }, origin.For(repository.Slug, number), refresh: false, referenceSource: source,
                statusAuthority: subject is not null ? status : null, statusReserved: subject is not null);
        }
        catch (Exception error) when (error is CommandException or IOException or JsonException)
        {
            if (navigation.IsCurrent && status.IsCurrent
                && (subject is null ? $"Couldn't open issue: {OneLine(error.Message)}" : DescribeTargetFailure(subject, error, "open"))
                    is { } failure)
            {
                Status.Text = failure;
                if (error is GitHubAuthException auth)
                    ShowAuthExpired(auth.Host);
            }
        }
    }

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
            || !new RepositoryRecord(Guid.Empty, uri.Host, owner, name).HasValidName)
            return false;

        repository = $"{uri.Host}/{owner}/{name}";
        return true;
    }
}
