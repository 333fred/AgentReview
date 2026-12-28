using System.Buffers.Binary;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AgentReview.Core.AzureDevOps;

/// <summary>How the app starts itself as the Azure CLI helper.</summary>
internal sealed record AzureCliHelperLauncher(string FileName, ImmutableArray<string> Arguments)
{
    /// <summary>How this app starts its helper, set once at startup; null means it couldn't identify itself.</summary>
    public static AzureCliHelperLauncher? Default { get; set; }

    /// <summary>
    /// Identifies how the app was started from its executable and entry assembly: either the app itself (an apphost or a
    /// native executable), or the dotnet host running the app's DLL. Anything else is unrecognized and gets no launcher,
    /// so a custom host is never asked to run the helper.
    /// </summary>
    public static AzureCliHelperLauncher? For(string? processPath, string? assemblyName, string? location, bool windows)
    {
        if (processPath is null || !Path.IsPathFullyQualified(processPath) || string.IsNullOrEmpty(assemblyName))
            return null;
        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var executable = Path.GetFileName(processPath);
        // Only .exe is stripped: an extensionless Linux apphost such as AgentReview.Desktop has a dot in its name.
        if (windows && executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            executable = executable[..^4];
        var dll = assemblyName + ".dll";
        bool IsAppDll(string path) => Path.IsPathFullyQualified(path) && string.Equals(Path.GetFileName(path), dll, comparison);

        if (string.Equals(executable, assemblyName, comparison))
        {
            if (string.IsNullOrEmpty(location))
                return new(processPath, []);
            return IsAppDll(location) && string.Equals(Path.GetDirectoryName(location), Path.GetDirectoryName(processPath), comparison)
                ? new(processPath, [])
                : null;
        }

        return string.Equals(executable, "dotnet", comparison) && location is not null && IsAppDll(location) && File.Exists(location)
            && File.Exists(Path.ChangeExtension(location, ".runtimeconfig.json"))
            ? new(processPath, ["exec", location])
            : null;
    }
}

/// <summary>
/// The one message the helper sends the app: a header with a per-run nonce, then Azure CLI's output. Only an
/// <see cref="Kind.Exited"/> message carries output; every other kind means the helper couldn't vouch for a result.
/// </summary>
internal static class AzureCliHelperFrame
{
    internal const int MaxOutput = 1 << 20, MaxErrors = 64 << 10, NonceLength = 16;
    private const int HeaderLength = 4 + NonceLength + 1 + 1 + 4 + 4;

    private static ReadOnlySpan<byte> Magic => "AZH1"u8;

    internal enum Kind : byte
    {
        Exited = 1,
        Unsupported = 2,
        Failed = 3,
    }

    internal static byte[] Create(ReadOnlySpan<byte> nonce, Kind kind, byte exitCode = 0, ReadOnlySpan<byte> output = default,
        ReadOnlySpan<byte> errors = default)
    {
        var frame = new byte[HeaderLength + output.Length + errors.Length];
        Magic.CopyTo(frame);
        nonce.CopyTo(frame.AsSpan(4));
        frame[4 + NonceLength] = (byte)kind;
        frame[5 + NonceLength] = exitCode;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(6 + NonceLength), output.Length);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(10 + NonceLength), errors.Length);
        output.CopyTo(frame.AsSpan(HeaderLength));
        errors.CopyTo(frame.AsSpan(HeaderLength + output.Length));
        return frame;
    }

    /// <summary>Reads exactly one frame and then end of stream. Anything else is a helper failure.</summary>
    internal static async Task<AzureCliOutput> ReadAsync(Stream stream, ReadOnlyMemory<byte> nonce, CancellationToken cancellationToken)
    {
        var header = new byte[HeaderLength];
        await ReadExactlyAsync(stream, header, cancellationToken).ConfigureAwait(false);
        var outputLength = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(6 + NonceLength));
        var errorsLength = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(10 + NonceLength));
        if (!header.AsSpan(0, 4).SequenceEqual(Magic)
            || !CryptographicOperations.FixedTimeEquals(header.AsSpan(4, NonceLength), nonce.Span)
            || header[4 + NonceLength] != (byte)Kind.Exited
            || outputLength is < 0 or > MaxOutput
            || errorsLength is < 0 or > MaxErrors)
        {
            throw new AdoFailureException(AdoFailure.CliFailed);
        }

        var body = new byte[outputLength + errorsLength];
        await ReadExactlyAsync(stream, body, cancellationToken).ConfigureAwait(false);
        if (await stream.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false) != 0)
            throw new AdoFailureException(AdoFailure.CliFailed);
        return new(header[5 + NonceLength], Encoding.UTF8.GetString(body, 0, outputLength),
            Encoding.UTF8.GetString(body, outputLength, errorsLength));
    }

    private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        try
        {
            await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            throw new AdoFailureException(AdoFailure.CliFailed);
        }
    }
}

