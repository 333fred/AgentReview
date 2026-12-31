using System.Net;
using AgentReview.Core.Notifications;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static AgentReview.Core.Tests.Notifications.FakeGitHub;

namespace AgentReview.Core.Tests.Notifications;

[TestClass]
public sealed class GitHubNotificationsClientTests
{
    public TestContext TestContext { get; set; } = null!;

    /// <summary>A gh runner whose calls are held until the test answers them.</summary>
    private sealed class HeldRunner
    {
        private readonly SemaphoreSlim _started = new(0);
        public List<(IReadOnlyList<string> Arguments, CancellationToken Token, TaskCompletionSource<string> Result)> Calls { get; } = [];

        public Task<string> Run(string directory, string executable, IReadOnlyList<string> arguments, CancellationToken token)
        {
            Assert.AreEqual("gh", executable);
            var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (Calls)
                Calls.Add((arguments, token, result));
            _started.Release();
            return result.Task;
        }

        public async Task<TaskCompletionSource<string>> NextAsync(int index)
        {
            Assert.IsTrue(await _started.WaitAsync(TimeSpan.FromSeconds(30)), "gh auth token was never run.");
            lock (Calls)
                return Calls[index].Result;
        }
    }

    [TestMethod]
    public async Task CredentialComesFromTheEffectiveGhTokenAndNeverShowsIt()
    {
        var runner = new HeldRunner();
        var source = new GitHubCredentialSource(runner.Run);
        var acquiring = source.AcquireAsync(1, TestContext.CancellationToken);
        (await runner.NextAsync(0)).SetResult(Token + "\r\n");
        var credential = await acquiring;

        CollectionAssert.AreEqual(new[] { "auth", "token", "--hostname", "github.com" }, runner.Calls[0].Arguments.ToArray());
        Assert.IsFalse(runner.Calls[0].Token.CanBeCanceled);
        Assert.AreEqual(Token, credential.Token);
        Assert.DoesNotContain(Token, credential.ToString());
        Assert.AreSame(credential.Token, (await source.AcquireAsync(1, TestContext.CancellationToken)).Token);
        Assert.HasCount(1, runner.Calls);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("\n")]
    [DataRow("canary-token\nsecond-line")]
    [DataRow("canary token")]
    [DataRow("canary-tökén")]
    public async Task UnusableGhOutputIsAnAuthFailureThatNeverEchoesIt(string output)
    {
        var source = new GitHubCredentialSource((_, _, _, _) => Task.FromResult(output));

        var error = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => source.AcquireAsync(1, TestContext.CancellationToken));

