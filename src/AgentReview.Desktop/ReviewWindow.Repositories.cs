using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using AgentReview.Core;

namespace AgentReview.Desktop;

public sealed partial class ReviewWindow
{
    private string? _confirmingRemoval;

    private void SetRepositoryList(WorkspaceCatalog catalog)
    {
        var selected = (RepositoryList.SelectedItem as RepositoryEntry)?.Id;
        var repositories = RepositoryEntry.From(catalog);
        RepositoryList.ItemsSource = repositories;
        RepositoryList.SelectedItem = repositories.FirstOrDefault(repository => repository.Id == selected);
        RepositoryListHint.IsVisible = repositories.Length == 0;
    }

    /// <summary>Finds the checkout containing a folder and identifies its remote, if it has a GitHub one.</summary>
    private Task<RepositoryRecord> IdentifyCheckoutAsync(string path) => Task.Run(async () =>
    {
        var root = await _reviews.FindCheckoutAsync(path, CancellationToken.None);
        RepositoryRecord repository;
        try
        {
            repository = await _reviews.IdentifyRepositoryAsync(root, CancellationToken.None);
        }
        catch (NoReviewRemoteException)
        {
            repository = RepositoryRecord.Local(root);
        }

        return repository with { LocalPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository.LocalPath!)) };
    });

    private async Task<string?> PickCheckoutAsync(string title)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new() { Title = title });
        return folders.Count == 0 ? null : folders[0].TryGetLocalPath()
            ?? throw new CommandException("Select a checkout on the local filesystem.");
    }

    private async void AddRepository(object? sender, RoutedEventArgs args)
    {
        if (await RunSettingsChangeAsync(async () =>
        {
            if (await PickCheckoutAsync("Add a repository checkout") is { } path)
            {
                await AddRepositoryAsync(path);
            }
        }))
        {
            // Filling in a remote-only repository's checkout can change what the shown workspace reviews.
            await SwitchWorkspaceAsync(WorkspaceRail.SelectedItem as WorkspaceEntry);
        }
    }

    internal async Task AddRepositoryAsync(string path)
    {
        var repository = await IdentifyCheckoutAsync(path);
        var local = _catalog.FindRepositoryByPath(repository.LocalPath!) is { Host: null } byPath && repository.Host is not null
            ? byPath : null;
        var (catalog, added) = _catalog.AddRepository(repository);
        if (_catalog.FindRepositoryByPath(repository.LocalPath!) is { } existing && added == existing)
        {
            SelectRepository(existing.Id);
            SettingsStatus.Text = $"{RepositoryTitle(existing)} is already in the app.";
            return;
        }

        await SaveCatalogAsync(catalog, _activeWorkspace?.Id, (SavedWorkspaces.SelectedItem as WorkspaceEntry)?.Id);
        if (local is not null)
            ForgetLocalRepository(local.Id);
        SelectRepository(added.Id);
        SettingsStatus.Text = local is not null ? $"{repository.LocalPath} now reviews {RepositoryTitle(added)}."
            : added.Id == repository.Id ? $"Added {RepositoryTitle(added)}."
            : $"Added {repository.LocalPath} as another checkout of {RepositoryTitle(added)}.";
    }

    private void ForgetLocalRepository(string id)
    {
        ForgetReviewSnapshots(id);
        ForgetListing(id);
    }

    private async void LocateRepository(object? sender, RoutedEventArgs args)
    {
        if (RepositoryList.SelectedItem is not RepositoryEntry selected)
        {
            return;
        }

        if (await RunSettingsChangeAsync(async () =>
        {
            if (await PickCheckoutAsync($"Locate {selected.Title}") is { } path)
            {
                await LocateRepositoryAsync(selected.Id, path);
            }
        }))
        {
            await SwitchWorkspaceAsync(WorkspaceRail.SelectedItem as WorkspaceEntry);
        }
    }

    internal async Task LocateRepositoryAsync(string id, string path)
    {
        var current = _catalog.FindRepository(id) ?? throw new InvalidOperationException("The repository was removed.");
        var found = await IdentifyCheckoutAsync(path);
        if (_catalog.FindRepositoryByPath(found.LocalPath!) is { } owner && owner.Id != id)
        {
            throw new InvalidOperationException($"{found.LocalPath} is already the checkout for {RepositoryTitle(owner)}.");
        }

        if (current.Slug is { } slug && found.Id != id)
        {
            throw new InvalidOperationException($"{found.LocalPath} reviews {found.Slug ?? "no GitHub remote"}, not {slug}. "
                + $"Correct its remote to {slug} or choose another checkout.");
        }

        if (current.Host is null && found.Host is not null)
        {
            var (identified, repository) = _catalog.IdentifyLocalRepository(current with
            {
                LocalPath = found.LocalPath,
                OtherCheckouts = [.. current.OtherCheckouts.Where(other => !WorkspaceStore.PathComparer.Equals(other, found.LocalPath))],
            }, found);
            await SaveCatalogAsync(identified, _activeWorkspace?.Id, (SavedWorkspaces.SelectedItem as WorkspaceEntry)?.Id);
            ForgetLocalRepository(id);
            SelectRepository(repository.Id);
            SettingsStatus.Text = $"{found.LocalPath} now reviews {RepositoryTitle(repository)}.";
            return;
        }

        // The record keeps its name; listing it afterwards takes any newer one in order.
        var located = current with { LocalPath = found.LocalPath };
        located = located with
        {
            OtherCheckouts = [.. located.OtherCheckouts.Where(other => !WorkspaceStore.PathComparer.Equals(other, found.LocalPath))],
        };
        await SaveCatalogAsync(_catalog.ReplaceRepository(located), _activeWorkspace?.Id,
            (SavedWorkspaces.SelectedItem as WorkspaceEntry)?.Id);
        if (current.LocalPath is not null)
        {
            ForgetReviewSnapshots(id);
            ForgetListing(id);
        }

        SelectRepository(id);
        SettingsStatus.Text = $"{RepositoryTitle(located)} now reviews from {located.LocalPath}.";
    }
    private async void RemoveRepository(object? sender, RoutedEventArgs args)
    {
        if (RepositoryList.SelectedItem is not RepositoryEntry selected)
        {
            return;
        }

        if (selected.Workspaces.Length > 0 && _confirmingRemoval != selected.Id)
        {
            _confirmingRemoval = selected.Id;
            RemoveRepositoryButton.Content = "Confirm remove";
            SettingsStatus.Text = $"{selected.Title} is used by {string.Join(", ", selected.Workspaces)}. Removing it also " +
                "removes its pull requests and issues from those workspaces. Click Confirm remove to continue.";
            return;
        }

        if (await RunSettingsChangeAsync(async () =>
        {
            var catalog = _catalog.RemoveRepository(selected.Id);
            await SaveCatalogAsync(catalog, _activeWorkspace?.Id, (SavedWorkspaces.SelectedItem as WorkspaceEntry)?.Id);
            ForgetReviewSnapshots(selected.Id);

            ForgetListing(selected.Id);

            SettingsStatus.Text = $"Removed {selected.Title} from the app. Its checkout was not changed.";
        }))
        {
            await SwitchWorkspaceAsync(WorkspaceRail.SelectedItem as WorkspaceEntry);
        }
    }

    private void RepositorySelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        RepositoryDetails.Text = (RepositoryList.SelectedItem as RepositoryEntry)?.Repository is { } repository
            ? string.Join(Environment.NewLine, repository.Checkouts.Select((checkout, index) =>
                index == 0 && repository.OtherCheckouts.Length > 0 ? $"{checkout} (reviews)" : checkout))
            : null;
        UpdateSettingsActions();
    }

    private void CancelRemovalConfirmation()
    {
        if (_confirmingRemoval is not null)
        {
            _confirmingRemoval = null;
            RemoveRepositoryButton.Content = "Remove";
            SettingsStatus.Text = "";
        }
    }

    /// <summary>Menu entries that choose which of a repository's checkouts reviews run in, or forget one.</summary>
    private IEnumerable<Control> CheckoutMenuEntries(object? item)
    {
        if (item is not RepositoryEntry { Repository: { OtherCheckouts.Length: > 0 } repository })
        {
            yield break;
        }

        yield return Submenu("Review from", repository.OtherCheckouts, checkout => ChangeCheckoutAsync(repository.Id, checkout, primary: true));
        yield return Submenu("Forget checkout", repository.Checkouts, checkout => ChangeCheckoutAsync(repository.Id, checkout, primary: false));

        // Checkouts are usually sibling folders, so the folder name tells them apart and the tooltip has the full path.
        static MenuItem Submenu(string header, IEnumerable<string> checkouts, Func<string, Task> run)
        {
            var menu = new MenuItem { Header = header };
            foreach (var checkout in checkouts)
            {
                var choice = MenuAction(Path.GetFileName(checkout) is { Length: > 0 } folder ? folder : checkout, () => run(checkout));
                ToolTip.SetTip(choice, checkout);
                menu.Items.Add(choice);
            }

            return menu;
        }
    }

    internal async Task ChangeCheckoutAsync(string id, string checkout, bool primary)
    {
        if (await RunSettingsChangeAsync(async () =>
        {
            var current = _catalog.FindRepository(id) ?? throw new InvalidOperationException("The repository was removed.");
            var catalog = primary ? _catalog.SetPrimaryCheckout(id, checkout) : _catalog.RemoveCheckout(id, checkout);
            await SaveCatalogAsync(catalog, _activeWorkspace?.Id, (SavedWorkspaces.SelectedItem as WorkspaceEntry)?.Id);
            ForgetReviewSnapshots(id);

            SelectRepository(id);
            SettingsStatus.Text = primary ? $"{RepositoryTitle(current)} now reviews from {checkout}."
                : $"Forgot {checkout} as a checkout of {RepositoryTitle(current)}. The folder was not changed.";
        }))
        {
            await SwitchWorkspaceAsync(WorkspaceRail.SelectedItem as WorkspaceEntry);
        }
    }

    private void SelectRepository(string id) =>
        RepositoryList.SelectedItem = RepositoryList.Items.OfType<RepositoryEntry>().FirstOrDefault(entry => entry.Id == id);

    private static string RepositoryTitle(RepositoryRecord repository) => new RepositoryEntry(repository, []).Title;
}
