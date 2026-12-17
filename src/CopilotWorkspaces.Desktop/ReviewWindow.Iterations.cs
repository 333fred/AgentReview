using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Layout;
using CopilotWorkspaces.Core;
using CopilotWorkspaces.Desktop.Editor;

namespace CopilotWorkspaces.Desktop;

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
        if (_shownReview is { } document)
            await SelectIterationsAsync(document, []);
    }

    private async void SinceReviewClicked(object? sender, RoutedEventArgs args)
    {
        if (_shownReview is { ReviewIterations.Count: > 0 } document)
            await SelectIterationsAsync(document, document.ReviewIterations);
    }

    /// <summary>Selects exactly <paramref name="iterations"/>, or the whole pull request when empty.</summary>
    private Task SelectIterationsAsync(ReviewDocument document, IEnumerable<int> iterations)
    {
        document.IterationAnchor = null;
        document.SelectedIterations.Clear();
        document.SelectedIterations.UnionWith(iterations);
        return ApplyIterationSelectionAsync(document);
    }

    private async Task ToggleIterationAsync(int number, bool extend)
    {
        if (_shownReview is not { } document)
            return;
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

    private Task ApplyIterationSelectionAsync(ReviewDocument document)
    {
        // Every iteration together is the whole pull request, which is already loaded.
        if (document.SelectedIterations.Count == document.RangeIterations.Count)
        {
            document.SelectedIterations.Clear();
        }

        return SelectIterationsAsync(document);
    }

    private async Task LoadViewerReviewAsync(ReviewWorkspace workspace, ReviewDocument document)
    {
        using var load = new CancellationTokenSource();
        _viewerReviewLoad = load;
        var token = load.Token;
        try
        {
            var review = await Task.Run(() => _reviews.FindViewerReviewAsync(workspace, document.Details, token), token);
            token.ThrowIfCancellationRequested();
            if (review is null)
                document.ReviewIterationHint = "You haven't submitted a review for this pull request.";
            else if (review.Commit?.Oid is not { } oid)
                document.ReviewIterationHint = "GitHub didn't report a commit for your last review.";
            else if (string.Equals(oid, document.Details.Head, StringComparison.OrdinalIgnoreCase))
                document.ReviewIterationHint = "No commits since your last review.";
            else if (document.Iterations.FirstOrDefault(i => string.Equals(i.Commit, oid, StringComparison.OrdinalIgnoreCase)) is { } baseline)
            {
                document.ReviewIterations = [.. document.Iterations.Skip(baseline.Number).Select(i => i.Number)];
                document.ReviewIterationHint = $"Select {document.ReviewIterations.Count} new iteration(s) since your last review.";
            }
            else
                document.ReviewIterationHint = "Your last reviewed commit isn't in the available iteration history.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            document.ReviewIterationHint = $"Couldn't find your last review: {OneLine(error.Message)}";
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
    private async Task SelectIterationsAsync(ReviewDocument document)
    {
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
            ShowFileSet(document, path);
            if (!set.Expanded || !set.Highlighted)
            {
                await LoadAsync("Highlighting diff...", _ => Task.FromResult(set), _ => { },
                    afterDisplay: (set, token) => FinishFileSetAsync(document, set, token));
            }

            return;
        }

        if (document.Workspace is not { } workspace)
        {
            return;
        }

        set.Failed = false;
        UpdateReviewFiles();
        if (path is not null)
        {
            Diff.SetBlocks([]);
        }

        if (ranges.Count == 0)
        {
            await LoadAsync("Loading changed files...", _ => Task.FromResult(document), _ => { },
                () => FailFileSet(document, set),
                (document, token) => LoadReviewFilesAsync(workspace, document.Request.Number, document, token, (path, true)));
            return;
        }

        var worktree = document.Diff?.Worktree;
        var head = document.Details.Head;
        var clean = document.Diff is { IsWorkingTree: true, HasLocalChanges: false };
        var localCheckout = document.Diff?.Checkout;
        await LoadAsync($"Loading {IterationsLabel(set).ToLowerInvariant()}...", async token =>
        {
            var runs = await Task.WhenAll(ranges.Select(async range =>
            {
                var rows = await _reviews.LoadIterationDiffAsync(workspace, worktree, range, token);

                // Only the head run matches the checkout, which Roslyn highlighting needs.
                var local = range.To == PullRequestIterations.WorkingTree;
                var atHead = string.Equals(range.To, head, StringComparison.OrdinalIgnoreCase);
                var checkout = local || atHead ? worktree : null;
                // A clean checkout at the head is the latest iteration's right side, so it stays editable.
                return (Diff: new PullRequestDiff(rows, local ? head : range.To, checkout, false, null)
                    {
                        IsWorkingTree = local || (atHead && clean),
                        Checkout = checkout is null ? null : localCheckout,
                    },
                    Blocks: DocumentComposition.Review(rows, token));
            }));
            return runs;
        }, runs =>
        {
            set.Runs = runs.Select(run => (run.Diff, run.Blocks)).ToArray();
            set.Files = ComposeIterationFiles(set);
            set.Loaded = true;
            if (_shownReview == document && document.Current == set)
            {
                ShowFileSet(document, path);
            }
        }, () => FailFileSet(document, set), (_, token) => FinishFileSetAsync(document, set, token));
    }

    private void FailFileSet(ReviewDocument document, ReviewFileSet set)
    {
        set.Failed = true;
        if (_shownReview == document && document.Current == set)
        {
            UpdateReviewFiles();
        }
    }

    /// <summary>Opens the same file in the new selection when it changed there, and the overview otherwise.</summary>
    private void ShowFileSet(ReviewDocument document, string? path)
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
        DisplayReviewPage(document);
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
