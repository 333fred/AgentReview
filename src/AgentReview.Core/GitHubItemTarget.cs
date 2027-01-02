using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace AgentReview.Core;

/// <summary>
/// A pull request or issue found outside a workspace. Its repository is identified by host and numeric ID, so a
/// renamed repository, or another one that reuses its name, can't be mistaken for it.
/// </summary>
public sealed record GitHubItemTarget
{
    /// <exception cref="ArgumentException">Any part is invalid.</exception>
    public GitHubItemTarget(string host, long repositoryId, int number, WorkspaceItemKind kind, string? title,
        string? repositoryHint = null, Uri? webUrl = null)
    {
        if (!TryValidate(host, repositoryId, number, kind, webUrl, out var error))
            throw new ArgumentException(error);
        Host = host.ToLowerInvariant();
        RepositoryId = repositoryId;
        Number = number;
        Kind = kind;
        Title = title ?? "";
        RepositoryHint = repositoryHint;
        WebUrl = webUrl;
    }

    public static bool TryCreate(string? host, long repositoryId, int number, WorkspaceItemKind kind, string? title,
        string? repositoryHint, Uri? webUrl, [NotNullWhen(true)] out GitHubItemTarget? target, out string error)
    {
        target = TryValidate(host, repositoryId, number, kind, webUrl, out error)
            ? new(host, repositoryId, number, kind, title, repositoryHint, webUrl) : null;
        return target is not null;
    }

    public string Host { get; }
    public long RepositoryId { get; }
    public int Number { get; }
    public WorkspaceItemKind Kind { get; }

    /// <summary>For display only; the item's current title comes from GitHub when it's resolved.</summary>
    public string Title { get; }

    /// <summary>The repository's <c>owner/name</c> when the item was found, for display only, never for lookup.</summary>
    public string? RepositoryHint { get; }

    /// <summary>The item's page, only for opening it in a browser.</summary>
    public Uri? WebUrl { get; }

    /// <summary>The same key as <see cref="RepositoryRecord.GitHubIdentity"/>.</summary>
    public string RepositoryIdentity => $"{Host}/{RepositoryId.ToString(CultureInfo.InvariantCulture)}";

    private static bool TryValidate([NotNullWhen(true)] string? host, long repositoryId, int number, WorkspaceItemKind kind,
        Uri? webUrl, out string error)
    {
        error = host is null || !System.Text.Ascii.IsValid(host) || Uri.CheckHostName(host) != UriHostNameType.Dns
                ? $"'{host}' isn't a GitHub host name."
            : repositoryId <= 0 ? "The repository ID must be positive."
            : number <= 0 ? "The item number must be positive."
            : kind is not (WorkspaceItemKind.PullRequest or WorkspaceItemKind.Issue) ? "Only a pull request or issue can be a target."
            : webUrl is not null && (!webUrl.IsAbsoluteUri || webUrl.Scheme is not ("https" or "http")
                || !string.Equals(webUrl.IdnHost, host, StringComparison.OrdinalIgnoreCase))
                ? $"The web address isn't on {host}."
            : "";
        return error.Length == 0;
    }
}
