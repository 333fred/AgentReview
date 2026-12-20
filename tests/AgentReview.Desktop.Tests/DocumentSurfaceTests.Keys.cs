using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using AgentReview.Core;
using AgentReview.Desktop.Editor;
using AgentReview.Desktop.Input;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    [TestMethod]
    public void KeyPressesNormalizeToVimNotation()
    {
        Assert.AreEqual(",", VimKeys.From(Key.OemComma, KeyModifiers.None, null), "Headless input assumes a US layout.");
        Assert.AreEqual("\\", VimKeys.From(Key.Oem102, KeyModifiers.None, "\\"), "The produced character wins over the key.");
        Assert.AreEqual("@", VimKeys.From(Key.Q, KeyModifiers.Control | KeyModifiers.Alt, "@"), "AltGr is not Ctrl+Alt.");
        Assert.AreEqual("<C-S-c>", VimKeys.From(Key.C, KeyModifiers.Control | KeyModifiers.Shift, "\u0003"));
        Assert.AreEqual("<M-h>", VimKeys.From(Key.H, KeyModifiers.Alt, "h"));
        Assert.AreEqual("<lt>", VimKeys.From(Key.OemComma, KeyModifiers.Shift, null));
        Assert.AreEqual("<Space>", VimKeys.From(Key.Space, KeyModifiers.None, " "));
        Assert.AreEqual("G", VimKeys.From(Key.G, KeyModifiers.Shift, null));
        Assert.IsNull(VimKeys.From(Key.LeftShift, KeyModifiers.Shift, null));
        Assert.IsNull(VimKeys.From(Key.Down, KeyModifiers.Meta, null), "Meta chords stay with the system.");
        CollectionAssert.AreEqual(new[] { "<C-S-c>", "\\", "c", "a", "<Space>" }, VimKeys.Parse("<c-s-C>\\ca ").ToArray());
    }

    [TestMethod]
    public Task SelectPromptOwnsTheKeyboardUntilAChoiceOrCancel() => s_session.Dispatch(async Task<bool> () =>
    {
        var behind = new Border { Focusable = true };
        var prompt = new Palette.SelectPrompt();
        var window = new Window { Width = 600, Height = 400, Content = new Panel { Children = { behind, prompt } } };
        KeyRouter.For(window);
        window.Show();
        Pump();
        try
        {
            behind.Focus();
            var restored = 0;
            var choice = prompt.SelectAsync("Discard your pending review?", ["Confirm", "Cancel"], () => restored++);
            Pump();
            KeyInput.Send((Control)window.FocusManager!.GetFocusedElement()!, "j");
            KeyInput.Send((Control)window.FocusManager!.GetFocusedElement()!, "<CR>");
            Assert.AreEqual(1, await choice);
            Assert.AreEqual(1, restored);
            Assert.IsFalse(prompt.IsOpen);

            choice = prompt.SelectAsync("Discard your pending review?", ["Confirm", "Cancel"], null);
            Pump();
            KeyInput.Send((Control)window.FocusManager!.GetFocusedElement()!, "<Esc>");
            Assert.IsNull(await choice);
            Assert.IsFalse(prompt.IsOpen);
        }
        finally
        {
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);
    [TestMethod]
    public Task RouterRunsSequencesInnermostContextFirst() => s_session.Dispatch(() =>
    {
        var runs = new List<string>();
        KeyMap.Map<Border>("test-outer", "\\t", "Outer", (_, request) => runs.Add($"outer {request.Count}"));
        KeyMap.Map<Border>("test-inner", "\\t", "Inner refuses", (_, _) => false);
        KeyMap.Map<Border>("test-inner", "\\u", "Inner", (_, request) => runs.Add($"inner {request.Count}"));
        KeyMap.Map<Border>("test-inner", "x", "Typing", (_, _) => runs.Add("insert"), KeyMode.Insert);
        KeyMap.Map<Button>("test-inner", "\\v", "Only for buttons", (_, _) => runs.Add("button"));
        var box = new TextBox();
        var inner = new Border { Focusable = true, Child = box };
        var outer = new Border { Child = inner };
        KeyRouter.SetContext(inner, "test-inner");
        KeyRouter.SetContext(outer, "test-outer");
        var window = new Window { Content = outer };
        window.Show();
        Pump();
        try
        {
            var router = KeyRouter.For(window);
            KeyHints? hints = null;
            router.HintsChanged += shown => hints = shown;

            KeyInput.Send(inner, "\\");
            Assert.IsNotNull(hints);
            Assert.AreEqual("Git/review", KeyMap.GroupName(["\\"]));
            CollectionAssert.IsSubsetOf(new[] { "t", "u" }, hints.Items.Select(item => item.Keys).ToArray());
            CollectionAssert.DoesNotContain(hints.Items.Select(item => item.Keys).ToArray(), "v", "Bindings for other element types aren't offered.");
            KeyInput.Send(inner, "t");
            Assert.IsNull(hints, "Completing a sequence hides its hints.");
            KeyInput.Send(inner, "3\\u");
            KeyInput.Send(inner, "<Esc>");
            KeyInput.Send(inner, "\\<Esc>\\u");
            CollectionAssert.AreEqual(new[] { "outer 1", "inner 3", "inner 1" }, runs, "A refused binding falls through to the outer context.");

            KeyInput.Send(inner, "2\\");
            box.Focus();
            inner.Focus();
            KeyInput.Send(inner, "u");
            Assert.AreEqual(3, runs.Count, "Moving focus abandons a pending count and sequence.");

            runs.Clear();
            KeyInput.Send(box, "\\ux");
            CollectionAssert.AreEqual(new[] { "insert" }, runs, "Text boxes only see Insert-mode bindings.");
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task PendingSequencesWaitForTheirNextKey() => s_session.Dispatch(() =>
    {
        var runs = new List<string>();
        KeyMap.Map<Border>("test-wait", "\\w", "Short", (_, _) => runs.Add("short"));
        KeyMap.Map<Border>("test-wait", "\\wl", "Long", (_, _) => runs.Add("long"));
        KeyMap.Map<Border>("test-wait", "\\z", "Other", (_, _) => runs.Add("other"));
        var inner = new Border { Focusable = true };
        KeyRouter.SetContext(inner, "test-wait");
        var window = new Window { Content = inner };
        window.Show();
        Pump();
        try
        {
            var router = KeyRouter.For(window);
            KeyInput.Send(inner, "\\");
            Thread.Sleep(1200);
            Pump();
            Assert.IsTrue(router.IsPending, "A prefix holds without a timeout, so its hints can be read.");
            KeyInput.Send(inner, "wl");
            KeyInput.Send(inner, "\\w\\z");
            CollectionAssert.AreEqual(new[] { "long", "short", "other" }, runs,
                "A mapping that's also a prefix runs when the next key doesn't continue it, which then starts over.");
            Assert.IsFalse(router.IsPending);
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task MovingTheCursorKeepsFiveLinesVisibleAroundIt() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        var code = new CodeBlock("f.cs", string.Join('\n', Enumerable.Range(1, 200)));
        surface.SetBlocks([code]);
        var window = Show(surface);
        try
        {
            surface.Focus();
            const double margin = 5 * 21;
            void AssertMargins(string because)
            {
                var (block, row) = surface.CursorPosition;
                var (top, height) = surface.RowExtent(block, row);
                var atStart = surface.Offset.Y <= 0.5;
                var atEnd = surface.Offset.Y >= surface.Extent.Height - surface.Viewport.Height - 0.5;
                if (!atStart)
                    Assert.IsTrue(top - surface.Offset.Y >= margin - 0.5, $"Above the cursor: {because}");
                if (!atEnd)
                    Assert.IsTrue(surface.Offset.Y + surface.Viewport.Height - (top + height) >= margin - 0.5, $"Below the cursor: {because}");
            }

            for (var i = 0; i < 40; i++)
            {
                KeyInput.Send(surface, "j");
                AssertMargins($"moving down to row {surface.CursorPosition.Row}");
            }

            Assert.IsTrue(surface.Offset.Y > 0);
            for (var i = 0; i < 40; i++)
            {
                KeyInput.Send(surface, "k");
                AssertMargins($"moving up to row {surface.CursorPosition.Row}");
            }

            KeyInput.Send(surface, "100G");
            AssertMargins("jumping down");
            KeyInput.Send(surface, "G");
            Assert.AreEqual(surface.Extent.Height - surface.Viewport.Height, surface.Offset.Y, 0.5, "The last line can reach the bottom edge.");
            KeyInput.Send(surface, "gg");
            Assert.AreEqual(0, surface.Offset.Y, 0.5);
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task OpeningAFileForReviewFocusesItsFirstChange() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        var lines = Enumerable.Range(1, 120)
            .Select(n => new ProjectedDiffLine($"{n}", $"{n}", n, n, n is 60 or 61 ? DiffKind.Added : DiffKind.Context,
                n is 60 or 61 ? DiffKind.Added : DiffKind.Context))
            .ToArray();
        var diff = new DiffBlock("f.cs", lines);
        surface.SetBlocks([diff]);
        var window = Show(surface);
        try
        {
            surface.FocusFirstChange();
            Assert.AreEqual((0, 59), surface.CursorPosition);
            Assert.AreEqual(surface.RowExtent(0, 59).Top - 5 * 21, surface.Offset.Y, 0.5, "A few lines of context show above it.");
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task TheOverviewRulerMarksChangesAndScrollsToWhereItIsPressed() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        var lines = Enumerable.Range(1, 120).Select(n => n switch
        {
            30 or 31 => new ProjectedDiffLine($"{n}", $"{n}", n, n, DiffKind.Added, DiffKind.Added),
            80 => new ProjectedDiffLine($"{n}", $"{n}", n, n, DiffKind.Removed, DiffKind.Removed),
            100 => new ProjectedDiffLine($"{n}", $"{n}", n, n, DiffKind.Removed, DiffKind.Added),
            _ => new ProjectedDiffLine($"{n}", $"{n}", n, n, DiffKind.Context, DiffKind.Context),
        }).ToArray();
        surface.SetBlocks([new DiffBlock("f.cs", lines)]);
        var ruler = new OverviewRuler { Surface = surface };
        var grid = new Grid { ColumnDefinitions = new("*,Auto") };
        grid.Children.Add(new ScrollViewer { Content = surface, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden });
        Grid.SetColumn(ruler, 1);
        grid.Children.Add(ruler);
        var window = new Window { Width = 800, Height = 600, Content = grid };
        window.Show();
        Pump();
        try
        {
            CollectionAssert.AreEqual(
                new[] { (29, OverviewKind.Added), (79, OverviewKind.Removed), (99, OverviewKind.Modified) },
                surface.OverviewMarks.Select(mark => (mark.Row, mark.Kind)).ToArray());
            var added = surface.OverviewMarks[0];
            Assert.AreEqual(surface.RowExtent(0, 29).Top, added.Top, 0.5);
            Assert.AreEqual(2 * 21, added.Height, 0.5);

            var scale = ruler.Bounds.Height / surface.Extent.Height;
            var x = ruler.Bounds.X + ruler.Bounds.Width / 2;
            window.MouseDown(new Point(x, (added.Top + added.Height / 2) * scale), MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(new Point(x, (added.Top + added.Height / 2) * scale), MouseButton.Left, RawInputModifiers.None);
            Pump();
            Assert.AreEqual((0, 29), surface.CursorPosition, "Pressing a mark moves to the change.");

            var y = surface.RowExtent(0, 60).Top * scale;
            window.MouseDown(new Point(x, y), MouseButton.Left, RawInputModifiers.None);
            Pump();
            Assert.AreEqual(y / scale - surface.Viewport.Height / 2, surface.Offset.Y, 0.5,
                "Pressing elsewhere centers that part of the document.");
            Assert.AreEqual((0, 29), surface.CursorPosition, "Scrolling leaves the cursor where it was.");
            var end = ruler.Bounds.Height - 1;
            window.MouseMove(new Point(x, end), RawInputModifiers.LeftMouseButton);
            Pump();
            Assert.AreEqual(surface.Extent.Height - surface.Viewport.Height, surface.Offset.Y, 0.5, "Dragging keeps scrolling.");
            window.MouseUp(new Point(x, end), MouseButton.Left, RawInputModifiers.None);
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DocumentKeysTakeCountsAndJumpBetweenChanges() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        ProjectedDiffLine Line(int number, DiffKind kind) => new($"{number}", $"{number}", number, number, kind, kind);
        var diff = new DiffBlock("f.cs",
        [
            Line(1, DiffKind.Context), Line(2, DiffKind.Added), Line(3, DiffKind.Added), Line(4, DiffKind.Context),
            Line(5, DiffKind.Context), Line(6, DiffKind.Removed), Line(7, DiffKind.Context),
        ]);
        surface.SetBlocks([diff]);
        var window = Show(surface);
        try
        {
            surface.Focus();
            KeyInput.Send(surface, "3j");
            Assert.AreEqual((0, 3), surface.CursorPosition);
            KeyInput.Send(surface, "gg\\j");
            Assert.AreEqual((0, 1), surface.CursorPosition);
            KeyInput.Send(surface, "\\j");
            Assert.AreEqual((0, 5), surface.CursorPosition, "Changed lines in one run count as one change.");
            KeyInput.Send(surface, "\\k");
            Assert.AreEqual((0, 1), surface.CursorPosition);
            KeyInput.Send(surface, "GVk");
            var selected = surface.GetSelectedText();
            Assert.AreEqual($"6{Environment.NewLine}7", selected, "Copying selected diff lines takes the side being read, as y does.");
            KeyInput.Send(surface, "<Esc>");
            Assert.AreEqual("", surface.GetSelectedText());
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);
}
