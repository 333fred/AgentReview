namespace AgentReview.Core;

internal static class GitHubRepository
{
    /// <summary>Reads a remote URL as a <c>github.com/owner/name</c> repository.</summary>
    /// <exception cref="NoReviewRemoteException">
    /// The URL isn't a repository, or is on another host. Neither message repeats the URL, which can hold credentials.
    /// </exception>
    public static string ParseRemote(string remote, string url)
    {
        string host;
        string path;
        bool ssh;
        if (url.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("https" or "http" or "ssh" or "git")
                || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            {
                throw Unsupported(remote);
            }

            ssh = uri.Scheme == "ssh";
            if (!ssh && !uri.IsDefaultPort)
            {
                throw Unsupported(remote);
            }

            host = uri.IdnHost;
            path = uri.AbsolutePath.Trim('/');
        }
        else
        {
            var colon = url.IndexOf(':');
            if (colon < 0)
            {
                throw Unsupported(remote);
            }

            var authority = url.AsSpan(0, colon);
            host = authority[(authority.LastIndexOf('@') + 1)..].ToString();
            path = url[(colon + 1)..].Trim('/');
            ssh = true;
        }

        if (path.EndsWith(".git", StringComparison.Ordinal))
        {
            path = path[..^4];
        }

        var slash = path.IndexOf('/');
        if (Uri.CheckHostName(host) != UriHostNameType.Dns || slash < 0
            || !IsName(path.AsSpan(0, slash)) || !IsName(path.AsSpan(slash + 1)))
        {
            throw Unsupported(remote);
        }

        // GitHub's documented SSH-over-443 host is GitHub.com's Git transport, not another GitHub host.
        if (!host.Equals(GitHubDotCom.Host, StringComparison.OrdinalIgnoreCase)
            && !(ssh && host.Equals("ssh.github.com", StringComparison.OrdinalIgnoreCase)))
        {
            throw new NoReviewRemoteException($"The '{remote}' remote isn't on GitHub.com. {GitHubDotCom.OnlyMessage}");
        }

        return $"{GitHubDotCom.Host}/{path}";
    }

    private static bool IsName(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty || name is "." or "..")
        {
            return false;
        }

        foreach (var character in name)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static NoReviewRemoteException Unsupported(string remote) =>
        new($"The '{remote}' remote doesn't identify a GitHub repository. Use a GitHub.com URL with an owner and repository.");
}