using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using AgentReview.Core;
using AgentReview.Core.Layout;
using AgentReview.Desktop.Editor;
using AgentReview.Desktop.Input;

namespace AgentReview.Desktop;

/// <summary>
/// Editors beside the document: checkout files opened to the side, each its own pane with its own Vim state, caret,
/// and title. Buffers are shared, so a file open in two editors (or in one and a diff's right side) shows each edit in
/// both. IDE services act on <see cref="ActiveEditor"/>, the editor focus was last in.
/// </summary>
public sealed partial class ReviewWindow
{
    private readonly List<EditorView> _editors = [];
    private int _editorCount;
    private DocumentSurface? _activeEditor;

    /// <summary>Counts workspace switches, so a file still loading to open beside doesn't open in another visit.</summary>
    private int _editorVisits;

    private sealed class EditorView(string pane, DocumentSurface surface, GoToFile file)
    {
        public string Pane { get; } = pane;

        public DocumentSurface Surface { get; } = surface;

        public GoToFile File { get; set; } = file;

        public CodeBlock? Block { get; set; }

        /// <summary>Counts the files asked to show, so a slow load doesn't replace a later one.</summary>
        public int Requests { get; set; }
    }

    /// <summary>The editor IDE services and file commands act on: the one focus was last in, or the document's.</summary>
    private DocumentSurface ActiveEditor => _activeEditor is { } active && _editors.Any(view => view.Surface == active) ? active : Diff;

    /// <summary>The document's surface and every editor beside it.</summary>
    private IEnumerable<DocumentSurface> EditorSurfaces => [Diff, .. _editors.Select(view => view.Surface)];

    private EditorView? EditorOf(DocumentSurface surface) => _editors.FirstOrDefault(view => view.Surface == surface);

    private EditorView? EditorFor(string pane) => _editors.FirstOrDefault(view => view.Pane == pane);

    /// <summary>Opens a checkout file in the current editor, as go-to-anything does.</summary>
    internal Task OpenCheckoutFileAsync(string root, string path) => OpenGoToFileAsync(new GoToFile(root, path, null), null);

    /// <summary>The surface an editor pane shows its file in.</summary>
    internal DocumentSurface? EditorSurface(string pane) => pane == Panes.Document ? Diff : EditorFor(pane)?.Surface;

    private void InitializeEditors()
    {
        Dock.PaneRemoved += EditorPaneRemoved;
    }

    /// <summary>The checkout file a surface shows and the buffer it shows it in, if any.</summary>
    private (GoToFile File, CodeBlock Block)? CheckoutFileIn(DocumentSurface surface)
    {
        if (EditorOf(surface) is { Block: { } block } view)
            return surface.Blocks.Contains(block) ? (view.File, block) : null;
        return surface == Diff && _shownCheckoutFile is { } file && _shownCheckoutBlock is { } shown && Diff.Blocks.Contains(shown)
            ? (file, shown) : null;
    }

    /// <summary>Opens a checkout file in a new editor beside the current pane, as Vim's <c>:vsplit</c> and <c>:split</c> do.</summary>
    private async Task OpenBesideAsync(GoToFile file, int? line, DockSide side)
    {
        if (file.Root is null)
        {
            Status.Text = "Only files from a checkout open to the side.";
            return;
        }

        var from = CurrentPane();
        var visit = _editorVisits;
        var choice = BeginEditorChoice();
        if (await LoadEditorBlockAsync(file, choice, () => !_closed && IsWorkspaceShown && _editorVisits == visit) is not var (block, notice))
            return;
        // The pane it was opened from may have closed while the file loaded.
        var anchor = (Dock.Layout.IsClosed(from) ? null : Dock.Layout.GroupOf(from))?.Id
            ?? Dock.Layout.GroupOf(Panes.Document)?.Id ?? Dock.Layout.Groups.First().Id;
        var view = CreateEditor(file);
        Show(view, file, block, notice, line, choice);
        Dock.Commit(Dock.Layout.Add(view.Pane, anchor, side));
        Dispatcher.UIThread.Post(() => Dock.FocusPane(view.Pane), DispatcherPriority.Loaded);
    }

    /// <summary>Shows a checkout file in an editor beside the document, in place of the one it showed.</summary>
    private async Task ShowInEditorAsync(EditorView view, GoToFile file, int? line)
    {
        var request = ++view.Requests;
        var choice = BeginEditorChoice();
        if (await LoadEditorBlockAsync(file, choice, () => _editors.Contains(view) && view.Requests == request) is not var (block, notice))
            return;
        Show(view, file, block, notice, line, choice);
        Dock.FocusPane(view.Pane);
    }

