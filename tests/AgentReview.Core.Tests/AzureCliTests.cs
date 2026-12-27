using System.Diagnostics;
using AgentReview.Core.AzureDevOps;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Core.Tests;

[TestClass]
public sealed class AzureCliTests
{
    private const string Sentinel = "SENTINEL-143-9a2e";

    public TestContext TestContext { get; set; } = null!;

    private string _directory = null!;

    [TestInitialize]
    public void CreateDirectory() => _directory = Directory.CreateTempSubdirectory("az-fake-").FullName;

    [TestCleanup]
    public void DeleteDirectory()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static string TokenJson(string token) => $$"""{"accessToken":"{{token}}","expires_on":1900000000,"tenant":"t"}""";

    [TestMethod]
    public void TheExpiryInEpochSecondsWinsOverLocalTime()
    {
        var token = AzureCliTokenSource.Parse("""{"accessToken":"a.b.c","expires_on":1900000000,"expiresOn":"2001-01-01 00:00:00.000000"}""");

        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1900000000), token.ExpiresOn);
    }

    [TestMethod]
    public void LocalTimeIsUsedWhenItsTheOnlyExpiry()
    {
        var token = AzureCliTokenSource.Parse("""{"accessToken":"a.b.c","expiresOn":"2030-06-01 08:30:00.000000"}""");

        Assert.AreEqual(new DateTimeOffset(new DateTime(2030, 6, 1, 8, 30, 0, DateTimeKind.Local)), token.ExpiresOn);
    }

    [TestMethod]
    [DataRow("not json " + Sentinel)]
    [DataRow("""{"expires_on":1900000000}""")]
    [DataRow("""{"accessToken":"","expires_on":1900000000}""")]
    [DataRow("""{"accessToken":"a.b.SENTINEL-143-9a2e"}""")]
    [DataRow("""{"accessToken":"a.b.SENTINEL-143-9a2e","expiresOn":"soon"}""")]
    public void UnreadableOutputIsAnInvalidResponse(string output)
    {
        var failure = Assert.ThrowsExactly<AdoFailureException>(() => AzureCliTokenSource.Parse(output));

        Assert.AreEqual(AdoFailure.InvalidResponse, failure.Failure);
        Assert.DoesNotContain(Sentinel, failure.ToString());
    }

    [TestMethod]
    public void TheAccountIsIdentifiedByItsTenantAndObjectClaims()
    {
        string? Identity(string? tenant, string? objectId, string secret) =>
            AzureCliTokenSource.Parse(TokenJson(AzureDevOpsClientTests.Jwt(tenant, objectId, secret))).IdentityKey;

        Assert.IsNotNull(Identity("t", "a", "1"));
        Assert.AreEqual(Identity("t", "a", "1"), Identity("t", "a", "2"));
        Assert.AreNotEqual(Identity("t", "a", "1"), Identity("t", "b", "1"));
        Assert.AreNotEqual(Identity("t", "a", "1"), Identity("u", "a", "1"));
        Assert.IsNull(Identity(null, null, "1"));
        Assert.IsNull(Identity("t", "", "1"));
        Assert.IsNull(AzureCliTokenSource.Parse(TokenJson("opaque")).IdentityKey);
        Assert.IsNull(AzureCliTokenSource.Parse(TokenJson("a.!!!.c")).IdentityKey);
    }

    [TestMethod]
    [DataRow("ERROR: Please run 'az login' to setup account.", AdoFailure.NotSignedIn)]
    [DataRow("ERROR: AADSTS50076: you must use multi-factor authentication. Run az login.", AdoFailure.NotSignedIn)]
    [DataRow("ERROR: AADSTS50079: enrollment required", AdoFailure.NotSignedIn)]
    [DataRow("ERROR: interaction_required", AdoFailure.NotSignedIn)]
    [DataRow("ERROR: AADSTS700082: The refresh token has expired. Please run 'az login'.", AdoFailure.Expired)]
    [DataRow("ERROR: AADSTS70043: token expired due to sign-in frequency. Please run 'az login'.", AdoFailure.Expired)]
    [DataRow("ERROR: something else broke", AdoFailure.CliFailed)]
    [DataRow("", AdoFailure.CliFailed)]
    public async Task FailuresAreClassifiedFromAzureCliErrors(string errors, AdoFailure expected)
    {
        var source = new AzureCliTokenSource(_ => Task.FromResult(new AzureCliOutput(1, Sentinel, errors + Sentinel)));

        var failure = await Assert.ThrowsExactlyAsync<AdoFailureException>(() => source.AcquireAsync(TestContext.CancellationToken));

        Assert.AreEqual(expected, failure.Failure);
        Assert.DoesNotContain(Sentinel, failure.ToString());
    }

    [TestMethod]
    public void TheTokenNeverAppearsInItsStringForm()
    {
        var token = AzureCliTokenSource.Parse(TokenJson("a.b." + Sentinel));

        Assert.DoesNotContain(Sentinel, $"{token} {new { token }}");
    }

    private string Fake(string directory, string name, string body)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, body);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private string FakeName => OperatingSystem.IsWindows() ? "az.cmd" : "az";

    private AzureCliCommand Resolve(string? pathVariable = null) =>
        AzureCliCommand.Resolve(pathVariable ?? _directory, ".COM;.EXE;.BAT;.CMD", OperatingSystem.IsWindows(), [])
        ?? throw new AssertFailedException("The fake Azure CLI wasn't found.");

    [TestMethod]
    [DoNotParallelize]
    public void OnlyFullyQualifiedPathEntriesAreSearched()
    {
        var planted = Path.Combine(_directory, "relative");
        Fake(planted, FakeName, "");
        Fake(_directory, FakeName, "");
        var installed = Path.Combine(_directory, "installed");
        Fake(installed, FakeName, "");
        var separator = OperatingSystem.IsWindows() ? ';' : ':';
        var previous = Environment.CurrentDirectory;
        Environment.CurrentDirectory = _directory;
        try
        {
            Assert.IsNull(AzureCliCommand.Resolve($"relative{separator}.{separator}", null, OperatingSystem.IsWindows(), []));
            Assert.AreEqual(Path.Combine(installed, FakeName),
                AzureCliCommand.Resolve($"relative{separator}{separator}\"{installed}\"", null, OperatingSystem.IsWindows(), [])!.Path);
            Assert.IsNull(AzureCliCommand.Resolve(null, null, OperatingSystem.IsWindows(), []));
        }
        finally
        {
            Environment.CurrentDirectory = previous;
        }
    }

    [TestMethod]
    public void DirectoriesAndPathsCmdWouldMisreadAreSkipped()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "dir", FakeName));
        var unsafeDirectory = Path.Combine(_directory, "100%");
        Fake(unsafeDirectory, FakeName, "");
        var separator = OperatingSystem.IsWindows() ? ';' : ':';

        Assert.IsNull(AzureCliCommand.Resolve($"{Path.Combine(_directory, "dir")}", null, OperatingSystem.IsWindows(), []));
        Assert.IsNull(AzureCliCommand.Resolve($"{unsafeDirectory}{separator}", null, OperatingSystem.IsWindows(), []));
    }

    [TestMethod]
    public void WindowsExtensionsAreTriedInPathExtOrder()
    {
        Fake(_directory, "az.cmd", "");
        Fake(_directory, "az.exe", "");
        Fake(_directory, "az.bat", "");
        Fake(_directory, "az.js", "");

        Assert.AreEqual("az.bat", Path.GetFileName(AzureCliCommand.Resolve(_directory, ".BAT;.CMD;.EXE", windows: true, installFolders: [])!.Path));
        Assert.AreEqual("az.exe", Path.GetFileName(AzureCliCommand.Resolve(_directory, ".EXE;.CMD", windows: true, installFolders: [])!.Path));
        Assert.AreEqual("az.cmd", Path.GetFileName(AzureCliCommand.Resolve(_directory, ".JS;.CMD", windows: true, installFolders: [])!.Path),
            "Script associations other than batch files are skipped.");
        Assert.IsNull(AzureCliCommand.Resolve(_directory, ".JS;.VBS", windows: true, installFolders: []));
        Assert.IsNull(AzureCliCommand.Resolve(Path.Combine(_directory, "missing"), null, windows: true, installFolders: []));
    }

    [TestMethod]
    public void AnEarlierPathEntryWinsWhateverItsExtension()
    {
        var first = Path.Combine(_directory, "first");
        var second = Path.Combine(_directory, "second");
        Fake(first, "az.cmd", "");
        Fake(second, "az.exe", "");

        Assert.AreEqual(Path.Combine(first, "az.cmd"),
            AzureCliCommand.Resolve($"{first};{second}", ".EXE;.CMD", windows: true, installFolders: [])!.Path);
    }

    [TestMethod]
    public void WindowsInstallFoldersOnlyUseTheInstalledCommandScript()
    {
        var installed = Path.Combine(_directory, "wbin");
        Fake(installed, "az.exe", "");
        Fake(installed, "az.bat", "");

        Assert.IsNull(AzureCliCommand.Resolve(null, ".EXE;.BAT;.CMD", windows: true, installFolders: [installed]));
        Fake(installed, "az.cmd", "");
        Assert.AreEqual(Path.Combine(installed, "az.cmd"),
            AzureCliCommand.Resolve(null, ".EXE;.BAT;.CMD", windows: true, installFolders: [installed])!.Path);
    }

    [TestMethod]
    public async Task TheCommandRunsWithFixedArgumentsInTheSystemDirectory()
    {
        var record = Path.Combine(_directory, "record.txt");
        var token = AzureDevOpsClientTests.Jwt("t", "a", Sentinel);
        Fake(_directory, FakeName, OperatingSystem.IsWindows()
            ? $"@echo %*> \"{record}\"\r\n@cd>> \"{record}\"\r\n@echo {TokenJson(token)}\r\n@echo {Sentinel} 1>&2\r\n"
            : $"#!/bin/sh\necho \"$@\" > '{record}'\npwd >> '{record}'\necho '{TokenJson(token)}'\necho {Sentinel} >&2\n");

        var acquired = await new AzureCliTokenSource(cancel => Resolve().RunAsync(TimeSpan.FromSeconds(30), cancel))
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
    public async Task AFailingCommandLeavesNoTraceOfItsOutput(string exitCode, string errors, AdoFailure expected)
    {
        Fake(_directory, FakeName, OperatingSystem.IsWindows()
            ? $"@echo {Sentinel}\r\n@echo {errors} {Sentinel} 1>&2\r\n@exit /b {exitCode}\r\n"
            : $"#!/bin/sh\necho {Sentinel}\necho \"{errors} {Sentinel}\" >&2\nexit {exitCode}\n");

        var failure = await Assert.ThrowsExactlyAsync<AdoFailureException>(() =>
            new AzureCliTokenSource(cancel => Resolve().RunAsync(TimeSpan.FromSeconds(30), cancel)).AcquireAsync(TestContext.CancellationToken));

        Assert.AreEqual(expected, failure.Failure);
        Assert.DoesNotContain(Sentinel, failure.ToString());
        Assert.IsFalse(OutputChannels.Shared.Channels.SelectMany(channel => channel.Lines).Any(line => line.Contains(Sentinel, StringComparison.Ordinal)));
    }

    [TestMethod]
    [DoNotParallelize]
    public void InstallFoldersAreSearchedAfterPath()
    {
        var onPath = Path.Combine(_directory, "path");
        var installed = Path.Combine(_directory, "installed");
        Fake(installed, FakeName, "");
        var unsafeInstall = Path.Combine(_directory, "100%");
        Fake(unsafeInstall, FakeName, "");
        Directory.CreateDirectory(onPath);
        AzureCliCommand? Resolve(params string[] folders) =>
            AzureCliCommand.Resolve(onPath, null, OperatingSystem.IsWindows(), folders);

        Assert.AreEqual(Path.Combine(installed, FakeName), Resolve(installed)!.Path, "A PATH miss falls back to the install folder.");
        var previous = Environment.CurrentDirectory;
        Environment.CurrentDirectory = _directory;
        try
        {
            Assert.IsNull(Resolve("installed", unsafeInstall), "Relative and unsafe install folders are skipped.");
        }
        finally
        {
            Environment.CurrentDirectory = previous;
        }
        Assert.IsNull(Resolve(), "Nothing anywhere means Azure CLI is missing.");

        Fake(onPath, FakeName, "");
        Assert.AreEqual(Path.Combine(onPath, FakeName), Resolve(installed)!.Path, "PATH wins over the install folder.");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TimingOutOrCancelingStopsTheWholeProcessTree(bool cancel)
    {
        var pidFile = Path.Combine(_directory, "child.pid");
        Fake(_directory, FakeName, OperatingSystem.IsWindows()
            ? $"@powershell -NoProfile -NonInteractive -Command \"$PID | Out-File -Encoding ascii '{pidFile}.tmp'; Move-Item '{pidFile}.tmp' '{pidFile}'; Start-Sleep 120\"\r\n"
            : $"#!/bin/sh\nsleep 120 &\necho $! > '{pidFile}.tmp'\nmv '{pidFile}.tmp' '{pidFile}'\nwait\n");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        // A slow machine can time out before the fake starts its child; that run proves nothing about the tree, so
        // the timeout grows until the child is seen.
        Task run = Task.CompletedTask;
        Process? child = null;
        foreach (var timeout in cancel ? [TimeSpan.FromMinutes(5)] : new[] { 10, 30, 90 }.Select(seconds => TimeSpan.FromSeconds(seconds)))
        {
            File.Delete(pidFile);
            run = Resolve().RunAsync(timeout, cancellation.Token);
            child = await ChildAsync(pidFile, run);
            if (child is not null)
                break;
            Assert.IsFalse(cancel, "The fake ended before starting its child.");
            Assert.AreEqual(AdoFailure.CliFailed, (await Assert.ThrowsExactlyAsync<AdoFailureException>(() => run)).Failure);
        }

        Assert.IsNotNull(child, "The fake never started its child before timing out.");
        using var _ = child;
        if (cancel)
        {
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => run);
        }
        else
        {
            Assert.AreEqual(AdoFailure.CliFailed, (await Assert.ThrowsExactlyAsync<AdoFailureException>(() => run)).Failure);
        }

        Assert.IsTrue(child.WaitForExit(TimeSpan.FromSeconds(10)), "The child process is still running.");
    }

    private async Task<Process?> ChildAsync(string pidFile, Task run)
    {
        var started = Stopwatch.StartNew();
        while (true)
        {
            Assert.IsLessThan(TimeSpan.FromSeconds(120), started.Elapsed, "The fake never started its child.");
            if (run.IsCompleted)
                return null;
            string? pid = null;
            try
            {
                if (File.Exists(pidFile))
                    pid = File.ReadAllText(pidFile);
            }
            // Something such as a virus scanner can still have the new file open.
            catch (IOException)
            {
            }

            if (pid is not null)
            {
                Process? child = null;
                try
                {
                    child = Process.GetProcessById(int.Parse(pid.Trim(), System.Globalization.CultureInfo.InvariantCulture));
                    // Opens the handle now, so a reused PID can't stand in for the child later.
                    _ = child.SafeHandle;
                }
                // The timeout already stopped it.
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    child?.Dispose();
                    return null;
                }

                // A run that ended may have stopped the child before the handle was taken.
                if (!run.IsCompleted)
                    return child;
                child.Dispose();
                return null;
            }

            await Task.Delay(50, TestContext.CancellationToken);
        }
    }
}
