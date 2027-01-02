using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace AgentReview.Core.Tests;

[TestClass]
public sealed class ReviewServiceTests
{
    [TestMethod]
    public void PullRequestsLinkSessionsOnTheirHeadBranch()
    {
        static CopilotSession Session(string? branch, string? repository) =>
            new("id", "Session", "/repo", branch, DateTimeOffset.UnixEpoch, false) { Repository = repository };

        var local = new PullRequest(4, "Spans", "octocat", false) { Repository = "github.com/example/parser", HeadBranch = "spans" };
        Assert.IsTrue(local.IsWorkedOnBy(Session("spans", "Example/Parser")));
        Assert.IsTrue(local.IsWorkedOnBy(Session("spans", null)), "Sessions without a recorded repository match by branch.");
        Assert.IsFalse(local.IsWorkedOnBy(Session("spans", "example/other")));
        Assert.IsFalse(local.IsWorkedOnBy(Session("Spans", "example/parser")));
        Assert.IsFalse((local with { HeadBranch = null }).IsWorkedOnBy(Session("spans", "example/parser")));

        var fork = local with { HeadOwner = "hubot" };
        Assert.IsTrue(fork.IsWorkedOnBy(Session("spans", "hubot/parser")));
        Assert.IsFalse(fork.IsWorkedOnBy(Session("spans", "example/parser")), "A fork's branch isn't the upstream branch.");
        Assert.IsFalse(fork.IsWorkedOnBy(Session("spans", null)));

        Assert.AreEqual("#4 · octocat · 2 sessions", (local with { SessionCount = 2 }).Summary);
    }

    [TestMethod]
    public async Task CommandFailuresKeepTheirExitCodeAndDiagnostics()
    {
        using var directory = new TemporaryDirectory();

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() =>
            CommandRunner.RunAsync(directory.Root, "git", ["rev-parse", "HEAD"], TestContext.CancellationToken));

