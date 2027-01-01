using System.Net;
using AgentReview.Core.Hotlist;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private static ScrollViewer PageScrollOf(ReviewWindow window) =>
        window.FindControl<ScrollViewer>("DiscoveryScroll") ?? throw new AssertFailedException("The page has no scroller of its own.");

    private static ScrollViewer RulesScrollOf(ReviewWindow window) => window.FindControl<ScrollViewer>("HotlistRulesScroll")!;

    private static ToggleButton RulesHeaderOf(ReviewWindow window) =>
        window.FindControl<Expander>("HotlistRulesSection")!.GetVisualDescendants().OfType<ToggleButton>().First();

    private static SelectableTextBlock LastTitle(ScrollViewer scroll, string title) =>
        scroll.GetVisualDescendants().OfType<SelectableTextBlock>().Last(text => text.Text == title);

    private static bool Inside(Rect inner, Rect outer) =>
        inner.Top >= outer.Top - 1 && inner.Bottom <= outer.Bottom + 1;

    /// <summary>
    /// Whether all of <paramref name="control"/> is laid out where it can be seen: in the window, in the page's viewport, and
    /// in the viewport of every scroller it's inside.
    /// </summary>
    private static bool FullyShown(ReviewWindow window, Control control)
    {
        if (!control.IsEffectivelyVisible || control.Bounds.Height <= 0)
            return false;
        var shown = InWindow(control, window);
        return shown.Top >= -1 && shown.Bottom <= window.ClientSize.Height + 1
            && control.GetVisualAncestors().OfType<ScrollViewer>().All(scroll => Inside(shown, InWindow(scroll, window)));
    }

    private static void AssertFullyShown(ReviewWindow window, Control control, string what) =>
        Assert.IsTrue(FullyShown(window, control),
            $"The {what} at {InWindow(control, window)} isn't all shown in a {window.ClientSize.Height} window; its scrollers are at "
            + string.Join(", ", control.GetVisualAncestors().OfType<ScrollViewer>().Select(scroll => InWindow(scroll, window))) + ".");

    /// <summary>Scrolls <paramref name="control"/> into view through every scroller it's inside, then checks all of it is shown.</summary>
    private static async Task AssertReachable(ReviewWindow window, Control control, string what)
    {
        control.BringIntoView();
        await IdleAsync(window);
        AssertFullyShown(window, control, what);
    }

    private static int Realized(ScrollViewer scroll) =>
        scroll.GetVisualDescendants().OfType<ItemsControl>().First().GetRealizedContainers().Count();

    /// <summary>The window's height at the smallest size the app allows, with the expanded rules forced open.</summary>
    private sealed record SmallBaseline(double Content, double Hotlist, double Inbox);

    private static async Task<SmallBaseline> MeasureCollapsedAtMinimum(ReviewWindow window, DiscoveryDestination page)
    {
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        await ShowNotifications(window, page);
        await IdleAsync(window);
        Assert.AreEqual(new Size(780, 480), window.ClientSize, "The test runs at the window's minimum size.");
        Assert.AreEqual(40, InboxScrollOf(window).GetVisualDescendants().OfType<ItemsControl>().First().ItemCount, "The inbox loaded.");
        Assert.AreEqual(40, HotlistSectionOf(window)!.GetVisualDescendants().OfType<SelectableTextBlock>().Count(text => text.Text?.StartsWith("PR ") == true),
            "The hotlist loaded.");
        var baseline = new SmallBaseline(window.FindControl<ContentControl>("DiscoveryContent")!.Bounds.Height,
            HotlistScrollOf(window).Viewport.Height, InboxScrollOf(window).Viewport.Height);
        Assert.IsTrue(baseline.Hotlist > 0 && baseline.Inbox > 0, $"Both lists show with the rules collapsed: {baseline}.");
        // The page scroller is checked once the lists are, so a layout without one fails on what it does to them.
        if (window.FindControl<ScrollViewer>("DiscoveryScroll") is { } outer)
            Assert.AreEqual(outer.Viewport.Height, outer.Extent.Height, 1, "With the rules collapsed, the smallest window doesn't scroll.");
        return baseline;
    }

    /// <summary>Checks the lists keep their collapsed room and stay bounded, and that their ends and the rules can be reached.</summary>
    private static async Task AssertSmallPageUsable(ReviewWindow window, SmallBaseline baseline, TextBox field, Button save)
    {
        var inbox = InboxScrollOf(window);
        var hotlist = HotlistScrollOf(window);
        Assert.IsTrue(inbox.Viewport.Height >= baseline.Inbox - 1, $"The inbox viewport is {inbox.Viewport.Height} of collapsed {baseline.Inbox}.");
        Assert.IsTrue(hotlist.Viewport.Height >= baseline.Hotlist - 1,
            $"The hotlist viewport is {hotlist.Viewport.Height} of collapsed {baseline.Hotlist}.");
        Assert.IsTrue(inbox.Viewport.Height < inbox.Extent.Height && inbox.Viewport.Height <= window.ClientSize.Height,
            $"The inbox is bounded: {inbox.Viewport.Height} of {inbox.Extent.Height}.");
        Assert.IsTrue(hotlist.Viewport.Height < hotlist.Extent.Height, $"The hotlist is bounded: {hotlist.Viewport.Height} of {hotlist.Extent.Height}.");
        Assert.IsTrue(Realized(inbox) < 40, $"The inbox realizes {Realized(inbox)} of 40 rows.");
        var outer = PageScrollOf(window);
        Assert.IsTrue(outer.Extent.Height > outer.Viewport.Height + 1, "The page scrolls to fit the expanded rules.");

        foreach (var (scroll, what) in new[] { (hotlist, "hotlist"), (inbox, "inbox") })
        {
            scroll.Offset = default;
            await IdleAsync(window);
            await AssertReachable(window, LastTitle(scroll, "PR 1"), $"first {what} title");
            scroll.Offset = new(0, scroll.Extent.Height);
            await IdleAsync(window);
            await AssertReachable(window, LastTitle(scroll, "PR 40"), $"last {what} title");
        }

        var rules = RulesScrollOf(window);
        Assert.IsTrue(rules.Extent.Height > rules.Viewport.Height + 1, "The rules overflow, so they scroll on their own.");
        await AssertReachable(window, RulesHeaderOf(window), "rules header");
        rules.Offset = new(0, rules.Extent.Height);
        await IdleAsync(window);
        Assert.IsTrue(rules.Offset.Y > 0, "The rules scroll forward.");
        await AssertReachable(window, save, "Save button");
        rules.Offset = default;
        await IdleAsync(window);
        await AssertReachable(window, field, "eligibility team");
    }

    [TestMethod]
    public Task ExpandedHotlistRulesLeaveNotificationsUsableInTheSmallestWindow() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueLongHotlist(api, 40);
        var (window, page, _) = HotlistWindow(api, otherRuleSets: 2);
        try
        {
            var baseline = await MeasureCollapsedAtMinimum(window, page);
            var content = window.FindControl<ContentControl>("DiscoveryContent")!;

            await ExpandHotlistRules(window);
            var editor = window.HotlistEditorForTesting!;
            var draft = editor.Drafts.Single(ruleSet => ruleSet.Key.Id == 901);
            var field = HotlistBox(editor, draft, "Eligibility team");
            await AssertSmallPageUsable(window, baseline, field, editor.SaveButton);

            await AssertReachable(window, field, "eligibility team");
            Assert.IsTrue(field.Focus(), "The eligibility team takes focus.");
            field.Text = "org/unsaved";
            field.CaretIndex = 4;
            window.Height = 700;
            await IdleAsync(window);
            await IdleAsync(window);
            window.Height = window.MinHeight;
            await IdleAsync(window);
            await IdleAsync(window);
            Assert.AreSame(field, HotlistBox(editor, draft, "Eligibility team"), "Resizing keeps the field.");
            Assert.AreSame(field, HotlistFocused(field), "Resizing keeps the focus.");
            Assert.AreEqual("org/unsaved", field.Text);
            Assert.AreEqual(4, field.CaretIndex);
            await AssertSmallPageUsable(window, baseline, field, editor.SaveButton);

            window.FindControl<Expander>("HotlistRulesSection")!.IsExpanded = false;
            await IdleAsync(window);
            Assert.AreEqual(baseline.Content, content.Bounds.Height, 1, "Collapsing the rules gives the page back its height.");
            Assert.AreEqual(baseline.Hotlist, HotlistScrollOf(window).Viewport.Height, 1);
            Assert.AreEqual(baseline.Inbox, InboxScrollOf(window).Viewport.Height, 1);
            var outer = PageScrollOf(window);
            Assert.AreEqual(outer.Viewport.Height, outer.Extent.Height, 1, "The collapsed page stops scrolling.");

            await ExpandHotlistRules(window);
            Assert.AreSame(editor, window.HotlistEditorForTesting);
            Assert.AreSame(draft, editor.Drafts.Single(ruleSet => ruleSet.Key.Id == 901));
            Assert.AreEqual("org/unsaved", HotlistBox(editor, draft, "Eligibility team").Text);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    private static Control FocusedIn(ReviewWindow window) => (Control)window.FocusManager!.GetFocusedElement()!;

    private static string Describe(Control control) => Avalonia.Automation.AutomationProperties.GetName(control) is { Length: > 0 } name
        ? $"{control.GetType().Name} '{name}'"
        : control is SelectableTextBlock { Text: { } text } ? $"text '{text}'" : control.GetType().Name;

    /// <summary>Presses Tab, or Shift+Tab, until <paramref name="target"/> has focus, checking every stop on the way is all shown.</summary>
    private static Task TabTo(ReviewWindow window, Control target, bool back = false) =>
        TabUntil(window, focused => focused == target, Describe(target), back);

    private static async Task TabUntil(ReviewWindow window, Func<Control, bool> reached, string what, bool back = false)
    {
        for (var stop = 0; stop < 3000 && !reached(FocusedIn(window)); stop++)
        {
            window.KeyPress(Key.Tab, back ? RawInputModifiers.Shift : RawInputModifiers.None, PhysicalKey.Tab, null);
            await IdleAsync(window);
            AssertFullyShown(window, FocusedIn(window), $"focused {Describe(FocusedIn(window))} at stop {stop}");
        }
        Assert.IsTrue(reached(FocusedIn(window)), $"Tab reaches {what}.");
    }

    [TestMethod]
    public Task KeyboardReachesEverythingOnTheSmallestPageWithTheRulesExpanded() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueLongHotlist(api, 40);
        var (window, page, _, store) = HotlistAndTallWindow(api);
        try
        {
            await MeasureCollapsedAtMinimum(window, page);
            await ExpandHotlistRules(window);
            var editor = window.HotlistEditorForTesting!;
            var draft = editor.Drafts.Single(ruleSet => ruleSet.Key.Id == 901);
            var field = HotlistBox(editor, draft, "Eligibility team");
            await TypeQuery(window, "");
            var filter = FilterOf(window);
            Assert.AreSame(filter, FocusedIn(window));

            await TabTo(window, field);
            window.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.End, null);
            window.KeyTextInput("x");
            await IdleAsync(window);
            Assert.AreEqual("org/teamx", field.Text);
            Assert.IsTrue(editor.IsDirty, "Typing edits the draft.");
            AssertFullyShown(window, field, "eligibility team being typed in");

            await TabTo(window, editor.SaveButton);
            QueueLongHotlist(api, 40);
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            await Settle(window, page);
            Assert.IsFalse(editor.IsDirty, "Enter on Save saves the rules.");
            Assert.AreEqual("Saved.", editor.Status.Text);
            var saved = new HotlistRulesStore(store.FilePath).Load().Rules!.RuleSets;
            Assert.AreEqual(new HotlistTeam("org", "teamx"), saved.Single(ruleSet => ruleSet.Key.Id == 901).EligibilityTeam,
                "The edit typed into the field is what's saved.");
            CollectionAssert.AreEquivalent(new long[] { 901, 902, 903 }, saved.Select(ruleSet => ruleSet.Key.Id).ToArray());
            Assert.IsTrue(saved.Where(ruleSet => ruleSet.Key.Id != 901).All(ruleSet => ruleSet.EligibilityTeam == new HotlistTeam("org", "team")),
                "The other rule sets are saved unchanged.");
            Assert.AreEqual("org/teamx", editor.Drafts.Single(ruleSet => ruleSet.Key.Id == 901).EligibilityTeam,
                "The saved edit is still what the rules show after the page reloads.");
            Assert.AreEqual("org/teamx", field.Text);

            // Saving reloads the page, which replaces its filter.
            await TabUntil(window, focused => focused == FilterOf(window), "the filter", back: true);

            // Page Down and Page Up from outside the lists move the page; from a list they move the list.
            var outer = PageScrollOf(window);
            var header = RulesHeaderOf(window);
            await TabTo(window, header);
            var at = outer.Offset.Y;
            var down = at < outer.Extent.Height - outer.Viewport.Height - 1;
            window.KeyPress(down ? Key.PageDown : Key.PageUp, RawInputModifiers.None, down ? PhysicalKey.PageDown : PhysicalKey.PageUp, null);
            await IdleAsync(window);
            Assert.IsTrue(down ? outer.Offset.Y > at : outer.Offset.Y < at, $"Page {(down ? "Down" : "Up")} moves the page from {at} to {outer.Offset.Y}.");
            window.KeyPress(down ? Key.PageUp : Key.PageDown, RawInputModifiers.None, down ? PhysicalKey.PageUp : PhysicalKey.PageDown, null);
            await IdleAsync(window);
            Assert.AreEqual(at, outer.Offset.Y, 1, "The other key moves it back.");
            Assert.AreSame(header, FocusedIn(window), "Paging keeps the focus.");

            var inbox = InboxScrollOf(window);
            await TabUntil(window, focused => focused is Button && inbox.IsVisualAncestorOf(focused), "a button in the inbox", back: true);
            var listAt = inbox.Offset.Y;
            window.KeyPress(Key.PageDown, RawInputModifiers.None, PhysicalKey.PageDown, null);
            await IdleAsync(window);
            Assert.IsTrue(inbox.Offset.Y > listAt, $"Page Down in the inbox moves it from {listAt} to {inbox.Offset.Y}.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}
