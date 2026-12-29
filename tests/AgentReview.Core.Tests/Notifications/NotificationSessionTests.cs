using System.Net;
using AgentReview.Core.Notifications;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static AgentReview.Core.Tests.Notifications.FakeGitHub;

namespace AgentReview.Core.Tests.Notifications;

[TestClass]
public sealed class NotificationSessionTests
{
    private const string Later = "2026-01-02T00:00:00Z";
    private static readonly string Mark1 = "https://api.github.com/notifications/threads/1";

    public TestContext TestContext { get; set; } = null!;

    private static (FakeGitHub GitHub, NotificationSession Session) Create()
    {
        var github = new FakeGitHub();
        var client = github.NotificationsClient();
        return (github, new NotificationSession(new NotificationFeed(client), client));
    }

    private static void Queue(FakeGitHub github, long user, params string[] threads)
    {
        github.User(user, user == 1 ? "octo" : $"user{user}");
        github.On(Page(1), () => Json(Threads(threads), "\"e\""));
    }

    private static TaskCompletionSource<HttpResponseMessage> Hold(FakeGitHub github, string url)
    {
        var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        github.On(url, _ => held.Task);
        return held;
    }

    private static async Task WaitForRequest(FakeGitHub github, string url, int count)
    {
        while (github.To(url).Count() < count)
            await Task.Delay(5);
    }

    private static string Shown(NotificationSession session) =>
        string.Join(",", session.Rows.Select(row => $"{row.Thread.Id}:{row.Mark}"));

    [TestMethod]
    public async Task SuccessfulMarkStaysHiddenUntilALaterLoadOmitsItOrShowsNewerActivity()
    {
        var (github, session) = Create();
        var token = TestContext.CancellationToken;
        Queue(github, 1, Thread("1"), Thread("2"));
        await session.LoadAsync(Credential(), token);

        var patch = Hold(github, Mark1);
        var mark = session.MarkReadAsync(session.Rows[0].Thread, Credential(), token);
        Assert.AreEqual("1:Marking,2:None", Shown(session));

        // This load starts before the mark settles, so its copy of thread 1 can't bring it back.
        github.User();
        var page = Hold(github, Page(1));
        var early = session.LoadAsync(Credential(), token);
        await WaitForRequest(github, Page(1), 2);
        patch.SetResult(Status(HttpStatusCode.ResetContent));
        await mark;
        Assert.AreEqual("2:None", Shown(session));
        page.SetResult(Json(Threads(Thread("1"), Thread("2")), "\"e\""));
        await early;
        Assert.AreEqual("2:None", Shown(session));

        // GitHub may still list it for a while; an unchanged copy from a later load stays hidden without a rebuild.
        var changes = 0;
        session.Changed += () => changes++;
        github.User();
        github.On(Page(1), NotModified);
        await session.LoadAsync(Credential(), token);
        Assert.AreEqual("2:None", Shown(session));
        Assert.AreEqual(0, changes);

        github.User();
        github.On(Page(1), () => Json(Threads(Thread("1", updated: Later), Thread("2")), "\"f\""));
        await session.LoadAsync(Credential(), token);
        Assert.AreEqual("1:None,2:None", Shown(session));
        Assert.AreEqual(1, github.To(Mark1).Count());
    }

    [TestMethod]
    public async Task MarkSucceededThenOmittedIsForgottenSoTheSameUpdateShowsAgain()
    {
        var (github, session) = Create();
        var token = TestContext.CancellationToken;
        Queue(github, 1, Thread("1"));
        await session.LoadAsync(Credential(), token);
        github.On(Mark1, () => Status(HttpStatusCode.ResetContent));
        await session.MarkReadAsync(session.Rows[0].Thread, Credential(), token);

        Queue(github, 1);
        await session.LoadAsync(Credential(), token);
        Queue(github, 1, Thread("1"));
        await session.LoadAsync(Credential(), token);

        Assert.AreEqual("1:None", Shown(session));
    }

