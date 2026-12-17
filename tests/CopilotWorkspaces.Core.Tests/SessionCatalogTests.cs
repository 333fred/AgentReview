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
                repository: example/parser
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
                host_type: ado
                repository: example/parser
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
            Assert.AreEqual("example/parser", sessions[2].Repository);
            Assert.IsNull(sessions[0].Repository, "Only GitHub repositories are recorded.");

            var pinned = await catalog.ListAsync(["/repo"], TestContext.CancellationToken, new HashSet<string> { "sibling" });
            CollectionAssert.Contains(pinned.Select(session => session.Id).ToArray(), "sibling",
                "Pinned sessions are listed wherever they ran.");
            CollectionAssert.DoesNotContain(pinned.Select(session => session.Id).ToArray(), "tree");

            var discovered = await catalog.ListAsync(null, TestContext.CancellationToken);
            CollectionAssert.Contains(discovered.Select(session => session.Id).ToArray(), "sibling",
                "The chat picker can discover sessions outside the workspace checkout.");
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

    [TestMethod]
    public async Task TranscriptReadsToolTextAndExplicitThinkingSummariesWithoutRawReasoning()
    {
        var state = Directory.CreateTempSubdirectory("session-transcript-").FullName;
        try
        {
            Write(state, "session", "id: session\ncwd: /repo");
            var token = TestContext.CancellationToken;
            await File.WriteAllTextAsync(Path.Combine(state, "session", "events.jsonl"), """
                {"type":"user.message","data":{"content":"Show me code","transformedContent":"Internal context"}}
                {"type":"assistant.message","timestamp":"2026-01-01T10:00:00Z","data":{"content":"I'll check.","reasoningText":"private reasoning","toolRequests":[{"name":"read"}]}}
                {"type":"tool.execution_start","data":{"toolCallId":"1","toolName":"read","toolTitle":"Read source","arguments":{"path":"private path"}}}
                {"type":"tool.execution_start","data":{"toolCallId":"2","toolName":"build"}}
                {"type":"tool.execution_start","data":{"toolCallId":"child","toolName":"child","parentToolCallId":"1"}}
                {"type":"assistant.message","data":{"parentToolCallId":"tool","content":"nested agent"}}
                {"type":"tool.execution_complete","data":{"toolCallId":"2","success":false,"error":{"message":"Build failed"},"result":{"contents":[{"type":"text","text":"Build output"},{"type":"image","data":"base64"}]}}}
                {"type":"assistant.message","data":{"content":"```cs\nint answer = 42;\n```","reasoningText":"more private reasoning","reasoningBlocks":{"blocks":[{"summary":[{"type":"summary_text","text":"Checked the example."}],"content":[{"type":"reasoning_text","text":"not a summary"}]}]}}}
                {"type":"tool.execution_complete","data":{"toolCallId":"1","success":true,"result":{"content":"Read source","detailedContent":"int answer = 42;"}}}
                {"type":"user.message","data":{"content":"Thanks"}}
                {"type":"assistant.message","data":{"content":"","reasoningOpaque":"opaque"}}
                {"type":"tool.execution_start","data":{"toolCallId":"3","toolName":"check"}}
                """, token);
            var catalog = new SessionCatalog(state);
            var sessions = await catalog.ListAsync(["/repo"], token);

            var entries = await catalog.ReadTranscriptAsync(sessions.Single(), token);

            CollectionAssert.AreEqual(new SessionEntry[]
            {
                new SessionMessage(false, "Show me code"),
                new SessionThinking(new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero), "Checked the example."),
                new SessionMessage(true, "I'll check."),
                new SessionTool("Read source", true, "read", "int answer = 42;"),
                new SessionTool("build", false, "build", "Build failed\n\nBuild output"),
                new SessionMessage(true, "```cs\nint answer = 42;\n```"),
                new SessionMessage(false, "Thanks"),
                new SessionThinking(),
                new SessionTool("check", Name: "check"),
            }, entries.ToArray());
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                catalog.ReadTranscriptAsync(sessions.Single() with { Id = "../session" }, token));
        }
        finally
        {
            Directory.Delete(state, recursive: true);
        }
    }

    private static void Write(string state, string id, string yaml)
    {
        Directory.CreateDirectory(Path.Combine(state, id));
        File.WriteAllText(Path.Combine(state, id, "workspace.yaml"), yaml);
    }

    public TestContext TestContext { get; set; } = null!;
}
