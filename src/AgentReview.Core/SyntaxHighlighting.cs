using System.Text;
using System.Xml;

namespace AgentReview.Core;

/// <summary>
/// The distinct styles code takes, following the base16-ocean palette as Neovim shows it: Tree-sitter captures and
/// Roslyn's semantic token types each map to the style Neovim gives them.
/// </summary>
internal enum SyntaxKind
{
    Comment,
    Keyword,
    /// <summary>Keywords that change control flow, which are bold.</summary>
    ControlKeyword,
    String,
    Number,
    Type,
    /// <summary>Structs and enums.</summary>
    ValueType,
    Function,
    /// <summary>Fields and properties, as Roslyn classifies them.</summary>
    Member,
    /// <summary>Constants and enum members, as Roslyn classifies them.</summary>
    Constant,
    /// <summary>Identifiers Tree-sitter classifies, which Neovim shows brighter than plain text.</summary>
    Variable,
    /// <summary>Escapes, regular expressions, and built-in values such as <c>null</c> and <c>this</c>.</summary>
    Special,
    /// <summary>Attributes and events.</summary>
    Attribute,
}

internal readonly record struct SyntaxSpan(int Start, int Length, SyntaxKind Kind);

internal static partial class SyntaxHighlighting
{
    // Tree-sitter 0.27 added --layout and --style; earlier versions, such as Ubuntu's 0.26, only write a whole
    // document with a table row per line. Once a CLI rejects the new options, the old ones are used from then on.
    private static volatile bool s_legacyHtml;

    /// <summary>The style of a semantic token type from a language server, or null for plain text.</summary>
    public static SyntaxKind? ClassifyToken(string type) => type switch
    {
        "comment" => SyntaxKind.Comment,
        _ when type.StartsWith("xmlDocComment", StringComparison.Ordinal) || type == "jsonComment" => SyntaxKind.Comment,
        "keyword" or "modifier" => SyntaxKind.Keyword,
        "controlKeyword" or "regexAnchor" => SyntaxKind.ControlKeyword,
        "string" or "stringVerbatim" or "jsonString" or "jsonText" or "jsonOperator" => SyntaxKind.String,
        "number" or "regexCharacterClass" or "jsonNumber" or "jsonKeyword" => SyntaxKind.Number,
        "type" or "class" or "interface" or "typeParameter" or "recordClass" or "delegate" => SyntaxKind.Type,
        "struct" or "enum" or "recordStruct" => SyntaxKind.ValueType,
        "function" or "method" or "extensionMethod" or "macro" or "operatorOverloaded"
            or "jsonPropertyName" or "jsonConstructorName" => SyntaxKind.Function,
        "property" or "field" => SyntaxKind.Member,
        "constant" or "enumMember" => SyntaxKind.Constant,
        "regexp" or "stringEscapeCharacter" or "regexComment" or "regexText" or "regexSelfEscapedCharacter"
            or "regexOtherEscape" => SyntaxKind.Special,
        "event" => SyntaxKind.Attribute,
        _ => null,
    };

    private static readonly HashSet<string> s_controlKeywords = new(StringComparer.Ordinal)
    {
        "if", "else", "switch", "case", "for", "foreach", "while", "do", "break", "continue",
        "return", "yield", "goto", "throw", "try", "catch", "finally",
    };

    /// <summary>
    /// The style of a Tree-sitter capture covering <paramref name="text"/>, or null for plain text. Grammars' own
    /// queries capture more coarsely than nvim-treesitter's, so a few captures are refined by their text to match.
    /// </summary>
    public static SyntaxKind? ClassifyCapture(string capture, ReadOnlySpan<char> text)
    {
        for (var name = capture; ; name = name[..name.LastIndexOf('.')])
        {
            switch (name)
            {
                case "comment":
                    return SyntaxKind.Comment;
                case "keyword.conditional" or "keyword.repeat" or "keyword.return" or "keyword.exception" or "label":
                    return SyntaxKind.ControlKeyword;
                case "keyword":
                    return text is "this" or "base" ? SyntaxKind.Special
                        : s_controlKeywords.Contains(text.ToString()) ? SyntaxKind.ControlKeyword
                        : SyntaxKind.Keyword;
                case "type.builtin":
                    return SyntaxKind.Keyword;
                case "type":
                    // C#'s dynamic parses as a type name, though Roslyn and Neovim show it as the keyword it is.
                    return text is "dynamic" ? SyntaxKind.Keyword : SyntaxKind.Type;
                case "tag":
                    return SyntaxKind.Type;
                case "string.escape" or "string.regexp" or "constructor" or "variable.builtin" or "function.builtin"
                    or "attribute.builtin" or "punctuation.special":
                    return SyntaxKind.Special;
                case "string" or "character.special":
                    return SyntaxKind.String;
                case "character" or "attribute":
                    return SyntaxKind.Attribute;
                case "constant.builtin":
                    return text is "null" ? SyntaxKind.Special : SyntaxKind.Number;
                case "number" or "boolean" or "constant":
                    return SyntaxKind.Number;
                case "function":
                    return SyntaxKind.Function;
                // Grammars' own queries call members "property", which nvim-treesitter calls variable.member.
                case "variable" or "property":
                    return SyntaxKind.Variable;
            }

            if (!name.Contains('.'))
                return null;
        }
    }

