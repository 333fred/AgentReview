using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AgentReview.Core.Layout;

namespace AgentReview.Desktop.Docking;

/// <summary>
/// Lays out a window's panes as a <see cref="DockLayout"/>: splits with draggable dividers, whose leaves are tab groups.
/// Each pane's content keeps its own parent, a frame the host moves between groups, so named controls and their
/// bindings survive rearranging. A pane shows while its content is visible, so hiding the content (a file list with no
/// pull request, say) takes its tab away, and a group without tabs to show takes no space.
/// </summary>
public sealed class DockHost : Panel
{
    private const double DragThreshold = 6;
    private const double EdgeZone = 28;
    private const double OuterEdgeZone = 6;
    private const double MinimumPaneSize = 90;

    private readonly Dictionary<string, DockPane> _panes = new(StringComparer.Ordinal);
    private readonly List<GroupView> _groups = [];
    private readonly Canvas _overlay = new() { IsHitTestVisible = false, ZIndex = 10 };
    private readonly Border _preview = new() { IsVisible = false, Classes = { "dockPreview" } };
    private Control? _root;
    private string? _signature;
    private int _generation;

    private string? _maximized;
    private string? _focusedPane;
    private TabDrag? _drag;

    public DockHost()
    {
        _overlay.Children.Add(_preview);
        Children.Add(_overlay);
        AddHandler(GotFocusEvent, (_, args) => FocusEntered(args.Source as Visual), RoutingStrategies.Bubble, handledEventsToo: true);
    }

    public DockLayout Layout { get; private set; } = new(new DockGroup("g1", [], null));

    /// <summary>Raised when the user rearranges or resizes the panes.</summary>
    public event Action<DockLayout>? LayoutChanged;

    /// <summary>Raised after updating which panes are shown, including when a group is maximized or restored.</summary>
    internal event Action? PanesRefreshed;

    /// <summary>Raised when keyboard focus enters a pane.</summary>
    public event Action<string>? PaneFocused;

    /// <summary>Focuses a pane's content, returning whether it took focus. Without it, the host focuses the first control that can.</summary>
    public Func<string, bool>? FocusContent { get; set; }

    public IReadOnlyCollection<string> Panes => _panes.Keys;

    /// <summary>The pane keyboard focus last entered, if any.</summary>
    public string? FocusedPane => _focusedPane;

    /// <summary>The group that fills the host until restored, if any.</summary>
    public string? Maximized => _maximized;

    /// <summary>The groups on screen, in layout order.</summary>
    public IReadOnlyList<DockGroup> ShownGroups => [.. _groups.Select(view => view.Group)];

    /// <param name="transient">
    /// Whether closing the pane removes it, as for an editor opened beside the others, rather than leaving it to reopen.
    /// </param>
    public void Register(string id, string title, Control content, bool closable = true, bool transient = false)
    {
        Detach(content);
        var pane = new DockPane(id, title, content, closable, transient);
        _panes[id] = pane;
        pane.VisibilityChanged = (_, args) =>
        {
            if (args.Property == IsVisibleProperty)
                Refresh();
        };
        content.PropertyChanged += pane.VisibilityChanged;
    }

    /// <summary>Raised when a transient pane closes, after it's gone from the layout and the host.</summary>
    public event Action<string>? PaneRemoved;

    /// <summary>Forgets a pane, taking it out of the layout without raising <see cref="LayoutChanged"/>.</summary>
    public void Unregister(string id)
    {
        if (!_panes.Remove(id, out var pane))
            return;
        pane.Content.PropertyChanged -= pane.VisibilityChanged;
        Detach(pane.Frame);
        pane.Frame.Child = null;
        if (_focusedPane == id)
            _focusedPane = null;
        Layout = Layout.Remove(id);
        Refresh();
    }

    public string? TitleOf(string id) => _panes.TryGetValue(id, out var pane) ? pane.DisplayTitle : null;

    public void SetTitle(string id, string title, bool dirty = false)
    {
        if (!_panes.TryGetValue(id, out var pane) || (pane.Title == title && pane.IsDirty == dirty))
            return;
        pane.Title = title;
        pane.IsDirty = dirty;
        if (pane.TitleText is { } text)
            text.Text = title;
        if (pane.DirtyMark is { } marker)
            marker.IsVisible = dirty;
        if (pane.Tab is { } tab)
            AutomationProperties.SetName(tab, pane.DisplayTitle);
    }

