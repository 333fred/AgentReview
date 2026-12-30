using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentReview.Core.AzureDevOps;

namespace AgentReview.Desktop;

internal enum InsertionStatus { Active, Draft, Completed, Abandoned }

/// <summary>A build that failed, named by Azure DevOps but linked only through its numeric ID.</summary>
internal sealed record InsertionBuild(int Id, string Definition, string Number);

/// <param name="Builds">How many builds Azure DevOps listed for the pull request.</param>
/// <param name="Validation">A summary of the validation threads, built from counts rather than their text.</param>
internal sealed record InsertionChecks(ImmutableArray<string> FailingPolicies, ImmutableArray<InsertionBuild> FailingBuilds,
    int Builds, string Validation);

/// <summary>A pull request's checks: loaded, failed with no checks, or failed while showing the checks loaded before.</summary>
internal sealed record InsertionDetails(InsertionChecks? Checks, string? Error)
{
    public bool IsStale => Checks is not null && Error is not null;
}

internal sealed record InsertionRow(int Id, string Title, string? Product, InsertionStatus Status, DateTimeOffset Created);

/// <summary>What Azure DevOps returned, read strictly: anything malformed is an invalid response rather than skipped.</summary>
internal static partial class InsertionData
{
    public static InsertionRow Row(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object
            || !item.TryGetProperty("pullRequestId", out var id) || PositiveInt(id) is not { } number
            || String(item, "title") is not { } title
            || String(item, "creationDate") is not { } created
            || !DateTimeOffset.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var createdAt)
            || String(item, "status") is not { } status
            || item.TryGetProperty("isDraft", out var draft) && draft.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw Invalid();
        var isDraft = draft.ValueKind == JsonValueKind.True;
        return new(number, title, ProductOf(title), status switch
        {
            "active" => isDraft ? InsertionStatus.Draft : InsertionStatus.Active,
            "completed" => InsertionStatus.Completed,
            "abandoned" => InsertionStatus.Abandoned,
            _ => throw Invalid(),
        }, createdAt);
    }

    public static string Creator(JsonElement item) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty("createdBy", out var by) && by.ValueKind == JsonValueKind.Object
            && String(by, "id") is { } id ? id : throw Invalid();

    // Adapted from the title grammar of TitleParser in jjonescz/vs-insertions, used with the maintainer's permission.
    [GeneratedRegex("""(?<repo>\w*|VS Unit Testing|VS Test Platform|VS Code Coverage) '[^']+/[\d.]+' (?<suffix>.*)Insertion into .*$""",
        RegexOptions.None, 250)]
    private static partial Regex InsertionTitle { get; }

    [GeneratedRegex("""Insert\s+(?<repo>\S+)\s+\S+\s+[\d.]+\s+Payload into\s+\S+""", RegexOptions.None, 250)]
    private static partial Regex PayloadTitle { get; }

    /// <summary>The product an insertion title names, or null when it doesn't follow a known form.</summary>
    public static string? ProductOf(string title)
    {
        try
        {
            var match = InsertionTitle.Match(title) is { Success: true } insertion ? insertion : PayloadTitle.Match(title);
            if (!match.Success || match.Groups["repo"].Value is not { Length: > 0 } repo)
                return null;
            // As in vs-insertions, text before "Insertion into" names further products, as in "Razor and LiveShare".
            var suffix = match.Groups["suffix"].Value;
            return (suffix.Length != 0 ? $"{repo} {suffix}" : repo).Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    public static ImmutableArray<string> FailingPolicies(ImmutableArray<JsonElement> evaluations) => [.. evaluations
        .Where(evaluation => (evaluation.ValueKind == JsonValueKind.Object ? String(evaluation, "status") : null) switch
        {
            "rejected" or "broken" => true,
            null => throw Invalid(),
            _ => false,
        })
        .Select(evaluation => Nested(evaluation, "configuration", "settings", "displayName")
            ?? Nested(evaluation, "configuration", "type", "displayName") ?? "Unnamed policy")];

    /// <summary>The latest build of each definition, when it failed.</summary>
    public static ImmutableArray<InsertionBuild> FailingBuilds(ImmutableArray<JsonElement> builds) => [.. builds
        .Select(build => build.ValueKind == JsonValueKind.Object
            && build.TryGetProperty("id", out var id) && PositiveInt(id) is { } number
            && build.TryGetProperty("definition", out var definition) && definition.ValueKind == JsonValueKind.Object
            && definition.TryGetProperty("id", out var definitionId) && PositiveInt(definitionId) is { } definitionNumber
            && String(build, "buildNumber") is { } buildNumber
            ? (Build: new InsertionBuild(number, String(definition, "name") ?? $"Definition {definitionNumber}", buildNumber),
                Definition: definitionNumber, Result: String(build, "result"))
            : throw Invalid())
        .GroupBy(build => build.Definition)
        .Select(group => group.MaxBy(build => build.Build.Id))
        .Where(latest => latest.Result == "failed")
        .Select(latest => latest.Build)
        .OrderBy(build => build.Definition, StringComparer.CurrentCultureIgnoreCase)];

    private static readonly (string Name, Regex Start)[] s_runs =
    [
        ("DDRIT", StartRegex("We've started VS64 Perf DDRITs")),
        ("Speedometer-Scoped", StartRegex("We've started Speedometer-Scoped")),
        ("Speedometer", StartRegex("We've started Speedometer(?!-Scoped)")),
    ];

    private static Regex StartRegex(string pattern) => new(pattern, RegexOptions.None, TimeSpan.FromMilliseconds(250));

    /// <summary>
    /// How each validation run reported in the latest thread that started it, as counts and fixed words. Adapted from
    /// RpsParser in jjonescz/vs-insertions.
    /// </summary>
    public static string Validation(ImmutableArray<JsonElement> threads)
    {
        var comments = threads.Select(thread => thread.ValueKind != JsonValueKind.Object ? throw Invalid()
            : thread.TryGetProperty("comments", out var list) ? list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Where(comment => comment.ValueKind == JsonValueKind.Object).ToArray() : throw Invalid()
            : []).ToArray();
        var parts = new List<string>();
        foreach (var (name, start) in s_runs)
        {
            var thread = comments.LastOrDefault(thread => thread.Any(comment => Matches(start, Content(comment))));
            if (thread is null)
                continue;
            // As in vs-insertions, the latest report with a result it understands, so a later note doesn't hide one.
            var reports = thread.Where(comment =>
                    Nested(comment, "author", "displayName")?.StartsWith("VSEng", StringComparison.Ordinal) == true)
                .Select(comment => Outcome(Content(comment))).ToArray();
            parts.Add($"{name}: {(reports.Length == 0 ? "running" : reports.LastOrDefault(outcome => outcome != UnknownResult) ?? reports[^1])}");
        }
        return parts.Count == 0 ? "No DDRIT or Speedometer runs found." : string.Join(" · ", parts);
    }

    private const string UnknownResult = "unknown result";

    private static string Outcome(string text)
    {
        if (text.Contains("test run passed", StringComparison.OrdinalIgnoreCase))
            return "passed";
        var regressions = Count(text, "regression");
        var broken = Count(text, "broken test");
        if (broken is > 0)
            return $"{Plural(regressions ?? 0, "regression")}, {Plural(broken.Value, "broken test")}";
        if (regressions is { } found)
            return Plural(found, "regression");
        if (text.Contains("no baseline", StringComparison.OrdinalIgnoreCase))
            return "missing baseline";
        return text.Contains("infrastructure issue", StringComparison.OrdinalIgnoreCase) ? "infrastructure issue" : UnknownResult;
    }

    private static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    private static int? Count(string text, string label)
    {
        try
        {
            var match = Regex.Match(text, $@"(\d{{1,9}}) {label}", RegexOptions.None, TimeSpan.FromMilliseconds(250));
            return match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static bool Matches(Regex start, string text)
    {
        try
        {
            return start.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static string Content(JsonElement comment) => (String(comment, "content") ?? "").Replace("**", "", StringComparison.Ordinal);

    private static int? PositiveInt(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number > 0 ? number : null;

    private static string? String(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Nested(JsonElement item, params string[] names)
    {
        foreach (var name in names[..^1])
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(name, out item))
                return null;
        }
        return item.ValueKind == JsonValueKind.Object ? String(item, names[^1]) : null;
    }

    private static AdoFailureException Invalid() => new(AdoFailure.InvalidResponse);
}
