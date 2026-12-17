namespace CopilotWorkspaces.Core;

/// <summary>Compares two texts line by line with Myers' algorithm, in linear space.</summary>
public static class LineDiff
{
    /// <summary>The pairs of equal lines a shortest edit script keeps, in order, as zero-based indexes.</summary>
    public static IReadOnlyList<(int Left, int Right)> Matches(
        IReadOnlyList<string> left, IReadOnlyList<string> right, CancellationToken cancellationToken = default)
    {
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        var a = Intern(left);
        var b = Intern(right);
        var matches = new List<(int, int)>();
        Diff(a, b, 0, a.Length, 0, b.Length, matches, cancellationToken);
        return matches;

        int[] Intern(IReadOnlyList<string> lines)
        {
            var result = new int[lines.Count];
            for (var i = 0; i < result.Length; i++)
            {
                if (!ids.TryGetValue(lines[i], out var id))
                {
                    ids[lines[i]] = id = ids.Count;
                }

                result[i] = id;
            }

            return result;
        }
    }

    /// <summary>For each line of <paramref name="right"/>, the zero-based line of <paramref name="left"/> it matches, or -1.</summary>
    public static int[] MapRightToLeft(IReadOnlyList<string> left, IReadOnlyList<string> right, CancellationToken cancellationToken = default)
    {
        var map = new int[right.Count];
        Array.Fill(map, -1);
        foreach (var (l, r) in Matches(left, right, cancellationToken))
        {
            map[r] = l;
        }

        return map;
    }

    /// <summary>
    /// Whole-file diff rows for two texts, numbered from 1, pairing each run of removed lines with the added lines
    /// that replace it as <see cref="DiffProjection.Split"/> does.
    /// </summary>
    public static IReadOnlyList<ProjectedDiffLine> Rows(
        IReadOnlyList<string> left, IReadOnlyList<string> right, CancellationToken cancellationToken = default)
    {
        var rows = new List<ProjectedDiffLine>(Math.Max(left.Count, right.Count));
        var i = 0;
        var j = 0;
        foreach (var (l, r) in Matches(left, right, cancellationToken))
        {
            Changed(l, r);
            rows.Add(new(left[l], right[r], l + 1, r + 1, DiffKind.Context, DiffKind.Context));
            i = l + 1;
            j = r + 1;
        }

        Changed(left.Count, right.Count);
        return rows;

        void Changed(int leftEnd, int rightEnd)
        {
            for (var k = 0; k < Math.Max(leftEnd - i, rightEnd - j); k++)
            {
                var hasLeft = i + k < leftEnd;
                var hasRight = j + k < rightEnd;
                rows.Add(new(hasLeft ? left[i + k] : "", hasRight ? right[j + k] : "",
                    hasLeft ? i + k + 1 : null, hasRight ? j + k + 1 : null,
                    hasLeft ? DiffKind.Removed : DiffKind.Context, hasRight ? DiffKind.Added : DiffKind.Context));
            }
        }
    }

    /// <summary>
    /// Patches whole-file diff rows after right lines <paramref name="first"/> through
    /// <paramref name="first"/> + <paramref name="removed"/> - 1 (one-based) became <paramref name="inserted"/>, without
    /// diffing again. Lines equal at the edges of the edit stay paired; the rest of the edit shows as changed until the
    /// rows are diffed again. Returns null when the rows don't have those right lines.
    /// </summary>
    /// <returns>The new rows, and where the replaced rows start and how many there were before and after.</returns>
    public static (List<ProjectedDiffLine> Rows, int Start, int OldCount, int NewCount)? ReplaceRight(
        IReadOnlyList<ProjectedDiffLine> rows, int first, int removed, IReadOnlyList<string> inserted)
    {
        var start = -1;
        var end = -1;
        for (var row = 0; row < rows.Count; row++)
        {
            if (rows[row].RightNumber == first)
                start = row;
            if (rows[row].RightNumber == first + removed - 1)
            {
                end = row;
                break;
            }
        }

        if (start < 0 || end < start)
            return null;

        var lefts = new List<(string Text, int Number)>();
        for (var row = start; row <= end; row++)
        {
            if (rows[row].LeftNumber is { } number)
                lefts.Add((rows[row].Left, number));
        }

        var prefix = 0;
        while (prefix < lefts.Count && prefix < inserted.Count && lefts[prefix].Text == inserted[prefix])
            prefix++;
        var suffix = 0;
        while (suffix < lefts.Count - prefix && suffix < inserted.Count - prefix
            && lefts[lefts.Count - 1 - suffix].Text == inserted[inserted.Count - 1 - suffix])
            suffix++;

        var result = new List<ProjectedDiffLine>(rows.Count - (end - start + 1) + Math.Max(lefts.Count, inserted.Count));
        for (var row = 0; row < start; row++)
            result.Add(rows[row]);
        for (var k = 0; k < prefix; k++)
            result.Add(new(lefts[k].Text, inserted[k], lefts[k].Number, first + k, DiffKind.Context, DiffKind.Context));
        var leftEnd = lefts.Count - suffix;
        var rightEnd = inserted.Count - suffix;
        for (var k = 0; k < Math.Max(leftEnd - prefix, rightEnd - prefix); k++)
        {
            var hasLeft = prefix + k < leftEnd;
            var hasRight = prefix + k < rightEnd;
            result.Add(new(hasLeft ? lefts[prefix + k].Text : "", hasRight ? inserted[prefix + k] : "",
                hasLeft ? lefts[prefix + k].Number : null, hasRight ? first + prefix + k : null,
                hasLeft ? DiffKind.Removed : DiffKind.Context, hasRight ? DiffKind.Added : DiffKind.Context));
        }

        for (var k = 0; k < suffix; k++)
        {
            var left = lefts[leftEnd + k];
            result.Add(new(left.Text, inserted[rightEnd + k], left.Number, first + rightEnd + k, DiffKind.Context, DiffKind.Context));
        }

        var newCount = result.Count - start;
        var shift = inserted.Count - removed;
        for (var row = end + 1; row < rows.Count; row++)
        {
            var line = rows[row];
            result.Add(shift == 0 || line.RightNumber is not { } number ? line : line with { RightNumber = number + shift });
        }

        return (result, start, end - start + 1, newCount);
    }

