using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AgentReview.Core.Layout;
using AgentReview.Desktop.Input;

namespace AgentReview.Desktop;

public sealed partial class ReviewWindow
{
    /// <summary>The panes a workspace arranges, by the names its saved layouts use.</summary>
    internal static class Panes
    {
        public const string Items = "items";
        public const string Files = "files";
        public const string Document = "document";
        public const string Chat = "chat";
        public const string Issue = "issue";
        public const string Output = "output";
    }

    private const double ResizeStep = 0.05;

    private Debounce _layoutSave = null!;
    private readonly WorkspaceLayoutStore _layouts;
    private (Guid Workspace, DockLayout Layout)? _unsavedLayout;

    // What this session arranged, which reads before the store's copy so switching doesn't race its queued writes.
    private readonly Dictionary<Guid, DockLayout> _arrangedLayouts = [];
    private DockLayout? _lastArrangedLayout;

    /// <summary>
    /// The items beside everything else, the files beside the document with chat and issues as tabs behind it, and
    /// the output, closed, below them.
    /// </summary>
    internal static DockLayout DefaultLayout() => new(new DockSplit(SplitAxis.Row,
        [
            new DockGroup("g1", [Panes.Items], Panes.Items),
            new DockSplit(SplitAxis.Column,
            [
                new DockSplit(SplitAxis.Row,
                [
                    new DockGroup("g2", [Panes.Files], Panes.Files),
                    new DockGroup("g3", [Panes.Document, Panes.Chat, Panes.Issue], Panes.Document),
                ], [1, 4.2]),
                new DockGroup("g4", [Panes.Output], Panes.Output),
            ], [3, 1]),
        ], [1, 3.6]))
    { Closed = new HashSet<string>(StringComparer.Ordinal) { Panes.Output } };

    private static void MapWindowKeys()
    {
        static void Map(string keys, string description, Func<ReviewWindow, int, bool> action) =>
            KeyMap.Map<ReviewWindow>("global", keys, description,
                (window, request) => window.IsWorkspaceShown && !window._closing && action(window, Math.Max(request.Count, 1)));

        foreach (var (key, side, name) in (ReadOnlySpan<(string, DockSide, string)>)
            [("h", DockSide.Left, "left"), ("j", DockSide.Bottom, "below"), ("k", DockSide.Top, "above"), ("l", DockSide.Right, "right")])
        {
            Map($"<C-w>{key}", $"Focus the pane {name}", (window, _) => window.FocusNeighbor(side));
            Map($"<C-w><C-{key}>", $"Focus the pane {name}", (window, _) => window.FocusNeighbor(side));
            Map($"<C-w>{key.ToUpperInvariant()}", $"Move the pane to the window's {(side is DockSide.Left or DockSide.Right ? name : side == DockSide.Top ? "top" : "bottom")} edge",
                (window, _) => window.MovePaneToEdge(side));
        }

        Map("<C-w>w", "Focus the next pane", (window, count) => window.CycleGroups(count));
        Map("<C-w><C-w>", "Focus the next pane", (window, count) => window.CycleGroups(count));
        Map("<C-w>W", "Focus the previous pane", (window, count) => window.CycleGroups(-count));
        Map("<C-w>s", "Split the pane below", (window, _) => window.SplitPane(DockSide.Bottom));
        Map("<C-w>v", "Split the pane to the right", (window, _) => window.SplitPane(DockSide.Right));
        Map("<C-w>c", "Close the pane", (window, _) => window.ClosePane());
        Map("<C-w>q", "Close the pane", (window, _) => window.ClosePane());
        Map("<C-w>o", "Maximize or restore the pane", (window, _) => window.ToggleMaximizedPane());
        Map("<C-w>=", "Make panes the same size", (window, _) => window.CommitLayout(window.Dock.Layout.Equalize()));
        Map("<C-w>>", "Widen the pane", (window, count) => window.ResizePane(SplitAxis.Row, ResizeStep * count));
        Map("<C-w><lt>", "Narrow the pane", (window, count) => window.ResizePane(SplitAxis.Row, -ResizeStep * count));
        Map("<C-w>+", "Heighten the pane", (window, count) => window.ResizePane(SplitAxis.Column, ResizeStep * count));
        Map("<C-w>-", "Shorten the pane", (window, count) => window.ResizePane(SplitAxis.Column, -ResizeStep * count));
        Map(",wo", "Reopen a closed pane", (window, _) => window.ReopenPane());
        Map(",wr", "Reset the window layout", (window, _) => window.ResetLayout());
        Map(",wt", "Move the tabs to the other edge", (window, _) => window.FlipTabs());
        foreach (var mode in (KeyMode[])[KeyMode.Normal, KeyMode.Insert])
        {
            KeyMap.Map<ReviewWindow>("global", "<C-PageDown>", "Next tab", (window, _) => window.IsWorkspaceShown && !window._closing && window.CycleTabs(1), mode);
            KeyMap.Map<ReviewWindow>("global", "<C-PageUp>", "Previous tab", (window, _) => window.IsWorkspaceShown && !window._closing && window.CycleTabs(-1), mode);
        }
    }

