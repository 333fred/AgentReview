using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentReview.Core.Hotlist;
using AgentReview.Core.Notifications;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static AgentReview.Core.Tests.Notifications.FakeGitHub;

namespace AgentReview.Core.Tests.Notifications;

[TestClass]
public sealed class GitHubHotlistClientTests
{
    private const string GraphQL = "https://api.github.com/graphql";
    private static readonly HotlistTeam Team = new("org", "team");
    private static readonly HotlistRules Rules =
        HotlistRules.Create([HotlistRuleSet.Create("github.com", 7, "octo/repo", "org/team", [], [], out _)!], out _)!;

    public TestContext TestContext { get; set; } = null!;

    private static string Bool(bool value) => value ? "true" : "false";

    private static string Connection(string nodes = "", bool next = false, bool previous = false, string cursor = "C1") =>
        $$"""{"pageInfo":{"hasNextPage":{{Bool(next)}},"endCursor":"{{cursor}}","hasPreviousPage":{{Bool(previous)}},"startCursor":"{{cursor}}"},"nodes":[{{nodes}}]}""";

    private static string Review(string login, string state) => $$"""{"author":{"login":"{{login}}"},"state":"{{state}}","bodyHTML":""}""";

    private static string Item(string login, string type, string at) =>
        $$"""{"author":{"__typename":"{{type}}","login":"{{login}}"},"createdAt":"{{at}}"}""";

    private static string Pr(int number, string? reviews = null, string? timeline = null, string? threads = null) =>
        $$"""{"id":"PR_{{number}}","state":"OPEN","title":"PR {{number}}","bodyHTML":"","author":{"login":"author"},"reviews":{{reviews ?? Connection()}},"comments":{{Connection()}},"timelineItems":{{timeline ?? Connection()}},"reviewThreads":{{threads ?? Connection()}}}""";

    /// <summary>An inline review comment by <paramref name="login"/> that mentions the viewer.</summary>
    private static string InlineMention(string login) =>
        $$"""{"author":{"login":"{{login}}"},"bodyHTML":"<p><a class=\"user-mention notranslate\" href=\"https://github.com/octo\">@octo</a> why?</p>"}""";

    private static string ReviewThread(string comments) => $$"""{"id":"RT_1","comments":{{comments}}}""";

    private static readonly HotlistRules MentionRules =
        HotlistRules.Create([HotlistRuleSet.Create("github.com", 7, "octo/repo", "org/team", ["org/team"], [], out _)!], out _)!;

    private static string Members(params string[] logins) => string.Join(',', logins.Select(login => $$"""{"login":"{{login}}"}"""));

    private static string Team1(string? members = null) => $$"""{"id":"T_1","members":{{members ?? Connection(Members("a", "b"))}}}""";

    private static NotificationThread PrThread(int number, bool unread = true, int day = 0, string reason = "subscribed") => new(number.ToString(), 7, "octo/repo",
        "PullRequest", $"PR {number}", reason, new DateTimeOffset(2026, 1, 1 + day, 0, 0, 0, TimeSpan.Zero),
        new NotificationTarget.Item(new GitHubItemTarget("github.com", 7, number, AgentReview.Core.WorkspaceItemKind.PullRequest,
            $"PR {number}", "octo/repo", new($"https://github.com/octo/repo/pull/{number}"))), false, unread);

    /// <summary>Answers the next batch, with each pull request it asks for and every team as <paramref name="team"/>.</summary>
    private static void Batch(FakeGitHub github, Func<int, string> pr, string? team = null, long repositoryId = 7, string errors = "")
    {
        github.On(GraphQL, async request =>
        {
            var query = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.GetProperty("query").GetString()!;
            var prs = Regex.Matches(query, @"p(\d+):pullRequest").Select(match => $"\"p{match.Groups[1]}\":{pr(int.Parse(match.Groups[1].Value))}");
            var teams = Regex.Matches(query, @"(t\d+):organization").Select(match => $"\"{match.Groups[1]}\":{{\"team\":{team ?? Team1()}}}");
            return Json($$$"""{"data":{"r0":{"databaseId":{{{repositoryId}}},{{{string.Join(',', prs)}}}}{{{string.Concat(teams.Select(t => "," + t))}}}}{{{errors}}}}""");
        });
    }

