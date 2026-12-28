using System.Buffers.Text;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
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
                // Like a shell, a file the user can't execute doesn't hide a later Azure CLI.
                if (!windows && !OperatingSystem.IsWindows() && !LinuxProcessCalls.IsExecutable(candidate))
                    continue;
                return new(candidate, throughCmd);
            }
        }

        return null;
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

    internal ProcessStartInfo CreateStartInfo()
    {
        ProcessStartInfo info;
        if (_throughCmd)
        {
            info = new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            {
                Arguments = $"/d /s /c \"\"{Path}\" {string.Join(' ', Arguments)}\"",
            };
        }
        else
        {
            info = new ProcessStartInfo(Path);
            foreach (var argument in Arguments)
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

    /// <summary>
    /// Runs the command without logging anything it writes. Everything it starts is stopped once it exits, times out or is
    /// canceled: on Linux by the helper that adopts its descendants, on Windows through a job.
    /// </summary>
    internal async Task<AzureCliOutput> RunAsync(TimeSpan timeout, CancellationToken cancellationToken, AzureCliHelperLauncher? helper = null)
    {
        if (!OperatingSystem.IsWindows() && !LinuxProcessCalls.IsExecutable(Path))
            throw new AdoFailureException(AdoFailure.CliMissing);
        if (OperatingSystem.IsLinux())
        {
            return await AzureCliHelper.RunAsync(Path, helper ?? AzureCliHelperLauncher.Default
                ?? throw new AdoFailureException(AdoFailure.CliFailed), timeout, cancellationToken).ConfigureAwait(false);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var info = CreateStartInfo();
        // The process is contained before it can run, so nothing it starts escapes the job.
        if (OperatingSystem.IsWindows())
            info.StartSuspended = true;
        using var process = new Process { StartInfo = info };
        try
        {
            process.Start();
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException)
        {
            throw new AdoFailureException(AdoFailure.CliMissing);
        }

        using var job = OperatingSystem.IsWindows() ? AzureCliJob.TryContain(process.SafeHandle) : null;
        if (OperatingSystem.IsWindows())
        {
            if (job is null)
            {
                process.Kill();
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                throw new AdoFailureException(AdoFailure.CliFailed);
            }

            process.SafeHandle.Resume();
        }

        void StopAll()
        {
            if (job is not null)
            {
                job.Terminate();
                return;
            }

            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception kill) when (kill is InvalidOperationException or Win32Exception)
            {
                // The process can exit on its own before it's stopped.
            }
        }

        try
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var errors = process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            // Anything Azure CLI left running could otherwise hold its output open until the timeout.
            if (job is not null)
                job.Terminate();
            await Task.WhenAll(output, errors).WaitAsync(s_drainLimit, limit.Token).ConfigureAwait(false);
            return new(process.ExitCode, await output.ConfigureAwait(false), await errors.ConfigureAwait(false));
        }
        catch (Exception)
        {
            StopAll();
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw new AdoFailureException(AdoFailure.CliFailed);
        }
    }

    private static readonly TimeSpan s_drainLimit = TimeSpan.FromSeconds(5);
}

/// <summary>Gets Azure DevOps tokens from the signed-in Azure CLI account. It never signs in on the user's behalf.</summary>
internal sealed class AzureCliTokenSource(RunAzureCli run) : IAdoTokenSource
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(60);

    public AzureCliTokenSource() : this(cancellationToken =>
        (AzureCliCommand.Resolve(Environment.GetEnvironmentVariable("PATH"), Environment.GetEnvironmentVariable("PATHEXT"),
            OperatingSystem.IsWindows(), AzureCliCommand.StandardInstallFolders()) ?? throw new AdoFailureException(AdoFailure.CliMissing))
        .RunAsync(s_timeout, cancellationToken))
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
        if (token.ExpiresOnSeconds is { } seconds)
            expiresOn = DateTimeOffset.FromUnixTimeSeconds(seconds);
        // Older Azure CLI versions only give the expiry as local time.
        else if (DateTime.TryParse(token.ExpiresOnLocal, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var local))
            expiresOn = new DateTimeOffset(local);
        else
            throw new AdoFailureException(AdoFailure.InvalidResponse);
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
