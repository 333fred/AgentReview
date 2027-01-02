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

/// <summary>A point where the placement rule reads a measurement of the change.</summary>
/// <remarks>
/// The rule: a run taller than the view (<see cref="Threshold"/>) puts its first row (<see cref="OversizedTop"/>) at the
/// scroll margin for that row's height (<see cref="MarginRow"/>); otherwise a run reaching above a quarter of the view
/// (<see cref="BandTop"/>) or below three quarters (<see cref="BandBottom"/>) is centered on its middle
/// (<see cref="Midpoint"/>), and any other stays put.
/// </remarks>
internal enum DecisionPoint { Threshold, BandTop, BandBottom, Midpoint, OversizedTop, MarginRow }

/// <summary>A measurement code could read by mistake in place of the one the rule reads.</summary>
internal enum Substitute
{
    TopAtLastRow,
    TopAtRowBefore,
    TopWithThreadBefore,
    TopInLogicalRows,
    BottomAtFirstRow,
    BottomAtLastRowTop,
    BottomAtRowBeforeLast,
    BottomInLogicalRows,
    BottomWithoutThreadsBetween,
    BottomAtRowAfter,
    BottomWithTrailingThread,
    BottomIntoNextFile,
    MarginForLineHeight,
    MarginForLastRow,
    MarginForWholeRun,
}

/// <summary>The measurement of a run that a substitute stands in for.</summary>
internal enum Edge { Top, Bottom, RowHeight }

