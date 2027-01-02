using AgentReview.Core;
using AgentReview.Core.Hotlist;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    [TestMethod]
    public Task SettingsEditHotlistRulesForTheWindowCatalog() => s_session.Dispatch(async Task<bool> () =>
    {
        var root = Path.Combine(Path.GetTempPath(), $"hotlist-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "docs"));
        var (catalog, main) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", GitHubId: 101));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "W", [WorkspaceItem.ForRepository(main.Id)]);
        var database = SeedCatalog(catalog.AddWorkspace(workspace));
        var service = FixtureService((directory, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(directory + "\n"),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult($"https://github.com/org/{Path.GetFileName(directory)}.git\n"),
            ("gh", _) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1", title: "First")]);
        ReviewWindow Open() => new(null, service, new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time, discovery: [api.Provider(Time)]) { Width = 1000, Height = 900 };

        var window = Open();
        window.Show();
        try
        {
            await ShowNotifications(window, Page(window, "Notifications"));
            CollectionAssert.Contains(ContentTexts(window), "First");
            await ShowSettingsPage(window, true);
            var editor = window.HotlistEditorForTesting!;
            Assert.IsTrue(editor.IsEffectivelyVisible);
            Assert.IsTrue(editor.Bounds.Height > 0, "The rules are laid out in Settings.");
            Assert.AreSame(editor, RulesScrollOf(window).Content);

            // A repository added to the catalog after the window opened can be given rules.
            await window.AddRepositoryAsync(Path.Combine(root, "docs"));
            await IdleAsync(window);
            var docs = editor.AddChoices.Single(choice => choice.GitHubId == 102);
            editor.AddChoicesBox.SelectedIndex = editor.AddChoices.ToList().IndexOf(docs);
            HotlistClick(editor.AddButton);
            var draft = editor.Drafts.Single(ruleSet => ruleSet.Key == new HotlistRepositoryKey("github.com", 102));
            HotlistBox(editor, draft, "Eligibility team").Text = "org/docs-team";
            HotlistClick(editor.SaveButton);
            HotlistBox(editor, draft, "Eligibility team").Text = "org/unsaved";

            // Leaving Settings, and a newer list of notifications, replace the page's content but not the editor or its edits.
            var shown = window.FindControl<ContentControl>("DiscoveryContent")!.Content;
            api.Load(null, [FakeNotificationsApi.Thread("1", title: "First"), FakeNotificationsApi.Thread("2", title: "Second")]);
            var page = Page(window, "Notifications");
            await ShowSettingsPage(window, false);
            await page.CurrentLoad;
            await IdleAsync(window);
            CollectionAssert.Contains(ContentTexts(window), "Second");
            Assert.AreNotSame(shown, window.FindControl<ContentControl>("DiscoveryContent")!.Content);
            await ShowSettingsPage(window, true);
            Assert.AreSame(editor, window.HotlistEditorForTesting);
            Assert.AreSame(editor, RulesScrollOf(window).Content);
            Assert.AreEqual("org/unsaved", HotlistBox(editor, draft, "Eligibility team").Text);
            Assert.IsTrue(editor.IsDirty, "The unsaved edit is still unsaved.");
            Assert.IsTrue(editor.SaveButton.IsEnabled);

            // The saved rule set stays listed once its repository leaves the catalog.
            var repositories = window.FindControl<ListBox>("RepositoryList")!;
            repositories.SelectedItem = repositories.Items.OfType<RepositoryEntry>().Single(entry => entry.Repository.GitHubId == 102);
            var remove = window.FindControl<Button>("RemoveRepositoryButton")!;
            remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (remove.Content as string == "Confirm remove")
                remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            using (var store = new WorkspaceCatalogStore(database))
                Assert.IsFalse(store.Load().Repositories.Any(repository => repository.GitHubId == 102));
            Assert.IsTrue(HotlistOrphanNote(editor, draft).IsVisible);
        }
        finally
        {
            await CloseAsync(window);
        }

        api.Load(null, [FakeNotificationsApi.Thread("1", title: "First")]);
        window = Open();
        window.Show();
        try
        {
            await ShowSettingsPage(window, true);
            var saved = window.HotlistEditorForTesting!.Drafts.Single(ruleSet => ruleSet.Key.Id == 102);
            Assert.AreEqual("org/docs-team", HotlistBox(window.HotlistEditorForTesting!, saved, "Eligibility team").Text);
        }
        finally
        {
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task SettingsOfferHotlistRulesWhenNotificationsFailToLoad() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        var database = SeedCatalog(new WorkspaceCatalog([], [new WorkspaceRecord(Guid.NewGuid(), "W", [])]));
        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time, discovery: [api.Provider(Time), PlaceholderDiscoveryProvider.Insertions])
        { Width = 1000, Height = 700 };
        window.Show();
        try
        {
            var page = Page(window, "Notifications");
            await ShowNotifications(window, page);
            Assert.AreEqual(DiscoveryState.Failed, page.State);

            await ShowSettingsPage(window, true);
            var editor = window.HotlistEditorForTesting!;
            Assert.IsTrue(editor.IsEffectivelyVisible);
            Assert.IsTrue(editor.AddButton.IsEffectivelyVisible, "The rules can be edited though notifications failed.");
        }
        finally
        {
            await CloseAsync(window);
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>Shows or leaves Settings, where the hotlist rules are edited, as its button does.</summary>
    private static async Task ShowSettingsPage(ReviewWindow window, bool shown)
    {
        var settings = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SettingsButton")!;
        settings.IsChecked = shown;
        settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await IdleAsync(window);
        Assert.AreEqual(shown, window.FindControl<Grid>("SettingsPage")!.IsVisible);
    }
}
