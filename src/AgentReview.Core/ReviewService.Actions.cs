using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentReview.Core;

public enum ReviewEvent { Comment, Approve, RequestChanges }

/// <summary>Where a new review thread goes. A null <see cref="Line"/> makes a file-level thread.</summary>
public sealed record ReviewAnchor(string Path, int? Line, int? StartLine = null, bool LeftSide = false)
{
    public bool IsFileLevel => Line is null;
}

/// <summary>The signed-in user's unsubmitted review of a pull request.</summary>
public sealed record PendingReview(string Id, int CommentCount);

public sealed record ReactionState(string Content, int Count, bool ViewerHasReacted)
{
    /// <summary>GitHub's reaction contents, in the order GitHub offers them.</summary>
    public static IReadOnlyList<string> All { get; } =
        ["THUMBS_UP", "THUMBS_DOWN", "LAUGH", "HOORAY", "CONFUSED", "HEART", "ROCKET", "EYES"];

    public static string Emoji(string content) => content switch
    {
        "THUMBS_UP" => "👍", "THUMBS_DOWN" => "👎", "LAUGH" => "😄", "HOORAY" => "🎉",
        "CONFUSED" => "😕", "HEART" => "❤️", "ROCKET" => "🚀", "EYES" => "👀",
        _ => content,
    };
}

/// <summary>Writes to GitHub on the signed-in user's behalf. Every call goes through the GitHub CLI's GraphQL API.</summary>
public sealed partial class ReviewService
{
    // Only GitHub.com is ever asked, so one login is the whole cache. Racing lookups each write a complete login.
    private volatile string? _viewer;

    internal async Task<string> ViewerLoginAsync(string directory, string repository, CancellationToken cancellationToken)
    {
        GitHubDotCom.OwnerAndName(repository);
        if (_viewer is { } cached)
            return cached;

        var login = (await RunGitHubAsync(directory, repository,
            ["api", "--hostname", GitHubDotCom.Host, "user", "--jq", ".login"], cancellationToken).ConfigureAwait(false)).Trim();
        if (login.Length == 0)
            throw new JsonException("GitHub CLI returned no signed-in username.");
        return _viewer = login;
    }

    /// <summary>Reads each subject's reactions, including whether the signed-in user added them.</summary>
    internal async Task<IReadOnlyDictionary<string, IReadOnlyList<ReactionState>>> LoadReactionsAsync(
        string directory, string repository, IReadOnlyCollection<string> subjects, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, IReadOnlyList<ReactionState>>(StringComparer.Ordinal);
        foreach (var chunk in subjects.Distinct(StringComparer.Ordinal).Chunk(100))
        {
            List<string> arguments = ["query($ids: [ID!]!) { nodes(ids: $ids) { ... on Reactable { id reactionGroups { content viewerHasReacted reactors { totalCount } } } } }"];
            var json = await GraphQLAsync(directory, repository, arguments[0],
                [.. chunk.Select(id => ("-f", $"ids[]={id}"))], cancellationToken).ConfigureAwait(false);
            var nodes = JsonSerializer.Deserialize(json, GitHubActionJsonContext.Default.ReactionResponse)?.Data?.Nodes
                ?? throw new JsonException("GitHub returned no reactions.");
            foreach (var node in nodes)
            {
                if (node?.Id is { } id)
                {
                    result[id] = (node.ReactionGroups ?? []).Select(group =>
                        new ReactionState(group.Content, group.Reactors?.TotalCount ?? 0, group.ViewerHasReacted)).ToArray();
                }
            }
        }

        return result;
    }

    internal Task SetReactionAsync(string directory, string repository, string subject, string content, bool add,
        CancellationToken cancellationToken)
    {
        if (!ReactionState.All.Contains(content))
            throw new ArgumentException($"Unknown reaction {content}.", nameof(content));

        var mutation = add ? "addReaction" : "removeReaction";
        return GraphQLAsync(directory, repository,
            $"mutation($subject: ID!, $content: ReactionContent!) {{ {mutation}(input: {{subjectId: $subject, content: $content}}) {{ subject {{ id }} }} }}",
            [("-f", $"subject={subject}"), ("-f", $"content={content}")], cancellationToken);
    }

