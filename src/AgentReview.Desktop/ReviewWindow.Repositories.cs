using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using AgentReview.Core;

namespace AgentReview.Desktop;

public sealed partial class ReviewWindow
{
    private Guid? _confirmingRemoval;
    private HashSet<Guid>? _confirmedRemovalUsage;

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
        catch (Exception error) when (error is CommandException or FormatException)
        {
            repository = new RepositoryRecord(Guid.NewGuid(), LocalPath: root);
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
        using var busy = _work.Begin();
        await ReportSettingsErrorsAsync(async () =>
        {
            if (await PickCheckoutAsync("Add a repository checkout") is { } path)
            {
                await AddRepositoryAsync(path);
            }
        });
    }

    internal async Task AddRepositoryAsync(string path)
    {
        var repository = await IdentifyCheckoutAsync(path);
        await EditCatalogAsync(catalog =>
        {
            if (catalog.FindRepositoryByPath(repository.LocalPath!) is { } existing)
                return (catalog, (existing, true));
            var (next, added) = catalog.AddRepository(repository);
            return (next, (added, false));
        }, result =>
        {
            SelectRepository(result.Item1.Id);
            SettingsStatus.Text = result.Item2 ? $"{RepositoryTitle(result.Item1)} is already in the app."
                : result.Item1.Id == repository.Id ? $"Added {RepositoryTitle(result.Item1)}."
                : $"Added {repository.LocalPath} as another checkout of {RepositoryTitle(result.Item1)}.";
            Track(SwitchWorkspaceAsync(WorkspaceRail.SelectedItem as WorkspaceEntry,
                preserveStatusAuthority: true, publishStatus: false));
        });
    }

    private async void LocateRepository(object? sender, RoutedEventArgs args)
    {
        using var busy = _work.Begin();
        if (RepositoryList.SelectedItem is not RepositoryEntry selected)
        {
            return;
        }

        await ReportSettingsErrorsAsync(async () =>
        {
            if (await PickCheckoutAsync($"Locate {selected.Title}") is { } path)
            {
                await LocateRepositoryAsync(selected.Id, path);
            }
        });
    }

    internal async Task LocateRepositoryAsync(Guid id, string path)
    {
        var found = await IdentifyCheckoutAsync(path);
        await EditCatalogAsync(catalog =>
        {
            var current = catalog.FindRepository(id) ?? throw new InvalidOperationException("The repository was removed.");
            if (catalog.FindRepositoryByPath(found.LocalPath!) is { } owner && owner.Id != id)
                throw new InvalidOperationException($"{found.LocalPath} is already the checkout for {RepositoryTitle(owner)}.");
            if (current.Slug is { } slug && !string.Equals(found.Slug, slug, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{found.LocalPath} reviews {found.Slug ?? "no GitHub remote"}, not {slug}.");

            var located = current.Slug is not null || found.Slug is null || catalog.FindRepositoryBySlug(found.Slug) is not null
                ? current with { LocalPath = found.LocalPath }
                : current with { Host = found.Host, Owner = found.Owner, Name = found.Name, LocalPath = found.LocalPath };
            located = located with
            {
                OtherCheckouts = [.. located.OtherCheckouts.Where(other => !WorkspaceStore.PathComparer.Equals(other, found.LocalPath))],
            };
            return (located == current ? catalog : catalog.ReplaceRepository(located), (current, located));
        }, result =>
        {
            if (result.current.LocalPath is { } previous)
            {
                _reviewCache.Remove(previous);
                ForgetListing(previous, null);
            }
            SelectRepository(id);
            SettingsStatus.Text = $"{RepositoryTitle(result.located)} now reviews from {result.located.LocalPath}.";
            Track(SwitchWorkspaceAsync(WorkspaceRail.SelectedItem as WorkspaceEntry,
                preserveStatusAuthority: true, publishStatus: false));
        });
    }
    private async void RemoveRepository(object? sender, RoutedEventArgs args)
    {
        using var busy = _work.Begin();
        if (RepositoryList.SelectedItem is not RepositoryEntry selected)
        {
            return;
        }

        if (selected.Workspaces.Length > 0 && _confirmingRemoval != selected.Id)
        {
            _confirmingRemoval = selected.Id;
            _confirmedRemovalUsage = _catalog.WorkspacesUsing(selected.Id).Select(workspace => workspace.Id).ToHashSet();
            RemoveRepositoryButton.Content = "Confirm remove";
            SettingsStatus.Text = $"{selected.Title} is used by {string.Join(", ", selected.Workspaces)}. Removing it also " +
                "removes its pull requests and issues from those workspaces. Click Confirm remove to continue.";
            return;
        }

        var confirmedUsage = _confirmedRemovalUsage
            ?? _catalog.WorkspacesUsing(selected.Id).Select(workspace => workspace.Id).ToHashSet();
        CancelRemovalConfirmation();
        await ReportSettingsErrorsAsync(async () =>
        {
            await EditCatalogAsync(catalog =>
            {
                var current = catalog.FindRepository(selected.Id)
                    ?? throw new InvalidOperationException("The repository was removed.");
                if (!confirmedUsage.SetEquals(catalog.WorkspacesUsing(selected.Id).Select(workspace => workspace.Id)))
                    throw new InvalidOperationException("Repository usage changed; confirm removal again.");
                return (catalog.RemoveRepository(selected.Id), current);
            }, current =>
            {
                if (current.LocalPath is { } directory)
                    _reviewCache.Remove(directory);
                ForgetListing(current.LocalPath, current.Slug);
                SettingsStatus.Text = $"Removed {selected.Title} from the app. Its checkout was not changed.";
                Track(SwitchWorkspaceAsync(WorkspaceRail.SelectedItem as WorkspaceEntry,
                    preserveStatusAuthority: true, publishStatus: false));
            });
        });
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
            _confirmedRemovalUsage = null;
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
        MenuItem Submenu(string header, IEnumerable<string> checkouts, Func<string, Task> run)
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

    internal async Task ChangeCheckoutAsync(Guid id, string checkout, bool primary)
    {
        await ReportSettingsErrorsAsync(async () =>
        {
            await EditCatalogAsync(catalog =>
            {
                var current = catalog.FindRepository(id) ?? throw new InvalidOperationException("The repository was removed.");
                var next = primary ? catalog.SetPrimaryCheckout(id, checkout) : catalog.RemoveCheckout(id, checkout);
                return (next, current);
            }, current =>
            {
                if (current.LocalPath is { } previous)
                    _reviewCache.Remove(previous);
                SelectRepository(id);
                SettingsStatus.Text = primary ? $"{RepositoryTitle(current)} now reviews from {checkout}."
                    : $"Forgot {checkout} as a checkout of {RepositoryTitle(current)}. The folder was not changed.";
                Track(SwitchWorkspaceAsync(WorkspaceRail.SelectedItem as WorkspaceEntry,
                    preserveStatusAuthority: true, publishStatus: false));
            });
        });
    }

    private void SelectRepository(Guid id) =>
        RepositoryList.SelectedItem = RepositoryList.Items.OfType<RepositoryEntry>().FirstOrDefault(entry => entry.Id == id);

    private static string RepositoryTitle(RepositoryRecord repository) => new RepositoryEntry(repository, []).Title;
}
