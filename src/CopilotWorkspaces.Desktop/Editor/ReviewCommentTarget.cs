using System.Globalization;
using CopilotWorkspaces.Core;

namespace CopilotWorkspaces.Desktop.Editor;

/// <summary>Where a new review comment from the diff goes, and how to describe it.</summary>
/// <param name="StartLine">The first line the user picked, even when GitHub can't anchor to it.</param>
/// <param name="Line">The last line the user picked, even when GitHub can't anchor to it.</param>
internal sealed record ReviewCommentTarget(ReviewAnchor Anchor, string Description, int? StartLine, int? Line, bool InDiff)
{
    /// <summary>
    /// Maps the selected rows of a diff to a GitHub anchor. GitHub only accepts line comments inside the pull request's
    /// diff hunks, so a selection outside them becomes a file comment that names the lines.
    /// </summary>
    public static ReviewCommentTarget From(DiffBlock block, int startRow, int endRow, int? side)
    {
        var path = ReviewDiffPaths.DisplayPath(block);
        var lines = block.Lines;
        if (lines.Count == 0)
            return new(new(path, null), $"File comment on {path}", null, null, false);

        endRow = Math.Clamp(endRow, 0, lines.Count - 1);
        startRow = Math.Clamp(startRow, 0, endRow);
        var cursor = lines[endRow];
        var left = side == 0 ? cursor.LeftNumber.HasValue || !cursor.RightNumber.HasValue : !cursor.RightNumber.HasValue;
        if (left && ReviewDiffPaths.SidePath(block, right: false) is { } leftPath)
            path = leftPath;

        int? Number(ProjectedDiffLine line) => left ? line.LeftNumber : line.RightNumber;
        var rows = Enumerable.Range(startRow, endRow - startRow + 1)
            .Where(row => !lines[row].IsHeader && Number(lines[row]).HasValue).ToArray();
        if (rows.Length == 0)
            return new(new(path, null), $"File comment on {path}", null, null, false);

        var start = Number(lines[rows[0]])!.Value;
        var end = Number(lines[rows[^1]])!.Value;
        var changed = block.SourceLines.Select(line =>
            line.LeftKind is DiffKind.Added or DiffKind.Removed || line.RightKind is DiffKind.Added or DiffKind.Removed).ToArray();
        var inDiff = rows.All(row => block.SourceRow(row) is var source and >= 0 && ReviewService.IsInHunk(changed, source));
        var range = start == end
            ? $"line {start.ToString(CultureInfo.CurrentCulture)}"
            : $"lines {start.ToString(CultureInfo.CurrentCulture)}–{end.ToString(CultureInfo.CurrentCulture)}";
        var sideText = left ? " (removed side)" : "";
        return inDiff
            ? new(new(path, end, start == end ? null : start, left), $"Comment on {path}, {range}{sideText}", start, end, true)
            : new(new(path, null, null, left), $"File comment on {path}, {range}{sideText}", start, end, false);
    }

    /// <summary>
    /// The head-side text of lines <paramref name="start"/> through <paramref name="end"/>, which a suggested change
    /// replaces, or null when the diff doesn't contain all of them.
    /// </summary>
    public static IReadOnlyList<string>? HeadLines(DiffBlock block, int start, int end)
    {
        var lines = new string[end - start + 1];
        var found = 0;
        foreach (var line in block.SourceLines)
        {
            if (line.RightNumber is { } number && number >= start && number <= end && lines[number - start] is null)
            {
                lines[number - start] = line.Right;
                found++;
            }
        }

        return found == lines.Length ? lines : null;
    }

    /// <summary>
    /// How a file comment points at the picked lines it can't anchor to: a link at <paramref name="head"/> for added or
    /// unchanged lines, or the line numbers for removed ones, which no single commit link numbers reliably.
    /// </summary>
    public string? Reference(string repository, string head)
    {
        if (Line is not { } line || StartLine is not { } start)
            return null;

        var lines = start == line ? $"L{line.ToString(CultureInfo.InvariantCulture)}"
            : $"L{start.ToString(CultureInfo.InvariantCulture)}-L{line.ToString(CultureInfo.InvariantCulture)}";
        if (Anchor.LeftSide)
            return $"On removed lines {lines} of `{Anchor.Path}`:";

        var parts = repository.Split('/');
        var path = string.Join('/', Anchor.Path.Split('/').Select(Uri.EscapeDataString));
        return $"https://{parts[0]}/{parts[1]}/{parts[2]}/blob/{head}/{path}#{lines}";
    }
}
