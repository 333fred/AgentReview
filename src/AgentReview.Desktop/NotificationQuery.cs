using System.Collections.Frozen;
using AgentReview.Core.Notifications;

namespace AgentReview.Desktop;

/// <summary>
/// A Notifications query: GitHub inbox qualifiers the loaded threads can answer, every one of which must match, and words
/// searched for in titles here, which GitHub's inbox doesn't do. Anything else is an error rather than ignored.
/// </summary>
internal sealed class NotificationQuery
{
    internal const string Help = "Filter with repo:owner/name, org:, reason: and is:, as in GitHub's inbox. "
        + "Other words search titles, which only this app does.";

    // GitHub's inbox names, by the reason the REST API gives. The inbox's "participating" stands for several of these,
    // so it isn't offered.
    private static readonly FrozenSet<string> s_reasons = FrozenSet.Create(StringComparer.OrdinalIgnoreCase,
        "assign", "author", "comment", "invitation", "manual", "mention", "review_requested", "security_alert",
        "state_change", "team_mention", "ci_activity");

    // Only subject types notifications have been seen to carry; GitHub's issue and pull request filters are the same one.
    private static readonly FrozenDictionary<string, string[]> s_types = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["check-suite"] = ["CheckSuite"],
        ["commit"] = ["Commit"],
        ["issue-or-pull-request"] = ["Issue", "PullRequest"],
        ["issue"] = ["Issue", "PullRequest"],
        ["pr"] = ["Issue", "PullRequest"],
        ["pull-request"] = ["Issue", "PullRequest"],
        ["release"] = ["Release"],
        ["repository-vulnerability-alert"] = ["RepositoryVulnerabilityAlert"],
        ["discussion"] = ["Discussion"],
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private readonly List<Func<NotificationThread, bool>> _conditions = [];

    private NotificationQuery()
    {
    }

    public static NotificationQuery Empty { get; } = new();

    /// <summary>Why the query can't be applied, or null when it can.</summary>
    public string? Error { get; private init; }

    public bool IsEmpty => _conditions.Count == 0 && Error is null;

    public bool Matches(NotificationThread thread) => Error is null && _conditions.TrueForAll(condition => condition(thread));

    public static NotificationQuery Parse(string text)
    {
        var query = new NotificationQuery();
        foreach (var term in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            // A lone dash is title text, as in "Release - notes".
            if (term.Length > 1 && term.StartsWith('-'))
                return new() { Error = "Excluding with - isn't supported." };
            var colon = term.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0)
            {
                query._conditions.Add(thread => thread.Title.Contains(term, StringComparison.OrdinalIgnoreCase));
                continue;
            }
            var (name, value) = (term[..colon], term[(colon + 1)..]);
            var error = name.ToLowerInvariant() switch
            {
                "repo" or "org" or "reason" or "is" when value.Length == 0 => $"{name}: needs a value.",
                // Neither an owner nor a repository name can contain a colon, nor an owner a slash.
                "repo" when value.Split('/') is [{ Length: > 0 }, { Length: > 0 }] && !value.Contains(':') =>
                    Add(query, thread => thread.RepositoryFullName.Equals(value, StringComparison.OrdinalIgnoreCase)),
                "repo" => "repo: needs an owner and repository, as in repo:owner/repository.",
                "org" when value.AsSpan().ContainsAny('/', ':') => "org: needs one organization, as in org:organization.",
                "org" => Add(query, thread => thread.OwnedByOrganization
                    && thread.RepositoryFullName.StartsWith(value + "/", StringComparison.OrdinalIgnoreCase)),
                "reason" when value.Equals("participating", StringComparison.OrdinalIgnoreCase) =>
                    "reason:participating isn't supported: notifications don't say every way you took part.",
                "reason" => s_reasons.Contains(value.Replace('-', '_'))
                    ? Add(query, thread => string.Equals(thread.Reason, value.Replace('-', '_'), StringComparison.OrdinalIgnoreCase))
                    : $"reason:{value} isn't a reason this page can filter by.",
                "is" when value.ToLowerInvariant() is "read" or "unread" or "saved" or "done" =>
                    $"is:{value} isn't supported: this page shows unread notifications without whether they're saved or done.",
                "is" => s_types.TryGetValue(value.Replace('_', '-'), out var types)
                    ? Add(query, thread => types.Contains(thread.SubjectType, StringComparer.Ordinal))
                    : $"is:{value} isn't a kind of notification this page can filter by.",
                "author" => "author: isn't supported: notifications don't say who started a thread.",
                _ => $"{name}: isn't a filter this page supports.",
            };
            if (error is not null)
                return new() { Error = error };
        }
        return query;
    }

    private static string? Add(NotificationQuery query, Func<NotificationThread, bool> condition)
    {
        query._conditions.Add(condition);
        return null;
    }
}
