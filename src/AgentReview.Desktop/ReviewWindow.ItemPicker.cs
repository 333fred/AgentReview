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
        using var busy = _work.Begin();
        // A destination chosen while the workspace was saved keeps the window, even if the new workspace became active.
        if (await CreateWorkspaceAsync(null) is { } workspaceId && _activeWorkspaceId == workspaceId && _discovery is null)
        {
            ShowSettings(false);
            await ShowItemPickerAsync(workspaceId);
        }
    }

    private async void AddWorkspaceItems(object? sender, RoutedEventArgs args)
    {
        using var busy = _work.Begin();
        if (_activeWorkspace is { } workspace)
            await ShowItemPickerAsync(workspace.Id);
    }

    private sealed record PreparedLink(RepositoryRecord Repository, int Number, Guid RepositoryItemId, Guid IssueId);
    private sealed record PreparedItem(Guid ItemId, Guid RepositoryItemId, string? SourceIdentity, string? RememberedCheckout,
        PreparedLink[] LinkedIssues, string? Warning);

    private async Task<PreparedItem> PrepareItemAsync(ItemTarget target, CancellationToken cancellationToken = default)
    {
        var knownRepository = target.Repository is { } id ? _catalog.FindRepository(id) : null;
        knownRepository ??= target.NewRepository is { Host: { } host, GitHubId: { } githubId } added
                ? _catalog.FindRepositoryByIdentity(host, githubId) ?? added
                : target.NewRepository;
        var identity = knownRepository?.GitHubIdentity;
        var live = identity is null ? null : ReviewFor(identity);
        // A name GitHub just verified by ID beats the open review's, which may predate a rename and the old name's reuse.
        var repository = target.CurrentName ?? (live is { IsLive: true } ? live.Repository : null);
        var itemId = Guid.NewGuid();
        var repositoryItemId = Guid.NewGuid();
        string? remembered = null;
        if (target.Item is { Kind: WorkspaceItemKind.PullRequest, Checkout: null, Number: { } prNumber }
            && knownRepository is not null)
        {
            await _backgroundWrites;
            remembered = await Task.Run(() => RememberedCheckout(identity, prNumber), cancellationToken);
        }

        if (target.Item is not { Kind: WorkspaceItemKind.PullRequest, Number: { } number }
            || knownRepository is null || identity is null)
            return new(itemId, repositoryItemId, identity, remembered, [], null);

        var preparedItem = ApplyRememberedCheckout(target.Item, knownRepository, remembered);
        try
        {
            var directory = preparedItem.ResolveCheckout(knownRepository) ?? Path.GetTempPath();
            // A handoff verified the repository's name by ID, which its links are confirmed against in the same answers.
            if (target is { VerifiedRepositoryId: { } verifiedId, NewRepository: { } verified } && verified.GitHubId == verifiedId)
            {
                var links = await Task.Run(() => _reviews.LoadVerifiedLinkedIssuesAsync(directory, verified, number,
                    cancellationToken), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return new(itemId, repositoryItemId, identity, remembered,
                    [.. links.Select(link => new PreparedLink(link.Repository, link.Number, Guid.NewGuid(), Guid.NewGuid()))], null);
            }

            repository ??= (await _reviews.ReadRepositoryAsync(knownRepository, cancellationToken)).Slug
                ?? throw new InvalidOperationException("The repository has no GitHub name.");
            // The open review's links name repositories as they were when its details loaded, which a rename since may
            // have handed to another repository, so an item GitHub just verified asks for them again.
            var linked = target.CurrentName is null && _shownReview is { } review && review.Request.Number == number
                && review.Workspace?.RepositoryIdentity == identity
                && review.Details.LinkedIssues is { } known
                ? known
                : await Task.Run(() => _reviews.LoadLinkedIssuesAsync(directory, repository, number, cancellationToken),
                    cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var issues = new List<PreparedLink>();
            foreach (var reference in linked)
                if (TryIssueReference(reference.Url, repository, out var slug, out var issue))
                {
                    var linkedRepository = await _reviews.ResolveRepositoryAsync(slug, cancellationToken);
                    issues.Add(new(linkedRepository, issue, Guid.NewGuid(), Guid.NewGuid()));
                }
            return new(itemId, repositoryItemId, identity, remembered, [.. issues], null);
        }
        catch (Exception error) when (error is CommandException or IOException or JsonException or UnauthorizedAccessException)
        {
            // A handoff cancelled by leaving its page reports nothing, including a sign-in GitHub asked for meanwhile.
            cancellationToken.ThrowIfCancellationRequested();
            if (error is GitHubAuthException auth)
                ShowAuthExpired(auth.Host);
            return new(itemId, repositoryItemId, identity, remembered, [], target.Origin.Subject is not null
                ? $" Couldn't load linked issues from {knownRepository.Host}."
                : $" Couldn't add linked issues: {OneLine(error.Message)}");
        }
    }

    private static WorkspaceCatalog AddPreparedItem(WorkspaceCatalog catalog, Guid workspaceId, ItemTarget target,
        PreparedItem prepared)
    {
        if (target.NewRepository is { } added)
        {
            (catalog, var kept) = catalog.AddRepository(added);
            target = target with { Item = target.Item with { RepositoryId = kept.Id }, Repository = kept.Id };
        }

        if (target.Repository is { } repositoryId)
        {
            var current = catalog.FindRepository(repositoryId) ?? throw new InvalidOperationException("The repository was removed.");
            if (prepared.SourceIdentity is { } source && current.GitHubIdentity != source)
                throw new InvalidOperationException("The repository changed while preparing the item.");
        }
        if (target.Item.Kind != WorkspaceItemKind.Repository && target.Repository is { } id)
            catalog = catalog.AddItem(workspaceId, new WorkspaceItem(prepared.RepositoryItemId, WorkspaceItemKind.Repository, id));
        var item = target.Item with { Id = prepared.ItemId };
        item = ApplyRememberedCheckout(item,
            item.RepositoryId is { } itemRepository ? catalog.FindRepository(itemRepository) : null,
            prepared.RememberedCheckout);
        catalog = catalog.AddItem(workspaceId, item);

        foreach (var link in prepared.LinkedIssues)
        {
            (catalog, var record) = catalog.AddRepository(link.Repository);
            var issueRepository = record.Id;
            catalog = catalog.AddItem(workspaceId, new WorkspaceItem(link.RepositoryItemId, WorkspaceItemKind.Repository, issueRepository))
                .AddItem(workspaceId, new WorkspaceItem(link.IssueId, WorkspaceItemKind.Issue, issueRepository, link.Number));
        }
        return catalog;
    }

    private static WorkspaceItem ApplyRememberedCheckout(WorkspaceItem item, RepositoryRecord? repository, string? remembered) =>
        item.Checkout is null && remembered is not null
            && Path.IsPathFullyQualified(remembered) && repository?.HasCheckout(remembered) == true
            ? item with { Checkout = RepositoryRecord.NormalizePath(remembered) } : item;

    private sealed record PickerRow(string Detail, ItemTarget Target, object Item, ReviewWorkspace? Source = null);

    private async Task<string?> PickWorkspaceItemWorktreePathAsync(Window owner, ItemTarget target)
    {
        var prefix = target.Item.Kind == WorkspaceItemKind.PullRequest ? "pr" : "issue";
        var name = $"{prefix}-{target.Item.Number}";
        var parent = await PickWorkspaceItemFolder(owner, $"Choose the parent folder for {name}");
        return parent is null ? null : Path.Combine(parent, name);
    }

    private async Task<string> CreateWorkspaceItemWorktreeAsync(Guid workspaceId, ItemTarget target, ReviewWorkspace source,
        string path, CancellationToken token, WorkspaceItem? unassignedItem = null, bool alreadyAdded = false)
    {
        if (target.Item is not { Number: { } number, RepositoryId: { } id,
            Kind: WorkspaceItemKind.PullRequest or WorkspaceItemKind.Issue })
            throw new ArgumentException("Only a pull request or issue can start a worktree.", nameof(target));
        var identity = source.RepositoryIdentity
            ?? throw new InvalidOperationException("The repository has no GitHub identity.");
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
        var isPr = target.Item.Kind == WorkspaceItemKind.PullRequest;
        await Task.Run(() => _reviews.CreateWorktreeAsync(source, path, number, isPr, token), token);
        try
        {
            var prepared = unassignedItem is null && !alreadyAdded ? await PrepareItemAsync(target, token) : null;
            token.ThrowIfCancellationRequested();
            await EditCatalogAsync(LoadOrigin.Ordinary, catalog =>
            {
                var workspace = catalog.Workspaces.FirstOrDefault(entry => entry.Id == workspaceId)
                    ?? throw new InvalidOperationException("The workspace was removed.");
                var existing = CurrentItem(workspace);
                if (existing is null && prepared is null)
                    throw new InvalidOperationException("The item was removed.");
                var repository = catalog.FindRepository(id)
                    ?? throw new InvalidOperationException("The repository was removed.");
                var fullPath = RepositoryRecord.NormalizePath(path);
                if (!repository.HasCheckout(fullPath))
                    catalog = catalog.ReplaceRepository(repository with { OtherCheckouts = [.. repository.OtherCheckouts, fullPath] });
                if (existing is not null)
                    catalog = catalog.SetItemCheckout(workspaceId, existing.Id, fullPath);
                else
                    catalog = AddPreparedItem(catalog, workspaceId,
                        target with { Item = target.Item with { Checkout = fullPath } }, prepared!);
                return (catalog, true);
            }, _ =>
            {
                if (isPr)
                    QueueReviewStateWrite(store => store.SetCheckout(identity, number, path));
            });
            return $"Worktree created at {path}." + prepared?.Warning;
        }
        catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException
            or InvalidOperationException or NotSupportedException or OperationCanceledException or ArgumentException)
        {
            throw new InvalidOperationException($"Worktree created at {path}, but it wasn't added: {error.Message}", error);
        }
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
            worktree.IsEnabled = !working && selected?.Source is { HasCheckout: true, Remote.Length: > 0 };
            var isPr = category == WorkspaceItemKind.PullRequest;
            worktree.Content = isPr
                ? (alreadyAdded ? "Check out PR in worktree…" : "Check out PR in worktree and add…")
                : (alreadyAdded ? "Start issue branch in worktree…" : "Start issue branch in worktree and add…");
            ToolTip.SetTip(worktree, selected is null ? "Select an item first."
                : selected.Source is not { HasCheckout: true, Remote.Length: > 0 }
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
            using var busy = _work.Begin();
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
                        return new PickerRow(session.Directory,
                            new(WorkspaceItem.ForSession(session.Id, sessionRepository), sessionRepository, session.Title, session.Title, LoadOrigin.Ordinary), session);
                    })];
                }
                else if (selectedKind == WorkspaceItemKind.Repository)
                {
                    candidates = [.. repositories.Select(entry => new PickerRow(entry.Repository.Slug ?? entry.Repository.LocalPath ?? "",
                        new(WorkspaceItem.ForRepository(entry.Id), entry.Id, entry.Title, entry.Title, LoadOrigin.Ordinary), entry.Repository))];
                }
                else if (selected is { GitHubIdentity: not null })
                {
                    var listingReady = selected.Id == _activeWorkspace?.Repository?.Id
                        ? !_primary.IsRunning : !_otherLoading.ContainsKey(selected.Id);
                    var listing = listingReady && ListingFor(selected.Id) is { IsLive: true } listed ? listed
                        : await Task.Run(() => _reviews.OpenRepositoryAsync(selected, selected.LocalPath, load.Token), load.Token);
                    load.Token.ThrowIfCancellationRequested();
                    Track(RecordRepositoryNameAsync(selected.Id, listing));
                    candidates = selectedKind == WorkspaceItemKind.PullRequest
                        ? [.. listing.PullRequests.Select(WithPushNotice).Select(pr => new PickerRow(
                            pr.PushNotice is { } notice ? $"{notice} · {pr.Summary}" : pr.Summary,
                            new(WorkspaceItem.ForPullRequest(selected.Id, pr.Number), selected.Id, $"pull request #{pr.Number}", pr.Title, LoadOrigin.Ordinary), pr, listing))]
                        : [.. listing.Issues.Select(issue => new PickerRow(issue.Summary,
                            new(WorkspaceItem.ForIssue(selected.Id, issue.Number), selected.Id, $"issue #{issue.Number}", issue.Title, LoadOrigin.Ordinary), issue, listing))];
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
            // The dialog's handlers await this without anything else awaiting them.
            using var busy = _work.Begin();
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
                Track(DiscoverAsync());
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
            if (!await ReportSettingsErrorsAsync(() => AddRepositoryAsync(folder)))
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
            var alreadyAdded = Contains(Current(), row.Target.Item);
            var path = await PickWorkspaceItemWorktreePathAsync(dialog, row.Target);
            if (path is null)
                return;
            hint.Text = await CreateWorkspaceItemWorktreeAsync(workspaceId, row.Target, source, path, lifetime.Token,
                alreadyAdded: alreadyAdded);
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
            var target = new ItemTarget(WorkspaceItem.ForSession(id, repositoryId), repositoryId, "new chat", "New chat", LoadOrigin.Ordinary);
            await SetWorkspaceItemAsync(workspaceId, target, include: true);
            hint.Text = Contains(Current(), target.Item)
                ? "Chat opened in your terminal. Refresh chats after Copilot finishes starting."
                : $"Chat opened, but couldn't be added to the workspace: {Status.Text}";
        });
        SetRepositories(_activeWorkspace?.Repository?.Id);
        dialog.Opened += async (_, _) => await DiscoverAsync();
        WorkspaceItemPicker = dialog;
        dialog.FitTo(this);
        try { await _work.ForUserAsync(dialog.ShowDialog(this)); }
        finally
        {
            WorkspaceItemPicker = null;
            if (_activeWorkspace?.Id == workspaceId && _startingChats.Count > 0)
                Track(LoadSessionsAsync(SessionRoots()));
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
