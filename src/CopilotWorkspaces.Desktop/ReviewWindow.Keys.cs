using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using CopilotWorkspaces.Desktop.Input;

namespace CopilotWorkspaces.Desktop;

public sealed partial class ReviewWindow
{
    static ReviewWindow()
    {
        KeyMap.Map<ListBox>("list", "j", "Next item", (list, request) => MoveList(list, request.Count));
        KeyMap.Map<ListBox>("list", "k", "Previous item", (list, request) => MoveList(list, -request.Count));
        KeyMap.Map<ListBox>("list", "gg", "First item", (list, _) => SelectListIndex(list, 0));
        KeyMap.Map<ListBox>("list", "G", "Last item", (list, _) => SelectListIndex(list, list.ItemCount - 1));

        KeyMap.Map<ListBox>("item-tabs", "<CR>", "Open item", (_, request) => WindowOf(request)?.OpenSelectedTab() ?? false);
        KeyMap.Map<ListBox>("item-tabs", ",p", "Pin or unpin item", (list, request) => WindowOf(request)?.TogglePinnedFromKey(list) ?? false);
        KeyMap.Map<ListBox>("item-tabs", ",J", "Move pinned item down", (list, request) => WindowOf(request)?.MoveSelectedPin(list, 1) ?? false);
        KeyMap.Map<ListBox>("item-tabs", ",K", "Move pinned item up", (list, request) => WindowOf(request)?.MoveSelectedPin(list, -1) ?? false);

        KeyMap.Map<ListBox>("review-files", "<CR>", "Open file or fold directory", (_, request) => WindowOf(request)?.OpenReviewPageFromKey() ?? false);
        KeyMap.Map<ListBox>("review-files", "l", "Expand directory", (_, request) => WindowOf(request)?.MoveInReviewTree(expand: true) ?? false);
        KeyMap.Map<ListBox>("review-files", "h", "Collapse directory or go to parent", (_, request) => WindowOf(request)?.MoveInReviewTree(expand: false) ?? false);
        KeyMap.Map<ListBox>("review-files", "za", "Toggle directory", (_, request) => WindowOf(request)?.ToggleReviewDirectory() ?? false);
        KeyMap.Map<ListBox>("review-files", "<Space>", "Toggle directory", (_, request) => WindowOf(request)?.ToggleReviewDirectory() ?? false);
        KeyMap.Map<ListBox>("review-files", "\\rm", "Mark file viewed", (_, request) => WindowOf(request)?.ToggleViewedFromKey() ?? false);
        // The file list has no changes of its own, so the change keys go to the diff, where its cursor already is.
        KeyMap.Map<ListBox>("review-files", "\\j", "Focus the diff", (_, request) => WindowOf(request)?.FocusPane(Pane.Document) ?? false);
        KeyMap.Map<ListBox>("review-files", "\\k", "Focus the diff", (_, request) => WindowOf(request)?.FocusPane(Pane.Document) ?? false);

        KeyMap.Map<Control>("diff", "\\ca", "Add comment", (_, request) => WindowOf(request)?.StartNewCommentFromKey() ?? false);
        KeyMap.Map<Control>("diff", "\\rm", "Mark file viewed", (_, request) => WindowOf(request) is { } window && window.ToggleViewed(window._shownReview?.ActivePage));

        foreach (var mode in (KeyMode[])[KeyMode.Normal, KeyMode.Insert])
        {
            KeyMap.Map<ReviewWindow>("global", "<C-b>", "Toggle sidebar", (window, _) => window.ToggleSidebarFromKey(), mode);
            KeyMap.Map<ReviewWindow>("global", "<C-h>", "Focus sidebar", (window, _) => window.FocusPane(Pane.Sidebar), mode);
            KeyMap.Map<ReviewWindow>("global", "<C-l>", "Focus document", (window, _) => window.FocusPane(Pane.Document), mode);
            KeyMap.Map<ReviewWindow>("global", "<M-h>", "Focus pane to the left", (window, _) => window.FocusNeighborPane(-1), mode);
            KeyMap.Map<ReviewWindow>("global", "<M-l>", "Focus pane to the right", (window, _) => window.FocusNeighborPane(1), mode);
            KeyMap.Map<ReviewWindow>("global", "<M-j>", "Focus output", (window, _) => window.OutputPane.IsVisible && window.FocusPane(Pane.Output), mode);
            KeyMap.Map<ReviewWindow>("global", "<M-k>", "Focus document above output", (window, _) => window.CurrentPane() == Pane.Output && window.FocusPane(Pane.Document), mode);
        }

        KeyMap.Map<ReviewWindow>("global", ",o", "Toggle output", (window, _) => window.ToggleOutput());
        KeyMap.Map<ReviewWindow>("global", "\\J", "Next file", (window, request) => window.MoveReviewFile(request.Count));
        KeyMap.Map<ReviewWindow>("global", "\\K", "Previous file", (window, request) => window.MoveReviewFile(-request.Count));
        MapGoToKeys();
        MapNeovimKeys();
        MapReviewKeys();
    }

