using System.Buffers.Text;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentReview.Core.AzureDevOps;

/// <summary>A short-lived Azure DevOps token. It never appears in its string form, so it can't leak through logging.</summary>
[DebuggerDisplay("[redacted]")]
internal sealed class AccessToken(string value, DateTimeOffset expiresOn, string? identityKey)
{
    /// <summary>The raw token, read only to set a request's Authorization header.</summary>
    internal string Value { get; } = value;

    public DateTimeOffset ExpiresOn { get; } = expiresOn;

    /// <summary>
    /// A hash of the token's unverified tenant and object ID claims, or null if they're missing. It's used only to notice
    /// that Azure CLI switched accounts, never for authorization.
    /// </summary>
    public string? IdentityKey { get; } = identityKey;

    public override string ToString() => "[redacted]";
}

internal interface IAdoTokenSource
{
    Task<AccessToken> AcquireAsync(CancellationToken cancellationToken);
}

/// <summary>What Azure CLI wrote. Its string form is the type name, since the output holds a token.</summary>
internal sealed class AzureCliOutput(int exitCode, string standardOutput, string standardError)
{
    public int ExitCode { get; } = exitCode;
    public string StandardOutput { get; } = standardOutput;
    public string StandardError { get; } = standardError;
}

internal delegate Task<AzureCliOutput> RunAzureCli(CancellationToken cancellationToken);

/// <summary>The installed Azure CLI and the one fixed command the app runs with it.</summary>
internal sealed class AzureCliCommand
{
    /// <summary>The Azure DevOps resource the token is for.</summary>
    internal const string AzureDevOpsResource = "499b84ac-1321-427f-aa17-267ca6975798";

    internal static readonly ImmutableArray<string> Arguments =
        ["account", "get-access-token", "--resource", AzureDevOpsResource, "--output", "json"];

    /// <summary>
    /// The production Maestro app's user scope. The app ID and scope name are from arcade-services'
    /// ProductConstructionServiceApiOptions; the api:// form is Entra's default application ID URI, not confirmed there.
    /// </summary>
    internal const string MaestroScope = "api://54c17f3d-7325-4eca-9db7-f090bfc765a8/Maestro.User";

    internal static readonly ImmutableArray<string> MaestroArguments =
        ["account", "get-access-token", "--scope", MaestroScope, "--output", "json"];

    private readonly bool _throughCmd;

    private AzureCliCommand(string path, bool throughCmd)
    {
        Path = path;
        _throughCmd = throughCmd;
    }

    public string Path { get; }

    /// <summary>
    /// Finds Azure CLI in the fully qualified directories of <paramref name="pathVariable"/>, then in
    /// <paramref name="installFolders"/>. Relative entries are skipped, so a planted az in the working directory is
    /// never run. Only executables and batch files are considered, never other associations such as .js.
    /// </summary>
    internal static AzureCliCommand? Resolve(string? pathVariable, string? pathExtensions, bool windows,
        IEnumerable<string> installFolders) =>
        Candidates(pathVariable, pathExtensions, windows, installFolders).FirstOrDefault();

