using System.Collections.Concurrent;
using AgentReview.Core.AzureDevOps;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using FlowsRow = AgentReview.Desktop.InsertionsProvider.FlowsRow;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    /// <summary>One load's resolution, held on whichever thread runs it until the test releases it.</summary>
    private sealed class ResolveGate
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Released { get; } = new();

        /// <summary>Completes once the load has shown or dropped what it resolved.</summary>
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool OnUiThread { get; set; }
    }

    /// <summary>Holds the loads' resolutions in the order they start; loads beyond the queued gates aren't held.</summary>
    private sealed class ResolveGates
    {
        private readonly ConcurrentQueue<ResolveGate> _next = new();

        public ResolveGate Add()
        {
            var gate = new ResolveGate();
            _next.Enqueue(gate);
            return gate;
        }

        public Action? Run()
        {
            if (!_next.TryDequeue(out var gate))
                return null;
            gate.OnUiThread = Dispatcher.UIThread.CheckAccess();
            gate.Reached.SetResult();
            // Resolving on the UI thread blocks the test here too, so the wait ends and the test fails rather than hangs.
            gate.Released.Wait(TimeSpan.FromSeconds(10));
            return () => gate.Finished.TrySetResult();
        }
    }

    /// <summary>Lets the load resolve and waits until it has shown or dropped the result.</summary>
    private static async Task Release(ReviewWindow window, ResolveGate gate)
    {
        gate.Released.Set();
        await gate.Finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await IdleAsync(window);
    }

    private static string Resolved(FlowsRow row) => $"{row.Flow.Subscription.Source}|{row.Flow.Subscription.Channel}|{row.Flow.DefaultChannel}";

    [TestMethod]
    public Task DefaultChannelsResolveByRepositoryAndChannelWhateverElseTheRepositoryMaps() => s_session.Dispatch(async Task<bool> () =>
    {
        const string t = "https://github.com/dotnet/t";
        var ado = new FakeVs
        {
            Subscriptions = JsonList(
                Sub("https://github.com/dotnet/a", t, "X"),
                Sub("https://github.com/dotnet/a", t, "y"),
                Sub("https://github.com/dotnet/a", t, "E"),
                Sub("https://github.com/dotnet/a", t, "D"),
                Sub("https://github.com/dotnet/a", t, "F"),
                Sub("https://github.com/dotnet/a", t, "Q"),
                Sub("https://github.com/dotnet/b", t, "X"),
                Sub("https://github.com/dotnet/b", t, "Y"),
                Sub("https://github.com/dotnet/c", t, "Z")),
            DefaultChannels = JsonList(
                Dc("https://github.com/dotnet/a", "X", enabled: false),
                Dc("https://github.com/dotnet/a", "X - Validation"),
                Dc("https://github.com/dotnet/a", "Y"),
                Dc("https://github.com/dotnet/a", "X", enabled: false),
                Dc("https://github.com/dotnet/a", "E"),
                Dc("https://github.com/dotnet/a", "E - Validation", enabled: false),
                Dc("https://github.com/dotnet/a", "D"),
                Dc("https://github.com/dotnet/a", "d", enabled: false),
                Dc("https://github.com/dotnet/a", "F", enabled: false),
                Dc("https://github.com/dotnet/a", "F"),
                Dc("https://github.com/dotnet/b", "X"),
                Dc("https://github.com/dotnet/c", "Z - Validation", enabled: false)),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var opened = await OpenInsertions(ado, Favorites("dotnet/t"), height: 2000);
        try
        {
            await FlowsSettled(opened.Window);
            CollectionAssert.AreEquivalent(new[]
            {
                "dotnet/a|X|Enabled", "dotnet/a|y|Enabled", "dotnet/a|E|Enabled", "dotnet/a|D|Enabled", "dotnet/a|F|Enabled", "dotnet/a|Q|None",
                "dotnet/b|X|Enabled", "dotnet/b|Y|None", "dotnet/c|Z|Disabled",
            }, ListItems(opened.Window).OfType<FlowsRow>().Select(Resolved).ToArray());
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task FlowsResolveOffTheUiThread() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs { Subscriptions = JsonList(Arcade()), DefaultChannels = JsonList(Dc("https://github.com/dotnet/arcade", "C")) };
        ado.Lists[s_inserter] = Roslyns(1);
        var gates = new ResolveGates();
        var gate = gates.Add();
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), resolving: gates);
        try
        {
            await gate.Reached.Task;
            Assert.IsFalse(gate.OnUiThread);
            // The UI thread runs this while resolution is held.
            await IdleAsync(opened.Window);
            Assert.AreEqual(Loading, FlowsOf(opened.Window).Status);
            Assert.AreEqual(1, ListRows(opened.Window).Length);

            await Release(opened.Window, gate);
            await FlowsSettled(opened.Window);
            CollectionAssert.AreEqual(new[] { "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|C|enabled" }, FlowTexts(opened.Window));
            return true;
        }
        finally
        {
            gate.Released.Set();
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task AResolutionLeftBehindNeverShowsOnTheContentShownAgain(bool oldFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs { Subscriptions = JsonList(Arcade("Old")) };
        ado.Lists[s_inserter] = Roslyns(1);
        var gates = new ResolveGates();
        var old = gates.Add();
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), otherPage: true, resolving: gates);
        var fresh = gates.Add();
        try
        {
            await old.Reached.Task;
            var content = InsertionsContent(opened.Window)!;
            var store = ShownInsertions(opened.Window)!.Flows;
            SelectDestination(opened.Window, OtherPage);
            await IdleAsync(opened.Window);
            Assert.IsFalse(content.IsAttachedToVisualTree());

            // The refresh fails, so the same content is shown again and reads the flows again.
            ado.Subscriptions = JsonList(Arcade("New"));
            opened.Tokens.Next("x", error: new AdoFailureException(AdoFailure.Expired));
            SelectDestination(opened.Window, "Insertions and flows");
            await opened.Page.CurrentLoad;
            await IdleAsync(opened.Window);
            Assert.AreSame(content, InsertionsContent(opened.Window));
            await fresh.Reached.Task;

            string[] newer = ["dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|New|enabled"];
            if (oldFirst)
            {
                await Release(opened.Window, old);
                Assert.IsEmpty(FlowTexts(opened.Window));
                Assert.AreEqual(Loading, FlowsOf(opened.Window).Status);
                Assert.IsNull(store.Last);
                await Release(opened.Window, fresh);
                await FlowsSettled(opened.Window);
                CollectionAssert.AreEqual(newer, FlowTexts(opened.Window));
            }
            else
            {
                await Release(opened.Window, fresh);
                await FlowsSettled(opened.Window);
                CollectionAssert.AreEqual(newer, FlowTexts(opened.Window));
                await Release(opened.Window, old);
                CollectionAssert.AreEqual(newer, FlowTexts(opened.Window));
            }
            Assert.AreEqual("New", store.Last!.Flows.Single().Subscription.Channel);
            return true;
        }
        finally
        {
            old.Released.Set();
            fresh.Released.Set();
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task AResolutionOfRefreshedContentNeverReplacesTheNewerContents(bool oldFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs { Subscriptions = JsonList(Arcade("Old")) };
        ado.Lists[s_inserter] = Roslyns(1);
        var gates = new ResolveGates();
        var old = gates.Add();
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), resolving: gates);
        var fresh = gates.Add();
        try
        {
            await old.Reached.Task;
            var earlier = ShownInsertions(opened.Window)!;
            ado.Subscriptions = JsonList(Arcade("New"));
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            var later = ShownInsertions(opened.Window)!;
            Assert.AreNotSame(earlier, later);
            Assert.AreSame(earlier.Flows, later.Flows);
            Assert.IsGreaterThan(earlier.Sequence, later.Sequence);
            await fresh.Reached.Task;

            string[] newer = ["dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|New|enabled"];
            if (oldFirst)
            {
                await Release(opened.Window, old);
                Assert.IsEmpty(FlowTexts(opened.Window));
                Assert.AreEqual(Loading, FlowsOf(opened.Window).Status);
                Assert.IsNull(later.Flows.Last);
                await Release(opened.Window, fresh);
                await FlowsSettled(opened.Window);
            }
            else
            {
                await Release(opened.Window, fresh);
                await FlowsSettled(opened.Window);
                CollectionAssert.AreEqual(newer, FlowTexts(opened.Window));
                await Release(opened.Window, old);
            }
            CollectionAssert.AreEqual(newer, FlowTexts(opened.Window));
            Assert.AreEqual("New", later.Flows.Last!.Flows.Single().Subscription.Channel);
            return true;
        }
        finally
        {
            old.Released.Set();
            fresh.Released.Set();
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    /// <summary>Where <paramref name="control"/>'s edges are within <paramref name="ancestor"/>.</summary>
    private static Rect Within(Control control, Visual ancestor) =>
        new(control.TranslatePoint(new Point(0, 0), ancestor)!.Value, control.Bounds.Size);

    private static ScrollViewer Results(ReviewWindow window) =>
        InsertionsContent(window)!.GetVisualDescendants().OfType<ScrollViewer>().First(viewer => viewer.Content is ItemsControl);

    [TestMethod]
    public Task FavoriteControlsStayOnTheSmallestWindow() => s_session.Dispatch(async Task<bool> () =>
    {
        var name = "https://dnceng.visualstudio.com/internal/_git/" + string.Concat(Enumerable.Repeat("a-very-long-repository-name-", 8));
        var choice = name + "offered";
        string[] many = [.. Enumerable.Range(1, 20).Select(i => $"dotnet/repo{i:00}")];
        var ado = new FakeVs
        {
            Subscriptions = JsonList([Arcade(), Sub(name, "https://github.com/dotnet/roslyn", "L"), Sub(choice, "https://github.com/dotnet/roslyn", "L"),
                .. many.Select(repository => Sub("https://github.com/" + repository, "https://github.com/dotnet/roslyn", "C"))]),
        };
        ado.Lists[s_inserter] = Roslyns(1, 2);
        var opened = await OpenInsertions(ado, Favorites([name, .. many]), width: 780, height: 480);
        try
        {
            await FlowsSettled(opened.Window);
            var content = InsertionsContent(opened.Window)!;

            // A long repository chosen to add keeps Add on the page.
            Repositories(opened.Window).SelectedItem = choice;
            await IdleAsync(opened.Window);
            Assert.IsLessThanOrEqualTo(content.Bounds.Width, Within(RowButton(opened.Window, "Add favorite repository")!, content).Right);

            // A long favorite keeps its Remove on the page, and its name stays selectable text.
            var remove = RowButton(opened.Window, $"Remove favorite {name}")!;
            Assert.IsLessThanOrEqualTo(content.Bounds.Width, Within(remove, content).Right);
            Assert.IsTrue(remove.GetVisualParent()!.GetVisualChildren().OfType<SelectableTextBlock>().Any(label => label.Text == name));

            // Many favorites scroll on their own: the last can be scrolled to, and the list keeps its room.
            var last = RowButton(opened.Window, "Remove favorite dotnet/repo20")!;
            var favorites = last.FindAncestorOfType<ScrollViewer>()!;
            Assert.AreNotSame(Results(opened.Window), favorites);
            Assert.IsGreaterThan(favorites.Bounds.Height, Within(last, favorites).Bottom);
            last.BringIntoView();
            await IdleAsync(opened.Window);
            var shown = Within(last, favorites);
            Assert.IsTrue(shown.Top >= 0 && shown.Bottom <= favorites.Bounds.Height, $"{shown} in {favorites.Bounds.Height}");
            Assert.IsLessThanOrEqualTo(content.Bounds.Height, Within(favorites, content).Bottom);
            Assert.IsGreaterThanOrEqualTo(120, Results(opened.Window).Bounds.Height, $"The page is {content.Bounds.Height} high.");
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);
}
