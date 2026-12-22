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
    /// <summary>
    /// The repository GitHub knows by this <c>host/owner/name</c> now, which after a rename is the renamed repository
    /// until another one takes the name, or null if GitHub won't show it.
    /// </summary>
    public Task<GitHubRepositoryIdentity?> FindRepositoryAsync(string repository, CancellationToken cancellationToken)
    {
        var parts = repository.Split('/');
        return FindRepositoryAsync(parts[0], $"repos/{parts[1]}/{parts[2]}", cancellationToken);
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

    /// <summary>
    /// Null when the checkout's remote names the repository: the one with GitHub's id <paramref name="key"/> when
    /// that's known, whatever either is called, and otherwise <paramref name="repository"/>, by its name now or by one
    /// from before a rename that GitHub still redirects. Otherwise, why the checkout's remote can't be used and how to
    /// fix it.
    /// </summary>
    private async Task<RemoteProblem?> CheckRemoteAsync(CheckoutRemote remote, string repository, GitHubRepositoryKey? key,
        CancellationToken cancellationToken)
    {
        var sameName = string.Equals(remote.Repository, repository, StringComparison.OrdinalIgnoreCase);
        if (sameName && key is null)
            return null;

        // Both are asked afresh each time, since another repository may have taken either name since.
        var named = FindRepositoryAsync(remote.Repository, cancellationToken);
        var expected = key is null ? FindRepositoryAsync(repository, cancellationToken)
            : Task.FromResult<GitHubRepositoryIdentity?>(null);
        Exception? failure = null;
        try
        {
            await Task.WhenAll(named, expected).ConfigureAwait(false);
            // A name GitHub won't show may still be the repository's, if GitHub won't show the repository either.
            if (key is { } id && await named.ConfigureAwait(false) is null)
            {
                expected = FindRepositoryAsync(id, cancellationToken);
                await expected.ConfigureAwait(false);
            }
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
        if (actual is not null && actual.Key == (key ?? wanted?.Key))
            return null;

        var folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(remote.Root)) is { Length: > 0 } name ? name : remote.Root;
        var remoteName = ItemReference.ShortRepository(remote.Repository);
        var repositoryName = ItemReference.ShortRepository(repository);
        // The remote names another repository when GitHub shows that one by its name, or shows this one but not by the
        // remote's name. When the names are the same, it's the name that's out of date, which the next check updates.
        if (failure is null && !sameName && (wanted is not null || key is not null && actual is not null))
        {
            return new($"The {remote.Name} remote of checkout {folder} names {remoteName}, which isn't {repositoryName}, so "
                + $"nothing is fetched through it. To fix it, run git remote set-url {remote.Name} "
                + GitHubRepository.WithRepository(remote.Url, remote.Repository, repository),
                $"{remote.Name} remote names {remoteName}");
        }

        var reason = failure is not null ? $"looking it up failed: {failure.Message.ReplaceLineEndings(" ").Trim()}"
            : sameName && actual is not null ? $"GitHub gives {remoteName} to another repository now"
            : $"GitHub doesn't show {(sameName ? remoteName : repositoryName)}";
        return new($"The {remote.Name} remote of checkout {folder} names {remoteName}, and GitHub couldn't confirm it's "
            + $"{repositoryName} ({reason}), so nothing is fetched through it. It's checked again on the next refresh.",
            $"{remote.Name} remote unconfirmed");
    }
}

/// <summary>Why a checkout's remote isn't used, in full and as a short label.</summary>
internal sealed record RemoteProblem(string Message, string Summary);
