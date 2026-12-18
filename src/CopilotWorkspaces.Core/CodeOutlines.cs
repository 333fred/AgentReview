using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using CS = Microsoft.CodeAnalysis.CSharp;
using CSK = Microsoft.CodeAnalysis.CSharp.SyntaxKind;
using CSS = Microsoft.CodeAnalysis.CSharp.Syntax;
using VB = Microsoft.CodeAnalysis.VisualBasic;
using VBK = Microsoft.CodeAnalysis.VisualBasic.SyntaxKind;

namespace CopilotWorkspaces.Core;

/// <summary>A declared name, at its zero-based line and column.</summary>
public sealed record OutlineSymbol(string Name, string Kind, int Line, int Column);

/// <summary>A multi-line construct, such as a type, member, or block statement, by its first and last zero-based lines.</summary>
public readonly record struct OutlineScope(int Start, int End);

/// <param name="Symbols">Declarations, in document order.</param>
/// <param name="Scopes">Constructs sticky scroll can pin, ordered by first line, one per first line.</param>
public sealed record CodeOutline(IReadOnlyList<OutlineSymbol> Symbols, IReadOnlyList<OutlineScope> Scopes)
{
    public static CodeOutline Empty { get; } = new([], []);
}

/// <summary>
/// What a file's syntax alone says about it, for files without a language server: Roslyn's syntax tree for C# and
/// Visual Basic, and indentation and words for everything else.
/// </summary>
public static class CodeOutlines
{
    public static bool HasSyntax(string path) => RoslynHighlighting.Supports(path);

    public static CodeOutline Analyze(string path, string text, CancellationToken cancellationToken)
    {
        if (!HasSyntax(path))
            return new(GuessDeclarations(text), IndentScopes(text));

        var tree = Parse(path, text, cancellationToken);
        var source = tree.GetText(cancellationToken);
        var symbols = new List<OutlineSymbol>();
        var scopes = new Dictionary<int, int>();
        foreach (var node in tree.GetRoot(cancellationToken).DescendantNodes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsScope(node))
            {
                var start = source.Lines.GetLinePosition(ScopeStart(node)).Line;
                var end = source.Lines.GetLinePosition(node.Span.End).Line;
                if (end > start && (!scopes.TryGetValue(start, out var known) || known < end))
                    scopes[start] = end;
            }

            if (Declared(node) is { } declared)
            {
                var position = source.Lines.GetLinePosition(declared.Token.SpanStart);
                symbols.Add(new(declared.Token.ValueText, declared.Kind, position.Line, position.Character));
            }
        }

