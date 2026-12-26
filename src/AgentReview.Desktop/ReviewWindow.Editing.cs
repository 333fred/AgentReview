using Avalonia.Controls;
using AgentReview.Core;
using AgentReview.Core.Editing;
using AgentReview.Desktop.Editor;

namespace AgentReview.Desktop;

/// <summary>
/// Editing checkout files. Each opened file keeps its buffer, like a hidden Vim buffer, so leaving it doesn't lose
/// unsaved changes; <c>:w</c> saves and <c>:e</c> reloads.
/// </summary>
public sealed partial class ReviewWindow
{
    private readonly Dictionary<string, CodeBlock> _openFiles = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    // Saves and reloads run one at a time, in the order they were asked for, so an older snapshot never lands last.
    private readonly SemaphoreSlim _fileWrites = new(1, 1);
    private readonly LatestOnly _editableFileAttachment = new();
    private readonly LanguageDocuments _languages = new();
    private CancellationTokenSource? _shownDiffHighlight;
    private bool _closed;
    private bool _discardUnsaved;
    internal Func<Task>? BeforeCheckoutFileCheck { get; set; }

    internal IEnumerable<CodeBlock> UnsavedFiles => _openFiles.Values.Where(block => block.IsDirty);

    private void InitializeEditing()
    {
        AttachEditing(Diff);
        Diff.CodeEdited += _ => _shownDiffHighlight?.Cancel();
        Diff.DiffRediffed += block => Track(HighlightShownDiffAsync([block]));
        Closed += async (_, _) =>
        {
            using var busy = _work.Begin();
            _closed = true;
            _editableFileAttachment.Invalidate();
            _shownDiffHighlight?.Cancel();
            await _languages.DisposeAsync();
        };
        Closing += (_, e) =>
        {
            var unsaved = UnsavedFiles.Count();
            if (unsaved == 0 || _discardUnsaved)
                return;
            e.Cancel = true;
            _discardUnsaved = true;
            Status.Text = unsaved == 1
                ? $"{UnsavedFiles.First().File!.Path} has unsaved changes. Save with :w, or close again to discard them."
                : $"{unsaved} files have unsaved changes. Save them with :wa, or close again to discard them.";
        };
    }

    /// <summary>Lets an editor surface save and reload the files it edits.</summary>
    private void AttachEditing(DocumentSurface surface)
    {
        surface.CommandHandler = command => RunFileCommand(surface, command);
        surface.CodeEdited += buffer =>
        {
            _discardUnsaved = false;
            UpdateReviewFileLabel(buffer);
            UpdateFileTitles();
        };
    }

