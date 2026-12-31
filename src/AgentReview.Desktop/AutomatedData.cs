using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentReview.Core.Hotlist;
using AgentReview.Core.Notifications;

namespace AgentReview.Desktop;

internal enum AutomatedKind { Localization, Merge, Fba, Dependabot }

internal sealed record AutomatedRow(AutomatedKind Kind, CodeflowPr Pr, string Checks);

/// <summary>Pull requests of one kind that update the same thing, newest first.</summary>
/// <param name="Label">What they update, as the first of them names it; groups differing only in case are one.</param>
/// <param name="Source">For FBA updates, the SDK branch the first one's description says it's from, as vs-insertions shows it.</param>
internal sealed record AutomatedGroup(AutomatedKind Kind, string Label, string? Source, ImmutableArray<AutomatedRow> Rows);

/// <param name="Notes">What the searches may have missed.</param>
/// <param name="ChecksError">Why some rows' checks couldn't be read; the rows still show.</param>
internal sealed record AutomatedResult(ImmutableArray<AutomatedGroup> Groups, ImmutableArray<string> Notes, string? ChecksError)
{
    public ImmutableArray<AutomatedRow> Rows { get; } = [.. Groups.SelectMany(group => group.Rows)];
}

internal enum ManifestState { Unknown, Failed, Current, Behind }

/// <param name="Branch">The dotnet/dotnet branch whose manifest was read, or null when no subscription names one.</param>
/// <param name="Source">The favorite's branch compared with it, when the row is about one.</param>
internal sealed record ManifestBranch(string? Branch, ManifestState State, string Text, Uri? Compare = null, string? Source = null);

internal sealed record ManifestResult(ImmutableArray<ManifestBranch> Branches);

/// <summary>
/// A dotnet/dotnet branch to read the manifest of, with the source branch to compare, or why a subscription's flow
/// can't be compared, scoped to its channel when the reason is the subscription's own.
/// </summary>
internal sealed record ManifestTarget(string? Branch, string? Head, string? Unknown, string? Channel = null);

/// <param name="Repository">The favorite's <c>owner/name</c> on github.com.</param>
internal sealed record ManifestPlan(string Repository, ImmutableArray<ManifestTarget> Targets);

/// <summary>A dotnet/dotnet branch's manifest entries by repository, or why they couldn't be read.</summary>
internal sealed record ManifestFile(IReadOnlyDictionary<string, string>? Entries, string? Failure);

/// <summary>
/// The manifests one load of the page reads with one sign-in, each branch's read once however many favorites flow into
/// it, as vs-insertions shares them. Closing it leaves reads under way to those already waiting and starts no others.
/// </summary>
internal sealed class ManifestShare(object signIn, long showing, CancellationToken lifetime)
{
    private readonly Dictionary<string, Task<ManifestFile>> _reads = new(StringComparer.Ordinal);
    private bool _closed;

    public object SignIn => signIn;
    public long Showing => showing;
    public CancellationToken Lifetime => lifetime;

    public void Close()
    {
        lock (_reads)
        {
            _closed = true;
            _reads.Clear();
        }
    }

