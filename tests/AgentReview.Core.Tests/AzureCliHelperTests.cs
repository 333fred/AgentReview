using System.Text;
using AgentReview.Core.AzureDevOps;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace AgentReview.Core.Tests;

[TestClass]
public sealed class AzureCliHelperTests
{
    private const string Sentinel = "SENTINEL-143-31b8";

    private static readonly byte[] s_nonce = [.. Enumerable.Range(1, AzureCliHelperFrame.NonceLength).Select(value => (byte)value)];

    public TestContext TestContext { get; set; } = null!;

    private Task<AzureCliOutput> ReadAsync(byte[] frame) =>
        AzureCliHelperFrame.ReadAsync(new MemoryStream(frame), s_nonce, TestContext.CancellationToken);

    [TestMethod]
    public async Task AnExitedFrameCarriesAzureClisOutput()
    {
        var output = await ReadAsync(AzureCliHelperFrame.Create(s_nonce, AzureCliHelperFrame.Kind.Exited, 255,
            Encoding.UTF8.GetBytes("out " + Sentinel), Encoding.UTF8.GetBytes("errors")));

        Assert.AreEqual(255, output.ExitCode);
        Assert.AreEqual("out " + Sentinel, output.StandardOutput);
        Assert.AreEqual("errors", output.StandardError);
    }

    public static IEnumerable<object[]> UntrustworthyFrames()
    {
        var good = AzureCliHelperFrame.Create(s_nonce, AzureCliHelperFrame.Kind.Exited, 0, Encoding.UTF8.GetBytes(Sentinel), []);
        byte[] Changed(int index, byte value)
        {
            var frame = (byte[])good.Clone();
            frame[index] = value;
            return frame;
        }

        yield return ["wrong magic", Changed(0, (byte)'X')];
        yield return ["wrong nonce", Changed(4, 99)];
        yield return ["unsupported", AzureCliHelperFrame.Create(s_nonce, AzureCliHelperFrame.Kind.Unsupported)];
        yield return ["failed", AzureCliHelperFrame.Create(s_nonce, AzureCliHelperFrame.Kind.Failed, 0, Encoding.UTF8.GetBytes(Sentinel))];
        yield return ["oversized output", Changed(25, 0x7f)];
        yield return ["negative errors", Changed(29, 0xff)];
        yield return ["truncated", good[..^1]];
        yield return ["trailing data", (byte[])[.. good, 0]];
        yield return ["empty", Array.Empty<byte>()];
    }

    [TestMethod]
    [DynamicData(nameof(UntrustworthyFrames))]
    public async Task AFrameThatCantBeTrustedIsAFailure(string _, byte[] frame)
    {
        var failure = await Assert.ThrowsExactlyAsync<AdoFailureException>(() => ReadAsync(frame));

        Assert.AreEqual(AdoFailure.CliFailed, failure.Failure);
        Assert.DoesNotContain(Sentinel, failure.ToString());
    }

    [TestMethod]
    [DataRow("0\n", 0)]
    [DataRow("1\n", 1)]
    [DataRow("143\n", 143)]
    [DataRow("255\n", 255)]
    [DataRow("", null)]
    [DataRow("0", null)]
    [DataRow("\n", null)]
    [DataRow("256\n", null)]
    [DataRow("1000\n", null)]
    [DataRow("-1\n", null)]
    [DataRow(" 1\n", null)]
    [DataRow("1\n\n", null)]
    [DataRow("1\n2\n", null)]
    [DataRow("1\r\n", null)]
    public void OnlyAWellFormedStatusLineIsAnExitStatus(string line, int? expected)
    {
        Assert.AreEqual(expected, (int?)AzureCliHelper.ParseStatus(Encoding.ASCII.GetBytes(line)));
    }

    private sealed class Calls(string failing, Func<int, int>? spawn = null) : LinuxProcessCalls
    {
        public bool Spawned { get; private set; }

