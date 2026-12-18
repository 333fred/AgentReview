using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CopilotWorkspaces.Core.Layout;

/// <summary>How a split arranges its children: side by side in a row, or stacked in a column.</summary>
public enum SplitAxis
{
    Row,
    Column,
}

public enum DockTabs
{
    Top,
    Bottom,
}

public enum DockSide
{
    Left,
    Right,
    Top,
    Bottom,
}

public abstract record DockNode;

/// <param name="Weights">Each child's share of the split, relative to the others'.</param>
public sealed record DockSplit(SplitAxis Axis, IReadOnlyList<DockNode> Children, IReadOnlyList<double> Weights) : DockNode;

/// <summary>Panes stacked as tabs, of which <paramref name="Active"/> shows.</summary>
public sealed record DockGroup(string Id, IReadOnlyList<string> Panes, string? Active, DockTabs Tabs = DockTabs.Top) : DockNode;

/// <summary>
/// How a workspace's panes are arranged: a tree of row and column splits whose leaves are tab groups. Every operation
/// returns a new, normalized layout: no empty groups, no splits of one child, and no split directly inside another
/// of the same axis.
/// </summary>
public sealed record DockLayout(DockNode Root)
{
    private static readonly IReadOnlySet<string> NoPanes = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Panes the user closed. They keep their place in the tree, to return to it when reopened.</summary>
    public IReadOnlySet<string> Closed { get; init; } = NoPanes;

    public IEnumerable<DockGroup> Groups => GroupsIn(Root);

    public DockGroup? Group(string id) => Groups.FirstOrDefault(group => group.Id == id);

    public DockGroup? GroupOf(string pane) => Groups.FirstOrDefault(group => group.Panes.Contains(pane));

    public bool IsClosed(string pane) => Closed.Contains(pane);

    /// <summary>Shows a pane in its group, reopening it if it was closed.</summary>
    public DockLayout Activate(string pane)
    {
        if (GroupOf(pane) is not { } group)
            return this;
        return Replace(group, group with { Active = pane }) with { Closed = Without(Closed, pane) };
    }

    public DockLayout Close(string pane)
    {
        if (GroupOf(pane) is not { } group || Closed.Contains(pane))
            return this;
        var closed = new HashSet<string>(Closed, StringComparer.Ordinal) { pane };
        var layout = this with { Closed = closed };
        // The group shows another of its open panes, if it has one.
        if (group.Active == pane && group.Panes.FirstOrDefault(other => !closed.Contains(other)) is { } next)
            layout = layout.Replace(group, group with { Active = next });
        return layout;
    }

    /// <summary>Moves a pane into a group as a tab, at <paramref name="index"/> among its tabs or last, and shows it.</summary>
    public DockLayout MoveToGroup(string pane, string groupId, int? index = null)
    {
        if (GroupOf(pane) is not { } source || Group(groupId) is null)
            return this;
        var removed = source.Id == groupId ? this : RemovePane(pane);
        if (removed.Group(groupId) is not { } target)
            return this;
        var panes = target.Panes.Where(other => other != pane).ToList();
        panes.Insert(Math.Clamp(index ?? panes.Count, 0, panes.Count), pane);
        return removed.Replace(target, target with { Panes = panes, Active = pane }) with { Closed = Without(Closed, pane) };
    }

    /// <summary>Moves a pane into a new group beside an existing one, splitting the space that group had.</summary>
    public DockLayout MoveBeside(string pane, string groupId, DockSide side)
    {
        if (GroupOf(pane) is not { } source || Group(groupId) is null || source.Id == groupId && source.Panes.Count == 1)
            return this;
        var removed = RemovePane(pane);
        var group = new DockGroup(removed.NewGroupId(), [pane], pane, source.Tabs);
        var root = Insert(removed.Root, groupId, group, side);
        return Normalized(root, Without(Closed, pane));
    }

