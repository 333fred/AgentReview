using AgentReview.Core;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using AgentReview.Desktop.Docking;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    [TestMethod]
    public Task EmptyCatalogOpensNotificationsAndKeyboardNavigatesDiscovery() => s_session.Dispatch(async Task<bool> () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await IdleAsync(window);
            Pump();
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<SelectableTextBlock>("DiscoveryTitle")!;
            var message = window.FindControl<SelectableTextBlock>("DiscoveryMessage")!;
            Assert.AreEqual("Notifications", title.Text);
            Assert.IsTrue(window.FindControl<Border>("DiscoveryPage")!.IsVisible);
            Assert.IsTrue(rail.IsEnabled);
            Assert.AreEqual("Notifications", AutomationProperties.GetName(rail.ContainerFromIndex(0)!));
            Assert.AreEqual("Insertions", AutomationProperties.GetName(rail.ContainerFromIndex(1)!));
            rail.ContainerFromIndex(0)!.Focus();
            window.KeyPress(Key.Down, RawInputModifiers.None, default, null);
            Pump();
            Assert.AreEqual("Insertions", title.Text);
            Assert.AreEqual("Insertions will appear here.", message.Text);
            window.KeyPress(Key.Up, RawInputModifiers.None, default, null);
            Pump();
            Assert.AreEqual("Notifications", title.Text);
            using var store = new WorkspaceCatalogStore(database);
            Assert.AreEqual(0, store.Load().Workspaces.Length);
            return true;
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DiscoveryReturnsToSelectedWorkspaceWithoutRebuildingIt() => s_session.Dispatch(async Task<bool> () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var first = new WorkspaceRecord(Guid.NewGuid(), "First", []);
        var second = new WorkspaceRecord(Guid.NewGuid(), "Second", []);
        var third = new WorkspaceRecord(Guid.NewGuid(), "Third", []);
        using (var seed = new WorkspaceCatalogStore(database))
        {
            seed.Load();
            seed.Save(new WorkspaceCatalog([], [first, second, third]));
        }

        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await IdleAsync(window);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            rail.SelectedItem = rail.Items.OfType<WorkspaceEntry>().Single(entry => entry.Id == third.Id);
            await IdleAsync(window);
            var workspacePage = window.FindControl<Grid>("WorkspacePage")!;
            var dock = window.FindControl<DockHost>("Dock")!;
            KeyInput.Send(window, "<C-b>");
            Assert.IsTrue(dock.Layout.IsClosed(ReviewWindow.Panes.Items));
            rail.SelectedItem = rail.Items.OfType<IDiscoveryDestination>().Single(entry => entry.Name == "Notifications");
            Assert.IsFalse(workspacePage.IsVisible);
            Assert.AreEqual("Notifications", window.FindControl<SelectableTextBlock>("DiscoveryTitle")!.Text);
            rail.SelectedItem = rail.Items.OfType<IDiscoveryDestination>().Single(entry => entry.Name == "Insertions");
            Assert.AreEqual("Insertions", window.FindControl<SelectableTextBlock>("DiscoveryTitle")!.Text);
            rail.SelectedItem = rail.Items.OfType<WorkspaceEntry>().Single(entry => entry.Id == third.Id);
            await IdleAsync(window);
            Assert.IsTrue(workspacePage.IsVisible);
            Assert.AreEqual("Third", window.FindControl<TextBlock>("WorkspaceTitle")!.Text);
            Assert.IsTrue(dock.Layout.IsClosed(ReviewWindow.Panes.Items));
            using (var store = new WorkspaceCatalogStore(database))
                CollectionAssert.AreEqual(new[] { first.Id, second.Id, third.Id }, store.Load().Workspaces.Select(workspace => workspace.Id).ToArray());

            // Removing another workspace while a destination is shown keeps the active workspace.
            rail.SelectedItem = rail.Items.OfType<IDiscoveryDestination>().Single(entry => entry.Name == "Notifications");
            var settings = window.FindControl<ListBox>("SavedWorkspaces")!;
            settings.SelectedItem = settings.Items.OfType<WorkspaceEntry>().Single(entry => entry.Id == first.Id);
            window.FindControl<Button>("RemoveWorkspaceButton")!.RaiseEvent(
                new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.AreEqual(2, rail.Items.OfType<WorkspaceEntry>().Count());
            Assert.AreEqual("Notifications", window.FindControl<SelectableTextBlock>("DiscoveryTitle")!.Text);
            Assert.AreEqual("Third", window.FindControl<TextBlock>("WorkspaceTitle")!.Text,
                "Removing an inactive workspace must not switch away from the active one.");
            return true;
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);
}
