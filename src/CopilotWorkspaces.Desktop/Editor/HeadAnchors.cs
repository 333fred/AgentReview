using CopilotWorkspaces.Core;

namespace CopilotWorkspaces.Desktop.Editor;

/// <summary>
/// Relates a file's lines on disk to the pull request head's, for a diff whose right side is a worktree with uncommitted
/// changes. GitHub only knows the head, so comments anchor there and lines that exist only locally can't take one.
/// </summary>
internal sealed class HeadAnchors
{
    private readonly int[] _localToHead;
    private readonly int[] _headToLocal;
    private readonly Dictionary<int, int> _headRows = [];
    private readonly Dictionary<int, int> _leftRows = [];
    private readonly bool[] _changed;
    private readonly IReadOnlyList<ProjectedDiffLine>? _headDiff;

    /// <param name="head">The file at the head, or null when the head doesn't have it.</param>
    /// <param name="local">The file on disk, or null when it was deleted locally.</param>
    /// <param name="headDiff">The file's lines in the pull request's own diff, or null when the pull request doesn't change it.</param>
    /// <param name="unavailable">Why no displayed line can be mapped now, such as the file on disk no longer matching the diff.</param>
    public HeadAnchors(IReadOnlyList<string>? head, IReadOnlyList<string>? local, IReadOnlyList<ProjectedDiffLine>? headDiff,
        CancellationToken cancellationToken = default, string? unavailable = null)
    {
        Unavailable = unavailable;
        _headDiff = headDiff;
        HeadText = head ?? [];
        local ??= [];
        _localToHead = LineDiff.MapRightToLeft(HeadText, local, cancellationToken);
        _headToLocal = new int[HeadText.Count];
        Array.Fill(_headToLocal, -1);
        for (var line = 0; line < _localToHead.Length; line++)
        {
            if (_localToHead[line] >= 0)
                _headToLocal[_localToHead[line]] = line;
        }

        headDiff ??= [];
        _changed = new bool[headDiff.Count];
        for (var row = 0; row < headDiff.Count; row++)
        {
            var line = headDiff[row];
            _changed[row] = line.LeftKind is DiffKind.Added or DiffKind.Removed || line.RightKind is DiffKind.Added or DiffKind.Removed;
            if (line.RightNumber is { } right)
                _headRows.TryAdd(right, row);
            if (line.LeftNumber is { } left)
                _leftRows.TryAdd(left, row);
        }
    }

    public string? Unavailable { get; }

    /// <summary>The same head mapped to new local lines, after edits.</summary>
    public HeadAnchors WithLocal(IReadOnlyList<string> local, CancellationToken cancellationToken = default) =>
        new(HeadText, local, _headDiff, cancellationToken);

    /// <summary>The same head, refusing comments until the local lines are mapped again.</summary>
    public HeadAnchors Pending(string reason) => new(HeadText, [], _headDiff, default, reason);

    /// <summary>The file's lines at the head, which suggested changes replace.</summary>
    public IReadOnlyList<string> HeadText { get; }

    /// <summary>The head line a one-based local line came from, or null when it changed locally.</summary>
    public int? ToHead(int localLine) =>
        localLine >= 1 && localLine <= _localToHead.Length && _localToHead[localLine - 1] is var head and >= 0 ? head + 1 : null;

    /// <summary>Where a one-based head line is on disk, or null when it changed locally.</summary>
    public int? ToLocal(int headLine) =>
        headLine >= 1 && headLine <= _headToLocal.Length && _headToLocal[headLine - 1] is var local and >= 0 ? local + 1 : null;

    /// <summary>Whether GitHub accepts a line comment on a head line, or a base line when <paramref name="left"/>.</summary>
    public bool InDiff(int line, bool left) =>
        (left ? _leftRows : _headRows).TryGetValue(line, out var row) && ReviewService.IsInHunk(_changed, row);

    /// <summary>The nearest local line at or after where <paramref name="headLine"/> was, for revealing a changed line.</summary>
    public int NearestLocal(int headLine)
    {
        for (var line = Math.Max(1, headLine); line <= _headToLocal.Length; line++)
        {
            if (ToLocal(line) is { } local)
                return local;
        }

        return Math.Max(1, _localToHead.Length);
    }

    public static IReadOnlyList<string> Lines(string text)
    {
        var lines = text.Split('\n');
        var count = lines.Length > 0 && lines[^1].Length == 0 ? lines.Length - 1 : lines.Length;
        var result = new string[count];
        for (var line = 0; line < count; line++)
            result[line] = lines[line].TrimEnd('\r');
        return result;
    }
}
