using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Core.Tests;

[TestClass]
public sealed class GitHubAuthTests
{
    [TestMethod]
    public async Task CheckoutIdentityLookupPreservesAuthenticationFailure()
    {
        var commands = new List<string>();
        var service = new ReviewService((_, program, args, _) =>
        {
            commands.Add($"{program} {string.Join(' ', args)}");
            return (program, args) switch
            {
                ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult("checkout"),
                ("git", ["remote"]) => Task.FromResult("origin\n"),
                ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/main.git\n"),
                ("gh", ["api", "--hostname", "github.com", "repos/org/main"]) =>
                    Task.FromException<string>(new CommandException("gh: HTTP 401: Bad credentials")),
                _ => Task.FromException<string>(new CommandException("Unexpected command")),
            };
        });
        var workspace = new ReviewWorkspace("checkout", "", "github.com/org/main", [], [], true)
            { RepositoryIdentity = "github.com/101" };

        await Assert.ThrowsExactlyAsync<GitHubAuthException>(() =>
            service.UseCheckoutAsync(workspace, "checkout", TestContext.CancellationToken));
        Assert.IsFalse(commands.Any(command => command.StartsWith("git fetch", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task CheckoutWithARemoteOffGitHubDotComIsRejectedBeforeAskingGitHub()
    {
        var commands = new List<string>();
        var service = new ReviewService((_, program, args, _) =>
        {
            commands.Add($"{program} {string.Join(' ', args)}");
            return (program, args) switch
            {
                ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult("checkout"),
                ("git", ["remote"]) => Task.FromResult("origin\n"),
                ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://other.example.com/org/main.git\n"),
                _ => Task.FromException<string>(new CommandException("Unexpected command")),
            };
        });
        var workspace = new ReviewWorkspace("checkout", "", "github.com/org/main", [], [], true)
            { RepositoryIdentity = "github.com/901" };

        var error = await Assert.ThrowsAsync<CommandException>(() =>
            service.UseCheckoutAsync(workspace, "checkout", TestContext.CancellationToken));
        StringAssert.Contains(error.Message, "The 'origin' remote isn't on GitHub.com. AgentReview works with GitHub.com only.");
        Assert.IsFalse(commands.Any(command => command.StartsWith("gh ", StringComparison.Ordinal)), string.Join("; ", commands));
    }

    [TestMethod]
    public async Task ExpiredTokenBecomesAnAuthError()
    {
        var service = new ReviewService((_, _, _, _) => throw new CommandException(
            "gh: HTTP 401: Bad credentials (https://api.github.com/graphql)\nTry authenticating with:  gh auth login -h github.com"));

        await Assert.ThrowsExactlyAsync<GitHubAuthException>(() =>
            service.ListIssuesAsync("checkout", "github.com/org/main", TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task OtherGitHubFailuresAreNotAuthErrors()
    {
        var service = new ReviewService((_, _, _, _) => throw new CommandException("gh: HTTP 404: Not Found"));

        await Assert.ThrowsExactlyAsync<CommandException>(() =>
            service.ListPullRequestsAsync("checkout", "github.com/org/main", TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task RefreshReportsTheDeviceCodeOnceGhIsWaiting()
    {
        IReadOnlyList<string>? arguments = null;
        var prompts = new List<DeviceLogin>();
        var refreshed = 0;
        var auth = new GitHubAuth((_, _, _, _) => Task.FromResult(""), (_, _, args, onErrorLine, _) =>
        {
            arguments = args;
            onErrorLine("");
            onErrorLine("! One-time code (AB12-CD34) copied to clipboard");
            onErrorLine("Open this URL to continue in your web browser: https://github.com/login/device");
            Assert.AreEqual(0, refreshed, "Stored credentials must not be preferred before gh finishes.");
            return Task.FromResult("");
        }, () => refreshed++);

        await auth.RefreshAsync(prompts.Add, TestContext.CancellationToken);

        CollectionAssert.AreEqual(new[] { "auth", "refresh", "--hostname", "github.com" }, arguments!.ToArray());
        Assert.AreEqual(new DeviceLogin("AB12-CD34", new Uri("https://github.com/login/device")), prompts.Single());
        Assert.AreEqual(1, refreshed);
    }

    [TestMethod]
    public async Task FailedRefreshKeepsUsingInheritedTokens()
    {
        var refreshed = false;
        var auth = new GitHubAuth((_, _, _, _) => Task.FromResult(""),
            (_, _, _, _, _) => throw new CommandException("gh: authentication failed"), () => refreshed = true);

        await Assert.ThrowsExactlyAsync<CommandException>(
            () => auth.RefreshAsync(_ => { }, TestContext.CancellationToken));
        Assert.IsFalse(refreshed);
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task StoredCredentialCommandsDoNotInheritTokenVariables()
    {
        var saved = CommandRunner.GitHubTokenVariables.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in CommandRunner.GitHubTokenVariables)
            {
                Environment.SetEnvironmentVariable(name, "inherited");
            }

            string[] script =
            [
                "-c",
                "printf '%s;' \"${GH_TOKEN-unset}\" \"${GITHUB_TOKEN-unset}\" \"${GH_ENTERPRISE_TOKEN-unset}\" \"${GITHUB_ENTERPRISE_TOKEN-unset}\"",
            ];
            var token = TestContext.CancellationToken;
            Assert.AreEqual("unset;unset;unset;unset;", await CommandRunner.RunAsync(
                Path.GetTempPath(), "sh", script, onErrorLine: null, useStoredGitHubCredentials: true, token));
            Assert.AreEqual("inherited;inherited;inherited;inherited;", await CommandRunner.RunAsync(
                Path.GetTempPath(), "sh", script, onErrorLine: null, useStoredGitHubCredentials: false, token));
        }
        finally
        {
            foreach (var (name, value) in saved)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    [TestMethod]
    public async Task ActiveLoginComesFromAuthStatus()
    {
        var auth = new GitHubAuth((_, _, args, _) => Task.FromResult(args is ["auth", "status", "--active", "--hostname", "github.com", ..]
            ? """{"hosts":{"github.com":[{"state":"error","active":true,"host":"github.com","login":"333fred"}],"ghe.example.com":[{"state":"success","active":true,"host":"ghe.example.com","login":"other"}]}}"""
            : throw new AssertFailedException($"Unexpected command {string.Join(' ', args)}")), (_, _, _, _, _) => Task.FromResult(""));

        Assert.AreEqual("333fred", await auth.GetActiveLoginAsync(TestContext.CancellationToken));
    }

    public TestContext TestContext { get; set; } = null!;
}