    /// <summary>
    /// The editable buffer for a checkout file: the open one when it has edits or still matches the disk, else a fresh
    /// load. The notice reports edits to a file that has since changed on disk.
    /// </summary>
    private async Task<CheckoutFileLoad> LoadCheckoutFileAsync(GoToFile file, CancellationToken cancellationToken)
    {
        var full = CheckoutPaths.Resolve(file.Root!, file.Path) ?? throw new IOException("The file is outside its checkout.");
        if (_openFiles.TryGetValue(full, out var open))
        {
            if (BeforeCheckoutFileCheck is { } beforeCheck)
                await beforeCheck();
            var check = await Task.Run(() => open.File!.CheckOnDiskAsync(WorkspaceFiles.MaximumFileBytes, cancellationToken),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (_openFiles.TryGetValue(full, out var currentOpen) && ReferenceEquals(currentOpen, open))
            {
                if (check.State == LocalFileDiskState.Unreadable)
                    return new(open, $"Couldn't verify {file.Path} on disk: {OneLine(check.Error!.Message)}. Keeping the open buffer.",
                        DiskStateUnverified: true);

                if (open.IsDirty)
                {
                    if (check.State != LocalFileDiskState.Unchanged)
                        return new(open, $"{file.Path} changed on disk. :e! discards your changes and reloads it; :w! overwrites it.",
                            DiskStateUnverified: false);
                    return new(open, null, DiskStateUnverified: false);
                }

                if (check.State == LocalFileDiskState.Unchanged)
                    return new(open, null, DiskStateUnverified: false);
            }
            else if (currentOpen is not null)
                return new(currentOpen, null, DiskStateUnverified: false);
        }

        var loaded = await Task.Run(() => LocalTextFile.LoadAsync(file.Root!, file.Path, WorkspaceFiles.MaximumFileBytes,
            cancellationToken), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        // Another open or an edit may have claimed the path while the file loaded; keep that buffer.
        if (_openFiles.TryGetValue(full, out var current) && (!ReferenceEquals(current, open) || current.IsDirty))
            return new(current, null, DiskStateUnverified: false);
        // Replacing a buffer a view shows would leave that view editing a file nobody tracks; :e reloads it there.
        if (current is not null && IsBufferShown(current))
            return new(current, $"{file.Path} changed on disk. :e reloads it.", DiskStateUnverified: false);
        var block = new CodeBlock(loaded);
        RegisterBuffer(full, block);
        return new(block, null, DiskStateUnverified: false);
    }

    private sealed record CheckoutFileLoad(CodeBlock Block, string? Notice, bool DiskStateUnverified);

    /// <summary>Whether a view shows the buffer: as a file opened with <c>,f</c> or a review page, or as a diff's right side.</summary>
    private bool IsBufferShown(CodeBlock block) => EditorSurfaces.Any(surface => ShowsBuffer(surface, block));

    /// <summary>Makes <paramref name="block"/> the buffer for a file, in place of any earlier one.</summary>
    private void RegisterBuffer(string full, CodeBlock block)
    {
        if (_openFiles.TryGetValue(full, out var previous))
            _languages.Untrack(previous);
        _openFiles[full] = block;
        _languages.Track(block);
        ReconcileMonitors();
    }

    /// <summary>
    /// Lets the right side of a diff edit its file when it shows the working tree as the newest content, sharing the
    /// buffer that <c>,f</c> opens for the same file.
    /// </summary>
    private async Task AttachEditableFileAsync(ReviewDocument document, ReviewBrowserItem page)
    {
        using var attachment = _editableFileAttachment.Begin();
        if (_closed)
            return;
        var status = CaptureStatus();
        bool Shown() => !_closed && _shownReview == document && document.ActivePage == page;
        bool IsCurrent() => attachment.TryApply(() => { }) && Shown();
        void PublishStatus(string message, bool failure = false)
        {
            if (status.IsCurrent)
                Status.Text = message;
            else if (failure)
                OutputChannels.Shared.Get("Git").Write(message);
        }
        bool TryApply(Action action) => attachment.TryApply(() =>
        {
            if (Shown())
                action();
        });

        // Anchors that couldn't read the file mark rows that may not match the disk, so they stay read-only.
        if (page.Blocks is not [DiffBlock { IsWholeFile: true } block] || (block.File is null && block.Anchors?.Unavailable is not null)
            || document.Current.Runs.FirstOrDefault(run => run.Blocks.Contains(block)).Diff is not { IsWorkingTree: true, Worktree: { } worktree } diff
            || ReviewDiffPaths.SidePath(block, right: true) is not { } path)
            return;

        void Detach()
        {
            block.DetachFile();
            if (Shown())
                Diff.FilesAttached();
        }

        // A reload replaces the file's buffer; editing the old one would lose the edits.
        if (block.File is { } attached && (CheckoutPaths.Resolve(worktree, path) is not { } full
            || !_openFiles.TryGetValue(full, out var registered) || !ReferenceEquals(registered, attached)))
            Detach();

        try
        {
            // The checkout may have moved to another commit since the diff loaded, when its files aren't this diff's.
            bool checkedOut;
            try
            {
                checkedOut = await _reviews.IsCheckedOutAsync(worktree, diff.LocalHead ?? diff.Head, attachment.Token);
            }
            catch (OperationCanceledException) when (attachment.Token.IsCancellationRequested)
            {
                return;
            }
            catch (CommandException)
            {
                TryApply(() =>
                {
                    if (block.File is not null)
                        Detach();
                    PublishStatus("Couldn't verify the checkout; the diff is read-only until it can be reloaded.", failure: true);
                });
                return;
            }

            if (!IsCurrent())
                return;
            if (!checkedOut)
            {
                TryApply(() =>
                {
                    if (block.File is not null)
                        Detach();
                    PublishStatus("The checkout is no longer at this pull request's head, so the diff is read-only. Reload to compare it again.");
                });
                return;
            }

            var loaded = await LoadCheckoutFileAsync(new GoToFile(worktree, path, null), attachment.Token);
            TryApply(() =>
            {
                if (loaded.DiskStateUnverified)
                {
                    if (block.File is not null)
                        Detach();
                    PublishStatus($"{loaded.Notice} The diff is read-only.", failure: true);
                    return;
                }

                if (loaded.Notice is not null)
                    PublishStatus(loaded.Notice);
                if (ReferenceEquals(block.File, loaded.Block))
                    return;
                block.AttachFile(loaded.Block);
                Diff.FilesAttached();
                // Lines the buffer changed since the diff loaded lost their colors when it was diffed again.
                if (block.File is { IsDirty: true })
                    Track(HighlightShownDiffAsync([block]));
            });
        }
        catch (OperationCanceledException) when (attachment.Token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or CommandException)
        {
            TryApply(() =>
            {
                if (block.File is not null)
                    Detach();
                PublishStatus($"Couldn't verify or open {path}; the diff is read-only.", failure: true);
            });
        }
    }

    /// <summary>
    /// Highlights shown diffs again, with the language server of a trusted checkout where one serves the file. Its
    /// buffers are open in the server, so edits are classified as typed, without saving.
    /// </summary>
    private async Task HighlightShownDiffAsync(IReadOnlyList<DiffBlock> blocks)
    {
        if (_closed || _shownReview is not { } document)
            return;

        if (!IsEditingInlineComment)
            UpdateInlineComments(force: true);
        else
            _inlineCommentsStale = true;

        _shownDiffHighlight?.Cancel();
        using var request = new CancellationTokenSource();
        _shownDiffHighlight = request;
        var token = request.Token;
        try
        {
            foreach (var block in blocks)
            {
                if (!Diff.Blocks.Contains(block)
                    || document.Current.Runs.FirstOrDefault(run => run.Blocks.Contains(block)).Diff is not { } diff)
                    continue;

                var rows = block.SourceLines;
                string? notice = null;
                Core.Language.LanguageWorkspace? language = null;
                if (document.EnableRoslyn && diff.Worktree is { } worktree && ReviewDiffPaths.SidePath(block, right: true) is { } path)
                {
                    try
                    {
                        language = await _languages.WorkspaceAsync(worktree, path, token);
                    }
                    catch (Exception error) when (error is CommandException or IOException or InvalidDataException
                        or System.Text.Json.JsonException)
                    {
                        notice = $"Semantic highlighting unavailable: {OneLine(error.Message)}";
                    }
                }

                var highlight = await Task.Run(() => ReviewDiffHighlighting.HighlightAsync(_reviews, diff, [block], language, token), token);
                if (token.IsCancellationRequested || _shownReview != document || !Diff.Blocks.Contains(block)
                    || !ReferenceEquals(block.SourceLines, rows) || !highlight.Files.TryGetValue(block, out var spans))
                    continue;

                block.Highlight = spans;
                Diff.RefreshSyntaxHighlighting();
                if ((notice ?? highlight.Notice) is { } shown)
                    Status.Text = shown;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_shownDiffHighlight, request))
                _shownDiffHighlight = null;
        }
    }
    private void UpdateFileTitle()
    {
        if (_shownReview is { } review)
        {
            var page = review.ActivePage;
            if (!page.IsOverview && page.Blocks.Count == 0
                && Diff.Blocks is [CodeBlock { File: { } local } code]
                && WorkspaceStore.PathComparer.Equals(local.Path, page.Path))
                SetDocumentTitle(page.Path, code.IsDirty);
            else
                SetDocumentTitle(review.Title);
        }
        else if (_shownCheckoutFile is { } file && _shownCheckoutBlock is { } block)
            SetDocumentTitle(block.IsEditable ? file.Path : $"{file.Path} [RO]", block.IsDirty);
    }

    private void SetDocumentTitle(string title, bool dirty = false)
    {
        DiffTitle.Text = title;
        DiffTitleDirtyMark.IsVisible = dirty;
        Dock.SetTitle(Panes.Document, title, dirty);
    }

    private bool RunFileCommand(DocumentSurface surface, VimCommand command)
    {
        switch (command.Name)
        {
            case "write" or "wq" or "xit" when surface.EditableFile is { } code:
                if (command.Argument.Length > 0)
                {
                    Status.Text = "Saving to another file isn't supported.";
                    return true;
                }

                if (command.Name == "xit" && !code.IsDirty)
                {
                    Status.Text = "No changes to save.";
                    CloseEditorFor(surface, command);
                    return true;
                }

                surface.RediffNow();
                if (command.Name == "write")
                    Track(SaveAsync([code], command.Bang));
                else
                    Track(SaveAndCloseAsync(surface, code, command));
                return true;
            case "wa" or "wall":
                var unsaved = UnsavedFiles.ToList();
                if (unsaved.Count == 0)
                    Status.Text = "No files have unsaved changes.";
                else
                    Track(SaveAsync(unsaved, command.Bang));
                return true;
            case "edit" when surface.EditableFile is { } code:
                if (command.Argument.Length > 0)
                {
                    Status.Text = "Open files with ,f.";
                    return true;
                }

                if (code.IsDirty && !command.Bang)
                {
                    Status.Text = "This file has unsaved changes. :e! discards them.";
                    return true;
                }

                Track(ReloadAsync(code));
                return true;
            case "split" or "vsplit":
                var side = command.Name == "split" ? Core.Layout.DockSide.Bottom : Core.Layout.DockSide.Right;
                var shown = CheckoutFileIn(surface)?.File;
                int? line = surface.CaretInCode()?.Line;
                // A pull request's file opens from its checkout, at the line the caret is on there.
                if (shown is null && surface == Diff && CurrentLocalFile() is { } local)
                    (shown, line) = (new GoToFile(local.Root, local.Path, _shownReview?.Workspace?.RepositoryIdentity), local.Line - 1);
                if (command.Argument.Length == 0)
                {
                    if (shown is not { Root: not null })
                    {
                        Status.Text = "Only files from a checkout open to the side.";
                        return true;
                    }

                    Track(OpenBesideAsync(shown, line, side));
                    return true;
                }

                if (shown?.Root is not { } root)
                {
                    Status.Text = "Open a file from a checkout first, to open others relative to it.";
                    return true;
                }

                Track(OpenBesideAsync(new GoToFile(root, command.Argument.Replace('\\', '/'), shown?.Repository), null, side));
                return true;
            case "quit" when EditorOf(surface) is { } view:
                Dock.Close(view.Pane);
                return true;
            default:
                return false;
        }
    }

    /// <summary>Closes an editor beside the document after <c>:wq</c> or <c>:x</c>; the document itself stays.</summary>
    private void CloseEditorFor(DocumentSurface surface, VimCommand command)
    {
        if (command.Name is "wq" or "xit" && EditorOf(surface) is { } view)
            Dock.Close(view.Pane);
    }

    /// <summary>Saves for <c>:wq</c> or <c>:x</c>, closing the editor only once its file saved with nothing newer to save.</summary>
    private async Task SaveAndCloseAsync(DocumentSurface surface, CodeBlock code, VimCommand command)
    {
        if (await SaveAsync([code], command.Bang) && !code.IsDirty && ReferenceEquals(surface.EditableFile, code))
            CloseEditorFor(surface, command);
    }

    /// <returns>Whether every file saved.</returns>
    private async Task<bool> SaveAsync(IReadOnlyList<CodeBlock> blocks, bool force)
    {
        await _fileWrites.WaitAsync();
        try
        {
            var saved = 0;
            foreach (var block in blocks)
            {
                var file = block.File!;
                // Read the text once the earlier saves are done, so the newest edits are what's written.
                var revision = block.Document.Revision;
                var snapshot = block.Document.Current;
                var text = snapshot.Text;
                try
                {
                    await Task.Run(() => file.SaveAsync(text, force, WorkspaceFiles.MaximumFileBytes, CancellationToken.None));
                    block.SavedRevision = revision;
                    _languages.Saved(block, snapshot);
                    UpdateReviewFileLabel(block);
                    UpdateFileTitles();
                    saved++;
                }
                catch (LocalFileChangedException)
                {
                    Status.Text = $"{file.Path} changed on disk since it was opened. :w! overwrites it; :e! reloads it.";
                    return false;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Status.Text = $"Couldn't save {file.Path}: {OneLine(error.Message)}";
                    return false;
                }
            }

            _discardUnsaved = false;
            foreach (var surface in EditorSurfaces)
                surface.InvalidateVisual();
            Status.Text = blocks.Count == 1 ? $"Saved {blocks[0].File!.Path}." : $"Saved {saved} files.";
            return true;
        }
        finally
        {
            _fileWrites.Release();
        }
    }

    private async Task ReloadAsync(CodeBlock code)
    {
        var file = code.File!;
        await _fileWrites.WaitAsync();
        try
        {
            var revision = code.Document.Revision;
            var loaded = await Task.Run(() => LocalTextFile.LoadAsync(file.Root, file.Path, WorkspaceFiles.MaximumFileBytes,
                CancellationToken.None));
            if (code.Document.Revision != revision)
            {
                Status.Text = $"Kept {file.Path} as it is: it was edited while reloading.";
                return;
            }

            var block = new CodeBlock(loaded);
            if (_openFiles.TryGetValue(file.FullPath, out var registered) && ReferenceEquals(registered, code))
                RegisterBuffer(file.FullPath, block);
            UpdateReviewFileLabel(block);
            var reloaded = false;
            foreach (var surface in EditorSurfaces)
            {
                // Diffs of the file shown elsewhere pick up the new buffer when they're shown again.
                var diffs = surface.Blocks.OfType<DiffBlock>().Where(diff => ReferenceEquals(diff.File, code)).ToList();
                if (diffs.Count > 0)
                {
                    foreach (var diff in diffs)
                        diff.AttachFile(block);
                    surface.FilesAttached();
                    if (surface == Diff)
                        Track(HighlightShownDiffAsync(diffs));
                    reloaded = true;
                    continue;
                }

                if (!surface.Blocks.Contains(code))
                    continue;
                var (_, row) = surface.CursorPosition;
                if (surface == Diff && ReferenceEquals(_shownCheckoutBlock, code))
                    _shownCheckoutBlock = block;
                if (EditorOf(surface) is { } view && ReferenceEquals(view.Block, code))
                    view.Block = block;
                surface.SetBlocks([block]);
                CenterSoon(block, Math.Min(row, block.RowCount - 1), surface);
                reloaded = true;
            }

            if (!reloaded)
                return;
            UpdateFileTitles();
            Status.Text = $"Reloaded {file.Path}.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Status.Text = $"Couldn't reload {file.Path}: {OneLine(error.Message)}";
        }
        finally
        {
            _fileWrites.Release();
        }
    }
}
