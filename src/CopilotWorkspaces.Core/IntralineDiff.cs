namespace CopilotWorkspaces.Core;

/// <summary>A changed character range within one line of a diff side.</summary>
public readonly record struct IntralineChange(int Start, int Length);

/// <summary>The changed ranges of one run of removed and added lines, keyed by the index of each line's row.</summary>
public sealed record IntralineRun(int Start, int End,
    IReadOnlyDictionary<int, List<IntralineChange>> Left, IReadOnlyDictionary<int, List<IntralineChange>> Right);

/// <summary>
/// Finds which characters changed inside each run of removed and added lines, so the text that actually differs can
/// stand out from the lines around it.
/// </summary>
/// <remarks>
/// Each run is compared as one token stream rather than line by line, so text that moved to another line, such as
/// parameters split across lines, still matches. Whitespace is left out of the comparison so reflowing doesn't mark
/// indentation, unless whitespace is all that changed.
/// </remarks>
public static class IntralineDiff
{
    // Bounds the comparison's time on the UI thread; larger runs keep only their lines' color.
    private const int MaximumTokens = 4_000;

    /// <summary>The changed ranges of every run in <paramref name="lines"/>.</summary>
    public static (Dictionary<int, List<IntralineChange>> Left, Dictionary<int, List<IntralineChange>> Right) Compute(
        IReadOnlyList<ProjectedDiffLine> lines, CancellationToken cancellationToken = default)
    {
        var left = new Dictionary<int, List<IntralineChange>>();
        var right = new Dictionary<int, List<IntralineChange>>();
        for (var row = 0; row < lines.Count; row++)
        {
            if (Run(lines, row, cancellationToken) is not { } run)
                continue;
            foreach (var (key, value) in run.Left)
                left[key] = value;
            foreach (var (key, value) in run.Right)
                right[key] = value;
            row = run.End - 1;
        }

        return (left, right);
    }

    /// <summary>The run of changed lines that <paramref name="row"/> is in, or null when it isn't changed.</summary>
    public static IntralineRun? Run(IReadOnlyList<ProjectedDiffLine> lines, int row, CancellationToken cancellationToken = default)
    {
        if (row < 0 || row >= lines.Count || !IsChanged(lines[row]))
            return null;

        var start = row;
        while (start > 0 && (IsChanged(lines[start - 1]) || IsNoNewlineMarker(lines[start - 1]) && start > 1 && IsChanged(lines[start - 2])))
            start--;
        var end = row + 1;
        while (end < lines.Count && (IsChanged(lines[end]) || IsNoNewlineMarker(lines[end]) && end + 1 < lines.Count && IsChanged(lines[end + 1])))
            end++;

        var left = new Dictionary<int, List<IntralineChange>>();
        var right = new Dictionary<int, List<IntralineChange>>();
        CompareRun(lines, start, end, left, right, cancellationToken);
        return new(start, end, left, right);
    }

    private static bool IsChanged(ProjectedDiffLine line) =>
        !line.IsHeader && (line.LeftKind == DiffKind.Removed || line.RightKind == DiffKind.Added);

    /// <summary>Git's note that a side lacks a final newline, which sits inside a replacement rather than ending it.</summary>
    private static bool IsNoNewlineMarker(ProjectedDiffLine line) => line.IsHeader && line.Left.StartsWith('\\');

