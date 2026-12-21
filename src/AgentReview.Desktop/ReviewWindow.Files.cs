using System.Text.Json;
using Avalonia.Interactivity;
using AgentReview.Core;
using AgentReview.Desktop.Editor;

namespace AgentReview.Desktop;

public sealed partial class ReviewWindow
{
    private CancellationTokenSource? _fileLoad;
    private readonly Dictionary<string, ReviewBrowserItem> _reviewFileRows = new(WorkspaceStore.PathComparer);

    private async void AllFilesToggled(object? sender, RoutedEventArgs args)
    {
        if (_shownReview is not { } document)
        {
            return;
        }

        document.ShowAllFiles = AllFilesToggle.IsChecked == true;
        UpdateReviewBrowserHeading(document);
        UpdateReviewFiles();
        await EnsureAllFilesAsync(document);
    }

    private async Task<bool> ShowWorkingTreeFileAsync(ReviewDocument document, ReviewBrowserItem page, string worktree, string? progress)
    {
        using var load = new CancellationTokenSource();
        _fileLoad = load;
        CodeBlock block;
        string? notice;
        try
        {
            (block, notice) = await LoadCheckoutFileAsync(new GoToFile(worktree, page.Path, null), load.Token);
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Binary, oversized, and unreadable files show as the read-only view explains them.
            return false;
        }
        finally
        {
            if (_fileLoad == load)
                _fileLoad = null;
        }

        if (_shownReview == document && document.ActivePage == page)
        {
            var refreshStatus = OwnsFileStatus(document, progress);
            Diff.SetBlocks([block]);
            UpdateFileTitle();
            ApplyPendingReveal(page.Path, block);
            if (refreshStatus)
            {
                if (notice is not null)
                    RefineItemStatus(notice);
                else
                    UpdateDiffStatus(document, refinement: true);
            }
        }

        return true;
    }

    /// <summary>
    /// Indexes the rows whose files are working-tree buffers by full path, so an edit marks its row without a scan.
    /// Changed files belong to the selection's working-tree runs, which may be any explicitly selected iterations, when
    /// one of those runs leaves the file on disk; unchanged files open from the working tree only when the whole pull
    /// request is. Rebuilding the list runs on every search keystroke, so paths are combined without the disk checks
    /// that loading a buffer makes; a path those checks reject never has a buffer to match.
    /// </summary>
    private void IndexReviewFileRows(ReviewDocument document, IEnumerable<ReviewBrowserItem> rows)
    {
        _reviewFileRows.Clear();
        var unchangedTree = ReviewWorkingTree(document);
        var workingTreeBlocks = new Dictionary<DiffBlock, string>(ReferenceEqualityComparer.Instance);
        foreach (var (diff, blocks) in document.Current.Runs)
            if (diff is { IsWorkingTree: true, Worktree: { } worktree })
                foreach (var block in blocks)
                    if (ReviewDiffPaths.Change(block) != FileChange.Deleted)
                        workingTreeBlocks.TryAdd(block, worktree);

        foreach (var row in rows)
        {
            row.IsDirty = false;
            if (row.IsOverview || row.IsDirectory)
                continue;
            // A changed row's path is flattened onto one line for display; its buffer opens at the diff's own path.
            var (tree, path) = row.Blocks.Count == 0 ? (unchangedTree, row.Path)
                : row.Blocks.Where(workingTreeBlocks.ContainsKey)
                    .Select(block => (workingTreeBlocks[block], ReviewDiffPaths.HeadPath(block) ?? row.Path))
                    .FirstOrDefault();
            if (tree is not null && path is not null && CheckoutPaths.Combine(tree, path) is { } full)
                _reviewFileRows.TryAdd(full, row);
        }

        if (_reviewFileRows.Count != 0)
            foreach (var buffer in UnsavedFiles)
                UpdateReviewFileLabel(buffer);
    }

    private void UpdateReviewFileLabel(CodeBlock buffer)
    {
        if (buffer.File is { } file && _reviewFileRows.TryGetValue(file.FullPath, out var row))
            row.IsDirty = buffer.IsDirty;
    }

    private static string? ReviewWorkingTree(ReviewDocument document) =>
        document is { Diff: { IsWorkingTree: true, Worktree: { } worktree }, Current.Label.Length: 0 } ? worktree : null;

    private void UpdateReviewBrowserHeading(ReviewDocument document)
    {
        AllFilesToggle.IsChecked = document.ShowAllFiles;
        ReviewBrowserHeading.Text = document.ShowAllFiles ? "ALL FILES" : "CHANGED FILES";
    }