    private static void Node(FakeGitHub github, string connection) =>
        github.On(GraphQL, () => Json("""{"data":{"node":{"c":""" + connection + "}}}"));

    private static void MissingNode(FakeGitHub github) =>
        github.On(GraphQL, () => Json("""{"data":{"node":null},"errors":[{"type":"NOT_FOUND","path":["node"]}]}"""));

    private async Task<(FakeGitHub GitHub, GitHubHotlistClient Client)> Create()
    {
        var (github, _, hotlist) = await CreateShared();
        return (github, hotlist);
    }

    private async Task<(FakeGitHub GitHub, GitHubNotificationsClient Notifications, GitHubHotlistClient Client)> CreateShared()
    {
        var github = new FakeGitHub();
        var client = github.NotificationsClient();
        github.User();
        await client.GetAccountAsync(Credential(), TestContext.CancellationToken);
        return (github, client, new GitHubHotlistClient(client));
    }

    private Task<HotlistResult> Load(GitHubHotlistClient client, params NotificationThread[] threads) =>
        client.LoadAsync(Credential(), Octo, threads, Rules, TestContext.CancellationToken);

    private static string[] Queries(FakeGitHub github) =>
        [.. github.To(GraphQL).Select(request => JsonDocument.Parse(request.Body!).RootElement.GetProperty("query").GetString()!)];

    private static string Variables(FakeGitHub github, int index) =>
        JsonDocument.Parse(github.To(GraphQL).ElementAt(index).Body!).RootElement.GetProperty("variables").GetRawText();

    [TestMethod]
    public async Task FeedWithReadThreadsKeepsEachThreadsReadStateAcrossItsPages()
    {
        var github = new FakeGitHub();
        var client = github.NotificationsClient();
        github.User();
        github.On(GitHubNotificationsClient.PageUrl(1, all: true), () => Json(Threads(Thread("1", unread: false), Thread("2")), "\"e\"",
            next: "https://api.github.com/notifications?page=2&all=true&per_page=50"));
        github.On(GitHubNotificationsClient.PageUrl(2, all: true), () => Json(Threads(Thread("3", unread: false))));
        github.On(GitHubNotificationsClient.PageUrl(1, all: true), NotModified);

        var snapshot = await new NotificationFeed(client, all: true).LoadAsync(Credential(), TestContext.CancellationToken);

        CollectionAssert.AreEqual(new[] { ("1", false), ("2", true), ("3", false) },
            snapshot.Threads.Select(thread => (thread.Id, thread.Unread)).ToArray());
        Assert.AreEqual("https://api.github.com/notifications?all=true&per_page=50&page=1", GitHubNotificationsClient.PageUrl(1, all: true));
    }

    [TestMethod]
    public async Task PullRequestsAreLookedUpInBatchesWithTheTeamsInTheFirst()
    {
        var (github, client) = await Create();
        Batch(github, number => Pr(number));
        Batch(github, number => Pr(number));

        var result = await Load(client, [.. Enumerable.Range(1, 30).Select(number => PrThread(number))]);

        var queries = Queries(github);
        Assert.HasCount(2, queries);
        CollectionAssert.AreEqual(new[] { 25, 5 }, queries.Select(query => Regex.Matches(query, "pullRequest").Count).ToArray());
        CollectionAssert.AreEqual(new[] { true, false }, queries.Select(query => query.Contains("t0:organization(login:\"org\"){team(slug:\"team\")")).ToArray());
        Assert.HasCount(30, result.Evaluation.Entries);
        Assert.IsEmpty(result.Evaluation.Unresolved);
    }