    /// <summary>Posts a conversation comment on an issue or pull request.</summary>
    internal async Task AddCommentAsync(string directory, string repository, string subject, string body,
        CancellationToken cancellationToken)
    {
        var json = await GraphQLWithBodyAsync(directory, repository,
            "mutation($subject: ID!, $body: String!) { addComment(input: {subjectId: $subject, body: $body}) { commentEdge { node { id } } } }",
            [("-f", $"subject={subject}")], body, cancellationToken).ConfigureAwait(false);
        RequireNode(json, "addComment", "GitHub didn't create the comment.");
    }

    /// <summary>Edits a conversation comment (<c>IC_</c>) or review comment (<c>PRRC_</c>).</summary>
    internal async Task UpdateCommentAsync(string directory, string repository, string comment, string body,
        CancellationToken cancellationToken)
    {
        var mutation = IsReviewComment(comment)
            ? "updatePullRequestReviewComment(input: {pullRequestReviewCommentId: $id, body: $body}) { pullRequestReviewComment { id } }"
            : "updateIssueComment(input: {id: $id, body: $body}) { issueComment { id } }";
        await GraphQLWithBodyAsync(directory, repository, $"mutation($id: ID!, $body: String!) {{ {mutation} }}",
            [("-f", $"id={comment}")], body, cancellationToken).ConfigureAwait(false);
    }

    internal Task DeleteCommentAsync(string directory, string repository, string comment, CancellationToken cancellationToken)
    {
        var mutation = IsReviewComment(comment)
            ? "deletePullRequestReviewComment(input: {id: $id}) { pullRequestReview { id } }"
            : "deleteIssueComment(input: {id: $id}) { clientMutationId }";
        return GraphQLAsync(directory, repository, $"mutation($id: ID!) {{ {mutation} }}", [("-f", $"id={comment}")],
            cancellationToken);
    }

    internal async Task<PendingReview?> LoadPendingReviewAsync(string directory, string repository, int number,
        CancellationToken cancellationToken)
    {
        var parts = GitHubDotCom.OwnerAndName(repository).Split('/');
        var json = await GraphQLAsync(directory, repository,
            "query($owner: String!, $name: String!, $number: Int!) { repository(owner: $owner, name: $name) { pullRequest(number: $number) { reviews(states: PENDING, first: 20) { nodes { id viewerDidAuthor comments { totalCount } } } } } }",
            [("-f", $"owner={parts[0]}"), ("-f", $"name={parts[1]}"), ("-F", $"number={number.ToString(CultureInfo.InvariantCulture)}")],
            cancellationToken).ConfigureAwait(false);
        var reviews = JsonSerializer.Deserialize(json, GitHubActionJsonContext.Default.PendingResponse)
            ?.Data?.Repository?.PullRequest?.Reviews?.Nodes
            ?? throw new JsonException("GitHub returned no pull request reviews.");
        return reviews.OfType<PendingReviewNode>().Where(review => review.ViewerDidAuthor).Select(review =>
            new PendingReview(review.Id, review.Comments?.TotalCount ?? 0)).FirstOrDefault();
    }

    /// <summary>Starts an unsubmitted review at <paramref name="head"/>, which later threads are anchored to.</summary>
    internal async Task<PendingReview> StartReviewAsync(string directory, string repository, string pullRequest,
        string head, CancellationToken cancellationToken)
    {
        var json = await GraphQLAsync(directory, repository,
            "mutation($pr: ID!, $commit: GitObjectID!) { addPullRequestReview(input: {pullRequestId: $pr, commitOID: $commit}) { pullRequestReview { id } } }",
            [("-f", $"pr={pullRequest}"), ("-f", $"commit={head}")], cancellationToken).ConfigureAwait(false);
        return new(RequireNode(json, "addPullRequestReview", "GitHub didn't start the review."), 0);
    }

