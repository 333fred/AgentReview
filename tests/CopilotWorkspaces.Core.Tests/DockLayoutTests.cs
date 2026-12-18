using CopilotWorkspaces.Core.Layout;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CopilotWorkspaces.Core.Tests;

[TestClass]
public sealed class DockLayoutTests
{
    // row(items | column(row(files | document, chat) | output))
    private static DockLayout Default() => new(new DockSplit(SplitAxis.Row,
        [
            new DockGroup("g1", ["items"], "items"),
            new DockSplit(SplitAxis.Column,
            [
                new DockSplit(SplitAxis.Row, [new DockGroup("g2", ["files"], "files"), new DockGroup("g3", ["document", "chat"], "document")], [1, 4]),
                new DockGroup("g4", ["output"], "output"),
            ], [3, 1]),
        ], [1, 4]))
    { Closed = new HashSet<string> { "output" } };

    [TestMethod]
    public void MovingPanesIntoGroupsAndBesideThemKeepsTheTreeNormal()
    {
        var layout = Default();
        Assert.AreEqual("row(1 [items*], 4 column(3 row(1 [files*], 4 [document*, chat]), 1 [output*~]))", layout.Describe());

        // Grouping the item list with the files removes its own group and the row it was in collapses into its column.
        var grouped = layout.MoveToGroup("items", "g2").SetTabs("g2", DockTabs.Bottom);
        Assert.AreEqual("column(3 row(1 [files, items* _], 4 [document*, chat]), 1 [output*~])", grouped.Describe());

        // Chat to the left of the document, from the document's own group.
        var beside = layout.MoveBeside("chat", "g3", DockSide.Left);
        Assert.AreEqual("row(1 [items*], 4 column(3 row(1 [files*], 2 [chat*], 2 [document*]), 1 [output*~]))", beside.Describe());
        Assert.AreEqual("g5", beside.GroupOf("chat")!.Id);

        // Below the document makes a column in its place.
        var below = layout.MoveBeside("chat", "g3", DockSide.Bottom);
        Assert.AreEqual("row(1 [items*], 4 column(3 row(1 [files*], 4 column(1 [document*], 1 [chat*])), 1 [output*~]))", below.Describe());

        // A group's only pane can't move beside itself, and unknown panes and groups change nothing.
        Assert.AreSame(layout, layout.MoveBeside("items", "g1", DockSide.Right));
        Assert.AreSame(layout, layout.MoveToGroup("nothing", "g1"));
        Assert.AreSame(layout, layout.MoveToGroup("items", "g9"));
    }

    [TestMethod]
    public void EdgesSpanTheWindowAndReopenClosedPanes()
    {
        var layout = Default();
        var right = layout.MoveToEdge("chat", DockSide.Right);
        Assert.AreEqual("row(1 [items*], 4 column(3 row(1 [files*], 4 [document*]), 1 [output*~]), 1.67 [chat*])", right.Describe());

        var bottom = layout.MoveToEdge("output", DockSide.Bottom);
        // Without the output, the files and document join the items' row.
        Assert.AreEqual("column(3 row(1 [items*], 0.8 [files*], 3.2 [document*, chat]), 1 [output*])", bottom.Describe());
        Assert.IsFalse(bottom.IsClosed("output"));

        // Moving the only pane to an edge leaves it the whole window.
        var single = new DockLayout(new DockGroup("g1", ["document"], "document"));
        Assert.AreEqual("[document*]", single.MoveToEdge("document", DockSide.Left).Describe());
    }

    [TestMethod]
    public void ClosingAndActivatingPanesTracksWhatEachGroupShows()
    {
        var layout = Default().Activate("chat");
        Assert.AreEqual("chat", layout.Group("g3")!.Active);

        var closed = layout.Close("chat");
        Assert.IsTrue(closed.IsClosed("chat"));
        Assert.AreEqual("document", closed.Group("g3")!.Active, "The group shows its next open pane.");
        Assert.IsTrue(closed.GroupOf("chat") is { Id: "g3" }, "A closed pane keeps its place.");

        var reopened = closed.Activate("output");
        Assert.IsFalse(reopened.IsClosed("output"));
        Assert.AreSame(closed, closed.Close("chat"));
    }

    [TestMethod]
    public void ResizingAndEqualizingAdjustTheNearestSplitOfThatAxis()
    {
        var layout = Default();
        // The files group's nearest row is the one it shares with the document: 1/5 grows to 2/5.
        var wider = layout.Resize("g2", SplitAxis.Row, 0.2);
        var row = (DockSplit)wider.At([1, 0])!;
        Assert.AreEqual(0.4, row.Weights[0], 1e-9);
        Assert.AreEqual(0.6, row.Weights[1], 1e-9);

        // Its nearest column is the one above the output.
        var taller = layout.Resize("g2", SplitAxis.Column, 0.15);
        var column = (DockSplit)taller.At([1])!;
        Assert.AreEqual(0.9, column.Weights[0], 1e-9);

        Assert.AreSame(layout, layout.Resize("g9", SplitAxis.Row, 0.1));
        Assert.AreEqual("row(1 [items*], 1 column(1 row(1 [files*], 1 [document*, chat]), 1 [output*~]))", layout.Equalize().Describe());
        Assert.AreSame(layout, layout.WithWeights([1], [1, -1]), "Weights must be positive.");

        // With the files hidden, widening the document passes over the row it shares with them, to the items' row,
        // and the hidden files keep their share of theirs.
        var shownOnly = layout.Resize("g3", SplitAxis.Row, 0.1, node => node is not DockGroup { Id: "g2" });
        var outer = (DockSplit)shownOnly.At([])!;
        Assert.AreEqual(0.9, outer.Weights[1] / outer.Weights.Sum(), 1e-9);
        CollectionAssert.AreEqual(((DockSplit)layout.At([1, 0])!).Weights.ToArray(), ((DockSplit)shownOnly.At([1, 0])!).Weights.ToArray());
    }

