using System.Buffers;

namespace CopilotWorkspaces.Core.Search;

/// <summary>A parsed query: whitespace-separated terms that must all match, each case-sensitive only if it has uppercase.</summary>
public sealed class FuzzyQuery
{
    private FuzzyQuery(string[] terms) => Terms = terms;

    public static FuzzyQuery Empty { get; } = new([]);

    public IReadOnlyList<string> Terms { get; }

    public bool IsEmpty => Terms.Count == 0;

    public static FuzzyQuery Parse(string? text) =>
        string.IsNullOrWhiteSpace(text) ? Empty : new(text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// True when everything this query matches also matched <paramref name="previous"/>, as when typing extends it, so
    /// only the previous matches need searching.
    /// </summary>
    public bool Narrows(FuzzyQuery previous) =>
        previous.Terms.Count <= Terms.Count
        && previous.Terms.Select((term, index) => Terms[index].Contains(term, StringComparison.Ordinal)).All(match => match);
}

/// <summary>
/// fzf-style fuzzy matching: each term's characters appear in order, and the score rewards matches at word and path
/// boundaries, camel-case humps, and consecutive runs, while penalizing gaps.
/// </summary>
public static class FuzzyMatcher
{
    private const int ScoreMatch = 16;
    private const int GapStart = -3;
    private const int GapExtension = -1; // The gap search below relies on this being -1.
    private const int BonusBoundary = 8;
    private const int BonusPath = 9;
    private const int BonusCamel = 7;
    private const int BonusConsecutive = 4;
    private const int BonusFirstCharacter = 2;

