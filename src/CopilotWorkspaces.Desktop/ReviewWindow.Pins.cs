using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CopilotWorkspaces.Core;

namespace CopilotWorkspaces.Desktop;

/// <summary>
/// Pinned pull requests, issues, and sessions are the shown workspace's items. They lead their sidebar section, and
/// the open lists and recent sessions below them are suggestions.
/// </summary>
public sealed partial class ReviewWindow
{
    private readonly Dictionary<(Guid Repository, WorkspaceItemKind Kind, int Number), object> _pinnedDetails = [];
    private readonly HashSet<(Guid Repository, WorkspaceItemKind Kind, int Number)> _pinnedLoading = [];
    private IReadOnlyList<CopilotSession> _listedSessions = [];
    private string? _sessionFailure;

    private WorkspaceRecord? ShownWorkspaceRecord =>
        _activeWorkspace is { } shown ? _catalog.Workspaces.FirstOrDefault(workspace => workspace.Id == shown.Id) : null;

    private int[] PinnedNumbers(WorkspaceItemKind kind, Guid repository) =>
        ShownWorkspaceRecord is { } workspace
            ? [.. workspace.Items.Where(item => item.Kind == kind && item.RepositoryId == repository)
                .Select(item => item.Number!.Value)]
            : [];

    private string[] PinnedSessionIds() => ShownWorkspaceRecord is { } workspace
        ? [.. workspace.Items.Where(item => item.Kind == WorkspaceItemKind.Session).Select(item => item.SessionId!)]
        : [];

    private IReadOnlyList<PullRequest> ComposeRequests(ReviewWorkspace workspace, Guid? repository) =>
        WithSessionCounts(ComposePinned(workspace, repository, workspace.PullRequests, WorkspaceItemKind.PullRequest, request => request.Number,
            request => request with { IsPinned = true },
            number => new PullRequest(number, $"Loading pull request #{number}...", "…", false)
                { IsPinned = true, Repository = workspace.Repository },
            number => new PullRequest(number, $"Couldn't load pull request #{number}", "…", false)
                { IsPinned = true, Repository = workspace.Repository },
            (review, number, token) => _reviews.LoadPullRequestAsync(review.Directory, review.Repository, number, token)));

    private IReadOnlyList<Issue> ComposeIssues(ReviewWorkspace workspace, Guid? repository) =>
        ComposePinned(workspace, repository, workspace.Issues, WorkspaceItemKind.Issue, issue => issue.Number,
            issue => issue with { IsPinned = true },
            number => new Issue(number, $"Loading issue #{number}...", "…", [])
                { IsPinned = true, Repository = workspace.Repository },
            number => new Issue(number, $"Couldn't load issue #{number}", "…", [])
                { IsPinned = true, Repository = workspace.Repository },
            (review, number, token) => _reviews.LoadIssueAsync(review.Directory, review.Repository, number, token));

    /// <summary>Lists a repository's pinned items in workspace order, then its listed items that aren't pinned.</summary>
    private List<T> ComposePinned<T>(ReviewWorkspace workspace, Guid? repositoryId, IReadOnlyList<T> listed,
        WorkspaceItemKind kind, Func<T, int> number, Func<T, T> pin, Func<int, T> loading, Func<int, T> failed,
        Func<ReviewWorkspace, int, CancellationToken, Task<T>> load) where T : class
    {
        if (repositoryId is not { } repository)
        {
            return [.. listed];
        }

        var pinned = PinnedNumbers(kind, repository);
        var byNumber = listed.ToDictionary(number);
        var missing = new List<int>();
        var items = new List<T>(listed.Count + pinned.Length);
        foreach (var pinnedNumber in pinned)
        {
            if (byNumber.TryGetValue(pinnedNumber, out var item))
            {
                items.Add(pin(item));
            }
            else if (_pinnedDetails.TryGetValue((repository, kind, pinnedNumber), out var loaded))
            {
                items.Add(pin((T)loaded));
            }
            else
            {
                items.Add(loading(pinnedNumber));
                if (_pinnedLoading.Add((repository, kind, pinnedNumber)))
                {
                    missing.Add(pinnedNumber);
                }
            }
        }

        items.AddRange(listed.Where(item => !pinned.Contains(number(item))));
        if (missing.Count > 0)
        {
            _ = LoadPinnedAsync(workspace, repository, kind, missing, failed, load);
        }

        return items;
    }

