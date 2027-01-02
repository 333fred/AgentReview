using System.Collections.Concurrent;
using System.Net;
using System.Text;
using AgentReview.Core.Notifications;

namespace AgentReview.Core.Tests.Notifications;

internal sealed class ManualTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed record SentRequest(HttpMethod Method, string Url, string? Authorization, string? IfNoneMatch,
    DateTimeOffset? IfModifiedSince, string? Accept, string? ApiVersion, string? UserAgent, string? Body);

/// <summary>A fake api.github.com. Each URL answers from its own queue; anything unexpected fails the request.</summary>
internal sealed class FakeGitHub : HttpMessageHandler
{
    public const string Token = "canary-token-123";
    public static readonly GitHubAccount Octo = new(1, "octo");
    private readonly ConcurrentDictionary<string, ConcurrentQueue<Func<HttpRequestMessage, Task<HttpResponseMessage>>>> _routes = new();
    public ConcurrentQueue<SentRequest> Sent { get; } = new();
    public HttpClient Client { get; }
    public ManualTime Time { get; } = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    public FakeGitHub() => Client = new HttpClient(this);

    public static string Page(int page) => $"https://api.github.com/notifications?per_page=50&page={page}";
    public static GitHubCredential Credential(long generation = 1, string token = Token) => new(generation, token);

    public GitHubNotificationsClient NotificationsClient() => new(Client, Time);

    public void On(string url, Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) =>
        _routes.GetOrAdd(url, _ => new()).Enqueue(respond);

    public void On(string url, Func<HttpResponseMessage> respond) => On(url, _ => Task.FromResult(respond()));

    public void User(long id = 1, string login = "octo") =>
        On("https://api.github.com/user", () => Json($$"""{"id":{{id}},"login":"{{login}}"}"""));

    public IEnumerable<SentRequest> To(string url) => Sent.Where(request => request.Url == url);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.OriginalString;
        Sent.Enqueue(new(request.Method, url, request.Headers.Authorization?.ToString(),
            request.Headers.TryGetValues("If-None-Match", out var etag) ? etag.Single() : null, request.Headers.IfModifiedSince,
            request.Headers.Accept.ToString(), request.Headers.TryGetValues("X-GitHub-Api-Version", out var version) ? version.Single() : null,
            request.Headers.UserAgent.ToString(), request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
        return _routes.TryGetValue(url, out var queue) && queue.TryDequeue(out var respond)
            ? await respond(request).WaitAsync(cancellationToken)
            : new HttpResponseMessage((HttpStatusCode)599) { Content = new StringContent($"Unexpected {request.Method} {url}") };
    }

    public static HttpResponseMessage Json(string json, string? etag = null, string? next = null, string? poll = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (etag is not null)
            response.Headers.ETag = new(etag);
        if (next is not null)
            response.Headers.TryAddWithoutValidation("Link", $"<{next}>; rel=\"next\", <https://api.github.com/notifications?per_page=50&page=99>; rel=\"last\"");
        if (poll is not null)
            response.Headers.TryAddWithoutValidation("X-Poll-Interval", poll);
        return response;
    }

    public static HttpResponseMessage NotModified() => new(HttpStatusCode.NotModified);

    public static HttpResponseMessage Status(HttpStatusCode status, string body = "", params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body) };
        foreach (var (name, value) in headers)
            response.Headers.TryAddWithoutValidation(name, value);
        return response;
    }

    public static string Threads(params string[] threads) => $"[{string.Join(',', threads)}]";

    public static string Thread(string id, string type = "PullRequest", string? url = "default", string fullName = "octo/repo",
        long repositoryId = 7, string updated = "2026-01-01T00:00:00Z", string title = "Title", string owner = """{"type":"User"}""",
        bool unread = true, string reason = "mention")
    {
        url = url == "default" ? $"https://api.github.com/repos/{fullName}/pulls/{id}" : url;
        var subjectUrl = url is null ? "null" : $"\"{url}\"";
        return $$$$"""{"id":"{{{{id}}}}","unread":{{{{(unread ? "true" : "false")}}}},"reason":"{{{{reason}}}}","updated_at":"{{{{updated}}}}","subject":{"title":"{{{{title}}}}","url":{{{{subjectUrl}}}},"type":"{{{{type}}}}"},"repository":{"id":{{{{repositoryId}}}},"full_name":"{{{{fullName}}}}","owner":{{{{owner}}}}}}""";
    }
}
