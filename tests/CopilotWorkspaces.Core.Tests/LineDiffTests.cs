namespace CopilotWorkspaces.Core.Tests;

[TestClass]
public sealed class LineDiffTests
{
    [TestMethod]
    public void RowsPairReplacedLinesAndNumberBothSides()
    {
        var rows = LineDiff.Rows(["a", "b", "c", "d"], ["a", "B", "c", "d", "e"]);
        CollectionAssert.AreEqual(new[]
        {
            new ProjectedDiffLine("a", "a", 1, 1, DiffKind.Context, DiffKind.Context),
            new ProjectedDiffLine("b", "B", 2, 2, DiffKind.Removed, DiffKind.Added),
            new ProjectedDiffLine("c", "c", 3, 3, DiffKind.Context, DiffKind.Context),
            new ProjectedDiffLine("d", "d", 4, 4, DiffKind.Context, DiffKind.Context),
            new ProjectedDiffLine("", "e", null, 5, DiffKind.Context, DiffKind.Added),
        }, rows.ToArray());
        CollectionAssert.AreEqual(new[] { 0, -1, 2, 3, -1 }, LineDiff.MapRightToLeft(["a", "b", "c", "d"], ["a", "B", "c", "d", "e"]));
    }

    [TestMethod]
    public void MatchesALongestCommonSubsequence()
    {
        var random = new Random(1234);
        for (var test = 0; test < 3_000; test++)
        {
            var left = Lines(random.Next(0, 14));
            var right = random.Next(3) == 0 ? Mutate(left) : Lines(random.Next(0, 14));
            var matches = LineDiff.Matches(left, right);

            Assert.AreEqual(Lcs(left, right), matches.Count, $"{string.Join("", left)} vs {string.Join("", right)}");
            for (var i = 0; i < matches.Count; i++)
            {
                Assert.AreEqual(left[matches[i].Left], right[matches[i].Right]);
                if (i > 0)
                    Assert.IsTrue(matches[i].Left > matches[i - 1].Left && matches[i].Right > matches[i - 1].Right);
            }

            var rows = LineDiff.Rows(left, right);
            CollectionAssert.AreEqual(left, rows.Where(row => row.LeftNumber.HasValue).Select(row => row.Left).ToArray());
            CollectionAssert.AreEqual(right, rows.Where(row => row.RightNumber.HasValue).Select(row => row.Right).ToArray());
        }

        string[] Lines(int count) => [.. Enumerable.Range(0, count).Select(_ => "abc"[random.Next(3)].ToString())];

        string[] Mutate(string[] source)
        {
            var list = source.ToList();
            for (var edits = random.Next(1, 4); edits > 0; edits--)
            {
                if (list.Count > 0 && random.Next(2) == 0)
                    list.RemoveAt(random.Next(list.Count));
                else
                    list.Insert(random.Next(list.Count + 1), "abcd"[random.Next(4)].ToString());
            }

            return [.. list];
        }

        static int Lcs(string[] a, string[] b)
        {
            var table = new int[a.Length + 1, b.Length + 1];
            for (var i = 1; i <= a.Length; i++)
            {
                for (var j = 1; j <= b.Length; j++)
                    table[i, j] = a[i - 1] == b[j - 1] ? table[i - 1, j - 1] + 1 : Math.Max(table[i - 1, j], table[i, j - 1]);
            }

            return table[a.Length, b.Length];
        }
    }

    [TestMethod]
    public void LargeFilesWithFewEditsAreFast()
    {
        var left = Enumerable.Range(0, 50_000).Select(i => $"line {i}").ToArray();
        var right = left.ToList();
        right.RemoveAt(10);
        right.Insert(25_000, "inserted");
        right[40_000] = "changed";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var map = LineDiff.MapRightToLeft(left, right);
        Assert.IsLessThan(1_000, watch.ElapsedMilliseconds);
        Assert.AreEqual(11, map[10]);
        Assert.AreEqual(-1, map[25_000]);
        Assert.AreEqual(-1, map[40_000]);
        Assert.AreEqual(49_999, map[^1]);
    }

    [TestMethod]
    public void ReplacingRightLinesKeepsAValidDiff()
    {
        var random = new Random(4321);
        for (var run = 0; run < 2_000; run++)
        {
            var left = Lines(random.Next(0, 10));
            var right = Lines(random.Next(1, 10));
            var rows = LineDiff.Rows(left, right);
            var first = random.Next(1, right.Length + 1);
            var removed = random.Next(1, right.Length - first + 2);
            var inserted = Lines(random.Next(1, 5));
            var patched = LineDiff.ReplaceRight(rows, first, removed, inserted);
            Assert.IsNotNull(patched);
            string[] expected = [.. right.Take(first - 1), .. inserted, .. right.Skip(first - 1 + removed)];

            var (result, start, oldCount, newCount) = patched.Value;
            Assert.AreEqual(rows.Count - oldCount + newCount, result.Count);
            CollectionAssert.AreEqual(rows.Take(start).ToArray(), result.Take(start).ToArray());
            CollectionAssert.AreEqual(expected, result.Where(row => row.RightNumber.HasValue).Select(row => row.Right).ToArray());
            CollectionAssert.AreEqual(Enumerable.Range(1, expected.Length).ToArray(),
                result.Where(row => row.RightNumber.HasValue).Select(row => row.RightNumber!.Value).ToArray());
            CollectionAssert.AreEqual(left, result.Where(row => row.LeftNumber.HasValue).Select(row => row.Left).ToArray());
            CollectionAssert.AreEqual(Enumerable.Range(1, left.Length).ToArray(),
                result.Where(row => row.LeftNumber.HasValue).Select(row => row.LeftNumber!.Value).ToArray());
            foreach (var row in result)
            {
                var unchanged = row.LeftKind == DiffKind.Context && row.RightKind == DiffKind.Context;
                Assert.AreEqual(unchanged, row.LeftNumber.HasValue && row.RightNumber.HasValue && row.Left == row.Right
                    && row.LeftKind != DiffKind.Removed, $"Run {run}: {row}");
                Assert.AreEqual(row.LeftNumber.HasValue && !unchanged, row.LeftKind == DiffKind.Removed);
                Assert.AreEqual(row.RightNumber.HasValue && !unchanged, row.RightKind == DiffKind.Added);
            }
        }

        Assert.IsNull(LineDiff.ReplaceRight(LineDiff.Rows(["a"], ["a"]), 2, 1, ["b"]));

        string[] Lines(int count) => [.. Enumerable.Range(0, count).Select(_ => "abc"[random.Next(3)].ToString())];
    }
}
