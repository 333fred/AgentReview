using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using AgentReview.Core;
using AgentReview.Core.Layout;
using AgentReview.Core.Search;
using AgentReview.Desktop.Editor;
using AgentReview.Desktop.Input;
using AgentReview.Desktop.Palette;

namespace AgentReview.Desktop;

/// <summary>
/// Feeds the go-to palette: the workspace's checkout files and C# symbols, the shown file's symbols, its pull requests
/// and issues, and its tabs. File lists and symbol indexes are kept between openings and refreshed in the background.
/// </summary>
public sealed partial class ReviewWindow
{
    private static readonly TimeSpan s_fileListAge = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_symbolIndexAge = TimeSpan.FromMinutes(5);

    private WorkspaceFiles? _workspaceFiles;
    private readonly Dictionary<string, GoToIndex> _goToIndexes = new(WorkspaceStore.PathComparer);
    private readonly Dictionary<(string Repository, bool PullRequest, int Number), Task<string>> _goToBodies = [];
    private readonly CancellationTokenSource _goToLifetime = new();
    private GoToProvider? _goTo;
    private Debounce? _symbolSearchDelay;
    private CodeBlock? _shownCheckoutBlock;
    private GoToFile? _shownCheckoutFile;
    private (string Path, int Line)? _pendingReveal;

    /// <summary>A file in a checkout, or in the shown pull request at its head when <see cref="Root"/> is null.</summary>
    private sealed record GoToFile(string? Root, string Path, string? Repository);

    private sealed record GoToSymbol(GoToFile File, CodeSymbol Symbol);

    /// <summary>A place in a file, such as a reference, by its zero-based line and column.</summary>
    private sealed record GoToLocation(GoToFile File, int Line, int Column);

    private sealed class GoToIndex
    {
        public IReadOnlyList<string>? Paths { get; set; }
        public DateTime ListedAt { get; set; }
        public Task? Listing { get; set; }
        public string? ListError { get; set; }
        public IReadOnlyList<CodeSymbol>? Symbols { get; set; }
        public List<CodeSymbol> Partial { get; } = [];
        public DateTime IndexedAt { get; set; }
        public Task? Indexing { get; set; }
        public string? IndexError { get; set; }
    }

    private static void MapGoToKeys()
    {
        (string Keys, string Description, GoToSources Sources)[] openers =
        [
            (",,", "Go to anything", GoToSources.All),
            (",f", "Find files", GoToSources.Files),
            (",m", "Document symbols", GoToSources.DocumentSymbols),
            (",s", "Workspace symbols", GoToSources.Symbols),
            (",b", "Tabs", GoToSources.Tabs),
            ("\\po", "Find pull requests", GoToSources.PullRequests),
            ("\\io", "Find issues", GoToSources.Issues),
        ];
        foreach (var (keys, description, sources) in openers)
            KeyMap.Map<ReviewWindow>("global", keys, description, (window, _) => window.OpenGoTo(sources));
    }

    private void InitializeGoTo() => Closed += (_, _) => _goToLifetime.Cancel();

    internal bool OpenGoTo(GoToSources sources)
    {
        if (!IsWorkspaceShown)
            return false;

        _goTo = new GoToProvider(this);
        var focused = FocusManager?.GetFocusedElement() as Control;
        _goToRestoreFocus = () =>
        {
            if (focused is not { IsEffectivelyVisible: true } || !focused.Focus(NavigationMethod.Directional))
                FocusPane(Panes.Document);
        };
        GoTo.Open(_goTo, sources, _goToRestoreFocus);
        return true;
    }

    /// <summary>Puts focus back where it was before the palette opened, for choices that don't open anything.</summary>
    private Action? _goToRestoreFocus;

