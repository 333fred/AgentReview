using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using CopilotWorkspaces.Core;

namespace CopilotWorkspaces.Desktop;

/// <summary>
/// Pinned items keep the order they have in the workspace. They move with Shift+J/K or by dragging, within their
/// repository's group. Workspaces reorder by dragging them in the rail.
/// </summary>
public sealed partial class ReviewWindow
{
    private ItemDrag? _drag;

    private sealed class ItemDrag(ListBox list, object item, Point start)
    {
        public ListBox List { get; } = list;
        public object Item { get; } = item;
        public Point Start { get; } = start;
        public bool Active { get; set; }
        public ListBoxItem? Target { get; set; }
        public bool After { get; set; }
    }

    private static bool IsPinned(object? item) => item is PullRequest { IsPinned: true } or Issue { IsPinned: true }
        or CopilotSession { IsPinned: true };

    private static bool IsDraggable(object? item) => IsPinned(item) || item is WorkspaceEntry;

    private bool CanDropOn(object item, object target) => !ReferenceEquals(target, item) &&
        (item is WorkspaceEntry ? target is WorkspaceEntry : IsPinned(target) && SameGroup(item, target));

    /// <summary>Moves a workspace to just before or after another in the rail.</summary>
    internal async Task MoveWorkspaceAsync(WorkspaceEntry workspace, WorkspaceEntry target, bool after)
    {
        if (_changingSettings)
        {
            return;
        }

        var moved = false;
        if (!await RunSettingsChangeAsync(async () =>
            {
                if (workspace.Id == target.Id || _catalog.Workspaces.All(existing => existing.Id != workspace.Id)
                    || _catalog.Workspaces.All(existing => existing.Id != target.Id))
                {
                    return;
                }

                moved = true;
                await SaveCatalogAsync(_catalog.MoveWorkspace(workspace.Id, target.Id, after), _activeWorkspace?.Id,
                    (SavedWorkspaces.SelectedItem as WorkspaceEntry)?.Id);
            }))
        {
            Status.Text = $"Couldn't move {workspace.Name}: {SettingsStatus.Text}";
            return;
        }

        if (moved)
        {
            var active = _activeWorkspace?.Id;
            _activeWorkspace = _savedWorkspaces.FirstOrDefault(entry => entry.Id == active);
            Status.Text = $"Moved {workspace.Name} {(after ? "after" : "before")} {target.Name}.";
        }
    }

