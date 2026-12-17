namespace CopilotWorkspaces.Core.Tests;

[TestClass]
public sealed class CheckoutPathsTests
{
    [TestMethod]
    public async Task ReadsOnlyFilesInsideTheCheckout()
    {
        var root = Directory.CreateTempSubdirectory("checkout-test-").FullName;
        var outside = Directory.CreateTempSubdirectory("checkout-outside-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "src"));
            await File.WriteAllTextAsync(Path.Combine(root, "src", "A.cs"), "class A;", TestContext.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "secret", TestContext.CancellationToken);

            Assert.AreEqual("class A;", await CheckoutPaths.ReadTextAsync(root, "src/A.cs", 100, TestContext.CancellationToken));
            Assert.IsNull(CheckoutPaths.Resolve(root, "../" + Path.GetFileName(outside) + "/secret.txt"));
            await Assert.ThrowsExactlyAsync<IOException>(() =>
                CheckoutPaths.ReadTextAsync(root, "src/A.cs", 4, TestContext.CancellationToken));

            try
            {
                Directory.CreateSymbolicLink(Path.Combine(root, "linked"), outside);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Assert.Inconclusive("This machine doesn't allow creating symbolic links.");
            }

            Assert.IsNull(CheckoutPaths.Resolve(root, "linked/secret.txt"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    public TestContext TestContext { get; set; } = null!;
}