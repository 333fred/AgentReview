using System.Security.Cryptography;
using System.Text;
using Avalonia.Threading;
using AgentReview.Core;
using AgentReview.Desktop.Editor;

namespace AgentReview.Desktop;

/// <summary>
/// Remembers what the reviewer has seen of each pull request: files marked viewed, which stay viewed until their change
/// differs, and the head of the last visit, so iterations pushed since then stand out.
/// </summary>
public sealed partial class ReviewWindow
{
    private readonly ReviewStateStore _reviewState;
    private Dictionary<(string Repository, int Number), string> _seenHeads = [];
    private readonly Dictionary<(string Repository, int Number), (long Requested, long Recorded)> _visitObservations = [];
    private Task _backgroundWrites = Task.CompletedTask;

    private async Task LoadSeenHeadsAsync()
    {
        try
        {
            _seenHeads = await Task.Run(_reviewState.LoadSeenHeads);
        }
        catch (ObjectDisposedException) when (_closed)
        {
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Status.Text = $"Couldn't read review state: {OneLine(error.Message)}";
        }
    }

    private PullRequest WithPushNotice(PullRequest request)
    {
        request = WithVisitedHead(request);
        var changed = request.Repository is { } repository && request.HeadCommit is { Length: > 0 } head
            && _seenHeads.TryGetValue((repository.ToLowerInvariant(), request.Number), out var seen)
            && !string.Equals(seen, head, StringComparison.OrdinalIgnoreCase);
        return request.HasNewPushes == changed ? request : request with { HasNewPushes = changed };
    }

    private PullRequest WithVisitedHead(PullRequest request)
    {
        if (request.Repository is { } repository)
        {
            var identity = (repository.ToLowerInvariant(), request.Number);
            // A cached head is older than the visit only if the cache was read before the visit's head was queued for it.
            if (_visitObservations.TryGetValue(identity, out var visit)
                && (request.HeadIsCached ? visit.Recorded : visit.Requested) > request.HeadObservation)
                return request with { HeadCommit = _seenHeads[identity], HeadObservation = visit.Requested, HeadIsCached = false };
        }

        return request;
    }

    private ReviewWorkspace WithVisitedHeads(ReviewWorkspace workspace) =>
        workspace with { PullRequests = workspace.PullRequests.Select(WithVisitedHead).ToArray() };

    /// <summary>
    /// Applies visits to a fetched listing, and keeps heads that <paramref name="shown"/> observed after the listing's
    /// request started, so an older response can't replace a newer push.
    /// </summary>
    private ReviewWorkspace Reconcile(ReviewWorkspace fresh, ReviewWorkspace? shown)
    {
        fresh = WithVisitedHeads(fresh);
        if (shown is null || !string.Equals(shown.Repository, fresh.Repository, StringComparison.OrdinalIgnoreCase))
            return fresh;

        var newer = new Dictionary<int, PullRequest>();
        foreach (var request in shown.PullRequests)
        {
            if (!request.HeadIsCached && request.HeadCommit is { Length: > 0 })
                newer.TryAdd(request.Number, request);
        }

        return newer.Count == 0 ? fresh : fresh with
        {
            PullRequests = fresh.PullRequests.Select(request =>
                newer.TryGetValue(request.Number, out var seen) && seen.HeadObservation > request.HeadObservation
                    ? request with { HeadCommit = seen.HeadCommit, HeadObservation = seen.HeadObservation, HeadIsCached = false }
                    : request).ToArray(),
        };
    }

