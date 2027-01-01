using System.Collections.Concurrent;
using AgentReview.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Automation;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using AutomatedRowItem = AgentReview.Desktop.InsertionsProvider.AutomatedRowItem;
using FlowsRow = AgentReview.Desktop.InsertionsProvider.FlowsRow;
using PrHandoff = AgentReview.Desktop.InsertionsProvider.PrHandoff;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private const string CodeflowName = "codeflow PR else/renamed#42";
    private const string AutomatedName = "localization PR else/renamed#43";

    /// <summary>Lookups of repository 901, each of which the test can hold and then fail, in the order they're made.</summary>
    private sealed class HeldResolves
    {
        private readonly ConcurrentQueue<(TaskCompletionSource Waiting, TaskCompletionSource Release, string Failure)> _steps = new();
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public (TaskCompletionSource Waiting, TaskCompletionSource Release) Hold(string failure)
        {
            var step = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), failure);
            _steps.Enqueue(step);
            return (step.Item1, step.Item2);
        }

        public async Task<string> Respond()
        {
            Interlocked.Increment(ref _calls);
            if (!_steps.TryDequeue(out var step))
                return """{"id":901,"full_name":"else/renamed"}""";
            step.Waiting.TrySetResult();
            await step.Release.Task;
            throw new CommandException(step.Failure);
        }
    }

    /// <summary>
    /// Runs a click's async handlers on the UI thread as usual while counting them, so a test can wait for a handler to end
    /// even when what it ends with is dropped rather than shown.
    /// </summary>
    private sealed class HandlerTracker : SynchronizationContext
    {
        private int _running;
        private TaskCompletionSource _idle = NewIdle();

        private static TaskCompletionSource NewIdle()
        {
            var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            idle.SetResult();
            return idle;
        }

        public int Running => Volatile.Read(ref _running);

        /// <summary>Completes once every handler started under this context has ended.</summary>
        public Task Idle => Volatile.Read(ref _idle).Task;

        public void Run(Action click)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                click();
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }

        public override void OperationStarted()
        {
            if (Interlocked.Increment(ref _running) == 1)
                Volatile.Write(ref _idle, new(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        public override void OperationCompleted()
        {
            if (Interlocked.Decrement(ref _running) == 0)
                Volatile.Read(ref _idle).TrySetResult();
        }

        public override void Post(SendOrPostCallback callback, object? state) =>
            Avalonia.Threading.Dispatcher.UIThread.Post(() => callback(state));

        public override void Send(SendOrPostCallback callback, object? state) =>
            Avalonia.Threading.Dispatcher.UIThread.Invoke(() => callback(state));

        public override SynchronizationContext CreateCopy() => this;
    }

    /// <summary>A favorite with a codeflow pull request, 42, and an automated one, 43, in the same repository.</summary>
    private async Task<(InsertionsWindow Opened, HeldResolves Resolves)> OpenHandoffInsertions(bool otherPage = false)
    {
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", []);
        var ado = new FakeVs { Subscriptions = JsonList(Sub("https://github.com/dotnet/arcade", "https://github.com/else/renamed", "C")) };
        ado.Lists[s_inserter] = Roslyns(1);
        var github = new FakeCodeflow();
        github.Prs[Incoming("else/renamed")] = [CodeflowPr(42, "[main] Update dependencies from dotnet/arcade", repository: "else/renamed", repositoryId: 901)];
        Automated(github, 43, "Localized file check-in by OneLocBuild Task: 43", repository: "else/renamed", repositoryId: 901);
        var gh = new TargetGitHub();
        var resolves = new HeldResolves();
        gh.Overrides["repositories/901"] = resolves.Respond;
        var opened = await OpenInsertions(ado, Favorites("else/renamed"), height: 3000, github: github, reviews: gh.Service(),
            catalog: new WorkspaceCatalog([], [dest]), otherPage: otherPage);
        SelectDestination(opened.Window, opened.Page.Name);
        await opened.Page.CurrentLoad;
        await WaitFor(() => RowButton(opened.Window, $"Add {CodeflowName} to a workspace") is not null
            && RowButton(opened.Window, $"Add {AutomatedName} to a workspace") is not null, opened.Window);
        return (opened, resolves);
    }

    private static object[] InsertionItems(Control? content) =>
        [.. content!.GetLogicalDescendants().OfType<ItemsControl>().First(control => control is not ComboBox).ItemsSource!.Cast<object>()];

    /// <summary>The handoff the content's item for pull request <paramref name="number"/> carries.</summary>
    private static PrHandoff? PrHandoffOf(Control? content, int number) => InsertionItems(content).Single(item => item switch
    {
        FlowsRow { Codeflow.Primary.Number: var pr } => pr == number,
        AutomatedRowItem { Row.Pr.Number: var pr } => pr == number,
        _ => false,
    }) switch
    {
        FlowsRow row => row.Handoff,
        AutomatedRowItem row => row.Handoff,
        _ => null,
    };

    /// <summary>The realized row of the pull request named <paramref name="name"/>.</summary>
    private static Grid PrRow(ReviewWindow window, string name) => RowButton(window, $"Open {name}")!.FindAncestorOfType<Grid>()!;

    private static bool PrShown(ReviewWindow window, string name, int number, PrHandoff expected) =>
        PrHandoffOf(InsertionsContent(window), number) == expected && RowButton(window, $"Open {name}") is not null
        && PrRow(window, name).GetVisualDescendants().OfType<SelectableTextBlock>().Any(block => block.Text == expected.Text);

    /// <summary>Waits for the row to show the handoff, in its color, with its actions offered only when it isn't pending.</summary>
    private static async Task AssertPrShown(ReviewWindow window, string name, int number, PrHandoff expected)
    {
        await WaitFor(() => PrShown(window, name, number, expected), window);
        var line = PrRow(window, name).GetVisualDescendants().OfType<SelectableTextBlock>().Single(block => block.Text == expected.Text);
        Assert.AreSame(Application.Current!.FindResource(expected.Failed ? "Red" : "Base04"), line.Foreground);
        Assert.AreEqual(!expected.Pending, RowButton(window, $"Add {name} to a workspace")!.IsEnabled);
        Assert.AreEqual(!expected.Pending, RowButton(window, $"Create a workspace from {name}")!.IsEnabled);
    }

    private static PrHandoff Pending(string text) => new(text, Pending: true, Failed: false);

    private static PrHandoff Failure(int number, string failure) =>
        new($"Couldn't add else/renamed#{number}: {failure}", Pending: false, Failed: true);

    /// <summary>Opens the row's workspace menu with a real click and leaves it open.</summary>
    private static async Task<MenuFlyoutPresenter> OpenAddMenu(ReviewWindow window, string name)
    {
        // Opening and closing it once waits until the row can be clicked.
        await AddFromRowAsync(window, name, null);
        var add = RowButton(window, $"Add {name} to a workspace")!;
        var center = add.TranslatePoint(new Point(add.Bounds.Width / 2, add.Bounds.Height / 2), window)!.Value;
        window.MouseDown(center, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(center, MouseButton.Left, RawInputModifiers.None);
        await IdleAsync(window);
        return window.GetVisualDescendants().OfType<MenuFlyoutPresenter>().Single();
    }

    private static void Choose(MenuFlyoutPresenter menu, string workspace) =>
        menu.GetRealizedContainers().OfType<MenuItem>().Single(choice => AutomationProperties.GetName(choice) == $"Add to {workspace}")
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    [TestMethod]
    [DataRow("codeflow", "add")]
    [DataRow("codeflow", "new")]
    [DataRow("automated", "add")]
    [DataRow("automated", "new")]
    public Task PullRequestHandoffFromInsertionsSaysHowItEndedOnItsRow(string kind, string action) => s_session.Dispatch(async Task<bool> () =>
    {
        var (opened, resolves) = await OpenHandoffInsertions();
        try
        {
            var window = opened.Window;
            var (name, number, sibling) = kind == "codeflow" ? (CodeflowName, 42, 43) : (AutomatedName, 43, 42);
            var held = resolves.Hold("gh: connection reset");
            if (action == "add")
                await AddFromRowAsync(window, name, "Dest");
            else
                ClickRow(window, $"Create a workspace from {name}");
            await WaitForSignal(held.Waiting.Task);
            await AssertPrShown(window, name, number, Pending(action == "add" ? "Adding to Dest..." : "Creating a workspace..."));
            // The disabled buttons aren't the only guard: the handler refuses a second handoff of the same pull request.
            ClickRow(window, $"Create a workspace from {name}");
            await IdleAsync(window);
            Assert.AreEqual(1, resolves.Calls);

            held.Release.SetResult();
            await AssertPrShown(window, name, number, Failure(number, "gh: connection reset"));
            Assert.IsNull(PrHandoffOf(InsertionsContent(window), sibling), "Another pull request of the repository isn't affected.");
            Assert.AreEqual(1, resolves.Calls);
            Assert.AreEqual(1, Saved(opened.Database).Workspaces.Length, "Nothing was created.");
            Assert.IsEmpty(Saved(opened.Database).Workspaces.Single().Items);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task InsertionsHandoffStartedFromAnOpenMenuWaitsForTheOnePending() => s_session.Dispatch(async Task<bool> () =>
    {
        var (opened, resolves) = await OpenHandoffInsertions();
        try
        {
            var window = opened.Window;
            var menu = await OpenAddMenu(window, CodeflowName);
            var held = resolves.Hold("gh: first");
            ClickRow(window, $"Create a workspace from {CodeflowName}");
            await WaitForSignal(held.Waiting.Task);

            // The menu was built before the handoff started, so only the handler can refuse it.
            Choose(menu, "Dest");
            menu.Close();
            await IdleAsync(window);
            Assert.AreEqual(1, resolves.Calls);
            await AssertPrShown(window, CodeflowName, 42, Pending("Creating a workspace..."));

            held.Release.SetResult();
            await AssertPrShown(window, CodeflowName, 42, Failure(42, "gh: first"));
            Assert.AreEqual(1, resolves.Calls);
            Assert.IsNull(PrHandoffOf(InsertionsContent(window), 43));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task InsertionsHandoffOutlivesItsRowBeingRebuilt() => s_session.Dispatch(async Task<bool> () =>
    {
        var (opened, resolves) = await OpenHandoffInsertions();
        try
        {
            var window = opened.Window;
            var held = resolves.Hold("gh: connection reset");
            await AddFromRowAsync(window, AutomatedName, "Dest");
            await WaitForSignal(held.Waiting.Task);
            await AssertPrShown(window, AutomatedName, 43, Pending("Adding to Dest..."));
            var earlier = PrRow(window, AutomatedName);

            // Choosing products rebuilds every row.
            var roslyn = ProductBox(window, "Roslyn");
            roslyn.IsChecked = false;
            await IdleAsync(window);
            Assert.IsEmpty(ListRows(window), "The rows were rebuilt without Roslyn's.");
            await AssertPrShown(window, AutomatedName, 43, Pending("Adding to Dest..."));
            Assert.AreNotSame(earlier, PrRow(window, AutomatedName));

            ClickRow(window, $"Create a workspace from {AutomatedName}");
            await IdleAsync(window);
            Assert.AreEqual(1, resolves.Calls);

            held.Release.SetResult();
            await AssertPrShown(window, AutomatedName, 43, Failure(43, "gh: connection reset"));
            Assert.IsNull(PrHandoffOf(InsertionsContent(window), 42));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("refresh", true)]
    [DataRow("refresh", false)]
    [DataRow("return", true)]
    [DataRow("return", false)]
    public Task InsertionsHandoffCarriesOverToTheAccountsNextContent(string how, bool reloadFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var (opened, resolves) = await OpenHandoffInsertions(otherPage: true);
        try
        {
            var window = opened.Window;
            var held = resolves.Hold("gh: connection reset");
            await AddFromRowAsync(window, CodeflowName, "Dest");
            await WaitForSignal(held.Waiting.Task);
            var earlier = InsertionsContent(window)!;

            opened.Tokens.Next("x");
            var list = opened.Ado.Hold(ListKey(s_inserter, 0));
            if (how == "refresh")
                ClickNamed(window, "DiscoveryRefresh");
            else
            {
                SelectDestination(window, OtherPage);
                await IdleAsync(window);
                SelectDestination(window, opened.Page.Name);
            }
            await list.Reached.Task;
            await IdleAsync(window);
            Assert.AreSame(earlier, InsertionsContent(window), "The page keeps its content while it reloads.");

            async Task Reload()
            {
                list.Answer.SetResult(null);
                await opened.Page.CurrentLoad;
                await WaitFor(() => InsertionsContent(window) != earlier
                    && RowButton(window, $"Add {CodeflowName} to a workspace") is not null, window);
                Assert.IsFalse(earlier.IsAttachedToVisualTree());
            }
            if (reloadFirst)
            {
                await Reload();
                await AssertPrShown(window, CodeflowName, 42, Pending("Adding to Dest..."));
                ClickRow(window, $"Create a workspace from {CodeflowName}");
                await IdleAsync(window);
                Assert.AreEqual(1, resolves.Calls, "The new content refuses a second handoff of the pull request.");
                held.Release.SetResult();
            }
            else
            {
                held.Release.SetResult();
                await AssertPrShown(window, CodeflowName, 42, Failure(42, "gh: connection reset"));
                await Reload();
            }
            await AssertPrShown(window, CodeflowName, 42, Failure(42, "gh: connection reset"));
            Assert.IsNull(PrHandoffOf(InsertionsContent(window), 43));
            Assert.AreEqual(1, resolves.Calls);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task InsertionsHandoffForAnEarlierAccountNeverReachesTheNextOne(bool oldFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var (opened, resolves) = await OpenHandoffInsertions();
        try
        {
            var window = opened.Window;
            var github = opened.GitHub;
            // A menu and button realized for the earlier account, for a pull request with no handoff of its own, which stay
            // invocable after its content is gone.
            var menu = await OpenAddMenu(window, AutomatedName);
            var create = RowButton(window, $"Create a workspace from {AutomatedName}")!;
            var old = resolves.Hold("gh: old reset");
            var handlers = new HandlerTracker();
            handlers.Run(() => ClickRow(window, $"Create a workspace from {CodeflowName}"));
            await WaitForSignal(old.Waiting.Task);
            Assert.AreEqual(1, handlers.Running, "The earlier account's handoff is under way.");
            var earlier = InsertionsContent(window)!;

            var epoch = window.AccountEpochForTesting;
            github.AccountId = 2;
            var probe = github.Hold("user");
            ToggleSettings(window, open: true);
            await IdleAsync(window);
            opened.Tokens.Next("x");
            ToggleSettings(window, open: false);
            await opened.Page.CurrentLoad;
            await WaitForSignal(probe.Reached.Task);
            var replacement = opened.Tokens.Next("x", gated: true)!;
            probe.Answer.SetResult(null);
            await WaitFor(() => window.AccountEpochForTesting == epoch + 1, window);
            await IdleAsync(window);
            Assert.IsFalse(earlier.IsAttachedToVisualTree());

            // While the next account's content loads, the earlier one's actions no longer hand anything off.
            handlers.Run(() => Choose(menu, "Dest"));
            menu.Close();
            handlers.Run(() => create.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            await IdleAsync(window);
            Assert.AreEqual(1, resolves.Calls);
            Assert.AreEqual(1, handlers.Running, "The earlier account's actions end without starting anything.");

            replacement.SetResult();
            await opened.Page.CurrentLoad;
            await WaitFor(() => InsertionsContent(window) is { } content && content != earlier
                && RowButton(window, $"Add {CodeflowName} to a workspace") is not null, window);
            Assert.IsNull(PrHandoffOf(InsertionsContent(window), 42), "The next account's rows don't show the earlier one's handoff.");
            Assert.IsNull(PrHandoffOf(InsertionsContent(window), 43), "The earlier account's actions recorded nothing.");
            Assert.IsTrue(RowButton(window, $"Create a workspace from {CodeflowName}")!.IsEnabled);

            var fresh = resolves.Hold("gh: new reset");
            await AddFromRowAsync(window, CodeflowName, "Dest");
            await WaitForSignal(fresh.Waiting.Task);
            Assert.AreEqual(2, resolves.Calls, "The earlier account's pending handoff doesn't block this one's.");
            await AssertPrShown(window, CodeflowName, 42, Pending("Adding to Dest..."));

            async Task ReleaseOld()
            {
                old.Release.SetResult();
                // The earlier account's result is dropped rather than shown, so only its handler ending says it's done.
                await WaitForSignal(handlers.Idle);
                await IdleAsync(window);
            }
            if (oldFirst)
            {
                await ReleaseOld();
                await AssertPrShown(window, CodeflowName, 42, Pending("Adding to Dest..."));
                fresh.Release.SetResult();
            }
            else
            {
                fresh.Release.SetResult();
                await AssertPrShown(window, CodeflowName, 42, Failure(42, "gh: new reset"));
                await ReleaseOld();
            }
            await AssertPrShown(window, CodeflowName, 42, Failure(42, "gh: new reset"));
            Assert.IsFalse(ContentTexts(window).Any(text => text.Contains("old reset", StringComparison.Ordinal)));
            Assert.IsNull(PrHandoffOf(InsertionsContent(window), 43));
            Assert.AreEqual(2, resolves.Calls);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task InsertionsHandoffOutlivesItsAutomatedRowBeingReadAgain() => s_session.Dispatch(async Task<bool> () =>
    {
        var (opened, resolves) = await OpenHandoffInsertions();
        try
        {
            var window = opened.Window;
            var github = opened.GitHub;
            var held = resolves.Hold("gh: connection reset");
            await AddFromRowAsync(window, AutomatedName, "Dest");
            await WaitForSignal(held.Waiting.Task);

            // The refreshed content shows the earlier automated pull requests while it reads them again.
            var read = github.Hold(AutomatedKey("else/renamed"));
            opened.Tokens.Next("x");
            var earlier = InsertionsContent(window);
            await RefreshInsertions(opened);
            await WaitForSignal(read.Reached.Task);
            await WaitFor(() => InsertionsContent(window) != earlier && RowButton(window, $"Open {AutomatedName}") is not null, window);
            await AssertPrShown(window, AutomatedName, 43, Pending("Adding to Dest..."));
            var row = PrRow(window, AutomatedName);

            Automated(github, 44, "Localized file check-in by OneLocBuild Task: 44", repository: "else/renamed", repositoryId: 901);
            read.Answer.SetResult(null);
            await WaitFor(() => RowButton(window, "Open localization PR else/renamed#44") is not null, window);
            Assert.AreNotSame(row, PrRow(window, AutomatedName), "The read replaced the row.");
            await AssertPrShown(window, AutomatedName, 43, Pending("Adding to Dest..."));
            ClickRow(window, $"Create a workspace from {AutomatedName}");
            await IdleAsync(window);
            Assert.AreEqual(1, resolves.Calls);

            held.Release.SetResult();
            await AssertPrShown(window, AutomatedName, 43, Failure(43, "gh: connection reset"));
            Assert.IsNull(PrHandoffOf(InsertionsContent(window), 42));
            Assert.IsNull(PrHandoffOf(InsertionsContent(window), 44));
            Assert.AreEqual(1, resolves.Calls);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);
    [TestMethod]
    public Task InsertionsHandoffCarriesOnWhileThePageIsLeft() => s_session.Dispatch(async Task<bool> () =>
    {
        var (opened, resolves) = await OpenHandoffInsertions(otherPage: true);
        try
        {
            var window = opened.Window;
            var held = resolves.Hold("gh: connection reset");
            await AddFromRowAsync(window, CodeflowName, "Dest");
            await WaitForSignal(held.Waiting.Task);
            var content = InsertionsContent(window)!;

            SelectDestination(window, OtherPage);
            await IdleAsync(window);
            Assert.IsFalse(content.IsAttachedToVisualTree());
            // The page reloads when it's chosen again; held, it keeps the same content meanwhile.
            opened.Tokens.Next("x");
            var list = opened.Ado.Hold(ListKey(s_inserter, 0));
            SelectDestination(window, opened.Page.Name);
            await list.Reached.Task;
            await IdleAsync(window);
            Assert.AreSame(content, InsertionsContent(window));
            Assert.IsTrue(content.IsAttachedToVisualTree());
            await AssertPrShown(window, CodeflowName, 42, Pending("Adding to Dest..."));

            ClickRow(window, $"Create a workspace from {CodeflowName}");
            await IdleAsync(window);
            Assert.AreEqual(1, resolves.Calls);

            held.Release.SetResult();
            await AssertPrShown(window, CodeflowName, 42, Failure(42, "gh: connection reset"));
            Assert.AreSame(content, InsertionsContent(window));
            Assert.IsNull(PrHandoffOf(content, 43));
            list.Answer.SetResult(null);
            await opened.Page.CurrentLoad;
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);
}
