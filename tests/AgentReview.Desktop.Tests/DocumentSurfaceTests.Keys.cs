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


    [TestMethod]
    public Task JumpingBetweenChangesCentersTheChange() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        var wrapped = string.Join(" ", Enumerable.Repeat("wrapping", 8));
        bool IsChanged(int row) => row is 2 or 3 or 19 or 20 or (>= 60 and <= 62) or 64 or 65 or (>= 120 and <= 170) or 195 or 196;
        var lines = Enumerable.Range(0, 200).Select(row =>
        {
            var kind = IsChanged(row) ? DiffKind.Added : DiffKind.Context;
            var text = row == 61 ? wrapped : $"{row}";
            return new ProjectedDiffLine(text, text, row + 1, row + 1, kind, kind);
        }).ToArray();
        surface.SetBlocks([new DiffBlock("f.cs", lines)]);
        var window = Show(surface);
        string? status = null;
        surface.StatusChanged += text => status = text;
        try
        {
            surface.Focus();
            const double line = 21;
            var view = surface.Viewport.Height;
            var maxOffset = surface.Extent.Height - view;
            var margin = 5 * line;
            Assert.IsGreaterThan(line + 2 * margin, view, "The view is tall enough for the full scroll margin.");

            var wrappedTop = surface.RowExtent(0, 60).Top;
            var wrappedBottom = Bottom(62);
            var midpoint = (wrappedTop + wrappedBottom) / 2;
            Assert.IsGreaterThanOrEqualTo(line, Math.Abs(midpoint - (wrappedTop + line / 2)),
                "Centering only the cursor's row would miss the wrapped change's middle.");
            Assert.IsGreaterThanOrEqualTo(line, Math.Abs(midpoint - (wrappedTop + 3 * line / 2)),
                "Counting the change's rows would miss the wrapped change's middle.");

            KeyInput.Send(surface, "\\j");
            Assert.AreEqual((0, 2), surface.CursorPosition);
            Assert.AreEqual(0, surface.Offset.Y, 0.5, "A change near the start can't scroll past the top.");

            var (edgeTop, edgeBottom) = (surface.RowExtent(0, 19).Top, Bottom(20));
            Assert.IsTrue(edgeBottom <= view - 0.5 && edgeTop < view * 3 / 4 - 0.5 && edgeBottom > view * 3 / 4 + 0.5,
                "The next change is fully shown but crosses the lower edge of the middle.");
            KeyInput.Send(surface, "\\j");
            AssertCentered(19, 20, "moving down to a shown change outside the middle");

            KeyInput.Send(surface, "2\\j");
            AssertCentered(64, 65, "after a count, on the change it lands on");

            Assert.IsLessThan(view / 4 - 0.5, surface.RowExtent(0, 60).Top - surface.Offset.Y,
                "The wrapped change starts above the middle of the view before moving up to it.");
            KeyInput.Send(surface, "\\k");
            AssertCentered(60, 62, "moving up to a wrapped change");
            Assert.AreEqual(midpoint - view / 2, surface.Offset.Y, 0.5);

            var centered = surface.Offset.Y;
            var (nearTop, nearBottom) = (surface.RowExtent(0, 64).Top - centered, Bottom(65) - centered);
            Assert.IsTrue(nearTop >= view / 4 + line && nearBottom <= view * 3 / 4 - line,
                "The next change is well inside the middle of the view.");
            KeyInput.Send(surface, "\\j");
            Assert.AreEqual((0, 64), surface.CursorPosition);
            Assert.AreEqual(centered, surface.Offset.Y, 0.5, "A change already shown in the middle doesn't move the view.");
            AssertCursorShown("in the middle");

            var tallTop = surface.RowExtent(0, 120).Top;
            surface.Offset = new(0, tallTop - view + 3 * line);
            KeyInput.Send(surface, "\\j");
            Assert.AreEqual((0, 120), surface.CursorPosition);
            Assert.AreEqual(tallTop - margin, surface.Offset.Y, 0.5,
                "A tall change just coming into view starts near the top moving down.");
            AssertCursorShown("on a tall change moving down");

            KeyInput.Send(surface, "\\j");
            Assert.AreEqual((0, 195), surface.CursorPosition);
            Assert.AreEqual(maxOffset, surface.Offset.Y, 0.5, "A change near the end can't scroll past the bottom.");
            AssertCursorShown("at the end");

            status = null;
            KeyInput.Send(surface, "\\j");
            Assert.AreEqual("No later changes.", status);
            Assert.AreEqual((0, 195), surface.CursorPosition);
            Assert.AreEqual(maxOffset, surface.Offset.Y, 0.5, "With nothing later, the view stays put.");

            surface.Offset = new(0, tallTop + 200);
            KeyInput.Send(surface, "\\k");
            Assert.AreEqual((0, 120), surface.CursorPosition);
            Assert.AreEqual(tallTop - margin, surface.Offset.Y, 0.5,
                "A tall change whose start is scrolled past starts near the top moving up.");
            AssertCursorShown("on a tall change moving up");

            KeyInput.Send(surface, "3\\k");
            Assert.AreEqual((0, 19), surface.CursorPosition);
            AssertCentered(19, 20, "moving up by a count");

            KeyInput.Send(surface, "\\k");
            Assert.AreEqual((0, 2), surface.CursorPosition);
            Assert.AreEqual(0, surface.Offset.Y, 0.5, "Moving up to a change near the start stops at the top.");
            AssertCursorShown("at the start");

            status = null;
            KeyInput.Send(surface, "\\k");
            Assert.AreEqual("No earlier changes.", status);
            Assert.AreEqual((0, 2), surface.CursorPosition);
            Assert.AreEqual(0, surface.Offset.Y, 0.5);

            KeyInput.Send(surface, "V\\j");
            var selected = surface.GetSelectedText().Split(Environment.NewLine);
            Assert.AreEqual((0, 19), surface.CursorPosition);
            Assert.AreEqual("-2\n+2", selected[0], "Selecting rows keeps its anchor while jumping to a change.");
            Assert.AreEqual("-19\n+19", selected[^1]);
            Assert.HasCount(18, selected);
            KeyInput.Send(surface, "<Esc>");

            double Bottom(int row) => surface.RowExtent(0, row) is var (top, height) ? top + height : 0;

            void AssertCentered(int first, int last, string because)
            {
                Assert.AreEqual((0, first), surface.CursorPosition, because);
                var expected = (surface.RowExtent(0, first).Top + Bottom(last) - view) / 2;
                Assert.IsTrue(expected > 1 && expected < maxOffset - 1, $"Centering {because} isn't limited by the document's ends.");
                Assert.AreEqual(expected, surface.Offset.Y, 0.5, $"The change is centered {because}.");
                AssertCursorShown(because);
            }

            void AssertCursorShown(string because)
            {
                var (top, height) = surface.RowExtent(0, surface.CursorPosition.Row);
                Assert.IsTrue(top >= surface.Offset.Y - 0.5 && top + height <= surface.Offset.Y + view + 0.5,
                    $"The cursor's row is shown {because}.");
            }
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task JumpingToAChangeInAnotherFileCentersItsRenderedRun() => s_session.Dispatch(() =>
    {
        ProjectedDiffLine Line(string file, int number, bool changed) => changed
            ? new(number == 42 ? string.Join(" ", Enumerable.Repeat("wrapping", 60)) : $"{file} old {number}",
                $"{file} new {number}", number, number, DiffKind.Removed, DiffKind.Added)
            : new($"{file} {number}", $"{file} {number}", number, number, DiffKind.Context, DiffKind.Context);
        var first = new DiffBlock("a.cs", [.. Enumerable.Range(1, 40).Select(n => Line("a", n, n is 31 or 32))]);
        var folded = new DiffBlock("b.cs", [.. Enumerable.Range(1, 20).Select(n => Line("b", n, n == 5))]) { IsCollapsed = true };
        var inline = new DiffBlock("c.cs", [.. Enumerable.Range(1, 80).Select(n => Line("c", n, n is 41 or 42))]);
        inline.SetView(new DiffViewOptions(Inline: true));
        var surface = new DocumentSurface();
        surface.SetBlocks([first, folded, inline]);
        var window = Show(surface);
        try
        {
            surface.SetAnnotations(inline, [new(new Border { Height = 50 }, 41, false), new(new Border { Height = 50 }, 42, false)], []);
            Pump();
            surface.Focus();

            KeyInput.Send(surface, "\\j");
            Assert.AreEqual((0, 30), surface.CursorPosition);
            AssertRunCentered(0, "in the first file");

            KeyInput.Send(surface, "\\j");
            Assert.AreEqual(2, surface.CursorPosition.Block, "The folded file's change is skipped.");
            var last = AssertRunCentered(2, "in the next file");
            var start = surface.CursorPosition.Row;
            Assert.IsGreaterThan(2, last - start + 1, "Inline, the changed lines stack as more rows.");
            Assert.IsTrue(Enumerable.Range(start + 1, last - start - 1).Any(row => surface.RowExtent(2, row).Height > 21),
                "A middle row of the change wraps.");
            Assert.IsTrue(Enumerable.Range(start, last - start).Any(row => inline.AnnotationLines(row) * 21 > 1),
                "A review thread between the change's rows moves its middle.");
            Assert.IsGreaterThan(0, inline.AnnotationLines(last), "A review thread also follows the change, outside it.");

            KeyInput.Send(surface, "\\k");
            Assert.AreEqual((0, 30), surface.CursorPosition, "Moving up skips the folded file's change too.");
            AssertRunCentered(0, "moving back up to the first file");

            surface.Offset = new(0, surface.Offset.Y - 50);
            var still = surface.Offset.Y;
            KeyInput.Send(surface, "\\k");
            Assert.AreEqual((0, 30), surface.CursorPosition);
            Assert.AreEqual(still, surface.Offset.Y, 0.5, "With nothing earlier, the view stays where it was scrolled.");

            int AssertRunCentered(int block, string because)
            {
                var diff = (DiffBlock)surface.Blocks[block];
                var (_, row) = surface.CursorPosition;
                var end = row;
                while (end + 1 < diff.Lines.Count && IsChanged(diff.Lines[end + 1]))
                    end++;
                var (endTop, endHeight) = surface.RowExtent(block, end);
                var middle = (surface.RowExtent(block, row).Top + endTop + endHeight) / 2;
                var expected = middle - surface.Viewport.Height / 2;
                Assert.IsTrue(expected > 1 && expected < surface.Extent.Height - surface.Viewport.Height - 1,
                    $"Centering {because} isn't limited by the document's ends.");
                Assert.AreEqual(expected, surface.Offset.Y, 0.5, $"The change is centered {because}.");
                return end;
            }

            static bool IsChanged(ProjectedDiffLine line) =>
                line.LeftKind is DiffKind.Added or DiffKind.Removed || line.RightKind is DiffKind.Added or DiffKind.Removed;
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task JumpingToTheNextFilesChangeCentersEachFilesOwnRun() => s_session.Dispatch(() =>
    {
        ProjectedDiffLine Line(string file, int number, bool changed) => changed
            ? new($"{file} old {number}", $"{file} new {number}", number, number, DiffKind.Removed, DiffKind.Added)
            : new($"{file} {number}", $"{file} {number}", number, number, DiffKind.Context, DiffKind.Context);
        var first = new DiffBlock("a.cs", [.. Enumerable.Range(1, 30).Select(n => Line("a", n, n >= 29))]);
        var second = new DiffBlock("b.cs", [.. Enumerable.Range(1, 60).Select(n => Line("b", n, n <= 2))]);
        var surface = new DocumentSurface();
        surface.SetBlocks([first, second]);
        var window = Show(surface);
        string? status = null;
        surface.StatusChanged += text => status = text;
        try
        {
            surface.Focus();
            const double line = 21;
            var view = surface.Viewport.Height;
            var maxOffset = surface.Extent.Height - view;
            var firstTop = surface.RowExtent(0, 28).Top;
            var firstBottom = Bottom(0, 29);
            var secondTop = surface.RowExtent(1, 0).Top;
            var secondBottom = Bottom(1, 1);
            Assert.IsGreaterThan(firstBottom + 0.5, secondTop, "The next file's header lies between the two changes.");
            Assert.IsGreaterThan(1.0, Math.Abs((firstTop + Bottom(1, 0)) / 2 - (firstTop + firstBottom) / 2),
                "Running on into the next file would move the first change's middle.");

            KeyInput.Send(surface, "\\j");
            Assert.AreEqual((0, 28), surface.CursorPosition);
            AssertCentered(firstTop, firstBottom, "at the end of the first file");

            surface.Offset = new(0, secondTop - line);
            Assert.IsLessThan(view / 4 - 0.5, secondTop - surface.Offset.Y, "The next change starts above the middle of the view.");
            KeyInput.Send(surface, "\\j");
            Assert.AreEqual((1, 0), surface.CursorPosition, "A change starting the next file is a change of its own.");
            AssertCentered(secondTop, secondBottom, "at the start of the next file");

            surface.Offset = new(0, surface.Offset.Y + 50);
            var still = surface.Offset.Y;
            Assert.IsTrue(still > 1 && still < maxOffset - 1);
            KeyInput.Send(surface, "\\j");
            Assert.AreEqual("No later changes.", status);
            Assert.AreEqual((1, 0), surface.CursorPosition);
            Assert.AreEqual(still, surface.Offset.Y, 0.5, "With nothing later, the view stays where it was scrolled.");

            double Bottom(int block, int row) => surface.RowExtent(block, row) is var (top, height) ? top + height : 0;

            void AssertCentered(double top, double bottom, string because)
            {
                var expected = (top + bottom - view) / 2;
                Assert.IsTrue(expected > 1 && expected < maxOffset - 1, $"Centering {because} isn't limited by the document's ends.");
                Assert.AreEqual(expected, surface.Offset.Y, 0.5, $"The change is centered {because}.");
            }
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task JumpingToChangesNearTheViewsSizeKeepsTheirPlacement() => s_session.Dispatch(() =>
    {
        const double line = 21;
        bool IsChanged(int row) => row is 30 or 31 or (>= 100 and <= 124) or (>= 160 and <= 180);
        var lines = Enumerable.Range(0, 220).Select(row =>
        {
            var kind = IsChanged(row) ? DiffKind.Added : DiffKind.Context;
            return new ProjectedDiffLine($"{row}", $"{row}", row + 1, row + 1, kind, kind);
        }).ToArray();
        var surface = new DocumentSurface();
        surface.SetBlocks([new DiffBlock("f.cs", lines)]);
        var window = Show(surface);
        try
        {
            surface.Focus();
            var view = surface.Viewport.Height;
            var nearFitTop = surface.RowExtent(0, 100).Top;
            var nearFit = Bottom(124) - nearFitTop;
            Assert.IsTrue(nearFit < view && nearFit > view - 2 * 5 * line,
                "The change fits the view but not with the scroll margin around it.");
            KeyInput.Send(surface, "2\\j");
            Assert.AreEqual((0, 100), surface.CursorPosition);
            var expected = nearFitTop - (view - nearFit) / 2;
            Assert.IsTrue(expected > 1 && expected < surface.Extent.Height - view - 1);
            Assert.AreEqual(expected, surface.Offset.Y, 0.5, "A change that nearly fills the view is still centered.");
            AssertCursorShown("on a change nearly filling the view");
            KeyInput.Send(surface, "k");
            Assert.AreEqual((0, 99), surface.CursorPosition);
            Assert.AreEqual(surface.RowExtent(0, 99).Top - 5 * line, surface.Offset.Y, 0.5,
                "After a jump, moving the cursor keeps the usual scroll margin again.");

            window.Height = 300;
            Pump();
            view = surface.Viewport.Height;
            Assert.IsLessThan(4 * 5 * line, view, "A quarter of the view is less than the scroll margin.");
            KeyInput.Send(surface, "gg");
            var bandTop = surface.RowExtent(0, 30).Top;
            surface.Offset = new(0, bandTop - 4 * line);
            var still = surface.Offset.Y;
            Assert.IsTrue(4 * line > view / 4 + 0.5 && Bottom(31) - still < view * 3 / 4 - 0.5 && 4 * line < 5 * line,
                "The change is inside the middle of the view, but closer to its top than the scroll margin.");
            KeyInput.Send(surface, "\\j");
            Assert.AreEqual((0, 30), surface.CursorPosition);
            Assert.AreEqual(still, surface.Offset.Y, 0.5, "A change shown in the middle of a short view doesn't move it.");
            AssertCursorShown("in a short view");
            KeyInput.Send(surface, "k");
            Assert.AreEqual((0, 29), surface.CursorPosition);
            Assert.AreEqual(surface.RowExtent(0, 29).Top - 5 * line, surface.Offset.Y, 0.5,
                "After the jump, moving the cursor keeps the usual scroll margin again.");

            window.Height = 160;
            Pump();
            view = surface.Viewport.Height;
            var margin = Math.Min(5 * line, (view - line) / 2);
            Assert.IsLessThan(5 * line, margin, "The view is too short for the full scroll margin.");
            surface.Offset = new(0, nearFitTop - view + 2 * line);
            KeyInput.Send(surface, "2\\j");
            Assert.AreEqual((0, 100), surface.CursorPosition);
            Assert.AreEqual(nearFitTop - margin, surface.Offset.Y, 0.5, "Moving down, a tall change starts at the shrunk margin.");
            AssertCursorShown("moving down in a very short view");

            var tallTop = surface.RowExtent(0, 160).Top;
            surface.Offset = new(0, tallTop - view + 2 * line);
            KeyInput.Send(surface, "\\j");
            Assert.AreEqual((0, 160), surface.CursorPosition);
            Assert.AreEqual(tallTop - margin, surface.Offset.Y, 0.5, "Moving down again, the next tall change starts there too.");
            AssertCursorShown("moving down again");

            surface.Offset = new(0, nearFitTop + 4 * line);
            KeyInput.Send(surface, "\\k");
            Assert.AreEqual((0, 100), surface.CursorPosition);
            Assert.AreEqual(nearFitTop - margin, surface.Offset.Y, 0.5, "Moving up, a tall change starts at the shrunk margin.");
            AssertCursorShown("moving up in a very short view");

            double Bottom(int row) => surface.RowExtent(0, row) is var (top, height) ? top + height : 0;

            void AssertCursorShown(string because)
            {
                var (top, height) = surface.RowExtent(0, surface.CursorPosition.Row);
                Assert.IsTrue(top >= surface.Offset.Y - 0.5 && top + height <= surface.Offset.Y + view + 0.5,
                    $"The cursor's row is shown {because}.");
            }
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);
}
