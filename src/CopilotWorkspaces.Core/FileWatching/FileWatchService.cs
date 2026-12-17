namespace CopilotWorkspaces.Core.FileWatching;

public enum FileChangeKind
{
    Created = 1,
    Changed = 2,
    Deleted = 3,
}

public readonly record struct FileChange(string Path, FileChangeKind Kind);

/// <summary>
/// The process's file watchers. Every consumer, including language servers that delegate watching to the app, asks
/// here instead of creating its own <see cref="FileSystemWatcher"/>: a directory a recursive watch already covers is
/// served by it, and a recursive watch absorbs the narrower ones beneath it. When the watch that made a recursive
/// watcher necessary ends, the watches it still serves move to narrower watchers, unless that takes more than a few.
/// Each watcher costs a kernel handle and buffer on Windows and, on Linux, an inotify watch per directory it covers.
/// </summary>
public sealed class FileWatchService : IDisposable
{
    /// <summary>
    /// The most watchers a recursive one is split into once it's no longer needed as a whole. Past this, one wide
    /// watcher costs less than many narrow ones, such as a language server's watches of each project directory.
    /// </summary>
    internal const int MaximumNarrowedWatchers = 8;

    private static readonly StringComparison s_comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly Lock _gate = new();
    private readonly List<Watcher> _watchers = [];
    private readonly Func<string, bool, WatchSource> _create;
    private bool _disposed;

    public FileWatchService() : this((path, recursive) => new SystemSource(path, recursive))
    {
    }

    internal FileWatchService(Func<string, bool, WatchSource> create) => _create = create;

    /// <summary>The service the whole app shares, so separate windows and features don't duplicate watchers.</summary>
    public static FileWatchService Shared { get; } = new();

    /// <summary>The operating system watchers currently open.</summary>
    public int WatcherCount
    {
        get
        {
            lock (_gate)
                return _watchers.Count;
        }
    }

    /// <summary>
    /// Reports changes in <paramref name="directory"/>, and in its subdirectories when <paramref name="recursive"/>.
    /// A directory that doesn't exist yet is watched from its nearest existing ancestor, so its creation is seen.
    /// Callbacks run on a thread pool thread and must not block. <paramref name="overflowed"/> runs when changes were
    /// lost, such as when the system's buffer overflowed, after which the consumer should rescan.
    /// </summary>
    public IDisposable Watch(string directory, bool recursive, Action<FileChange> changed, Action? overflowed = null)
    {
        var subscription = new Subscription(this, Normalize(directory), recursive, changed, overflowed);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Place(subscription);
        }