    private enum Pane
    {
        Sidebar,
        Files,
        Document,
        Comments,
        Output,
    }

    private static ReviewWindow? WindowOf(KeyRequest request) => request.Router.Top as ReviewWindow;

    private static bool MoveList(ListBox list, int delta)
    {
        if (list.ItemCount == 0)
            return false;

        return SelectListIndex(list, Math.Clamp(Math.Max(list.SelectedIndex, 0) + (list.SelectedIndex < 0 ? 0 : delta), 0,
            list.ItemCount - 1));
    }

    private static bool SelectListIndex(ListBox list, int index)
    {
        if (index < 0 || index >= list.ItemCount)
            return false;

        list.SelectedIndex = index;
        list.ScrollIntoView(index);
        if (list.ContainerFromIndex(index) is { } container)
            container.Focus(NavigationMethod.Directional);
        return true;
    }

    private void InitializeKeys()
    {
        KeyRouter.SetContext(ItemTabs, "list item-tabs");
        KeyRouter.SetContext(ReviewFiles, "list review-files");
        KeyRouter.SetContext(Diff, "document diff");
        KeyRouter.SetContext(OutputView, "document output");
        InitializeOutput();
        InitializeGoTo();
        var router = KeyRouter.For(this);
        if (Content is Control root)
            router.Listen(root);
        router.HintsChanged += ShowKeyHints;
    }