    [TestMethod]
    public void PanesCanBeAddedBesideAGroupAndRemovedEntirely()
    {
        var layout = Default();
        var beside = layout.Add("editor-1", "g3", DockSide.Right);
        Assert.AreEqual("row(1 [items*], 4 column(3 row(1 [files*], 2 [document*, chat], 2 [editor-1*]), 1 [output*~]))", beside.Describe());
        Assert.AreEqual("row(1 [items*], 4 column(3 row(1 [files*], 4 [document, chat, editor-1*]), 1 [output*~]))",
            layout.Add("editor-1", "g3").Describe());
        Assert.AreSame(beside, beside.Add("editor-1", "g1"), "A pane is only in the layout once.");

        var removed = beside.Close("editor-1").Remove("editor-1");
        Assert.AreEqual(layout.Describe(), removed.Describe(), "Removing the pane gives its share back.");
        Assert.IsFalse(removed.IsClosed("editor-1"));
        StringAssert.Contains(beside.MoveToEdge("editor-1", DockSide.Right).Describe(), "row(1 [files*], 4 [document*, chat])",
            "Moving the pane away gives its share back too.");
    }

    [TestMethod]
    public void LayoutsRoundTripThroughJsonAndRejectMalformedOnes()
    {
        var layout = Default().MoveToGroup("items", "g2").SetTabs("g2", DockTabs.Bottom);
        var read = DockLayout.FromJson(layout.ToJson());
        Assert.IsNotNull(read);
        Assert.AreEqual(layout.Describe(), read.Describe());

        Assert.IsNull(DockLayout.FromJson("not json"));
        Assert.IsNull(DockLayout.FromJson("""{"version":2,"root":{"id":"g1","panes":["a"]}}"""));
        Assert.IsNull(DockLayout.FromJson("""{"version":1,"root":{"axis":"row","weights":[1],"children":[]}}"""));
        Assert.IsNull(DockLayout.FromJson("""{"version":1,"root":{"axis":"row","weights":[1,1],"children":[{"id":"g1","panes":["a"]},{"id":"g2","panes":["a"]}]}}"""),
            "A pane may appear once.");
        Assert.IsNull(DockLayout.FromJson("""{"version":1,"root":{"id":"g1","panes":[]}}"""));
    }

    [TestMethod]
    public void ReconcilingDropsUnknownPanesAndPlacesNewOnesBesideTheirCompanions()
    {
        var saved = new DockLayout(new DockSplit(SplitAxis.Row,
            [new DockGroup("g1", ["items", "retired"], "retired"), new DockGroup("g2", ["document"], "document")], [1, 3]));
        var fitted = saved.Reconcile(["items", "files", "document", "chat", "output"], Default());
        Assert.AreEqual("row(1 [items*, files, output~], 3 [document*, chat])", fitted.Describe());

        var empty = new DockLayout(new DockGroup("g1", ["retired"], "retired"));
        Assert.AreEqual(Default().Describe(), empty.Reconcile(["items", "files", "document", "chat", "output"], Default()).Describe());
    }
}

[TestClass]
public sealed class WorkspaceLayoutStoreTests
{
    [TestMethod]
    public void LayoutsArePerWorkspaceAndNewWorkspacesStartFromTheLastArranged()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Root, "layouts.db");
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var one = new DockLayout(new DockGroup("g1", ["document"], "document"));
        var two = new DockLayout(new DockSplit(SplitAxis.Row,
            [new DockGroup("g1", ["chat"], "chat"), new DockGroup("g2", ["document"], "document")], [1, 2]));
        using (var store = new WorkspaceLayoutStore(path))
        {
            Assert.IsNull(store.Load(first));
            Assert.IsFalse(File.Exists(path), "Reading layouts that were never saved doesn't create the database.");
            store.Save(first, one);
            store.Save(second, two);
        }

        using var reopened = new WorkspaceLayoutStore(path);
        Assert.AreEqual(one.Describe(), reopened.Load(first)!.Describe());
        Assert.AreEqual(two.Describe(), reopened.Load(second)!.Describe());
        Assert.AreEqual(two.Describe(), reopened.Load(Guid.NewGuid())!.Describe(), "A new workspace starts from the last layout.");
        var (own, last) = reopened.LoadSaved(Guid.NewGuid());
        Assert.IsNull(own);
        Assert.AreEqual(two.Describe(), last!.Describe());
        reopened.Forget(first);
        Assert.AreEqual(two.Describe(), reopened.Load(first)!.Describe());
    }
}
