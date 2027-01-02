using System.Collections.Concurrent;
using System.Net;
using System.Text;
using AgentReview.Core;
using AgentReview.Core.AzureDevOps;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private const string AdoSentinel = "SENTINEL-143-d7b0";
    private const string AdoUrl = "https://dev.azure.com/dnceng/internal/_apis/build/builds?api-version=7.1";
    private const string AdoPageName = "Insertions and flows";

    private sealed record AdoTestSnapshot : AdoSnapshot
    {
        public AdoTestSnapshot(string label, string identity) : base(identity) => Label = label;

        public string Label { get; }
        public override bool IsEmpty => false;
    }

    private sealed class AdoClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>
    /// Tokens for synthetic accounts. A token's signature is its label, so the handler can tell which one a request carried.
    /// A gated acquisition finishes only when the test releases it, even if its load was canceled.
    /// </summary>
    private sealed class AdoTokens(AdoClock clock) : IAdoTokenSource
    {
        private readonly ConcurrentQueue<(string? Account, string Label, TaskCompletionSource? Gate, Exception? Error)> _steps = new();
        private readonly SemaphoreSlim _started = new(0);
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public TimeSpan Lifetime { get; set; } = TimeSpan.FromHours(1);

        /// <summary>The account to issue a token for when no step is queued; with none, an unqueued token fails the test.</summary>
        public Func<string?>? Fallback { get; set; }

        /// <summary>Starts every label, so tokens from different sources can be told apart.</summary>
        public string Prefix { get; init; } = "";

        /// <summary>The account of the last token issued.</summary>
        public string? LastAccount { get; private set; }

        /// <param name="inline">
        /// Whether releasing the gate runs the acquisition's callers on the releasing thread, up to their first continuation
        /// on another context, before it returns.
        /// </param>
        public TaskCompletionSource? Next(string? account, string? label = null, bool gated = false, Exception? error = null,
            bool inline = false)
        {
            var gate = gated ? new TaskCompletionSource(inline ? TaskCreationOptions.None : TaskCreationOptions.RunContinuationsAsynchronously) : null;
            _steps.Enqueue((account, Prefix + (label ?? account ?? "unknown") + AdoSentinel, gate, error));
            return gate;
        }

        public async Task<AccessToken> AcquireAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            if (!_steps.TryDequeue(out var step))
            {
                Assert.IsNotNull(Fallback, "No token was expected.");
                var account = Fallback();
                step = (account, Prefix + (account ?? "unknown") + AdoSentinel, null, null);
            }
            _started.Release();
            if (step.Gate is { } gate)
            {
                if (gate.Task.CreationOptions.HasFlag(TaskCreationOptions.RunContinuationsAsynchronously))
                    await gate.Task;
                else
                    await gate.Task.ConfigureAwait(false);
            }
            if (step.Error is { } error)
                throw error;
            LastAccount = step.Account;
            var claims = step.Account is null ? "{}" : $$"""{"tid":"tenant","oid":"{{step.Account}}"}""";
            var token = $"e30.{Convert.ToBase64String(Encoding.UTF8.GetBytes(claims)).TrimEnd('=').Replace('+', '-').Replace('/', '_')}.{step.Label}";
            return new AccessToken(token, clock.Now + Lifetime, AzureCliTokenSource.IdentityOf(token));
        }

        public async Task StartedAsync() =>
            Assert.IsTrue(await _started.WaitAsync(TimeSpan.FromSeconds(30)), "No token was asked for.");
    }

    /// <summary>Answers with the label of the token each request carried, unless the test answers otherwise.</summary>
    private sealed class AdoHandler : HttpMessageHandler
    {
        public ConcurrentQueue<string> Labels { get; } = new();
        public Func<string, int, HttpResponseMessage>? Respond { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var label = request.Headers.Authorization!.Parameter!.Split('.')[^1];
            Labels.Enqueue(label);
            return Task.FromResult(Respond?.Invoke(label, Labels.Count) ?? AdoJson(label));
        }
    }

    private static HttpResponseMessage AdoJson(string label, string? continuation = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"value":[{"label":"{{label.Replace(AdoSentinel, "", StringComparison.Ordinal)}}"}]}""",
                Encoding.UTF8, "application/json"),
        };
        if (continuation is not null)
            response.Headers.Add("x-ms-continuationtoken", continuation);
        return response;
    }

    private sealed class AdoTestProvider(AdoTokens tokens, AdoHandler handler, AdoClock clock)
        : AzureDevOpsDiscoveryProvider<AdoTestSnapshot>(tokens, new HttpClient(handler), clock)
    {
        public bool RenderThrows { get; set; }
        public int Created => Volatile.Read(ref _created);
        private int _created;

        public override string Kind => "insertions";
        public override string Name => AdoPageName;
        public override string Icon => "I";

        protected override async Task<AdoTestSnapshot> LoadAdoAsync(AdoLoad load, AdoTestSnapshot? previous,
            CancellationToken cancellationToken)
        {
            var items = (await load.GetAllAsync(AdoUrl, cancellationToken)).EnsureComplete();
            return new(string.Join(",", items.Select(item => item.GetProperty("label").GetString())), load.IdentityKey);
        }

        protected override Control CreateAdoContent(AdoTestSnapshot snapshot, IDiscoveryHost host)
        {
            Interlocked.Increment(ref _created);
            return RenderThrows
                ? throw new InvalidOperationException(AdoSentinel, new Exception(AdoSentinel)) { Data = { ["token"] = AdoSentinel } }
                : new SelectableTextBlock { Text = snapshot.Label, Tag = snapshot };
        }
    }

    private sealed record AdoWindow(ReviewWindow Window, AdoTestProvider Provider, AdoTokens Tokens, AdoHandler Handler,
        AdoClock Clock, DiscoveryDestination Page);

    /// <summary>Opens a window whose only discovery page is Azure DevOps-backed, after its first load finishes.</summary>
    private async Task<AdoWindow> OpenAdoWindow(string? firstAccount = "x")
    {
        var clock = new AdoClock();
        var tokens = new AdoTokens(clock);
        var handler = new AdoHandler();
        var provider = new AdoTestProvider(tokens, handler, clock);
        tokens.Next(firstAccount);
        var database = SeedCatalog(WorkspaceCatalog.Empty);
        var window = new ReviewWindow(null, new ReviewService(), new WorkspaceCatalogStore(database),
            reviewState: new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db")),
            sessions: Sessions, watchers: Watches.Service, time: Time, discovery: [provider]);
        window.Show();
        await IdleAsync(window);
        var page = Page(window, AdoPageName);
        await page.CurrentLoad;
        await tokens.StartedAsync();
        return new(window, provider, tokens, handler, clock, page);
    }

    private static async Task RefreshAdo(AdoWindow opened)
    {
        ClickNamed(opened.Window, "DiscoveryRefresh");
        await opened.Page.CurrentLoad;
    }

    private static string? ShownLabel(ReviewWindow window) => (ShownSnapshot(window) as AdoTestSnapshot)?.Label;

    private static string Couldnt(string text) => $"Couldn't load {AdoPageName}. {text}";

    private static string Stale(string text) => $"Couldn't refresh {AdoPageName}; showing results from less than a minute ago. {text}";

    [TestMethod]
    public Task AnAzureCliAccountChangeAfterAFailedSignInDropsTheEarlierAccount() => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = await OpenAdoWindow();
        try
        {
            Assert.AreEqual("x", ShownLabel(opened.Window));

            opened.Tokens.Next(null, error: new AdoFailureException(AdoFailure.NotSignedIn));
            await RefreshAdo(opened);
            Assert.AreEqual("x", ShownLabel(opened.Window), "The earlier account's data stays while nothing says the account changed.");
            Assert.AreEqual(Stale(AzureDevOpsText.For(AdoFailure.NotSignedIn)), DiscoveryFailure(opened.Window));

            opened.Handler.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden);
            opened.Tokens.Next("y");
            await RefreshAdo(opened);
            Assert.IsNull(ShownSnapshot(opened.Window));
            Assert.AreEqual(Couldnt(AzureDevOpsText.AccountChanged), DiscoveryFailure(opened.Window));
            Assert.AreEqual(DiscoveryState.Failed, opened.Page.State);
            Assert.IsFalse(opened.Handler.Labels.Any(label => label.StartsWith('y')), "Nothing is requested once the account changed.");

            opened.Tokens.Next("y");
            await RefreshAdo(opened);
            Assert.AreEqual(Couldnt(AzureDevOpsText.For(AdoFailure.PermissionDenied)), DiscoveryFailure(opened.Window));
            Assert.IsNull(ShownSnapshot(opened.Window));

            opened.Handler.Respond = null;
            opened.Tokens.Next("y");
            await RefreshAdo(opened);
            Assert.AreEqual("y", ShownLabel(opened.Window));
            Assert.IsNull(DiscoveryFailure(opened.Window));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("account change released first")]
    [DataRow("newer load released first")]
    [DataRow("left")]
    public Task AnAccountChangeThatNeverPublishesLeavesTheNextOneToDropTheEarlierAccount(string scenario) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var opened = await OpenAdoWindow();
        try
        {
            var changed = opened.Tokens.Next("y", gated: true)!;
            ClickNamed(opened.Window, "DiscoveryRefresh");
            var changedHandled = opened.Page.CurrentLoad;
            await opened.Tokens.StartedAsync();

            if (scenario == "left")
            {
                opened.Page.Leave();
                changed.SetResult();
                await changedHandled;
                Assert.AreEqual("x", ShownLabel(opened.Window));
                opened.Tokens.Next("y");
                opened.Page.Show();
                await opened.Page.CurrentLoad;
            }
            else
            {
                var newer = opened.Tokens.Next("x", "x2", gated: true)!;
                ClickNamed(opened.Window, "DiscoveryRefresh");
                var newerHandled = opened.Page.CurrentLoad;
                await opened.Tokens.StartedAsync();
                foreach (var (gate, handled) in scenario.StartsWith("account", StringComparison.Ordinal)
                    ? new[] { (changed, changedHandled), (newer, newerHandled) }
                    : [(newer, newerHandled), (changed, changedHandled)])
                {
                    gate.SetResult();
                    await handled;
                }

                Assert.AreEqual("x2", ShownLabel(opened.Window), "The superseded account change dropped nothing.");
                Assert.AreEqual(DiscoveryState.Populated, opened.Page.State);
                opened.Tokens.Next("y");
                await RefreshAdo(opened);
            }

            Assert.IsNull(ShownSnapshot(opened.Window));
            Assert.AreEqual(Couldnt(AzureDevOpsText.AccountChanged), DiscoveryFailure(opened.Window));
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
    public Task AnAccountChangeFromBeforeSigningInHasNoEffectAfter(bool oldReleasedFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = await OpenAdoWindow();
        try
        {
            var old = opened.Tokens.Next("y", "old", gated: true)!;
            ClickNamed(opened.Window, "DiscoveryRefresh");
            var oldHandled = opened.Page.CurrentLoad;
            await opened.Tokens.StartedAsync();
            var reload = opened.Tokens.Next("y", "new", gated: true)!;
            opened.Window.ReloadAfterSignIn();
            var reloadHandled = opened.Page.CurrentLoad;
            await opened.Tokens.StartedAsync();
            Assert.IsNull(ShownSnapshot(opened.Window));

            foreach (var (gate, handled) in oldReleasedFirst
                ? new[] { (old, oldHandled), (reload, reloadHandled) }
                : [(reload, reloadHandled), (old, oldHandled)])
            {
                gate.SetResult();
                await handled;
            }

            Assert.AreEqual("new", ShownLabel(opened.Window), "The new account's first load starts with nothing to compare against.");
            Assert.IsNull(DiscoveryFailure(opened.Window));
            CollectionAssert.AreEqual(new[] { "x", "new" }, opened.Handler.Labels.Select(label => label.Replace(AdoSentinel, "", StringComparison.Ordinal)).ToArray());
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AFailureAfterAnAccountChangeIsAFailureNotStale() => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = await OpenAdoWindow();
        try
        {
            opened.Tokens.Next("y");
            await RefreshAdo(opened);
            opened.Tokens.Next(null, error: new AdoFailureException(AdoFailure.NotSignedIn));
            await RefreshAdo(opened);

            Assert.AreEqual(DiscoveryState.Failed, opened.Page.State);
            Assert.IsNull(ShownSnapshot(opened.Window));
            Assert.AreEqual(Couldnt(AzureDevOpsText.For(AdoFailure.NotSignedIn)), DiscoveryFailure(opened.Window));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AnUnidentifiedAccountKeepsTheEarlierDataAndRequestsNothing() => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = await OpenAdoWindow();
        try
        {
            opened.Tokens.Next(null);
            await RefreshAdo(opened);
            Assert.AreEqual("x", ShownLabel(opened.Window));
            Assert.AreEqual(Stale(AzureDevOpsText.For(AdoFailure.InvalidResponse)), DiscoveryFailure(opened.Window));
            Assert.HasCount(1, opened.Handler.Labels);

            opened.Tokens.Next("y");
            await RefreshAdo(opened);
            Assert.IsNull(ShownSnapshot(opened.Window), "An unidentified account didn't replace the one the data is for.");
            Assert.AreEqual(Couldnt(AzureDevOpsText.AccountChanged), DiscoveryFailure(opened.Window));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("same", false)]
    [DataRow("unknown", false)]
    [DataRow("other", false)]
    [DataRow("other", true)]
    public Task ARenewalDuringALoadNeverMixesAccounts(string renewal, bool firstLoad) => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = await OpenAdoWindow(firstLoad ? null : "x");
        try
        {
            if (firstLoad)
                Assert.IsNull(ShownSnapshot(opened.Window));
            var before = opened.Handler.Labels.Count;
            opened.Handler.Respond = (label, count) =>
            {
                if (count != before + 1)
                    return AdoJson(label);
                opened.Clock.Now += TimeSpan.FromMinutes(56);
                return AdoJson(label, continuation: "next");
            };
            opened.Tokens.Next("x");
            opened.Tokens.Next(renewal switch { "same" => "x", "other" => "y", _ => null }, "renewed");
            await RefreshAdo(opened);

            var requested = opened.Handler.Labels.Skip(before).Select(label => label.Replace(AdoSentinel, "", StringComparison.Ordinal)).ToArray();
            switch (renewal)
            {
                case "same":
                    Assert.AreEqual("x,renewed", ShownLabel(opened.Window));
                    break;
                case "unknown":
                    Assert.AreEqual("x", ShownLabel(opened.Window));
                    Assert.AreEqual(Stale(AzureDevOpsText.For(AdoFailure.InvalidResponse)), DiscoveryFailure(opened.Window));
                    CollectionAssert.AreEqual(new[] { "x" }, requested);
                    break;
                default:
                    Assert.IsNull(ShownSnapshot(opened.Window));
                    Assert.AreEqual(Couldnt(AzureDevOpsText.AccountChanged), DiscoveryFailure(opened.Window));
                    CollectionAssert.AreEqual(new[] { "x" }, requested);
                    opened.Handler.Respond = null;
                    opened.Tokens.Next("y");
                    await RefreshAdo(opened);
                    Assert.AreEqual("y", ShownLabel(opened.Window));
                    break;
            }
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public async Task ASnapshotThatIsntAzureDevOpsIsDroppedWithoutRequestingAnything()
    {
        var clock = new AdoClock();
        var tokens = new AdoTokens(clock);
        var handler = new AdoHandler();
        var provider = new AdoTestProvider(tokens, handler, clock);

        var result = await provider.LoadAsync(new DiscoveryContext(0, new PlaceholderSnapshot("Not Azure DevOps")),
            TestContext.CancellationToken);
        Assert.AreEqual(new DiscoveryResult.Failed(AzureDevOpsText.AccountChanged, DiscardSnapshot: true), result);
        Assert.AreEqual(0, tokens.Count);
        Assert.IsEmpty(handler.Labels);

        tokens.Next("x");
        var reloaded = await provider.LoadAsync(new DiscoveryContext(0), TestContext.CancellationToken);
        Assert.AreEqual("x", ((reloaded as DiscoveryResult.Loaded)?.Snapshot as AdoTestSnapshot)?.Label);
    }

    [TestMethod]
    [DataRow("x", false)]
    [DataRow("y", true)]
    public async Task AnExpiredTokenStillShowsWhetherTheAccountChanged(string account, bool changed)
    {
        var clock = new AdoClock();
        var tokens = new AdoTokens(clock) { Lifetime = TimeSpan.Zero };
        var handler = new AdoHandler();
        var shown = new AdoTestSnapshot("x", AzureCliTokenSource.IdentityOf(
            $"e30.{Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"tid":"tenant","oid":"x"}""")).TrimEnd('=').Replace('+', '-').Replace('/', '_')}.s")!);
        tokens.Next(account);

        var result = await new AdoTestProvider(tokens, handler, clock).LoadAsync(new DiscoveryContext(0, shown),
            TestContext.CancellationToken);

        Assert.AreEqual(changed
            ? new DiscoveryResult.Failed(AzureDevOpsText.AccountChanged, DiscardSnapshot: true)
            : new DiscoveryResult.Failed(AzureDevOpsText.For(AdoFailure.Expired)), result);
        Assert.IsEmpty(handler.Labels);
    }

    [TestMethod]
    public async Task EachFailureShowsItsOwnFixedText()
    {
        var shown = new AdoTestSnapshot("x", AzureCliTokenSource.IdentityOf(
            $"e30.{Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"tid":"tenant","oid":"x"}""")).TrimEnd('=').Replace('+', '-').Replace('/', '_')}.s")!);
        (AdoFailure Kind, Action<AdoTokens, AdoHandler> Arrange, DiscoverySnapshot? Current)[] scenarios =
        [
            (AdoFailure.CliMissing, (tokens, _) => tokens.Next(null, error: new AdoFailureException(AdoFailure.CliMissing)), null),
            (AdoFailure.CliFailed, (tokens, _) => tokens.Next(null, error: new InvalidOperationException(AdoSentinel)), null),
            (AdoFailure.NotSignedIn, (tokens, handler) =>
            {
                tokens.Next("x");
                handler.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.Found);
            }, null),
            (AdoFailure.Expired, (tokens, _) => tokens.Next(null, error: new AdoFailureException(AdoFailure.Expired)), null),
            (AdoFailure.Rejected, (tokens, handler) =>
            {
                tokens.Next("x");
                tokens.Next("x");
                handler.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }, null),
            (AdoFailure.PermissionDenied, (tokens, handler) =>
            {
                tokens.Next("x");
                handler.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden);
            }, null),
            (AdoFailure.NetworkFailure, (tokens, handler) =>
            {
                tokens.Next("x");
                handler.Respond = (_, _) => throw new HttpRequestException(AdoSentinel);
            }, null),
            (AdoFailure.InvalidResponse, (tokens, handler) =>
            {
                tokens.Next("x");
                handler.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{" + AdoSentinel, Encoding.UTF8, "application/json"),
                };
            }, null),
            (AdoFailure.Partial, (tokens, handler) =>
            {
                tokens.Next("x");
                handler.Respond = (label, count) => count == 1
                    ? AdoJson(label, continuation: "next")
                    : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }, null),
            (AdoFailure.AccountChanged, (tokens, _) => tokens.Next("y"), shown),
        ];

        var messages = new List<string>();
        foreach (var (kind, arrange, current) in scenarios)
        {
            var clock = new AdoClock();
            var tokens = new AdoTokens(clock);
            var handler = new AdoHandler();
            arrange(tokens, handler);
            var result = await new AdoTestProvider(tokens, handler, clock).LoadAsync(new DiscoveryContext(0, current),
                TestContext.CancellationToken);

            var failed = Assert.IsInstanceOfType<DiscoveryResult.Failed>(result, kind.ToString());
            Assert.AreEqual(AzureDevOpsText.For(kind), failed.Message, kind.ToString());
            Assert.AreEqual(kind == AdoFailure.AccountChanged, failed.DiscardSnapshot, kind.ToString());
            messages.Add(failed.Message);
        }

        Assert.HasCount(messages.Count, messages.Distinct());
        foreach (var kind in new[] { AdoFailure.CliMissing, AdoFailure.NotSignedIn, AdoFailure.Expired, AdoFailure.Rejected })
        {
            Assert.Contains("\"az login\" in a terminal outside AgentReview", AzureDevOpsText.For(kind));
        }
    }

    [TestMethod]
    [DataRow("401", AdoFailure.Rejected)]
    [DataRow("302", AdoFailure.NotSignedIn)]
    [DataRow("203 html", AdoFailure.NotSignedIn)]
    [DataRow("403", AdoFailure.PermissionDenied)]
    public async Task ASignInOrAccessFailureOnALaterPageKeepsItsOwnText(string response, AdoFailure expected)
    {
        var clock = new AdoClock();
        var tokens = new AdoTokens(clock);
        tokens.Next("x");
        tokens.Next("x");
        var handler = new AdoHandler
        {
            Respond = (label, count) => count == 1 ? AdoJson(label, continuation: "next") : response switch
            {
                "401" => new HttpResponseMessage(HttpStatusCode.Unauthorized),
                "302" => new HttpResponseMessage(HttpStatusCode.Found),
                "203 html" => new HttpResponseMessage(HttpStatusCode.NonAuthoritativeInformation)
                {
                    Content = new StringContent("<html></html>", Encoding.UTF8, "text/html"),
                },
                _ => new HttpResponseMessage(HttpStatusCode.Forbidden),
            },
        };

        var result = await new AdoTestProvider(tokens, handler, clock).LoadAsync(new DiscoveryContext(0),
            TestContext.CancellationToken);

        var failed = Assert.IsInstanceOfType<DiscoveryResult.Failed>(result);
        Assert.AreEqual(AzureDevOpsText.For(expected), failed.Message);
        Assert.AreEqual(expected == AdoFailure.Rejected ? 3 : 2, handler.Labels.Count, "A 401 is retried once with a new token; nothing else is.");
    }

    [TestMethod]
    public Task SecretsInFailuresNeverReachThePageOrTheLogs() => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = await OpenAdoWindow();
        try
        {
            HttpResponseMessage Leaky(HttpStatusCode status, string mediaType)
            {
                var response = new HttpResponseMessage(status)
                {
                    Content = new StringContent($"<html>{AdoSentinel}</html>", Encoding.UTF8, mediaType),
                };
                response.Headers.TryAddWithoutValidation("WWW-Authenticate", $"Bearer error=\"{AdoSentinel}\"");
                response.Headers.TryAddWithoutValidation("Set-Cookie", $"session={AdoSentinel}");
                response.Headers.TryAddWithoutValidation("x-ms-diagnostics", AdoSentinel);
                return response;
            }

            Action[] failures =
            [
                () => opened.Tokens.Next(null, error: new InvalidOperationException(AdoSentinel, new Exception(AdoSentinel))
                {
                    Data = { ["token"] = AdoSentinel },
                }),
                () => opened.Tokens.Next(null, error: new AdoFailureException(AdoFailure.NotSignedIn)),
                () =>
                {
                    opened.Tokens.Next("x");
                    opened.Handler.Respond = (_, _) => throw new HttpRequestException(AdoSentinel, new Exception(AdoSentinel));
                },
                () =>
                {
                    opened.Tokens.Next("x");
                    opened.Handler.Respond = (_, _) => Leaky(HttpStatusCode.Forbidden, "application/json");
                },
                () =>
                {
                    opened.Tokens.Next("x");
                    opened.Tokens.Next("x");
                    opened.Handler.Respond = (_, _) => Leaky(HttpStatusCode.Unauthorized, "application/json");
                },
                () =>
                {
                    opened.Tokens.Next("x");
                    opened.Handler.Respond = (_, _) => Leaky(HttpStatusCode.OK, "text/html");
                },
                () =>
                {
                    opened.Tokens.Next("x");
                    opened.Handler.Respond = null;
                    opened.Provider.RenderThrows = true;
                },
                () =>
                {
                    opened.Provider.RenderThrows = false;
                    opened.Tokens.Next("y");
                },
            ];

            foreach (var arrange in failures)
            {
                arrange();
                await RefreshAdo(opened);
                Assert.IsNotNull(opened.Page.Error);
                var visible = opened.Window.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text)
                    .Append(opened.Page.Error).Append(opened.Page.Snapshot?.ToString());
                Assert.IsFalse(visible.Any(text => text?.Contains(AdoSentinel, StringComparison.Ordinal) == true),
                    $"The page showed a secret: {opened.Page.Error}");
                Assert.IsFalse(OutputChannels.Shared.Channels.SelectMany(channel => channel.Lines)
                    .Any(line => line.Contains(AdoSentinel, StringComparison.Ordinal)), "A secret was logged.");
            }

            Assert.AreEqual(Couldnt(AzureDevOpsText.AccountChanged), DiscoveryFailure(opened.Window));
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
    public Task ContentThatFailsToRenderShowsOnlyFixedText(bool firstLoad) => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = await OpenAdoWindow(firstLoad ? null : "x");
        try
        {
            opened.Provider.RenderThrows = true;
            opened.Tokens.Next("x", "rendered");
            await RefreshAdo(opened);

            if (firstLoad)
            {
                Assert.AreEqual(DiscoveryState.Failed, opened.Page.State);
                Assert.AreEqual(Couldnt(AzureDevOpsText.RenderFailed), DiscoveryFailure(opened.Window));
            }
            else
            {
                Assert.AreEqual("x", ShownLabel(opened.Window));
                Assert.AreEqual(Stale(AzureDevOpsText.RenderFailed), DiscoveryFailure(opened.Window));
            }
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true, "failed page")]
    [DataRow(false, "failed page")]
    [DataRow(true, "next link")]
    [DataRow(false, "next link")]
    public Task PartialResultsAreNeverShown(bool firstLoad, string cause) => s_session.Dispatch(async Task<bool> () =>
    {
        var opened = await OpenAdoWindow(firstLoad ? null : "x");
        try
        {
            var created = opened.Provider.Created;
            var before = opened.Handler.Labels.Count;
            opened.Handler.Respond = (label, count) =>
            {
                if (cause == "next link")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"value":[{"label":"partial"}],"nextLink":"https://evil.example/x"}""",
                            Encoding.UTF8, "application/json"),
                    };
                }

                return count == before + 1
                    ? AdoJson("partial", continuation: "next")
                    : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            };
            opened.Tokens.Next("x");
            await RefreshAdo(opened);

            Assert.AreEqual(created, opened.Provider.Created, "No content is built from partial results.");
            // A link that's never followed can't be fixed by refreshing, so it isn't shown as partial.
            var text = AzureDevOpsText.For(cause == "next link" ? AdoFailure.InvalidResponse : AdoFailure.Partial);
            if (firstLoad)
            {
                Assert.AreEqual(DiscoveryState.Failed, opened.Page.State);
                Assert.IsNull(ShownSnapshot(opened.Window));
                Assert.AreEqual(Couldnt(text), DiscoveryFailure(opened.Window));
            }
            else
            {
                Assert.AreEqual("x", ShownLabel(opened.Window));
                Assert.AreEqual(Stale(text), DiscoveryFailure(opened.Window));
            }
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public void AnAzureDevOpsSnapshotNeedsAnAccountAndNeverPrintsIt()
    {
        Assert.ThrowsExactly<ArgumentException>(() => new AdoTestSnapshot("x", ""));
        Assert.ThrowsExactly<ArgumentNullException>(() => new AdoTestSnapshot("x", null!));

        var snapshot = new AdoTestSnapshot("label", AdoSentinel);

        Assert.DoesNotContain(AdoSentinel, snapshot.ToString());
        Assert.Contains("label", snapshot.ToString());
    }
}
