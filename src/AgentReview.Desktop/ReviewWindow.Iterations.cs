using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Layout;
using AgentReview.Core;
using AgentReview.Desktop.Editor;

namespace AgentReview.Desktop;

public partial class ReviewWindow
{
    private CancellationTokenSource? _viewerReviewLoad;

    private void UpdateIterationBar()
    {
        var document = DiffPane.IsVisible ? _shownReview : null;
        IterationBar.IsVisible = document is { Iterations.Count: > 0 };
        if (document is null || !IterationBar.IsVisible)
        {
            return;
        }

        // Iteration runs reuse the whole pull request's worktree, so wait for it before allowing a selection.
        IterationBar.IsEnabled = document.FileSets[""].Loaded;

        // Ahead of the head, the working tree also has commits the pull request doesn't.
        var ahead = document.Diff is { IsWorkingTree: true, Checkout.State: CheckoutState.Ahead };
        var buttons = (document, document.RangeIterations.Count, ahead);
        if (!Equals(IterationButtons.Tag, buttons))
        {
            IterationButtons.Children.Clear();
            foreach (var iteration in document.RangeIterations)
            {
                var button = new ToggleButton
                {
                    Name = $"Iteration{iteration.Number}",
                    Content = iteration.Number.ToString(CultureInfo.InvariantCulture),
                    Tag = iteration.Number,
                    MinWidth = 28,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                };
                button.Classes.Add("ghost");
                button.Classes.Add("view");
                AutomationProperties.SetName(button, $"Iteration {iteration.Number}: {iteration.Title}");
                if (iteration.Commit == PullRequestIterations.WorkingTree)
                {
                    button.Name = "UncommittedIteration";
                    button.Content = ahead ? "Local" : "Uncommitted";
                    AutomationProperties.SetName(button, ahead ? "Local commits and changes" : iteration.Title);
                    ToolTip.SetTip(button, $"{(ahead ? "Local commits and uncommitted changes" : "Uncommitted changes")} in "
                        + $"{document.Diff?.Worktree}{Environment.NewLine}Click to toggle. Shift-click selects a range.");
                }

                var extend = false;
                button.AddHandler(PointerReleasedEvent, (_, args) => extend = args.KeyModifiers.HasFlag(KeyModifiers.Shift),
                    RoutingStrategies.Tunnel);
                button.AddHandler(KeyDownEvent, (_, _) => extend = false, RoutingStrategies.Tunnel);
                button.Click += async (_, _) =>
                {
                    using var busy = _work.Begin();
                    var range = extend;
                    extend = false;
                    await ToggleIterationAsync(iteration.Number, range);
                };
                IterationButtons.Children.Add(button);
            }

            IterationButtons.Tag = buttons;
        }

        AllIterationsToggle.IsChecked = document.SelectedIterations.Count == 0;
        SinceReviewButton.IsEnabled = document.ReviewIterations.Count > 0;
        ToolTip.SetTip(SinceReviewButton, document.ReviewIterationHint);
        foreach (var button in IterationButtons.Children.OfType<ToggleButton>())
        {
            button.IsChecked = button.Tag is int number && document.SelectedIterations.Contains(number);
            if (button.Tag is int shown && shown <= document.Iterations.Count)
            {
                var isNew = document.NewIterations.Contains(shown);
                button.Classes.Set("newIteration", isNew);
                ToolTip.SetTip(button, Describe(document.Iterations[shown - 1], isNew));
            }
        }

        static string Describe(PullRequestIteration iteration, bool isNew) => string.Join(Environment.NewLine,
            new[]
            {
                $"{iteration.Number}. {iteration.Title}",
                string.Join(" · ", new[]
                {
                    iteration.Author, iteration.Commit[..Math.Min(7, iteration.Commit.Length)],
                    iteration.CommittedAt?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
                }.OfType<string>()),
                isNew ? "New since your last visit." : null,
                "Click to toggle. Shift-click selects a range.",
            }.OfType<string>());
    }

    private async void AllIterationsToggled(object? sender, RoutedEventArgs args)
    {
        using var busy = _work.Begin();
        if (_shownReview is { } document)
            await SelectIterationsAsync(document, []);
    }

    private async void SinceReviewClicked(object? sender, RoutedEventArgs args)
    {
        using var busy = _work.Begin();
        if (_shownReview is { ReviewIterations.Count: > 0 } document)
            await SelectIterationsAsync(document, document.ReviewIterations);
    }