    /// <summary>Searches the current item's checkout as well as the workspace's repository checkouts.</summary>
    private List<(string Root, string Label, string? Repository)> GoToRoots()
    {
        var roots = new List<(string, string, string?)>();
        var seen = new HashSet<string>(WorkspaceStore.PathComparer);
        // A checkout file stays recorded after the pane moves on, so it counts only while it's still shown.
        var shownFile = _shownCheckoutFile is { } file && _shownCheckoutBlock is { } block && Diff.Blocks.Contains(block) ? file.Root : null;
        var itemDirectory = _showingIssue ? _shownIssueCheckout?.Directory : DocumentShown
            ? _shownReview?.ItemCheckout?.Directory ?? shownFile : null;
        if (itemDirectory is { } selected && _catalog.FindRepositoryByPath(selected) is { } selectedRepository
            && ShownWorkspaceRecord?.Items.Any(item => item.RepositoryId == selectedRepository.Id) == true)
        {
            var label = selectedRepository.Name ?? Path.GetFileName(selected);
            var repositoryDirectory = OtherRepositoryDirectory(selectedRepository);
            if (!WorkspaceStore.PathComparer.Equals(selected, repositoryDirectory) && seen.Add(selected))
                roots.Add((selected, $"{label} ({Path.GetFileName(selected)})", selectedRepository.GitHubIdentity));
        }

        foreach (var repository in (RepositoryRecord?[])[_activeWorkspace?.Repository, .. OtherRepositories()])
        {
            if (repository is not null && OtherRepositoryDirectory(repository) is { } root && seen.Add(root))
                roots.Add((root, repository.Name ?? Path.GetFileName(root.TrimEnd('\\', '/')), repository.GitHubIdentity));
        }

        // A GitHub-only target's directory is only a temporary working directory, not a checkout.
        if (_target?.Source is { HasCheckout: true } target && seen.Add(target.Directory))
            roots.Add((target.Directory, ShortRepository(target.Repository), target.RepositoryIdentity));

        return roots;
    }

    private GoToIndex IndexFor(string root)
    {
        if (!_goToIndexes.TryGetValue(root, out var index))
            _goToIndexes[root] = index = new();
        return index;
    }

    private Task ListGoToFiles(string root)
    {
        var index = IndexFor(root);
        if (index.Listing is { } listing)
            return listing;
        // A failed listing waits as long as a successful one before trying again, so redrawing its error doesn't relist.
        if (index.ListedAt != default && DateTime.UtcNow - index.ListedAt < s_fileListAge)
            return Task.CompletedTask;

        return index.Listing = ListAsync();

        async Task ListAsync()
        {
            try
            {
                index.Paths = await Task.Run(() => (_workspaceFiles ??= new(_reviews.Run)).ListAsync(root, _goToLifetime.Token), _goToLifetime.Token);
                index.ListedAt = DateTime.UtcNow;
                index.ListError = null;
            }
            catch (OperationCanceledException) when (_goToLifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException)
            {
                index.ListedAt = DateTime.UtcNow;
                index.ListError = $"Couldn't list files in {root}: {OneLine(error.Message)}";
            }
            finally
            {
                index.Listing = null;
            }

            _goTo?.Invalidate(GoToSources.Files);
        }
    }

    private void IndexGoToSymbols(string root)
    {
        var index = IndexFor(root);
        if (index.Indexing is not null || index.IndexedAt != default && DateTime.UtcNow - index.IndexedAt < s_symbolIndexAge)
            return;

        Track(index.Indexing = IndexAsync());

        async Task IndexAsync()
        {
            var found = new List<CodeSymbol>();
            var skipped = 0;
            var published = 0L;
            index.Partial.Clear();
            try
            {
                await ListGoToFiles(root);
                await foreach (var batch in CodeSymbols.ForFilesAsync(root, index.Paths ?? [], _goToLifetime.Token, _reviews.Run))
                {
                    found.AddRange(batch.Symbols);
                    skipped += batch.Skipped;
                    if (index.Symbols is null && batch.Symbols.Count > 0)
                    {
                        index.Partial.AddRange(batch.Symbols);
                        // Each refresh rebuilds the palette's symbol list, so publish partial results at most a few times a second.
                        if (Environment.TickCount64 - published > 300)
                        {
                            published = Environment.TickCount64;
                            _goTo?.Invalidate(GoToSources.Symbols);
                        }
                    }
                }

                index.Symbols = found;
                index.IndexedAt = DateTime.UtcNow;
                index.IndexError = skipped == 0 ? null
                    : $"Skipped {skipped:N0} {(skipped == 1 ? "file" : "files")} in {root} that Tree-sitter couldn't read.";
            }
            catch (OperationCanceledException) when (_goToLifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException)
            {
                index.IndexedAt = DateTime.UtcNow;
                index.IndexError = $"Couldn't index symbols: {OneLine(error.Message)}";
            }
            finally
            {
                index.Indexing = null;
                index.Partial.Clear();
            }

            _goTo?.Invalidate(GoToSources.Symbols);
        }
    }

