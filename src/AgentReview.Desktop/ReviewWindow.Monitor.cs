using Avalonia.Threading;
using AgentReview.Core;
using AgentReview.Core.FileWatching;
using AgentReview.Desktop.Editor;

namespace AgentReview.Desktop;

/// <summary>
/// Follows changes to the checkouts the window shows: unedited buffers reload when their files change on disk, and the
/// shown pull request reloads when its checkout moves or its working-tree changes do.
/// </summary>
public sealed partial class ReviewWindow
{
    private readonly Dictionary<string, CheckoutMonitor> _monitors = new(WorkspaceStore.PathComparer);
    private readonly HashSet<string> _startingMonitors = new(WorkspaceStore.PathComparer);

    private void InitializeMonitoring()
    {
        Activated += (_, _) =>
        {
            // Watchers can miss changes, and Git commands run elsewhere are the usual reason to come back.
            foreach (var root in _monitors.Keys.ToArray())
                _ = CheckoutChangedAsync(root, new([], GitState: true, Overflowed: false));
        };
        Closed += (_, _) =>
        {
            foreach (var monitor in _monitors.Values)
                monitor.Dispose();
            _monitors.Clear();
        };
    }

    /// <summary>Watches the shown pull request's checkout and the checkouts of open buffers, and nothing else.</summary>
    private void ReconcileMonitors()
    {
        if (_closed)
            return;
        var roots = new HashSet<string>(WorkspaceStore.PathComparer);
        if (_shownReview?.Diff?.Checkout?.Path is { } checkout)
            roots.Add(NormalizeRoot(checkout));
        foreach (var block in _openFiles.Values)
        {
            if (block.File is { } file)
                roots.Add(NormalizeRoot(file.Root));
        }

        foreach (var root in _monitors.Keys.Where(root => !roots.Contains(root)).ToArray())
        {
            _monitors.Remove(root, out var monitor);
            monitor!.Dispose();
        }

        foreach (var root in roots)
        {
            if (!_monitors.ContainsKey(root) && _startingMonitors.Add(root))
                _ = StartMonitorAsync(root);
        }
    }

    private async Task StartMonitorAsync(string root)
    {
        string? gitDirectory;
        try
        {
            gitDirectory = await Task.Run(() => CheckoutMonitor.FindGitDirectoryAsync(root, CancellationToken.None));
        }
        finally
        {
            _startingMonitors.Remove(root);
        }

        if (_closed || _monitors.ContainsKey(root))
            return;
        _monitors[root] = new CheckoutMonitor(root, gitDirectory, FileWatchService.Shared,
            changes => Dispatcher.UIThread.Post(() => _ = CheckoutChangedAsync(root, changes)));
        // The checkout may have moved while it wasn't watched.
        ReconcileMonitors();
        // Nothing reported changes made before the watcher started, so check once as on activation.
        if (_monitors.ContainsKey(root))
            await CheckoutChangedAsync(root, new([], GitState: true, Overflowed: false));
    }

    /// <summary>The checkouts currently watched for changes.</summary>
    internal IReadOnlyCollection<string> WatchedCheckouts => _monitors.Keys;

    private static string NormalizeRoot(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private async Task CheckoutChangedAsync(string root, CheckoutChanges changes)
    {
        if (_closed || !_monitors.ContainsKey(root))
            return;

        // Decided before buffers reload: a file that matches its buffer was saved from here, and reloading would make
        // every external change look like that too.
        var buffers = _openFiles.Values.Where(block => block.File is { } file
            && WorkspaceStore.PathComparer.Equals(NormalizeRoot(file.Root), root)
            && (changes.Overflowed || changes.GitState || changes.Files.Contains(file.FullPath))).ToArray();
        var differs = new Dictionary<CodeBlock, bool>();
        foreach (var block in buffers)
            differs[block] = !await IsUnchangedOnDiskAsync(block);

        var externalFiles = changes.Files.Where(path => !_openFiles.TryGetValue(path, out var open)
            || !differs.TryGetValue(open, out var changed) || changed).ToArray();
        await RefreshMovedCheckoutAsync(root, changes, externalFiles);

        foreach (var (block, changed) in differs)
        {
            if (!changed || !_openFiles.Values.Contains(block))
                continue;
            if (!block.IsDirty)
                await ReloadAsync(block);
            else if (IsBufferShown(block))
                Status.Text = $"{block.File!.Path} changed on disk. :e! discards your changes and reloads it; :w! overwrites it.";
        }
    }

    private static async Task<bool> IsUnchangedOnDiskAsync(CodeBlock block)
    {
        try
        {
            return await Task.Run(() => block.File!.IsUnchangedOnDiskAsync(WorkspaceFiles.MaximumFileBytes, CancellationToken.None));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reloads the shown pull request when its checkout's HEAD moved, its working tree gained or lost uncommitted
    /// changes, or a file the diff shows changed outside the app.
    /// </summary>
    private async Task RefreshMovedCheckoutAsync(string root, CheckoutChanges changes, IReadOnlyCollection<string> externalFiles)
    {
        if (_shownReview is not { Diff: { Checkout: { } checkout } diff } document
            || !WorkspaceStore.PathComparer.Equals(NormalizeRoot(checkout.Path), root)
            || (!diff.IsWorkingTree && !changes.GitState && !changes.Overflowed))
            return;

        (string Head, IReadOnlySet<string> Changed) probe;
        try
        {
            probe = await Task.Run(() => _reviews.ProbeCheckoutAsync(checkout.Path, CancellationToken.None));
        }
        catch (CommandException)
        {
            return;
        }

        if (_shownReview != document || document.Diff != diff)
            return;
        var refresh = !string.Equals(probe.Head, checkout.LocalHead, StringComparison.OrdinalIgnoreCase);
        if (!refresh && diff.IsWorkingTree)
        {
            refresh = changes.Overflowed || probe.Changed.Count > 0 != diff.HasUncommittedChanges;
            if (!refresh && externalFiles.Count > 0)
            {
                // Build output and other ignored files aren't in the diff or Git's status, so they don't count.
                var listed = document.FileSets[""].Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
                refresh = externalFiles.Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
                    .Any(path => listed.Contains(path) || probe.Changed.Contains(path));
            }
        }

        if (refresh)
            await RefreshReviewFilesAsync(document);
    }
}