    /// <summary>
    /// Adds a thread to the viewer's pending review. GitHub returns no thread, rather than an error, when the line
    /// isn't part of the pull request's diff, so that is reported as a failure here.
    /// </summary>
    internal async Task AddReviewThreadAsync(string directory, string repository, string review, ReviewAnchor anchor,
        string body, CancellationToken cancellationToken)
    {
        var (declarations, input, variables) = AnchorInput(anchor);
        var json = await GraphQLWithBodyAsync(directory, repository,
            $"mutation($review: ID!, $body: String!{declarations}) {{ addPullRequestReviewThread(input: {{pullRequestReviewId: $review, body: $body{input}}}) {{ thread {{ id }} }} }}",
            [("-f", $"review={review}"), .. variables], body, cancellationToken).ConfigureAwait(false);
        RequireNode(json, "addPullRequestReviewThread", UnplacedMessage(anchor));
    }

    /// <summary>Posts a single thread immediately, as GitHub's "Add single comment" does.</summary>
    internal async Task CommentNowAsync(string directory, string repository, string pullRequest, string head,
        ReviewAnchor anchor, string body, CancellationToken cancellationToken)
    {
        var (declarations, input, variables) = AnchorInput(anchor);
        var json = await GraphQLWithBodyAsync(directory, repository,
            $"mutation($pr: ID!, $commit: GitObjectID!, $body: String!{declarations}) {{ addPullRequestReview(input: {{pullRequestId: $pr, commitOID: $commit, event: COMMENT, threads: [{{body: $body{input}}}]}}) {{ pullRequestReview {{ id }} }} }}",
            [("-f", $"pr={pullRequest}"), ("-f", $"commit={head}"), .. variables], body, cancellationToken).ConfigureAwait(false);
        RequireNode(json, "addPullRequestReview", UnplacedMessage(anchor));
    }

    /// <summary>Replies to a thread, inside the pending review when there is one, since GitHub only allows one.</summary>
    internal async Task ReplyAsync(string directory, string repository, string thread, string? pendingReview, string body,
        CancellationToken cancellationToken)
    {
        var json = await GraphQLWithBodyAsync(directory, repository, pendingReview is null
                ? "mutation($thread: ID!, $body: String!) { addPullRequestReviewThreadReply(input: {pullRequestReviewThreadId: $thread, body: $body}) { comment { id } } }"
                : "mutation($thread: ID!, $review: ID!, $body: String!) { addPullRequestReviewThreadReply(input: {pullRequestReviewThreadId: $thread, pullRequestReviewId: $review, body: $body}) { comment { id } } }",
            pendingReview is null ? [("-f", $"thread={thread}")] : [("-f", $"thread={thread}"), ("-f", $"review={pendingReview}")],
            body, cancellationToken).ConfigureAwait(false);
        RequireNode(json, "addPullRequestReviewThreadReply", "GitHub didn't add the reply.");
    }

    internal Task SetThreadResolvedAsync(string directory, string repository, string thread, bool resolved,
        CancellationToken cancellationToken)
    {
        var mutation = resolved ? "resolveReviewThread" : "unresolveReviewThread";
        return GraphQLAsync(directory, repository,
            $"mutation($thread: ID!) {{ {mutation}(input: {{threadId: $thread}}) {{ thread {{ id isResolved }} }} }}",
            [("-f", $"thread={thread}")], cancellationToken);
    }

    internal async Task SubmitReviewAsync(string directory, string repository, string review, ReviewEvent kind, string body,
        CancellationToken cancellationToken)
    {
        var json = await GraphQLWithBodyAsync(directory, repository,
            "mutation($review: ID!, $event: PullRequestReviewEvent!, $body: String!) { submitPullRequestReview(input: {pullRequestReviewId: $review, event: $event, body: $body}) { pullRequestReview { id } } }",
            [("-f", $"review={review}"), ("-f", $"event={EventName(kind)}")], body, cancellationToken, allowEmpty: true).ConfigureAwait(false);
        RequireNode(json, "submitPullRequestReview", "GitHub didn't submit the review.");
    }

