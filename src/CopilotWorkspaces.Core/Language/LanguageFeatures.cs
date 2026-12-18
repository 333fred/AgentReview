using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CopilotWorkspaces.Core.Language;

/// <summary>A zero-based line and UTF-16 character, as LSP positions are.</summary>
public readonly record struct TextPoint(int Line, int Character) : IComparable<TextPoint>
{
    public int CompareTo(TextPoint other) => Line != other.Line ? Line.CompareTo(other.Line) : Character.CompareTo(other.Character);
}

public readonly record struct TextRange(TextPoint Start, TextPoint End)
{
    public bool Contains(TextPoint point) => Start.CompareTo(point) <= 0 && point.CompareTo(End) <= 0;
}

/// <summary>A place in a file; <see cref="Path"/> is null for documents without a file, such as generated ones.</summary>
public sealed record CodeLocation(string? Path, string Uri, TextRange Range);

public sealed record TextChange(TextRange Range, string NewText);

/// <summary>Edits to files by full path, in the order the server gave them.</summary>
public sealed record WorkspaceChanges(IReadOnlyList<(string Path, IReadOnlyList<TextChange> Edits)> Files)
{
    public static WorkspaceChanges Empty { get; } = new([]);

    /// <summary>The document version each file's edits were made against, for files the server named one for.</summary>
    public IReadOnlyDictionary<string, int> Versions { get; init; } = new Dictionary<string, int>();
}

public sealed record HoverInfo(string Markdown, TextRange? Range);

public sealed record CompletionEntry(
    string Label, string? Detail, string? Description, int Kind, string FilterText, string SortText, string InsertText,
    TextChange? Edit, IReadOnlyList<TextChange> AdditionalEdits, string? Documentation, bool Preselect, JsonElement Raw)
{
    /// <summary>Whether the inserted text is a snippet, with tabstops and placeholders, rather than plain text.</summary>
    public bool IsSnippet { get; init; }

    /// <summary>A command to run after inserting the item, such as Roslyn's edits too large for the item itself.</summary>
    public JsonElement? Command { get; init; }
}

/// <summary>
/// Roslyn's <c>roslyn.client.completionComplexEdit</c>: an edit, made after the item's own, that rewrites more than the
/// word typed, such as an override's whole member, and the offset the caret goes to in the result, or -1.
/// </summary>
public sealed record ComplexCompletionEdit(TextChange Edit, bool IsSnippet, int CaretOffset);

public sealed record CompletionResult(IReadOnlyList<CompletionEntry> Items, bool IsIncomplete);

/// <param name="Parameters">Each parameter's start and length in <see cref="Label"/>.</param>
public sealed record SignatureEntry(string Label, string? Documentation, IReadOnlyList<(int Start, int Length)> Parameters,
    int ActiveParameter);

public sealed record SignatureHelpInfo(IReadOnlyList<SignatureEntry> Signatures, int ActiveSignature);

public sealed record DocumentSymbolInfo(string Name, int Kind, string? Detail, TextRange Range, TextRange SelectionRange,
    IReadOnlyList<DocumentSymbolInfo> Children);

public sealed record WorkspaceSymbolInfo(string Name, int Kind, string? Container, CodeLocation Location);

/// <param name="Severity">1 error, 2 warning, 3 information, 4 hint.</param>
public sealed record DiagnosticInfo(TextRange Range, int Severity, string Message, string? Code, string? Source, JsonElement Raw);

public sealed record CodeActionInfo(string Title, string? Kind, bool IsPreferred, string? Disabled, JsonElement Raw);