    /// <summary>Every Azure CLI <see cref="Resolve"/> would consider, in the order it considers them.</summary>
    internal static IEnumerable<AzureCliCommand> Candidates(string? pathVariable, string? pathExtensions, bool windows,
        IEnumerable<string> installFolders)
    {
        string[] pathNames = windows
            ? [.. (string.IsNullOrEmpty(pathExtensions) ? ".EXE;.BAT;.CMD" : pathExtensions).Split(';')
                .Select(extension => extension.Trim().ToLowerInvariant())
                .Where(extension => extension is ".exe" or ".cmd" or ".bat")
                .Distinct()
                .Select(extension => "az" + extension)]
            : ["az"];
        string[] installNames = windows ? ["az.cmd"] : ["az"];
        var searched = (pathVariable ?? "").Split(windows ? ';' : ':').Select(entry => (entry, pathNames))
            .Concat(installFolders.Select(folder => (entry: folder, pathNames: installNames)));
        foreach (var (entry, names) in searched)
        {
            var directory = entry.Trim().Trim('"');
            if (directory.Length == 0 || !System.IO.Path.IsPathFullyQualified(directory))
                continue;
            foreach (var name in names)
            {
                var candidate = System.IO.Path.GetFullPath(System.IO.Path.Combine(directory, name));
                var throughCmd = windows && !name.EndsWith(".exe", StringComparison.Ordinal);
                // cmd.exe would expand or misparse these, even inside quotes.
                if (!File.Exists(candidate) || (throughCmd && candidate.AsSpan().IndexOfAny("\"%!^") >= 0))
                    continue;
                // Like a shell, a file nobody can execute doesn't hide a later Azure CLI.
                if (!windows && !OperatingSystem.IsWindows() && !IsExecutable(candidate))
                    continue;
                yield return new(candidate, throughCmd);
            }
        }
    }

    /// <summary>
    /// Runs the first candidate that starts. A file whose execute permission belongs to another user is refused before it
    /// starts, so like a shell it doesn't hide a later Azure CLI. Any other start failure, or any run once started, is final.
    /// </summary>
    internal static async Task<AzureCliOutput> RunFirstStartableAsync(IEnumerable<AzureCliCommand> candidates, TimeSpan timeout,
        CancellationToken cancellationToken, ImmutableArray<string> arguments = default)
    {
        foreach (var command in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await command.TryRunAsync(timeout, cancellationToken, arguments).ConfigureAwait(false) is { } output)
                return output;
            cancellationToken.ThrowIfCancellationRequested();
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new AdoFailureException(AdoFailure.CliMissing);
    }

