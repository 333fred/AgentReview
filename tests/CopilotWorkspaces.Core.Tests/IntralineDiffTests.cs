using CopilotWorkspaces.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CopilotWorkspaces.Core.Tests;

[TestClass]
public sealed class IntralineDiffTests
{
    [TestMethod]
    public void ChangedWordsStandOutWithinAPairedLine()
    {
        var lines = LineDiff.Rows(["var total = Sum(items);"], ["var count = Sum(items);"]);
        var (left, right) = IntralineDiff.Compute(lines);
        Assert.AreEqual("total", Text(lines[0].Left, left[0]));
        Assert.AreEqual("count", Text(lines[0].Right, right[0]));
    }

    [TestMethod]
    public void ReflowedParametersMatchAcrossLinesAndOnlyTheNewOneStandsOut()
    {
        var lines = LineDiff.Rows(
            ["class C", "{", "    void M(int a, string b)", "}"],
            ["class C", "{", "    void M(", "        int a,", "        string b,", "        bool c)", "}"]);
        var (left, right) = IntralineDiff.Compute(lines);

        Assert.AreEqual(0, left.Count, "Every token of the old signature survives.");
        var shown = right.SelectMany(pair => pair.Value.Select(change => Text(lines[pair.Key].Right, [change]))).ToArray();
        CollectionAssert.AreEqual(new[] { ",", "bool c" }, shown);
    }

    [TestMethod]
    public void WhitespaceShowsOnlyWhenNothingElseChanged()
    {
        var lines = LineDiff.Rows(["if (x)  return;"], ["if (x) return;"]);
        var (left, right) = IntralineDiff.Compute(lines);
        Assert.AreEqual("  ", Text(lines[0].Left, left[0]));
        Assert.AreEqual(" ", Text(lines[0].Right, right[0]));
    }

    [TestMethod]
    public void PureInsertionsAndUnrelatedRewritesAreLeftToTheLineColor()
    {
        var inserted = LineDiff.Rows(["a"], ["a", "b"]);
        Assert.AreEqual(0, IntralineDiff.Compute(inserted).Right.Count);

        var rewritten = LineDiff.Rows(["alpha beta"], ["gamma delta"]);
        var (left, right) = IntralineDiff.Compute(rewritten);
        Assert.AreEqual(0, left.Count + right.Count);
    }

    [TestMethod]
    public void BlankLineWhitespaceAndSurrogatePairsAreWholeChanges()
    {
        var blank = LineDiff.Rows(["a", "", "b"], ["a", "  ", "b"]);
        Assert.AreEqual("  ", Text(blank[1].Right, IntralineDiff.Compute(blank).Right[1]));

        var emoji = LineDiff.Rows(["x = \"😀\";"], ["x = \"😁\";"]);
        var (left, right) = IntralineDiff.Compute(emoji);
        Assert.AreEqual("😀", Text(emoji[0].Left, left[0]));
        Assert.AreEqual("😁", Text(emoji[0].Right, right[0]));
    }

    [TestMethod]
    public void AMissingFinalNewlineDoesNotSplitAReplacement()
    {
        var lines = DiffProjection.Split(DiffProjection.Parse(
            "@@ -1 +1 @@\n-return total;\n\\ No newline at end of file\n+return count;\n\\ No newline at end of file\n"));
        var (_, right) = IntralineDiff.Compute(lines);
        var row = lines.ToList().FindIndex(line => line.Right == "return count;");
        Assert.AreEqual("count", Text(lines[row].Right, right[row]));
    }

    private static string Text(string line, List<IntralineChange> changes) =>
        string.Join("|", changes.Select(change => line.Substring(change.Start, change.Length)));
}