    /// <summary>
    /// Fetches pinned items that aren't listed. Their cached details show while they're fetched, and stay when the
    /// fetch fails.
    /// </summary>
    private async Task LoadPinnedAsync<T>(ReviewWorkspace workspace, Guid repository, WorkspaceItemKind kind,
        List<int> numbers, Func<int, T> failed, Func<ReviewWorkspace, int, CancellationToken, Task<T>> load)
        where T : class
    {
        var fetches = numbers.Select(number => Task.Run(async () =>
        {
            try
            {
                return (number, Item: await load(workspace, number, CancellationToken.None), Fetched: true);
            }
            catch (Exception error) when (error is CommandException or IOException or System.Text.Json.JsonException)
            {
                return (number, Item: failed(number), Fetched: false);
            }
        })).ToArray();

        var cached = await ReadPinnedCacheAsync(workspace.Repository, kind, numbers);
        foreach (var (number, item) in cached)
        {
            _pinnedDetails.TryAdd((repository, kind, number), item);
        }

        if (cached.Count > 0)
        {
            ShowPinned(repository, kind);
        }

        var results = await Task.WhenAll(fetches);
        foreach (var (number, item, fetched) in results)
        {
            _pinnedLoading.Remove((repository, kind, number));
            if (fetched || !cached.ContainsKey(number))
            {
                _pinnedDetails[(repository, kind, number)] = item;
            }
        }

        var saved = results.Where(result => result.Fetched).Select(result => result.Item).ToArray();
        if (saved.Length > 0)
        {
            var name = workspace.Repository;
            QueueBackgroundWrite(() => _metadataCache.SaveDetails(name, saved.OfType<PullRequest>(), saved.OfType<Issue>()),
                "Couldn't update the metadata cache");
        }

        ShowPinned(repository, kind);
    }

    private void ShowPinned(Guid repository, WorkspaceItemKind kind)
    {
        if (_activeWorkspace?.Repository?.Id == repository || _otherReviews.ContainsKey(repository))
        {
            if (kind == WorkspaceItemKind.PullRequest)
            {
                DisplayRequests(_workspace);
            }
            else
            {
                DisplayIssues(_workspace);
            }
        }
    }

    /// <summary>Forgets loaded pinned items of a kind so a refresh fetches their current state.</summary>
    private void ForgetPinnedDetails(WorkspaceItemKind kind)
    {
        foreach (var key in _pinnedDetails.Keys.Where(key => key.Kind == kind).ToArray())
        {
            _pinnedDetails.Remove(key);
        }
    }

    private void DisplaySessions()
    {
        if (_sessionLoad is not null && _listedSessions.Count == 0)
        {
            // The load shows the sessions once they're read.
            return;
        }

        var selected = (Sessions.SelectedItem as CopilotSession)?.Id;
        var focused = Sessions.IsKeyboardFocusWithin;
        var pinned = PinnedSessionIds();
        var byId = _listedSessions.ToDictionary(session => session.Id, StringComparer.Ordinal);
        CopilotSession[] sessions =
        [
            .. pinned.Where(byId.ContainsKey).Select(id => byId[id] with { IsPinned = true }),
            .. _listedSessions.Where(session => !pinned.Contains(session.Id, StringComparer.Ordinal)),
        ];
        sessions = [.. sessions.Select(session => session with { PullRequest = LinkedPullRequest(session)?.Number })];
        Sessions.ItemsSource = sessions;
        Sessions.SelectedItem = sessions.FirstOrDefault(session => session.Id == selected);
        if (focused)
        {
            RestoreFocus(Sessions);
        }
        SessionsCount.Text = sessions.Length.ToString(System.Globalization.CultureInfo.CurrentCulture);
        SessionsHint.Text = _sessionFailure ?? "No Copilot sessions have run in this workspace yet.";
        SessionsHint.IsVisible = sessions.Length == 0;
    }

    /// <summary>A sidebar or settings entry as a workspace item, with the repository it belongs to.</summary>
    internal sealed record ItemTarget(WorkspaceItem Item, Guid? Repository, string Label, string WorkspaceName);

    internal ItemTarget? DescribeItem(object item)
    {
        return item switch
        {
            PullRequest request when RepositoryIdFor(request.Repository) is { } id => new(
                WorkspaceItem.ForPullRequest(id, request.Number), id, $"pull request #{request.Number}", request.Title),
            Issue issue when RepositoryIdFor(issue.Repository) is { } id => new(WorkspaceItem.ForIssue(id, issue.Number), id,
                $"issue #{issue.Number}", issue.Title),
            CopilotSession session when SessionRepository(session) is var repository => new(
                WorkspaceItem.ForSession(session.Id, repository), repository, session.Title, session.Title),
            RepositoryEntry entry => new(WorkspaceItem.ForRepository(entry.Id), entry.Id, entry.Title, entry.Title),
            _ => null,
        };
    }

