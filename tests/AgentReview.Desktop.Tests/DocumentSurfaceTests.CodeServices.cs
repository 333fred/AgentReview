using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using AgentReview.Core;
using AgentReview.Core.Text;
using AgentReview.Desktop.Editor;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    [TestMethod]
    public Task SelectingAcrossInlayHintsCopiesOnlyTheFilesText() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        var code = new CodeBlock("source.cs", "var count = Add(1, 2);");
        surface.SetBlocks([code]);
        surface.SetInlays(code, new Dictionary<int, IReadOnlyList<Inlay>> { [0] = [new(16, "a: "), new(19, "b: ")] });
        var window = Show(surface);
        try
        {
            Pump();
            var section = surface.GetSectionBounds(0);
            using var drawn = new TextLayout("var count = Add(a: 1, b: 2);", Typeface.Default, 13, Brushes.White, lineHeight: 21);
            var y = section.Top + 54;
            var start = At(section.Left + 58 + drawn.HitTestTextPosition(19).X, y);
            var end = At(section.Left + 58 + drawn.HitTestTextPosition(26).X, y);

            window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left, RawInputModifiers.None);
            Assert.AreEqual("1, 2", surface.GetSelectedText());

            Point At(double x, double top) => surface.TranslatePoint(new Point(x, top), window)!.Value;
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CheckoutDiffInlaysAdjustSelectionOnlyOnEditableRows(bool inline)
    {
        var root = Directory.CreateTempSubdirectory("cw-diff-inlays").FullName;
        try
        {
            const string right = "Add(1, 2);";
            const string left = "Add(3, 4);";
            var token = TestContext.CancellationToken;
            await File.WriteAllTextAsync(Path.Combine(root, "f.cs"), right, token);
            var file = await LocalTextFile.LoadAsync(root, "f.cs", 1000, token);
            await s_session.Dispatch(() =>
            {
                var code = new CodeBlock(file);
                var diff = new DiffBlock("f.cs", LineDiff.Rows([left], [right]));
                diff.ShowWholeFile(diff.SourceLines);
                diff.AttachFile(code);
                diff.SetView(new(Inline: inline));
                var surface = new DocumentSurface();
                surface.SetBlocks([diff]);
                surface.SetInlays(code, new Dictionary<int, IReadOnlyList<Inlay>> { [0] = [new(4, "a: "), new(7, "b: ")] });
                var window = Show(surface);
                try
                {
                    var section = surface.GetSectionBounds(0);
                    var rightX = inline ? section.Left + 116 : section.Center.X + 58;
                    var leftX = section.Left + (inline ? 116 : 58);
                    var rightY = section.Top + 54 + 21 * diff.RowOf(1, left: false);
                    var leftY = section.Top + 54 + 21 * diff.RowOf(1, left: true);

                    Assert.AreEqual("1, 2", Drag("Add(a: 1, b: 2);", rightX, rightY, 7, 14));
                    Assert.AreEqual("3, 4", Drag(left, leftX, leftY, 4, 8));

                    surface.IsReadOnly = true;
                    Pump();
                    Assert.AreEqual("1, 2", Drag(right, rightX, rightY, 4, 8));
                }
                finally
                {
                    window.Close();
                }

                string Drag(string drawn, double x, double y, int start, int end)
                {
                    using var layout = new TextLayout(drawn, Typeface.Default, 13, Brushes.White, lineHeight: 21);
                    Point At(int index) => surface.TranslatePoint(new Point(x + layout.HitTestTextPosition(index).X, y), window)!.Value;
                    window.MouseDown(At(start), MouseButton.Left, RawInputModifiers.None);
                    window.MouseMove(At(end), RawInputModifiers.LeftMouseButton);
                    window.MouseUp(At(end), MouseButton.Left, RawInputModifiers.None);
                    return surface.GetSelectedText();
                }
            }, token);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task OverwideCheckoutDiffInlaysLeaveTheirLineInThePane()
    {
        var root = Directory.CreateTempSubdirectory("cw-diff-wide-inlay").FullName;
        try
        {
            const string right = "Foo bar;";
            var token = TestContext.CancellationToken;
            await File.WriteAllTextAsync(Path.Combine(root, "f.cs"), right, token);
            var file = await LocalTextFile.LoadAsync(root, "f.cs", 1000, token);
            await s_session.Dispatch(() =>
            {
                var code = new CodeBlock(file);
                var diff = new DiffBlock("f.cs", LineDiff.Rows(["Foo baz;"], [right]));
                diff.ShowWholeFile(diff.SourceLines);
                diff.AttachFile(code);
                var surface = new DocumentSurface();
                surface.SetBlocks([diff]);
                surface.SetInlays(code, new Dictionary<int, IReadOnlyList<Inlay>> { [0] = [new(0, new string('T', 94) + " ")] });
                var window = Show(surface);
                try
                {
                    var section = surface.GetSectionBounds(0);
                    var y = section.Top + 54 + 21 * diff.RowOf(1, left: false);
                    var end = At(section.Right - 5);
                    window.MouseDown(end, MouseButton.Left, RawInputModifiers.None);
                    window.MouseMove(At(section.Center.X + 58), RawInputModifiers.LeftMouseButton);
                    window.MouseUp(At(section.Center.X + 58), MouseButton.Left, RawInputModifiers.None);
                    Assert.AreEqual(right, surface.GetSelectedText(), "The hint shortens so the line's text shares its first visual line.");

                    Point At(double x) => surface.TranslatePoint(new Point(x, y), window)!.Value;
                }
                finally
                {
                    window.Close();
                }
            }, token);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void ShortenedInlaysKeepSurrogatePairsWhole() =>
        Assert.AreEqual("A…", TextWrap.FitInlays([new(0, "A\U0001D518LongType")], 10)![0].Text);

    [TestMethod]
    public async Task EditableInlineDiffCaretFollowsTheRowItIsOn()
    {
        var root = Directory.CreateTempSubdirectory("cw-diff-caret").FullName;
        try
        {
            var wrapping = string.Join(' ', Enumerable.Repeat("word", 60));
            var token = TestContext.CancellationToken;
            await File.WriteAllTextAsync(Path.Combine(root, "f.cs"), $"{wrapping}\nx", token);
            var file = await LocalTextFile.LoadAsync(root, "f.cs", 10_000, token);
            await s_session.Dispatch(() =>
            {
                var code = new CodeBlock(file);
                var diff = new DiffBlock("f.cs", LineDiff.Rows(["gone", wrapping, "x"], [wrapping, "x"]));
                diff.ShowWholeFile(diff.SourceLines);
                diff.AttachFile(code);
                diff.SetView(new(Inline: true));
                var surface = new DocumentSurface();
                surface.SetBlocks([diff]);
                var window = Show(surface);
                try
                {
                    var assist = new Border { Width = 40, Height = 10 };
                    surface.MoveCaretTo(diff, 0, 0);
                    surface.ShowAssist(assist);
                    Pump();
                    var start = assist.Bounds.Y;
                    surface.MoveCaretTo(diff, 0, wrapping.Length - 1);
                    surface.ShowAssist(assist);
                    Pump();
                    Assert.IsGreaterThan(start, assist.Bounds.Y, "The caret at the end of the wrapped line sits on its last visual line.");
                }
                finally
                {
                    window.Close();
                }
            }, token);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void FormattingEditsKeepTheCaretByItsText()
    {
        // "if(x){y;}" formatted to "if (x) { y; }", with the caret on y.
        IReadOnlyList<(int, int, string)> spans = [(2, 2, " "), (5, 5, " "), (6, 6, " "), (8, 8, " ")];
        Assert.AreEqual(9, ReviewWindow.MapOffset(6, spans), "Edits at the caret land before it.");
        Assert.AreEqual(0, ReviewWindow.MapOffset(0, spans));
        Assert.AreEqual(13, ReviewWindow.MapOffset(9, spans));
        Assert.AreEqual(4, ReviewWindow.MapOffset(5, [(2, 8, "ab")]), "Within a replaced span, the caret stays inside it.");
    }

    [TestMethod]
    public void SnippetTabstopsFollowEdits()
    {
        // "${1:a}${2:b} ${3:c}" with 1 current: typing at its end joins it, and pushes 2 along rather than growing it.
        var marks = new List<ReviewWindow.SnippetMark> { new(1, 0, 1), new(2, 1, 2), new(3, 3, 4), new(0, 4, 4) };
        var document = new VersionedDocument("ab c");
        document.Changed += edit => ReviewWindow.TrackSnippetEdit(marks, marks[0], edit);
        document.Insert(1, "xy");
        Assert.AreEqual("axy", Text(marks[0]));
        Assert.AreEqual("b", Text(marks[1]));
        Assert.AreEqual("c", Text(marks[2]));
        Assert.AreEqual(document.TextLength, marks[3].Start);

        // Replacing a placeholder leaves it empty where it was, and typing fills it.
        document.Replace(marks[0].Start, marks[0].End - marks[0].Start, "");
        document.Insert(0, "z");
        Assert.AreEqual("z", Text(marks[0]));
        Assert.AreEqual("b", Text(marks[1]));

        // Typing in a placeholder grows the one it's inside.
        var outer = new ReviewWindow.SnippetMark(1, 0, 3);
        var inner = new ReviewWindow.SnippetMark(2, 0, 1) { Parent = outer };
        var nested = new VersionedDocument("a b");
        nested.Changed += edit => ReviewWindow.TrackSnippetEdit([outer, inner], inner, edit);
        nested.Insert(1, "!");
        Assert.AreEqual((0, 2, 0, 4), (inner.Start, inner.End, outer.Start, outer.End));

        string Text(ReviewWindow.SnippetMark mark) => document.GetText(mark.Start, mark.End - mark.Start);
    }

    [TestMethod]
    public void SnippetMirrorCopiesStayTheMirrors()
    {
        // "$1$1": typing in the first, then copying it to the second as the second's own edit, keeps them apart.
        var first = new ReviewWindow.SnippetMark(1, 0, 0);
        var mirror = new ReviewWindow.SnippetMark(1, 0, 0);
        var owner = first;
        var document = new VersionedDocument("");
        document.Changed += edit => ReviewWindow.TrackSnippetEdit([first, mirror], owner, edit);
        document.Insert(0, "b");
        owner = mirror;
        document.Insert(mirror.Start, "b");
        Assert.AreEqual((0, 1, 1, 2), (first.Start, first.End, mirror.Start, mirror.End));

        owner = first;
        document.Insert(1, "c");
        owner = mirror;
        document.Replace(mirror.Start, mirror.End - mirror.Start, "bc");
        Assert.AreEqual("bcbc", document.Text);
        Assert.AreEqual((0, 2, 2, 4), (first.Start, first.End, mirror.Start, mirror.End));
    }

    [TestMethod]
    public void SnippetStopsAtOneOffsetKeepTheirOrder()
    {
        // "$2$1$0": what's typed for 1 comes after 2's place, and then what's typed for 2 goes before it.
        var one = new ReviewWindow.SnippetMark(1, 0, 0) { Sequence = 1 };
        var two = new ReviewWindow.SnippetMark(2, 0, 0) { Sequence = 0 };
        var end = new ReviewWindow.SnippetMark(0, 0, 0) { Sequence = 2 };
        var current = one;
        var document = new VersionedDocument("");
        document.Changed += edit => ReviewWindow.TrackSnippetEdit([one, two, end], current, edit);
        document.Insert(0, "A");
        current = two;
        document.Insert(two.Start, "B");
        Assert.AreEqual("BA", document.Text);
        Assert.AreEqual((0, 1, 1, 2, 2), (two.Start, two.End, one.Start, one.End, end.Start));
    }

    [TestMethod]
    public void InlayHintsMoveWithTheLinesAroundThem()
    {
        // A line break typed on line 3 moves what's below it down and drops line 3's hints.
        Assert.AreEqual(2, ReviewWindow.MovedLine(2, 3, removed: 0, added: 1, wholeLines: false));
        Assert.IsNull(ReviewWindow.MovedLine(3, 3, removed: 0, added: 1, wholeLines: false));
        Assert.AreEqual(6, ReviewWindow.MovedLine(5, 3, removed: 0, added: 1, wholeLines: false));

        // A line opened above line 3 (Vim's O) pushes line 3 down intact.
        Assert.AreEqual(4, ReviewWindow.MovedLine(3, 3, removed: 0, added: 1, wholeLines: true));

        // Undoing that, deleting lines 3 to 6 whole, drops what was on them and moves the rest up.
        Assert.IsNull(ReviewWindow.MovedLine(3, 3, removed: 4, added: 0, wholeLines: true));
        Assert.AreEqual(3, ReviewWindow.MovedLine(7, 3, removed: 4, added: 0, wholeLines: true));

        // Deleting lines 4 and 5 into line 3 drops what was on them and moves the rest up.
        Assert.IsNull(ReviewWindow.MovedLine(5, 3, removed: 2, added: 0, wholeLines: false));
        Assert.AreEqual(4, ReviewWindow.MovedLine(6, 3, removed: 2, added: 0, wholeLines: false));
    }
}
