using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentReview.Core.Notifications;

namespace AgentReview.Core.Hotlist;

/// <summary>The hotlist evaluated from one load of notifications.</summary>
/// <param name="Threads">The notification threads the groups refer to, by ID.</param>
public sealed record HotlistResult(HotlistEvaluation Evaluation, ImmutableDictionary<string, NotificationThread> Threads,
    ImmutableDictionary<HotlistPullRequestKey, string> ActivityProblems, ImmutableDictionary<HotlistTeam, string> TeamProblems)
{
    /// <summary>Why the pull request couldn't be decided.</summary>
    public string Reason(HotlistUnresolved unresolved) => unresolved.MissingTeams.IsEmpty
        ? ActivityProblems.GetValueOrDefault(unresolved.Group.Key, GitHubHotlistClient.Unreadable)
        : string.Join(" ", unresolved.MissingTeams.Select(team => TeamProblems.GetValueOrDefault(team, Unreadable(team))));

    internal static string Unreadable(HotlistTeam team) => $"Couldn't read the members of {team}.";
}

/// <summary>
/// Reads what the hotlist needs from GitHub.com's GraphQL API: pull requests' activity in batches with the rule teams'
/// members, then every further page of any connection that has more. What couldn't be read is unknown, never empty.
/// </summary>
public sealed class GitHubHotlistClient(GitHubNotificationsClient client)
{
    // Keeps each request well under GitHub's node and timeout limits.
    internal const int BatchSize = 25;
    internal const string Unreadable = "Couldn't read this pull request's activity.";
    internal const string Denied = "GitHub didn't allow reading this pull request's activity.";
    private const string Page = "pageInfo{hasNextPage endCursor hasPreviousPage startCursor}";
    private const string ReviewNodes = "author{login} state bodyHTML";
    private const string CommentNodes = "author{login} bodyHTML";
    private const string TimelineArgs = ",itemTypes:[ISSUE_COMMENT,PULL_REQUEST_REVIEW,PULL_REQUEST_COMMIT,"
        + "HEAD_REF_FORCE_PUSHED_EVENT,READY_FOR_REVIEW_EVENT,REOPENED_EVENT]";
    private const string TimelineNodes = "...on IssueComment{author{__typename login} createdAt} "
        + "...on PullRequestReview{author{__typename login} state createdAt submittedAt} "
        + "...on PullRequestCommit{commit{committedDate author{user{login}}}} "
        + "...on HeadRefForcePushedEvent{actor{__typename login} createdAt} "
        + "...on ReadyForReviewEvent{actor{__typename login} createdAt} ...on ReopenedEvent{actor{__typename login} createdAt}";
    // Inline review comments can mention the viewer too; a batch asks for up to 25 × 20 × 20 of them before paging.
    private const string ThreadNodes = $"id comments(first:20){{{Page} nodes{{{CommentNodes}}}}}";
    private const string PullRequest = $"id state title bodyHTML author{{login}} reviews(first:50){{{Page} nodes{{{ReviewNodes}}}}} "
        + $"comments(first:50){{{Page} nodes{{{CommentNodes}}}}} timelineItems(last:10{TimelineArgs}){{{Page} nodes{{{TimelineNodes}}}}} "
        + $"reviewThreads(first:20){{{Page} nodes{{{ThreadNodes}}}}}";

