using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace CopilotWorkspaces.Core.Tests;

[TestClass]
public sealed class ReviewServiceTests
{
    [TestMethod]
    [DataRow("origin\nupstream\n", "upstream", "git@github.com:org/main.git", "github.com/org/main")]
    [DataRow("origin\n", "origin", "https://github.com/me/fork.git", "github.com/me/fork")]
    [DataRow("origin\nupstream\n", "upstream", "ssh://git@ssh.github.com:443/org/main.git", "github.com/org/main")]
    [DataRow("origin\n", "origin", "ssh://git@github.example.com/core/main.git", "github.example.com/core/main")]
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
        Assert.AreEqual(new PullRequest(42, "Fix a regression", "dev", true), request);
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

        var error = await Assert.ThrowsExactlyAsync<CommandException>(
            () => service.OpenAsync("checkout", TestContext.CancellationToken));
        StringAssert.Contains(error.Message, "'upstream'");
    }

    [TestMethod]
    public async Task EmptyDiffHasNoRows()
    {
        var service = new ReviewService((_, _, _, _) => Task.FromResult(""));
        var rows = await service.LoadDiffAsync(new("checkout", "origin", "github.com/org/main", [], []),
            42, TestContext.CancellationToken);
        Assert.IsEmpty(rows);
    }

    public TestContext TestContext { get; set; } = null!;
}
