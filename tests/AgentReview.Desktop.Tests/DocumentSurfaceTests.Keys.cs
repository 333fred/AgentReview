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
    public Task JumpingToAChangePlacesItWhereNoWrongRuleWould() => s_session.Dispatch(() =>
    {
        var ledger = new PlacementLedger();
        JumpWithinOneFile(ledger);
        JumpAcrossFiles(ledger);
        JumpAcrossAFileBoundary(ledger);
        JumpToChangesNearTheViewsSize(ledger);
        JumpAcrossTheEdgesOfTheMiddle(ledger);
        JumpToChangesAroundTheViewsHeight(ledger);
        ledger.AssertCovered();
    }, TestContext.CancellationToken);

    private static void JumpWithinOneFile(PlacementLedger ledger)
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
        try
        {
            surface.Focus();
            var jumps = new PlacementOracle(surface, ledger);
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

            jumps.Step("\\j", (0, 2), Placement.ClampStart, "moving down to a change near the start");
            Assert.AreEqual(0, surface.Offset.Y, 0.5, "A change near the start can't scroll past the top.");

            var (edgeTop, edgeBottom) = (surface.RowExtent(0, 19).Top, Bottom(20));
            Assert.IsTrue(edgeBottom <= view - 0.5 && edgeTop < view * 3 / 4 - 0.5 && edgeBottom > view * 3 / 4 + 0.5,
                "The next change is fully shown but crosses the lower edge of the middle.");
            jumps.Step("\\j", (0, 19), Placement.Center, "moving down to a shown change outside the middle");

            jumps.Step("2\\j", (0, 64), Placement.Center, "after a count, on the change it lands on", firstCountTarget: (0, 60));

            Assert.IsLessThan(view / 4 - 0.5, surface.RowExtent(0, 60).Top - surface.Offset.Y,
                "The wrapped change starts above the middle of the view before moving up to it.");
            jumps.Step("\\k", (0, 60), Placement.Center, "moving up to a wrapped change");
            Assert.AreEqual(midpoint - view / 2, surface.Offset.Y, 0.5);

            var centered = surface.Offset.Y;
            var (nearTop, nearBottom) = (surface.RowExtent(0, 64).Top - centered, Bottom(65) - centered);
            Assert.IsTrue(nearTop >= view / 4 + line && nearBottom <= view * 3 / 4 - line,
                "The next change is well inside the middle of the view.");
            jumps.Step("\\j", (0, 64), Placement.Keep, "to a change already in the middle");
            Assert.AreEqual(centered, surface.Offset.Y, 0.5, "A change already shown in the middle doesn't move the view.");

            var tallTop = surface.RowExtent(0, 120).Top;
            surface.Offset = new(0, tallTop - view + 3 * line);
            jumps.Step("\\j", (0, 120), Placement.OversizedMargin, "moving down to a tall change just coming into view");
            Assert.AreEqual(tallTop - margin, surface.Offset.Y, 0.5);

            surface.Offset = new(0, maxOffset - 2 * line);
            jumps.Step("\\j", (0, 195), Placement.ClampEnd, "moving down to a shown change near the end");
            Assert.AreEqual(maxOffset, surface.Offset.Y, 0.5, "A change near the end can't scroll past the bottom.");

            surface.Offset = new(0, Bottom(196) - view + 2 * line);
            jumps.Step("\\j", (0, 195), Placement.NoTarget, "with nothing later");

            surface.Offset = new(0, tallTop + 200);
            jumps.Step("\\k", (0, 120), Placement.OversizedMargin, "moving up to a tall change whose start is scrolled past");
            Assert.AreEqual(tallTop - margin, surface.Offset.Y, 0.5);

            jumps.Step("3\\k", (0, 19), Placement.Center, "moving up by a count", firstCountTarget: (0, 64));

            surface.Offset = new(0, 2 * line);
            jumps.Step("\\k", (0, 2), Placement.ClampStart, "moving up to a shown change near the start");
            Assert.AreEqual(0, surface.Offset.Y, 0.5, "Moving up to a change near the start stops at the top.");

            surface.Offset = new(0, surface.RowExtent(0, 2).Top - 2 * line);
            jumps.Step("\\k", (0, 2), Placement.NoTarget, "with nothing earlier");

            KeyInput.Send(surface, "V");
            surface.Offset = new(0, surface.RowExtent(0, 19).Top - 2 * line);
            jumps.Step("\\j", (0, 19), Placement.Center, "while selecting rows");
            var expectedSelection = string.Join(Environment.NewLine,
                Enumerable.Range(2, 18).Select(row => IsChanged(row) ? $"-{row}\n+{row}" : $" {row}"));
            Assert.AreEqual(expectedSelection, surface.GetSelectedText(), "Selecting rows keeps its anchor while jumping to a change.");
            KeyInput.Send(surface, "<Esc>");

            double Bottom(int row) => surface.RowExtent(0, row) is var (top, height) ? top + height : 0;
        }
        finally
        {
            window.Close();
        }
    }

    private static void JumpAcrossFiles(PlacementLedger ledger)
    {
        ProjectedDiffLine Line(string file, int number, bool changed) => changed
            ? new(number == 42 ? string.Join(" ", Enumerable.Repeat("wrapping", 60)) : $"{file} old {number}",
                $"{file} new {number}", number, number, DiffKind.Removed, DiffKind.Added)
            : new($"{file} {number}", $"{file} {number}", number, number, DiffKind.Context, DiffKind.Context);
        var first = new DiffBlock("a.cs", [.. Enumerable.Range(1, 40).Select(n => Line("a", n, n is 31 or 32))]);
        var patch = DiffProjection.Split(DiffProjection.Parse("@@ -1 +1 @@\n-b old 1\n+b new 1\n"));
        var folded = new DiffBlock("b.cs", patch);
        folded.ShowWholeFile(DiffProjection.ExpandToFile(patch, string.Join("\n", ["b new 1", .. Enumerable.Range(2, 19).Select(n => $"b {n}")]))!);
        folded.IsCollapsed = true;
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
            var jumps = new PlacementOracle(surface, ledger);
            var start = Enumerable.Range(0, inline.Lines.Count).First(row => PlacementOracle.IsChanged(inline.Lines[row]));
            var last = start;
            while (last + 1 < inline.Lines.Count && PlacementOracle.IsChanged(inline.Lines[last + 1]))
                last++;
            Assert.IsGreaterThan(2, last - start + 1, "Inline, the changed lines stack as more rows.");
            Assert.IsTrue(Enumerable.Range(start + 1, last - start - 1).Any(row => surface.RowExtent(2, row).Height > 21),
                "A middle row of the change wraps.");
            Assert.IsTrue(Enumerable.Range(start, last - start).Any(row => inline.AnnotationLines(row) * 21 > 1),
                "A review thread between the change's rows moves its middle.");
            Assert.IsGreaterThan(0, inline.AnnotationLines(last), "A review thread also follows the change, outside it.");
            Assert.IsTrue(!folded.Lines[0].IsHeader && PlacementOracle.IsChanged(folded.Lines[0]),
                "The folded file, shown whole, starts with a changed row rather than a hunk header.");

            jumps.Step("\\j", (0, 30), Placement.Center, "in the first file");
            jumps.Step("\\j", (2, start), Placement.Center, "in the next file, past the folded one");
            jumps.Step("\\k", (0, 30), Placement.Center, "moving back up to the first file");

            surface.Offset = new(0, surface.RowExtent(0, 30).Top - 2 * 21);
            jumps.Step("\\k", (0, 30), Placement.NoTarget, "with nothing earlier");
        }
        finally
        {
            window.Close();
        }
    }

    private static void JumpAcrossAFileBoundary(PlacementLedger ledger)
    {
        ProjectedDiffLine Line(string file, int number, bool changed) => changed
            ? new($"{file} old {number}", $"{file} new {number}", number, number, DiffKind.Removed, DiffKind.Added)
            : new($"{file} {number}", $"{file} {number}", number, number, DiffKind.Context, DiffKind.Context);
        var first = new DiffBlock("a.cs", [.. Enumerable.Range(1, 30).Select(n => Line("a", n, n >= 29))]);
        var second = new DiffBlock("b.cs", [.. Enumerable.Range(1, 60).Select(n => Line("b", n, n <= 2))]);
        var surface = new DocumentSurface();
        surface.SetBlocks([first, second]);
        var window = Show(surface);
        try
        {
            surface.Focus();
            var jumps = new PlacementOracle(surface, ledger);
            const double line = 21;
            var firstTop = surface.RowExtent(0, 28).Top;
            var firstBottom = Bottom(0, 29);
            var secondTop = surface.RowExtent(1, 0).Top;
            Assert.IsGreaterThan(firstBottom + 0.5, secondTop, "The next file's header lies between the two changes.");
            Assert.IsTrue(PlacementOracle.IsChanged(second.Lines[0]) && PlacementOracle.IsChanged(second.Lines[1])
                && !PlacementOracle.IsChanged(second.Lines[2]), "The next file starts with a change two rows long.");
            Assert.IsGreaterThan(1.0, Math.Abs((firstTop + Bottom(1, 1)) / 2 - (firstTop + firstBottom) / 2),
                "Running on through the next file's first change would move the first change's middle.");

            jumps.Step("\\j", (0, 28), Placement.Center, "at the end of the first file");
            Assert.AreEqual((firstTop + firstBottom - surface.Viewport.Height) / 2, surface.Offset.Y, 0.5);

            surface.Offset = new(0, secondTop - line);
            jumps.Step("\\j", (1, 0), Placement.Center, "at the start of the next file");

            surface.Offset = new(0, secondTop - 2 * line);
            jumps.Step("\\j", (1, 0), Placement.NoTarget, "with nothing later");

            double Bottom(int block, int row) => surface.RowExtent(block, row) is var (top, height) ? top + height : 0;
        }
        finally
        {
            window.Close();
        }
    }

    private static void JumpToChangesNearTheViewsSize(PlacementLedger ledger)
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
            var jumps = new PlacementOracle(surface, ledger);
            var view = surface.Viewport.Height;
            var nearFitTop = surface.RowExtent(0, 100).Top;
            var nearFit = Bottom(124) - nearFitTop;
            Assert.IsTrue(nearFit < view && nearFit > view - 2 * 5 * line,
                "The change fits the view but not with the scroll margin around it.");
            jumps.Step("2\\j", (0, 100), Placement.Center, "to a change nearly filling the view", firstCountTarget: (0, 30));
            Assert.AreEqual(nearFitTop - (view - nearFit) / 2, surface.Offset.Y, 0.5, "A change that nearly fills the view is still centered.");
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
            Assert.IsTrue(4 * line > view / 4 + 0.5 && Bottom(31) - still < view * 3 / 4 - 0.5,
                "The change is inside the middle of the view, but closer to its top than the scroll margin.");
            jumps.Step("\\j", (0, 30), Placement.Keep, "in the middle of a short view");
            Assert.AreEqual(still, surface.Offset.Y, 0.5, "A change shown in the middle of a short view doesn't move it.");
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
            jumps.Step("2\\j", (0, 100), Placement.OversizedMargin, "moving down in a very short view");
            Assert.AreEqual(nearFitTop - margin, surface.Offset.Y, 0.5, "Moving down, a tall change starts at the shrunk margin.");

            var tallTop = surface.RowExtent(0, 160).Top;
            surface.Offset = new(0, tallTop - view + 2 * line);
            jumps.Step("\\j", (0, 160), Placement.OversizedMargin, "moving down again in a very short view");

            surface.Offset = new(0, nearFitTop + 4 * line);
            jumps.Step("\\k", (0, 100), Placement.OversizedMargin, "moving up in a very short view");
            Assert.AreEqual(nearFitTop - margin, surface.Offset.Y, 0.5, "Moving up, a tall change starts at the shrunk margin.");

            double Bottom(int row) => surface.RowExtent(0, row) is var (top, height) ? top + height : 0;
        }
        finally
        {
            window.Close();
        }
    }

    private static void JumpAcrossTheEdgesOfTheMiddle(PlacementLedger ledger)
    {
        const double line = 21;
        var wrapped = string.Join(" ", Enumerable.Repeat("wrapping", 8));
        bool IsChanged(int row) => row is (>= 40 and <= 42) or 80 or 81 or 120 or 121 or 198 or 199;
        var file = new DiffBlock("a.cs", [.. Enumerable.Range(0, 200).Select(row => Line(row == 41 ? wrapped : $"{row}", row, IsChanged(row)))]);
        var next = new DiffBlock("b.cs", [.. Enumerable.Range(0, 60).Select(row => Line($"b {row}", row, row < 2))]);
        var surface = new DocumentSurface();
        surface.SetBlocks([file, next]);
        var window = Show(surface);
        try
        {
            surface.SetAnnotations(file,
                [ThreadAfter(39, 1), ThreadAfter(41, 3), ThreadAfter(79, 1), ThreadAfter(121, 1)], []);
            Pump();
            surface.Focus();
            var jumps = new PlacementOracle(surface, ledger);
            var view = surface.Viewport.Height;
            var (top, firstHeight) = surface.RowExtent(0, 40);
            var lastTop = surface.RowExtent(0, 42).Top;
            var bottom = Bottom(0, 42);
            Assert.IsGreaterThan(line, surface.RowExtent(0, 41).Height, "The change's middle row wraps.");
            Assert.AreEqual(3, file.AnnotationLines(41), "A review thread sits between the change's rows.");
            Assert.AreEqual(1, file.AnnotationLines(39), "A review thread sits just before the change.");

            surface.Offset = new(0, lastTop + 10 - view * 3 / 4);
            var start = surface.Offset.Y;
            Assert.IsTrue(top - start > view / 4 + 0.5 && top + firstHeight - start < view * 3 / 4 - 0.5
                && lastTop - start < view * 3 / 4 - 0.5 && bottom - start > view * 3 / 4 + 0.5,
                "The change's first row is inside the middle of the view, but its last row crosses the middle's lower edge.");
            jumps.Step("\\j", (0, 40), Placement.Center, "to a change whose first row is in the middle but whose last isn't");
            Assert.AreEqual((top + bottom - view) / 2, surface.Offset.Y, 0.5);

            var upperTop = surface.RowExtent(0, 80).Top;
            surface.Offset = new(0, upperTop - view / 4 - 10);
            start = surface.Offset.Y;
            Assert.AreEqual(1, file.AnnotationLines(79), "A review thread sits just before the next change.");
            Assert.IsTrue(upperTop - start > view / 4 + 0.5 && upperTop - start < view / 4 + line - 0.5
                && Bottom(0, 81) - start < view * 3 / 4 - 0.5,
                "The next change is inside the middle, less than a row below its upper edge.");
            jumps.Step("\\j", (0, 80), Placement.Keep, "to a change just inside the middle's upper edge");
            Assert.AreEqual(start, surface.Offset.Y, 0.5);

            surface.Offset = new(0, lastTop - view / 4 - 10);
            start = surface.Offset.Y;
            Assert.IsTrue(top - start < view / 4 - 0.5 && lastTop - start > view / 4 + 0.5 && bottom - start < view * 3 / 4 - 0.5,
                "The change's last row is inside the middle of the view, but its first row crosses the middle's upper edge.");
            jumps.Step("\\k", (0, 40), Placement.Center, "moving up to a change whose last row is in the middle but whose first isn't");
            Assert.AreEqual((top + bottom - view) / 2, surface.Offset.Y, 0.5);

            jumps.Step("\\j", (0, 80), Placement.Center, "back down to a change below the view");

            var lowerBottom = Bottom(0, 121);
            surface.Offset = new(0, lowerBottom - view * 3 / 4 + 10);
            start = surface.Offset.Y;
            Assert.AreEqual(1, file.AnnotationLines(121), "A review thread follows the next change.");
            Assert.IsTrue(view * 3 / 4 - (lowerBottom - start) is > 0.5 and < line - 0.5
                && surface.RowExtent(0, 120).Top - start > view / 4 + 0.5,
                "The next change is inside the middle, less than a row above its lower edge.");
            jumps.Step("\\j", (0, 120), Placement.Keep, "to a change just inside the middle's lower edge");
            Assert.AreEqual(start, surface.Offset.Y, 0.5);

            var endBottom = Bottom(0, 199);
            surface.Offset = new(0, endBottom - view * 3 / 4 + 10);
            start = surface.Offset.Y;
            Assert.IsTrue(view * 3 / 4 - (endBottom - start) is > 0.5 and < line - 0.5
                && surface.RowExtent(0, 198).Top - start > view / 4 + 0.5 && Bottom(1, 1) - start > view * 3 / 4 + 0.5,
                "The change ending the file is inside the middle, but the next file's first change is below it.");
            jumps.Step("\\j", (0, 198), Placement.Keep, "to a change ending its file just inside the middle's lower edge");
            Assert.AreEqual(start, surface.Offset.Y, 0.5);

            double Bottom(int block, int row) => surface.RowExtent(block, row) is var (rowTop, height) ? rowTop + height : 0;
        }
        finally
        {
            window.Close();
        }
    }

    private static void JumpToChangesAroundTheViewsHeight(PlacementLedger ledger)
    {
        const double line = 21;
        var wrapped = string.Join(" ", Enumerable.Repeat("wrapping", 8));
        bool IsChanged(int row) => row is (>= 20 and <= 24) or (>= 50 and <= 52) or >= 97;
        var file = new DiffBlock("a.cs", [.. Enumerable.Range(0, 100).Select(row => Line(row == 20 ? wrapped : $"{row}", row, IsChanged(row)))]);
        var next = new DiffBlock("b.cs", [.. Enumerable.Range(0, 60).Select(row => Line($"b {row}", row, row < 2))]);
        var surface = new DocumentSurface();
        surface.SetBlocks([file, next]);
        var window = Show(surface);
        try
        {
            surface.SetAnnotations(file, [ThreadAfter(19, 1), ThreadAfter(20, 1)], []);
            Pump();
            var (tallTop, tallFirst) = surface.RowExtent(0, 20);
            var tall = Bottom(0, 24) - tallTop;
            // The shorter changes have three rows, with a thread between the first two bringing them a row short of the tall one.
            var inner = (int)Math.Round((tall - line - 3 * line) / line);
            surface.SetAnnotations(file,
            [
                ThreadAfter(19, 1), ThreadAfter(20, 1), ThreadAfter(49, 1), ThreadAfter(50, inner),
                ThreadAfter(97, inner), ThreadAfter(99, 1),
            ], []);
            Pump();
            window.Height += tall - line / 2 - surface.Viewport.Height;
            Pump();
            surface.Focus();
            var jumps = new PlacementOracle(surface, ledger);
            var view = surface.Viewport.Height;
            var margin = (view - tallFirst) / 2;
            var (nearTop, nearBottom, endTop, endBottom) = (surface.RowExtent(0, 50).Top, Bottom(0, 52), surface.RowExtent(0, 97).Top, Bottom(0, 99));
            Assert.IsGreaterThan(line, tallFirst, "The tall change's first row wraps.");
            Assert.AreEqual(1, file.AnnotationLines(20), "A review thread sits between the tall change's rows.");
            Assert.AreEqual(1, file.AnnotationLines(19), "A review thread sits just before the tall change.");
            Assert.IsTrue(tall - view is > 0.5 and < line - 0.5, "The tall change is taller than the view by less than a row.");
            Assert.IsTrue(margin < 5 * line - 0.5 && Math.Abs(margin - (view - line) / 2) > 0.5,
                "The view is short enough that the scroll margin depends on the height of a row, which isn't one line here.");
            Assert.IsTrue(view - (nearBottom - nearTop) is > 0.5 and < line - 0.5 && view - (endBottom - endTop) is > 0.5 and < line - 0.5,
                "Both shorter changes fit the view with less than a row to spare.");
            Assert.AreEqual(1, file.AnnotationLines(49), "A review thread sits just before the first shorter change.");
            Assert.AreEqual(1, file.AnnotationLines(99), "A review thread follows the change ending the file.");
            Assert.IsTrue(PlacementOracle.IsChanged(next.Lines[0]) && !PlacementOracle.IsChanged(next.Lines[2]),
                "The next file starts with a change.");

            jumps.Step("\\j", (0, 20), Placement.OversizedMargin, "to a change a little taller than a short view, whose first row wraps");
            Assert.AreEqual(tallTop - margin, surface.Offset.Y, 0.5, "The wrapped first row starts at the margin for its own height.");

            jumps.Step("\\j", (0, 50), Placement.Center, "to a change a little shorter than the view");
            Assert.AreEqual((nearTop + nearBottom - view) / 2, surface.Offset.Y, 0.5);

            jumps.Step("\\j", (0, 97), Placement.Center, "to a change a little shorter than the view that ends its file");
            Assert.AreEqual((endTop + endBottom - view) / 2, surface.Offset.Y, 0.5);

            Assert.IsGreaterThan(0.5, tallTop - margin, "The tall change's placement isn't limited by the document's start.");
            jumps.Step("2\\k", (0, 20), Placement.OversizedMargin, "moving up by a count to a tall change with a thread just before it");
            Assert.AreEqual(tallTop - margin, surface.Offset.Y, 0.5, "Moving up, the tall change's own first row starts at the margin.");

            double Bottom(int block, int row) => surface.RowExtent(block, row) is var (rowTop, height) ? rowTop + height : 0;
        }
        finally
        {
            window.Close();
        }
    }

    private static ProjectedDiffLine Line(string text, int row, bool changed) => changed
        ? new(text, text, row + 1, row + 1, DiffKind.Added, DiffKind.Added)
        : new(text, text, row + 1, row + 1, DiffKind.Context, DiffKind.Context);

    /// <summary>
    /// A review thread below <paramref name="row"/>, as made by <see cref="Line"/>, taking up <paramref name="lines"/> lines
    /// once the surface adds its gap around it.
    /// </summary>
    private static DiffAnnotation ThreadAfter(int row, int lines) => new(new Border { Height = lines * 21 - 12 }, row + 1, false);
}
