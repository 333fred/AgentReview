using System.Globalization;
using AgentReview.Core;

namespace AgentReview.Desktop;

/// <summary>A catalog workspace as shown in the rail and settings, with the repository it opens by default.</summary>
public sealed record WorkspaceEntry(WorkspaceRecord Workspace, RepositoryRecord? Repository) : IRailEntry
{
    public Guid Id => Workspace.Id;
    public string Name => Workspace.Name;
    public string Icon => StringInfo.GetNextTextElement(Name).ToUpperInvariant();

    /// <summary>The local checkout the workspace reviews, or null when it has none.</summary>
    public string? Directory => Repository is { } repository
        ? RepositoryItem?.ResolveCheckout(repository) ?? repository.LocalPath : null;

    internal WorkspaceItem? RepositoryItem => Workspace.Items.FirstOrDefault(item =>
        item.Kind == WorkspaceItemKind.Repository && item.RepositoryId == Repository?.Id);

    public string Detail => Repository is null ? "No repositories" : Directory ?? Repository.Slug ?? "";

    internal static WorkspaceEntry[] From(WorkspaceCatalog catalog) =>
        [.. catalog.Workspaces.Select(workspace => new WorkspaceEntry(workspace, catalog.PrimaryRepository(workspace)))];
}
