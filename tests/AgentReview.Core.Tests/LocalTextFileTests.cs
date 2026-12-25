using System.Text;

namespace AgentReview.Core.Tests;

[TestClass]
public sealed class LocalTextFileTests
{
    [TestMethod]
    [DataRow(new byte[] { 0xEF, 0xBB, 0xBF }, "\r\n", true, DisplayName = "UTF-8 BOM, CRLF, final newline")]
    [DataRow(new byte[0], "\n", false, DisplayName = "UTF-8, LF, no final newline")]
    public async Task SavingKeepsEncodingAndLineBreaks(byte[] preamble, string newLine, bool finalNewLine)
    {
        var root = Directory.CreateTempSubdirectory("local-file-").FullName;
        try
        {
            var content = $"first{newLine}sécond\u2028same line\f{newLine}{newLine}last{(finalNewLine ? newLine : "")}";
            var path = Path.Combine(root, "a.txt");
            await File.WriteAllBytesAsync(path, [.. preamble, .. Encoding.UTF8.GetBytes(content)], TestContext.CancellationToken);

            var file = await LocalTextFile.LoadAsync(root, "a.txt", 1000, TestContext.CancellationToken);
            Assert.AreEqual("first\nsécond\u2028same line\f\n\nlast", file.Text, "Only CR and LF break lines.");
            Assert.IsFalse(file.HasMixedNewLines);

            await file.SaveAsync(file.Text.Replace("first", "1st"), force: false, 1000, TestContext.CancellationToken);
            var expected = (byte[])[.. preamble, .. Encoding.UTF8.GetBytes(content.Replace("first", "1st"))];
            CollectionAssert.AreEqual(expected, await File.ReadAllBytesAsync(path, TestContext.CancellationToken));
            Assert.IsEmpty(Directory.GetFiles(root, "*.tmp"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow("utf-16")]
    [DataRow("utf-16BE")]
    [DataRow("utf-32")]
    [DataRow("utf-32BE")]
    public async Task SavingKeepsUnicodeEncodings(string name)
    {
        var root = Directory.CreateTempSubdirectory("local-file-").FullName;
        try
        {
            var encoding = Encoding.GetEncoding(name);
            var path = Path.Combine(root, "a.txt");
            await File.WriteAllBytesAsync(path, [.. encoding.GetPreamble(), .. encoding.GetBytes("a\r\nb")], TestContext.CancellationToken);
            var file = await LocalTextFile.LoadAsync(root, "a.txt", 1000, TestContext.CancellationToken);
            Assert.AreEqual("a\nb", file.Text);
            await file.SaveAsync("a\nc", force: false, 1000, TestContext.CancellationToken);
            CollectionAssert.AreEqual(
                (byte[])[.. encoding.GetPreamble(), .. encoding.GetBytes("a\r\nc")], await File.ReadAllBytesAsync(path, TestContext.CancellationToken));
            await Assert.ThrowsExactlyAsync<IOException>(() =>
                file.SaveAsync(new string('x', 1000), force: false, 1000, TestContext.CancellationToken));
            Assert.IsEmpty(Directory.GetFiles(root, "*.tmp"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task RefusesToOverwriteChangesOnDiskUnlessForced()
    {
        var root = Directory.CreateTempSubdirectory("local-file-").FullName;
        try
        {
            var path = Path.Combine(root, "a.txt");
            await File.WriteAllTextAsync(path, "one\n", TestContext.CancellationToken);
            var file = await LocalTextFile.LoadAsync(root, "a.txt", 1000, TestContext.CancellationToken);
            await File.WriteAllTextAsync(path, "two\n", TestContext.CancellationToken);

            Assert.AreEqual(LocalFileDiskState.Changed,
                (await file.CheckOnDiskAsync(1000, TestContext.CancellationToken)).State);
            Assert.IsFalse(await file.IsUnchangedOnDiskAsync(1000, TestContext.CancellationToken));
            await Assert.ThrowsExactlyAsync<LocalFileChangedException>(() =>
                file.SaveAsync("mine", force: false, 1000, TestContext.CancellationToken));
            Assert.AreEqual("two\n", await File.ReadAllTextAsync(path, TestContext.CancellationToken));

            await file.SaveAsync("mine", force: true, 1000, TestContext.CancellationToken);
            Assert.AreEqual("mine\n", await File.ReadAllTextAsync(path, TestContext.CancellationToken));
            Assert.IsTrue(await file.IsUnchangedOnDiskAsync(1000, TestContext.CancellationToken), "Saving records the new content.");

            File.Delete(path);
            Assert.AreEqual(LocalFileDiskState.Missing,
                (await file.CheckOnDiskAsync(1000, TestContext.CancellationToken)).State);
            await Assert.ThrowsExactlyAsync<LocalFileChangedException>(() =>
                file.SaveAsync("again", force: false, 1000, TestContext.CancellationToken));
            Assert.IsFalse(File.Exists(path), "An ordinary save doesn't recreate a file deleted on disk.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task UnreadableDiskContentIsNotTreatedAsChangedOrMissing()
    {
        var root = Directory.CreateTempSubdirectory("local-file-").FullName;
        try
        {
            var path = Path.Combine(root, "a.txt");
            await File.WriteAllTextAsync(path, "old", TestContext.CancellationToken);
            var file = await LocalTextFile.LoadAsync(root, "a.txt", 4, TestContext.CancellationToken);
            await File.WriteAllTextAsync(path, "longer than the read limit", TestContext.CancellationToken);

            var check = await file.CheckOnDiskAsync(4, TestContext.CancellationToken);
            Assert.AreEqual(LocalFileDiskState.Unreadable, check.State);
            Assert.IsInstanceOfType<IOException>(check.Error);
            await Assert.ThrowsExactlyAsync<IOException>(() => file.SaveAsync("mine", force: false, 4, TestContext.CancellationToken));
            await Assert.ThrowsExactlyAsync<IOException>(() => file.SaveAsync("mine", force: true, 4, TestContext.CancellationToken));
            Assert.AreEqual("longer than the read limit", await File.ReadAllTextAsync(path, TestContext.CancellationToken));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SavingRetriesAWindowsSharingViolationWithoutOverwritingExternalChanges(bool changeWhileBlocked)
    {
        var root = Directory.CreateTempSubdirectory("local-file-").FullName;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(10));
        var token = cancellation.Token;
        try
        {
            var path = Path.Combine(root, "a.txt");
            await File.WriteAllTextAsync(path, "old\n", token);
            var file = await LocalTextFile.LoadAsync(root, "a.txt", 1000, token);
            var time = new HeldRetryTimeProvider();
            Task save;
            ITimer retry;
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                save = file.SaveAsync("mine", force: false, 1000, time, token);
                if (await Task.WhenAny(save, time.Retry).WaitAsync(token) == save)
                {
                    await save;
                    Assert.Fail("The save finished before retrying the sharing violation.");
                }

                retry = await time.Retry;
            }

            if (changeWhileBlocked)
                await File.WriteAllTextAsync(path, "theirs\n", token);

            retry.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            if (changeWhileBlocked)
                await Assert.ThrowsExactlyAsync<LocalFileChangedException>(() => save);
            else
                await save;

            Assert.AreEqual(changeWhileBlocked ? "theirs\n" : "mine\n", await File.ReadAllTextAsync(path, token));
        }
        finally
        {
            cancellation.Cancel();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class HeldRetryTimeProvider : TimeProvider
    {
        private readonly TaskCompletionSource<ITimer> _retry = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ITimer> Retry => _retry.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
            _retry.SetResult(timer);
            return timer;
        }
    }

    [TestMethod]
    public async Task RejectsTextItCannotRoundTrip()
    {
        var root = Directory.CreateTempSubdirectory("local-file-").FullName;
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(root, "latin1.txt"), [0x63, 0x61, 0x66, 0xE9], TestContext.CancellationToken);
            await File.WriteAllBytesAsync(Path.Combine(root, "binary.bin"), [0x41, 0x00, 0x42], TestContext.CancellationToken);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                LocalTextFile.LoadAsync(root, "latin1.txt", 1000, TestContext.CancellationToken));
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                LocalTextFile.LoadAsync(root, "binary.bin", 1000, TestContext.CancellationToken));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task MixedLineBreaksSaveAsTheMostCommon()
    {
        var root = Directory.CreateTempSubdirectory("local-file-").FullName;
        try
        {
            var path = Path.Combine(root, "a.txt");
            await File.WriteAllTextAsync(path, "a\r\nb\r\nc\nd", TestContext.CancellationToken);
            var file = await LocalTextFile.LoadAsync(root, "a.txt", 1000, TestContext.CancellationToken);
            Assert.IsTrue(file.HasMixedNewLines);
            await file.SaveAsync(file.Text, force: false, 1000, TestContext.CancellationToken);
            Assert.AreEqual("a\r\nb\r\nc\r\nd", await File.ReadAllTextAsync(path, TestContext.CancellationToken));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task SavingKeepsUnixPermissions()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Unix file modes don't apply on Windows.");
            return;
        }

        var root = Directory.CreateTempSubdirectory("local-file-").FullName;
        try
        {
            foreach (var mode in (UnixFileMode[])[UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute,
                UnixFileMode.UserRead | UnixFileMode.UserWrite])
            {
                var path = Path.Combine(root, "a.sh");
                await File.WriteAllTextAsync(path, "echo\n", TestContext.CancellationToken);
                File.SetUnixFileMode(path, mode);
                var file = await LocalTextFile.LoadAsync(root, "a.sh", 1000, TestContext.CancellationToken);
                await file.SaveAsync("echo hi", force: false, 1000, TestContext.CancellationToken);
                Assert.AreEqual(mode, File.GetUnixFileMode(path));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    public TestContext TestContext { get; set; } = null!;
}
