using Avalonia.Interactivity;
using CopilotWorkspaces.Desktop.Editor;

namespace CopilotWorkspaces.Desktop;

public partial class ReviewWindow
{
    private DiffViewOptions _diffView = new();

    private void DiffViewToggled(object? sender, RoutedEventArgs args)
    {
        _diffView = new(ChangedOnlyToggle.IsChecked == true, InlineToggle.IsChecked == true);
        Diff.ShowWhitespace = WhitespaceToggle.IsChecked == true;
        if (_shownReview?.ActivePage.Blocks is { Count: > 0 } blocks)
        {
            Diff.SetDiffView(blocks, _diffView);
        }
    }

    private void UpdateDiffViewBar()
    {
        var page = DiffPane.IsVisible ? _shownReview?.ActivePage : null;
        DiffViewBar.IsVisible = page is { IsOverview: false };
        ChangedOnlyToggle.IsEnabled = InlineToggle.IsEnabled = page?.Block is not null;
        UpdateInlineComments();
    }
}