    /// <summary>The branch's read, started if it's the first asked for; null once the share is closed and it wasn't.</summary>
    public Task<ManifestFile>? Get(string branch, Func<CancellationToken, Task<ManifestFile>> read)
    {
        lock (_reads)
        {
            if (_reads.TryGetValue(branch, out var shared))
                return shared;
            if (_closed)
                return null;
            shared = Task.Run(() => read(lifetime), lifetime);
            _reads[branch] = shared;
            _ = shared.ContinueWith(ended =>
            {
                // Observed even when nothing waits for it any more.
                _ = ended.Exception;
                // A read the content stopped is no answer about the branch.
                if (ended.IsCanceled)
                {
                    lock (_reads)
                    {
                        if (_reads.TryGetValue(branch, out var held) && held == ended)
                            _reads.Remove(branch);
                    }
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return shared;
        }
    }
}

/// <summary>
/// Automated pull requests and source-manifest freshness, read as jjonescz/vs-insertions reads them for a repository on
/// github.com.
/// </summary>
internal static partial class AutomatedData
{
    internal static readonly ImmutableArray<AutomatedKind> Kinds =
        [AutomatedKind.Localization, AutomatedKind.Merge, AutomatedKind.Fba, AutomatedKind.Dependabot];

    public static string Label(AutomatedKind kind) => kind switch
    {
        AutomatedKind.Localization => "localization",
        AutomatedKind.Merge => "merge",
        AutomatedKind.Fba => "FBA",
        _ => "Dependabot",
    };

    public static string Heading(AutomatedKind kind) => kind == AutomatedKind.Localization ? "Localization"
        : kind == AutomatedKind.Merge ? "Merge" : Label(kind);

    /// <summary>The searches vs-insertions makes, in <see cref="Kinds"/> order.</summary>
    public static ImmutableArray<string> Queries(string repository) =>
    [
        $"repo:{repository} is:pr in:title \"Localized file check-in by OneLocBuild Task:\"",
        $"repo:{repository} is:pr author:app/github-actions \"[automated] Merge branch\"",
        $"repo:{repository} is:pr author:app/github-actions in:title \"Update FBA sources\"",
        $"repo:{repository} is:pr author:app/dependabot",
    ];

    /// <summary>
    /// The group vs-insertions lists a pull request in, compared ignoring case: a merge by the source its title names and
    /// the target it names, falling back to its base; a Dependabot update by its target and the dependency its title
    /// names; any other by its target.
    /// </summary>
    public static string Group(AutomatedKind kind, CodeflowPr pr)
    {
        if (kind == AutomatedKind.Merge)
        {
            var (source, into) = MergeBranches(pr.Title);
            return $"{source ?? "?"}=>{into ?? Base(pr) ?? "?"}";
        }
        return Label(kind, pr);
    }

    /// <summary>
    /// What a group is shown as, from its newest pull request: a merge's source and the branch it actually targets, as
    /// vs-insertions shows them, with <c>—</c> for what's missing.
    /// </summary>
    public static string Label(AutomatedKind kind, CodeflowPr pr)
    {
        if (kind == AutomatedKind.Merge)
            return $"{MergeBranches(pr.Title).Source ?? Missing} => {Base(pr) ?? Missing}";
        var target = Base(pr) ?? UnknownBranch;
        if (kind == AutomatedKind.Dependabot)
        {
            var bump = Bump().Match(pr.Title);
            return $"{target} · {(!bump.Success ? Missing
                : bump.Groups["group"].Success ? bump.Groups["group"].Value + " group" : bump.Groups["dependency"].Value)}";
        }
        return target;
    }

    private static string? Base(CodeflowPr pr) => pr.BaseBranch is { Length: > 0 } branch ? branch : null;

    private const string UnknownBranch = "unknown branch";
    private const string Missing = "—";

    /// <summary>
    /// The branches a merge title names, read as vs-insertions reads them: <c>Merge branch '&lt;source&gt;'</c>, then
    /// <c>=&gt; '&lt;target&gt;'</c> anywhere after it, where a target without its closing quote runs to the end of the
    /// title. A source without its closing quote names neither.
    /// </summary>
    private static (string? Source, string? Target) MergeBranches(string title)
    {
        const string Merge = "Merge branch '";
        const string Into = "=> '";
        var at = title.IndexOf(Merge, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
            return (null, null);
        var start = at + Merge.Length;
        var close = title.IndexOf('\'', start);
        if (close < 0)
            return (null, null);
        var into = title.IndexOf(Into, close + 1, StringComparison.Ordinal);
        if (into < 0)
            return (title[start..close], null);
        var from = into + Into.Length;
        var end = title.IndexOf('\'', from);
        return (title[start..close], end < 0 ? title[from..] : title[from..end]);
    }

    /// <summary>
    /// The open pull requests of each search, by kind, then group, then newest first. Kinds aren't merged, so a pull
    /// request two searches find is listed under each.
    /// </summary>
    /// <param name="bodies">FBA pull requests' descriptions, by node ID.</param>
    public static ImmutableArray<AutomatedGroup> Groups(IReadOnlyList<CodeflowSearch> searches, IReadOnlyDictionary<string, string> bodies) =>
    [
        .. Kinds.SelectMany((kind, i) => searches[i].Prs.Where(pr => pr.State == CodeflowState.Open)
            .GroupBy(pr => Group(kind, pr), StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                CodeflowPr[] prs = [.. group.OrderByDescending(pr => pr.Number)];
                var source = kind == AutomatedKind.Fba && bodies.GetValueOrDefault(prs[0].Id) is { } body
                    && FbaSource().Match(body) is { Success: true } match ? match.Groups[1].Value : null;
                return new AutomatedGroup(kind, Label(kind, prs[0]), source,
                    [.. prs.Select(pr => new AutomatedRow(kind, pr, CodeflowData.UnknownChecks))]);
            })
            .OrderBy(group => group.Label, StringComparer.OrdinalIgnoreCase)
            .ThenBy(group => Group(kind, group.Rows[0].Pr), StringComparer.OrdinalIgnoreCase)),
    ];

    public static ImmutableArray<string> Notes(IReadOnlyList<CodeflowSearch> searches) =>
    [
        .. Kinds.SelectMany((kind, i) => new[]
        {
            searches[i].Full ? $"Only the first {CodeflowData.SearchSize} {Label(kind)} PRs GitHub found were read; there may be more open ones." : null,
            searches[i].Skipped ? $"GitHub couldn't return some {Label(kind)} PRs." : null,
        }).OfType<string>(),
    ];

    /// <summary>
    /// The dotnet/dotnet branches the favorite flows into, each with the source branch its default channel maps, as
    /// vs-insertions pairs them, or why there's nothing to compare.
    /// </summary>
    public static ImmutableArray<ManifestTarget> Targets(string favorite, MaestroFlows flows)
    {
        MaestroSubscription[] subscriptions = [.. flows.Flows.Select(flow => flow.Subscription)
            .Where(subscription => subscription.Source.Equals(favorite, StringComparison.OrdinalIgnoreCase)
                && "dotnet/dotnet".Equals(CodeflowData.GitHub(subscription.TargetUrl), StringComparison.OrdinalIgnoreCase))];
        if (subscriptions.Length == 0)
            return [new(null, null, "No subscription flows this repository into dotnet/dotnet.")];
        // Every subscription is resolved and none is chosen over another: each distinct source branch into a dotnet/dotnet
        // branch is compared, and flows that can't be are listed only for a branch with nothing to compare.
        return [.. subscriptions.Select(subscription => Target(subscription, flows.Channels))
            .GroupBy(target => target.Branch ?? "", StringComparer.Ordinal)
            .SelectMany(branch => branch.Any(target => target.Unknown is null) ? branch.Where(target => target.Unknown is null) : branch)
            .Distinct()];
    }

    private static ManifestTarget Target(MaestroSubscription subscription, ImmutableArray<MaestroDefaultChannel> channels)
    {
        var channel = subscription.Channel;
        if (subscription.Branch is not { Length: > 0 } branch)
            return new(null, null, "Its subscription into dotnet/dotnet names no branch.", channel);
        if (channels.IsDefault)
            return new(branch, null, "Maestro's default channels couldn't be read.");
        var mapping = MaestroData.Mapping(subscription, channels);
        return mapping is not { Enabled: true } ? new(branch, null, "No enabled default channel maps its channel.", channel)
            : mapping.Branch is not { Length: > 0 } head ? new(branch, null, "Its default channel names no branch.", channel)
            : new(branch, head, null);
    }

    /// <summary>
    /// Each repository's commit in a manifest, by its github.com <c>owner/name</c>; the first entry for a repository wins,
    /// as in vs-insertions. Entries whose address could carry credentials or isn't a github.com repository are skipped.
    /// </summary>
    public static Dictionary<string, string> Entries(JsonElement manifest)
    {
        if (manifest.ValueKind != JsonValueKind.Object || !manifest.TryGetProperty("repositories", out var repositories)
            || repositories.ValueKind != JsonValueKind.Array)
            throw CodeflowData.Unreadable();
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in repositories.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Object
                && entry.TryGetProperty("remoteUri", out var remote) && remote.ValueKind == JsonValueKind.String
                && remote.GetString() is { } address && !address.Contains('@')
                && Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0
                && Repository(uri) is { } name
                && entry.TryGetProperty("commitSha", out var commit) && commit.ValueKind == JsonValueKind.String
                && commit.GetString() is { } sha && Sha().IsMatch(sha))
                entries.TryAdd(name, sha);
        }
        return entries;
    }

    /// <summary>
    /// The repository a manifest entry's address names, as vs-insertions reads it: the first two segments of its path, less
    /// one trailing <c>.git</c>. Only github.com addresses whose name is safe to search count.
    /// </summary>
    private static string? Repository(Uri uri) =>
        uri is { Scheme: "https" } && uri.IdnHost.Equals("github.com", StringComparison.OrdinalIgnoreCase) && uri.IsDefaultPort
            ? Repository(uri.AbsolutePath) : null;

    /// <summary>The repository a path names as vs-insertions reads it, so a favorite and an entry naming it match.</summary>
    internal static string? Repository(string path)
    {
        path = path.Trim('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            path = path[..^4];
        var segments = path.Split('/');
        return segments.Length >= 2 && $"{segments[0]}/{segments[1]}" is var name && CodeflowData.SafeName().IsMatch(name) ? name : null;
    }

    /// <summary>The manifest's text from a contents response, or null when GitHub didn't include it, as for a large file.</summary>
    public static JsonDocument? Manifest(JsonElement contents)
    {
        if (contents.ValueKind != JsonValueKind.Object)
            throw CodeflowData.Unreadable();
        if (!contents.TryGetProperty("encoding", out var encoding) || encoding.ValueKind != JsonValueKind.String
            || encoding.GetString() != "base64" || !contents.TryGetProperty("content", out var content)
            || content.ValueKind != JsonValueKind.String || content.GetString() is not { Length: > 0 } text)
            return null;
        try
        {
            return JsonDocument.Parse(Convert.FromBase64String(text.Replace("\n", "", StringComparison.Ordinal)));
        }
        catch (Exception error) when (error is FormatException or JsonException)
        {
            throw CodeflowData.Unreadable();
        }
    }

    public static string HeadsQuery(int count)
    {
        var query = new StringBuilder("query($o:String!,$n:String!");
        for (var i = 0; i < count; i++)
            query.Append(CultureInfo.InvariantCulture, $",$r{i}:String!");
        query.Append("){repository(owner:$o,name:$n){");
        for (var i = 0; i < count; i++)
            query.Append(CultureInfo.InvariantCulture, $"h{i}:ref(qualifiedName:$r{i}){{target{{oid}}}}");
        return query.Append("}}").ToString();
    }

    /// <summary>
    /// Each branch's head commit, or null for a branch GitHub found no ref for; null when it returned no repository, saying
    /// nothing or only that it wasn't found. An error tied to a branch could hide its commit, so it fails the read.
    /// </summary>
    public static string?[]? Heads(GraphQLResponse response, int count)
    {
        if (!response.Data!.TryGetValue("repository", out var repository)
            || (response.Errors ?? []).Any(error => error.Path is not [{ } only] || only.GetString() != "repository"
                || repository.ValueKind != JsonValueKind.Null))
            throw CodeflowData.Unreadable();
        if (repository.ValueKind == JsonValueKind.Null)
        {
            // GitHub hides a repository the account can't see as not found, so neither that nor no reason at all says whether
            // it exists; any other reason is a failure to read it.
            GraphQLError[] errors = response.Errors ?? [];
            if (errors.All(error => error.Type == "NOT_FOUND"))
                return null;
            throw errors.All(error => error.Type is "FORBIDDEN" or "INSUFFICIENT_SCOPES")
                ? new GitHubNotificationsException(NotificationFailureKind.Permission, "GitHub didn't allow reading the source repository.")
                : CodeflowData.Unreadable();
        }
        var heads = new string?[count];
        for (var i = 0; i < count; i++)
        {
            if (repository.ValueKind != JsonValueKind.Object || !repository.TryGetProperty($"h{i}", out var head))
                throw CodeflowData.Unreadable();
            if (head.ValueKind == JsonValueKind.Null)
                continue;
            heads[i] = head.ValueKind == JsonValueKind.Object && head.TryGetProperty("target", out var target)
                && target.ValueKind == JsonValueKind.Object && target.TryGetProperty("oid", out var oid)
                && oid.ValueKind == JsonValueKind.String && oid.GetString() is { } sha && Sha().IsMatch(sha) ? sha : throw CodeflowData.Unreadable();
        }
        return heads;
    }

    public static ManifestBranch Compare(string repository, string branch, string head, string manifest, string source)
    {
        var at = $"dotnet/dotnet {branch}";
        return manifest.Equals(source, StringComparison.OrdinalIgnoreCase)
            ? new(branch, ManifestState.Current, $"{at}: up to date with {head} ({Short(source)}).", Source: head)
            : new(branch, ManifestState.Behind, $"{at}: has {Short(manifest)}; {head} is at {Short(source)}.",
                new Uri($"https://github.com/{repository}/compare/{manifest}...{source}"), head);
    }

    public static ManifestBranch Unknown(string? branch, string reason, string? channel = null, string? source = null,
        string? manifest = null) =>
        new(branch, ManifestState.Unknown,
            $"dotnet/dotnet{(branch is null ? "" : $" {branch}")}{(channel is null ? "" : $" (channel {channel})")}: {Has(manifest)}unknown. {reason}",
            Source: source);

    public static ManifestBranch Failed(string branch, string reason, string? source = null, string? manifest = null) =>
        new(branch, ManifestState.Failed,
            $"dotnet/dotnet {branch}: {Has(manifest)}couldn't {(source is null ? "check" : $"compare with {source}")}. {reason}", Source: source);

    private static string Has(string? manifest) => manifest is null ? "" : $"has {Short(manifest)}; ";

    private static string Short(string sha) => sha[..7];

    [GeneratedRegex(@"^(?:[^:]*:\s*)?(?:bump|update)\s+(?:the\s+(?<group>\S+)\s+group\b|(?<dependency>\S+))", RegexOptions.IgnoreCase)]
    private static partial Regex Bump();

    [GeneratedRegex("from dotnet/sdk `([^`]+)`")]
    private static partial Regex FbaSource();

    [GeneratedRegex(@"^[0-9a-fA-F]{40}\z")]
    private static partial Regex Sha();
}

