using System.Text;
using AgentReview.Core.Hotlist;

namespace AgentReview.Core.Tests;

[TestClass]
public sealed class HotlistRulesStoreTests
{
    private string _root = null!;

    private string FilePath => Path.Combine(_root, "nested", "hotlist-rules.json");

    [TestInitialize]
    public void Initialize() => _root = Directory.CreateTempSubdirectory("hotlist-rules-").FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    private static HotlistRules Custom() => HotlistRules.Create(
    [
        HotlistRuleSet.Create("github.com", 29078997, "dotnet/roslyn", "dotnet/other",
            ["dotnet/roslyn-ide"], [new("Nightly sync", HotlistTitleMatch.Whole), new("Bump", HotlistTitleMatch.Prefix)], out _)!,
        HotlistRuleSet.Create("GitHub.com", 42, "o/r", "o/t", [], [], out _)!,
    ], out _)!;

    private static string Describe(HotlistRules? rules) => rules is null ? "null" : string.Join("; ", rules.RuleSets.Select(set =>
        $"{set.Key} {set.Repository} {set.EligibilityTeam} [{string.Join(",", set.MentionAuthorTeams)}] " +
        $"[{string.Join(",", set.AutomatedTitles.Select(title => $"{title.Match}:{title.Text}"))}]"));

