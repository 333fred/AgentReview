using AgentReview.Core;
using AgentReview.Desktop.Editor;

namespace AgentReview.Desktop.Tests;

/// <summary>Where a test declares a jump to a change leaves the view.</summary>
internal enum Placement { Keep, Center, OversizedMargin, ClampStart, ClampEnd, NoTarget }

/// <summary>Plausible wrong ways to place the view after a jump, each matching a mistake the product could make.</summary>
internal enum Rival
{
    Keep,
    CenterRun,
    CenterCursorRow,
    CenterLogicalRows,
    RunIntoNextFile,
    CenterWithoutThreadsBetween,
    CenterWithTrailingThread,
    CenterFirstCountTarget,
    FixedMargin,
    ThenScrolloff,
    RevealCurrentChange,
    ScrolloffCurrentRow,
    StaysInFile,
    StopsInFoldedFile,
}

/// <summary>
/// Records which rivals some jump told apart from its declared placement, so fixtures that can't catch a wrong rule fail.
/// </summary>
/// <remarks>
/// Pairs left out of the requirement, and why:
/// <list type="bullet">
/// <item>Oversized × Keep: a run taller than the view is never fully shown, so a rule that leaves shown runs alone can't keep it.</item>
/// <item>Oversized × ThenScrolloff: its first row already sits at the scroll margin, so the cursor's reveal leaves it there.</item>
/// <item>Oversized or Keep × the centering variants: neither placement centers, so how an extent is measured doesn't reach them.</item>
/// <item>Clamps × the centering variants and ThenScrolloff: each also stops at the same end of the document.</item>
/// <item>NoTarget × target rivals: there is no new target; only the current change's reveals are plausible.</item>
/// <item>Keep, Oversized or clamps × StaysInFile and StopsInFoldedFile: the jumps between files these fixtures make all center.</item>
/// <item>A rival required in one direction only: the wrong rule doesn't depend on direction, so one direction's step shows it.</item>
/// </list>
/// </remarks>
internal sealed class PlacementLedger
{
    private static readonly string[] s_required =
    [
        .. new[]
        {
            Rival.Keep, Rival.CenterCursorRow, Rival.RunIntoNextFile, Rival.CenterWithoutThreadsBetween,
            Rival.CenterWithTrailingThread, Rival.CenterFirstCountTarget, Rival.ThenScrolloff, Rival.StaysInFile,
            Rival.StopsInFoldedFile,
        }.Select(rival => Key(Placement.Center, down: true, rival)),
        .. new[]
        {
            Rival.CenterLogicalRows, Rival.CenterFirstCountTarget, Rival.StaysInFile, Rival.StopsInFoldedFile,
        }.Select(rival => Key(Placement.Center, down: false, rival)),
        Key(Placement.Keep, down: true, Rival.CenterRun),
        Key(Placement.Keep, down: true, Rival.ThenScrolloff),
        Key(Placement.OversizedMargin, down: true, Rival.CenterRun),
        Key(Placement.OversizedMargin, down: true, Rival.FixedMargin),
        Key(Placement.OversizedMargin, down: false, Rival.CenterRun),
        Key(Placement.OversizedMargin, down: false, Rival.FixedMargin),
        Key(Placement.ClampStart, down: false, Rival.Keep),
        Key(Placement.ClampEnd, down: true, Rival.Keep),
        Key(Placement.NoTarget, down: true, Rival.RevealCurrentChange),
        Key(Placement.NoTarget, down: true, Rival.ScrolloffCurrentRow),
        Key(Placement.NoTarget, down: false, Rival.RevealCurrentChange),
        Key(Placement.NoTarget, down: false, Rival.ScrolloffCurrentRow),
    ];

    private readonly HashSet<string> _covered = [];

    internal void Add(Placement placement, bool down, Rival rival) => _covered.Add(Key(placement, down, rival));

    internal static string Key(Placement placement, bool down, Rival rival) => $"{placement}{(down ? "↓" : "↑")}×{rival}";

    internal void AssertCovered() =>
        Assert.AreEqual("", string.Join(", ", s_required.Where(key => !_covered.Contains(key))),
            "No jump tells these placements apart from the wrong rule beside them.");
}

/// <summary>
/// Drives jumps between changes with the declared placement, checking the view lands there and recording which wrong
/// rules would have landed elsewhere. Rules are reimplemented from rendered geometry, not read from the product.
/// </summary>
internal sealed class PlacementOracle
{
    private const double Line = 21;
    private readonly DocumentSurface _surface;
    private readonly PlacementLedger _ledger;
    private string? _status;

