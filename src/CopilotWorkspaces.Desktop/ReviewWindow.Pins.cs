using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using CopilotWorkspaces.Core;

namespace CopilotWorkspaces.Desktop;

/// <summary>
/// Pinned pull requests, issues, and sessions are the shown workspace's items. They lead their sidebar section, and
/// the open lists and recent sessions below them are suggestions.
/// </summary>
public sealed partial class ReviewWindow
{
    public static FuncValueConverter<bool, string> PinActionText { get; } =
        new(pinned => pinned ? "Unpin from workspace" : "Pin to workspace");

    private readonly Dictionary<(Guid Repository, WorkspaceItemKind Kind, int Number), object> _pinnedDetails = [];
    private readonly HashSet<(Guid Repository, WorkspaceItemKind Kind, int Number)> _pinnedLoading = [];
    private IReadOnlyList<CopilotSession> _listedSessions = [];

    private WorkspaceRecord? ShownWorkspaceRecord =>
        _activeWorkspace is { } shown ? _catalog.Workspaces.FirstOrDefault(workspace => workspace.Id == shown.Id) : null;

    private int[] PinnedNumbers(WorkspaceItemKind kind) =>
        ShownWorkspaceRecord is { } workspace && _activeWorkspace?.Repository?.Id is { } repository
            ? [.. workspace.Items.Where(item => item.Kind == kind && item.RepositoryId == repository)
                .Select(item => item.Number!.Value)]
            : [];

    private string[] PinnedSessionIds() => ShownWorkspaceRecord is { } workspace
        ? [.. workspace.Items.Where(item => item.Kind == WorkspaceItemKind.Session).Select(item => item.SessionId!)]
        : [];

    private IReadOnlyList<PullRequest> ComposeRequests(ReviewWorkspace workspace) =>
        ComposePinned(workspace, workspace.PullRequests, WorkspaceItemKind.PullRequest, request => request.Number,
            request => request with { IsPinned = true },
            number => new PullRequest(number, $"Loading pull request #{number}...", "…", false) { IsPinned = true },
            number => new PullRequest(number, $"Couldn't load pull request #{number}", "…", false) { IsPinned = true },
            (review, number, token) => _reviews.LoadPullRequestAsync(review.Directory, review.Repository, number, token));

    private IReadOnlyList<Issue> ComposeIssues(ReviewWorkspace workspace) =>
        ComposePinned(workspace, workspace.Issues, WorkspaceItemKind.Issue, issue => issue.Number,
            issue => issue with { IsPinned = true },
            number => new Issue(number, $"Loading issue #{number}...", "…", []) { IsPinned = true },
            number => new Issue(number, $"Couldn't load issue #{number}", "…", []) { IsPinned = true },
            (review, number, token) => _reviews.LoadIssueAsync(review.Directory, review.Repository, number, token));

    /// <summary>Lists pinned items in workspace order, then the listed items that aren't pinned.</summary>
    private List<T> ComposePinned<T>(ReviewWorkspace workspace, IReadOnlyList<T> listed, WorkspaceItemKind kind,
        Func<T, int> number, Func<T, T> pin, Func<int, T> loading, Func<int, T> failed,
        Func<ReviewWorkspace, int, CancellationToken, Task<T>> load) where T : class
    {
        if (_activeWorkspace?.Repository?.Id is not { } repository)
        {
            return [.. listed];
        }

        var pinned = PinnedNumbers(kind);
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

    private async Task LoadPinnedAsync<T>(ReviewWorkspace workspace, Guid repository, WorkspaceItemKind kind,
        List<int> numbers, Func<int, T> failed, Func<ReviewWorkspace, int, CancellationToken, Task<T>> load)
        where T : class
    {
        var results = await Task.WhenAll(numbers.Select(number => Task.Run(async () =>
        {
            try
            {
                return (number, await load(workspace, number, CancellationToken.None));
            }
            catch (Exception error) when (error is CommandException or IOException or System.Text.Json.JsonException)
            {
                return (number, failed(number));
            }
        })));
        foreach (var (number, item) in results)
        {
            _pinnedLoading.Remove((repository, kind, number));
            _pinnedDetails[(repository, kind, number)] = item;
        }

        if (_workspace is { } current && WorkspaceStore.PathComparer.Equals(current.Directory, workspace.Directory))
        {
            if (kind == WorkspaceItemKind.PullRequest)
            {
                DisplayRequests(current);
            }
            else
            {
                DisplayIssues(current);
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
        var selected = (Sessions.SelectedItem as CopilotSession)?.Id;
        var pinned = PinnedSessionIds();
        var byId = _listedSessions.ToDictionary(session => session.Id, StringComparer.Ordinal);
        CopilotSession[] sessions =
        [
            .. pinned.Where(byId.ContainsKey).Select(id => byId[id] with { IsPinned = true }),
            .. _listedSessions.Where(session => !pinned.Contains(session.Id, StringComparer.Ordinal)),
        ];
        Sessions.ItemsSource = sessions;
        Sessions.SelectedItem = sessions.FirstOrDefault(session => session.Id == selected);
        SessionsCount.Text = sessions.Length.ToString(System.Globalization.CultureInfo.CurrentCulture);
        SessionsHint.Text = "No Copilot sessions have run in this workspace yet.";
        SessionsHint.IsVisible = sessions.Length == 0;
    }

    private async void TogglePinned(object? sender, RoutedEventArgs args)
    {
        if (sender is MenuItem { DataContext: { } item })
        {
            await TogglePinnedAsync(item);
        }
    }

    internal async Task TogglePinnedAsync(object item)
    {
        if (ShownWorkspaceRecord is not { } workspace)
        {
            return;
        }

        var repository = _activeWorkspace?.Repository?.Id;
        var (target, label) = item switch
        {
            PullRequest request when repository is { } id => (WorkspaceItem.ForPullRequest(id, request.Number),
                $"pull request #{request.Number}"),
            Issue issue when repository is { } id => (WorkspaceItem.ForIssue(id, issue.Number), $"issue #{issue.Number}"),
            CopilotSession session => (WorkspaceItem.ForSession(session.Id, repository), session.Title),
            _ => (null, ""),
        };
        if (target is null)
        {
            return;
        }

        // The change may wait for a background save, so it reads the catalog and the shown workspace once it runs.
        var pinned = false;
        if (!await RunSettingsChangeAsync(async () =>
            {
                var current = _catalog.Workspaces.FirstOrDefault(candidate => candidate.Id == workspace.Id)
                    ?? throw new InvalidOperationException($"{workspace.Name} was removed.");
                var existing = current.Items.FirstOrDefault(candidate => WorkspaceCatalog.SameTarget(candidate, target));
                pinned = existing is null;
                var catalog = pinned ? _catalog.AddItem(workspace.Id, target) : _catalog.RemoveItem(workspace.Id, existing!.Id);
                await SaveCatalogAsync(catalog, _activeWorkspace?.Id, (SavedWorkspaces.SelectedItem as WorkspaceEntry)?.Id);
            }))
        {
            Status.Text = $"Couldn't update {workspace.Name}: {SettingsStatus.Text}";
            return;
        }

        var shown = _activeWorkspace?.Id;
        _activeWorkspace = _savedWorkspaces.FirstOrDefault(entry => entry.Id == shown);
        if (shown == workspace.Id)
        {
            if (_workspace is { } review)
            {
                DisplayRequests(review);
                DisplayIssues(review);
            }

            DisplaySessions();
        }

        Status.Text = pinned ? $"Pinned {label} to {workspace.Name}." : $"Unpinned {label} from {workspace.Name}.";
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
