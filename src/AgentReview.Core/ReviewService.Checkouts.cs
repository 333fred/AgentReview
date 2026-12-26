using System.Globalization;

namespace AgentReview.Core;

/// <summary>Where a pull request's checkout stands relative to the pull request head.</summary>
public enum CheckoutState
{
    /// <summary>At the head.</summary>
    AtHead,

    /// <summary>The head plus local commits, which the local diff includes.</summary>
    Ahead,

    /// <summary>An ancestor of the head; updating it fast-forwards.</summary>
    Behind,

    /// <summary>Confirmed unrelated to the head.</summary>
    Elsewhere,
}

/// <param name="Path">The worktree.</param>
/// <param name="LocalHead">The commit checked out there when the diff loaded.</param>
/// <param name="Branch">The branch checked out, or null when detached.</param>
public sealed record PullRequestCheckout(string Path, string LocalHead, string? Branch, CheckoutState State)
{
    /// <summary>Whether its working tree is the pull request's right side, so its files are the ones reviewed and edited.</summary>
    public bool IsLocal => State is CheckoutState.AtHead or CheckoutState.Ahead;

    /// <summary>
    /// Whether it's detached or on the pull request's head branch, so moving it to the head, or finding it again for the
    /// pull request, can't take over another branch's work. A fork's branch name says nothing about which local branch
    /// tracks it.
    /// </summary>
    internal bool FollowsPullRequest(PullRequestDetails details) =>
        Branch is null || (!details.IsCrossRepository && details.HeadBranch is { Length: > 0 } head && Branch == head);

    public string Describe(string head) => State switch
    {
        CheckoutState.AtHead => $"Checkout at head {head[..12]}",
        CheckoutState.Ahead => $"Checkout ahead of head {head[..12]} with local commits",
        CheckoutState.Behind => $"{System.IO.Path.GetFileName(Path)} is behind the head; update it to edit locally",
        _ => $"{System.IO.Path.GetFileName(Path)} is at {LocalHead[..12]}, not this pull request's head",
    };
}

