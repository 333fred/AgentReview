using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using AgentReview.Core;

namespace AgentReview.Desktop;

public sealed partial class ReviewWindow
{
    internal Window? WorkspaceItemPicker { get; private set; }
    internal Func<Window, string, Task<string?>> PickWorkspaceItemFolder { get; init; } = PickFolderAsync;

    private async void CreateFromRail(object? sender, RoutedEventArgs args)
    {
        var previous = _activeWorkspace?.Id;
        await CreateWorkspaceAsync(null);
        if (_activeWorkspace is { } workspace && workspace.Id != previous)
        {
            ShowSettings(false);
            await ShowItemPickerAsync(workspace.Id);
        }
    }

    private async void AddWorkspaceItems(object? sender, RoutedEventArgs args)
    {
        if (_activeWorkspace is { } workspace)
            await ShowItemPickerAsync(workspace.Id);
    }

    private async Task<(WorkspaceCatalog Catalog, string? Warning)> AddItemWithLinksAsync(
        WorkspaceCatalog catalog, Guid workspaceId, ItemTarget target, CancellationToken cancellationToken = default)
    {
        if (target.NewRepository is { } added)
        {
            // Another change may have added the repository since the target was made, so the item follows the record
            // the catalog keeps.
            (catalog, var kept) = catalog.AddRepository(added);
            target = target with { Item = target.Item with { RepositoryId = kept.Id }, Repository = kept.Id };
        }

        if (target.Item.Kind != WorkspaceItemKind.Repository && target.Repository is { } repositoryId)
            catalog = catalog.AddItem(workspaceId, WorkspaceItem.ForRepository(repositoryId));
        var item = target.Item with { Id = Guid.NewGuid() };
        if (item is { Kind: WorkspaceItemKind.PullRequest, Checkout: null, RepositoryId: { } prRepository, Number: { } prNumber }
            && catalog.FindRepository(prRepository) is { } knownRepository)
        {
            var key = ConfirmedKey(knownRepository);
            await _backgroundWrites;
            var remembered = await Task.Run(() => RememberedCheckout(key, prNumber));
            if (remembered is not null && Path.IsPathFullyQualified(remembered) && knownRepository.HasCheckout(remembered))
                item = item with { Checkout = RepositoryRecord.NormalizePath(remembered) };
        }

        catalog = catalog.AddItem(workspaceId, item);

        if (target.Item is not { Kind: WorkspaceItemKind.PullRequest, RepositoryId: { } id, Number: { } number }
            || (catalog.FindRepository(id)?.Slug ?? _workspace?.Repository) is not { } repository)
            return (catalog, null);

        // The pull request is looked up by its repository's name, which may be another repository's by now unless it
        // was checked; callers check it before the change starts. A repository added just now was looked up by id.
        if (target.NewRepository is null && catalog.FindRepository(id) is { GitHubKey: not null } pullRequestRepository
            && !_checkedRepositories.Contains(pullRequestRepository.Id))
            return (catalog, $" Couldn't add linked issues: GitHub didn't confirm which repository {repository} is.");

        try
        {
            var linked = _shownReview is { } review && review.Request.Number == number && review.Request.RecordId == id
                && review.Details.LinkedIssues is { } known
                ? known
                : await Task.Run(() => _reviews.LoadLinkedIssuesAsync(
                    catalog.FindRepository(id) is { } source ? item.ResolveCheckout(source) ?? Path.GetTempPath() : Path.GetTempPath(),
                    repository, number, cancellationToken), cancellationToken);
            // A link names its repository as GitHub does now, which may be the old name of a cataloged repository that
            // hasn't been checked yet, so records are matched by GitHub's id for the name rather than by the name.
            var identities = new Dictionary<string, GitHubRepositoryIdentity?>(StringComparer.OrdinalIgnoreCase);
            string? unconfirmed = null;
            foreach (var reference in linked)
            {
                if (!TryIssueReference(reference.Url, repository, out var slug, out var issue))
                    continue;

                if (!identities.TryGetValue(slug, out var identity))
                    identities[slug] = identity = await LinkedRepositoryAsync(slug, cancellationToken);
                var source = catalog.FindRepository(id);
                RepositoryRecord? record;
                if (identity is not null)
                {
                    record = catalog.FindRepository(identity.Key);
                }
                else if (source is not null && string.Equals(source.Slug, slug, StringComparison.OrdinalIgnoreCase)
                    && _checkedRepositories.Contains(source.Id))
                {
                    record = source;
                }
                else if (catalog.Repositories.Any(existing => existing.GitHubKey is not null
                    && string.Equals(existing.Slug, slug, StringComparison.OrdinalIgnoreCase)))
                {
                    unconfirmed ??= slug;
                    continue;
                }
                else
                {
                    record = null;
                }

                if (record is null)
                {
                    var parts = (identity?.Repository ?? slug).Split('/');
                    (catalog, record) = catalog.AddRepository(
                        new RepositoryRecord(Guid.NewGuid(), parts[0], parts[1], parts[2]) { GitHubId = identity?.Id });
                }

                catalog = catalog.AddItem(workspaceId, WorkspaceItem.ForRepository(record.Id))
                    .AddItem(workspaceId, WorkspaceItem.ForIssue(record.Id, issue));
            }
            return (catalog, unconfirmed is null ? null
                : $" Couldn't add issues linked from {unconfirmed}: GitHub didn't confirm which repository it is.");
        }
        catch (Exception error) when (error is CommandException or IOException or JsonException or UnauthorizedAccessException)
        {
            if (error is GitHubAuthException auth)
                ShowAuthExpired(auth.Host);
            return (catalog, $" Couldn't add linked issues: {OneLine(error.Message)}");
        }
    }