/// <summary>
/// Typed LSP requests over a <see cref="LanguageWorkspace"/>. Results are parsed leniently: shapes a server may send
/// in place of each other, such as locations and location links, read alike, and malformed parts are skipped.
/// </summary>
internal static partial class LanguageFeatures
{
    public static bool Supports(LanguageWorkspace workspace, string provider) =>
        workspace.Capabilities.TryGetProperty(provider, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.Object;

    public static async Task<HoverInfo?> HoverAsync(LanguageWorkspace workspace, string path, TextPoint at, CancellationToken token)
    {
        var result = await workspace.RequestDocumentAsync(path, "textDocument/hover", At(at), token).ConfigureAwait(false);
        return ParseHover(result);
    }

    public static async Task<CompletionResult> CompletionAsync(LanguageWorkspace workspace, string path, TextPoint at,
        string? triggerCharacter, CancellationToken token)
    {
        var parameters = At(at);
        parameters["context"] = triggerCharacter is null
            ? new JsonObject { ["triggerKind"] = 1 }
            : new JsonObject { ["triggerKind"] = 2, ["triggerCharacter"] = triggerCharacter };
        var result = await workspace.RequestDocumentAsync(path, "textDocument/completion", parameters, token).ConfigureAwait(false);
        return ParseCompletion(result);
    }

    public static async Task<CompletionEntry> ResolveCompletionAsync(LanguageWorkspace workspace, CompletionEntry entry,
        CancellationToken token)
    {
        if (!workspace.Capabilities.TryGetProperty("completionProvider", out var provider) || provider.ValueKind != JsonValueKind.Object
            || !provider.TryGetProperty("resolveProvider", out var resolve) || resolve.ValueKind != JsonValueKind.True)
            return entry;
        var result = await workspace.RequestAsync("completionItem/resolve", JsonNode.Parse(entry.Raw.GetRawText())!.AsObject(), token)
            .ConfigureAwait(false);
        return result.ValueKind == JsonValueKind.Object ? ParseCompletionItem(result) ?? entry : entry;
    }

    public static string[] CompletionTriggers(LanguageWorkspace workspace) => Strings(workspace, "completionProvider", "triggerCharacters");

    public static string[] SignatureTriggers(LanguageWorkspace workspace) =>
        [.. Strings(workspace, "signatureHelpProvider", "triggerCharacters"), .. Strings(workspace, "signatureHelpProvider", "retriggerCharacters")];

    public static async Task<SignatureHelpInfo?> SignatureHelpAsync(LanguageWorkspace workspace, string path, TextPoint at,
        string? triggerCharacter, bool retrigger, CancellationToken token)
    {
        var parameters = At(at);
        parameters["context"] = new JsonObject
        {
            ["triggerKind"] = triggerCharacter is null ? 1 : 2,
            ["triggerCharacter"] = triggerCharacter,
            ["isRetrigger"] = retrigger,
        };
        var result = await workspace.RequestDocumentAsync(path, "textDocument/signatureHelp", parameters, token).ConfigureAwait(false);
        return ParseSignatureHelp(result);
    }

    /// <summary>
    /// Definitions, declarations, type definitions, implementations, or references, by method name such as
    /// <c>textDocument/definition</c>.
    /// </summary>
    public static async Task<IReadOnlyList<CodeLocation>> LocationsAsync(LanguageWorkspace workspace, string path, TextPoint at,
        string method, CancellationToken token)
    {
        var parameters = At(at);
        if (method == "textDocument/references")
            parameters["context"] = new JsonObject { ["includeDeclaration"] = true };
        var result = await workspace.RequestDocumentAsync(path, method, parameters, token).ConfigureAwait(false);
        return ParseLocations(result);
    }

    public static async Task<IReadOnlyList<(TextRange Range, int Kind)>> DocumentHighlightsAsync(LanguageWorkspace workspace,
        string path, TextPoint at, CancellationToken token)
    {
        var result = await workspace.RequestDocumentAsync(path, "textDocument/documentHighlight", At(at), token).ConfigureAwait(false);
        var highlights = new List<(TextRange, int)>();
        if (result.ValueKind != JsonValueKind.Array)
            return highlights;
        foreach (var item in result.EnumerateArray())
        {
            if (ReadRange(item, "range") is { } range)
                highlights.Add((range, Int(item, "kind") ?? 1));
        }

        return highlights;
    }

    public static async Task<IReadOnlyList<DocumentSymbolInfo>> DocumentSymbolsAsync(LanguageWorkspace workspace, string path,
        CancellationToken token)
    {
        var result = await workspace.RequestDocumentAsync(path, "textDocument/documentSymbol", [], token).ConfigureAwait(false);
        return ParseDocumentSymbols(result);
    }

    public static async Task<IReadOnlyList<WorkspaceSymbolInfo>> WorkspaceSymbolsAsync(LanguageWorkspace workspace, string query,
        CancellationToken token)
    {
        var result = await workspace.RequestAsync("workspace/symbol", new JsonObject { ["query"] = query }, token).ConfigureAwait(false);
        return ParseWorkspaceSymbols(result);
    }

    /// <summary>Pulls a document's diagnostics, or returns null when the server only publishes them.</summary>
    public static async Task<IReadOnlyList<DiagnosticInfo>?> DiagnosticsAsync(LanguageWorkspace workspace, string path,
        CancellationToken token)
    {
        if (!Supports(workspace, "diagnosticProvider"))
            return null;
        var result = await workspace.RequestDocumentAsync(path, "textDocument/diagnostic", [], token).ConfigureAwait(false);
        return result.ValueKind == JsonValueKind.Object && result.TryGetProperty("items", out var items) ? ParseDiagnostics(items) : [];
    }

    public static async Task<IReadOnlyList<CodeActionInfo>> CodeActionsAsync(LanguageWorkspace workspace, string path,
        TextRange range, IReadOnlyList<DiagnosticInfo> diagnostics, CancellationToken token)
    {
        var parameters = new JsonObject
        {
            ["range"] = ToJson(range),
            ["context"] = new JsonObject
            {
                ["diagnostics"] = new JsonArray([.. diagnostics.Select(diagnostic => JsonNode.Parse(diagnostic.Raw.GetRawText()))]),
                ["triggerKind"] = 1,
            },
        };
        var result = await workspace.RequestDocumentAsync(path, "textDocument/codeAction", parameters, token).ConfigureAwait(false);
        return ParseCodeActions(result);
    }

    /// <summary>Fills in an action's edit when the server sends it on request.</summary>
    public static async Task<CodeActionInfo> ResolveCodeActionAsync(LanguageWorkspace workspace, CodeActionInfo action,
        CancellationToken token)
    {
        if (action.Raw.TryGetProperty("edit", out _) || !workspace.Capabilities.TryGetProperty("codeActionProvider", out var provider)
            || provider.ValueKind != JsonValueKind.Object || !provider.TryGetProperty("resolveProvider", out var resolve)
            || resolve.ValueKind != JsonValueKind.True || !action.Raw.TryGetProperty("data", out _))
            return action;
        var result = await workspace.RequestAsync("codeAction/resolve", JsonNode.Parse(action.Raw.GetRawText())!.AsObject(), token)
            .ConfigureAwait(false);
        return result.ValueKind == JsonValueKind.Object ? ParseCodeAction(result) ?? action : action;
    }

    public static Task<JsonElement> ExecuteCommandAsync(LanguageWorkspace workspace, JsonElement command, CancellationToken token)
    {
        var parameters = new JsonObject { ["command"] = String(command, "command") };
        if (command.TryGetProperty("arguments", out var arguments))
            parameters["arguments"] = JsonNode.Parse(arguments.GetRawText());
        return workspace.RequestAsync("workspace/executeCommand", parameters, token);
    }

    /// <summary>The range and current name a rename would change, or null when nothing at the position can be renamed.</summary>
    public static async Task<(TextRange Range, string? Placeholder)?> PrepareRenameAsync(LanguageWorkspace workspace,
        string path, TextPoint at, CancellationToken token)
    {
        if (!workspace.Capabilities.TryGetProperty("renameProvider", out var provider) || provider.ValueKind != JsonValueKind.Object
            || !provider.TryGetProperty("prepareProvider", out var prepare) || prepare.ValueKind != JsonValueKind.True)
            return (new TextRange(at, at), null);
        var result = await workspace.RequestDocumentAsync(path, "textDocument/prepareRename", At(at), token).ConfigureAwait(false);
        if (result.ValueKind != JsonValueKind.Object)
            return null;
        if (ReadRange(result, "range") is { } range)
            return (range, String(result, "placeholder"));
        return ReadRange(result) is { } bare ? (bare, null) : (new TextRange(at, at), null);
    }

    public static async Task<WorkspaceChanges> RenameAsync(LanguageWorkspace workspace, string path, TextPoint at, string newName,
        CancellationToken token)
    {
        var parameters = At(at);
        parameters["newName"] = newName;
        var result = await workspace.RequestDocumentAsync(path, "textDocument/rename", parameters, token).ConfigureAwait(false);
        return ParseWorkspaceEdit(result);
    }

    public static async Task<IReadOnlyList<TextChange>> FormatAsync(LanguageWorkspace workspace, string path, int tabSize,
        bool insertSpaces, CancellationToken token)
    {
        var result = await workspace.RequestDocumentAsync(path, "textDocument/formatting", new JsonObject
        {
            ["options"] = new JsonObject { ["tabSize"] = tabSize, ["insertSpaces"] = insertSpaces },
        }, token).ConfigureAwait(false);
        return ParseTextEdits(result);
    }

    private static JsonObject At(TextPoint at) => new() { ["position"] = LanguageWorkspace.Position(at.Line, at.Character) };

    internal static JsonObject ToJson(TextRange range) => LanguageWorkspace.Range((range.Start.Line, range.Start.Character),
        (range.End.Line, range.End.Character));

    internal static HoverInfo? ParseHover(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("contents", out var contents))
            return null;
        var text = Markup(contents);
        return string.IsNullOrWhiteSpace(text) ? null : new(text.Trim(), ReadRange(result, "range"));
    }