        return new(symbols, [.. scopes.OrderBy(scope => scope.Key).Select(scope => new OutlineScope(scope.Key, scope.Value))]);
    }

    /// <summary>The identifier at or just before a column of a line, as a start and length.</summary>
    public static (int Start, int Length)? WordAt(string line, int column)
    {
        column = Math.Clamp(column, 0, line.Length);
        if ((column == line.Length || !IsWord(line[column])) && column > 0 && IsWord(line[column - 1]))
            column--;
        if (column >= line.Length || !IsWord(line[column]))
            return null;
        var start = column;
        while (start > 0 && IsWord(line[start - 1]))
            start--;
        var end = column;
        while (end < line.Length && IsWord(line[end]))
            end++;
        return char.IsAsciiDigit(line[start]) ? null : (start, end - start);
    }

    /// <summary>
    /// Where <paramref name="word"/> appears as a whole name, by zero-based line: identifier tokens for C# and Visual
    /// Basic, so text in strings and comments doesn't count, and whole words elsewhere.
    /// </summary>
    public static Dictionary<int, List<(int Start, int Length)>> Occurrences(string path, string text, string word,
        CancellationToken cancellationToken)
    {
        var found = new Dictionary<int, List<(int, int)>>();
        if (word.Length == 0)
            return found;
        if (HasSyntax(path))
        {
            var tree = Parse(path, text, cancellationToken);
            var source = tree.GetText(cancellationToken);
            var comparison = IsVisualBasic(path) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var token in tree.GetRoot(cancellationToken).DescendantTokens())
            {
                if (!token.ValueText.Equals(word, comparison) || !IsIdentifier(token))
                    continue;
                var position = source.Lines.GetLinePosition(token.SpanStart);
                var length = token.Span.Length;
                // A verbatim @name is the same name; mark only the name.
                var offset = token.Text.StartsWith('@') || token.Text.StartsWith('[') ? 1 : 0;
                Add(position.Line, position.Character + offset, length - (offset == 1 && token.Text.EndsWith(']') ? 2 : offset));
            }

            return found;
        }

        var lineNumber = 0;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            for (var index = line.IndexOf(word, StringComparison.Ordinal); index >= 0;)
            {
                var end = index + word.Length;
                if ((index == 0 || !IsWord(line[index - 1])) && (end == line.Length || !IsWord(line[end])))
                    Add(lineNumber, index, word.Length);
                var next = line[end..].IndexOf(word, StringComparison.Ordinal);
                index = next < 0 ? -1 : end + next;
            }

            lineNumber++;
        }

        return found;

        void Add(int line, int start, int length)
        {
            if (!found.TryGetValue(line, out var list))
                found[line] = list = [];
            list.Add((start, length));
        }
    }

    /// <summary>
    /// Scopes from indentation, for languages without a parser here: a line opens a scope when the next non-blank line
    /// is indented further, and the scope runs until a line that isn't.
    /// </summary>
    internal static IReadOnlyList<OutlineScope> IndentScopes(string text)
    {
        var lines = text.Split('\n');
        var indents = lines.Select(line => line.AsSpan().TrimEnd('\r').IsWhiteSpace() ? -1 : Indent(line)).ToArray();
        var scopes = new List<OutlineScope>();
        var open = new Stack<(int Line, int Indent)>();
        for (var line = 0; line <= lines.Length; line++)
        {
            var indent = line < lines.Length ? indents[line] : 0;
            if (indent < 0)
                continue;
            while (open.Count > 0 && indent <= open.Peek().Indent)
            {
                var (start, _) = open.Pop();
                var end = line - 1;
                while (end > start && indents[end] < 0)
                    end--;
                // A closing bracket at the scope's own indentation still belongs to it.
                if (line < lines.Length && indent == indents[start] && lines[line].TrimStart() is ['}' or ')' or ']', ..])
                    end = line;
                if (end > start)
                    scopes.Add(new(start, end));
            }

            if (line < lines.Length && NextIndent(line) > indent)
                open.Push((line, indent));
        }

        return [.. scopes.OrderBy(scope => scope.Start)];

        int NextIndent(int line)
        {
            for (var next = line + 1; next < lines.Length; next++)
            {
                if (indents[next] >= 0)
                    return indents[next];
            }

            return -1;
        }

        static int Indent(string line)
        {
            var width = 0;
            foreach (var character in line)
            {
                if (character == ' ')
                    width++;
                else if (character == '\t')
                    width += 4;
                else
                    break;
            }

            return width;
        }
    }

    private static readonly System.Text.RegularExpressions.Regex s_declaration = new(
        @"\b(?:def|function|func|fn|class|struct|interface|enum|type|trait|impl|module|object|record|let|const|var|val|sub|macro|alias)\s+(?:[\w.]+\.)?(?<name>[A-Za-z_]\w*)",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Names declared with a common keyword, such as <c>def</c> or <c>function</c>, in languages without a parser here.</summary>
    private static IReadOnlyList<OutlineSymbol> GuessDeclarations(string text)
    {
        var symbols = new List<OutlineSymbol>();
        var line = 0;
        foreach (var span in text.AsSpan().EnumerateLines())
        {
            foreach (System.Text.RegularExpressions.ValueMatch match in s_declaration.EnumerateMatches(span))
            {
                var value = span.Slice(match.Index, match.Length).ToString();
                var name = s_declaration.Match(value).Groups["name"];
                symbols.Add(new(name.Value, value.Split(' ', 2)[0], line, match.Index + name.Index));
            }

            line++;
        }

        return symbols;
    }

    private static SyntaxTree Parse(string path, string text, CancellationToken cancellationToken) => IsVisualBasic(path)
        ? VB.VisualBasicSyntaxTree.ParseText(SourceText.From(text), cancellationToken: cancellationToken)
        : CS.CSharpSyntaxTree.ParseText(SourceText.From(text),
            Path.GetExtension(path).Equals(".csx", StringComparison.OrdinalIgnoreCase)
                ? CS.CSharpParseOptions.Default.WithKind(SourceCodeKind.Script) : null, cancellationToken: cancellationToken);

    private static bool IsVisualBasic(string path) => Path.GetExtension(path).Equals(".vb", StringComparison.OrdinalIgnoreCase);

    private static bool IsWord(char character) => char.IsLetterOrDigit(character) || character == '_';

    private static bool IsIdentifier(SyntaxToken token) => token.Language == LanguageNames.VisualBasic
        ? (VBK)token.RawKind == VBK.IdentifierToken
        : (CSK)token.RawKind == CSK.IdentifierToken;

    private static bool IsScope(SyntaxNode node)
    {
        if (node.Language == LanguageNames.VisualBasic)
        {
            // Visual Basic names every multi-line construct a block: ClassBlock, SubBlock, MultiLineIfBlock, and so on.
            var kind = (VBK)node.RawKind;
            return kind.ToString().EndsWith("Block", StringComparison.Ordinal) && kind is not (VBK.ElseBlock or VBK.ElseIfBlock);
        }

        return node is CSS.BaseNamespaceDeclarationSyntax { } ns && ns is not CSS.FileScopedNamespaceDeclarationSyntax
            || node is CSS.MemberDeclarationSyntax and not (CSS.FieldDeclarationSyntax or CSS.EventFieldDeclarationSyntax
                or CSS.EnumMemberDeclarationSyntax or CSS.BaseNamespaceDeclarationSyntax or CSS.GlobalStatementSyntax)
            || node is CSS.AccessorDeclarationSyntax { Body: not null } or CSS.LocalFunctionStatementSyntax
                or CSS.IfStatementSyntax or CSS.ElseClauseSyntax or CSS.ForStatementSyntax or CSS.ForEachStatementSyntax
                or CSS.ForEachVariableStatementSyntax or CSS.WhileStatementSyntax or CSS.DoStatementSyntax
                or CSS.SwitchStatementSyntax or CSS.SwitchSectionSyntax or CSS.TryStatementSyntax or CSS.CatchClauseSyntax
                or CSS.FinallyClauseSyntax or CSS.UsingStatementSyntax or CSS.LockStatementSyntax or CSS.FixedStatementSyntax
                or CSS.CheckedStatementSyntax or CSS.UnsafeStatementSyntax or CSS.SwitchExpressionSyntax;
    }

    /// <summary>Where a construct's header begins, after any attributes, which would otherwise be what gets pinned.</summary>
    private static int ScopeStart(SyntaxNode node) => node switch
    {
        CSS.MemberDeclarationSyntax { AttributeLists: [.., var last] } => last.GetLastToken().GetNextToken().SpanStart,
        CSS.AccessorDeclarationSyntax { AttributeLists: [.., var last] } => last.GetLastToken().GetNextToken().SpanStart,
        CSS.LocalFunctionStatementSyntax { AttributeLists: [.., var last] } => last.GetLastToken().GetNextToken().SpanStart,
        _ => node.SpanStart,
    };

    private static (SyntaxToken Token, string Kind)? Declared(SyntaxNode node)
    {
        if (node.Language == LanguageNames.VisualBasic)
        {
            var kind = (VBK)node.RawKind;
            return kind switch
            {
                VBK.ClassStatement or VBK.StructureStatement or VBK.InterfaceStatement or VBK.ModuleStatement
                    or VBK.EnumStatement => (((Microsoft.CodeAnalysis.VisualBasic.Syntax.TypeStatementSyntax)node).Identifier, "class"),
                VBK.SubStatement or VBK.FunctionStatement => (((Microsoft.CodeAnalysis.VisualBasic.Syntax.MethodStatementSyntax)node).Identifier, "method"),
                VBK.PropertyStatement => (((Microsoft.CodeAnalysis.VisualBasic.Syntax.PropertyStatementSyntax)node).Identifier, "property"),
                VBK.EventStatement => (((Microsoft.CodeAnalysis.VisualBasic.Syntax.EventStatementSyntax)node).Identifier, "event"),
                VBK.EnumMemberDeclaration => (((Microsoft.CodeAnalysis.VisualBasic.Syntax.EnumMemberDeclarationSyntax)node).Identifier, "enum_member"),
                VBK.ModifiedIdentifier => (((Microsoft.CodeAnalysis.VisualBasic.Syntax.ModifiedIdentifierSyntax)node).Identifier,
                    node.Parent?.Parent is Microsoft.CodeAnalysis.VisualBasic.Syntax.FieldDeclarationSyntax ? "field" : "variable"),
                _ => null,
            };
        }

        return node switch
        {
            CSS.BaseTypeDeclarationSyntax type => (type.Identifier, type switch
            {
                CSS.InterfaceDeclarationSyntax => "interface",
                CSS.StructDeclarationSyntax => "struct",
                CSS.EnumDeclarationSyntax => "enum",
                CSS.RecordDeclarationSyntax => "record",
                _ => "class",
            }),
            CSS.DelegateDeclarationSyntax type => (type.Identifier, "delegate"),
            CSS.MethodDeclarationSyntax method => (method.Identifier, "method"),
            CSS.ConstructorDeclarationSyntax constructor => (constructor.Identifier, "constructor"),
            CSS.PropertyDeclarationSyntax property => (property.Identifier, "property"),
            CSS.EventDeclarationSyntax @event => (@event.Identifier, "event"),
            CSS.EnumMemberDeclarationSyntax member => (member.Identifier, "enum_member"),
            CSS.LocalFunctionStatementSyntax function => (function.Identifier, "method"),
            CSS.VariableDeclaratorSyntax { Parent.Parent: CSS.FieldDeclarationSyntax } field => (field.Identifier, "field"),
            CSS.VariableDeclaratorSyntax { Parent.Parent: CSS.EventFieldDeclarationSyntax } field => (field.Identifier, "event"),
            CSS.VariableDeclaratorSyntax variable => (variable.Identifier, "variable"),
            CSS.ParameterSyntax parameter when parameter.Identifier.ValueText.Length > 0 => (parameter.Identifier, "parameter"),
            CSS.TypeParameterSyntax parameter => (parameter.Identifier, "type_parameter"),
            CSS.SingleVariableDesignationSyntax designation => (designation.Identifier, "variable"),
            CSS.ForEachStatementSyntax loop => (loop.Identifier, "variable"),
            CSS.CatchDeclarationSyntax { Identifier.ValueText.Length: > 0 } @catch => (@catch.Identifier, "variable"),
            _ => null,
        };
    }
}
