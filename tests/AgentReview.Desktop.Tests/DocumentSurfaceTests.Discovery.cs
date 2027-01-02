using AgentReview.Core;
using AgentReview.Desktop.Docking;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private static void SelectDestination(ReviewWindow window, string name)
    {
        var destinations = window.FindControl<ListBox>("DiscoveryRail")!;
        destinations.SelectedItem = destinations.Items.OfType<IDiscoveryDestination>().Single(entry => entry.Name == name);
    }

    private static void SelectWorkspace(ReviewWindow window, Guid id)
    {
        var rail = window.FindControl<ListBox>("WorkspaceRail")!;
        rail.SelectedItem = rail.Items.OfType<WorkspaceEntry>().Single(entry => entry.Id == id);
    }

    private static string? ShownDestination(ReviewWindow window) =>
        window.FindControl<Border>("DiscoveryPage")!.IsVisible
            ? window.FindControl<SelectableTextBlock>("DiscoveryTitle")!.Text : null;

    /// <summary>The title of the workspace on screen, or null when none is.</summary>
    private static string? ShownWorkspace(ReviewWindow window) =>
        window.FindControl<Grid>("WorkspacePage")!.IsVisible ? window.FindControl<TextBlock>("WorkspaceTitle")!.Text : null;

    private static string SeedCatalog(WorkspaceCatalog catalog)
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        using var seed = new WorkspaceCatalogStore(database);
        seed.Load();
        seed.Save(catalog);
        return database;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task StartupShowsLoadingThenNotificationsOnlyWhenTheCatalogIsEmpty(bool populated) => s_session.Dispatch(async Task<bool> () =>
    {
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Only", []);
        var database = SeedCatalog(populated ? new WorkspaceCatalog([], [workspace]) : WorkspaceCatalog.Empty);
        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            // The test holds the UI thread, so the catalog load can't have finished yet.
            var destinations = window.FindControl<ListBox>("DiscoveryRail")!;
            Assert.AreEqual("Loading saved workspaces...", window.FindControl<TextBlock>("WelcomeMessage")!.Text);
            Assert.IsTrue(window.FindControl<Border>("Welcome")!.IsVisible);
            Assert.IsNull(ShownDestination(window));
            Assert.IsFalse(destinations.IsEnabled);

            await IdleAsync(window);
            Assert.IsTrue(destinations.IsEnabled);
            if (populated)
            {
                Assert.AreEqual("Only", ShownWorkspace(window));
                Assert.IsNull(ShownDestination(window));
                Assert.IsNull(destinations.SelectedItem);
                return true;
            }

            Assert.AreEqual("Notifications", ShownDestination(window));
            await window.DiscoveryPagesForTesting[0].CurrentLoad;
            Assert.AreEqual("Notifications will appear here.",
                (window.FindControl<ContentControl>("DiscoveryContent")!.Content as SelectableTextBlock)?.Text);
            Assert.IsNull(ShownWorkspace(window));
            Assert.IsFalse(window.FindControl<Border>("Welcome")!.IsVisible);
            using var store = new WorkspaceCatalogStore(database);
            Assert.IsEmpty(store.Load().Workspaces, "Showing a destination must not save a workspace.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CatalogLoadErrorStaysVisible() => s_session.Dispatch(async Task<bool> () =>
    {
        var database = SeedCatalog(WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Lost", [])));
        using (var newer = new WorkspaceCatalogStore(database))
        {
            newer.Load();
            newer.ExecuteForTesting("PRAGMA user_version = 99");
        }

        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<Border>("Welcome")!.IsVisible);
            Assert.AreEqual("Saved workspaces couldn't be loaded. See Settings for details.",
                window.FindControl<TextBlock>("WelcomeMessage")!.Text);
            Assert.IsNull(ShownDestination(window), "A destination must not cover the load error.");

            // The destinations don't depend on the catalog, so they stay usable after it fails to load.
            SelectDestination(window, "Insertions and flows");
            Assert.AreEqual("Insertions and flows", ShownDestination(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DestinationsStayOnScreenWhileWorkspacesScroll() => s_session.Dispatch(async Task<bool> () =>
    {
        var workspaces = Enumerable.Range(0, 40).Select(i => new WorkspaceRecord(Guid.NewGuid(), $"W{i}", [])).ToArray();
        var database = SeedCatalog(new WorkspaceCatalog([], workspaces));
        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1000, Height = 600 };
        window.Show();
        try
        {
            await IdleAsync(window);
            Pump();
            var destinations = window.FindControl<ListBox>("DiscoveryRail")!;
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            Control Row(int index) => destinations.ContainerFromIndex(index)!;
            Assert.AreEqual("Notifications", AutomationProperties.GetName(Row(0)));
            Assert.AreEqual("Insertions and flows", AutomationProperties.GetName(Row(1)));
            var before = Row(1).TranslatePoint(default, window)!.Value;

            rail.ScrollIntoView(workspaces.Length - 1);
            Pump();
            Assert.IsGreaterThan(0, rail.GetVisualDescendants().OfType<ScrollViewer>().First().Offset.Y,
                "The workspaces must overflow the rail for this test to mean anything.");
            Assert.AreEqual(before, Row(1).TranslatePoint(default, window)!.Value);
            Assert.IsLessThanOrEqualTo(window.Bounds.Height, before.Y + Row(1).Bounds.Height);
            Assert.IsTrue(Row(0).IsEffectivelyVisible && Row(1).IsEffectivelyVisible);

            Row(0).Focus();
            window.KeyPress(Key.Down, RawInputModifiers.None, default, null);
            Pump();
            Assert.AreEqual("Insertions and flows", ShownDestination(window));
            window.KeyPress(Key.Up, RawInputModifiers.None, default, null);
            Pump();
            Assert.AreEqual("Notifications", ShownDestination(window));
            Assert.IsNull(rail.SelectedItem, "Only one rail entry is selected at a time.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DestinationReturnsToTheWorkspaceItLeft() => s_session.Dispatch(async Task<bool> () =>
    {
        var first = new WorkspaceRecord(Guid.NewGuid(), "First", []);
        var second = new WorkspaceRecord(Guid.NewGuid(), "Second", []);
        var third = new WorkspaceRecord(Guid.NewGuid(), "Third", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [first, second, third]));
        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await IdleAsync(window);
            SelectWorkspace(window, third.Id);
            await IdleAsync(window);
            var dock = window.FindControl<DockHost>("Dock")!;
            KeyInput.Send(window, "<C-b>");
            Assert.IsTrue(dock.Layout.IsClosed(ReviewWindow.Panes.Items));

            SelectDestination(window, "Notifications");
            Assert.AreEqual("Notifications", ShownDestination(window));
            Assert.IsNull(ShownWorkspace(window));
            SelectDestination(window, "Insertions and flows");
            Assert.AreEqual("Insertions and flows", ShownDestination(window));
            SelectWorkspace(window, third.Id);
            await IdleAsync(window);
            Assert.AreEqual("Third", ShownWorkspace(window));
            Assert.IsNull(ShownDestination(window));
            Assert.IsTrue(dock.Layout.IsClosed(ReviewWindow.Panes.Items), "Returning keeps the workspace's layout.");

            // Removing another workspace while a destination is shown keeps the active workspace.
            SelectDestination(window, "Notifications");
            var settings = window.FindControl<ListBox>("SavedWorkspaces")!;
            settings.SelectedItem = settings.Items.OfType<WorkspaceEntry>().Single(entry => entry.Id == first.Id);
            window.FindControl<Button>("RemoveWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.AreEqual("Notifications", ShownDestination(window));
            Assert.AreEqual("Third", window.FindControl<TextBlock>("WorkspaceTitle")!.Text,
                "Removing an inactive workspace must not switch away from the active one.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DestinationKeepsAMaximizedGroup() => s_session.Dispatch(async Task<bool> () =>
    {
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "First", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [workspace]));
        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await IdleAsync(window);
            var dock = window.FindControl<DockHost>("Dock")!;
            var items = dock.Layout.GroupOf(ReviewWindow.Panes.Items)!.Id;
            dock.ToggleMaximized(items);
            Assert.AreEqual(items, dock.Maximized);

            SelectDestination(window, "Notifications");
            SelectDestination(window, "Insertions and flows");
            await IdleAsync(window);
            SelectWorkspace(window, workspace.Id);
            await IdleAsync(window);
            Assert.AreEqual("First", ShownWorkspace(window));
            Assert.AreEqual(items, dock.Maximized, "Returning keeps the maximized group.");
            Assert.IsTrue(dock.IsShown(ReviewWindow.Panes.Items));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CreatingAWorkspaceFromADestinationShowsIt() => s_session.Dispatch(async Task<bool> () =>
    {
        var database = SeedCatalog(new WorkspaceCatalog([], [new WorkspaceRecord(Guid.NewGuid(), "First", [])]));
        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Insertions and flows");
            window.FindControl<Button>("CreateWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => window.WorkspaceItemPicker is { IsVisible: true }, window);
            await IdleAsync(window);
            Assert.AreEqual("New workspace", ShownWorkspace(window));
            Assert.IsNull(ShownDestination(window));
            Assert.IsNull(window.FindControl<ListBox>("DiscoveryRail")!.SelectedItem);
            return true;
        }
        finally
        {
            window.WorkspaceItemPicker?.Close();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    private static ReviewService SavedCheckoutService(string checkout, Func<Task> identified) =>
        FixtureService(async (_, program, args, _) =>
        {
            if (program == "git" && args is ["rev-parse", "--show-toplevel"])
            {
                await identified();
                return checkout + "\n";
            }
            return (program, args) switch
            {
                ("git", ["remote"]) => "origin\n",
                ("git", ["remote", "get-url", "origin"]) => "https://github.com/org/main.git\n",
                ("gh", _) => "[]",
                _ => throw new CommandException($"No {program} {string.Join(' ', args)}"),
            };
        });

    private static (string Database, Guid Main) SavedCheckoutCatalog(string checkout)
    {
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout, GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]);
        return (SeedCatalog(catalog.AddWorkspace(workspace).AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Other", []))),
            workspace.Id);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task AddingASavedCheckoutFromADestination(bool chooseWhileIdentifying) => s_session.Dispatch(async Task<bool> () =>
    {
        var checkout = Path.Combine(Path.GetTempPath(), "discovery-saved-checkout");
        var (database, main) = SavedCheckoutCatalog(checkout);
        var identify = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = Task.CompletedTask;
        var window = new ReviewWindow(null, SavedCheckoutService(checkout, () => gate), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await IdleAsync(window);
            Assert.AreEqual("Main", ShownWorkspace(window));
            if (!chooseWhileIdentifying)
            {
                SelectDestination(window, "Notifications");
                await window.AddCheckoutAsync(checkout);
                Assert.AreEqual("Main", ShownWorkspace(window), "Adding a saved checkout shows its workspace.");
                Assert.IsNull(ShownDestination(window));
                return true;
            }

            // The user picks a destination after the add started, so the add finishing must not take the window back.
            gate = identify.Task;
            var adding = window.AddCheckoutAsync(checkout);
            Assert.IsFalse(adding.IsCompleted);
            SelectDestination(window, "Notifications");
            identify.SetResult();
            await WaitForSignal(adding);
            await IdleAsync(window);
            Assert.AreEqual("Notifications", ShownDestination(window));
            Assert.IsNull(ShownWorkspace(window));
            Assert.AreEqual("Main is already saved.", window.FindControl<TextBlock>("SettingsStatus")!.Text);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task StartupCheckoutKeepsTheWorkspaceHiddenUntilItLoads() => s_session.Dispatch(async Task<bool> () =>
    {
        var checkout = Path.Combine(Path.GetTempPath(), "discovery-startup-checkout");
        var (database, main) = SavedCheckoutCatalog(checkout);
        var identify = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new ReviewWindow(checkout, SavedCheckoutService(checkout, () => identify.Task),
            new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            await WaitFor(() => rail.ItemCount == 2, window);
            Pump();
            var dock = window.FindControl<DockHost>("Dock")!;
            var page = window.FindControl<Grid>("WorkspacePage")!;
            Assert.IsFalse(page.IsVisible, "The workspace isn't shown before it's switched to.");
            Assert.IsTrue(window.FindControl<Border>("Welcome")!.IsVisible);

            // Neither choosing it nor layout keys reach a workspace whose layout hasn't loaded.
            SelectWorkspace(window, main);
            KeyInput.Send(window, "<C-b>");
            Assert.IsNull(ShownWorkspace(window));

            identify.SetResult();
            await WaitFor(() => ShownWorkspace(window) == "Main", window);
            await IdleAsync(window);
            Assert.IsFalse(dock.Layout.IsClosed(ReviewWindow.Panes.Items), "The deferred workspace keeps its layout.");
            return true;
        }
        finally
        {
            identify.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("destination")]
    [DataRow("active workspace")]
    [DataRow("destination from an empty catalog")]
    public Task RailChoiceDuringCreationKeepsTheWindow(string choice) => s_session.Dispatch(async Task<bool> () =>
    {
        var first = new WorkspaceRecord(Guid.NewGuid(), "First", []);
        var empty = choice == "destination from an empty catalog";
        var database = SeedCatalog(empty ? WorkspaceCatalog.Empty : new WorkspaceCatalog([], [first]));
        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            // Returning to the active workspace from a destination doesn't change which workspace is active.
            if (choice == "active workspace")
                SelectDestination(window, "Notifications");
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var initialTail = window.CatalogEditsForTesting;
            window.FindControl<Button>("CreateWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => !ReferenceEquals(initialTail, window.CatalogEditsForTesting), window);
            var created = window.CatalogEditsForTesting;
            Assert.IsFalse(created.IsCompleted);

            if (choice == "destination")
                SelectDestination(window, "Notifications");
            else if (empty)
                SelectDestination(window, "Insertions and flows");
            else
                SelectWorkspace(window, first.Id);
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(created);
            await IdleAsync(window);

            Assert.AreEqual(empty ? 1 : 2, window.FindControl<ListBox>("WorkspaceRail")!.ItemCount);
            Assert.IsNull(window.WorkspaceItemPicker);
            if (choice == "destination")
            {
                Assert.AreEqual("Notifications", ShownDestination(window));
                Assert.IsNull(ShownWorkspace(window));
            }
            else if (empty)
            {
                Assert.AreEqual("Insertions and flows", ShownDestination(window));
                Assert.IsNull(ShownWorkspace(window));
            }
            else
            {
                Assert.AreEqual("First", ShownWorkspace(window));
                Assert.IsNull(ShownDestination(window));
            }
            return true;
        }
        finally
        {
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            window.WorkspaceItemPicker?.Close();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}
