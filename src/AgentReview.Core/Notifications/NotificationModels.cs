using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;

namespace AgentReview.Core.Notifications;

/// <summary>The GitHub.com account a credential was verified as, identified by its numeric ID.</summary>
public sealed record GitHubAccount(long Id, string Login)
{
    public string Key => $"github.com/{Id.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>Where opening a notification goes. Only an exact pull request, issue, or commit is a direct target.</summary>
public abstract record NotificationTarget
{
    private NotificationTarget()
    {
    }

    public sealed record Item(GitHubItemTarget Target) : NotificationTarget;

    public sealed record Commit(Uri WebUrl) : NotificationTarget;

    /// <param name="RepositoryPage">The repository's landing page, which isn't the notification and never marks it read.</param>
    public sealed record None(string Message, Uri? RepositoryPage) : NotificationTarget;
}

/// <param name="OwnedByOrganization">Whether the repository's owner is an organization rather than a user.</param>
/// <param name="Unread">Whether GitHub lists the thread as unread; only a feed that includes read threads has read ones.</param>
public sealed record NotificationThread(string Id, long RepositoryId, string RepositoryFullName, string SubjectType,
    string Title, string? Reason, DateTimeOffset UpdatedAt, NotificationTarget Target, bool OwnedByOrganization, bool Unread = true);

/// <summary>Every thread from one complete chain of pages.</summary>
public sealed record NotificationSnapshot(GitHubAccount Account, ImmutableArray<NotificationThread> Threads,
    DateTimeOffset FetchedAt, TimeSpan PollInterval);

public enum NotificationFailureKind { Auth, Permission, RateLimited, Network, Inconsistent, TooMany }

/// <summary>
/// A notifications request that failed. Messages are fixed text and never include credentials or response bodies.
/// </summary>
/// <param name="NotBefore">The earliest time GitHub allows another request, when it said.</param>
public sealed class GitHubNotificationsException(NotificationFailureKind kind, string message, DateTimeOffset? notBefore = null)
    : Exception(message)
{
    public NotificationFailureKind Kind { get; } = kind;
    public DateTimeOffset? NotBefore { get; } = notBefore;

    /// <summary>The longest wait GitHub asked for in the responses the failed load received, when it received any.</summary>
    public TimeSpan? PollInterval { get; internal set; }

    /// <summary>Whether the request got no response, so GitHub may or may not have acted on it.</summary>
    public bool Unanswered { get; init; }

    /// <summary>The account the failing load verified before it failed, or null when it couldn't tell.</summary>
    public GitHubAccount? Account { get; internal set; }

    /// <summary>Whether the failure showed a different account, so what was shown for the earlier one was dropped.</summary>
    public bool AccountChanged { get; internal set; }
}

internal sealed record NotificationJson(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt,
    [property: JsonPropertyName("subject")] NotificationSubjectJson? Subject,
    [property: JsonPropertyName("repository")] NotificationRepositoryJson? Repository,
    [property: JsonPropertyName("unread")] bool? Unread);

internal sealed record NotificationSubjectJson(
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("url")] string? Url,
    [property: JsonPropertyName("type")] string? Type);

internal sealed record NotificationRepositoryJson(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("full_name")] string? FullName,
    [property: JsonPropertyName("owner")] NotificationOwnerJson? Owner);

internal sealed record NotificationOwnerJson([property: JsonPropertyName("type")] string? Type);

internal sealed record GitHubUserJson(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("login")] string? Login);

[JsonSerializable(typeof(NotificationJson[]))]
[JsonSerializable(typeof(GitHubUserJson))]
internal sealed partial class NotificationJsonContext : JsonSerializerContext;
