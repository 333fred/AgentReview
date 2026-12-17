using CopilotWorkspaces.Core.Search;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CopilotWorkspaces.Core.Tests;

[TestClass]
public sealed class FuzzyMatcherTests
{
    [TestMethod]
    public void BoundariesAndHumpsOutrankScatteredMatches()
    {
        string[] paths = ["src/drawer.cs", "src/Desktop/ReviewWindow.cs", "docs/rewind.md"];
        var ranked = FuzzyMatcher.Rank(paths, path => path, FuzzyQuery.Parse("rw"), 10);
        Assert.AreEqual("src/Desktop/ReviewWindow.cs", ranked[0]);

        var positions = new List<int>();
        Assert.IsTrue(FuzzyMatcher.TryMatch(FuzzyQuery.Parse("rw"), "src/Desktop/ReviewWindow.cs", out _, positions));
        CollectionAssert.AreEqual(new[] { 12, 18 }, positions);
    }

    [TestMethod]
    public void FileNamesOutrankDirectoriesWithTheSameLetters()
    {
        string[] paths = ["parser/tests/readme.md", "src/App/Parser.cs"];
        Assert.AreEqual("src/App/Parser.cs", FuzzyMatcher.Rank(paths, path => path, FuzzyQuery.Parse("parser.cs"), 10)[0]);
    }

    [TestMethod]
    public void UppercaseMakesATermCaseSensitive()
    {
        Assert.IsFalse(FuzzyMatcher.TryMatch(FuzzyQuery.Parse("Rev"), "review.md", out _));
        Assert.IsTrue(FuzzyMatcher.TryMatch(FuzzyQuery.Parse("rev"), "Review.md", out _));
    }

    [TestMethod]
    public void EveryTermMustMatch()
    {
        string[] paths = ["src/Lib/Parser.cs", "src/App/Parser.cs"];
        CollectionAssert.AreEqual(new[] { "src/App/Parser.cs" },
            FuzzyMatcher.Rank(paths, path => path, FuzzyQuery.Parse("app pars"), 10).ToArray());
    }

    [TestMethod]
    public void RankKeepsTheBestAndPrefersShorterTies()
    {
        string[] names = ["abc_long", "abc", "xyz", "abc_longer"];
        CollectionAssert.AreEqual(new[] { "abc", "abc_long" },
            FuzzyMatcher.Rank(names, name => name, FuzzyQuery.Parse("abc"), 2).ToArray());
        CollectionAssert.AreEqual(names.Take(3).ToArray(), FuzzyMatcher.Rank(names, name => name, FuzzyQuery.Empty, 3).ToArray());
    }

    [TestMethod]
    public void ExtendingAQueryNarrowsIt()
    {
        Assert.IsTrue(FuzzyQuery.Parse("par").Narrows(FuzzyQuery.Parse("pa")));
        Assert.IsTrue(FuzzyQuery.Parse("pa cs").Narrows(FuzzyQuery.Parse("pa")));
        Assert.IsFalse(FuzzyQuery.Parse("p").Narrows(FuzzyQuery.Parse("pa")));
        Assert.IsFalse(FuzzyQuery.Parse("xa").Narrows(FuzzyQuery.Parse("pa")));
    }

    [TestMethod]
    public void FindsTheBestAlignmentWhenALaterRunOutscoresAnEarlierPrefix()
    {
        var positions = new List<int>();
        Assert.IsTrue(FuzzyMatcher.TryMatch(FuzzyQuery.Parse("a//bb"), "BA_/BA//BbBB", out var score, positions));
        Assert.AreEqual(BruteForce("a//bb", "BA_/BA//BbBB"), score);
        CollectionAssert.AreEqual(new[] { 1, 3, 7, 8, 9 }, positions);
    }

    [TestMethod]
    public void MatchesAnExhaustiveSearchOnRandomText()
    {
        var random = new Random(7);
        const string alphabet = "aAbB/_.";
        for (var i = 0; i < 2000; i++)
        {
            var candidate = new string([.. Enumerable.Range(0, random.Next(1, 12)).Select(_ => alphabet[random.Next(alphabet.Length)])]);
            var term = new string([.. Enumerable.Range(0, random.Next(1, 5)).Select(_ => "ab/_."[random.Next(5)])]);
            var expected = BruteForce(term, candidate);
            var matched = FuzzyMatcher.TryMatch(FuzzyQuery.Parse(term), candidate, out var score);
            Assert.AreEqual(expected is not null, matched, $"{term} in {candidate}");
            if (expected is { } best)
                Assert.AreEqual(best, score, $"{term} in {candidate}");
        }
    }

    // Scores every alignment under the matcher's rules: 16 per character, a first-character bonus doubled, runs scoring
    // the larger of their own, their starting, and the consecutive (4) bonus, and gaps costing 3 plus 1 per extra character.
    private static int? BruteForce(string term, string candidate)
    {
        int? best = null;
        Search(0, -1, 0, 0);
        return best;

        void Search(int j, int previous, int score, int runBonus)
        {
            if (j == term.Length)
            {
                best = best is { } b ? Math.Max(b, score) : score;
                return;
            }

            for (var x = previous + 1; x < candidate.Length; x++)
            {
                if (char.ToLowerInvariant(candidate[x]) != char.ToLowerInvariant(term[j]))
                    continue;

                var bonus = Bonus(candidate, x);
                if (j == 0)
                    Search(1, x, 16 + bonus * 2, bonus);
                else if (x == previous + 1)
                    Search(j + 1, x, score + 16 + Math.Max(Math.Max(bonus, runBonus), 4), runBonus);
                else
                    Search(j + 1, x, score - 3 - (x - previous - 2) + 16 + bonus, bonus);
            }
        }

        static int Bonus(string text, int index)
        {
            if (index == 0)
                return 8;
            var previous = text[index - 1];
            if (previous is '/' or '\\')
                return 9;
            if (previous is ' ' or '_' or '-' or '.' or ':' or '#' or '(' or ',')
                return 8;
            return char.IsLower(previous) && char.IsUpper(text[index]) || !char.IsDigit(previous) && char.IsDigit(text[index]) ? 7 : 0;
        }
    }
}