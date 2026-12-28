using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using AgentReview.Core;
using AgentReview.Core.Language;
using AgentReview.Core.Search;
using AgentReview.Core.Text;
using AgentReview.Desktop.Editor;
using AgentReview.Desktop.Input;
using AgentReview.Desktop.Palette;

namespace AgentReview.Desktop;

/// <summary>
/// IDE services in the document pane, in three tiers: a trusted checkout's language server for everything it offers;
/// Roslyn's project-less workspace for C# a pull request shows without a checkout, which understands one file at a
/// time; and the file's syntax alone, through Roslyn for C# and Visual Basic and words and indentation otherwise.
/// Keys follow the user's Neovim configuration.
/// </summary>
public sealed partial class ReviewWindow
{
    private const string ReferencesLayer = "references";

    private static readonly StringComparer s_codePaths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Dictionary<string, IReadOnlyList<DiagnosticInfo>> _diagnostics = new(s_codePaths);
    private readonly HashSet<LanguageWorkspace> _boundWorkspaces = [];
    private readonly List<Jump> _jumps = [];
    private int _jumpIndex;
    private CancellationTokenSource? _codeRequest;
    // A target view's request ends with the view, so its late result can't reach the view that replaced it.
    private TargetView? _codeRequestTarget;
    private CancellationTokenSource? _passive;
    private Debounce? _highlightTimer;
    private Debounce? _outlineTimer;
    private Debounce? _diagnosticsTimer;
    private readonly HashSet<CodeBlock> _diagnosticsDue = [];
    private object? _highlightKey;
    private AssistKind _assistKind;
    private CompletionState? _completion;
    private Control? _signatureCard;
    private CancellationTokenSource? _signatureRequest;
    private string? _looseRoot;
    private LooseDocument? _looseDocument;

    private enum AssistKind
    {
        None,
        Hover,
        Completion,
        Signature,
        Diagnostics,
    }

    /// <summary>The file at the caret.</summary>
    /// <param name="Path">The file's path in its checkout or pull request.</param>
    /// <param name="Root">The checkout the file is in, when it's a checkout file.</param>
    /// <param name="FullPath">The file on disk, or <paramref name="Path"/> when it's only in a pull request.</param>
    /// <param name="Buffer">The file's editable buffer, when it has one.</param>
    private sealed record CodeTarget(CodeCaret Caret, string Path, string? Root, string FullPath, CodeBlock? Buffer, string? Repository)
    {
        /// <summary>The editor the caret is in, whose answers only apply while it's still the current one.</summary>
        public DocumentSurface? Surface { get; init; }
    }

    /// <summary>A language server session for a target, and the path it knows the file by.</summary>
    /// <param name="Loose">Whether this is Roslyn's project-less workspace, which knows only the one file.</param>
    private sealed record CodeSession(LanguageWorkspace Workspace, string Path, bool Loose);

    private sealed record LooseDocument(LanguageWorkspace Workspace, string Path, string Text);

    /// <summary>A place to jump back to.</summary>
    private sealed record Jump(GoToFile? File, SurfaceBlock Block, int Line, int Column);

    private sealed class CompletionState(CodeBlock buffer, CodeSession session, int start)
    {
        public CodeBlock Buffer { get; } = buffer;
        public CodeSession Session { get; } = session;

        /// <summary>Where the word being completed starts, which typing filters from.</summary>
        public int Start { get; } = start;

        public IReadOnlyList<CompletionEntry> Items { get; set; } = [];
        public bool IsIncomplete { get; set; }
        public string? RequestedFor { get; set; }

        /// <summary>Where the items were last asked for, which their edit ranges are relative to.</summary>
        public TextPoint RequestedAt { get; set; }

        /// <summary>Counts requests, so an older list arriving late doesn't replace a newer one.</summary>
        public int Requests { get; set; }
        public CompletionCard Card { get; } = new();
        public CancellationTokenSource Cancel { get; } = new();
    }

    private static void MapCodeKeys()
    {
        void Map(string keys, string description, Func<ReviewWindow, bool> run) =>
            KeyMap.Map<Control>("code", keys, description, (_, request) => WindowOf(request) is { } window && run(window));

        Map("K", "Hover information", window => window.ShowHover());
        Map("gd", "Go to definition", window => window.GoToCode("textDocument/definition", "definitions"));
        Map("<F12>", "Go to definition", window => window.GoToCode("textDocument/definition", "definitions"));
        Map("gD", "Go to declaration", window => window.GoToCode("textDocument/declaration", "declarations"));
        Map("gy", "Go to type definition", window => window.GoToCode("textDocument/typeDefinition", "type definitions"));
        Map("gi", "Go to implementations", window => window.GoToCode("textDocument/implementation", "implementations"));
        Map("<C-F12>", "Go to implementations", window => window.GoToCode("textDocument/implementation", "implementations"));
        Map("gr", "Find references", window => window.GoToCode("textDocument/references", "references"));
        Map("<S-F12>", "Find references", window => window.GoToCode("textDocument/references", "references"));
        Map("gO", "Document symbols", window => window.OpenGoTo(GoToSources.DocumentSymbols));
        Map(",r", "Rename symbol", window => window.Rename());
        Map("<F2>", "Rename symbol", window => window.Rename());
        Map("<C-.>", "Code actions", window => window.CodeActions());
        Map(",d", "Diagnostics", window => window.ListDiagnostics());
        Map("]d", "Next diagnostic", window => window.MoveToDiagnostic(1));
        Map("[d", "Previous diagnostic", window => window.MoveToDiagnostic(-1));
        Map("<C-w>d", "Line diagnostics", window => window.ShowLineDiagnostics());
        Map(",h", "Jump back", window => window.JumpBy(-1));
        Map("<C-o>", "Jump back", window => window.JumpBy(-1));
        Map(",l", "Jump forward", window => window.JumpBy(1));
        Map("<C-i>", "Jump forward", window => window.JumpBy(1));
        MapAnnotationKeys();
    }

    private void InitializeCodeServices()
    {
        AttachCodeServices(Diff);
        Closed += (_, _) =>
        {
            _codeRequest?.Cancel();
            _passive?.Cancel();
            _typeFormatting?.Cancel();
            foreach (var request in _annotationRequests.Values)
                request.Cancel();
            EndSnippet();
            UntrackAnnotations();
            if (_looseRoot is { } root)
            {
                try
                {
                    Directory.Delete(root);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Another window may still be using it; the system cleans its temporary folder.
                }
            }
        };
    }

    /// <summary>Gives an editor surface IDE services, which act on it while it's <see cref="ActiveEditor"/>.</summary>
    private void AttachCodeServices(DocumentSurface surface)
    {
        surface.KeyFilter = CodeKey;
        surface.FormatRequested = FormatLines;
        surface.TypingText = SnippetTextTyped;
        surface.CaretMoved += () =>
        {
            if (surface == ActiveEditor)
                CaretMovedInCode();
        };
        surface.InsertKeyHandled += key =>
        {
            if (surface == ActiveEditor)
                InsertKeyInCode(key);
        };
        surface.BlocksChanged += () => Dispatcher.UIThread.Post(ShownCodeChanged, DispatcherPriority.Background);
        surface.CodeEdited += code =>
        {
            BufferEdited(code, except: surface);
            _diagnosticsDue.Add(code);
            Restart(ref _diagnosticsTimer, 600, PullDueDiagnostics);
            Restart(ref _outlineTimer, 400, UpdateOutline);
            AnnotateSoon(code);
        };
    }

    private void Restart(ref Debounce? timer, int milliseconds, Action tick)
    {
        timer ??= Debounced(milliseconds, () =>
        {
            if (!_closed)
                tick();
        });
        timer.Restart();
    }

    // ---- What the caret is on ----

    private CodeTarget? CodeTargetAtCaret()
    {
        if (ActiveEditor.CaretInCode() is not { } caret)
            return null;
        if (caret.File is { File: { } local } buffer)
            return new(caret, local.Path.Replace('\\', '/'), local.Root, local.FullPath, buffer, _shownReview?.Workspace?.RepositoryIdentity) { Surface = ActiveEditor };
        var path = caret.Block switch
        {
            DiffBlock diff => ReviewDiffPaths.SidePath(diff, right: true),
            CodeBlock code => code.LanguagePath,
            _ => null,
        };
        return path is null ? null : new(caret, path, null, path, null, _shownReview?.Workspace?.RepositoryIdentity) { Surface = ActiveEditor };
    }

    private bool StillAt(CodeTarget target) => (target.Surface is null || target.Surface == ActiveEditor)
        && ActiveEditor.CaretInCode() is { } now && ReferenceEquals(now.Block, target.Caret.Block)
        && now.Line == target.Caret.Line && now.Column == target.Caret.Column;

    private static TextPoint At(CodeTarget target) => new(target.Caret.Line, target.Caret.Column);