/// <summary>
/// Runs Azure CLI on Linux inside a separate helper process that adopts every descendant Azure CLI leaves behind and
/// stops them all, even ones that detach into their own session. The app talks to the helper over its standard input,
/// whose closing tells the helper to stop everything, and its standard output, which carries one frame.
/// </summary>
internal static class AzureCliHelper
{
    internal const string Argument = "--agentreview-azure-cli-helper";

    // Runs Azure CLI and reports its exit status on descriptor 3, which Azure CLI itself never receives.
    internal const string Wrapper = "\"$0\" \"$@\" 3>&-; echo \"$?\" >&3";

    private static readonly TimeSpan s_cleanupLimit = TimeSpan.FromSeconds(5);

    public static bool IsInvocation(string[] args) => args is [Argument, ..];

    /// <summary>The helper process's entry point.</summary>
    public static int Run(string[] args)
    {
        if (!OperatingSystem.IsLinux() || args is not [Argument, var nonceText, var azurePath]
            || nonceText.Length != AzureCliHelperFrame.NonceLength * 2 || !Path.IsPathFullyQualified(azurePath)
            || !IsPipe(0) || !IsPipe(1))
        {
            return 2;
        }

        byte[] nonce;
        try
        {
            nonce = Convert.FromHexString(nonceText);
        }
        catch (FormatException)
        {
            return 2;
        }

        return LinuxProcessCalls.WriteAll(1, Execute(nonce, azurePath, LinuxProcessCalls.Instance, lifeline: 0)) ? 0 : 1;
    }

    private static bool IsPipe(int descriptor) =>
        new FileInfo($"/proc/self/fd/{descriptor}").LinkTarget?.StartsWith("pipe:", StringComparison.Ordinal) == true;

    /// <summary>Runs Azure CLI to completion or until <paramref name="lifeline"/> closes, then returns the frame to send.</summary>
    internal static byte[] Execute(byte[] nonce, string azurePath, LinuxProcessCalls calls, int lifeline)
    {
        bool ready;
        try
        {
            ready = calls.ResetChildSignal() && calls.BecomeSubreaper() && CanSignalSelf(calls);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            ready = false;
        }

        if (!ready)
            return AzureCliHelperFrame.Create(nonce, AzureCliHelperFrame.Kind.Unsupported);

        var started = false;
        try
        {
            // Nothing this process inherited may reach Azure CLI; the helper's own pipes are created close-on-exec.
            if (calls.SealAboveStandardError(mark: true) != 0)
                return AzureCliHelperFrame.Create(nonce, AzureCliHelperFrame.Kind.Failed);
            var output = LinuxProcessCalls.Pipe();
            var errors = LinuxProcessCalls.Pipe();
            var status = LinuxProcessCalls.Pipe();
            var spawn = calls.Spawn("/bin/sh", ["sh", "-c", Wrapper, azurePath, .. AzureCliCommand.Arguments],
                output.Write, errors.Write, status.Write);
            LinuxProcessCalls.Close(output.Write);
            LinuxProcessCalls.Close(errors.Write);
            LinuxProcessCalls.Close(status.Write);
            if (spawn != 0)
            {
                foreach (var descriptor in new[] { output.Read, errors.Read, status.Read })
                    LinuxProcessCalls.Close(descriptor);
                return AzureCliHelperFrame.Create(nonce, AzureCliHelperFrame.Kind.Failed);
            }

            started = true;
            // A descriptor opened without close-on-exec while Azure CLI was starting could have leaked into it.
            if (calls.SealAboveStandardError(mark: false) != 0)
                throw new IOException("A descriptor may have been inherited.");
            return Supervise(nonce, calls, lifeline, output.Read, errors.Read, status.Read);
        }
        catch (Exception)
        {
            if (started)
            {
                try
                {
                    StopAll(calls, Stopwatch.StartNew());
                }
                catch (Exception)
                {
                    // The failure frame is sent regardless.
                }
            }

            return AzureCliHelperFrame.Create(nonce, AzureCliHelperFrame.Kind.Failed);
        }
    }