public sealed partial class ReviewService
{
    /// <summary>
    /// Finds the worktree a pull request is checked out in: one at its head, else the one remembered for it, else one
    /// on its head branch or still at the commit "Checkout in worktree" fetched for it. A remembered or matched
    /// worktree that has moved somewhere unrelated is reported only when nothing better is found. With
    /// <paramref name="onlyWorkspaceCheckout"/>, only the workspace's directory is considered; with
    /// <paramref name="chosenCheckout"/>, it's also reported however it relates to the head.
    /// </summary>
    internal async Task<PullRequestCheckout?> FindPullRequestCheckoutAsync(ReviewWorkspace workspace, int number,
        PullRequestDetails details, string? remembered, CancellationToken token, bool onlyWorkspaceCheckout = false,
        bool chosenCheckout = false)
    {
        var listing = await run(workspace.Directory, "git", ["worktree", "list", "--porcelain", "-z"], token).ConfigureAwait(false);
        var directory = onlyWorkspaceCheckout || chosenCheckout ? RepositoryRecord.NormalizePath(workspace.Directory) : null;
        var parsedWorktrees = ParseWorktrees(listing).ToArray();
        if (parsedWorktrees.Length == 0)
            throw new CommandException("Git did not return a valid worktree list.");
        if (parsedWorktrees.Any(worktree => !worktree.Prunable
            && (worktree.Head is not { } head || !IsObjectId(head))))
            throw new CommandException("Git returned an incomplete or invalid worktree revision.");
        var worktrees = parsedWorktrees.Where(worktree => !worktree.Prunable && worktree.Head is not null
            && (directory is null || WorkspaceStore.PathComparer.Equals(RepositoryRecord.NormalizePath(worktree.Path), directory))).ToArray();
        // A fork's branch name says nothing about which local branch tracks it; "main" would match the user's own.
        var headBranch = !details.IsCrossRepository && details.HeadBranch is { Length: > 0 } branch ? "refs/heads/" + branch : null;

        // A chosen checkout is compared with the head whatever branch it's on, but only one that follows the pull request
        // may be fast-forwarded to it.
        if (chosenCheckout)
        {
            if (worktrees.Length == 0)
                return null;
            var assigned = await ClassifyAsync(workspace, number, details, worktrees[0], token).ConfigureAwait(false);
            return assigned.State == CheckoutState.Behind && !assigned.FollowsPullRequest(details)
                ? assigned with { State = CheckoutState.Elsewhere } : assigned;
        }

        var rememberedWorktree = remembered is null ? null
            : worktrees.FirstOrDefault(worktree => WorkspaceStore.PathComparer.Equals(
                Path.TrimEndingDirectorySeparator(worktree.Path), Path.TrimEndingDirectorySeparator(Path.GetFullPath(remembered))));
        var atHead = worktrees.Where(worktree => string.Equals(worktree.Head, details.Head, StringComparison.OrdinalIgnoreCase))
            .OrderBy(worktree => worktree == rememberedWorktree ? 0 : 1).FirstOrDefault();
        if (atHead is not null)
            return new(atHead.Path, atHead.Head!, BranchName(atHead), CheckoutState.AtHead);

        PullRequestCheckout? unrelated = null;
        if (rememberedWorktree is not null)
        {
            var found = await ClassifyAsync(workspace, number, details, rememberedWorktree, token).ConfigureAwait(false);
            // A remembered worktree switched to another branch now holds other work, which may contain this head.
            if (found.State != CheckoutState.Elsewhere && (rememberedWorktree.Branch is null || rememberedWorktree.Branch == headBranch))
                return found;
            unrelated = found;
        }

        var match = headBranch is null ? null : worktrees.FirstOrDefault(worktree => worktree.Branch == headBranch);
        if (match is null && worktrees.Any(worktree => worktree.Branch is null)
            && await FetchedPullRequestHeadAsync(workspace.Directory, number, token).ConfigureAwait(false) is { } fetched)
            match = worktrees.FirstOrDefault(worktree => worktree.Branch is null && string.Equals(worktree.Head, fetched, StringComparison.OrdinalIgnoreCase));
        if (match is not null && match != rememberedWorktree)
        {
            var found = await ClassifyAsync(workspace, number, details, match, token).ConfigureAwait(false);
            if (found.State != CheckoutState.Elsewhere)
                return found;
            unrelated ??= found;
        }

        return unrelated;
    }

    private async Task<PullRequestCheckout> ClassifyAsync(ReviewWorkspace workspace, int number, PullRequestDetails details,
        ListedWorktree worktree, CancellationToken token)
    {
        var local = worktree.Head!;
        if (!IsObjectId(local))
            throw new CommandException("Git did not return a valid checkout revision.");

        var branchName = BranchName(worktree);
        if (string.Equals(local, details.Head, StringComparison.OrdinalIgnoreCase))
            return new(worktree.Path, local, branchName, CheckoutState.AtHead);

        // Comparing needs the head's commit, which a checkout that's behind hasn't fetched yet.
        if (!await HasCommitAsync(worktree.Path, details.Head, token).ConfigureAwait(false))
        {
            await FetchPullRequestAsync(workspace, number, token).ConfigureAwait(false);

            if (!await HasCommitAsync(worktree.Path, details.Head, token).ConfigureAwait(false))
                throw new CommandException("Git could not verify the pull request head after fetching it.");
        }

        var mergeBase = await FindMergeBaseAsync(worktree.Path, local, details.Head, token).ConfigureAwait(false);
        var state = string.Equals(mergeBase, details.Head, StringComparison.OrdinalIgnoreCase) ? CheckoutState.Ahead
            : string.Equals(mergeBase, local, StringComparison.OrdinalIgnoreCase) ? CheckoutState.Behind
            : CheckoutState.Elsewhere;
        return new(worktree.Path, local, branchName, state);
    }