    [TestMethod]
    [DataRow("read", DisplayName = "Read")]
    [DataRow("missing", DisplayName = "Page GitHub can't find")]
    [DataRow("failed", DisplayName = "Page request fails")]
    public async Task ReviewsOnALaterPageDecideWhetherThePullRequestNeedsTheViewer(string page)
    {
        var (github, client) = await Create();
        // The team has settled it, unless the viewer's own review on the next page makes them part of it.
        Batch(github, number => Pr(number, Connection(Review("a", "APPROVED") + "," + Review("b", "APPROVED"), next: true, cursor: "R1")));
        if (page == "read")
            Node(github, Connection(Review("octo", "COMMENTED")));
        else if (page == "missing")
            MissingNode(github);
        else
            github.On(GraphQL, () => Status(HttpStatusCode.BadGateway));

        var result = await Load(client, PrThread(1));

        var queries = Queries(github);
        Assert.HasCount(2, queries);
        StringAssert.Contains(queries[1], "node(id:$id){...on PullRequest{c:reviews(first:100,after:$c)");
        Assert.AreEqual("""{"id":"PR_1","c":"R1"}""", Variables(github, 1));
        if (page == "read")
        {
            Assert.AreEqual(1, Assert.ContainsSingle(result.Evaluation.Entries).Group.Key.Number);
            return;
        }
        Assert.IsEmpty(result.Evaluation.Entries, "A page that couldn't be read never counts as the end of the reviews.");
        var unresolved = Assert.ContainsSingle(result.Evaluation.Unresolved);
        Assert.AreEqual("Couldn't read this pull request's activity.", result.Reason(unresolved));
    }

    [TestMethod]
    [DataRow("a", true, DisplayName = "Team member")]
    [DataRow("z", false, DisplayName = "Someone outside the team")]
    public async Task AnInlineReviewCommentMentioningTheViewerCountsAsTheTeamMentioningThem(string author, bool mentioned)
    {
        var (github, client) = await Create();
        // The mention is only in an inline comment: nothing else on the older pull request mentions anyone.
        Batch(github, number => number == 1 ? Pr(1, threads: Connection(ReviewThread(Connection(InlineMention(author))))) : Pr(number));

        var result = await client.LoadAsync(Credential(), Octo, [PrThread(1, reason: "mention"), PrThread(2, day: 1, reason: "mention")],
            MentionRules, TestContext.CancellationToken);

        CollectionAssert.AreEqual(mentioned ? new[] { (1, true), (2, false) } : new[] { (2, false), (1, false) },
            result.Evaluation.Entries.Select(entry => (entry.Group.Key.Number, entry.MentionedUnreviewed)).ToArray());
    }

