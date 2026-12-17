using Avalonia.Controls;
using CopilotWorkspaces.Core;
using CopilotWorkspaces.Core.Editing;
using CopilotWorkspaces.Desktop.Editor;

namespace CopilotWorkspaces.Desktop;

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
    private bool _discardUnsaved;

    internal IEnumerable<CodeBlock> UnsavedFiles => _openFiles.Values.Where(block => block.IsDirty);

    private void InitializeEditing()
    {
        Diff.CommandHandler = RunFileCommand;
        Diff.CodeEdited += code =>
        {
            _discardUnsaved = false;
            if (ReferenceEquals(code, _shownCheckoutBlock))
                UpdateFileTitle();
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

    /// <summary>
    /// The editable buffer for a checkout file: the open one when it has edits or still matches the disk, else a fresh
    /// load. The notice reports edits to a file that has since changed on disk.
    /// </summary>
    private async Task<(CodeBlock Block, string? Notice)> LoadCheckoutFileAsync(GoToFile file, CancellationToken cancellationToken)
    {
        var full = CheckoutPaths.Resolve(file.Root!, file.Path) ?? throw new IOException("The file is outside its checkout.");
        if (_openFiles.TryGetValue(full, out var open))
        {
            if (open.IsDirty)
            {
                if (!await Task.Run(() => open.File!.IsUnchangedOnDiskAsync(WorkspaceFiles.MaximumFileBytes, cancellationToken),
                    cancellationToken))
                    return (open, $"{file.Path} changed on disk. :e! discards your changes and reloads it; :w! overwrites it.");
                return (open, null);
            }

            if (await Task.Run(() => open.File!.IsUnchangedOnDiskAsync(WorkspaceFiles.MaximumFileBytes, cancellationToken),
                cancellationToken))
                return (open, null);
        }

        var loaded = await Task.Run(() => LocalTextFile.LoadAsync(file.Root!, file.Path, WorkspaceFiles.MaximumFileBytes,
            cancellationToken), cancellationToken);
        // Another open or an edit may have claimed the path while the file loaded; keep that buffer.
        if (_openFiles.TryGetValue(full, out var current) && (!ReferenceEquals(current, open) || current.IsDirty))
            return (current, null);
        var block = new CodeBlock(loaded);
        _openFiles[full] = block;
        return (block, null);
    }

    private void UpdateFileTitle()
    {
        if (_shownCheckoutFile is { } file && _shownCheckoutBlock is { } block)
            DiffTitle.Text = block.IsDirty ? $"{file.Path} [+]" : block.IsEditable ? file.Path : $"{file.Path} [RO]";
    }

    private bool RunFileCommand(VimCommand command)
    {
        switch (command.Name)
        {
            case "write" or "wq" or "xit" when Diff.EditableCode is { } code:
                if (command.Argument.Length > 0)
                {
                    Status.Text = "Saving to another file isn't supported.";
                    return true;
                }

                if (command.Name == "xit" && !code.IsDirty)
                {
                    Status.Text = "No changes to save.";
                    return true;
                }

                _ = SaveAsync([code], command.Bang);
                return true;
            case "wa" or "wall":
                var unsaved = UnsavedFiles.ToList();
                if (unsaved.Count == 0)
                    Status.Text = "No files have unsaved changes.";
                else
                    _ = SaveAsync(unsaved, command.Bang);
                return true;
            case "edit" when Diff.EditableCode is { } code:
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

                _ = ReloadAsync(code);
                return true;
            default:
                return false;
        }
    }

    private async Task SaveAsync(IReadOnlyList<CodeBlock> blocks, bool force)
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
                var text = block.Document.Text;
                try
                {
                    await Task.Run(() => file.SaveAsync(text, force, WorkspaceFiles.MaximumFileBytes, CancellationToken.None));
                    block.SavedRevision = revision;
                    saved++;
                }
                catch (LocalFileChangedException)
                {
                    Status.Text = $"{file.Path} changed on disk since it was opened. :w! overwrites it; :e! reloads it.";
                    return;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Status.Text = $"Couldn't save {file.Path}: {OneLine(error.Message)}";
                    return;
                }
            }

            _discardUnsaved = false;
            UpdateFileTitle();
            Status.Text = blocks.Count == 1 ? $"Saved {blocks[0].File!.Path}." : $"Saved {saved} files.";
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
                _openFiles[file.FullPath] = block;
            if (!ReferenceEquals(_shownCheckoutBlock, code) || !Diff.Blocks.Contains(code))
                return;
            var (_, row) = Diff.CursorPosition;
            _shownCheckoutBlock = block;
            Diff.SetBlocks([block]);
            CenterSoon(block, Math.Min(row, block.RowCount - 1));
            UpdateFileTitle();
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