    [TestMethod]
    public async Task OmissionByALoadStartedBeforeTheMarkSucceededDoesNotForgetIt()
    {
        var (github, session) = Create();
        var token = TestContext.CancellationToken;
        Queue(github, 1, Thread("1"));
        await session.LoadAsync(Credential(), token);
        var patch = Hold(github, Mark1);
        var mark = session.MarkReadAsync(session.Rows[0].Thread, Credential(), token);
        github.User();
        var page = Hold(github, Page(1));
        var early = session.LoadAsync(Credential(), token);
        await WaitForRequest(github, Page(1), 2);
        patch.SetResult(Status(HttpStatusCode.ResetContent));
        await mark;
        page.SetResult(Json(Threads(), "\"e\""));
        await early;

        Queue(github, 1, Thread("1"));
        await session.LoadAsync(Credential(), token);

        Assert.AreEqual("", Shown(session));
    }

    [TestMethod]
    public async Task FailedMarkKeepsItsErrorUntilRetriedOnTheSameThread()
    {
        var (github, session) = Create();
        var token = TestContext.CancellationToken;
        Queue(github, 1, Thread("1"), Thread("2"));
        await session.LoadAsync(Credential(), token);

        var patch = Hold(github, Mark1);
        var mark = session.MarkReadAsync(session.Rows[0].Thread, Credential(), token);
        github.User();
        var page = Hold(github, Page(1));
        var early = session.LoadAsync(Credential(), token);
        await WaitForRequest(github, Page(1), 2);
        patch.SetResult(Status(HttpStatusCode.Forbidden));
        await mark;
        // Omitted by a load that started before the failure, so the failure isn't forgotten.
        page.SetResult(Json(Threads(Thread("2")), "\"e\""));
        await early;
        Assert.AreEqual("2:None,1:Failed", Shown(session));
        Assert.IsNotNull(session.Rows[1].Error);
        Queue(github, 1, Thread("1"), Thread("2"));
        await session.LoadAsync(Credential(), token);
        Assert.AreEqual("1:Failed,2:None", Shown(session));
        Assert.IsNotNull(session.Rows[0].Error);

        github.On(Mark1, () => Status(HttpStatusCode.ResetContent));
        await session.MarkReadAsync(session.Rows[0].Thread, Credential(), token);

        Assert.AreEqual("2:None", Shown(session));
        CollectionAssert.AreEqual(new[] { Mark1, Mark1 },
            github.Sent.Where(request => request.Method == HttpMethod.Patch).Select(request => request.Url).ToArray());
    }

    [TestMethod]
    public async Task FailedMarkOmittedByAnEarlierLoadCanBeRetried()
    {
        var (github, session) = Create();
        var token = TestContext.CancellationToken;
        Queue(github, 1, Thread("1"), Thread("2"));
        await session.LoadAsync(Credential(), token);
        var patch = Hold(github, Mark1);
        var mark = session.MarkReadAsync(session.Rows[0].Thread, Credential(), token);
        github.User();
        var page = Hold(github, Page(1));
        var early = session.LoadAsync(Credential(), token);
        await WaitForRequest(github, Page(1), 2);
        patch.SetResult(Status(HttpStatusCode.BadGateway));
        await mark;
        page.SetResult(Json(Threads(Thread("2")), "\"e\""));
        await early;

        github.On(Mark1, () => Status(HttpStatusCode.ResetContent));
        await session.MarkReadAsync(session.Rows.Single(row => row.Mark == NotificationMarkState.Failed).Thread, Credential(), token);

        Assert.AreEqual("2:None", Shown(session));
        CollectionAssert.AreEqual(new[] { Mark1, Mark1 },
            github.Sent.Where(request => request.Method == HttpMethod.Patch).Select(request => request.Url).ToArray());
    }

