using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentReview.Core;

public sealed record ReviewThreadComment(long Id, string Author, string Body, DateTimeOffset CreatedAt)
{
    public string? NodeId { get; init; }
    public bool ViewerDidAuthor { get; init; }

    /// <summary>Whether the comment belongs to the viewer's unsubmitted review.</summary>
    public bool IsPending { get; init; }

    /// <summary>The review the comment was written in.</summary>
    public string? ReviewId { get; init; }

    /// <summary>The diff around the commented lines, ending with the last of them, as GitHub shows above a thread.</summary>
    public string? DiffHunk { get; init; }
}

/// <summary>
/// A review thread anchored to a file. <see cref="Line"/> is null for file-level threads and for threads whose line
/// no longer exists at the PR head; <see cref="OriginalLine"/> still locates those in the commit they were written on.
/// </summary>
public sealed record ReviewThread(string Id, string Path, bool IsResolved, bool IsOutdated, bool IsFileLevel,
    bool IsLeftSide, int? StartLine, int? Line, int? OriginalLine, IReadOnlyList<ReviewThreadComment> Comments)
{
    public bool ViewerCanReply { get; init; }
    public bool ViewerCanResolve { get; init; }
    public bool ViewerCanUnresolve { get; init; }
}

public static class ReviewThreads
{
    private const string Query = """
        query($owner: String!, $name: String!, $number: Int!, $after: String) {
          repository(owner: $owner, name: $name) {
            pullRequest(number: $number) {
              reviewThreads(first: 100, after: $after) {
                pageInfo { hasNextPage endCursor }
                nodes {
                  id path isResolved isOutdated subjectType diffSide startLine line originalLine viewerCanReply viewerCanResolve viewerCanUnresolve
                  comments(first: 100) { nodes { id databaseId author { login } body createdAt viewerDidAuthor state diffHunk pullRequestReview { id } } }
                }
              }
            }
          }
        }
        """;

    internal static async Task<IReadOnlyList<ReviewThread>> LoadAsync(
        Func<IReadOnlyList<string>, Task<string>> runGitHub, string repository, int number)
    {
        var parts = GitHubDotCom.OwnerAndName(repository).Split('/');
        var threads = new List<ReviewThread>();
        string? after = null;
        do
        {
            List<string> arguments = ["api", "graphql", "--hostname", GitHubDotCom.Host, "-F", $"owner={parts[0]}",
                "-F", $"name={parts[1]}", "-F", $"number={number.ToString(CultureInfo.InvariantCulture)}",
                "-f", $"query={Query}"];
            if (after is not null)
            {
                arguments.AddRange(["-f", $"after={after}"]);
            }

            var json = await runGitHub(arguments).ConfigureAwait(false);
            var page = JsonSerializer.Deserialize(json, ReviewThreadJsonContext.Default.ThreadResponse)
                ?.Data?.Repository?.PullRequest?.ReviewThreads
                ?? throw new JsonException("GitHub returned no review threads.");
            threads.AddRange((page.Nodes ?? []).Where(node => node is not null).Select(node => new ReviewThread(
                node.Id, node.Path, node.IsResolved, node.IsOutdated, node.SubjectType == "FILE",
                node.DiffSide == "LEFT", node.StartLine, node.Line, node.OriginalLine,
                (node.Comments?.Nodes ?? []).Select(comment => new ReviewThreadComment(comment.DatabaseId,
                    comment.Author?.Login ?? "[deleted]", comment.Body, comment.CreatedAt)
                {
                    NodeId = comment.Id,
                    ViewerDidAuthor = comment.ViewerDidAuthor,
                    IsPending = comment.State == "PENDING",
                    ReviewId = comment.Review?.Id,
                    DiffHunk = comment.DiffHunk,
                }).ToArray())
            {
                ViewerCanReply = node.ViewerCanReply,
                ViewerCanResolve = node.ViewerCanResolve,
                ViewerCanUnresolve = node.ViewerCanUnresolve,
            }));
            after = page.PageInfo is { HasNextPage: true, EndCursor: { } cursor } ? cursor : null;
        }
        while (after is not null);

        return threads;
    }
}

internal sealed record ThreadResponse([property: JsonPropertyName("data")] ThreadData? Data);

internal sealed record ThreadData([property: JsonPropertyName("repository")] ThreadRepository? Repository);

internal sealed record ThreadRepository([property: JsonPropertyName("pullRequest")] ThreadPullRequest? PullRequest);

internal sealed record ThreadPullRequest([property: JsonPropertyName("reviewThreads")] ThreadPage? ReviewThreads);

internal sealed record ThreadPage(
    [property: JsonPropertyName("pageInfo")] ThreadPageInfo? PageInfo,
    [property: JsonPropertyName("nodes")] ThreadNode[]? Nodes);

internal sealed record ThreadPageInfo(
    [property: JsonPropertyName("hasNextPage")] bool HasNextPage,
    [property: JsonPropertyName("endCursor")] string? EndCursor);

internal sealed record ThreadNode(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("isResolved")] bool IsResolved,
    [property: JsonPropertyName("isOutdated")] bool IsOutdated,
    [property: JsonPropertyName("subjectType")] string? SubjectType,
    [property: JsonPropertyName("diffSide")] string? DiffSide,
    [property: JsonPropertyName("startLine")] int? StartLine,
    [property: JsonPropertyName("line")] int? Line,
    [property: JsonPropertyName("originalLine")] int? OriginalLine,
    [property: JsonPropertyName("comments")] ThreadComments? Comments,
    [property: JsonPropertyName("viewerCanReply")] bool ViewerCanReply = false,
    [property: JsonPropertyName("viewerCanResolve")] bool ViewerCanResolve = false,
    [property: JsonPropertyName("viewerCanUnresolve")] bool ViewerCanUnresolve = false);

internal sealed record ThreadComments([property: JsonPropertyName("nodes")] ThreadComment[]? Nodes);

internal sealed record ThreadComment(
    [property: JsonPropertyName("databaseId")] long DatabaseId,
    [property: JsonPropertyName("author")] GitHubAuthor? Author,
    [property: JsonPropertyName("body")] string Body,
    [property: JsonPropertyName("createdAt")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("viewerDidAuthor")] bool ViewerDidAuthor = false,
    [property: JsonPropertyName("state")] string? State = null,
    [property: JsonPropertyName("diffHunk")] string? DiffHunk = null,
    [property: JsonPropertyName("pullRequestReview")] ThreadCommentReview? Review = null);

internal sealed record ThreadCommentReview([property: JsonPropertyName("id")] string? Id);

[JsonSerializable(typeof(ThreadResponse))]
internal sealed partial class ReviewThreadJsonContext : JsonSerializerContext;