        Assert.AreEqual(128, error.ExitCode);
        StringAssert.Contains(error.Diagnostics!, "not a git repository");
    }

    [TestMethod]
    public async Task MissingObjectProbeUsesTheQuietExitOneOutcome()
    {
        using var directory = new TemporaryDirectory();
        await CommandRunner.RunAsync(directory.Root, "git", ["init", "-q"], TestContext.CancellationToken);

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => CommandRunner.RunAsync(
            directory.Root, "git", ["cat-file", "-e", new string('0', 40)], TestContext.CancellationToken));

        Assert.AreEqual(1, error.ExitCode);
        Assert.IsTrue(string.IsNullOrWhiteSpace(error.Diagnostics));
    }

    [TestMethod]
    [DataRow("origin\nupstream\n", "upstream", "git@github.com:org/main.git", "github.com/org/main")]
    [DataRow("origin\n", "origin", "https://github.com/me/fork.git", "github.com/me/fork")]
    [DataRow("origin\nupstream\n", "upstream", "ssh://git@ssh.github.com:443/org/main.git", "github.com/org/main")]
    [DataRow("origin\n", "origin", "ssh://git@github.com/core/main.git", "github.com/core/main")]
    public async Task ListAndDiffUseTheSameRemote(string remotes, string remote, string url, string repository)
    {
        var service = new ReviewService((directory, program, args, _) =>
        {
            return (directory, program, args) switch
            {
                ("checkout/subfolder", "git", ["rev-parse", "--show-toplevel"]) => Task.FromResult("checkout\n"),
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
        Assert.AreEqual(repository, workspace.Repository);
        var request = workspace.PullRequests.Single();
        Assert.AreEqual(new PullRequest(42, "Fix a regression", "dev", true) { Repository = repository },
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
        var service = new ReviewService((_, program, args, _) => (program, args) switch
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
        var workspace = await service.OpenRemoteAsync("github.com/org/docs", token);
        Assert.IsFalse(workspace.HasCheckout);
        Assert.AreEqual("github.com/org/docs", workspace.PullRequests.Single().Repository);

        var details = new PullRequestDetails(new string('a', 40), head, "main", "fix", "OPEN", "", null, null, null, null,
            null, null);
        var diff = await service.LoadPullRequestDiffAsync(workspace, 9, details, token);
        Assert.IsNull(diff.Notice, "Without a checkout there is no local diff to fall back from.");
        Assert.AreEqual("b\n", await service.ReadPullRequestFileAsync(workspace, diff, "f", token));
    }

    [TestMethod]
    public async Task InvalidUpstreamDoesNotSilentlyShowTheFork()
    {
        var service = new ReviewService((_, program, args, _) =>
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
        var service = new ReviewService((_, program, args, _) =>
            (program, args) switch
            {
                ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(root + "\n"),
                ("git", ["remote"]) => Task.FromResult("origin\nupstream\n"),
                ("git", ["remote", "get-url", "upstream"]) => Task.FromResult("git@ssh.github.com:dotnet/roslyn.git\n"),
                ("gh", ["api", "--hostname", "github.com", "repos/dotnet/roslyn"]) =>
                    Task.FromResult("""{"id":101,"full_name":"dotnet/roslyn"}"""),
                _ => throw new AssertFailedException($"Unexpected {program} {string.Join(' ', args)}"),
            });

        var repository = await service.IdentifyRepositoryAsync("checkout/src", TestContext.CancellationToken);

        Assert.AreEqual(("github.com/dotnet/roslyn", root), (repository.Slug, repository.LocalPath));
        Assert.AreEqual(101, repository.GitHubId);
    }

    [TestMethod]
    public async Task MismatchedCheckoutNeverFetchesOrListsThroughItsRemote()
    {
        var commands = new List<string>();
        var checkout = Path.GetFullPath("checkout");
        var service = new ReviewService((_, program, args, _) =>
        {
            commands.Add($"{program} {string.Join(' ', args)}");
            return (program, args) switch
            {
                ("gh", ["api", "--hostname", "github.com", "repositories/101"]) =>
                    Task.FromResult("""{"id":101,"full_name":"org/renamed"}"""),
                ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(checkout),
                ("git", ["remote"]) => Task.FromResult("origin"),
                ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/parser.git"),
                ("gh", ["api", "--hostname", "github.com", "repos/org/parser"]) =>
                    Task.FromResult("""{"id":202,"full_name":"org/parser"}"""),
                _ => throw new AssertFailedException($"Unexpected command: {program} {string.Join(' ', args)}"),
            };
        });
        var repository = new RepositoryRecord(Guid.NewGuid(), "org", "parser", checkout, GitHubId: 101);

        var error = await Assert.ThrowsExactlyAsync<CommandException>(
            () => service.OpenRepositoryAsync(repository, checkout, TestContext.CancellationToken));
        StringAssert.Contains(error.Message, "choose another checkout");
        StringAssert.Contains(error.Message, "org/renamed");
        Assert.IsFalse(commands.Any(command => command.StartsWith("git fetch ", StringComparison.Ordinal)));
        Assert.IsFalse(commands.Any(command => command.StartsWith("gh pr ", StringComparison.Ordinal)
            || command.StartsWith("gh issue ", StringComparison.Ordinal)));

        var source = new ReviewWorkspace(checkout, "origin", "github.com/org/renamed", [], [])
            { RepositoryIdentity = "github.com/101", IsLive = true };
        var destination = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        await Assert.ThrowsExactlyAsync<CommandException>(
            () => service.CreateWorktreeAsync(source, destination, 42, true, TestContext.CancellationToken));
        Assert.IsFalse(commands.Any(command => command.StartsWith("git fetch ", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task FailedIdentityRefreshDoesNotUseTheStoredName()
    {
        var commands = new List<string>();
        var service = new ReviewService((_, program, args, _) =>
        {
            commands.Add($"{program} {string.Join(' ', args)}");
            return Task.FromException<string>(new CommandException("repository lookup failed"));
        });
        var repository = new RepositoryRecord(Guid.NewGuid(), "org", "old-name", GitHubId: 101);

        var error = await Assert.ThrowsExactlyAsync<CommandException>(
            () => service.OpenRepositoryAsync(repository, null, TestContext.CancellationToken));
        StringAssert.Contains(error.Message, "repository lookup failed");
        CollectionAssert.AreEqual(new[] { "gh api --hostname github.com repositories/101" }, commands);
    }

    [TestMethod]
    [DataRow("org/repo#12", "github.com/org/repo", 12, null)]
    [DataRow("  GitHub.com/Org/repo.js#3 ", "github.com/Org/repo.js", 3, null)]
    [DataRow("https://github.com/org/repo/pull/12?token=s3cr3t#t=s3cr3t", "github.com/org/repo", 12, WorkspaceItemKind.PullRequest)]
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
    [DataRow("org/repo#0", "isn't a pull request or issue number")]
    [DataRow("org/repo#-1", "isn't a pull request or issue number")]
    [DataRow("org/repo#12a", "isn't a pull request or issue number")]
    [DataRow("a/b/c/d#1", "isn't a repository")]
    [DataRow("org/re po#1", "isn't a valid GitHub repository name")]
    [DataRow("org/..#1", "isn't a valid GitHub repository name")]
    [DataRow("https://github.com/org/repo", "doesn't point at a pull request or issue")]
    [DataRow("https://github.com/org/repo/commit/abc", "doesn't point at a pull request or issue")]
    [DataRow("https://github.com:8443/org/repo/pull/1", "don't have a user name or port")]
    [DataRow("https://me@github.com/org/repo/pull/1", "don't have a user name or port")]
    [DataRow("https://github.com/org/repo/pull/x", "isn't a pull request or issue number")]
    [DataRow("https://github.example.com/org/repo/pull/1", "AgentReview works with GitHub.com only")]
    [DataRow("https://api.github.com/org/repo/pull/1", "AgentReview works with GitHub.com only")]
    [DataRow("https://gïthub.com/org/repo/pull/1", "AgentReview works with GitHub.com only")]
    [DataRow("github.example.com/org/repo/pull/1", "AgentReview works with GitHub.com only")]
    [DataRow("ghe.example.com/org/repo#1", "AgentReview works with GitHub.com only")]
    [DataRow("github.com.evil.example/org/repo#1", "AgentReview works with GitHub.com only")]
    [DataRow("evilgithub.com/org/repo#1", "AgentReview works with GitHub.com only")]
    [DataRow("https://github.com@evil.example/org/repo/pull/1", "AgentReview works with GitHub.com only")]
    [DataRow("https://github.com./org/repo/pull/1", "AgentReview works with GitHub.com only")]
    [DataRow("https://www.github.com/org/repo/pull/1", "AgentReview works with GitHub.com only")]
    [DataRow("https://x:s3cr3t@github.example.com/org/repo/pull/1?token=s3cr3t#s3cr3t", "AgentReview works with GitHub.com only")]
    [DataRow("https://x:s3cr3t@github.com/org/repo/pull/1", "don't have a user name or port")]
    [DataRow("https://github.com/s3cr3t/repo/commit/1?token=s3cr3t", "doesn't point at a pull request or issue")]
    [DataRow("org/re po#s3cr3t", "isn't a valid GitHub repository name")]
    [DataRow("org/repo#s3cr3t", "isn't a pull request or issue number")]
    public void BadReferencesSayWhyWithoutRepeatingThem(string text, string reason)
    {
        Assert.IsFalse(ItemReference.TryParse(text, out _, out var error));
        StringAssert.Contains(error, reason);
        Assert.DoesNotContain("s3cr3t", error);
        Assert.DoesNotContain("example", error);
    }

    [TestMethod]
    [DataRow("https://github.com/org/main.git", "github.com/org/main")]
    [DataRow("https://GitHub.COM/org/main", "github.com/org/main")]
    [DataRow("https://x:s3cr3t@github.com/org/main.git", "github.com/org/main")]
    [DataRow("git@github.com:org/main.git", "github.com/org/main")]
    [DataRow("ssh://git@github.com/org/main.git", "github.com/org/main")]
    [DataRow("ssh://git@ssh.github.com:443/org/main.git", "github.com/org/main")]
    [DataRow("git@ssh.github.com:org/main.git", "github.com/org/main")]
    [DataRow("git@GitHub.COM:org/main.git", "github.com/org/main")]
    [DataRow("ssh://git@github.com:22/org/main.git", "github.com/org/main")]
    public void GitHubDotComRemotesAreRead(string url, string repository) =>
        Assert.AreEqual(repository, GitHubRepository.ParseRemote("origin", url));

    [TestMethod]
    [DataRow("https://github.example.com/org/main.git", true)]
    [DataRow("git@ghe.example.com:org/main.git", true)]
    [DataRow("ssh://git@gïthub.com/org/main.git", true)]
    [DataRow("https://ssh.github.com/org/main.git", true)]
    [DataRow("https://api.github.com/org/main.git", true)]
    [DataRow("https://x:s3cr3t@ghe.example.com/org/main.git", true)]
    [DataRow("https://github.com.evil.example/org/main.git", true)]
    [DataRow("git@github.com.evil.example:org/main.git", true)]
    [DataRow("ssh://git@github.com.evil.example/org/main.git", true)]
    [DataRow("https://x:s3cr3t@github.com.evil.example/org/main.git", true)]
    [DataRow("https://evilgithub.com/org/main.git", true)]
    [DataRow("https://github.com@evil.example/org/main.git", true)]
    [DataRow("ssh://github.com@evil.example/org/main.git", true)]
    [DataRow("github.com@evil.example:org/main.git", true)]
    [DataRow("git@ssh.github.com.evil.example:org/main.git", true)]
    [DataRow("https://github.com./org/main.git", true)]
    [DataRow("git@github.com.:org/main.git", true)]
    [DataRow("ssh://git@github.com./org/main.git", true)]
    [DataRow("https://x:s3cr3t@github.com:8443/org/main.git", false)]
    [DataRow("https://github.com/org/main.git?token=s3cr3t", false)]
    [DataRow("https://github.com/org/main.git#s3cr3t", false)]
    [DataRow("/local/s3cr3t/repo.git", false)]
    public void RemotesOffGitHubDotComAreRejectedWithoutRepeatingThem(string url, bool otherHost)
    {
        var error = Assert.ThrowsExactly<NoReviewRemoteException>(() => GitHubRepository.ParseRemote("upstream", url));
        StringAssert.Contains(error.Message, "'upstream'");
        StringAssert.Contains(error.Message, otherHost ? "isn't on GitHub.com" : "doesn't identify a GitHub repository");
        Assert.DoesNotContain("s3cr3t", error.Message);
        Assert.DoesNotContain("example", error.Message);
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
            ("gh", ["api", "--hostname", "github.com", "repos/org/old/issues/12"]) => Task.FromResult("""
                {"number":12,"title":"Fix parser","html_url":"https://github.com/org/new/pull/12","pull_request":{"url":"x"}}
                """),
            ("gh", ["api", "--hostname", "github.com", "repos/core/main/issues/7"]) => Task.FromResult("""
                {"number":7,"title":"Crash","html_url":"https://github.com/core/main/issues/7","pull_request":null}
                """),
            ("gh", ["api", "--hostname", "github.com", "repos/org/new/issues/99"]) =>
                Task.FromException<string>(new CommandException("gh: Not Found (HTTP 404)")),
            ("gh", ["api", "--hostname", "github.com", "repos/org/source/issues/12"]) => Task.FromResult("""
                {"number":34,"title":"Moved","html_url":"https://github.com/org/destination/issues/34"}
                """),
            _ => throw new AssertFailedException($"Unexpected {program} {string.Join(' ', args)}"),
        });
        var token = TestContext.CancellationToken;

        Assert.AreEqual(new ResolvedItem("github.com/org/new", 12, WorkspaceItemKind.PullRequest, "Fix parser"),
            await service.ResolveReferenceAsync(new("github.com/org/old", 12, null), token),
            "A renamed repository resolves to its current name.");
        Assert.AreEqual(new ResolvedItem("github.com/org/destination", 34, WorkspaceItemKind.Issue, "Moved"),
            await service.ResolveReferenceAsync(new("github.com/org/source", 12, null), token),
            "A transferred issue resolves to where it is now.");
        Assert.AreEqual(new ResolvedItem("github.com/core/main", 7, WorkspaceItemKind.Issue, "Crash"),
            await service.ResolveReferenceAsync(new("github.com/core/main", 7, WorkspaceItemKind.PullRequest), token),
            "GitHub's answer decides the kind, whatever the URL said.");
        var missing = await Assert.ThrowsExactlyAsync<CommandException>(
            () => service.ResolveReferenceAsync(new("github.com/org/new", 99, null), token));
        Assert.AreEqual("org/new#99 doesn't exist on github.com, or you don't have access to it.", missing.Message);
    }

    [TestMethod]
    public void GitHubItemTargetsShareTheCatalogIdentity()
    {
        var target = new GitHubItemTarget(1234567, 5, WorkspaceItemKind.PullRequest, null, "org/main",
            new Uri("https://GitHub.COM/org/main/pull/5"));
        Assert.AreEqual("", target.Title);
        Assert.AreEqual(new RepositoryRecord(Guid.NewGuid(), "org", "main", GitHubId: 1234567).GitHubIdentity,
            target.RepositoryIdentity);
    }

    [TestMethod]
    [DataRow(0L, 1, WorkspaceItemKind.Issue, null)]
    [DataRow(1L, 0, WorkspaceItemKind.Issue, null)]
    [DataRow(1L, 1, WorkspaceItemKind.Repository, null)]
    [DataRow(1L, 1, WorkspaceItemKind.Session, null)]
    [DataRow(1L, 1, WorkspaceItemKind.Issue, "https://evil.example/org/main/issues/1")]
    [DataRow(1L, 1, WorkspaceItemKind.Issue, "https://github.example.com/org/main/issues/1")]
    [DataRow(1L, 1, WorkspaceItemKind.Issue, "https://api.github.com/org/main/issues/1")]
    [DataRow(1L, 1, WorkspaceItemKind.Issue, "https://gïthub.com/org/main/issues/1")]
    [DataRow(1L, 1, WorkspaceItemKind.Issue, "file://github.com/org/main/issues/1")]
    public void InvalidGitHubItemTargetsAreRejected(long repositoryId, int number, WorkspaceItemKind kind, string? url)
    {
        var web = url is null ? null : new Uri(url);
        Assert.IsFalse(GitHubItemTarget.TryCreate(repositoryId, number, kind, "Title", null, web, out var target, out var error));
        Assert.IsNull(target);
        Assert.AreNotEqual("", error);
        Assert.ThrowsExactly<ArgumentException>(() => new GitHubItemTarget(repositoryId, number, kind, "Title", null, web));
    }

    [TestMethod]
    public async Task TargetsResolveByRepositoryIdNotByTheirHint()
    {
        var renamedBetweenLookups = false;
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", "repositories/101"]) =>
                Task.FromResult("""{"id":101,"full_name":"org/main"}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/3"]) => Task.FromResult(renamedBetweenLookups
                ? """{"number":3,"title":"Bug","html_url":"https://github.com/org/renamed/issues/3"}"""
                : """{"number":3,"title":"Bug","html_url":"https://github.com/org/main/issues/3"}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/renamed"]) =>
                Task.FromResult("""{"id":101,"full_name":"org/renamed"}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main"]) =>
                Task.FromResult("""{"id":101,"full_name":"org/main"}"""),
            _ => throw new AssertFailedException($"Unexpected {program} {string.Join(' ', args)}"),
        });
        var target = new GitHubItemTarget(101, 3, WorkspaceItemKind.Issue, "Old title", "org/old");
        var token = TestContext.CancellationToken;

        var (repository, item) = await service.ResolveTargetAsync(target, token);
        Assert.AreEqual(("github.com/org/main", 101L), (repository.Slug, repository.GitHubId), "The hint is never looked up.");
        Assert.AreEqual(new ResolvedItem("github.com/org/main", 3, WorkspaceItemKind.Issue, "Bug"), item);

        renamedBetweenLookups = true;
        (repository, _) = await service.ResolveTargetAsync(target, token);
        Assert.AreEqual(("github.com/org/renamed", 101L), (repository.Slug, repository.GitHubId),
            "A rename between the lookups is the same repository.");
    }

    [TestMethod]
    [DataRow("""{"number":3,"title":"Bug","html_url":"https://github.com/org/other/issues/3"}""", 101, "org/main#3 moved to org/other.")]
    [DataRow("""{"number":9,"title":"Bug","html_url":"https://github.com/org/main/issues/9"}""", 101, "org/main#3 isn't the issue that was found.")]
    [DataRow("""{"number":3,"title":"Bug","html_url":"https://github.com/org/main/pull/3","pull_request":{}}""", 101,
        "org/main#3 isn't the issue that was found.")]
    // Repository 101 was renamed and 202 took its name between the repository and item lookups.
    [DataRow("""{"number":3,"title":"Bug","html_url":"https://github.com/org/main/issues/3"}""", 202,
        "org/main#3 now belongs to a different repository with that name.")]
    public async Task TargetsThatMovedOrChangedAreMismatches(string issue, long mainId, string message)
    {
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", "repositories/101"]) =>
                Task.FromResult("""{"id":101,"full_name":"org/main"}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/3"]) => Task.FromResult(issue),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main"]) =>
                Task.FromResult($$"""{"id":{{mainId}},"full_name":"org/main"}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/other"]) =>
                Task.FromResult("""{"id":303,"full_name":"org/other"}"""),
            _ => throw new AssertFailedException($"Unexpected {program} {string.Join(' ', args)}"),
        });

        var error = await Assert.ThrowsExactlyAsync<GitHubTargetMismatchException>(() => service.ResolveTargetAsync(
            new GitHubItemTarget(101, 3, WorkspaceItemKind.Issue, "Bug"), TestContext.CancellationToken));
        Assert.AreEqual(message, error.Message);
    }

    [TestMethod]
    public async Task TargetsRejectAnotherRepositoryAnsweringForTheirId()
    {
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", "repositories/101"]) =>
                Task.FromResult("""{"id":202,"full_name":"org/main"}"""),
            _ => throw new AssertFailedException($"Unexpected {program} {string.Join(' ', args)}"),
        });

        await Assert.ThrowsExactlyAsync<System.Text.Json.JsonException>(() => service.ResolveTargetAsync(
            new GitHubItemTarget(101, 3, WorkspaceItemKind.Issue, "Bug"), TestContext.CancellationToken));
    }

    private static readonly RepositoryRecord s_verified = new(Guid.NewGuid(), "org", "main", GitHubId: 101);

    private static string LinkedPage(string nodes, string pageInfo = """{"hasNextPage":false,"endCursor":null}""",
        long repositoryId = 101, int number = 5) =>
        """{"data":{"repository":{"databaseId":""" + repositoryId + ""","pullRequest":{"number":""" + number
        + ""","closingIssuesReferences":{"nodes":[""" + nodes + """],"pageInfo":""" + pageInfo + "}}}}}";

    private static string LinkedNode(long repositoryId, string slug, int number) =>
        """{"number":""" + number + ""","repository":{"databaseId":""" + repositoryId + ""","nameWithOwner":""" + "\"" + slug + "\"}}";

    /// <summary>Answers the verified linked-issue query with a page per cursor, the first under null.</summary>
    private static ReviewService LinkedIssuesService(Func<string?, string> page, List<string?>? cursors = null) =>
        new((_, program, args, _) =>
        {
            if (program != "gh" || args is not ["api", "graphql", "--hostname", "github.com", "-f", var query, "-f", "owner=org", "-f", "name=main", .., "-F", "number=5"]
                || !query.Contains("closingIssuesReferences", StringComparison.Ordinal))
                throw new AssertFailedException($"Unexpected {program} {string.Join(' ', args)}");
            var cursor = args.Count == 14 ? args[11]["cursor=".Length..] : null;
            cursors?.Add(cursor);
            return Task.FromResult(page(cursor));
        });

    [TestMethod]
    public async Task VerifiedLinkedIssuesFollowEveryPageAndKeepEachRepositorysId()
    {
        var cursors = new List<string?>();
        var service = LinkedIssuesService(cursor => cursor switch
        {
            null => LinkedPage(string.Join(",", Enumerable.Range(1, 99).Select(issue => LinkedNode(101, "org/main", issue)))
                + "," + LinkedNode(777, "other/linked", 5), """{"hasNextPage":true,"endCursor":"c1"}"""),
            "c1" => LinkedPage(LinkedNode(777, "other/linked", 6) + "," + LinkedNode(777, "other/linked", 5)),
            _ => throw new AssertFailedException(cursor),
        }, cursors);

        var issues = await service.LoadVerifiedLinkedIssuesAsync(Path.GetTempPath(), s_verified, 5, TestContext.CancellationToken);

        CollectionAssert.AreEqual(new string?[] { null, "c1" }, cursors);
        Assert.HasCount(101, issues, "Links on both pages are kept, once each.");
        var linked = issues.Where(issue => issue.Repository.GitHubId == 777).ToArray();
        CollectionAssert.AreEqual(new[] { 5, 6 }, linked.Select(issue => issue.Number).ToArray());
        Assert.IsTrue(linked.All(issue => issue.Repository.Slug == "github.com/other/linked"));
    }

    [TestMethod]
    [DataRow("other repository", true)]
    [DataRow("other repository", false)]
    [DataRow("other pull request", true)]
    [DataRow("other pull request", false)]
    [DataRow("errors", true)]
    [DataRow("errors", false)]
    [DataRow("no data", false)]
    [DataRow("no pull request", false)]
    [DataRow("no page info", false)]
    [DataRow("null next page", false)]
    [DataRow("no cursor", false)]
    [DataRow("empty cursor", false)]
    [DataRow("repeated cursor", false)]
    [DataRow("null node", false)]
    [DataRow("issue zero", false)]
    [DataRow("negative repository", false)]
    [DataRow("no repository", false)]
    [DataRow("three-part name", false)]
    [DataRow("one-part name", false)]
    [DataRow("empty owner", false)]
    [DataRow("invalid name", false)]
    [DataRow("failed", false)]
    [DataRow("never ends", false)]
    public async Task VerifiedLinkedIssuesFailUnlessEveryPageConfirmsThePullRequest(string answer, bool firstPage)
    {
        var valid = LinkedNode(101, "org/main", 1);
        var pages = 0;
        var service = LinkedIssuesService(cursor =>
        {
            pages++;
            if (firstPage == (cursor is null) || answer == "never ends")
            {
                var next = """{"hasNextPage":true,"endCursor":"c""" + pages + "\"}";
                return answer switch
                {
                    "other repository" => LinkedPage(valid, next, repositoryId: 202),
                    "other pull request" => LinkedPage(valid, next, number: 6),
                    "errors" => LinkedPage(valid, next)[..^1] + ""","errors":[{"message":"partial"}]}""",
                    "no data" => """{"data":null}""",
                    "no pull request" => """{"data":{"repository":{"databaseId":101,"pullRequest":null}}}""",
                    "no page info" => LinkedPage(valid).Replace(""","pageInfo":{"hasNextPage":false,"endCursor":null}""", ""),
                    "null next page" => LinkedPage(valid, """{"hasNextPage":null,"endCursor":"c9"}"""),
                    "no cursor" => LinkedPage(valid, """{"hasNextPage":true,"endCursor":null}"""),
                    "empty cursor" => LinkedPage(valid, """{"hasNextPage":true,"endCursor":""}"""),
                    "repeated cursor" => LinkedPage(valid, """{"hasNextPage":true,"endCursor":"c1"}"""),
                    "null node" => LinkedPage("null"),
                    "issue zero" => LinkedPage(LinkedNode(101, "org/main", 0)),
                    "negative repository" => LinkedPage(LinkedNode(-5, "org/main", 1)),
                    "no repository" => LinkedPage("""{"number":1,"repository":null}"""),
                    "three-part name" => LinkedPage(LinkedNode(101, "org/main/extra", 1)),
                    "one-part name" => LinkedPage(LinkedNode(101, "main", 1)),
                    "empty owner" => LinkedPage(LinkedNode(101, "/main", 1)),
                    "invalid name" => LinkedPage(LinkedNode(101, "org/ma in", 1)),
                    "never ends" => LinkedPage(valid, next),
                    _ => throw new CommandException("gh: HTTP 502"),
                };
            }
            return LinkedPage(valid, """{"hasNextPage":true,"endCursor":"c1"}""");
        });

        var error = await Assert.ThrowsAsync<Exception>(() =>
            service.LoadVerifiedLinkedIssuesAsync(Path.GetTempPath(), s_verified, 5, TestContext.CancellationToken));
        Assert.IsTrue(error is CommandException or System.Text.Json.JsonException, error.ToString());
        if (answer is "other repository" or "other pull request")
            Assert.IsInstanceOfType<GitHubTargetMismatchException>(error);
        if (answer == "never ends")
            Assert.AreEqual(50, pages, "Only a server that never finishes reaches the cap.");
    }

    [TestMethod]
    public async Task IterationsComeFromCommitsAndNonadjacentSelectionsDiffEachRun()
    {
        string Sha(char c) => new(c, 40);
        var commands = new List<string>();
        var service = new ReviewService((directory, program, args, _) =>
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
        var workspace = new ReviewWorkspace("checkout", "origin", "github.com/org/main", [], []);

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
    public async Task ReviewThreadsFollowPagesAndKeepFileLevelAndOutdatedAnchors()
    {
        var calls = new List<IReadOnlyList<string>>();
        var service = new ReviewService((_, program, args, _) =>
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

        var threads = await service.LoadReviewThreadsAsync(new("checkout", "origin", "github.com/org/main", [], []), 9,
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
        var service = new ReviewService((_, _, args, _) =>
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
        var service = new ReviewService((_, _, args, _) =>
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

        Assert.AreEqual(new PendingReview("PRR_mine", 2), await service.LoadPendingReviewAsync("checkout", "github.com/org/main", 5, token));
        await service.ReplyAsync("checkout", "github.com/org/main", "PRRT_1", "PRR_mine", "Agreed.", token);
        await service.ReplyAsync("checkout", "github.com/org/main", "PRRT_1", null, "Agreed.", token);
        var reactions = await service.LoadReactionsAsync("checkout", "github.com/org/main", ["IC_1", "IC_1", "IC_2"], token);

        CollectionAssert.Contains(queries[1].ToArray(), "review=PRR_mine");
        Assert.IsFalse(queries[2].Any(arg => arg.StartsWith("review=", StringComparison.Ordinal)));
        CollectionAssert.AreEqual(new[] { "ids[]=IC_1", "ids[]=IC_2" }, queries[3].Where(arg => arg.StartsWith("ids[]=", StringComparison.Ordinal)).ToArray());
        Assert.AreEqual(new ReactionState("HEART", 3, true), reactions["IC_1"].Single());
        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            service.SetReactionAsync("checkout", "github.com/org/main", "IC_1", "BOGUS", true, token));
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
        var service = new ReviewService((_, _, _, _) => Task.FromResult(""));
        var rows = await service.LoadDiffAsync(new("checkout", "origin", "github.com/org/main", [], []),
            42, TestContext.CancellationToken);
        Assert.IsEmpty(rows);
    }

    [TestMethod]
    public async Task PatchesGitHubRefusesAsTooLargeComeFromComparingBaseAndHead()
    {
        var calls = new List<string>();
        var service = new ReviewService((_, program, args, _) =>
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

        var rows = await service.LoadDiffAsync(new("checkout", "origin", "github.com/org/main", [], []), 42, TestContext.CancellationToken);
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
        var service = new ReviewService((_, program, args, _) => args switch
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

        var workspace = new ReviewWorkspace("remote", "", "github.com/org/main", [], [], HasCheckout: false);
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
        var service = new ReviewService((directory, program, args, _) =>
            (directory, program, args) switch
            {
                ("checkout", "gh", ["pr", "view", "42", "--repo", "github.com/org/main", "--json", var fields])
                    when fields.Split(',').Contains("headRefOid") =>
                    Task.FromResult($$"""{"baseRefOid":"{{target}}","headRefOid":"{{head}}"}"""),
                ("checkout", "git", ["worktree", "list", "--porcelain", "-z"]) =>
                    Task.FromResult($"worktree checkout\0HEAD {target}\0\0worktree {worktree}\0HEAD {(exactHead ? head : target)}\0detached\0\0"),
                ("checkout", "git", ["rev-parse", "-q", "--verify", "refs/agent-review/pull/42^{commit}"]) =>
                    throw new CommandException("No fetched pull request"),
                (worktree, "git", ["cat-file", "-e", var commit]) when exactHead && commit == target =>
                    Task.FromResult(""),
                (worktree, "git", ["cat-file", "-t", var commit]) when exactHead && commit == target =>
                    Task.FromResult("commit\n"),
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

        var workspace = new ReviewWorkspace("checkout", "origin", "github.com/org/main", [], []);
        var details = await service.LoadPullRequestDetailsAsync(workspace, 42, TestContext.CancellationToken);
        var result = await service.LoadPullRequestDiffAsync(workspace, 42, details, TestContext.CancellationToken);

        Assert.AreEqual(head, result.Head);
        Assert.AreEqual(exactHead ? worktree : null, result.Worktree);
        Assert.AreEqual(exactHead && hasMergeBase, result.IsLocalPatch);
        Assert.AreEqual(result.IsLocalPatch ? "+local" : "+remote", result.Rows.Single(row => row.IsAdded).Text);
        if (exactHead && !hasMergeBase)
        {
            Assert.AreEqual("Using the GitHub patch because the local checkout could not be verified.", result.Notice);
        }
    }

    [TestMethod]
    public async Task FailedRememberedWorktreeCommitProbeFallsBackWithoutClassifyingOrFetching()
    {
        var head = new string('a', 40);
        var local = new string('b', 40);
        var baseCommit = new string('c', 40);
        const string remembered = "linked checkout";
        var worktreeLists = 0;
        var fetches = 0;
        var service = new ReviewService((directory, program, args, _) => (program, args) switch
        {
            ("git", ["worktree", "list", "--porcelain", "-z"]) =>
                CountWorktreeList($"worktree checkout\0HEAD {baseCommit}\0branch refs/heads/main\0\0"
                    + $"worktree {remembered}\0HEAD {local}\0branch refs/heads/topic\0\0"),
            ("git", ["cat-file", "-e", var commit]) when commit == head =>
                Task.FromException<string>(new CommandException("fatal: object database is unavailable",
                    exitCode: 128, diagnostics: "fatal: object database is unavailable")),
            ("git", ["fetch", ..]) => CountFetch(),
            ("gh", ["pr", "view", "1", "--repo", "github.com/org/main", "--json", "headRefOid"]) =>
                Task.FromResult($$"""{"headRefOid":"{{head}}"}"""),
            ("gh", ["pr", "diff", "1", ..]) => Task.FromResult("@@ -0,0 +1 @@\n+remote\n"),
            _ => Task.FromException<string>(new AssertFailedException($"Unexpected {program} {string.Join(' ', args)}")),
        });
        var workspace = new ReviewWorkspace("checkout", "origin", "github.com/org/main", [], []);
        var details = new PullRequestDetails(baseCommit, head, "main", "topic", "OPEN", "", null, null, null, null, null, null);

        var diff = await service.LoadPullRequestDiffAsync(workspace, 1, details, TestContext.CancellationToken,
            remembered: remembered);

        Assert.AreEqual(1, worktreeLists, "The selected remembered worktree list succeeded before the commit probe failed.");
        Assert.AreEqual(0, fetches, "An unexpected commit-check failure is not treated as a missing commit.");
        Assert.IsFalse(diff.IsLocalPatch);
        Assert.IsNull(diff.Checkout, "A failed check isn't presented as an unrelated checkout.");
        Assert.AreEqual("+remote", diff.Rows.Single(row => row.IsAdded).Text);
        Assert.AreEqual("Using the GitHub patch because the local checkout could not be verified.", diff.Notice);

        Task<string> CountWorktreeList(string listing)
        {
            worktreeLists++;
            return Task.FromResult(listing);
        }

        Task<string> CountFetch()
        {
            fetches++;
            return Task.FromResult("");
        }
    }

    [TestMethod]
    public async Task ConfirmedMissingRememberedWorktreeCommitFetchesAndRechecks()
    {
        var head = new string('a', 40);
        var local = new string('b', 40);
        var baseCommit = new string('c', 40);
        const string remembered = "linked checkout";
        var commitChecks = 0;
        var fetches = 0;
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("git", ["worktree", "list", "--porcelain", "-z"]) =>
                Task.FromResult($"worktree checkout\0HEAD {baseCommit}\0branch refs/heads/main\0\0"
                    + $"worktree {remembered}\0HEAD {local}\0branch refs/heads/topic\0\0"),
            ("git", ["cat-file", "-e", var commit]) when commit == head => MissingThenPresent(),
            ("git", ["cat-file", "-t", var commit]) when commit == head => Task.FromResult("commit\n"),
            ("git", ["fetch", ..]) => CountFetch(),
            ("git", ["merge-base", var left, var right]) when left == local && right == head =>
                Task.FromResult(local + "\n"),
            _ => Task.FromException<string>(new AssertFailedException($"Unexpected {program} {string.Join(' ', args)}")),
        });
        var workspace = new ReviewWorkspace("checkout", "origin", "github.com/org/main", [], []);
        var details = new PullRequestDetails(baseCommit, head, "main", "topic", "OPEN", "", null, null, null, null, null, null);

        var checkout = await service.FindPullRequestCheckoutAsync(workspace, 1, details, remembered,
            TestContext.CancellationToken);

        Assert.AreEqual(2, commitChecks, "A confirmed absence is checked again after fetch.");
        Assert.AreEqual(1, fetches);
        Assert.AreEqual(CheckoutState.Behind, checkout?.State);

        Task<string> MissingThenPresent()
        {
            if (Interlocked.Increment(ref commitChecks) == 1)
                return Task.FromException<string>(new CommandException("object is missing", exitCode: 1, diagnostics: ""));
            return Task.FromResult("");
        }

        Task<string> CountFetch()
        {
            fetches++;
            return Task.FromResult("");
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task MissingHeadAfterFetchOrFailedFetchUsesSafePatchFallback(bool fetchFails)
    {
        var head = new string('a', 40);
        var local = new string('b', 40);
        var baseCommit = new string('c', 40);
        const string remembered = "linked checkout";
        var commitChecks = 0;
        var fetches = 0;
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("git", ["worktree", "list", "--porcelain", "-z"]) =>
                Task.FromResult($"worktree checkout\0HEAD {baseCommit}\0branch refs/heads/main\0\0"
                    + $"worktree {remembered}\0HEAD {local}\0branch refs/heads/topic\0\0"),
            ("git", ["cat-file", "-e", var commit]) when commit == head => Missing(),
            ("git", ["fetch", ..]) => Fetch(),
            ("gh", ["pr", "view", "1", "--repo", "github.com/org/main", "--json", "headRefOid"]) =>
                Task.FromResult($$"""{"headRefOid":"{{head}}"}"""),
            ("gh", ["pr", "diff", "1", ..]) => Task.FromResult("@@ -0,0 +1 @@\n+remote\n"),
            _ => Task.FromException<string>(new AssertFailedException($"Unexpected {program} {string.Join(' ', args)}")),
        });
        var workspace = new ReviewWorkspace("checkout", "origin", "github.com/org/main", [], []);
        var details = new PullRequestDetails(baseCommit, head, "main", "topic", "OPEN", "", null, null, null, null, null, null);

        var diff = await service.LoadPullRequestDiffAsync(workspace, 1, details, TestContext.CancellationToken,
            remembered: remembered);

        Assert.AreEqual(1, fetches);
        Assert.AreEqual(fetchFails ? 1 : 2, commitChecks);
        Assert.IsFalse(diff.IsLocalPatch);
        Assert.IsNull(diff.Checkout);
        Assert.AreEqual("Using the GitHub patch because the local checkout could not be verified.", diff.Notice);
        Assert.IsFalse(diff.Notice!.Contains("https://", StringComparison.Ordinal));

        Task<string> Missing()
        {
            commitChecks++;
            return Task.FromException<string>(new CommandException("object is missing", exitCode: 1, diagnostics: ""));
        }

        Task<string> Fetch()
        {
            fetches++;
            return fetchFails
                ? Task.FromException<string>(new CommandException("remote https://example.invalid/repo: fetch failed",
                    exitCode: 128, diagnostics: "remote https://example.invalid/repo: fetch failed"))
                : Task.FromResult("");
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
    public async Task InjectedTreeSitterRunnerDoesNotTriggerLegacyFallback()
    {
        var failedCalls = 0;
        await Assert.ThrowsExactlyAsync<CommandException>(() => SyntaxHighlighting.TreeSitterAsync(
            "app.txt", "new\n", CancellationToken.None, (_, program, args, _) =>
            {
                failedCalls++;
                return Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}"));
            }));
        Assert.AreEqual(1, failedCalls, "An injected runner failing with --layout must not retry with --css-classes.");

        IReadOnlyList<string>? seenArgs = null;
        var spans = await SyntaxHighlighting.TreeSitterAsync(
            "app.txt", "new\n", CancellationToken.None, (_, _, args, _) =>
            {
                seenArgs = args;
                Assert.IsTrue(args.Contains("--layout"), $"Expected modern --layout options, got: {string.Join(' ', args)}");
                return Task.FromResult("<code><span class='keyword'>new</span></code>");
            });
        Assert.IsNotNull(seenArgs);
        CollectionAssert.AreEqual(new[] { new SyntaxSpan(0, 3, SyntaxKind.Keyword) }, spans[0]);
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
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("git", ["ls-tree", "-r", "--name-only", "-z", head]) => throw new CommandException("fatal: not a tree object"),
            ("gh", ["api", "--hostname", "github.com", $"repos/org/main/git/trees/{head}?recursive=1"]) => Task.FromResult(
                """{"tree":[{"path":"src","type":"tree"},{"path":"src/a.cs","type":"blob"},{"path":"lib","type":"commit"}],"truncated":true}"""),
            _ => throw new AssertFailedException($"Unexpected command: {program} {string.Join(' ', args)}"),
        });

        var (files, truncated) = await service.ListPullRequestFilesAsync(new("checkout", "origin", "github.com/org/main", [], []),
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
            var workspace = new ReviewWorkspace(root, "origin", "github.com/org/main", [], []);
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

            // The pull request moved on and its base branch did too, neither of which this clone has fetched.
            var head = await Commit(origin, "a.txt", "one\ntwo\nthree\n");
            await Git(origin, "update-ref", "refs/pull/1/head", head);
            await Git(origin, "checkout", "-q", "main");
            var baseTip = await Commit(origin, "b.txt", "base\n");

            var service = new ReviewService((directory, program, args, cancellationToken) => program == "gh"
                ? Task.FromResult(args is ["pr", "view", .., "headRefOid"] ? $$"""{"headRefOid":"{{head}}"}""" : "@@ -0,0 +1 @@\n+remote\n")
                : CommandRunner.RunAsync(directory, program, args, cancellationToken));
            var workspace = new ReviewWorkspace(local, "origin", "github.com/org/main", [], []);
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

    public TestContext TestContext { get; set; } = null!;
}
