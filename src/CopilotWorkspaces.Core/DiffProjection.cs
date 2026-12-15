using System.Globalization;
using System.Text.RegularExpressions;

namespace CopilotWorkspaces.Core;

public sealed record ProjectedDiffLine(
    string Left, string Right, int? LeftNumber, int? RightNumber,
    DiffKind LeftKind, DiffKind RightKind)
{
    public bool IsHeader => LeftKind == DiffKind.Header;
}

public static partial class DiffProjection
{
    public static IReadOnlyList<DiffRow> Parse(string diff, CancellationToken cancellationToken = default)
    {
        var rows = new List<DiffRow>();
        var inHunk = false;
        using var reader = new StringReader(diff);
        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                inHunk = false;
            }
            else if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                inHunk = true;
                rows.Add(new(line, DiffKind.Header));
                continue;
            }

            rows.Add(new(line, !inHunk ? DiffKind.Header
                : line.StartsWith('+') ? DiffKind.Added
                : line.StartsWith('-') ? DiffKind.Removed
                : DiffKind.Context));
        }

        return rows;
    }

    public static IReadOnlyList<ProjectedDiffLine> Split(
        IReadOnlyList<DiffRow> rows, CancellationToken cancellationToken = default)
    {
        var result = new List<ProjectedDiffLine>();
        var removed = new List<(string Text, int Number)>();
        var added = new List<(string Text, int Number)>();
        var left = 0;
        var right = 0;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (row.Kind is DiffKind.Header or DiffKind.Context)
            {
                Flush();
            }

            switch (row.Kind)
            {
                case DiffKind.Header:
                    var match = HunkHeader().Match(row.Text);
                    if (match.Success)
                    {
                        left = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                        right = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                    }

                    result.Add(new(row.Text, "", null, null, DiffKind.Header, DiffKind.Header));
                    break;
                case DiffKind.Removed:
                    removed.Add((row.Text[1..], left++));
                    break;
                case DiffKind.Added:
                    added.Add((row.Text[1..], right++));
                    break;
                default:
                    if (row.Text.StartsWith('\\'))
                    {
                        result.Add(new(row.Text, "", null, null, DiffKind.Header, DiffKind.Header));
                    }
                    else
                    {
                        var text = row.Text.StartsWith(' ') ? row.Text[1..] : row.Text;
                        result.Add(new(text, text, left++, right++, DiffKind.Context, DiffKind.Context));
                    }

                    break;
            }
        }

        Flush();
        return result;

        void Flush()
        {
            for (var i = 0; i < Math.Max(removed.Count, added.Count); i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var oldLine = i < removed.Count ? removed[i] : ((string Text, int Number)?)null;
                var newLine = i < added.Count ? added[i] : ((string Text, int Number)?)null;
                result.Add(new(oldLine?.Text ?? "", newLine?.Text ?? "",
                    oldLine?.Number, newLine?.Number,
                    oldLine.HasValue ? DiffKind.Removed : DiffKind.Context,
                    newLine.HasValue ? DiffKind.Added : DiffKind.Context));
            }

            removed.Clear();
            added.Clear();
        }
    }

    /// <summary>
    /// Fills the unchanged text around a file's hunks from its head revision, dropping hunk markers.
    /// Returns null when the patch doesn't match <paramref name="head"/>, so callers can keep the hunks.
    /// </summary>
    public static IReadOnlyList<ProjectedDiffLine>? ExpandToFile(
        IReadOnlyList<ProjectedDiffLine> lines, string head, CancellationToken cancellationToken = default)
    {
        var headLines = new List<string>();
        using (var reader = new StringReader(head))
        {
            while (reader.ReadLine() is { } line)
            {
                headLines.Add(line);
            }
        }

        var result = new List<ProjectedDiffLine>(Math.Max(lines.Count, headLines.Count));
        var nextLeft = 1;
        var nextRight = 1;
        foreach (var line in lines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (line.IsHeader)
            {
                continue;
            }

            if (line.RightNumber is { } right)
            {
                if (right < nextRight || right > headLines.Count || headLines[right - 1] != line.Right)
                {
                    return null;
                }

                Fill(right);
            }
            else if (line.LeftNumber is { } leftOnly)
            {
                Fill(nextRight + Math.Max(0, leftOnly - nextLeft));
            }

            if (line.LeftNumber is { } left)
            {
                if (left != nextLeft)
                {
                    return null;
                }

                nextLeft = left + 1;
            }

            if (line.RightNumber is { } added)
            {
                nextRight = added + 1;
            }

            result.Add(line);
        }

        Fill(headLines.Count + 1);
        return result;

        void Fill(int untilRight)
        {
            for (; nextRight < untilRight && nextRight <= headLines.Count; nextRight++, nextLeft++)
            {
                var text = headLines[nextRight - 1];
                result.Add(new(text, text, nextLeft, nextRight, DiffKind.Context, DiffKind.Context));
            }
        }
    }

    [GeneratedRegex(@"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@")]
    private static partial Regex HunkHeader();
}
