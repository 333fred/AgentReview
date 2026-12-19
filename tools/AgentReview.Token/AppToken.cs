using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentReview.Token;

internal static class AppToken
{
    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web);

    internal static async Task<Config> ReadConfigAsync(string directory)
    {
        using var stream = File.OpenRead(Path.Combine(directory, "config.json"));
        var config = await JsonSerializer.DeserializeAsync<Config>(stream, s_json);
        if (config is null || string.IsNullOrWhiteSpace(config.ClientId)
            || string.IsNullOrWhiteSpace(config.PrivateKeyPath) || !Path.IsPathFullyQualified(config.PrivateKeyPath)
            || !IsRepositorySegment(config.Owner) || !IsRepositorySegment(config.Repo))
        {
            throw new InvalidDataException("Invalid publisher configuration.");
        }

        return config;
    }

    private static bool IsRepositorySegment(string value) =>
        !string.IsNullOrWhiteSpace(value) && value is not ("." or "..");

    internal static async Task<string> SignJwtAsync(Config config)
    {
        using var key = RSA.Create();
        key.ImportFromPem(await File.ReadAllTextAsync(config.PrivateKeyPath));
        return CreateJwt(config.ClientId, key, DateTimeOffset.UtcNow);
    }

    internal static string CreateJwt(string clientId, RSA key, DateTimeOffset now)
    {
        var header = Base64Url.EncodeToString("""{"alg":"RS256","typ":"JWT"}"""u8);
        var payload = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iat = now.AddSeconds(-60).ToUnixTimeSeconds(),
            exp = now.AddMinutes(9).ToUnixTimeSeconds(),
            iss = clientId,
        }));
        var message = $"{header}.{payload}";
        var signature = key.SignData(Encoding.ASCII.GetBytes(message), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{message}.{Base64Url.EncodeToString(signature)}";
    }

    internal static async Task<string> RequestAsync(Config config, string jwt)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri("https://api.github.com/"),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("agentreview-token");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");

        var repository = $"repos/{Uri.EscapeDataString(config.Owner)}/{Uri.EscapeDataString(config.Repo)}";
        Installation? installation;
        using (var lookup = await client.GetAsync($"{repository}/installation"))
        {
            EnsureSuccess(lookup, "Installation lookup");
            installation = await lookup.Content.ReadFromJsonAsync<Installation>(s_json);
        }

        if (installation is not { Id: > 0 })
            throw new HelperException("GitHub did not return an installation ID.");

        using var response = await client.PostAsJsonAsync(
            FormattableString.Invariant($"app/installations/{installation.Id}/access_tokens"),
            new
            {
                repositories = new[] { config.Repo },
                permissions = new { contents = "write", pull_requests = "write", issues = "write" },
            },
            s_json);
        EnsureSuccess(response, "Installation token request");

        var result = await response.Content.ReadFromJsonAsync<InstallationToken>(s_json);
        if (result?.Token is not { Length: > 0 } token || token.Any(c => c <= ' ' || c >= '\u007f'))
            throw new InvalidDataException("GitHub did not return a valid token.");

        return token;
    }

    private static void EnsureSuccess(HttpResponseMessage response, string request)
    {
        if (!response.IsSuccessStatusCode)
            throw new HelperException(FormattableString.Invariant($"{request} failed: HTTP {(int)response.StatusCode}."));
    }

    internal sealed record Config(string ClientId, string PrivateKeyPath, string Owner, string Repo);

    private sealed record Installation(long Id);

    private sealed record InstallationToken(string Token);
}