    [TestMethod]
    public async Task LoadStartedBeforeANewerOneChangesNothingEvenWhenTheNewerFails()
    {
        var (github, session) = Create();
        var token = TestContext.CancellationToken;
        Queue(github, 1, Thread("1"));
        await session.LoadAsync(Credential(), token);
        var changes = 0;
        session.Changed += () => changes++;

        github.User();
        var page = Hold(github, Page(1));
        var older = session.LoadAsync(Credential(), token);
        await WaitForRequest(github, Page(1), 2);
        // The newer load waits for the older one to leave the feed, then fails.
        github.User();
        github.On(Page(1), () => Status(HttpStatusCode.BadGateway));
        var newer = session.LoadAsync(Credential(), token);
        page.SetResult(Json(Threads(Thread("9")), "\"f\""));
        await older;
        Assert.AreEqual("1:None", Shown(session));

        await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => newer);
        Assert.AreEqual("1:None", Shown(session));
        Assert.AreEqual(0, changes);
    }

    [TestMethod]
    [DataRow(404, "Couldn't mark as read. GitHub returned HTTP 404.")]
    [DataRow(502, "Couldn't mark as read. GitHub returned HTTP 502.")]
    [DataRow(403, NotificationSession.PermissionMessage)]
    public async Task RefusedMarkShowsItsErrorAndRetriesTheSameThread(int status, string message)
    {
        var (github, session) = Create();
        var token = TestContext.CancellationToken;
        Queue(github, 1, Thread("1"), Thread("2"));
        await session.LoadAsync(Credential(), token);
        github.On(Mark1, () => Status((HttpStatusCode)status));
        await session.MarkReadAsync(session.Rows[0].Thread, Credential(), token);
        Assert.AreEqual("1:Failed,2:None", Shown(session));
        Assert.AreEqual(message, session.Rows[0].Error);

        github.On(Mark1, () => Status(HttpStatusCode.ResetContent));
        await session.MarkReadAsync(session.Rows[0].Thread, Credential(), token);

        Assert.AreEqual("2:None", Shown(session));
        Assert.AreEqual(2, github.To(Mark1).Count());
        Assert.HasCount(2, github.Sent.Where(request => request.Method == HttpMethod.Patch));
    }

    [TestMethod]
    [DataRow("connection")]
    [DataRow("timeout")]
    public async Task UnansweredMarkSaysItWasntConfirmedUntilALaterLoadOmitsIt(string failure)
    {
        var (github, session) = Create();
        var token = TestContext.CancellationToken;
        Queue(github, 1, Thread("1"), Thread("2"));
        await session.LoadAsync(Credential(), token);
        var patch = Hold(github, Mark1);
        var mark = session.MarkReadAsync(session.Rows[0].Thread, Credential(), token);
        github.User();
        var page = Hold(github, Page(1));
        var early = session.LoadAsync(Credential(), token);
        await WaitForRequest(github, Page(1), 2);
        patch.SetException(failure == "connection" ? new HttpRequestException("refused") : new TaskCanceledException("timed out"));
        await mark;
        Assert.AreEqual("1:Failed,2:None", Shown(session));
        Assert.AreEqual(NotificationSession.UnconfirmedMessage, session.Rows[0].Error);

        // A load that started before the failure, even one omitting or updating the thread, changes nothing.
        page.SetResult(Json(Threads(Thread("1", updated: Later), Thread("2")), "\"e\""));
        await early;
        Queue(github, 1, Thread("1"), Thread("2"));
        await session.LoadAsync(Credential(), token);
        Assert.AreEqual("1:Failed,2:None", Shown(session), "A later load still listing it keeps the error.");
        Assert.AreEqual(NotificationSession.UnconfirmedMessage, session.Rows[0].Error);

        Queue(github, 1, Thread("2"));
        await session.LoadAsync(Credential(), token);
        Queue(github, 1, Thread("1"), Thread("2"));
        await session.LoadAsync(Credential(), token);
        Assert.AreEqual("1:None,2:None", Shown(session), "A later load omitting it settles the mark.");
    }

    [TestMethod]
    public async Task MarkCanceledByTheUserLeavesTheThreadUnread()
    {
        var (github, session) = Create();
        Queue(github, 1, Thread("1"));
        await session.LoadAsync(Credential(), TestContext.CancellationToken);
        Hold(github, Mark1);
        using var cancel = new CancellationTokenSource();
        var mark = session.MarkReadAsync(session.Rows[0].Thread, Credential(), cancel.Token);
        await WaitForRequest(github, Mark1, 1);
        await cancel.CancelAsync();
        await mark;
        Assert.AreEqual("1:None", Shown(session));

        github.On(Mark1, () => Status(HttpStatusCode.ResetContent));
        await session.MarkReadAsync(session.Rows[0].Thread, Credential(), TestContext.CancellationToken);
        Assert.AreEqual("", Shown(session));
    }
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task MarkWithARenewedSignInChecksItIsStillTheSameAccount(long renewedAs)
    {
        var (github, session) = Create();
        var token = TestContext.CancellationToken;
        Queue(github, 1, Thread("1"));
        await session.LoadAsync(Credential(), token);
        github.User(renewedAs, renewedAs == 1 ? "octo" : "other");
        github.On(Mark1, () => Status(HttpStatusCode.ResetContent));

        await session.MarkReadAsync(session.Rows[0].Thread, Credential(2), token);

        Assert.AreEqual(renewedAs == 1 ? "" : "1:Failed", Shown(session));
        Assert.AreEqual(renewedAs == 1 ? 1 : 0, github.To(Mark1).Count());
        Assert.AreEqual(2, github.To("https://api.github.com/user").Count());
    }

    [TestMethod]
    public async Task FailedLoadAsAnotherAccountDropsTheEarlierAccountsRowsAndMarks()
    {
        var (github, session) = Create();
        var token = TestContext.CancellationToken;
        Queue(github, 1, Thread("1"), Thread("2"));
        await session.LoadAsync(Credential(), token);
        var earlier = Hold(github, Mark1);
        var held = session.MarkReadAsync(session.Rows[0].Thread, Credential(), token);
        await WaitForRequest(github, Mark1, 1);
        var old = session.Rows[1].Thread;

        github.User(2, "other");
        github.On(Page(1), () => Status(HttpStatusCode.InternalServerError));
        var error = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => session.LoadAsync(Credential(2), token));
        Assert.IsTrue(error.AccountChanged);
        Assert.AreEqual(2, error.Account?.Id);
        Assert.AreEqual("", Shown(session));
        await session.MarkReadAsync(old, Credential(2), token);
        Assert.AreEqual(0, github.To("https://api.github.com/notifications/threads/2").Count());

        // The second account has a thread with the same ID; the first account's mark settling doesn't touch its mark.
        github.User(2, "other");
        github.On(Page(1), () => Json(Threads(Thread("1")), "\"e\""));
        await session.LoadAsync(Credential(2), token);
        var later = Hold(github, Mark1);
        var mark = session.MarkReadAsync(session.Rows[0].Thread, Credential(2), token);
        await WaitForRequest(github, Mark1, 2);
        earlier.SetResult(Status(HttpStatusCode.BadGateway));
        await held;
        Assert.AreEqual("1:Marking", Shown(session));
        later.SetResult(Status(HttpStatusCode.ResetContent));
        await mark;
        Assert.AreEqual("", Shown(session));
    }

    [TestMethod]
    [DataRow("same account")]
    [DataRow("rejected sign-in")]
    [DataRow("no answer")]
    public async Task FailedLoadThatDoesntShowAnotherAccountKeepsTheRows(string failure)
    {
        var (github, session) = Create();
        var token = TestContext.CancellationToken;
        Queue(github, 1, Thread("1"));
        await session.LoadAsync(Credential(), token);

        if (failure == "same account")
        {
            github.User(1, "octo");
            github.On(Page(1), () => Status(HttpStatusCode.InternalServerError));
        }
        else
        {
            github.On("https://api.github.com/user", _ => failure == "rejected sign-in"
                ? Task.FromResult(Status(HttpStatusCode.Unauthorized))
                : Task.FromException<HttpResponseMessage>(new HttpRequestException("refused")));
        }
        var error = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => session.LoadAsync(Credential(2), token));

        Assert.IsFalse(error.AccountChanged);
        Assert.AreEqual(failure == "same account" ? 1 : null, error.Account?.Id);
        Assert.AreEqual("1:None", Shown(session));
    }

    [TestMethod]
    [DataRow("newer load")]
    [DataRow("newer sign-in")]
    public async Task FailedLoadAsAnotherAccountChangesNothingOnceSuperseded(string superseded)
    {
        var (github, session) = Create();
        var token = TestContext.CancellationToken;
        Queue(github, 1, Thread("1"), Thread("2"));
        await session.LoadAsync(Credential(), token);
        github.User(2, "other");
        var page = Hold(github, Page(1));
        var stale = session.LoadAsync(Credential(2), token);
        await WaitForRequest(github, Page(1), 2);

        Task newer;
        if (superseded == "newer load")
        {
            Queue(github, 1, Thread("1"), Thread("2"));
            newer = session.LoadAsync(Credential(2), token);
        }
        else
        {
            github.User(1, "octo");
            github.On("https://api.github.com/notifications/threads/2", () => Status(HttpStatusCode.ResetContent));
            await session.MarkReadAsync(session.Rows[1].Thread, Credential(3), token);
            newer = Task.CompletedTask;
        }
        page.SetResult(Status(HttpStatusCode.InternalServerError));
        var error = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => stale);

        Assert.IsFalse(error.AccountChanged);
        Assert.AreEqual(superseded == "newer load" ? "1:None,2:None" : "1:None", Shown(session));
        await newer;
        Assert.AreEqual(superseded == "newer load" ? "1:None,2:None" : "1:None", Shown(session));
    }

    [TestMethod]
    public async Task LoadAsAnotherAccountChangesNothingOnceANewerSignInMarked()
    {
        var (github, session) = Create();
        var token = TestContext.CancellationToken;
        Queue(github, 1, Thread("1"), Thread("2"));
        await session.LoadAsync(Credential(), token);
        github.User(2, "other");
        var page = Hold(github, Page(1));
        var stale = session.LoadAsync(Credential(2), token);
        await WaitForRequest(github, Page(1), 2);

        // A newer sign-in, still the first account, fails to mark while the older load is held.
        github.User(1, "octo");
        github.On(Mark1, () => Status(HttpStatusCode.BadGateway));
        await session.MarkReadAsync(session.Rows[0].Thread, Credential(3), token);
        Assert.AreEqual("1:Failed,2:None", Shown(session));
        // The newer sign-in's load waits for the older one to finish with the feed.
        github.User(1, "octo");
        var newerPage = Hold(github, Page(1));
        var newer = session.LoadAsync(Credential(3), token);

        page.SetResult(Json(Threads(Thread("9")), "\"o\""));
        await stale;
        await WaitForRequest(github, Page(1), 3);
        Assert.AreEqual("1:Failed,2:None", Shown(session), "The older sign-in's account doesn't replace the rows.");
        Assert.AreEqual("Couldn't mark as read. GitHub returned HTTP 502.", session.Rows[0].Error);

        newerPage.SetResult(Json(Threads(Thread("1"), Thread("2")), "\"e\""));
        await newer;
        Assert.AreEqual("1:Failed,2:None", Shown(session));
    }
    [TestMethod]
    [DataRow("connection")]
    [DataRow("timeout")]
    public async Task UnansweredSignInCheckSaysNoMarkWasSentAndRetries(string failure)
    {
        var (github, session) = Create();
        var token = TestContext.CancellationToken;
        Queue(github, 1, Thread("1"), Thread("2"));
        await session.LoadAsync(Credential(), token);
        var user = Hold(github, "https://api.github.com/user");

        var mark = session.MarkReadAsync(session.Rows[0].Thread, Credential(2), token);
        await WaitForRequest(github, "https://api.github.com/user", 2);
        user.SetException(failure == "connection" ? new HttpRequestException("refused") : new TaskCanceledException("timed out"));
        await mark;

        Assert.AreEqual("1:Failed,2:None", Shown(session));
        Assert.AreEqual(NotificationSession.NotSentMessage, session.Rows[0].Error);
        Assert.AreEqual(0, github.To(Mark1).Count());

        github.User(1, "octo");
        github.On(Mark1, () => Status(HttpStatusCode.ResetContent));
        await session.MarkReadAsync(session.Rows[0].Thread, Credential(2), token);
        Assert.AreEqual("2:None", Shown(session));
        Assert.AreEqual(1, github.To(Mark1).Count());
        Assert.HasCount(1, github.Sent.Where(request => request.Method == HttpMethod.Patch));
    }

    [TestMethod]
    public async Task ThreadBeingMarkedIsNotMarkedAgain()
    {
        var (github, session) = Create();
        var token = TestContext.CancellationToken;
        Queue(github, 1, Thread("1"));
        await session.LoadAsync(Credential(), token);
        var thread = session.Rows[0].Thread;
        var patch = Hold(github, Mark1);
        var first = session.MarkReadAsync(thread, Credential(), token);

        // Still in flight when it disappears and reappears.
        Queue(github, 1);
        await session.LoadAsync(Credential(), token);
        Queue(github, 1, Thread("1"));
        await session.LoadAsync(Credential(), token);
        await session.MarkReadAsync(thread, Credential(), token);
        Assert.AreEqual("1:Marking", Shown(session));

        patch.SetResult(Status(HttpStatusCode.ResetContent));
        await first;
        Assert.AreEqual(1, github.To(Mark1).Count());
        Assert.AreEqual("", Shown(session));
    }

    [TestMethod]
    public async Task MarkCompletingAfterAnAccountSwitchChangesNothing()
    {
        var (github, session) = Create();
        var token = TestContext.CancellationToken;
        Queue(github, 1, Thread("1"));
        await session.LoadAsync(Credential(), token);
        var patch = Hold(github, Mark1);
        var mark = session.MarkReadAsync(session.Rows[0].Thread, Credential(), token);
        await WaitForRequest(github, Mark1, 1);

        Queue(github, 2, Thread("1"));
        await session.LoadAsync(Credential(2), token);
        Queue(github, 1, Thread("1"));
        await session.LoadAsync(Credential(3), token);
        var again = Hold(github, Mark1);
        var second = session.MarkReadAsync(session.Rows[0].Thread, Credential(3), token);
        await WaitForRequest(github, Mark1, 2);

        // The first account's old request settling can't settle the new one.
        patch.SetResult(Status(HttpStatusCode.ResetContent));
        await mark;
        Assert.AreEqual("1:Marking", Shown(session));

        again.SetResult(Status(HttpStatusCode.Forbidden));
        await second;
        Assert.AreEqual("1:Failed", Shown(session));
    }

    [TestMethod]
    public async Task MarkCompletingAfterCredentialRenewalIsUncertainUntilALaterLoad()
    {
        var (github, session) = Create();
        var token = TestContext.CancellationToken;
        Queue(github, 1, Thread("1"));
        await session.LoadAsync(Credential(), token);
        var patch = Hold(github, Mark1);
        var mark = session.MarkReadAsync(session.Rows[0].Thread, Credential(), token);
        await WaitForRequest(github, Mark1, 1);

        Queue(github, 1, Thread("1"));
        await session.LoadAsync(Credential(2), token);
        patch.SetResult(Status(HttpStatusCode.ResetContent));
        await mark;
        Assert.AreEqual("1:None", Shown(session));

        Queue(github, 1);
        await session.LoadAsync(Credential(2), token);
        Assert.AreEqual("", Shown(session));
    }

    [TestMethod]
    [DataRow(502, "Couldn't mark as read. GitHub returned HTTP 502.")]
    [DataRow(403, NotificationSession.PermissionMessage)]
    public async Task MarkRefusedAfterCredentialRenewalKeepsItsErrorAndRetries(int status, string message)
    {
        var (github, session) = Create();
        var token = TestContext.CancellationToken;
        Queue(github, 1, Thread("1"), Thread("2"));
        await session.LoadAsync(Credential(), token);
        var patch = Hold(github, Mark1);
        var mark = session.MarkReadAsync(session.Rows[0].Thread, Credential(), token);
        await WaitForRequest(github, Mark1, 1);

        Queue(github, 1, Thread("1"), Thread("2"));
        await session.LoadAsync(Credential(2), token);
        patch.SetResult(Status((HttpStatusCode)status));
        await mark;
        Assert.AreEqual("1:Failed,2:None", Shown(session));
        Assert.AreEqual(message, session.Rows[0].Error);

        Queue(github, 1, Thread("1"), Thread("2"));
        await session.LoadAsync(Credential(2), token);
        Assert.AreEqual("1:Failed,2:None", Shown(session));

        github.On(Mark1, () => Status(HttpStatusCode.ResetContent));
        await session.MarkReadAsync(session.Rows[0].Thread, Credential(2), token);
        Assert.AreEqual("2:None", Shown(session));
        Assert.AreEqual(2, github.To(Mark1).Count());
        Assert.HasCount(2, github.Sent.Where(request => request.Method == HttpMethod.Patch));
    }

    private static readonly string AllPage1 = GitHubNotificationsClient.PageUrl(1, all: true);

    private static (FakeGitHub GitHub, NotificationSession Session) CreateAll()
    {
        var github = new FakeGitHub();
        var client = github.NotificationsClient();
        return (github, new NotificationSession(new NotificationFeed(client, all: true), client));
    }

    private async Task LoadAll(FakeGitHub github, NotificationSession session, bool unread)
    {
        github.User();
        github.On(AllPage1, () => Json(Threads(Thread("1", unread: unread))));
        await session.LoadAsync(Credential(), TestContext.CancellationToken);
    }

    private static string ShownAll(NotificationSession session) =>
        string.Join(",", session.Rows.Select(row => $"{row.Thread.Id}:{row.Mark}:{(row.Thread.Unread ? "unread" : "read")}"));

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task WithReadThreadsAMarkShowsReadUntilALaterLoadReportsItRead(bool markSettlesFirst)
    {
        var (github, session) = CreateAll();
        var token = TestContext.CancellationToken;
        await LoadAll(github, session, unread: true);

        var patch = Hold(github, Mark1);
        var mark = session.MarkReadAsync(session.Rows[0].Thread, Credential(), token);
        github.User();
        var page = Hold(github, AllPage1);
        var early = session.LoadAsync(Credential(), token);
        await WaitForRequest(github, AllPage1, 2);
        // This load started before the mark settled, so its unread copy can't undo the mark in either order.
        if (markSettlesFirst)
        {
            patch.SetResult(Status(HttpStatusCode.ResetContent));
            await mark;
            page.SetResult(Json(Threads(Thread("1"))));
            await early;
        }
        else
        {
            page.SetResult(Json(Threads(Thread("1"))));
            await early;
            Assert.AreEqual("1:Marking:unread", ShownAll(session));
            patch.SetResult(Status(HttpStatusCode.ResetContent));
            await mark;
        }
        Assert.AreEqual("1:None:read", ShownAll(session), "The thread stays listed, as read.");

        await LoadAll(github, session, unread: true);
        Assert.AreEqual("1:None:read", ShownAll(session), "GitHub not reporting the mark yet doesn't undo it.");
        await LoadAll(github, session, unread: false);
        Assert.AreEqual("1:None:read", ShownAll(session));
        // Settled, so GitHub decides again.
        await LoadAll(github, session, unread: true);
        Assert.AreEqual("1:None:unread", ShownAll(session));
    }

    [TestMethod]
    public async Task WithReadThreadsAFailedMarkClearsOnceALaterLoadReportsItRead()
    {
        var (github, session) = CreateAll();
        var token = TestContext.CancellationToken;
        await LoadAll(github, session, unread: true);

        var patch = Hold(github, Mark1);
        var mark = session.MarkReadAsync(session.Rows[0].Thread, Credential(), token);
        github.User();
        var page = Hold(github, AllPage1);
        var early = session.LoadAsync(Credential(), token);
        await WaitForRequest(github, AllPage1, 2);
        patch.SetResult(Status(HttpStatusCode.BadGateway));
        await mark;
        // Started before the mark failed, so it can't tell whether the failure still applies.
        page.SetResult(Json(Threads(Thread("1", unread: false))));
        await early;
        Assert.AreEqual("1:Failed:read", ShownAll(session));

        await LoadAll(github, session, unread: false);
        Assert.AreEqual("1:None:read", ShownAll(session), "Read on GitHub meanwhile, so the error no longer applies.");
    }

    [TestMethod]
    public async Task WithReadThreadsAnAbandonedMarkShowsWhatWasLoaded()
    {
        var (github, session) = CreateAll();
        await LoadAll(github, session, unread: true);
        using var abandon = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        Hold(github, Mark1);
        var mark = session.MarkReadAsync(session.Rows[0].Thread, Credential(), abandon.Token);
        await WaitForRequest(github, Mark1, 1);

        abandon.Cancel();
        await mark;

        Assert.AreEqual("1:None:unread", ShownAll(session));
    }
}
