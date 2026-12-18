using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotWorkspaces.Core.Language;
using CopilotWorkspaces.Core.Text;

namespace CopilotWorkspaces.Core.Tests;

[TestClass]
public sealed class LanguageWorkspaceTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "language-workspace");

    [TestMethod]
    public async Task IncrementalChangesKeepTheServersTextEqualToTheBuffer()
    {
        await using var server = new FakeServer();
        await using var workspace = server.Workspace(incremental: true);
        var document = new VersionedDocument("class A\r\n{\r\n    int x;\r\n}\r\n");
        workspace.Open("A.cs", "csharp", document.Current);
        document.Changed += edit => workspace.Change("A.cs", edit);

        document.Insert(document.Text.IndexOf("int", StringComparison.Ordinal), "static ");
        document.Insert(document.Text.IndexOf('}', StringComparison.Ordinal), "    void M() { }\n");
        document.Replace(document.Text.IndexOf('{', StringComparison.Ordinal), document.Text.IndexOf("void", StringComparison.Ordinal) - document.Text.IndexOf('{', StringComparison.Ordinal), "{ ");
        document.Insert(document.Text.IndexOf('\n', StringComparison.Ordinal), "x");
        document.Insert(document.Text.IndexOf('\r', StringComparison.Ordinal) + 1, "y");
        document.Undo();
        document.Undo();
        document.Redo();

        await workspace.RequestAsync("test/sync", null, CancellationToken.None);
        var uri = workspace.DocumentUri("A.cs");
        Assert.AreEqual(document.Text, server.Text(uri));
        var versions = server.Received.Where(m => m.Method is "textDocument/didOpen" or "textDocument/didChange")
            .Select(m => m.Params!["textDocument"]!["version"]!.GetValue<int>()).ToArray();
        CollectionAssert.AreEqual(versions.Order().ToArray(), versions);
        Assert.AreEqual(versions.Length, versions.Distinct().Count());
        Assert.IsTrue(server.Received.Any(m => m.Method == "textDocument/didChange" && m.Params!["contentChanges"]![0]!["range"] is not null));
    }

    [TestMethod]
    public async Task FullSyncSendsTheWholeTextAndSaveAndCloseFollowEdits()
    {
        await using var server = new FakeServer();
        await using var workspace = server.Workspace(incremental: false);
        var document = new VersionedDocument("a\nb\n");
        workspace.Open("B.cs", "csharp", document.Current);
        document.Changed += edit => workspace.Change("B.cs", edit);
        document.Insert(2, "c\n");
        workspace.Save("B.cs", document.Current);
        workspace.Close("B.cs");
        workspace.Change("B.cs", new DocumentEdit(document.CaptureSnapshot(), 0, "", ""));

        await workspace.RequestAsync("test/sync", null, CancellationToken.None);
        CollectionAssert.AreEqual(
            new[] { "textDocument/didOpen", "textDocument/didChange", "textDocument/didSave", "textDocument/didClose", "test/sync" },
            server.Received.Select(m => m.Method).ToArray());
        Assert.AreEqual("a\nc\nb\n", server.Received[1].Params!["contentChanges"]![0]!["text"]!.GetValue<string>());
        Assert.AreEqual("a\nc\nb\n", server.Received[2].Params!["text"]!.GetValue<string>());
        Assert.IsFalse(workspace.IsOpen("B.cs"));
    }

    [TestMethod]
    public async Task RequestsForOtherTextOpenItOnlyForTheRequestAndNeverReplaceABuffer()
    {
        await using var server = new FakeServer();
        await using var workspace = server.Workspace(incremental: true);
        var uri = workspace.DocumentUri("C.cs");

        var transient = await workspace.RequestTextAsync("C.cs", "csharp", "old", "test/text", new JsonObject(), CancellationToken.None);
        Assert.AreEqual("old", transient!.Value.GetString());
        Assert.IsFalse(workspace.IsOpen("C.cs"));

        workspace.Open("C.cs", "csharp", new TextSnapshot("new"));
        Assert.IsNull(await workspace.RequestTextAsync("C.cs", "csharp", "old", "test/text", new JsonObject(), CancellationToken.None));
        var buffered = await workspace.RequestTextAsync("C.cs", "csharp", "new", "test/text", new JsonObject(), CancellationToken.None);
        Assert.AreEqual("new", buffered!.Value.GetString());

        CollectionAssert.AreEqual(
            new[] { "textDocument/didOpen", "test/text", "textDocument/didClose", "textDocument/didOpen", "test/text" },
            server.Received.Select(m => m.Method).ToArray());
        Assert.AreEqual("new", server.Text(uri));
    }

    [TestMethod]
    public void DocumentsOutsideTheRootAreRefused()
    {
        using var input = new MemoryStream();
        Assert.ThrowsExactly<InvalidDataException>(() =>
            new LanguageWorkspace(new LanguageServerConnection(Stream.Null, input, "file:///"), Root,
                JsonDocument.Parse("{}").RootElement, Task.CompletedTask).DocumentUri(Path.Combine("..", "x.cs")));
    }

    [TestMethod]
    public async Task ConfigurationIsReadByDottedSections()
    {
        using var input = new MemoryStream();
        await using var connection = new LanguageServerConnection(Stream.Null, input, "file:///")
        {
            Settings = JsonNode.Parse(LanguageServerDefinition.Roslyn.Settings!)!.AsObject(),
        };
        Assert.IsTrue(connection.Setting("csharp|inlay_hints.dotnet_enable_inlay_hints_for_parameters")!.GetValue<bool>());
        Assert.IsTrue(connection.Setting("csharp|code_lens")!["dotnet_enable_references_code_lens"]!.GetValue<bool>());
        Assert.IsNull(connection.Setting("csharp|inlay_hints.missing"));
        Assert.IsNull(connection.Setting("other.section"));
    }

    private sealed record Message(string Method, JsonNode? Params);

    /// <summary>A server that keeps the text it was sent and answers <c>test/text</c> with a document's text.</summary>
    private sealed class FakeServer : IAsyncDisposable
    {
        private readonly AnonymousPipeServerStream _toServer = new(PipeDirection.In);
        private readonly AnonymousPipeServerStream _toClient = new(PipeDirection.Out);
        private readonly AnonymousPipeClientStream _clientWrites;
        private readonly AnonymousPipeClientStream _clientReads;
        private readonly ConcurrentDictionary<string, string> _texts = new();
        private readonly Task _loop;

        public FakeServer()
        {
            _clientWrites = new(PipeDirection.Out, _toServer.ClientSafePipeHandle);
            _clientReads = new(PipeDirection.In, _toClient.ClientSafePipeHandle);
            _loop = Task.Run(LoopAsync);
        }

        public List<Message> Received { get; } = [];

        public string Text(string uri) => _texts[uri];

        public LanguageWorkspace Workspace(bool incremental)
        {
            var sync = incremental ? 2 : 1;
            var capabilities = JsonDocument.Parse(
                "{\"textDocumentSync\":{\"openClose\":true,\"change\":" + sync + ",\"save\":{\"includeText\":true}}}");
            return new LanguageWorkspace(new LanguageServerConnection(_clientWrites, _clientReads, new Uri(Root).AbsoluteUri),
                Root, capabilities.RootElement, Task.CompletedTask);
        }

        private async Task LoopAsync()
        {
            while (await ReadAsync() is { } message)
            {
                var method = message["method"]!.GetValue<string>();
                var parameters = message["params"];
                lock (Received)
                    Received.Add(new(method, parameters?.DeepClone()));
                var uri = parameters?["textDocument"]?["uri"]?.GetValue<string>();
                switch (method)
                {
                    case "textDocument/didOpen":
                        _texts[uri!] = parameters!["textDocument"]!["text"]!.GetValue<string>();
                        break;
                    case "textDocument/didChange":
                        foreach (var change in parameters!["contentChanges"]!.AsArray())
                            _texts[uri!] = Apply(_texts[uri!], change!);
                        break;
                    case "textDocument/didClose":
                        _texts.TryRemove(uri!, out _);
                        break;
                }

                if (message["id"] is { } id)
                {
                    JsonNode? result = method == "test/text" ? JsonValue.Create(_texts[uri!]) : null;
                    await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result });
                }
            }
        }

        private static string Apply(string text, JsonNode change)
        {
            if (change["range"] is not { } range)
                return change["text"]!.GetValue<string>();
            var snapshot = new TextSnapshot(text);
            int Offset(JsonNode position) => snapshot.GetLineByNumber(position["line"]!.GetValue<int>() + 1).Offset
                + position["character"]!.GetValue<int>();
            var start = Offset(range["start"]!);
            return text[..start] + change["text"]!.GetValue<string>() + text[Offset(range["end"]!)..];
        }

        private async Task<JsonNode?> ReadAsync()
        {
            var header = new StringBuilder();
            var one = new byte[1];
            while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await _toServer.ReadAsync(one) == 0)
                    return null;
                header.Append((char)one[0]);
            }

            var length = int.Parse(header.ToString().Split("Content-Length:")[1].Split("\r\n")[0].Trim(), System.Globalization.CultureInfo.InvariantCulture);
            var payload = new byte[length];
            await _toServer.ReadExactlyAsync(payload);
            return JsonNode.Parse(payload);
        }

        private async Task WriteAsync(JsonNode message)
        {
            var payload = Encoding.UTF8.GetBytes(message.ToJsonString());
            await _toClient.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n"));
            await _toClient.WriteAsync(payload);
            await _toClient.FlushAsync();
        }

        public async ValueTask DisposeAsync()
        {
            _clientWrites.Dispose();
            await _loop;
            _toClient.Dispose();
            _clientReads.Dispose();
            _toServer.Dispose();
        }
    }
}
