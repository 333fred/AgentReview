using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentReview.Core;
using AgentReview.Core.Hotlist;
using AgentReview.Core.Notifications;

namespace AgentReview.Desktop;

internal enum CodeflowState { Open, Merged, Closed }

/// <summary>Where Maestro's flows place a repository.</summary>
internal enum RepositoryLocation
{
    GitHub,
    Conflicting,
    AzureDevOps,

    /// <summary>On a host that's neither github.com nor Azure DevOps.</summary>
    Elsewhere,

    /// <summary>No flow gives an address for it, only its name, or none names it.</summary>
    Unknown,
}

/// <param name="Id">GitHub's node ID, only for reading the pull request's checks.</param>
/// <param name="RepositoryId">The repository's numeric ID on github.com, which identifies it for opening and handoffs.</param>
/// <param name="Repository">The repository's <c>owner/name</c> when it was read, for matching and display.</param>
internal sealed record CodeflowPr(string Id, int Number, string Title, CodeflowState State, Uri Url, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt, DateTimeOffset? ClosedAt, string? BaseBranch, long RepositoryId, string Repository)
{
    public GitHubItemTarget Target => new("github.com", RepositoryId, Number, WorkspaceItemKind.PullRequest, Title, Repository, Url);
}

/// <summary>One search's pull requests, and whether it returned a full page, so more may exist than it read.</summary>
/// <param name="Skipped">Whether GitHub tied an error to any of the search's nodes, so one it read may have matched.</param>
internal sealed record CodeflowSearch(ImmutableArray<CodeflowPr> Prs, bool Full, bool Skipped = false);

/// <summary>What one subscription shows: its latest codeflow pull request, as vs-insertions picks it.</summary>
/// <param name="MoreOpen">How many other open pull requests match.</param>
/// <param name="OldestOpen">When the oldest matching open pull request was opened, which the stuck warning is about.</param>
/// <param name="LastActivity">When any matching pull request was last updated, which an overdue flow is measured from.</param>
/// <param name="Truncated">Whether nothing matched among a full page of results, so a match may be beyond them.</param>
/// <param name="Incomplete">Whether nothing matched in a search GitHub couldn't return every result of.</param>
internal sealed record CodeflowCell(CodeflowPr? Primary, int MoreOpen, DateTimeOffset? OldestOpen, DateTimeOffset? LastActivity,
    bool Truncated, string? Checks, bool Incomplete = false);

/// <summary>One favorite's read, by subscription.</summary>
internal sealed class CodeflowResult
{
    private readonly Dictionary<MaestroSubscription, CodeflowCell> _cells = [];

    public CodeflowResult(IEnumerable<(MaestroSubscription Subscription, CodeflowCell Cell)> cells)
    {
        // Equal subscriptions match the same pull requests, so either's cell is theirs.
        foreach (var (subscription, cell) in cells)
            _cells.TryAdd(subscription, cell);
    }

    public CodeflowCell? For(MaestroSubscription subscription) => _cells.GetValueOrDefault(subscription);
}

/// <summary>What a favorite's read searches for, worked out from the flows that name it.</summary>
/// <param name="Incoming">The favorite's <c>owner/name</c> on github.com, when every flow naming it agrees that it's there.</param>
/// <param name="Targets">The github.com targets of its outgoing flows, searched in batches.</param>
/// <param name="Note">Why nothing is searched for, when that isn't just for lack of GitHub flows.</param>
internal sealed record CodeflowPlan(string Favorite, string? Incoming, ImmutableArray<ImmutableArray<string>> Targets,
    ImmutableArray<MaestroFlow> Flows, string? Note)
{
    public bool Searches => Note is null && (Incoming is not null || !Targets.IsEmpty);

    /// <summary>The searches, incoming first, as vs-insertions writes them.</summary>
    public ImmutableArray<string> Queries =>
    [
        .. Incoming is { } incoming ? [$"repo:{incoming} is:pr author:app/dotnet-maestro"] : Array.Empty<string>(),
        .. Targets.Select(batch => $"{string.Join(' ', batch.Select(target => $"repo:{target}"))} is:pr author:app/dotnet-maestro \"{Favorite}\""),
    ];
}

