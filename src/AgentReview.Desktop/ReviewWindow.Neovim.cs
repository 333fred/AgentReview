using System.ComponentModel;
using System.Diagnostics;
using AgentReview.Core;
using AgentReview.Desktop.Editor;
using AgentReview.Desktop.Input;

namespace AgentReview.Desktop;

/// <summary>Opens the file and line under the cursor in Neovim, for edits the app's editor doesn't support yet.</summary>
public sealed partial class ReviewWindow
{
    private static void MapNeovimKeys() =>
        KeyMap.Map<ReviewWindow>("global", ",n", "Open the file in Neovim", (window, _) => window.OpenInNeovim());

    /// <summary>The local checkout, file, and one-based line the cursor is on, or null when the file isn't local.</summary>
    internal (string Root, string Path, int Line)? CurrentLocalFile()
    {
        if (EditorOf(ActiveEditor) is { } side)
            return CheckoutFileIn(side.Surface) is ({ Root: { } sideRoot } sideFile, _) ? (sideRoot, sideFile.Path, side.Surface.CursorPosition.Row + 1) : null;

        var (blockIndex, row) = Diff.CursorPosition;
        var block = blockIndex >= 0 && blockIndex < Diff.Blocks.Count ? Diff.Blocks[blockIndex] : null;
        if (_shownCheckoutFile is { Root: { } root } file && block is not null && ReferenceEquals(block, _shownCheckoutBlock))
            return (root, file.Path, row + 1);

        if (_shownReview is not { Workspace: { } review, Diff: { } diff, ActivePage: { IsOverview: false, IsDirectory: false } page })
            return null;
        // The PR's worktree when there is one, since its files match the head; otherwise the repository's checkout.
        var checkout = diff.Worktree ?? (review.HasCheckout ? review.Directory : null);
        if (checkout is null)
            return null;

        var line = block switch
        {
            DiffBlock lines when row < lines.Lines.Count => lines.Lines[row].RightNumber ?? lines.Lines[row].LeftNumber ?? 1,
            CodeBlock => row + 1,
            _ => 1,
        };
        // The page's path is flattened onto one line for display; the file is at the head side's real path.
        var head = page.Blocks.FirstOrDefault(block => ReviewDiffPaths.Change(block) != FileChange.Deleted);
        return (checkout, (head is null ? null : ReviewDiffPaths.HeadPath(head)) ?? page.Path, line);
    }

    private bool OpenInNeovim()
    {
        if (!IsWorkspaceShown)
            return false;

        if (CurrentLocalFile() is not { } target)
        {
            Status.Text = "Open a file from a local checkout to edit it in Neovim.";
            return true;
        }

        if (CheckoutPaths.Resolve(target.Root, target.Path) is null)
        {
            Status.Text = $"{target.Path} isn't inside {target.Root}.";
            return true;
        }

        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "wt.exe" : "x-terminal-emulator")
        {
            WorkingDirectory = target.Root,
        };
        var editor = new[] { "nvim", $"+{target.Line}", "--", target.Path.Replace('\\', '/') };
        string[] arguments = OperatingSystem.IsWindows() ? ["new-tab", "--startingDirectory", ".", .. editor] : ["-e", .. editor];
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        try
        {
            using var terminal = Process.Start(start);
            Status.Text = $"Opened {target.Path}:{target.Line} in Neovim.";
        }
        catch (Win32Exception error)
        {
            Status.Text = $"Couldn't start Neovim in a terminal: {error.Message}";
        }

        return true;
    }
}
