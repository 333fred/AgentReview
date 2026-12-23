using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AgentReview.Core;
using AgentReview.Desktop.Editor;
using AgentReview.Desktop.Palette;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

/// <summary>Repositories renamed, and their old names taken, while the app has them loaded.</summary>
public sealed partial class DocumentSurfaceTests
{
    [TestMethod]
    public Task AListingFromBeforeARenameDoesNotReplaceTheRenamedOne() => s_session.Dispatch<bool>(async () =>
    {
        var listing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pullRequest = new MovingPullRequest { ListedHead = '3', ListGate = listing.Task };
        var (database, _) = SeedMain(pinned: false, cached: true);
        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var label = window.FindControl<TextBlock>("RepositoryLabel")!;
            await WaitFor(() => label.Text == "github.com/org/main · no local checkout"
                && pullRequest.Commands.Any(command => command.StartsWith("gh pr list --repo github.com/org/main ", StringComparison.Ordinal)));

            // GitHub renames the repository while its listing loads, and a refresh finds the rename.
            pullRequest.Name = "org/renamed";
            pullRequest.ListGate = null;
            ClickRefresh(window);
            await WaitFor(() => label.Text == "github.com/org/renamed · no local checkout");
            listing.SetResult();
            await Task.Delay(300);
            Assert.AreEqual("github.com/org/renamed · no local checkout", label.Text, "The listing from before the rename isn't shown.");
            Assert.IsTrue(pullRequest.Commands.Any(command => command.StartsWith("gh pr list --repo github.com/org/renamed ", StringComparison.Ordinal)));
        }
        finally
        {
            listing.TrySetResult();
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task PinnedItemsFetchedUnderANameThatCouldNotBeCheckedLeaveCachedHeads() => s_session.Dispatch<bool>(async () =>
    {
        var listing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pullRequest = new MovingPullRequest { LookupFails = true, ListedHead = '3', ListGate = listing.Task };
        var (database, _) = SeedMain(pinned: true, cached: false);
        var key = RepositoryKey("github.com/org/main");
        var cachedHead = new string('1', 40);
        using (var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db")))
        {
            // The repository's listing was cached without the pinned pull request, whose details were cached apart.
            cache.Save(null, key, new ReviewWorkspace(Path.GetTempPath(), "", "github.com/org/main", [], [], HasCheckout: false),
                DateTimeOffset.UtcNow);
            cache.SaveDetails(key, [new PullRequest(42, "Cached", "author", false) { Repository = "github.com/org/main", HeadCommit = cachedHead }], []);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            // The pinned pull request is fetched under the name that couldn't be checked while the listing is still loading.
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            await WaitFor(() => tabs.Items.OfType<PullRequest>().SingleOrDefault()?.Title == "Iterate");
            await Task.Delay(300);
            using var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db"));
            Assert.AreEqual(cachedHead, cache.LoadPullRequestDetails(key, "github.com/org/main", [42])[42].HeadCommit,
                "A head fetched under a name another repository may have taken isn't recorded as the repository's.");
        }
        finally
        {
            listing.TrySetResult();
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task APullRequestOpenedWhileItsNameCouldNotBeCheckedReloadsWhenARenameIsFound() => s_session.Dispatch<bool>(async () =>
    {
        var pullRequest = new MovingPullRequest { LookupFails = true, ListedHead = '3' };
        var (database, main) = SeedMain(pinned: false, cached: true);
        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var label = window.FindControl<TextBlock>("RepositoryLabel")!;
            await WaitFor(() => label.Text == "github.com/org/main · no local checkout");
            await window.OpenItemTabAsync(new PullRequest(42, "Iterate", "author", false) { Repository = "github.com/org/main", RecordId = main.Id });
            await WaitFor(() => pullRequest.Diffs > 0 && OverviewRepository(window) == "github.com/org/main");

            // GitHub answers again, and shows the repository was renamed; another one may have org/main now.
            pullRequest.LookupFails = false;
            pullRequest.Name = "org/renamed";
            pullRequest.Commands.Clear();
            ClickRefresh(window);
            await WaitFor(() => OverviewRepository(window) == "github.com/org/renamed"
                && pullRequest.Commands.Any(command => command.StartsWith("gh pr view 42 --repo github.com/org/renamed", StringComparison.Ordinal)));
            Assert.IsFalse(pullRequest.Commands.Any(command => command.StartsWith("gh pr view 42 --repo github.com/org/main", StringComparison.Ordinal)),
                "Nothing more is loaded under the old name.");
        }
        finally
        {
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ARenameFoundWhileADiffLoadsKeepsThePullRequestUnderTheNewName() => s_session.Dispatch<bool>(async () =>
    {
        var pullRequest = new MovingPullRequest { ListedHead = '3' };
        var (database, main) = SeedMain(pinned: true, cached: false);
        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var label = window.FindControl<TextBlock>("RepositoryLabel")!;
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            await WaitFor(() => tabs.Items.OfType<PullRequest>().SingleOrDefault()?.HeadCommit is not null);
            var diff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pullRequest.Gate = diff;
            var opening = window.OpenItemTabAsync(tabs.Items.OfType<PullRequest>().Single());
            await WaitFor(() => pullRequest.Diffs == 1);

            // The repository is renamed while the diff loads under its old name.
            pullRequest.Name = "org/renamed";
            ClickRefresh(window);
            await WaitFor(() => label.Text == "github.com/org/renamed · no local checkout");
            diff.SetResult();
            await opening;
            await WaitFor(() => OverviewRepository(window) == "github.com/org/renamed" && window.FindControl<Border>("IterationBar")!.IsEnabled);

            pullRequest.Commands.Clear();
            await MovingPullRequest.CommentAsync(window, "After the rename");
            Assert.AreEqual("github.com/org/renamed", OverviewRepository(window));
            Assert.IsFalse(pullRequest.Commands.Any(command => command.Contains("--repo github.com/org/main", StringComparison.Ordinal)),
                "Reloading the conversation uses the new name: " + string.Join(", ", pullRequest.Commands));
        }
        finally
        {
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AnOpenIssueFollowsARenameWhenAnotherRepositoryTakesItsOldName() => s_session.Dispatch<bool>(async () =>
    {
        var commands = new ConcurrentQueue<string>();
        var names = new ConcurrentDictionary<long, string> { [1] = "org/main", [2] = "org/other" };
        var service = new ReviewService((_, program, args, _) =>
        {
            commands.Enqueue($"{program} {string.Join(' ', args)}");
            return (program, args) switch
            {
                ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]) => FindRepository(path, names),
                ("gh", ["issue", "list", "--repo", var repository, ..]) when repository == "github.com/" + names[1] =>
                    Task.FromResult("""[{"number":7,"title":"Rendering bug","author":{"login":"tester"}}]"""),
                ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
                ("gh", ["issue", "view", "7", "--repo", var repository, ..]) => Task.FromResult($$$"""
                    {"number":7,"title":"Rendering bug","body":"In {{{repository}}}.","state":"OPEN","author":{"login":"tester"}}
                    """),
                _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
            };
        });
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main") { GitHubId = 1 });
        (seed, var other) = seed.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "other") { GitHubId = 2 });
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Both", [WorkspaceItem.ForRepository(main.Id),
                WorkspaceItem.ForRepository(other.Id), WorkspaceItem.ForIssue(main.Id, 7)])));
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            var title = window.FindControl<TextBlock>("IssueTitle")!;
            await WaitFor(() => tabs.Items.OfType<Issue>().Any());
            await window.OpenIssueAsync(tabs.Items.OfType<Issue>().Single());
            await WaitFor(() => title.Text == "#7 Rendering bug");

            // The issue's repository is renamed, and the other repository takes its old name.
            names[1] = "org/renamed";
            names[2] = "org/main";
            commands.Clear();
            ClickRefresh(window);
            await WaitFor(() => commands.Any(command => command.StartsWith("gh issue view 7 --repo github.com/org/renamed", StringComparison.Ordinal)));
            await Task.Delay(300);
            Assert.IsFalse(commands.Any(command => command.StartsWith("gh issue view 7 --repo github.com/org/main", StringComparison.Ordinal)),
                "The issue isn't loaded from the repository that has taken its old name.");

        }
        finally
        {
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task RepositoriesThatSwapNamesKeepTheirOwnHeads() => s_session.Dispatch<bool>(async () =>
    {
        var (first, second) = (new string('1', 40), new string('2', 40));
        var names = new ConcurrentDictionary<long, string> { [1] = "org/a", [2] = "org/b" };
        TaskCompletionSource? lists = null;
        var service = new ReviewService(async (_, program, args, _) =>
        {
            switch (program, args)
            {
                case ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]):
                    return await FindRepository(path, names);
                case ("gh", ["pr", "list", "--repo", var repository, ..]):
                    if (lists is { } held)
                        await held.Task;
                    var head = repository == "github.com/" + names[1] ? first : second;
                    return $$"""[{"number":5,"title":"Change","author":{"login":"dev"},"headRefOid":"{{head}}"}]""";
                case ("gh", ["issue", "list", ..]):
                    return "[]";
                default:
                    throw new CommandException($"Unexpected command: {program} {string.Join(' ', args)}");
            }
        });
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, a) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "a") { GitHubId = 1 });
        (seed, var b) = seed.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "b") { GitHubId = 2 });
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Both", [WorkspaceItem.ForRepository(a.Id),
                WorkspaceItem.ForRepository(b.Id), WorkspaceItem.ForPullRequest(a.Id, 5), WorkspaceItem.ForPullRequest(b.Id, 5)])));
        }

        // Each pull request was visited at its head.
        using (var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db")))
        {
            state.SetSeenHead(new("github.com", 1), 5, first);
            state.SetSeenHead(new("github.com", 2), 5, second);
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            await WaitFor(() => tabs.Items.OfType<PullRequest>().Count(request => request.HeadCommit is not null) == 2);
            Assert.IsFalse(tabs.Items.OfType<PullRequest>().Any(request => request.HasNewPushes));

            // The repositories swap names, and their lists under the new names are slow.
            names[1] = "org/b";
            names[2] = "org/a";
            lists = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ClickRefresh(window);
            await WaitFor(() => Saved(database).FindRepository(a.Id)?.Slug == "github.com/org/b"
                && Saved(database).FindRepository(b.Id)?.Slug == "github.com/org/a");
            await Task.Delay(300);
            Assert.IsFalse(tabs.Items.OfType<PullRequest>().Any(request => request.HasNewPushes),
                "Neither shows the other's head as a new push.");
            lists.SetResult();
            await Task.Delay(300);
            Assert.IsFalse(tabs.Items.OfType<PullRequest>().Any(request => request.HasNewPushes));
        }
        finally
        {
            lists?.TrySetResult();
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task PinnedItemsFetchedUnderANameTheRepositoryLostAreFetchedAgain() => s_session.Dispatch<bool>(async () =>
    {
        var pullRequest = new MovingPullRequest { DetailsGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var details = pullRequest.DetailsGate;
        var (database, _) = SeedMain(pinned: true, cached: true);
        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            // The pinned pull request isn't listed, so it's fetched on its own, and that's slow.
            var label = window.FindControl<TextBlock>("RepositoryLabel")!;
            await pullRequest.DetailsWaiting.Task.WaitAsync(TestContext.CancellationToken);
            Assert.IsTrue(pullRequest.Commands.Any(command => command.StartsWith("gh pr view 42 --repo github.com/org/main", StringComparison.Ordinal)));

            pullRequest.Name = "org/renamed";
            pullRequest.Commands.Clear();
            ClickRefresh(window);
            await WaitFor(() => label.Text == "github.com/org/renamed · no local checkout");
            details.SetResult();
            await WaitFor(() => pullRequest.Commands.Any(command => command.StartsWith("gh pr view 42 --repo github.com/org/renamed", StringComparison.Ordinal)));
        }
        finally
        {
            details.TrySetResult();
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ADescriptionIsntShownForTheRepositoryThatTookItsName() => s_session.Dispatch<bool>(async () =>
    {
        var names = new ConcurrentDictionary<long, string> { [1] = "org/old" };
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]) => FindRepository(path, names),
            ("gh", ["pr", "list", "--repo", var repository, ..]) => Task.FromResult(repository == "github.com/" + names[1]
                ? """[{"number":5,"title":"Alpha change","author":{"login":"dev"}}]"""
                : """[{"number":5,"title":"Beta change","author":{"login":"dev"}}]"""),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["api", "--hostname", "github.com", "repos/org/old/issues/5"]) => Task.FromResult("""
                {"number":5,"title":"Beta change","html_url":"https://github.com/org/old/pull/5","pull_request":{}}
                """),
            ("gh", ["pr", "view", "5", "--repo", var repository, "--json", "body"]) => Task.FromResult(
                repository == "github.com/" + names[1] ? """{"body":"Alpha body"}""" : """{"body":"Beta body"}"""),
            ("gh", ["pr", "view", "5", .., "closingIssuesReferences"]) => Task.FromResult("""{"closingIssuesReferences":[]}"""),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, alpha) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "old") { GitHubId = 1 });
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review", [WorkspaceItem.ForRepository(alpha.Id)])));
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            var label = window.FindControl<TextBlock>("RepositoryLabel")!;
            await WaitFor(() => label.Text == "github.com/org/old · no local checkout");
            await PreviewDescription(window, "Alpha change", "Alpha body");

            // The repository is renamed, and a new one takes its old name, with a pull request of the same number.
            names[1] = "org/new";
            names[2] = "org/old";
            ClickRefresh(window);
            await WaitFor(() => label.Text == "github.com/org/new · no local checkout");
            Assert.IsTrue(window.OpenGoTo(GoToSources.All));
            palette.Query.Text = "org/old#5";
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == "Add org/old#5 to Review");
            KeyInput.Send(palette.Query, "<CR>");
            await WaitFor(() => window.FindControl<TextBlock>("Status")!.Text == "Added pull request org/old#5 to Review.");
            await PreviewDescription(window, "Beta change", "Beta body");
        }
        finally
        {
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ADescriptionLoadedUnderANameThatCouldNotBeCheckedIsLoadedAgainAfterARename() => s_session.Dispatch<bool>(async () =>
    {
        // The repository was renamed, and another took its old name, but GitHub can't be asked which is which yet.
        var names = new ConcurrentDictionary<long, string> { [1] = "org/new", [2] = "org/old" };
        var lookupsFail = true;
        var service = DescriptionService(names, () => lookupsFail ? "API rate limit exceeded" : null);
        var (database, _) = SeedOld(cached: false);
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var label = window.FindControl<TextBlock>("RepositoryLabel")!;
            await WaitFor(() => label.Text == "github.com/org/old · no local checkout");
            await PreviewDescription(window, "Beta change", "Beta body");

            lookupsFail = false;
            ClickRefresh(window);
            await WaitFor(() => label.Text == "github.com/org/new · no local checkout");
            await PreviewDescription(window, "Alpha change", "Alpha body");
        }
        finally
        {
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ADescriptionPreviewedFromACachedListingWaitsForItsNameToBeChecked() => s_session.Dispatch<bool>(async () =>
    {
        var names = new ConcurrentDictionary<long, string> { [1] = "org/new", [2] = "org/old" };
        var check = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commands = new ConcurrentQueue<string>();
        var service = DescriptionService(names, () => null, check.Task, commands);
        var (database, _) = SeedOld(cached: true);
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            // The listing cached before the rename shows while its name is checked.
            await WaitFor(() => window.FindControl<TextBlock>("RepositoryLabel")!.Text == "github.com/org/old · no local checkout");
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            Assert.IsTrue(window.OpenGoTo(GoToSources.PullRequests));
            palette.Query.Text = "Alpha change";
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>().Any(item => item.Target is PullRequest { Title: "Alpha change" }));
            palette.Results.SelectedItem = palette.Results.Items.OfType<GoToItem>().First(item => item.Target is PullRequest { Title: "Alpha change" });
            await Task.Delay(300);
            Assert.IsFalse(commands.Any(command => command.StartsWith("gh pr view 5 ", StringComparison.Ordinal)),
                "Nothing is loaded under the old name before it's checked.");

            check.SetResult();
            await WaitFor(() => commands.Any(command => command.StartsWith("gh pr view 5 --repo github.com/org/new ", StringComparison.Ordinal)));
            Assert.IsFalse(commands.Any(command => command.StartsWith("gh pr view 5 --repo github.com/org/old ", StringComparison.Ordinal)),
                string.Join(", ", commands));
        }
        finally
        {
            check.TrySetResult();
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task ALinkedIssueFromANameAnotherRepositoryTookIsntAddedToTheRenamedOne(bool confirmed) => s_session.Dispatch<bool>(async () =>
    {
        // org/old was renamed to org/new, and another repository took org/old; the catalog hasn't checked it since.
        var names = new ConcurrentDictionary<long, string> { [1] = "org/new", [3] = "org/old", [5] = "org/main" };
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", "repos/org/old", "--jq", ".id,.full_name"]) when !confirmed =>
                Task.FromException<string>(new CommandException("API rate limit exceeded")),
            ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]) => FindRepository(path, names),
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["pr", "view", "9", .., "closingIssuesReferences"]) => Task.FromResult(
                """{"closingIssuesReferences":[{"url":"https://github.com/org/old/issues/7"}]}"""),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main") { GitHubId = 5 });
        (seed, var renamed) = seed.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "old") { GitHubId = 1 });
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(workspace));
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await WaitFor(() => window.FindControl<TextBlock>("RepositoryLabel")!.Text == "github.com/org/main · no local checkout");
            var message = await window.SetWorkspaceItemAsync(workspace.Id, new ReviewWindow.ItemTarget(WorkspaceItem.ForPullRequest(main.Id, 9),
                main.Id, "pull request org/main#9", "Main"), include: true, wait: true);

            var saved = Saved(database);
            var issues = saved.Workspaces.Single().Items.Where(item => item.Kind == WorkspaceItemKind.Issue).ToArray();
            Assert.IsFalse(issues.Any(item => item.RepositoryId == renamed.Id), "The renamed repository doesn't get the other's issue.");
            if (confirmed)
            {
                Assert.AreEqual(3, saved.FindRepository(issues.Single().RepositoryId!.Value)?.GitHubId, "The issue's repository has its own record.");
            }
            else
            {
                Assert.IsEmpty(issues);
                StringAssert.Contains(message, "GitHub didn't confirm which repository it is.");
            }
        }
        finally
        {
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ANameCheckOutlastedByAnEditToItsRepositoryChecksItAgain() => s_session.Dispatch<bool>(async () =>
    {
        var checkout = Directory.CreateTempSubdirectory("located-").FullName;
        var commands = new ConcurrentQueue<string>();
        // The repository was renamed, and another took its old name.
        var names = new ConcurrentDictionary<long, string> { [1] = "org/new", [2] = "org/old" };
        var check = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookups = 0;
        var service = new ReviewService((_, program, args, _) =>
        {
            commands.Enqueue($"{program} {string.Join(' ', args)}");
            return (program, args) switch
            {
                ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(checkout + "\n"),
                ("git", ["remote"]) => Task.FromResult("origin\n"),
                ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/old.git\n"),
                ("gh", ["api", "--hostname", "github.com", "repos/org/old", "--jq", ".id,.full_name"]) =>
                    Interlocked.Increment(ref lookups) switch
                    {
                        // The first check is still waiting for GitHub when the checkout is located, whose lookup
                        // answers as GitHub did before the rename.
                        1 => check.Task.ContinueWith(_ => FindRepository("repos/org/old", names), TaskScheduler.Default).Unwrap(),
                        2 => Task.FromResult("1\norg/old\n"),
                        _ => FindRepository("repos/org/old", names),
                    },
                ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]) => FindRepository(path, names),
                ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
                _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
            };
        });
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, old) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "old") { GitHubId = 1 });
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review", [WorkspaceItem.ForRepository(old.Id)])));
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await WaitFor(() => lookups == 1);
            await window.LocateRepositoryAsync(old.Id, checkout);
            check.SetResult();

            // The check that the edit outlasted is made again, which finds the rename, so nothing is listed under the
            // name the other repository has now.
            await WaitFor(() => commands.Any(command => command.StartsWith("gh pr list --repo github.com/org/new ", StringComparison.Ordinal)));
            Assert.IsFalse(commands.Any(command => command.StartsWith("gh pr list --repo github.com/org/old ", StringComparison.Ordinal)),
                string.Join(", ", commands));
            using var store = new WorkspaceCatalogStore(database);
            Assert.AreEqual("github.com/org/new", store.Load().FindRepository(old.Id)?.Slug);
        }
        finally
        {
            check.TrySetResult();
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>A workspace of org/main, cataloged with GitHub's id, optionally with pull request 42 pinned and its listing cached.</summary>
    private static (string Database, RepositoryRecord Main) SeedMain(bool pinned, bool cached)
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main")));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", pinned
                ? [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]
                : [WorkspaceItem.ForRepository(main.Id)])));
        }

        if (cached)
        {
            using var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db"));
            cache.Save(null, RepositoryKey("github.com/org/main"), new ReviewWorkspace(Path.GetTempPath(), "", "github.com/org/main",
                pinned ? [] : [new(42, "Iterate", "author", false) { Repository = "github.com/org/main", HeadCommit = new string('3', 40) }], [],
                HasCheckout: false), DateTimeOffset.UtcNow);
        }

        return (database, main);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task APullRequestPinnedBeforeItsNameIsCheckedLinksItsOwnIssues(bool confirmed) => s_session.Dispatch<bool>(async () =>
    {
        // org/old was renamed to org/new, and another repository took org/old, with a pull request of the same number.
        var names = new ConcurrentDictionary<long, string> { [1] = "org/new", [3] = "org/old", [7] = "org/docs" };
        var check = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookups = 0;
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", "repos/org/old", "--jq", ".id,.full_name"]) => confirmed
                ? Interlocked.Increment(ref lookups) == 1
                    ? check.Task.ContinueWith(_ => FindRepository("repos/org/old", names), TaskScheduler.Default).Unwrap()
                    : FindRepository("repos/org/old", names)
                : Task.FromException<string>(new CommandException("API rate limit exceeded")),
            ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]) => FindRepository(path, names),
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["pr", "view", "9", "--repo", "github.com/org/new", "--json", "closingIssuesReferences"]) => Task.FromResult(
                """{"closingIssuesReferences":[{"url":"https://github.com/org/new/issues/10"}]}"""),
            ("gh", ["pr", "view", "9", "--repo", "github.com/org/old", "--json", "closingIssuesReferences"]) => Task.FromResult(
                """{"closingIssuesReferences":[{"url":"https://github.com/org/docs/issues/70"}]}"""),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var (database, old) = SeedOld(cached: true);
        var workspace = Saved(database).Workspaces.Single();
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            // The cached listing shows while its name is checked, and its pull request is pinned from it.
            await WaitFor(() => window.FindControl<TextBlock>("RepositoryLabel")!.Text == "github.com/org/old · no local checkout"
                && (!confirmed || lookups == 1));
            var pin = window.SetWorkspaceItemAsync(workspace.Id, new ReviewWindow.ItemTarget(WorkspaceItem.ForPullRequest(old.Id, 9),
                old.Id, "pull request org/old#9", "Review"), include: true, wait: true);
            check.SetResult();
            var message = await pin;

            var items = Saved(database).Workspaces.Single().Items;
            Assert.IsTrue(items.Any(item => item is { Kind: WorkspaceItemKind.PullRequest, Number: 9 }));
            var issues = items.Where(item => item.Kind == WorkspaceItemKind.Issue).ToArray();
            Assert.IsFalse(issues.Any(item => item.Number == 70), "The other repository's pull request's links aren't added.");
            if (confirmed)
                Assert.AreEqual((old.Id, 10), (issues.Single().RepositoryId, issues.Single().Number));
            else
                StringAssert.Contains(message, "Couldn't add linked issues: GitHub didn't confirm which repository github.com/org/old is.");
        }
        finally
        {
            check.TrySetResult();
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);
    /// <summary>
    /// GitHub with repository 1 and pull request 5 in it, whose description is "Alpha body", and another repository's
    /// pull request 5 under any other name, whose description is "Beta body".
    /// </summary>
    /// <param name="lookupFailure">The error looking a repository up fails with, if it does now.</param>
    /// <param name="firstCheck">Holds the first lookup of org/old.</param>
    private static ReviewService DescriptionService(ConcurrentDictionary<long, string> names, Func<string?> lookupFailure,
        Task? firstCheck = null, ConcurrentQueue<string>? commands = null)
    {
        var held = 0;
        return new((_, program, args, _) =>
        {
            commands?.Enqueue($"{program} {string.Join(' ', args)}");
            return (program, args) switch
            {
                ("gh", ["api", "--hostname", "github.com", _, "--jq", ".id,.full_name"]) when lookupFailure() is { } failure =>
                    Task.FromException<string>(new CommandException(failure)),
                ("gh", ["api", "--hostname", "github.com", "repos/org/old", "--jq", ".id,.full_name"])
                    when firstCheck is not null && Interlocked.Increment(ref held) == 1 =>
                    firstCheck.ContinueWith(_ => FindRepository("repos/org/old", names), TaskScheduler.Default).Unwrap(),
                ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]) => FindRepository(path, names),
                ("gh", ["pr", "list", "--repo", var repository, ..]) => Task.FromResult(repository == "github.com/" + names[1]
                    ? """[{"number":5,"title":"Alpha change","author":{"login":"dev"}}]"""
                    : """[{"number":5,"title":"Beta change","author":{"login":"dev"}}]"""),
                ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
                ("gh", ["pr", "view", "5", "--repo", var repository, "--json", "body"]) => Task.FromResult(
                    repository == "github.com/" + names[1] ? """{"body":"Alpha body"}""" : """{"body":"Beta body"}"""),
                _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
            };
        });
    }

    /// <summary>
    /// A workspace of repository 1, cataloged as org/old, optionally with its listing from before it was renamed cached.
    /// </summary>
    private static (string Database, RepositoryRecord Old) SeedOld(bool cached)
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, old) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "old") { GitHubId = 1 });
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review", [WorkspaceItem.ForRepository(old.Id)])));
        }

        if (cached)
        {
            using var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db"));
            cache.Save(null, new GitHubRepositoryKey("github.com", 1), new ReviewWorkspace(Path.GetTempPath(), "", "github.com/org/old",
                [new(5, "Alpha change", "dev", false) { Repository = "github.com/org/old" }], [], HasCheckout: false),
                DateTimeOffset.UtcNow);
        }

        return (database, old);
    }

    /// <summary>Previews the pull request with the title in Go to, and checks the description it shows.</summary>
    private static async Task PreviewDescription(ReviewWindow window, string title, string body)
    {
        var palette = window.FindControl<GoToPalette>("GoTo")!;
        if (!palette.IsVisible)
            Assert.IsTrue(window.OpenGoTo(GoToSources.PullRequests));
        palette.Query.Text = title;
        await WaitFor(() => palette.Results.Items.OfType<GoToItem>().Any(item => item.Target is PullRequest { Title: var shown } && shown == title));
        palette.Results.SelectedItem = palette.Results.Items.OfType<GoToItem>().First(item => item.Target is PullRequest { Title: var shown } && shown == title);
        await WaitFor(() => PreviewTexts().Any(text => text.Contains("Alpha body") || text.Contains("Beta body")));
        Assert.IsTrue(PreviewTexts().Any(text => text.Contains(body)), $"{title} shows its own description.");
        KeyInput.Send(palette.Query, "<Esc>");
        await WaitFor(() => !palette.IsVisible);

        IEnumerable<string> PreviewTexts() => palette.RichPreview.GetVisualDescendants().OfType<TextBlock>()
            .Select(block => block.Inlines?.Text ?? block.Text ?? "");
    }

    private static void ClickRefresh(ReviewWindow window) =>
        window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static string? OverviewRepository(ReviewWindow window) => window.FindControl<ReviewOverviewView>("ReviewOverview")!
        .FindControl<SelectableTextBlock>("RepositoryText")!.Text;

    private static WorkspaceCatalog Saved(string database)
    {
        using var store = new WorkspaceCatalogStore(database);
        return store.Load();
    }
}
