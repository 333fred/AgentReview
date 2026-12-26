using System.Reflection;
using Avalonia.Controls;
using Avalonia.Input;
using AgentReview.Core;
using AgentReview.Desktop.Editor;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task OlderAttachmentFailureCannotDetachNewerBuffer(bool failOlderBeforeNewerCompletes) =>
        s_session.Dispatch(async Task<bool> () =>
        {
            var temporary = Directory.CreateTempSubdirectory("editable-attachment-authority-");
            var root = temporary.FullName;
            var path = Path.Combine(root, "local.txt");
            File.WriteAllText(path, "two\n");
            var pullRequest = new MovingPullRequest
            {
                History = "1",
                Checkout = root,
                Worktree = root,
                Dirty = true,
                TrackedFiles = "local.txt\0",
                StatusPath = "local.txt",
            };
            var inner = pullRequest.Service();
            var hold = 0;
            var checks = 0;
            var olderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var newerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOlder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseNewer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<string> FailOlderAsync()
            {
                olderStarted.TrySetResult();
                await releaseOlder.Task;
                throw new CommandException("The older checkout check failed.");
            }

            async Task<string> ReleaseNewerAsync(string directory, IReadOnlyList<string> args, CancellationToken token)
            {
                newerStarted.TrySetResult();
                await releaseNewer.Task;
                return await inner.Run(directory, "git", args, token);
            }

            var service = FixtureService((directory, program, args, token) =>
            {
                if (Volatile.Read(ref hold) != 0 && program == "git" && args is ["rev-parse", "HEAD"])
                {
                    return Interlocked.Increment(ref checks) switch
                    {
                        1 => FailOlderAsync(),
                        2 => ReleaseNewerAsync(directory, args, token),
                        _ => inner.Run(directory, program, args, token),
                    };
                }

                return inner.Run(directory, program, args, token);
            });
            var database = Path.Combine(temporary.FullName, "catalog.db");
            var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new(
                Guid.NewGuid(), "github.com", "org", "main", root, GitHubId: 101));
            using (var store = new WorkspaceCatalogStore(database))
            {
                store.Load();
                store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
                    [WorkspaceItem.ForRepository(repository.Id)])));
            }

            var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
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

                var diffBlock = FocusSingleEditableDiffBlock(window, "local.txt", buffer);
                Assert.AreSame(buffer, diffBlock.File);
                Volatile.Write(ref hold, 1);

                var older = StartCurrentEditableAttachment(window);
                await WaitForSignal(olderStarted.Task);
                var newer = StartCurrentEditableAttachment(window);
                await WaitForSignal(newerStarted.Task);

                if (failOlderBeforeNewerCompletes)
                {
                    releaseOlder.SetResult();
                    await WaitForSignal(older);
                    Assert.AreSame(buffer, diffBlock.File,
                        "A superseded failure must not detach the buffer while the newer check is pending.");
                    releaseNewer.SetResult();
                    await WaitForSignal(newer);
                }
                else
                {
                    releaseNewer.SetResult();
                    await WaitForSignal(newer);
                    Assert.AreSame(buffer, diffBlock.File);
                    releaseOlder.SetResult();
                    await WaitForSignal(older);
                }

                Assert.AreSame(buffer, diffBlock.File,
                    "The latest verified attachment must remain attached after the older failure completes.");
                return true;
            }
            finally
            {
                releaseOlder.TrySetResult();
                releaseNewer.TrySetResult();
                await CloseAsync(window);
                temporary.Delete(recursive: true);
            }
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task ChangedNoticeWithVerificationLikeFilenameKeepsDirtyBufferAttached() =>
        s_session.Dispatch(async Task<bool> () =>
        {
            var temporary = Directory.CreateTempSubdirectory("editable-attachment-notice-");
            var root = temporary.FullName;
            const string fileName = "Couldn't verify app.cs";
            var path = Path.Combine(root, fileName);
            File.WriteAllText(path, "two\n");
            var pullRequest = new MovingPullRequest
            {
                History = "1",
                Checkout = root,
                Worktree = root,
                Dirty = true,
                TrackedFiles = fileName + "\0",
                LocalPath = fileName,
                StatusPath = fileName,
            };
            var database = Path.Combine(temporary.FullName, "catalog.db");
            var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new(
                Guid.NewGuid(), "github.com", "org", "main", root, GitHubId: 101));
            using (var store = new WorkspaceCatalogStore(database))
            {
                store.Load();
                store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
                    [WorkspaceItem.ForRepository(repository.Id)])));
            }

            var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database),
                sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
            window.Show();
            try
            {
                await IdleAsync(window);
                await window.OpenCheckoutFileAsync(root, fileName);
                var surface = window.FindControl<DocumentSurface>("Diff")!;
                var buffer = (CodeBlock)surface.Blocks.Single();
                surface.Focus();
                KeyInput.Send(surface, "A");
                KeyInput.Type(surface, "!");
                KeyInput.Send(surface, "<Esc>");
                Assert.IsTrue(buffer.IsDirty);
                File.WriteAllText(path, "external change\n");

                await OpenFixturePullRequestAsync(window, new(root, "origin", "github.com/org/main", [], []),
                    new(42, "Iterate", "author", false));
                await IdleAsync(window);
                await Click(MovingPullRequest.IterationButtons(window).Last(),
                    () => MovingPullRequest.Files(window).Contains(fileName));
                var files = window.FindControl<ListBox>("ReviewFiles")!;
                files.SelectedItem = files.Items.Cast<ReviewBrowserItem>().Single(item => item.Path == fileName);
                files.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                await IdleAsync(window);

                var diffBlock = FocusSingleEditableDiffBlock(window, fileName, buffer);
                await WaitForSignal(StartCurrentEditableAttachment(window));
                Assert.AreSame(buffer, diffBlock.File,
                    "A confirmed external change is editable even when its filename starts with the unreadable notice text.");
                Assert.IsTrue(buffer.IsDirty);
                StringAssert.Contains(window.FindControl<TextBlock>("Status")!.Text!,
                    $"{fileName} changed on disk. :e! discards your changes and reloads it; :w! overwrites it.");
                return true;
            }
            finally
            {
                await CloseAsync(window);
                temporary.Delete(recursive: true);
            }
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task FailedAttachmentKeepsNewerReviewStatusButDetachesBuffer() =>
        s_session.Dispatch(async Task<bool> () =>
        {
            var temporary = Directory.CreateTempSubdirectory("attachment-status-authority-");
            var root = temporary.FullName;
            File.WriteAllText(Path.Combine(root, "local.txt"), "two\n");
            var pullRequest = new MovingPullRequest
            {
                History = "1", Checkout = root, Worktree = root, Dirty = true,
                TrackedFiles = "local.txt\0", StatusPath = "local.txt",
            };
            var inner = pullRequest.Service();
            var hold = false;
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<string> FailAsync()
            {
                waiting.TrySetResult();
                await release.Task;
                throw new CommandException("checkout check failed");
            }
            var service = FixtureService((directory, program, args, token) =>
                Volatile.Read(ref hold) && program == "git" && args is ["rev-parse", "HEAD"]
                    ? FailAsync() : inner.Run(directory, program, args, token));
            var database = Path.Combine(root, "catalog.db");
            var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "org", "main", root, GitHubId: 101));
            using (var store = new WorkspaceCatalogStore(database))
            {
                store.Load();
                store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
                    [WorkspaceItem.ForRepository(repository.Id)])));
            }
            var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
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
                Volatile.Write(ref hold, true);
                var attachment = StartCurrentEditableAttachment(window);
                await WaitForSignal(waiting.Task);
                KeyInput.Send(window.FindControl<DocumentSurface>("Diff")!, "\\rt");
                const string notice = "Review files are read-only. Press \\rt to edit them again.";
                Assert.AreEqual(notice, window.FindControl<TextBlock>("Status")!.Text);
                release.SetResult();
                await WaitForSignal(attachment);
                Assert.IsNull(block.File);
                Assert.AreEqual(notice, window.FindControl<TextBlock>("Status")!.Text);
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
    public Task UnreadableWorkingTreeFileKeepsNewerReviewStatusAndBuffer(bool attachment) =>
        s_session.Dispatch(async Task<bool> () =>
        {
            var temporary = Directory.CreateTempSubdirectory("working-tree-status-authority-");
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
                var document = CurrentReviewDocument(window);
                var page = ReviewBrowserItem.ForFile("local.txt");
                DiffBlock? attached = null;
                if (attachment)
                {
                    await Click(MovingPullRequest.IterationButtons(window).Last(),
                        () => MovingPullRequest.Files(window).Contains("local.txt"));
                    var files = window.FindControl<ListBox>("ReviewFiles")!;
                    files.SelectedItem = files.Items.Cast<ReviewBrowserItem>().Single(item => item.Path == "local.txt");
                    files.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                    await IdleAsync(window);
                    attached = FocusSingleEditableDiffBlock(window, "local.txt", buffer);
                }
                else
                    document.GetType().GetProperty("ActivePage")!.SetValue(document, page);
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                    stream.SetLength(WorkspaceFiles.MaximumFileBytes + 1);
                window.BeforeCheckoutFileCheck = async () =>
                {
                    waiting.TrySetResult();
                    await release.Task;
                };
                var load = attachment ? StartCurrentEditableAttachment(window)
                    : (Task<bool>)typeof(ReviewWindow).GetMethod("ShowWorkingTreeFileAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(window, [document, page, root])!;
                await WaitForSignal(waiting.Task);
                KeyInput.Send(window.FindControl<DocumentSurface>("Diff")!, "\\rt");
                const string notice = "Review files are read-only. Press \\rt to edit them again.";
                Assert.AreEqual(notice, window.FindControl<TextBlock>("Status")!.Text);
                release.SetResult();
                await WaitForSignal(load);
                if (attachment)
                    Assert.IsNull(attached!.File);
                else
                {
                    Assert.IsTrue(await (Task<bool>)load);
                    Assert.AreSame(buffer, window.FindControl<DocumentSurface>("Diff")!.Blocks.Single());
                }
                Assert.AreEqual("two", buffer.GetRow(0));
                Assert.AreEqual(notice, window.FindControl<TextBlock>("Status")!.Text);
                StringAssert.Contains(string.Join('\n', output.Lines), "Couldn't verify local.txt on disk:");
                StringAssert.Contains(string.Join('\n', output.Lines), "This file is too large to show.");
                return true;
            }
            finally
            {
                release.TrySetResult();
                await CloseAsync(window);
                temporary.Delete(recursive: true);
            }
        }, TestContext.CancellationToken);

    private static Task StartCurrentEditableAttachment(ReviewWindow window)
    {
        var document = CurrentReviewDocument(window);
        var page = document.GetType().GetProperty("ActivePage")!.GetValue(document)!;
        return (Task)typeof(ReviewWindow).GetMethod("AttachEditableFileAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, [document, page])!;
    }

    private static object CurrentReviewDocument(ReviewWindow window) =>
        typeof(ReviewWindow).GetField("_shownReview", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(window)!;

    private static DiffBlock FocusSingleEditableDiffBlock(ReviewWindow window, string path, CodeBlock buffer)
    {
        var document = CurrentReviewDocument(window);
        var currentPage = (ReviewBrowserItem)document.GetType().GetProperty("ActivePage")!.GetValue(document)!;
        var block = currentPage.Blocks.First(candidate => candidate.IsWholeFile && candidate.Title == path);
        block.AttachFile(buffer);
        var page = ReviewBrowserItem.ForChange(block, path);
        document.GetType().GetProperty("ActivePage")!.SetValue(document, page);
        window.FindControl<DocumentSurface>("Diff")!.SetBlocks([block]);
        return block;
    }

}