    /// <summary>Highlights C# and Visual Basic with Roslyn, and everything else with Tree-sitter.</summary>
    public static Task<IReadOnlyDictionary<int, List<SyntaxSpan>>> HighlightAsync(
        string path, string text, CancellationToken cancellationToken, RunCommand? run = null) =>
        RoslynHighlighting.Supports(path)
            ? Task.FromResult(RoslynHighlighting.Highlight(path, text, cancellationToken))
            : TreeSitterAsync(path, text, cancellationToken, run);

    private static readonly RunCommand s_processRun = CommandRunner.RunAsync;

    public static async Task<IReadOnlyDictionary<int, List<SyntaxSpan>>> TreeSitterAsync(
        string path, string text, CancellationToken cancellationToken, RunCommand? run = null)
    {
        var temp = Directory.CreateTempSubdirectory("agent-review-highlight-");
        var file = Path.Combine(temp.FullName, TreeSitterFileName(path));
        try
        {
            await File.WriteAllTextAsync(file, text, cancellationToken).ConfigureAwait(false);
            if (run is not null && run != s_processRun)
            {
                // Process-global CLI capability probing belongs only to the real tree-sitter binary.
                var markup = await run(temp.FullName, "tree-sitter",
                    ["highlight", "--html", "--layout", "fragment", "--style", "minimal", "--", file],
                    cancellationToken).ConfigureAwait(false);
                return ParseTreeSitterMarkup(markup, text);
            }

            string? missingGrammar = null;
            Task<string> Highlight(IReadOnlyList<string> options) => CommandRunner.RunAsync(temp.FullName, "tree-sitter",
                ["highlight", "--html", .. options, "--", file],
                line =>
                {
                    if (line.Contains("No language found for path", StringComparison.Ordinal))
                    {
                        missingGrammar = $"No Tree-sitter grammar is configured for {Path.GetFileName(path)}.";
                    }
                }, useStoredGitHubCredentials: false, cancellationToken);

            if (!s_legacyHtml)
            {
                try
                {
                    var markup = await Highlight(["--layout", "fragment", "--style", "minimal"]).ConfigureAwait(false);
                    if (missingGrammar is not null)
                    {
                        throw new CommandException(missingGrammar);
                    }

                    return ParseTreeSitterMarkup(markup, text);
                }
                catch (CommandException error) when (missingGrammar is null && error.Message.Contains("--layout", StringComparison.Ordinal))
                {
                    s_legacyHtml = true;
                    OutputChannels.Shared.Get(CommandRunner.ChannelName("tree-sitter"))
                        .Write("This Tree-sitter doesn't support --layout; using the HTML options of versions before 0.27.");
                }
            }

            var document = await Highlight(["--css-classes"]).ConfigureAwait(false);
            if (missingGrammar is not null)
            {
                throw new CommandException(missingGrammar);
            }

            return ParseLegacyTreeSitterMarkup(document, text);
        }
        finally
        {
            File.Delete(file);
            temp.Delete();
        }
    }

