namespace AgentReview.Core;

/// <summary>GitHub.com, the only GitHub host AgentReview works with.</summary>
public static class GitHubDotCom
{
    public const string Host = "github.com";

    internal const string OnlyMessage = "AgentReview works with GitHub.com only.";

    /// <summary>Whether the text is a <c>github.com/owner/name</c> repository.</summary>
    internal static bool IsRepository(string? slug) =>
        slug is not null && slug.Split('/') is [var host, var owner, var name]
        && string.Equals(host, Host, StringComparison.OrdinalIgnoreCase)
        && new RepositoryRecord(Guid.Empty, owner, name).HasValidName;

    /// <summary>The <c>owner/name</c> part of a <c>github.com/owner/name</c> repository.</summary>
    /// <exception cref="ArgumentException">The repository isn't on GitHub.com.</exception>
    internal static string OwnerAndName(string slug) => IsRepository(slug)
        ? slug[(Host.Length + 1)..]
        : throw new ArgumentException(OnlyMessage + " The repository must be github.com/owner/name.", nameof(slug));
}