/// <summary>
/// Codeflow pull requests read as jjonescz/vs-insertions reads them: Maestro's pull requests into a repository and from
/// it into its github.com targets, matched to subscriptions by source name, target repository and branch.
/// </summary>
internal static partial class CodeflowData
{
    internal const int SearchSize = 100;
    private const int TargetBatch = 5;
    internal static readonly TimeSpan DefaultOpenThreshold = TimeSpan.FromDays(7);

    internal const string ConflictingNote = "Flows name this repository at more than one location, so its codeflow PRs aren't looked up.";
    internal const string IncompleteNote = "No match in the codeflow PRs GitHub returned; GitHub couldn't return some of them.";
    internal const string FlowsPendingNote = "Codeflow PRs are read once Maestro flows load.";
    internal const string FlowsFailedNote = "Codeflow PRs weren't read because Maestro flows couldn't be loaded.";
    internal const string UnsearchableNote = "This repository's name can't be searched on GitHub, so its codeflow PRs aren't looked up.";

    /// <summary>The repository's <c>owner/name</c> when the address is a repository on github.com, or null.</summary>
    public static string? GitHub(Uri? url) =>
        url is { Scheme: "https" } && url.IdnHost.Equals("github.com", StringComparison.OrdinalIgnoreCase) && url.IsDefaultPort
            && url.AbsolutePath.Trim('/') is var path && SafeName().IsMatch(path) ? path : null;

    /// <summary>The address when it's a repository in Azure DevOps, in either of the forms it gives repositories.</summary>
    public static Uri? AzureDevOps(Uri? url)
    {
        if (url is not { Scheme: "https" } || !url.IsDefaultPort || url.UserInfo.Length != 0)
            return null;
        var segments = url.AbsolutePath.Trim('/').Split('/');
        var host = url.IdnHost.ToLowerInvariant();
        var repository = host == "dev.azure.com" ? segments is [_, _, "_git", _]
            : host.EndsWith(".visualstudio.com", StringComparison.Ordinal) && segments is [_, "_git", _] or ["DefaultCollection", _, "_git", _];
        return repository && segments.All(segment => segment.Length != 0) ? url : null;
    }

    public static CodeflowPlan Plan(string favorite, MaestroFlows flows)
    {
        bool Named(string name) => name.Equals(favorite, StringComparison.OrdinalIgnoreCase);
        ImmutableArray<MaestroFlow> mine = [.. flows.Flows.Where(flow => Named(flow.Subscription.Source) || Named(flow.Subscription.Target))];
        string[] targets = [.. mine.Where(flow => Named(flow.Subscription.Source) && !Named(flow.Subscription.Target))
            .Select(flow => GitHub(flow.Subscription.TargetUrl)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)];
        var (located, incoming) = Locate(favorite, flows);
        string? note = null;
        if (located == RepositoryLocation.Conflicting)
            note = ConflictingNote;
        else if ((incoming is not null || targets.Length > 0) && !SafeName().IsMatch(favorite))
            note = UnsearchableNote;
        return new(favorite, note is null ? incoming : null,
            note is null ? [.. targets.Chunk(TargetBatch).Select(batch => batch.ToImmutableArray())] : [], mine, note);
    }

