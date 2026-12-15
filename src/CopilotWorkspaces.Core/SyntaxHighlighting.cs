using System.Text;
using System.Xml;

namespace CopilotWorkspaces.Core;

internal enum SyntaxKind { Comment, Keyword, String, Number, Type, Function, Property, Constant }
internal readonly record struct SyntaxSpan(int Start, int Length, SyntaxKind Kind);

internal static class SyntaxHighlighting
{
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
        var file = Path.Combine(temp.FullName, Path.GetFileName(path));
        try
        {
            await File.WriteAllTextAsync(file, text, cancellationToken).ConfigureAwait(false);
            string? missingGrammar = null;
            var markup = await CommandRunner.RunAsync(temp.FullName, "tree-sitter",
                ["highlight", "--html", "--layout", "fragment", "--style", "minimal", "--", file],
                line =>
                {
                    if (line.Contains("No language found for path", StringComparison.Ordinal))
                    {
                        missingGrammar = $"No Tree-sitter grammar is configured for {Path.GetFileName(path)}.";
                    }
                }, useStoredGitHubCredentials: false, cancellationToken).ConfigureAwait(false);
            if (missingGrammar is not null)
            {
                throw new CommandException(missingGrammar);
            }

            return ParseTreeSitterMarkup(markup, text);
        }
        finally
        {
            File.Delete(file);
            temp.Delete();
        }
    }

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
