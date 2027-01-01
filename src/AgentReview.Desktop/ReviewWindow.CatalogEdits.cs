using AgentReview.Core;
using Avalonia.Controls;

namespace AgentReview.Desktop;

public sealed partial class ReviewWindow
{
    private Task _catalogEdits = Task.CompletedTask;
    internal Task CatalogEditsForTesting => _catalogEdits;
    internal WorkspaceCatalog CatalogForTesting => _catalog;
    /// <summary>Runs after a catalog edit is saved, before the window shows it.</summary>
    internal Action? WorkspaceListsUpdatingForTesting { get; set; }
    /// <summary>Runs when a changed catalog starts saving, after the edit can no longer be given up.</summary>
    internal Func<Task>? BeforeCatalogSaveForTesting { get; set; }
    internal Task BackgroundWritesForTesting => _backgroundWrites;
    private bool _catalogEditsSealed;
    private int _catalogEditFailures;
    private string? _catalogEditFailure;
    private Task _startupStoreActivity = Task.CompletedTask;
    private bool _closing;
    private bool _closeAllowed;
    private bool _workspaceSwitchDeferred;

    private void BeginClose(object? sender, WindowClosingEventArgs args)
    {
        if (args.Cancel || _closeAllowed)
            return;
        args.Cancel = true;
        if (_closing)
            return;
        _closing = true;
        _catalogEditsSealed = true;
        UpdateSettingsActions();
        Dock.IsEnabled = false;
        SidebarToggle.IsEnabled = false;
        Track(FinishCloseAsync(_catalogEditFailures, Volatile.Read(ref _backgroundWriteFailures)));
    }

    private async Task FinishCloseAsync(int editFailures, int writeFailures)
    {
        try
        {
            await _startupStoreActivity;
            await _catalogEdits;
            SaveLayoutNow();
            _backgroundWritesSealed = true;
            await _backgroundWrites;
        }
        catch (Exception error)
        {
            ReopenCatalogEdits($"Couldn't finish saving before closing: {error.Message}");
            return;
        }

        if (_catalogEditFailures != editFailures || Volatile.Read(ref _backgroundWriteFailures) != writeFailures)
        {
            ReopenCatalogEdits(_catalogEditFailures != editFailures
                ? _catalogEditFailure ?? "Couldn't save workspace settings."
                : "Couldn't finish saving background changes.");
            return;
        }

        if (!_discardUnsaved && UnsavedFiles.Any())
        {
            ReopenCatalogEdits(null);
            Close();
            return;
        }

        IsEnabled = false;
        Volatile.Write(ref _closed, true);
        CloseDiscovery();
        CancelLoad();
        CancelPrimaryRefresh();
        await Task.Run(() =>
        {
            _store.Dispose();
            lock (_reviewState)
                _reviewState.Dispose();
            lock (_metadataCache)
                _metadataCache.Dispose();
            _layouts.Dispose();
        });
        _closeAllowed = true;
        Close();
    }

    private void ReopenCatalogEdits(string? error)
    {
        _backgroundWritesSealed = false;
        _catalogEditsSealed = false;
        _closing = false;
        Dock.IsEnabled = true;
        SidebarToggle.IsEnabled = true;
        UpdateSettingsActions();
        _startupWorkspacePending = false;
        ResumeDeferredWorkspaceSwitch();
        if (error is not null)
            Status.Text = error;
    }

    /// <param name="origin">Where the edit started; a failure keeps only fixed wording for a target view.</param>
    private Task<T> EditCatalogAsync<T>(
        LoadOrigin origin,
        Func<WorkspaceCatalog, (WorkspaceCatalog Next, T Result)> edit,
        Action<T>? committed = null,
        Func<T, (Guid? Active, Guid? Selected)>? selection = null,
        bool keepName = false,
        StatusAuthority? reloadStatusAuthority = null,
        Func<bool>? switchMayPublish = null,
        Func<StatusAuthority?>? reloadStatusAuthorityFactory = null,
        Action<Exception>? updateFailed = null,
        CancellationToken cancellationToken = default)
    {
        if (!_settingsReady || _catalogEditsSealed)
            throw new InvalidOperationException("Workspace settings are not available for editing.");

        var previous = _catalogEdits;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _catalogEdits = finished.Task;
        Track(finished.Task);
        return ApplyAsync();

        async Task<T> ApplyAsync()
        {
            try
            {
                await previous;
                // A request given up while earlier edits saved changes nothing, and isn't a failure to save.
                cancellationToken.ThrowIfCancellationRequested();
                WorkspaceCatalog next;
                T result;
                bool changed;
                try
                {
                    (next, result) = edit(_catalog);
                    changed = !SameCatalog(next, _catalog);
                    if (changed)
                    {
                        if (BeforeCatalogSaveForTesting is { } beforeSave)
                            await beforeSave();
                        await Task.Run(() => _store.Save(next));
                    }
                }
                catch (Exception error)
                {
                    _catalogEditFailures++;
                    _catalogEditFailure = origin.Subject is null
                        ? $"Couldn't save workspace settings: {error.Message}" : "Couldn't save workspace settings.";
                    throw;
                }

                _catalogWorkspaceSwitch = null;
                _catalogItemReload = null;
                try
                {
                    if (changed)
                    {
                        WorkspaceListsUpdatingForTesting?.Invoke();
                        var chosen = selection?.Invoke(result)
                            ?? (_activeWorkspaceId, (SavedWorkspaces.SelectedItem as WorkspaceEntry)?.Id);
                        SetWorkspaceLists(next, chosen.Item1, chosen.Item2, keepName,
                            reloadStatusAuthorityFactory?.Invoke() ?? reloadStatusAuthority, switchMayPublish);
                    }

                    committed?.Invoke(result);
                }
                catch (Exception error)
                {
                    if (changed)
                    {
                        ReplaceCatalog(next);
                        // A target view has no active workspace, and choosing one would act on it behind the target.
                        if (_target is null && !_catalog.Workspaces.Any(workspace => workspace.Id == _activeWorkspaceId))
                            _activeWorkspaceId = _catalog.Workspaces.FirstOrDefault()?.Id;
                    }
                    var detail = origin.Subject is null ? $": {error.Message}" : ".";
                    SettingsStatus.Text = changed
                        ? $"Workspace settings were saved, but the window couldn't be updated{detail}"
                        : $"The window couldn't be updated{detail}";
                    if (changed)
                        updateFailed?.Invoke(error);
                }
                return result;
            }
            finally
            {
                finished.SetResult();
            }
        }
    }

    private static bool SameCatalog(WorkspaceCatalog left, WorkspaceCatalog right) =>
        ReferenceEquals(left, right) || left.Repositories.SequenceEqual(right.Repositories)
        && left.Workspaces.Length == right.Workspaces.Length
        && left.Workspaces.Zip(right.Workspaces).All(pair =>
            pair.First.Id == pair.Second.Id && pair.First.Name == pair.Second.Name
            && pair.First.HideFinishedItems == pair.Second.HideFinishedItems
            && pair.First.Items.SequenceEqual(pair.Second.Items));
}
