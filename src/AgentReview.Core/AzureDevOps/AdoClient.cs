using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace AgentReview.Core.AzureDevOps;

/// <summary>Allows only reads from the Azure DevOps organizations the app works with.</summary>
internal static class AdoRequestGuard
{
    private const string Prefix = "https://dev.azure.com/";

    /// <summary>
    /// Returns the request's address if it's allowed, checking the text as given rather than trusting
    /// <see cref="Uri"/>'s normalization of escapes, dot segments and backslashes.
    /// </summary>
    public static Uri? Check(HttpMethod method, string url)
    {
        if (method != HttpMethod.Get || !url.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            return null;
        var rest = url[Prefix.Length..];
        if (rest.Contains('#'))
            return null;
        var queryStart = rest.IndexOf('?');
        var path = queryStart < 0 ? rest : rest[..queryStart];
        var query = queryStart < 0 ? "" : rest[(queryStart + 1)..];
        var segments = path.Split('/');
        if (segments.Length < 2 || segments[0].ToLowerInvariant() is not ("devdiv" or "dnceng"))
            return null;
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment is "." or ".."
                || !segment.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~'))
                return null;
        }

        if (query.Any(c => c is <= ' ' or > '~' or '\\'))
            return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.Host != "dev.azure.com"
            || uri.IdnHost != uri.Host
            || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0
            || uri.Fragment.Length != 0
            || uri.AbsolutePath != "/" + path)
            return null;
        return uri;
    }
}

/// <summary>
/// The tokens for one load. Nothing is kept between loads, and the load stays with the account its first token was for.
/// </summary>
internal sealed class AdoTokenSession(IAdoTokenSource source, TimeProvider time)
{
    /// <summary>How long before a token expires that it's replaced.</summary>
    internal static readonly TimeSpan RenewalMargin = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private AccessToken? _current;
    private bool _started;

    /// <summary>The account the load is for, or null if the first token didn't identify one.</summary>
    public string? IdentityKey { get; private set; }

    /// <summary>
    /// Returns a token that isn't about to expire, getting a new one if needed. A token that's already close to expiry
    /// when it arrives is still used, so this gets at most one token per call.
    /// </summary>
    public async Task<AccessToken> GetAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _current) is { } current && current.ExpiresOn - time.GetUtcNow() > RenewalMargin)
                return current;
            AccessToken token;
            try
            {
                token = await source.AcquireAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                throw new AdoFailureException(error is AdoFailureException failure ? failure.Failure : AdoFailure.CliFailed,
                    endsLoad: true);
            }

            if (!_started)
            {
                _started = true;
                IdentityKey = token.IdentityKey;
            }
            // A renewed token must be for the same account, or data from two accounts would be mixed.
            else if (token.IdentityKey is null || IdentityKey is null)
            {
                throw new AdoFailureException(AdoFailure.InvalidResponse, endsLoad: true);
            }
            else if (token.IdentityKey != IdentityKey)
            {
                throw new AdoFailureException(AdoFailure.AccountChanged, endsLoad: true);
            }

            Volatile.Write(ref _current, token);
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops <paramref name="token"/> after it was rejected, unless a newer token already replaced it.</summary>
    public void Invalidate(AccessToken token) => Interlocked.CompareExchange(ref _current, null, token);
}

/// <summary>The items from every page read. <see cref="Failure"/> is set when later pages couldn't be read.</summary>
internal sealed class AdoPages(ImmutableArray<JsonElement> items, AdoFailure? failure)
{
    public ImmutableArray<JsonElement> Items { get; } = items;

    public AdoFailure? Failure { get; } = failure;

    /// <summary>Returns the items, or fails as <see cref="AdoFailure.Partial"/> when only some pages were read.</summary>
    public ImmutableArray<JsonElement> EnsureComplete() =>
        Failure is null ? Items : throw new AdoFailureException(AdoFailure.Partial);
}

/// <summary>Reads from Azure DevOps. Every request, including later pages and retries, passes the guard before a token is attached.</summary>
internal sealed class AdoClient(HttpClient http, AdoTokenSession session)
{
    internal const int MaximumPages = 50;
    private const string ContinuationHeader = "x-ms-continuationtoken";
    private const int MaximumContinuationLength = 4096;