/// <summary>The automated pull request and source-manifest reads, through codeflow's client and sign-in.</summary>
internal static class AutomatedSource
{
    internal const string ManifestTooLarge = "GitHub didn't return the manifest's contents.";
    internal const string ManifestNotFound = "GitHub found no manifest there, or the account can't see dotnet/dotnet.";

    public static async Task<AutomatedResult> ReadAsync(GitHubNotificationsClient client, string repository, GitHubCredential credential,
        GitHubAccount account, CancellationToken cancellationToken)
    {
        var queries = AutomatedData.Queries(repository);
        var fba = AutomatedData.Kinds.IndexOf(AutomatedKind.Fba);
        var response = await client.GraphQLAsync(credential, account, CodeflowData.SearchQuery(queries.Length, withBody: fba),
            queries.Select((query, i) => ($"q{i}", query)).ToDictionary(pair => pair.Item1, pair => pair.query), cancellationToken)
            .ConfigureAwait(false);
        var unanswered = CodeflowData.Unanswered(response,
            Enumerable.Range(0, queries.Length).Select(i => $"s{i}").ToHashSet(StringComparer.Ordinal), "nodes");
        CodeflowSearch[] searches = [.. queries.Select((_, i) => response.Data!.TryGetValue($"s{i}", out var search)
            ? CodeflowData.Search(search, unanswered.GetValueOrDefault($"s{i}") ?? []) : throw CodeflowData.Unreadable())];
        var groups = AutomatedData.Groups(searches, CodeflowData.Bodies(response.Data![$"s{fba}"]));
        var prs = groups.SelectMany(group => group.Rows).Select(row => row.Pr).DistinctBy(pr => pr.Id).ToDictionary(pr => pr.Id, StringComparer.Ordinal);
        var summaries = new Dictionary<string, string>(StringComparer.Ordinal);
        string? error = null;
        try
        {
            foreach (var ids in prs.Keys.Chunk(CodeflowData.ChecksBatch))
            {
                var checks = await client.GraphQLAsync(credential, account, CodeflowData.ChecksQuery(ids), null, cancellationToken)
                    .ConfigureAwait(false);
                var missing = CodeflowData.Unanswered(checks, new HashSet<string>(StringComparer.Ordinal) { "n" }, null);
                if (!checks.Data!.TryGetValue("n", out var nodes))
                    throw CodeflowData.Unreadable();
                // A batch counts only once all of it is read, so a failure never leaves part of one shown.
                foreach (var (id, summary) in CodeflowData.Checks(nodes, ids, prs, missing.GetValueOrDefault("n") ?? []))
                    summaries[id] = summary;
            }
        }
        catch (GitHubNotificationsException failure) when (failure.Kind != NotificationFailureKind.Auth)
        {
            error = CodeflowData.Text(failure, "checks");
        }
        catch (Exception failure) when (failure is not (OperationCanceledException or GitHubNotificationsException))
        {
            error = CodeflowData.Text(CodeflowData.Unreadable());
        }
        return new([.. groups.Select(group => group with
            {
                Rows = [.. group.Rows.Select(row => row with { Checks = summaries.GetValueOrDefault(row.Pr.Id) ?? CodeflowData.UnknownChecks })],
            })],
            AutomatedData.Notes(searches), error);
    }