    [TestMethod]
    public void BaseFormatRulesStillLoadAndSaveUnderGitHubDotCom()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, """{"version":1,"ruleSets":[{"host":"GitHub.com","repositoryId":42,"repository":"o/r","eligibilityTeam":"o/t","mentionAuthorTeams":["o/m"],"automatedTitles":[{"text":"Bump","match":"prefix"}]}]}""");

        var loaded = new HotlistRulesStore(FilePath).Load();
        Assert.IsNull(loaded.Error);
        Assert.AreEqual("github.com/42 o/r o/t [o/m] [Prefix:Bump]", Describe(loaded.Rules));
        new HotlistRulesStore(FilePath).Save(loaded.Rules!);

        Assert.AreEqual(Describe(loaded.Rules), Describe(new HotlistRulesStore(FilePath).Load().Rules));
        StringAssert.Contains(File.ReadAllText(FilePath), "\"host\": \"github.com\"");
    }

    [TestMethod]
    public void MissingFileLoadsDefaultsWithoutCreatingIt()
    {
        var load = new HotlistRulesStore(FilePath).Load();

        Assert.IsNull(load.Error);
        Assert.AreSame(HotlistRules.Default, load.Rules);
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(FilePath)));
    }

    [TestMethod]
    public void SavedRulesAreRestoredAndRemovingEveryRuleSetStaysRemoved()
    {
        new HotlistRulesStore(FilePath).Save(Custom());
        Assert.AreEqual(Describe(Custom()), Describe(new HotlistRulesStore(FilePath).Load().Rules));

        new HotlistRulesStore(FilePath).Save(HotlistRules.Empty);
        var load = new HotlistRulesStore(FilePath).Load();
        Assert.IsNull(load.Error);
        Assert.IsEmpty(load.Rules!.RuleSets);
        CollectionAssert.AreEqual(new[] { FilePath }, Directory.GetFiles(Path.GetDirectoryName(FilePath)!));
    }

    [TestMethod]
    [DataRow("""{"version":2,"ruleSets":"a newer shape"}""", "newer", DisplayName = "Newer version")]
    [DataRow("""{"version":1,"ruleSets":[""", "couldn't be read", DisplayName = "Truncated")]
    [DataRow("null", "couldn't be read", DisplayName = "JSON null")]
    [DataRow("""{"ruleSets":[]}""", "couldn't be read", DisplayName = "No version")]
    [DataRow("""{"version":"1","ruleSets":[]}""", "its version must be a positive whole number", DisplayName = "Version as text")]
    [DataRow("""{"version":true,"ruleSets":[]}""", "its version must be a positive whole number", DisplayName = "Version as a boolean")]
    [DataRow("""{"version":1.0,"ruleSets":[]}""", "its version must be a positive whole number", DisplayName = "Version with a fraction part")]
    [DataRow("""{"version":1.00000000000000000000000000000001,"ruleSets":[]}""", "its version must be a positive whole number", DisplayName = "Version rounding to 1")]
    [DataRow("""{"version":null,"ruleSets":[]}""", "it has no version", DisplayName = "Null version")]
    [DataRow("""{"version":1}""", "couldn't be read", DisplayName = "No rule sets")]
    [DataRow("""{"version":1.5,"ruleSets":[]}""", "its version must be a positive whole number", DisplayName = "Fractional version")]
    [DataRow("""{"version":0,"ruleSets":[]}""", "its version must be a positive whole number", DisplayName = "Zero version")]
    [DataRow("""{"version":3000000000,"ruleSets":[]}""", "newer", DisplayName = "Version beyond 32 bits")]
    [DataRow("""{"version":100000000000000000000000000000000,"ruleSets":[]}""", "newer", DisplayName = "Version beyond decimal")]
    [DataRow("""{"version":1e30,"ruleSets":[]}""", "its version must be a positive whole number", DisplayName = "Version in exponent form")]
    [DataRow("""{"version":-1e30,"ruleSets":[]}""", "its version must be a positive whole number", DisplayName = "Huge negative version")]
    [DataRow("""{"version":1,"ruleSets":[{"Host":"github.com","RepositoryId":1,"Repository":"o/r","EligibilityTeam":"o/t","mentionAuthorTeams":[],"automatedTitles":[]}]}""",
        "rule set 0 has no host, repositoryId, repository, eligibilityTeam.", DisplayName = "Keys in another case")]
    [DataRow("""{"version":1,"ruleSets":[{"host":"ghe.example.com","repositoryId":1,"repository":"o/r","eligibilityTeam":"o/t","mentionAuthorTeams":[],"automatedTitles":[]}]}""",
        "host: Only github.com", DisplayName = "Invalid rule set")]
    [DataRow("""{"version":1,"ruleSets":[{"host":"github.com","repositoryId":1,"repository":"o/r","eligibilityTeam":"o/t","mentionAuthorTeams":[],"automatedTitles":[{"text":"x","match":"middle"}]}]}""",
        "automatedTitles[0]: match must be \"prefix\" or \"whole\".", DisplayName = "Unknown title match")]
    [DataRow("""{"version":1,"ruleSets":[{"host":"github.com","repositoryId":1,"repository":"o/r","eligibilityTeam":"o/t","mentionAuthorTeams":[],"automatedTitles":[{"text":"x","match":"Whole"}]}]}""",
        "automatedTitles[0]: match must be", DisplayName = "Title match in another case")]
    [DataRow("""{"version":1,"ruleSets":[{"host":"github.com","repositoryId":1,"repository":"o/r","eligibilityTeam":"o/t","mentionAuthorTeams":[],"automatedTitles":[{"match":"whole"}]}]}""",
        "automatedTitles[0]: The title can't be empty.", DisplayName = "Title without text")]
    [DataRow("""{"version":1,"ruleSets":[{"host":"github.com","repositoryId":1,"repository":"o/r","eligibilityTeam":"o/t","automatedTitles":[]}]}""",
        "rule set 0 has no mentionAuthorTeams.", DisplayName = "Missing mention teams")]
    [DataRow("""{"version":1,"ruleSets":[{"host":"ghe.example.com","repositoryId":0,"repository":"o/r","eligibilityTeam":"o/t","mentionAuthorTeams":[],"automatedTitles":[]}]}""",
        "host: Only github.com repositories are supported. repositoryId:", DisplayName = "Every invalid field")]
    [DataRow("""{"version":1,"ruleSets":[{"host":"github.com","repositoryId":1,"repository":"o/r","eligibilityTeam":"o/t","mentionAuthorTeams":[],"automatedTitles":[]},{"host":"GITHUB.COM","repositoryId":1,"repository":"o/s","eligibilityTeam":"o/t","mentionAuthorTeams":[],"automatedTitles":[]}]}""",
        "ruleSets[1]: Repository github.com/1 already has rules in rule set 0 (o/r).", DisplayName = "Duplicate repository")]
    public void UnusableFilesAreReportedAndNeverOverwritten(string content, string reason)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var bytes = Encoding.UTF8.GetBytes(content);
        File.WriteAllBytes(FilePath, bytes);

        var store = new HotlistRulesStore(FilePath);
        var load = store.Load();
        Assert.IsNull(load.Rules);
        Assert.Contains(FilePath, load.Error!);
        Assert.Contains(reason, load.Error!);

        Assert.ThrowsExactly<InvalidDataException>(() => store.Save(HotlistRules.Empty));
        Assert.ThrowsExactly<InvalidDataException>(() => new HotlistRulesStore(FilePath).Save(Custom()));
        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(FilePath));
        CollectionAssert.AreEqual(new[] { FilePath }, Directory.GetFiles(Path.GetDirectoryName(FilePath)!));
    }

    [TestMethod]
    public void SavedEditsChangeEvaluationAfterReload()
    {
        var notifications = new[]
        {
            new HotlistNotification("1", 29078997, 1, DateTimeOffset.UnixEpoch.AddDays(1), true, null),
            new HotlistNotification("2", 29078997, 2, DateTimeOffset.UnixEpoch.AddDays(2), true, null),
        };
        var activity = new Dictionary<int, HotlistActivity>
        {
            [1] = new(true, "Teamwork",
                [new("teammate", HotlistReviewState.Approved), new("reviewer", HotlistReviewState.Approved)], [], [], []),
            [2] = new(true, "[main] Nightly sync", [], [], [], []),
        };
        var teams = new Dictionary<HotlistTeam, HotlistMembership>
        {
            [new("dotnet", "roslyn-compiler")] = new(["teammate", "reviewer"], IsComplete: true),
            [new("dotnet", "other")] = new(["someone"], IsComplete: true),
        };
        int[] Evaluate(HotlistRules rules) => [.. HotlistEvaluator.Evaluate(rules, "viewer", notifications,
            key => activity[key.Number], team => teams.GetValueOrDefault(team)).Entries.Select(entry => entry.Group.Key.Number)];

        CollectionAssert.AreEqual(new[] { 2 }, Evaluate(new HotlistRulesStore(FilePath).Load().Rules!));
        new HotlistRulesStore(FilePath).Save(Custom());
        CollectionAssert.AreEqual(new[] { 1 }, Evaluate(new HotlistRulesStore(FilePath).Load().Rules!));
    }
}
