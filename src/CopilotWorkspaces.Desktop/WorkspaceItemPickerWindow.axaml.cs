using Avalonia;
using Avalonia.Controls;

namespace CopilotWorkspaces.Desktop;

public sealed partial class WorkspaceItemPickerWindow : Window
{
    private Size? _fitted;

    public WorkspaceItemPickerWindow()
    {
        InitializeComponent();
        // Some window managers, such as i3, map a floating dialog at a size of their own; asking again once it's
        // shown resizes it, since they honor a floating window's own resize requests.
        Opened += (_, _) =>
        {
            if (_fitted is { } size && (ClientSize.Width < size.Width - 1 || ClientSize.Height < size.Height - 1))
            {
                Width = size.Width;
                Height = size.Height;
            }
        };
    }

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
        _fitted = new Size(Width, Height);
    }
}