        return subscription;
    }

    private void Place(Subscription subscription)
    {
        var host = _watchers.FirstOrDefault(watcher => watcher.Covers(subscription.Path, subscription.Recursive));
        if (host is null)
        {
            var (target, targetRecursive) = Target(subscription);
            host = _watchers.FirstOrDefault(watcher => watcher.Covers(target, targetRecursive));
            if (host is null)
            {
                host = new Watcher(target, targetRecursive);
                if (targetRecursive)
                {
                    // Narrower watchers beneath the new one would report the same changes twice.
                    foreach (var absorbed in _watchers.Where(watcher => watcher.Path.Equals(target, s_comparison)
                        || IsUnder(watcher.Path, target)).ToArray())
                    {
                        host.Adopt(absorbed);
                        _watchers.Remove(absorbed);
                        absorbed.Close();
                    }
                }

                host.Open(_create);
                _watchers.Add(host);
            }
        }

        host.Add(subscription);
    }

    /// <summary>The directory a watch needs a watcher on: itself, or its nearest existing ancestor, recursively.</summary>
    private static (string Path, bool Recursive) Target(Subscription subscription)
    {
        var target = subscription.Path;
        var recursive = subscription.Recursive;
        while (!Directory.Exists(target) && Path.GetDirectoryName(target) is { } parent)
        {
            target = parent;
            recursive = true;
        }

        return (target, recursive);
    }

    private void Release(Subscription subscription)
    {
        lock (_gate)
        {
            if (subscription.Host is not { } host)
                return;
            subscription.Host = null;
            if (host.Remove(subscription))
            {
                _watchers.Remove(host);
                host.Close();
            }
            else if (host.Recursive)
            {
                Narrow(host);
            }
        }
    }

    /// <summary>
    /// Moves a recursive watcher's watches to narrower watchers when none of them needs all of it. The new watchers
    /// open before the old one closes, so no change is missed, though one may briefly be reported twice.
    /// </summary>
    private void Narrow(Watcher host)
    {
        var remaining = host.Subscriptions;
        var targets = remaining.Select(Target).ToArray();
        // A watch of a directory that's since been deleted may now need a wider watcher, not a narrower one.
        if (targets.Any(target => !target.Path.Equals(host.Path, s_comparison) && !IsUnder(target.Path, host.Path))
            || targets.Any(target => target.Recursive && target.Path.Equals(host.Path, s_comparison)))
            return;

        var others = _watchers.Where(watcher => !ReferenceEquals(watcher, host)).ToArray();
        var needed = new List<(string Path, bool Recursive)>();
        foreach (var target in Ordered(targets, target => target))
        {
            if (!others.Any(watcher => watcher.Covers(target.Path, target.Recursive))
                && !needed.Any(watcher => Covers(watcher, target.Path, target.Recursive)))
                needed.Add(target);
        }

        if (needed.Count > MaximumNarrowedWatchers)
            return;

        _watchers.Remove(host);
        foreach (var subscription in Ordered(remaining, subscription => (subscription.Path, subscription.Recursive)))
            Place(subscription);
        host.Clear();
        host.Close();

        // Wide watches first, so narrower ones land in them instead of being absorbed after opening.
        static IEnumerable<T> Ordered<T>(IEnumerable<T> items, Func<T, (string Path, bool Recursive)> key) =>
            items.OrderByDescending(item => key(item).Recursive).ThenBy(item => key(item).Path.Length);
    }

    private static bool Covers((string Path, bool Recursive) watcher, string directory, bool recursive) =>
        watcher.Path.Equals(directory, s_comparison)
            ? watcher.Recursive || !recursive
            : watcher.Recursive && IsUnder(directory, watcher.Path);
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var watcher in _watchers)
                watcher.Close();
            _watchers.Clear();
        }
    }

    internal static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>Whether <paramref name="path"/> is strictly inside <paramref name="directory"/>.</summary>
    internal static bool IsUnder(string path, string directory) =>
        path.Length > directory.Length && path.StartsWith(directory, s_comparison)
            && (Path.EndsInDirectorySeparator(directory) || path[directory.Length] == Path.DirectorySeparatorChar
                || path[directory.Length] == Path.AltDirectorySeparatorChar);

    private sealed class Subscription(FileWatchService owner, string path, bool recursive, Action<FileChange> changed,
        Action? overflowed) : IDisposable
    {
        public string Path { get; } = path;
        public bool Recursive { get; } = recursive;
        public Action<FileChange> Changed { get; } = changed;
        public Action? Overflowed { get; } = overflowed;
        public Watcher? Host { get; set; }

        public bool Wants(string changed) => Recursive
            ? IsUnder(changed, Path)
            : System.IO.Path.GetDirectoryName(changed) is { } parent && parent.Equals(Path, s_comparison);

        public void Dispose() => owner.Release(this);
    }

    private sealed class Watcher(string path, bool recursive)
    {
        private Subscription[] _subscriptions = [];
        private WatchSource? _source;

        public string Path { get; } = path;
        public bool Recursive { get; } = recursive;

        public Subscription[] Subscriptions => Volatile.Read(ref _subscriptions);

        public bool Covers(string directory, bool recursive) => FileWatchService.Covers((Path, Recursive), directory, recursive);

        public void Open(Func<string, bool, WatchSource> create)
        {
            _source = create(Path, Recursive);
            _source.Changed += Raise;
            _source.Overflowed += Overflow;
        }

        public void Close()
        {
            if (_source is null)
                return;
            _source.Changed -= Raise;
            _source.Overflowed -= Overflow;
            _source.Dispose();
            _source = null;
        }

        public void Add(Subscription subscription)
        {
            subscription.Host = this;
            _subscriptions = [.. _subscriptions, subscription];
        }

        /// <summary>Removes a subscription, returning whether none are left.</summary>
        public bool Remove(Subscription subscription)
        {
            _subscriptions = [.. _subscriptions.Where(existing => !ReferenceEquals(existing, subscription))];
            return _subscriptions.Length == 0;
        }

        /// <summary>Stops delivering to subscriptions that moved to other watchers.</summary>
        public void Clear() => _subscriptions = [];

        public void Adopt(Watcher other)
        {
            foreach (var subscription in other._subscriptions)
                Add(subscription);
            other._subscriptions = [];
        }

        private void Raise(FileChange change)
        {
            foreach (var subscription in Volatile.Read(ref _subscriptions))
            {
                if (subscription.Wants(change.Path))
                    subscription.Changed(change);
            }
        }

        private void Overflow()
        {
            foreach (var subscription in Volatile.Read(ref _subscriptions))
                subscription.Overflowed?.Invoke();
        }
    }

    private sealed class SystemSource : WatchSource
    {
        private readonly FileSystemWatcher _watcher;

        public SystemSource(string path, bool recursive)
        {
            _watcher = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = recursive,
                // The largest buffer that stays efficient on Windows; builds and checkouts change many files at once.
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            _watcher.Created += (_, args) => OnChanged(new(args.FullPath, FileChangeKind.Created));
            _watcher.Changed += (_, args) => OnChanged(new(args.FullPath, FileChangeKind.Changed));
            _watcher.Deleted += (_, args) => OnChanged(new(args.FullPath, FileChangeKind.Deleted));
            _watcher.Renamed += (_, args) =>
            {
                OnChanged(new(args.OldFullPath, FileChangeKind.Deleted));
                OnChanged(new(args.FullPath, FileChangeKind.Created));
            };
            _watcher.Error += (_, _) => OnOverflowed();
            _watcher.EnableRaisingEvents = true;
        }

        public override void Dispose() => _watcher.Dispose();
    }
}

/// <summary>One operating system watch; a seam so tests can raise events without touching the disk.</summary>
internal abstract class WatchSource : IDisposable
{
    public event Action<FileChange>? Changed;
    public event Action? Overflowed;

    protected void OnChanged(FileChange change) => Changed?.Invoke(change);
    protected void OnOverflowed() => Overflowed?.Invoke();
    public abstract void Dispose();
}
