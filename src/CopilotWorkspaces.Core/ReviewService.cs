using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CopilotWorkspaces.Core;

public sealed record PullRequest(int Number, string Title, string Author, bool IsDraft)
{
    public string Summary => $"#{Number} · {Author}{(IsDraft ? " · Draft" : "")}";
}

public sealed record Issue(int Number, string Title, string Author, IReadOnlyList<string> Labels)
{
    public string Summary => Labels.Count == 0
        ? $"#{Number} · {Author}"
        : $"#{Number} · {Author} · {string.Join(", ", Labels)}";
}

public sealed record ReviewWorkspace(
    string Directory, string Remote, string Repository,
    IReadOnlyList<PullRequest> PullRequests, IReadOnlyList<Issue> Issues);

public enum DiffKind { Context, Header, Added, Removed }

public sealed record DiffRow(string Text, DiffKind Kind)
{
    public bool IsAdded => Kind == DiffKind.Added;
    public bool IsRemoved => Kind == DiffKind.Removed;
    public bool IsHeader => Kind == DiffKind.Header;
}

public sealed class ReviewService(RunCommand run)
{
    public ReviewService() : this(CommandRunner.RunAsync)
    {
    }

    public async Task<string> FindCheckoutAsync(string directory, CancellationToken cancellationToken) =>
        (await run(directory, "git", ["rev-parse", "--show-toplevel"], cancellationToken)
            .ConfigureAwait(false)).TrimEnd('\r', '\n');

    public async Task<IReadOnlyList<string>> ListWorktreesAsync(string directory, CancellationToken cancellationToken)
    {
        var output = await run(directory, "git", ["worktree", "list", "--porcelain"], cancellationToken)
            .ConfigureAwait(false);
        return output.Split('\n', StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith("worktree ", StringComparison.Ordinal))
            .Select(line => line["worktree ".Length..])
            .ToArray();
    }

    public async Task<ReviewWorkspace> OpenAsync(string directory, CancellationToken cancellationToken)
    {
        var root = await FindCheckoutAsync(directory, cancellationToken).ConfigureAwait(false);
        var remotes = await run(root, "git", ["remote"], cancellationToken).ConfigureAwait(false);
        var names = remotes.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var remote = names.Contains("upstream", StringComparer.Ordinal) ? "upstream"
            : names.Contains("origin", StringComparer.Ordinal) ? "origin"
            : throw new CommandException("This checkout has neither an 'upstream' nor an 'origin' remote.");
        var url = (await run(root, "git", ["remote", "get-url", remote], cancellationToken)
            .ConfigureAwait(false)).TrimEnd('\r', '\n');
        var repository = GitHubRepository.ParseRemote(remote, url);
        var pullRequests = ListPullRequestsAsync(root, repository, cancellationToken);
        var issues = ListIssuesAsync(root, repository, cancellationToken);
        await Task.WhenAll(pullRequests, issues).ConfigureAwait(false);
        return new(root, remote, repository, await pullRequests.ConfigureAwait(false), await issues.ConfigureAwait(false));
    }

    public async Task<IReadOnlyList<PullRequest>> ListPullRequestsAsync(
        string directory, string repository, CancellationToken cancellationToken)
    {
        var json = await RunGitHubAsync(directory, repository,
            ["pr", "list", "--repo", repository, "--state", "open", "--limit", "100", "--json", "number,title,author,isDraft"],
            cancellationToken).ConfigureAwait(false);
        var requests = JsonSerializer.Deserialize(json, GitHubJsonContext.Default.GitHubPullRequestArray)
            ?? throw new JsonException("GitHub CLI returned no pull request list.");
        return requests.Select(pr => new PullRequest(pr.Number, pr.Title, pr.Author?.Login ?? "[deleted]", pr.IsDraft))
            .ToArray();
    }

    public async Task<IReadOnlyList<Issue>> ListIssuesAsync(
        string directory, string repository, CancellationToken cancellationToken)
    {
        var json = await RunGitHubAsync(directory, repository,
            ["issue", "list", "--repo", repository, "--state", "open", "--limit", "100", "--json", "number,title,author,labels"],
            cancellationToken).ConfigureAwait(false);
        var issues = JsonSerializer.Deserialize(json, GitHubJsonContext.Default.GitHubIssueArray)
            ?? throw new JsonException("GitHub CLI returned no issue list.");
        return issues.Select(issue => new Issue(issue.Number, issue.Title, issue.Author?.Login ?? "[deleted]",
            issue.Labels?.Select(label => label.Name).ToArray() ?? [])).ToArray();
    }

    private async Task<string> RunGitHubAsync(string directory, string repository, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            return await run(directory, "gh", arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (CommandException error) when (error is not GitHubAuthException && GitHubAuth.IsAuthFailure(error.Message))
        {
            throw new GitHubAuthException(repository[..repository.IndexOf('/')], error.Message, error);
        }
    }

    public async Task<IReadOnlyList<DiffRow>> LoadDiffAsync(
        ReviewWorkspace workspace, int number, CancellationToken cancellationToken)
    {
        var diff = await RunGitHubAsync(workspace.Directory, workspace.Repository,
            ["pr", "diff", number.ToString(CultureInfo.InvariantCulture), "--repo", workspace.Repository, "--color", "never"],
            cancellationToken).ConfigureAwait(false);

        var rows = new List<DiffRow>();
        var inHunk = false;
        using var reader = new StringReader(diff);
        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                inHunk = false;
            }
            else if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                rows.Add(new(line, DiffKind.Header));
                inHunk = true;
                continue;
            }

            var kind = !inHunk ? DiffKind.Header
                : line.StartsWith('+') ? DiffKind.Added
                : line.StartsWith('-') ? DiffKind.Removed
                : DiffKind.Context;
            rows.Add(new(line, kind));
        }

        return rows;
    }
}

internal sealed record GitHubPullRequest(
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("author")] GitHubAuthor? Author,
    [property: JsonPropertyName("isDraft")] bool IsDraft);

internal sealed record GitHubAuthor([property: JsonPropertyName("login")] string? Login);

internal sealed record GitHubIssue(
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("author")] GitHubAuthor? Author,
    [property: JsonPropertyName("labels")] GitHubLabel[]? Labels);

internal sealed record GitHubLabel([property: JsonPropertyName("name")] string Name);

[JsonSerializable(typeof(GitHubPullRequest[]))]
[JsonSerializable(typeof(GitHubIssue[]))]
internal sealed partial class GitHubJsonContext : JsonSerializerContext;
