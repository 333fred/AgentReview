using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CopilotWorkspaces.Core.Tests;

[TestClass]
public sealed class EditorModelTests
{
    [TestMethod]
    public void HeightChangesPreserveOffsetLookupAndBlockBoundaries()
    {
        var index = new BlockHeightIndex([40, 100, 25, 300]);
        Assert.AreEqual(0, index.FindBlock(-1));
        Assert.AreEqual(0, index.FindBlock(39.9));
        Assert.AreEqual(1, index.FindBlock(40));
        Assert.AreEqual(3, index.FindBlock(1000));

        index.SetHeight(1, 180);
        Assert.AreEqual(220, index.GetTop(2));
        Assert.AreEqual(2, index.FindBlock(220));
        Assert.AreEqual(545, index.TotalHeight);
        Assert.AreEqual(-1, new BlockHeightIndex([]).FindBlock(0));
    }

    [TestMethod]
    public void SplitDiffPairsChangesWithoutLosingSourceLineNumbers()
    {
        var rows = DiffProjection.Parse("""
            diff --git a/test.cs b/test.cs
            --- a/test.cs
            +++ b/test.cs
            @@ -8,4 +8,5 @@
             before
            -old
            +new
            +extra
             after
            @@ -30 +31 @@
            -last
            +replacement
            """);
        var projected = DiffProjection.Split(rows);
        var replacement = projected.Single(row => row.Left == "old");
        Assert.AreEqual("new", replacement.Right);
        Assert.AreEqual(9, replacement.LeftNumber);
        Assert.AreEqual(9, replacement.RightNumber);
        var insertion = projected.Single(row => row.Right == "extra");
        Assert.IsNull(insertion.LeftNumber);
        Assert.AreEqual(10, insertion.RightNumber);
        var context = projected.Single(row => row.Left == "after");
        Assert.AreEqual(10, context.LeftNumber);
        Assert.AreEqual(11, context.RightNumber);
        var last = projected.Single(row => row.Left == "last");
        Assert.AreEqual(30, last.LeftNumber);
        Assert.AreEqual(31, last.RightNumber);
    }

    [TestMethod]
    public void MissingFinalNewlineDoesNotConsumeASourceLine()
    {
        var projected = DiffProjection.Split(DiffProjection.Parse(
            "@@ -1 +1 @@\n-old\n\\ No newline at end of file\n+new\n\\ No newline at end of file\n"));
        Assert.AreEqual(1, projected.Single(row => row.Left == "old").LeftNumber);
        Assert.AreEqual(1, projected.Single(row => row.Right == "new").RightNumber);
    }

    [TestMethod]
    public void ExpandToFileFillsUnchangedLinesAroundHunksWithBothSidesNumbered()
    {
        var hunks = DiffProjection.Split(DiffProjection.Parse(
            "diff --git a/f b/f\n@@ -2 +2,2 @@\n-two\n+TWO\n+inserted\n@@ -5 +5,0 @@\n-five\n"));
        var expanded = DiffProjection.ExpandToFile(hunks, "one\r\nTWO\r\ninserted\r\nthree\r\nfour\r\nsix\r\n");

        Assert.IsNotNull(expanded);
        CollectionAssert.AreEqual(new (int?, string, int?)[]
        {
            (1, "one", 1), (2, "TWO", 2), (null, "inserted", 3), (3, "three", 4),
            (4, "four", 5), (5, "", null), (6, "six", 6),
        }, expanded.Select(line => (line.LeftNumber, line.Right, line.RightNumber)).ToArray());
        Assert.IsFalse(expanded.Any(line => line.IsHeader));
    }

    [TestMethod]
    public void ExpandToFileRejectsAHeadThatDoesNotMatchThePatch()
    {
        var hunks = DiffProjection.Split(DiffProjection.Parse("@@ -2 +2 @@\n-old\n+new\n"));
        Assert.IsNull(DiffProjection.ExpandToFile(hunks, "one\nsomething else\n"));
    }
}