    /// <summary>Selects exactly <paramref name="iterations"/>, or the whole pull request when empty.</summary>
    private Task SelectIterationsAsync(ReviewDocument document, IEnumerable<int> iterations)
    {
        ReserveNavigation();
        document.IterationAnchor = null;
        document.SelectedIterations.Clear();
        document.SelectedIterations.UnionWith(iterations);
        return ApplyIterationSelectionAsync(document);
    }

    private async Task ToggleIterationAsync(int number, bool extend)
    {
        if (_shownReview is not { } document)
            return;
        ReserveNavigation();
        if (extend && document.IterationAnchor is { } anchor)
        {
            document.SelectedIterations.Clear();
            document.SelectedIterations.UnionWith(Enumerable.Range(Math.Min(anchor, number), Math.Abs(anchor - number) + 1));
        }
        else
        {
            document.IterationAnchor = number;
            if (!document.SelectedIterations.Remove(number))
                document.SelectedIterations.Add(number);
        }
        await ApplyIterationSelectionAsync(document);
    }

    private Task ApplyIterationSelectionAsync(ReviewDocument document, StatusAuthority? statusAuthority = null)
    {
        // Every iteration together is the whole pull request, which is already loaded.
        if (document.SelectedIterations.Count == document.RangeIterations.Count)
        {
            document.SelectedIterations.Clear();
        }

        return SelectIterationsAsync(document, statusAuthority: statusAuthority);
    }

