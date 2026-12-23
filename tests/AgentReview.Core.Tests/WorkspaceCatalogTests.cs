using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Core.Tests;

[TestClass]
public sealed class WorkspaceCatalogTests
{
    [TestMethod]
    public void ComposedWorkspacesRoundTripAndShareRepositories()
    {
        using var directory = new TemporaryDirectory();
        using var store = new WorkspaceCatalogStore(Path.Combine(directory.Root, "nested", "catalog.db"));
        store.Load();
        var (catalog, parser) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord("github.com/1", "example", "parser"));
        (catalog, var local) = catalog.AddRepository(new RepositoryRecord("github.com/1", "example", "parser", Path.Combine(directory.Root, "parser")));
        Assert.AreEqual(parser.Id, local.Id);
        Assert.AreEqual(Path.Combine(directory.Root, "parser"), local.LocalPath);

        var review = new WorkspaceRecord(Guid.NewGuid(), "Review", []);
        var empty = new WorkspaceRecord(Guid.NewGuid(), "Scratch", []);
        catalog = catalog.AddWorkspace(review).AddWorkspace(empty)
            .AddItem(review.Id, WorkspaceItem.ForPullRequest(parser.Id, 42))
            .AddItem(review.Id, WorkspaceItem.ForPullRequest(parser.Id, 42))
            .AddItem(review.Id, WorkspaceItem.ForIssue(parser.Id, 7))
            .AddItem(review.Id, WorkspaceItem.ForSession("session-1"));
        Assert.HasCount(3, catalog.Workspaces[0].Items);

        store.Save(catalog);
        using var reopened = new WorkspaceCatalogStore(store.FilePath);
        var reloaded = reopened.Load();

        CollectionAssert.AreEqual(catalog.Repositories, reloaded.Repositories);
        CollectionAssert.AreEqual(new[] { "Review", "Scratch" }, reloaded.Workspaces.Select(w => w.Name).ToArray());
        Assert.IsEmpty(reloaded.Workspaces[1].Items);
        CollectionAssert.AreEqual(catalog.Workspaces[0].Items, reloaded.Workspaces[0].Items);
        Assert.AreEqual("Review", reloaded.WorkspacesContaining(WorkspaceItemKind.PullRequest, parser.Id, 42).Single().Name);

