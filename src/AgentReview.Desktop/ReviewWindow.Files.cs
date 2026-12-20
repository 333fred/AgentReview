using System.Text.Json;
using Avalonia.Interactivity;
using AgentReview.Core;
using AgentReview.Desktop.Editor;

namespace AgentReview.Desktop;

public sealed partial class ReviewWindow
{
    private CancellationTokenSource? _fileLoad;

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

    private async Task<bool> ShowWorkingTreeFileAsync(ReviewDocument document, ReviewBrowserItem page, string worktree)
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
            Diff.SetBlocks([block]);
            UpdateFileTitle();
            ApplyPendingReveal(page.Path, block);
            UpdateDiffStatus(document);
            if (notice is not null)
                Status.Text = notice;
        }

        return true;
    }

    private void UpdateReviewFileLabels(ReviewDocument document, IEnumerable<ReviewBrowserItem> rows)
    {
        var dirtyPaths = document is { Diff: { IsWorkingTree: true, Worktree: { } worktree }, Current.Label.Length: 0 }
            ? UnsavedFiles.Select(block => Path.GetRelativePath(worktree, block.File!.FullPath).Replace(Path.DirectorySeparatorChar, '/'))
                .ToHashSet(WorkspaceStore.PathComparer)
            : null;
        foreach (var row in rows)
            row.IsDirty = !row.IsOverview && !row.IsDirectory && row.Change != FileChange.Deleted
                && dirtyPaths?.Contains(row.Path) == true;
    }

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
        try
        {
            var (paths, truncated) = await Task.Run(() => _reviews.ListPullRequestFilesAsync(workspace, diff, load.Token),
                load.Token);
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
            UpdateDiffStatus(document);
        }
    }

    /// <summary>
    /// Shows a file the pull request doesn't change, read at the pull request head. When the head is the working tree,
    /// that's the file itself, which opens as its editable buffer.
    /// </summary>
    private async Task ShowUnchangedFileAsync(ReviewDocument document, ReviewBrowserItem page)
    {
        if (document is { Diff: { IsWorkingTree: true, Worktree: { } worktree }, Current.Label.Length: 0 }
            && await ShowWorkingTreeFileAsync(document, page, worktree))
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
        Status.Text = $"Loading {page.Path}...";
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
                Diff.SetBlocks([block]);
                ApplyPendingReveal(page.Path, block);
                UpdateDiffStatus(document);
            }
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException)
        {
            if (_shownReview == document && document.ActivePage == page)
            {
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

    /// <summary>Stops loading an unchanged file's source when the reviewer navigates elsewhere.</summary>
    private void CancelFileLoad()
    {
        var previous = _fileLoad;
        _fileLoad = null;
        previous?.Cancel();
    }
}
