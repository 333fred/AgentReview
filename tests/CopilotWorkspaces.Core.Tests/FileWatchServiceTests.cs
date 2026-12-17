using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotWorkspaces.Core.FileWatching;
using CopilotWorkspaces.Core.Language;

namespace CopilotWorkspaces.Core.Tests;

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
            using var service = new FileWatchService();
            var seen = new System.Collections.Concurrent.ConcurrentQueue<FileChange>();
            using (service.Watch(temp, recursive: true, seen.Enqueue))
            {
                Directory.CreateDirectory(Path.Combine(temp, "src"));
                await File.WriteAllTextAsync(Path.Combine(temp, "src", "A.cs"), "class A {}");
                await WaitForAsync(() => seen.Any(change => change.Path.EndsWith("A.cs", StringComparison.Ordinal)));
            }

            Assert.AreEqual(0, service.WatcherCount);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(25);
        Assert.IsTrue(condition());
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
