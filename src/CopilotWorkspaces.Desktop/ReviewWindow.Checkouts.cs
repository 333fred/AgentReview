using Avalonia.Interactivity;
using CopilotWorkspaces.Core;

namespace CopilotWorkspaces.Desktop;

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
    /// page shown. Iteration selections are dropped, since their commits may no longer be the pull request's.
    /// </summary>
    private async Task RefreshReviewFilesAsync(ReviewDocument document)
    {
        if (document.Workspace is not { } workspace || _shownReview != document)
            return;

        var path = document.ActivePage.IsOverview ? null : document.ActivePage.Path;
        document.FilesStale = false;
        document.AllFilesLoad?.Cancel();
        document.AllPaths = null;
        document.FileContents.Clear();
        document.SelectedIterations.Clear();
        document.FileSets.Clear();
        document.FileSets[""] = new("", []);
        document.Current = document.FileSets[""];
        UpdateIterationBar();
        await LoadAsync("Reloading changed files...", _ => Task.FromResult(document), _ => { },
            () => FailFileSet(document, document.Current),
            (document, token) => LoadReviewFilesAsync(workspace, document.Request.Number, document, token, (path, true)));
    }
}