    /// <summary>Replaces the layout without raising <see cref="LayoutChanged"/>, as when a workspace's own one loads.</summary>
    public void SetLayout(DockLayout layout)
    {
        Layout = layout;
        _maximized = null;
        Refresh();
    }

    /// <summary>Applies a change the user made, and raises <see cref="LayoutChanged"/>.</summary>
    public void Commit(DockLayout layout)
    {
        if (ReferenceEquals(layout, Layout))
            return;
        Layout = layout;
        if (_maximized is { } maximized && Layout.Group(maximized) is null)
            _maximized = null;
        Refresh();
        LayoutChanged?.Invoke(Layout);
    }

    /// <summary>Whether a pane has content to show, regardless of whether it's closed or behind another tab.</summary>
    public bool IsAvailable(string id) => _panes.TryGetValue(id, out var pane) && pane.Content.IsVisible;

    /// <summary>Whether a pane is on screen: available, open, its group's shown tab, and its group laid out.</summary>
    public bool IsShown(string id) => _panes.TryGetValue(id, out var pane) && pane.Frame.IsVisible
        && pane.Frame.GetVisualParent() is not null;

    /// <summary>Shows a pane in its group, reopening it if it was closed. Reopening is a change the user made.</summary>
    public void Activate(string id)
    {
        if (Layout.GroupOf(id) is not { } group)
            return;
        if (_maximized is { } maximized && maximized != group.Id)
            _maximized = null;
        if (Layout.IsClosed(id))
        {
            Commit(Layout.Activate(id));
            return;
        }

        if (group.Active != id)
            Layout = Layout.Activate(id);
        Refresh();
    }

    /// <summary>Shows a pane and puts keyboard focus in it.</summary>
    public bool FocusPane(string id)
    {
        if (!IsAvailable(id))
            return false;
        Activate(id);
        if (!IsShown(id))
            return false;
        if (FocusContent?.Invoke(id) == true)
            return true;
        return _panes[id].Content.GetVisualDescendants().OfType<InputElement>()
            .FirstOrDefault(element => element.Focusable && element.IsEffectivelyVisible)?.Focus(NavigationMethod.Directional) == true;
    }

    public bool IsClosable(string id) => _panes.TryGetValue(id, out var pane) && pane.Closable;

    /// <summary>Whether part of the layout takes space on screen: some group in it has a tab to show.</summary>
    public bool IsRendered(DockNode node) => node switch
    {
        DockGroup group => VisiblePanes(group).Count > 0,
        DockSplit split => split.Children.Any(IsRendered),
        _ => false,
    };

    /// <summary>
    /// Closes a pane. When focus was in it, focus moves to the tab its group shows next, or else to
    /// <see cref="FallbackPane"/>.
    /// </summary>
    public void Close(string id)
    {
        if (!IsClosable(id))
            return;
        var focusedPane = PaneOf(TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual);
        // Focus outside every pane, as on a tab's close button, still belongs to the pane it was last in.
        var hadFocus = (focusedPane ?? _focusedPane) == id;
        var group = Layout.GroupOf(id)?.Id;
        if (_panes[id].Transient)
        {
            Commit(Layout.Remove(id));
            Unregister(id);
            PaneRemoved?.Invoke(id);
        }
        else
        {
            Commit(Layout.Close(id));
        }

        if (!hadFocus)
            return;
        var next = group is not null && Layout.Group(group) is { } after ? ShownPane(after) : null;
        if (next is null || next == id || !FocusPane(next))
        {
            if (FallbackPane is { } fallback)
                FocusPane(fallback);
        }
    }

    /// <summary>The pane focus moves to when the one it's in closes and its group has nothing else to show.</summary>
    public string? FallbackPane { get; set; }

    public void ToggleMaximized(string groupId)
    {
        _maximized = _maximized == groupId ? null : groupId;
        Refresh();
    }

    /// <summary>The panes a group shows tabs for, in order.</summary>
    public IReadOnlyList<string> VisiblePanes(DockGroup group) =>
        [.. group.Panes.Where(id => IsAvailable(id) && !Layout.IsClosed(id))];

