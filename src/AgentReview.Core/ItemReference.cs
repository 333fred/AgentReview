using System.Globalization;

namespace AgentReview.Core;

/// <summary>A pull request or issue named by its GitHub.com URL, or by <c>owner/repo#123</c>.</summary>
/// <param name="Repository">The <c>github.com/owner/name</c> repository.</param>
/// <param name="Kind">What a URL says the item is, or null for a short reference, which can name either.</param>
public sealed record ItemReference(string Repository, int Number, WorkspaceItemKind? Kind)
{
    /// <summary><c>owner/repo#123</c>.</summary>
    public string Display => ShortRepository(Repository) + "#" + Number.ToString(CultureInfo.InvariantCulture);

    /// <summary>A <c>github.com/owner/name</c> repository as people write it, without the host.</summary>
    public static string ShortRepository(string repository) =>
        repository.StartsWith(GitHubDotCom.Host + "/", StringComparison.OrdinalIgnoreCase)
            ? repository[(GitHubDotCom.Host.Length + 1)..] : repository;

    /// <summary>
    /// Whether the text is written as a reference rather than as a search, so a mistake in it can be explained
    /// instead of searched for.
    /// </summary>
    public static bool LooksLikeReference(string? text)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
            return false;
        if (HasWebScheme(text))
            return true;
        return !text.Any(char.IsWhiteSpace) && text.Contains('/') &&
            (text.Contains('#') || text.Split('/') is [var host, _, _, "pull" or "pulls" or "issues", ..] && host.Contains('.'));
    }

    /// <summary>
    /// Parses a pasted reference, or explains why it isn't one. Errors don't repeat a URL, which can hold credentials.
    /// </summary>
    public static bool TryParse(string? text, out ItemReference reference, out string error)
    {
        reference = null!;
        error = "";
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            error = "Paste a pull request or issue URL, or owner/repo#123.";
            return false;
        }

        // A host followed by more than owner/repo is a URL without its scheme, even when it links to a comment.
        if (!HasWebScheme(text) && text.Split('/') is [var bare, _, _, _, ..] && bare.Contains('.'))
            text = "https://" + text;

        var parsed = HasWebScheme(text) ? ParseUrl(text, out error) : ParseShort(text, out error);
        if (parsed is null)
            return false;

        reference = parsed;
        return true;
    }

    private static ItemReference? ParseUrl(string text, out string error)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")
            || Uri.CheckHostName(uri.IdnHost) != UriHostNameType.Dns)
        {
            error = "That isn't a valid web address.";
            return null;
        }

        if (!string.Equals(uri.IdnHost, GitHubDotCom.Host, StringComparison.Ordinal))
        {
            error = NotGitHubDotCom;
            return null;
        }

        if (uri.UserInfo.Length != 0 || !uri.IsDefaultPort)
        {
            error = "GitHub URLs don't have a user name or port.";
            return null;
        }

        var segments = uri.AbsolutePath.Trim('/').Split('/');
        if (segments is not [var owner, var name, "pull" or "pulls" or "issues", var number, ..])
        {
            error = "The URL doesn't point at a pull request or issue. Use one like https://github.com/owner/repo/pull/123.";
            return null;
        }

        return Create(owner, name, number, segments[2] == "issues" ? WorkspaceItemKind.Issue : WorkspaceItemKind.PullRequest,
            out error);
    }

    private static ItemReference? ParseShort(string text, out string error)
    {
        var hash = text.LastIndexOf('#');
        if (hash < 0)
        {
            error = "That isn't a reference. Use a pull request or issue URL, or owner/repo#123.";
            return null;
        }

        var repository = text[..hash];
        var number = text[(hash + 1)..];
        switch (repository.Split('/'))
        {
            case [var owner, var name]:
                return Create(owner, name, number, null, out error);
            case [var host, var owner, var name] when string.Equals(host, GitHubDotCom.Host, StringComparison.OrdinalIgnoreCase):
                return Create(owner, name, number, null, out error);
            case [var host, _, _] when Uri.CheckHostName(host) == UriHostNameType.Dns && host.Contains('.'):
                error = NotGitHubDotCom;
                return null;
            default:
                error = repository.Length == 0
                    ? "The reference needs a repository before the number, as in owner/repo#123."
                    : "That isn't a repository. Use owner/repo#123.";
                return null;
        }
    }

    private const string NotGitHubDotCom = "That isn't on github.com. " + GitHubDotCom.OnlyMessage;

    private static ItemReference? Create(string owner, string name, string number, WorkspaceItemKind? kind, out string error)
    {
        if (!new RepositoryRecord(Guid.Empty, owner, name).HasValidName)
        {
            error = "That isn't a valid GitHub repository name.";
            return null;
        }

        if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value <= 0)
        {
            error = number.Length == 0
                ? "The reference needs a pull request or issue number."
                : "That isn't a pull request or issue number.";
            return null;
        }

        error = "";
        return new($"{GitHubDotCom.Host}/{owner}/{name}", value, kind);
    }

    private static bool HasWebScheme(string text) =>
        text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A referenced pull request or issue as GitHub knows it.</summary>
/// <param name="Repository">The repository's current <c>github.com/owner/name</c>, which may differ from the reference's.</param>
/// <param name="Author">The login of whoever opened it, or null when GitHub names no one, as for a deleted account.</param>
public sealed record ResolvedItem(string Repository, int Number, WorkspaceItemKind Kind, string Title, string? Author = null);
