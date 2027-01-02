using System.Collections.Concurrent;
using AgentReview.Core.AzureDevOps;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using FlowsRow = AgentReview.Desktop.InsertionsProvider.FlowsRow;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    /// <summary>How long a test waits on a held load, so a load that never gets there fails the test rather than hangs it.</summary>
    private static readonly TimeSpan GateBound = TimeSpan.FromSeconds(30);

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
            // Resolving on the UI thread blocks the test here too, so the wait ends and the test fails rather than hangs. A
            // load that stopped waiting wasn't held in the order the test chose, so releasing it fails.
            if (!gate.Released.Wait(TimeSpan.FromSeconds(10)))
                return () => gate.Finished.TrySetException(new TimeoutException("The held resolution stopped waiting before it was released."));
            return () => gate.Finished.TrySetResult();
        }
    }

    /// <summary>Lets the load resolve and waits until it has shown or dropped the result.</summary>
    private static async Task Release(ReviewWindow window, ResolveGate gate)
    {
        gate.Released.Set();
        await gate.Finished.Task.WaitAsync(GateBound);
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
            await gate.Reached.Task.WaitAsync(GateBound);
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
            await old.Reached.Task.WaitAsync(GateBound);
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
            await fresh.Reached.Task.WaitAsync(GateBound);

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
            await old.Reached.Task.WaitAsync(GateBound);
            var earlier = ShownInsertions(opened.Window)!;
            ado.Subscriptions = JsonList(Arcade("New"));
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            var later = ShownInsertions(opened.Window)!;
            Assert.AreNotSame(earlier, later);
            Assert.AreSame(earlier.Flows, later.Flows);
            Assert.IsGreaterThan(earlier.Sequence, later.Sequence);
            await fresh.Reached.Task.WaitAsync(GateBound);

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

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task AResolutionForAnEarlierAccountNeverShowsForTheNextOne(bool releasedBeforeTheSwitch) => s_session.Dispatch(async Task<bool> () =>
    {
        const string earlierChannel = "EarlierAccountChannel";
        var ado = new FakeVs { Subscriptions = JsonList(Arcade(earlierChannel)) };
        ado.Lists[s_inserter] = Roslyns(1);
        ado.Lists[s_otherInserter] = Roslyns(1);
        var gates = new ResolveGates();
        var old = gates.Add();
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), resolving: gates);
        try
        {
            await old.Reached.Task.WaitAsync(GateBound);
            var earlier = ShownInsertions(opened.Window)!.Flows;
            if (releasedBeforeTheSwitch)
            {
                await Release(opened.Window, old);
                CollectionAssert.AreEqual(new[] { $"dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|{earlierChannel}|enabled" },
                    FlowTexts(opened.Window));
            }

            // Azure CLI switched accounts, which the next load finds and reports.
            opened.Tokens.Next("y");
            await RefreshInsertions(opened);
            // Whichever order, the earlier account's load has finished before anything is checked.
            if (!releasedBeforeTheSwitch)
                await Release(opened.Window, old);
            Assert.AreEqual(Couldnt(AzureDevOpsText.AccountChanged), DiscoveryFailure(opened.Window));
            Assert.IsNull(InsertionsContent(opened.Window));

            ado.Subscriptions = JsonList(Arcade("New"));
            var fresh = gates.Add();
            opened.Tokens.Next("y");
            await RefreshInsertions(opened);
            await fresh.Reached.Task.WaitAsync(GateBound);
            await IdleAsync(opened.Window);
            var later = ShownInsertions(opened.Window)!;
            Assert.AreNotSame(earlier, later.Flows);
            Assert.IsNull(later.Flows.Last);
            Assert.AreEqual(Loading, FlowsOf(opened.Window).Status);
            Assert.IsEmpty(FlowTexts(opened.Window));
            AssertNothingShows(opened.Window, earlierChannel);

            await Release(opened.Window, fresh);
            await FlowsSettled(opened.Window);
            CollectionAssert.AreEqual(new[] { "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|New|enabled" }, FlowTexts(opened.Window));
            Assert.AreEqual("New", later.Flows.Last!.Flows.Single().Subscription.Channel);
            AssertNothingShows(opened.Window, earlierChannel);
            return true;
        }
        finally
        {
            old.Released.Set();
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    /// <summary>Checks that no text or automation name on the page includes <paramref name="value"/>.</summary>
    private static void AssertNothingShows(ReviewWindow window, string value)
    {
        foreach (var control in InsertionsContent(window)!.GetVisualDescendants().OfType<Control>())
        {
            var text = control switch { TextBlock block => block.Text, _ => null };
            Assert.IsFalse(text?.Contains(value, StringComparison.OrdinalIgnoreCase) == true, text);
            var name = AutomationProperties.GetName(control);
            Assert.IsFalse(name?.Contains(value, StringComparison.OrdinalIgnoreCase) == true, name);
        }
    }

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

    private static string[] ManyRepositories => [.. Enumerable.Range(1, 20).Select(i => $"dotnet/repo{i:00}")];

    private static FakeVs ManyFlows()
    {
        var ado = new FakeVs
        {
            Subscriptions = JsonList([Arcade(), .. ManyRepositories.Select(repository =>
                Sub("https://github.com/" + repository, "https://github.com/dotnet/roslyn", "C"))]),
        };
        ado.Lists[s_inserter] = Roslyns(1, 2);
        return ado;
    }

    /// <summary>
    /// Checks <paramref name="text"/> shows whole in the window and the page's viewport, and isn't within the favorite
    /// controls, which scroll and clip what they hold.
    /// </summary>
    private static void AssertInView(ReviewWindow window, string text)
    {
        var shown = InsertionsContent(window)!.GetVisualDescendants().OfType<SelectableTextBlock>().Single(block => block.Text == text);
        Assert.IsTrue(shown.IsEffectivelyVisible, text);
        var page = window.FindControl<ScrollViewer>("DiscoveryScroll")!;
        Assert.AreSame(page, shown.FindAncestorOfType<ScrollViewer>(), text);
        var at = Within(shown, window);
        Assert.IsTrue(at.Top >= 0 && at.Left >= 0 && at.Bottom <= window.Bounds.Height && at.Right <= window.Bounds.Width,
            $"{text} at {at} in {window.Bounds}");
        var viewport = Within(page, window);
        Assert.IsTrue(at.Top >= viewport.Top && at.Bottom <= viewport.Bottom, $"{text} at {at} in the page's viewport at {viewport}");
    }

    /// <summary>Scrolls the favorite controls as far down as they go.</summary>
    private static async Task ScrollControlsToEnd(ReviewWindow window)
    {
        var controls = Repositories(window).FindAncestorOfType<ScrollViewer>()!;
        controls.Offset = new Vector(0, controls.Extent.Height);
        await IdleAsync(window);
        Assert.IsGreaterThan(0, controls.Offset.Y, "The controls are taller than they can show.");
    }

    [TestMethod]
    [DataRow("unreadable")]
    [DataRow("read-only")]
    public Task FailuresShowOverManyFavoritesOnTheSmallestWindow(string scenario) => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = await OpenInsertions(ManyFlows(), scenario == "unreadable"
            ? settings => File.WriteAllText(settings, """{"version":1,"excluded":[],"favorites":"dotnet/roslyn"}""")
            : Favorites(ManyRepositories), width: 780, height: 480);
        try
        {
            await FlowsSettled(opened.Window);
            var unreadable = $"Couldn't read the product choices in {opened.Settings} when this page loaded.";
            var failed = $"Couldn't save the product choices to {opened.Settings}.";
            if (scenario == "read-only")
            {
                DenySettingsWrites(opened.Settings);
            }
            else
            {
                // An unreadable file's favorites aren't known, so these are added on the page, and none can be saved.
                foreach (var repository in ManyRepositories)
                    AddFavorite(opened.Window, repository);
                await IdleAsync(opened.Window);
                AssertInView(opened.Window, unreadable);
            }

            AddFavorite(opened.Window, "dotnet/arcade");
            await IdleAsync(opened.Window);
            await ScrollControlsToEnd(opened.Window);
            AssertInView(opened.Window, failed);
            if (scenario == "unreadable")
                AssertInView(opened.Window, unreadable);
            Assert.IsGreaterThanOrEqualTo(120, Results(opened.Window).Bounds.Height);

            ClickRow(opened.Window, "Remove favorite dotnet/repo10");
            await IdleAsync(opened.Window);
            await ScrollControlsToEnd(opened.Window);
            Assert.IsNull(RowButton(opened.Window, "Remove favorite dotnet/repo10"));
            AssertInView(opened.Window, failed);
            if (scenario == "unreadable")
                AssertInView(opened.Window, unreadable);
            Assert.IsGreaterThanOrEqualTo(120, Results(opened.Window).Bounds.Height);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
            if (scenario == "read-only")
                AllowSettingsWrites(opened.Settings);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task TabReachesEveryFavoriteOnTheSmallestWindow() => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = await OpenInsertions(ManyFlows(), Favorites(ManyRepositories), width: 780, height: 480);
        try
        {
            await FlowsSettled(opened.Window);
            Repositories(opened.Window).Focus(NavigationMethod.Tab);
            await IdleAsync(opened.Window);
            var last = RowButton(opened.Window, "Remove favorite dotnet/repo20")!;
            for (var i = 0; i < 40 && Focused(opened.Window) != last; i++)
                await Press(opened.Window, PhysicalKey.Tab);
            AssertFocusedInView(last);

            // Removing a favorite from the middle moves focus to the next one's Remove, which shows too.
            var middle = RowButton(opened.Window, "Remove favorite dotnet/repo10")!;
            for (var i = 0; i < 40 && Focused(opened.Window) != middle; i++)
                await Press(opened.Window, PhysicalKey.Tab, RawInputModifiers.Shift);
            AssertFocusedInView(middle);
            await Press(opened.Window, PhysicalKey.Enter);
            Assert.IsNull(RowButton(opened.Window, "Remove favorite dotnet/repo10"));
            AssertFocusedInView(RowButton(opened.Window, "Remove favorite dotnet/repo11")!);
            return true;

            void AssertFocusedInView(Button button)
            {
                Assert.AreSame(button, Focused(opened.Window));
                var favorites = button.FindAncestorOfType<ScrollViewer>();
                Assert.IsNotNull(favorites);
                Assert.AreNotSame(Results(opened.Window), favorites);
                var at = Within(button, favorites);
                Assert.IsTrue(at.Top >= 0 && at.Bottom <= favorites.Bounds.Height, $"{at} in {favorites.Bounds.Height}");
                var inWindow = Within(button, opened.Window);
                Assert.IsTrue(inWindow.Top >= 0 && inWindow.Bottom <= opened.Window.Bounds.Height, $"{inWindow} in {opened.Window.Bounds}");
                Assert.IsGreaterThanOrEqualTo(120, Results(opened.Window).Bounds.Height);
            }
        }
        finally
        {
            await CloseAsync(opened.Window);
        }

        static async Task Press(ReviewWindow window, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            window.KeyPressQwerty(key, modifiers);
            window.KeyReleaseQwerty(key, modifiers);
            await IdleAsync(window);
        }
    }, TestContext.CancellationToken);
}