    /// <summary>The pane a group shows: its active one when that has a tab, or else its first tab.</summary>
    public string? ShownPane(DockGroup group)
    {
        var visible = VisiblePanes(group);
        return group.Active is { } active && visible.Contains(active) ? active : visible.FirstOrDefault();
    }

    /// <summary>The group on screen nearest a group's side, preferring the one that overlaps it most.</summary>
    public DockGroup? Neighbor(string groupId, DockSide side)
    {
        if (_groups.FirstOrDefault(view => view.Group.Id == groupId) is not { } from)
            return null;
        var origin = BoundsOf(from.View);
        GroupView? best = null;
        var bestOverlap = 0.0;
        var bestDistance = double.MaxValue;
        foreach (var view in _groups)
        {
            if (view == from)
                continue;
            var bounds = BoundsOf(view.View);
            var (distance, overlap) = side switch
            {
                DockSide.Left => (origin.Left - bounds.Right, Overlap(origin.Top, origin.Bottom, bounds.Top, bounds.Bottom)),
                DockSide.Right => (bounds.Left - origin.Right, Overlap(origin.Top, origin.Bottom, bounds.Top, bounds.Bottom)),
                DockSide.Top => (origin.Top - bounds.Bottom, Overlap(origin.Left, origin.Right, bounds.Left, bounds.Right)),
                _ => (bounds.Top - origin.Bottom, Overlap(origin.Left, origin.Right, bounds.Left, bounds.Right)),
            };
            if (distance < -2 || overlap <= 0)
                continue;
            if (distance < bestDistance - 2 || Math.Abs(distance - bestDistance) <= 2 && overlap > bestOverlap)
            {
                best = view;
                bestDistance = distance;
                bestOverlap = overlap;
            }
        }

        return best?.Group;

        static double Overlap(double start, double end, double otherStart, double otherEnd) =>
            Math.Min(end, otherEnd) - Math.Max(start, otherStart);
    }

    /// <summary>Lays out the current layout again if the panes it shows have changed, and shows each group's active tab.</summary>
    public void Refresh()
    {
        var signature = Signature();
        if (signature == _signature)
            UpdateGroups();
        else
        {
            _signature = signature;
            Rebuild();
        }
        PanesRefreshed?.Invoke();
    }


