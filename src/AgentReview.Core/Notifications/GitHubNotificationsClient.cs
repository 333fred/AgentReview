using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentReview.Core.Notifications;

/// <param name="Threads">The page's threads, parsed from the same response as its validators.</param>
internal sealed record NotificationPage(string? ETag, DateTimeOffset? LastModified, ImmutableArray<NotificationThread> Threads,
    bool HasNext)
{
    public bool HasValidators => ETag is not null || LastModified is not null;
}

internal sealed record NotificationPageResult(NotificationPage Page, bool NotModified, TimeSpan PollInterval);

/// <summary>
/// GitHub.com's notification endpoints. Redirects aren't followed, so a credential is only ever sent to api.github.com.
/// Once GitHub asks to wait, nothing is sent for that credential generation or, once verified, that account before that time.
/// </summary>
public sealed partial class GitHubNotificationsClient(HttpClient http, TimeProvider time)
{
    internal const int PageSize = 50;
    internal static readonly TimeSpan MinimumWait = TimeSpan.FromSeconds(60);
    private const string Api = "https://api.github.com";

    private readonly Lock _lock = new();
    // Before an account is verified, a wait applies to the credential generation; after, to the account, whatever generation.
    private readonly Dictionary<long, DateTimeOffset> _generationNotBefore = [];
    private readonly Dictionary<long, DateTimeOffset> _accountNotBefore = [];
    // The account each credential generation was verified as, so only that account's limit holds the generation back.
    private readonly Dictionary<long, long> _verified = [];

    public GitHubNotificationsClient()
        : this(new HttpClient(CreateHandler()), TimeProvider.System)
    {
    }

    /// <summary>The production handler. Redirects aren't followed, so a credential never leaves the host it was sent to.</summary>
    internal static HttpMessageHandler CreateHandler() => new SocketsHttpHandler { AllowAutoRedirect = false };

    internal TimeProvider Time => time;

