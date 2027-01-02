using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AgentReview.Core;
using AgentReview.Core.AzureDevOps;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using AutomatedGroupItem = AgentReview.Desktop.InsertionsProvider.AutomatedGroupItem;
using AutomatedItem = AgentReview.Desktop.InsertionsProvider.AutomatedItem;
using AutomatedRowItem = AgentReview.Desktop.InsertionsProvider.AutomatedRowItem;
using FlowsRow = AgentReview.Desktop.InsertionsProvider.FlowsRow;
using ManifestItem = AgentReview.Desktop.InsertionsProvider.ManifestItem;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private const string DotnetDotnet = "https://github.com/dotnet/dotnet";

    /// <summary>The searches vs-insertions makes for a repository's automated pull requests, written out as it writes them.</summary>
    private static string[] JanQueries(string repository) =>
    [
        $"repo:{repository} is:pr in:title \"Localized file check-in by OneLocBuild Task:\"",
        $"repo:{repository} is:pr author:app/github-actions \"[automated] Merge branch\"",
        $"repo:{repository} is:pr author:app/github-actions in:title \"Update FBA sources\"",
        $"repo:{repository} is:pr author:app/dependabot",
    ];

    private static string AutomatedKey(string repository) => "automated:" + string.Join("|", JanQueries(repository));

    private static void Automated(FakeCodeflow github, int number, string title, string author = "app/github-actions", string body = "",
        string state = "OPEN", string? baseRef = "main", string repository = "dotnet/roslyn", long repositoryId = 11) =>
        github.Pool.Enqueue((repository, author, title, body, CodeflowPr(number, title, state, repository, repositoryId, baseRef: baseRef)));

    private static string Commit(char digit) => new(digit, 40);

    /// <summary>dotnet/dotnet's manifest as GitHub's contents API returns it, base64 in lines as GitHub wraps it.</summary>
    private static string ManifestContents(params (string Uri, string Sha)[] entries)
    {
        var manifest = new JsonObject
        {
            ["repositories"] = new JsonArray([.. entries.Select(entry => (JsonNode)new JsonObject
            {
                ["path"] = "src/x",
                ["remoteUri"] = entry.Uri,
                ["commitSha"] = entry.Sha,
            })]),
        }.ToJsonString();
        var encoded = string.Join("\n", Convert.ToBase64String(Encoding.UTF8.GetBytes(manifest)).Chunk(60).Select(line => new string(line)));
        return new JsonObject { ["type"] = "file", ["encoding"] = "base64", ["size"] = manifest.Length, ["content"] = encoded }.ToJsonString();
    }

    private static AutomatedItem AutomatedOf(ReviewWindow window, string favorite) =>
        ListItems(window).OfType<AutomatedItem>().Single(item => item.Repository == favorite);

    private static ManifestItem ManifestOf(ReviewWindow window, string favorite) =>
        ListItems(window).OfType<ManifestItem>().Single(item => item.Repository == favorite);

    /// <summary>Each automated row as kind, the label of its group, number and checks.</summary>
    private static string[] AutomatedRows(ReviewWindow window, string favorite) =>
        [.. AutomatedOf(window, favorite).Result?.Groups.SelectMany(group => group.Rows
            .Select(row => $"{AutomatedData.Label(row.Kind)}|{group.Label}|{row.Pr.Number}|{row.Checks}")) ?? []];

    private static string[] ManifestTexts(ReviewWindow window, string favorite) =>
        [.. ManifestOf(window, favorite).Result?.Branches.Select(branch => $"{branch.State}|{branch.Text}|{branch.Compare}") ?? []];

    private static async Task AutomatedRead(InsertionsWindow opened, params string[] favorites)
    {
        await WaitFor(() => favorites.All(opened.GitHub.AutomatedEnded.Contains), opened.Window);
        await IdleAsync(opened.Window);
    }

    private static async Task ManifestRead(InsertionsWindow opened, params string[] favorites)
    {
        await WaitFor(() => favorites.All(opened.GitHub.ManifestEnded.Contains), opened.Window);
        await IdleAsync(opened.Window);
    }

    private static string[] ManifestRequests(FakeCodeflow github) =>
        [.. github.AutomatedRequests.Where(request => request.StartsWith("manifest:", StringComparison.Ordinal) || request.StartsWith("heads:", StringComparison.Ordinal))];

    private static string[] AutomatedChecks(FakeCodeflow github) =>
        [.. github.AutomatedRequests.Where(request => request.StartsWith("checks:", StringComparison.Ordinal))];

    /// <summary>roslyn flowing into dotnet/dotnet's <paramref name="branches"/>, each on its own channel mapped to main.</summary>
    private static FakeVs RoslynIntoDotnet(params string[] branches)
    {
        var ado = new FakeVs
        {
            Subscriptions = JsonList([.. branches.Select((branch, i) => Sub("https://github.com/dotnet/roslyn", DotnetDotnet, $"C{i}", branch: branch))]),
            DefaultChannels = JsonList([.. branches.Select((_, i) => Dc("https://github.com/dotnet/roslyn", $"C{i}", branch: "main"))]),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        return ado;
    }

    private static string[] ButtonNames(ReviewWindow window, string containing) =>
        [.. InsertionsContent(window)!.GetVisualDescendants().OfType<Button>()
            .Select(button => Avalonia.Automation.AutomationProperties.GetName(button))
            .Where(name => name?.Contains(containing, StringComparison.Ordinal) == true).Select(name => name!).Order(StringComparer.Ordinal)];

    [TestMethod]
    public Task AutomatedPullRequestsAreTheOpenOnesVsInsertionsSearchesFindByKind() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        Automated(github, 1, "Localized file check-in by OneLocBuild Task: Build definition ID 1", author: "app/dotnet-bot");
        // GitHub's search matches the phrase anywhere in the title, so this is one too.
        Automated(github, 2, "[release/x] Localized file check-in by OneLocBuild Task: 2", author: "app/dotnet-bot", baseRef: "release/x");
        Automated(github, 3, "Update translations", author: "user", body: "Localized file check-in by OneLocBuild Task:");
        Automated(github, 4, "[automated] Merge branch 'release/9.0' => 'main'");
        Automated(github, 17, "[automated] Merge branch 'release/9.0' => 'main'");
        Automated(github, 18, "[automated] Merge branch 'Release/9.0' => 'Main'");
        Automated(github, 5, "[automated] Merge branch 'main'", baseRef: "release/x");
        // Merge searches have no in:title, so the body matches; a title naming no branches has no known source.
        Automated(github, 6, "Weekly sync", body: "[automated] Merge branch 'a' => 'b'");
        Automated(github, 7, "[automated] Merge branch 'a' => 'b'", author: "app/other");
        Automated(github, 8, "Update FBA sources", body: "Updates from dotnet/sdk `other`");
        Automated(github, 9, "Sync", body: "Update FBA sources");
        Automated(github, 10, "Update FBA sources", author: "user");
        // Both a merge and an FBA update, so it's listed as each.
        Automated(github, 11, "Update FBA sources: [automated] Merge branch 'fba' => 'main'", body: "Updates from dotnet/sdk `release/10.0.1xx`");
        Automated(github, 19, "Update FBA sources", baseRef: "release/x", body: "Updates from dotnet/sdk");
        Automated(github, 12, "Bump System.Text.Json from 8.0.0 to 8.0.5", author: "app/dependabot");
        Automated(github, 13, "Bump Newtonsoft.Json from 13.0.1 to 13.0.3", author: "app/dependabot");
        Automated(github, 14, "Bump System.Text.Json from 8.0.0 to 8.0.5", author: "app/dependabot", baseRef: "release/x");
        Automated(github, 15, "Bump X from 1 to 2", author: "app/dependabot", state: "CLOSED");
        Automated(github, 22, "Bump the nuget group with 3 updates", author: "app/dependabot");
        Automated(github, 23, "Bump the npm group with 2 updates", author: "app/dependabot");
        Automated(github, 24, "Update Microsoft.Build from 17.0 to 17.1", author: "app/dependabot");
        Automated(github, 25, "deps: Bump System.Text.Json from 8.0.0 to 9.0.0", author: "app/dependabot");
        // Only a title starting with the update, after any prefix, names the dependency.
        Automated(github, 26, "Weekly bump Foo", author: "app/dependabot");
        // A source without its closing quote names no branches; a target without one runs to the end of the title.
        Automated(github, 20, "[automated] Merge branch 'release/8.0");
        Automated(github, 21, "[automated] Merge branch 'dev' => 'main", baseRef: "release/x");
        Automated(github, 16, "Localized file check-in by OneLocBuild Task: 16", repository: "dotnet/razor", repositoryId: 12);
        var opened = await OpenInsertions(RoslynIntoDotnet("main"), Favorites("dotnet/roslyn"), height: 6000, github: github);
        try
        {
            var window = opened.Window;
            await AutomatedRead(opened, "dotnet/roslyn");
            Assert.AreEqual(AutomatedKey("dotnet/roslyn"), github.AutomatedRequests.First(request => request.StartsWith("automated:", StringComparison.Ordinal)));
            Assert.AreEqual(1, github.AutomatedRequests.Count(request => request.StartsWith("automated:", StringComparison.Ordinal)));
            Assert.IsEmpty(github.Malformed, string.Join("\n", github.Malformed));
            CollectionAssert.AreEqual(new[]
            {
                "localization|main|1|No checks",
                "localization|release/x|2|No checks",
                "merge|dev => release/x|21|No checks",
                "merge|fba => main|11|No checks",
                "merge|main => release/x|5|No checks",
                "merge|Release/9.0 => main|18|No checks",
                "merge|Release/9.0 => main|17|No checks",
                "merge|Release/9.0 => main|4|No checks",
                "merge|— => main|20|No checks",
                "merge|— => main|6|No checks",
                "FBA|main|11|No checks",
                "FBA|main|8|No checks",
                "FBA|release/x|19|No checks",
                "Dependabot|main · Microsoft.Build|24|No checks",
                "Dependabot|main · Newtonsoft.Json|13|No checks",
                "Dependabot|main · npm group|23|No checks",
                "Dependabot|main · nuget group|22|No checks",
                "Dependabot|main · System.Text.Json|25|No checks",
                "Dependabot|main · System.Text.Json|12|No checks",
                "Dependabot|main · —|26|No checks",
                "Dependabot|release/x · System.Text.Json|14|No checks",
            }, AutomatedRows(window, "dotnet/roslyn"), string.Join("\n", AutomatedRows(window, "dotnet/roslyn")));
            var texts = ContentTexts(window);
            Assert.AreEqual(1, texts.Count(text => text.Equals("Merge: release/9.0 => main", StringComparison.OrdinalIgnoreCase)),
                "Groups differing only in case are one.");
            CollectionAssert.Contains(texts, "Dependabot: main · System.Text.Json");
            CollectionAssert.Contains(texts, "Dependabot: main · nuget group");
            CollectionAssert.Contains(texts, "Dependabot: main · npm group");
            // The FBA source is the newest one's, by target branch: a label, not what the group is.
            CollectionAssert.Contains(texts, "FBA: main · from dotnet/sdk release/10.0.1xx");
            CollectionAssert.Contains(texts, "FBA: release/x");
            Assert.IsFalse(texts.Any(text => text.Contains("other", StringComparison.Ordinal)));
            var result = AutomatedOf(window, "dotnet/roslyn").Result!;
            var items = ListItems(window);
            Assert.AreEqual(result.Groups.Length, items.OfType<AutomatedGroupItem>().Count(), "Each group is its own list item.");
            Assert.AreEqual(result.Rows.Length, items.OfType<AutomatedRowItem>().Count(), "Each pull request is its own list item.");
            Assert.AreEqual(2, texts.Count(text => text == "PR dotnet/roslyn#11 · open · No checks"));
            CollectionAssert.IsSubsetOf(new[] { "Open FBA PR dotnet/roslyn#11", "Open merge PR dotnet/roslyn#11" }, ButtonNames(window, "PR dotnet/roslyn#11"));
            Assert.IsNull(AutomatedOf(window, "dotnet/roslyn").Status);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AutomatedMergeAndDependabotGroupsAreTheOnesVsInsertionsKeys() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        // An empty source is a source; a source without its closing quote names nothing, so it falls back to the base.
        Automated(github, 31, "[automated] Merge branch '' => 'main'");
        Automated(github, 32, "[automated] Merge branch 'unclosed");
        // The target follows the marker wherever it is; one differing only in case, from another base, is the same group,
        // shown with the newest one's base.
        Automated(github, 33, "[automated] Merge branch 'a' and then some => 'x'", baseRef: "b1");
        Automated(github, 34, "[automated] Merge branch 'A' => 'X'", baseRef: "b2");
        // A target without its closing quote runs to the end of the title, so it isn't the base.
        Automated(github, 35, "[automated] Merge branch 'c' => 'rest of title");
        Automated(github, 36, "[automated] Merge branch 'c' => 'main'");
        // Without a target, the base; without that either, nothing.
        Automated(github, 37, "[automated] Merge branch 'd'", baseRef: null);
        Automated(github, 38, "[automated] Merge branch 'd'");
        Automated(github, 41, "Weird title", author: "app/dependabot");
        Automated(github, 42, "Another odd one", author: "app/dependabot");
        Automated(github, 43, "Bump Foo from 1 to 2", author: "app/dependabot");
        var opened = await OpenInsertions(RoslynIntoDotnet("main"), Favorites("dotnet/roslyn"), height: 6000, github: github);
        try
        {
            var window = opened.Window;
            await AutomatedRead(opened, "dotnet/roslyn");
            CollectionAssert.AreEqual(new[]
            {
                "merge| => main|31",
                "merge|A => b2|34,33",
                "merge|c => main|36",
                "merge|c => main|35",
                "merge|d => main|38",
                "merge|d => —|37",
                "merge|— => main|32",
                "Dependabot|main · Foo|43",
                "Dependabot|main · —|42,41",
            }, AutomatedOf(window, "dotnet/roslyn").Result!.Groups
                .Select(group => $"{AutomatedData.Label(group.Kind)}|{group.Label}|{string.Join(",", group.Rows.Select(row => row.Pr.Number))}").ToArray(),
                string.Join("\n", AutomatedOf(window, "dotnet/roslyn").Result!.Groups.Select(group => group.Label)));
            var texts = ContentTexts(window);
            CollectionAssert.IsSubsetOf(new[] { "Merge:  => main", "Merge: — => main", "Merge: A => b2", "Merge: d => —", "Dependabot: main · —" }, texts);
            Assert.IsFalse(texts.Any(text => text.Contains("=>m", StringComparison.Ordinal) || text.Contains("?", StringComparison.Ordinal)),
                "The key a group is matched by isn't shown.");
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    /// <summary>
    /// 101 Dependabot updates, of which the search returns 100, a localization one and one both a merge and an FBA
    /// update: 102 pull requests to read the checks of.
    /// </summary>
    private static void ManyAutomated(FakeCodeflow github)
    {
        for (var i = 0; i <= CodeflowData.SearchSize; i++)
            Automated(github, 100 + i, $"Bump Dependency{i} from 1 to 2", author: "app/dependabot");
        Automated(github, 1, "Localized file check-in by OneLocBuild Task: 1", author: "app/dotnet-bot");
        Automated(github, 11, "Update FBA sources: [automated] Merge branch 'fba' => 'main'");
    }

    [TestMethod]
    public Task AutomatedPullRequestsShowEachOnesChecksReadOnceInBatches() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        ManyAutomated(github);
        github.Runs[CodeflowId("dotnet/roslyn", 11)] = """[{"status":"COMPLETED","conclusion":"SUCCESS"}]""";
        var opened = await OpenInsertions(RoslynIntoDotnet("main"), Favorites("dotnet/roslyn"), height: 30000, github: github);
        try
        {
            var window = opened.Window;
            await AutomatedRead(opened, "dotnet/roslyn");
            var result = AutomatedOf(window, "dotnet/roslyn").Result!;
            Assert.AreEqual(CodeflowData.SearchSize + 3, result.Rows.Length);
            CollectionAssert.AreEqual(new[] { "Only the first 100 Dependabot PRs GitHub found were read; there may be more open ones." }, result.Notes.ToArray());
            var batches = AutomatedChecks(github).Select(request => request["checks:".Length..].Split(',')).ToArray();
            Assert.AreEqual(2, batches.Length);
            Assert.IsTrue(batches.All(batch => batch.Length <= CodeflowData.ChecksBatch), string.Join(",", batches.Select(batch => batch.Length)));
            var asked = batches.SelectMany(batch => batch).ToArray();
            Assert.AreEqual(asked.Length, asked.Distinct().Count(), "Each pull request's checks are read once.");
            CollectionAssert.AreEquivalent(result.Rows.Select(row => row.Pr.Id).Distinct().ToArray(), asked);
            foreach (var row in result.Rows)
                Assert.AreEqual(row.Pr.Number == 11 ? "1 check passed" : "No checks", row.Checks, $"{row.Kind} #{row.Pr.Number}");
            Assert.AreEqual(2, result.Rows.Count(row => row.Pr.Number == 11));
            Assert.IsNull(result.ChecksError);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(1, "500")]
    [DataRow(2, "500")]
    [DataRow(2, "unreadable")]
    [DataRow(2, "mismatch")]
    [DataRow(1, "rate")]
    public Task AutomatedChecksThatFailKeepTheRowsAndWhatWasRead(int failing, string how) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = ArcadeIntoRoslyn();
        var github = new FakeCodeflow();
        ManyAutomated(github);
        var batch = 0;
        var codeflowUnfinished = false;
        github.Respond = key =>
        {
            if (!key.StartsWith("checks:", StringComparison.Ordinal) || !github.Pool.Any(pr => pr.Node.Contains(key["checks:".Length..].Split(',')[0], StringComparison.Ordinal)))
                return null;
            // Codeflow's reads end first, so a wait GitHub asks for can't reach them.
            if (!SpinWait.SpinUntil(() => github.Ended.Contains("dotnet/roslyn"), TimeSpan.FromSeconds(30)))
                codeflowUnfinished = true;
            if (Interlocked.Increment(ref batch) != failing)
                return null;
            var first = key["checks:".Length..].Split(',')[0];
            return how switch
            {
                "500" => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{}", Encoding.UTF8, "application/json") },
                "unreadable" => Json("""{"data":{"n":[]}}"""),
                "mismatch" => Json(new JsonObject { ["data"] = new JsonObject { ["n"] = new JsonArray([.. key["checks:".Length..].Split(',').Select(id => ChecksNode(id == first ? "PR_other" : id, null))]) } }.ToJsonString()),
                _ => FakeCodeflow.RateLimited(),
            };
        };
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 30000, github: github);
        try
        {
            var window = opened.Window;
            await AutomatedRead(opened, "dotnet/roslyn");
            await CodeflowRead(opened, "dotnet/roslyn");
            Assert.IsFalse(codeflowUnfinished, "Codeflow's read ended before automated checks were answered.");
            var item = AutomatedOf(window, "dotnet/roslyn");
            Assert.IsNull(item.Status, "The rows are what was read; only their checks failed.");
            Assert.AreEqual(CodeflowData.SearchSize + 3, item.Result!.Rows.Length);
            Assert.StartsWith(how switch
            {
                "500" => "Couldn't reach GitHub. Check your connection, then refresh.",
                "rate" => "GitHub asked to wait before more requests.",
                _ => "GitHub returned something AgentReview couldn't read.",
            }, item.Result.ChecksError!);
            CollectionAssert.Contains(ContentTexts(window), $"Couldn't load checks for some automated PRs. {item.Result.ChecksError}");
            var batches = AutomatedChecks(github).Select(request => request["checks:".Length..].Split(',')).ToArray();
            Assert.HasCount(failing, batches, "Nothing is read after a batch fails.");
            var read = failing == 1 ? [] : batches[0].ToHashSet();
            foreach (var row in item.Result.Rows)
                Assert.AreEqual(read.Contains(row.Pr.Id) ? "No checks" : CodeflowData.UnknownChecks, row.Checks, $"#{row.Pr.Number}");
            Assert.IsNull(GroupOf(window, "dotnet/roslyn").Codeflow);
            Assert.AreEqual(1, ListRows(window).Length);
            CollectionAssert.AreEqual(new[] { "Unknown|dotnet/dotnet: unknown. No subscription flows this repository into dotnet/dotnet.|" }, ManifestTexts(window, "dotnet/roslyn"));

            if (how == "rate")
            {
                // GitHub's wait holds for the account's later reads too.
                AddFavorite(window, "dotnet/arcade");
                await AutomatedRead(opened, "dotnet/arcade");
                Assert.AreEqual(0, github.AutomatedRequests.Count(request => request == AutomatedKey("dotnet/arcade")));
                Assert.StartsWith("Couldn't load automated PRs. GitHub asked to wait before more requests.", AutomatedOf(window, "dotnet/arcade").Status!);
                Assert.IsTrue(AutomatedOf(window, "dotnet/arcade").Failed);
                Assert.AreEqual(CodeflowData.SearchSize + 3, AutomatedOf(window, "dotnet/roslyn").Result!.Rows.Length, "What was read stays.");
            }
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AutomatedPullRequestsOpenAndGoToWorkspacesThroughTheWindow() => s_session.Dispatch(async Task<bool> () =>
    {
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", []);
        var ado = new FakeVs { Subscriptions = JsonList(Sub("https://github.com/dotnet/arcade", "https://github.com/else/renamed", "C")) };
        ado.Lists[s_inserter] = Roslyns(1);
        var github = new FakeCodeflow();
        Automated(github, 42, "Localized file check-in by OneLocBuild Task: 42", repository: "else/renamed", repositoryId: 901);
        var gh = new TargetGitHub();
        var opened = await OpenInsertions(ado, Favorites("else/renamed"), height: 3000, github: github, reviews: gh.Service(),
            catalog: new WorkspaceCatalog([], [dest]));
        try
        {
            var window = opened.Window;
            const string Name = "localization PR else/renamed#42";
            SelectDestination(window, opened.Page.Name);
            await opened.Page.CurrentLoad;
            await WaitFor(() => RowButton(window, $"Open {Name}") is not null, window);

            ClickRow(window, $"Open {Name}");
            await WaitFor(() => TargetViewShown(window), window);
            var lookups = gh.Commands.Select(command => command.Split('|')[1]).Where(command => command.StartsWith("gh api", StringComparison.Ordinal)).ToArray();
            Assert.AreEqual("gh api --hostname github.com repositories/901", lookups[0]);
            Assert.IsEmpty(opened.Launched);
            opened.Tokens.Next("x");
            ClickShownDestination(window);
            await WaitFor(() => !TargetViewShown(window) && RowButton(window, $"Add {Name} to a workspace") is not null, window);

            CollectionAssert.AreEqual(new[] { "Dest" }, await AddFromRowAsync(window, Name, "Dest"));
            await WaitFor(() => Saved(opened.Database).Workspaces.Single().Items.Any(item => item.Number == 42), window);
            await AssertPrShown(window, Name, 42, new("Added pull request else/renamed#42 to Dest.", Pending: false, Failed: false));
            await AddFromRowAsync(window, Name, "Dest");
            await AssertPrShown(window, Name, 42, new("Pull request else/renamed#42 is already in Dest.", Pending: false, Failed: false));
            var repository = Saved(opened.Database).Repositories.Single();
            Assert.AreEqual(901L, repository.GitHubId);

            ClickRow(window, $"Create a workspace from {Name}");
            await WaitFor(() => Saved(opened.Database).Workspaces.Length == 2, window);
            var created = Saved(opened.Database).Workspaces.Single(workspace => workspace.Id != dest.Id);
            CollectionAssert.Contains(created.Items.Select(item => (item.Kind, item.RepositoryId, item.Number)).ToArray(),
                (WorkspaceItemKind.PullRequest, (Guid?)repository.Id, (int?)42));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task SourceManifestComparesEachDotnetBranchWithItsMappedSourceBranch() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs
        {
            // Two sources flow into main, one of them also into release/10.0; C4 repeats C's pair, and C0, C6 and C5 can't be
            // compared, which says nothing more about branches that something else flows into.
            Subscriptions = JsonList(
                Sub("https://github.com/dotnet/roslyn", DotnetDotnet, "C", branch: "main"),
                Sub("https://github.com/dotnet/roslyn", DotnetDotnet, "C3", branch: "main"),
                Sub("https://github.com/dotnet/roslyn", DotnetDotnet, "C4", branch: "main"),
                Sub("https://github.com/dotnet/roslyn", DotnetDotnet, "C0", branch: "main"),
                Sub("https://github.com/dotnet/roslyn", DotnetDotnet, "C6", branch: "main"),
                Sub("https://github.com/dotnet/roslyn", DotnetDotnet, "C2", branch: "release/10.0"),
                Sub("https://github.com/dotnet/roslyn", DotnetDotnet, "C5", branch: "release/10.0")),
            DefaultChannels = JsonList(
                Dc("https://github.com/dotnet/roslyn", "C0", branch: ""),
                Dc("https://github.com/dotnet/roslyn", "C", branch: "main"),
                Dc("https://github.com/dotnet/roslyn", "C4", branch: "main"),
                Dc("https://github.com/dotnet/roslyn", "C2", branch: "release/9.0.1xx"),
                Dc("https://github.com/dotnet/roslyn", "C3", branch: "release/9.0.1xx")),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var github = new FakeCodeflow();
        github.Manifests["main"] = ManifestContents(
            ("https://github.com/dotnet/roslyn", "not-a-commit"),
            ("https://x-access-token:SECRET@github.com/dotnet/roslyn", Commit('d')),
            ("https://github.com/DotNet/Roslyn", Commit('A')),
            ("https://github.com/dotnet/roslyn", Commit('e')));
        github.Manifests["release/10.0"] = ManifestContents(("https://github.com/dotnet/roslyn.git", Commit('c')));
        github.Heads["dotnet/roslyn:refs/heads/main"] = Commit('a');
        github.Heads["dotnet/roslyn:refs/heads/release/9.0.1xx"] = Commit('b');
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await ManifestRead(opened, "dotnet/roslyn");
            CollectionAssert.AreEqual(new[]
            {
                "manifest:?ref=main",
                "manifest:?ref=release%2F10.0",
                "heads:dotnet/roslyn:refs/heads/main,refs/heads/release/9.0.1xx",
            }, ManifestRequests(github), string.Join("\n", ManifestRequests(github)));
            var intoMain = $"https://github.com/dotnet/roslyn/compare/{Commit('A')}...{Commit('b')}";
            var intoRelease = $"https://github.com/dotnet/roslyn/compare/{Commit('c')}...{Commit('b')}";
            CollectionAssert.AreEqual(new[]
            {
                "Current|dotnet/dotnet main: up to date with main (aaaaaaa).|",
                $"Behind|dotnet/dotnet main: has AAAAAAA; release/9.0.1xx is at bbbbbbb.|{intoMain}",
                $"Behind|dotnet/dotnet release/10.0: has ccccccc; release/9.0.1xx is at bbbbbbb.|{intoRelease}",
            }, ManifestTexts(window, "dotnet/roslyn"), string.Join("\n", ManifestTexts(window, "dotnet/roslyn")));
            CollectionAssert.AreEqual(new[] { "main<-main", "main<-release/9.0.1xx", "release/10.0<-release/9.0.1xx" },
                ManifestOf(window, "dotnet/roslyn").Result!.Branches.Select(branch => $"{branch.Branch}<-{branch.Source}").ToArray(),
                "Each distinct pair the subscriptions make is compared once.");
            Assert.IsNull(ManifestOf(window, "dotnet/roslyn").Status);
            Assert.IsFalse(ContentTexts(window).Any(text => text.Contains("SECRET", StringComparison.Ordinal)));
            CollectionAssert.AreEqual(new[]
            {
                "Compare dotnet/roslyn release/9.0.1xx with dotnet/dotnet main",
                "Compare dotnet/roslyn release/9.0.1xx with dotnet/dotnet release/10.0",
            }, ButtonNames(window, "Compare "));

            ClickRow(window, "Compare dotnet/roslyn release/9.0.1xx with dotnet/dotnet main");
            await WaitFor(() => !opened.Launched.IsEmpty, window);
            CollectionAssert.AreEqual(new[] { new Uri(intoMain) }, opened.Launched.ToArray());
            Assert.IsNull(FlowsOf(window).GitHubError);
            Assert.AreEqual(1, ListRows(window).Length);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task SourceManifestSaysWhyFreshnessIsUnknownAndStillListsAutomatedPullRequests() => s_session.Dispatch(async Task<bool> () =>
    {
        static string Into(string repository, string? branch = "main") => Sub($"https://github.com/{repository}", DotnetDotnet, "C", branch: branch);
        static string Mapped(string repository, bool enabled = true, string? branch = "main") =>
            Dc($"https://github.com/{repository}", "C", enabled, branch);
        var ado = new FakeVs
        {
            Subscriptions = JsonList(
                Sub("https://github.com/dotnet/a", "https://github.com/dotnet/x", "C"),
                Into("dotnet/b"), Into("dotnet/c"), Into("dotnet/d"), Into("dotnet/e"), Into("dotnet/f"), Into("dotnet/g", branch: null),
                // Second sources into main: d's missing entry is one fact about main, and e's other source is compared though main's isn't.
                Sub("https://github.com/dotnet/d", DotnetDotnet, "C7", branch: "main"), Sub("https://github.com/dotnet/e", DotnetDotnet, "C8", branch: "main")),
            DefaultChannels = JsonList(
                Mapped("dotnet/b", enabled: false), Mapped("dotnet/c", branch: null), Mapped("dotnet/d"), Mapped("dotnet/e"),
                Mapped("dotnet/f"), Mapped("dotnet/g"), Dc("https://github.com/dotnet/d", "C7", branch: "release/x"), Dc("https://github.com/dotnet/e", "C8", branch: "release/y")),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var github = new FakeCodeflow();
        github.Manifests["main"] = ManifestContents(("https://github.com/dotnet/e", Commit('1')), ("https://github.com/dotnet/f", Commit('2')));
        github.MissingRepositories["dotnet/f"] = true;
        github.Heads["dotnet/e:refs/heads/release/y"] = Commit('1');
        Automated(github, 3, "Localized file check-in by OneLocBuild Task: 3", repository: "dotnet/b", repositoryId: 52);
        github.Runs[CodeflowId("dotnet/b", 3)] = """[{"status":"COMPLETED","conclusion":"SUCCESS"}]""";
        string[] favorites = ["dotnet/a", "dotnet/b", "dotnet/c", "dotnet/d", "dotnet/e", "dotnet/f", "dotnet/g"];
        var opened = await OpenInsertions(ado, Favorites(favorites), height: 8000, github: github);
        try
        {
            var window = opened.Window;
            await ManifestRead(opened, favorites);
            await AutomatedRead(opened, favorites);
            Assert.AreEqual("Unknown|dotnet/dotnet: unknown. No subscription flows this repository into dotnet/dotnet.|", ManifestTexts(window, "dotnet/a").Single());
            Assert.AreEqual("Unknown|dotnet/dotnet main (channel C): unknown. No enabled default channel maps its channel.|", ManifestTexts(window, "dotnet/b").Single());
            Assert.AreEqual("Unknown|dotnet/dotnet main (channel C): unknown. Its default channel names no branch.|", ManifestTexts(window, "dotnet/c").Single());
            Assert.AreEqual("Unknown|dotnet/dotnet main: unknown. Its source manifest has no entry for dotnet/d.|", ManifestTexts(window, "dotnet/d").Single());
            CollectionAssert.AreEqual(new[]
            {
                "Unknown|dotnet/dotnet main: has 1111111; unknown. GitHub found no branch main in dotnet/e.|",
                "Current|dotnet/dotnet main: up to date with release/y (1111111).|",
            }, ManifestTexts(window, "dotnet/e"));
            Assert.AreEqual("Unknown|dotnet/dotnet main: has 2222222; unknown. GitHub didn't return repository dotnet/f to read main from.|", ManifestTexts(window, "dotnet/f").Single());
            Assert.AreEqual("Unknown|dotnet/dotnet (channel C): unknown. Its subscription into dotnet/dotnet names no branch.|", ManifestTexts(window, "dotnet/g").Single());
            foreach (var favorite in favorites)
                Assert.IsNull(ManifestOf(window, favorite).Status, favorite);
            CollectionAssert.AreEquivalent(new[]
            {
                "manifest:?ref=main",
                "heads:dotnet/e:refs/heads/main,refs/heads/release/y", "heads:dotnet/f:refs/heads/main",
            }, ManifestRequests(github), "Nothing is read for a favorite with nothing to compare, and main's manifest is read once for all.");
            CollectionAssert.AreEqual(new[] { "localization|main|3|1 check passed" }, AutomatedRows(window, "dotnet/b"),
                "Automated PRs don't need a manifest to compare.");
            // A default channel naming no branch is still the enabled one the flow's state comes from.
            var states = FlowTexts(window).Where(flow => flow.Contains(">dotnet/dotnet|", StringComparison.Ordinal)).DistinctBy(flow => flow.Split('|')[0])
                .ToDictionary(flow => flow.Split('|')[0], flow => flow.Split('|')[^1]);
            Assert.AreEqual(states["dotnet/d"], states["dotnet/c"]);
            Assert.AreNotEqual(states["dotnet/b"], states["dotnet/c"]);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task SourceManifestReadsTheSourceBranchOfTheDefaultChannelVsInsertionsChooses() => s_session.Dispatch(async Task<bool> () =>
    {
        static string Into(string repository) => Sub($"https://github.com/{repository}", DotnetDotnet, "C", branch: "main");
        static string Mapped(string repository, string channel, string? branch, bool enabled = true) =>
            Dc($"https://github.com/{repository}", channel, enabled, branch);
        static string NoBranch(string repository)
        {
            var mapping = JsonNode.Parse(Mapped(repository, "C", null))!.AsObject();
            mapping.Remove("branch");
            return mapping.ToJsonString();
        }
        var ado = new FakeVs
        {
            Subscriptions = JsonList(Into("dotnet/r1"), Into("dotnet/r2"), Into("dotnet/r3"), Into("dotnet/r4"), Into("dotnet/r5"), Into("dotnet/r6"), Into("dotnet/r7"),
                Into("dotnet/r8"), Into("dotnet/r9"), Into("dotnet/r10")),
            DefaultChannels = JsonList(
                // An enabled validation channel comes before a disabled exact one.
                Mapped("dotnet/r1", "C", "exact", enabled: false), Mapped("dotnet/r1", "c - validation", "validation"),
                // Among enabled ones, the exact channel comes first.
                Mapped("dotnet/r2", "C - Validation", "validation"), Mapped("dotnet/r2", "C", "exact"),
                // Among equals, the first listed, not the first by name.
                Mapped("dotnet/r3", "C", "zb"), Mapped("dotnet/r3", "C", "ab"),
                // The source branch needn't be the one dotnet/dotnet's manifest is read at.
                Mapped("dotnet/r4", "C", "release/src"),
                Mapped("dotnet/r5", "C", null),
                Mapped("dotnet/r6", "C", "exact", enabled: false),
                Mapped("dotnet/r7", "C", "exact"),
                NoBranch("dotnet/r8"),
                // Branches go into the ref as vs-insertions writes it, whatever they hold.
                Mapped("dotnet/r9", "C", "refs/heads/main"),
                Mapped("dotnet/r10", "C", "-regex:release/.*")),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var github = new FakeCodeflow();
        string[] favorites = ["dotnet/r1", "dotnet/r2", "dotnet/r3", "dotnet/r4", "dotnet/r5", "dotnet/r6", "dotnet/r7", "dotnet/r8", "dotnet/r9", "dotnet/r10"];
        github.Manifests["main"] = ManifestContents([.. favorites.Select(favorite => ($"https://github.com/{favorite}", Commit('a')))]);
        (string Favorite, string Branch)[] chosen = [("dotnet/r1", "validation"), ("dotnet/r2", "exact"), ("dotnet/r3", "zb"), ("dotnet/r4", "release/src"), ("dotnet/r7", "exact")];
        foreach (var (favorite, branch) in chosen)
            github.Heads[$"{favorite}:refs/heads/{branch}"] = Commit('a');
        Automated(github, 5, "Localized file check-in by OneLocBuild Task: 5", repository: "dotnet/r5", repositoryId: 55);
        var opened = await OpenInsertions(ado, Favorites(favorites), height: 8000, github: github);
        try
        {
            var window = opened.Window;
            await ManifestRead(opened, favorites);
            await AutomatedRead(opened, "dotnet/r5");
            foreach (var (favorite, branch) in chosen)
            {
                Assert.AreEqual($"Current|dotnet/dotnet main: up to date with {branch} (aaaaaaa).|", ManifestTexts(window, favorite).Single(), favorite);
                CollectionAssert.Contains(ManifestRequests(github), $"heads:{favorite}:refs/heads/{branch}");
            }
            Assert.AreEqual("Unknown|dotnet/dotnet main (channel C): unknown. Its default channel names no branch.|", ManifestTexts(window, "dotnet/r5").Single());
            Assert.AreEqual("Unknown|dotnet/dotnet main (channel C): unknown. No enabled default channel maps its channel.|", ManifestTexts(window, "dotnet/r6").Single());
            Assert.AreEqual("Unknown|dotnet/dotnet main (channel C): unknown. Its default channel names no branch.|", ManifestTexts(window, "dotnet/r8").Single());
            CollectionAssert.Contains(ManifestRequests(github), "heads:dotnet/r9:refs/heads/refs/heads/main");
            CollectionAssert.Contains(ManifestRequests(github), "heads:dotnet/r10:refs/heads/-regex:release/.*");
            Assert.AreEqual(1, ManifestRequests(github).Count(request => request == "manifest:?ref=main"), "Favorites with a source branch share one read of the manifest.");
            Assert.IsFalse(ManifestRequests(github).Any(request => request.StartsWith("heads:dotnet/r5", StringComparison.Ordinal) || request.StartsWith("heads:dotnet/r6", StringComparison.Ordinal)
                || request.StartsWith("heads:dotnet/r8", StringComparison.Ordinal)));
            CollectionAssert.AreEqual(new[] { "localization|main|5|No checks" }, AutomatedRows(window, "dotnet/r5"));
            var states = FlowTexts(window).Where(flow => flow.Contains(">dotnet/dotnet|", StringComparison.Ordinal)).DistinctBy(flow => flow.Split('|')[0])
                .ToDictionary(flow => flow.Split('|')[0], flow => flow.Split('|')[^1]);
            Assert.AreEqual(states["dotnet/r7"], states["dotnet/r5"], "A default channel without a branch leaves the flow's state as it was.");
            Assert.AreEqual(states["dotnet/r7"], states["dotnet/r8"], "Nor does one without the property.");
            Assert.AreEqual(states["dotnet/r7"], states["dotnet/r1"]);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("404")]
    [DataRow("401")]
    [DataRow("403")]
    [DataRow("rate")]
    [DataRow("none")]
    public Task AManifestThatCantBeReadFailsOnlyItsBranch(string how) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = RoslynIntoDotnet("main", "release/10.0");
        ado.Subscriptions = JsonList(Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/roslyn", "C"),
            Sub("https://github.com/dotnet/roslyn", DotnetDotnet, "C0", branch: "main"),
            Sub("https://github.com/dotnet/roslyn", DotnetDotnet, "C1", branch: "release/10.0"),
            // A second source into main: the manifest failing is still one fact about main.
            Sub("https://github.com/dotnet/roslyn", DotnetDotnet, "C2", branch: "main"));
        ado.DefaultChannels = JsonList(Dc("https://github.com/dotnet/roslyn", "C0", branch: "main"), Dc("https://github.com/dotnet/roslyn", "C1", branch: "main"),
            Dc("https://github.com/dotnet/roslyn", "C2", branch: "release/9.0.1xx"));
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        Automated(github, 1, "Localized file check-in by OneLocBuild Task: 1", author: "app/dotnet-bot");
        github.Manifests["release/10.0"] = ManifestContents(("https://github.com/dotnet/roslyn", Commit('a')));
        github.Heads["dotnet/roslyn:refs/heads/main"] = Commit('a');
        var held = github.Hold("manifest:?ref=main");
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(held.Reached.Task);
            await AutomatedRead(opened, "dotnet/roslyn");
            await CodeflowRead(opened, "dotnet/roslyn");
            var automated = AutomatedOf(window, "dotnet/roslyn");
            held.Answer.SetResult(how switch
            {
                "404" => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"Not Found"}""", Encoding.UTF8, "application/json") },
                "401" => FakeCodeflow.Unauthorized(),
                "403" => FakeCodeflow.Forbidden(),
                "rate" => RetryAfter(),
                _ => Json("""{"type":"file","encoding":"none","size":2000000,"content":""}"""),
            });
            await ManifestRead(opened, "dotnet/roslyn");
            var manifest = ManifestOf(window, "dotnet/roslyn");
            const string Current = "Current|dotnet/dotnet release/10.0: up to date with main (aaaaaaa).|";
            switch (how)
            {
                case "401":
                    Assert.IsTrue(manifest.Failed);
                    Assert.AreEqual($"Couldn't load source-manifest freshness. Couldn't use your GitHub.com sign-in. Run \"gh auth login\" in a terminal outside AgentReview, then refresh.", manifest.Status);
                    Assert.IsEmpty(ManifestTexts(window, "dotnet/roslyn"));
                    break;
                case "rate":
                    Assert.IsNull(manifest.Status);
                    Assert.IsTrue(manifest.Result!.Branches.All(branch => branch.State == ManifestState.Failed
                        && branch.Text.Contains("couldn't check. GitHub asked to wait before more requests.", StringComparison.Ordinal)), string.Join("\n", ManifestTexts(window, "dotnet/roslyn")));
                    Assert.HasCount(2, manifest.Result.Branches);
                    break;
                default:
                    Assert.IsNull(manifest.Status);
                    CollectionAssert.AreEqual(new[]
                    {
                        "Failed|dotnet/dotnet main: couldn't check. " + how switch
                        {
                            "404" => AutomatedSource.ManifestNotFound,
                            "403" => "GitHub didn't allow reading dotnet/dotnet's source manifest.",
                            _ => AutomatedSource.ManifestTooLarge,
                        } + "|",
                        Current,
                    }, ManifestTexts(window, "dotnet/roslyn"));
                    break;
            }
            CollectionAssert.AreEqual(how is "401" or "rate" ? new[] { "manifest:?ref=main" }
                : new[] { "manifest:?ref=main", "manifest:?ref=release%2F10.0", "heads:dotnet/roslyn:refs/heads/main" },
                ManifestRequests(github), "Nothing is asked for once GitHub refuses the sign-in or asks to wait.");
            Assert.AreSame(automated, AutomatedOf(window, "dotnet/roslyn"), "Automated PRs already read are untouched.");
            Assert.AreEqual(7, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            Assert.AreEqual(1, ListRows(window).Length);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    private static HttpResponseMessage RetryAfter()
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(5));
        return response;
    }

    [TestMethod]
    public Task OnlyFavoritesFlowsPlaceOnGitHubHaveAutomatedPullRequestsOrManifestsRead() => s_session.Dispatch(async Task<bool> () =>
    {
        const string AdoWpf = "https://dev.azure.com/dnceng/internal/_git/dotnet-wpf";
        const string AdoSdk = "https://dev.azure.com/dnceng/internal/_git/dotnet-sdk";
        var ado = new FakeVs
        {
            Subscriptions = JsonList(
                Sub(AdoWpf, "https://github.com/dotnet/roslyn", "C"),
                Sub("https://github.com/dotnet/arcade", "https://github.com/dnceng/dotnet-wpf", "C"),
                Sub("https://github.com/dotnet/roslyn", AdoSdk, "C"),
                Sub(AdoSdk, DotnetDotnet, "C"),
                Sub("https://git.example.com/dotnet/other", "https://github.com/dotnet/arcade", "C")),
            DefaultChannels = JsonList(Dc(AdoSdk, "C")),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var github = new FakeCodeflow();
        Automated(github, 1, "Localized file check-in by OneLocBuild Task: 1", author: "app/dotnet-bot");
        string[] favorites = ["dotnet/roslyn", "dnceng/dotnet-wpf", "dnceng/dotnet-sdk", "dotnet/bare", "https://git.example.com/dotnet/other"];
        var opened = await OpenInsertions(ado, Favorites(favorites), height: 6000, github: github);
        try
        {
            var window = opened.Window;
            await AutomatedRead(opened, "dotnet/roslyn");
            await ManifestRead(opened, "dotnet/roslyn");
            await IdleAsync(window);
            CollectionAssert.AreEqual(new[] { AutomatedKey("dotnet/roslyn") },
                github.AutomatedRequests.Where(request => request.StartsWith("automated:", StringComparison.Ordinal)).ToArray());
            Assert.IsEmpty(ManifestRequests(github));
            CollectionAssert.AreEqual(new[] { "localization|main|1|No checks" }, AutomatedRows(window, "dotnet/roslyn"));
            (string Favorite, string Where)[] skipped =
            [
                ("dnceng/dotnet-wpf", "Flows name this repository at more than one location"),
                ("dnceng/dotnet-sdk", "This repository is in Azure DevOps"),
                ("dotnet/bare", "Flows don't say where this repository is"),
                ("https://git.example.com/dotnet/other", "This repository isn't on github.com"),
            ];
            foreach (var (favorite, where) in skipped)
            {
                Assert.AreEqual($"{where}, so its automated PRs aren't looked up.", AutomatedOf(window, favorite).Status, favorite);
                Assert.IsNull(AutomatedOf(window, favorite).Result);
                Assert.AreEqual($"{where}, so its source-manifest freshness isn't checked.", ManifestOf(window, favorite).Status, favorite);
                Assert.IsNull(ManifestOf(window, favorite).Result);
            }
            Assert.IsEmpty(ButtonNames(window, "PR dnceng/"));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AutomatedPullRequestsAndManifestsWaitForFlowsThatLoad() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = RoslynIntoDotnet("main");
        var failing = true;
        ado.Respond = key => failing && key == "maestro:subscriptions" ? Status(HttpStatusCode.InternalServerError) : null;
        var github = new FakeCodeflow();
        Automated(github, 1, "Localized file check-in by OneLocBuild Task: 1", author: "app/dotnet-bot");
        github.Manifests["main"] = ManifestContents(("https://github.com/dotnet/roslyn", Commit('a')));
        github.Heads["dotnet/roslyn:refs/heads/main"] = Commit('a');
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await FlowsSettled(window);
            await IdleAsync(window);
            void AssertFlowsFailed(bool earlier)
            {
                Assert.AreEqual(earlier ? "Automated PRs weren't read because Maestro flows couldn't be loaded." : null, AutomatedOf(window, "dotnet/roslyn").Status);
                Assert.AreEqual(earlier, AutomatedOf(window, "dotnet/roslyn").Failed);
                Assert.IsNull(AutomatedOf(window, "dotnet/roslyn").Result);
                Assert.AreEqual(earlier ? "Source-manifest freshness wasn't read because Maestro flows couldn't be loaded." : null, ManifestOf(window, "dotnet/roslyn").Status);
                Assert.AreEqual(earlier, ManifestOf(window, "dotnet/roslyn").Failed);
                Assert.IsNull(ManifestOf(window, "dotnet/roslyn").Result);
                Assert.IsFalse(ListItems(window).Any(item => item is AutomatedGroupItem or AutomatedRowItem), "No automated PR rows show.");
                Assert.IsEmpty(ButtonNames(window, "localization PR"));
                Assert.IsEmpty(ButtonNames(window, "Compare "));
                Assert.AreEqual(earlier ? CodeflowData.FlowsFailedNote : null, GroupOf(window, "dotnet/roslyn").Codeflow, "Codeflow shows as it did.");
                // Without earlier flows, the section's failure is the only one shown.
                Assert.StartsWith("Couldn't", FlowsOf(window).Status!);
                Assert.AreEqual(1, ListRows(window).Length, "Insertions still show.");
            }
            (int Users, int Searches, int Checks, int Automated) Counts() =>
                (github.Count("user"), github.Searches, github.Checks, github.AutomatedRequests.Count);
            AssertFlowsFailed(earlier: false);
            Assert.AreEqual((0, 0, 0, 0), Counts());

            failing = false;
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            await AutomatedRead(opened, "dotnet/roslyn");
            await ManifestRead(opened, "dotnet/roslyn");
            CollectionAssert.AreEqual(new[] { "localization|main|1|No checks" }, AutomatedRows(window, "dotnet/roslyn"));
            Assert.AreEqual(ManifestState.Current, ManifestOf(window, "dotnet/roslyn").Result!.Branches.Single().State);
            Assert.AreEqual(1, github.AutomatedRequests.Count(request => request == AutomatedKey("dotnet/roslyn")), "Each part reads once.");
            CollectionAssert.AreEquivalent(new[] { "manifest:?ref=main", "heads:dotnet/roslyn:refs/heads/main" }, ManifestRequests(github));
            var counts = Counts();

            // Earlier flows shown beside a failure aren't read from.
            failing = true;
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            await FlowsSettled(window);
            await IdleAsync(window);
            AssertFlowsFailed(earlier: true);
            Assert.AreEqual(counts, Counts());
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    private static HttpResponseMessage LocalizationPr(int number) =>
        FakeCodeflow.Search([CodeflowPr(number, $"Localized file check-in by OneLocBuild Task: {number}")], [], [], []);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task AutomatedPullRequestsOfReplacedContentAreNeverShownOrKept(bool oldFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        var old = github.Hold(AutomatedKey("dotnet/roslyn"));
        var opened = await OpenInsertions(RoslynIntoDotnet("main"), Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(old.Reached.Task);
            var replacement = github.Hold(AutomatedKey("dotnet/roslyn"));
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            await WaitForSignal(replacement.Reached.Task);
            if (oldFirst)
            {
                old.Answer.SetResult(LocalizationPr(1));
                await WaitFor(() => github.AutomatedEnded.Count >= 1, window);
                await IdleAsync(window);
                Assert.AreEqual("Loading automated PRs...", AutomatedOf(window, "dotnet/roslyn").Status);
                Assert.IsNull(AutomatedOf(window, "dotnet/roslyn").Result);
                replacement.Answer.SetResult(LocalizationPr(2));
            }
            else
            {
                replacement.Answer.SetResult(LocalizationPr(2));
                await WaitFor(() => github.AutomatedEnded.Count >= 1, window);
                await IdleAsync(window);
                CollectionAssert.AreEqual(new[] { "localization|main|2|No checks" }, AutomatedRows(window, "dotnet/roslyn"));
                old.Answer.SetResult(LocalizationPr(1));
            }
            await WaitFor(() => github.AutomatedEnded.Count >= 2, window);
            await IdleAsync(window);
            CollectionAssert.AreEqual(new[] { "localization|main|2|No checks" }, AutomatedRows(window, "dotnet/roslyn"));
            Assert.IsNull(AutomatedOf(window, "dotnet/roslyn").Status);

            var next = github.Hold(AutomatedKey("dotnet/roslyn"));
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            await WaitForSignal(next.Reached.Task);
            await IdleAsync(window);
            Assert.AreEqual("Refreshing automated PRs; showing earlier results.", AutomatedOf(window, "dotnet/roslyn").Status);
            CollectionAssert.AreEqual(new[] { "localization|main|2|No checks" }, AutomatedRows(window, "dotnet/roslyn"), "The newer read is the one kept.");
            next.Answer.SetResult(null);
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
    public Task ManifestsOfReplacedContentAreNeverShownOrKept(bool oldFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        github.Heads["dotnet/roslyn:refs/heads/main"] = Commit('a');
        github.Heads["dotnet/roslyn:refs/heads/release/9.0.1xx"] = Commit('c');
        // Two sources into main, so a read is one manifest and two comparisons.
        var ado = RoslynIntoDotnet("main", "main");
        ado.DefaultChannels = JsonList(Dc("https://github.com/dotnet/roslyn", "C0", branch: "main"),
            Dc("https://github.com/dotnet/roslyn", "C1", branch: "release/9.0.1xx"));
        string[] newer =
        [
            "Current|dotnet/dotnet main: up to date with main (aaaaaaa).|",
            $"Behind|dotnet/dotnet main: has aaaaaaa; release/9.0.1xx is at ccccccc.|https://github.com/dotnet/roslyn/compare/{Commit('a')}...{Commit('c')}",
        ];
        var old = github.Hold("manifest:?ref=main");
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(old.Reached.Task);
            var replacement = github.Hold("manifest:?ref=main");
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            await WaitForSignal(replacement.Reached.Task);
            // The replaced content's shared read was stopped with it.
            await WaitForSignal(old.Canceled.Task);
            var stale = Json(ManifestContents(("https://github.com/dotnet/roslyn", Commit('b'))));
            var fresh = Json(ManifestContents(("https://github.com/dotnet/roslyn", Commit('a'))));
            if (oldFirst)
            {
                old.Answer.SetResult(stale);
                await IdleAsync(window);
                Assert.AreEqual("Loading source-manifest freshness...", ManifestOf(window, "dotnet/roslyn").Status);
                Assert.IsNull(ManifestOf(window, "dotnet/roslyn").Result);
                replacement.Answer.SetResult(fresh);
            }
            else
            {
                replacement.Answer.SetResult(fresh);
                await WaitFor(() => ManifestOf(window, "dotnet/roslyn").Result is not null, window);
                await IdleAsync(window);
                CollectionAssert.AreEqual(newer, ManifestTexts(window, "dotnet/roslyn"));
                old.Answer.SetResult(stale);
            }
            await WaitFor(() => github.ManifestEnded.Count >= 2 && ManifestOf(window, "dotnet/roslyn").Result is not null, window);
            await IdleAsync(window);
            CollectionAssert.AreEqual(newer, ManifestTexts(window, "dotnet/roslyn"));
            Assert.IsNull(ManifestOf(window, "dotnet/roslyn").Status);
            Assert.AreEqual(2, ManifestRequests(github).Count(request => request == "manifest:?ref=main"));

            var next = github.Hold("manifest:?ref=main");
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            await WaitForSignal(next.Reached.Task);
            await IdleAsync(window);
            Assert.AreEqual("Refreshing source-manifest freshness; showing earlier results.", ManifestOf(window, "dotnet/roslyn").Status);
            CollectionAssert.AreEqual(newer, ManifestTexts(window, "dotnet/roslyn"), "The newer read is the one kept.");
            next.Answer.SetResult(null);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AutomatedPullRequestsReadForAnEarlierAccountNeverShowForTheNextOne() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        Automated(github, 2, "Localized file check-in by OneLocBuild Task: 2", author: "app/dotnet-bot");
        var old = github.Hold(AutomatedKey("dotnet/roslyn"));
        var opened = await OpenInsertions(RoslynIntoDotnet("main"), Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(old.Reached.Task);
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
            replacement.SetResult();
            await opened.Page.CurrentLoad;
            await WaitFor(() => InsertionsContent(window) is not null
                && ListItems(window).OfType<AutomatedItem>().Any(item => item.Result?.Rows is [{ Pr.Number: 2 }]), window);
            await IdleAsync(window);

            // Reads the reset dropped have ended by now; only the earlier account's held one remains.
            var ended = github.AutomatedEnded.Count;
            old.Answer.SetResult(LocalizationPr(1));
            await WaitFor(() => github.AutomatedEnded.Count > ended, window);
            await IdleAsync(window);
            CollectionAssert.AreEqual(new[] { "localization|main|2|No checks" }, AutomatedRows(window, "dotnet/roslyn"));

            var next = github.Hold(AutomatedKey("dotnet/roslyn"));
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            await WaitForSignal(next.Reached.Task);
            await IdleAsync(window);
            CollectionAssert.AreEqual(new[] { "localization|main|2|No checks" }, AutomatedRows(window, "dotnet/roslyn"),
                "The earlier account's late answer isn't kept for this one.");
            next.Answer.SetResult(null);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AutomatedPullRequestsAndManifestsStayWhenThePageIsShownAgainAndItsSignInIsChecked() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1")]);
        var github = new FakeCodeflow();
        Automated(github, 1, "Localized file check-in by OneLocBuild Task: 1", author: "app/dotnet-bot");
        github.Manifests["main"] = ManifestContents(("https://github.com/dotnet/roslyn", Commit('a')));
        github.Heads["dotnet/roslyn:refs/heads/main"] = Commit('a');
        var opened = await OpenInsertions(RoslynIntoDotnet("main"), Favorites("dotnet/roslyn"), height: 3000, github: github,
            notifications: api.Provider(Time));
        try
        {
            var window = opened.Window;
            await AutomatedRead(opened, "dotnet/roslyn");
            await ManifestRead(opened, "dotnet/roslyn");
            var requests = github.AutomatedRequests.Count;
            Assert.AreEqual(1, github.TokenRuns);

            await ShowAgain(opened, leave: true, Page(window, "Notifications"));
            await WaitFor(() => github.TokenRuns == 2, window);
            await IdleAsync(window);
            CollectionAssert.AreEqual(new[] { "localization|main|1|No checks" }, AutomatedRows(window, "dotnet/roslyn"));
            Assert.AreEqual(ManifestState.Current, ManifestOf(window, "dotnet/roslyn").Result!.Branches.Single().State);
            Assert.AreEqual(requests, github.AutomatedRequests.Count, "What was read is kept, not read again.");
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    /// <summary>Each repository flowing into dotnet/dotnet's branch on its own channel, mapped to the repository's main.</summary>
    private static FakeVs IntoDotnet(params (string Repository, string Branch)[] flows)
    {
        var ado = new FakeVs
        {
            Subscriptions = JsonList([.. flows.Select((flow, i) => Sub($"https://github.com/{flow.Repository}", DotnetDotnet, $"C{i}", branch: flow.Branch))]),
            DefaultChannels = JsonList([.. flows.Select((flow, i) => Dc($"https://github.com/{flow.Repository}", $"C{i}", branch: "main"))]),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        return ado;
    }

    private static async Task ManifestsShown(InsertionsWindow opened, params string[] favorites)
    {
        await WaitFor(() => favorites.All(favorite => ManifestOf(opened.Window, favorite) is { Result: not null, Status: null }), opened.Window);
        await IdleAsync(opened.Window);
    }

    private static int ManifestReads(FakeCodeflow github, string branch) =>
        github.AutomatedRequests.Count(request => request == "manifest:?ref=" + Uri.EscapeDataString(branch));

    private static string CurrentText(string branch, char head = 'a') => $"Current|dotnet/dotnet {branch}: up to date with main ({new string(head, 7)}).|";

    [TestMethod]
    public Task ManifestEntriesNameRepositoriesAsVsInsertionsReadsThemAndEachBranchIsReadOncePerLoad() => s_session.Dispatch(async Task<bool> () =>
    {
        string[] main = ["dotnet/roslyn", "dotnet/e", "dotnet/f", "dotnet/h", "dotnet/i", "dotnet/k", "dotnet/m", "dotnet/n", "dotnet/p", "dotnet/s.git"];
        var ado = IntoDotnet([.. main.Append("dotnet/late").Select(repository => (repository, "main")), ("dotnet/z", "release/10.0")]);
        var github = new FakeCodeflow();
        github.Manifests["main"] = ManifestContents(
            // Naming no repository, this is skipped rather than failing the manifest every favorite on main reads.
            ("https://github.com/dotnet", Commit('a')),
            ("https://github.com/dotnet/roslyn.GIT/", Commit('a')),
            ("https://github.com/dotnet/e.git", Commit('1')),
            ("https://github.com/dotnet/e", Commit('2')),
            ("https://github.com/dotnet/f.git.git", Commit('a')),
            ("https://github.com/dotnet/h.gitx", Commit('a')),
            // Only a trailing .git goes, so this names dotnet/i.git.
            ("https://github.com/dotnet/i.git/tree.git", Commit('a')),
            ("https://github.com/dotnet/k/tree/main", Commit('a')),
            ("https://u@github.com/dotnet/m.git", Commit('a')),
            ("http://github.com/dotnet/m.git", Commit('a')),
            ("https://github.com:8443/dotnet/m.git", Commit('a')),
            ("https://example.com/dotnet/m.git", Commit('a')),
            ("https://github.com/dotnet/n/.git", Commit('a')),
            ("https://github.com/dotnet%2Fp", Commit('a')),
            // Maestro names this favorite with .git, which its entry needn't have.
            ("https://github.com/dotnet/S", Commit('a')),
            ("https://github.com/dotnet/late", Commit('a')));
        github.Manifests["release/10.0"] = ManifestContents(("https://github.com/dotnet/z", Commit('a')));
        foreach (var repository in new[] { "dotnet/roslyn", "dotnet/n", "dotnet/late", "dotnet/z" })
            github.Heads[$"{repository}:refs/heads/main"] = Commit('a');
        github.Heads["dotnet/e:refs/heads/main"] = Commit('1');
        github.Heads["dotnet/k:refs/heads/main"] = Commit('b');
        // Only the manifest's entry is matched without .git; heads, searches and comparisons use Maestro's name, as vs-insertions does.
        github.Heads["dotnet/s.git:refs/heads/main"] = Commit('b');
        var held = github.Hold("manifest:?ref=main");
        string[] first = [.. main, "dotnet/z"];
        var opened = await OpenInsertions(ado, Favorites(first), height: 8000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(held.Reached.Task);
            // A favorite whose read starts once main's manifest is being read shares that read.
            AddFavorite(window, "dotnet/late");
            await IdleAsync(window);
            held.Answer.SetResult(null);
            await ManifestsShown(opened, [.. first, "dotnet/late"]);
            foreach (var current in new[] { "dotnet/roslyn", "dotnet/n", "dotnet/late" })
                Assert.AreEqual(CurrentText("main"), ManifestTexts(window, current).Single(), current);
            Assert.AreEqual($"Behind|dotnet/dotnet main: has aaaaaaa; main is at bbbbbbb.|https://github.com/dotnet/k/compare/{Commit('a')}...{Commit('b')}",
                ManifestTexts(window, "dotnet/k").Single());
            Assert.AreEqual($"Behind|dotnet/dotnet main: has aaaaaaa; main is at bbbbbbb.|https://github.com/dotnet/s.git/compare/{Commit('a')}...{Commit('b')}",
                ManifestTexts(window, "dotnet/s.git").Single());
            CollectionAssert.Contains(ManifestRequests(github), "heads:dotnet/s.git:refs/heads/main");
            CollectionAssert.Contains(ButtonNames(window, "Compare dotnet/s"), "Compare dotnet/s.git main with dotnet/dotnet main");
            await AutomatedRead(opened, "dotnet/s.git");
            CollectionAssert.Contains(github.AutomatedRequests, AutomatedKey("dotnet/s.git"));
            Assert.AreEqual(CurrentText("main", '1'), ManifestTexts(window, "dotnet/e").Single(), "The first entry for a repository is the one read.");
            Assert.AreEqual(CurrentText("release/10.0"), ManifestTexts(window, "dotnet/z").Single());
            foreach (var missing in new[] { "dotnet/f", "dotnet/h", "dotnet/i", "dotnet/m", "dotnet/p" })
                Assert.AreEqual($"Unknown|dotnet/dotnet main: unknown. Its source manifest has no entry for {missing}.|", ManifestTexts(window, missing).Single(), missing);
            Assert.AreEqual(1, ManifestReads(github, "main"));
            Assert.AreEqual(1, ManifestReads(github, "release/10.0"));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AManifestThatFailsFailsEachFavoriteOnItsBranchUntilTheNextLoad() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = IntoDotnet(("dotnet/a", "main"), ("dotnet/b", "main"), ("dotnet/c", "release/10.0"), ("dotnet/d", "main"));
        var github = new FakeCodeflow();
        github.Manifests["main"] = ManifestContents(("https://github.com/dotnet/a", Commit('a')), ("https://github.com/dotnet/b", Commit('a')),
            ("https://github.com/dotnet/d", Commit('a')));
        github.Manifests["release/10.0"] = ManifestContents(("https://github.com/dotnet/c", Commit('a')));
        foreach (var repository in new[] { "dotnet/a", "dotnet/b", "dotnet/c", "dotnet/d" })
            github.Heads[$"{repository}:refs/heads/main"] = Commit('a');
        Automated(github, 1, "Localized file check-in by OneLocBuild Task: 1", author: "app/dotnet-bot", repository: "dotnet/a", repositoryId: 51);
        var failing = true;
        github.Respond = key => failing && key == "manifest:?ref=main" ? Status(HttpStatusCode.InternalServerError) : null;
        var opened = await OpenInsertions(ado, Favorites("dotnet/a", "dotnet/b", "dotnet/c"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await ManifestsShown(opened, "dotnet/a", "dotnet/b", "dotnet/c");
            await AutomatedRead(opened, "dotnet/a");
            var failed = ManifestTexts(window, "dotnet/a").Single();
            Assert.StartsWith("Failed|dotnet/dotnet main: couldn't check. ", failed);
            CollectionAssert.AreEqual(new[] { failed }, ManifestTexts(window, "dotnet/b"));
            Assert.AreEqual(CurrentText("release/10.0"), ManifestTexts(window, "dotnet/c").Single());
            CollectionAssert.AreEqual(new[] { "localization|main|1|No checks" }, AutomatedRows(window, "dotnet/a"));
            Assert.AreEqual((1, 1), (ManifestReads(github, "main"), ManifestReads(github, "release/10.0")));

            // Added during the same load, a favorite on main shows what its read found.
            AddFavorite(window, "dotnet/d");
            await ManifestsShown(opened, "dotnet/d");
            CollectionAssert.AreEqual(new[] { failed }, ManifestTexts(window, "dotnet/d"));
            Assert.AreEqual(1, ManifestReads(github, "main"));

            failing = false;
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            await WaitFor(() => new[] { "dotnet/a", "dotnet/b", "dotnet/d" }.All(favorite => ManifestTexts(window, favorite) is [var text]
                && text == CurrentText("main")), window);
            await ManifestsShown(opened, "dotnet/a", "dotnet/b", "dotnet/c", "dotnet/d");
            Assert.AreEqual((2, 2), (ManifestReads(github, "main"), ManifestReads(github, "release/10.0")), "The next load reads each branch once more.");
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task RemovingTheFavoriteThatStartedAManifestReadLeavesItForTheOthers() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = IntoDotnet(("dotnet/a", "main"), ("dotnet/b", "main"), ("dotnet/c", "main"));
        var github = new FakeCodeflow();
        github.Manifests["main"] = ManifestContents(("https://github.com/dotnet/a", Commit('a')), ("https://github.com/dotnet/b", Commit('a')),
            ("https://github.com/dotnet/c", Commit('a')));
        foreach (var repository in new[] { "dotnet/a", "dotnet/b", "dotnet/c" })
            github.Heads[$"{repository}:refs/heads/main"] = Commit('a');
        var held = github.Hold("manifest:?ref=main");
        var opened = await OpenInsertions(ado, Favorites("dotnet/a"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(held.Reached.Task);
            AddFavorite(window, "dotnet/b");
            await IdleAsync(window);
            Assert.DoesNotContain("dotnet/a", github.ManifestEnded);
            ClickRow(window, "Remove favorite dotnet/a");
            await WaitFor(() => github.ManifestEnded.Contains("dotnet/a"), window);
            await IdleAsync(window);
            Assert.IsFalse(held.Canceled.Task.IsCompleted, "Removing the favorite that started main's read ends only its own.");
            held.Answer.SetResult(null);
            await ManifestsShown(opened, "dotnet/b");
            Assert.AreEqual(CurrentText("main"), ManifestTexts(window, "dotnet/b").Single());
            Assert.AreEqual(1, ManifestReads(github, "main"));

            // Added once main's read is done, in the same load, a favorite uses it.
            AddFavorite(window, "dotnet/c");
            await ManifestsShown(opened, "dotnet/c");
            Assert.AreEqual(CurrentText("main"), ManifestTexts(window, "dotnet/c").Single());
            Assert.AreEqual(1, ManifestReads(github, "main"));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ASignInGitHubRefusesForASharedManifestFailsEveryFavoriteWithOneRequest() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = IntoDotnet(("dotnet/a", "main"), ("dotnet/b", "main"), ("dotnet/c", "main"));
        var github = new FakeCodeflow();
        var held = github.Hold("manifest:?ref=main");
        var opened = await OpenInsertions(ado, Favorites("dotnet/a"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(held.Reached.Task);
            AddFavorite(window, "dotnet/b");
            await IdleAsync(window);
            held.Answer.SetResult(FakeCodeflow.Unauthorized());
            const string Refused = "Couldn't load source-manifest freshness. Couldn't use your GitHub.com sign-in. Run \"gh auth login\" in a terminal outside AgentReview, then refresh.";
            await WaitFor(() => ManifestOf(window, "dotnet/a").Status == Refused && ManifestOf(window, "dotnet/b").Status == Refused, window);
            await IdleAsync(window);
            Assert.AreEqual(1, ManifestReads(github, "main"));
            var sent = (github.Requests.Count, github.AutomatedRequests.Count);

            // GitHub refused the sign-in for this load, so nothing more is asked for in it.
            AddFavorite(window, "dotnet/c");
            await WaitFor(() => ManifestOf(window, "dotnet/c").Status == Refused, window);
            await IdleAsync(window);
            Assert.AreEqual(sent, (github.Requests.Count, github.AutomatedRequests.Count));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    [DataRow(false, true)]
    public Task ManifestsReadForAnEarlierAccountAreNeitherSharedNorShownForTheNextOne(bool oldFirst, bool refused) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        github.Heads["dotnet/roslyn:refs/heads/main"] = Commit('a');
        var old = github.Hold("manifest:?ref=main");
        var opened = await OpenInsertions(RoslynIntoDotnet("main"), Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(old.Reached.Task);
            var replacement = github.Hold("manifest:?ref=main");
            var epoch = window.AccountEpochForTesting;
            github.AccountId = 2;
            var probe = github.Hold("user");
            ToggleSettings(window, open: true);
            await IdleAsync(window);
            opened.Tokens.Next("x");
            ToggleSettings(window, open: false);
            await opened.Page.CurrentLoad;
            await WaitForSignal(probe.Reached.Task);
            var gate = opened.Tokens.Next("x", gated: true)!;
            probe.Answer.SetResult(null);
            await WaitFor(() => window.AccountEpochForTesting == epoch + 1, window);
            gate.SetResult();
            await opened.Page.CurrentLoad;
            await WaitForSignal(replacement.Reached.Task);
            // The earlier account's read ended with its content, so nothing waits for its answer.
            await WaitForSignal(old.Canceled.Task);
            var stale = refused ? FakeCodeflow.Unauthorized() : Json(ManifestContents(("https://github.com/dotnet/roslyn", Commit('b'))));
            var fresh = Json(ManifestContents(("https://github.com/dotnet/roslyn", Commit('a'))));
            if (oldFirst)
            {
                old.Answer.SetResult(stale);
                await IdleAsync(window);
                Assert.IsNull(ManifestOf(window, "dotnet/roslyn").Result);
                replacement.Answer.SetResult(fresh);
            }
            else
            {
                replacement.Answer.SetResult(fresh);
                await ManifestsShown(opened, "dotnet/roslyn");
                old.Answer.SetResult(stale);
            }
            await ManifestsShown(opened, "dotnet/roslyn");
            await IdleAsync(window);
            var tokens = github.TokenRuns;
            var requests = github.AutomatedRequests.Count;
            await IdleAsync(window);
            Assert.AreEqual(CurrentText("main"), ManifestTexts(window, "dotnet/roslyn").Single());
            Assert.IsNull(ManifestOf(window, "dotnet/roslyn").Status);
            Assert.IsNull(FlowsOf(window).GitHubError, "The earlier account's refusal isn't the next one's.");
            Assert.AreEqual(2, ManifestReads(github, "main"), "The next account reads the manifest for itself.");
            Assert.AreEqual((tokens, requests), (github.TokenRuns, github.AutomatedRequests.Count), "Nothing is read again once shown.");
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    /// <summary>A heads answer giving the repository's main the commit.</summary>
    private static HttpResponseMessage MainAt(string sha) => Json(new JsonObject
    {
        ["data"] = new JsonObject { ["repository"] = new JsonObject { ["h0"] = new JsonObject { ["target"] = new JsonObject { ["oid"] = sha } } } },
    }.ToJsonString());

    [TestMethod]
    [DataRow("manifest", true)]
    [DataRow("manifest", false)]
    [DataRow("heads", true)]
    [DataRow("heads", false)]
    [DataRow("heads 500", true)]
    [DataRow("heads 500", false)]
    [DataRow("500", true)]
    [DataRow("500", false)]
    [DataRow("401", true)]
    [DataRow("401", false)]
    public Task AFavoritesLastManifestOfALoadANewerOneReplacedIsReadAgainInTheNewerOne(string stale, bool oldFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        // a flows only into main, so no later manifest of its read finds the share replaced.
        var github = new FakeCodeflow();
        github.Manifests["main"] = ManifestContents(("https://github.com/dotnet/a", Commit('a')), ("https://github.com/dotnet/b", Commit('a')));
        github.Heads["dotnet/a:refs/heads/main"] = Commit('a');
        github.Heads["dotnet/b:refs/heads/main"] = Commit('a');
        var old = github.Hold(stale.StartsWith("heads", StringComparison.Ordinal) ? "heads:dotnet/a:refs/heads/main" : "manifest:?ref=main");
        var opened = await OpenInsertions(IntoDotnet(("dotnet/a", "main"), ("dotnet/b", "main")), Favorites("dotnet/a"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(old.Reached.Task);
            // The refresh fails, so the content and a's read carry on into the newer load, whose share b's read starts.
            await ShowAgain(opened, leave: false, null);
            var newer = github.Hold("manifest:?ref=main");
            AddFavorite(window, "dotnet/b");
            await WaitForSignal(newer.Reached.Task);
            var tokens = github.TokenRuns;
            var answer = stale switch
            {
                "manifest" => Json(ManifestContents(("https://github.com/dotnet/a", Commit('b')), ("https://github.com/dotnet/b", Commit('b')))),
                "heads" => MainAt(Commit('b')),
                "500" or "heads 500" => Status(HttpStatusCode.InternalServerError),
                _ => FakeCodeflow.Unauthorized(),
            };
            if (oldFirst)
            {
                old.Answer.SetResult(answer);
                await WaitFor(() => github.ManifestEnded.Contains("dotnet/a"), window);
                await IdleAsync(window);
                // The read of the newer load that replaces it would show what was kept for a, so nothing was kept either.
                Assert.IsNull(ManifestOf(window, "dotnet/a").Result);
                Assert.AreEqual("Loading source-manifest freshness...", ManifestOf(window, "dotnet/a").Status);
                newer.Answer.SetResult(null);
            }
            else
            {
                newer.Answer.SetResult(null);
                await ManifestsShown(opened, "dotnet/b");
                old.Answer.SetResult(answer);
            }
            await ManifestsShown(opened, "dotnet/a", "dotnet/b");
            await IdleAsync(window);
            Assert.AreEqual(CurrentText("main"), ManifestTexts(window, "dotnet/a").Single());
            Assert.AreEqual(CurrentText("main"), ManifestTexts(window, "dotnet/b").Single());
            Assert.IsNull(ManifestOf(window, "dotnet/a").Status);
            Assert.IsNull(ManifestOf(window, "dotnet/b").Status);
            Assert.IsNull(FlowsOf(window).GitHubError);
            Assert.AreEqual(tokens, github.TokenRuns, "A refusal from the replaced load asks for no new sign-in.");
            Assert.AreEqual(2, ManifestReads(github, "main"));
            Assert.AreEqual(stale is "manifest" or "heads" or "heads 500" ? 2 : 1, github.AutomatedRequests.Count(request => request == "heads:dotnet/a:refs/heads/main"),
                "a's head is read once more in the newer load when the replaced read got as far as reading it.");
            Assert.AreEqual(1, github.AutomatedRequests.Count(request => request == "heads:dotnet/b:refs/heads/main"));
            var requests = github.AutomatedRequests.Count;
            await IdleAsync(window);
            Assert.AreEqual(requests, github.AutomatedRequests.Count, "Nothing is read again once both are shown.");
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AHeadsLookupGitHubRefusesFailsOnlyItsFavoriteAndOneItReturnsNoRepositoryForIsUnknown() => s_session.Dispatch(async Task<bool> () =>
    {
        // Each favorite's manifest commit is its own, so a row showing another's fails.
        var manifests = new Dictionary<string, char>
        {
            ["dotnet/a"] = '1', ["dotnet/b"] = '2', ["dotnet/c"] = '3', ["dotnet/d"] = '4', ["dotnet/e"] = '5', ["dotnet/f"] = '6',
            ["dotnet/g"] = '7', ["dotnet/h"] = '8', ["dotnet/i"] = '9', ["dotnet/j"] = 'b', ["dotnet/k"] = 'c',
        };
        string[] favorites = [.. manifests.Keys];
        var github = new FakeCodeflow();
        github.Manifests["main"] = ManifestContents([.. favorites.Select(favorite => ($"https://github.com/{favorite}", Commit(manifests[favorite])))]);
        github.RepositoryErrors["dotnet/a"] = ["NOT_FOUND"];
        github.RepositoryErrors["dotnet/b"] = ["FORBIDDEN"];
        github.RepositoryErrors["dotnet/c"] = [null];
        github.RepositoryErrors["dotnet/d"] = ["NOT_FOUND", "FORBIDDEN"];
        github.RepositoryErrors["dotnet/f"] = ["INSUFFICIENT_SCOPES"];
        github.UnexplainedRepositories["dotnet/g"] = "absent";
        github.UnexplainedRepositories["dotnet/h"] = "null";
        github.UnexplainedRepositories["dotnet/i"] = "empty";
        github.MissingRepositories["dotnet/j"] = true;
        github.RepositoryErrors["dotnet/k"] = ["FORBIDDEN", "INSUFFICIENT_SCOPES"];
        github.Heads["dotnet/e:refs/heads/main"] = Commit('5');
        Automated(github, 4, "Localized file check-in by OneLocBuild Task: 4", repository: "dotnet/b", repositoryId: 54);
        var held = github.Hold("manifest:?ref=main");
        var opened = await OpenInsertions(IntoDotnet([.. favorites.Select(favorite => (favorite, "main"))]), Favorites(favorites), height: 6000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(held.Reached.Task);
            var tokens = github.TokenRuns;
            held.Answer.SetResult(null);
            await ManifestRead(opened, favorites);
            await AutomatedRead(opened, favorites);
            string Has(string favorite) => $"dotnet/dotnet main: has {new string(manifests[favorite], 7)};";
            foreach (var unexplained in new[] { "dotnet/a", "dotnet/g", "dotnet/h", "dotnet/i", "dotnet/j" })
                Assert.AreEqual($"Unknown|{Has(unexplained)} unknown. GitHub didn't return repository {unexplained} to read main from.|",
                    ManifestTexts(window, unexplained).Single(), unexplained);
            foreach (var refused in new[] { "dotnet/b", "dotnet/f", "dotnet/k" })
                Assert.AreEqual($"Failed|{Has(refused)} couldn't compare with main. GitHub didn't allow reading the source repository.|",
                    ManifestTexts(window, refused).Single(), refused);
            foreach (var unreadable in new[] { "dotnet/c", "dotnet/d" })
                Assert.AreEqual($"Failed|{Has(unreadable)} couldn't compare with main. GitHub returned something AgentReview couldn't read.|",
                    ManifestTexts(window, unreadable).Single(), unreadable);
            Assert.AreEqual(CurrentText("main", '5'), ManifestTexts(window, "dotnet/e").Single());
            foreach (var favorite in favorites)
                Assert.IsNull(ManifestOf(window, favorite).Status, favorite);
            Assert.IsNull(FlowsOf(window).GitHubError, "A refused lookup is that favorite's failure, not the sign-in's.");
            CollectionAssert.AreEqual(new[] { "localization|main|4|No checks" }, AutomatedRows(window, "dotnet/b"));
            Assert.AreEqual(1, ManifestReads(github, "main"));
            foreach (var favorite in favorites)
                Assert.AreEqual(1, github.AutomatedRequests.Count(request => request == $"heads:{favorite}:refs/heads/main"), favorite);
            var requests = github.AutomatedRequests.Count;
            await IdleAsync(window);
            Assert.AreEqual((tokens, requests), (github.TokenRuns, github.AutomatedRequests.Count), "Nothing signs in or reads again.");
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);
    [TestMethod]
    [DataRow("500")]
    [DataRow("network")]
    [DataRow("timeout")]
    [DataRow("rate")]
    [DataRow("null data")]
    public Task AHeadsLookupThatFailsKeepsItsManifestCommitAndChangesNoOtherRow(string how) => s_session.Dispatch(async Task<bool> () =>
    {
        const string Failing = "heads:dotnet/x:refs/heads/main";
        // Every source flows from main into a dotnet/dotnet release branch, so a row that swaps them fails.
        var ado = new FakeVs
        {
            Subscriptions = JsonList(
                Sub("https://github.com/dotnet/x", DotnetDotnet, "C0", branch: "release/1"), Sub("https://github.com/dotnet/y", DotnetDotnet, "C1", branch: "release/1"),
                Sub("https://github.com/dotnet/z", DotnetDotnet, "C2", branch: "release/1"), Sub("https://github.com/dotnet/u", DotnetDotnet, "C3", branch: "release/1"),
                Sub("https://github.com/dotnet/w", DotnetDotnet, "C4", branch: "release/2"), Sub("https://github.com/dotnet/w", DotnetDotnet, "C5", branch: "release/1")),
            DefaultChannels = JsonList(
                Dc("https://github.com/dotnet/x", "C0", branch: "main"), Dc("https://github.com/dotnet/y", "C1", branch: "main"),
                Dc("https://github.com/dotnet/z", "C2", branch: "main"), Dc("https://github.com/dotnet/u", "C3", enabled: false, branch: "main"),
                Dc("https://github.com/dotnet/w", "C4", branch: "main"), Dc("https://github.com/dotnet/w", "C5", enabled: false, branch: "main")),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var github = new FakeCodeflow();
        // u has an entry, but no mapping to compare it by, and one of w's two flows has none; release/2 has no manifest to read.
        github.Manifests["release/1"] = ManifestContents(("https://github.com/dotnet/x", Commit('1')), ("https://github.com/dotnet/y", Commit('2')),
            ("https://github.com/dotnet/u", Commit('3')));
        github.Heads["dotnet/y:refs/heads/main"] = Commit('2');
        github.Respond = key => key != Failing ? null : how switch
        {
            "500" => Status(HttpStatusCode.InternalServerError, "{}"),
            "network" => throw new HttpRequestException("connection reset"),
            "timeout" => throw new TaskCanceledException(),
            "rate" => FakeCodeflow.RateLimited(),
            _ => Json("""{"data":null,"errors":[{"message":"Something went wrong while executing your query."}]}"""),
        };
        var held = github.Hold(Failing);
        string[] favorites = ["dotnet/x", "dotnet/y", "dotnet/z", "dotnet/u", "dotnet/w"];
        var opened = await OpenInsertions(ado, Favorites(favorites), height: 4000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(held.Reached.Task);
            var tokens = github.TokenRuns;
            // Everything else is read first, so a wait GitHub asks for reaches nothing else.
            await ManifestRead(opened, [.. favorites.Skip(1)]);
            await AutomatedRead(opened, favorites);
            await CodeflowRead(opened, favorites);
            held.Answer.SetResult(null);
            await ManifestRead(opened, favorites);
            var reason = how == "rate"
                ? "GitHub asked to wait before more requests. Try again after "
                    + new DateTimeOffset(2026, 12, 27, 12, 1, 0, TimeSpan.Zero).ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture) + "."
                : "Couldn't reach GitHub. Check your connection, then refresh.";
            Assert.AreEqual($"Failed|dotnet/dotnet release/1: has 1111111; couldn't compare with main. {reason}|", ManifestTexts(window, "dotnet/x").Single());
            Assert.AreEqual(CurrentText("release/1", '2'), ManifestTexts(window, "dotnet/y").Single());
            Assert.AreEqual("Unknown|dotnet/dotnet release/1: unknown. Its source manifest has no entry for dotnet/z.|", ManifestTexts(window, "dotnet/z").Single());
            Assert.AreEqual("Unknown|dotnet/dotnet release/1 (channel C3): unknown. No enabled default channel maps its channel.|",
                ManifestTexts(window, "dotnet/u").Single());
            CollectionAssert.AreEquivalent(new[]
            {
                "Failed|dotnet/dotnet release/2: couldn't check. GitHub found no manifest there, or the account can't see dotnet/dotnet.|",
                "Unknown|dotnet/dotnet release/1 (channel C5): unknown. No enabled default channel maps its channel.|",
            }, ManifestTexts(window, "dotnet/w"));
            if (how == "timeout")
                Assert.IsFalse(held.Canceled.Task.IsCompleted, "The lookup timed out on its own; nothing canceled it.");
            foreach (var favorite in favorites)
                Assert.IsNull(ManifestOf(window, favorite).Status, favorite);
            Assert.IsNull(FlowsOf(window).GitHubError);
            Assert.AreEqual(1, ManifestReads(github, "release/1"));
            Assert.AreEqual(1, ManifestReads(github, "release/2"));
            CollectionAssert.AreEquivalent(new[] { Failing, "heads:dotnet/y:refs/heads/main" },
                github.AutomatedRequests.Where(request => request.StartsWith("heads:", StringComparison.Ordinal)).ToArray());
            var requests = github.AutomatedRequests.Count;
            await IdleAsync(window);
            Assert.AreEqual((tokens, requests), (github.TokenRuns, github.AutomatedRequests.Count), "Nothing signs in or reads again.");
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AManifestReadOfAnEarlierLoadThatEndsBeforeANewerOneStartsIsKept() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        // What the newer load reads would show a behind, had it been read again.
        github.Manifests["main"] = ManifestContents(("https://github.com/dotnet/a", Commit('c')), ("https://github.com/dotnet/b", Commit('a')));
        github.Heads["dotnet/a:refs/heads/main"] = Commit('a');
        github.Heads["dotnet/b:refs/heads/main"] = Commit('a');
        var old = github.Hold("manifest:?ref=main");
        var opened = await OpenInsertions(IntoDotnet(("dotnet/a", "main"), ("dotnet/b", "main")), Favorites("dotnet/a"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(old.Reached.Task);
            await ShowAgain(opened, leave: false, null);
            // a's read of the earlier load ends while its share is still the content's.
            old.Answer.SetResult(Json(ManifestContents(("https://github.com/dotnet/a", Commit('a')))));
            await ManifestsShown(opened, "dotnet/a");
            Assert.AreEqual(CurrentText("main"), ManifestTexts(window, "dotnet/a").Single());
            AddFavorite(window, "dotnet/b");
            await ManifestsShown(opened, "dotnet/b");
            await IdleAsync(window);
            Assert.AreEqual(CurrentText("main"), ManifestTexts(window, "dotnet/a").Single(), "a isn't read again.");
            Assert.IsNull(ManifestOf(window, "dotnet/a").Status);
            Assert.AreEqual(CurrentText("main"), ManifestTexts(window, "dotnet/b").Single());
            Assert.AreEqual(2, ManifestReads(github, "main"), "b reads the newer load's manifest.");
            Assert.AreEqual(1, github.AutomatedRequests.Count(request => request == "heads:dotnet/a:refs/heads/main"));
            Assert.AreEqual(1, github.AutomatedRequests.Count(request => request == "heads:dotnet/b:refs/heads/main"));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AReadOfAnEarlierLoadNeitherAddsToNorShowsOverTheNewerLoadsManifests() => s_session.Dispatch(async Task<bool> () =>
    {
        // Each favorite flows into main, then release/10.0.
        var ado = IntoDotnet(("dotnet/a", "main"), ("dotnet/a", "release/10.0"), ("dotnet/b", "main"), ("dotnet/b", "release/10.0"));
        var github = new FakeCodeflow();
        github.Manifests["release/10.0"] = ManifestContents(("https://github.com/dotnet/a", Commit('a')), ("https://github.com/dotnet/b", Commit('a')));
        github.Heads["dotnet/a:refs/heads/main"] = Commit('a');
        github.Heads["dotnet/b:refs/heads/main"] = Commit('a');
        var old = github.Hold("manifest:?ref=main");
        var opened = await OpenInsertions(ado, Favorites("dotnet/a"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(old.Reached.Task);
            // The refresh fails, so the content and a's read carry on into the newer load.
            await ShowAgain(opened, leave: false, null);
            var newer = github.Hold("manifest:?ref=main");
            AddFavorite(window, "dotnet/b");
            await WaitForSignal(newer.Reached.Task);
            old.Answer.SetResult(Json(ManifestContents(("https://github.com/dotnet/a", Commit('b')), ("https://github.com/dotnet/b", Commit('b')))));
            await IdleAsync(window);
            newer.Answer.SetResult(Json(ManifestContents(("https://github.com/dotnet/a", Commit('a')), ("https://github.com/dotnet/b", Commit('a')))));
            await ManifestsShown(opened, "dotnet/a", "dotnet/b");
            string[] current = [CurrentText("main"), CurrentText("release/10.0")];
            CollectionAssert.AreEqual(current, ManifestTexts(window, "dotnet/a"), "a is read again in the newer load.");
            CollectionAssert.AreEqual(current, ManifestTexts(window, "dotnet/b"));
            Assert.AreEqual((2, 1), (ManifestReads(github, "main"), ManifestReads(github, "release/10.0")),
                "The earlier load's read starts nothing once a newer one shares the manifests.");
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AReadOfAnEarlierLoadThatSignsInLateStartsNoManifestReadOfItsOwn() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        github.Manifests["main"] = ManifestContents(("https://github.com/dotnet/a", Commit('a')), ("https://github.com/dotnet/b", Commit('a')));
        github.Heads["dotnet/a:refs/heads/main"] = Commit('a');
        github.Heads["dotnet/b:refs/heads/main"] = Commit('a');
        var signIn = github.HoldToken();
        var opened = await OpenInsertions(IntoDotnet(("dotnet/a", "main"), ("dotnet/b", "main")), Favorites("dotnet/a"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(signIn.Reached.Task);
            // a's read waits for the sign-in through a refresh that fails, so it signs in during the newer load.
            await ShowAgain(opened, leave: false, null);
            signIn.Answer.SetResult();
            await ManifestsShown(opened, "dotnet/a");
            Assert.AreEqual(CurrentText("main"), ManifestTexts(window, "dotnet/a").Single());
            AddFavorite(window, "dotnet/b");
            await ManifestsShown(opened, "dotnet/b");
            Assert.AreEqual(CurrentText("main"), ManifestTexts(window, "dotnet/b").Single());
            Assert.AreEqual(1, ManifestReads(github, "main"), "a is read in the newer load, whose read b shares.");
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AManifestReadStoppedWithItsContentIsReadAgainOnceShownAndNeverShowsLate() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1")]);
        var github = new FakeCodeflow();
        github.Manifests["main"] = ManifestContents(("https://github.com/dotnet/a", Commit('a')), ("https://github.com/dotnet/b", Commit('a')));
        github.Heads["dotnet/a:refs/heads/main"] = Commit('a');
        github.Heads["dotnet/b:refs/heads/main"] = Commit('a');
        var old = github.Hold("manifest:?ref=main");
        var opened = await OpenInsertions(IntoDotnet(("dotnet/a", "main"), ("dotnet/b", "main")), Favorites("dotnet/a"), height: 3000,
            github: github, notifications: api.Provider(Time));
        try
        {
            var window = opened.Window;
            await WaitForSignal(old.Reached.Task);
            await ShowAgain(opened, leave: true, Page(window, "Notifications"));
            await WaitForSignal(old.Canceled.Task);
            await ManifestsShown(opened, "dotnet/a");
            Assert.AreEqual(CurrentText("main"), ManifestTexts(window, "dotnet/a").Single());
            Assert.AreEqual(2, ManifestReads(github, "main"));

            old.Answer.SetResult(Json(ManifestContents(("https://github.com/dotnet/a", Commit('b')), ("https://github.com/dotnet/b", Commit('b')))));
            await IdleAsync(window);
            // A favorite added now uses what this visit read, not the stopped read's late answer.
            AddFavorite(window, "dotnet/b");
            await ManifestsShown(opened, "dotnet/b");
            Assert.AreEqual(CurrentText("main"), ManifestTexts(window, "dotnet/b").Single());
            Assert.AreEqual(CurrentText("main"), ManifestTexts(window, "dotnet/a").Single());
            Assert.AreEqual(2, ManifestReads(github, "main"));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);
}
