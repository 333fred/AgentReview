using Avalonia.Controls;
using AgentReview.Core;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task FailedCacheReadIsLoggedAndDoesNotApplyCachedItems(bool failRead) => s_session.Dispatch(async Task<bool> () =>
    {
        var temporary = Directory.CreateTempSubdirectory("cache-read-failure-");
        var database = Path.Combine(temporary.FullName, "catalog.db");
        var cachePath = Path.ChangeExtension(database, ".cache.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new(Guid.NewGuid(), "github.com", "org", "docs", GitHubId: 102));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Docs",
                [WorkspaceItem.ForRepository(repository.Id)])));
        }

        MetadataCacheStore cache;
        if (failRead)
        {
            using (var seed = new MetadataCacheStore(cachePath))
            {
                seed.Save(null, new ReviewWorkspace(Path.GetTempPath(), "", "github.com/org/docs",
                    [new(5, "Cached guide", "octocat", false) { Repository = "github.com/org/docs" }], [],
                    HasCheckout: false) { RepositoryIdentity = "github.com/102" }, Time.GetUtcNow());
            }

            cache = new(cachePath, _ => throw new IOException("Storage inspection failed."));
        }
        else
        {
            cache = new(cachePath);
        }

        var cacheOutput = OutputChannels.Shared.Get("Metadata cache");
        cacheOutput.Clear();
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "list", ..]) => Task.FromException<string>(new CommandException("offline")),
            ("gh", ["issue", "list", ..]) => Task.FromException<string>(new CommandException("offline")),
            _ => Task.FromException<string>(new CommandException($"Unexpected {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), metadataCache: cache,
            sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        try
        {
            window.Show();
            await IdleAsync(window);

            var requests = window.FindControl<ListBox>("ItemTabs")!;
            Assert.IsEmpty(requests.Items.OfType<PullRequest>(),
                "A failed read must not apply the cached listing; the fresh listing is also unavailable.");
            var diagnostics = string.Join('\n', cacheOutput.Lines);
            if (failRead)
                StringAssert.Contains(diagnostics, "Cache read failed (IOException): Storage inspection failed.");
            else
                Assert.IsFalse(diagnostics.Contains("Cache read failed", StringComparison.Ordinal),
                    "A confirmed missing cache is quiet rather than a read failure.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
            temporary.Delete(recursive: true);
        }
    }, TestContext.CancellationToken);
}