    /// <summary>Reads a file for an editor, or null when it couldn't be read or the editor it was for no longer wants it.</summary>
    private async Task<(SurfaceBlock Block, string? Notice)?> LoadEditorBlockAsync(GoToFile file, EditorChoice choice, Func<bool> isCurrent)
    {
        try
        {
            if (BeforeGoToRead is { } beforeRead)
                await beforeRead();
            var loaded = await LoadGoToBlockAsync(file, _goToLifetime.Token);
            return isCurrent() ? loaded : null;
        }
        catch (OperationCanceledException) when (_goToLifetime.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (choice.Status is null || isCurrent() && TakeStatus(choice))
                Status.Text = $"Couldn't open {file.Path}: {OneLine(error.Message)}";
            return null;
        }
    }

    /// <summary>
    /// A file chosen for an editor in a target view: its place among the view's choices, the status authority and item
    /// change notice current when it was chosen, and the shown item's loads that held the status then.
    /// </summary>
    private readonly record struct EditorChoice(int Sequence, LatestOnly.Stamp? Status, LatestOnly.Stamp ItemChange = default,
        StatusAuthority? Issue = null, StatusAuthority? Review = null, StatusAuthority? StateRead = null);

    /// <summary>Counts the choices made in target views, so a choice that finishes late can't speak over a later one.</summary>
    private int _targetChoices;

    /// <summary>The latest choice in a target view that has taken the status.</summary>
    private int _targetStatusChoice;

    /// <summary>
    /// In a target view, a file chosen for an editor leaves the status with whatever holds it, such as the view's first
    /// load or an add, until the file shows or fails to read. Outside one, it takes the status as it always has.
    /// </summary>
    private EditorChoice BeginEditorChoice()
    {
        if (_target is null)
            return default;
        var issue = _issueStatusRestorable && _issueStatusAuthority is { IsCurrent: true } issueStatus ? issueStatus : null;
        var review = _reviewStatusRestorable && _reviewStatusAuthority.IsCurrent ? _reviewStatusAuthority : null;
        var stateRead = _shownReview is { StateReadRestorable: true, StateReadStatus: { IsCurrent: true } read } ? read : null;
        return new(++_targetChoices, _statusNavigation.Capture(), _itemChangeStatus.Capture(), issue, review, stateRead);
    }

    /// <summary>
    /// Whether a choice may report how it ended. In a target view it may while nothing has taken the status or reported an
    /// item change since it was chosen and no later choice has reported, and then the shown item's loads it was chosen over
    /// stop reporting.
    /// </summary>
    private bool TakeStatus(EditorChoice choice)
    {
        if (choice.Status is not { IsCurrent: true } || !choice.ItemChange.IsCurrent || !TakeTargetStatus(choice.Sequence))
            return choice.Status is null;
        Revoke(choice.Issue, _issueStatusAuthority);
        Revoke(choice.StateRead, _shownReview?.StateReadStatus);
        // The shown pull request's state read may have started from the same load since, with an authority of its own.
        if (choice.Review is not null && ReferenceEquals(choice.Review, _reviewStatusAuthority))
            _shownReview?.StateReadStatus?.RestoreNavigation(default);
        Revoke(choice.Review, _reviewStatusAuthority);
        return true;

        // A load that replaced one since took the status after the choice, so it keeps it.
        static void Revoke(StatusAuthority? taken, StatusAuthority? current)
        {
            if (taken is not null && ReferenceEquals(taken, current))
                taken.RestoreNavigation(default);
        }
    }

    /// <summary>
    /// Records a target view's choice as the latest to report, unless a later one already has. Choices outside one,
    /// numbered zero, aren't counted.
    /// </summary>
    private bool TakeTargetStatus(int sequence)
    {
        if (sequence == 0)
            return true;
        if (sequence < _targetStatusChoice)
            return false;
        _targetStatusChoice = sequence;
        return true;
    }

    private void Show(EditorView view, GoToFile file, SurfaceBlock block, string? notice, int? line, EditorChoice choice)
    {
        // A file shown in a target view is a choice made in it, so the view's pending first load no longer owns it, as
        // when a file opens in the document there, whichever choices were made while it read.
        if (_target is not null)
            ClaimTargetNavigation();
        view.File = file;
        view.Block = block as CodeBlock;
        view.Surface.SetBlocks([block]);
        UpdateEditorTitle(view);
        if (TakeStatus(choice))
            Status.Text = notice ?? Path.Combine(file.Root!, file.Path);
        if (line is { } row && block is CodeBlock code)
            CenterSoon(code, row, view.Surface);
    }

