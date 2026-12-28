using Avalonia.Interactivity;
using AgentReview.Core;

namespace AgentReview.Desktop;

/// <summary>Keeps a pull request's diff in step with its checkout and its head on GitHub.</summary>
public sealed partial class ReviewWindow
{
    private async void UpdateCheckout(object? sender, RoutedEventArgs args)
    {
        using var busy = _work.Begin();
        if (_shownReview is not { Workspace: { } workspace, Diff.Checkout: { State: CheckoutState.Behind } checkout } document)
            return;

        UpdateCheckoutButton.IsEnabled = false;
        Status.Text = $"Updating {checkout.Path}...";
        try
        {
            workspace = CurrentLive(workspace);
            await Task.Run(() => _reviews.UpdatePullRequestCheckoutAsync(workspace, document.Request.Number, document.Details,
                checkout, CancellationToken.None));
        }
        catch (CommandException)
        {
            if (_shownReview == document)
                Status.Text = "Couldn't update the checkout; Git couldn't verify or move it. Reload and try again.";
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
    internal Task RefreshCurrentReviewFilesAsync() =>
        _shownReview is { } document ? RefreshReviewFilesAsync(document) : Task.CompletedTask;

    private async Task<bool> RefreshReviewFilesAsync(ReviewDocument document, Func<bool>? canPublishStatus = null,
        StatusAuthority? statusAuthority = null)
    {
        if (document.Workspace is not { } workspace || _shownReview != document)
            return false;

        statusAuthority ??= CaptureStatus(canPublishStatus);

        var path = document.ActivePage.IsOverview ? null : document.ActivePage.Path;
        // Stays set until the whole pull request's files load, so returning after an interrupted reload starts over.
        document.FilesStale = true;
        document.AllFilesLoad?.Cancel();
        document.AllPaths = null;
        document.FileContents.Clear();
        document.FileSets.Clear();
        document.FileSets[""] = new("", []);
        var whole = document.FileSets[""];
        var applied = false;
        // The selection's diffs need the whole pull request's, so it waits on a placeholder until those load.
        var waiting = document.SelectedIterations.Count > 0 ? new ReviewFileSet("", []) : null;
        document.Current = waiting ?? document.FileSets[""];
        UpdateIterationBar();
        await RunLoadAsync("Reloading changed files...", document.Origin,
            async (load, authority) =>
            {
                await LoadReviewFilesAsync(workspace, document.Request.Number, document, load.Token, authority, (path, true));
                if (!authority.IsCurrent || _shownReview != document)
                    return;
                applied = !document.FilesStale && ReferenceEquals(document.FileSets.GetValueOrDefault(""), whole);
                // Uncommitted changes may have gone with the reload.
                if (document.IterationAnchor > document.RangeIterations.Count)
                    document.IterationAnchor = null;
                if (waiting is null || _shownReview != document || document.Current != waiting)
                    return;

                document.SelectedIterations.RemoveWhere(number => number > document.RangeIterations.Count);
                Track(EnsureAllFilesAsync(document));
                UpdateHeaderControls();
                await ApplyIterationSelectionAsync(document, statusAuthority);
            }, onFailure: () => FailFileSet(document, document.Current), statusAuthority: statusAuthority);
        return applied && _shownReview == document && !document.FilesStale
            && ReferenceEquals(document.FileSets.GetValueOrDefault(""), whole)
            && document.Current.State == FileSetState.Ready;
    }
}
