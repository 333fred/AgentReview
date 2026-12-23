using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AgentReview.Core;

/// <param name="State">GitHub's state when the pull request isn't open, such as <c>MERGED</c> or <c>CLOSED</c>.</param>
public sealed record PullRequest(int Number, string Title, string Author, bool IsDraft, string? State = null)
{
    /// <summary>Whether the shown workspace pins this pull request rather than listing it as an open suggestion.</summary>
    public bool IsPinned { get; init; }

    /// <summary>The <c>host/repository-ID</c> repository the pull request belongs to.</summary>
    public string? Repository { get; init; }

    public string? HeadRepository { get; init; }

    /// <summary>The branch the pull request merges from.</summary>
    public string? HeadBranch { get; init; }

    public string? HeadCommit { get; init; }

    // Orders head responses by when their requests started, so a slow response can't supersede a later visit.
    internal long HeadObservation { get; init; }

    // Live list and detail requests share an order; a listing restored from disk has no live observation.
    internal long StateObservation { get; init; }

    // A cached head's observation is when the cache was read, after the writes queued before it.
    internal bool HeadIsCached { get; init; }

    public bool HasNewPushes { get; init; }

    public string? PushNotice => HasNewPushes ? "New pushes" : null;

    /// <summary>The owner of the fork the head branch lives in, or null when it's in the same repository.</summary>
    public string? HeadOwner { get; init; }

    /// <summary>How many of the shown workspace's Copilot sessions ran on the head branch.</summary>
    public int SessionCount { get; init; }

    public string Summary => $"#{Number} · {Author}{(IsDraft ? " · Draft" : "")}{StateSuffix(State)}"
        + (SessionCount switch { 0 => "", 1 => " · 1 session", _ => $" · {SessionCount} sessions" });

    /// <summary>
    /// Whether a session ran on this pull request's head branch. A fork's branch only matches sessions whose
    /// checkout's repository, or the repository the Copilot CLI recorded for them, is that fork, so a fork's
    /// <c>main</c> doesn't claim every session on the upstream's <c>main</c>.
    /// </summary>
    public bool IsWorkedOnBy(CopilotSession session, string? repositoryId) =>
        HeadBranch is { Length: > 0 } branch && string.Equals(session.Branch, branch, StringComparison.Ordinal)
        && (HeadRepository ?? (HeadOwner is null ? Repository : null)) is { } head
        && (head == repositoryId || head == session.RecordedRepositoryId);

    internal static string StateSuffix(string? state) => state is null or "" or "OPEN" ? ""
        : $" · {char.ToUpperInvariant(state[0])}{state[1..].ToLowerInvariant()}";
}

public sealed record Issue(int Number, string Title, string Author, IReadOnlyList<string> Labels, string? State = null)
{
    public bool IsPinned { get; init; }

    internal long StateObservation { get; init; }

    /// <summary>The <c>host/repository-ID</c> repository the issue belongs to.</summary>
    public string? Repository { get; init; }

    public string Summary => (Labels.Count == 0
        ? $"#{Number} · {Author}"
        : $"#{Number} · {Author} · {string.Join(", ", Labels)}") + PullRequest.StateSuffix(State);
}

/// <param name="Directory">The checkout, or a neutral working directory when <paramref name="HasCheckout"/> is false.</param>
/// <param name="HasCheckout">False for a repository reviewed only through GitHub.</param>
public sealed record ReviewWorkspace(
    string Directory, string Remote, string Repository,
    IReadOnlyList<PullRequest> PullRequests, IReadOnlyList<Issue> Issues, bool HasCheckout = true)
{
    public string? RepositoryName { get; init; }
    public string? CheckoutNotice { get; init; }
}

/// <param name="Head">The pull request commit that review comments anchor to.</param>
public sealed record PullRequestDiff(
    IReadOnlyList<DiffRow> Rows, string Head, string? Worktree, bool IsLocalPatch, string? Notice)
{
    /// <summary>The right side is <see cref="Worktree"/>'s files on disk rather than <see cref="Head"/>.</summary>
    public bool IsWorkingTree { get; init; }

    /// <summary>
    /// The diff to <see cref="Head"/> when the working tree has uncommitted changes, which is what GitHub anchors
    /// review comments to; null when <see cref="Rows"/> already matches the head.
    /// </summary>
    public IReadOnlyList<DiffRow>? HeadRows { get; init; }

    public bool HasLocalChanges => HeadRows is not null;

    /// <summary>The checkout found for the pull request, local or not, and where it stood when the diff loaded.</summary>
    public PullRequestCheckout? Checkout { get; init; }

    /// <summary>The commit the working tree was at when the diff loaded; edits are safe only while it still is.</summary>
    public string? LocalHead => Checkout?.LocalHead;

    /// <summary>Whether the working tree had uncommitted or untracked changes when the diff loaded.</summary>
    public bool HasUncommittedChanges { get; init; }
}

public enum DiffKind { Context, Header, Added, Removed }

public sealed record DiffRow(string Text, DiffKind Kind)
{
    public bool IsAdded => Kind == DiffKind.Added;
    public bool IsRemoved => Kind == DiffKind.Removed;
    public bool IsHeader => Kind == DiffKind.Header;
}

public sealed partial class ReviewService(RunCommand run)
{
    private static long s_headObservation;

    internal static long NextHeadObservation() => Interlocked.Increment(ref s_headObservation);