        internal override int CurrentProcessId => 4242;
        internal override bool ResetChildSignal() => failing != nameof(ResetChildSignal);
        internal override bool BecomeSubreaper() => failing != nameof(BecomeSubreaper);
        internal override string? ProcessDirectoryTarget() => failing == nameof(ProcessDirectoryTarget) ? "17" : "4242";

        internal override SafeFileHandle? OpenProcess(int pid, out int error)
        {
            error = failing == nameof(OpenProcess) ? NotPermitted : 0;
            return failing == nameof(OpenProcess) ? null : new SafeFileHandle(0, ownsHandle: false);
        }

        internal override int Signal(SafeFileHandle process, int signal) => failing == nameof(Signal) ? NotPermitted : 0;
        internal override int? ParentOf(SafeFileHandle process) => null;
        internal override bool ReapExited() => true;
        internal override int SealAboveStandardError(bool mark) => failing == (mark ? "Seal" : "Recheck") ? -1 : 0;

        internal override int Spawn(string path, IReadOnlyList<string> arguments, int output, int errors, int status)
        {
            Spawned = true;
            return spawn?.Invoke(status) ?? NotPermitted;
        }
    }

    [TestMethod]
    [DataRow(nameof(LinuxProcessCalls.ResetChildSignal))]
    [DataRow(nameof(LinuxProcessCalls.BecomeSubreaper))]
    [DataRow(nameof(LinuxProcessCalls.ProcessDirectoryTarget))]
    [DataRow(nameof(LinuxProcessCalls.OpenProcess))]
    [DataRow(nameof(LinuxProcessCalls.Signal))]
    public async Task AzureCliNeverStartsWhenContainmentIsUnavailable(string failing)
    {
        var calls = new Calls(failing);

        var frame = AzureCliHelper.Execute(s_nonce, "/usr/bin/az", calls, lifeline: 0);

        Assert.IsFalse(calls.Spawned);
        CollectionAssert.AreEqual(AzureCliHelperFrame.Create(s_nonce, AzureCliHelperFrame.Kind.Unsupported), frame);
        Assert.AreEqual(AdoFailure.CliFailed, (await Assert.ThrowsExactlyAsync<AdoFailureException>(() => ReadAsync(frame))).Failure);
    }

    [TestMethod]
    public void AShellThatCantStartIsAHelperFailure()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Pipes for the helper are created only on Linux.");
        var calls = new Calls("");

        var frame = AzureCliHelper.Execute(s_nonce, "/usr/bin/az", calls, lifeline: 0);

