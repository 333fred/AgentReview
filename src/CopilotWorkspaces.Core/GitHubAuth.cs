using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CopilotWorkspaces.Core;

public sealed record DeviceLogin(string Code, Uri VerificationUri);

public delegate Task<string> RunInteractiveCommand(string directory, string executable,
    IReadOnlyList<string> arguments, Action<string> onErrorLine, CancellationToken cancellationToken);

/// <summary>Detects expired GitHub CLI credentials and renews them through <c>gh auth refresh</c>.</summary>
/// <param name="onRefreshed">Runs after stored credentials are renewed, before <see cref="RefreshAsync"/> returns.</param>
public sealed partial class GitHubAuth(RunCommand run, RunInteractiveCommand runInteractive, Action? onRefreshed = null)
{
    // Auth commands work on the stored credentials, which gh ignores (and won't refresh) while a token variable is set.
    public GitHubAuth() : this(
        (directory, executable, arguments, cancellationToken) => CommandRunner.RunAsync(
            directory, executable, arguments, onErrorLine: null, useStoredGitHubCredentials: true, cancellationToken),
        (directory, executable, arguments, onErrorLine, cancellationToken) => CommandRunner.RunAsync(
            directory, executable, arguments, onErrorLine, useStoredGitHubCredentials: true, cancellationToken),
        CommandRunner.UseStoredGitHubCredentials)
    {
    }

    public static bool IsAuthFailure(string message) =>
        message.Contains("HTTP 401", StringComparison.Ordinal)
        || message.Contains("gh auth login", StringComparison.Ordinal)
        || message.Contains("gh auth refresh", StringComparison.Ordinal);

    /// <summary>Returns the active account's login for <paramref name="host"/>, or null if it can't be determined.</summary>
    public async Task<string?> GetActiveLoginAsync(string host, CancellationToken cancellationToken)
    {
        string json;
        try
        {
            json = await run(Environment.CurrentDirectory, "gh",
                ["auth", "status", "--active", "--hostname", host, "--json", "hosts"], cancellationToken)
                .ConfigureAwait(false);
        }
        catch (CommandException)
        {
            return null;
        }

        try
        {
            var status = JsonSerializer.Deserialize(json, GitHubAuthJsonContext.Default.GitHubAuthStatus);
            var login = status?.Hosts?.GetValueOrDefault(host)?.FirstOrDefault(account => account.Active)?.Login;
            return string.IsNullOrEmpty(login) ? null : login;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Runs the browser device flow for the active account on <paramref name="host"/>, keeping its scopes.
    /// <paramref name="onPrompt"/> receives the one-time code once gh is waiting for authorization.
    /// </summary>
    public async Task RefreshAsync(string host, Action<DeviceLogin> onPrompt, CancellationToken cancellationToken)
    {
        string? code = null;
        var prompted = false;
        await runInteractive(Environment.CurrentDirectory, "gh", ["auth", "refresh", "--hostname", host], line =>
        {
            code ??= ParseCode(line);
            if (!prompted && code is not null && ParseUri(line) is { } uri)
            {
                prompted = true;
                onPrompt(new(code, uri));
            }
        }, cancellationToken).ConfigureAwait(false);
        onRefreshed?.Invoke();
    }

    internal static string? ParseCode(string line) =>
        line.Contains("one-time code", StringComparison.OrdinalIgnoreCase) && CodePattern().Match(line) is { Success: true } match
            ? match.Value
            : null;

    internal static Uri? ParseUri(string line) =>
        UriPattern().Match(line) is { Success: true } match && Uri.TryCreate(match.Value, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            ? uri
            : null;

    [GeneratedRegex(@"\b[A-Z0-9]{4}-[A-Z0-9]{4}\b")]
    private static partial Regex CodePattern();

    [GeneratedRegex(@"https://\S+")]
    private static partial Regex UriPattern();
}

internal sealed record GitHubAuthStatus(
    [property: JsonPropertyName("hosts")] Dictionary<string, GitHubAuthAccount[]>? Hosts);

internal sealed record GitHubAuthAccount(
    [property: JsonPropertyName("active")] bool Active,
    [property: JsonPropertyName("login")] string? Login);

[JsonSerializable(typeof(GitHubAuthStatus))]
internal sealed partial class GitHubAuthJsonContext : JsonSerializerContext;
