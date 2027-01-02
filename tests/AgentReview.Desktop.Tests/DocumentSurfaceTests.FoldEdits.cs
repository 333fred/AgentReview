using Avalonia.Controls;
using AgentReview.Core;
using AgentReview.Desktop.Editor;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private static readonly DiffViewOptions s_changedOnly = new(ChangedOnly: true);
    private static readonly DiffViewOptions s_changedOnlyInline = new(ChangedOnly: true, Inline: true);

    [TestMethod]
    public Task InsertThenBackspaceInLeadingFoldKeepsCaretOnFirstLine() => InFoldedEditableDiff(s_changedOnly, (surface, diff) =>
    {
        KeyInput.Send(surface, "gg");
        KeyInput.Send(surface, "i");
        KeyInput.Type(surface, "X");
        Assert.AreEqual("Xl1", diff.File!.GetRow(0));
        KeyInput.Send(surface, "<BS>");
        AssertEditedLineShown(surface, diff, 1);
    });

    [TestMethod]
    public Task UndoInMiddleFoldKeepsCaretOnItsLine() => InFoldedEditableDiff(s_changedOnly, (surface, diff) =>
    {
        KeyInput.Send(surface, "90Gxu");
        AssertEditedLineShown(surface, diff, 90);
    });

    [TestMethod]
    public Task SameCharacterReplaceInTrailingFoldKeepsCaretOnLastLine() => InFoldedEditableDiff(s_changedOnly, (surface, diff) =>
    {
        KeyInput.Send(surface, "Grl");
        AssertEditedLineShown(surface, diff, 300);
    });

    [TestMethod]
    public Task EditStartedOffScreenInFoldScrollsCaretOnScreen() => InFoldedEditableDiff(s_changedOnly, (surface, diff) =>
    {
        KeyInput.Send(surface, "G");
        Pump();
        surface.Offset = new(0, 0);
        Pump();
        var before = surface.CaretBounds();
        Assert.IsTrue(before is null || before.Value.Bottom <= 0 || before.Value.Top >= surface.Viewport.Height,
            $"The caret starts off screen: {before}.");
        KeyInput.Send(surface, "rl");
        AssertEditedLineShown(surface, diff, 300);
    });

    [TestMethod]
    public Task LaterEditClosesTheLineAnEditOpened() => InFoldedEditableDiff(s_changedOnly, (surface, diff) =>
    {
        KeyInput.Send(surface, "90Gxu");
        AssertEditedLineShown(surface, diff, 90);

        // Deleting a line above moves the opened line to 89; neither it nor whatever is now line 90 stays open.
        KeyInput.Send(surface, "70Gdd");
        Pump();
        AssertCaretOnRowOf(surface, diff, 70, "after deleting a line");
        AssertRows(diff, null, "after deleting a line");
        surface.RediffNow();
        Pump();
        AssertCaretOnRowOf(surface, diff, 70, "after the rediff");
        AssertRows(diff, null, "after the rediff");
    });

    [TestMethod]
    public Task EditThatChangesNothingOpensNoLine() => InFoldedEditableDiff(s_changedOnly, (surface, diff) =>
    {
        KeyInput.Send(surface, "100Gu");
        Pump();
        AssertRows(diff, null, "after undo with nothing to undo");
        KeyInput.Send(surface, "200G");
        Pump();
        AssertRows(diff, null, "after moving into another fold");
        Assert.IsTrue(diff.Lines[surface.CursorPosition.Row].IsHeader, "Moving into a fold doesn't open it.");
    });

    [TestMethod]
    public Task OpenedLineStaysOpenAcrossChangedOnlyToggle() => InFoldedEditableDiff(s_changedOnly, (surface, diff) =>
    {
        KeyInput.Send(surface, "90Gxu");
        AssertEditedLineShown(surface, diff, 90);

        surface.SetDiffView([diff], new());
        Pump();
        surface.SetDiffView([diff], s_changedOnly);
        Pump();
        AssertCaretOnRowOf(surface, diff, 90, "after showing every line and folding again");
        AssertRows(diff, 90, "after showing every line and folding again");
    });

    [TestMethod]
    public Task InsertThenBackspaceInInlineFoldKeepsCaretOnItsLine() => InFoldedEditableDiff(s_changedOnlyInline, (surface, diff) =>
    {
        KeyInput.Send(surface, "90G");
        KeyInput.Send(surface, "i");
        KeyInput.Type(surface, "X");
        Assert.AreEqual("Xl90", diff.File!.GetRow(89));
        KeyInput.Send(surface, "<BS><Esc>");
        AssertEditedLineShown(surface, diff, 90);

        surface.SetDiffView([diff], s_changedOnly);
        Pump();
        AssertRows(diff, 90, "in split view");
        surface.SetDiffView([diff], s_changedOnlyInline);
        Pump();
        AssertRows(diff, 90, "back in inline view");

        KeyInput.Send(surface, "60Gx");
        Pump();
        AssertCaretOnRowOf(surface, diff, 60, "after editing a changed line");
        AssertRows(diff, null, "after editing a changed line");
    });

    /// <summary>
    /// Runs <paramref name="test"/> on a 300-line file changed at lines 60, 120, 180, 240 and 290, edited through its
    /// diff under <paramref name="view"/> in a window shorter than the rows.
    /// </summary>
    private async Task InFoldedEditableDiff(DiffViewOptions view, Action<DocumentSurface, DiffBlock> test)
    {
        var root = Directory.CreateTempSubdirectory("cw-fold-edit").FullName;
        try
        {
            var right = Enumerable.Range(1, 300).Select(i => $"l{i}").ToArray();
            var left = right.ToArray();
            foreach (var changed in new[] { 60, 120, 180, 240, 290 })
                left[changed - 1] = $"old{changed}";
            await File.WriteAllTextAsync(Path.Combine(root, "f.cs"), string.Join("\n", right), TestContext.CancellationToken);
            var file = await LocalTextFile.LoadAsync(root, "f.cs", 100_000, TestContext.CancellationToken);
            await s_session.Dispatch(() =>
            {
                var diff = new DiffBlock("f.cs", LineDiff.Rows(left, right));
                diff.ShowWholeFile(diff.SourceLines);
                diff.AttachFile(new CodeBlock(file));
                var surface = new DocumentSurface();
                surface.SetBlocks([diff]);
                surface.SetDiffView([diff], view);
                var window = Show(surface);
                window.Height = 300;
                try
                {
                    surface.Focus();
                    Pump();
                    Assert.IsGreaterThan(surface.Viewport.Height, surface.Extent.Height, "The rows don't fit the window.");
                    test(surface, diff);
                }
                finally
                {
                    window.Close();
                }
            }, TestContext.CancellationToken);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Checks an edit left <paramref name="line"/> as in the base, open in its fold under an on-screen caret, before and after a rediff.</summary>
    private static void AssertEditedLineShown(DocumentSurface surface, DiffBlock diff, int line)
    {
        Pump();
        Assert.AreEqual($"l{line}", diff.File!.GetRow(line - 1), "The edit leaves the line as it was in the base.");
        foreach (var when in new[] { "after the edit", "after the rediff" })
        {
            if (when == "after the rediff")
            {
                surface.RediffNow();
                Pump();
            }

            AssertCaretOnRowOf(surface, diff, line, when);
            var caret = surface.CaretBounds()!.Value;
            Assert.IsTrue(caret.Top >= 0 && caret.Bottom <= surface.Viewport.Height,
                $"The caret {caret} is on screen in {surface.Viewport} {when}.");
            AssertRows(diff, line, when);
        }
    }

    private static void AssertCaretOnRowOf(DocumentSurface surface, DiffBlock diff, int line, string when)
    {
        var caret = surface.CaretBounds();
        Assert.IsNotNull(caret, $"The caret is drawn {when}.");
        var row = surface.RowAt(caret.Value.Center);
        Assert.IsNotNull(row, $"The caret is over a row {when}.");
        Assert.IsFalse(diff.Lines[row.Value].IsHeader, $"The caret is drawn on a fold {when}.");
        Assert.AreEqual(line, diff.Lines[row.Value].RightNumber, $"The caret is drawn on the line's row {when}.");
    }

    /// <summary>Checks the diff shows the lines its changes do, plus <paramref name="opened"/> and its context.</summary>
    private static void AssertRows(DiffBlock diff, int? opened, string when)
    {
        var ordinary = new DiffBlock(diff.Title, diff.SourceLines);
        ordinary.SetView(diff.View);
        var expected = ordinary.Lines.Select(row => row.RightNumber).OfType<int>().ToHashSet();
        if (opened is { } line)
        {
            for (var context = Math.Max(1, line - DiffViewOptions.Context); context <= Math.Min(300, line + DiffViewOptions.Context); context++)
                expected.Add(context);
        }

        CollectionAssert.AreEquivalent(expected.Order().ToArray(),
            diff.Lines.Select(row => row.RightNumber).OfType<int>().Distinct().Order().ToArray(), $"The shown lines {when}.");
    }
}