    internal Task DiscardReviewAsync(string directory, string repository, string review, CancellationToken cancellationToken) =>
        GraphQLAsync(directory, repository,
            "mutation($review: ID!) { deletePullRequestReview(input: {pullRequestReviewId: $review}) { pullRequestReview { id } } }",
            [("-f", $"review={review}")], cancellationToken);

    /// <summary>Submits a review that has no pending comments, such as an approval.</summary>
    internal async Task SubmitNewReviewAsync(string directory, string repository, string pullRequest, string head,
        ReviewEvent kind, string body, CancellationToken cancellationToken)
    {
        var json = await GraphQLWithBodyAsync(directory, repository,
            "mutation($pr: ID!, $commit: GitObjectID!, $event: PullRequestReviewEvent!, $body: String!) { addPullRequestReview(input: {pullRequestId: $pr, commitOID: $commit, event: $event, body: $body}) { pullRequestReview { id } } }",
            [("-f", $"pr={pullRequest}"), ("-f", $"commit={head}"), ("-f", $"event={EventName(kind)}")], body,
            cancellationToken, allowEmpty: kind == ReviewEvent.Approve).ConfigureAwait(false);
        RequireNode(json, "addPullRequestReview", "GitHub didn't submit the review.");
    }

    /// <summary>Closes an issue as completed or not planned, or reopens it when <paramref name="reason"/> is null.</summary>
    internal Task SetIssueStateAsync(string directory, string repository, string issue, string? reason,
        CancellationToken cancellationToken)
    {
        if (reason is not (null or "COMPLETED" or "NOT_PLANNED"))
            throw new ArgumentException($"Unknown close reason {reason}.", nameof(reason));
        return reason is null
            ? GraphQLAsync(directory, repository,
                "mutation($issue: ID!) { reopenIssue(input: {issueId: $issue}) { issue { id } } }",
                [("-f", $"issue={issue}")], cancellationToken)
            : GraphQLAsync(directory, repository,
                "mutation($issue: ID!, $reason: IssueClosedStateReason!) { closeIssue(input: {issueId: $issue, stateReason: $reason}) { issue { id } } }",
                [("-f", $"issue={issue}"), ("-f", $"reason={reason}")], cancellationToken);
    }

    private static string EventName(ReviewEvent kind) => kind switch
    {
        ReviewEvent.Approve => "APPROVE",
        ReviewEvent.RequestChanges => "REQUEST_CHANGES",
        _ => "COMMENT",
    };

    /// <summary>
    /// Whether GitHub accepts a line thread on <paramref name="sourceRow"/>: changed lines, and unchanged lines inside
    /// a hunk, which is three lines of context around changes as in <c>gh pr diff</c>.
    /// </summary>
    public static bool IsInHunk(IReadOnlyList<bool> changedRows, int sourceRow)
    {
        const int context = 3;
        for (var row = Math.Max(0, sourceRow - context); row <= Math.Min(changedRows.Count - 1, sourceRow + context); row++)
        {
            if (changedRows[row])
                return true;
        }

        return false;
    }

    private static bool IsReviewComment(string id) => id.StartsWith("PRRC_", StringComparison.Ordinal);

    private static string UnplacedMessage(ReviewAnchor anchor) => anchor.IsFileLevel
        ? $"GitHub couldn't add a file comment on {anchor.Path}."
        : $"GitHub couldn't place a comment on {anchor.Path} line {anchor.Line}. Only lines in the pull request's diff accept line comments.";