    private IReadOnlyList<GoToItem> GoToItems(GoToSources source, GoToProvider provider) => source switch
    {
        GoToSources.Files => GoToFileItems(),
        GoToSources.Symbols => MergeSymbols(GoToSymbolItems(), provider.ServerSymbols),
        GoToSources.DocumentSymbols => provider.DocumentSymbols(),
        GoToSources.Results => provider.Results,
        GoToSources.PullRequests => [.. GoToPullRequests().Select(request => PullRequestItem(request, GoToSources.PullRequests))],
        GoToSources.Issues => [.. GoToIssues().Select(issue => IssueItem(issue, GoToSources.Issues))],
        GoToSources.Tabs => [.. ItemTabs.Items.Cast<object>().Select(TabItem).OfType<GoToItem>()],
        _ => [],
    };

    private List<GoToItem> GoToFileItems()
    {
        var items = new List<GoToItem>();
        var roots = GoToRoots();
        var icon = new GoToIcon("Base04", Geometry: "FileIcon");
        foreach (var (root, label, repository) in roots)
        {
            Track(ListGoToFiles(root));
            foreach (var path in IndexFor(root).Paths ?? [])
                items.Add(new(GoToSources.Files, path, roots.Count > 1 ? label : "", new GoToFile(root, path, repository), icon));
        }

        if (_shownReview is { Workspace: { HasCheckout: false } review } document)
        {
            var paths = document.AllPaths
                ?? [.. document.Files.Where(file => file.Change != FileChange.Deleted).Select(file => file.Path)];
            var label = ShortRepository(review.Repository);
            foreach (var path in paths)
                items.Add(new(GoToSources.Files, path, label, new GoToFile(null, path, review.RepositoryIdentity), icon));
        }

        return items;
    }

    private List<GoToItem> GoToSymbolItems()
    {
        var items = new List<GoToItem>();
        var roots = GoToRoots();
        foreach (var (root, label, repository) in roots)
        {
            IndexGoToSymbols(root);
            var index = IndexFor(root);
            foreach (var symbol in index.Symbols ?? index.Partial)
            {
                var file = new GoToFile(root, symbol.Path, repository);
                items.Add(SymbolItem(GoToSources.Symbols, file, symbol,
                    $"{(roots.Count > 1 ? label + "/" : "")}{symbol.Path}:{symbol.Line + 1}"));
            }
        }

        return items;
    }

    private static GoToItem SymbolItem(GoToSources source, GoToFile file, CodeSymbol symbol, string detail)
    {
        var (glyph, brush) = symbol.Kind switch
        {
            "namespace" => ("N", "Base04"),
            "class" => ("C", "Yellow"),
            "struct" => ("S", "Yellow"),
            "record" => ("R", "Yellow"),
            "interface" => ("I", "Cyan"),
            "enum" => ("E", "Orange"),
            "enum_member" => ("e", "Orange"),
            "delegate" => ("D", "Magenta"),
            "event" => ("v", "Magenta"),
            "method" => ("m", "Blue"),
            "constructor" => ("c", "Blue"),
            "property" => ("p", "Cyan"),
            "field" => ("f", "Red"),
            "variable" or "parameter" => ("v", "Red"),
            "type_parameter" => ("T", "Yellow"),
            _ => ("·", "Base04"),
        };
        return new(source, symbol.Name, detail, new GoToSymbol(file, symbol), new GoToIcon(brush, Glyph: glyph));
    }

    private IEnumerable<PullRequest> GoToPullRequests()
    {
        var seen = new HashSet<(string?, int)>();
        var listed = (_workspace?.PullRequests ?? []).Concat(_otherReviews.Values.SelectMany(review => review.PullRequests));
        foreach (var request in ItemTabs.Items.OfType<PullRequest>().Concat(listed))
        {
            if (seen.Add((request.RepositoryIdentity, request.Number)))
                yield return request;
        }
    }

    private IEnumerable<Issue> GoToIssues()
    {
        var seen = new HashSet<(string?, int)>();
        var listed = (_workspace?.Issues ?? []).Concat(_otherReviews.Values.SelectMany(review => review.Issues));
        foreach (var issue in ItemTabs.Items.OfType<Issue>().Concat(listed))
        {
            if (seen.Add((issue.RepositoryIdentity, issue.Number)))
                yield return issue;
        }
    }