    /// <summary>The runner the service's commands go through, for helpers that should share it.</summary>
    internal RunCommand Run => run;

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
        var repository = await IdentifyRepositoryAsync(directory, cancellationToken).ConfigureAwait(false);
        return await OpenAsync(repository, directory, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists a repository that has no checkout. Reviews of it come entirely from GitHub.</summary>
    public Task<ReviewWorkspace> OpenRemoteAsync(string repository, CancellationToken cancellationToken) =>
        OpenAsync(new RepositoryRecord(repository), null, cancellationToken);

    internal async Task<ReviewWorkspace> OpenAsync(RepositoryRecord repository, string? checkout, CancellationToken cancellationToken)
    {
        var current = await ReadRepositoryAsync(repository.Id, cancellationToken).ConfigureAwait(false);
        var workspace = new ReviewWorkspace(Path.GetTempPath(), "", current.Id, [], [], HasCheckout: false)
            { RepositoryName = current.Slug };
        workspace = await UseCheckoutIfValidAsync(workspace, checkout, cancellationToken).ConfigureAwait(false);
        var pullRequests = ListPullRequestsAsync(workspace.Directory, current.Id, cancellationToken);
        var issues = ListIssuesAsync(workspace.Directory, current.Id, cancellationToken);
        await Task.WhenAll(pullRequests, issues).ConfigureAwait(false);
        return workspace with { PullRequests = await pullRequests.ConfigureAwait(false), Issues = await issues.ConfigureAwait(false) };
    }

    public async Task<RepositoryRecord> IdentifyRepositoryAsync(string directory, CancellationToken cancellationToken)
    {
        var (root, remote, slug, _) = await ResolveRemoteAsync(directory, cancellationToken).ConfigureAwait(false);
        RepositoryRecord repository;
        try
        {
            repository = await ResolveRepositoryAsync(slug, cancellationToken).ConfigureAwait(false);
        }
        catch (CommandException failure) when (failure is not GitHubAuthException
            && failure.Message.Contains("(HTTP 404)", StringComparison.Ordinal))
        {
            throw new NoReviewRemoteException($"The '{remote}' remote names {slug}, which GitHub doesn't have.");
        }
        catch (CommandException failure) when (SplitRepository(slug).Host is var host && host != "github.com"
            && IsDefiniteAnswer(failure.Message))
        {
            // Only a host gh has no account for is another forge, and only once it has answered. An expired login,
            // or not being able to tell, keeps the failure so it can be fixed rather than recorded without a GitHub identity.
            if (await HasGitHubAccountAsync(host, cancellationToken).ConfigureAwait(false) == false)
                throw new NoReviewRemoteException($"The '{remote}' remote names {slug}, on a host GitHub CLI has no account for.");
            throw;
        }

        return repository with { LocalPath = Path.GetFullPath(root) };

        // gh's not-signed-in error, or a client error from the host other than sign-in and rate limits. Network
        // failures carry no status, and server errors may pass, so neither says what the host is.
        static bool IsDefiniteAnswer(string message) =>
            message.Contains("gh auth login", StringComparison.Ordinal) && !message.Contains("HTTP 401", StringComparison.Ordinal)
            || HttpStatus().Match(message) is { Success: true } match
                && int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture) is >= 400 and < 500 and not (401 or 403 or 429);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\bHTTP ([1-5][0-9]{2})\b")]
    private static partial System.Text.RegularExpressions.Regex HttpStatus();

    /// <summary>Whether GitHub CLI has an account for <paramref name="host"/>, or null if that can't be told.</summary>
    private async Task<bool?> HasGitHubAccountAsync(string host, CancellationToken token)
    {
        try
        {
            var json = await run(Path.GetTempPath(), "gh", ["auth", "status", "--hostname", host, "--json", "hosts"], token)
                .ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("hosts", out var hosts) || hosts.ValueKind != JsonValueKind.Object)
                return null;
            foreach (var entry in hosts.EnumerateObject())
            {
                if (string.Equals(entry.Name, host, StringComparison.OrdinalIgnoreCase)
                    && entry.Value.ValueKind == JsonValueKind.Array && entry.Value.GetArrayLength() > 0)
                    return true;
            }
            return false;
        }
        catch (Exception error) when (error is CommandException or JsonException)
        {
            return null;
        }
    }

    internal async Task<ReviewWorkspace> UseCheckoutAsync(ReviewWorkspace workspace, string directory, CancellationToken token)
    {
        var (root, remote, _) = await VerifyCheckoutAsync(workspace, directory, token).ConfigureAwait(false);
        return workspace with { Directory = root, Remote = remote, HasCheckout = true, CheckoutNotice = null };
    }

    internal async Task<ReviewWorkspace> UseCheckoutIfValidAsync(ReviewWorkspace workspace, string? directory, CancellationToken token)
    {
        workspace = workspace with { Directory = Path.GetTempPath(), Remote = "", HasCheckout = false, CheckoutNotice = null };
        if (directory is null)
            return workspace;
        try
        {
            return await UseCheckoutAsync(workspace, directory, token).ConfigureAwait(false);
        }
        catch (CheckoutIdentityException error)
        {
            return workspace with { CheckoutNotice = error.Message };
        }
    }

    private async Task<(string Root, string Remote, string Repository, string Url)> ResolveRemoteAsync(
        string directory, CancellationToken cancellationToken)
    {
        var root = await FindCheckoutAsync(directory, cancellationToken).ConfigureAwait(false);
        var remotes = await run(root, "git", ["remote"], cancellationToken).ConfigureAwait(false);
        var names = remotes.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var remote = names.Contains("upstream", StringComparer.Ordinal) ? "upstream"
            : names.Contains("origin", StringComparer.Ordinal) ? "origin"
            : throw new NoReviewRemoteException("This checkout has neither an 'upstream' nor an 'origin' remote.");
        var url = (await run(root, "git", ["remote", "get-url", remote], cancellationToken)
            .ConfigureAwait(false)).TrimEnd('\r', '\n');
        return (root, remote, GitHubRepository.ParseRemote(remote, url), url);
    }

    public async Task<IReadOnlyList<PullRequest>> ListPullRequestsAsync(
        string directory, string repository, CancellationToken cancellationToken)
    {
        var observation = NextHeadObservation();
        var json = await ListRepositoryItemsAsync(directory, repository, "pullRequests",
            "number title author { login } isDraft headRefName isCrossRepository headRepositoryOwner { login } headRepository { fullDatabaseId } headRefOid",
            ".data.node.pullRequests.nodes", cancellationToken).ConfigureAwait(false);
        var requests = JsonSerializer.Deserialize(json, GitHubJsonContext.Default.GitHubPullRequestArray)
            ?? throw new JsonException("GitHub CLI returned no pull request list.");
        return requests.Select(pr => pr.ToPullRequest(repository, observation) with { StateObservation = observation }).ToArray();
    }

    public async Task<IReadOnlyList<Issue>> ListIssuesAsync(
        string directory, string repository, CancellationToken cancellationToken)
    {
        var observation = NextHeadObservation();
        var json = await ListRepositoryItemsAsync(directory, repository, "issues",
            "number title author { login } labels(first: 100) { nodes { name } }",
            ".data.node.issues.nodes | map(.labels = (.labels.nodes // []))", cancellationToken).ConfigureAwait(false);
        var issues = JsonSerializer.Deserialize(json, GitHubJsonContext.Default.GitHubIssueArray)
            ?? throw new JsonException("GitHub CLI returned no issue list.");
        return issues.Select(issue => new Issue(issue.Number, issue.Title, issue.Author?.Login ?? "[deleted]",
            issue.Labels?.Select(label => label.Name).ToArray() ?? [])
            { Repository = repository, StateObservation = observation }).ToArray();
    }

