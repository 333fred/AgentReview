using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentReview.Core;
using AgentReview.Core.AzureDevOps;
using AgentReview.Core.Notifications;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using FlowsGroup = AgentReview.Desktop.InsertionsProvider.FlowsGroup;
using FlowsRow = AgentReview.Desktop.InsertionsProvider.FlowsRow;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private const string CodeflowLoading = "Loading codeflow PRs...";
    private const string CodeflowRefreshing = "Refreshing codeflow PRs; showing earlier results.";
    private const string CodeflowSignIn = "Couldn't load codeflow PRs. Couldn't use your GitHub.com sign-in. Run \"gh auth login\" in a terminal outside AgentReview, then refresh.";
    private const string CodeflowRateLimited = "Couldn't load codeflow PRs. GitHub asked to wait before more requests.";
    private const string CodeflowForbidden = "Couldn't load codeflow PRs. GitHub didn't allow reading codeflow pull requests.";

    /// <summary>A GitHub request the test answers when it chooses, with its own response or the default one.</summary>
    private sealed class CodeflowHold
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HttpResponseMessage?> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Set once the held request's caller gives it up.</summary>
        public TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A <c>gh auth token</c> run the test lets finish when it chooses.</summary>
    private sealed class CodeflowTokenHold
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Set once the run has finished, after it's answered.</summary>
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// The clock a codeflow sign-in checks GitHub's wait with before it asks for a credential. It holds the
    /// <see cref="HoldCall"/>th such check, counted only from calls made within <c>CodeflowSource.ProbeAsync</c>, on the
    /// thread making it, until the test releases it; every other call passes through.
    /// </summary>
    private sealed class ProbeClock
    {
        private readonly ManualResetEventSlim _release = new();
        private int _calls;

        public int HoldCall { get; init; }

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The stack the held call was made on.</summary>
        public string? HeldStack { get; private set; }

        public void Release() => _release.Set();

        public TimeProvider Over(TimeProvider inner) => new Gated(this, inner);

        private sealed class Gated(ProbeClock owner, TimeProvider inner) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow()
            {
                var stack = Environment.StackTrace;
                if (stack.Contains("CodeflowSource.ProbeAsync", StringComparison.Ordinal)
                    && Interlocked.Increment(ref owner._calls) == owner.HoldCall)
                {
                    owner.HeldStack = stack;
                    owner.Reached.SetResult();
                    owner._release.Wait();
                }
                return inner.GetUtcNow();
            }

            public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;
            public override long TimestampFrequency => inner.TimestampFrequency;
            public override long GetTimestamp() => inner.GetTimestamp();
            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
                inner.CreateTimer(callback, state, dueTime, period);
        }
    }

    /// <summary>
    /// api.github.com as codeflow reads it. Requests are keyed <c>user</c>, <c>search:{queries joined by |}</c> and
    /// <c>checks:{node IDs in order}</c>; searches find nothing unless a test gives their pull requests.
    /// </summary>
    private sealed class FakeCodeflow : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, ConcurrentQueue<CodeflowHold>> _holds = new();
        private readonly ConcurrentQueue<CodeflowTokenHold> _tokenHolds = new();
        private int _tokenRuns;

        public ConcurrentQueue<string> Requests { get; } = new();

        /// <summary>Each request's key with the token it was sent with, in order, apart from <see cref="AutomatedRequests"/>.</summary>
        public ConcurrentQueue<(string Key, string? Token)> Sent { get; } = new();

        /// <summary>Tokens GitHub no longer accepts; a request sent with one is answered 401.</summary>
        public ConcurrentDictionary<string, bool> Revoked { get; } = new();

        /// <summary>Queries that weren't valid GraphQL, which GitHub rejects without reading anything.</summary>
        public ConcurrentQueue<string> Malformed { get; } = new();

        /// <summary>Each search query's pull request nodes, as JSON.</summary>
        public ConcurrentDictionary<string, string[]> Prs { get; } = new();

        /// <summary>Each pull request's check contexts, as a JSON array, by node ID; others have no checks.</summary>
        public ConcurrentDictionary<string, string> Runs { get; } = new();

        /// <summary>
        /// Whether GitHub has more check contexts beyond those in <see cref="Runs"/>, by node ID, or null when it answers
        /// without saying; others have none beyond them.
        /// </summary>
        public ConcurrentDictionary<string, bool?> MoreChecks { get; } = new();

        /// <summary>The text of each checks query, in order.</summary>
        public ConcurrentQueue<string> ChecksQueries { get; } = new();

        /// <summary>The favorites whose codeflow reads ended, in order.</summary>
        public ConcurrentQueue<string> Ended { get; } = new();

        /// <summary>The favorites whose automated pull request and source-manifest reads ended, in order.</summary>
        public ConcurrentQueue<string> AutomatedEnded { get; } = new();

        public ConcurrentQueue<string> ManifestEnded { get; } = new();

        /// <summary>
        /// Requests for automated pull requests, source manifests and source heads, kept apart so codeflow's counts don't
        /// depend on them. Keys are <c>automated:{queries joined by |}</c>, <c>manifest:{query string}</c> and
        /// <c>heads:{owner/name}:{refs joined by ,}</c>.
        /// </summary>
        public ConcurrentQueue<string> AutomatedRequests { get; } = new();

        /// <summary>Pull requests the automated searches find among, as GitHub's search qualifiers select them.</summary>
        public ConcurrentQueue<(string Repository, string Author, string Title, string Body, string Node)> Pool { get; } = new();

        /// <summary>dotnet/dotnet's contents response for the manifest at each ref; other refs answer 404.</summary>
        public ConcurrentDictionary<string, string> Manifests { get; } = new();

        /// <summary>Each <c>owner/name:ref</c>'s head commit; other refs aren't found.</summary>
        public ConcurrentDictionary<string, string> Heads { get; } = new();

        public ConcurrentDictionary<string, bool> MissingRepositories { get; } = new();

        /// <summary>
        /// Repositories GitHub answers null for, with an error at <c>repository</c> of each type, or with no type when null;
        /// <see cref="MissingRepositories"/> answer one <c>NOT_FOUND</c>.
        /// </summary>
        public ConcurrentDictionary<string, string?[]> RepositoryErrors { get; } = new();

        /// <summary>Repositories GitHub answers null for without saying why: <c>absent</c>, <c>null</c> or <c>empty</c> errors.</summary>
        public ConcurrentDictionary<string, string> UnexplainedRepositories { get; } = new();

        /// <summary>
        /// What GitHub's search returns for a query of <c>repo:</c>, <c>is:pr</c>, <c>author:</c> and phrases, each
        /// matched in the title, or the title or body without <c>in:title</c>. Anything else isn't a query the page sends.
        /// </summary>
        private string[] Find(string query, bool body)
        {
            var tokens = Regex.Matches(query, "\"[^\"]*\"|\\S+").Select(match => match.Value).ToArray();
            string? repository = null;
            string? author = null;
            var inTitle = false;
            var phrases = new List<string>();
            foreach (var token in tokens)
            {
                if (token.StartsWith("repo:", StringComparison.Ordinal))
                    repository = token[5..];
                else if (token.StartsWith("author:", StringComparison.Ordinal))
                    author = token[7..];
                else if (token == "in:title")
                    inTitle = true;
                else if (token.StartsWith('"'))
                    phrases.Add(token.Trim('"'));
                else if (token != "is:pr")
                    Malformed.Enqueue($"Unexpected qualifier {token}: {query}");
            }
            if (repository is null)
                Malformed.Enqueue($"No repository: {query}");
            return [.. Pool.Where(pr => pr.Repository.Equals(repository, StringComparison.OrdinalIgnoreCase)
                    && (author is null || pr.Author == author)
                    && phrases.All(phrase => pr.Title.Contains(phrase, StringComparison.OrdinalIgnoreCase)
                        || !inTitle && pr.Body.Contains(phrase, StringComparison.OrdinalIgnoreCase)))
                .Select(pr => body ? WithBody(pr.Node, pr.Body) : pr.Node)
                .Take(CodeflowData.SearchSize)];
        }

        private static string WithBody(string node, string body)
        {
            var parsed = JsonNode.Parse(node)!.AsObject();
            parsed["body"] = body;
            return parsed.ToJsonString();
        }

        /// <summary>The searches of a query that read their pull requests' descriptions.</summary>
        private static HashSet<int> Bodied(string query) =>
            [.. Regex.Matches(query, @"s(\d+):search\([^)]*\)\{nodes\{\.\.\.on PullRequest\{body ").Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture))];

        /// <summary>The account <c>/user</c> answers with when it's answered.</summary>
        public long AccountId { get; set; } = 1;

        /// <summary>The account <c>/user</c> answers with for a token, when it's another than <see cref="AccountId"/>.</summary>
        public ConcurrentDictionary<string, long> AccountByToken { get; } = new();

        public bool SignInFails { get; set; }

        public Func<string, HttpResponseMessage?>? Respond { get; set; }

        public int TokenRuns => Volatile.Read(ref _tokenRuns);

        public int Count(string key) => Requests.Count(request => request == key);

        public int Searches => Requests.Count(request => request.StartsWith("search:", StringComparison.Ordinal));

        public int Checks => Requests.Count(request => request.StartsWith("checks:", StringComparison.Ordinal));

        public CodeflowHold Hold(string key)
        {
            var hold = new CodeflowHold();
            _holds.GetOrAdd(key, _ => new()).Enqueue(hold);
            return hold;
        }

        public CodeflowSource Source(TimeProvider time)
        {
            Credentials = new GitHubCredentialSource(async (_, _, _, _) =>
            {
                var run = Interlocked.Increment(ref _tokenRuns);
                if (_tokenHolds.TryDequeue(out var hold))
                {
                    hold.Reached.SetResult();
                    await hold.Answer.Task.ConfigureAwait(false);
                    hold.Finished.SetResult();
                }
                return SignInFails ? throw new InvalidOperationException("gh: not logged in") : $"token{run}";
            });
            return new(Credentials, new GitHubNotificationsClient(new HttpClient(this), time), ProbeClock?.Over(time) ?? time);
        }

        /// <summary>The source of the sign-ins codeflow reads use, once the provider has it.</summary>
        public GitHubCredentialSource Credentials { get; private set; } = null!;

        /// <summary>The clock codeflow's sign-ins check GitHub's wait with, when a test holds one of those checks.</summary>
        public ProbeClock? ProbeClock { get; set; }

        /// <summary>Holds the next <c>gh auth token</c> run until the test answers it.</summary>
        public CodeflowTokenHold HoldToken()
        {
            var hold = new CodeflowTokenHold();
            _tokenHolds.Enqueue(hold);
            return hold;
        }

        public static HttpResponseMessage User(long id) => Json($$"""{"id":{{id}},"login":"user{{id}}"}""");

        /// <summary>One response to a request searching for each of <paramref name="results"/>.</summary>
        public static HttpResponseMessage Search(params string[][] results) => Json(new JsonObject
        {
            ["data"] = new JsonObject(results.Select((nodes, i) => KeyValuePair.Create<string, JsonNode?>($"s{i}",
                new JsonObject { ["nodes"] = JsonNode.Parse($"[{string.Join(',', nodes)}]") }))),
        }.ToJsonString());

        public static HttpResponseMessage RateLimited() =>
            Json("""{"data":null,"errors":[{"type":"RATE_LIMITED","message":"API rate limit exceeded"}]}""");

        public static HttpResponseMessage Unauthorized() =>
            new(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"message":"Bad credentials"}""", Encoding.UTF8, "application/json") };

        public static HttpResponseMessage Forbidden() =>
            new(HttpStatusCode.Forbidden) { Content = new StringContent("""{"message":"Resource not accessible"}""", Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string key;
            string[] queries = [];
            string[] ids = [];
            string[] refs = [];
            HashSet<int> bodied = [];
            var automated = false;
            if (request.RequestUri!.AbsoluteUri == "https://api.github.com/user")
            {
                key = "user";
            }
            else if (request.RequestUri.AbsolutePath == "/repos/dotnet/dotnet/contents/src/source-manifest.json")
            {
                automated = true;
                key = "manifest:" + request.RequestUri.Query;
            }
            else
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(CancellationToken.None));
                var query = body.RootElement.GetProperty("query").GetString()!;
                if (GraphQLSyntax.Error(query) is { } malformed)
                {
                    Malformed.Enqueue($"{malformed}: {query}");
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($$"""{"errors":[{"message":"Parse error: {{malformed}}"}]}""", Encoding.UTF8, "application/json"),
                    };
                }
                if (query.Contains("search(", StringComparison.Ordinal))
                {
                    var variables = body.RootElement.GetProperty("variables");
                    queries = [.. Enumerable.Range(0, variables.EnumerateObject().Count()).Select(i => variables.GetProperty($"q{i}").GetString()!)];
                    automated = !queries.Any(query => query.Contains("author:app/dotnet-maestro", StringComparison.Ordinal));
                    bodied = Bodied(query);
                    key = (automated ? "automated:" : "search:") + string.Join("|", queries);
                }
                else if (query.Contains("repository(owner:", StringComparison.Ordinal))
                {
                    automated = true;
                    var variables = body.RootElement.GetProperty("variables");
                    refs = [.. variables.EnumerateObject().Where(variable => variable.Name.StartsWith('r')).Select(variable => variable.Value.GetString()!)];
                    key = $"heads:{variables.GetProperty("o").GetString()}/{variables.GetProperty("n").GetString()}:{string.Join(",", refs)}";
                }
                else
                {
                    ChecksQueries.Enqueue(query);
                    ids = [.. Regex.Match(query, @"nodes\(ids:\[(.*?)\]\)").Groups[1].Value.Split(',').Select(id => id.Trim('"'))];
                    key = "checks:" + string.Join(",", ids);
                    automated = ids.All(id => Pool.Any(pr => pr.Node.Contains($"\"id\":\"{id}\"", StringComparison.Ordinal)));
                }
            }
            var token = request.Headers.Authorization?.Parameter;
            // Whether GitHub accepts the token is decided as the request arrives, even when its answer is held.
            var revoked = token is not null && Revoked.ContainsKey(token);
            if (!automated)
                Sent.Enqueue((key, token));
            (automated ? AutomatedRequests : Requests).Enqueue(key);
            if (_holds.TryGetValue(key, out var holds) && holds.TryDequeue(out var hold))
            {
                using var canceled = cancellationToken.Register(() => hold.Canceled.TrySetResult());
                hold.Reached.SetResult();
                // A held request finishes when answered even if its read was given up, as a real one may.
                if (await hold.Answer.Task.ConfigureAwait(false) is { } held)
                    return held;
            }
            if (revoked)
                return Unauthorized();
            if (Respond?.Invoke(key) is { } answer)
                return answer;
            if (key == "user")
                return SignInFails ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    : User(token is not null && AccountByToken.TryGetValue(token, out var account) ? account : AccountId);
            if (key.StartsWith("search:", StringComparison.Ordinal))
                return Search([.. queries.Select(query => Prs.GetValueOrDefault(query) ?? [])]);
            if (key.StartsWith("automated:", StringComparison.Ordinal))
                return Search([.. queries.Select((query, i) => Find(query, bodied.Contains(i)))]);
            if (key.StartsWith("manifest:", StringComparison.Ordinal))
            {
                var at = Uri.UnescapeDataString(request.RequestUri.Query["?ref=".Length..]);
                return Manifests.TryGetValue(at, out var manifest) ? Json(manifest)
                    : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"Not Found"}""", Encoding.UTF8, "application/json") };
            }
            if (key.StartsWith("heads:", StringComparison.Ordinal))
            {
                var repository = key["heads:".Length..key.LastIndexOf(':')];
                string?[]? errors = RepositoryErrors.TryGetValue(repository, out var types) ? types
                    : MissingRepositories.ContainsKey(repository) ? ["NOT_FOUND"] : null;
                var unexplained = UnexplainedRepositories.GetValueOrDefault(repository);
                var heads = new JsonObject
                {
                    ["data"] = new JsonObject
                    {
                        ["repository"] = errors is not null || unexplained is not null ? null : new JsonObject(refs.Select((head, i) =>
                            KeyValuePair.Create<string, JsonNode?>($"h{i}", Heads.TryGetValue($"{repository}:{head}", out var sha)
                                ? new JsonObject { ["target"] = new JsonObject { ["oid"] = sha } } : null))),
                    },
                    ["errors"] = unexplained == "empty" ? new JsonArray() : errors is null ? null : new JsonArray([.. errors.Select(type =>
                    {
                        var error = new JsonObject { ["path"] = new JsonArray("repository"), ["message"] = "server text " + repository };
                        if (type is not null)
                            error["type"] = type;
                        return (JsonNode)error;
                    })]),
                };
                if (unexplained == "absent")
                    heads.Remove("errors");
                return Json(heads.ToJsonString());
            }
            return Json(new JsonObject
            {
                ["data"] = new JsonObject
                {
                    ["n"] = new JsonArray([.. ids.Select(id => Runs.TryGetValue(id, out var runs)
                        ? ChecksNode(id, runs, MoreChecks.GetValueOrDefault(id, false))
                        : ChecksNode(id, null))]),
                },
            }.ToJsonString());
        }
    }

    private static string Incoming(string repository) => $"repo:{repository} is:pr author:app/dotnet-maestro";

    private static string SearchKey(params string[] queries) => "search:" + string.Join("|", queries);

    private static string CodeflowId(string repository, int number) => $"PR_{repository.Replace('/', '_').Replace('.', '_')}_{number}";

    /// <summary>A pull request as the search returns it, with times in hours before the test clock's now.</summary>
    private static string CodeflowPr(int number, string title, string state = "OPEN", string repository = "dotnet/roslyn",
        long repositoryId = 11, double created = 1, double? updated = null, double? closed = null, string? baseRef = "main")
    {
        var now = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        string Time(double hours) => now.AddHours(-hours).ToString("O");
        var node = new JsonObject
        {
            ["id"] = CodeflowId(repository, number),
            ["number"] = number,
            ["title"] = title,
            ["state"] = state,
            ["merged"] = state == "MERGED",
            ["url"] = $"https://github.com/{repository}/pull/{number}",
            ["createdAt"] = Time(created),
            ["updatedAt"] = Time(updated ?? created),
            ["closedAt"] = state == "OPEN" ? null : Time(closed ?? updated ?? created),
            ["baseRefName"] = baseRef,
            ["repository"] = new JsonObject { ["databaseId"] = repositoryId, ["nameWithOwner"] = repository },
        };
        return node.ToJsonString();
    }

    private static FlowsGroup GroupOf(ReviewWindow window, string favorite) =>
        ListItems(window).OfType<FlowsGroup>().Single(group => group.Repository == favorite);

    private static FlowsRow RowOf(ReviewWindow window, string favorite, string source, string target) =>
        ListItems(window).OfType<FlowsRow>().Single(row => row.Repository == favorite && row.Flow.Subscription.Source == source
            && row.Flow.Subscription.Target == target);

    private static CodeflowCell? CellOf(ReviewWindow window, string favorite, string source, string target) =>
        RowOf(window, favorite, source, target).Codeflow;

    private static int? PrimaryOf(ReviewWindow window, string favorite, string source, string target) =>
        CellOf(window, favorite, source, target)?.Primary?.Number;

    /// <summary>Waits until <paramref name="count"/> codeflow reads have ended, then lets the UI thread settle.</summary>
    private static async Task CodeflowEnded(InsertionsWindow opened, int count)
    {
        await WaitFor(() => opened.GitHub.Ended.Count >= count, opened.Window);
        await IdleAsync(opened.Window);
    }

    /// <summary>Waits until a codeflow read of each favorite has ended, then lets the UI thread render it.</summary>
    private static async Task CodeflowRead(InsertionsWindow opened, params string[] favorites)
    {
        await WaitFor(() => favorites.All(opened.GitHub.Ended.Contains), opened.Window);
        await IdleAsync(opened.Window);
    }

    [TestMethod]
    public Task CodeflowMatchesPullRequestsToSubscriptionsAsVsInsertions() => s_session.Dispatch(async Task<bool> () =>
    {
        string[] targets = ["dotnet/t1", "dotnet/t2", "dotnet/t3", "dotnet/t4", "dotnet/t5", "dotnet/t6"];
        var ado = new FakeVs
        {
            Subscriptions = JsonList([
                Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/roslyn", "C"),
                Sub("https://github.com/dotnet/razor", "https://github.com/dotnet/roslyn", "C", branch: "release/x"),
                Sub("https://github.com/dotnet/fsharp", "https://github.com/dotnet/roslyn", "C"),
                .. targets.Select(target => Sub("https://github.com/dotnet/roslyn", $"https://github.com/{target}", "C")),
                Sub("https://github.com/dotnet/roslyn", "https://dev.azure.com/dnceng/internal/_git/dotnet-sdk", "C")]),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] =
        [
            CodeflowPr(40, "[release/x] Update dependencies from dotnet/arcade", baseRef: null),
            CodeflowPr(10, "[main] Update dependencies from DotNet/Arcade", baseRef: null),
            CodeflowPr(30, "Source code updates from dotnet/arcade"),
            CodeflowPr(25, "Source code updates from dotnet/arcade", state: "CLOSED", created: 100, closed: 1),
            CodeflowPr(500, "Update from dotnet/razor", state: "CLOSED", baseRef: "release/x", created: 200, closed: 100),
            CodeflowPr(20, "Update from dotnet/razor", state: "MERGED", baseRef: "Release/X", created: 50, closed: 40),
            CodeflowPr(50, "Update from dotnet/fsharp", baseRef: null),
            // A result from another repository than the one searched names no flow into this one.
            CodeflowPr(60, "Update from dotnet/arcade", repository: "dotnet/other", repositoryId: 12),
        ];
        var outgoing = $"repo:dotnet/t1 repo:dotnet/t2 repo:dotnet/t3 repo:dotnet/t4 repo:dotnet/t5 is:pr author:app/dotnet-maestro \"dotnet/roslyn\"";
        github.Prs[outgoing] =
        [
            CodeflowPr(7, "Unrelated title", repository: "dotnet/t1", repositoryId: 21),
            // Its title names t2, but it's in t3, which is where it flows.
            CodeflowPr(8, "Update dotnet/t2 from dotnet/roslyn", repository: "dotnet/t3", repositoryId: 23),
        ];
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            await CodeflowRead(opened, "dotnet/roslyn");
            CollectionAssert.AreEqual(new[]
            {
                SearchKey(Incoming("dotnet/roslyn"), outgoing, $"repo:dotnet/t6 is:pr author:app/dotnet-maestro \"dotnet/roslyn\""),
                $"checks:{string.Join(",", new[] { ("dotnet/roslyn", 30), ("dotnet/roslyn", 50), ("dotnet/roslyn", 20), ("dotnet/t1", 7), ("dotnet/t3", 8) }.Select(pr => CodeflowId(pr.Item1, pr.Item2)).Order(StringComparer.Ordinal))}",
            }, github.Requests.Select(request => request.StartsWith("checks:", StringComparison.Ordinal)
                ? $"checks:{string.Join(",", request["checks:".Length..].Split(',').Order(StringComparer.Ordinal))}" : request)
                .Where(request => request != "user").ToArray());

            var window = opened.Window;
            Assert.AreEqual(30, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"), "The highest open number, whose branch matches.");
            Assert.AreEqual(1, CellOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn")!.MoreOpen, "Only #10 also matches open.");
            Assert.AreEqual(20, PrimaryOf(window, "dotnet/roslyn", "dotnet/razor", "dotnet/roslyn"), "The one closed last, not the highest number.");
            Assert.AreEqual(0, CellOf(window, "dotnet/roslyn", "dotnet/razor", "dotnet/roslyn")!.MoreOpen);
            Assert.AreEqual(50, PrimaryOf(window, "dotnet/roslyn", "dotnet/fsharp", "dotnet/roslyn"), "No branch evidence matches.");
            Assert.AreEqual(7, PrimaryOf(window, "dotnet/roslyn", "dotnet/roslyn", "dotnet/t1"));
            Assert.IsNull(PrimaryOf(window, "dotnet/roslyn", "dotnet/roslyn", "dotnet/t2"));
            Assert.AreEqual(8, PrimaryOf(window, "dotnet/roslyn", "dotnet/roslyn", "dotnet/t3"));
            Assert.IsNull(PrimaryOf(window, "dotnet/roslyn", "dotnet/roslyn", "dotnet/t6"));
            Assert.IsNull(CellOf(window, "dotnet/roslyn", "dotnet/roslyn", "dnceng/dotnet-sdk"), "Flows out of GitHub aren't searched.");
            var texts = ContentTexts(window);
            CollectionAssert.Contains(texts, "PR dotnet/roslyn#30 · open · +1 more open · No checks", string.Join("\n", texts));
            CollectionAssert.Contains(texts, "PR dotnet/roslyn#20 · merged · No checks");
            Assert.AreEqual(4, texts.Count(text => text == "No codeflow PR found."), "t2, t4, t5 and t6.");
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CodeflowShowsChecksAndWarnsOfStuckFlowsAsVsInsertions() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs
        {
            Subscriptions = JsonList(
                Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/roslyn", "C"),
                Sub("https://github.com/dotnet/razor", "https://github.com/dotnet/roslyn", "C", enabled: false),
                Sub("https://github.com/dotnet/fsharp", "https://github.com/dotnet/roslyn", "C", frequency: "hourly"),
                Sub("https://github.com/dotnet/winforms", "https://github.com/dotnet/roslyn", "C", enabled: false),
                Sub("https://github.com/dotnet/x", "https://github.com/dotnet/roslyn", "C", frequency: "everyWeek"),
                Sub("https://github.com/dotnet/y", "https://github.com/dotnet/big", "C", frequency: "everyBuild")),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] =
        [
            // The newest open one is shown, but the oldest is the one that's been open too long.
            CodeflowPr(30, "from dotnet/arcade", created: 24),
            CodeflowPr(10, "from dotnet/arcade", created: 5 * 24),
            // Disabled, so the seven days for an open pull request apply.
            CodeflowPr(11, "from dotnet/razor", created: 8 * 24),
            // Its cadence isn't one vs-insertions knows, so only open pull requests can be overdue.
            CodeflowPr(12, "from dotnet/fsharp", state: "MERGED", created: 31 * 24, closed: 30 * 24),
            CodeflowPr(13, "from dotnet/winforms", state: "MERGED", created: 31 * 24, closed: 30 * 24),
            // Measured from its last update, not when it was closed.
            CodeflowPr(14, "from dotnet/x", state: "MERGED", created: 13 * 24, updated: 12 * 24, closed: 12.5 * 24),
        ];
        // A full page of others, so there may be a match beyond it.
        github.Prs[Incoming("dotnet/big")] = [.. Enumerable.Range(1, 100).Select(n => CodeflowPr(n, "from dotnet/other", repository: "dotnet/big", repositoryId: 30))];
        github.Runs[CodeflowId("dotnet/roslyn", 30)] = """[{"status":"IN_PROGRESS","conclusion":null},{"status":"COMPLETED","conclusion":"FAILURE"},{}]""";
        github.Runs[CodeflowId("dotnet/roslyn", 11)] = """[{"status":"COMPLETED","conclusion":"FAILURE"},{"status":"COMPLETED","conclusion":"SUCCESS"}]""";
        github.Runs[CodeflowId("dotnet/roslyn", 14)] = """[{"status":"QUEUED","conclusion":null},{"status":"COMPLETED","conclusion":"SUCCESS"}]""";
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn", "dotnet/big"), height: 3000, github: github);
        try
        {
            await CodeflowRead(opened, "dotnet/roslyn", "dotnet/big");
            var texts = ContentTexts(opened.Window);
            CollectionAssert.Contains(texts, "PR dotnet/roslyn#30 · open · +1 more open · Checks running: 1/2", string.Join("\n", texts));
            CollectionAssert.Contains(texts, "PR activity: opened 1 day ago · updated 1 day ago");
            CollectionAssert.Contains(texts, "PR open for a long time — 2d overdue (frequency: everyDay)");
            CollectionAssert.Contains(texts, "PR dotnet/roslyn#11 · open · Checks failed: 1/2");
            CollectionAssert.Contains(texts, "PR open for a long time — 1d overdue (frequency: everyDay)");
            CollectionAssert.Contains(texts, "PR dotnet/roslyn#12 · merged · No checks");
            CollectionAssert.Contains(texts, "PR dotnet/roslyn#14 · merged · Checks queued: 1/2 passed");
            CollectionAssert.Contains(texts, "Possibly stuck — 2d overdue (frequency: everyWeek)");
            Assert.AreEqual(3, texts.Count(text => text.Contains("overdue", StringComparison.Ordinal)), "Closed-only flows without a known cadence aren't overdue.");
            CollectionAssert.Contains(texts, "No match in the first 100 codeflow PRs GitHub returned; there may be one beyond them.");
            Assert.IsTrue(CellOf(opened.Window, "dotnet/big", "dotnet/y", "dotnet/big")!.Truncated);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    public Task CodeflowSendsGitHubQueriesThatParse(int searches) => s_session.Dispatch(async Task<bool> () =>
    {
        // Each outgoing batch holds five targets, so the first target past each batch starts another search.
        string[] targets = [.. Enumerable.Range(1, (searches - 1) * 5).Select(n => $"dotnet/t{n}")];
        var ado = new FakeVs
        {
            Subscriptions = JsonList([
                Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/roslyn", "C"),
                .. targets.Select(target => Sub("https://github.com/dotnet/roslyn", $"https://github.com/{target}", "C"))]),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(30, "from dotnet/arcade")];
        github.Runs[CodeflowId("dotnet/roslyn", 30)] = """[{"status":"COMPLETED","conclusion":"SUCCESS"}]""";
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            await CodeflowRead(opened, "dotnet/roslyn");
            Assert.IsEmpty(github.Malformed, string.Join("\n", github.Malformed));
            var search = github.Requests.Single(request => request.StartsWith("search:", StringComparison.Ordinal));
            Assert.AreEqual(searches, search.Split('|').Length);
            Assert.AreEqual(1, github.Requests.Count(request => request.StartsWith("checks:", StringComparison.Ordinal)));
            Assert.IsNull(GroupOf(opened.Window, "dotnet/roslyn").Codeflow);
            CollectionAssert.Contains(ContentTexts(opened.Window), "PR dotnet/roslyn#30 · open · 1 check passed");
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CodeflowSearchesOnlyRepositoriesItsFlowsPlaceOnGitHub() => s_session.Dispatch(async Task<bool> () =>
    {
        const string AdoWpf = "https://dev.azure.com/dnceng/internal/_git/dotnet-wpf";
        const string AdoSdk = "https://dev.azure.com/dnceng/internal/_git/dotnet-sdk";
        var ado = new FakeVs
        {
            Subscriptions = JsonList(
                // An Azure DevOps source can flow into a GitHub repository.
                Sub(AdoWpf, "https://github.com/dotnet/roslyn", "C"),
                // The same name on GitHub, so where dnceng/dotnet-wpf is can't be told.
                Sub("https://github.com/dotnet/arcade", "https://github.com/dnceng/dotnet-wpf", "C"),
                Sub("https://github.com/dotnet/roslyn", AdoSdk, "C"),
                Sub("https://github.com/dotnet/roslyn", "https://example.com/other/repo", "C"),
                // A repository in Azure DevOps still has its flows to GitHub looked up.
                Sub(AdoSdk, "https://github.com/dotnet/runtime", "C")),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(5, "[main] Source code updates from dnceng/dotnet-wpf")];
        var sdkOutgoing = "repo:dotnet/runtime is:pr author:app/dotnet-maestro \"dnceng/dotnet-sdk\"";
        github.Prs[sdkOutgoing] = [CodeflowPr(6, "Update", repository: "dotnet/runtime", repositoryId: 13)];
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn", "dnceng/dotnet-wpf", "dnceng/dotnet-sdk"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await CodeflowRead(opened, "dotnet/roslyn", "dnceng/dotnet-sdk", "dnceng/dotnet-wpf");
            CollectionAssert.AreEquivalent(new[] { SearchKey(Incoming("dotnet/roslyn")), SearchKey(sdkOutgoing) },
                github.Requests.Where(request => request.StartsWith("search:", StringComparison.Ordinal)).ToArray());
            Assert.AreEqual(5, PrimaryOf(window, "dotnet/roslyn", "dnceng/dotnet-wpf", "dotnet/roslyn"));
            Assert.AreEqual(6, PrimaryOf(window, "dnceng/dotnet-sdk", "dnceng/dotnet-sdk", "dotnet/runtime"));
            Assert.AreEqual(CodeflowData.ConflictingNote, GroupOf(window, "dnceng/dotnet-wpf").Codeflow);
            Assert.IsNull(CellOf(window, "dnceng/dotnet-wpf", "dotnet/arcade", "dnceng/dotnet-wpf"));
            Assert.IsNull(CellOf(window, "dnceng/dotnet-wpf", "dnceng/dotnet-wpf", "dotnet/roslyn"));
            Assert.IsNull(CellOf(window, "dotnet/roslyn", "dotnet/roslyn", "https://example.com/other/repo"));
            Assert.IsNull(RowButton(window, "Open https://example.com/other/repo in the browser"));
            // Only the pull requests found have actions; the conflicting repository's rows have none.
            var buttons = InsertionsContent(window)!.GetVisualDescendants().OfType<Button>()
                .Select(button => Avalonia.Automation.AutomationProperties.GetName(button)).Where(name => name?.Contains("codeflow PR", StringComparison.Ordinal) == true)
                .Order(StringComparer.Ordinal).ToArray();
            CollectionAssert.AreEqual(new[]
            {
                "Add codeflow PR dotnet/roslyn#5 to a workspace", "Add codeflow PR dotnet/runtime#6 to a workspace",
                "Create a workspace from codeflow PR dotnet/roslyn#5", "Create a workspace from codeflow PR dotnet/runtime#6",
                "Open codeflow PR dotnet/roslyn#5", "Open codeflow PR dotnet/runtime#6",
            }, buttons);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CodeflowShowsASignInFailureOnceAndStillOpensAzureDevOpsTargets() => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs
        {
            Subscriptions = JsonList(
                Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/roslyn", "C"),
                Sub("https://github.com/dotnet/roslyn", $"https://bot:{AdoSentinel}@dev.azure.com/dnceng/internal/_git/dotnet-sdk?version=GBmain#top", "C"),
                Sub("https://github.com/dotnet/roslyn", "https://dnceng.visualstudio.com/DefaultCollection/internal/_git/dotnet-wpf", "C"),
                Sub("https://github.com/dotnet/roslyn", "dotnet-msbuild", "C")),
        };
        ado.Lists[s_inserter] = Roslyns(1, 2);
        var github = new FakeCodeflow { SignInFails = true };
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(30, "from dotnet/arcade")];
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitFor(() => FlowsOf(window).GitHubError is not null, window);
            await CodeflowEnded(opened, 1);
            Assert.AreEqual(1, ContentTexts(window).Count(text => text == CodeflowSignIn));
            Assert.IsNull(GroupOf(window, "dotnet/roslyn").Codeflow, "It isn't repeated for each repository.");
            Assert.AreEqual(4, FlowTexts(window).Length);
            Assert.AreEqual(2, ListRows(window).Length);
            Assert.AreEqual(DiscoveryState.Populated, opened.Page.State);
            Assert.AreEqual(0, github.Requests.Count, "Nothing is sent without a sign-in.");

            ClickRow(window, "Open dnceng/dotnet-sdk in the browser");
            await WaitFor(() => opened.Launched.Count == 1, window);
            ClickRow(window, "Open https://dnceng.visualstudio.com/DefaultCollection/internal/_git/dotnet-wpf in the browser");
            await WaitFor(() => opened.Launched.Count == 2, window);
            CollectionAssert.AreEqual(new[]
            {
                "https://dev.azure.com/dnceng/internal/_git/dotnet-sdk",
                "https://dnceng.visualstudio.com/DefaultCollection/internal/_git/dotnet-wpf",
            }, opened.Launched.Select(uri => uri.AbsoluteUri).ToArray());
            Assert.IsNull(RowButton(window, "Open dotnet-msbuild in the browser"), "A target named without an address isn't guessed.");
            Assert.AreEqual(0, github.Requests.Count);
            AssertNoSentinel(opened);

            // A refresh asks gh for a sign-in again.
            github.SignInFails = false;
            var runs = github.TokenRuns;
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 30, window);
            Assert.AreEqual(runs + 1, github.TokenRuns);
            Assert.IsNull(FlowsOf(window).GitHubError);
            CollectionAssert.DoesNotContain(ContentTexts(window), CodeflowSignIn);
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
    public Task ACodeflowFailureStaysWithItsRepository(bool rateLimited) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs
        {
            Subscriptions = JsonList(
                Sub("https://github.com/dotnet/x", "https://github.com/dotnet/a", "C"),
                Sub("https://github.com/dotnet/x", "https://github.com/dotnet/b", "C"),
                Sub("https://github.com/dotnet/x", "https://github.com/dotnet/c", "C")),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/a")] = [CodeflowPr(1, "from dotnet/x", repository: "dotnet/a", repositoryId: 41)];
        github.Prs[Incoming("dotnet/c")] = [CodeflowPr(3, "from dotnet/x", repository: "dotnet/c", repositoryId: 43)];
        var held = github.Hold(SearchKey(Incoming("dotnet/b")));
        var opened = await OpenInsertions(ado, Favorites("dotnet/a", "dotnet/b"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(held.Reached.Task);
            await CodeflowRead(opened, "dotnet/a");
            Assert.AreEqual(1, PrimaryOf(window, "dotnet/a", "dotnet/x", "dotnet/a"));
            Assert.AreEqual(CodeflowLoading, GroupOf(window, "dotnet/b").Codeflow);

            held.Answer.SetResult(rateLimited ? FakeCodeflow.RateLimited() : FakeCodeflow.Forbidden());
            await CodeflowRead(opened, "dotnet/b");
            var failure = GroupOf(window, "dotnet/b");
            Assert.IsTrue(failure.CodeflowFailed);
            Assert.StartsWith(rateLimited ? CodeflowRateLimited : CodeflowForbidden, failure.Codeflow!);
            Assert.AreEqual(1, PrimaryOf(window, "dotnet/a", "dotnet/x", "dotnet/a"), "What loaded stays.");
            Assert.IsNull(GroupOf(window, "dotnet/a").Codeflow);
            Assert.IsNull(FlowsOf(window).GitHubError);
            Assert.AreEqual(1, ListRows(window).Length);
            Assert.AreEqual(2, FlowTexts(window).Length);
            Assert.AreEqual(DiscoveryState.Populated, opened.Page.State);

            AddFavorite(window, "dotnet/c");
            await CodeflowRead(opened, "dotnet/c");
            if (rateLimited)
            {
                Assert.StartsWith(CodeflowRateLimited, GroupOf(window, "dotnet/c").Codeflow!);
                Assert.AreEqual(0, github.Count(SearchKey(Incoming("dotnet/c"))), "GitHub isn't asked again until it said to.");
            }
            else
            {
                Assert.IsNull(GroupOf(window, "dotnet/c").Codeflow);
                Assert.AreEqual(3, PrimaryOf(window, "dotnet/c", "dotnet/x", "dotnet/c"));
            }
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CodeflowPullRequestsOpenAndGoToWorkspacesThroughTheWindow() => s_session.Dispatch(async Task<bool> () =>
    {
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", []);
        var ado = new FakeVs { Subscriptions = JsonList(Sub("https://github.com/dotnet/arcade", "https://github.com/else/renamed", "C")) };
        ado.Lists[s_inserter] = Roslyns(1);
        var github = new FakeCodeflow();
        github.Prs[Incoming("else/renamed")] = [CodeflowPr(42, "[main] Update dependencies from dotnet/arcade", repository: "else/renamed", repositoryId: 901)];
        var gh = new TargetGitHub();
        var opened = await OpenInsertions(ado, Favorites("else/renamed"), height: 3000, github: github, reviews: gh.Service(),
            catalog: new WorkspaceCatalog([], [dest]));
        try
        {
            var window = opened.Window;
            const string Name = "codeflow PR else/renamed#42";
            // A catalog with a workspace opens on it, so the page is chosen.
            SelectDestination(window, opened.Page.Name);
            await opened.Page.CurrentLoad;
            await WaitFor(() => RowButton(window, $"Open {Name}") is not null, window);

            ClickRow(window, $"Open {Name}");
            await WaitFor(() => TargetViewShown(window), window);
            var lookups = gh.Commands.Select(command => command.Split('|')[1]).Where(command => command.StartsWith("gh api", StringComparison.Ordinal)).ToArray();
            Assert.AreEqual("gh api --hostname github.com repositories/901", lookups[0], "It's found by its repository's ID.");
            Assert.IsEmpty(opened.Launched, "A GitHub pull request opens in the app.");
            opened.Tokens.Next("x");
            ClickShownDestination(window);
            await WaitFor(() => !TargetViewShown(window) && RowButton(window, $"Add {Name} to a workspace") is not null, window);

            CollectionAssert.AreEqual(new[] { "Dest" }, await AddFromRowAsync(window, Name, "Dest"));
            await WaitFor(() => Saved(opened.Database).Workspaces.Single().Items.Any(item => item.Number == 42), window);
            await AssertPrShown(window, Name, 42, new("Added pull request else/renamed#42 to Dest.", Pending: false, Failed: false));
            await AddFromRowAsync(window, Name, "Dest");
            await AssertPrShown(window, Name, 42, new("Pull request else/renamed#42 is already in Dest.", Pending: false, Failed: false));
            var saved = Saved(opened.Database);
            var repository = saved.Repositories.Single();
            Assert.AreEqual(901L, repository.GitHubId);
            // The shared handoff also adds issues the pull request links, as for every page.
            CollectionAssert.IsSubsetOf(new (WorkspaceItemKind, Guid?, int?)[]
                { (WorkspaceItemKind.Repository, repository.Id, null), (WorkspaceItemKind.PullRequest, repository.Id, 42) },
                Items(saved, dest.Id));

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

    /// <summary>
    /// A pull request's checks as GitHub answers a node query for it: no rollup without <paramref name="runs"/>, and no page
    /// information when <paramref name="more"/> is null.
    /// </summary>
    private static JsonNode ChecksNode(string id, string? runs, bool? more = false)
    {
        var contexts = new JsonObject { ["nodes"] = runs is null ? null : JsonNode.Parse(runs) };
        if (more is { } next)
            contexts["pageInfo"] = new JsonObject { ["hasNextPage"] = next };
        return new JsonObject
        {
            ["id"] = id,
            ["commits"] = new JsonObject
            {
                ["nodes"] = new JsonArray(new JsonObject
                {
                    ["commit"] = new JsonObject
                    {
                        ["statusCheckRollup"] = runs is null ? null : new JsonObject { ["contexts"] = contexts },
                    },
                }),
            },
        };
    }

    /// <summary>A response with what GitHub could answer and the errors it tied to the rest.</summary>
    private static HttpResponseMessage Partial(JsonObject data, params string[] errors) =>
        Json($$"""{"data":{{data.ToJsonString()}},"errors":[{{string.Join(",", errors)}}]}""");

    private static FakeVs ArcadeAndRazorIntoRoslyn()
    {
        var ado = new FakeVs
        {
            Subscriptions = JsonList(
                Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/roslyn", "C"),
                Sub("https://github.com/dotnet/razor", "https://github.com/dotnet/roslyn", "C")),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        return ado;
    }

    [TestMethod]
    public Task CodeflowShowsWhatGitHubAnsweredBesideErrorsItTiedToTheRest() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        var arcade = CodeflowId("dotnet/roslyn", 30);
        github.Respond = key =>
        {
            if (key == SearchKey(Incoming("dotnet/roslyn")))
            {
                return Partial(new JsonObject
                {
                    ["s0"] = new JsonObject
                    {
                        ["nodes"] = new JsonArray(
                            null,
                            JsonNode.Parse(CodeflowPr(30, "from dotnet/arcade")),
                            // What GitHub could fill in of a pull request whose repository it couldn't.
                            new JsonObject { ["id"] = CodeflowId("dotnet/roslyn", 99), ["number"] = 99, ["title"] = "from dotnet/arcade", ["repository"] = null },
                            JsonNode.Parse(CodeflowPr(40, "from dotnet/razor"))),
                    },
                },
                """{"type":"FORBIDDEN","path":["s0","nodes",0],"message":"Resource not accessible by integration"}""",
                """{"type":"FORBIDDEN","path":["s0","nodes",2,"repository"],"message":"Resource not accessible by integration"}""");
            }
            if (key.StartsWith("checks:", StringComparison.Ordinal))
            {
                var ids = key["checks:".Length..].Split(',');
                var missing = Array.IndexOf(ids, arcade);
                return Partial(new JsonObject
                {
                    ["n"] = new JsonArray([.. ids.Select(id => id == arcade ? null
                        : ChecksNode(id, """[{"status":"COMPLETED","conclusion":"SUCCESS"}]"""))]),
                },
                $$"""{"type":"NOT_FOUND","path":["n",{{missing}}],"message":"Could not resolve to a node with the global id of '{{arcade}}'"}""");
            }
            return null;
        };
        var opened = await OpenInsertions(ArcadeAndRazorIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await CodeflowRead(opened, "dotnet/roslyn");
            Assert.IsNull(GroupOf(window, "dotnet/roslyn").Codeflow, "What GitHub answered isn't a failure.");
            Assert.AreEqual(30, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            Assert.AreEqual(0, CellOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn")!.MoreOpen, "#99 wasn't answered.");
            Assert.AreEqual(40, PrimaryOf(window, "dotnet/roslyn", "dotnet/razor", "dotnet/roslyn"));
            var texts = ContentTexts(window);
            CollectionAssert.Contains(texts, "PR dotnet/roslyn#30 · open · Checks unavailable", string.Join("\n", texts));
            CollectionAssert.Contains(texts, "PR dotnet/roslyn#40 · open · 1 check passed");
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("untied")]
    [DataRow("search")]
    [DataRow("alias")]
    [DataRow("checks")]
    [DataRow("short")]
    public Task CodeflowErrorsThatLeaveAnAnswerUnaccountedForFailItsRepository(string failure) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        var pr = JsonNode.Parse(CodeflowPr(30, "from dotnet/arcade"));
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(30, "from dotnet/arcade")];
        github.Respond = key =>
        {
            if (key == SearchKey(Incoming("dotnet/roslyn")))
            {
                return failure switch
                {
                    // Tied to nothing in the query, so what it lost can't be told.
                    "untied" => Partial(new JsonObject { ["s0"] = new JsonObject { ["nodes"] = new JsonArray(pr) } },
                        """{"type":"INTERNAL","message":"Something went wrong"}"""),
                    // The whole search went unanswered.
                    "search" => Partial(new JsonObject { ["s0"] = null },
                        """{"type":"SERVICE_UNAVAILABLE","path":["s0"],"message":"Search timed out"}"""),
                    "alias" => Partial(new JsonObject { ["s0"] = new JsonObject { ["nodes"] = new JsonArray(pr) } },
                        """{"type":"NOT_FOUND","path":["s1","nodes",0],"message":"Not found"}"""),
                    _ => null,
                };
            }
            if (key.StartsWith("checks:", StringComparison.Ordinal))
            {
                var id = key["checks:".Length..];
                return failure switch
                {
                    // An error on the list rather than on one of its pull requests.
                    "checks" => Partial(new JsonObject { ["n"] = new JsonArray(ChecksNode(id, "[]")) },
                        """{"type":"INTERNAL","path":["n"],"message":"Something went wrong"}"""),
                    "short" => Json("""{"data":{"n":[]}}"""),
                    _ => null,
                };
            }
            return null;
        };
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await CodeflowRead(opened, "dotnet/roslyn");
            var group = GroupOf(window, "dotnet/roslyn");
            Assert.IsTrue(group.CodeflowFailed, group.Codeflow);
            Assert.StartsWith("Couldn't load codeflow PRs.", group.Codeflow!);
            Assert.IsNull(CellOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            Assert.AreEqual(1, ListRows(window).Length, "Insertions still show.");
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CodeflowReadsTheChecksOfMoreThanAHundredPullRequestsInBatches() => s_session.Dispatch(async Task<bool> () =>
    {
        string[] targets = [.. Enumerable.Range(0, CodeflowData.ChecksBatch + 1).Select(i => $"dotnet/t{i}")];
        var ado = new FakeVs { Subscriptions = JsonList([.. targets.Select(target => Sub("https://github.com/dotnet/roslyn", $"https://github.com/{target}", "C"))]) };
        ado.Lists[s_inserter] = Roslyns(1);
        var github = new FakeCodeflow();
        github.Respond = key => key.StartsWith("search:", StringComparison.Ordinal)
            ? FakeCodeflow.Search([.. key["search:".Length..].Split('|').Select(query => Regex.Matches(query, @"repo:(dotnet/t\d+)")
                .Select(match => CodeflowPr(1, "Update from dotnet/roslyn", repository: match.Groups[1].Value,
                    repositoryId: 1000 + int.Parse(match.Groups[1].Value["dotnet/t".Length..], CultureInfo.InvariantCulture))).ToArray())])
            : null;
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 30000, github: github);
        try
        {
            await CodeflowRead(opened, "dotnet/roslyn");
            var window = opened.Window;
            Assert.IsNull(GroupOf(window, "dotnet/roslyn").Codeflow);
            var batches = github.Requests.Where(request => request.StartsWith("checks:", StringComparison.Ordinal))
                .Select(request => request["checks:".Length..].Split(',')).ToArray();
            Assert.IsTrue(batches.All(batch => batch.Length <= CodeflowData.ChecksBatch), string.Join(",", batches.Select(batch => batch.Length)));
            Assert.AreEqual(targets.Length, batches.SelectMany(batch => batch).Distinct().Count());
            foreach (var target in targets)
                Assert.AreEqual("No checks", CellOf(window, "dotnet/roslyn", "dotnet/roslyn", target)!.Checks, target);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    /// <summary>The roslyn favorite with one flow from arcade, whose pull requests the test answers.</summary>
    private static FakeVs ArcadeIntoRoslyn()
    {
        var ado = new FakeVs { Subscriptions = JsonList(Arcade()) };
        ado.Lists[s_inserter] = Roslyns(1);
        return ado;
    }

    private static HttpResponseMessage ArcadePr(int number) => FakeCodeflow.Search([CodeflowPr(number, "from dotnet/arcade")]);

    /// <summary>Refreshes while the next read is held, and checks it shows the earlier result it kept, if any.</summary>
    private async Task AssertKept(InsertionsWindow opened, int? kept)
    {
        var next = opened.GitHub.Hold(SearchKey(Incoming("dotnet/roslyn")));
        opened.Tokens.Next("x");
        await RefreshInsertions(opened);
        await WaitForSignal(next.Reached.Task);
        await IdleAsync(opened.Window);
        Assert.AreEqual(kept is null ? CodeflowLoading : CodeflowRefreshing, GroupOf(opened.Window, "dotnet/roslyn").Codeflow);
        Assert.AreEqual(kept, PrimaryOf(opened.Window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
        next.Answer.SetResult(null);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task CodeflowOfARemovedFavoriteIsNeverShownOrKept(bool oldFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        var old = github.Hold(SearchKey(Incoming("dotnet/roslyn")));
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(old.Reached.Task);
            ClickRow(window, "Remove favorite dotnet/roslyn");
            var replacement = github.Hold(SearchKey(Incoming("dotnet/roslyn")));
            AddFavorite(window, "dotnet/roslyn");
            await WaitForSignal(replacement.Reached.Task);
            if (oldFirst)
            {
                old.Answer.SetResult(ArcadePr(1));
                await CodeflowEnded(opened, 1);
                Assert.AreEqual(CodeflowLoading, GroupOf(window, "dotnet/roslyn").Codeflow);
                Assert.IsNull(CellOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
                replacement.Answer.SetResult(ArcadePr(2));
                await CodeflowEnded(opened, 2);
            }
            else
            {
                replacement.Answer.SetResult(ArcadePr(2));
                await CodeflowEnded(opened, 1);
                Assert.AreEqual(2, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
                old.Answer.SetResult(ArcadePr(1));
                await CodeflowEnded(opened, 2);
            }
            Assert.AreEqual(2, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            Assert.IsNull(GroupOf(window, "dotnet/roslyn").Codeflow);
            await AssertKept(opened, 2);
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
    public Task CodeflowOfReplacedContentIsNeverShownOrKept(bool oldFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        var old = github.Hold(SearchKey(Incoming("dotnet/roslyn")));
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(old.Reached.Task);
            var earlier = InsertionsContent(window);
            var replacement = github.Hold(SearchKey(Incoming("dotnet/roslyn")));
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            await WaitForSignal(replacement.Reached.Task);
            Assert.AreNotSame(earlier, InsertionsContent(window));
            if (oldFirst)
            {
                old.Answer.SetResult(ArcadePr(1));
                await CodeflowEnded(opened, 1);
                Assert.AreEqual(CodeflowLoading, GroupOf(window, "dotnet/roslyn").Codeflow);
                Assert.IsNull(CellOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
                replacement.Answer.SetResult(ArcadePr(2));
                await CodeflowEnded(opened, 2);
            }
            else
            {
                replacement.Answer.SetResult(ArcadePr(2));
                await CodeflowEnded(opened, 1);
                Assert.AreEqual(2, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
                old.Answer.SetResult(ArcadePr(1));
                await CodeflowEnded(opened, 2);
            }
            Assert.AreEqual(2, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            await AssertKept(opened, 2);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CodeflowReadWhileSettingsCoversThePageIsDroppedAndReadAgain() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        var covered = github.Hold(SearchKey(Incoming("dotnet/roslyn")));
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(covered.Reached.Task);
            ToggleSettings(window, open: true);
            covered.Answer.SetResult(ArcadePr(1));
            await CodeflowEnded(opened, 1);

            var again = github.Hold(SearchKey(Incoming("dotnet/roslyn")));
            opened.Tokens.Next("x");
            ToggleSettings(window, open: false);
            await WaitForSignal(again.Reached.Task);
            await IdleAsync(window);
            Assert.AreEqual(CodeflowLoading, GroupOf(window, "dotnet/roslyn").Codeflow, "What the covered read found wasn't kept.");
            Assert.IsNull(CellOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            again.Answer.SetResult(ArcadePr(2));
            await CodeflowEnded(opened, 2);
            Assert.AreEqual(2, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            Assert.AreEqual(2, github.Searches);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    /// <summary>
    /// Every favorite whose flows are searched on GitHub shows what it read or why it hasn't, beside its flows or, for a
    /// failed sign-in, once above them all.
    /// </summary>
    private static void AssertEveryFavoriteShowsItsCodeflow(ReviewWindow window)
    {
        var items = ListItems(window);
        var header = items.OfType<InsertionsProvider.FlowsHeader>().Single();
        foreach (var group in items.OfType<FlowsGroup>().Where(group => !group.Unnamed))
        {
            var cells = items.OfType<FlowsRow>().Where(row => row.Repository == group.Repository).Select(row => row.Codeflow);
            Assert.IsTrue(group.Codeflow is not null || cells.Any(cell => cell is not null) || header.GitHubError is not null,
                $"{group.Repository} shows neither codeflow PRs nor why.");
        }
    }

    /// <summary>The favorite's search answered while the page was covered, and is read again when the return keeps the content.</summary>
    private const string AnsweredWhileCovered = "covered";

    /// <summary>The favorite's search answered once the page was shown again, before its refresh ended.</summary>
    private const string AnsweredBeforeRefresh = "before refresh";

    /// <summary>The favorite's search answered once the page's refresh had ended.</summary>
    private const string AnsweredAfterRefresh = "after refresh";

    [TestMethod]
    [DataRow("settings", AnsweredWhileCovered, false)]    [DataRow("item", AnsweredWhileCovered, false)]
    [DataRow("settings", AnsweredWhileCovered, true)]
    [DataRow("settings", AnsweredBeforeRefresh, false)]
    [DataRow("settings", AnsweredAfterRefresh, false)]
    [DataRow("item", AnsweredAfterRefresh, false)]
    public Task CodeflowAnsweredWhileThePageIsCoveredIsReadAgainWhenTheReturnKeepsTheContent(string cover, string answered, bool renderFails) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        var first = github.Hold(SearchKey(Incoming("dotnet/roslyn")));
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "W", []);
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github,
            catalog: cover == "item" ? WorkspaceCatalog.Empty.AddWorkspace(workspace) : null);
        try
        {
            var window = opened.Window;
            if (cover == "item")
            {
                // A window with a workspace opens on it, so the page is chosen first.
                SelectDestination(window, opened.Page.Name);
                await opened.Page.CurrentLoad;
            }
            await WaitForSignal(first.Reached.Task);
            await IdleAsync(window);
            var content = InsertionsContent(window);
            AssertEveryFavoriteShowsItsCodeflow(window);
            if (cover == "item")
                SelectWorkspace(window, workspace.Id);
            else
                ToggleSettings(window, open: true);
            await IdleAsync(window);
            Assert.IsFalse(content!.IsEffectivelyVisible);

            CodeflowHold? second = null;
            if (answered == AnsweredWhileCovered)
            {
                first.Answer.SetResult(ArcadePr(1));
                await CodeflowEnded(opened, 1);
                Assert.AreEqual(CodeflowLoading, GroupOf(window, "dotnet/roslyn").Codeflow, "What the covered read found wasn't kept.");
                Assert.IsNull(CellOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
                second = github.Hold(SearchKey(Incoming("dotnet/roslyn")));
            }

            // Held, so the page shows the content it had while refreshing, then keeps it: the refresh fails, or what it
            // loaded can't be shown.
            opened.Provider.RenderThrowsForTesting = renderFails;
            var refresh = opened.Tokens.Next("x", gated: true, error: renderFails ? null : new AdoFailureException(AdoFailure.Expired))!;
            if (cover == "item")
                SelectDestination(window, opened.Page.Name);
            else
                ToggleSettings(window, open: false);
            await IdleAsync(window);
            Assert.AreEqual(DiscoveryState.Refreshing, opened.Page.State);
            Assert.AreSame(content, InsertionsContent(window));
            AssertEveryFavoriteShowsItsCodeflow(window);
            if (answered == AnsweredBeforeRefresh)
            {
                first.Answer.SetResult(ArcadePr(1));
                await CodeflowEnded(opened, 1);
                Assert.AreEqual(1, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            }
            refresh.SetResult();
            await opened.Page.CurrentLoad;
            await IdleAsync(window);
            Assert.AreEqual(DiscoveryState.Stale, opened.Page.State);
            Assert.AreSame(content, InsertionsContent(window));
            if (renderFails)
                Assert.AreEqual(AzureDevOpsText.RenderFailed, opened.Page.Error);
            AssertEveryFavoriteShowsItsCodeflow(window);

            if (second is not null)
            {
                await WaitForSignal(second.Reached.Task);
                await IdleAsync(window);
                Assert.AreEqual(CodeflowLoading, GroupOf(window, "dotnet/roslyn").Codeflow);
                second.Answer.SetResult(ArcadePr(2));
                await CodeflowEnded(opened, 2);
            }
            else if (answered == AnsweredAfterRefresh)
            {
                // The read under way when the page was shown again carries on rather than being read again.
                Assert.AreEqual(CodeflowLoading, GroupOf(window, "dotnet/roslyn").Codeflow);
                first.Answer.SetResult(ArcadePr(1));
                await CodeflowEnded(opened, 1);
            }
            await IdleAsync(window);
            Assert.AreEqual(second is null ? 1 : 2, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            Assert.IsNull(GroupOf(window, "dotnet/roslyn").Codeflow);
            Assert.AreEqual(second is null ? 1 : 2, github.Searches);
            AssertEveryFavoriteShowsItsCodeflow(window);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    /// <summary>Arcade flowing into roslyn, razor and runtime, each with an open codeflow pull request.</summary>
    private static (FakeVs Ado, FakeCodeflow GitHub) ArcadeIntoThree()
    {
        var ado = new FakeVs
        {
            Subscriptions = JsonList(
                Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/roslyn", "C"),
                Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/razor", "C"),
                Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/runtime", "C")),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        github.Prs[Incoming("dotnet/razor")] = [CodeflowPr(8, "from dotnet/arcade", repository: "dotnet/razor", repositoryId: 12)];
        github.Prs[Incoming("dotnet/runtime")] = [CodeflowPr(9, "from dotnet/arcade", repository: "dotnet/runtime", repositoryId: 13)];
        return (ado, github);
    }

    /// <summary>Shows the content again: leaving the page and returning to it, or refreshing it, with the refresh failing.</summary>
    private static async Task ShowAgain(InsertionsWindow opened, bool leave, DiscoveryDestination? other)
    {
        var content = InsertionsContent(opened.Window);
        opened.Tokens.Next("x", error: new AdoFailureException(AdoFailure.Expired));
        if (leave)
        {
            await ShowNotifications(opened.Window, other!);
            SelectDestination(opened.Window, opened.Page.Name);
            await opened.Page.CurrentLoad;
            await IdleAsync(opened.Window);
        }
        else
        {
            await RefreshInsertions(opened);
        }
        Assert.AreEqual(DiscoveryState.Stale, opened.Page.State);
        Assert.AreSame(content, InsertionsContent(opened.Window));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task AFailedSignInIsAskedForAgainOnlyOnceTheContentIsShownAgain(bool leave) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1")]);
        var (ado, github) = ArcadeIntoThree();
        github.SignInFails = true;
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 3000, github: github, notifications: api.Provider(Time));
        try
        {
            var window = opened.Window;
            await CodeflowRead(opened, "dotnet/roslyn");
            Assert.IsNotNull(FlowsOf(window).GitHubError);
            Assert.AreEqual(1, github.TokenRuns);
            AssertEveryFavoriteShowsItsCodeflow(window);

            // While the content stays shown, its failed sign-in is the answer for favorites added to it.
            github.SignInFails = false;
            AddFavorite(window, "dotnet/razor");
            await CodeflowRead(opened, "dotnet/razor");
            Assert.AreEqual(1, github.TokenRuns, "The failed sign-in isn't asked for again.");
            Assert.AreEqual(1, ContentTexts(window).Count(text => text == CodeflowSignIn));
            Assert.IsNull(PrimaryOf(window, "dotnet/razor", "dotnet/arcade", "dotnet/razor"));
            AssertEveryFavoriteShowsItsCodeflow(window);

            await ShowAgain(opened, leave, Page(window, "Notifications"));
            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7
                && PrimaryOf(window, "dotnet/razor", "dotnet/arcade", "dotnet/razor") == 8, window);
            Assert.AreEqual(2, github.TokenRuns);
            Assert.AreEqual(1, github.Count("user"), "Every favorite shares the one new sign-in.");
            Assert.IsNull(FlowsOf(window).GitHubError);
            Assert.AreEqual(2, github.Searches);
            AssertEveryFavoriteShowsItsCodeflow(window);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task ARateLimitedSignInIsCheckedAgainOnlyOnceGitHubsWaitEnds(bool leave) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1")]);
        var (ado, github) = ArcadeIntoThree();
        var limited = true;
        github.Respond = key => limited && key == "user"
            ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromMinutes(10)) } } : null;
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 3000, github: github, notifications: api.Provider(Time));
        try
        {
            var window = opened.Window;
            await CodeflowRead(opened, "dotnet/roslyn");
            var failure = FlowsOf(window).GitHubError;
            Assert.StartsWith("GitHub asked to wait before more requests. Try again after", failure);
            Assert.AreEqual((1, 1), (github.TokenRuns, github.Count("user")));
            limited = false;

            // Shown again before GitHub's wait ends, the sign-in isn't checked, and the wait is shown as it was.
            var ended = github.Ended.Count;
            await ShowAgain(opened, leave, Page(window, "Notifications"));
            await CodeflowEnded(opened, ended + 1);
            Assert.AreEqual(failure, FlowsOf(window).GitHubError);
            Assert.AreEqual((1, 1), (github.TokenRuns, github.Count("user")));
            AssertEveryFavoriteShowsItsCodeflow(window);

            opened.Clock.Now += TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1);
            await ShowAgain(opened, leave, Page(window, "Notifications"));
            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7, window);
            Assert.IsNull(FlowsOf(window).GitHubError);
            Assert.AreEqual((2, 2), (github.TokenRuns, github.Count("user")));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public Task AFavoritesOwnFailureIsReadAgainOnlyOnceTheContentIsShownAgain(bool leave, bool rateLimited) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1")]);
        var (ado, github) = ArcadeIntoThree();
        var failing = true;
        github.Respond = key => failing && key == SearchKey(Incoming("dotnet/roslyn"))
            ? rateLimited ? FakeCodeflow.RateLimited() : FakeCodeflow.Forbidden() : null;
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 3000, github: github, notifications: api.Provider(Time));
        try
        {
            var window = opened.Window;
            var roslyn = SearchKey(Incoming("dotnet/roslyn"));
            var razor = SearchKey(Incoming("dotnet/razor"));
            await CodeflowRead(opened, "dotnet/roslyn");
            var failure = GroupOf(window, "dotnet/roslyn").Codeflow!;
            Assert.StartsWith(rateLimited ? CodeflowRateLimited : CodeflowForbidden, failure);
            AssertEveryFavoriteShowsItsCodeflow(window);
            (int Searches, int Checks) Requests() => (github.Searches, github.Checks);
            Assert.AreEqual((1, 0), Requests());
            failing = false;

            // Within the showing, a failure isn't asked again, and a rate limit holds back other favorites' reads too.
            AddFavorite(window, "dotnet/razor");
            await CodeflowRead(opened, "dotnet/razor");
            Assert.AreEqual(failure, GroupOf(window, "dotnet/roslyn").Codeflow);
            if (rateLimited)
            {
                Assert.AreEqual(failure, GroupOf(window, "dotnet/razor").Codeflow, "The same wait, to the same time.");
                Assert.AreEqual((1, 0), Requests());
            }
            else
            {
                Assert.AreEqual(8, PrimaryOf(window, "dotnet/razor", "dotnet/arcade", "dotnet/razor"));
                Assert.AreEqual((2, 1), Requests());
            }
            AssertEveryFavoriteShowsItsCodeflow(window);

            if (rateLimited)
            {
                // Shown again before GitHub's wait ends, nothing is asked of GraphQL and the wait is shown as it was.
                var ended = github.Ended.Count;
                await ShowAgain(opened, leave, Page(window, "Notifications"));
                await CodeflowEnded(opened, ended + 2);
                Assert.AreEqual(failure, GroupOf(window, "dotnet/roslyn").Codeflow);
                Assert.AreEqual(failure, GroupOf(window, "dotnet/razor").Codeflow);
                Assert.AreEqual((1, 0), Requests());
                AssertEveryFavoriteShowsItsCodeflow(window);
                opened.Clock.Now += GitHubNotificationsClient.MinimumWait + TimeSpan.FromSeconds(1);
            }

            await ShowAgain(opened, leave, Page(window, "Notifications"));
            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7
                && PrimaryOf(window, "dotnet/razor", "dotnet/arcade", "dotnet/razor") == 8, window);
            await IdleAsync(window);
            Assert.IsNull(GroupOf(window, "dotnet/roslyn").Codeflow);
            Assert.IsNull(GroupOf(window, "dotnet/razor").Codeflow);
            Assert.AreEqual(2, github.Count(roslyn), "One read of the failed favorite once shown again.");
            Assert.AreEqual(1, github.Count(razor));
            Assert.AreEqual((3, 2), Requests(), "Checks only for what each read found.");
            if (!leave)
                Assert.AreEqual(1, github.TokenRuns, "Only GitHub refusing the sign-in asks for it again.");
            AssertEveryFavoriteShowsItsCodeflow(window);

            // Favorites that read successfully aren't read again by content that's kept.
            await ShowAgain(opened, leave: false, null);
            await IdleAsync(window);
            Assert.AreEqual((3, 2), Requests());
            Assert.AreEqual(7, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task ARemovedFavoriteIsReadOnlyOnceAddedBack(bool addedBackFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(2, "from dotnet/arcade")];
        var key = SearchKey(Incoming("dotnet/roslyn"));
        var old = github.Hold(key);
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(old.Reached.Task);
            ClickRow(window, "Remove favorite dotnet/roslyn");
            await ShowAgain(opened, leave: false, null);
            Assert.AreEqual(1, github.Searches, "A removed favorite isn't read.");
            if (addedBackFirst)
            {
                var renewed = github.Hold(key);
                AddFavorite(window, "dotnet/roslyn");
                await WaitForSignal(renewed.Reached.Task);
                old.Answer.SetResult(ArcadePr(1));
                await CodeflowEnded(opened, 1);
                await IdleAsync(window);
                Assert.AreEqual(CodeflowLoading, GroupOf(window, "dotnet/roslyn").Codeflow, "The removed favorite's read doesn't answer for it.");
                Assert.IsNull(CellOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
                Assert.AreEqual(2, github.Searches);
                renewed.Answer.SetResult(null);
                await CodeflowEnded(opened, 2);
            }
            else
            {
                old.Answer.SetResult(ArcadePr(1));
                await CodeflowEnded(opened, 1);
                Assert.AreEqual(1, github.Searches);

                AddFavorite(window, "dotnet/roslyn");
                await CodeflowEnded(opened, 2);
            }
            await IdleAsync(window);
            Assert.AreEqual(2, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            Assert.IsNull(GroupOf(window, "dotnet/roslyn").Codeflow);
            Assert.AreEqual(2, github.Searches);
            AssertEveryFavoriteShowsItsCodeflow(window);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task NoMatchAmongResultsGitHubCouldNotAllReturnIsUncertain(bool full) => s_session.Dispatch(async Task<bool> () =>
    {
        var ado = new FakeVs
        {
            Subscriptions = JsonList(
                Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/roslyn", "C"),
                Sub("https://github.com/dotnet/razor", "https://github.com/dotnet/roslyn", "C"),
                Sub("https://github.com/dotnet/roslyn", "https://github.com/dotnet/t1", "C")),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var outgoing = """repo:dotnet/t1 is:pr author:app/dotnet-maestro "dotnet/roslyn" """.TrimEnd();
        var github = new FakeCodeflow();
        github.Respond = key => key == SearchKey(Incoming("dotnet/roslyn"), outgoing)
            ? Partial(new JsonObject
            {
                // The node GitHub couldn't return could have been arcade's; razor's is among those it did.
                ["s0"] = new JsonObject
                {
                    ["nodes"] = new JsonArray([null, .. Enumerable.Range(0, full ? CodeflowData.SearchSize - 1 : 1)
                        .Select(i => JsonNode.Parse(CodeflowPr(40 + i, "from dotnet/razor")))]),
                },
                ["s1"] = new JsonObject { ["nodes"] = new JsonArray() },
            },
            """{"type":"FORBIDDEN","path":["s0","nodes",0],"message":"Resource not accessible by integration"}""")
            : null;
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await CodeflowRead(opened, "dotnet/roslyn");
            Assert.IsNull(GroupOf(window, "dotnet/roslyn").Codeflow);
            var arcade = CellOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn")!;
            Assert.IsNull(arcade.Primary);
            Assert.IsTrue(arcade.Incomplete);
            Assert.AreEqual(full ? 39 + CodeflowData.SearchSize - 1 : 40, PrimaryOf(window, "dotnet/roslyn", "dotnet/razor", "dotnet/roslyn"),
                "A flow matched in a search GitHub couldn't fully return shows its pull request.");
            Assert.IsFalse(CellOf(window, "dotnet/roslyn", "dotnet/roslyn", "dotnet/t1")!.Incomplete,
                "Another search, answered in full, still found nothing.");
            var texts = ContentTexts(window);
            Assert.AreEqual(1, texts.Count(text => text == CodeflowData.IncompleteNote), string.Join("\n", texts));
            Assert.AreEqual(1, texts.Count(text => text == "No codeflow PR found."));
            Assert.IsFalse(texts.Any(text => text.StartsWith("No match in the first", StringComparison.Ordinal)));
            Assert.IsFalse(texts.Any(text => text.StartsWith("Possibly stuck", StringComparison.Ordinal)
                || text.StartsWith("PR open for a long time", StringComparison.Ordinal)));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ASignInCheckUnderWayCarriesOnThroughALoadThatKeepsTheContent() => s_session.Dispatch(async Task<bool> () =>
    {
        var (ado, github) = ArcadeIntoThree();
        var probe = github.Hold("user");
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(probe.Reached.Task);
            await FlowsSettled(window);
            // The page keeps its content through a failed refresh, and says so, while the sign-in is still being checked.
            await ShowAgain(opened, leave: false, null);
            Assert.AreEqual(CodeflowLoading, GroupOf(window, "dotnet/roslyn").Codeflow);
            AddFavorite(window, "dotnet/razor");
            await IdleAsync(window);
            probe.Answer.SetResult(null);
            await CodeflowRead(opened, "dotnet/roslyn", "dotnet/razor");
            await IdleAsync(window);
            Assert.AreEqual(7, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            Assert.AreEqual(8, PrimaryOf(window, "dotnet/razor", "dotnet/arcade", "dotnet/razor"));
            Assert.AreEqual(1, github.Count("user"), "The check under way answers for every favorite.");
            Assert.AreEqual(1, github.TokenRuns);
            Assert.AreEqual(2, github.Searches);
            AssertEveryFavoriteShowsItsCodeflow(window);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ContentARefreshReplacesReadsEachFavoriteOnceWhileTheReplacedContentsReadsAreHeld() => s_session.Dispatch(async Task<bool> () =>
    {
        var (ado, github) = ArcadeIntoThree();
        var roslyn = SearchKey(Incoming("dotnet/roslyn"));
        var razor = SearchKey(Incoming("dotnet/razor"));
        var oldRoslyn = github.Hold(roslyn);
        var oldRazor = github.Hold(razor);
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn", "dotnet/razor"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(oldRoslyn.Reached.Task);
            await WaitForSignal(oldRazor.Reached.Task);
            var content = InsertionsContent(window);

            // The new content is attached, then the page's load ends: between them, one search for each favorite.
            opened.Tokens.Next("x");
            await RefreshInsertions(opened);
            Assert.AreEqual(DiscoveryState.Populated, opened.Page.State);
            Assert.AreNotSame(content, InsertionsContent(window));
            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7
                && PrimaryOf(window, "dotnet/razor", "dotnet/arcade", "dotnet/razor") == 8, window);
            await IdleAsync(window);
            Assert.AreEqual(2, github.Count(roslyn));
            Assert.AreEqual(2, github.Count(razor));

            oldRoslyn.Answer.SetResult(ArcadePr(1));
            oldRazor.Answer.SetResult(null);
            await CodeflowEnded(opened, 4);
            await IdleAsync(window);
            Assert.AreEqual(7, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"), "The replaced content's reads show nothing.");
            Assert.AreEqual(8, PrimaryOf(window, "dotnet/razor", "dotnet/arcade", "dotnet/razor"));
            Assert.AreEqual(4, github.Searches);
            AssertEveryFavoriteShowsItsCodeflow(window);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false, true, false)]
    [DataRow(false, false, false)]
    [DataRow(true, true, false)]
    [DataRow(true, false, false)]
    [DataRow(false, false, true)]
    [DataRow(true, false, true)]
    public Task AFailureIsReadAgainOnlyAtTheNextLoadNotWhenItsReturnEnds(bool signIn, bool gitHubFirst, bool cover) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1")]);
        var github = new FakeCodeflow();
        var key = signIn ? "user" : SearchKey(Incoming("dotnet/roslyn"));
        github.Respond = request => request == key ? signIn ? FakeCodeflow.Unauthorized() : FakeCodeflow.Forbidden() : null;
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github,
            notifications: api.Provider(Time));
        try
        {
            var window = opened.Window;
            string? Shown() => signIn ? FlowsOf(window).GitHubError : GroupOf(window, "dotnet/roslyn").Codeflow;
            await CodeflowRead(opened, "dotnet/roslyn");
            var failure = Shown();
            Assert.IsNotNull(failure);
            Assert.AreEqual(1, github.Count(key));
            var ended = github.Ended.Count;

            // Shown again while the page's load keeps its content; GitHub fails before that load ends, or after.
            var held = gitHubFirst ? null : github.Hold(key);
            var refresh = opened.Tokens.Next("x", gated: true, error: new AdoFailureException(AdoFailure.Expired))!;
            if (cover)
            {
                ToggleSettings(window, open: true);
                await IdleAsync(window);
                ToggleSettings(window, open: false);
            }
            else
            {
                await ShowNotifications(window, Page(window, "Notifications"));
                SelectDestination(window, opened.Page.Name);
            }
            await IdleAsync(window);
            Assert.AreEqual(DiscoveryState.Refreshing, opened.Page.State);
            if (gitHubFirst)
            {
                await CodeflowEnded(opened, ended + 1);
                Assert.AreEqual(2, github.Count(key));
                Assert.AreEqual(failure, Shown());
            }
            else if (!cover)
            {
                await WaitForSignal(held!.Reached.Task);
            }
            else
            {
                Assert.AreEqual(1, github.Count(key), "Content that was covered, not left, is read again once the page's load ends.");
            }
            refresh.SetResult();
            await opened.Page.CurrentLoad;
            await IdleAsync(window);
            if (cover)
                await WaitForSignal(held!.Reached.Task);
            held?.Answer.SetResult(null);
            await CodeflowEnded(opened, ended + 1);
            await IdleAsync(window);
            Assert.AreEqual(DiscoveryState.Stale, opened.Page.State);
            Assert.AreEqual(2, github.Count(key), "One read again for the return, however its page's load ends.");
            Assert.AreEqual(failure, Shown());
            AssertEveryFavoriteShowsItsCodeflow(window);

            // The page's next load reads it once more.
            await ShowAgain(opened, leave: false, null);
            await CodeflowEnded(opened, ended + 2);
            await IdleAsync(window);
            Assert.AreEqual(3, github.Count(key));
            Assert.AreEqual(failure, Shown());
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AReadThatFailsAfterThePageStartsAnotherLoadIsReadAgainWhenThatLoadEnds() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        var key = SearchKey(Incoming("dotnet/roslyn"));
        var first = github.Hold(key);
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(first.Reached.Task);
            var refresh = opened.Tokens.Next("x", gated: true, error: new AdoFailureException(AdoFailure.Expired))!;
            ClickNamed(window, "DiscoveryRefresh");
            await IdleAsync(window);
            first.Answer.SetResult(FakeCodeflow.Forbidden());
            await CodeflowEnded(opened, 1);
            Assert.AreEqual(CodeflowForbidden, GroupOf(window, "dotnet/roslyn").Codeflow);

            // It started during the page's earlier load, so the load under way when it failed reads it again.
            github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
            refresh.SetResult();
            await opened.Page.CurrentLoad;
            await CodeflowEnded(opened, 2);
            Assert.AreEqual(7, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            Assert.AreEqual(2, github.Count(key));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false, "refresh")]
    [DataRow(false, "cover")]
    [DataRow(false, "leave")]
    [DataRow(true, "refresh")]
    [DataRow(true, "cover")]
    public Task ASignInGitHubRefusesIsCheckedAgainAtThePagesNextLoad(bool checks, string how) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1")]);
        var (ado, github) = ArcadeIntoThree();
        var roslyn = SearchKey(Incoming("dotnet/roslyn"));
        var razor = SearchKey(Incoming("dotnet/razor"));
        // Token1 is verified, then revoked before the search, or between the search and its checks.
        var verified = github.Hold(checks ? roslyn : "user");
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 3000, github: github, notifications: api.Provider(Time));
        try
        {
            var window = opened.Window;
            await WaitForSignal(verified.Reached.Task);
            github.Revoked["token1"] = true;
            verified.Answer.SetResult(null);
            await CodeflowRead(opened, "dotnet/roslyn");
            Assert.AreEqual(CodeflowSignIn, GroupOf(window, "dotnet/roslyn").Codeflow);
            Assert.AreEqual(checks ? 1 : 0, github.Checks);
            Assert.AreEqual((1, 1), (github.TokenRuns, github.Count("user")));

            // Until the page loads again, favorites added share the refused sign-in rather than asking again, and send nothing.
            AddFavorite(window, "dotnet/razor");
            await CodeflowRead(opened, "dotnet/razor");
            Assert.AreEqual(CodeflowSignIn, GroupOf(window, "dotnet/razor").Codeflow);
            Assert.AreEqual((1, 1), (github.TokenRuns, github.Count("user")));
            Assert.AreEqual(0, github.Count(razor));
            var refused = github.Sent.Count(sent => sent.Token == "token1");
            Assert.AreEqual(checks ? 3 : 2, refused);

            var ended = github.Ended.Count;
            switch (how)
            {
                case "refresh":
                    await ShowAgain(opened, leave: false, null);
                    break;
                case "leave":
                    await ShowAgain(opened, leave: true, Page(window, "Notifications"));
                    break;
                default:
                    ToggleSettings(window, open: true);
                    await IdleAsync(window);
                    opened.Tokens.Next("x", error: new AdoFailureException(AdoFailure.Expired));
                    ToggleSettings(window, open: false);
                    await opened.Page.CurrentLoad;
                    break;
            }
            await CodeflowEnded(opened, ended + 2);
            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7
                && PrimaryOf(window, "dotnet/razor", "dotnet/arcade", "dotnet/razor") == 8, window);
            Assert.IsNull(GroupOf(window, "dotnet/roslyn").Codeflow);
            Assert.IsNull(GroupOf(window, "dotnet/razor").Codeflow);
            Assert.AreEqual((2, 2), (github.TokenRuns, github.Count("user")), "One new sign-in, shared.");
            Assert.AreEqual(refused, github.Sent.Count(sent => sent.Token == "token1"), "Nothing more is sent with the refused token.");
            var renewed = github.Sent.SkipWhile(sent => sent.Token != "token2").ToArray();
            Assert.IsTrue(renewed.All(sent => sent.Token == "token2"), string.Join(", ", github.Sent));
            Assert.AreEqual(1, renewed.Count(sent => sent.Key == roslyn));
            Assert.AreEqual(1, renewed.Count(sent => sent.Key == razor));
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("settings")]
    [DataRow("item")]
    public Task ASignInRefusedWhileThePageIsCoveredIsCheckedAgainOnReturn(string cover) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        var key = SearchKey(Incoming("dotnet/roslyn"));
        var search = github.Hold(key);
        var workspace = new WorkspaceRecord(Guid.NewGuid(), "W", []);
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github,
            catalog: cover == "item" ? WorkspaceCatalog.Empty.AddWorkspace(workspace) : null);
        try
        {
            var window = opened.Window;
            if (cover == "item")
            {
                SelectDestination(window, opened.Page.Name);
                await opened.Page.CurrentLoad;
            }
            await WaitForSignal(search.Reached.Task);
            if (cover == "item")
                SelectWorkspace(window, workspace.Id);
            else
                ToggleSettings(window, open: true);
            await IdleAsync(window);

            // GitHub refuses token1 while the page is covered, so what the read found isn't shown, and the user signs in again.
            github.Revoked["token1"] = true;
            search.Answer.SetResult(FakeCodeflow.Unauthorized());
            await CodeflowEnded(opened, 1);
            Assert.AreEqual((1, 1), (github.TokenRuns, github.Count("user")));

            var refresh = opened.Tokens.Next("x", gated: true, error: new AdoFailureException(AdoFailure.Expired))!;
            if (cover == "item")
                SelectDestination(window, opened.Page.Name);
            else
                ToggleSettings(window, open: false);
            await IdleAsync(window);
            refresh.SetResult();
            await opened.Page.CurrentLoad;
            await CodeflowEnded(opened, 2);
            await IdleAsync(window);
            Assert.AreEqual(7, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            Assert.IsNull(GroupOf(window, "dotnet/roslyn").Codeflow);
            Assert.AreEqual((2, 2), (github.TokenRuns, github.Count("user")));
            CollectionAssert.AreEqual(new (string, string?)[] { ("user", "token1"), (key, "token1"), ("user", "token2"), (key, "token2"), },
                github.Sent.Where(sent => !sent.Key.StartsWith("checks:", StringComparison.Ordinal)).ToArray());
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ARefusalOnlyMakesTheSignInItsReadUsedBeAskedForAgain() => s_session.Dispatch(async Task<bool> () =>
    {
        var (ado, github) = ArcadeIntoThree();
        var roslyn = SearchKey(Incoming("dotnet/roslyn"));
        var razor = SearchKey(Incoming("dotnet/razor"));
        var roslynHeld = github.Hold(roslyn);
        var razorHeld = github.Hold(razor);
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn", "dotnet/razor"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(roslynHeld.Reached.Task);
            await WaitForSignal(razorHeld.Reached.Task);
            github.Revoked["token1"] = true;
            razorHeld.Answer.SetResult(FakeCodeflow.Unauthorized());
            await CodeflowRead(opened, "dotnet/razor");
            Assert.AreEqual(CodeflowSignIn, GroupOf(window, "dotnet/razor").Codeflow);

            // The page's next load asks for a new sign-in for razor; roslyn's read with the refused one is still under way.
            await ShowAgain(opened, leave: false, null);
            await WaitFor(() => PrimaryOf(window, "dotnet/razor", "dotnet/arcade", "dotnet/razor") == 8, window);
            Assert.AreEqual((2, 2), (github.TokenRuns, github.Count("user")));
            Assert.AreEqual(1, github.Count(roslyn));

            // GitHub refusing the earlier sign-in for roslyn leaves the newer one alone.
            var ended = github.Ended.Count;
            roslynHeld.Answer.SetResult(FakeCodeflow.Unauthorized());
            await CodeflowEnded(opened, ended + 1);
            Assert.AreEqual(CodeflowSignIn, GroupOf(window, "dotnet/roslyn").Codeflow);
            AddFavorite(window, "dotnet/runtime");
            await WaitFor(() => PrimaryOf(window, "dotnet/runtime", "dotnet/arcade", "dotnet/runtime") == 9, window);
            Assert.AreEqual((2, 2), (github.TokenRuns, github.Count("user")));

            ended = github.Ended.Count;
            await ShowAgain(opened, leave: false, null);
            await CodeflowEnded(opened, ended + 1);
            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7, window);
            Assert.AreEqual((2, 2), (github.TokenRuns, github.Count("user")), "Roslyn reads again with the newer sign-in.");
            Assert.AreEqual((roslyn, "token2"), github.Sent.Last(sent => sent.Key == roslyn));
            Assert.AreEqual(2, github.Count(roslyn));
            AssertEveryFavoriteShowsItsCodeflow(window);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task InsertionsAndFlowsShowWhileCodeflowWaitsForGitHub() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        var probe = github.Hold("user");
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(probe.Reached.Task);
            await FlowsSettled(window);
            Assert.AreEqual(DiscoveryState.Populated, opened.Page.State);
            Assert.AreEqual(1, ListRows(window).Length);
            Assert.AreEqual(1, FlowTexts(window).Length);
            Assert.AreEqual(CodeflowLoading, GroupOf(window, "dotnet/roslyn").Codeflow);
            probe.Answer.SetResult(null);
            await CodeflowEnded(opened, 1);
            Assert.AreEqual(7, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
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
    public Task FavoritesASignInFailureStoppedAreReadAgainOnceShownAgain(bool failRefresh) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1")]);
        var ado = new FakeVs
        {
            Subscriptions = JsonList(
                Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/roslyn", "C"),
                Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/razor", "C"),
                Sub("https://github.com/dotnet/arcade", "https://github.com/dotnet/runtime", "C")),
        };
        ado.Lists[s_inserter] = Roslyns(1);
        var github = new FakeCodeflow { SignInFails = true };
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        github.Prs[Incoming("dotnet/razor")] = [CodeflowPr(8, "from dotnet/arcade", repository: "dotnet/razor", repositoryId: 12)];
        github.Prs[Incoming("dotnet/runtime")] = [CodeflowPr(9, "from dotnet/arcade", repository: "dotnet/runtime", repositoryId: 13)];
        var opened = await OpenInsertions(ado, Favorites("dotnet/roslyn"), height: 3000, github: github, notifications: api.Provider(Time));
        try
        {
            var window = opened.Window;
            var insertions = opened.Page;
            await CodeflowRead(opened, "dotnet/roslyn");
            Assert.IsNotNull(FlowsOf(window).GitHubError);
            Assert.AreEqual(1, github.TokenRuns);

            // While the content stays shown, its failed sign-in is the answer for favorites added to it.
            AddFavorite(window, "dotnet/razor");
            await CodeflowRead(opened, "dotnet/razor");
            Assert.AreEqual(1, github.TokenRuns, "The failed sign-in isn't asked for again.");
            Assert.AreEqual(1, ContentTexts(window).Count(text => text == CodeflowSignIn));
            Assert.IsNull(PrimaryOf(window, "dotnet/razor", "dotnet/arcade", "dotnet/razor"));

            await ShowNotifications(window, Page(window, "Notifications"));
            github.SignInFails = false;
            var probe = github.Hold("user");
            // Held, so the page shows the content it had rather than new content while its sign-in is asked for again.
            var refresh = opened.Tokens.Next("x", gated: true, error: failRefresh ? new AdoFailureException(AdoFailure.Expired) : null)!;
            SelectDestination(window, insertions.Name);
            Assert.AreEqual(DiscoveryState.Refreshing, insertions.State);
            await WaitForSignal(probe.Reached.Task);
            Assert.AreEqual(2, github.TokenRuns);
            AddFavorite(window, "dotnet/runtime");
            probe.Answer.SetResult(null);
            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7
                && PrimaryOf(window, "dotnet/razor", "dotnet/arcade", "dotnet/razor") == 8
                && PrimaryOf(window, "dotnet/runtime", "dotnet/arcade", "dotnet/runtime") == 9, window);
            Assert.IsNull(FlowsOf(window).GitHubError);
            Assert.AreEqual(1, github.Count("user"), "Every favorite shares the one new sign-in.");

            refresh.SetResult();
            await insertions.CurrentLoad;
            await IdleAsync(window);
            if (failRefresh)
            {
                // The page keeps the content it had, with what its favorites read.
                Assert.AreEqual(7, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
                Assert.AreEqual(8, PrimaryOf(window, "dotnet/razor", "dotnet/arcade", "dotnet/razor"));
            }
            else
            {
                await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7
                    && PrimaryOf(window, "dotnet/razor", "dotnet/arcade", "dotnet/razor") == 8, window);
            }
            Assert.IsNull(FlowsOf(window).GitHubError);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    /// <summary>Every state each page passes through, so a reset to <see cref="DiscoveryState.Idle"/> can't go unseen.</summary>
    private static List<DiscoveryState> States(DiscoveryDestination page)
    {
        var states = new List<DiscoveryState>();
        page.Changed += changed => states.Add(changed.State);
        return states;
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task CodeflowAndNotificationsVerifyingTheSameAccountResetNothing(bool codeflowFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1")]);
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        var probe = codeflowFirst ? null : github.Hold("user");
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github,
            notifications: api.Provider(Time));
        try
        {
            var window = opened.Window;
            var insertions = opened.Page;
            var notifications = Page(window, "Notifications");
            if (codeflowFirst)
                await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7, window);
            else
                await WaitForSignal(probe!.Reached.Task);
            var epoch = window.AccountEpochForTesting;
            var (insertionsSnapshot, insertionsAt) = (insertions.Snapshot, insertions.LoadedAt);
            var insertionStates = States(insertions);
            var notificationStates = States(notifications);

            await ShowNotifications(window, notifications);
            Assert.AreEqual(DiscoveryState.Populated, notifications.State);
            if (!codeflowFirst)
            {
                // The probe of content that's no longer shown reports nothing.
                probe!.Answer.SetResult(null);
                await CodeflowEnded(opened, 1);
            }
            Assert.AreEqual(epoch, window.AccountEpochForTesting);
            Assert.AreSame(insertionsSnapshot, insertions.Snapshot);
            Assert.AreEqual(insertionsAt, insertions.LoadedAt);
            var (notificationsSnapshot, notificationsAt) = (notifications.Snapshot, notifications.LoadedAt);
            Assert.AreEqual(1, api.Sent.Count(url => url == "https://api.github.com/user"));
            Assert.AreEqual(1, api.Sent.Count(url => url == FakeNotificationsApi.Page(1)));

            // The content shown again while its page refreshes reads what its leaving dropped, and asks for the visit's sign-in,
            // which is held until the refreshed content has replaced it. The refreshed content shares that sign-in, so it's
            // answered before the refreshed content can search. Its search is held too, so what it shows can't be mistaken
            // for a result kept from before.
            var refresh = opened.Tokens.Next("x", gated: true)!;
            var reattached = codeflowFirst ? null : github.Hold("user");
            var search = github.Hold(SearchKey(Incoming("dotnet/roslyn")));
            SelectDestination(window, insertions.Name);
            Assert.AreEqual(DiscoveryState.Refreshing, insertions.State, "Returning refreshes what it showed rather than loading anew.");
            if (reattached is not null)
                await WaitForSignal(reattached.Reached.Task);
            refresh.SetResult();
            await insertions.CurrentLoad;
            reattached?.Answer.SetResult(null);
            await WaitForSignal(search.Reached.Task);
            await IdleAsync(window);
            Assert.AreEqual(codeflowFirst ? CodeflowRefreshing : CodeflowLoading, GroupOf(window, "dotnet/roslyn").Codeflow);
            var ended = github.Ended.Count;
            search.Answer.SetResult(null);
            await CodeflowEnded(opened, ended + 1);
            Assert.IsNull(GroupOf(window, "dotnet/roslyn").Codeflow, "The refreshed content's read finished.");
            Assert.AreEqual(7, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"), "The visit's probe reported.");
            Assert.AreEqual(epoch, window.AccountEpochForTesting);
            Assert.AreSame(notificationsSnapshot, notifications.Snapshot);
            Assert.AreEqual(notificationsAt, notifications.LoadedAt);
            CollectionAssert.DoesNotContain(insertionStates, DiscoveryState.Idle);
            CollectionAssert.DoesNotContain(notificationStates, DiscoveryState.Idle);
            Assert.AreEqual(1, api.Sent.Count(url => url == "https://api.github.com/user"), "Notifications didn't load again.");
            Assert.AreEqual(1, api.Sent.Count(url => url == FakeNotificationsApi.Page(1)));
            // Each visit verifies its sign-in once, and content replacing what it was asked for shares it; only shown content
            // searches.
            Assert.AreEqual(2, github.Count("user"));
            Assert.AreEqual(codeflowFirst ? 2 : 1, github.Searches);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ACodeflowProbeOfAnotherAccountResetsEveryPageEvenWhenItsSearchFails() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1")]);
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github,
            notifications: api.Provider(Time));
        try
        {
            var window = opened.Window;
            var notifications = Page(window, "Notifications");
            await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7, window);
            await ShowNotifications(window, notifications);
            Assert.IsNotNull(notifications.Snapshot);

            github.AccountId = 2;
            github.Respond = key => key.StartsWith("search:", StringComparison.Ordinal) ? FakeCodeflow.Forbidden() : null;
            var probe = github.Hold("user");
            // One token for showing the page again, and one for loading it after the reset.
            opened.Tokens.Next("x");
            opened.Tokens.Next("x");
            SelectDestination(window, opened.Page.Name);
            await WaitForSignal(probe.Reached.Task);
            var epoch = window.AccountEpochForTesting;
            Assert.IsNotNull(notifications.Snapshot);
            probe.Answer.SetResult(null);
            await WaitFor(() => window.AccountEpochForTesting == epoch + 1, window);
            Assert.IsNull(notifications.Snapshot, "Notifications of the earlier account are gone.");
            Assert.IsNull(notifications.LoadedAt);
            Assert.AreEqual(DiscoveryState.Idle, notifications.State);

            await WaitFor(() => InsertionsContent(window) is not null && ListItems(window).OfType<FlowsGroup>().Any(group => group.Codeflow == CodeflowForbidden), window);
            await IdleAsync(window);
            Assert.AreEqual(CodeflowForbidden, GroupOf(window, "dotnet/roslyn").Codeflow);
            Assert.IsNull(CellOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"), "Nothing of the earlier account is shown.");
            Assert.AreEqual(epoch + 1, window.AccountEpochForTesting);

            // Notifications verifying the same account as codeflow reported doesn't reset again.
            api.On("https://api.github.com/user", () => FakeNotificationsApi.Json("""{"id":2,"login":"user2"}"""));
            api.On(FakeNotificationsApi.Page(1), () => FakeNotificationsApi.Json($"[{FakeNotificationsApi.Thread("2")}]"));
            await ShowNotifications(window, notifications);
            Assert.AreEqual(DiscoveryState.Populated, notifications.State);
            Assert.AreEqual(epoch + 1, window.AccountEpochForTesting);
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
    public Task AStaleCodeflowProbeOfAnotherAccountResetsNothing(bool refreshed) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        api.Load(null, [FakeNotificationsApi.Thread("1")]);
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        var stale = github.Hold("user");
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github,
            notifications: api.Provider(Time));
        try
        {
            var window = opened.Window;
            var notifications = Page(window, "Notifications");
            var signInsEnded = 0;
            opened.Provider.SignInEndedForTesting = () => signInsEnded++;
            await WaitForSignal(stale.Reached.Task);
            var staleContent = InsertionsContent(window);
            // Account 1 becomes the one the window knows: from the content replacing the stale one once Settings stops
            // covering the page, which is the page's next visit, or from notifications shown in its place.
            if (refreshed)
            {
                ToggleSettings(window, open: true);
                await IdleAsync(window);
                opened.Tokens.Next("x");
                ToggleSettings(window, open: false);
                await opened.Page.CurrentLoad;
                await WaitFor(() => PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn") == 7, window);
            }
            else
            {
                await ShowNotifications(window, notifications);
            }
            Assert.AreNotSame(staleContent, InsertionsContent(window));
            var shown = refreshed ? opened.Page : notifications;
            var epoch = window.AccountEpochForTesting;
            var (snapshot, loadedAt) = (shown.Snapshot, shown.LoadedAt);
            var insertionStates = States(opened.Page);
            var notificationStates = States(notifications);
            var ended = signInsEnded;

            stale.Answer.SetResult(FakeCodeflow.User(2));
            await WaitFor(() => signInsEnded == ended + 1, window);
            await IdleAsync(window);
            Assert.AreEqual(epoch, window.AccountEpochForTesting);
            Assert.AreSame(snapshot, shown.Snapshot);
            Assert.AreEqual(loadedAt, shown.LoadedAt);
            CollectionAssert.DoesNotContain(insertionStates, DiscoveryState.Idle);
            CollectionAssert.DoesNotContain(notificationStates, DiscoveryState.Idle);
            if (refreshed)
            {
                Assert.AreEqual(7, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
                Assert.AreEqual((2, 2, 1), (github.TokenRuns, github.Count("user"), github.Searches));
            }
            else
            {
                Assert.AreEqual(DiscoveryState.Populated, notifications.State);
            }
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
    public Task ContentAnAccountChangeReplacedNeverReadsOrShowsAgain(bool oldFirst) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new FakeCodeflow();
        github.Prs[Incoming("dotnet/roslyn")] = [CodeflowPr(7, "from dotnet/arcade")];
        var old = github.Hold(SearchKey(Incoming("dotnet/roslyn")));
        var opened = await OpenInsertions(ArcadeIntoRoslyn(), Favorites("dotnet/roslyn"), height: 3000, github: github);
        try
        {
            var window = opened.Window;
            await WaitForSignal(old.Reached.Task);
            var epoch = window.AccountEpochForTesting;

            // Content replacing it once Settings stops covering the page, the page's next visit, verifies another account,
            // which resets the page while the earlier content's read is held.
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
            Assert.IsNull(InsertionsContent(window), "Nothing of the earlier account is shown.");
            Assert.AreEqual(1, github.Searches);

            if (oldFirst)
            {
                old.Answer.SetResult(ArcadePr(1));
                await WaitFor(() => github.Ended.Contains("dotnet/roslyn") && github.Ended.Count >= 2, window);
                await IdleAsync(window);
                Assert.IsNull(InsertionsContent(window));
                Assert.AreEqual(1, github.Searches, "Content the reset took off the page reads nothing.");
            }
            replacement.SetResult();
            await opened.Page.CurrentLoad;
            await WaitFor(() => InsertionsContent(window) is not null
                && ListItems(window).OfType<FlowsRow>().Any(row => row.Codeflow?.Primary?.Number == 7), window);
            if (!oldFirst)
            {
                old.Answer.SetResult(ArcadePr(1));
                await WaitFor(() => github.Ended.Count >= 3, window);
                await IdleAsync(window);
            }
            Assert.AreEqual(7, PrimaryOf(window, "dotnet/roslyn", "dotnet/arcade", "dotnet/roslyn"));
            Assert.AreEqual(2, github.Searches, "Only the new content searches, once.");
            Assert.AreEqual(epoch + 1, window.AccountEpochForTesting);
            AssertEveryFavoriteShowsItsCodeflow(window);
            return true;
        }
        finally
        {
            await CloseAsync(opened.Window);
        }
    }, TestContext.CancellationToken);
}
