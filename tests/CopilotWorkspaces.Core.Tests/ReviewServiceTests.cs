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
    public async Task RepositoryIdentityComesFromTheReviewRemote()
    {
        var root = Path.GetFullPath("checkout");
        var service = new ReviewService((_, program, args, _) =>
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
    public async Task EmptyDiffHasNoRows()
    {
        var service = new ReviewService((_, _, _, _) => Task.FromResult(""));
        var rows = await service.LoadDiffAsync(new("checkout", "origin", "github.com/org/main", [], []),
            42, TestContext.CancellationToken);
        Assert.IsEmpty(rows);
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
                    when fields.Split(',').Contains("baseRefOid") && fields.Split(',').Contains("headRefOid") =>
                    Task.FromResult($$"""{"baseRefOid":"{{target}}","headRefOid":"{{head}}"}"""),
                ("checkout", "git", ["worktree", "list", "--porcelain", "-z"]) =>
                    Task.FromResult($"worktree checkout\0HEAD {target}\0\0worktree {worktree}\0HEAD {(exactHead ? head : target)}\0detached\0\0"),
                (worktree, "git", ["merge-base", var a, var b]) when exactHead && a == target && b == head =>
                    hasMergeBase ? Task.FromResult(mergeBase + "\n") : throw new CommandException("Missing merge base"),
                (worktree, "git", ["diff", "--no-ext-diff", "--no-textconv", .., var a, var b, "--"])
                    when exactHead && hasMergeBase && a == mergeBase && b == head =>
                    Task.FromResult("@@ -0,0 +1 @@\n+local\n"),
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
        CollectionAssert.AreEqual(new[] { new SyntaxSpan(0, 1, SyntaxKind.String), new(1, 2, SyntaxKind.Keyword) }, spans[1]);
        Assert.ThrowsExactly<InvalidDataException>(() => SyntaxHighlighting.ParseTreeSitterMarkup("<code>other</code>", "source"));
    }

    [TestMethod]
    public void RoslynTokenOffsetsResetOnTheNextLine()
    {
        var spans = RoslynHighlighting.Decode([1, 4, 5, 0, 0, 0, 6, 2, 1, 0, 2, 1, 3, 0, 0], ["class", "method"]);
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

    public TestContext TestContext { get; set; } = null!;
}