    // /proc must belong to this process's PID namespace, or its process IDs would name other processes.
    private static bool CanSignalSelf(LinuxProcessCalls calls)
    {
        var pid = calls.CurrentProcessId;
        if (calls.ProcessDirectoryTarget() != pid.ToString(CultureInfo.InvariantCulture))
            return false;
        using var self = calls.OpenProcess(pid, out _);
        return self is not null && calls.Signal(self, 0) == 0;
    }

    private static byte[] Supervise(byte[] nonce, LinuxProcessCalls calls, int lifeline, int output, int errors, int status)
    {
        const short Readable = 0x1 | 0x8 | 0x10 | 0x20;
        var descriptors = new[] { lifeline, output, errors, status }
            .Select(descriptor => new LinuxProcessCalls.PollDescriptor { Descriptor = descriptor, Events = 0x1 })
            .ToArray();
        var collected = new[] { new MemoryStream(), new MemoryStream(), new MemoryStream(), new MemoryStream() };
        var limits = new[] { 0, AzureCliHelperFrame.MaxOutput + 1, AzureCliHelperFrame.MaxErrors, 8 };
        var buffer = new byte[16 * 1024];
        bool abandoned = false, statusEnded = false, childrenGone = false;
        Stopwatch? cleanup = null;
        while (true)
        {
            LinuxProcessCalls.Poll(descriptors, cleanup is null ? -1 : 10);
            for (var index = 0; index < descriptors.Length; index++)
            {
                if (descriptors[index].Descriptor < 0 || (descriptors[index].ReturnedEvents & Readable) == 0)
                    continue;
                var length = LinuxProcessCalls.Read(descriptors[index].Descriptor, buffer);
                if (length < 0)
                    throw new IOException("Output couldn't be read.");
                if (length > 0)
                {
                    collected[index].Write(buffer, 0, Math.Min(length, Math.Max(0, limits[index] - (int)collected[index].Length)));
                    continue;
                }

                if (index != 0)
                    LinuxProcessCalls.Close(descriptors[index].Descriptor);
                descriptors[index].Descriptor = -1;
                abandoned |= index == 0;
                statusEnded |= index == 3;
            }

            // Leftover descriptors are only stopped once Azure CLI's exit status is known, unless the app gave up.
            if (cleanup is null && (statusEnded || abandoned))
                cleanup = Stopwatch.StartNew();
            if (cleanup is null)
                continue;
            if (!childrenGone)
                childrenGone = StopPass(calls);
            var outputEnded = descriptors[1].Descriptor < 0 && descriptors[2].Descriptor < 0;
            if ((childrenGone && outputEnded) || cleanup.Elapsed > s_cleanupLimit)
            {
                foreach (var descriptor in descriptors.Skip(1).Where(descriptor => descriptor.Descriptor >= 0))
                    LinuxProcessCalls.Close(descriptor.Descriptor);
                if (abandoned || !childrenGone || !outputEnded || !statusEnded
                    || collected[1].Length > AzureCliHelperFrame.MaxOutput
                    || ParseStatus(collected[3].ToArray()) is not { } exitCode)
                {
                    return AzureCliHelperFrame.Create(nonce, AzureCliHelperFrame.Kind.Failed);
                }

                return AzureCliHelperFrame.Create(nonce, AzureCliHelperFrame.Kind.Exited, exitCode, collected[1].ToArray(), collected[2].ToArray());
            }
        }
    }

