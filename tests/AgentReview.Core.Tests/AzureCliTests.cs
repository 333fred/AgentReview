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
    public void AFileThatCantBeExecutedDoesntHideALaterAzureCli()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows decides executability by extension.");
            return;
        }

        var first = Path.Combine(_directory, "first");
        var second = Path.Combine(_directory, "second");
        var installed = Path.Combine(_directory, "installed");
        File.SetUnixFileMode(Fake(first, "az", ""), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Fake(second, "az", "");
        File.SetUnixFileMode(Fake(installed, "az", ""), UnixFileMode.UserRead | UnixFileMode.UserWrite);

        Assert.AreEqual(Path.Combine(second, "az"), AzureCliCommand.Resolve($"{first}:{second}", null, windows: false, installFolders: [])!.Path);
        Assert.IsNull(AzureCliCommand.Resolve(first, null, windows: false, installFolders: [installed]));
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
}