    /// <summary>What the host lays out: the visible tree, its tab placement, and its sizes.</summary>
    private string Signature()
    {
        var builder = new System.Text.StringBuilder();
        builder.Append(_maximized).Append('|');
        Append(Layout.Root);
        return builder.ToString();

        void Append(DockNode node)
        {
            switch (node)
            {
                case DockGroup group:
                    var visible = VisiblePanes(group);
                    if (visible.Count == 0)
                        return;
                    builder.Append('[').Append(group.Id).Append(group.Tabs == DockTabs.Bottom ? '_' : ':').AppendJoin(',', visible).Append(']');
                    break;
                case DockSplit split:
                    builder.Append(split.Axis == SplitAxis.Row ? "r(" : "c(");
                    for (var i = 0; i < split.Children.Count; i++)
                    {
                        builder.Append(split.Weights[i].ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append(' ');
                        Append(split.Children[i]);
                        builder.Append(';');
                    }

                    builder.Append(')');
                    break;
            }
        }
    }

    private void Rebuild()
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
        _generation++;
        foreach (var pane in _panes.Values)
            Detach(pane.Frame);
        _groups.Clear();
        if (_root is not null)
            Children.Remove(_root);

        var maximized = _maximized is { } id && Layout.Group(id) is { } group && VisiblePanes(group).Count > 0 ? group : null;
        if (maximized is null)
            _maximized = null;
        _root = maximized is not null ? RenderGroup(maximized) : Render(Layout.Root, []);
        if (_root is not null)
            Children.Insert(0, _root);
        UpdateGroups();

        // Moving a frame takes focus from whatever was in it; give it back once it's laid out again.
        if (focused is not null && !focused.IsFocused)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (TopLevel.GetTopLevel(focused) is { FocusManager: { } focus } && focused.IsEffectivelyVisible
                    && focus.GetFocusedElement() is null or DockHost)
                    focused.Focus();
            }, DispatcherPriority.Loaded);
        }
    }

    private Control? Render(DockNode node, List<int> path)
    {
        switch (node)
        {
            case DockGroup group:
                return VisiblePanes(group).Count > 0 ? RenderGroup(group) : null;
            case DockSplit split:
                var children = new List<(Control Control, int Index)>();
                for (var i = 0; i < split.Children.Count; i++)
                {
                    if (Render(split.Children[i], [.. path, i]) is { } child)
                        children.Add((child, i));
                }

                return children.Count switch
                {
                    0 => null,
                    1 => children[0].Control,
                    _ => RenderSplit(split, path, children),
                };
            default:
                return null;
        }
    }

    private Grid RenderSplit(DockSplit split, List<int> path, List<(Control Control, int Index)> children)
    {
        var grid = new Grid();
        var generation = _generation;
        var row = split.Axis == SplitAxis.Row;
        var weights = split.Weights.ToArray();
        for (var i = 0; i < children.Count; i++)
        {
            if (i > 0)
            {
                // A one-pixel divider, with a wider handle over it to grab.
                AddDefinition(new GridLength(1));
                Place(new Border { Background = Brush("Line") }, i * 2 - 1);
                var handle = new Thumb
                {
                    Classes = { "dockSplitter" },
                    Cursor = new Cursor(row ? StandardCursorType.SizeWestEast : StandardCursorType.SizeNorthSouth),
                    Margin = row ? new Thickness(-3, 0) : new Thickness(0, -3),
                    ZIndex = 1,
                };
                Place(handle, i * 2 - 1);
                var before = children[i - 1].Index;
                var after = children[i].Index;
                var beforeDefinition = i * 2 - 2;
                var afterDefinition = i * 2;
                handle.DragDelta += (_, args) => DragDivider(grid, row, beforeDefinition, afterDefinition, before, after, weights,
                    row ? args.Vector.X : args.Vector.Y);
                handle.DragCompleted += (_, _) =>
                {
                    // A rebuild detaching the handle mid-drag completes it, against a layout it no longer shows.
                    if (generation != _generation)
                        return;
                    var next = Layout.WithWeights(path, weights);
                    if (!ReferenceEquals(next, Layout))
                    {
                        Layout = next;
                        _signature = Signature();
                        LayoutChanged?.Invoke(Layout);
                    }
                };
            }

            AddDefinition(new GridLength(weights[children[i].Index], GridUnitType.Star));
            Place(children[i].Control, i * 2);
        }

        return grid;

        void AddDefinition(GridLength length)
        {
            if (row)
                grid.ColumnDefinitions.Add(new ColumnDefinition(length) { MinWidth = length.IsStar ? MinimumPaneSize : 0 });
            else
                grid.RowDefinitions.Add(new RowDefinition(length) { MinHeight = length.IsStar ? MinimumPaneSize : 0 });
        }

        void Place(Control control, int index)
        {
            if (row)
                Grid.SetColumn(control, index);
            else
                Grid.SetRow(control, index);
            grid.Children.Add(control);
        }
    }

    private static void DragDivider(Grid grid, bool row, int beforeDefinition, int afterDefinition, int before, int after,
        double[] weights, double delta)
    {
        double Size(int definition) => row ? grid.ColumnDefinitions[definition].ActualWidth : grid.RowDefinitions[definition].ActualHeight;
        var beforeSize = Size(beforeDefinition);
        var afterSize = Size(afterDefinition);
        var total = beforeSize + afterSize;
        if (total <= 2 * MinimumPaneSize)
            return;
        var resized = Math.Clamp(beforeSize + delta, MinimumPaneSize, total - MinimumPaneSize);
        var weight = weights[before] + weights[after];
        weights[before] = weight * resized / total;
        weights[after] = weight - weights[before];
        if (row)
        {
            grid.ColumnDefinitions[beforeDefinition].Width = new GridLength(weights[before], GridUnitType.Star);
            grid.ColumnDefinitions[afterDefinition].Width = new GridLength(weights[after], GridUnitType.Star);
        }
        else
        {
            grid.RowDefinitions[beforeDefinition].Height = new GridLength(weights[before], GridUnitType.Star);
            grid.RowDefinitions[afterDefinition].Height = new GridLength(weights[after], GridUnitType.Star);
        }
    }

    private Control RenderGroup(DockGroup group)
    {
        var bottom = group.Tabs == DockTabs.Bottom;
        var tabs = new StackPanel { Orientation = Orientation.Horizontal };
        var strip = new Border
        {
            Classes = { "dockTabs" },
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = tabs,
            },
        };
        if (bottom)
            strip.Classes.Add("bottom");
        var content = new Panel();
        var view = new Grid { RowDefinitions = new RowDefinitions(bottom ? "*,Auto" : "Auto,*") };
        Grid.SetRow(strip, bottom ? 1 : 0);
        Grid.SetRow(content, bottom ? 0 : 1);
        view.Children.Add(content);
        view.Children.Add(strip);

        var groupView = new GroupView(group, view, strip, tabs);
        foreach (var id in VisiblePanes(group))
        {
            var pane = _panes[id];
            content.Children.Add(pane.Frame);
            tabs.Children.Add(CreateTab(pane, groupView));
        }

        _groups.Add(groupView);
        return view;
    }

    private Border CreateTab(DockPane pane, GroupView group)
    {
        var title = new TextBlock { Text = pane.Title, Classes = { "dockTabTitle" }, VerticalAlignment = VerticalAlignment.Center };
        var marker = new TextBlock
        {
            Text = "[+]", Classes = { "dockTabTitle" }, VerticalAlignment = VerticalAlignment.Center,
            IsVisible = pane.IsDirty, TextTrimming = TextTrimming.None,
        };
        pane.TitleText = title;
        pane.DirtyMark = marker;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { title, marker } };
        if (pane.Closable)
        {
            var close = new Button { Content = "×", Classes = { "dockTabClose" }, Focusable = false };
            ToolTip.SetTip(close, "Close (Ctrl+W c)");
            AutomationProperties.SetName(close, $"Close {pane.Title}");
            close.Click += (_, args) =>
            {
                args.Handled = true;
                Close(pane.Id);
            };
            row.Children.Add(close);
        }

        var tab = new Border { Classes = { "dockTab" }, Child = row, Tag = pane.Id };
        pane.Tab = tab;
        if (group.Group.Tabs == DockTabs.Bottom)
            tab.Classes.Add("bottom");
        AutomationProperties.SetName(tab, pane.DisplayTitle);
        tab.ContextRequested += (_, args) =>
        {
            args.Handled = true;
            TabMenu(pane, group.Group).Open(tab);
        };
        tab.PointerPressed += (_, args) =>
        {
            var point = args.GetCurrentPoint(tab);
            if (point.Properties.IsMiddleButtonPressed && pane.Closable)
            {
                args.Handled = true;
                Close(pane.Id);
                return;
            }

            if (!point.Properties.IsLeftButtonPressed)
                return;
            args.Handled = true;
            _drag = new TabDrag(pane.Id, args.GetPosition(this));
            args.Pointer.Capture(tab);
        };
        tab.PointerMoved += (_, args) => DragMoved(args.GetPosition(this));
        tab.PointerReleased += (_, args) =>
        {
            if (_drag is not { } drag || drag.Pane != pane.Id)
                return;
            args.Handled = true;
            // Ending the drag first keeps the capture this releases from cancelling it.
            EndDrag(drop: drag.Dragging);
            args.Pointer.Capture(null);
            if (!drag.Dragging)
                FocusPane(pane.Id);
        };
        tab.PointerCaptureLost += (_, _) => EndDrag(drop: false);
        return tab;
    }

    private ContextMenu TabMenu(DockPane pane, DockGroup group)
    {
        var menu = new ContextMenu();
        void Add(string header, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        var current = Layout.Group(group.Id) ?? group;
        var splittable = current.Panes.Count > 1;
        Add("Split right", () => Commit(Layout.MoveBeside(pane.Id, current.Id, DockSide.Right)), splittable);
        Add("Split down", () => Commit(Layout.MoveBeside(pane.Id, current.Id, DockSide.Bottom)), splittable);
        menu.Items.Add(new Separator());
        Add("Dock left", () => Commit(Layout.MoveToEdge(pane.Id, DockSide.Left)));
        Add("Dock right", () => Commit(Layout.MoveToEdge(pane.Id, DockSide.Right)));
        Add("Dock top", () => Commit(Layout.MoveToEdge(pane.Id, DockSide.Top)));
        Add("Dock bottom", () => Commit(Layout.MoveToEdge(pane.Id, DockSide.Bottom)));
        menu.Items.Add(new Separator());
        Add(current.Tabs == DockTabs.Top ? "Tabs on bottom" : "Tabs on top",
            () => Commit(Layout.SetTabs(current.Id, current.Tabs == DockTabs.Top ? DockTabs.Bottom : DockTabs.Top)));
        Add(_maximized == current.Id ? "Restore" : "Maximize", () => ToggleMaximized(current.Id));
        if (pane.Closable)
            Add("Close", () => Close(pane.Id));
        return menu;
    }

    /// <summary>Shows each group's tab, and marks the tab whose pane has focus.</summary>
    private void UpdateGroups()
    {
        foreach (var view in _groups)
        {
            var current = Layout.Group(view.Group.Id) ?? view.Group;
            view.Group = current;
            var shown = ShownPane(current);
            foreach (var id in VisiblePanes(current))
                _panes[id].Frame.IsVisible = id == shown;
            foreach (var tab in view.Tabs.Children.OfType<Border>())
            {
                var id = (string)tab.Tag!;
                tab.Classes.Set("active", id == shown);
                tab.Classes.Set("focused", id == shown && id == _focusedPane);
            }
        }
    }

    private void FocusEntered(Visual? source)
    {
        var pane = PaneOf(source);
        if (pane is null || pane == _focusedPane)
            return;
        _focusedPane = pane;
        UpdateGroups();
        PaneFocused?.Invoke(pane);
    }

    /// <summary>The pane a control is in, if any.</summary>
    public string? PaneOf(Visual? visual)
    {
        for (var current = visual; current is not null; current = current.GetVisualParent())
        {
            if (current is Border { Tag: DockPane pane } frame && frame == pane.Frame)
                return pane.Id;
        }

        return null;
    }

    // ---- Dragging tabs ----

    private void DragMoved(Point point)
    {
        if (_drag is not { } drag)
            return;
        if (!drag.Dragging)
        {
            if (Math.Abs(point.X - drag.Start.X) < DragThreshold && Math.Abs(point.Y - drag.Start.Y) < DragThreshold)
                return;
            drag.Dragging = true;
        }

        drag.Target = DropTargetAt(point, drag.Pane);
        _preview.IsVisible = drag.Target is not null;
        if (drag.Target is { } target)
        {
            Canvas.SetLeft(_preview, target.Preview.X);
            Canvas.SetTop(_preview, target.Preview.Y);
            _preview.Width = target.Preview.Width;
            _preview.Height = target.Preview.Height;
        }
    }

    private void EndDrag(bool drop)
    {
        if (_drag is not { } drag)
            return;
        _drag = null;
        _preview.IsVisible = false;
        if (!drop || drag.Target is not { } target)
            return;
        Commit(target.Apply(Layout));
        Dispatcher.UIThread.Post(() => FocusPane(drag.Pane), DispatcherPriority.Loaded);
    }

    /// <summary>Where a tab dropped at a point lands, in host coordinates, and the area to preview it in.</summary>
    internal DropTarget? DropTargetAt(Point point, string pane)
    {
        var whole = new Rect(Bounds.Size);
        if (!whole.Contains(point))
            return null;

        // The host's edges dock across its whole height or width. Only the outermost few pixels of them do where tab
        // strips lie along them, so that dropping on the tabs joins their group.
        DockSide? EdgeAt(double zone) => point.X < zone ? DockSide.Left
            : point.X > whole.Width - zone ? DockSide.Right
            : point.Y < zone ? DockSide.Top
            : point.Y > whole.Height - zone ? DockSide.Bottom
            : null;
        if (EdgeAt(OuterEdgeZone) is { } outer)
            return new DropTarget(layout => layout.MoveToEdge(pane, outer), Part(whole, outer, 0.25));

        // Among a group's tabs: join it before the tab under the pointer.
        foreach (var view in _groups)
        {
            if (!BoundsOf(view.Strip).Contains(point))
                continue;
            var group = view.Group.Id;
            var visible = view.Tabs.Children.OfType<Border>().Select(tab => (Id: (string)tab.Tag!, Bounds: BoundsOf(tab)))
                .Where(tab => tab.Id != pane).ToList();
            var before = visible.FirstOrDefault(tab => point.X < tab.Bounds.Center.X).Id;
            var after = visible.LastOrDefault().Id;
            return new DropTarget(layout =>
            {
                if (layout.Group(group) is not { } target)
                    return layout;
                // The model also lists tabs that are closed or have nothing to show, so place it by its neighbors.
                var panes = target.Panes.Where(id => id != pane).ToList();
                var index = before is not null ? panes.IndexOf(before)
                    : after is not null ? panes.IndexOf(after) + 1
                    : panes.Count;
                return layout.MoveToGroup(pane, group, index < 0 ? null : index);
            }, BoundsOf(view.View));
        }

        if (EdgeAt(EdgeZone) is { } side)
            return new DropTarget(layout => layout.MoveToEdge(pane, side), Part(whole, side, 0.25));

        foreach (var view in _groups)
        {
            var bounds = BoundsOf(view.View);
            if (!bounds.Contains(point))
                continue;
            var group = view.Group.Id;
            var x = (point.X - bounds.X) / bounds.Width;
            var y = (point.Y - bounds.Y) / bounds.Height;
            var nearest = Math.Min(Math.Min(x, 1 - x), Math.Min(y, 1 - y));
            if (nearest < 0.25)
            {
                var groupSide = nearest == x ? DockSide.Left : nearest == 1 - x ? DockSide.Right : nearest == y ? DockSide.Top : DockSide.Bottom;
                return new DropTarget(layout => layout.MoveBeside(pane, group, groupSide), Part(bounds, groupSide, 0.5));
            }

            return new DropTarget(layout => layout.MoveToGroup(pane, group), bounds);
        }

        return null;

        static Rect Part(Rect rect, DockSide side, double share) => side switch
        {
            DockSide.Left => rect.WithWidth(rect.Width * share),
            DockSide.Right => new Rect(rect.Right - rect.Width * share, rect.Y, rect.Width * share, rect.Height),
            DockSide.Top => rect.WithHeight(rect.Height * share),
            _ => new Rect(rect.X, rect.Bottom - rect.Height * share, rect.Width, rect.Height * share),
        };
    }

    private Rect BoundsOf(Visual visual) =>
        visual.TranslatePoint(default, this) is { } origin ? new Rect(origin, visual.Bounds.Size) : default;

    private IBrush? Brush(string key) => this.TryFindResource(key, out var value) ? value as IBrush : null;

    private static void Detach(Control control)
    {
        switch (control.Parent)
        {
            case Panel panel:
                panel.Children.Remove(control);
                break;
            case Decorator decorator:
                decorator.Child = null;
                break;
            case ContentControl content:
                content.Content = null;
                break;
        }
    }

    private sealed class DockPane
    {
        public DockPane(string id, string title, Control content, bool closable, bool transient)
        {
            Id = id;
            Title = title;
            Content = content;
            Closable = closable;
            Transient = transient;
            Frame = new Border { Child = content, Tag = this };
        }

        public string Id { get; }

        public string Title { get; set; }

        public bool IsDirty { get; set; }

        public string DisplayTitle => IsDirty ? $"{Title} [+]" : Title;

        public Control Content { get; }

        public bool Closable { get; }

        public bool Transient { get; }

        public EventHandler<AvaloniaPropertyChangedEventArgs>? VisibilityChanged { get; set; }

        public Border Frame { get; }

        public TextBlock? TitleText { get; set; }

        public TextBlock? DirtyMark { get; set; }

        public Border? Tab { get; set; }
    }

    private sealed class GroupView(DockGroup group, Control view, Control strip, StackPanel tabs)
    {
        public DockGroup Group { get; set; } = group;

        public Control View { get; } = view;

        public Control Strip { get; } = strip;

        public StackPanel Tabs { get; } = tabs;
    }

    private sealed class TabDrag(string pane, Point start)
    {
        public string Pane { get; } = pane;

        public Point Start { get; } = start;

        public bool Dragging { get; set; }

        public DropTarget? Target { get; set; }
    }

    internal sealed record DropTarget(Func<DockLayout, DockLayout> Apply, Rect Preview);
}
