using System.Net;
using AgentReview.Core.Notifications;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static AgentReview.Core.Tests.Notifications.FakeGitHub;

namespace AgentReview.Core.Tests.Notifications;

[TestClass]
public sealed class NotificationFeedTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task MultipageFeedKeepsEveryUnreadThreadWithItsSubjectAndRepository()
    {
        var github = new FakeGitHub();
        github.User();
        github.On(Page(1), () => Json(Threads(
            Thread("11", "PullRequest", "https://api.github.com/repos/octo/repo/pulls/5"),
            Thread("12", "Issue", "https://api.github.com/repos/octo/other/issues/6", "octo/other", 8),
            Thread("13", "Release", "https://api.github.com/repos/octo/repo/releases/99")), "\"p1\"", Page(2), "120"));
        github.On(Page(2), () => Json(Threads(
            Thread("14", "Discussion", null),
            Thread("15", "Commit", $"https://api.github.com/repos/octo/repo/commits/{Sha}"),
            Thread("16", "CheckSuite", null),
            Thread("17", "RepositoryVulnerabilityAlert", null)), "\"p2\""));
        github.On(Page(1), NotModified);

        var snapshot = await new NotificationFeed(github.NotificationsClient()).LoadAsync(Credential(), TestContext.CancellationToken);

        CollectionAssert.AreEqual(new[] { "11", "12", "13", "14", "15", "16", "17" }, snapshot.Threads.Select(thread => thread.Id).ToArray());
        Assert.AreEqual(new GitHubAccount(1, "octo"), snapshot.Account);
        Assert.AreEqual(TimeSpan.FromSeconds(120), snapshot.PollInterval);
        var issue = (NotificationTarget.Item)snapshot.Threads[1].Target;
        Assert.AreEqual((8L, 6, WorkspaceItemKind.Issue), (issue.Target.RepositoryId, issue.Target.Number, issue.Target.Kind));
        Assert.AreEqual("octo/other", snapshot.Threads[1].RepositoryFullName);
        Assert.AreEqual(new Uri($"https://github.com/octo/repo/commit/{Sha}"), ((NotificationTarget.Commit)snapshot.Threads[4].Target).WebUrl);
        Assert.IsInstanceOfType<NotificationTarget.None>(snapshot.Threads[2].Target);
        Assert.AreEqual("Discussion", snapshot.Threads[3].SubjectType);
        // Every request, including the account check, carries the one credential with GitHub's headers.
        Assert.IsTrue(github.Sent.All(request => request.Authorization == $"Bearer {Token}"
            && request.Accept == "application/vnd.github+json" && request.ApiVersion == "2022-11-28" && request.UserAgent == "AgentReview"));
        Assert.AreEqual("https://api.github.com/user", github.Sent.First().Url);
        Assert.IsEmpty(github.Client.DefaultRequestHeaders);
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("{}")]
    [DataRow("""{"type":null}""")]
    public async Task ThreadWithoutItsRepositoryOwnersTypeIsAnUnexpectedResponse(string owner)
    {
        var github = new FakeGitHub();
        github.User();
        github.On(Page(1), () => Json(Threads(Thread("1"), Thread("2", owner: owner))));
        github.On(Page(1), () => Json(Threads(Thread("1"), Thread("2", owner: owner))));

        var error = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() =>
            new NotificationFeed(github.NotificationsClient()).LoadAsync(Credential(), TestContext.CancellationToken));

        Assert.AreEqual(NotificationFailureKind.Inconsistent, error.Kind);
    }

    [TestMethod]
    public async Task FullFinalPageWithoutNextLinkIsComplete()
    {
        var github = new FakeGitHub();
        github.User();
        github.On(Page(1), () => Json(Threads([.. Enumerable.Range(1, 50).Select(id => Thread($"{id}"))])));

        var snapshot = await new NotificationFeed(github.NotificationsClient()).LoadAsync(Credential(), TestContext.CancellationToken);

        Assert.HasCount(50, snapshot.Threads);
        Assert.AreEqual(TimeSpan.FromSeconds(60), snapshot.PollInterval);
    }

    [TestMethod]
    public async Task LaterPageFailureNeverPublishesTheEarlierPages()
    {
        var github = new FakeGitHub();
        github.User();
        github.On(Page(1), () => Json(Threads(Thread("1")), "\"a\"", Page(2)));
        github.On(Page(2), () => Status(HttpStatusCode.BadGateway));

        var error = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() =>
            new NotificationFeed(github.NotificationsClient()).LoadAsync(Credential(), TestContext.CancellationToken));
        Assert.AreEqual(NotificationFailureKind.Network, error.Kind);
    }

    [TestMethod]
    public async Task NotModifiedPagesReuseExactlyTheirOwnCachedPage()
    {
        var github = new FakeGitHub();
        var feed = new NotificationFeed(github.NotificationsClient());
        github.User();
        github.On(Page(1), () => Json(Threads(Thread("1")), "\"a1\"", Page(2)));
        github.On(Page(2), () => Json(Threads(Thread("2")), "\"a2\"", Page(3)));
        github.On(Page(3), () => Json(Threads(Thread("3")), "\"a3\""));
        github.On(Page(1), NotModified);
        await feed.LoadAsync(Credential(), TestContext.CancellationToken);

        github.User();
        github.On(Page(1), NotModified);
        github.On(Page(2), () => Json(Threads(Thread("2", title: "Changed"), Thread("4")), "\"b2\"", Page(3)));
        github.On(Page(3), NotModified);
        github.On(Page(1), NotModified);
        var snapshot = await feed.LoadAsync(Credential(), TestContext.CancellationToken);

        CollectionAssert.AreEqual(new[] { "1", "2", "4", "3" }, snapshot.Threads.Select(thread => thread.Id).ToArray());
        Assert.AreEqual("Changed", snapshot.Threads[1].Title);
        CollectionAssert.AreEqual(new[] { null, "\"a1\"", "\"a1\"", "\"a1\"" }, github.To(Page(1)).Select(request => request.IfNoneMatch).ToArray());
        CollectionAssert.AreEqual(new[] { null, "\"a2\"" }, github.To(Page(2)).Select(request => request.IfNoneMatch).ToArray());
        CollectionAssert.AreEqual(new[] { null, "\"a3\"" }, github.To(Page(3)).Select(request => request.IfNoneMatch).ToArray());
    }

    [TestMethod]
    public async Task RetryAfterLaterPageFailureKeepsEachPageWithItsOwnValidators()
    {
        var github = new FakeGitHub();
        var feed = new NotificationFeed(github.NotificationsClient());
        github.User();
        github.On(Page(1), () => Json(Threads(Thread("1")), "\"a1\"", Page(2)));
        github.On(Page(2), () => Json(Threads(Thread("2")), "\"a2\"", Page(3)));
        github.On(Page(3), () => Json(Threads(Thread("3")), "\"a3\""));
        github.On(Page(1), NotModified);
        await feed.LoadAsync(Credential(), TestContext.CancellationToken);

        github.User();
        github.On(Page(1), () => Json(Threads(Thread("1", title: "New 1")), "\"b1\"", Page(2)));
        github.On(Page(2), () => Json(Threads(Thread("2", title: "New 2")), "\"b2\"", Page(3)));
        github.On(Page(3), () => Status(HttpStatusCode.InternalServerError));
        await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => feed.LoadAsync(Credential(), TestContext.CancellationToken));

        github.User();
        github.On(Page(1), NotModified);
        github.On(Page(2), NotModified);
        github.On(Page(3), () => Json(Threads(Thread("3", title: "New 3")), "\"c3\""));
        github.On(Page(1), NotModified);
        var snapshot = await feed.LoadAsync(Credential(), TestContext.CancellationToken);

        CollectionAssert.AreEqual(new[] { "New 1", "New 2", "New 3" }, snapshot.Threads.Select(thread => thread.Title).ToArray());
        Assert.AreEqual("\"b1\"", github.To(Page(1)).ElementAt(3).IfNoneMatch);
        Assert.AreEqual("\"b2\"", github.To(Page(2)).ElementAt(2).IfNoneMatch);
        Assert.AreEqual("\"a3\"", github.To(Page(3)).ElementAt(2).IfNoneMatch);
    }

    [TestMethod]
    public async Task UnsolicitedNotModifiedFailsAndContradictoryNotModifiedRetriesUnconditionally()
    {
        var github = new FakeGitHub();
        github.User();
        github.On(Page(1), NotModified);
        github.On(Page(1), NotModified);
        var error = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() =>
            new NotificationFeed(github.NotificationsClient()).LoadAsync(Credential(), TestContext.CancellationToken));
        Assert.AreEqual(NotificationFailureKind.Inconsistent, error.Kind);

        var feed = new NotificationFeed(github.NotificationsClient());
        github.User();
        github.On(Page(1), () => Json(Threads(Thread("1")), "\"a1\""));
        await feed.LoadAsync(Credential(), TestContext.CancellationToken);
        github.User();
        github.On(Page(1), () => { var response = NotModified(); response.Headers.TryAddWithoutValidation("Link", $"<{Page(2)}>; rel=\"next\""); return response; });
        github.On(Page(1), () => Json(Threads(Thread("1")), "\"b1\"", Page(2)));
        github.On(Page(2), () => Json(Threads(Thread("2"))));
        github.On(Page(1), NotModified);

        var snapshot = await feed.LoadAsync(Credential(), TestContext.CancellationToken);

        CollectionAssert.AreEqual(new[] { "1", "2" }, snapshot.Threads.Select(thread => thread.Id).ToArray());
        CollectionAssert.AreEqual(new[] { null, "\"a1\"", null, "\"b1\"" }, github.To(Page(1)).Skip(2).Select(request => request.IfNoneMatch).ToArray());
    }

    [TestMethod]
    public async Task ContradictoryNotModifiedOnTheFirstPageRecheckRetriesUnconditionally()
    {
        var github = new FakeGitHub();
        github.User();
        github.On(Page(1), () => Json(Threads(Thread("1")), "\"a\"", Page(2)));
        github.On(Page(2), () => Json(Threads(Thread("2")), "\"p2\""));
        github.On(Page(1), () => { var response = NotModified(); response.Headers.TryAddWithoutValidation("Link", $"<{Page(9)}>; rel=\"last\""); return response; });
        github.On(Page(1), () => Json(Threads(Thread("1")), "\"b\"", Page(2)));
        github.On(Page(2), NotModified);
        github.On(Page(1), NotModified);

        var snapshot = await new NotificationFeed(github.NotificationsClient()).LoadAsync(Credential(), TestContext.CancellationToken);

        CollectionAssert.AreEqual(new[] { "1", "2" }, snapshot.Threads.Select(thread => thread.Id).ToArray());
        CollectionAssert.AreEqual(new[] { null, "\"a\"", null, "\"b\"" }, github.To(Page(1)).Select(request => request.IfNoneMatch).ToArray());
    }

    [TestMethod]
    public async Task InvalidatedPageThatFailsAgainPublishesNothing()
    {
        var github = new FakeGitHub();
        var feed = new NotificationFeed(github.NotificationsClient());
        github.User();
        github.On(Page(1), () => Json(Threads(Thread("1")), "\"a1\"", Page(2)));
        github.On(Page(2), () => Json(Threads(Thread("2")), "\"a2\""));
        github.On(Page(1), NotModified);
        await feed.LoadAsync(Credential(), TestContext.CancellationToken);

        github.User();
        github.On(Page(1), NotModified);
        github.On(Page(2), () => { var response = NotModified(); response.Headers.TryAddWithoutValidation("Link", $"<{Page(3)}>; rel=\"next\""); return response; });
        github.On(Page(1), NotModified);
        github.On(Page(2), () => Status(HttpStatusCode.InternalServerError));
        var error = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => feed.LoadAsync(Credential(), TestContext.CancellationToken));
        Assert.AreEqual(NotificationFailureKind.Network, error.Kind);
        Assert.IsEmpty(github.To(Page(3)));

        github.User();
        github.On(Page(1), NotModified);
        github.On(Page(2), () => Json(Threads(Thread("3")), "\"b2\""));
        github.On(Page(1), NotModified);
        var snapshot = await feed.LoadAsync(Credential(), TestContext.CancellationToken);

        CollectionAssert.AreEqual(new[] { "1", "3" }, snapshot.Threads.Select(thread => thread.Id).ToArray());
        CollectionAssert.AreEqual(new[] { null, "\"a2\"", null, null }, github.To(Page(2)).Select(request => request.IfNoneMatch).ToArray());
    }

    [TestMethod]
    [DataRow("<P2>; rel=next", true)]
    [DataRow("<P2>; type=\"application/json\"; rel=\"next\"", true)]
    [DataRow("<P2>; REL=\"next\"", true)]
    [DataRow("<P2>; rel = \"next\"", true)]
    [DataRow("<P2>;rel=\"NEXT\"", true)]
    [DataRow("<P2>; rel=\"prev next\"", true)]
    [DataRow("<x>; title=\"a, b; rel=\\\"next\\\"\", <P2>; rel=\"next\"", true)]
    [DataRow("<x>; title=\"t\", <P0>; rel=\"prev\", <P1>; rel=first, <P9>; rel=\"last\", <P2>; rel=\"next\"", true)]
    [DataRow("<P0>; rel=\"prev\", <P1>; rel=\"first\"", false)]
    [DataRow("<x>; title=\"rel=\\\"next\\\", <y>\"", false)]
    [DataRow("<P2>; rel=\"next", null)]
    [DataRow("<P2> rel=\"next\"", null)]
    [DataRow("P2; rel=\"next\"", null)]
    [DataRow("<P2; rel=\"next\"", null)]
    [DataRow("<P2>; rel=", null)]
    [DataRow("<P2>; rel=\"next\"; rel=\"prev\"", null)]
    [DataRow("<P2>; rel=\"next\", <P2>; rel=\"next\"", null)]
    [DataRow("<P3>; rel=\"next\"", null)]
    public async Task NextRelationIsRecognizedHoweverItIsWrittenAndMalformedLinksFail(string link, bool? hasNext)
    {
        string Expand() => link.Replace("P0", Page(0)).Replace("P1", Page(1)).Replace("P2", Page(2))
            .Replace("P3", Page(3)).Replace("P9", Page(9));
        HttpResponseMessage First()
        {
            var response = Json(Threads(Thread("1")));
            response.Headers.TryAddWithoutValidation("Link", Expand());
            return response;
        }

        var github = new FakeGitHub();
        github.User();
        github.On(Page(1), First);
        github.On(Page(1), First);
        github.On(Page(2), () => Json(Threads(Thread("2"))));
        github.On(Page(1), First);
        var loading = new NotificationFeed(github.NotificationsClient()).LoadAsync(Credential(), TestContext.CancellationToken);

        if (hasNext is null)
        {
            Assert.AreEqual(NotificationFailureKind.Inconsistent, (await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => loading)).Kind);
            Assert.IsEmpty(github.To(Page(2)));
            return;
        }
        var snapshot = await loading;
        CollectionAssert.AreEqual(hasNext.Value ? new[] { "1", "2" } : ["1"], snapshot.Threads.Select(thread => thread.Id).ToArray());
    }

    [TestMethod]
    [DataRow("http://api.github.com/notifications?per_page=50&page=2")]
    [DataRow("https://API.github.com/notifications?per_page=50&page=2")]
    [DataRow("https://api.github.com.evil.example/notifications?per_page=50&page=2")]
    [DataRow("https://user@api.github.com/notifications?per_page=50&page=2")]
    [DataRow("https://api.github.com:8443/notifications?per_page=50&page=2")]
    [DataRow("https://api.github.com/notifications/?per_page=50&page=2")]
    [DataRow("https://api.github.com/notifications?per_page=50&page=3")]
    [DataRow("https://api.github.com/notifications?per_page=50&page=02")]
    [DataRow("https://api.github.com/notifications?per_page=100&page=2")]
    [DataRow("https://api.github.com/notifications?per_page=50&page=2&all=true")]
    [DataRow("https://api.github.com/notifications?per_page=50&page=2&page=2")]
    [DataRow("https://api.github.com/notifications?per_page=50&page=2#x")]
    public async Task UntrustedNextLinkIsNeverFollowed(string next)
    {
        var github = new FakeGitHub();
        github.User();
        github.On(Page(1), () => Json(Threads(Thread("1")), "\"a\"", next));
        github.On(Page(1), () => Json(Threads(Thread("1")), "\"a\"", next));

        var error = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() =>
            new NotificationFeed(github.NotificationsClient()).LoadAsync(Credential(), TestContext.CancellationToken));

        Assert.AreEqual(NotificationFailureKind.Inconsistent, error.Kind);
        Assert.IsTrue(github.Sent.All(request => request.Url is "https://api.github.com/user" || request.Url == Page(1)));
    }

    [TestMethod]
    public async Task NextLinkMayListItsParametersInEitherOrder()
    {
        var github = new FakeGitHub();
        github.User();
        github.On(Page(1), () => Json(Threads(Thread("1")), "\"a\"", "https://api.github.com/notifications?page=2&per_page=50"));
        github.On(Page(2), () => Json(Threads(Thread("2"))));
        github.On(Page(1), NotModified);

        var snapshot = await new NotificationFeed(github.NotificationsClient()).LoadAsync(Credential(), TestContext.CancellationToken);

        Assert.HasCount(2, snapshot.Threads);
    }

    [TestMethod]
    public async Task RedirectIsAFailureAndIsNotFollowed()
    {
        var github = new FakeGitHub();
        github.User();
        github.On(Page(1), () => Status(HttpStatusCode.Found, "", ("Location", "https://evil.example/steal")));

        var error = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() =>
            new NotificationFeed(github.NotificationsClient()).LoadAsync(Credential(), TestContext.CancellationToken));

        Assert.AreEqual(NotificationFailureKind.Network, error.Kind);
        Assert.HasCount(2, github.Sent);
    }

    [TestMethod]
    public async Task DuplicateThreadAcrossPagesRestartsOnceThenFails()
    {
        var github = new FakeGitHub();
        github.User();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            github.On(Page(1), () => Json(Threads(Thread("1")), null, Page(2)));
            github.On(Page(2), () => Json(Threads(Thread("1"))));
        }

        var error = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() =>
            new NotificationFeed(github.NotificationsClient()).LoadAsync(Credential(), TestContext.CancellationToken));

        Assert.AreEqual(NotificationFailureKind.Inconsistent, error.Kind);
        Assert.AreEqual(2, github.To(Page(2)).Count());
    }

    [TestMethod]
    public async Task ChangedFirstPageAfterTheChainRestartsTheLoad()
    {
        var github = new FakeGitHub();
        github.User();
        github.On(Page(1), () => Json(Threads(Thread("1")), "\"a\"", Page(2)));
        github.On(Page(2), () => Json(Threads(Thread("2"))));
        github.On(Page(1), () => Json(Threads(Thread("3"), Thread("1")), "\"b\"", Page(2)));
        github.On(Page(1), NotModified);
        github.On(Page(2), () => Json(Threads(Thread("2"))));
        github.On(Page(1), NotModified);

        var snapshot = await new NotificationFeed(github.NotificationsClient()).LoadAsync(Credential(), TestContext.CancellationToken);

        CollectionAssert.AreEqual(new[] { "3", "1", "2" }, snapshot.Threads.Select(thread => thread.Id).ToArray());
    }

    [TestMethod]
    [DataRow(null, 120)]
    [DataRow("180", 180)]
    public async Task LongestPollIntervalOfTheChainApplies(string? recheckPoll, int expected)
    {
        var github = new FakeGitHub();
        github.User();
        github.On(Page(1), () => Json(Threads(Thread("1")), "\"a\"", Page(2), "60"));
        github.On(Page(2), () => Json(Threads(Thread("2")), null, null, "120"));
        github.On(Page(1), () => recheckPoll is null ? NotModified() : Json(Threads(Thread("1")), "\"a\"", Page(2), recheckPoll));

        var snapshot = await new NotificationFeed(github.NotificationsClient()).LoadAsync(Credential(), TestContext.CancellationToken);

        CollectionAssert.AreEqual(new[] { "1", "2" }, snapshot.Threads.Select(thread => thread.Id).ToArray());
        Assert.AreEqual(TimeSpan.FromSeconds(expected), snapshot.PollInterval);
    }

    [TestMethod]
    public async Task LongerPollIntervalFromARetriedAttemptStillApplies()
    {
        var github = new FakeGitHub();
        github.User();
        github.On(Page(1), () => Json(Threads(Thread("1")), "\"a\"", Page(2), "60"));
        github.On(Page(2), () => Json(Threads(Thread("2")), null, null, "60"));
        // The recheck that finds the first page changed also asks for a longer wait.
        github.On(Page(1), () => Json(Threads(Thread("3")), "\"b\"", Page(2), "300"));
        github.On(Page(1), () => Json(Threads(Thread("3")), "\"c\"", null, "60"));

        var snapshot = await new NotificationFeed(github.NotificationsClient()).LoadAsync(Credential(), TestContext.CancellationToken);

        CollectionAssert.AreEqual(new[] { "3" }, snapshot.Threads.Select(thread => thread.Id).ToArray());
        Assert.AreEqual(TimeSpan.FromSeconds(300), snapshot.PollInterval);
    }

    [TestMethod]
    [DataRow("contradictory 304")]
    [DataRow("two next pages")]
    public async Task RetriedLoadKeepsTheWaitOfARecheckTheClientRejected(string recheck)
    {
        var github = new FakeGitHub();
        github.User();
        github.On(Page(1), () => Json(Threads(Thread("1")), "\"a\"", Page(2), "60"));
        github.On(Page(2), () => Json(Threads(Thread("2")), null, null, "60"));
        github.On(Page(1), () => recheck == "contradictory 304"
            ? Status(HttpStatusCode.NotModified, "", ("Link", $"<{Page(1)}>; rel=\"first\""), ("X-Poll-Interval", "300"))
            : Status(HttpStatusCode.OK, Threads(Thread("1")), ("Link", $"<{Page(2)}>; rel=\"next\", <{Page(3)}>; rel=\"next\""),
                ("X-Poll-Interval", "300")));
        github.On(Page(1), () => Json(Threads(Thread("3")), "\"c\"", null, "60"));

        var snapshot = await new NotificationFeed(github.NotificationsClient()).LoadAsync(Credential(), TestContext.CancellationToken);

        CollectionAssert.AreEqual(new[] { "3" }, snapshot.Threads.Select(thread => thread.Id).ToArray());
        Assert.AreEqual(TimeSpan.FromSeconds(300), snapshot.PollInterval);
    }

    [TestMethod]
    public async Task FirstPageLosingItsNextPageAfterTheChainRestartsTheLoad()
    {
        var github = new FakeGitHub();
        github.User();
        github.On(Page(1), () => Json(Threads(Thread("1")), "\"a\"", Page(2)));
        github.On(Page(2), () => Json(Threads(Thread("2"))));
        // The same first page, but the second was read elsewhere meanwhile.
        github.On(Page(1), () => Json(Threads(Thread("1")), "\"b\""));
        github.On(Page(1), NotModified);

        var snapshot = await new NotificationFeed(github.NotificationsClient()).LoadAsync(Credential(), TestContext.CancellationToken);

        CollectionAssert.AreEqual(new[] { "1" }, snapshot.Threads.Select(thread => thread.Id).ToArray());
        Assert.HasCount(1, github.To(Page(2)));
    }

    [TestMethod]
    public async Task TooManyPagesFailsInsteadOfTruncating()
    {
        var github = new FakeGitHub();
        github.User();
        for (var page = 1; page <= NotificationFeed.MaxPages; page++)
        {
            var current = page;
            github.On(Page(page), () => Json(Threads(Thread($"{current}")), null, Page(current + 1)));
        }

        var error = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() =>
            new NotificationFeed(github.NotificationsClient()).LoadAsync(Credential(), TestContext.CancellationToken));

        Assert.AreEqual(NotificationFailureKind.TooMany, error.Kind);
        Assert.IsEmpty(github.To(Page(NotificationFeed.MaxPages + 1)));
    }

    [TestMethod]
    public async Task AnotherAccountNeverUsesTheFirstAccountsCache()
    {
        var github = new FakeGitHub();
        var feed = new NotificationFeed(github.NotificationsClient());
        github.User(1, "first");
        github.On(Page(1), () => Json(Threads(Thread("1")), "\"a\""));
        await feed.LoadAsync(Credential(1, "first-token"), TestContext.CancellationToken);

        github.User(2, "second");
        github.On(Page(1), () => Json(Threads(Thread("2")), "\"b\""));
        var snapshot = await feed.LoadAsync(Credential(2, "second-token"), TestContext.CancellationToken);

        Assert.AreEqual(new GitHubAccount(2, "second"), snapshot.Account);
        Assert.IsNull(github.To(Page(1)).Last().IfNoneMatch);
        Assert.IsTrue(github.Sent.Skip(2).All(request => request.Authorization == "Bearer second-token"));
    }

    [TestMethod]
    public async Task LoadsNeverOverlap()
    {
        var github = new FakeGitHub();
        var feed = new NotificationFeed(github.NotificationsClient());
        var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        github.User();
        github.On(Page(1), _ => held.Task);
        github.User();
        github.On(Page(1), () => Json(Threads(Thread("2"))));

        var first = feed.LoadAsync(Credential(), TestContext.CancellationToken);
        var second = feed.LoadAsync(Credential(), TestContext.CancellationToken);
        while (!github.To(Page(1)).Any())
            await Task.Delay(10, TestContext.CancellationToken);
        await Task.Delay(100, TestContext.CancellationToken);

        Assert.HasCount(2, github.Sent);
        held.SetResult(Json(Threads(Thread("1"))));
        Assert.AreEqual("1", (await first).Threads.Single().Id);
        Assert.AreEqual("2", (await second).Threads.Single().Id);
    }
}
