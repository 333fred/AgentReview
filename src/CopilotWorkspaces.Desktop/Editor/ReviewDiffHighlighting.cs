using System.Text;
using System.Text.Json;
using System.Xml;
using CopilotWorkspaces.Core;
using CopilotWorkspaces.Core.Language;

namespace CopilotWorkspaces.Desktop.Editor;

internal sealed record DiffHighlight(
    IReadOnlyDictionary<int, List<SyntaxSpan>> Left,
    IReadOnlyDictionary<int, List<SyntaxSpan>> Right);

internal static class ReviewDiffHighlighting
{
    public static async Task<(Dictionary<DiffBlock, DiffHighlight> Files, string? Notice)> HighlightAsync(
        ReviewService reviews, PullRequestDiff review, IReadOnlyList<SurfaceBlock> blocks,
        LanguageWorkspace? language, CancellationToken token)
    {
        var files = new Dictionary<DiffBlock, DiffHighlight>();
        var unsupported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var notices = new HashSet<string>(StringComparer.Ordinal);
        var semanticUnavailable = false;
        var treeSitterUnavailable = false;
        foreach (var block in blocks.OfType<DiffBlock>())
        {
            token.ThrowIfCancellationRequested();
            var left = await HighlightSide(block, right: false).ConfigureAwait(false);
            var right = await HighlightSide(block, right: true).ConfigureAwait(false);
            files.Add(block, new(left, right));
        }

        return (files, notices.Count == 0 ? null : string.Join(" · ", notices));

        async Task<Dictionary<int, List<SyntaxSpan>>> HighlightSide(DiffBlock block, bool right)
        {
            var path = ReviewDiffPaths.SidePath(block, right);
            if (path is null)
            {
                return [];
            }

            var rows = block.SourceLines.Select((line, index) => (Index: index,
                    Number: right ? line.RightNumber : line.LeftNumber, Text: right ? line.Right : line.Left))
                .Where(row => row.Number.HasValue).ToArray();
            if (rows.Length == 0)
            {
                return [];
            }

            var extension = Path.GetExtension(path);
            var languageKey = extension.Length > 0 ? extension : Path.GetFileName(path);
            if (language is not null && right && review.Worktree is { } worktree && !semanticUnavailable
                && LanguageServerDefinition.For(path) is { } server)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                try
                {
                    if (!await reviews.IsCheckedOutAsync(worktree, review.LocalHead ?? review.Head, timeout.Token).ConfigureAwait(false))
                        throw new CommandException("The worktree is no longer at the pull request revision.");

                    // The right side is the file's buffer when it's attached, else the file on disk or at the head, in
                    // the form editor buffers keep text so an unchanged open buffer answers for it.
                    var source = block.File is { } buffer ? buffer.Document.Current.Text
                        : EditorText(review.IsWorkingTree
                            ? await ReviewService.ReadWorkingTreeFileAsync(worktree, path, timeout.Token).ConfigureAwait(false)
                            : await reviews.ReadCommitFileAsync(worktree, review.Head, path, timeout.Token).ConfigureAwait(false));
                    var lines = source.Split('\n');
                    if (source.Length > WorkspaceFiles.MaximumFileBytes || source.Contains('\0'))
                    {
                        notices.Add($"A file exceeds the {server.Name} highlighting limit; using syntax highlighting for its lines.");
                    }
                    else if (!rows.All(row => row.Number is > 0 && row.Number <= lines.Length && lines[row.Number.Value - 1] == row.Text))
                    {
                        notices.Add($"The diff does not match the local source; using syntax highlighting for {Path.GetFileName(path)}.");
                    }
                    else
                    {
                        await language.Ready.WaitAsync(timeout.Token).ConfigureAwait(false);
                        var semantic = await SemanticTokens.RequestAsync(language, path, server.LanguageId, source, timeout.Token)
                            .ConfigureAwait(false);
                        if (semantic is null)
                        {
                            notices.Add($"{Path.GetFileName(path)} is open with other text; using syntax highlighting for this version.");
                        }
                        else
                        {
                            var projected = Project(rows.Select(row => (row.Index, row.Number!.Value - 1, row.Text)), semantic);
                            if (projected.Count > 0)
                                return projected;
                            notices.Add($"{server.Name} returned no semantic tokens; using syntax highlighting where available.");
                        }
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    semanticUnavailable = true;
                    notices.Add($"{server.Name} highlighting timed out; using syntax highlighting where available.");
                }
                catch (Exception error) when (error is CommandException or IOException or JsonException or InvalidDataException
                    or UnauthorizedAccessException)
                {
                    semanticUnavailable = true;
                    notices.Add($"{server.Name} highlighting unavailable: {FirstLine(error.Message)}");
                }
            }

            if (RoslynHighlighting.Supports(path))
            {
                // Each run of adjacent lines parses alone, so a string or #if left open where a hunk ends can't color the next.
                var highlighted = new Dictionary<int, List<SyntaxSpan>>();
                for (var first = 0; first < rows.Length;)
                {
                    var end = first + 1;
                    while (end < rows.Length && rows[end].Number == rows[end - 1].Number + 1)
                        end++;
                    var run = rows[first..end];
                    var spans = RoslynHighlighting.Highlight(path, string.Join('\n', run.Select(row => row.Text)), token);
                    foreach (var (row, spansOfRow) in Project(run.Select((row, line) => (row.Index, line, row.Text)), spans))
                        highlighted[row] = spansOfRow;
                    first = end;
                }

                return highlighted;
            }

            if (treeSitterUnavailable || unsupported.Contains(languageKey))
            {
                return [];
            }

            using var syntaxTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            syntaxTimeout.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                // The patch lacks unchanged text between hunks; preserve that break without fabricating source lines.
                var text = new StringBuilder();
                var map = new List<(int Index, int Line, string Text)>();
                int? previous = null;
                var lineIndex = 0;
                foreach (var row in rows)
                {
                    syntaxTimeout.Token.ThrowIfCancellationRequested();
                    if (previous is not null && row.Number != previous + 1)
                    {
                        text.Append('\n');
                        lineIndex++;
                    }

                    map.Add((row.Index, lineIndex++, row.Text));
                    text.Append(row.Text).Append('\n');
                    previous = row.Number;
                }

                if (text.Length > WorkspaceFiles.MaximumFileBytes)
                {
                    notices.Add("Some diffs exceed the Tree-sitter highlighting limit.");
                    return [];
                }

                var syntax = await SyntaxHighlighting.TreeSitterAsync(path, text.ToString(), syntaxTimeout.Token)
                    .ConfigureAwait(false);
                return Project(map, syntax);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                treeSitterUnavailable = true;
                notices.Add("Tree-sitter highlighting timed out.");
            }
            catch (CommandException error)
            {
                treeSitterUnavailable = error.InnerException is System.ComponentModel.Win32Exception;
                unsupported.Add(languageKey);
                notices.Add($"Tree-sitter highlighting unavailable: {FirstLine(error.Message)}");
            }
            catch (Exception error) when (error is IOException or XmlException or InvalidDataException or UnauthorizedAccessException)
            {
                unsupported.Add(languageKey);
                notices.Add($"Tree-sitter highlighting unavailable: {FirstLine(error.Message)}");
            }

            return [];
        }
    }

    private static Dictionary<int, List<SyntaxSpan>> Project(IEnumerable<(int Index, int Line, string Text)> rows,
        IReadOnlyDictionary<int, List<SyntaxSpan>> spans)
    {
        var result = new Dictionary<int, List<SyntaxSpan>>();
        foreach (var row in rows)
        {
            if (spans.TryGetValue(row.Line, out var line))
            {
                var matching = line.Where(span => span.Start >= 0 && span.Length > 0
                    && span.Start <= row.Text.Length - span.Length).ToList();
                if (matching.Count > 0)
                {
                    result[row.Index] = matching;
                }
            }
        }

        return result;
    }

    internal static bool HasCSharpHead(DiffBlock block) =>
        string.Equals(Path.GetExtension(ReviewDiffPaths.SidePath(block, right: true)), ".cs", StringComparison.OrdinalIgnoreCase);

    private static string FirstLine(string text) => text.Split('\n', 2)[0].TrimEnd('\r');

    /// <summary>Text as <see cref="LocalTextFile"/> loads it into a buffer: LF line breaks, without the final one.</summary>
    private static string EditorText(string text)
    {
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return text.EndsWith('\n') ? text[..^1] : text;
    }
}
