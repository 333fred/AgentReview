using System.ComponentModel;
using System.Diagnostics;

namespace CopilotWorkspaces.Core;

public delegate Task<string> RunCommand(
    string directory, string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken);

public sealed class CommandException(string message, Exception? inner = null) : Exception(message, inner);

internal static class CommandRunner
{
    public static async Task<string> RunAsync(
        string directory, string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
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
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Win32Exception error)
        {
            throw new CommandException($"Couldn't start {executable} in {directory}: {error.Message}", error);
        }

        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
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
            throw;
        }

        if (process.ExitCode != 0)
        {
            var detail = (await stderr.ConfigureAwait(false)).Trim();
            throw new CommandException(detail.Length == 0
                ? $"{executable} exited with code {process.ExitCode}."
                : $"{executable}: {detail}");
        }

        return await stdout.ConfigureAwait(false);
    }
}