    private async Task<string> ListRepositoryItemsAsync(string directory, string repository, string connection,
        string fields, string projection, CancellationToken token)
    {
        var (host, _) = SplitRepository(repository);
        var node = await RepositoryNodeAsync(repository, token).ConfigureAwait(false);
        return await RunGitHubRawAsync(directory, host, ["api", "--hostname", host, "graphql", "-f",
            $"query=query($id: ID!) {{ node(id: $id) {{ ... on Repository {{ {connection}(first: 100, states: OPEN, orderBy: {{field: CREATED_AT, direction: DESC}}) {{ nodes {{ {fields} }} }} }} }} }}",
            "-f", $"id={node}", "--jq", projection], token).ConfigureAwait(false);
    }

    /// <summary>Loads one pull request in any state, for pinned items that the open list doesn't include.</summary>
    public async Task<PullRequest> LoadPullRequestAsync(
        string directory, string repository, int number, CancellationToken cancellationToken)
    {
        var observation = NextHeadObservation();
        var json = await ReadRepositoryItemAsync(directory, repository, true, number,
            "number title author { login } isDraft state headRefName isCrossRepository headRepositoryOwner { login } headRepository { fullDatabaseId } headRefOid",
            "", cancellationToken).ConfigureAwait(false);
        var pr = JsonSerializer.Deserialize(json, GitHubJsonContext.Default.GitHubPullRequest)
            ?? throw new JsonException("GitHub CLI returned no pull request.");
        return pr.ToPullRequest(repository, observation) with { StateObservation = observation };
    }