    private static string? BranchName(ListedWorktree worktree) =>
        worktree.Branch is { } reference && reference.StartsWith("refs/heads/", StringComparison.Ordinal)
            ? reference["refs/heads/".Length..] : worktree.Branch;
    /// <summary>
    /// Moves a checkout that's behind to the pull request head: a detached checkout checks the head out, and a branch
    /// fast-forwards. Git refuses when uncommitted changes conflict, which leaves the checkout as it was.
    /// </summary>
    internal async Task UpdatePullRequestCheckoutAsync(ReviewWorkspace workspace, int number, PullRequestDetails details,
        PullRequestCheckout checkout, CancellationToken token)
    {
        if (checkout.State is not CheckoutState.Behind || !checkout.FollowsPullRequest(details))
            throw new CommandException("The checkout is not confirmed to be behind the pull request head.");
        if (!await HasCommitAsync(checkout.Path, details.Head, token).ConfigureAwait(false))
        {
            await FetchPullRequestAsync(workspace, number, token).ConfigureAwait(false);
            if (!await HasCommitAsync(checkout.Path, details.Head, token).ConfigureAwait(false))
                throw new CommandException("Git could not verify the pull request head after fetching it.");
        }

        // The checkout may have moved since it was classified; updating whatever it holds now could move another branch.
        var current = (await run(checkout.Path, "git", ["rev-parse", "HEAD"], token).ConfigureAwait(false)).Trim();
        var branch = await BranchNameAsync(checkout.Path, token).ConfigureAwait(false);
        if (!string.Equals(current, checkout.LocalHead, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(branch is { Length: > 0 } ? branch : null, checkout.Branch, StringComparison.Ordinal))
            throw new CommandException("The checkout changed since the pull request loaded. Reload it and try again.");
        var mergeBase = await FindMergeBaseAsync(checkout.Path, current, details.Head, token).ConfigureAwait(false);
        if (!string.Equals(mergeBase, current, StringComparison.OrdinalIgnoreCase))
            throw new CommandException(checkout.Branch is null
                ? "The checkout has commits the pull request doesn't, so updating it would leave them behind."
                : $"Branch {checkout.Branch} has commits the pull request doesn't. Merge or rebase it yourself.");

        if (checkout.Branch is null)
            await run(checkout.Path, "git", ["checkout", "--detach", "--quiet", details.Head], token).ConfigureAwait(false);
        else
            await run(checkout.Path, "git", ["merge", "--ff-only", "--quiet", details.Head], token).ConfigureAwait(false);
    }

    /// <summary>The merge base of the pull request, fetching its base first when this repository hasn't seen it.</summary>
    private async Task<string> PullRequestMergeBaseAsync(ReviewWorkspace workspace, string worktree, PullRequestDetails details,
        CancellationToken token)
    {
        if (!await HasCommitAsync(worktree, details.Base, token).ConfigureAwait(false))
        {
            if (details.BaseBranch is not { Length: > 0 } branch)
                throw new CommandException("Git could not verify the pull request base.");

            // The base branch usually moved on since the last fetch; GitHub reports its current tip.
            await run(workspace.Directory, "git", ["fetch", "--quiet", "--no-tags", "--", workspace.Remote,
                $"+refs/heads/{branch}:refs/agent-review/base/{branch}"], token).ConfigureAwait(false);
            if (!await HasCommitAsync(worktree, details.Base, token).ConfigureAwait(false))
                throw new CommandException("Git could not verify the pull request base after fetching it.");
        }

        var mergeBase = (await run(worktree, "git", ["merge-base", details.Base, details.Head], token).ConfigureAwait(false))
            .TrimEnd('\r', '\n');
        return IsObjectId(mergeBase) ? mergeBase : throw new CommandException("Git did not return a valid merge base.");
    }

    private Task FetchPullRequestAsync(ReviewWorkspace workspace, int number, CancellationToken token) =>
        run(workspace.Directory, "git", ["fetch", "--quiet", "--no-tags", "--", workspace.Remote,
            $"+refs/pull/{number.ToString(CultureInfo.InvariantCulture)}/head:{PullRequestReference(number)}"], token);

    internal static string PullRequestReference(int number) =>
        $"refs/agent-review/pull/{number.ToString(CultureInfo.InvariantCulture)}";

    private async Task<bool> HasCommitAsync(string worktree, string commit, CancellationToken token)
    {
        if (!IsObjectId(commit))
            throw new CommandException("GitHub did not provide a valid commit ID.");

        try
        {
            await run(worktree, "git", ["cat-file", "-e", commit], token).ConfigureAwait(false);
        }
        catch (CommandException error) when (!token.IsCancellationRequested && IsQuietExit(error, 1))
        {
            return false;
        }

        var kind = (await run(worktree, "git", ["cat-file", "-t", commit], token).ConfigureAwait(false)).Trim();
        if (kind != "commit")
            throw new CommandException("Git found the pull request revision, but it is not a usable commit.");
        return true;
    }

    private async Task<string?> FetchedPullRequestHeadAsync(string directory, int number, CancellationToken token)
    {
        string output;
        try
        {
            output = await run(directory, "git",
                ["rev-parse", "-q", "--verify", PullRequestReference(number) + "^{commit}"], token).ConfigureAwait(false);
        }
        catch (CommandException error) when (!token.IsCancellationRequested && IsQuietExit(error, 1))
        {
            return null;
        }

        var head = output.Trim();
        return IsObjectId(head) ? head : throw new CommandException("Git did not return a valid fetched pull request head.");
    }

    private async Task<string?> BranchNameAsync(string directory, CancellationToken token)
    {
        try
        {
            var branch = (await run(directory, "git", ["symbolic-ref", "-q", "--short", "HEAD"], token).ConfigureAwait(false)).Trim();
            return branch.Length > 0 ? branch : throw new CommandException("Git did not return a valid branch name.");
        }
        catch (CommandException error) when (!token.IsCancellationRequested && IsQuietExit(error, 1))
        {
            return null;
        }
    }

    private async Task<string?> FindMergeBaseAsync(string directory, string left, string right, CancellationToken token)
    {
        try
        {
            var mergeBase = (await run(directory, "git", ["merge-base", left, right], token).ConfigureAwait(false)).Trim();
            return IsObjectId(mergeBase) ? mergeBase : throw new CommandException("Git did not return a valid merge base.");
        }
        catch (CommandException error) when (!token.IsCancellationRequested && IsQuietExit(error, 1))
        {
            return null;
        }
    }

    private static bool IsQuietExit(CommandException error, int exitCode) =>
        error.ExitCode == exitCode && string.IsNullOrWhiteSpace(error.Diagnostics);

    /// <summary>A checkout's HEAD and the paths Git reports as changed, untracked, or renamed from.</summary>
    internal async Task<(string Head, IReadOnlySet<string> Changed)> ProbeCheckoutAsync(string worktree, CancellationToken token)
    {
        var head = (await run(worktree, "git", ["rev-parse", "HEAD"], token).ConfigureAwait(false)).Trim();
        if (!IsObjectId(head))
            throw new CommandException("Git did not return a valid checkout revision.");
        var status = await run(worktree, "git", ["status", "--porcelain", "-z", "--untracked-files=all"], token).ConfigureAwait(false);
        return (head, ParseStatusPaths(status));
    }

    internal static HashSet<string> ParseStatusPaths(string status)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var entries = status.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.Length < 4)
                continue;
            paths.Add(entry[3..]);
            // A rename or copy is followed by the path it came from.
            if ((entry[0] is 'R' or 'C' || entry[1] is 'R' or 'C') && i + 1 < entries.Length)
                paths.Add(entries[++i]);
        }

        return paths;
    }

    internal static IEnumerable<ListedWorktree> ParseWorktrees(string listing)
    {
        foreach (var record in listing.Split("\0\0", StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = record.TrimStart('\0').Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 0 || !fields[0].StartsWith("worktree ", StringComparison.Ordinal))
                continue;
            string? head = null;
            string? branch = null;
            var prunable = false;
            foreach (var field in fields.Skip(1))
            {
                if (field.StartsWith("HEAD ", StringComparison.Ordinal))
                    head = field["HEAD ".Length..];
                else if (field.StartsWith("branch ", StringComparison.Ordinal))
                    branch = field["branch ".Length..];
                else if (field == "prunable" || field.StartsWith("prunable ", StringComparison.Ordinal) || field == "bare")
                    prunable = true;
            }

            // Git lists Windows paths with forward slashes.
            var path = fields[0]["worktree ".Length..];
            yield return new(Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : path, head, branch, prunable);
        }
    }

    internal sealed record ListedWorktree(string Path, string? Head, string? Branch, bool Prunable);
}