    [TestMethod]
    [DataRow("threads", "read")]
    [DataRow("threads", "missing")]
    [DataRow("threads", "failed")]
    [DataRow("comments", "read")]
    [DataRow("comments", "missing")]
    [DataRow("comments", "failed")]
    public async Task InlineReviewCommentsAreReadToTheirLastPage(string level, string page)
    {
        var (github, client) = await Create();
        Batch(github, number => Pr(number, threads: level == "threads"
            ? Connection(ReviewThread(Connection(InlineMention("z"))), next: true, cursor: "H1")
            : Connection(ReviewThread(Connection(InlineMention("z"), next: true, cursor: "K1")))));
        if (page == "read")
            Node(github, level == "threads" ? Connection(ReviewThread(Connection(InlineMention("a")))) : Connection(InlineMention("a")));
        else if (page == "missing")
            MissingNode(github);
        else
            github.On(GraphQL, () => Status(HttpStatusCode.BadGateway));

        var result = await client.LoadAsync(Credential(), Octo, [PrThread(1, reason: "mention")], MentionRules, TestContext.CancellationToken);

        var queries = Queries(github);
        Assert.HasCount(2, queries);
        StringAssert.Contains(queries[1], level == "threads"
            ? "node(id:$id){...on PullRequest{c:reviewThreads(first:100,after:$c)"
            : "node(id:$id){...on PullRequestReviewThread{c:comments(first:100,after:$c)");
        Assert.AreEqual(level == "threads" ? """{"id":"PR_1","c":"H1"}""" : """{"id":"RT_1","c":"K1"}""", Variables(github, 1));
        if (page == "read")
        {
            Assert.IsTrue(Assert.ContainsSingle(result.Evaluation.Entries).MentionedUnreviewed, "The team's mention was on the next page.");
            return;
        }
        Assert.IsEmpty(result.Evaluation.Entries, "A page that couldn't be read never counts as the end of the inline comments.");
        Assert.AreEqual("Couldn't read this pull request's activity.", result.Reason(Assert.ContainsSingle(result.Evaluation.Unresolved)));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TeamMembersArePagedAndUnreadableMembersLeaveOnlyPullRequestsThatNeedThemUnknown(bool secondPage)
    {
        var (github, client) = await Create();
        var activity = new Dictionary<int, string>
        {
            [1] = Pr(1, Connection(Review("a", "APPROVED") + "," + Review("b", "APPROVED"))),
            [2] = Pr(2, Connection(Review("octo", "COMMENTED"))),
        };
        Batch(github, number => activity[number], Team1(Connection(Members("a"), next: true, cursor: "M1")));
        if (secondPage)
            Node(github, Connection(Members("b")));
        else
            MissingNode(github);

        var result = await Load(client, PrThread(1), PrThread(2));

        StringAssert.Contains(Queries(github)[^1], "...on Team{c:members(first:100,after:$c)");
        if (secondPage)
        {
            Assert.AreEqual(2, Assert.ContainsSingle(result.Evaluation.Entries).Group.Key.Number, "Both approvers are on the team.");
            Assert.IsEmpty(result.Evaluation.Unresolved);
            return;
        }
        Assert.AreEqual(2, Assert.ContainsSingle(result.Evaluation.Entries).Group.Key.Number, "The viewer took part, so the team isn't needed.");
        var unresolved = Assert.ContainsSingle(result.Evaluation.Unresolved);
        Assert.AreEqual(1, unresolved.Group.Key.Number);
        CollectionAssert.AreEqual(new[] { Team }, unresolved.MissingTeams.ToArray());
        Assert.AreEqual("Couldn't read the members of org/team.", result.Reason(unresolved));
    }

    [TestMethod]
    public async Task AnErrorAboutOnePullRequestLeavesTheOthersUsable()
    {
        var (github, client) = await Create();
        Batch(github, number => number == 2 ? "null" : Pr(number),
            errors: ""","errors":[{"type":"FORBIDDEN","message":"no","path":["r0","p2"]}]""");

        var result = await Load(client, PrThread(1), PrThread(2));

        Assert.AreEqual(1, Assert.ContainsSingle(result.Evaluation.Entries).Group.Key.Number);
        var unresolved = Assert.ContainsSingle(result.Evaluation.Unresolved);
        Assert.AreEqual(2, unresolved.Group.Key.Number);
        Assert.AreEqual("GitHub didn't allow reading this pull request's activity.", result.Reason(unresolved));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "Name now belongs to another repository")]
    [DataRow(false, DisplayName = "Name no longer found")]
    public async Task ARepositoryNoLongerAtItsNameLeavesItsPullRequestsUnknown(bool another)
    {
        var (github, client) = await Create();
        if (another)
            Batch(github, number => Pr(number), repositoryId: 99);
        else
            github.On(GraphQL, () => Json($$$"""{"data":{"r0":null,"t0":{"team":{{{Team1()}}}}},"errors":[{"type":"NOT_FOUND","path":["r0"]}]}"""));

        var result = await Load(client, PrThread(1), PrThread(2));

        Assert.IsEmpty(result.Evaluation.Entries);
        CollectionAssert.AreEqual(new[] { 1, 2 }, result.Evaluation.Unresolved.Select(entry => entry.Group.Key.Number).ToArray());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OnlyAReadPullRequestReadsOlderActivityToFindWhoActedLast(bool unread)
    {
        var (github, client) = await Create();
        Batch(github, number => Pr(number, timeline: Connection(Item("bot", "Bot", "2026-01-03T00:00:00Z"), previous: true, cursor: "T1")));
        Node(github, Connection(Item("octo", "User", "2026-01-02T00:00:00Z")));

        var result = await Load(client, PrThread(1, unread));

        var queries = Queries(github);
        if (unread)
        {
            Assert.HasCount(1, queries);
            Assert.ContainsSingle(result.Evaluation.Entries);
            return;
        }
        Assert.HasCount(2, queries);
        StringAssert.Contains(queries[1], "c:timelineItems(last:50,before:$c,itemTypes:[");
        Assert.AreEqual("""{"id":"PR_1","c":"T1"}""", Variables(github, 1));
        Assert.IsEmpty(result.Evaluation.Entries, "The viewer acted last on a read pull request.");
        Assert.IsEmpty(result.Evaluation.Unresolved);
    }

    [TestMethod]
    public async Task OlderActivityThatCantBeReadLeavesAReadPullRequestUnknown()
    {
        var (github, client) = await Create();
        Batch(github, number => Pr(number, timeline: Connection(Item("bot", "Bot", "2026-01-03T00:00:00Z"), previous: true)));
        MissingNode(github);

        var result = await Load(client, PrThread(1, unread: false));

        Assert.IsEmpty(result.Evaluation.Entries);
        Assert.ContainsSingle(result.Evaluation.Unresolved);
    }

    [TestMethod]
    public async Task AResponseWithoutDataFailsTheWholeLoad()
    {
        var (github, client) = await Create();
        github.On(GraphQL, () => Json("""{"data":null,"errors":[{"message":"Parse error"}]}"""));

        var failure = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => Load(client, PrThread(1)));

        Assert.AreEqual("GitHub couldn't return pull request activity.", failure.Message);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "Exhausted GraphQL limit")]
    [DataRow(false, DisplayName = "Refused")]
    public async Task GraphQLLimitsAndRefusalsLeaveTheNotificationsAlone(bool limited)
    {
        var (github, notifications, client) = await CreateShared();
        var reset = github.Time.Now.AddMinutes(30).ToUnixTimeSeconds().ToString();
        github.On(GraphQL, () =>
        {
            if (!limited)
                return Status(HttpStatusCode.Forbidden, """{"message":"Resource not accessible by integration"}""");
            var response = Json("""{"errors":[{"type":"RATE_LIMITED","message":"API rate limit exceeded"}]}""");
            response.Headers.Add("X-RateLimit-Remaining", "0");
            response.Headers.Add("X-RateLimit-Reset", reset);
            return response;
        });

        var failure = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => Load(client, PrThread(1)));
        if (limited)
        {
            Assert.AreEqual(NotificationFailureKind.RateLimited, failure.Kind);
            Assert.AreEqual(github.Time.Now.AddMinutes(30).ToUnixTimeSeconds(), failure.NotBefore!.Value.ToUnixTimeSeconds());
            await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => Load(client, PrThread(1)));
            Assert.ContainsSingle(github.To(GraphQL), "Nothing more is sent to GraphQL until the limit resets.");
        }
        else
        {
            Assert.AreEqual(NotificationFailureKind.Permission, failure.Kind);
            Assert.AreEqual("GitHub didn't allow reading pull request activity for the hotlist.", failure.Message);
        }

        // The same client still reads notifications: GitHub limits GraphQL separately.
        github.User();
        github.On(Page(1), () => Json(Threads(Thread("1"))));
        var snapshot = await new NotificationFeed(notifications).LoadAsync(Credential(), TestContext.CancellationToken);
        Assert.ContainsSingle(snapshot.Threads);
        Assert.AreEqual(GitHubNotificationsClient.MinimumWait, snapshot.PollInterval);
    }
}
