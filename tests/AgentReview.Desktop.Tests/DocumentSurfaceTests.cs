using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AgentReview.Core;
using AgentReview.Core.Text;
using AgentReview.Desktop.Editor;
using AgentReview.Desktop.Palette;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: DoNotParallelize]

namespace AgentReview.Desktop.Tests;

public sealed class TestBootstrap
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

[TestClass]
public sealed partial class DocumentSurfaceTests
{
    private static HeadlessUnitTestSession s_session = null!;

    [ClassInitialize]
    public static void Initialize(TestContext _) => s_session = HeadlessUnitTestSession.StartNew(typeof(TestBootstrap));

    [ClassCleanup]
    public static async Task Cleanup() => await s_session.DisposeAsync();

    /// <summary>A stand-in for GitHub's id for the repository with this <c>host/owner/name</c>.</summary>
    private static GitHubRepositoryKey RepositoryKey(string repository)
    {
        var hash = 2166136261u;
        foreach (var c in repository.ToLowerInvariant())
            hash = (hash ^ c) * 16777619u;
        return new(repository[..repository.IndexOf('/')], (hash & int.MaxValue) + 1L);
    }

    /// <summary>gh's answer to looking up a repository by <c>repos/owner/name</c>, as one cataloged with <see cref="RepositoryKey"/>.</summary>
    private static Task<string> Cataloged(string path) => path.StartsWith("repos/", StringComparison.Ordinal)
        ? Task.FromResult($"{RepositoryKey("github.com/" + path["repos/".Length..]).Id}\n{path["repos/".Length..]}\n")
        : Task.FromException<string>(new CommandException("Not Found (HTTP 404)"));

    /// <summary>The record with GitHub's id for its repository, as one cataloged online has.</summary>
    private static RepositoryRecord Verified(RepositoryRecord repository) =>
        repository with { GitHubId = RepositoryKey(repository.Slug!).Id };

    /// <summary>
    /// gh's answer to looking a github.com repository up by <c>repos/owner/name</c> or <c>repositories/id</c>, from
    /// repositories by id. A name no repository has now still finds the one in <paramref name="redirects"/>, as GitHub
    /// redirects a renamed repository's old name.
    /// </summary>
    private static Task<string> FindRepository(string path, IReadOnlyDictionary<long, string> names,
        IReadOnlyDictionary<string, long>? redirects = null)
    {
        long? id = path.StartsWith("repositories/", StringComparison.Ordinal) ? long.Parse(path["repositories/".Length..])
            : names.Where(pair => string.Equals(pair.Value, path["repos/".Length..], StringComparison.OrdinalIgnoreCase))
                .Select(pair => (long?)pair.Key).FirstOrDefault()
                ?? (redirects?.TryGetValue(path["repos/".Length..], out var old) == true ? old : null);
        return id is { } found && names.TryGetValue(found, out var name) ? Task.FromResult($"{found}\n{name}\n")
            : Task.FromException<string>(new CommandException("gh: Not Found (HTTP 404)"));
    }

