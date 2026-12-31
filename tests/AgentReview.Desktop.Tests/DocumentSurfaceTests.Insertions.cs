using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentReview.Core;
using AgentReview.Core.AzureDevOps;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ListRow = AgentReview.Desktop.InsertionsProvider.ListRow;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private static readonly string s_inserter = InsertionsProvider.CreatorIds[0];
    private static readonly string s_otherInserter = InsertionsProvider.CreatorIds[1];
    private const string Decoy = "00000000-0000-0000-0000-00000000dec0";
    private const string OtherPage = "Other page";

    /// <summary>A request the test answers when it chooses, with its own response or the default one.</summary>
    private sealed class VsHold
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HttpResponseMessage?> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Answered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Whether the response arrives on a thread-pool thread, as a real one does, rather than the UI thread.</summary>
        public bool OnPool { get; init; }

        /// <summary>The cancellation the held request was sent with.</summary>
        public CancellationToken Token { get; set; }
    }

    /// <summary>A JSON body that signals once the client has read it and disposed of it.</summary>
    private sealed class ReadSignal(string json, ManualResetEventSlim read) : StringContent(json, Encoding.UTF8, "application/json")
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            read.Set();
        }
    }

    /// <summary>
    /// Azure DevOps as the insertions page reads it. Pull request lists page only by <c>$top</c> and <c>$skip</c>, with no
    /// continuation header; each pull request's threads, policy evaluations and builds are empty unless a test answers them.
    /// </summary>
    private sealed class FakeVs : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, ConcurrentQueue<VsHold>> _holds = new();

        public ConcurrentQueue<string> Requests { get; } = new();

        /// <summary>Requests to Maestro, kept apart so counts of Azure DevOps requests don't depend on when flows load.</summary>
        public ConcurrentQueue<string> MaestroRequests { get; } = new();

        /// <summary>The host and token label of every request.</summary>
        public ConcurrentQueue<(string Host, string Label)> Bearers { get; } = new();

        /// <summary>The bodies Maestro answers with, unless a test answers otherwise.</summary>
        public string Subscriptions { get; set; } = "[]";

        public string DefaultChannels { get; set; } = "[]";

        /// <summary>Each account's pull requests, as Azure DevOps lists them for <c>searchCriteria.status=all</c>.</summary>
        public ConcurrentDictionary<string, string[]> Lists { get; } = new();

        /// <summary>Answers a request by key, such as <c>builds:5</c> or <c>list:{creator}:all:100</c>, before the defaults.</summary>
        public Func<string, HttpResponseMessage?>? Respond { get; set; }

        public Func<string, Task>? Before { get; set; }

        /// <summary>Holds the next request with <paramref name="key"/> until the test answers it.</summary>
        public VsHold Hold(string key, bool onPool = false)
        {
            var hold = new VsHold { OnPool = onPool };
            _holds.GetOrAdd(key, _ => new()).Enqueue(hold);
            return hold;
        }

        public int Count(string key) => Requests.Count(request => request == key);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Split('=', 2)).ToDictionary(part => part[0], part => Uri.UnescapeDataString(part[1]));
            var path = uri.AbsolutePath;
            Bearers.Enqueue((uri.Host, request.Headers.Authorization!.Parameter!.Split('.')[^1]));
            string key;
            if (uri.Host == "maestro.dot.net")
                key = path.EndsWith("/subscriptions", StringComparison.Ordinal) ? "maestro:subscriptions" : "maestro:default-channels";
            else if (path.EndsWith("/pullrequests", StringComparison.Ordinal))
                key = $"list:{query["searchCriteria.creatorId"]}:{query["searchCriteria.status"]}:{query["$skip"]}";
            else if (path.EndsWith("/threads", StringComparison.Ordinal))
                key = $"threads:{path.Split('/')[^2]}";
            else if (path.EndsWith("/policy/evaluations", StringComparison.Ordinal))
                key = $"policies:{query["artifactId"].Split('/')[^1]}";
            else
                key = $"builds:{query["branchName"].Split('/')[2]}";
            (key.StartsWith("maestro:", StringComparison.Ordinal) ? MaestroRequests : Requests).Enqueue(key);
            if (Before is { } before)
                await before(key);
            if (_holds.TryGetValue(key, out var holds) && holds.TryDequeue(out var hold))
            {
                hold.Token = cancellationToken;
                hold.Reached.SetResult();
                var held = hold.OnPool ? await hold.Answer.Task.ConfigureAwait(false) : await hold.Answer.Task;
                hold.Answered.SetResult();
                if (held is not null)
                    return held;
            }
            if (Respond?.Invoke(key) is { } answer)
                return answer;
            if (key == "maestro:subscriptions")
                return Json(Subscriptions);
            if (key == "maestro:default-channels")
                return Json(DefaultChannels);
            if (!key.StartsWith("list:", StringComparison.Ordinal))
                return Json("""{"value":[]}""");
            var items = Lists.GetValueOrDefault(query["searchCriteria.creatorId"]) ?? [];
            var page = items.Skip(int.Parse(query["$skip"])).Take(int.Parse(query["$top"]));
            return Json($$"""{"value":[{{string.Join(",", page)}}],"count":{{page.Count()}}}""");
        }
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>Threads whose validation summary names <paramref name="regressions"/>, to tell one response from another.</summary>
    private static HttpResponseMessage Regressions(int regressions) => Json($$$"""{"value":[{"comments":[{"content":"We've started VS64 Perf DDRITs","author":{"displayName":"Bot"}},{"content":"{{{regressions}}} regressions found","author":{"displayName":"VSEng Perf"}}]}]}""");

    private static string Pr(int id, string creator, string title, string status = "active", bool draft = false, int hoursAgo = 1) =>
        JsonSerializer.Serialize(new
        {
            pullRequestId = id,
            title,
            status,
            isDraft = draft,
            creationDate = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero).AddHours(-hoursAgo).ToString("O"),
            createdBy = new { id = creator, displayName = "Inserter" },
        });

    private static string Roslyn(int id) => $"Roslyn 'main/20261201.{id}' Insertion into main";

    private static string[] Roslyns(params int[] ids) => [.. ids.Select(id => Pr(id, s_inserter, Roslyn(id), hoursAgo: id))];

    private static string ListKey(string creator, int skip) => $"list:{creator}:all:{skip}";

    private sealed record InsertionsWindow(ReviewWindow Window, AdoTokens Tokens, FakeVs Ado, AdoClock Clock, DiscoveryDestination Page,
        string Settings, ConcurrentQueue<Uri> Launched, AdoTokens Maestro)
    {
        public FakeCodeflow GitHub { get; init; } = null!;
        public InsertionsProvider Provider { get; init; } = null!;
        public string Database { get; init; } = "";
    }

    /// <param name="otherPage">Adds a second page to switch to, after the insertions page.</param>
    /// <param name="prepareMaestro">
    /// Queues Maestro tokens; once they run out, each is for the account Azure DevOps last gave a token for.
    /// </param>
    /// <param name="github">GitHub as codeflow reads it; by default it finds no pull requests.</param>
    /// <param name="notifications">A notifications page to add after the insertions page.</param>
    private async Task<InsertionsWindow> OpenInsertions(FakeVs ado, Action<string>? prepareSettings = null, double height = 900,
        Action<AdoTokens>? prepareTokens = null, bool otherPage = false, Action<AdoTokens>? prepareMaestro = null,
        double width = 1000, ResolveGates? resolving = null, FakeCodeflow? github = null, ReviewService? reviews = null,
        WorkspaceCatalog? catalog = null, IDiscoveryProvider? notifications = null)
    {
        var clock = new AdoClock();
        var tokens = new AdoTokens(clock);
        tokens.Next("x");
        prepareTokens?.Invoke(tokens);
        var maestro = new AdoTokens(clock) { Prefix = "maestro-", Fallback = () => tokens.LastAccount };
        prepareMaestro?.Invoke(maestro);
        var database = SeedCatalog(catalog ?? WorkspaceCatalog.Empty);
        // A directory of its own, so a test can deny writes to it.
        var settings = Path.Combine(Directory.CreateDirectory(Path.ChangeExtension(database, ".insertions")).FullName, "insertion-products.json");
        prepareSettings?.Invoke(settings);
        github ??= new FakeCodeflow();
        var provider = new InsertionsProvider(new InsertionProducts(settings), tokens, maestro, new HttpClient(ado), clock, github.Source(clock))
        {
            ResolvingForTesting = resolving is null ? null : resolving.Run,
            CodeflowEndedForTesting = github.Ended.Enqueue,
            AutomatedEndedForTesting = github.AutomatedEnded.Enqueue,
            ManifestEndedForTesting = github.ManifestEnded.Enqueue,
        };
        IDiscoveryProvider[] providers = [provider, .. otherPage ? [new PlaceholderDiscoveryProvider("other", OtherPage, "O", "Other.")]
            : Array.Empty<IDiscoveryProvider>(), .. notifications is null ? [] : new[] { notifications }];
        var launched = new ConcurrentQueue<Uri>();
        var window = new ReviewWindow(null, reviews ?? new ReviewService(), new WorkspaceCatalogStore(database),
            reviewState: new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db")),
            sessions: Sessions, watchers: Watches.Service, time: Time, discovery: providers)
        {
            Width = width,
            Height = height,
            LaunchTargetUri = uri =>
            {
                launched.Enqueue(uri);
                return Task.FromResult(true);
            },
        };
        window.Show();
        await IdleAsync(window);
        var page = Page(window, provider.Name);
        await page.CurrentLoad;
        await IdleAsync(window);
        return new(window, tokens, ado, clock, page, settings, launched, maestro) { GitHub = github, Database = database, Provider = provider };
    }

    private static async Task RefreshInsertions(InsertionsWindow opened)
    {
        ClickNamed(opened.Window, "DiscoveryRefresh");
        await opened.Page.CurrentLoad;
        await IdleAsync(opened.Window);
    }

    private static InsertionsSnapshot? ShownInsertions(ReviewWindow window) => ShownSnapshot(window) as InsertionsSnapshot;

    /// <summary>The provider content the page holds, whether or not anything covers it.</summary>
    private static Control? InsertionsContent(ReviewWindow window) => window.FindControl<ContentControl>("DiscoveryContent")!.Content as Control;

    /// <summary>The rows <paramref name="content"/> lists, in order, including any it doesn't realize on screen.</summary>
    private static ListRow[] ListRows(Control? content) =>
        [.. content?.GetLogicalDescendants().OfType<ItemsControl>().First(control => control is not ComboBox).ItemsSource?.OfType<ListRow>() ?? []];

    private static ListRow[] ListRows(ReviewWindow window) => ListRows(InsertionsContent(window));

    private static ListRow ListRowOf(ReviewWindow window, int id) => ListRows(window).Single(row => row.Row.Id == id);

    private static InsertionsProvider.ListFooter Footer(ReviewWindow window) =>
        InsertionsContent(window)!.GetLogicalDescendants().OfType<ItemsControl>().First(control => control is not ComboBox).ItemsSource!.OfType<InsertionsProvider.ListFooter>().Single();

    private static bool Settled(ListRow row) => row is { Loading: false, Details: not null };

    private static CheckBox ProductBox(ReviewWindow window, string name) =>
        InsertionsContent(window)!.GetVisualDescendants().OfType<CheckBox>().Single(box => AutomationProperties.GetName(box) == name);

    private static void LoadChecks(ReviewWindow window, int id) => InsertionsContent(window)!.GetVisualDescendants().OfType<Button>()
        .Single(button => AutomationProperties.GetName(button) is { } name && name.EndsWith($"checks for insertion PR {id}", StringComparison.Ordinal))
        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void ToggleSettings(ReviewWindow window, bool open)
    {
        var settings = window.FindControl<ToggleButton>("SettingsButton")!;
        settings.IsChecked = open;
        settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.AreEqual(!open, window.FindControl<Border>("DiscoveryPage")!.IsEffectivelyVisible);
    }

    private static int[] CheckRequests(FakeVs ado, int id) => [ado.Count($"threads:{id}"), ado.Count($"policies:{id}"), ado.Count($"builds:{id}")];

    /// <summary>Lets the UI thread run what's queued, such as the end of a request the test just answered.</summary>
    private static async Task DrainAsync()
    {
        for (var i = 0; i < 5; i++)
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    /// <summary>The control the list builds for its last item, scrolled into view so it's realized.</summary>
    private static async Task<Button> LoadMoreButton(ReviewWindow window)
    {
        var list = InsertionsContent(window)!.GetLogicalDescendants().OfType<ItemsControl>().First(control => control is not ComboBox);
        list.ScrollIntoView(list.ItemCount - 1);
        await DrainAsync();
        return RowButton(window, "Load more insertions")!;
    }

    private static async Task ClickLoadMore(ReviewWindow window) =>
        (await LoadMoreButton(window)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [TestMethod]
    public Task InsertionsListTheKnownCreatorsPullRequestsAndLoadTheRecentOnesChecks() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        // A pull request another account created is mixed in, and one listed for both accounts is shown once.
        ado.Lists[s_inserter] = [.. Enumerable.Range(1, 12).Select(id => id == 7 ? Pr(id, Decoy, Roslyn(id))
            : Pr(id, s_inserter, id == 3 ? "Razor 'main/1.3' Insertion into main" : Roslyn(id), draft: id == 3, hoursAgo: id)),
            Pr(900, s_inserter, "Update dependencies", "completed", hoursAgo: 300)];
        ado.Lists[s_otherInserter] = [Pr(5, s_otherInserter, Roslyn(5), hoursAgo: 5), Pr(13, s_otherInserter, "Razor 'main/1.4' Insertion into main", "abandoned", hoursAgo: 0)];
        var opened = await OpenInsertions(ado, height: 2000);
        try
        {
            Assert.IsNull(DiscoveryFailure(opened.Window));
            CollectionAssert.AreEqual(new[] { ListKey(s_inserter, 0), ListKey(s_otherInserter, 0) },
                ado.Requests.Where(key => key.StartsWith("list:", StringComparison.Ordinal)).ToArray());
            CollectionAssert.AreEqual(new[] { 13, 1, 2, 3, 4, 5, 6, 8, 9, 10, 11, 12, 900 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());
            var recent = new[] { 13, 1, 2, 3, 4, 5, 6, 8, 9, 10 };
            await WaitFor(() => recent.All(id => Settled(ListRowOf(opened.Window, id))), opened.Window);
            CollectionAssert.AreEquivalent(recent.Select(id => $"threads:{id}").ToArray(),
                ado.Requests.Where(key => key.StartsWith("threads:", StringComparison.Ordinal)).ToArray());
            Assert.IsNull(ListRowOf(opened.Window, 11).Details);
            var texts = ContentTexts(opened.Window);
            Assert.AreEqual(3, texts.Count(text => text == "Checks not loaded."));
            CollectionAssert.Contains(texts, "Roslyn · active · 1 hour ago");
            CollectionAssert.Contains(texts, "Razor · draft · 3 hours ago");
            CollectionAssert.Contains(texts, $"Razor · abandoned · {ReviewWindow.Ago(TimeSpan.Zero)}");
            CollectionAssert.Contains(texts, "Unknown product · completed · " + ReviewWindow.Ago(TimeSpan.FromHours(300)));

            // Loading one row's checks asks for its checks alone and changes only it.
            var others = ListRows(opened.Window).Where(row => row.Row.Id != 11).ToArray();
            LoadChecks(opened.Window, 11);
            await WaitFor(() => Settled(ListRowOf(opened.Window, 11)), opened.Window);
            CollectionAssert.AreEqual(new[] { 1, 1, 1 }, CheckRequests(ado, 11));
            CollectionAssert.AreEqual(others, ListRows(opened.Window).Where(row => row.Row.Id != 11).ToArray());

            // Choosing products filters at once, without reading the list again, and the choice is kept in its own file.
            // Checks that were loaded are kept, so only a row that newly became one of the most recent is asked for.
            var requested = ado.Requests.Count;
            ProductBox(opened.Window, "Razor").IsChecked = false;
            await IdleAsync(opened.Window);
            StringAssert.Contains(File.ReadAllText(opened.Settings), "\"Razor\"");
            CollectionAssert.AreEqual(new[] { 1, 2, 4, 5, 6, 8, 9, 10, 11, 12, 900 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());
            await WaitFor(() => Settled(ListRowOf(opened.Window, 12)), opened.Window);
            CollectionAssert.AreEqual(new[] { "threads:12", "policies:12", "builds:12" }, ado.Requests.Skip(requested).ToArray());

            // Showing every product clears every choice; the rows it shows again already have their checks.
            requested = ado.Requests.Count;
            ClickRow(opened.Window, "Show all products");
            await IdleAsync(opened.Window);
            Assert.AreEqual(13, ListRows(opened.Window).Length);
            Assert.AreEqual(0, new InsertionProducts(opened.Settings).Load().Excluded.Length);
            Assert.IsFalse(RowButton(opened.Window, "Show all products")!.IsEnabled);
            Assert.AreEqual(requested, ado.Requests.Count);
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
    public Task InsertionsShowTheListBeforeAnyChecksAndEachRowAsItsChecksLoad(bool firstFinishesFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = Roslyns(1, 2);
        var holds = new Dictionary<int, VsHold> { [1] = ado.Hold("threads:1"), [2] = ado.Hold("threads:2") };
        var opened = await OpenInsertions(ado);
        try
        {
            Assert.AreEqual(DiscoveryState.Populated, opened.Page.State);
            await holds[1].Reached.Task;
            await holds[2].Reached.Task;
            Assert.IsTrue(ListRows(opened.Window).All(row => row is { Loading: true, Details: null }));
            Assert.AreEqual(2, ContentTexts(opened.Window).Count(text => text == "Loading checks..."));

            var (first, second) = firstFinishesFirst ? (1, 2) : (2, 1);
            holds[first].Answer.SetResult(Regressions(first));
            await WaitFor(() => Settled(ListRowOf(opened.Window, first)), opened.Window);
            Assert.AreEqual($"DDRIT: {first} regression{(first == 1 ? "" : "s")}", ListRowOf(opened.Window, first).Details!.Checks!.Validation);
            Assert.IsTrue(ListRowOf(opened.Window, second).Loading);
            holds[second].Answer.SetResult(Regressions(second));
            await WaitFor(() => Settled(ListRowOf(opened.Window, second)), opened.Window);
            Assert.IsTrue(Settled(ListRowOf(opened.Window, first)));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task InsertionsShowOneRowsFailedChecksAndLinkBuildsOnlyByTheirIds() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = Roslyns(1, 2, 3, 4, 5, 6);
        const string rejected = """{"value":[{"status":"rejected","configuration":{"settings":{"displayName":"CloudBuild"}}},{"status":"approved"}]}""";
        ado.Respond = key => key switch
        {
            "threads:1" => new HttpResponseMessage(HttpStatusCode.InternalServerError),
            "builds:2" => Json("""{"value":[{"id":"9","buildNumber":"1","definition":{"id":1,"name":"PR"}}]}"""),
            "policies:3" or "policies:4" => Json(rejected),
            "builds:3" => Json("""{"value":[{"id":4242,"buildNumber":"20261227.4","result":"failed","definition":{"id":8,"name":"CloudBuild - PR"},"url":"https://evil.example/build","_links":{"web":{"href":"https://evil.example/web"}}},{"id":4000,"buildNumber":"20261226.1","result":"succeeded","definition":{"id":8,"name":"CloudBuild - PR"}}]}"""),
            "threads:5" => Regressions(2),
            _ => null,
        };
        var opened = await OpenInsertions(ado, height: 2000);
        try
        {
            await WaitFor(() => ListRows(opened.Window).All(Settled), opened.Window);
            var rows = ListRows(opened.Window).ToDictionary(row => row.Row.Id, row => row.Details!);
            Assert.AreEqual(new InsertionDetails(null, AzureDevOpsText.For(AdoFailure.NetworkFailure)), rows[1]);
            Assert.AreEqual(new InsertionDetails(null, AzureDevOpsText.For(AdoFailure.InvalidResponse)), rows[2]);
            Assert.IsTrue(rows.Where(row => row.Key > 2).All(row => row.Value.Error is null));
            Assert.AreEqual("DDRIT: 2 regressions", rows[5].Checks!.Validation);
            var texts = ContentTexts(opened.Window);
            CollectionAssert.Contains(texts, $"Couldn't load checks. {AzureDevOpsText.For(AdoFailure.NetworkFailure)}");
            CollectionAssert.Contains(texts, "Failing build: CloudBuild - PR 20261227.4");
            Assert.AreEqual(2, texts.Count(text => text == "Failing policies: CloudBuild"));
            // An empty build list neither links a build nor claims the checks passed.
            Assert.IsFalse(texts.Any(text => text.StartsWith("No failing policies or builds", StringComparison.Ordinal)));
            Assert.AreEqual(1, InsertionsContent(opened.Window)!.GetVisualDescendants().OfType<Button>()
                .Count(button => AutomationProperties.GetName(button)!.StartsWith("Open build", StringComparison.Ordinal)));

            ClickRow(opened.Window, "Open build CloudBuild - PR 20261227.4");
            ClickRow(opened.Window, "Open insertion PR 3");
            await IdleAsync(opened.Window);
            CollectionAssert.AreEqual(new[]
            {
                new Uri("https://dev.azure.com/devdiv/DevDiv/_build/results?buildId=4242"),
                new Uri("https://dev.azure.com/devdiv/DevDiv/_git/VS/pullrequest/3"),
            }, opened.Launched.ToArray());

            // Checks that can't be read again keep the earlier ones, shown as stale.
            var respond = ado.Respond;
            ado.Respond = key => key == "threads:3" ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : respond!(key);
            LoadChecks(opened.Window, 3);
            await WaitFor(() => ListRowOf(opened.Window, 3) is { Loading: false, Details.IsStale: true }, opened.Window);
            Assert.AreSame(rows[3].Checks, ListRowOf(opened.Window, 3).Details!.Checks);
            await IdleAsync(opened.Window);
            texts = ContentTexts(opened.Window);
            CollectionAssert.Contains(texts, $"Couldn't refresh checks; showing earlier ones. {AzureDevOpsText.For(AdoFailure.NetworkFailure)}");
            CollectionAssert.Contains(texts, "Failing build: CloudBuild - PR 20261227.4");

            // A failure that isn't Azure DevOps's own is shown only as fixed text.
            ado.Before = key => key == "threads:6" ? Task.FromException(new InvalidOperationException("Bearer SECRET-6")) : Task.CompletedTask;
            LoadChecks(opened.Window, 6);
            await WaitFor(() => ListRowOf(opened.Window, 6) is { Loading: false, Details.IsStale: true }, opened.Window);
            Assert.AreEqual(AzureDevOpsText.For(AdoFailure.NetworkFailure), ListRowOf(opened.Window, 6).Details!.Error);
            await IdleAsync(opened.Window);
            Assert.IsFalse(ContentTexts(opened.Window).Any(text => text.Contains("SECRET", StringComparison.Ordinal)));
            ado.Before = null;

            // A pull request that completed keeps its checks without asking again, and shows them as stale when they can't be
            // read once more.
            ado.Lists[s_inserter] = [.. Roslyns(1, 2, 3, 5, 6), Pr(4, s_inserter, Roslyn(4), "completed", hoursAgo: 4)];
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            var completed = ListRowOf(opened.Window, 4);
            Assert.AreEqual(InsertionStatus.Completed, completed.Row.Status);
            Assert.AreSame(rows[4], completed.Details);
            Assert.AreEqual(1, ado.Count("threads:4"));
            var before = ado.Respond;
            ado.Respond = key => key == "threads:4" ? new HttpResponseMessage(HttpStatusCode.Forbidden) : before!(key);
            LoadChecks(opened.Window, 4);
            await WaitFor(() => ListRowOf(opened.Window, 4) is { Loading: false, Details.IsStale: true }, opened.Window);
            Assert.AreSame(rows[4].Checks, ListRowOf(opened.Window, 4).Details!.Checks);
            await IdleAsync(opened.Window);
            CollectionAssert.Contains(ContentTexts(opened.Window),
                $"Couldn't refresh checks; showing earlier ones. {AzureDevOpsText.For(AdoFailure.PermissionDenied)}");
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("unreadable")]
    [DataRow("read-only")]
    public Task InsertionsReportProductChoicesTheyCantReadOrSaveAndLeaveTheFile(string scenario) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        var bytes = scenario == "unreadable" ? "{\"version\":2}"u8.ToArray() : "{\"version\":1}"u8.ToArray();
        var opened = await OpenInsertions(ado, settings => File.WriteAllBytes(settings, bytes));
        try
        {
            var texts = ContentTexts(opened.Window);
            var unreadable = $"Couldn't read the product choices in {opened.Settings} when this page loaded.";
            Assert.AreEqual(scenario == "unreadable", texts.Contains(unreadable));
            Assert.AreEqual(1, texts.Count(text => text == "No insertion PRs for the selected products."));

            ado.Lists[s_inserter] = [Pr(1, s_inserter, Roslyn(1)), Pr(2, s_inserter, "Razor 'main/1.3' Insertion into main")];
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            if (scenario == "read-only")
                DenySettingsWrites(opened.Settings);
            // A choice that can't be saved still applies to this page, and every control shows it; nothing is read again.
            var requested = ado.Requests.Count;
            var roslyn = ProductBox(opened.Window, "Roslyn");
            roslyn.IsChecked = false;
            await IdleAsync(opened.Window);
            var failed = $"Couldn't save the product choices to {opened.Settings}.";
            CollectionAssert.Contains(ContentTexts(opened.Window), failed);
            // The read error stays a fact about the load, true even though the rows are now filtered.
            Assert.AreEqual(scenario == "unreadable", ContentTexts(opened.Window).Contains(unreadable));
            Assert.AreEqual(false, roslyn.IsChecked);
            Assert.AreSame(roslyn, ProductBox(opened.Window, "Roslyn"), "Nothing reloaded as though the choice was saved.");
            CollectionAssert.AreEqual(new[] { 2 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());
            Assert.IsTrue(RowButton(opened.Window, "Show all products")!.IsEnabled);
            Assert.AreEqual(requested, ado.Requests.Count);
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(opened.Settings));

            // Showing every product that can't be saved either shows every row, with every box checked.
            ClickRow(opened.Window, "Show all products");
            await IdleAsync(opened.Window);
            CollectionAssert.Contains(ContentTexts(opened.Window), failed);
            Assert.AreEqual(true, roslyn.IsChecked);
            Assert.AreEqual(true, ProductBox(opened.Window, "Razor").IsChecked);
            CollectionAssert.AreEqual(new[] { 2, 1 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());
            Assert.IsFalse(RowButton(opened.Window, "Show all products")!.IsEnabled);
            Assert.AreEqual(requested, ado.Requests.Count);
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(opened.Settings));

            if (scenario == "read-only")
            {
                // Once saving works again, the next choice saves exactly what the boxes show.
                AllowSettingsWrites(opened.Settings);
                ProductBox(opened.Window, "Razor").IsChecked = false;
                await IdleAsync(opened.Window);
                CollectionAssert.AreEqual(new[] { "Razor" }, new InsertionProducts(opened.Settings).Load().Excluded.ToArray());
                CollectionAssert.DoesNotContain(ContentTexts(opened.Window), failed);
                CollectionAssert.AreEqual(new[] { 1 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());
                Assert.AreEqual(requested, ado.Requests.Count);
            }
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
            AllowSettingsWrites(opened.Settings);
        }
    }, TestContext.CancellationToken);

    /// <summary>
    /// Makes saving the product choices fail. Replacing a file needs write access to its directory on Unix, but to the file
    /// itself on Windows.
    /// </summary>
    private static void DenySettingsWrites(string settings)
    {
        var directory = Path.GetDirectoryName(settings)!;
        if (OperatingSystem.IsWindows())
            File.SetAttributes(settings, FileAttributes.ReadOnly);
        else
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        // An account that ignores these permissions, such as root, can't show the failure.
        var probe = Path.Combine(directory, ".probe");
        try
        {
            if (OperatingSystem.IsWindows())
                File.OpenWrite(settings).Dispose();
            else
                File.WriteAllBytes(probe, []);
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }
        File.Delete(probe);
        AllowSettingsWrites(settings);
        Assert.Inconclusive("This account can write the settings despite its permissions.");
    }

    private static void AllowSettingsWrites(string settings)
    {
        if (OperatingSystem.IsWindows())
        {
            if (File.Exists(settings))
                File.SetAttributes(settings, FileAttributes.Normal);
        }
        else
        {
            File.SetUnixFileMode(Path.GetDirectoryName(settings)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }


    [TestMethod]
    public Task AnInsertionsListThatFailsKeepsItsEarlierRowsAndThePicker() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = [.. Enumerable.Range(1, 100).Select(id => Pr(id, s_inserter, Roslyn(id), hoursAgo: id))];
        ado.Respond = key => key == ListKey(s_otherInserter, 0) ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
        var opened = await OpenInsertions(ado);
        try
        {
            Assert.IsNull(DiscoveryFailure(opened.Window));
            Assert.AreEqual(0, ListRows(opened.Window).Length);
            CollectionAssert.Contains(ContentTexts(opened.Window), $"Couldn't load VS insertions. {AzureDevOpsText.For(AdoFailure.NetworkFailure)}");
            Assert.IsNotNull(RowButton(opened.Window, "Show all products"));
            Assert.IsFalse(Footer(opened.Window).More);

            ado.Respond = null;
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            Assert.AreEqual(100, ListRows(opened.Window).Length);
            Assert.IsTrue(Footer(opened.Window).More);

            ado.Respond = key => key == ListKey(s_inserter, 0) ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            Assert.IsNull(DiscoveryFailure(opened.Window));
            Assert.AreEqual(100, ListRows(opened.Window).Length);
            CollectionAssert.Contains(ContentTexts(opened.Window),
                $"Couldn't refresh VS insertions; showing earlier results. {AzureDevOpsText.For(AdoFailure.NetworkFailure)}");
            Assert.IsFalse(Footer(opened.Window).More, "Earlier rows can't say where the next page starts.");
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AListThatCantBeReadAgainKeepsTheRowsLoadMoreAdded() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        // The first account has a third page and the other only a second; one product is named only on a later page.
        ado.Lists[s_inserter] = [.. Enumerable.Range(1, 250).Select(id =>
            Pr(id, s_inserter, id == 150 ? "Razor 'main/1.3' Insertion into main" : Roslyn(id), hoursAgo: id))];
        ado.Lists[s_otherInserter] = [.. Enumerable.Range(1001, 120).Select(id => Pr(id, s_otherInserter, Roslyn(id), hoursAgo: id))];
        var opened = await OpenInsertions(ado);
        try
        {
            await ClickLoadMore(opened.Window);
            await WaitFor(() => !Footer(opened.Window).Loading, opened.Window);
            CollectionAssert.AreEqual(Ids(200, 120), Shown());
            var content = InsertionsContent(opened.Window);

            // A refresh that ends the load keeps the page as it is, and where loading more continues.
            opened.Tokens.Next("x", error: new AdoFailureException(AdoFailure.Expired));
            await RefreshInsertions(opened);
            Assert.AreSame(content, InsertionsContent(opened.Window));
            CollectionAssert.AreEqual(Ids(200, 120), Shown());
            var requested = ado.Requests.Count;
            await ClickLoadMore(opened.Window);
            await WaitFor(() => !Footer(opened.Window).Loading, opened.Window);
            CollectionAssert.AreEqual(new[] { ListKey(s_inserter, 200) }, ado.Requests.Skip(requested).ToArray());
            CollectionAssert.AreEqual(Ids(250, 120), Shown());

            // A list that can't be read again shows every row the page had, once, but can't load more from them.
            ado.Respond = key => key == ListKey(s_inserter, 0) ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
            opened.Tokens.Next("x");
            requested = ado.Requests.Count;
            await RefreshInsertions(opened);
            await DrainAsync();
            Assert.AreNotSame(content, InsertionsContent(opened.Window));
            CollectionAssert.AreEqual(Ids(250, 120), Shown());
            Assert.IsTrue(ShownInsertions(opened.Window)!.Stale);
            CollectionAssert.Contains(ContentTexts(opened.Window),
                $"Couldn't refresh VS insertions; showing earlier results. {AzureDevOpsText.For(AdoFailure.NetworkFailure)}");
            Assert.IsFalse(Footer(opened.Window).More);
            Assert.IsNotNull(ProductBox(opened.Window, "Razor"));
            // Only the list was asked for again; the most recent rows kept their checks.
            CollectionAssert.AreEqual(new[] { ListKey(s_inserter, 0) }, ado.Requests.Skip(requested).ToArray());

            // A list read again starts over from each account's first page.
            ado.Respond = null;
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            CollectionAssert.AreEqual(Ids(100, 100), Shown());
            requested = ado.Requests.Count;
            await ClickLoadMore(opened.Window);
            await WaitFor(() => !Footer(opened.Window).Loading, opened.Window);
            CollectionAssert.AreEqual(new[] { ListKey(s_inserter, 100), ListKey(s_otherInserter, 100) }, ado.Requests.Skip(requested).ToArray());
            CollectionAssert.AreEqual(Ids(200, 120), Shown());
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }

        static int[] Ids(int first, int other) => [.. Enumerable.Range(1, first).Concat(Enumerable.Range(1001, other)).Order()];

        int[] Shown() => [.. ListRows(opened.Window).Select(row => row.Row.Id).Order()];
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task RowsLoadedMoreAreKeptByAFailedRefreshOnlyIfTheyArriveFirst(bool moreFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = [.. Enumerable.Range(1, 150).Select(id => Pr(id, s_inserter, Roslyn(id), hoursAgo: id))];
        var opened = await OpenInsertions(ado);
        try
        {
            var earlier = InsertionsContent(opened.Window)!;
            var more = ado.Hold(ListKey(s_inserter, 100));
            await ClickLoadMore(opened.Window);
            await more.Reached.Task;
            var list = ado.Hold(ListKey(s_inserter, 0));
            opened.Tokens.Next("x");
            ClickNamed(opened.Window, "DiscoveryRefresh");
            var load = opened.Page.CurrentLoad;
            await list.Reached.Task;
            if (moreFirst)
            {
                more.Answer.SetResult(null);
                await WaitFor(() => !Footer(opened.Window).Loading, opened.Window);
                Assert.AreEqual(150, ListRows(opened.Window).Length);
            }
            list.Answer.SetResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            await load;
            await IdleAsync(opened.Window);
            Assert.AreNotSame(earlier, InsertionsContent(opened.Window));
            Assert.IsFalse(earlier.IsAttachedToVisualTree());
            if (!moreFirst)
            {
                // The page it was loading more for has been replaced, so its late page is dropped.
                more.Answer.SetResult(null);
                await more.Answered.Task;
                await DrainAsync();
            }
            var count = moreFirst ? 150 : 100;
            CollectionAssert.AreEqual(Enumerable.Range(1, count).ToArray(), ListRows(opened.Window).Select(row => row.Row.Id).Order().ToArray());
            Assert.AreEqual(count, ShownInsertions(opened.Window)!.Shown.Rows.Length);
            Assert.IsFalse(Footer(opened.Window).More);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task InsertionsNamingFurtherProductsAreTheirOwnProduct() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        // Title forms from vs-insertions' own parser tests: text after the build names a combined product; text before is a prefix.
        ado.Lists[s_inserter] = [Pr(1, s_inserter, "Razor 'main/1.3' Insertion into main", hoursAgo: 1),
            Pr(2, s_inserter, "[d17.10 P2] Razor 'main/20240219.2' and LiveShare Insertion into main", hoursAgo: 2),
            Pr(3, s_inserter, Roslyn(3), hoursAgo: 3),
            Pr(4, s_inserter, "[d17.10 P2] Roslyn and Razor 'main/20240212.11' Insertion into main", hoursAgo: 4)];
        var opened = await OpenInsertions(ado, settings => File.WriteAllText(settings, """{"version":1}"""));
        try
        {
            CollectionAssert.AreEqual(new[] { "Razor", "Razor and LiveShare", "Roslyn" }, Boxes());
            CollectionAssert.AreEqual(new[] { "Razor", "Razor and LiveShare", "Roslyn", "Razor" },
                ListRows(opened.Window).Select(row => row.Row.Product).ToArray());

            // Excluding Razor leaves the combined insertion, which is a product of its own.
            ProductBox(opened.Window, "Razor").IsChecked = false;
            await IdleAsync(opened.Window);
            CollectionAssert.AreEqual(new[] { 2, 3 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());
            CollectionAssert.AreEqual(new[] { "Razor" }, new InsertionProducts(opened.Settings).Load().Excluded.ToArray());

            ProductBox(opened.Window, "Razor and LiveShare").IsChecked = false;
            await IdleAsync(opened.Window);
            CollectionAssert.AreEqual(new[] { 3 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());
            CollectionAssert.AreEqual(new[] { "Razor", "Razor and LiveShare" }, new InsertionProducts(opened.Settings).Load().Excluded.ToArray());

            // The page loaded again reads the same choices back.
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            CollectionAssert.AreEqual(new[] { "Razor", "Razor and LiveShare", "Roslyn" }, Boxes());
            Assert.AreEqual(false, ProductBox(opened.Window, "Razor").IsChecked);
            Assert.AreEqual(false, ProductBox(opened.Window, "Razor and LiveShare").IsChecked);
            Assert.AreEqual(true, ProductBox(opened.Window, "Roslyn").IsChecked);
            CollectionAssert.AreEqual(new[] { 3 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }

        string[] Boxes() => [.. InsertionsContent(opened.Window)!.GetVisualDescendants().OfType<CheckBox>()
            .Select(box => AutomationProperties.GetName(box)!)];
    }, TestContext.CancellationToken);
    [TestMethod]
    public Task ProductsFirstListedByLoadMoreCanBeChosenToo() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = [.. Enumerable.Range(1, 100).Select(id => Pr(id, s_inserter, Roslyn(id), hoursAgo: id)),
            .. Enumerable.Range(101, 5).Select(id => Pr(id, s_inserter, "Razor 'main/1.3' Insertion into main", hoursAgo: id)),
            Pr(106, s_inserter, "Update dependencies", hoursAgo: 106)];
        var opened = await OpenInsertions(ado, settings => File.WriteAllText(settings, """{"version":1}"""));
        try
        {
            CollectionAssert.AreEqual(new[] { "Roslyn" }, Boxes());
            DenySettingsWrites(opened.Settings);
            var roslyn = ProductBox(opened.Window, "Roslyn");
            roslyn.IsChecked = false;
            await IdleAsync(opened.Window);
            CollectionAssert.Contains(ContentTexts(opened.Window), $"Couldn't save the product choices to {opened.Settings}.");
            Assert.AreEqual(0, ListRows(opened.Window).Length);

            // The later page's product is offered beside the others, and the choice that couldn't be saved is kept.
            await ClickLoadMore(opened.Window);
            await WaitFor(() => !Footer(opened.Window).Loading, opened.Window);
            Assert.AreEqual(106, ShownInsertions(opened.Window)!.Shown.Rows.Length);
            CollectionAssert.AreEqual(new[] { 101, 102, 103, 104, 105, 106 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());
            CollectionAssert.AreEqual(new[] { "Razor", "Roslyn" }, Boxes());
            Assert.AreSame(roslyn, ProductBox(opened.Window, "Roslyn"));
            Assert.AreEqual(false, roslyn.IsChecked);
            Assert.AreEqual(true, ProductBox(opened.Window, "Razor").IsChecked);

            AllowSettingsWrites(opened.Settings);
            ProductBox(opened.Window, "Razor").IsChecked = false;
            await IdleAsync(opened.Window);
            CollectionAssert.AreEquivalent(new[] { "Roslyn", "Razor" }, new InsertionProducts(opened.Settings).Load().Excluded.ToArray());
            CollectionAssert.AreEqual(new[] { 106 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());

            // A list that can't be read again keeps the later page's rows, filtered by the saved choice it offers.
            ado.Respond = key => key == ListKey(s_inserter, 0) ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            Assert.IsTrue(ShownInsertions(opened.Window)!.Stale);
            Assert.AreEqual(106, ShownInsertions(opened.Window)!.Shown.Rows.Length);
            CollectionAssert.AreEqual(new[] { 106 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());
            CollectionAssert.AreEqual(new[] { "Razor", "Roslyn" }, Boxes());
            Assert.AreEqual(false, ProductBox(opened.Window, "Razor").IsChecked);
            Assert.AreEqual(false, ProductBox(opened.Window, "Roslyn").IsChecked);
            CollectionAssert.AreEquivalent(new[] { "Roslyn", "Razor" }, new InsertionProducts(opened.Settings).Load().Excluded.ToArray());
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
            AllowSettingsWrites(opened.Settings);
        }

        string[] Boxes() => [.. InsertionsContent(opened.Window)!.GetVisualDescendants().OfType<CheckBox>()
            .Select(box => AutomationProperties.GetName(box)!)];
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("hidden first page")]
    [DataRow("recent rows loaded")]
    [DataRow("covered")]
    public Task LoadMoreLoadsChecksForTheRecentRowsItFirstShows(string scenario) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        var later = scenario == "recent rows loaded" ? "Roslyn 'main/1.3' Insertion into main" : "Razor 'main/1.3' Insertion into main";
        ado.Lists[s_inserter] = [.. Enumerable.Range(1, 100).Select(id => Pr(id, s_inserter, Roslyn(id), hoursAgo: id)),
            .. Enumerable.Range(101, 3).Select(id => Pr(id, s_inserter, later, hoursAgo: id))];
        var excluded = scenario == "recent rows loaded" ? "[]" : """["Roslyn"]""";
        var opened = await OpenInsertions(ado, settings => File.WriteAllText(settings, $$"""{"version":1,"excluded":{{excluded}}}"""));
        try
        {
            if (scenario == "recent rows loaded")
                await WaitFor(() => Enumerable.Range(1, 10).All(id => Settled(ListRowOf(opened.Window, id))), opened.Window);
            else
                Assert.AreEqual(0, ListRows(opened.Window).Length);
            var checks = CheckCount();

            var list = scenario == "covered" ? ado.Hold(ListKey(s_inserter, 100)) : null;
            await ClickLoadMore(opened.Window);
            if (list is not null)
            {
                // The page arrives while Settings covers the list, so nothing new is asked for.
                await list.Reached.Task;
                ToggleSettings(opened.Window, open: true);
                await IdleAsync(opened.Window);
                list.Answer.SetResult(null);
            }
            await WaitFor(() => !Footer(opened.Window).Loading, opened.Window);
            await DrainAsync();
            Assert.AreEqual(103, ShownInsertions(opened.Window)!.Shown.Rows.Length);
            if (scenario == "hidden first page")
            {
                // The later page's rows are the most recent shown, so their checks load as the first page's would have.
                await WaitFor(() => Enumerable.Range(101, 3).All(id => Settled(ListRowOf(opened.Window, id))), opened.Window);
                foreach (var id in new[] { 101, 102, 103 })
                    CollectionAssert.AreEqual(new[] { 1, 1, 1 }, CheckRequests(ado, id));
                Assert.AreEqual(checks + 9, CheckCount());
            }
            else
            {
                Assert.AreEqual(checks, CheckCount());
            }
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }

        int CheckCount() => ado.Requests.Count(key => !key.StartsWith("list:", StringComparison.Ordinal));
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("2 regressions found|Rerun requested", "DDRIT: 2 regressions", DisplayName = "A later note keeps the result")]
    [DataRow("2 regressions found|The test run passed", "DDRIT: passed", DisplayName = "A later result replaces it")]
    [DataRow("Rerun requested", "DDRIT: unknown result", DisplayName = "No result")]
    public Task AValidationRunShowsItsLatestReportWithAResult(string reports, string expected) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = [Pr(1, s_inserter, Roslyn(1))];
        var comments = string.Join(",", ["""{"content":"We've started VS64 Perf DDRITs","author":{"displayName":"Bot"}}""",
            .. reports.Split('|').Select(report => $$$"""{"content":"{{{report}}}","author":{"displayName":"VSEng Perf"}}""")]);
        ado.Respond = key => key == "threads:1" ? Json($$$"""{"value":[{"comments":[{{{comments}}}]}]}""") : null;
        var opened = await OpenInsertions(ado);
        try
        {
            await WaitFor(() => Settled(ListRowOf(opened.Window, 1)), opened.Window);
            Assert.AreEqual(expected, ListRowOf(opened.Window, 1).Details!.Checks!.Validation);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AValidationSummaryNamesOnlyTheRunsItLooksFor() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = [Pr(1, s_inserter, Roslyn(1))];
        // Required Tests ran and failed; it's reported as the policy it is, and the summary doesn't claim nothing ran.
        ado.Respond = key => key switch
        {
            "threads:1" => Json("""{"value":[{"comments":[{"content":"__Required__ tests have been launched","author":{"displayName":"VSEng Bot"}}]}]}"""),
            "policies:1" => Json("""{"value":[{"status":"rejected","configuration":{"settings":{"displayName":"Required Tests"}}}]}"""),
            _ => null,
        };
        var opened = await OpenInsertions(ado);
        try
        {
            await WaitFor(() => Settled(ListRowOf(opened.Window, 1)), opened.Window);
            var checks = ListRowOf(opened.Window, 1).Details!.Checks!;
            CollectionAssert.AreEqual(new[] { "Required Tests" }, checks.FailingPolicies.ToArray());
            Assert.AreEqual("No DDRIT or Speedometer runs found.", checks.Validation);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);
    [TestMethod]
    public Task ShowingAllProductsNeedsNoTokenOrRequest() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = [Pr(1, s_inserter, Roslyn(1)), Pr(2, s_inserter, "Razor 'main/1.3' Insertion into main", hoursAgo: 2)];
        var opened = await OpenInsertions(ado, settings => File.WriteAllText(settings, """{"version":1,"excluded":["Roslyn"]}"""));
        try
        {
            CollectionAssert.AreEqual(new[] { 2 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());
            await WaitFor(() => Settled(ListRowOf(opened.Window, 2)), opened.Window);
            // Were anything read again, it would end on this sign-in failure.
            opened.Tokens.Next("x", error: new AdoFailureException(AdoFailure.Expired));
            var tokens = opened.Tokens.Count;
            var requested = ado.Requests.Count;
            var content = InsertionsContent(opened.Window);

            ClickRow(opened.Window, "Show all products");
            await IdleAsync(opened.Window);
            Assert.AreEqual(0, new InsertionProducts(opened.Settings).Load().Excluded.Length);
            Assert.AreSame(content, InsertionsContent(opened.Window));
            Assert.AreEqual(true, ProductBox(opened.Window, "Roslyn").IsChecked);
            Assert.AreEqual(true, ProductBox(opened.Window, "Razor").IsChecked);
            CollectionAssert.AreEqual(new[] { 1, 2 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());
            Assert.IsFalse(RowButton(opened.Window, "Show all products")!.IsEnabled);
            Assert.IsNull(DiscoveryFailure(opened.Window));
            Assert.AreEqual(tokens, opened.Tokens.Count);
            // The row it shows again is among the most recent, so its checks load as they would have at first.
            await WaitFor(() => Settled(ListRowOf(opened.Window, 1)), opened.Window);
            CollectionAssert.AreEqual(new[] { "threads:1", "policies:1", "builds:1" }, ado.Requests.Skip(requested).ToArray());
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("saved")]
    [DataRow("saved-while-loading")]
    [DataRow("failed-while-loading")]
    [DataRow("saved-while-loading-unreadable")]
    public Task AChoiceSavedWhileTheListLoadsOutlastsTheFileThatLoadRead(string order) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = [Pr(1, s_inserter, Roslyn(1)), Pr(2, s_inserter, "Razor 'main/1.3' Insertion into main", hoursAgo: 2)];
        var opened = await OpenInsertions(ado, settings => File.WriteAllText(settings, """{"version":1}"""));
        try
        {
            var before = File.ReadAllBytes(opened.Settings);
            opened.Tokens.Next("x");
            if (order == "saved")
            {
                ProductBox(opened.Window, "Roslyn").IsChecked = false;
                await RefreshInsertions(opened);
            }
            else
            {
                if (order == "saved-while-loading-unreadable")
                    File.WriteAllText(opened.Settings, """{"version":2}""");
                // The load has read the file by the time it asks for the list.
                var list = ado.Hold(ListKey(s_inserter, 0));
                ClickNamed(opened.Window, "DiscoveryRefresh");
                var load = opened.Page.CurrentLoad;
                await list.Reached.Task;
                if (order == "failed-while-loading")
                    DenySettingsWrites(opened.Settings);
                else if (order == "saved-while-loading-unreadable")
                    File.WriteAllBytes(opened.Settings, before);
                ProductBox(opened.Window, "Roslyn").IsChecked = false;
                await IdleAsync(opened.Window);
                list.Answer.SetResult(null);
                await load;
                await IdleAsync(opened.Window);
            }

            var saved = order != "failed-while-loading";
            if (order != "saved")
                Assert.IsTrue(ShownInsertions(opened.Window)!.Choice.Excluded.IsEmpty, "The load read the file before the choice was saved.");
            Assert.AreEqual(!saved, ProductBox(opened.Window, "Roslyn").IsChecked);
            CollectionAssert.AreEqual(saved ? new[] { 2 } : new[] { 1, 2 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());
            CollectionAssert.AreEqual(saved ? new[] { "Roslyn" } : Array.Empty<string>(),
                new InsertionProducts(opened.Settings).Load().Excluded.ToArray());
            CollectionAssert.DoesNotContain(ContentTexts(opened.Window), $"Couldn't save the product choices to {opened.Settings}.");
            if (!saved)
                CollectionAssert.AreEqual(before, File.ReadAllBytes(opened.Settings));
            // A file the load couldn't read is still reported, even though a choice saved since is the one shown.
            Assert.AreEqual(order == "saved-while-loading-unreadable", ContentTexts(opened.Window).Contains(
                $"Couldn't read the product choices in {opened.Settings} when this page loaded."));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
            AllowSettingsWrites(opened.Settings);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ProductBoxesKeepKeyboardFocusAsTheChoiceChanges() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        // The next page names a product sorted before the others, so its box is added before the focused one.
        ado.Lists[s_inserter] = [.. Enumerable.Range(1, 99).Select(id => Pr(id, s_inserter, Roslyn(id), hoursAgo: id)),
            Pr(100, s_inserter, "Razor 'main/1.3' Insertion into main", hoursAgo: 100),
            Pr(101, s_inserter, "Arcade 'main/1.4' Insertion into main", hoursAgo: 101)];
        var opened = await OpenInsertions(ado, settings => File.WriteAllText(settings, """{"version":1}"""));
        try
        {
            var window = opened.Window;
            var roslyn = ProductBox(window, "Roslyn");
            var all = RowButton(window, "Show all products")!;
            var failed = $"Couldn't save the product choices to {opened.Settings}.";

            // Each press toggles the focused box once and saves it, and the box keeps focus.
            Assert.IsTrue(roslyn.Focus(NavigationMethod.Tab));
            await Press(window, PhysicalKey.Space);
            Assert.AreEqual(false, roslyn.IsChecked);
            CollectionAssert.AreEqual(new[] { "Roslyn" }, Saved());
            Assert.AreSame(roslyn, Focused());
            await Press(window, PhysicalKey.Space);
            Assert.AreEqual(true, roslyn.IsChecked);
            Assert.AreEqual(0, Saved().Length);
            Assert.AreSame(roslyn, Focused());

            // A press whose choice can't be saved still applies it, shows why, and keeps focus.
            DenySettingsWrites(opened.Settings);
            await Press(window, PhysicalKey.Space);
            Assert.AreEqual(false, roslyn.IsChecked);
            CollectionAssert.Contains(ContentTexts(window), failed);
            Assert.AreSame(roslyn, Focused());

            // Showing every product disables the button, so focus moves to the first product, whether or not it's saved.
            Assert.IsTrue(all.Focus(NavigationMethod.Tab));
            await Press(window, PhysicalKey.Space);
            Assert.IsFalse(all.IsEnabled);
            Assert.AreEqual(true, roslyn.IsChecked);
            Assert.AreSame(ProductBox(window, "Razor"), Focused());
            CollectionAssert.Contains(ContentTexts(window), failed);
            Assert.AreEqual(0, Saved().Length);
            AllowSettingsWrites(opened.Settings);
            Assert.IsTrue(roslyn.Focus(NavigationMethod.Tab));
            await Press(window, PhysicalKey.Space);
            CollectionAssert.AreEqual(new[] { "Roslyn" }, Saved());
            Assert.IsTrue(all.Focus(NavigationMethod.Tab));
            await Press(window, PhysicalKey.Space);
            Assert.IsFalse(all.IsEnabled);
            Assert.AreEqual(0, Saved().Length);
            CollectionAssert.DoesNotContain(ContentTexts(window), failed);
            Assert.AreSame(ProductBox(window, "Razor"), Focused());

            // A box added before the focused one leaves focus where it was.
            Assert.IsTrue(roslyn.Focus(NavigationMethod.Tab));
            await ClickLoadMore(window);
            await WaitFor(() => !Footer(window).Loading, window);
            Assert.IsNotNull(ProductBox(window, "Arcade"));
            Assert.AreSame(roslyn, Focused());

            // The page's next load counts every save this app made: exactly one per saved press.
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            Assert.AreEqual(4, ShownInsertions(window)!.ChoiceVersion);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
            AllowSettingsWrites(opened.Settings);
        }

        string[] Saved() => [.. new InsertionProducts(opened.Settings).Load().Excluded];

        object? Focused() => opened.Window.FocusManager?.GetFocusedElement();

        async Task Press(ReviewWindow window, PhysicalKey key)
        {
            window.KeyPressQwerty(key, RawInputModifiers.None);
            window.KeyReleaseQwerty(key, RawInputModifiers.None);
            await IdleAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task LoadMoreReadsEachAccountsNextPageWithoutSkippingOne(bool laterAccountFails) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        // Raw pages include another account's pull request, rows of an excluded product, and rows the other account also lists.
        ado.Lists[s_inserter] = [.. Enumerable.Range(1, 237).Select(id => id % 50 == 7 ? Pr(id, Decoy, Roslyn(id), hoursAgo: id)
            : Pr(id, s_inserter, id % 10 == 3 ? "Razor 'main/1.3' Insertion into main" : Roslyn(id), hoursAgo: id))];
        ado.Lists[s_otherInserter] = [.. Enumerable.Range(1001, 250).Select(id => id % 25 == 0 ? Pr(id - 1000, s_inserter, Roslyn(id - 1000), hoursAgo: id - 1000)
            : Pr(id, s_otherInserter, Roslyn(id), hoursAgo: id))];
        var opened = await OpenInsertions(ado, settings => File.WriteAllText(settings, """{"version":1,"excluded":["Razor"]}"""));
        try
        {
            var failing = laterAccountFails ? s_otherInserter : s_inserter;
            var refused = 0;
            ado.Respond = key => key == ListKey(failing, 100) && refused++ == 0 ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null;
            await ClickLoadMore(opened.Window);
            await WaitFor(() => !Footer(opened.Window).Loading, opened.Window);
            var footer = Footer(opened.Window);
            Assert.AreEqual(AzureDevOpsText.For(AdoFailure.PermissionDenied), footer.Error);
            await LoadMoreButton(opened.Window);
            CollectionAssert.Contains(ContentTexts(opened.Window), $"Couldn't load more. {footer.Error}");
            var succeeded = laterAccountFails ? s_inserter : s_otherInserter;
            Assert.AreEqual(1, ado.Count(ListKey(succeeded, 100)));
            AssertShown(laterAccountFails ? 200 : 100, laterAccountFails ? 100 : 200);

            await ClickLoadMore(opened.Window);
            await WaitFor(() => !Footer(opened.Window).Loading, opened.Window);
            Assert.IsNull(Footer(opened.Window).Error);
            if (laterAccountFails)
                AssertShown(237, 200);
            else
                AssertShown(200, 250);
            await ClickLoadMore(opened.Window);
            await WaitFor(() => !Footer(opened.Window).Loading, opened.Window);
            AssertShown(237, 250);
            Assert.IsFalse(Footer(opened.Window).More);

            string[] Skips(string creator) => [.. ado.Requests.Where(key => key.StartsWith($"list:{creator}:", StringComparison.Ordinal))];
            CollectionAssert.AreEqual(laterAccountFails
                ? new[] { ListKey(s_inserter, 0), ListKey(s_inserter, 100), ListKey(s_inserter, 200) }
                : new[] { ListKey(s_inserter, 0), ListKey(s_inserter, 100), ListKey(s_inserter, 100), ListKey(s_inserter, 200) }, Skips(s_inserter));
            CollectionAssert.AreEqual(laterAccountFails
                ? new[] { ListKey(s_otherInserter, 0), ListKey(s_otherInserter, 100), ListKey(s_otherInserter, 100), ListKey(s_otherInserter, 200) }
                : new[] { ListKey(s_otherInserter, 0), ListKey(s_otherInserter, 100), ListKey(s_otherInserter, 200) }, Skips(s_otherInserter));
            return true;

            // Exactly the eligible rows of the pages each account has read: its own pull requests, of a shown product, once.
            void AssertShown(int first, int other)
            {
                var expected = Enumerable.Range(1, first).Where(id => id % 50 != 7 && id % 10 != 3)
                    .Concat(Enumerable.Range(1001, other).Where(id => id % 25 != 0))
                    .Concat(Enumerable.Range(1001, other).Where(id => id % 25 == 0).Select(id => id - 1000).Where(id => id % 10 != 3))
                    .Distinct().Order().ToArray();
                CollectionAssert.AreEqual(expected, ListRows(opened.Window).Select(row => row.Row.Id).Order().ToArray());
            }
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AnAzureCliAccountChangeDropsInsertionsIncludingStaleOnes() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = [.. Enumerable.Range(1, 12).Select(id => Pr(id, s_inserter, Roslyn(id), hoursAgo: id))];
        var opened = await OpenInsertions(ado, height: 2000);
        try
        {
            await WaitFor(() => ListRowOf(opened.Window, 10) is { Loading: false, Details: not null }, opened.Window);
            // The account's rows are shown as stale after its list fails.
            ado.Respond = key => key.StartsWith("list:", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            Assert.IsTrue(ShownInsertions(opened.Window)!.Stale);
            ado.Respond = null;
            opened.Tokens.Next("y");
            await RefreshInsertions(opened);
            Assert.IsNull(ShownInsertions(opened.Window));
            Assert.AreEqual(Couldnt(AzureDevOpsText.AccountChanged), DiscoveryFailure(opened.Window));

            // A list failing for the new account doesn't bring back the earlier account's rows or checks.
            ado.Respond = key => key == ListKey(s_otherInserter, 0) ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
            opened.Tokens.Next("y");
            await RefreshInsertions(opened);
            Assert.AreEqual(0, ListRows(opened.Window).Length);
            Assert.IsFalse(ShownInsertions(opened.Window)!.Stale);
            Assert.AreEqual(0, ShownInsertions(opened.Window)!.Checks.ById.Count);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("shown")]
    [DataRow("covered")]
    [DataRow("refreshing")]
    public Task AnAccountChangeARowFindsDropsInsertionsEvenIfNoTokenCanBeHadNext(string when) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = [.. Enumerable.Range(1, 12).Select(id => Pr(id, s_inserter, Roslyn(id), hoursAgo: id))];
        var opened = await OpenInsertions(ado, height: 2000, prepareTokens: tokens => tokens.Lifetime = TimeSpan.FromMinutes(10));
        try
        {
            await WaitFor(() => Settled(ListRowOf(opened.Window, 10)), opened.Window);
            var checks = ShownInsertions(opened.Window)!.Checks;
            var content = InsertionsContent(opened.Window)!;
            VsHold? held = null;
            VsHold? other = null;
            Task? earlierLoad = null;
            if (when == "covered")
            {
                // Two rows' checks started before Settings covered the page, and they finish with it covered.
                held = ado.Hold("threads:11");
                other = ado.Hold("threads:12");
                LoadChecks(opened.Window, 11);
                LoadChecks(opened.Window, 12);
                await held.Reached.Task;
                await other.Reached.Task;
                ToggleSettings(opened.Window, open: true);
            }
            else if (when == "refreshing")
            {
                // A refresh as the earlier account is still reading its list.
                held = ado.Hold(ListKey(s_inserter, 0));
                opened.Tokens.Next("x");
                ClickNamed(opened.Window, "DiscoveryRefresh");
                earlierLoad = opened.Page.CurrentLoad;
                await held.Reached.Task;
            }

            // The row's next request needs a new token, and it's for another account. The token after that can't be had.
            opened.Clock.Now += TimeSpan.FromMinutes(6);
            opened.Tokens.Next("y");
            opened.Tokens.Next("x", error: new AdoFailureException(AdoFailure.Expired));
            var acquired = opened.Tokens.Count;
            if (when == "covered")
            {
                held!.Answer.SetResult(null);
                await held.Answered.Task;
                await WaitFor(() => opened.Tokens.Count == acquired + 1, opened.Window);
                await DrainAsync();
                CollectionAssert.AreEqual(new[] { 1, 0, 0 }, CheckRequests(ado, 11));
                // The other row's request stopped with the account change, so it asks for nothing more as the earlier account.
                other!.Answer.SetResult(null);
                await other.Answered.Task;
                await DrainAsync();
                CollectionAssert.AreEqual(new[] { 1, 0, 0 }, CheckRequests(ado, 12));
                Assert.AreEqual(acquired + 1, opened.Tokens.Count);
                Assert.IsTrue(content.IsAttachedToVisualTree());
                var requested = ado.Requests.Count;
                ToggleSettings(opened.Window, open: false);
                Assert.AreEqual(requested, ado.Requests.Count, "Nothing more is asked for as the earlier account.");
            }
            else
            {
                LoadChecks(opened.Window, 11);
            }
            await WaitFor(() => ShownInsertions(opened.Window) is null, opened.Window);
            await opened.Page.CurrentLoad;
            await IdleAsync(opened.Window);
            CollectionAssert.AreEqual(when == "covered" ? new[] { 1, 0, 0 } : new[] { 0, 0, 0 }, CheckRequests(ado, 11));
            if (earlierLoad is not null)
            {
                // The refresh as the earlier account finishes after the page was dropped, and doesn't bring it back.
                held!.Answer.SetResult(null);
                await earlierLoad;
                await IdleAsync(opened.Window);
            }
            Assert.IsNull(ShownInsertions(opened.Window));
            Assert.IsNull(InsertionsContent(opened.Window));
            Assert.IsFalse(content.IsAttachedToVisualTree());
            Assert.AreEqual(Couldnt(AzureDevOpsText.AccountChanged), DiscoveryFailure(opened.Window));
            Assert.AreEqual(acquired + 1, opened.Tokens.Count, "Dropping the page asked for no token.");

            // The next load says why no token could be had, still without the earlier account's rows.
            await RefreshInsertions(opened);
            Assert.AreEqual(Couldnt(AzureDevOpsText.For(AdoFailure.Expired)), DiscoveryFailure(opened.Window));
            Assert.IsNull(ShownInsertions(opened.Window));

            // A load as the new account carries none of the earlier account's checks.
            opened.Tokens.Next("y");
            await RefreshInsertions(opened);
            Assert.AreNotSame(checks, ShownInsertions(opened.Window)!.Checks);
            await WaitFor(() => Settled(ListRowOf(opened.Window, 1)), opened.Window);
            CollectionAssert.AreEqual(new[] { 2, 2, 2 }, CheckRequests(ado, 1));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AnAccountChangeFoundByReplacedContentLeavesTheNewPageAlone() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = [.. Enumerable.Range(1, 12).Select(id => Pr(id, s_inserter, Roslyn(id), hoursAgo: id))];
        var opened = await OpenInsertions(ado, height: 2000, prepareTokens: tokens => tokens.Lifetime = TimeSpan.FromMinutes(10));
        try
        {
            await WaitFor(() => Settled(ListRowOf(opened.Window, 10)), opened.Window);
            var earlier = InsertionsContent(opened.Window)!;
            opened.Clock.Now += TimeSpan.FromMinutes(6);
            var renewal = opened.Tokens.Next("y", gated: true, inline: true)!;
            var asked = opened.Tokens.Count;
            LoadChecks(opened.Window, 11);
            await WaitFor(() => opened.Tokens.Count == asked + 1, opened.Window);
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            Assert.AreNotSame(earlier, InsertionsContent(opened.Window));
            var shown = ShownInsertions(opened.Window)!;
            var load = opened.Page.CurrentLoad;
            var acquired = opened.Tokens.Count;

            // The replaced content's renewal finds another account only after it was replaced. Released off the UI thread, its
            // callers run until they queue their UI-thread continuation, before this one.
            await Task.Run(renewal.SetResult);
            await DrainAsync();
            await IdleAsync(opened.Window);
            Assert.AreSame(shown, ShownInsertions(opened.Window));
            Assert.IsFalse(shown.AccountChangeSeen);
            Assert.IsFalse(((InsertionsSnapshot)earlier.Tag!).AccountChangeSeen);
            Assert.AreSame(load, opened.Page.CurrentLoad, "Nothing refreshed the page.");
            Assert.AreEqual(acquired, opened.Tokens.Count);
            Assert.IsNull(DiscoveryFailure(opened.Window));
            CollectionAssert.AreEqual(new[] { 0, 0, 0 }, CheckRequests(ado, 11));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("expired")]
    [DataRow("left")]
    public Task ARefreshThatFailsKeepsTheEarlierPageAndItsChecksUsable(string scenario) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = [.. Enumerable.Range(1, 12).Select(id => Pr(id, s_inserter, Roslyn(id), hoursAgo: id))];
        var opened = await OpenInsertions(ado, height: 2000);
        try
        {
            await WaitFor(() => ListRowOf(opened.Window, 10) is { Loading: false, Details: not null }, opened.Window);
            var earlier = ShownInsertions(opened.Window);
            var content = InsertionsContent(opened.Window);
            if (scenario == "expired")
            {
                opened.Tokens.Next("x", error: new AdoFailureException(AdoFailure.Expired));
                await RefreshInsertions(opened);
                Assert.AreEqual(Stale(AzureDevOpsText.For(AdoFailure.Expired)), DiscoveryFailure(opened.Window));
            }
            else
            {
                opened.Tokens.Next("x");
                var list = ado.Hold(ListKey(s_inserter, 0));
                ClickNamed(opened.Window, "DiscoveryRefresh");
                var load = opened.Page.CurrentLoad;
                await list.Reached.Task;
                opened.Page.Leave();
                list.Answer.SetResult(null);
                await load;
                await IdleAsync(opened.Window);
                Assert.IsNull(DiscoveryFailure(opened.Window));
            }
            Assert.AreSame(earlier, ShownInsertions(opened.Window));
            Assert.AreSame(content, InsertionsContent(opened.Window));

            // The page it kept still loads a row's checks through the content on screen.
            LoadChecks(opened.Window, 11);
            await WaitFor(() => Settled(ListRowOf(opened.Window, 11)), opened.Window);
            CollectionAssert.AreEqual(new[] { 1, 1, 1 }, CheckRequests(ado, 11));
            Assert.IsNull(ListRowOf(opened.Window, 12).Details);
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
    public Task ALateResultFromReplacedContentNeverChangesTheNewOne(bool oldAnswersFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = Roslyns(1);
        var old = ado.Hold("threads:1");
        var opened = await OpenInsertions(ado);
        try
        {
            await old.Reached.Task;
            var fresh = ado.Hold("threads:1");
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            await fresh.Reached.Task;
            var checks = ShownInsertions(opened.Window)!.Checks;
            if (oldAnswersFirst)
            {
                old.Answer.SetResult(Regressions(1));
                await old.Answered.Task;
                await DrainAsync();
                Assert.IsTrue(ListRowOf(opened.Window, 1).Loading);
                Assert.IsFalse(checks.ById.ContainsKey(1));
            }
            fresh.Answer.SetResult(Regressions(2));
            await WaitFor(() => Settled(ListRowOf(opened.Window, 1)), opened.Window);
            if (!oldAnswersFirst)
            {
                old.Answer.SetResult(Regressions(1));
                await old.Answered.Task;
                await DrainAsync();
            }
            Assert.AreEqual("DDRIT: 2 regressions", ListRowOf(opened.Window, 1).Details!.Checks!.Validation);
            Assert.AreEqual("DDRIT: 2 regressions", checks.ById[1].Checks!.Validation);
            CollectionAssert.AreEqual(new[] { 2, 1, 1 }, CheckRequests(ado, 1));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("left")]
    [DataRow("account")]
    public Task AResultAlreadyReadWhenItsContentIsDetachedNeverReachesItsChecks(string scenario) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = Roslyns(1);
        var old = ado.Hold("builds:1", onPool: true);
        var opened = await OpenInsertions(ado, otherPage: true);
        try
        {
            await old.Reached.Task;
            var checks = ShownInsertions(opened.Window)!.Checks;
            var content = InsertionsContent(opened.Window)!;
            var fresh = ado.Hold("threads:1");
            using var read = new ManualResetEventSlim();
            old.Answer.SetResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ReadSignal("""{"value":[{"id":11843210,"buildNumber":"20261229.12","result":"failed","definition":{"id":8,"name":"CloudBuild - PR"}}]}""", read),
            });
            // Holding the UI thread until the old request has read its whole response leaves nothing that can cancel it, so its
            // result reaches the UI thread only after the content is detached here.
            Assert.IsTrue(read.Wait(TimeSpan.FromSeconds(30)));
            if (scenario == "left")
                SelectDestination(opened.Window, OtherPage);
            else
                opened.Page.ResetForAccount();
            Assert.IsFalse(content.IsAttachedToVisualTree());
            await DrainAsync();
            Assert.IsFalse(checks.ById.ContainsKey(1));
            Assert.IsNull(ListRows(content).Single().Details);

            opened.Tokens.Next("x");
            if (scenario == "left")
                SelectDestination(opened.Window, "Insertions and flows");
            else
                opened.Page.Refresh();
            await opened.Page.CurrentLoad;
            await IdleAsync(opened.Window);
            Assert.AreNotSame(content, InsertionsContent(opened.Window));
            // The new content found no checks for the pull request, so it asks for them itself.
            await WaitFor(() => fresh.Reached.Task.IsCompleted, opened.Window);
            Assert.IsTrue(ListRowOf(opened.Window, 1).Loading);
            fresh.Answer.SetResult(Regressions(2));
            await WaitFor(() => Settled(ListRowOf(opened.Window, 1)), opened.Window);
            var shown = ListRowOf(opened.Window, 1).Details!.Checks!;
            Assert.AreEqual("DDRIT: 2 regressions", shown.Validation);
            Assert.IsTrue(shown.FailingBuilds.IsEmpty);
            Assert.AreSame(shown, ShownInsertions(opened.Window)!.Checks.ById[1].Checks);
            CollectionAssert.AreEqual(new[] { 2, 2, 2 }, CheckRequests(ado, 1));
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
    public Task ChecksThatFinishBeforeTheNextListAreCarriedAndLaterOnesAreNot(bool checksFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = Roslyns(1);
        var old = ado.Hold("threads:1");
        var opened = await OpenInsertions(ado);
        try
        {
            await old.Reached.Task;
            var earlier = InsertionsContent(opened.Window);
            var list = ado.Hold(ListKey(s_inserter, 0));
            opened.Tokens.Next("x");
            ClickNamed(opened.Window, "DiscoveryRefresh");
            var load = opened.Page.CurrentLoad;
            await list.Reached.Task;
            if (checksFirst)
            {
                old.Answer.SetResult(Regressions(1));
                await WaitFor(() => Settled(ListRowOf(opened.Window, 1)), opened.Window);
            }
            else
            {
                ado.Hold("threads:1").Answer.SetResult(Regressions(2));
            }

            // The page attaches new content as it publishes it, before anything else runs on the UI thread.
            bool? attached = null;
            opened.Page.Changed += _ => attached ??= InsertionsContent(opened.Window) is { } shown && !ReferenceEquals(shown, earlier)
                && ReferenceEquals(shown.Tag, opened.Page.Snapshot) && shown.IsAttachedToVisualTree();
            list.Answer.SetResult(null);
            await load;
            Assert.IsTrue(attached);
            await IdleAsync(opened.Window);
            if (checksFirst)
            {
                Assert.AreEqual("DDRIT: 1 regression", ListRowOf(opened.Window, 1).Details!.Checks!.Validation);
                CollectionAssert.AreEqual(new[] { 1, 1, 1 }, CheckRequests(ado, 1));
                return true;
            }

            await WaitFor(() => Settled(ListRowOf(opened.Window, 1)), opened.Window);
            old.Answer.SetResult(Regressions(1));
            await old.Answered.Task;
            await DrainAsync();
            Assert.AreEqual("DDRIT: 2 regressions", ListRowOf(opened.Window, 1).Details!.Checks!.Validation);
            var shown = ListRowOf(opened.Window, 1).Details!.Checks;
            ado.Respond = key => key == "threads:1" ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null;
            LoadChecks(opened.Window, 1);
            await WaitFor(() => ListRowOf(opened.Window, 1) is { Loading: false, Details.IsStale: true }, opened.Window);
            Assert.AreSame(shown, ListRowOf(opened.Window, 1).Details!.Checks);
            CollectionAssert.AreEqual(new[] { 3, 1, 1 }, CheckRequests(ado, 1));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("answered while away")]
    [DataRow("old answers first")]
    [DataRow("new answers first")]
    [DataRow("refresh fails")]
    public Task ChecksLoadingWhenThePageIsLeftCanBeLoadedOnceItsBack(string order) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = Roslyns(1, 2);
        var old = ado.Hold("threads:1");
        var opened = await OpenInsertions(ado, otherPage: true);
        try
        {
            await old.Reached.Task;
            await WaitFor(() => Settled(ListRowOf(opened.Window, 2)), opened.Window);
            var earlier = InsertionsContent(opened.Window)!;
            SelectDestination(opened.Window, OtherPage);
            await IdleAsync(opened.Window);
            Assert.IsFalse(earlier.IsAttachedToVisualTree());
            if (order == "answered while away")
            {
                old.Answer.SetResult(Regressions(1));
                await old.Answered.Task;
                await DrainAsync();
            }

            if (order == "refresh fails")
                opened.Tokens.Next("x", error: new AdoFailureException(AdoFailure.Expired));
            else
                opened.Tokens.Next("x");
            var list = ado.Hold(ListKey(s_inserter, 0));
            SelectDestination(opened.Window, "Insertions and flows");
            var load = opened.Page.CurrentLoad;
            if (order != "refresh fails")
                await list.Reached.Task;
            await DrainAsync();
            // What was loading when the page was left isn't stuck: it's offered again, and no late result shows up.
            Assert.AreSame(earlier, InsertionsContent(opened.Window));
            Assert.IsTrue(earlier.IsAttachedToVisualTree());
            Assert.AreEqual(new ListRow(ListRowOf(opened.Window, 1).Row, null, false), ListRowOf(opened.Window, 1));
            Assert.IsTrue(Settled(ListRowOf(opened.Window, 2)));
            var fresh = order is "old answers first" or "new answers first" ? ado.Hold("threads:1") : null;
            list.Answer.SetResult(null);
            await load;
            await IdleAsync(opened.Window);

            if (order == "refresh fails")
            {
                Assert.AreSame(earlier, InsertionsContent(opened.Window));
                LoadChecks(opened.Window, 1);
            }
            else
            {
                Assert.AreNotSame(earlier, InsertionsContent(opened.Window));
            }
            if (fresh is not null)
            {
                await fresh.Reached.Task;
                Assert.IsTrue(ListRowOf(opened.Window, 1).Loading);
            }
            if (order == "old answers first")
            {
                old.Answer.SetResult(Regressions(1));
                await old.Answered.Task;
                await DrainAsync();
                Assert.IsTrue(ListRowOf(opened.Window, 1).Loading);
            }
            fresh?.Answer.SetResult(Regressions(2));
            if (order == "refresh fails")
                old.Answer.SetResult(Regressions(1));
            await WaitFor(() => Settled(ListRowOf(opened.Window, 1)), opened.Window);
            if (order == "new answers first")
            {
                old.Answer.SetResult(Regressions(1));
                await old.Answered.Task;
                await DrainAsync();
            }
            Assert.AreEqual(order is "old answers first" or "new answers first" ? "DDRIT: 2 regressions" : "No DDRIT or Speedometer runs found.",
                ListRowOf(opened.Window, 1).Details!.Checks!.Validation);
            // The request that was left never asked for the rest of its checks; the content on screen asked for them once.
            CollectionAssert.AreEqual(new[] { 2, 1, 1 }, CheckRequests(ado, 1));
            CollectionAssert.AreEqual(new[] { 1, 1, 1 }, CheckRequests(ado, 2));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task SettingsCoveringInsertionsLetsRunningChecksFinishButStartsNothing() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        // A full page, so more can be loaded, though most of it is another account's and only twelve rows are shown.
        ado.Lists[s_inserter] = [.. Enumerable.Range(1, 100).Select(id => Pr(id, id <= 12 ? s_inserter : Decoy, Roslyn(id), hoursAgo: id))];
        var held = ado.Hold("threads:1");
        var opened = await OpenInsertions(ado, height: 2000);
        try
        {
            await held.Reached.Task;
            await WaitFor(() => Enumerable.Range(2, 9).All(id => Settled(ListRowOf(opened.Window, id))), opened.Window);
            var content = InsertionsContent(opened.Window)!;
            ToggleSettings(opened.Window, open: true);
            await IdleAsync(opened.Window);
            Assert.AreSame(content, InsertionsContent(opened.Window));
            Assert.IsTrue(content.IsAttachedToVisualTree());

            var requested = ado.Requests.Count;
            LoadChecks(opened.Window, 11);
            ClickRow(opened.Window, "Load more insertions");
            await DrainAsync();
            Assert.AreEqual(requested, ado.Requests.Count, "Nothing new is asked for while Settings covers the page.");
            held.Answer.SetResult(Regressions(1));
            await WaitFor(() => Settled(RowIn(content, 1)), opened.Window);
            Assert.AreEqual("DDRIT: 1 regression", RowIn(content, 1).Details!.Checks!.Validation);

            opened.Tokens.Next("x");
            ToggleSettings(opened.Window, open: false);
            await opened.Page.CurrentLoad;
            await IdleAsync(opened.Window);
            Assert.AreNotSame(content, InsertionsContent(opened.Window));
            await DrainAsync();
            Assert.IsFalse(ListRows(opened.Window).Any(row => row.Loading));
            Assert.AreEqual("DDRIT: 1 regression", ListRowOf(opened.Window, 1).Details!.Checks!.Validation);
            // Beyond the held row finishing its checks, only each account's list is read again; every recent row's checks are kept.
            Assert.AreEqual(requested + 4, ado.Requests.Count);
            CollectionAssert.AreEqual(new[] { 1, 1, 1 }, CheckRequests(ado, 1));

            LoadChecks(opened.Window, 11);
            await WaitFor(() => Settled(ListRowOf(opened.Window, 11)), opened.Window);
            CollectionAssert.AreEqual(new[] { 1, 1, 1 }, CheckRequests(ado, 11));
            Assert.IsNull(ListRowOf(opened.Window, 12).Details);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }

        static ListRow RowIn(Control content, int id) => ListRows(content).Single(row => row.Row.Id == id);
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("account")]
    [DataRow("close")]
    public Task ChecksAnsweredAfterTheirPageIsResetOrClosedAreDropped(string scenario) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = Roslyns(1);
        var held = ado.Hold("threads:1");
        var opened = await OpenInsertions(ado);
        try
        {
            await held.Reached.Task;
            var checks = ShownInsertions(opened.Window)!.Checks;
            var content = InsertionsContent(opened.Window)!;
            ToggleSettings(opened.Window, open: true);
            if (scenario == "account")
            {
                // As when the window sees another GitHub account.
                opened.Page.ResetForAccount();
                await IdleAsync(opened.Window);
            }
            else
            {
                await CloseAsync(opened.Window);
            }
            Assert.IsFalse(content.IsAttachedToVisualTree());

            held.Answer.SetResult(Regressions(1));
            await held.Answered.Task;
            await DrainAsync();
            Assert.IsFalse(checks.ById.ContainsKey(1));
            Assert.AreEqual(0, ado.Count("policies:1"));
            Assert.IsNull(ListRows(content).Single().Details);
            if (scenario == "account")
            {
                opened.Tokens.Next("x");
                ToggleSettings(opened.Window, open: false);
                await opened.Page.CurrentLoad;
                await IdleAsync(opened.Window);
                Assert.AreNotSame(checks, ShownInsertions(opened.Window)!.Checks);
                await WaitFor(() => Settled(ListRowOf(opened.Window, 1)), opened.Window);
                CollectionAssert.AreEqual(new[] { 2, 1, 1 }, CheckRequests(ado, 1));
            }
            return true;
        }
        finally
        {
            if (opened.Window.IsVisible)
                await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);
}