    /// <summary>
    /// Where the flows naming the favorite place it, and its <c>owner/name</c> when that's on github.com. A location not on
    /// github.com, a bare name included, shares the name with any github.com one, so together they conflict.
    /// </summary>
    public static (RepositoryLocation Location, string? GitHub) Locate(string favorite, MaestroFlows flows)
    {
        bool Named(string name) => name.Equals(favorite, StringComparison.OrdinalIgnoreCase);
        Uri?[] urls = [.. flows.Flows.SelectMany(flow => new[]
            {
                (Named(flow.Subscription.Source), flow.Subscription.SourceUrl),
                (Named(flow.Subscription.Target), flow.Subscription.TargetUrl),
            }).Where(side => side.Item1).Select(side => side.Item2)];
        string[] names = [.. urls.Select(url => GitHub(url) ?? "").Distinct(StringComparer.OrdinalIgnoreCase)];
        return names switch
        {
            [] => (RepositoryLocation.Unknown, null),
            [{ Length: > 0 } only] => (RepositoryLocation.GitHub, only),
            [_] when urls.All(url => url is null) => (RepositoryLocation.Unknown, null),
            [_] when urls.All(url => url is null || AzureDevOps(url) is not null) => (RepositoryLocation.AzureDevOps, null),
            [_] => (RepositoryLocation.Elsewhere, null),
            _ => (RepositoryLocation.Conflicting, null),
        };
    }

