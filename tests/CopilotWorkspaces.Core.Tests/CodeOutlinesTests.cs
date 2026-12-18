namespace CopilotWorkspaces.Core.Tests;

[TestClass]
public sealed class CodeOutlinesTests
{
    [TestMethod]
    public void CSharpScopesStartAfterAttributesAndSymbolsIncludeLocals()
    {
        var outline = CodeOutlines.Analyze("A.cs", """
            namespace N
            {
                class C
                {
                    [Obsolete]
                    void M(int count)
                    {
                        if (count > 0)
                        {
                            var total = count;
                        }
                    }
                }
            }
            """, CancellationToken.None);

        CollectionAssert.AreEqual(new OutlineScope[] { new(0, 13), new(2, 12), new(5, 11), new(7, 10) }, outline.Scopes.ToArray());
        CollectionAssert.AreEqual(new[] { ("C", "class"), ("M", "method"), ("count", "parameter"), ("total", "variable") },
            outline.Symbols.Select(symbol => (symbol.Name, symbol.Kind)).ToArray());
        Assert.AreEqual(new OutlineSymbol("total", "variable", 9, 20), outline.Symbols[^1]);
    }

    [TestMethod]
    public void VisualBasicBlocksAreScopes()
    {
        var outline = CodeOutlines.Analyze("A.vb", """
            Class C
                Sub M()
                    Dim x = 1
                    If x > 0 Then
                        x = 2
                    End If
                End Sub
            End Class
            """, CancellationToken.None);

        CollectionAssert.AreEqual(new OutlineScope[] { new(0, 7), new(1, 6), new(3, 5) }, outline.Scopes.ToArray());
        CollectionAssert.AreEqual(new[] { "C", "M", "x" }, outline.Symbols.Select(symbol => symbol.Name).ToArray());
    }

    [TestMethod]
    public void OtherLanguagesUseIndentationAndDeclarationKeywords()
    {
        var outline = CodeOutlines.Analyze("a.py", "class A:\n    def f(self):\n\n        return 1\n\nfunction g() {\n  x()\n}\n", CancellationToken.None);

        CollectionAssert.AreEqual(new OutlineScope[] { new(0, 3), new(1, 3), new(5, 7) }, outline.Scopes.ToArray());
        CollectionAssert.AreEqual(new[] { ("A", 0, 6), ("f", 1, 8), ("g", 5, 9) },
            outline.Symbols.Select(symbol => (symbol.Name, symbol.Line, symbol.Column)).ToArray());
    }

    [TestMethod]
    public void WordAtFindsTheNameUnderOrJustBeforeTheColumn()
    {
        Assert.AreEqual((4, 5), CodeOutlines.WordAt("var total = 1;", 6));
        Assert.AreEqual((4, 5), CodeOutlines.WordAt("var total = 1;", 9));
        Assert.IsNull(CodeOutlines.WordAt("var total = 1;", 11));
        Assert.IsNull(CodeOutlines.WordAt("x = 42", 4));
    }

    [TestMethod]
    public void OccurrencesSkipStringsAndCommentsInCSharpButNotElsewhere()
    {
        var csharp = CodeOutlines.Occurrences("A.cs", "var @count = 1;\n// count\nvar s = \"count\" + count;", "count", CancellationToken.None);
        CollectionAssert.AreEqual(new[] { 0, 2 }, csharp.Keys.Order().ToArray());
        CollectionAssert.AreEqual(new[] { (5, 5) }, csharp[0]);
        CollectionAssert.AreEqual(new[] { (18, 5) }, csharp[2]);

        var text = CodeOutlines.Occurrences("a.py", "count = counts + count # count", "count", CancellationToken.None);
        CollectionAssert.AreEqual(new[] { (0, 5), (17, 5), (25, 5) }, text[0]);
    }
}