    /// <summary>The Markdown description of a pull request or issue, for previews that don't need the conversation.</summary>
    public async Task<string> LoadBodyAsync(
        string directory, string repository, bool pullRequest, int number, CancellationToken cancellationToken)
    {
        var json = await ReadRepositoryItemAsync(directory, repository, pullRequest, number, "body", "",
            cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String
            ? body.GetString() ?? ""
            : "";
    }

    /// <summary>Loads one issue in any state, for pinned items that the open list doesn't include.</summary>
    public async Task<Issue> LoadIssueAsync(
        string directory, string repository, int number, CancellationToken cancellationToken)
    {
        var observation = NextHeadObservation();
        var json = await ReadRepositoryItemAsync(directory, repository, false, number,
            "number title author { login } labels(first: 100) { nodes { name } } state",
            " | .labels = (.labels.nodes // [])", cancellationToken).ConfigureAwait(false);
        var issue = JsonSerializer.Deserialize(json, GitHubJsonContext.Default.GitHubIssue)
            ?? throw new JsonException("GitHub CLI returned no issue.");
        return new(issue.Number, issue.Title, issue.Author?.Login ?? "[deleted]",
            issue.Labels?.Select(label => label.Name).ToArray() ?? [], issue.State)
            { Repository = repository, StateObservation = observation };
    }

    private async Task<string> ReadRepositoryItemAsync(string directory, string repository, bool pullRequest, int number,
        string fields, string projection, CancellationToken token, params ItemConnection[] connections)
    {
        var (host, _) = SplitRepository(repository);
        var node = await RepositoryNodeAsync(repository, token).ConfigureAwait(false);
        var field = pullRequest ? "pullRequest" : "issue";
        var after = connections.Length > 0 ? ", $after: String" : "";
        var pages = string.Concat(connections.Select(connection =>
            $" | .pages_.{connection.Name} = {{id: {connection.Owner}.id, page: {connection.Owner}.{connection.Field}.pageInfo}}"
            + $" | .{connection.Name} = (({connection.Owner}.{connection.Field}.nodes // []){connection.Map})"));
        var json = await RunGitHubRawAsync(directory, host, ["api", "--hostname", host, "graphql", "-f",
            $"query=query($id: ID!, $number: Int!{after}) {{ node(id: $id) {{ ... on Repository {{ {field}(number: $number) {{ {fields} }} }} }} }}",
            "-f", $"id={node}", "-F", $"number={number.ToString(CultureInfo.InvariantCulture)}", "--jq",
            $".data.node.{field}{pages}{projection}"], token).ConfigureAwait(false);
        return connections.Length == 0 ? json : await ReadRemainingPagesAsync(directory, host, json, connections, token)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// A list in an item query that can run past one page. GitHub returns at most 100 entries at a time, and the
    /// newest comments and the failing checks are as likely as any to be past the first page.
    /// </summary>
    /// <param name="Name">The flattened property the entries are returned in.</param>
    /// <param name="Owner">The jq path, from the item, of the node that has the list; empty for the item itself.</param>
    /// <param name="OwnerType">The GraphQL type of that node, to read further pages from it by its ID.</param>
    /// <param name="Field">The list's field on that node.</param>
    /// <param name="Map">A jq filter applied to each page's entries.</param>
    private sealed record ItemConnection(string Name, string Owner, string OwnerType, string Field, string Nodes, string Map = "")
    {
        public string Selection => $"{Field}(first: 100, after: $after) {{ pageInfo {{ hasNextPage endCursor }} nodes {{ {Nodes} }} }}";
    }

    private async Task<string> ReadRemainingPagesAsync(string directory, string host, string json,
        IReadOnlyList<ItemConnection> connections, CancellationToken token)
    {
        if (JsonNode.Parse(json) is not JsonObject item)
            return json;
        var pages = item["pages_"] as JsonObject;
        item.Remove("pages_");
        foreach (var connection in connections)
        {
            var owner = pages?[connection.Name]?["id"]?.GetValue<string>();
            var page = pages?[connection.Name]?["page"];
            var entries = item[connection.Name] as JsonArray;
            while (page?["hasNextPage"]?.GetValue<bool>() == true)
            {
                if (owner is null || entries is null || page["endCursor"]?.GetValue<string>() is not { } cursor)
                    throw new JsonException($"GitHub didn't say where the next page of {connection.Name} starts.");
                var next = JsonNode.Parse(await RunGitHubRawAsync(directory, host, ["api", "--hostname", host, "graphql", "-f",
                        $"query=query($id: ID!, $after: String) {{ node(id: $id) {{ ... on {connection.OwnerType} {{ {connection.Selection} }} }} }}",
                        "-f", $"id={owner}", "-f", $"after={cursor}", "--jq",
                        $".data.node.{connection.Field} | {{pageInfo, nodes: ((.nodes // []){connection.Map})}}"], token)
                    .ConfigureAwait(false))
                    ?? throw new JsonException($"GitHub returned no further {connection.Name}.");
                foreach (var entry in next["nodes"] as JsonArray ?? [])
                    entries.Add(entry?.DeepClone());
                page = next["pageInfo"];
            }
        }
        return item.ToJsonString();
    }

    /// <summary>
    /// Looks up a referenced pull request or issue. GitHub numbers both together, and its issues API answers for
    /// either, with the repository's current name if it was renamed or transferred.
    /// </summary>
    public async Task<ResolvedItem> ResolveReferenceAsync(ItemReference reference, CancellationToken cancellationToken)
    {
        var repository = await ResolveRepositoryAsync(reference.Repository, cancellationToken).ConfigureAwait(false);
        var (host, id) = SplitRepository(repository.Id);
        string json;
        try
        {
            json = await RunGitHubRawAsync(Path.GetTempPath(), host,
                ["api", "--hostname", host, $"repositories/{id}/issues/{reference.Number.ToString(CultureInfo.InvariantCulture)}"],
                cancellationToken).ConfigureAwait(false);
        }
        catch (CommandException error) when (error is not GitHubAuthException
            && error.Message.Contains("(HTTP 404)", StringComparison.Ordinal))
        {
            throw new CommandException(
                $"{reference.Display} doesn't exist on {host}, or you don't have access to it.", error);
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("number", out var number)
            || !number.TryGetInt32(out var found))
            throw new JsonException("GitHub CLI returned no pull request or issue.");

        var kind = root.TryGetProperty("pull_request", out var pull) && pull.ValueKind == JsonValueKind.Object
            ? WorkspaceItemKind.PullRequest : WorkspaceItemKind.Issue;
        var title = root.TryGetProperty("title", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() ?? "" : "";
        if (kind == WorkspaceItemKind.Issue && root.TryGetProperty("html_url", out var url)
            && url.ValueKind == JsonValueKind.String && ItemReference.TryParse(url.GetString(), out var moved, out _)
            && (found != reference.Number || !string.Equals(moved.Repository, repository.Slug, StringComparison.OrdinalIgnoreCase)))
        {
            if (!root.TryGetProperty("node_id", out var node) || node.ValueKind != JsonValueKind.String)
                throw new JsonException("GitHub did not return an ID for the moved issue.");
            var destination = await RunGitHubRawAsync(Path.GetTempPath(), host,
                ["api", "--hostname", host, "graphql", "-f",
                    "query=query($id: ID!) { node(id: $id) { ... on Issue { repository { fullDatabaseId } } } }",
                    "-f", $"id={node.GetString()}", "--jq", ".data.node.repository.fullDatabaseId"],
                cancellationToken).ConfigureAwait(false);
            if (!long.TryParse(destination.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var destinationId)
                || destinationId <= 0)
                throw new JsonException("GitHub did not return the moved issue's repository ID.");
            repository = await ReadRepositoryAsync($"{host}/{destinationId.ToString(CultureInfo.InvariantCulture)}",
                cancellationToken).ConfigureAwait(false);
        }
        return new(repository, found, kind, title);
    }

    internal async Task<GitHubIssue> LoadIssueDocumentAsync(
        string directory, string repository, int number, CancellationToken cancellationToken)
    {
        var json = await ReadRepositoryItemAsync(directory, repository, false, number, $$"""
            id number title author { login } labels(first: 100) { nodes { name } } state stateReason body
            {{IssueComments.Selection}} createdAt closedAt assignees(first: 100) { nodes { login } } milestone { title }
            reactionGroups { content users { totalCount } } repository { nameWithOwner }
            """, " | .labels = .labels.nodes | .assignees = .assignees.nodes | .repositoryName = .repository.nameWithOwner | del(.repository)",
            cancellationToken, IssueComments).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, GitHubJsonContext.Default.GitHubIssue)
            ?? throw new JsonException("GitHub CLI returned no issue.");
    }

    internal async Task<GitHubReview?> FindViewerReviewAsync(ReviewWorkspace workspace, PullRequestDetails details,
        CancellationToken cancellationToken)
    {
        var reviews = (details.Reviews ?? []).Where(review => review.SubmittedAt is not null
            && review.State is "APPROVED" or "CHANGES_REQUESTED" or "COMMENTED" or "DISMISSED").ToArray();
        if (reviews.Length == 0)
            return null;

        var host = workspace.Repository.Split('/')[0];
        var output = await RunGitHubAsync(workspace.Directory, workspace.Repository,
            ["api", "--hostname", host, "user", "--jq", ".login"], cancellationToken).ConfigureAwait(false);
        var login = output.Trim();
        if (login.Length == 0)
            throw new JsonException("GitHub CLI returned no signed-in username.");
        return reviews.Where(review => string.Equals(review.Author?.Login, login, StringComparison.OrdinalIgnoreCase))
            .MaxBy(review => review.SubmittedAt);
    }

    internal async Task<GitHubIssueReference[]> LoadLinkedIssuesAsync(
        string directory, string repository, int number, CancellationToken cancellationToken)
    {
        var json = await ReadRepositoryItemAsync(directory, repository, true, number, $"id {ClosingIssues.Selection}",
            "", cancellationToken, ClosingIssues).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, GitHubJsonContext.Default.GitHubIssueReferences)?.Issues
            ?? throw new JsonException("GitHub CLI returned no linked issues field.");
    }

    internal async Task CreateWorktreeAsync(ReviewWorkspace workspace, string path, int number, bool pullRequest,
        CancellationToken cancellationToken)
    {
        if (!workspace.HasCheckout || number <= 0)
            throw new ArgumentException("A local checkout and a positive item number are required.");

        var item = number.ToString(CultureInfo.InvariantCulture);
        CheckDestination();
        if (pullRequest)
        {
            var reference = $"refs/agent-review/pull/{item}";
            await FetchAsync(workspace, [$"+refs/pull/{item}/head:{reference}"], cancellationToken, quiet: false).ConfigureAwait(false);
            CheckDestination();
            await run(workspace.Directory, "git", ["worktree", "add", "--detach", "--", path, reference],
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var (root, _, _) = await VerifyCheckoutAsync(workspace, workspace.Directory, cancellationToken).ConfigureAwait(false);
            CheckDestination();
            await run(root, "git", ["worktree", "add", "-b", $"issue-{item}", "--", path, "HEAD"],
                cancellationToken).ConfigureAwait(false);
        }

        void CheckDestination()
        {
            if (Path.Exists(path))
                throw new IOException($"The worktree destination already exists: {path}");
        }
    }

    private Task<string> RunGitHubAsync(string directory, string repository, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken) =>
        RunGitHubRawAsync(directory, SplitRepository(repository).Host, arguments, cancellationToken);

    private async Task<string> RunGitHubRawAsync(string directory, string host, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            return await run(directory, "gh", arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (CommandException error) when (error is not GitHubAuthException && GitHubAuth.IsAuthFailure(error.Message))
        {
            throw new GitHubAuthException(host, error.Message, error);
        }
    }

    /// <summary>
    /// Loads a pull request's patch from GitHub. GitHub refuses patches of more than 300 files, so those come from
    /// comparing its base and head instead, which is the same three-dot diff without that limit.
    /// </summary>
    public Task<IReadOnlyList<DiffRow>> LoadDiffAsync(ReviewWorkspace workspace, int number, CancellationToken cancellationToken) =>
        LoadDiffAsync(workspace, number, null, cancellationToken);

    /// <param name="details">
    /// The details the patch will be shown against. When given, the patch is confirmed to be for their head, since
    /// GitHub's diff shows whatever the head is now.
    /// </param>
    internal async Task<IReadOnlyList<DiffRow>> LoadDiffAsync(
        ReviewWorkspace workspace, int number, PullRequestDetails? details, CancellationToken cancellationToken)
    {
        string diff;
        try
        {
            var (host, id) = SplitRepository(workspace.Repository);
            diff = await RunGitHubRawAsync(workspace.Directory, host,
                ["api", "--hostname", host, "-H", "Accept: application/vnd.github.diff",
                    $"repositories/{id}/pulls/{number.ToString(CultureInfo.InvariantCulture)}"],
                cancellationToken).ConfigureAwait(false);
        }
        catch (CommandException error) when (error is not GitHubAuthException && IsTooLarge(error.Message))
        {
            details ??= await LoadPullRequestDetailsAsync(workspace, number, cancellationToken).ConfigureAwait(false);
            diff = await CompareAsync(details).ConfigureAwait(false);
            details = null;
        }

        // Reading the head again shows whether the patch matches the details or a head pushed since they were read.
        if (details is not null)
        {
            var current = await LoadHeadAsync(workspace, number, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(current, details.Head, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    diff = await CompareAsync(details).ConfigureAwait(false);
                }
                catch (CommandException error) when (error is not GitHubAuthException)
                {
                    throw new CommandException(
                        $"The pull request's head moved from {details.Head[..12]} to {current[..12]} "
                        + $"while its patch was loading, and the patch for {details.Head[..12]} is unavailable: {error.Message} "
                        + "Refresh to load the latest head.", error);
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return DiffProjection.Parse(diff, cancellationToken);

        Task<string> CompareAsync(PullRequestDetails details)
        {
            var slash = workspace.Repository.IndexOf('/');
            return RunGitHubAsync(workspace.Directory, workspace.Repository,
                ["api", "--hostname", workspace.Repository[..slash], "-H", "Accept: application/vnd.github.diff",
                    $"repositories/{workspace.Repository[(slash + 1)..]}/compare/{details.Base}...{details.Head}"],
                cancellationToken);
        }

        static bool IsTooLarge(string message) =>
            message.Contains("too_large", StringComparison.Ordinal)
            || message.Contains("diff exceeded the maximum", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string> LoadHeadAsync(ReviewWorkspace workspace, int number, CancellationToken cancellationToken)
    {
        var json = await ReadRepositoryItemAsync(workspace.Directory, workspace.Repository, true, number,
            "headRefOid", "", cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty("headRefOid", out var head) && head.GetString() is { } oid && IsObjectId(oid)
            ? oid
            : throw new JsonException("GitHub did not return a valid pull request head.");
    }

    internal async Task<PullRequestDetails> LoadPullRequestDetailsAsync(
        ReviewWorkspace workspace, int number, CancellationToken cancellationToken)
    {
        var observation = NextHeadObservation();
        var json = await ReadRepositoryItemAsync(workspace.Directory, workspace.Repository, true, number, $$"""
            id baseRefOid headRefOid baseRefName headRefName isCrossRepository state body
            labels(first: 100) { nodes { name } } {{PullRequestComments.Selection}}
            {{Reviews.Selection}}
            latestReviews(first: 100) { nodes { {{ReviewFields}} } }
            reviewDecision
            checks: commits(last: 1) { nodes { commit { statusCheckRollup { id {{Checks.Selection}} } } } }
            commits(first: 100) { nodes { commit { oid messageHeadline committedDate
              authors(first: 100) { nodes { user { login } name } }
            } } }
            {{ClosingIssues.Selection}} createdAt url
            """, """
             | .labels = .labels.nodes | .latestReviews = .latestReviews.nodes
             | del(.checks)
             | .commits = (.commits.nodes | map(.commit | .authors = (.authors.nodes | map({login: .user.login, name}))))
            """, cancellationToken, PullRequestComments, Reviews, Checks, ClosingIssues).ConfigureAwait(false);
        var details = JsonSerializer.Deserialize(json, GitHubJsonContext.Default.PullRequestDetails);
        if (details is null || !IsObjectId(details.Base) || !IsObjectId(details.Head))
        {
            throw new JsonException("GitHub did not return valid pull request revisions.");
        }

        return details with { HeadObservation = observation };
    }

    private const string CommentFields = """
        id author { login } body createdAt isMinimized authorAssociation
            includesCreatedEdit reactionGroups { content users { totalCount } } viewerDidAuthor
        """;

    private const string ReviewFields = "id author { login } state body submittedAt commit { oid }";

    private static readonly ItemConnection IssueComments = new("comments", "", "Issue", "comments", CommentFields);
    private static readonly ItemConnection PullRequestComments = new("comments", "", "PullRequest", "comments", CommentFields);
    private static readonly ItemConnection Reviews = new("reviews", "", "PullRequest", "reviews", ReviewFields);
    private static readonly ItemConnection ClosingIssues = new("closingIssuesReferences", "", "PullRequest",
        "closingIssuesReferences", "url number repository { fullDatabaseId }");
    private static readonly ItemConnection Checks = new("statusCheckRollup", ".checks.nodes[0].commit.statusCheckRollup",
        "StatusCheckRollup", "contexts", """
            ... on CheckRun { name status conclusion workflowName: checkSuite { workflowRun { workflow { name } } } }
            ... on StatusContext { context state }
            """, """ | map(if has("workflowName") then .workflowName = .workflowName.workflowRun.workflow.name else . end)""");

    /// <param name="remembered">The checkout last used for this pull request, which is preferred when it still exists.</param>
    /// <param name="onlyWorkspaceCheckout">Whether to look for the pull request only in the workspace's directory.</param>
    /// <param name="chosenCheckout">Whether the user chose that directory for this pull request, so it's reviewed whatever it holds.</param>
    internal async Task<PullRequestDiff> LoadPullRequestDiffAsync(
        ReviewWorkspace workspace, int number, PullRequestDetails details, CancellationToken cancellationToken,
        string? remembered = null, bool onlyWorkspaceCheckout = false, bool chosenCheckout = false)
    {
        string? notice = null;
        if (!workspace.HasCheckout)
        {
            return new(await LoadDiffAsync(workspace, number, details, cancellationToken).ConfigureAwait(false),
                details.Head, null, false, workspace.CheckoutNotice);
        }

        PullRequestCheckout? checkout = null;
        try
        {
            checkout = await FindPullRequestCheckoutAsync(workspace, number, details, remembered, cancellationToken, onlyWorkspaceCheckout,
                    chosenCheckout)
                .ConfigureAwait(false);
            if (checkout is { IsLocal: true, Path: var worktree })
            {
                var mergeBase = await PullRequestMergeBaseAsync(workspace, worktree, details, cancellationToken).ConfigureAwait(false);
                var patch = await run(worktree, "git", [.. DiffArguments, mergeBase, details.Head, "--"], cancellationToken)
                    .ConfigureAwait(false);
                var headRows = DiffProjection.Parse(patch, cancellationToken);
                var status = await run(worktree, "git", ["status", "--porcelain", "-z", "--untracked-files=all"],
                    cancellationToken).ConfigureAwait(false);
                if (status.Length == 0 && checkout.State == CheckoutState.AtHead)
                {
                    return new(headRows, details.Head, worktree, true, null) { IsWorkingTree = true, Checkout = checkout };
                }

                // Local commits and uncommitted changes both show; comments still anchor to the pull request head.
                var local = await WorkingTreeRowsAsync(worktree, mergeBase, cancellationToken).ConfigureAwait(false);
                return new(local, details.Head, worktree, true, null)
                {
                    IsWorkingTree = true,
                    HeadRows = headRows,
                    Checkout = checkout,
                    HasUncommittedChanges = status.Length > 0,
                };
            }
        }
        catch (CommandException error)
        {
            notice = $"Using the GitHub patch because the local diff is unavailable: {error.Message}";
        }

        var rows = await LoadDiffAsync(workspace, number, details, cancellationToken).ConfigureAwait(false);
        return new(rows, details.Head, checkout is { IsLocal: true } ? checkout.Path : null, false,
            notice ?? (checkout is { IsLocal: false } ? checkout.Describe(details.Head) : null))
        {
            Checkout = checkout,
        };
    }
    internal async Task<bool> IsCheckedOutAsync(string worktree, string commit, CancellationToken token) =>
        string.Equals((await run(worktree, "git", ["rev-parse", "HEAD"], token).ConfigureAwait(false)).TrimEnd('\r', '\n'),
            commit, StringComparison.OrdinalIgnoreCase);

    internal Task<string> ReadCommitFileAsync(string worktree, string commit, string path, CancellationToken cancellationToken) =>
        run(worktree, "git", ["show", $"{commit}:{path}"], cancellationToken);

    /// <summary>
    /// Reads a file as the diff's right side shows it: from disk for a working-tree diff, and otherwise at the pull
    /// request head, from local objects when present and otherwise from GitHub.
    /// </summary>
    internal async Task<string> ReadPullRequestFileAsync(
        ReviewWorkspace workspace, PullRequestDiff diff, string path, CancellationToken cancellationToken)
    {
        if (diff is { IsWorkingTree: true, Worktree: { } local })
        {
            return await ReadWorkingTreeFileAsync(local, path, cancellationToken).ConfigureAwait(false);
        }

        if (diff.Worktree is not null || workspace.HasCheckout)
        {
            try
            {
                return await ReadCommitFileAsync(diff.Worktree ?? workspace.Directory, diff.Head, path, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (CommandException) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        var slash = workspace.Repository.IndexOf('/');
        var encoded = string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
        return await RunGitHubAsync(workspace.Directory, workspace.Repository,
            ["api", "--hostname", workspace.Repository[..slash], "-H", "Accept: application/vnd.github.raw",
                $"repositories/{workspace.Repository[(slash + 1)..]}/contents/{encoded}?ref={diff.Head}"],
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Lists every file on the diff's right side: the worktree's tracked and addable files for a working-tree diff, and
    /// otherwise the pull request head's, from local objects when present and otherwise from GitHub.
    /// </summary>
    internal async Task<(IReadOnlyList<string> Files, bool Truncated)> ListPullRequestFilesAsync(
        ReviewWorkspace workspace, PullRequestDiff diff, CancellationToken cancellationToken)
    {
        if (diff is { IsWorkingTree: true, Worktree: { } local })
        {
            var files = await run(local, "git", ["ls-files", "-z", "--cached", "--others", "--exclude-standard", "--deduplicate"],
                cancellationToken).ConfigureAwait(false);
            var deleted = (await run(local, "git", ["ls-files", "-z", "--deleted"], cancellationToken).ConfigureAwait(false))
                .Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            return (files.Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(path => !deleted.Contains(path)).ToArray(), false);
        }

        if (diff.Worktree is not null || workspace.HasCheckout)
        {
            try
            {
                var listing = await run(diff.Worktree ?? workspace.Directory, "git",
                    ["ls-tree", "-r", "--name-only", "-z", diff.Head], cancellationToken).ConfigureAwait(false);
                return (listing.Split('\0', StringSplitOptions.RemoveEmptyEntries), false);
            }
            catch (CommandException) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        var slash = workspace.Repository.IndexOf('/');
        var json = await RunGitHubAsync(workspace.Directory, workspace.Repository,
            ["api", "--hostname", workspace.Repository[..slash],
                $"repositories/{workspace.Repository[(slash + 1)..]}/git/trees/{diff.Head}?recursive=1"],
            cancellationToken).ConfigureAwait(false);
        var tree = JsonSerializer.Deserialize(json, GitHubJsonContext.Default.GitHubTree)
            ?? throw new JsonException("GitHub returned no file tree.");
        return (tree.Entries.Where(entry => entry.Type == "blob").Select(entry => entry.Path).ToArray(), tree.Truncated);
    }

    private static bool IsObjectId(string? value) =>
        value is { Length: 40 or 64 } && value.All(char.IsAsciiHexDigit);

    internal async Task<IReadOnlyList<ReviewThread>> LoadReviewThreadsAsync(
        ReviewWorkspace workspace, int number, CancellationToken cancellationToken)
    {
        var node = await RepositoryNodeAsync(workspace.Repository, cancellationToken).ConfigureAwait(false);
        return await ReviewThreads.LoadAsync(arguments => RunGitHubAsync(workspace.Directory, workspace.Repository, arguments,
            cancellationToken), SplitRepository(workspace.Repository).Host, node, number).ConfigureAwait(false);
    }

    /// <summary>
    /// Diffs the commits of one contiguous run of iterations, from local objects when present and otherwise through
    /// GitHub's compare API. Both diff from the merge base, so a first run can start at the PR's base branch head.
    /// </summary>
    internal async Task<IReadOnlyList<DiffRow>> LoadIterationDiffAsync(ReviewWorkspace workspace, string? worktree,
        IterationRange range, CancellationToken cancellationToken)
    {
        if (range.To == PullRequestIterations.WorkingTree && IsObjectId(range.From))
        {
            if (worktree is null)
            {
                throw new ArgumentException("Uncommitted changes need the pull request's worktree.", nameof(worktree));
            }

            // Like the three-dot diffs below, a run starting at the base branch diffs from where the branch left it.
            var mergeBase = (await run(worktree, "git", ["merge-base", range.From, "HEAD"], cancellationToken)
                .ConfigureAwait(false)).TrimEnd('\r', '\n');
            if (!IsObjectId(mergeBase))
            {
                throw new CommandException("Git did not return a valid merge base.");
            }

            return await WorkingTreeRowsAsync(worktree, mergeBase, cancellationToken).ConfigureAwait(false);
        }

        if (!IsObjectId(range.From) || !IsObjectId(range.To))
        {
            throw new ArgumentException("Iteration ranges need full commit IDs.", nameof(range));
        }

        if (worktree is not null || workspace.HasCheckout)
        {
            try
            {
                var patch = await run(worktree ?? workspace.Directory, "git",
                    [.. DiffArguments, $"{range.From}...{range.To}", "--"], cancellationToken).ConfigureAwait(false);
                return DiffProjection.Parse(patch, cancellationToken);
            }
            catch (CommandException) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        var slash = workspace.Repository.IndexOf('/');
        var diff = await RunGitHubAsync(workspace.Directory, workspace.Repository,
            ["api", "--hostname", workspace.Repository[..slash], "-H", "Accept: application/vnd.github.diff",
                $"repositories/{workspace.Repository[(slash + 1)..]}/compare/{range.From}...{range.To}"],
            cancellationToken).ConfigureAwait(false);
        return DiffProjection.Parse(diff, cancellationToken);
    }

    private static readonly string[] DiffArguments =
        ["diff", "--no-ext-diff", "--no-textconv", "--color=never", "--find-renames", "--find-copies",
            "--src-prefix=a/", "--dst-prefix=b/"];

    /// <summary>Diffs <paramref name="from"/> to the files on disk, including untracked files Git would add.</summary>
    private async Task<IReadOnlyList<DiffRow>> WorkingTreeRowsAsync(string worktree, string from, CancellationToken cancellationToken)
    {
        var patch = new StringBuilder(await run(worktree, "git", [.. DiffArguments, from, "--"], cancellationToken)
            .ConfigureAwait(false));
        var untracked = await run(worktree, "git", ["ls-files", "--others", "--exclude-standard", "-z"], cancellationToken)
            .ConfigureAwait(false);
        foreach (var path in untracked.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (patch.Length > 0 && patch[^1] != '\n')
            {
                patch.Append('\n');
            }

            patch.Append(CultureInfo.InvariantCulture, $"diff --git a/{path} b/{path}\nnew file mode 100644\n");
            string text;
            try
            {
                text = (await LocalTextFile.LoadAsync(worktree, path, WorkspaceFiles.MaximumFileBytes, cancellationToken)
                    .ConfigureAwait(false)).Text;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                patch.Append(CultureInfo.InvariantCulture, $"Binary files /dev/null and b/{path} differ\n");
                continue;
            }

            var lines = text.Length == 0 ? [] : text.Split('\n');
            if (lines.Length == 0)
            {
                continue;
            }

            patch.Append(CultureInfo.InvariantCulture, $"--- /dev/null\n+++ b/{path}\n@@ -0,0 +1,{lines.Length} @@\n");
            foreach (var line in lines)
            {
                patch.Append('+').Append(line).Append('\n');
            }
        }

        return DiffProjection.Parse(patch.ToString(), cancellationToken);
    }

    /// <summary>Reads a file from a worktree's disk with LF line endings, as <c>git show</c> would print it.</summary>
    internal static async Task<string> ReadWorkingTreeFileAsync(string worktree, string path, CancellationToken cancellationToken)
    {
        var file = await LocalTextFile.LoadAsync(worktree, path, WorkspaceFiles.MaximumFileBytes, cancellationToken).ConfigureAwait(false);
        return file.HasFinalNewLine ? file.Text + "\n" : file.Text;
    }
}

internal sealed record PullRequestDetails(
    [property: JsonPropertyName("baseRefOid")] string Base,
    [property: JsonPropertyName("headRefOid")] string Head,
    [property: JsonPropertyName("baseRefName")] string BaseBranch,
    [property: JsonPropertyName("headRefName")] string HeadBranch,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("body")] string Body,
    [property: JsonPropertyName("labels")] GitHubLabel[]? Labels,
    [property: JsonPropertyName("comments")] GitHubComment[]? Comments,
    [property: JsonPropertyName("reviews")] GitHubReview[]? Reviews,
    [property: JsonPropertyName("latestReviews")] GitHubReview[]? LatestReviews,
    [property: JsonPropertyName("reviewDecision")] string? ReviewDecision,
    [property: JsonPropertyName("statusCheckRollup")] GitHubCheck[]? Checks,
    [property: JsonPropertyName("commits")] GitHubCommit[]? Commits = null,
    [property: JsonPropertyName("closingIssuesReferences")] GitHubIssueReference[]? LinkedIssues = null,
    [property: JsonPropertyName("id")] string? Id = null)
{
    /// <summary>Whether the head branch is in a fork, where its name doesn't identify a local branch.</summary>
    [JsonPropertyName("isCrossRepository")]
    public bool IsCrossRepository { get; init; }

    [JsonPropertyName("createdAt")]
    public DateTimeOffset? CreatedAt { get; init; }

    [JsonPropertyName("url")]
    public string? Url { get; init; }

    internal long HeadObservation { get; init; }
}

internal sealed record GitHubCommit(
    [property: JsonPropertyName("oid")] string Oid,
    [property: JsonPropertyName("messageHeadline")] string? Headline,
    [property: JsonPropertyName("committedDate")] DateTimeOffset? CommittedAt,
    [property: JsonPropertyName("authors")] GitHubCommitAuthor[]? Authors);

internal sealed record GitHubCommitAuthor(
    [property: JsonPropertyName("login")] string? Login,
    [property: JsonPropertyName("name")] string? Name);

internal sealed record GitHubComment(
    [property: JsonPropertyName("author")] GitHubAuthor? Author,
    [property: JsonPropertyName("body")] string Body,
    [property: JsonPropertyName("createdAt")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("isMinimized")] bool IsMinimized,
    [property: JsonPropertyName("authorAssociation")] string? AuthorAssociation = null,
    [property: JsonPropertyName("includesCreatedEdit")] bool Edited = false,
    [property: JsonPropertyName("reactionGroups")] GitHubReaction[]? Reactions = null,
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("viewerDidAuthor")] bool ViewerDidAuthor = false);

internal sealed record GitHubReview(
    [property: JsonPropertyName("author")] GitHubAuthor? Author,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("body")] string Body,
    [property: JsonPropertyName("submittedAt")] DateTimeOffset? SubmittedAt,
    [property: JsonPropertyName("commit")] GitHubReviewCommit? Commit = null,
    [property: JsonPropertyName("id")] string? Id = null);

internal sealed record GitHubReviewCommit([property: JsonPropertyName("oid")] string? Oid);

internal sealed record GitHubCheck(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("workflowName")] string? Workflow,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("conclusion")] string? Conclusion,
    [property: JsonPropertyName("context")] string? Context,
    [property: JsonPropertyName("state")] string? State);

internal sealed record GitHubPullRequest(
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("author")] GitHubAuthor? Author,
    [property: JsonPropertyName("isDraft")] bool IsDraft,
    [property: JsonPropertyName("state")] string? State = null,
    [property: JsonPropertyName("headRefName")] string? HeadRefName = null,
    [property: JsonPropertyName("isCrossRepository")] bool IsCrossRepository = false,
    [property: JsonPropertyName("headRepositoryOwner")] GitHubAuthor? HeadRepositoryOwner = null,
    [property: JsonPropertyName("headRefOid")] string? HeadRefOid = null,
    [property: JsonPropertyName("headRepository")] GitHubRepositoryNumber? HeadRepository = null)
{
    public PullRequest ToPullRequest(string repository, long observation) =>
        new(Number, Title, Author?.Login ?? "[deleted]", IsDraft, State)
        {
            Repository = repository,
            HeadBranch = HeadRefName,
            HeadCommit = HeadRefOid,
            HeadObservation = string.IsNullOrEmpty(HeadRefOid) ? 0 : observation,
            HeadOwner = IsCrossRepository ? HeadRepositoryOwner?.Login ?? "" : null,
            HeadRepository = IsCrossRepository ? HeadRepository?.Identity(repository[..repository.IndexOf('/')]) : null,
        };
}

internal sealed record GitHubAuthor([property: JsonPropertyName("login")] string? Login);

internal sealed record GitHubIssue(
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("author")] GitHubAuthor? Author,
    [property: JsonPropertyName("labels")] GitHubLabel[]? Labels,
    [property: JsonPropertyName("state")] string? State = null,
    [property: JsonPropertyName("body")] string? Body = null,
    [property: JsonPropertyName("comments")] GitHubComment[]? Comments = null,
    [property: JsonPropertyName("stateReason")] string? StateReason = null,
    [property: JsonPropertyName("createdAt")] DateTimeOffset? CreatedAt = null,
    [property: JsonPropertyName("closedAt")] DateTimeOffset? ClosedAt = null,
    [property: JsonPropertyName("assignees")] GitHubAuthor[]? Assignees = null,
    [property: JsonPropertyName("milestone")] GitHubMilestone? Milestone = null,
    [property: JsonPropertyName("reactionGroups")] GitHubReaction[]? Reactions = null,
    [property: JsonPropertyName("id")] string? Id = null)
{
    /// <summary>The repository's current <c>owner/name</c>, read with the issue by the repository's ID.</summary>
    [JsonPropertyName("repositoryName")]
    public string? RepositoryName { get; init; }
}

internal sealed record GitHubMilestone([property: JsonPropertyName("title")] string? Title);
internal sealed record GitHubReaction(
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("users")] GitHubReactionUsers? Users);
internal sealed record GitHubReactionUsers([property: JsonPropertyName("totalCount")] int TotalCount);

internal sealed record GitHubIssueReference(
    [property: JsonPropertyName("url")] string? Url,
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("repository")] GitHubRepositoryNumber? Repository)
{
    public string? RepositoryId(string host) => Repository?.Identity(host);
}

internal sealed record GitHubRepositoryNumber([property: JsonPropertyName("fullDatabaseId")] string? Id)
{
    public string? Identity(string host) => long.TryParse(Id, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
        && number > 0 ? $"{host}/{number.ToString(CultureInfo.InvariantCulture)}" : null;
}

internal sealed record GitHubIssueReferences(
    [property: JsonPropertyName("closingIssuesReferences")] GitHubIssueReference[]? Issues);

internal sealed record GitHubLabel([property: JsonPropertyName("name")] string Name);

internal sealed record GitHubTree(
    [property: JsonPropertyName("tree")] GitHubTreeEntry[] Entries,
    [property: JsonPropertyName("truncated")] bool Truncated);

internal sealed record GitHubTreeEntry(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("type")] string Type);

[JsonSerializable(typeof(GitHubPullRequest[]))]
[JsonSerializable(typeof(GitHubPullRequest))]
[JsonSerializable(typeof(GitHubIssue))]
[JsonSerializable(typeof(GitHubIssue[]))]
[JsonSerializable(typeof(GitHubIssueReferences))]
[JsonSerializable(typeof(PullRequestDetails))]
[JsonSerializable(typeof(GitHubTree))]
internal sealed partial class GitHubJsonContext : JsonSerializerContext;
