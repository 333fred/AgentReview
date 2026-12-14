using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CopilotWorkspaces.Core.Tests;

[TestClass]
public sealed class WorkspaceStoreTests
{
    [TestMethod]
    public async Task ReopeningPreservesSavedWorkspacesAndChangesWithoutTouchingCheckouts()
    {
        using var settings = new SettingsFixture();
        var path = Path.Combine(settings.Root, "config", "workspaces.json");
        var store = new WorkspaceStore(path);
        Assert.IsEmpty(await store.LoadAsync());

        var checkout = Directory.CreateDirectory(Path.Combine(settings.Root, "checkout")).FullName;
        var second = new SavedWorkspace(Path.Combine(settings.Root, "other"), "Other");
        var first = new SavedWorkspace(checkout, "First");
        await store.SaveAsync([first, second]);
        CollectionAssert.AreEqual(new[] { first, second }, await new WorkspaceStore(path).LoadAsync());

        var renamed = second with { Name = "Renamed" };
        await store.SaveAsync([renamed]);
        CollectionAssert.AreEqual(new[] { renamed }, await new WorkspaceStore(path).LoadAsync());
        Assert.IsTrue(Directory.Exists(checkout));
    }

    [TestMethod]
    public async Task MalformedSettingsDoNotAppearToBeAnEmptyList()
    {
        using var settings = new SettingsFixture();
        var path = Path.Combine(settings.Root, "workspaces.json");
        await File.WriteAllTextAsync(path, """[{"Directory":"relative-path","Name":"Checkout"}]""",
            TestContext.CancellationToken);

        await Assert.ThrowsExactlyAsync<JsonException>(() => new WorkspaceStore(path).LoadAsync());
    }

    public TestContext TestContext { get; set; } = null!;
}

file sealed class SettingsFixture : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("workspace-store-").FullName;

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
