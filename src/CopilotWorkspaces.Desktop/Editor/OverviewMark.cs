namespace CopilotWorkspaces.Desktop.Editor;

internal enum OverviewKind
{
    Added,
    Removed,
    Modified,
    Error,
    Warning,
}

/// <summary>A run of rows the overview ruler marks, at its place in the document's scroll extent.</summary>
internal readonly record struct OverviewMark(int Block, int Row, double Top, double Height, OverviewKind Kind);
