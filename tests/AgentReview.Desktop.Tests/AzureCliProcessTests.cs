using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using AgentReview.Core;
using AgentReview.Core.AzureDevOps;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace AgentReview.Desktop.Tests;

/// <summary>
/// Runs fake Azure CLI commands for real. On Linux they run through the helper, hosted by this output's copy of the app.
/// Every process a test checks is pinned by a handle (Windows) or pidfd (Linux) while it's known to be alive, and is only
/// ever signaled through that pin.
/// </summary>
[TestClass]
public sealed class AzureCliProcessTests
{
    private const string Sentinel = "SENTINEL-143-5c1f";

    private static readonly string s_dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
        OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));

    private static readonly AzureCliHelperLauncher s_helper = new(s_dotnet, ["exec", typeof(Program).Assembly.Location]);

    public TestContext TestContext { get; set; } = null!;

    private string _directory = null!;
    private readonly List<Pinned> _pinned = [];

    [TestInitialize]
    public void CreateDirectory() => _directory = Directory.CreateTempSubdirectory("az-run-").FullName;

    [TestCleanup]
    public void CleanUp()
    {
        foreach (var pinned in _pinned)
        {
            pinned.Kill();
            pinned.Dispose();
        }

        // A failing run can leave recorded processes behind; on Linux each record carries a start time, so it pins safely.
        if (OperatingSystem.IsLinux())
        {
            foreach (var line in Directory.EnumerateFiles(_directory).SelectMany(File.ReadLines))
            {
                if (Regex.IsMatch(line, @"^\d+ \d+$"))
                {
                    using var pinned = Pinned.TryPin(line);
                    pinned?.Kill();
                }
            }
        }

        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static string TokenJson(string token) => $$"""{"accessToken":"{{token}}","expires_on":1900000000,"tenant":"t"}""";

    private static string Jwt(string secret) => $"e30.eyJ0aWQiOiJ0Iiwib2lkIjoiYSJ9.{secret}";

    private string FakeName => OperatingSystem.IsWindows() ? "az.cmd" : "az";

    private string Recorder => Path.Combine(_directory, "record.sh");

    private AzureCliCommand Fake(string body)
    {
        var path = Path.Combine(_directory, FakeName);
        File.WriteAllText(path, body);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            // Appends a process's ID and start time, which together identify it even if the ID is reused.
            File.WriteAllText(Recorder, "#!/bin/sh\necho \"$1 $(cut -d' ' -f22 /proc/$1/stat)\" >> \"$2\"\n");
            File.SetUnixFileMode(Recorder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return AzureCliCommand.Resolve(_directory, ".CMD", OperatingSystem.IsWindows(), [])
            ?? throw new AssertFailedException("The fake Azure CLI wasn't found.");
    }

    private Task<AzureCliOutput> RunAsync(AzureCliCommand command, TimeSpan timeout, CancellationToken cancellationToken) =>
        command.RunAsync(timeout, cancellationToken, s_helper);

    /// <summary>A shell line that starts a background child which records itself and sleeps, holding the fake's output.</summary>
    private string SleepingChild(string record, string prefix = "") => OperatingSystem.IsWindows()
        ? $"@start \"\" /b powershell -NoProfile -NonInteractive -Command \"$PID | Out-File -Encoding ascii '{record}.tmp'; Move-Item '{record}.tmp' '{record}'; Start-Sleep 120\"\r\n"
        : $"{prefix}sh -c '\"$0\" $$ \"$1.tmp\"; mv \"$1.tmp\" \"$1\"; exec sleep 120' '{Recorder}' '{record}' &\n";

    [TestMethod]
    public async Task TheCommandRunsWithFixedArgumentsInTheSystemDirectory()
    {
        var record = Path.Combine(_directory, "record.txt");
        var token = Jwt(Sentinel);
        var command = Fake(OperatingSystem.IsWindows()
            ? $"@echo %*> \"{record}\"\r\n@cd>> \"{record}\"\r\n@echo {TokenJson(token)}\r\n@echo {Sentinel} 1>&2\r\n"
            : $"#!/bin/sh\necho \"$@\" > '{record}'\npwd >> '{record}'\necho '{TokenJson(token)}'\necho {Sentinel} >&2\n");

        var acquired = await new AzureCliTokenSource(cancel => RunAsync(command, TimeSpan.FromSeconds(60), cancel))
            .AcquireAsync(TestContext.CancellationToken);

        var lines = File.ReadAllLines(record);
        Assert.AreEqual(string.Join(' ', AzureCliCommand.Arguments), lines[0].Trim());
        Assert.AreEqual(OperatingSystem.IsWindows() ? Environment.SystemDirectory : "/", lines[1].Trim(), ignoreCase: true);
        Assert.AreEqual(token, acquired.Value);
        Assert.IsNotNull(acquired.IdentityKey);
        Assert.IsFalse(OutputChannels.Shared.Channels.SelectMany(channel => channel.Lines).Any(line => line.Contains(Sentinel, StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow("1", "ERROR: Please run 'az login'", AdoFailure.NotSignedIn)]
    [DataRow("3", "ERROR: unrecognized failure", AdoFailure.CliFailed)]
    [DataRow("127", "sh: 1: az: not found", AdoFailure.CliFailed)]
    [DataRow("255", "ERROR: AADSTS700082: The refresh token has expired.", AdoFailure.Expired)]
    public async Task AFailingCommandLeavesNoTraceOfItsOutput(string exitCode, string errors, AdoFailure expected)
    {
        var command = Fake(OperatingSystem.IsWindows()
            ? $"@echo {Sentinel}\r\n@echo {errors} {Sentinel} 1>&2\r\n@exit /b {exitCode}\r\n"
            : $"#!/bin/sh\necho {Sentinel}\necho \"{errors} {Sentinel}\" >&2\nexit {exitCode}\n");

        var failure = await Assert.ThrowsExactlyAsync<AdoFailureException>(() =>
            new AzureCliTokenSource(cancel => RunAsync(command, TimeSpan.FromSeconds(60), cancel)).AcquireAsync(TestContext.CancellationToken));

        Assert.AreEqual(expected, failure.Failure);
        Assert.DoesNotContain(Sentinel, failure.ToString());
        Assert.IsFalse(OutputChannels.Shared.Channels.SelectMany(channel => channel.Lines).Any(line => line.Contains(Sentinel, StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task AMissingOrUnexecutableCommandIsReportedAsMissing()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows decides executability by extension, which resolution already checks.");
            return;
        }

        var command = Fake("#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(command.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        Assert.AreEqual(AdoFailure.CliMissing, (await Assert.ThrowsExactlyAsync<AdoFailureException>(() =>
            RunAsync(command, TimeSpan.FromSeconds(60), TestContext.CancellationToken))).Failure);
        File.Delete(command.Path);
        Assert.AreEqual(AdoFailure.CliMissing, (await Assert.ThrowsExactlyAsync<AdoFailureException>(() =>
            RunAsync(command, TimeSpan.FromSeconds(60), TestContext.CancellationToken))).Failure);
    }

    [TestMethod]
    public async Task ALeftoverChildHoldingTheOutputDoesntHoldUpTheResult()
    {
        var childRecord = Path.Combine(_directory, "child");
        var go = Path.Combine(_directory, "go");
        var token = Jwt(Sentinel);
        var command = Fake(OperatingSystem.IsWindows()
            ? SleepingChild(childRecord)
                + $"@powershell -NoProfile -NonInteractive -Command \"while (!(Test-Path '{go}')) {{ Start-Sleep -Milliseconds 50 }}\"\r\n"
                + $"@echo {TokenJson(token)}\r\n"
            : $"#!/bin/sh\n{SleepingChild(childRecord)}while [ ! -e '{go}' ]; do sleep 0.05; done\necho '{TokenJson(token)}'\n");

        var run = RunAsync(command, TimeSpan.FromSeconds(120), TestContext.CancellationToken);
        var child = await PinAsync(childRecord, run);
        Assert.IsNotNull(child, "The fake ended before starting its child.");
        File.WriteAllText(go, "");
        var started = Stopwatch.StartNew();
        var output = await run;

        Assert.IsLessThan(TimeSpan.FromSeconds(30), started.Elapsed, "The leftover child held up the result.");
        Assert.AreEqual(0, output.ExitCode);
        Assert.AreEqual(token, AzureCliTokenSource.Parse(output.StandardOutput).Value);
        Assert.IsTrue(child.WaitForExit(TimeSpan.FromSeconds(10)), "The leftover child is still running.");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TimingOutOrCancelingStopsTheWholeProcessTree(bool cancel)
    {
        var childRecord = Path.Combine(_directory, "child");
        var detachedRecord = Path.Combine(_directory, "detached");
        var command = Fake(OperatingSystem.IsWindows()
            ? SleepingChild(childRecord) + "@powershell -NoProfile -NonInteractive -Command \"Start-Sleep 120\"\r\n"
            : $"#!/bin/sh\n{SleepingChild(detachedRecord, "setsid ")}{SleepingChild(childRecord)}wait\n");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        // A slow machine can time out before the fake starts its child; that run proves nothing about the tree, so the
        // timeout grows until the child is seen.
        Task run = Task.CompletedTask;
        Pinned? child = null;
        foreach (var timeout in cancel ? [TimeSpan.FromMinutes(5)] : new[] { 10, 30, 90 }.Select(seconds => TimeSpan.FromSeconds(seconds)))
        {
            File.Delete(childRecord);
            File.Delete(detachedRecord);
            run = RunAsync(command, timeout, cancellation.Token);
            child = await PinAsync(childRecord, run);
            if (child is not null)
                break;
            Assert.IsFalse(cancel, "The fake ended before starting its child.");
            Assert.AreEqual(AdoFailure.CliFailed, (await Assert.ThrowsExactlyAsync<AdoFailureException>(() => run)).Failure);
        }

        Assert.IsNotNull(child, "The fake never started its child before timing out.");
        var detached = OperatingSystem.IsWindows() ? null : await PinAsync(detachedRecord, run);
        Assert.IsTrue(OperatingSystem.IsWindows() || detached is not null, "The detached child wasn't seen.");
        if (cancel)
        {
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => run);
        }
        else
        {
            Assert.AreEqual(AdoFailure.CliFailed, (await Assert.ThrowsExactlyAsync<AdoFailureException>(() => run)).Failure);
        }

        Assert.IsTrue(child.WaitForExit(TimeSpan.FromSeconds(15)), "The child process is still running.");
        Assert.IsTrue(detached?.WaitForExit(TimeSpan.FromSeconds(15)) ?? true, "The detached child is still running.");
    }

    [TestMethod]
    [DataRow("exit 255", 255)]
    [DataRow("kill -TERM $$", 143)]
    public async Task AzureCliExitsAreReportedLikeProcessExitCodes(string ending, int expected)
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("The exit status wrapper runs only on Linux.");
        var command = Fake($"#!/bin/sh\necho {Sentinel}\n{ending}\n");

        var output = await RunAsync(command, TimeSpan.FromSeconds(60), TestContext.CancellationToken);

        Assert.AreEqual(expected, output.ExitCode);
    }

    [TestMethod]
    public async Task AzureCliAndItsChildrenNeverGetTheStatusDescriptor()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("The exit status wrapper runs only on Linux.");
        var token = Jwt(Sentinel);
        var childRecord = Path.Combine(_directory, "child");
        var command = Fake($"""
            #!/bin/sh
            ls /proc/$$/fd > '{_directory}/az-fds'
            readlink /proc/$$/fd/0 > '{_directory}/az-stdin'
            sh -c 'ls /proc/$$/fd > "$0"; "$1" $$ "$2"; exec sleep 120' '{_directory}/child-fds' '{Recorder}' '{childRecord}' &
            while [ ! -s '{childRecord}' ]; do sleep 0.05; done
            echo 0 >&3 2>/dev/null
            echo '{TokenJson(token)}'
            exit 0

            """);

        var output = await RunAsync(command, TimeSpan.FromSeconds(60), TestContext.CancellationToken);

        Assert.AreEqual(0, output.ExitCode, "Writing to descriptor 3 couldn't change the reported status.");
        Assert.AreEqual(token, AzureCliTokenSource.Parse(output.StandardOutput).Value);
        Assert.DoesNotContain("3", File.ReadAllLines(Path.Combine(_directory, "az-fds")));
        Assert.DoesNotContain("3", File.ReadAllLines(Path.Combine(_directory, "child-fds")));
        Assert.AreEqual("/dev/null", File.ReadAllText(Path.Combine(_directory, "az-stdin")).Trim());
        Assert.IsEmpty(Survivors(childRecord), "The child holding standard output is still running.");
    }

    [TestMethod]
    public async Task DetachedAndForkingDescendantsAreAllStopped()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Descendants are adopted by the helper only on Linux.");
        var token = Jwt(Sentinel);
        var record = Path.Combine(_directory, "descendants");
        const string Child = "\"\\\"\\$0\\\" \\$\\$ \\\"\\$1\\\"; exec sleep 120\" \"$0\" \"$1\"";
        var command = Fake($$"""
            #!/bin/sh
            R='{{Recorder}}'; F='{{record}}'
            setsid sh -c '"$0" $$ "$1"; exec sleep 120' "$R" "$F" &
            (sh -c '"$0" $$ "$1"; exec sleep 120' "$R" "$F" &)
            sh -c 'sh -c {{Child}} & "$0" $$ "$1"; exec sleep 120' "$R" "$F" &
            sh -c 'i=0; "$0" $$ "$1"; while [ $i -lt 20 ]; do sh -c {{Child}} & i=$((i+1)); sleep 0.02; done; exec sleep 120' "$R" "$F" &
            i=0; while [ "$(cat "$F" 2>/dev/null | wc -l)" -lt 6 ] && [ $i -lt 600 ]; do sleep 0.05; i=$((i+1)); done
            echo '{{TokenJson(token)}}'

            """);

        var output = await RunAsync(command, TimeSpan.FromSeconds(60), TestContext.CancellationToken);

        Assert.AreEqual(token, AzureCliTokenSource.Parse(output.StandardOutput).Value);
        Assert.IsGreaterThanOrEqualTo(6, File.ReadAllLines(record).Length, "Not every kind of descendant started.");
        Assert.IsEmpty(Survivors(record), "Some descendants are still running.");
    }

    [TestMethod]
    public void AProcessDirectoryNeverSignalsAfterItsProcessIsReaped()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Process directories exist only on Linux.");
        var calls = LinuxProcessCalls.Instance;
        using var sleeper = Process.Start("sleep", "120");
        using var directory = calls.OpenProcess(sleeper.Id, out _);
        Assert.IsNotNull(directory);
        Assert.AreEqual(0, calls.Signal(directory, 0));
        Assert.AreEqual(Environment.ProcessId, calls.ParentOf(directory));

        sleeper.Kill();
        sleeper.WaitForExit();

        Assert.AreEqual(LinuxProcessCalls.NoSuchProcess, calls.Signal(directory, LinuxProcessCalls.Kill));
        Assert.IsNull(calls.ParentOf(directory));
    }

    private const string ReuseDirectory = "AGENTREVIEW_TEST_PID_REUSE_DIR";

    [TestMethod]
    public async Task AProcessDirectoryIgnoresAProcessThatReusedItsId()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/unshare"))
            Assert.Inconclusive("Process IDs can only be safely reused inside a disposable Linux PID namespace.");
        // The ID is only ever reused inside a new PID namespace, never on the host, and the namespace dies with unshare.
        var (exitCode, started) = await RunNestedAsync("/usr/bin/unshare",
            ["--user", "--map-root-user", "--pid", "--fork", "--mount-proc", "--kill-child", s_dotnet],
            nameof(ReusedIdFixture), ReuseDirectory, TimeSpan.FromMinutes(3));
        var result = Path.Combine(_directory, "result");
        if (!started)
            Assert.Inconclusive($"A disposable PID namespace couldn't be created (unshare exited {exitCode}).");
        Assert.IsTrue(File.Exists(result), "The fixture didn't finish.");
        var outcome = File.ReadAllText(result);
        if (outcome == "not-reused")
            Assert.Inconclusive("The kernel didn't hand out the reaped process ID again.");
        Assert.AreEqual("ok", outcome);
    }

    [TestMethod]
    public void ReusedIdFixture()
    {
        if (Environment.GetEnvironmentVariable(ReuseDirectory) is not { } directory)
        {
            Assert.Inconclusive("Runs only inside AProcessDirectoryIgnoresAProcessThatReusedItsId.");
            return;
        }

        File.WriteAllText(Path.Combine(directory, "started"), "");
        var calls = LinuxProcessCalls.Instance;
        using var first = Process.Start("sleep", "120");
        using var stale = calls.OpenProcess(first.Id, out _)!;
        first.Kill();
        first.WaitForExit();
        File.WriteAllText("/proc/sys/kernel/ns_last_pid", (first.Id - 1).ToString(CultureInfo.InvariantCulture));
        using var second = Process.Start("sleep", "120");
        try
        {
            if (second.Id != first.Id)
            {
                File.WriteAllText(Path.Combine(directory, "result"), "not-reused");
                return;
            }

            using var current = calls.OpenProcess(second.Id, out _)!;
            var signaled = calls.Signal(stale, LinuxProcessCalls.Kill);
            var parent = calls.ParentOf(stale);
            var alive = calls.Signal(current, 0) == 0 && !second.WaitForExit(200);
            File.WriteAllText(Path.Combine(directory, "result"),
                signaled == LinuxProcessCalls.NoSuchProcess && parent is null && alive ? "ok" : $"signal {signaled}, parent {parent}, alive {alive}");
        }
        finally
        {
            second.Kill();
        }
    }

    private const string CrashDirectory = "AGENTREVIEW_TEST_HOST_CRASH_DIR";

    [TestMethod]
    public async Task KillingTheAppStopsEverythingAzureCliStarted()
    {
        var host = Path.Combine(_directory, "host");
        var record = Path.Combine(_directory, "processes");
        var nested = RunNestedAsync(s_dotnet, [], nameof(HostCrashFixture), CrashDirectory, TimeSpan.FromMinutes(3));

        // On Linux: the helper, the wrapper shell, Azure CLI, a detached child and a grandchild. On Windows: a child.
        var expected = OperatingSystem.IsWindows() ? 1 : 5;
        var started = Stopwatch.StartNew();
        while (!(File.Exists(host) && File.Exists(record) && File.ReadAllLines(record).Length >= expected))
        {
            Assert.IsLessThan(TimeSpan.FromSeconds(120), started.Elapsed, "The fixture never started everything.");
            Assert.IsFalse(nested.IsCompleted, "The fixture ended early.");
            await Task.Delay(100, TestContext.CancellationToken);
        }

        var app = Pinned.TryPin(File.ReadAllText(host).Trim());
        var processes = File.ReadAllLines(record).Select(line => Pinned.TryPin(line)).ToList();
        _pinned.AddRange(processes.Prepend(app).OfType<Pinned>());
        Assert.IsTrue(app is not null && processes.All(process => process is not null), "A process ended before it was pinned.");
        app.Kill();

        foreach (var process in processes)
            Assert.IsTrue(process!.WaitForExit(TimeSpan.FromSeconds(15)), "A process outlived the app.");
        await nested;
    }

    [TestMethod]
    public async Task HostCrashFixture()
    {
        if (Environment.GetEnvironmentVariable(CrashDirectory) is not { } directory)
        {
            Assert.Inconclusive("Runs only inside KillingTheAppStopsEverythingAzureCliStarted.");
            return;
        }

        _directory = directory;
        var record = Path.Combine(directory, "processes");
        var command = Fake(OperatingSystem.IsWindows()
            ? SleepingChild(record) + "@powershell -NoProfile -NonInteractive -Command \"Start-Sleep 300\"\r\n"
            : $"""
                #!/bin/sh
                R='{Recorder}'; F='{record}.tmp'
                "$R" $(cut -d' ' -f4 /proc/$PPID/stat) "$F"
                "$R" $PPID "$F"
                "$R" $$ "$F"
                setsid sh -c '"$0" $$ "$1"; exec sleep 300' "$R" "$F" &
                sh -c 'sh -c "\"\$0\" \$\$ \"\$1\"; exec sleep 300" "$0" "$1" & wait' "$R" "$F" &
                while [ "$(wc -l < "$F")" -lt 5 ]; do sleep 0.05; done
                mv "$F" '{record}'
                exec sleep 300

                """);
        var host = $"{Environment.ProcessId} {(OperatingSystem.IsWindows() ? "" : Pinned.StartTime(Environment.ProcessId))}";
        File.WriteAllText(Path.Combine(directory, "host.tmp"), host);
        File.Move(Path.Combine(directory, "host.tmp"), Path.Combine(directory, "host"));
        await RunAsync(command, TimeSpan.FromMinutes(5), TestContext.CancellationToken);
    }
    /// <summary>Runs one fixture of this assembly in a separate test host, optionally inside another command.</summary>
    private async Task<(int ExitCode, bool Started)> RunNestedAsync(string fileName, string[] prefix, string fixture, string variable, TimeSpan limit)
    {
        var info = new ProcessStartInfo(fileName) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in prefix)
            info.ArgumentList.Add(argument);
        foreach (var argument in new[] { "test", typeof(AzureCliProcessTests).Assembly.Location, "--filter", $"FullyQualifiedName~{nameof(AzureCliProcessTests)}.{fixture}" })
            info.ArgumentList.Add(argument);
        info.Environment[variable] = _directory;
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.CancellationToken);
        var errors = process.StandardError.ReadToEndAsync(TestContext.CancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(limit);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // This is the test's own child, so it's still safe to stop by its handle.
            process.Kill(entireProcessTree: false);
            throw;
        }

        await Task.WhenAll(output, errors);
        return (process.ExitCode, File.Exists(Path.Combine(_directory, "started")));
    }

    private async Task<Pinned?> PinAsync(string record, Task run)
    {
        var started = Stopwatch.StartNew();
        while (true)
        {
            Assert.IsLessThan(TimeSpan.FromSeconds(120), started.Elapsed, "The fake never started its child.");
            if (run.IsCompleted)
                return null;
            string? line = null;
            try
            {
                if (File.Exists(record))
                    line = File.ReadAllText(record).Trim();
            }
            // Something such as a virus scanner can still have the new file open.
            catch (IOException)
            {
            }

            if (line is { Length: > 0 } && Pinned.TryPin(line) is { } pinned)
            {
                _pinned.Add(pinned);
                return pinned;
            }

            await Task.Delay(50, TestContext.CancellationToken);
        }
    }

    /// <summary>The recorded processes that are still running, checked by ID and start time without signaling anything.</summary>
    private static List<string> Survivors(string record)
    {
        var deadline = Stopwatch.StartNew();
        List<string> alive;
        do
        {
            alive = [.. File.ReadAllLines(record).Where(line => Pinned.StartTime(int.Parse(line.Split(' ')[0], CultureInfo.InvariantCulture)) == line.Split(' ')[1])];
            if (alive.Count == 0)
                break;
            Thread.Sleep(100);
        }
        while (deadline.Elapsed < TimeSpan.FromSeconds(10));

        foreach (var line in alive)
        {
            using var pinned = Pinned.TryPin(line);
            pinned?.Kill();
        }

        return alive;
    }

    private sealed class Pinned : IDisposable
    {
        [DllImport("libc", SetLastError = true)]
        private static safe extern nint syscall(nint number, nint pid, nint flags, nint unused4, nint unused5);

        [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
        private static safe extern nint pidfd_send_signal(nint number, SafeFileHandle pidfd, nint signal, nint info, nint flags);

        [DllImport("libc", SetLastError = true)]
        private static safe extern int poll([In, Out] LinuxProcessCalls.PollDescriptor[] descriptors, nuint count, int timeout);

        private readonly Process? _process;
        private readonly SafeFileHandle? _pidfd;

        private Pinned(Process process) => _process = process;

        private Pinned(SafeFileHandle pidfd) => _pidfd = pidfd;

        /// <summary>Pins the process a record line names, or returns null if it's gone or its ID now names another process.</summary>
        public static Pinned? TryPin(string line)
        {
            var parts = line.Split(' ');
            var pid = int.Parse(parts[0], CultureInfo.InvariantCulture);
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    return new(Process.GetProcessById(pid));
                }
                catch (ArgumentException)
                {
                    return null;
                }
            }

            var descriptor = (int)syscall(434, pid, 0, 0, 0);
            if (descriptor < 0)
                return null;
            var pinned = new Pinned(new SafeFileHandle(descriptor, ownsHandle: true));
            // The start time is read after the pidfd is open, so a match proves the pidfd holds the recorded process.
            if (StartTime(pid) == parts[1] && pinned.IsAlive)
                return pinned;
            pinned.Dispose();
            return null;
        }

        public static string? StartTime(int pid)
        {
            try
            {
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                return stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[19];
            }
            catch (IOException)
            {
                return null;
            }
        }

        private bool IsAlive => _process is not null
            ? !_process.HasExited
            : poll([new() { Descriptor = (int)_pidfd!.DangerousGetHandle(), Events = 1 }], 1, 0) == 0;

        public bool WaitForExit(TimeSpan timeout)
        {
            if (_process is not null)
                return _process.WaitForExit(timeout);
            var deadline = Stopwatch.StartNew();
            while (IsAlive)
            {
                if (deadline.Elapsed > timeout)
                    return false;
                Thread.Sleep(50);
            }

            return true;
        }

        public void Kill()
        {
            if (!IsAlive)
                return;
            if (_process is not null)
            {
                try
                {
                    _process.Kill();
                }
                catch (InvalidOperationException)
                {
                }
            }
            else
            {
                pidfd_send_signal(424, _pidfd!, LinuxProcessCalls.Kill, 0, 0);
            }
        }

        public void Dispose()
        {
            _process?.Dispose();
            _pidfd?.Dispose();
        }
    }
}