    /// <summary>Moves a pane to a window edge, across the whole height or width, as Vim's Ctrl+W H, J, K, and L do.</summary>
    public DockLayout MoveToEdge(string pane, DockSide side)
    {
        if (GroupOf(pane) is not { } source)
            return this;
        var removed = RemovePane(pane);
        var group = new DockGroup(removed.NewGroupId(), [pane], pane, source.Tabs);
        var axis = AxisOf(side);
        var before = side is DockSide.Left or DockSide.Top;
        DockNode root;
        if (!removed.Groups.Any())
        {
            root = group;
        }
        else if (removed.Root is DockSplit split && split.Axis == axis)
        {
            // A third of the others' total gives the new group a quarter of the window.
            var weight = split.Weights.Sum() / 3;
            var children = split.Children.ToList();
            var weights = split.Weights.ToList();
            children.Insert(before ? 0 : children.Count, group);
            weights.Insert(before ? 0 : weights.Count, weight);
            root = split with { Children = children, Weights = weights };
        }
        else
        {
            root = new DockSplit(axis, before ? [group, removed.Root] : [removed.Root, group], before ? [1, 3] : [3, 1]);
        }

        return Normalized(root, Without(Closed, pane));
    }

    public DockLayout SetTabs(string groupId, DockTabs placement) =>
        Group(groupId) is { } group ? Replace(group, group with { Tabs = placement }) : this;

    /// <summary>Adds a pane the layout doesn't have as a tab of a group, shown, or beside it when <paramref name="side"/> is given.</summary>
    public DockLayout Add(string pane, string groupId, DockSide? side = null)
    {
        if (GroupOf(pane) is not null || Group(groupId) is not { } group)
            return this;
        var added = Replace(group, group with { Panes = [.. group.Panes, pane], Active = pane }) with { Closed = Without(Closed, pane) };
        return side is { } beside ? added.MoveBeside(pane, groupId, beside) : added;
    }

    /// <summary>Takes a pane out of the layout entirely, as when what it showed is gone.</summary>
    public DockLayout Remove(string pane) =>
        GroupOf(pane) is null ? this : RemovePane(pane) with { Closed = Without(Closed, pane) };

    /// <summary>Sets the weights of the split at <paramref name="path"/>, the child indexes leading to it from the root.</summary>
    public DockLayout WithWeights(IReadOnlyList<int> path, IReadOnlyList<double> weights)
    {
        if (At(path) is not DockSplit split || split.Children.Count != weights.Count
            || weights.Any(weight => !double.IsFinite(weight) || weight <= 0))
            return this;
        return this with { Root = ReplaceAt(Root, path, 0, split with { Weights = [.. weights] }) };
    }

    public DockNode? At(IReadOnlyList<int> path)
    {
        var node = Root;
        foreach (var index in path)
        {
            if (node is not DockSplit split || index < 0 || index >= split.Children.Count)
                return null;
            node = split.Children[index];
        }

        return node;
    }

    /// <summary>The child indexes leading from the root to a group, or null when there's no such group.</summary>
    public IReadOnlyList<int>? PathOf(string groupId) => PathTo(Root, groupId);

    /// <summary>Gives every pane in each split the same share.</summary>
    public DockLayout Equalize() => this with { Root = EqualizeNode(Root) };

    /// <summary>
    /// Grows (or, with a negative <paramref name="share"/>, shrinks) a group along an axis, by a share of the nearest
    /// split of that axis it's in, as Vim's Ctrl+W &lt; &gt; + and - do. Only children <paramref name="shown"/> takes
    /// part, so a split with nothing else on screen is passed over and hidden children keep their weights.
    /// </summary>
    public DockLayout Resize(string groupId, SplitAxis axis, double share, Func<DockNode, bool>? shown = null)
    {
        if (PathTo(Root, groupId) is not { } path)
            return this;
        for (var depth = path.Count - 1; depth >= 0; depth--)
        {
            var splitPath = path.Take(depth).ToList();
            if (At(splitPath) is not DockSplit split || split.Axis != axis)
                continue;
            var index = path[depth];
            var members = Enumerable.Range(0, split.Children.Count)
                .Where(i => i == index || shown?.Invoke(split.Children[i]) != false).ToList();
            if (members.Count < 2)
                continue;
            var total = members.Sum(i => split.Weights[i]);
            var fractions = split.Weights.ToArray();
            var grown = Math.Clamp(split.Weights[index] / total + share, 0.05, 0.95);
            var rest = 1 - split.Weights[index] / total;
            foreach (var i in members)
            {
                fractions[i] = i == index ? grown * total
                    : rest > 0 ? split.Weights[i] / total / rest * (1 - grown) * total
                    : (1 - grown) / (members.Count - 1) * total;
            }

            return WithWeights(splitPath, [.. fractions.Select(weight => weight / split.Weights.Sum())]);
        }

        return this;
    }

