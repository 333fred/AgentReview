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
    // When each head visited this session was observed, so an older reload shown later doesn't replace it.
    private readonly Dictionary<(string Repository, int Number), long> _seenObservations = [];
    // The newest head seen this session for each pull request, from listings, pinned details, or visits, so no copy of an
    // item can show a head older than one already observed.
    private readonly Dictionary<(string Repository, int Number), (string Head, long Observation)> _latestHeads = [];
    private Task _backgroundWrites = Task.CompletedTask;
    private bool _backgroundWritesSealed;
    private int _backgroundWriteFailures;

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
        request = WithLatestHead(request);
        var changed = request.RepositoryIdentity is { } repository && request.HeadCommit is { Length: > 0 } head
            && _seenHeads.TryGetValue((repository.ToLowerInvariant(), request.Number), out var seen)
            && !string.Equals(seen, head, StringComparison.OrdinalIgnoreCase);
        return request.HasNewPushes == changed ? request : request with { HasNewPushes = changed };
    }

    /// <summary>The request with the newest head observed for it; cached heads are never newer than an observed one.</summary>
    private PullRequest WithLatestHead(PullRequest request)
    {
        if (request.RepositoryIdentity is { } repository
            && _latestHeads.TryGetValue((repository.ToLowerInvariant(), request.Number), out var latest)
            && (request.HeadIsCached || latest.Observation > request.HeadObservation))
            return request with { HeadCommit = latest.Head, HeadObservation = latest.Observation, HeadIsCached = false };

        return request;
    }

    /// <summary>
    /// Records fetched pull requests' heads, returning them with the newest head observed for each, and updates every
    /// cached copy of the heads that changed.
    /// </summary>
    private PullRequest[] Observe(string repository, IEnumerable<PullRequest> requests)
    {
        var changed = new List<(int Number, string Head)>();
        var observed = requests.Select(request =>
        {
            if (request is { HeadIsCached: false, HeadCommit: { Length: > 0 } head, RepositoryIdentity: { } name }
                && ObserveHead(name, request.Number, head, request.HeadObservation))
                changed.Add((request.Number, head));
            return WithLatestHead(request);
        }).ToArray();
        QueueLatestHeads(repository, changed);
        return observed;
    }

    private ReviewWorkspace Observe(ReviewWorkspace fresh) =>
        fresh.RepositoryIdentity is { } identity
            ? fresh with { PullRequests = Observe(identity, fresh.PullRequests) } : fresh;

    private bool ObserveHead(string repository, int number, string head, long observation)
    {
        var identity = (repository.ToLowerInvariant(), number);
        if (_latestHeads.TryGetValue(identity, out var latest) && latest.Observation >= observation)
            return false;

        _latestHeads[identity] = (head, observation);
        return latest.Head != head;
    }

    private void QueueLatestHeads(string repository, List<(int Number, string Head)> heads)
    {
        if (heads.Count > 0)
            QueueBackgroundWrite(() => _metadataCache.SetLatestHeads(repository, heads), "Couldn't update the metadata cache");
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
            lock (_reviewState)
                return Volatile.Read(ref _closed) ? null : _reviewState.Load(key, number).Checkout;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? StateKey(ReviewDocument document) => document.Request.RepositoryIdentity ?? document.Workspace?.RepositoryIdentity;

    internal Func<Task>? BeforeReviewStateRead { get; set; }
    /// <summary>Reads the pull request's saved state, then records this visit's head.</summary>
    private async Task LoadReviewStateAsync(ReviewDocument document, StatusAuthority status)
    {
        if (document.StateRead != ReviewStateRead.NotStarted || StateKey(document) is not { } key)
        {
            return;
        }

        document.StateRead = ReviewStateRead.Reading;
        // A stale state read must not regain authority when its parent load returns to the pane.
        status = status.Fork();
        document.StateReadStatus = status;
        document.StateReadRestorable = status.IsCurrent;
        PullRequestReviewState? state;
        try
        {
            await _backgroundWrites;
            if (BeforeReviewStateRead is { } beforeRead)
                await beforeRead();
            state = await Task.Run(() =>
            {
                lock (_reviewState)
                    return Volatile.Read(ref _closed) ? null : _reviewState.Load(key, document.Request.Number);
            });
            if (state is null)
                return;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            document.StateRead = ReviewStateRead.Settled;
            document.StateReadError = $"Couldn't read review state: {OneLine(error.Message)}";
            if (ReviewVisible && _shownReview == document && status.IsCurrent)
            {
                Status.Text = document.StateReadError;
            }

            return;
        }

        document.StateRead = ReviewStateRead.Settled;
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

        // A visit before the state was read left saving its head to here; a hidden review waits until it's shown.
        if (head != state.SeenHead && document.VisitedHead == head && document.Workspace is { } workspace
            && workspace.RepositoryIdentity is { } identity
            && _seenHeads.GetValueOrDefault((identity, document.Request.Number)) == head)
        {
            QueueReviewStateWrite(store => store.SetSeenHead(key, document.Request.Number, head));
        }

        if (_shownReview == document)
        {
            UpdateReviewFiles();
            UpdateIterationBar();
            if (DiffPane.IsVisible && status.IsCurrent)
            {
                UpdateDiffStatus(document);
            }
        }
    }

    private void RecordVisitHead(ReviewDocument document, string repository)
    {
        var head = document.Details.Head;
        document.VisitedHead = head;
        var identity = (repository.ToLowerInvariant(), document.Request.Number);
        _seenHeads[identity] = head;
        _seenObservations[identity] = document.Details.HeadObservation;
        ObserveDocumentHead(document, repository, visitChanged: true);
    }

    /// <summary>Records the head fetched for a pull request as its newest and refreshes the listing when needed.</summary>
    private void ObserveDocumentHead(ReviewDocument document, string repository, bool visitChanged = false)
    {
        var number = document.Request.Number;
        var head = document.Details.Head;
        var headChanged = ObserveHead(repository, number, head, document.Details.HeadObservation);
        if (headChanged)
            QueueLatestHeads(repository, [(number, head)]);
        if (headChanged || visitChanged)
            DisplayItemTabs();
    }

    private bool ReviewVisible => !_closed && DocumentShown && IsWorkspaceShown && Dock.IsShown(Panes.Document);

    private bool ShowReviewStateError(ReviewDocument document, bool requireCurrentAuthority = true)
    {
        if (!ReviewVisible || _shownReview != document || document.StateReadError is not { } error
            || (requireCurrentAuthority && document.StateReadStatus?.IsCurrent != true)
            || _itemChangeStatusText == Status.Text)
            return false;
        Status.Text = error;
        return true;
    }

    // Docking can refresh while a document is opening, and closing Settings can also switch workspaces.
    private void QueueCurrentVisit() => Dispatcher.UIThread.Post(RecordCurrentVisit, DispatcherPriority.Loaded);

    /// <summary>Records the current pull request's head as visited once its review is visible.</summary>
    private void RecordCurrentVisit()
    {
        if (ReviewVisible && _shownReview is { Workspace.RepositoryIdentity: { } identity } document)
            RecordMovedHead(document, identity);
    }

    /// <summary>
    /// Records the head a visible pull request moved to as seen. When hidden, it only observes the head; the visit
    /// waits until the review is visible again.
    /// </summary>
    private void RecordMovedHead(ReviewDocument document, string repository)
    {
        var head = document.Details.Head;
        var identity = (repository.ToLowerInvariant(), document.Request.Number);
        if (!ReviewVisible || _shownReview != document)
        {
            ObserveDocumentHead(document, repository);
            return;
        }

        // A reload that finished while the pull request was hidden can be older than a head seen since elsewhere.
        if (_seenObservations.TryGetValue(identity, out var seen)
            && seen > document.Details.HeadObservation)
        {
            document.VisitedHead = head;
            return;
        }

        if (document.VisitedHead == head && _seenHeads.GetValueOrDefault(identity) == head)
        {
            ObserveDocumentHead(document, repository);
            return;
        }

        RecordVisitHead(document, repository);
        // Until the saved state is read, reading it saves this head, so the last visit's head isn't lost first.
        if (document.StateRead == ReviewStateRead.Settled && StateKey(document) is { } key)
        {
            var number = document.Request.Number;
            QueueReviewStateWrite(store => store.SetSeenHead(key, number, head));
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
        ViewedCount.Text = changed.Length == 0 || document.StateRead == ReviewStateRead.NotStarted ? ""
            : $"✓ {changed.Count(file => IsViewed(document, file.Path))}/{changed.Length}";
    }

    /// <summary>Toggles the selected file, or every changed file under the selected folder.</summary>
    private bool ToggleViewedFromKey()
    {
        if (ReviewFiles.SelectedItem is ReviewBrowserItem { IsOverview: true })
        {
            SetReviewKeyStatus("Select a file or folder to mark it viewed.");
            return true;
        }

        return ToggleViewed(ReviewFiles.SelectedItem as ReviewBrowserItem);
    }

    /// <summary>Toggles <paramref name="selected"/>, or every changed file under it when it's a folder.</summary>
    private bool ToggleViewed(ReviewBrowserItem? selected)
    {
        if (_shownReview is not { } document || selected is null || selected.IsOverview)
        {
            return false;
        }

        if (StateKey(document) is not { } key)
            return false;

        var paths = (selected.IsDirectory
                ? document.Files.Where(file => file.Path.StartsWith(selected.Path + "/", StringComparison.Ordinal))
                : document.Files.Where(file => file.Path == selected.Path))
            .Select(file => file.Path).Where(document.Fingerprints.ContainsKey).Distinct(StringComparer.Ordinal).ToArray();
        if (paths.Length == 0)
        {
            SetReviewKeyStatus(selected.IsDirectory ? $"{selected.Path} has no changed files to mark viewed."
                : $"{selected.Path} isn't changed, so there's nothing to mark viewed.");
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

        ShowViewedState(document, ReviewFiles.Items.Cast<ReviewBrowserItem>().ToArray());
        var subject = selected.IsDirectory ? $"{paths.Length} {(paths.Length == 1 ? "file" : "files")} in {selected.Path}"
            : selected.Path;
        SetReviewKeyStatus($"Marked {subject} {(view ? "viewed" : "not viewed")}.");
        QueueReviewStateWrite(store => store.SetViewed(key, document.Request.Number, changes));
        return true;
    }

    /// <summary>Runs review state writes in order off the UI thread, reporting failures in the status bar.</summary>
    private void QueueReviewStateWrite(Action<ReviewStateStore> write) =>
        QueueBackgroundWrite(() => write(_reviewState), "Couldn't save review state");

    /// <summary>Runs local database writes in order off the UI thread, reporting failures in the status bar.</summary>
    private void QueueBackgroundWrite(Action write, string failure, Func<bool>? mayReportFailure = null)
    {
        if (_backgroundWritesSealed)
        {
            if (!_closed && (mayReportFailure?.Invoke() ?? true))
                Status.Text = $"{failure}: the window is closing.";
            return;
        }
        var previous = _backgroundWrites;
        Track(_backgroundWrites = Task.Run(async () =>
        {
            await previous;
            try
            {
                write();
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Interlocked.Increment(ref _backgroundWriteFailures);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_closed && (mayReportFailure?.Invoke() ?? true))
                        Status.Text = $"{failure}: {OneLine(error.Message)}";
                });
            }
        }));
    }
}