        Assert.AreEqual(NotificationFailureKind.Auth, error.Kind);
        Assert.AreEqual(GitHubCredentialSource.FailureMessage, error.Message);
        Assert.IsNull(error.InnerException);
    }

    [TestMethod]
    public async Task GhFailureTextIsNeverShown()
    {
        var source = new GitHubCredentialSource((_, _, _, _) => throw new CommandException("gh: canary-token-123 leaked"));

        var error = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => source.AcquireAsync(1, TestContext.CancellationToken));

        Assert.AreEqual(GitHubCredentialSource.FailureMessage, error.Message);
        Assert.IsNull(error.InnerException);
    }

    [TestMethod]
    public async Task NewerGenerationsWaitForTheRunningTokenCommandAndNeverUseItsToken()
    {
        var runner = new HeldRunner();
        var source = new GitHubCredentialSource(runner.Run);
        using var superseded = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var old = source.AcquireAsync(1, superseded.Token);
        var oldCommand = await runner.NextAsync(0);
        superseded.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => old);

        var second = source.AcquireAsync(2, TestContext.CancellationToken);
        var latest = source.AcquireAsync(3, TestContext.CancellationToken);
        await Task.Delay(100, TestContext.CancellationToken);
        Assert.HasCount(1, runner.Calls);
        Assert.IsFalse(runner.Calls[0].Token.IsCancellationRequested);

        oldCommand.SetResult("old-token");
        (await runner.NextAsync(1)).SetResult("new-token");
        var credential = await latest;
        await Assert.ThrowsAsync<OperationCanceledException>(() => second);
        await Assert.ThrowsAsync<OperationCanceledException>(() => source.AcquireAsync(2, TestContext.CancellationToken));
        Assert.HasCount(2, runner.Calls);
        Assert.AreEqual((3L, "new-token"), (credential.Generation, credential.Token));

        var github = new FakeGitHub();
        github.User();
        github.On(Page(1), () => Json(Threads(Thread("1"))));
        await new NotificationFeed(github.NotificationsClient()).LoadAsync(credential, TestContext.CancellationToken);
        Assert.IsTrue(github.Sent.All(request => request.Authorization == "Bearer new-token"));
    }

    [TestMethod]
    public async Task FailuresAreDistinctAndNeverIncludeTheCredentialOrBody()
    {
        async Task<GitHubNotificationsException> FailWith(Func<HttpResponseMessage> respond)
        {
            var github = new FakeGitHub();
            github.On("https://api.github.com/user", respond);
            var error = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() =>
                github.NotificationsClient().GetAccountAsync(Credential(), TestContext.CancellationToken));
            Assert.DoesNotContain(Token, error.Message);
            Assert.DoesNotContain("canary-body", error.Message);
            return error;
        }

        var failures = new[]
        {
            await FailWith(() => Status(HttpStatusCode.Unauthorized, "canary-body")),
            await FailWith(() => Status(HttpStatusCode.Forbidden, "canary-body Resource not accessible")),
            await FailWith(() => Status(HttpStatusCode.Forbidden, "canary-body You have exceeded a secondary rate limit")),
            await FailWith(() => throw new HttpRequestException($"canary-body {Token}")),
        };

        CollectionAssert.AreEqual(new[] { NotificationFailureKind.Auth, NotificationFailureKind.Permission,
            NotificationFailureKind.RateLimited, NotificationFailureKind.Network }, failures.Select(failure => failure.Kind).ToArray());
        Assert.HasCount(4, failures.Select(failure => failure.Message).Distinct());
    }

    [TestMethod]
    public async Task RateLimitResetFarAwayIsHonoredFromTheServersClock()
    {
        var github = new FakeGitHub();
        var client = github.NotificationsClient();
        // The server's clock is ten minutes ahead of ours; the reset is two hours after its time.
        var serverNow = github.Time.Now.AddMinutes(10);
        github.On("https://api.github.com/user", () =>
        {
            var response = Status(HttpStatusCode.Forbidden, "", ("X-RateLimit-Remaining", "0"),
                ("X-RateLimit-Reset", serverNow.AddHours(2).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)));
            response.Headers.Date = serverNow;
            return response;
        });

        var limited = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => client.GetAccountAsync(Credential(), TestContext.CancellationToken));
        Assert.AreEqual((NotificationFailureKind.RateLimited, github.Time.Now.AddHours(2)), (limited.Kind, limited.NotBefore));

        github.Time.Now = github.Time.Now.AddHours(1);
        var blocked = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => client.MarkReadAsync(Credential(), Octo, "1", TestContext.CancellationToken));
        Assert.AreEqual(limited.NotBefore, blocked.NotBefore);
        Assert.HasCount(1, github.Sent);

        github.Time.Now = limited.NotBefore!.Value;
        github.User();
        await client.GetAccountAsync(Credential(), TestContext.CancellationToken);
        Assert.HasCount(2, github.Sent);
    }

    [TestMethod]
    public async Task ForbiddenBodyWithAnUnknownCharsetIsStillClassified()
    {
        var github = new FakeGitHub();
        github.On("https://api.github.com/user", () =>
        {
            var response = Status(HttpStatusCode.Forbidden, "You have exceeded a secondary rate limit");
            response.Content.Headers.Remove("Content-Type");
            response.Content.Headers.TryAddWithoutValidation("Content-Type", "text/plain; charset=bogus");
            return response;
        });

        var error = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() =>
            github.NotificationsClient().GetAccountAsync(Credential(), TestContext.CancellationToken));

        Assert.AreEqual(NotificationFailureKind.RateLimited, error.Kind);
    }

    [TestMethod]
    public async Task AccountRateLimitSurvivesNewCredentialsButNeverBlocksAnotherAccount()
    {
        var github = new FakeGitHub();
        var client = github.NotificationsClient();
        var feed = new NotificationFeed(client);
        var reset = github.Time.Now.AddHours(2);
        github.User(1, "first");
        github.On(Page(1), () => Status(HttpStatusCode.Forbidden, "", ("X-RateLimit-Remaining", "0"),
            ("X-RateLimit-Reset", reset.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture))));
        Assert.AreEqual(reset, (await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() =>
            feed.LoadAsync(Credential(1), TestContext.CancellationToken))).NotBefore);

        // A new generation may verify its identity once, but the verified, limited account sends nothing else.
        github.Time.Now = github.Time.Now.AddHours(1);
        github.User(1, "first");
        await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => feed.LoadAsync(Credential(2), TestContext.CancellationToken));
        await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() =>
            client.MarkReadAsync(Credential(2), new(1, "first"), "5", TestContext.CancellationToken));
        Assert.AreEqual(1, github.To(Page(1)).Count());
        Assert.IsEmpty(github.To("https://api.github.com/notifications/threads/5"));

        // Retrying with either credential doesn't even check identity again.
        await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => feed.LoadAsync(Credential(1), TestContext.CancellationToken));
        await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => feed.LoadAsync(Credential(2), TestContext.CancellationToken));
        Assert.AreEqual(2, github.To("https://api.github.com/user").Count());

        github.User(2, "second");
        github.On(Page(1), () => Json(Threads(Thread("9"))));
        var snapshot = await feed.LoadAsync(Credential(3, "second-token"), TestContext.CancellationToken);
        Assert.AreEqual("9", snapshot.Threads.Single().Id);
    }

    [TestMethod]
    public async Task AccountRateLimitNeverHoldsBackACredentialVerifiedAsAnotherAccount()
    {
        var github = new FakeGitHub();
        var client = github.NotificationsClient();
        var feed = new NotificationFeed(client);
        github.User(1, "first");
        github.On(Page(1), () => Status(HttpStatusCode.TooManyRequests, "", ("Retry-After", "7200")));
        await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => feed.LoadAsync(Credential(1), TestContext.CancellationToken));

        // A mark-read made from the first account's list with the second account's credential is held back, but only it.
        github.User(2, "second");
        Assert.AreEqual(2, (await client.GetAccountAsync(Credential(2), TestContext.CancellationToken)).Id);
        await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() =>
            client.MarkReadAsync(Credential(2), new(1, "first"), "5", TestContext.CancellationToken));

        github.User(2, "second");
        github.On(Page(1), () => Json(Threads(Thread("9"))));
        var snapshot = await feed.LoadAsync(Credential(2), TestContext.CancellationToken);
        Assert.AreEqual("9", snapshot.Threads.Single().Id);
        Assert.IsEmpty(github.To("https://api.github.com/notifications/threads/5"));
    }

    [TestMethod]
    public async Task CredentialVerifiedAsAnotherAccountSendsNothingForTheFirst()
    {
        var github = new FakeGitHub();
        var client = github.NotificationsClient();
        github.User(2, "second");
        Assert.AreEqual(2, (await client.GetAccountAsync(Credential(2), TestContext.CancellationToken)).Id);
        // Had it been sent, this limit belongs to the second account's token and would hold that credential back.
        github.On("https://api.github.com/notifications/threads/5", () => Status(HttpStatusCode.TooManyRequests, "", ("Retry-After", "7200")));

        var refused = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() =>
            client.MarkReadAsync(Credential(2), new(1, "first"), "5", TestContext.CancellationToken));

        Assert.AreEqual(NotificationFailureKind.Auth, refused.Kind);
        Assert.IsEmpty(github.To("https://api.github.com/notifications/threads/5"));
        github.User(2, "second");
        github.On(Page(1), () => Json(Threads(Thread("9"))));
        Assert.AreEqual("9", (await new NotificationFeed(client).LoadAsync(Credential(2), TestContext.CancellationToken)).Threads.Single().Id);

        // Nor does one not yet verified as any account.
        await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() =>
            client.MarkReadAsync(Credential(3), new(1, "first"), "5", TestContext.CancellationToken));
        Assert.IsEmpty(github.To("https://api.github.com/notifications/threads/5"));
    }

    [TestMethod]
    public async Task IdentityCheckLimitOfAVerifiedGenerationHoldsBackItsAccount()
    {
        var github = new FakeGitHub();
        var client = github.NotificationsClient();
        var feed = new NotificationFeed(client);
        github.User();
        await client.GetAccountAsync(Credential(1), TestContext.CancellationToken);
        github.On("https://api.github.com/user", () => Status(HttpStatusCode.TooManyRequests, "", ("Retry-After", "120")));
        await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => client.GetAccountAsync(Credential(1), TestContext.CancellationToken));

        // Returning to the page binds a new generation, which may confirm its identity but sends nothing else as the account.
        github.User();
        var limited = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() =>
            feed.LoadAsync(Credential(2), TestContext.CancellationToken));
        Assert.AreEqual(NotificationFailureKind.RateLimited, limited.Kind);
        Assert.IsEmpty(github.To(Page(1)));

        github.Time.Now = github.Time.Now.AddSeconds(121);
        github.User();
        github.On(Page(1), () => Json(Threads(Thread("9"))));
        Assert.AreEqual("9", (await feed.LoadAsync(Credential(2), TestContext.CancellationToken)).Threads.Single().Id);
    }

    [TestMethod]
    public async Task IdentityCheckLimitOnlyBlocksItsOwnGeneration()
    {
        var github = new FakeGitHub();
        var client = github.NotificationsClient();
        github.On("https://api.github.com/user", () => Status(HttpStatusCode.TooManyRequests, "", ("Retry-After", "3600")));
        await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => client.GetAccountAsync(Credential(1), TestContext.CancellationToken));
        await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => client.GetAccountAsync(Credential(1), TestContext.CancellationToken));
        await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() =>
            client.MarkReadAsync(Credential(1), Octo, "5", TestContext.CancellationToken));
        Assert.HasCount(1, github.Sent);

        github.User();
        Assert.AreEqual(Octo, await client.GetAccountAsync(Credential(2), TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task OutOfRangeResetStillWaitsInsteadOfThrowing()
    {
        var github = new FakeGitHub();
        var client = github.NotificationsClient();
        github.On("https://api.github.com/user", () => Status(HttpStatusCode.Forbidden, "",
            ("X-RateLimit-Remaining", "0"), ("X-RateLimit-Reset", "99999999999999")));

        var error = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => client.GetAccountAsync(Credential(), TestContext.CancellationToken));

        Assert.AreEqual(NotificationFailureKind.RateLimited, error.Kind);
        Assert.IsGreaterThan(github.Time.Now.AddYears(1000), error.NotBefore!.Value);
        await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => client.MarkReadAsync(Credential(), Octo, "1", TestContext.CancellationToken));
        Assert.HasCount(1, github.Sent);
    }

    [TestMethod]
    [DataRow(429, "Retry-After", "120", 120)]
    [DataRow(403, "Retry-After", "5", 60)]
    [DataRow(429, "X-Other", "1", 60)]
    public async Task RetryAfterAndRateLimitsWaitAtLeastAMinute(int status, string header, string value, int seconds)
    {
        var github = new FakeGitHub();
        github.On("https://api.github.com/user", () => Status((HttpStatusCode)status, "", (header, value)));

        var error = await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() =>
            github.NotificationsClient().GetAccountAsync(Credential(), TestContext.CancellationToken));

        Assert.AreEqual((NotificationFailureKind.RateLimited, github.Time.Now.AddSeconds(seconds)), (error.Kind, error.NotBefore));
    }

    [TestMethod]
    [DataRow(205, null)]
    [DataRow(304, null)]
    [DataRow(403, NotificationFailureKind.Permission)]
    [DataRow(404, NotificationFailureKind.Network)]
    [DataRow(500, NotificationFailureKind.Network)]
    public async Task MarkReadPatchesExactlyTheGivenThread(int status, NotificationFailureKind? failure)
    {
        var github = new FakeGitHub();
        github.On("https://api.github.com/notifications/threads/42", () => Status((HttpStatusCode)status));
        var client = github.NotificationsClient();
        github.User();
        await client.GetAccountAsync(Credential(), TestContext.CancellationToken);

        var marking = client.MarkReadAsync(Credential(), Octo, "42", TestContext.CancellationToken);
        if (failure is { } kind)
            Assert.AreEqual(kind, (await Assert.ThrowsExactlyAsync<GitHubNotificationsException>(() => marking)).Kind);
        else
            await marking;

        var request = github.Sent.Single(sent => sent.Method == HttpMethod.Patch);
        Assert.AreEqual((HttpMethod.Patch, $"Bearer {Token}", "2022-11-28", null, null, null),
            (request.Method, request.Authorization, request.ApiVersion, request.IfNoneMatch, request.IfModifiedSince, request.Body));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("../1")]
    [DataRow("1/../2")]
    [DataRow("%31")]
    public async Task MarkReadRejectsAnythingButADigitThreadId(string id)
    {
        var github = new FakeGitHub();

        await Assert.ThrowsExactlyAsync<ArgumentException>(() => github.NotificationsClient().MarkReadAsync(Credential(), Octo, id, TestContext.CancellationToken));

        Assert.IsEmpty(github.Sent);
    }

    [TestMethod]
    [DataRow(null, 60)]
    [DataRow("abc", 60)]
    [DataRow("-5", 60)]
    [DataRow("30", 60)]
    [DataRow("90", 90)]
    public async Task PollIntervalFollowsGitHubButNeverUnderAMinute(string? header, int seconds)
    {
        var github = new FakeGitHub();
        github.User();
        github.On(Page(1), () => Json(Threads(), poll: header));

        var snapshot = await new NotificationFeed(github.NotificationsClient()).LoadAsync(Credential(), TestContext.CancellationToken);

        Assert.AreEqual(TimeSpan.FromSeconds(seconds), snapshot.PollInterval);
    }

    [TestMethod]
    public void PollPolicyBacksOffAndSuspendsOnlyForSignInOrPermission()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        GitHubNotificationsException Failure(NotificationFailureKind kind, DateTimeOffset? notBefore = null) => new(kind, "", notBefore);

        Assert.AreEqual(now.AddSeconds(60), NotificationPollPolicy.AfterSuccess(now, TimeSpan.FromSeconds(10)));
        Assert.AreEqual(now.AddSeconds(300), NotificationPollPolicy.AfterSuccess(now, TimeSpan.FromSeconds(300)));
        CollectionAssert.AreEqual(new DateTimeOffset?[] { now.AddMinutes(1), now.AddMinutes(2), now.AddMinutes(4), now.AddMinutes(15) },
            new[] { 1, 2, 3, 20 }.Select(failures => NotificationPollPolicy.AfterFailure(now, Failure(NotificationFailureKind.Network), failures)).ToArray());
        Assert.AreEqual(now.AddHours(3), NotificationPollPolicy.AfterFailure(now, Failure(NotificationFailureKind.RateLimited, now.AddHours(3)), 1));
        Assert.IsNull(NotificationPollPolicy.AfterFailure(now, Failure(NotificationFailureKind.Auth), 1));
        Assert.IsNull(NotificationPollPolicy.AfterFailure(now, Failure(NotificationFailureKind.Permission), 1));
    }

    [TestMethod]
    public void PollPolicyAfterFailureWaitsAtLeastGitHubsInterval()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        GitHubNotificationsException Failure(NotificationFailureKind kind, TimeSpan interval, DateTimeOffset? notBefore = null) =>
            new(kind, "", notBefore) { PollInterval = interval };
        var fiveMinutes = TimeSpan.FromMinutes(5);

        CollectionAssert.AreEqual(new DateTimeOffset?[] { now.AddMinutes(5), now.AddMinutes(5), now.AddMinutes(8) },
            new[] { 1, 2, 4 }.Select(failures => NotificationPollPolicy.AfterFailure(now, Failure(NotificationFailureKind.Network, fiveMinutes), failures)).ToArray());
        Assert.AreEqual(now.AddMinutes(20),
            NotificationPollPolicy.AfterFailure(now, Failure(NotificationFailureKind.Network, TimeSpan.FromMinutes(20)), 20),
            "The backoff limit doesn't shorten GitHub's interval.");
        Assert.AreEqual(now.AddMinutes(5),
            NotificationPollPolicy.AfterFailure(now, Failure(NotificationFailureKind.RateLimited, fiveMinutes, now.AddMinutes(2)), 1));
        Assert.AreEqual(now.AddHours(1),
            NotificationPollPolicy.AfterFailure(now, Failure(NotificationFailureKind.RateLimited, fiveMinutes, now.AddHours(1)), 1));
        Assert.IsNull(NotificationPollPolicy.AfterFailure(now, Failure(NotificationFailureKind.Auth, fiveMinutes), 1));
        Assert.IsNull(NotificationPollPolicy.AfterFailure(now, Failure(NotificationFailureKind.Permission, fiveMinutes), 1));
    }

    [TestMethod]
    [DataRow("PullRequest", "https://api.github.com/repos/octo/repo/pulls/5", WorkspaceItemKind.PullRequest, 5, "https://github.com/octo/repo/pull/5")]
    [DataRow("Issue", "https://api.github.com/repos/octo/repo/issues/6", WorkspaceItemKind.Issue, 6, "https://github.com/octo/repo/issues/6")]
    public void PullRequestsAndIssuesTargetExactlyTheirItem(string type, string url, WorkspaceItemKind kind, int number, string web)
    {
        var target = ((NotificationTarget.Item)NotificationTargets.Map(type, url, "Title", 7, "octo/repo")).Target;

        Assert.AreEqual((kind, number, new Uri(web)), (target.Kind, target.Number, target.WebUrl));
    }

    [TestMethod]
    public async Task ProductionHandlerDoesNotFollowARedirect()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var redirect = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        var stolen = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        redirect.Start();
        stolen.Start();
        try
        {
            var stolenPort = ((IPEndPoint)stolen.LocalEndpoint).Port;
            var serving = Task.Run(async () =>
            {
                using var connection = await redirect.AcceptTcpClientAsync(timeout.Token);
                var stream = connection.GetStream();
                var received = "";
                var buffer = new byte[4096];
                while (!received.Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    var read = await stream.ReadAsync(buffer, timeout.Token);
                    if (read == 0)
                        break;
                    received += System.Text.Encoding.ASCII.GetString(buffer, 0, read);
                }
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{stolenPort}/stolen\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"),
                    timeout.Token);
            }, timeout.Token);

            using var http = new HttpClient(GitHubNotificationsClient.CreateHandler());
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{((IPEndPoint)redirect.LocalEndpoint).Port}/user");
            request.Headers.Authorization = new("Bearer", Token);
            using var response = await http.SendAsync(request, timeout.Token);
            await serving;

            Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
            await Task.Delay(200, timeout.Token);
            Assert.IsFalse(stolen.Pending());
        }
        finally
        {
            redirect.Stop();
            stolen.Stop();
        }
    }

    [TestMethod]
    [DataRow("PullRequest", "https://api.github.com/repos/octo/repo/pulls/5", "Item")]
    [DataRow("Issue", "https://api.github.com/repos/OCTO/Repo/issues/6", "Item")]
    [DataRow("Commit", "https://api.github.com/repos/octo/repo/commits/0123456789abcdef0123456789abcdef01234567", "Commit")]
    [DataRow("PullRequest", "https://api.github.com/repos/octo/repo/issues/5", "None")]
    [DataRow("PullRequest", "https://API.github.com/repos/octo/repo/pulls/5", "None")]
    [DataRow("PullRequest", "https://api.github.com.evil.example/repos/octo/repo/pulls/5", "None")]
    [DataRow("PullRequest", "https://user@api.github.com/repos/octo/repo/pulls/5", "None")]
    [DataRow("PullRequest", "https://api.github.com:443/repos/octo/repo/pulls/5", "None")]
    [DataRow("PullRequest", "http://api.github.com/repos/octo/repo/pulls/5", "None")]
    [DataRow("PullRequest", "https://api.github.com/repos/octo/repo/pulls/5/", "None")]
    [DataRow("PullRequest", "https://api.github.com/repos/octo/repo/pulls/5\n", "None")]
    [DataRow("PullRequest", "https://api.github.com/repos/octo/repo/pulls/05", "None")]
    [DataRow("PullRequest", "https://api.github.com/repos/octo/repo/pulls/0", "None")]
    [DataRow("PullRequest", "https://api.github.com/repos/octo/repo/pulls/99999999999", "None")]
    [DataRow("PullRequest", "https://api.github.com/repos/octo/other/pulls/5", "None")]
    [DataRow("PullRequest", "https://api.github.com/repos/octo/repo/%2e%2e/pulls/5", "None")]
    [DataRow("PullRequest", "https://api.github.com/repos/octo/%2e%2e/pulls/5", "None")]
    [DataRow("PullRequest", "https://api.github.com/repos/octo/repo/pulls/5?x=1", "None")]
    [DataRow("Commit", "https://api.github.com/repos/octo/repo/commits/0123456", "None")]
    [DataRow("Commit", "https://api.github.com/repos/octo/repo/commits/0123456789ABCDEF0123456789abcdef01234567", "None")]
    [DataRow("Release", "https://api.github.com/repos/octo/repo/releases/1", "None")]
    [DataRow("Discussion", null, "None")]
    [DataRow("CheckSuite", null, "None")]
    [DataRow("RepositoryVulnerabilityAlert", null, "None")]
    [DataRow("SomethingNew", "https://api.github.com/repos/octo/repo/pulls/5", "None")]
    [DataRow(null, null, "None")]
    public void OnlyExactSubjectsAreDirectTargets(string? type, string? url, string expected)
    {
        var target = NotificationTargets.Map(type, url, "Title", 7, "octo/repo");

        Assert.AreEqual(expected, target.GetType().Name);
        switch (target)
        {
            case NotificationTarget.Item { Target: var item }:
                Assert.AreEqual(("github.com", 7L, "octo/repo"), (item.Host, item.RepositoryId, item.RepositoryHint));
                break;
            case NotificationTarget.None none:
                Assert.AreEqual(new Uri("https://github.com/octo/repo"), none.RepositoryPage);
                Assert.IsFalse(string.IsNullOrEmpty(none.Message));
                break;
        }
    }

    [TestMethod]
    [DataRow("octo/repo", 0L)]
    [DataRow("octo/..", 7L)]
    [DataRow("octo/.", 7L)]
    [DataRow("octo/repo/extra", 7L)]
    [DataRow("octo/re po", 7L)]
    [DataRow("octo%2Frepo", 7L)]
    [DataRow("evil.example/repo", 7L)]
    [DataRow(null, 7L)]
    public void InvalidRepositoryNeverYieldsAnyLink(string? fullName, long repositoryId)
    {
        var target = NotificationTargets.Map("PullRequest", "https://api.github.com/repos/octo/repo/pulls/5", "Title", repositoryId, fullName);

        Assert.AreEqual(new NotificationTarget.None(NotificationTargets.NoSafeLink, null), target);
    }
}