    private static readonly HashSet<string> s_msBuildExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".csproj", ".vbproj", ".fsproj", ".vcxproj", ".proj", ".props", ".targets", ".tasks", ".projitems", ".shproj",
        ".msbuildproj", ".filters", ".slnx", ".nuspec", ".runsettings",
    };

    /// <summary>
    /// The name Tree-sitter sees, which picks its grammar. Tree-sitter's XML grammar only claims <c>.xml</c>, so MSBuild
    /// files take that extension.
    /// </summary>
    internal static string TreeSitterFileName(string path)
    {
        var name = Path.GetFileName(path);
        return s_msBuildExtensions.Contains(Path.GetExtension(name)) ? name + ".xml" : name;
    }

    /// <summary>
    /// Reads the document Tree-sitter before 0.27 writes: HTML that isn't XML, with each line's markup, including its
    /// line break, in a table row. The rows joined are the code fragment newer versions write.
    /// </summary>
    internal static IReadOnlyDictionary<int, List<SyntaxSpan>> ParseLegacyTreeSitterMarkup(string document, string source)
    {
        var rows = LegacyLine().Matches(document);
        if (rows.Count == 0 && source.Length > 0)
        {
            throw new InvalidDataException("Tree-sitter did not return highlighted lines.");
        }

        var fragment = new StringBuilder("<code>");
        foreach (System.Text.RegularExpressions.Match row in rows)
        {
            fragment.Append(row.Groups[1].Value);
        }

        return ParseTreeSitterMarkup(fragment.Append("</code>").ToString(), source);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^\s*(?:(?:global\s+)?using\s+(?:static\s+)?[\w.]+\s*;|namespace\s+[\w.]+\s*[;{]?\s*$)")]
    private static partial System.Text.RegularExpressions.Regex NamespaceLine();

    [System.Text.RegularExpressions.GeneratedRegex("<tr><td class=line-number>[0-9]+</td><td class=line>(.*?)</td></tr>",
        System.Text.RegularExpressions.RegexOptions.Singleline)]
    private static partial System.Text.RegularExpressions.Regex LegacyLine();

    internal static IReadOnlyDictionary<int, List<SyntaxSpan>> ParseTreeSitterMarkup(string markup, string source)
    {
        using var input = new StringReader(markup);
        using var markupReader = XmlReader.Create(input);
        if (!markupReader.ReadToFollowing("code"))
        {
            throw new InvalidDataException("Tree-sitter did not return a highlighted code fragment.");
        }

        using var reader = markupReader.ReadSubtree();
        var collected = new Dictionary<int, List<SyntaxSpan>>();
        // The innermost capture styles text, except within comments, which keep their color as Neovim's do.
        var captures = new Stack<string?>();
        // Keywords on a preprocessor line: the directive's name, then its arguments, which Neovim colors as macros.
        var directiveLine = -1;
        var directiveWords = 0;
        // Grammars' own queries call namespace names variables; Neovim and Roslyn leave them plain.
        var namespaceLines = source.Split('\n').Select(text => NamespaceLine().IsMatch(text)).ToArray();
        var plain = new StringBuilder();
        var line = 0;
        var column = 0;
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.Name == "span" && !reader.IsEmptyElement)
            {
                var name = (reader.GetAttribute("class") ?? "").Replace(' ', '.');
                captures.Push(captures.TryPeek(out var outer) && outer is { } enclosing
                    && ClassifyCapture(enclosing, "") == SyntaxKind.Comment ? enclosing : name);
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.Name == "span")
            {
                captures.Pop();
            }
            else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
            {
                var text = reader.Value;
                plain.Append(text);
                var start = 0;
                for (var i = 0; i <= text.Length; i++)
                {
                    if (i < text.Length && text[i] != '\n')
                    {
                        continue;
                    }

                    var length = i - start;
                    if (length > 0 && captures.TryPeek(out var capture) && capture is not null
                        && ClassifyCapture(capture, text.AsSpan(start, length)) is { } kind)
                    {
                        if (kind is SyntaxKind.Keyword or SyntaxKind.ControlKeyword)
                        {
                            if (text.AsSpan(start, length) is "#")
                            {
                                directiveLine = line;
                                directiveWords = 0;
                                kind = SyntaxKind.Keyword;
                            }
                            else if (directiveLine == line)
                            {
                                kind = directiveWords++ == 0 ? SyntaxKind.Keyword : SyntaxKind.Number;
                            }
                        }

                        if (kind != SyntaxKind.Variable || line >= namespaceLines.Length || !namespaceLines[line])
                            Add(collected, line, new(column, length, kind));
                    }

                    column += length;
                    if (i < text.Length)
                    {
                        line++;
                        column = 0;
                    }

                    start = i + 1;
                }
            }
        }

        if (!plain.ToString().AsSpan().TrimEnd('\n').SequenceEqual(source.AsSpan().TrimEnd('\n')))
        {
            throw new InvalidDataException("Tree-sitter highlighting did not match the reviewed text.");
        }

        return collected;
    }

    internal static void Add(Dictionary<int, List<SyntaxSpan>> lines, int line, SyntaxSpan span)
    {
        if (!lines.TryGetValue(line, out var spans))
        {
            lines[line] = spans = [];
        }

        spans.Add(span);
    }
}