    /// <summary>Evaluates the threads about pull requests in repositories that have rules.</summary>
    public async Task<HotlistResult> LoadAsync(GitHubCredential credential, GitHubAccount account,
        IEnumerable<NotificationThread> threads, HotlistRules rules, CancellationToken cancellationToken)
    {
        var byId = new Dictionary<string, NotificationThread>(StringComparer.Ordinal);
        var notifications = new List<HotlistNotification>();
        foreach (var thread in threads)
        {
            if (thread.Target is NotificationTarget.Item { Target: { Kind: WorkspaceItemKind.PullRequest } target }
                && rules.Find(new(target.Host, target.RepositoryId)) is not null)
            {
                byId[thread.Id] = thread;
                notifications.Add(new(thread.Id, target.Host, target.RepositoryId, target.Number, thread.UpdatedAt, thread.Unread,
                    thread.Reason));
            }
        }

        var groups = HotlistEvaluator.Group(notifications);
        var teams = rules.RuleSets.Where(set => groups.Any(group => group.Key.Repository == set.Key))
            .SelectMany(set => set.MentionAuthorTeams.Prepend(set.EligibilityTeam)).Distinct().ToArray();
        var activity = new Dictionary<HotlistPullRequestKey, HotlistActivity?>();
        var members = new Dictionary<HotlistTeam, HotlistMembership?>();
        var problems = new Dictionary<HotlistPullRequestKey, string>();
        var teamProblems = new Dictionary<HotlistTeam, string>();
        try
        {
            foreach (var (batch, index) in groups.Chunk(BatchSize).Select((batch, index) => (batch, index)))
            {
                // Names come from validated notification targets and rule teams, so they're safe to quote.
                var repositories = batch.GroupBy(group => group.Key.Repository).ToArray();
                var query = new StringBuilder("query{");
                for (var i = 0; i < repositories.Length; i++)
                {
                    var name = byId[repositories[i].Last().Newest.ThreadId].RepositoryFullName.Split('/');
                    query.Append(CultureInfo.InvariantCulture, $"r{i}:repository(owner:\"{name[0]}\",name:\"{name[1]}\"){{databaseId");
                    foreach (var group in repositories[i])
                        query.Append(CultureInfo.InvariantCulture, $" p{group.Key.Number}:pullRequest(number:{group.Key.Number}){{{PullRequest}}}");
                    query.Append('}');
                }
                for (var i = 0; index == 0 && i < teams.Length; i++)
                {
                    query.Append(CultureInfo.InvariantCulture,
                        $"t{i}:organization(login:\"{teams[i].Organization}\"){{team(slug:\"{teams[i].Slug}\"){{id members(first:100){{{Page} nodes{{login}}}}}}}}");
                }
                var response = await client.GraphQLAsync(credential, account, query.Append('}').ToString(), null, cancellationToken)
                    .ConfigureAwait(false);
                var errors = (response.Errors ?? []).Select(error => (Alias: error.Path![0].GetString(),
                    Field: error.Path.Length > 1 ? error.Path[1].ToString() : null,
                    Denied: error.Type is "FORBIDDEN" or "INSUFFICIENT_SCOPES")).ToArray();

                for (var i = 0; i < repositories.Length; i++)
                {
                    var repository = Part(response, $"r{i}");
                    foreach (var group in repositories[i])
                    {
                        var field = $"p{group.Key.Number}";
                        var failed = errors.Where(error => error.Alias == $"r{i}"
                            && (error.Field is null || error.Field == field || !error.Field.StartsWith('p'))).ToArray();
                        PullRequestJson? pr = null;
                        // A renamed or transferred repository may answer for another one, or not at all.
                        if (failed.Length == 0 && repository is { } found && found.TryGetProperty("databaseId", out var id)
                            && id.ValueKind == JsonValueKind.Number && id.GetInt64() == group.Key.Repository.Id
                            && found.TryGetProperty(field, out var element) && element.ValueKind == JsonValueKind.Object)
                            pr = element.Deserialize(HotlistJsonContext.Default.PullRequestJson);
                        var read = pr is null ? null
                            : await ActivityAsync(credential, account, pr, group.Unread, cancellationToken).ConfigureAwait(false);
                        activity[group.Key] = read;
                        if (read is null)
                            problems[group.Key] = failed.Any(error => error.Denied) ? Denied : Unreadable;
                    }
                }
                for (var i = 0; index == 0 && i < teams.Length; i++)
                {
                    var failed = errors.Where(error => error.Alias == $"t{i}").ToArray();
                    var team = failed.Length == 0 && Part(response, $"t{i}") is { } organization
                        && organization.TryGetProperty("team", out var element) && element.ValueKind == JsonValueKind.Object
                        ? element.Deserialize(HotlistJsonContext.Default.TeamJson) : null;
                    var logins = team is null ? null
                        : await AllAsync(credential, account, team.Members, team.Id, "Team", "members", "", "login", false, null,
                            cancellationToken).ConfigureAwait(false);
                    members[teams[i]] = logins is null ? null : new([.. logins.Select(node => node.Login).OfType<string>()], true);
                    if (logins is null)
                    {
                        teamProblems[teams[i]] = failed.Any(error => error.Denied)
                            ? $"GitHub didn't allow reading the members of {teams[i]}." : HotlistResult.Unreadable(teams[i]);
                    }
                }
            }
        }
        catch (JsonException)
        {
            throw new GitHubNotificationsException(NotificationFailureKind.Inconsistent,
                "GitHub returned an unexpected pull request activity response.");
        }

        var evaluation = HotlistEvaluator.Evaluate(rules, account.Login, notifications, key => activity.GetValueOrDefault(key),
            team => members.GetValueOrDefault(team));
        return new(evaluation, byId.ToImmutableDictionary(StringComparer.Ordinal), problems.ToImmutableDictionary(),
            teamProblems.ToImmutableDictionary());
    }