        Assert.IsTrue(calls.Spawned);
        CollectionAssert.AreEqual(AzureCliHelperFrame.Create(s_nonce, AzureCliHelperFrame.Kind.Failed), frame);
    }

    [TestMethod]
    [DataRow("Seal", false)]
    [DataRow("Recheck", true)]
    [DataRow("", true)]
    public void AzureCliIsOnlyVouchedForWhenNoDescriptorCanLeakIntoIt(string failing, bool spawns)
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Pipes for the helper are created only on Linux.");
        // The fake "Azure CLI" reports a clean exit, so only the descriptor checks can turn the result into a failure.
        var calls = new Calls(failing, status => LinuxProcessCalls.WriteAll(status, "0\n"u8.ToArray()) ? 0 : LinuxProcessCalls.NotPermitted);
        var lifeline = LinuxProcessCalls.Pipe();
        byte[] frame;
        try
        {
            frame = AzureCliHelper.Execute(s_nonce, "/usr/bin/az", calls, lifeline.Read);
        }
        finally
        {
            LinuxProcessCalls.Close(lifeline.Read);
            LinuxProcessCalls.Close(lifeline.Write);
        }

        Assert.AreEqual(spawns, calls.Spawned);
        CollectionAssert.AreEqual(failing == ""
            ? AzureCliHelperFrame.Create(s_nonce, AzureCliHelperFrame.Kind.Exited)
            : AzureCliHelperFrame.Create(s_nonce, AzureCliHelperFrame.Kind.Failed), frame);
    }

    private static readonly string s_folder = Path.Combine(Path.GetTempPath(), "app");

    [TestMethod]
    [DataRow("AgentReview.Desktop", "", false, true, "self", DisplayName = "A native app has no assembly location")]
    [DataRow("AgentReview.Desktop", "AgentReview.Desktop.dll", false, true, "self", DisplayName = "An apphost runs its own DLL")]
    [DataRow("AgentReview.Desktop.exe", "AgentReview.Desktop.dll", true, true, "self", DisplayName = "A Windows apphost")]
    [DataRow("agentreview.desktop.EXE", "AgentReview.Desktop.dll", true, true, "self", DisplayName = "Windows names ignore case")]
    [DataRow("agentreview.desktop", "AgentReview.Desktop.dll", false, true, null, DisplayName = "Linux names don't ignore case")]
    [DataRow("AgentReview.Desktop", "../AgentReview.Desktop.dll", false, true, null, DisplayName = "An apphost whose DLL is elsewhere")]
    [DataRow("AgentReview.Desktop", "Other.dll", false, true, null, DisplayName = "An apphost running another DLL")]
    [DataRow("Other", "", false, true, null, DisplayName = "Another native executable")]
    [DataRow("dotnet", "AgentReview.Desktop.dll", false, true, "exec", DisplayName = "The dotnet host runs the app's DLL")]
    [DataRow("dotnet.exe", "AgentReview.Desktop.dll", true, true, "exec", DisplayName = "The Windows dotnet host")]
    [DataRow("dotnet", "AgentReview.Desktop.dll", false, false, null, DisplayName = "The DLL has no runtime configuration")]
    [DataRow("dotnet", "", false, true, null, DisplayName = "The dotnet host without a DLL")]
    [DataRow("dotnet", "relative", false, true, null, DisplayName = "The dotnet host with a relative DLL")]
    [DataRow("dotnet", "Other.dll", false, true, null, DisplayName = "The dotnet host running another DLL")]
    [DataRow("custom-host", "AgentReview.Desktop.dll", false, true, null, DisplayName = "An unknown host")]
    public void OnlyARecognizedWayOfRunningTheAppStartsTheHelper(string executable, string location, bool windows, bool configured,
        string? expected)
    {
        var folder = Directory.CreateTempSubdirectory("app-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "AgentReview.Desktop.dll"), "");
            if (configured)
                File.WriteAllText(Path.Combine(folder, "AgentReview.Desktop.runtimeconfig.json"), "{}");
            var processPath = Path.Combine(folder, executable);
            var assemblyPath = location switch
            {
                "" => "",
                "relative" => "AgentReview.Desktop.dll",
                _ => Path.GetFullPath(Path.Combine(folder, location)),
            };

            var launcher = AzureCliHelperLauncher.For(processPath, "AgentReview.Desktop", assemblyPath, windows);

            Assert.AreEqual(expected, launcher switch
            {
                null => null,
                { Arguments: [] } when launcher.FileName == processPath => "self",
                { Arguments: ["exec", var dll] } when launcher.FileName == processPath && dll == assemblyPath => "exec",
                _ => "unexpected",
            });
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public void AnUnknownProcessPathStartsNoHelper()
    {
        Assert.IsNull(AzureCliHelperLauncher.For(null, "AgentReview.Desktop", "", OperatingSystem.IsWindows()));
        Assert.IsNull(AzureCliHelperLauncher.For("AgentReview.Desktop", "AgentReview.Desktop", "", OperatingSystem.IsWindows()));
        Assert.IsNull(AzureCliHelperLauncher.For(Path.Combine(s_folder, "AgentReview.Desktop"), null, "", OperatingSystem.IsWindows()));
    }
}