    private void InitializeDocking()
    {
        Dock.Register(Panes.Items, "Items", Sidebar);
        Dock.Register(Panes.Files, "Files", ReviewBrowser);
        Dock.Register(Panes.Document, "Diff", DiffPane, closable: false);
        Dock.Register(Panes.Chat, "Chat", ChatPane);
        Dock.Register(Panes.Issue, "Issue", IssuePane);
        Dock.Register(Panes.Output, "Output", OutputPane);
        TrackTitle(ChatTitle, Panes.Chat, "Chat", title => title.StartsWith("Chat / ", StringComparison.Ordinal) ? title["Chat / ".Length..] : title);
        TrackTitle(IssueTitle, Panes.Issue, "Issue", title => title);
        Dock.FocusContent = FocusPaneContent;
        Dock.FallbackPane = Panes.Document;
        Dock.PaneFocused += PaneFocused;
        Dock.PanesRefreshed += QueueCurrentVisit;
        Dock.LayoutChanged += DockLayoutChanged;
        Dock.SetLayout(DefaultLayout());
        _layoutSave = Debounced(400, SaveLayoutNow);
    }

    private void TrackTitle(TextBlock source, string pane, string fallback, Func<string, string> title)
    {
        void Update() => Dock.SetTitle(pane, string.IsNullOrWhiteSpace(source.Text) ? fallback : title(source.Text));
        source.PropertyChanged += (_, args) =>
        {
            if (args.Property == TextBlock.TextProperty)
                Update();
        };
        Update();
    }

    /// <summary>Arranges the panes as the workspace last had them, or as the last workspace arranged had them.</summary>
    private void LoadLayout(Guid? workspace)
    {
        SaveLayoutNow();
        DockLayout? saved = null;
        if (workspace is { } id && !_arrangedLayouts.TryGetValue(id, out saved))
        {
            try
            {
                var (own, last) = _layouts.LoadSaved(id);
                saved = own ?? _lastArrangedLayout ?? last;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Status.Text = $"Couldn't load the window layout: {OneLine(error.Message)}";
            }
        }

        Dock.SetLayout(Fitted(saved ?? DefaultLayout()));
        SyncDockedPanes();
    }

    /// <summary>
    /// Fits a layout to the panes the window has: the fixed ones where the default layout has those it lacks, and
    /// editors opened beside the document as tabs with it.
    /// </summary>
    private DockLayout Fitted(DockLayout layout)
    {
        var fitted = layout.Reconcile([.. Dock.Panes.Where(pane => EditorFor(pane) is null)], DefaultLayout());
        foreach (var view in _editors)
        {
            if (fitted.GroupOf(Panes.Document) is { } home)
                fitted = fitted.Add(view.Pane, home.Id);
        }

        return fitted;
    }

