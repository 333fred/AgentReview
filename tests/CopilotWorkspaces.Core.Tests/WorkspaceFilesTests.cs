using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CopilotWorkspaces.Core.Tests;

[TestClass]
public sealed class WorkspaceFilesTests
{
    [TestMethod]
    public async Task ListingPreservesWhitespaceAndDeduplicatesTrackedPaths()
    {
        var service = new WorkspaceFiles((_, program, args, _) =>
        {
            Assert.AreEqual("git", program);
            CollectionAssert.AreEqual(new[] { "ls-files", "-z", "--cached", "--others", "--exclude-standard" },
                args.ToArray());
            return Task.FromResult("z.cs\0 spaced name.cs\0a\nb.cs\0z.cs\0");
        });
        var paths = await service.ListAsync("checkout", TestContext.CancellationToken);
        CollectionAssert.AreEqual(new[] { " spaced name.cs", "a\nb.cs", "z.cs" }, paths.ToArray());
    }

    [TestMethod]
    public async Task OpeningReadsSourceAndDisablesExternalDiffExecution()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "a file.cs");
        try
        {
            await File.WriteAllTextAsync(path, "new\n", TestContext.CancellationToken);
            var service = new WorkspaceFiles((directory, program, args, _) =>
            {
                Assert.AreEqual(root, directory);
                Assert.AreEqual("git", program);
                CollectionAssert.AreEqual(new[]
                {
                    "--literal-pathspecs", "diff", "--no-ext-diff", "--no-textconv", "--color=never", "HEAD", "--", "a file.cs",
                }, args.ToArray());
                return Task.FromResult("@@ -1 +1 @@\n-old\n+new\n");
            });
            var file = await service.OpenAsync(root, "a file.cs", TestContext.CancellationToken);
            Assert.AreEqual("new\n", file.Text);
            Assert.AreEqual(3, file.Changes.Count);
            await Assert.ThrowsExactlyAsync<IOException>(() =>
                service.OpenAsync(root, "../outside.cs", TestContext.CancellationToken));
            await File.WriteAllTextAsync(path, "binary\0text", TestContext.CancellationToken);
            await Assert.ThrowsExactlyAsync<IOException>(() =>
                service.OpenAsync(root, "a file.cs", TestContext.CancellationToken));
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(root);
        }
    }

    [TestMethod]
    public async Task DiffFailureIsExplicitWithoutPreventingSourceBrowsing()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "source", TestContext.CancellationToken);
            var service = new WorkspaceFiles((_, _, _, _) => throw new CommandException("HEAD does not exist."));
            var file = await service.OpenAsync(Path.GetDirectoryName(path)!, Path.GetFileName(path),
                TestContext.CancellationToken);
            Assert.AreEqual("source", file.Text);
            Assert.AreEqual("HEAD does not exist.", file.DiffError);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task OversizedSourceIsRejectedBeforeReadingOrDiffing()
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var stream = File.OpenWrite(path))
            {
                stream.SetLength(WorkspaceFiles.MaximumFileBytes + 1);
            }

            var service = new WorkspaceFiles((_, _, _, _) =>
                throw new AssertFailedException("Oversized source must not start a diff."));
            var error = await Assert.ThrowsExactlyAsync<IOException>(() =>
                service.OpenAsync(Path.GetDirectoryName(path)!, Path.GetFileName(path), TestContext.CancellationToken));
            StringAssert.Contains(error.Message, "2 MiB");
        }
        finally
        {
            File.Delete(path);
        }
    }

    public TestContext TestContext { get; set; } = null!;
}
