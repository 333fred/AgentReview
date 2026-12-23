using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace AgentReview.Core.Tests;

[TestClass]
public sealed class ReviewServiceTests
{
    private static readonly ConcurrentDictionary<string, long> s_ids = new(StringComparer.OrdinalIgnoreCase);
    private static long s_nextId;

    private static RepositoryRecord Repo(string slug)
    {
        var parts = slug.Split('/');
        var id = s_ids.GetOrAdd(slug, _ => Interlocked.Increment(ref s_nextId));
        return new($"{parts[0]}/{id.ToString(CultureInfo.InvariantCulture)}", parts[1], parts[2]);
    }

    private static ReviewService FixtureService(RunCommand run) => new(async (directory, tool, args, token) =>
    {
        if (tool == "gh" && args is ["api", "--hostname", var host, ..])
        {
            if (args is ["api", "--hostname", _, "graphql", "-f", _, "-f", var node, "--jq", var projection]
                && node.StartsWith("id=node-", StringComparison.Ordinal))
            {
                var nodeNumber = long.Parse(node["id=node-".Length..], CultureInfo.InvariantCulture);
                var slug = s_ids.Single(pair => pair.Value == nodeNumber).Key;
                var pr = projection == ".data.node.pullRequests.nodes";
                return await run(directory, tool, [pr ? "pr" : "issue", "list", "--repo", slug, "--state", "open",
                    "--limit", "100", "--json", pr
                        ? "number,title,author,isDraft,headRefName,isCrossRepository,headRepositoryOwner,headRefOid"
                        : "number,title,author,labels"], token);
            }
            if (args is ["api", "--hostname", _, "graphql", "-f", var query, "-f", var itemNode, "-F", var itemNumber, "--jq", var itemProjection]
                && itemNode.StartsWith("id=node-", StringComparison.Ordinal))
            {
                var nodeNumber = long.Parse(itemNode["id=node-".Length..], CultureInfo.InvariantCulture);
                var slug = s_ids.Single(pair => pair.Value == nodeNumber).Key;
                var pr = itemProjection.StartsWith(".data.node.pullRequest", StringComparison.Ordinal);
                var fields = query.Contains("{ body }", StringComparison.Ordinal) ? "body"
                    : query.Contains("{ headRefOid }", StringComparison.Ordinal) ? "headRefOid"
                    : query.Contains("baseRefOid", StringComparison.Ordinal)
                        ? "id,baseRefOid,headRefOid,baseRefName,headRefName,isCrossRepository,state,body,labels,comments,reviews,latestReviews,reviewDecision,statusCheckRollup,commits,closingIssuesReferences,createdAt,url"
                    : query.Contains("closingIssuesReferences", StringComparison.Ordinal) ? "closingIssuesReferences"
                    : query.Contains("stateReason", StringComparison.Ordinal)
                        ? "id,number,title,author,labels,state,stateReason,body,comments,createdAt,closedAt,assignees,milestone,reactionGroups"
                    : pr ? "number,title,author,isDraft,state,headRefName,isCrossRepository,headRepositoryOwner,headRefOid"
                    : "number,title,author,labels,state";
                return await run(directory, tool, [pr ? "pr" : "issue", "view", itemNumber["number=".Length..],
                    "--repo", slug, "--json", fields], token);
            }
            for (var index = 3; index < args.Count; index++)
            {
                var endpoint = args[index];
                RepositoryRecord? repo = null;
                if (endpoint.StartsWith("repos/", StringComparison.Ordinal) && endpoint.Count(c => c == '/') == 2)
                    repo = Repo($"{host}/{endpoint["repos/".Length..]}");
                else if (endpoint.StartsWith("repositories/", StringComparison.Ordinal))
                {
                    var parts = endpoint["repositories/".Length..].Split('/', 2);
                    var number = long.Parse(parts[0], CultureInfo.InvariantCulture);
                    repo = Repo(s_ids.Single(pair => pair.Value == number).Key);
                    if (parts.Length == 2)
                    {
                        if (args is ["api", "--hostname", _, "-H", "Accept: application/vnd.github.diff", _]
                            && parts[1].Split('/') is ["pulls", var diffNumber])
                            return await run(directory, tool, ["pr", "diff", diffNumber, "--repo", repo.Slug!, "--color", "never"], token);
                        var rewritten = args.ToArray();
                        rewritten[index] = $"repos/{repo.Owner}/{repo.Name}/{parts[1]}";
                        args = rewritten;
                        break;
                    }
                    if (index + 1 < args.Count && args[index + 1] == "--jq")
                        return $"node-{number}";
                }

                if (repo is not null)
                    return $"{{\"id\":{repo.Id[(host.Length + 1)..]},\"full_name\":{JsonSerializer.Serialize($"{repo.Owner}/{repo.Name}")}}}";
            }
        }

        return await run(directory, tool, args, token);
    });

    [TestMethod]
    public void PullRequestsLinkSessionsOnTheirHeadBranch()
    {
        static CopilotSession Session(string? branch, string? repository) =>
            new("id", "Session", "/repo", branch, DateTimeOffset.UnixEpoch, false) { BranchRepositoryId = repository };

        const string main = "github.com/1";
        const string forkId = "github.com/2";
        var local = new PullRequest(4, "Spans", "octocat", false) { Repository = main, HeadBranch = "spans" };
        Assert.IsTrue(local.IsWorkedOnBy(Session("spans", main)));
        Assert.IsFalse(local.IsWorkedOnBy(Session("spans", forkId)));
        Assert.IsFalse(local.IsWorkedOnBy(Session("Spans", main)));
        Assert.IsFalse((local with { HeadBranch = null }).IsWorkedOnBy(Session("spans", main)));

        var fork = local with { HeadOwner = "hubot", HeadRepository = forkId };
        Assert.IsTrue(fork.IsWorkedOnBy(Session("spans", forkId)));
        Assert.IsFalse(fork.IsWorkedOnBy(Session("spans", main)), "A fork's branch isn't the upstream branch.");
        Assert.IsFalse(fork.IsWorkedOnBy(Session("spans", null)));

        Assert.AreEqual("#4 · octocat · 2 sessions", (local with { SessionCount = 2 }).Summary);
    }

    [TestMethod]
    [DataRow("me/fork", """{"id":2,"parent":{"id":1},"source":{"id":1}}""", null, "github.com/2")]
    [DataRow("org/main", """{"id":1}""", null, "github.com/1")]
    [DataRow("org/upstream", """{"id":3}""", """{"id":1,"parent":{"id":3}}""", "github.com/3")]
    [DataRow("old/name", """{"id":9}""", """{"id":1}""", null)]
    [DataRow("old/name", "!gh: Server Error (HTTP 502)", null, null)]
    public async Task ASessionsRecordedNameCountsOnlyForItsCheckoutsRepositoryOrItsForks(
        string recorded, string answer, string? checkout, string? expected)
    {
        var service = new ReviewService((_, tool, args, _) => (tool, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", var endpoint]) when endpoint == $"repos/{recorded}" =>
                answer.StartsWith('!') ? throw new CommandException(answer[1..]) : Task.FromResult(answer),
            ("gh", ["api", "--hostname", "github.com", "repositories/1"]) when checkout is not null => Task.FromResult(checkout),
            _ => throw new AssertFailedException($"Unexpected {tool} {string.Join(' ', args)}"),
        });

        Assert.AreEqual(expected, await service.ResolveSessionRepositoryAsync("github.com/1", recorded, TestContext.CancellationToken),
            "A name now held by an unrelated repository, or one that can't be looked up, doesn't identify the session's repository.");
    }