    private static bool Contains(WorkspaceRecord workspace, WorkspaceItem item) =>
        workspace.Items.Any(candidate => WorkspaceCatalog.SameTarget(candidate, item));

    /// <summary>
    /// Builds an item's menu as it opens, since workspace membership changes while the menu is closed. The menu has
    /// no data context of its own before its first open, so the item comes from the control that was clicked.
    /// </summary>
    private void PrepareItemMenu(object? sender, ContextRequestedEventArgs args)
    {
        if ((args.Source as Avalonia.Visual)?.FindAncestorOfType<Control>(includeSelf: true) is not { } source)
        {
            return;
        }

        var owner = source.GetSelfAndVisualAncestors().OfType<Control>().FirstOrDefault(control => control.ContextMenu is not null);
        if (owner is not { ContextMenu: { } menu, DataContext: { } item } || DescribeItem(item) is not { } target)
        {
            return;
        }

        menu.Items.Clear();
        foreach (var entry in BuildItemMenu(target, pinnable: item is not RepositoryEntry, item))
        {
            menu.Items.Add(entry);
        }
    }
    internal List<Control> BuildItemMenu(ItemTarget target, bool pinnable, object? item = null)
    {
        var menu = new List<Control>([.. LinkMenuEntries(item), .. CheckoutMenuEntries(item)]);
        if (menu.Count > 0)
        {
            menu.Add(new Separator());
        }

        var shown = ShownWorkspaceRecord;
        if (pinnable && shown is not null)
        {
            menu.Add(Action(Contains(shown, target.Item) ? "Unpin from workspace" : "Pin to workspace",
                () => TogglePinnedAsync(target)));
        }

        var others = _catalog.Workspaces.Where(workspace => !pinnable || workspace.Id != shown?.Id).ToArray();
        var add = new MenuItem { Header = "Add to workspace" };
        foreach (var choice in (List<Control>)
        [
            .. others.Select(workspace =>
            {
                var contained = Contains(workspace, target.Item);
                var choice = Action(workspace.Name, () => SetWorkspaceItemAsync(workspace.Id, target, !contained));
                choice.ToggleType = MenuItemToggleType.CheckBox;
                choice.IsChecked = contained;
                return (Control)choice;
            }),
            .. others.Length > 0 ? (Control[])[new Separator()] : [],
            Action("New workspace from this item…", () => CreateWorkspaceAsync(target)),
        ])
        {
            add.Items.Add(choice);
        }

        menu.Add(add);

        var alsoIn = _catalog.Workspaces.Where(workspace => workspace.Id != shown?.Id && Contains(workspace, target.Item))
            .Select(workspace => workspace.Name).ToArray();
        if (alsoIn.Length > 0)
        {
            menu.Add(new Separator());
            menu.Add(new MenuItem { Header = $"Also in {string.Join(", ", alsoIn)}", IsEnabled = false });
        }

        return menu;

        static MenuItem Action(string header, Func<Task> run)
        {
            var item = new MenuItem { Header = header };
            item.Click += async (_, _) => await run();
            return item;
        }
    }

    internal Task TogglePinnedAsync(object item) =>
        DescribeItem(item) is { } target ? TogglePinnedAsync(target) : Task.CompletedTask;

    private Task TogglePinnedAsync(ItemTarget target) => ShownWorkspaceRecord is { } shown
        ? SetWorkspaceItemAsync(shown.Id, target, !Contains(shown, target.Item), pin: true)
        : Task.CompletedTask;