    private void DockLayoutChanged(DockLayout layout)
    {
        if (_closing)
            return;

        SyncDockedPanes();
        if (_activeWorkspace is not { } workspace)
            return;
        // Editors beside the document close with the workspace, so the arrangement kept is the one without them.
        layout = _editors.Aggregate(layout, (current, view) => current.Remove(view.Pane));
        _unsavedLayout = (workspace.Id, layout);
        _arrangedLayouts[workspace.Id] = layout;
        _lastArrangedLayout = layout;
        _layoutSave.Restart();
    }

    private void SaveLayoutNow()
    {
        _layoutSave.Stop();
        if (_unsavedLayout is not { } pending)
            return;
        _unsavedLayout = null;
        QueueBackgroundWrite(() => _layouts.Save(pending.Workspace, pending.Layout), "Couldn't save the window layout");
    }

    /// <summary>Brings controls that mirror the layout up to date: the sidebar toggle, and the output, which renders only while open.</summary>
    private void SyncDockedPanes()
    {
        SidebarToggle.IsChecked = !Dock.Layout.IsClosed(Panes.Items);
        SyncOutput();
        // Closing the chat or issue the header shows hands the header back to the pull request.
        if (_showingChat && Dock.Layout.IsClosed(Panes.Chat) || _showingIssue && Dock.Layout.IsClosed(Panes.Issue))
            SetCurrentItem(chat: false, issue: false);
    }

    /// <summary>Points the header, the keys, and the item list's selection at the pull request, chat, or issue.</summary>
    private void SetCurrentItem(bool chat, bool issue)
    {
        if (chat == _showingChat && issue == _showingIssue)
            return;
        ReserveNavigation(paneSwitch: true);
        _showingChat = chat;
        _showingIssue = issue;
        UpdateDocumentPane(activate: false);
        if (ShownItem is { } item)
            SelectItemTab(item);
        RestoreShownItemStatus(_issueStatusRestorable ? _issueStatusAuthority : null,
            _reviewStatusRestorable ? _reviewStatusAuthority : null,
            ReviewVisible && _shownReview is { StateReadRestorable: true } reviewWithState ? reviewWithState.StateReadStatus : null);
    }

    /// <summary>Gives the status back to the shown item's loads and shows what they last reported.</summary>
    /// <param name="share">Shares the status with whatever holds it now rather than taking it from them.</param>
    private void RestoreShownItemStatus(StatusAuthority? issueAuthority, StatusAuthority? reviewAuthority, StatusAuthority? stateReadAuthority,
        bool share = false)
    {
        if (_showingIssue && _shownIssueStatus is { } status)
        {
            RestoreStatusAuthority(issueAuthority, restoreStatusVersion: true, share: share);
            if (_itemChangeStatusText != Status.Text)
                Status.Text = status;
        }
        else if (DocumentShown)
        {
            RestoreStatusAuthority(reviewAuthority, stateReadAuthority, restoreStatusVersion: true, share: share);
            if (_itemChangeStatusText != Status.Text)
            {
                if (_shownReview is not { } review || !ShowReviewStateError(review, requireCurrentAuthority: false))
                {
                    if (_shownReview is { Diff: not null } reviewWithDiff)
                        UpdateDiffStatus(reviewWithDiff);
                    else if (_reviewLoadStatus is { } reviewStatus)
                        Status.Text = reviewStatus;
                }
            }
        }
    }

    private bool CommitLayout(DockLayout layout)
    {
        Dock.Commit(layout);
        return true;
    }

    private bool FocusPane(string pane) => IsWorkspaceShown && !_closing && Dock.FocusPane(pane);

