using Avalonia.Controls;
using Avalonia.Input;
using AgentReview.Core;
using AgentReview.Core.FileWatching;
using AgentReview.Desktop.Editor;
using System.Reflection;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    [TestMethod]
    public Task GitDirectoryFailureKeepsWatchingOpenBuffers() => s_session.Dispatch(async Task<bool> () =>
    {
        var temporary = Directory.CreateTempSubdirectory("monitor-git-failure-");
        var gitOutput = OutputChannels.Shared.Get("Git");
        gitOutput.Clear();
        var root = Directory.CreateDirectory(Path.Combine(temporary.FullName, "checkout")).FullName;
        var path = Path.Combine(root, "notes.txt");
        File.WriteAllText(path, "first\n");
        var database = Path.Combine(temporary.FullName, "catalog.db");
        var attempts = 0;
        var service = MonitoringService((_, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--absolute-git-dir"]) =>
                FailGitDirectoryProbe(ref attempts),
            _ => MonitoringCommand(root, program, args),
        });
        var window = CreateMonitoringWindow(root, database, service);
        window.Show();
        try
        {
            await IdleAsync(window);
            await window.OpenCheckoutFileAsync(root, "notes.txt");
            await IdleAsync(window);

            File.WriteAllText(path, "second\n");
            Watches.Raise(path);
            await AdvanceAsync(window, TimeSpan.FromMilliseconds(400));

            var buffer = window.EditorSurface(ReviewWindow.Panes.Document)!.Blocks.OfType<CodeBlock>().Single();
            Assert.AreEqual("second", buffer.GetRow(0));
            Assert.IsFalse(buffer.IsDirty);
            Assert.IsGreaterThan(0, attempts);
            StringAssert.Contains(string.Join('\n', gitOutput.Lines),
                "file monitoring remains active");
            return true;
        }
        finally
        {
            await CloseAsync(window);
            temporary.Delete(recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ActivationCatchesUpAFileChangedBeforeGitMonitoringRecovers() => s_session.Dispatch(async Task<bool> () =>
    {
        var temporary = Directory.CreateTempSubdirectory("monitor-recovery-");
        var root = Directory.CreateDirectory(Path.Combine(temporary.FullName, "checkout")).FullName;
        var path = Path.Combine(root, "notes.txt");
        File.WriteAllText(path, "first\n");
        var database = Path.Combine(temporary.FullName, "catalog.db");
        var attempts = 0;
        var service = MonitoringService((_, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--absolute-git-dir"]) =>
                Interlocked.Increment(ref attempts) == 1
                    ? Task.FromException<string>(new CommandException("temporary Git failure"))
                    : Task.FromResult(Path.Combine(root, ".git") + "\n"),
            _ => MonitoringCommand(root, program, args),
        });
        var window = CreateMonitoringWindow(root, database, service);
        window.Show();
        try
        {
            await IdleAsync(window);
            await window.OpenCheckoutFileAsync(root, "notes.txt");
            await IdleAsync(window);
            Assert.AreEqual(1, attempts);

            File.WriteAllText(path, "after activation\n");
            window.Activate();
            await IdleAsync(window);

            var buffer = window.EditorSurface(ReviewWindow.Panes.Document)!.Blocks.OfType<CodeBlock>().Single();
            Assert.AreEqual("after activation", buffer.GetRow(0));
            Assert.IsGreaterThan(1, attempts);
            return true;
        }
        finally
        {
            await CloseAsync(window);
            temporary.Delete(recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task RecoveryCatchesUpGitStateChangesMadeDuringTheOutage() => s_session.Dispatch(async Task<bool> () =>
    {
        var temporary = Directory.CreateTempSubdirectory("monitor-git-state-recovery-");
        var root = Directory.CreateDirectory(Path.Combine(temporary.FullName, "checkout")).FullName;
        var database = Path.Combine(temporary.FullName, "catalog.db");
        var pullRequest = new MovingPullRequest { Checkout = root, Worktree = root, ListedHead = '3' };
        var pullRequestService = pullRequest.Service();
        var gitDirectoryChecks = 0;
        var service = FixtureService((directory, program, args, token) =>
        {
            if (program == "git" && args is ["rev-parse", "--absolute-git-dir"]
                && Interlocked.Increment(ref gitDirectoryChecks) == 1)
                return Task.FromException<string>(new CommandException("temporary Git failure"));
            return pullRequestService.Run(directory, program, args, token);
        });
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new(Guid.NewGuid(), "github.com", "org", "main", root, GitHubId: 101));
        var workspaceRecord = new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 42)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspaceRecord));
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window,
                new(root, "origin", "github.com/org/main", [], []),
                requests.Items.OfType<PullRequest>().Single());
            await IdleAsync(window);
            Assert.AreEqual(1, gitDirectoryChecks);
            var previousDiffs = pullRequest.Diffs;

            pullRequest.Head = '4';
            window.Activate();
            await IdleAsync(window);

            Assert.IsGreaterThan(previousDiffs, pullRequest.Diffs,
                "Re-registering the Git watcher must probe HEAD and refresh the shown diff.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
            temporary.Delete(recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("none")]
    [DataRow("probe")]
    [DataRow("reload")]
    [DataRow("superseded")]
    [DataRow("ignored")]
    [DataRow("ignored-probe-failure")]
    [DataRow("tracked")]
    [DataRow("new-tracked")]
    [DataRow("fallback-before-recovery")]
    [DataRow("fallback")]
    [DataRow("iteration")]
    [DataRow("discovery")]
    public Task RecoveryRescansTrackedEditsMadeDuringGitMonitoringOutage(string failure) => s_session.Dispatch(async Task<bool> () =>
    {
        var temporary = Directory.CreateTempSubdirectory("monitor-file-recovery-");
        var root = temporary.FullName;
        var path = Path.Combine(root, "local.txt");
        File.WriteAllText(path, "before\n");
        var pullRequest = new MovingPullRequest
        {
            History = "1",
            Checkout = root,
            Worktree = root,
            Dirty = true,
            TrackedFiles = "local.txt\0",
            LocalChange = "before",
            StatusPath = "local.txt",
        };
        var pullRequestService = pullRequest.Service();
        var gitDirectoryChecks = 0;
        var failProbe = 0;
        var failReviewMergeBase = 0;
        var failIterationMergeBase = 0;
        var failedIterationMergeBases = 0;
        var failWorktreeDiscovery = 0;
        var failedWorktreeDiscoveries = 0;
        var reloadAttempts = 0;
        var interceptReload = false;
        var reloadWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReloadWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> InterruptReloadAsync(int attempt, string directory, string program,
            IReadOnlyList<string> args, CancellationToken token)
        {
            if (failure is "superseded" or "ignored" or "ignored-probe-failure" && attempt == 1)
            {
                reloadWaiting.TrySetResult();
                await releaseReload.Task;
                return await pullRequestService.Run(directory, program, args, token);
            }
            if (failure is "ignored" or "ignored-probe-failure")
                return await pullRequestService.Run(directory, program, args, token);
            throw new CommandException("temporary local diff failure");
        }
        async Task<string> WaitThenRunAsync(string directory, string program, IReadOnlyList<string> args,
            CancellationToken token, int attempt)
        {
            var result = await pullRequestService.Run(directory, program, args, token);
            if (attempt == 1)
                reloadWaiting.TrySetResult();
            else
                secondReloadWaiting.TrySetResult();
            await releaseReload.Task;
            return result;
        }
        var service = FixtureService((directory, program, args, token) =>
        {
            if (program == "git" && args is ["rev-parse", "--absolute-git-dir"]
                && Interlocked.Increment(ref gitDirectoryChecks) == 1)
                return Task.FromException<string>(new CommandException("temporary Git failure"));
            if (program == "git" && args is ["rev-parse", "HEAD"] && Interlocked.Exchange(ref failProbe, 0) == 1)
                return Task.FromException<string>(new CommandException("temporary checkout probe failure"));
            if (Volatile.Read(ref interceptReload)
                && (failure is "discovery" or "tracked" or "new-tracked" or "fallback-before-recovery")
                && program == "git" && args is ["worktree", "list", "--porcelain", "-z"]
                && Interlocked.Exchange(ref failWorktreeDiscovery, 0) == 1)
            {
                Interlocked.Increment(ref failedWorktreeDiscoveries);
                return Task.FromException<string>(new CommandException("temporary worktree discovery failure"));
            }
            if (Volatile.Read(ref interceptReload) && failure == "fallback"
                && program == "git" && args is ["merge-base", _, var target] && target != "HEAD"
                && Interlocked.Exchange(ref failReviewMergeBase, 0) == 1)
                return Task.FromException<string>(new CommandException("temporary review merge-base failure"));
            if (Volatile.Read(ref interceptReload) && failure == "iteration"
                && program == "git" && args is ["merge-base", _, "HEAD"]
                && Interlocked.Exchange(ref failIterationMergeBase, 0) == 1)
            {
                Interlocked.Increment(ref failedIterationMergeBases);
                return Task.FromException<string>(new CommandException("temporary iteration merge-base failure"));
            }
            if (Volatile.Read(ref interceptReload)
                && (failure is "reload" or "superseded" or "ignored" or "ignored-probe-failure"
                    or "tracked" or "new-tracked")
                && program == "git" && args.FirstOrDefault() == "diff")
            {
                var attempt = Interlocked.Increment(ref reloadAttempts);
                if (failure is "tracked" or "new-tracked")
                {
                    if (attempt == 1)
                        reloadWaiting.TrySetResult();
                    else
                        secondReloadWaiting.TrySetResult();
                    return WaitThenRunAsync(directory, program, args, token, attempt);
                }
                return InterruptReloadAsync(attempt, directory, program, args, token);
            }
            if (Volatile.Read(ref interceptReload) && (failure is "reload" or "superseded")
                && program == "gh" && args is ["pr", "diff", "42", ..])
                return Task.FromException<string>(new CommandException("temporary remote diff failure"));
            return pullRequestService.Run(directory, program, args, token);
        });
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new(Guid.NewGuid(), "github.com", "org", "main", root, GitHubId: 101));
        var workspaceRecord = new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 42)]);
        var database = Path.Combine(temporary.FullName, "catalog.db");
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspaceRecord));
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window,
                new(root, "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false));
            await IdleAsync(window);
            Assert.AreEqual(1, gitDirectoryChecks);
            await Click(MovingPullRequest.IterationButtons(window).Last(),
                () => MovingPullRequest.Files(window).Contains("local.txt"));
            var files = window.FindControl<ListBox>("ReviewFiles")!;
            files.SelectedItem = files.Items.Cast<ReviewBrowserItem>().Single(item => item.Path == "local.txt");
            files.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await IdleAsync(window);
            var diff = window.FindControl<DocumentSurface>("Diff")!;
            Assert.IsTrue(diff.Blocks.OfType<DiffBlock>().Any(block => block.Title == "local.txt"
                && block.SourceLines.Last().Right == "before"));
            var unchangedHead = pullRequest.Head;
            var previousLocalDiffs = pullRequest.LocalDiffs;

            if (failure is not ("tracked" or "new-tracked"))
            {
                File.WriteAllText(path, "after outage\n");
                pullRequest.LocalChange = "after";
                Watches.Raise(path);
            }

            if (failure == "probe")
                Interlocked.Exchange(ref failProbe, 1);
            if (failure is "reload" or "superseded" or "ignored" or "ignored-probe-failure"
                or "tracked" or "new-tracked" or "fallback"
                or "iteration" or "discovery" or "fallback-before-recovery")
                Volatile.Write(ref interceptReload, true);
            if (failure == "fallback")
                Interlocked.Exchange(ref failReviewMergeBase, 1);
            if (failure == "iteration")
                Interlocked.Exchange(ref failIterationMergeBase, 1);
            if (failure is "discovery" or "tracked" or "new-tracked" or "fallback-before-recovery")
                Interlocked.Exchange(ref failWorktreeDiscovery, 1);
            if (failure == "fallback-before-recovery")
            {
                await window.RefreshCurrentReviewFilesAsync();
                await IdleAsync(window);
                Assert.AreEqual(1, failedWorktreeDiscoveries);
                Assert.IsTrue(CurrentReviewIsWorkingTree(window),
                    "Monitoring must recover and reload the shown review after discovery temporarily falls back to GitHub.");
            }
            if (failure == "discovery")
            {
                typeof(ReviewWindow).GetMethod("ReconcileMonitors", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, null);
                await IdleAsync(window);
            }
            window.Activate();
            if (failure == "superseded")
            {
                await WaitForSignal(reloadWaiting.Task);
                await window.RefreshCurrentReviewFilesAsync();
                releaseReload.TrySetResult();
            }
            if (failure is "ignored" or "ignored-probe-failure")
            {
                await WaitForSignal(reloadWaiting.Task);
                var ignored = Path.Combine(root, "bin", "out.dll");
                if (failure == "ignored-probe-failure")
                    Interlocked.Exchange(ref failProbe, 1);
                var method = typeof(ReviewWindow).GetMethod("CheckoutChangedAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                await WaitForSignal((Task)method.Invoke(window,
                    [root, new CheckoutChanges([ignored], false, false), true])!);
                Assert.AreEqual(1, reloadAttempts, "Ignored build output must not replace the held recovery reload.");
                releaseReload.TrySetResult();
            }
            if (failure is "tracked" or "new-tracked")
            {
                await IdleAsync(window);
                Assert.IsFalse(CurrentReviewHasCheckout(window),
                    "The first recovery reload must leave a GitHub fallback while worktree discovery is unavailable.");
                window.Activate();
                await WaitForSignal(reloadWaiting.Task);
                var eventPath = failure == "new-tracked" ? Path.Combine(root, "new.txt") : path;
                if (failure == "new-tracked")
                {
                    File.WriteAllText(eventPath, "after outage\n");
                    pullRequest.LocalPath = "new.txt";
                    pullRequest.StatusPath = "new.txt";
                    pullRequest.TrackedFiles = "local.txt\0new.txt\0";
                }
                else
                    File.WriteAllText(eventPath, "after outage\n");
                pullRequest.LocalChange = "after";
                var method = typeof(ReviewWindow).GetMethod("CheckoutChangedAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                var eventTask = (Task)method.Invoke(window,
                    [root, new CheckoutChanges([eventPath], false, false), true])!;
                await WaitForSignal(secondReloadWaiting.Task);
                Assert.AreEqual(2, reloadAttempts, "A tracked change during recovery must replace the held reload.");
                releaseReload.TrySetResult();
                await eventTask;
            }
            if (failure is "fallback" or "iteration")
            {
                await IdleAsync(window);
                if (failure == "fallback")
                    Assert.IsFalse(CurrentReviewIsWorkingTree(window),
                        "A successful GitHub fallback must not count as recovering the local checkout.");
                else
                {
                    Assert.AreEqual(1, failedIterationMergeBases);
                    Assert.IsTrue(CurrentReviewFileLoadFailed(window),
                        "A failed selected working-tree iteration must not count as a completed reload.");
                }
            }
            if (failure == "discovery")
            {
                Assert.IsGreaterThan(1, gitDirectoryChecks);
                Assert.AreEqual(1, failedWorktreeDiscoveries);
                Assert.IsFalse(CurrentReviewHasCheckout(window),
                    "A worktree-discovery failure must fall back without claiming a verified checkout.");
            }
            await IdleAsync(window);
            if (failure == "ignored-probe-failure")
            {
                await IdleAsync(window);
                var recoveredDiffs = pullRequest.LocalDiffs;
                window.Activate();
                await IdleAsync(window);
                Assert.IsGreaterThan(recoveredDiffs, pullRequest.LocalDiffs,
                    "An unverified ignored-file event must preserve recovery for a later full scan without causing an immediate reload.");
            }
            if (failure is not ("none" or "ignored" or "ignored-probe-failure" or "tracked" or "new-tracked"))
            {
                if (failure is "reload" or "superseded")
                    Assert.AreEqual(failure == "reload" ? 1 : 2, reloadAttempts);
                Volatile.Write(ref interceptReload, false);
                window.Activate();
                await IdleAsync(window);
            }

            Assert.IsGreaterThan(previousLocalDiffs, pullRequest.LocalDiffs,
                "Recovering Git monitoring must fully rescan a tracked file edit even when HEAD and the dirty flag did not change.");
            if (failure is "tracked" or "new-tracked")
            {
                var currentDiff = (PullRequestDiff)CurrentReviewDocument(window).GetType()
                    .GetProperty("Diff")!.GetValue(CurrentReviewDocument(window))!;
                Assert.IsTrue(currentDiff.Rows.Any(row => row.IsAdded && row.Text == "+after"),
                    "A tracked file event during recovery must not leave the refreshed pull request on the earlier diff.");
            }
            if (failure is "fallback" or "iteration" or "discovery" or "tracked" or "new-tracked"
                or "fallback-before-recovery")
            {
                Assert.IsTrue(CurrentReviewIsWorkingTree(window),
                    "The retry must refresh the local working-tree diff after the failed/fallback attempt.");
                Assert.IsFalse(CurrentReviewFileLoadFailed(window),
                    "The retry must replace the failed or fallback file set.");
            }
            else
            {
                Assert.IsTrue(diff.Blocks.OfType<DiffBlock>().Any(block => block.Title == "local.txt"
                    && block.SourceLines.Last().Right == "after"),
                    "The refreshed working-tree diff must include the tracked file's new contents.");
            }
            Assert.AreEqual(unchangedHead, pullRequest.Head);
            Assert.IsTrue(pullRequest.Dirty);
            return true;
        }
        finally
        {
            releaseReload.TrySetResult();
            await CloseAsync(window);
            temporary.Delete(recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task VerifiedBehindCheckoutCompletesRecoveryRescanOnce() => s_session.Dispatch(async Task<bool> () =>
    {
        var temporary = Directory.CreateTempSubdirectory("monitor-behind-recovery-");
        var root = temporary.FullName;
        var pullRequest = new MovingPullRequest { Checkout = root, Worktree = root, Dirty = false };
        var pullRequestService = pullRequest.Service();
        var gitDirectoryChecks = 0;
        static string Sha(char value) => new(value, 40);
        var service = FixtureService((directory, program, args, token) =>
        {
            if (program == "git" && args is ["rev-parse", "--absolute-git-dir"]
                && Interlocked.Increment(ref gitDirectoryChecks) == 1)
                return Task.FromException<string>(new CommandException("temporary Git failure"));
            if (program == "git" && args is ["worktree", "list", "--porcelain", "-z"])
                return Task.FromResult($"worktree {root}\0HEAD {Sha('2')}\0branch refs/heads/topic\0\0");
            if (program == "git" && args is ["rev-parse", "HEAD"])
                return Task.FromResult(Sha('2') + "\n");
            if (program == "git" && args is ["merge-base", var left, var right]
                && left == Sha('2') && right == Sha('3'))
                return Task.FromResult(Sha('2') + "\n");
            return pullRequestService.Run(directory, program, args, token);
        });
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new(Guid.NewGuid(), "github.com", "org", "main", root, GitHubId: 101));
        var database = Path.Combine(temporary.FullName, "catalog.db");
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
                [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 42)])));
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window,
                new(root, "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false));
            await IdleAsync(window);
            Assert.IsFalse(CurrentReviewIsWorkingTree(window));
            Assert.AreEqual("Behind", CurrentReviewCheckoutState(window));

            window.Activate();
            await IdleAsync(window);
            var recoveredDiffs = pullRequest.Diffs;
            Assert.IsGreaterThan(0, recoveredDiffs);
            Assert.AreEqual("Behind", CurrentReviewCheckoutState(window));
            Assert.IsTrue(gitDirectoryChecks > 1);

            window.Activate();
            await IdleAsync(window);
            Assert.AreEqual(recoveredDiffs, pullRequest.Diffs,
                "A verified behind checkout completes the recovery rescan instead of retrying on every activation.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
            temporary.Delete(recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task VerifiedBehindCheckoutIgnoresRepeatedOverflowEvents() => s_session.Dispatch(async Task<bool> () =>
    {
        var temporary = Directory.CreateTempSubdirectory("monitor-behind-overflow-");
        var root = temporary.FullName;
        var pullRequest = new MovingPullRequest { Checkout = root, Worktree = root, Dirty = false };
        var pullRequestService = pullRequest.Service();
        static string Sha(char value) => new(value, 40);
        var service = FixtureService((directory, program, args, token) =>
        {
            if (program == "git" && args is ["worktree", "list", "--porcelain", "-z"])
                return Task.FromResult($"worktree {root}\0HEAD {Sha('2')}\0branch refs/heads/topic\0\0");
            if (program == "git" && args is ["rev-parse", "HEAD"])
                return Task.FromResult(Sha('2') + "\n");
            if (program == "git" && args is ["merge-base", var left, var right]
                && left == Sha('2') && right == Sha('3'))
                return Task.FromResult(Sha('2') + "\n");
            return pullRequestService.Run(directory, program, args, token);
        });
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new(Guid.NewGuid(), "github.com", "org", "main", root, GitHubId: 101));
        var database = Path.Combine(temporary.FullName, "catalog.db");
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
                [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 42)])));
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window,
                new(root, "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false));
            await IdleAsync(window);
            Assert.IsFalse(CurrentReviewIsWorkingTree(window));
            Assert.AreEqual("Behind", CurrentReviewCheckoutState(window));
            var initialDiffs = pullRequest.Diffs;
            Assert.IsGreaterThan(0, initialDiffs);

            var method = typeof(ReviewWindow).GetMethod("CheckoutChangedAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            for (var i = 0; i < 3; i++)
            {
                await (Task)method.Invoke(window,
                    [root, new CheckoutChanges([], false, true), true])!;
                Assert.AreEqual(initialDiffs, pullRequest.Diffs,
                    "An empty overflow event must not reload a verified non-working-tree checkout.");
            }

            Assert.IsFalse(CurrentReviewIsWorkingTree(window));
            Assert.AreEqual("Behind", CurrentReviewCheckoutState(window));
            Assert.IsFalse(CurrentReviewFileLoadFailed(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
            temporary.Delete(recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task PendingFileEventStillRefreshesAfterRecoveryFinishes() => s_session.Dispatch(async Task<bool> () =>
    {
        var temporary = Directory.CreateTempSubdirectory("monitor-recovery-event-");
        var root = temporary.FullName;
        var path = Path.Combine(root, "local.txt");
        File.WriteAllText(path, "before\n");
        var pullRequest = new MovingPullRequest
        {
            History = "1", Checkout = root, Worktree = root, ListedHead = '1', Dirty = true,
            TrackedFiles = "local.txt\0", StatusPath = "local.txt", LocalChange = "before",
        };
        var pullRequestService = pullRequest.Service();
        var allowRecovery = 0;
        var failRecoveryDiscovery = 0;
        var service = FixtureService((directory, program, args, token) =>
        {
            if (program == "git" && args is ["rev-parse", "--absolute-git-dir"])
            {
                if (Volatile.Read(ref allowRecovery) == 0)
                    return Task.FromException<string>(new CommandException("temporary Git directory failure"));
            }
            if (program == "git" && args is ["worktree", "list", "--porcelain", "-z"]
                && Interlocked.Exchange(ref failRecoveryDiscovery, 0) == 1)
                return Task.FromException<string>(new CommandException("temporary worktree discovery failure"));
            return pullRequestService.Run(directory, program, args, token);
        });
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
            new(Guid.NewGuid(), "github.com", "org", "main", root, GitHubId: 101));
        var database = Path.Combine(root, "catalog.db");
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
                [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 42)])));
        }

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            await window.OpenCheckoutFileAsync(root, "local.txt");
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window,
                new(root, "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false));
            await IdleAsync(window);
            await Click(MovingPullRequest.IterationButtons(window).Last(),
                () => MovingPullRequest.Files(window).Contains("local.txt"));

            Interlocked.Exchange(ref failRecoveryDiscovery, 1);
            Volatile.Write(ref allowRecovery, 1);
            window.Activate();
            await IdleAsync(window);
            Assert.IsFalse(CurrentReviewHasCheckout(window));
            var pendingRoots = (HashSet<string>)typeof(ReviewWindow)
                .GetField("_pendingMonitorRescans", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(window)!;
            Assert.IsTrue(pendingRoots.Contains(root));

            var diskChecks = 0;
            window.BeforeMonitorDiskCheck = async () =>
            {
                if (Interlocked.Increment(ref diskChecks) == 1)
                {
                    waiting.TrySetResult();
                    await release.Task;
                }
            };
            var check = (Task)typeof(ReviewWindow).GetMethod("CheckoutChangedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, [root, new CheckoutChanges([path], false, false), true])!;
            await WaitForSignal(waiting.Task);

            window.Activate();
            await IdleAsync(window);
            Assert.IsFalse(check.IsCompleted);
            Assert.IsTrue(CurrentReviewHasCheckout(window));
            Assert.IsFalse(pendingRoots.Contains(root), "The overflow rescan must finish before the file changes.");
            var recoveredDiffs = pullRequest.LocalDiffs;

            File.WriteAllText(path, "after\n");
            pullRequest.LocalChange = "after";
            release.TrySetResult();
            await WaitForSignal(check);
            await IdleAsync(window);

            Assert.IsGreaterThan(recoveredDiffs, pullRequest.LocalDiffs,
                "A listed file event must still refresh the review after another rescan completes.");
            var currentDiff = (PullRequestDiff)CurrentReviewDocument(window).GetType()
                .GetProperty("Diff")!.GetValue(CurrentReviewDocument(window))!;
            Assert.IsTrue(currentDiff.Rows.Any(row => row.IsAdded && row.Text == "+after"));
            return true;
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            temporary.Delete(recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task PendingRecoveryDiskCheckDoesNotRestartOtherWorkspaceReview() => s_session.Dispatch(async Task<bool> () =>
    {
        var temporary = Directory.CreateTempSubdirectory("monitor-recovery-owner-");
        var rootA = Directory.CreateDirectory(Path.Combine(temporary.FullName, "root-a")).FullName;
        var rootB = Directory.CreateDirectory(Path.Combine(temporary.FullName, "root-b")).FullName;
        var pathA = Path.Combine(rootA, "local.txt");
        var pathB = Path.Combine(rootB, "local.txt");
        File.WriteAllText(pathA, "root-a\n");
        File.WriteAllText(pathB, "root-b\n");
        var database = Path.Combine(temporary.FullName, "catalog.db");

        var reviewA = new MovingPullRequest
        {
            History = "1", Checkout = rootA, Worktree = rootA, ListedHead = '1', Dirty = true,
            TrackedFiles = "local.txt\0", StatusPath = "local.txt", LocalChange = "root-a",
        };
        var reviewB = new MovingPullRequest
        {
            History = "1", Checkout = rootB, Worktree = rootB, ListedHead = '1', Dirty = true,
            TrackedFiles = "local.txt\0", StatusPath = "local.txt", LocalChange = "root-b",
        };
        var serviceA = reviewA.Service();
        var serviceB = reviewB.Service();
        var gitDirectoryChecks = 0;
        var allowRecovery = 0;
        var failRecoveryDiscovery = 0;
        var failedRecoveryDiscoveries = 0;
        var service = FixtureService((directory, program, args, token) =>
        {
            if (WorkspaceStore.PathComparer.Equals(directory, rootA) && program == "git"
                && args is ["rev-parse", "--absolute-git-dir"])
            {
                Interlocked.Increment(ref gitDirectoryChecks);
                if (Volatile.Read(ref allowRecovery) == 0)
                    return Task.FromException<string>(new CommandException("temporary Git directory failure"));
            }
            if (WorkspaceStore.PathComparer.Equals(directory, rootA) && program == "git"
                && args is ["worktree", "list", "--porcelain", "-z"]
                && Interlocked.Exchange(ref failRecoveryDiscovery, 0) == 1)
            {
                Interlocked.Increment(ref failedRecoveryDiscoveries);
                return Task.FromException<string>(new CommandException("temporary worktree discovery failure"));
            }
            if (WorkspaceStore.PathComparer.Equals(directory, rootB) && program == "git"
                && args is ["remote", "get-url", "origin"])
                return Task.FromResult("https://github.com/org/beta.git\n");
            return WorkspaceStore.PathComparer.Equals(directory, rootB)
                ? serviceB.Run(directory, program, args, token)
                : serviceA.Run(directory, program, args, token);
        });

        var (catalog, repositoryA) = WorkspaceCatalog.Empty.AddRepository(
            new(Guid.NewGuid(), "github.com", "org", "main", rootA, GitHubId: 101));
        (catalog, var repositoryB) = catalog.AddRepository(
            new(Guid.NewGuid(), "github.com", "org", "beta", rootB, GitHubId: 110));
        var workspaceA = new WorkspaceRecord(Guid.NewGuid(), "Root A",
            [WorkspaceItem.ForRepository(repositoryA.Id), WorkspaceItem.ForPullRequest(repositoryA.Id, 42)]);
        var workspaceB = new WorkspaceRecord(Guid.NewGuid(), "Root B",
            [WorkspaceItem.ForRepository(repositoryB.Id), WorkspaceItem.ForPullRequest(repositoryB.Id, 42)]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(workspaceA).AddWorkspace(workspaceB));
        }

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            await window.OpenCheckoutFileAsync(rootA, "local.txt");
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window,
                new(rootA, "origin", "github.com/org/main", [], []),
                new(42, "Root A review", "author", false));
            await IdleAsync(window);
            Assert.IsGreaterThan(0, gitDirectoryChecks);
            await Click(MovingPullRequest.IterationButtons(window).Last(),
                () => MovingPullRequest.Files(window).Contains("local.txt"));
            var documentA = CurrentReviewDocument(window);

            Interlocked.Exchange(ref failRecoveryDiscovery, 1);
            Volatile.Write(ref allowRecovery, 1);
            window.Activate();
            await IdleAsync(window);
            Assert.IsGreaterThan(1, gitDirectoryChecks);
            Assert.AreEqual(1, failedRecoveryDiscoveries);
            Assert.IsFalse(CurrentReviewHasCheckout(window),
                "The failed recovery discovery must leave the rescan pending.");

            var pendingRoots = (HashSet<string>)typeof(ReviewWindow)
                .GetField("_pendingMonitorRescans", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(window)!;
            var pendingReviews = (System.Collections.IDictionary)typeof(ReviewWindow)
                .GetField("_pendingMonitorRescanReviews", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(window)!;
            var pendingFiles = (Dictionary<string, HashSet<string>>)
                typeof(ReviewWindow).GetField("_pendingMonitorRescanFiles", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(window)!;
            Assert.IsTrue(pendingRoots.Contains(rootA));
            Assert.AreSame(documentA, pendingReviews[rootA]);
            Assert.IsTrue(pendingFiles[rootA].Contains("local.txt"));

            window.BeforeMonitorDiskCheck = async () =>
            {
                waiting.TrySetResult();
                await release.Task;
            };
            File.WriteAllText(pathA, "root-a changed\n");
            var check = (Task)typeof(ReviewWindow).GetMethod("CheckoutChangedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, [rootA, new CheckoutChanges([pathA], false, false), true])!;
            await WaitForSignal(waiting.Task);

            rail.SelectedItem = rail.Items.OfType<WorkspaceEntry>().Single(entry => entry.Id == workspaceB.Id);
            await WaitFor(() => ((WorkspaceEntry)rail.SelectedItem!).Id == workspaceB.Id
                && window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Root B", window);
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window,
                new(rootB, "origin", "github.com/org/beta", [], []),
                window.FindControl<ListBox>("ItemTabs")!.Items.OfType<PullRequest>()
                    .Single(request => request.Number == 42));
            await IdleAsync(window);
            var documentB = CurrentReviewDocument(window);
            Assert.IsNotNull(documentB, "Review B must actually be shown.");
            Assert.AreNotSame(documentA, documentB);
            await Click(MovingPullRequest.IterationButtons(window).Last(),
                () => MovingPullRequest.Files(window).Contains("local.txt"));
            var filesets = (System.Collections.IDictionary)documentB.GetType().GetProperty("FileSets")!.GetValue(documentB)!;
            var wholeFileset = filesets[""];
            var currentFileset = documentB.GetType().GetProperty("Current")!.GetValue(documentB);
            Assert.IsNotNull(wholeFileset);
            Assert.IsNotNull(currentFileset);
            Assert.IsGreaterThan(0, reviewB.LocalDiffs);
            Assert.IsFalse(check.IsCompleted, "The root A event must still be held while review B loads.");

            var diffsBeforeRelease = reviewB.Diffs;
            var localDiffsBeforeRelease = reviewB.LocalDiffs;
            var filesBeforeRelease = window.FindControl<ListBox>("ReviewFiles")!.Items
                .OfType<ReviewBrowserItem>().Select(item => item.Path).ToArray();

            release.SetResult();
            await WaitForSignal(check);
            await IdleAsync(window);

            Assert.AreSame(documentB, CurrentReviewDocument(window));
            Assert.AreSame(wholeFileset, filesets[""], "Review B's whole-review fileset must not be replaced.");
            Assert.AreSame(currentFileset, documentB.GetType().GetProperty("Current")!.GetValue(documentB),
                "Review B's selected fileset must not be replaced.");
            Assert.AreEqual(diffsBeforeRelease, reviewB.Diffs,
                "Releasing Root A's pending recovery disk check must not restart Root B's pull-request diff load.");
            Assert.AreEqual(localDiffsBeforeRelease, reviewB.LocalDiffs,
                "Releasing Root A's pending recovery disk check must not restart Root B's local diff load.");
            CollectionAssert.AreEqual(filesBeforeRelease, window.FindControl<ListBox>("ReviewFiles")!.Items
                .OfType<ReviewBrowserItem>().Select(item => item.Path).ToArray(),
                "Releasing Root A's pending recovery disk check must not replace Root B's fileset.");
            return true;
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            temporary.Delete(recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task FailedMonitorProbeKeepsNewerReviewStatus(bool holdDiskCheck) => s_session.Dispatch(async Task<bool> () =>
    {
        var temporary = Directory.CreateTempSubdirectory("monitor-status-authority-");
        var root = temporary.FullName;
        File.WriteAllText(Path.Combine(root, "notes.txt"), "notes\n");
        var pullRequest = new MovingPullRequest { Checkout = root, Worktree = root, Dirty = true };
        var inner = pullRequest.Service();
        var hold = false;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> FailAsync()
        {
            if (!holdDiskCheck)
            {
                waiting.TrySetResult();
                await release.Task;
            }
            throw new CommandException("checkout probe failed");
        }
        var service = FixtureService((directory, program, args, token) =>
            Volatile.Read(ref hold) && program == "git" && args is ["rev-parse", "HEAD"]
                ? FailAsync() : inner.Run(directory, program, args, token));
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", root, GitHubId: 101));
        var database = Path.Combine(root, "catalog.db");
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
                [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 42)])));
        }
        var output = OutputChannels.Shared.Get("Git");
        output.Clear();
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            await window.OpenCheckoutFileAsync(root, "notes.txt");
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window, new(root, "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false));
            await IdleAsync(window);
            if (holdDiskCheck)
                window.BeforeMonitorDiskCheck = async () =>
                {
                    waiting.TrySetResult();
                    await release.Task;
                };
            Volatile.Write(ref hold, true);
            window.Activate();
            await WaitForSignal(waiting.Task);
            KeyInput.Send(window.FindControl<DocumentSurface>("Diff")!, "\\rt");
            const string notice = "Review files are read-only. Press \\rt to edit them again.";
            Assert.AreEqual(notice, window.FindControl<TextBlock>("Status")!.Text);
            release.SetResult();
            await IdleAsync(window);
            Assert.AreEqual(notice, window.FindControl<TextBlock>("Status")!.Text);
            StringAssert.Contains(string.Join('\n', output.Lines), "Couldn't verify the checkout; keeping the current diff.");
            return true;
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            temporary.Delete(recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task UnreadableMonitoredBufferKeepsNewerReviewStatus(bool catchUp) => s_session.Dispatch(async Task<bool> () =>
    {
        var temporary = Directory.CreateTempSubdirectory("monitor-disk-status-");
        var root = temporary.FullName;
        var path = Path.Combine(root, "local.txt");
        File.WriteAllText(path, "two\n");
        var pullRequest = new MovingPullRequest
        {
            History = "1", Checkout = root, Worktree = root, Dirty = true,
            TrackedFiles = "local.txt\0", StatusPath = "local.txt",
        };
        var database = Path.Combine(root, "catalog.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", root, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
                [WorkspaceItem.ForRepository(repository.Id)])));
        }
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = OutputChannels.Shared.Get("Git");
        output.Clear();
        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            await window.OpenCheckoutFileAsync(root, "local.txt");
            var buffer = (CodeBlock)window.FindControl<DocumentSurface>("Diff")!.Blocks.Single();
            await IdleAsync(window);
            await OpenFixturePullRequestAsync(window, new(root, "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false));
            await IdleAsync(window);
            await Click(MovingPullRequest.IterationButtons(window).Last(),
                () => MovingPullRequest.Files(window).Contains("local.txt"));
            var files = window.FindControl<ListBox>("ReviewFiles")!;
            files.SelectedItem = files.Items.Cast<ReviewBrowserItem>().Single(item => item.Path == "local.txt");
            files.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await IdleAsync(window);
            var block = FocusSingleEditableDiffBlock(window, "local.txt", buffer);
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                stream.SetLength(WorkspaceFiles.MaximumFileBytes + 1);
            window.BeforeMonitorDiskCheck = async () =>
            {
                waiting.TrySetResult();
                await release.Task;
            };
            var method = typeof(ReviewWindow).GetMethod(catchUp ? "CatchUpOpenBuffersAsync" : "CheckoutChangedAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var check = (Task)method.Invoke(window, catchUp ? [root] : [root, new CheckoutChanges([], true, false), true])!;
            await WaitForSignal(waiting.Task);
            KeyInput.Send(window.FindControl<DocumentSurface>("Diff")!, "\\rt");
            const string notice = "Review files are read-only. Press \\rt to edit them again.";
            Assert.AreEqual(notice, window.FindControl<TextBlock>("Status")!.Text);
            release.SetResult();
            await WaitForSignal(check);
            Assert.AreSame(buffer, block.File);
            Assert.AreEqual("two", buffer.GetRow(0));
            Assert.AreEqual(notice, window.FindControl<TextBlock>("Status")!.Text);
            StringAssert.Contains(string.Join('\n', output.Lines), "Couldn't verify local.txt on disk:");
            return true;
        }
        finally
        {
            release.TrySetResult();
            await CloseAsync(window);
            temporary.Delete(recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task UnreadableUneditedBufferIsKeptWithoutAnExternalChangeWarning() => s_session.Dispatch(async Task<bool> () =>
    {
        var temporary = Directory.CreateTempSubdirectory("monitor-unreadable-buffer-");
        var root = Directory.CreateDirectory(Path.Combine(temporary.FullName, "checkout")).FullName;
        var path = Path.Combine(root, "notes.txt");
        File.WriteAllText(path, "original\n");
        var database = Path.Combine(temporary.FullName, "catalog.db");
        var service = MonitoringService((_, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--absolute-git-dir"]) =>
                Task.FromException<string>(new CommandException("temporary Git failure")),
            _ => MonitoringCommand(root, program, args),
        });
        var window = CreateMonitoringWindow(root, database, service);
        window.Show();
        try
        {
            await IdleAsync(window);
            await window.OpenCheckoutFileAsync(root, "notes.txt");
            await IdleAsync(window);
            var buffer = window.EditorSurface(ReviewWindow.Panes.Document)!.Blocks.OfType<CodeBlock>().Single();

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                stream.SetLength(WorkspaceFiles.MaximumFileBytes + 1);
            Watches.Raise(path);
            await AdvanceAsync(window, TimeSpan.FromMilliseconds(400));

            Assert.AreEqual("original", buffer.GetRow(0));
            Assert.IsFalse(buffer.IsDirty);
            StringAssert.Contains(window.FindControl<TextBlock>("Status")!.Text!, "Couldn't verify");
            Assert.IsFalse(window.FindControl<TextBlock>("Status")!.Text!.Contains("changed on disk", StringComparison.Ordinal));
            return true;
        }
        finally
        {
            await CloseAsync(window);
            temporary.Delete(recursive: true);
        }
    }, TestContext.CancellationToken);

    private ReviewWindow CreateMonitoringWindow(string root, string database, ReviewService service)
    {
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new(
            Guid.NewGuid(), "github.com", "org", "main", root, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
                [WorkspaceItem.ForRepository(repository.Id)])));
        }

        return new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
    }

    private static ReviewService MonitoringService(RunCommand run) => new(run);

    private static bool CurrentReviewIsWorkingTree(ReviewWindow window)
    {
        var document = CurrentReviewDocument(window);
        var diff = document.GetType().GetProperty("Diff")!.GetValue(document)!;
        return (bool)diff.GetType().GetProperty("IsWorkingTree")!.GetValue(diff)!;
    }

    private static bool CurrentReviewHasCheckout(ReviewWindow window)
    {
        var document = CurrentReviewDocument(window);
        var diff = document.GetType().GetProperty("Diff")!.GetValue(document)!;
        return diff.GetType().GetProperty("Checkout")!.GetValue(diff) is not null;
    }

    private static string CurrentReviewCheckoutState(ReviewWindow window)
    {
        var document = CurrentReviewDocument(window);
        var diff = document.GetType().GetProperty("Diff")!.GetValue(document)!;
        var checkout = diff.GetType().GetProperty("Checkout")!.GetValue(diff)!;
        return checkout.GetType().GetProperty("State")!.GetValue(checkout)!.ToString()!;
    }

    private static bool CurrentReviewFileLoadFailed(ReviewWindow window)
    {
        var document = CurrentReviewDocument(window);
        return (bool)document.GetType().GetProperty("FileLoadFailed")!.GetValue(document)!;
    }

    private static Task<string> FailGitDirectoryProbe(ref int attempts)
    {
        Interlocked.Increment(ref attempts);
        return Task.FromException<string>(new CommandException("temporary Git failure"));
    }

    private static Task<string> MonitoringCommand(string root, string program, IReadOnlyList<string> args) => (program, args) switch
    {
        ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(root + "\n"),
        ("git", ["remote"]) => Task.FromResult("origin\n"),
        ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/main.git\n"),
        ("gh", ["pr", "list", ..]) => Task.FromResult("[]"),
        ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
        _ => Task.FromException<string>(new CommandException($"Unexpected {program} {string.Join(' ', args)}")),
    };
}
