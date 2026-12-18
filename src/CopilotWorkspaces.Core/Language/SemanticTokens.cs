using System.Text.Json;
using System.Text.Json.Nodes;

namespace CopilotWorkspaces.Core.Language;

/// <summary>Semantic highlighting from <c>textDocument/semanticTokens</c>, as syntax spans by zero-based line.</summary>
internal static class SemanticTokens
{
    /// <summary>
    /// Classifies <paramref name="text"/> as the text of <paramref name="path"/>, or returns null when the file's open
    /// buffer has other text.
    /// </summary>
    public static async Task<IReadOnlyDictionary<int, List<SyntaxSpan>>?> RequestAsync(
        LanguageWorkspace workspace, string path, string languageId, string text, CancellationToken token)
    {
        if (!workspace.Capabilities.TryGetProperty("semanticTokensProvider", out var provider)
            || provider.ValueKind != JsonValueKind.Object
            || !provider.TryGetProperty("legend", out var legend) || legend.ValueKind != JsonValueKind.Object
            || !legend.TryGetProperty("tokenTypes", out var types) || types.ValueKind != JsonValueKind.Array)
            throw new CommandException("The language server doesn't provide semantic tokens.");

        var tokenTypes = types.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String ? value.GetString()! : "").ToArray();
        var range = provider.TryGetProperty("range", out var supportsRange) && supportsRange.ValueKind is JsonValueKind.True or JsonValueKind.Object;
        var result = await workspace.RequestTextAsync(path, languageId, text,
            range ? "textDocument/semanticTokens/range" : "textDocument/semanticTokens/full",
            range ? new JsonObject { ["range"] = LanguageWorkspace.WholeRange(text) } : [], token).ConfigureAwait(false);
        if (result is not { } response)
            return null;
        if (response.ValueKind == JsonValueKind.Null)
            return new Dictionary<int, List<SyntaxSpan>>();
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
            throw new JsonException("The language server returned invalid semantic tokens.");

        return Decode(data.EnumerateArray().Select(value =>
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var item)
                ? item : throw new JsonException("The language server returned an invalid semantic token.")).ToArray(), tokenTypes);
    }

    internal static IReadOnlyDictionary<int, List<SyntaxSpan>> Decode(int[] values, string[] tokenTypes)
    {
        if (values.Length % 5 != 0)
            throw new InvalidDataException("The language server returned an incomplete semantic token.");

        var results = new Dictionary<int, List<SyntaxSpan>>();
        var line = 0;
        var column = 0;
        for (var i = 0; i < values.Length; i += 5)
        {
            line += values[i];
            column = values[i] == 0 ? column + values[i + 1] : values[i + 1];
            if (values[i + 3] >= 0 && values[i + 3] < tokenTypes.Length
                && SyntaxHighlighting.ClassifyToken(tokenTypes[values[i + 3]]) is { } kind)
                SyntaxHighlighting.Add(results, line, new(column, values[i + 2], kind));
        }

        return results;
    }
}