    /// <summary>The wrapper's exit status line: one to three digits no greater than 255, a newline, and nothing else.</summary>
    internal static byte? ParseStatus(ReadOnlySpan<byte> line) =>
        line is [.. var digits, (byte)'\n'] && digits.Length is >= 1 and <= 3 && !digits.ContainsAnyExceptInRange((byte)'0', (byte)'9')
            && int.Parse(digits, CultureInfo.InvariantCulture) is var value and <= 255
            ? (byte)value
            : null;

    private static bool StopAll(LinuxProcessCalls calls, Stopwatch cleanup)
    {
        while (cleanup.Elapsed <= s_cleanupLimit)
        {
            if (StopPass(calls))
                return true;
            Thread.Sleep(10);
        }

        return false;
    }

    /// <summary>
    /// Stops every current child once, then reaps whatever has exited. Returns true only when no children remain. A
    /// child's own children are adopted when it exits, so repeated passes reach every descendant.
    /// </summary>
    private static bool StopPass(LinuxProcessCalls calls)
    {
        var self = calls.CurrentProcessId;
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid == self
                || ParentFromPath(directory) != self)
            {
                continue;
            }

            // The path read above is only a hint; the parent is checked again through the directory that's signaled.
            using var process = calls.OpenProcess(pid, out _);
            if (process is not null && calls.ParentOf(process) == self)
                calls.Signal(process, LinuxProcessCalls.Kill);
        }

        return calls.ReapExited();
    }

    private static int? ParentFromPath(string directory)
    {
        try
        {
            var stat = File.ReadAllText(Path.Combine(directory, "stat"));
            var rest = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return rest.Length > 1 && int.TryParse(rest[1], CultureInfo.InvariantCulture, out var parent) ? parent : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Starts the helper and reads its frame. On timeout or cancellation the helper is told to stop everything by closing
    /// its standard input, and it's reaped in the background rather than killed, since killing it would orphan whatever
    /// Azure CLI left running.
    /// </summary>
    internal static async Task<AzureCliOutput> RunAsync(string azurePath, AzureCliHelperLauncher launcher, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var nonce = RandomNumberGenerator.GetBytes(AzureCliHelperFrame.NonceLength);
        var info = CreateStartInfo(azurePath, launcher, nonce);
        info.InheritedHandles = [];
        using var discarded = File.OpenHandle("/dev/null", FileMode.Open, FileAccess.Write);
        info.StandardErrorHandle = discarded;

        var process = new Process { StartInfo = info };
        try
        {
            process.Start();
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException)
        {
            process.Dispose();
            throw new AdoFailureException(AdoFailure.CliFailed);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            var result = await AzureCliHelperFrame.ReadAsync(process.StandardOutput.BaseStream, nonce, limit.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            process.Dispose();
            return result;
        }
        catch (Exception error) when (error is OperationCanceledException or AdoFailureException or IOException)
        {
            Abandon(process);
            cancellationToken.ThrowIfCancellationRequested();
            throw new AdoFailureException(AdoFailure.CliFailed);
        }
    }

    /// <summary>How the helper is started: its standard input is the lifeline and its standard output carries the frame.</summary>
    internal static ProcessStartInfo CreateStartInfo(string azurePath, AzureCliHelperLauncher launcher, byte[] nonce)
    {
        var info = new ProcessStartInfo(launcher.FileName)
        {
            WorkingDirectory = "/",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StartDetached = true,
        };
        foreach (var argument in launcher.Arguments)
            info.ArgumentList.Add(argument);
        info.ArgumentList.Add(Argument);
        info.ArgumentList.Add(Convert.ToHexString(nonce));
        info.ArgumentList.Add(azurePath);
        return info;
    }

    private static void Abandon(Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The helper already exited.
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await process.StandardOutput.BaseStream.CopyToAsync(Stream.Null).ConfigureAwait(false);
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            catch (IOException)
            {
            }
            finally
            {
                process.Dispose();
            }
        });
    }
}
