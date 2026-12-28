using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentReview.Core.Notifications;

/// <summary>
/// Maps a notification's subject to what opening it does. Only URLs built from validated parts are produced; GitHub's
/// HTML and comment URLs are never followed.
/// </summary>
internal static partial class NotificationTargets
{
    public const string NoSafeLink = "GitHub didn't give a safe link for this notification.";

    public static NotificationTarget Map(string? subjectType, string? subjectUrl, string? title, long repositoryId,
        string? fullName)
    {
        if (repositoryId <= 0 || fullName is null || FullNamePattern().Match(fullName) is not { Success: true } name
            || name.Groups[2].Value is "." or "..")
            return new NotificationTarget.None(NoSafeLink, null);

        var (owner, repository) = (name.Groups[1].Value, name.Groups[2].Value);
        var page = new Uri($"https://github.com/{owner}/{repository}");
        if (subjectUrl is null || SubjectPattern().Match(subjectUrl) is not { Success: true } subject
            || !string.Equals(subject.Groups[1].Value, owner, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(subject.Groups[2].Value, repository, StringComparison.OrdinalIgnoreCase))
            return subjectType is "PullRequest" or "Issue" or "Commit"
                ? new NotificationTarget.None(NoSafeLink, page)
                : new NotificationTarget.None($"GitHub has no direct link for this {subjectType ?? "kind of"} notification.", page);

        var id = subject.Groups[4].Value;
        switch (subjectType, subject.Groups[3].Value)
        {
            case ("PullRequest", "pulls") or ("Issue", "issues")
                when id[0] != '0' && int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number):
                var pullRequest = subjectType == "PullRequest";
                return new NotificationTarget.Item(new GitHubItemTarget("github.com", repositoryId, number,
                    pullRequest ? WorkspaceItemKind.PullRequest : WorkspaceItemKind.Issue, title, fullName,
                    new Uri($"{page}/{(pullRequest ? "pull" : "issues")}/{number.ToString(CultureInfo.InvariantCulture)}")));
            case ("Commit", "commits") when CommitPattern().IsMatch(id):
                return new NotificationTarget.Commit(new Uri($"{page}/commit/{id}"));
            default:
                return new NotificationTarget.None(NoSafeLink, page);
        }
    }

    [GeneratedRegex(@"^([A-Za-z0-9-]{1,39})/([A-Za-z0-9._-]{1,100})\z")]
    private static partial Regex FullNamePattern();

    // Compared against the raw string, so encodings, other hosts, ports, user info, and extra segments never match.
    [GeneratedRegex(@"^https://api\.github\.com/repos/([A-Za-z0-9-]{1,39})/([A-Za-z0-9._-]{1,100})/(pulls|issues|commits)/([0-9a-f]{1,64})\z")]
    private static partial Regex SubjectPattern();

    [GeneratedRegex(@"^(?:[0-9a-f]{40}|[0-9a-f]{64})\z")]
    private static partial Regex CommitPattern();
}
