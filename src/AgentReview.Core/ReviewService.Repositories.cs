using System.Globalization;
using System.Text.Json;

namespace AgentReview.Core;

internal sealed class NoReviewRemoteException(string message, Exception? inner = null) : CommandException(message, inner);

public sealed partial class ReviewService
{
    internal Task<RepositoryRecord> ResolveRepositoryAsync(string slug, CancellationToken token)
    {
        var slash = slug.IndexOf('/');
        if (slash < 0)
            throw new ArgumentException("A GitHub repository needs a host and name.", nameof(slug));
        return ReadRepositoryAsync(slug[..slash], $"repos/{slug[(slash + 1)..]}", token);
    }

    internal async Task<RepositoryRecord> ReadRepositoryAsync(RepositoryRecord repository, CancellationToken token)
    {
        if (repository.Host is not { } host || repository.GitHubId is not { } id)
            throw new InvalidOperationException("The repository has no GitHub identity.");
        var resolved = await ReadRepositoryAsync(host, $"repositories/{id.ToString(CultureInfo.InvariantCulture)}", token)
            .ConfigureAwait(false);
        if (resolved.GitHubId != id)
            throw new JsonException("GitHub returned a different repository ID.");
        return resolved with { Id = repository.Id, LocalPath = repository.LocalPath, OtherCheckouts = repository.OtherCheckouts };
    }

    private async Task<RepositoryRecord> ReadRepositoryAsync(string host, string endpoint, CancellationToken token)
    {
        var json = await RunGitHubAsync(Path.GetTempPath(), host + "/repository",
            ["api", "--hostname", host, endpoint], token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("id", out var id)
            && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var number) && root.TryGetProperty("full_name", out var name)
            && name.ValueKind == JsonValueKind.String && name.GetString()!.Split('/') is [var owner, var repository])
        {
            var result = new RepositoryRecord(Guid.NewGuid(), host.ToLowerInvariant(), owner, repository, GitHubId: number);
            if (result.HasValidIdentity)
                return result;
        }

        throw new JsonException("GitHub did not return a valid repository ID and name.");
    }

    internal async Task<ReviewWorkspace> OpenRepositoryAsync(RepositoryRecord repository, string? checkout,
        CancellationToken token, Func<ReviewWorkspace, Task>? onVerified = null)
    {
        var source = await VerifyRepositoryAsync(repository, checkout, token).ConfigureAwait(false);
        if (onVerified is not null)
            await onVerified(source).ConfigureAwait(false);
        var requests = ListPullRequestsAsync(source.Directory, source.Repository, token);
        var issues = ListIssuesAsync(source.Directory, source.Repository, token);
        await Task.WhenAll(requests, issues).ConfigureAwait(false);
        return source with
        {
            PullRequests = (await requests.ConfigureAwait(false))
                .Select(request => request with { RepositoryIdentity = source.RepositoryIdentity }).ToArray(),
            Issues = (await issues.ConfigureAwait(false))
                .Select(issue => issue with { RepositoryIdentity = source.RepositoryIdentity }).ToArray(),
        };
    }

    internal async Task<ReviewWorkspace> VerifyRepositoryAsync(RepositoryRecord repository, string? checkout,
        CancellationToken token)
    {
        var current = await ReadRepositoryAsync(repository, token).ConfigureAwait(false);
        var source = new ReviewWorkspace(Path.GetTempPath(), "", current.Slug!, [], [], false)
        {
            RepositoryIdentity = current.GitHubIdentity,
        };
        if (checkout is not null)
            source = await UseCheckoutAsync(source, checkout, token).ConfigureAwait(false);
        return source with { IsLive = true };
    }
}
