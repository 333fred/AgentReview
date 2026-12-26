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
    private readonly HashSet<string> _gitDirectoryUnavailable = new(WorkspaceStore.PathComparer);
    private readonly HashSet<string> _pendingMonitorRescans = new(WorkspaceStore.PathComparer);
    private readonly Dictionary<string, ReviewDocument> _pendingMonitorRescanReviews = new(WorkspaceStore.PathComparer);
    private readonly Dictionary<string, HashSet<string>> _pendingMonitorRescanFiles = new(WorkspaceStore.PathComparer);
    private readonly Dictionary<string, long> _pendingMonitorRescanProbeFailures = new(WorkspaceStore.PathComparer);
    internal Func<Task>? BeforeMonitorDiskCheck { get; set; }

    private enum PendingRecoveryFileEvent { None, Relevant, Unverified }

    private void InitializeMonitoring()
    {
        Activated += (_, _) =>
        {
            // Watchers can miss changes, and Git commands run elsewhere are the usual reason to come back.
            foreach (var root in _monitors.Keys.ToArray())
            {
                if (!_gitDirectoryUnavailable.Contains(root))
                    Track(CheckoutChangedAsync(root, new([], GitState: true, Overflowed: _pendingMonitorRescans.Contains(root))));
            }
            ReconcileMonitors();
        };
        Closed += (_, _) =>
        {
            foreach (var monitor in _monitors.Values)
                monitor.Dispose();
            _monitors.Clear();
            _gitDirectoryUnavailable.Clear();
            _pendingMonitorRescans.Clear();
            _pendingMonitorRescanReviews.Clear();
            _pendingMonitorRescanFiles.Clear();
            _pendingMonitorRescanProbeFailures.Clear();
        };
    }

    /// <summary>Watches the shown pull request's checkout and the checkouts of open buffers, and nothing else.</summary>
    private void ReconcileMonitors()
    {
        if (_closed)
            return;
        foreach (var (root, document) in _pendingMonitorRescanReviews.ToArray())
        {
            if (_shownReview == document)
                continue;
            ClearPendingMonitorRescan(root);
        }
        var roots = GetMonitorRoots();

        foreach (var root in _monitors.Keys.Where(root => !roots.Contains(root)).ToArray())
        {
            _monitors.Remove(root, out var monitor);
            _gitDirectoryUnavailable.Remove(root);
            ClearPendingMonitorRescan(root);
            monitor!.Dispose();
        }

        foreach (var root in roots)
        {
            if ((!_monitors.ContainsKey(root) || _gitDirectoryUnavailable.Contains(root)) && _startingMonitors.Add(root))
                Track(StartMonitorAsync(root));
        }
    }

    private HashSet<string> GetMonitorRoots()
    {
        var roots = new HashSet<string>(WorkspaceStore.PathComparer);
        if (_shownReview?.Diff?.Checkout?.Path is { } checkout)
            roots.Add(NormalizeRoot(checkout));
        if (_shownReview?.CheckoutDirectory is { } reviewDirectory)
        {
            var root = NormalizeRoot(reviewDirectory);
            if (_gitDirectoryUnavailable.Contains(root))
                roots.Add(root);
        }
        foreach (var block in _openFiles.Values)
        {
            if (block.File is { } file)
                roots.Add(NormalizeRoot(file.Root));
        }
        roots.UnionWith(_pendingMonitorRescanReviews.Keys);

        return roots;
    }

    private async Task StartMonitorAsync(string root)
    {
        try
        {
            string? gitDirectory;
            var gitDirectoryUnavailable = false;
            try
            {
                gitDirectory = await Task.Run(() => CheckoutMonitor.FindGitDirectoryAsync(_reviews.Run, root, CancellationToken.None));
            }
            catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException)
            {
                gitDirectory = null;
                gitDirectoryUnavailable = true;
                if (!_closed)
                    OutputChannels.Shared.Get("Git").Write(
                        $"Couldn't verify the Git directory for {root}; file monitoring remains active and Git monitoring will retry when reconciled.");
            }

            if (_closed || !GetMonitorRoots().Contains(root))
                return;

            if (gitDirectoryUnavailable && _monitors.ContainsKey(root))
            {
                _gitDirectoryUnavailable.Add(root);
                Track(CatchUpOpenBuffersAsync(root));
                return;
            }

            var monitor = new CheckoutMonitor(root, gitDirectory, _watchers,
                changes => _work.Post(() => Track(CheckoutChangedAsync(root, changes))), time: _time);
            _monitors.Remove(root, out var previous);
            previous?.Dispose();
            _monitors[root] = monitor;
            var recoveredGitDirectory = !gitDirectoryUnavailable && _gitDirectoryUnavailable.Remove(root);
            if (gitDirectoryUnavailable)
                _gitDirectoryUnavailable.Add(root);

            if (recoveredGitDirectory)
            {
                if (_shownReview is { } document && IsReviewMonitorRoot(document, root))
                {
                    _pendingMonitorRescans.Add(root);
                    _pendingMonitorRescanReviews[root] = document;
                    _pendingMonitorRescanFiles[root] = document.FileSets.GetValueOrDefault("")?.Files
                        .Select(file => file.Path).ToHashSet(StringComparer.Ordinal) ?? [];
                }
                Track(CheckoutChangedAsync(root, new([], GitState: true, Overflowed: true), publishGitFailureStatus: false));
            }
            else
                Track(CatchUpOpenBuffersAsync(root));
            // Buffers may have changed while Git-directory checks were failing.
            if (!gitDirectoryUnavailable)
                ReconcileMonitors();
        }
        catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException)
        {
            if (!_closed)
                OutputChannels.Shared.Get("Git").Write(
                    $"Couldn't monitor checkout {root}; file monitoring will retry when reconciled.");
        }
        finally
        {
            _startingMonitors.Remove(root);
        }
    }

    private static string NormalizeRoot(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private async Task CheckoutChangedAsync(string root, CheckoutChanges changes, bool publishGitFailureStatus = true)
    {
        if (_closed || !_monitors.TryGetValue(root, out var monitor))
            return;

        var status = CaptureStatus();
        var probeFailureVersion = _pendingMonitorRescanProbeFailures.GetValueOrDefault(root);
        var pendingRecoveryFileEvent = await IsPendingRecoveryFileEventAsync(root, changes.Files);
        // Decided before buffers reload: a file that matches its buffer was saved from here, and reloading would make
        // every external change look like that too.
        var buffers = _openFiles.Values.Where(block => block.File is { } file
            && WorkspaceStore.PathComparer.Equals(NormalizeRoot(file.Root), root)
            && (changes.Overflowed || changes.GitState || changes.Files.Contains(file.FullPath))).ToArray();
        var diskChecks = await CheckOpenBuffersOnDiskAsync(buffers);

        var externalFiles = changes.Files.Where(path => !_openFiles.TryGetValue(path, out var open)
            || !diskChecks.TryGetValue(open, out var check)
            || check.State is LocalFileDiskState.Changed or LocalFileDiskState.Missing or LocalFileDiskState.Unreadable).ToArray();
        var checkoutChecked = await RefreshMovedCheckoutAsync(root, changes, externalFiles, publishGitFailureStatus, status,
            pendingRecoveryFileEvent == PendingRecoveryFileEvent.Relevant);
        if (checkoutChecked && (changes.Overflowed || pendingRecoveryFileEvent == PendingRecoveryFileEvent.Relevant)
            && _monitors.TryGetValue(root, out var currentMonitor)
            && ReferenceEquals(monitor, currentMonitor)
            && probeFailureVersion == _pendingMonitorRescanProbeFailures.GetValueOrDefault(root))
        {
            ClearPendingMonitorRescan(root);
        }

        await ApplyOpenBufferChecksAsync(diskChecks, status);
    }

    private async Task CatchUpOpenBuffersAsync(string root)
    {
        if (_closed || !_monitors.ContainsKey(root))
            return;
        var status = CaptureStatus();
        var buffers = _openFiles.Values.Where(block => block.File is { } file
            && WorkspaceStore.PathComparer.Equals(NormalizeRoot(file.Root), root)).ToArray();
        await ApplyOpenBufferChecksAsync(await CheckOpenBuffersOnDiskAsync(buffers), status);
    }

    private async Task<Dictionary<CodeBlock, LocalFileDiskCheck>> CheckOpenBuffersOnDiskAsync(
        IReadOnlyCollection<CodeBlock> buffers)
    {
        var checks = new Dictionary<CodeBlock, LocalFileDiskCheck>();
        foreach (var block in buffers)
        {
            if (BeforeMonitorDiskCheck is { } beforeCheck)
                await beforeCheck();
            checks[block] = await CheckFileOnDiskAsync(block);
        }
        return checks;
    }

    private async Task ApplyOpenBufferChecksAsync(IReadOnlyDictionary<CodeBlock, LocalFileDiskCheck> diskChecks,
        StatusAuthority status)
    {
        foreach (var (block, check) in diskChecks)
        {
            if (!_openFiles.Values.Contains(block))
                continue;
            if (check.State == LocalFileDiskState.Unreadable)
            {
                if (IsBufferShown(block))
                {
                    var message = $"Couldn't verify {block.File!.Path} on disk: {OneLine(check.Error!.Message)}. Keeping the open buffer.";
                    if (status.IsCurrent)
                        Status.Text = message;
                    else
                        OutputChannels.Shared.Get("Git").Write(message);
                }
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
    private async Task<bool> RefreshMovedCheckoutAsync(string root, CheckoutChanges changes, IReadOnlyCollection<string> externalFiles,
        bool publishGitFailureStatus, StatusAuthority status, bool pendingRecoveryFileEvent)
    {
        if (_shownReview is not { } document)
            return false;
        if (pendingRecoveryFileEvent)
        {
            if (!_pendingMonitorRescans.Contains(root)
                || !_pendingMonitorRescanReviews.TryGetValue(root, out var pendingReview)
                || pendingReview != document
                || !IsReviewMonitorRoot(document, root))
                return false;

            var recovered = await RefreshReviewFilesAsync(document, statusAuthority: status);
            return recovered && HasVerifiedCheckout(document);
        }

        if (document.Diff?.Checkout is not { } checkout)
        {
            if (!changes.Overflowed
                || !_pendingMonitorRescanReviews.TryGetValue(root, out var pendingReview)
                || pendingReview != document)
                return false;

            var recovered = await RefreshReviewFilesAsync(document, statusAuthority: status);
            return recovered && HasVerifiedCheckout(document);
        }

        var diff = document.Diff!;
        if (!WorkspaceStore.PathComparer.Equals(NormalizeRoot(checkout.Path), root)
            || (!diff.IsWorkingTree && !changes.GitState && !changes.Overflowed))
            return false;

        (string Head, IReadOnlySet<string> Changed) probe;
        try
        {
            probe = await Task.Run(() => _reviews.ProbeCheckoutAsync(checkout.Path, CancellationToken.None));
        }
        catch (CommandException)
        {
            if (_shownReview == document && document.Diff == diff)
            {
                if (publishGitFailureStatus && status.IsCurrent)
                    Status.Text = "Couldn't verify the checkout; keeping the current diff.";
                else
                    OutputChannels.Shared.Get("Git").Write("Couldn't verify the checkout; keeping the current diff.");
            }
            return false;
        }

        if (_shownReview != document || document.Diff != diff)
            return false;
        var refresh = (changes.Overflowed && (diff.IsWorkingTree || !HasVerifiedCheckout(document)))
            || !string.Equals(probe.Head, checkout.LocalHead, StringComparison.OrdinalIgnoreCase);
        if (!refresh && diff.IsWorkingTree)
        {
            refresh = probe.Changed.Count > 0 != diff.HasUncommittedChanges;
            if (!refresh && externalFiles.Count > 0)
            {
                // Build output and other ignored files aren't in the diff or Git's status, so they don't count.
                var listed = document.FileSets[""].Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
                refresh = externalFiles.Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
                    .Any(path => listed.Contains(path) || probe.Changed.Contains(path));
            }
        }

        if (refresh)
        {
            var refreshed = await RefreshReviewFilesAsync(document, statusAuthority: status);
            return refreshed && (!changes.Overflowed || HasVerifiedCheckout(document));
        }
        return true;
    }

    private static bool HasVerifiedCheckout(ReviewDocument document) =>
        document.Diff?.Checkout is { } checkout && document.Diff.IsWorkingTree == checkout.IsLocal;

    private static bool IsReviewMonitorRoot(ReviewDocument document, string root) =>
        document.Diff?.Checkout?.Path is { } checkout
            && WorkspaceStore.PathComparer.Equals(NormalizeRoot(checkout), root)
        || document.CheckoutDirectory is { } directory
            && WorkspaceStore.PathComparer.Equals(NormalizeRoot(directory), root);

    private async Task<PendingRecoveryFileEvent> IsPendingRecoveryFileEventAsync(string root, IReadOnlyCollection<string> files)
    {
        if (files.Count == 0 || !_pendingMonitorRescans.Contains(root)
            || !_pendingMonitorRescanReviews.TryGetValue(root, out var document)
            || _shownReview != document
            || !_pendingMonitorRescanFiles.TryGetValue(root, out var listed))
            return PendingRecoveryFileEvent.None;

        var paths = files.Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).ToArray();
        if (paths.Any(listed.Contains))
            return PendingRecoveryFileEvent.Relevant;

        try
        {
            var probe = await Task.Run(() => _reviews.ProbeCheckoutAsync(root, CancellationToken.None));
            return _shownReview == document && _pendingMonitorRescans.Contains(root)
                && _pendingMonitorRescanReviews.TryGetValue(root, out var current) && current == document
                ? paths.Any(probe.Changed.Contains) ? PendingRecoveryFileEvent.Relevant : PendingRecoveryFileEvent.None
                : PendingRecoveryFileEvent.None;
        }
        catch (CommandException)
        {
            if (_shownReview != document || !_pendingMonitorRescans.Contains(root)
                || !_pendingMonitorRescanReviews.TryGetValue(root, out var current) || current != document)
                return PendingRecoveryFileEvent.None;

            _pendingMonitorRescanProbeFailures[root] = _pendingMonitorRescanProbeFailures.GetValueOrDefault(root) + 1;
            OutputChannels.Shared.Get("Git").Write(
                "Couldn't verify a file change during monitor recovery; keeping the recovery rescan pending.");
            return PendingRecoveryFileEvent.Unverified;
        }
    }

    private void ClearPendingMonitorRescan(string root)
    {
        _pendingMonitorRescans.Remove(root);
        _pendingMonitorRescanReviews.Remove(root);
        _pendingMonitorRescanFiles.Remove(root);
        _pendingMonitorRescanProbeFailures.Remove(root);
    }
}