    [UnsupportedOSPlatform("windows")]
    private static bool IsExecutable(string path)
    {
        try
        {
            // The mode is the link target's, so a link is judged by what it runs.
            return (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Where Azure CLI's installers put it, for when it isn't on PATH.</summary>
    internal static IEnumerable<string> StandardInstallFolders()
    {
        if (!OperatingSystem.IsWindows())
            return ["/usr/bin", "/usr/local/bin", "/opt/homebrew/bin"];
        return new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(Environment.GetFolderPath)
            .Where(folder => folder.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(folder => System.IO.Path.Combine(folder, "Microsoft SDKs", "Azure", "CLI2", "wbin"));
    }

    /// <param name="arguments">The fixed command; <see cref="Arguments"/> when not given.</param>
    internal ProcessStartInfo CreateStartInfo(ImmutableArray<string> arguments = default)
    {
        if (arguments.IsDefault)
            arguments = Arguments;
        ProcessStartInfo info;
        if (_throughCmd)
        {
            info = new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            {
                Arguments = $"/d /s /c \"\"{Path}\" {string.Join(' ', arguments)}\"",
            };
        }
        else
        {
            info = new ProcessStartInfo(Path);
            foreach (var argument in arguments)
                info.ArgumentList.Add(argument);
        }

        info.WorkingDirectory = OperatingSystem.IsWindows() ? Environment.SystemDirectory : "/";
        info.UseShellExecute = false;
        info.RedirectStandardInput = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.CreateNoWindow = true;
        return info;
    }

    /// <summary>The most standard output kept; more than this is a failure, never a partial token.</summary>
    internal const int MaxOutput = 1 << 20;

    /// <summary>The prefix of standard error kept, only to classify a failure.</summary>
    internal const int MaxErrors = 64 << 10;

    private static readonly TimeSpan s_drainLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Runs the command without logging anything it writes. On timeout or cancellation the process tree is stopped on a
    /// best-effort basis. Output is read only until <see cref="s_drainLimit"/> after the command exits or is stopped, since
    /// something it started can keep it open.
    /// </summary>
    internal async Task<AzureCliOutput> RunAsync(TimeSpan timeout, CancellationToken cancellationToken,
        ImmutableArray<string> arguments = default) =>
        await TryRunAsync(timeout, cancellationToken, arguments).ConfigureAwait(false) ?? throw new AdoFailureException(AdoFailure.CliMissing);

    private const int PermissionDenied = 13;

    /// <summary>Like <see cref="RunAsync"/>, but returns null when Unix refuses to execute the file for this user.</summary>
    private async Task<AzureCliOutput?> TryRunAsync(TimeSpan timeout, CancellationToken cancellationToken,
        ImmutableArray<string> arguments)
    {
        using var process = new Process { StartInfo = CreateStartInfo(arguments) };
        try
        {
            process.Start();
        }
        catch (Win32Exception error) when (!OperatingSystem.IsWindows() && error.NativeErrorCode == PermissionDenied)
        {
            return null;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException)
        {
            throw new AdoFailureException(AdoFailure.CliMissing);
        }

        using var abandon = new CancellationTokenSource();
        var output = CaptureAsync(process.StandardOutput.BaseStream, MaxOutput + 1, abandon.Token);
        var errors = CaptureAsync(process.StandardError.BaseStream, MaxErrors, abandon.Token);
        var stopped = false;
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // Azure CLI never reads its input, and may already have exited.
        }

        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            limit.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                stopped = true;
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception kill) when (kill is AggregateException or InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // The process can exit on its own before it's stopped, and part of its tree may not be stoppable.
                }
            }
        }

        // Once stopped, the drain isn't cut short by the cancellation that caused it.
        using var drain = stopped ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        drain.CancelAfter(s_drainLimit);
        try
        {
            await process.WaitForExitAsync(drain.Token).ConfigureAwait(false);
            await Task.WhenAll(output, errors).WaitAsync(drain.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The readers are abandoned: they stop reading and end with incomplete output, so nothing they hold is used.
            await abandon.CancelAsync().ConfigureAwait(false);
            process.StandardOutput.Dispose();
            process.StandardError.Dispose();
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (stopped || !output.IsCompletedSuccessfully || !errors.IsCompletedSuccessfully)
            throw new AdoFailureException(AdoFailure.CliFailed);
        var (outputBytes, outputComplete) = output.Result;
        var (errorBytes, errorsComplete) = errors.Result;
        if (!outputComplete || !errorsComplete || outputBytes.Length > MaxOutput)
            throw new AdoFailureException(AdoFailure.CliFailed);
        return new(process.ExitCode, Encoding.UTF8.GetString(outputBytes), Encoding.UTF8.GetString(errorBytes));
    }

    /// <summary>
    /// Reads <paramref name="stream"/> to its end, keeping at most <paramref name="keep"/> bytes and discarding the rest so
    /// the writer never blocks. It never throws: output that couldn't be read to its end is marked incomplete.
    /// </summary>
    internal static async Task<(byte[] Kept, bool Complete)> CaptureAsync(Stream stream, int keep, CancellationToken cancellationToken)
    {
        using var kept = new MemoryStream();
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var length = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (length == 0)
                    return (kept.ToArray(), true);
                kept.Write(buffer, 0, Math.Min(length, keep - (int)kept.Length));
            }
        }
        catch (Exception)
        {
            // Whatever ends the read early, including the stream being closed under it, only makes the output incomplete.
            return (kept.ToArray(), false);
        }
    }
}

