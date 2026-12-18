using CopilotWorkspaces.Core;

namespace CopilotWorkspaces.Core.Tests;

[TestClass]
public sealed class RoslynHighlightingTests
{
    private static Dictionary<string, SyntaxKind> Styles(string path, string source)
    {
        var lines = source.Split('\n');
        var result = new Dictionary<string, SyntaxKind>();
        foreach (var (line, spans) in RoslynHighlighting.Highlight(path, source, CancellationToken.None))
        {
            foreach (var span in spans)
                result.TryAdd(lines[line].Substring(span.Start, span.Length), span.Kind);
        }

        return result;
    }

    [TestMethod]
    public void CSharpKeywordsTypesAndCallsTakeTheirStyles()
    {
        var styles = Styles("Sample.cs", """
            using System.Collections.Generic;
            namespace Demo;
            public sealed class Widget<T> : IComparable<Widget<T>>
            {
                private const int Limit = 4;
                private readonly List<T> _items = new();
                public int Count { get; }
                public Widget(object value, dynamic other)
                {
                    var name = nameof(Count);
                    if (value is string text)
                        return;
                    Console.WriteLine(text?.Trim());
                }
            }
            """);

        Assert.AreEqual(SyntaxKind.Keyword, styles["using"]);
        Assert.AreEqual(SyntaxKind.Keyword, styles["object"]);
        Assert.AreEqual(SyntaxKind.Keyword, styles["dynamic"]);
        Assert.AreEqual(SyntaxKind.Keyword, styles["var"]);
        Assert.AreEqual(SyntaxKind.Keyword, styles["nameof"]);
        Assert.AreEqual(SyntaxKind.ControlKeyword, styles["if"]);
        Assert.AreEqual(SyntaxKind.ControlKeyword, styles["return"]);
        Assert.AreEqual(SyntaxKind.Type, styles["Widget"]);
        Assert.AreEqual(SyntaxKind.Type, styles["T"]);
        Assert.AreEqual(SyntaxKind.Type, styles["IComparable"]);
        Assert.AreEqual(SyntaxKind.Type, styles["List"]);
        Assert.AreEqual(SyntaxKind.Constant, styles["Limit"]);
        Assert.AreEqual(SyntaxKind.Member, styles["_items"]);
        Assert.AreEqual(SyntaxKind.Member, styles["Count"]);
        Assert.AreEqual(SyntaxKind.Function, styles["WriteLine"]);
        Assert.AreEqual(SyntaxKind.Function, styles["Trim"]);
        Assert.AreEqual(SyntaxKind.Number, styles["4"]);
        Assert.IsFalse(styles.ContainsKey("System"), "Namespaces stay plain.");
        Assert.IsFalse(styles.ContainsKey("Console"), "A name that may be a value or a type stays plain.");
        Assert.IsFalse(styles.ContainsKey("name"), "Locals stay plain.");
    }

    [TestMethod]
    public void MultilineTokensSplitByLineAndEscapesStandOut()
    {
        var source = "/// <summary>Doc</summary>\nvar a = \"x\\ty\";\nvar b = @\"one\r\n\"\"two\"\"\";\n#if !DEBUG\nvar c = $\"{a}{{\";\n#endif\n/* one\n   two */";
        var spans = RoslynHighlighting.Highlight("Sample.cs", source, CancellationToken.None);
        var lines = source.Split('\n');
        string[] Text(int line, SyntaxKind kind) => spans[line].Where(span => span.Kind == kind)
            .Select(span => lines[line].Substring(span.Start, span.Length)).ToArray();

        CollectionAssert.AreEqual(new[] { "/// <summary>Doc</summary>" }, Text(0, SyntaxKind.Comment));
        CollectionAssert.AreEqual(new[] { "\"x", "y\"" }, Text(1, SyntaxKind.String));
        CollectionAssert.AreEqual(new[] { "\\t" }, Text(1, SyntaxKind.Special));
        CollectionAssert.AreEqual(new[] { "@\"one" }, Text(2, SyntaxKind.String), "Line breaks are never part of a span.");
        CollectionAssert.AreEqual(new[] { "\"\"", "\"\"" }, Text(3, SyntaxKind.Special));
        CollectionAssert.AreEqual(new[] { "#", "if" }, Text(4, SyntaxKind.Keyword));
        CollectionAssert.AreEqual(new[] { "{{" }, Text(5, SyntaxKind.Special));
        CollectionAssert.AreEqual(new[] { "   two */" }, Text(8, SyntaxKind.Comment));
    }

    [TestMethod]
    public void SpansNeverIncludeCarriageReturnsOrRawEscapes()
    {
        var source = "var a = @\"x\ry\";\nvar b = $\"\"\"{a:\\x}\"\"\";";
        var spans = RoslynHighlighting.Highlight("Sample.cs", source, CancellationToken.None);
        var lines = source.Split('\n');

        Assert.IsTrue(spans[0].All(span => !lines[0].AsSpan(span.Start, span.Length).Contains('\r')));
        Assert.IsFalse(spans[1].Any(span => span.Kind == SyntaxKind.Special), "Raw strings have no escapes, even in a format clause.");
    }

    [TestMethod]
    public void VisualBasicIsHighlighted()
    {
        var styles = Styles("Module1.vb", """"
            Imports System
            Public Class Greeter
                Private Const Times As Integer = 3
                Public Function Greet(name As String) As String
                    If name Is Nothing Then Return "Hi ""you"""
                    Console.WriteLine(name)
                    Return $"Hello {name}"
                End Function
            End Class
            """");

        Assert.AreEqual(SyntaxKind.Keyword, styles["Imports"]);
        Assert.AreEqual(SyntaxKind.Keyword, styles["Integer"]);
        Assert.AreEqual(SyntaxKind.ControlKeyword, styles["If"]);
        Assert.AreEqual(SyntaxKind.ControlKeyword, styles["Return"]);
        Assert.AreEqual(SyntaxKind.Type, styles["Greeter"]);
        Assert.AreEqual(SyntaxKind.Constant, styles["Times"]);
        Assert.AreEqual(SyntaxKind.Function, styles["Greet"]);
        Assert.AreEqual(SyntaxKind.Function, styles["WriteLine"]);
        Assert.AreEqual(SyntaxKind.Special, styles["\"\""]);
        Assert.AreEqual(SyntaxKind.Number, styles["3"]);
    }
}
