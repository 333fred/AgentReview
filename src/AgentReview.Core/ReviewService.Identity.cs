using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace AgentReview.Core;

/// <summary>A GitHub repository by the <c>host/owner/name</c> it has now and GitHub's id for it.</summary>
public sealed record GitHubRepositoryIdentity(string Repository, long Id)
{
    public GitHubRepositoryKey Key => new(Repository[..Repository.IndexOf('/')], Id);
}

/// <summary>A checkout's root and the remote it reviews against.</summary>
internal sealed record CheckoutRemote(string Root, string Name, string Url, string Repository);

/// <summary>A checkout whose remote names a different repository than the one it's cataloged as.</summary>
public sealed class RemoteMismatchException(string message) : CommandException(message);

public sealed partial class ReviewService
{
    // Names already looked up, so a checkout whose remote has a repository's old name isn't checked on every use.
    private readonly ConcurrentDictionary<string, Task<GitHubRepositoryIdentity?>> _identities =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The repository GitHub knows by this <c>host/owner/name</c> now, which after a rename is the renamed repository
    /// until another one takes the name, or null if GitHub won't show it.
    /// </summary>
    public async Task<GitHubRepositoryIdentity?> FindRepositoryAsync(string repository, CancellationToken cancellationToken)
    {
        var parts = repository.Split('/');
        var found = await FindRepositoryAsync(parts[0], $"repos/{parts[1]}/{parts[2]}", cancellationToken).ConfigureAwait(false);
        // The latest answer replaces an earlier one, so a name another repository has taken stops matching its old
        // one. A name GitHub won't show isn't remembered, in case it shows it once access is granted.
        if (found is null)
            _identities.TryRemove(repository, out _);
        else
            _identities[repository] = Task.FromResult<GitHubRepositoryIdentity?>(found);
        return found;
    }

    /// <summary>The repository with GitHub's id, by the name it has now, or null if GitHub won't show it.</summary>
    public Task<GitHubRepositoryIdentity?> FindRepositoryAsync(GitHubRepositoryKey repository,
        CancellationToken cancellationToken) =>
        FindRepositoryAsync(repository.Host, $"repositories/{repository.Id.ToString(CultureInfo.InvariantCulture)}",
            cancellationToken);

    private async Task<GitHubRepositoryIdentity?> FindRepositoryAsync(string host, string path,
        CancellationToken cancellationToken)
    {
        string output;
        try
        {
            output = await RunGitHubAsync(Path.GetTempPath(), host + "/", ["api", "--hostname", host, path, "--jq", ".id,.full_name"],
                cancellationToken).ConfigureAwait(false);
        }
        // A repository GitHub won't show can't be the one a name or id stands for; other failures, such as rate
        // limits, might hide the answer.
        catch (CommandException error) when (error is not GitHubAuthException && IsUnreadable(error.Message))
        {
            return null;
        }

        var lines = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return lines is [var id, var name]
            && long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            && name.Split('/') is [var owner, var repository]
            && new RepositoryRecord(Guid.Empty, host, owner, repository).HasValidIdentity
                ? new($"{host}/{name}", number)
                : throw new JsonException("GitHub CLI returned no repository id.");

        static bool IsUnreadable(string message) => message.Contains("(HTTP 404)", StringComparison.Ordinal)
            || message.Contains("(HTTP 410)", StringComparison.Ordinal)
            || message.Contains("(HTTP 451)", StringComparison.Ordinal)
            || (message.Contains("(HTTP 403)", StringComparison.Ordinal)
                && !message.Contains("rate limit", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary><see cref="FindRepositoryAsync(string, CancellationToken)"/>, asking GitHub once per name.</summary>
    private async Task<GitHubRepositoryIdentity?> FindRepositoryOnceAsync(string repository, CancellationToken cancellationToken)
    {
        var lookup = _identities.GetOrAdd(repository, name => FindRepositoryAsync(name, CancellationToken.None));
        try
        {
            var found = await lookup.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (found is null)
                _identities.TryRemove(KeyValuePair.Create(repository, lookup));
            return found;
        }
        catch when (lookup.IsFaulted || lookup.IsCanceled)
        {
            _identities.TryRemove(KeyValuePair.Create(repository, lookup));
            throw;
        }
    }

    /// <summary>
    /// Null when the checkout's remote names <paramref name="repository"/>, by its name now or by one from before a
    /// rename that GitHub still redirects. Otherwise, why the checkout's remote can't be used and how to fix it.
    /// </summary>
    private async Task<RemoteProblem?> CheckRemoteAsync(CheckoutRemote remote, string repository, CancellationToken cancellationToken)
    {
        if (string.Equals(remote.Repository, repository, StringComparison.OrdinalIgnoreCase))
            return null;

        var named = FindRepositoryOnceAsync(remote.Repository, cancellationToken);
        var expected = FindRepositoryOnceAsync(repository, cancellationToken);
        Exception? failure = null;
        try
        {
            await Task.WhenAll(named, expected).ConfigureAwait(false);
        }
        // Names that can't be shown to be the same repository are treated as different ones, so nothing is fetched.
        catch (Exception error) when (error is CommandException and not GitHubAuthException or JsonException)
        {
            var errors = new[] { named, expected }.Select(lookup => lookup.Exception?.InnerException).OfType<Exception>().ToArray();
            if (errors.OfType<GitHubAuthException>().FirstOrDefault() is { } auth)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(auth);
            failure = errors.FirstOrDefault() ?? error;
        }

        var actual = named.IsCompletedSuccessfully ? await named.ConfigureAwait(false) : null;
        var wanted = expected.IsCompletedSuccessfully ? await expected.ConfigureAwait(false) : null;
        if (actual is not null && actual.Key == wanted?.Key)
            return null;

        var folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(remote.Root)) is { Length: > 0 } name ? name : remote.Root;
        var remoteName = ItemReference.ShortRepository(remote.Repository);
        var repositoryName = ItemReference.ShortRepository(repository);
        // The same repository would show under either name, so one GitHub won't show is another repository.
        if (failure is null && wanted is not null)
        {
            return new($"The {remote.Name} remote of checkout {folder} names {remoteName}, which isn't {repositoryName}, so "
                + $"nothing is fetched through it. To fix it, run git remote set-url {remote.Name} "
                + GitHubRepository.WithRepository(remote.Url, remote.Repository, repository),
                $"checkout's {remote.Name} remote names {remoteName}");
        }

        var reason = failure is null ? $"GitHub doesn't show {repositoryName}"
            : $"looking it up failed: {failure.Message.ReplaceLineEndings(" ").Trim()}";
        return new($"The {remote.Name} remote of checkout {folder} names {remoteName}, and GitHub couldn't confirm it's "
            + $"{repositoryName} ({reason}), so nothing is fetched through it. It's checked again on the next refresh.",
            $"checkout's {remote.Name} remote unconfirmed");
    }
}

/// <summary>Why a checkout's remote isn't used, in full and as a short label.</summary>
internal sealed record RemoteProblem(string Message, string Summary);
