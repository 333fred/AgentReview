using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Data.Converters;
using Avalonia.Media;
using CopilotWorkspaces.Core;
using Path = Avalonia.Controls.Shapes.Path;

namespace CopilotWorkspaces.Desktop;

internal static class GitHubIconState
{
    public static FuncValueConverter<string, bool> IsClosed { get; } = new(state => state == "CLOSED");
    public static FuncValueConverter<string, bool> IsMerged { get; } = new(state => state == "MERGED");

    /// <summary>The sidebar's icon for a workspace item, colored by its GitHub state.</summary>
    public static Path Icon(object item)
    {
        var icon = new Path { Classes = { "itemIcon" } };
        switch (item)
        {
            case PullRequest request:
                icon.Classes.AddRange(["github", "pullRequest"]);
                icon.Classes.Set("draft", request.IsDraft);
                icon.Classes.Set("closed", request.State == "CLOSED");
                icon.Classes.Set("merged", request.State == "MERGED");
                Bind(icon, "PullRequestIcon");
                break;
            case Issue issue:
                icon.Classes.AddRange(["github", "issue"]);
                icon.Classes.Set("closed", issue.State == "CLOSED");
                Bind(icon, "IssueIcon");
                break;
            case CopilotSession:
                Bind(icon, "ChatIcon", "Cyan");
                break;
            default:
                Bind(icon, "RepositoryIcon", "Base04");
                break;
        }

        return icon;
    }

    private static void Bind(Path icon, string geometry, string? stroke = null)
    {
        icon.Bind(Path.DataProperty, icon.GetResourceObservable(geometry));
        if (stroke is not null)
            icon.Bind(Shape.StrokeProperty, icon.GetResourceObservable(stroke));
    }
}