    private static void CompareRun(IReadOnlyList<ProjectedDiffLine> lines, int start, int end,
        Dictionary<int, List<IntralineChange>> leftChanges, Dictionary<int, List<IntralineChange>> rightChanges,
        CancellationToken cancellationToken)
    {
        // A pure insertion or deletion is already shown by its lines' color.
        var hasLeft = false;
        var hasRight = false;
        for (var row = start; row < end; row++)
        {
            hasLeft |= lines[row].LeftKind == DiffKind.Removed;
            hasRight |= lines[row].RightKind == DiffKind.Added;
        }

        if (!hasLeft || !hasRight)
            return;

        var left = new List<Token>();
        var right = new List<Token>();
        for (var row = start; row < end; row++)
        {
            if (lines[row].LeftKind == DiffKind.Removed && !Tokenize(lines[row].Left, row, left, left.Count + right.Count))
                return;
            if (lines[row].RightKind == DiffKind.Added && !Tokenize(lines[row].Right, row, right, left.Count + right.Count))
                return;
        }

        // Whitespace stays unchanged unless it's compared, which happens only when nothing else differs.
        var leftWords = left.Where(token => !token.IsWhitespace).ToList();
        var rightWords = right.Where(token => !token.IsWhitespace).ToList();
        var kept = Mark(leftWords, rightWords, cancellationToken);
        if (leftWords.All(token => !token.Changed) && rightWords.All(token => !token.Changed))
        {
            foreach (var token in leftWords.Concat(rightWords))
                token.Changed = false;
            Mark(left, right, cancellationToken);
        }
        else if (kept == 0)
        {
            // Nothing in common: emphasizing every word would only darken the lines.
            return;
        }

        Collect(left, lines, leftChanges, isLeft: true);
        Collect(right, lines, rightChanges, isLeft: false);
    }

    /// <summary>Marks the tokens a shortest edit script doesn't keep, and returns how many it kept.</summary>
    private static int Mark(List<Token> left, List<Token> right, CancellationToken cancellationToken)
    {
        var matches = LineDiff.Matches(left.Select(token => token.Text).ToList(), right.Select(token => token.Text).ToList(),
            cancellationToken);
        foreach (var token in left)
            token.Changed = true;
        foreach (var token in right)
            token.Changed = true;
        foreach (var (l, r) in matches)
        {
            left[l].Changed = false;
            right[r].Changed = false;
        }

        return matches.Count;
    }

    /// <summary>
    /// Turns changed tokens into ranges per line, joining changes separated only by whitespace so a changed phrase
    /// reads as one.
    /// </summary>
    private static void Collect(List<Token> tokens, IReadOnlyList<ProjectedDiffLine> lines,
        Dictionary<int, List<IntralineChange>> changes, bool isLeft)
    {
        var index = 0;
        while (index < tokens.Count)
        {
            if (!tokens[index].Changed)
            {
                index++;
                continue;
            }

            var first = tokens[index];
            var last = first;
            var next = index + 1;
            while (next < tokens.Count && tokens[next].Row == first.Row)
            {
                var candidate = tokens[next];
                if (candidate.Changed)
                {
                    last = candidate;
                    next++;
                }
                else if (candidate.IsWhitespace && next + 1 < tokens.Count && tokens[next + 1].Row == first.Row
                    && tokens[next + 1].Changed)
                {
                    next++;
                }
                else
                {
                    break;
                }
            }

            var text = isLeft ? lines[first.Row].Left : lines[first.Row].Right;
            var end = Math.Min(text.Length, last.Start + last.Text.Length);
            if (!changes.TryGetValue(first.Row, out var ranges))
                changes[first.Row] = ranges = [];
            ranges.Add(new(first.Start, end - first.Start));
            index = next;
        }
    }

    /// <summary>Splits a line into words, runs of whitespace, and single other characters; false past the budget.</summary>
    private static bool Tokenize(string text, int row, List<Token> tokens, int count)
    {
        var index = 0;
        while (index < text.Length)
        {
            if (++count > MaximumTokens)
                return false;

            var start = index;
            var kind = Kind(text, index);
            index += Width(text, index);
            if (kind != 2)
            {
                while (index < text.Length && Kind(text, index) == kind)
                    index += Width(text, index);
            }

            tokens.Add(new Token(text[start..index], row, start, kind == 0));
        }

        return true;

        static int Width(string text, int index) =>
            char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]) ? 2 : 1;

        static int Kind(string text, int index)
        {
            var c = text[index];
            return char.IsWhiteSpace(c) ? 0 : char.IsLetterOrDigit(text, index) || c == '_' ? 1 : 2;
        }
    }

    private sealed class Token(string text, int row, int start, bool isWhitespace)
    {
        public string Text { get; } = text;
        public int Row { get; } = row;
        public int Start { get; } = start;
        public bool IsWhitespace { get; } = isWhitespace;
        public bool Changed { get; set; }
    }
}
