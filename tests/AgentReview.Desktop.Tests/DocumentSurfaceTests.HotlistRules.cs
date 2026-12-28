using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using AgentReview.Core;
using AgentReview.Core.Hotlist;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private static readonly HotlistRepositoryKey s_mainKey = new("github.com", 101);

    [TestMethod]
    public Task HotlistEditorShowsAndSavesEachField() => s_session.Dispatch(() =>
    {
        using var directory = new HotlistDirectory();
        var store = directory.Store();
        store.Save(HotlistRulesOf(HotlistRuleSetOf(101, "org/main", "org/core", ["org/a", "org/b"],
            [new("Bump", HotlistTitleMatch.Prefix), new("Sync ünïcode 😀", HotlistTitleMatch.Whole)])));
        var (window, editor) = ShowHotlistEditor(store, [HotlistRepository("github.com", "org", "main", 101)]);
        var draft = editor.Drafts.Single();

        Assert.AreEqual("org/main", editor.CardFor(draft).GetLogicalDescendants().OfType<SelectableTextBlock>().First().Text);
        Assert.AreEqual("org/core", HotlistBox(editor, draft, "Eligibility team").Text);
        Assert.AreEqual("org/b", HotlistBox(editor, draft, "Mention-author team 2").Text);
        Assert.AreEqual("Sync ünïcode 😀", HotlistBox(editor, draft, "Title 2").Text);
        Assert.AreEqual(1, HotlistNamed<ComboBox>(editor, draft, "Title 2 match").SelectedIndex);

        HotlistBox(editor, draft, "Eligibility team").Text = "Org/Reviewers";
        HotlistBox(editor, draft, "Mention-author team 1").Text = "org/c";
        HotlistNamed<ComboBox>(editor, draft, "Title 1 match").SelectedIndex = 1;
        HotlistBox(editor, draft, "Title 2").Text = "Release ünïcode 😀";
        HotlistClick(editor.SaveButton);
        window.Close();

        var saved = store.Load().Rules!.Find(s_mainKey)!;
        Assert.AreEqual(new HotlistTeam("org", "reviewers"), saved.EligibilityTeam);
        CollectionAssert.AreEqual(new[] { "org/c", "org/b" }, saved.MentionAuthorTeams.Select(team => team.ToString()).ToArray());
        Assert.IsTrue(saved.IsAutomatedUpdate("Bump"));
        Assert.IsFalse(saved.IsAutomatedUpdate("Bump version"), "The first entry now matches the whole title.");
        Assert.IsTrue(saved.IsAutomatedUpdate("RELEASE ÜNÏCODE 😀"));
        Assert.IsFalse(saved.IsAutomatedUpdate("Sync ünïcode 😀"));

        (window, editor) = ShowHotlistEditor(store, [HotlistRepository("github.com", "org", "main", 101)]);
        Assert.AreEqual("Org/Reviewers", HotlistBox(editor, editor.Drafts.Single(), "Eligibility team").Text);
        Assert.AreEqual(1, HotlistNamed<ComboBox>(editor, editor.Drafts.Single(), "Title 1 match").SelectedIndex);
        window.Close();
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task HotlistEditorAddsAndRemovesRuleSetsByRepositoryIdentity() => s_session.Dispatch(() =>
    {
        using var directory = new HotlistDirectory();
        var store = directory.Store();
        store.Save(HotlistRulesOf(HotlistRuleSetOf(101, "org/main", "org/core", [], [])));
        RepositoryRecord docs = HotlistRepository("GitHub.com", "org", "docs", 102);
        RepositoryRecord roslyn = HotlistRepository("github.com", "dotnet", "roslyn", 29078997);
        RepositoryRecord[] catalog =
        [
            HotlistRepository("github.com", "org", "renamed", 101),
            HotlistRepository("github.com", "org", "main", 103),
            HotlistRepository("ghe.example.com", "org", "enterprise", 104),
            new(Guid.NewGuid(), LocalPath: directory.Root),
            docs,
            roslyn,
        ];
        var (window, editor) = ShowHotlistEditor(store, catalog);

        var heading = editor.CardFor(editor.Drafts.Single(draft => draft.Key == s_mainKey)).GetLogicalDescendants().OfType<SelectableTextBlock>().First();
        Assert.AreEqual("org/renamed", heading.Text, "A renamed repository's rules show under its current name.");
        editor.SetCatalog([catalog[0] with { Name = "current" }, .. catalog[1..]]);
        Assert.AreSame(heading, editor.CardFor(editor.Drafts.Single(draft => draft.Key == s_mainKey)).GetLogicalDescendants().OfType<SelectableTextBlock>().First());
        Assert.AreEqual("org/current", heading.Text, "A rename while the editor is open updates the heading.");
        Assert.IsFalse(editor.SaveButton.IsEnabled, "A rename alone isn't an edit to save.");
        HotlistBox(editor, editor.Drafts.Single(draft => draft.Key == s_mainKey), "Eligibility team").Text = "org/core-team";
        HotlistClick(editor.SaveButton);
        Assert.AreEqual("org/current", store.Load().Rules!.Find(s_mainKey)!.Repository, "The next save records the current name.");
        CollectionAssert.AreEqual(new long?[] { 29078997, 102, 103 }, editor.AddChoices.Select(choice => choice.GitHubId).ToArray());

        editor.AddChoicesBox.SelectedIndex = 1;
        HotlistClick(editor.AddButton);
        var docsDraft = editor.Drafts.Single(draft => draft.Key.Id == 102);
        Assert.IsNotNull(editor.ErrorFor(docsDraft, "EligibilityTeam"));
        Assert.IsFalse(editor.SaveButton.IsEnabled);
        var bytes = File.ReadAllBytes(store.FilePath);
        editor.Save();
        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(store.FilePath), "A rule set without an eligibility team isn't saved.");
        HotlistBox(editor, docsDraft, "Eligibility team").Text = "org/docs-team";

        editor.AddChoicesBox.SelectedIndex = editor.AddChoices.ToList().IndexOf(roslyn);
        HotlistClick(editor.AddButton);
        var roslynDraft = editor.Drafts.Single(draft => draft.Key == HotlistRuleSet.Roslyn.Key);
        Assert.AreSame(HotlistBox(editor, roslynDraft, "Eligibility team"), HotlistFocused(editor), "An added rule set's first field is focused.");
        HotlistClick(HotlistNamed<Button>(editor, editor.Drafts.Single(draft => draft.Key == s_mainKey), "Remove rule set"));
        Assert.AreSame(HotlistBox(editor, docsDraft, "Eligibility team"), HotlistFocused(editor), "The next rule set takes focus.");

        // The unsaved rule set's repository leaves the catalog while it's being edited; the field and caret are kept.
        var editing = HotlistBox(editor, docsDraft, "Eligibility team");
        editing.CaretIndex = 4;
        Assert.IsNotEmpty(editor.AddChoices);
        Assert.IsFalse(HotlistOrphanNote(editor, docsDraft).IsVisible);
        editor.SetCatalog([roslyn]);
        Assert.IsEmpty(editor.AddChoices);
        Assert.AreSame(editing, HotlistBox(editor, docsDraft, "Eligibility team"));
        Assert.AreSame(editing, HotlistFocused(editor));
        Assert.AreEqual(4, editing.CaretIndex);
        Assert.AreEqual("org/docs-team", editing.Text);
        Assert.IsTrue(HotlistOrphanNote(editor, docsDraft).IsVisible);
        Assert.IsFalse(HotlistOrphanNote(editor, roslynDraft).IsVisible);
        HotlistClick(editor.SaveButton);
        window.Close();

        var rules = store.Load().Rules!;
        CollectionAssert.AreEquivalent(new[] { 102L, 29078997L }, rules.RuleSets.Select(ruleSet => ruleSet.Key.Id).ToArray());
        var savedRoslyn = rules.Find(HotlistRuleSet.Roslyn.Key)!;
        Assert.AreEqual("dotnet/roslyn", savedRoslyn.Repository);
        Assert.IsTrue(savedRoslyn.IsAutomatedUpdate("[main] Update dependencies from dotnet/arcade"));
        Assert.IsTrue(savedRoslyn.IsAutomatedUpdate("Localized file check-in by OneLocBuild Task: Build definition ID 327"));

        // A rule set whose repository left the catalog is still listed, applies, and can be removed.
        (window, editor) = ShowHotlistEditor(store, [roslyn]);
        docsDraft = editor.Drafts.Single(draft => draft.Key.Id == 102);
        Assert.IsTrue(HotlistOrphanNote(editor, docsDraft).IsVisible);
        HotlistClick(HotlistNamed<Button>(editor, editor.Drafts.Single(draft => draft.Key == HotlistRuleSet.Roslyn.Key), "Remove rule set"));
        HotlistClick(editor.SaveButton);
        Assert.IsNull(store.Load().Rules!.Find(HotlistRuleSet.Roslyn.Key), "A removed Roslyn rule set stays removed.");
        Assert.IsNotNull(store.Load().Rules!.Find(new("github.com", 102)), "Saving keeps the rule set outside the catalog.");
        HotlistClick(HotlistNamed<Button>(editor, docsDraft, "Remove rule set"));
        Assert.AreSame(editor.AddChoicesBox, HotlistFocused(editor), "With no rule sets left, the repository picker takes focus.");
        HotlistClick(editor.SaveButton);
        window.Close();

        Assert.IsEmpty(store.Load().Rules!.RuleSets, "Removing every rule set doesn't bring back the defaults.");
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task HotlistEditorKeepsInvalidEditsVisibleAndUnsaved() => s_session.Dispatch(() =>
    {
        using var directory = new HotlistDirectory();
        var store = directory.Store();
        store.Save(HotlistRulesOf(HotlistRuleSetOf(101, "org/main", "org/core", ["org/a", "org/b"],
            [new("First", HotlistTitleMatch.Prefix), new("Second", HotlistTitleMatch.Prefix)])));
        var bytes = File.ReadAllBytes(store.FilePath);
        var (window, editor) = ShowHotlistEditor(store, []);
        var draft = editor.Drafts.Single();

        HotlistBox(editor, draft, "Mention-author team 2").Text = "not a team";
        HotlistBox(editor, draft, "Title 2").Text = " Second";
        HotlistClick(HotlistNamed<Button>(editor, draft, "Add title"));
        Assert.AreSame(HotlistBox(editor, draft, "Title 3"), HotlistFocused(editor), "The added row is focused.");
        HotlistBox(editor, draft, "Title 3").Text = "FIRST";

        Assert.IsNull(editor.ErrorFor(draft, "MentionAuthorTeams[0]"));
        Assert.IsNotNull(editor.ErrorFor(draft, "MentionAuthorTeams[1]"));
        Assert.IsNotNull(editor.ErrorFor(draft, "AutomatedTitles[1]"));
        StringAssert.Contains(editor.ErrorFor(draft, "AutomatedTitles[2]")!.Text, "already listed");
        Assert.IsFalse(editor.SaveButton.IsEnabled);
        editor.Save();
        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(store.FilePath));

        // Removing an earlier row moves the error with the bad entry rather than leaving it on the row's old index.
        HotlistClick(HotlistNamed<Button>(editor, draft, "Remove", HotlistBox(editor, draft, "Mention-author team 1")));
        Assert.AreEqual("not a team", HotlistBox(editor, draft, "Mention-author team 1").Text);
        Assert.AreSame(HotlistBox(editor, draft, "Mention-author team 1"), HotlistFocused(editor), "The row that took the removed one's place is focused.");
        Assert.IsNotNull(editor.ErrorFor(draft, "MentionAuthorTeams[0]"));
        Assert.AreEqual(" Second", HotlistBox(editor, draft, "Title 2").Text);

        HotlistBox(editor, draft, "Mention-author team 1").Text = "org/b";
        HotlistBox(editor, draft, "Title 2").Text = "Second";
        HotlistNamed<ComboBox>(editor, draft, "Title 3 match").SelectedIndex = 1;
        Assert.IsTrue(editor.SaveButton.IsEnabled);
        HotlistClick(editor.SaveButton);
        window.Close();

        var saved = store.Load().Rules!.RuleSets.Single();
        CollectionAssert.AreEqual(new[] { "org/b" }, saved.MentionAuthorTeams.Select(team => team.ToString()).ToArray());
        Assert.AreEqual(3, saved.AutomatedTitles.Length);
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task HotlistEditorKeepsEditsWhenSaveFails(bool newerFile) => s_session.Dispatch(() =>
    {
        using var directory = new HotlistDirectory();
        var store = directory.Store();
        store.Save(HotlistRulesOf(HotlistRuleSetOf(101, "org/main", "org/core", [], [])));
        var original = File.ReadAllBytes(store.FilePath);
        var (window, editor) = ShowHotlistEditor(store, []);
        var draft = editor.Drafts.Single();
        HotlistBox(editor, draft, "Eligibility team").Text = "org/edited";

        var newer = Encoding.UTF8.GetBytes("""{ "version": 2, "ruleSets": [] }""");
        if (newerFile)
        {
            File.WriteAllBytes(store.FilePath, newer);
        }
        else
        {
            Directory.Delete(Path.GetDirectoryName(store.FilePath)!, recursive: true);
            File.WriteAllText(Path.GetDirectoryName(store.FilePath)!, "");
        }
        HotlistClick(editor.SaveButton);

        StringAssert.Contains(editor.Status.Text, "couldn't be saved");
        Assert.IsTrue(editor.Status.IsVisible);
        Assert.AreEqual("org/edited", HotlistBox(editor, draft, "Eligibility team").Text);
        Assert.IsTrue(editor.SaveButton.IsEnabled);
        if (newerFile)
        {
            CollectionAssert.AreEqual(newer, File.ReadAllBytes(store.FilePath));
            File.WriteAllBytes(store.FilePath, original);
        }
        else
        {
            File.Delete(Path.GetDirectoryName(store.FilePath)!);
        }

        HotlistClick(editor.SaveButton);
        window.Close();
        Assert.AreEqual(new HotlistTeam("org", "edited"), store.Load().Rules!.RuleSets.Single().EligibilityTeam);
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("""{ "version": 1, "ruleSets": [ """)]
    [DataRow("""{ "version": 2, "ruleSets": [] }""")]
    public Task HotlistEditorShowsUnreadableRulesWithoutOverwritingThem(string json) => s_session.Dispatch(() =>
    {
        using var directory = new HotlistDirectory();
        var store = directory.Store();
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
        File.WriteAllText(store.FilePath, json);
        var (window, editor) = ShowHotlistEditor(store, [HotlistRepository("github.com", "dotnet", "roslyn", 29078997)]);

        Assert.IsNotNull(editor.LoadError);
        var shown = editor.GetLogicalDescendants().OfType<SelectableTextBlock>().Single(block => block.IsVisible);
        Assert.AreEqual(editor.LoadError, shown.Text);
        Assert.IsEmpty(editor.GetLogicalDescendants().OfType<TextBox>().ToArray(), "No rules are offered for editing.");
        editor.Save();
        Assert.AreEqual(json, File.ReadAllText(store.FilePath));

        // The file becomes readable after the editor failed to load it; the editor still has nothing to save over it.
        File.Delete(store.FilePath);
        store.Save(HotlistRulesOf(HotlistRuleSetOf(101, "org/main", "org/core", [], [])));
        var readable = File.ReadAllBytes(store.FilePath);
        editor.Save();
        window.Close();
        CollectionAssert.AreEqual(readable, File.ReadAllBytes(store.FilePath));
        Assert.AreEqual(editor.LoadError, shown.Text);
    }, TestContext.CancellationToken);

    private static HotlistRules HotlistRulesOf(params HotlistRuleSet[] ruleSets) => HotlistRules.Create(ruleSets, out _)!;

    private static HotlistRuleSet HotlistRuleSetOf(long id, string repository, string team, string[] mentions, HotlistTitleEntry[] titles) =>
        HotlistRuleSet.Create("github.com", id, repository, team, mentions, titles, out _)!;

    private static RepositoryRecord HotlistRepository(string host, string owner, string name, long id) =>
        new(Guid.NewGuid(), host, owner, name, GitHubId: id);

    private static (Window, HotlistRulesEditor) ShowHotlistEditor(HotlistRulesStore store, IReadOnlyList<RepositoryRecord> catalog)
    {
        var editor = new HotlistRulesEditor(store, catalog);
        var window = new Window { Width = 800, Height = 1200, Content = new ScrollViewer { Content = editor } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, editor);
    }

    private static TextBox HotlistBox(HotlistRulesEditor editor, HotlistRulesEditor.RuleSetDraft draft, string name) =>
        HotlistNamed<TextBox>(editor, draft, name);

    private static T HotlistNamed<T>(HotlistRulesEditor editor, HotlistRulesEditor.RuleSetDraft draft, string name, Control? sibling = null)
        where T : Control =>
        (sibling?.GetLogicalParent() ?? editor.CardFor(draft)).GetLogicalDescendants().OfType<T>()
            .Single(control => (control is Button { Content: string content } ? content : AutomationProperties.GetName(control)) == name);

    private static object? HotlistFocused(Control control) => TopLevel.GetTopLevel(control)!.FocusManager!.GetFocusedElement();

    private static SelectableTextBlock HotlistOrphanNote(HotlistRulesEditor editor, HotlistRulesEditor.RuleSetDraft draft) =>
        editor.CardFor(draft).GetLogicalDescendants().OfType<SelectableTextBlock>()
            .Single(block => block.Text?.Contains("isn't in the catalog", StringComparison.Ordinal) == true);

    private static void HotlistClick(Button button)
    {
        Assert.IsTrue(button.IsEnabled, $"{button.Content} is enabled.");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class HotlistDirectory : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"hotlist-{Guid.NewGuid():N}");

        public HotlistRulesStore Store() => new(Path.Combine(Root, "config", "hotlist-rules.json"));

        public void Dispose()
        {
            if (File.Exists(Path.Combine(Root, "config")))
                File.Delete(Path.Combine(Root, "config"));
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }
}
