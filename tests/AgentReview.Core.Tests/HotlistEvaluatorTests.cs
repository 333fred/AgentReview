using System.Collections.Immutable;
using AgentReview.Core.Hotlist;

namespace AgentReview.Core.Tests;

[TestClass]
public sealed class HotlistEvaluatorTests
{
    private const string Viewer = "333Fred";
    private const long Roslyn = 29078997;
    private static readonly HotlistTeam Compiler = new("dotnet", "roslyn-compiler");
    private static readonly HotlistTeam Ide = new("dotnet", "roslyn-ide");
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed class Fixture
    {
        public HotlistRules Rules { get; set; } = HotlistRules.Default;
        public List<HotlistNotification> Notifications { get; } = [];
        public Dictionary<HotlistPullRequestKey, HotlistActivity> Activity { get; } = [];
        public Dictionary<HotlistTeam, HotlistMembership> Teams { get; } = new()
        {
            [Compiler] = new(["333fred", "Teammate", "reviewer"], IsComplete: true),
            [Ide] = new(["IDE-member"], IsComplete: true),
        };
        public List<HotlistTeam> RequestedTeams { get; } = [];
        public List<HotlistPullRequestKey> RequestedActivity { get; } = [];

        public HotlistActivity Add(int number, int day, HotlistActivity? activity = null, bool unread = true,
            string? reason = null, long repository = Roslyn, string? thread = null)
        {
            var notification = new HotlistNotification(thread ?? $"{repository}-{number}-{Notifications.Count}",
                "github.com", repository, number, Start.AddDays(day), unread, reason);
            Notifications.Add(notification);
            activity ??= Activity.GetValueOrDefault(notification.Key) ?? Pr();
            Activity[notification.Key] = activity;
            return activity;
        }

        public HotlistEvaluation Run() => HotlistEvaluator.Evaluate(Rules, Viewer, Notifications,
            key =>
            {
                RequestedActivity.Add(key);
                return Activity.GetValueOrDefault(key);
            },
            team =>
            {
                RequestedTeams.Add(team);
                return Teams.GetValueOrDefault(team);
            });

        public int[] Numbers() => [.. Run().Entries.Select(entry => entry.Group.Key.Number)];
    }

    private static HotlistActivity Pr(string reviews = "", string commenters = "", string timeline = "",
        HotlistPost[]? posts = null, string title = "Change", bool open = true) =>
        new(open, title, [.. Split(reviews).Select(ParseReview)], [.. Split(commenters).Select(c => c == "~" ? null : c)],
            [.. Split(timeline).Select(ParseEvent)], [.. posts ?? []]);