    /// <summary>Loads the file list at the pull request head the first time the all-files view needs it.</summary>
    private async Task EnsureAllFilesAsync(ReviewDocument document)
    {
        if (!document.ShowAllFiles || document.AllFiles is not null
            || document.AllFilesLoad is { IsCancellationRequested: false }
            || document.Diff is not { } diff || document.Workspace is not { } workspace)
        {
            return;
        }

        document.AllFilesFailed = false;
        using var load = new CancellationTokenSource();
        document.AllFilesLoad = load;
        var refreshStatus = false;
        try
        {
            var (paths, truncated) = await Task.Run(() => _reviews.ListPullRequestFilesAsync(workspace, diff, load.Token),
                load.Token);
            refreshStatus = ShowsDiffStatus(document);
            document.AllPathsTruncated = truncated;
            document.AllPaths = paths;
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error) when (error is CommandException or IOException or JsonException or UnauthorizedAccessException)
        {
            document.AllFilesFailed = true;
            if (_shownReview == document)
            {
                if (ShowsDiffStatus(document))
                    Status.Text = error is GitHubAuthException ? "GitHub sign-in expired."
                        : $"Couldn't list repository files: {OneLine(error.Message)}";
                if (error is GitHubAuthException auth)
                {
                    ShowAuthExpired(auth.Host);
                }
            }
        }
        finally
        {
            if (document.AllFilesLoad == load)
            {
                document.AllFilesLoad = null;
            }
        }

        if (_shownReview == document)
        {
            UpdateReviewFiles();
            if (refreshStatus)
                UpdateDiffStatus(document, refinement: true);
        }
    }

    /// <summary>
    /// Shows a file the pull request doesn't change, read at the pull request head. When the head is the working tree,
    /// that's the file itself, which opens as its editable buffer.
    /// </summary>
    private async Task ShowUnchangedFileAsync(ReviewDocument document, ReviewBrowserItem page, bool showStatus)
    {
        var progress = showStatus ? $"Loading {page.Path}..." : null;
        if (progress is not null)
            Status.Text = progress;
        if (document is { Diff: { IsWorkingTree: true, Worktree: { } worktree }, Current.Label.Length: 0 }
            && await ShowWorkingTreeFileAsync(document, page, worktree, progress))
            return;

        if (document.FileContents.TryGetValue(page.Path, out var cached))
        {
            Diff.SetBlocks([cached]);
            ApplyPendingReveal(page.Path, cached);
            return;
        }

        Diff.SetBlocks([]);
        if (document.Diff is not { } diff || document.Workspace is not { } workspace)
        {
            return;
        }

        using var load = new CancellationTokenSource();
        _fileLoad = load;
        try
        {
            var text = await Task.Run(() => _reviews.ReadPullRequestFileAsync(workspace, diff, page.Path, load.Token),
                load.Token);
            SurfaceBlock block = text.Contains('\0') ? new ProseBlock(page.Path, "Binary file.")
                : text.Length > WorkspaceFiles.MaximumFileBytes ? new ProseBlock(page.Path, "This file is too large to show.")
                : new CodeBlock(page.Path, text.ReplaceLineEndings("\n").TrimEnd('\n')) { LanguagePath = page.Path };
            document.FileContents[page.Path] = block;
            if (_shownReview == document && document.ActivePage == page)
            {
                var refreshStatus = OwnsFileStatus(document, progress);
                Diff.SetBlocks([block]);
                ApplyPendingReveal(page.Path, block);
                if (refreshStatus)
                    UpdateDiffStatus(document, refinement: true);
            }
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException)
        {
            if (_shownReview == document && document.ActivePage == page)
            {
                if (OwnsFileStatus(document, progress))
                    Status.Text = error is GitHubAuthException ? "GitHub sign-in expired."
                        : $"Couldn't load {page.Path}: {OneLine(error.Message)}";
                if (error is GitHubAuthException auth)
                {
                    ShowAuthExpired(auth.Host);
                }
            }
        }
        finally
        {
            if (_fileLoad == load)
            {
                _fileLoad = null;
            }
        }
    }

    private bool OwnsFileStatus(ReviewDocument document, string? progress) =>
        progress is not null && (Status.Text == progress || ShowsDiffStatus(document));

    /// <summary>Stops loading an unchanged file's source when the reviewer navigates elsewhere.</summary>
    private void CancelFileLoad()
    {
        var previous = _fileLoad;
        _fileLoad = null;
        previous?.Cancel();
    }
}