    /// <summary>The text of a shown file: its buffer, or for a diff without one, its right side with unshown lines blank.</summary>
    private static string ShownText(SurfaceBlock block)
    {
        switch (block)
        {
            case CodeBlock code:
                return code.Document.Text;
            case DiffBlock { File: { } file }:
                return file.Document.Text;
            case DiffBlock diff:
                var lines = new List<string>();
                foreach (var row in diff.Lines)
                {
                    if (row.RightNumber is not { } number || number < 1)
                        continue;
                    while (lines.Count < number)
                        lines.Add("");
                    lines[number - 1] = row.Right;
                }

                return string.Join('\n', lines);
            default:
                return "";
        }
    }

    private static bool HasGaps(DiffBlock diff)
    {
        var expected = 1;
        foreach (var row in diff.Lines)
        {
            if (row.RightNumber is not { } number || number < 1)
                continue;
            if (number > expected)
                return true;
            expected = Math.Max(expected, number + 1);
        }

        return false;
    }

    private static string LineText(SurfaceBlock block, int line)
    {
        switch (block)
        {
            case CodeBlock code:
                return line < code.RowCount ? code.GetRow(line) : "";
            case DiffBlock { File: { } file }:
                return line < file.RowCount ? file.GetRow(line) : "";
            case DiffBlock diff:
                return diff.Lines.FirstOrDefault(row => row.RightNumber == line + 1)?.Right ?? "";
            default:
                return "";
        }
    }

    private static string? BlockPath(SurfaceBlock block) => block switch
    {
        DiffBlock { File.File: { } file } => file.Path,
        DiffBlock diff => ReviewDiffPaths.SidePath(diff, right: true),
        CodeBlock { File: { } file } => file.Path,
        CodeBlock code => code.LanguagePath,
        _ => null,
    };

    private static string? WordAtCaret(CodeTarget target) =>
        LineText(target.Caret.Block, target.Caret.Line) is var line && CodeOutlines.WordAt(line, target.Caret.Column) is { } word
            ? line.Substring(word.Start, word.Length) : null;

    /// <summary>Whether the surface can put the caret on a line of the file a block shows.</summary>
    private bool Shows(SurfaceBlock block, int line) => ActiveEditor.Blocks.Contains(block) && block switch
    {
        CodeBlock code => line < code.RowCount,
        DiffBlock diff when ReferenceEquals(diff, ActiveEditor.EditableDiff) => true,
        DiffBlock diff => diff.Lines.Any(row => row.RightNumber == line + 1),
        _ => false,
    };

    // ---- Language server sessions ----

    /// <summary>
    /// The language server session for a target, or null when none serves it. Commands the user asks for may ask to
    /// trust a checkout, or start the project-less workspace for a pull request's C#; passive features never do.
    /// </summary>
    private async Task<CodeSession?> SessionAsync(CodeTarget target, bool ask, CancellationToken token)
    {
        if (LanguageServerDefinition.For(target.Path) is null)
            return null;
        if (target is { Root: { } root, Buffer: not null })
        {
            if (!_languages.IsTrusted(root) && (!ask || !await ConfirmTrustAsync(root)))
                return null;
            return await _languages.WorkspaceAsync(root, target.FullPath, token) is { } workspace
                ? Bind(new(workspace, target.FullPath, Loose: false)) : null;
        }

        if (!ask && (_looseDocument is not { } open || !s_codePaths.Equals(open.Path, LoosePath(target.Path))))
            return null;
        return await LooseSessionAsync(target, token);
    }