    /// <summary>
    /// Fits a saved layout to the panes that exist: drops panes it doesn't know, and puts ones it lacks where
    /// <paramref name="fallback"/> has them, with their closed state.
    /// </summary>
    public DockLayout Reconcile(IReadOnlyCollection<string> known, DockLayout fallback)
    {
        var layout = this;
        foreach (var pane in layout.Groups.SelectMany(group => group.Panes).Where(pane => !known.Contains(pane)).ToList())
            layout = layout.RemovePane(pane);
        if (!layout.Groups.Any())
            return fallback;
        layout = layout with { Closed = new HashSet<string>(Closed.Where(known.Contains), StringComparer.Ordinal) };
        foreach (var pane in known)
        {
            if (layout.GroupOf(pane) is not null)
                continue;
            // Beside a pane it shares a group with in the fallback, or in the first group.
            var companions = fallback.GroupOf(pane)?.Panes ?? [];
            var target = companions.Select(layout.GroupOf).FirstOrDefault(group => group is not null)
                ?? layout.Groups.First();
            layout = layout.Replace(target, target with { Panes = [.. target.Panes, pane] });
            if (fallback.IsClosed(pane))
                layout = layout with { Closed = new HashSet<string>(layout.Closed, StringComparer.Ordinal) { pane } };
        }

        return layout;
    }

    // ---- Serialization ----

    public string ToJson()
    {
        var root = new JsonObject
        {
            ["version"] = 1,
            ["root"] = Write(Root),
            ["closed"] = new JsonArray([.. Closed.Order(StringComparer.Ordinal).Select(pane => (JsonNode?)pane)]),
        };
        return root.ToJsonString();

        static JsonNode Write(DockNode node) => node switch
        {
            DockSplit split => new JsonObject
            {
                ["axis"] = split.Axis == SplitAxis.Row ? "row" : "column",
                ["weights"] = new JsonArray([.. split.Weights.Select(weight => (JsonNode?)weight)]),
                ["children"] = new JsonArray([.. split.Children.Select(child => (JsonNode?)Write(child))]),
            },
            DockGroup group => new JsonObject
            {
                ["id"] = group.Id,
                ["panes"] = new JsonArray([.. group.Panes.Select(pane => (JsonNode?)pane)]),
                ["active"] = group.Active,
                ["tabs"] = group.Tabs == DockTabs.Top ? "top" : "bottom",
            },
            _ => throw new InvalidOperationException(),
        };
    }

    /// <summary>Reads a layout <see cref="ToJson"/> wrote, or null when it isn't one.</summary>
    public static DockLayout? FromJson(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject document || document["version"]?.GetValue<int>() != 1
                || document["root"] is not { } rootNode || Read(rootNode) is not { } root)
                return null;
            var closed = new HashSet<string>(StringComparer.Ordinal);
            if (document["closed"] is JsonArray closedPanes)
            {
                foreach (var pane in closedPanes)
                {
                    if (pane?.GetValue<string>() is { Length: > 0 } name)
                        closed.Add(name);
                }
            }

