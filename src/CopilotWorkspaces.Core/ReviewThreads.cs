using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CopilotWorkspaces.Core;

public sealed record ReviewThreadComment(long Id, string Author, string Body, DateTimeOffset CreatedAt);

/// <summary>
/// A review thread anchored to a file. <see cref="Line"/> is null for file-level threads and for threads whose line
/// no longer exists at the PR head; <see cref="OriginalLine"/> still locates those in the commit they were written on.
/// </summary>
public sealed record ReviewThread(string Id, string Path, bool IsResolved, bool IsOutdated, bool IsFileLevel,
    bool IsLeftSide, int? StartLine, int? Line, int? OriginalLine, IReadOnlyList<ReviewThreadComment> Comments);

public static class ReviewThreads
{
    private const string Query = """
        query($owner: String!, $name: String!, $number: Int!, $after: String) {
          repository(owner: $owner, name: $name) {
            pullRequest(number: $number) {
              reviewThreads(first: 100, after: $after) {
                pageInfo { hasNextPage endCursor }
                nodes {
                  id path isResolved isOutdated subjectType diffSide startLine line originalLine
                  comments(first: 100) { nodes { databaseId author { login } body createdAt } }
                }
              }
            }
          }
        }
        """;

    internal static async Task<IReadOnlyList<ReviewThread>> LoadAsync(
        Func<IReadOnlyList<string>, Task<string>> runGitHub, string repository, int number)
    {
        var parts = repository.Split('/');
        var threads = new List<ReviewThread>();
        string? after = null;
        do
        {
            List<string> arguments = ["api", "graphql", "--hostname", parts[0], "-F", $"owner={parts[1]}",
                "-F", $"name={parts[2]}", "-F", $"number={number.ToString(CultureInfo.InvariantCulture)}",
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
                    comment.Author?.Login ?? "[deleted]", comment.Body, comment.CreatedAt)).ToArray())));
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
    [property: JsonPropertyName("comments")] ThreadComments? Comments);

internal sealed record ThreadComments([property: JsonPropertyName("nodes")] ThreadComment[]? Nodes);

internal sealed record ThreadComment(
    [property: JsonPropertyName("databaseId")] long DatabaseId,
    [property: JsonPropertyName("author")] GitHubAuthor? Author,
    [property: JsonPropertyName("body")] string Body,
    [property: JsonPropertyName("createdAt")] DateTimeOffset CreatedAt);

[JsonSerializable(typeof(ThreadResponse))]
internal sealed partial class ReviewThreadJsonContext : JsonSerializerContext;
