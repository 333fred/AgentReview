using Avalonia.Controls;
using AgentReview.Core;

namespace AgentReview.Desktop;

/// <summary>
/// Links each Copilot session to the open pull request whose head branch it ran on, so either one leads to the other.
/// </summary>
public sealed partial class ReviewWindow
{
    /// <summary>The listing of a workspace repository, by its catalog id.</summary>
    private ReviewWorkspace? ListingFor(Guid? repository) =>
        repository is not { } id ? null
        : id == _activeWorkspace?.Repository?.Id ? _workspace
        : _otherReviews.GetValueOrDefault(id);

    private PullRequest? LinkedPullRequest(CopilotSession session) =>
        ListingFor(SessionRepository(session))?.PullRequests.FirstOrDefault(request => request.IsWorkedOnBy(session));

    private CopilotSession[] LinkedSessions(PullRequest request) =>
        LinkedSessions(request, _listedSessions.Where(session => session.Branch == request.HeadBranch));

    private CopilotSession[] LinkedSessions(PullRequest request, IEnumerable<CopilotSession> candidates) =>
        [.. candidates.Where(session => request.IsWorkedOnBy(session) && ListingFor(SessionRepository(session)) is { } listing
            && string.Equals(listing.RepositoryIdentity, request.RepositoryIdentity, StringComparison.Ordinal))];

    private IReadOnlyList<PullRequest> WithSessionCounts(IReadOnlyList<PullRequest> requests)
    {
        if (_listedSessions.Count == 0)
        {
            return requests;
        }

        var byBranch = _listedSessions.Where(session => session.Branch is not null)
            .ToLookup(session => session.Branch!, StringComparer.Ordinal);
        return [.. requests.Select(request => request.HeadBranch is { } branch && byBranch.Contains(branch)
            && LinkedSessions(request, byBranch[branch]) is { Length: > 0 } sessions
                ? request with { SessionCount = sessions.Length } : request)];
    }

    /// <summary>Shows links in both lists once sessions or a repository's pull requests have loaded.</summary>
    /// <summary>Menu entries that open the pull request or sessions linked to an item.</summary>
    private IEnumerable<Control> LinkMenuEntries(object? item)
    {
        switch (item)
        {
            case PullRequest request:
                foreach (var session in LinkedSessions(request))
                {
                    yield return MenuAction($"Open session: {session.Title}", () => OpenSessionAsync(session));
                }

                break;
            case CopilotSession session when LinkedPullRequest(session) is { } request:
                yield return MenuAction($"Open pull request #{request.Number}", () => OpenItemTabAsync(request));
                break;
        }
    }

    private MenuItem MenuAction(string header, Func<Task> run)
    {
        var item = new MenuItem { Header = header };
        item.Click += async (_, _) =>
        {
            using var busy = _work.Begin();
            await run();
        };
        return item;
    }
}
