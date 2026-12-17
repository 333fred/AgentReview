namespace CopilotWorkspaces.Core;

/// <summary>One pushed commit of a pull request. GitHub doesn't expose push boundaries, so each commit is an iteration.</summary>
public sealed record PullRequestIteration(int Number, string Commit, string Title, string? Author, DateTimeOffset? CommittedAt);

/// <summary>A diff span covering consecutive iterations <see cref="First"/> through <see cref="Last"/>.</summary>
public sealed record IterationRange(int First, int Last, string From, string To);

public static class PullRequestIterations
{
    /// <summary>Stands in for a commit when a range ends at the worktree's uncommitted changes.</summary>
    public const string WorkingTree = "working-tree";

    /// <summary>Appends an "Uncommitted changes" iteration whose commit is <see cref="WorkingTree"/>.</summary>
    public static IReadOnlyList<PullRequestIteration> WithWorkingTree(IReadOnlyList<PullRequestIteration> iterations) =>
        [.. iterations, new(iterations.Count + 1, WorkingTree, "Uncommitted changes", null, null)];

    internal static IReadOnlyList<PullRequestIteration> FromDetails(PullRequestDetails details) =>
        (details.Commits ?? []).Select((commit, index) => new PullRequestIteration(index + 1, commit.Oid,
            commit.Headline ?? "", commit.Authors?.FirstOrDefault() is { } author ? author.Login ?? author.Name : null,
            commit.CommittedAt)).ToArray();

    /// <summary>
    /// Splits selected iteration numbers into contiguous runs. A run starting at the first iteration diffs from
    /// <paramref name="baseCommit"/>, typically the merge base; other runs diff from the commit just before the run.
    /// </summary>
    public static IReadOnlyList<IterationRange> Ranges(
        IReadOnlyList<PullRequestIteration> iterations, IEnumerable<int> selected, string baseCommit)
    {
        var numbers = selected.Distinct().Order().ToArray();
        if (numbers.Any(number => number < 1 || number > iterations.Count))
        {
            throw new ArgumentOutOfRangeException(nameof(selected), "Selected iterations must exist.");
        }

        var ranges = new List<IterationRange>();
        for (var start = 0; start < numbers.Length;)
        {
            var end = start;
            while (end + 1 < numbers.Length && numbers[end + 1] == numbers[end] + 1)
            {
                end++;
            }

            var first = numbers[start];
            var last = numbers[end];
            ranges.Add(new(first, last, first == 1 ? baseCommit : iterations[first - 2].Commit, iterations[last - 1].Commit));
            start = end + 1;
        }

        return ranges;
    }

    public static string Label(IReadOnlyList<IterationRange> ranges) => string.Join(", ", ranges.Select(range =>
    {
        var last = range.To == WorkingTree ? "uncommitted" : $"{range.Last}";
        return range.First == range.Last ? last : $"{range.First}–{last}";
    }));
}