    [TestMethod]
    [DataRow("origin\nupstream\n", "upstream", "git@github.com:org/main.git", "github.com/org/main")]
    [DataRow("origin\n", "origin", "https://github.com/me/fork.git", "github.com/me/fork")]
    [DataRow("origin\nupstream\n", "upstream", "ssh://git@ssh.github.com:443/org/main.git", "github.com/org/main")]
    [DataRow("origin\n", "origin", "ssh://git@github.example.com/core/main.git", "github.example.com/core/main")]
    public async Task ListAndDiffUseTheSameRemote(string remotes, string remote, string url, string repository)
    {
        var service = FixtureService((directory, program, args, _) =>
        {
            return (directory, program, args) switch
            {
                ("checkout/subfolder", "git", ["rev-parse", "--show-toplevel"]) => Task.FromResult("checkout\n"),
                ("checkout", "git", ["rev-parse", "--show-toplevel"]) => Task.FromResult("checkout\n"),
                ("checkout", "git", ["remote"]) => Task.FromResult(remotes),
                ("checkout", "git", ["remote", "get-url", var name]) when name == remote => Task.FromResult(url + "\n"),
                ("checkout", "gh", ["pr", "list", "--repo", var name, ..]) when name == repository =>
                    Task.FromResult("""[{"number":42,"title":"Fix a regression","author":{"login":"dev"},"isDraft":true}]"""),
                ("checkout", "gh", ["issue", "list", "--repo", var name, ..]) when name == repository =>
                    Task.FromResult("""[{"number":7,"title":"Crash","author":null,"labels":[{"name":"bug"},{"name":"P1"}]}]"""),
                ("checkout", "gh", ["pr", "diff", "42", "--repo", var name, "--color", "never"]) when name == repository =>
                    Task.FromResult("--- a/file\n+++ b/file\n@@ -1 +1 @@\n--- old text\n+++ new text\n"),
                _ => throw new AssertFailedException($"Unexpected command in {directory}: {program} {string.Join(' ', args)}"),
            };
        });

        var token = TestContext.CancellationToken;
        var workspace = await service.OpenAsync("checkout/subfolder", token);
        Assert.AreEqual(remote, workspace.Remote);
        Assert.AreEqual(Repo(repository).Id, workspace.Repository);
        var request = workspace.PullRequests.Single();
        Assert.AreEqual(new PullRequest(42, "Fix a regression", "dev", true) { Repository = Repo(repository).Id },
            request with { StateObservation = 0 });
        var issue = workspace.Issues.Single();
        Assert.AreEqual("#7 · [deleted] · bug, P1", issue.Summary);

        var diff = await service.LoadDiffAsync(workspace, request.Number, token);
        CollectionAssert.AreEqual(new DiffRow[]
        {
            new("--- a/file", DiffKind.Header),
            new("+++ b/file", DiffKind.Header),
            new("@@ -1 +1 @@", DiffKind.Header),
            new("--- old text", DiffKind.Removed),
            new("+++ new text", DiffKind.Added),
        }, diff.ToArray());
    }