    /// <summary>
    /// As MatchesTargetBranch in vs-insertions: a pull request's branch is its base branch, or the one its title starts
    /// with in brackets, and matches when either side names none.
    /// </summary>
    public static bool MatchesBranch(CodeflowPr pr, string? expected)
    {
        if (expected is null)
            return true;
        var branch = pr.BaseBranch ?? TitleBranch(pr.Title);
        return branch is null || branch.Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    private static string? TitleBranch(string title)
    {
        if (!title.StartsWith('['))
            return null;
        var end = title.IndexOf(']');
        return end > 1 ? title[1..end] : null;
    }

    /// <summary>Each flow's cell from the plan's searches, in the order <see cref="CodeflowPlan.Queries"/> lists them.</summary>
    public static List<(MaestroSubscription Subscription, CodeflowCell Cell)> Match(CodeflowPlan plan, IReadOnlyList<CodeflowSearch> searches)
    {
        var cells = new List<(MaestroSubscription, CodeflowCell)>();
        var batches = plan.Incoming is null ? 0 : 1;
        foreach (var flow in plan.Flows)
        {
            var subscription = flow.Subscription;
            CodeflowSearch search;
            IEnumerable<CodeflowPr> candidates;
            if (subscription.Target.Equals(plan.Favorite, StringComparison.OrdinalIgnoreCase))
            {
                if (plan.Incoming is not { } incoming)
                    continue;
                search = searches[0];
                candidates = search.Prs.Where(pr => pr.Repository.Equals(incoming, StringComparison.OrdinalIgnoreCase)
                    && pr.Title.Contains(subscription.Source, StringComparison.OrdinalIgnoreCase));
            }
            else if (GitHub(subscription.TargetUrl) is { } target
                && plan.Targets.FindIndex(batch => batch.Contains(target, StringComparer.OrdinalIgnoreCase)) is >= 0 and var at)
            {
                search = searches[batches + at];
                candidates = search.Prs.Where(pr => pr.Repository.Equals(target, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                continue;
            }
            CodeflowPr[] matched = [.. candidates.Where(pr => MatchesBranch(pr, subscription.Branch))];
            CodeflowPr[] open = [.. matched.Where(pr => pr.State == CodeflowState.Open).OrderByDescending(pr => pr.Number)];
            // Numbers aren't comparable across repositories, so the closed one shown is the one closed last.
            var primary = open.FirstOrDefault() ?? matched.Where(pr => pr.State != CodeflowState.Open)
                .OrderByDescending(pr => pr.ClosedAt).ThenByDescending(pr => pr.Number).FirstOrDefault();
            cells.Add((subscription, new(primary, Math.Max(0, open.Length - 1), open.Length == 0 ? null : open.Min(pr => pr.CreatedAt),
                matched.Length == 0 ? null : matched.Max(pr => pr.UpdatedAt), primary is null && search.Full, null,
                primary is null && search.Skipped)));
        }
        return cells;
    }

    private static int FindIndex(this ImmutableArray<ImmutableArray<string>> batches, Func<ImmutableArray<string>, bool> match)
    {
        for (var i = 0; i < batches.Length; i++)
        {
            if (match(batches[i]))
                return i;
        }
        return -1;
    }

    /// <param name="withBody">The search whose pull requests' descriptions are read too, if any.</param>
    public static string SearchQuery(int count, int withBody = -1)
    {
        var query = new StringBuilder("query(");
        query.AppendJoin(',', Enumerable.Range(0, count).Select(i => $"$q{i}:String!")).Append("){");
        for (var i = 0; i < count; i++)
        {
            query.Append(CultureInfo.InvariantCulture, $"s{i}:search(query:$q{i},type:ISSUE,first:{SearchSize}){{nodes{{...on PullRequest{{")
                .Append(i == withBody ? "body " : "")
                .Append("id number title state merged url createdAt updatedAt closedAt baseRefName repository{databaseId nameWithOwner}}}}");
        }
        return query.Append('}').ToString();
    }

    /// <summary>The descriptions a search read, by node ID; a pull request without one has none.</summary>
    public static Dictionary<string, string> Bodies(JsonElement search)
    {
        var bodies = new Dictionary<string, string>(StringComparer.Ordinal);
        if (search.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
        {
            foreach (var node in nodes.EnumerateArray())
            {
                if (node.ValueKind == JsonValueKind.Object && Text(node, "id") is { } id && Text(node, "body") is { } body)
                    bodies.TryAdd(id, body);
            }
        }
        return bodies;
    }

    public static string ChecksQuery(IEnumerable<string> ids) =>
        "{n:nodes(ids:[" + string.Join(',', ids.Select(id => $"\"{id}\"")) + "]){...on PullRequest{id commits(last:1){nodes{commit{"
        + "statusCheckRollup{contexts(first:100){pageInfo{hasNextPage} nodes{...on CheckRun{status conclusion}}}}}}}}}}";

    /// <param name="unanswered">Indexes of nodes GitHub tied an error to, which are skipped like nodes it left out.</param>
    public static CodeflowSearch Search(JsonElement search, IReadOnlySet<int> unanswered)
    {
        if (search.ValueKind != JsonValueKind.Object || !search.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
            throw Unreadable();
        var prs = ImmutableArray.CreateBuilder<CodeflowPr>();
        var index = 0;
        var skipped = false;
        foreach (var node in nodes.EnumerateArray())
        {
            if (unanswered.Contains(index))
                skipped = true;
            // GitHub leaves out what the account can't see as null.
            else if (node.ValueKind != JsonValueKind.Null)
                prs.Add(Pr(node));
            index++;
        }
        return new(prs.ToImmutable(), nodes.GetArrayLength() >= SearchSize, skipped);
    }

    private static CodeflowPr Pr(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object
            || Text(node, "id") is not { } id || !NodeId().IsMatch(id)
            || !node.TryGetProperty("number", out var numberValue) || !numberValue.TryGetInt32(out var number) || number <= 0
            || Text(node, "title") is not { } title
            || Text(node, "state") switch { "OPEN" => CodeflowState.Open, "MERGED" => CodeflowState.Merged, "CLOSED" => CodeflowState.Closed, _ => (CodeflowState?)null } is not { } state
            || Text(node, "url") is not { } address || !Uri.TryCreate(address, UriKind.Absolute, out var url)
            || Time(node, "createdAt") is not { } created || Time(node, "updatedAt") is not { } updated
            || !node.TryGetProperty("repository", out var repository) || repository.ValueKind != JsonValueKind.Object
            || !repository.TryGetProperty("databaseId", out var idValue) || !idValue.TryGetInt64(out var repositoryId)
            || Text(repository, "nameWithOwner") is not { } name)
            throw Unreadable();
        var closed = Time(node, "closedAt");
        if (state != CodeflowState.Open && closed is null)
            throw Unreadable();
        string? branch = null;
        if (node.TryGetProperty("baseRefName", out var baseRef) && baseRef.ValueKind != JsonValueKind.Null)
            branch = baseRef.ValueKind == JsonValueKind.String ? baseRef.GetString() : throw Unreadable();
        var pr = new CodeflowPr(id, number, title, state, url, created, updated, closed, branch, repositoryId, name);
        return GitHubItemTarget.TryCreate("github.com", repositoryId, number, WorkspaceItemKind.PullRequest, title, name, url, out _, out _)
            ? pr : throw Unreadable();
    }

    /// <summary>Each pull request's checks summary, by node ID, in the order <paramref name="ids"/> asked for them.</summary>
    /// <param name="unanswered">Indexes GitHub tied an error to; those, and nulls, have checks no one can tell.</param>
    public static Dictionary<string, string> Checks(JsonElement nodes, IReadOnlyList<string> ids, IReadOnlyDictionary<string, CodeflowPr> prs,
        IReadOnlySet<int> unanswered)
    {
        if (nodes.ValueKind != JsonValueKind.Array || nodes.GetArrayLength() != ids.Count)
            throw Unreadable();
        var summaries = new Dictionary<string, string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var node in nodes.EnumerateArray())
        {
            var asked = ids[index];
            if (node.ValueKind == JsonValueKind.Null || unanswered.Contains(index))
            {
                summaries[asked] = UnknownChecks;
                index++;
                continue;
            }
            index++;
            if (node.ValueKind != JsonValueKind.Object || Text(node, "id") is not { } id || id != asked || !prs.TryGetValue(id, out var pr)
                || !node.TryGetProperty("commits", out var commits) || commits.ValueKind != JsonValueKind.Object
                || !commits.TryGetProperty("nodes", out var commitNodes) || commitNodes.ValueKind != JsonValueKind.Array)
                throw Unreadable();
            var runs = new List<(string Status, string? Conclusion)>();
            var more = false;
            foreach (var commit in commitNodes.EnumerateArray())
            {
                if (commit.ValueKind != JsonValueKind.Object || !commit.TryGetProperty("commit", out var inner) || inner.ValueKind != JsonValueKind.Object
                    || !inner.TryGetProperty("statusCheckRollup", out var rollup))
                    throw Unreadable();
                if (rollup.ValueKind == JsonValueKind.Null)
                    continue;
                if (rollup.ValueKind != JsonValueKind.Object || !rollup.TryGetProperty("contexts", out var contexts)
                    || contexts.ValueKind != JsonValueKind.Object || !contexts.TryGetProperty("nodes", out var contextNodes)
                    || contextNodes.ValueKind != JsonValueKind.Array
                    || !contexts.TryGetProperty("pageInfo", out var page) || page.ValueKind != JsonValueKind.Object
                    || !page.TryGetProperty("hasNextPage", out var next) || next.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw Unreadable();
                more |= next.GetBoolean();
                foreach (var context in contextNodes.EnumerateArray())
                {
                    if (context.ValueKind != JsonValueKind.Object)
                        throw Unreadable();
                    // Statuses that aren't check runs come back empty, and vs-insertions counts only check runs.
                    if (Text(context, "status") is { } status)
                        runs.Add((status, Text(context, "conclusion")));
                }
            }
            summaries[id] = Summary(pr, runs, more);
        }
        return summaries;
    }

    /// <summary>The checks of a pull request GitHub didn't answer for, which may have any.</summary>
    internal const string UnknownChecks = "Checks unavailable";

    internal const int ChecksBatch = 100;

    /// <summary>
    /// The nodes of each list GitHub tied an error to, from errors pathed <c>{alias}.{field}[index]…</c> or
    /// <c>{alias}[index]…</c> when <paramref name="field"/> is null. Any other error leaves part of the answer unaccounted
    /// for, so it fails the read.
    /// </summary>
    internal static Dictionary<string, HashSet<int>> Unanswered(GraphQLResponse response, IReadOnlySet<string> aliases, string? field)
    {
        var unanswered = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        foreach (var error in response.Errors ?? [])
        {
            var path = error.Path ?? [];
            var at = field is null ? 1 : 2;
            if (path.Length <= at || path[0].GetString() is not { } alias || !aliases.Contains(alias)
                || field is not null && (path[1].ValueKind != JsonValueKind.String || path[1].GetString() != field)
                || path[at].ValueKind != JsonValueKind.Number || !path[at].TryGetInt32(out var index) || index < 0)
                throw Unreadable();
            if (!unanswered.TryGetValue(alias, out var indexes))
                unanswered[alias] = indexes = [];
            indexes.Add(index);
        }
        return unanswered;
    }

    /// <summary>
    /// As CiSummary in vs-insertions: running checks show before failures, which may be waiting on them. vs-insertions
    /// summarizes only the checks one page returns; when GitHub has more, this says so rather than claiming all of them.
    /// </summary>
    internal static string Summary(CodeflowPr pr, IReadOnlyCollection<(string Status, string? Conclusion)> runs, bool more = false)
    {
        if (runs.Count == 0)
            return more ? "No checks read · more checks not read" : "No checks";
        bool Is(string? value, params string[] values) => values.Any(candidate => candidate.Equals(value, StringComparison.OrdinalIgnoreCase));
        var total = runs.Count;
        var passed = runs.Count(run => Is(run.Conclusion, "SUCCESS"));
        var failed = runs.Count(run => Is(run.Conclusion, "FAILURE", "CANCELLED", "TIMED_OUT"));
        var running = runs.Count(run => run.Conclusion is null && Is(run.Status, "IN_PROGRESS"));
        var queued = runs.Count(run => run.Conclusion is null && Is(run.Status, "QUEUED"));
        var summary = running > 0 && pr.State == CodeflowState.Open ? $"Checks running: {running}/{total}"
            : failed > 0 ? $"Checks failed: {failed}/{total}"
            : queued > 0 ? $"Checks queued: {passed}/{total} passed"
            : passed == total ? more ? $"{total} passed" : total == 1 ? "1 check passed" : $"All {total} checks passed"
            : $"Checks: {passed}/{total} passed";
        return more ? $"{summary} · more checks not read" : summary;
    }

    /// <summary>As GetFrequencyThreshold in vs-insertions: how long a flow at that frequency can go without a pull request.</summary>
    public static TimeSpan? Threshold(string? frequency) => frequency?.Trim().ToLowerInvariant() switch
    {
        "everybuild" => TimeSpan.FromDays(2),
        "everyday" or "twicedaily" => TimeSpan.FromDays(3),
        "everyweek" => TimeSpan.FromDays(10),
        "everytwoweeks" => TimeSpan.FromDays(21),
        "everymonth" => TimeSpan.FromDays(45),
        _ => null,
    };

    /// <summary>
    /// As IsStuck in vs-insertions: the oldest open pull request is older than the flow's threshold, or seven days when
    /// it has none, or an active flow's pull requests were last updated longer ago than its threshold. Nothing matched
    /// means nothing to measure from.
    /// </summary>
    public static string? Stuck(MaestroFlow flow, CodeflowCell cell, DateTimeOffset now)
    {
        var threshold = flow.Active ? Threshold(flow.Subscription.Frequency) : null;
        var frequency = flow.Subscription.Frequency is { } given ? $" (frequency: {given.Trim()})" : "";
        if (cell.OldestOpen is { } opened)
        {
            var limit = threshold ?? DefaultOpenThreshold;
            var elapsed = now - opened;
            return elapsed > limit ? $"PR open for a long time — {Overdue(elapsed - limit)}{frequency}" : null;
        }
        if (threshold is not { } expected || cell.LastActivity is not { } last)
            return null;
        var since = now - last;
        return since > expected ? $"Possibly stuck — {Overdue(since - expected)}{frequency}" : null;
    }

    private static string Overdue(TimeSpan overdue) => overdue.TotalDays >= 1 ? $"{(int)overdue.TotalDays}d overdue"
        : overdue.TotalHours >= 1 ? $"{(int)overdue.TotalHours}h overdue" : "overdue";

    /// <summary>The only text the page shows about a GitHub failure. None of it comes from GitHub or the GitHub CLI.</summary>
    /// <param name="reading">What GitHub was asked for, as a permission failure names it.</param>
    public static string Text(GitHubNotificationsException failure, string reading = "codeflow pull requests") => failure.Kind switch
    {
        NotificationFailureKind.Auth => "Couldn't use your GitHub.com sign-in. Run \"gh auth login\" in a terminal outside AgentReview, then refresh.",
        NotificationFailureKind.Permission => $"GitHub didn't allow reading {reading}.",
        NotificationFailureKind.RateLimited when failure.NotBefore is { } notBefore && notBefore < DateTimeOffset.MaxValue.AddDays(-1) =>
            $"GitHub asked to wait before more requests. Try again after {notBefore.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}.",
        NotificationFailureKind.RateLimited => "GitHub asked to wait before more requests.",
        NotificationFailureKind.Network => "Couldn't reach GitHub. Check your connection, then refresh.",
        _ => "GitHub returned something AgentReview couldn't read.",
    };

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? Time(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var time)
            ? time : null;

    internal static GitHubNotificationsException Unreadable() =>
        new(NotificationFailureKind.Inconsistent, "GitHub returned an unexpected codeflow response.");

    [GeneratedRegex(@"^[A-Za-z0-9-]+/[A-Za-z0-9._-]+\z")]
    internal static partial Regex SafeName();

    [GeneratedRegex(@"^[A-Za-z0-9_=-]+\z")]
    private static partial Regex NodeId();
}

/// <summary>
/// What one GitHub.com account's pages last read for each favorite, by what was read, with the read that found it. Only
/// the content on screen writes it, on the UI thread.
/// </summary>
internal sealed class CodeflowStore
{
    private readonly Dictionary<string, Dictionary<string, (long Sequence, object Result)>> _byAccount = new(StringComparer.Ordinal);

    public object? Get(string part, string account, string favorite) =>
        _byAccount.TryGetValue(part + "\n" + account, out var kept) && kept.TryGetValue(favorite, out var entry) ? entry.Result : null;

    public void Keep(string part, string account, string favorite, object result, long sequence)
    {
        var key = part + "\n" + account;
        if (!_byAccount.TryGetValue(key, out var kept))
            _byAccount[key] = kept = new(StringComparer.OrdinalIgnoreCase);
        if (kept.TryGetValue(favorite, out var entry) && entry.Sequence > sequence)
            return;
        kept[favorite] = (sequence, result);
    }
}

/// <summary>
/// The GitHub reads of the insertions page. They use a sign-in of their own from the GitHub CLI and a client that only
/// ever sends it to api.github.com.
/// </summary>
internal sealed class CodeflowSource(GitHubCredentialSource credentials, GitHubNotificationsClient client, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private long _generations;
    private long _reads;
    // GitHub's wait for checking a sign-in, in UTC ticks. The client keeps waits by credential, and each check uses a new one.
    private long _probeNotBefore;

    /// <summary>The client every read of the page goes through, so they share GitHub's waits.</summary>
    public GitHubNotificationsClient Client => client;

    public long NextRead() => Interlocked.Increment(ref _reads);

    /// <summary>
    /// The generation for a new sign-in. It's taken when the sign-in is asked for, so a sign-in asked for earlier always has
    /// a lower one and can never take over a later one's, however the threads that acquire them are scheduled.
    /// </summary>
    public long NextGeneration() => Interlocked.Increment(ref _generations);

    /// <summary>A new sign-in for <paramref name="generation"/>, and the account it's for, verified with it.</summary>
    public async Task<(GitHubCredential Credential, GitHubAccount Account)> ProbeAsync(long generation, CancellationToken cancellationToken)
    {
        var notBefore = Interlocked.Read(ref _probeNotBefore);
        if (_time.GetUtcNow().UtcTicks < notBefore)
            throw new GitHubNotificationsException(NotificationFailureKind.RateLimited, "GitHub asked to wait before more requests.",
                new DateTimeOffset(notBefore, TimeSpan.Zero));
        var credential = await credentials.AcquireAsync(generation, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return (credential, await client.GetAccountAsync(credential, cancellationToken).ConfigureAwait(false));
        }
        catch (GitHubNotificationsException failure) when (failure is { Kind: NotificationFailureKind.RateLimited, NotBefore: { } wait })
        {
            var ticks = wait.UtcTicks;
            for (var seen = Interlocked.Read(ref _probeNotBefore); seen < ticks;)
            {
                var previous = Interlocked.CompareExchange(ref _probeNotBefore, ticks, seen);
                if (previous == seen)
                    break;
                seen = previous;
            }
            throw;
        }
    }

    public async Task<CodeflowResult> ReadAsync(CodeflowPlan plan, GitHubCredential credential, GitHubAccount account,
        CancellationToken cancellationToken)
    {
        var queries = plan.Queries;
        var variables = queries.Select((query, i) => ($"q{i}", query)).ToDictionary(pair => pair.Item1, pair => pair.query);
        var response = await client.GraphQLAsync(credential, account, CodeflowData.SearchQuery(queries.Length), variables,
            cancellationToken).ConfigureAwait(false);
        // GitHub answers what it can; only nodes it tied an error to are left out, as vs-insertions skips what it can't read.
        var unanswered = CodeflowData.Unanswered(response,
            Enumerable.Range(0, queries.Length).Select(i => $"s{i}").ToHashSet(StringComparer.Ordinal), "nodes");
        CodeflowSearch[] searches = [.. queries.Select((_, i) =>
            response.Data!.TryGetValue($"s{i}", out var search)
                ? CodeflowData.Search(search, unanswered.GetValueOrDefault($"s{i}") ?? []) : throw CodeflowData.Unreadable())];
        var cells = CodeflowData.Match(plan, searches);
        var primaries = cells.Select(cell => cell.Cell.Primary).OfType<CodeflowPr>().DistinctBy(pr => pr.Id)
            .ToDictionary(pr => pr.Id, StringComparer.Ordinal);
        if (primaries.Count > 0)
        {
            var summaries = new Dictionary<string, string>(StringComparer.Ordinal);
            // GitHub looks up at most 100 node IDs at a time.
            foreach (var ids in primaries.Keys.Chunk(CodeflowData.ChecksBatch))
            {
                var checks = await client.GraphQLAsync(credential, account, CodeflowData.ChecksQuery(ids), null, cancellationToken)
                    .ConfigureAwait(false);
                var missing = CodeflowData.Unanswered(checks, new HashSet<string>(StringComparer.Ordinal) { "n" }, null);
                if (!checks.Data!.TryGetValue("n", out var nodes))
                    throw CodeflowData.Unreadable();
                foreach (var (id, summary) in CodeflowData.Checks(nodes, ids, primaries, missing.GetValueOrDefault("n") ?? []))
                    summaries[id] = summary;
            }
            if (summaries.Count != primaries.Count)
                throw CodeflowData.Unreadable();
            for (var i = 0; i < cells.Count; i++)
            {
                if (cells[i].Cell.Primary is { } primary)
                    cells[i] = (cells[i].Subscription, cells[i].Cell with { Checks = summaries[primary.Id] });
            }
        }
        return new(cells);
    }
}