    private GoToItem PullRequestItem(PullRequest request, GoToSources source)
    {
        var repository = ShortRepository(request.Repository);
        var detail = WithPushNotice(request).PushNotice is { } notice ? $"{notice} · {repository}" : repository;
        return new(source, $"#{request.Number} {request.Title}", detail, request,
            new GoToIcon(request.IsDraft ? "GitHubDraft" : request.State switch
            {
                "MERGED" => "GitHubDone",
                "CLOSED" => "GitHubClosed",
                _ => "GitHubOpen",
            }, Geometry: "PullRequestIcon"));
    }

    private static GoToItem IssueItem(Issue issue, GoToSources source) => new(source,
        $"#{issue.Number} {issue.Title}", ShortRepository(issue.Repository), issue,
        new GoToIcon(issue.State == "CLOSED" ? "GitHubDone" : "GitHubOpen", Geometry: "IssueIcon"));

    private GoToItem? TabItem(object item) => item switch
    {
        PullRequest request => PullRequestItem(request, GoToSources.Tabs),
        Issue issue => IssueItem(issue, GoToSources.Tabs),
        CopilotSession session => new(GoToSources.Tabs, session.Title, "chat", session,
            new GoToIcon("Blue", Geometry: "ChatIcon")),
        _ => null,
    };

    private static string ShortRepository(string? repository) =>
        repository is null ? "" : repository.Count(c => c == '/') >= 2 ? repository[(repository.IndexOf('/') + 1)..] : repository;

    private string? GoToStatus(GoToSources source, GoToProvider provider)
    {
        var roots = GoToRoots();
        switch (source)
        {
            case GoToSources.Files:
                if (roots.Count == 0 && _shownReview is not { Workspace.HasCheckout: false })
                    return "Files need a local checkout or an open pull request.";
                return roots.Select(root => IndexFor(root.Root).ListError).OfType<string>().FirstOrDefault()
                    ?? (roots.Any(root => IndexFor(root.Root).Paths is null) ? "Listing files…" : null);
            case GoToSources.Symbols:
                if (roots.Count == 0)
                    return "Workspace symbols need a local checkout.";
                return roots.Select(root => IndexFor(root.Root).IndexError).OfType<string>().FirstOrDefault()
                    ?? (roots.Any(root => IndexFor(root.Root).Indexing is not null) ? "Indexing symbols…" : null);
            case GoToSources.DocumentSymbols:
                return provider.DocumentStatus;
            case GoToSources.PullRequests:
                return provider.Items(source).Count == 0 ? "No pull requests in this workspace." : null;
            case GoToSources.Issues:
                return provider.Items(source).Count == 0 ? "No issues in this workspace." : null;
            case GoToSources.Tabs:
                return provider.Items(source).Count == 0 ? "No tabs in this workspace." : null;
            default:
                return null;
        }
    }

    /// <summary>The file the document pane shows, for document symbols.</summary>
    private GoToFile? CurrentGoToFile()
    {
        if (EditorOf(ActiveEditor) is { } side)
            return CheckoutFileIn(side.Surface)?.File;
        if (!DocumentShown)
            return null;
        if (_shownReview is { ActivePage: { IsOverview: false, IsDirectory: false } page, Workspace: { } review } document
            && document.Diff is not null)
            return page.Change == FileChange.Deleted ? null : new GoToFile(null, page.Path, review.RepositoryIdentity);
        if (_shownCheckoutFile is { } file && _shownCheckoutBlock is { } block && Diff.Blocks.Contains(block))
            return file;
        return null;
    }

    private async Task<string> LoadGoToTextAsync(GoToFile file, CancellationToken cancellationToken)
    {
        if (file.Root is { } root)
        {
            if (CheckoutPaths.Resolve(root, file.Path) is { } full && _openFiles.TryGetValue(full, out var open) && open.IsDirty)
                return open.Document.Text;
            return await Task.Run(() => CheckoutPaths.ReadTextAsync(root, file.Path, WorkspaceFiles.MaximumFileBytes,
                cancellationToken), cancellationToken);
        }

        if (_shownReview is not { Workspace: { } review, Diff: { } diff } document
            || !string.Equals(review.RepositoryIdentity, file.Repository, StringComparison.Ordinal))
            throw new IOException("Open the pull request to read its files.");
        if (document.FileContents.TryGetValue(file.Path, out var cached) && cached is CodeBlock code)
            return code.Document.Text;

        review = CurrentLive(review);
        var subject = document.Origin.For(review.Repository, null, "a file of").Subject;
        string text;
        try
        {
            text = await Task.Run(() => _reviews.ReadPullRequestFileAsync(review, diff, file.Path, cancellationToken),
                cancellationToken);
        }
        catch (CommandException error) when (subject is not null)
        {
            // Previews, symbols and code commands show this message, and in a target view gh's own output mustn't show.
            throw new IOException(TargetFailureMessage(error, subject.View.Host, subject.Label, "load"), error);
        }
        return text.Length > WorkspaceFiles.MaximumFileBytes ? throw new IOException("This file is too large to show.") : text;
    }

