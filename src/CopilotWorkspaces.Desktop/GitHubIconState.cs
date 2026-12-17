using Avalonia.Data.Converters;

namespace CopilotWorkspaces.Desktop;

internal static class GitHubIconState
{
    public static FuncValueConverter<string, bool> IsClosed { get; } = new(state => state == "CLOSED");
    public static FuncValueConverter<string, bool> IsMerged { get; } = new(state => state == "MERGED");
}