    public PlacementOracle(DocumentSurface surface, PlacementLedger ledger)
    {
        _surface = surface;
        _ledger = ledger;
        surface.StatusChanged += text => _status = text;
    }

    private double View => _surface.Viewport.Height;

    private double Max => Math.Max(0, _surface.Extent.Height - View);

    private double Clamp(double y) => Math.Clamp(y, 0, Max);

    private double Margin(double rowHeight) => Math.Clamp((View - rowHeight) / 2, 0, 5 * Line);

    /// <summary>Sends <paramref name="keys"/>, which end in <c>\j</c> or <c>\k</c>, and checks the declared placement.</summary>
    /// <param name="under">The placement a clamp limits.</param>
    /// <param name="firstCountTarget">Where a count's first jump stops.</param>
    public double Step(string keys, (int Block, int Row) target, Placement placement, string because,
        Placement under = Placement.Center, (int Block, int Row)? firstCountTarget = null)
    {
        Assert.AreEqual(0, Clamp(-1));
        Assert.AreEqual(Max, Clamp(Max + 1));
        var start = _surface.Offset.Y;
        var from = _surface.CursorPosition;
        var down = keys.EndsWith('j');
        var (top, bottom) = Run(target);
        var firstHeight = _surface.RowExtent(target.Block, target.Row).Height;
        var inBand = top >= start + View / 4 && bottom <= start + View * 3 / 4;
        var fullyShown = top >= start && bottom <= start + View;
        var center = (top + bottom - View) / 2;
        var oversized = top - Margin(firstHeight);
        var underlying = placement is Placement.ClampStart or Placement.ClampEnd ? under : placement;

        switch (underlying)
        {
            case Placement.Keep:
                Assert.IsTrue(inBand, $"The change is inside the middle of the view {because}.");
                break;
            case Placement.Center:
                Assert.IsTrue(bottom - top <= View && !inBand, $"The change fits but starts outside the middle {because}.");
                break;
            case Placement.OversizedMargin:
                Assert.IsGreaterThan(View, bottom - top, $"The change is taller than the view {because}.");
                break;
            case Placement.NoTarget:
                Assert.AreEqual(from, target, $"There is nowhere to move {because}.");
                break;
        }

        var unclamped = underlying == Placement.OversizedMargin ? oversized : center;
        var expected = placement switch
        {
            Placement.Keep or Placement.NoTarget => start,
            Placement.Center or Placement.OversizedMargin => unclamped,
            Placement.ClampStart => 0,
            _ => Max,
        };
        if (placement is Placement.Center or Placement.OversizedMargin)
            Assert.IsTrue(unclamped > 0.5 && unclamped < Max - 0.5, $"The document's ends don't limit the view {because}.");
        if (placement == Placement.ClampStart)
            Assert.IsLessThan(-0.5, unclamped, $"The placement would go above the document {because}.");
        if (placement == Placement.ClampEnd)
            Assert.IsGreaterThan(Max + 0.5, unclamped, $"The placement would go below the document {because}.");

        var rivals = Rivals().Select(rival => (Rival: rival.Item1, Target: target, Offset: rival.Item2))
            .Concat(TargetRivals()).ToList();
        foreach (var rival in rivals)
        {
            if (rival.Target != target || Math.Abs(Clamp(rival.Offset) - expected) > 0.5)
                _ledger.Add(placement, down, rival.Rival);
        }

        _status = null;
        KeyInput.Send(_surface, keys);
        var cursor = _surface.CursorPosition;
        var actual = _surface.Offset.Y;
        var matching = string.Join(", ", rivals
            .Where(r => r.Target == cursor && Math.Abs(Clamp(r.Offset) - actual) <= 0.5)
            .Select(r => r.Rival));
        var step = $"a {placement}{(down ? "↓" : "↑")} step; placed as: {(matching.Length > 0 ? matching : "no known rule")}";
        Assert.AreEqual(target, cursor, $"The cursor moves {because} ({step}).");
        Assert.AreEqual(expected, actual, 0.5, $"The view is placed {because} ({step}).");
        var (rowTop, rowHeight) = _surface.RowExtent(target.Block, target.Row);
        Assert.IsTrue(rowTop >= _surface.Offset.Y - 0.5 && rowTop + rowHeight <= _surface.Offset.Y + View + 0.5,
            $"The cursor's row is shown {because}.");
        Assert.AreEqual(placement == Placement.NoTarget ? down ? "No later changes." : "No earlier changes." : null, _status,
            because);
        return _surface.Offset.Y;

        // Searches that pick the wrong target, read only from the displayed rows and the order of the blocks.
        IEnumerable<(Rival Rival, (int Block, int Row) Target, double Offset)> TargetRivals()
        {
            if (placement == Placement.NoTarget || target.Block == from.Block)
                yield break;

            yield return (Rival.StaysInFile, from, start);
            var crossed = down
                ? Enumerable.Range(from.Block + 1, target.Block - from.Block - 1)
                : Enumerable.Range(target.Block + 1, from.Block - target.Block - 1).Reverse();
            // A folded file shows only its first row, so a search ignoring the fold stops there only if that row changed.
            foreach (var block in crossed)
            {
                if (_surface.Blocks[block] is DiffBlock { IsCollapsed: true } folded && folded.Lines.Count > 0
                    && IsChanged(folded.Lines[0]))
                {
                    var (rowTop, rowHeight) = _surface.RowExtent(block, 0);
                    var shown = rowTop >= start + View / 4 && rowTop + rowHeight <= start + View * 3 / 4;
                    yield return (Rival.StopsInFoldedFile, (block, 0), shown ? start : (2 * rowTop + rowHeight - View) / 2);
                    yield break;
                }
            }
        }

        IEnumerable<(Rival, double)> Rivals()
        {
            if (placement == Placement.NoTarget)
            {
                yield return (Rival.RevealCurrentChange, bottom - top > View ? oversized : inBand ? start : center);
                yield return (Rival.ScrolloffCurrentRow, Scrolloff(from, start));
                yield break;
            }

            if (placement != Placement.Keep && fullyShown)
                yield return (Rival.Keep, start);
            if (underlying is Placement.Keep or Placement.OversizedMargin)
                yield return (Rival.CenterRun, center);
            if (underlying == Placement.OversizedMargin)
                yield return (Rival.FixedMargin, top - 5 * Line);
            if (underlying == Placement.Center)
            {
                yield return (Rival.CenterCursorRow, top + firstHeight / 2 - View / 2);
                var diff = (DiffBlock)_surface.Blocks[target.Block];
                var last = RunEnd(diff, target.Row);
                yield return (Rival.CenterLogicalRows, top + (last - target.Row + 1) * Line / 2 - View / 2);
                var threadsBetween = Enumerable.Range(target.Row, last - target.Row).Sum(diff.AnnotationLines) * Line;
                if (threadsBetween > 0)
                    yield return (Rival.CenterWithoutThreadsBetween, center - threadsBetween / 2);
                if (diff.AnnotationLines(last) is > 0 and var trailing)
                    yield return (Rival.CenterWithTrailingThread, center + trailing * Line / 2);
                if (last == diff.Lines.Count - 1 && target.Block + 1 < _surface.Blocks.Count
                    && _surface.Blocks[target.Block + 1] is DiffBlock { IsCollapsed: false } next
                    && next.Lines.Count > 0 && IsChanged(next.Lines[0]))
                    yield return (Rival.RunIntoNextFile, (top + Run((target.Block + 1, 0)).Bottom - View) / 2);
                if (placement == Placement.Center && firstCountTarget is { } first)
                    yield return (Rival.CenterFirstCountTarget, Run(first) is var (firstTop, firstBottom)
                        ? (firstTop + firstBottom - View) / 2 : 0);
            }

            yield return (Rival.ThenScrolloff, Scrolloff(target, Clamp(expected)));
        }
    }