    private bool FocusPaneContent(string pane)
    {
        switch (pane)
        {
            // An empty list can't take focus, which leaves it to the pane's first control that can.
            case Panes.Items:
                FocusList(ItemTabs);
                return ItemTabs.IsKeyboardFocusWithin;
            case Panes.Files:
                FocusList(ReviewFiles);
                return ReviewFiles.IsKeyboardFocusWithin;
            case Panes.Document:
                Control target = ReviewOverview.IsVisible ? ReviewOverview : Diff;
                target.Focusable = true;
                return target.Focus(NavigationMethod.Directional);
            case Panes.Chat:
                return Chat.Focus(NavigationMethod.Directional);
            case Panes.Issue:
                IssuePane.Focusable = true;
                return IssuePane.Focus(NavigationMethod.Directional);
            case Panes.Output:
                return OutputView.Focus(NavigationMethod.Directional);
            default:
                return EditorFor(pane) is { } editor && editor.Surface.Focus(NavigationMethod.Directional);
        }
    }

    /// <summary>The header and the keys follow whichever of the pull request, chat, or issue was focused last.</summary>
    private void PaneFocused(string pane)
    {
        var focused = pane == Panes.Document ? Diff : EditorFor(pane)?.Surface;
        if (focused is not null)
        {
            if (ActiveEditor != focused)
                LeaveEditor();
            _activeEditor = focused;
        }

        var (chat, issue) = pane switch
        {
            Panes.Document => (false, false),
            Panes.Chat when _shownSession is not null => (true, false),
            Panes.Issue when _shownIssue is not null => (false, true),
            _ => (_showingChat, _showingIssue),
        };
        SetCurrentItem(chat, issue);
    }

    /// <summary>The pane with keyboard focus, or the one focus was last in.</summary>
    private string CurrentPane() =>
        Dock.PaneOf(FocusManager?.GetFocusedElement() as Visual) ?? Dock.FocusedPane ?? Panes.Document;

    private DockGroup? CurrentGroup() => Dock.Layout.GroupOf(CurrentPane());

    private bool FocusNeighbor(DockSide side)
    {
        if (CurrentGroup() is not { } group || Dock.Neighbor(group.Id, side) is not { } next || Dock.ShownPane(next) is not { } pane)
            return false;
        return Dock.FocusPane(pane);
    }

    private bool CycleGroups(int delta)
    {
        var groups = Dock.ShownGroups;
        if (groups.Count < 2 || CurrentGroup() is not { } group)
            return false;
        var index = groups.ToList().FindIndex(each => each.Id == group.Id);
        var next = groups[((index + delta) % groups.Count + groups.Count) % groups.Count];
        return Dock.ShownPane(next) is { } pane && Dock.FocusPane(pane);
    }

    private bool CycleTabs(int delta)
    {
        if (CurrentGroup() is not { } group)
            return false;
        var tabs = Dock.VisiblePanes(group);
        if (tabs.Count < 2)
            return false;
        var index = tabs.ToList().IndexOf(Dock.ShownPane(group) ?? tabs[0]);
        return Dock.FocusPane(tabs[((index + delta) % tabs.Count + tabs.Count) % tabs.Count]);
    }

    private bool MovePaneToEdge(DockSide side)
    {
        var pane = CurrentPane();
        Dock.Commit(Dock.Layout.MoveToEdge(pane, side));
        Dispatcher.UIThread.Post(() => Dock.FocusPane(pane), DispatcherPriority.Loaded);
        return true;
    }

    private bool SplitPane(DockSide side)
    {
        var pane = CurrentPane();
        // In an editor, as in Vim, the file splits: it opens again beside, with its own caret.
        if ((pane == Panes.Document || EditorFor(pane) is not null) && SplitFile(side))
            return true;
        if (Dock.Layout.GroupOf(pane) is not { } group || Dock.VisiblePanes(group).Count < 2)
        {
            Status.Text = "Only panes that share their group with others can split off.";
            return true;
        }

        Dock.Commit(Dock.Layout.MoveBeside(pane, group.Id, side));
        Dispatcher.UIThread.Post(() => Dock.FocusPane(pane), DispatcherPriority.Loaded);
        return true;
    }

