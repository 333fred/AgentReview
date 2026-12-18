using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using CS = Microsoft.CodeAnalysis.CSharp;
using CSK = Microsoft.CodeAnalysis.CSharp.SyntaxKind;
using CSS = Microsoft.CodeAnalysis.CSharp.Syntax;
using VB = Microsoft.CodeAnalysis.VisualBasic;
using VBK = Microsoft.CodeAnalysis.VisualBasic.SyntaxKind;
using VBS = Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace CopilotWorkspaces.Core;

/// <summary>
/// Highlights C# and Visual Basic from Roslyn's syntax tree. Each span is named with the semantic token type Roslyn's
/// language server would give it, so code looks the same before and after semantic tokens arrive. Without a
/// compilation, names are only classified where their syntax says what they are: declarations, types, and calls.
/// </summary>
internal static class RoslynHighlighting
{
    public static bool Supports(string path) => IsCSharp(path) || IsVisualBasic(path);

    private static bool IsCSharp(string path) =>
        Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase) || IsScript(path);

    private static bool IsScript(string path) => Path.GetExtension(path).Equals(".csx", StringComparison.OrdinalIgnoreCase);

    private static bool IsVisualBasic(string path) => Path.GetExtension(path).Equals(".vb", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyDictionary<int, List<SyntaxSpan>> Highlight(string path, string text, CancellationToken cancellationToken)
    {
        var spans = new SpanWriter(text);
        if (IsVisualBasic(path))
            new VisualBasicClassifier(spans, cancellationToken).Classify(text, path);
        else
            new CSharpClassifier(spans, cancellationToken).Classify(text, path);
        return spans.Build();
    }

    /// <summary>Splits classified ranges of the text into the per-line spans editors draw.</summary>
    private sealed class SpanWriter
    {
        private readonly Dictionary<int, List<SyntaxSpan>> _lines = [];
        private readonly string _text;
        private readonly List<int> _lineStarts = [0];

        public SpanWriter(string text)
        {
            _text = text;
            for (var index = text.IndexOf('\n'); index >= 0; index = text.IndexOf('\n', index + 1))
                _lineStarts.Add(index + 1);
        }

        public string Text => _text;

        /// <summary>Adds a span, split into its lines and around carriage returns, which editors don't draw.</summary>
        public void Add(int start, int end, string type)
        {
            if (end <= start || SyntaxHighlighting.ClassifyToken(type) is not { } kind)
                return;

            var line = _lineStarts.BinarySearch(start);
            if (line < 0)
                line = ~line - 1;
            while (start < end)
            {
                var lineEnd = line + 1 < _lineStarts.Count ? _lineStarts[line + 1] - 1 : _text.Length;
                var segmentEnd = Math.Min(end, lineEnd);
                while (start < segmentEnd)
                {
                    var carriageReturn = _text.IndexOf('\r', start, segmentEnd - start);
                    var pieceEnd = carriageReturn < 0 ? segmentEnd : carriageReturn;
                    if (pieceEnd > start)
                        SyntaxHighlighting.Add(_lines, line, new(start - _lineStarts[line], pieceEnd - start, kind));
                    start = pieceEnd + (carriageReturn < 0 ? 0 : 1);
                }

                if (lineEnd >= end)
                    break;
                line++;
                start = _lineStarts[line];
            }
        }

        public IReadOnlyDictionary<int, List<SyntaxSpan>> Build()
        {
            foreach (var line in _lines.Values)
                line.Sort((a, b) => a.Start.CompareTo(b.Start));
            return _lines;
        }

        /// <summary>
        /// Writes a string literal's text, splitting out its escape sequences. <paramref name="from"/> and
        /// <paramref name="to"/> bound the part that can hold escapes, between its delimiters.
        /// </summary>
        public void String(int start, int end, int from, int to, bool backslashes, bool doubledQuotes, bool doubledBraces)
        {
            var position = start;
            for (var index = from; index < to; index++)
            {
                var c = _text[index];
                var length = c == '\\' && backslashes ? BackslashEscapeLength(index, to)
                    : c == '"' && doubledQuotes && index + 1 < to && _text[index + 1] == '"' ? 2
                    : c is '{' or '}' && doubledBraces && index + 1 < to && _text[index + 1] == c ? 2
                    : 0;
                if (length == 0)
                    continue;

                Add(position, index, "string");
                Add(index, index + length, "stringEscapeCharacter");
                position = index + length;
                index += length - 1;
            }

            Add(position, end, "string");
        }

        private int BackslashEscapeLength(int index, int to)
        {
            if (index + 1 >= to)
                return 0;

            var digits = _text[index + 1] switch { 'x' => 4, 'u' => 4, 'U' => 8, _ => 0 };
            var length = 2;
            while (length - 2 < digits && index + length < to && char.IsAsciiHexDigit(_text[index + length]))
                length++;
            return length;
        }
    }

    private sealed class CSharpClassifier(SpanWriter spans, CancellationToken cancellationToken)
    {
        public void Classify(string text, string path)
        {
            var options = new CS.CSharpParseOptions(CS.LanguageVersion.Preview,
                kind: IsScript(path) ? SourceCodeKind.Script : SourceCodeKind.Regular);
            var root = CS.CSharpSyntaxTree.ParseText(SourceText.From(text), options, path, cancellationToken)
                .GetRoot(cancellationToken);
            var count = 0;
            foreach (var token in root.DescendantTokens())
            {
                if (++count % 1024 == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                Trivia(token.LeadingTrivia);
                Token(token);
                Trivia(token.TrailingTrivia);
            }
        }

        private void Trivia(SyntaxTriviaList list)
        {
            foreach (var trivia in list)
            {
                switch ((CSK)trivia.RawKind)
                {
                    case CSK.SingleLineCommentTrivia or CSK.MultiLineCommentTrivia or CSK.SingleLineDocumentationCommentTrivia
                        or CSK.MultiLineDocumentationCommentTrivia or CSK.DisabledTextTrivia or CSK.ShebangDirectiveTrivia:
                        spans.Add(trivia.FullSpan.Start, trivia.FullSpan.End, "comment");
                        break;
                    case var _ when trivia.GetStructure() is CSS.DirectiveTriviaSyntax directive:
                        Directive(directive);
                        break;
                }
            }
        }

        /// <summary>A preprocessor directive, as Neovim colors one: its name as a keyword, and later keywords as constants.</summary>
        private void Directive(CSS.DirectiveTriviaSyntax directive)
        {
            foreach (var token in directive.DescendantTokens())
            {
                Trivia(token.LeadingTrivia);
                var kind = (CSK)token.RawKind;
                if (kind == CSK.HashToken || token == directive.DirectiveNameToken)
                    spans.Add(token.Span.Start, token.Span.End, "keyword");
                else if (CS.SyntaxFacts.IsKeywordKind(kind) || kind == CSK.NumericLiteralToken)
                    spans.Add(token.Span.Start, token.Span.End, "number");
                else if (kind == CSK.StringLiteralToken)
                    spans.Add(token.Span.Start, token.Span.End, "string");
                Trivia(token.TrailingTrivia);
            }
        }

        private void Token(SyntaxToken token)
        {
            var kind = (CSK)token.RawKind;
            var span = token.Span;
            switch (kind)
            {
                case CSK.NumericLiteralToken:
                    spans.Add(span.Start, span.End, "number");
                    return;
                case CSK.StringLiteralToken or CSK.Utf8StringLiteralToken or CSK.CharacterLiteralToken:
                    var verbatim = spans.Text[span.Start] == '@';
                    var quote = spans.Text.IndexOf(kind == CSK.CharacterLiteralToken ? '\'' : '"', span.Start, span.Length);
                    var close = spans.Text.LastIndexOf(kind == CSK.CharacterLiteralToken ? '\'' : '"', span.End - 1, span.Length);
                    spans.String(span.Start, span.End, quote + 1, close > quote ? close : span.End,
                        backslashes: !verbatim, doubledQuotes: verbatim, doubledBraces: false);
                    return;
                case CSK.InterpolatedStringTextToken:
                    var start = token.Parent?.FirstAncestorOrSelf<CSS.InterpolatedStringExpressionSyntax>()?.StringStartToken.RawKind;
                    var raw = start is (int)CSK.InterpolatedSingleLineRawStringStartToken or (int)CSK.InterpolatedMultiLineRawStringStartToken;
                    var interpolatedVerbatim = start == (int)CSK.InterpolatedVerbatimStringStartToken;
                    spans.String(span.Start, span.End, span.Start, span.End, backslashes: !raw && !interpolatedVerbatim,
                        doubledQuotes: interpolatedVerbatim, doubledBraces: !raw);
                    return;
                case CSK.SingleLineRawStringLiteralToken or CSK.MultiLineRawStringLiteralToken
                    or CSK.Utf8SingleLineRawStringLiteralToken or CSK.Utf8MultiLineRawStringLiteralToken
                    or CSK.InterpolatedStringStartToken or CSK.InterpolatedVerbatimStringStartToken or CSK.InterpolatedStringEndToken
                    or CSK.InterpolatedSingleLineRawStringStartToken or CSK.InterpolatedMultiLineRawStringStartToken
                    or CSK.InterpolatedRawStringEndToken:
                    spans.Add(span.Start, span.End, "string");
                    return;
                case CSK.IdentifierToken:
                    if (Identifier(token) is { } type)
                        spans.Add(span.Start, span.End, type);
                    return;
                case var _ when CS.SyntaxFacts.IsKeywordKind(kind):
                    spans.Add(span.Start, span.End, IsControl(kind, token) ? "controlKeyword" : "keyword");
                    return;
            }
        }

        private static bool IsControl(CSK kind, SyntaxToken token) => kind switch
        {
            CSK.IfKeyword or CSK.ElseKeyword or CSK.WhileKeyword or CSK.ForKeyword or CSK.ForEachKeyword or CSK.DoKeyword
                or CSK.SwitchKeyword or CSK.CaseKeyword or CSK.TryKeyword or CSK.CatchKeyword or CSK.FinallyKeyword
                or CSK.GotoKeyword or CSK.BreakKeyword or CSK.ContinueKeyword or CSK.ReturnKeyword or CSK.ThrowKeyword
                or CSK.YieldKeyword => true,
            CSK.DefaultKeyword => token.Parent is CSS.DefaultSwitchLabelSyntax,
            _ => false,
        };

        private static string? Identifier(SyntaxToken token) => token.Parent switch
        {
            CSS.ClassDeclarationSyntax => "class",
            CSS.StructDeclarationSyntax => "struct",
            CSS.InterfaceDeclarationSyntax => "interface",
            CSS.EnumDeclarationSyntax => "enum",
            CSS.RecordDeclarationSyntax record => record.ClassOrStructKeyword.RawKind == (int)CSK.StructKeyword ? "recordStruct" : "recordClass",
            CSS.DelegateDeclarationSyntax => "delegate",
            CSS.TypeParameterSyntax => "typeParameter",
            CSS.ConstructorDeclarationSyntax or CSS.DestructorDeclarationSyntax => token.Parent.Parent switch
            {
                CSS.StructDeclarationSyntax => "struct",
                CSS.RecordDeclarationSyntax record => record.ClassOrStructKeyword.RawKind == (int)CSK.StructKeyword ? "recordStruct" : "recordClass",
                _ => "class",
            },
            CSS.MethodDeclarationSyntax method => method.ParameterList.Parameters.FirstOrDefault()?.Modifiers
                .Any(modifier => modifier.RawKind == (int)CSK.ThisKeyword) == true ? "extensionMethod" : "method",
            CSS.LocalFunctionStatementSyntax => "method",
            CSS.PropertyDeclarationSyntax => "property",
            CSS.EventDeclarationSyntax => "event",
            CSS.EnumMemberDeclarationSyntax => "enumMember",
            CSS.VariableDeclaratorSyntax declarator => declarator.Parent?.Parent switch
            {
                CSS.FieldDeclarationSyntax field => field.Modifiers.Any(modifier => modifier.RawKind == (int)CSK.ConstKeyword)
                    ? "constant" : "field",
                CSS.EventFieldDeclarationSyntax => "event",
                CSS.LocalDeclarationStatementSyntax { IsConst: true } => "constant",
                _ => null,
            },
            CSS.SimpleNameSyntax name => Name(name),
            _ => null,
        };

        /// <summary>A name that refers to something, classified by where it is: a call, a type, or unknown.</summary>
        private static string? Name(CSS.SimpleNameSyntax name)
        {
            var text = name.Identifier.ValueText;
            if (name is CSS.IdentifierNameSyntax && text is "var" or "dynamic" or "nint" or "nuint" or "notnull" or "unmanaged"
                && IsType(name))
                return "keyword";

            CSS.ExpressionSyntax callee = name.Parent switch
            {
                CSS.MemberAccessExpressionSyntax access when access.Name == name => access,
                CSS.MemberBindingExpressionSyntax binding when binding.Name == name => binding,
                _ => name,
            };
            if (callee.Parent is CSS.InvocationExpressionSyntax invocation && invocation.Expression == callee)
                return text == "nameof" && name is CSS.IdentifierNameSyntax ? "keyword" : "method";

            return name is CSS.GenericNameSyntax || IsType(name) ? "class" : null;
        }

        /// <summary>Whether a name is all or the last part of a type, in a place only a type can be.</summary>
        private static bool IsType(CSS.SimpleNameSyntax name)
        {
            SyntaxNode type = name;
            while (true)
            {
                switch (type.Parent)
                {
                    case CSS.QualifiedNameSyntax qualified:
                        if (qualified.Right != type)
                            return false;
                        type = qualified;
                        continue;
                    case CSS.AliasQualifiedNameSyntax alias:
                        if (alias.Name != type)
                            return false;
                        type = alias;
                        continue;
                    case CSS.NullableTypeSyntax or CSS.ArrayTypeSyntax or CSS.PointerTypeSyntax or CSS.RefTypeSyntax
                        or CSS.ScopedTypeSyntax or CSS.TupleTypeSyntax:
                        type = type.Parent;
                        continue;
                    case CSS.TupleElementSyntax element:
                        type = element.Parent!;
                        continue;
                }

                break;
            }

            return type.Parent switch
            {
                CSS.VariableDeclarationSyntax declaration => declaration.Type == type,
                CSS.ParameterSyntax parameter => parameter.Type == type,
                CSS.MethodDeclarationSyntax method => method.ReturnType == type,
                CSS.LocalFunctionStatementSyntax function => function.ReturnType == type,
                CSS.DelegateDeclarationSyntax @delegate => @delegate.ReturnType == type,
                CSS.OperatorDeclarationSyntax @operator => @operator.ReturnType == type,
                CSS.ConversionOperatorDeclarationSyntax conversion => conversion.Type == type,
                CSS.BasePropertyDeclarationSyntax property => property.Type == type,
                CSS.BaseTypeSyntax or CSS.TypeArgumentListSyntax or CSS.TypeConstraintSyntax or CSS.TypeOfExpressionSyntax
                    or CSS.SizeOfExpressionSyntax or CSS.DefaultExpressionSyntax or CSS.AttributeSyntax
                    or CSS.ExplicitInterfaceSpecifierSyntax or CSS.TypePatternSyntax => true,
                CSS.ObjectCreationExpressionSyntax creation => creation.Type == type,
                CSS.ArrayCreationExpressionSyntax => true,
                CSS.CastExpressionSyntax cast => cast.Type == type,
                CSS.DeclarationExpressionSyntax declaration => declaration.Type == type,
                CSS.DeclarationPatternSyntax pattern => pattern.Type == type,
                CSS.RecursivePatternSyntax pattern => pattern.Type == type,
                CSS.CatchDeclarationSyntax @catch => @catch.Type == type,
                CSS.ForEachStatementSyntax loop => loop.Type == type,
                CSS.BinaryExpressionSyntax binary => binary.Right == type
                    && binary.OperatorToken.RawKind is (int)CSK.IsKeyword or (int)CSK.AsKeyword,
                _ => false,
            };
        }
    }

    private sealed class VisualBasicClassifier(SpanWriter spans, CancellationToken cancellationToken)
    {
        public void Classify(string text, string path)
        {
            var root = VB.VisualBasicSyntaxTree.ParseText(SourceText.From(text),
                new VB.VisualBasicParseOptions(VB.LanguageVersion.Latest), path, cancellationToken).GetRoot(cancellationToken);
            var count = 0;
            foreach (var token in root.DescendantTokens())
            {
                if (++count % 1024 == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                Trivia(token.LeadingTrivia);
                Token(token);
                Trivia(token.TrailingTrivia);
            }
        }

        private void Trivia(SyntaxTriviaList list)
        {
            foreach (var trivia in list)
            {
                switch ((VBK)trivia.RawKind)
                {
                    case VBK.CommentTrivia or VBK.DocumentationCommentTrivia or VBK.DisabledTextTrivia:
                        spans.Add(trivia.FullSpan.Start, trivia.FullSpan.End, "comment");
                        break;
                    case var _ when trivia.GetStructure() is VBS.DirectiveTriviaSyntax directive:
                        Directive(directive);
                        break;
                }
            }
        }

        /// <summary>A directive: the keywords naming it, such as <c>#End Region</c>, then later keywords as constants.</summary>
        private void Directive(VBS.DirectiveTriviaSyntax directive)
        {
            var naming = true;
            foreach (var token in directive.DescendantTokens())
            {
                Trivia(token.LeadingTrivia);
                var kind = (VBK)token.RawKind;
                var keyword = VB.SyntaxFacts.IsKeywordKind(kind);
                naming &= kind == VBK.HashToken || keyword;
                if (naming)
                    spans.Add(token.Span.Start, token.Span.End, "keyword");
                else if (keyword || kind is VBK.IntegerLiteralToken)
                    spans.Add(token.Span.Start, token.Span.End, "number");
                else if (kind == VBK.StringLiteralToken)
                    spans.Add(token.Span.Start, token.Span.End, "string");
                Trivia(token.TrailingTrivia);
            }
        }

        private void Token(SyntaxToken token)
        {
            var kind = (VBK)token.RawKind;
            var span = token.Span;
            switch (kind)
            {
                case VBK.IntegerLiteralToken or VBK.FloatingLiteralToken or VBK.DecimalLiteralToken or VBK.DateLiteralToken:
                    spans.Add(span.Start, span.End, "number");
                    return;
                case VBK.StringLiteralToken or VBK.CharacterLiteralToken:
                    var quote = spans.Text.IndexOfAny(['"', '“', '”'], span.Start, span.Length);
                    var close = spans.Text.LastIndexOfAny(['"', '“', '”'], span.End - 1, span.Length);
                    spans.String(span.Start, span.End, quote + 1, close > quote ? close : span.End,
                        backslashes: false, doubledQuotes: true, doubledBraces: false);
                    return;
                case VBK.InterpolatedStringTextToken:
                    spans.String(span.Start, span.End, span.Start, span.End, backslashes: false, doubledQuotes: true,
                        doubledBraces: true);
                    return;
                case VBK.DollarSignDoubleQuoteToken:
                    spans.Add(span.Start, span.End, "string");
                    return;
                case VBK.DoubleQuoteToken when token.Parent is VBS.InterpolatedStringExpressionSyntax:
                    spans.Add(span.Start, span.End, "string");
                    return;
                case VBK.IdentifierToken:
                    if (Identifier(token) is { } type)
                        spans.Add(span.Start, span.End, type);
                    return;
                case var _ when VB.SyntaxFacts.IsKeywordKind(kind):
                    spans.Add(span.Start, span.End, IsControl(kind, token) ? "controlKeyword" : "keyword");
                    return;
            }
        }

        private static readonly HashSet<VBK> s_control =
        [
            VBK.IfKeyword, VBK.ElseKeyword, VBK.ElseIfKeyword, VBK.SelectKeyword, VBK.CaseKeyword, VBK.ForKeyword,
            VBK.EachKeyword, VBK.NextKeyword, VBK.DoKeyword, VBK.LoopKeyword, VBK.WhileKeyword, VBK.UntilKeyword,
            VBK.ExitKeyword, VBK.ContinueKeyword, VBK.ReturnKeyword, VBK.GoToKeyword, VBK.ThrowKeyword, VBK.TryKeyword,
            VBK.CatchKeyword, VBK.FinallyKeyword, VBK.YieldKeyword,
        ];

        private static bool IsControl(VBK kind, SyntaxToken token) => kind == VBK.EndKeyword
            ? token.Parent is VBS.EndBlockStatementSyntax end && s_control.Contains((VBK)end.BlockKeyword.RawKind)
            : s_control.Contains(kind);

        private static string? Identifier(SyntaxToken token) => token.Parent switch
        {
            VBS.ClassStatementSyntax or VBS.ModuleStatementSyntax => "class",
            VBS.StructureStatementSyntax => "struct",
            VBS.InterfaceStatementSyntax => "interface",
            VBS.EnumStatementSyntax => "enum",
            VBS.DelegateStatementSyntax => "delegate",
            VBS.TypeParameterSyntax => "typeParameter",
            VBS.MethodStatementSyntax or VBS.DeclareStatementSyntax => "method",
            VBS.PropertyStatementSyntax => "property",
            VBS.EventStatementSyntax => "event",
            VBS.EnumMemberDeclarationSyntax => "enumMember",
            VBS.ModifiedIdentifierSyntax { Parent: VBS.VariableDeclaratorSyntax { Parent: var declaration } } => declaration switch
            {
                VBS.FieldDeclarationSyntax field => field.Modifiers.Any(modifier => modifier.RawKind == (int)VBK.ConstKeyword)
                    ? "constant" : "field",
                VBS.LocalDeclarationStatementSyntax local when local.Modifiers.Any(modifier => modifier.RawKind == (int)VBK.ConstKeyword) => "constant",
                _ => null,
            },
            VBS.SimpleNameSyntax name => Name(name),
            _ => null,
        };

        private static string? Name(VBS.SimpleNameSyntax name)
        {
            VBS.ExpressionSyntax callee = name.Parent is VBS.MemberAccessExpressionSyntax access && access.Name == name ? access : name;
            if (callee.Parent is VBS.InvocationExpressionSyntax invocation && invocation.Expression == callee)
                return "method";

            return name is VBS.GenericNameSyntax || IsType(name) ? "class" : null;
        }

        private static bool IsType(VBS.SimpleNameSyntax name)
        {
            SyntaxNode type = name;
            while (true)
            {
                switch (type.Parent)
                {
                    case VBS.QualifiedNameSyntax qualified:
                        if (qualified.Right != type)
                            return false;
                        type = qualified;
                        continue;
                    case VBS.NullableTypeSyntax or VBS.ArrayTypeSyntax:
                        type = type.Parent;
                        continue;
                }

                break;
            }

            return type.Parent switch
            {
                VBS.SimpleAsClauseSyntax clause => clause.Type == type,
                VBS.ObjectCreationExpressionSyntax creation => creation.Type == type,
                VBS.ArrayCreationExpressionSyntax creation => creation.Type == type,
                VBS.InheritsStatementSyntax or VBS.ImplementsStatementSyntax or VBS.TypeArgumentListSyntax
                    or VBS.TypeConstraintSyntax or VBS.AttributeSyntax => true,
                VBS.TypeOfExpressionSyntax typeOf => typeOf.Type == type,
                VBS.GetTypeExpressionSyntax getType => getType.Type == type,
                VBS.CastExpressionSyntax cast => cast.Type == type,
                _ => false,
            };
        }
    }
}
