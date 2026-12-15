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

    [GeneratedRegex(@"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@")]
    private static partial Regex HunkHeader();
}