    private static JsonElement? Part(GraphQLResponse response, string alias) =>
        response.Data!.TryGetValue(alias, out var element) && element.ValueKind == JsonValueKind.Object ? element : null;

    /// <param name="unread">Whether any thread about it is unread; when none is, who acted last decides whether it's listed.</param>
    private async Task<HotlistActivity?> ActivityAsync(GitHubCredential credential, GitHubAccount account, PullRequestJson pr,
        bool unread, CancellationToken cancellationToken)
    {
        var reviews = await AllAsync(credential, account, pr.Reviews, pr.Id, "PullRequest", "reviews", "", ReviewNodes, false, null,
            cancellationToken).ConfigureAwait(false);
        var comments = await AllAsync(credential, account, pr.Comments, pr.Id, "PullRequest", "comments", "", CommentNodes, false,
            null, cancellationToken).ConfigureAwait(false);
        // Only a read pull request needs who acted last, so older activity is read only until someone did.
        var timeline = await AllAsync(credential, account, pr.TimelineItems, pr.Id, "PullRequest", "timelineItems", TimelineArgs,
            TimelineNodes, true, nodes => unread || nodes.Select(Event).Any(item => item is { Pending: false, Actor: not null, IsBot: false }),
            cancellationToken).ConfigureAwait(false);
        var threads = await AllAsync(credential, account, pr.ReviewThreads, pr.Id, "PullRequest", "reviewThreads", "", ThreadNodes,
            false, null, cancellationToken).ConfigureAwait(false);
        if (reviews is null || comments is null || timeline is null || threads is null)
            return null;
        var inline = new List<NodeJson>();
        foreach (var thread in threads)
        {
            var found = await AllAsync(credential, account, thread.Comments, thread.Id, "PullRequestReviewThread", "comments", "",
                CommentNodes, false, null, cancellationToken).ConfigureAwait(false);
            if (found is null)
                return null;
            inline.AddRange(found);
        }

        var states = reviews.Select(node => node.State switch
        {
            "PENDING" => HotlistReviewState.Pending,
            "COMMENTED" => HotlistReviewState.Commented,
            "APPROVED" => HotlistReviewState.Approved,
            "CHANGES_REQUESTED" => HotlistReviewState.ChangesRequested,
            "DISMISSED" => HotlistReviewState.Dismissed,
            _ => (HotlistReviewState?)null,
        }).ToArray();
        if (states.Contains(null))
            return null;
        return new(pr.State == "OPEN", pr.Title ?? "",
            [.. reviews.Zip(states, (node, state) => new HotlistReview(node.Author?.Login, state!.Value))],
            [.. comments.Select(node => node.Author?.Login)], [.. timeline.Select(Event)],
            [
                new(pr.Author?.Login, pr.BodyHTML),
                .. comments.Select(node => new HotlistPost(node.Author?.Login, node.BodyHTML)),
                .. reviews.Select(node => new HotlistPost(node.Author?.Login, node.BodyHTML, node.State == "PENDING")),
                .. inline.Select(node => new HotlistPost(node.Author?.Login, node.BodyHTML)),
            ]);
    }