    internal static string PageUrl(int page) =>
        $"{Api}/notifications?per_page={PageSize}&page={page.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The account the credential belongs to, verified with that same credential.</summary>
    public async Task<GitHubAccount> GetAccountAsync(GitHubCredential credential, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, $"{Api}/user", credential, null, null,
            status => status == HttpStatusCode.OK, cancellationToken).ConfigureAwait(false);
        var user = await ReadAsync(response, NotificationJsonContext.Default.GitHubUserJson, cancellationToken)
            .ConfigureAwait(false);
        if (user is not { Id: > 0, Login: { Length: > 0 } login })
            throw Unexpected();
        lock (_lock)
            _verified[credential.Generation] = user.Id;
        return new(user.Id, login);
    }

    /// <summary>Checks which account the credential signs in as, unless that's already known.</summary>
    internal async Task VerifyAsync(GitHubCredential credential, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_verified.ContainsKey(credential.Generation))
                return;
        }
        await GetAccountAsync(credential, cancellationToken).ConfigureAwait(false);
    }
    internal async Task<NotificationPageResult> GetPageAsync(GitHubCredential credential, GitHubAccount account, int page, NotificationPage? cached,
        CancellationToken cancellationToken)
    {
        var validators = cached is { HasValidators: true } ? cached : null;
        using var response = await SendAsync(HttpMethod.Get, PageUrl(page), credential, account, validators,
            status => status is HttpStatusCode.OK or HttpStatusCode.NotModified, cancellationToken).ConfigureAwait(false);
        var poll = response.Headers.TryGetValues("X-Poll-Interval", out var values)
            && int.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            && seconds > 0 ? TimeSpan.FromSeconds(Math.Max(seconds, MinimumWait.TotalSeconds)) : MinimumWait;
        try
        {
            var hasNext = HasNext(response, page);
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                // A 304 without validators sent, or naming a different next page than the cached one, contradicts it.
                return validators is null || hasNext is { } next && next != validators.HasNext
                    ? throw Inconsistent()
                    : new(validators, true, poll);
            }

            var json = await ReadAsync(response, NotificationJsonContext.Default.NotificationJsonArray, cancellationToken)
                .ConfigureAwait(false) ?? throw Unexpected();
            var threads = ImmutableArray.CreateBuilder<NotificationThread>(json.Length);
            foreach (var thread in json)
            {
                if (thread is not { Id: { } id, Subject: { } subject, Repository: { Owner.Type: { } ownerType } repository }
                    || !ThreadIdPattern().IsMatch(id))
                    throw Unexpected();
                threads.Add(new(id, repository.Id, repository.FullName ?? "", subject.Type ?? "", subject.Title ?? "",
                    thread.Reason, thread.UpdatedAt,
                    NotificationTargets.Map(subject.Type, subject.Url, subject.Title, repository.Id, repository.FullName),
                    ownerType == "Organization"));
            }
            return new(new(response.Headers.ETag?.ToString(), response.Content.Headers.LastModified, threads.MoveToImmutable(),
                hasNext ?? false), false, poll);
        }
        catch (GitHubNotificationsException error) when (error.Kind == NotificationFailureKind.Inconsistent)
        {
            // GitHub answered, so the wait it asked for still applies to the retry.
            error.PollInterval = poll;
            throw;
        }
    }
    /// <summary>Marks exactly the given thread read. 304 means it already was.</summary>
    public async Task MarkReadAsync(GitHubCredential credential, GitHubAccount account, string threadId, CancellationToken cancellationToken)
    {
        if (!ThreadIdPattern().IsMatch(threadId))
            throw new ArgumentException("A notification thread ID is digits only.", nameof(threadId));
        using var response = await SendAsync(HttpMethod.Patch, $"{Api}/notifications/threads/{threadId}", credential, account, null,
            status => status is HttpStatusCode.ResetContent or HttpStatusCode.NotModified, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, GitHubCredential credential,
        GitHubAccount? account, NotificationPage? validators, Func<HttpStatusCode, bool> succeeded, CancellationToken cancellationToken)
    {
        // The account a wait applies to: the one the request acts for, else the one the generation was verified as.
        long? gated;
        lock (_lock)
        {
            gated = account?.Id ?? (_verified.TryGetValue(credential.Generation, out var known) ? known : null);
            var notBefore = _generationNotBefore.GetValueOrDefault(credential.Generation);
            if (gated is { } gatedId && _accountNotBefore.GetValueOrDefault(gatedId) is var accountNotBefore
                && accountNotBefore > notBefore)
            {
                notBefore = accountNotBefore;
                if (_verified.GetValueOrDefault(credential.Generation) == gatedId)
                    _generationNotBefore[credential.Generation] = notBefore;
            }
            if (time.GetUtcNow() < notBefore)
                throw RateLimited(notBefore);
            // A credential not verified as the account could act for another one, so nothing is sent with it.
            if (account is not null && (!_verified.TryGetValue(credential.Generation, out var verified) || verified != account.Id))
                throw new GitHubNotificationsException(NotificationFailureKind.Auth,
                    "The GitHub sign-in isn't confirmed for this account. Reload notifications.");
        }

        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("AgentReview", null));
        if (validators?.ETag is { } etag)
            request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        if (validators?.LastModified is { } modified)
            request.Headers.IfModifiedSince = modified;

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new GitHubNotificationsException(NotificationFailureKind.Network, "Couldn't reach GitHub.") { Unanswered = true };
        }

        if (succeeded(response.StatusCode))
            return response;
        using (response)
        {
            var failure = await ClassifyAsync(response, gated is null ? _generationNotBefore : _accountNotBefore,
                gated ?? credential.Generation, cancellationToken).ConfigureAwait(false);
            if (gated is { } gatedId && failure.NotBefore is { } limited)
            {
                lock (_lock)
                {
                    if (_verified.GetValueOrDefault(credential.Generation) == gatedId
                        && limited > _generationNotBefore.GetValueOrDefault(credential.Generation))
                        _generationNotBefore[credential.Generation] = limited;
                }
            }
            throw failure;
        }
    }

    private async Task<GitHubNotificationsException> ClassifyAsync(HttpResponseMessage response,
        Dictionary<long, DateTimeOffset> gates, long key, CancellationToken cancellationToken)
    {
        var status = response.StatusCode;
        if (status == HttpStatusCode.Unauthorized)
            return new(NotificationFailureKind.Auth, "GitHub rejected the sign-in for github.com.");
        if (status == HttpStatusCode.NotModified)
            return Inconsistent();
        if (status is not (HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests))
            return new(NotificationFailureKind.Network, $"GitHub returned HTTP {(int)status}.");

        var headers = response.Headers;
        var serverNow = headers.Date ?? time.GetUtcNow();
        var exhausted = headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.FirstOrDefault() == "0";
        TimeSpan? declared = headers.RetryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - serverNow,
            _ => exhausted && headers.TryGetValues("X-RateLimit-Reset", out var reset)
                && long.TryParse(reset.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(Math.Min(seconds, DateTimeOffset.MaxValue.ToUnixTimeSeconds())) - serverNow
                : null,
        };
        // Headers decide; the message is only a tie-break for a secondary limit without them.
        if (status == HttpStatusCode.Forbidden && declared is null && !exhausted)
        {
            string body;
            try
            {
                // The declared charset is the server's to choose, so it's ignored rather than trusted to be valid.
                body = System.Text.Encoding.UTF8.GetString(
                    await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
            }
            catch (Exception error) when (error is HttpRequestException or IOException && !cancellationToken.IsCancellationRequested)
            {
                body = "";
            }
            if (!body.Contains("secondary rate limit", StringComparison.OrdinalIgnoreCase))
                return new(NotificationFailureKind.Permission,
                    "GitHub didn't allow reading notifications. The sign-in needs the notifications or repo scope.");
        }

        var wait = declared > MinimumWait ? declared.Value : MinimumWait;
        var now = time.GetUtcNow();
        var notBefore = wait < DateTimeOffset.MaxValue - now ? now + wait : DateTimeOffset.MaxValue;
        lock (_lock)
        {
            if (notBefore > gates.GetValueOrDefault(key))
                gates[key] = notBefore;
        }
        return RateLimited(notBefore);
    }

    /// <summary>Whether the response names a next page: null without a Link header.</summary>
    private static bool? HasNext(HttpResponseMessage response, int page)
    {
        if (!response.Headers.TryGetValues("Link", out var links))
            return null;
        // Anything that can't be parsed might hide a next page, so it fails rather than ending the chain early.
        var next = (ParseLinks(string.Join(',', links)) ?? throw Inconsistent())
            .Where(link => link.Relations.Any(relation => relation.Equals("next", StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        return next switch
        {
            [] => false,
            [var link] when IsNextPage(link.Target, page + 1) => true,
            _ => throw Inconsistent(),
        };
    }

    /// <summary>Each target of an RFC 8288 Link header with its relations, or null when the header is malformed.</summary>
    internal static List<(string Target, string[] Relations)>? ParseLinks(string header)
    {
        var links = new List<(string, string[])>();
        var i = 0;
        void SkipSpace()
        {
            while (i < header.Length && header[i] is ' ' or '\t')
                i++;
        }
        string? Token()
        {
            var start = i;
            while (i < header.Length && header[i] is > ' ' and < '\x7f' && !"()<>@,;:\\\"/[]?={}".Contains(header[i]))
                i++;
            return i > start ? header[start..i] : null;
        }

        while (true)
        {
            SkipSpace();
            if (i == header.Length)
                return links;
            if (header[i] == ',')
            {
                i++;
                continue;
            }
            var close = header[i] == '<' ? header.IndexOf('>', i) : -1;
            if (close < 0)
                return null;
            var target = header[(i + 1)..close];
            i = close + 1;
            string[]? relations = null;
            while (true)
            {
                SkipSpace();
                if (i == header.Length || header[i] == ',')
                    break;
                if (header[i] != ';')
                    return null;
                i++;
                SkipSpace();
                if (Token() is not { } name)
                    return null;
                SkipSpace();
                string? value = null;
                if (i < header.Length && header[i] == '=')
                {
                    i++;
                    SkipSpace();
                    if (i < header.Length && header[i] == '"')
                    {
                        var quoted = new System.Text.StringBuilder();
                        for (i++; ; )
                        {
                            if (i == header.Length)
                                return null;
                            var character = header[i++];
                            if (character == '"')
                                break;
                            if (character == '\\')
                            {
                                if (i == header.Length)
                                    return null;
                                character = header[i++];
                            }
                            quoted.Append(character);
                        }
                        value = quoted.ToString();
                    }
                    else if ((value = Token()) is null)
                        return null;
                }
                if (name.Equals("rel", StringComparison.OrdinalIgnoreCase))
                {
                    // A second rel is ignored by the RFC, but it's ambiguous enough to treat as malformed.
                    if (relations is not null || value is null)
                        return null;
                    relations = value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                }
            }
            links.Add((target, relations ?? []));
        }
    }

    private static bool IsNextPage(string link, int page)
    {
        const string prefix = Api + "/notifications?";
        if (!link.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        var query = link[prefix.Length..].Split('&');
        return query.Length == 2 && query.Order(StringComparer.Ordinal).SequenceEqual(
            [$"page={page.ToString(CultureInfo.InvariantCulture)}", $"per_page={PageSize}"], StringComparer.Ordinal);
    }

    private static async Task<T?> ReadAsync<T>(HttpResponseMessage response,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return await JsonSerializer.DeserializeAsync(stream, type, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw Unexpected();
        }
    }

    private static GitHubNotificationsException RateLimited(DateTimeOffset notBefore) =>
        new(NotificationFailureKind.RateLimited, "GitHub asked to wait before more requests.", notBefore);

    internal static GitHubNotificationsException Inconsistent() =>
        new(NotificationFailureKind.Inconsistent, "GitHub's notification pages changed while loading.");

    private static GitHubNotificationsException Unexpected() =>
        new(NotificationFailureKind.Inconsistent, "GitHub returned an unexpected notifications response.");

    [GeneratedRegex(@"^[0-9]{1,20}\z")]
    private static partial Regex ThreadIdPattern();
}