    /// <summary>
    /// Adds an item to a workspace or removes it. Adding a pull request, issue, or session also adds its repository
    /// when the workspace doesn't have it, so the item has a section to appear in.
    /// </summary>
    internal async Task SetWorkspaceItemAsync(Guid workspaceId, ItemTarget target, bool include, bool pin = false)
    {
        var name = _catalog.Workspaces.FirstOrDefault(workspace => workspace.Id == workspaceId)?.Name ?? "the workspace";
        var changed = false;
        WorkspaceEntry? previouslyShown = null;

        // The change may wait for a background save, so it reads the catalog and the shown workspace once it runs.
        if (!await RunSettingsChangeAsync(async () =>
            {
                var current = _catalog.Workspaces.FirstOrDefault(workspace => workspace.Id == workspaceId)
                    ?? throw new InvalidOperationException($"{name} was removed.");
                var existing = current.Items.FirstOrDefault(item => WorkspaceCatalog.SameTarget(item, target.Item));
                var catalog = _catalog;
                if (include && existing is null)
                {
                    if (target.Item.Kind != WorkspaceItemKind.Repository && target.Repository is { } repository
                        && !current.Items.Any(item => item.Kind == WorkspaceItemKind.Repository && item.RepositoryId == repository))
                    {
                        catalog = catalog.AddItem(workspaceId, WorkspaceItem.ForRepository(repository));
                    }

                    catalog = catalog.AddItem(workspaceId, target.Item with { Id = Guid.NewGuid() });
                }
                else if (!include && existing is not null)
                {
                    catalog = catalog.RemoveItem(workspaceId, existing.Id);
                }
                else
                {
                    return;
                }

                changed = true;
                previouslyShown = _activeWorkspace;
                await SaveCatalogAsync(catalog, _activeWorkspace?.Id, (SavedWorkspaces.SelectedItem as WorkspaceEntry)?.Id);
            }))
        {
            Status.Text = $"Couldn't update {name}: {SettingsStatus.Text}";
            return;
        }

        if (!changed)
        {
            return;
        }

        var updated = _savedWorkspaces.FirstOrDefault(entry => entry.Id == previouslyShown?.Id);
        if (updated is not null && updated.Id == workspaceId
            && (previouslyShown!.Repository?.Id != updated.Repository?.Id
                || !WorkspaceStore.PathComparer.Equals(previouslyShown.Directory, updated.Directory)))
        {
            // The previous entry stays active until the switch, so the switch sees the repository change and reloads.
            _activeWorkspace = previouslyShown;
            await SwitchWorkspaceAsync(updated);
        }
        else
        {
            _activeWorkspace = updated;
            if (updated?.Id == workspaceId)
            {
                RefreshShownItems();
            }
        }

        Status.Text = SettingsStatus.Text = (include, pin) switch
        {
            (true, true) => $"Pinned {target.Label} to {name}.",
            (false, true) => $"Unpinned {target.Label} from {name}.",
            (true, false) => $"Added {target.Label} to {name}.",
            (false, false) => $"Removed {target.Label} from {name}.",
        };
    }

    private void RefreshShownItems()
    {
        if (_activeWorkspace?.Repository is null)
        {
            return;
        }

        LoadOtherRepositories();
        DisplayRequests(_workspace);
        DisplayIssues(_workspace);
        DisplaySessions();
        if (_activeWorkspace is not null && !SessionRoots().SequenceEqual(_sessionRoots, WorkspaceStore.PathComparer))
        {
            _ = LoadSessionsAsync(SessionRoots());
        }
    }

    /// <summary>Creates a workspace, empty or holding one item and its repository, and shows it.</summary>
    internal async Task CreateWorkspaceAsync(ItemTarget? target)
    {
        Guid? created = null;
        if (!await RunSettingsChangeAsync(async () =>
            {
                var name = UniqueWorkspaceName(target?.WorkspaceName is { Length: > 0 } title
                    ? title.Length > 40 ? title[..40].TrimEnd() + "…" : title
                    : "New workspace");
                WorkspaceItem[] items = target is null ? []
                    : target.Item.Kind == WorkspaceItemKind.Repository || target.Repository is not { } repository
                        ? [target.Item with { Id = Guid.NewGuid() }]
                        : [WorkspaceItem.ForRepository(repository), target.Item with { Id = Guid.NewGuid() }];
                var workspace = new WorkspaceRecord(Guid.NewGuid(), name, items);
                await SaveCatalogAsync(_catalog.AddWorkspace(workspace), workspace.Id, workspace.Id);
                created = workspace.Id;
                SettingsStatus.Text = Status.Text = $"Created {name}.";
            }))
        {
            Status.Text = $"Couldn't create a workspace: {SettingsStatus.Text}";
            return;
        }

        if (created is not null)
        {
            await SwitchWorkspaceAsync(WorkspaceRail.SelectedItem as WorkspaceEntry);
        }
    }

    private string UniqueWorkspaceName(string name)
    {
        var names = _catalog.Workspaces.Select(workspace => workspace.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        var unique = name;
        for (var i = 2; names.Contains(unique); i++)
        {
            unique = $"{name} {i}";
        }

        return unique;
    }

    private async void NewWorkspace(object? sender, RoutedEventArgs args)
    {
        await CreateWorkspaceAsync(null);
        WorkspaceName.Focus();
        WorkspaceName.SelectAll();
    }
    private bool TogglePinnedFromKey(ListBox list)
    {
        if (list != Requests && list != Issues && list != Sessions || list.SelectedItem is not { } item)
        {
            return false;
        }

        _ = TogglePinnedAsync(item);
        return true;
    }
}
