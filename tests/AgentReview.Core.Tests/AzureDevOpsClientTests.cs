using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AgentReview.Core.AzureDevOps;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Core.Tests;

[TestClass]
public sealed class AzureDevOpsClientTests
{
    private const string Sentinel = "SENTINEL-143-3f1c";
    private const string Url = "https://dev.azure.com/dnceng/internal/_apis/git/repositories?api-version=7.1";

    public TestContext TestContext { get; set; } = null!;

    internal sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>A JWT whose payload names an account, with <paramref name="secret"/> standing in for the signature.</summary>
    internal static string Jwt(string? tenant, string? objectId, string secret)
    {
        var claims = tenant is null && objectId is null ? "{}" : $$"""{"tid":"{{tenant}}","oid":"{{objectId}}"}""";
        return $"e30.{Convert.ToBase64String(Encoding.UTF8.GetBytes(claims)).TrimEnd('=').Replace('+', '-').Replace('/', '_')}.{secret}";
    }

    internal sealed class Tokens(Clock clock) : IAdoTokenSource
    {
        private readonly ConcurrentQueue<Func<AccessToken>> _next = new();
        public int Count => Volatile.Read(ref _count);
        private int _count;

        public Tokens Then(string account, TimeSpan lifetime, string? label = null) => Then(() =>
        {
            var token = Jwt("tenant", account, label ?? account + Sentinel);
            return new AccessToken(token, clock.Now + lifetime, AzureCliTokenSource.IdentityOf(token));
        });

        public Tokens Then(Func<AccessToken> next)
        {
            _next.Enqueue(next);
            return this;
        }

