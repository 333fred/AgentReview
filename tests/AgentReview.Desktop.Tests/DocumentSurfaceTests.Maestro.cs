using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AgentReview.Core.AzureDevOps;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using FlowsGroup = AgentReview.Desktop.InsertionsProvider.FlowsGroup;
using FlowsHeader = AgentReview.Desktop.InsertionsProvider.FlowsHeader;
using FlowsRow = AgentReview.Desktop.InsertionsProvider.FlowsRow;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private const string Loading = "Loading Maestro flows...";
    private const string Refreshing = "Refreshing Maestro flows; showing earlier results.";

    /// <summary>A subscription as Maestro lists it, with fields the page doesn't read alongside those it does.</summary>
    private static string Sub(string source, string target, string channel, bool enabled = true, string? frequency = "everyDay",
        string? branch = "main")
    {
        var item = new JsonObject
        {
            ["id"] = Guid.NewGuid().ToString(),
            ["sourceRepository"] = source,
            ["targetRepository"] = target,
            ["channel"] = new JsonObject { ["id"] = 1, ["name"] = channel },
            ["enabled"] = enabled,
            ["sourceEnabled"] = false,
            ["excludedAssets"] = new JsonArray(),
        };
        if (branch is not null)
            item["targetBranch"] = branch;
        if (frequency is not null)
            item["policy"] = new JsonObject { ["batchable"] = false, ["updateFrequency"] = frequency };
        return item.ToJsonString();
    }

    private static string Dc(string repository, string channel, bool enabled = true, string? branch = "refs/heads/main") => new JsonObject
    {
        ["id"] = 1,
        ["repository"] = repository,
        ["branch"] = branch,
        ["channel"] = new JsonObject { ["id"] = 2, ["name"] = channel },
        ["enabled"] = enabled,
    }.ToJsonString();

    private static string JsonList(params string[] items) => $"[{string.Join(",", items)}]";

    private static Action<string> Favorites(params string[] repositories) => settings => File.WriteAllText(settings,
        new JsonObject { ["version"] = 1, ["excluded"] = new JsonArray(), ["favorites"] = new JsonArray([.. repositories.Select(r => (JsonNode)r)]) }.ToJsonString());

    private static object[] ListItems(ReviewWindow window) => [.. InsertionsContent(window)!.GetLogicalDescendants().OfType<ItemsControl>()
        .First(control => control is not ComboBox).ItemsSource!.Cast<object>()];

    private static FlowsHeader FlowsOf(ReviewWindow window) => ListItems(window).OfType<FlowsHeader>().Single();

    /// <summary>Each listed flow as favorite, direction, source and target, channel and state.</summary>
    private static string[] FlowTexts(ReviewWindow window) => [.. ListItems(window).OfType<FlowsRow>().Select(row =>
        $"{row.Repository}|{row.Direction}|{row.Flow.Subscription.Source}>{row.Flow.Subscription.Target}|{row.Flow.Subscription.Channel}|{row.Flow.State}")];

    private static ComboBox Repositories(ReviewWindow window) =>
        InsertionsContent(window)!.GetVisualDescendants().OfType<ComboBox>().Single();

    private static string[] Offered(ReviewWindow window) => [.. Repositories(window).Items.Cast<string>()];

    private static string[] SavedFavorites(InsertionsWindow opened) => [.. new InsertionProducts(opened.Settings).Load().Favorites];

    private static IInputElement? Focused(ReviewWindow window) => window.FocusManager?.GetFocusedElement();

    private static async Task FlowsSettled(ReviewWindow window) =>
        await WaitFor(() => InsertionsContent(window) is not null && FlowsOf(window).Status is not (Loading or Refreshing), window);

    private static HttpResponseMessage Status(HttpStatusCode status, string body = AdoSentinel, string mediaType = "application/json") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    [TestMethod]
    public Task FavoritesShowTheirIncomingAndOutgoingFlowsAsVsInsertionsResolvesThem() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs
        {
            Subscriptions = JsonList(
                Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/roslyn", ".NET Eng - Latest"),
                // An enabled validation mapping wins over a disabled exact one.
                Sub("https://github.com/dotnet/roslyn", "https://dev.azure.com/dnceng/internal/_git/dotnet-sdk", "VS Main"),
                // Only the validation channel maps, and it's disabled; the source's case and slash don't matter.
                Sub("https://github.com/Dotnet/Roslyn/", "https://github.com/dotnet/runtime", "Ch2", branch: null),
                Sub("https://github.com/dotnet/razor", "https://github.com/dotnet/roslyn", "Ch3", enabled: false),
                Sub("https://github.com/dotnet/fsharp", "https://github.com/dotnet/roslyn", "Ch4", frequency: null),
                Sub("https://github.com/dotnet/winforms", "https://github.com/dotnet/roslyn", "Ch5", frequency: "hourly"),
                Sub("https://github.com/dotnet/roslyn", "https://github.com/dotnet/roslyn", "Ch6", frequency: "None"),
                // The default channel joins on the source, never the target.
                Sub("https://github.com/dotnet/x", "https://github.com/dotnet/roslyn", "Ch7"),
                Sub($"https://bot:{AdoSentinel}@dev.azure.com/dnceng/internal/_git/dotnet-wpf", "https://github.com/dotnet/roslyn", "Ch8"),
                Sub("https://github.com/dotnet/a", "https://github.com/dotnet/b", "Other")),
            DefaultChannels = JsonList(
                Dc("https://github.com/dotnet/arcade", ".NET Eng - Latest"),
                Dc("https://github.com/dotnet/roslyn", "VS Main", enabled: false),
                Dc("https://github.com/dotnet/roslyn", "VS Main - Validation"),
                Dc("https://github.com/dotnet/roslyn", "Ch2 - Validation", enabled: false),
                Dc("https://github.com/dotnet/razor", "Ch3", enabled: false),
                Dc("https://github.com/dotnet/roslyn", "Ch7", enabled: false)),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 3000);
        try
        {
            await FlowsSettled(opened.Window);
            Assert.IsNull(FlowsOf(opened.Window).Status);
            CollectionAssert.AreEqual(new[]
            {
                "dotnet/roslyn|Incoming|dnceng/dotnet-wpf>dotnet/roslyn|Ch8|enabled",
                "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|.NET Eng - Latest|enabled",
                "dotnet/roslyn|Incoming|dotnet/fsharp>dotnet/roslyn|Ch4|frequency: none — effectively disabled",
                "dotnet/roslyn|Incoming|dotnet/razor>dotnet/roslyn|Ch3|disabled",
                "dotnet/roslyn|Incoming|dotnet/roslyn>dotnet/roslyn|Ch6|frequency: none — effectively disabled",
                "dotnet/roslyn|Incoming|dotnet/winforms>dotnet/roslyn|Ch5|enabled",
                "dotnet/roslyn|Incoming|dotnet/x>dotnet/roslyn|Ch7|enabled",
                "dotnet/roslyn|Outgoing|dotnet/roslyn>dnceng/dotnet-sdk|VS Main|enabled",
                "dotnet/roslyn|Outgoing|Dotnet/Roslyn>dotnet/runtime|Ch2|default channel disabled — effectively disabled",
            }, FlowTexts(opened.Window));
            CollectionAssert.AreEqual(new[] { "dnceng/dotnet-sdk", "dnceng/dotnet-wpf", "dotnet/a", "dotnet/arcade", "dotnet/b",
                "dotnet/fsharp", "dotnet/razor", "dotnet/runtime", "dotnet/winforms", "dotnet/x" }, Offered(opened.Window));

            var texts = ContentTexts(opened.Window);
            CollectionAssert.Contains(texts, "Outgoing: dotnet/roslyn → dnceng/dotnet-sdk (main)");
            // A repository flowing to itself is listed once, as incoming.
            Assert.AreEqual(1, texts.Count(text => text.EndsWith("dotnet/roslyn → dotnet/roslyn (main)", StringComparison.Ordinal)));
            CollectionAssert.Contains(texts, "Incoming: dotnet/roslyn → dotnet/roslyn (main)");
            CollectionAssert.Contains(texts, "Outgoing: Dotnet/Roslyn → dotnet/runtime");
            CollectionAssert.Contains(texts, "Channel: VS Main · frequency: everyDay · enabled");
            CollectionAssert.Contains(texts, "Channel: Ch5 · frequency: hourly · enabled");
            Assert.IsFalse(texts.Concat(Offered(opened.Window)).Any(text => text.Contains(AdoSentinel, StringComparison.Ordinal)));
            // Each read carried only Maestro's own token.
            Assert.IsTrue(ado.Bearers.Where(bearer => bearer.Host == "maestro.dot.net").All(bearer => bearer.Label.StartsWith("maestro-", StringComparison.Ordinal)));
            Assert.IsFalse(ado.Bearers.Where(bearer => bearer.Host != "maestro.dot.net").Any(bearer => bearer.Label.StartsWith("maestro-", StringComparison.Ordinal)));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("token")]
    [DataRow("response")]
    public Task TheInsertionListShowsWithoutWaitingForMaestro(string held) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs { Subscriptions = JsonList(Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/roslyn", "C")) };
        ado.Lists[s_inserter] = Roslyns(1, 2);
        var response = held == "response" ? ado.Hold("maestro:subscriptions") : null;
        TaskCompletionSource? token = null;
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"),
            prepareMaestro: maestro => token = held == "token" ? maestro.Next("x", gated: true) : null);
        try
        {
            // The page finished loading while Maestro is held, and the rows' checks load.
            Assert.IsTrue(opened.Page.CurrentLoad.IsCompleted);
            CollectionAssert.AreEqual(new[] { 1, 2 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());
            await WaitFor(() => Settled(ListRowOf(opened.Window, 1)), opened.Window);
            Assert.AreEqual(Loading, FlowsOf(opened.Window).Status);

            token?.SetResult();
            response?.Answer.SetResult(null);
            await FlowsSettled(opened.Window);
            CollectionAssert.AreEqual(new[] { "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|C|enabled" }, FlowTexts(opened.Window));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("signed out", AdoFailure.NotSignedIn)]
    [DataRow("cli", AdoFailure.CliFailed)]
    [DataRow("401", AdoFailure.Rejected)]
    [DataRow("403", AdoFailure.PermissionDenied)]
    [DataRow("500", AdoFailure.NetworkFailure)]
    [DataRow("302", AdoFailure.NotSignedIn)]
    [DataRow("html", AdoFailure.NotSignedIn)]
    [DataRow("continuation", AdoFailure.Partial)]
    [DataRow("link", AdoFailure.Partial)]
    [DataRow("object", AdoFailure.InvalidResponse)]
    [DataRow("nested", AdoFailure.InvalidResponse)]
    [DataRow("truncated", AdoFailure.InvalidResponse)]
    public Task AMaestroFailureShowsInItsSectionBesideTheLoadedList(string kind, AdoFailure failure) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs
        {
            Respond = key => key != "maestro:subscriptions" ? null : kind switch
            {
                "401" => Status(HttpStatusCode.Unauthorized),
                "403" => Status(HttpStatusCode.Forbidden),
                "500" => Status(HttpStatusCode.InternalServerError),
                "302" => new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri($"https://login.example/{AdoSentinel}") } },
                "html" => Status(HttpStatusCode.OK, $"<html>{AdoSentinel}</html>", "text/html"),
                "continuation" => WithHeader(Json("[]"), "x-ms-continuationtoken", AdoSentinel),
                "link" => WithHeader(Json("[]"), "Link", $"<https://maestro.dot.net/{AdoSentinel}>; rel=\"next\""),
                "object" => Json($$"""{"value":[],"note":"{{AdoSentinel}}"}"""),
                "nested" => Json($$"""{"value":[[{"note":"{{AdoSentinel}}"}]]}"""),
                "truncated" => Json($"[{{\"{AdoSentinel}\""),
                _ => null,
            },
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), prepareMaestro: maestro =>
        {
            if (kind is "signed out" or "cli")
                maestro.Next("x", error: new AdoFailureException(failure));
        });
        try
        {
            await FlowsSettled(opened.Window);
            Assert.IsNull(DiscoveryFailure(opened.Window));
            CollectionAssert.AreEqual(new[] { 1 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());
            Assert.AreEqual($"Couldn't load Maestro flows. {MaestroText.For(failure)}", FlowsOf(opened.Window).Status);
            Assert.IsTrue(FlowsOf(opened.Window).Failed);
            // Default channels are read only for subscriptions that were.
            Assert.AreEqual(0, ado.MaestroRequests.Count(key => key == "maestro:default-channels"));
            // The favorite stays listed and can still be removed.
            Assert.IsTrue(RowButton(opened.Window, "Remove favorite dotnet/roslyn")!.IsEnabled);
            Assert.IsFalse(ContentTexts(opened.Window).Any(text => text.Contains(AdoSentinel, StringComparison.Ordinal)));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    private static HttpResponseMessage WithHeader(HttpResponseMessage response, string name, string value)
    {
        response.Headers.TryAddWithoutValidation(name, value);
        return response;
    }

    [TestMethod]
    [DataRow("1")]
    [DataRow("""{"targetRepository":"r","channel":{"name":"c"},"enabled":true}""")]
    [DataRow("""{"sourceRepository":5,"targetRepository":"r","channel":{"name":"c"},"enabled":true}""")]
    [DataRow("""{"sourceRepository":"","targetRepository":"r","channel":{"name":"c"},"enabled":true}""")]
    [DataRow("""{"sourceRepository":"s","channel":{"name":"c"},"enabled":true}""")]
    [DataRow("""{"sourceRepository":"s","targetRepository":"r","channel":"c","enabled":true}""")]
    [DataRow("""{"sourceRepository":"s","targetRepository":"r","channel":{"id":1},"enabled":true}""")]
    [DataRow("""{"sourceRepository":"s","targetRepository":"r","channel":{"name":3},"enabled":true}""")]
    [DataRow("""{"sourceRepository":"s","targetRepository":"r","channel":{"name":"c"}}""")]
    [DataRow("""{"sourceRepository":"s","targetRepository":"r","channel":{"name":"c"},"enabled":"true"}""")]
    [DataRow("""{"sourceRepository":"s","targetRepository":"r","channel":{"name":"c"},"enabled":true,"targetBranch":3}""")]
    [DataRow("""{"sourceRepository":"s","targetRepository":"r","channel":{"name":"c"},"enabled":true,"policy":"everyDay"}""")]
    [DataRow("""{"sourceRepository":"s","targetRepository":"r","channel":{"name":"c"},"enabled":true,"policy":{"updateFrequency":3}}""")]
    public Task AMalformedSubscriptionFailsTheFlowsNotThePage(string item) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs { Subscriptions = JsonList(Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/roslyn", "C"), item) };
        ado.Lists[s_inserter] = Roslyns(1);
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"));
        try
        {
            await FlowsSettled(opened.Window);
            CollectionAssert.AreEqual(new[] { 1 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());
            Assert.AreEqual($"Couldn't load Maestro flows. {MaestroText.For(AdoFailure.InvalidResponse)}", FlowsOf(opened.Window).Status);
            Assert.IsEmpty(FlowTexts(opened.Window));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("500")]
    [DataRow("""{"channel":{"name":"C"},"enabled":false}""")]
    [DataRow("""{"repository":"https://github.com/dotnet/arcade","enabled":false}""")]
    [DataRow("""{"repository":"https://github.com/dotnet/arcade","channel":{"name":"C"}}""")]
    public Task DefaultChannelsThatCantBeReadLeaveEnabledFlowsUnknown(string failing) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs
        {
            Subscriptions = JsonList(Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/roslyn", "C"),
                Sub("https://github.com/dotnet/razor", "https://github.com/dotnet/roslyn", "D", enabled: false)),
            DefaultChannels = failing == "500" ? "[]" : JsonList(Dc("https://github.com/dotnet/arcade", "C"), failing),
            Respond = key => failing == "500" && key == "maestro:default-channels" ? Status(HttpStatusCode.InternalServerError) : null,
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"));
        try
        {
            await FlowsSettled(opened.Window);
            var flows = FlowsOf(opened.Window);
            Assert.IsNull(flows.Status);
            Assert.AreEqual(MaestroText.For(failing == "500" ? AdoFailure.NetworkFailure : AdoFailure.InvalidResponse), flows.ChannelsError);
            CollectionAssert.AreEqual(new[]
            {
                "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|C|enabled state unknown",
                "dotnet/roslyn|Incoming|dotnet/razor>dotnet/roslyn|D|disabled",
            }, FlowTexts(opened.Window));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(HttpStatusCode.Forbidden, AdoFailure.PermissionDenied)]
    [DataRow(HttpStatusCode.ServiceUnavailable, AdoFailure.NetworkFailure)]
    public Task AFailedInsertionListStillShowsTheFlows(HttpStatusCode status, AdoFailure failure) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs
        {
            Subscriptions = JsonList(Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/roslyn", "C")),
            Respond = key => key.StartsWith("list:", StringComparison.Ordinal) ? new HttpResponseMessage(status) : null,
        };
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"));
        try
        {
            await FlowsSettled(opened.Window);
            Assert.IsNull(DiscoveryFailure(opened.Window));
            CollectionAssert.Contains(ContentTexts(opened.Window), $"Couldn't load VS insertions. {AzureDevOpsText.For(failure)}");
            CollectionAssert.AreEqual(new[] { "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|C|enabled" }, FlowTexts(opened.Window));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task FlowsNeverMixSubscriptionsWithAnotherReadsDefaultChannels() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs
        {
            Subscriptions = JsonList(Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/roslyn", "C")),
            DefaultChannels = JsonList(Dc("https://github.com/dotnet/arcade", "C", enabled: false)),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"));
        try
        {
            await FlowsSettled(opened.Window);
            CollectionAssert.AreEqual(new[] { "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|C|default channel disabled — effectively disabled" },
                FlowTexts(opened.Window));

            // The subscriptions read again, but not the default channels: the earlier mapping isn't reused.
            ado.Respond = key => key == "maestro:default-channels" ? Status(HttpStatusCode.InternalServerError) : null;
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            await FlowsSettled(opened.Window);
            CollectionAssert.AreEqual(new[] { "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|C|enabled state unknown" }, FlowTexts(opened.Window));

            // Now the subscriptions can't be read; the last read is shown whole, not joined with channels read since.
            ado.Respond = key => key == "maestro:subscriptions" ? Status(HttpStatusCode.InternalServerError) : null;
            var channelReads = ado.MaestroRequests.Count(key => key == "maestro:default-channels");
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            await FlowsSettled(opened.Window);
            Assert.AreEqual($"Couldn't refresh Maestro flows; showing earlier results. {MaestroText.For(AdoFailure.NetworkFailure)}",
                FlowsOf(opened.Window).Status);
            CollectionAssert.AreEqual(new[] { "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|C|enabled state unknown" }, FlowTexts(opened.Window));
            Assert.AreEqual(channelReads, ado.MaestroRequests.Count(key => key == "maestro:default-channels"));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("other")]
    [DataRow("unknown")]
    public Task AMaestroTokenForAnotherOrNoKnownAccountReadsNothing(string account) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs { Subscriptions = JsonList(Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/roslyn", "C")) };
        ado.Lists[s_inserter] = Roslyns(1);
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"),
            prepareMaestro: maestro => maestro.Next(account == "other" ? "y" : null));
        try
        {
            if (account == "other")
            {
                // Like a row that finds the account changed, the page is dropped and loads again, which discards it.
                await WaitFor(() => ShownInsertions(opened.Window) is null, opened.Window);
                await opened.Page.CurrentLoad;
                await IdleAsync(opened.Window);
                Assert.AreEqual(Couldnt(AzureDevOpsText.AccountChanged), DiscoveryFailure(opened.Window));
                Assert.IsNull(InsertionsContent(opened.Window));
            }
            else
            {
                await FlowsSettled(opened.Window);
                Assert.AreEqual($"Couldn't load Maestro flows. {MaestroText.UnknownAccount}", FlowsOf(opened.Window).Status);
                CollectionAssert.AreEqual(new[] { 1 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());
            }
            Assert.IsEmpty(ado.MaestroRequests);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AnAzureDevOpsTokenWithNoKnownAccountReadsNothingFromEither() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs();
        ado.Lists[s_inserter] = Roslyns(1);
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"));
        try
        {
            await FlowsSettled(opened.Window);
            var requested = ado.Requests.Count;
            var maestroTokens = opened.Maestro.Count;
            var maestroRequests = ado.MaestroRequests.Count;
            opened.Tokens.Next(null);
            await RefreshInsertions(opened);
            Assert.AreEqual(Stale(AzureDevOpsText.For(AdoFailure.InvalidResponse)), DiscoveryFailure(opened.Window));
            Assert.AreEqual(requested, ado.Requests.Count);
            Assert.AreEqual(maestroTokens, opened.Maestro.Count);
            Assert.AreEqual(maestroRequests, ado.MaestroRequests.Count);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    private static string Arcade(string channel = "C") => Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/roslyn", channel);

    private static void AddFavorite(ReviewWindow window, string repository)
    {
        Repositories(window).SelectedItem = repository;
        ClickRow(window, "Add favorite repository");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task FlowsAnEarlierLoadReadsLateNeverReplaceANewerLoads(bool oldAnswersFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs { Subscriptions = JsonList(Arcade("Old")) };
        ado.Lists[s_inserter] = Roslyns(1);
        var old = ado.Hold("maestro:subscriptions");
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"));
        try
        {
            await old.Reached.Task;
            var earlier = InsertionsContent(opened.Window);
            ado.Subscriptions = JsonList(Arcade("New"));
            var list = ado.Hold(ListKey(s_inserter, 0));
            opened.Tokens.Next("x");
            ClickNamed(opened.Window, "DiscoveryRefresh");
            await list.Reached.Task;
            if (oldAnswersFirst)
            {
                // The earlier content is still on screen while the list refreshes, so what it reads shows there.
                old.Answer.SetResult(Status(HttpStatusCode.OK, JsonList(Arcade("Old"))));
                await old.Answered.Task;
                await FlowsSettled(opened.Window);
                CollectionAssert.AreEqual(new[] { "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|Old|enabled" }, FlowTexts(opened.Window));
            }
            list.Answer.SetResult(null);
            await opened.Page.CurrentLoad;
            await IdleAsync(opened.Window);
            Assert.AreNotSame(earlier, InsertionsContent(opened.Window));
            await FlowsSettled(opened.Window);
            CollectionAssert.AreEqual(new[] { "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|New|enabled" }, FlowTexts(opened.Window));
            if (!oldAnswersFirst)
            {
                // Replacing the content cancelled its read, and its late answer changes nothing.
                Assert.IsTrue(old.Token.IsCancellationRequested);
                old.Answer.SetResult(Status(HttpStatusCode.OK, JsonList(Arcade("Old"))));
                await old.Answered.Task;
                await DrainAsync();
                await IdleAsync(opened.Window);
                CollectionAssert.AreEqual(new[] { "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|New|enabled" }, FlowTexts(opened.Window));
            }
            Assert.IsNull(FlowsOf(opened.Window).Status);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("token released after the switch")]
    [DataRow("token finds the switch")]
    [DataRow("response after the next account shows")]
    public Task FlowsReadForAnEarlierAccountNeverShowForTheNextOne(string order) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs { Subscriptions = JsonList(Arcade("Old")) };
        ado.Lists[s_inserter] = Roslyns(1);
        ado.Lists[s_otherInserter] = Roslyns(1);
        TaskCompletionSource? gate = null;
        var held = order.StartsWith("response", StringComparison.Ordinal) ? ado.Hold("maestro:subscriptions") : null;
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), prepareMaestro: maestro =>
            gate = held is null ? maestro.Next(order == "token finds the switch" ? "y" : "x", gated: true) : null);
        try
        {
            if (held is not null)
                await held.Reached.Task;
            Assert.AreEqual(Loading, FlowsOf(opened.Window).Status);
            if (order == "token finds the switch")
            {
                // Maestro's token is for the account Azure CLI switched to, so the page is dropped without a refresh.
                gate!.SetResult();
                await WaitFor(() => InsertionsContent(opened.Window) is null, opened.Window);
                await opened.Page.CurrentLoad;
                await IdleAsync(opened.Window);
                Assert.AreEqual(Couldnt(AzureDevOpsText.AccountChanged), DiscoveryFailure(opened.Window));
            }
            else
            {
                opened.Tokens.Next("y");
                await RefreshInsertions(opened);
                Assert.AreEqual(Couldnt(AzureDevOpsText.AccountChanged), DiscoveryFailure(opened.Window));
                Assert.IsNull(InsertionsContent(opened.Window));
                if (gate is not null)
                {
                    gate.SetResult();
                    await DrainAsync();
                    await IdleAsync(opened.Window);
                }
            }
            Assert.IsEmpty(ado.MaestroRequests.Where(key => key == "maestro:default-channels"));

            ado.Subscriptions = JsonList(Arcade("New"));
            opened.Tokens.Next("y");
            await RefreshInsertions(opened);
            await FlowsSettled(opened.Window);
            CollectionAssert.AreEqual(new[] { "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|New|enabled" }, FlowTexts(opened.Window));
            if (held is not null)
            {
                Assert.IsTrue(held.Token.IsCancellationRequested);
                held.Answer.SetResult(Status(HttpStatusCode.OK, JsonList(Arcade("Old"))));
                await held.Answered.Task;
                await DrainAsync();
                await IdleAsync(opened.Window);
                CollectionAssert.AreEqual(new[] { "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|New|enabled" }, FlowTexts(opened.Window));
            }
            Assert.IsNull(FlowsOf(opened.Window).Status);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task FavoritesChosenWhileAReadIsHeldApplyToWhatItReads() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs
        {
            Subscriptions = JsonList(Arcade(), Sub("https://github.com/dotnet/razor", "https://github.com/dotnet/runtime", "R")),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var opened = await OpenInsertions(ado, settings => File.WriteAllText(settings,
            """{"version":1,"excluded":["Razor"],"favorites":["dotnet/roslyn"]}"""));
        try
        {
            await FlowsSettled(opened.Window);
            // The list is held after this load read the file; a favorite chosen meanwhile is newer than what it read.
            var list = ado.Hold(ListKey(s_inserter, 0));
            opened.Tokens.Next("x");
            ClickNamed(opened.Window, "DiscoveryRefresh");
            await list.Reached.Task;
            AddFavorite(opened.Window, "dotnet/razor");
            await IdleAsync(opened.Window);
            var subscriptions = ado.Hold("maestro:subscriptions");
            list.Answer.SetResult(null);
            await opened.Page.CurrentLoad;
            await IdleAsync(opened.Window);
            await subscriptions.Reached.Task;

            // While the new content's read is held, it starts from both favorites and the earlier flows.
            Assert.AreEqual(Refreshing, FlowsOf(opened.Window).Status);
            CollectionAssert.AreEqual(new[]
            {
                "dotnet/razor|Outgoing|dotnet/razor>dotnet/runtime|R|enabled",
                "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|C|enabled",
            }, FlowTexts(opened.Window));
            ClickRow(opened.Window, "Remove favorite dotnet/roslyn");
            await IdleAsync(opened.Window);
            subscriptions.Answer.SetResult(null);
            await FlowsSettled(opened.Window);

            CollectionAssert.AreEqual(new[] { "dotnet/razor|Outgoing|dotnet/razor>dotnet/runtime|R|enabled" }, FlowTexts(opened.Window));
            var saved = new InsertionProducts(opened.Settings).Load();
            CollectionAssert.AreEqual(new[] { "Razor" }, saved.Excluded.ToArray());
            CollectionAssert.AreEqual(new[] { "dotnet/razor" }, saved.Favorites.ToArray());
            Assert.IsFalse(ProductBox(opened.Window, "Razor").IsChecked);

            // The page loads again from the file it saved, not from the choice this content held.
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            await FlowsSettled(opened.Window);
            CollectionAssert.AreEqual(new[] { "dotnet/razor|Outgoing|dotnet/razor>dotnet/runtime|R|enabled" }, FlowTexts(opened.Window));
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
    public Task AProductChoiceMadeAfterAFavoriteKeepsBoth(bool favoriteFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs { Subscriptions = JsonList(Arcade()) };
        ado.Lists[s_inserter] = [Pr(1, s_inserter, Roslyn(1)), Pr(2, s_inserter, "Razor 'main/1.3' Insertion into main")];
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"));
        try
        {
            await FlowsSettled(opened.Window);
            // A refresh read the file before the choice on screen saved; the content it brings starts from what was saved.
            var list = ado.Hold(ListKey(s_inserter, 0));
            opened.Tokens.Next("x");
            ClickNamed(opened.Window, "DiscoveryRefresh");
            await list.Reached.Task;
            if (favoriteFirst)
                AddFavorite(opened.Window, "dotnet/arcade");
            else
                ProductBox(opened.Window, "Razor").IsChecked = false;
            await IdleAsync(opened.Window);
            list.Answer.SetResult(null);
            await opened.Page.CurrentLoad;
            await IdleAsync(opened.Window);
            await FlowsSettled(opened.Window);
            if (favoriteFirst)
                ProductBox(opened.Window, "Razor").IsChecked = false;
            else
                AddFavorite(opened.Window, "dotnet/arcade");
            await IdleAsync(opened.Window);

            var saved = new InsertionProducts(opened.Settings).Load();
            CollectionAssert.AreEqual(new[] { "Razor" }, saved.Excluded.ToArray());
            CollectionAssert.AreEquivalent(new[] { "dotnet/roslyn", "dotnet/arcade" }, saved.Favorites.ToArray());
            CollectionAssert.AreEqual(new[] { 1 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());
            CollectionAssert.AreEqual(new[]
            {
                "dotnet/arcade|Outgoing|dotnet/arcade>dotnet/roslyn|C|enabled",
                "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|C|enabled",
            }, FlowTexts(opened.Window));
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
    public Task FavoritesThatCantBeSavedStillApplyAndLeaveTheFile(string scenario) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs { Subscriptions = JsonList(Arcade()) };
        ado.Lists[s_inserter] = Roslyns(1);
        var bytes = scenario == "unreadable"
            ? """{"version":1,"excluded":[],"favorites":"dotnet/roslyn"}"""u8.ToArray()
            : """{"version":1,"excluded":["Razor"],"favorites":["dotnet/roslyn"]}"""u8.ToArray();
        var opened = await OpenInsertions(ado, settings => File.WriteAllBytes(settings, bytes));
        try
        {
            await FlowsSettled(opened.Window);
            Assert.AreEqual(scenario == "unreadable",
                ContentTexts(opened.Window).Contains($"Couldn't read the product choices in {opened.Settings} when this page loaded."));
            if (scenario == "read-only")
                DenySettingsWrites(opened.Settings);
            // An unreadable file's favorites aren't known, so none show, and the file is never replaced by a guess.
            Assert.AreEqual(scenario == "unreadable", FlowTexts(opened.Window).Length == 0);
            AddFavorite(opened.Window, "dotnet/arcade");
            await IdleAsync(opened.Window);
            CollectionAssert.Contains(ContentTexts(opened.Window), $"Couldn't save the product choices to {opened.Settings}.");
            // The favorite still applies on this content, and can be removed again.
            CollectionAssert.Contains(FlowTexts(opened.Window), "dotnet/arcade|Outgoing|dotnet/arcade>dotnet/roslyn|C|enabled");
            ClickRow(opened.Window, "Remove favorite dotnet/arcade");
            await IdleAsync(opened.Window);
            Assert.IsFalse(FlowTexts(opened.Window).Any(text => text.StartsWith("dotnet/arcade|", StringComparison.Ordinal)));
            Assert.IsNull(RowButton(opened.Window, "Remove favorite dotnet/arcade"));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(opened.Settings));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
            AllowSettingsWrites(opened.Settings);
        }
    }, TestContext.CancellationToken);

    /// <summary>
    /// Refreshes the page and holds the new content's subscriptions read, so it shows the earlier flows while it reads.
    /// </summary>
    private static async Task<VsHold> RefreshHoldingFlows(InsertionsWindow opened)
    {
        var held = opened.Ado.Hold("maestro:subscriptions");
        opened.Tokens.Next("x");
        await RefreshInsertions(opened);
        await held.Reached.Task;
        Assert.AreEqual(Refreshing, FlowsOf(opened.Window).Status);
        return held;
    }

    private static async Task Answer(InsertionsWindow opened, VsHold held, string subscriptions)
    {
        held.Answer.SetResult(Status(HttpStatusCode.OK, subscriptions));
        await FlowsSettled(opened.Window);
    }

    [TestMethod]
    public Task ARefreshThatChangesManyRepositoriesKeepsTheControlsAndTheChoice() => s_session.Dispatch(async Task<bool> () =>
    {
        static string Roslyn(string source) => Sub($"https://github.com/{source}", "https://github.com/dotnet/roslyn", "C");
        var ado = new FakeVs
        {
            Subscriptions = JsonList([Arcade(), Roslyn("dotnet/Fsharp"), Roslyn("dotnet/gone"), Roslyn("dotnet/m"), Roslyn("dotnet/razor"),
                Roslyn("dotnet/x")]),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn", "DotNet/Razor"));
        try
        {
            await FlowsSettled(opened.Window);
            CollectionAssert.AreEqual(new[] { "dotnet/arcade", "dotnet/Fsharp", "dotnet/gone", "dotnet/m", "dotnet/x" }, Offered(opened.Window));
            var held = await RefreshHoldingFlows(opened);
            var content = InsertionsContent(opened.Window);
            var choices = Repositories(opened.Window);
            choices.SelectedItem = "dotnet/x";
            var removeRazor = RowButton(opened.Window, "Remove favorite DotNet/Razor")!;
            var removeRoslyn = RowButton(opened.Window, "Remove favorite dotnet/roslyn")!;
            removeRazor.Focus(NavigationMethod.Tab);
            await IdleAsync(opened.Window);
            var changes = 0;
            choices.SelectionChanged += (_, _) => changes++;

            // Repositories arrive before the first, between two others and after the last, one goes, and one changes only
            // its case, all in one read.
            await Answer(opened, held, JsonList([Roslyn("dotnet/zzz"), Roslyn("dotnet/n2"), Arcade(), Roslyn("dotnet/fsharp"),
                Roslyn("dotnet/m"), Roslyn("dotnet/n1"), Roslyn("dotnet/razor"), Roslyn("dotnet/x"), Roslyn("dotnet/aaa")]));
            Assert.AreSame(content, InsertionsContent(opened.Window));
            Assert.AreSame(choices, Repositories(opened.Window));
            CollectionAssert.AreEqual(new[] { "dotnet/aaa", "dotnet/arcade", "dotnet/fsharp", "dotnet/m", "dotnet/n1", "dotnet/n2", "dotnet/x", "dotnet/zzz" },
                Offered(opened.Window));
            Assert.AreEqual("dotnet/x", choices.SelectedItem);
            Assert.AreEqual(0, changes);
            Assert.IsTrue(RowButton(opened.Window, "Add favorite repository")!.IsEnabled);
            Assert.AreSame(removeRazor, RowButton(opened.Window, "Remove favorite DotNet/Razor"));
            Assert.AreSame(removeRoslyn, RowButton(opened.Window, "Remove favorite dotnet/roslyn"));
            Assert.AreSame(removeRazor, Focused(opened.Window));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task FavoriteControlsKeepFocusAndSelectionByRepository() => s_session.Dispatch(async Task<bool> () =>
    {
        string[] earlier = [Arcade(), Sub("https://github.com/dotnet/razor", "https://github.com/dotnet/x", "R"),
            Sub("https://github.com/dotnet/fsharp", "https://github.com/dotnet/y", "F")];
        var ado = new FakeVs { Subscriptions = JsonList(earlier) };
        ado.Lists[s_inserter] = Roslyns(1);
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"));
        try
        {
            await FlowsSettled(opened.Window);
            var held = await RefreshHoldingFlows(opened);
            var choices = Repositories(opened.Window);
            choices.SelectedItem = "dotnet/x";
            choices.Focus(NavigationMethod.Tab);

            // A repository read later that sorts first doesn't move the selection to whatever is now at its place.
            await Answer(opened, held, JsonList([.. earlier, Sub("https://github.com/dotnet/a", "https://github.com/dotnet/arcade", "A")]));
            Assert.AreSame(choices, Repositories(opened.Window));
            Assert.AreEqual("dotnet/a", Offered(opened.Window)[0]);
            Assert.AreEqual("dotnet/x", choices.SelectedItem);
            Assert.IsTrue(RowButton(opened.Window, "Add favorite repository")!.IsEnabled);
            Assert.AreSame(choices, Focused(opened.Window));

            // Add takes the repository out of the choices, so focus goes back to them.
            ClickRow(opened.Window, "Add favorite repository");
            await IdleAsync(opened.Window);
            CollectionAssert.DoesNotContain(Offered(opened.Window), "dotnet/x");
            Assert.IsNull(choices.SelectedItem);
            Assert.IsFalse(RowButton(opened.Window, "Add favorite repository")!.IsEnabled);
            Assert.AreSame(choices, Focused(opened.Window));
            AddFavorite(opened.Window, "dotnet/arcade");
            AddFavorite(opened.Window, "dotnet/y");
            await IdleAsync(opened.Window);
            CollectionAssert.AreEqual(new[] { "dotnet/arcade", "dotnet/roslyn", "dotnet/x", "dotnet/y" }, SavedFavorites(opened).Order(StringComparer.Ordinal).ToArray());

            // A focused Remove is the same control once the flows it shows are read again.
            held = await RefreshHoldingFlows(opened);
            var removeX = RowButton(opened.Window, "Remove favorite dotnet/x")!;
            removeX.Focus(NavigationMethod.Tab);
            await Answer(opened, held, JsonList(earlier));
            Assert.AreSame(removeX, RowButton(opened.Window, "Remove favorite dotnet/x"));
            Assert.AreSame(removeX, Focused(opened.Window));

            // Removing moves focus to the next favorite's Remove, then the previous one, then the choices.
            ClickRow(opened.Window, "Remove favorite dotnet/x");
            await IdleAsync(opened.Window);
            Assert.AreSame(RowButton(opened.Window, "Remove favorite dotnet/y"), Focused(opened.Window));
            ClickRow(opened.Window, "Remove favorite dotnet/y");
            await IdleAsync(opened.Window);
            Assert.AreSame(RowButton(opened.Window, "Remove favorite dotnet/roslyn"), Focused(opened.Window));
            ClickRow(opened.Window, "Remove favorite dotnet/roslyn");
            ClickRow(opened.Window, "Remove favorite dotnet/arcade");
            await IdleAsync(opened.Window);
            Assert.AreSame(Repositories(opened.Window), Focused(opened.Window));
            Assert.IsEmpty(SavedFavorites(opened));
            // Removed favorites are offered again.
            CollectionAssert.IsSubsetOf(new[] { "dotnet/arcade", "dotnet/roslyn", "dotnet/x", "dotnet/y" }, Offered(opened.Window));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task FavoritesStayRemovableWhenFlowsCantBeReadOrNoLongerNameThem() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs { Subscriptions = JsonList(Arcade(), Sub("https://github.com/dotnet/razor", "https://github.com/dotnet/x", "R")) };
        ado.Lists[s_inserter] = Roslyns(1);
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn", "dotnet/gone"));
        try
        {
            await FlowsSettled(opened.Window);
            var held = await RefreshHoldingFlows(opened);
            var choices = Repositories(opened.Window);
            choices.SelectedItem = "dotnet/razor";

            // The selected repository is no longer named, so nothing is selected and Add is off.
            await Answer(opened, held, JsonList(Arcade()));
            CollectionAssert.DoesNotContain(Offered(opened.Window), "dotnet/razor");
            Assert.IsNull(choices.SelectedItem);
            Assert.IsFalse(RowButton(opened.Window, "Add favorite repository")!.IsEnabled);

            // A favorite no subscription names still shows, with nothing listed for it, and can be removed.
            Assert.IsNotNull(RowButton(opened.Window, "Remove favorite dotnet/gone"));
            ClickRow(opened.Window, "Remove favorite dotnet/gone");
            await IdleAsync(opened.Window);
            CollectionAssert.AreEqual(new[] { "dotnet/roslyn" }, SavedFavorites(opened));

            // With no flows read at all, favorites can still be removed.
            ado.Respond = key => key == "maestro:subscriptions" ? Status(HttpStatusCode.Forbidden) : null;
            var fresh = await OpenInsertions(ado, Favorites("dotnet/roslyn"));
            try
            {
                await FlowsSettled(fresh.Window);
                Assert.AreEqual($"Couldn't load Maestro flows. {MaestroText.For(AdoFailure.PermissionDenied)}", FlowsOf(fresh.Window).Status);
                Assert.IsEmpty(Offered(fresh.Window));
                ClickRow(fresh.Window, "Remove favorite dotnet/roslyn");
                await IdleAsync(fresh.Window);
                Assert.IsEmpty(SavedFavorites(fresh));
                Assert.AreSame(Repositories(fresh.Window), Focused(fresh.Window));
            }
            finally
            {
                await CloseAsync(fresh.Window);
            }
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    /// <summary>The sentinel in mixed case, as Uri lowercases a host it lands in.</summary>
    private const string MixedSentinel = "SeNtInEl-143-D7b0";

    /// <summary>Checks the sentinel shows nowhere on the content, its choices and names, or in the saved choices, in any case.</summary>
    private static void AssertNoSentinel(InsertionsWindow opened)
    {
        string[] shown = [.. ContentTexts(opened.Window), .. Offered(opened.Window), .. FlowTexts(opened.Window),
            .. InsertionsContent(opened.Window)!.GetVisualDescendants().OfType<Control>().Select(AutomationProperties.GetName).OfType<string>()];
        Assert.IsFalse(shown.Any(text => text.Contains(AdoSentinel, StringComparison.OrdinalIgnoreCase)));
        Assert.IsFalse(File.Exists(opened.Settings) && File.ReadAllText(opened.Settings).Contains(AdoSentinel, StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    // Credentials, queries and fragments are dropped from a URL that is otherwise well-formed.
    [DataRow("https://bot:SECRET@github.com/dotnet/m", "dotnet/m", "https://github.com/dotnet/m")]
    [DataRow("https://github.com/dotnet/m?token=SECRET", "dotnet/m", "https://github.com/dotnet/m")]
    [DataRow("https://github.com/dotnet/m#SECRET", "dotnet/m", "https://github.com/dotnet/m")]
    [DataRow("https://bot:SECRET@github.com/dotnet/m?x=SECRET", "dotnet/m", "https://github.com/dotnet/m")]
    [DataRow("https://bot:SECRET@dev.azure.com/dnceng/internal/_git/m?y=SECRET", "dnceng/m", "https://dev.azure.com/dnceng/internal/_git/m")]
    [DataRow("https://bot:SECRET@gitlab.example.com/a/b?x=SECRET", "https://gitlab.example.com/a/b", "https://gitlab.example.com/a/b")]
    // An escaped '@' can't end credentials, so one in a dropped query or fragment, or in the credentials themselves, is kept.
    [DataRow("https://github.com/dotnet/m?x=a%40SECRET", "dotnet/m", "https://github.com/dotnet/m")]
    [DataRow("https://github.com/dotnet/m#a%40SECRET", "dotnet/m", "https://github.com/dotnet/m")]
    [DataRow("https://bot%40SECRET:pw@github.com/dotnet/m", "dotnet/m", "https://github.com/dotnet/m")]
    // A mapping written with credentials joins the subscription written without them.
    [DataRow("https://github.com/dotnet/m", "dotnet/m", "https://bot:SECRET@github.com/dotnet/m?x=SECRET")]
    // Other hosts, ports and plain names are kept as vs-insertions shows them.
    [DataRow("https://dnceng.visualstudio.com/internal/_git/x", "https://dnceng.visualstudio.com/internal/_git/x", "https://dnceng.visualstudio.com/internal/_git/x")]
    [DataRow("https://gitlab.example.com/a/b", "https://gitlab.example.com/a/b", "https://gitlab.example.com/a/b")]
    [DataRow("https://host:8443/a/b", "https://host:8443/a/b", "https://host:8443/a/b")]
    [DataRow("dotnet-foo", "dotnet-foo", "dotnet-foo")]
    [DataRow("org/repo", "org/repo", "org/repo")]
    [DataRow("https://github.com/Dotnet/M/", "Dotnet/M", "https://github.com/dotnet/m")]
    public Task RepositoriesAreShownJoinedAndSavedByOneCleanName(string url, string name, string mapping) => s_session.Dispatch(async Task<bool> () =>
    {
        var repository = url.Replace("SECRET", MixedSentinel, StringComparison.Ordinal);
        var ado = new FakeVs
        {
            Subscriptions = JsonList(Sub(repository, "https://github.com/dotnet/roslyn", "C"), Sub("https://github.com/dotnet/roslyn", repository, "D")),
            DefaultChannels = JsonList(Dc(mapping.Replace("SECRET", MixedSentinel, StringComparison.Ordinal), "C", enabled: false)),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 2000);
        try
        {
            await FlowsSettled(opened.Window);
            const string Disabled = "default channel disabled — effectively disabled";
            CollectionAssert.Contains(FlowTexts(opened.Window), $"dotnet/roslyn|Incoming|{name}>dotnet/roslyn|C|{Disabled}");
            CollectionAssert.Contains(FlowTexts(opened.Window), $"dotnet/roslyn|Outgoing|dotnet/roslyn>{name}|D|enabled");
            CollectionAssert.AreEqual(new[] { name }, Offered(opened.Window));

            // The name chosen is the one saved, and its group joins the same mapping.
            AddFavorite(opened.Window, name);
            await IdleAsync(opened.Window);
            CollectionAssert.AreEquivalent(new[] { "dotnet/roslyn", name }, SavedFavorites(opened));
            CollectionAssert.Contains(FlowTexts(opened.Window), $"{name}|Outgoing|{name}>dotnet/roslyn|C|{Disabled}");
            AssertNoSentinel(opened);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    // A malformed credential's remainder can land in the path after a host and port, so an '@' there, escaped or not, is refused.
    [DataRow("https://bot:1234/SECRET@github.com/dotnet/m")]
    [DataRow("https://SECRET/x@github.com/dotnet/m")]
    [DataRow("https://SECRET/x%40github.com/dotnet/m")]
    [DataRow("https://bot:1234/SECRET%40github.com/dotnet/m")]
    [DataRow("https://bot:1234/x%40SECRET.example.com/m")]
    [DataRow("https://bot:1234/x@SECRET.example.com/m")]
    // A credential holding '#' or '?' leaves its user name parsed as the host, and its '@' in the fragment or query.
    [DataRow("https://SECRET:1234#pw@github.com/dotnet/m")]
    [DataRow("https://SECRET:1234?pw@github.com/dotnet/m")]
    [DataRow("https://SECRET#pw@github.com/dotnet/m")]
    [DataRow("https://SECRET?pw@github.com/dotnet/m")]
    [DataRow("https://SECRET.example.com/a/b?x=a@b")]
    [DataRow("https://bot:pw@SECRET.example.com/a/b?x=a@b")]
    [DataRow("https://bot:SECRET@@github.com/dotnet/m")]
    [DataRow("https://bot@SECRET@github.com/dotnet/m")]
    [DataRow("https://bot:SECRET/x@github.com/dotnet/m")]
    [DataRow("https://SECRET@github.com:notaport/dotnet/m")]
    [DataRow("https://bot:SECRET@[bad/dotnet/m")]
    [DataRow("https://github.com\\SECRET@evil/dotnet/m")]
    [DataRow("https://bot:SECRET@github.com/dotnet/ m")]
    [DataRow("bot:SECRET@github.com:dotnet/m")]
    [DataRow("SECRET@host")]
    [DataRow("user:SECRET")]
    // A plain name with ':' is refused too, though it may be harmless.
    [DataRow("org:repo")]
    public Task AmbiguousOrMalformedRepositoriesFailTheirSectionWithoutShowingThem(string url) => s_session.Dispatch(async Task<bool> () =>
    {
        var repository = url.Replace("SECRET", MixedSentinel, StringComparison.Ordinal);
        string[][] subscriptions = [[Sub(repository, "https://github.com/dotnet/roslyn", "C")], [Sub("https://github.com/dotnet/roslyn", repository, "C")]];
        foreach (var subscription in subscriptions)
        {
            var ado = new FakeVs { Subscriptions = JsonList([.. subscription, Arcade()]) };
            ado.Lists[s_inserter] = Roslyns(1);
            var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"));
            try
            {
                await FlowsSettled(opened.Window);
                Assert.AreEqual($"Couldn't load Maestro flows. {MaestroText.For(AdoFailure.InvalidResponse)}", FlowsOf(opened.Window).Status);
                Assert.IsEmpty(FlowTexts(opened.Window));
                CollectionAssert.AreEqual(new[] { 1 }, ListRows(opened.Window).Select(row => row.Row.Id).ToArray());
                AssertNoSentinel(opened);
                ClickRow(opened.Window, "Remove favorite dotnet/roslyn");
                await IdleAsync(opened.Window);
                Assert.IsEmpty(SavedFavorites(opened));
            }
            finally
            {
                await CloseAsync(opened.Window);
            }
        }

        // In the default channels, the subscriptions still show, but whether enabled flows are effectively disabled isn't known.
        var channels = new FakeVs
        {
            Subscriptions = JsonList(Arcade(), Sub("https://github.com/dotnet/razor", "https://github.com/dotnet/roslyn", "D", enabled: false)),
            DefaultChannels = JsonList(Dc("https://github.com/dotnet/arcade", "C"), Dc(repository, "C", enabled: false)),
        };
        channels.Lists[s_inserter] = Roslyns(1);
        var shown = await OpenInsertions(channels, Favorites("dotnet/roslyn"));
        try
        {
            await FlowsSettled(shown.Window);
            Assert.IsNull(FlowsOf(shown.Window).Status);
            Assert.AreEqual(MaestroText.For(AdoFailure.InvalidResponse), FlowsOf(shown.Window).ChannelsError);
            CollectionAssert.AreEqual(new[]
            {
                "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|C|enabled state unknown",
                "dotnet/roslyn|Incoming|dotnet/razor>dotnet/roslyn|D|disabled",
            }, FlowTexts(shown.Window));
            CollectionAssert.AreEqual(new[] { 1 }, ListRows(shown.Window).Select(row => row.Row.Id).ToArray());
            AssertNoSentinel(shown);
        }
        finally
        {
            await CloseAsync(shown.Window);
        }
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AMalformedRepositoryOnRefreshKeepsTheEarlierFlows() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs { Subscriptions = JsonList(Arcade()) };
        ado.Lists[s_inserter] = Roslyns(1);
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"));
        try
        {
            await FlowsSettled(opened.Window);
            ado.Subscriptions = JsonList(Arcade(), Sub($"https://{AdoSentinel}/x@github.com/dotnet/roslyn", "https://github.com/dotnet/roslyn", "C"));
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            await FlowsSettled(opened.Window);
            Assert.AreEqual($"Couldn't refresh Maestro flows; showing earlier results. {MaestroText.For(AdoFailure.InvalidResponse)}",
                FlowsOf(opened.Window).Status);
            CollectionAssert.AreEqual(new[] { "dotnet/roslyn|Incoming|dotnet/arcade>dotnet/roslyn|C|enabled" }, FlowTexts(opened.Window));
            AssertNoSentinel(opened);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);
}