    /// <summary>
    /// Identifies a file's whole-pull-request change by its patch, ignoring blob ids and line numbers, so merging the
    /// base branch keeps a file viewed while any change to its diff clears it.
    /// </summary>
    private static string Fingerprint(IEnumerable<DiffBlock> blocks)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Append(string text)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(text));
            hash.AppendData("\n"u8);
        }

        foreach (var block in blocks)
        {
            foreach (var line in block.Metadata.Where(line => !line.StartsWith("index ", StringComparison.Ordinal)))
            {
                Append(line);
            }

            foreach (var line in block.SourceLines)
            {
                hash.AppendData([(byte)line.LeftKind, (byte)line.RightKind]);
                if (line.IsHeader && line.Left.StartsWith("@@", StringComparison.Ordinal))
                {
                    // Hunk ranges shift when the base changes above the hunk; only its context label identifies it.
                    var end = line.Left.IndexOf("@@", 2, StringComparison.Ordinal);
                    Append(end < 0 ? "" : line.Left[(end + 2)..]);
                    continue;
                }

                Append(line.Left);
                Append(line.Right);
            }
        }

        return Convert.ToHexString(hash.GetHashAndReset(), 0, 16);
    }

    private static Dictionary<string, string> Fingerprints(IEnumerable<ReviewBrowserItem> files) => files
        .Where(file => file.Block is not null)
        .GroupBy(file => file.Path, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => Fingerprint(group.Select(file => file.Block!)), StringComparer.Ordinal);

    /// <summary>The worktree this pull request was last reviewed in, if review state can be read.</summary>
    private string? RememberedCheckout(string? key, int number)
    {
        if (key is null)
            return null;
        try
        {
            return _reviewState.Load(key, number).Checkout;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? StateKey(ReviewDocument document) => document.Request.Repository ?? document.Workspace?.Repository;

    /// <summary>Reads the pull request's saved state, then records this visit's head.</summary>
    private async Task LoadReviewStateAsync(ReviewDocument document)
    {
        if (document.StateLoaded || StateKey(document) is not { } key)
        {
            return;
        }

        document.StateLoaded = true;
        PullRequestReviewState state;
        try
        {
            await _backgroundWrites;
            state = await Task.Run(() => _reviewState.Load(key, document.Request.Number));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (_shownReview == document)
            {
                Status.Text = $"Couldn't read review state: {OneLine(error.Message)}";
            }

            return;
        }

        document.Viewed = new(state.ViewedFiles, StringComparer.Ordinal);
        // gh lists at most 100 commits, so the head comes from the pull request itself.
        var head = document.Details.Head;
        if (state.SeenHead is { } seen && seen != head)
        {
            var last = document.Iterations.ToList().FindIndex(iteration => iteration.Commit == seen);
            document.NewIterations = last < 0 ? [] : [.. document.Iterations.Skip(last + 1).Select(i => i.Number)];
            document.VisitNotice = last < 0 ? "Rewritten since your last visit"
                : $"{document.NewIterations.Count} new {(document.NewIterations.Count == 1 ? "iteration" : "iterations")} since your last visit";
        }

        if (head != state.SeenHead)
        {
            QueueReviewStateWrite(store => store.SetSeenHead(key, document.Request.Number, head));
        }

        if (_shownReview == document)
        {
            UpdateReviewFiles();
            UpdateIterationBar();
            if (DiffPane.IsVisible)
            {
                UpdateDiffStatus(document);
            }
        }
    }

    private void RecordVisitHead(ReviewDocument document, string repository)
    {
        var identity = (repository.ToLowerInvariant(), document.Request.Number);
        var head = document.Details.Head;
        _seenHeads[identity] = head;
        _visitObservations[identity] = (document.Details.HeadObservation, ReviewService.NextHeadObservation());
        QueueBackgroundWrite(() => _metadataCache.SetVisitedHead(repository, identity.Number, head),
            "Couldn't update the metadata cache");
        ReconcileVisitedHead(repository, identity.Number, head);
        DisplayItemTabs();
    }

    /// <summary>
    /// Applies the visit to loaded items, and writes back any loaded head newer than the visit, since the visit's own
    /// cache write replaced it.
    /// </summary>
    private void ReconcileVisitedHead(string repository, int number, string visited)
    {
        var repositoryId = RepositoryIdFor(repository);
        if (_workspace is { } primary && string.Equals(primary.Repository, repository, StringComparison.OrdinalIgnoreCase))
        {
            _workspace = UpdateListing(primary, _activeWorkspace?.Directory);
        }
        else if (repositoryId is { } id && _otherReviews.TryGetValue(id, out var other))
        {
            _otherReviews[id] = UpdateListing(other, _catalog.FindRepository(id)?.LocalPath);
        }

        if (repositoryId is { } pinnedRepository)
        {
            var pinKey = (pinnedRepository, WorkspaceItemKind.PullRequest, number);
            if (_pinnedDetails.GetValueOrDefault(pinKey) is PullRequest { HeadCommit.Length: > 0 } pinned)
            {
                var updated = WithVisitedHead(pinned);
                _pinnedDetails[pinKey] = updated;
                if (updated.HeadCommit != visited)
                    QueueBackgroundWrite(() => _metadataCache.SaveDetails(repository, [updated], []),
                        "Couldn't update the metadata cache");
            }
        }

        ReviewWorkspace UpdateListing(ReviewWorkspace source, string? checkout)
        {
            if (source.PullRequests.FirstOrDefault(pr => pr.Number == number) is not { HeadCommit.Length: > 0 } listed)
                return source;

            var current = WithVisitedHead(listed);
            if (current.HeadCommit is { } head && head != visited)
                QueueBackgroundWrite(() => _metadataCache.UpdateListedHead(checkout, source.Repository, number, visited, head),
                    "Couldn't update the metadata cache");
            return ReferenceEquals(current, listed) ? source
                : source with { PullRequests = source.PullRequests.Select(pr => pr.Number == number ? current : pr).ToArray() };
        }
    }

    private static bool IsViewed(ReviewDocument document, string path) =>
        document.Fingerprints.TryGetValue(path, out var current)
        && document.Viewed.TryGetValue(path, out var viewed) && current == viewed;

    /// <summary>Marks the browser's rows and counts the viewed changed files.</summary>
    private void ShowViewedState(ReviewDocument document, IReadOnlyList<ReviewBrowserItem> rows)
    {
        foreach (var row in rows)
        {
            row.IsViewed = row.IsDirectory
                ? document.Fingerprints.Keys.Where(path => path.StartsWith(row.Path + "/", StringComparison.Ordinal))
                    .DefaultIfEmpty().All(path => path is not null && IsViewed(document, path))
                : row.Change is not null && IsViewed(document, row.Path);
        }

        var changed = document.Files.Where(file => document.Fingerprints.ContainsKey(file.Path)).ToArray();
        ViewedCount.Text = changed.Length == 0 || !document.StateLoaded ? ""
            : $"✓ {changed.Count(file => IsViewed(document, file.Path))}/{changed.Length}";
    }

    /// <summary>Toggles the selected file, or every changed file under the selected folder.</summary>
    private bool ToggleViewedFromKey()
    {
        if (ReviewFiles.SelectedItem is ReviewBrowserItem { IsOverview: true })
        {
            Status.Text = "Select a file or folder to mark it viewed.";
            return true;
        }

        return ToggleViewed(ReviewFiles.SelectedItem as ReviewBrowserItem);
    }

    /// <summary>Toggles <paramref name="selected"/>, or every changed file under it when it's a folder.</summary>
    private bool ToggleViewed(ReviewBrowserItem? selected)
    {
        if (_shownReview is not { } document || selected is null
            || selected.IsOverview || StateKey(document) is not { } key)
        {
            return false;
        }

        var paths = (selected.IsDirectory
                ? document.Files.Where(file => file.Path.StartsWith(selected.Path + "/", StringComparison.Ordinal))
                : document.Files.Where(file => file.Path == selected.Path))
            .Select(file => file.Path).Where(document.Fingerprints.ContainsKey).Distinct(StringComparer.Ordinal).ToArray();
        if (paths.Length == 0)
        {
            Status.Text = selected.IsDirectory ? $"{selected.Path} has no changed files to mark viewed."
                : $"{selected.Path} isn't changed, so there's nothing to mark viewed.";
            return true;
        }

        var view = !paths.All(path => IsViewed(document, path));
        var changes = paths.Select(path => (path, view ? document.Fingerprints[path] : null)).ToArray();
        foreach (var (path, fingerprint) in changes)
        {
            if (fingerprint is null)
            {
                document.Viewed.Remove(path);
            }
            else
            {
                document.Viewed[path] = fingerprint;
            }
        }

        QueueReviewStateWrite(store => store.SetViewed(key, document.Request.Number, changes));
        ShowViewedState(document, ReviewFiles.Items.Cast<ReviewBrowserItem>().ToArray());
        var subject = selected.IsDirectory ? $"{paths.Length} {(paths.Length == 1 ? "file" : "files")} in {selected.Path}"
            : selected.Path;
        Status.Text = $"Marked {subject} {(view ? "viewed" : "not viewed")}.";
        return true;
    }

    /// <summary>Runs review state writes in order off the UI thread, reporting failures in the status bar.</summary>
    private void QueueReviewStateWrite(Action<ReviewStateStore> write) =>
        QueueBackgroundWrite(() => write(_reviewState), "Couldn't save review state");

    /// <summary>Runs local database writes in order off the UI thread, reporting failures in the status bar.</summary>
    private void QueueBackgroundWrite(Action write, string failure)
    {
        var previous = _backgroundWrites;
        _backgroundWrites = Task.Run(async () =>
        {
            await previous;
            try
            {
                write();
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Dispatcher.UIThread.Post(() => Status.Text = $"{failure}: {OneLine(error.Message)}");
            }
        });
    }
}