    [TestMethod]
    public Task SelectionStartsInTheBlankSpacePastAShortLine() => s_session.Dispatch(() =>
    {
        var text = new SelectableTextBlock { Text = "short", TextWrapping = TextWrapping.Wrap };
        var window = new Window { Width = 400, Height = 100, Content = new Border { Padding = new(10), Child = text } };
        window.Show();
        try
        {
            Pump();
            var y = text.TranslatePoint(new(0, text.Bounds.Height / 2), window)!.Value.Y;
            window.MouseDown(new(300, y), MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(new(11, y), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new(11, y), MouseButton.Left, RawInputModifiers.None);
            Assert.AreEqual("short", text.SelectedText);
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task LargeSourceOnlyRendersAndRetainsViewportLines() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        var code = new CodeBlock("large.cs", string.Join('\n', Enumerable.Range(0, 100_000).Select(i => $"line {i}")));
        surface.SetBlocks([code]);
        var window = Show(surface);
        try
        {
            Pump();
            Assert.IsGreaterThan(2_000_000, surface.Extent.Height);
            Assert.IsTrue(surface.RenderedLines is > 0 and < 50, $"Rendered {surface.RenderedLines}");
            surface.Offset = new(0, 1_000_000);
            Pump();
            Assert.IsTrue(surface.RenderedLines is > 0 and < 50, $"Rendered {surface.RenderedLines}");
            Assert.IsLessThan(80, surface.CachedLines);
            surface.Focus();
            window.KeyPress(Key.Z, RawInputModifiers.None, default, null);
            window.KeyPress(Key.A, RawInputModifiers.None, default, null);
            Pump();
            Assert.IsTrue(code.IsCollapsed);
            Assert.IsLessThan(100, surface.Extent.Height);
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ReadOnlySurfaceTakesVimMotionsSearchAndDiffSides() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        var diff = new DiffBlock("f.cs", [new ProjectedDiffLine("old text", "new text", 1, 1, DiffKind.Removed, DiffKind.Added)]);
        surface.SetBlocks([new CodeBlock("a.cs", "alpha beta\ngamma"), new ProseBlock("Agent", "first line\nsecond words"), diff]);
        var window = Show(surface);
        var messages = new List<string>();
        surface.StatusChanged += messages.Add;
        try
        {
            surface.Focus();
            KeyInput.Send(surface, "wve");
            Assert.AreEqual("beta", surface.GetSelectedText());

            KeyInput.Send(surface, "<Esc>/sec<CR>ve");
            Assert.AreEqual((1, 0), surface.CursorPosition);
            Assert.AreEqual("second", surface.GetSelectedText(), "Prose lines are buffer lines.");
            KeyInput.Send(surface, "<Esc>V");
            Assert.AreEqual("second words", surface.GetSelectedText(), "Line selection in prose takes only its lines.");

            KeyInput.Send(surface, "<Esc>G0ve");
            Assert.AreEqual("new", surface.GetSelectedText(), "Diffs read the right side first.");
            KeyInput.Send(surface, "<Esc><C-w>h0ve");
            Assert.AreEqual("old", surface.GetSelectedText());

            KeyInput.Send(surface, "<Esc>x");
            Assert.AreEqual("This text is read-only.", messages[^1]);
            Assert.AreEqual("old text", diff.Lines[0].Left);

            KeyInput.Send(surface, "<Esc>;2<CR>0ve");
            Assert.AreEqual("gamma", surface.GetSelectedText(), "; opens the command line, where a number goes to that line.");
            KeyInput.Send(surface, "<Esc>:w");
            Assert.AreEqual(":w", messages[^1], "The command line shows in the status bar as it's typed.");
            KeyInput.Send(surface, "<CR>");
            Assert.AreEqual("This text is read-only.", messages[^1]);
            KeyInput.Send(surface, ":g/a/d<CR>");
            Assert.AreEqual("This text is read-only.", messages[^1]);
            KeyInput.Send(surface, ":frob<CR>");
            Assert.AreEqual("Not an editor command: frob", messages[^1]);
            KeyInput.Send(surface, ":noh<Esc>");
            Assert.AreEqual("", messages[^1], "Cancelling clears the command line.");

            surface.SetBlocks([new DiffBlock("empty.cs", [])]);
            KeyInput.Send(surface, "vl<C-c>");
            Assert.AreEqual("No", surface.GetSelectedText(), "An empty diff's message is a line like any other.");
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);
    [TestMethod]
    public Task SelectionCrossesBlocksAndDraftsKeepNativeTextInput() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        var draft = new DraftBlock("Review");
        surface.SetBlocks([new CodeBlock("file.cs", "one\ntwo"), new ProseBlock("Agent", "assistant"), draft]);
        var window = Show(surface);
        try
        {
            surface.Focus();
            KeyInput.Send(surface, "Vjj");
            Assert.AreEqual(string.Join(Environment.NewLine, "one", "two", "assistant"), surface.GetSelectedText());
            surface.SetBlocks([.. surface.Blocks, new ProseBlock("Another message", "appended")], preservePosition: true);
            Assert.AreEqual(string.Join(Environment.NewLine, "one", "two", "assistant"), surface.GetSelectedText());
            KeyInput.Send(surface, "<Esc>j");
            window.KeyPress(Key.Enter, RawInputModifiers.None, default, null);
            window.KeyTextInput("Native draft");
            Assert.AreEqual("Native draft", draft.Document.Text);
            window.KeyPress(Key.Escape, RawInputModifiers.None, default, null);
            var editor = surface.GetVisualDescendants().OfType<DraftEditor>().Single();
            Assert.AreEqual(AgentReview.Core.Editing.VimMode.Normal, editor.Vim.Mode, "Esc leaves Insert mode first.");
            window.KeyPress(Key.Escape, RawInputModifiers.None, default, null);
            window.KeyPress(Key.K, RawInputModifiers.None, default, null);
            Assert.AreEqual((1, 0), surface.CursorPosition);
            Assert.AreEqual("", surface.GetSelectedText());
            Assert.AreEqual("Native draft", draft.Document.Text);
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task StreamingAboveTheViewportKeepsTheVisibleSourceAnchored() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        var message = new ProseBlock("Agent", new string('a', 1000));
        var code = new CodeBlock("file.cs", string.Join('\n', Enumerable.Repeat("source", 100)));
        surface.SetBlocks([message, code]);
        var window = Show(surface);
        try
        {
            Pump();
            surface.ScrollToBlock(code);
            Pump();
            var oldOffset = surface.Offset.Y;
            var oldExtent = surface.Extent.Height;
            message.Document.Insert(message.Document.TextLength, new string('b', 2000));
            surface.ContentChanged(message);
            Pump();
            Assert.AreEqual(surface.Extent.Height - oldExtent, surface.Offset.Y - oldOffset, 0.1);
            Assert.AreEqual((1, 0), surface.CursorPosition);

            surface.SetBlocks([code, message]);
            surface.Offset = new(0, surface.Extent.Height);
            Pump();
            message.Document.Insert(message.Document.TextLength, "\nMore streamed text.");
            surface.ContentChanged(message, followTail: true);
            Pump();
            Assert.AreEqual(surface.Extent.Height - surface.Viewport.Height, surface.Offset.Y, 0.1);
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CopyPreservesLeadingEmptySourceLines() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        surface.SetBlocks([new CodeBlock("file.cs", "\none")]);
        var window = Show(surface);
        try
        {
            surface.Focus();
            KeyInput.Send(surface, "Vj");
            Assert.AreEqual(Environment.NewLine + "one", surface.GetSelectedText());
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task TranscriptRendersFencedCodeBetweenProseBlocks() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        surface.SetBlocks(DocumentComposition.Transcript(
        [
            new SessionMessage(false, "Show the example."),
            new SessionMessage(true, "For example:\r\n````markdown\r\n```cs\r\n  int answer = 42;\r\n```\r\n````\r\nAnd that's it."),
        ]));
        var window = Show(surface);
        try
        {
            Pump();
            Assert.HasCount(4, surface.Blocks);
            var code = (CodeBlock)surface.Blocks[2];
            Assert.AreEqual("markdown", code.Title);
            surface.ScrollToBlock(code);
            surface.Focus();
            KeyInput.Send(surface, "Vjj");
            Assert.AreEqual(string.Join(Environment.NewLine, "```cs", "  int answer = 42;", "```"),
                surface.GetSelectedText());
            Assert.AreEqual("And that's it.", surface.Blocks[3].GetRow(0));
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ConsecutiveRepliesShareOneHeadingAndActivityStaysInSequence() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        var window = Show(surface);
        try
        {
            surface.SetBlocks(DocumentComposition.Transcript(
            [
                new SessionMessage(false, "Check this."),
                new SessionThinking(),
                new SessionMessage(true, "First reply."),
                new SessionTool("Read source", true),
                new SessionMessage(true, "Second reply."),
            ]));
            Pump();
            var groupedHeight = surface.Extent.Height;
            CollectionAssert.AreEqual(new[] { "Check this.", "Thinking", "First reply.", "1 tool call", "Second reply." },
                surface.Blocks.Select(block => block.IsCollapsed ? block.Title : block.GetRow(0)).ToArray());

            surface.SetBlocks(DocumentComposition.Transcript(
            [
                new SessionMessage(false, "Check this."),
                new SessionThinking(),
                new SessionMessage(false, "First reply."),
                new SessionTool("Read source", true),
                new SessionMessage(true, "Second reply."),
            ]));
            Pump();
            Assert.IsGreaterThan(groupedHeight, surface.Extent.Height);
            Assert.HasCount(2, surface.Blocks.Where(block => block.Transcript?.Speaker == "Copilot").ToArray());
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task UserMessageHasNoHeadingAndDraggingSelectsOnlyTheDraggedText() => s_session.Dispatch(() =>
    {
        const string message = "Alpha bravo charlie";
        var surface = new DocumentSurface();
        surface.SetBlocks(DocumentComposition.Transcript([new SessionMessage(false, message)]));
        var window = Show(surface);
        try
        {
            Pump();
            var user = surface.Blocks.Single();
            Assert.IsNull(user.Transcript?.Speaker);
            using var layout = new TextLayout(message, Typeface.Default, 14, Brushes.White, lineHeight: 21);
            var region = surface.GetSectionBounds(0);
            var start = AtColumn(6);
            var end = AtColumn(11);

            window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(start, MouseButton.Left, RawInputModifiers.None);
            Assert.AreEqual("", surface.GetSelectedText());

            window.MouseDown(end, MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(start, RawInputModifiers.LeftMouseButton);
            window.MouseUp(start, MouseButton.Left, RawInputModifiers.None);
            Assert.AreEqual("bravo", surface.GetSelectedText());

            window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(start, MouseButton.Left, RawInputModifiers.None);
            Assert.AreEqual("", surface.GetSelectedText());

            Point AtColumn(int column) =>
                surface.TranslatePoint(new Point(region.Left + layout.HitTestTextPosition(column).X,
                    region.Top + layout.Height / 2), window)!.Value;
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DraggingAcrossCodeCopiesOriginalTabAndPartialLastLine() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        surface.SetBlocks([new CodeBlock("source", "\talpha\nbeta gamma")]);
        var window = Show(surface);
        try
        {
            Pump();
            var section = surface.GetSectionBounds(0);
            using var layout = new TextLayout("beta gamma", Typeface.Default, 13, Brushes.White, lineHeight: 21);
            var start = At(section.Left + 58, section.Top + 54);
            var end = At(section.Left + 58 + layout.HitTestTextPosition(4).X, section.Top + 54 + layout.Height);

            window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(start, MouseButton.Left, RawInputModifiers.None);
            Assert.AreEqual("", surface.GetSelectedText());

            window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left, RawInputModifiers.None);
            Assert.AreEqual("\talpha" + Environment.NewLine + "beta", surface.GetSelectedText());

            Point At(double x, double y) => surface.TranslatePoint(new Point(x, y), window)!.Value;
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task UserCardHasEqualPaddingAroundProseAndFencedCode() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        surface.SetBlocks(DocumentComposition.Transcript(
            [new SessionMessage(false, "Before\n```cs\nint answer = 42;\n```\nAfter")]));
        var window = Show(surface);
        try
        {
            Pump();
            var first = surface.GetUserCardSegmentBounds(0);
            var last = surface.GetUserCardSegmentBounds(2);
            var verticalPadding = surface.GetSectionBounds(0).Top - first.Top;
            Assert.IsGreaterThan(0, verticalPadding);
            Assert.AreEqual(verticalPadding, last.Bottom - surface.GetSectionBounds(2).Bottom);
            Assert.AreEqual(first.Top, surface.Extent.Height - last.Bottom);

            for (var index = 0; index < surface.Blocks.Count; index++)
            {
                var card = surface.GetUserCardSegmentBounds(index);
                var content = surface.GetSectionBounds(index);
                Assert.AreEqual(verticalPadding, content.Left - card.Left);
                Assert.AreEqual(verticalPadding, card.Right - content.Right);
                if (index > 0)
                {
                    Assert.AreEqual(surface.GetUserCardSegmentBounds(index - 1).Bottom, card.Top);
                }
            }
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task TranscriptSectionsKeepTheSameGapWhenExpandingActivity() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        surface.SetBlocks(DocumentComposition.Transcript(
        [
            new SessionTool("Read source", true, Output: "int answer = 42;"),
            new SessionMessage(true, "Here is the result:\n```cs\nint answer = 42;\n```\nDone."),
        ]));
        var window = Show(surface);
        try
        {
            Pump();
            var gap = surface.GetSectionBounds(1).Top - surface.GetSectionBounds(0).Bottom;
            Assert.IsGreaterThan(0, gap);
            surface.Focus();
            window.KeyPress(Key.Enter, RawInputModifiers.None, default, null);
            window.KeyPress(Key.J, RawInputModifiers.None, default, null);
            window.KeyPress(Key.Enter, RawInputModifiers.None, default, null);
            Pump();

            Assert.HasCount(6, surface.Blocks);
            for (var index = 1; index < surface.Blocks.Count; index++)
            {
                Assert.AreEqual(gap, surface.GetSectionBounds(index).Top - surface.GetSectionBounds(index - 1).Bottom);
            }
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ActivityGroupsAndTheirOutputCanBeExpandedSeparately() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        surface.SetBlocks(DocumentComposition.Transcript(
        [
            new SessionThinking(Summary: "Checked the example."),
            new SessionTool("Read source", true, "read", "int answer = 42;\nDone"),
            new SessionTool("Run tests", false),
            new SessionMessage(true, "I'll check the failure."),
            new SessionTool("Inspect log", true),
            new SessionTool("Run tests again", true),
        ]));
        var window = Show(surface);
        try
        {
            Pump();
            var collapsedHeight = surface.Extent.Height;
            Assert.HasCount(3, surface.Blocks);
            Assert.IsTrue(surface.Blocks[0].IsCollapsed);
            Assert.IsTrue(surface.Blocks[2].IsCollapsed);
            Assert.AreEqual("", surface.GetSelectedText());

            var header = surface.TranslatePoint(new Point(80, 50), window)!.Value;
            window.MouseDown(header, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(header, MouseButton.Left, RawInputModifiers.None);
            Pump();
            Assert.IsFalse(surface.Blocks[0].IsCollapsed);
            Assert.IsGreaterThan(collapsedHeight, surface.Extent.Height);
            CollectionAssert.AreEqual(new[]
            {
                "Thinking · 2 tool calls", "Thinking", "Completed: Read source (read)", "Failed: Run tests", "", "2 tool calls",
            }, surface.Blocks.Select(block => block.Title).ToArray());
            Assert.IsTrue(surface.Blocks.Skip(1).Take(3).All(block => block.IsCollapsed));

            window.KeyPress(Key.J, RawInputModifiers.None, default, null);
            window.KeyPress(Key.Enter, RawInputModifiers.None, default, null);
            window.KeyPress(Key.J, RawInputModifiers.None, default, null);
            Assert.AreEqual((2, 0), surface.CursorPosition);
            window.KeyPress(Key.J, RawInputModifiers.None, default, null);
            window.KeyPress(Key.Z, RawInputModifiers.None, default, null);
            window.KeyPress(Key.A, RawInputModifiers.None, default, null);
            window.KeyPress(Key.J, RawInputModifiers.None, default, null);
            Assert.AreEqual((4, 0), surface.CursorPosition);
            window.KeyPress(Key.J, RawInputModifiers.None, default, null);
            Assert.AreEqual((4, 1), surface.CursorPosition);
            window.KeyPress(Key.K, RawInputModifiers.None, default, null);
            window.KeyPress(Key.K, RawInputModifiers.None, default, null);
            window.KeyPress(Key.Enter, RawInputModifiers.None, default, null);
            Assert.AreEqual((3, 0), surface.CursorPosition);
            Assert.IsFalse(surface.Blocks.Any(block => block.GetRow(0) == "int answer = 42;"));
            Assert.IsTrue(surface.Blocks.Any(block => block.GetRow(0) == "Checked the example."));

            window.KeyPress(Key.G, RawInputModifiers.None, default, null);
            window.KeyPress(Key.G, RawInputModifiers.None, default, null);
            window.KeyPress(Key.Enter, RawInputModifiers.None, default, null);
            Assert.HasCount(3, surface.Blocks);
            Assert.AreEqual((0, 0), surface.CursorPosition);
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task UserMessageIslandWrapsProseNarrowerAndKeepsInlineCodeSelectable() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        var window = Show(surface);
        try
        {
            var prose = string.Join(' ', Enumerable.Repeat("a message that wraps", 75));
            var text = $"{prose}\n```cs\nint answer = 42;\n```";
            surface.SetBlocks(DocumentComposition.Transcript([new SessionMessage(true, text)]));
            Pump();
            var agentHeight = surface.Extent.Height;

            surface.SetBlocks(DocumentComposition.Transcript([new SessionMessage(false, text)]));
            Pump();
            Assert.IsGreaterThan(agentHeight, surface.Extent.Height);
            surface.Focus();
            window.KeyPress(Key.J, RawInputModifiers.None, default, null);
            Assert.AreEqual((1, 0), surface.CursorPosition);
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task UserIslandIsSixtyPixelsRightOfCopilotAndSixtyPixelsNarrower() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        surface.SetBlocks(DocumentComposition.Transcript([new SessionMessage(true, "Copilot.")]));
        var copilot = DocumentSurface.BlockLayout(surface.Blocks.Single(), 800);
        surface.SetBlocks(DocumentComposition.Transcript([new SessionMessage(false, "User.")]));
        var user = DocumentSurface.BlockLayout(surface.Blocks.Single(), 800);

        Assert.AreEqual(60, user.Left - copilot.Left);
        Assert.AreEqual(60, copilot.Width - user.Width);
        Assert.AreEqual(copilot.Left + copilot.Width, user.Left + user.Width);
        return Task.CompletedTask;
    }, TestContext.CancellationToken);

    [TestMethod]
    public void ReviewHighlightPathsHandleGitQuotingAndAbsentSides()
    {
        var rows = DiffProjection.Parse("""
            diff --git "a/a \303\251.cs" "b/a \303\251.cs"
            --- /dev/null
            +++ "b/a \303\251.cs"
            @@ -0,0 +1 @@
            +class C {}
            """);
        var block = DocumentComposition.Review(rows).Single();

        Assert.IsNull(ReviewDiffPaths.SidePath(block, right: false));
        Assert.AreEqual("a \u00e9.cs", ReviewDiffPaths.SidePath(block, right: true));
        Assert.AreEqual("a \u00e9.cs", ReviewDiffPaths.DisplayPath(block));
    }

    [TestMethod]
    [DataRow("diff --git a/odd b/path.png b/odd b/path.png\nBinary files differ", "odd b/path.png")]
    [DataRow("diff --git a/before.cs b/after.cs\nrename from before.cs\nrename to after.cs", "after.cs")]
    [DataRow("diff --git a/deleted.cs b/deleted.cs\n--- a/deleted.cs\n+++ /dev/null", "deleted.cs")]
    public void ReviewBrowserNamesFilesWithoutTextHunks(string patch, string path)
    {
        var block = DocumentComposition.Review(DiffProjection.Parse(patch)).Single();
        Assert.AreEqual(path, ReviewDiffPaths.DisplayPath(block));
    }

    [TestMethod]
    public Task MarkdownRendersSelectableContentWithoutActivatingMarkup() => s_session.Dispatch(() =>
    {
        var body = MarkdownContent.Render("""
            ## Build notes

            Run **this** `command` &amp; check [logs](https://example.com/logs).

            3. First
               - Nested

            - [x] Tested

            > Quoted text

            ```sh
            echo '<script>'
              indented
            ```

            | Name | State |
            | --- | --- |
            | Build | Passed |

            <script>alert('example')</script>
            ![Screenshot](https://example.com/image.png)
            """);
        var text = body.GetVisualDescendants().OfType<SelectableTextBlock>().ToArray();
        var heading = text.Single(block => block.Inlines?.Text == "Build notes");
        Assert.AreEqual(FontWeight.SemiBold, heading.FontWeight);
        var paragraph = text.Single(block => block.Inlines?.Text?.StartsWith("Run this", StringComparison.Ordinal) == true);
        Assert.AreEqual("Run this command & check logs (https://example.com/logs).", paragraph.Inlines!.Text);
        paragraph.SelectionStart = 0;
        paragraph.SelectionEnd = 8;
        Assert.AreEqual("Run this", paragraph.SelectedText);
        Assert.AreEqual("echo '<script>'\n  indented", text.Single(block => block.Classes.Contains("code")).Text);
        var rendered = text.Select(block => block.Text ?? block.Inlines?.Text).ToArray();
        CollectionAssert.IsSubsetOf(new[] { "3.", "Nested", "☑", "Tested", "Quoted text", "Passed" },
            rendered, string.Join(" | ", rendered));
        Assert.IsFalse(rendered.Any(line => line?.Contains("alert('example')", StringComparison.Ordinal) == true));
        CollectionAssert.Contains(rendered, "Screenshot (https://example.com/image.png)");
        Assert.IsFalse(body.GetVisualDescendants().OfType<Image>().Any());
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task HighlightedMarkdownFencePreservesSelectableCode() => s_session.Dispatch(() =>
    {
        List<MarkdownCodeFence> fences = [];
        var body = MarkdownContent.Render("""
            ```csharp
            string value = "<&>";

            return value;
            ```

            ```unknown
            leave plain
            ```
            """, fences: fences);
        var window = new Window { Content = body };
        window.Show();
        try
        {
            Assert.HasCount(1, fences);
            var fence = fences[0];
            const string expected = "string value = \"<&>\";\n\nreturn value;";
            Assert.AreEqual(expected, fence.Text.Text);
            fence.Text.SelectionStart = 0;
            fence.Text.SelectionEnd = 6;
            fence.Apply(new Dictionary<int, List<SyntaxSpan>>
            {
                [0] = [new(0, 6, SyntaxKind.Type), new(15, 5, SyntaxKind.String)],
                [2] = [new(0, 6, SyntaxKind.Keyword)],
            });
            Assert.AreEqual(expected, fence.Text.Inlines!.Text);
            Assert.AreEqual("string", fence.Text.SelectedText);
            var runs = fence.Text.Inlines.OfType<Avalonia.Controls.Documents.Run>().ToArray();
            Assert.AreNotEqual(runs.Single(run => run.Text == "string").Foreground,
                runs.Single(run => run.Text == "return").Foreground);
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task MarkdownRendersCopilotTableInsideHtmlDisclosure() => s_session.Dispatch(() =>
    {
        var body = MarkdownContent.Render("""
            <!-- ccr-overview-v2 -->

            <details>
            <summary><strong>What changed</strong></summary>

            | File | Description |
            | ---- | ----------- |
            | `src/Test.cs` | Adds a test. |
            </details>

            <table><tr><th>Build</th><td><strong>Passed</strong></td></tr></table>
            """.ReplaceLineEndings("\r\n"));
        var disclosure = body.Children.OfType<Expander>().Single();
        Assert.AreEqual("What changed", disclosure.Header);
        Assert.IsFalse(disclosure.IsExpanded);
        var table = TableGrid((StackPanel)disclosure.Content!);
        Assert.AreEqual(2, table.RowDefinitions.Count);
        Assert.AreEqual(2, table.ColumnDefinitions.Count);
        var file = (Border)table.Children.Single(cell => Grid.GetRow(cell) == 1 && Grid.GetColumn(cell) == 0);
        Assert.AreEqual("src/Test.cs", file.GetVisualDescendants().OfType<SelectableTextBlock>().Single().Inlines!.Text);

        var htmlTable = TableGrid(body);
        Assert.AreEqual(2, htmlTable.ColumnDefinitions.Count);
        var result = htmlTable.GetVisualDescendants().OfType<SelectableTextBlock>()
            .Single(block => block.Inlines?.Text == "Passed");
        Assert.AreEqual(FontWeight.Bold, result.Inlines!.OfType<Avalonia.Controls.Documents.Span>().Single().FontWeight);

        var window = new Window { Width = 600, Height = 400, Content = body };
        window.Show();
        try
        {
            disclosure.IsExpanded = true;
            Pump();
            Assert.IsTrue(disclosure.GetVisualDescendants().Contains(table));
            Assert.IsGreaterThan(0, file.Bounds.Width);
            Assert.IsGreaterThan(0, file.Bounds.Height);
        }
        finally
        {
            window.Close();
        }

        static Grid TableGrid(StackPanel panel) => (Grid)panel.Children.OfType<Border>()
            .Single(border => border.Classes.Contains("markdown-table")).Child!;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task PullRequestOpensOnOverviewAndSearchKeepsItReachable(bool patchAvailable) => s_session.Dispatch<bool>(async () =>
    {
        var service = new ReviewService((_, program, args, _) => Task.FromResult((program, args) switch
        {
            ("gh", ["pr", "view", "42", "--repo", "github.com/org/main", "--json", ..]) => """
                {
                  "baseRefOid":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                  "headRefOid":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                  "baseRefName":"main","headRefName":"topic","state":"OPEN","body":"**Fixes** the build.",
                  "labels":[{"name":"build"}],"reviewDecision":"APPROVED",
                  "latestReviews":[{"author":{"login":"dev"},"state":"APPROVED","body":""}],
                  "reviews":[{"author":{"login":"dev"},"state":"APPROVED","body":"Looks *good*.","submittedAt":"2026-12-15T01:00:00Z"}],
                  "comments":[{"author":{"login":"author"},"body":"Please **review**.","createdAt":"2026-12-15T00:00:00Z"}],
                  "statusCheckRollup":[
                    {"name":"Build","workflowName":"CI","status":"COMPLETED","conclusion":"SUCCESS"},
                    {"context":"external-ci","state":"PENDING"}
                  ]
                }
                """,
            ("git", ["worktree", "list", "--porcelain", "-z"]) => "",
            ("gh", ["pr", "diff", "42", ..]) when patchAvailable => """
                diff --git a/docs/logo.png b/docs/logo.png
                Binary files differ
                diff --git a/build/tool b/build/tool
                old mode 100644
                new mode 100755
                diff --git a/src/app.txt b/src/app.txt
                index 1111111..2222222 100644
                --- a/src/app.txt
                +++ b/src/app.txt
                @@ -2 +2 @@
                -old
                +new
                """,
            ("gh", ["pr", "diff", "42", ..]) => throw new CommandException("GitHub patch unavailable."),
            ("gh", ["api", "--hostname", "github.com", "user", "--jq", ".login"]) => "dev",
            ("git", ["show", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb:src/app.txt"]) =>
                throw new CommandException("Not a local object."),
            ("gh", ["api", "--hostname", "github.com", "-H", "Accept: application/vnd.github.raw",
                "repos/org/main/contents/src/app.txt?ref=bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"]) => "one\nnew\nthree\n",
            _ => throw new AssertFailedException($"Unexpected command: {program} {string.Join(' ', args)}"),
        }));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db")));
        try
        {
            await window.OpenPullRequestAsync(new("checkout", "origin", "github.com/org/main", [], []),
                new(42, "Fix the build", "author", false));
            var browser = window.FindControl<ListBox>("ReviewFiles")!;
            var search = window.FindControl<TextBox>("ReviewFileSearch")!;
            var surface = window.FindControl<DocumentSurface>("Diff")!;
            var overview = window.FindControl<ReviewOverviewView>("ReviewOverview")!;
            Assert.AreEqual("Overview", ((ReviewBrowserItem)browser.SelectedItem!).Label);
            Assert.AreEqual("Fix the build  #42", overview.FindControl<SelectableTextBlock>("TitleText")!.Inlines!.Text);
            var timeline = overview.FindControl<StackPanel>("TimelineItems")!;
            string[] TimelineText() => timeline.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Select(block => block.Text ?? block.Inlines?.Text ?? "").ToArray();
            CollectionAssert.Contains(TimelineText(), "Fixes the build.");
            var labels = overview.FindControl<WrapPanel>("LabelItems")!;
            var sidebarSize = new Size(250, double.PositiveInfinity);
            labels.Measure(sidebarSize);
            labels.Arrange(new Rect(0, 0, sidebarSize.Width, labels.DesiredSize.Height));
            var label = labels.Children.OfType<Border>().Single();
            Assert.AreEqual("build", ((SelectableTextBlock)label.Child!).Text);
            Assert.IsGreaterThan(0.0, label.Bounds.Width);
            Assert.IsGreaterThan(0.0, label.Bounds.Height);
            var reviewer = overview.FindControl<StackPanel>("ReviewerItems")!.Children.OfType<Grid>().Single();
            Assert.AreEqual("dev", reviewer.Children.OfType<SelectableTextBlock>().Single().Text);
            Assert.AreEqual("Approved", ToolTip.GetTip(reviewer.Children.OfType<TextBlock>().Single(block => block is not SelectableTextBlock)));
            var shown = string.Join('\n', TimelineText());
            StringAssert.Contains(shown, "CI / Build · success");
            StringAssert.Contains(shown, "external-ci · pending");
            CollectionAssert.IsSubsetOf(new[] { "Please review.", "Looks good." }, TimelineText());
            Assert.IsTrue(overview.IsVisible);

            if (!patchAvailable)
            {
                CollectionAssert.AreEqual(new[] { "Overview" }, Labels());
                Assert.AreEqual("Couldn't load changed files.", window.FindControl<TextBlock>("ReviewFilesHint")!.Text);
                Assert.AreEqual("GitHub patch unavailable.", window.FindControl<TextBlock>("Status")!.Text);
                Assert.IsTrue(overview.IsVisible);
                return true;
            }

            CollectionAssert.AreEqual(new[] { "Overview", "build", "tool", "docs", "logo.png", "src", "app.txt" }, Labels());
            CollectionAssert.AreEqual(new[] { "", "", "M", "", "M", "", "M" },
                browser.Items.Cast<ReviewBrowserItem>().Select(item => item.Marker).ToArray());
            CollectionAssert.AreEqual(new[] { false, true, false, true, false, true, false },
                browser.Items.Cast<ReviewBrowserItem>().Select(item => item.IsDirectory).ToArray());
            Open(5);
            CollectionAssert.AreEqual(new[] { "Overview", "build", "tool", "docs", "logo.png", "src" }, Labels());
            Assert.AreEqual("src", ((ReviewBrowserItem)browser.SelectedItem!).Path);
            Open(5);
            Open(6);
            var file = (DiffBlock)surface.Blocks.Single();
            Assert.IsTrue(file.IsWholeFile);
            CollectionAssert.AreEqual(new (string, int?, string, int?)[] { ("one", 1, "one", 1), ("old", 2, "new", 2), ("three", 3, "three", 3) },
                file.Lines.Select(line => (line.Left, line.LeftNumber, line.Right, line.RightNumber)).ToArray());
            var viewBar = window.FindControl<StackPanel>("DiffViewBar")!;
            Assert.IsTrue(viewBar.IsVisible);
            Toggle("InlineToggle");
            Assert.IsTrue(file.IsInline);
            Assert.AreSame(file, surface.Blocks.Single());
            CollectionAssert.AreEqual(new (int?, int?)[] { (1, 1), (2, null), (null, 2), (3, 3) },
                file.Lines.Select(line => (line.LeftNumber, line.RightNumber)).ToArray());
            Toggle("WhitespaceToggle");
            Assert.IsTrue(surface.ShowWhitespace);
            Toggle("InlineToggle");
            Assert.IsFalse(file.IsInline);
            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            Assert.IsTrue(dock.IsShown(ReviewWindow.Panes.Files), "A shown pull request gives the file list its pane.");
            search.Text = "DOCS/";
            Pump();
            CollectionAssert.AreEqual(new[] { "Overview", "docs", "logo.png" }, Labels());
            Open(2);
            Assert.AreEqual("docs/logo.png", surface.Blocks.Single().Title);
            Assert.AreEqual("Binary file changed.", surface.Blocks.Single().GetRow(0));

            search.Text = "no match";
            Pump();
            CollectionAssert.AreEqual(new[] { "Overview" }, Labels());
            Assert.IsInstanceOfType<DiffBlock>(surface.Blocks.Single());
            Open(0);
            Assert.IsTrue(overview.IsVisible);
            Assert.IsFalse(window.FindControl<ScrollViewer>("DiffScroll")!.IsVisible);
            Assert.IsFalse(viewBar.IsVisible);
            return true;

            void Toggle(string name)
            {
                var toggle = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>(name)!;
                toggle.IsChecked = !toggle.IsChecked;
                toggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            }

            string[] Labels() => browser.Items.Cast<ReviewBrowserItem>().Select(item => item.Label).ToArray();
            void Open(int index)
            {
                browser.SelectedIndex = index;
                browser.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            }
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task UnchangedReviewFileShowsDirtyTitleAndEntryUntilSaved() => s_session.Dispatch(async Task<bool> () =>
    {
        var fileName = "Working-tree-notes-" + string.Concat(Enumerable.Repeat("long-file-name-", 9)) + "end.txt";
        var checkout = Directory.CreateTempSubdirectory("review-edit-");
        var file = Path.Combine(checkout.FullName, fileName);
        File.WriteAllText(file, "notes\n");
        var head = new string('b', 40);
        var baseRevision = new string('a', 40);
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "view", "42", ..]) => Task.FromResult($$"""
                {"baseRefOid":"{{baseRevision}}","headRefOid":"{{head}}","state":"OPEN","body":""}
                """),
            ("git", ["worktree", "list", "--porcelain", "-z"]) => Task.FromResult($"worktree {checkout.FullName}\0HEAD {head}\0\0"),
            ("git", ["cat-file", "-e", _]) => Task.FromResult(""),
            ("git", ["merge-base", _, _]) => Task.FromResult(baseRevision),
            ("git", ["diff", ..]) => Task.FromResult(""),
            ("git", ["status", ..]) => Task.FromResult(""),
            ("git", ["ls-files", "-z", "--cached", ..]) => Task.FromResult(fileName + "\0"),
            ("git", ["ls-files", "-z", "--deleted"]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        using var store = new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db"));
        store.Load();
        store.Save(WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review test", [])));
        var window = new ReviewWindow(null, service, store) { Width = 900, Height = 800 };
        window.Show();
        try
        {
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await window.OpenPullRequestAsync(new(checkout.FullName, "origin", "github.com/org/main", [], []),
                new(42, "Review", "author", false));
            var browser = window.FindControl<ListBox>("ReviewFiles")!;
            var surface = window.FindControl<DocumentSurface>("Diff")!;
            var title = window.FindControl<TextBlock>("DiffTitle")!;
            var status = window.FindControl<TextBlock>("Status")!;
            ReviewBrowserItem? Entry() => browser.Items.Cast<ReviewBrowserItem>().SingleOrDefault(item => item.Path == fileName);
            var allFiles = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AllFilesToggle")!;
            await Click(allFiles, () => Entry() is not null);
            var entry = Entry()!;
            browser.SelectedItem = entry;
            browser.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await WaitFor(() => surface.EditableFile?.File?.Path == fileName);
            TextBlock RowText(Func<TextBlock, bool> predicate) => browser.ContainerFromItem(entry)!
                .GetVisualDescendants().OfType<TextBlock>().Single(predicate);
            TextBlock RowMark() => RowText(text => text.Name == "ReviewFileDirtyMark");
            var titleMark = window.FindControl<TextBlock>("DiffTitleDirtyMark")!;

            KeyInput.Send(surface, "A");
            KeyInput.Type(surface, "!");
            KeyInput.Send(surface, "<Esc>");
            Assert.AreEqual("notes!", surface.EditableFile!.GetRow(0));
            window.UpdateLayout();
            AssertUnclippedMarker(title, titleMark);
            AssertUnclippedMarker(RowText(text => Grid.GetColumn(text) == 1), RowMark());

            await Click(allFiles, () => Entry() is null);
            await Click(allFiles, () => Entry() is not null);
            window.UpdateLayout();
            AssertUnclippedMarker(RowText(text => Grid.GetColumn(text) == 1), RowMark());

            surface.Focus();
            KeyInput.Send(surface, ":w<CR>");
            await WaitFor(() => status.Text == $"Saved {fileName}.");
            Assert.IsFalse(titleMark.IsVisible);
            Assert.IsFalse(RowMark().IsVisible);
            Assert.AreEqual("notes!\n", File.ReadAllText(file));
            return true;
        }
        finally
        {
            window.Close();
            window.Close();
            checkout.Delete(recursive: true);
        }

        static void AssertUnclippedMarker(TextBlock name, TextBlock marker)
        {
            using var fullName = new TextLayout(name.Text!, new Typeface(name.FontFamily, name.FontStyle, name.FontWeight),
                name.FontSize, name.Foreground);
            Assert.IsLessThan(fullName.Width, name.Bounds.Width, "The file name must not fit untrimmed.");
            Assert.IsTrue(marker.IsVisible);
            Assert.AreEqual("[+]", marker.Text);
            var parent = (Control)marker.Parent!;
            using var fullMarker = new TextLayout(marker.Text, new Typeface(marker.FontFamily, marker.FontStyle, marker.FontWeight),
                marker.FontSize, marker.Foreground);
            Assert.IsLessThanOrEqualTo(marker.Bounds.Width, fullMarker.Width, "The complete marker must fit.");
            Assert.IsLessThanOrEqualTo(parent.Bounds.Width, marker.Bounds.Right, "The marker must fit inside the title or row.");
            Assert.IsGreaterThanOrEqualTo(name.Bounds.Right, marker.Bounds.Left, "The marker must not overlap the name.");
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task SelectedWorkingTreeIterationMarksEditedRowsUntilSaved() => s_session.Dispatch(async Task<bool> () =>
    {
        string Sha(char c) => new(c, 40);
        string Patch(string old, string @new) =>
            $"diff --git a/app.txt b/app.txt\n--- a/app.txt\n+++ b/app.txt\n@@ -1 +1 @@\n-{old}\n+{@new}\n";
        var checkout = Directory.CreateTempSubdirectory("review-iteration-edit-");
        var file = Path.Combine(checkout.FullName, "app.txt");
        File.WriteAllText(file, "two\n");
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "view", "42", ..]) => Task.FromResult($$"""
                {"baseRefOid":"{{Sha('a')}}","headRefOid":"{{Sha('2')}}","baseRefName":"main","headRefName":"topic",
                 "state":"OPEN","body":"","commits":[
                   {"oid":"{{Sha('1')}}","messageHeadline":"One"},
                   {"oid":"{{Sha('2')}}","messageHeadline":"Two"}]}
                """),
            ("git", ["worktree", "list", "--porcelain", "-z"]) => Task.FromResult($"worktree {checkout.FullName}\0HEAD {Sha('2')}\0\0"),
            ("git", ["rev-parse", "HEAD"]) => Task.FromResult(Sha('2') + "\n"),
            ("git", ["cat-file", "-e", _]) => Task.FromResult(""),
            ("git", ["merge-base", _, _]) => Task.FromResult(Sha('a')),
            ("git", ["diff", ..]) => Task.FromResult(args.Contains($"{Sha('1')}...{Sha('2')}")
                ? Patch("one", "two") : Patch("zero", "two")),
            ("git", ["status", ..]) => Task.FromResult(""),
            ("git", ["ls-files", "-z", "--cached", ..]) => Task.FromResult("app.txt\0readme.md\0"),
            ("git", ["ls-files", "-z", "--deleted"]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        using var store = new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db"));
        store.Load();
        store.Save(WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review test", [])));
        var window = new ReviewWindow(null, service, store) { Width = 1200, Height = 800 };
        window.Show();
        var browser = window.FindControl<ListBox>("ReviewFiles")!;
        try
        {
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await window.OpenPullRequestAsync(new(checkout.FullName, "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false));
            var latest = window.FindControl<StackPanel>("IterationButtons")!.Children
                .OfType<Avalonia.Controls.Primitives.ToggleButton>().Last();
            await Click(latest, () => App()?.Blocks.Any(block => block.Lines.Any(line => line.Left == "one")) == true);
            browser.SelectedItem = App();
            browser.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            var surface = window.FindControl<DocumentSurface>("Diff")!;
            await WaitFor(() => surface.EditableFile?.File?.Path == "app.txt");

            surface.Focus();
            KeyInput.Send(surface, "A");
            KeyInput.Type(surface, "!");
            KeyInput.Send(surface, "<Esc>");
            Assert.IsTrue(surface.EditableFile!.IsDirty);
            Assert.IsTrue(App()!.IsDirty, "An edited file in a selected working-tree iteration marks its row.");

            var allFiles = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AllFilesToggle")!;
            await Click(allFiles, () => browser.Items.Cast<ReviewBrowserItem>().Any(item => item.Path == "readme.md"));
            Assert.IsTrue(App()!.IsDirty, "Rebuilding the list keeps the mark.");

            surface.Focus();
            KeyInput.Send(surface, ":w<CR>");
            // The iteration's background highlighting may replace the save message as soon as it's shown.
            await WaitFor(() => surface.EditableFile is { IsDirty: false } && ReadShared(file) == "two!\n");
            Assert.IsFalse(App()!.IsDirty);
            return true;
        }
        finally
        {
            window.Close();
            window.Close();
            checkout.Delete(recursive: true);
        }

        ReviewBrowserItem? App() => browser.Items.Cast<ReviewBrowserItem>().SingleOrDefault(item => item.Path == "app.txt");
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task FileRecreatedInALaterSelectedIterationMarksItsRowWhenEdited() => s_session.Dispatch(async Task<bool> () =>
    {
        string Sha(char c) => new(c, 40);
        const string Deleted = "diff --git a/app.txt b/app.txt\ndeleted file mode 100644\n--- a/app.txt\n+++ /dev/null\n@@ -1 +0,0 @@\n-zero\n";
        const string Added = "diff --git a/app.txt b/app.txt\nnew file mode 100644\n--- /dev/null\n+++ b/app.txt\n@@ -0,0 +1 @@\n+three\n";
        const string Other = "diff --git a/other.txt b/other.txt\n--- a/other.txt\n+++ b/other.txt\n@@ -1 +1 @@\n-x\n+y\n";
        const string Whole = "diff --git a/app.txt b/app.txt\n--- a/app.txt\n+++ b/app.txt\n@@ -1 +1 @@\n-zero\n+three\n";
        var checkout = Directory.CreateTempSubdirectory("review-recreated-");
        var file = Path.Combine(checkout.FullName, "app.txt");
        File.WriteAllText(file, "three\n");
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "view", "42", ..]) => Task.FromResult($$"""
                {"baseRefOid":"{{Sha('a')}}","headRefOid":"{{Sha('3')}}","baseRefName":"main","headRefName":"topic",
                 "state":"OPEN","body":"","commits":[
                   {"oid":"{{Sha('1')}}","messageHeadline":"Delete"},
                   {"oid":"{{Sha('2')}}","messageHeadline":"Other"},
                   {"oid":"{{Sha('3')}}","messageHeadline":"Recreate"}]}
                """),
            ("git", ["worktree", "list", "--porcelain", "-z"]) => Task.FromResult($"worktree {checkout.FullName}\0HEAD {Sha('3')}\0\0"),
            ("git", ["rev-parse", "HEAD"]) => Task.FromResult(Sha('3') + "\n"),
            ("git", ["cat-file", "-e", _]) => Task.FromResult(""),
            ("git", ["merge-base", _, _]) => Task.FromResult(Sha('a')),
            ("git", ["diff", ..]) => Task.FromResult(
                args.Contains($"{Sha('a')}...{Sha('1')}") ? Deleted
                : args.Contains($"{Sha('2')}...{Sha('3')}") ? Added
                : args.Contains($"{Sha('1')}...{Sha('2')}") ? Other
                : Whole + Other),
            ("git", ["status", ..]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        using var store = new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db"));
        store.Load();
        store.Save(WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review test", [])));
        var window = new ReviewWindow(null, service, store) { Width = 1200, Height = 800 };
        window.Show();
        var browser = window.FindControl<ListBox>("ReviewFiles")!;
        try
        {
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await window.OpenPullRequestAsync(new(checkout.FullName, "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false));
            var buttons = window.FindControl<StackPanel>("IterationButtons")!.Children
                .OfType<Avalonia.Controls.Primitives.ToggleButton>().ToArray();
            await Click(buttons[0], () => App() is { Change: FileChange.Deleted, Blocks.Count: 1 });
            await Click(buttons[2], () => App() is { Blocks.Count: 2 });
            Assert.AreEqual(FileChange.Deleted, App()!.Change, "The row's first block is the deletion.");
            browser.SelectedItem = App();
            browser.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            var diff = window.FindControl<DocumentSurface>("Diff")!;
            await WaitFor(() => diff.Blocks.Count == 2);

            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            KeyInput.Send(diff, ":vs<CR>");
            await WaitFor(() => dock.FocusedPane is { } pane && pane.StartsWith("editor-", StringComparison.Ordinal));
            var side = window.EditorSurface(dock.FocusedPane!)!;
            var buffer = (CodeBlock)side.Blocks.Single();
            KeyInput.Send(side, "A");
            KeyInput.Type(side, "!");
            KeyInput.Send(side, "<Esc>");
            Assert.IsTrue(buffer.IsDirty);
            Assert.IsTrue(App()!.IsDirty, "The file recreated at the head is a working-tree buffer, so its row is marked.");

            KeyInput.Send(side, ":w<CR>");
            await WaitFor(() => !buffer.IsDirty && File.ReadAllText(file) == "three!\n");
            Assert.IsFalse(App()!.IsDirty);
            return true;
        }
        finally
        {
            window.Close();
            window.Close();
            checkout.Delete(recursive: true);
        }

        ReviewBrowserItem? App() => browser.Items.Cast<ReviewBrowserItem>().SingleOrDefault(item => item.Path == "app.txt");
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task FileRecreatedInALaterSelectedIterationMarksItsAllFilesRowWhenEdited() => s_session.Dispatch(async Task<bool> () =>
    {
        string Sha(char c) => new(c, 40);
        const string Deleted = "diff --git a/app.txt b/app.txt\ndeleted file mode 100644\n--- a/app.txt\n+++ /dev/null\n@@ -1 +0,0 @@\n-zero\n";
        const string Added = "diff --git a/app.txt b/app.txt\nnew file mode 100644\n--- /dev/null\n+++ b/app.txt\n@@ -0,0 +1 @@\n+three\n";
        const string Other = "diff --git a/other.txt b/other.txt\n--- a/other.txt\n+++ b/other.txt\n@@ -1 +1 @@\n-x\n+y\n";
        const string Whole = "diff --git a/app.txt b/app.txt\n--- a/app.txt\n+++ b/app.txt\n@@ -1 +1 @@\n-zero\n+three\n";
        var checkout = Directory.CreateTempSubdirectory("review-recreated-all-");
        var file = Path.Combine(checkout.FullName, "app.txt");
        File.WriteAllText(file, "three\n");
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "view", "42", ..]) => Task.FromResult($$"""
                {"baseRefOid":"{{Sha('a')}}","headRefOid":"{{Sha('3')}}","baseRefName":"main","headRefName":"topic",
                 "state":"OPEN","body":"","commits":[
                   {"oid":"{{Sha('1')}}","messageHeadline":"Delete"},
                   {"oid":"{{Sha('2')}}","messageHeadline":"Other"},
                   {"oid":"{{Sha('3')}}","messageHeadline":"Recreate"}]}
                """),
            ("git", ["worktree", "list", "--porcelain", "-z"]) => Task.FromResult($"worktree {checkout.FullName}\0HEAD {Sha('3')}\0\0"),
            ("git", ["rev-parse", "HEAD"]) => Task.FromResult(Sha('3') + "\n"),
            ("git", ["cat-file", "-e", _]) => Task.FromResult(""),
            ("git", ["merge-base", _, _]) => Task.FromResult(Sha('a')),
            ("git", ["diff", ..]) => Task.FromResult(
                args.Contains($"{Sha('a')}...{Sha('1')}") ? Deleted
                : args.Contains($"{Sha('2')}...{Sha('3')}") ? Added
                : args.Contains($"{Sha('1')}...{Sha('2')}") ? Other
                : Whole + Other),
            ("git", ["status", ..]) => Task.FromResult(""),
            ("git", ["ls-files", "-z", "--cached", ..]) => Task.FromResult("app.txt\0other.txt\0readme.md\0"),
            ("git", ["ls-files", "-z", "--deleted"]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        using var store = new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db"));
        store.Load();
        store.Save(WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review test", [])));
        var window = new ReviewWindow(null, service, store) { Width = 1200, Height = 800 };
        window.Show();
        var browser = window.FindControl<ListBox>("ReviewFiles")!;
        try
        {
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await window.OpenPullRequestAsync(new(checkout.FullName, "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false));
            var buttons = window.FindControl<StackPanel>("IterationButtons")!.Children
                .OfType<Avalonia.Controls.Primitives.ToggleButton>().ToArray();
            await Click(buttons[0], () => App() is { Change: FileChange.Deleted, Blocks.Count: 1 });
            await Click(buttons[2], () => App() is { Blocks.Count: 2 });
            browser.SelectedItem = App();
            browser.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            var diff = window.FindControl<DocumentSurface>("Diff")!;
            await WaitFor(() => diff.Blocks.Count == 2);

            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            KeyInput.Send(diff, ":vs<CR>");
            await WaitFor(() => dock.FocusedPane is { } pane && pane.StartsWith("editor-", StringComparison.Ordinal));
            var side = window.EditorSurface(dock.FocusedPane!)!;
            var buffer = (CodeBlock)side.Blocks.Single();
            KeyInput.Send(side, "A");
            KeyInput.Type(side, "!");
            KeyInput.Send(side, "<Esc>");
            Assert.IsTrue(App()!.IsDirty);

            var allFiles = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AllFilesToggle")!;
            await Click(allFiles, () => browser.Items.Cast<ReviewBrowserItem>().Any(item => item.Path == "readme.md"));
            Assert.AreEqual(2, App()!.Blocks.Count, "All files keeps the recreated file's diff.");
            Assert.IsTrue(App()!.IsDirty, "All files marks the recreated file's row.");

            KeyInput.Send(side, ":w<CR>");
            await WaitFor(() => !buffer.IsDirty && File.ReadAllText(file) == "three!\n");
            Assert.IsFalse(App()!.IsDirty);
            return true;
        }
        finally
        {
            window.Close();
            window.Close();
            checkout.Delete(recursive: true);
        }

        ReviewBrowserItem? App() => browser.Items.Cast<ReviewBrowserItem>().SingleOrDefault(item => item.Path == "app.txt");
    }, TestContext.CancellationToken);

    [TestMethod]
    [OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
    public Task ChangedFileWithALineBreakInItsNameMarksItsRowWhenEdited() => s_session.Dispatch(async Task<bool> () =>
    {
        string Sha(char c) => new(c, 40);
        const string Name = "a\nb.txt";
        const string Patch = "diff --git \"a/a\\nb.txt\" \"b/a\\nb.txt\"\n--- \"a/a\\nb.txt\"\n+++ \"b/a\\nb.txt\"\n@@ -1 +1 @@\n-one\n+two\n";
        var checkout = Directory.CreateTempSubdirectory("review-line-break-");
        var file = Path.Combine(checkout.FullName, Name);
        File.WriteAllText(file, "two\n");
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "view", "42", ..]) => Task.FromResult($$"""
                {"baseRefOid":"{{Sha('a')}}","headRefOid":"{{Sha('1')}}","baseRefName":"main","headRefName":"topic",
                 "state":"OPEN","body":"","commits":[{"oid":"{{Sha('1')}}","messageHeadline":"One"}]}
                """),
            ("git", ["worktree", "list", "--porcelain", "-z"]) => Task.FromResult($"worktree {checkout.FullName}\0HEAD {Sha('1')}\0\0"),
            ("git", ["rev-parse", "HEAD"]) => Task.FromResult(Sha('1') + "\n"),
            ("git", ["cat-file", "-e", _]) => Task.FromResult(""),
            ("git", ["merge-base", _, _]) => Task.FromResult(Sha('a')),
            ("git", ["diff", ..]) => Task.FromResult(Patch),
            ("git", ["status", ..]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        using var store = new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db"));
        store.Load();
        store.Save(WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review test", [])));
        var window = new ReviewWindow(null, service, store) { Width = 1200, Height = 800 };
        window.Show();
        var browser = window.FindControl<ListBox>("ReviewFiles")!;
        try
        {
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await window.OpenPullRequestAsync(new(checkout.FullName, "origin", "github.com/org/main", [], []),
                new(42, "Line break", "author", false));
            await WaitFor(() => Row() is not null);
            browser.SelectedItem = Row();
            browser.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            var surface = window.FindControl<DocumentSurface>("Diff")!;
            await WaitFor(() => surface.EditableFile?.File?.Path == Name);

            surface.Focus();
            KeyInput.Send(surface, "A");
            KeyInput.Type(surface, "!");
            KeyInput.Send(surface, "<Esc>");
            Assert.IsTrue(surface.EditableFile!.IsDirty);
            Assert.IsTrue(Row()!.IsDirty, "The row shows the name on one line but marks the file it names.");

            surface.Focus();
            KeyInput.Send(surface, ":w<CR>");
            await WaitFor(() => surface.EditableFile is { IsDirty: false } && ReadShared(file) == "two!\n");
            Assert.IsFalse(Row()!.IsDirty);
            return true;
        }
        finally
        {
            window.Close();
            window.Close();
            checkout.Delete(recursive: true);
        }

        ReviewBrowserItem? Row() => browser.Items.Cast<ReviewBrowserItem>().SingleOrDefault(item => item.Path == "a b.txt");
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AllFilesMarksASelectedIterationsFileWhoseNameBreaksTheLine() => s_session.Dispatch(async Task<bool> () =>
    {
        string Sha(char c) => new(c, 40);
        // A line separator flattens like a newline in the list, and unlike one, every platform allows it in a name.
        const string Name = "a\u2028b.txt";
        const string Quoted = "a\\342\\200\\250b.txt";
        string Patch(string old) =>
            $"diff --git \"a/{Quoted}\" \"b/{Quoted}\"\n--- \"a/{Quoted}\"\n+++ \"b/{Quoted}\"\n@@ -1 +1 @@\n-{old}\n+two\n";
        var checkout = Directory.CreateTempSubdirectory("review-separator-");
        var file = Path.Combine(checkout.FullName, Name);
        File.WriteAllText(file, "two\n");
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "view", "42", ..]) => Task.FromResult($$"""
                {"baseRefOid":"{{Sha('a')}}","headRefOid":"{{Sha('2')}}","baseRefName":"main","headRefName":"topic",
                 "state":"OPEN","body":"","commits":[
                   {"oid":"{{Sha('1')}}","messageHeadline":"One"},
                   {"oid":"{{Sha('2')}}","messageHeadline":"Two"}]}
                """),
            ("git", ["worktree", "list", "--porcelain", "-z"]) => Task.FromResult($"worktree {checkout.FullName}\0HEAD {Sha('2')}\0\0"),
            ("git", ["rev-parse", "HEAD"]) => Task.FromResult(Sha('2') + "\n"),
            ("git", ["cat-file", "-e", _]) => Task.FromResult(""),
            ("git", ["merge-base", _, _]) => Task.FromResult(Sha('a')),
            ("git", ["diff", ..]) => Task.FromResult(Patch(args.Contains($"{Sha('1')}...{Sha('2')}") ? "one" : "zero")),
            ("git", ["status", ..]) => Task.FromResult(""),
            ("git", ["ls-files", "-z", "--cached", ..]) => Task.FromResult($"{Name}\0readme.md\0"),
            ("git", ["ls-files", "-z", "--deleted"]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        using var store = new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db"));
        store.Load();
        store.Save(WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review test", [])));
        var window = new ReviewWindow(null, service, store) { Width = 1200, Height = 800 };
        window.Show();
        var browser = window.FindControl<ListBox>("ReviewFiles")!;
        try
        {
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await window.OpenPullRequestAsync(new(checkout.FullName, "origin", "github.com/org/main", [], []),
                new(42, "Line break", "author", false));
            var latest = window.FindControl<StackPanel>("IterationButtons")!.Children
                .OfType<Avalonia.Controls.Primitives.ToggleButton>().Last();
            await Click(latest, () => Row()?.Blocks.Any(block => block.Lines.Any(line => line.Left == "one")) == true);
            var allFiles = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AllFilesToggle")!;
            await Click(allFiles, () => browser.Items.Cast<ReviewBrowserItem>().Any(item => item.Path == "readme.md"));
            Assert.AreEqual(1, Row()?.Blocks.Count, "All files lists the file with its iteration's diff.");

            browser.SelectedItem = Row();
            browser.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            var surface = window.FindControl<DocumentSurface>("Diff")!;
            await WaitFor(() => surface.EditableFile?.File?.Path == Name);
            surface.Focus();
            KeyInput.Send(surface, "A");
            KeyInput.Type(surface, "!");
            KeyInput.Send(surface, "<Esc>");
            Assert.IsTrue(surface.EditableFile!.IsDirty);
            Assert.IsTrue(Row()!.IsDirty, "The All files row marks the file its one-line name stands for.");

            surface.Focus();
            KeyInput.Send(surface, ":w<CR>");
            await WaitFor(() => surface.EditableFile is { IsDirty: false } && ReadShared(file) == "two!\n");
            Assert.IsFalse(Row()!.IsDirty);
            return true;
        }
        finally
        {
            window.Close();
            window.Close();
            checkout.Delete(recursive: true);
        }

        ReviewBrowserItem? Row() => browser.Items.Cast<ReviewBrowserItem>().SingleOrDefault(item => item.Path == "a b.txt");
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task RenameWithoutContentChangesMarksItsRowWhenEdited() => s_session.Dispatch(async Task<bool> () =>
    {
        string Sha(char c) => new(c, 40);
        const string Patch = "diff --git a/old.txt b/new.txt\nsimilarity index 100%\nrename from old.txt\nrename to new.txt\n";
        var checkout = Directory.CreateTempSubdirectory("review-rename-");
        var file = Path.Combine(checkout.FullName, "new.txt");
        File.WriteAllText(file, "same\n");
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "view", "42", ..]) => Task.FromResult($$"""
                {"baseRefOid":"{{Sha('a')}}","headRefOid":"{{Sha('1')}}","baseRefName":"main","headRefName":"topic",
                 "state":"OPEN","body":"","commits":[{"oid":"{{Sha('1')}}","messageHeadline":"Rename"}]}
                """),
            ("git", ["worktree", "list", "--porcelain", "-z"]) => Task.FromResult($"worktree {checkout.FullName}\0HEAD {Sha('1')}\0\0"),
            ("git", ["rev-parse", "HEAD"]) => Task.FromResult(Sha('1') + "\n"),
            ("git", ["cat-file", "-e", _]) => Task.FromResult(""),
            ("git", ["merge-base", _, _]) => Task.FromResult(Sha('a')),
            ("git", ["diff", ..]) => Task.FromResult(Patch),
            ("git", ["status", ..]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        using var store = new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db"));
        store.Load();
        store.Save(WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review test", [])));
        var window = new ReviewWindow(null, service, store) { Width = 1200, Height = 800 };
        window.Show();
        var browser = window.FindControl<ListBox>("ReviewFiles")!;
        try
        {
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await window.OpenPullRequestAsync(new(checkout.FullName, "origin", "github.com/org/main", [], []),
                new(42, "Rename", "author", false));
            await WaitFor(() => Row() is { Change: FileChange.Renamed });
            browser.SelectedItem = Row();
            browser.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            var diff = window.FindControl<DocumentSurface>("Diff")!;
            await WaitFor(() => diff.Blocks.Count == 1);

            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            KeyInput.Send(diff, ":vs<CR>");
            await WaitFor(() => dock.FocusedPane is { } pane && pane.StartsWith("editor-", StringComparison.Ordinal));
            var side = window.EditorSurface(dock.FocusedPane!)!;
            var buffer = (CodeBlock)side.Blocks.Single();
            KeyInput.Send(side, "A");
            KeyInput.Type(side, "!");
            KeyInput.Send(side, "<Esc>");
            Assert.IsTrue(buffer.IsDirty);
            Assert.IsTrue(Row()!.IsDirty, "A rename's diff has no +++ header, but its row still names the edited file.");

            KeyInput.Send(side, ":w<CR>");
            await WaitFor(() => !buffer.IsDirty && File.ReadAllText(file) == "same!\n");
            Assert.IsFalse(Row()!.IsDirty);
            return true;
        }
        finally
        {
            window.Close();
            window.Close();
            checkout.Delete(recursive: true);
        }

        ReviewBrowserItem? Row() => browser.Items.Cast<ReviewBrowserItem>().SingleOrDefault(item => item.Path == "new.txt");
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task RenameToANameThatBreaksTheLineKeepsItsAllFilesRowAndMarksItWhenEdited() => s_session.Dispatch(async Task<bool> () =>
    {
        string Sha(char c) => new(c, 40);
        const string Name = "a\u2028b.txt";
        const string Quoted = "\"a\\342\\200\\250b.txt\"";
        const string Patch = $"diff --git a/old.txt \"b/a\\342\\200\\250b.txt\"\nsimilarity index 100%\nrename from old.txt\nrename to {Quoted}\n";
        var checkout = Directory.CreateTempSubdirectory("review-rename-separator-");
        var file = Path.Combine(checkout.FullName, Name);
        File.WriteAllText(file, "same\n");
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "view", "42", ..]) => Task.FromResult($$"""
                {"baseRefOid":"{{Sha('a')}}","headRefOid":"{{Sha('1')}}","baseRefName":"main","headRefName":"topic",
                 "state":"OPEN","body":"","commits":[{"oid":"{{Sha('1')}}","messageHeadline":"Rename"}]}
                """),
            ("git", ["worktree", "list", "--porcelain", "-z"]) => Task.FromResult($"worktree {checkout.FullName}\0HEAD {Sha('1')}\0\0"),
            ("git", ["rev-parse", "HEAD"]) => Task.FromResult(Sha('1') + "\n"),
            ("git", ["cat-file", "-e", _]) => Task.FromResult(""),
            ("git", ["merge-base", _, _]) => Task.FromResult(Sha('a')),
            ("git", ["diff", ..]) => Task.FromResult(Patch),
            ("git", ["status", ..]) => Task.FromResult(""),
            ("git", ["ls-files", "-z", "--cached", ..]) => Task.FromResult($"{Name}\0readme.md\0"),
            ("git", ["ls-files", "-z", "--deleted"]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        using var store = new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db"));
        store.Load();
        store.Save(WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review test", [])));
        var window = new ReviewWindow(null, service, store) { Width = 1200, Height = 800 };
        window.Show();
        var browser = window.FindControl<ListBox>("ReviewFiles")!;
        try
        {
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await window.OpenPullRequestAsync(new(checkout.FullName, "origin", "github.com/org/main", [], []),
                new(42, "Rename", "author", false));
            await WaitFor(() => Row() is { Change: FileChange.Renamed });
            var allFiles = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AllFilesToggle")!;
            await Click(allFiles, () => browser.Items.Cast<ReviewBrowserItem>().Any(item => item.Path == "readme.md"));
            Assert.AreEqual(1, Row()?.Blocks.Count, "All files keeps the rename's diff on its row.");

            browser.SelectedItem = Row();
            browser.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            var diff = window.FindControl<DocumentSurface>("Diff")!;
            await WaitFor(() => diff.Blocks.Count == 1);

            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            KeyInput.Send(diff, ":vs<CR>");
            await WaitFor(() => dock.FocusedPane is { } pane && pane.StartsWith("editor-", StringComparison.Ordinal));
            var side = window.EditorSurface(dock.FocusedPane!)!;
            var buffer = (CodeBlock)side.Blocks.Single();
            KeyInput.Send(side, "A");
            KeyInput.Type(side, "!");
            KeyInput.Send(side, "<Esc>");
            Assert.IsTrue(buffer.IsDirty);
            Assert.IsTrue(Row()!.IsDirty, "The row marks the renamed file its one-line name stands for.");

            KeyInput.Send(side, ":w<CR>");
            await WaitFor(() => !buffer.IsDirty && ReadShared(file) == "same!\n");
            Assert.IsFalse(Row()!.IsDirty);
            return true;
        }
        finally
        {
            window.Close();
            window.Close();
            checkout.Delete(recursive: true);
        }

        ReviewBrowserItem? Row() => browser.Items.Cast<ReviewBrowserItem>().SingleOrDefault(item => item.Path == "a b.txt");
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task NonadjacentIterationsStackOneDiffPerRun() => s_session.Dispatch<bool>(async () =>
    {
        string Sha(char c) => new(c, 40);
        string Patch(string path, string old, string @new) =>
            $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1 +1 @@\n-{old}\n+{@new}\n";
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "view", "42", ..]) => Task.FromResult($$"""
                {"baseRefOid":"{{Sha('a')}}","headRefOid":"{{Sha('3')}}","baseRefName":"main","headRefName":"topic",
                 "state":"OPEN","body":"","commits":[
                   {"oid":"{{Sha('1')}}","messageHeadline":"One"},
                   {"oid":"{{Sha('2')}}","messageHeadline":"Two"},
                   {"oid":"{{Sha('3')}}","messageHeadline":"Three"}],
                 "reviews":[
                   {"author":{"login":"viewer"},"state":"COMMENTED","submittedAt":"2026-12-15T01:00:00Z","commit":{"oid":"{{Sha('1')}}"} },
                   {"author":{"login":"other"},"state":"APPROVED","submittedAt":"2026-12-15T03:00:00Z","commit":{"oid":"{{Sha('3')}}"} },
                   {"author":{"login":"VIEWER"},"state":"CHANGES_REQUESTED","submittedAt":"2026-12-15T02:00:00Z","commit":{"oid":"{{Sha('2')}}"} }]}
                """),
            ("gh", ["api", "--hostname", "github.com", "user", "--jq", ".login"]) => Task.FromResult("viewer\n"),
            ("git", ["worktree", "list", "--porcelain", "-z"]) => Task.FromResult(""),
            ("gh", ["pr", "diff", "42", ..]) => Task.FromResult(Patch("app.txt", "zero", "three")),
            ("gh", ["api", "--hostname", "github.com", var tree]) when tree.StartsWith("repos/org/main/git/trees/", StringComparison.Ordinal) =>
                Task.FromResult("""{"tree":[{"path":"app.txt","type":"blob"},{"path":"other.txt","type":"blob"},{"path":"readme.md","type":"blob"}],"truncated":true}"""),
            ("gh", ["api", "--hostname", "github.com", "-H", "Accept: application/vnd.github.diff", var url]) =>
                Task.FromResult(url[(url.LastIndexOf('/') + 1)..] switch
                {
                    var range when range == $"{Sha('a')}...{Sha('1')}" => Patch("app.txt", "zero", "one"),
                    var range when range == $"{Sha('1')}...{Sha('3')}" => Patch("app.txt", "one", "three"),
                    var range when range == $"{Sha('2')}...{Sha('3')}" =>
                        Patch("app.txt", "two", "three") + Patch("other.txt", "x", "y"),
                    var range => throw new AssertFailedException($"Unexpected range {range}"),
                }),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        var store = new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db"));
        store.Load();
        store.Save(WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review test", [])));
        var window = new ReviewWindow(null, service, store) { Width = 1200, Height = 800 };
        window.Show();
        var browser = window.FindControl<ListBox>("ReviewFiles")!;
        try
        {
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await window.OpenPullRequestAsync(new("checkout", "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false));
            var buttons = window.FindControl<StackPanel>("IterationButtons")!.Children
                .OfType<Avalonia.Controls.Primitives.ToggleButton>().ToArray();
            var all = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AllIterationsToggle")!;
            Assert.IsTrue(window.FindControl<Border>("IterationBar")!.IsVisible);
            CollectionAssert.AreEqual(new[] { "1", "2", "3" }, buttons.Select(button => button.Content).ToArray());
            Assert.IsTrue(all.IsChecked);

            var whole = App();
            await Click(buttons[0], () => App() is { } item && item != whole);
            var first = App();
            await Click(buttons[2], () => Files().Contains("other.txt"));
            Assert.IsFalse(all.IsChecked);
            Assert.IsTrue(buttons[0].IsChecked == true && buttons[1].IsChecked != true && buttons[2].IsChecked == true);
            var app = App()!;
            Assert.AreNotSame(first, app);
            CollectionAssert.AreEqual(new[] { "app.txt · iteration 1", "app.txt · iteration 3" },
                app.Blocks.Select(block => block.Title).ToArray());
            CollectionAssert.AreEqual(new[] { "one", "three" },
                app.Blocks.Select(block => block.Lines.First(line => line.RightKind == DiffKind.Added).Right).ToArray());

            browser.SelectedItem = app;
            browser.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            CollectionAssert.AreEqual(app.Blocks.ToArray(), window.FindControl<DocumentSurface>("Diff")!.Blocks.ToArray());

            var hint = window.FindControl<TextBlock>("ReviewFilesHint")!;
            await Click(window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AllFilesToggle")!,
                () => hint.Text?.Contains("truncated", StringComparison.Ordinal) == true);
            CollectionAssert.AreEqual(new[] { "M", "M", "" }, browser.Items.Cast<ReviewBrowserItem>()
                .Where(item => !item.IsOverview).Select(item => item.Marker).ToArray());
            Assert.AreSame(app, browser.SelectedItem);

            await Click(buttons[1], () => all.IsChecked == true);
            CollectionAssert.AreEqual(new[] { "Overview", "app.txt", "other.txt", "readme.md" }, Files());
            CollectionAssert.AreEqual(new[] { "M", "", "" }, browser.Items.Cast<ReviewBrowserItem>()
                .Where(item => !item.IsOverview).Select(item => item.Marker).ToArray());
            Assert.AreSame(whole, App());

            var since = window.FindControl<Button>("SinceReviewButton")!;
            Assert.IsTrue(since.IsEnabled);
            since.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => App()?.Blocks.Any(block => block.Lines.Any(line => line.Right == "three" && line.Left == "two")) == true);
            Assert.IsFalse(buttons[0].IsChecked);
            Assert.IsFalse(buttons[1].IsChecked);
            Assert.IsTrue(buttons[2].IsChecked);

            await Click(all, () => ReferenceEquals(whole, App()));
            await Click(buttons[2], () => Files().Contains("other.txt"));
            window.UpdateLayout();
            var point = buttons[1].TranslatePoint(new Point(buttons[1].Bounds.Width / 2, buttons[1].Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left, RawInputModifiers.Shift);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.Shift);
            await WaitFor(() => buttons[1].IsChecked == true && buttons[2].IsChecked == true
                && App()?.Blocks.Any(block => block.Lines.Any(line => line.Left == "one")) == true);
            Assert.IsFalse(buttons[0].IsChecked);
            return true;
        }
        finally
        {
            window.Close();
        }

        ReviewBrowserItem? App() => browser.Items.Cast<ReviewBrowserItem>().SingleOrDefault(item => item.Path == "app.txt");

        string[] Files() => browser.Items.Cast<ReviewBrowserItem>().Select(item => item.Path.Length == 0 ? item.Label : item.Path).ToArray();
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ViewedFilesAndNewIterationsPersistAcrossVisits() => s_session.Dispatch<bool>(async () =>
    {
        string Sha(char c) => new(c, 40);
        string Patch(string path, string old, string @new, int line = 1) =>
            $"diff --git a/{path} b/{path}\nindex {old}..{@new} 100644\n--- a/{path}\n+++ b/{path}\n@@ -{line} +{line} @@\n-{old}\n+{@new}\n";
        var head = '2';
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", var lookup, "--jq", ".id,.full_name"]) => Cataloged(lookup),
            ("gh", ["pr", "view", "42", ..]) => Task.FromResult($$"""
                {"baseRefOid":"{{Sha('a')}}","headRefOid":"{{Sha(head)}}","baseRefName":"main","headRefName":"topic",
                 "state":"OPEN","body":"","commits":[{{string.Join(',', Enumerable.Range('1', head - '0')
                    .Select(c => $$"""{"oid":"{{Sha((char)c)}}","messageHeadline":"Commit {{(char)c}}"}"""))}}]}
                """),
            ("git", ["worktree", "list", "--porcelain", "-z"]) => Task.FromResult(""),
            ("gh", ["pr", "diff", "42", ..]) => Task.FromResult(
                Patch("app.txt", "zero", head == '2' ? "two" : "three") + Patch("src/b.txt", "x", "y", head == '2' ? 1 : 7)),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main")));
        var workspace = new ReviewWorkspace("checkout", "origin", "github.com/org/main", [], []) { RecordId = main.Id };
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review test", [])));
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database));
        var browser = window.FindControl<ListBox>("ReviewFiles")!;
        var count = window.FindControl<TextBlock>("ViewedCount")!;
        window.Show();
        try
        {
            await WaitFor(() => window.FindControl<Grid>("WorkspacePage")!.IsVisible);
            await window.OpenPullRequestAsync(workspace, new(42, "Iterate", "author", false));
            await WaitFor(() => count.Text == "✓ 0/2");
            Press(Row("app.txt"));
            Assert.AreEqual("✓ 1/2", count.Text);
            Assert.IsTrue(Row("app.txt").IsViewed);
            Assert.IsFalse(Row("src").IsViewed);
            Press(Row("src"));
            Assert.AreEqual("✓ 2/2", count.Text);
            Assert.IsTrue(Row("src").IsViewed, "A folder shows viewed once every changed file in it is.");
            Assert.AreEqual("Marked 1 file in src viewed.", window.FindControl<TextBlock>("Status")!.Text);
            Assert.IsFalse(window.FindControl<StackPanel>("IterationButtons")!.Children
                .Any(button => button.Classes.Contains("newIteration")), "A first visit has nothing new.");
        }
        finally
        {
            window.Close();
        }

        head = '3';
        window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database));
        browser = window.FindControl<ListBox>("ReviewFiles")!;
        count = window.FindControl<TextBlock>("ViewedCount")!;
        window.Show();
        try
        {
            await WaitFor(() => window.FindControl<Grid>("WorkspacePage")!.IsVisible);
            await window.OpenPullRequestAsync(workspace, new(42, "Iterate", "author", false));
            await WaitFor(() => count.Text == "✓ 1/2");
            Assert.IsFalse(Row("app.txt").IsViewed, "A file whose change differs since it was viewed needs another look.");
            Assert.IsTrue(Row("b.txt").IsViewed, "Lines shifting above an unchanged hunk keep its file viewed.");
            var buttons = window.FindControl<StackPanel>("IterationButtons")!.Children;
            CollectionAssert.AreEqual(new[] { false, false, true },
                buttons.Select(button => button.Classes.Contains("newIteration")).ToArray());
            StringAssert.Contains(window.FindControl<TextBlock>("Status")!.Text, "1 new iteration since your last visit");
        }
        finally
        {
            window.Close();
        }

        return true;

        ReviewBrowserItem Row(string label) => browser.Items.Cast<ReviewBrowserItem>().Single(item => item.Label == label);

        void Press(ReviewBrowserItem row)
        {
            browser.SelectedItem = row;
            KeyInput.Send(browser, "\\rm");
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ARenamedRepositoryAndOneReusingItsNameKeepTheirOwnItemsAndReviewState() => s_session.Dispatch<bool>(async () =>
    {
        var head = new string('2', 40);
        var reusedHead = new string('9', 40);
        var names = new System.Collections.Concurrent.ConcurrentDictionary<long, string> { [1] = "org/old" };
        // Holds the listing of the repository that takes the old name, so it finishes after the item's message.
        TaskCompletionSource? reusedListing = null;
        var lookupsFail = false;
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", _, "--jq", ".id,.full_name"]) when lookupsFail =>
                Task.FromException<string>(new CommandException("API rate limit exceeded")),
            ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]) => FindRepository(path, names),
            ("gh", ["pr" or "issue", "list", ..]) when reusedListing is { } held && args.Contains("github.com/org/old") =>
                held.Task.ContinueWith(_ => "[]", TaskScheduler.Default),
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["api", "--hostname", "github.com", "repos/org/old/issues/5"]) => Task.FromResult("""
                {"number":5,"title":"Reused","html_url":"https://github.com/org/old/pull/5","pull_request":{}}
                """),
            ("gh", ["api", "--hostname", "github.com", "repos/org/new/issues/7"]) => Task.FromResult("""
                {"number":7,"title":"Renamed","html_url":"https://github.com/org/new/issues/7"}
                """),
            ("gh", ["pr", "view", _, .., "closingIssuesReferences"]) => Task.FromResult("""{"closingIssuesReferences":[]}"""),
            ("gh", ["pr", "view", var number, "--repo", var repository, ..]) => Task.FromResult($$"""
                {"number":{{number}},"title":"Pull request {{number}}","author":{"login":"dev"},"isDraft":false,
                 "baseRefOid":"{{new string('a', 40)}}","headRefOid":"{{HeadOf(repository)}}","baseRefName":"main","headRefName":"topic",
                 "state":"OPEN","body":"","commits":[{"oid":"{{HeadOf(repository)}}","messageHeadline":"Pull request {{number}}"}]}
                """),
            ("gh", ["issue", "view", "7", ..]) => Task.FromResult(
                """{"number":7,"title":"Renamed","author":{"login":"dev"},"labels":[],"state":"OPEN"}"""),
            ("gh", ["pr", "diff", _, ..]) => Task.FromResult("diff --git a/app.txt b/app.txt\n--- a/app.txt\n+++ b/app.txt\n@@ -1 +1 @@\n-x\n+y\n"),
            ("git", ["worktree", "list", "--porcelain", "-z"]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, renamed) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "old") { GitHubId = 1 });
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review",
                [WorkspaceItem.ForRepository(renamed.Id), WorkspaceItem.ForPullRequest(renamed.Id, 3)])));
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database));
        window.Show();
        try
        {
            await WaitFor(() => window.FindControl<Grid>("WorkspacePage")!.IsVisible);
            await window.OpenPullRequestAsync(Listing(renamed.Id, "github.com/org/old"), new(3, "Pull request 3", "dev", false));
            await WaitFor(() => Viewed() == "✓ 0/1");
            var browser = window.FindControl<ListBox>("ReviewFiles")!;
            browser.SelectedItem = browser.Items.Cast<ReviewBrowserItem>().Single(item => item.Label == "app.txt");
            KeyInput.Send(browser, "\\rm");
            Assert.AreEqual("✓ 1/1", Viewed());
            using var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
            await WaitFor(() => state.Load(new("github.com", 1), 3).ViewedFiles.Count == 1);
        }
        finally
        {
            window.Close();
        }

        // GitHub renames the repository, and a new repository takes its old name, while names can't be checked.
        names[1] = "org/new";
        names[2] = "org/old";
        lookupsFail = true;
        window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database));
        window.Show();
        try
        {
            // The pull request fetched under the old name is the other repository's, so it isn't recorded as the record's.
            await WaitFor(() => window.FindControl<Grid>("WorkspacePage")!.IsVisible);
            await window.OpenPullRequestAsync(Listing(renamed.Id, "github.com/org/old"), new(3, "Pull request 3", "dev", false));
            await WaitFor(() => window.FindControl<TextBlock>("Status")!.Text?.StartsWith("GitHub patch", StringComparison.Ordinal) == true);
            Assert.AreEqual("", Viewed() ?? "", "Review state isn't shown for a pull request whose repository couldn't be confirmed.");
        }
        finally
        {
            window.Close();
        }

        using (var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db")))
            Assert.AreEqual(head, state.Load(new("github.com", 1), 3).SeenHead, "Nothing is recorded under a name that couldn't be checked.");

        lookupsFail = false;
        reusedListing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database));
        window.Show();
        try
        {
            await WaitFor(() => Saved().FindRepository(renamed.Id)?.Slug == "github.com/org/new");
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            var status = window.FindControl<TextBlock>("Status")!;
            foreach (var (reference, added) in new[]
            {
                ("org/old#5", "Added pull request org/old#5 to Review."),
                ("org/new#7", "Added issue org/new#7 to Review."),
            })
            {
                Assert.IsTrue(window.OpenGoTo(GoToSources.All));
                palette.Query.Text = reference;
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == $"Add {reference} to Review");
                KeyInput.Send(palette.Query, "<CR>");
                await WaitFor(() => status.Text == added);
                if (reusedListing is { } held)
                {
                    // The new record's listing finishes in the background, and doesn't replace the newer message.
                    reusedListing = null;
                    held.SetResult();
                    await WaitFor(() => window.ReviewSummary?.Contains("in 2 repositories", StringComparison.Ordinal) == true);
                    Assert.AreEqual(added, status.Text);
                }
            }

            var saved = Saved();
            var reused = saved.FindRepository(new GitHubRepositoryKey("github.com", 2));
            Assert.IsNotNull(reused, "The repository that took the old name gets a record of its own.");
            Assert.AreEqual("github.com/org/old", reused.Slug);
            Assert.AreEqual(renamed.Id, saved.FindRepository(new GitHubRepositoryKey("github.com", 1))?.Id);
            CollectionAssert.AreEquivalent(new[]
                {
                    (WorkspaceItemKind.PullRequest, renamed.Id, 3), (WorkspaceItemKind.Issue, renamed.Id, 7),
                    (WorkspaceItemKind.PullRequest, reused.Id, 5),
                },
                saved.Workspaces.Single().Items.Where(item => item.Number is not null)
                    .Select(item => (item.Kind, item.RepositoryId!.Value, item.Number!.Value)).ToArray());

            using var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
            await window.OpenPullRequestAsync(Listing(reused.Id, "github.com/org/old"), new(3, "Pull request 3", "dev", false));
            await WaitFor(() => Viewed() == "✓ 0/1");
            await WaitFor(() => state.Load(new("github.com", 2), 3).SeenHead == reusedHead);

            // A listing from before the rename still says org/old; its pull request's visit is the renamed repository's.
            await window.OpenPullRequestAsync(Listing(renamed.Id, "github.com/org/old"), new(3, "Pull request 3", "dev", false));
            await WaitFor(() => Viewed() == "✓ 1/1");
            await window.OpenPullRequestAsync(Listing(renamed.Id, "github.com/org/new"), new(3, "Pull request 3", "dev", false));
            await WaitFor(() => Viewed() == "✓ 1/1");
            Assert.AreEqual(head, state.Load(new("github.com", 1), 3).SeenHead);
            Assert.AreEqual(reusedHead, state.Load(new("github.com", 2), 3).SeenHead,
                "Visiting the renamed repository's pull request doesn't touch the reused name's.");
        }
        finally
        {
            window.Close();
        }

        return true;

        static ReviewWorkspace Listing(Guid record, string repository) =>
            new("checkout", "origin", repository, [], []) { RecordId = record };
        string? Viewed() => window.FindControl<TextBlock>("ViewedCount")!.Text;
        string HeadOf(string repository) => names.TryGetValue(2, out var reusing) && repository == "github.com/" + reusing ? reusedHead : head;
        WorkspaceCatalog Saved()
        {
            using var store = new WorkspaceCatalogStore(database);
            return store.Load();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("different repository")]
    [DataRow("unconfirmed")]
    [DataRow("cached")]
    public Task ACheckoutWhoseRemoteNamesAnotherRepositorySaysHowToFixIt(string scenario) => s_session.Dispatch<bool>(async () =>
    {
        static string Sha(char c) => new(c, 40);
        var checkout = Directory.CreateTempSubdirectory("remote-mismatch-").FullName;
        var commands = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var names = new Dictionary<long, string> { [1] = "org/new", [2] = "org/old" };
        var hold = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var remote = "git@github.com:org/old.git";
        var service = new ReviewService((_, program, args, _) =>
        {
            commands.Enqueue($"{program} {string.Join(' ', args)}");
            return (program, args) switch
            {
                ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(checkout + "\n"),
                ("git", ["remote"]) => Task.FromResult("origin\n"),
                ("git", ["remote", "get-url", "origin"]) => Task.FromResult(remote + "\n"),
                ("gh", ["api", "--hostname", "github.com", "repos/org/old", "--jq", ".id,.full_name"]) when scenario == "unconfirmed" =>
                    Task.FromException<string>(new CommandException("HTTP 502: Bad Gateway")),
                ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]) => FindRepository(path, names),
                // The refresh of a cached listing doesn't land before the pull request is opened.
                ("gh", ["pr", "list", ..]) when scenario == "cached" => hold.Task,
                ("gh", ["pr", "list", ..]) => Task.FromResult("""[{"number":9,"title":"Listed from GitHub","author":{"login":"dev"},"isDraft":false}]"""),
                ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
                ("gh", ["pr", "view", "9", ..]) => Task.FromResult($$"""
                    {"id":"PR_9","number":9,"title":"Cached","author":{"login":"dev"},"isDraft":false,
                     "baseRefOid":"{{Sha('a')}}","headRefOid":"{{Sha('b')}}","baseRefName":"main","headRefName":"topic",
                     "state":"OPEN","body":"","commits":[{"oid":"{{Sha('b')}}","messageHeadline":"Change"}],"comments":[],"reviews":[]}
                    """),
                ("gh", ["pr", "diff", "9", ..]) => Task.FromResult("diff --git a/app.txt b/app.txt\n--- a/app.txt\n+++ b/app.txt\n@@ -1 +1 @@\n-x\n+y\n"),
                // The checkout has the pull request's branch, behind its head, so loading the diff would fetch the head.
                ("git", ["worktree", "list", ..]) => Task.FromResult($"worktree {checkout}\0HEAD {Sha('c')}\0branch refs/heads/topic\0\0"),
                ("git", ["cat-file", ..]) => Task.FromException<string>(new CommandException("missing")),
                ("git", ["fetch", ..]) => Task.FromResult(""),
                _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
            };
        });
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, repository) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "new", checkout) { GitHubId = 1 });
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review", [WorkspaceItem.ForRepository(repository.Id)])));
        }

        if (scenario == "cached")
        {
            // Listed through the checkout before its remote was pointed at another repository.
            using var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db"));
            cache.Save(repository.LocalPath, null, new ReviewWorkspace(repository.LocalPath!, "origin", "github.com/org/new",
                [new(9, "Cached", "dev", false) { Repository = "github.com/org/new", HeadCommit = Sha('b') }], []), DateTimeOffset.UtcNow);
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database))
        {
            Width = 1200, Height = 800, PickWorkspaceItemFolder = (_, _) => Task.FromResult<string?>(Path.GetTempPath()),
        };
        window.Show();
        try
        {
            var status = window.FindControl<TextBlock>("Status")!;
            var label = window.FindControl<TextBlock>("RepositoryLabel")!;
            var folder = Path.GetFileName(checkout);
            if (scenario == "cached")
            {
                // A pull request the workspace doesn't save, opened from a link, takes the repository's listing as is.
                await WaitFor(() => label.Text == "github.com/org/new");
                await window.OpenItemTabAsync(new PullRequest(9, "Cached", "dev", false) { Repository = "github.com/org/new", RecordId = repository.Id });
                await WaitFor(() => status.Text?.Contains("nothing is fetched through it", StringComparison.Ordinal) == true
                    || commands.Any(command => command.StartsWith("git fetch", StringComparison.Ordinal)));
                Assert.IsFalse(commands.Any(command => command.StartsWith("git fetch", StringComparison.Ordinal)),
                    "A listing from the cache checks the checkout's remote before fetching through it.");
                StringAssert.Contains(status.Text, "To fix it, run git remote set-url origin git@github.com:org/new.git");

                // The picker offers a worktree from the cached listing, and checks the remote before fetching for it.
                window.FindControl<Button>("AddWorkspaceItemsButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await WaitFor(() => window.WorkspaceItemPicker is { IsVisible: true });
                var picker = window.WorkspaceItemPicker!;
                picker.FindControl<ListBox>("PickerKind")!.SelectedItem = "Pull requests";
                var pickItems = picker.FindControl<ListBox>("PickerItems")!;
                await WaitFor(() => pickItems.ItemCount == 1);
                pickItems.SelectedIndex = 0;
                var worktree = picker.FindControl<Button>("PickerWorktree")!;
                await WaitFor(() => worktree.IsEnabled);
                worktree.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                var hint = picker.FindControl<TextBlock>("PickerHint")!;
                await WaitFor(() => hint.Text?.Contains("nothing is fetched through it", StringComparison.Ordinal) == true);
                Assert.IsFalse(commands.Any(command => command.StartsWith("git fetch", StringComparison.Ordinal)));
                picker.Close();
                return true;
            }

            await WaitFor(() => status.Text?.Contains("1 open pull request", StringComparison.Ordinal) == true);
            if (scenario == "unconfirmed")
            {
                StringAssert.StartsWith(status.Text, $"The origin remote of checkout {folder} names org/old, and GitHub couldn't "
                    + "confirm it's org/new (looking it up failed: HTTP 502: Bad Gateway), so nothing is fetched through it.");
                Assert.DoesNotContain("set-url", status.Text!, "A remote that may only have an old name isn't changed.");
                Assert.AreEqual("github.com/org/new · origin remote unconfirmed", label.Text);
                StringAssert.Contains(ToolTip.GetTip(label) as string, "looking it up failed: HTTP 502: Bad Gateway",
                    "The tooltip has the reason the subtitle only summarizes.");
            }
            else
            {
                StringAssert.StartsWith(status.Text, $"The origin remote of checkout {folder} names org/old, which "
                    + "isn't org/new, so nothing is fetched through it. To fix it, run git remote set-url origin git@github.com:org/new.git");
                Assert.AreEqual("github.com/org/new · origin remote names org/old", label.Text);
                StringAssert.Contains(ToolTip.GetTip(label) as string, "git remote set-url origin git@github.com:org/new.git",
                    "The tooltip has the fix the subtitle only summarizes.");
            }

            Assert.IsFalse(commands.Any(command => command.StartsWith("git fetch", StringComparison.Ordinal)));
            Assert.IsTrue(commands.Any(command => command.StartsWith("gh pr list", StringComparison.Ordinal)
                && command.Contains("org/new", StringComparison.Ordinal)), "The repository is listed from GitHub under its record's name.");

            if (scenario == "different repository")
            {
                // Once the remote is fixed, refreshing uses the checkout again.
                remote = "git@github.com:org/new.git";
                window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await WaitFor(() => label.Text == "github.com/org/new");
                Assert.AreEqual("ORIGIN", window.FindControl<TextBlock>("RemoteBadge")!.Text);
                Assert.DoesNotContain("remote", status.Text!);
            }
        }
        finally
        {
            hold.TrySetCanceled();
            window.Close();
            Directory.Delete(checkout, recursive: true);
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("checked")]
    [DataRow("lookup fails")]
    [DataRow("name taken, repository gone")]
    [DataRow("opened before the listing")]
    public Task ItemsListedUnderANameThatCouldNotBeCheckedKeepNoReviewState(string scenario) => s_session.Dispatch<bool>(async () =>
    {
        var listing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var beforeListing = scenario == "opened before the listing";
        var pullRequest = new MovingPullRequest
        {
            ListedHead = '3', LookupFails = scenario is "lookup fails" or "opened before the listing",
            NameTaken = scenario == "name taken, repository gone", ListGate = beforeListing ? listing.Task : null,
        };
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main")));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", beforeListing
                ? [WorkspaceItem.ForRepository(main.Id)]
                : [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)])));
        }

        if (beforeListing)
        {
            using var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db"));
            cache.Save(null, RepositoryKey("github.com/org/main"), new ReviewWorkspace(Path.GetTempPath(), "", "github.com/org/main",
                [new(42, "Iterate", "author", false) { Repository = "github.com/org/main", HeadCommit = new string('3', 40) }], [],
                HasCheckout: false), DateTimeOffset.UtcNow);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            using var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
            if (beforeListing)
            {
                // The cached pull request is opened while the repository's listing is still loading.
                var label = window.FindControl<TextBlock>("RepositoryLabel")!;
                await WaitFor(() => label.Text == "github.com/org/main · no local checkout");
                await window.OpenItemTabAsync(new PullRequest(42, "Iterate", "author", false) { Repository = "github.com/org/main", RecordId = main.Id });
            }
            else
            {
                await WaitFor(() => requests.Items.OfType<PullRequest>().Any());
                await window.OpenItemTabAsync(requests.Items.OfType<PullRequest>().Single());
            }

            await WaitFor(() => pullRequest.Diffs > 0 && window.FindControl<Border>("IterationBar")!.IsEnabled);
            if (scenario == "checked")
            {
                await WaitFor(() => state.Load(RepositoryKey("github.com/org/main"), 42).SeenHead == new string('3', 40));
                return true;
            }

            // The name may belong to another repository by now, so what was seen under it isn't kept for this one.
            await Task.Delay(300);
            Assert.IsNull(state.Load(RepositoryKey("github.com/org/main"), 42).SeenHead);
            if (!beforeListing)
            {
                using var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db"));
                Assert.IsNull(cache.Load(null, RepositoryKey("github.com/org/main")));
            }
        }
        finally
        {
            listing.TrySetResult();
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("opened after the rename")]
    [DataRow("renamed while open")]
    public Task APullRequestOpenedAcrossARenameStaysOpenWhenTheWorkspaceChanges(string scenario) => s_session.Dispatch<bool>(async () =>
    {
        var lookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var whileOpen = scenario == "renamed while open";
        var pullRequest = new MovingPullRequest { ListedHead = '3', Name = whileOpen ? "org/main" : "org/renamed", LookupGate = lookup.Task };
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var takerCheckout = Directory.CreateTempSubdirectory("taker-checkout-").FullName;
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main")));
        // Another cataloged repository, with a checkout, has taken the old name.
        (seed, _) = seed.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", takerCheckout)
        {
            GitHubId = RepositoryKey("github.com/org/main").Id + 1,
        });
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)])));
        }

        using (var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db")))
        {
            cache.Save(null, RepositoryKey("github.com/org/main"), new ReviewWorkspace(Path.GetTempPath(), "", "github.com/org/main",
                [new(42, "Iterate", "author", false) { Repository = "github.com/org/main", HeadCommit = new string('3', 40) }], [],
                HasCheckout: false), DateTimeOffset.UtcNow);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var label = window.FindControl<TextBlock>("RepositoryLabel")!;
            var hint = window.FindControl<TextBlock>("DiffHint")!;
            await WaitFor(() => label.Text == "github.com/org/main · no local checkout");
            var opening = window.OpenItemTabAsync(new PullRequest(42, "Iterate", "author", false) { Repository = "github.com/org/main", RecordId = main.Id });
            lookup.SetResult();
            await opening;
            await WaitFor(() => pullRequest.Commands.Any(command => command.StartsWith(
                $"gh pr view 42 --repo github.com/org/{(whileOpen ? "main" : "renamed")}", StringComparison.Ordinal)) && !hint.IsVisible);
            if (whileOpen)
            {
                // Refreshing finds the rename while the pull request is open.
                pullRequest.Name = "org/renamed";
                pullRequest.Commands.Clear();
                window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await WaitFor(() => label.Text == "github.com/org/renamed · no local checkout");
            }

            // Pinning reloads an open item whose checkout has changed, which the pull request's hasn't.
            await window.TogglePinnedAsync(new PullRequest(42, "Iterate", "author", false) { Repository = "github.com/org/renamed", RecordId = main.Id });
            await Task.Delay(300);
            Assert.IsFalse(hint.IsVisible, $"The pull request stays open: {hint.Text}");
            Assert.IsFalse(pullRequest.Commands.Any(command => command.StartsWith("gh pr view 42 --repo github.com/org/main", StringComparison.Ordinal)),
                "Nothing is loaded from the repository that has taken the old name.");
        }
        finally
        {
            lookup.TrySetResult();
            window.Close();
            Directory.Delete(takerCheckout, recursive: true);
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task APullRequestOpenedFromAStaleListingFindsItsItemByTheNewName() => s_session.Dispatch<bool>(async () =>
    {
        var lookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pullRequest = new MovingPullRequest { ListedHead = '3', Name = "org/renamed", LookupGate = lookup.Task };
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var takerCheckout = Directory.CreateTempSubdirectory("taker-checkout-").FullName;
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main")));
        (seed, _) = seed.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", takerCheckout)
        {
            GitHubId = RepositoryKey("github.com/org/main").Id + 1,
        });
        // The pull request's saved checkout is gone, which its item, and only its item, reports.
        var item = WorkspaceItem.ForPullRequest(main.Id, 42) with { Checkout = Path.Combine(Path.GetTempPath(), $"gone-{Guid.NewGuid():N}") };
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id), item])));
        }

        using (var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db")))
        {
            cache.Save(null, RepositoryKey("github.com/org/main"), new ReviewWorkspace(Path.GetTempPath(), "", "github.com/org/main",
                [new(42, "Iterate", "author", false) { Repository = "github.com/org/main", HeadCommit = new string('3', 40) }], [],
                HasCheckout: false), DateTimeOffset.UtcNow);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var label = window.FindControl<TextBlock>("RepositoryLabel")!;
            var status = window.FindControl<TextBlock>("Status")!;
            await WaitFor(() => label.Text == "github.com/org/main · no local checkout");
            var opening = window.OpenItemTabAsync(new PullRequest(42, "Iterate", "author", false) { Repository = "github.com/org/main", RecordId = main.Id });
            lookup.SetResult();
            await opening;
            await WaitFor(() => status.Text?.Contains("Saved checkout is no longer registered", StringComparison.Ordinal) == true);
        }
        finally
        {
            lookup.TrySetResult();
            window.Close();
            Directory.Delete(takerCheckout, recursive: true);
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task RefreshingStopsWhenAnotherWorkspaceIsShownBeforeItsCheckFinishes() => s_session.Dispatch<bool>(async () =>
    {
        var commands = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var (a, b) = (RepositoryKey("github.com/org/a").Id, RepositoryKey("github.com/org/b").Id);
        var names = new Dictionary<long, string> { [a] = "org/a", [b] = "org/b" };
        TaskCompletionSource? hold = null;
        var service = new ReviewService(async (_, program, args, _) =>
        {
            commands.Enqueue($"{program} {string.Join(' ', args)}");
            switch (program, args)
            {
                case ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]):
                    if (path == "repos/org/a" && hold is { } gate)
                        await gate.Task;
                    return await FindRepository(path, names);
                case ("gh", ["pr" or "issue", "list", ..]):
                    return "[]";
                default:
                    throw new CommandException($"Unexpected command: {program} {string.Join(' ', args)}");
            }
        });
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, first) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "a")));
        (seed, var second) = seed.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "b")));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "A", [WorkspaceItem.ForRepository(first.Id)]))
                .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "B", [WorkspaceItem.ForRepository(second.Id)])));
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        var rail = window.FindControl<ListBox>("WorkspaceRail")!;
        var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
        window.Show();
        try
        {
            await WaitFor(() => title.Text == "A" && Listings("org/a") == 1 && rail.IsEnabled);

            // Refreshing checks A's name again, which takes a while, and B is shown meanwhile.
            hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => commands.Count(command => command.Contains("repos/org/a ", StringComparison.Ordinal)) == 2);
            rail.SelectedIndex = 1;
            await WaitFor(() => title.Text == "B" && Listings("org/b") == 1 && rail.IsEnabled);
            hold.SetResult();
            await Task.Delay(300);
            Assert.AreEqual(1, Listings("org/b"), "The refresh of A doesn't list B, which it wasn't asked to.");
        }
        finally
        {
            hold?.TrySetResult();
            window.Close();
        }

        return true;

        int Listings(string name) => commands.Count(command =>
            command.StartsWith($"gh pr list --repo github.com/{name} ", StringComparison.Ordinal));
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task APullRequestOpenedFromAListingRenamedSinceKeepsItsReviewState() => s_session.Dispatch<bool>(async () =>
    {
        var lookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pullRequest = new MovingPullRequest { ListedHead = '3', Name = "org/renamed", LookupGate = lookup.Task };
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main")));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)])));
        }

        // Listed before the repository was renamed to org/renamed.
        using (var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db")))
        {
            cache.Save(null, RepositoryKey("github.com/org/main"), new ReviewWorkspace(Path.GetTempPath(), "", "github.com/org/main",
                [new(42, "Iterate", "author", false) { Repository = "github.com/org/main", HeadCommit = new string('3', 40) }], [],
                HasCheckout: false), DateTimeOffset.UtcNow);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            using var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
            var label = window.FindControl<TextBlock>("RepositoryLabel")!;
            await WaitFor(() => label.Text == "github.com/org/main · no local checkout");
            var opening = window.OpenItemTabAsync(new PullRequest(42, "Iterate", "author", false) { Repository = "github.com/org/main", RecordId = main.Id });
            lookup.SetResult();
            await opening;
            await WaitFor(() => state.Load(RepositoryKey("github.com/org/main"), 42).SeenHead == new string('3', 40));
            Assert.IsTrue(pullRequest.Commands.Any(command => command.StartsWith("gh pr view 42 --repo github.com/org/renamed", StringComparison.Ordinal)),
                "The pull request is loaded by its repository's name now.");
            Assert.IsFalse(pullRequest.Commands.Any(command => command.StartsWith("gh pr view 42 --repo github.com/org/main", StringComparison.Ordinal)));
        }
        finally
        {
            lookup.TrySetResult();
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task RepositoriesRenamedAtOnceAreAllListedUnderTheirNewNames() => s_session.Dispatch<bool>(async () =>
    {
        var commands = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var (a, b) = (RepositoryKey("github.com/org/a").Id, RepositoryKey("github.com/org/b").Id);
        var names = new Dictionary<long, string> { [a] = "org/a2", [b] = "org/b2" };
        var redirects = new Dictionary<string, long> { ["org/a"] = a, ["org/b"] = b };
        // Both lookups answer together, so both records are renamed at once.
        var lookups = 0;
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new ReviewService(async (_, program, args, _) =>
        {
            commands.Enqueue($"{program} {string.Join(' ', args)}");
            switch (program, args)
            {
                case ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]):
                    if (Interlocked.Increment(ref lookups) == 2)
                        answer.TrySetResult();
                    await answer.Task;
                    return await FindRepository(path, names, redirects);
                case ("gh", ["pr" or "issue", "list", ..]):
                    return "[]";
                default:
                    throw new CommandException($"Unexpected command: {program} {string.Join(' ', args)}");
            }
        });
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, first) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "a")));
        (seed, var second) = seed.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "b")));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Both",
                [WorkspaceItem.ForRepository(first.Id), WorkspaceItem.ForRepository(second.Id)])));
        }

        // A cached listing shows first, so the other repository starts listing while the first one's name is checked.
        using (var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db")))
        {
            cache.Save(null, RepositoryKey("github.com/org/a"), new ReviewWorkspace(Path.GetTempPath(), "", "github.com/org/a", [], [],
                HasCheckout: false), DateTimeOffset.UtcNow);
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await WaitFor(() => Listed("org/a2") && Listed("org/b2"));
            Assert.IsFalse(Listed("org/a") || Listed("org/b"), "Neither repository is listed under its old name.");
            using var store = new WorkspaceCatalogStore(database);
            CollectionAssert.AreEquivalent(new[] { "github.com/org/a2", "github.com/org/b2" },
                store.Load().Repositories.Select(repository => repository.Slug).ToArray());
        }
        finally
        {
            answer.TrySetResult();
            window.Close();
        }

        return true;

        bool Listed(string name) => commands.Any(command =>
            command.StartsWith($"gh pr list --repo github.com/{name} ", StringComparison.Ordinal));
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("issue")]
    [DataRow("pinned pull request")]
    public Task ItemsFromAListingRenamedSinceLoadUnderTheCurrentName(string scenario) => s_session.Dispatch<bool>(async () =>
    {
        var lookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pinned = scenario == "pinned pull request";
        var pullRequest = new MovingPullRequest { HasIssue = !pinned, Name = "org/renamed", LookupGate = lookup.Task };
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main")));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", pinned
                ? [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]
                : [WorkspaceItem.ForRepository(main.Id)])));
        }

        // Listed before the repository was renamed to org/renamed, whose old name may belong to another one by now.
        using (var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db")))
        {
            cache.Save(null, RepositoryKey("github.com/org/main"), new ReviewWorkspace(Path.GetTempPath(), "", "github.com/org/main", [],
                pinned ? [] : [new(7, "Rendering bug", "tester", []) { Repository = "github.com/org/main" }], HasCheckout: false),
                DateTimeOffset.UtcNow);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var label = window.FindControl<TextBlock>("RepositoryLabel")!;
            await WaitFor(() => label.Text == "github.com/org/main · no local checkout");
            Task opening = Task.CompletedTask;
            if (!pinned)
                opening = window.OpenIssueAsync(new Issue(7, "Rendering bug", "tester", []) { Repository = "github.com/org/main", RecordId = main.Id });
            await Task.Delay(100);
            lookup.SetResult();
            await opening;
            var view = pinned ? "gh pr view 42 --repo github.com/" : "gh issue view 7 --repo github.com/";
            await WaitFor(() => pullRequest.Commands.Any(command => command.StartsWith(view + "org/renamed", StringComparison.Ordinal)));
            Assert.IsFalse(pullRequest.Commands.Any(command => command.StartsWith(view + "org/main", StringComparison.Ordinal)),
                "Nothing is loaded under the name before it's checked.");
        }
        finally
        {
            lookup.TrySetResult();
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task RefreshingListsARepositoryRenamedSinceItWasCheckedUnderItsNewName() => s_session.Dispatch<bool>(async () =>
    {
        var commands = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var id = RepositoryKey("github.com/org/main").Id;
        var names = new Dictionary<long, string> { [id] = "org/main" };
        var service = new ReviewService((_, program, args, _) =>
        {
            commands.Enqueue($"{program} {string.Join(' ', args)}");
            return (program, args) switch
            {
                ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]) => FindRepository(path, names),
                ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
                _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
            };
        });
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main")));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)])));
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var label = window.FindControl<TextBlock>("RepositoryLabel")!;
            await WaitFor(() => label.Text == "github.com/org/main · no local checkout"
                && commands.Any(command => command.StartsWith("gh issue list", StringComparison.Ordinal)));

            // While the app is open, the repository is renamed and another one takes its old name.
            names[id] = "org/renamed";
            names[id + 1] = "org/main";
            commands.Clear();
            window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => label.Text == "github.com/org/renamed · no local checkout"
                && commands.Any(command => command.StartsWith("gh issue list --repo github.com/org/renamed ", StringComparison.Ordinal)));
            Assert.IsFalse(commands.Any(command => command.Contains("list --repo github.com/org/main ", StringComparison.Ordinal)),
                "The name another repository has taken isn't listed.");
        }
        finally
        {
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);
    [TestMethod]
    [DataRow("switched away")]
    [DataRow("refreshed while listing")]
    [DataRow("cached offline")]
    public Task RefreshingNeverListsANameTheRepositoryHadBefore(string scenario) => s_session.Dispatch<bool>(async () =>
    {
        var commands = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var (id, other) = (RepositoryKey("github.com/org/main").Id, RepositoryKey("github.com/org/side").Id);
        var switchedAway = scenario != "cached offline";
        TaskCompletionSource? holdMain = null;
        var names = new System.Collections.Concurrent.ConcurrentDictionary<long, string>
        {
            [id] = switchedAway ? "org/main" : "org/renamed", [other] = "org/side",
        };
        if (!switchedAway)
            names[id + 1] = "org/main";
        var listsOnline = switchedAway;
        var checkout = Directory.CreateTempSubdirectory("renamed-checkout-").FullName;
        var sideCheckout = Directory.CreateTempSubdirectory("side-checkout-").FullName;
        var service = new ReviewService((directory, program, args, _) =>
        {
            commands.Enqueue($"{program} {string.Join(' ', args)}");
            var isSide = WorkspaceStore.PathComparer.Equals(directory, sideCheckout);
            return (program, args) switch
            {
                ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]) =>
                    FindRepository(path, new Dictionary<long, string>(names)),
                ("gh", ["issue", "list", "--repo", "github.com/org/main", ..]) when holdMain is { } hold => hold.Task.ContinueWith(_ => "[]"),
                ("gh", ["pr" or "issue", "list", ..]) when listsOnline => Task.FromResult("[]"),
                ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult((isSide ? sideCheckout : checkout) + "\n"),
                ("git", ["remote"]) => Task.FromResult("origin\n"),
                ("git", ["remote", "get-url", "origin"]) => Task.FromResult($"git@github.com:org/{(isSide ? "side" : "main")}.git\n"),
                ("git", _) => Task.FromResult(""),
                _ => Task.FromException<string>(new CommandException($"offline: {program} {string.Join(' ', args)}")),
            };
        });
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        // The catalog may already have the repository's new name, from a run whose listing under it didn't finish.
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org",
            switchedAway ? "main" : "renamed", switchedAway ? checkout : null) { GitHubId = id });
        (seed, var side) = seed.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "side", sideCheckout)));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]))
            .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Side", [WorkspaceItem.ForRepository(side.Id), WorkspaceItem.ForRepository(main.Id)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        if (!switchedAway)
        {
            using var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db"));
            cache.Save(null, new GitHubRepositoryKey("github.com", id), new ReviewWorkspace(Path.GetTempPath(), "", "github.com/org/main", [], [],
                HasCheckout: false), DateTimeOffset.UtcNow);
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        var rail = window.FindControl<ListBox>("WorkspaceRail")!;
        var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
        window.Show();
        try
        {
            if (switchedAway)
            {
                await WaitFor(() => title.Text == "Main" && Listed("org/main") && rail.IsEnabled);

                // Main's listing is kept while another workspace is shown, where the repository's rename is found, by a
                // refresh that may come while Side is still listing it.
                if (scenario == "refreshed while listing")
                    holdMain = new(TaskCreationOptions.RunContinuationsAsynchronously);
                rail.SelectedIndex = 1;
                await WaitFor(() => title.Text == "Side" && Listed("org/side") && rail.IsEnabled && Listings("org/main") == 2);
                if (holdMain is null)
                    await WaitFor(() => window.FindControl<TextBlock>("Status")!.Text?.Contains("in 2 repositories", StringComparison.Ordinal) == true);
                names[id] = "org/renamed";
                names[id + 1] = "org/main";
                Refresh();
                holdMain?.SetResult();
                await WaitFor(() => Listed("org/renamed"));
                rail.SelectedIndex = 0;
                await WaitFor(() => title.Text == "Main" && rail.IsEnabled);
                await Task.Delay(200);
            }
            else
            {
                await WaitFor(() => commands.Any(command => command.StartsWith("gh issue list", StringComparison.Ordinal)));
                await Task.Delay(200);
                listsOnline = true;
            }

            commands.Clear();
            Refresh();
            await WaitFor(() => Listed("org/renamed"));
            await Task.Delay(200);
            Assert.IsFalse(Listed("org/main"), "The name another repository has taken isn't listed.");
        }
        finally
        {
            holdMain?.TrySetResult();
            window.Close();
            Directory.Delete(checkout, recursive: true);
            Directory.Delete(sideCheckout, recursive: true);
        }

        return true;

        bool Listed(string name) => Listings(name) > 0;

        int Listings(string name) => commands.Count(command =>
            command.StartsWith($"gh issue list --repo github.com/{name} ", StringComparison.Ordinal));

        void Refresh() => window.GetVisualDescendants().OfType<Button>()
            .Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AnIssueOpensFromTheRepositoryThatListedItWhenAnotherHasTakenItsName() => s_session.Dispatch<bool>(async () =>
    {
        var commands = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var (renamed, taker) = (RepositoryKey("github.com/org/main").Id, RepositoryKey("github.com/org/taker").Id);
        var names = new Dictionary<long, string> { [renamed] = "org/renamed", [taker] = "org/main" };
        var lookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new ReviewService(async (_, program, args, _) =>
        {
            commands.Enqueue($"{program} {string.Join(' ', args)}");
            switch (program, args)
            {
                case ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]):
                    // Following the renamed repository by its id is slow, so the other record's check finishes first.
                    if (path.StartsWith("repositories/", StringComparison.Ordinal))
                        await lookup.Task;
                    return await FindRepository(path, names);
                case ("gh", ["pr" or "issue", "list", ..]):
                    return "[]";
                case ("gh", ["issue", "view", "7", ..]):
                    return """{"number":7,"title":"Rendering bug","body":"Broken.","state":"OPEN","author":{"login":"tester"}}""";
                default:
                    throw new CommandException($"Unexpected command: {program} {string.Join(' ', args)}");
            }
        });
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        // Both records have the name until the first one's check finds its repository was renamed.
        var (seed, first) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main")));
        (seed, var second) = seed.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main") { GitHubId = taker });
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Both",
                [WorkspaceItem.ForRepository(first.Id), WorkspaceItem.ForRepository(second.Id)])));
        }

        using (var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db")))
        {
            cache.Save(null, RepositoryKey("github.com/org/main"), new ReviewWorkspace(Path.GetTempPath(), "", "github.com/org/main", [],
                [new(7, "Rendering bug", "tester", []) { Repository = "github.com/org/main" }], HasCheckout: false), DateTimeOffset.UtcNow);
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await WaitFor(() => commands.Any(command => command.StartsWith("gh issue list --repo github.com/org/main ", StringComparison.Ordinal)));
            await Task.Delay(100);
            var opening = window.OpenIssueAsync(new Issue(7,  "Rendering bug", "tester", []) { Repository = "github.com/org/main", RecordId = first.Id });
            await Task.Delay(100);
            lookup.SetResult();
            await opening;
            await WaitFor(() => commands.Any(command => command.StartsWith("gh issue view 7 --repo github.com/org/renamed", StringComparison.Ordinal)));
            Assert.IsFalse(commands.Any(command => command.StartsWith("gh issue view 7 --repo github.com/org/main", StringComparison.Ordinal)),
                "The issue isn't loaded from the repository that has taken its listing's name.");
        }
        finally
        {
            lookup.TrySetResult();
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    /// <summary>A pull request whose head can move, for tests of how iterations survive refreshes.</summary>
    private sealed class MovingPullRequest
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _comments = new();
        private int _diffs;

        /// <summary>The pull request's commits, one character each; the last is the head.</summary>
        public string History { get; set; } = "123";

        /// <summary>Appends commits up to <paramref name="value"/>, counting from 1.</summary>
        public char Head
        {
            get => History[^1];
            set => History = string.Concat(Enumerable.Range('1', value - '0').Select(c => (char)c));
        }

        /// <summary>The commit of the viewer's last submitted review, if any.</summary>
        public char? Reviewed { get; set; }
        public string? Checkout { get; init; }

        /// <summary>When set, the open listing includes the pull request at this commit.</summary>
        public char? ListedHead { get; set; }

        /// <summary>Whether the repository lists issue #7.</summary>
        public bool HasIssue { get; init; }

        /// <summary>Whether looking the repository up on GitHub fails, as it does while GitHub is unreachable.</summary>
        public bool LookupFails { get; set; }

        /// <summary>The repository's name on GitHub now; GitHub redirects org/main to it after a rename.</summary>
        public string Name { get; set; } = "org/main";

        /// <summary>When set, looking the repository up waits for it.</summary>
        public Task? LookupGate { get; init; }

        /// <summary>
        /// Whether another repository has taken org/main and the one cataloged under it is gone, so GitHub shows neither
        /// by the cataloged id.
        /// </summary>
        public bool NameTaken { get; init; }

        /// <summary>When set, listing the repository's pull requests waits for it.</summary>
        public Task? ListGate { get; set; }

        public System.Collections.Concurrent.ConcurrentQueue<string> Commands { get; } = new();

        /// <summary>A local checkout of the pull request at its head, with uncommitted changes while <see cref="Dirty"/>.</summary>
        public string? Worktree { get; init; }
        public bool Dirty { get; set; }

        /// <summary>When set, the next whole-pull-request diff waits for it.</summary>
        public TaskCompletionSource? Gate { get; set; }
        public int Diffs => Volatile.Read(ref _diffs);

        /// <summary>When set, the next details request signals <see cref="DetailsWaiting"/> and waits for it.</summary>
        public TaskCompletionSource? DetailsGate { get; set; }
        public TaskCompletionSource DetailsWaiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _threadLoads;
        public int ThreadLoads => Volatile.Read(ref _threadLoads);

        public ReviewService Service() => new((_, program, args, _) => Run(program, args));

        private async Task<string> Run(string program, IReadOnlyList<string> args)
        {
            static string Sha(char c) => new(c, 40);
            static string Patch(string path, string @new) =>
                $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1 +1 @@\n-x\n+{@new}\n";
            Commands.Enqueue($"{program} {string.Join(' ', args)}");
            if (GraphQLCall.From(args) is { } call)
            {
                if (call.Query.Contains("reviews(states: PENDING", StringComparison.Ordinal))
                    return """{"data":{"repository":{"pullRequest":{"reviews":{"nodes":[]}}}}}""";
                if (call.Query.Contains("reviewThreads(first: 100", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _threadLoads);
                    return """{"data":{"repository":{"pullRequest":{"reviewThreads":{"pageInfo":{"hasNextPage":false},"nodes":[]}}}}}""";
                }
                if (call.Query.Contains("reactionGroups { content viewerHasReacted", StringComparison.Ordinal))
                    return """{"data":{"nodes":[]}}""";
                _comments.Enqueue(call.Body!);
                return """{"data":{"addComment":{"commentEdge":{"node":{"id":"IC_1"}}}}}""";
            }

            if (program == "git" && Worktree is not null)
            {
                switch (args)
                {
                    case ["worktree", "list", "--porcelain", "-z"]:
                        return $"worktree {Worktree}\0HEAD {Sha(Head)}\0\0";
                    case ["rev-parse", "HEAD"]:
                        return Sha(Head) + "\n";
                    case ["cat-file", "-e", _]:
                        return "";
                    case ["merge-base", _, _]:
                        return Sha('a');
                    case ["status", ..]:
                        return Dirty ? " M app.txt\0" : "";
                    case ["ls-files", ..]:
                        return "";
                    case ["diff", ..]:
                        var shas = args.Where(arg => arg.Length == 40).ToArray();
                        return args.FirstOrDefault(arg => arg.Contains("...", StringComparison.Ordinal)) is { } range
                            ? Patch($"{range[0]}{range[^1]}.txt", "y")
                            : Patch(shas.Length == 2 ? "app.txt" : "local.txt", $"{Head}");
                }
            }

            switch (program, args)
            {
                case ("gh", ["pr", "view", "42", ..]):
                    // A held request answers with the pull request as it was when the request started.
                    var head = Head;
                    var commits = History
                        .Select(c => $$"""{"oid":"{{Sha(c)}}","messageHeadline":"Commit {{c}}"}""").ToArray();
                    if (DetailsGate is { } detailsGate)
                    {
                        DetailsGate = null;
                        DetailsWaiting.TrySetResult();
                        await detailsGate.Task;
                    }

                    var reviews = Reviewed is { } reviewed
                        ? $$$"""{"author":{"login":"viewer"},"state":"COMMENTED","submittedAt":"2026-12-15T01:00:00Z","commit":{"oid":"{{{Sha(reviewed)}}}"}}"""
                        : "";
                    var comments = _comments.Select((body, i) =>
                        $$"""{"id":"IC_{{i}}","author":{"login":"viewer"},"body":"{{body}}","createdAt":"2026-12-16T00:00:00Z"}""");
                    return $$"""
                        {"id":"PR_42","number":42,"title":"Iterate","author":{"login":"author"},"isDraft":false,
                         "baseRefOid":"{{Sha('a')}}","headRefOid":"{{Sha(head)}}","baseRefName":"main","headRefName":"topic",
                         "state":"OPEN","body":"","commits":[{{string.Join(',', commits)}}],"comments":[{{string.Join(',', comments)}}],
                         "reviews":[{{reviews}}]}
                        """;
                case ("gh", ["pr", "diff", "42", ..]):
                    Interlocked.Increment(ref _diffs);
                    if (Gate is { } gate)
                    {
                        Gate = null;
                        await gate.Task;
                    }

                    return Patch("app.txt", $"{Head}");
                case ("gh", ["api", "--hostname", "github.com", "-H", "Accept: application/vnd.github.diff", var url]):
                    return Patch($"{url[url.LastIndexOf('/') + 1]}{url[^1]}.txt", "y");
                case ("gh", ["api", "--hostname", "github.com", "user", "--jq", ".login"]):
                    return "viewer\n";
                case ("gh", ["api", "--hostname", "github.com", _, "--jq", ".id,.full_name"]) when LookupFails:
                    throw new CommandException("HTTP 502: Bad Gateway");
                case ("gh", ["api", "--hostname", "github.com", var taken, "--jq", ".id,.full_name"]) when NameTaken:
                    return taken == "repos/org/main" ? "99\norg/main\n" : throw new CommandException("gh: Not Found (HTTP 404)");
                case ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]):
                    if (LookupGate is { } lookupGate)
                        await lookupGate;
                    var id = RepositoryKey("github.com/org/main").Id;
                    return await FindRepository(path, new Dictionary<long, string> { [id] = Name },
                        new Dictionary<string, long> { ["org/main"] = id });
                case ("gh", ["pr", "list", ..]) when ListedHead is { } listed:
                    if (ListGate is { } listGate)
                        await listGate;
                    return $$"""[{"number":42,"title":"Iterate","author":{"login":"author"},"headRefOid":"{{Sha(listed)}}"}]""";
                case ("gh", ["issue", "list", ..]) when HasIssue:
                    return """[{"number":7,"title":"Rendering bug","author":{"login":"tester"}}]""";
                case ("gh", ["issue", "view", "7", ..]) when HasIssue:
                    return """{"number":7,"title":"Rendering bug","body":"Broken.","state":"OPEN","author":{"login":"tester"}}""";
                case ("gh", ["pr", "list", ..] or ["issue", "list", ..]):
                    return "[]";
                case ("git", ["worktree", "list", "--porcelain", "-z"]):
                    return "";
                case ("git", ["rev-parse", "--show-toplevel"]) when Checkout is not null:
                    return Checkout + "\n";
                case ("git", ["remote"]):
                    return "origin\n";
                case ("git", ["remote", "get-url", "origin"]):
                    return "https://github.com/org/main.git\n";
                default:
                    throw new CommandException($"No {program} {string.Join(' ', args)}");
            }
        }

        /// <summary>Selects iterations 1 and 3, waiting for each selection's files.</summary>
        public static async Task SelectFirstAndThirdAsync(ReviewWindow window)
        {
            await WaitFor(() => IterationButtons(window).Length == 3 && window.FindControl<Border>("IterationBar")!.IsEnabled);
            await Click(IterationButtons(window)[0], () => Files(window).Contains("a1.txt"));
            await Click(IterationButtons(window)[2], () => Files(window).Contains("23.txt"));
            CollectionAssert.AreEqual(new[] { true, false, true }, Checked(window));
        }

        /// <summary>Posts an overview comment, which reloads the details, and waits for the overview to show it.</summary>
        public static async Task CommentAsync(ReviewWindow window, string text)
        {
            StackPanel Overview() => window.FindControl<ReviewOverviewView>("ReviewOverview")!.FindControl<StackPanel>("TimelineItems")!;
            // A composer stays read-only until its previous post's refresh finishes, and ignores posts until then.
            (await Find<DraftEditor>(Overview(), box => box.Placeholder == "Leave a comment (Markdown)" && !box.IsReadOnly)).Text = text;
            DocumentSurfaceTests.Click(await FindButton(Overview(), "Comment"));
            await WaitFor(() => Overview().GetVisualDescendants().OfType<SelectableTextBlock>().Any(block => block.Inlines?.Text == text)
                && Overview().GetVisualDescendants().OfType<DraftEditor>()
                    .Any(box => box.Placeholder == "Leave a comment (Markdown)" && !box.IsReadOnly));
        }

        /// <summary>Waits for the files of iterations 1 and 3 after a push of iteration 4, with only 4 marked new.</summary>
        public static async Task AssertKeptAfterPushAsync(ReviewWindow window)
        {
            await WaitFor(() => IterationButtons(window).Length == 4 && window.FindControl<Border>("IterationBar")!.IsEnabled
                && Files(window).SequenceEqual(["Overview", "23.txt", "a1.txt"]));
            CollectionAssert.AreEqual(new[] { true, false, true, false }, Checked(window));
            CollectionAssert.AreEqual(new[] { false, false, false, true },
                IterationButtons(window).Select(button => button.Classes.Contains("newIteration")).ToArray());
            Assert.IsFalse(window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AllIterationsToggle")!.IsChecked);
        }

        public static Avalonia.Controls.Primitives.ToggleButton[] IterationButtons(ReviewWindow window) =>
            window.FindControl<StackPanel>("IterationButtons")!.Children.OfType<Avalonia.Controls.Primitives.ToggleButton>().ToArray();

        public static bool[] Checked(ReviewWindow window) => IterationButtons(window).Select(button => button.IsChecked == true).ToArray();

        public static string[] Files(ReviewWindow window) => window.FindControl<ListBox>("ReviewFiles")!.Items.Cast<ReviewBrowserItem>()
            .Select(item => item.Path.Length == 0 ? item.Label : item.Path).ToArray();
    }

    [TestMethod]
    public Task RefreshKeepsTheIterationSelection() => s_session.Dispatch(async Task<bool> () =>
    {
        var pullRequest = new MovingPullRequest();
        var store = new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db"));
        store.Load();
        store.Save(WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review test", [])));
        var window = new ReviewWindow(null, pullRequest.Service(), store) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await window.OpenPullRequestAsync(new("checkout", "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false));
            await MovingPullRequest.SelectFirstAndThirdAsync(window);

            await MovingPullRequest.CommentAsync(window, "No push");
            Assert.AreEqual(1, pullRequest.Diffs, "Without a push the files aren't reloaded.");
            CollectionAssert.AreEqual(new[] { true, false, true }, MovingPullRequest.Checked(window));
            CollectionAssert.AreEqual(new[] { "Overview", "23.txt", "a1.txt" }, MovingPullRequest.Files(window));

            pullRequest.Head = '4';
            await MovingPullRequest.CommentAsync(window, "Pushed");
            await MovingPullRequest.AssertKeptAfterPushAsync(window);
            Assert.AreEqual(2, pullRequest.Diffs);
            return true;
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task RefreshFollowsSelectedCommitsThroughRewrittenHistory() => s_session.Dispatch(async Task<bool> () =>
    {
        var pullRequest = new MovingPullRequest { Reviewed = '2' };
        var store = new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db"));
        store.Load();
        store.Save(WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review test", [])));
        var window = new ReviewWindow(null, pullRequest.Service(), store) { Width = 1200, Height = 800 };
        window.Show();
        var all = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AllIterationsToggle")!;
        var since = window.FindControl<Button>("SinceReviewButton")!;
        try
        {
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await window.OpenPullRequestAsync(new("checkout", "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false));
            await MovingPullRequest.SelectFirstAndThirdAsync(window);

            // Commit 3 is replaced by 4: the selection keeps commit 1, and the replacement still needs review.
            pullRequest.History = "124";
            await MovingPullRequest.CommentAsync(window, "Replaced the last commit");
            await WaitFor(() => window.FindControl<Border>("IterationBar")!.IsEnabled
                && MovingPullRequest.Files(window).SequenceEqual(["Overview", "a1.txt"]));
            CollectionAssert.AreEqual(new[] { true, false, false }, MovingPullRequest.Checked(window));
            CollectionAssert.AreEqual(new[] { false, false, true }, MovingPullRequest.IterationButtons(window)
                .Select(button => button.Classes.Contains("newIteration")).ToArray());
            Assert.IsTrue(since.IsEnabled);
            since.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => MovingPullRequest.Files(window).SequenceEqual(["Overview", "24.txt"]));
            CollectionAssert.AreEqual(new[] { false, false, true }, MovingPullRequest.Checked(window));

            // Commit 4 moves to the front and its old neighbours are gone.
            pullRequest.History = "43";
            await MovingPullRequest.CommentAsync(window, "Reordered");
            await WaitFor(() => MovingPullRequest.IterationButtons(window).Length == 2
                && window.FindControl<Border>("IterationBar")!.IsEnabled
                && MovingPullRequest.Files(window).SequenceEqual(["Overview", "a4.txt"]));
            CollectionAssert.AreEqual(new[] { true, false }, MovingPullRequest.Checked(window));
            Assert.IsFalse(since.IsEnabled, "The reviewed commit is no longer in the history.");

            // No selected commit survives, so the whole pull request is shown.
            pullRequest.History = "56";
            await MovingPullRequest.CommentAsync(window, "Rewrote everything");
            await WaitFor(() => window.FindControl<Border>("IterationBar")!.IsEnabled && all.IsChecked == true
                && MovingPullRequest.Files(window).SequenceEqual(["Overview", "app.txt"]));
            CollectionAssert.AreEqual(new[] { false, false }, MovingPullRequest.Checked(window));
            return true;
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task InterruptedRefreshReloadsOnReturn() => s_session.Dispatch(async Task<bool> () =>
    {
        var checkout = Path.Combine(Path.GetTempPath(), "interrupted-refresh");
        var pullRequest = new MovingPullRequest { Checkout = checkout };
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]))
            .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Other", []));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            await WaitFor(() => title.Text == "Main" && requests.Items.OfType<PullRequest>().Any() && rail.IsEnabled);
            await window.OpenPullRequestAsync(new(checkout, "origin", "github.com/org/main", [], []),
                requests.Items.OfType<PullRequest>().Single());
            await MovingPullRequest.SelectFirstAndThirdAsync(window);

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pullRequest.Gate = gate;
            pullRequest.Head = '4';
            await MovingPullRequest.CommentAsync(window, "Pushed");
            await WaitFor(() => pullRequest.Diffs == 2);

            rail.SelectedIndex = 1;
            await WaitFor(() => title.Text == "Other");
            gate.SetResult();
            rail.SelectedIndex = 0;
            await WaitFor(() => title.Text == "Main");
            await MovingPullRequest.AssertKeptAfterPushAsync(window);
            Assert.AreEqual(3, pullRequest.Diffs, "Returning reloads the files the interrupted refresh didn't finish.");
            return true;
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ShiftClickAfterUncommittedChangesGoAwaySelectsARange() => s_session.Dispatch(async Task<bool> () =>
    {
        var checkout = Directory.CreateTempSubdirectory("review-anchor-");
        var pullRequest = new MovingPullRequest { Head = '2', Worktree = checkout.FullName, Dirty = true };
        var store = new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db"));
        store.Load();
        store.Save(WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review test", [])));
        var window = new ReviewWindow(null, pullRequest.Service(), store) { Width = 1200, Height = 800 };
        window.Show();
        var all = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AllIterationsToggle")!;
        try
        {
            await WaitFor(() => window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await window.OpenPullRequestAsync(new(checkout.FullName, "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false));
            await WaitFor(() => MovingPullRequest.IterationButtons(window) is [_, _, { Name: "UncommittedIteration" }]
                && window.FindControl<Border>("IterationBar")!.IsEnabled);
            await Click(MovingPullRequest.IterationButtons(window)[2], () => MovingPullRequest.Files(window).Contains("local.txt"));

            pullRequest.Head = '3';
            pullRequest.Dirty = false;
            await MovingPullRequest.CommentAsync(window, "Pushed and committed");
            await WaitFor(() => MovingPullRequest.IterationButtons(window).Select(button => button.Content).SequenceEqual(["1", "2", "3"])
                && window.FindControl<Border>("IterationBar")!.IsEnabled && all.IsChecked == true
                && MovingPullRequest.Files(window).Contains("app.txt"));

            var first = MovingPullRequest.IterationButtons(window)[0];
            window.UpdateLayout();
            var point = first.TranslatePoint(new Point(first.Bounds.Width / 2, first.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left, RawInputModifiers.Shift);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.Shift);
            await WaitFor(() => all.IsChecked == false && MovingPullRequest.Files(window).Contains("a1.txt"));
            CollectionAssert.AreEqual(new[] { true, false, false }, MovingPullRequest.Checked(window));
            return true;
        }
        finally
        {
            window.Close();
            checkout.Delete(recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CachedListingsShowWhileTheyRefresh() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, docs) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "docs")));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Docs",
            [WorkspaceItem.ForRepository(docs.Id), WorkspaceItem.ForPullRequest(docs.Id, 3)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var cachePath = Path.ChangeExtension(database, ".cache.db");
        using (var cache = new MetadataCacheStore(cachePath))
        {
            cache.Save(null, RepositoryKey("github.com/org/docs"), new ReviewWorkspace(Path.GetTempPath(), "", "github.com/org/docs",
                [new(5, "Cached guide", "octocat", false) { Repository = "github.com/org/docs" }], [], HasCheckout: false),
                DateTimeOffset.UtcNow.AddHours(-3));
            cache.SaveDetails(RepositoryKey("github.com/org/docs"), [new(3, "Old fix", "monalisa", false, "MERGED")], []);
        }

        var online = false;
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", var lookup, "--jq", ".id,.full_name"]) when online => Cataloged(lookup),
            ("gh", ["pr", "list", ..]) when online => Task.FromResult("""[{"number":6,"title":"Fresh guide","author":{"login":"hubot"},"isDraft":false}]"""),
            ("gh", ["issue", "list", ..]) when online => Task.FromResult("[]"),
            ("gh", ["pr", "view", "3", ..]) when online => Task.FromResult(
                """{"number":3,"title":"Old fix, renamed","author":{"login":"monalisa"},"isDraft":false,"state":"MERGED"}"""),
            _ => Task.FromException<string>(new CommandException("offline")),
        });

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database));
        var requests = window.FindControl<ListBox>("ItemTabs")!;
        var status = window.FindControl<TextBlock>("Status")!;
        try
        {
            window.Show();
            await WaitFor(() => status.Text?.StartsWith("Couldn't refresh", StringComparison.Ordinal) == true
                && requests.Items.OfType<PullRequest>().First().Title == "Old fix");
            CollectionAssert.AreEqual(new[] { "Old fix" },
                requests.Items.OfType<PullRequest>().Select(request => request.Title).ToArray(),
                "Only saved items belong in the sidebar, even when discovery results are cached.");
            StringAssert.EndsWith(requests.Items.OfType<PullRequest>().First().Summary, "· Merged");
            StringAssert.Contains(status.Text, "offline. Showing the lists from 3 hours ago.");
        }
        finally
        {
            window.Close();
        }

        online = true;
        window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database));
        requests = window.FindControl<ListBox>("ItemTabs")!;
        try
        {
            window.Show();
            await WaitFor(() => requests.Items.OfType<PullRequest>().FirstOrDefault()?.Title == "Old fix, renamed"
                && window.FindControl<TextBlock>("Status")!.Text?.StartsWith("1 open pull request", StringComparison.Ordinal) == true);
            Assert.AreEqual(1, requests.Items.OfType<PullRequest>().Count());
        }
        finally
        {
            window.Close();
        }

        using var refreshed = new MetadataCacheStore(cachePath);
        Assert.AreEqual("Fresh guide", refreshed.Load(null, RepositoryKey("github.com/org/docs"))!.Workspace.PullRequests.Single().Title);
        Assert.AreEqual("Old fix, renamed", refreshed.LoadPullRequestDetails(RepositoryKey("github.com/org/docs"), "github.com/org/docs", [3, 4])[3].Title);
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("offline")]
    [DataRow("late refresh")]
    [DataRow("late visit")]
    [DataRow("stale list")]
    public Task CachedPullRequestsMarkNewPushesUntilVisited(string scenario) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/docs";
        var oldHead = new string('a', 40);
        var newHead = new string('b', 40);
        var visitHead = new string('c', 40);
        var expectedHead = visitHead;
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var statePath = Path.ChangeExtension(database, ".review-state.db");
        var (seed, docs) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "docs")));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Docs",
            [WorkspaceItem.ForRepository(docs.Id), WorkspaceItem.ForPullRequest(docs.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        using (var state = new ReviewStateStore(statePath))
        {
            state.SetSeenHead(RepositoryKey(repository), 42, oldHead);
            state.SetSeenHead(RepositoryKey(repository), 43, oldHead);
        }

        var refreshWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var issues = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var visitWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visit = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var list = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshedList = $$"""[{"number":42,"title":"Refreshed title","headRefOid":"{{newHead}}"}]""";
        var details = $$"""{"baseRefOid":"{{oldHead}}","headRefOid":"{{visitHead}}","state":"OPEN","body":""}""";
        var service = new ReviewService((_, program, args, token) => (program, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", var lookup, "--jq", ".id,.full_name"]) => Cataloged(lookup),
            ("gh", ["pr", "list", ..]) when scenario == "stale list" => Hold(refreshWaiting, list, token),
            ("gh", ["pr", "list", ..]) when scenario != "offline" => Task.FromResult(refreshedList),
            ("gh", ["issue", "list", ..]) when scenario == "stale list" => Task.FromResult("[]"),
            ("gh", ["issue", "list", ..]) when scenario != "offline" => Hold(refreshWaiting, issues, token),
            ("gh", ["pr", "view", "42", .., "--json", var fields]) when fields.StartsWith("id,baseRefOid,", StringComparison.Ordinal) =>
                scenario == "late visit" ? Hold(visitWaiting, visit, token) : Task.FromResult(details),
            ("gh", ["pr", "diff", "42", ..]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException("offline")),
        });
        var listingService = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", var lookup, "--jq", ".id,.full_name"]) => Cataloged(lookup),
            ("gh", ["pr", "list", .., "--json", var fields]) when fields.Split(',').Contains("headRefOid") =>
                Task.FromResult($$"""
                    [{"number":42,"title":"Revise the guide","headRefOid":"{{newHead}}"},
                     {"number":43,"title":"Unpinned follow-up","headRefOid":"{{newHead}}"},
                     {"number":44,"title":"First-time review","headRefOid":"{{newHead}}"}]
                    """),
            _ => Task.FromException<string>(new CommandException("unexpected listing request")),
        });
        using (var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db")))
        {
            var requests = await listingService.ListPullRequestsAsync(Path.GetTempPath(), repository, TestContext.CancellationToken);
            cache.Save(null, RepositoryKey(repository), new(Path.GetTempPath(), "", repository, requests, [], HasCheckout: false), DateTimeOffset.UtcNow);
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        var sidebar = window.FindControl<ListBox>("ItemTabs")!;
        window.Show();
        try
        {
            await WaitFor(() => sidebar.ContainerFromIndex(0) is not null);
            Assert.IsTrue(VisibleMark(), "The pinned PR marks the cached head before any successful refresh.");

            var palette = window.FindControl<Palette.GoToPalette>("GoTo")!;
            var row = sidebar.ContainerFromIndex(0)!;
            row.Focus();
            KeyInput.Send(row, "\\po");
            await WaitFor(() => palette.Results.Items.OfType<Palette.GoToItem>().Count() == 3);
            Assert.IsTrue(Listing(43).Detail.StartsWith("New pushes", StringComparison.Ordinal));
            Assert.IsFalse(Listing(44).Detail.StartsWith("New pushes", StringComparison.Ordinal), "An unvisited PR has no visit to compare.");
            KeyInput.Send(palette.Query, "<Esc>");

            if (scenario != "offline")
                await refreshWaiting.Task.WaitAsync(TestContext.CancellationToken);

            sidebar.SelectedIndex = 0;
            KeyInput.Send(sidebar, "<CR>");
            if (scenario == "late visit")
            {
                await visitWaiting.Task.WaitAsync(TestContext.CancellationToken);
                await ReleaseRefreshAsync();
                visit.SetResult(details);
            }

            await WaitFor(() => sidebar.Items.OfType<PullRequest>().SingleOrDefault() is { HasNewPushes: false }
                && sidebar.ContainerFromIndex(0) is not null);
            Assert.IsFalse(VisibleMark(), "Visiting clears the mark even when the cached listing is behind the visit.");

            if (scenario == "stale list")
            {
                // The PR list request started before the visit, so its older head must not restore the mark.
                list.SetResult(refreshedList);
                await WaitFor(() => sidebar.Items.OfType<PullRequest>().SingleOrDefault()?.Title == "Refreshed title"
                    && sidebar.ContainerFromIndex(0) is not null);
                Assert.IsFalse(VisibleMark(), "A list response that started before the visit must not restore the mark.");
            }

            if (scenario == "late refresh")
            {
                // The PR list has already returned, but the issues list holds the combined refresh open.
                await ReleaseRefreshAsync();
                Assert.IsFalse(VisibleMark(), "A late refresh must not restore the superseded mark.");
                using (var stateAfterFirstVisit = new ReviewStateStore(statePath))
                    await WaitFor(() => stateAfterFirstVisit.Load(RepositoryKey(repository), 42).SeenHead == visitHead);

                expectedHead = new string('d', 40);
                details = $$"""{"baseRefOid":"{{oldHead}}","headRefOid":"{{expectedHead}}","state":"OPEN","body":""}""";
                sidebar.SelectedIndex = 0;
                KeyInput.Send(sidebar, "<CR>");
            }

            using var persisted = new ReviewStateStore(statePath);
            await WaitFor(() => persisted.Load(RepositoryKey(repository), 42).SeenHead == expectedHead);
        }
        finally
        {
            window.Close();
        }

        using var refreshed = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db"));
        Assert.AreEqual(expectedHead, refreshed.Load(null, RepositoryKey(repository))!.Workspace.PullRequests.Single(pr => pr.Number == 42).HeadCommit,
            "Restarting offline must not restore the superseded mark.");
        return true;

        async Task ReleaseRefreshAsync()
        {
            issues.SetResult("[]");
            await WaitFor(() => sidebar.Items.OfType<PullRequest>().SingleOrDefault()?.Title == "Refreshed title"
                && sidebar.ContainerFromIndex(0) is not null);
        }

        static Task<string> Hold(TaskCompletionSource waiting, TaskCompletionSource<string> response, CancellationToken token)
        {
            waiting.TrySetResult();
            return response.Task.WaitAsync(token);
        }

        bool VisibleMark() => sidebar.ContainerFromIndex(0)?.GetVisualDescendants().OfType<TextBlock>()
            .Any(text => text.IsVisible && text.Text == "New pushes") == true;

        Palette.GoToItem Listing(int number) => window.FindControl<Palette.GoToPalette>("GoTo")!.Results.Items
            .OfType<Palette.GoToItem>().Single(item => item.Target is PullRequest pr && pr.Number == number);
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CachedListingsKeepNewerPushesAfterAVisit() => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/docs";
        var oldHead = new string('a', 40);
        var visitHead = new string('c', 40);
        var newHead = new string('d', 40);
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var statePath = Path.ChangeExtension(database, ".review-state.db");
        var (seed, docs) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "docs")));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Docs",
                [WorkspaceItem.ForRepository(docs.Id), WorkspaceItem.ForPullRequest(docs.Id, 42)]))
            .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Other", []));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        using (var state = new ReviewStateStore(statePath))
            state.SetSeenHead(RepositoryKey(repository), 42, oldHead);

        var listHead = oldHead;
        var listsOnline = true;
        var details = $$"""{"baseRefOid":"{{oldHead}}","headRefOid":"{{visitHead}}","state":"OPEN","body":""}""";
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", var lookup, "--jq", ".id,.full_name"]) => Cataloged(lookup),
            ("gh", ["pr", "list", ..]) when listsOnline =>
                Task.FromResult($$"""[{"number":42,"title":"Revise the guide","headRefOid":"{{listHead}}"}]"""),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["pr", "view", "42", .., "--json", var fields]) when fields.StartsWith("id,baseRefOid,", StringComparison.Ordinal) =>
                Task.FromResult(details),
            ("gh", ["pr", "diff", "42", ..]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException("offline")),
        });

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        var sidebar = window.FindControl<ListBox>("ItemTabs")!;
        var rail = window.FindControl<ListBox>("WorkspaceRail")!;
        window.Show();
        try
        {
            await WaitFor(() => sidebar.Items.OfType<PullRequest>().SingleOrDefault()?.HeadCommit == oldHead
                && sidebar.ContainerFromIndex(0) is not null);
            Assert.IsFalse(VisibleMark());

            sidebar.SelectedIndex = 0;
            KeyInput.Send(sidebar, "<CR>");
            using (var persisted = new ReviewStateStore(statePath))
                await WaitFor(() => persisted.Load(RepositoryKey(repository), 42).SeenHead == visitHead);

            listHead = newHead;
            await RefreshAsync(() => sidebar.Items.OfType<PullRequest>().SingleOrDefault()?.HeadCommit == newHead);
            Assert.IsTrue(VisibleMark(), "A push after the visit is marked.");

            listsOnline = false;
            rail.SelectedIndex = 1;
            await WaitFor(() => !sidebar.Items.OfType<PullRequest>().Any());
            rail.SelectedIndex = 0;
            await WaitFor(() => sidebar.Items.OfType<PullRequest>().SingleOrDefault() is not null && sidebar.ContainerFromIndex(0) is not null);
            Assert.AreEqual(newHead, sidebar.Items.OfType<PullRequest>().Single().HeadCommit);
            Assert.IsTrue(VisibleMark(), "Reloading the cached listing keeps the push made after the visit.");

            // Only the issues refresh succeeds, so the cached pull requests are saved again.
            DateTimeOffset Fetched()
            {
                using var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db"));
                return cache.Load(null, RepositoryKey(repository))!.FetchedAt;
            }

            var before = Fetched();
            await Task.Delay(5);
            await RefreshAsync(() => Fetched() > before);
            Assert.IsTrue(VisibleMark());
        }
        finally
        {
            window.Close();
        }

        using var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db"));
        Assert.AreEqual(newHead, cache.Load(null, RepositoryKey(repository))!.Workspace.PullRequests.Single().HeadCommit,
            "A later refresh must not save the visit's older head over the newer one.");
        return true;

        async Task RefreshAsync(Func<bool> done)
        {
            window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => done() && sidebar.ContainerFromIndex(0) is not null);
        }

        bool VisibleMark() => sidebar.ContainerFromIndex(0)?.GetVisualDescendants().OfType<TextBlock>()
            .Any(text => text.IsVisible && text.Text == "New pushes") == true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("startup refresh")]
    [DataRow("visit in flight")]
    public Task NewerListedHeadsSurviveOlderResponses(string scenario) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/docs";
        var oldHead = new string('a', 40);
        var startupHead = new string('b', 40);
        var visitHead = new string('c', 40);
        var newHead = new string('d', 40);
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var statePath = Path.ChangeExtension(database, ".review-state.db");
        var (seed, docs) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "docs")));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Docs",
            [WorkspaceItem.ForRepository(docs.Id), WorkspaceItem.ForPullRequest(docs.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        using (var state = new ReviewStateStore(statePath))
            state.SetSeenHead(RepositoryKey(repository), 42, oldHead);

        using (var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db")))
            cache.Save(null, RepositoryKey(repository), new(Path.GetTempPath(), "", repository,
                [new PullRequest(42, "Cached title", "dev", false) { Repository = repository, HeadCommit = oldHead }], [],
                HasCheckout: false), DateTimeOffset.UtcNow);

        var listHead = scenario == "startup refresh" ? startupHead : oldHead;
        var listTitle = "Startup title";
        var issueCalls = 0;
        var startupWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startupIssues = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var visitWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visit = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var details = $$"""{"baseRefOid":"{{oldHead}}","headRefOid":"{{visitHead}}","state":"OPEN","body":""}""";
        var service = new ReviewService((_, program, args, token) => (program, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", var lookup, "--jq", ".id,.full_name"]) => Cataloged(lookup),
            ("gh", ["pr", "list", ..]) =>
                Task.FromResult($$"""[{"number":42,"title":"{{listTitle}}","headRefOid":"{{listHead}}"}]"""),
            ("gh", ["issue", "list", ..]) when Interlocked.Increment(ref issueCalls) == 1 && scenario == "startup refresh" =>
                Hold(startupWaiting, startupIssues, token),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["pr", "view", "42", .., "--json", var fields]) when fields.StartsWith("id,baseRefOid,", StringComparison.Ordinal) =>
                scenario == "visit in flight" ? Hold(visitWaiting, visit, token) : Task.FromResult(details),
            ("gh", ["pr", "diff", "42", ..]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException("offline")),
        });

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        var sidebar = window.FindControl<ListBox>("ItemTabs")!;
        window.Show();
        try
        {
            if (scenario == "startup refresh")
            {
                await startupWaiting.Task.WaitAsync(TestContext.CancellationToken);
                await WaitFor(() => Listed()?.Title == "Cached title" && sidebar.ContainerFromIndex(0) is not null);
            }
            else
            {
                await WaitFor(() => Listed()?.Title == "Startup title" && sidebar.ContainerFromIndex(0) is not null);
            }

            sidebar.SelectedIndex = 0;
            KeyInput.Send(sidebar, "<CR>");
            if (scenario == "visit in flight")
                await visitWaiting.Task.WaitAsync(TestContext.CancellationToken);
            else
                await SeenHeadIs(visitHead);

            // A listing requested after the visit started sees a newer push.
            listHead = newHead;
            listTitle = "Manual title";
            window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => Listed()?.HeadCommit == newHead && sidebar.ContainerFromIndex(0) is not null);
            await WaitFor(() => CachedHead() == newHead);
            Assert.IsTrue(VisibleMark());

            if (scenario == "startup refresh")
            {
                startupIssues.SetResult("[]");
                await WaitFor(() => Listed()?.Title == "Startup title" && sidebar.ContainerFromIndex(0) is not null);
            }
            else
            {
                visit.SetResult(details);
                await SeenHeadIs(visitHead);
            }

            await WaitFor(() => window.IsVisible && sidebar.ContainerFromIndex(0) is not null);
            Assert.AreEqual(newHead, Listed()?.HeadCommit, "An older response must not replace the newer listed head.");
            Assert.IsTrue(VisibleMark(), "The push listed after the visit stays marked.");
        }
        finally
        {
            window.Close();
        }

        Assert.AreEqual(newHead, CachedHead(), "Restarting offline must keep the push listed after the visit.");
        return true;

        PullRequest? Listed() => sidebar.Items.OfType<PullRequest>().SingleOrDefault();

        string? CachedHead()
        {
            using var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db"));
            return cache.Load(null, RepositoryKey(repository))?.Workspace.PullRequests.SingleOrDefault()?.HeadCommit;
        }

        async Task SeenHeadIs(string head)
        {
            using var persisted = new ReviewStateStore(statePath);
            await WaitFor(() => persisted.Load(RepositoryKey(repository), 42).SeenHead == head);
        }

        static Task<string> Hold(TaskCompletionSource waiting, TaskCompletionSource<string> response, CancellationToken token)
        {
            waiting.TrySetResult();
            return response.Task.WaitAsync(token);
        }

        bool VisibleMark() => sidebar.ContainerFromIndex(0)?.GetVisualDescendants().OfType<TextBlock>()
            .Any(text => text.IsVisible && text.Text == "New pushes") == true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task StartupPrunesOnlyStaleCacheRows() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, docs) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "docs")));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Docs",
            [WorkspaceItem.ForRepository(docs.Id), WorkspaceItem.ForPullRequest(docs.Id, 3)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        const string retained = "github.com/org/docs";
        const string removed = "github.com/org/removed";
        var cachePath = Path.ChangeExtension(database, ".cache.db");
        using (var cache = new MetadataCacheStore(cachePath))
        {
            foreach (var repository in new[] { retained, removed })
            {
                cache.Save(null, RepositoryKey(repository), new ReviewWorkspace(Path.GetTempPath(), "", repository,
                    [new(5, "Cached guide", "octocat", false) { Repository = repository }], [], HasCheckout: false),
                    DateTimeOffset.UtcNow.AddHours(-3));
                cache.SaveDetails(RepositoryKey(repository),
                    [new(3, "Pinned fix", "monalisa", false, "MERGED"), new(4, "Unpinned", "monalisa", false)], []);
            }
        }

        var service = new ReviewService((_, _, _, _) => Task.FromException<string>(new CommandException("offline")));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database));
        try
        {
            window.Show();
            await WaitFor(() =>
            {
                using var cache = new MetadataCacheStore(cachePath);
                return cache.Load(null, RepositoryKey(removed)) is null;
            });
        }
        finally
        {
            window.Close();
        }

        using var pruned = new MetadataCacheStore(cachePath);
        Assert.AreEqual(5, pruned.Load(null, RepositoryKey(retained))!.Workspace.PullRequests.Single().Number);
        CollectionAssert.AreEqual(new[] { 3 }, pruned.LoadPullRequestDetails(RepositoryKey(retained), retained, [3, 4]).Keys.ToArray());
        Assert.IsEmpty(pruned.LoadPullRequestDetails(RepositoryKey(removed), removed, [3, 4]));
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task MovingTheOpenPullRequestRecordsTheVisit() => s_session.Dispatch(async Task<bool> () =>
    {
        var checkout = Path.Combine(Path.GetTempPath(), "moved-visit");
        var pullRequest = new MovingPullRequest { Checkout = checkout, ListedHead = '3' };
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout)));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            await WaitFor(() => requests.Items.OfType<PullRequest>().Any() && requests.ContainerFromIndex(0) is not null);
            await window.OpenPullRequestAsync(new(checkout, "origin", "github.com/org/main", [], []),
                requests.Items.OfType<PullRequest>().Single());
            using var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
            await WaitFor(() => state.Load(RepositoryKey("github.com/org/main"), 42).SeenHead == new string('3', 40));

            // Posting reloads the open pull request, which moves it to the new push.
            pullRequest.Head = '4';
            pullRequest.ListedHead = '4';
            await MovingPullRequest.CommentAsync(window, "Pushed");
            await WaitFor(() => state.Load(RepositoryKey("github.com/org/main"), 42).SeenHead == new string('4', 40));

            window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => requests.Items.OfType<PullRequest>().SingleOrDefault()?.HeadCommit == new string('4', 40)
                && requests.ContainerFromIndex(requests.Items.IndexOf(requests.Items.OfType<PullRequest>().Single())) is not null);
            Assert.IsFalse(requests.Items.OfType<PullRequest>().Single().HasNewPushes,
                "The push the open pull request moved to has been seen.");
            return true;
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ReloadingAfterLeavingThePullRequestKeepsItsPushUnseen() => s_session.Dispatch(async Task<bool> () =>
    {
        var checkout = Path.Combine(Path.GetTempPath(), "left-reload");
        var pullRequest = new MovingPullRequest { Checkout = checkout, ListedHead = '3' };
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout)));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]))
            .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Pins", [WorkspaceItem.ForPullRequest(main.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            await WaitFor(() => title.Text == "Main" && requests.Items.OfType<PullRequest>().Any() && rail.IsEnabled);
            await window.OpenPullRequestAsync(new(checkout, "origin", "github.com/org/main", [], []),
                requests.Items.OfType<PullRequest>().Single());
            using var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
            await WaitFor(() => state.Load(RepositoryKey("github.com/org/main"), 42).SeenHead == new string('3', 40));
            await WaitFor(() => pullRequest.ThreadLoads > 0);

            // Posting reloads the pull request, which has moved, but the reviewer leaves before the reload finishes.
            pullRequest.Head = '4';
            pullRequest.ListedHead = '4';
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pullRequest.DetailsGate = gate;
            var overview = window.FindControl<ReviewOverviewView>("ReviewOverview")!.FindControl<StackPanel>("TimelineItems")!;
            (await Find<DraftEditor>(overview, box => box.Placeholder == "Leave a comment (Markdown)" && !box.IsReadOnly)).Text = "Pushed";
            Click(await FindButton(overview, "Comment"));
            await pullRequest.DetailsWaiting.Task.WaitAsync(TestContext.CancellationToken);

            rail.SelectedIndex = 1;
            await WaitFor(() => title.Text == "Pins" && Marked());
            var loads = pullRequest.ThreadLoads;
            gate.SetResult();
            await WaitFor(() => pullRequest.ThreadLoads > loads);
            await Task.Delay(200);
            Assert.AreEqual(new string('3', 40), state.Load(RepositoryKey("github.com/org/main"), 42).SeenHead,
                "A reload that finishes after leaving doesn't show the new head.");
            Assert.IsTrue(Marked());

            rail.SelectedIndex = 0;
            await WaitFor(() => title.Text == "Main" && state.Load(RepositoryKey("github.com/org/main"), 42).SeenHead == new string('4', 40));
            return true;

            bool Marked() => requests.Items.OfType<PullRequest>().SingleOrDefault() is { HasNewPushes: true } request
                && requests.ContainerFromIndex(requests.Items.IndexOf(request))?
                    .GetVisualDescendants().OfType<TextBlock>().Any(text => text.IsVisible && text.Text == "New pushes") == true;
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ReloadFinishingBehindAnIssueMarksItsPush() => s_session.Dispatch(async Task<bool> () =>
    {
        var checkout = Path.Combine(Path.GetTempPath(), "issue-reload");
        var pullRequest = new MovingPullRequest { Checkout = checkout, ListedHead = '3', HasIssue = true };
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout)));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42), WorkspaceItem.ForIssue(main.Id, 7)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            var status = window.FindControl<TextBlock>("Status")!;
            await WaitFor(() => requests.Items.OfType<PullRequest>().Any() && requests.Items.OfType<Issue>().Any());
            await window.OpenPullRequestAsync(new(checkout, "origin", "github.com/org/main", [], []),
                requests.Items.OfType<PullRequest>().Single());
            using var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
            await WaitFor(() => state.Load(RepositoryKey("github.com/org/main"), 42).SeenHead == new string('3', 40) && pullRequest.ThreadLoads > 0);

            // Posting reloads the pull request, which has moved, but the reviewer turns to the issue before it finishes.
            pullRequest.Head = '4';
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pullRequest.DetailsGate = gate;
            var overview = window.FindControl<ReviewOverviewView>("ReviewOverview")!.FindControl<StackPanel>("TimelineItems")!;
            (await Find<DraftEditor>(overview, box => box.Placeholder == "Leave a comment (Markdown)" && !box.IsReadOnly)).Text = "Pushed";
            Click(await FindButton(overview, "Comment"));
            await pullRequest.DetailsWaiting.Task.WaitAsync(TestContext.CancellationToken);

            requests.SelectedItem = requests.Items.OfType<Issue>().Single();
            KeyInput.Send(requests, "<CR>");
            await WaitFor(() => status.Text?.Contains("Issue #7", StringComparison.Ordinal) == true);
            var loads = pullRequest.ThreadLoads;
            gate.SetResult();
            await WaitFor(() => pullRequest.ThreadLoads > loads);

            await WaitFor(() => requests.Items.OfType<PullRequest>().SingleOrDefault()?.HeadCommit == new string('4', 40) && Marked());
            Assert.AreEqual(new string('3', 40), state.Load(RepositoryKey("github.com/org/main"), 42).SeenHead,
                "The push found behind the issue isn't visited.");
            return true;

            bool Marked() => requests.Items.OfType<PullRequest>().SingleOrDefault() is { HasNewPushes: true } request
                && requests.ContainerFromIndex(requests.Items.IndexOf(request))?
                    .GetVisualDescendants().OfType<TextBlock>().Any(text => text.IsVisible && text.Text == "New pushes") == true;
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("settings reload")]
    [DataRow("settings reopen")]
    [DataRow("settings force-push")]
    [DataRow("settings switch")]
    [DataRow("maximized items")]
    public Task HiddenReviewDoesNotVisitNewPush(string scenario) => s_session.Dispatch(async Task<bool> () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Path.Combine(Path.GetTempPath(), "hidden-review");
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var pullRequest = new MovingPullRequest { Checkout = checkout, ListedHead = '3' };
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout)));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]))
            .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Other", [WorkspaceItem.ForPullRequest(main.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Show();
        try
        {
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            var diff = window.FindControl<Grid>("DiffPane")!;
            var iterationBar = window.FindControl<Border>("IterationBar")!;
            var workspace = new ReviewWorkspace(checkout, "origin", repository, [], []);
            await WaitFor(() => requests.Items.OfType<PullRequest>().Any());
            await window.OpenPullRequestAsync(workspace, Listed());
            using var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
            var previousHead = new string('3', 40);
            var nextHead = new string('4', 40);
            await WaitFor(() => state.Load(RepositoryKey(repository), 42).SeenHead == previousHead && pullRequest.ThreadLoads > 0);

            var reverted = scenario == "settings force-push";
            if (reverted)
            {
                // The listing sees the new push, then a force-push returns to the head still open in the review.
                pullRequest.ListedHead = '4';
                Click(window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items"));
                await WaitFor(() => Listed().HeadCommit == nextHead && Listed().HasNewPushes);
            }
            else
            {
                pullRequest.Head = '4';
            }

            pullRequest.DetailsGate = gate;
            var diffs = pullRequest.Diffs;
            var reload = scenario == "settings reopen"
                ? window.OpenPullRequestAsync(workspace, Listed()) : MovingPullRequest.CommentAsync(window, "Refresh");
            await pullRequest.DetailsWaiting.Task.WaitAsync(TestContext.CancellationToken);

            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            var itemsGroup = dock.Layout.GroupOf(ReviewWindow.Panes.Items)!.Id;
            var settingsPage = window.FindControl<Grid>("SettingsPage")!;
            if (scenario == "maximized items")
            {
                dock.ToggleMaximized(itemsGroup);
                Assert.IsFalse(dock.IsShown(ReviewWindow.Panes.Document));
            }
            else
            {
                var settings = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SettingsButton")!;
                settings.IsChecked = true;
                Click(settings);
                Assert.IsTrue(settingsPage.IsVisible);
                Assert.IsFalse(diff.IsEffectivelyVisible);
            }

            gate.SetResult();
            await reload;
            if (reverted)
            {
                Assert.AreEqual(previousHead, Listed().HeadCommit, "The reload replaces the listing's head after a force-push.");
                Assert.IsFalse(Listed().HasNewPushes);
            }
            else
            {
                await WaitFor(() => Listed().HeadCommit == nextHead && pullRequest.Diffs > diffs && iterationBar.IsEnabled);
                Assert.IsTrue(Listed().HasNewPushes, "The new head is still unseen while the review is hidden.");
            }
            Assert.AreEqual(previousHead, state.Load(RepositoryKey(repository), 42).SeenHead);

            if (scenario == "maximized items")
                dock.ToggleMaximized(itemsGroup);
            else if (scenario == "settings switch")
            {
                var rail = window.FindControl<ListBox>("WorkspaceRail")!;
                rail.SelectedIndex = 1;
                await WaitFor(() => !settingsPage.IsVisible && window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Other"
                    && requests.Items.OfType<PullRequest>().SingleOrDefault()?.HeadCommit == nextHead);
                Assert.IsTrue(Listed().HasNewPushes);
                Assert.AreEqual(previousHead, state.Load(RepositoryKey(repository), 42).SeenHead, "Switching from Settings does not visit the outgoing review.");
                rail.SelectedIndex = 0;
            }
            else
                Click(await FindButton(settingsPage, "Done"));
            await WaitFor(() => diff.IsEffectivelyVisible && dock.IsShown(ReviewWindow.Panes.Document)
                && requests.Items.OfType<PullRequest>().SingleOrDefault() is { HasNewPushes: false }
                && state.Load(RepositoryKey(repository), 42).SeenHead == (reverted ? previousHead : nextHead));
            return true;

            PullRequest Listed() => requests.Items.OfType<PullRequest>().Single();
        }
        finally
        {
            gate.TrySetResult();
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task RefreshingFilesKeepsANewerSeenHead() => s_session.Dispatch(async Task<bool> () =>
    {
        var checkout = Directory.CreateTempSubdirectory("seen-refresh-");
        var pullRequest = new MovingPullRequest { Checkout = checkout.FullName, Worktree = checkout.FullName, ListedHead = '3' };
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(
            Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout.FullName)));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]))
            .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Pins", [WorkspaceItem.ForPullRequest(main.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            var workspace = new ReviewWorkspace(checkout.FullName, "origin", "github.com/org/main", [], []);
            using var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
            await WaitFor(() => title.Text == "Main" && requests.Items.OfType<PullRequest>().Any() && rail.IsEnabled);
            await window.OpenPullRequestAsync(workspace, requests.Items.OfType<PullRequest>().Single());
            await WaitFor(() => state.Load(RepositoryKey("github.com/org/main"), 42).SeenHead == new string('3', 40)
                && window.FindControl<Border>("IterationBar")!.IsEnabled);

            // The pull request is visited at a newer push from another workspace.
            pullRequest.Head = '4';
            pullRequest.ListedHead = '4';
            rail.SelectedIndex = 1;
            await WaitFor(() => title.Text == "Pins" && requests.Items.OfType<PullRequest>().SingleOrDefault()?.HeadCommit == new string('4', 40));
            await window.OpenPullRequestAsync(workspace, requests.Items.OfType<PullRequest>().Single());
            await WaitFor(() => state.Load(RepositoryKey("github.com/org/main"), 42).SeenHead == new string('4', 40));

            // Back in the first workspace, a working-tree change reloads the files of the document still at the older head.
            rail.SelectedIndex = 0;
            await WaitFor(() => title.Text == "Main" && requests.ContainerFromIndex(0) is not null
                && window.FindControl<Border>("IterationBar")!.IsEnabled);
            // A change made before the app watches the checkout is only found when the window is activated again.
            await WaitFor(() => window.IsWatching(checkout.FullName));
            var diffs = pullRequest.Diffs;
            pullRequest.Dirty = true;
            File.WriteAllText(Path.Combine(checkout.FullName, "app.txt"), "changed\n");
            await WaitFor(() => pullRequest.Diffs > diffs && window.FindControl<Border>("IterationBar")!.IsEnabled);
            Assert.AreEqual(new string('4', 40), state.Load(RepositoryKey("github.com/org/main"), 42).SeenHead,
                "Reloading files at an unchanged head doesn't roll back the seen head.");
            Assert.IsFalse(requests.Items.OfType<PullRequest>().Single().HasNewPushes);
            return true;
        }
        finally
        {
            window.Close();
            checkout.Delete(recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public Task ShowingAnOlderReloadKeepsANewerSeenHead(bool visited, bool listedAfter) => s_session.Dispatch(async Task<bool> () =>
    {
        var checkout = Path.Combine(Path.GetTempPath(), "older-reload");
        var pullRequest = new MovingPullRequest { Checkout = checkout, ListedHead = '3' };
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout)));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]))
            .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Pins", [WorkspaceItem.ForPullRequest(main.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            var workspace = new ReviewWorkspace(checkout, "origin", "github.com/org/main", [], []);
            using var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
            await WaitFor(() => title.Text == "Main" && requests.Items.OfType<PullRequest>().Any() && rail.IsEnabled);
            await window.OpenPullRequestAsync(workspace, requests.Items.OfType<PullRequest>().Single());
            await WaitFor(() => state.Load(RepositoryKey("github.com/org/main"), 42).SeenHead == new string('3', 40) && pullRequest.ThreadLoads > 0);

            // Posting reloads the pull request at 4, which finishes after the reviewer has left it.
            pullRequest.Head = '4';
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pullRequest.DetailsGate = gate;
            var overview = window.FindControl<ReviewOverviewView>("ReviewOverview")!.FindControl<StackPanel>("TimelineItems")!;
            (await Find<DraftEditor>(overview, box => box.Placeholder == "Leave a comment (Markdown)" && !box.IsReadOnly)).Text = "Pushed";
            Click(await FindButton(overview, "Comment"));
            await pullRequest.DetailsWaiting.Task.WaitAsync(TestContext.CancellationToken);
            rail.SelectedIndex = 1;
            await WaitFor(() => title.Text == "Pins");
            var loads = pullRequest.ThreadLoads;
            gate.SetResult();
            await WaitFor(() => pullRequest.ThreadLoads > loads);

            // Then 5 is pushed and listed, and maybe visited, from the other workspace.
            pullRequest.Head = '5';
            pullRequest.ListedHead = '5';
            window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => requests.Items.OfType<PullRequest>().SingleOrDefault()?.HeadCommit == new string('5', 40));
            if (visited)
            {
                await window.OpenPullRequestAsync(workspace, requests.Items.OfType<PullRequest>().Single());
                await WaitFor(() => state.Load(RepositoryKey("github.com/org/main"), 42).SeenHead == new string('5', 40));
            }

            if (listedAfter)
            {
                pullRequest.Head = '6';
                pullRequest.ListedHead = '6';
                window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await WaitFor(() => requests.Items.OfType<PullRequest>().SingleOrDefault()?.HeadCommit == new string('6', 40));
            }

            // Returning shows the first document's reload at 4, which is older than any head observed since.
            var diffs = pullRequest.Diffs;
            rail.SelectedIndex = 0;
            await WaitFor(() => title.Text == "Main" && pullRequest.Diffs > diffs && requests.ContainerFromIndex(0) is not null
                && window.FindControl<Border>("IterationBar")!.IsEnabled);
            await WaitFor(() => state.Load(RepositoryKey("github.com/org/main"), 42).SeenHead == new string(visited ? '5' : '4', 40));
            Assert.AreEqual(new string(visited ? '5' : '4', 40), state.Load(RepositoryKey("github.com/org/main"), 42).SeenHead,
                "Showing an older reload records it as seen unless a newer head was seen.");
            Assert.AreEqual(!visited || listedAfter, requests.Items.OfType<PullRequest>().Single().HasNewPushes);
            return true;
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task RestoredWorkspacesKeepNewerPushes() => s_session.Dispatch(async Task<bool> () =>
    {
        var checkout = Path.Combine(Path.GetTempPath(), "restored-pushes");
        var pullRequest = new MovingPullRequest { Checkout = checkout, ListedHead = '3' };
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout)));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]))
            .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Pins", [WorkspaceItem.ForPullRequest(main.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            await WaitFor(() => title.Text == "Main" && requests.Items.OfType<PullRequest>().Any() && rail.IsEnabled);
            await window.OpenPullRequestAsync(new(checkout, "origin", "github.com/org/main", [], []),
                requests.Items.OfType<PullRequest>().Single());
            using (var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db")))
                await WaitFor(() => state.Load(RepositoryKey("github.com/org/main"), 42).SeenHead == new string('3', 40));

            pullRequest.Head = '4';
            pullRequest.ListedHead = '4';
            rail.SelectedIndex = 1;
            await WaitFor(() => title.Text == "Pins" && Marked());

            rail.SelectedIndex = 0;
            await WaitFor(() => title.Text == "Main" && requests.ContainerFromIndex(0) is not null);
            Assert.AreEqual(new string('4', 40), requests.Items.OfType<PullRequest>().Single().HeadCommit);
            Assert.IsTrue(Marked(), "Restoring the workspace keeps the push listed elsewhere.");
            return true;

            bool Marked() => requests.Items.OfType<PullRequest>().SingleOrDefault() is { HasNewPushes: true }
                && requests.ContainerFromIndex(requests.Items.IndexOf(requests.Items.OfType<PullRequest>().Single()))?
                    .GetVisualDescendants().OfType<TextBlock>().Any(text => text.IsVisible && text.Text == "New pushes") == true;
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("late pin")]
    [DataRow("pin after listing")]
    [DataRow("startup listing")]
    public Task PinnedHeadsStayNewest(string scenario) => s_session.Dispatch<bool>(async () =>
    {
        const string repository = "github.com/org/docs";
        static string Sha(char c) => new(c, 40);
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var statePath = Path.ChangeExtension(database, ".review-state.db");
        var cachePath = Path.ChangeExtension(database, ".cache.db");
        var (seed, docs) = WorkspaceCatalog.Empty.AddRepository(Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "docs")));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Docs",
            [WorkspaceItem.ForRepository(docs.Id), WorkspaceItem.ForPullRequest(docs.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        using (var state = new ReviewStateStore(statePath))
            state.SetSeenHead(RepositoryKey(repository), 42, Sha(scenario == "late pin" ? 'a' : 'b'));
        using (var cache = new MetadataCacheStore(cachePath))
        {
            if (scenario == "startup listing")
                cache.Save(null, RepositoryKey(repository), new(Path.GetTempPath(), "", repository, [], [], HasCheckout: false), DateTimeOffset.UtcNow);
            else
                cache.SaveDetails(RepositoryKey(repository), [new PullRequest(42, "Cached pin", "dev", false, "OPEN")
                    { HeadCommit = Sha(scenario == "late pin" ? 'a' : 'b') }], []);
        }

        var listCalls = 0;
        var issueCalls = 0;
        var pinCalls = 0;
        var pinHead = 'b';
        var startupWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startupIssues = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pinWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pin = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var details = $$"""{"baseRefOid":"{{Sha('a')}}","headRefOid":"{{Sha('c')}}","state":"OPEN","body":""}""";
        var service = new ReviewService((_, program, args, token) => (program, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", var lookup, "--jq", ".id,.full_name"]) => Cataloged(lookup),
            ("gh", ["pr", "list", ..]) => Task.FromResult(Listing(Interlocked.Increment(ref listCalls))),
            ("gh", ["issue", "list", ..]) when Interlocked.Increment(ref issueCalls) == 1 && scenario == "startup listing" =>
                Hold(startupWaiting, startupIssues, token),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["pr", "view", "42", .., "--json", var fields]) when fields.StartsWith("number,", StringComparison.Ordinal) =>
                Interlocked.Increment(ref pinCalls) switch
                {
                    1 when scenario != "startup listing" => Hold(pinWaiting, pin, token),
                    > 1 when scenario == "pin after listing" => Task.FromException<string>(new CommandException("offline")),
                    _ => Task.FromResult(Pin(pinHead)),
                },
            ("gh", ["pr", "view", "42", .., "--json", var fields]) when fields.StartsWith("id,baseRefOid,", StringComparison.Ordinal) =>
                Task.FromResult(details),
            ("gh", ["pr", "diff", "42", ..]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException("offline")),
        });

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        var sidebar = window.FindControl<ListBox>("ItemTabs")!;
        window.Show();
        try
        {
            switch (scenario)
            {
                case "late pin":
                    // The pinned fetch starts before the visit and answers after it.
                    await pinWaiting.Task.WaitAsync(TestContext.CancellationToken);
                    await WaitFor(() => Listed()?.Title == "Cached pin" && sidebar.ContainerFromIndex(0) is not null);
                    sidebar.SelectedIndex = 0;
                    KeyInput.Send(sidebar, "<CR>");
                    await SeenHeadIs(Sha('c'));
                    await WaitFor(() => Listed()?.HeadCommit == Sha('c') && sidebar.ContainerFromIndex(0) is not null);
                    pin.SetResult(Pin('b'));
                    await WaitFor(() => Listed()?.Title == "Fetched pin" && sidebar.ContainerFromIndex(0) is not null);
                    Assert.AreEqual(Sha('c'), Listed()!.HeadCommit);
                    Assert.IsFalse(VisibleMark(), "A pinned response older than the visit must not restore the mark.");
                    await WaitFor(() => CachedPin() == Sha('c'));
                    break;

                case "pin after listing":
                    // The pinned fetch starts before a refresh lists the newer push, and answers after it.
                    await pinWaiting.Task.WaitAsync(TestContext.CancellationToken);
                    await WaitFor(() => Listed()?.Title == "Cached pin" && sidebar.ContainerFromIndex(0) is not null);
                    await RefreshAsync(() => Listed()?.HeadCommit == Sha('d'));
                    Assert.IsTrue(VisibleMark());
                    pin.SetResult(Pin('b'));
                    await WaitFor(() => CachedTitle() == "Fetched pin");

                    // The pull request leaves the open listing and its fetch fails, so the cached pin shows.
                    await RefreshAsync(() => Listed()?.Title == "Fetched pin");
                    Assert.AreEqual(Sha('d'), Listed()!.HeadCommit);
                    Assert.IsTrue(VisibleMark(), "The cached pin keeps the push the listing saw.");
                    await WaitFor(() => CachedPin() == Sha('d'));
                    break;

                case "startup listing":
                    // Startup lists the pull request at an older head while its issues are still loading.
                    await startupWaiting.Task.WaitAsync(TestContext.CancellationToken);
                    await WaitFor(() => Listed()?.HeadCommit == Sha('b') && sidebar.ContainerFromIndex(0) is not null);
                    pinHead = 'd';
                    await RefreshAsync(() => Listed()?.HeadCommit == Sha('d'));
                    Assert.IsTrue(VisibleMark());
                    startupIssues.SetResult("[]");
                    await WaitFor(() => Listed()?.Title == "Startup listing" && sidebar.ContainerFromIndex(0) is not null);
                    Assert.AreEqual(Sha('d'), Listed()!.HeadCommit);
                    Assert.IsTrue(VisibleMark(), "A delayed startup listing must not hide the pinned push.");
                    await WaitFor(() => CachedListing() == Sha('d'));
                    break;
            }
        }
        finally
        {
            window.Close();
        }

        return true;

        string Listing(int call) => (scenario, call) switch
        {
            ("pin after listing", 2) => $$"""[{"number":42,"title":"Listed","headRefOid":"{{Sha('d')}}"}]""",
            ("startup listing", 1) => $$"""[{"number":42,"title":"Startup listing","headRefOid":"{{Sha('b')}}"}]""",
            _ => "[]",
        };

        static string Pin(char head) =>
            $$"""{"number":42,"title":"Fetched pin","author":{"login":"dev"},"isDraft":false,"state":"OPEN","headRefOid":"{{Sha(head)}}"}""";

        PullRequest? Listed() => sidebar.Items.OfType<PullRequest>().SingleOrDefault();

        string? CachedPin()
        {
            using var cache = new MetadataCacheStore(cachePath);
            return cache.LoadPullRequestDetails(RepositoryKey(repository), repository, [42]).GetValueOrDefault(42)?.HeadCommit;
        }

        string? CachedTitle()
        {
            using var cache = new MetadataCacheStore(cachePath);
            return cache.LoadPullRequestDetails(RepositoryKey(repository), repository, [42]).GetValueOrDefault(42)?.Title;
        }

        string? CachedListing()
        {
            using var cache = new MetadataCacheStore(cachePath);
            return cache.Load(null, RepositoryKey(repository))?.Workspace.PullRequests.SingleOrDefault()?.HeadCommit;
        }

        async Task SeenHeadIs(string head)
        {
            using var persisted = new ReviewStateStore(statePath);
            await WaitFor(() => persisted.Load(RepositoryKey(repository), 42).SeenHead == head);
        }

        async Task RefreshAsync(Func<bool> done)
        {
            window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => done() && sidebar.ContainerFromIndex(0) is not null);
        }

        static Task<string> Hold(TaskCompletionSource waiting, TaskCompletionSource<string> response, CancellationToken token)
        {
            waiting.TrySetResult();
            return response.Task.WaitAsync(token);
        }

        bool VisibleMark() => sidebar.ContainerFromIndex(0)?.GetVisualDescendants().OfType<TextBlock>()
            .Any(text => text.IsVisible && text.Text == "New pushes") == true;
    }, TestContext.CancellationToken);

    private static async Task Click(Avalonia.Controls.Primitives.ToggleButton button, Func<bool> done)
    {
        button.IsChecked = button.IsChecked != true;
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        for (var wait = 0; !done(); wait++)
        {
            Assert.IsLessThan(500, wait, "Timed out waiting for the iteration selection.");
            await Task.Delay(10);
        }
    }

    [TestMethod]
    public Task SettingsReadAndWriteTheWorkspaceCatalog() => s_session.Dispatch<bool>(async () =>
    {
        var checkout = Path.Combine(Path.GetTempPath(), "catalog-checkout");
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var seed = WorkspaceCatalog.Empty;
        (seed, var main) = seed.AddRepository(new RepositoryRecord(Guid.NewGuid(), LocalPath: checkout));
        (seed, var docs) = seed.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "docs"));
        var mainId = Guid.NewGuid();
        var docsId = Guid.NewGuid();
        seed = seed.AddWorkspace(new WorkspaceRecord(mainId, "Main", [WorkspaceItem.ForRepository(main.Id)]))
            .AddWorkspace(new WorkspaceRecord(docsId, "Docs", [WorkspaceItem.ForRepository(docs.Id)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(checkout + "\n"),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/main.git\n"),
            ("gh", _) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database));
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            await WaitFor(() => rail.Items.OfType<WorkspaceEntry>().FirstOrDefault()?.Repository?.Slug == "github.com/org/main");
            Assert.AreEqual("github.com/org/main", Saved().FindRepository(main.Id)?.Slug);
            await WaitFor(() => rail.IsEnabled);
            Assert.AreEqual(2, rail.ItemCount);
            Assert.AreEqual("github.com/org/main", window.FindControl<TextBlock>("RepositoryLabel")!.Text);

            rail.SelectedIndex = 1;
            await WaitFor(() => window.FindControl<TextBlock>("RepositoryLabel")!.Text == "github.com/org/docs · no local checkout");
            Assert.AreEqual("GITHUB", window.FindControl<TextBlock>("RemoteBadge")!.Text,
                "A repository without a checkout is listed from GitHub.");
            StringAssert.Contains(window.FindControl<TextBlock>("ItemTabsHint")!.Text, "Use Add items");

            var settings = window.FindControl<ListBox>("SavedWorkspaces")!;
            settings.SelectedIndex = 1;
            window.FindControl<TextBox>("WorkspaceName")!.Text = "Documentation";
            window.FindControl<Button>("RenameWorkspaceButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => window.FindControl<TextBlock>("SettingsStatus")!.Text == "Renamed workspace to Documentation.");
            Assert.AreEqual("Documentation", Saved().Workspaces.Single(workspace => workspace.Id == docsId).Name);

            settings.SelectedIndex = 1;
            window.FindControl<Button>("RemoveWorkspaceButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => rail.ItemCount == 1);
            Assert.AreEqual(mainId, Saved().Workspaces.Single().Id);
            Assert.AreEqual(2, Saved().Repositories.Length, "Removing a workspace keeps its repositories in the catalog.");

        }
        finally
        {
            window.Close();
        }

        return true;

        WorkspaceCatalog Saved()
        {
            using var store = new WorkspaceCatalogStore(database);
            return store.Load();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task SecondCheckoutOfARemoteJoinsItsRepository() => s_session.Dispatch<bool>(async () =>
    {
        var first = Path.Combine(Path.GetTempPath(), "catalog-first");
        var second = Path.Combine(Path.GetTempPath(), "catalog-second");
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", first));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]));
        var legacy = Path.Combine(Path.GetTempPath(), "catalog-legacy");
        (seed, var local) = seed.AddRepository(new RepositoryRecord(Guid.NewGuid(), LocalPath: legacy));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Legacy tree", [WorkspaceItem.ForRepository(local.Id)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var service = new ReviewService((directory, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(directory + "\n"),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/main.git\n"),
            ("gh", _) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(second, service, new WorkspaceCatalogStore(database));
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var repositories = window.FindControl<ListBox>("RepositoryList")!;
            await WaitFor(() => rail.IsEnabled && repositories.Items.OfType<RepositoryEntry>().FirstOrDefault()?.Repository.OtherCheckouts.Length == 1);
            Assert.AreEqual(2, rail.ItemCount, "The checkout opens the workspace that has its repository.");
            var shown = (WorkspaceEntry)rail.SelectedItem!;
            Assert.AreEqual("Main", shown.Name);
            Assert.AreEqual(Path.GetFullPath(first), shown.Directory);
            var entry = repositories.Items.OfType<RepositoryEntry>().First();
            CollectionAssert.AreEqual(new[] { Path.GetFullPath(second) }, entry.Repository.OtherCheckouts);
            StringAssert.EndsWith(entry.Checkout, "· 1 more checkout");

            var menu = window.BuildItemMenu(window.DescribeItem(entry)!, pinnable: false, entry).OfType<MenuItem>().ToArray();
            CollectionAssert.AreEqual(new[] { "Review from", "Forget checkout", "Item checkout", "Add to workspace" },
                menu.Select(item => (string)item.Header!).ToArray());
            CollectionAssert.AreEqual(new[] { "catalog-second" }, menu[0].Items.OfType<MenuItem>().Select(item => item.Header).ToArray());
            CollectionAssert.AreEqual(new[] { "catalog-first", "catalog-second" },
                menu[1].Items.OfType<MenuItem>().Select(item => item.Header).ToArray());
            menu[2].Items.OfType<MenuItem>().Single(item => Equals(ToolTip.GetTip(item), Path.GetFullPath(second)))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            await WaitFor(() => ((WorkspaceEntry)rail.SelectedItem!).Directory == Path.GetFullPath(second)
                && window.FindControl<TextBlock>("Status")!.Text?.StartsWith("Item checkout:", StringComparison.Ordinal) == true);
            Assert.AreEqual(Path.GetFullPath(first), repositories.Items.OfType<RepositoryEntry>().First().Repository.LocalPath,
                "Changing the repository item must not change its repository's primary checkout.");
            await window.ChangeCheckoutAsync(entry.Id, Path.GetFullPath(second), primary: true);
            Assert.AreEqual(Path.GetFullPath(second), ((WorkspaceEntry)rail.SelectedItem!).Directory);
            await window.ChangeCheckoutAsync(entry.Id, Path.GetFullPath(first), primary: false);
            Assert.IsEmpty(repositories.Items.OfType<RepositoryEntry>().First().Repository.OtherCheckouts);
        }
        finally
        {
            window.Close();
        }

        window = new ReviewWindow(legacy, service, new WorkspaceCatalogStore(database));
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            await WaitFor(() => rail.IsEnabled && rail.SelectedItem is not null);
            Assert.AreEqual("Legacy tree", ((WorkspaceEntry)rail.SelectedItem!).Name,
                "A checkout an earlier build saved as local-only still opens its workspace.");
            Assert.AreEqual(2, rail.ItemCount);
        }
        finally
        {
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task RepositoriesAreManagedIndependentlyOfWorkspaces() => s_session.Dispatch<bool>(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "catalog-repos");
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", Path.Combine(root, "main")));
        (seed, var docs) = seed.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "docs"));
        var docsWorkspace = Guid.NewGuid();
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]))
            .AddWorkspace(new WorkspaceRecord(docsWorkspace, "Docs",
                [WorkspaceItem.ForRepository(docs.Id), WorkspaceItem.ForPullRequest(docs.Id, 7)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        // Each checkout's folder name says which remote it reviews: main, main-moved, docs, or other.
        var service = new ReviewService((directory, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(directory + "\n"),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) =>
                Task.FromResult($"https://github.com/org/{Path.GetFileName(directory).Replace("-moved", "")}.git\n"),
            ("gh", _) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database));
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var repositories = window.FindControl<ListBox>("RepositoryList")!;
            await WaitFor(() => rail.ItemCount == 2 && rail.IsEnabled);
            Assert.AreEqual(2, repositories.ItemCount);

            await window.AddRepositoryAsync(Path.Combine(root, "docs"));
            Assert.AreEqual(2, Saved().Repositories.Length, "A checkout of a remote-only repository fills in its path.");
            Assert.AreEqual(Path.Combine(root, "docs"), Saved().FindRepository(docs.Id)!.LocalPath);

            var wrong = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => window.LocateRepositoryAsync(main.Id, Path.Combine(root, "other")));
            StringAssert.Contains(wrong.Message, "github.com/org/other, not github.com/org/main");
            await window.LocateRepositoryAsync(main.Id, Path.Combine(root, "main-moved"));
            Assert.AreEqual(Path.Combine(root, "main-moved"), Saved().FindRepository(main.Id)!.LocalPath);

            repositories.SelectedItem = repositories.Items.OfType<RepositoryEntry>().Single(entry => entry.Id == docs.Id);
            var remove = window.FindControl<Button>("RemoveRepositoryButton")!;
            remove.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.AreEqual("Confirm remove", remove.Content);
            Assert.AreEqual(2, Saved().Repositories.Length, "Removing a repository in use asks first.");
            var docsEntry = repositories.SelectedItem;
            repositories.SelectedIndex = 0;
            Assert.AreEqual("Remove", remove.Content, "Selecting another repository cancels the confirmation.");
            Assert.AreEqual("", window.FindControl<TextBlock>("SettingsStatus")!.Text);
            repositories.SelectedItem = docsEntry;
            remove.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            remove.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => repositories.ItemCount == 1 && rail.IsEnabled);
            Assert.AreEqual("Remove", remove.Content);
            Assert.IsEmpty(Saved().Workspaces.Single(workspace => workspace.Id == docsWorkspace).Items);
            Assert.AreEqual("No repositories", rail.Items.OfType<WorkspaceEntry>().Single(entry => entry.Id == docsWorkspace).Detail);
        }
        finally
        {
            window.Close();
        }

        return true;

        WorkspaceCatalog Saved()
        {
            using var store = new WorkspaceCatalogStore(database);
            return store.Load();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task TabsCanOpenAndReorderItemsAcrossRepositories() => s_session.Dispatch<bool>(async () =>
    {
        var checkout = Path.Combine(Path.GetTempPath(), "catalog-groups");
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout));
        (seed, var docs) = seed.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "docs", null));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Both", [
            WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForRepository(docs.Id),
            WorkspaceItem.ForPullRequest(main.Id, 1), WorkspaceItem.ForPullRequest(docs.Id, 8)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var service = new ReviewService((directory, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(checkout + "\n"),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/main.git\n"),
            ("git", ["worktree", ..]) => Task.FromResult(""),
            ("gh", ["pr", "list", "--repo", "github.com/org/main", ..]) =>
                Task.FromResult("""[{"number":1,"title":"Main one","author":{"login":"a"},"isDraft":false}]"""),
            ("gh", ["pr", "list", "--repo", "github.com/org/docs", ..]) =>
                Task.FromResult("""
                    [{"number":8,"title":"Docs pinned","author":{"login":"b"},"isDraft":false},
                     {"number":9,"title":"Docs open","author":{"login":"c"},"isDraft":false}]
                    """),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["pr", "view", "9", ..]) => Task.FromResult("""{"closingIssuesReferences":[]}"""),
            ("gh", ["pr", "view", "8", "--repo", "github.com/org/docs", "--json", ..]) => Task.FromResult("""
                {"baseRefOid":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","headRefOid":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                 "baseRefName":"main","headRefName":"topic","state":"OPEN","body":""}
                """),
            ("gh", ["pr", "diff", "8", "--repo", "github.com/org/docs", ..]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database));
        window.Show();
        try
        {
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            await WaitFor(() => requests.Items.OfType<PullRequest>().Any(pr => pr.Title == "Docs pinned"));
            Assert.AreEqual(2, requests.ItemCount);
            Assert.AreEqual("1,8", Order());
            Assert.IsTrue(requests.Items.OfType<PullRequest>().Single(request => request.Number == 8).IsPinned,
                "Pins match the repository they were made in.");
            await WaitFor(() => requests.ContainerFromIndex(0) is not null);
            requests.SelectedIndex = 0;
            requests.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.J, Source = requests });
            Assert.AreEqual(8, (requests.SelectedItem as PullRequest)?.Number);
            requests.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Source = requests });
            var itemMenu = window.FindControl<Button>("ItemMenuButton")!;
            await WaitFor(() => itemMenu.IsVisible);
            Assert.AreEqual("github.com/org/docs", window.FindControl<ReviewOverviewView>("ReviewOverview")!
                .FindControl<SelectableTextBlock>("RepositoryText")!.Text, "The pull request opens against its own repository.");

            var available = new PullRequest(9, "Docs open", "c", false) { Repository = "github.com/org/docs", RecordId = docs.Id };
            var nine = window.DescribeItem(available)!;
            Assert.AreEqual(docs.Id, nine.Repository);
            await window.TogglePinnedAsync(available);
            using var saved = new WorkspaceCatalogStore(database);
            Assert.AreEqual(docs.Id, saved.Load().Workspaces.Single().Items[^1].RepositoryId);

            requests.SelectedItem = requests.Items.OfType<PullRequest>().Single(request => request.Number == 9);
            KeyInput.Send(requests, ",K");
            await WaitFor(() => Order() == "1,9,8");
            Assert.AreEqual(9, (requests.SelectedItem as PullRequest)?.Number, "The moved item stays selected.");
            KeyInput.Send(requests, ",K");
            await WaitFor(() => Order() == "9,1,8");

            Point Center(int index)
            {
                var row = requests.ContainerFromIndex(index)!;
                return row.TranslatePoint(new Point(20, row.Bounds.Height / 4), window)!.Value;
            }

            var from = Center(0);
            var to = Center(2);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + new Point(0, -8), RawInputModifiers.LeftMouseButton);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            window.MouseUp(to, MouseButton.Left);
            await WaitFor(() => Order() == "1,9,8");
            using var reordered = new WorkspaceCatalogStore(database);
            CollectionAssert.AreEqual(new int?[] { null, null, 1, 9, 8 },
                reordered.Load().Workspaces.Single().Items.Select(item => item.Number).ToArray());

            string Order() => string.Join(',', requests.Items.OfType<PullRequest>().Select(request => request.Number));
        }
        finally
        {
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task HideFinishedItemsFiltersTabsWithoutUnpinningAndPersistsPerWorkspace() => s_session.Dispatch<bool>(async () =>
    {
        string[] allTitles = ["Polish the sidebar", "Fix stale workspace titles", "Add keyboard shortcuts",
            "Improve empty states", "Update release defaults"];
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, repository) = WorkspaceCatalog.Empty.AddRepository(
            Verified(new RepositoryRecord(Guid.NewGuid(), "github.com", "fixture", "finished-pins")));
        var first = new WorkspaceRecord(Guid.NewGuid(), "Feature work", [
            WorkspaceItem.ForRepository(repository.Id),
            WorkspaceItem.ForPullRequest(repository.Id, 1),
            WorkspaceItem.ForIssue(repository.Id, 4),
            WorkspaceItem.ForPullRequest(repository.Id, 2),
            WorkspaceItem.ForIssue(repository.Id, 5),
            WorkspaceItem.ForPullRequest(repository.Id, 3)]);
        var second = new WorkspaceRecord(Guid.NewGuid(), "Release work", [
            WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 3),
            WorkspaceItem.ForSession("fixture-chat")]);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed.AddWorkspace(first).AddWorkspace(second));
        }

        var refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detailRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updatedDetail = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var issueRefetchRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var issueListing = 0;
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["api", "--hostname", "github.com", var lookup, "--jq", ".id,.full_name"]) => Cataloged(lookup),
            ("gh", ["pr", "list", ..]) => Task.FromResult("""
                [{"number":2,"title":"Add keyboard shortcuts","author":{"login":"dev"},"isDraft":false}]
                """),
            ("gh", ["issue", "list", ..]) when Volatile.Read(ref issueListing) == 1 => Task.FromResult("""
                [{"number":4,"title":"Fix stale workspace titles","author":{"login":"dev"},"labels":[]},
                 {"number":5,"title":"Improve empty states","author":{"login":"dev"},"labels":[]}]
                """),
            ("gh", ["issue", "list", ..]) => Task.FromResult("""
                [{"number":5,"title":"Improve empty states","author":{"login":"dev"},"labels":[]}]
                """),
            ("gh", ["pr", "view", "1", ..]) => Task.FromResult("""
                {"number":1,"title":"Polish the sidebar","author":{"login":"dev"},"isDraft":false,"state":"MERGED"}
                """),
            ("gh", ["issue", "view", "4", ..]) when Volatile.Read(ref issueListing) == 2 => FailIssueRefetch(),
            ("gh", ["issue", "view", "4", ..]) when Volatile.Read(ref issueListing) == 1 =>
                Task.FromException<string>(new CommandException("Only the listing is available.")),
            ("gh", ["issue", "view", "4", ..]) => Task.FromResult("""
                {"number":4,"title":"Fix stale workspace titles","author":{"login":"dev"},"labels":[],"state":"CLOSED"}
                """),
            ("gh", ["pr", "view", "3", ..]) when refresh.Task.IsCompleted => WaitForUpdatedDetail(),
            ("gh", ["pr", "view", "3", ..]) => Task.FromResult("""
                {"number":3,"title":"Update release defaults","author":{"login":"dev"},"isDraft":false,"state":"CLOSED"}
                """),
            ("gh", ["pr", "view", "2", ..]) => Task.FromResult("""
                {"number":2,"title":"Add keyboard shortcuts","author":{"login":"dev"},"isDraft":false,"state":"OPEN","closingIssuesReferences":[]}
                """),
            ("gh", ["issue", "view", "5", ..]) => Task.FromResult("""
                {"number":5,"title":"Improve empty states","author":{"login":"dev"},"labels":[],"state":"OPEN"}
                """),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });

        var window = CreateWindow();
        window.Show();
        try
        {
            await WaitFor(() => Titles().SequenceEqual(allTitles));
            Toggle();
            await WaitFor(() => Count().IsVisible && Count().Text == "3 hidden");
            CollectionAssert.AreEqual(new[] { "Add keyboard shortcuts", "Improve empty states" }, Titles());

            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            rail.SelectedIndex = 1;
            Assert.IsFalse(Filter().IsChecked);
            Assert.IsFalse(Count().IsVisible);
            await WaitFor(() => Titles().SequenceEqual(new[] { "Update release defaults" }));

            Toggle();
            await WaitFor(() => Count().IsVisible && Count().Text == "1 hidden"
                && window.FindControl<TextBlock>("ItemTabsHint")!.Text == "No visible items.");
            Assert.AreEqual(0, Titles().Length);

            Toggle();
            await WaitFor(() => !Count().IsVisible && Titles().SequenceEqual(new[] { "Update release defaults" }));
            rail.SelectedIndex = 0;
            await WaitFor(() => Count().Text == "3 hidden" && Titles().Length == 2);
            Assert.IsTrue(Filter().IsChecked);

            var countsDuringRefresh = new List<string?>();
            Count().PropertyChanged += (_, change) =>
            {
                if (change.Property == TextBlock.TextProperty)
                    countsDuringRefresh.Add(Count().Text);
            };
            refresh.SetResult();
            Refresh();
            await WaitFor(() => detailRequested.Task.IsCompleted);
            Assert.AreEqual("3 hidden", Count().Text);
            Assert.IsEmpty(countsDuringRefresh, "The hidden count should not drop while a refresh is pending.");
            CollectionAssert.AreEqual(new[] { "Add keyboard shortcuts", "Improve empty states" }, Titles());

            updatedDetail.SetResult("""
                {"number":3,"title":"Update release defaults","author":{"login":"dev"},"isDraft":false,"state":"OPEN"}
                """);
            await WaitFor(() => Count().Text == "2 hidden");
            CollectionAssert.AreEqual(new[] { "Add keyboard shortcuts", "Improve empty states", "Update release defaults" }, Titles());

            Volatile.Write(ref issueListing, 1);
            Refresh();
            await WaitFor(() => Count().Text == "1 hidden");
            Volatile.Write(ref issueListing, 2);
            Refresh();
            await WaitFor(() => issueRefetchRequested.Task.IsCompleted);
            Assert.AreEqual("1 hidden", Count().Text);
            CollectionAssert.AreEqual(allTitles[1..], Titles());
        }
        finally
        {
            updatedDetail.TrySetCanceled();
            window.Close();
        }

        window = CreateWindow();
        window.Show();
        try
        {
            await WaitFor(() => Count().IsVisible && Count().Text == "1 hidden" && Titles().SequenceEqual(allTitles[1..]));
            Assert.IsTrue(Filter().IsChecked);
            Toggle();
            await WaitFor(() => Titles().SequenceEqual(allTitles));
            Assert.IsFalse(Count().IsVisible);

            using var store = new WorkspaceCatalogStore(database);
            var workspaces = store.Load().Workspaces;
            Assert.IsFalse(workspaces[0].HideFinishedItems);
            CollectionAssert.AreEqual(first.Items, workspaces[0].Items);
            CollectionAssert.AreEqual(second.Items, workspaces[1].Items);
        }
        finally
        {
            window.Close();
        }

        return true;

        ReviewWindow CreateWindow() => new(null, service, new WorkspaceCatalogStore(database),
            sessions: new SessionCatalog(database + ".sessions")) { Width = 1200, Height = 800 };
        Task<string> FailIssueRefetch()
        {
            issueRefetchRequested.TrySetResult();
            return Task.FromException<string>(new CommandException("Could not refresh the reopened issue."));
        }
        Task<string> WaitForUpdatedDetail()
        {
            detailRequested.TrySetResult();
            return updatedDetail.Task;
        }
        CheckBox Filter() => window.FindControl<CheckBox>("HideFinishedItems")!;
        SelectableTextBlock Count() => window.FindControl<SelectableTextBlock>("HiddenItemCount")!;
        string[] Titles() => [.. window.FindControl<ListBox>("ItemTabs")!.Items.Select(item => item switch
        {
            PullRequest request => request.Title,
            Issue issue => issue.Title,
            _ => throw new AssertFailedException($"Unexpected tab: {item}"),
        })];
        void Toggle()
        {
            // The tabs fill in before the sidebar is rendered, and a click hit-tests against the last rendered frame.
            Pump();
            var filter = Filter();
            var point = filter.TranslatePoint(new(12, filter.Bounds.Height / 2), window)!.Value;
            Assert.IsTrue(window.InputHitTest(point) is Avalonia.Visual hit && (hit == filter || filter.IsVisualAncestorOf(hit)),
                "The click should land on the finished-item filter.");
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
        }
        void Refresh() => window.GetVisualDescendants().OfType<Button>()
            .Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task OnlyWorkspaceItemsAppearAsTabsInWorkspaceOrder() => s_session.Dispatch<bool>(async () =>
    {
        var checkout = Path.Combine(Path.GetTempPath(), "catalog-pins");
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout));
        var workspaceId = Guid.NewGuid();
        seed = seed.AddWorkspace(new WorkspaceRecord(workspaceId, "Main", [
            WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 5), WorkspaceItem.ForIssue(main.Id, 4)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(checkout + "\n"),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/main.git\n"),
            ("gh", ["pr", "list", ..]) => Task.FromResult("""
                [{"number":1,"title":"One","author":{"login":"a"},"isDraft":false},
                 {"number":2,"title":"Two","author":{"login":"b"},"isDraft":false}]
                """),
            ("gh", ["issue", "list", ..]) => Task.FromResult("""
                [{"number":3,"title":"Three","author":{"login":"c"},"labels":[]},
                 {"number":4,"title":"Four","author":{"login":"d"},"labels":[]}]
                """),
            ("gh", ["pr", "view", "5", ..]) => Task.FromResult(
                """{"number":5,"title":"Old fix","author":{"login":"e"},"isDraft":false,"state":"MERGED"}"""),
            ("gh", ["pr", "view", "1" or "2", ..]) => Task.FromResult("""{"closingIssuesReferences":[]}"""),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database));
        window.Show();
        try
        {
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            await WaitFor(() => requests.Items.OfType<PullRequest>().FirstOrDefault()?.Title == "Old fix"
                && requests.Items.OfType<Issue>().Any(issue => issue.Number == 4));
            Assert.AreEqual(2, requests.ItemCount);
            CollectionAssert.AreEqual(new[] { 5 }, requests.Items.OfType<PullRequest>().Select(pr => pr.Number).ToArray());
            StringAssert.EndsWith(requests.Items.OfType<PullRequest>().First().Summary, "· Merged");
            CollectionAssert.AreEqual(new[] { 4 }, requests.Items.OfType<Issue>().Select(issue => issue.Number).ToArray());

            await window.TogglePinnedAsync(new PullRequest(2, "Two", "b", false) { Repository = "github.com/org/main", RecordId = main.Id });
            CollectionAssert.AreEqual(new[] { 5, 2 }, requests.Items.OfType<PullRequest>().Select(pr => pr.Number).ToArray());
            Assert.AreEqual("Pinned pull request #2 to Main.", window.FindControl<TextBlock>("Status")!.Text);

            await window.TogglePinnedAsync(requests.Items.OfType<PullRequest>().Single(pr => pr.Number == 5));
            CollectionAssert.AreEqual(new[] { 2 }, requests.Items.OfType<PullRequest>().Select(pr => pr.Number).ToArray());

            using (var store = new WorkspaceCatalogStore(database))
            {
                CollectionAssert.AreEqual(new int?[] { null, 4, 2 },
                    store.Load().Workspaces.Single().Items.Select(item => item.Number).ToArray());
            }

            Assert.IsInstanceOfType<Issue>(requests.Items[0]);
            Assert.IsInstanceOfType<PullRequest>(requests.Items[1]);
            requests.SelectedIndex = 0;
            requests.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.J, Source = requests });
            Assert.AreEqual(2, ((PullRequest)requests.SelectedItem!).Number);
            await WaitFor(() => requests.ContainerFromIndex(1) is not null);
            var row = requests.ContainerFromIndex(1)!.GetVisualDescendants().OfType<Control>()
                .First(control => control.ContextMenu is not null);
            row.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = row });
            CollectionAssert.AreEqual(new[] { "Check out", "Item checkout", "Unpin from workspace", "Add to workspace" },
                row.ContextMenu!.Items.OfType<MenuItem>().Select(item => item.Header).ToArray(),
                "Right-clicking a row builds its menu from the row's item.");
            row.ContextMenu.Close();

            var one = window.DescribeItem(new PullRequest(1, "One", "a", false) { Repository = "github.com/org/main", RecordId = main.Id })!;
            var menu = window.BuildItemMenu(one, pinnable: true).OfType<MenuItem>().ToArray();
            CollectionAssert.AreEqual(new[] { "Pin to workspace", "Add to workspace" }, menu.Select(item => item.Header).ToArray());
            CollectionAssert.AreEqual(new[] { "New workspace from this item…" },
                menu[1].Items.OfType<MenuItem>().Select(item => item.Header).ToArray());

            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            await window.CreateWorkspaceAsync(null);
            Assert.AreEqual("New workspace", ((WorkspaceEntry)rail.SelectedItem!).Name);
            StringAssert.Contains(window.FindControl<TextBlock>("ItemTabsHint")!.Text, "Use Add items");
            var created = ((WorkspaceEntry)rail.SelectedItem!).Id;
            rail.SelectedIndex = 0;
            await WaitFor(() => requests.ItemCount == 2);

            await window.SetWorkspaceItemAsync(created, one, include: true);
            Assert.AreEqual("Added pull request #1 to New workspace.", window.FindControl<TextBlock>("Status")!.Text);
            menu = window.BuildItemMenu(one, pinnable: true).OfType<MenuItem>().ToArray();
            Assert.AreEqual("Also in New workspace", menu[^1].Header);
            Assert.IsTrue(menu[1].Items.OfType<MenuItem>().First().IsChecked);

            await window.CreateWorkspaceAsync(window.DescribeItem(new Issue(3, "Three", "c", []) { Repository = "github.com/org/main", RecordId = main.Id }));
            Assert.AreEqual("Three", ((WorkspaceEntry)rail.SelectedItem!).Name);

            await window.CreateWorkspaceAsync(null);
            var empty = ((WorkspaceEntry)rail.SelectedItem!).Id;
            var repository = window.DescribeItem(window.FindControl<ListBox>("RepositoryList")!.Items.OfType<RepositoryEntry>().Single())!;
            await window.SetWorkspaceItemAsync(empty, repository, include: true);
            Assert.AreEqual(0, requests.ItemCount);
            await window.SetWorkspaceItemAsync(empty, repository, include: false);
            await WaitFor(() => window.FindControl<TextBlock>("ItemTabsHint")!.Text?.Contains("Use Add items") == true);
            Assert.AreEqual(0, requests.ItemCount, "Removing the shown workspace's checkout stops listing its pull requests.");

            using var saved = new WorkspaceCatalogStore(database);
            var workspaces = saved.Load().Workspaces;
            CollectionAssert.AreEqual(new[] { "Main", "New workspace", "Three", "New workspace 2" }, workspaces.Select(w => w.Name).ToArray());
            CollectionAssert.AreEqual(new[] { WorkspaceItemKind.Repository, WorkspaceItemKind.PullRequest },
                workspaces[1].Items.Select(item => item.Kind).ToArray(), "Adding a pull request brings its repository along.");
            CollectionAssert.AreEqual(new int?[] { null, 3 }, workspaces[2].Items.Select(item => item.Number).ToArray());

            Point RailPoint(int index, double fraction)
            {
                var badge = rail.ContainerFromIndex(index)!;
                return badge.TranslatePoint(new Point(20, badge.Bounds.Height * fraction), window)!.Value;
            }

            window.UpdateLayout();
            var active = ((WorkspaceEntry)rail.SelectedItem!).Name;
            var dragged = RailPoint(2, 0.5);
            window.MouseDown(dragged, MouseButton.Left);
            window.MouseMove(dragged + new Point(0, -8), RawInputModifiers.LeftMouseButton);
            window.MouseMove(RailPoint(0, 0.25), RawInputModifiers.LeftMouseButton);
            window.MouseUp(RailPoint(0, 0.25), MouseButton.Left);
            await WaitFor(() => ((WorkspaceEntry)rail.Items[0]!).Name == "Three");
            Assert.AreEqual(active, ((WorkspaceEntry)rail.SelectedItem!).Name, "Dragging a workspace doesn't switch to it.");
            using var moved = new WorkspaceCatalogStore(database);
            CollectionAssert.AreEqual(new[] { "Three", "Main", "New workspace", "New workspace 2" },
                moved.Load().Workspaces.Select(w => w.Name).ToArray(), "Dragging a workspace in the rail saves its new position.");

            window.UpdateLayout();
            window.MouseDown(RailPoint(1, 0.5), MouseButton.Left);
            window.MouseUp(RailPoint(1, 0.5), MouseButton.Left);
            Assert.AreEqual("Main", ((WorkspaceEntry)rail.SelectedItem!).Name, "Clicking a workspace still switches to it.");
        }
        finally
        {
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task SessionsLinkToThePullRequestsOnTheirBranch() => s_session.Dispatch<bool>(async () =>
    {
        var checkout = Path.Combine(Path.GetTempPath(), "catalog-links");
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var state = Directory.CreateTempSubdirectory("session-links-").FullName;
        foreach (var (id, branch, repository) in new[]
            { ("topic", "topic", "org/main"), ("fork", "fork-fix", "org/main"), ("other", "main", "org/main") })
        {
            Directory.CreateDirectory(Path.Combine(state, id));
            File.WriteAllText(Path.Combine(state, id, "workspace.yaml"),
                $"id: {id}\ncwd: {checkout}\nbranch: {branch}\nrepository: {repository}\nname: Session {id}\n");
        }

        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(checkout + "\n"),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/main.git\n"),
            ("gh", ["pr", "list", ..]) => Task.FromResult("""
                [{"number":1,"title":"Topic","author":{"login":"a"},"isDraft":false,"headRefName":"topic","isCrossRepository":false},
                 {"number":2,"title":"Fork","author":{"login":"b"},"isDraft":false,"headRefName":"fork-fix",
                  "isCrossRepository":true,"headRepositoryOwner":{"login":"b"}}]
                """),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(
                new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout));
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Links",
                [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 1),
                    WorkspaceItem.ForPullRequest(repository.Id, 2), WorkspaceItem.ForSession("topic", repository.Id),
                    WorkspaceItem.ForSession("other", repository.Id)])));
        }
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: new SessionCatalog(state, _ => false));
        window.Show();
        try
        {
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            var sessions = requests;
            await WaitFor(() => sessions.Items.OfType<CopilotSession>().Count() == 2
                && requests.Items.OfType<PullRequest>().Any(pr => pr.Number == 1 && pr.SessionCount == 1));
            var topic = requests.Items.OfType<PullRequest>().Single(pr => pr.Number == 1);
            Assert.AreEqual(1, topic.SessionCount);
            Assert.AreEqual(0, requests.Items.OfType<PullRequest>().Single(pr => pr.Number == 2).SessionCount,
                "A fork's branch isn't the upstream branch of the same name.");
            var linked = sessions.Items.OfType<CopilotSession>().Single(session => session.Id == "topic");
            Assert.AreEqual(1, linked.PullRequest);
            StringAssert.StartsWith(linked.Detail, "#1 · topic");
            Assert.IsNull(sessions.Items.OfType<CopilotSession>().Single(session => session.Id == "other").PullRequest);

            var sessionMenu = window.BuildItemMenu(window.DescribeItem(linked)!, pinnable: true, linked);
            Assert.AreEqual("Open pull request #1", ((MenuItem)sessionMenu[0]).Header);
            var requestMenu = window.BuildItemMenu(window.DescribeItem(topic)!, pinnable: true, topic);
            Assert.AreEqual("Open session: Session topic", ((MenuItem)requestMenu[0]).Header);
            Assert.AreEqual("Check out", ((MenuItem)requestMenu[1]).Header);
            Assert.AreEqual("Item checkout", ((MenuItem)requestMenu[2]).Header);
            Assert.IsInstanceOfType<Separator>(requestMenu[3]);

            ((MenuItem)requestMenu[0]).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            await WaitFor(() => window.FindControl<TextBlock>("ChatTitle")!.Text == "Chat / Session topic");
            Assert.AreEqual("topic", ((CopilotSession)sessions.SelectedItem!).Id);
            ((MenuItem)sessionMenu[0]).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            Assert.AreEqual("#1 Topic", window.FindControl<TextBlock>("DiffTitle")!.Text);
            Assert.AreEqual(1, ((PullRequest)requests.SelectedItem!).Number);
        }
        finally
        {
            window.Close();
            Directory.Delete(state, recursive: true);
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task RailCreatesWorkspaceAndPickerAddsPullRequestWithLocalIssueLinks() => s_session.Dispatch<bool>(async () =>
    {
        const string slug = "github.com/org/main";
        const string issueUrl = "https://github.com/org/docs/issues/7";
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main"));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog);
        }

        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "list", "--repo", slug, ..]) => Task.FromResult("""
                [{"number":2,"title":"Fix rendering","author":{"login":"dev"}},
                 {"number":4,"title":"Unrelated","author":{"login":"dev"}}]
                """),
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["pr", "view", "2", .., "closingIssuesReferences"]) => Task.FromResult(
                $$"""{"closingIssuesReferences":[{"url":"{{issueUrl}}"},{"url":"{{issueUrl}}"}]}"""),
            ("gh", ["pr", "view", "2", ..]) => Task.FromResult($$"""
                {"baseRefOid":"{{new string('a', 40)}}","headRefOid":"{{new string('b', 40)}}","state":"OPEN",
                 "body":"See [Rendering bug]({{issueUrl}}).","closingIssuesReferences":[{"url":"{{issueUrl}}"}]}
                """),
            ("gh", ["pr", "diff", ..]) => Task.FromResult(""),
            ("gh", ["issue", "view", "7", "--repo", "github.com/org/docs", ..]) => Task.FromResult("""
                {"number":7,"title":"Rendering bug","author":{"login":"reporter"},"state":"OPEN",
                 "labels":[{"name":"bug"}], "assignees":[{"login":"dev"}], "milestone":{"title":"v2"},
                 "body":"**Steps to reproduce**","comments":[{"author":{"login":"dev"},"body":"Confirmed",
                    "authorAssociation":"MEMBER","includesCreatedEdit":true},
                   {"author":{"login":"hidden"},"body":"Hidden comment","isMinimized":true}]}
                """),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database));
        window.Show();
        try
        {
            var create = window.FindControl<Button>("CreateWorkspaceButton")!;
            await WaitFor(() => create.IsEnabled);
            create.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => window.WorkspaceItemPicker is { IsVisible: true });
            var picker = window.WorkspaceItemPicker!;
            StringAssert.Contains(window.FindControl<TextBlock>("ItemTabsHint")!.Text, "Use Add items");
            using (var store = new WorkspaceCatalogStore(database))
                Assert.IsEmpty(store.Load().Workspaces.Single().Items, "The rail creates an empty workspace before showing discovery.");
            var kind = FindPickerControl<ListBox>(picker, "PickerKind");
            Assert.AreEqual("Repositories", kind.SelectedItem);
            var repoRows = FindPickerControl<ListBox>(picker, "PickerItems");
            await WaitFor(() => repoRows.ItemCount == 1);
            var addRepository = FindPickerControl<Button>(picker, "PickerAdd");
            addRepository.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => !addRepository.IsEnabled && picker.GetVisualDescendants().OfType<Button>()
                .Any(button => Equals(button.Content, "Done") && button.IsEnabled));
            Assert.AreEqual("Already added", addRepository.Content);
            await ClosePicker(picker);

            picker = await ReopenPicker();
            kind = FindPickerControl<ListBox>(picker, "PickerKind");
            Assert.AreEqual("Issues", kind.SelectedItem, "A workspace with a repository starts on issues.");
            kind.SelectedItem = "Pull requests";
            var rows = picker.GetVisualDescendants().OfType<ListBox>().Single(control => control.Name == "PickerItems");
            await WaitFor(() => rows.ItemCount == 2);
            rows.SelectedIndex = 0;
            var add = picker.GetVisualDescendants().OfType<Button>().Single(control => control.Name == "PickerAdd");
            Assert.IsTrue(add.IsEnabled, "An unadded pull request can be added when selected.");
            add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await ClosePicker(picker);

            using (var store = new WorkspaceCatalogStore(database))
            {
                var saved = store.Load();
                var items = saved.Workspaces.Single().Items;
                CollectionAssert.AreEqual(new int?[] { null, 2, null, 7 }, items.Select(item => item.Number).ToArray());
                Assert.AreEqual(repository.Id, items.Single(item => item.Number == 2).RepositoryId);
                Assert.AreEqual(saved.FindRepositoryBySlug("github.com/org/docs")!.Id, items.Single(item => item.Number == 7).RepositoryId);
            }

            picker = await ReopenPicker();
            Assert.AreEqual("Chats", FindPickerControl<ListBox>(picker, "PickerKind").SelectedItem,
                "A workspace with a repository, issue, and pull request starts on chats.");
            await ClosePicker(picker);

            var requests = window.FindControl<ListBox>("ItemTabs")!;
            await WaitFor(() => requests.Items.OfType<PullRequest>().SingleOrDefault()?.Title == "Fix rendering");
            requests.SelectedItem = requests.Items.OfType<PullRequest>().Single();
            requests.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Source = requests });
            var overview = window.FindControl<ReviewOverviewView>("ReviewOverview")!;
            static bool IsLinkedIssue(Button button) => button.Content is TextBlock { Text: "org/docs #7" };
            await WaitFor(() => overview.GetVisualDescendants().OfType<Button>().Any(IsLinkedIssue));
            var link = overview.GetVisualDescendants().OfType<Button>().First(IsLinkedIssue);
            link.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => window.FindControl<TextBlock>("IssueTitle")!.Text == "#7 Rendering bug");
            Assert.AreEqual(7, ((Issue)requests.SelectedItem!).Number, "Opening a linked issue activates its workspace tab.");
            var content = window.FindControl<StackPanel>("IssueContent")!;
            Assert.IsTrue(content.GetVisualDescendants().OfType<Button>().Any(button => button.Content is TextBlock { Text: "Open on GitHub ↗" }));
            Assert.HasCount(2, content.Children.OfType<Border>().Where(card => card.Classes.Contains("issue-post")).ToArray());
            var issueText = content.GetVisualDescendants().OfType<SelectableTextBlock>().Select(block => block.Text).ToArray();
            Assert.IsTrue(issueText.Any(text => text?.Contains("Assignees: dev · Milestone: v2", StringComparison.Ordinal) == true));
            Assert.IsTrue(issueText.Any(text => text?.Contains("Member · Edited", StringComparison.Ordinal) == true));
            Assert.IsFalse(issueText.Contains("Hidden comment"));
            Assert.IsTrue(content.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Any(block => block.Inlines?.Text == "Steps to reproduce"));
            Assert.IsTrue(content.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Any(block => block.Inlines?.Text == "Confirmed"));

            async Task<Window> ReopenPicker()
            {
                window.FindControl<Button>("AddWorkspaceItemsButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await WaitFor(() => window.WorkspaceItemPicker is { IsVisible: true });
                return window.WorkspaceItemPicker!;
            }

            async Task ClosePicker(Window openPicker)
            {
                await WaitFor(() => openPicker.GetVisualDescendants().OfType<Button>()
                    .Any(button => Equals(button.Content, "Done") && button.IsEnabled));
                openPicker.Close();
                await WaitFor(() => window.WorkspaceItemPicker is null);
            }

            static T FindPickerControl<T>(Window openPicker, string name) where T : Control =>
                openPicker.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
        }
        finally
        {
            window.WorkspaceItemPicker?.Close();
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task PickerAndPaletteAddItemsByReference() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main"));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var names = new System.Collections.Concurrent.ConcurrentDictionary<long, string>
        {
            [1] = "org/main", [2] = "org/docs", [3] = "org/dest",
        };
        var redirects = new System.Collections.Concurrent.ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var asked = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var service = new ReviewService((_, program, args, _) => { asked.Enqueue(string.Join(' ', args)); return (program, args) switch
        {
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["api", "--hostname", "github.com", "repos/org/docs/issues/7"]) => Task.FromResult("""
                {"number":7,"title":"Rendering bug","html_url":"https://github.com/org/docs/issues/7"}
                """),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/2"]) => Task.FromResult("""
                {"number":2,"title":"Fix rendering","html_url":"https://github.com/Org/Main/pull/2","pull_request":{}}
                """),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/404"]) =>
                Task.FromException<string>(new CommandException("gh: Not Found (HTTP 404)")),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/11"]) => Task.FromResult("""
                {"number":11,"title":"Renamed","html_url":"https://github.com/org/renamed/issues/11"}
                """),
            ("gh", ["api", "--hostname", "github.com", "repos/org/renamed/issues/11"]) => Task.FromResult("""
                {"number":11,"title":"Renamed","html_url":"https://github.com/org/renamed/issues/11"}
                """),
            ("gh", ["api", "--hostname", "github.com", "repos/org/renamed/issues/15"]) => Task.FromResult("""
                {"number":15,"title":"Taken","html_url":"https://github.com/org/renamed/issues/15"}
                """),
            ("gh", ["api", "--hostname", "github.com", "repos/org/renamed/issues/13"]) => Task.FromResult("""
                {"number":13,"title":"Linked","html_url":"https://github.com/org/renamed/pull/13","pull_request":{}}
                """),
            ("gh", ["pr", "view", "13", .., "closingIssuesReferences"]) => Task.FromResult(
                """{"closingIssuesReferences":[{"url":"https://github.com/org/renamed/issues/14"}]}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/12"]) => Task.FromResult("""
                {"number":34,"title":"Moved","html_url":"https://github.com/org/dest/issues/34"}
                """),
            ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]) => FindRepository(path, names, redirects),
            ("gh", ["pr", "view", "2", .., "closingIssuesReferences"]) => Task.FromResult("""{"closingIssuesReferences":[]}"""),
            ("gh", ["pr", "view", "2", ..]) => Task.FromResult(
                """{"number":2,"title":"Fix rendering","author":{"login":"dev"},"isDraft":false,"state":"OPEN"}"""),
            ("gh", ["issue", "view", "7", ..]) => Task.FromResult(
                """{"number":7,"title":"Rendering bug","author":{"login":"dev"},"labels":[],"state":"OPEN"}"""),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        }; });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await WaitFor(() => window.FindControl<Grid>("WorkspacePage")!.IsVisible);
            var addItems = window.FindControl<Button>("AddWorkspaceItemsButton")!;
            await WaitFor(() => addItems.IsEnabled);
            addItems.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => window.WorkspaceItemPicker is { IsVisible: true });
            var picker = window.WorkspaceItemPicker!;
            var reference = Find<TextBox>("PickerReference");
            var add = Find<Button>("PickerReferenceAdd");
            var hint = Find<SelectableTextBlock>("PickerHint");
            Assert.IsFalse(add.IsEnabled, "There's nothing to add until a reference is typed.");

            await AddReference("org/main#abc", "'abc' isn't a pull request or issue number.");
            Assert.AreEqual("org/main#abc", reference.Text, "A bad reference stays so it can be corrected.");
            await AddReference("org/main#404", "Couldn't add org/main#404: org/main#404 doesn't exist on github.com");
            await AddReference("https://attacker.example/org/x/issues/1",
                "Couldn't add attacker.example/org/x#1: attacker.example isn't a GitHub host you work with yet.");
            Assert.IsFalse(asked.Any(args => args.Contains("attacker.example")), "An unknown host isn't contacted.");
            await AddReference("https://github.com/org/docs/issues/7", "Added issue org/docs#7 to Main.");
            Assert.AreEqual("", reference.Text);
            await AddReference("org/docs#7", "Issue org/docs#7 is already in Main.");

            await WaitFor(() => Find<Button>("PickerDone").IsEnabled);
            picker.Close();
            await WaitFor(() => window.WorkspaceItemPicker is null);
            using (var store = new WorkspaceCatalogStore(database))
            {
                var saved = store.Load();
                var docs = saved.FindRepositoryBySlug("github.com/org/docs");
                Assert.IsNotNull(docs, "An unknown repository joins the catalog.");
                Assert.IsNull(docs.LocalPath, "It's added as remote-only.");
                CollectionAssert.AreEqual(new[] { (main.Id, (int?)null), (docs.Id, null), (docs.Id, 7) },
                    saved.Workspaces.Single().Items.Select(item => (item.RepositoryId!.Value, item.Number)).ToArray());
            }

            var palette = window.FindControl<GoToPalette>("GoTo")!;
            Assert.IsTrue(window.OpenGoTo(GoToSources.All));
            palette.Query.Text = "org/main#x";
            await WaitFor(() => FirstRow() is { Text: "Can't add org/main#x", Detail: "'x' isn't a pull request or issue number." });
            var status = window.FindControl<TextBlock>("Status")!;
            KeyInput.Send(palette.Query, "<CR>");
            await WaitFor(() => status.Text == "'x' isn't a pull request or issue number.");
            await AssertFocusReturned();
            Assert.IsTrue(window.OpenGoTo(GoToSources.All));
            palette.Query.Text = "https://github.com/org/main/pull/2";
            await WaitFor(() => FirstRow()?.Text == "Add org/main#2 to Main");
            KeyInput.Send(palette.Query, "<CR>");
            await WaitFor(() => status.Text == "Added pull request org/main#2 to Main.");
            await AssertFocusReturned();
            using (var store = new WorkspaceCatalogStore(database))
            {
                var saved = store.Load();
                Assert.HasCount(2, saved.Repositories, "A known repository isn't added again, whatever its case.");
                Assert.IsTrue(saved.Workspaces.Single().Items.Any(item =>
                    item is { Kind: WorkspaceItemKind.PullRequest, Number: 2 } && item.RepositoryId == main.Id));
            }

            Assert.IsTrue(window.OpenGoTo(GoToSources.All));
            palette.Query.Text = "org/main#12";
            await WaitFor(() => FirstRow()?.Text == "Add org/main#12 to Main");
            KeyInput.Send(palette.Query, "<CR>");
            // Loading the new repository's listing replaces the status line with its summary, so wait for the save.
            await WaitFor(() =>
            {
                using var store = new WorkspaceCatalogStore(database);
                return store.Load().FindRepositoryBySlug("github.com/org/dest") is not null;
            });
            using (var store = new WorkspaceCatalogStore(database))
            {
                var saved = store.Load();
                var dest = saved.FindRepositoryBySlug("github.com/org/dest");
                Assert.IsNotNull(dest, "An issue transferred out of a known repository joins its new repository.");
                Assert.IsTrue(saved.Workspaces.Single().Items.Any(item =>
                    item is { Kind: WorkspaceItemKind.Issue, Number: 34 } && item.RepositoryId == dest.Id));
            }

            redirects["org/main"] = 1;
            names[1] = "org/renamed";
            Assert.IsTrue(window.OpenGoTo(GoToSources.All));
            palette.Query.Text = "org/renamed#11";
            await WaitFor(() => FirstRow()?.Text == "Add org/renamed#11 to Main");
            KeyInput.Send(palette.Query, "<CR>");
            await WaitFor(() => status.Text == "Added issue org/renamed#11 to Main.");
            using (var store = new WorkspaceCatalogStore(database))
            {
                var saved = store.Load();
                Assert.HasCount(3, saved.Repositories, "The new name of a repository GitHub renamed finds the record the catalog knows it by.");
                Assert.AreEqual("github.com/org/renamed", saved.FindRepository(main.Id)!.Slug, "The record takes the new name.");
                Assert.IsTrue(saved.Workspaces.Single().Items.Any(item =>
                    item is { Kind: WorkspaceItemKind.Issue, Number: 11 } && item.RepositoryId == main.Id));
            }

            Assert.IsTrue(window.OpenGoTo(GoToSources.All));
            palette.Query.Text = "org/main#11";
            await WaitFor(() => FirstRow()?.Text == "Add org/main#11 to Main");
            KeyInput.Send(palette.Query, "<CR>");
            await WaitFor(() => status.Text == "Issue org/renamed#11 is already in Main.");
            await AssertFocusReturned();
            using (var store = new WorkspaceCatalogStore(database))
                Assert.HasCount(3, store.Load().Repositories, "The old name finds the renamed record too.");

            Assert.IsTrue(window.OpenGoTo(GoToSources.All));
            palette.Query.Text = "org/renamed#13";
            await WaitFor(() => FirstRow()?.Text == "Add org/renamed#13 to Main");
            KeyInput.Send(palette.Query, "<CR>");
            await WaitFor(() =>
            {
                using var store = new WorkspaceCatalogStore(database);
                return store.Load().Workspaces.Single().Items.Any(item => item is { Kind: WorkspaceItemKind.Issue, Number: 14 });
            });
            using (var store = new WorkspaceCatalogStore(database))
            {
                var saved = store.Load();
                Assert.HasCount(3, saved.Repositories, "A linked issue under the repository's new name joins the record it's known by.");
                Assert.IsTrue(saved.Workspaces.Single().Items.Any(item =>
                    item is { Kind: WorkspaceItemKind.PullRequest, Number: 13 } && item.RepositoryId == main.Id));
                Assert.IsTrue(saved.Workspaces.Single().Items.Any(item =>
                    item is { Kind: WorkspaceItemKind.Issue, Number: 14 } && item.RepositoryId == main.Id));
            }

            // Renamed again, with another repository taking the name it had: that name now means the other repository.
            redirects["org/renamed"] = 1;
            names[1] = "org/third";
            names[4] = "org/renamed";
            Assert.IsTrue(window.OpenGoTo(GoToSources.All));
            palette.Query.Text = "org/renamed#15";
            await WaitFor(() => FirstRow()?.Text == "Add org/renamed#15 to Main");
            KeyInput.Send(palette.Query, "<CR>");
            await WaitFor(() =>
            {
                using var store = new WorkspaceCatalogStore(database);
                return store.Load().Workspaces.Single().Items.Any(item => item is { Kind: WorkspaceItemKind.Issue, Number: 15 });
            });
            using (var store = new WorkspaceCatalogStore(database))
            {
                var saved = store.Load();
                var taken = saved.FindRepositoryBySlug("github.com/org/renamed");
                Assert.IsNotNull(taken, "The repository that took the name joins the catalog.");
                Assert.AreNotEqual(main.Id, taken.Id);
                Assert.AreEqual(4, taken.GitHubId);
                Assert.AreEqual("github.com/org/third", saved.FindRepository(main.Id)!.Slug,
                    "A record checked earlier in the run is checked again once its name means another repository.");
                Assert.IsTrue(saved.Workspaces.Single().Items.Any(item =>
                    item is { Kind: WorkspaceItemKind.Issue, Number: 15 } && item.RepositoryId == taken.Id),
                    "The item goes to the repository that has the name now, not the renamed one.");
            }

            GoToItem? FirstRow() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault();

            // Adding opens nothing, so focus has to land back on something visible rather than the closed palette.
            async Task AssertFocusReturned()
            {
                await WaitFor(() => !palette.IsVisible);
                Assert.IsTrue(window.FocusManager?.GetFocusedElement() is Control { IsEffectivelyVisible: true } focused
                    && TopLevel.GetTopLevel(focused) == window, "Focus returns to the window after a reference is chosen.");
            }

            async Task AddReference(string text, string message)
            {
                reference.Text = text;
                add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                // The add is done once the button reflects the field again rather than the work in progress.
                await WaitFor(() => hint.Text?.StartsWith(message, StringComparison.Ordinal) == true
                    && add.IsEnabled == !string.IsNullOrEmpty(reference.Text));
            }

            T Find<T>(string name) where T : Control =>
                picker.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
        }
        finally
        {
            window.WorkspaceItemPicker?.Close();
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task PickerReferenceKeepsNewPasteAndResultDuringSlowWork() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main"));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var listing = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookup = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        static string Issue(int number) =>
            $$"""{"number":{{number}},"title":"Issue {{number}}","html_url":"https://github.com/org/main/issues/{{number}}"}""";
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "list", ..]) => listing.Task.ContinueWith(_ => "[]", TaskScheduler.Default),
            ("gh", ["issue", "list", ..]) => listing.Task,
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/3"]) => Task.FromResult(Issue(3)),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/4"]) => lookup.Task,
            ("gh", ["api", "--hostname", "github.com", "repos/org/docs/issues/7"]) => Task.FromResult(
                """{"number":7,"title":"Docs","html_url":"https://github.com/org/docs/issues/7"}"""),
            ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]) =>
                FindRepository(path, new Dictionary<long, string> { [1] = "org/main", [2] = "org/docs" }),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await WaitFor(() => window.FindControl<Grid>("WorkspacePage")!.IsVisible);
            var addItems = window.FindControl<Button>("AddWorkspaceItemsButton")!;
            await WaitFor(() => addItems.IsEnabled);
            addItems.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => window.WorkspaceItemPicker is { IsVisible: true });
            var picker = window.WorkspaceItemPicker!;
            T Find<T>(string name) where T : Control =>
                picker.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
            var reference = Find<TextBox>("PickerReference");
            var add = Find<Button>("PickerReferenceAdd");
            var hint = Find<SelectableTextBlock>("PickerHint");
            await WaitFor(() => hint.Text == "Loading…");

            reference.Text = "org/main#3";
            add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => hint.Text == "Added issue org/main#3 to Main." && add.IsEnabled == false && reference.Text == "");

            // A new repository refreshes the listing, which is still held, but the dialog doesn't wait for it.
            var done = Find<Button>("PickerDone");
            reference.Text = "org/docs#7";
            add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => hint.Text == "Added issue org/docs#7 to Main." && done.IsEnabled);
            Assert.IsFalse(listing.Task.IsCompleted);

            listing.SetResult("""[{"number":8,"title":"Listed","author":{"login":"dev"},"labels":[]}]""");
            // Discovery lists its rows right after it tries to write its hint, so the row shows that attempt was made.
            var rows = Find<ListBox>("PickerItems");
            await WaitFor(() => rows.ItemCount == 1);
            Assert.AreEqual("Added issue org/docs#7 to Main.", hint.Text, "Discovery finishing later keeps the add's result.");

            reference.Text = "org/main#4";
            add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => !add.IsEnabled);
            reference.Text = "org/main#5";
            lookup.SetResult(Issue(4));
            await WaitFor(() => hint.Text == "Added issue org/main#4 to Main.");
            Assert.AreEqual("org/main#5", reference.Text, "A reference pasted during the lookup isn't cleared.");
        }
        finally
        {
            listing.TrySetResult("[]");
            lookup.TrySetResult(Issue(4));
            window.WorkspaceItemPicker?.Close();
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task PickerReferenceToEmptyWorkspaceDoesNotWaitForTheListing(bool listingFails) => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [])));
        }

        var listing = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "list", ..]) => listing.Task.ContinueWith(_ => "[]", TaskScheduler.Default),
            ("gh", ["issue", "list", ..]) => listing.Task,
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/3"]) => Task.FromResult(
                """{"number":3,"title":"First","html_url":"https://github.com/org/main/issues/3"}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/4"]) => Task.FromResult(
                """{"number":4,"title":"Second","html_url":"https://github.com/org/main/issues/4"}"""),
            ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]) =>
                FindRepository(path, new Dictionary<long, string> { [1] = "org/main" }),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await WaitFor(() => window.FindControl<Grid>("WorkspacePage")!.IsVisible);
            var addItems = window.FindControl<Button>("AddWorkspaceItemsButton")!;
            await WaitFor(() => addItems.IsEnabled);
            addItems.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => window.WorkspaceItemPicker is { IsVisible: true });
            var picker = window.WorkspaceItemPicker!;
            T Find<T>(string name) where T : Control =>
                picker.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
            var reference = Find<TextBox>("PickerReference");
            var add = Find<Button>("PickerReferenceAdd");
            var hint = Find<SelectableTextBlock>("PickerHint");

            // The workspace's first repository becomes the one it lists, and that listing is still held.
            reference.Text = "org/main#3";
            add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => hint.Text == "Added issue org/main#3 to Main." && reference.Text == "");
            Assert.IsFalse(listing.Task.IsCompleted);
            Assert.IsTrue(window.FindControl<TextBlock>("RepositoryLabel")!.Text?.Contains("org/main", StringComparison.Ordinal) == true,
                "The workspace switches to its new repository while that repository's listing loads.");

            var status = window.FindControl<TextBlock>("Status")!;
            await WaitFor(() => status.Text == "Loading pull requests and issues...");
            // A second add while that listing still runs doesn't start one of its own, but the listing would still
            // replace its message.
            reference.Text = "org/main#4";
            add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => hint.Text == "Added issue org/main#4 to Main." && reference.Text == "");
            if (listingFails)
            {
                listing.SetException(new CommandException("gh: listing failed"));
                await window.ItemChangeMessage!;
                Assert.Contains("listing failed", status.Text ?? "", "The listing's failure is newer than the add and stays.");
            }
            else
            {
                listing.SetResult("""[{"number":8,"title":"Listed","author":{"login":"dev"},"labels":[]}]""");
                await window.ItemChangeMessage!;
                Assert.AreEqual("Added issue org/main#4 to Main.", status.Text, "The add's message replaces the listing's summary again.");
            }
        }
        finally
        {
            listing.TrySetResult("[]");
            window.WorkspaceItemPicker?.Close();
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task PickerReferenceSaysWhyRepositoryLookupFailedAndCanBeAbandoned() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main"));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var limited = true;
        var held = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Answers only when the test says so, as gh might if it finished just as the dialog closed.
        var linksAsked = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var links = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new ReviewService((_, program, args, token) => (program, args) switch
        {
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["api", "--hostname", "github.com", "repos/org/docs/issues/7"]) => Task.FromResult(
                """{"number":7,"title":"Docs","html_url":"https://github.com/org/docs/issues/7"}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/docs", "--jq", ".id,.full_name"]) when limited =>
                Task.FromException<string>(new CommandException("gh: API rate limit exceeded (HTTP 403)")),
            ("gh", ["api", "--hostname", "github.com", "repos/org/docs", "--jq", ".id,.full_name"]) => Hold(token),
            ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]) =>
                FindRepository(path, new Dictionary<long, string> { [1] = "org/main" }),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/2"]) => Task.FromResult(
                """{"number":2,"title":"Fix","html_url":"https://github.com/org/main/pull/2","pull_request":{}}"""),
            ("gh", ["pr", "view", "2", .., "closingIssuesReferences"]) => HoldLinks(token),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });

        Task<string> Hold(CancellationToken token)
        {
            var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(() => answer.TrySetCanceled(token));
            held.TrySetResult(token);
            return answer.Task;
        }

        Task<string> HoldLinks(CancellationToken token)
        {
            linksAsked.TrySetResult(token);
            return links.Task;
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await WaitFor(() => window.FindControl<Grid>("WorkspacePage")!.IsVisible);
            var addItems = window.FindControl<Button>("AddWorkspaceItemsButton")!;
            await WaitFor(() => addItems.IsEnabled);
            addItems.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => window.WorkspaceItemPicker is { IsVisible: true });
            var picker = window.WorkspaceItemPicker!;
            T Find<T>(string name) where T : Control =>
                picker.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
            var reference = Find<TextBox>("PickerReference");
            var add = Find<Button>("PickerReferenceAdd");
            var done = Find<Button>("PickerDone");
            var hint = Find<SelectableTextBlock>("PickerHint");
            await WaitFor(() => hint.Text == "No items found.");

            reference.Text = "org/docs#7";
            add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => hint.Text == "Couldn't add org/docs#7: gh: API rate limit exceeded (HTTP 403)" && add.IsEnabled);
            AssertNotAdded("A failed lookup doesn't guess which repository has the name.");

            limited = false;
            add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => held.Task.IsCompleted && !add.IsEnabled);
            Assert.IsTrue(done.IsEnabled, "A slow lookup can be abandoned.");
            done.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => window.WorkspaceItemPicker is null);
            Assert.IsTrue((await held.Task).IsCancellationRequested, "Closing the dialog cancels the lookup.");

            // A pull request's linked issues load after the lookup; closing then cancels that too, and saves nothing.
            addItems.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => window.WorkspaceItemPicker is { IsVisible: true });
            picker = window.WorkspaceItemPicker!;
            reference = Find<TextBox>("PickerReference");
            reference.Text = "org/main#2";
            Find<Button>("PickerReferenceAdd").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => linksAsked.Task.IsCompleted);
            Find<Button>("PickerDone").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => window.WorkspaceItemPicker is null);
            Assert.IsTrue((await linksAsked.Task).IsCancellationRequested, "Closing the dialog cancels loading linked issues.");
            var rail = window.FindControl<Control>("WorkspaceRail")!;
            Assert.IsFalse(rail.IsEnabled, "The add is still waiting for its linked issues.");
            links.SetResult("""{"closingIssuesReferences":[]}""");
            await WaitFor(() => rail.IsEnabled);
            AssertNotAdded("An add abandoned while loading linked issues isn't saved when they arrive.");
        }
        finally
        {
            links.TrySetResult("""{"closingIssuesReferences":[]}""");
            window.WorkspaceItemPicker?.Close();
            window.Close();
        }

        return true;

        void AssertNotAdded(string message)
        {
            using var store = new WorkspaceCatalogStore(database);
            var saved = store.Load();
            Assert.IsNull(saved.FindRepositoryBySlug("github.com/org/docs"), message);
            Assert.HasCount(1, saved.Workspaces.Single().Items, message);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task PaletteReferenceWaitsForAnAddStillSaving() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main"));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var linksAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var links = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/2"]) => Task.FromResult(
                """{"number":2,"title":"Fix","html_url":"https://github.com/org/main/pull/2","pull_request":{}}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/3"]) => Task.FromResult(
                """{"number":3,"title":"Bug","html_url":"https://github.com/org/main/issues/3"}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/4"]) => Task.FromResult(
                """{"number":4,"title":"Later","html_url":"https://github.com/org/main/issues/4"}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/5"]) => Task.FromResult(
                """{"number":5,"title":"Second","html_url":"https://github.com/org/main/pull/5","pull_request":{}}"""),
            ("gh", ["pr", "view", "2" or "5", .., "closingIssuesReferences"]) => Links(),
            ("gh", ["api", "--hostname", "github.com", var path, "--jq", ".id,.full_name"]) =>
                FindRepository(path, new Dictionary<long, string> { [1] = "org/main" }),
            ("gh", ["pr", "view", "2", ..]) => Task.FromResult(
                """{"number":2,"title":"Fix","author":{"login":"dev"},"isDraft":false,"state":"OPEN"}"""),
            ("gh", ["pr", "view", "5", ..]) => Task.FromResult(
                """{"number":5,"title":"Second","author":{"login":"dev"},"isDraft":false,"state":"OPEN"}"""),
            ("gh", ["issue", "view", "3", ..]) => Task.FromResult(
                """{"number":3,"title":"Bug","author":{"login":"dev"},"labels":[],"state":"OPEN"}"""),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });

        Task<string> Links()
        {
            linksAsked.TrySetResult();
            return links.Task;
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await WaitFor(() => window.FindControl<Grid>("WorkspacePage")!.IsVisible);
            await WaitFor(() => window.FindControl<Control>("WorkspaceRail")!.IsEnabled);
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            var status = window.FindControl<TextBlock>("Status")!;
            await Add("org/main#2");
            await linksAsked.Task;

            // The first add is saving, so this one reaches the catalog while that change is still running. Only once it
            // has does the first add finish.
            var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.SettingsChangeBusy += () => busy.TrySetResult();
            await Add("org/main#3");
            await busy.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
            links.SetResult("""{"closingIssuesReferences":[]}""");
            await WaitFor(() => status.Text == "Added issue org/main#3 to Main.");
            using var store = new WorkspaceCatalogStore(database);
            var items = store.Load().Workspaces.Single().Items;
            Assert.IsTrue(items.Any(item => item is { Kind: WorkspaceItemKind.PullRequest, Number: 2 }));
            Assert.IsTrue(items.Any(item => item is { Kind: WorkspaceItemKind.Issue, Number: 3 }),
                "An add that reaches the save during another change waits for it rather than being dropped.");

            // An add given up while it waits, as closing the Add items dialog gives up on one, stops waiting at once and
            // never starts its own change.
            links = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            linksAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await Add("org/main#5");
            await linksAsked.Task;
            busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = 0;
            window.SettingsChangeStarted += () => started++;
            using var abandon = new CancellationTokenSource();
            var workspaceId = store.Load().Workspaces.Single().Id;
            var abandoned = window.AddReferenceAsync(workspaceId, "org/main#4", abandon.Token);
            await busy.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
            abandon.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(
                () => abandoned.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
            Assert.IsFalse(links.Task.IsCompleted, "The abandoned add ends while the change it waited for still runs.");
            var rail = window.FindControl<Control>("WorkspaceRail")!;
            links.SetResult("""{"closingIssuesReferences":[]}""");
            await WaitFor(() => rail.IsEnabled);
            await Task.Yield();
            Assert.AreEqual(0, started, "The abandoned add never takes the settings lock.");
            Assert.IsFalse(store.Load().Workspaces.Single().Items.Any(item => item.Number == 4), "Nothing is saved for it.");

            async Task Add(string text)
            {
                Assert.IsTrue(window.OpenGoTo(GoToSources.All));
                palette.Query.Text = text;
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == $"Add {text} to Main");
                KeyInput.Send(palette.Query, "<CR>");
                await WaitFor(() => !palette.IsVisible);
            }
        }
        finally
        {
            links.TrySetResult("""{"closingIssuesReferences":[]}""");
            window.Close();
        }

        return true;
    }, TestContext.CancellationToken);

    private static async Task WaitFor(Func<bool> done)
    {
        for (var wait = 0; !done(); wait++)
        {
            Assert.IsLessThan(500, wait, "Timed out waiting for the window.");
            await Task.Delay(10);
        }
    }

    /// <summary>A file's text, or null while a save holds it open.</summary>
    private static string? ReadShared(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (IOException)
        {
            return null;
        }
    }

    [TestMethod]
    public async Task EditingADiffsRightSideEditsItsFileAndDiffsAgain()
    {
        var root = Directory.CreateTempSubdirectory("cw-diff-edit").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "f.cs"), "one\ntwo\nTHREE", TestContext.CancellationToken);
            var file = await LocalTextFile.LoadAsync(root, "f.cs", 1000, TestContext.CancellationToken);
            string[] left = ["one", "gone", "two", "three"];
            await s_session.Dispatch(() =>
            {
                var code = new CodeBlock(file);
                var diff = new DiffBlock("f.cs", LineDiff.Rows(left, ["one", "two", "THREE"]));
                diff.ShowWholeFile(diff.SourceLines);
                diff.AttachFile(code);
                var surface = new DocumentSurface();
                surface.SetBlocks([diff]);
                var window = Show(surface);
                var messages = new List<string>();
                var rediffed = 0;
                surface.StatusChanged += messages.Add;
                surface.DiffRediffed += _ => rediffed++;
                try
                {
                    surface.Focus();
                    Assert.AreSame(code, surface.EditableFile);
                    surface.IsReadOnly = true;
                    Assert.IsNull(surface.EditableFile);
                    KeyInput.Send(surface, "x");
                    Assert.AreEqual("one\ntwo\nTHREE", code.Document.Text, "A read-only review can't edit its files.");
                    surface.IsReadOnly = false;
                    Assert.AreSame(code, surface.EditableFile);
                    KeyInput.Send(surface, "jdd");
                    Assert.AreEqual("one\nTHREE", code.Document.Text, "j skips the row that only shows the base, as in Vim's diff mode.");
                    Assert.IsTrue(code.IsDirty);
                    Assert.IsTrue(diff.NeedsRediff);
                    Assert.IsNotNull(diff.Anchors?.Unavailable, "Comments wait until the edit is mapped to the head again.");
                    Assert.AreEqual(4, diff.SourceLines.Count(line => line.LeftNumber.HasValue), "The base keeps all its lines.");

                    surface.RediffNow();
                    Assert.AreEqual(1, rediffed);
                    Assert.IsFalse(diff.NeedsRediff);
                    Assert.IsNull(diff.Anchors?.Unavailable);
                    CollectionAssert.AreEqual(LineDiff.Rows(left, ["one", "THREE"]).ToArray(), diff.SourceLines.ToArray());

                    KeyInput.Send(surface, "u");
                    Assert.AreEqual("one\ntwo\nTHREE", code.Document.Text);
                    surface.RediffNow();
                    Assert.AreEqual("two", diff.SourceLines.Single(line => line.LeftNumber == 3).Right);

                    KeyInput.Send(surface, "<C-w>hx");
                    Assert.AreEqual("This text is read-only.", messages[^1], "The base is never editable.");
                    Assert.IsNull(surface.EditableFile);
                }
                finally
                {
                    window.Close();
                }
            }, TestContext.CancellationToken);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task LongDirtyDiffTitleKeepsItsMarkerClearOfTheFileCommentBubble()
    {
        var root = Directory.CreateTempSubdirectory("cw-dirty-header").FullName;
        try
        {
            var path = string.Concat(Enumerable.Repeat("long-directory/", 12)) + "f.cs";
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, path))!);
            await File.WriteAllTextAsync(Path.Combine(root, path), "one", TestContext.CancellationToken);
            var file = await LocalTextFile.LoadAsync(root, path, 1000, TestContext.CancellationToken);
            await s_session.Dispatch(() =>
            {
                var code = new CodeBlock(file);
                var diff = new DiffBlock(path, LineDiff.Rows(["one"], ["one"]));
                diff.ShowWholeFile(diff.SourceLines);
                diff.AttachFile(code);
                var surface = new DocumentSurface();
                surface.SetBlocks([diff]);
                var window = Show(surface);
                try
                {
                    surface.SetAnnotations(diff, [], [new(null, false, false, false, "file")]);
                    code.Document.Replace(0, 0, "x");
                    Assert.IsTrue(code.IsDirty);
                    Pump();

                    var (title, dirty, mark) = surface.HeaderBounds(0);
                    Assert.IsNotNull(dirty);
                    Assert.IsNotNull(mark);
                    Assert.IsLessThan(path.Length * 5.0, surface.GetSectionBounds(0).Width,
                        "The title is too long for the header, so it's trimmed.");
                    Assert.IsLessThanOrEqualTo(dirty.Value.Left, title.Right, "The marker follows the title.");
                    Assert.IsLessThanOrEqualTo(mark.Value.Left, dirty.Value.Right, "The comment bubble doesn't cover the marker.");
                }
                finally
                {
                    window.Close();
                }
            }, TestContext.CancellationToken);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task KeysAfterACommandReplacesTheFileEditTheNewBuffer()
    {
        var root = Directory.CreateTempSubdirectory("cw-reload-keys").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "f.cs"), "one\ntwo\nthree", TestContext.CancellationToken);
            var before = await LocalTextFile.LoadAsync(root, "f.cs", 1000, TestContext.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(root, "f.cs"), "reloaded", TestContext.CancellationToken);
            var after = await LocalTextFile.LoadAsync(root, "f.cs", 1000, TestContext.CancellationToken);
            await s_session.Dispatch(() =>
            {
                var surface = new DocumentSurface();
                surface.SetBlocks([new CodeBlock(before)]);
                var reloaded = new CodeBlock(after);
                // As :e! does when the file loads before the command returns.
                surface.CommandHandler = _ =>
                {
                    surface.SetBlocks([reloaded]);
                    return true;
                };
                var window = Show(surface);
                try
                {
                    surface.Focus();
                    KeyInput.Send(surface, "jjl:e!<CR>");
                    KeyInput.Send(surface, "dd");
                    Assert.AreEqual("", reloaded.Document.Text, "dd deletes the reloaded file's only line, not a line that's gone.");
                }
                finally
                {
                    window.Close();
                }
            }, TestContext.CancellationToken);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task CtrlVPastesTheClipboardInEveryMode()
    {
        var root = Directory.CreateTempSubdirectory("cw-paste").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "f.cs"), "    one\r\ntwo\r\n", TestContext.CancellationToken);
            var file = await LocalTextFile.LoadAsync(root, "f.cs", 1000, TestContext.CancellationToken);
            await s_session.Dispatch(async Task<bool> () =>
            {
                var code = new CodeBlock(file);
                var surface = new DocumentSurface();
                surface.SetBlocks([code]);
                var window = Show(surface);
                try
                {
                    surface.Focus();
                    var clipboard = window.Clipboard!;

                    // The clipboard answers asynchronously, so each paste waits for what it should produce.
                    async Task Paste(Func<string?> actual, string expected, string? message = null)
                    {
                        KeyInput.Send(surface, "<C-v>");
                        for (var i = 0; i < 100 && actual() != expected; i++)
                        {
                            Pump();
                            await Task.Delay(10);
                        }

                        Assert.AreEqual(expected, actual(), message);
                    }

                    string Text() => code.Document.Text;

                    await clipboard.SetTextAsync("A\r\nB");
                    await Paste(Text, "A\nB    one\ntwo", "Normal mode puts before the cursor, as \"+P does, in the file's line endings.");
                    Assert.AreEqual(Core.Editing.VimMode.Normal, surface.Vim.Mode);
                    KeyInput.Send(surface, "u");
                    Assert.AreEqual("    one\ntwo", code.Document.Text);

                    KeyInput.Send(surface, "A");
                    KeyInput.Type(surface, "x");
                    await Paste(Text, "    onexA\nB\ntwo", "Insert mode pastes at the caret without autoindent.");
                    Assert.AreEqual(Core.Editing.VimMode.Insert, surface.Vim.Mode);
                    KeyInput.Send(surface, "<Esc>");
                    KeyInput.Send(surface, "u");
                    Assert.AreEqual("    onex\ntwo", code.Document.Text, "The paste is its own undo step.");
                    KeyInput.Send(surface, "u");
                    Assert.AreEqual("    one\ntwo", code.Document.Text);

                    await clipboard.SetTextAsync("X");
                    KeyInput.Send(surface, "j0vl");
                    await Paste(Text, "    one\nXo", "Visual mode replaces the selection.");
                    Assert.AreEqual(Core.Editing.VimMode.Normal, surface.Vim.Mode);
                    KeyInput.Send(surface, "lv");
                    await Paste(Text, "    one\nXX", "The replaced text doesn't take the clipboard's place.");
                    Assert.AreEqual("X", await clipboard.TryGetTextAsync());
                    KeyInput.Send(surface, "u");
                    Assert.AreEqual("    one\nXo", code.Document.Text);
                    KeyInput.Send(surface, "u");
                    Assert.AreEqual("    one\ntwo", code.Document.Text);

                    await clipboard.SetTextAsync("first\nsecond");
                    KeyInput.Send(surface, ":");
                    await Paste(() => surface.Vim.CommandLine, ":first");
                    KeyInput.Send(surface, "<Esc>/");
                    await Paste(() => surface.Vim.CommandLine, "/first");
                    KeyInput.Send(surface, "<Esc>");
                    Assert.AreEqual("    one\ntwo", code.Document.Text);
                }
                finally
                {
                    window.Close();
                }

                return true;
            }, TestContext.CancellationToken);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void ChangedOnlyFoldsUnchangedRunsButKeepsFilesWithoutChanges()
    {
        var unchanged = Enumerable.Range(1, 20).Select(i => new ProjectedDiffLine($"l{i}", $"l{i}", i, i, DiffKind.Context, DiffKind.Context)).ToList();
        var lines = unchanged.ToList();
        lines[9] = new("old", "new", 10, 10, DiffKind.Removed, DiffKind.Added);
        var block = new DiffBlock("f.cs", lines);

        block.SetView(new(ChangedOnly: true));

        CollectionAssert.AreEqual(new[] { -1, 6, 7, 8, 9, 10, 11, 12, -1 },
            Enumerable.Range(0, block.Lines.Count).Select(block.SourceRow).ToArray());
        Assert.IsTrue(block.Lines[0].IsHeader);
        StringAssert.Contains(block.Lines[0].Left, "6 unchanged lines");
        StringAssert.Contains(block.Lines[^1].Left, "7 unchanged lines");
        Assert.AreEqual(4, block.DisplayRow(9));

        var renamed = new DiffBlock("r.cs", unchanged);
        renamed.SetView(new(ChangedOnly: true));
        Assert.HasCount(20, renamed.Lines);
    }

    [TestMethod]
    public Task ChangingTheDiffViewKeepsTheTopSourceLine() => s_session.Dispatch(() =>
    {
        var lines = Enumerable.Range(1, 200).Select(i => new ProjectedDiffLine($"l{i}", $"l{i}", i, i, DiffKind.Context, DiffKind.Context)).ToList();
        for (var i = 140; i < 200; i++)
        {
            lines[i] = new("old", "new", i + 1, i + 1, DiffKind.Removed, DiffKind.Added);
        }

        var block = new DiffBlock("f.cs", lines);
        var surface = new DocumentSurface();
        surface.SetBlocks([block]);
        var window = Show(surface);
        try
        {
            Pump();
            surface.Offset = new(0, surface.Offset.Y + 149 * 21);
            Pump();
            var before = surface.Offset.Y;

            surface.SetDiffView([block], new(ChangedOnly: true));
            Pump();

            // The first 137 unchanged source lines fold into one gap row above the context before the change at 140.
            Assert.AreEqual(1, block.DisplayRow(137));
            Assert.AreEqual(136 * 21, before - surface.Offset.Y, 0.5);
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task SelectableTextBlockExposesSelectedText() => s_session.Dispatch(() =>
    {
        var description = new SelectableTextBlock
        {
            Text = "Fixes the build, see attached.",
            FontSize = 14,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        };
        var window = new Window { Width = 600, Height = 200, Content = description };
        window.Show();
        try
        {
            Pump();
            description.SelectionStart = 0;
            description.SelectionEnd = 5;
            Assert.AreEqual("Fixes", description.SelectedText);
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ReviewRendersIndependentlyFoldableFileSlicesWithOriginalLineNumbers() => s_session.Dispatch(() =>
    {
        var rows = DiffProjection.Parse("""
            diff --git a/first.cs b/first.cs
            @@ -9 +11 @@
            -old
            +new
            diff --git a/second.cs b/second.cs
            @@ -0,0 +1 @@
            +second
            """);
        var surface = new DocumentSurface();
        surface.SetBlocks(DocumentComposition.Review(rows));
        var window = Show(surface);
        try
        {
            Pump();
            var files = surface.Blocks.Cast<DiffBlock>().ToArray();
            Assert.HasCount(2, files);
            CollectionAssert.AreEqual(new[] { "first.cs", "second.cs" }, files.Select(file => file.Title).ToArray());
            Assert.IsFalse(files.SelectMany(file => file.Lines).Any(line => line.Left.StartsWith("diff --git", StringComparison.Ordinal)));
            Assert.AreEqual((9, 11), (files[0].Lines[1].LeftNumber, files[0].Lines[1].RightNumber));
            Assert.AreEqual((null, 1), (files[1].Lines[1].LeftNumber, files[1].Lines[1].RightNumber));
            Assert.AreEqual("+second", files[1].GetRow(1));
            surface.Focus();
            window.KeyPress(Key.Z, RawInputModifiers.None, default, null);
            window.KeyPress(Key.A, RawInputModifiers.None, default, null);
            Assert.IsTrue(files[0].IsCollapsed);
            Assert.IsFalse(files[1].IsCollapsed);
            window.KeyPress(Key.J, RawInputModifiers.None, default, null);
            Assert.AreEqual((1, 0), surface.CursorPosition);
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DiffAnnotationsTakeWholeLinesUnderTheirRowAndMarksActivate() => s_session.Dispatch(() =>
    {
        var block = new DiffBlock("a.cs", DiffProjection.Split(DiffProjection.Parse("@@ -1,3 +1,3 @@\n one\n-old\n+new\n three\n")));
        var card = new Border { Height = 50 };
        var file = new Border { Height = 30 };
        var surface = new DocumentSurface();
        surface.SetBlocks([block]);
        var window = Show(surface);
        try
        {
            object[]? activated = null;
            surface.MarkActivated += (_, keys) => activated = [.. keys];
            surface.SetAnnotations(block, [new(card, 2, false), new(file, null, false)], [new(2, false, true, false, "t1")]);
            Pump();

            var row = block.RowOf(2, left: false);
            var tops = block.RowTops(40, 80);
            Assert.AreEqual(2, tops[0], "A file annotation takes whole lines above the first row.");
            Assert.AreEqual(3, block.AnnotationLines(row));
            Assert.AreEqual(4, tops[row + 1] - tops[row], "The row keeps its one text line above its annotation.");
            Assert.AreEqual(block.RowOf(3, left: false), block.RowOf(5, left: false), "A line the diff doesn't show maps to the row before it.");
            Assert.IsTrue(card.IsAttachedToVisualTree());
            var (rowTop, rowHeight) = surface.RowExtent(0, row);
            Assert.AreEqual(21, rowHeight);
            Assert.IsGreaterThanOrEqualTo(rowTop + rowHeight - surface.Offset.Y, card.Bounds.Top);

            surface.RestoreCursor((0, 0));
            Assert.IsTrue(surface.MoveToMark(forward: true));
            Assert.AreEqual((0, row), surface.CursorPosition);
            Assert.AreEqual("t1", surface.MarksAtCursor().Single().Key);
            Assert.IsFalse(surface.MoveToMark(forward: true));

            var section = surface.GetSectionBounds(0);
            var mark = surface.TranslatePoint(new Point(section.Center.X + 8, rowTop - surface.Offset.Y + 10), window)!.Value;
            window.MouseDown(mark, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(mark, MouseButton.Left, RawInputModifiers.None);
            CollectionAssert.AreEqual(new object[] { "t1" }, activated);

            surface.SetAnnotations(block, [], [new(null, false, false, true, "file")]);
            Pump();
            section = surface.GetSectionBounds(0);
            var header = surface.TranslatePoint(new Point(section.Right - 24, section.Top + 18), window)!.Value;
            window.MouseDown(header, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(header, MouseButton.Left, RawInputModifiers.None);
            CollectionAssert.AreEqual(new object[] { "file" }, activated, "A file mark sits in the header.");
            Assert.IsFalse(block.IsCollapsed, "Clicking the file mark doesn't fold the file.");

            surface.SetAnnotations(block, [], []);
            Pump();
            Assert.IsFalse(card.IsAttachedToVisualTree());
            Assert.AreEqual(0, block.RowTops(40, 80)[0]);
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DiffRowsWrapLongLinesInsteadOfScrollingHorizontally() => s_session.Dispatch(() =>
    {
        var words = string.Join(' ', Enumerable.Repeat("word", 80));
        var block = new DiffBlock("wrap.cs", DiffProjection.Split(DiffProjection.Parse(
            $"@@ -1,2 +1,3 @@\n-{words}\n+short\n+right only\n after\n")));
        var surface = new DocumentSurface();
        surface.SetBlocks([block]);
        var window = Show(surface);
        try
        {
            Pump();
            var tops = block.RowTops(40, 80);
            Assert.AreEqual(TextWrap.Segments(words, 40).Count, tops[2] - tops[1]);
            Assert.AreEqual(1, tops[3] - tops[2]);
            Assert.IsTrue(TextWrap.Segments(words, 40).All(segment => segment.Length <= 40));
            Assert.AreEqual(words, string.Concat(TextWrap.Segments(words, 40).Select(s => words.Substring(s.Start, s.Length))));

            var scroll = (ScrollViewer)window.Content!;
            Assert.AreEqual(scroll.Viewport.Width, scroll.Extent.Width, 0.5);
            var section = surface.GetSectionBounds(0);
            Assert.IsGreaterThan(21.0 * 6, section.Height);

            var firstChangedRow = section.Top + 44 + 21 + 10;
            var rightEnd = At(section.Right - 5, firstChangedRow);
            window.MouseDown(rightEnd, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(rightEnd, MouseButton.Left, RawInputModifiers.None);
            Assert.AreEqual("", surface.GetSelectedText());
            Drag(rightEnd, At(section.Left + 58, firstChangedRow));
            Assert.AreEqual("short", surface.GetSelectedText());

            var columns = (int)((section.Width / 2 - 58 - 4) / (surface.ScrollSize.Width / 3));
            var wrapped = TextWrap.Segments(words, columns);
            Drag(At(section.Left + 58, firstChangedRow + 21),
                At(section.Center.X - 5, firstChangedRow + (wrapped.Count + 1) * 21));
            Assert.AreEqual(words[wrapped[1].Start..] + Environment.NewLine + "after", surface.GetSelectedText());

            Point At(double x, double y) => surface.TranslatePoint(new Point(x, y), window)!.Value;

            void Drag(Point start, Point end)
            {
                window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                window.MouseUp(end, MouseButton.Left, RawInputModifiers.None);
            }
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DraftsEditWithVimKeysAndSwallowTheTextOfCommands() => s_session.Dispatch(() =>
    {
        var document = new VersionedDocument("");
        using var editor = new DraftEditor(document);
        var window = ShowEditor(editor);
        try
        {
            Assert.AreEqual(Core.Editing.VimMode.Insert, editor.Vim.Mode, "Drafts open in Insert mode.");
            window.KeyTextInput("hello brave world");
            KeyInput.Send(editor, "<Esc>bbdw");
            Assert.AreEqual("hello world", document.Text);
            Assert.AreEqual("NORMAL", editor.ModeText);

            // A command key's own text input doesn't reach the text it starts editing.
            KeyInput.Send(editor, "A");
            window.KeyTextInput("A");
            window.KeyTextInput("!");
            Assert.AreEqual("hello world!", document.Text);

            KeyInput.Send(editor, "<Esc>u");
            Assert.AreEqual("hello world", document.Text);
            KeyInput.Send(editor, "V");
            Assert.AreEqual("V-LINE", editor.ModeText);
            Assert.AreEqual("hello world", editor.SelectedText, "Visual selections show as the editor's selection.");
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task DraftInputReplacesSelectionsAndKeepsUndoAndGraphemeBoundaries() => s_session.Dispatch(() =>
    {
        var document = new VersionedDocument("A😀e\u0301Z");
        using var editor = new DraftEditor(document);
        var window = ShowEditor(editor);
        try
        {
            editor.Select(1, 5);
            window.KeyTextInput("β");
            Assert.AreEqual("AβZ", document.Text);
            window.KeyPress(Key.Z, RawInputModifiers.Control, default, null);
            Assert.AreEqual("A😀e\u0301Z", document.Text);
            window.KeyPress(Key.Z, RawInputModifiers.Control | RawInputModifiers.Shift, default, null);
            Assert.AreEqual("AβZ", document.Text);
            Assert.AreEqual(2, editor.SelectionStart, "Redo restores the caret after the edit.");
            window.KeyTextInput("c");
            window.KeyTextInput("d");
            Assert.AreEqual("AβcdZ", document.Text);
            window.KeyPress(Key.Z, RawInputModifiers.Control, default, null);
            Assert.AreEqual("AβZ", document.Text, "Consecutive typing undoes as one step.");
            Assert.AreEqual(2, editor.SelectionStart);
            document.Text = "A😀e\u0301Z";
            editor.Select(5, 5);
            window.KeyPress(Key.Back, RawInputModifiers.None, default, null);
            Assert.AreEqual("A😀Z", document.Text);
            window.KeyPress(Key.Back, RawInputModifiers.None, default, null);
            Assert.AreEqual("AZ", document.Text);
            document.Text = "x👩🏽‍💻y";
            editor.Select(document.TextLength - 1, document.TextLength - 1);
            window.KeyPress(Key.Back, RawInputModifiers.None, default, null);
            Assert.AreEqual("xy", document.Text);
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ImePreeditStaysOutOfSnapshotsAndCommitsOnlyOnce() => s_session.Dispatch(() =>
    {
        var document = new VersionedDocument("prefix ");
        using var editor = new DraftEditor(document);
        var window = ShowEditor(editor);
        try
        {
            editor.Select(document.TextLength, document.TextLength);
            var client = InputClient(editor);
            var before = document.CaptureSnapshot();
            client.SetPreeditText("に", 1);
            Pump();
            Assert.IsTrue(document.IsCurrent(before));
            Assert.AreEqual("prefix ", document.Text);
            window.KeyPress(Key.Enter, RawInputModifiers.None, default, null);
            Assert.IsTrue(document.IsCurrent(before));
            window.KeyTextInput("日本");
            client.SetPreeditText("", 0);
            Assert.AreEqual("prefix 日本", document.Text);
            Assert.AreEqual(before.Revision + 1, document.Revision);
            Assert.AreEqual(document.TextLength, editor.CaretIndex);
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ImePreeditReplacesSelectedParagraphsOnlyInTheDisplay() => s_session.Dispatch(() =>
    {
        var document = new VersionedDocument("first\nsecond\nthird");
        using var editor = new DraftEditor(document);
        var window = ShowEditor(editor);
        try
        {
            editor.Select(3, 14);
            var client = InputClient(editor);
            var before = document.CaptureSnapshot();
            client.SetPreeditText("に", 1);
            Pump();
            Assert.AreEqual(6, client.CursorRectangle.Y, 0.1);
            Assert.IsTrue(document.IsCurrent(before));
            client.SetPreeditText("a\nb\nc\nd\ne", 9);
            window.Width = 450;
            Pump();
            Assert.IsTrue(client.CursorRectangle.Y > 80);
            Assert.IsTrue(document.IsCurrent(before));
            client.SetPreeditText("", 0);
            Assert.AreEqual("st\nsecond\nt", editor.SelectedText);
            client.SetPreeditText("に", 1);
            window.KeyTextInput("日本");
            Assert.AreEqual("fir日本hird", document.Text);
            Assert.AreEqual(before.Revision + 1, document.Revision);
            window.KeyPress(Key.Z, RawInputModifiers.Control, default, null);
            Assert.AreEqual(before.Text.Text, document.Text);
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ImeSelectionMapsToItsParagraphAndRtlUsesShapedCaretGeometry() => s_session.Dispatch(() =>
    {
        var document = new VersionedDocument("first\r\nאבג 😀last");
        using var editor = new DraftEditor(document);
        var window = ShowEditor(editor);
        try
        {
            editor.Select(7, 10);
            var client = InputClient(editor);
            Assert.AreEqual("אבג 😀last", client.SurroundingText);
            Assert.AreEqual(new TextSelection(0, 3), client.Selection);
            client.Selection = new(4, 6);
            Assert.AreEqual("😀", editor.SelectedText);
            window.KeyTextInput("中");
            Assert.AreEqual("first\r\nאבג 中last", document.Text);

            document.Text = "אבגד";
            editor.FlowDirection = FlowDirection.RightToLeft;
            Pump();
            editor.Select(0, 0);
            var start = client.CursorRectangle;
            editor.Select(document.TextLength, document.TextLength);
            var end = client.CursorRectangle;
            Assert.IsTrue(start.X > end.X, $"RTL start {start.X}, end {end.X}");
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    private static TextInputMethodClient InputClient(DraftEditor editor)
    {
        var request = new TextInputMethodClientRequestedEventArgs
        {
            RoutedEvent = InputElement.TextInputMethodClientRequestedEvent,
        };
        editor.RaiseEvent(request);
        Assert.IsNotNull(request.Client);
        return request.Client;
    }

    private static Window ShowEditor(DraftEditor editor)
    {
        var window = new Window { Width = 600, Height = 200, Content = editor };
        window.Show();
        Pump();
        editor.Focus();
        return window;
    }

    private static Window Show(DocumentSurface surface)
    {
        var window = new Window
        {
            Width = 800,
            Height = 600,
            Content = new ScrollViewer { Content = surface },
        };
        window.Show();
        Pump();
        return window;
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    public TestContext TestContext { get; set; } = null!;
}
