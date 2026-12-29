using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace AgentReview.Core.Hotlist;

/// <summary>A GitHub notification thread about a pull request.</summary>
/// <param name="Reason">GitHub's reason for the notification, such as <c>mention</c>.</param>
public sealed record HotlistNotification(string ThreadId, string Host, long RepositoryId, int Number,
    DateTimeOffset UpdatedAt, bool Unread, string? Reason)
{
    public HotlistPullRequestKey Key => new(new(Host, RepositoryId), Number);
}

public readonly record struct HotlistPullRequestKey(HotlistRepositoryKey Repository, int Number);

/// <summary>Every notification thread about one pull request.</summary>
/// <param name="Threads">The threads, oldest first.</param>
public sealed record HotlistGroup(HotlistPullRequestKey Key, ImmutableArray<HotlistNotification> Threads)
{
    public HotlistNotification Newest => Threads[^1];

    public DateTimeOffset UpdatedAt => Newest.UpdatedAt;

    public bool Unread => Threads.Any(thread => thread.Unread);

    public bool Mentioned => Threads.Any(thread => thread.Reason == "mention");
}

public enum HotlistReviewState
{
    Pending,
    Commented,
    Approved,
    ChangesRequested,
    Dismissed,
}

public sealed record HotlistReview(string? Author, HotlistReviewState State);

/// <summary>Something that happened on a pull request that may need a response.</summary>
/// <param name="Actor">Who did it: null when GitHub names nobody, which is ignored, or empty for a commit by an
/// unknown user, which counts as someone other than the viewer.</param>
/// <param name="IsBot">Whether GitHub says the actor is a bot account.</param>
/// <param name="Pending">Whether it's a review that hasn't been submitted.</param>
public sealed record HotlistEvent(string? Actor, bool IsBot, DateTimeOffset Time, bool Pending = false);

/// <summary>The pull request's description, a comment, or a review, with its body as GitHub renders it.</summary>
public sealed record HotlistPost(string? Author, string? BodyHtml, bool Pending = false);

/// <summary>What's happened on a pull request.</summary>
/// <param name="Reviews">Every review, including pending ones, oldest first.</param>
/// <param name="Commenters">The authors of every conversation and review comment.</param>
/// <param name="Timeline">Recent events, oldest first.</param>
/// <param name="Posts">The description, comments and reviews that can mention the viewer.</param>
public sealed record HotlistActivity(bool IsOpen, string Title, ImmutableArray<HotlistReview> Reviews,
    ImmutableArray<string?> Commenters, ImmutableArray<HotlistEvent> Timeline, ImmutableArray<HotlistPost> Posts);

/// <summary>A team's members, which can't be relied on unless every page was read.</summary>
public sealed record HotlistMembership(ImmutableArray<string> Members, bool IsComplete);

/// <summary>A pull request on the hotlist.</summary>
/// <param name="MentionedUnreviewed">Whether a mention-author team member mentioned a viewer who hasn't reviewed it.</param>
public sealed record HotlistEntry(HotlistGroup Group, bool MentionedUnreviewed);

/// <summary>A pull request that can't be decided yet.</summary>
/// <param name="MissingTeams">The teams whose membership is needed but unavailable; empty when the activity is.</param>
public sealed record HotlistUnresolved(HotlistGroup Group, ImmutableArray<HotlistTeam> MissingTeams);

/// <param name="Entries">The hotlist, with unreviewed mentions first, then the most recently notified, then by number.</param>
public sealed record HotlistEvaluation(ImmutableArray<HotlistEntry> Entries, ImmutableArray<HotlistUnresolved> Unresolved);

/// <summary>
/// Picks the pull requests that still need the viewer from their notifications: those no one else on the
/// repository's team has settled, leaving out automated updates and read threads the viewer acted on last.
/// </summary>
public static partial class HotlistEvaluator
{
    public static ImmutableArray<HotlistGroup> Group(IEnumerable<HotlistNotification> notifications) =>
    [
        .. notifications.GroupBy(notification => notification.Key).Select(group => new HotlistGroup(group.Key,
            [.. group.OrderBy(thread => thread.UpdatedAt).ThenBy(thread => thread.ThreadId, StringComparer.Ordinal)])),
    ];

