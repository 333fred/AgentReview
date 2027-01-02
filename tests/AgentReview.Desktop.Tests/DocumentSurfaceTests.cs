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

    private static string FixtureIdentity(string name) => name.ToLowerInvariant() switch
    {
        "github.com/org/main" or "github.com/org/renamed" => "github.com/101",
        "github.com/org/docs" => "github.com/102",
        "github.com/org/cache" => "github.com/103",
        "github.com/org/queue" => "github.com/104",
        "github.com/org/first" => "github.com/105",
        "github.com/org/second" => "github.com/106",
        "github.com/org/third" => "github.com/107",
        "github.com/fixture/finished-pins" => "github.com/108",
        "github.com/fixture/failed-filter" => "github.com/109",
        "github.com/org/beta" => "github.com/110",
        "github.com/org/other" => "github.com/111",
        "github.com/org/removed" => "github.com/112",
        "github.com/org/dest" => "github.com/113",
        _ => throw new ArgumentException($"Unknown fixture repository {name}.", nameof(name)),
    };

    private static Task OpenFixturePullRequestAsync(ReviewWindow window, ReviewWorkspace workspace, PullRequest request)
    {
        var identity = FixtureIdentity(workspace.Repository);
        workspace = workspace with { RepositoryIdentity = identity, IsLive = true };
        var catalogField = typeof(ReviewWindow).GetField("_catalog", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var workspaceField = typeof(ReviewWindow).GetField("_workspace", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        if (catalogField.GetValue(window) is WorkspaceCatalog { Repositories.Length: 0 }
            && workspaceField.GetValue(window) is null)
            workspaceField.SetValue(window, workspace);
        return window.OpenPullRequestAsync(workspace,
            request with { RepositoryIdentity = identity }, ReviewWindow.LoadOrigin.Ordinary);
    }

    private static ReviewService FixtureService(RunCommand run, Func<string, CancellationToken, Task<string>?>? resolve = null) => new((directory, program, args, token) =>
    {
        if (program == "gh" && args is ["api", "--hostname", "github.com", var endpoint])
        {
            if (resolve?.Invoke(endpoint, token) is { } response)
                return response;
            var name = endpoint.ToLowerInvariant() switch
            {
                "repositories/101" or "repos/org/main" => "org/main",
                "repositories/102" or "repos/org/docs" => "org/docs",
                "repositories/103" or "repos/org/cache" => "org/cache",
                "repositories/104" or "repos/org/queue" => "org/queue",
                "repositories/105" or "repos/org/first" => "org/first",
                "repositories/106" or "repos/org/second" => "org/second",
                "repositories/107" or "repos/org/third" => "org/third",
                "repositories/108" or "repos/fixture/finished-pins" => "fixture/finished-pins",
                "repositories/109" or "repos/fixture/failed-filter" => "fixture/failed-filter",
                "repositories/110" or "repos/org/beta" => "org/beta",
                "repositories/111" or "repos/org/other" => "org/other",
                "repositories/113" or "repos/org/dest" => "org/dest",
                _ => null,
            };
            if (name is not null)
                return Task.FromResult($$"""{"id":{{FixtureRepositoryId(name)}},"full_name":"{{name}}"}""");
        }

        return run(directory, program, args, token);
    });

    private static long FixtureRepositoryId(string name) => name switch
    {
        "org/main" => 101, "org/docs" => 102, "org/cache" => 103, "org/queue" => 104,
        "org/first" => 105, "org/second" => 106, "org/third" => 107,
        "fixture/finished-pins" => 108, "fixture/failed-filter" => 109, "org/beta" => 110,
        "org/other" => 111, _ => 113,
    };

    /// <summary>A page of the issues GitHub lists pull request <paramref name="number"/> of repository <paramref name="repositoryId"/> as closing.</summary>
    /// <param name="next">The cursor of the page after this one, or null when this is the last.</param>
    private static string LinkedIssuesPage(long repositoryId, int number, IEnumerable<(long Id, string Slug, int Issue)> links,
        string? next = null) => new System.Text.Json.Nodes.JsonObject
        {
            ["data"] = new System.Text.Json.Nodes.JsonObject
            {
                ["repository"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["databaseId"] = repositoryId,
                    ["pullRequest"] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["number"] = number,
                        ["closingIssuesReferences"] = new System.Text.Json.Nodes.JsonObject
                        {
                            ["nodes"] = new System.Text.Json.Nodes.JsonArray([.. links.Select(link => new System.Text.Json.Nodes.JsonObject
                            {
                                ["number"] = link.Issue,
                                ["repository"] = new System.Text.Json.Nodes.JsonObject { ["databaseId"] = link.Id, ["nameWithOwner"] = link.Slug },
                            })]),
                            ["pageInfo"] = new System.Text.Json.Nodes.JsonObject { ["hasNextPage"] = next is not null, ["endCursor"] = next },
                        },
                    },
                },
            },
        }.ToJsonString();

    /// <summary>Whether gh was asked for a pull request's linked issues by the query that confirms its repository's ID.</summary>
    /// <param name="repository">The repository the query names, as host/owner/name.</param>
    private static bool IsLinkedIssuesQuery(IReadOnlyList<string> args, out string repository, out int number, out string? cursor)
    {
        repository = "";
        number = 0;
        cursor = null;
        if (args is not ["api", "graphql", "--hostname", var host, "-f", _, "-f", var owner, "-f", var name, .., "-F", var count]
            || !owner.StartsWith("owner=", StringComparison.Ordinal) || !name.StartsWith("name=", StringComparison.Ordinal)
            || !count.StartsWith("number=", StringComparison.Ordinal))
            return false;
        if (args.Count == 14 && args[10] == "-f" && args[11].StartsWith("cursor=", StringComparison.Ordinal))
            cursor = args[11]["cursor=".Length..];
        else if (args.Count != 12)
            return false;
        repository = $"{host}/{owner["owner=".Length..]}/{name["name=".Length..]}";
        number = int.Parse(count["number=".Length..], System.Globalization.CultureInfo.InvariantCulture);
        return true;
    }

    [ClassCleanup]
    public static async Task Cleanup() => await s_session.DisposeAsync();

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
    [DataRow("", 900, false)]
    [DataRow("# ", 900, false)]
    [DataRow("An introduction just long enough ", 490, true)]
    public Task CommentLinkSharesTheSurroundingTextBaseline(string prefix, int width, bool wraps) => s_session.Dispatch(() =>
    {
        const string url = "https://example.com";
        string? opened = null;
        var surface = new CommentSurface(Assert.Fail, new CommentDrafts())
        {
            ResolveLink = href => () =>
            {
                opened = href;
                return Task.CompletedTask;
            },
        };
        var card = surface.Card(new("Review comment", $"{prefix}Before {url} after", null, []));
        var window = new Window { Width = width, Height = 180, Content = card };
        window.Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(new Uri("avares://AgentReview.Desktop/"))
        {
            Source = new Uri("avares://AgentReview.Desktop/Editor/MarkdownStyles.axaml"),
        });
        window.Show();
        try
        {
            Pump();
            var paragraph = card.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Single(text => text.Classes.Contains("markdown"));
            var button = paragraph.GetVisualDescendants().OfType<Button>().Single();
            var label = Assert.IsInstanceOfType<TextBlock>(button.Presenter?.Child);
            Assert.AreEqual(url, label.Text);
            var text = paragraph.Inlines!.Text!;
            var layout = paragraph.TextLayout;
            var line = layout.GetLineIndexFromCharacterIndex(text.IndexOf('\uFFFC'), trailingEdge: false);
            Assert.AreEqual(line, layout.GetLineIndexFromCharacterIndex(text.IndexOf("Before", StringComparison.Ordinal), trailingEdge: false),
                $"Before, link and after must share a line (layout width {paragraph.Bounds.Width}, link width {button.Bounds.Width}).");
            Assert.AreEqual(line, layout.GetLineIndexFromCharacterIndex(text.IndexOf("after", StringComparison.Ordinal), trailingEdge: false));
            Assert.AreEqual(wraps, line > 0);

            var adjacentBaseline = layout.TextLines.Take(line).Sum(textLine => textLine.Height) + layout.TextLines[line].Baseline;
            var expected = paragraph.TranslatePoint(new(0, adjacentBaseline), window)!.Value.Y;
            var actual = label.TranslatePoint(new(0, label.TextLayout.TextLines[0].Baseline), window)!.Value.Y;
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.AreEqual(url, opened);
            Assert.AreEqual(expected, actual, 0.5, $"Link baseline delta on line {line + 1}: {actual - expected:F3} DIP.");
        }
        finally
        {
            window.Close();
        }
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
        var service = FixtureService((_, program, args, _) => Task.FromResult((program, args) switch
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
            ("gh", ["api", "graphql", ..]) => """{"data":{"repository":{"pullRequest":{"reviews":{"nodes":[]}}}}}""",
            // Colors every line as a keyword, so the diff's colors show they came through this runner.
            ("tree-sitter", ["highlight", "--html", "--layout", "fragment", "--style", "minimal", "--", var file]) =>
                "<code>" + string.Join('\n', File.ReadAllText(file).Split('\n').Select(line => line.Length == 0 ? ""
                    : $"<span class='keyword'>{System.Security.SecurityElement.Escape(line)}</span>")) + "</code>",
            _ => throw new AssertFailedException($"Unexpected command: {program} {string.Join(' ', args)}"),
        }));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db")), sessions: Sessions, watchers: Watches.Service, time: Time);
        try
        {
            await OpenFixturePullRequestAsync(window, new("checkout", "origin", "github.com/org/main", [], []),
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
            await IdleAsync(window);
            var newRow = file.SourceLines.Select((line, index) => (line, index)).Single(row => row.line.Right == "new").index;
            CollectionAssert.AreEqual(new[] { new SyntaxSpan(0, 3, SyntaxKind.Keyword) }, file.Highlight!.Right[newRow]);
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
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "view", "42", ..]) => Task.FromResult($$"""
                {"baseRefOid":"{{baseRevision}}","headRefOid":"{{head}}","state":"OPEN","body":""}
                """),
            ("git", ["worktree", "list", "--porcelain", "-z"]) => Task.FromResult($"worktree {checkout.FullName}\0HEAD {head}\0\0"),
            ("git", ["cat-file", "-e", _]) => Task.FromResult(""),
            ("git", ["cat-file", "-t", _]) => Task.FromResult("commit\n"),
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
        var window = new ReviewWindow(null, service, store, sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 900, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await OpenFixturePullRequestAsync(window, new(checkout.FullName, "origin", "github.com/org/main", [], []),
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
            await IdleAsync(window);
            Assert.IsTrue(surface.EditableFile?.File?.Path == fileName);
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

            await using (var reader = CheckoutPaths.OpenRead(file))
            {
                Assert.AreNotEqual(-1, reader.ReadByte());
                surface.Focus();
                KeyInput.Send(surface, ":w<CR>");
                await IdleAsync(window);
                Assert.IsTrue(status.Text == $"Saved {fileName}."
                    || status.Text?.StartsWith("Couldn't save ", StringComparison.Ordinal) == true);
                Assert.AreEqual($"Saved {fileName}.", status.Text);
                Assert.AreEqual("notes!\n", File.ReadAllText(file));
            }

            Assert.IsFalse(titleMark.IsVisible);
            Assert.IsFalse(RowMark().IsVisible);
            return true;
        }
        finally
        {
            window.Close();
            await CloseAsync(window);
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
        var service = FixtureService((_, program, args, _) => (program, args) switch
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
            ("git", ["cat-file", "-t", _]) => Task.FromResult("commit\n"),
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
        var window = new ReviewWindow(null, service, store, sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        var browser = window.FindControl<ListBox>("ReviewFiles")!;
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await OpenFixturePullRequestAsync(window, new(checkout.FullName, "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false));
            var latest = window.FindControl<StackPanel>("IterationButtons")!.Children
                .OfType<Avalonia.Controls.Primitives.ToggleButton>().Last();
            await Click(latest, () => App()?.Blocks.Any(block => block.Lines.Any(line => line.Left == "one")) == true);
            browser.SelectedItem = App();
            browser.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            var surface = window.FindControl<DocumentSurface>("Diff")!;
            await IdleAsync(window);
            Assert.IsTrue(surface.EditableFile?.File?.Path == "app.txt");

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
            await IdleAsync(window);
            Assert.IsTrue(surface.EditableFile is { IsDirty: false } && ReadShared(file) == "two!\n");
            Assert.IsFalse(App()!.IsDirty);
            return true;
        }
        finally
        {
            window.Close();
            await CloseAsync(window);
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
        var service = FixtureService((_, program, args, _) => (program, args) switch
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
            ("git", ["cat-file", "-t", _]) => Task.FromResult("commit\n"),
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
        var window = new ReviewWindow(null, service, store, sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        var browser = window.FindControl<ListBox>("ReviewFiles")!;
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await OpenFixturePullRequestAsync(window, new(checkout.FullName, "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false));
            var buttons = window.FindControl<StackPanel>("IterationButtons")!.Children
                .OfType<Avalonia.Controls.Primitives.ToggleButton>().ToArray();
            await Click(buttons[0], () => App() is { Change: FileChange.Deleted, Blocks.Count: 1 });
            await Click(buttons[2], () => App() is { Blocks.Count: 2 });
            Assert.AreEqual(FileChange.Deleted, App()!.Change, "The row's first block is the deletion.");
            browser.SelectedItem = App();
            browser.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            var diff = window.FindControl<DocumentSurface>("Diff")!;
            await IdleAsync(window);
            Assert.IsTrue(diff.Blocks.Count == 2);

            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            KeyInput.Send(diff, ":vs<CR>");
            await IdleAsync(window);
            Assert.IsTrue(dock.FocusedPane is { } pane && pane.StartsWith("editor-", StringComparison.Ordinal));
            var side = window.EditorSurface(dock.FocusedPane!)!;
            var buffer = (CodeBlock)side.Blocks.Single();
            KeyInput.Send(side, "A");
            KeyInput.Type(side, "!");
            KeyInput.Send(side, "<Esc>");
            Assert.IsTrue(buffer.IsDirty);
            Assert.IsTrue(App()!.IsDirty, "The file recreated at the head is a working-tree buffer, so its row is marked.");

            KeyInput.Send(side, ":w<CR>");
            await IdleAsync(window);
            Assert.IsTrue(!buffer.IsDirty && File.ReadAllText(file) == "three!\n");
            Assert.IsFalse(App()!.IsDirty);
            return true;
        }
        finally
        {
            window.Close();
            await CloseAsync(window);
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
        var service = FixtureService((_, program, args, _) => (program, args) switch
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
            ("git", ["cat-file", "-t", _]) => Task.FromResult("commit\n"),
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
        var window = new ReviewWindow(null, service, store, sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        var browser = window.FindControl<ListBox>("ReviewFiles")!;
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await OpenFixturePullRequestAsync(window, new(checkout.FullName, "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false));
            var buttons = window.FindControl<StackPanel>("IterationButtons")!.Children
                .OfType<Avalonia.Controls.Primitives.ToggleButton>().ToArray();
            await Click(buttons[0], () => App() is { Change: FileChange.Deleted, Blocks.Count: 1 });
            await Click(buttons[2], () => App() is { Blocks.Count: 2 });
            browser.SelectedItem = App();
            browser.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            var diff = window.FindControl<DocumentSurface>("Diff")!;
            await IdleAsync(window);
            Assert.IsTrue(diff.Blocks.Count == 2);

            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            KeyInput.Send(diff, ":vs<CR>");
            await IdleAsync(window);
            Assert.IsTrue(dock.FocusedPane is { } pane && pane.StartsWith("editor-", StringComparison.Ordinal));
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
            await IdleAsync(window);
            Assert.IsTrue(!buffer.IsDirty && File.ReadAllText(file) == "three!\n");
            Assert.IsFalse(App()!.IsDirty);
            return true;
        }
        finally
        {
            window.Close();
            await CloseAsync(window);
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
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "view", "42", ..]) => Task.FromResult($$"""
                {"baseRefOid":"{{Sha('a')}}","headRefOid":"{{Sha('1')}}","baseRefName":"main","headRefName":"topic",
                 "state":"OPEN","body":"","commits":[{"oid":"{{Sha('1')}}","messageHeadline":"One"}]}
                """),
            ("git", ["worktree", "list", "--porcelain", "-z"]) => Task.FromResult($"worktree {checkout.FullName}\0HEAD {Sha('1')}\0\0"),
            ("git", ["rev-parse", "HEAD"]) => Task.FromResult(Sha('1') + "\n"),
            ("git", ["cat-file", "-e", _]) => Task.FromResult(""),
            ("git", ["cat-file", "-t", _]) => Task.FromResult("commit\n"),
            ("git", ["merge-base", _, _]) => Task.FromResult(Sha('a')),
            ("git", ["diff", ..]) => Task.FromResult(Patch),
            ("git", ["status", ..]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        using var store = new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db"));
        store.Load();
        store.Save(WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review test", [])));
        var window = new ReviewWindow(null, service, store, sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        var browser = window.FindControl<ListBox>("ReviewFiles")!;
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await OpenFixturePullRequestAsync(window, new(checkout.FullName, "origin", "github.com/org/main", [], []),
                new(42, "Line break", "author", false));
            await IdleAsync(window);
            Assert.IsTrue(Row() is not null);
            browser.SelectedItem = Row();
            browser.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            var surface = window.FindControl<DocumentSurface>("Diff")!;
            await IdleAsync(window);
            Assert.IsTrue(surface.EditableFile?.File?.Path == Name);

            surface.Focus();
            KeyInput.Send(surface, "A");
            KeyInput.Type(surface, "!");
            KeyInput.Send(surface, "<Esc>");
            Assert.IsTrue(surface.EditableFile!.IsDirty);
            Assert.IsTrue(Row()!.IsDirty, "The row shows the name on one line but marks the file it names.");

            surface.Focus();
            KeyInput.Send(surface, ":w<CR>");
            await IdleAsync(window);
            Assert.IsTrue(surface.EditableFile is { IsDirty: false } && ReadShared(file) == "two!\n");
            Assert.IsFalse(Row()!.IsDirty);
            return true;
        }
        finally
        {
            window.Close();
            await CloseAsync(window);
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
        var service = FixtureService((_, program, args, _) => (program, args) switch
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
            ("git", ["cat-file", "-t", _]) => Task.FromResult("commit\n"),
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
        var window = new ReviewWindow(null, service, store, sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        var browser = window.FindControl<ListBox>("ReviewFiles")!;
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await OpenFixturePullRequestAsync(window, new(checkout.FullName, "origin", "github.com/org/main", [], []),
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
            await IdleAsync(window);
            Assert.IsTrue(surface.EditableFile?.File?.Path == Name);
            surface.Focus();
            KeyInput.Send(surface, "A");
            KeyInput.Type(surface, "!");
            KeyInput.Send(surface, "<Esc>");
            Assert.IsTrue(surface.EditableFile!.IsDirty);
            Assert.IsTrue(Row()!.IsDirty, "The All files row marks the file its one-line name stands for.");

            surface.Focus();
            KeyInput.Send(surface, ":w<CR>");
            await IdleAsync(window);
            Assert.IsTrue(surface.EditableFile is { IsDirty: false } && ReadShared(file) == "two!\n");
            Assert.IsFalse(Row()!.IsDirty);
            return true;
        }
        finally
        {
            window.Close();
            await CloseAsync(window);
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
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "view", "42", ..]) => Task.FromResult($$"""
                {"baseRefOid":"{{Sha('a')}}","headRefOid":"{{Sha('1')}}","baseRefName":"main","headRefName":"topic",
                 "state":"OPEN","body":"","commits":[{"oid":"{{Sha('1')}}","messageHeadline":"Rename"}]}
                """),
            ("git", ["worktree", "list", "--porcelain", "-z"]) => Task.FromResult($"worktree {checkout.FullName}\0HEAD {Sha('1')}\0\0"),
            ("git", ["rev-parse", "HEAD"]) => Task.FromResult(Sha('1') + "\n"),
            ("git", ["cat-file", "-e", _]) => Task.FromResult(""),
            ("git", ["cat-file", "-t", _]) => Task.FromResult("commit\n"),
            ("git", ["merge-base", _, _]) => Task.FromResult(Sha('a')),
            ("git", ["diff", ..]) => Task.FromResult(Patch),
            ("git", ["status", ..]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        using var store = new WorkspaceCatalogStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db"));
        store.Load();
        store.Save(WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review test", [])));
        var window = new ReviewWindow(null, service, store, sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        var browser = window.FindControl<ListBox>("ReviewFiles")!;
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await OpenFixturePullRequestAsync(window, new(checkout.FullName, "origin", "github.com/org/main", [], []),
                new(42, "Rename", "author", false));
            await IdleAsync(window);
            Assert.IsTrue(Row() is { Change: FileChange.Renamed });
            browser.SelectedItem = Row();
            browser.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            var diff = window.FindControl<DocumentSurface>("Diff")!;
            await IdleAsync(window);
            Assert.IsTrue(diff.Blocks.Count == 1);

            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            KeyInput.Send(diff, ":vs<CR>");
            await IdleAsync(window);
            Assert.IsTrue(dock.FocusedPane is { } pane && pane.StartsWith("editor-", StringComparison.Ordinal));
            var side = window.EditorSurface(dock.FocusedPane!)!;
            var buffer = (CodeBlock)side.Blocks.Single();
            KeyInput.Send(side, "A");
            KeyInput.Type(side, "!");
            KeyInput.Send(side, "<Esc>");
            Assert.IsTrue(buffer.IsDirty);
            Assert.IsTrue(Row()!.IsDirty, "A rename's diff has no +++ header, but its row still names the edited file.");

            KeyInput.Send(side, ":w<CR>");
            await IdleAsync(window);
            Assert.IsTrue(!buffer.IsDirty && File.ReadAllText(file) == "same!\n");
            Assert.IsFalse(Row()!.IsDirty);
            return true;
        }
        finally
        {
            window.Close();
            await CloseAsync(window);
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
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "view", "42", ..]) => Task.FromResult($$"""
                {"baseRefOid":"{{Sha('a')}}","headRefOid":"{{Sha('1')}}","baseRefName":"main","headRefName":"topic",
                 "state":"OPEN","body":"","commits":[{"oid":"{{Sha('1')}}","messageHeadline":"Rename"}]}
                """),
            ("git", ["worktree", "list", "--porcelain", "-z"]) => Task.FromResult($"worktree {checkout.FullName}\0HEAD {Sha('1')}\0\0"),
            ("git", ["rev-parse", "HEAD"]) => Task.FromResult(Sha('1') + "\n"),
            ("git", ["cat-file", "-e", _]) => Task.FromResult(""),
            ("git", ["cat-file", "-t", _]) => Task.FromResult("commit\n"),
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
        var window = new ReviewWindow(null, service, store, sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        var browser = window.FindControl<ListBox>("ReviewFiles")!;
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await OpenFixturePullRequestAsync(window, new(checkout.FullName, "origin", "github.com/org/main", [], []),
                new(42, "Rename", "author", false));
            await IdleAsync(window);
            Assert.IsTrue(Row() is { Change: FileChange.Renamed });
            var allFiles = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AllFilesToggle")!;
            await Click(allFiles, () => browser.Items.Cast<ReviewBrowserItem>().Any(item => item.Path == "readme.md"));
            Assert.AreEqual(1, Row()?.Blocks.Count, "All files keeps the rename's diff on its row.");

            browser.SelectedItem = Row();
            browser.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            var diff = window.FindControl<DocumentSurface>("Diff")!;
            await IdleAsync(window);
            Assert.IsTrue(diff.Blocks.Count == 1);

            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            KeyInput.Send(diff, ":vs<CR>");
            await IdleAsync(window);
            Assert.IsTrue(dock.FocusedPane is { } pane && pane.StartsWith("editor-", StringComparison.Ordinal));
            var side = window.EditorSurface(dock.FocusedPane!)!;
            var buffer = (CodeBlock)side.Blocks.Single();
            KeyInput.Send(side, "A");
            KeyInput.Type(side, "!");
            KeyInput.Send(side, "<Esc>");
            Assert.IsTrue(buffer.IsDirty);
            Assert.IsTrue(Row()!.IsDirty, "The row marks the renamed file its one-line name stands for.");

            KeyInput.Send(side, ":w<CR>");
            await IdleAsync(window);
            Assert.IsTrue(!buffer.IsDirty && ReadShared(file) == "same!\n");
            Assert.IsFalse(Row()!.IsDirty);
            return true;
        }
        finally
        {
            window.Close();
            await CloseAsync(window);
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
        var service = FixtureService((_, program, args, _) => (program, args) switch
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
        var window = new ReviewWindow(null, service, store, sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        var browser = window.FindControl<ListBox>("ReviewFiles")!;
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await OpenFixturePullRequestAsync(window, new("checkout", "origin", "github.com/org/main", [], []),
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
            await IdleAsync(window);
            Assert.IsTrue(App()?.Blocks.Any(block => block.Lines.Any(line => line.Right == "three" && line.Left == "two")) == true);
            Assert.IsFalse(buttons[0].IsChecked);
            Assert.IsFalse(buttons[1].IsChecked);
            Assert.IsTrue(buttons[2].IsChecked);

            await Click(all, () => ReferenceEquals(whole, App()));
            await Click(buttons[2], () => Files().Contains("other.txt"));
            window.UpdateLayout();
            var point = buttons[1].TranslatePoint(new Point(buttons[1].Bounds.Width / 2, buttons[1].Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left, RawInputModifiers.Shift);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.Shift);
            await IdleAsync(window);
            Assert.IsTrue(buttons[1].IsChecked == true && buttons[2].IsChecked == true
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
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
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
        var workspace = new ReviewWorkspace("checkout", "origin", "github.com/org/main", [], []);
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Review test", [])));
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time);
        var browser = window.FindControl<ListBox>("ReviewFiles")!;
        var count = window.FindControl<TextBlock>("ViewedCount")!;
        window.Show();
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<Grid>("WorkspacePage")!.IsVisible);
            await OpenFixturePullRequestAsync(window, workspace, new(42, "Iterate", "author", false));
            await IdleAsync(window);
            Assert.IsTrue(count.Text == "✓ 0/2");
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
            await CloseAsync(window);
        }

        head = '3';
        window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time);
        browser = window.FindControl<ListBox>("ReviewFiles")!;
        count = window.FindControl<TextBlock>("ViewedCount")!;
        window.Show();
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<Grid>("WorkspacePage")!.IsVisible);
            await OpenFixturePullRequestAsync(window, workspace, new(42, "Iterate", "author", false));
            await IdleAsync(window);
            Assert.IsTrue(count.Text == "✓ 1/2");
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

    /// <summary>A pull request whose head can move, for tests of how iterations survive refreshes.</summary>
    private sealed class MovingPullRequest
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _comments = new();
        private int _diffs;
        private int _localDiffs;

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

        /// <summary>A local checkout of the pull request at its head, with uncommitted changes while <see cref="Dirty"/>.</summary>
        public string? Worktree { get; init; }
        public bool Dirty { get; set; }
        public string TrackedFiles { get; set; } = "";
        public string LocalPath { get; set; } = "local.txt";
        public string StatusPath { get; set; } = "app.txt";
        public string? LocalChange { get; set; }

        /// <summary>When set, the next whole-pull-request diff waits for it.</summary>
        public TaskCompletionSource? Gate { get; set; }
        public int Diffs => Volatile.Read(ref _diffs);
        public int LocalDiffs => Volatile.Read(ref _localDiffs);

        /// <summary>When set, the next details request signals <see cref="DetailsWaiting"/> and waits for it.</summary>
        public TaskCompletionSource? DetailsGate { get; set; }
        public TaskCompletionSource DetailsWaiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _threadLoads;
        public int ThreadLoads => Volatile.Read(ref _threadLoads);
        private readonly System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource> _held = [];
        private readonly System.Collections.Concurrent.ConcurrentQueue<(TaskCompletionSource Waiting, TaskCompletionSource Release, Exception? Error)> _pullRequestListGates = [];
        private readonly System.Collections.Concurrent.ConcurrentQueue<(TaskCompletionSource Waiting, TaskCompletionSource Release, Exception? Error)> _pullRequestDiffGates = [];
        private readonly System.Collections.Concurrent.ConcurrentQueue<(TaskCompletionSource Waiting, TaskCompletionSource Release)> _highlightGates = [];
        private readonly System.Collections.Concurrent.ConcurrentQueue<(TaskCompletionSource Waiting, TaskCompletionSource Release, Exception? Error)> _iterationGates = [];

        /// <summary>Whether a gate is set or a request is waiting on one, so the window can't finish its work yet.</summary>
        public bool Holding => Gate is not null || DetailsGate is not null || _held.Any(gate => !gate.Task.IsCompleted);

        public ReviewService Service() => FixtureService((_, program, args, _) => Run(program, args));

        public void HoldNextHighlight(TaskCompletionSource waiting, TaskCompletionSource release) =>
            _highlightGates.Enqueue((waiting, release));

        public void HoldNextPullRequestList(TaskCompletionSource waiting, TaskCompletionSource release, Exception? error = null) =>
            _pullRequestListGates.Enqueue((waiting, release, error));

        public void HoldNextPullRequestDiff(TaskCompletionSource waiting, TaskCompletionSource release, Exception? error = null) =>
            _pullRequestDiffGates.Enqueue((waiting, release, error));

        public void HoldNextIterationDiff(TaskCompletionSource waiting, TaskCompletionSource release, Exception? error = null) =>
            _iterationGates.Enqueue((waiting, release, error));

        private async Task<string> Run(string program, IReadOnlyList<string> args)
        {
            static string Sha(char c) => new(c, 40);
            static string Patch(string path, string @new) =>
                $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1 +1 @@\n-x\n+{@new}\n";
            if (program == "git" && args.FirstOrDefault() == "diff"
                && args.Any(arg => arg.Contains("...", StringComparison.Ordinal))
                && _iterationGates.TryDequeue(out var iterationGate))
            {
                iterationGate.Waiting.TrySetResult();
                await iterationGate.Release.Task;
                if (iterationGate.Error is { } iterationError)
                    throw iterationError;
                return Patch("app.txt", "iteration");
            }

            if (program == "tree-sitter" && _highlightGates.TryDequeue(out var highlightGate))
            {
                highlightGate.Waiting.TrySetResult();
                await highlightGate.Release.Task;
                return "";
            }

            if (program == "tree-sitter")
                return "";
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
                    case ["rev-parse", "--absolute-git-dir"]:
                        return Path.Combine(Worktree, ".git") + "\n";
                    case ["cat-file", "-e", _]:
                        return "";
                    case ["cat-file", "-t", _]:
                        return "commit\n";
                    case ["merge-base", _, _]:
                        return Sha('a');
                    case ["status", ..]:
                        return Dirty ? $" M {StatusPath}\0" : "";
                    case ["ls-files", ..]:
                        return TrackedFiles;
                    case ["diff", ..]:
                        Interlocked.Increment(ref _localDiffs);
                        var shas = args.Where(arg => arg.Length == 40).ToArray();
                        return args.FirstOrDefault(arg => arg.Contains("...", StringComparison.Ordinal)) is { } range
                            ? Patch($"{range[0]}{range[^1]}.txt", "y")
                            : Patch(shas.Length == 2 ? "app.txt" : LocalPath, LocalChange ?? $"{Head}");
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
                        // Enqueue first, so Holding never misses a gate a request is about to wait on.
                        _held.Enqueue(detailsGate);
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
                    if (_pullRequestDiffGates.TryDequeue(out var diffGate))
                    {
                        _held.Enqueue(diffGate.Release);
                        diffGate.Waiting.TrySetResult();
                        await diffGate.Release.Task;
                        if (diffGate.Error is { } diffError)
                            throw diffError;
                        return Patch("app.txt", $"{Head}");
                    }

                    if (Gate is { } gate)
                    {
                        _held.Enqueue(gate);
                        Gate = null;
                        await gate.Task;
                    }

                    return Patch("app.txt", $"{Head}");
                case ("gh", ["api", "--hostname", "github.com", "-H", "Accept: application/vnd.github.diff", var url]):
                    return Patch($"{url[url.LastIndexOf('/') + 1]}{url[^1]}.txt", "y");
                case ("gh", ["api", "--hostname", "github.com", "user", "--jq", ".login"]):
                    return "viewer\n";
                case ("gh", ["pr", "list", ..]) when ListedHead is { } listed:
                    if (_pullRequestListGates.TryDequeue(out var listGate))
                    {
                        listGate.Waiting.TrySetResult();
                        await listGate.Release.Task;
                        if (listGate.Error is { } listError)
                            throw listError;
                    }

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
            await IdleAsync(window);
            Assert.IsTrue(IterationButtons(window).Length == 3 && window.FindControl<Border>("IterationBar")!.IsEnabled);
            await Click(IterationButtons(window)[0], () => Files(window).Contains("a1.txt"));
            await Click(IterationButtons(window)[2], () => Files(window).Contains("23.txt"));
            CollectionAssert.AreEqual(new[] { true, false, true }, Checked(window));
        }

        /// <summary>Posts an overview comment, which reloads the details, and waits for the overview to show it.</summary>
        public async Task CommentAsync(ReviewWindow window, string text)
        {
            StackPanel Overview() => window.FindControl<ReviewOverviewView>("ReviewOverview")!.FindControl<StackPanel>("TimelineItems")!;
            // A composer stays read-only until its previous post's refresh finishes, and ignores posts until then.
            // A reload an earlier post started may still be waiting on a gate the test holds.
            var waiting = _held.Any(gate => !gate.Task.IsCompleted);
            (await (waiting ? FindWhileHeld<DraftEditor>(Overview(), Composer) : Find<DraftEditor>(Overview(), Composer))).Text = text;
            DocumentSurfaceTests.Click(await (waiting ? FindButtonWhileHeld(Overview(), "Comment") : FindButton(Overview(), "Comment")));
            if (Holding)
            {
                // The reload the post starts is held, so only the post itself can finish.
                await WaitFor(Posted, window);
                return;
            }

            await IdleAsync(window);
            Assert.IsTrue(Posted());

            static bool Composer(DraftEditor box) => box.Placeholder == "Leave a comment (Markdown)" && !box.IsReadOnly;

            bool Posted() => Overview().GetVisualDescendants().OfType<SelectableTextBlock>().Any(block => block.Inlines?.Text == text)
                && Overview().GetVisualDescendants().OfType<DraftEditor>()
                    .Any(box => box.Placeholder == "Leave a comment (Markdown)" && !box.IsReadOnly);
        }

        /// <summary>Waits for the files of iterations 1 and 3 after a push of iteration 4, with only 4 marked new.</summary>
        public static async Task AssertKeptAfterPushAsync(ReviewWindow window)
        {
            await IdleAsync(window);
            Assert.IsTrue(IterationButtons(window).Length == 4 && window.FindControl<Border>("IterationBar")!.IsEnabled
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
        var window = new ReviewWindow(null, pullRequest.Service(), store, sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await OpenFixturePullRequestAsync(window, new("checkout", "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false));
            await MovingPullRequest.SelectFirstAndThirdAsync(window);

            await pullRequest.CommentAsync(window, "No push");
            Assert.AreEqual(1, pullRequest.Diffs, "Without a push the files aren't reloaded.");
            CollectionAssert.AreEqual(new[] { true, false, true }, MovingPullRequest.Checked(window));
            CollectionAssert.AreEqual(new[] { "Overview", "23.txt", "a1.txt" }, MovingPullRequest.Files(window));

            pullRequest.Head = '4';
            await pullRequest.CommentAsync(window, "Pushed");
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
        var window = new ReviewWindow(null, pullRequest.Service(), store, sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        var all = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AllIterationsToggle")!;
        var since = window.FindControl<Button>("SinceReviewButton")!;
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await OpenFixturePullRequestAsync(window, new("checkout", "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false));
            await MovingPullRequest.SelectFirstAndThirdAsync(window);

            // Commit 3 is replaced by 4: the selection keeps commit 1, and the replacement still needs review.
            pullRequest.History = "124";
            await pullRequest.CommentAsync(window, "Replaced the last commit");
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<Border>("IterationBar")!.IsEnabled
                && MovingPullRequest.Files(window).SequenceEqual(["Overview", "a1.txt"]));
            CollectionAssert.AreEqual(new[] { true, false, false }, MovingPullRequest.Checked(window));
            CollectionAssert.AreEqual(new[] { false, false, true }, MovingPullRequest.IterationButtons(window)
                .Select(button => button.Classes.Contains("newIteration")).ToArray());
            Assert.IsTrue(since.IsEnabled);
            since.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.IsTrue(MovingPullRequest.Files(window).SequenceEqual(["Overview", "24.txt"]));
            CollectionAssert.AreEqual(new[] { false, false, true }, MovingPullRequest.Checked(window));

            // Commit 4 moves to the front and its old neighbours are gone.
            pullRequest.History = "43";
            await pullRequest.CommentAsync(window, "Reordered");
            await IdleAsync(window);
            Assert.IsTrue(MovingPullRequest.IterationButtons(window).Length == 2
                && window.FindControl<Border>("IterationBar")!.IsEnabled
                && MovingPullRequest.Files(window).SequenceEqual(["Overview", "a4.txt"]));
            CollectionAssert.AreEqual(new[] { true, false }, MovingPullRequest.Checked(window));
            Assert.IsFalse(since.IsEnabled, "The reviewed commit is no longer in the history.");

            // No selected commit survives, so the whole pull request is shown.
            pullRequest.History = "56";
            await pullRequest.CommentAsync(window, "Rewrote everything");
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<Border>("IterationBar")!.IsEnabled && all.IsChecked == true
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
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "main", checkout, GitHubId: 101));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]))
            .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Other", []));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            await IdleAsync(window);
            Assert.IsTrue(title.Text == "Main" && requests.Items.OfType<PullRequest>().Any() && rail.IsEnabled);
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", "github.com/org/main", [], []),
                requests.Items.OfType<PullRequest>().Single());
            await MovingPullRequest.SelectFirstAndThirdAsync(window);

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pullRequest.Gate = gate;
            pullRequest.Head = '4';
            await pullRequest.CommentAsync(window, "Pushed");
            await WaitFor(() => pullRequest.Diffs == 2, window);

            rail.SelectedIndex = 1;
            await WaitFor(() => title.Text == "Other", window);
            gate.SetResult();
            rail.SelectedIndex = 0;
            await IdleAsync(window);
            Assert.IsTrue(title.Text == "Main");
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
        var window = new ReviewWindow(null, pullRequest.Service(), store, sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        var all = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AllIterationsToggle")!;
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<TextBlock>("WorkspaceTitle")!.Text == "Review test");
            await OpenFixturePullRequestAsync(window, new(checkout.FullName, "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false));
            await IdleAsync(window);
            Assert.IsTrue(MovingPullRequest.IterationButtons(window) is [_, _, { Name: "UncommittedIteration" }]
                && window.FindControl<Border>("IterationBar")!.IsEnabled);
            await Click(MovingPullRequest.IterationButtons(window)[2], () => MovingPullRequest.Files(window).Contains("local.txt"));

            pullRequest.Head = '3';
            pullRequest.Dirty = false;
            await pullRequest.CommentAsync(window, "Pushed and committed");
            await IdleAsync(window);
            Assert.IsTrue(MovingPullRequest.IterationButtons(window).Select(button => button.Content).SequenceEqual(["1", "2", "3"])
                && window.FindControl<Border>("IterationBar")!.IsEnabled && all.IsChecked == true
                && MovingPullRequest.Files(window).Contains("app.txt"));

            var first = MovingPullRequest.IterationButtons(window)[0];
            window.UpdateLayout();
            var point = first.TranslatePoint(new Point(first.Bounds.Width / 2, first.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left, RawInputModifiers.Shift);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.Shift);
            await IdleAsync(window);
            Assert.IsTrue(all.IsChecked == false && MovingPullRequest.Files(window).Contains("a1.txt"));
            CollectionAssert.AreEqual(new[] { true, false, false }, MovingPullRequest.Checked(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
            checkout.Delete(recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CachedListingsShowWhileTheyRefresh() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, docs) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "docs", GitHubId: 102));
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
            cache.Save(null, new ReviewWorkspace(Path.GetTempPath(), "", "github.com/org/docs",
                [new(5, "Cached guide", "octocat", false) { Repository = "github.com/org/docs" }], [], HasCheckout: false)
                { RepositoryIdentity = "github.com/102" },
                Time.GetUtcNow().AddHours(-3));
            cache.SaveDetails("github.com/102", [new(3, "Old fix", "monalisa", false, "MERGED")], []);
        }

        var online = false;
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "list", ..]) when online => Task.FromResult("""[{"number":6,"title":"Fresh guide","author":{"login":"hubot"},"isDraft":false}]"""),
            ("gh", ["issue", "list", ..]) when online => Task.FromResult("[]"),
            ("gh", ["pr", "view", "3", ..]) when online => Task.FromResult(
                """{"number":3,"title":"Old fix, renamed","author":{"login":"monalisa"},"isDraft":false,"state":"MERGED"}"""),
            _ => Task.FromException<string>(new CommandException("offline")),
        });

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time);
        var requests = window.FindControl<ListBox>("ItemTabs")!;
        var status = window.FindControl<TextBlock>("Status")!;
        try
        {
            window.Show();
            await IdleAsync(window);
            Assert.IsTrue(status.Text?.StartsWith("Couldn't refresh", StringComparison.Ordinal) == true
                && requests.Items.OfType<PullRequest>().First().Title == "Old fix");
            CollectionAssert.AreEqual(new[] { "Old fix" },
                requests.Items.OfType<PullRequest>().Select(request => request.Title).ToArray(),
                "Only saved items belong in the sidebar, even when discovery results are cached.");
            StringAssert.EndsWith(requests.Items.OfType<PullRequest>().First().Summary, "· Merged");
            StringAssert.Contains(status.Text, "offline. Showing the lists from 3 hours ago.");
        }
        finally
        {
            await CloseAsync(window);
        }

        online = true;
        window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time);
        requests = window.FindControl<ListBox>("ItemTabs")!;
        try
        {
            window.Show();
            await IdleAsync(window);
            Assert.IsTrue(requests.Items.OfType<PullRequest>().FirstOrDefault()?.Title == "Old fix, renamed"
                && window.FindControl<TextBlock>("Status")!.Text?.StartsWith("1 open pull request", StringComparison.Ordinal) == true);
            Assert.AreEqual(1, requests.Items.OfType<PullRequest>().Count());
        }
        finally
        {
            await CloseAsync(window);
        }

        using var refreshed = new MetadataCacheStore(cachePath);
        Assert.AreEqual("Fresh guide", refreshed.Load(null, "github.com/102")!.Workspace.PullRequests.Single().Title);
        Assert.AreEqual("Old fix, renamed", refreshed.LoadPullRequestDetails("github.com/102", [3, 4])[3].Title);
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
        var (seed, docs) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "docs", GitHubId: 102));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Docs",
            [WorkspaceItem.ForRepository(docs.Id), WorkspaceItem.ForPullRequest(docs.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        using (var state = new ReviewStateStore(statePath))
        {
            state.SetSeenHead(FixtureIdentity(repository), 42, oldHead);
            state.SetSeenHead(FixtureIdentity(repository), 43, oldHead);
        }

        var refreshWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var issues = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var visitWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visit = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var list = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshedList = $$"""[{"number":42,"title":"Refreshed title","headRefOid":"{{newHead}}"}]""";
        var details = $$"""{"baseRefOid":"{{oldHead}}","headRefOid":"{{visitHead}}","state":"OPEN","body":""}""";
        var service = FixtureService((_, program, args, token) => (program, args) switch
        {
            ("gh", ["pr", "list", ..]) when scenario == "stale list" => Hold(refreshWaiting, list, token),
            ("gh", ["pr", "list", ..]) when scenario != "offline" => Task.FromResult(refreshedList),
            ("gh", ["issue", "list", ..]) when scenario == "stale list" => Task.FromResult("[]"),
            ("gh", ["issue", "list", ..]) when scenario != "offline" => Hold(refreshWaiting, issues, token),
            ("gh", ["pr", "view", "42", .., "--json", var fields]) when fields.StartsWith("id,baseRefOid,", StringComparison.Ordinal) =>
                scenario == "late visit" ? Hold(visitWaiting, visit, token) : Task.FromResult(details),
            ("gh", ["pr", "diff", "42", ..]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException("offline")),
        });
        var listingService = FixtureService((_, program, args, _) => (program, args) switch
        {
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
            cache.Save(null, new(Path.GetTempPath(), "", repository, requests, [], HasCheckout: false)
                { RepositoryIdentity = FixtureIdentity(repository) }, DateTimeOffset.UtcNow);
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        var sidebar = window.FindControl<ListBox>("ItemTabs")!;
        window.Show();
        try
        {
            // The pinned PR shows as loading until the cache is read, so wait for the cached listing itself.
            await Expect(() => sidebar.Items.OfType<PullRequest>().SingleOrDefault()?.Title == "Revise the guide"
                && sidebar.ContainerFromIndex(0) is not null);
            Assert.IsTrue(VisibleMark(), "The pinned PR marks the cached head before any successful refresh.");

            var palette = window.FindControl<Palette.GoToPalette>("GoTo")!;
            var row = sidebar.ContainerFromIndex(0)!;
            row.Focus();
            KeyInput.Send(row, "\\po");
            await WaitFor(() => palette.Results.Items.OfType<Palette.GoToItem>().Count() == 3, window);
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

            await Expect(() => sidebar.Items.OfType<PullRequest>().SingleOrDefault() is { HasNewPushes: false }
                && sidebar.ContainerFromIndex(0) is not null);
            Assert.IsFalse(VisibleMark(), "Visiting clears the mark even when the cached listing is behind the visit.");

            if (scenario == "stale list")
            {
                // The PR list request started before the visit, so its older head must not restore the mark.
                list.SetResult(refreshedList);
                await IdleAsync(window);
                Assert.IsTrue(sidebar.Items.OfType<PullRequest>().SingleOrDefault()?.Title == "Refreshed title"
                    && sidebar.ContainerFromIndex(0) is not null);
                Assert.IsFalse(VisibleMark(), "A list response that started before the visit must not restore the mark.");
            }

            if (scenario == "late refresh")
            {
                // The PR list has already returned, but the issues list holds the combined refresh open.
                await ReleaseRefreshAsync();
                Assert.IsFalse(VisibleMark(), "A late refresh must not restore the superseded mark.");
                await IdleAsync(window);
                using (var stateAfterFirstVisit = new ReviewStateStore(statePath))
                    Assert.IsTrue(stateAfterFirstVisit.Load(FixtureIdentity(repository), 42).SeenHead == visitHead);

                expectedHead = new string('d', 40);
                details = $$"""{"baseRefOid":"{{oldHead}}","headRefOid":"{{expectedHead}}","state":"OPEN","body":""}""";
                sidebar.SelectedIndex = 0;
                KeyInput.Send(sidebar, "<CR>");
            }

            using var persisted = new ReviewStateStore(statePath);
            await IdleAsync(window);
            Assert.IsTrue(persisted.Load(FixtureIdentity(repository), 42).SeenHead == expectedHead);
        }
        finally
        {
            await CloseAsync(window);
        }

        using var refreshed = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db"));
        Assert.AreEqual(expectedHead, refreshed.Load(null, FixtureIdentity(repository))!.Workspace.PullRequests.Single(pr => pr.Number == 42).HeadCommit,
            "Restarting offline must not restore the superseded mark.");
        return true;

        async Task ReleaseRefreshAsync()
        {
            issues.SetResult("[]");
            await Expect(() => sidebar.Items.OfType<PullRequest>().SingleOrDefault()?.Title == "Refreshed title"
                && sidebar.ContainerFromIndex(0) is not null);
        }

        // Whether a request the scenario holds is still unanswered, so the window can't finish its work yet.
        bool Held() => scenario switch
        {
            "stale list" => !list.Task.IsCompleted,
            "late refresh" => !issues.Task.IsCompleted,
            "late visit" => !issues.Task.IsCompleted || !visit.Task.IsCompleted,
            _ => false,
        };

        async Task Expect(Func<bool> done, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(done))] string condition = "")
        {
            if (Held())
            {
                await WaitFor(done, window, condition: condition);
                return;
            }

            await IdleAsync(window);
            Assert.IsTrue(done(), condition);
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
        var (seed, docs) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "docs", GitHubId: 102));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Docs",
                [WorkspaceItem.ForRepository(docs.Id), WorkspaceItem.ForPullRequest(docs.Id, 42)]))
            .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Other", []));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        using (var state = new ReviewStateStore(statePath))
            state.SetSeenHead(FixtureIdentity(repository), 42, oldHead);

        var listHead = oldHead;
        var listsOnline = true;
        var details = $$"""{"baseRefOid":"{{oldHead}}","headRefOid":"{{visitHead}}","state":"OPEN","body":""}""";
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "list", ..]) when listsOnline =>
                Task.FromResult($$"""[{"number":42,"title":"Revise the guide","headRefOid":"{{listHead}}"}]"""),
            ("gh", ["issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["pr", "view", "42", .., "--json", var fields]) when fields.StartsWith("id,baseRefOid,", StringComparison.Ordinal) =>
                Task.FromResult(details),
            ("gh", ["pr", "diff", "42", ..]) => Task.FromResult(""),
            _ => Task.FromException<string>(new CommandException("offline")),
        });

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        var sidebar = window.FindControl<ListBox>("ItemTabs")!;
        var rail = window.FindControl<ListBox>("WorkspaceRail")!;
        window.Show();
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(sidebar.Items.OfType<PullRequest>().SingleOrDefault()?.HeadCommit == oldHead
                && sidebar.ContainerFromIndex(0) is not null);
            Assert.IsFalse(VisibleMark());

            sidebar.SelectedIndex = 0;
            KeyInput.Send(sidebar, "<CR>");
            await IdleAsync(window);
            using (var persisted = new ReviewStateStore(statePath))
                Assert.IsTrue(persisted.Load(FixtureIdentity(repository), 42).SeenHead == visitHead);

            listHead = newHead;
            await RefreshAsync(() => sidebar.Items.OfType<PullRequest>().SingleOrDefault()?.HeadCommit == newHead);
            Assert.IsTrue(VisibleMark(), "A push after the visit is marked.");

            listsOnline = false;
            rail.SelectedIndex = 1;
            await IdleAsync(window);
            Assert.IsTrue(!sidebar.Items.OfType<PullRequest>().Any());
            rail.SelectedIndex = 0;
            await IdleAsync(window);
            Assert.IsTrue(sidebar.Items.OfType<PullRequest>().SingleOrDefault() is not null && sidebar.ContainerFromIndex(0) is not null);
            Assert.AreEqual(newHead, sidebar.Items.OfType<PullRequest>().Single().HeadCommit);
            Assert.IsTrue(VisibleMark(), "Reloading the cached listing keeps the push made after the visit.");

            // Only the issues refresh succeeds, so the cached pull requests are saved again.
            DateTimeOffset Fetched()
            {
                using var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db"));
                return cache.Load(null, FixtureIdentity(repository))!.FetchedAt;
            }

            var before = Fetched();
            Time.Advance(TimeSpan.FromSeconds(1));
            await RefreshAsync(() => Fetched() > before);
            Assert.IsTrue(VisibleMark());
        }
        finally
        {
            await CloseAsync(window);
        }

        using var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db"));
        Assert.AreEqual(newHead, cache.Load(null, FixtureIdentity(repository))!.Workspace.PullRequests.Single().HeadCommit,
            "A later refresh must not save the visit's older head over the newer one.");
        return true;

        async Task RefreshAsync(Func<bool> done)
        {
            window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.IsTrue(done() && sidebar.ContainerFromIndex(0) is not null);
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
        var (seed, docs) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "docs", GitHubId: 102));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Docs",
            [WorkspaceItem.ForRepository(docs.Id), WorkspaceItem.ForPullRequest(docs.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        using (var state = new ReviewStateStore(statePath))
            state.SetSeenHead(FixtureIdentity(repository), 42, oldHead);

        using (var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db")))
            cache.Save(null, new(Path.GetTempPath(), "", repository,
                [new PullRequest(42, "Cached title", "dev", false) { Repository = repository, HeadCommit = oldHead }], [],
                HasCheckout: false) { RepositoryIdentity = FixtureIdentity(repository) }, DateTimeOffset.UtcNow);

        var listHead = scenario == "startup refresh" ? startupHead : oldHead;
        var listTitle = "Startup title";
        var issueCalls = 0;
        var startupWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startupIssues = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var visitWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visit = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var details = $$"""{"baseRefOid":"{{oldHead}}","headRefOid":"{{visitHead}}","state":"OPEN","body":""}""";
        var service = FixtureService((_, program, args, token) => (program, args) switch
        {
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

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        var sidebar = window.FindControl<ListBox>("ItemTabs")!;
        window.Show();
        try
        {
            if (scenario == "startup refresh")
            {
                await startupWaiting.Task.WaitAsync(TestContext.CancellationToken);
                await WaitFor(() => Listed()?.Title == "Cached title" && sidebar.ContainerFromIndex(0) is not null, window);
            }
            else
            {
                await IdleAsync(window);
                Assert.IsTrue(Listed()?.Title == "Startup title" && sidebar.ContainerFromIndex(0) is not null);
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
            await Expect(() => Listed()?.HeadCommit == newHead && sidebar.ContainerFromIndex(0) is not null);
            await Expect(() => CachedHead() == newHead);
            Assert.IsTrue(VisibleMark());

            if (scenario == "startup refresh")
            {
                startupIssues.SetResult("[]");
                await IdleAsync(window);
                Assert.IsTrue(Listed()?.Title == "Manual title" && sidebar.ContainerFromIndex(0) is not null);
            }
            else
            {
                visit.SetResult(details);
                await SeenHeadIs(visitHead);
            }

            await IdleAsync(window);
            Assert.IsTrue(window.IsVisible && sidebar.ContainerFromIndex(0) is not null);
            Assert.AreEqual(newHead, Listed()?.HeadCommit, "An older response must not replace the newer listed head.");
            Assert.IsTrue(VisibleMark(), "The push listed after the visit stays marked.");
        }
        finally
        {
            await CloseAsync(window);
        }

        Assert.AreEqual(newHead, CachedHead(), "Restarting offline must keep the push listed after the visit.");
        return true;

        PullRequest? Listed() => sidebar.Items.OfType<PullRequest>().SingleOrDefault();

        string? CachedHead()
        {
            using var cache = new MetadataCacheStore(Path.ChangeExtension(database, ".cache.db"));
            return cache.Load(null, FixtureIdentity(repository))?.Workspace.PullRequests.SingleOrDefault()?.HeadCommit;
        }

        async Task SeenHeadIs(string head)
        {
            using var persisted = new ReviewStateStore(statePath);
            await Expect(() => persisted.Load(FixtureIdentity(repository), 42).SeenHead == head);
        }

        // Whether a request the scenario holds is still unanswered, so the window can't finish its work yet.
        bool Held() => scenario == "startup refresh" ? !startupIssues.Task.IsCompleted : !visit.Task.IsCompleted;

        async Task Expect(Func<bool> done, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(done))] string condition = "")
        {
            if (Held())
            {
                await WaitFor(done, window, condition: condition);
                return;
            }

            await IdleAsync(window);
            Assert.IsTrue(done(), condition);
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
        var (seed, docs) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "docs", GitHubId: 102));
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
                cache.Save(null, new ReviewWorkspace(Path.GetTempPath(), "", repository,
                    [new(5, "Cached guide", "octocat", false) { Repository = repository }], [], HasCheckout: false)
                    { RepositoryIdentity = FixtureIdentity(repository) },
                    Time.GetUtcNow().AddHours(-3));
                cache.SaveDetails(FixtureIdentity(repository),
                    [new(3, "Pinned fix", "monalisa", false, "MERGED"), new(4, "Unpinned", "monalisa", false)], []);
            }
        }

        var service = FixtureService((_, _, _, _) => Task.FromException<string>(new CommandException("offline")));
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time);
        try
        {
            window.Show();
            await IdleAsync(window);
            using (var cache = new MetadataCacheStore(cachePath))
                Assert.IsNull(cache.Load(null, FixtureIdentity(removed)));
        }
        finally
        {
            await CloseAsync(window);
        }

        using var pruned = new MetadataCacheStore(cachePath);
        Assert.AreEqual(5, pruned.Load(null, FixtureIdentity(retained))!.Workspace.PullRequests.Single().Number);
        CollectionAssert.AreEqual(new[] { 3 }, pruned.LoadPullRequestDetails(FixtureIdentity(retained), [3, 4]).Keys.ToArray());
        Assert.IsEmpty(pruned.LoadPullRequestDetails(FixtureIdentity(removed), [3, 4]));
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task MovingTheOpenPullRequestRecordsTheVisit() => s_session.Dispatch(async Task<bool> () =>
    {
        var checkout = Path.Combine(Path.GetTempPath(), "moved-visit");
        var pullRequest = new MovingPullRequest { Checkout = checkout, ListedHead = '3' };
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "main", checkout, GitHubId: 101));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            await IdleAsync(window);
            Assert.IsTrue(requests.Items.OfType<PullRequest>().Any() && requests.ContainerFromIndex(0) is not null);
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", "github.com/org/main", [], []),
                requests.Items.OfType<PullRequest>().Single());
            using var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
            await IdleAsync(window);
            Assert.IsTrue(state.Load("github.com/101", 42).SeenHead == new string('3', 40));

            // Posting reloads the open pull request, which moves it to the new push.
            pullRequest.Head = '4';
            pullRequest.ListedHead = '4';
            await pullRequest.CommentAsync(window, "Pushed");
            await IdleAsync(window);
            Assert.IsTrue(state.Load("github.com/101", 42).SeenHead == new string('4', 40));

            window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.IsTrue(requests.Items.OfType<PullRequest>().SingleOrDefault()?.HeadCommit == new string('4', 40)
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
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "main", checkout, GitHubId: 101));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]))
            .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Pins", [WorkspaceItem.ForPullRequest(main.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            await IdleAsync(window);
            Assert.IsTrue(title.Text == "Main" && requests.Items.OfType<PullRequest>().Any() && rail.IsEnabled);
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", "github.com/org/main", [], []),
                requests.Items.OfType<PullRequest>().Single());
            using var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
            await IdleAsync(window);
            Assert.IsTrue(state.Load("github.com/101", 42).SeenHead == new string('3', 40));
            await IdleAsync(window);
            Assert.IsTrue(pullRequest.ThreadLoads > 0);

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
            await WaitFor(() => title.Text == "Pins" && Marked(), window);
            var loads = pullRequest.ThreadLoads;
            gate.SetResult();
            await IdleAsync(window);
            Assert.IsTrue(pullRequest.ThreadLoads > loads);
            Assert.AreEqual(new string('3', 40), state.Load("github.com/101", 42).SeenHead,
                "A reload that finishes after leaving doesn't show the new head.");
            Assert.IsTrue(Marked());

            rail.SelectedIndex = 0;
            await IdleAsync(window);
            Assert.IsTrue(title.Text == "Main" && state.Load("github.com/101", 42).SeenHead == new string('4', 40));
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
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "main", checkout, GitHubId: 101));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42), WorkspaceItem.ForIssue(main.Id, 7)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            var status = window.FindControl<TextBlock>("Status")!;
            await IdleAsync(window);
            Assert.IsTrue(requests.Items.OfType<PullRequest>().Any() && requests.Items.OfType<Issue>().Any());
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", "github.com/org/main", [], []),
                requests.Items.OfType<PullRequest>().Single());
            using var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
            await IdleAsync(window);
            Assert.IsTrue(state.Load("github.com/101", 42).SeenHead == new string('3', 40) && pullRequest.ThreadLoads > 0);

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
            await WaitFor(() => status.Text?.Contains("Issue #7", StringComparison.Ordinal) == true, window);
            var loads = pullRequest.ThreadLoads;
            gate.SetResult();
            await IdleAsync(window);
            Assert.IsTrue(pullRequest.ThreadLoads > loads);

            await IdleAsync(window);
            Assert.IsTrue(requests.Items.OfType<PullRequest>().SingleOrDefault()?.HeadCommit == new string('4', 40) && Marked());
            Assert.AreEqual(new string('3', 40), state.Load("github.com/101", 42).SeenHead,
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
    [DataRow("discovery")]
    public Task HiddenReviewDoesNotVisitNewPush(string scenario) => s_session.Dispatch(async Task<bool> () =>
    {
        const string repository = "github.com/org/main";
        var checkout = Path.Combine(Path.GetTempPath(), "hidden-review");
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var pullRequest = new MovingPullRequest { Checkout = checkout, ListedHead = '3' };
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "main", checkout, GitHubId: 101));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
            [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]))
            .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Other", [WorkspaceItem.ForPullRequest(main.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Show();
        try
        {
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            var diff = window.FindControl<Grid>("DiffPane")!;
            var iterationBar = window.FindControl<Border>("IterationBar")!;
            var workspace = new ReviewWorkspace(checkout, "origin", repository, [], []);
            await IdleAsync(window);
            Assert.IsTrue(requests.Items.OfType<PullRequest>().Any());
            await OpenFixturePullRequestAsync(window, workspace, Listed());
            using var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
            var previousHead = new string('3', 40);
            var nextHead = new string('4', 40);
            await IdleAsync(window);
            Assert.IsTrue(state.Load(FixtureIdentity(repository), 42).SeenHead == previousHead && pullRequest.ThreadLoads > 0);

            var reverted = scenario == "settings force-push";
            if (reverted)
            {
                // The listing sees the new push, then a force-push returns to the head still open in the review.
                pullRequest.ListedHead = '4';
                Click(window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items"));
                await IdleAsync(window);
                Assert.IsTrue(Listed().HeadCommit == nextHead && Listed().HasNewPushes);
            }
            else
            {
                pullRequest.Head = '4';
                // GitHub lists the push too, so another workspace's refresh shows it rather than only its cached listing.
                pullRequest.ListedHead = '4';
            }

            pullRequest.DetailsGate = gate;
            var diffs = pullRequest.Diffs;
            var reload = scenario == "settings reopen"
                ? OpenFixturePullRequestAsync(window, workspace, Listed()) : pullRequest.CommentAsync(window, "Refresh");
            await pullRequest.DetailsWaiting.Task.WaitAsync(TestContext.CancellationToken);

            var dock = window.FindControl<AgentReview.Desktop.Docking.DockHost>("Dock")!;
            var itemsGroup = dock.Layout.GroupOf(ReviewWindow.Panes.Items)!.Id;
            var settingsPage = window.FindControl<Grid>("SettingsPage")!;
            if (scenario == "maximized items")
            {
                dock.ToggleMaximized(itemsGroup);
                Assert.IsFalse(dock.IsShown(ReviewWindow.Panes.Document));
            }
            else if (scenario == "discovery")
            {
                window.FindControl<ListBox>("DiscoveryRail")!.SelectedIndex = 0;
                Assert.IsFalse(diff.IsEffectivelyVisible);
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
                await IdleAsync(window);
                Assert.IsTrue(Listed().HeadCommit == nextHead && pullRequest.Diffs > diffs && iterationBar.IsEnabled);
                Assert.IsTrue(Listed().HasNewPushes, "The new head is still unseen while the review is hidden.");
            }
            Assert.AreEqual(previousHead, state.Load(FixtureIdentity(repository), 42).SeenHead);

            if (scenario == "maximized items")
                dock.ToggleMaximized(itemsGroup);
            else if (scenario == "discovery")
                window.FindControl<ListBox>("WorkspaceRail")!.SelectedIndex = 0;
            else if (scenario == "settings switch")
            {
                var rail = window.FindControl<ListBox>("WorkspaceRail")!;
                rail.SelectedIndex = 1;
                await IdleAsync(window);
                Assert.IsFalse(settingsPage.IsVisible);
                Assert.AreEqual("Other", window.FindControl<TextBlock>("WorkspaceTitle")!.Text);
                Assert.AreEqual(nextHead, requests.Items.OfType<PullRequest>().SingleOrDefault()?.HeadCommit);
                Assert.IsTrue(Listed().HasNewPushes);
                Assert.AreEqual(previousHead, state.Load(FixtureIdentity(repository), 42).SeenHead, "Switching from Settings does not visit the outgoing review.");
                rail.SelectedIndex = 0;
            }
            else
                Click(await FindButton(settingsPage, "Done"));
            await IdleAsync(window);
            Assert.IsTrue(diff.IsEffectivelyVisible && dock.IsShown(ReviewWindow.Panes.Document)
                && requests.Items.OfType<PullRequest>().SingleOrDefault() is { HasNewPushes: false }
                && state.Load(FixtureIdentity(repository), 42).SeenHead == (reverted ? previousHead : nextHead));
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
            new RepositoryRecord(Guid.NewGuid(), "org", "main", checkout.FullName, GitHubId: 101));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]))
            .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Pins", [WorkspaceItem.ForPullRequest(main.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            var workspace = new ReviewWorkspace(checkout.FullName, "origin", "github.com/org/main", [], []);
            using var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
            await IdleAsync(window);
            Assert.IsTrue(title.Text == "Main" && requests.Items.OfType<PullRequest>().Any() && rail.IsEnabled);
            await OpenFixturePullRequestAsync(window, workspace, requests.Items.OfType<PullRequest>().Single());
            await IdleAsync(window);
            Assert.IsTrue(state.Load("github.com/101", 42).SeenHead == new string('3', 40)
                && window.FindControl<Border>("IterationBar")!.IsEnabled);

            // The pull request is visited at a newer push from another workspace.
            pullRequest.Head = '4';
            pullRequest.ListedHead = '4';
            rail.SelectedIndex = 1;
            await IdleAsync(window);
            Assert.IsTrue(title.Text == "Pins" && requests.Items.OfType<PullRequest>().SingleOrDefault()?.HeadCommit == new string('4', 40));
            await OpenFixturePullRequestAsync(window, workspace, requests.Items.OfType<PullRequest>().Single());
            await IdleAsync(window);
            Assert.IsTrue(state.Load("github.com/101", 42).SeenHead == new string('4', 40));

            // Back in the first workspace, a working-tree change reloads the files of the document still at the older head.
            rail.SelectedIndex = 0;
            await IdleAsync(window);
            Assert.IsTrue(title.Text == "Main" && requests.ContainerFromIndex(0) is not null
                && window.FindControl<Border>("IterationBar")!.IsEnabled);
            var diffs = pullRequest.Diffs;
            pullRequest.Dirty = true;
            Watches.Raise(Path.Combine(checkout.FullName, "app.txt"));
            await AdvanceAsync(window, TimeSpan.FromMilliseconds(400));
            Assert.IsTrue(pullRequest.Diffs > diffs && window.FindControl<Border>("IterationBar")!.IsEnabled);
            Assert.AreEqual(new string('4', 40), state.Load("github.com/101", 42).SeenHead,
                "Reloading files at an unchanged head doesn't roll back the seen head.");
            Assert.IsFalse(requests.Items.OfType<PullRequest>().Single().HasNewPushes);
            return true;
        }
        finally
        {
            await CloseAsync(window);
            checkout.Delete(recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task UnreadableChangedFileRefreshesWorkingTreeDiffAndKeepsBuffer() => s_session.Dispatch(async Task<bool> () =>
    {
        var checkout = Directory.CreateTempSubdirectory("unreadable-monitor-");
        var path = Path.Combine(checkout.FullName, "local.txt");
        File.WriteAllText(path, "two\n");
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var pullRequest = new MovingPullRequest
        {
            Checkout = checkout.FullName,
            Worktree = checkout.FullName,
            Dirty = true,
            TrackedFiles = "local.txt\0",
        };
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(
            Guid.NewGuid(), "org", "main", checkout.FullName, GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main",
                [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 42)])));
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            await window.OpenCheckoutFileAsync(checkout.FullName, "local.txt");
            var surface = window.FindControl<DocumentSurface>("Diff")!;
            var buffer = (CodeBlock)surface.Blocks.Single();
            surface.Focus();
            KeyInput.Send(surface, "A");
            KeyInput.Type(surface, "!");
            KeyInput.Send(surface, "<Esc>");
            Assert.IsTrue(buffer.IsDirty);

            await OpenFixturePullRequestAsync(window,
                new(checkout.FullName, "origin", "github.com/org/main", [], []),
                new(42, "Iterate", "author", false) { Repository = "github.com/org/main" });
            await IdleAsync(window);
            Assert.AreEqual("local.txt", buffer.File?.Path);

            var localDiffs = pullRequest.LocalDiffs;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                stream.SetLength(WorkspaceFiles.MaximumFileBytes + 1);
            Watches.Raise(path);
            await AdvanceAsync(window, TimeSpan.FromMilliseconds(400));
            await IdleAsync(window);

            Assert.IsGreaterThan(localDiffs, pullRequest.LocalDiffs);
            Assert.IsTrue(window.UnsavedFiles.Contains(buffer));
            Assert.IsTrue(buffer.IsDirty);
            Assert.AreEqual("two!", buffer.GetRow(0));
            return true;
        }
        finally
        {
            await CloseAsync(window);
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
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "main", checkout, GitHubId: 101));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]))
            .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Pins", [WorkspaceItem.ForPullRequest(main.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            var workspace = new ReviewWorkspace(checkout, "origin", "github.com/org/main", [], []);
            using var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db"));
            await IdleAsync(window);
            Assert.IsTrue(title.Text == "Main" && requests.Items.OfType<PullRequest>().Any() && rail.IsEnabled);
            await OpenFixturePullRequestAsync(window, workspace, requests.Items.OfType<PullRequest>().Single());
            await IdleAsync(window);
            Assert.IsTrue(state.Load("github.com/101", 42).SeenHead == new string('3', 40) && pullRequest.ThreadLoads > 0);

            // Posting reloads the pull request at 4, which finishes after the reviewer has left it.
            pullRequest.Head = '4';
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pullRequest.DetailsGate = gate;
            var overview = window.FindControl<ReviewOverviewView>("ReviewOverview")!.FindControl<StackPanel>("TimelineItems")!;
            (await Find<DraftEditor>(overview, box => box.Placeholder == "Leave a comment (Markdown)" && !box.IsReadOnly)).Text = "Pushed";
            Click(await FindButton(overview, "Comment"));
            await pullRequest.DetailsWaiting.Task.WaitAsync(TestContext.CancellationToken);
            rail.SelectedIndex = 1;
            await WaitFor(() => title.Text == "Pins", window);
            var loads = pullRequest.ThreadLoads;
            gate.SetResult();
            await IdleAsync(window);
            Assert.IsTrue(pullRequest.ThreadLoads > loads);

            // Then 5 is pushed and listed, and maybe visited, from the other workspace.
            pullRequest.Head = '5';
            pullRequest.ListedHead = '5';
            window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.IsTrue(requests.Items.OfType<PullRequest>().SingleOrDefault()?.HeadCommit == new string('5', 40));
            if (visited)
            {
                await OpenFixturePullRequestAsync(window, workspace, requests.Items.OfType<PullRequest>().Single());
                await IdleAsync(window);
                Assert.IsTrue(state.Load("github.com/101", 42).SeenHead == new string('5', 40));
            }

            if (listedAfter)
            {
                pullRequest.Head = '6';
                pullRequest.ListedHead = '6';
                window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await IdleAsync(window);
                Assert.IsTrue(requests.Items.OfType<PullRequest>().SingleOrDefault()?.HeadCommit == new string('6', 40));
            }

            // Returning shows the first document's reload at 4, which is older than any head observed since.
            var diffs = pullRequest.Diffs;
            rail.SelectedIndex = 0;
            await IdleAsync(window);
            Assert.IsTrue(title.Text == "Main" && pullRequest.Diffs > diffs && requests.ContainerFromIndex(0) is not null
                && window.FindControl<Border>("IterationBar")!.IsEnabled);
            await IdleAsync(window);
            Assert.IsTrue(state.Load("github.com/101", 42).SeenHead == new string(visited ? '5' : '4', 40));
            Assert.AreEqual(new string(visited ? '5' : '4', 40), state.Load("github.com/101", 42).SeenHead,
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
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "main", checkout, GitHubId: 101));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 42)]))
            .AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Pins", [WorkspaceItem.ForPullRequest(main.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var window = new ReviewWindow(null, pullRequest.Service(), new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var title = window.FindControl<TextBlock>("WorkspaceTitle")!;
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            await IdleAsync(window);
            Assert.IsTrue(title.Text == "Main" && requests.Items.OfType<PullRequest>().Any() && rail.IsEnabled);
            await OpenFixturePullRequestAsync(window, new(checkout, "origin", "github.com/org/main", [], []),
                requests.Items.OfType<PullRequest>().Single());
            await IdleAsync(window);
            using (var state = new ReviewStateStore(Path.ChangeExtension(database, ".review-state.db")))
                Assert.IsTrue(state.Load("github.com/101", 42).SeenHead == new string('3', 40));

            pullRequest.Head = '4';
            pullRequest.ListedHead = '4';
            rail.SelectedIndex = 1;
            await IdleAsync(window);
            Assert.IsTrue(title.Text == "Pins" && Marked());

            rail.SelectedIndex = 0;
            await IdleAsync(window);
            Assert.IsTrue(title.Text == "Main" && requests.ContainerFromIndex(0) is not null);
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
        var (seed, docs) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "docs", GitHubId: 102));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Docs",
            [WorkspaceItem.ForRepository(docs.Id), WorkspaceItem.ForPullRequest(docs.Id, 42)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        using (var state = new ReviewStateStore(statePath))
            state.SetSeenHead(FixtureIdentity(repository), 42, Sha(scenario == "late pin" ? 'a' : 'b'));
        using (var cache = new MetadataCacheStore(cachePath))
        {
            if (scenario == "startup listing")
                cache.Save(null, new(Path.GetTempPath(), "", repository, [], [], HasCheckout: false)
                    { RepositoryIdentity = FixtureIdentity(repository) }, DateTimeOffset.UtcNow);
            else
                cache.SaveDetails(FixtureIdentity(repository), [new PullRequest(42, "Cached pin", "dev", false, "OPEN")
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
        var service = FixtureService((_, program, args, token) => (program, args) switch
        {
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

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        var sidebar = window.FindControl<ListBox>("ItemTabs")!;
        window.Show();
        try
        {
            switch (scenario)
            {
                case "late pin":
                    // The pinned fetch starts before the visit and answers after it.
                    await pinWaiting.Task.WaitAsync(TestContext.CancellationToken);
                    await Expect(() => Listed()?.Title == "Cached pin" && sidebar.ContainerFromIndex(0) is not null);
                    sidebar.SelectedIndex = 0;
                    KeyInput.Send(sidebar, "<CR>");
                    await SeenHeadIs(Sha('c'));
                    await Expect(() => Listed()?.HeadCommit == Sha('c') && sidebar.ContainerFromIndex(0) is not null);
                    pin.SetResult(Pin('b'));
                    await IdleAsync(window);
                    Assert.IsTrue(Listed()?.Title == "Fetched pin" && sidebar.ContainerFromIndex(0) is not null);
                    Assert.AreEqual(Sha('c'), Listed()!.HeadCommit);
                    Assert.IsFalse(VisibleMark(), "A pinned response older than the visit must not restore the mark.");
                    await IdleAsync(window);
                    Assert.IsTrue(CachedPin() == Sha('c'));
                    break;

                case "pin after listing":
                    // The pinned fetch starts before a refresh lists the newer push, and answers after it.
                    await pinWaiting.Task.WaitAsync(TestContext.CancellationToken);
                    await Expect(() => Listed()?.Title == "Cached pin" && sidebar.ContainerFromIndex(0) is not null);
                    // The refresh must be the second listing, after startup's own has been shown.
                    await Expect(() => Volatile.Read(ref listCalls) == 1
                        && window.FindControl<TextBlock>("Status")!.Text?.Contains("open pull requests", StringComparison.Ordinal) == true);
                    await RefreshAsync(() => Listed()?.HeadCommit == Sha('d'));
                    Assert.IsTrue(VisibleMark());
                    pin.SetResult(Pin('b'));
                    await IdleAsync(window);
                    Assert.IsTrue(CachedTitle() == "Fetched pin");

                    // The pull request leaves the open listing and its fetch fails, so the cached pin shows.
                    await RefreshAsync(() => Listed()?.Title == "Fetched pin");
                    Assert.AreEqual(Sha('d'), Listed()!.HeadCommit);
                    Assert.IsTrue(VisibleMark(), "The cached pin keeps the push the listing saw.");
                    await IdleAsync(window);
                    Assert.IsTrue(CachedPin() == Sha('d'));
                    break;

                case "startup listing":
                    // Startup lists the pull request at an older head while its issues are still loading.
                    await startupWaiting.Task.WaitAsync(TestContext.CancellationToken);
                    await Expect(() => Listed()?.HeadCommit == Sha('b') && sidebar.ContainerFromIndex(0) is not null);
                    pinHead = 'd';
                    await RefreshAsync(() => Listed()?.HeadCommit == Sha('d'));
                    Assert.IsTrue(VisibleMark());
                    startupIssues.SetResult("[]");
                    await IdleAsync(window);
                    Assert.IsTrue(Listed()?.Title == "Fetched pin" && sidebar.ContainerFromIndex(0) is not null);
                    Assert.AreEqual(Sha('d'), Listed()!.HeadCommit);
                    Assert.IsTrue(VisibleMark(), "A delayed startup listing must not hide the pinned push.");
                    await IdleAsync(window);
                    Assert.IsNull(CachedListing(), "The older startup list must not repopulate the newer empty listing.");
                    Assert.AreEqual(Sha('d'), CachedPin());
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
            return cache.LoadPullRequestDetails(FixtureIdentity(repository), [42]).GetValueOrDefault(42)?.HeadCommit;
        }

        string? CachedTitle()
        {
            using var cache = new MetadataCacheStore(cachePath);
            return cache.LoadPullRequestDetails(FixtureIdentity(repository), [42]).GetValueOrDefault(42)?.Title;
        }

        string? CachedListing()
        {
            using var cache = new MetadataCacheStore(cachePath);
            return cache.Load(null, FixtureIdentity(repository))?.Workspace.PullRequests.SingleOrDefault()?.HeadCommit;
        }

        async Task SeenHeadIs(string head)
        {
            using var persisted = new ReviewStateStore(statePath);
            await Expect(() => persisted.Load(FixtureIdentity(repository), 42).SeenHead == head);
        }

        async Task RefreshAsync(Func<bool> done)
        {
            window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button) as string == "Refresh workspace items")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Expect(() => done() && sidebar.ContainerFromIndex(0) is not null);
        }

        // Whether a request the scenario holds is still unanswered, so the window can't finish its work yet.
        bool Held() => scenario == "startup listing" ? !startupIssues.Task.IsCompleted : !pin.Task.IsCompleted;

        async Task Expect(Func<bool> done, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(done))] string condition = "")
        {
            if (Held())
            {
                await WaitFor(done, window, condition: condition);
                return;
            }

            await IdleAsync(window);
            Assert.IsTrue(done(), condition);
        }

        static Task<string> Hold(TaskCompletionSource waiting, TaskCompletionSource<string> response, CancellationToken token)
        {
            waiting.TrySetResult();
            return response.Task.WaitAsync(token);
        }

        bool VisibleMark() => sidebar.ContainerFromIndex(0)?.GetVisualDescendants().OfType<TextBlock>()
            .Any(text => text.IsVisible && text.Text == "New pushes") == true;
    }, TestContext.CancellationToken);

    private static async Task Click(Avalonia.Controls.Primitives.ToggleButton button, Func<bool> done,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(done))] string condition = "")
    {
        button.IsChecked = button.IsChecked != true;
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        if (TopLevel.GetTopLevel(button) is ReviewWindow window)
        {
            await IdleAsync(window);
            Assert.IsTrue(done(), condition);
        }
        else
            await WaitFor(done, condition: condition);
    }

    [TestMethod]
    public Task SettingsReadAndWriteTheWorkspaceCatalog() => s_session.Dispatch<bool>(async () =>
    {
        var checkout = Path.Combine(Path.GetTempPath(), "catalog-checkout");
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var seed = WorkspaceCatalog.Empty;
        (seed, var main) = seed.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "main", checkout, GitHubId: 101));
        (seed, var docs) = seed.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "docs", GitHubId: 102));
        var mainId = Guid.NewGuid();
        var docsId = Guid.NewGuid();
        seed = seed.AddWorkspace(new WorkspaceRecord(mainId, "Main", [WorkspaceItem.ForRepository(main.Id)]))
            .AddWorkspace(new WorkspaceRecord(docsId, "Docs", [WorkspaceItem.ForRepository(docs.Id)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(checkout + "\n"),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/main.git\n"),
            ("gh", _) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            await IdleAsync(window);
            Assert.IsTrue(rail.Items.OfType<WorkspaceEntry>().FirstOrDefault()?.Repository?.Slug == "github.com/org/main");
            Assert.AreEqual("github.com/org/main", Saved().FindRepository(main.Id)?.Slug);
            await IdleAsync(window);
            Assert.IsTrue(rail.IsEnabled);
            Assert.AreEqual(2, rail.ItemCount);
            Assert.AreEqual("github.com/org/main", window.FindControl<TextBlock>("RepositoryLabel")!.Text);

            rail.SelectedIndex = 1;
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<TextBlock>("RepositoryLabel")!.Text == "github.com/org/docs · no local checkout");
            Assert.AreEqual("GITHUB", window.FindControl<TextBlock>("RemoteBadge")!.Text,
                "A repository without a checkout is listed from GitHub.");
            StringAssert.Contains(window.FindControl<TextBlock>("ItemTabsHint")!.Text, "Use Add items");

            var settings = window.FindControl<ListBox>("SavedWorkspaces")!;
            settings.SelectedIndex = 1;
            window.FindControl<TextBox>("WorkspaceName")!.Text = "Documentation";
            window.FindControl<Button>("RenameWorkspaceButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<TextBlock>("SettingsStatus")!.Text == "Renamed workspace to Documentation.");
            Assert.AreEqual("Documentation", Saved().Workspaces.Single(workspace => workspace.Id == docsId).Name);

            settings.SelectedIndex = 1;
            window.FindControl<Button>("RemoveWorkspaceButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.IsTrue(rail.ItemCount == 1);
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
            new RepositoryRecord(Guid.NewGuid(), "org", "main", first, GitHubId: 101));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]));
        var legacy = Path.Combine(Path.GetTempPath(), "catalog-legacy");
        (seed, var local) = seed.AddRepository(new RepositoryRecord(Guid.NewGuid(), LocalPath: legacy));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Legacy tree", [WorkspaceItem.ForRepository(local.Id)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var service = FixtureService((directory, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(directory + "\n"),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/main.git\n"),
            ("gh", _) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(second, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var repositories = window.FindControl<ListBox>("RepositoryList")!;
            await IdleAsync(window);
            Assert.IsTrue(rail.IsEnabled && repositories.Items.OfType<RepositoryEntry>().FirstOrDefault()?.Repository.OtherCheckouts.Length == 1);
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
            await IdleAsync(window);
            Assert.IsTrue(((WorkspaceEntry)rail.SelectedItem!).Directory == Path.GetFullPath(second)
                && window.FindControl<TextBlock>("Status")!.Text?.StartsWith("Item checkout:", StringComparison.Ordinal) == true,
                $"Directory: {((WorkspaceEntry)rail.SelectedItem!).Directory}; status: {window.FindControl<TextBlock>("Status")!.Text}");
            Assert.AreEqual(Path.GetFullPath(first), repositories.Items.OfType<RepositoryEntry>().First().Repository.LocalPath,
                "Changing the repository item must not change its repository's primary checkout.");
            await window.ChangeCheckoutAsync(entry.Id, Path.GetFullPath(second), primary: true);
            Assert.AreEqual(Path.GetFullPath(second), ((WorkspaceEntry)rail.SelectedItem!).Directory);
            await window.ChangeCheckoutAsync(entry.Id, Path.GetFullPath(first), primary: false);
            Assert.IsEmpty(repositories.Items.OfType<RepositoryEntry>().First().Repository.OtherCheckouts);
        }
        finally
        {
            await CloseAsync(window);
        }

        window = new ReviewWindow(legacy, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            await IdleAsync(window);
            Assert.IsTrue(rail.IsEnabled && rail.SelectedItem is not null);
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
            new RepositoryRecord(Guid.NewGuid(), "org", "main", Path.Combine(root, "main"), GitHubId: 101));
        (seed, var docs) = seed.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "docs", GitHubId: 102));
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
        var service = FixtureService((directory, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(directory + "\n"),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) =>
                Task.FromResult($"https://github.com/org/{Path.GetFileName(directory).Replace("-moved", "")}.git\n"),
            ("gh", _) => Task.FromResult("[]"),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            var repositories = window.FindControl<ListBox>("RepositoryList")!;
            await IdleAsync(window);
            Assert.IsTrue(rail.ItemCount == 2 && rail.IsEnabled);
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
            await IdleAsync(window);
            Assert.IsTrue(repositories.ItemCount == 1 && rail.IsEnabled);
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
            new RepositoryRecord(Guid.NewGuid(), "org", "main", checkout, GitHubId: 101));
        (seed, var docs) = seed.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "docs", null, GitHubId: 102));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Both", [
            WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForRepository(docs.Id),
            WorkspaceItem.ForPullRequest(main.Id, 1), WorkspaceItem.ForPullRequest(docs.Id, 8)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var service = FixtureService((directory, program, args, _) => (program, args) switch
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

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            await IdleAsync(window);
            Assert.IsTrue(requests.Items.OfType<PullRequest>().Any(pr => pr.Title == "Docs pinned"));
            Assert.AreEqual(2, requests.ItemCount);
            Assert.AreEqual("1,8", Order());
            Assert.IsTrue(requests.Items.OfType<PullRequest>().Single(request => request.Number == 8).IsPinned,
                "Pins match the repository they were made in.");
            await IdleAsync(window);
            Assert.IsTrue(requests.ContainerFromIndex(0) is not null);
            requests.SelectedIndex = 0;
            requests.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.J, Source = requests });
            Assert.AreEqual(8, (requests.SelectedItem as PullRequest)?.Number);
            requests.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Source = requests });
            var itemMenu = window.FindControl<Button>("ItemMenuButton")!;
            await IdleAsync(window);
            Assert.IsTrue(itemMenu.IsVisible);
            Assert.AreEqual("github.com/org/docs", window.FindControl<ReviewOverviewView>("ReviewOverview")!
                .FindControl<SelectableTextBlock>("RepositoryText")!.Text, "The pull request opens against its own repository.");

            var available = new PullRequest(9, "Docs open", "c", false)
                { Repository = "github.com/org/docs", RepositoryIdentity = "github.com/102" };
            var nine = window.DescribeItem(available)!;
            Assert.AreEqual(docs.Id, nine.Repository);
            await window.TogglePinnedAsync(available);
            using var saved = new WorkspaceCatalogStore(database);
            Assert.AreEqual(docs.Id, saved.Load().Workspaces.Single().Items[^1].RepositoryId);

            requests.SelectedItem = requests.Items.OfType<PullRequest>().Single(request => request.Number == 9);
            KeyInput.Send(requests, ",K");
            await IdleAsync(window);
            Assert.IsTrue(Order() == "1,9,8");
            Assert.AreEqual(9, (requests.SelectedItem as PullRequest)?.Number, "The moved item stays selected.");
            KeyInput.Send(requests, ",K");
            await IdleAsync(window);
            Assert.IsTrue(Order() == "9,1,8");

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
            await IdleAsync(window);
            Assert.IsTrue(Order() == "1,9,8");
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
            new RepositoryRecord(Guid.NewGuid(), "fixture", "finished-pins", GitHubId: 108));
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
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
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
            await IdleAsync(window);
            Assert.IsTrue(Titles().SequenceEqual(allTitles));
            Toggle();
            await IdleAsync(window);
            Assert.IsTrue(Count().IsVisible && Count().Text == "3 hidden");
            CollectionAssert.AreEqual(new[] { "Add keyboard shortcuts", "Improve empty states" }, Titles());

            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            rail.SelectedIndex = 1;
            Assert.IsFalse(Filter().IsChecked);
            Assert.IsFalse(Count().IsVisible);
            await IdleAsync(window);
            Assert.IsTrue(Titles().SequenceEqual(new[] { "Update release defaults" }));

            Toggle();
            await IdleAsync(window);
            Assert.IsTrue(Count().IsVisible && Count().Text == "1 hidden"
                && window.FindControl<TextBlock>("ItemTabsHint")!.Text == "No visible items.");
            Assert.AreEqual(0, Titles().Length);

            Toggle();
            await IdleAsync(window);
            Assert.IsTrue(!Count().IsVisible && Titles().SequenceEqual(new[] { "Update release defaults" }));
            rail.SelectedIndex = 0;
            await IdleAsync(window);
            Assert.IsTrue(Count().Text == "3 hidden" && Titles().Length == 2);
            Assert.IsTrue(Filter().IsChecked);

            var countsDuringRefresh = new List<string?>();
            Count().PropertyChanged += (_, change) =>
            {
                if (change.Property == TextBlock.TextProperty)
                    countsDuringRefresh.Add(Count().Text);
            };
            refresh.SetResult();
            Refresh();
            await WaitFor(() => detailRequested.Task.IsCompleted, window);
            Assert.AreEqual("3 hidden", Count().Text);
            Assert.IsEmpty(countsDuringRefresh, "The hidden count should not drop while a refresh is pending.");
            CollectionAssert.AreEqual(new[] { "Add keyboard shortcuts", "Improve empty states" }, Titles());

            updatedDetail.SetResult("""
                {"number":3,"title":"Update release defaults","author":{"login":"dev"},"isDraft":false,"state":"OPEN"}
                """);
            await IdleAsync(window);
            Assert.IsTrue(Count().Text == "2 hidden");
            CollectionAssert.AreEqual(new[] { "Add keyboard shortcuts", "Improve empty states", "Update release defaults" }, Titles());

            Volatile.Write(ref issueListing, 1);
            Refresh();
            await IdleAsync(window);
            Assert.IsTrue(Count().Text == "1 hidden");
            Volatile.Write(ref issueListing, 2);
            Refresh();
            await IdleAsync(window);
            Assert.IsTrue(issueRefetchRequested.Task.IsCompleted);
            Assert.AreEqual("1 hidden", Count().Text);
            CollectionAssert.AreEqual(allTitles[1..], Titles());
        }
        finally
        {
            updatedDetail.TrySetCanceled();
            await CloseAsync(window);
        }

        window = CreateWindow();
        window.Show();
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(Count().IsVisible && Count().Text == "1 hidden" && Titles().SequenceEqual(allTitles[1..]));
            Assert.IsTrue(Filter().IsChecked);
            Toggle();
            await IdleAsync(window);
            Assert.IsTrue(Titles().SequenceEqual(allTitles));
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
            sessions: new SessionCatalog(database + ".sessions"), watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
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
            new RepositoryRecord(Guid.NewGuid(), "org", "main", checkout, GitHubId: 101));
        var workspaceId = Guid.NewGuid();
        seed = seed.AddWorkspace(new WorkspaceRecord(workspaceId, "Main", [
            WorkspaceItem.ForRepository(main.Id), WorkspaceItem.ForPullRequest(main.Id, 5), WorkspaceItem.ForIssue(main.Id, 4)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var service = FixtureService((_, program, args, _) => (program, args) switch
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
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            await IdleAsync(window);
            Assert.IsTrue(requests.Items.OfType<PullRequest>().FirstOrDefault()?.Title == "Old fix"
                && requests.Items.OfType<Issue>().Any(issue => issue.Number == 4));
            Assert.AreEqual(2, requests.ItemCount);
            CollectionAssert.AreEqual(new[] { 5 }, requests.Items.OfType<PullRequest>().Select(pr => pr.Number).ToArray());
            StringAssert.EndsWith(requests.Items.OfType<PullRequest>().First().Summary, "· Merged");
            CollectionAssert.AreEqual(new[] { 4 }, requests.Items.OfType<Issue>().Select(issue => issue.Number).ToArray());

            await window.TogglePinnedAsync(new PullRequest(2, "Two", "b", false)
                { Repository = "github.com/org/main", RepositoryIdentity = "github.com/101" });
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
            await IdleAsync(window);
            Assert.IsTrue(requests.ContainerFromIndex(1) is not null);
            var row = requests.ContainerFromIndex(1)!.GetVisualDescendants().OfType<Control>()
                .First(control => control.ContextMenu is not null);
            row.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = row });
            CollectionAssert.AreEqual(new[] { "Check out", "Item checkout", "Unpin from workspace", "Add to workspace" },
                row.ContextMenu!.Items.OfType<MenuItem>().Select(item => item.Header).ToArray(),
                "Right-clicking a row builds its menu from the row's item.");
            row.ContextMenu.Close();

            var one = window.DescribeItem(new PullRequest(1, "One", "a", false)
                { Repository = "github.com/org/main", RepositoryIdentity = "github.com/101" })!;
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
            await IdleAsync(window);
            Assert.IsTrue(requests.ItemCount == 2);

            await window.SetWorkspaceItemAsync(created, one, include: true);
            Assert.AreEqual("Added pull request #1 to New workspace.", window.FindControl<TextBlock>("Status")!.Text);
            menu = window.BuildItemMenu(one, pinnable: true).OfType<MenuItem>().ToArray();
            Assert.AreEqual("Also in New workspace", menu[^1].Header);
            Assert.IsTrue(menu[1].Items.OfType<MenuItem>().First().IsChecked);

            await window.CreateWorkspaceAsync(window.DescribeItem(new Issue(3, "Three", "c", [])
                { Repository = "github.com/org/main", RepositoryIdentity = "github.com/101" }));
            Assert.AreEqual("Three", ((WorkspaceEntry)rail.SelectedItem!).Name);

            await window.CreateWorkspaceAsync(null);
            var empty = ((WorkspaceEntry)rail.SelectedItem!).Id;
            var repository = window.DescribeItem(window.FindControl<ListBox>("RepositoryList")!.Items.OfType<RepositoryEntry>().Single())!;
            await window.SetWorkspaceItemAsync(empty, repository, include: true);
            Assert.AreEqual(0, requests.ItemCount);
            await window.SetWorkspaceItemAsync(empty, repository, include: false);
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<TextBlock>("ItemTabsHint")!.Text?.Contains("Use Add items") == true);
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
            await IdleAsync(window);
            Assert.IsTrue(((WorkspaceEntry)rail.Items[0]!).Name == "Three");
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

        var service = FixtureService((_, program, args, _) => (program, args) switch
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
                new RepositoryRecord(Guid.NewGuid(), "org", "main", checkout, GitHubId: 101));
            store.Save(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Links",
                [WorkspaceItem.ForRepository(repository.Id), WorkspaceItem.ForPullRequest(repository.Id, 1),
                    WorkspaceItem.ForPullRequest(repository.Id, 2), WorkspaceItem.ForSession("topic", repository.Id),
                    WorkspaceItem.ForSession("other", repository.Id)])));
        }
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: new SessionCatalog(state, _ => false), watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            var requests = window.FindControl<ListBox>("ItemTabs")!;
            var sessions = requests;
            await IdleAsync(window);
            Assert.IsTrue(sessions.Items.OfType<CopilotSession>().Count() == 2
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
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<TextBlock>("ChatTitle")!.Text == "Chat / Session topic");
            Assert.AreEqual("topic", ((CopilotSession)sessions.SelectedItem!).Id);
            ((MenuItem)sessionMenu[0]).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            Assert.AreEqual("#1 Topic", window.FindControl<TextBlock>("DiffTitle")!.Text);
            Assert.AreEqual(1, ((PullRequest)requests.SelectedItem!).Number);
        }
        finally
        {
            await CloseAsync(window);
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
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "main", GitHubId: 101));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(catalog);
        }

        var service = FixtureService((_, program, args, _) => (program, args) switch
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
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            var create = window.FindControl<Button>("CreateWorkspaceButton")!;
            await IdleAsync(window);
            Assert.IsTrue(create.IsEnabled);
            create.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.IsTrue(window.WorkspaceItemPicker is { IsVisible: true });
            var picker = window.WorkspaceItemPicker!;
            StringAssert.Contains(window.FindControl<TextBlock>("ItemTabsHint")!.Text, "Use Add items");
            using (var store = new WorkspaceCatalogStore(database))
                Assert.IsEmpty(store.Load().Workspaces.Single().Items, "The rail creates an empty workspace before showing discovery.");
            var kind = FindPickerControl<ListBox>(picker, "PickerKind");
            Assert.AreEqual("Repositories", kind.SelectedItem);
            var repoRows = FindPickerControl<ListBox>(picker, "PickerItems");
            await IdleAsync(window);
            Assert.IsTrue(repoRows.ItemCount == 1);
            var addRepository = FindPickerControl<Button>(picker, "PickerAdd");
            addRepository.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.IsTrue(!addRepository.IsEnabled && picker.GetVisualDescendants().OfType<Button>()
                .Any(button => Equals(button.Content, "Done") && button.IsEnabled));
            Assert.AreEqual("Already added", addRepository.Content);
            await ClosePicker(picker);

            picker = await ReopenPicker();
            kind = FindPickerControl<ListBox>(picker, "PickerKind");
            Assert.AreEqual("Issues", kind.SelectedItem, "A workspace with a repository starts on issues.");
            kind.SelectedItem = "Pull requests";
            var rows = picker.GetVisualDescendants().OfType<ListBox>().Single(control => control.Name == "PickerItems");
            await IdleAsync(window);
            Assert.IsTrue(rows.ItemCount == 2);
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
                Assert.AreEqual(saved.Repositories.Single(r => r.Slug == "github.com/org/docs").Id, items.Single(item => item.Number == 7).RepositoryId);
            }

            picker = await ReopenPicker();
            Assert.AreEqual("Chats", FindPickerControl<ListBox>(picker, "PickerKind").SelectedItem,
                "A workspace with a repository, issue, and pull request starts on chats.");
            await ClosePicker(picker);

            var requests = window.FindControl<ListBox>("ItemTabs")!;
            await IdleAsync(window);
            Assert.IsTrue(requests.Items.OfType<PullRequest>().SingleOrDefault()?.Title == "Fix rendering");
            requests.SelectedItem = requests.Items.OfType<PullRequest>().Single();
            requests.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Source = requests });
            var overview = window.FindControl<ReviewOverviewView>("ReviewOverview")!;
            static bool IsLinkedIssue(Button button) => button.Content is TextBlock { Text: "org/docs #7" };
            await IdleAsync(window);
            Assert.IsTrue(overview.GetVisualDescendants().OfType<Button>().Any(IsLinkedIssue));
            var link = overview.GetVisualDescendants().OfType<Button>().First(IsLinkedIssue);
            link.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<TextBlock>("IssueTitle")!.Text == "#7 Rendering bug");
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
                await IdleAsync(window);
                Assert.IsTrue(window.WorkspaceItemPicker is { IsVisible: true });
                return window.WorkspaceItemPicker!;
            }

            async Task ClosePicker(Window openPicker)
            {
                await IdleAsync(window);
                Assert.IsTrue(openPicker.GetVisualDescendants().OfType<Button>()
                    .Any(button => Equals(button.Content, "Done") && button.IsEnabled));
                openPicker.Close();
                await IdleAsync(window);
                Assert.IsTrue(window.WorkspaceItemPicker is null);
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
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "main", GitHubId: 101));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var mainName = "org/main";
        var asked = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var service = FixtureService((_, program, args, _) => { asked.Enqueue(string.Join(' ', args)); return (program, args) switch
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
            ("gh", ["api", "--hostname", "github.com", "repos/org/main", "--jq", ".full_name"]) => Task.FromResult(mainName + "\n"),
            ("gh", ["api", "--hostname", "github.com", var other, "--jq", ".full_name"]) => Task.FromResult(other["repos/".Length..] + "\n"),
            ("gh", ["pr", "view", "2", .., "closingIssuesReferences"]) => Task.FromResult("""{"closingIssuesReferences":[]}"""),
            ("gh", ["pr", "view", "2", ..]) => Task.FromResult(
                """{"number":2,"title":"Fix rendering","author":{"login":"dev"},"isDraft":false,"state":"OPEN"}"""),
            ("gh", ["issue", "view", "7", ..]) => Task.FromResult(
                """{"number":7,"title":"Rendering bug","author":{"login":"dev"},"labels":[],"state":"OPEN"}"""),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        }; }, (endpoint, _) => endpoint.ToLowerInvariant() switch
        {
            "repositories/101" or "repos/org/main" => Task.FromResult($$"""{"id":101,"full_name":"{{mainName}}"}"""),
            "repos/org/renamed" when mainName == "org/third" => Task.FromResult("""{"id":114,"full_name":"org/renamed"}"""),
            "repos/org/renamed" => Task.FromResult($$"""{"id":101,"full_name":"{{mainName}}"}"""),
            _ => null,
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<Grid>("WorkspacePage")!.IsVisible);
            var addItems = window.FindControl<Button>("AddWorkspaceItemsButton")!;
            await IdleAsync(window);
            Assert.IsTrue(addItems.IsEnabled);
            addItems.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.IsTrue(window.WorkspaceItemPicker is { IsVisible: true });
            var picker = window.WorkspaceItemPicker!;
            var reference = Find<TextBox>("PickerReference");
            var add = Find<Button>("PickerReferenceAdd");
            var hint = Find<SelectableTextBlock>("PickerHint");
            Assert.IsFalse(add.IsEnabled, "There's nothing to add until a reference is typed.");

            await AddReference("org/main#abc", "That isn't a pull request or issue number.");
            Assert.AreEqual("org/main#abc", reference.Text, "A bad reference stays so it can be corrected.");
            await AddReference("org/main#404", "Couldn't add org/main#404: org/main#404 doesn't exist on github.com");
            var before = CatalogBytes(database);
            var askedBefore = asked.Count;
            var foreignReferences = new[]
            {
                ($"https://x:{TargetSecret}@attacker.example/org/x/issues/1?token={TargetSecret}#{TargetSecret}",
                    "That isn't on github.com. AgentReview works with GitHub.com only."),
                ("attacker.example/org/x#1", "That isn't on github.com. AgentReview works with GitHub.com only."),
                ($"https://x:{TargetSecret}@github.com/org/x/issues/1", "GitHub URLs don't have a user name or port."),
            };
            foreach (var (typed, message) in foreignReferences)
            {
                await AddReference(typed, message);
                Assert.AreEqual(typed, reference.Text, "A rejected reference stays in the field so it can be corrected.");
            }
            Assert.AreEqual(askedBefore, asked.Count, "Nothing off GitHub.com is looked up.");
            Assert.AreEqual(before, CatalogBytes(database), "A rejected reference changes nothing.");
            Assert.IsFalse(window.FindControl<Border>("AuthBar")!.IsVisible, "A rejected reference isn't a sign-in problem.");
            Assert.IsFalse(EverythingShown(window).Concat(picker.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text))
                .Any(text => text?.Contains(TargetSecret, StringComparison.Ordinal) == true), "Only the field the reference was typed in shows its credentials.");
            await AddReference("https://github.com/org/docs/issues/7", "Added issue org/docs#7 to Main.");
            Assert.AreEqual("", reference.Text);
            await AddReference("org/docs#7", "Issue org/docs#7 is already in Main.");

            await IdleAsync(window);
            Assert.IsTrue(Find<Button>("PickerDone").IsEnabled);
            picker.Close();
            await IdleAsync(window);
            Assert.IsTrue(window.WorkspaceItemPicker is null);
            using (var store = new WorkspaceCatalogStore(database))
            {
                var saved = store.Load();
                var docs = saved.Repositories.SingleOrDefault(r => r.Slug == "github.com/org/docs");
                Assert.IsNotNull(docs, "An unknown repository joins the catalog.");
                Assert.IsNull(docs.LocalPath, "It's added as remote-only.");
                CollectionAssert.AreEqual(new[] { (main.Id, (int?)null), (docs.Id, null), (docs.Id, 7) },
                    saved.Workspaces.Single().Items.Select(item => (item.RepositoryId!.Value, item.Number)).ToArray());
            }

            var palette = window.FindControl<GoToPalette>("GoTo")!;
            Assert.IsTrue(window.OpenGoTo(GoToSources.All));
            palette.Query.Text = "org/main#x";
            await IdleAsync(window);
            await WaitFor(() => FirstRow() is { Text: "Can't add that reference", Detail: "That isn't a pull request or issue number." }, window);
            var status = window.FindControl<TextBlock>("Status")!;
            KeyInput.Send(palette.Query, "<CR>");
            await IdleAsync(window);
            Assert.IsTrue(status.Text == "That isn't a pull request or issue number.");
            Assert.AreEqual("org/main#x", palette.Query.Text, "Enter on a rejected reference keeps what was typed.");
            await AssertFocusReturned();
            var paletteBefore = (Catalog: CatalogBytes(database), Asked: asked.Count);
            foreach (var typed in new[] { "ghe.example.com/org/x#1",
                $"https://x:{TargetSecret}@ghe.example.com/org/x/pull/1?token={TargetSecret}#{TargetSecret}" })
            {
                Assert.IsTrue(window.OpenGoTo(GoToSources.All));
                palette.Query.Text = typed;
                await IdleAsync(window);
                await WaitFor(() => FirstRow() is { Text: "Can't add that reference",
                    Detail: "That isn't on github.com. AgentReview works with GitHub.com only." }, window);
                KeyInput.Send(palette.Query, "<CR>");
                await IdleAsync(window);
                Assert.AreEqual("That isn't on github.com. AgentReview works with GitHub.com only.", status.Text);
                Assert.AreEqual(typed, palette.Query.Text, "Enter on a rejected reference keeps what was typed.");
                await AssertFocusReturned();
            }
            Assert.AreEqual(paletteBefore.Asked, asked.Count, "The palette doesn't look up a reference off GitHub.com.");
            Assert.AreEqual(paletteBefore.Catalog, CatalogBytes(database));
            Assert.IsFalse(window.FindControl<Border>("AuthBar")!.IsVisible);
            AssertNoSecretShown(window);
            Assert.IsTrue(window.OpenGoTo(GoToSources.All));
            palette.Query.Text = "https://github.com/org/main/pull/2";
            await IdleAsync(window);
            await WaitFor(() => FirstRow()?.Text == "Add org/main#2 to Main", window);
            KeyInput.Send(palette.Query, "<CR>");
            await IdleAsync(window);
            Assert.IsTrue(status.Text == "Added pull request org/main#2 to Main.");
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
            await IdleAsync(window);
            await WaitFor(() => FirstRow()?.Text == "Add org/main#12 to Main", window);
            KeyInput.Send(palette.Query, "<CR>");
            // Loading the new repository's listing replaces the status line with its summary, so wait for the save.
            await IdleAsync(window);
            using (var store = new WorkspaceCatalogStore(database))
            {
                var saved = store.Load();
                var dest = saved.Repositories.SingleOrDefault(r => r.Slug == "github.com/org/dest");
                Assert.IsNotNull(dest, "An issue transferred out of a known repository joins its new repository.");
                Assert.IsTrue(saved.Workspaces.Single().Items.Any(item =>
                    item is { Kind: WorkspaceItemKind.Issue, Number: 34 } && item.RepositoryId == dest.Id));
            }

            mainName = "org/renamed";
            Assert.IsTrue(window.OpenGoTo(GoToSources.All));
            palette.Query.Text = "org/renamed#11";
            await IdleAsync(window);
            await WaitFor(() => FirstRow()?.Text == "Add org/renamed#11 to Main", window);
            KeyInput.Send(palette.Query, "<CR>");
            await IdleAsync(window);
            Assert.IsTrue(status.Text == "Added issue org/renamed#11 to Main.");
            using (var store = new WorkspaceCatalogStore(database))
            {
                var saved = store.Load();
                Assert.HasCount(3, saved.Repositories, "The new name of a repository GitHub renamed finds the record the catalog knows it by.");
                Assert.AreEqual("github.com/org/renamed", saved.FindRepository(main.Id)!.Slug);
                Assert.IsTrue(saved.Workspaces.Single().Items.Any(item =>
                    item is { Kind: WorkspaceItemKind.Issue, Number: 11 } && item.RepositoryId == main.Id));
            }

            Assert.IsTrue(window.OpenGoTo(GoToSources.All));
            palette.Query.Text = "org/main#11";
            await IdleAsync(window);
            await WaitFor(() => FirstRow()?.Text == "Add org/main#11 to Main", window);
            KeyInput.Send(palette.Query, "<CR>");
            await IdleAsync(window);
            Assert.IsTrue(status.Text == "Issue org/renamed#11 is already in Main.");
            await AssertFocusReturned();
            using (var store = new WorkspaceCatalogStore(database))
                Assert.HasCount(3, store.Load().Repositories, "The old name finds the renamed record too.");

            Assert.IsTrue(window.OpenGoTo(GoToSources.All));
            palette.Query.Text = "org/renamed#13";
            await IdleAsync(window);
            await WaitFor(() => FirstRow()?.Text == "Add org/renamed#13 to Main", window);
            KeyInput.Send(palette.Query, "<CR>");
            await IdleAsync(window);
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
            mainName = "org/third";
            Assert.IsTrue(window.OpenGoTo(GoToSources.All));
            palette.Query.Text = "org/renamed#15";
            await IdleAsync(window);
            await WaitFor(() => FirstRow()?.Text == "Add org/renamed#15 to Main", window);
            KeyInput.Send(palette.Query, "<CR>");
            await IdleAsync(window);
            using (var store = new WorkspaceCatalogStore(database))
            {
                var saved = store.Load();
                var taken = saved.Repositories.SingleOrDefault(r => r.GitHubId == 114);
                Assert.IsNotNull(taken, "The repository that took the name joins the catalog.");
                Assert.AreNotEqual(main.Id, taken.Id);
                Assert.IsTrue(saved.Workspaces.Single().Items.Any(item =>
                    item is { Kind: WorkspaceItemKind.Issue, Number: 15 } && item.RepositoryId == taken.Id),
                    "A remembered rename is checked again rather than sending the item to the renamed repository.");
            }

            GoToItem? FirstRow() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault();

            // Adding opens nothing, so focus has to land back on something visible rather than the closed palette.
            async Task AssertFocusReturned()
            {
                await IdleAsync(window);
                Assert.IsTrue(!palette.IsVisible);
                Assert.IsTrue(window.FocusManager?.GetFocusedElement() is Control { IsEffectivelyVisible: true } focused
                    && TopLevel.GetTopLevel(focused) == window, "Focus returns to the window after a reference is chosen.");
            }

            async Task AddReference(string text, string message)
            {
                reference.Text = text;
                add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                // The add is done once the button reflects the field again rather than the work in progress.
                await IdleAsync(window);
                Assert.IsTrue(hint.Text?.StartsWith(message, StringComparison.Ordinal) == true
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
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "main", GitHubId: 101));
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
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "list", ..]) => listing.Task.ContinueWith(_ => "[]", TaskScheduler.Default),
            ("gh", ["issue", "list", ..]) => listing.Task,
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/3"]) => Task.FromResult(Issue(3)),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/4"]) => lookup.Task,
            ("gh", ["api", "--hostname", "github.com", "repos/org/docs/issues/7"]) => Task.FromResult(
                """{"number":7,"title":"Docs","html_url":"https://github.com/org/docs/issues/7"}"""),
            ("gh", ["api", "--hostname", "github.com", var slug, "--jq", ".full_name"]) => Task.FromResult(slug["repos/".Length..] + "\n"),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await WaitFor(() => window.FindControl<Grid>("WorkspacePage")!.IsVisible, window);
            var addItems = window.FindControl<Button>("AddWorkspaceItemsButton")!;
            await WaitFor(() => addItems.IsEnabled, window);
            addItems.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => window.WorkspaceItemPicker is { IsVisible: true }, window);
            var picker = window.WorkspaceItemPicker!;
            T Find<T>(string name) where T : Control =>
                picker.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
            var reference = Find<TextBox>("PickerReference");
            var add = Find<Button>("PickerReferenceAdd");
            var hint = Find<SelectableTextBlock>("PickerHint");
            await WaitFor(() => hint.Text == "Loading…", window);

            reference.Text = "org/main#3";
            add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => hint.Text == "Added issue org/main#3 to Main." && add.IsEnabled == false && reference.Text == "", window);

            // A new repository refreshes the listing, which is still held, but the dialog doesn't wait for it.
            var done = Find<Button>("PickerDone");
            reference.Text = "org/docs#7";
            add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => hint.Text == "Added issue org/docs#7 to Main." && done.IsEnabled, window);
            Assert.IsFalse(listing.Task.IsCompleted);

            listing.SetResult("""[{"number":8,"title":"Listed","author":{"login":"dev"},"labels":[]}]""");
            // Discovery lists its rows right after it tries to write its hint, so the row shows that attempt was made.
            var rows = Find<ListBox>("PickerItems");
            await IdleAsync(window);
            Assert.IsTrue(rows.ItemCount == 1);
            Assert.AreEqual("Added issue org/docs#7 to Main.", hint.Text, "Discovery finishing later keeps the add's result.");

            reference.Text = "org/main#4";
            add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => !add.IsEnabled, window);
            reference.Text = "org/main#5";
            lookup.SetResult(Issue(4));
            await IdleAsync(window);
            Assert.IsTrue(hint.Text == "Added issue org/main#4 to Main.");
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
    [DataRow(false, true)]
    [DataRow(true, true)]
    [DataRow(true, false)]
    public Task PickerReferenceToEmptyWorkspaceDoesNotWaitForTheListing(bool listingFails, bool secondAdd) => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(WorkspaceCatalog.Empty.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [])));
        }

        var listing = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = FixtureService((_, program, args, _) => (program, args) switch
        {
            ("gh", ["pr", "list", ..]) => listing.Task.ContinueWith(_ => "[]", TaskScheduler.Default),
            ("gh", ["issue", "list", ..]) => StartListing(),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/3"]) => Task.FromResult(
                """{"number":3,"title":"First","html_url":"https://github.com/org/main/issues/3"}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/4"]) => Task.FromResult(
                """{"number":4,"title":"Second","html_url":"https://github.com/org/main/issues/4"}"""),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });
        Task<string> StartListing()
        {
            listingStarted.TrySetResult();
            return listing.Task;
        }
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<Grid>("WorkspacePage")!.IsVisible);
            var addItems = window.FindControl<Button>("AddWorkspaceItemsButton")!;
            await IdleAsync(window);
            Assert.IsTrue(addItems.IsEnabled);
            addItems.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.IsTrue(window.WorkspaceItemPicker is { IsVisible: true });
            var picker = window.WorkspaceItemPicker!;
            T Find<T>(string name) where T : Control =>
                picker.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
            var reference = Find<TextBox>("PickerReference");
            var add = Find<Button>("PickerReferenceAdd");
            var hint = Find<SelectableTextBlock>("PickerHint");

            // The workspace's first repository becomes the one it lists, and that listing is still held.
            reference.Text = "org/main#3";
            add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => hint.Text == "Added issue org/main#3 to Main." && reference.Text == "", window);
            Assert.IsFalse(listing.Task.IsCompleted);
            Assert.IsTrue(window.FindControl<TextBlock>("RepositoryLabel")!.Text?.Contains("org/main", StringComparison.Ordinal) == true,
                "The workspace switches to its new repository while that repository's listing loads.");

            var status = window.FindControl<TextBlock>("Status")!;
            await WaitForSignal(listingStarted.Task);
            // A second add while that listing still runs doesn't start one of its own, but the listing would still
            // replace its message.
            if (secondAdd)
            {
                reference.Text = "org/main#4";
                add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await WaitFor(() => hint.Text == "Added issue org/main#4 to Main." && reference.Text == "", window);
            }
            if (listingFails)
            {
                listing.SetException(new CommandException("gh: listing failed"));
                await WaitForSignal(window.PrimaryListingTask!);
                await IdleAsync(window);
                Assert.AreEqual(secondAdd ? "Added issue org/main#4 to Main." : "gh: listing failed", status.Text,
                    "A listing failure is shown unless a newer add has claimed the status.");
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
    public Task PickerReferenceSaysWhyRenameCheckFailedAndCanBeAbandoned() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "main", GitHubId: 101));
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
        var service = FixtureService((_, program, args, token) => (program, args) switch
        {
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["api", "--hostname", "github.com", "repos/org/docs/issues/7"]) => Task.FromResult(
                """{"number":7,"title":"Docs","html_url":"https://github.com/org/docs/issues/7"}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/2"]) => Task.FromResult(
                """{"number":2,"title":"Fix","html_url":"https://github.com/org/main/pull/2","pull_request":{}}"""),
            ("gh", ["pr", "view", "2", .., "closingIssuesReferences"]) => HoldLinks(token),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        }, (endpoint, token) => endpoint == "repos/org/docs"
            ? limited ? Task.FromException<string>(new CommandException("gh: API rate limit exceeded (HTTP 403)"))
                : Hold(token)
            : null);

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

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<Grid>("WorkspacePage")!.IsVisible);
            var addItems = window.FindControl<Button>("AddWorkspaceItemsButton")!;
            await IdleAsync(window);
            Assert.IsTrue(addItems.IsEnabled);
            addItems.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.IsTrue(window.WorkspaceItemPicker is { IsVisible: true });
            var picker = window.WorkspaceItemPicker!;
            T Find<T>(string name) where T : Control =>
                picker.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
            var reference = Find<TextBox>("PickerReference");
            var add = Find<Button>("PickerReferenceAdd");
            var done = Find<Button>("PickerDone");
            var hint = Find<SelectableTextBlock>("PickerHint");
            await IdleAsync(window);
            Assert.IsTrue(hint.Text == "No items found.");

            reference.Text = "org/docs#7";
            add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.IsTrue(hint.Text == "Couldn't add org/docs#7: gh: API rate limit exceeded (HTTP 403)" && add.IsEnabled);
            AssertNotAdded("A failed identity lookup doesn't guess that the repository is new.");

            limited = false;
            add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => held.Task.IsCompleted && !add.IsEnabled, window);
            Assert.IsTrue(done.IsEnabled, "A slow lookup can be abandoned.");
            done.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.IsTrue(window.WorkspaceItemPicker is null);
            Assert.IsTrue((await held.Task).IsCancellationRequested, "Closing the dialog cancels the lookup.");

            // A pull request's linked issues load after the lookup; closing then cancels that too, and saves nothing.
            addItems.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await IdleAsync(window);
            Assert.IsTrue(window.WorkspaceItemPicker is { IsVisible: true });
            picker = window.WorkspaceItemPicker!;
            reference = Find<TextBox>("PickerReference");
            reference.Text = "org/main#2";
            Find<Button>("PickerReferenceAdd").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => linksAsked.Task.IsCompleted, window);
            Find<Button>("PickerDone").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => window.WorkspaceItemPicker is null, window);
            Assert.IsTrue((await linksAsked.Task).IsCancellationRequested, "Closing the dialog cancels loading linked issues.");
            var rail = window.FindControl<Control>("WorkspaceRail")!;
            Assert.IsTrue(rail.IsEnabled, "Preparing an add doesn't disable workspace controls.");
            links.SetResult("""{"closingIssuesReferences":[]}""");
            await IdleAsync(window);
            Assert.IsTrue(rail.IsEnabled);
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
            Assert.IsNull(saved.Repositories.SingleOrDefault(r => r.Slug == "github.com/org/docs"), message);
            Assert.HasCount(1, saved.Workspaces.Single().Items, message);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task PaletteReferenceWaitsForAnAddStillSaving() => s_session.Dispatch<bool>(async () =>
    {
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(new RepositoryRecord(Guid.NewGuid(), "org", "main", GitHubId: 101));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var linksAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var links = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = FixtureService((_, program, args, token) => (program, args) switch
        {
            ("gh", ["pr" or "issue", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/3"]) => Task.FromResult(
                """{"number":3,"title":"Bug","html_url":"https://github.com/org/main/issues/3"}"""),
            ("gh", ["api", "--hostname", "github.com", "repos/org/main/issues/5"]) => Task.FromResult(
                """{"number":5,"title":"Second","html_url":"https://github.com/org/main/pull/5","pull_request":{}}"""),
            ("gh", ["pr", "view", "5", .., "closingIssuesReferences"]) => Links(token),
            ("gh", ["pr", "view", "5", ..]) => Task.FromResult(
                """{"number":5,"title":"Second","author":{"login":"dev"},"isDraft":false,"state":"OPEN"}"""),
            ("gh", ["issue", "view", "3", ..]) => Task.FromResult(
                """{"number":3,"title":"Bug","author":{"login":"dev"},"labels":[],"state":"OPEN"}"""),
            _ => Task.FromException<string>(new CommandException($"Unexpected command: {program} {string.Join(' ', args)}")),
        });

        Task<string> Links(CancellationToken token)
        {
            linksAsked.TrySetResult();
            return links.Task.WaitAsync(token);
        }

        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database), sessions: Sessions, watchers: Watches.Service, time: Time) { Width = 1200, Height = 800 };
        window.Show();
        using var blocker = new WorkspaceCatalogStore(database);
        var transaction = false;
        try
        {
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<Grid>("WorkspacePage")!.IsVisible);
            await IdleAsync(window);
            Assert.IsTrue(window.FindControl<Control>("WorkspaceRail")!.IsEnabled);
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            blocker.ExecuteForTesting("BEGIN IMMEDIATE");
            transaction = true;
            var target = new ReviewWindow.ItemTarget(WorkspaceItem.ForSession("fixture-chat"), null, "chat", "Chat", ReviewWindow.LoadOrigin.Ordinary);
            var first = window.SetWorkspaceItemAsync(seed.Workspaces.Single().Id, target, include: true);
            Assert.IsFalse(first.IsCompleted);
            var firstTail = window.CatalogEditsForTesting;
            await Add("org/main#3");
            await WaitFor(() => !ReferenceEquals(firstTail, window.CatalogEditsForTesting), window);

            using var abandon = new CancellationTokenSource();
            var abandoned = window.AddReferenceAsync(seed.Workspaces.Single().Id, "org/main#5", abandon.Token);
            await WaitForSignal(linksAsked.Task);
            abandon.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => WaitForSignal(abandoned));
            Assert.IsFalse(first.IsCompleted);
            blocker.ExecuteForTesting("COMMIT");
            transaction = false;
            await WaitForSignal(first);
            await IdleAsync(window);
            Assert.AreEqual("Added issue org/main#3 to Main.", window.FindControl<TextBlock>("Status")!.Text);
            using var store = new WorkspaceCatalogStore(database);
            var items = store.Load().Workspaces.Single().Items;
            Assert.IsTrue(items.Any(item => item is { Kind: WorkspaceItemKind.Session, SessionId: "fixture-chat" }));
            Assert.IsTrue(items.Any(item => item is { Kind: WorkspaceItemKind.Issue, Number: 3 }),
                "An add that reaches the save during another change waits for it rather than being dropped.");
            Assert.IsFalse(items.Any(item => item is { Kind: WorkspaceItemKind.PullRequest, Number: 5 }));

            async Task Add(string text)
            {
                Assert.IsTrue(window.OpenGoTo(GoToSources.All));
                palette.Query.Text = text;
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == $"Add {text} to Main", window);
                KeyInput.Send(palette.Query, "<CR>");
                await WaitFor(() => !palette.IsVisible, window);
            }
        }
        finally
        {
            links.TrySetResult("""{"closingIssuesReferences":[]}""");
            if (transaction)
                blocker.ExecuteForTesting("ROLLBACK");
            await CloseAsync(window);
        }

        return true;
    }, TestContext.CancellationToken);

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
