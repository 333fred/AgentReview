using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
