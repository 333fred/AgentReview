using AgentReview.Core;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AgentReview.Desktop.Editor;
using AgentReview.Desktop.Palette;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    [TestMethod]
    [DataRow("add", "malformed")]
    [DataRow("add", "invalid")]
    [DataRow("locate", "malformed")]
    [DataRow("locate", "invalid")]
    [DataRow("startup", "malformed")]
    [DataRow("startup", "invalid")]
    public Task SettingsRepositoryFailuresReportInStatus(string path, string responseKind) => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory($"settings-{path}-{responseKind}-").FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", root, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            if (path != "startup")
                store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
                    [WorkspaceItem.ForRepository(main.Id)])));
        }

        var response = responseKind == "malformed"
            ? "{"
            : """{"id":101,"full_name":"org/invalid name"}""";
        var service = FixtureService((directory, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(directory + "\n"),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/main.git\n"),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        }, (endpoint, _) => endpoint is "repos/org/main" or "repositories/101"
            ? Task.FromResult(response)
            : null);

        ReviewWindow window;
        if (path == "startup")
        {
            window = new ReviewWindow(root, service, new WorkspaceCatalogStore(database),
                sessions: Sessions, watchers: Watches.Service, time: Time);
            window.Show();
        }
        else
        {
            window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
                sessions: Sessions, watchers: Watches.Service, time: Time);
            window.Show();
            await IdleAsync(window);

            var report = typeof(ReviewWindow).GetMethod("ReportSettingsErrorsAsync",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var reported = path == "add"
                ? (Task<bool>)report.Invoke(window,
                    [new Func<Task>(() => window.AddRepositoryAsync(root))])!
                : (Task<bool>)report.Invoke(window,
                    [new Func<Task>(() => window.LocateRepositoryAsync(main.Id, root))])!;
            Assert.IsFalse(await reported);
        }

        try
        {
            await IdleAsync(window);
            var status = window.FindControl<TextBlock>("SettingsStatus")!.Text;
            StringAssert.Contains(status,
                responseKind == "malformed" ? "JSON" : "valid repository ID and name",
                "Malformed and invalid gh repository responses must be reported through SettingsStatus.");
        }
        finally
        {
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("verification", "overview")]
    [DataRow("verification", "file")]
    [DataRow("conversation", "overview")]
    [DataRow("conversation", "file")]
    [DataRow("conversation", "workspace")]
    public Task CachedPullRequestNavigationControlsResumedConversation(
        string holdWindow, string navigation) => s_session.Dispatch<bool>(async () =>
    {
        var checkout = Directory.CreateTempSubdirectory("cached-pr-same-document-").FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog
                .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
                    [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]))
                .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Other", [])));
        }

        var verificationWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseVerification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var conversationWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConversation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdVerification = false;
        var holdConversation = false;
        var pendingCount = 1;
        var conversationLoads = 0;
        var pullRequest = new MovingPullRequest { Checkout = checkout, ListedHead = '3', HasIssue = true };
        var inner = pullRequest.Service();
        var service = new ReviewService(async (directory, program, args, token) =>
        {
            if (program == "gh" && args is ["api", "--hostname", "github.com", "repositories/101"])
            {
                if (Volatile.Read(ref holdVerification))
                {
                    verificationWaiting.TrySetResult();
                    await releaseVerification.Task;
                }
                return """{"id":101,"full_name":"org/main"}""";
            }
            if (GraphQLCall.From(args) is { } call
                && call.Query.Contains("reviews(states: PENDING", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref conversationLoads);
                if (Volatile.Read(ref holdConversation))
                {
                    conversationWaiting.TrySetResult();
                    await releaseConversation.Task;
                }
                var count = Volatile.Read(ref pendingCount);
                return count == 0
                    ? """{"data":{"repository":{"pullRequest":{"reviews":{"nodes":[]}}}}}"""
                    : """{"data":{"repository":{"pullRequest":{"reviews":{"nodes":[{"id":"PRR_9","viewerDidAuthor":true,"comments":{"totalCount":"""
                        + count.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + """}}]}}}}}""";
            }
            return await inner.Run(directory, program, args, token);
        });

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", "github.com/org/main", [], []),
                tabs.Items.OfType<PullRequest>().Single());
            await IdleAsync(window);
            await WaitFor(() => window.FindControl<TextBlock>("DiffTitle")!.Text == "#42 Iterate", window);

            var document = CurrentReviewDocument(window);
            var conversationProperty = document.GetType().GetProperty("Conversation")!;
            var errorProperty = document.GetType().GetProperty("ConversationError")!;
            Assert.AreEqual(1, ((PullRequestConversation)conversationProperty.GetValue(document)!).Pending!.CommentCount);
            var beforeConversationLoads = Volatile.Read(ref conversationLoads);

            rail.SelectedIndex = 1;
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Other", window);
            Volatile.Write(ref pendingCount, 2);

            if (holdWindow == "verification")
                Volatile.Write(ref holdVerification, true);
            else
                Volatile.Write(ref holdConversation, true);

            rail.SelectedIndex = 0;
            if (holdWindow == "verification")
                await WaitForSignal(verificationWaiting.Task);
            else
                await WaitForSignal(conversationWaiting.Task);

            if (navigation == "workspace")
            {
                rail.SelectedIndex = 1;
                await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Other", window);
                Assert.AreNotSame(document, CurrentReviewDocument(window));
            }
            else
            {
                var browser = window.FindControl<ListBox>("ReviewFiles")!;
                var page = navigation == "overview"
                    ? ReviewBrowserItem.Overview
                    : browser.Items.OfType<ReviewBrowserItem>().Single(item => item.Path == "app.txt");
                browser.SelectedItem = page;
                browser.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter,
                    Source = browser,
                });
                await WaitFor(() => ReferenceEquals(document.GetType().GetProperty("ActivePage")!.GetValue(document), page), window);
                Assert.AreSame(document, CurrentReviewDocument(window));
            }

            if (holdWindow == "verification")
            {
                releaseVerification.TrySetResult();
                await WaitFor(() => Volatile.Read(ref conversationLoads) > beforeConversationLoads, window);
            }
            else
            {
                releaseConversation.TrySetResult();
            }
            if (navigation == "workspace")
            {
                await IdleAsync(window);
                Assert.AreEqual(1, ((PullRequestConversation)conversationProperty.GetValue(document)!).Pending!.CommentCount,
                    "A late conversation must not change the document from the previous workspace.");
            }
            else
            {
                await WaitFor(() =>
                    ((PullRequestConversation)conversationProperty.GetValue(document)!).Pending?.CommentCount == 2,
                    window);
                Assert.AreEqual(2, ((PullRequestConversation)conversationProperty.GetValue(document)!).Pending!.CommentCount,
                    "The resumed conversation must refresh pending review after same-document UI navigation.");
                Assert.IsNull(errorProperty.GetValue(document),
                    "Same-document UI navigation must not turn a held resumed conversation into an error.");
            }
        }
        finally
        {
            releaseVerification.TrySetResult();
            releaseConversation.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("primary", false)]
    [DataRow("primary", true)]
    [DataRow("secondary", false)]
    [DataRow("secondary", true)]
    public Task ReturningCachedPullRequestDefersConversationAndSupersedes(string repositoryKind, bool superseded) =>
        s_session.Dispatch<bool>(async () =>
    {
        var checkout = Directory.CreateTempSubdirectory("cached-pr-conversation-").FullName;
        var docsCheckout = Directory.CreateTempSubdirectory("cached-pr-secondary-").FullName;
        var database = Path.Combine(checkout, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        RepositoryRecord? docs = null;
        if (repositoryKind == "secondary")
            (catalog, docs) = catalog.AddRepository(
                new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "docs", docsCheckout, GitHubId: 102));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            var catalogWithWorkspaces = catalog
                .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
                    [WorkspaceItem.ForRepository(main.Id),
                     WorkspaceItem.ForPullRequest(main.Id, repositoryKind == "secondary" ? 41 : 42)]));
            if (repositoryKind == "secondary")
            {
                var mainWorkspace = catalogWithWorkspaces.Workspaces.Single();
                catalogWithWorkspaces = catalogWithWorkspaces.UpdateWorkspace(mainWorkspace.Id, workspace =>
                    workspace with { Items = [WorkspaceItem.ForRepository(main.Id),
                        WorkspaceItem.ForRepository(docs!.Id), WorkspaceItem.ForPullRequest(docs.Id, 42)] });
            }
            store.Save(catalogWithWorkspaces.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Other", [])));
        }

        var verificationWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseVerification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdVerification = false;
        var pendingCount = 1;
        var conversationLoads = 0;
        var pullRequest = new MovingPullRequest { Checkout = checkout, ListedHead = '3', HasIssue = true };
        var inner = pullRequest.Service();
        var service = new ReviewService(async (directory, program, args, token) =>
        {
            if (repositoryKind == "secondary")
            {
                if (program == "git" && args is ["rev-parse", "--show-toplevel"])
                    return directory + "\n";
                if (program == "git" && args is ["remote"])
                    return "origin\n";
                if (program == "git" && args is ["remote", "get-url", "origin"])
                    return $"https://github.com/org/{(directory == docsCheckout ? "docs" : "main")}.git\n";
            }
            var identityEndpoint = repositoryKind == "secondary" ? "repositories/102" : "repositories/101";
            var fullName = repositoryKind == "secondary" ? "org/docs" : "org/main";
            if (program == "gh" && args is ["api", "--hostname", "github.com", var endpoint]
                && endpoint == identityEndpoint)
            {
                if (Volatile.Read(ref holdVerification))
                {
                    verificationWaiting.TrySetResult();
                    await releaseVerification.Task;
                }
                return $$"""{"id":{{(repositoryKind == "secondary" ? 102 : 101)}},"full_name":"{{fullName}}"}""";
            }
            if (GraphQLCall.From(args) is { } call && call.Query.Contains("reviews(states: PENDING", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref conversationLoads);
                var count = Volatile.Read(ref pendingCount);
                return count == 0
                    ? """{"data":{"repository":{"pullRequest":{"reviews":{"nodes":[]}}}}}"""
                    : """{"data":{"repository":{"pullRequest":{"reviews":{"nodes":[{"id":"PRR_9","viewerDidAuthor":true,"comments":{"totalCount":"""
                        + count.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + """}}]}}}}}""";
            }
            return await inner.Run(directory, program, args, token);
        });

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            if (repositoryKind == "secondary")
            {
                var otherReviews = (Dictionary<Guid, ReviewWorkspace>)typeof(ReviewWindow)
                    .GetField("_otherReviews", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(window)!;
                await WaitFor(() => otherReviews.TryGetValue(docs!.Id, out var source) && source.IsLive, window);
            }
            var openedRepository = repositoryKind == "secondary" ? "github.com/org/docs" : "github.com/org/main";
            var request = tabs.Items.OfType<PullRequest>()
                .Single(item => item.Repository == openedRepository);
            if (repositoryKind == "secondary")
            {
                tabs.SelectedItem = request;
                KeyInput.Send(tabs, "<CR>");
            }
            else
            {
                await OpenFixturePullRequestAsync(window,
                    new(checkout, "origin", openedRepository, [], []), request);
            }
            await IdleAsync(window);
            await WaitFor(() => window.FindControl<TextBlock>("DiffTitle")!.Text == "#42 Iterate", window);
            var document = CurrentReviewDocument(window);
            var conversationProperty = document.GetType().GetProperty("Conversation")!;
            var errorProperty = document.GetType().GetProperty("ConversationError")!;
            Assert.AreEqual(1, ((PullRequestConversation)conversationProperty.GetValue(document)!).Pending!.CommentCount);
            var beforeLoads = pullRequest.ThreadLoads;
            var beforeConversationLoads = Volatile.Read(ref conversationLoads);
            Assert.IsTrue(beforeLoads > 0);

            rail.SelectedIndex = 1;
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Other", window);
            Volatile.Write(ref pendingCount, 2);
            Volatile.Write(ref holdVerification, true);
            rail.SelectedIndex = 0;
            await WaitForSignal(verificationWaiting.Task);

            Assert.AreEqual("#42 Iterate", window.FindControl<TextBlock>("DiffTitle")!.Text,
                "A cached pull-request document must display before repository verification completes.");
            Assert.AreEqual(beforeLoads, pullRequest.ThreadLoads,
                "Conversation network access must wait until repository verification succeeds.");
            Assert.AreEqual(beforeConversationLoads, Volatile.Read(ref conversationLoads),
                "Pending review and conversation network access must not start before verification.");

            if (superseded)
            {
                rail.SelectedIndex = 1;
                await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Other", window);
            }

            releaseVerification.TrySetResult();
            await IdleAsync(window);
            if (superseded)
            {
                Assert.AreEqual(beforeLoads, pullRequest.ThreadLoads,
                    "Superseded navigation must not publish or resume cached conversation work.");
                Assert.AreEqual(beforeConversationLoads, Volatile.Read(ref conversationLoads),
                    "Superseded navigation must not publish or resume conversation verification.");
            }
            else
            {
                Assert.IsTrue(pullRequest.ThreadLoads > beforeLoads,
                    "Successful verification must refresh the pull-request conversation.");
                await WaitFor(() => Volatile.Read(ref conversationLoads) > beforeConversationLoads, window);
                Assert.AreEqual(2, ((PullRequestConversation)conversationProperty.GetValue(document)!).Pending!.CommentCount);
                Assert.IsNull(errorProperty.GetValue(document));
            }
        }
        finally
        {
            releaseVerification.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(checkout, recursive: true);
            Directory.Delete(docsCheckout, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("reference", false)]
    [DataRow("source", false)]
    [DataRow("browser", false)]
    [DataRow("reference", true)]
    [DataRow("source", true)]
    [DataRow("browser", true)]
    public Task LinkedIssueIdentityAuthFailureRespectsNavigation(string stage, bool stale) => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("issue-identity-auth-").FullName;
        var database = Path.Combine(root, "catalog.db");
        await File.WriteAllTextAsync(Path.Combine(root, "newer.txt"), "newer");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new(Guid.NewGuid(), "Review",
                [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForIssue(main.Id, 7)])));
        }
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fail = stage != "browser";
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["issue", "view", "7", "--repo", "github.com/org/main", ..]) =>
                Task.FromResult("""{"number":7,"title":"Source","state":"OPEN","body":"[Other](https://github.com/org/other/issues/7)"}"""),
            ("gh", ["issue", "view", "7", "--repo", "github.com/org/other", ..]) =>
                Task.FromResult("""{"number":7,"title":"Other","state":"OPEN","body":""}"""),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        }, (endpoint, _) =>
        {
            if (Volatile.Read(ref fail) && endpoint == (stage == "reference" ? "repos/org/other" : "repositories/111"))
                return FailAsync();
            return null;
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await IdleAsync(window);
            await window.OpenIssueAsync(new Issue(7, "Source", "", [])
                { Repository = "github.com/org/main", RepositoryIdentity = "github.com/101" });
            await IdleAsync(window);
            var content = window.FindControl<StackPanel>("IssueContent")!;
            var link = content.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Other"));
            link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (stage == "browser")
            {
                await IdleAsync(window);
                Assert.AreEqual("#7 Other", window.FindControl<TextBlock>("IssueTitle")!.Text);
                Volatile.Write(ref fail, true);
                content.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Content is TextBlock { Text: "Open on GitHub ↗" })
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            await WaitForSignal(waiting.Task);
            if (stale)
                await window.OpenCheckoutFileAsync(root, "newer.txt");
            release.TrySetResult();
            await IdleAsync(window);
            Assert.AreEqual(!stale, window.FindControl<Border>("AuthBar")!.IsVisible);
            if (stale)
                StringAssert.Contains(window.FindControl<TextBlock>("DiffTitle")!.Text!, "newer.txt");
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
        return true;

        async Task<string> FailAsync()
        {
            waiting.TrySetResult();
            await release.Task;
            throw new GitHubAuthException("github.com", "GitHub authentication expired.");
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task FailedBackgroundReloadDoesNotReplaceNewerStatus(bool issue) => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("background-verification-status-").FullName;
        var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
        var shared = Directory.CreateDirectory(Path.Combine(root, "shared")).FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(
            Guid.NewGuid(), "github.com", "org", "main", primary, GitHubId: 101) { OtherCheckouts = [shared] });
        var item = issue ? WorkspaceItem.ForIssue(repository.Id, 7) : WorkspaceItem.ForPullRequest(repository.Id, 42);
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Review", [WorkspaceItem.ForRepository(repository.Id), item]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = false;
        var inner = new MovingPullRequest { Checkout = primary, HasIssue = true, ListedHead = '3' }.Service();
        var service = FixtureService((directory, program, args, token) => inner.Run(directory, program, args, token),
            (endpoint, _) => endpoint == "repositories/101" && Volatile.Read(ref hold) ? HoldAsync() : null);
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            await window.OpenIssueAsync(new Issue(7, "Issue", "dev", [])
                { Repository = "github.com/org/main", RepositoryIdentity = "github.com/101" });
            await OpenFixturePullRequestAsync(window, new(primary, "origin", "github.com/org/main", [], []),
                new PullRequest(42, "Review", "dev", false) { Repository = "github.com/org/main" });
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            if (!issue)
                Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            await IdleAsync(window);
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var before = window.CatalogEditsForTesting;
            var change = window.ChangeItemCheckoutAsync(workspace.Id, item.Id, shared);
            await WaitFor(() => !ReferenceEquals(before, window.CatalogEditsForTesting), window);
            Volatile.Write(ref hold, true);
            window.GetVisualDescendants().OfType<Button>()
                .Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForSignal(waiting.Task);
            var status = window.FindControl<TextBlock>("Status")!;
            string expected;
            if (issue)
                KeyInput.Send(window.FindControl<DocumentSurface>("Diff")!, "\\rt");
            else
                Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            KeyInput.Send(window.FindControl<DocumentSurface>("Diff")!, "\\rt");
            expected = issue ? "Review files are editable where they match the checkout."
                : "Review files are read-only. Press \\rt to edit them again.";
            Assert.AreEqual(expected, status.Text);
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(change);
            Assert.AreEqual(expected, status.Text);
        }
        finally
        {
            release.TrySetResult();
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
            blocker.Dispose();
            Directory.Delete(root, recursive: true);
        }
        return true;

        async Task<string> HoldAsync()
        {
            waiting.TrySetResult();
            await release.Task;
            throw new CommandException("offline");
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task LinkedIssueInCatalogButOutsideWorkspaceUsesItsVerifiedReference() => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("off-workspace-issue-").FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", GitHubId: 101));
        (catalog, _) = catalog.AddRepository(new(Guid.NewGuid(), "github.com", "org", "docs", GitHubId: 102));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new(Guid.NewGuid(), "Review",
                [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForIssue(main.Id, 7)])));
        }
        var closed = false;
        var renamed = false;
        var idReads = 0;
        var readsAtClose = 0;
        var issueNames = new List<string>();
        var service = FixtureService((_, program, args, _) =>
        {
            if (GraphQLCall.From(args) is { } call)
            {
                if (call.Is("closeIssue"))
                {
                    closed = true;
                    readsAtClose = Volatile.Read(ref idReads);
                }
                return Task.FromResult("""{"data":{"nodes":[],"closeIssue":{"issue":{"id":"I_9"}}}}""");
            }
            return (program, args) switch
            {
                ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
                ("gh", ["issue", "view", "7", ..]) => Task.FromResult(
                    """{"number":7,"title":"Source","state":"OPEN","body":"[Docs](https://github.com/org/docs/issues/9)"}"""),
                ("gh", ["issue", "view", "9", "--repo", var name, ..]) => Issue(name),
                _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
            };
        }, (endpoint, _) =>
        {
            if (endpoint != "repositories/102")
                return null;
            Interlocked.Increment(ref idReads);
            return Task.FromResult(renamed ? """{"id":102,"full_name":"org/renamed-docs"}""" : """{"id":102,"full_name":"org/docs"}""");
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await IdleAsync(window);
            await window.OpenIssueAsync(new Issue(7, "Source", "", [])
                { Repository = "github.com/org/main", RepositoryIdentity = "github.com/101" });
            await IdleAsync(window);
            var link = window.FindControl<StackPanel>("IssueContent")!.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Content, "Docs"));
            link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.AreEqual("#9 Documentation", window.FindControl<TextBlock>("IssueTitle")!.Text);
            var beforeClose = Volatile.Read(ref idReads);
            renamed = true;
            Click(await FindButton(window.FindControl<StackPanel>("IssueContent")!, "Close as completed"));
            await IdleAsync(window);
            Assert.IsTrue(closed, "The verified reference must remain usable for issue actions.");
            Assert.IsGreaterThan(beforeClose, readsAtClose, "The issue's repository must be refreshed before the action.");
            Assert.AreEqual("github.com/org/renamed-docs", issueNames.Last(),
                "Refreshing the issue after a rename must use its ID's current name.");
        }
        finally
        {
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
        return true;

        Task<string> Issue(string name)
        {
            issueNames.Add(name);
            return Task.FromResult("""{"id":"I_9","number":9,"title":"Documentation","state":"OPEN"}""");
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ReplacedSecondaryCheckoutCannotReuseProvisionalSource() => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("provisional-source-").FullName;
        var mainCheckout = Directory.CreateDirectory(Path.Combine(root, "main")).FullName;
        var oldCheckout = Directory.CreateDirectory(Path.Combine(root, "old")).FullName;
        var newCheckout = Directory.CreateDirectory(Path.Combine(root, "new")).FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", mainCheckout, GitHubId: 101));
        (catalog, var docs) = catalog.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "docs", oldCheckout, GitHubId: 102)
            { OtherCheckouts = [newCheckout] });
        var secondary = WorkspaceItem.ForRepository(docs.Id);
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Review", [WorkspaceItem.ForRepository(main.Id), secondary]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var issueViews = 0;
        var service = FixtureService(async (directory, program, args, _) =>
        {
            if (program == "git" && args is ["rev-parse", "--show-toplevel"])
            {
                if (directory == newCheckout)
                {
                    failed.TrySetResult();
                    throw new CommandException("new checkout cannot be verified");
                }
                return directory;
            }
            if (program == "git" && args is ["remote"])
                return "origin\n";
            if (program == "git" && args is ["remote", "get-url", "origin"])
                return directory == mainCheckout ? "https://github.com/org/main.git\n" : "https://github.com/org/docs.git\n";
            if (program == "gh" && args is ["pr", "list", "--repo", "github.com/org/docs", ..])
            {
                waiting.TrySetResult();
                await release.Task;
                return "[]";
            }
            if (program == "gh" && args is ["pr" or "issue", "list", ..])
                return "[]";
            if (program == "gh" && args is ["issue", "view", ..])
                Interlocked.Increment(ref issueViews);
            throw new CommandException($"Unexpected command: {program} {string.Join(' ', args)}");
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await WaitForSignal(waiting.Task);
            await window.ChangeItemCheckoutAsync(workspace.Id, secondary.Id, newCheckout);
            await WaitForSignal(failed.Task);
            release.TrySetResult();
            await IdleAsync(window);
            await window.OpenIssueAsync(new Issue(7, "Issue", "", [])
                { Repository = "github.com/org/docs", RepositoryIdentity = "github.com/102" });
            Assert.AreEqual(0, Volatile.Read(ref issueViews));
            StringAssert.Contains(window.FindControl<TextBlock>("Status")!.Text!, "Refresh this repository");
            var reference = (Task)typeof(ReviewWindow)
                .GetMethod("OpenIssueReferenceAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(window, ["github.com/org/docs", 7, ReviewWindow.LoadOrigin.Ordinary])!;
            await reference;
            Assert.AreEqual(0, Volatile.Read(ref issueViews), "A fresh name lookup cannot bypass an active failed checkout.");
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task LooseCodeActionsReadTheHeadOfAGappedRemoteDiff() => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("loose-review-").FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new(Guid.NewGuid(), "Review",
                [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 42)])));
        }
        var rawReads = 0;
        var inner = new MovingPullRequest { ListedHead = '3' }.Service();
        var service = FixtureService((directory, program, args, token) => (program, args) switch
        {
            ("gh", ["pr", "diff", ..]) => Task.FromResult("""
                diff --git a/Parser.cs b/Parser.cs
                --- a/Parser.cs
                +++ b/Parser.cs
                @@ -10 +10 @@
                -class OldName {}
                +class NewName {}
                """),
            ("gh", ["api", "--hostname", "github.com", "-H", "Accept: application/vnd.github.raw", ..]) => FailRawRead(),
            _ => inner.Run(directory, program, args, token),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await IdleAsync(window);
            var request = window.FindControl<ListBox>("ItemTabs")!.Items.OfType<PullRequest>().Single();
            await OpenFixturePullRequestAsync(window, new(root, "", "github.com/org/main", [], [], false), request);
            await IdleAsync(window);
            var files = window.FindControl<ListBox>("ReviewFiles")!;
            files.SelectedItem = files.Items.OfType<ReviewBrowserItem>().Single(item => item.Path == "Parser.cs");
            files.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await IdleAsync(window);
            var diff = window.FindControl<DocumentSurface>("Diff")!;
            var block = diff.Blocks.OfType<DiffBlock>().Single();
            diff.MoveCaretTo(block, 0, 0);
            diff.Focus();
            var previous = Volatile.Read(ref rawReads);
            KeyInput.Send(diff, "K");
            await WaitFor(() => Volatile.Read(ref rawReads) > previous, window);
            await IdleAsync(window);
            StringAssert.Contains(window.FindControl<TextBlock>("Status")!.Text!, "Head file requested");
        }
        finally
        {
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
        return true;

        Task<string> FailRawRead()
        {
            Interlocked.Increment(ref rawReads);
            return Task.FromException<string>(new CommandException("Head file requested"));
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task RenamedOpenReviewUsesCurrentNameAndBrowserTarget() => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("review-rename-").FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", root, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new(Guid.NewGuid(), "Review",
                [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 42)])));
        }
        var renamed = false;
        var offline = false;
        var inner = new MovingPullRequest { Checkout = root, ListedHead = '3' }.Service();
        var service = FixtureService(async (directory, program, args, token) =>
        {
            var result = await inner.Run(directory, program, args, token);
            return program == "gh" && args is ["pr", "view", "42", ..] && !args.Contains("closingIssuesReferences")
                ? result.Replace("{\"id\":\"PR_42\"", "{\"url\":\"https://github.com/org/main/pull/42\",\"id\":\"PR_42\"",
                    StringComparison.Ordinal)
                : result;
        }, (endpoint, _) => endpoint is "repositories/101" or "repos/org/main"
            ? offline ? Task.FromException<string>(new CommandException("offline"))
                : Task.FromResult(renamed ? """{"id":101,"full_name":"org/renamed"}""" : """{"id":101,"full_name":"org/main"}""")
            : null);
        var launched = new List<Uri>();
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time)
        {
            LaunchPullRequestUri = uri => { launched.Add(uri); return Task.FromResult(true); },
        };
        window.Show();
        try
        {
            await IdleAsync(window);
            var request = window.FindControl<ListBox>("ItemTabs")!.Items.OfType<PullRequest>().Single();
            await OpenFixturePullRequestAsync(window, new(root, "origin", "github.com/org/main", [], []), request);
            await IdleAsync(window);
            var overview = window.FindControl<ReviewOverviewView>("ReviewOverview")!;
            var open = overview.FindControl<Button>("OpenOnGitHub")!;
            open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.AreEqual("https://github.com/org/main/pull/42", launched.Single().ToString());

            renamed = true;
            window.GetVisualDescendants().OfType<Button>()
                .Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.AreEqual("github.com/org/renamed", window.FindControl<TextBlock>("RepositoryLabel")!.Text);
            Assert.AreEqual("github.com/org/renamed", overview.FindControl<TextBlock>("RepositoryText")!.Text);
            open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.AreEqual("https://github.com/org/renamed/pull/42", launched.Last().ToString());

            offline = true;
            window.GetVisualDescendants().OfType<Button>()
                .Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.HasCount(2, launched);
            StringAssert.Contains(window.FindControl<TextBlock>("Status")!.Text!, "Refresh this repository");
        }
        finally
        {
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task GoToKeepsSameNumberFromDifferentCachedRepositories() => s_session.Dispatch<bool>(async () =>
    {
        const string slug = "github.com/org/shared";
        var root = Directory.CreateTempSubdirectory("goto-identity-").FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, first) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "shared", GitHubId: 101));
        (catalog, var second) = catalog.AddRepository(new(Guid.NewGuid(), "github.com", "org", "shared", GitHubId: 202));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new(Guid.NewGuid(), "Review",
                [WorkspaceItem.ForRepository(first.Id), WorkspaceItem.ForPullRequest(first.Id, 42),
                 WorkspaceItem.ForIssue(first.Id, 7), WorkspaceItem.ForRepository(second.Id),
                 WorkspaceItem.ForPullRequest(second.Id, 42), WorkspaceItem.ForIssue(second.Id, 7)])));
        }
        using (var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db")))
        {
            foreach (var (id, name) in new[] { (101, "First"), (202, "Second") })
            {
                var identity = $"github.com/{id}";
                cache.Save(null, new ReviewWorkspace(root, "", slug,
                    [new PullRequest(42, $"{name} PR", "dev", false) { Repository = slug, RepositoryIdentity = identity }],
                    [new Issue(7, $"{name} issue", "dev", []) { Repository = slug, RepositoryIdentity = identity }], false)
                    { RepositoryIdentity = identity }, DateTimeOffset.UtcNow);
            }
        }
        var service = new ReviewService((_, _, _, _) => Task.FromException<string>(new CommandException("offline")));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await IdleAsync(window);
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            Assert.IsTrue(window.OpenGoTo(GoToSources.PullRequests));
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>().Count() == 2, window);
            CollectionAssert.AreEquivalent(new[] { "#42 First PR", "#42 Second PR" },
                palette.Results.Items.OfType<GoToItem>().Select(item => item.Text).ToArray());
            KeyInput.Send(palette.Query, "<Esc>");
            Assert.IsTrue(window.OpenGoTo(GoToSources.Issues));
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>().Count() == 2, window);
            CollectionAssert.AreEquivalent(new[] { "#7 First issue", "#7 Second issue" },
                palette.Results.Items.OfType<GoToItem>().Select(item => item.Text).ToArray());
        }
        finally
        {
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task SlowIssueReferenceDoesNotReplaceNewerNavigation(bool referenceFinishesFirst) => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("issue-reference-navigation-").FullName;
        var database = Path.Combine(root, "catalog.db");
        await File.WriteAllTextAsync(Path.Combine(root, "newer.txt"), "newer");
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fileWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFile = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var issueLoads = 0;
        var service = FixtureService((_, program, args, _) =>
        {
            if (program == "gh" && args is ["issue", "view", ..])
                Interlocked.Increment(ref issueLoads);
            return Task.FromException<string>(new CommandException("Unexpected command"));
        }, (endpoint, _) =>
        {
            if (endpoint != "repos/org/docs")
                return null;
            waiting.TrySetResult();
            return release.Task;
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.BeforeGoToRead = async () =>
        {
            fileWaiting.TrySetResult();
            await releaseFile.Task;
        };
        window.Show();
        try
        {
            await IdleAsync(window);
            var open = (Task)typeof(ReviewWindow)
                .GetMethod("OpenIssueReferenceAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(window, ["github.com/org/docs", 7, ReviewWindow.LoadOrigin.Ordinary])!;
            await WaitForSignal(waiting.Task);
            var file = window.OpenCheckoutFileAsync(root, "newer.txt");
            await WaitForSignal(fileWaiting.Task);
            if (referenceFinishesFirst)
            {
                release.TrySetResult("""{"id":102,"full_name":"org/docs"}""");
                await WaitForSignal(open);
                releaseFile.TrySetResult();
                await WaitForSignal(file);
            }
            else
            {
                releaseFile.TrySetResult();
                await WaitForSignal(file);
                release.TrySetResult("""{"id":102,"full_name":"org/docs"}""");
                await WaitForSignal(open);
            }
            Assert.AreEqual(0, Volatile.Read(ref issueLoads));
            StringAssert.Contains(window.FindControl<TextBlock>("DiffTitle")!.Text!, "newer.txt");
        }
        finally
        {
            release.TrySetResult("""{"id":102,"full_name":"org/docs"}""");
            releaseFile.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ReferenceToNewRepositoryAddsItsLinkedIssue() => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("reference-linked-").FullName;
        var database = Path.Combine(root, "catalog.db");
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Review", []);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(WorkspaceCatalog.Empty.AddWorkspace(workspace));
        }
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/42"]) =>
                Task.FromResult("""{"number":42,"title":"Fix","html_url":"https://github.com/org/main/pull/42","pull_request":{}}"""),
            ("gh", ["pr", "view", "42", .., "closingIssuesReferences"]) =>
                Task.FromResult("""{"closingIssuesReferences":[{"url":"https://github.com/org/docs/issues/7"}]}"""),
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["pr", "view", "42", ..]) => Task.FromResult("""{"number":42,"title":"Fix","author":{"login":"dev"}}"""),
            ("gh", ["issue", "view", "7", ..]) => Task.FromResult("""{"number":7,"title":"Issue","author":{"login":"dev"}}"""),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await IdleAsync(window);
            var result = await window.AddReferenceAsync(workspace.Id, "org/main#42", TestContext.CancellationToken);
            Assert.IsTrue(result.Added, result.Message);
            await IdleAsync(window);
            using var store = new WorkspaceCatalogStore(database);
            var saved = store.Load();
            var linked = saved.FindRepositoryByIdentity("github.com", 102)!;
            Assert.IsTrue(saved.Workspaces.Single().Items.Any(item =>
                item.Kind == WorkspaceItemKind.Issue && item.Number == 7 && item.RepositoryId == linked.Id));
        }
        finally
        {
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ReturningToCachedWorkspaceRevalidatesBeforeOpeningItems() => s_session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("cached-identity-").FullName;
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new(Guid.NewGuid(), "github.com", "org", "main", root, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new(Guid.NewGuid(), "Main",
                [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 42)]))
                .AddWorkspace(new(Guid.NewGuid(), "Other", [])));
        }

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renamed = false;
        var commands = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var service = new ReviewService(async (_, program, args, _) =>
        {
            commands.Enqueue($"{program} {string.Join(' ', args)}");
            switch (program, args)
            {
                case ("gh", ["api", "--hostname", "github.com", "repositories/101"]):
                    if (renamed)
                    {
                        waiting.TrySetResult();
                        await release.Task;
                    }
                    return renamed ? """{"id":101,"full_name":"org/renamed"}""" : """{"id":101,"full_name":"org/main"}""";
                case ("gh", ["api", "--hostname", "github.com", "repos/org/main" or "repos/org/renamed"]):
                    return renamed ? """{"id":101,"full_name":"org/renamed"}""" : """{"id":101,"full_name":"org/main"}""";
                case ("git", ["rev-parse", "--show-toplevel"]):
                    return root;
                case ("git", ["remote"]):
                    return "origin\n";
                case ("git", ["remote", "get-url", "origin"]):
                    return renamed ? "https://github.com/org/renamed.git\n" : "https://github.com/org/main.git\n";
                case ("gh", ["pr", "list", ..]):
                    return """[{"number":42,"title":"First PR","author":{"login":"dev"}}]""";
                case ("gh", ["issue", "list", ..]):
                    return "[]";
                default:
                    throw new CommandException($"Unexpected command: {program} {string.Join(' ', args)}");
            }
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            rail.SelectedIndex = 1;
            await WaitFor(() => title.Text == "Other", window);
            renamed = true;
            commands.Clear();
            rail.SelectedIndex = 0;
            await WaitForSignal(waiting.Task);
            var request = window.FindControl<ListBox>("ItemTabs")!.Items.OfType<PullRequest>().Single();
            await OpenFixturePullRequestAsync(window, new(root, "origin", "github.com/org/main", [], []), request);
            StringAssert.Contains(window.FindControl<TextBlock>("Status")!.Text!, "Refresh this repository");
            Assert.IsFalse(commands.Any(command => command.StartsWith("gh pr view", StringComparison.Ordinal)));
            release.TrySetResult();
            await IdleAsync(window);
            Assert.IsTrue(commands.Any(command => command.Contains("pr list --repo github.com/org/renamed", StringComparison.Ordinal)));
            Assert.IsFalse(commands.Any(command => command.Contains("pr list --repo github.com/org/main", StringComparison.Ordinal)));
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task RenamedRepositoryAndReusedNameKeepTheirOwnItemsAcrossRestart() => s_session.Dispatch<bool>(async () =>
    {
        const string firstIdentity = "github.com/101";
        const string secondIdentity = "github.com/202";
        const string oldName = "github.com/org/parser";
        const string newName = "github.com/org/renamed";
        var firstHead = new string('a', 40);
        var secondHead = new string('c', 40);
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"name-reuse-86-{Guid.NewGuid():N}")).FullName;
        var database = Path.Combine(root, "catalog.db");
        var cachePath = Path.ChangeExtension(database, ".cache.db");
        var statePath = Path.ChangeExtension(database, ".review-state.db");
        var (catalog, original) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "parser", GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Review",
            [WorkspaceItem.ForRepository(original.Id), WorkspaceItem.ForPullRequest(original.Id, 42),
                WorkspaceItem.ForIssue(original.Id, 7)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspace));
        }
        using (var state = new ReviewStateStore(statePath))
        {
            state.SetSeenHead(firstIdentity, 42, firstHead);
            state.SetViewed(firstIdentity, 42, [("shared.cs", "first-fingerprint")]);
            state.SetSeenHead(secondIdentity, 42, new string('b', 40));
            state.SetViewed(secondIdentity, 42, [("shared.cs", "second-fingerprint")]);
        }

        var renamed = 0;
        var offline = 0;
        var commands = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var service = new ReviewService((_, program, args, _) =>
        {
            commands.Enqueue($"{program} {string.Join(' ', args)}");
            if (Volatile.Read(ref offline) != 0)
                return Task.FromException<string>(new CommandException("offline"));

            var isRenamed = Volatile.Read(ref renamed) != 0;
            return (program, args) switch
            {
                ("gh", ["api", "--hostname", "github.com", "repositories/101"]) =>
                    Task.FromResult(isRenamed
                        ? """{"id":101,"full_name":"org/renamed"}"""
                        : """{"id":101,"full_name":"org/parser"}"""),
                ("gh", ["api", "--hostname", "github.com", "repositories/202"]) =>
                    Task.FromResult("""{"id":202,"full_name":"org/parser"}"""),
                ("gh", ["api", "--hostname", "github.com", "repos/org/parser"]) =>
                    Task.FromResult("""{"id":202,"full_name":"org/parser"}"""),
                ("gh", ["api", "--hostname", "github.com", "repos/org/parser/issues/42"]) =>
                    Task.FromResult("""{"number":42,"title":"Second PR","html_url":"https://github.com/org/parser/pull/42","pull_request":{}}"""),
                ("gh", ["api", "--hostname", "github.com", "repos/org/parser/issues/7"]) =>
                    Task.FromResult("""{"number":7,"title":"Second issue","html_url":"https://github.com/org/parser/issues/7"}"""),
                ("gh", ["pr", "view", "42", .., "closingIssuesReferences"]) =>
                    Task.FromResult("""{"closingIssuesReferences":[]}"""),
                ("gh", ["pr", "list", "--repo", var name, ..]) =>
                    Task.FromResult(Request(name, isRenamed)),
                ("gh", ["issue", "list", "--repo", var name, ..]) =>
                    Task.FromResult(IssueList(name, isRenamed)),
                ("gh", ["pr", "view", "42", "--repo", var name, ..]) =>
                    Task.FromResult(Request(name, isRenamed)[1..^1]),
                ("gh", ["issue", "view", "7", "--repo", var name, ..]) =>
                    Task.FromResult(IssueList(name, isRenamed)[1..^1]),
                ("gh", ["issue", "view", "8", "--repo", var name, ..]) =>
                    Task.FromResult($$"""{"number":8,"title":"{{(name == newName ? "Original linked issue" : "Replacement linked issue")}}","state":"OPEN"}"""),
                _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
            };
        });

        ReviewWindow OpenWindow()
        {
            var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
                sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
            window.Show();
            return window;
        }

        var window = OpenWindow();
        try
        {
            await IdleAsync(window);
            AssertTabs(window, ("First PR", firstIdentity, false), ("First issue", firstIdentity, false));
            await window.OpenIssueAsync(window.FindControl<ListBox>("ItemTabs")!.Items.OfType<Issue>().Single());
            await IdleAsync(window);
            var relativeLink = window.FindControl<StackPanel>("IssueContent")!.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Content, "Linked issue"));

            Volatile.Write(ref renamed, 1);
            window.GetVisualDescendants().OfType<Button>()
                .Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            using (var store = new WorkspaceCatalogStore(database))
            {
                var refreshed = store.Load();
                Assert.AreEqual(newName, refreshed.FindRepository(original.Id)!.Slug);
                Assert.AreEqual(firstIdentity, refreshed.FindRepository(original.Id)!.GitHubIdentity);
            }
            AssertTabs(window, ("First PR", firstIdentity, false), ("First issue", firstIdentity, false));

            var addedPr = await window.AddReferenceAsync(workspace.Id, "org/parser#42", TestContext.CancellationToken);
            var addedIssue = await window.AddReferenceAsync(workspace.Id, "org/parser#7", TestContext.CancellationToken);
            Assert.IsTrue(addedPr.Added, addedPr.Message);
            Assert.IsTrue(addedIssue.Added, addedIssue.Message);
            await IdleAsync(window);
            AssertPersisted();
            AssertTabs(window, ("First PR", firstIdentity, false), ("First issue", firstIdentity, false),
                ("Second PR", secondIdentity, true), ("Second issue", secondIdentity, false));
            commands.Clear();
            relativeLink.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.AreEqual("#8 Original linked issue", window.FindControl<TextBlock>("IssueTitle")!.Text);
            Assert.IsTrue(commands.Any(command => command.Contains("issue view 8 --repo " + newName, StringComparison.Ordinal)));
            Assert.IsFalse(commands.Any(command => command.Contains("issue view 8 --repo " + oldName, StringComparison.Ordinal)));
        }
        finally
        {
            await CloseAsync(window);
        }

        Volatile.Write(ref offline, 1);
        window = OpenWindow();
        try
        {
            await IdleAsync(window);
            AssertPersisted();
            AssertTabs(window, ("First PR", firstIdentity, false), ("First issue", firstIdentity, false),
                ("Second PR", secondIdentity, true), ("Second issue", secondIdentity, false));
            commands.Clear();
            var cachedIssue = window.FindControl<ListBox>("ItemTabs")!.Items.OfType<Issue>()
                .Single(issue => issue.RepositoryIdentity == firstIdentity);
            await window.OpenIssueAsync(cachedIssue);
            Assert.IsEmpty(commands, "An unsuccessful identity refresh must not query an issue by its stale name.");
            StringAssert.Contains(window.FindControl<TextBlock>("Status")!.Text!, "Refresh this repository");
        }
        finally
        {
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
        return true;

        string Request(string name, bool isRenamed)
        {
            var first = name == newName || !isRenamed && name == oldName;
            var title = first ? "First PR" : "Second PR";
            var head = first ? firstHead : secondHead;
            return $$"""[{"number":42,"title":"{{title}}","author":{"login":"dev"},"isDraft":false,"state":"OPEN","headRefOid":"{{head}}"}]""";
        }

        static string IssueList(string name, bool isRenamed)
        {
            var title = name == newName || !isRenamed && name == oldName ? "First issue" : "Second issue";
            return $$"""[{"number":7,"title":"{{title}}","author":{"login":"dev"},"labels":[],"state":"OPEN","body":"[Linked issue](issues/8)"}]""";
        }

        void AssertPersisted()
        {
            using var store = new WorkspaceCatalogStore(database);
            var saved = store.Load();
            var first = saved.FindRepositoryByIdentity("github.com", 101)!;
            var second = saved.FindRepositoryByIdentity("github.com", 202)!;
            Assert.AreEqual(original.Id, first.Id);
            Assert.AreNotEqual(first.Id, second.Id);
            Assert.AreEqual(newName, first.Slug);
            Assert.AreEqual(oldName, second.Slug);
            CollectionAssert.AreEquivalent(
                new[] { (first.Id, WorkspaceItemKind.Repository, (int?)null), (first.Id, WorkspaceItemKind.PullRequest, 42),
                    (first.Id, WorkspaceItemKind.Issue, 7), (second.Id, WorkspaceItemKind.Repository, null),
                    (second.Id, WorkspaceItemKind.PullRequest, 42), (second.Id, WorkspaceItemKind.Issue, 7) },
                saved.Workspaces.Single().Items.Select(item => (item.RepositoryId!.Value, item.Kind, item.Number)).ToArray());
            using var cache = new MetadataCacheStore(cachePath);
            Assert.AreEqual("First PR", cache.Load(null, firstIdentity)!.Workspace.PullRequests.Single().Title);
            Assert.AreEqual("First issue", cache.Load(null, firstIdentity)!.Workspace.Issues.Single().Title);
            Assert.AreEqual("Second PR", cache.Load(null, secondIdentity)!.Workspace.PullRequests.Single().Title);
            Assert.AreEqual("Second issue", cache.Load(null, secondIdentity)!.Workspace.Issues.Single().Title);
            using var state = new ReviewStateStore(statePath);
            Assert.AreEqual(firstHead, state.Load(firstIdentity, 42).SeenHead);
            Assert.AreEqual("first-fingerprint", state.Load(firstIdentity, 42).ViewedFiles["shared.cs"]);
            Assert.AreEqual(new string('b', 40), state.Load(secondIdentity, 42).SeenHead);
            Assert.AreEqual("second-fingerprint", state.Load(secondIdentity, 42).ViewedFiles["shared.cs"]);
        }

        static void AssertTabs(ReviewWindow window, params (string Title, string? Identity, bool NewPushes)[] expected)
        {
            var items = window.FindControl<ListBox>("ItemTabs")!.Items.Cast<object>()
                .Select(item => item switch
                {
                    PullRequest pr => (pr.Title, pr.RepositoryIdentity, pr.HasNewPushes),
                    Issue issue => (issue.Title, issue.RepositoryIdentity, false),
                    _ => throw new AssertFailedException($"Unexpected item: {item}"),
                }).ToArray();
            CollectionAssert.AreEquivalent(expected, items);
        }
    }, TestContext.CancellationToken);
}