    /// <summary>Reads <c>MarkupContent</c>, a <c>MarkedString</c>, or an array of them, as Markdown.</summary>
    internal static string Markup(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return value.GetString() ?? "";
            case JsonValueKind.Array:
                return string.Join("\n\n---\n\n", value.EnumerateArray().Select(Markup).Where(part => part.Length > 0));
            case JsonValueKind.Object:
                var text = String(value, "value") ?? "";
                if (String(value, "kind") == "plaintext")
                    return text;
                // A MarkedString object is a code block in the given language.
                return String(value, "language") is { } language ? $"```{language}\n{text}\n```" : text;
            default:
                return "";
        }
    }

    internal static CompletionResult ParseCompletion(JsonElement result)
    {
        var incomplete = false;
        var items = result;
        if (result.ValueKind == JsonValueKind.Object)
        {
            incomplete = result.TryGetProperty("isIncomplete", out var flag) && flag.ValueKind == JsonValueKind.True;
            if (!result.TryGetProperty("items", out items))
                return new([], incomplete);
        }

        if (items.ValueKind != JsonValueKind.Array)
            return new([], incomplete);
        var entries = new List<CompletionEntry>(items.GetArrayLength());
        foreach (var item in items.EnumerateArray())
        {
            if (ParseCompletionItem(item) is { } entry)
                entries.Add(entry);
        }

        return new(entries, incomplete);
    }

    private static CompletionEntry? ParseCompletionItem(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || String(item, "label") is not { } label)
            return null;
        TextChange? edit = null;
        if (item.TryGetProperty("textEdit", out var textEdit) && textEdit.ValueKind == JsonValueKind.Object)
        {
            // An InsertReplaceEdit offers two ranges; replacing is what accepting with Tab or Enter means here.
            var range = ReadRange(textEdit, "range") ?? ReadRange(textEdit, "replace") ?? ReadRange(textEdit, "insert");
            if (range is { } editRange && String(textEdit, "newText") is { } newText)
                edit = new(editRange, newText);
        }

        string? detail = String(item, "detail"), description = null;
        if (item.TryGetProperty("labelDetails", out var details) && details.ValueKind == JsonValueKind.Object)
        {
            description = String(details, "description");
            if (String(details, "detail") is { } labelDetail)
                label += labelDetail;
        }

        var documentation = item.TryGetProperty("documentation", out var docs) ? Markup(docs) : null;
        var additional = item.TryGetProperty("additionalTextEdits", out var extra) ? ParseTextEdits(extra) : [];
        var plain = String(item, "label")!;
        return new(label, detail, description, Int(item, "kind") ?? 0, String(item, "filterText") ?? plain,
            String(item, "sortText") ?? plain, String(item, "insertText") ?? plain, edit, additional,
            string.IsNullOrWhiteSpace(documentation) ? null : documentation,
            item.TryGetProperty("preselect", out var preselect) && preselect.ValueKind == JsonValueKind.True, item.Clone())
        {
            IsSnippet = Int(item, "insertTextFormat") == 2,
            Command = item.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.Object ? command.Clone() : null,
        };
    }

    /// <summary>Reads Roslyn's complex completion edit from an item's command, whose arguments are the document, the edit, whether it's a snippet, and the caret offset.</summary>
    public static ComplexCompletionEdit? ParseComplexEdit(JsonElement command)
    {
        if (String(command, "command") != "roslyn.client.completionComplexEdit" || !command.TryGetProperty("arguments", out var arguments)
            || arguments.ValueKind != JsonValueKind.Array || arguments.GetArrayLength() < 2)
            return null;
        var edit = arguments[1];
        if (ReadRange(edit, "range") is not { } range || String(edit, "newText") is not { } text)
            return null;
        var snippet = arguments.GetArrayLength() > 2 && arguments[2].ValueKind == JsonValueKind.True;
        var caret = arguments.GetArrayLength() > 3 && arguments[3].ValueKind == JsonValueKind.Number && arguments[3].TryGetInt32(out var offset) ? offset : -1;
        return new(new(range, text), snippet, caret);
    }

    internal static SignatureHelpInfo? ParseSignatureHelp(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("signatures", out var signatures)
            || signatures.ValueKind != JsonValueKind.Array || signatures.GetArrayLength() == 0)
            return null;
        var activeParameter = Int(result, "activeParameter") ?? 0;
        var entries = new List<SignatureEntry>();
        foreach (var signature in signatures.EnumerateArray())
        {
            if (String(signature, "label") is not { } label)
                continue;
            var parameters = new List<(int, int)>();
            if (signature.TryGetProperty("parameters", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                var searchFrom = 0;
                foreach (var parameter in list.EnumerateArray())
                {
                    if (!parameter.TryGetProperty("label", out var name))
                        continue;
                    if (name.ValueKind == JsonValueKind.Array && name.GetArrayLength() == 2
                        && name[0].TryGetInt32(out var start) && name[1].TryGetInt32(out var end) && start >= 0 && end <= label.Length && end >= start)
                    {
                        parameters.Add((start, end - start));
                    }
                    else if (name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 } text
                        && label.IndexOf(text, searchFrom, StringComparison.Ordinal) is var index and >= 0)
                    {
                        parameters.Add((index, text.Length));
                        searchFrom = index + text.Length;
                    }
                }
            }

            var documentation = signature.TryGetProperty("documentation", out var docs) ? Markup(docs) : null;
            entries.Add(new(label, string.IsNullOrWhiteSpace(documentation) ? null : documentation, parameters,
                Int(signature, "activeParameter") ?? activeParameter));
        }

        return entries.Count == 0 ? null : new(entries, Math.Clamp(Int(result, "activeSignature") ?? 0, 0, entries.Count - 1));
    }

    internal static IReadOnlyList<CodeLocation> ParseLocations(JsonElement result)
    {
        var locations = new List<CodeLocation>();
        if (result.ValueKind == JsonValueKind.Object)
        {
            if (ParseLocation(result) is { } single)
                locations.Add(single);
            return locations;
        }

        if (result.ValueKind != JsonValueKind.Array)
            return locations;
        foreach (var item in result.EnumerateArray())
        {
            if (ParseLocation(item) is { } location && !locations.Contains(location))
                locations.Add(location);
        }

        return locations;
    }

    /// <summary>Reads a <c>Location</c> or a <c>LocationLink</c>, which points at its target's name.</summary>
    private static CodeLocation? ParseLocation(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
            return null;
        if (String(item, "targetUri") is { } targetUri)
            return (ReadRange(item, "targetSelectionRange") ?? ReadRange(item, "targetRange")) is { } target
                ? new(FileUris.ToPath(targetUri), targetUri, target) : null;
        return String(item, "uri") is { } uri && ReadRange(item, "range") is { } range ? new(FileUris.ToPath(uri), uri, range) : null;
    }

    internal static IReadOnlyList<DocumentSymbolInfo> ParseDocumentSymbols(JsonElement result)
    {
        var symbols = new List<DocumentSymbolInfo>();
        if (result.ValueKind != JsonValueKind.Array)
            return symbols;
        foreach (var item in result.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || String(item, "name") is not { } name)
                continue;
            if (ReadRange(item, "range") is { } range)
            {
                var children = item.TryGetProperty("children", out var nested) ? ParseDocumentSymbols(nested) : [];
                symbols.Add(new(name, Int(item, "kind") ?? 0, String(item, "detail"), range,
                    ReadRange(item, "selectionRange") ?? range, children));
            }
            else if (item.TryGetProperty("location", out var location) && ReadRange(location, "range") is { } flat)
            {
                // Flat SymbolInformation has no hierarchy or name range; the symbol starts its range.
                symbols.Add(new(name, Int(item, "kind") ?? 0, String(item, "containerName"), flat, new(flat.Start, flat.Start), []));
            }
        }

        return symbols;
    }

    internal static IReadOnlyList<WorkspaceSymbolInfo> ParseWorkspaceSymbols(JsonElement result)
    {
        var symbols = new List<WorkspaceSymbolInfo>();
        if (result.ValueKind != JsonValueKind.Array)
            return symbols;
        foreach (var item in result.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || String(item, "name") is not { } name
                || !item.TryGetProperty("location", out var location) || String(location, "uri") is not { } uri)
                continue;
            var range = ReadRange(location, "range") ?? default;
            symbols.Add(new(name, Int(item, "kind") ?? 0, String(item, "containerName"), new(FileUris.ToPath(uri), uri, range)));
        }

        return symbols;
    }

    internal static IReadOnlyList<DiagnosticInfo> ParseDiagnostics(JsonElement items)
    {
        var diagnostics = new List<DiagnosticInfo>();
        if (items.ValueKind != JsonValueKind.Array)
            return diagnostics;
        foreach (var item in items.EnumerateArray())
        {
            if (ReadRange(item, "range") is not { } range || String(item, "message") is not { } message)
                continue;
            string? code = null;
            if (item.TryGetProperty("code", out var value))
                code = value.ValueKind == JsonValueKind.Number ? value.GetRawText() : value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            diagnostics.Add(new(range, Int(item, "severity") ?? 1, message, code, String(item, "source"), item.Clone()));
        }

        return diagnostics;
    }

    /// <summary>Reads <c>textDocument/publishDiagnostics</c>: the file's path, the version they're for if given, and its diagnostics.</summary>
    internal static (string? Path, int? Version, IReadOnlyList<DiagnosticInfo> Diagnostics) ParsePublishedDiagnostics(JsonElement parameters) =>
        parameters.ValueKind == JsonValueKind.Object && String(parameters, "uri") is { } uri
            ? (FileUris.ToPath(uri), Int(parameters, "version"),
                parameters.TryGetProperty("diagnostics", out var items) ? ParseDiagnostics(items) : [])
            : (null, null, []);

    internal static IReadOnlyList<CodeActionInfo> ParseCodeActions(JsonElement result)
    {
        var actions = new List<CodeActionInfo>();
        if (result.ValueKind != JsonValueKind.Array)
            return actions;
        foreach (var item in result.EnumerateArray())
        {
            if (ParseCodeAction(item) is { } action)
                actions.Add(action);
        }

        return actions;
    }

    /// <summary>Reads a <c>CodeAction</c>, or a bare <c>Command</c>, which runs as an action with no edit.</summary>
    internal static CodeActionInfo? ParseCodeAction(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || String(item, "title") is not { } title)
            return null;
        var disabled = item.TryGetProperty("disabled", out var reason) && reason.ValueKind == JsonValueKind.Object
            ? String(reason, "reason") ?? "Disabled" : null;
        return new(title, String(item, "kind"), item.TryGetProperty("isPreferred", out var preferred)
            && preferred.ValueKind == JsonValueKind.True, disabled, item.Clone());
    }

    /// <summary>The command an action runs after its edit, if any: its own, or the action itself when it's a bare command.</summary>
    internal static JsonElement? ActionCommand(CodeActionInfo action)
    {
        if (action.Raw.TryGetProperty("command", out var command))
        {
            if (command.ValueKind == JsonValueKind.Object)
                return command;
            if (command.ValueKind == JsonValueKind.String)
                return action.Raw;
        }

        return null;
    }

    internal static WorkspaceChanges ActionEdit(CodeActionInfo action) =>
        action.Raw.TryGetProperty("edit", out var edit) ? ParseWorkspaceEdit(edit) : WorkspaceChanges.Empty;

    /// <summary>
    /// Reads a <c>WorkspaceEdit</c>'s text edits, from <c>documentChanges</c> or <c>changes</c>. File operations
    /// aren't supported and malformed edits can't be followed, so an edit with any is refused rather than applied in part.
    /// </summary>
    internal static WorkspaceChanges ParseWorkspaceEdit(JsonElement edit)
    {
        if (edit.ValueKind != JsonValueKind.Object)
            return WorkspaceChanges.Empty;
        var files = new List<(string, IReadOnlyList<TextChange>)>();
        var versions = new Dictionary<string, int>(StringComparer.Ordinal);
        if (edit.TryGetProperty("documentChanges", out var documentChanges) && documentChanges.ValueKind == JsonValueKind.Array)
        {
            foreach (var change in documentChanges.EnumerateArray())
            {
                if (change.ValueKind != JsonValueKind.Object)
                    continue;
                if (String(change, "kind") is { } kind)
                    throw new InvalidDataException($"The change would {kind} a file, which isn't supported.");
                if (!change.TryGetProperty("textDocument", out var document) || String(document, "uri") is not { } uri)
                    continue;
                var path = FileUris.ToPath(uri) ?? throw new InvalidDataException($"Can't edit {uri}.");
                if (Int(document, "version") is { } version)
                    versions[path] = version;
                files.Add((path, change.TryGetProperty("edits", out var edits) ? ParseTextEdits(edits, strict: true) : []));
            }

            return new(files) { Versions = versions };
        }

        if (edit.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Object)
        {
            foreach (var file in changes.EnumerateObject())
            {
                var path = FileUris.ToPath(file.Name) ?? throw new InvalidDataException($"Can't edit {file.Name}.");
                files.Add((path, ParseTextEdits(file.Value, strict: true)));
            }
        }

        return new(files);
    }

    /// <param name="strict">Whether a malformed edit throws, rather than being skipped.</param>
    internal static IReadOnlyList<TextChange> ParseTextEdits(JsonElement edits, bool strict = false)
    {
        var result = new List<TextChange>();
        if (edits.ValueKind != JsonValueKind.Array)
            return strict ? throw new InvalidDataException("The language server sent malformed edits.") : result;
        foreach (var edit in edits.EnumerateArray())
        {
            if (ReadRange(edit, "range") is { } range && String(edit, "newText") is { } text)
                result.Add(new(range, text));
            else if (strict)
                throw new InvalidDataException("The language server sent a malformed edit.");
        }

        return result;
    }

    /// <summary>
    /// Applies non-overlapping LSP edits to <paramref name="text"/>, all against the original text as LSP requires,
    /// returning the new text. Throws when edits overlap or fall outside the text.
    /// </summary>
    internal static string ApplyEdits(string text, IReadOnlyList<TextChange> edits)
    {
        var builder = new StringBuilder(text.Length);
        var copied = 0;
        foreach (var (start, end, newText) in EditSpans(text, edits))
        {
            builder.Append(text, copied, start - copied).Append(newText);
            copied = end;
        }

        return builder.Append(text, copied, text.Length - copied).ToString();
    }

    /// <summary>
    /// Where LSP edits fall in <paramref name="text"/>, as offsets in order, so a buffer can apply them from the last.
    /// Throws when edits overlap or fall outside the text.
    /// </summary>
    internal static IReadOnlyList<(int Start, int End, string NewText)> EditSpans(string text, IReadOnlyList<TextChange> edits)
    {
        var starts = LineStarts(text);
        var spans = edits.Select((edit, order) => (Start: Offset(edit.Range.Start), End: Offset(edit.Range.End), edit.NewText, order))
            .OrderBy(span => span.Start).ThenBy(span => span.order).ToList();
        var previous = 0;
        foreach (var (start, end, _, _) in spans)
        {
            if (start < previous || end < start)
                throw new InvalidDataException("The language server sent overlapping edits.");
            previous = end;
        }

        return [.. spans.Select(span => (span.Start, span.End, span.NewText))];

        int Offset(TextPoint point)
        {
            if (point.Line < 0 || point.Line >= starts.Count)
                return point.Line >= starts.Count && point.Character == 0 ? text.Length
                    : throw new InvalidDataException("The language server sent an edit outside the file.");
            var lineEnd = point.Line + 1 < starts.Count ? starts[point.Line + 1] - 1 : text.Length;
            if (lineEnd > starts[point.Line] && text[lineEnd - 1] == '\r')
                lineEnd--;
            return Math.Min(starts[point.Line] + Math.Max(0, point.Character), lineEnd);
        }
    }

    /// <summary>
    /// The choices of an action that groups others, as Roslyn does for related fixes: its command asks the client to
    /// offer them, rather than running anything itself.
    /// </summary>
    internal static IReadOnlyList<CodeActionInfo> NestedActions(CodeActionInfo action)
    {
        if (ActionCommand(action) is not { } command || String(command, "command") != "roslyn.client.nestedCodeAction"
            || !command.TryGetProperty("arguments", out var arguments) || arguments.ValueKind != JsonValueKind.Array
            || arguments.GetArrayLength() == 0 || arguments[0].ValueKind != JsonValueKind.Object
            || !arguments[0].TryGetProperty("NestedCodeActions", out var nested))
            return [];
        return ParseCodeActions(nested);
    }

    /// <summary>
    /// Completions that match what's been typed, best first: those whose filter text starts with it, then other fuzzy
    /// matches, each in the server's order.
    /// </summary>
    internal static List<CompletionEntry> FilterCompletions(IReadOnlyList<CompletionEntry> items, string typed)
    {
        if (typed.Length == 0)
            return [.. items.OrderBy(item => item.SortText, StringComparer.Ordinal)];
        var query = Search.FuzzyQuery.Parse(typed);
        var matches = new List<(CompletionEntry Item, int Rank, int Score)>();
        foreach (var item in items)
        {
            if (item.FilterText.StartsWith(typed, StringComparison.Ordinal))
                matches.Add((item, 0, 0));
            else if (item.FilterText.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
                matches.Add((item, 1, 0));
            else if (Search.FuzzyMatcher.TryMatch(query, item.FilterText, out var score))
                matches.Add((item, 2, -score));
        }

        return [.. matches.OrderBy(match => match.Rank).ThenBy(match => match.Score)
            .ThenBy(match => match.Item.SortText, StringComparer.Ordinal).Select(match => match.Item)];
    }

    internal static List<int> LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var index = text.IndexOf('\n'); index >= 0; index = text.IndexOf('\n', index + 1))
            starts.Add(index + 1);
        return starts;
    }

    internal static TextRange? ReadRange(JsonElement item, string property) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(property, out var range) ? ReadRange(range) : null;

    private static TextRange? ReadRange(JsonElement range) =>
        range.ValueKind == JsonValueKind.Object && ReadPoint(range, "start") is { } start && ReadPoint(range, "end") is { } end
            ? new(start, end) : null;

    private static TextPoint? ReadPoint(JsonElement item, string property) =>
        item.TryGetProperty(property, out var point) && point.ValueKind == JsonValueKind.Object
        && Int(point, "line") is { } line && Int(point, "character") is { } character ? new(line, character) : null;

    private static string? String(JsonElement item, string property) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static int? Int(JsonElement item, string property) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number) ? number : null;

    private static string[] Strings(LanguageWorkspace workspace, string provider, string property) =>
        workspace.Capabilities.TryGetProperty(provider, out var value) && value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!)]
            : [];
}