        public Task<AccessToken> AcquireAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            Assert.IsTrue(_next.TryDequeue(out var next), "No token was expected.");
            return Task.FromResult(next());
        }
    }

    internal sealed class Handler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(Uri Uri, string? Token)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
                Requests.Add((request.RequestUri!, request.Headers.Authorization?.Parameter?.Split('.')[^1]));
            return Task.FromResult(respond(request, Requests.Count));
        }
    }

    internal static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK, string? continuation = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (continuation is not null)
            response.Headers.TryAddWithoutValidation("x-ms-continuationtoken", continuation);
        return response;
    }

    private static (AdoClient Client, Tokens Tokens, Handler Handler, Clock Clock) Create(
        Func<HttpRequestMessage, int, HttpResponseMessage> respond)
    {
        var clock = new Clock();
        var tokens = new Tokens(clock);
        var handler = new Handler(respond);
        return (new AdoClient(new HttpClient(handler), new AdoTokenSession(tokens, clock)), tokens, handler, clock);
    }

    [TestMethod]
    [DataRow("POST", Url)]
    [DataRow("PUT", Url)]
    [DataRow("DELETE", Url)]
    [DataRow("HEAD", Url)]
    [DataRow("GET", "http://dev.azure.com/dnceng/internal/_apis/x")]
    [DataRow("GET", "https://dev.azure.com./dnceng/internal/_apis/x")]
    [DataRow("GET", "https://dev.azure.com.evil.com/dnceng/internal/_apis/x")]
    [DataRow("GET", "https://evil.com/dev.azure.com/dnceng/_apis/x")]
    [DataRow("GET", "https://xn--dv-azure-7ya.com/dnceng/_apis/x")]
    [DataRow("GET", "https://dév.azure.com/dnceng/_apis/x")]
    [DataRow("GET", "https://dev.azure.com:443/dnceng/internal/_apis/x")]
    [DataRow("GET", "https://dev.azure.com:8443/dnceng/internal/_apis/x")]
    [DataRow("GET", "https://user@dev.azure.com/dnceng/internal/_apis/x")]
    [DataRow("GET", "https://dev.azure.com/devdivx/_apis/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv.evil/_apis/x")]
    [DataRow("GET", "https://dev.azure.com/otherorg/_apis/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv%2F..%2Fother/_apis/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv/%2e%2e/other/_apis/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv\\..\\other/_apis/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv/../other/_apis/x")]
    [DataRow("GET", "https://dev.azure.com/./devdiv/_apis/x")]
    [DataRow("GET", "https://dev.azure.com/dnceng%5Cx/_apis/x")]
    [DataRow("GET", "https://dev.azure.com/%64evdiv/_apis/x")]
    [DataRow("GET", "https://dev.azure.com//devdiv/_apis/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv")]
    [DataRow("GET", "https://dev.azure.com/devdiv/")]
    [DataRow("GET", "https://dev.azure.com/devdiv/_apis/x#fragment")]
    [DataRow("GET", "https://dev.azure.com/devdiv/_apis/x?a=b c")]
    [DataRow("GET", "https://dev.azure.com/devdiv/Dev Div/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv/a%2Fb/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv/a%2fb/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv/%2E%2E/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv/a%25b/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv/a%2520b/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv/a%5Cb/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv/a%20%2Fb/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv/a%41b/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv/a%2/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv/%20/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv/%20%20/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv/..%20/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv/%20../x")]
    [DataRow("GET", "https://dev.azure.com/devdiv/.%20/x")]
    [DataRow("GET", "https://dev.azure.com/devdiv/Name%20/x")]
    [DataRow("GET", "https://dev.azure.com/dev%20div/x")]
    public async Task RequestsOutsideTheAllowedReadsGetNoToken(string method, string url)
    {
        var (client, tokens, handler, _) = Create((_, _) => Json("{}"));

        var failure = await Assert.ThrowsExactlyAsync<AdoFailureException>(() =>
            client.SendAsync(new HttpMethod(method), url, TestContext.CancellationToken));

        Assert.AreEqual(AdoFailure.InvalidResponse, failure.Failure);
        Assert.AreEqual(0, tokens.Count);
        Assert.IsEmpty(handler.Requests);
    }

    [TestMethod]
    [DataRow("POST", MaestroRequestGuard.Subscriptions)]
    [DataRow("HEAD", MaestroRequestGuard.DefaultChannels)]
    [DataRow("GET", "http://maestro.dot.net/api/subscriptions?api-version=2020-02-20")]
    [DataRow("GET", "https://MAESTRO.dot.net/api/subscriptions?api-version=2020-02-20")]
    [DataRow("GET", "https://maestro.dot.net:443/api/subscriptions?api-version=2020-02-20")]
    [DataRow("GET", "https://user@maestro.dot.net/api/subscriptions?api-version=2020-02-20")]
    [DataRow("GET", "https://maestro.dot.net/api/subscriptions?api-version=2020-02-20#f")]
    [DataRow("GET", "https://maestro.dot.net/api/./subscriptions?api-version=2020-02-20")]
    [DataRow("GET", "https://maestro.dot.net/api/%73ubscriptions?api-version=2020-02-20")]
    [DataRow("GET", "https://maestro.dot.net/api//subscriptions?api-version=2020-02-20")]
    [DataRow("GET", "https://maestro.dot.net/api\\subscriptions?api-version=2020-02-20")]
    [DataRow("GET", "https://maestro.dot.net/api/Subscriptions?api-version=2020-02-20")]
    [DataRow("GET", "https://maestro.dot.net/api/subscriptions?api-version=2020-02-20&")]
    [DataRow("GET", "https://maestro.dot.net/api/subscriptions?enabled=true&api-version=2020-02-20")]
    [DataRow("GET", "https://maestro.dot.net/api/subscriptions?api-version=2020-02-20&enabled=true")]
    [DataRow("GET", "https://maestro.dot.net/api/subscriptions/1?api-version=2020-02-20")]
    [DataRow("GET", "https://maestro.dot.net/api/subscriptions/1/trigger?api-version=2020-02-20")]
    [DataRow("GET", "https://maestro.dot.net/api/subscriptions")]
    [DataRow("GET", "https://maestro.dot.net.evil.com/api/subscriptions?api-version=2020-02-20")]
    [DataRow("GET", Url)]
    public async Task MaestroReadsOtherThanTheTwoListsGetNoToken(string method, string url)
    {
        var clock = new Clock();
        var tokens = new Tokens(clock);
        var handler = new Handler((_, _) => Json("[]"));
        var client = new AdoClient(new HttpClient(handler), new AdoTokenSession(tokens, clock), MaestroRequestGuard.Check);

        var failure = await Assert.ThrowsExactlyAsync<AdoFailureException>(() =>
            client.SendAsync(new HttpMethod(method), url, TestContext.CancellationToken));

        Assert.AreEqual(AdoFailure.InvalidResponse, failure.Failure);
        Assert.AreEqual(0, tokens.Count);
        Assert.IsEmpty(handler.Requests);
    }

    [TestMethod]
    public async Task MaestroAndAzureDevOpsClientsEachSendOnlyTheirOwnToken()
    {
        var clock = new Clock();
        var handler = new Handler((request, _) => Json(request.RequestUri!.Host == "maestro.dot.net" ? "[]" : """{"value":[]}"""));
        var http = new HttpClient(handler);
        var adoTokens = new Tokens(clock).Then("x", TimeSpan.FromHours(1), "ado");
        var maestroTokens = new Tokens(clock).Then("x", TimeSpan.FromHours(1), "maestro");
        var ado = new AdoClient(http, new AdoTokenSession(adoTokens, clock));
        var maestro = new AdoClient(http, new AdoTokenSession(maestroTokens, clock), MaestroRequestGuard.Check);

        await Assert.ThrowsExactlyAsync<AdoFailureException>(() =>
            ado.SendAsync(HttpMethod.Get, MaestroRequestGuard.Subscriptions, TestContext.CancellationToken));
        await Assert.ThrowsExactlyAsync<AdoFailureException>(() =>
            maestro.SendAsync(HttpMethod.Get, Url, TestContext.CancellationToken));
        var subscriptions = await maestro.SendAsync(HttpMethod.Get, MaestroRequestGuard.Subscriptions, TestContext.CancellationToken);
        var channels = await maestro.SendAsync(HttpMethod.Get, MaestroRequestGuard.DefaultChannels, TestContext.CancellationToken);
        await ado.SendAsync(HttpMethod.Get, Url, TestContext.CancellationToken);

        CollectionAssert.AreEqual(new[] { ("maestro.dot.net", "maestro"), ("maestro.dot.net", "maestro"), ("dev.azure.com", "ado") },
            handler.Requests.Select(request => (request.Uri.Host, request.Token)).ToArray());
        Assert.AreEqual(System.Text.Json.JsonValueKind.Array, subscriptions.Root);
        Assert.AreEqual(System.Text.Json.JsonValueKind.Array, channels.Root);
    }

    [TestMethod]
    [DataRow("https://dev.azure.com/devdiv/DevDiv/_apis/git/repositories?api-version=7.1")]
    [DataRow("https://dev.azure.com/dnceng/internal/_apis/build/builds")]
    [DataRow("HTTPS://DEV.AZURE.COM/DevDiv/_apis/projects")]
    [DataRow("https://dev.azure.com/devdiv/Dev%20Div/_apis/git/repositories")]
    [DataRow("https://dev.azure.com/dnceng/My%20Project%20Name/_apis/x")]
    public async Task ReadsFromTheAllowedOrganizationsCarryTheToken(string url)
    {
        var (client, tokens, handler, _) = Create((_, _) => Json("""{"value":[{"id":1}]}"""));
        tokens.Then("x", TimeSpan.FromHours(1), "first");

        var pages = await client.GetAllAsync(url, TestContext.CancellationToken);

        Assert.HasCount(1, pages.Items);
        Assert.IsNull(pages.Failure);
        Assert.AreEqual("first", handler.Requests.Single().Token);
        Assert.AreEqual(new Uri(url).AbsolutePath, handler.Requests.Single().Uri.AbsolutePath);
    }

    [TestMethod]
    [DataRow("a&api-version=1.0")]
    [DataRow("../../other/_apis")]
    [DataRow("a%2Fb")]
    [DataRow("https://evil.com/")]
    [DataRow("a b\tc=d?e#f")]
    public async Task ContinuationTokensStayOneEscapedValueOnTheSameAddress(string continuation)
    {
        var (client, tokens, handler, _) = Create((_, count) => Json($$"""{"value":[{"page":{{count}}}]}""",
            continuation: count == 1 ? continuation : null));
        tokens.Then("x", TimeSpan.FromHours(1));

        var pages = await client.GetAllAsync(Url, TestContext.CancellationToken);

        Assert.HasCount(2, pages.Items);
        var next = handler.Requests[1].Uri;
        Assert.AreEqual("dev.azure.com", next.Host);
        Assert.AreEqual(new Uri(Url).AbsolutePath, next.AbsolutePath);
        var added = next.Query[(new Uri(Url).Query.Length + 1)..];
        Assert.StartsWith("continuationToken=", added);
        Assert.DoesNotContain("&", added);
        Assert.AreEqual(continuation, Uri.UnescapeDataString(added["continuationToken=".Length..]));
    }

    [TestMethod]
    [DataRow("nextLink", false)]
    [DataRow("@odata.nextLink", false)]
    [DataRow("continuationToken", false)]
    [DataRow("Link", false)]
    [DataRow("Link: <a>; rel=\"prev next\"", false)]
    [DataRow("Link: <a>; rel = \"next\"", false)]
    [DataRow("Link: <a>;rel=NEXT", false)]
    [DataRow("Link: <a>; title=\"x\"; rel=\"next\"", false)]
    [DataRow("Link: <a>; rel=\"prev\", <b>; rel=next", false)]
    [DataRow("Link: <a>; title=\"x; y\"; rel=\"next\"", false)]
    [DataRow("empty header", false)]
    [DataRow("nextLink", true)]
    public async Task ANextPageOnlyALinkReachesIsNeverFollowedOrCalledComplete(string signal, bool onLaterPage)
    {
        HttpResponseMessage Signal()
        {
            var body = signal is "nextLink" or "@odata.nextLink" or "continuationToken"
                ? $$"""{"value":[{"id":1}],"{{signal}}":"https://evil.example/x"}"""
                : """{"value":[{"id":1}]}""";
            var response = Json(body);
            if (signal == "Link")
                response.Headers.TryAddWithoutValidation("Link", "<https://dev.azure.com/other/_apis/x>; rel=\"next\"");
            if (signal.StartsWith("Link: ", StringComparison.Ordinal))
                response.Headers.TryAddWithoutValidation("Link", signal["Link: ".Length..]);
            if (signal == "empty header")
                response.Headers.TryAddWithoutValidation("x-ms-continuationtoken", "");
            response.Headers.Location = new Uri("https://evil.example/moved");
            return response;
        }

        var (client, tokens, handler, _) = Create((_, count) =>
            onLaterPage && count == 1 ? Json("""{"value":[{"id":0}]}""", continuation: "next") : Signal());
        tokens.Then("x", TimeSpan.FromHours(1));

        var pages = await client.GetAllAsync(Url, TestContext.CancellationToken);

        Assert.HasCount(onLaterPage ? 2 : 1, handler.Requests);
        Assert.IsTrue(handler.Requests.All(request => request.Uri.Host == "dev.azure.com" && request.Uri.AbsolutePath.StartsWith("/dnceng/", StringComparison.Ordinal)));
        Assert.AreEqual(1, tokens.Count);
        Assert.AreEqual(AdoFailure.InvalidResponse, pages.Failure);
        Assert.AreEqual(AdoFailure.InvalidResponse, Assert.ThrowsExactly<AdoFailureException>(() => pages.EnsureComplete()).Failure);
    }

    [TestMethod]
    public async Task LinksAlongsideTheContinuationHeaderAreIgnored()
    {
        var (client, tokens, handler, _) = Create((_, count) => count == 1
            ? Json("""{"value":[{"id":1}],"nextLink":"https://evil.example/x"}""", continuation: "next")
            : Json("""{"value":[{"id":2}]}"""));
        tokens.Then("x", TimeSpan.FromHours(1));

        var pages = await client.GetAllAsync(Url, TestContext.CancellationToken);

        Assert.IsNull(pages.Failure);
        Assert.HasCount(2, pages.Items);
        Assert.AreEqual("dev.azure.com", handler.Requests[1].Uri.Host);
    }

    [TestMethod]
    [DataRow("<a>; rel=\"prev\"")]
    [DataRow("<https://dev.azure.com/x?rel=next>; rel=\"first nextish\"")]
    [DataRow("<a>; title=\"x; rel=next\"")]
    [DataRow("<a>; title=\"x\\\"; rel=next\"; rel=\"prev\"")]
    [DataRow("<https://dev.azure.com/x;rel=next;a=b>; rel=\"prev\"")]
    public async Task LinksWithoutANextRelationLeaveTheResultComplete(string link)
    {
        var (client, tokens, _, _) = Create((_, _) =>
        {
            var response = Json("""{"value":[{"id":1}]}""");
            response.Headers.TryAddWithoutValidation("Link", link);
            return response;
        });
        tokens.Then("x", TimeSpan.FromHours(1));

        var pages = await client.GetAllAsync(Url, TestContext.CancellationToken);

        Assert.IsNull(pages.Failure);
    }

    [TestMethod]
    [DataRow(true, "x", AdoFailure.Expired)]
    [DataRow(false, "x", AdoFailure.Expired)]
    [DataRow(true, "y", AdoFailure.AccountChanged)]
    public async Task ATokenThatHasAlreadyExpiredIsNeverSent(bool renewal, string account, AdoFailure expected)
    {
        var (client, tokens, handler, clock) = Create((_, _) => Json("{}"));
        if (renewal)
            tokens.Then("x", TimeSpan.FromMinutes(10));
        tokens.Then(account, TimeSpan.Zero);
        if (renewal)
        {
            await client.SendAsync(HttpMethod.Get, Url, TestContext.CancellationToken);
            clock.Now += TimeSpan.FromMinutes(6);
        }

        var failure = await Assert.ThrowsExactlyAsync<AdoFailureException>(() =>
            client.SendAsync(HttpMethod.Get, Url, TestContext.CancellationToken));

        Assert.AreEqual(expected, failure.Failure);
        Assert.IsTrue(failure.EndsLoad);
        Assert.HasCount(renewal ? 1 : 0, handler.Requests);
    }

    [TestMethod]
    [DataRow(200, "text/html", AdoFailure.NotSignedIn, 1, 1)]
    [DataRow(203, "text/html", AdoFailure.NotSignedIn, 1, 1)]
    [DataRow(203, "application/json", AdoFailure.NotSignedIn, 1, 1)]
    [DataRow(302, "text/html", AdoFailure.NotSignedIn, 1, 1)]
    [DataRow(200, "text/plain", AdoFailure.InvalidResponse, 1, 1)]
    [DataRow(401, "application/json", AdoFailure.Rejected, 2, 2)]
    [DataRow(403, "application/json", AdoFailure.PermissionDenied, 1, 1)]
    [DataRow(404, "application/json", AdoFailure.PermissionDenied, 1, 1)]
    [DataRow(429, "application/json", AdoFailure.NetworkFailure, 1, 1)]
    [DataRow(500, "application/json", AdoFailure.NetworkFailure, 1, 1)]
    [DataRow(400, "application/json", AdoFailure.InvalidResponse, 1, 1)]
    public async Task ResponsesAreClassifiedWithoutRetryingWhatCantSucceed(int status, string mediaType, AdoFailure expected,
        int requests, int acquisitions)
    {
        var (client, tokens, handler, _) = Create((_, _) =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent($"<html>{Sentinel}</html>", Encoding.UTF8, mediaType),
            };
            if (status == 302)
                response.Headers.Location = new Uri("https://dev.azure.com/dnceng/other/_apis/x");
            return response;
        });
        tokens.Then("x", TimeSpan.FromHours(1)).Then("x", TimeSpan.FromHours(1));

        var failure = await Assert.ThrowsExactlyAsync<AdoFailureException>(() =>
            client.GetAllAsync(Url, TestContext.CancellationToken));

        Assert.AreEqual(expected, failure.Failure);
        Assert.HasCount(requests, handler.Requests);
        Assert.AreEqual(acquisitions, tokens.Count);
        Assert.DoesNotContain(Sentinel, failure.ToString());
    }

    [TestMethod]
    public async Task ARejectedTokenIsReplacedOnceAndTheRetryUsesTheNewOne()
    {
        var (client, tokens, handler, _) = Create((_, count) => count == 1
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : Json("""{"value":[{"id":1}]}"""));
        tokens.Then("x", TimeSpan.FromHours(1), "first").Then("x", TimeSpan.FromHours(1), "second");

        var pages = await client.GetAllAsync(Url, TestContext.CancellationToken);

        Assert.HasCount(1, pages.Items);
        CollectionAssert.AreEqual(new[] { "first", "second" }, handler.Requests.Select(request => request.Token).ToArray());
    }

    [TestMethod]
    [DataRow("network")]
    [DataRow("timeout")]
    [DataRow("other")]
    public async Task TransportFailuresAreNetworkFailuresWithoutTheirDetails(string kind)
    {
        var (client, tokens, _, _) = Create((_, _) => throw (kind switch
        {
            "network" => new HttpRequestException(Sentinel),
            "timeout" => new TaskCanceledException(Sentinel),
            _ => new InvalidOperationException(Sentinel, new Exception(Sentinel)),
        }));
        tokens.Then("x", TimeSpan.FromHours(1));

        var failure = await Assert.ThrowsExactlyAsync<AdoFailureException>(() =>
            client.GetAllAsync(Url, TestContext.CancellationToken));

        Assert.AreEqual(AdoFailure.NetworkFailure, failure.Failure);
        Assert.IsNull(failure.InnerException);
        Assert.DoesNotContain(Sentinel, failure.ToString());
    }

    [TestMethod]
    public async Task TheCallersCancellationIsNotAFailure()
    {
        using var cancel = new CancellationTokenSource();
        var (client, tokens, _, _) = Create((_, _) =>
        {
            cancel.Cancel();
            throw new TaskCanceledException();
        });
        tokens.Then("x", TimeSpan.FromHours(1));

        await Assert.ThrowsAsync<OperationCanceledException>(() => client.GetAllAsync(Url, cancel.Token));
    }

    [TestMethod]
    public async Task ALaterPageFailingKeepsTheEarlierPagesAsPartial()
    {
        var (client, tokens, _, _) = Create((_, count) => count == 1
            ? Json("""{"value":[{"id":1},{"id":2}]}""", continuation: "next")
            : new HttpResponseMessage(HttpStatusCode.InternalServerError));
        tokens.Then("x", TimeSpan.FromHours(1));

        var pages = await client.GetAllAsync(Url, TestContext.CancellationToken);

        Assert.HasCount(2, pages.Items);
        Assert.AreEqual(AdoFailure.NetworkFailure, pages.Failure);
        Assert.AreEqual(AdoFailure.Partial, Assert.ThrowsExactly<AdoFailureException>(() => pages.EnsureComplete()).Failure);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PagingStopsAtTheLimitAsPartialUnlessTheLastTokenIsUnusable(bool oversizedLast)
    {
        var (client, tokens, handler, _) = Create((_, count) => Json("""{"value":[{"id":1}]}""",
            continuation: oversizedLast && count == AdoClient.MaximumPages ? new string('t', 4097) : $"page{count}"));
        tokens.Then("x", TimeSpan.FromHours(1));

        var pages = await client.GetAllAsync(Url, TestContext.CancellationToken);

        Assert.HasCount(AdoClient.MaximumPages, handler.Requests);
        Assert.AreEqual(oversizedLast ? AdoFailure.InvalidResponse : AdoFailure.Partial, pages.Failure);
    }

    [TestMethod]
    public async Task TokensAreReusedUntilCloseToExpiryAndReplacedThen()
    {
        var (client, tokens, handler, clock) = Create((_, _) => Json("{}"));
        tokens.Then("x", TimeSpan.FromMinutes(10), "first").Then("x", TimeSpan.FromHours(1), "second");

        await client.SendAsync(HttpMethod.Get, Url, TestContext.CancellationToken);
        clock.Now += TimeSpan.FromMinutes(4);
        await client.SendAsync(HttpMethod.Get, Url, TestContext.CancellationToken);
        Assert.AreEqual(1, tokens.Count, "A token with six minutes left is still used.");
        clock.Now += TimeSpan.FromMinutes(1);
        await client.SendAsync(HttpMethod.Get, Url, TestContext.CancellationToken);

        Assert.AreEqual(2, tokens.Count);
        CollectionAssert.AreEqual(new[] { "first", "first", "second" }, handler.Requests.Select(request => request.Token).ToArray());
    }

    [TestMethod]
    public async Task AShortLivedTokenIsFetchedOncePerRequestWithoutLooping()
    {
        var (client, tokens, handler, _) = Create((_, _) => Json("{}"));
        for (var i = 0; i < 3; i++)
            tokens.Then("x", TimeSpan.FromMinutes(1));

        for (var i = 0; i < 3; i++)
            await client.SendAsync(HttpMethod.Get, Url, TestContext.CancellationToken);

        Assert.AreEqual(3, tokens.Count);
        Assert.HasCount(3, handler.Requests);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DroppingARejectedTokenKeepsANewerOne(bool renewedFirst)
    {
        var clock = new Clock();
        var tokens = new Tokens(clock).Then("x", TimeSpan.FromMinutes(10), "old").Then("x", TimeSpan.FromHours(1), "new");
        var session = new AdoTokenSession(tokens, clock);
        var old = await session.GetAsync(TestContext.CancellationToken);
        clock.Now += TimeSpan.FromMinutes(6);

        AccessToken renewed;
        if (renewedFirst)
        {
            renewed = await session.GetAsync(TestContext.CancellationToken);
            session.Invalidate(old);
        }
        else
        {
            session.Invalidate(old);
            renewed = await session.GetAsync(TestContext.CancellationToken);
            session.Invalidate(old);
        }

        Assert.AreSame(renewed, await session.GetAsync(TestContext.CancellationToken));
        Assert.AreEqual(2, tokens.Count);
    }

    [TestMethod]
    [DataRow("same", null)]
    [DataRow("other", AdoFailure.AccountChanged)]
    [DataRow(null, AdoFailure.InvalidResponse)]
    public async Task ARenewalForAnotherOrUnknownAccountEndsTheLoad(string? renewedAccount, AdoFailure? expected)
    {
        Clock? clockRef = null;
        var (client, tokens, handler, clock) = Create((_, count) =>
        {
            if (count == 1)
                clockRef!.Now += TimeSpan.FromMinutes(56);
            return Json($$"""{"value":[{"page":{{count}}}]}""", continuation: count == 1 ? "next" : null);
        });
        clockRef = clock;
        tokens.Then("same", TimeSpan.FromHours(1), "first");
        if (renewedAccount is null)
            tokens.Then(() => new AccessToken(Jwt(null, null, "renewed"), clock.Now + TimeSpan.FromHours(1), null));
        else
            tokens.Then(renewedAccount, TimeSpan.FromHours(1), "renewed");

        if (expected is { } failure)
        {
            var error = await Assert.ThrowsExactlyAsync<AdoFailureException>(() => client.GetAllAsync(Url, TestContext.CancellationToken));
            Assert.AreEqual(failure, error.Failure);
            Assert.IsTrue(error.EndsLoad);
            Assert.DoesNotContain("renewed", handler.Requests.Select(request => request.Token).ToArray());
        }
        else
        {
            var pages = await client.GetAllAsync(Url, TestContext.CancellationToken);
            Assert.HasCount(2, pages.Items);
            Assert.AreEqual("renewed", handler.Requests[1].Token);
        }
    }

    [TestMethod]
    public async Task ATokenSourceFailureCarriesNothingFromIt()
    {
        var clock = new Clock();
        var session = new AdoTokenSession(new Tokens(clock).Then(() =>
            throw new InvalidOperationException(Sentinel, new Exception(Sentinel)) { Data = { ["token"] = Sentinel } }), clock);

        var failure = await Assert.ThrowsExactlyAsync<AdoFailureException>(() => session.GetAsync(TestContext.CancellationToken));

        Assert.AreEqual(AdoFailure.CliFailed, failure.Failure);
        Assert.IsNull(failure.InnerException);
        Assert.IsEmpty(failure.Data);
        Assert.DoesNotContain(Sentinel, failure.ToString());
    }

    [TestMethod]
    public async Task TheProductionHandlerDoesntFollowRedirectsKeepCookiesOrSendCredentials()
    {
        using var server = new LoopbackServer();
        using var http = new HttpClient(AdoClient.CreateHandler());
        var root = $"http://127.0.0.1:{server.Port}";
        server.Respond("/first", $"HTTP/1.1 302 Found\r\nLocation: {root}/second\r\nSet-Cookie: session={Sentinel}; Path=/\r\nContent-Length: 0\r\n");
        server.Respond("/challenge", "HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: Negotiate\r\nWWW-Authenticate: NTLM\r\nWWW-Authenticate: Basic realm=\"x\"\r\nContent-Length: 0\r\n");
        server.Respond("/third", "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n");

        using var redirect = await http.GetAsync($"{root}/first", TestContext.CancellationToken);
        using var challenge = await http.GetAsync($"{root}/challenge", TestContext.CancellationToken);
        using var third = await http.GetAsync($"{root}/third", TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.Found, redirect.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, challenge.StatusCode);
        CollectionAssert.AreEqual(new[] { "/first", "/challenge", "/third" }, server.Requests.Select(request => request.Path).ToArray());
        Assert.IsFalse(server.Requests.Any(request => request.Headers.Contains("Cookie:", StringComparison.OrdinalIgnoreCase)
            || request.Headers.Contains("Authorization:", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>A minimal HTTP/1.1 server on the loopback interface, answering each path with a fixed response.</summary>
    private sealed class LoopbackServer : IDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentDictionary<string, string> _responses = new();
        private readonly CancellationTokenSource _stop = new();

        public LoopbackServer()
        {
            _listener.Start();
            _ = Task.Run(AcceptAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public ConcurrentQueue<(string Path, string Headers)> Requests { get; } = new();

        public void Respond(string path, string head) => _responses[path] = head + "Connection: close\r\n\r\n";

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                System.Net.Sockets.TcpClient connection;
                try
                {
                    connection = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception)
                {
                    return;
                }

                using (connection)
                {
                    var stream = connection.GetStream();
                    var received = new StringBuilder();
                    var buffer = new byte[4096];
                    while (!received.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await stream.ReadAsync(buffer, _stop.Token);
                        if (read == 0)
                            break;
                        received.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }

                    var text = received.ToString();
                    var path = text.Split(' ')[1];
                    Requests.Enqueue((path, text));
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(_responses[path]), _stop.Token);
                }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }
}