/// <summary>
/// Records which rivals some jump told apart from its declared placement, so fixtures that can't catch a wrong rule fail.
/// </summary>
/// <remarks>
/// Named rivals left out of the requirement, and why:
/// <list type="bullet">
/// <item>Oversized × Keep: a run taller than the view is never fully shown, so no step offers leaving it alone.</item>
/// <item>Oversized × ThenScrolloff: the cursor's reveal leaves a row sitting exactly at its scroll margin where it is.</item>
/// <item>Keep, Oversized or clamps × the centering variants: Keep and Oversized don't read the middle, and a clamp only
/// limits the decision under it; where those wrong extents reach other decisions, the substitutions below require them.</item>
/// <item>Clamps × ThenScrolloff: the extra reveal doesn't read which placement came before it, and Center and Keep
/// steps require it.</item>
/// <item>NoTarget × target rivals: there is no new target to measure.</item>
/// <item>Keep, Oversized or clamps × StaysInFile and StopsInFoldedFile: the search picks the target before the placement
/// runs, so the placement that follows doesn't change which target a wrong search picks.</item>
/// <item>A rival required in one direction only: the rule it breaks doesn't read the direction of the jump.</item>
/// </list>
/// Substitutions are required only where they can change the decision:
/// <list type="bullet">
/// <item>Not read: each point reads only the measurements <see cref="Reads"/> lists for it, and a point is read only on
/// the branches listing it. No decision reads the direction of the jump, so keys don't name it.</item>
/// <item>Equal by definition: at the threshold, a measurement that shrinks the run leaves a fitting run fitting and one
/// that grows it leaves a tall run tall; at the band, moving an edge inward leaves a kept run kept and moving it outward
/// leaves a centered run centered, since the other edge doesn't change. The top of the row after the run is the bottom
/// with its trailing thread, and the bottom of the row before is the top with the thread before it. A tall run's first
/// row and the middle move with any wrong top or bottom, so every substitute for an edge they read is required.</item>
/// </list>
/// </remarks>
internal sealed class PlacementLedger
{
    /// <summary>
    /// What each branch of <c>DocumentSurface.RevealChange</c> reads, in the order it reads them; a branch reached by
    /// more than one path lists each.
    /// </summary>
    internal static readonly IReadOnlyDictionary<Placement, (DecisionPoint Point, Edge Edge)[][]> Reads =
        new Dictionary<Placement, (DecisionPoint, Edge)[][]>
        {
            // if (bottom - top > height) Offset = new(Offset.X, top - ScrollMargin(firstHeight));
            [Placement.OversizedMargin] =
            [
                [
                    (DecisionPoint.Threshold, Edge.Bottom), (DecisionPoint.Threshold, Edge.Top),
                    (DecisionPoint.OversizedTop, Edge.Top), (DecisionPoint.MarginRow, Edge.RowHeight),
                ],
            ],
            // else if (top < Offset.Y + height / 4 || bottom > Offset.Y + height * 3 / 4)
            //     Offset = new(Offset.X, (top + bottom - height) / 2);
            // A run reaching above the middle is centered without reading its bottom at the band.
            [Placement.Center] =
            [
                [
                    (DecisionPoint.Threshold, Edge.Bottom), (DecisionPoint.Threshold, Edge.Top),
                    (DecisionPoint.BandTop, Edge.Top),
                    (DecisionPoint.Midpoint, Edge.Top), (DecisionPoint.Midpoint, Edge.Bottom),
                ],
                [
                    (DecisionPoint.Threshold, Edge.Bottom), (DecisionPoint.Threshold, Edge.Top),
                    (DecisionPoint.BandTop, Edge.Top), (DecisionPoint.BandBottom, Edge.Bottom),
                    (DecisionPoint.Midpoint, Edge.Top), (DecisionPoint.Midpoint, Edge.Bottom),
                ],
            ],
            [Placement.Keep] =
            [
                [
                    (DecisionPoint.Threshold, Edge.Bottom), (DecisionPoint.Threshold, Edge.Top),
                    (DecisionPoint.BandTop, Edge.Top), (DecisionPoint.BandBottom, Edge.Bottom),
                ],
            ],
        };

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
        .. Enum.GetValues<Substitute>().SelectMany(Required),
    ];

    private readonly HashSet<string> _covered = [];

    internal void Add(Placement placement, bool down, Rival rival) => _covered.Add(Key(placement, down, rival));

    internal void Add(DecisionPoint point, Substitute substitute, Placement branch) =>
        _covered.Add(Key(point, substitute, branch));

    internal static string Key(Placement placement, bool down, Rival rival) => $"{placement}{(down ? "↓" : "↑")}×{rival}";

    internal static string Key(DecisionPoint point, Substitute substitute, Placement branch) =>
        $"{point}×{substitute}@{branch}";

    /// <summary>Which edge a substitute replaces, and whether it can only make the run larger rather than smaller.</summary>
    internal static (Edge Edge, bool Grows) Describe(Substitute substitute) => substitute switch
    {
        Substitute.TopAtLastRow => (Edge.Top, false),
        Substitute.TopAtRowBefore or Substitute.TopWithThreadBefore or Substitute.TopInLogicalRows => (Edge.Top, true),
        Substitute.BottomAtRowAfter or Substitute.BottomWithTrailingThread or Substitute.BottomIntoNextFile => (Edge.Bottom, true),
        Substitute.MarginForLineHeight or Substitute.MarginForLastRow or Substitute.MarginForWholeRun => (Edge.RowHeight, false),
        _ => (Edge.Bottom, false),
    };

    private static IEnumerable<string> Required(Substitute substitute)
    {
        var (edge, grows) = Describe(substitute);
        foreach (var point in Reads.Values.SelectMany(paths => paths.SelectMany(reads => reads)).Where(read => read.Edge == edge)
            .Select(read => read.Point).Distinct())
        {
            yield return Key(point, substitute, point switch
            {
                DecisionPoint.Threshold => grows ? Placement.Center : Placement.OversizedMargin,
                DecisionPoint.BandTop or DecisionPoint.BandBottom => grows ? Placement.Keep : Placement.Center,
                DecisionPoint.Midpoint => Placement.Center,
                _ => Placement.OversizedMargin,
            });
        }
    }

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

        var named = Rivals().Select(rival => (Rival: rival.Item1, Target: target, Offset: rival.Item2))
            .Concat(TargetRivals()).ToList();
        foreach (var rival in named)
        {
            if (rival.Target != target || Math.Abs(Clamp(rival.Offset) - expected) > 0.5)
                _ledger.Add(placement, down, rival.Rival);
        }

        var rivals = named.Select(rival => (Name: rival.Rival.ToString(), rival.Target, rival.Offset)).ToList();

        if (placement != Placement.NoTarget)
        {
            Assert.AreEqual(expected, Replay(start, Measured(top, bottom, firstHeight)).Offset, 0.5,
                $"The rule as this test reads it places the change as declared {because}.");
            foreach (var (point, substitute, offset) in Substitutions(target, start, top, bottom, firstHeight))
            {
                rivals.Add(($"{point}×{substitute}", target, offset));
                if (Math.Abs(offset - expected) > 0.5)
                    _ledger.Add(point, substitute, underlying);
            }
        }

        _status = null;
        KeyInput.Send(_surface, keys);
        var cursor = _surface.CursorPosition;
        var actual = _surface.Offset.Y;
        var matching = string.Join(", ", rivals
            .Where(r => r.Target == cursor && Math.Abs(Clamp(r.Offset) - actual) <= 0.5)
            .Select(r => r.Name));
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
                if (NextFileRun(target.Block, last) is { } nextBottom)
                    yield return (Rival.RunIntoNextFile, (top + nextBottom - View) / 2);
                if (placement == Placement.Center && firstCountTarget is { } first)
                    yield return (Rival.CenterFirstCountTarget, Run(first) is var (firstTop, firstBottom)
                        ? (firstTop + firstBottom - View) / 2 : 0);
            }

            yield return (Rival.ThenScrolloff, Scrolloff(target, Clamp(expected)));
        }
    }

    /// <summary>
    /// Replays the placement rule from the view's <paramref name="start"/>, taking every measurement from
    /// <paramref name="measure"/> by the point that reads it, and returns the branch taken and clamped offset. Fails when
    /// the reads differ from what <see cref="PlacementLedger.Reads"/> lists for that branch.
    /// </summary>
    private (Placement Branch, double Offset) Replay(double start, Func<DecisionPoint, Edge, double> measure)
    {
        var reads = new List<(DecisionPoint, Edge)>();
        double Read(DecisionPoint point, Edge edge)
        {
            reads.Add((point, edge));
            return measure(point, edge);
        }

        Placement branch;
        double offset;
        if (Read(DecisionPoint.Threshold, Edge.Bottom) - Read(DecisionPoint.Threshold, Edge.Top) > View)
        {
            branch = Placement.OversizedMargin;
            offset = Read(DecisionPoint.OversizedTop, Edge.Top) - Margin(Read(DecisionPoint.MarginRow, Edge.RowHeight));
        }
        else
        {
            (branch, offset) = Read(DecisionPoint.BandTop, Edge.Top) < start + View / 4
                || Read(DecisionPoint.BandBottom, Edge.Bottom) > start + View * 3 / 4
                ? (Placement.Center, (Read(DecisionPoint.Midpoint, Edge.Top) + Read(DecisionPoint.Midpoint, Edge.Bottom) - View) / 2)
                : (Placement.Keep, start);
        }

        Assert.IsTrue(PlacementLedger.Reads[branch].Any(path => path.SequenceEqual(reads)),
            $"The replay reads what the {branch} branch lists: {string.Join(", ", reads)}.");
        return (branch, Clamp(offset));
    }

    /// <summary>The rule's own measurements of a run, the same at every point that reads them.</summary>
    private static Func<DecisionPoint, Edge, double> Measured(double top, double bottom, double firstHeight) =>
        (_, edge) => edge switch { Edge.Top => top, Edge.Bottom => bottom, _ => firstHeight };

    /// <summary>Where the rule would put the view with each substitute read at each point that reads its edge.</summary>
    private IEnumerable<(DecisionPoint Point, Substitute Substitute, double Offset)> Substitutions(
        (int Block, int Row) target, double start, double top, double bottom, double firstHeight)
    {
        var real = Measured(top, bottom, firstHeight);
        foreach (var (substitute, value) in Measurements(target, top, bottom, firstHeight))
        {
            var edge = PlacementLedger.Describe(substitute).Edge;
            var points = PlacementLedger.Reads.Values.SelectMany(paths => paths.SelectMany(reads => reads)).Where(read => read.Edge == edge)
                .Select(read => read.Point).Distinct();
            foreach (var point in points)
                yield return (point, substitute,
                    Replay(start, (at, measured) => at == point && measured == edge ? value : real(at, measured)).Offset);
        }
    }
    /// <summary>The wrong measurements of the run starting at <paramref name="target"/> that exist for it.</summary>
    private IEnumerable<(Substitute, double)> Measurements((int Block, int Row) target, double top, double bottom,
        double firstHeight)
    {
        var diff = (DiffBlock)_surface.Blocks[target.Block];
        var last = RunEnd(diff, target.Row);
        var (lastTop, lastHeight) = _surface.RowExtent(target.Block, last);
        yield return (Substitute.TopAtLastRow, lastTop);
        if (target.Row > 0)
        {
            var (beforeTop, beforeHeight) = _surface.RowExtent(target.Block, target.Row - 1);
            yield return (Substitute.TopAtRowBefore, beforeTop);
            yield return (Substitute.TopWithThreadBefore, beforeTop + beforeHeight);
        }

        yield return (Substitute.TopInLogicalRows, _surface.RowExtent(target.Block, 0).Top + target.Row * Line);
        yield return (Substitute.BottomAtFirstRow, top + firstHeight);
        yield return (Substitute.BottomAtLastRowTop, lastTop);
        if (last > target.Row)
            yield return (Substitute.BottomAtRowBeforeLast, RowBottom(target.Block, last - 1));
        yield return (Substitute.BottomInLogicalRows, top + (last - target.Row + 1) * Line);
        yield return (Substitute.BottomWithoutThreadsBetween,
            bottom - Enumerable.Range(target.Row, last - target.Row).Sum(diff.AnnotationLines) * Line);
        if (last + 1 < diff.Lines.Count)
            yield return (Substitute.BottomAtRowAfter, RowBottom(target.Block, last + 1));
        yield return (Substitute.BottomWithTrailingThread, bottom + diff.AnnotationLines(last) * Line);
        if (NextFileRun(target.Block, last) is { } next)
            yield return (Substitute.BottomIntoNextFile, next);
        yield return (Substitute.MarginForLineHeight, Line);
        yield return (Substitute.MarginForLastRow, lastHeight);
        yield return (Substitute.MarginForWholeRun, bottom - top);
    }

    /// <summary>
    /// The bottom of the changed rows starting the next file, when the run ends its file and the next file, shown, starts
    /// with a change.
    /// </summary>
    private double? NextFileRun(int block, int last) =>
        last == ((DiffBlock)_surface.Blocks[block]).Lines.Count - 1 && block + 1 < _surface.Blocks.Count
        && _surface.Blocks[block + 1] is DiffBlock { IsCollapsed: false } next && next.Lines.Count > 0
        && IsChanged(next.Lines[0])
            ? Run((block + 1, 0)).Bottom
            : null;

    private double RowBottom(int block, int row) => _surface.RowExtent(block, row) is var (top, height) ? top + height : 0;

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