    private async Task<GoToPreview?> GoToPreviewAsync(GoToItem item, CancellationToken cancellationToken)
    {
        switch (item.Target)
        {
            case GoToFile file:
                return await CodePreviewAsync(file, null, cancellationToken);
            case GoToSymbol symbol:
                return await CodePreviewAsync(symbol.File, symbol.Symbol.Line, cancellationToken);
            case GoToLocation location:
                return await CodePreviewAsync(location.File, location.Line, cancellationToken);
            case PullRequest request:
                return ItemPreview(item.Text, request.Repository, request.RepositoryIdentity, request.Number, true,
                    [request.IsDraft ? "Draft" : StateLabel(request.State), request.Author,
                        request.HeadBranch is { } branch ? $"from {branch}" : null]);
            case Issue issue:
                return ItemPreview(item.Text, issue.Repository, issue.RepositoryIdentity, issue.Number, false,
                    [StateLabel(issue.State), issue.Author, issue.Labels.Count > 0 ? string.Join(", ", issue.Labels) : null]);
            case CopilotSession session:
                return new GoToControlPreview(session.Title, () => PreviewCard(session.Title,
                    [session.Detail, session.Directory, $"Updated {session.UpdatedAt.LocalDateTime:g}"], null));
            case GoToReference reference:
                return ReferencePreview(item.Text, reference);
            default:
                return null;
        }
    }

    private static string StateLabel(string? state) => state switch
    {
        "MERGED" => "Merged",
        "CLOSED" => "Closed",
        _ => "Open",
    };

    private async Task<GoToPreview> CodePreviewAsync(GoToFile file, int? line, CancellationToken cancellationToken)
    {
        string text;
        try
        {
            text = await LoadGoToTextAsync(file, cancellationToken);
        }
        catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException)
        {
            return new GoToControlPreview(file.Path, () => PreviewCard(file.Path, [OneLine(error.Message)], null));
        }

