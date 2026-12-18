using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CopilotWorkspaces.Core.Language;

/// <param name="Command">The lens's command, or null until it's resolved.</param>
public sealed record CodeLensInfo(TextRange Range, string? Title, JsonElement? Command, JsonElement Raw);

/// <param name="Kind">1 for a type, 2 for a parameter name, or 0 when the server doesn't say.</param>
public sealed record InlayHintInfo(TextPoint Position, string Label, int Kind, bool PaddingLeft, bool PaddingRight);

/// <summary>A call or type hierarchy item: a symbol, where it's declared, and the server's data for asking about it.</summary>
public sealed record HierarchyItem(string Name, int Kind, string? Detail, string? Path, string Uri, TextRange Range,
    TextRange SelectionRange, JsonElement Raw);

/// <param name="Ranges">Where the calls are: in the caller for incoming calls, and in the item asked about for outgoing ones.</param>
public sealed record HierarchyCall(HierarchyItem Item, IReadOnlyList<TextRange> Ranges);

/// <summary>Code lenses, inlay hints, call and type hierarchies, and formatting.</summary>
internal static partial class LanguageFeatures
{
    public static async Task<IReadOnlyList<CodeLensInfo>> CodeLensesAsync(LanguageWorkspace workspace, string path,
        CancellationToken token)
    {
        var result = await workspace.RequestDocumentAsync(path, "textDocument/codeLens", [], token).ConfigureAwait(false);
        return ParseCodeLenses(result);
    }

    /// <summary>Fills in a lens's command when the server sends it on request.</summary>
    public static async Task<CodeLensInfo> ResolveCodeLensAsync(LanguageWorkspace workspace, CodeLensInfo lens,
        CancellationToken token)
    {
        if (lens.Command is not null || !ProviderFlag(workspace, "codeLensProvider", "resolveProvider"))
            return lens;
        var result = await workspace.RequestAsync("codeLens/resolve", JsonNode.Parse(lens.Raw.GetRawText())!.AsObject(), token)
            .ConfigureAwait(false);
        return ParseCodeLens(result) ?? lens;
    }

    public static async Task<IReadOnlyList<InlayHintInfo>> InlayHintsAsync(LanguageWorkspace workspace, string path,
        TextRange range, CancellationToken token)
    {
        var result = await workspace.RequestDocumentAsync(path, "textDocument/inlayHint",
            new JsonObject { ["range"] = ToJson(range) }, token).ConfigureAwait(false);
        return ParseInlayHints(result);
    }

    /// <summary>The symbols at a position a call hierarchy (<paramref name="calls"/>) or type hierarchy starts from.</summary>
    public static async Task<IReadOnlyList<HierarchyItem>> PrepareHierarchyAsync(LanguageWorkspace workspace, string path,
        TextPoint at, bool calls, CancellationToken token)
    {
        var method = calls ? "textDocument/prepareCallHierarchy" : "textDocument/prepareTypeHierarchy";
        return ParseHierarchyItems(await workspace.RequestDocumentAsync(path, method, At(at), token).ConfigureAwait(false));
    }

    /// <summary>Who calls an item (<paramref name="incoming"/>), or what it calls.</summary>
    public static async Task<IReadOnlyList<HierarchyCall>> CallsAsync(LanguageWorkspace workspace, HierarchyItem item,
        bool incoming, CancellationToken token)
    {
        var result = await workspace.RequestAsync(incoming ? "callHierarchy/incomingCalls" : "callHierarchy/outgoingCalls",
            new JsonObject { ["item"] = JsonNode.Parse(item.Raw.GetRawText()) }, token).ConfigureAwait(false);
        return ParseCalls(result, incoming);
    }

    /// <summary>An item's base types and interfaces (<paramref name="supertypes"/>), or the types deriving from it.</summary>
    public static async Task<IReadOnlyList<HierarchyItem>> TypesAsync(LanguageWorkspace workspace, HierarchyItem item,
        bool supertypes, CancellationToken token)
    {
        var result = await workspace.RequestAsync(supertypes ? "typeHierarchy/supertypes" : "typeHierarchy/subtypes",
            new JsonObject { ["item"] = JsonNode.Parse(item.Raw.GetRawText()) }, token).ConfigureAwait(false);
        return ParseHierarchyItems(result);
    }

    public static async Task<IReadOnlyList<TextChange>> FormatRangeAsync(LanguageWorkspace workspace, string path,
        TextRange range, int tabSize, bool insertSpaces, CancellationToken token)
    {
        var result = await workspace.RequestDocumentAsync(path, "textDocument/rangeFormatting", new JsonObject
        {
            ["range"] = ToJson(range),
            ["options"] = FormattingOptions(tabSize, insertSpaces),
        }, token).ConfigureAwait(false);
        return ParseTextEdits(result);
    }