    private static (string Declarations, string Input, (string, string)[] Variables) AnchorInput(ReviewAnchor anchor)
    {
        if (anchor.IsFileLevel)
            return (", $path: String!", ", path: $path, subjectType: FILE", [("-f", $"path={anchor.Path}")]);

        var side = anchor.LeftSide ? "LEFT" : "RIGHT";
        var line = anchor.Line!.Value.ToString(CultureInfo.InvariantCulture);
        if (anchor.StartLine is { } start && start != anchor.Line)
        {
            return (", $path: String!, $line: Int!, $start: Int!",
                $", path: $path, line: $line, side: {side}, startLine: $start, startSide: {side}",
                [("-f", $"path={anchor.Path}"), ("-F", $"line={line}"), ("-F", $"start={start.ToString(CultureInfo.InvariantCulture)}")]);
        }

        return (", $path: String!, $line: Int!", $", path: $path, line: $line, side: {side}",
            [("-f", $"path={anchor.Path}"), ("-F", $"line={line}")]);
    }

    /// <summary>The <c>id</c> a mutation returned under any nesting, or an exception when GitHub returned none.</summary>
    private static string RequireNode(string json, string mutation, string message)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.TryGetProperty("data", out var data) && data.TryGetProperty(mutation, out var payload)
            && FindId(payload) is { } id)
        {
            return id;
        }

        throw new CommandException(message);

        static string? FindId(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object)
                return null;
            if (element.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                return id.GetString();
            foreach (var property in element.EnumerateObject())
            {
                if (FindId(property.Value) is { } nested)
                    return nested;
            }

            return null;
        }
    }

    private async Task<string> GraphQLWithBodyAsync(string directory, string repository, string query,
        IReadOnlyList<(string Flag, string Value)> variables, string body, CancellationToken cancellationToken,
        bool allowEmpty = false)
    {
        if (!allowEmpty && string.IsNullOrWhiteSpace(body))
            throw new ArgumentException("Write something first.", nameof(body));

        // A file keeps the body out of the command line, which is length-limited and would otherwise need quoting.
        var file = Path.Combine(Path.GetTempPath(), $"agent-review-body-{Guid.NewGuid():N}.md");
        await File.WriteAllTextAsync(file, body, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        try
        {
            return await GraphQLAsync(directory, repository, query, [.. variables, ("-F", $"body=@{file}")],
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private Task<string> GraphQLAsync(string directory, string repository, string query,
        IReadOnlyList<(string Flag, string Value)> variables, CancellationToken cancellationToken)
    {
        List<string> arguments = ["api", "graphql", "--hostname", GitHubDotCom.Host];
        foreach (var (flag, value) in variables)
        {
            arguments.Add(flag);
            arguments.Add(value);
        }

        arguments.Add("-f");
        arguments.Add($"query={query}");
        return RunGitHubAsync(directory, repository, arguments, cancellationToken);
    }
}

internal sealed record ReactionResponse([property: JsonPropertyName("data")] ReactionData? Data);
internal sealed record ReactionData([property: JsonPropertyName("nodes")] ReactionNode?[]? Nodes);
internal sealed record ReactionNode(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("reactionGroups")] ReactionGroupNode[]? ReactionGroups);
internal sealed record ReactionGroupNode(
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("viewerHasReacted")] bool ViewerHasReacted,
    [property: JsonPropertyName("reactors")] GitHubReactionUsers? Reactors);

internal sealed record PendingResponse([property: JsonPropertyName("data")] PendingData? Data);
internal sealed record PendingData([property: JsonPropertyName("repository")] PendingRepository? Repository);
internal sealed record PendingRepository([property: JsonPropertyName("pullRequest")] PendingPullRequest? PullRequest);
internal sealed record PendingPullRequest([property: JsonPropertyName("reviews")] PendingReviews? Reviews);
internal sealed record PendingReviews([property: JsonPropertyName("nodes")] PendingReviewNode?[]? Nodes);
internal sealed record PendingReviewNode(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("viewerDidAuthor")] bool ViewerDidAuthor,
    [property: JsonPropertyName("comments")] GitHubReactionUsers? Comments);

[JsonSerializable(typeof(ReactionResponse))]
[JsonSerializable(typeof(PendingResponse))]
internal sealed partial class GitHubActionJsonContext : JsonSerializerContext;
