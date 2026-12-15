using System.Text.Json;
using System.Text.Json.Nodes;

namespace CopilotWorkspaces.Core;

internal sealed class RoslynHighlighting(LspWorkspaceClient client, string workspaceRoot, string[] tokenTypes)
    : IAsyncDisposable
{
    public static async Task<RoslynHighlighting> OpenAsync(string workspaceRoot, CancellationToken token)
    {
        workspaceRoot = Path.GetFullPath(workspaceRoot);
        var client = new LspWorkspaceClient(workspaceRoot, "roslyn-language-server",
            ["--stdio", "--autoLoadProjects", "--telemetryLevel", "off", "--logLevel", "Warning"]);
        try
        {
            var uri = new Uri(Path.EndsInDirectorySeparator(workspaceRoot)
                ? workspaceRoot : workspaceRoot + Path.DirectorySeparatorChar).AbsoluteUri;
            var options = new JsonObject
            {
                ["rootUri"] = uri,
                ["workspaceFolders"] = new JsonArray(new JsonObject { ["uri"] = uri, ["name"] = "Workspace" }),
                ["capabilities"] = JsonNode.Parse("""
                    {"workspace":{"workspaceFolders":true},"textDocument":{"semanticTokens":{
                        "requests":{"range":true},"tokenTypes":[],"tokenModifiers":[],"formats":["relative"]
                    }}}
                    """),
            };
            var result = await client.RequestAsync("initialize", options, token).ConfigureAwait(false);
            if (!result.GetProperty("capabilities").TryGetProperty("semanticTokensProvider", out var semantic))
            {
                throw new CommandException("Roslyn Language Server does not advertise semantic highlighting.");
            }

            var types = semantic.GetProperty("legend").GetProperty("tokenTypes").EnumerateArray()
                .Select(value => value.GetString() ?? "").ToArray();
            await client.NotifyAsync("initialized", new JsonObject(), token).ConfigureAwait(false);
            await client.WaitForNotificationAsync("workspace/projectInitializationComplete", token).ConfigureAwait(false);
            return new(client, workspaceRoot, types);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<IReadOnlyDictionary<int, List<SyntaxSpan>>> HighlightAsync(
        string path, string source, CancellationToken token)
    {
        var file = Path.GetFullPath(path, workspaceRoot);
        var relative = Path.GetRelativePath(workspaceRoot, file);
        if (Path.IsPathRooted(relative) || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The document is outside the LSP workspace.");
        }

        var uri = new Uri(file).AbsoluteUri;
        await client.NotifyAsync("textDocument/didOpen", new JsonObject
        {
            ["textDocument"] = new JsonObject
            {
                ["uri"] = uri, ["languageId"] = "csharp", ["version"] = 1, ["text"] = source,
            },
        }, token).ConfigureAwait(false);
        var lines = source.Split('\n');
        var result = await client.RequestAsync("textDocument/semanticTokens/range", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri },
            ["range"] = new JsonObject
            {
                ["start"] = new JsonObject { ["line"] = 0, ["character"] = 0 },
                ["end"] = new JsonObject { ["line"] = lines.Length - 1, ["character"] = lines[^1].Length },
            },
        }, token).ConfigureAwait(false);
        await client.NotifyAsync("textDocument/didClose", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri },
        }, token).ConfigureAwait(false);
        if (result.ValueKind == JsonValueKind.Null)
        {
            return new Dictionary<int, List<SyntaxSpan>>();
        }

        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("Roslyn returned an invalid semantic token response.");
        }

        return Decode(data.EnumerateArray().Select(value =>
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var item)
                ? item : throw new JsonException("Roslyn returned an invalid semantic token value.")).ToArray(), tokenTypes);
    }

    internal static IReadOnlyDictionary<int, List<SyntaxSpan>> Decode(int[] values, string[] tokenTypes)
    {
        if (values.Length % 5 != 0)
        {
            throw new InvalidDataException("Roslyn returned an incomplete semantic token.");
        }

        var results = new Dictionary<int, List<SyntaxSpan>>();
        var line = 0;
        var column = 0;
        for (var i = 0; i < values.Length; i += 5)
        {
            line += values[i];
            column = values[i] == 0 ? column + values[i + 1] : values[i + 1];
            if (values[i + 3] >= 0 && values[i + 3] < tokenTypes.Length
                && SyntaxHighlighting.Classify(tokenTypes[values[i + 3]]) is { } kind)
            {
                SyntaxHighlighting.Add(results, line, new(column, values[i + 2], kind));
            }
        }

        return results;
    }

    public ValueTask DisposeAsync() => client.DisposeAsync();
}