    private void RegisterItemDrag(ListBox list)
    {
        list.AddHandler(PointerPressedEvent, StartItemDrag, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        list.AddHandler(PointerMovedEvent, ContinueItemDrag, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        list.AddHandler(PointerReleasedEvent, FinishItemDrag, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    /// <summary>Moves a pinned item past its pinned neighbor in the given direction.</summary>
    internal async Task MovePinnedAsync(ListBox list, object item, int direction)
    {
        var index = list.Items.IndexOf(item);
        var neighbor = index + direction;
        if (IsPinned(item) && neighbor >= 0 && neighbor < list.ItemCount && IsPinned(list.Items[neighbor])
            && SameGroup(item, list.Items[neighbor]!))
        {
            await MoveItemAsync(item, list.Items[neighbor]!, after: direction > 0);
        }
    }

    /// <summary>Moves a pinned item to just before or after another pinned item of the shown workspace.</summary>
    internal async Task MoveItemAsync(object item, object target, bool after)
    {
        // A move made while a save is running is dropped rather than reported, since key repeat outpaces saves.
        if (_changingSettings || ShownWorkspaceRecord is not { } shown || DescribeItem(item) is not { } moving
            || DescribeItem(target) is not { } anchor)
        {
            return;
        }

        var moved = false;
        if (!await RunSettingsChangeAsync(async () =>
            {
                var current = _catalog.Workspaces.FirstOrDefault(workspace => workspace.Id == shown.Id);
                var from = current?.Items.FirstOrDefault(existing => WorkspaceCatalog.SameTarget(existing, moving.Item));
                var to = current?.Items.FirstOrDefault(existing => WorkspaceCatalog.SameTarget(existing, anchor.Item));
                if (from is null || to is null || from.Id == to.Id)
                {
                    return;
                }

                moved = true;
                await SaveCatalogAsync(_catalog.MoveItem(shown.Id, from.Id, to.Id, after), _activeWorkspace?.Id,
                    (SavedWorkspaces.SelectedItem as WorkspaceEntry)?.Id);
            }))
        {
            Status.Text = $"Couldn't reorder {shown.Name}: {SettingsStatus.Text}";
            return;
        }

        if (moved)
        {
            var active = _activeWorkspace?.Id;
            _activeWorkspace = _savedWorkspaces.FirstOrDefault(entry => entry.Id == active);
            RefreshShownItems();
            Status.Text = $"Moved {moving.Label} {(after ? "after" : "before")} {anchor.Label}.";
        }
    }

    /// <summary>Pinned pull requests and issues reorder within their repository; sessions reorder freely.</summary>
    private bool SameGroup(object item, object other) => item is CopilotSession && other is CopilotSession
        || item.GetType() == other.GetType() && DescribeItem(item)?.Repository == DescribeItem(other)?.Repository;

    private void StartItemDrag(object? sender, PointerPressedEventArgs args)
    {
        EndItemDrag();
        if (sender is ListBox list && args.GetCurrentPoint(list).Properties.IsLeftButtonPressed
            && RowAt(list, args) is { DataContext: { } item } && IsDraggable(item))
        {
            if (list == WorkspaceRail)
            {
                // Selecting a workspace switches to it, so the rail selects on release, once it's clear this isn't a drag.
                args.Handled = true;
                args.Pointer.Capture(list);
            }

            _drag = new ItemDrag(list, item, args.GetPosition(list));
        }
    }

    private void ContinueItemDrag(object? sender, PointerEventArgs args)
    {
        if (_drag is not { } drag || sender != drag.List)
        {
            return;
        }

        if (!args.GetCurrentPoint(drag.List).Properties.IsLeftButtonPressed)
        {
            EndItemDrag();
            return;
        }

        var position = args.GetPosition(drag.List);
        if (!drag.Active)
        {
            var moved = position - drag.Start;
            if (Math.Abs(moved.X) + Math.Abs(moved.Y) < 6)
            {
                return;
            }

            drag.Active = true;
            drag.List.Cursor = new Cursor(StandardCursorType.DragMove);
        }

        var row = RowAt(drag.List, args);
        var valid = row is { DataContext: { } target } && CanDropOn(drag.Item, target);
        var after = valid && args.GetPosition(row!).Y > row!.Bounds.Height / 2;
        if (drag.Target != row || drag.After != after)
        {
            SetDropMarker(drag.Target, null);
            drag.Target = valid ? row : null;
            drag.After = after;
            SetDropMarker(drag.Target, after);
        }

        args.Handled = true;
    }

    private async void FinishItemDrag(object? sender, PointerReleasedEventArgs args)
    {
        if (_drag is not { Active: true } drag)
        {
            var pressed = _drag;
            _drag = null;
            if (pressed is { Item: WorkspaceEntry chosen } && sender == WorkspaceRail)
            {
                args.Handled = true;
                if (RowAt(WorkspaceRail, args)?.DataContext == chosen)
                {
                    if (WorkspaceRail.SelectedItem == chosen)
                    {
                        ShowSettings(false);
                    }
                    else
                    {
                        WorkspaceRail.SelectedItem = chosen;
                    }
                }
            }

            return;
        }

        var target = drag.Target?.DataContext;
        var after = drag.After;
        EndItemDrag();
        args.Handled = true;
        if (drag.Item is WorkspaceEntry workspace && target is WorkspaceEntry anchor)
        {
            await MoveWorkspaceAsync(workspace, anchor, after);
        }
        else if (target is not null)
        {
            await MoveItemAsync(drag.Item, target, after);
        }
    }

    private void EndItemDrag()
    {
        if (_drag is { } drag)
        {
            SetDropMarker(drag.Target, null);
            drag.List.Cursor = null;
            _drag = null;
        }
    }

    private static void SetDropMarker(ListBoxItem? row, bool? after)
    {
        if (row is null)
        {
            return;
        }

        row.Classes.Set("dropBefore", after == false);
        row.Classes.Set("dropAfter", after == true);
    }

    private static ListBoxItem? RowAt(ListBox list, PointerEventArgs args) =>
        (list.InputHitTest(args.GetPosition(list)) as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
}
