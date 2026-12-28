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
    public Task NotificationsPageEditsHotlistRulesForTheWindowCatalog() => s_session.Dispatch(async Task<bool> () =>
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
            await ExpandHotlistRules(window);
            var editor = window.HotlistEditorForTesting!;
            Assert.IsTrue(editor.IsEffectivelyVisible);
            Assert.IsTrue(editor.Bounds.Height > 0, "The expanded rules are laid out on the page.");
            CollectionAssert.Contains(ContentTexts(window), "First", "The notifications and the rules are both on the page.");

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

            // A newer list of notifications replaces the page's content but not the editor or its edits.
            var shown = window.FindControl<ContentControl>("DiscoveryContent")!.Content;
            api.Load(null, [FakeNotificationsApi.Thread("1", title: "First"), FakeNotificationsApi.Thread("2", title: "Second")]);
            var page = Page(window, "Notifications");
            page.Refresh();
            await page.CurrentLoad;
            await IdleAsync(window);
            CollectionAssert.Contains(ContentTexts(window), "Second");
            Assert.AreNotSame(shown, window.FindControl<ContentControl>("DiscoveryContent")!.Content);
            Assert.AreSame(editor, window.HotlistEditorForTesting);
            Assert.AreSame(editor, window.FindControl<ScrollViewer>("HotlistRulesScroll")!.Content);
            Assert.AreEqual("org/unsaved", HotlistBox(editor, draft, "Eligibility team").Text);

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
            Assert.IsTrue(editor.CardFor(draft).GetLogicalDescendants().OfType<SelectableTextBlock>()
                .Any(block => block.Text?.Contains("isn't in the catalog", StringComparison.Ordinal) == true));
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
            await ShowNotifications(window, Page(window, "Notifications"));
            await ExpandHotlistRules(window);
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
    public Task HotlistRulesShowOnlyOnNotificationsEvenWhenTheyFailToLoad() => s_session.Dispatch(async Task<bool> () =>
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
            var section = window.FindControl<Expander>("HotlistRulesSection")!;
            Assert.IsTrue(section.IsEffectivelyVisible);
            Assert.IsNotNull(window.HotlistEditorForTesting);

            SelectDestination(window, "Insertions and flows");
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<Border>("DiscoveryPage")!.IsVisible);
            Assert.IsFalse(section.IsEffectivelyVisible);

            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            Assert.IsTrue(section.IsEffectivelyVisible);
        }
        finally
        {
            await CloseAsync(window);
        }

        return true;
    }, TestContext.CancellationToken);

    private static async Task ExpandHotlistRules(ReviewWindow window)
    {
        window.FindControl<Expander>("HotlistRulesSection")!.IsExpanded = true;
        await IdleAsync(window);
    }
}
