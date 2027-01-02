namespace AgentReview.Core.Tests;

[TestClass]
public sealed class GitHubDotComTests
{
    private static readonly ReviewWorkspace s_workspace = new("checkout", "", "github.com/org/main", [], [], false)
        { RepositoryIdentity = "github.com/101" };

    private static IEnumerable<(string Name, Func<ReviewService, string, CancellationToken, Task> Call)> Calls()
    {
        yield return ("list pull requests", (s, r, t) => s.ListPullRequestsAsync("checkout", r, t));
        yield return ("list issues", (s, r, t) => s.ListIssuesAsync("checkout", r, t));
        yield return ("load pull request", (s, r, t) => s.LoadPullRequestAsync("checkout", r, 5, t));
        yield return ("load pull request body", (s, r, t) => s.LoadBodyAsync("checkout", r, true, 5, t));
        yield return ("load issue body", (s, r, t) => s.LoadBodyAsync("checkout", r, false, 5, t));
        yield return ("load issue", (s, r, t) => s.LoadIssueAsync("checkout", r, 5, t));
        yield return ("load issue document", (s, r, t) => s.LoadIssueDocumentAsync("checkout", r, 5, t));
        yield return ("load linked issues", (s, r, t) => s.LoadLinkedIssuesAsync("checkout", r, 5, t));
        yield return ("resolve reference", (s, r, t) => s.ResolveReferenceAsync(new(r, 5, null), t));
        yield return ("resolve repository", (s, r, t) => s.ResolveRepositoryAsync(r, t));
        yield return ("viewer login", (s, r, t) => s.ViewerLoginAsync("checkout", r, t));
        yield return ("load reactions", (s, r, t) => s.LoadReactionsAsync("checkout", r, ["IC_1"], t));
        yield return ("set reaction", (s, r, t) => s.SetReactionAsync("checkout", r, "IC_1", "HEART", true, t));
        yield return ("add comment", (s, r, t) => s.AddCommentAsync("checkout", r, "PR_1", "body", t));
        yield return ("update comment", (s, r, t) => s.UpdateCommentAsync("checkout", r, "IC_1", "body", t));
        yield return ("delete comment", (s, r, t) => s.DeleteCommentAsync("checkout", r, "PRRC_1", t));
        yield return ("load pending review", (s, r, t) => s.LoadPendingReviewAsync("checkout", r, 5, t));
        yield return ("start review", (s, r, t) => s.StartReviewAsync("checkout", r, "PR_1", "abc", t));
        yield return ("add review thread", (s, r, t) => s.AddReviewThreadAsync("checkout", r, "PRR_1", new("f", 1), "body", t));
        yield return ("comment now", (s, r, t) => s.CommentNowAsync("checkout", r, "PR_1", "abc", new("f", null), "body", t));
        yield return ("reply", (s, r, t) => s.ReplyAsync("checkout", r, "PRRT_1", "PRR_1", "body", t));
        yield return ("resolve thread", (s, r, t) => s.SetThreadResolvedAsync("checkout", r, "PRRT_1", true, t));
        yield return ("submit review", (s, r, t) => s.SubmitReviewAsync("checkout", r, "PRR_1", ReviewEvent.Approve, "", t));
        yield return ("discard review", (s, r, t) => s.DiscardReviewAsync("checkout", r, "PRR_1", t));
        yield return ("submit new review", (s, r, t) => s.SubmitNewReviewAsync("checkout", r, "PR_1", "abc", ReviewEvent.Comment, "x", t));
        yield return ("close issue", (s, r, t) => s.SetIssueStateAsync("checkout", r, "I_1", "COMPLETED", t));
        yield return ("review threads", (s, r, t) => s.LoadReviewThreadsAsync(s_workspace with { Repository = r }, 5, t));
        yield return ("pull request details", (s, r, t) => s.LoadPullRequestDetailsAsync(s_workspace with { Repository = r }, 5, t));
    }

