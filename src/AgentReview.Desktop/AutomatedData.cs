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
internal sealed record ManifestBranch(string? Branch, ManifestState State, string Text, Uri? Compare = null);

internal sealed record ManifestResult(ImmutableArray<ManifestBranch> Branches);

/// <summary>A dotnet/dotnet branch to read the manifest of, with the source branch to compare, or why it can't be.</summary>
internal sealed record ManifestTarget(string? Branch, string? Head, string? Unknown);

/// <param name="Repository">The favorite's <c>owner/name</c> on github.com.</param>
internal sealed record ManifestPlan(string Repository, ImmutableArray<ManifestTarget> Targets);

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
    /// The group vs-insertions lists a pull request in: a merge by the branches its title names, falling back to its
    /// target; a Dependabot update by its target and the dependency its title names; any other by its target.
    /// </summary>
    public static string Group(AutomatedKind kind, CodeflowPr pr)
    {
        var target = pr.BaseBranch is { Length: > 0 } branch ? branch : UnknownBranch;
        if (kind == AutomatedKind.Merge)
        {
            var (source, into) = MergeBranches(pr.Title);
            return $"{(source is { Length: > 0 } ? source : UnknownBranch)} => {(into is { Length: > 0 } ? into : target)}";
        }
        if (kind == AutomatedKind.Dependabot)
        {
            var bump = Bump().Match(pr.Title);
            return $"{target} · {(!bump.Success ? "unknown dependency"
                : bump.Groups["group"].Success ? bump.Groups["group"].Value + " group" : bump.Groups["dependency"].Value)}";
        }
        return target;
    }

    private const string UnknownBranch = "unknown branch";

    /// <summary>
    /// The branches a merge title names, read as vs-insertions reads them: <c>Merge branch '&lt;source&gt;'</c>, then
    /// <c>=&gt; '&lt;target&gt;'</c>, where a name without its closing quote runs to the end of the title.
    /// </summary>
    private static (string? Source, string? Target) MergeBranches(string title)
    {
        const string Merge = "Merge branch '";
        const string Into = "=> '";
        var at = title.IndexOf(Merge, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
            return (null, null);
        var (source, end) = Quoted(title, at + Merge.Length);
        var into = end < 0 ? -1 : title.IndexOf(Into, end, StringComparison.Ordinal);
        return (source, into < 0 ? null : Quoted(title, into + Into.Length).Name);
    }

    /// <summary>The name from <paramref name="start"/> to the next quote, and the index after that quote, or -1 at the end.</summary>
    private static (string Name, int End) Quoted(string title, int start)
    {
        var close = title.IndexOf('\'', start);
        return close < 0 ? (title[start..], -1) : (title[start..close], close + 1);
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
                return new AutomatedGroup(kind, Group(kind, prs[0]), source,
                    [.. prs.Select(pr => new AutomatedRow(kind, pr, CodeflowData.UnknownChecks))]);
            })
            .OrderBy(group => group.Label, StringComparer.OrdinalIgnoreCase)),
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
        // Each subscription into a branch is resolved, so one without a usable mapping doesn't hide another's; a branch is
        // unknown only when none of its subscriptions can be compared.
        return [.. subscriptions.Select(subscription => Target(subscription, flows.Channels))
            .GroupBy(target => target.Branch ?? "", StringComparer.Ordinal)
            .Select(branch => branch.FirstOrDefault(target => target.Unknown is null) ?? branch.First())];
    }

    private static ManifestTarget Target(MaestroSubscription subscription, ImmutableArray<MaestroDefaultChannel> channels)
    {
        if (subscription.Branch is not { Length: > 0 } branch)
            return new(null, null, "Its subscription into dotnet/dotnet names no branch.");
        if (channels.IsDefault)
            return new(branch, null, "Maestro's default channels couldn't be read.");
        var mapping = MaestroData.Mapping(subscription, channels);
        return mapping is not { Enabled: true } ? new(branch, null, "No enabled default channel maps its channel.")
            : mapping.Branch is not { } head ? new(branch, null, "Its default channel names no branch.")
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
                && CodeflowData.GitHub(uri) is { } name
                && entry.TryGetProperty("commitSha", out var commit) && commit.ValueKind == JsonValueKind.String
                && commit.GetString() is { } sha && Sha().IsMatch(sha))
                entries.TryAdd(name, sha);
        }
        return entries;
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
    /// Each branch's head commit, or null for a branch GitHub found no ref for; null when it found no repository, which is
    /// the only error it may tie to the answer. An error tied to a branch could hide its commit, so it fails the read.
    /// </summary>
    public static string?[]? Heads(GraphQLResponse response, int count)
    {
        if (!response.Data!.TryGetValue("repository", out var repository)
            || (response.Errors ?? []).Any(error => error.Path is not [{ } only] || only.GetString() != "repository"
                || repository.ValueKind != JsonValueKind.Null))
            throw CodeflowData.Unreadable();
        if (repository.ValueKind == JsonValueKind.Null)
            return null;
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
            ? new(branch, ManifestState.Current, $"{at}: up to date with {head} ({Short(source)}).")
            : new(branch, ManifestState.Behind, $"{at}: has {Short(manifest)}; {head} is at {Short(source)}.",
                new Uri($"https://github.com/{repository}/compare/{manifest}...{source}"));
    }

    public static ManifestBranch Unknown(string? branch, string reason) =>
        new(branch, ManifestState.Unknown, $"{(branch is null ? "dotnet/dotnet" : $"dotnet/dotnet {branch}")}: unknown. {reason}");

    public static ManifestBranch Failed(string branch, string reason) =>
        new(branch, ManifestState.Failed, $"dotnet/dotnet {branch}: couldn't check. {reason}");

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

    public static async Task<ManifestResult> ReadManifestAsync(GitHubNotificationsClient client, ManifestPlan plan,
        GitHubCredential credential, GitHubAccount account, CancellationToken cancellationToken)
    {
        var results = new ManifestBranch?[plan.Targets.Length];
        var commits = new Dictionary<string, (string? Commit, string? Failure)>(StringComparer.Ordinal);
        for (var i = 0; i < plan.Targets.Length; i++)
        {
            var target = plan.Targets[i];
            if (target.Unknown is { } reason)
            {
                results[i] = AutomatedData.Unknown(target.Branch, reason);
                continue;
            }
            var branch = target.Branch!;
            if (!commits.TryGetValue(branch, out var read))
                commits[branch] = read = await CommitAsync(client, plan.Repository, branch, credential, account, cancellationToken).ConfigureAwait(false);
            if (read.Failure is { } failed)
                results[i] = AutomatedData.Failed(branch, failed);
            else if (read.Commit is null)
                results[i] = AutomatedData.Unknown(branch, $"Its source manifest has no entry for {plan.Repository}.");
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
                var (branch, head) = (plan.Targets[i].Branch!, plan.Targets[i].Head!);
                results[i] = failure is not null ? AutomatedData.Failed(branch, failure)
                    : found is null ? AutomatedData.Unknown(branch, $"GitHub found no repository {plan.Repository}.")
                    : found[Array.IndexOf(heads, head)] is not { } source
                        ? AutomatedData.Unknown(branch, $"GitHub found no branch {head} in {plan.Repository}.")
                    : AutomatedData.Compare(plan.Repository, branch, head, commits[branch].Commit!, source);
            }
        }
        return new([.. results.Select(result => result!)]);
    }

    /// <summary>The favorite's commit in the manifest at the branch, or why it couldn't be read. Sign-in failures end the read.</summary>
    private static async Task<(string? Commit, string? Failure)> CommitAsync(GitHubNotificationsClient client, string repository,
        string branch, GitHubCredential credential, GitHubAccount account, CancellationToken cancellationToken)
    {
        try
        {
            using var contents = await client.GetSourceManifestAsync(credential, account, branch, cancellationToken).ConfigureAwait(false);
            if (contents is null)
                return (null, ManifestNotFound);
            using var manifest = AutomatedData.Manifest(contents.RootElement);
            return manifest is null ? (null, ManifestTooLarge)
                : (AutomatedData.Entries(manifest.RootElement).GetValueOrDefault(repository), null);
        }
        catch (GitHubNotificationsException error) when (error.Kind != NotificationFailureKind.Auth)
        {
            return (null, CodeflowData.Text(error, "dotnet/dotnet's source manifest"));
        }
    }
}