            var layout = Normalized(root, closed);
            // A pane may appear only once, and so may a group.
            var panes = new HashSet<string>(StringComparer.Ordinal);
            var groups = new HashSet<string>(StringComparer.Ordinal);
            return layout.Groups.Any() && layout.Groups.All(group => groups.Add(group.Id))
                && layout.Groups.SelectMany(group => group.Panes).All(panes.Add) ? layout : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }

        static DockNode? Read(JsonNode node)
        {
            if (node is not JsonObject item)
                return null;
            if (item["panes"] is JsonArray panes)
            {
                var names = panes.Select(pane => pane?.GetValue<string>()).OfType<string>().Where(pane => pane.Length > 0).ToList();
                if (item["id"]?.GetValue<string>() is not { Length: > 0 } id)
                    return null;
                return new DockGroup(id, names, item["active"]?.GetValue<string>(),
                    item["tabs"]?.GetValue<string>() == "bottom" ? DockTabs.Bottom : DockTabs.Top);
            }

            if (item["children"] is not JsonArray children || item["weights"] is not JsonArray weights
                || children.Count != weights.Count)
                return null;
            SplitAxis? axis = item["axis"]?.GetValue<string>() switch
            {
                "row" => SplitAxis.Row,
                "column" => SplitAxis.Column,
                _ => null,
            };
            if (axis is null)
                return null;
            var nodes = new List<DockNode>();
            foreach (var child in children)
            {
                if (child is null || Read(child) is not { } read)
                    return null;
                nodes.Add(read);
            }

            return new DockSplit(axis.Value, nodes, [.. weights.Select(weight => weight?.GetValue<double>() ?? 1)]);
        }
    }

    /// <summary>A compact description, such as <c>row(1 [items*], 3 column(2 [document*, chat], 1 [output~]))</c>, for tests and logs.</summary>
    public string Describe()
    {
        var builder = new StringBuilder();
        Append(Root);
        return builder.ToString();

        void Append(DockNode node)
        {
            switch (node)
            {
                case DockSplit split:
                    builder.Append(split.Axis == SplitAxis.Row ? "row(" : "column(");
                    for (var i = 0; i < split.Children.Count; i++)
                    {
                        if (i > 0)
                            builder.Append(", ");
                        builder.Append(split.Weights[i].ToString("0.##", CultureInfo.InvariantCulture)).Append(' ');
                        Append(split.Children[i]);
                    }

                    builder.Append(')');
                    break;
                case DockGroup group:
                    builder.Append('[');
                    builder.AppendJoin(", ", group.Panes.Select(pane =>
                        pane + (pane == group.Active ? "*" : "") + (Closed.Contains(pane) ? "~" : "")));
                    if (group.Tabs == DockTabs.Bottom)
                        builder.Append(" _");
                    builder.Append(']');
                    break;
            }
        }
    }

    // ---- Tree editing ----

    public static SplitAxis AxisOf(DockSide side) => side is DockSide.Left or DockSide.Right ? SplitAxis.Row : SplitAxis.Column;

    private static IEnumerable<DockGroup> GroupsIn(DockNode node) => node switch
    {
        // An empty layout's root is a group without panes, which doesn't count.
        DockGroup group => group.Panes.Count > 0 ? [group] : [],
        DockSplit split => split.Children.SelectMany(GroupsIn),
        _ => [],
    };

    private static IReadOnlySet<string> Without(IReadOnlySet<string> panes, string pane)
    {
        if (!panes.Contains(pane))
            return panes;
        var copy = new HashSet<string>(panes, StringComparer.Ordinal);
        copy.Remove(pane);
        return copy;
    }

    private string NewGroupId()
    {
        var next = 1;
        foreach (var group in Groups)
        {
            if (group.Id.StartsWith('g') && int.TryParse(group.Id.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                next = Math.Max(next, number + 1);
        }

        while (Group($"g{next}") is not null)
            next++;
        return $"g{next}";
    }

    private DockLayout Replace(DockGroup group, DockGroup replacement) =>
        Normalized(ReplaceGroup(Root, group.Id, replacement), Closed);

    private DockLayout RemovePane(string pane)
    {
        if (GroupOf(pane) is not { } group)
            return this;
        var root = Root;
        // A group the pane leaves empty gives its share to its neighbor, so opening a pane beside one and moving or
        // removing it again restores the sizes.
        if (group.Panes.Count == 1 && PathOf(group.Id) is { Count: > 0 } path && At([.. path.Take(path.Count - 1)]) is DockSplit split)
        {
            var index = path[^1];
            var weights = split.Weights.ToList();
            weights[index > 0 ? index - 1 : index + 1] += weights[index];
            root = WithWeights([.. path.Take(path.Count - 1)], weights).Root;
        }

        var panes = group.Panes.Where(other => other != pane).ToList();
        var active = group.Active == pane
            ? panes.FirstOrDefault(other => !Closed.Contains(other)) ?? panes.FirstOrDefault()
            : group.Active;
        return Normalized(ReplaceGroup(root, group.Id, group with { Panes = panes, Active = active }), Closed);
    }

    private static DockNode ReplaceGroup(DockNode node, string id, DockGroup replacement) => node switch
    {
        DockGroup group when group.Id == id => replacement,
        DockSplit split => split with { Children = [.. split.Children.Select(child => ReplaceGroup(child, id, replacement))] },
        _ => node,
    };

    private static DockNode ReplaceAt(DockNode node, IReadOnlyList<int> path, int depth, DockNode replacement)
    {
        if (depth == path.Count)
            return replacement;
        var split = (DockSplit)node;
        var children = split.Children.ToList();
        children[path[depth]] = ReplaceAt(children[path[depth]], path, depth + 1, replacement);
        return split with { Children = children };
    }

    private static List<int>? PathTo(DockNode node, string groupId)
    {
        switch (node)
        {
            case DockGroup group:
                return group.Id == groupId ? [] : null;
            case DockSplit split:
                for (var i = 0; i < split.Children.Count; i++)
                {
                    if (PathTo(split.Children[i], groupId) is { } path)
                    {
                        path.Insert(0, i);
                        return path;
                    }
                }

                return null;
            default:
                return null;
        }
    }

    /// <summary>Puts a group beside the target group, in its parent split when that runs the right way, or in a new one.</summary>
    private static DockNode Insert(DockNode node, string targetId, DockGroup group, DockSide side)
    {
        var axis = AxisOf(side);
        var before = side is DockSide.Left or DockSide.Top;
        switch (node)
        {
            case DockGroup target when target.Id == targetId:
                return new DockSplit(axis, before ? [group, target] : [target, group], [1, 1]);
            case DockSplit split:
                var children = new List<DockNode>();
                var weights = new List<double>();
                for (var i = 0; i < split.Children.Count; i++)
                {
                    var child = split.Children[i];
                    if (split.Axis == axis && child is DockGroup target && target.Id == targetId)
                    {
                        var half = split.Weights[i] / 2;
                        children.AddRange(before ? [group, target] : [target, group]);
                        weights.AddRange([half, half]);
                    }
                    else
                    {
                        children.Add(Insert(child, targetId, group, side));
                        weights.Add(split.Weights[i]);
                    }
                }

                return split with { Children = children, Weights = weights };
            default:
                return node;
        }
    }

    private static DockNode EqualizeNode(DockNode node) => node is DockSplit split
        ? split with { Children = [.. split.Children.Select(EqualizeNode)], Weights = [.. split.Children.Select(_ => 1.0)] }
        : node;

    private static DockLayout Normalized(DockNode root, IReadOnlySet<string> closed) =>
        new(Normalize(root) ?? new DockGroup("g1", [], null)) { Closed = closed };

    private static DockNode? Normalize(DockNode node)
    {
        switch (node)
        {
            case DockGroup group:
                var panes = group.Panes.Distinct(StringComparer.Ordinal).ToList();
                if (panes.Count == 0)
                    return null;
                return group with { Panes = panes, Active = group.Active is { } active && panes.Contains(active) ? active : panes[0] };
            case DockSplit split:
                var children = new List<DockNode>();
                var weights = new List<double>();
                for (var i = 0; i < split.Children.Count; i++)
                {
                    var weight = i < split.Weights.Count && double.IsFinite(split.Weights[i]) && split.Weights[i] > 0 ? split.Weights[i] : 1;
                    switch (Normalize(split.Children[i]))
                    {
                        case null:
                            break;
                        case DockSplit inner when inner.Axis == split.Axis:
                            // A split inside one of the same axis lays out as part of it.
                            var total = inner.Weights.Sum();
                            children.AddRange(inner.Children);
                            weights.AddRange(inner.Weights.Select(innerWeight => weight * innerWeight / total));
                            break;
                        case var child:
                            children.Add(child);
                            weights.Add(weight);
                            break;
                    }
                }

                return children.Count switch
                {
                    0 => null,
                    1 => children[0],
                    _ => split with { Children = children, Weights = weights },
                };
            default:
                return null;
        }
    }
}