    /// <summary>The edits typing <paramref name="typed"/> at <paramref name="at"/> calls for, such as indenting a closed block.</summary>
    public static async Task<IReadOnlyList<TextChange>> FormatOnTypeAsync(LanguageWorkspace workspace, string path,
        TextPoint at, string typed, int tabSize, bool insertSpaces, CancellationToken token)
    {
        var parameters = At(at);
        parameters["ch"] = typed;
        parameters["options"] = FormattingOptions(tabSize, insertSpaces);
        var result = await workspace.RequestDocumentAsync(path, "textDocument/onTypeFormatting", parameters, token).ConfigureAwait(false);
        return ParseTextEdits(result);
    }

    /// <summary>The characters whose typing the server formats after.</summary>
    public static string[] OnTypeFormattingTriggers(LanguageWorkspace workspace)
    {
        if (!workspace.Capabilities.TryGetProperty("documentOnTypeFormattingProvider", out var provider)
            || String(provider, "firstTriggerCharacter") is not { } first)
            return [];
        return [first, .. Strings(workspace, "documentOnTypeFormattingProvider", "moreTriggerCharacter")];
    }

    private static JsonObject FormattingOptions(int tabSize, bool insertSpaces) => new()
    {
        ["tabSize"] = tabSize,
        ["insertSpaces"] = insertSpaces,
        ["trimTrailingWhitespace"] = true,
        ["insertFinalNewline"] = true,
    };

    private static bool ProviderFlag(LanguageWorkspace workspace, string provider, string flag) =>
        workspace.Capabilities.TryGetProperty(provider, out var value) && value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty(flag, out var set) && set.ValueKind == JsonValueKind.True;

    internal static IReadOnlyList<CodeLensInfo> ParseCodeLenses(JsonElement result)
    {
        var lenses = new List<CodeLensInfo>();
        if (result.ValueKind != JsonValueKind.Array)
            return lenses;
        foreach (var item in result.EnumerateArray())
        {
            if (ParseCodeLens(item) is { } lens)
                lenses.Add(lens);
        }

        return lenses;
    }

    private static CodeLensInfo? ParseCodeLens(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || ReadRange(item, "range") is not { } range)
            return null;
        if (item.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.Object
            && String(command, "title") is { } title)
            return new(range, title, command.Clone(), item.Clone());
        return new(range, null, null, item.Clone());
    }

    internal static IReadOnlyList<InlayHintInfo> ParseInlayHints(JsonElement result)
    {
        var hints = new List<InlayHintInfo>();
        if (result.ValueKind != JsonValueKind.Array)
            return hints;
        foreach (var item in result.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || ReadPoint(item, "position") is not { } position
                || !item.TryGetProperty("label", out var label))
                continue;
            var text = label.ValueKind switch
            {
                JsonValueKind.String => label.GetString(),
                JsonValueKind.Array => string.Concat(label.EnumerateArray().Select(part => String(part, "value"))),
                _ => null,
            };
            if (string.IsNullOrEmpty(text))
                continue;
            hints.Add(new(position, text.ReplaceLineEndings(" "), Int(item, "kind") ?? 0, Flag(item, "paddingLeft"),
                Flag(item, "paddingRight")));
        }

        return [.. hints.OrderBy(hint => hint.Position)];

        static bool Flag(JsonElement item, string property) =>
            item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;
    }

    internal static IReadOnlyList<HierarchyItem> ParseHierarchyItems(JsonElement result)
    {
        var items = new List<HierarchyItem>();
        if (result.ValueKind != JsonValueKind.Array)
            return items;
        foreach (var item in result.EnumerateArray())
        {
            if (ParseHierarchyItem(item) is { } parsed)
                items.Add(parsed);
        }

        return items;
    }

    private static HierarchyItem? ParseHierarchyItem(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || String(item, "name") is not { } name || String(item, "uri") is not { } uri
            || ReadRange(item, "range") is not { } range)
            return null;
        return new(name, Int(item, "kind") ?? 0, String(item, "detail"), FileUris.ToPath(uri), uri, range,
            ReadRange(item, "selectionRange") ?? range, item.Clone());
    }

    internal static IReadOnlyList<HierarchyCall> ParseCalls(JsonElement result, bool incoming)
    {
        var calls = new List<HierarchyCall>();
        if (result.ValueKind != JsonValueKind.Array)
            return calls;
        foreach (var call in result.EnumerateArray())
        {
            if (call.ValueKind != JsonValueKind.Object || !call.TryGetProperty(incoming ? "from" : "to", out var item)
                || ParseHierarchyItem(item) is not { } parsed)
                continue;
            var ranges = new List<TextRange>();
            if (call.TryGetProperty("fromRanges", out var fromRanges) && fromRanges.ValueKind == JsonValueKind.Array)
            {
                foreach (var range in fromRanges.EnumerateArray())
                {
                    if (ReadRange(range) is { } read)
                        ranges.Add(read);
                }
            }

            calls.Add(new(parsed, ranges));
        }

        return calls;
    }
}