/// <summary>Gets tokens from the signed-in Azure CLI account. It never signs in on the user's behalf.</summary>
internal sealed class AzureCliTokenSource(RunAzureCli run) : IAdoTokenSource
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(60);

    /// <summary>Gets Azure DevOps tokens.</summary>
    public AzureCliTokenSource() : this(AzureCliCommand.Arguments)
    {
    }

    /// <param name="arguments">The fixed command, such as <see cref="AzureCliCommand.MaestroArguments"/>.</param>
    public AzureCliTokenSource(ImmutableArray<string> arguments) : this(cancellationToken => AzureCliCommand.RunFirstStartableAsync(
        AzureCliCommand.Candidates(Environment.GetEnvironmentVariable("PATH"), Environment.GetEnvironmentVariable("PATHEXT"),
            OperatingSystem.IsWindows(), AzureCliCommand.StandardInstallFolders()), s_timeout, cancellationToken, arguments))
    {
    }

    public async Task<AccessToken> AcquireAsync(CancellationToken cancellationToken)
    {
        var output = await run(cancellationToken).ConfigureAwait(false);
        if (output.ExitCode != 0)
            throw new AdoFailureException(Classify(output.StandardError));
        return Parse(output.StandardOutput);
    }

    /// <summary>Classifies Azure CLI's error output. The output itself is never kept.</summary>
    internal static AdoFailure Classify(string errors)
    {
        // Expired sessions and MFA prompts also tell the user to run az login, so they're checked first.
        if (ContainsAny(errors, "AADSTS700082", "AADSTS700084", "AADSTS70043", "AADSTS70008"))
            return AdoFailure.Expired;
        if (ContainsAny(errors, "AADSTS50076", "AADSTS50079", "AADSTS50158", "interaction_required", "az login"))
            return AdoFailure.NotSignedIn;
        return AdoFailure.CliFailed;
    }

    internal static AccessToken Parse(string json)
    {
        AzureCliToken? token;
        try
        {
            token = JsonSerializer.Deserialize(json, AzureDevOpsJsonContext.Default.AzureCliToken);
        }
        catch (JsonException)
        {
            throw new AdoFailureException(AdoFailure.InvalidResponse);
        }

        if (token is not { AccessToken: { Length: > 0 } value })
            throw new AdoFailureException(AdoFailure.InvalidResponse);
        DateTimeOffset expiresOn;
        try
        {
            if (token.ExpiresOnSeconds is { } seconds)
                expiresOn = DateTimeOffset.FromUnixTimeSeconds(seconds);
            // Older Azure CLI versions only give the expiry as local time.
            else if (DateTime.TryParse(token.ExpiresOnLocal, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var local))
                expiresOn = new DateTimeOffset(local);
            else
                throw new AdoFailureException(AdoFailure.InvalidResponse);
        }
        // An expiry beyond what a date can hold, including a local time near a limit once it's converted to UTC.
        catch (ArgumentOutOfRangeException)
        {
            throw new AdoFailureException(AdoFailure.InvalidResponse);
        }

        return new(value, expiresOn, IdentityOf(value));
    }

    internal static string? IdentityOf(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3)
            return null;
        JwtClaims? claims;
        try
        {
            claims = JsonSerializer.Deserialize(Base64Url.DecodeFromChars(parts[1]), AzureDevOpsJsonContext.Default.JwtClaims);
        }
        catch (Exception error) when (error is FormatException or JsonException)
        {
            return null;
        }

        return claims is { TenantId: { Length: > 0 } tenant, ObjectId: { Length: > 0 } objectId }
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{tenant}|{objectId}")))
            : null;
    }

    private static bool ContainsAny(string text, params ReadOnlySpan<string> values)
    {
        foreach (var value in values)
        {
            if (text.Contains(value, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}

internal sealed class AzureCliToken
{
    [JsonPropertyName("accessToken")]
    public string? AccessToken { get; set; }

    [JsonPropertyName("expires_on")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long? ExpiresOnSeconds { get; set; }

    [JsonPropertyName("expiresOn")]
    public string? ExpiresOnLocal { get; set; }
}

internal sealed class JwtClaims
{
    [JsonPropertyName("tid")]
    public string? TenantId { get; set; }

    [JsonPropertyName("oid")]
    public string? ObjectId { get; set; }
}

[JsonSerializable(typeof(AzureCliToken))]
[JsonSerializable(typeof(JwtClaims))]
internal sealed partial class AzureDevOpsJsonContext : JsonSerializerContext;