        return text.Contains('\0')
            ? new GoToControlPreview(file.Path, () => PreviewCard(file.Path, ["Binary file."], null))
            : new GoToCodePreview(file.Path, text.ReplaceLineEndings("\n").TrimEnd('\n'), line);
    }

    private GoToControlPreview ItemPreview(string title, string? repository, string? identity, int number, bool pullRequest,
        string?[] details)
    {
        var slug = repository ?? _workspace?.Repository;
        var label = $"{ShortRepository(slug)} {(pullRequest ? "pull request" : "issue")} #{number}";
        var origin = OriginHere(slug, number);
        return new(label, () =>
        {
            var body = new StackPanel { Spacing = 8 };
            var card = PreviewCard(title, details, body);
            if (identity is null || ReviewFor(identity) is not { IsLive: true } review)
                return card;

            body.Children.Add(new SelectableTextBlock { Text = "Loading description…", Foreground = ThemeBrush("Base03") });
            if (!_goToBodies.TryGetValue((identity, pullRequest, number), out var load) || load.IsFaulted || load.IsCanceled)
                _goToBodies[(identity, pullRequest, number)] = load = Task.Run(() =>
                    _reviews.LoadBodyAsync(review.Directory, review.Repository, pullRequest, number, _goToLifetime.Token));
            Track(ShowBodyAsync(load, body, origin));
            return card;
        });
    }

    private async Task ShowBodyAsync(Task<string> load, StackPanel host, LoadOrigin origin)
    {
        Control content;
        try
        {
            var markdown = await load;
            content = string.IsNullOrWhiteSpace(markdown)
                ? new SelectableTextBlock { Text = "No description provided.", Foreground = ThemeBrush("Base03") }
                : MarkdownContent.Render(markdown);
        }
        catch (Exception error) when (error is CommandException or IOException or System.Text.Json.JsonException
            or OperationCanceledException)
        {
            content = new SelectableTextBlock
            {
                Text = origin.Subject is { } subject ? TargetFailureMessage(error, subject.View.Host, subject.Label, "load")
                    : $"Couldn't load the description: {OneLine(error.Message)}",
                Foreground = ThemeBrush("Base03"),
                TextWrapping = TextWrapping.Wrap,
            };
        }

        host.Children.Clear();
        host.Children.Add(content);
    }

    private Control PreviewCard(string title, string?[] details, Control? body)
    {
        var panel = new StackPanel { Spacing = 10, Margin = new(0, 4, 0, 0) };
        panel.Children.Add(new SelectableTextBlock
        {
            Text = title,
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeBrush("Base06"),
            TextWrapping = TextWrapping.Wrap,
        });
        var meta = string.Join("  ·  ", details.Where(detail => !string.IsNullOrEmpty(detail)));
        if (meta.Length > 0)
            panel.Children.Add(new SelectableTextBlock { Text = meta, Foreground = ThemeBrush("Base04"), TextWrapping = TextWrapping.Wrap });
        if (body is not null)
        {
            panel.Children.Add(new Border { Height = 1, Background = ThemeBrush("Line"), Margin = new(0, 2) });
            panel.Children.Add(body);
        }

        return panel;
    }

    private IBrush ThemeBrush(string key) => this.FindResource(key) as IBrush ?? Brushes.Gray;

    private async Task OpenGoToItemAsync(GoToItem item, GoToPlacement placement = GoToPlacement.Here)
    {
        // Files from a checkout can open in a new editor beside the current one; anything else opens in place.
        var side = placement switch { GoToPlacement.Right => DockSide.Right, GoToPlacement.Below => DockSide.Bottom, _ => (DockSide?)null };
        if (side is { } beside)
        {
            var (file, line) = item.Target switch
            {
                GoToFile target => (target, (int?)null),
                GoToSymbol symbol => (symbol.File, symbol.Symbol.Line),
                GoToLocation location => (location.File, location.Line),
                _ => (null, null),
            };
            if (file is { Root: not null })
            {
                PushJump();
                await OpenBesideAsync(file, line, beside);
                return;
            }
        }

        switch (item.Target)
        {
            case GoToFile file:
                await OpenGoToFileAsync(file, null);
                break;
            case GoToSymbol symbol:
                PushJump();
                await OpenGoToFileAsync(symbol.File, symbol.Symbol.Line);
                break;
            case GoToLocation location:
                PushJump();
                await OpenLocationAsync(location);
                break;
            case PullRequest request when ReviewFor(request.RepositoryIdentity) is null:
                Status.Text = $"Couldn't find the repository for pull request #{request.Number}.";
                break;
            case GoToReference reference:
                await OpenGoToReferenceAsync(reference);
                break;
            default:
                await OpenItemTabAsync(item.Target);
                break;
        }
    }

    internal Func<Task>? BeforeGoToRead { get; set; }
    internal Task? GoToOpenTask { get; private set; }

    private async Task OpenGoToFileAsync(GoToFile file, int? line)
    {
        // In a target view, a checkout file chosen for an editor beside the document leaves the status with whatever holds
        // it until the file shows or fails to read, as one opened beside does.
        var editor = EditorOf(ActiveEditor);
        var navigation = ReserveNavigation(paneSwitch: _target is not null && editor is not null && file.Root is not null);
        var statusNavigation = _statusNavigation.Capture();
        var status = _itemChangeStatus.Capture();
        if (file.Root is null)
        {
            OpenReviewFile(file, line);
            return;
        }

        // From an editor beside the document, files open in that editor, as in the current Vim window.
        if (editor is not null)
        {
            await ShowInEditorAsync(editor, file, line);
            return;
        }

        var choice = _target is null ? 0 : ++_targetChoices;
        SurfaceBlock block;
        string? notice = null;
        try
        {
            if (BeforeGoToRead is { } beforeRead)
                await beforeRead();
            (block, notice) = await LoadGoToBlockAsync(file, _goToLifetime.Token);
        }
        catch (OperationCanceledException) when (_goToLifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (navigation.IsCurrent)
            {
                if (status.IsCurrent && statusNavigation.IsCurrent && TakeTargetStatus(choice))
                    Status.Text = $"Couldn't open {file.Path}: {OneLine(error.Message)}";
                FocusPane(Panes.Document);
            }

            return;
        }

        if (!navigation.IsCurrent)
            return;

        ClaimTargetNavigation();
        CancelLoad();
        SetLoading(_primary.IsRunning || _issueLoad.IsRunning);
        ClearPullRequest();
        _showDiffHint = false;
        _activeItemTab = null;
        ItemTabs.SelectedItem = null;
        foreach (var row in ItemTabs.GetRealizedContainers().OfType<ListBoxItem>())
            MarkActiveTab(row, row.DataContext);
        _shownCheckoutFile = file;
        _shownCheckoutBlock = block as CodeBlock;
        SetDocumentTitle(file.Path);
        UpdateFileTitle();
        ShowDocument(chat: false);
        Diff.IsReadOnly = false;
        Diff.SetBlocks([block]);
        UpdateItemMenuButton();
        if (status.IsCurrent && statusNavigation.IsCurrent && TakeTargetStatus(choice))
            Status.Text = WithCheckoutNotice(notice ?? (block is CodeBlock { File.HasMixedNewLines: true } mixed
                ? $"{file.Path} mixes line endings; saving uses {(mixed.File.NewLine == "\r\n" ? "CRLF" : mixed.File.NewLine == "\n" ? "LF" : "CR")} throughout."
                : Path.Combine(file.Root!, file.Path)), RepositoryCheckoutNotice(_catalog.FindRepositoryByPath(file.Root!)));
        if (line is { } row2 && block is CodeBlock code)
            CenterSoon(code, row2);
        FocusPane(Panes.Document);
    }

    /// <summary>Opens a file of the shown pull request: its diff when the line is in it, otherwise the file at the head.</summary>
    private void OpenReviewFile(GoToFile file, int? line)
    {
        if (_shownReview is not { Workspace: { } review } document
            || !string.Equals(review.RepositoryIdentity, file.Repository, StringComparison.Ordinal))
        {
            Status.Text = "Open the pull request again to go to its files.";
            return;
        }

        var changed = document.Files.FirstOrDefault(item => !item.IsDirectory && !item.IsOverview && item.Path == file.Path
            && item.Change != FileChange.Deleted);
        (DiffBlock Block, int Row)? diffRow = null;
        // Lines are numbered at the PR head, which is the diff's right side only when every iteration is shown.
        if (changed is not null && line is { } wanted && document.SelectedIterations.Count == 0)
        {
            foreach (var block in changed.Blocks)
            {
                for (var row = 0; row < block.Lines.Count && diffRow is null; row++)
                {
                    if (block.Lines[row].RightNumber == wanted + 1)
                        diffRow = (block, row);
                }
            }
        }

        var page = changed is not null && (line is null || diffRow is not null) ? changed
            : document.AllFiles?.FirstOrDefault(item => item.Path == file.Path && item.Blocks.Count == 0)
                ?? ReviewBrowserItem.ForFile(file.Path);
        _pendingReveal = page.Blocks.Count == 0 && line is { } reveal ? (file.Path, reveal) : null;
        document.ActivePage = page;
        UpdateReviewFiles();
        DisplayReviewPage(document);
        if (diffRow is { } target)
            Diff.RevealRow(target.Block, target.Row);
        else if (_pendingReveal is not null && document.FileContents.TryGetValue(file.Path, out var cached))
            ApplyPendingReveal(file.Path, cached);
        FocusPane(Panes.Document);
    }

    /// <summary>Centers the line a go-to asked for once the file it's in has loaded.</summary>
    private void ApplyPendingReveal(string path, SurfaceBlock block)
    {
        if (_pendingReveal is not { } reveal || reveal.Path != path)
            return;

        _pendingReveal = null;
        if (block is CodeBlock code)
            CenterSoon(code, reveal.Line);
    }

    /// <summary>A checkout file's editable buffer, or its text read-only when it can't be edited.</summary>
    private async Task<(SurfaceBlock Block, string? Notice)> LoadGoToBlockAsync(GoToFile file, CancellationToken cancellationToken)
    {
        try
        {
            var loaded = await LoadCheckoutFileAsync(file, cancellationToken);
            return (loaded.Block, loaded.Notice);
        }
        catch (InvalidDataException error)
        {
            var text = await LoadGoToTextAsync(file, cancellationToken);
            SurfaceBlock block = text.Contains('\0') ? new ProseBlock(file.Path, "Binary file.")
                : new CodeBlock(file.Path, text.ReplaceLineEndings("\n").TrimEnd('\n')) { LanguagePath = file.Path };
            return (block, $"{error.Message} It's open read-only.");
        }
    }

    private void CenterSoon(CodeBlock block, int line, DocumentSurface? surface = null)
    {
        var target = surface ?? Diff;
        target.CenterRow(block, line);
        Dispatcher.UIThread.Post(() =>
        {
            if (target.Blocks.Contains(block))
                target.CenterRow(block, line);
        }, DispatcherPriority.Loaded);
    }

    private sealed class GoToProvider(ReviewWindow window) : IGoToProvider
    {
        private readonly Dictionary<GoToSources, IReadOnlyList<GoToItem>> _items = [];
        private IReadOnlyList<GoToItem>? _documentSymbols;
        private bool _documentStarted;

        public event Action<GoToSources>? Changed;

        /// <summary>The target view the palette was opened in, whose leaving closes it.</summary>
        public TargetView? Target { get; } = window._target;

        public string? DocumentStatus { get; private set; }

        /// <summary>The list the palette was opened to choose from, such as references.</summary>
        public IReadOnlyList<GoToItem> Results { get; init; } = [];

        /// <summary>Symbols the checkouts' language servers found for the query, beside the indexed ones.</summary>
        public IReadOnlyList<GoToItem> ServerSymbols { get; private set; } = [];

        private string? _symbolQuery;
        private CancellationTokenSource? _symbolSearch;

        public void QueryChanged(string query, GoToSources sources)
        {
            if (!sources.HasFlag(GoToSources.Symbols) || query == _symbolQuery)
                return;
            _symbolQuery = query;
            _symbolSearch?.Cancel();
            _symbolSearch = null;
            // Typing pauses before the servers are asked, so each keystroke doesn't start a search.
            (window._symbolSearchDelay ??= window.Debounced(150, () => window._goTo?.SearchSymbols())).Restart();
        }

        private void SearchSymbols()
        {
            if (_symbolQuery is not { } query || _symbolSearch is not null)
                return;
            var search = _symbolSearch = CancellationTokenSource.CreateLinkedTokenSource(window._goToLifetime.Token);
            window.Track(SearchAsync());

            async Task SearchAsync()
            {
                IReadOnlyList<GoToItem> found;
                try
                {
                    found = await window.ServerSymbolsAsync(query, search.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (search.IsCancellationRequested || window._goTo != this)
                    return;
                ServerSymbols = found;
                Invalidate(GoToSources.Symbols);
            }
        }

        public IReadOnlyList<GoToItem> QueryItems(string query, GoToSources sources) => window.GoToReferenceItems(query, sources);

        public IReadOnlyList<GoToItem> Items(GoToSources source)
        {
            if (!_items.TryGetValue(source, out var items))
                _items[source] = items = window.GoToItems(source, this);
            return items;
        }

        public string? Status(GoToSources source) => window.GoToStatus(source, this);

        public void Invalidate(GoToSources source)
        {
            if (window._goTo != this)
                return;

            _items.Remove(source);
            Changed?.Invoke(source);
        }

        // The palette doesn't keep these tasks, so the window tracks the work they start.
        public Task<GoToPreview?> PreviewAsync(GoToItem item, CancellationToken cancellationToken) =>
            window.Tracked(window.GoToPreviewAsync(item, cancellationToken));

        public Task OpenAsync(GoToItem item, GoToPlacement placement) =>
            window.GoToOpenTask = window.Tracked(window.OpenGoToItemAsync(item, placement));

        public IReadOnlyList<GoToItem> DocumentSymbols()
        {
            if (_documentSymbols is { } done)
                return done;
            if (!_documentStarted)
            {
                _documentStarted = true;
                window.Track(LoadDocumentSymbolsAsync());
            }

            return [];
        }

        private async Task LoadDocumentSymbolsAsync()
        {
            if (window.CurrentGoToFile() is not { } file)
            {
                DocumentStatus = "Open a file to list its symbols.";
                _documentSymbols = [];
                return;
            }

            DocumentStatus = "Finding symbols…";
            try
            {
                var symbols = await window.DocumentSymbolsAsync(file, window._goToLifetime.Token);
                _documentSymbols = [.. symbols.Where(symbol => symbol.Kind != "namespace").Select(symbol =>
                    SymbolItem(GoToSources.DocumentSymbols, file, symbol, $"{symbol.Kind.Replace('_', ' ')}  :{symbol.Line + 1}"))];
                DocumentStatus = _documentSymbols.Count == 0 ? $"No symbols in {Path.GetFileName(file.Path)}." : null;
            }
            catch (OperationCanceledException) when (window._goToLifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException)
            {
                DocumentStatus = $"Couldn't find symbols: {OneLine(error.Message)}";
                _documentSymbols = [];
            }

            Invalidate(GoToSources.DocumentSymbols);
        }
    }
}