    /// <summary>
    /// Checks the name of the repository a pull request's linked issues are looked up in, which can't be done once the
    /// settings change that adds them has started, since a rename it finds is saved as a settings change too.
    /// </summary>
    private Task CheckLinkSourceAsync(ItemTarget? target) =>
        target?.Item is { Kind: WorkspaceItemKind.PullRequest, RepositoryId: { } id } ? CheckRepositoryNamesAsync(RecordOf(id))
            : Task.CompletedTask;

    /// <summary>GitHub's identity for a linked issue's repository, or null when GitHub can't say.</summary>
    private async Task<GitHubRepositoryIdentity?> LinkedRepositoryAsync(string repository, CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(() => _reviews.FindRepositoryAsync(repository, cancellationToken), cancellationToken);
        }
        catch (Exception error) when (error is CommandException and not GitHubAuthException or JsonException)
        {
            return null;
        }
    }

    private sealed record PickerRow(string Detail, ItemTarget Target, object Item, ReviewWorkspace? Source = null);

    private async Task<string?> PickWorkspaceItemWorktreePathAsync(Window owner, ItemTarget target)
    {
        var prefix = target.Item.Kind == WorkspaceItemKind.PullRequest ? "pr" : "issue";
        var name = $"{prefix}-{target.Item.Number}";
        var parent = await PickWorkspaceItemFolder(owner, $"Choose the parent folder for {name}");
        return parent is null ? null : Path.Combine(parent, name);
    }

    private async Task<string> CreateWorkspaceItemWorktreeAsync(Guid workspaceId, ItemTarget target, ReviewWorkspace source,
        string path, CancellationToken token, WorkspaceItem? unassignedItem = null)
    {
        if (target.Item is not { Number: { } number, RepositoryId: { } id,
            Kind: WorkspaceItemKind.PullRequest or WorkspaceItemKind.Issue })
            throw new ArgumentException("Only a pull request or issue can start a worktree.", nameof(target));
        WorkspaceRecord CurrentWorkspace() => _catalog.Workspaces.FirstOrDefault(entry => entry.Id == workspaceId)
            ?? throw new InvalidOperationException("The workspace was removed.");

        WorkspaceItem? CurrentItem(WorkspaceRecord workspace)
        {
            var item = workspace.Items.FirstOrDefault(entry => WorkspaceCatalog.SameTarget(entry, target.Item));
            // Assignment replaces the catalog item even if it is later cleared back to the same value.
            if (unassignedItem is not null && !ReferenceEquals(item, unassignedItem))
                throw new InvalidOperationException("The item was removed or its checkout changed.");
            return item;
        }

        if (unassignedItem is not null)
            CurrentItem(CurrentWorkspace());
        await CheckLinkSourceAsync(target);
        var isPr = target.Item.Kind == WorkspaceItemKind.PullRequest;
        await Task.Run(() => _reviews.CreateWorktreeAsync(source, path, number, isPr, token), token);
        string? linkWarning = null;
        string? failure = null;
        if (!await RunSettingsChangeAsync(async () =>
        {
            var existing = CurrentItem(CurrentWorkspace());
            var repository = _catalog.FindRepository(id)
                ?? throw new InvalidOperationException("The repository was removed.");
            var fullPath = RepositoryRecord.NormalizePath(path);
            var catalog = repository.HasCheckout(fullPath) ? _catalog : _catalog.ReplaceRepository(repository with
            {
                OtherCheckouts = [.. repository.OtherCheckouts, fullPath],
            });
            if (existing is not null)
                catalog = catalog.SetItemCheckout(workspaceId, existing.Id, fullPath);
            else
                (catalog, linkWarning) = await AddItemWithLinksAsync(catalog, workspaceId,
                    target with { Item = target.Item with { Checkout = fullPath } });

            await Task.Run(() => _store.Save(catalog));
            SetWorkspaceLists(catalog, _activeWorkspace?.Id, (SavedWorkspaces.SelectedItem as WorkspaceEntry)?.Id);
        }, wait: unassignedItem is not null, cancellationToken: token,
            reportError: unassignedItem is null ? null : error => failure = error.Message))
            throw new InvalidOperationException($"Worktree created at {path}, but it wasn't added: {failure ?? SettingsStatus.Text}");

        if (isPr && ConfirmedKey(_catalog.FindRepository(id)) is { } key)
            QueueReviewStateWrite(store => store.SetCheckout(key, number, path));
        if (_activeWorkspace?.Id == workspaceId)
            await SwitchWorkspaceAsync(WorkspaceRail.SelectedItem as WorkspaceEntry);
        return $"Worktree created at {path}." + linkWarning;
    }

    private async Task ShowItemPickerAsync(Guid workspaceId)
    {
        if (WorkspaceItemPicker is not null)
            return;

        var dialog = new WorkspaceItemPickerWindow();
        RepositoryEntry[] repositories = [];
        var repository = dialog.PickerRepository;
        WorkspaceRecord Current() => _catalog.Workspaces.First(workspace => workspace.Id == workspaceId);
        dialog.PickerWorkspaceName.Text = Current().Name;
        WorkspaceItemKind[] categories = [WorkspaceItemKind.Repository, WorkspaceItemKind.Issue, WorkspaceItemKind.PullRequest, WorkspaceItemKind.Session];
        var existingKinds = Current().Items.Select(item => item.Kind).ToHashSet();
        var initialCategory = Array.FindIndex(categories, category => !existingKinds.Contains(category));
        var kind = dialog.PickerKind;
        kind.ItemsSource = new[] { "Repositories", "Issues", "Pull requests", "Chats" };
        kind.SelectedIndex = initialCategory >= 0 ? initialCategory : categories.Length - 1;
        WorkspaceItemKind Category() => categories[kind.SelectedIndex < 0 ? 0 : kind.SelectedIndex];
        var search = dialog.PickerSearch;
        var rows = dialog.PickerItems;
        rows.ItemTemplate = new FuncDataTemplate<PickerRow>((row, _) =>
        {
            if (row is null)
                return null;
            var content = new StackPanel
            {
                Spacing = 2,
                Children = { new TextBlock { Text = row.Target.WorkspaceName, TextTrimming = TextTrimming.CharacterEllipsis } },
            };
            if (row.Detail.Length > 0)
                content.Children.Add(new TextBlock { Text = row.Detail, Classes = { "pickerDetail" } });
            var line = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 8, Children = { GitHubIconState.Icon(row.Item) } };
            Grid.SetColumn(content, 1);
            line.Children.Add(content);
            ToolTip.SetTip(line, row.Target.WorkspaceName + (row.Detail.Length > 0 ? $"\n{row.Detail}" : ""));
            Avalonia.Automation.AutomationProperties.SetName(line,
                row.Item is PullRequest { PushNotice: { } notice } ? $"{row.Target.WorkspaceName} · {notice}" : row.Target.WorkspaceName);
            return line;
        });
        var hint = dialog.PickerHint;
        var add = dialog.PickerAdd;
        var worktree = dialog.PickerWorktree;
        var chat = dialog.PickerChat;
        var done = dialog.PickerDone;
        var checkout = dialog.PickerCheckout;
        var reference = dialog.PickerReference;
        var addReference = dialog.PickerReferenceAdd;
        using var lifetime = new CancellationTokenSource();
        dialog.Closed += (_, _) => lifetime.Cancel();
        CancellationTokenSource? discovery = null;
        var hintVersion = 0;
        PickerRow[] candidates = [];
        var working = false;
        CancellationTokenSource? referenceAdd = null;
        string? chatDirectory = null;
        RepositoryRecord? SelectedRepository() => repository.SelectedIndex is var index && index >= 0 && index < repositories.Length
            ? repositories[index].Repository : null;

        void SetRepositories(Guid? selected)
        {
            repositories = RepositoryEntry.From(_catalog);
            repository.ItemsSource = repositories.Select(RepositoryLabel).ToArray();
            repository.SelectedIndex = selected is { } id ? Array.FindIndex(repositories, entry => entry.Id == id) : -1;
            if (repository.SelectedIndex < 0 && repositories.Length > 0)
                repository.SelectedIndex = 0;
        }

        void Buttons()
        {
            var category = Category();
            var selected = rows.SelectedItem as PickerRow;
            var alreadyAdded = selected is not null && Contains(Current(), selected.Target.Item);
            add.Content = alreadyAdded ? "Already added" : "Add selected";
            add.IsEnabled = !working && selected is not null && !alreadyAdded;
            worktree.IsVisible = category is WorkspaceItemKind.Issue or WorkspaceItemKind.PullRequest;
            worktree.IsEnabled = !working && selected?.Source is { HasCheckout: true };
            var isPr = category == WorkspaceItemKind.PullRequest;
            worktree.Content = isPr
                ? (alreadyAdded ? "Check out PR in worktree…" : "Check out PR in worktree and add…")
                : (alreadyAdded ? "Start issue branch in worktree…" : "Start issue branch in worktree and add…");
            ToolTip.SetTip(worktree, selected is null ? "Select an item first."
                : selected.Source is not { HasCheckout: true }
                    ? "Register an existing Git checkout for this repository first."
                    : isPr ? "Check out the PR's changes in a separate folder."
                    : "Create a branch for this issue in a separate folder, starting at the local checkout's current commit.");
            chat.IsVisible = category == WorkspaceItemKind.Session;
            chat.IsEnabled = !working && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux());
            repository.IsVisible = category != WorkspaceItemKind.Repository;
            ToolTip.SetTip(repository, category == WorkspaceItemKind.Session ? "Checkout for a new chat" : "Repository to browse");
            repository.IsEnabled = !working;
            search.PlaceholderText = category is WorkspaceItemKind.Issue or WorkspaceItemKind.PullRequest
                ? "Filter by title or number" : category == WorkspaceItemKind.Session ? "Filter chats" : "Filter repositories";
            kind.IsEnabled = checkout.IsEnabled = !working;
            addReference.IsEnabled = !working && !string.IsNullOrWhiteSpace(reference.Text);
            done.IsEnabled = !working || referenceAdd is not null;
        }

        void Filter()
        {
            var selected = rows.SelectedItem;
            var query = search.Text?.Trim();
            rows.ItemsSource = string.IsNullOrEmpty(query) ? candidates : candidates.Where(row =>
                row.Target.WorkspaceName.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || row.Detail.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
            rows.SelectedItem = rows.Items.Contains(selected) ? selected : rows.Items.Cast<object>().FirstOrDefault();
            Buttons();
        }

        async Task DiscoverAsync()
        {
            if (lifetime.IsCancellationRequested)
                return;
            discovery?.Cancel();
            using var load = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            discovery = load;
            // A reference added while this loads reports its result in the hint, which this mustn't overwrite.
            var version = ++hintVersion;
            void Hint(string text)
            {
                if (version == hintVersion)
                    hint.Text = text;
            }
            var selectedKind = Category();
            var selected = SelectedRepository();
            candidates = [];
            Filter();
            Hint("Loading…");
            try
            {
                if (selectedKind == WorkspaceItemKind.Session)
                {
                    var sessions = await Task.Run(() => _sessionCatalog.ListAsync(null, load.Token), load.Token);
                    load.Token.ThrowIfCancellationRequested();
                    candidates = [.. sessions.Select(session =>
                    {
                        var sessionRepository = _catalog.FindRepositoryByPath(session.Directory)?.Id;
                        // A chat records only its repository's name, which picks the record holding it for display.
                        if (sessionRepository is null && session.Repository is { } name)
                            sessionRepository = RepositoryNamed("github.com/" + name)?.Id;
                        return new PickerRow(session.Directory,
                            new(WorkspaceItem.ForSession(session.Id, sessionRepository), sessionRepository, session.Title, session.Title), session);
                    })];
                }
                else if (selectedKind == WorkspaceItemKind.Repository)
                {
                    candidates = [.. repositories.Select(entry => new PickerRow(entry.Repository.Slug ?? entry.Repository.LocalPath ?? "",
                        new(WorkspaceItem.ForRepository(entry.Id), entry.Id, entry.Title, entry.Title), entry.Repository))];
                }
                else if (selected is not null)
                {
                    var listing = ListingFor(selected.Id);
                    if (listing is null)
                    {
                        await CheckRepositoryNamesAsync(selected);
                        load.Token.ThrowIfCancellationRequested();
                        var current = _catalog.FindRepository(selected.Id) ?? selected;
                        listing = await Task.Run(() => current.LocalPath is { } local
                            ? _reviews.OpenAsync(local, current.Slug, current.GitHubKey, load.Token)
                            : _reviews.OpenRemoteAsync(current.Slug!, load.Token), load.Token)
                            with { RepositoryKey = current.GitHubKey };
                        // Items listed under a name the repository has lost since may be another repository's.
                        if (!FetchedUnderCurrentName(_catalog.FindRepository(selected.Id), current.Slug))
                            throw new IOException("The repository was renamed while its items loaded. Choose it again.");
                        MarkListedLive(selected.Id);
                        listing = Stamp(listing, current);
                    }
                    load.Token.ThrowIfCancellationRequested();
                    candidates = selectedKind == WorkspaceItemKind.PullRequest
                        ? [.. listing.PullRequests.Select(WithPushNotice).Select(pr => new PickerRow(
                            pr.PushNotice is { } notice ? $"{notice} · {pr.Summary}" : pr.Summary,
                            new(WorkspaceItem.ForPullRequest(selected.Id, pr.Number), selected.Id, $"pull request #{pr.Number}", pr.Title), pr, listing))]
                        : [.. listing.Issues.Select(issue => new PickerRow(issue.Summary,
                            new(WorkspaceItem.ForIssue(selected.Id, issue.Number), selected.Id, $"issue #{issue.Number}", issue.Title), issue, listing))];
                }
                Hint(candidates.Length != 0 ? "" : selectedKind switch
                {
                    WorkspaceItemKind.Repository => "No repositories yet. Register an existing Git folder, then select its repository to add it to this workspace.",
                    WorkspaceItemKind.Session => "No existing chats. Start a new chat in your terminal.",
                    _ when selected is null => "Choose a repository to browse its GitHub items.",
                    _ => "No items found.",
                });
                Filter();
            }
            catch (OperationCanceledException) when (load.IsCancellationRequested) { }
            catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException or JsonException or FormatException)
            {
                if (!load.IsCancellationRequested)
                    Hint($"Couldn't find items: {OneLine(error.Message)}");
            }
            finally
            {
                if (discovery == load)
                    discovery = null;
            }
        }

        async Task ApplyAsync(Func<Task> action)
        {
            if (working)
                return;
            working = true;
            Buttons();
            try { await action(); }
            catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException
                or InvalidOperationException or ArgumentException or FormatException or System.ComponentModel.Win32Exception)
            {
                hint.Text = OneLine(error.Message);
            }
            finally
            {
                working = false;
                if (!lifetime.IsCancellationRequested)
                    Buttons();
            }
        }

        Task AddReferenceFromFieldAsync() => ApplyAsync(async () =>
        {
            if (reference.Text is not { } submitted || string.IsNullOrWhiteSpace(submitted))
                return;
            using var adding = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            referenceAdd = adding;
            Buttons();
            bool added;
            string message;
            try
            {
                (added, message) = await AddReferenceAsync(workspaceId, submitted, adding.Token);
            }
            catch (OperationCanceledException) when (adding.IsCancellationRequested)
            {
                return;
            }
            finally
            {
                referenceAdd = null;
            }
            // The field stays editable during the lookup, so keep anything pasted since.
            if (added && reference.Text == submitted)
                reference.Text = "";
            // The reference may have added or renamed a repository, even when its item was already in the workspace.
            // The change is already saved, so the dialog doesn't wait for the refreshed list; the hint keeps the result.
            if (!RepositoryEntry.From(_catalog).Select(entry => entry.Repository)
                    .SequenceEqual(repositories.Select(entry => entry.Repository)))
            {
                SetRepositories(SelectedRepository()?.Id);
                _ = DiscoverAsync();
            }
            hint.Text = message;
            hintVersion++;
        });

        repository.SelectionChanged += async (_, _) =>
        {
            if (Category() is WorkspaceItemKind.Issue or WorkspaceItemKind.PullRequest)
                await DiscoverAsync();
        };
        kind.SelectionChanged += async (_, _) => await DiscoverAsync();
        rows.SelectionChanged += (_, _) => Buttons();
        search.TextChanged += (_, _) => Filter();
        reference.TextChanged += (_, _) => Buttons();
        reference.KeyDown += async (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Enter)
                return;
            e.Handled = true;
            await AddReferenceFromFieldAsync();
        };
        addReference.Click += async (_, _) => await AddReferenceFromFieldAsync();
        done.Click += (_, _) => dialog.Close();
        dialog.Closing += (_, e) =>
        {
            // Looking a reference up can take as long as GitHub does, so closing gives up on it rather than waiting.
            if (referenceAdd is { } running)
                running.Cancel();
            else
                e.Cancel = working;
        };
        add.Click += async (_, _) => await ApplyAsync(async () =>
        {
            if (rows.SelectedItem is PickerRow row && !Contains(Current(), row.Target.Item))
            {
                var message = await SetWorkspaceItemAsync(workspaceId, row.Target, include: true);
                if (row.Target.Item.Kind == WorkspaceItemKind.Repository)
                    repository.SelectedIndex = Array.FindIndex(repositories, entry => entry.Id == row.Target.Repository);
                hint.Text = message ?? Status.Text;
            }
        });
        checkout.Click += async (_, _) => await ApplyAsync(async () =>
        {
            var folder = await PickWorkspaceItemFolder(dialog, "Choose an existing local Git folder");
            if (folder is null)
                return;
            if (!await RunSettingsChangeAsync(() => AddRepositoryAsync(folder)))
            {
                hint.Text = SettingsStatus.Text;
                return;
            }
            SetRepositories((RepositoryList.SelectedItem as RepositoryEntry)?.Id);
            await DiscoverAsync();
            if (string.IsNullOrEmpty(hint.Text))
                hint.Text = $"{SettingsStatus.Text} Use Add selected to add an item to this workspace.";
        });
        worktree.Click += async (_, _) => await ApplyAsync(async () =>
        {
            if (rows.SelectedItem is not PickerRow { Source: { } source } row)
                return;
            var path = await PickWorkspaceItemWorktreePathAsync(dialog, row.Target);
            if (path is null)
                return;
            hint.Text = await CreateWorkspaceItemWorktreeAsync(workspaceId, row.Target, source, path, lifetime.Token);
            chatDirectory = path;
        });
        chat.Click += async (_, _) => await ApplyAsync(async () =>
        {
            var selected = SelectedRepository();
            var directory = chatDirectory ?? selected?.LocalPath ?? _activeWorkspace?.Directory
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var id = Guid.NewGuid().ToString();
            StartCopilotChat(directory, id);
            _startingChats.Add(id, new CopilotSession(id, "New chat", directory, null, DateTimeOffset.UtcNow, true));
            Guid? repositoryId = _catalog.FindRepositoryByPath(directory)?.Id;
            var target = new ItemTarget(WorkspaceItem.ForSession(id, repositoryId), repositoryId, "new chat", "New chat");
            await SetWorkspaceItemAsync(workspaceId, target, include: true);
            hint.Text = Contains(Current(), target.Item)
                ? "Chat opened in your terminal. Refresh chats after Copilot finishes starting."
                : $"Chat opened, but couldn't be added to the workspace: {Status.Text}";
        });
        SetRepositories(_activeWorkspace?.Repository?.Id);
        dialog.Opened += async (_, _) => await DiscoverAsync();
        WorkspaceItemPicker = dialog;
        dialog.FitTo(this);
        try { await dialog.ShowDialog(this); }
        finally
        {
            WorkspaceItemPicker = null;
            if (_activeWorkspace?.Id == workspaceId && _startingChats.Count > 0)
                _ = LoadSessionsAsync(SessionRoots());
        }

        static string RepositoryLabel(RepositoryEntry entry) =>
            entry.Repository.Host is { } host ? $"{entry.Title} ({host})" : entry.Title;
    }

    private static async Task<string?> PickFolderAsync(Window owner, string title)
    {
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new() { Title = title });
        return folders.Count == 0 ? null : folders[0].TryGetLocalPath()
            ?? throw new IOException("Choose a folder on the local filesystem.");
    }

    private static void StartCopilotChat(string directory, string id)
    {
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "wt.exe" : "x-terminal-emulator")
        {
            WorkingDirectory = directory,
        };
        foreach (var argument in OperatingSystem.IsWindows()
            ? new[] { "new-tab", "--startingDirectory", ".", "copilot.exe", $"--session-id={id}" }
            : ["-e", "copilot", $"--session-id={id}"])
            start.ArgumentList.Add(argument);

        using var terminal = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start a terminal for Copilot.");
    }
}