    /// <summary>Opens the current editor's local file beside it, at the caret's line, if it shows one.</summary>
    private bool SplitFile(DockSide side)
    {
        var surface = ActiveEditor;
        int? line = surface.CaretInCode()?.Line;
        GoToFile? file = CheckoutFileIn(surface)?.File;
        if (file is null && surface == Diff && DocumentShown && CurrentLocalFile() is { } local)
            (file, line) = (new GoToFile(local.Root, local.Path, _shownReview?.Workspace?.RepositoryIdentity), local.Line - 1);
        if (file is not { Root: not null })
            return false;
        Track(OpenBesideAsync(file, line, side));
        return true;
    }

    private bool ClosePane()
    {
        var pane = CurrentPane();
        if (!Dock.IsClosable(pane))
        {
            Status.Text = "The document pane stays open.";
            return true;
        }

        Dock.Close(pane);
        return true;
    }

    private bool ToggleMaximizedPane()
    {
        if (CurrentGroup() is not { } group)
            return false;
        var pane = CurrentPane();
        Dock.ToggleMaximized(group.Id);
        Dispatcher.UIThread.Post(() => Dock.FocusPane(pane), DispatcherPriority.Loaded);
        return true;
    }

    private bool ResizePane(SplitAxis axis, double share)
    {
        if (CurrentGroup() is not { } group)
            return false;
        Dock.Commit(Dock.Layout.Resize(group.Id, axis, share, Dock.IsRendered));
        return true;
    }

    private bool FlipTabs()
    {
        if (CurrentGroup() is not { } group)
            return false;
        Dock.Commit(Dock.Layout.SetTabs(group.Id, group.Tabs == DockTabs.Top ? DockTabs.Bottom : DockTabs.Top));
        return true;
    }

    private bool ReopenPane()
    {
        var closed = Dock.Panes.Where(pane => Dock.Layout.IsClosed(pane) && Dock.IsAvailable(pane) && EditorFor(pane) is null).ToList();
        if (closed.Count == 0)
        {
            Status.Text = "No panes are closed.";
            return true;
        }

        Track(ReopenPaneAsync(closed));
        return true;
    }

    private async Task ReopenPaneAsync(IReadOnlyList<string> closed)
    {
        if (await Prompt.SelectAsync("Reopen pane", [.. closed.Select(pane => Dock.TitleOf(pane) ?? pane)], FocusRestorer()) is { } choice)
            FocusPane(closed[choice]);
    }

    private bool ResetLayout()
    {
        var pane = CurrentPane();
        Dock.Commit(Fitted(DefaultLayout()));
        Dispatcher.UIThread.Post(() =>
        {
            if (!Dock.FocusPane(pane))
                Dock.FocusPane(Panes.Document);
        }, DispatcherPriority.Loaded);
        Status.Text = "Reset the window layout.";
        return true;
    }

    private void ToggleSidebar(object? sender, RoutedEventArgs args)
    {
        if (_closing)
        {
            SyncDockedPanes();
            return;
        }
        if (SidebarToggle.IsChecked == true)
            Dock.Activate(Panes.Items);
        else
            CloseItemsPane();
    }

    private bool ToggleSidebarFromKey()
    {
        if (!IsWorkspaceShown || _closing)
            return false;

        if (Dock.IsShown(Panes.Items))
            CloseItemsPane();
        else
            Dock.Activate(Panes.Items);
        return true;
    }

    private void CloseItemsPane() => Dock.Close(Panes.Items);

    /// <summary>
    /// Brings the pull request's document on screen and makes it the current item, as opening one of its files does.
    /// Focus stays where it is unless the document took its place, which returns whether it moved focus there.
    /// </summary>
    private bool RevealDocument()
    {
        ReserveNavigation();
        SetCurrentItem(chat: false, issue: false);
        if (Dock.IsShown(Panes.Document))
            return false;
        var pane = CurrentPane();
        Dock.Activate(Panes.Document);
        return !Dock.IsShown(pane) && Dock.FocusPane(Panes.Document);
    }
}
