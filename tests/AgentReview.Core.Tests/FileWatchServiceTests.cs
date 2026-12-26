using System.Text.Json;
using System.Text.Json.Nodes;
using AgentReview.Core.FileWatching;
using AgentReview.Core.Language;

namespace AgentReview.Core.Tests;

[TestClass]
public sealed class FileWatchServiceTests
{
    [TestMethod]
    public void CoveredWatchesShareOneWatcherAndRecursiveWatchesAbsorbNarrowerOnes()
    {
        var sources = new List<FakeSource>();
        using var service = new FileWatchService((path, recursive) => Track(sources, new FakeSource(path, recursive)));
        var temp = Directory.CreateTempSubdirectory("watch").FullName;
        try
        {
            var child = Directory.CreateDirectory(Path.Combine(temp, "src")).FullName;
            var seen = new List<string>();
            using var narrow = service.Watch(child, recursive: false, change => seen.Add("narrow " + Path.GetFileName(change.Path)));
            Assert.AreEqual(1, service.WatcherCount);

            using var wide = service.Watch(temp, recursive: true, change => seen.Add("wide " + Path.GetFileName(change.Path)));
            Assert.AreEqual(1, service.WatcherCount);
            Assert.IsTrue(sources[0].Disposed, "The narrower watcher should close once the recursive one covers it.");

            using (service.Watch(Path.Combine(child, "deeper"), recursive: true, _ => { }))
                Assert.AreEqual(1, service.WatcherCount);

            sources[1].Raise(new(Path.Combine(child, "a.cs"), FileChangeKind.Changed));
            sources[1].Raise(new(Path.Combine(child, "nested", "b.cs"), FileChangeKind.Changed));
            CollectionAssert.AreEqual(new[] { "narrow a.cs", "wide a.cs", "wide b.cs" }, seen);

            wide.Dispose();
            narrow.Dispose();
            Assert.AreEqual(0, service.WatcherCount);
            Assert.IsTrue(sources[1].Disposed);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [TestMethod]
    public void MissingDirectoriesAreWatchedFromTheirNearestAncestor()
    {
        var sources = new List<FakeSource>();
        using var service = new FileWatchService((path, recursive) => Track(sources, new FakeSource(path, recursive)));
        var temp = Directory.CreateTempSubdirectory("watch").FullName;
        try
        {
            var missing = Path.Combine(temp, "obj", "Debug");
            var seen = new List<FileChange>();
            var overflowed = 0;
            using var lease = service.Watch(missing, recursive: false, seen.Add, () => overflowed++);
            Assert.AreEqual(temp, sources.Single().Path);
            Assert.IsTrue(sources.Single().Recursive);

            sources[0].Raise(new(Path.Combine(temp, "other.txt"), FileChangeKind.Created));
            sources[0].Raise(new(Path.Combine(missing, "project.assets.json"), FileChangeKind.Created));
            sources[0].Overflow();
            Assert.AreEqual(Path.Combine(missing, "project.assets.json"), seen.Single().Path);
            Assert.AreEqual(1, overflowed);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [TestMethod]
    public void FileUrisWithEncodedDriveColonsBecomeLocalPaths()
    {
        var path = Path.Combine(Path.GetTempPath(), "a b", "C#.cs");
        Assert.AreEqual(path, FileUris.ToPath(FileUris.FromPath(path)));
        if (OperatingSystem.IsWindows())
            Assert.AreEqual(@"C:\Users\x y\A.cs", FileUris.ToPath("file:///C%3A/Users/x%20y/A.cs"), ignoreCase: true);
        Assert.IsNull(FileUris.ToPath("untitled:Untitled-1"));
    }

    [TestMethod]
    public void GlobsFollowTheLanguageServerProtocol()
    {
        Assert.IsTrue(new GlobPattern("**/*.cs").IsMatch("A.cs"));
        Assert.IsTrue(new GlobPattern("**/*.cs").IsMatch("src/deep/A.cs"));
        Assert.IsFalse(new GlobPattern("*.cs").IsMatch("src/A.cs"));
        Assert.IsTrue(new GlobPattern("{**/*.csproj,**/*.props}").IsMatch("a/Directory.Build.props"));
        Assert.IsFalse(new GlobPattern("{**/*.csproj,**/*.props}").IsMatch("a/b.cs"));
        Assert.IsTrue(new GlobPattern("obj/project.assets.json").IsMatch(@"obj\project.assets.json"));
        Assert.IsTrue(new GlobPattern("file?.[ch]").IsMatch("file1.c"));
        Assert.IsFalse(new GlobPattern("file?.[!ch]").IsMatch("file1.c"));
    }

    [TestMethod]
    public async Task LanguageServerRegistrationsAreServedFromSharedWatchersAndBatched()
    {
        var sources = new List<FakeSource>();
        using var service = new FileWatchService((path, recursive) => Track(sources, new FakeSource(path, recursive)));
        var temp = Directory.CreateTempSubdirectory("watch").FullName;
        try
        {
            var sent = new List<JsonObject>();
            using var registrations = new WatchedFileRegistrations(service, temp, changes =>
            {
                lock (sent)
                    sent.Add(changes);
                return Task.CompletedTask;
            }, TimeSpan.FromMilliseconds(10));
            using var ours = service.Watch(temp, recursive: true, _ => { });

            var baseUri = new Uri(temp).AbsoluteUri;
            registrations.Register(JsonDocument.Parse($$$"""
                {"registrations":[
                  {"id":"a","method":"workspace/didChangeWatchedFiles","registerOptions":{"watchers":[
                    {"globPattern":{"baseUri":"{{{baseUri}}}","pattern":"{**/*.cs,**/*.csproj}"}},
                    {"globPattern":{"baseUri":{"uri":"{{{baseUri}}}","name":"x"},"pattern":"obj/*.json"},"kind":4}]}},
                  {"id":"b","method":"textDocument/formatting"}]}
                """).RootElement);
            Assert.AreEqual(1, service.WatcherCount, "The server's watches should reuse the app's recursive watcher.");
            Assert.AreEqual(1, registrations.Count);

            sources[0].Raise(new(Path.Combine(temp, "New.cs"), FileChangeKind.Created));
            sources[0].Raise(new(Path.Combine(temp, "New.cs"), FileChangeKind.Changed));
            sources[0].Raise(new(Path.Combine(temp, "readme.md"), FileChangeKind.Changed));
            sources[0].Raise(new(Path.Combine(temp, "obj", "project.assets.json"), FileChangeKind.Changed));
            sources[0].Raise(new(Path.Combine(temp, "obj", "gone.json"), FileChangeKind.Deleted));
            await WaitForAsync(() => sent.Count > 0);

            var changes = sent.Single()["changes"]!.AsArray()
                .Select(change => (Path.GetFileName(new Uri(change!["uri"]!.GetValue<string>()).LocalPath), change["type"]!.GetValue<int>()))
                .OrderBy(change => change.Item1).ToArray();
            CollectionAssert.AreEqual(new[] { ("gone.json", 3), ("New.cs", 1) }, changes);

            registrations.Unregister(JsonDocument.Parse("""{"unregisterations":[{"id":"a","method":"workspace/didChangeWatchedFiles"}]}""").RootElement);
            Assert.AreEqual(0, registrations.Count);
            ours.Dispose();
            Assert.AreEqual(0, service.WatcherCount);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [TestMethod]
    public async Task RealWatchersReportChanges()
    {
        var temp = Directory.CreateTempSubdirectory("watch").FullName;
        try
        {
            // Linux installs recursive watches for newly created directories asynchronously.
            var source = Directory.CreateDirectory(Path.Combine(temp, "src")).FullName;
            var file = Path.Combine(source, "A.cs");
            using var service = new FileWatchService();
            var seen = new System.Collections.Concurrent.ConcurrentQueue<FileChange>();
            using (service.Watch(temp, recursive: true, seen.Enqueue))
            {
                await File.WriteAllTextAsync(file, "class A {}");
                await WaitForAsync(() => seen.Any(change => change.Path == file));
            }

            Assert.AreEqual(0, service.WatcherCount);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [TestMethod]
    public async Task CheckoutMonitorsReportWorkingTreeAndGitStateOnceChangesPause()
    {
        var temp = Directory.CreateTempSubdirectory("checkout").FullName;
        try
        {
            var root = Path.Combine(temp, "pr-1");
            var gitDirectory = Path.Combine(temp, "main", ".git", "worktrees", "pr-1");
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(gitDirectory);
            var sources = new List<FakeSource>();
            using var service = new FileWatchService((path, recursive) => Track(sources, new FakeSource(path, recursive)));
            var reports = new System.Collections.Concurrent.ConcurrentQueue<CheckoutChanges>();
            using (new CheckoutMonitor(root, gitDirectory, service, reports.Enqueue, TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5)))
            {
                Assert.HasCount(2, sources, "A linked worktree's Git directory is outside its root, so it's watched too.");
                var tree = sources.Single(source => source.Path == root);
                var git = sources.Single(source => source.Path == gitDirectory);
                tree.Raise(new(Path.Combine(root, "a.cs"), FileChangeKind.Changed));
                tree.Raise(new(Path.Combine(root, "a.cs"), FileChangeKind.Changed));
                tree.Raise(new(Path.Combine(root, ".git"), FileChangeKind.Changed));
                git.Raise(new(Path.Combine(gitDirectory, "index.lock"), FileChangeKind.Created));
                git.Raise(new(Path.Combine(gitDirectory, "objects", "ab", "cdef"), FileChangeKind.Created));
                await WaitForAsync(() => !reports.IsEmpty);
                var first = reports.Single();
                CollectionAssert.AreEqual(new[] { Path.Combine(root, "a.cs") }, first.Files.ToArray());
                Assert.IsFalse(first.GitState, "Locks and objects don't change what's checked out.");

                git.Raise(new(Path.Combine(gitDirectory, "HEAD"), FileChangeKind.Changed));
                tree.Overflow();
                await WaitForAsync(() => reports.Count == 2);
                var second = reports.Last();
                Assert.IsTrue(second.GitState);
                Assert.IsTrue(second.Overflowed);
                Assert.IsEmpty(second.Files);
            }

            Assert.IsTrue(sources.All(source => source.Disposed));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [TestMethod]
    public async Task GitDirectoryLookupDoesNotTurnErrorsIntoAbsence()
    {
        RunCommand failed = (_, _, _, _) => Task.FromException<string>(
            new CommandException("Git directory check failed", exitCode: 128, diagnostics: "fatal"));
        await Assert.ThrowsExactlyAsync<CommandException>(() =>
            CheckoutMonitor.FindGitDirectoryAsync(failed, Path.GetTempPath(), CancellationToken.None));

        RunCommand relative = (_, _, _, _) => Task.FromResult(".git");
        await Assert.ThrowsExactlyAsync<CommandException>(() =>
            CheckoutMonitor.FindGitDirectoryAsync(relative, Path.GetTempPath(), CancellationToken.None));
    }

    [TestMethod]
    public void StatusPathsIncludeRenameSources() =>
        CollectionAssert.AreEquivalent(new[] { "a.cs", "new.cs", "old.cs", "dir/untracked.txt" },
            ReviewService.ParseStatusPaths(" M a.cs\0R  new.cs\0old.cs\0?? dir/untracked.txt\0").ToArray());

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(25);
        Assert.IsTrue(condition());
    }

    [TestMethod]
    public void RecursiveWatchersNarrowOnceTheWatchThatNeededThemEnds()
    {
        var sources = new List<FakeSource>();
        using var service = new FileWatchService((path, recursive) => Track(sources, new FakeSource(path, recursive)));
        var temp = Directory.CreateTempSubdirectory("watch").FullName;
        try
        {
            var src = Directory.CreateDirectory(Path.Combine(temp, "src")).FullName;
            var tests = Directory.CreateDirectory(Path.Combine(temp, "tests")).FullName;
            var seen = new List<string>();
            using var a = service.Watch(src, recursive: true, change => seen.Add("src " + Path.GetFileName(change.Path)));
            using var b = service.Watch(tests, recursive: false, change => seen.Add("tests " + Path.GetFileName(change.Path)));
            var wide = service.Watch(temp, recursive: true, _ => { });
            Assert.AreEqual(1, service.WatcherCount);
            var root = sources.Single(source => source.Path == temp && !source.Disposed);

            wide.Dispose();
            Assert.IsTrue(root.Disposed);
            Assert.AreEqual(2, service.WatcherCount);
            var narrowed = sources.Where(source => !source.Disposed).ToArray();
            CollectionAssert.AreEquivalent(new[] { (src, true), (tests, false) },
                narrowed.Select(source => (source.Path, source.Recursive)).ToArray());

            // The old watcher no longer delivers; the new ones do.
            root.Raise(new(Path.Combine(src, "stale.cs"), FileChangeKind.Changed));
            narrowed.Single(source => source.Path == src).Raise(new(Path.Combine(src, "deep", "a.cs"), FileChangeKind.Changed));
            narrowed.Single(source => source.Path == tests).Raise(new(Path.Combine(tests, "b.cs"), FileChangeKind.Changed));
            CollectionAssert.AreEqual(new[] { "src a.cs", "tests b.cs" }, seen);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [TestMethod]
    public void ARecursiveWatcherStaysWhenNarrowingWouldTakeTooManyWatchers()
    {
        var sources = new List<FakeSource>();
        using var service = new FileWatchService((path, recursive) => Track(sources, new FakeSource(path, recursive)));
        var temp = Directory.CreateTempSubdirectory("watch").FullName;
        try
        {
            var wide = service.Watch(temp, recursive: true, _ => { });
            var narrow = Enumerable.Range(0, FileWatchService.MaximumNarrowedWatchers + 1)
                .Select(i => service.Watch(Directory.CreateDirectory(Path.Combine(temp, $"p{i}")).FullName, recursive: false, _ => { }))
                .ToArray();
            wide.Dispose();
            Assert.AreEqual(1, service.WatcherCount);
            Assert.IsFalse(sources.Single().Disposed);

            // Once few enough remain, the next release narrows it.
            narrow[^1].Dispose();
            Assert.AreEqual(FileWatchService.MaximumNarrowedWatchers, service.WatcherCount);
            Assert.IsTrue(sources[0].Disposed);
            foreach (var lease in narrow)
                lease.Dispose();
            Assert.AreEqual(0, service.WatcherCount);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [TestMethod]
    public void AWatchOfAMissingDirectoryKeepsItsAncestorWatcher()
    {
        var sources = new List<FakeSource>();
        using var service = new FileWatchService((path, recursive) => Track(sources, new FakeSource(path, recursive)));
        var temp = Directory.CreateTempSubdirectory("watch").FullName;
        try
        {
            var wide = service.Watch(temp, recursive: true, _ => { });
            using var missing = service.Watch(Path.Combine(temp, "obj"), recursive: false, _ => { });
            wide.Dispose();
            Assert.AreEqual(1, service.WatcherCount);
            Assert.IsFalse(sources.Single().Disposed, "The missing directory still needs its parent watched recursively.");

            // Once it exists, the next release moves its watch to the directory itself.
            Directory.CreateDirectory(Path.Combine(temp, "obj"));
            service.Watch(temp, recursive: false, _ => { }).Dispose();
            Assert.AreEqual(1, service.WatcherCount);
            Assert.AreEqual((Path.Combine(temp, "obj"), false), (sources[^1].Path, sources[^1].Recursive));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private static FakeSource Track(List<FakeSource> sources, FakeSource source)
    {
        sources.Add(source);
        return source;
    }

    private sealed class FakeSource(string path, bool recursive) : WatchSource
    {
        public string Path { get; } = path;
        public bool Recursive { get; } = recursive;
        public bool Disposed { get; private set; }

        public void Raise(FileChange change) => OnChanged(change);
        public void Overflow() => OnOverflowed();
        public override void Dispose() => Disposed = true;
    }
}
