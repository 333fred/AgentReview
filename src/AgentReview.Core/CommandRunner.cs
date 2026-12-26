using System.ComponentModel;
using System.Diagnostics;

namespace AgentReview.Core;

public delegate Task<string> RunCommand(
    string directory, string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken);

public class CommandException(string message, Exception? inner = null, int? exitCode = null, string? diagnostics = null)
    : Exception(message, inner)
{
    public int? ExitCode { get; } = exitCode;

    public string? Diagnostics { get; } = diagnostics;
}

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

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var output = OutputChannels.Shared.Get(ChannelName(executable));
        var started = Stopwatch.GetTimestamp();
        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Win32Exception error)
        {
            output.Write($"> {Describe(executable, arguments)} in {directory}{Environment.NewLine}Couldn't start: {error.Message}");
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
            output.Write($"> {Describe(executable, arguments)} canceled after {Elapsed(started)}");
            throw;
        }

        var diagnostics = await stderr.ConfigureAwait(false);
        var errors = diagnostics.Trim();
        output.Write($"> {Describe(executable, arguments)} [{Elapsed(started)}, exit {process.ExitCode}]"
            + (errors.Length == 0 ? "" : Environment.NewLine + errors));
        if (process.ExitCode != 0)
        {
            var detail = errors;
            throw new CommandException(detail.Length == 0
                ? $"{executable} exited with code {process.ExitCode}."
                : detail.StartsWith($"{executable}: ", StringComparison.Ordinal) ? detail : $"{executable}: {detail}",
                exitCode: process.ExitCode, diagnostics: diagnostics);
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

    /// <summary>A command line for the log, with long arguments, such as comment bodies, shortened.</summary>
    private static string Describe(string executable, IReadOnlyList<string> arguments) =>
        string.Join(' ', arguments.Select(argument =>
        {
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