    /// <summary>
    /// The favorite's freshness, with each branch's manifest from <paramref name="share"/>; null when the share's load was
    /// replaced or stopped before the read could have every manifest it needs, so it's read again in the newer one.
    /// </summary>
    public static async Task<ManifestResult?> ReadManifestAsync(GitHubNotificationsClient client, ManifestPlan plan, ManifestShare share,
        GitHubCredential credential, GitHubAccount account, CancellationToken cancellationToken)
    {
        var results = new ManifestBranch?[plan.Targets.Length];
        // A manifest that can't be read, or has no entry, is one fact about its branch, shown once however many sources
        // flow into it.
        var repeated = new bool[plan.Targets.Length];
        var commits = new Dictionary<string, (string? Commit, string? Failure)>(StringComparer.Ordinal);
        var entry = AutomatedData.Repository(plan.Repository) ?? plan.Repository;
        for (var i = 0; i < plan.Targets.Length; i++)
        {
            var target = plan.Targets[i];
            if (target.Unknown is { } reason)
            {
                results[i] = AutomatedData.Unknown(target.Branch, reason, target.Channel);
                continue;
            }
            var branch = target.Branch!;
            var first = !commits.TryGetValue(branch, out var read);
            if (first)
            {
                if (share.Get(branch, lifetime => FileAsync(client, branch, credential, account, lifetime)) is not { } shared)
                    return null;
                ManifestFile file;
                try
                {
                    file = await shared.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return null;
                }
                commits[branch] = read = (file.Entries?.GetValueOrDefault(entry), file.Failure);
            }
            if (read.Failure is not null || read.Commit is null)
            {
                repeated[i] = !first;
                results[i] = read.Failure is { } failed ? AutomatedData.Failed(branch, failed)
                    : AutomatedData.Unknown(branch, $"Its source manifest has no entry for {plan.Repository}.");
            }
        }
        int[] pending = [.. Enumerable.Range(0, results.Length).Where(i => results[i] is null)];
        if (pending.Length > 0)
        {
            string[] heads = [.. pending.Select(i => plan.Targets[i].Head!).Distinct(StringComparer.Ordinal)];
            var parts = plan.Repository.Split('/');
            var variables = new Dictionary<string, string> { ["o"] = parts[0], ["n"] = parts[1] };
            for (var i = 0; i < heads.Length; i++)
                variables[$"r{i}"] = $"refs/heads/{heads[i]}";
            string?[]? found = null;
            string? failure = null;
            try
            {
                var response = await client.GraphQLAsync(credential, account, AutomatedData.HeadsQuery(heads.Length), variables,
                    cancellationToken).ConfigureAwait(false);
                found = AutomatedData.Heads(response, heads.Length);
            }
            catch (GitHubNotificationsException error) when (error.Kind != NotificationFailureKind.Auth)
            {
                failure = CodeflowData.Text(error, "the source repository");
            }
            foreach (var i in pending)
            {
                var (branch, head, manifest) = (plan.Targets[i].Branch!, plan.Targets[i].Head!, commits[plan.Targets[i].Branch!].Commit!);
                results[i] = failure is not null ? AutomatedData.Failed(branch, failure, head, manifest)
                    : found is null ? AutomatedData.Unknown(branch, $"GitHub didn't return repository {plan.Repository} to read {head} from.",
                        source: head, manifest: manifest)
                    : found[Array.IndexOf(heads, head)] is not { } source
                        ? AutomatedData.Unknown(branch, $"GitHub found no branch {head} in {plan.Repository}.", source: head, manifest: manifest)
                    : AutomatedData.Compare(plan.Repository, branch, head, manifest, source);
            }
        }
        return new([.. results.Where((_, i) => !repeated[i]).Select(result => result!)]);
    }

    /// <summary>The branch's manifest entries, or why they couldn't be read. Sign-in failures end the read.</summary>
    private static async Task<ManifestFile> FileAsync(GitHubNotificationsClient client, string branch, GitHubCredential credential,
        GitHubAccount account, CancellationToken cancellationToken)
    {
        try
        {
            using var contents = await client.GetSourceManifestAsync(credential, account, branch, cancellationToken).ConfigureAwait(false);
            if (contents is null)
                return new(null, ManifestNotFound);
            using var manifest = AutomatedData.Manifest(contents.RootElement);
            return manifest is null ? new(null, ManifestTooLarge) : new(AutomatedData.Entries(manifest.RootElement), null);
        }
        catch (GitHubNotificationsException error) when (error.Kind != NotificationFailureKind.Auth)
        {
            return new(null, CodeflowData.Text(error, "dotnet/dotnet's source manifest"));
        }
    }
}
