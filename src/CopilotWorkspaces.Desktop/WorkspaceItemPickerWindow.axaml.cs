using Avalonia.Controls;

namespace CopilotWorkspaces.Desktop;

public sealed partial class WorkspaceItemPickerWindow : Window
{
    public WorkspaceItemPickerWindow() => InitializeComponent();

    /// <summary>
    /// Sizes the dialog to a share of its owner, so it grows with large windows; the XAML size is the minimum.
    /// </summary>
    public void FitTo(Window owner)
    {
        var available = owner.ClientSize;
        Width = Math.Clamp(available.Width * 0.7, Width, Math.Max(Width, available.Width - 48));
        Height = Math.Clamp(available.Height * 0.8, Height, Math.Max(Height, available.Height - 48));
    }
}
