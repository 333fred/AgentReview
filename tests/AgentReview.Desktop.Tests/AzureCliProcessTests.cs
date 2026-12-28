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

    private static readonly string s_app = Path.Combine(AppContext.BaseDirectory, "AgentReview.Desktop.dll");

    // The production resolver, given this test output's copy of the app (test-supplied inputs, not this process's own).
    private static readonly AzureCliHelperLauncher s_helper =
        AzureCliHelperLauncher.For(s_dotnet, "AgentReview.Desktop", s_app, OperatingSystem.IsWindows())
        ?? throw new InvalidOperationException("The app's DLL isn't runnable by the dotnet host.");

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
        ? $"@start \"\" /b powershell -NoProfile -NonInteractive -Command \"('{{0}} {{1}}' -f $PID, (Get-Process -Id $PID).StartTime.ToFileTimeUtc()) | Out-File -Encoding ascii '{record}.tmp'; Move-Item '{record}.tmp' '{record}'; Start-Sleep 120\"\r\n"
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
    public async Task TheAppRunByTheDotnetHostRunsItsHelperThroughTheDotnetHost()
    {
        // The app's own runtime configuration turns startup hooks off, so a copy that allows them is passed explicitly.
        // The app still sees its own DLL, so it picks its launcher exactly as it would when run as `dotnet <dll>`.
        var configuration = Path.Combine(_directory, "hooks.runtimeconfig.json");
        const string HooksOff = "\"System.StartupHookProvider.IsSupported\": false";
        var original = File.ReadAllText(Path.ChangeExtension(s_app, ".runtimeconfig.json"));
        Assert.Contains(HooksOff, original);
        File.WriteAllText(configuration, original.Replace(HooksOff, "\"System.StartupHookProvider.IsSupported\": true", StringComparison.Ordinal));
        var report = Path.Combine(_directory, "launcher");
        var info = new ProcessStartInfo(s_dotnet) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "exec", "--runtimeconfig", configuration, s_app })
            info.ArgumentList.Add(argument);
        info.Environment["DOTNET_STARTUP_HOOKS"] = typeof(StartupHook).Assembly.Location;
        info.Environment[StartupHook.ReportVariable] = report;

        using (var app = Process.Start(info)!)
        {
            var output = app.StandardOutput.ReadToEndAsync(TestContext.CancellationToken);
            var errors = app.StandardError.ReadToEndAsync(TestContext.CancellationToken);
            try
            {
                await app.WaitForExitAsync(TestContext.CancellationToken).WaitAsync(TimeSpan.FromSeconds(60), TestContext.CancellationToken);
            }
            catch (TimeoutException)
            {
                // The test's own child, still unreaped, so its handle can't name another process.
                app.Kill();
                throw;
            }

            Assert.AreEqual(0, app.ExitCode, await errors + await output);
        }

        var chosen = File.ReadAllLines(report);
        Assert.HasCount(3, chosen, "The app didn't choose the dotnet host.");
        Assert.AreEqual("dotnet", Path.GetFileNameWithoutExtension(chosen[0]));
        Assert.AreEqual("exec", chosen[1]);
        Assert.AreEqual(s_app, chosen[2], ignoreCase: OperatingSystem.IsWindows());
        if (!OperatingSystem.IsLinux())
            return;

        // The launcher the app chose really runs Azure CLI through its helper.
        var token = Jwt(Sentinel);
        var command = Fake($"#!/bin/sh\necho '{TokenJson(token)}'\n");
        var result = await command.RunAsync(TimeSpan.FromSeconds(60), TestContext.CancellationToken, new(chosen[0], [.. chosen[1..]]));
        Assert.AreEqual(token, AzureCliTokenSource.Parse(result.StandardOutput).Value);
    }

    [TestMethod]
    public async Task TheAppsOwnExecutableRunsTheHelper()
    {
        var apphost = Path.Combine(AppContext.BaseDirectory, "AgentReview.Desktop");
        if (!OperatingSystem.IsLinux() || !File.Exists(apphost))
        {
            Assert.Inconclusive("Needs a Linux build of the app's own executable.");
            return;
        }

        var launcher = AzureCliHelperLauncher.For(apphost, "AgentReview.Desktop", s_app, windows: false);
        Assert.IsNotNull(launcher);
        Assert.IsEmpty(launcher.Arguments);
        var token = Jwt(Sentinel);
        var command = Fake($"#!/bin/sh\necho '{TokenJson(token)}'\n");

        var result = await command.RunAsync(TimeSpan.FromSeconds(60), TestContext.CancellationToken, launcher);

        Assert.AreEqual(token, AzureCliTokenSource.Parse(result.StandardOutput).Value);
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
        {
            Assert.Inconclusive("The exit status wrapper runs only on Linux.");
            return;
        }

        var token = Jwt(Sentinel);
        var childRecord = Path.Combine(_directory, "child");
        var marker = Path.Combine(_directory, "inherited-marker");
        File.WriteAllText(Path.Combine(_directory, "token"), TokenJson(token));
        // Lists a process's descriptors and what each refers to. It runs as its own process because a shell redirecting
        // its own command's output briefly holds a saved copy of that output.
        var lister = Path.Combine(_directory, "list.sh");
        File.WriteAllText(lister, "#!/bin/sh\nfor f in /proc/$1/fd/*; do echo \"${f##*/} $(readlink \"$f\")\"; done > \"$2\"\n");
        File.SetUnixFileMode(lister, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // The fake immediately replaces its own shell with one that has no script open, so the descriptors it lists are
        // exactly the ones it inherited.
        var command = Fake($"""
            #!/bin/sh
            exec sh -c '
            D="$0"; R="$1"; L="$D/list.sh"
            "$L" $$ "$D/az-fds"
            "$L" $PPID "$D/wrapper-fds"
            H=$(cut -d" " -f4 /proc/$PPID/stat)
            "$L" $H "$D/helper-fds"
            sh -c "\"\$3\" \$\$ \"\$0\"; \"\$1\" \$\$ \"\$2\"; exec sleep 120" "$D/child-fds" "$R" "$D/child" "$L" &
            while [ ! -s "$D/child" ]; do sleep 0.05; done
            echo 0 >&3 2>/dev/null
            cat "$D/token"
            ' '{_directory}' '{Recorder}'

            """);

        // The helper is started as the app starts it, except that it's also handed a descriptor without close-on-exec.
        var nonce = new byte[AzureCliHelperFrame.NonceLength];
        Random.Shared.NextBytes(nonce);
        using var inherited = File.OpenHandle(marker, FileMode.CreateNew, FileAccess.Write);
        // A descriptor open on a directory too, since descriptors are easy to miss when listed by the type of their target.
        using var inheritedDirectory = LinuxProcessCalls.Instance.OpenProcess(Environment.ProcessId, out _)!;
        var directoryMarker = $"/proc/{Environment.ProcessId}";
        var info = AzureCliHelper.CreateStartInfo(command.Path, s_helper, nonce);
        info.InheritedHandles = [inherited, inheritedDirectory];
        using var helper = Process.Start(info)!;
        _pinned.Add(Pinned.TryPin($"{helper.Id} {Pinned.StartTime(helper.Id)}")!);
        var output = await AzureCliHelperFrame.ReadAsync(helper.StandardOutput.BaseStream, nonce, TestContext.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(60), TestContext.CancellationToken);
        helper.StandardInput.Close();
        await helper.WaitForExitAsync(TestContext.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.CancellationToken);

        Dictionary<string, string> Descriptors(string name) =>
            File.ReadAllLines(Path.Combine(_directory, name)).Select(line => line.Split(' ', 2)).ToDictionary(parts => parts[0], parts => parts[1]);
        var (azure, wrapper, child) = (Descriptors("az-fds"), Descriptors("wrapper-fds"), Descriptors("child-fds"));
        foreach (var expected in new[] { marker, directoryMarker })
        {
            var reached = Descriptors("helper-fds").Where(entry => entry.Value == expected).Select(entry => int.Parse(entry.Key, CultureInfo.InvariantCulture)).ToList();
            Assert.IsTrue(reached is [> 3], $"{expected} must reach the helper above descriptor 3, which the status pipe replaces, or this proves nothing: {string.Join(", ", Descriptors("helper-fds"))}");
        }

        Assert.AreEqual(0, output.ExitCode, "Writing to descriptor 3 couldn't change the reported status.");
        Assert.AreEqual(token, AzureCliTokenSource.Parse(output.StandardOutput).Value);
        CollectionAssert.AreEquivalent(new[] { "0", "1", "2" }, azure.Keys, string.Join(", ", azure));
        CollectionAssert.AreEquivalent(new[] { "0", "1", "2" }, child.Keys, string.Join(", ", child));
        Assert.AreEqual("/dev/null", azure["0"]);
        // While Azure CLI runs, the wrapper shell keeps the status pipe aside (dash moves it to a close-on-exec descriptor
        // to close 3 for Azure CLI); that pipe must be its only other descriptor, and nothing else it holds is inherited.
        var statusPipe = wrapper.Where(entry => entry.Key is not ("0" or "1" or "2")).ToList();
        Assert.HasCount(1, statusPipe, string.Join(", ", wrapper));
        Assert.StartsWith("pipe:", statusPipe[0].Value);
        Assert.DoesNotContain(statusPipe[0].Value, new[] { azure["0"], azure["1"], azure["2"] });
        Assert.DoesNotContain(marker, azure.Values.Concat(wrapper.Values).Concat(child.Values));
        Assert.DoesNotContain(directoryMarker, azure.Values.Concat(wrapper.Values).Concat(child.Values));
        Assert.IsEmpty(Survivors(childRecord), "The child holding standard output is still running.");
    }

    [TestMethod]
    public async Task DetachedDescendantsAreAllStopped()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Descendants are adopted by the helper only on Linux.");
        var token = Jwt(Sentinel);
        var record = Path.Combine(_directory, "descendants");
        // Four sleepers: one in its own session, one orphaned by a double fork, and a parent that outlives its child's start.
        const string Child = "\"\\\"\\$0\\\" \\$\\$ \\\"\\$1\\\"; exec sleep 120\" \"$0\" \"$1\"";
        var command = Fake($$"""
            #!/bin/sh
            R='{{Recorder}}'; F='{{record}}'
            setsid sh -c '"$0" $$ "$1"; exec sleep 120' "$R" "$F" &
            (sh -c '"$0" $$ "$1"; exec sleep 120' "$R" "$F" &)
            sh -c 'sh -c {{Child}} & "$0" $$ "$1"; exec sleep 120' "$R" "$F" &
            i=0; while [ "$(cat "$F" 2>/dev/null | wc -l)" -lt 4 ] && [ $i -lt 600 ]; do sleep 0.05; i=$((i+1)); done
            echo '{{TokenJson(token)}}'

            """);

        var output = await RunAsync(command, TimeSpan.FromSeconds(60), TestContext.CancellationToken);

        Assert.AreEqual(token, AzureCliTokenSource.Parse(output.StandardOutput).Value);
        Assert.HasCount(4, File.ReadAllLines(record), "Not every kind of descendant started.");
        Assert.IsEmpty(Survivors(record), "Some descendants are still running.");
    }

    [TestMethod]
    public async Task ADescendantForkingWhileItsStoppedIsStoppedWithItsChildren()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Descendants are adopted by the helper only on Linux.");
            return;
        }

        // The helper's cleanup runs inside a separate, disposable test host, which becomes the subreaper.
        var (exitCode, _) = await RunNestedAsync(s_dotnet, [], nameof(ForkDuringCleanupFixture), ForkDirectory, TimeSpan.FromMinutes(3));
        var record = Path.Combine(_directory, "descendants");

        Assert.AreEqual("ok", File.Exists(Path.Combine(_directory, "result")) ? File.ReadAllText(Path.Combine(_directory, "result")) : $"exit {exitCode}");
        Assert.HasCount(2, File.ReadAllLines(record), "The forker didn't start its child during cleanup.");
        Assert.IsEmpty(Survivors(record), "The forker or its child is still running.");
    }

    private const string ForkDirectory = "AGENTREVIEW_TEST_FORK_DIR";

    [TestMethod]
    public void ForkDuringCleanupFixture()
    {
        if (Environment.GetEnvironmentVariable(ForkDirectory) is not { } directory)
        {
            Assert.Inconclusive("Runs only inside ADescendantForkingWhileItsStoppedIsStoppedWithItsChildren.");
            return;
        }

        var token = Jwt(Sentinel);
        var record = Path.Combine(directory, "descendants");
        var gate = Path.Combine(directory, "stopping");
        // Two processes: a forker left behind by Azure CLI, which starts one child only once cleanup is about to stop it.
        var command = Fake($$"""
            #!/bin/sh
            R='{{Recorder}}'; F='{{record}}'; G='{{gate}}'
            sh -c '"$0" $$ "$1"; i=0; while [ ! -e "$2" ] && [ $i -lt 3000 ]; do sleep 0.01; i=$((i+1)); done
                sh -c "\"\$0\" \$\$ \"\$1\"; exec sleep 120" "$0" "$1" & exec sleep 120' "$R" "$F" "$G" &
            while [ ! -s "$F" ]; do sleep 0.05; done
            echo '{{TokenJson(token)}}'

            """);
        var nonce = new byte[AzureCliHelperFrame.NonceLength];
        var lifeline = LinuxProcessCalls.Pipe();
        byte[] frame;
        try
        {
            frame = AzureCliHelper.Execute(nonce, command.Path, new ForkOnStopCalls(record, gate), lifeline.Read);
        }
        finally
        {
            LinuxProcessCalls.Close(lifeline.Read);
            LinuxProcessCalls.Close(lifeline.Write);
        }

        var output = AzureCliHelperFrame.ReadAsync(new MemoryStream(frame), nonce, TestContext.CancellationToken).GetAwaiter().GetResult();
        File.WriteAllText(Path.Combine(directory, "result"),
            File.Exists(gate) && AzureCliTokenSource.Parse(output.StandardOutput).Value == token ? "ok" : "cleanup never reached the forker");
    }

    /// <summary>
    /// The real calls, except that when cleanup is about to stop the recorded forker, it first lets the forker start a
    /// child and waits until that child has recorded itself, so the fork certainly happens during cleanup.
    /// </summary>
    private sealed class ForkOnStopCalls(string record, string gate) : LinuxProcessCalls
    {
        private bool _released;

        internal override int Signal(SafeFileHandle process, int signal)
        {
            if (!_released && signal == Kill && File.ReadAllLines(record) is [var forker, ..]
                && new FileInfo($"/proc/self/fd/{process.DangerousGetHandle()}").LinkTarget == $"/proc/{forker.Split(' ')[0]}")
            {
                _released = true;
                File.WriteAllText(gate, "");
                var waited = Stopwatch.StartNew();
                while (File.ReadAllLines(record).Length < 2 && waited.Elapsed < TimeSpan.FromSeconds(3))
                    Thread.Sleep(10);
            }

            return base.Signal(process, signal);
        }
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
        var host = $"{Environment.ProcessId} {Pinned.StartTime(Environment.ProcessId)}";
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
                Process process;
                try
                {
                    process = Process.GetProcessById(pid);
                }
                catch (ArgumentException)
                {
                    return null;
                }

                // Opening the handle keeps it for every later check, wait and kill; the start time is read through it, so a
                // match proves the handle holds the recorded process rather than one that reused its ID.
                try
                {
                    _ = process.SafeHandle;
                    if (process.StartTime.ToFileTimeUtc().ToString(CultureInfo.InvariantCulture) == parts[1] && !process.HasExited)
                        return new(process);
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }

                process.Dispose();
                return null;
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
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    return process.StartTime.ToFileTimeUtc().ToString(CultureInfo.InvariantCulture);
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    return null;
                }
            }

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