    private CodeSession Bind(CodeSession session)
    {
        var workspace = session.Workspace;
        if (_boundWorkspaces.Add(workspace))
        {
            workspace.ApplyEdit = changes => Dispatcher.UIThread.InvokeAsync(() => Tracked(ApplyChangesAsync(changes, session)));
            workspace.Notification += (method, parameters) =>
            {
                if (method == "workspace/inlayHint/refresh")
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!_closed)
                            AnnotateShown();
                    });
                    return;
                }

                if (method != "textDocument/publishDiagnostics")
                    return;
                var (path, version, diagnostics) = LanguageFeatures.ParsePublishedDiagnostics(parameters);
                if (path is not null)
                    Dispatcher.UIThread.Post(() =>
                    {
                        // Diagnostics for an older version of a buffer would mark the wrong text.
                        if (version is null || workspace.VersionOf(path) is not { } current || current == version)
                            SetDiagnostics(path, diagnostics);
                    });
            };
            if (!session.Loose && !workspace.Ready.IsCompleted)
                Track(RefreshWhenLoadedAsync(workspace));
        }

        return session;
    }

    private async Task RefreshWhenLoadedAsync(LanguageWorkspace workspace)
    {
        try
        {
            await workspace.Ready;
        }
        // Closing the window stops its servers before they finish loading; any other disconnect is a failure.
        catch (EndOfStreamException) when (_closed)
        {
            return;
        }

        foreach (var buffer in ShownBuffers())
            _diagnosticsDue.Add(buffer);
        PullDueDiagnostics();
        AnnotateShown();
    }

    private async Task<bool> ConfirmTrustAsync(string root)
    {
        var choice = await Prompt.SelectAsync(
            $"Start the language server for {root}? It loads the checkout's projects, which can run their build logic.",
            ["Trust this checkout", "Not now"], FocusRestorer());
        if (choice != 0)
            return false;
        _languages.Trust(root);
        if (_shownReview is { CanEnableRoslyn: true } document && s_codePaths.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(document.Diff!.Worktree!)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))))
        {
            document.EnableRoslyn = true;
            UpdateHeaderControls();
            HighlightSemantically(document);
        }

        return true;
    }

    private string LoosePath(string path)
    {
        _looseRoot ??= Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "AgentReview",
            $"loose-{Environment.ProcessId}-{GetHashCode():x}")).FullName;
        return Path.GetFullPath(Path.Combine(_looseRoot, Path.IsPathRooted(path) ? Path.GetFileName(path) : path));
    }

    /// <summary>
    /// Opens a pull request's file in Roslyn's project-less workspace, under an empty folder so nothing is loaded or
    /// built. It resolves names declared in the file, but not the framework or the rest of the repository.
    /// </summary>
    private async Task<CodeSession?> LooseSessionAsync(CodeTarget target, CancellationToken token)
    {
        // The server must see the revision on screen, which may be an older iteration than the pull request's head.
        var text = ShownText(target.Caret.Block);
        if (target.Caret.Block is DiffBlock { File: null } diff && HasGaps(diff) && _shownReview?.Workspace is { } review)
        {
            // Only changed lines are shown; the head has the rest if it's the revision on screen.
            var head = await LoadGoToTextAsync(new GoToFile(null, target.Path, review.RepositoryIdentity), token);
            token.ThrowIfCancellationRequested();
            var headLines = head.Split('\n');
            if (diff.Lines.All(row => row.RightNumber is not { } number || number < 1
                || number <= headLines.Length && headLines[number - 1].TrimEnd('\r') == row.Right))
                text = head;
        }

        var path = LoosePath(target.Path);
        _languages.Trust(_looseRoot!);
        var workspace = await _languages.WorkspaceAsync(_looseRoot!, path, token);
        token.ThrowIfCancellationRequested();
        if (workspace is null)
            return null;
        if (_looseDocument is { } open && (!ReferenceEquals(open.Workspace, workspace) || !s_codePaths.Equals(open.Path, path)))
            open.Workspace.Close(open.Path);
        if (_looseDocument is not { } same || !ReferenceEquals(same.Workspace, workspace) || !s_codePaths.Equals(same.Path, path)
            || same.Text != text)
            workspace.Open(path, LanguageServerDefinition.For(path)!.LanguageId, new TextSnapshot(text));
        _looseDocument = new(workspace, path, text);
        return Bind(new(workspace, path, Loose: true));
    }

    private static string NoServer(CodeTarget target) => LanguageServerDefinition.For(target.Path) is null
        ? $"No language server serves {Path.GetFileName(target.Path)}."
        : $"The language server isn't running for {Path.GetFileName(target.Path)}.";

    /// <summary>Runs a command the user asked for, in place of any earlier one, reporting failures in the status bar.</summary>
    private async Task RunCodeAsync(string what, Func<CancellationToken, Task> run)
    {
        _codeRequest?.Cancel();
        var request = _codeRequest = CancellationTokenSource.CreateLinkedTokenSource(_goToLifetime.Token);
        _codeRequestTarget = _target;
        try
        {
            await run(request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is CommandException or IOException or InvalidDataException or JsonException
            or ObjectDisposedException or UnauthorizedAccessException)
        {
            if (!request.IsCancellationRequested)
                Status.Text = $"Couldn't {what}: {OneLine(error.Message)}";
        }
        finally
        {
            Release(ref _codeRequest, request);
        }
    }

    /// <summary>Disposes a finished request's source, forgetting it unless a newer request has replaced it.</summary>
    private static void Release(ref CancellationTokenSource? field, CancellationTokenSource source)
    {
        if (ReferenceEquals(field, source))
            field = null;
        source.Dispose();
    }

    private void NoteLoading(CodeSession session)
    {
        if (!session.Loose && !session.Workspace.Ready.IsCompleted)
            Status.Text = "The language server is still loading the checkout, so results may be incomplete.";
        else if (session.Loose)
            Status.Text = "Without a checkout, only names declared in this file are understood.";
    }

    // ---- Hover ----

    private bool ShowHover()
    {
        if (CodeTargetAtCaret() is not { } target)
            return false;
        Track(RunCodeAsync("show hover information", async token =>
        {
            if (await SessionAsync(target, ask: true, token) is not { } session)
            {
                Status.Text = NoServer(target);
                return;
            }

            var hover = await LanguageFeatures.HoverAsync(session.Workspace, session.Path, At(target), token);
            if (!StillAt(target))
                return;
            if (hover is null)
            {
                Status.Text = "No information here.";
                return;
            }

            ShowAssist(AssistKind.Hover, CodeAssistCards.Hover(hover.Markdown));
        }));
        return true;
    }

    private void ShowAssist(AssistKind kind, Control? card)
    {
        _assistKind = card is null ? AssistKind.None : kind;
        ActiveEditor.ShowAssist(card);
    }

    /// <summary>
    /// Leaves the current editor for another: what was in progress in it (completion, a snippet, a card, Insert mode)
    /// ends there, since it belongs to that editor's caret.
    /// </summary>
    private void LeaveEditor()
    {
        CloseCompletion();
        CloseSignature();
        EndSnippet(sync: true);
        ShowAssist(AssistKind.None, null);
        // Editors share buffers, so one still inserting would fold the other's edits into its undo step.
        ActiveEditor.StopInserting();
    }

    private void CloseAssist(params AssistKind[] kinds)
    {
        if (kinds.Contains(_assistKind))
            ShowAssist(AssistKind.None, null);
    }

    // ---- Go to ----

    private bool GoToCode(string method, string what)
    {
        if (CodeTargetAtCaret() is not { } target)
            return false;
        Track(RunCodeAsync($"find {what}", token => LocationsAsync(target, method, what, token)));
        return true;
    }

    private async Task LocationsAsync(CodeTarget target, string method, string what, CancellationToken token)
    {
        if (await SessionAsync(target, ask: true, token) is not { } session)
        {
            await SyntaxLocationsAsync(target, method, what, token);
            return;
        }

        var provider = method switch
        {
            "textDocument/definition" => "definitionProvider",
            "textDocument/declaration" => "declarationProvider",
            "textDocument/typeDefinition" => "typeDefinitionProvider",
            "textDocument/implementation" => "implementationProvider",
            _ => "referencesProvider",
        };
        if (!LanguageFeatures.Supports(session.Workspace, provider))
        {
            Status.Text = $"The language server can't find {what}.";
            return;
        }

        Status.Text = $"Finding {what}…";
        var locations = await LanguageFeatures.LocationsAsync(session.Workspace, session.Path, At(target), method, token);
        if (session.Loose)
            locations = [.. locations.Where(location => location.Path is { } path && s_codePaths.Equals(path, session.Path))];
        if (!StillAt(target))
            return;
        Status.Text = "";
        NoteLoading(session);
        await ShowLocationsAsync(target, session, locations, what, token);
    }

    /// <summary>
    /// Without a language server, definitions are the declarations of the name under the caret in this file, and
    /// references are its other uses here.
    /// </summary>
    private async Task SyntaxLocationsAsync(CodeTarget target, string method, string what, CancellationToken token)
    {
        if (WordAtCaret(target) is not { } word)
        {
            Status.Text = "There's no name under the cursor.";
            return;
        }

        var text = ShownText(target.Caret.Block);
        List<CodeLocation> locations;
        if (method == "textDocument/references")
        {
            var found = await Task.Run(() => CodeOutlines.Occurrences(target.Path, text, word, token), token);
            locations = [.. found.OrderBy(line => line.Key).SelectMany(line => line.Value.Select(span =>
                new CodeLocation(target.FullPath, "", new(new(line.Key, span.Start), new(line.Key, span.Start + span.Length)))))];
        }
        else if (method is "textDocument/definition" or "textDocument/declaration")
        {
            var outline = await Task.Run(() => CodeOutlines.Analyze(target.Path, text, token), token);
            var declared = outline.Symbols.Where(symbol => symbol.Name == word).ToList();
            // A local declared above the caret is the likeliest; otherwise the file's first declaration of the name.
            var best = declared.LastOrDefault(symbol => symbol.Line <= target.Caret.Line) ?? declared.FirstOrDefault();
            locations = best is null ? [] : [new(target.FullPath, "", new(new(best.Line, best.Column), new(best.Line, best.Column + word.Length)))];
        }
        else
        {
            Status.Text = $"Finding {what} needs a language server. {NoServer(target)}";
            return;
        }

        if (!StillAt(target))
            return;
        Status.Text = locations.Count == 0 ? $"No {what} of {word} in this file." : $"{NoServer(target)} Showing matches in this file.";
        if (locations.Count > 0)
            await ShowLocationsAsync(target, null, locations, what, token);
    }

    private async Task ShowLocationsAsync(CodeTarget target, CodeSession? session, IReadOnlyList<CodeLocation> locations,
        string what, CancellationToken token)
    {
        if (locations.Count == 0)
        {
            Status.Text = $"No {what} found.";
            return;
        }

        if (locations.Count == 1)
        {
            await GoToLocationAsync(target, session, locations[0]);
            return;
        }

        var items = await ResultItemsAsync(target, session, [.. locations.Select(location => (location, (string?)null))], token);
        if (token.IsCancellationRequested || !StillAt(target))
            return;
        var word = WordAtCaret(target);
        OpenResults(items, word is null ? $"{items.Count} {what}" : $"{items.Count} {what} of {word}");
    }

    /// <summary>The palette's entries for places in files, each with its line's code, and the name of what's there if given.</summary>
    private async Task<List<GoToItem>> ResultItemsAsync(CodeTarget target, CodeSession? session,
        IReadOnlyList<(CodeLocation Location, string? Name)> entries, CancellationToken token)
    {
        var files = entries.Select(entry => (entry.Location, entry.Name, File: FileFor(entry.Location.Path, session, target)))
            .Where(entry => entry.File is not null).ToList();
        var texts = new Dictionary<GoToFile, string?>();
        foreach (var file in files.Select(entry => entry.File!).Distinct())
        {
            try
            {
                texts[file] = file.Root is null || target.Root is not null && s_codePaths.Equals(Path.Combine(file.Root, file.Path), target.FullPath)
                    ? ShownText(target.Caret.Block) : await LoadGoToTextAsync(file, token);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CommandException)
            {
                texts[file] = null;
            }
        }

        var icon = new GoToIcon("Blue", Glyph: "›");
        var folders = files.Select(entry => Path.GetDirectoryName(entry.File!.Path)).Distinct().Count();
        return [.. files.Select(entry =>
        {
            var (location, file) = (entry.Location, entry.File!);
            var line = location.Range.Start.Line;
            var code = texts[file] is { } text ? NthLine(text, line).Trim() : "";
            var place = $"{Path.GetFileName(file.Path)}:{line + 1}";
            return new GoToItem(GoToSources.Results, entry.Name is { } name ? $"{name}  {place}  {code}" : $"{place}  {code}",
                folders > 1 ? Path.GetDirectoryName(file.Path)?.Replace('\\', '/') ?? "" : "",
                new GoToLocation(file, line, location.Range.Start.Character), icon);
        })];
    }

    private static string NthLine(string text, int line)
    {
        var index = 0;
        foreach (var span in text.AsSpan().EnumerateLines())
        {
            if (index++ == line)
                return span.ToString();
        }

        return "";
    }

    private void OpenResults(IReadOnlyList<GoToItem> items, string title)
    {
        var focused = FocusManager?.GetFocusedElement() as Control;
        _goTo = new GoToProvider(this) { Results = items };
        GoTo.Open(_goTo, GoToSources.Results, () =>
        {
            if (focused is not { IsEffectivelyVisible: true } || !focused.Focus(NavigationMethod.Directional))
                FocusPane(Panes.Document);
        }, title);
    }

    /// <summary>The palette's description of a file a location is in, or null when it can't be opened.</summary>
    private GoToFile? FileFor(string? full, CodeSession? session, CodeTarget? target)
    {
        if (full is null)
            return null;
        // A pull request's file without a checkout is known only as itself.
        if (target is { Root: null } && session is null or { Loose: true })
            return s_codePaths.Equals(full, session?.Path ?? target.FullPath) ? new GoToFile(null, target.Path, target.Repository) : null;

        var roots = GoToRoots().Select(root => (root.Root, root.Repository)).ToList();
        if (_shownReview?.Diff?.Worktree is { } worktree)
            roots.Add((worktree, _shownReview.Workspace?.RepositoryIdentity));
        if (target?.Root is { } own)
            roots.Insert(0, (own, target.Repository));
        foreach (var (root, repository) in roots)
        {
            var relative = Path.GetRelativePath(root, full);
            if (!Path.IsPathRooted(relative) && !relative.StartsWith("..", StringComparison.Ordinal))
                return new GoToFile(root, relative.Replace('\\', '/'), repository);
        }

        // Outside every checkout, such as source a language server decompiled, the file opens on its own.
        return Path.GetDirectoryName(full) is { } folder ? new GoToFile(folder, Path.GetFileName(full), null) : null;
    }

    private async Task GoToLocationAsync(CodeTarget target, CodeSession? session, CodeLocation location)
    {
        var (line, column) = (location.Range.Start.Line, location.Range.Start.Character);
        var same = location.Path is { } path && s_codePaths.Equals(path, session?.Path ?? target.FullPath);
        if (same && Shows(target.Caret.Block, line))
        {
            PushJump();
            ActiveEditor.MoveCaretTo(target.Caret.Block, line, column);
            return;
        }

        if (FileFor(location.Path, session, target) is not { } file)
        {
            Status.Text = session is { Loose: true }
                ? "That's in another file; check the pull request out to go to it."
                : $"Can't open {location.Path ?? location.Uri}.";
            return;
        }

        PushJump();
        await OpenLocationAsync(new GoToLocation(file, line, column));
    }

    private async Task OpenLocationAsync(GoToLocation location)
    {
        if (location.File.Root is null)
        {
            OpenReviewFile(location.File, location.Line);
            return;
        }

        await OpenGoToFileAsync(location.File, location.Line);
        if (CurrentGoToFile() == location.File)
            ActiveEditor.MoveCaretToLine(location.Line, location.Column);
    }

    // ---- Jump list ----

    private Jump? CurrentJump() => ActiveEditor.CaretInCode() is { } caret ? new(CurrentGoToFile(), caret.Block, caret.Line, caret.Column) : null;

    /// <summary>Remembers where the caret is before a jump, as Vim's jump list does.</summary>
    private void PushJump()
    {
        if (CurrentJump() is not { } here)
            return;
        _jumps.RemoveRange(_jumpIndex, _jumps.Count - _jumpIndex);
        if (_jumps.Count == 0 || _jumps[^1] != here)
            _jumps.Add(here);
        if (_jumps.Count > 100)
            _jumps.RemoveAt(0);
        _jumpIndex = _jumps.Count;
    }

    private bool JumpBy(int delta)
    {
        if (delta < 0)
        {
            if (_jumpIndex == 0)
            {
                Status.Text = "No earlier jumps.";
                return true;
            }

            // Going back from the newest place keeps it, so jumping forward returns to it.
            if (_jumpIndex == _jumps.Count && CurrentJump() is { } here)
                _jumps.Add(here);
            _jumpIndex--;
        }
        else
        {
            if (_jumpIndex + 1 >= _jumps.Count)
            {
                Status.Text = "No later jumps.";
                return true;
            }

            _jumpIndex++;
        }

        var jump = _jumps[_jumpIndex];
        if (ActiveEditor.Blocks.Contains(jump.Block))
            ActiveEditor.MoveCaretTo(jump.Block, jump.Line, jump.Column);
        else if (jump.File is { } file)
            Track(OpenLocationAsync(new GoToLocation(file, jump.Line, jump.Column)));
        else
            Status.Text = "That place isn't open anymore.";
        return true;
    }

    // ---- Symbols ----

    /// <summary>
    /// A file's symbols: from its checkout's language server when it's trusted, else from its syntax, through Roslyn
    /// for C# and Visual Basic and Tree-sitter or declaration keywords otherwise.
    /// </summary>
    private async Task<IReadOnlyList<CodeSymbol>> DocumentSymbolsAsync(GoToFile file, CancellationToken token)
    {
        var (root, full) = (file.Root, file.Root is { } own ? CheckoutPaths.Resolve(own, file.Path) : null);
        if (root is null && CodeTargetAtCaret() is { Root: { } checkout, Buffer: not null } target && target.Path == file.Path)
            (root, full) = (checkout, target.FullPath);
        if (root is not null && full is not null && LanguageServerDefinition.For(full) is not null && _languages.IsTrusted(root))
        {
            try
            {
                if (await _languages.WorkspaceAsync(root, full, token) is { } workspace
                    && LanguageFeatures.Supports(workspace, "documentSymbolProvider"))
                {
                    var symbols = await LanguageFeatures.DocumentSymbolsAsync(workspace, full, token);
                    if (symbols.Count > 0)
                    {
                        var flat = new List<CodeSymbol>();
                        Flatten(symbols);
                        return flat;

                        void Flatten(IEnumerable<DocumentSymbolInfo> level)
                        {
                            foreach (var symbol in level)
                            {
                                flat.Add(new(symbol.Name, SymbolKind(symbol.Kind), file.Path, symbol.SelectionRange.Start.Line));
                                Flatten(symbol.Children);
                            }
                        }
                    }
                }
            }
            catch (Exception error) when (error is CommandException or IOException or InvalidDataException or JsonException)
            {
                // The file's syntax lists its symbols instead.
            }
        }

        var text = await LoadGoToTextAsync(file, token);
        if (CodeOutlines.HasSyntax(file.Path) || !CodeSymbols.Supports(file.Path))
        {
            var outline = await Task.Run(() => CodeOutlines.Analyze(file.Path, text, token), token);
            return [.. outline.Symbols.Where(symbol => symbol.Kind is not ("variable" or "parameter" or "type_parameter"))
                .Select(symbol => new CodeSymbol(symbol.Name, symbol.Kind, file.Path, symbol.Line))];
        }

        return await CodeSymbols.ForTextAsync(file.Path, text, token);
    }

    /// <summary>LSP's <c>SymbolKind</c> as the palette's kind names.</summary>
    private static string SymbolKind(int kind) => kind switch
    {
        2 or 3 or 4 => "namespace",
        5 => "class",
        6 or 12 => "method",
        7 => "property",
        8 or 14 => "field",
        9 => "constructor",
        10 => "enum",
        11 => "interface",
        13 => "variable",
        22 => "enum_member",
        23 => "struct",
        24 => "event",
        26 => "type_parameter",
        _ => "symbol",
    };

    /// <summary>Workspace symbols from the language servers of the workspace's trusted checkouts.</summary>
    private async Task<IReadOnlyList<GoToItem>> ServerSymbolsAsync(string query, CancellationToken token)
    {
        query = query.Trim();
        if (query.Length == 0)
            return [];
        var items = new List<GoToItem>();
        var roots = GoToRoots();
        foreach (var (root, label, repository) in roots)
        {
            if (!_languages.IsTrusted(root))
                continue;
            try
            {
                if (await _languages.WorkspaceAsync(root, Path.Combine(root, "_.cs"), token) is not { } workspace
                    || !LanguageFeatures.Supports(workspace, "workspaceSymbolProvider"))
                    continue;
                foreach (var symbol in await LanguageFeatures.WorkspaceSymbolsAsync(workspace, query, token))
                {
                    if (symbol.Location.Path is not { } full || Path.GetRelativePath(root, full) is var relative
                        && (Path.IsPathRooted(relative) || relative.StartsWith("..", StringComparison.Ordinal)))
                        continue;
                    relative = relative.Replace('\\', '/');
                    var line = symbol.Location.Range.Start.Line;
                    items.Add(SymbolItem(GoToSources.Symbols, new GoToFile(root, relative, repository),
                        new CodeSymbol(symbol.Name, SymbolKind(symbol.Kind), relative, line),
                        $"{(roots.Count > 1 ? label + "/" : "")}{relative}:{line + 1}"));
                }
            }
            catch (Exception error) when (error is CommandException or IOException or InvalidDataException or JsonException)
            {
                // The index still finds what it has.
            }
        }

        return items;
    }

    /// <summary>The indexed symbols, and the language servers' others; a symbol both found is listed once.</summary>
    private static IReadOnlyList<GoToItem> MergeSymbols(IReadOnlyList<GoToItem> indexed, IReadOnlyList<GoToItem> served)
    {
        if (served.Count == 0)
            return indexed;
        var known = indexed.Select(item => item.Target).OfType<GoToSymbol>()
            .Select(symbol => (symbol.File.Root, symbol.File.Path, symbol.Symbol.Line)).ToHashSet();
        return [.. indexed, .. served.Where(item => item.Target is not GoToSymbol symbol
            || !known.Contains((symbol.File.Root, symbol.File.Path, symbol.Symbol.Line)))];
    }

    // ---- Rename ----

    private bool Rename()
    {
        if (CodeTargetAtCaret() is not { } target)
            return false;
        Track(RunCodeAsync("rename", async token =>
        {
            var session = await SessionAsync(target, ask: true, token);
            if (session is null || session.Loose)
            {
                Status.Text = session is null ? NoServer(target) : "Renaming needs a checkout.";
                return;
            }

            if (!LanguageFeatures.Supports(session.Workspace, "renameProvider"))
            {
                Status.Text = "The language server can't rename.";
                return;
            }

            if (await LanguageFeatures.PrepareRenameAsync(session.Workspace, session.Path, At(target), token) is not { } prepared)
            {
                Status.Text = "Nothing here can be renamed.";
                return;
            }

            if (!StillAt(target))
                return;
            var name = prepared.Placeholder ?? (prepared.Range.Start.Line == prepared.Range.End.Line
                && prepared.Range.End.Character > prepared.Range.Start.Character
                ? LineText(target.Caret.Block, prepared.Range.Start.Line) is var line && prepared.Range.End.Character <= line.Length
                    ? line[prepared.Range.Start.Character..prepared.Range.End.Character] : null
                : null) ?? WordAtCaret(target) ?? "";
            var box = new TextBox { Text = name, FontFamily = CodeAssistCards.CodeFont, AcceptsReturn = false };
            Avalonia.Automation.AutomationProperties.SetName(box, "New name");
            box.KeyDown += (_, args) =>
            {
                if (args.Key != Key.Enter)
                    return;
                args.Handled = true;
                var newName = box.Text?.Trim() ?? "";
                Prompt.Close();
                if (newName.Length > 0 && newName != name)
                    Track(RunCodeAsync("rename", next => RenameAsync(session, target, newName, next)));
            };
            box.AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(box.SelectAll, DispatcherPriority.Loaded);
            Prompt.ShowContent($"Rename {name}", box, "Enter rename   Esc cancel", FocusRestorer());
        }));
        return true;
    }

    private async Task RenameAsync(CodeSession session, CodeTarget target, string newName, CancellationToken token)
    {
        Status.Text = $"Renaming to {newName}…";
        var before = OpenRevisions();
        var changes = await LanguageFeatures.RenameAsync(session.Workspace, session.Path, At(target), newName, token);
        if (await ApplyChangesAsync(changes, session, before) is { } failure)
        {
            Status.Text = $"Couldn't rename: {failure}";
            return;
        }

        var edits = changes.Files.Sum(file => file.Edits.Count);
        Status.Text = $"Renamed {edits} {(edits == 1 ? "occurrence" : "occurrences")} in {changes.Files.Count} {(changes.Files.Count == 1 ? "file" : "files")}"
            + (UnsavedFiles.Count() is > 1 and var unsaved ? $"; {unsaved} files have unsaved changes, and :wa saves them." : ".");
    }

    // ---- Edits ----

    /// <summary>
    /// Applies a language server's edits to the files' buffers, loading those that aren't open. Only files in the
    /// server's own checkout are edited, and every edit is checked before any is made, so a change is applied whole
    /// or not at all. Returns why it couldn't be applied, or null.
    /// </summary>
    /// <param name="before">
    /// Buffers' revisions when the request that produced the edits was made; a buffer changed since then refuses them,
    /// since they were computed against its older text.
    /// </param>
    private async Task<string?> ApplyChangesAsync(WorkspaceChanges changes, CodeSession session,
        IReadOnlyDictionary<CodeBlock, long>? before = null)
    {
        if (session.Loose && changes.Files.Count > 0)
            return "The pull request's files are read-only without a checkout.";
        var root = session.Workspace.Root;
        var loaded = new List<(string Path, CodeBlock Buffer, IReadOnlyList<TextChange> Edits)>();
        foreach (var (path, edits) in changes.Files)
        {
            if (edits.Count == 0)
                continue;
            var relative = Path.GetRelativePath(root, path);
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                return $"{path} is outside {root}.";
            if (await BufferForAsync(path) is not { IsEditable: true } buffer)
                return $"Can't edit {path}.";
            loaded.Add((path, buffer, edits));
        }

        // Nothing awaits from here on, so the buffers can't change between checking the edits and making them.
        var planned = new List<(CodeBlock Buffer, IReadOnlyList<(int Start, int End, string NewText)> Spans)>();
        foreach (var (path, buffer, edits) in loaded)
        {
            if (changes.Versions.TryGetValue(path, out var version) && session.Workspace.VersionOf(path) is { } current && current != version
                || before is not null && before.TryGetValue(buffer, out var revision) && buffer.Document.Revision != revision)
                return $"{Path.GetFileName(path)} changed while the language server was working. Try again.";
            try
            {
                planned.Add((buffer, LanguageFeatures.EditSpans(buffer.Document.Text, edits)));
            }
            catch (InvalidDataException error)
            {
                return error.Message;
            }
        }

        foreach (var (buffer, spans) in planned)
        {
            EditBuffer(buffer, document =>
            {
                for (var index = spans.Count - 1; index >= 0; index--)
                    document.Replace(spans[index].Start, spans[index].End - spans[index].Start, spans[index].NewText);
            });
            _diagnosticsDue.Add(buffer);
        }

        Restart(ref _diagnosticsTimer, 600, PullDueDiagnostics);
        UpdateFileTitles();
        return null;
    }

    private Dictionary<CodeBlock, long> OpenRevisions() =>
        _openFiles.Values.Concat(EditorSurfaces.Select(surface => surface.EditableFile)).OfType<CodeBlock>().Distinct()
            .ToDictionary(buffer => buffer, buffer => buffer.Document.Revision);

    private async Task<CodeBlock?> BufferForAsync(string full)
    {
        if (_openFiles.TryGetValue(full, out var open))
            return open;
        foreach (var root in GoToRoots().Select(root => root.Root).Concat(_shownReview?.Diff?.Worktree is { } worktree ? [worktree] : []))
        {
            var relative = Path.GetRelativePath(root, full);
            if (Path.IsPathRooted(relative) || relative.StartsWith("..", StringComparison.Ordinal))
                continue;
            try
            {
                return (await LoadCheckoutFileAsync(new GoToFile(root, relative, null), _goToLifetime.Token)).Block;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        return null;
    }

    // ---- Code actions ----

    private bool CodeActions()
    {
        if (CodeTargetAtCaret() is not { } target)
            return false;
        var selection = ActiveEditor.CodeSelection();
        Track(RunCodeAsync("list code actions", async token =>
        {
            if (await SessionAsync(target, ask: true, token) is not { } session)
            {
                Status.Text = NoServer(target);
                return;
            }

            if (!LanguageFeatures.Supports(session.Workspace, "codeActionProvider"))
            {
                Status.Text = "The language server has no code actions.";
                return;
            }

            var range = selection is { } selected
                ? new TextRange(new(selected.Start.Line, selected.Start.Column), new(selected.End.Line, selected.End.Column))
                : new TextRange(At(target), At(target));
            var diagnostics = _diagnostics.GetValueOrDefault(session.Path) is { } known
                ? known.Where(diagnostic => diagnostic.Range.Start.Line <= range.End.Line && diagnostic.Range.End.Line >= range.Start.Line).ToList()
                : [];
            var before = OpenRevisions();
            var actions = await LanguageFeatures.CodeActionsAsync(session.Workspace, session.Path, range, diagnostics, token);
            await ChooseActionAsync(session, [.. actions.Where(action => action.Disabled is null)], "Code actions", before, token);
        }));
        return true;
    }

    private async Task ChooseActionAsync(CodeSession session, IReadOnlyList<CodeActionInfo> actions, string title,
        IReadOnlyDictionary<CodeBlock, long> before, CancellationToken token)
    {
        if (actions.Count == 0)
        {
            Status.Text = "No code actions here.";
            return;
        }

        var choice = await Prompt.SelectAsync(title,
            [.. actions.Select(action => action.IsPreferred ? $"★ {action.Title}" : action.Title)], FocusRestorer());
        if (choice is not { } index || token.IsCancellationRequested)
            return;
        var action = actions[index];
        if (LanguageFeatures.NestedActions(action) is { Count: > 0 } nested)
        {
            await ChooseActionAsync(session, nested, action.Title, before, token);
            return;
        }

        Status.Text = $"{action.Title}…";
        action = await LanguageFeatures.ResolveCodeActionAsync(session.Workspace, action, token);
        var command = LanguageFeatures.ActionCommand(action);
        // Client-side commands need editor UI this app doesn't have; refuse before the edit rather than half-apply.
        if (command is { } client && client.TryGetProperty("command", out var value)
            && value.GetString()?.StartsWith("roslyn.client.", StringComparison.Ordinal) == true)
        {
            Status.Text = $"{action.Title} needs an editor command that isn't supported.";
            return;
        }

        if (await ApplyChangesAsync(LanguageFeatures.ActionEdit(action), session, before) is { } failure)
        {
            Status.Text = $"Couldn't apply {action.Title}: {failure}";
            return;
        }

        if (command is { } run)
        {
            try
            {
                await LanguageFeatures.ExecuteCommandAsync(session.Workspace, run, token);
            }
            catch (Exception error) when (error is CommandException or IOException or JsonException)
            {
                Status.Text = $"{action.Title} changed the files, but its follow-up command failed: {OneLine(error.Message)}";
                return;
            }
        }

        Status.Text = action.Title;
    }

    // ---- Completion and signature help ----

    /// <summary>Keys the editor offers language services before Vim: an open completion menu's, and Insert mode's commands.</summary>
    private bool CodeKey(string key)
    {
        if (key == "<Esc>")
            CloseAssist(AssistKind.Hover, AssistKind.Diagnostics);
        if (_completion is { } completion)
        {
            switch (key)
            {
                case "<CR>" or "<Tab>" when completion.Card.Count > 0:
                    Track(AcceptCompletionAsync(completion));
                    return true;
                case "<Down>" or "<C-n>":
                    completion.Card.Move(1);
                    Track(ResolveSelectedAsync(completion));
                    return true;
                case "<Up>" or "<C-p>":
                    completion.Card.Move(-1);
                    Track(ResolveSelectedAsync(completion));
                    return true;
                case "<C-e>":
                    CloseCompletion();
                    return true;
                case "<Esc>" or "<C-c>":
                    CloseCompletion();
                    return false;
            }
        }

        if (SnippetKey(key))
            return true;
        if (!ActiveEditor.IsInsertMode)
            return false;
        return key switch
        {
            "<C-Space>" => StartCompletion(),
            "<C-.>" => CodeActions(),
            "<C-s>" => ShowSignatureHelp(null, explicitly: true),
            _ => false,
        };
    }

    private bool StartCompletion()
    {
        if (CodeTargetAtCaret() is not { Buffer: { } buffer } target || !ReferenceEquals(ActiveEditor.EditableFile, buffer))
            return false;
        Track(RunCodeAsync("complete", async token =>
        {
            if (await SessionAsync(target, ask: true, token) is not { } session)
            {
                Status.Text = NoServer(target);
                return;
            }

            if (!LanguageFeatures.Supports(session.Workspace, "completionProvider"))
            {
                Status.Text = "The language server doesn't complete.";
                return;
            }

            if (target.Surface != ActiveEditor)
                return;
            var document = buffer.Document;
            var offset = CaretOffset(document, target.Caret);
            var start = offset;
            while (start > 0 && IsWordCharacter(document.GetCharAt(start - 1)))
                start--;
            CloseCompletion();
            var completion = _completion = new CompletionState(buffer, session, start);
            await RequestCompletionAsync(completion);
        }));
        return true;
    }

    private static bool IsWordCharacter(char character) => char.IsLetterOrDigit(character) || character == '_';

    private static int CaretOffset(VersionedDocument document, CodeCaret caret)
    {
        var line = document.GetLineByNumber(Math.Clamp(caret.Line + 1, 1, document.LineCount));
        return line.Offset + Math.Clamp(caret.Column, 0, line.Length);
    }

    private static TextPoint PointOf(VersionedDocument document, int offset)
    {
        var line = document.GetLineByOffset(Math.Clamp(offset, 0, document.TextLength));
        return new(line.Number - 1, offset - line.Offset);
    }

    private static int OffsetOf(VersionedDocument document, TextPoint point)
    {
        var line = document.GetLineByNumber(Math.Clamp(point.Line + 1, 1, document.LineCount));
        return line.Offset + Math.Clamp(point.Character, 0, line.Length);
    }

    private async Task RequestCompletionAsync(CompletionState completion)
    {
        if (ActiveEditor.CaretInCode() is not { } caret || !ReferenceEquals(caret.File, completion.Buffer))
            return;
        var document = completion.Buffer.Document;
        var offset = CaretOffset(document, caret);
        var requestedFor = offset >= completion.Start ? document.GetText(completion.Start, offset - completion.Start) : "";
        completion.RequestedFor = requestedFor;
        var request = ++completion.Requests;
        try
        {
            var at = PointOf(document, offset);
            var result = await LanguageFeatures.CompletionAsync(completion.Session.Workspace, completion.Session.Path,
                at, null, completion.Cancel.Token);
            if (_completion != completion || request != completion.Requests)
                return;
            completion.RequestedAt = at;
            completion.Items = result.Items;
            completion.IsIncomplete = result.IsIncomplete;
            RefilterCompletion(request: false);
        }
        catch (Exception error) when (error is OperationCanceledException or CommandException or IOException or JsonException
            or InvalidDataException or ObjectDisposedException)
        {
            if (_completion == completion && error is not OperationCanceledException)
            {
                Status.Text = $"Couldn't complete: {OneLine(error.Message)}";
                CloseCompletion();
            }
        }
    }

    /// <summary>Filters the menu by what's been typed since it opened, closing it once the caret leaves the word.</summary>
    private void RefilterCompletion(bool request)
    {
        if (_completion is not { } completion)
            return;
        if (!ActiveEditor.IsInsertMode || ActiveEditor.CaretInCode() is not { } caret || !ReferenceEquals(caret.File, completion.Buffer))
        {
            CloseCompletion();
            return;
        }

        var document = completion.Buffer.Document;
        var offset = CaretOffset(document, caret);
        var typed = offset >= completion.Start ? document.GetText(completion.Start, offset - completion.Start) : null;
        if (typed is null || typed.Any(character => !IsWordCharacter(character)))
        {
            CloseCompletion();
            return;
        }

        // A server that sent only some items is asked again as the word grows.
        if (request && completion.IsIncomplete && typed != completion.RequestedFor)
            Track(RequestCompletionAsync(completion));
        var shown = LanguageFeatures.FilterCompletions(completion.Items, typed);
        if (shown.Count == 0)
        {
            if (completion.Items.Count > 0 && !completion.IsIncomplete)
                CloseCompletion();
            else
                CloseAssist(AssistKind.Completion);
            return;
        }

        completion.Card.SetItems(shown);
        ShowAssist(AssistKind.Completion, completion.Card);
    }

    private async Task ResolveSelectedAsync(CompletionState completion)
    {
        if (completion.Card.SelectedItem is not { } entry || entry.Documentation is not null || completion.Card.Resolved(entry) is not null)
            return;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(completion.Cancel.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var resolved = await LanguageFeatures.ResolveCompletionAsync(completion.Session.Workspace, entry, timeout.Token);
            if (_completion == completion)
                completion.Card.SetResolved(entry, resolved);
        }
        catch (Exception error) when (error is OperationCanceledException or CommandException or IOException or JsonException)
        {
            // The menu still shows the label and kind.
        }
    }

    private async Task AcceptCompletionAsync(CompletionState completion)
    {
        if (completion.Card.Accepted is not { } entry || ActiveEditor.CaretInCode() is not { } accepted
            || !ReferenceEquals(accepted.File, completion.Buffer))
            return;
        entry = completion.Card.Resolved(entry) ?? entry;
        var revision = completion.Buffer.Document.Revision;
        var acceptedAt = CaretOffset(completion.Buffer.Document, accepted);
        CloseCompletion();
        try
        {
            // Items such as unimported types gain their using directive when resolved.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            entry = await LanguageFeatures.ResolveCompletionAsync(completion.Session.Workspace, entry, timeout.Token);
        }
        catch (Exception error) when (error is OperationCanceledException or CommandException or IOException or JsonException)
        {
            // The item is inserted as it was listed.
        }

        // Typing or moving while the item resolved means the edit no longer fits where it was chosen.
        if (ActiveEditor.CaretInCode() is not { } caret || !ReferenceEquals(caret.File, completion.Buffer)
            || !ReferenceEquals(ActiveEditor.EditableFile, completion.Buffer) || completion.Buffer.Document.Revision != revision
            || CaretOffset(completion.Buffer.Document, caret) != acceptedAt)
            return;
        // Roslyn's larger edits are computed against the text as it is, with the item's own edit left out.
        if (entry.Command is { } complexCommand && LanguageFeatures.ParseComplexEdit(complexCommand) is { } complex)
        {
            ApplyComplexEdit(completion.Buffer, accepted.Block, complex);
            if (_signatureCard is not null)
                ShowAssist(AssistKind.Signature, _signatureCard);
            return;
        }

        var document = completion.Buffer.Document;
        var offset = acceptedAt;
        var start = Math.Min(entry.Edit is { } edit ? OffsetOf(document, edit.Range.Start) : completion.Start, offset);
        var end = offset;
        if (entry.Edit is { Range.End: var replaceEnd } && replaceEnd.Line == completion.RequestedAt.Line
            && replaceEnd.Character > completion.RequestedAt.Character)
        {
            // A replacing edit covers the rest of the word after the caret too; typing since the request moved it right.
            var line = document.GetLineByOffset(offset);
            var suffix = replaceEnd.Character - completion.RequestedAt.Character;
            while (suffix > 0 && end < line.Offset + line.Length && IsWordCharacter(document.GetCharAt(end)))
            {
                end++;
                suffix--;
            }
        }
        var text = entry.Edit?.NewText ?? entry.InsertText;
        var snippet = entry.IsSnippet ? Snippet.Parse(text) : null;
        if (snippet is not null)
            text = snippet.Text;
        IReadOnlyList<(int Start, int End, string NewText)> extra;
        try
        {
            extra = [.. LanguageFeatures.EditSpans(document.Text, entry.AdditionalEdits).Where(span => span.End <= start || span.Start >= end)];
        }
        catch (InvalidDataException)
        {
            extra = [];
        }

        var spans = extra.Append((start, end, text)).OrderByDescending(span => span.Item1).ToList();
        var insertedAt = start + extra.Where(span => span.End <= start).Sum(span => span.NewText.Length - (span.End - span.Start));
        var caretAfter = insertedAt + (snippet?.Stops[0].Start ?? text.Length);
        ActiveEditor.EditFile(completion.Buffer, buffer =>
        {
            foreach (var (from, to, newText) in spans)
                buffer.Replace(from, to - from, newText);
        }, caretAfter);
        if (snippet is not null)
            StartSnippet(completion.Buffer, accepted.Block, snippet, insertedAt);
        if (entry.Command is { } command)
            RunCompletionCommand(completion, command);
        if (_signatureCard is not null)
            ShowAssist(AssistKind.Signature, _signatureCard);
    }

    /// <summary>Runs what an accepted item asks for after it's inserted, unless only an editor could do it.</summary>
    private void RunCompletionCommand(CompletionState completion, JsonElement command)
    {
        if (command.TryGetProperty("command", out var name) && name.GetString() is { } id && !id.StartsWith("roslyn.client.", StringComparison.Ordinal))
            Track(RunCodeAsync("finish the completion", token => LanguageFeatures.ExecuteCommandAsync(completion.Session.Workspace, command, token)));
    }

    private void ApplyComplexEdit(CodeBlock buffer, SurfaceBlock block, ComplexCompletionEdit complex)
    {
        var document = buffer.Document;
        int start, end;
        try
        {
            (start, end, _) = LanguageFeatures.EditSpans(document.Text, [complex.Edit])[0];
        }
        catch (InvalidDataException)
        {
            return;
        }

        // Roslyn can send Windows line endings into a file that has none; the caret offset counts them.
        var text = complex.Edit.NewText;
        var caret = complex.CaretOffset >= 0 ? complex.CaretOffset : (int?)null;
        if (!document.Text.Contains('\r') && text.Contains('\r'))
        {
            if (caret is { } offset && offset > start)
                caret = offset - text.AsSpan(0, Math.Min(offset - start, text.Length)).Count('\r');
            text = text.Replace("\r", "");
        }

        var snippet = complex.IsSnippet ? Snippet.Parse(text) : null;
        if (snippet is not null)
            text = snippet.Text;
        ActiveEditor.EditFile(buffer, edited => edited.Replace(start, end - start, text),
            snippet is not null ? start + snippet.Stops[0].Start : caret ?? start + text.Length);
        if (snippet is not null)
            StartSnippet(buffer, block, snippet, start);
    }

    private void CloseCompletion()
    {
        if (_completion is not { } completion)
            return;
        _completion = null;
        completion.Cancel.Cancel();
        CloseAssist(AssistKind.Completion);
        if (_signatureCard is not null && ActiveEditor.IsInsertMode)
            ShowAssist(AssistKind.Signature, _signatureCard);
    }

    private void InsertKeyInCode(string key)
    {
        if ((key == "<CR>" ? "\n" : key.Length == 1 ? key : null) is { } typed)
            FormatOnType(typed);
        if (_completion is not null)
            RefilterCompletion(request: true);
        if (_signatureCard is not null)
            ShowSignatureHelp(key.Length == 1 ? key : null, explicitly: false);
        else if (key is "(" or "," or "<")
            ShowSignatureHelp(key, explicitly: false);
    }

    /// <summary>
    /// Shows the signature of the call the caret is in, or updates the one shown. Typing a character the server says
    /// starts a call opens it, as Neovim's LSP client does.
    /// </summary>
    private bool ShowSignatureHelp(string? typed, bool explicitly)
    {
        if (CodeTargetAtCaret() is not { Buffer: not null } target)
            return false;
        _signatureRequest?.Cancel();
        var request = _signatureRequest = CancellationTokenSource.CreateLinkedTokenSource(_goToLifetime.Token);
        var retrigger = _signatureCard is not null;
        Track(SignatureAsync());
        return true;

        async Task SignatureAsync()
        {
            try
            {
                await ShowSignatureAsync();
            }
            finally
            {
                Release(ref _signatureRequest, request);
            }
        }

        async Task ShowSignatureAsync()
        {
            try
            {
                if (await SessionAsync(target, ask: explicitly, request.Token) is not { } session
                    || !LanguageFeatures.Supports(session.Workspace, "signatureHelpProvider"))
                {
                    if (explicitly)
                        Status.Text = NoServer(target);
                    return;
                }

                var trigger = typed is not null && LanguageFeatures.SignatureTriggers(session.Workspace).Contains(typed) ? typed : null;
                if (!explicitly && !retrigger && trigger is null)
                    return;
                var help = await LanguageFeatures.SignatureHelpAsync(session.Workspace, session.Path, At(target), trigger, retrigger, request.Token);
                if (request.IsCancellationRequested || !ActiveEditor.IsInsertMode)
                    return;
                if (help is null)
                {
                    CloseSignature();
                    if (explicitly)
                        Status.Text = "The cursor isn't in a call.";
                    return;
                }

                _signatureCard = CodeAssistCards.Signature(help);
                if (_completion is null || _assistKind != AssistKind.Completion)
                    ShowAssist(AssistKind.Signature, _signatureCard);
            }
            catch (Exception error) when (error is OperationCanceledException or CommandException or IOException or JsonException
                or InvalidDataException or ObjectDisposedException)
            {
                if (explicitly && error is not OperationCanceledException)
                    Status.Text = $"Couldn't show the signature: {OneLine(error.Message)}";
            }
        }
    }

    private void CloseSignature()
    {
        _signatureRequest?.Cancel();
        _signatureCard = null;
        CloseAssist(AssistKind.Signature);
    }

    // ---- Caret, document highlights, outlines ----

    private void CaretMovedInCode()
    {
        SnippetCaretMoved();
        CloseAssist(AssistKind.Hover, AssistKind.Diagnostics);
        if (!ActiveEditor.IsInsertMode)
        {
            CloseCompletion();
            CloseSignature();
        }

        if (_highlightKey is { } key)
        {
            _highlightKey = null;
            SetDecorationsEverywhere(key, ReferencesLayer, null);
        }

        _passive?.Cancel();
        Restart(ref _highlightTimer, 300, () => Track(HighlightReferencesAsync()));
    }

    /// <summary>
    /// Marks the other uses of the name under the caret after it rests, as Neovim's <c>documentHighlight</c> on
    /// <c>CursorHold</c> does: the language server's when it's loaded, else the same name in the file's syntax.
    /// </summary>
    private async Task HighlightReferencesAsync()
    {
        // Neovim's documentHighlight runs on CursorHold, which Insert mode doesn't raise.
        if (ActiveEditor.IsInsertMode || CodeTargetAtCaret() is not { } target || WordAtCaret(target) is not { } word)
            return;
        _passive?.Cancel();
        var passive = _passive = CancellationTokenSource.CreateLinkedTokenSource(_goToLifetime.Token);
        try
        {
            await HighlightAsync(target, word, passive.Token);
        }
        finally
        {
            Release(ref _passive, passive);
        }
    }

    private async Task HighlightAsync(CodeTarget target, string word, CancellationToken token)
    {
        var lines = new Dictionary<int, List<LineDecoration>>();
        try
        {
            var session = await SessionAsync(target, ask: false, token);
            if (session is not null && (session.Loose || session.Workspace.Ready.IsCompletedSuccessfully)
                && LanguageFeatures.Supports(session.Workspace, "documentHighlightProvider"))
            {
                foreach (var (range, _) in await LanguageFeatures.DocumentHighlightsAsync(session.Workspace, session.Path, At(target), token))
                    AddRange(lines, range, DecorationKind.Reference, null);
            }
            else if (!IsProse(target.Path))
            {
                var text = ShownText(target.Caret.Block);
                var found = await Task.Run(() => CodeOutlines.Occurrences(target.Path, text, word, token), token);
                foreach (var (line, spans) in found)
                    lines[line] = [.. spans.Select(span => new LineDecoration(span.Start, span.Length, DecorationKind.Reference))];
            }
        }
        catch (Exception error) when (error is OperationCanceledException or CommandException or IOException or JsonException
            or InvalidDataException or ObjectDisposedException)
        {
            return;
        }

        if (token.IsCancellationRequested || !StillAt(target) || lines.Count == 0)
            return;
        var key = DocumentSurface.DecorationKey(target.Caret.Block);
        _highlightKey = key;
        ActiveEditor.SetDecorations(key, ReferencesLayer, lines);
    }

    /// <summary>Files of words rather than names, where marking every use of the word under the caret is only noise.</summary>
    private static bool IsProse(string path) => Path.GetExtension(path).ToLowerInvariant() is ".md" or ".markdown" or ".txt"
        or ".rst" or ".adoc" or "";

    private static void AddRange(Dictionary<int, List<LineDecoration>> lines, TextRange range, DecorationKind kind, string? message)
    {
        for (var line = range.Start.Line; line <= range.End.Line; line++)
        {
            var start = line == range.Start.Line ? range.Start.Character : 0;
            var length = line == range.End.Line ? range.End.Character - start : int.MaxValue / 2;
            if (!lines.TryGetValue(line, out var list))
                lines[line] = list = [];
            list.Add(new(start, Math.Max(0, length), kind, line == range.Start.Line ? message : null));
        }
    }

    private void ShownCodeChanged()
    {
        if (_closed)
            return;
        CloseCompletion();
        CloseSignature();
        CloseAssist(AssistKind.Hover, AssistKind.Diagnostics);
        foreach (var buffer in ShownBuffers())
        {
            _diagnosticsDue.Add(buffer);
            if (buffer.File is { } file && _diagnostics.ContainsKey(file.FullPath))
                ApplyDiagnostics(buffer);
        }

        PullDueDiagnostics();
        AnnotateShown();
        UpdateOutline();
    }

    private IEnumerable<CodeBlock> ShownBuffers() => EditorSurfaces.SelectMany(surface => surface.Blocks).Select(block => block switch
    {
        CodeBlock { File: not null } code => code,
        DiffBlock { File: { File: not null } file } => file,
        _ => null,
    }).OfType<CodeBlock>().Distinct();

    /// <summary>Finds the scopes sticky scroll pins for the file each editor shows, from its syntax.</summary>
    private void UpdateOutline()
    {
        foreach (var surface in EditorSurfaces)
            UpdateOutline(surface);
    }

    private void UpdateOutline(DocumentSurface surface)
    {
        if (surface.Blocks is not [{ } block] || block is not (CodeBlock or DiffBlock) || BlockPath(block) is not { } path)
            return;
        var key = DocumentSurface.DecorationKey(block);
        var text = ShownText(block);
        Track(OutlineAsync());

        async Task OutlineAsync()
        {
            var outline = await Task.Run(() => CodeOutlines.Analyze(path, text, CancellationToken.None));
            if (surface.Blocks is [{ } shown] && ReferenceEquals(DocumentSurface.DecorationKey(shown), key))
                surface.SetScopes(key, [.. outline.Scopes.Select(scope => new StickyScope(scope.Start, scope.End))]);
        }
    }

    // ---- Diagnostics ----

    private void PullDueDiagnostics()
    {
        var due = _diagnosticsDue.ToList();
        _diagnosticsDue.Clear();
        foreach (var buffer in due)
        {
            if (buffer.File is not { } file || !_languages.IsTrusted(file.Root) || LanguageServerDefinition.For(file.FullPath) is null
                || !ShownBuffers().Contains(buffer))
                continue;
            Track(PullAsync(buffer, file.Root, file.FullPath));
        }

        async Task PullAsync(CodeBlock buffer, string root, string full)
        {
            try
            {
                if (await _languages.WorkspaceAsync(root, full, _goToLifetime.Token) is not { } workspace)
                    return;
                Bind(new(workspace, full, Loose: false));
                // Before the projects load, every name from another file would be reported as missing.
                if (!workspace.Ready.IsCompletedSuccessfully)
                    return;
                var revision = buffer.Document.Revision;
                // An edit since the request marks the buffer due again, and that pull's result is the one to show.
                if (await LanguageFeatures.DiagnosticsAsync(workspace, full, _goToLifetime.Token) is { } diagnostics
                    && buffer.Document.Revision == revision)
                    SetDiagnostics(full, diagnostics);
            }
            catch (Exception error) when (error is OperationCanceledException or CommandException or IOException or JsonException
                or InvalidDataException or ObjectDisposedException)
            {
                // The next edit or file shown asks again.
            }
        }
    }

    private void SetDiagnostics(string path, IReadOnlyList<DiagnosticInfo> diagnostics)
    {
        if (_closed)
            return;
        _diagnostics[path] = diagnostics;
        if (_openFiles.TryGetValue(path, out var buffer))
            ApplyDiagnostics(buffer);
    }

    private void ApplyDiagnostics(CodeBlock buffer)
    {
        var lines = new Dictionary<int, List<LineDecoration>>();
        foreach (var diagnostic in _diagnostics.GetValueOrDefault(buffer.File!.FullPath) ?? [])
        {
            var kind = diagnostic.Severity switch
            {
                1 => DecorationKind.Error,
                2 => DecorationKind.Warning,
                3 => DecorationKind.Information,
                _ => (DecorationKind?)null,
            };
            if (kind is { } shown)
                AddRange(lines, diagnostic.Range, shown, diagnostic.Message);
        }

        SetDecorationsEverywhere(buffer, DocumentSurface.DiagnosticsLayer, lines);
    }

    /// <summary>The diagnostics of the file at the caret worth listing: errors, warnings, and information, in order.</summary>
    private List<DiagnosticInfo> CaretDiagnostics(CodeTarget target) =>
        target.Buffer is { File: { } file } && _diagnostics.GetValueOrDefault(file.FullPath) is { } diagnostics
            ? [.. diagnostics.Where(diagnostic => diagnostic.Severity <= 3).OrderBy(diagnostic => diagnostic.Range.Start)]
            : [];

    private bool MoveToDiagnostic(int direction)
    {
        if (CodeTargetAtCaret() is not { } target)
            return false;
        var diagnostics = CaretDiagnostics(target);
        if (diagnostics.Count == 0)
        {
            Status.Text = "No diagnostics in this file.";
            return true;
        }

        var here = At(target);
        var next = direction > 0
            ? diagnostics.FirstOrDefault(diagnostic => diagnostic.Range.Start.CompareTo(here) > 0) ?? diagnostics[0]
            : diagnostics.LastOrDefault(diagnostic => diagnostic.Range.Start.CompareTo(here) < 0) ?? diagnostics[^1];
        ActiveEditor.MoveCaretTo(target.Caret.Block, next.Range.Start.Line, next.Range.Start.Character);
        Dispatcher.UIThread.Post(() => ShowLineDiagnostics(), DispatcherPriority.Background);
        return true;
    }

    private bool ShowLineDiagnostics()
    {
        if (CodeTargetAtCaret() is not { } target)
            return false;
        var line = target.Caret.Line;
        var shown = CaretDiagnostics(target).Where(diagnostic => diagnostic.Range.Start.Line <= line && diagnostic.Range.End.Line >= line).ToList();
        if (shown.Count == 0)
        {
            Status.Text = "No diagnostics on this line.";
            return true;
        }

        ShowAssist(AssistKind.Diagnostics, CodeAssistCards.Lines(shown.Select(diagnostic =>
            ($"{diagnostic.Message}{(diagnostic.Code is { } code ? $"  [{code}]" : "")}", DiagnosticBrush(diagnostic.Severity)))));
        return true;
    }

    private static IBrush DiagnosticBrush(int severity) => Brush.Parse(severity switch
    {
        1 => "#BF616A",
        2 => "#EBCB8B",
        3 => "#8FA1B3",
        _ => "#96B5B4",
    });

    private bool ListDiagnostics()
    {
        var target = CodeTargetAtCaret();
        var items = new List<GoToItem>();
        foreach (var (path, diagnostics) in _diagnostics)
        {
            if (FileFor(path, null, null) is not { } file)
                continue;
            foreach (var diagnostic in diagnostics.Where(diagnostic => diagnostic.Severity <= 2).OrderBy(diagnostic => diagnostic.Range.Start))
            {
                var line = diagnostic.Range.Start.Line;
                items.Add(new(GoToSources.Results, $"{diagnostic.Message.Split('\n')[0]}", $"{file.Path}:{line + 1}",
                    new GoToLocation(file, line, diagnostic.Range.Start.Character),
                    new GoToIcon(diagnostic.Severity == 1 ? "Red" : "Yellow", Glyph: diagnostic.Severity == 1 ? "E" : "W")));
            }
        }

        if (items.Count == 0)
        {
            Status.Text = target is null ? "No diagnostics." : _languages.IsTrusted(target.Root ?? "")
                ? "No errors or warnings." : "Diagnostics need the checkout's language server; trust the checkout first.";
            return target is not null;
        }

        OpenResults(items, $"{items.Count} diagnostics");
        return true;
    }
}
