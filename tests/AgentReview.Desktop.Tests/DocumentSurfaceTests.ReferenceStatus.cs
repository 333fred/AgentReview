using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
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
    [DataRow(false)]
    [DataRow(true)]
    public Task PaletteReferenceDoesNotReplaceNewerSameReferenceLookup(bool firstAuthFailure) => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("reference-same-status-").FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new(Guid.NewGuid(), "github.com", "org", "main", GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(repository.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        var firstWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/3"]) => ResolveReferenceAsync(),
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
        var palette = window.FindControl<GoToPalette>("GoTo")!;
        try
        {
            await IdleAsync(window);
            await StartLookup();
            var firstOpen = window.GoToOpenTask!;
            await WaitForSignal(firstWaiting.Task);

            await StartLookup();
            var secondOpen = window.GoToOpenTask!;
            await WaitForSignal(secondWaiting.Task);

            firstRelease.SetResult();
            await WaitForSignal(firstOpen);
            var status = window.FindControl<TextBlock>("Status")!;
            Assert.StartsWith("Looking up org/main#3", status.Text,
                "An older lookup of the same reference must not replace the newer lookup's placeholder.");
            Assert.IsFalse(window.FindControl<Border>("AuthBar")!.IsVisible,
                "An older lookup must not publish its authentication failure over a newer lookup.");

            secondRelease.SetResult();
            await WaitForSignal(secondOpen);
            Assert.AreNotEqual("Looking up org/main#3…", status.Text);
        }
        finally
        {
            firstRelease.TrySetResult();
            secondRelease.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
        return true;

        async Task StartLookup()
        {
            Assert.IsTrue(window.OpenGoTo(GoToSources.All));
            palette.Query.Text = "org/main#3";
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>()
                .Any(item => item.Text == "Add org/main#3 to Main"), window);
            KeyInput.Send(palette.Query, "<CR>");
        }

        async Task<string> ResolveReferenceAsync()
        {
            var call = Interlocked.Increment(ref calls);
            var waiting = call switch
            {
                1 => firstWaiting,
                2 => secondWaiting,
                _ => throw new CommandException("Unexpected additional reference lookup."),
            };
            var release = call == 1 ? firstRelease : secondRelease;
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
            if (call == 1 && firstAuthFailure)
                throw new GitHubAuthException("github.com", "GitHub authentication expired.");
            return """{"number":3,"title":"Added","html_url":"https://github.com/org/main/issues/3"}""";
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("success")]
    [DataRow("missing")]
    [DataRow("item auth")]
    [DataRow("repository auth")]
    public Task PaletteReferenceCompletesAfterOpeningChat(string outcome) => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("reference-chat-status-").FullName;
        var database = Path.Combine(root, "catalog.db");
        var checkout = Path.Combine(root, "checkout");
        var sessionRoot = Path.Combine(root, "sessions");
        var sessionPath = Path.Combine(sessionRoot, "topic");
        Directory.CreateDirectory(sessionPath);
        File.WriteAllText(Path.Combine(sessionPath, "workspace.yaml"),
            $"id: topic\ncwd: {checkout}\nbranch: topic\nrepository: org/main\nname: Session topic\n");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 1),
                WorkspaceItem.ForSession("topic", repository.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failRepository = 0;
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(checkout + "\n"),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/main.git\n"),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/3"]) => ResolveReferenceAsync(),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main", "--jq", ".full_name"]) =>
                Task.FromResult("org/main\n"),
            ("gh", ["pr", "list", ..]) => Task.FromResult("""
                [{"number":1,"title":"Topic","author":{"login":"dev"},"isDraft":false,"headRefName":"topic",
                  "isCrossRepository":false}]
                """),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        }, (endpoint, _) => endpoint.ToLowerInvariant() switch
        {
            "repos/org/main" when Volatile.Read(ref failRepository) != 0 =>
                Task.FromException<string>(new GitHubAuthException("github.com", "GitHub authentication expired.")),
            "repositories/101" or "repos/org/main" =>
                Task.FromResult("""{"id":101,"full_name":"org/main"}"""),
            _ => null,
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: new SessionCatalog(sessionRoot, _ => false), watchers: Watches.Service, time: Time)
            { Width = 1200, Height = 800 };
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

            var pullRequest = window.FindControl<ListBox>("ItemTabs")!.Items.OfType<PullRequest>()
                .Single(item => item.Number == 1);
            var menu = window.BuildItemMenu(window.DescribeItem(pullRequest)!, pinnable: true, pullRequest);
            Assert.AreEqual("Open session: Session topic", ((MenuItem)menu[0]).Header);
            ((MenuItem)menu[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitFor(() => window.FindControl<TextBlock>("ChatTitle")!.Text == "Chat / Session topic", window);

            var status = window.FindControl<TextBlock>("Status")!;
            var lookup = status.Text;
            Assert.StartsWith("Looking up org/main#3", lookup);
            release.SetResult();
            var result = outcome switch
            {
                "missing" => "Couldn't add org/main#3: org/main#3 doesn't exist on github.com, or you don't have access to it.",
                "item auth" or "repository auth" => "Couldn't add org/main#3: GitHub authentication expired.",
                _ => "Added issue org/main#3 to Main.",
            };
            await WaitFor(() => status.Text == result, window);
            Assert.AreEqual(outcome.EndsWith("auth", StringComparison.Ordinal),
                window.FindControl<Border>("AuthBar")!.IsVisible);
            using (var saved = new WorkspaceCatalogStore(database))
            {
                var added = saved.Load().Workspaces.Single(item => item.Id == workspace.Id).Items
                    .Any(item => item is { Kind: WorkspaceItemKind.Issue, Number: 3 });
                Assert.AreEqual(outcome == "success", added);
            }
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
        return true;

        async Task<string> ResolveReferenceAsync()
        {
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
            if (outcome == "missing")
                throw new CommandException("gh: Not Found (HTTP 404)");
            if (outcome == "item auth")
                throw new GitHubAuthException("github.com", "GitHub authentication expired.");
            if (outcome == "repository auth")
                Volatile.Write(ref failRepository, 1);
            return """{"number":3,"title":"Added","html_url":"https://github.com/org/main/issues/3"}""";
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task PaletteReferenceCompletesAfterPaneOnlyNavigation(bool fail) => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("reference-pane-status-").FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new(Guid.NewGuid(), "github.com", "org", "main", GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(repository.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["issue", "view", "42", ..]) => Task.FromResult(
                """{"number":42,"title":"Review","body":"","state":"OPEN","author":{"login":"dev"}}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/3"]) => ResolveReferenceAsync(),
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
            await window.OpenIssueAsync(new Issue(42, "Review", "dev", [])
            {
                Repository = "github.com/org/main",
                RepositoryIdentity = FixtureIdentity("github.com/org/main"),
            });
            await WaitFor(() => window.FindControl<TextBlock>("Status")!.Text?.StartsWith("Issue #42 · ", StringComparison.Ordinal) == true, window);
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));

            var palette = window.FindControl<GoToPalette>("GoTo")!;
            Assert.IsTrue(window.OpenGoTo(GoToSources.All));
            palette.Query.Text = "org/main#3";
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>()
                .Any(item => item.Text == "Add org/main#3 to Main"), window);
            KeyInput.Send(palette.Query, "<CR>");
            await WaitForSignal(waiting.Task);
            var status = window.FindControl<TextBlock>("Status")!;
            Assert.StartsWith("Looking up org/main#3", status.Text);

            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            var lookup = status.Text;
            release.SetResult();
            var result = fail
                ? "Couldn't add org/main#3: org/main#3 doesn't exist on github.com, or you don't have access to it."
                : "Added issue org/main#3 to Main.";
            await WaitFor(() => status.Text == result, window);
            await IdleAsync(window);
            Assert.AreNotEqual(lookup, status.Text, "Pane-only navigation must not leave the lookup placeholder behind.");
            using (var saved = new WorkspaceCatalogStore(database))
            {
                var added = saved.Load().Workspaces.Single(item => item.Id == workspace.Id).Items
                    .Any(item => item is { Kind: WorkspaceItemKind.Issue, Number: 3 });
                Assert.AreEqual(!fail, added);
            }
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
        return true;

        async Task<string> ResolveReferenceAsync()
        {
            waiting.TrySetResult();
            await release.Task.WaitAsync(TestContext.CancellationToken);
            if (fail)
                throw new CommandException("gh: Not Found (HTTP 404)");
            return """{"number":3,"title":"Added","html_url":"https://github.com/org/main/issues/3"}""";
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task PickerReferenceKeepsNewerIssueStatusAcrossLookupAndSave(bool issueBeforeLookupCompletes) =>
        s_session.Dispatch<bool>(async () =>
        {
            var root = Directory.CreateTempSubdirectory("picker-reference-status-").FullName;
            var database = Path.Combine(root, "catalog.db");
            var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
                new(Guid.NewGuid(), "github.com", "org", "main", GitHubId: 101));
            var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(repository.Id)]);
            using (var store = new WorkspaceCatalogStore(database))
            {
                store.Load();
                store.Save(catalog.AddWorkspace(workspace));
            }

            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var service = FixtureService((_, program, args, _) => (program, args) switch
            {
                ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
                ("gh", ["issue", "view", "42", ..]) => Task.FromResult(
                    """{"number":42,"title":"Review","body":"","state":"OPEN","author":{"login":"dev"}}"""),
                ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/3"]) => ResolveReferenceAsync(),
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
                var addItems = window.FindControl<Button>("AddWorkspaceItemsButton")!;
                await WaitFor(() => addItems.IsEnabled, window);
                addItems.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitFor(() => window.WorkspaceItemPicker is { IsVisible: true }, window);
                var picker = window.WorkspaceItemPicker!;
                T Find<T>(string name) where T : Control =>
                    picker.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
                var reference = Find<TextBox>("PickerReference");
                var add = Find<Button>("PickerReferenceAdd");
                var hint = Find<SelectableTextBlock>("PickerHint");
                reference.Text = "org/main#3";
                add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitForSignal(waiting.Task);

                blocker.ExecuteForTesting("BEGIN IMMEDIATE");
                transaction = true;
                var currentEdit = window.CatalogEditsForTesting;
                Task pendingSave;
                if (issueBeforeLookupCompletes)
                {
                    await OpenIssueAndWait();
                    release.SetResult();
                    await WaitFor(() => !ReferenceEquals(currentEdit, window.CatalogEditsForTesting), window);
                    pendingSave = window.CatalogEditsForTesting;
                    Assert.IsFalse(pendingSave.IsCompleted);
                }
                else
                {
                    release.SetResult();
                    await WaitFor(() => !ReferenceEquals(currentEdit, window.CatalogEditsForTesting), window);
                    pendingSave = window.CatalogEditsForTesting;
                    Assert.IsFalse(pendingSave.IsCompleted);
                    await OpenIssueAndWait();
                }

                var status = window.FindControl<TextBlock>("Status")!;
                var issueStatus = status.Text;
                Assert.StartsWith("Issue #42 · ", issueStatus);
                blocker.ExecuteForTesting("COMMIT");
                transaction = false;
                await WaitForSignal(pendingSave);
                await WaitFor(() => hint.Text == "Added issue org/main#3 to Main.", window);
                Assert.AreEqual(issueStatus, status.Text, "The dialog add must not replace newer issue status.");
                using (var saved = new WorkspaceCatalogStore(database))
                    Assert.IsTrue(saved.Load().Workspaces.Single(item => item.Id == workspace.Id).Items
                        .Any(item => item is { Kind: WorkspaceItemKind.Issue, Number: 3 }));
            }
            finally
            {
                release.TrySetResult();
                if (transaction)
                    blocker.ExecuteForTesting("ROLLBACK");
                window.WorkspaceItemPicker?.Close();
                await CloseAsync(window);
                blocker.Dispose();
                Directory.Delete(root, recursive: true);
            }
            return true;

            async Task OpenIssueAndWait()
            {
                await window.OpenIssueAsync(new Issue(42, "Review", "dev", [])
                {
                    Repository = "github.com/org/main",
                    RepositoryIdentity = FixtureIdentity("github.com/org/main"),
                });
                await WaitFor(() => window.FindControl<TextBlock>("Status")!.Text?.StartsWith(
                    "Issue #42 · ", StringComparison.Ordinal) == true, window);
            }

            async Task<string> ResolveReferenceAsync()
            {
                waiting.TrySetResult();
                await release.Task.WaitAsync(TestContext.CancellationToken);
                return """{"number":3,"title":"Added","html_url":"https://github.com/org/main/issues/3"}""";
            }
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task PaletteReferenceRestoresAddedStatusAfterEmptyWorkspaceListing() => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("reference-empty-listing-").FullName;
        var database = Path.Combine(root, "catalog.db");
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", []);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(WorkspaceCatalog.Empty.AddWorkspace(workspace));
        }

        var listingWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseListing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/3"]) =>
                Task.FromResult("""{"number":3,"title":"Added","html_url":"https://github.com/org/main/issues/3"}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main"]) =>
                Task.FromResult("""{"id":101,"full_name":"org/main"}"""),
            ("gh", ["pr" or "issue", "list", ..]) => HoldListingAsync(),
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
            await WaitForSignal(listingWaiting.Task);
            await WaitForSignal(window.GoToOpenTask!);
            Assert.IsNotNull(window.ItemChangeMessage);
            Assert.IsFalse(window.ItemChangeMessage!.IsCompleted);

            releaseListing.SetResult();
            await window.ItemChangeMessage;
            await IdleAsync(window);
            StringAssert.StartsWith(window.FindControl<TextBlock>("Status")!.Text, "Added",
                "The successful first listing must not permanently replace the palette add's result.");
            using var saved = new WorkspaceCatalogStore(database);
            Assert.IsTrue(saved.Load().Workspaces.Single(item => item.Id == workspace.Id).Items
                .Any(item => item is { Kind: WorkspaceItemKind.Issue, Number: 3 }));
        }
        finally
        {
            releaseListing.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
        return true;

        async Task<string> HoldListingAsync()
        {
            listingWaiting.TrySetResult();
            await releaseListing.Task.WaitAsync(TestContext.CancellationToken);
            return "[]";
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
