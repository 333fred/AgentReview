using AgentReview.Core;
using Avalonia.Threading;

namespace AgentReview.Desktop.Editor;

/// <summary>
/// Colors whole files shown as code: Roslyn's syntax for C# and Visual Basic, Tree-sitter for the rest, and the
/// language server's semantic tokens when the buffer is open in a trusted checkout's server. One pass runs per buffer
/// at a time; edits made meanwhile start another when it finishes, so typing never queues up passes.
/// </summary>
internal static class CodeHighlighter
{
    /// <summary>Raised on the UI thread when a block's colors change, so surfaces showing it repaint.</summary>
    public static event Action<CodeBlock>? Changed;

    /// <summary>Starts highlighting the block's current text unless its colors are current or already being made.</summary>
    public static void Request(CodeBlock block, RunCommand? run = null)
    {
        if (block.LanguagePath is not { } path || block.HighlightUnsupported || block.HighlightedRevision == block.Document.Revision)
            return;
        if (block.Highlighting)
        {
            block.HighlightAgain = true;
            return;
        }

        block.Highlighting = true;
        block.HighlightAgain = false;
        var revision = block.Document.Revision;
        var text = block.Document.Current.Text;
        var semantic = block.Semantic;
        _ = RunAsync();

        async Task RunAsync()
        {
            IReadOnlyDictionary<int, List<SyntaxSpan>>? spans = null;
            var unsupported = false;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            if (semantic is not null)
            {
                try
                {
                    spans = await semantic(text, timeout.Token);
                }
                catch (Exception error) when (error is CommandException or OperationCanceledException or IOException
                    or InvalidDataException or System.Text.Json.JsonException)
                {
                    // Syntax colors stand in until the server answers.
                }
            }

            if (spans is not { Count: > 0 } && text.Length <= WorkspaceFiles.MaximumFileBytes && !text.Contains('\0'))
            {
                try
                {
                    spans = await Task.Run(() => SyntaxHighlighting.HighlightAsync(path, text, timeout.Token, run), timeout.Token);
                }
                catch (CommandException)
                {
                    // No grammar, or no Tree-sitter: the file stays plain rather than retrying on every edit.
                    unsupported = true;
                }
                catch (Exception error) when (error is OperationCanceledException or IOException or InvalidDataException
                    or System.Xml.XmlException or UnauthorizedAccessException)
                {
                }
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                block.Highlighting = false;
                block.HighlightUnsupported |= unsupported;
                if (spans is not null)
                {
                    block.Syntax = spans;
                    Changed?.Invoke(block);
                }

                block.HighlightedRevision = revision;
                if (block.HighlightAgain || block.Document.Revision != revision)
                    Request(block, run);
            });
        }
    }

    /// <summary>Highlights the block again, as when its language server has finished loading.</summary>
    public static void Invalidate(CodeBlock block)
    {
        block.HighlightedRevision = -1;
        Request(block);
    }
}