    /// <summary>
    /// The best <paramref name="limit"/> matches, highest score first, then shortest text, then input order. An empty
    /// query keeps the input order.
    /// </summary>
    /// <param name="matches">Receives every match in input order, so a narrower query can search only these.</param>
    public static IReadOnlyList<T> Rank<T>(IEnumerable<T> items, Func<T, string> text, FuzzyQuery query, int limit,
        CancellationToken cancellationToken = default, List<T>? matches = null)
    {
        if (query.IsEmpty)
        {
            matches?.AddRange(items);
            return matches is null ? items.Take(limit).ToArray() : matches.Take(limit).ToArray();
        }

        // The heap's root is the worst kept match, which the next better one replaces.
        var heap = new PriorityQueue<(T Item, int Score, int Length, int Index), (int Score, int Length, int Index)>(
            Comparer<(int Score, int Length, int Index)>.Create((a, b) =>
                a.Score != b.Score ? a.Score.CompareTo(b.Score)
                : a.Length != b.Length ? b.Length.CompareTo(a.Length)
                : b.Index.CompareTo(a.Index)));
        var index = 0;
        foreach (var item in items)
        {
            if ((index & 1023) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            var candidate = text(item);
            if (TryMatch(query, candidate, out var score))
            {
                matches?.Add(item);
                var key = (score, candidate.Length, index);
                if (heap.Count < limit)
                    heap.Enqueue((item, score, candidate.Length, index), key);
                else if (heap.TryPeek(out _, out var worst) && heap.Comparer.Compare(key, worst) > 0)
                    heap.EnqueueDequeue((item, score, candidate.Length, index), key);
            }

            index++;
        }

        var result = new T[heap.Count];
        for (var i = result.Length - 1; i >= 0; i--)
            result[i] = heap.Dequeue().Item;
        return result;
    }

    /// <summary>Scores <paramref name="candidate"/>, adding the matched indexes to <paramref name="positions"/> if given.</summary>
    public static bool TryMatch(FuzzyQuery query, string candidate, out int score, List<int>? positions = null)
    {
        score = 0;
        foreach (var term in query.Terms)
        {
            if (!TryMatchTerm(term, candidate, out var termScore, positions))
                return false;
            score += termScore;
        }

        return true;
    }

    private static bool TryMatchTerm(string term, string candidate, out int score, List<int>? positions)
    {
        score = 0;
        var caseSensitive = term.Any(char.IsUpper);
        var m = term.Length;
        // The span that can hold a match: from where the earliest match starts to where the latest one ends.
        var lo = -1;
        var t = 0;
        for (var i = 0; i < candidate.Length && t < m; i++)
        {
            if (Same(candidate[i], term[t], caseSensitive))
            {
                if (t == 0)
                    lo = i;
                t++;
            }
        }

        if (t < m)
            return false;

        var hi = -1;
        t = m - 1;
        for (var i = candidate.Length - 1; i >= lo && t >= 0; i--)
        {
            if (Same(candidate[i], term[t], caseSensitive))
            {
                if (t == m - 1)
                    hi = i;
                t--;
            }
        }

        // A run's score depends on the bonus it started with, so each cell keeps its best score per starting-bonus
        // class; keeping only the overall best could discard a prefix whose run later scores higher.
        var n = hi - lo + 1;
        var size = m * n * RunClasses;
        var scores = ArrayPool<int>.Shared.Rent(size);
        var from = ArrayPool<int>.Shared.Rent(size);
        try
        {
            for (var j = 0; j < m; j++)
            {
                // The best state on the previous row to jump a gap from, with its gap cost folded in.
                var bestGap = int.MinValue;
                var bestGapFrom = -1;
                for (var x = 0; x < n; x++)
                {
                    var cell = (j * n + x) * RunClasses;
                    if (j > 0 && x >= 2)
                    {
                        var jump = (cell - (n + 2) * RunClasses);
                        for (var k = 0; k < RunClasses; k++)
                        {
                            if (scores[jump + k] != int.MinValue && scores[jump + k] + (x - 2) > bestGap)
                            {
                                bestGap = scores[jump + k] + (x - 2);
                                bestGapFrom = (x - 2) * RunClasses + k;
                            }
                        }
                    }

                    for (var k = 0; k < RunClasses; k++)
                        scores[cell + k] = int.MinValue;
                    if (!Same(candidate[lo + x], term[j], caseSensitive))
                        continue;

                    var bonus = Bonus(candidate, lo + x);
                    var own = RunClass(bonus);
                    if (j == 0)
                    {
                        scores[cell + own] = ScoreMatch + bonus * BonusFirstCharacter;
                        from[cell + own] = -1;
                        continue;
                    }

                    if (x >= 1)
                    {
                        var previous = cell - (n + 1) * RunClasses;
                        for (var k = 0; k < RunClasses; k++)
                        {
                            if (scores[previous + k] == int.MinValue)
                                continue;

                            // A run keeps the bonus it started with, so "Review" in "ReviewWindow" scores as one word.
                            var run = Math.Max(Math.Max(bonus, ClassBonus[k]), BonusConsecutive);
                            scores[cell + k] = scores[previous + k] + ScoreMatch + run;
                            from[cell + k] = (x - 1) * RunClasses + k;
                        }
                    }

                    if (bestGapFrom >= 0)
                    {
                        // A gap after k costs GapStart, then one point per extra character: score(k) + k is the best
                        // jump-off, because GapExtension is -1.
                        var gapped = bestGap + GapStart - (x - 2) + ScoreMatch + bonus;
                        if (gapped > scores[cell + own])
                        {
                            scores[cell + own] = gapped;
                            from[cell + own] = bestGapFrom;
                        }
                    }
                }
            }

            var best = int.MinValue;
            var bestEnd = -1;
            for (var state = (m - 1) * n * RunClasses; state < m * n * RunClasses; state++)
            {
                if (scores[state] > best)
                {
                    best = scores[state];
                    bestEnd = state - (m - 1) * n * RunClasses;
                }
            }

            score = best;
            if (positions is not null)
            {
                var matched = new int[m];
                for (int j = m - 1, state = bestEnd; j >= 0; state = from[j * n * RunClasses + state], j--)
                    matched[j] = lo + state / RunClasses;
                positions.AddRange(matched);
            }

            return true;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(scores);
            ArrayPool<int>.Shared.Return(from);
        }
    }

    private const int RunClasses = 4;

    // Starting bonuses at or below BonusConsecutive score runs alike, so they share class 0.
    private static ReadOnlySpan<int> ClassBonus => [0, BonusCamel, BonusBoundary, BonusPath];

    private static int RunClass(int bonus) => bonus switch
    {
        BonusPath => 3,
        BonusBoundary => 2,
        BonusCamel => 1,
        _ => 0,
    };
    private static int Bonus(string text, int index)
    {
        if (index == 0)
            return BonusBoundary;

        var previous = text[index - 1];
        var current = text[index];
        if (previous is '/' or '\\')
            return BonusPath;
        if (previous is ' ' or '_' or '-' or '.' or ':' or '#' or '(' or ',')
            return BonusBoundary;
        if (char.IsLower(previous) && char.IsUpper(current) || !char.IsDigit(previous) && char.IsDigit(current))
            return BonusCamel;
        return 0;
    }

    private static bool Same(char candidate, char term, bool caseSensitive) =>
        candidate == term || !caseSensitive && char.ToLowerInvariant(candidate) == char.ToLowerInvariant(term);
}