    private async Task LoadViewerReviewAsync(ReviewWorkspace workspace, ReviewDocument document)
    {
        using var load = new CancellationTokenSource();
        _viewerReviewLoad = load;
        var token = load.Token;
        try
        {
            workspace = CurrentLive(workspace);
            var review = await Task.Run(() => _reviews.FindViewerReviewAsync(workspace, document.Details, token), token);
            token.ThrowIfCancellationRequested();
            if (_shownReview != document)
                return;
            if (review is null)
                document.ReviewIterationHint = "You haven't submitted a review for this pull request.";
            else if (review.Commit?.Oid is not { } oid)
                document.ReviewIterationHint = "GitHub didn't report a commit for your last review.";
            else
            {
                document.ReviewedCommit = oid;
                document.UpdateReviewIterations();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            if (!token.IsCancellationRequested && _shownReview == document)
                document.ReviewIterationHint = document.Origin.Subject is { View: var view }
                    ? $"Couldn't find your last review: {TargetFailureMessage(error, view.Host, view.Label, "load")}"
                    : $"Couldn't find your last review: {OneLine(error.Message)}";
        }
        finally
        {
            if (_viewerReviewLoad == load)
                _viewerReviewLoad = null;
        }

        if (!token.IsCancellationRequested && _shownReview == document)
            UpdateIterationBar();
    }

    /// <summary>Shows the files changed in the selected iterations, loading each contiguous run's diff the first time.</summary>
    private async Task SelectIterationsAsync(ReviewDocument document, StatusAuthority? statusAuthority = null)
    {
        CancelLoad();
        SetLoading(_primary.IsRunning || _issueLoad.IsRunning);
        IReadOnlyList<IterationRange> ranges = document.SelectedIterations.Count == 0 ? []
            : PullRequestIterations.Ranges(document.RangeIterations, document.SelectedIterations, document.Details.Base);
        var label = PullRequestIterations.Label(ranges);
        if (!document.FileSets.TryGetValue(label, out var set))
        {
            document.FileSets[label] = set = new(label, ranges);
        }

        var path = document.ActivePage.IsOverview ? null : document.ActivePage.Path;
        document.Current = set;
        UpdateIterationBar();
        if (set.Loaded)
        {
            ShowFileSet(document, path, statusAuthority?.IsCurrent != false);
            if (!set.Expanded || !set.Highlighted)
            {
                await RunLoadAsync("Highlighting diff...", document.Origin, (load, authority) =>
                    FinishFileSetAsync(document, set, load.Token, authority), statusAuthority: statusAuthority);
            }

            return;
        }

        if (document.Workspace is not { } workspace)
        {
            return;
        }

        set.State = FileSetState.Pending;
        UpdateReviewFiles();
        if (path is not null)
        {
            Diff.SetBlocks([]);
        }

        if (ranges.Count == 0)
        {
            await RunLoadAsync("Loading changed files...", document.Origin, (load, authority) =>
                LoadReviewFilesAsync(workspace, document.Request.Number, document, load.Token, authority, (path, true)),
                onFailure: () => FailFileSet(document, set), statusAuthority: statusAuthority);
            return;
        }

        var worktree = document.Diff?.Worktree;
        var head = document.Details.Head;
        var baseCommit = document.Details.Base;
        var clean = document.Diff is { IsWorkingTree: true, HasLocalChanges: false };
        var localCheckout = document.Diff?.Checkout;
        await RunLoadAsync($"Loading {IterationsLabel(set).ToLowerInvariant()}...", document.Origin, async (load, authority) =>
        {
            workspace = CurrentLive(workspace);
            var (applied, _) = await FetchAsync(load, async token =>
            {
                return await Task.WhenAll(ranges.Select(async range =>
                {
                    var rows = await _reviews.LoadIterationDiffAsync(workspace, worktree, range, token);
                    var local = range.To == PullRequestIterations.WorkingTree;
                    var atHead = string.Equals(range.To, head, StringComparison.OrdinalIgnoreCase);
                    var checkout = local || atHead ? worktree : null;
                    return (Diff: new PullRequestDiff(rows, local ? head : range.To, checkout, false, null)
                        {
                            IsWorkingTree = local || (atHead && clean),
                            Checkout = checkout is null ? null : localCheckout,
                        },
                        Blocks: DocumentComposition.Review(rows, token));
                }));
            }, runs =>
            {
                if (document.Details.Head != head || document.Details.Base != baseCommit
                    || !ReferenceEquals(document.FileSets.GetValueOrDefault(set.Label), set))
                    return;
                set.Runs = runs.Select(run => (run.Diff, run.Blocks)).ToArray();
                set.Files = ComposeIterationFiles(set);
                set.State = FileSetState.Ready;
                if (_shownReview == document && document.Current == set)
                    ShowFileSet(document, path, _reviewStatusAuthority.IsCurrent);
            });
            if (applied && authority.IsCurrent)
                await FinishFileSetAsync(document, set, load.Token, authority);
        }, onFailure: () => FailFileSet(document, set), statusAuthority: statusAuthority);
    }

    private void FailFileSet(ReviewDocument document, ReviewFileSet set)
    {
        set.State = FileSetState.Failed;
        if (_shownReview == document && document.Current == set)
        {
            UpdateReviewFiles();
        }
    }

    /// <summary>Opens the same file in the new selection when it changed there, and the overview otherwise.</summary>
    private void ShowFileSet(ReviewDocument document, string? path, bool updateStatus = true)
    {
        if (_shownReview != document)
        {
            return;
        }

        document.ActivePage = path is null ? ReviewBrowserItem.Overview
            : document.Files.FirstOrDefault(file => file.Path == path)
                ?? (document.ShowAllFiles ? document.AllFiles?.FirstOrDefault(file => file.Path == path) : null)
                ?? ReviewBrowserItem.Overview;
        UpdateReviewFiles();
        DisplayReviewPage(document, updateStatus);
    }

    /// <summary>Groups each run's files by path; a file changed in several runs stacks one titled block per run.</summary>
    private static ReviewBrowserItem[] ComposeIterationFiles(ReviewFileSet set)
    {
        var files = new Dictionary<string, List<DiffBlock>>(StringComparer.Ordinal);
        for (var run = 0; run < set.Runs.Count; run++)
        {
            foreach (var block in set.Runs[run].Blocks)
            {
                var path = OneLine(ReviewDiffPaths.DisplayPath(block));
                if (set.Runs.Count > 1)
                {
                    var range = set.Ranges[run];
                    block.Title = $"{block.Title} · {(range.First == range.Last ? "iteration" : "iterations")} "
                        + PullRequestIterations.Label([range]);
                }

                if (!files.TryGetValue(path, out var blocks))
                {
                    files[path] = blocks = [];
                }

                blocks.Add(block);
            }
        }

        return files.Select(file => ReviewBrowserItem.ForChanges(file.Value, file.Key))
            .OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
    }

    private static string IterationsLabel(ReviewFileSet set) =>
        set.Ranges is [{ First: var first, Last: var last, To: var to }] && first == last
            ? to == PullRequestIterations.WorkingTree ? "Uncommitted changes" : $"Iteration {first}"
            : $"Iterations {set.Label}";
}
