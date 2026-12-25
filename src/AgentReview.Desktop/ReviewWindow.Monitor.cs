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
                Track(CheckoutChangedAsync(root, new([], GitState: true, Overflowed: false)));
            ReconcileMonitors();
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
                Track(StartMonitorAsync(root));
        }
    }

    private async Task StartMonitorAsync(string root)
    {
        try
        {
            var gitDirectory = await Task.Run(() => CheckoutMonitor.FindGitDirectoryAsync(_reviews.Run, root, CancellationToken.None));
            if (_closed || _monitors.ContainsKey(root))
                return;

            _monitors[root] = new CheckoutMonitor(root, gitDirectory, _watchers,
                changes => _work.Post(() => Track(CheckoutChangedAsync(root, changes))), time: _time);
            // The checkout may have moved while it wasn't watched.
            ReconcileMonitors();
        }
        catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException)
        {
            if (!_closed)
                OutputChannels.Shared.Get("Git").Write(
                    $"Couldn't verify the Git directory for {root}; checkout monitoring will retry when reconciled.");
        }
        finally
        {
            _startingMonitors.Remove(root);
        }
    }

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
        var diskChecks = new Dictionary<CodeBlock, LocalFileDiskCheck>();
        foreach (var block in buffers)
            diskChecks[block] = await CheckFileOnDiskAsync(block);

        var externalFiles = changes.Files.Where(path => !_openFiles.TryGetValue(path, out var open)
            || !diskChecks.TryGetValue(open, out var check)
            || check.State is LocalFileDiskState.Changed or LocalFileDiskState.Missing or LocalFileDiskState.Unreadable).ToArray();
        await RefreshMovedCheckoutAsync(root, changes, externalFiles);

        foreach (var (block, check) in diskChecks)
        {
            if (!_openFiles.Values.Contains(block))
                continue;
            if (check.State == LocalFileDiskState.Unreadable)
            {
                if (IsBufferShown(block))
                    Status.Text = $"Couldn't verify {block.File!.Path} on disk: {OneLine(check.Error!.Message)}. Keeping the open buffer.";
            }
            else if ((check.State is LocalFileDiskState.Changed or LocalFileDiskState.Missing) && !block.IsDirty)
                await ReloadAsync(block);
            else if ((check.State is LocalFileDiskState.Changed or LocalFileDiskState.Missing) && IsBufferShown(block))
                Status.Text = $"{block.File!.Path} changed on disk. :e! discards your changes and reloads it; :w! overwrites it.";
        }
    }

    private static Task<LocalFileDiskCheck> CheckFileOnDiskAsync(CodeBlock block) =>
        Task.Run(() => block.File!.CheckOnDiskAsync(WorkspaceFiles.MaximumFileBytes, CancellationToken.None));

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
            if (_shownReview == document && document.Diff == diff)
                Status.Text = "Couldn't verify the checkout; keeping the current diff.";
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