    private EditorView CreateEditor(GoToFile file)
    {
        var surface = new DocumentSurface { HighlightRun = _reviews.Run };
        AutomationProperties.SetName(surface, "ActiveEditor");
        KeyRouter.SetContext(surface, "document code");
        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            Content = surface,
        };
        var ruler = new OverviewRuler { Surface = surface };
        AutomationProperties.SetName(ruler, "Document overview and scroll position");
        Grid.SetColumn(ruler, 1);
        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { scroll, ruler } };

        var view = new EditorView($"editor-{++_editorCount}", surface, file);
        _editors.Add(view);
        surface.StatusChanged += message => Status.Text = message;
        AttachCodeServices(surface);
        AttachEditing(surface);
        Dock.Register(view.Pane, Path.GetFileName(file.Path), root, transient: true);
        return view;
    }

    private void EditorPaneRemoved(string pane)
    {
        if (EditorFor(pane) is not { } view)
            return;
        if (_activeEditor == view.Surface)
        {
            LeaveEditor();
            _activeEditor = null;
        }

        _editors.Remove(view);
        // Its blocks stay: :q closes it from inside its own key handling, which still reads them. Unsaved edits stay in
        // the buffer, as in a hidden Vim buffer, so :wa and closing the window still see them.
    }

    /// <summary>Closes every editor beside the document, as switching workspaces does.</summary>
    private void CloseEditors()
    {
        _editorVisits++;
        foreach (var view in _editors.ToList())
        {
            Dock.Unregister(view.Pane);
            EditorPaneRemoved(view.Pane);
        }
    }

    private void UpdateEditorTitle(EditorView view)
    {
        var name = Path.GetFileName(view.File.Path);
        var title = view.Block is { IsEditable: false } ? $"{name} [RO]" : name;
        Dock.SetTitle(view.Pane, title, view.Block?.IsDirty == true);
    }

    /// <summary>Updates the titles of the document and the editors, which mark unsaved and read-only files.</summary>
    private void UpdateFileTitles()
    {
        UpdateFileTitle();
        foreach (var view in _editors)
            UpdateEditorTitle(view);
    }

    /// <summary>Whether a surface shows a buffer, on its own or as a diff's right side.</summary>
    private static bool ShowsBuffer(DocumentSurface surface, CodeBlock buffer) =>
        surface.Blocks.Any(block => ReferenceEquals(block, buffer) || block is DiffBlock { File: { } file } && ReferenceEquals(file, buffer));

    /// <summary>
    /// Brings every surface showing a buffer up to date after it changed, except the one whose editing changed it,
    /// which already is.
    /// </summary>
    private void BufferEdited(CodeBlock buffer, DocumentSurface? except)
    {
        foreach (var surface in EditorSurfaces)
        {
            if (surface != except)
                surface.BufferEditedElsewhere(buffer);
        }
    }

    /// <summary>
    /// Edits a buffer as one undo step, through the editor editing it when there is one (the current editor first), so
    /// its caret and rows follow, and then brings the other views of it up to date.
    /// </summary>
    private void EditBuffer(CodeBlock buffer, Action<Core.Text.VersionedDocument> edit, Func<int?>? caret = null)
    {
        var editing = ReferenceEquals(ActiveEditor.EditableFile, buffer) ? ActiveEditor
            : EditorSurfaces.FirstOrDefault(surface => ReferenceEquals(surface.EditableFile, buffer));
        if (editing is not null)
        {
            // Its CodeEdited brings the other views up to date.
            editing.EditFile(buffer, edit, caret);
            return;
        }

        ActiveEditor.EditFile(buffer, edit, caret);
        BufferEdited(buffer, except: null);
        UpdateReviewFileLabel(buffer);
    }

    /// <summary>Sets a layer of decorations, such as diagnostics, on a file wherever it's shown.</summary>
    private void SetDecorationsEverywhere(object key, string layer, IReadOnlyDictionary<int, List<LineDecoration>>? lines)
    {
        foreach (var surface in EditorSurfaces)
            surface.SetDecorations(key, layer, lines);
    }

    private void SetInlaysEverywhere(object key, IReadOnlyDictionary<int, IReadOnlyList<Inlay>>? lines)
    {
        foreach (var surface in EditorSurfaces)
            surface.SetInlays(key, lines);
    }

    private IReadOnlyDictionary<int, IReadOnlyList<Inlay>>? InlaysOf(object key) =>
        EditorSurfaces.Select(surface => surface.Inlays(key)).FirstOrDefault(inlays => inlays is not null);
}