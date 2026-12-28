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

    private sealed class Calls(string failing) : LinuxProcessCalls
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

        internal override int Spawn(string path, IReadOnlyList<string> arguments, int output, int errors, int status)
        {
            Spawned = true;
            return NotPermitted;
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
}
