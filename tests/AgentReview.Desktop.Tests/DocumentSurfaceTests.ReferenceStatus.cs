using Avalonia.Controls;
using Avalonia.Interactivity;
using AgentReview.Core;
using AgentReview.Desktop.Palette;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    [TestMethod]
    public Task PaletteReferenceDoesNotReplaceNewerIssueStatus() => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("reference-review-status-").FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new(Guid.NewGuid(), "github.com", "org", "main", GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(repository.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        var referenceWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reference = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var issueWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var issueDetails = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/3"]) => WaitForReference(),
            ("gh", ["issue", "view", "42", ..]) => WaitForIssue(),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main", "--jq", ".full_name"]) =>
                Task.FromResult("org/main\n"),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        }, (endpoint, _) => endpoint.ToLowerInvariant() switch
        {
            "repositories/101" or "repos/org/main" =>
                Task.FromResult("""{"id":101,"full_name":"org/main"}"""),
            _ => null,
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            Assert.IsTrue(window.OpenGoTo(GoToSources.All));
            palette.Query.Text = "org/main#3";
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>()
                .Any(item => item.Text == "Add org/main#3 to Main"), window);
            KeyInput.Send(palette.Query, "<CR>");
            await WaitForSignal(referenceWaiting.Task);

            var issue = new Issue(42, "Review", "dev", [])
            {
                Repository = "github.com/org/main",
                RepositoryIdentity = FixtureIdentity("github.com/org/main"),
            };
            var opening = window.OpenIssueAsync(issue);
            await WaitForSignal(issueWaiting.Task);
            var status = window.FindControl<TextBlock>("Status")!;
            Assert.AreEqual("Loading issue #42...", status.Text);

            var previousEdit = window.CatalogEditsForTesting;
            reference.SetResult("""
                {"number":3,"title":"Added","html_url":"https://github.com/org/main/issues/3"}
                """);
            await WaitFor(() => !ReferenceEquals(previousEdit, window.CatalogEditsForTesting), window);
            await WaitForSignal(window.CatalogEditsForTesting);
            Assert.AreEqual("Loading issue #42...", status.Text,
                "The palette add must not replace a newer issue load's status.");

            issueDetails.SetResult("""{"number":42,"title":"Review","author":{"login":"dev"},"labels":[],"state":"OPEN"}""");
            await WaitForSignal(opening);
            await WaitFor(() => status.Text?.StartsWith("Issue #42 · ", StringComparison.Ordinal) == true, window);
            var issueStatus = status.Text;
            Assert.IsTrue(issueStatus?.StartsWith("Issue #42 · ", StringComparison.Ordinal) == true);
            using (var saved = new WorkspaceCatalogStore(database))
                Assert.IsTrue(saved.Load().Workspaces.Single(item => item.Id == workspace.Id).Items
                    .Any(item => item is { Kind: WorkspaceItemKind.Issue, Number: 3 }));
            Assert.AreEqual(issueStatus, status.Text);
        }
        finally
        {
            reference.TrySetResult("""{"number":3,"title":"Added","html_url":"https://github.com/org/main/issues/3"}""");
            issueDetails.TrySetResult("""{"number":42,"title":"Review","author":{"login":"dev"},"labels":[],"state":"OPEN"}""");
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
        return true;

        async Task<string> WaitForReference()
        {
            referenceWaiting.TrySetResult();
            return await reference.Task.WaitAsync(TestContext.CancellationToken);
        }

        async Task<string> WaitForIssue()
        {
            issueWaiting.TrySetResult();
            return await issueDetails.Task.WaitAsync(TestContext.CancellationToken);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task PaletteReferenceKeepsNewWorkspaceStatusAcrossSave() => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("reference-workspace-status-").FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new(Guid.NewGuid(), "github.com", "org", "main", GitHubId: 101));
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(repository.Id)]);
        var other = new WorkspaceRecord(Guid.NewGuid(), "Other", [WorkspaceItem.ForRepository(repository.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(main).AddWorkspace(other));
        }

        var referenceWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reference = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/3"]) => WaitForReference(),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main", "--jq", ".full_name"]) =>
                Task.FromResult("org/main\n"),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        }, (endpoint, _) => endpoint.ToLowerInvariant() switch
        {
            "repositories/101" or "repos/org/main" =>
                Task.FromResult("""{"id":101,"full_name":"org/main"}"""),
            _ => null,
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            Assert.IsTrue(window.OpenGoTo(GoToSources.All));
            palette.Query.Text = "org/main#3";
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>()
                .Any(item => item.Text == "Add org/main#3 to Main"), window);
            KeyInput.Send(palette.Query, "<CR>");
            await WaitForSignal(referenceWaiting.Task);

            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            rail.SelectedItem = rail.Items.OfType<WorkspaceEntry>().Single(entry => entry.Id == other.Id);
            await WaitFor(() => ((WorkspaceEntry)rail.SelectedItem!).Id == other.Id
                && window.FindControl<TextBlock>("Status")!.Text?.Contains("open pull requests", StringComparison.Ordinal) == true, window);
            var newerStatus = window.FindControl<TextBlock>("Status")!.Text;

            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var previousEdit = window.CatalogEditsForTesting;
            reference.SetResult("""
                {"number":3,"title":"Added","html_url":"https://github.com/org/main/issues/3"}
                """);
            await WaitFor(() => !ReferenceEquals(previousEdit, window.CatalogEditsForTesting), window);
            var pendingSave = window.CatalogEditsForTesting;
            Assert.IsFalse(pendingSave.IsCompleted);

            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(pendingSave);
            await IdleAsync(window);

            Assert.AreEqual(other.Id, ((WorkspaceEntry)rail.SelectedItem!).Id);
            Assert.AreEqual(newerStatus, window.FindControl<TextBlock>("Status")!.Text,
                "The add's blocked catalog save must not reclaim status from the selected workspace.");
            using (var saved = new WorkspaceCatalogStore(database))
                Assert.IsTrue(saved.Load().Workspaces.Single(item => item.Id == main.Id).Items
                    .Any(item => item is { Kind: WorkspaceItemKind.Issue, Number: 3 }));
        }
        finally
        {
            reference.TrySetResult("""{"number":3,"title":"Added","html_url":"https://github.com/org/main/issues/3"}""");
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
            blocker.Dispose();
            Directory.Delete(root, recursive: true);
        }
        return true;

        async Task<string> WaitForReference()
        {
            referenceWaiting.TrySetResult();
            return await reference.Task.WaitAsync(TestContext.CancellationToken);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task StalePaletteReferenceAuthFailureDoesNotShowBanner() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new(Guid.NewGuid(), "github.com", "org", "main", GitHubId: 101));
        var first = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(repository.Id)]);
        var second = new WorkspaceRecord(Guid.NewGuid(), "Other", [WorkspaceItem.ForRepository(repository.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(first).AddWorkspace(second));
        }

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/3"]) => FailReferenceAsync(),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            Assert.IsTrue(window.OpenGoTo(GoToSources.All));
            palette.Query.Text = "org/main#3";
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>()
                .Any(item => item.Text == "Add org/main#3 to Main"), window);
            KeyInput.Send(palette.Query, "<CR>");
            await WaitForSignal(waiting.Task);

            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            rail.SelectedItem = rail.Items.OfType<WorkspaceEntry>().Single(entry => entry.Id == second.Id);
            await WaitFor(() => ((WorkspaceEntry)rail.SelectedItem!).Id == second.Id
                && window.FindControl<TextBlock>("Status")!.Text?.Contains("open pull requests", StringComparison.Ordinal) == true, window);
            var newerStatus = window.FindControl<TextBlock>("Status")!.Text;

            release.SetResult();
            await IdleAsync(window);
            Assert.IsFalse(window.FindControl<Border>("AuthBar")!.IsVisible);
            Assert.AreEqual(newerStatus, window.FindControl<TextBlock>("Status")!.Text);
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
        }
        return true;

        async Task<string> FailReferenceAsync()
        {
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
            throw new GitHubAuthException("github.com", "GitHub authentication expired.");
        }
    }, TestContext.CancellationToken);
}
