using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CopilotWorkspaces.Core.Tests;

[TestClass]
public sealed class SessionCatalogTests
{
    [TestMethod]
    public async Task ListsSessionsFromTheCheckoutAndItsWorktreesNewestAndRunningFirst()
    {
        var state = Directory.CreateTempSubdirectory("session-state-").FullName;
        try
        {
            Write(state, "old", """
                id: old
                cwd: /repo/src
                git_root: /repo
                branch: main
                name: 'It''s quoted: yes'
                updated_at: 2026-01-01T00:00:00.000Z
                """);
            Write(state, "tree", """
                id: tree
                cwd: /trees/feature
                git_root: /trees/feature
                name: |-
                  First line of a block
                  second line
                updated_at: 2026-03-01T00:00:00.000Z
                """);
            Write(state, "running", """
                id: running
                cwd: /repo
                summary: "Double \"quoted\" summary"
                updated_at: 2025-01-01T00:00:00.000Z
                """);
            File.WriteAllText(Path.Combine(state, "running", "inuse.4242.lock"), "");
            Write(state, "sibling", """
                id: sibling
                cwd: /repo-other
                git_root: /repo-other
                name: Unrelated prefix match
                """);
            Write(state, "nameless", """
                id: 12345678-abcd
                cwd: /repo
                name: null
                """);

            var catalog = new SessionCatalog(state, pid => pid == 4242);
            var sessions = await catalog.ListAsync(["/repo", "/trees/feature"], TestContext.CancellationToken);

            CollectionAssert.AreEqual(
                new[] { "Double \"quoted\" summary", "First line of a block", "It's quoted: yes", "Session 12345678" },
                sessions.Select(session => session.Title).ToArray());
            Assert.IsTrue(sessions[0].IsActive);
            Assert.IsFalse(sessions[1].IsActive);
            Assert.AreEqual("main", sessions[2].Branch);
        }
        finally
        {
            Directory.Delete(state, recursive: true);
        }
    }

    [TestMethod]
    public async Task MissingStateDirectoryHasNoSessions()
    {
        var catalog = new SessionCatalog(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        Assert.IsEmpty(await catalog.ListAsync(["/repo"], TestContext.CancellationToken));
    }

    private static void Write(string state, string id, string yaml)
    {
        Directory.CreateDirectory(Path.Combine(state, id));
        File.WriteAllText(Path.Combine(state, id, "workspace.yaml"), yaml);
    }

    public TestContext TestContext { get; set; } = null!;
}