    [TestMethod]
    public async Task RepositoryWithoutACheckoutIsReviewedEntirelyThroughGitHub()
    {
        var head = new string('b', 40);
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "list", "--repo", "github.com/org/docs", ..]) =>
                Task.FromResult("""[{"number":9,"title":"Typo","author":{"login":"dev"},"isDraft":false}]"""),
            ("gh", ["issue", "list", "--repo", "github.com/org/docs", ..]) => Task.FromResult("[]"),
            ("gh", ["pr", "diff", "9", ..]) => Task.FromResult("--- a/f\n+++ b/f\n@@ -1 +1 @@\n-a\n+b\n"),
            ("gh", ["pr", "view", "9", .., "--json", "headRefOid"]) => Task.FromResult($$"""{"headRefOid":"{{head}}"}"""),
            ("gh", ["api", .., var path]) when path.Contains("/contents/f?ref=" + head, StringComparison.Ordinal) =>
                Task.FromResult("b\n"),
            _ => throw new AssertFailedException($"Unexpected {program} {string.Join(' ', args)}"),
        });

        var token = TestContext.CancellationToken;
        var workspace = await service.OpenRemoteAsync(Repo("github.com/org/docs").Id, token);
        Assert.IsFalse(workspace.HasCheckout);
        Assert.AreEqual(Repo("github.com/org/docs").Id, workspace.PullRequests.Single().Repository);

        var details = new PullRequestDetails(new string('a', 40), head, "main", "fix", "OPEN", "", null, null, null, null,
            null, null);
        var diff = await service.LoadPullRequestDiffAsync(workspace, 9, details, token);
        Assert.IsNull(diff.Notice, "Without a checkout there is no local diff to fall back from.");
        Assert.AreEqual("b\n", await service.ReadPullRequestFileAsync(workspace, diff, "f", token));
    }

    [TestMethod]
    public async Task InvalidUpstreamDoesNotSilentlyShowTheFork()
    {
        var service = FixtureService((_, program, args, _) =>
            (program, args) switch
            {
                ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult("checkout"),
                ("git", ["remote"]) => Task.FromResult("origin\nupstream\n"),
                ("git", ["remote", "get-url", "upstream"]) => Task.FromResult("/local/bare/repo.git"),
                _ => throw new AssertFailedException("An invalid upstream must not trigger a fallback."),
            });

        var error = await Assert.ThrowsExactlyAsync<NoReviewRemoteException>(
            () => service.OpenAsync("checkout", TestContext.CancellationToken));
        StringAssert.Contains(error.Message, "'upstream'");
    }

    [TestMethod]
    public async Task RepositoryIdentityComesFromTheReviewRemote()
    {
        var root = Path.GetFullPath("checkout");
        var service = FixtureService((_, program, args, _) =>
            (program, args) switch
            {
                ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(root + "\n"),
                ("git", ["remote"]) => Task.FromResult("origin\nupstream\n"),
                ("git", ["remote", "get-url", "upstream"]) => Task.FromResult("git@ssh.github.com:dotnet/roslyn.git\n"),
                _ => throw new AssertFailedException($"Unexpected {program} {string.Join(' ', args)}"),
            });

        var repository = await service.IdentifyRepositoryAsync("checkout/src", TestContext.CancellationToken);

        Assert.AreEqual(("github.com", "dotnet", "roslyn", root),
            (repository.Host, repository.Owner, repository.Name, repository.LocalPath));
    }

    [TestMethod]
    [DataRow("github.com", "gh: Not Found (HTTP 404)", null, true)]
    [DataRow("github.example.com", "To get started with GitHub CLI, please run:  gh auth login", """{"hosts":{}}""", false)]
    [DataRow("github.example.com", "gh: Not Found (HTTP 404)", """{"hosts":{"github.example.com":[{"active":true}]}}""", true)]
    [DataRow("github.com", "gh: Server Error (HTTP 502)", null, false)]
    [DataRow("github.com", "HTTP 401: Bad credentials", null, false)]
    [DataRow("github.example.com", "HTTP 401: Bad credentials (gh auth refresh)", """{"hosts":{"github.example.com":[{"active":true,"login":"me"}]}}""", false)]
    [DataRow("github.example.com", "To get started with GitHub CLI, please run:  gh auth login", "", false)]
    [DataRow("gitlab.com", "gh: HTTP 410", """{"hosts":{}}""", true)]
    [DataRow("github.example.com", "error connecting to github.example.com", """{"hosts":{}}""", false)]
    [DataRow("github.example.com", "net/http: TLS handshake timeout", """{"hosts":{}}""", false)]
    [DataRow("github.example.com", "gh: HTTP 502", """{"hosts":{}}""", false)]
    [DataRow("github.example.com", "gh: API rate limit exceeded (HTTP 429)", """{"hosts":{}}""", false)]
    [DataRow("bitbucket.org", "gh: HTTP 404", """{"hosts":{}}""", true)]
    [DataRow("github.example.com", "gh: Validation Failed (HTTP 422)", """{"hosts":{}}""", false)]
    [DataRow("github.example.com", "gh: HTTP 400", """{"hosts":{}}""", false)]
    public async Task OnlyARemoteGitHubDoesNotHaveMakesALocalRepository(string host, string failure, string? status, bool local)
    {
        var service = new ReviewService((_, tool, args, _) => (tool, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult("checkout\n"),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult($"git@{host}:o/r.git\n"),
            ("gh", ["api", "--hostname", var lookup, "repos/o/r"]) when lookup == host => throw new CommandException(failure),
            ("gh", ["auth", "status", "--hostname", var lookup, "--json", "hosts"]) when lookup == host && status is not null =>
                status.Length > 0 ? Task.FromResult(status) : throw new CommandException("gh: couldn't read the configuration"),
            _ => throw new AssertFailedException($"Unexpected {tool} {string.Join(' ', args)}"),
        });

        var error = await Assert.ThrowsAsync<CommandException>(() =>
            service.IdentifyRepositoryAsync("checkout", TestContext.CancellationToken));

        Assert.AreEqual(local, error is NoReviewRemoteException, error.Message);
        if (failure.StartsWith("HTTP 401", StringComparison.Ordinal) || failure.Contains("gh auth login", StringComparison.Ordinal))
            Assert.AreEqual(host, Assert.IsInstanceOfType<GitHubAuthException>(error).Host,
                "A missing or expired login is reported as a sign-in failure for its host.");
    }

    [TestMethod]
    public async Task WorktreeCreationDoesNotFetchThroughARemoteWhoseNameWasReused()
    {
        using var directory = new TemporaryDirectory();
        var fetches = 0;
        var service = new ReviewService((_, tool, args, _) => (tool, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(directory.Root),
            ("git", ["remote"]) => Task.FromResult("origin"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://user:test-secret@github.com/org/old.git"),
            ("gh", ["api", "--hostname", "github.com", "repos/org/old"]) =>
                Task.FromResult("""{"id":92,"full_name":"org/old"}"""),
            ("git", ["fetch", ..]) => Task.FromResult((++fetches).ToString(CultureInfo.InvariantCulture)),
            ("git", ["worktree", "add", ..]) => Task.FromResult(""),
            _ => throw new AssertFailedException($"Unexpected command: {tool} {args[0]}"),
        });
        var workspace = new ReviewWorkspace(directory.Root, "origin", "github.com/91", [], [])
            { RepositoryName = "github.com/org/renamed" };
        var error = await Assert.ThrowsExactlyAsync<CheckoutIdentityException>(() =>
            service.CreateWorktreeAsync(workspace, Path.Combine(directory.Root, "pr-1"), 1, true, TestContext.CancellationToken));

        Assert.AreEqual(0, fetches);
        StringAssert.Contains(error.Message, "Set 'origin' to the GitHub repository github.com/org/renamed");
        Assert.DoesNotContain("test-secret", error.Message);
    }

    [TestMethod]
    [DataRow("gh: Not Found (HTTP 404)", true)]
    [DataRow("gh: Server Error (HTTP 502)", false)]
    [DataRow("To get started with GitHub CLI, please run:  gh auth login", true, "gitlab.com")]
    public async Task OnlyAMissingRepositoryMakesACheckoutUnusable(string failure, bool unusable, string remoteHost = "github.com")
    {
        using var directory = new TemporaryDirectory();
        var service = new ReviewService((_, tool, args, _) => (tool, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(directory.Root),
            ("git", ["remote"]) => Task.FromResult("origin"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult($"https://{remoteHost}/org/parser.git"),
            ("gh", ["api", "--hostname", var host, "repos/org/parser"]) when host == remoteHost => throw new CommandException(failure),
            _ => throw new AssertFailedException($"Unexpected command: {tool} {args[0]}"),
        });
        var workspace = new ReviewWorkspace(directory.Root, "origin", "github.com/91", [], [])
            { RepositoryName = "github.com/org/parser" };

        if (unusable)
        {
            var result = await service.UseCheckoutIfValidAsync(workspace, directory.Root, TestContext.CancellationToken);
            Assert.IsFalse(result.HasCheckout);
            StringAssert.Contains(result.CheckoutNotice, "Set 'origin' to the GitHub repository github.com/org/parser");
        }
        else
        {
            var error = await Assert.ThrowsExactlyAsync<CommandException>(() =>
                service.UseCheckoutIfValidAsync(workspace, directory.Root, TestContext.CancellationToken));
            Assert.AreEqual(failure, error.Message);
        }
    }

    [TestMethod]
    [DataRow("org/repo#12", "github.com/org/repo", 12, null)]
    [DataRow("  github.example.com/Org/repo.js#3 ", "github.example.com/Org/repo.js", 3, null)]
    [DataRow("https://github.com/org/repo/pull/12/files?w=1#r9", "github.com/org/repo", 12, WorkspaceItemKind.PullRequest)]
    [DataRow("http://GitHub.com/org/repo/issues/7#issuecomment-1", "github.com/org/repo", 7, WorkspaceItemKind.Issue)]
    [DataRow("github.com/org/repo/pull/5", "github.com/org/repo", 5, WorkspaceItemKind.PullRequest)]
    [DataRow("github.com/org/repo/pull/5#discussion_r1", "github.com/org/repo", 5, WorkspaceItemKind.PullRequest)]
    public void ReferencesParseFromUrlsAndShortForms(string text, string repository, int number, WorkspaceItemKind? kind)
    {
        Assert.IsTrue(ItemReference.LooksLikeReference(text));
        Assert.IsTrue(ItemReference.TryParse(text, out var reference, out var error), error);
        Assert.AreEqual(new ItemReference(repository, number, kind), reference);
    }

    [TestMethod]
    [DataRow("", "Paste a pull request")]
    [DataRow("org/repo", "isn't a reference")]
    [DataRow("#12", "needs a repository before the number")]
    [DataRow("org/repo#", "needs a pull request or issue number")]
    [DataRow("org/repo#0", "'0' isn't a pull request or issue number")]
    [DataRow("org/repo#-1", "'-1' isn't a pull request or issue number")]
    [DataRow("org/repo#12a", "'12a' isn't a pull request or issue number")]
    [DataRow("a/b/c/d#1", "isn't a repository")]
    [DataRow("org/re po#1", "isn't a valid GitHub repository name")]
    [DataRow("org/..#1", "isn't a valid GitHub repository name")]
    [DataRow("https://github.com/org/repo", "doesn't point at a pull request or issue")]
    [DataRow("https://github.com/org/repo/commit/abc", "doesn't point at a pull request or issue")]
    [DataRow("https://github.com:8443/org/repo/pull/1", "don't have a user name or port")]
    [DataRow("https://me@github.com/org/repo/pull/1", "don't have a user name or port")]
    [DataRow("https://github.com/org/repo/pull/x", "'x' isn't a pull request or issue number")]
    public void BadReferencesSayWhy(string text, string reason)
    {
        Assert.IsFalse(ItemReference.TryParse(text, out _, out var error));
        StringAssert.Contains(error, reason);
    }

    [TestMethod]
    [DataRow("parser")]
    [DataRow("#12")]
    [DataRow("src/Parser.cs")]
    [DataRow("fix org/repo#1")]
    public void SearchesAreNotReferences(string text) => Assert.IsFalse(ItemReference.LooksLikeReference(text));

    [TestMethod]
    public async Task ReferencesResolveThroughGitHubToTheirKindAndCurrentRepository()
    {
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", "repos/org/old" or "repos/org/new"]) =>
                Task.FromResult("""{"id":11,"full_name":"org/new"}"""),
            ("gh", ["api", "--hostname", "github.example.com", "repos/core/main"]) =>
                Task.FromResult("""{"id":11,"full_name":"core/main"}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/source"]) =>
                Task.FromResult("""{"id":12,"full_name":"org/source"}"""),
            ("gh", ["api", "--hostname", "github.com", "repositories/13"]) =>
                Task.FromResult("""{"id":13,"full_name":"org/destination"}"""),
            ("gh", ["api", "--hostname", "github.com", "repositories/11/issues/12"]) => Task.FromResult("""
                {"number":12,"title":"Fix parser","html_url":"https://github.com/org/new/pull/12","pull_request":{"url":"x"}}
                """),
            ("gh", ["api", "--hostname", "github.example.com", "repositories/11/issues/7"]) => Task.FromResult("""
                {"number":7,"title":"Crash","html_url":"https://github.example.com/core/main/issues/7","pull_request":null}
                """),
            ("gh", ["api", "--hostname", "github.com", "repositories/11/issues/99"]) =>
                Task.FromException<string>(new CommandException("gh: Not Found (HTTP 404)")),
            ("gh", ["api", "--hostname", "github.com", "repositories/12/issues/12"]) => Task.FromResult("""
                {"number":12,"title":"Moved","node_id":"transferred-issue","html_url":"https://github.com/org/destination/issues/12"}
                """),
            ("gh", ["api", "--hostname", "github.com", "graphql", "-f", _, "-f", "id=transferred-issue",
                "--jq", ".data.node.repository.fullDatabaseId"]) => Task.FromResult("13"),
            _ => throw new AssertFailedException($"Unexpected {program} {string.Join(' ', args)}"),
        });
        var token = TestContext.CancellationToken;

        Assert.AreEqual(new ResolvedItem(new("github.com/11", "org", "new"), 12, WorkspaceItemKind.PullRequest, "Fix parser"),
            await service.ResolveReferenceAsync(new("github.com/org/old", 12, null), token),
            "A renamed repository resolves to its current name.");
        Assert.AreEqual(new ResolvedItem(new("github.com/13", "org", "destination"), 12, WorkspaceItemKind.Issue, "Moved"),
            await service.ResolveReferenceAsync(new("github.com/org/source", 12, null), token),
            "A transferred issue resolves to where it is now.");
        Assert.AreEqual(new ResolvedItem(new("github.example.com/11", "core", "main"), 7, WorkspaceItemKind.Issue, "Crash"),
            await service.ResolveReferenceAsync(new("github.example.com/core/main", 7, WorkspaceItemKind.PullRequest), token),
            "GitHub's answer decides the kind, whatever the URL said.");
        var missing = await Assert.ThrowsExactlyAsync<CommandException>(
            () => service.ResolveReferenceAsync(new("github.com/org/new", 99, null), token));
        Assert.AreEqual("org/new#99 doesn't exist on github.com, or you don't have access to it.", missing.Message);
    }

    [TestMethod]
    public async Task IterationsComeFromCommitsAndNonadjacentSelectionsDiffEachRun()
    {
        string Sha(char c) => new(c, 40);
        var commands = new List<string>();
        var service = FixtureService((directory, program, args, _) =>
        {
            commands.Add(string.Join(' ', args));
            return (program, args) switch
            {
                ("gh", ["pr", "view", ..]) => Task.FromResult($$"""
                    {"baseRefOid":"{{Sha('0')}}","headRefOid":"{{Sha('c')}}","baseRefName":"main","headRefName":"f",
                     "state":"OPEN","body":"","commits":[
                       {"oid":"{{Sha('a')}}","messageHeadline":"First","authors":[{"login":"octo","name":"Octo"}]},
                       {"oid":"{{Sha('b')}}","messageHeadline":"Second","authors":[{"name":"No Login"}]},
                       {"oid":"{{Sha('c')}}","messageHeadline":"Third"}]}
                    """),
                ("git", ["diff", ..]) => throw new CommandException("missing objects"),
                ("gh", ["api", "--hostname", "github.com", "-H", "Accept: application/vnd.github.diff", var path])
                    when path.StartsWith("repos/org/main/compare/", StringComparison.Ordinal) =>
                    Task.FromResult("diff --git a/x b/x\n--- a/x\n+++ b/x\n@@ -1 +1 @@\n-old\n+new\n"),
                _ => throw new AssertFailedException($"Unexpected {program} {string.Join(' ', args)}"),
            };
        });
        var workspace = new ReviewWorkspace("checkout", "origin", Repo("github.com/org/main").Id, [], []);

        var details = await service.LoadPullRequestDetailsAsync(workspace, 7, TestContext.CancellationToken);
        var iterations = PullRequestIterations.FromDetails(details);
        Assert.AreEqual("1 First octo, 2 Second No Login, 3 Third ",
            string.Join(", ", iterations.Select(i => $"{i.Number} {i.Title} {i.Author}")));

        var ranges = PullRequestIterations.Ranges(iterations, [3, 1, 3], details.Base);
        CollectionAssert.AreEqual(new[] { new IterationRange(1, 1, Sha('0'), Sha('a')),
            new IterationRange(3, 3, Sha('b'), Sha('c')) }, ranges.ToArray());
        Assert.AreEqual("1–3", PullRequestIterations.Label(PullRequestIterations.Ranges(iterations, [1, 2, 3], "base")));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PullRequestIterations.Ranges(iterations, [4], "base"));

        var rows = await service.LoadIterationDiffAsync(workspace, null, ranges[1], TestContext.CancellationToken);
        Assert.AreEqual("+new", rows.Single(row => row.IsAdded).Text);
        StringAssert.EndsWith(commands[^2], $"{Sha('b')}...{Sha('c')} --");
        Assert.AreEqual($"api --hostname github.com -H Accept: application/vnd.github.diff repos/org/main/compare/{Sha('b')}...{Sha('c')}",
            commands[^1]);
    }

    [TestMethod]
    public async Task PullRequestDetailsReadEveryPageOfCommentsAndChecks()
    {
        string Sha(char c) => new(c, 40);
        var pages = new List<string>();
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", "repositories/7", "--jq", ".node_id"]) => Task.FromResult("R_7\n"),
            ("gh", ["api", "--hostname", "github.com", "graphql", "-f", _, "-f", "id=R_7", "-F", "number=42", "--jq", _]) =>
                Task.FromResult($$"""
                    {"id":"PR_42","baseRefOid":"{{Sha('0')}}","headRefOid":"{{Sha('c')}}","baseRefName":"main","headRefName":"f",
                     "state":"OPEN","body":"","labels":[],"latestReviews":[],"reviewDecision":null,"commits":[],
                     "comments":[{"body":"oldest","createdAt":"2024-01-01T00:00:00Z","isMinimized":false}],
                     "reviews":[],"closingIssuesReferences":[],
                     "statusCheckRollup":[{"name":"build","status":"COMPLETED","conclusion":"SUCCESS"}],
                     "pages_":{"comments":{"id":"PR_42","page":{"hasNextPage":true,"endCursor":"c1"} },
                       "reviews":{"id":"PR_42","page":{"hasNextPage":false,"endCursor":null} },
                       "statusCheckRollup":{"id":"SCR_1","page":{"hasNextPage":true,"endCursor":"k1"} },
                       "closingIssuesReferences":{"id":"PR_42","page":null} } }
                    """),
            ("gh", ["api", "--hostname", "github.com", "graphql", "-f", var query, "-f", var owner, "-f", var after, "--jq", _]) =>
                Page(query, owner, after),
            _ => throw new AssertFailedException($"Unexpected {program} {string.Join(' ', args)}"),
        });

        Task<string> Page(string query, string owner, string after)
        {
            pages.Add($"{owner} {after} {query.Contains("... on StatusCheckRollup { contexts(", StringComparison.Ordinal)}");
            return Task.FromResult((owner, after) switch
            {
                ("id=PR_42", "after=c1") => """
                    {"pageInfo":{"hasNextPage":false,"endCursor":"c2"},
                     "nodes":[{"body":"newest","createdAt":"2024-01-02T00:00:00Z","isMinimized":false}]}
                    """,
                ("id=SCR_1", "after=k1") => """
                    {"pageInfo":{"hasNextPage":true,"endCursor":"k2"},"nodes":[{"name":"test","status":"COMPLETED","conclusion":"FAILURE"}]}
                    """,
                ("id=SCR_1", "after=k2") => """{"pageInfo":{"hasNextPage":false},"nodes":[{"context":"cla","state":"SUCCESS"}]}""",
                _ => throw new AssertFailedException($"Unexpected page {owner} {after}"),
            });
        }
        var workspace = new ReviewWorkspace("checkout", "origin", "github.com/7", [], [], false);

        var details = await service.LoadPullRequestDetailsAsync(workspace, 42, TestContext.CancellationToken);

        Assert.AreEqual("oldest, newest", string.Join(", ", details.Comments!.Select(comment => comment.Body)));
        Assert.AreEqual("build SUCCESS, test FAILURE, cla SUCCESS",
            string.Join(", ", details.Checks!.Select(check => $"{check.Name ?? check.Context} {check.Conclusion ?? check.State}")));
        CollectionAssert.AreEqual(new[] { "id=PR_42 after=c1 False", "id=SCR_1 after=k1 True", "id=SCR_1 after=k2 True" }, pages);
    }

    [TestMethod]
    public async Task ReviewThreadsFollowPagesAndKeepFileLevelAndOutdatedAnchors()
    {
        var calls = new List<IReadOnlyList<string>>();
        var service = FixtureService((_, program, args, _) =>
        {
            calls.Add(args);
            var second = args.Contains("after=cursor1");
            return Task.FromResult(second
                ? """
                  {"data":{"repository":{"pullRequest":{"reviewThreads":{"pageInfo":{"hasNextPage":false,"endCursor":null},
                   "nodes":[{"id":"T2","path":"README.md","isResolved":true,"isOutdated":true,"subjectType":"LINE",
                     "diffSide":"LEFT","startLine":null,"line":null,"originalLine":4,"comments":{"nodes":[]}}]}}}}}
                  """
                : """
                  {"data":{"repository":{"pullRequest":{"reviewThreads":{"pageInfo":{"hasNextPage":true,"endCursor":"cursor1"},
                   "nodes":[{"id":"T1","path":"src/a.cs","isResolved":false,"isOutdated":false,"subjectType":"FILE",
                     "diffSide":"RIGHT","startLine":null,"line":null,"originalLine":null,"comments":{"nodes":[
                       {"databaseId":11,"author":null,"body":"Why?","createdAt":"2026-01-02T03:04:05Z"}]}}]}}}}}
                  """);
        });

        var threads = await service.LoadReviewThreadsAsync(new("checkout", "origin", Repo("github.com/org/main").Id, [], []), 9,
            TestContext.CancellationToken);

        Assert.HasCount(2, calls);
        CollectionAssert.Contains(calls[0].ToArray(), "number=9");
        Assert.AreEqual(("T1", true, "[deleted]", "Why?"),
            (threads[0].Id, threads[0].IsFileLevel, threads[0].Comments[0].Author, threads[0].Comments[0].Body));
        Assert.AreEqual(("T2", true, true, true, (int?)null, (int?)4),
            (threads[1].Id, threads[1].IsResolved, threads[1].IsOutdated, threads[1].IsLeftSide, threads[1].Line,
                threads[1].OriginalLine));
    }

    [TestMethod]
    public async Task ReviewThreadOutsideTheDiffFailsInsteadOfSucceedingSilently()
    {
        string? body = null;
        IReadOnlyList<string>? arguments = null;
        var service = FixtureService((_, _, args, _) =>
        {
            arguments = args;
            var file = args[args.ToList().FindIndex(arg => arg.StartsWith("body=@", StringComparison.Ordinal))]["body=@".Length..];
            body = File.ReadAllText(file);
            // GitHub's response when the line is outside every hunk: no thread, and no error.
            return Task.FromResult("""{"data":{"addPullRequestReviewThread":{"thread":null}}}""");
        });

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => service.AddReviewThreadAsync("checkout",
            "github.com/org/main", "PRR_1", new("src/a.cs", 20, 18), "Line \"20\"\n@mention", TestContext.CancellationToken));

        StringAssert.Contains(error.Message, "line 20");
        Assert.AreEqual("Line \"20\"\n@mention", body, "The body is passed verbatim through a file.");
        CollectionAssert.IsSubsetOf(new[] { "review=PRR_1", "path=src/a.cs", "line=20", "start=18" }, arguments!.ToArray());
        Assert.IsTrue(arguments!.Single(arg => arg.StartsWith("query=", StringComparison.Ordinal))
            .Contains("startSide: RIGHT", StringComparison.Ordinal));
        Assert.IsFalse(Directory.EnumerateFiles(Path.GetTempPath(), "agent-review-body-*").Any(path =>
            path.EndsWith(Path.GetFileName(arguments!.Single(arg => arg.StartsWith("body=@", StringComparison.Ordinal))), StringComparison.Ordinal)),
            "The body file is removed.");
    }

    [TestMethod]
    public async Task RepliesJoinThePendingReviewAndReactionsKeepViewerState()
    {
        var queries = new List<IReadOnlyList<string>>();
        var service = FixtureService((_, _, args, _) =>
        {
            queries.Add(args);
            var query = args.Single(arg => arg.StartsWith("query=", StringComparison.Ordinal));
            return Task.FromResult(query switch
            {
                _ when query.Contains("addPullRequestReviewThreadReply", StringComparison.Ordinal) =>
                    """{"data":{"addPullRequestReviewThreadReply":{"comment":{"id":"PRRC_9"}}}}""",
                _ when query.Contains("reviews(states: PENDING", StringComparison.Ordinal) =>
                    """{"data":{"repository":{"pullRequest":{"reviews":{"nodes":[{"id":"PRR_other","viewerDidAuthor":false,"comments":{"totalCount":4}},{"id":"PRR_mine","viewerDidAuthor":true,"comments":{"totalCount":2}}]}}}}}""",
                _ => """{"data":{"nodes":[{"id":"IC_1","reactionGroups":[{"content":"HEART","viewerHasReacted":true,"reactors":{"totalCount":3}}]},{}]}}""",
            });
        });
        var token = TestContext.CancellationToken;

        var repository = Repo("github.com/org/main").Id;
        Assert.AreEqual(new PendingReview("PRR_mine", 2), await service.LoadPendingReviewAsync("checkout", repository, 5, token));
        await service.ReplyAsync("checkout", repository, "PRRT_1", "PRR_mine", "Agreed.", token);
        await service.ReplyAsync("checkout", repository, "PRRT_1", null, "Agreed.", token);
        var reactions = await service.LoadReactionsAsync("checkout", repository, ["IC_1", "IC_1", "IC_2"], token);

        CollectionAssert.Contains(queries[1].ToArray(), "review=PRR_mine");
        Assert.IsFalse(queries[2].Any(arg => arg.StartsWith("review=", StringComparison.Ordinal)));
        CollectionAssert.AreEqual(new[] { "ids[]=IC_1", "ids[]=IC_2" }, queries[3].Where(arg => arg.StartsWith("ids[]=", StringComparison.Ordinal)).ToArray());
        Assert.AreEqual(new ReactionState("HEART", 3, true), reactions["IC_1"].Single());
        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            service.SetReactionAsync("checkout", repository, "IC_1", "BOGUS", true, token));
    }

    [TestMethod]
    public void LineCommentsStayWithinThreeLinesOfAChange()
    {
        bool[] changed = [false, false, false, false, false, true, false, false, false, false, false];
        Assert.IsFalse(ReviewService.IsInHunk(changed, 1));
        Assert.IsTrue(ReviewService.IsInHunk(changed, 2));
        Assert.IsTrue(ReviewService.IsInHunk(changed, 8));
        Assert.IsFalse(ReviewService.IsInHunk(changed, 9));
    }

    [TestMethod]
    public async Task EmptyDiffHasNoRows()
    {
        var service = FixtureService((_, _, _, _) => Task.FromResult(""));
        var rows = await service.LoadDiffAsync(new("checkout", "origin", Repo("github.com/org/main").Id, [], []),
            42, TestContext.CancellationToken);
        Assert.IsEmpty(rows);
    }

    [TestMethod]
    public async Task PatchesGitHubRefusesAsTooLargeComeFromComparingBaseAndHead()
    {
        var calls = new List<string>();
        var service = FixtureService((_, program, args, _) =>
        {
            calls.Add(string.Join(' ', args));
            return args switch
            {
                ["pr", "diff", ..] => throw new CommandException(
                    "could not find pull request diff: HTTP 406: Sorry, the diff exceeded the maximum number of files (300). "
                    + "Consider using 'List pull requests files' API or locally cloning the repository instead.\nPullRequest.diff too_large"),
                ["pr", "view", ..] => Task.FromResult($$"""{"baseRefOid":"{{new string('b', 40)}}","headRefOid":"{{new string('a', 40)}}"}"""),
                ["api", "--hostname", "github.com", "-H", "Accept: application/vnd.github.diff", var path]
                    when path == $"repos/org/main/compare/{new string('b', 40)}...{new string('a', 40)}" =>
                    Task.FromResult("diff --git a/x b/x\n--- a/x\n+++ b/x\n@@ -1 +1 @@\n-a\n+b\n"),
                _ => throw new AssertFailedException($"Unexpected {program} {string.Join(' ', args)}"),
            };
        });

        var rows = await service.LoadDiffAsync(new("checkout", "origin", Repo("github.com/org/main").Id, [], []), 42, TestContext.CancellationToken);
        CollectionAssert.AreEqual(new[] { DiffKind.Header, DiffKind.Header, DiffKind.Header, DiffKind.Header, DiffKind.Removed, DiffKind.Added },
            rows.Select(row => row.Kind).ToArray());
        Assert.HasCount(3, calls);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RemotePatchIsForTheHeadItIsLabelledWith(bool labelledHeadAvailable)
    {
        var target = new string('b', 40);
        var labelled = new string('a', 40);
        var pushed = new string('c', 40);
        var head = labelled;
        var service = FixtureService((_, program, args, _) => args switch
        {
            ["pr", "view", "42", "--repo", "github.com/org/main", "--json", "headRefOid"] =>
                Task.FromResult($$"""{"headRefOid":"{{head}}"}"""),
            ["pr", "view", "42", "--repo", "github.com/org/main", "--json", _] =>
                Task.FromResult($$"""{"baseRefOid":"{{target}}","headRefOid":"{{head}}"}"""),
            ["pr", "diff", "42", ..] => PushThenDiff(),
            ["api", "--hostname", "github.com", "-H", "Accept: application/vnd.github.diff", var path]
                when path == $"repos/org/main/compare/{target}...{labelled}" => labelledHeadAvailable
                    ? Task.FromResult("@@ -0,0 +1 @@\n+labelled\n")
                    : throw new CommandException("No commit found for SHA"),
            _ => throw new AssertFailedException($"Unexpected {program} {string.Join(' ', args)}"),
        });

        Task<string> PushThenDiff()
        {
            head = pushed;
            return Task.FromResult("@@ -0,0 +1 @@\n+pushed\n");
        }

        var workspace = new ReviewWorkspace("remote", "", Repo("github.com/org/main").Id, [], [], HasCheckout: false);
        var details = await service.LoadPullRequestDetailsAsync(workspace, 42, TestContext.CancellationToken);
        if (labelledHeadAvailable)
        {
            var diff = await service.LoadPullRequestDiffAsync(workspace, 42, details, TestContext.CancellationToken);
            Assert.AreEqual(labelled, diff.Head);
            Assert.AreEqual("+labelled", diff.Rows.Single(row => row.IsAdded).Text);
        }
        else
        {
            var error = await Assert.ThrowsExactlyAsync<CommandException>(
                () => service.LoadPullRequestDiffAsync(workspace, 42, details, TestContext.CancellationToken));
            StringAssert.Contains(error.Message, $"moved from {labelled[..12]} to {pushed[..12]}");
        }
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public async Task PullRequestDiffUsesOnlyAnExactCheckedOutHead(bool exactHead, bool hasMergeBase)
    {
        var head = new string('a', 40);
        var target = new string('b', 40);
        var mergeBase = new string('c', 40);
        const string worktree = "linked\ncheckout";
        var service = FixtureService((directory, program, args, _) =>
            (directory, program, args) switch
            {
                ("checkout", "gh", ["pr", "view", "42", "--repo", "github.com/org/main", "--json", var fields])
                    when fields.Split(',').Contains("headRefOid") =>
                    Task.FromResult($$"""{"baseRefOid":"{{target}}","headRefOid":"{{head}}"}"""),
                ("checkout", "git", ["worktree", "list", "--porcelain", "-z"]) =>
                    Task.FromResult($"worktree checkout\0HEAD {target}\0\0worktree {worktree}\0HEAD {(exactHead ? head : target)}\0detached\0\0"),
                ("checkout", "git", ["rev-parse", "-q", "--verify", "refs/agent-review/pull/42^{commit}"]) =>
                    throw new CommandException("No fetched pull request"),
                (worktree, "git", ["cat-file", "-e", var commit]) when exactHead && commit == target + "^{commit}" =>
                    Task.FromResult(""),
                (worktree, "git", ["merge-base", var a, var b]) when exactHead && a == target && b == head =>
                    hasMergeBase ? Task.FromResult(mergeBase + "\n") : throw new CommandException("Missing merge base"),
                (worktree, "git", ["diff", "--no-ext-diff", "--no-textconv", .., var a, var b, "--"])
                    when exactHead && hasMergeBase && a == mergeBase && b == head =>
                    Task.FromResult("@@ -0,0 +1 @@\n+local\n"),
                (worktree, "git", ["status", "--porcelain", "-z", "--untracked-files=all"]) when exactHead && hasMergeBase =>
                    Task.FromResult(""),
                ("checkout", "gh", ["pr", "diff", "42", ..]) when !exactHead || !hasMergeBase =>
                    Task.FromResult("@@ -0,0 +1 @@\n+remote\n"),
                _ => throw new AssertFailedException($"Unexpected command in {directory}: {program} {string.Join(' ', args)}"),
            });

        var workspace = new ReviewWorkspace("checkout", "origin", Repo("github.com/org/main").Id, [], []);
        var details = await service.LoadPullRequestDetailsAsync(workspace, 42, TestContext.CancellationToken);
        var result = await service.LoadPullRequestDiffAsync(workspace, 42, details, TestContext.CancellationToken);

        Assert.AreEqual(head, result.Head);
        Assert.AreEqual(exactHead ? worktree : null, result.Worktree);
        Assert.AreEqual(exactHead && hasMergeBase, result.IsLocalPatch);
        Assert.AreEqual(result.IsLocalPatch ? "+local" : "+remote", result.Rows.Single(row => row.IsAdded).Text);
        if (exactHead && !hasMergeBase)
        {
            StringAssert.Contains(result.Notice!, "Missing merge base");
        }
    }

    [TestMethod]
    public void TreeSitterMarkupPreservesUtf16OffsetsAcrossEscapesAndLines()
    {
        var spans = SyntaxHighlighting.ParseTreeSitterMarkup(
            "<div class=\"highlight\">\n<pre><code>&#x1F600;<span class=\"string\">&lt;&amp;\nx</span>"
            + "<span class=\"keyword\">if</span>\n</code></pre>\n</div>", "\U0001F600<&\nxif");
        CollectionAssert.AreEqual(new[] { new SyntaxSpan(2, 2, SyntaxKind.String) }, spans[0]);
        CollectionAssert.AreEqual(new[] { new SyntaxSpan(0, 1, SyntaxKind.String), new(1, 2, SyntaxKind.ControlKeyword) }, spans[1]);
        Assert.ThrowsExactly<InvalidDataException>(() => SyntaxHighlighting.ParseTreeSitterMarkup("<code>other</code>", "source"));
    }

    [TestMethod]
    public void TreeSitterCapturesTakeTheStylesNeovimGivesThem()
    {
        const string Source = "/// <b>x</b>\n#pragma warning disable\nif (this is dynamic) return null;\nobject o;";
        var spans = SyntaxHighlighting.ParseTreeSitterMarkup(
            "<code><span class='comment'>/// <span class='tag'>&lt;b&gt;</span>x<span class='tag'>&lt;/b&gt;</span></span>\n"
            + "<span class='keyword'>#</span><span class='keyword'>pragma</span> <span class='keyword'>warning</span> <span class='keyword'>disable</span>\n"
            + "<span class='keyword'>if</span> (<span class='keyword'>this</span> <span class='keyword'>is</span> <span class='type'>dynamic</span>) "
            + "<span class='keyword'>return</span> <span class='constant builtin'>null</span>;\n"
            + "<span class='type builtin'>object</span> <span class='property'>o</span>;</code>", Source);

        CollectionAssert.AreEqual(new[] { SyntaxKind.Comment, SyntaxKind.Comment, SyntaxKind.Comment, SyntaxKind.Comment },
            spans[0].Select(span => span.Kind).ToArray(), "Doc comment tags stay comments.");
        CollectionAssert.AreEqual(new[] { SyntaxKind.Keyword, SyntaxKind.Keyword, SyntaxKind.Number, SyntaxKind.Number },
            spans[1].Select(span => span.Kind).ToArray());
        CollectionAssert.AreEqual(new[] { SyntaxKind.ControlKeyword, SyntaxKind.Special, SyntaxKind.Keyword, SyntaxKind.Keyword,
            SyntaxKind.ControlKeyword, SyntaxKind.Special }, spans[2].Select(span => span.Kind).ToArray());
        CollectionAssert.AreEqual(new[] { SyntaxKind.Keyword, SyntaxKind.Variable }, spans[3].Select(span => span.Kind).ToArray());

        var usings = SyntaxHighlighting.ParseTreeSitterMarkup(
            "<code><span class='keyword'>using</span> <span class='variable'>System</span>.<span class='variable'>IO</span>;</code>",
            "using System.IO;");
        CollectionAssert.AreEqual(new[] { SyntaxKind.Keyword }, usings[0].Select(span => span.Kind).ToArray(), "Namespaces stay plain.");
    }

    [TestMethod]
    public async Task MSBuildFilesHighlightWithTheXmlGrammar()
    {
        const string Project = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup />\n</Project>\n";
        IReadOnlyDictionary<int, List<SyntaxSpan>> spans;
        try
        {
            spans = await SyntaxHighlighting.TreeSitterAsync("src/App/App.csproj", Project, CancellationToken.None);
        }
        catch (CommandException error)
        {
            Assert.Inconclusive($"No Tree-sitter XML grammar: {error.Message}");
            return;
        }

        Assert.IsTrue(spans.Count > 0);
    }

    [TestMethod]
    public void TreeSitterBefore027WritesATableRowPerLine()
    {
        // Tree-sitter 0.26's document: a non-XML head, and each line's markup with its line break in a row.
        var document = "\n<!doctype HTML>\n<head>\n  <title>Tree-sitter Highlighting</title>\n  <style>\n  </style>\n</head>\n<body>\n"
            + "<table>\n"
            + "<tr><td class=line-number>1</td><td class=line><span class='keyword'>if</span> <span class='string'>&quot;a&lt;b&quot;</span>\n</td></tr>\n"
            + "<tr><td class=line-number>2</td><td class=line><span class='comment'>// x</span>\n</td></tr>\n"
            + "</table>\n\n</body>\n";
        var spans = SyntaxHighlighting.ParseLegacyTreeSitterMarkup(document, "if \"a<b\"\n// x\n");
        CollectionAssert.AreEqual(new[] { new SyntaxSpan(0, 2, SyntaxKind.ControlKeyword), new(3, 5, SyntaxKind.String) }, spans[0]);
        CollectionAssert.AreEqual(new[] { new SyntaxSpan(0, 4, SyntaxKind.Comment) }, spans[1]);
        Assert.ThrowsExactly<InvalidDataException>(() => SyntaxHighlighting.ParseLegacyTreeSitterMarkup("<html></html>", "x"));
    }

    [TestMethod]
    public void RoslynTokenOffsetsResetOnTheNextLine()
    {
        var spans = AgentReview.Core.Language.SemanticTokens.Decode([1, 4, 5, 0, 0, 0, 6, 2, 1, 0, 2, 1, 3, 0, 0], ["class", "method"]);
        CollectionAssert.AreEqual(new[] { new SyntaxSpan(4, 5, SyntaxKind.Type), new(10, 2, SyntaxKind.Function) }, spans[1]);
        CollectionAssert.AreEqual(new[] { new SyntaxSpan(1, 3, SyntaxKind.Type) }, spans[3]);
    }

    [TestMethod]
    public async Task RepositoryFilesFallBackToTheGitHubTreeWithoutLocalObjects()
    {
        const string head = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("git", ["ls-tree", "-r", "--name-only", "-z", head]) => throw new CommandException("fatal: not a tree object"),
            ("gh", ["api", "--hostname", "github.com", $"repos/org/main/git/trees/{head}?recursive=1"]) => Task.FromResult(
                """{"tree":[{"path":"src","type":"tree"},{"path":"src/a.cs","type":"blob"},{"path":"lib","type":"commit"}],"truncated":true}"""),
            _ => throw new AssertFailedException($"Unexpected command: {program} {string.Join(' ', args)}"),
        });

        var (files, truncated) = await service.ListPullRequestFilesAsync(new("checkout", "origin", Repo("github.com/org/main").Id, [], []),
            new([], head, null, false, null), TestContext.CancellationToken);
        CollectionAssert.AreEqual(new[] { "src/a.cs" }, files.ToArray());
        Assert.IsTrue(truncated);
    }

    [TestMethod]
    public async Task WorktreeDiffsShowUncommittedAndUntrackedChangesButKeepTheHeadForComments()
    {
        var token = TestContext.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "cw-worktree-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            async Task<string> Git(params string[] args) => (await CommandRunner.RunAsync(root, "git",
                ["-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false",
                    "-c", "core.autocrlf=false", .. args], token)).Trim();
            async Task<string> Commit(string text)
            {
                await File.WriteAllTextAsync(Path.Combine(root, "a.txt"), text, token);
                await Git("add", "a.txt");
                await Git("commit", "-q", "-m", "change");
                return await Git("rev-parse", "HEAD");
            }

            await Git("init", "-q");
            var baseCommit = await Commit("one\ntwo\n");
            var head = await Commit("one\nTWO\n");
            var service = new ReviewService();
            var workspace = new ReviewWorkspace(root, "origin", Repo("github.com/org/main").Id, [], []);
            var details = new PullRequestDetails(baseCommit, head, "main", "f", "OPEN", "", null, null, null, null, null, null);

            var clean = await service.LoadPullRequestDiffAsync(workspace, 1, details, token);
            Assert.IsTrue(clean.IsWorkingTree);
            Assert.IsFalse(clean.HasLocalChanges);

            await File.WriteAllTextAsync(Path.Combine(root, "a.txt"), "one\nTWO\nthree\n", token);
            await File.WriteAllTextAsync(Path.Combine(root, "new.txt"), "hi\n", token);
            await File.WriteAllBytesAsync(Path.Combine(root, "blob.bin"), [1, 0, 2], token);
            var dirty = await service.LoadPullRequestDiffAsync(workspace, 1, details, token);
            Assert.IsTrue(dirty.HasLocalChanges);
            Assert.AreEqual(head, dirty.Head, "Comments still anchor to the pull request head.");
            CollectionAssert.AreEqual(new[] { "+TWO", "+three", "+hi" }, dirty.Rows.Where(row => row.IsAdded).Select(row => row.Text).ToArray());
            Assert.IsTrue(dirty.Rows.Any(row => row.Text == "Binary files /dev/null and b/blob.bin differ"));
            CollectionAssert.AreEqual(new[] { "+TWO" }, dirty.HeadRows!.Where(row => row.IsAdded).Select(row => row.Text).ToArray());
            Assert.AreEqual("one\nTWO\nthree\n", await ReviewService.ReadWorkingTreeFileAsync(root, "a.txt", token));

            var iterations = PullRequestIterations.WithWorkingTree(
                [new(1, baseCommit, "base", null, null), new(2, head, "head", null, null)]);
            var ranges = PullRequestIterations.Ranges(iterations, [3], baseCommit);
            Assert.AreEqual("uncommitted", PullRequestIterations.Label(ranges));
            var uncommitted = await service.LoadIterationDiffAsync(workspace, root, ranges.Single(), token);
            CollectionAssert.AreEqual(new[] { "+three", "+hi" }, uncommitted.Where(row => row.IsAdded).Select(row => row.Text).ToArray());
            Assert.AreEqual("2–uncommitted", PullRequestIterations.Label(PullRequestIterations.Ranges(iterations, [2, 3], baseCommit)));
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task CheckoutsBehindUpdateAndCheckoutsAheadStayLocalWithTheirCommits()
    {
        var token = TestContext.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "cw-checkout-" + Guid.NewGuid().ToString("N"));
        var origin = Path.Combine(root, "origin");
        var local = Path.Combine(root, "local");
        var worktree = Path.Combine(root, "pr-1");
        Directory.CreateDirectory(origin);
        try
        {
            async Task<string> Git(string directory, params string[] args) => (await CommandRunner.RunAsync(directory, "git",
                ["-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false",
                    "-c", "core.autocrlf=false", .. args], token)).Trim();
            async Task<string> Commit(string directory, string file, string text)
            {
                await File.WriteAllTextAsync(Path.Combine(directory, file), text, token);
                await Git(directory, "add", file);
                await Git(directory, "commit", "-q", "-m", file);
                return await Git(directory, "rev-parse", "HEAD");
            }

            await Git(origin, "init", "-q", "-b", "main");
            var start = await Commit(origin, "a.txt", "one\n");
            await Git(origin, "checkout", "-q", "-b", "feature");
            var first = await Commit(origin, "a.txt", "one\ntwo\n");
            await Git(root, "clone", "-q", "-c", "core.autocrlf=false", "-b", "main", origin, local);
            await Git(local, "worktree", "add", "-q", "--detach", worktree, first);
            await Git(local, "config", "--local", $"url.{Path.Combine(root, "wrong-repository")}.insteadOf", origin);

            // The pull request moved on and its base branch did too, neither of which this clone has fetched.
            var head = await Commit(origin, "a.txt", "one\ntwo\nthree\n");
            await Git(origin, "update-ref", "refs/pull/1/head", head);
            await Git(origin, "checkout", "-q", "main");
            var baseTip = await Commit(origin, "b.txt", "base\n");

            var service = FixtureService((directory, program, args, cancellationToken) => program == "gh"
                ? Task.FromResult(args is ["pr", "view", .., "headRefOid"] ? $$"""{"headRefOid":"{{head}}"}""" : "@@ -0,0 +1 @@\n+remote\n")
                : args is ["remote", "get-url", "origin"] ? Task.FromResult("https://github.com/org/main.git")
                : args is ["fetch", "--quiet", "--no-tags", "--", "https://github.com/org/main.git", var refspec]
                    ? CommandRunner.RunAsync(directory, program, ["fetch", "--quiet", "--no-tags", "--", origin, refspec], cancellationToken)
                : CommandRunner.RunAsync(directory, program, args, cancellationToken));
            var workspace = new ReviewWorkspace(local, "origin", Repo("github.com/org/main").Id, [], []);
            var details = new PullRequestDetails(baseTip, head, "main", "feature", "OPEN", "", null, null, null, null, null, null);

            var behind = await service.LoadPullRequestDiffAsync(workspace, 1, details, token, remembered: worktree);
            Assert.AreEqual(CheckoutState.Behind, behind.Checkout!.State);
            Assert.AreEqual(first, behind.LocalHead);
            Assert.IsFalse(behind.IsLocalPatch);
            Assert.IsNull(behind.Worktree, "A checkout that's behind isn't the reviewed side, so nothing edits it.");
            StringAssert.Contains(behind.Notice!, "behind");

            await Git(worktree, "checkout", "-q", "-b", "other");
            Assert.AreEqual(CheckoutState.Elsewhere, (await service.LoadPullRequestDiffAsync(workspace with { Directory = worktree }, 1,
                details, token, chosenCheckout: true)).Checkout?.State,
                "Updating an assigned checkout on another branch would fast-forward that branch to the pull request.");
            await Git(worktree, "checkout", "-q", "--detach");
            await Git(worktree, "branch", "-q", "-D", "other");

            var fork = details with { HeadBranch = "main", IsCrossRepository = true };
            Assert.IsNull((await service.LoadPullRequestDiffAsync(workspace, 1, fork, token)).Checkout,
                "A fork's branch named main isn't the user's main.");
            Assert.AreEqual(CheckoutState.Behind,
                (await service.LoadPullRequestDiffAsync(workspace, 1, fork with { IsCrossRepository = false }, token)).Checkout?.State);

            await Assert.ThrowsExactlyAsync<CommandException>(() => service.UpdatePullRequestCheckoutAsync(workspace, 1, details,
                behind.Checkout with { LocalHead = start }, token), "A checkout that moved since it loaded isn't updated.");
            Assert.AreEqual(first, await Git(worktree, "rev-parse", "HEAD"));
            await service.UpdatePullRequestCheckoutAsync(workspace, 1, details, behind.Checkout, token);
            var atHead = await service.LoadPullRequestDiffAsync(workspace, 1, details, token, remembered: worktree);
            Assert.AreEqual(CheckoutState.AtHead, atHead.Checkout!.State);
            Assert.IsTrue(atHead.IsLocalPatch, atHead.Notice);
            Assert.AreEqual(worktree, atHead.Worktree);
            CollectionAssert.AreEqual(new[] { "+two", "+three" }, atHead.Rows.Where(row => row.IsAdded).Select(row => row.Text).ToArray(),
                "The base was fetched, so the diff starts at the merge base rather than the base tip.");

            var mine = await Commit(worktree, "c.txt", "mine\n");
            var ahead = await service.LoadPullRequestDiffAsync(workspace, 1, details, token, remembered: worktree);
            Assert.AreEqual(CheckoutState.Ahead, ahead.Checkout!.State);
            Assert.AreEqual(mine, ahead.LocalHead);
            Assert.AreEqual(head, ahead.Head, "Comments still anchor to the pull request head.");
            Assert.IsTrue(ahead.HasLocalChanges);
            CollectionAssert.AreEqual(new[] { "+two", "+three", "+mine" }, ahead.Rows.Where(row => row.IsAdded).Select(row => row.Text).ToArray());
            CollectionAssert.AreEqual(new[] { "+two", "+three" }, ahead.HeadRows!.Where(row => row.IsAdded).Select(row => row.Text).ToArray());
            Assert.IsTrue(await service.IsCheckedOutAsync(worktree, ahead.LocalHead!, token));

            await Git(worktree, "checkout", "-q", "-b", "issue-7");
            var assigned = await service.LoadPullRequestDiffAsync(workspace with { Directory = worktree }, 1, details, token,
                chosenCheckout: true);
            Assert.AreEqual(CheckoutState.Ahead, assigned.Checkout?.State,
                "An assigned checkout on another branch is compared with the head even though nothing remembers it.");
            Assert.AreEqual("+mine", assigned.Rows.Where(row => row.IsAdded).Select(row => row.Text).Last());

            await Git(worktree, "checkout", "-q", "--detach", baseTip);
            var elsewhere = await service.LoadPullRequestDiffAsync(workspace, 1, details, token, remembered: worktree);
            Assert.AreEqual(CheckoutState.Elsewhere, elsewhere.Checkout!.State);
            Assert.AreEqual("+remote", elsewhere.Rows.Single(row => row.IsAdded).Text);
            await Assert.ThrowsExactlyAsync<CommandException>(() =>
                service.UpdatePullRequestCheckoutAsync(workspace, 1, details, elsewhere.Checkout, token));
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task AFailedRemoteCheckDuringAFetchIsReportedRatherThanCalledElsewhere()
    {
        var token = TestContext.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "cw-lookup-" + Guid.NewGuid().ToString("N"));
        var origin = Path.Combine(root, "origin");
        var local = Path.Combine(root, "local");
        var worktree = Path.Combine(root, "pr-1");
        Directory.CreateDirectory(origin);
        try
        {
            async Task<string> Git(string directory, params string[] args) => (await CommandRunner.RunAsync(directory, "git",
                ["-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false",
                    "-c", "core.autocrlf=false", .. args], token)).Trim();
            async Task<string> Commit(string text)
            {
                await File.WriteAllTextAsync(Path.Combine(origin, "a.txt"), text, token);
                await Git(origin, "add", "a.txt");
                await Git(origin, "commit", "-q", "-m", text);
                return await Git(origin, "rev-parse", "HEAD");
            }

            await Git(origin, "init", "-q", "-b", "main");
            var start = await Commit("one\n");
            await Git(root, "clone", "-q", "-c", "core.autocrlf=false", origin, local);
            await Git(local, "worktree", "add", "-q", "--detach", worktree, start);
            var head = await Commit("two\n");

            var service = new ReviewService((directory, program, args, cancellationToken) => (program, args) switch
            {
                ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/main.git\n"),
                ("gh", ["api", "--hostname", "github.com", "repos/org/main"]) =>
                    throw new CommandException("gh: Server Error (HTTP 502)"),
                ("gh", ["api", "--hostname", "github.com", "-H", "Accept: application/vnd.github.diff", "repositories/5/pulls/1"]) =>
                    Task.FromResult("diff --git a/a.txt b/a.txt\n--- a/a.txt\n+++ b/a.txt\n@@ -1 +1 @@\n-one\n+two\n"),
                ("gh", ["api", "--hostname", "github.com", "repositories/5", "--jq", ".node_id"]) => Task.FromResult("R_5\n"),
                ("gh", ["api", "--hostname", "github.com", "graphql", ..]) => Task.FromResult($$"""{"headRefOid":"{{head}}"}"""),
                ("gh", _) => throw new AssertFailedException($"Unexpected gh {string.Join(' ', args)}"),
                _ => CommandRunner.RunAsync(directory, program, args, cancellationToken),
            });
            var workspace = new ReviewWorkspace(local, "origin", "github.com/5", [], []);
            var details = new PullRequestDetails(start, head, "main", "feature", "OPEN", "", null, null, null, null, null, null);

            var diff = await service.LoadPullRequestDiffAsync(workspace, 1, details, token, remembered: worktree);

            Assert.AreNotEqual(CheckoutState.Elsewhere, diff.Checkout?.State,
                "Not being able to check the remote doesn't show the checkout holds something else.");
            StringAssert.Contains(diff.Notice, "gh: Server Error (HTTP 502)");
            Assert.AreEqual("+two", diff.Rows.Single(row => row.IsAdded).Text);
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(root, recursive: true);
        }
    }

    public TestContext TestContext { get; set; } = null!;
}