    private static HotlistEvent Event(NodeJson node) => node.Commit is { } commit
        ? new(commit.Author?.User?.Login ?? "", false, commit.CommittedDate ?? default)
        : new((node.Author ?? node.Actor)?.Login, (node.Author ?? node.Actor)?.Typename == "Bot",
            node.SubmittedAt ?? node.CreatedAt ?? default, node.State == "PENDING");

    /// <summary>
    /// Every node of a connection, reading further pages through the node that owns it; older ones first when
    /// <paramref name="backward"/>, until <paramref name="enough"/>. Null when a page couldn't be read.
    /// </summary>
    private async Task<List<NodeJson>?> AllAsync(GitHubCredential credential, GitHubAccount account, ConnectionJson? first,
        string? owner, string type, string connection, string arguments, string fields, bool backward,
        Func<List<NodeJson>, bool>? enough, CancellationToken cancellationToken)
    {
        var nodes = new List<NodeJson>();
        for (var page = first; ;)
        {
            if (page is not { PageInfo: { } info, Nodes: { } found } || owner is null)
                return null;
            nodes.InsertRange(backward ? 0 : nodes.Count, found.OfType<NodeJson>());
            var cursor = backward ? info.HasPreviousPage ? info.StartCursor : null : info.HasNextPage ? info.EndCursor : null;
            if (cursor is null || enough?.Invoke(nodes) == true)
                return nodes;

            var query = $"query($id:ID!,$c:String!){{node(id:$id){{...on {type}{{c:{connection}("
                + $"{(backward ? "last:50,before" : "first:100,after")}:$c{arguments}){{{Page} nodes{{{fields}}}}}}}}}}}";
            GraphQLResponse response;
            try
            {
                response = await client.GraphQLAsync(credential, account, query, new() { ["id"] = owner, ["c"] = cursor },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (GitHubNotificationsException error) when (error.Kind is NotificationFailureKind.Network or NotificationFailureKind.Inconsistent)
            {
                return null;
            }
            page = response.Errors is not { Length: > 0 } && Part(response, "node") is { } node && node.TryGetProperty("c", out var next)
                ? next.Deserialize(HotlistJsonContext.Default.ConnectionJson) : null;
        }
    }
}

internal sealed record GraphQLRequest(string Query, Dictionary<string, string>? Variables);

internal sealed record GraphQLResponse(Dictionary<string, JsonElement>? Data, GraphQLError[]? Errors);

internal sealed record GraphQLError(string? Type, JsonElement[]? Path);

internal sealed record PullRequestJson(string? Id, string? State, string? Title, string? BodyHTML, ActorJson? Author,
    ConnectionJson? Reviews, ConnectionJson? Comments, ConnectionJson? TimelineItems, ConnectionJson? ReviewThreads);

internal sealed record TeamJson(string? Id, ConnectionJson? Members);

internal sealed record ConnectionJson(PageInfoJson? PageInfo, NodeJson?[]? Nodes);

internal sealed record PageInfoJson(bool HasNextPage, string? EndCursor, bool HasPreviousPage, string? StartCursor);

/// <summary>A review, comment, review thread, timeline item or team member: whichever fields the query asked for.</summary>
internal sealed record NodeJson(ActorJson? Author, ActorJson? Actor, string? State, string? BodyHTML, DateTimeOffset? CreatedAt,
    DateTimeOffset? SubmittedAt, CommitJson? Commit, string? Login, string? Id = null, ConnectionJson? Comments = null);

internal sealed record ActorJson([property: JsonPropertyName("__typename")] string? Typename, string? Login);

internal sealed record CommitJson(DateTimeOffset? CommittedDate, CommitAuthorJson? Author);

internal sealed record CommitAuthorJson(ActorJson? User);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(GraphQLRequest))]
[JsonSerializable(typeof(GraphQLResponse))]
[JsonSerializable(typeof(PullRequestJson))]
[JsonSerializable(typeof(TeamJson))]
[JsonSerializable(typeof(ConnectionJson))]
internal sealed partial class HotlistJsonContext : JsonSerializerContext;
