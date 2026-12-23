using System.Globalization;
using System.Text.Json;

namespace AgentReview.Core;

internal sealed class NoReviewRemoteException(string message) : CommandException(message);
internal sealed class CheckoutIdentityException(string message) : CommandException(message);

/// <summary>Git couldn't fetch through a checkout's remote that was verified to be the repository's.</summary>
internal sealed class GitFetchException(string message) : CommandException(message);

public sealed partial class ReviewService
{
    internal Task<RepositoryRecord> ResolveRepositoryAsync(string slug, CancellationToken token)
    {
        var (host, name) = SplitRepository(slug);
        return ReadRepositoryAsync(host, $"repos/{name}", token);
    }

    internal async Task<RepositoryRecord> ReadRepositoryAsync(string id, CancellationToken token)
    {
        var (host, number) = SplitRepository(id);
        var repository = await ReadRepositoryAsync(host, $"repositories/{number}", token).ConfigureAwait(false);
        return repository.Id == id ? repository : throw new JsonException($"GitHub returned a different repository for {id}.");
    }

    private async Task<RepositoryRecord> ReadRepositoryAsync(string host, string endpoint, CancellationToken token)
    {
        var json = await RunGitHubRawAsync(Path.GetTempPath(), host, ["api", "--hostname", host, endpoint], token)
            .ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("id", out var id)
            && id.TryGetInt64(out var number) && root.TryGetProperty("full_name", out var name)
            && name.ValueKind == JsonValueKind.String && name.GetString()!.Split('/') is [var owner, var repository])
        {
            var record = new RepositoryRecord($"{host.ToLowerInvariant()}/{number.ToString(CultureInfo.InvariantCulture)}",
                owner, repository);
            if (record.HasValidIdentity)
                return record;
        }

        throw new JsonException("GitHub did not return a valid repository ID and name.");
    }

    private static (string Host, string Path) SplitRepository(string value)
    {
        var slash = value.IndexOf('/');
        return (value[..slash], value[(slash + 1)..]);
    }

    /// <summary>
    /// The repository a Copilot session worked in, from the name its CLI recorded: <paramref name="checkout"/> itself,
    /// or a fork or parent of it. A name now held by a repository unrelated to the checkout's says nothing about the
    /// session, so it gives null, as does a lookup that couldn't tell.
    /// </summary>
    public async Task<string?> ResolveSessionRepositoryAsync(string checkout, string recordedName, CancellationToken token)
    {
        var (host, number) = SplitRepository(checkout);
        try
        {
            var recorded = await ReadRepositoryFamilyAsync(host, $"repos/{recordedName}", token).ConfigureAwait(false);
            if (recorded.Id == number || recorded.Parents.Contains(number))
                return $"{host}/{recorded.Id}";
            var own = await ReadRepositoryFamilyAsync(host, $"repositories/{number}", token).ConfigureAwait(false);
            return own.Id == number && own.Parents.Contains(recorded.Id) ? $"{host}/{recorded.Id}" : null;
        }
        catch (Exception error) when (error is CommandException or JsonException && !token.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<(string Id, string[] Parents)> ReadRepositoryFamilyAsync(string host, string endpoint, CancellationToken token)
    {
        var json = await RunGitHubRawAsync(Path.GetTempPath(), host, ["api", "--hostname", host, endpoint], token)
            .ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        static string? Id(JsonElement element) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty("id", out var id) && id.TryGetInt64(out var number)
                ? number.ToString(CultureInfo.InvariantCulture) : null;
        return Id(root) is { } own
            ? (own, [.. new[] { "parent", "source" }.Select(name => root.TryGetProperty(name, out var related) ? Id(related) : null)
                .OfType<string>()])
            : throw new JsonException("GitHub did not return a valid repository ID.");
    }

    // A repository's node ID never changes and GitHub doesn't reuse repository IDs, so a lookup holds for the session.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _repositoryNodes = new();

    private async Task<string> RepositoryNodeAsync(string id, CancellationToken token)
    {
        if (_repositoryNodes.TryGetValue(id, out var cached))
            return cached;
        var (host, number) = SplitRepository(id);
        var node = (await RunGitHubRawAsync(Path.GetTempPath(), host,
            ["api", "--hostname", host, $"repositories/{number}", "--jq", ".node_id"], token)
            .ConfigureAwait(false)).Trim();
        return node is "" or "null" ? throw new JsonException($"GitHub did not return a node ID for {id}.")
            : _repositoryNodes.GetOrAdd(id, node);
    }

    internal async Task FetchAsync(ReviewWorkspace workspace, IReadOnlyList<string> refspecs, CancellationToken token, bool quiet = true)
    {
        var (root, remote, url) = await VerifyCheckoutAsync(workspace, workspace.Directory, token).ConfigureAwait(false);
        try
        {
            // Use the URL we checked, not a second lookup of the local remote's configuration.
            await run(root, "git", ["fetch", .. (quiet ? new[] { "--quiet", "--no-tags" } : []), "--", url, .. refspecs],
                token).ConfigureAwait(false);
        }
        catch (CommandException)
        {
            // Git can include a remote URL in diagnostics.
            throw new GitFetchException($"Couldn't fetch from '{remote}' in {root}. Check the remote and Git authentication.");
        }
    }

    private async Task<(string Root, string Remote, string Url)> VerifyCheckoutAsync(
        ReviewWorkspace workspace, string directory, CancellationToken token)
    {
        var remote = "origin or upstream";
        string root, slug, url;
        try
        {
            (root, remote, slug, url) = await ResolveRemoteAsync(directory, token).ConfigureAwait(false);
        }
        catch (CommandException failure) when (failure is not GitHubAuthException)
        {
            throw IdentityFailure(workspace, directory, remote, failure.Message);
        }

        var host = SplitRepository(workspace.Repository).Host;
        if (!string.Equals(SplitRepository(slug).Host, host, StringComparison.OrdinalIgnoreCase))
            throw IdentityFailure(workspace, directory, remote, $"The '{remote}' remote names {slug}, which isn't on {host}.");

        RepositoryRecord found;
        try
        {
            found = await ResolveRepositoryAsync(slug, token).ConfigureAwait(false);
        }
        catch (CommandException failure) when (failure is not GitHubAuthException
            && failure.Message.Contains("(HTTP 404)", StringComparison.Ordinal))
        {
            throw IdentityFailure(workspace, directory, remote, $"The '{remote}' remote names {slug}, which doesn't exist on GitHub.");
        }

        return found.Id == workspace.Repository
            ? (root, remote, url)
            : throw IdentityFailure(workspace, directory, remote,
                $"The '{remote}' remote identifies {found.Slug}, not {workspace.RepositoryName ?? workspace.Repository}.");
    }

    private static CheckoutIdentityException IdentityFailure(ReviewWorkspace workspace, string directory, string remote, string reason)
        => new($"Cannot use the checkout at {directory}: {reason} "
            + $"Set '{remote}' to the GitHub repository {workspace.RepositoryName ?? workspace.Repository}, or choose another checkout.");
}
