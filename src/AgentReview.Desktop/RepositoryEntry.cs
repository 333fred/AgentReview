using System.Globalization;
using AgentReview.Core;

namespace AgentReview.Desktop;

/// <summary>A catalog repository as listed in settings, with the workspaces that use it.</summary>
public sealed record RepositoryEntry(RepositoryRecord Repository, string[] Workspaces)
{
    public Guid Id => Repository.Id;

    public string Title => Repository is { Owner: { } owner, Name: { } name } ? $"{owner}/{name}"
        : Path.GetFileName(Repository.LocalPath) is { Length: > 0 } folder ? folder
        : Repository.LocalPath ?? "";

    public string Icon => StringInfo.GetNextTextElement(Title).ToUpperInvariant();

    public string Checkout => Repository switch
    {
        { LocalPath: null } => "No local checkout",
        { OtherCheckouts.Length: 0 } => Repository.LocalPath,
        { OtherCheckouts.Length: var others } => $"{Repository.LocalPath} · {others} more checkout{(others == 1 ? "" : "s")}",
    };

    public string Usage => $"{(Repository.Slug is null ? "No remote" : GitHubDotCom.Host)} · " + (Workspaces.Length == 0
        ? "not in a workspace"
        : $"in {string.Join(", ", Workspaces)}");

    internal static RepositoryEntry[] From(WorkspaceCatalog catalog) =>
        [.. catalog.Repositories.Select(repository => new RepositoryEntry(repository,
            [.. catalog.WorkspacesUsing(repository.Id).Select(workspace => workspace.Name)]))];
}