    private void ShowKeyHints(KeyHints? hints)
    {
        KeyHintsPanel.IsVisible = hints is { Items.Count: > 0 };
        KeyHintsItems.Children.Clear();
        if (hints is not { Items.Count: > 0 })
            return;

        KeyHintsTitle.Text = hints.Prefix.Length == 0 ? "KEYMAPS"
            : hints.Group is { } group ? $"{hints.Prefix}  {group.ToUpperInvariant()}" : hints.Prefix;
        foreach (var hint in hints.Items)
        {
            KeyHintsItems.Children.Add(new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 8,
                Margin = new(0, 2, 12, 2),
                Children =
                {
                    new TextBlock
                    {
                        Text = hint.Keys,
                        MinWidth = 44,
                        FontFamily = (Avalonia.Media.FontFamily)this.FindResource("CodeFont")!,
                        Foreground = (Avalonia.Media.IBrush)this.FindResource(hint.IsGroup ? "Blue" : "Yellow")!,
                    },
                    new TextBlock
                    {
                        Text = hint.IsGroup ? $"+{hint.Description}" : hint.Description,
                        Foreground = (Avalonia.Media.IBrush)this.FindResource(hint.IsGroup ? "Blue" : "Base05")!,
                        TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis,
                        MaxWidth = 180,
                    },
                },
            });
        }
    }

    private bool IsWorkspaceShown => ReviewPage.IsVisible && WorkspacePage.IsVisible;

    private bool OpenSelectedTab()
    {
        if (ItemTabs.SelectedItem is null)
            return false;

        _ = OpenItemTabAsync(ItemTabs.SelectedItem);
        return true;
    }

    private bool MoveSelectedPin(ListBox list, int direction)
    {
        if (!IsPinned(list.SelectedItem))
            return false;

        _ = MovePinnedAsync(list, list.SelectedItem!, direction);
        return true;
    }

    private bool OpenReviewPageFromKey()
    {
        if (ReviewFiles.SelectedItem is null)
            return false;

        OpenSelectedReviewPage();
        return true;
    }

    private bool ToggleReviewDirectory()
    {
        if (ReviewFiles.SelectedItem is not ReviewBrowserItem { IsDirectory: true })
            return false;

        OpenSelectedReviewPage();
        return true;
    }

    private bool StartNewCommentFromKey()
    {
        if (_shownReview is not { ActivePage.IsOverview: false })
            return false;

        StartNewComment();
        return true;
    }

    /// <summary>Opens the next or previous file page in the review, skipping directories.</summary>
    private bool MoveReviewFile(int delta)
    {
        if (!IsWorkspaceShown || _shownReview is null || !ReviewBrowser.IsVisible)
            return false;

        var items = ReviewFiles.Items.Cast<ReviewBrowserItem>().ToList();
        var files = items.Where(item => !item.IsDirectory && !item.IsOverview).ToList();
        if (files.Count == 0)
            return true;

        var current = _shownReview.ActivePage;
        var index = files.FindIndex(item => item.Path == current.Path && !current.IsOverview);
        var next = index < 0
            ? (delta > 0 ? 0 : files.Count - 1)
            : Math.Clamp(index + delta, 0, files.Count - 1);
        if (index == next)
        {
            Status.Text = delta > 0 ? "This is the last file." : "This is the first file.";
            return true;
        }

        ReviewFiles.SelectedItem = files[next];
        ReviewFiles.ScrollIntoView(files[next]);
        OpenSelectedReviewPage();
        return true;
    }

    private bool ToggleSidebarFromKey()
    {
        if (!IsWorkspaceShown)
            return false;

        SidebarToggle.IsChecked = SidebarToggle.IsChecked != true;
        UpdateSidebarVisibility();
        return true;
    }

    private IEnumerable<Pane> VisiblePanes()
    {
        if (Sidebar.IsVisible)
            yield return Pane.Sidebar;
        if (ReviewBrowser.IsVisible && DiffPane.IsEffectivelyVisible)
            yield return Pane.Files;
        yield return Pane.Document;
        if (CommentsPane.IsVisible && DiffPane.IsEffectivelyVisible)
            yield return Pane.Comments;
    }

    private Pane CurrentPane()
    {
        var focused = FocusManager?.GetFocusedElement() as Avalonia.Visual;
        bool Inside(Control pane) => focused is not null && (focused == pane || focused.FindAncestorOfType<Control>() is not null
            && focused.GetVisualAncestors().Contains(pane));
        if (Inside(Sidebar))
            return Pane.Sidebar;
        if (Inside(ReviewBrowser))
            return Pane.Files;
        if (Inside(CommentsPane))
            return Pane.Comments;
        if (Inside(OutputPane))
            return Pane.Output;
        return Pane.Document;
    }

    private bool FocusNeighborPane(int direction)
    {
        if (!IsWorkspaceShown)
            return false;

        var panes = VisiblePanes().ToList();
        var current = CurrentPane();
        var index = panes.IndexOf(current == Pane.Output ? Pane.Document : current);
        var next = Math.Clamp((index < 0 ? panes.IndexOf(Pane.Document) : index) + direction, 0, panes.Count - 1);
        return FocusPane(panes[next]);
    }

    private bool FocusPane(Pane pane)
    {
        if (!IsWorkspaceShown)
            return false;

        switch (pane)
        {
            case Pane.Sidebar:
                FocusSidebar();
                break;
            case Pane.Files:
                FocusList(ReviewFiles);
                break;
            case Pane.Comments:
                if (CommentsContent.GetVisualDescendants().OfType<InputElement>()
                    .FirstOrDefault(element => element.Focusable && element.IsEffectivelyVisible) is { } first)
                    first.Focus(NavigationMethod.Directional);
                else
                    CommentsScroll.Focus(NavigationMethod.Directional);
                break;
            case Pane.Output:
                ShowOutput();
                break;
            default:

                Control target = IssuePane.IsVisible ? IssuePane : _showingChat ? Chat : ReviewOverview.IsVisible ? ReviewOverview : Diff;
                target.Focusable = true;
                return target.Focus(NavigationMethod.Directional);
        }

        return true;
    }
}
