using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentReview.Core;
using AgentReview.Core.AzureDevOps;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private static readonly string s_inserter = InsertionsProvider.CreatorIds[0];
    private static readonly string s_otherInserter = InsertionsProvider.CreatorIds[1];
    private const string Decoy = "00000000-0000-0000-0000-00000000dec0";

    /// <summary>
    /// Azure DevOps as the insertions page reads it. Pull request lists page only by <c>$top</c> and <c>$skip</c>, with no
    /// continuation header; each pull request's threads, policy evaluations and builds are empty unless a test answers them.
    /// </summary>
    private sealed class FakeVs : HttpMessageHandler
    {
        public ConcurrentQueue<string> Requests { get; } = new();
        public ConcurrentDictionary<(string Creator, string Status), string[]> Lists { get; } = new();

        /// <summary>Answers a request by key, such as <c>builds:5</c> or <c>list:{creator}:active:100</c>, before the defaults.</summary>
        public Func<string, HttpResponseMessage?>? Respond { get; set; }

        public Func<string, Task>? Before { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Split('=', 2)).ToDictionary(part => part[0], part => Uri.UnescapeDataString(part[1]));
            var path = uri.AbsolutePath;
            string key;
            if (path.EndsWith("/pullrequests", StringComparison.Ordinal))
                key = $"list:{query["searchCriteria.creatorId"]}:{query["searchCriteria.status"]}:{query["$skip"]}";
            else if (path.EndsWith("/threads", StringComparison.Ordinal))
                key = $"threads:{path.Split('/')[^2]}";
            else if (path.EndsWith("/policy/evaluations", StringComparison.Ordinal))
                key = $"policies:{query["artifactId"].Split('/')[^1]}";
            else
                key = $"builds:{query["branchName"].Split('/')[2]}";
            Requests.Enqueue(key);
            if (Before is { } before)
                await before(key);
            if (Respond?.Invoke(key) is { } answer)
                return answer;
            if (!key.StartsWith("list:", StringComparison.Ordinal))
                return Json("""{"value":[]}""");
            var items = Lists.GetValueOrDefault((query["searchCriteria.creatorId"], query["searchCriteria.status"])) ?? [];
            var page = items.Skip(int.Parse(query["$skip"])).Take(int.Parse(query["$top"]));
            return Json($$"""{"value":[{{string.Join(",", page)}}],"count":{{page.Count()}}}""");
        }
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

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

    private sealed record InsertionsWindow(ReviewWindow Window, AdoTokens Tokens, FakeVs Ado, AdoClock Clock, DiscoveryDestination Page,
        string Settings, ConcurrentQueue<Uri> Launched);

    private async Task<InsertionsWindow> OpenInsertions(FakeVs ado, Action<string>? prepareSettings = null, double height = 900)
    {
        var clock = new AdoClock();
        var tokens = new AdoTokens(clock);
        tokens.Next("x");
        var database = SeedCatalog(WorkspaceCatalog.Empty);
        // A directory of its own, so a test can deny writes to it.
        var settings = Path.Combine(Directory.CreateDirectory(Path.ChangeExtension(database, ".insertions")).FullName, "insertion-products.json");
        prepareSettings?.Invoke(settings);
        var provider = new InsertionsProvider(new InsertionProducts(settings), tokens, new HttpClient(ado), clock);
        var launched = new ConcurrentQueue<Uri>();
        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            reviewState: new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db")),
            sessions: Sessions, watchers: Watches.Service, time: Time, discovery: [provider])
        {
            Width = 1000,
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
        return new(window, tokens, ado, clock, page, settings, launched);
    }

    private static async Task RefreshInsertions(InsertionsWindow opened)
    {
        ClickNamed(opened.Window, "DiscoveryRefresh");
        await opened.Page.CurrentLoad;
        await IdleAsync(opened.Window);
    }

    private static InsertionsSnapshot? ShownInsertions(ReviewWindow window) => ShownSnapshot(window) as InsertionsSnapshot;

    private static InsertionSection Section(ReviewWindow window, string name) => ShownInsertions(window)!.Sections.Single(section => section.Name == name);

    private static CheckBox ProductBox(ReviewWindow window, string name) =>
        window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<CheckBox>()
            .Single(box => AutomationProperties.GetName(box) == name);

    [TestMethod]
    public Task InsertionsListEveryPageOfTheKnownCreatorsPullRequests() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        // Two full pages and a short one, with a pull request another account created mixed in.
        ado.Lists[(s_inserter, "active")] = [.. Enumerable.Range(1, 230).Select(id => id == 7
            ? Pr(id, Decoy, Roslyn(id)) : Pr(id, s_inserter, id == 3 ? "Razor 'main/1.3' Insertion into main" : Roslyn(id), draft: id == 2, hoursAgo: id))];
        // The same pull request listed for both accounts is shown once, and a title in no known form is still listed. One that
        // closed while the lists were read is shown only as closed, and its checks are read once.
        ado.Lists[(s_otherInserter, "active")] = [Pr(5, s_otherInserter, Roslyn(5)), Pr(900, s_otherInserter, "Update dependencies", hoursAgo: 300),
            Pr(1000, s_inserter, Roslyn(1000), hoursAgo: 50)];
        ado.Lists[(s_inserter, "completed")] = [Pr(1000, s_inserter, Roslyn(1000), "completed", hoursAgo: 50)];
        ado.Lists[(s_otherInserter, "abandoned")] = [Pr(1001, s_otherInserter, Roslyn(1001), "abandoned", hoursAgo: 60)];
        var opened = await OpenInsertions(ado);
        try
        {
            Assert.IsNull(DiscoveryFailure(opened.Window));
            var active = Section(opened.Window, "Active");
            Assert.IsNull(active.Error);
            CollectionAssert.AreEquivalent(Enumerable.Range(1, 230).Where(id => id != 7).Append(900).ToArray(),
                active.Rows.Select(row => row.Id).ToArray());
            CollectionAssert.AreEqual(new[] { "list:" + s_inserter + ":active:0", "list:" + s_inserter + ":active:100", "list:" + s_inserter + ":active:200" },
                ado.Requests.Where(key => key.StartsWith("list:" + s_inserter + ":active:", StringComparison.Ordinal)).ToArray());
            // Every listed row's checks settle, far beyond how many load at once.
            Assert.IsTrue(active.Rows.All(row => row.Details is { Checks: not null, Error: null }));
            Assert.AreEqual(InsertionStatus.Draft, active.Rows.Single(row => row.Id == 2).Status);
            Assert.AreEqual("Razor", active.Rows.Single(row => row.Id == 3).Product);
            Assert.IsNull(active.Rows.Single(row => row.Id == 900).Product);
            CollectionAssert.AreEqual(new[] { (1000, InsertionStatus.Completed), (1001, InsertionStatus.Abandoned) },
                Section(opened.Window, "Closed").Rows.Select(row => (row.Id, row.Status)).ToArray());
            Assert.AreEqual(1, ado.Requests.Count(key => key == "threads:1000"));
            CollectionAssert.Contains(ContentTexts(opened.Window), "Roslyn · active · 1 hour ago");
            CollectionAssert.Contains(ContentTexts(opened.Window), "Roslyn · draft · 2 hours ago");

            // Choosing products filters before any checks are asked for, and the choice is kept in its own file. Turning one
            // off leaves shown a product this load didn't list.
            ado.Lists[(s_inserter, "completed")] = [Pr(1000, s_inserter, Roslyn(1000), "completed", hoursAgo: 50),
                Pr(1002, s_inserter, "Vsix 'main/1.2' Insertion into main", "completed", hoursAgo: 51)];
            var requested = ado.Requests.Count;
            opened.Tokens.Next("x");
            ProductBox(opened.Window, "Razor").IsChecked = false;
            await opened.Page.CurrentLoad;
            await IdleAsync(opened.Window);
            StringAssert.Contains(File.ReadAllText(opened.Settings), "\"Razor\"");
            var shown = Section(opened.Window, "Active").Rows;
            Assert.IsFalse(shown.Any(row => row.Product is not ("Roslyn" or null)));
            Assert.IsTrue(shown.Any(row => row.Id == 900), "Turning off one product leaves titles with no known product shown.");
            CollectionAssert.AreEqual(new[] { 1000, 1002, 1001 }, Section(opened.Window, "Closed").Rows.Select(row => row.Id).ToArray());
            Assert.IsFalse(ado.Requests.Skip(requested).Any(key => key is "threads:3"));

            // Showing every product clears every choice.
            opened.Tokens.Next("x");
            ClickRow(opened.Window, "Show all products");
            await opened.Page.CurrentLoad;
            await IdleAsync(opened.Window);
            CollectionAssert.AreEquivalent(Enumerable.Range(1, 230).Where(id => id != 7).Append(900).ToArray(),
                Section(opened.Window, "Active").Rows.Select(row => row.Id).ToArray());
            Assert.AreEqual(0, new InsertionProducts(opened.Settings).Load().Excluded.Length);
            Assert.IsFalse(RowButton(opened.Window, "Show all products")!.IsEnabled);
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
        ado.Lists[(s_inserter, "active")] = [.. Enumerable.Range(1, 6).Select(id => Pr(id, s_inserter, Roslyn(id), hoursAgo: id))];
        const string rejected = """{"value":[{"status":"rejected","configuration":{"settings":{"displayName":"CloudBuild"}}},{"status":"approved"}]}""";
        ado.Respond = key => key switch
        {
            "threads:1" => new HttpResponseMessage(HttpStatusCode.InternalServerError),
            "builds:2" => Json("""{"value":[{"id":"9","buildNumber":"1","definition":{"id":1,"name":"PR"}}]}"""),
            "policies:3" or "policies:4" => Json(rejected),
            "builds:3" => Json("""{"value":[{"id":4242,"buildNumber":"20261227.4","result":"failed","definition":{"id":8,"name":"CloudBuild - PR"},"url":"https://evil.example/build","_links":{"web":{"href":"https://evil.example/web"}}},{"id":4000,"buildNumber":"20261226.1","result":"succeeded","definition":{"id":8,"name":"CloudBuild - PR"}}]}"""),
            "threads:5" => Json("""{"value":[{"comments":[{"content":"We've started **VS64** Perf DDRITs","author":{"displayName":"Bot"}},{"content":"2 regressions found","author":{"displayName":"VSEng Perf"}}]}]}"""),
            _ => null,
        };
        var opened = await OpenInsertions(ado, height: 2000);
        try
        {
            var rows = Section(opened.Window, "Active").Rows.ToDictionary(row => row.Id);
            Assert.AreEqual(new InsertionDetails(null, AzureDevOpsText.For(AdoFailure.NetworkFailure)), rows[1].Details);
            Assert.AreEqual(new InsertionDetails(null, AzureDevOpsText.For(AdoFailure.InvalidResponse)), rows[2].Details);
            Assert.IsTrue(rows.Values.Where(row => row.Id > 2).All(row => row.Details.Error is null));
            Assert.AreEqual("DDRIT: 2 regressions", rows[5].Details.Checks!.Validation);
            var texts = ContentTexts(opened.Window);
            CollectionAssert.Contains(texts, $"Couldn't load checks. {AzureDevOpsText.For(AdoFailure.NetworkFailure)}");
            CollectionAssert.Contains(texts, "Failing build: CloudBuild - PR 20261227.4");
            Assert.AreEqual(2, texts.Count(text => text == "Failing policies: CloudBuild"));
            // An empty build list neither links a build nor claims the checks passed.
            Assert.IsFalse(texts.Any(text => text.StartsWith("No failing policies or builds", StringComparison.Ordinal)));
            Assert.AreEqual(1, opened.Window.FindControl<ContentControl>("DiscoveryContent")!.GetVisualDescendants().OfType<Button>()
                .Count(button => AutomationProperties.GetName(button)!.StartsWith("Open build", StringComparison.Ordinal)));

            ClickRow(opened.Window, "Open build CloudBuild - PR 20261227.4");
            ClickRow(opened.Window, "Open insertion PR 3");
            await IdleAsync(opened.Window);
            CollectionAssert.AreEqual(new[]
            {
                new Uri("https://dev.azure.com/devdiv/DevDiv/_build/results?buildId=4242"),
                new Uri("https://dev.azure.com/devdiv/DevDiv/_git/VS/pullrequest/3"),
            }, opened.Launched.ToArray());

            // A refresh that can't read a pull request's checks keeps its earlier ones, matched by pull request even after a
            // newer one moves every row down.
            ado.Lists[(s_inserter, "active")] = [.. ado.Lists[(s_inserter, "active")], Pr(7, s_inserter, Roslyn(7), hoursAgo: 0)];
            var respond = ado.Respond;
            ado.Respond = key => key == "threads:3" ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : respond!(key);
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            var refreshed = Section(opened.Window, "Active").Rows.ToDictionary(row => row.Id);
            Assert.AreSame(rows[3].Details.Checks, refreshed[3].Details.Checks);
            Assert.IsTrue(refreshed[3].Details.IsStale);
            Assert.AreEqual(new InsertionDetails(null, AzureDevOpsText.For(AdoFailure.NetworkFailure)), refreshed[1].Details);
            texts = ContentTexts(opened.Window);
            CollectionAssert.Contains(texts, $"Couldn't refresh checks; showing earlier ones. {AzureDevOpsText.For(AdoFailure.NetworkFailure)}");
            CollectionAssert.Contains(texts, "Failing build: CloudBuild - PR 20261227.4");

            // A pull request that completed keeps its earlier checks under Closed when they can't be read there.
            ado.Lists[(s_inserter, "active")] = [.. ado.Lists[(s_inserter, "active")].Where(pr => !pr.Contains("\"pullRequestId\":4,", StringComparison.Ordinal))];
            ado.Lists[(s_inserter, "completed")] = [Pr(4, s_inserter, Roslyn(4), "completed", hoursAgo: 4)];
            var before = ado.Respond;
            ado.Respond = key => key == "threads:4" ? new HttpResponseMessage(HttpStatusCode.Forbidden) : before!(key);
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            Assert.IsFalse(Section(opened.Window, "Active").Rows.Any(row => row.Id == 4));
            var completed = Section(opened.Window, "Closed").Rows.Single(row => row.Id == 4);
            Assert.AreEqual(InsertionStatus.Completed, completed.Status);
            Assert.AreSame(refreshed[4].Details.Checks, completed.Details.Checks);
            Assert.AreEqual(AzureDevOpsText.For(AdoFailure.PermissionDenied), completed.Details.Error);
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
            var unreadable = $"The product choices in {opened.Settings} couldn't be read, so every product is shown. The file was left unchanged.";
            Assert.AreEqual(scenario == "unreadable", texts.Contains(unreadable));
            Assert.AreEqual(2, texts.Count(text => text == "No insertion PRs for the selected products."));

            ado.Lists[(s_inserter, "active")] = [Pr(1, s_inserter, Roslyn(1)), Pr(2, s_inserter, "Razor 'main/1.3' Insertion into main")];
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            if (scenario == "read-only")
                DenySettingsWrites(opened.Settings);
            var requested = ado.Requests.Count;
            var roslyn = ProductBox(opened.Window, "Roslyn");
            roslyn.IsChecked = false;
            await IdleAsync(opened.Window);
            CollectionAssert.Contains(ContentTexts(opened.Window), $"Couldn't save the product choices to {opened.Settings}.");
            Assert.AreEqual(false, roslyn.IsChecked);
            Assert.AreSame(roslyn, ProductBox(opened.Window, "Roslyn"), "Nothing reloaded as though the choice was saved.");
            Assert.AreEqual(requested, ado.Requests.Count);
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(opened.Settings));

            if (scenario == "read-only")
            {
                // Once saving works again, the choice that couldn't be saved is saved along with the next one.
                AllowSettingsWrites(opened.Settings);
                opened.Tokens.Next("x");
                ProductBox(opened.Window, "Razor").IsChecked = false;
                await opened.Page.CurrentLoad;
                await IdleAsync(opened.Window);
                CollectionAssert.AreEquivalent(new[] { "Roslyn", "Razor" }, new InsertionProducts(opened.Settings).Load().Excluded.ToArray());
                Assert.AreEqual(0, Section(opened.Window, "Active").Rows.Length);
                Assert.IsFalse(ProductBox(opened.Window, "Roslyn").IsChecked);

                // Showing every product when that can't be saved leaves the boxes, and the next save, as they were.
                DenySettingsWrites(opened.Settings);
                ClickRow(opened.Window, "Show all products");
                await IdleAsync(opened.Window);
                CollectionAssert.Contains(ContentTexts(opened.Window), $"Couldn't save the product choices to {opened.Settings}.");
                AllowSettingsWrites(opened.Settings);
                opened.Tokens.Next("x");
                ProductBox(opened.Window, "Roslyn").IsChecked = true;
                await opened.Page.CurrentLoad;
                await IdleAsync(opened.Window);
                CollectionAssert.AreEqual(new[] { "Razor" }, new InsertionProducts(opened.Settings).Load().Excluded.ToArray());
                Assert.IsFalse(ProductBox(opened.Window, "Razor").IsChecked);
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
    [DataRow(true)]
    [DataRow(false)]
    public Task AnInsertionsSectionFailsBesideOneThatLoaded(bool activeHasRows) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        if (activeHasRows)
            ado.Lists[(s_inserter, "active")] = [Pr(1, s_inserter, Roslyn(1)), Pr(2, s_inserter, Roslyn(2))];
        // A malformed pull request fails its section rather than going missing from it.
        ado.Lists[(s_otherInserter, "completed")] = [Pr(3, s_otherInserter, Roslyn(3), "completed"), """{"pullRequestId":"4","createdBy":{"id":"%"}}""".Replace("%", s_otherInserter, StringComparison.Ordinal)];
        var opened = await OpenInsertions(ado);
        try
        {
            Assert.IsNull(DiscoveryFailure(opened.Window));
            var closed = Section(opened.Window, "Closed");
            Assert.AreEqual(AzureDevOpsText.For(AdoFailure.InvalidResponse), closed.Error);
            Assert.AreEqual(0, closed.Rows.Length);
            var texts = ContentTexts(opened.Window);
            CollectionAssert.Contains(texts, $"Couldn't load Closed. {AzureDevOpsText.For(AdoFailure.InvalidResponse)}");
            CollectionAssert.AreEqual(activeHasRows ? new[] { 1, 2 } : [], Section(opened.Window, "Active").Rows.Select(row => row.Id).Order().ToArray());
            Assert.AreEqual(!activeHasRows, texts.Contains("No insertion PRs for the selected products."));

            // Within the same account, a section that fails keeps its earlier rows as stale while the other reloads, except one
            // the other section now lists.
            ado.Lists[(s_otherInserter, "completed")] = [Pr(3, s_otherInserter, Roslyn(3), "completed")];
            ado.Lists[(s_inserter, "completed")] = [Pr(2, s_inserter, Roslyn(2), "completed")];
            ado.Respond = key => key.StartsWith("list:" + s_inserter + ":active:", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            Assert.IsNull(DiscoveryFailure(opened.Window));
            var active = Section(opened.Window, "Active");
            Assert.AreEqual(activeHasRows, active.Stale);
            CollectionAssert.AreEqual(activeHasRows ? new[] { 1 } : [], active.Rows.Select(row => row.Id).Order().ToArray());
            CollectionAssert.Contains(ContentTexts(opened.Window), activeHasRows
                ? $"Couldn't refresh Active; showing earlier results. {AzureDevOpsText.For(AdoFailure.NetworkFailure)}"
                : $"Couldn't load Active. {AzureDevOpsText.For(AdoFailure.NetworkFailure)}");
            CollectionAssert.AreEqual(new[] { 2, 3 }, Section(opened.Window, "Closed").Rows.Select(row => row.Id).Order().ToArray());
            Assert.IsNull(Section(opened.Window, "Closed").Error);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AnInsertionsListThatReachesThePageLimitIsPartial() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        var count = AdoClient.MaximumPages * 100 + 1;
        ado.Lists[(s_inserter, "active")] = [.. Enumerable.Range(1, count).Select(id => Pr(id, s_inserter, Roslyn(id)))];
        var opened = await OpenInsertions(ado);
        try
        {
            var active = Section(opened.Window, "Active");
            Assert.AreEqual(AzureDevOpsText.For(AdoFailure.Partial), active.Error);
            Assert.IsFalse(active.Stale);
            Assert.AreEqual(AdoClient.MaximumPages * 100, active.Rows.Length);
            Assert.AreEqual(AdoClient.MaximumPages, ado.Requests.Count(key => key.StartsWith("list:" + s_inserter + ":active:", StringComparison.Ordinal)));
            CollectionAssert.Contains(ContentTexts(opened.Window), AzureDevOpsText.For(AdoFailure.Partial));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("before")]
    [DataRow("renewal")]
    public Task AnAzureCliAccountChangeDropsInsertionsIncludingStaleOnes(string when) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[(s_inserter, "active")] = [Pr(1, s_inserter, Roslyn(1)), Pr(2, s_inserter, Roslyn(2))];
        var opened = await OpenInsertions(ado);
        try
        {
            // The account's rows are shown as stale after its section fails.
            ado.Respond = key => key.StartsWith("list:", StringComparison.Ordinal) && key.Contains(":active:", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            Assert.IsTrue(Section(opened.Window, "Active").Stale);

            ado.Respond = null;
            if (when == "before")
            {
                opened.Tokens.Next("y");
            }
            else
            {
                // The token expires while checks are loading, and the renewed one is for another account.
                opened.Tokens.Lifetime = TimeSpan.FromMinutes(10);
                opened.Tokens.Next("x");
                for (var i = 0; i < 20; i++)
                    opened.Tokens.Next("y");
                ado.Before = key =>
                {
                    if (key.StartsWith("threads:", StringComparison.Ordinal))
                        opened.Clock.Now += TimeSpan.FromMinutes(6);
                    return Task.CompletedTask;
                };
            }
            await RefreshInsertions(opened);
            Assert.IsNull(ShownInsertions(opened.Window));
            Assert.AreEqual(Couldnt(AzureDevOpsText.AccountChanged), DiscoveryFailure(opened.Window));

            // A section failing for the new account doesn't bring back the earlier account's rows.
            ado.Before = null;
            opened.Tokens.Lifetime = TimeSpan.FromHours(1);
            ado.Respond = key => key.Contains(":active:", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
            opened.Tokens.Next("y");
            await RefreshInsertions(opened);
            Assert.AreEqual(0, Section(opened.Window, "Active").Rows.Length);
            Assert.IsFalse(Section(opened.Window, "Active").Stale);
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
    public Task ASignInFailureWhileLoadingChecksKeepsTheWholeEarlierPage(string scenario) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[(s_inserter, "active")] = [.. Enumerable.Range(1, 8).Select(id => Pr(id, s_inserter, Roslyn(id)))];
        var opened = await OpenInsertions(ado);
        try
        {
            var earlier = ShownInsertions(opened.Window);
            Assert.IsNotNull(earlier);
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (scenario == "expired")
            {
                opened.Tokens.Lifetime = TimeSpan.FromMinutes(10);
                opened.Tokens.Next("x");
                for (var i = 0; i < 20; i++)
                    opened.Tokens.Next("x", error: new AdoFailureException(AdoFailure.Expired));
                ado.Before = key =>
                {
                    if (key.StartsWith("threads:", StringComparison.Ordinal))
                        opened.Clock.Now += TimeSpan.FromMinutes(6);
                    return Task.CompletedTask;
                };
                await RefreshInsertions(opened);
                Assert.AreEqual(Stale(AzureDevOpsText.For(AdoFailure.Expired)), DiscoveryFailure(opened.Window));
            }
            else
            {
                opened.Tokens.Next("x");
                ado.Before = async key =>
                {
                    if (key.StartsWith("threads:", StringComparison.Ordinal))
                    {
                        reached.TrySetResult();
                        await held.Task;
                    }
                };
                ClickNamed(opened.Window, "DiscoveryRefresh");
                var load = opened.Page.CurrentLoad;
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
                opened.Page.Leave();
                held.SetResult();
                await load;
                await IdleAsync(opened.Window);
                Assert.IsNull(DiscoveryFailure(opened.Window));
            }
            Assert.AreSame(earlier, ShownInsertions(opened.Window), "No row's checks turned into an error of their own.");
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);
}