    /// <param name="activity">A pull request's activity, or null when it couldn't be read.</param>
    /// <param name="membership">A team's membership, or null when it couldn't be read.</param>
    public static HotlistEvaluation Evaluate(HotlistRules rules, string viewer,
        IEnumerable<HotlistNotification> notifications, Func<HotlistPullRequestKey, HotlistActivity?> activity,
        Func<HotlistTeam, HotlistMembership?> membership)
    {
        // Each team's known members, and whether they're all of them.
        var teams = new Dictionary<HotlistTeam, (HashSet<string> Known, bool Complete)>();
        (HashSet<string> Known, bool Complete) Lookup(HotlistTeam team)
        {
            if (!teams.TryGetValue(team, out var members))
            {
                var found = membership(team);
                teams[team] = members = (new(found?.Members ?? [], StringComparer.OrdinalIgnoreCase), found?.IsComplete == true);
            }

            return members;
        }

        var entries = new List<HotlistEntry>();
        var unresolved = new List<HotlistUnresolved>();
        foreach (var group in Group(notifications))
        {
            if (rules.Find(group.Key.Repository) is not { } ruleSet)
                continue;
            if (activity(group.Key) is not { } pr)
            {
                unresolved.Add(new(group, []));
                continue;
            }

            if (!pr.IsOpen || ruleSet.IsAutomatedUpdate(pr.Title) || !group.Unread && Same(LastActor(pr.Timeline), viewer))
                continue;

            var viewerActive = pr.Reviews.Any(review => Same(review.Author, viewer)) ||
                pr.Commenters.Any(commenter => Same(commenter, viewer));
            if (!viewerActive)
            {
                var (known, complete) = Lookup(ruleSet.EligibilityTeam);
                var needed = TeamLeavesViewerNeeded(known, complete, pr);
                if (needed is null)
                {
                    unresolved.Add(new(group, [ruleSet.EligibilityTeam]));
                    continue;
                }

                if (needed == false)
                    continue;
            }

            var mentioned = false;
            var decided = pr.Reviews.Any(review => Same(review.Author, viewer) &&
                review.State is HotlistReviewState.Approved or HotlistReviewState.ChangesRequested or HotlistReviewState.Dismissed);
            if (group.Mentioned && !decided)
            {
                var authors = pr.Posts.Where(post => !post.Pending && post.Author is not null &&
                    MentionsViewer(post.BodyHtml, viewer)).Select(post => post.Author!).ToArray();
                mentioned = authors.Any(author => ruleSet.MentionAuthorTeams.Any(team => Lookup(team).Known.Contains(author)));
                // Unknown members matter only when they could have written one of the mentions.
                if (!mentioned && authors.Length != 0)
                {
                    var missing = ruleSet.MentionAuthorTeams.Where(team => !Lookup(team).Complete).ToImmutableArray();
                    if (!missing.IsEmpty)
                    {
                        unresolved.Add(new(group, missing));
                        continue;
                    }
                }
            }

            entries.Add(new(group, mentioned));
        }

        return new(
            [.. entries.OrderByDescending(entry => entry.MentionedUnreviewed).ThenBy(entry => entry.Group, Order)],
            [.. unresolved.OrderBy(entry => entry.Group, Order)]);
    }

    /// <summary>
    /// Whether the team hasn't settled the pull request: no one on it has reviewed or commented, or exactly one
    /// member's latest decision is an approval. Null when that depends on whether people missing from an incomplete
    /// membership are on the team.
    /// </summary>
    private static bool? TeamLeavesViewerNeeded(HashSet<string> known, bool complete, HotlistActivity pr)
    {
        var actors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var decisions = new Dictionary<string, HotlistReviewState>(StringComparer.OrdinalIgnoreCase);
        foreach (var review in pr.Reviews)
        {
            if (review.State == HotlistReviewState.Pending || review.Author is not { } author)
                continue;
            actors.Add(author);
            // A comment-only review doesn't revoke an approval.
            if (review.State != HotlistReviewState.Commented)
                decisions[author] = review.State;
        }

        actors.UnionWith(pr.Commenters.OfType<string>());
        if (complete)
            actors.IntersectWith(known);

        var approvers = actors.Where(actor => decisions.GetValueOrDefault(actor) == HotlistReviewState.Approved).ToArray();
        var knownApprovals = approvers.Count(known.Contains);
        var knownActive = actors.Overlaps(known);
        var unknownApprovers = approvers.Length - knownApprovals;
        var unknownOthers = actors.Count(actor => !known.Contains(actor)) - unknownApprovers;

        // Which answers some membership of the unknown actors would give.
        bool canBeNeeded, canBeSettled;
        if (knownApprovals >= 2)
            (canBeNeeded, canBeSettled) = (false, true);
        else if (knownApprovals == 1)
            (canBeNeeded, canBeSettled) = (true, unknownApprovers > 0);
        else
            (canBeNeeded, canBeSettled) = (!knownActive || unknownApprovers > 0,
                knownActive || unknownOthers > 0 || unknownApprovers > 1);
        return canBeNeeded && canBeSettled ? null : canBeNeeded;
    }

    /// <summary>Who last acted, ignoring bots and unsubmitted reviews, which don't need a response.</summary>
    private static string? LastActor(ImmutableArray<HotlistEvent> timeline)
    {
        HotlistEvent? latest = null;
        foreach (var item in timeline)
        {
            if (!item.Pending && item.Actor is not null && !item.IsBot && (latest is null || item.Time >= latest.Time))
                latest = item;
        }

        return latest?.Actor;
    }

    /// <summary>Whether the rendered body links the viewer as a user mention, rather than just containing the name.</summary>
    internal static bool MentionsViewer(string? html, string viewer) =>
        html is not null && Links().Matches(html).Any(link => MentionClass().IsMatch(link.Groups[1].Value) &&
            string.Equals(link.Groups[2].Value, "@" + viewer, StringComparison.OrdinalIgnoreCase));

    private static bool Same(string? login, string viewer) =>
        string.Equals(login, viewer, StringComparison.OrdinalIgnoreCase);

    private static readonly Comparer<HotlistGroup> Order = Comparer<HotlistGroup>.Create((left, right) =>
    {
        var result = right.UpdatedAt.CompareTo(left.UpdatedAt);
        if (result == 0)
            result = left.Key.Number.CompareTo(right.Key.Number);
        if (result == 0)
            result = string.CompareOrdinal(left.Key.Repository.Host, right.Key.Repository.Host);
        return result != 0 ? result : left.Key.Repository.Id.CompareTo(right.Key.Repository.Id);
    });

    [GeneratedRegex(@"<a\s+([^>]+)>([^<]*)</a>", RegexOptions.CultureInvariant)]
    private static partial Regex Links();

    [GeneratedRegex("class\\s*=\\s*\"[^\"]*user-mention[^\"]*\"", RegexOptions.CultureInvariant)]
    private static partial Regex MentionClass();
}
