namespace AgentReview.Core.FileWatching;

/// <summary>What changed in a checkout during one quiet period.</summary>
/// <param name="Files">Changed working-tree paths outside Git's own directory.</param>
/// <param name="GitState">Whether HEAD, the index, or a ref changed, as commits, checkouts, and fetches do.</param>
/// <param name="Overflowed">Whether events were lost, so anything may have changed.</param>
public sealed record CheckoutChanges(IReadOnlyCollection<string> Files, bool GitState, bool Overflowed);

/// <summary>
/// Watches a checkout's working tree and Git state through the shared watch service, reporting changes once they
/// pause, or at least every <c>limit</c> while they keep coming.
/// </summary>
public sealed class CheckoutMonitor : IDisposable
{
    private readonly string _root;
    private readonly string _dotGit;
    private readonly string? _gitDirectory;
    private readonly Action<CheckoutChanges> _changed;
    private readonly TimeSpan _idle;
    private readonly TimeSpan _limit;
    private readonly List<IDisposable> _watches = [];
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private readonly ITimer _timer;
    private HashSet<string> _files = new(WorkspaceStore.PathComparer);
    private bool _gitState;
    private bool _overflowed;
    private long _firstPending = -1;
    private bool _disposed;

    /// <param name="gitDirectory">The checkout's own Git directory, which a linked worktree keeps outside its root.</param>
    public CheckoutMonitor(string root, string? gitDirectory, FileWatchService watchers, Action<CheckoutChanges> changed,
        TimeSpan? idle = null, TimeSpan? limit = null, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _root = FileWatchService.Normalize(root);
        _dotGit = Path.Combine(_root, ".git");
        _gitDirectory = gitDirectory is null ? null : FileWatchService.Normalize(gitDirectory);
        _changed = changed;
        _idle = idle ?? TimeSpan.FromMilliseconds(400);
        _limit = limit ?? TimeSpan.FromSeconds(2);
        _timer = _time.CreateTimer(_ => Flush(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        try
        {
            _watches.Add(watchers.Watch(_root, recursive: true, Record, Overflow));
            if (_gitDirectory is not null && !FileWatchService.IsUnder(_gitDirectory, _root))
                _watches.Add(watchers.Watch(_gitDirectory, recursive: true, Record, Overflow));
        }
        catch
        {
            _timer.Dispose();
            foreach (var watch in _watches)
                watch.Dispose();
            throw;
        }
    }

    public string Root => _root;

    /// <summary>Finds the checkout's Git directory, failing when Git can't confirm it.</summary>
    public static async Task<string> FindGitDirectoryAsync(RunCommand run, string root, CancellationToken cancellationToken)
    {
        var directory = (await run(root, "git", ["rev-parse", "--absolute-git-dir"], cancellationToken)
            .ConfigureAwait(false)).Trim();
        if (!Path.IsPathFullyQualified(directory))
            throw new CommandException("Git did not return a valid absolute Git directory.");
        return Path.GetFullPath(directory);
    }

    /// <summary>Whether a path in the Git directory is state that changes what's checked out or committed.</summary>
    internal static bool IsGitState(string relative) => relative is "HEAD" or "index" or "packed-refs" or "logs/HEAD"
        || relative.StartsWith("refs/", StringComparison.Ordinal);

    private void Record(FileChange change)
    {
        var path = FileWatchService.Normalize(change.Path);
        var gitState = false;
        if (_gitDirectory is not null && FileWatchService.IsUnder(path, _gitDirectory))
        {
            var relative = Path.GetRelativePath(_gitDirectory, path).Replace('\\', '/');
            if (!IsGitState(relative))
                return;
            gitState = true;
        }
        else if (!FileWatchService.IsUnder(path, _root) || WorkspaceStore.PathComparer.Equals(path, _dotGit)
            || FileWatchService.IsUnder(path, _dotGit))
        {
            return;
        }

        lock (_gate)
        {
            if (gitState)
                _gitState = true;
            else
                _files.Add(path);
            Schedule();
        }
    }

    private void Overflow()
    {
        lock (_gate)
        {
            _overflowed = true;
            Schedule();
        }
    }

    private void Schedule()
    {
        if (_disposed)
            return;
        if (_firstPending < 0)
            _firstPending = _time.GetTimestamp();
        var remaining = _limit - _time.GetElapsedTime(_firstPending);
        var due = remaining < _idle ? remaining : _idle;
        _timer.Change(due < TimeSpan.Zero ? TimeSpan.Zero : due, Timeout.InfiniteTimeSpan);
    }

    private void Flush()
    {
        CheckoutChanges changes;
        lock (_gate)
        {
            if (_disposed || _firstPending < 0)
                return;
            changes = new(_files, _gitState, _overflowed);
            _files = new(WorkspaceStore.PathComparer);
            _gitState = _overflowed = false;
            _firstPending = -1;
        }

        _changed(changes);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        _timer.Dispose();
        foreach (var watch in _watches)
            watch.Dispose();
    }
}
