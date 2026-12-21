using Avalonia.Interactivity;
using AgentReview.Core;

namespace AgentReview.Desktop;

/// <summary>Keeps a pull request's diff in step with its checkout and its head on GitHub.</summary>
public sealed partial class ReviewWindow
{
    private async void UpdateCheckout(object? sender, RoutedEventArgs args)
    {
        if (_shownReview is not { Workspace: { } workspace, Diff.Checkout: { State: CheckoutState.Behind } checkout } document)
            return;

        UpdateCheckoutButton.IsEnabled = false;
        Status.Text = $"Updating {checkout.Path}...";
        try
        {
            await Task.Run(() => _reviews.UpdatePullRequestCheckoutAsync(workspace, document.Request.Number, document.Details,
                checkout, CancellationToken.None));
        }
        catch (CommandException error)
        {
            if (_shownReview == document)
                Status.Text = $"Couldn't update the checkout: {OneLine(error.Message)}";
            return;
        }
        finally
        {
            UpdateCheckoutButton.IsEnabled = true;
        }

        if (_shownReview == document)
            await RefreshReviewFilesAsync(document);
    }

    /// <summary>
    /// Reloads the pull request's changed files and diffs from scratch, after its head or checkout moved, keeping the
    /// page shown and the selected iterations that still exist.
    /// </summary>
    private async Task RefreshReviewFilesAsync(ReviewDocument document)
    {
        if (document.Workspace is not { } workspace || _shownReview != document)
            return;

        RecordMovedHead(document, workspace.Repository);
        var path = document.ActivePage.IsOverview ? null : document.ActivePage.Path;
        // Stays set until the whole pull request's files load, so returning after an interrupted reload starts over.
        document.FilesStale = true;
        document.AllFilesLoad?.Cancel();
        document.AllPaths = null;
        document.FileContents.Clear();
        document.FileSets.Clear();
        document.FileSets[""] = new("", []);
        // The selection's diffs need the whole pull request's, so it waits on a placeholder until those load.
        var waiting = document.SelectedIterations.Count > 0 ? new ReviewFileSet("", []) : null;
        document.Current = waiting ?? document.FileSets[""];
        UpdateIterationBar();
        const string progress = "Reloading changed files...";
        await LoadAsync(progress, _ => Task.FromResult(document), _ => { },
            () => FailFileSet(document, document.Current),
            async (document, token) =>
            {
                await LoadReviewFilesAsync(workspace, document.Request.Number, document, token, (path, progress));
                // Uncommitted changes may have gone with the reload.
                if (document.IterationAnchor > document.RangeIterations.Count)
                    document.IterationAnchor = null;
                if (waiting is null || _shownReview != document || document.Current != waiting)
                    return;

                document.SelectedIterations.RemoveWhere(number => number > document.RangeIterations.Count);
                _ = EnsureAllFilesAsync(document);
                UpdateHeaderControls();
                await ApplyIterationSelectionAsync(document);
            });
    }
}