    private static IEnumerable<string> Split(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // "login:State", with an empty login for a review whose author is gone.
    private static HotlistReview ParseReview(string text)
    {
        var parts = text.Split(':');
        return new(parts[0].Length == 0 ? null : parts[0], Enum.Parse<HotlistReviewState>(parts[1]));
    }

    // "login@day", with ":bot" or ":pending"; "~" is a commit by an unknown user, "!" an event naming nobody.
    private static HotlistEvent ParseEvent(string text)
    {
        var parts = text.Split(':');
        var at = parts[0].Split('@');
        var actor = at[0] switch { "~" => "", "!" => null, var login => login };
        return new(actor, parts.Contains("bot"), Start.AddDays(int.Parse(at[1], System.Globalization.CultureInfo.InvariantCulture)),
            parts.Contains("pending"));
    }

    private static string Mention(string login, string classes = "user-mention notranslate") =>
        $"""<a class="{classes}" href="https://github.com/{login}">@{login}</a>""";

    [TestMethod]
    [DataRow("outsider:Approved", "outsider", true, DisplayName = "Outsider approval and comment")]
    [DataRow("Teammate:Approved,teammate:Commented", "", true, DisplayName = "Comment doesn't revoke an approval")]
    [DataRow("teammate:Approved,reviewer:Approved", "", false, DisplayName = "Two team approvals")]
    [DataRow("teammate:Approved,TEAMMATE:Approved", "", true, DisplayName = "One member approving twice")]
    [DataRow("teammate:Commented", "", false, DisplayName = "Team comment-only review")]
    [DataRow("teammate:ChangesRequested", "", false, DisplayName = "Team change request")]
    [DataRow("teammate:Approved,teammate:Dismissed", "", false, DisplayName = "Approval dismissed")]
    [DataRow("teammate:Approved,teammate:ChangesRequested", "", false, DisplayName = "Approval replaced by a change request")]
    [DataRow("teammate:ChangesRequested,teammate:Approved", "", true, DisplayName = "Change request replaced by an approval")]
    [DataRow("teammate:Approved,reviewer:ChangesRequested", "", true, DisplayName = "Approval with another member's change request")]
    [DataRow("teammate:Pending", "", true, DisplayName = "Team pending review only")]
    [DataRow(":Commented", "~", true, DisplayName = "Reviews and comments without authors")]
    [DataRow("", "TEAMMATE", false, DisplayName = "Team comment only")]
    [DataRow("teammate:Approved,reviewer:Approved,333FRED:Pending", "", true, DisplayName = "Viewer pending review")]
    [DataRow("teammate:Approved,reviewer:Approved", "teammate,333fred", true, DisplayName = "Viewer comment")]
    public void TeamDecisionsDecideWhetherTheViewerIsNeeded(string reviews, string commenters, bool included)
    {
        var fixture = new Fixture();
        fixture.Add(1, 1, Pr(reviews, commenters));
        CollectionAssert.AreEqual(included ? new[] { 1 } : [], fixture.Numbers());
        Assert.IsEmpty(fixture.Run().Unresolved);
    }

    [TestMethod]
    [DataRow(false, "teammate@1,333Fred@2", false, DisplayName = "Read, viewer acted last")]
    [DataRow(false, "333fred@1,outsider@2", true, DisplayName = "Read, someone else acted last")]
    [DataRow(true, "teammate@1,333fred@2", true, DisplayName = "Unread, viewer acted last")]
    [DataRow(false, "333fred@2,outsider@2", true, DisplayName = "Same time, other listed later")]
    [DataRow(false, "outsider@2,333fred@2", false, DisplayName = "Same time, viewer listed later")]
    [DataRow(false, "333fred@2,azure-pipelines@3:bot", false, DisplayName = "Bot acted later")]
    [DataRow(false, "333fred@2,dependabot[bot]@3", true, DisplayName = "User with a bot-like login acted later")]
    [DataRow(false, "333fred@2,333fred@4:pending,teammate@3", true, DisplayName = "Viewer pending review is skipped")]
    [DataRow(false, "333fred@2,~@3", true, DisplayName = "Commit by an unknown user")]
    [DataRow(false, "333fred@2,!@3", false, DisplayName = "Event naming nobody is skipped")]
    [DataRow(false, "", true, DisplayName = "No activity")]
    public void ReadNotificationsNeedSomeoneElseToHaveActedLast(bool unread, string timeline, bool included)
    {
        var fixture = new Fixture();
        fixture.Add(1, 1, Pr("333fred:Commented", timeline: timeline), unread);
        CollectionAssert.AreEqual(included ? new[] { 1 } : [], fixture.Numbers());
    }

    [TestMethod]
    [DataRow("mention", "", "teammate", null, false, true, DisplayName = "Team member mention")]
    [DataRow("review_requested", "", "teammate", null, false, false, DisplayName = "No mention notification")]
    [DataRow("mention,review_requested", "", "teammate", null, false, true, DisplayName = "Older duplicate thread mentions")]
    [DataRow("mention", "Commented", "teammate", null, false, true, DisplayName = "Viewer only commented")]
    [DataRow("mention", "Pending", "teammate", null, false, true, DisplayName = "Viewer review pending")]
    [DataRow("mention", "Approved", "teammate", null, false, false, DisplayName = "Viewer approved")]
    [DataRow("mention", "ChangesRequested", "teammate", null, false, false, DisplayName = "Viewer requested changes")]
    [DataRow("mention", "Dismissed", "teammate", null, false, false, DisplayName = "Viewer review dismissed")]
    [DataRow("mention", "", "ide-member", null, false, true, DisplayName = "IDE-only member")]
    [DataRow("mention", "", "Reviewer", null, false, true, DisplayName = "Eligibility-team-only member")]
    [DataRow("mention", "", "outsider", null, false, false, DisplayName = "Outsider")]
    [DataRow("mention", "", "teammate", null, true, false, DisplayName = "Pending review")]
    [DataRow("mention", "", "teammate", "<code>@333fred</code>", false, false, DisplayName = "Code span")]
    [DataRow("mention", "", "teammate", "other", false, false, DisplayName = "Another user's mention")]
    [DataRow("mention", "", "teammate", "plain", false, false, DisplayName = "Plain link")]
    [DataRow("mention", "", "teammate", "upper", false, true, DisplayName = "Mention in another case")]
    public void UnreviewedTeamMentionsAreAnnotated(string reasons, string viewerReview, string author, string? html,
        bool pending, bool annotated)
    {
        html = html switch
        {
            null => "Please look " + Mention("333fred"),
            "other" => Mention("333fred-other"),
            "plain" => """<a href="https://github.com/333fred">@333fred</a>""",
            "upper" => Mention("333FRED", "notranslate user-mention"),
            _ => html,
        };
        var fixture = new Fixture();
        var activity = Pr(viewerReview.Length == 0 ? "" : $"333fred:{viewerReview}", posts: [new(author, html, pending)]);
        var day = 0;
        foreach (var reason in Split(reasons))
            fixture.Add(1, ++day, activity, reason: reason);

        var entry = Assert.ContainsSingle(fixture.Run().Entries);
        Assert.AreEqual(annotated, entry.MentionedUnreviewed);
    }

    [TestMethod]
    public void MentionsComeOnlyFromMentionAuthorTeams()
    {
        var fixture = new Fixture
        {
            Rules = HotlistRules.Create([HotlistRuleSet.Create("github.com", Roslyn, "dotnet/roslyn", "dotnet/roslyn-compiler",
                ["dotnet/roslyn-ide"], [], out _)!], out _)!,
        };
        fixture.Add(1, 1, Pr(posts: [new("teammate", Mention("333fred"))]), reason: "mention");
        fixture.Add(2, 2, Pr(posts: [new("ide-member", Mention("333fred"))]), reason: "mention");

        var entries = fixture.Run().Entries;
        CollectionAssert.AreEqual(new[] { (2, true), (1, false) },
            entries.Select(entry => (entry.Group.Key.Number, entry.MentionedUnreviewed)).ToArray());
    }

    [TestMethod]
    public void UnreviewedMentionsComeFirstThenRecentThenNumberThenRepository()
    {
        var fixture = new Fixture
        {
            Rules = HotlistRules.Create([HotlistRuleSet.Roslyn,
                HotlistRuleSet.Create("github.com", 2, "o/other", "dotnet/roslyn-compiler", [], [], out _)!], out _)!,
        };
        fixture.Add(5, 2, repository: 2);
        fixture.Add(8, 2);
        fixture.Add(5, 2);
        fixture.Add(6, 2, repository: 2);
        fixture.Add(4, 2);
        fixture.Add(7, 3, Pr("333fred:Approved", posts: [new("teammate", Mention("333fred"))]), reason: "mention");
        fixture.Add(9, 1, Pr(posts: [new("teammate", Mention("333fred"))]), reason: "mention");

        CollectionAssert.AreEqual(new[] { (9, Roslyn, true), (7, Roslyn, false), (4, Roslyn, false), (5, 2L, false), (5, Roslyn, false),
                (6, 2L, false), (8, Roslyn, false) },
            fixture.Run().Entries.Select(entry => (entry.Group.Key.Number, entry.Group.Key.Repository.Id, entry.MentionedUnreviewed)).ToArray());
    }

    [TestMethod]
    public void ThreadsAboutOnePullRequestAreGrouped()
    {
        var fixture = new Fixture();
        fixture.Add(1, 3, unread: false, thread: "c");
        fixture.Add(1, 1, unread: true, reason: "mention", thread: "a");
        fixture.Notifications.Add(new("b", "GitHub.com", Roslyn, 1, Start.AddDays(2), false, null));
        fixture.Add(2, 4);

        var groups = HotlistEvaluator.Group(fixture.Notifications);
        Assert.HasCount(2, groups);
        var group = groups.Single(group => group.Key.Number == 1);
        CollectionAssert.AreEqual(new[] { "a", "b", "c" }, group.Threads.Select(thread => thread.ThreadId).ToArray());
        Assert.AreEqual("c", group.Newest.ThreadId);
        Assert.AreEqual(Start.AddDays(3), group.UpdatedAt);
        Assert.IsTrue(group.Unread);
        Assert.IsTrue(group.Mentioned);
    }

    [TestMethod]
    public void RepositoriesSharingANumberAreEvaluatedSeparately()
    {
        var fixture = new Fixture
        {
            Rules = HotlistRules.Create([HotlistRuleSet.Roslyn,
                HotlistRuleSet.Create("github.com", 2, "o/other", "o/other-team", [], [], out _)!], out _)!,
        };
        fixture.Teams[new("o", "other-team")] = new(["someone"], IsComplete: true);
        fixture.Add(5, 1, Pr("teammate:Approved,reviewer:Approved"));
        fixture.Add(5, 2, Pr("teammate:Approved,reviewer:Approved"), repository: 2);

        var entry = Assert.ContainsSingle(fixture.Run().Entries);
        Assert.AreEqual(new HotlistPullRequestKey(new("github.com", 2), 5), entry.Group.Key);
    }

    [TestMethod]
    public void UnconfiguredRepositoriesAreLeftOut()
    {
        var fixture = new Fixture();
        fixture.Add(1, 1, repository: 999);

        var result = fixture.Run();
        Assert.IsEmpty(result.Entries);
        Assert.IsEmpty(result.Unresolved);
        Assert.IsEmpty(fixture.RequestedActivity);
        Assert.IsEmpty(fixture.RequestedTeams);
    }

    [TestMethod]
    public void MissingActivityIsUnresolved()
    {
        var fixture = new Fixture();
        fixture.Add(1, 1);
        fixture.Activity.Clear();

        var unresolved = Assert.ContainsSingle(fixture.Run().Unresolved);
        Assert.IsEmpty(unresolved.MissingTeams);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void UnavailableEligibilityTeamIsUnresolvedOnlyWhenNeeded(bool truncated)
    {
        var fixture = new Fixture();
        if (truncated)
            fixture.Teams[Compiler] = fixture.Teams[Compiler] with { IsComplete = false };
        else
            fixture.Teams.Remove(Compiler);
        fixture.Add(1, 1, Pr(open: false));
        fixture.Add(2, 2, Pr(title: "[main] Update dependencies from dotnet/arcade"));
        fixture.Add(3, 3, Pr(timeline: "333fred@3"), unread: false);
        fixture.Add(4, 4, Pr("333fred:Pending"));
        fixture.Add(5, 5, Pr(commenters: "333FRED"));
        Assert.IsEmpty(fixture.Run().Unresolved);
        CollectionAssert.DoesNotContain(fixture.RequestedTeams, Compiler);

        fixture.Add(6, 6);
        fixture.Add(7, 7, Pr("teammate:Approved,outsider:Pending"));
        fixture.Add(8, 8, Pr("teammate:Approved,reviewer:Approved"));
        fixture.Add(9, 9, Pr("teammate:Approved", "stranger"));
        fixture.Add(10, 10, Pr("teammate:Approved,stranger:Approved"));
        fixture.Add(11, 11, Pr("teammate:Commented", "stranger"));
        var result = fixture.Run();
        CollectionAssert.AreEqual(truncated ? new[] { 9, 7, 6, 5, 4 } : [7, 6, 5, 4],
            result.Entries.Select(entry => entry.Group.Key.Number).ToArray());
        CollectionAssert.AreEqual(truncated ? new[] { 10 } : [11, 10, 9, 8],
            result.Unresolved.Select(entry => entry.Group.Key.Number).ToArray());
        Assert.IsTrue(result.Unresolved.All(entry => entry.MissingTeams.SequenceEqual([Compiler])));
    }

    [TestMethod]
    public void IncompleteMembershipIsUnresolvedOnlyWhenTheMissingMembersCouldChangeTheAnswer()
    {
        string[] people = ["known", "a", "b"];
        string[] actions = ["", "Approved", "Commented", "ChangesRequested", "comment", "Approved,Dismissed"];
        foreach (var known in new[] { 0, 1 })
        {
            foreach (var combination in Enumerable.Range(0, actions.Length * actions.Length * actions.Length))
            {
                var reviews = new List<string>();
                var commenters = new List<string>();
                for (int index = 0, rest = combination; index < people.Length; index++, rest /= actions.Length)
                {
                    foreach (var action in Split(actions[rest % actions.Length]))
                    {
                        if (action == "comment")
                            commenters.Add(people[index]);
                        else
                            reviews.Add($"{people[index]}:{action}");
                    }
                }

                var pr = Pr(string.Join(",", reviews), string.Join(",", commenters));
                bool? Evaluate(IEnumerable<string> members, bool complete)
                {
                    var fixture = new Fixture();
                    fixture.Teams[Compiler] = new([.. members], complete);
                    fixture.Add(1, 1, pr);
                    var result = fixture.Run();
                    return result.Unresolved.IsEmpty ? !result.Entries.IsEmpty : null;
                }

                var listed = people.Take(known).ToArray();
                var unlisted = people.Skip(known).ToArray();
                var possible = Enumerable.Range(0, 1 << unlisted.Length)
                    .Select(subset => Evaluate([.. listed, .. unlisted.Where((_, index) => (subset >> index & 1) != 0)], true))
                    .Distinct().ToArray();
                Assert.AreEqual(possible.Length == 1 ? possible[0] : null, Evaluate(listed, false),
                    $"Known: [{string.Join(",", listed)}], reviews: {string.Join(",", reviews)}, comments: {string.Join(",", commenters)}");
            }
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void UnavailableMentionTeamIsUnresolvedOnlyWhenNeeded(bool truncated)
    {
        var fixture = new Fixture();
        if (truncated)
            fixture.Teams[Ide] = fixture.Teams[Ide] with { IsComplete = false };
        else
            fixture.Teams.Remove(Ide);
        var post = new HotlistPost("teammate", Mention("333fred"));
        fixture.Add(1, 1, Pr(posts: [post]));
        fixture.Add(2, 2, Pr("333fred:Approved", posts: [post]), reason: "mention");
        fixture.Add(3, 3, Pr("teammate:Approved,reviewer:Approved", posts: [post]), reason: "mention");
        Assert.IsEmpty(fixture.Run().Unresolved);
        CollectionAssert.DoesNotContain(fixture.RequestedTeams, Ide);

        fixture.Add(4, 4, Pr(posts: [post]), reason: "mention");
        fixture.Add(5, 5, Pr(posts: [new("someone", "@333fred"), new("someone", Mention("333fred"), Pending: true)]),
            reason: "mention");
        fixture.Add(6, 6, Pr(posts: [new("someone", Mention("333fred"))]), reason: "mention");
        if (truncated)
            fixture.Add(7, 7, Pr(posts: [new("ide-member", Mention("333fred"))]), reason: "mention");
        var result = fixture.Run();
        CollectionAssert.AreEqual(truncated ? new[] { (7, true), (4, true), (5, false), (2, false), (1, false) }
                : [(4, true), (5, false), (2, false), (1, false)],
            result.Entries.Select(entry => (entry.Group.Key.Number, entry.MentionedUnreviewed)).ToArray());
        var unresolved = Assert.ContainsSingle(result.Unresolved);
        Assert.AreEqual(6, unresolved.Group.Key.Number);
        CollectionAssert.AreEqual(new[] { Ide }, unresolved.MissingTeams.ToArray());
    }
}
