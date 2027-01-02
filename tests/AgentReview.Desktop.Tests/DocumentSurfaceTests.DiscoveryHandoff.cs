using System.Collections.Concurrent;
using System.Text.Json;
using AgentReview.Core;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AgentReview.Desktop.Editor;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    /// <summary>GitHub's answers to target lookups, any of which can be held so a test chooses when it finishes.</summary>
    private sealed class TargetLookups
    {
        private readonly ConcurrentDictionary<string, Func<Task<string>>> _answers = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentQueue<(TaskCompletionSource Waiting, TaskCompletionSource Release)> _holds = [];
        private readonly ConcurrentDictionary<string, ConcurrentQueue<(TaskCompletionSource Waiting, TaskCompletionSource Release)>> _endpointHolds =
            new(StringComparer.OrdinalIgnoreCase);

        public string? HeldEndpoint { get; set; }

        public void Answer(string endpoint, string json) => _answers[endpoint] = () => Task.FromResult(json);

        public void Fail(string endpoint, Exception error) => _answers[endpoint] = () => Task.FromException<string>(error);

        /// <summary>Holds the next lookup of <see cref="HeldEndpoint"/> until released.</summary>
        public (TaskCompletionSource Waiting, TaskCompletionSource Release) Hold()
        {
            var gate = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            _holds.Enqueue(gate);
            return gate;
        }

        /// <summary>Holds the next lookup of <paramref name="endpoint"/> until released, apart from any other endpoint's.</summary>
        public (TaskCompletionSource Waiting, TaskCompletionSource Release) Hold(string endpoint)
        {
            var gate = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            _endpointHolds.GetOrAdd(endpoint, _ => new()).Enqueue(gate);
            return gate;
        }

        public Task<string>? Respond(string endpoint, CancellationToken token)
        {
            _answers.TryGetValue(endpoint, out var answer);
            if (_endpointHolds.TryGetValue(endpoint, out var holds) && holds.TryDequeue(out var held))
                return HeldAsync(held, answer);
            if (string.Equals(endpoint, HeldEndpoint, StringComparison.OrdinalIgnoreCase) && _holds.TryDequeue(out var gate))
                return HeldAsync(gate, answer);
            return answer?.Invoke();
        }

        private static async Task<string> HeldAsync((TaskCompletionSource Waiting, TaskCompletionSource Release) gate,
            Func<Task<string>>? answer)
        {
            gate.Waiting.TrySetResult();
            await gate.Release.Task;
            return await (answer?.Invoke() ?? throw new CommandException("No answer for a held lookup."));
        }
    }

    /// <param name="linkedIssues">
    /// The linked issues page GitHub gives for a repository, as host/owner/name, and pull request number; by default none,
    /// under the ID the fixture gives that name.
    /// </param>
    private ReviewWindow HandoffWindow(string database, TargetLookups lookups, bool failLinkedIssues = false,
        string? checkout = null, Func<string, int, string>? linkedIssues = null, IDiscoveryProvider? notifications = null) =>
        new(null, FixtureService((_, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) when checkout is not null => Task.FromResult(checkout + "\n"),
            ("git", ["remote"]) when checkout is not null => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) when checkout is not null => Task.FromResult("https://github.com/org/main.git\n"),
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["api", "graphql", ..]) when IsLinkedIssuesQuery(args, out var repository, out var number, out _) => failLinkedIssues
                ? Task.FromException<string>(new CommandException("gh: links unavailable"))
                : Task.FromResult(linkedIssues?.Invoke(repository, number)
                    ?? LinkedIssuesPage(FixtureRepositoryId(repository["github.com/".Length..]), number, [])),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        }, lookups.Respond), new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time,
            discovery: notifications is null ? null : [notifications, PlaceholderDiscoveryProvider.Insertions]);

    private static string ItemJson(string repository, int number, string title, bool pullRequest = false) =>
        $$"""{"number":{{number}},"title":"{{JsonEncodedText.Encode(title)}}","html_url":"https://github.com/{{repository}}/{{(pullRequest ? "pull" : "issues")}}/{{number}}"{{(pullRequest ? ""","pull_request":{}""" : "")}}}""";

    private static string Snapshot(WorkspaceCatalog catalog) => string.Join("\n",
        catalog.Repositories.Select(repository => $"R {repository.Id} {repository.Host}/{repository.GitHubId} {repository.Slug} {repository.LocalPath}")
            .Concat(catalog.Workspaces.Select(workspace => $"W {workspace.Id} {workspace.Name} " + string.Join(",",
                workspace.Items.Select(item => $"{item.Kind}:{item.RepositoryId}:{item.Number}")))));

    private static WorkspaceCatalog Saved(string database)
    {
        using var store = new WorkspaceCatalogStore(database);
        return store.Load();
    }

    private static (WorkspaceItemKind, Guid?, int?)[] Items(WorkspaceCatalog catalog, Guid workspace) =>
        [.. catalog.Workspaces.Single(entry => entry.Id == workspace).Items.Select(item => (item.Kind, item.RepositoryId, item.Number))];

    private static readonly GitHubItemTarget s_destIssue =
        new("github.com", 113, 3, WorkspaceItemKind.Issue, "Crash", "org/dest");

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task DiscoveryAddsItemsWithoutMovingTheWindow(bool fromDestination) => s_session.Dispatch(async Task<bool> () =>
    {
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", []);
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [main, dest]));
        var lookups = new TargetLookups();
        lookups.Answer("repos/org/dest/issues/3", ItemJson("org/dest", 3, "Crash"));
        var window = HandoffWindow(database, lookups);
        window.Show();
        try
        {
            await IdleAsync(window);
            if (fromDestination)
                SelectDestination(window, "Notifications");

            var added = await window.AddDiscoveryItemAsync(dest.Id, s_destIssue, TestContext.CancellationToken);
            await IdleAsync(window);
            Assert.AreEqual(new DiscoveryHandoffResult(DiscoveryHandoffOutcome.Added, "Added issue org/dest#3 to Dest."), added);
            Assert.AreEqual(fromDestination ? "Notifications" : null, ShownDestination(window));
            Assert.AreEqual(fromDestination ? null : "Main", ShownWorkspace(window));
            Assert.AreEqual("Main", window.FindControl<TextBlock>("WorkspaceTitle")!.Text, "The active workspace stays.");

            // The repository wasn't in the catalog, so it joins as remote-only.
            var saved = Saved(database);
            var record = saved.Repositories.Single();
            Assert.AreEqual((113L, "github.com/org/dest", (string?)null), (record.GitHubId, record.Slug, record.LocalPath));
            CollectionAssert.AreEqual(new (WorkspaceItemKind, Guid?, int?)[]
                { (WorkspaceItemKind.Repository, record.Id, null), (WorkspaceItemKind.Issue, record.Id, 3) }, Items(saved, dest.Id));

            var again = await window.AddDiscoveryItemAsync(dest.Id, s_destIssue, TestContext.CancellationToken);
            Assert.AreEqual(new DiscoveryHandoffResult(DiscoveryHandoffOutcome.AlreadyPresent,
                "Issue org/dest#3 is already in Dest."), again);
            Assert.AreEqual(again.Message, window.FindControl<TextBlock>("Status")!.Text);
            Assert.AreEqual(Snapshot(saved), Snapshot(Saved(database)));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("issue")]
    [DataRow("pull request with a warning")]
    [DataRow("pin")]
    [DataRow("create")]
    public Task ItemChangesSavedButNotShownAreReported(string change) => s_session.Dispatch(async Task<bool> () =>
    {
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "dest", GitHubId: 113));
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", []);
        var database = SeedCatalog(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [])).AddWorkspace(dest));
        var lookups = new TargetLookups();
        lookups.Answer("repos/org/dest/issues/3", ItemJson("org/dest", 3, "Crash"));
        lookups.Answer("repos/org/dest/issues/5", ItemJson("org/dest", 5, "Fix the parser", pullRequest: true));
        var window = HandoffWindow(database, lookups,
            failLinkedIssues: change is "pull request with a warning" or "create");
        window.Show();
        try
        {
            await IdleAsync(window);
            window.WorkspaceListsUpdatingForTesting = () =>
            {
                window.WorkspaceListsUpdatingForTesting = null;
                throw new InvalidOperationException("render failed");
            };

            string? message;
            (WorkspaceItemKind, Guid?, int?) item;
            var workspace = dest.Id;
            switch (change)
            {
                case "create":
                    var created = await window.CreateWorkspaceFromDiscoveryAsync(
                        new GitHubItemTarget("github.com", 113, 5, WorkspaceItemKind.PullRequest, "Fix", "org/dest"),
                        TestContext.CancellationToken);
                    Assert.AreEqual(DiscoveryHandoffOutcome.Created, created.Outcome);
                    Assert.AreEqual("Created Fix the parser, but the window couldn't be updated: render failed"
                        + " Couldn't add linked issues: gh: links unavailable", created.Message);
                    message = created.Message;
                    workspace = created.Workspace!.Value;
                    item = (WorkspaceItemKind.PullRequest, repository.Id, 5);
                    break;
                case "pin":
                    message = await window.SetWorkspaceItemAsync(dest.Id, new ReviewWindow.ItemTarget(
                        WorkspaceItem.ForIssue(repository.Id, 3), repository.Id, "issue #3", "Crash", ReviewWindow.LoadOrigin.Ordinary), include: true, pin: true);
                    Assert.AreEqual("Pinned issue #3 to Dest, but the window couldn't be updated: render failed", message);
                    item = (WorkspaceItemKind.Issue, repository.Id, 3);
                    break;
                case "issue":
                    var added = await window.AddDiscoveryItemAsync(dest.Id, s_destIssue, TestContext.CancellationToken);
                    Assert.AreEqual(new DiscoveryHandoffResult(DiscoveryHandoffOutcome.Added,
                        "Added issue org/dest#3 to Dest, but the window couldn't be updated: render failed"), added);
                    message = added.Message;
                    item = (WorkspaceItemKind.Issue, repository.Id, 3);
                    break;
                default:
                    var pull = await window.AddDiscoveryItemAsync(dest.Id,
                        new GitHubItemTarget("github.com", 113, 5, WorkspaceItemKind.PullRequest, "Fix", "org/dest"),
                        TestContext.CancellationToken);
                    Assert.AreEqual(new DiscoveryHandoffResult(DiscoveryHandoffOutcome.Added,
                        "Added pull request org/dest#5 to Dest, but the window couldn't be updated: render failed"
                        + " Couldn't add linked issues: gh: links unavailable"), pull);
                    message = pull.Message;
                    item = (WorkspaceItemKind.PullRequest, repository.Id, 5);
                    break;
            }
            await IdleAsync(window);
            Assert.AreEqual(message, window.FindControl<TextBlock>("Status")!.Text);
            var saved = Saved(database);
            CollectionAssert.AreEqual(new (WorkspaceItemKind, Guid?, int?)[]
                { (WorkspaceItemKind.Repository, repository.Id, null), item }, Items(saved, workspace));
            Assert.AreEqual(Snapshot(saved), Snapshot(window.CatalogForTesting));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task DiscoveryCancelledWhileQueuedBehindAnotherEditChangesNothing(bool create) => s_session.Dispatch(async Task<bool> () =>
    {
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", []);
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", []);
        var other = new WorkspaceRecord(Guid.NewGuid(), "Other", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [main, dest, other]));
        var lookups = new TargetLookups();
        lookups.Answer("repos/org/dest/issues/3", ItemJson("org/dest", 3, "Crash"));
        var window = HandoffWindow(database, lookups);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            var statusBefore = window.FindControl<TextBlock>("Status")!.Text;
            // An earlier edit holds the queue while the store is busy, so the handoff's edit waits behind it.
            blocker.Load();
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var settings = window.FindControl<ListBox>("SavedWorkspaces")!;
            settings.SelectedItem = settings.Items.OfType<WorkspaceEntry>().Single(entry => entry.Id == other.Id);
            window.FindControl<Button>("RemoveWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var removing = window.CatalogEditsForTesting;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
            var handoff = create
                ? window.CreateWorkspaceFromDiscoveryAsync(s_destIssue, cancel.Token)
                : window.AddDiscoveryItemAsync(dest.Id, s_destIssue, cancel.Token);
            await WaitFor(() => !ReferenceEquals(removing, window.CatalogEditsForTesting), window);
            cancel.Cancel();
            blocker.ExecuteForTesting("ROLLBACK");
            transaction = false;

            var result = await WaitForSignal(handoff);
            await WaitForSignal(window.CatalogEditsForTesting);
            await IdleAsync(window);
            Assert.AreEqual(new DiscoveryHandoffResult(DiscoveryHandoffOutcome.Cancelled, null), result);
            var saved = Saved(database);
            CollectionAssert.AreEqual(new[] { main.Id, dest.Id }, saved.Workspaces.Select(workspace => workspace.Id).ToArray(),
                "The earlier removal lands; the cancelled handoff adds no workspace.");
            Assert.IsEmpty(saved.Repositories);
            Assert.IsEmpty(saved.Workspaces.Single(workspace => workspace.Id == dest.Id).Items);
            Assert.AreEqual(Snapshot(saved), Snapshot(window.CatalogForTesting));
            Assert.AreEqual(statusBefore, window.FindControl<TextBlock>("Status")!.Text);
            return true;
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("create isn't shown")]
    [DataRow("create fails to save")]
    [DataRow("create lookup fails")]
    [DataRow("add lookup fails")]
    public Task AnOlderHandoffLeavesANewerChoicesStatus(string outcome) => s_session.Dispatch(async Task<bool> () =>
    {
        var first = new WorkspaceRecord(Guid.NewGuid(), "First", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [first]));
        if (outcome == "create fails to save")
        {
            using var seed = new WorkspaceCatalogStore(database);
            seed.Load();
            seed.ExecuteForTesting("CREATE TRIGGER fail_save BEFORE INSERT ON workspaces BEGIN SELECT RAISE(ABORT, 'disk full'); END");
        }
        var lookups = new TargetLookups { HeldEndpoint = "repositories/113" };
        if (outcome.EndsWith("lookup fails", StringComparison.Ordinal))
            lookups.Fail("repositories/113", new CommandException("gh: connection reset"));
        else
            lookups.Answer("repositories/113", """{"id":113,"full_name":"org/dest"}""");
        lookups.Answer("repos/org/dest/issues/3", ItemJson("org/dest", 3, "Crash"));
        var window = HandoffWindow(database, lookups);
        window.Show();
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            var gate = lookups.Hold();
            var handoff = outcome.StartsWith("add", StringComparison.Ordinal)
                ? window.AddDiscoveryItemAsync(first.Id, s_destIssue, TestContext.CancellationToken)
                : window.CreateWorkspaceFromDiscoveryAsync(s_destIssue, TestContext.CancellationToken);
            await WaitForSignal(gate.Waiting.Task);
            SelectDestination(window, "Insertions and flows");
            var status = window.FindControl<TextBlock>("Status")!;
            status.Text = "Newer choice's status";
            if (outcome == "create isn't shown")
                window.WorkspaceListsUpdatingForTesting = () =>
                {
                    window.WorkspaceListsUpdatingForTesting = null;
                    throw new InvalidOperationException("render failed");
                };
            gate.Release.SetResult();
            var result = await WaitForSignal(handoff);
            await IdleAsync(window);

            switch (outcome)
            {
                case "create isn't shown":
                    Assert.AreEqual(DiscoveryHandoffOutcome.Created, result.Outcome);
                    Assert.AreEqual("Created Crash, but the window couldn't be updated: render failed", result.Message);
                    break;
                case "create fails to save":
                    Assert.AreEqual(DiscoveryHandoffOutcome.Failed, result.Outcome);
                    StringAssert.StartsWith(result.Message, "Couldn't create a workspace: ");
                    StringAssert.Contains(result.Message, "disk full");
                    using (var cleanup = new WorkspaceCatalogStore(database))
                    {
                        cleanup.Load();
                        cleanup.ExecuteForTesting("DROP TRIGGER fail_save");
                    }
                    break;
                default:
                    Assert.AreEqual(new DiscoveryHandoffResult(DiscoveryHandoffOutcome.Failed,
                        "Couldn't add org/dest#3: gh: connection reset"), result);
                    break;
            }
            Assert.AreEqual("Newer choice's status", status.Text);
            Assert.AreEqual("Insertions and flows", ShownDestination(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task ACreateFromTheRailSaysHowItEndedAfterANewerChoice(bool saveFails) => s_session.Dispatch(async Task<bool> () =>
    {
        var first = new WorkspaceRecord(Guid.NewGuid(), "First", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [first]));
        if (saveFails)
        {
            using var seed = new WorkspaceCatalogStore(database);
            seed.Load();
            seed.ExecuteForTesting("CREATE TRIGGER fail_save BEFORE INSERT ON workspaces BEGIN SELECT RAISE(ABORT, 'disk full'); END");
        }
        var window = HandoffWindow(database, new TargetLookups());
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            var before = Snapshot(window.CatalogForTesting);
            // The store is held busy so the create is still saving when another destination is chosen.
            blocker.Load();
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var idle = window.CatalogEditsForTesting;
            var creating = window.CreateWorkspaceAsync(null);
            await WaitFor(() => !ReferenceEquals(idle, window.CatalogEditsForTesting), window);
            SelectDestination(window, "Notifications");
            if (!saveFails)
                window.WorkspaceListsUpdatingForTesting = () =>
                {
                    window.WorkspaceListsUpdatingForTesting = null;
                    throw new InvalidOperationException("render failed");
                };
            blocker.ExecuteForTesting("ROLLBACK");
            transaction = false;

            var created = await WaitForSignal(creating);
            await IdleAsync(window);
            var status = window.FindControl<TextBlock>("Status")!.Text;
            Assert.AreEqual("Notifications", ShownDestination(window));
            if (!saveFails)
            {
                Assert.AreEqual("Created New workspace, but the window couldn't be updated: render failed", status);
                Assert.IsTrue(Saved(database).Workspaces.Any(workspace => workspace.Id == created));
                return true;
            }

            Assert.IsNull(created);
            StringAssert.StartsWith(status, "Couldn't create a workspace: ");
            StringAssert.Contains(status, "disk full");
            using (var cleanup = new WorkspaceCatalogStore(database))
            {
                cleanup.Load();
                cleanup.ExecuteForTesting("DROP TRIGGER fail_save");
            }
            Assert.AreEqual(before, Snapshot(window.CatalogForTesting));
            Assert.AreEqual(before, Snapshot(Saved(database)));
            Assert.AreEqual(1, window.FindControl<ListBox>("WorkspaceRail")!.ItemCount);
            return true;
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task TheLatestCreateRequestIsShownWhicheverFinishesFirst(bool olderFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var first = new WorkspaceRecord(Guid.NewGuid(), "First", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [first]));
        var lookups = new TargetLookups { HeldEndpoint = "repositories/113" };
        lookups.Answer("repositories/113", """{"id":113,"full_name":"org/dest"}""");
        lookups.Answer("repos/org/dest/issues/3", ItemJson("org/dest", 3, "Crash"));
        var window = HandoffWindow(database, lookups);
        window.Show();
        try
        {
            await IdleAsync(window);
            var olderGate = lookups.Hold();
            var newerGate = lookups.Hold();
            var older = window.CreateWorkspaceFromDiscoveryAsync(s_destIssue, TestContext.CancellationToken);
            await WaitForSignal(olderGate.Waiting.Task);
            var newer = window.CreateWorkspaceFromDiscoveryAsync(s_destIssue, TestContext.CancellationToken);
            await WaitForSignal(newerGate.Waiting.Task);

            var (firstGate, firstCreate, secondGate, secondCreate) = olderFirst
                ? (olderGate, older, newerGate, newer) : (newerGate, newer, olderGate, older);
            firstGate.Release.SetResult();
            Assert.AreEqual(DiscoveryHandoffOutcome.Created, (await WaitForSignal(firstCreate)).Outcome);
            secondGate.Release.SetResult();
            Assert.AreEqual(DiscoveryHandoffOutcome.Created, (await WaitForSignal(secondCreate)).Outcome);
            await IdleAsync(window);

            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            Assert.AreEqual(3, rail.ItemCount);
            Assert.AreEqual((await newer).Workspace, ((WorkspaceEntry)rail.SelectedItem!).Id);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("nothing")]
    [DataRow("destination")]
    [DataRow("workspace")]
    [DataRow("newer create")]
    public Task DiscoveryCreatesAWorkspaceShownOnlyIfTheRailDidntChange(string chosen) => s_session.Dispatch(async Task<bool> () =>
    {
        var first = new WorkspaceRecord(Guid.NewGuid(), "First", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [first]));
        var lookups = new TargetLookups { HeldEndpoint = "repositories/113" };
        lookups.Answer("repositories/113", """{"id":113,"full_name":"org/dest"}""");
        lookups.Answer("repos/org/dest/issues/5", ItemJson("org/dest", 5, "Fix the parser", pullRequest: true));
        var window = HandoffWindow(database, lookups);
        window.Show();
        try
        {
            await IdleAsync(window);
            // Leaving a destination counts as a rail choice of its own, so the newer create starts from a workspace.
            if (chosen != "newer create")
                SelectDestination(window, "Notifications");
            var gate = lookups.Hold();
            var creating = window.CreateWorkspaceFromDiscoveryAsync(
                new GitHubItemTarget("github.com", 113, 5, WorkspaceItemKind.PullRequest, "Old title", "org/dest"),
                TestContext.CancellationToken);
            await WaitForSignal(gate.Waiting.Task);
            if (chosen == "destination")
                SelectDestination(window, "Insertions and flows");
            else if (chosen == "workspace")
                SelectWorkspace(window, first.Id);
            else if (chosen == "newer create")
                Assert.IsNotNull(await window.CreateWorkspaceAsync(null));
            gate.Release.SetResult();
            var result = await WaitForSignal(creating);
            await IdleAsync(window);

            Assert.AreEqual(DiscoveryHandoffOutcome.Created, result.Outcome);
            Assert.AreEqual("Created Fix the parser.", result.Message);
            var saved = Saved(database);
            var record = saved.Repositories.Single();
            Assert.AreEqual("Fix the parser", saved.Workspaces.Single(workspace => workspace.Id == result.Workspace).Name);
            CollectionAssert.AreEqual(new (WorkspaceItemKind, Guid?, int?)[]
                { (WorkspaceItemKind.Repository, record.Id, null), (WorkspaceItemKind.PullRequest, record.Id, 5) },
                Items(saved, result.Workspace!.Value));
            Assert.AreEqual(chosen == "newer create" ? 3 : 2, window.FindControl<ListBox>("WorkspaceRail")!.ItemCount);
            Assert.AreEqual(chosen switch
            {
                "nothing" => "Fix the parser",
                "workspace" => "First",
                "newer create" => "New workspace",
                _ => null,
            }, ShownWorkspace(window));
            Assert.AreEqual(chosen == "destination" ? "Insertions and flows" : null, ShownDestination(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("same name, other id")]
    [DataRow("renamed")]
    [DataRow("renamed, already added")]
    [DataRow("same id, other host")]
    public Task DiscoveryMatchesRepositoriesByHostAndId(string identity) => s_session.Dispatch(async Task<bool> () =>
    {
        var known = new RepositoryRecord(Guid.NewGuid(), identity == "same id, other host" ? "ghe.example.com" : "github.com",
            "org", identity.StartsWith("renamed", StringComparison.Ordinal) ? "old" : "main", GitHubId: 101);
        WorkspaceItem[] items = identity == "renamed"
            ? [WorkspaceItem.ForRepository(known.Id)]
            : [WorkspaceItem.ForRepository(known.Id), WorkspaceItem.ForIssue(known.Id, 3)];
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", items);
        var database = SeedCatalog(new WorkspaceCatalog([known], [dest]));
        var lookups = new TargetLookups();
        // Repository 202 now has the name the catalog knows 101 by. Nothing answers for org/old, the renamed name.
        lookups.Answer("repositories/202", """{"id":202,"full_name":"org/main"}""");
        lookups.Answer("repos/org/main", identity == "same name, other id"
            ? """{"id":202,"full_name":"org/main"}""" : """{"id":101,"full_name":"org/main"}""");
        lookups.Answer("repos/org/main/issues/3", ItemJson("org/main", 3, "Crash"));
        var window = HandoffWindow(database, lookups);
        window.Show();
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            var target = new GitHubItemTarget("github.com", identity == "same name, other id" ? 202 : 101, 3,
                WorkspaceItemKind.Issue, "Crash", identity.StartsWith("renamed", StringComparison.Ordinal) ? "org/old" : "org/main");

            var result = await window.AddDiscoveryItemAsync(dest.Id, target, TestContext.CancellationToken);
            await IdleAsync(window);
            var saved = Saved(database);
            if (identity == "renamed, already added")
            {
                Assert.AreEqual(new DiscoveryHandoffResult(DiscoveryHandoffOutcome.AlreadyPresent,
                    "Issue org/main#3 is already in Dest."), result);
                Assert.AreEqual(known.Id, saved.Repositories.Single().Id);
                CollectionAssert.AreEqual(Items(new([known], [dest]), dest.Id), Items(saved, dest.Id));
                return true;
            }

            Assert.AreEqual(new DiscoveryHandoffResult(DiscoveryHandoffOutcome.Added, "Added issue org/main#3 to Dest."), result);
            if (identity == "renamed")
            {
                var renamed = saved.Repositories.Single();
                Assert.AreEqual((known.Id, "github.com/org/main"), (renamed.Id, renamed.Slug), "The record follows the rename.");
                CollectionAssert.AreEqual(new (WorkspaceItemKind, Guid?, int?)[]
                    { (WorkspaceItemKind.Repository, known.Id, null), (WorkspaceItemKind.Issue, known.Id, 3) }, Items(saved, dest.Id));
                return true;
            }

            Assert.AreEqual(known, saved.Repositories.Single(repository => repository.Id == known.Id));
            var other = saved.Repositories.Single(repository => repository.Id != known.Id);
            Assert.AreEqual(("github.com", identity == "same name, other id" ? 202L : 101L), (other.Host, other.GitHubId));
            CollectionAssert.AreEqual(new (WorkspaceItemKind, Guid?, int?)[]
            {
                (WorkspaceItemKind.Repository, known.Id, null), (WorkspaceItemKind.Issue, known.Id, 3),
                (WorkspaceItemKind.Repository, other.Id, null), (WorkspaceItemKind.Issue, other.Id, 3),
            }, Items(saved, dest.Id));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("lookup", false)]
    [DataRow("lookup", true)]
    [DataRow("moved", false)]
    [DataRow("moved", true)]
    [DataRow("host", false)]
    [DataRow("host", true)]
    [DataRow("save", false)]
    [DataRow("save", true)]
    public Task FailedDiscoveryHandoffsChangeNothing(string failure, bool create) => s_session.Dispatch(async Task<bool> () =>
    {
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", []);
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [main, dest]));
        var lookups = new TargetLookups();
        if (failure == "lookup")
            lookups.Fail("repositories/113", new CommandException("gh: connection reset"));
        // org/other is repository 111, so the issue is now in another repository.
        lookups.Answer("repos/org/dest/issues/3", failure == "moved"
            ? ItemJson("org/other", 3, "Crash") : ItemJson("org/dest", 3, "Crash"));
        var target = failure == "host"
            ? new GitHubItemTarget("ghe2.example.com", 113, 3, WorkspaceItemKind.Issue, "Crash", "org/dest")
            : s_destIssue;
        // The store refuses to save over changes from another connection, so the failing write is set up before it loads.
        if (failure == "save")
        {
            using var seed = new WorkspaceCatalogStore(database);
            seed.Load();
            seed.ExecuteForTesting($"CREATE TRIGGER fail_save BEFORE INSERT ON {(create ? "workspaces" : "workspace_items")} "
                + "BEGIN SELECT RAISE(ABORT, 'disk full'); END");
        }
        var window = HandoffWindow(database, lookups);
        window.Show();
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            var before = Snapshot(window.CatalogForTesting);

            var result = create
                ? await window.CreateWorkspaceFromDiscoveryAsync(target, TestContext.CancellationToken)
                : await window.AddDiscoveryItemAsync(dest.Id, target, TestContext.CancellationToken);
            await IdleAsync(window);

            Assert.AreEqual(DiscoveryHandoffOutcome.Failed, result.Outcome);
            Assert.IsNull(result.Workspace);
            switch (failure)
            {
                case "lookup":
                    Assert.AreEqual("Couldn't add org/dest#3: gh: connection reset", result.Message);
                    break;
                case "moved":
                    Assert.AreEqual("Couldn't add org/dest#3: org/dest#3 moved to org/other.", result.Message);
                    break;
                case "host":
                    Assert.AreEqual("Couldn't add ghe2.example.com/org/dest#3: ghe2.example.com isn't a GitHub host you work "
                        + "with yet. Register a local checkout from ghe2.example.com first.", result.Message);
                    break;
                default:
                    StringAssert.StartsWith(result.Message,
                        create ? "Couldn't create a workspace: " : "Couldn't add issue org/dest#3 to Dest: ");
                    StringAssert.Contains(result.Message, "disk full");
                    using (var cleanup = new WorkspaceCatalogStore(database))
                    {
                        cleanup.Load();
                        cleanup.ExecuteForTesting("DROP TRIGGER fail_save");
                    }
                    break;
            }

            Assert.AreEqual(result.Message, window.FindControl<TextBlock>("Status")!.Text);
            Assert.AreEqual(before, Snapshot(window.CatalogForTesting), "The window's catalog is unchanged.");
            Assert.AreEqual(before, Snapshot(Saved(database)), "The saved catalog is unchanged.");
            Assert.AreEqual(2, window.FindControl<ListBox>("WorkspaceRail")!.ItemCount);
            Assert.AreEqual("Notifications", ShownDestination(window));
            Assert.AreEqual("Main", window.FindControl<TextBlock>("WorkspaceTitle")!.Text);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("during the lookup")]
    [DataRow("before the add's edit")]
    [DataRow("after the add's edit")]
    public Task DiscoveryAddRacesWithRemovingTheDestination(string removal) => s_session.Dispatch(async Task<bool> () =>
    {
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", []);
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [main, dest]));
        var lookups = new TargetLookups { HeldEndpoint = removal == "during the lookup" ? "repositories/113" : null };
        lookups.Answer("repositories/113", """{"id":113,"full_name":"org/dest"}""");
        lookups.Answer("repos/org/dest/issues/3", ItemJson("org/dest", 3, "Crash"));
        var window = HandoffWindow(database, lookups);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            var settings = window.FindControl<ListBox>("SavedWorkspaces")!;
            void Remove()
            {
                settings.SelectedItem = settings.Items.OfType<WorkspaceEntry>().Single(entry => entry.Id == dest.Id);
                window.FindControl<Button>("RemoveWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            Task<DiscoveryHandoffResult> adding;
            if (removal == "during the lookup")
            {
                var gate = lookups.Hold();
                adding = window.AddDiscoveryItemAsync(dest.Id, s_destIssue, TestContext.CancellationToken);
                await WaitForSignal(gate.Waiting.Task);
                Remove();
                await WaitForSignal(window.CatalogEditsForTesting);
                Assert.IsFalse(window.CatalogForTesting.Workspaces.Any(workspace => workspace.Id == dest.Id));
                gate.Release.SetResult();
            }
            else
            {
                // The store is held busy so both edits queue, in the order the case names, before either is saved.
                blocker.Load();
                blocker.ExecuteForTesting("BEGIN IMMEDIATE");
                transaction = true;
                var idle = window.CatalogEditsForTesting;
                if (removal == "before the add's edit")
                {
                    Remove();
                    var removing = window.CatalogEditsForTesting;
                    Assert.AreNotSame(idle, removing);
                    adding = window.AddDiscoveryItemAsync(dest.Id, s_destIssue, TestContext.CancellationToken);
                    await WaitFor(() => !ReferenceEquals(removing, window.CatalogEditsForTesting), window);
                    Assert.IsTrue(window.CatalogForTesting.Workspaces.Any(workspace => workspace.Id == dest.Id),
                        "The add passed its own check before the removal was saved.");
                }
                else
                {
                    adding = window.AddDiscoveryItemAsync(dest.Id, s_destIssue, TestContext.CancellationToken);
                    await WaitFor(() => !ReferenceEquals(idle, window.CatalogEditsForTesting), window);
                    var added = window.CatalogEditsForTesting;
                    Remove();
                    Assert.AreNotSame(added, window.CatalogEditsForTesting, "The removal is queued behind the add.");
                }
                blocker.ExecuteForTesting("ROLLBACK");
                transaction = false;
            }

            var result = await WaitForSignal(adding);
            await WaitForSignal(window.CatalogEditsForTesting);
            await IdleAsync(window);
            var saved = Saved(database);
            Assert.AreEqual(main.Id, saved.Workspaces.Single().Id);
            if (removal == "after the add's edit")
            {
                Assert.AreEqual(new DiscoveryHandoffResult(DiscoveryHandoffOutcome.Added, "Added issue org/dest#3 to Dest."), result);
            }
            else
            {
                Assert.AreEqual(new DiscoveryHandoffResult(DiscoveryHandoffOutcome.Failed,
                    "Couldn't add issue org/dest#3: Dest was removed."), result);
                Assert.AreEqual(result.Message, window.FindControl<TextBlock>("Status")!.Text);
                Assert.IsEmpty(saved.Repositories, "A failed add leaves no repository behind.");
            }
            Assert.AreEqual(Snapshot(saved), Snapshot(window.CatalogForTesting));
            return true;
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ACheckoutAddedDuringADiscoveryCreateKeepsTheWindow() => s_session.Dispatch(async Task<bool> () =>
    {
        var checkout = Path.Combine(Path.GetTempPath(), $"handoff-checkout-{Guid.NewGuid():N}");
        var first = new WorkspaceRecord(Guid.NewGuid(), "First", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [first]));
        var lookups = new TargetLookups { HeldEndpoint = "repositories/113" };
        lookups.Answer("repositories/113", """{"id":113,"full_name":"org/dest"}""");
        lookups.Answer("repos/org/dest/issues/3", ItemJson("org/dest", 3, "Crash"));
        var window = HandoffWindow(database, lookups, checkout: checkout);
        window.Show();
        try
        {
            await IdleAsync(window);
            var gate = lookups.Hold();
            var creating = window.CreateWorkspaceFromDiscoveryAsync(s_destIssue, TestContext.CancellationToken);
            await WaitForSignal(gate.Waiting.Task);
            await window.AddCheckoutAsync(checkout);
            Assert.AreEqual(Path.GetFileName(checkout), ShownWorkspace(window));
            gate.Release.SetResult();
            var result = await WaitForSignal(creating);
            await IdleAsync(window);

            Assert.AreEqual(DiscoveryHandoffOutcome.Created, result.Outcome);
            Assert.AreEqual(3, window.FindControl<ListBox>("WorkspaceRail")!.ItemCount);
            Assert.AreEqual(Path.GetFileName(checkout), ShownWorkspace(window), "The older create is only listed.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task SimultaneousDiscoveryAddsKeepOneRepository(bool firstSavesFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [dest]));
        var lookups = new TargetLookups { HeldEndpoint = "repositories/113" };
        lookups.Answer("repositories/113", """{"id":113,"full_name":"org/dest"}""");
        lookups.Answer("repos/org/dest/issues/3", ItemJson("org/dest", 3, "Crash"));
        var window = HandoffWindow(database, lookups);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            var firstGate = lookups.Hold();
            var secondGate = lookups.Hold();
            var first = window.AddDiscoveryItemAsync(dest.Id, s_destIssue, TestContext.CancellationToken);
            await WaitForSignal(firstGate.Waiting.Task);
            var second = window.AddDiscoveryItemAsync(dest.Id, s_destIssue, TestContext.CancellationToken);
            await WaitForSignal(secondGate.Waiting.Task);

            // The store is held busy so both edits queue, in the order the case names, before either is saved. Each
            // builds its target while the repository is still unknown, so the later edit must find the earlier's record.
            blocker.Load();
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var (earlierGate, laterGate) = firstSavesFirst ? (firstGate, secondGate) : (secondGate, firstGate);
            var idle = window.CatalogEditsForTesting;
            earlierGate.Release.SetResult();
            await WaitFor(() => !ReferenceEquals(idle, window.CatalogEditsForTesting), window);
            var earlierEdit = window.CatalogEditsForTesting;
            laterGate.Release.SetResult();
            await WaitFor(() => !ReferenceEquals(earlierEdit, window.CatalogEditsForTesting), window);
            Assert.IsEmpty(window.CatalogForTesting.Repositories, "Neither edit is saved while both targets are built.");
            blocker.ExecuteForTesting("ROLLBACK");
            transaction = false;

            var results = await WaitForSignal(Task.WhenAll(first, second));
            await IdleAsync(window);
            var (earlier, later) = firstSavesFirst ? (results[0], results[1]) : (results[1], results[0]);
            Assert.AreEqual(new DiscoveryHandoffResult(DiscoveryHandoffOutcome.Added, "Added issue org/dest#3 to Dest."), earlier);
            Assert.AreEqual(new DiscoveryHandoffResult(DiscoveryHandoffOutcome.AlreadyPresent,
                "Issue org/dest#3 is already in Dest."), later);
            var saved = Saved(database);
            var record = saved.Repositories.Single();
            CollectionAssert.AreEqual(new (WorkspaceItemKind, Guid?, int?)[]
                { (WorkspaceItemKind.Repository, record.Id, null), (WorkspaceItemKind.Issue, record.Id, 3) }, Items(saved, dest.Id));
            return true;
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DiscoveryLinksIssuesUnderTheRepositorysCurrentName() => s_session.Dispatch(async Task<bool> () =>
    {
        var checkout = Path.Combine(Path.GetTempPath(), $"handoff-checkout-{Guid.NewGuid():N}");
        var database = SeedCatalog(new WorkspaceCatalog([], [new WorkspaceRecord(Guid.NewGuid(), "First", [])]));
        var lookups = new TargetLookups();
        var asked = new ConcurrentQueue<string>();
        var window = HandoffWindow(database, lookups, checkout: checkout, linkedIssues: (repository, number) =>
        {
            asked.Enqueue(repository);
            return repository == "github.com/org/main"
                ? LinkedIssuesPage(202, number, [(202, "org/main", 9)])
                : LinkedIssuesPage(101, number, []);
        });
        window.Show();
        try
        {
            await IdleAsync(window);
            await window.AddCheckoutAsync(checkout);
            await IdleAsync(window);
            var workspace = window.CatalogForTesting.Workspaces.Single(entry => entry.Name == Path.GetFileName(checkout));
            // Repository 101 is open as org/main, but GitHub has since renamed it org/new and given org/main to 202.
            lookups.Answer("repositories/101", """{"id":101,"full_name":"org/new"}""");
            lookups.Answer("repos/org/new", """{"id":101,"full_name":"org/new"}""");
            lookups.Answer("repos/org/main", """{"id":202,"full_name":"org/main"}""");
            lookups.Answer("repos/org/new/issues/5", ItemJson("org/new", 5, "Fix the parser", pullRequest: true));
            asked.Clear();

            var result = await window.AddDiscoveryItemAsync(workspace.Id,
                new GitHubItemTarget("github.com", 101, 5, WorkspaceItemKind.PullRequest, "Fix the parser", "org/main"),
                TestContext.CancellationToken);
            await IdleAsync(window);

            Assert.AreEqual(DiscoveryHandoffOutcome.Added, result.Outcome, result.Message);
            CollectionAssert.AreEqual(new[] { "github.com/org/new" }, asked.ToArray());
            var saved = Saved(database);
            Assert.AreEqual(101L, saved.Repositories.Single().GitHubId, "Nothing from the name's new owner is added.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DiscoveryLinksIssuesUnderANameFromARenameDuringTheLookup() => s_session.Dispatch(async Task<bool> () =>
    {
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [dest]));
        // The item is found under org/dest, which GitHub renames to org/renamed before the repository's last lookup.
        var lookups = new TargetLookups();
        lookups.Answer("repositories/113", """{"id":113,"full_name":"org/dest"}""");
        lookups.Answer("repos/org/dest/issues/5", ItemJson("org/dest", 5, "Fix", pullRequest: true));
        lookups.Answer("repos/org/dest", """{"id":113,"full_name":"org/renamed"}""");
        var asked = new ConcurrentQueue<string>();
        var window = HandoffWindow(database, lookups, linkedIssues: (repository, number) =>
        {
            asked.Enqueue(repository);
            return LinkedIssuesPage(113, number, []);
        });
        window.Show();
        try
        {
            await IdleAsync(window);
            var result = await window.AddDiscoveryItemAsync(dest.Id,
                new GitHubItemTarget("github.com", 113, 5, WorkspaceItemKind.PullRequest, "Fix", "org/dest"),
                TestContext.CancellationToken);
            await IdleAsync(window);

            Assert.AreEqual(DiscoveryHandoffOutcome.Added, result.Outcome, result.Message);
            CollectionAssert.AreEqual(new[] { "github.com/org/renamed" }, asked.ToArray());
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DiscoveryReloadsLinksAReviewKeepsUnderAnOldNameAfterAFileReload() => s_session.Dispatch(async Task<bool> () =>
    {
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", GitHubId: 101));
        var shown = new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 5)]);
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", []);
        var database = SeedCatalog(catalog.AddWorkspace(shown).AddWorkspace(dest));
        var renamed = false;
        var diffs = new ConcurrentQueue<string>();
        var asked = new ConcurrentQueue<string>();
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "list", ..]) => Task.FromResult("""[{"number":5,"title":"Fix","author":{"login":"dev"}}]"""),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["api", "graphql", ..]) when IsLinkedIssuesQuery(args, out var repository, out var number, out _) =>
                Links(repository, number),
            ("gh", ["pr", "view", "5", "--repo", var repository, ..]) => Task.FromResult($$"""
                {"baseRefOid":"{{new string('a', 40)}}","headRefOid":"{{new string('b', 40)}}","state":"OPEN","body":"",
                 "closingIssuesReferences":[{"url":"https://{{repository}}/issues/9"}]}
                """),
            ("gh", ["pr", "diff", ..]) => Diff(args),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        }, (endpoint, _) => endpoint.ToLowerInvariant() switch
        {
            // Repository 101 is open as org/main; GitHub then renames it org/new and gives org/main to 202.
            "repositories/101" => Task.FromResult(renamed ? """{"id":101,"full_name":"org/new"}""" : """{"id":101,"full_name":"org/main"}"""),
            "repos/org/main" => Task.FromResult(renamed ? """{"id":202,"full_name":"org/main"}""" : """{"id":101,"full_name":"org/main"}"""),
            "repos/org/new" => Task.FromResult("""{"id":101,"full_name":"org/new"}"""),
            "repos/org/new/issues/5" => Task.FromResult(ItemJson("org/new", 5, "Fix", pullRequest: true)),
            _ => null,
        });
        Task<string> Diff(IReadOnlyList<string> args)
        {
            diffs.Enqueue(string.Join(' ', args));
            return Task.FromResult("");
        }
        Task<string> Links(string repository, int number)
        {
            asked.Enqueue(repository);
            return Task.FromResult(repository == "github.com/org/main"
                ? LinkedIssuesPage(202, number, [(202, "org/main", 9)])
                : LinkedIssuesPage(101, number, []));
        }
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await IdleAsync(window);
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            await WaitFor(() => requests.Items.OfType<PullRequest>().Any(), window);
            requests.SelectedItem = requests.Items.OfType<PullRequest>().Single();
            requests.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Source = requests });
            var overview = window.FindControl<ReviewOverviewView>("ReviewOverview")!;
            await WaitFor(() => overview.GetVisualDescendants().OfType<Button>()
                .Any(button => button.Content is TextBlock { Text: "org/main #9" }), window);

            // Refreshing the workspace learns the new name, and reloading the review's files moves the open review to it
            // without reloading its details, so their links still name org/main.
            renamed = true;
            window.GetVisualDescendants().OfType<Button>().Single(button => button.Content is "↻"
                && Avalonia.Automation.AutomationProperties.GetName(button) == "Refresh workspace items")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            diffs.Clear();
            await window.RefreshCurrentReviewFilesAsync();
            await IdleAsync(window);
            Assert.IsTrue(diffs.Any(), "The review's files reload.");
            Assert.IsTrue(diffs.All(diff => diff.Contains("github.com/org/new")), string.Join("\n", diffs));
            Assert.IsTrue(overview.GetVisualDescendants().OfType<Button>()
                .Any(button => button.Content is TextBlock { Text: "org/main #9" }), "The review's details keep the old name.");

            asked.Clear();
            var result = await window.AddDiscoveryItemAsync(dest.Id,
                new GitHubItemTarget("github.com", 101, 5, WorkspaceItemKind.PullRequest, "Fix", "org/main"),
                TestContext.CancellationToken);
            await IdleAsync(window);

            Assert.AreEqual(new DiscoveryHandoffResult(DiscoveryHandoffOutcome.Added, "Added pull request org/new#5 to Dest."),
                result);
            CollectionAssert.AreEqual(new[] { "github.com/org/new" }, asked.ToArray(), "The links are asked for again.");
            var saved = Saved(database);
            Assert.IsNull(saved.FindRepositoryByIdentity("github.com", 202), "Nothing from the name's new owner is saved.");
            Assert.IsNull(window.CatalogForTesting.FindRepositoryByIdentity("github.com", 202),
                "Nothing from the name's new owner is listed.");
            CollectionAssert.AreEqual(new (WorkspaceItemKind, Guid?, int?)[]
                { (WorkspaceItemKind.Repository, main.Id, null), (WorkspaceItemKind.PullRequest, main.Id, 5) }, Items(saved, dest.Id));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task CancelledDiscoveryHandoffsChangeNothing(bool create) => s_session.Dispatch(async Task<bool> () =>
    {
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [dest]));
        var lookups = new TargetLookups { HeldEndpoint = "repositories/113" };
        lookups.Answer("repositories/113", """{"id":113,"full_name":"org/dest"}""");
        lookups.Answer("repos/org/dest/issues/3", ItemJson("org/dest", 3, "Crash"));
        var window = HandoffWindow(database, lookups);
        window.Show();
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            var before = Snapshot(window.CatalogForTesting);
            var status = window.FindControl<TextBlock>("Status")!.Text;
            using var cancel = new CancellationTokenSource();
            var gate = lookups.Hold();
            var handoff = create
                ? window.CreateWorkspaceFromDiscoveryAsync(s_destIssue, cancel.Token)
                : window.AddDiscoveryItemAsync(dest.Id, s_destIssue, cancel.Token);
            await WaitForSignal(gate.Waiting.Task);
            cancel.Cancel();
            gate.Release.SetResult();

            Assert.AreEqual(new DiscoveryHandoffResult(DiscoveryHandoffOutcome.Cancelled, null), await WaitForSignal(handoff));
            await IdleAsync(window);
            Assert.AreEqual(status, window.FindControl<TextBlock>("Status")!.Text);
            Assert.AreEqual(before, Snapshot(window.CatalogForTesting));
            Assert.AreEqual(before, Snapshot(Saved(database)));
            Assert.AreEqual("Notifications", ShownDestination(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DiscoveryWorkspacesGetValidNamesFromAwkwardTitles() => s_session.Dispatch(async Task<bool> () =>
    {
        var database = SeedCatalog(new WorkspaceCatalog([], [new WorkspaceRecord(Guid.NewGuid(), "First", [])]));
        var long40 = new string('a', 39) + "\U0001F600";
        string[] titles = ["   ", "a\0b", long40 + "bbb"];
        var lookups = new TargetLookups();
        for (var number = 1; number <= titles.Length; number++)
            lookups.Answer($"repos/org/dest/issues/{number}", ItemJson("org/dest", number, titles[number - 1]));
        var window = HandoffWindow(database, lookups);
        window.Show();
        try
        {
            await IdleAsync(window);
            var names = new List<string>();
            for (var number = 1; number <= titles.Length; number++)
            {
                var result = await window.CreateWorkspaceFromDiscoveryAsync(
                    new GitHubItemTarget("github.com", 113, number, WorkspaceItemKind.Issue, null), TestContext.CancellationToken);
                await IdleAsync(window);
                Assert.AreEqual(DiscoveryHandoffOutcome.Created, result.Outcome, result.Message);
                names.Add(Saved(database).Workspaces.Single(workspace => workspace.Id == result.Workspace).Name);
            }

            CollectionAssert.AreEqual(new[] { "New workspace", "New workspace 2", long40 + "…" }, names);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}
