using Avalonia.Input;

namespace CopilotWorkspaces.Desktop;

public partial class ReviewWindow
{
    internal const double MinimumPaneWidth = 160;

    private void ResizeSidebar(object? sender, VectorEventArgs args) =>
        Sidebar.Width = ClampPaneWidth(Sidebar.Width, args.Vector.X, Bounds.Width, 0.4);

    private void ResizeReviewBrowser(object? sender, VectorEventArgs args) =>
        ReviewBrowser.Width = ClampPaneWidth(ReviewBrowser.Width, args.Vector.X, Bounds.Width, 0.5);

    private void ResizeCommentsPane(object? sender, VectorEventArgs args) =>
        CommentsPane.Width = ClampPaneWidth(CommentsPane.Width, -args.Vector.X, Bounds.Width, 0.5);

    /// <summary>A side pane's width after a drag, kept within the given share of the window once it has been laid out.</summary>
    internal static double ClampPaneWidth(double width, double delta, double available, double maximumShare)
    {
        var maximum = available > 0 ? Math.Max(MinimumPaneWidth, available * maximumShare) : double.PositiveInfinity;
        return Math.Clamp(width + delta, MinimumPaneWidth, maximum);
    }
}
