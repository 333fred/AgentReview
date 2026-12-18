using System.Text;
using System.Xml;

namespace CopilotWorkspaces.Core;

internal enum SyntaxKind { Comment, Keyword, String, Number, Type, Function, Property, Constant }
internal readonly record struct SyntaxSpan(int Start, int Length, SyntaxKind Kind);

internal static partial class SyntaxHighlighting
{
    // Tree-sitter 0.27 added --layout and --style; earlier versions, such as Ubuntu's 0.26, only write a whole
    // document with a table row per line. Once a CLI rejects the new options, the old ones are used from then on.
    private static volatile bool s_legacyHtml;

    public static SyntaxKind? Classify(string name)
    {
        var dot = name.IndexOf('.');
        return (dot < 0 ? name : name[..dot]) switch
        {
            "comment" or "xmlDocCommentText" => SyntaxKind.Comment,
            "keyword" or "controlKeyword" or "modifier" or "macro" => SyntaxKind.Keyword,
            "string" or "stringVerbatim" or "regexp" => SyntaxKind.String,
            "number" => SyntaxKind.Number,
            "type" or "class" or "struct" or "interface" or "enum" or "recordClass" or "recordStruct"
                or "typeParameter" or "delegate" or "constructor" or "namespace" or "module" => SyntaxKind.Type,
            "function" or "method" or "extensionMethod" => SyntaxKind.Function,
            "property" or "field" or "attribute" or "tag" => SyntaxKind.Property,
            "constant" or "enumMember" => SyntaxKind.Constant,
            _ => null,
        };
    }

    public static async Task<IReadOnlyDictionary<int, List<SyntaxSpan>>> TreeSitterAsync(
        string path, string text, CancellationToken cancellationToken)
    {
        var temp = Directory.CreateTempSubdirectory("copilotui-highlight-");
        var file = Path.Combine(temp.FullName, TreeSitterFileName(path));
        try
        {
            await File.WriteAllTextAsync(file, text, cancellationToken).ConfigureAwait(false);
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
        var styles = new Stack<SyntaxKind?>();
        var plain = new StringBuilder();
        var line = 0;
        var column = 0;
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.Name == "span" && !reader.IsEmptyElement)
            {
                var name = reader.GetAttribute("class") ?? "";
                styles.Push(Classify(name.Replace(' ', '.')) ?? (styles.TryPeek(out var inherited) ? inherited : null));
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.Name == "span")
            {
                styles.Pop();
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
                    if (length > 0 && styles.TryPeek(out var style) && style is { } kind)
                    {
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
