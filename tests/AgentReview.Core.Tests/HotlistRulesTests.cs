using AgentReview.Core.Hotlist;

namespace AgentReview.Core.Tests;

[TestClass]
public sealed class HotlistRulesTests
{
    [TestMethod]
    [DataRow("Localized file check-in by OneLocBuild Task: Build definition ID 327: Build ID 3151958", true)]
    [DataRow("[release/dev16.11-vs-deps] Update dependencies from dotnet/arcade", true)]
    [DataRow("[main] Update dependencies from dotnet/arcade", true)]
    [DataRow("Fix localization test failures", false)]
    [DataRow("[main] Update dependencies from dotnet/runtime", false)]
    [DataRow("Fix arcade dependency update failures", false)]
    [DataRow("[a] [b] Update dependencies from dotnet/arcade", false, DisplayName = "Only one bracket is stripped")]
    [DataRow("[] Update dependencies from dotnet/arcade", false, DisplayName = "Empty brackets aren't a prefix")]
    [DataRow("[main]Update dependencies from dotnet/arcade", true, DisplayName = "No space after the bracket")]
    [DataRow("Update dependencies from dotnet/arcade and more", false, DisplayName = "Whole entry with a suffix")]
    [DataRow("Fix: Localized file check-in by OneLocBuild Task: 1", false, DisplayName = "Prefix entry mid-title")]
    [DataRow("UPDATE DEPENDENCIES FROM DOTNET/ARCADE", true, DisplayName = "Whole entry in another case")]
    [DataRow("localized FILE check-in by onelocbuild task: 1", true, DisplayName = "Prefix entry in another case")]
    public void DefaultsRecognizeReferenceAutomatedUpdates(string title, bool automated) =>
        Assert.AreEqual(automated, HotlistRuleSet.Roslyn.IsAutomatedUpdate(title));

    [TestMethod]
    [DataRow("bump", true)]
    [DataRow("Bump foo to 2.0", true)]
    [DataRow("sync", true)]
    [DataRow("Sync from main", false)]
    [DataRow("Resync", false)]
    public void EntriesMatchTheStartOrTheWholeTitle(string title, bool automated)
    {
        var rules = HotlistRuleSet.Create("github.com", 1, "o/r", "o/t", [],
            [new("Bump", HotlistTitleMatch.Prefix), new("SYNC", HotlistTitleMatch.Whole)], out _)!;
        Assert.AreEqual(automated, rules.IsAutomatedUpdate(title));
    }

    [TestMethod]
    public void InvalidFieldsAreEachReported()
    {
        var ruleSet = HotlistRuleSet.Create("ghe.example.com", 0, "nope", "bad team", ["dotnet/a", "DOTNET/A", "x", null],
        [
            new("", HotlistTitleMatch.Prefix),
            new(" padded", HotlistTitleMatch.Whole),
            new("Title", HotlistTitleMatch.Prefix),
            new("TITLE", HotlistTitleMatch.Prefix),
            new("title", HotlistTitleMatch.Whole),
            null,
            new("Other", (HotlistTitleMatch)7),
        ], out var errors);

        Assert.IsNull(ruleSet);
        CollectionAssert.AreEqual(new[]
        {
            "Host", "RepositoryId", "Repository", "EligibilityTeam", "MentionAuthorTeams[1]", "MentionAuthorTeams[2]",
            "MentionAuthorTeams[3]", "AutomatedTitles[0]", "AutomatedTitles[1]", "AutomatedTitles[3]",
            "AutomatedTitles[5]", "AutomatedTitles[6]",
        }, errors.Select(error => error.Field).ToArray());
    }

    [TestMethod]
    [DataRow("dotnet/roslyn-compiler", true)]
    [DataRow("dotnet/roslyn-compiler\n", false)]
    [DataRow("dotnet\n/roslyn-compiler", false)]
    [DataRow("dotnet/roslyn compiler", false)]
    [DataRow("dotnet/rósly", false)]
    [DataRow("-dotnet/roslyn", false)]
    [DataRow("dotnet/roslyn/ide", false)]
    public void TeamsMustBeOrganizationAndSlug(string text, bool valid) =>
        Assert.AreEqual(valid, HotlistTeam.TryParse(text, out _));

    [TestMethod]
    public void RepositoriesCanHaveOnlyOneRuleSet()
    {
        var first = HotlistRuleSet.Create("GitHub.com", 5, "o/one", "o/t", [], [], out _)!;
        var second = HotlistRuleSet.Create("github.com", 6, "o/two", "o/t", [], [], out _)!;
        var renamed = HotlistRuleSet.Create("github.com", 5, "o/renamed", "o/t", [], [], out _)!;

        Assert.IsNull(HotlistRules.Create([first, second, renamed], out var errors));
        Assert.AreEqual("RuleSets[2]", Assert.ContainsSingle(errors).Field);
        Assert.IsNotNull(HotlistRules.Create([first, second], out _));
    }
}
