using System.Text.Json;
using AgentReview.Core;
using AgentReview.Desktop.Editor;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private const string TargetHead = "3333333333333333333333333333333333333333";

    /// <summary>A failure whose message, diagnostics and cause all carry a token, as gh's output can.</summary>
    private static Exception LeakyFailure(string kind)
    {
        var leak = $"token {TargetSecret} https://x:{TargetSecret}@github.com/";
        var inner = new IOException($"inner {leak}");
        return kind switch
        {
            "auth" => new GitHubAuthException("github.com", $"HTTP 401 {leak}", inner),
            "missing" => new CommandException($"gh: Not Found (HTTP 404) {leak}", inner, 1, $"stderr {leak}"),
            "moved" => new GitHubTargetMismatchException($"moved {leak}"),
            "rate limit" => new CommandException($"API rate limit exceeded {leak}", inner, 1, $"stderr {leak}"),
            "unexpected" => new JsonException($"bad json {leak}", inner),
            "io" => new IOException($"pipe broke {leak}", inner),
            _ => new CommandException($"dial tcp: no such host {leak}", inner, 1, $"stderr {leak}"),
        };
    }

    /// <summary>Everything the window shows or names: text, tooltips, automation names and both status lines.</summary>
    private static IEnumerable<string?> EverythingShown(ReviewWindow window, bool visibleOnly = false) =>
        window.GetVisualDescendants().OfType<Control>().Where(control => !visibleOnly || control.IsEffectivelyVisible)
            .SelectMany(control => new[]
            {
                (control as TextBlock)?.Text, ToolTip.GetTip(control) as string, AutomationProperties.GetName(control),
            })
            .Append(window.FindControl<TextBlock>("Status")?.Text).Append(DiscoveryStatusOf(window));

    private static void AssertNoSecretShown(ReviewWindow window, params string?[] more)
    {
        var leaked = EverythingShown(window).Concat(more).FirstOrDefault(text => text?.Contains(TargetSecret, StringComparison.Ordinal) == true);
        Assert.IsNull(leaked, "gh's own output isn't shown.");
    }

    private static Task<Button> LinkedIssueButton(Control overview) =>
        Find<Button>(overview, button => button.Content is TextBlock { Text: "else/renamed #7" });

    /// <summary>A workspace holding another repository's issue, so whether it's restored shows in its tabs.</summary>
    private static (WorkspaceCatalog Catalog, WorkspaceRecord Main) MainWithItems()
    {
        var (catalog, third) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "third", GitHubId: 903));
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(third.Id), WorkspaceItem.ForIssue(third.Id, 10)]);
        return (catalog.AddWorkspace(main), main);
    }

    /// <summary>Shows Main and gives it a layout of its own, saved, then returns its tabs and that layout.</summary>
    private async Task<(string Tabs, string Layout)> ArrangeMainAsync(ReviewWindow window, WorkspaceRecord main)
    {
        SelectWorkspace(window, main.Id);
        await IdleAsync(window);
        var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
        dock.Commit(dock.Layout.Equalize());
        Time.Advance(TimeSpan.FromSeconds(1));
        await IdleAsync(window);
        var tabs = TabsOf(window);
        StringAssert.Contains(tabs, "#10", "Main shows its issue.");
        return (tabs, dock.Layout.ToJson());
    }

    private static string TabsOf(ReviewWindow window) =>
        string.Join("; ", window.FindControl<ListBox>("ItemTabs")!.Items.Select(item => item switch
        {
            Issue issue => $"{issue.Repository}#{issue.Number}",
            PullRequest request => $"{request.Repository}#{request.Number}",
            _ => item?.ToString(),
        }));

    private static void AssertMainRestored(ReviewWindow window, WorkspaceRecord main, string tabs, string layout, string when)
    {
        var active = typeof(ReviewWindow).GetField("_activeWorkspaceId",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window);
        Assert.AreEqual(main.Id, active, $"Main is the active workspace {when}.");
        Assert.AreEqual(tabs, TabsOf(window), $"Main's documents are restored {when}.");
        Assert.AreEqual(layout, window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!.Layout.ToJson(),
            $"Main's layout is restored {when}.");
    }

    /// <summary>
    /// The catalog's and layouts' bytes, and the listing cache's rows apart from when each was fetched: restoring a
    /// workspace lists it again as choosing it does, which rewrites the same rows.
    /// </summary>
    private static string StoreContents(string database)
    {
        var bytes = StoreBytes(database).Split(',');
        var cache = Path.ChangeExtension(database, ".cache.db");
        var rows = new List<string>();
        if (File.Exists(cache))
        {
            Assert.AreEqual(SQLitePCL.raw.SQLITE_OK, SQLitePCL.raw.sqlite3_open_v2(cache, out var db, SQLitePCL.raw.SQLITE_OPEN_READONLY, null));
            using (db)
                foreach (var table in new[] { "sources", "items", "details" })
                {
                    Assert.AreEqual(SQLitePCL.raw.SQLITE_OK, SQLitePCL.raw.sqlite3_prepare_v2(db, $"SELECT * FROM {table} ORDER BY 1, 2, 3", out var statement));
                    using (statement)
                        while (SQLitePCL.raw.sqlite3_step(statement) == SQLitePCL.raw.SQLITE_ROW)
                            rows.Add(table + ":" + string.Join("|", Enumerable.Range(0, SQLitePCL.raw.sqlite3_column_count(statement))
                                .Where(column => SQLitePCL.raw.sqlite3_column_name(statement, column).utf8_to_string() != "fetched_at")
                                .Select(column => SQLitePCL.raw.sqlite3_column_text(statement, column).utf8_to_string())));
                }
        }
        return string.Join(",", bytes.Take(4)) + "\n" + string.Join("\n", rows);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [TestMethod]
    [DataRow("auth", "Sign in to github.com again to load else/renamed#9.")]
    [DataRow("missing", "else/renamed#9 doesn't exist, or you don't have access to it.")]
    [DataRow("moved", "else/renamed#9 has moved or isn't the item this page listed.")]
    [DataRow("rate limit", "Couldn't load else/renamed#9: GitHub's rate limit was reached. Try again later.")]
    [DataRow("unexpected", "GitHub gave an unexpected answer for else/renamed#9.")]
    [DataRow("other", "Couldn't load else/renamed#9 from github.com.")]
    [DataRow("io", "Couldn't load else/renamed#9 from github.com.")]
    public Task TargetItemFailuresAreWordedFromAFixedSet(string kind, string expected) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub { ItemFailure = LeakyFailure(kind) };
        var (window, _) = TargetWindow(github, WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            var result = await window.OpenGitHubTargetAsync(Target());
            await IdleAsync(window);

            Assert.AreEqual(TargetOpenOutcome.Failed, result.Outcome, result.Message);
            Assert.AreEqual(expected, result.Message);
            Assert.AreEqual(expected, DiscoveryStatusOf(window));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("pull request details", "auth", "Sign in to github.com again to load else/renamed#42.")]
    [DataRow("pull request details", "other", "Couldn't load else/renamed#42 from github.com.")]
    [DataRow("diff", "auth", "Sign in to github.com again to load else/renamed#42.")]
    [DataRow("diff", "other", "Couldn't load else/renamed#42 from github.com.")]
    [DataRow("all files", "auth", "Sign in to github.com again to load the files of else/renamed.")]
    [DataRow("all files", "other", "Couldn't load the files of else/renamed from github.com.")]
    [DataRow("unchanged file", "auth", "Sign in to github.com again to load a file of else/renamed.")]
    [DataRow("unchanged file", "other", "Couldn't load a file of else/renamed from github.com.")]
    [DataRow("linked item", "auth", "Sign in to github.com again to load else/renamed#7.")]
    [DataRow("linked item", "other", "Couldn't load else/renamed#7 from github.com.")]
    [DataRow("linked lookup", "auth", "Sign in to github.com again to open else/renamed#7.")]
    [DataRow("linked lookup", "other", "Couldn't open else/renamed#7 from github.com.")]
    [DataRow("review state", "auth", "Sign in to github.com again to load else/renamed#42.")]
    [DataRow("review state", "other", "Couldn't load else/renamed#42 from github.com.")]
    [DataRow("handoff", "auth", " Couldn't load linked issues from github.com.")]
    [DataRow("handoff", "other", " Couldn't load linked issues from github.com.")]
    public Task EveryTargetLoadIsWordedFromAFixedSet(string path, string kind, string expected) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var failure = LeakyFailure(kind);
        Task<string> Fail() => Task.FromException<string>(failure);
        var (catalog, main) = MainWithItems();
        var (window, database) = TargetWindow(github, catalog);
        var diff = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            var (mainTabs, mainLayout) = await ArrangeMainAsync(window, main);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            var beforeOpen = StoreContents(database);
            var status = window.FindControl<TextBlock>("Status")!;

            if (path is "pull request details" or "diff")
            {
                if (path == "diff")
                    github.Moving.HoldNextPullRequestDiff(diff.Waiting, diff.Release, failure);
                else
                    github.ItemFailure = failure;
                var opening = window.OpenGitHubTargetAsync(Target(42));
                if (path == "diff")
                {
                    await WaitForSignal(diff.Waiting.Task);
                    Assert.AreEqual("#42 Item 42", window.FindControl<TextBlock>("DiffTitle")!.Text, "The details loaded first.");
                    diff.Release.SetResult();
                }
                var result = await WaitForSignal(opening);
                await IdleAsync(window);

                // A pull request whose diff can't load wasn't opened, so its page and that page's list are what's shown.
                Assert.AreEqual(TargetOpenOutcome.Failed, result.Outcome, result.Message);
                Assert.AreEqual(expected, result.Message);
                Assert.AreEqual(expected, DiscoveryStatusOf(window));
                Assert.IsFalse(TargetViewShown(window));
                Assert.AreEqual("Notifications", ShownDestination(window));
                Assert.IsFalse(EverythingShown(window, visibleOnly: true).Any(text => text?.Contains("Item 42", StringComparison.Ordinal) == true),
                    "Nothing of the pull request is left showing.");
                AssertNoSecretShown(window);
                Assert.AreEqual(beforeOpen, StoreContents(database), "The failed open wrote nothing.");
                StringAssert.DoesNotMatch(beforeOpen, new System.Text.RegularExpressions.Regex("else/renamed|github.com/901"), "Nothing of the target was cached.");
                AssertMainRestored(window, main, mainTabs, mainLayout, "behind the page");
                SelectWorkspace(window, main.Id);
                await IdleAsync(window);
                Assert.AreEqual("Main", ShownWorkspace(window));
                AssertMainRestored(window, main, mainTabs, mainLayout, "once chosen again");
                Assert.AreEqual(beforeOpen, StoreContents(database));
                return true;
            }

            if (path == "all files")
                github.Overrides[$"repos/else/renamed/git/trees/{TargetHead}?recursive=1"] = Fail;
            else if (path == "unchanged file")
            {
                github.Overrides[$"repos/else/renamed/git/trees/{TargetHead}?recursive=1"] = () => Task.FromResult(
                    """{"tree":[{"path":"app.txt","type":"blob"},{"path":"readme.md","type":"blob"}],"truncated":false}""");
                github.Overrides[$"repos/else/renamed/contents/readme.md?ref={TargetHead}"] = Fail;
            }
            else if (path == "handoff")
                github.Overrides["--json closingIssuesReferences"] = Fail;
            var number = path is "linked item" or "linked lookup" or "handoff" or "review state" or "all files" or "unchanged file" ? 42 : 9;
            var opened = await window.OpenGitHubTargetAsync(Target(number));
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Opened, opened.Outcome, opened.Message);
            var before = StoreBytes(database);
            // The file list replaces its failure with the list's own summary at once, so every status is kept.
            var statuses = new List<string?>();
            status.PropertyChanged += (_, change) =>
            {
                if (change.Property == TextBlock.TextProperty)
                    statuses.Add(status.Text);
            };

            string? shown;
            switch (path)
            {
                case "all files":
                case "unchanged file":
                    var files = window.FindControl<ListBox>("ReviewFiles")!;
                    var allFiles = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AllFilesToggle")!;
                    if (path == "all files")
                    {
                        await Click(allFiles, () => statuses.Contains(expected));
                        await IdleAsync(window);
                        Assert.AreEqual(expected, status.Text, "The failure isn't replaced by the diff's own summary.");
                    }
                    else
                    {
                        await Click(allFiles, () => files.Items.Cast<ReviewBrowserItem>().Any(item => item.Path == "readme.md"));
                        files.SelectedItem = files.Items.Cast<ReviewBrowserItem>().Single(item => item.Path == "readme.md");
                        files.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                        await WaitFor(() => statuses.Contains(expected), window);
                    }
                    shown = expected;
                    break;
                case "linked item":
                case "linked lookup":
                    if (path == "linked item")
                        github.ItemFailure = failure;
                    else
                        github.Overrides["repos/else/renamed"] = Fail;
                    var overview = window.FindControl<ReviewOverviewView>("ReviewOverview")!;
                    Click(await LinkedIssueButton(overview));
                    await WaitFor(() => statuses.Contains(expected), window);
                    shown = expected;
                    break;
                case "review state":
                    var timeline = window.FindControl<ReviewOverviewView>("ReviewOverview")!.FindControl<StackPanel>("TimelineItems")!;
                    (await Find<DraftEditor>(timeline, box => box.Placeholder == "Leave a comment (Markdown)" && !box.IsReadOnly)).Text = "Looks good";
                    github.ItemFailure = failure;
                    Click(await FindButton(timeline, "Comment"));
                    var document = CurrentReviewDocument(window);
                    var error = document.GetType().GetProperty("ConversationError")!;
                    await WaitFor(() => error.GetValue(document) is not null, window);
                    shown = (string?)error.GetValue(document);
                    break;
                default:
                    var handoff = await window.CreateWorkspaceFromDiscoveryAsync(Target(42), TestContext.CancellationToken);
                    await IdleAsync(window);
                    Assert.AreEqual(DiscoveryHandoffOutcome.Created, handoff.Outcome, handoff.Message);
                    StringAssert.EndsWith(handoff.Message, expected);
                    AssertNoSecretShown(window, handoff.Message);
                    return true;
            }

            Assert.AreEqual(expected, shown);
            Assert.IsFalse(shown!.Contains("#42", StringComparison.Ordinal) && path.StartsWith("linked", StringComparison.Ordinal),
                "A linked item's failure names that item, not the one the page opened.");
            Assert.IsTrue(TargetViewShown(window), "A failure after the target opened keeps its view.");
            Assert.AreEqual(before, StoreBytes(database));
            AssertNoSecretShown(window, [.. statuses]);
            return true;
        }
        finally
        {
            diff.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("target, then returned")]
    [DataRow("page, then target opened")]
    public Task HandoffFailureIsWordedForWhereItStarted(string order) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var lookup = (Waiting: Signal(), Release: Signal());
        github.Overrides["--json closingIssuesReferences"] = async () =>
        {
            lookup.Waiting.TrySetResult();
            await lookup.Release.Task;
            throw LeakyFailure("other");
        };
        var (window, _) = TargetWindow(github, WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            var fromTarget = order.StartsWith("target", StringComparison.Ordinal);
            if (fromTarget)
            {
                Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(42))).Outcome);
                await IdleAsync(window);
            }
            var creating = window.CreateWorkspaceFromDiscoveryAsync(Target(42), TestContext.CancellationToken);
            await WaitForSignal(lookup.Waiting.Task);

            // Where the handoff is when its lookup fails is not where it started.
            if (fromTarget)
            {
                KeyInput.Send(window.FindControl<ListBox>("ItemTabs")!, "<M-Left>");
                await WaitFor(() => !TargetViewShown(window), window);
            }
            else
                Assert.AreEqual(TargetOpenOutcome.Opened, (await WaitForSignal(window.OpenGitHubTargetAsync(Target(9)))).Outcome);
            lookup.Release.SetResult();
            var created = await WaitForSignal(creating);
            await IdleAsync(window);

            Assert.AreEqual(DiscoveryHandoffOutcome.Created, created.Outcome, created.Message);
            if (fromTarget)
            {
                StringAssert.EndsWith(created.Message, " Couldn't load linked issues from github.com.");
                AssertNoSecretShown(window, created.Message);
            }
            else
            {
                // A page's own handoff keeps its existing wording, which a target opened meanwhile doesn't change.
                StringAssert.Contains(created.Message, " Couldn't add linked issues: dial tcp: no such host");
                Assert.IsTrue(TargetViewShown(window));
                // The create's own report keeps gh's text in the hidden settings page, as an ordinary handoff does.
                Assert.IsFalse(EverythingShown(window, visibleOnly: true).Any(text => text?.Contains(TargetSecret, StringComparison.Ordinal) == true),
                    "The target opened meanwhile shows none of it.");
            }
            return true;
        }
        finally
        {
            lookup.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task TargetSubjectsNameOnlyPlainRepositoriesOnTheViewsHost() => s_session.Dispatch(() =>
    {
        Assert.AreEqual("else/renamed#7", ReviewWindow.TargetSubjectLabel("github.com", "github.com/else/renamed", 7, null));
        Assert.AreEqual("the files of else/renamed", ReviewWindow.TargetSubjectLabel("github.com", "github.com/else/renamed", null, "the files of"));
        Assert.AreEqual("a linked item", ReviewWindow.TargetSubjectLabel("github.com", "other.example.com/else/renamed", 7, null),
            "A repository on another host isn't named.");
        Assert.AreEqual("a linked item", ReviewWindow.TargetSubjectLabel("github.com", $"github.com/else/{TargetSecret}?x=1", 7, null),
            "A name GitHub wouldn't give isn't shown.");
        Assert.AreEqual("a linked item", ReviewWindow.TargetSubjectLabel("github.com", "github.com/el se/renamed", 7, null));
        return Task.FromResult(true);
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("before the newer open")]
    [DataRow("after the newer open")]
    public Task LinkedItemFailureAfterReturningShowsNowhere(string order) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var (window, database) = TargetWindow(github, WorkspaceCatalog.Empty);
        var linked = (Waiting: Signal(), Release: Signal(), Failure: (Exception?)LeakyFailure("other"));
        try
        {
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(42))).Outcome);
            await IdleAsync(window);
            var before = StoreBytes(database);
            github.ItemLoads.Enqueue(linked);
            Click(await LinkedIssueButton(window.FindControl<ReviewOverviewView>("ReviewOverview")!));
            await WaitForSignal(linked.Waiting.Task);

            KeyInput.Send(window.FindControl<ListBox>("ReviewFiles")!, "<M-Left>");
            await WaitFor(() => !TargetViewShown(window), window);
            if (order == "before the newer open")
            {
                linked.Release.SetResult();
                await IdleAsync(window);
            }
            var newer = await window.OpenGitHubTargetAsync(Target(9));
            linked.Release.TrySetResult();
            await IdleAsync(window);

            Assert.AreEqual(TargetOpenOutcome.Opened, newer.Outcome, newer.Message);
            Assert.AreEqual("#9 Item 9", window.FindControl<TextBlock>("IssueTitle")!.Text);
            var dropped = EverythingShown(window, visibleOnly: true).FirstOrDefault(text => text?.Contains("#7", StringComparison.Ordinal) == true);
            Assert.IsNull(dropped, "The returned-from view's linked item failure is dropped.");
            Assert.AreEqual(before, StoreBytes(database));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            linked.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(9, "issue pane")]
    [DataRow(42, "diff")]
    [DataRow(42, "file list")]
    [DataRow(42, "rail enter")]
    [DataRow(9, "rail space")]
    public Task KeyboardReturnsToTheOwningDestination(int number, string from) => s_session.Dispatch(async Task<bool> () =>
    {
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", []);
        var (window, database) = TargetWindow(new TargetGitHub(), new WorkspaceCatalog([], [main]));
        try
        {
            await IdleAsync(window);
            SelectWorkspace(window, main.Id);
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            var before = StoreBytes(database);
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(number))).Outcome);
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("DiscoveryRail")!;
            ListBoxItem Row() => (ListBoxItem)rail.ContainerFromItem(rail.SelectedItem!)!;
            Assert.AreEqual("Back to Notifications", AutomationProperties.GetName(Row()), "Screen readers hear what choosing the row does.");

            if (from.StartsWith("rail", StringComparison.Ordinal))
            {
                Row().Focus();
                KeyInput.Send(Row(), from == "rail enter" ? "<CR>" : "<Space>");
            }
            else
                KeyInput.Send(from switch
                {
                    "issue pane" => window.FindControl<StackPanel>("IssueContent")!,
                    "diff" => window.FindControl<DocumentSurface>("Diff")!,
                    _ => window.FindControl<ListBox>("ReviewFiles")!,
                }, "<M-Left>");
            await IdleAsync(window);

            Assert.IsFalse(TargetViewShown(window));
            Assert.AreEqual("Notifications", ShownDestination(window));
            Assert.AreSame(Row(), window.FocusManager!.GetFocusedElement(), "Focus lands on the destination's row.");
            Assert.AreEqual("Notifications", AutomationProperties.GetName(Row()));
            Assert.AreEqual(before, StoreBytes(database));
            SelectWorkspace(window, main.Id);
            await IdleAsync(window);
            Assert.AreEqual("Main", ShownWorkspace(window), "The workspace behind the page is unchanged.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("<M-Left>")]
    [DataRow("<CR>")]
    [DataRow("<Space>")]
    public Task TypingInATargetNeverLeavesIt(string keys) => s_session.Dispatch(async Task<bool> () =>
    {
        var (window, _) = TargetWindow(new TargetGitHub(), WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(42))).Outcome);
            await IdleAsync(window);
            var timeline = window.FindControl<ReviewOverviewView>("ReviewOverview")!.FindControl<StackPanel>("TimelineItems")!;
            var editor = await Find<DraftEditor>(timeline, box => box.Placeholder == "Leave a comment (Markdown)" && !box.IsReadOnly);
            editor.Focus();
            if (editor.Vim.Mode != AgentReview.Core.Editing.VimMode.Insert)
                KeyInput.Send(editor, "i");
            Assert.AreEqual(AgentReview.Core.Editing.VimMode.Insert, editor.Vim.Mode);

            KeyInput.Send(editor, keys);
            await IdleAsync(window);

            Assert.IsTrue(TargetViewShown(window), "Keys typed into a comment stay in it.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(9, "succeeds")]
    [DataRow(42, "succeeds")]
    [DataRow(9, "fails")]
    [DataRow(42, "fails")]
    public Task LoadFinishingAfterAKeyboardReturnShowsNowhere(int number, string outcome) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var load = (Waiting: Signal(), Release: Signal(), Failure: outcome == "fails" ? LeakyFailure("other") : null);
        github.ItemLoads.Enqueue(load);
        var (window, database) = TargetWindow(github, WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            var before = StoreBytes(database);
            var opening = window.OpenGitHubTargetAsync(Target(number));
            await WaitForSignal(load.Waiting.Task);
            Assert.IsTrue(TargetViewShown(window));

            KeyInput.Send(window.FindControl<ListBox>("ItemTabs")!, "<M-Left>");
            load.Release.SetResult();
            var result = await WaitForSignal(opening);
            await IdleAsync(window);

            Assert.AreEqual(TargetOpenOutcome.Superseded, result.Outcome, result.Message);
            Assert.IsFalse(TargetViewShown(window));
            Assert.AreEqual("Notifications", ShownDestination(window));
            Assert.IsNull(DiscoveryStatusOf(window));
            Assert.AreEqual(0, window.FindControl<ListBox>("ItemTabs")!.ItemCount);
            Assert.AreEqual(before, StoreBytes(database));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            load.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("create", "create")]
    [DataRow("create", "open")]
    [DataRow("open", "create")]
    [DataRow("open", "open")]
    public Task NewerOfACreateAndAnOpenOwnsTheWindow(string startsFirst, string finishesFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var gates = new[] { "open", "create" }.ToDictionary(kind => kind, _ => (Waiting: Signal(), Release: Signal()));
        async Task<string> Held(string kind, string answer)
        {
            gates[kind].Waiting.TrySetResult();
            await gates[kind].Release.Task;
            return answer;
        }
        github.Overrides["repositories/901"] = () => Held("open", """{"id":901,"full_name":"else/renamed"}""");
        github.Overrides["repositories/903"] = () => Held("create", """{"id":903,"full_name":"else/third"}""");
        var (window, database) = TargetWindow(github, WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            Task<TargetOpenResult> opening = null!;
            Task<DiscoveryHandoffResult> creating = null!;
            foreach (var kind in startsFirst == "create" ? ["create", "open"] : (string[])["open", "create"])
            {
                if (kind == "open")
                    opening = window.OpenGitHubTargetAsync(Target());
                else
                    creating = window.CreateWorkspaceFromDiscoveryAsync(Target(10, 903, hint: "else/third"), TestContext.CancellationToken);
                await WaitForSignal(gates[kind].Waiting.Task);
            }

            gates[finishesFirst].Release.SetResult();
            if (finishesFirst == "open")
                await WaitForSignal(opening);
            else
                await WaitForSignal(creating);
            await IdleAsync(window);
            var afterFirst = StoreBytes(database);
            gates[finishesFirst == "open" ? "create" : "open"].Release.SetResult();
            var opened = await WaitForSignal(opening);
            var created = await WaitForSignal(creating);
            await IdleAsync(window);

            Assert.AreEqual(DiscoveryHandoffOutcome.Created, created.Outcome, created.Message);
            var workspaces = window.CatalogForTesting.Workspaces;
            Assert.AreEqual(1, workspaces.Length, "The created workspace is saved once, whichever choice is newer.");
            if (startsFirst == "create")
            {
                // The open is the newer choice, so the workspace is only listed.
                Assert.AreEqual(TargetOpenOutcome.Opened, opened.Outcome, opened.Message);
                Assert.IsTrue(TargetViewShown(window));
                Assert.AreEqual("#9 Item 9", window.FindControl<TextBlock>("IssueTitle")!.Text);
                Assert.IsNull(window.FindControl<ListBox>("WorkspaceRail")!.SelectedItem);
            }
            else
            {
                Assert.AreEqual(TargetOpenOutcome.Superseded, opened.Outcome, opened.Message);
                Assert.IsFalse(window.FindControl<ListBox>("ItemTabs")!.Items.OfType<Issue>().Any(issue => issue.Number == 9));
                Assert.AreEqual(workspaces[0].Name, ShownWorkspace(window));
                Assert.IsNull(DiscoveryStatusOf(window));
                if (finishesFirst == "create")
                    Assert.AreEqual(afterFirst, StoreBytes(database), "The open that lost writes nothing.");
            }

            // Opening again doesn't add to what the create saved.
            if (startsFirst == "open")
            {
                SelectDestination(window, "Notifications");
                await IdleAsync(window);
                github.Overrides.Clear();
                Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target())).Outcome);
                await IdleAsync(window);
                Assert.AreEqual(1, window.CatalogForTesting.Workspaces.Length);
            }
            return true;
        }
        finally
        {
            foreach (var gate in gates.Values)
                gate.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("diff fails first")]
    [DataRow("newer open finishes first")]
    public Task DiffFailureAfterReturningLeavesTheNewerOpen(string order) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var (window, database) = TargetWindow(github, WorkspaceCatalog.Empty);
        var diff = (Waiting: Signal(), Release: Signal());
        var newerLoad = (Waiting: Signal(), Release: Signal(), Failure: (Exception?)null);
        try
        {
            await IdleAsync(window);
            var before = StoreBytes(database);
            github.Moving.HoldNextPullRequestDiff(diff.Waiting, diff.Release, LeakyFailure("other"));
            var older = window.OpenGitHubTargetAsync(Target(42));
            await WaitForSignal(diff.Waiting.Task);

            KeyInput.Send(window.FindControl<ListBox>("ItemTabs")!, "<M-Left>");
            await IdleAsync(window);
            github.ItemLoads.Enqueue(newerLoad);
            var newer = window.OpenGitHubTargetAsync(Target(9));
            await WaitForSignal(newerLoad.Waiting.Task);
            if (order == "diff fails first")
            {
                diff.Release.SetResult();
                Assert.AreEqual(TargetOpenOutcome.Superseded, (await WaitForSignal(older)).Outcome);
                Assert.IsTrue(TargetViewShown(window), "The newer open's view stays.");
                newerLoad.Release.SetResult();
            }
            else
            {
                newerLoad.Release.SetResult();
                Assert.AreEqual(TargetOpenOutcome.Opened, (await WaitForSignal(newer)).Outcome);
                diff.Release.SetResult();
            }
            var olderResult = await WaitForSignal(older);
            var newerResult = await WaitForSignal(newer);
            await IdleAsync(window);

            Assert.AreEqual(TargetOpenOutcome.Superseded, olderResult.Outcome, olderResult.Message);
            Assert.AreEqual(TargetOpenOutcome.Opened, newerResult.Outcome, newerResult.Message);
            Assert.IsTrue(TargetViewShown(window));
            Assert.AreEqual("#9 Item 9", window.FindControl<TextBlock>("IssueTitle")!.Text);
            Assert.IsNull(DiscoveryStatusOf(window));
            Assert.IsFalse(window.FindControl<TextBlock>("Status")!.Text?.Contains("#42", StringComparison.Ordinal) == true);
            Assert.AreEqual(before, StoreBytes(database));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            diff.Release.TrySetResult();
            newerLoad.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(9, "CLOSED", false, "Closed")]
    [DataRow(42, "MERGED", false, "Merged")]
    [DataRow(42, "CLOSED", false, "Closed")]
    [DataRow(42, "OPEN", true, "Draft")]
    public Task TargetTabShowsTheItemsState(int number, string state, bool draft, string shown) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub { IssueState = state, PullRequestState = state, Draft = draft };
        var (window, _) = TargetWindow(github, WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(number))).Outcome);
            await IdleAsync(window);

            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            var item = tabs.Items.Single()!;
            Assert.AreSame(item, tabs.SelectedItem, "The tab stays selected once its details replace it.");
            var summary = item is PullRequest request ? request.Summary : ((Issue)item).Summary;
            StringAssert.Contains(summary, draft ? " · Draft" : $" · {shown}");
            var row = (ListBoxItem)tabs.ContainerFromItem(item)!;
            Assert.IsTrue(row.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text?.Contains(shown, StringComparison.Ordinal) == true)
                || ToolTip.GetTip(row) is string tip && tip.Contains(shown, StringComparison.Ordinal),
                "The tab shows the state, not the page's listing.");
            if (number == 42)
                Assert.AreEqual(shown, window.FindControl<ReviewOverviewView>("ReviewOverview")!.FindControl<SelectableTextBlock>("StateText")!.Text);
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
    public Task TargetOverviewTellsAFailedLinkLookupFromNoLinks(bool missing) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub { LinkedIssues = missing ? null : "[]" };
        var (window, _) = TargetWindow(github, WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(42))).Outcome);
            await IdleAsync(window);

            var texts = window.FindControl<ReviewOverviewView>("ReviewOverview")!.GetVisualDescendants().OfType<TextBlock>()
                .Select(text => text.Text).ToArray();
            CollectionAssert.Contains(texts, missing ? "Couldn't load linked issues from github.com." : "No linked issues");
            CollectionAssert.DoesNotContain(texts, missing ? "No linked issues" : "Couldn't load linked issues from github.com.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}