/// <summary>A tabstop or placeholder in an inserted snippet, by its offset in the snippet's text.</summary>
/// <param name="Index">Its number; 0 is where the caret ends.</param>
public readonly record struct SnippetStop(int Index, int Start, int Length);

/// <summary>
/// An LSP snippet's text and its tabstops, in the order Tab visits them: by number, with <c>$0</c> last. A stop whose
/// number repeats is a mirror of the first, which takes its text when the caret leaves it.
/// </summary>
public sealed record Snippet(string Text, IReadOnlyList<SnippetStop> Stops)
{
    /// <summary>For each stop, the index in <see cref="Stops"/> of the placeholder it's inside, or -1.</summary>
    public IReadOnlyList<int> Parents { get; init; } = [];

    /// <summary>For each stop, where it comes in the snippet's text, which orders stops at the same offset.</summary>
    public IReadOnlyList<int> Sequence { get; init; } = [];

    /// <summary>
    /// Reads LSP snippet syntax: <c>$1</c>, <c>${1}</c>, <c>${1:placeholder}</c> (which can nest), <c>${1|a,b|}</c>
    /// (the first choice), and variables, which insert their default or name. Text that isn't valid syntax is literal.
    /// </summary>
    public static Snippet Parse(string snippet)
    {
        var text = new StringBuilder(snippet.Length);
        var read = new StopList();
        var index = 0;
        ParseUntil(snippet, ref index, text, read, terminator: null);
        FillMirrors(text, read);
        var stops = read.Items;
        if (!stops.Any(stop => stop.Index == 0))
            read.Add(new(0, text.Length, 0));
        var order = Enumerable.Range(0, stops.Count)
            .OrderBy(i => stops[i].Index == 0 ? int.MaxValue : stops[i].Index).ThenBy(i => i).ToList();
        var position = new int[stops.Count];
        for (var i = 0; i < order.Count; i++)
            position[order[i]] = i;
        return new(text.ToString(), [.. order.Select(i => stops[i])])
        {
            Parents = [.. order.Select(i => read.Parent(i) is >= 0 and var parent ? position[parent] : -1)],
            Sequence = order,
        };
    }

    /// <summary>Gives each empty repeat of a numbered placeholder its text, from the last back so offsets stay true.</summary>
    private static void FillMirrors(StringBuilder text, StopList read)
    {
        var stops = read.Items;
        var placeholders = new Dictionary<int, string>();
        foreach (var stop in stops.Where(stop => stop.Length > 0))
            placeholders.TryAdd(stop.Index, text.ToString(stop.Start, stop.Length));
        var mirrors = Enumerable.Range(0, stops.Count)
            .Where(i => stops[i].Length == 0 && placeholders.ContainsKey(stops[i].Index))
            .OrderByDescending(i => stops[i].Start).ToList();
        foreach (var mirror in mirrors)
        {
            var (at, fill) = (stops[mirror].Start, placeholders[stops[mirror].Index]);
            text.Insert(at, fill);
            for (var i = 0; i < stops.Count; i++)
            {
                var stop = stops[i];
                if (i == mirror)
                    stops[i] = stop with { Length = fill.Length };
                else if (read.Within(mirror, i))
                    stops[i] = stop with { Length = stop.Length + fill.Length };
                else if (stop.Start > at || stop.Start == at && i > mirror)
                    stops[i] = stop with { Start = stop.Start + fill.Length };
            }
        }
    }

    /// <summary>Stops as they're read, with the placeholder each is inside, if any.</summary>
    private sealed class StopList
    {
        public List<SnippetStop> Items { get; } = [];
        private readonly List<int> _parents = [];

        public void Add(SnippetStop stop)
        {
            Items.Add(stop);
            _parents.Add(-1);
        }

        /// <summary>Adds stops read on their own into this list at an offset, inside a placeholder this list has, if given.</summary>
        public void AddRange(StopList inner, int offset, int parent = -1)
        {
            var first = Items.Count;
            for (var i = 0; i < inner.Items.Count; i++)
            {
                Items.Add(inner.Items[i] with { Start = inner.Items[i].Start + offset });
                _parents.Add(inner._parents[i] < 0 ? parent : first + inner._parents[i]);
            }
        }

        public int Parent(int stop) => _parents[stop];

