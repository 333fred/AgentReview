using System.Globalization;
using CopilotWorkspaces.Core;

namespace CopilotWorkspaces.Desktop;

/// <summary>A catalog workspace as shown in the rail and settings, with the repository it opens by default.</summary>
public sealed record WorkspaceEntry(WorkspaceRecord Workspace, RepositoryRecord? Repository)
{
    public Guid Id => Workspace.Id;
    public string Name => Workspace.Name;
    public string Icon => StringInfo.GetNextTextElement(Name).ToUpperInvariant();

    /// <summary>The local checkout the workspace reviews, or null when it has none.</summary>
    public string? Directory => Repository?.LocalPath;

    public string Detail => Repository is null ? "No repositories" : Repository.LocalPath ?? Repository.Slug ?? "";

    internal static WorkspaceEntry[] From(WorkspaceCatalog catalog) =>
        [.. catalog.Workspaces.Select(workspace => new WorkspaceEntry(workspace, catalog.PrimaryRepository(workspace)))];
}