        var removed = reloaded.RemoveItem(review.Id, reloaded.Workspaces[0].Items[0].Id);
        Assert.IsEmpty(removed.WorkspacesContaining(WorkspaceItemKind.PullRequest, parser.Id, 42));
    }

    [TestMethod]
    public void SavesWriteOnlyTheRowsThatChanged()
    {
        using var directory = new TemporaryDirectory();
        using var store = new WorkspaceCatalogStore(Path.Combine(directory.Root, "catalog.db"));
        var catalog = store.Load();
        for (var i = 0; i < 20; i++)
        {
            (catalog, var repository) = catalog.AddRepository(
                new RepositoryRecord($"github.com/{i + 1}", "example", $"repo{i}"));
            catalog = catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), $"W{i}",
                [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForIssue(repository.Id, 1)]));
        }

        store.Save(catalog);
        Assert.AreEqual(80, store.LastSaveChanges);

        var renamed = catalog.UpdateWorkspace(catalog.Workspaces[3].Id, w => w with { Name = "Renamed" });
        store.Save(renamed);
        Assert.AreEqual(1, store.LastSaveChanges);

        var reordered = renamed.UpdateWorkspace(renamed.Workspaces[5].Id, w => w with { Items = [.. w.Items.Reverse()] });
        store.Save(reordered);
        Assert.AreEqual(4, store.LastSaveChanges);

        store.Save(reordered);
        Assert.AreEqual(0, store.LastSaveChanges);

        using var reopened = new WorkspaceCatalogStore(store.FilePath);
        var reloaded = reopened.Load();
        Assert.AreEqual("Renamed", reloaded.Workspaces[3].Name);
        CollectionAssert.AreEqual(reordered.Workspaces[5].Items, reloaded.Workspaces[5].Items);
    }

    [TestMethod]
    public void IdentitiesCanMoveBetweenRepositoriesInOneSave()
    {
        using var directory = new TemporaryDirectory();
        using var store = new WorkspaceCatalogStore(Path.Combine(directory.Root, "catalog.db"));
        store.Load();
        var first = RepositoryRecord.Local(Path.Combine(directory.Root, "a"));
        var second = RepositoryRecord.Local(Path.Combine(directory.Root, "b"));
        var catalog = new WorkspaceCatalog([first, second], []);
        store.Save(catalog);

        var swapped = new WorkspaceCatalog([first with { LocalPath = second.LocalPath },
            second with { LocalPath = first.LocalPath }], []);
        store.Save(swapped);

        using var reopened = new WorkspaceCatalogStore(store.FilePath);
        CollectionAssert.AreEqual(swapped.Repositories, reopened.Load().Repositories);
    }

    [TestMethod]
    public void SavesDoNotOverwriteChangesFromAnotherStore()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "catalog.db");
        using var first = new WorkspaceCatalogStore(path);
        first.Load();
        first.Save(WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "One", [])));

        using var second = new WorkspaceCatalogStore(path);
        var catalog = second.Load();
        second.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Two", [])));

        Assert.ThrowsExactly<InvalidOperationException>(() => first.Save(WorkspaceCatalog.Empty));
        using var unloaded = new WorkspaceCatalogStore(path);
        Assert.ThrowsExactly<InvalidOperationException>(() => unloaded.Save(WorkspaceCatalog.Empty));

        using var reopened = new WorkspaceCatalogStore(path);
        Assert.HasCount(2, reopened.Load().Workspaces);
    }

    [TestMethod]
    public void ConflictingRepositoryIdentitiesAreRejected()
    {
        var path = Path.GetFullPath("parser");
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord("github.com/1", "example", "old", path));
        Assert.ThrowsExactly<InvalidOperationException>(() => catalog.AddRepository(
            new RepositoryRecord("github.com/2", "example", "new", path)));

        Assert.ThrowsExactly<ArgumentException>(() => catalog.AddRepository(
            new RepositoryRecord("github.com/1", "example", null, Path.GetFullPath("other"))));
        Assert.ThrowsExactly<ArgumentException>(() => catalog.AddRepository(
            new RepositoryRecord("github.com/1", "a/b", "c")));
    }

    [TestMethod]
    public void RepositoriesHoldSeveralCheckoutsAcrossSaves()
    {
        using var directory = new TemporaryDirectory();
        var main = Path.Combine(directory.Root, "parser");
        var tree = Path.Combine(directory.Root, "parser-tree");
        var third = Path.Combine(directory.Root, "parser-third");
        var (catalog, parser) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord("github.com/1", "example", "parser", main));
        (catalog, var attached) = catalog.AddRepository(
            new RepositoryRecord("github.com/1", "example", "parser", tree + Path.DirectorySeparatorChar));
        (catalog, _) = catalog.AddRepository(new RepositoryRecord("github.com/1", "example", "parser", third));
        Assert.AreEqual(parser.Id, attached.Id, "Another checkout of a known remote joins its repository.");
        Assert.HasCount(1, catalog.Repositories);
        CollectionAssert.AreEqual(new[] { main, tree, third }, catalog.Repositories[0].Checkouts.ToArray());
        Assert.AreEqual(parser.Id, catalog.FindRepositoryByPath(tree)!.Id);

        var path = Path.Combine(directory.Root, "catalog.db");
        using (var store = new WorkspaceCatalogStore(path))
        {
            store.Load();
            store.Save(catalog);
        }

        using (var store = new WorkspaceCatalogStore(path))
        {
            catalog = store.Load();
            CollectionAssert.AreEqual(new[] { tree, third }, catalog.Repositories[0].OtherCheckouts);
            catalog = catalog.SetPrimaryCheckout(parser.Id, third).RemoveCheckout(parser.Id, main);
            store.Save(catalog);
        }

        using (var store = new WorkspaceCatalogStore(path))
        {
            var reloaded = store.Load().Repositories.Single();
            Assert.AreEqual(third, reloaded.LocalPath);
            CollectionAssert.AreEqual(new[] { tree }, reloaded.OtherCheckouts);
            var remoteOnly = store.Load().RemoveCheckout(parser.Id, tree).RemoveCheckout(parser.Id, third).Repositories.Single();
            Assert.IsNull(remoteOnly.LocalPath);
            Assert.IsEmpty(remoteOnly.OtherCheckouts);
        }

        var local = WorkspaceCatalog.Empty.AddRepository(RepositoryRecord.Local(main));
        Assert.ThrowsExactly<InvalidOperationException>(() => local.Catalog.RemoveCheckout(local.Repository.Id, main));
        Assert.ThrowsExactly<ArgumentException>(() => local.Catalog.SetPrimaryCheckout(local.Repository.Id, tree));
        var duplicate = new WorkspaceCatalog([parser with { OtherCheckouts = [main] }], []);
        using var invalid = new WorkspaceCatalogStore(Path.Combine(directory.Root, "invalid.db"));
        invalid.Load();
        Assert.ThrowsExactly<InvalidDataException>(() => invalid.Save(duplicate));
    }

    [TestMethod]
    public void ItemCheckoutsAndTheFinishedItemFilterSurviveEachOthersSaves()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "catalog.db");
        var main = Path.Combine(directory.Root, "parser");
        var tree = Path.Combine(directory.Root, "parser-tree");
        var (catalog, parser) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord("github.com/1", "example", "parser", main) { OtherCheckouts = [tree] });
        var issue = WorkspaceItem.ForIssue(parser.Id, 3);
        var request = WorkspaceItem.ForPullRequest(parser.Id, 4);
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Review", [issue, request]) { HideFinishedItems = true };
        using (var store = new WorkspaceCatalogStore(path))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
            store.Save(store.Load().SetItemCheckout(workspace.Id, issue.Id, tree).SetItemCheckout(workspace.Id, request.Id, tree));
        }

        using (var store = new WorkspaceCatalogStore(path))
        {
            var loaded = store.Load().Workspaces.Single();
            Assert.IsTrue(loaded.HideFinishedItems, "Assigning a checkout must keep the workspace's filter.");
            CollectionAssert.AreEqual(new[] { tree, tree }, loaded.Items.Select(item => item.Checkout).ToArray());
            store.Save(store.Load().UpdateWorkspace(workspace.Id, record => record with { HideFinishedItems = false }));
        }

        using var reopened = new WorkspaceCatalogStore(path);
        var reloaded = reopened.Load().Workspaces.Single();
        Assert.IsFalse(reloaded.HideFinishedItems);
        CollectionAssert.AreEqual(new[] { tree, tree }, reloaded.Items.Select(item => item.Checkout).ToArray(),
            "Changing the filter must keep the items' checkouts.");
    }

    [TestMethod]
    public void NameBasedCatalogsAreDiscardedOnSave()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "catalog.db");
        var main = Path.Combine(directory.Root, "parser");
        var (catalog, parser) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord("github.com/1", "example", "parser", main));
        using (var store = new WorkspaceCatalogStore(path))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new(Guid.NewGuid(), "Old", [WorkspaceItem.ForRepository(parser.Id)])));
            store.ExecuteForTesting("PRAGMA user_version = 3");
        }

        using (var store = new WorkspaceCatalogStore(path))
        {
            Assert.IsEmpty(store.Load().Workspaces);
            store.Save(catalog.AddWorkspace(new(Guid.NewGuid(), "New", [WorkspaceItem.ForRepository(parser.Id)])));
        }

        using var upgraded = new WorkspaceCatalogStore(path);
        Assert.AreEqual("New", upgraded.Load().Workspaces.Single().Name);
    }

    [TestMethod]
    public void SessionsAreIdentifiedBySessionIdAlone()
    {
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord("github.com/1", "example", "parser"));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Work", []);
        catalog = catalog.AddWorkspace(workspace)
            .AddItem(workspace.Id, WorkspaceItem.ForSession("s1"))
            .AddItem(workspace.Id, WorkspaceItem.ForSession("s1", repository.Id));

        Assert.HasCount(1, catalog.Workspaces[0].Items);
        Assert.AreEqual("Work",
            catalog.WorkspacesContaining(WorkspaceItemKind.Session, repository.Id, session: "s1").Single().Name);
    }

    [TestMethod]
    public void LocalRepositoryThatGainsAGitHubRemoteJoinsItsRecordWithItsItems()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "parser");
        var tree = Path.Combine(directory.Root, "parser-tree");
        var (catalog, local) = WorkspaceCatalog.Empty.AddRepository(RepositoryRecord.Local(path) with { OtherCheckouts = [tree] });
        (catalog, var remote) = catalog.AddRepository(new RepositoryRecord("github.com/1", "example", "parser-renamed"));
        var session = WorkspaceItem.ForSession("s1", local.Id);
        var work = new WorkspaceRecord(Guid.NewGuid(), "Work", [
            WorkspaceItem.ForRepository(local.Id), session, WorkspaceItem.ForRepository(remote.Id), WorkspaceItem.ForPullRequest(remote.Id, 4)]);
        catalog = catalog.AddWorkspace(work);

        (catalog, var joined) = catalog.AddRepository(new RepositoryRecord("github.com/1", "example", "parser", path));

        Assert.AreEqual(remote.Id, joined.Id);
        Assert.AreEqual("github.com/example/parser-renamed", catalog.FindRepository(remote.Id)!.Slug,
            "The record keeps its name; the one read from the checkout may be older.");
        Assert.IsNull(catalog.FindRepository(local.Id));
        CollectionAssert.AreEqual(new[] { path, tree }, catalog.FindRepository(remote.Id)!.Checkouts.ToArray());
        var items = catalog.Workspaces.Single().Items;
        CollectionAssert.AreEqual(new[] { WorkspaceItemKind.Repository, WorkspaceItemKind.Session, WorkspaceItemKind.PullRequest },
            items.Select(item => item.Kind).ToArray());
        Assert.IsTrue(items.All(item => item.RepositoryId == remote.Id));
        Assert.AreEqual(session.Id, items[1].Id);

        using var store = new WorkspaceCatalogStore(Path.Combine(directory.Root, "catalog.db"));
        store.Load();
        store.Save(catalog);
    }

    [TestMethod]
    public void WorkspacesOpenTheirFirstRepositoryWithACheckout()
    {
        var (catalog, remote) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord("github.com/2", "example", "docs"));
        (catalog, var local) = catalog.AddRepository(RepositoryRecord.Local(Path.GetFullPath("parser")));
        var mixed = new WorkspaceRecord(Guid.NewGuid(), "Mixed", [
            WorkspaceItem.ForPullRequest(remote.Id, 1), WorkspaceItem.ForRepository(remote.Id),
            WorkspaceItem.ForRepository(local.Id)]);
        var remoteOnly = new WorkspaceRecord(Guid.NewGuid(), "Remote", [WorkspaceItem.ForRepository(remote.Id)]);
        catalog = catalog.AddWorkspace(mixed).AddWorkspace(remoteOnly);

        Assert.AreEqual(local, catalog.PrimaryRepository(mixed));
        Assert.AreEqual(remote, catalog.PrimaryRepository(remoteOnly));
        Assert.IsNull(catalog.PrimaryRepository(new WorkspaceRecord(Guid.NewGuid(), "Empty", [])));
    }

    [TestMethod]
    public void MovedItemsAndWorkspacesKeepTheirOrderAcrossSaves()
    {
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord("github.com/2", "example", "docs"));
        var one = WorkspaceItem.ForPullRequest(repository.Id, 1);
        var two = WorkspaceItem.ForPullRequest(repository.Id, 2);
        var three = WorkspaceItem.ForPullRequest(repository.Id, 3);
        var first = new WorkspaceRecord(Guid.NewGuid(), "First", [WorkspaceItem.ForRepository(repository.Id), one, two, three]);
        var second = new WorkspaceRecord(Guid.NewGuid(), "Second", []);
        catalog = catalog.AddWorkspace(first).AddWorkspace(second);
        var before = catalog;
        catalog = catalog.MoveItem(first.Id, three.Id, one.Id, after: false).MoveItem(first.Id, one.Id, two.Id, after: true)
            .MoveWorkspace(second.Id, first.Id, after: false);

        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "catalog.db");
        using (var store = new WorkspaceCatalogStore(path))
        {
            store.Load();
            store.Save(before);
            store.Save(catalog);
        }

        using var reopened = new WorkspaceCatalogStore(path);
        var loaded = reopened.Load();
        CollectionAssert.AreEqual(new[] { "Second", "First" }, loaded.Workspaces.Select(workspace => workspace.Name).ToArray());
        CollectionAssert.AreEqual(new int?[] { null, 3, 2, 1 }, loaded.Workspaces[1].Items.Select(item => item.Number).ToArray());
        Assert.ThrowsExactly<ArgumentException>(() => catalog.MoveItem(first.Id, one.Id, one.Id, after: true));
    }

    [TestMethod]
    public void RemovingARepositoryRemovesItsItemsButKeepsSessions()
    {
        var (catalog, removed) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord("github.com/2", "example", "docs"));
        (catalog, var kept) = catalog.AddRepository(new RepositoryRecord("github.com/1", "example", "parser"));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Work", [
            WorkspaceItem.ForRepository(removed.Id), WorkspaceItem.ForPullRequest(removed.Id, 3),
            WorkspaceItem.ForIssue(removed.Id, 4), WorkspaceItem.ForSession("s1", removed.Id),
            WorkspaceItem.ForRepository(kept.Id)]);
        var other = new WorkspaceRecord(Guid.NewGuid(), "Other", [WorkspaceItem.ForRepository(kept.Id)]);
        catalog = catalog.AddWorkspace(workspace).AddWorkspace(other);
        CollectionAssert.AreEquivalent(new[] { "Work" }, catalog.WorkspacesUsing(removed.Id).Select(w => w.Name).ToArray());

        var before = catalog;
        catalog = catalog.RemoveRepository(removed.Id);
        catalog.Validate();
        using var directory = new TemporaryDirectory();
        using (var store = new WorkspaceCatalogStore(Path.Combine(directory.Root, "catalog.db")))
        {
            store.Load();
            store.Save(before);
            store.Save(catalog);
        }

        using (var reopened = new WorkspaceCatalogStore(Path.Combine(directory.Root, "catalog.db")))
        {
            catalog = reopened.Load();
        }

        Assert.AreEqual(kept, catalog.Repositories.Single());
        var items = catalog.Workspaces[0].Items;
        Assert.HasCount(2, items);
        Assert.AreEqual(WorkspaceItemKind.Session, items[0].Kind);
        Assert.IsNull(items[0].RepositoryId);
        Assert.AreEqual(kept.Id, items[1].RepositoryId);
        Assert.IsEmpty(catalog.WorkspacesUsing(removed.Id));
    }

    [TestMethod]
    public void InvalidCatalogsAreNotSaved()
    {
        using var directory = new TemporaryDirectory();
        using var store = new WorkspaceCatalogStore(Path.Combine(directory.Root, "catalog.db"));
        store.Load();
        var catalog = WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Broken",
            [WorkspaceItem.ForPullRequest("github.com/99", 1)]));
        var (withRepository, repository) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord("github.com/1", "example", "parser"));
        var shared = WorkspaceItem.ForIssue(repository.Id, 1);

        Assert.ThrowsExactly<InvalidDataException>(() => store.Save(catalog));
        Assert.ThrowsExactly<InvalidDataException>(() => store.Save(WorkspaceCatalog.Empty.AddWorkspace(
            new WorkspaceRecord(Guid.NewGuid(), "Nul\0name", []))));
        Assert.ThrowsExactly<InvalidDataException>(() => store.Save(withRepository
            .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "One", [shared]))
            .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Two", [shared]))));
        Assert.ThrowsExactly<ArgumentException>(() => WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord("bücher.example/1", "o", "n")));
        Assert.IsFalse(File.Exists(store.FilePath));
    }

    [TestMethod]
    public void InPlaceEditsOfALoadedCatalogAreSaved()
    {
        using var directory = new TemporaryDirectory();
        using var store = Seeded(directory.Root);
        var catalog = store.Load();
        catalog.Workspaces[0] = catalog.Workspaces[0] with { Name = "Edited" };
        store.Save(catalog);
        catalog.Workspaces[0] = catalog.Workspaces[0] with { Name = "Edited again" };
        store.Save(catalog);

        Assert.AreEqual(1, store.LastSaveChanges);
        using var reopened = new WorkspaceCatalogStore(store.FilePath);
        Assert.AreEqual("Edited again", reopened.Load().Workspaces[0].Name);
        store.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => store.Load());
    }

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("INSERT INTO workspace_items VALUES ((SELECT id FROM workspaces), 9, randomblob(16), 1, 'github.com/999', 1, NULL, NULL)")]
    [DataRow("INSERT INTO workspace_items VALUES ((SELECT id FROM workspaces), 9, randomblob(16), 7, NULL, NULL, 's', NULL)")]
    [DataRow("INSERT INTO workspace_items SELECT workspace_id, 9, randomblob(16), kind, repository_id, number, NULL, NULL FROM workspace_items")]
    [DataRow("INSERT INTO repositories VALUES ('github.com/1', 'Example', 'Parser', NULL, 1)")]
    public void TheSchemaRejectsRowsThatBypassValidation(string sql)
    {
        using var directory = new TemporaryDirectory();
        using var store = Seeded(directory.Root);

        Assert.ThrowsExactly<InvalidDataException>(() => store.ExecuteForTesting(sql));
    }

    [TestMethod]
    [DataRow("UPDATE repositories SET local_path = 'relative'")]
    [DataRow("UPDATE workspaces SET id = randomblob(15)")]
    [DataRow("PRAGMA user_version = 5")]
    [DataRow("INSERT INTO workspace_items VALUES (randomblob(16), 0, randomblob(16), 3, NULL, NULL, 's', NULL)")]
    [DataRow("UPDATE workspace_items SET number = 5000000000")]
    [DataRow("CREATE TABLE stray (x); PRAGMA user_version = 0")]
    public void CorruptOrNewerCatalogsAreNotLoaded(string sql)
    {
        using var directory = new TemporaryDirectory();
        using (var store = Seeded(directory.Root))
        {
            store.ExecuteForTesting("PRAGMA ignore_check_constraints = ON; PRAGMA foreign_keys = OFF; " + sql);
        }

        using var reopened = new WorkspaceCatalogStore(Path.Combine(directory.Root, "catalog.db"));
        Assert.ThrowsExactly<InvalidDataException>(() => reopened.Load());
    }

    private static WorkspaceCatalogStore Seeded(string root)
    {
        var store = new WorkspaceCatalogStore(Path.Combine(root, "catalog.db"));
        store.Load();
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord("github.com/1", "example", "parser", Path.Combine(root, "p")));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Review", [WorkspaceItem.ForIssue(repository.Id, 3)]);
        store.Save(catalog.AddWorkspace(workspace));
        return store;
    }
}

internal sealed class TemporaryDirectory : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("workspace-catalog-").FullName;

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