    /// <summary>Where the cursor's usual reveal would move the view from <paramref name="offset"/>.</summary>
    private double Scrolloff((int Block, int Row) row, double offset)
    {
        var (y, height) = _surface.RowExtent(row.Block, row.Row);
        var margin = Margin(height);
        if (y - margin < offset)
            return y - margin;
        if (y + height + margin > offset + View)
            return Math.Min(y - margin, y + height + margin - View);
        return offset;
    }

    /// <summary>The rendered top and bottom of the run of changed rows starting at <paramref name="start"/>.</summary>
    private (double Top, double Bottom) Run((int Block, int Row) start)
    {
        var last = RunEnd((DiffBlock)_surface.Blocks[start.Block], start.Row);
        var (lastTop, lastHeight) = _surface.RowExtent(start.Block, last);
        return (_surface.RowExtent(start.Block, start.Row).Top, lastTop + lastHeight);
    }

    private static int RunEnd(DiffBlock diff, int row)
    {
        while (row + 1 < diff.Lines.Count && IsChanged(diff.Lines[row + 1]))
            row++;
        return row;
    }

    internal static bool IsChanged(ProjectedDiffLine line) => !line.IsHeader
        && (line.LeftKind is DiffKind.Added or DiffKind.Removed || line.RightKind is DiffKind.Added or DiffKind.Removed);
}
