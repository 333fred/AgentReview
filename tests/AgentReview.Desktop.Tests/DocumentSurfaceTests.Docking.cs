using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using AgentReview.Core;
using AgentReview.Core.Layout;
using AgentReview.Desktop.Docking;
using AgentReview.Desktop.Editor;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    [TestMethod]
    public Task DockHostShowsAvailablePanesAndDropsTabsWhereThePointerIs() => s_session.Dispatch(() =>
    {
        var panes = new Dictionary<string, Border>();
        var host = new DockHost();
        foreach (var id in (string[])["a", "b", "c"])
        {
            panes[id] = new Border { Child = new TextBox { Text = id } };
            host.Register(id, id.ToUpperInvariant(), panes[id], closable: id != "a");
        }

        var window = new Window { Width = 800, Height = 600, Content = host };
        window.Show();
        try
        {
            host.SetLayout(new DockLayout(new DockSplit(SplitAxis.Row,
                [new DockGroup("g1", ["a"], "a"), new DockGroup("g2", ["b", "c"], "b")], [1, 1])));
            Pump();
            CollectionAssert.AreEqual(new[] { "g1", "g2" }, host.ShownGroups.Select(group => group.Id).ToArray());
            Assert.IsTrue(host.IsShown("b"));
            Assert.IsFalse(host.IsShown("c"), "Only the group's active tab shows.");

            panes["c"].IsVisible = false;
            CollectionAssert.AreEqual(new[] { "b" }, host.VisiblePanes(host.Layout.Group("g2")!).ToArray(),
                "A pane with nothing to show has no tab.");
            panes["a"].IsVisible = false;
            CollectionAssert.AreEqual(new[] { "g2" }, host.ShownGroups.Select(group => group.Id).ToArray(),
                "A group with no tabs takes no space.");
            panes["a"].IsVisible = panes["c"].IsVisible = true;
            Pump();

            Assert.AreEqual("g2", host.Neighbor("g1", DockSide.Right)?.Id);
            Assert.IsNull(host.Neighbor("g1", DockSide.Left));

            // The middle of a group adds the tab to it; its edges split it; the window's edges dock across it.
            var middle = host.DropTargetAt(new Point(200, 300), "c")!;
            Assert.AreEqual("row(1 [a, c*], 1 [b*])", middle.Apply(host.Layout).Describe());
            var below = host.DropTargetAt(new Point(200, 520), "c")!;
            Assert.AreEqual("row(1 column(1 [a*], 1 [c*]), 1 [b*])", below.Apply(host.Layout).Describe());
            Assert.AreEqual((0.0, 300.0, 300.0), (below.Preview.X, below.Preview.Y, below.Preview.Height), "The preview is the half it lands in.");
            var edge = host.DropTargetAt(new Point(795, 300), "b")!;
            Assert.AreEqual("row(1 [a*], 1 [c*], 0.67 [b*])", edge.Apply(host.Layout).Describe());
            var tabs = host.DropTargetAt(new Point(200, 14), "c")!;
            Assert.AreEqual("row(1 [a, c*], 1 [b*])", tabs.Apply(host.Layout).Describe(), "Tabs along the window's top edge take the drop.");
            var top = host.DropTargetAt(new Point(200, 2), "c")!;
            Assert.AreEqual("column(1 [c*], 3 row(1 [a*], 1 [b*]))", top.Apply(host.Layout).Describe(), "The very edge still docks across it.");

            host.Commit(middle.Apply(host.Layout));
            Pump();
            CollectionAssert.AreEqual(new[] { "g1", "g2" }, host.ShownGroups.Select(group => group.Id).ToArray());
            Assert.IsTrue(host.IsShown("c"));
            Assert.IsTrue(host.FocusPane("c"));
            Assert.AreEqual("c", host.FocusedPane);
            host.Close("c");
            Assert.IsTrue(host.Layout.IsClosed("c"));
            Assert.IsTrue(host.IsShown("a"), "Closing a tab shows the group's next one.");
            Assert.AreEqual("a", host.FocusedPane, "Focus moves to the tab shown in the closed one's place.");
            host.Close("a");
            Assert.IsFalse(host.Layout.IsClosed("a"), "Panes registered as not closable stay open.");
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DockTabNamesFollowUnsavedState() => s_session.Dispatch(() =>
    {
        var host = new DockHost();
        host.Register("a", "notes.txt", new Border());
        host.SetTitle("a", "notes.txt", dirty: true);
        var window = new Window { Width = 400, Height = 300, Content = host };
        window.Show();
        try
        {
            host.SetLayout(new DockLayout(new DockGroup("g", ["a"], "a")));
            Pump();
            string? Name() => AutomationProperties.GetName(host.GetVisualDescendants().OfType<Border>()
                .Single(border => border.Classes.Contains("dockTab") && Equals(border.Tag, "a")));
            Assert.AreEqual("notes.txt [+]", Name(), "A tab built while its file is unsaved says so.");
            host.SetTitle("a", "notes.txt");
            Assert.AreEqual("notes.txt", Name());
            host.SetTitle("a", "notes.txt", dirty: true);
            Assert.AreEqual("notes.txt [+]", Name());
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    /// <summary>A window showing a workspace of one repository, checked out in a new temporary directory.</summary>
    private (ReviewWindow Window, string Checkout, string Database, WorkspaceRecord Workspace) DockWindow(
        Task<string>? pendingPullRequests = null)
    {
        var checkout = Directory.CreateTempSubdirectory("dock-checkout").FullName;
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]);
        seed = seed.AddWorkspace(workspace);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var service = FixtureService((_, program, args, token) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(checkout + "\n"),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/main.git\n"),
            ("gh", ["pr", "list", ..]) => pendingPullRequests?.WaitAsync(token)
                ?? Task.FromResult("""[{"number":1,"title":"Parser cleanup","author":{"login":"a"},"isDraft":false}]"""),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        return (window, checkout, database, workspace);
    }

    [TestMethod]
    public Task EditorsBesideTheDocumentShareBuffersAndCloseAway() => s_session.Dispatch<bool>(async () =>
    {
        var listing = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (window, checkout, _, _) = DockWindow(listing.Task);
        try
        {
            File.WriteAllText(Path.Combine(checkout, "notes.txt"), "one\ntwo\nthree\n");
            var dock = window.FindControl<DockHost>("Dock")!;
            var diff = window.FindControl<DocumentSurface>("Diff")!;
            var status = window.FindControl<TextBlock>("Status")!;
            var remote = window.FindControl<TextBlock>("RemoteBadge")!;
            await WaitFor(() => status.Text == "Loading pull requests and issues...", window);
            await window.OpenCheckoutFileAsync(checkout, "notes.txt");
            Assert.IsTrue(diff.Blocks is [CodeBlock], status.Text);
            var buffer = (CodeBlock)diff.Blocks[0];
            listing.SetResult("[]");
            await IdleAsync(window);
            Assert.IsTrue(remote.Text == "ORIGIN");
            Assert.AreEqual(Path.Combine(checkout, "notes.txt"), status.Text);

            // :vsplit opens the file again to the right, sharing its buffer, with its own caret.
            KeyInput.Send(diff, "j:vs<CR>");
            await IdleAsync(window);
            Assert.StartsWith("editor-", dock.FocusedPane ?? "");
            var pane = dock.FocusedPane!;
            var side = window.EditorSurface(pane)!;
            Assert.AreSame(buffer, side.Blocks.Single());
            Assert.AreEqual(dock.Layout.GroupOf(ReviewWindow.Panes.Document)!.Id, dock.Neighbor(dock.Layout.GroupOf(pane)!.Id, DockSide.Left)?.Id,
                "The new editor is to the right of the document.");
            Assert.AreEqual("notes.txt", dock.TitleOf(pane));

            // Typing in one editor shows in the other, and both mark the file unsaved.
            KeyInput.Send(side, "ggI");
            KeyInput.Type(side, "zero ");
            KeyInput.Send(side, "<Esc>");
            Assert.AreEqual("zero one", buffer.GetRow(0));
            Assert.AreEqual("notes.txt [+]", dock.TitleOf(pane));
            Assert.IsTrue(window.FindControl<TextBlock>("DiffTitleDirtyMark")!.IsVisible);
            KeyInput.Send(diff, "x");
            Assert.AreEqual("zero one", buffer.GetRow(0), "The document's caret stayed on the second line.");
            Assert.AreEqual("wo", buffer.GetRow(1));

            // Leaving an editor mid-insert ends its undo step, so the other's edits undo on their own.
            Assert.IsTrue(dock.FocusPane(pane));
            KeyInput.Send(side, "A");
            KeyInput.Type(side, "!");
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            Assert.IsFalse(side.IsInsertMode);
            KeyInput.Send(diff, "x");
            Assert.AreEqual("o", buffer.GetRow(1));
            KeyInput.Send(diff, "u");
            Assert.AreEqual("wo", buffer.GetRow(1));
            Assert.AreEqual("zero one!", buffer.GetRow(0));
            // Closing it takes it out of the layout; the buffer and its edits stay.
            KeyInput.Send(side, ":q<CR>");
            await IdleAsync(window);
            Assert.IsTrue(dock.FocusedPane == ReviewWindow.Panes.Document);
            Assert.IsFalse(dock.Panes.Contains(pane));
            Assert.IsNull(dock.Layout.GroupOf(pane));
            Assert.IsTrue(buffer.IsDirty);
        }
        finally
        {
            await CloseAsync(window);
            try { Directory.Delete(checkout, recursive: true); }
            catch (IOException) { }
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task WindowKeysRearrangePanesAndEachWorkspaceKeepsItsLayout() => s_session.Dispatch<bool>(async () =>
    {
        var (window, checkout, database, workspace) = DockWindow();
        try
        {
            var dock = window.FindControl<DockHost>("Dock")!;
            var items = window.FindControl<ListBox>("ItemTabs")!;
            var diff = window.FindControl<Control>("Diff")!;
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<Grid>("WorkspacePage")!.IsVisible);
            Assert.IsTrue(dock.IsShown(ReviewWindow.Panes.Items) && dock.IsShown(ReviewWindow.Panes.Document));
            Assert.IsFalse(dock.IsAvailable(ReviewWindow.Panes.Files), "The file list waits for a pull request.");
            Assert.IsTrue(dock.Layout.IsClosed(ReviewWindow.Panes.Output));

            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Items), "An empty item list leaves focus to the pane's buttons.");
            Assert.AreEqual(ReviewWindow.Panes.Items, dock.FocusedPane);
            var focused = (Control)window.FocusManager!.GetFocusedElement()!;
            KeyInput.Send(focused, "<C-w>L");
            Pump();
            Pump();
            var root = (DockSplit)dock.Layout.Root;
            Assert.AreEqual(SplitAxis.Row, root.Axis);
            var right = (DockGroup)root.Children[^1];
            CollectionAssert.AreEqual(new[] { ReviewWindow.Panes.Items }, right.Panes.ToArray(), "Ctrl+W L moves the pane to the right edge.");
            await IdleAsync(window);
            Assert.IsTrue(dock.FocusedPane == ReviewWindow.Panes.Items);

            KeyInput.Send((Control)window.FocusManager!.GetFocusedElement()!, "<C-w>h");
            await IdleAsync(window);
            Assert.IsTrue(dock.FocusedPane == ReviewWindow.Panes.Document);
            KeyInput.Send(diff, ",o");
            await IdleAsync(window);
            Assert.IsTrue(dock.IsShown(ReviewWindow.Panes.Output) && dock.FocusedPane == ReviewWindow.Panes.Output);
            KeyInput.Send(window.FindControl<Control>("OutputView")!, "<C-w>c");
            Assert.IsTrue(dock.Layout.IsClosed(ReviewWindow.Panes.Output));
            await IdleAsync(window);
            Assert.IsTrue(dock.FocusedPane == ReviewWindow.Panes.Document);

            KeyInput.Send(diff, "<C-b>");
            Assert.IsTrue(dock.Layout.IsClosed(ReviewWindow.Panes.Items));
            Assert.IsFalse(window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SidebarToggle")!.IsChecked);
            KeyInput.Send(diff, "<C-b>");
            Assert.IsFalse(dock.Layout.IsClosed(ReviewWindow.Panes.Items));

            // Layouts save shortly after they change, for this workspace and for workspaces that have none yet.
            var expected = dock.Layout.Describe();
            using var layouts = new WorkspaceLayoutStore(Path.ChangeExtension(database, ".layouts.db"));
            await AdvanceAsync(window, TimeSpan.FromMilliseconds(400));
            Assert.IsTrue(layouts.Load(workspace.Id)?.Describe() == expected);
            Assert.AreEqual(expected, layouts.Load(Guid.NewGuid())?.Describe());
        }
        finally
        {
            await CloseAsync(window);
            try { Directory.Delete(checkout, recursive: true); }
            catch (IOException) { }
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ClosingWindowWithOpenSelectionPromptCompletesShutdown() => s_session.Dispatch<bool>(async () =>
    {
        var (window, checkout, _, _) = DockWindow();
        try
        {
            var dock = window.FindControl<DockHost>("Dock")!;
            var diff = window.FindControl<Control>("Diff")!;
            var prompt = window.FindControl<Palette.SelectPrompt>("Prompt")!;
            await IdleAsync(window);
            Assert.IsTrue(dock.Layout.IsClosed(ReviewWindow.Panes.Output));

            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            KeyInput.Send(diff, ",wo");
            Assert.IsTrue(prompt.IsOpen, "Reopen pane should open the selection prompt.");

            await CloseAsync(window);
            Assert.IsFalse(prompt.IsOpen);
            Assert.IsNull(await prompt.SelectAsync("After shutdown", ["One"], null));
            Assert.IsFalse(prompt.IsOpen);
        }
        finally
        {
            if (window.IsVisible)
                await CloseAsync(window);
            try { Directory.Delete(checkout, recursive: true); }
            catch (IOException) { }
        }

        return true;
    }, TestContext.CancellationToken);
}
