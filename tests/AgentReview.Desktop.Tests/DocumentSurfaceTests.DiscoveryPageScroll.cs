using System.Net;
using AgentReview.Core;
using AgentReview.Core.Hotlist;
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
    private static ContentControl DiscoveryContentOf(ReviewWindow window) => window.FindControl<ContentControl>("DiscoveryContent")!;

    private static void AssertPageDoesntScroll(ReviewWindow window, string when)
    {
        var outer = PageScrollOf(window);
        Assert.AreEqual(outer.Viewport.Height, outer.Extent.Height, 1, $"The page doesn't scroll {when}.");
        Assert.AreEqual(0, outer.Offset.Y, 0.5, $"The page stays at its top {when}.");
    }

    /// <summary>The content fills what the page's header and rules leave, as it did before the page could scroll.</summary>
    private static void AssertContentFillsPage(ReviewWindow window)
    {
        var content = InWindow(DiscoveryContentOf(window), window);
        var layout = window.FindControl<DockPanel>("DiscoveryLayout")!;
        var bottom = layout.Children.Where(child => child != DiscoveryContentOf(window) && child.IsVisible && DockPanel.GetDock(child) == Dock.Bottom)
            .Select(child => InWindow(child, window).Top - child.Margin.Top).DefaultIfEmpty(InWindow(layout, window).Bottom).Min();
        Assert.AreEqual(bottom, content.Bottom, 1.5, $"The content at {content} reaches {bottom}.");
    }

    /// <summary>
    /// A point in the page's viewport over nothing that scrolls but the page, found by hit-testing the last rendered frame, or
    /// null when every part of the viewport is over a list, the rules or a text box.
    /// </summary>
    private static Point? PagePoint(ReviewWindow window)
    {
        var page = PageScrollOf(window);
        var viewport = InWindow(page, window);
        for (var y = viewport.Top + 2; y < viewport.Bottom - 2; y += 6)
            for (var x = viewport.Left + 2; x < viewport.Right - 2; x += 6)
                if (window.InputHitTest(new Point(x, y)) is Visual hit
                    && hit.GetSelfAndVisualAncestors().OfType<ScrollViewer>().FirstOrDefault() == page)
                    return new Point(x, y);
        return null;
    }

    /// <summary>
    /// Turns the wheel until <paramref name="target"/> is all shown, as someone would: over <paramref name="within"/> while the
    /// target is outside its viewport, and over a part of the page outside every list otherwise.
    /// </summary>
    /// <param name="down">Which way to go while the target isn't realized yet.</param>
    private static async Task WheelTo(ReviewWindow window, Func<Control?> target, ScrollViewer? within, bool down, string what)
    {
        var page = PageScrollOf(window);
        for (var notch = 0; notch < 400; notch++)
        {
            await IdleAsync(window);
            var control = target();
            if (control is not null && FullyShown(window, control))
                return;
            var viewport = InWindow(page, window);
            var shown = control is null ? (Rect?)null : InWindow(control, window);
            Point? point = null;
            bool direction;
            if (within is not null && (shown is not { } rect || !Inside(rect, InWindow(within, window))))
            {
                var inner = InWindow(within, window);
                var visible = viewport.Intersect(inner);
                direction = shown is { } at ? at.Top >= inner.Top : down;
                if (visible.Height > 4)
                    point = visible.Center;
                else
                    direction = inner.Center.Y > viewport.Center.Y;
            }
            else
            {
                direction = shown is { } at ? at.Top >= viewport.Top : down;
            }
            // A wheel hit-tests the last rendered frame.
            Pump();
            point ??= PagePoint(window)
                ?? throw new AssertFailedException($"No part of the page outside its lists is under the wheel at offset {page.Offset.Y}.");
            window.MouseWheel(point.Value, new Vector(0, direction ? -1 : 1));
        }
        Assert.Fail($"Turning the wheel never shows all of the {what}.");
    }

    [TestMethod]
    public Task TheWheelReachesEverythingOnTheSmallestPageWithoutMovingTheFocus() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueLongHotlist(api, 40);
        var (window, page, _) = HotlistWindow(api, otherRuleSets: 2);
        try
        {
            await MeasureCollapsedAtMinimum(window, page);
            await ExpandHotlistRules(window);
            var editor = window.HotlistEditorForTesting!;
            var field = HotlistBox(editor, editor.Drafts.Single(ruleSet => ruleSet.Key.Id == 901), "Eligibility team");
            await TypeQuery(window, "PR");
            var filter = FilterOf(window);
            filter.SelectionStart = 0;
            filter.SelectionEnd = 1;
            var hotlist = HotlistScrollOf(window);
            var inbox = InboxScrollOf(window);
            var rules = RulesScrollOf(window);
            var outer = PageScrollOf(window);

            await WheelTo(window, () => LastTitle(hotlist, "PR 40"), hotlist, down: true, "last hotlist title");
            await WheelTo(window, () => inbox.GetVisualDescendants().OfType<SelectableTextBlock>().LastOrDefault(text => text.Text == "PR 40"),
                inbox, down: true, "last inbox title");
            await WheelTo(window, () => RulesHeaderOf(window), null, down: true, "rules header");
            await WheelTo(window, () => field, rules, down: true, "eligibility team");
            await WheelTo(window, () => editor.SaveButton, rules, down: true, "Save button");
            Assert.IsTrue(outer.Offset.Y > 0, "The wheel moves the page.");
            Assert.IsTrue(rules.Offset.Y > 0, "The rules scrolled to Save.");

            await WheelTo(window, () => field, rules, down: false, "eligibility team, going back");
            await WheelTo(window, () => RulesHeaderOf(window), null, down: false, "rules header, going back");
            await WheelTo(window, () => inbox.GetVisualDescendants().OfType<SelectableTextBlock>().FirstOrDefault(text => text.Text == "PR 1"),
                inbox, down: false, "first inbox title");
            await WheelTo(window, () => LastTitle(hotlist, "PR 1"), hotlist, down: false, "first hotlist title");
            await WheelTo(window, () => FilterOf(window), null, down: false, "filter");

            Assert.AreSame(filter, FocusedIn(window), "The wheel doesn't move the focus.");
            Assert.AreEqual("PR", filter.Text);
            Assert.AreEqual(0, filter.SelectionStart);
            Assert.AreEqual(1, filter.SelectionEnd);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task FocusInsideTheRulesBringsThePageAlongInBothDirections() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueLongHotlist(api, 40);
        var (window, page, _) = HotlistWindow(api, otherRuleSets: 2);
        try
        {
            await MeasureCollapsedAtMinimum(window, page);
            await ExpandHotlistRules(window);
            var editor = window.HotlistEditorForTesting!;
            var draft = editor.Drafts.Single(ruleSet => ruleSet.Key.Id == 901);
            var field = HotlistBox(editor, draft, "Eligibility team");
            var rules = RulesScrollOf(window);
            var outer = PageScrollOf(window);
            // Save is only focusable once there's something to save.
            field.Text = "org/team";
            HotlistBox(editor, editor.Drafts[^1], "Eligibility team").Text = "org/edited";
            await IdleAsync(window);
            Assert.IsTrue(editor.SaveButton.IsEnabled);

            // Each target is reached with Tab from the stop before it and with Shift+Tab from the stop after it, starting with the
            // rules and the page scrolled the way the key moves, or the other way when the target is still in view there.
            async Task TabInto(Control target, bool forward, string what)
            {
                target.Focus();
                window.KeyPress(Key.Tab, forward ? RawInputModifiers.Shift : RawInputModifiers.None, PhysicalKey.Tab, null);
                await IdleAsync(window);
                Assert.AreNotSame(target, FocusedIn(window));
                async Task Place(bool atTop)
                {
                    rules.Offset = atTop ? default : new(0, rules.Extent.Height);
                    outer.Offset = atTop ? default : new(0, outer.Extent.Height);
                    await IdleAsync(window);
                }
                await Place(atTop: forward);
                if (FullyShown(window, target))
                    await Place(atTop: !forward);
                Assert.IsFalse(FullyShown(window, target),
                    $"The {what} starts out of view: at {InWindow(target, window)}, rules {rules.Offset.Y}/{rules.Extent.Height}, page {outer.Offset.Y}/{outer.Extent.Height}, page viewport {InWindow(outer, window)}.");

                window.KeyPress(Key.Tab, forward ? RawInputModifiers.None : RawInputModifiers.Shift, PhysicalKey.Tab, null);
                await IdleAsync(window);
                Assert.AreSame(target, FocusedIn(window), $"{(forward ? "Tab" : "Shift+Tab")} reaches the {what}.");
                AssertFullyShown(window, target, $"{what}, reached with {(forward ? "Tab" : "Shift+Tab")}");
            }

            foreach (var forward in new[] { true, false })
            {
                await TabInto(field, forward, "eligibility team");
                await TabInto(editor.SaveButton, forward, "Save button");
                await TabInto(HotlistNamed<Button>(editor, editor.Drafts[^1], "Remove rule set"), forward, "last Remove rule set");
            }

            // Typing, Home and End move the caret within the field, which stays shown and keeps the page still.
            await TabInto(field, forward: true, "eligibility team");
            var at = outer.Offset.Y;
            var rulesAt = rules.Offset.Y;
            window.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.End, null);
            window.KeyTextInput("-x");
            await IdleAsync(window);
            Assert.AreEqual("org/team-x", field.Text);
            Assert.AreEqual(field.Text!.Length, field.CaretIndex);
            window.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.Home, null);
            await IdleAsync(window);
            Assert.AreEqual(0, field.CaretIndex);
            window.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.End, null);
            await IdleAsync(window);
            Assert.AreEqual(field.Text!.Length, field.CaretIndex);
            Assert.AreEqual(at, outer.Offset.Y, 0.5, "The caret doesn't make the page jump.");
            Assert.AreEqual(rulesAt, rules.Offset.Y, 0.5, "The caret doesn't make the rules jump.");
            AssertFullyShown(window, field, "eligibility team after Home and End");
            Assert.AreSame(field, FocusedIn(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ARequestForSomethingGoneOrOnAnotherPageLeavesThePageAndFocusAlone() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueLongHotlist(api, 40);
        var database = SeedCatalog(new WorkspaceCatalog([], [new WorkspaceRecord(Guid.NewGuid(), "W", [])]));
        var store = HotlistRulesIn(database, others: 2);
        var window = new ReviewWindow(null, new TargetGitHub().Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time, discovery: [api.Provider(Time, rules: store), new TallDiscoveryProvider()],
            hotlistRules: store) { Width = 1000, Height = 900, LaunchTargetUri = _ => Task.FromResult(true) };
        window.Show();
        try
        {
            var page = Page(window, "Notifications");
            await MeasureCollapsedAtMinimum(window, page);
            await ExpandHotlistRules(window);
            var editor = window.HotlistEditorForTesting!;
            var field = HotlistBox(editor, editor.Drafts.Single(ruleSet => ruleSet.Key.Id == 901), "Eligibility team");
            var rules = RulesScrollOf(window);
            var outer = PageScrollOf(window);
            await AssertReachable(window, field, "eligibility team");
            field.Focus(NavigationMethod.Tab);
            field.CaretIndex = 3;
            await IdleAsync(window);
            var at = outer.Offset.Y;
            Assert.IsTrue(at > 0, "The page is scrolled to the field.");

            // The last rule set's Remove is asked for, then moved out of the page, though still in the window, before the page
            // would move to it.
            var last = editor.Drafts[^1];
            var remove = HotlistNamed<Button>(editor, last, "Remove rule set");
            rules.Offset = default;
            await IdleAsync(window);
            remove.BringIntoView();
            ((Panel)remove.GetVisualParent()!).Children.Remove(remove);
            window.FindControl<Grid>("ReviewPage")!.Children.Add(remove);
            await IdleAsync(window);
            Assert.AreEqual(at, outer.Offset.Y, 0.5, "A request for a control that left the page doesn't move the page.");
            Assert.AreSame(field, FocusedIn(window));
            Assert.AreEqual(3, field.CaretIndex);

            // A request on the notifications page doesn't move the page that replaces it, though that one scrolls, or take the
            // focus back.
            SelectDestination(window, TallDiscoveryProvider.PageName);
            await Page(window, TallDiscoveryProvider.PageName).CurrentLoad;
            await IdleAsync(window);
            Assert.IsTrue(outer.Extent.Height > outer.Viewport.Height + 1, "The page switched to scrolls.");
            Assert.AreEqual(0, outer.Offset.Y, 0.5, $"The page switched to starts at its top, not at {at} where the last was left.");
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            field.Focus(NavigationMethod.Tab);
            await IdleAsync(window);
            field.CaretIndex = 3;
            rules.Offset = default;
            outer.Offset = default;
            await IdleAsync(window);
            Assert.AreSame(field, FocusedIn(window));
            Assert.AreEqual(3, field.CaretIndex);
            HotlistNamed<Button>(editor, editor.Drafts[^2], "Remove rule set").BringIntoView();
            SelectDestination(window, TallDiscoveryProvider.PageName);
            await IdleAsync(window);
            Pump();
            await IdleAsync(window);
            Assert.AreEqual(0, outer.Offset.Y, 0.5, "The page switched to stays at its top.");
            Assert.IsFalse(field.IsEffectivelyVisible);
            Assert.AreNotSame(field, window.FocusManager!.GetFocusedElement(), "The old page's field doesn't take the focus back.");

            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            Assert.AreEqual("org/team", field.Text);
            // As before the page could scroll; hiding a text box collapses a selection, so only the caret is compared.
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("stays", DisplayName = "The page stays shown")]
    [DataRow("another page", DisplayName = "Another page is shown, then this one")]
    [DataRow("workspace", DisplayName = "A workspace is shown, then this page")]
    public Task ARequestFromAnEarlierShowingOfThePageDoesntMoveIt(string meanwhile) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueLongHotlist(api, 40);
        var (window, page, workspace, _) = HotlistAndTallWindow(api);
        try
        {
            await MeasureCollapsedAtMinimum(window, page);
            await ExpandHotlistRules(window);
            var editor = window.HotlistEditorForTesting!;
            var field = HotlistBox(editor, editor.Drafts.Single(ruleSet => ruleSet.Key.Id == 901), "Eligibility team");
            var rules = RulesScrollOf(window);
            var outer = PageScrollOf(window);
            field.Focus(NavigationMethod.Tab);
            field.CaretIndex = 3;
            Assert.AreSame(field, FocusedIn(window));
            Assert.AreEqual(3, field.CaretIndex);
            await IdleAsync(window);
            // Focusing brings the field into view; both scrollers then start at their tops.
            rules.Offset = default;
            outer.Offset = default;
            await SettleLayout(window);
            Assert.AreSame(field, FocusedIn(window));
            Assert.AreEqual(3, field.CaretIndex);
            var before = outer.Offset.Y;
            Assert.AreEqual(0, before, 0.5, $"The page starts at its top, not {before}.");
            Assert.IsFalse(FullyShown(window, editor.SaveButton), "Save starts out of view.");

            // The rules scroll to Save at once; the page only follows once this job yields.
            editor.SaveButton.BringIntoView();
            Assert.IsTrue(rules.Offset.Y > 0, "The rules handled the request.");
            Assert.AreEqual(0, outer.Offset.Y, 0.5, "The page hasn't moved yet.");
            QueueLongHotlist(api, 40);
            if (meanwhile == "another page")
            {
                SelectDestination(window, TallDiscoveryProvider.PageName);
                SelectDestination(window, "Notifications");
            }
            else if (meanwhile == "workspace")
            {
                SelectWorkspace(window, workspace.Id);
                SelectDestination(window, "Notifications");
            }
            if (meanwhile != "stays")
            {
                // Leaving the page takes the focus from the field, as it did before the page could scroll.
                Assert.AreNotSame(field, FocusedIn(window), "Leaving the page takes the focus from its field.");
                Assert.AreEqual(3, field.CaretIndex);
                Assert.AreEqual("org/team", field.Text);
            }
            await Settle(window, page);
            await SettleLayout(window);
            await SettleLayout(window);

            Assert.AreSame(field, HotlistBox(editor, editor.Drafts.Single(ruleSet => ruleSet.Key.Id == 901), "Eligibility team"),
                "The rules keep the same field.");
            Assert.AreEqual(3, field.CaretIndex);
            Assert.AreEqual("org/team", field.Text);
            if (meanwhile == "stays")
            {
                Assert.IsTrue(outer.Offset.Y > 0, "The page follows the rules to Save.");
                AssertFullyShown(window, editor.SaveButton, "Save");
                Assert.AreSame(field, FocusedIn(window), "The focus stays on the field.");
            }
            else
            {
                Assert.AreEqual(meanwhile == "workspace" ? before : 0, outer.Offset.Y, 0.5,
                    "A request from the page's earlier showing doesn't move it.");
                Assert.AreNotSame(field, FocusedIn(window), "The request doesn't give the field the focus back.");
            }
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ARequestThePageHandlesItselfMovesItOnce() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueLongHotlist(api, 40);
        var (window, page, _) = HotlistWindow(api, otherRuleSets: 2);
        try
        {
            await MeasureCollapsedAtMinimum(window, page);
            await ExpandHotlistRules(window);
            var outer = PageScrollOf(window);
            // The inbox's own scroller sits directly on the page, so the page's presenter handles a request for it.
            var inbox = InboxScrollOf(window);
            outer.Offset = new(0, outer.Extent.Height);
            await IdleAsync(window);
            Assert.IsFalse(FullyShown(window, inbox), "The inbox starts above the page's viewport.");

            inbox.BringIntoView();
            var landed = outer.Offset.Y;
            Assert.IsTrue(landed < outer.Extent.Height - outer.Viewport.Height - 1, "The page moves to the inbox at once.");
            // Scrolling on before the request would have settled isn't undone by the request coming round a second time.
            outer.Offset = new(0, outer.Extent.Height);
            var end = outer.Offset.Y;
            await IdleAsync(window);
            Pump();
            await IdleAsync(window);
            Assert.AreEqual(end, outer.Offset.Y, 0.5, "The page's own request moves it only once.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    /// <summary>The page's minimum less the filter above the lists, which the lists keep whatever the filter's height.</summary>
    private static double ListsAllowance(ReviewWindow window)
    {
        var filter = PageRow(window, 0);
        return ((Control)DiscoveryContentOf(window).Content!).MinHeight - filter.Bounds.Height - filter.Margin.Bottom;
    }

    private static async Task SettleLayout(ReviewWindow window)
    {
        for (var pass = 0; pass < 3; pass++)
        {
            Pump();
            await IdleAsync(window);
        }
    }

    [TestMethod]
    [DataRow(true, true, DisplayName = "Saving the rules with a query error")]
    [DataRow(false, true, DisplayName = "Refreshing with a query error")]
    [DataRow(false, false, DisplayName = "Refreshing with a query that keeps the filter's size")]
    public Task AReloadLeavesThePageWhereItWas(bool saving, bool error) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueLongHotlist(api, 40);
        var (window, page, _) = HotlistWindow(api, otherRuleSets: 2);
        try
        {
            await MeasureCollapsedAtMinimum(window, page);
            // Wider than the minimum, so the page can narrow after the reload.
            window.Width = 900;
            await IdleAsync(window);
            var outer = PageScrollOf(window);
            var editor = window.HotlistEditorForTesting!;
            var filterHeight = PageRow(window, 0).Bounds.Height;
            // A long error wraps, so the filter's height follows the page's width; "PR" leaves the filter as it was.
            await TypeQuery(window, error ? "reason:" + new string('q', 160) : "PR");
            Assert.AreEqual(error, PageRow(window, 0).Bounds.Height > filterHeight + 16, "The query's error shows only for the invalid query.");
            if (saving || !error)
                await ExpandHotlistRules(window);
            if (saving)
            {
                await TabTo(window, HotlistBox(editor, editor.Drafts.Single(ruleSet => ruleSet.Key.Id == 901), "Eligibility team"));
                window.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.End, null);
                window.KeyTextInput("x");
                await IdleAsync(window);
                await TabTo(window, editor.SaveButton);
            }
            else
            {
                outer.Offset = new(0, outer.Extent.Height);
                await IdleAsync(window);
            }
            await SettleLayout(window);
            var at = outer.Offset.Y;
            Assert.IsTrue(at > 0, "The page is scrolled before the reload.");
            var filter = FilterOf(window);
            var allowance = ListsAllowance(window);
            Assert.IsTrue(allowance > 0);

            // Every layout pass of the reload, including the one that first lays out the new content.
            var lowest = at;
            void Watch(object? sender, EventArgs args) => lowest = Math.Min(lowest, outer.Offset.Y);
            window.LayoutUpdated += Watch;
            outer.ScrollChanged += Watch;
            QueueLongHotlist(api, saving ? 40 : 41);
            if (saving)
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            else
                page.Refresh();
            await Settle(window, page);
            await SettleLayout(window);
            window.LayoutUpdated -= Watch;
            outer.ScrollChanged -= Watch;
            Assert.AreNotSame(filter, FilterOf(window), "The reload replaced the page's content.");
            Assert.AreEqual(at, lowest, 1, "The page never moves up while its content is replaced.");
            Assert.AreEqual(at, outer.Offset.Y, 1, "The reload leaves the page where it was.");
            if (saving)
            {
                Assert.AreEqual("Saved.", editor.Status.Text);
                AssertFullyShown(window, editor.SaveButton, "Save button after saving");
            }

            // The new content's own measurement follows its filter through a narrower and then a wider page.
            foreach (var width in new[] { 780.0, 1100.0 })
            {
                var before = PageRow(window, 0).Bounds.Height;
                window.Width = width;
                await SettleLayout(window);
                if (error)
                    Assert.AreNotEqual(before, PageRow(window, 0).Bounds.Height, $"The error wraps differently at {width}.");
                Assert.AreEqual(allowance, ListsAllowance(window), 0.5, $"The lists keep their room under the filter at {width}.");
                Assert.IsTrue(DiscoveryContentOf(window).Bounds.Height >= ((Control)DiscoveryContentOf(window).Content!).MinHeight - 0.5);
                var hotlist = HotlistScrollOf(window);
                Assert.IsTrue(hotlist.Viewport.Height > 0 && hotlist.Viewport.Height < hotlist.Extent.Height, $"The hotlist is bounded at {width}.");
            }
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AReloadStartsAtTheMinimumMeasuredForItsAccountAndQuery() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueLongHotlist(api, 40);
        var (window, page, _) = HotlistWindow(api, otherRuleSets: 2);
        try
        {
            await MeasureCollapsedAtMinimum(window, page);
            var unfiltered = ((Control)DiscoveryContentOf(window).Content!).MinHeight;
            // "PR" leaves the filter's size as it was, so only the query tells the measurement apart.
            await TypeQuery(window, "PR");
            await SettleLayout(window);
            var measured = ((Control)DiscoveryContentOf(window).Content!).MinHeight;
            Assert.AreEqual(unfiltered, measured, 0.5);
            var seeded = new List<(long Epoch, double MinHeight)>();
            DiscoveryContentOf(window).PropertyChanged += (_, args) =>
            {
                if (args.Property == ContentControl.ContentProperty && args.NewValue is Control content)
                    seeded.Add((window.AccountEpochForTesting, content.MinHeight));
            };

            // The same account and query start where the last content was measured.
            QueueLongHotlist(api, 41);
            page.Refresh();
            await Settle(window, page);
            Assert.AreEqual(measured, seeded.Single().MinHeight, 0.5, "A reload with the query typed since starts at its minimum.");

            // A reload published after the query changes, before the filter has been laid out for it, doesn't start at the
            // last query's minimum. Only jobs above layout's priority run until the reload is published, so it's built first.
            var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var prs42 = string.Join(',', Enumerable.Range(1, 42).Select(number => $"\"p{number}\":{HotlistPr(number)}"));
            QueueHotlistLoad(api, () => held.Task, HotlistThreads(42, 1));
            api.On(FakeNotificationsApi.GraphQL, () => Task.FromResult(HotlistAnswer(prs42)));
            var asked = api.Sent.Count(url => url == FakeNotificationsApi.GraphQL);
            page.Refresh();
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.GraphQL) == asked + 1, window);
            var filter = FilterOf(window);
            var laidOut = false;
            var laidOutWhenSeeded = true;
            filter.LayoutUpdated += (_, _) => laidOut = true;
            DiscoveryContentOf(window).PropertyChanged += (_, args) =>
            {
                if (args.Property == ContentControl.ContentProperty)
                    laidOutWhenSeeded = laidOut;
            };
            // A valid query, so the 42nd thread changes the rows shown and the content is built again; it's no taller than
            // "PR", so only the query tells the measurements apart.
            filter.Text = "PR 4";
            held.SetResult(HotlistAnswer(prs42));
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (seeded.Count < 2 && waited.Elapsed < TimeSpan.FromSeconds(10))
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs(Avalonia.Threading.DispatcherPriority.Normal);
                Thread.Sleep(1);
            }
            Assert.AreEqual(2, seeded.Count, $"The reload is published: {page.State} {page.Error}.");
            Assert.IsFalse(laidOutWhenSeeded, "The reload was built before the filter was laid out for the new query.");
            Assert.AreEqual(0, seeded[1].MinHeight, "A reload for a query not yet measured doesn't start at another query's minimum.");
            await Settle(window, page);
            await SettleLayout(window);
            Assert.AreNotSame(filter, FilterOf(window), "The reload replaced the page's content.");
            Assert.AreEqual(measured, ((Control)DiscoveryContentOf(window).Content!).MinHeight, 0.5, "Its own measurement sets its minimum.");

            // Once laid out, the query it was measured for seeds the next reload.
            QueueLongHotlist(api, 40);
            page.Refresh();
            await Settle(window, page);
            Assert.AreEqual(3, seeded.Count);
            Assert.AreEqual(measured, seeded[2].MinHeight, 0.5, "A reload with the measured query starts at its minimum.");

            // Another account's first content hasn't been measured, though it has the same (empty) query.
            await TypeQuery(window, "");
            await SettleLayout(window);
            var epoch = window.AccountEpochForTesting;
            const string other = """{"id":2,"login":"other"}""";
            var prs = string.Join(',', Enumerable.Range(1, 40).Select(number => $"\"p{number}\":{HotlistPr(number)}"));
            for (var load = 0; load < 2; load++)
            {
                QueueHotlistLoad(api, () => Task.FromResult(HotlistAnswer(prs)), HotlistThreads(40, 1), other);
                api.On(FakeNotificationsApi.GraphQL, () => Task.FromResult(HotlistAnswer(prs)));
            }
            page.Refresh();
            await WaitFor(() => window.AccountEpochForTesting == epoch + 1, window);
            await Settle(window, page);
            await SettleLayout(window);
            Assert.AreEqual("", FilterOf(window).Text ?? "");
            Assert.AreEqual(0, seeded.First(seed => seed.Epoch == epoch + 1).MinHeight, "Another account's page doesn't start at the last one's minimum.");
            Assert.AreEqual(unfiltered, ((Control)DiscoveryContentOf(window).Content!).MinHeight, 0.5, "Its own measurement sets its minimum.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    /// <summary>The notifications page with the rules saved in <c>Rules</c>, and the tall page beside it.</summary>
    private (ReviewWindow Window, DiscoveryDestination Page, WorkspaceRecord Workspace, HotlistRulesStore Rules) HotlistAndTallWindow(
        FakeNotificationsApi api)
    {
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "W", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [workspace]));
        var rules = HotlistRulesIn(database, others: 2);
        var window = new ReviewWindow(null, new TargetGitHub().Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time, discovery: [api.Provider(Time, rules: rules), new TallDiscoveryProvider()],
            hotlistRules: rules) { Width = 1000, Height = 900, LaunchTargetUri = _ => Task.FromResult(true) };
        window.Show();
        return (window, Page(window, "Notifications"), workspace, rules);
    }

    [TestMethod]
    public Task ComingBackToAPageKeepsItsPlaceAndAnotherPageStartsAtItsTop() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        // Pull requests 3 to 42, so pull request 42 is one the gh fake can open.
        QueueLongHotlist(api, 40, first: 3);
        var (window, page, workspace, _) = HotlistAndTallWindow(api);
        try
        {
            await MeasureCollapsedAtMinimum(window, page);
            await ExpandHotlistRules(window);
            var outer = PageScrollOf(window);
            var inbox = InboxScrollOf(window);
            // The page is scrolled down to the inbox, which only realizes rows where the page shows it.
            outer.Offset = new(0, InWindow(inbox, window).Top - InWindow(outer, window).Top);
            inbox.Offset = new(0, inbox.Extent.Height / 2);
            await SettleLayout(window);
            Assert.IsTrue(outer.Offset.Y > 0 && inbox.Offset.Y > 0, "The page and the inbox are both scrolled.");
            AssertFullyShown(window, inbox, "inbox");

            // The title of the inbox's first row showing in its viewport, and where the window shows it.
            (string? Title, double Top) Shown()
            {
                var viewport = InWindow(InboxScrollOf(window), window);
                var title = InboxScrollOf(window).GetVisualDescendants().OfType<SelectableTextBlock>()
                    .First(text => text.IsEffectivelyVisible && text.Text?.StartsWith("PR ", StringComparison.Ordinal) == true
                        && InWindow(text, window).Intersects(viewport));
                return (title.Text, InWindow(title, window).Top);
            }
            var outerAt = outer.Offset.Y;
            var inboxAt = inbox.Offset.Y;
            var rowAt = Shown();
            async Task AssertKept(string after)
            {
                await Settle(window, page);
                await SettleLayout(window);
                Assert.AreEqual(outerAt, outer.Offset.Y, 0.5, $"The page keeps its place {after}.");
                Assert.AreSame(inbox, InboxScrollOf(window), $"The inbox is the same one {after}.");
                Assert.AreEqual(inboxAt, inbox.Offset.Y, 0.5, $"The inbox keeps its place {after}.");
                var row = Shown();
                Assert.AreEqual(rowAt.Title, row.Title, $"The same notification is shown {after}.");
                Assert.AreEqual(rowAt.Top, row.Top, 0.5, $"The notification stays where it was {after}.");
            }

            QueueLongHotlist(api, 40, first: 3);
            SelectWorkspace(window, workspace.Id);
            await IdleAsync(window);
            Assert.AreEqual("W", ShownWorkspace(window));
            SelectDestination(window, "Notifications");
            await AssertKept("after a workspace is shown and the page chosen again");

            QueueLongHotlist(api, 40, first: 3);
            var open = HotlistSectionOf(window)!.GetVisualDescendants().OfType<Button>()
                .First(button => AutomationProperties.GetName(button) == "Open PR 42");
            open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => TargetViewShown(window), window);
            await IdleAsync(window);
            ClickShownDestination(window);
            await WaitFor(() => !TargetViewShown(window), window);
            await AssertKept("after an item is opened from it and left");

            SelectDestination(window, TallDiscoveryProvider.PageName);
            await Page(window, TallDiscoveryProvider.PageName).CurrentLoad;
            await SettleLayout(window);
            Assert.IsTrue(outer.Extent.Height > outer.Viewport.Height + 1, "The other page scrolls too.");
            Assert.AreEqual(0, outer.Offset.Y, 0.5, "Another page starts at its top.");
            outer.Offset = new(0, 200);
            await SettleLayout(window);
            SelectWorkspace(window, workspace.Id);
            await IdleAsync(window);
            SelectDestination(window, TallDiscoveryProvider.PageName);
            await SettleLayout(window);
            Assert.AreEqual(200, outer.Offset.Y, 0.5, "That page keeps its own place after a workspace is shown.");

            QueueLongHotlist(api, 40, first: 3);
            SelectDestination(window, "Notifications");
            await Settle(window, page);
            await SettleLayout(window);
            Assert.AreEqual(0, outer.Offset.Y, 0.5, "Switching back from another page starts at the top.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("title")]
    [DataRow("field")]
    [DataRow("top")]
    [DataRow("normal")]
    public Task APollInFlightLeavesWhatsShownStill(string where) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueLongHotlist(api, 40);
        var (window, page, _) = HotlistWindow(api, otherRuleSets: 2);
        try
        {
            if (where == "normal")
                await ShowNotifications(window, page);
            else
                await MeasureCollapsedAtMinimum(window, page);
            await ExpandHotlistRules(window);
            var outer = PageScrollOf(window);
            var editor = window.HotlistEditorForTesting!;
            var field = HotlistBox(editor, editor.Drafts.Single(ruleSet => ruleSet.Key.Id == 901), "Eligibility team");
            var message = window.FindControl<SelectableTextBlock>("DiscoveryMessage")!;
            Control? watched = null;
            switch (where)
            {
                case "title":
                    outer.Offset = new(0, 40);
                    await SettleLayout(window);
                    watched = HotlistScrollOf(window).GetVisualDescendants().OfType<SelectableTextBlock>()
                        .FirstOrDefault(text => text.Text?.StartsWith("PR ") == true && FullyShown(window, text));
                    Assert.IsNotNull(watched, "A hotlist title shows with the page scrolled.");
                    break;
                case "field":
                    await TabTo(window, field);
                    watched = field;
                    break;
                case "normal":
                    AssertPageDoesntScroll(window, "before the poll");
                    break;
            }
            await SettleLayout(window);
            var offset = outer.Offset.Y;
            Assert.AreEqual(where is "title" or "field", offset > 0, "The page is scrolled only where it should be.");
            var before = watched is null ? default : InWindow(watched, window);

            void AssertStill(string when)
            {
                if (watched is not null)
                {
                    Assert.AreEqual(before.Top, InWindow(watched, window).Top, 0.5, $"What's shown doesn't move {when}.");
                    AssertFullyShown(window, watched, $"{where} {when}");
                }
                else if (where == "normal")
                    AssertPageDoesntScroll(window, when);
                else
                    Assert.AreEqual(0, outer.Offset.Y, 0.5, $"The page stays at its top {when}.");
            }

            // The page's own poll, held while the refresh shows its message.
            var prs = string.Join(',', Enumerable.Range(1, 40).Select(number => $"\"p{number}\":{HotlistPr(number)}"));
            var held = HoldHotlistLoad(api, HotlistThreads(40, 1));
            api.On(FakeNotificationsApi.GraphQL, () => Task.FromResult(HotlistAnswer(prs)));
            var asked = api.Sent.Count(url => url == FakeNotificationsApi.GraphQL);
            Time.Advance(TimeSpan.FromSeconds(60));
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.GraphQL) == asked + 1, window);
            await SettleLayout(window);
            Assert.AreEqual(DiscoveryState.Refreshing, page.State);
            Assert.IsTrue(message.IsVisible, "The page says it's refreshing.");
            AssertStill("while the page refreshes");
            if (where is "top" or "normal")
                AssertFullyShown(window, message, "refreshing message");
            if (where == "field")
                Assert.AreSame(field, FocusedIn(window));

            held.SetResult(HotlistAnswer(prs));
            await Settle(window, page);
            await SettleLayout(window);
            Assert.AreEqual(DiscoveryState.Populated, page.State);
            Assert.IsFalse(message.IsVisible);
            AssertStill("once the refresh ends");
            Assert.AreEqual(offset, outer.Offset.Y, 0.5, "The page ends where it was.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
    [TestMethod]
    public Task AQueryErrorKeepsTheHotlistItsRoomAndSettlesThroughResizes() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueLongHotlist(api, 40);
        var (window, page, _) = HotlistWindow(api, otherRuleSets: 2);
        try
        {
            var baseline = await MeasureCollapsedAtMinimum(window, page);
            var filterHeight = PageRow(window, 0).Bounds.Height;
            var outer = PageScrollOf(window);
            var hotlist = HotlistScrollOf(window);
            SelectableTextBlock Error() => PageRow(window, 0).GetVisualDescendants().OfType<SelectableTextBlock>()
                .Single(text => text.IsVisible && text.Text == NotificationQuery.Parse(FilterOf(window).Text ?? "").Error);
            void AssertHotlistKeepsItsRoom(string when)
            {
                Assert.IsFalse(PageRow(window, 2).IsVisible, $"An invalid query hides the inbox {when}.");
                Assert.IsTrue(hotlist.Viewport.Height >= baseline.Hotlist - 1,
                    $"The hotlist keeps {hotlist.Viewport.Height} of {baseline.Hotlist} {when}.");
                Assert.IsTrue(hotlist.Viewport.Height < hotlist.Extent.Height, $"The hotlist is bounded {when}.");
                Assert.IsTrue(outer.Extent.Height > outer.Viewport.Height + 1, $"The page scrolls instead {when}.");
            }

            await TypeQuery(window, "is:saved");
            Assert.IsTrue(PageRow(window, 0).Bounds.Height > filterHeight + 16, "The error makes the filter taller.");
            AssertHotlistKeepsItsRoom("with a short error");
            await AssertReachable(window, Error(), "short query error");

            // A long error wraps, and the expanded rules make the page scroll, through a resize and back.
            outer.Offset = default;
            await IdleAsync(window);
            await TypeQuery(window, "reason:" + new string('q', 160));
            await ExpandHotlistRules(window);
            var editor = window.HotlistEditorForTesting!;
            var field = HotlistBox(editor, editor.Drafts.Single(ruleSet => ruleSet.Key.Id == 901), "Eligibility team");
            Assert.IsTrue(Error().Bounds.Height > 40, $"The error wraps: {Error().Bounds.Height}.");
            window.Height = 700;
            await IdleAsync(window);
            window.Height = window.MinHeight;
            await IdleAsync(window);
            (double, double, double, double, double) Measure() => (DiscoveryContentOf(window).Bounds.Height, PageRow(window, 0).Bounds.Height,
                outer.Extent.Height, hotlist.Viewport.Height, DiscoveryContentOf(window).Bounds.Width);
            var settled = Measure();
            for (var pass = 0; pass < 3; pass++)
            {
                Pump();
                await IdleAsync(window);
                Assert.AreEqual(settled, Measure(), $"The layout is settled at pass {pass}.");
            }
            AssertHotlistKeepsItsRoom("with a long error and the rules expanded");
            await WheelTo(window, () => LastTitle(hotlist, "PR 40"), hotlist, down: true, "last hotlist title");
            await WheelTo(window, () => field, RulesScrollOf(window), down: true, "eligibility team");
            await WheelTo(window, () => editor.SaveButton, RulesScrollOf(window), down: true, "Save button");
            await WheelTo(window, Error, null, down: false, "long query error");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task InsertionsDontKeepTheNotificationsMinimum() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = [.. Enumerable.Range(1, 100).Select(id => Pr(id, s_inserter, Roslyn(id), hoursAgo: id))];
        var api = new FakeNotificationsApi();
        api.Load(null, [.. Enumerable.Range(1, 40).Select(id => FakeNotificationsApi.Thread(id.ToString(System.Globalization.CultureInfo.InvariantCulture), title: $"PR {id}"))]);
        var opened = await OpenInsertions(ado, width: 780, height: 480, notifications: api.Provider(Time));
        var window = opened.Window;
        try
        {
            Assert.AreEqual(new Size(780, 480), window.ClientSize);
            ScrollViewer List() => DiscoveryContentOf(window).GetVisualDescendants().OfType<ScrollViewer>()
                .Single(scroll => scroll.Content is ItemsControl and not ComboBox);
            void AssertInsertions(string when)
            {
                AssertPageDoesntScroll(window, when);
                AssertContentFillsPage(window);
                var list = List();
                Assert.IsTrue(list.Viewport.Height > 0 && list.Viewport.Height < list.Extent.Height, $"The list is bounded {when}.");
                Assert.IsTrue(list.GetVisualDescendants().OfType<ItemsControl>().First().GetRealizedContainers().Count() < 100,
                    $"The list realizes only what it shows {when}.");
            }
            AssertInsertions("at the smallest size");

            var notifications = Page(window, "Notifications");
            SelectDestination(window, "Notifications");
            await notifications.CurrentLoad;
            await IdleAsync(window);
            await TypeQuery(window, "is:saved");
            await IdleAsync(window);
            Assert.IsTrue(PageScrollOf(window).Extent.Height > PageScrollOf(window).Viewport.Height + 1,
                "The notifications' minimum makes the smallest page scroll.");

            SelectDestination(window, opened.Provider.Name);
            await IdleAsync(window);
            AssertInsertions("after notifications with a query error");

            window.Width = 1000;
            window.Height = 900;
            await IdleAsync(window);
            AssertInsertions("at a normal size");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task TheShippedPagesFitTheWindowAndDontKeepTheNotificationsMinimum() => s_session.Dispatch(async Task<bool> () =>
    {
        async Task AssertFits(ReviewWindow window, string page, string message, string when)
        {
            SelectDestination(window, page);
            await Page(window, page).CurrentLoad;
            await SettleLayout(window);
            var outer = PageScrollOf(window);
            Assert.AreEqual(Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, outer.HorizontalScrollBarVisibility);
            AssertPageDoesntScroll(window, $"on {page} {when}");
            AssertContentFillsPage(window);
            var content = (Control)DiscoveryContentOf(window).Content!;
            Assert.AreEqual(0, content.MinHeight, $"{page} asks for no height of its own {when}.");
            var text = DiscoveryContentOf(window).GetVisualDescendants().OfType<SelectableTextBlock>().Single();
            Assert.AreEqual(message, text.Text);
            AssertFullyShown(window, text, $"{page} message {when}");
        }

        // The pages the app ships with when no provider is configured.
        var window = new ReviewWindow(null, new TargetGitHub().Service(), new WorkspaceCatalogStore(SeedCatalog(WorkspaceCatalog.Empty)),
            sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 780, Height = 480 };
        window.Show();
        try
        {
            await IdleAsync(window);
            Assert.AreEqual(new Size(780, 480), window.ClientSize);
            foreach (var size in new[] { "at the smallest size", "at a normal size" })
            {
                if (size == "at a normal size")
                {
                    window.Width = 1000;
                    window.Height = 900;
                }
                await AssertFits(window, "Notifications", "Notifications will appear here.", size);
                await AssertFits(window, "Insertions and flows", "Insertions and flows will appear here.", size);
                await AssertFits(window, "Notifications", "Notifications will appear here.", $"{size}, chosen again");
            }
        }
        finally
        {
            await CloseAsync(window);
        }

        // The shipped placeholder after notifications whose query error makes the smallest page scroll.
        var api = new FakeNotificationsApi();
        api.Load(null, [.. Enumerable.Range(1, 40).Select(id => FakeNotificationsApi.Thread(id.ToString(System.Globalization.CultureInfo.InvariantCulture), title: $"PR {id}"))]);
        window = new ReviewWindow(null, new TargetGitHub().Service(), new WorkspaceCatalogStore(SeedCatalog(WorkspaceCatalog.Empty)),
            sessions: Sessions, watchers: Watches.Service, time: Time,
            discovery: [api.Provider(Time), new TallDiscoveryProvider(), PlaceholderDiscoveryProvider.Insertions])
        { Width = 780, Height = 480 };
        window.Show();
        try
        {
            var notifications = Page(window, "Notifications");
            await notifications.CurrentLoad;
            await IdleAsync(window);
            await TypeQuery(window, "is:saved");
            await SettleLayout(window);
            Assert.IsTrue(PageScrollOf(window).Extent.Height > PageScrollOf(window).Viewport.Height + 1,
                "The notifications' minimum makes the smallest page scroll.");
            await AssertFits(window, "Insertions and flows", "Insertions and flows will appear here.", "after notifications with a query error");

            // Nothing docked beside the content changes between these two, so only the content tells the page its height.
            SelectDestination(window, TallDiscoveryProvider.PageName);
            await Page(window, TallDiscoveryProvider.PageName).CurrentLoad;
            await SettleLayout(window);
            Assert.IsTrue(PageScrollOf(window).Extent.Height > PageScrollOf(window).Viewport.Height + 1, "The tall page scrolls.");
            await AssertFits(window, "Insertions and flows", "Insertions and flows will appear here.", "after a page that scrolls");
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
    public Task AStaleBannerLeavesEverythingReachable(bool expanded) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueLongHotlist(api, 40);
        var (window, page, _) = HotlistWindow(api, otherRuleSets: 2);
        try
        {
            var baseline = await MeasureCollapsedAtMinimum(window, page);
            void FailNextRefresh()
            {
                api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":1,"login":"octo"}"""));
                api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":1,"login":"octo"}"""));
                api.On(FakeNotificationsApi.Page(1), () => new HttpResponseMessage(HttpStatusCode.BadGateway));
            }
            FailNextRefresh();
            page.Refresh();
            await Settle(window, page);
            Assert.AreEqual(DiscoveryState.Stale, page.State);
            var banner = window.FindControl<SelectableTextBlock>("DiscoveryErrorText")!;
            var retry = window.FindControl<Button>("DiscoveryRetry")!;
            Assert.IsTrue(banner.IsEffectivelyVisible && retry.IsEffectivelyVisible);
            Assert.IsTrue(HotlistTexts(window).Contains("PR 40"), "The earlier hotlist stays.");
            Assert.AreEqual(40, InboxScrollOf(window).GetVisualDescendants().OfType<ItemsControl>().First().ItemCount, "The earlier inbox stays.");
            Assert.IsTrue(HotlistScrollOf(window).Viewport.Height >= baseline.Hotlist - 1
                && InboxScrollOf(window).Viewport.Height >= baseline.Inbox - 1, "The banner doesn't take the lists' room.");
            Assert.IsTrue(InboxScrollOf(window).GetVisualDescendants().OfType<ItemsControl>().First().GetRealizedContainers().Count() < 40);

            var editor = window.HotlistEditorForTesting!;
            var field = HotlistBox(editor, editor.Drafts.Single(ruleSet => ruleSet.Key.Id == 901), "Eligibility team");
            if (expanded)
                await ExpandHotlistRules(window);

            await WheelTo(window, () => LastTitle(HotlistScrollOf(window), "PR 40"), HotlistScrollOf(window), down: true, "last hotlist title");
            await WheelTo(window, () => InboxScrollOf(window).GetVisualDescendants().OfType<SelectableTextBlock>().LastOrDefault(text => text.Text == "PR 40"),
                InboxScrollOf(window), down: true, "last inbox title");
            if (expanded)
            {
                await WheelTo(window, () => field, RulesScrollOf(window), down: true, "eligibility team");
                await WheelTo(window, () => editor.SaveButton, RulesScrollOf(window), down: true, "Save button");
            }
            await WheelTo(window, () => banner, null, down: false, "error banner");
            await WheelTo(window, () => retry, null, down: false, "Retry");

            PageScrollOf(window).Offset = default;
            await IdleAsync(window);
            await TypeQuery(window, "");
            if (expanded)
            {
                await TabTo(window, field);
                window.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.End, null);
                window.KeyTextInput("x");
                await IdleAsync(window);
                await TabTo(window, editor.SaveButton);
            }
            await TabTo(window, retry, back: true);
            FailNextRefresh();
            var before = page.CurrentLoad;
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Assert.AreNotSame(before, page.CurrentLoad, "Enter on Retry refreshes.");
            await Settle(window, page);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("")]
    [DataRow("is:saved")]
    public Task ANormalSizedPageNeverScrolls(string query) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueLongHotlist(api, 40);
        var (window, page, _) = HotlistWindow(api, otherRuleSets: 2);
        try
        {
            await ShowNotifications(window, page);
            await TypeQuery(window, query);
            await IdleAsync(window);
            // An invalid query hides the inbox, so only the hotlist's share of the page applies then.
            void AssertShares()
            {
                if (query.Length == 0)
                    AssertBudget(window);
                else
                {
                    Assert.IsFalse(PageRow(window, 2).IsVisible, "An invalid query hides the inbox.");
                    Assert.IsTrue(HotlistSectionOf(window)!.Bounds.Height <= Remaining(window) / 2 + 1);
                }
            }
            AssertPageDoesntScroll(window, "collapsed");
            AssertContentFillsPage(window);
            AssertShares();

            await ExpandHotlistRules(window);
            AssertPageDoesntScroll(window, "expanded");
            AssertContentFillsPage(window);
            AssertShares();

            var editor = window.HotlistEditorForTesting!;
            var field = HotlistBox(editor, editor.Drafts.Single(ruleSet => ruleSet.Key.Id == 901), "Eligibility team");
            await TabTo(window, field);
            window.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.End, null);
            window.KeyTextInput("x");
            await IdleAsync(window);
            Assert.AreEqual("org/teamx", field.Text, "Typing reaches the field.");
            AssertPageDoesntScroll(window, "while typing");
            await TabTo(window, editor.SaveButton);
            AssertPageDoesntScroll(window, "as focus moves through the rules");
            await WheelTo(window, () => editor.SaveButton, RulesScrollOf(window), down: true, "Save button");
            AssertPageDoesntScroll(window, "as the wheel turns");
            Assert.AreSame(editor.SaveButton, FocusedIn(window), "The wheel doesn't move the focus.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    /// <summary>A page whose content needs more height than a short window has, so the page scrolls.</summary>
    private sealed class TallDiscoveryProvider : DiscoveryProvider<PlaceholderSnapshot>
    {
        internal const string PageName = "Tall";

        public override string Kind => "tall";
        public override string Name => PageName;
        public override string Icon => "T";

        public override Task<DiscoveryResult> LoadAsync(DiscoveryContext context, CancellationToken cancellationToken) =>
            Task.FromResult<DiscoveryResult>(new DiscoveryResult.Loaded(new PlaceholderSnapshot("")));

        protected override Control CreateContent(PlaceholderSnapshot snapshot, IDiscoveryHost host) => new Border { MinHeight = 1000 };
    }}