    private static bool PinnedToGitHubDotCom(IReadOnlyList<string> args)
    {
        for (var i = 0; i + 1 < args.Count; i++)
        {
            if (args[i] == "--hostname" && args[i + 1] == "github.com"
                || args[i] == "--repo" && args[i + 1].StartsWith("github.com/", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    [TestMethod]
    public async Task EveryGitHubCallNamesGitHubDotCom()
    {
        foreach (var (name, call) in Calls())
        {
            var asked = new List<string[]>();
            var service = new ReviewService((_, program, args, _) =>
            {
                if (program == "gh")
                    asked.Add([.. args]);
                return Task.FromResult("{}");
            });

            try
            {
                await call(service, "github.com/org/main", TestContext.CancellationToken);
            }
            catch (Exception error) when (error is not ArgumentException)
            {
                // The canned answer doesn't satisfy every reader; only the commands matter here.
            }

            Assert.IsNotEmpty(asked, name);
            foreach (var args in asked)
                Assert.IsTrue(PinnedToGitHubDotCom(args), $"{name}: gh {string.Join(' ', args)}");
        }
    }

    [TestMethod]
    [DataRow("ghe.example.com/org/main")]
    [DataRow("GitHub.example.com/org/main")]
    [DataRow("github.com.evil.example/org/main")]
    [DataRow("org/main")]
    public async Task RepositoriesOffGitHubDotComAreRejectedBeforeAskingGitHub(string repository)
    {
        foreach (var (name, call) in Calls())
        {
            var asked = new List<string>();
            var service = new ReviewService((_, program, args, _) =>
            {
                asked.Add($"{program} {string.Join(' ', args)}");
                return Task.FromResult("{}");
            });

            await Assert.ThrowsAsync<ArgumentException>(() => call(service, repository, TestContext.CancellationToken), name);
            Assert.IsEmpty(asked, name);
        }
    }

    [TestMethod]
    public async Task TheViewerIsAlwaysTheGitHubDotComLogin()
    {
        var asked = new List<string>();
        var service = new ReviewService((_, _, args, _) =>
        {
            asked.Add(string.Join(' ', args));
            return Task.FromResult("333fred\n");
        });
        var token = TestContext.CancellationToken;

        Assert.AreEqual("333fred", await service.ViewerLoginAsync("checkout", "github.com/org/main", token));
        Assert.AreEqual("333fred", await service.ViewerLoginAsync("checkout", "github.com/other/repo", token));
        await Assert.ThrowsAsync<ArgumentException>(() => service.ViewerLoginAsync("checkout", "ghe.example.com/org/main", token));
        CollectionAssert.AreEqual(new[] { "api --hostname github.com user --jq .login" }, asked);
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task AnInheritedGitHubHostIsOverriddenOnEveryCall()
    {
        var saved = Environment.GetEnvironmentVariable("GH_HOST");
        try
        {
            Environment.SetEnvironmentVariable("GH_HOST", "ghe.example.com");
            var log = new List<string>();
            async Task<string> Gh(string directory, string[] args, CancellationToken token)
            {
                log.Add((await CommandRunner.RunAsync(directory, "sh",
                    ["-c", "printf '%s|%s' \"${GH_HOST-unset}\" \"$*\"", "gh", .. args], token)).Trim());
                return args switch
                {
                    [.., "repos/org/main/issues/5"] => """{"number":5,"title":"T","html_url":"https://github.com/org/main/issues/5"}""",
                    ["auth", "status", ..] => """{"hosts":{"github.com":[{"active":true,"login":"333fred"}]}}""",
                    ["pr", "list", ..] => "[]",
                    _ => """{"data":{"resolveReviewThread":{"thread":{"id":"PRRT_1"}}}}""",
                };
            }

            var token = TestContext.CancellationToken;
            var service = new ReviewService((directory, _, args, t) => Gh(directory, [.. args], t));
            var auth = new GitHubAuth((directory, _, args, t) => Gh(directory, [.. args], t), (_, _, _, _, _) => Task.FromResult(""));
            var directory = Path.GetTempPath();

            await service.ResolveReferenceAsync(new("github.com/org/main", 5, null), token);
            await service.ListPullRequestsAsync(directory, "github.com/org/main", token);
            await service.SetThreadResolvedAsync(directory, "github.com/org/main", "PRRT_1", true, token);
            Assert.AreEqual("333fred", await auth.GetActiveLoginAsync(token));

            Assert.HasCount(4, log);
            foreach (var entry in log)
            {
                StringAssert.StartsWith(entry, "ghe.example.com|", "The test controls the inherited host.");
                Assert.IsTrue(PinnedToGitHubDotCom(entry["ghe.example.com|".Length..].Split(' ')), entry);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("GH_HOST", saved);
        }
    }

    [TestMethod]
    [DataRow("https://ghe.example.com/org/main.git", "isn't on GitHub.com. AgentReview works with GitHub.com only.")]
    [DataRow("https://x:ghp_s3cr3t@ghe.example.com/org/main.git", "isn't on GitHub.com. AgentReview works with GitHub.com only.")]
    [DataRow("https://x:ghp_s3cr3t@ghe.example.com/org/main.git?token=ghp_s3cr3t#ghp_s3cr3t", "doesn't identify a GitHub repository")]
    public async Task AForeignUpstreamIsNeverReplacedByOrigin(string upstream, string message)
    {
        using var directory = new TemporaryDirectory();
        var token = TestContext.CancellationToken;
        await CommandRunner.RunAsync(directory.Root, "git", ["init", "-q"], token);
        await CommandRunner.RunAsync(directory.Root, "git", ["remote", "add", "origin", "https://github.com/org/main.git"], token);
        await CommandRunner.RunAsync(directory.Root, "git", ["remote", "add", "upstream", upstream], token);
        var asked = new List<string>();
        var service = new ReviewService((path, program, args, t) =>
        {
            if (program != "git")
            {
                asked.Add($"{program} {string.Join(' ', args)}");
                return Task.FromResult("""{"id":101,"full_name":"org/main"}""");
            }

            return CommandRunner.RunAsync(path, program, args, t);
        });
        var workspace = new ReviewWorkspace(directory.Root, "", "github.com/org/main", [], [], true)
            { RepositoryIdentity = "github.com/101" };

        foreach (var error in new CommandException[]
        {
            await Assert.ThrowsExactlyAsync<NoReviewRemoteException>(() => service.IdentifyRepositoryAsync(directory.Root, token)),
            await Assert.ThrowsExactlyAsync<NoReviewRemoteException>(() => service.OpenAsync(directory.Root, token)),
            await Assert.ThrowsAsync<CommandException>(() => service.UseCheckoutAsync(workspace, directory.Root, token)),
        })
        {
            StringAssert.Contains(error.Message, "The 'upstream' remote " + message);
            Assert.DoesNotContain("s3cr3t", error.Message);
            Assert.DoesNotContain("example", error.Message);
        }

        Assert.IsEmpty(asked, "Neither origin nor a same-named GitHub.com repository is looked up.");
    }

    [TestMethod]
    public async Task AnUpstreamOverSshOnPort443IsGitHubDotCom()
    {
        using var directory = new TemporaryDirectory();
        var token = TestContext.CancellationToken;
        await CommandRunner.RunAsync(directory.Root, "git", ["init", "-q"], token);
        await CommandRunner.RunAsync(directory.Root, "git", ["remote", "add", "origin", "https://github.com/me/fork.git"], token);
        await CommandRunner.RunAsync(directory.Root, "git", ["remote", "add", "upstream", "git@ssh.github.com:org/main.git"], token);
        var asked = new List<string>();
        var service = new ReviewService((path, program, args, t) =>
        {
            if (program == "git")
                return CommandRunner.RunAsync(path, program, args, t);
            asked.Add($"{program} {string.Join(' ', args)}");
            return Task.FromResult("""{"id":101,"full_name":"org/main"}""");
        });

        var repository = await service.IdentifyRepositoryAsync(directory.Root, token);

        Assert.AreEqual(("github.com/org/main", 101L), (repository.Slug, repository.GitHubId));
        CollectionAssert.AreEqual(new[] { "gh api --hostname github.com repos/org/main" }, asked);
    }

    public TestContext TestContext { get; set; } = null!;
}