    private static void Diff(int[] a, int[] b, int aStart, int aEnd, int bStart, int bEnd,
        List<(int, int)> matches, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (aStart < aEnd && bStart < bEnd && a[aStart] == b[bStart])
        {
            matches.Add((aStart++, bStart++));
        }

        var suffix = 0;
        while (aStart < aEnd - suffix && bStart < bEnd - suffix && a[aEnd - suffix - 1] == b[bEnd - suffix - 1])
        {
            suffix++;
        }

        aEnd -= suffix;
        bEnd -= suffix;
        if (aStart < aEnd && bStart < bEnd)
        {
            var (x, y) = Bisect(a, b, aStart, aEnd, bStart, bEnd, cancellationToken);
            Diff(a, b, aStart, x, bStart, y, matches, cancellationToken);
            Diff(a, b, x, aEnd, y, bEnd, matches, cancellationToken);
        }

        for (var k = 0; k < suffix; k++)
        {
            matches.Add((aEnd + k, bEnd + k));
        }
    }

    /// <summary>Finds where the forward and reverse shortest paths meet, which splits the problem in two.</summary>
    private static (int X, int Y) Bisect(int[] a, int[] b, int aStart, int aEnd, int bStart, int bEnd,
        CancellationToken cancellationToken)
    {
        var n = aEnd - aStart;
        var m = bEnd - bStart;
        var maxD = (n + m + 1) / 2;
        var offset = maxD + 1;
        var forward = new int[2 * maxD + 3];
        var reverse = new int[2 * maxD + 3];
        Array.Fill(forward, -1);
        Array.Fill(reverse, -1);
        forward[offset + 1] = 0;
        reverse[offset + 1] = 0;
        var delta = n - m;
        var front = (delta & 1) != 0;
        int k1Start = 0, k1End = 0, k2Start = 0, k2End = 0;
        for (var d = 0; d <= maxD; d++)
        {
            if ((d & 255) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            for (var k1 = -d + k1Start; k1 <= d - k1End; k1 += 2)
            {
                var index = offset + k1;
                var x1 = k1 == -d || (k1 != d && forward[index - 1] < forward[index + 1]) ? forward[index + 1] : forward[index - 1] + 1;
                var y1 = x1 - k1;
                while (x1 < n && y1 < m && a[aStart + x1] == b[bStart + y1])
                {
                    x1++;
                    y1++;
                }

                forward[index] = x1;
                if (x1 > n)
                {
                    k1End += 2;
                }
                else if (y1 > m)
                {
                    k1Start += 2;
                }
                else if (front)
                {
                    var other = offset + delta - k1;
                    if (other >= 0 && other < reverse.Length && reverse[other] != -1 && x1 >= n - reverse[other])
                        return (aStart + x1, bStart + y1);
                }
            }

            for (var k2 = -d + k2Start; k2 <= d - k2End; k2 += 2)
            {
                var index = offset + k2;
                var x2 = k2 == -d || (k2 != d && reverse[index - 1] < reverse[index + 1]) ? reverse[index + 1] : reverse[index - 1] + 1;
                var y2 = x2 - k2;
                while (x2 < n && y2 < m && a[aEnd - x2 - 1] == b[bEnd - y2 - 1])
                {
                    x2++;
                    y2++;
                }

                reverse[index] = x2;
                if (x2 > n)
                {
                    k2End += 2;
                }
                else if (y2 > m)
                {
                    k2Start += 2;
                }
                else if (!front)
                {
                    var other = offset + delta - k2;
                    if (other >= 0 && other < forward.Length && forward[other] != -1)
                    {
                        var x1 = forward[other];
                        var y1 = x1 - (other - offset);
                        if (x1 >= n - x2)
                            return (aStart + x1, bStart + y1);
                    }
                }
            }
        }

        // The paths always meet by maxD; should they not, treating everything as replaced keeps the result valid.
        return (aStart, bEnd);
    }
}
