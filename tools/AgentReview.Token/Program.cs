using System.Diagnostics;

namespace AgentReview.Token;

internal static class Program
{
    private static Task<int> Main(string[] args) =>
        RunAsync(args, Console.In, Console.Out, Console.Error, GetTokenAsync, RunGhAsync);

    internal static async Task<int> RunAsync(
        string[] args,
        TextReader input,
        TextWriter output,
        TextWriter error,
        Func<Task<IssuedToken>> getToken,
        Func<ProcessStartInfo, Task<int>> launch)
    {
        try
        {
            switch (args)
            {
                case []:
                    output.Write($"{(await getToken()).Token}\n");
                    return 0;

                case ["git-credential", var operation]:
                    bool shouldGet;
                    try
                    {
                        shouldGet = CredentialProtocol.ShouldGetToken(operation, input);
                    }
                    catch (Exception)
                    {
                        throw new HelperException("Could not read the credential request.");
                    }

                    if (!shouldGet)
                        return 0;

                    output.Write($"username=x-access-token\npassword={(await getToken()).Token}\n\n");
                    return 0;

                case ["gh", ..]:
                    return await launch(CreateGhStartInfo(args[1..], await getToken()));

                default:
                    error.WriteLine("Usage: agentreview-token [git-credential <operation> | gh <args...>]");
                    return 1;
            }
        }
        catch (Exception ex)
        {
            // Only fixed messages are printed so key material and tokens never reach stderr.
            error.WriteLine(ex is HelperException ? ex.Message : "agentreview-token failed.");
            return 1;
        }
    }

    internal static ProcessStartInfo CreateGhStartInfo(string[] arguments, IssuedToken token)
    {
        var startInfo = new ProcessStartInfo("gh") { UseShellExecute = false };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        startInfo.Environment["GH_TOKEN"] = token.Token;
        startInfo.Environment["GH_REPO"] = token.Repository;
        // Pin the host so gh cannot pick a different host's stored login instead of this token.
        startInfo.Environment["GH_HOST"] = "github.com";
        startInfo.Environment.Remove("GH_ENTERPRISE_TOKEN");
        startInfo.Environment.Remove("GITHUB_ENTERPRISE_TOKEN");
        return startInfo;
    }

    private static async Task<IssuedToken> GetTokenAsync()
    {
        var config = await Stage(
            () => AppToken.ReadConfigAsync(AppContext.BaseDirectory),
            "Could not read a valid config.json next to agentreview-token.");
        var jwt = await Stage(
            () => AppToken.SignJwtAsync(config),
            "Could not sign an App JWT with the configured private key.");
        var token = await Stage(
            () => AppToken.RequestAsync(config, jwt),
            "GitHub did not issue an installation token.");
        return new IssuedToken(token, $"{config.Owner}/{config.Repo}");
    }

    private static async Task<T> Stage<T>(Func<Task<T>> action, string message)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is not HelperException)
        {
            // Only the exception type is reported; messages can contain key or token material.
            var detail = ex is HttpRequestException { HttpRequestError: var httpError }
                ? $"{ex.GetType().Name}: {httpError}"
                : ex.GetType().Name;
            throw new HelperException($"{message} ({detail})");
        }
    }

    private static async Task<int> RunGhAsync(ProcessStartInfo startInfo)
    {
        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new InvalidOperationException();
        }
        catch (Exception)
        {
            throw new HelperException("Could not start gh.");
        }

        // gh shares the console, so it receives Ctrl+C itself; stay alive to return its exit code.
        Console.CancelKeyPress += IgnoreCancel;
        try
        {
            using (process)
            {
                await process.WaitForExitAsync();
                return process.ExitCode;
            }
        }
        finally
        {
            Console.CancelKeyPress -= IgnoreCancel;
        }

        static void IgnoreCancel(object? sender, ConsoleCancelEventArgs e) => e.Cancel = true;
    }
}

internal sealed record IssuedToken(string Token, string Repository);

internal sealed class HelperException(string message) : Exception(message);
