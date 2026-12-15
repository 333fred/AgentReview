using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CopilotWorkspaces.Core;
using CopilotWorkspaces.Core.Text;
using CopilotWorkspaces.Desktop.Editor;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: DoNotParallelize]

namespace CopilotWorkspaces.Desktop.Tests;

public sealed class TestBootstrap
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

[TestClass]
public sealed class DocumentSurfaceTests
{
    private static HeadlessUnitTestSession s_session = null!;

    [ClassInitialize]
    public static void Initialize(TestContext _) => s_session = HeadlessUnitTestSession.StartNew(typeof(TestBootstrap));

    [ClassCleanup]
    public static async Task Cleanup() => await s_session.DisposeAsync();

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
    public Task SelectionCrossesBlocksAndDraftsKeepNativeTextInput() => s_session.Dispatch(() =>
    {
        var surface = new DocumentSurface();
        var draft = new DraftBlock("Review");
        surface.SetBlocks([new CodeBlock("file.cs", "one\ntwo"), new ProseBlock("Agent", "assistant"), draft]);
        var window = Show(surface);
        try
        {
            surface.Focus();
            window.KeyPress(Key.J, RawInputModifiers.Shift, default, null);
            window.KeyPress(Key.J, RawInputModifiers.Shift, default, null);
            Assert.AreEqual(string.Join(Environment.NewLine, "one", "two", "assistant"), surface.GetSelectedText());
            surface.SetBlocks([.. surface.Blocks, new ProseBlock("Another message", "appended")], preservePosition: true);
            Assert.AreEqual(string.Join(Environment.NewLine, "one", "two", "assistant"), surface.GetSelectedText());
            window.KeyPress(Key.J, RawInputModifiers.None, default, null);
            window.KeyPress(Key.Enter, RawInputModifiers.None, default, null);
            window.KeyTextInput("Native draft");
            Assert.AreEqual("Native draft", draft.Document.Text);
            window.KeyPress(Key.Escape, RawInputModifiers.None, default, null);
            window.KeyPress(Key.K, RawInputModifiers.None, default, null);
            Assert.AreEqual("assistant", surface.GetSelectedText());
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
            Assert.AreEqual("source", surface.GetSelectedText());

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
            window.KeyPress(Key.J, RawInputModifiers.Shift, default, null);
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
            window.KeyPress(Key.J, RawInputModifiers.Shift, default, null);
            window.KeyPress(Key.J, RawInputModifiers.Shift, default, null);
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
        surface.SetBlocks(DocumentComposition.Transcript([new SessionMessage(false, "```\n\talpha\nbeta gamma\n```")]));
        var window = Show(surface);
        try
        {
            Pump();
            var section = surface.GetSectionBounds(0);
            using var layout = new TextLayout("beta gamma", Typeface.Default, 13, Brushes.White, lineHeight: 21);
            var start = At(section.Left + 58, section.Top + 54);
            var end = At(section.Left + 58 + layout.HitTestTextPosition(4).X, section.Top + 54 + layout.Height);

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
            Assert.AreEqual("Thinking · 2 tool calls", surface.GetSelectedText());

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
            Assert.AreEqual("Checked the example.", surface.GetSelectedText());
            window.KeyPress(Key.J, RawInputModifiers.None, default, null);
            window.KeyPress(Key.Z, RawInputModifiers.None, default, null);
            window.KeyPress(Key.A, RawInputModifiers.None, default, null);
            window.KeyPress(Key.J, RawInputModifiers.None, default, null);
            Assert.AreEqual("int answer = 42;", surface.GetSelectedText());
            window.KeyPress(Key.J, RawInputModifiers.None, default, null);
            Assert.AreEqual("Done", surface.GetSelectedText());
            window.KeyPress(Key.K, RawInputModifiers.None, default, null);
            window.KeyPress(Key.K, RawInputModifiers.None, default, null);
            window.KeyPress(Key.Enter, RawInputModifiers.None, default, null);
            Assert.AreEqual("Completed: Read source (read)", surface.GetSelectedText());
            Assert.IsFalse(surface.Blocks.Any(block => block.GetRow(0) == "int answer = 42;"));
            Assert.IsTrue(surface.Blocks.Any(block => block.GetRow(0) == "Checked the example."));

            window.KeyPress(Key.G, RawInputModifiers.None, default, null);
            window.KeyPress(Key.G, RawInputModifiers.None, default, null);
            window.KeyPress(Key.Enter, RawInputModifiers.None, default, null);
            Assert.HasCount(3, surface.Blocks);
            Assert.AreEqual("Thinking · 2 tool calls", surface.GetSelectedText());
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
            Assert.AreEqual("int answer = 42;", surface.GetSelectedText());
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
            Assert.AreEqual((9, 11), (files[0].Lines[2].LeftNumber, files[0].Lines[2].RightNumber));
            Assert.AreEqual((null, 1), (files[1].Lines[2].LeftNumber, files[1].Lines[2].RightNumber));
            Assert.AreEqual("+second", files[1].GetRow(2));
            surface.Focus();
            window.KeyPress(Key.Z, RawInputModifiers.None, default, null);
            window.KeyPress(Key.A, RawInputModifiers.None, default, null);
            Assert.IsTrue(files[0].IsCollapsed);
            Assert.IsFalse(files[1].IsCollapsed);
            window.KeyPress(Key.J, RawInputModifiers.None, default, null);
            Assert.AreEqual("diff --git a/second.cs b/second.cs", surface.GetSelectedText());
        }
        finally
        {
            window.Close();
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CompositionViewLoadsItsTemplatesAndKeepsDraftsWhenChangingMode() => s_session.Dispatch(() =>
    {
        var prototype = new EditorPrototype();
        var window = new Window { Width = 1000, Height = 700, Content = prototype };
        window.Show();
        try
        {
            Pump();
            var surface = prototype.FindControl<DocumentSurface>("Surface")!;
            var draft = surface.Blocks.OfType<DraftBlock>().Single();
            draft.Document.Text = "Keep this draft";
            var codeMode = prototype.FindControl<Button>("CodeMode");
            Assert.IsNotNull(codeMode);
            codeMode.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var mixed = prototype.FindControl<Button>("MixedMode")!;
            mixed.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.AreSame(draft, surface.Blocks.OfType<DraftBlock>().Single());
            Assert.AreEqual("Keep this draft", draft.Document.Text);
            Assert.IsNotNull(surface.GetVisualDescendants().OfType<DraftEditor>().SingleOrDefault());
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
