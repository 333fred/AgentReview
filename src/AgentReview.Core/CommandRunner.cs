using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace AgentReview.Core;

public delegate Task<string> RunCommand(
    string directory, string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken);

public class CommandException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A GitHub CLI command failed because the stored credentials for <see cref="Host"/> are missing or expired.</summary>
public sealed class GitHubAuthException(string host, string message, Exception? inner = null)
    : CommandException(message, inner)
{
    public string Host { get; } = host;
}

internal static class CommandRunner
{
    // gh uses these in preference to stored credentials, and refuses to refresh stored credentials while one is set.
    internal static readonly string[] GitHubTokenVariables =
        ["GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN"];

    private static volatile bool s_useStoredGitHubCredentials;

    /// <summary>
    /// Stops passing inherited GitHub token variables to later commands, so the credentials the user just renewed
    /// in the app are used instead of a token from the launching environment.
    /// </summary>
    public static void UseStoredGitHubCredentials() => s_useStoredGitHubCredentials = true;

    public static Task<string> RunAsync(
        string directory, string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
        RunAsync(directory, executable, arguments, onErrorLine: null, useStoredGitHubCredentials: false, cancellationToken);

    /// <param name="onErrorLine">Receives each standard error line as it is written, for interactive flows.</param>
    /// <param name="useStoredGitHubCredentials">Removes inherited GitHub token variables for this command.</param>
    public static async Task<string> RunAsync(string directory, string executable, IReadOnlyList<string> arguments,
        Action<string>? onErrorLine, bool useStoredGitHubCredentials, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.Environment["GH_PROMPT_DISABLED"] = "1";
        if (useStoredGitHubCredentials || s_useStoredGitHubCredentials)
        {
            foreach (var variable in GitHubTokenVariables)
            {
                startInfo.Environment.Remove(variable);
            }
        }

        var output = OutputChannels.Shared.Get(ChannelName(executable));
        var git = ChannelName(executable) == "Git";
        var fetch = git && arguments.Count > 0 && arguments[0] == "fetch";
        var remoteUrl = git && arguments is ["remote", "get-url", ..];
        var description = Describe(executable, arguments, redactFetchUrl: fetch);
        for (var index = 0; index < arguments.Count; index++)
        {
            startInfo.ArgumentList.Add(fetch && index > 0 && arguments[index - 1] == "--"
                ? UseVerifiedFetchUrl(startInfo, arguments[index]) : arguments[index]);
        }

        var started = Stopwatch.GetTimestamp();
        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Win32Exception error)
        {
            output.Write($"> {description} in {directory}{Environment.NewLine}Couldn't start: {error.Message}");
            throw new CommandException($"Couldn't start {executable} in {directory}: {error.Message}", error);
        }

        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = onErrorLine is null
            ? process.StandardError.ReadToEndAsync(cancellationToken)
            : ReadLinesAsync(process.StandardError, onErrorLine, cancellationToken);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(cancellationToken), stdout, stderr).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
                // The command can exit between cancellation and Kill.
            }

            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            output.Write($"> {description} canceled after {Elapsed(started)}");
            throw;
        }

        var errors = (await stderr.ConfigureAwait(false)).Trim();
        if (fetch || remoteUrl)
            errors = "";
        output.Write($"> {description} [{Elapsed(started)}, exit {process.ExitCode}]"
            + (errors.Length == 0 ? "" : Environment.NewLine + errors));
        if (process.ExitCode != 0)
        {
            var detail = errors;
            throw new CommandException(detail.Length == 0
                ? $"{executable} exited with code {process.ExitCode}."
                : detail.StartsWith($"{executable}: ", StringComparison.Ordinal) ? detail : $"{executable}: {detail}");
        }

        return await stdout.ConfigureAwait(false);
    }

    /// <summary>The output channel a tool's commands are logged to.</summary>
    internal static string ChannelName(string executable) => Path.GetFileNameWithoutExtension(executable) switch
    {
        "git" => "Git",
        "gh" => "GitHub CLI",
        "tree-sitter" => "Tree-sitter",
        var name => name,
    };

    private static string UseVerifiedFetchUrl(ProcessStartInfo startInfo, string url)
    {
        var index = 0;
        if (startInfo.Environment.TryGetValue("GIT_CONFIG_COUNT", out var rawCount)
            && (!int.TryParse(rawCount, NumberStyles.None, CultureInfo.InvariantCulture, out index) || index == int.MaxValue))
            throw new CommandException("Git cannot use the verified remote: GIT_CONFIG_COUNT is invalid.");

        // Git applies just one URL rewrite. Rewrite a private alias to the checked URL so existing rules aren't applied again.
        var alias = $"agent-review:{Guid.NewGuid():N}";
        var suffix = index.ToString(CultureInfo.InvariantCulture);
        startInfo.Environment[$"GIT_CONFIG_KEY_{suffix}"] = $"url.{url}.insteadOf";
        startInfo.Environment[$"GIT_CONFIG_VALUE_{suffix}"] = alias;
        startInfo.Environment["GIT_CONFIG_COUNT"] = (index + 1).ToString(CultureInfo.InvariantCulture);
        return alias;
    }

    /// <summary>A command line for the log, with long arguments, such as comment bodies, shortened.</summary>
    private static string Describe(string executable, IReadOnlyList<string> arguments, bool redactFetchUrl) =>
        string.Join(' ', arguments.Select((argument, index) =>
        {
            if (redactFetchUrl && index > 0 && arguments[index - 1] == "--")
                return "<remote URL>";
            var shown = argument.Length > 120 ? argument[..117] + "..." : argument;
            shown = shown.ReplaceLineEndings("⏎");
            return shown.Length == 0 || shown.Any(char.IsWhiteSpace) ? $"\"{shown}\"" : shown;
        }).Prepend(executable));

    private static string Elapsed(long started) =>
        $"{Stopwatch.GetElapsedTime(started).TotalMilliseconds.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} ms";

    private static async Task<string> ReadLinesAsync(
        StreamReader reader, Action<string> onLine, CancellationToken cancellationToken)
    {
        var all = new System.Text.StringBuilder();
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            all.AppendLine(line);
            onLine(line);
        }

        return all.ToString();
    }
}
