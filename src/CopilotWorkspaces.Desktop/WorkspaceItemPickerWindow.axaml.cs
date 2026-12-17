using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace CopilotWorkspaces.Desktop;

public sealed partial class WorkspaceItemPickerWindow : Window
{
    public WorkspaceItemPickerWindow() => InitializeComponent();

    /// <summary>
    /// Sizes the dialog to a share of the screen its owner is on, so it isn't lost on large or high-resolution
    /// displays; the XAML size is the minimum.
    /// </summary>
    public void FitTo(Window owner)
    {
        var available = owner.Screens.ScreenFromWindow(owner) is { } screen
            ? new Size(screen.WorkingArea.Width / screen.Scaling, screen.WorkingArea.Height / screen.Scaling)
            : owner.ClientSize;
        Width = Math.Clamp(available.Width * 0.55, Width, Math.Max(Width, available.Width - 48));
        Height = Math.Clamp(available.Height * 0.7, Height, Math.Max(Height, available.Height - 48));

        // Some window managers, such as i3, map a floating dialog at its minimum size hint rather than its requested
        // size, so the minimum is the requested size until the dialog is shown, and then lets it shrink again.
        var (minimumWidth, minimumHeight) = (MinWidth, MinHeight);
        MinWidth = Width;
        MinHeight = Height;
        Opened += (_, _) => DispatcherTimer.RunOnce(() =>
        {
            MinWidth = minimumWidth;
            MinHeight = minimumHeight;
        }, TimeSpan.FromMilliseconds(500));
    }
}