        public bool Within(int stop, int placeholder)
        {
            for (var parent = _parents[stop]; parent >= 0; parent = _parents[parent])
            {
                if (parent == placeholder)
                    return true;
            }

            return false;
        }
    }

    private static void ParseUntil(string snippet, ref int index, StringBuilder text, StopList stops, char? terminator)
    {
        while (index < snippet.Length)
        {
            var character = snippet[index];
            if (character == terminator)
                return;
            if (character == '\\' && index + 1 < snippet.Length && snippet[index + 1] is '$' or '}' or '\\')
            {
                text.Append(snippet[index + 1]);
                index += 2;
                continue;
            }

            if (character == '$' && TryParseElement(snippet, ref index, text, stops))
                continue;
            text.Append(character);
            index++;
        }
    }

    private static bool TryParseElement(string snippet, ref int index, StringBuilder text, StopList stops)
    {
        var start = index + 1;
        if (start < snippet.Length && char.IsAsciiDigit(snippet[start]))
        {
            var end = start;
            while (end < snippet.Length && char.IsAsciiDigit(snippet[end]))
                end++;
            stops.Add(new(Number(snippet[start..end]), text.Length, 0));
            index = end;
            return true;
        }

        if (start < snippet.Length && IsNameStart(snippet[start]))
        {
            var end = start;
            while (end < snippet.Length && IsNameCharacter(snippet[end]))
                end++;
            text.Append(snippet, start, end - start);
            index = end;
            return true;
        }

        if (start >= snippet.Length || snippet[start] != '{')
            return false;
        var cursor = start + 1;
        if (cursor < snippet.Length && char.IsAsciiDigit(snippet[cursor]))
        {
            var end = cursor;
            while (end < snippet.Length && char.IsAsciiDigit(snippet[end]))
                end++;
            var number = Number(snippet[cursor..end]);
            if (end >= snippet.Length)
                return false;
            switch (snippet[end])
            {
                case '}':
                    stops.Add(new(number, text.Length, 0));
                    index = end + 1;
                    return true;
                case ':':
                {
                    var placeholder = new StringBuilder();
                    var nested = new StopList();
                    var inner = end + 1;
                    ParseUntil(snippet, ref inner, placeholder, nested, '}');
                    if (inner >= snippet.Length)
                        return false;
                    var offset = text.Length;
                    var parent = stops.Items.Count;
                    stops.Add(new(number, offset, placeholder.Length));
                    stops.AddRange(nested, offset, parent);
                    text.Append(placeholder);
                    index = inner + 1;
                    return true;
                }
                case '|':
                {
                    var choices = new List<string>();
                    var choice = new StringBuilder();
                    var inner = end + 1;
                    for (; inner < snippet.Length && snippet[inner] != '|'; inner++)
                    {
                        if (snippet[inner] == '\\' && inner + 1 < snippet.Length && snippet[inner + 1] is ',' or '|' or '\\' or '$' or '}')
                            choice.Append(snippet[++inner]);
                        else if (snippet[inner] == ',')
                        {
                            choices.Add(choice.ToString());
                            choice.Clear();
                        }
                        else
                            choice.Append(snippet[inner]);
                    }

                    if (inner + 1 >= snippet.Length || snippet[inner + 1] != '}')
                        return false;
                    choices.Add(choice.ToString());
                    stops.Add(new(number, text.Length, choices[0].Length));
                    text.Append(choices[0]);
                    index = inner + 2;
                    return true;
                }
                default:
                    return false;
            }
        }

        if (cursor < snippet.Length && IsNameStart(snippet[cursor]))
        {
            var end = cursor;
            while (end < snippet.Length && IsNameCharacter(snippet[end]))
                end++;
            if (end >= snippet.Length)
                return false;
            var name = snippet[cursor..end];
            if (snippet[end] == '}')
            {
                text.Append(name);
                index = end + 1;
                return true;
            }

            if (snippet[end] == ':')
            {
                var inner = end + 1;
                var fallback = new StringBuilder();
                var nested = new StopList();
                ParseUntil(snippet, ref inner, fallback, nested, '}');
                if (inner >= snippet.Length)
                    return false;
                stops.AddRange(nested, text.Length);
                text.Append(fallback);
                index = inner + 1;
                return true;
            }

            if (snippet[end] == '/')
            {
                // A transform reshapes a variable's value, and with no value there's nothing to insert.
                var close = snippet.IndexOf('}', end);
                if (close < 0)
                    return false;
                index = close + 1;
                return true;
            }
        }

        return false;
    }

    private static int Number(string digits) => int.TryParse(digits, out var number) ? number : int.MaxValue - 1;

    private static bool IsNameStart(char character) => char.IsAsciiLetter(character) || character == '_';

    private static bool IsNameCharacter(char character) => char.IsAsciiLetterOrDigit(character) || character == '_';
}