    /// <summary>The handler requests go through: redirects, cookies and ambient credentials are all off.</summary>
    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        Credentials = null,
        DefaultProxyCredentials = null,
        PreAuthenticate = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
    };

    internal static HttpClient CreateHttpClient() => new(CreateHandler())
    {
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = 64 * 1024 * 1024,
    };

    /// <summary>
    /// Reads every page of <paramref name="url"/>, following only the continuation token Azure DevOps returns. Links in
    /// responses are never followed.
    /// </summary>
    public async Task<AdoPages> GetAllAsync(string url, CancellationToken cancellationToken)
    {
        var items = ImmutableArray.CreateBuilder<JsonElement>();
        var next = url;
        for (var page = 1; ; page++)
        {
            Page result;
            try
            {
                result = await SendAsync(HttpMethod.Get, next, cancellationToken).ConfigureAwait(false);
            }
            catch (AdoFailureException failure) when (page > 1 && !failure.EndsLoad)
            {
                return new(items.ToImmutable(), failure.Failure);
            }

            items.AddRange(result.Items);
            if (result.Continuation is null)
                return new(items.ToImmutable(), null);
            if (page == MaximumPages)
                return new(items.ToImmutable(), AdoFailure.Partial);
            if (result.Continuation.Length > MaximumContinuationLength)
                return new(items.ToImmutable(), AdoFailure.InvalidResponse);
            next = $"{url}{(url.Contains('?') ? '&' : '?')}continuationToken={Uri.EscapeDataString(result.Continuation)}";
        }
    }

    internal async Task<Page> SendAsync(HttpMethod method, string url, CancellationToken cancellationToken)
    {
        var uri = AdoRequestGuard.Check(method, url) ?? throw new AdoFailureException(AdoFailure.InvalidResponse, endsLoad: true);
        var token = await session.GetAsync(cancellationToken).ConfigureAwait(false);
        using (var response = await SendOnceAsync(method, uri, token, cancellationToken).ConfigureAwait(false))
        {
            if (response.StatusCode != HttpStatusCode.Unauthorized)
                return await ReadAsync(response, cancellationToken).ConfigureAwait(false);
        }

        session.Invalidate(token);
        var retryToken = await session.GetAsync(cancellationToken).ConfigureAwait(false);
        using var retry = await SendOnceAsync(method, uri, retryToken, cancellationToken).ConfigureAwait(false);
        if (retry.StatusCode != HttpStatusCode.Unauthorized)
            return await ReadAsync(retry, cancellationToken).ConfigureAwait(false);
        session.Invalidate(retryToken);
        throw new AdoFailureException(AdoFailure.Expired);
    }

    private async Task<HttpResponseMessage> SendOnceAsync(HttpMethod method, Uri uri, AccessToken token,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Timeouts and connection failures alike; the exception may describe the request, so it's dropped.
        catch (Exception)
        {
            throw new AdoFailureException(AdoFailure.NetworkFailure);
        }
    }

    private static async Task<Page> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (status == 200 && string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var document = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                var root = document.RootElement;
                ImmutableArray<JsonElement> items = root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Array
                    ? [.. value.EnumerateArray().Select(item => item.Clone())]
                    : [root.Clone()];
                var continuation = response.Headers.TryGetValues(ContinuationHeader, out var values)
                    ? values.FirstOrDefault(token => token.Length > 0)
                    : null;
                return new(items, continuation);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (JsonException)
            {
                throw new AdoFailureException(AdoFailure.InvalidResponse);
            }
            catch (Exception)
            {
                throw new AdoFailureException(AdoFailure.NetworkFailure);
            }
        }

        throw new AdoFailureException(status switch
        {
            // Azure DevOps answers an unauthenticated request with its sign-in page rather than a 401.
            200 or 203 when string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase) => AdoFailure.NotSignedIn,
            203 or (>= 300 and < 400) => AdoFailure.NotSignedIn,
            403 or 404 => AdoFailure.PermissionDenied,
            408 or 429 or >= 500 => AdoFailure.NetworkFailure,
            _ => AdoFailure.InvalidResponse,
        });
    }

    internal readonly record struct Page(ImmutableArray<JsonElement> Items, string? Continuation);
}
