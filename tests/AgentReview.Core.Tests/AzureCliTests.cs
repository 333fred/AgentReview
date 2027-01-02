using System.Diagnostics;
using AgentReview.Core.AzureDevOps;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Core.Tests;

[TestClass]
// These tests write scripts and then run them. A process started elsewhere in the test run while a script is still open
// for writing can inherit that descriptor, and the script then can't be executed while it's held.
[DoNotParallelize]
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
    [DataRow("""{"accessToken":"a.b.SENTINEL-143-9a2e","expires_on":9223372036854775807}""")]
    [DataRow("""{"accessToken":"a.b.SENTINEL-143-9a2e","expires_on":-9223372036854775808}""")]
    public void UnreadableOutputIsAnInvalidResponse(string output)
    {
        var failure = Assert.ThrowsExactly<AdoFailureException>(() => AzureCliTokenSource.Parse(output));

        Assert.AreEqual(AdoFailure.InvalidResponse, failure.Failure);
        Assert.DoesNotContain(Sentinel, failure.ToString());
    }

    [TestMethod]
    [DataRow("9999-12-31 23:59:59")]
    [DataRow("0001-01-01 00:00:00")]
    public void ALocalExpiryThatCantBeHeldInUtcIsAnInvalidResponse(string expiresOn)
    {
        var local = DateTime.Parse(expiresOn, System.Globalization.CultureInfo.InvariantCulture);
        var utc = local.Ticks - TimeZoneInfo.Local.GetUtcOffset(local).Ticks;
        var json = $$"""{"accessToken":"a.b.{{Sentinel}}","expiresOn":"{{expiresOn}}.000000"}""";

        if (utc >= 0 && utc <= DateTime.MaxValue.Ticks)
        {
            Assert.AreEqual(local, AzureCliTokenSource.Parse(json).ExpiresOn.LocalDateTime);
            return;
        }

        var failure = Assert.ThrowsExactly<AdoFailureException>(() => AzureCliTokenSource.Parse(json));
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
        Fake(unsafeDirectory, "az.cmd", "");

        Assert.IsNull(AzureCliCommand.Resolve($"{Path.Combine(_directory, "dir")}", null, OperatingSystem.IsWindows(), []));
        Assert.IsNull(AzureCliCommand.Resolve($"{unsafeDirectory};", ".CMD", windows: true, []));
    }

    [TestMethod]
    public void PathsCmdWouldMisreadAreFineWhenCmdIsntInvolved()
    {
        var unsafeDirectory = Path.Combine(_directory, "100%");
        Fake(unsafeDirectory, "az.cmd", "");
        Fake(unsafeDirectory, "az.exe", "");
        Fake(unsafeDirectory, "az", "");

        Assert.AreEqual(Path.Combine(unsafeDirectory, "az.exe"),
            AzureCliCommand.Resolve(unsafeDirectory, ".CMD;.EXE", windows: true, installFolders: [])?.Path);
        if (!OperatingSystem.IsWindows())
            Assert.AreEqual(Path.Combine(unsafeDirectory, "az"),
                AzureCliCommand.Resolve(unsafeDirectory, null, windows: false, installFolders: [])?.Path);
    }

    [TestMethod]
    public async Task AFileThatCantBeExecutedDoesntHideALaterAzureCli()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows decides executability by extension.");
            return;
        }

        var token = AzureDevOpsClientTests.Jwt("t", "a", Sentinel);
        var first = Path.Combine(_directory, "first");
        var linked = Path.Combine(_directory, "linked");
        var second = Path.Combine(_directory, "second");
        var installed = Path.Combine(_directory, "installed");
        var plain = Fake(Path.Combine(_directory, "targets"), "plain", "#!/bin/sh\nexit 9\n");
        File.SetUnixFileMode(plain, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.SetUnixFileMode(Fake(first, "az", "#!/bin/sh\nexit 9\n"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Directory.CreateDirectory(linked);
        File.CreateSymbolicLink(Path.Combine(linked, "az"), plain);
        var real = Fake(Path.Combine(_directory, "targets"), "real", $"#!/bin/sh\necho '{TokenJson(token)}'\n");
        Directory.CreateDirectory(second);
        File.CreateSymbolicLink(Path.Combine(second, "az"), real);
        File.SetUnixFileMode(Fake(installed, "az", ""), UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var found = AzureCliCommand.Resolve($"{first}:{linked}:{second}", null, windows: false, installFolders: [])!;
        Assert.AreEqual(Path.Combine(second, "az"), found.Path, "A link is judged by what it points to.");
        Assert.AreEqual(token, (await new AzureCliTokenSource(cancel => found.RunAsync(TimeSpan.FromSeconds(30), cancel))
            .AcquireAsync(TestContext.CancellationToken)).Value);
        Assert.IsNull(AzureCliCommand.Resolve($"{first}:{linked}", null, windows: false, installFolders: [installed]));
    }

    [TestMethod]
    public async Task ACommandThatCantBeStartedIsReportedAsMissing()
    {
        var path = Fake(_directory, OperatingSystem.IsWindows() ? "az.exe" : "az", "");
        var command = Resolve();
        if (OperatingSystem.IsWindows())
            File.Delete(path);
        else
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var failure = await Assert.ThrowsExactlyAsync<AdoFailureException>(() => command.RunAsync(TimeSpan.FromSeconds(30), TestContext.CancellationToken));

        Assert.AreEqual(AdoFailure.CliMissing, failure.Failure);
    }

    private static IEnumerable<AzureCliCommand> Candidates(params string[] directories) =>
        AzureCliCommand.Candidates(string.Join(Path.PathSeparator, directories), ".EXE;.BAT;.CMD", OperatingSystem.IsWindows(), []);

    private string? DeniedToThisUser(string directory)
    {
        if (OperatingSystem.IsWindows())
            return "Windows has no execute permission that another user can hold.";
        if (Environment.IsPrivilegedProcess)
            return "Root may execute a file with any execute bit set.";
        // Only the group may execute it, and the owner's own permissions are the ones that apply to the owner.
        File.SetUnixFileMode(Fake(directory, "az", "#!/bin/sh\nexit 9\n"),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute);
        return null;
    }

    [TestMethod]
    public async Task AnAzureCliThisUserCantExecuteDoesntHideALaterOne()
    {
        var first = Path.Combine(_directory, "first");
        var second = Path.Combine(_directory, "second");
        if ((DeniedToThisUser(first) ?? DeniedToThisUser(second)) is { } reason)
        {
            Assert.Inconclusive(reason);
            return;
        }

        var token = AzureDevOpsClientTests.Jwt("t", "a", Sentinel);
        var later = Path.Combine(_directory, "later");
        Fake(later, "az", $"#!/bin/sh\necho '{TokenJson(token)}'\n");

        Assert.AreEqual(Path.Combine(first, "az"), Candidates(first, second, later).First().Path, "Some user may execute it.");
        var acquired = await new AzureCliTokenSource(cancel => AzureCliCommand.RunFirstStartableAsync(
            Candidates(first, second, later), TimeSpan.FromSeconds(30), cancel)).AcquireAsync(TestContext.CancellationToken);
        Assert.AreEqual(token, acquired.Value);

        var failure = await Assert.ThrowsExactlyAsync<AdoFailureException>(() => AzureCliCommand.RunFirstStartableAsync(
            Candidates(first, second), TimeSpan.FromSeconds(30), TestContext.CancellationToken));
        Assert.AreEqual(AdoFailure.CliMissing, failure.Failure);

        var broken = Path.Combine(_directory, "broken");
        Fake(broken, "az", "#!/nonexistent/interpreter\n");
        var other = await Assert.ThrowsExactlyAsync<AdoFailureException>(() => AzureCliCommand.RunFirstStartableAsync(
            Candidates(broken, later), TimeSpan.FromSeconds(30), TestContext.CancellationToken));
        Assert.AreEqual(AdoFailure.CliMissing, other.Failure, "Only a refused permission falls through.");
    }

    [TestMethod]
    public async Task ACanceledSearchIsReportedAsCanceledNotMissing()
    {
        var broken = Path.Combine(_directory, "broken");
        var path = Fake(broken, OperatingSystem.IsWindows() ? "az.exe" : "az", "#!/nonexistent/interpreter\n");
        var candidates = Candidates(broken).ToList();
        if (OperatingSystem.IsWindows())
            File.Delete(path);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            AzureCliCommand.RunFirstStartableAsync([], TimeSpan.FromSeconds(30), cancellation.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            AzureCliCommand.RunFirstStartableAsync(candidates, TimeSpan.FromSeconds(30), cancellation.Token));
    }

    [TestMethod]
    public async Task CancelingAfterARefusedAzureCliStopsBeforeTheNext()
    {
        var first = Path.Combine(_directory, "first");
        if (DeniedToThisUser(first) is { } reason)
        {
            Assert.Inconclusive(reason);
            return;
        }

        var later = Path.Combine(_directory, "later");
        Fake(later, "az", "#!/bin/sh\nexit 0\n");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var reached = 0;
        IEnumerable<AzureCliCommand> CancelOnFirst()
        {
            foreach (var command in Candidates(first, later))
            {
                reached++;
                cancellation.Cancel();
                yield return command;
            }
        }

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            AzureCliCommand.RunFirstStartableAsync(CancelOnFirst(), TimeSpan.FromSeconds(30), cancellation.Token));

        Assert.AreEqual(1, reached);
    }

    [TestMethod]
    public async Task AnAzureCliThatRunsAndFailsIsTheAnswer()
    {
        var first = Path.Combine(_directory, "first");
        var later = Path.Combine(_directory, "later");
        var marker = Path.Combine(_directory, "marker");
        Fake(first, FakeName, OperatingSystem.IsWindows()
            ? "@echo ERROR: Please run 'az login' 1>&2\r\n@exit /b 1\r\n"
            : "#!/bin/sh\necho \"ERROR: Please run 'az login'\" >&2\nexit 1\n");
        Fake(later, FakeName, OperatingSystem.IsWindows()
            ? $"@echo ran> \"{marker}\"\r\n@echo {TokenJson("a.b.c")}\r\n"
            : $"#!/bin/sh\necho ran > '{marker}'\necho '{TokenJson("a.b.c")}'\n");

        var failure = await Assert.ThrowsExactlyAsync<AdoFailureException>(() => new AzureCliTokenSource(cancel =>
            AzureCliCommand.RunFirstStartableAsync(Candidates(first, later), TimeSpan.FromSeconds(30), cancel))
            .AcquireAsync(TestContext.CancellationToken));

        Assert.AreEqual(AdoFailure.NotSignedIn, failure.Failure);
        Assert.IsFalse(File.Exists(marker));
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
    [DataRow(false, "account get-access-token --resource 499b84ac-1321-427f-aa17-267ca6975798 --output json")]
    [DataRow(true, "account get-access-token --scope api://54c17f3d-7325-4eca-9db7-f090bfc765a8/Maestro.User --output json")]
    public async Task TheCommandRunsWithFixedArgumentsInTheSystemDirectory(bool maestro, string expected)
    {
        var record = Path.Combine(_directory, "record.txt");
        var token = AzureDevOpsClientTests.Jwt("t", "a", Sentinel);
        Fake(_directory, FakeName, OperatingSystem.IsWindows()
            ? $"@echo %*> \"{record}\"\r\n@cd>> \"{record}\"\r\n@echo {TokenJson(token)}\r\n@echo {Sentinel} 1>&2\r\n"
            : $"#!/bin/sh\necho \"$@\" > '{record}'\npwd >> '{record}'\necho '{TokenJson(token)}'\necho {Sentinel} >&2\n");

        var acquired = await new AzureCliTokenSource(cancel => Resolve().RunAsync(TimeSpan.FromSeconds(30), cancel,
                maestro ? AzureCliCommand.MaestroArguments : default))
            .AcquireAsync(TestContext.CancellationToken);

        var lines = File.ReadAllLines(record);
        Assert.AreEqual(expected, lines[0].Trim());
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
            Assert.IsNull(Resolve("installed"), "Relative install folders are skipped.");
        }
        finally
        {
            Environment.CurrentDirectory = previous;
        }
        if (OperatingSystem.IsWindows())
            Assert.IsNull(Resolve(unsafeInstall), "An install folder cmd.exe would misread is skipped.");
        Assert.IsNull(Resolve(), "Nothing anywhere means Azure CLI is missing.");

        Fake(onPath, FakeName, "");
        Assert.AreEqual(Path.Combine(onPath, FakeName), Resolve(installed)!.Path, "PATH wins over the install folder.");
    }

    [TestMethod]
    public async Task AnAzureCliKilledBySignalIsAFailedRun()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows processes don't end by signal.");
            return;
        }

        Fake(_directory, FakeName, $"#!/bin/sh\necho '{TokenJson("a.b." + Sentinel)}'\nkill -TERM $$\n");

        var output = await Resolve().RunAsync(TimeSpan.FromSeconds(30), TestContext.CancellationToken);
        var failure = await Assert.ThrowsExactlyAsync<AdoFailureException>(() =>
            new AzureCliTokenSource(_ => Task.FromResult(output)).AcquireAsync(TestContext.CancellationToken));

        Assert.AreEqual(143, output.ExitCode);
        Assert.AreEqual(AdoFailure.CliFailed, failure.Failure);
    }

    private AzureCliCommand FakeWriting(byte[]? output, byte[]? errors, int exitCode)
    {
        var outputFile = Path.Combine(_directory, "output.bin");
        var errorsFile = Path.Combine(_directory, "errors.bin");
        File.WriteAllBytes(outputFile, output ?? []);
        File.WriteAllBytes(errorsFile, errors ?? []);
        Fake(_directory, FakeName, OperatingSystem.IsWindows()
            ? $"@type \"{errorsFile}\" 1>&2\r\n@type \"{outputFile}\"\r\n@exit /b {exitCode}\r\n"
            : $"#!/bin/sh\ncat '{errorsFile}' >&2\ncat '{outputFile}'\nexit {exitCode}\n");
        return Resolve();
    }

    private static byte[] Padded(string text, int length) =>
        [.. System.Text.Encoding.UTF8.GetBytes(text), .. Enumerable.Repeat((byte)' ', length - System.Text.Encoding.UTF8.GetByteCount(text))];

    [TestMethod]
    public async Task OutputUpToTheLimitIsReadAndAnythingLongerFails()
    {
        var token = AzureDevOpsClientTests.Jwt("t", "a", Sentinel);

        var exact = await FakeWriting(Padded(TokenJson(token), AzureCliCommand.MaxOutput), null, 0)
            .RunAsync(TimeSpan.FromSeconds(30), TestContext.CancellationToken);
        Assert.AreEqual(token, AzureCliTokenSource.Parse(exact.StandardOutput).Value);

        var longer = FakeWriting(Padded(TokenJson(token), AzureCliCommand.MaxOutput + 1), null, 0);
        var failure = await Assert.ThrowsExactlyAsync<AdoFailureException>(() =>
            new AzureCliTokenSource(cancel => longer.RunAsync(TimeSpan.FromSeconds(30), cancel)).AcquireAsync(TestContext.CancellationToken));
        Assert.AreEqual(AdoFailure.CliFailed, failure.Failure);
        Assert.DoesNotContain(Sentinel, failure.ToString());
    }

    [TestMethod]
    public async Task OnlyTheStartOfLongErrorOutputIsKeptWhileAllOfItIsRead()
    {
        var errors = Padded($"ERROR: Please run 'az login' {Sentinel}", 2 * 1024 * 1024);
        var command = FakeWriting(null, errors, 1);

        var output = await command.RunAsync(TimeSpan.FromSeconds(30), TestContext.CancellationToken);
        var failure = await Assert.ThrowsExactlyAsync<AdoFailureException>(() =>
            new AzureCliTokenSource(_ => Task.FromResult(output)).AcquireAsync(TestContext.CancellationToken));

        Assert.AreEqual(1, output.ExitCode);
        Assert.AreEqual(AzureCliCommand.MaxErrors, output.StandardError.Length);
        Assert.AreEqual(AdoFailure.NotSignedIn, failure.Failure);
        Assert.DoesNotContain(Sentinel, failure.ToString());
    }

    [TestMethod]
    public async Task ACharacterCutByTheErrorLimitIsReplaced()
    {
        var start = Padded("ERROR: Please run 'az login'", AzureCliCommand.MaxErrors - 1);
        var output = await FakeWriting(null, [.. start, .. "€ more"u8], 1).RunAsync(TimeSpan.FromSeconds(30), TestContext.CancellationToken);

        Assert.AreEqual(System.Text.Encoding.ASCII.GetString(start) + "\uFFFD", output.StandardError);
    }

    [TestMethod]
    public async Task AChildHoldingTheOutputOpenDoesntHoldUpTheRun()
    {
        var tokenFile = Path.Combine(_directory, "token.json");
        File.WriteAllText(tokenFile, TokenJson(AzureDevOpsClientTests.Jwt("t", "a", Sentinel)));
        Fake(_directory, FakeName, OperatingSystem.IsWindows()
            ? $"@type \"{tokenFile}\"\r\n@start \"\" /b powershell -NoProfile -NonInteractive -Command \"Start-Sleep 12\"\r\n@exit /b 0\r\n"
            : $"#!/bin/sh\ncat '{tokenFile}'\nsleep 12 &\nexit 0\n");
        var started = Stopwatch.StartNew();

        var failure = await Assert.ThrowsExactlyAsync<AdoFailureException>(() =>
            new AzureCliTokenSource(cancel => Resolve().RunAsync(TimeSpan.FromSeconds(60), cancel)).AcquireAsync(TestContext.CancellationToken));

        Assert.AreEqual(AdoFailure.CliFailed, failure.Failure, "Output that never ended isn't complete enough to trust.");
        Assert.IsLessThan(TimeSpan.FromSeconds(11), started.Elapsed);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TimingOutOrCancelingStopsAzureCli(bool cancel)
    {
        // On Windows the fake's child is checked, since cmd.exe runs it; elsewhere the fake becomes the process itself.
        var pidFile = Path.Combine(_directory, "child.pid");
        Fake(_directory, FakeName, OperatingSystem.IsWindows()
            ? $"@powershell -NoProfile -NonInteractive -Command \"$PID | Out-File -Encoding ascii '{pidFile}.tmp'; Move-Item '{pidFile}.tmp' '{pidFile}'; Start-Sleep 120\"\r\n"
            : $"#!/bin/sh\necho $$ > '{pidFile}.tmp'\nmv '{pidFile}.tmp' '{pidFile}'\nexec sleep 120\n");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        // A slow machine can time out before the fake starts its child; that run proves nothing, so the timeout grows
        // until the child is seen.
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
            var canceled = Stopwatch.StartNew();
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => run);
            Assert.IsLessThan(TimeSpan.FromSeconds(10), canceled.Elapsed);
        }
        else
        {
            Assert.AreEqual(AdoFailure.CliFailed, (await Assert.ThrowsExactlyAsync<AdoFailureException>(() => run)).Failure);
        }

        Assert.IsTrue(child.WaitForExit(TimeSpan.FromSeconds(10)), "Azure CLI is still running.");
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
