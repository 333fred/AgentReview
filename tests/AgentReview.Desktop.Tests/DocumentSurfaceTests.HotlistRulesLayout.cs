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

    private static SelectableTextBlock LastTitle(ScrollViewer scroll, string title) =>
        scroll.GetVisualDescendants().OfType<SelectableTextBlock>().Last(text => text.Text == title);

    private static bool Inside(Rect inner, Rect outer) =>
        inner.Top >= outer.Top - 1 && inner.Bottom <= outer.Bottom + 1;

    /// <summary>
    /// Whether all of <paramref name="control"/> is laid out where it can be seen: in the window, in the page's viewport, and
    /// in the viewport of every scroller it's inside. Something taller than the room those leave is shown as much as it can be
    /// when it fills that room.
    /// </summary>
    private static bool FullyShown(ReviewWindow window, Control control)
    {
        if (!control.IsEffectivelyVisible || control.Bounds.Height <= 0)
            return false;
        var shown = InWindow(control, window);
        var ports = control.GetVisualAncestors().OfType<ScrollViewer>().Select(scroll => InWindow(scroll, window)).ToArray();
        var top = ports.Select(port => port.Top).Append(0).Max();
        var bottom = ports.Select(port => port.Bottom).Append(window.ClientSize.Height).Min();
        // Scrollers that don't overlap leave no room, and nothing outside the room that's left is shown.
        if (bottom <= top || shown.Bottom <= top || shown.Top >= bottom)
            return false;
        return shown.Top >= top - 1 && shown.Bottom <= bottom + 1
            || shown.Height > bottom - top && shown.Top <= top + 1 && shown.Bottom >= bottom - 1;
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

    /// <summary>The room each view's list has at the smallest size the app allows.</summary>
    private sealed record SmallBaseline(double Content, double Hotlist, double Inbox);

    /// <summary>Shows the page at the smallest size, then measures the list in each view, leaving the inbox shown.</summary>
    private static async Task<SmallBaseline> MeasureAtMinimum(ReviewWindow window, DiscoveryDestination page)
    {
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        await ShowNotifications(window, page);
        await IdleAsync(window);
        Assert.AreEqual(new Size(780, 480), window.ClientSize, "The test runs at the window's minimum size.");
        Assert.AreEqual(40, ShownHotlist(window)!.GetVisualDescendants().OfType<SelectableTextBlock>().Count(text => text.Text?.StartsWith("PR ") == true),
            "The hotlist loaded.");
        await IdleAsync(window);
        var hotlist = HotlistScrollOf(window).Viewport.Height;
        Assert.AreEqual(40, InboxScrollOf(window).GetVisualDescendants().OfType<ItemsControl>().First().ItemCount, "The inbox loaded.");
        await IdleAsync(window);
        var baseline = new SmallBaseline(window.FindControl<ContentControl>("DiscoveryContent")!.Bounds.Height, hotlist,
            InboxScrollOf(window).Viewport.Height);
        Assert.IsTrue(baseline.Hotlist > 0 && baseline.Inbox > 0, $"The list shows in both views: {baseline}.");
        // The page scroller is checked once the lists are, so a layout without one fails on what it does to them.
        if (window.FindControl<ScrollViewer>("DiscoveryScroll") is { } outer)
            Assert.AreEqual(outer.Viewport.Height, outer.Extent.Height, 1, "The smallest window doesn't scroll.");
        return baseline;
    }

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
}
