using Avalonia.Controls;
using CopilotWorkspaces.Core;
using CopilotWorkspaces.Desktop.Editor;
using CopilotWorkspaces.Desktop.Palette;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CopilotWorkspaces.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    [TestMethod]
    public Task GoToPaletteFiltersSourcesPreviewsAndOpens() => s_session.Dispatch<bool>(async () =>
    {
        var checkout = Directory.CreateTempSubdirectory("goto-checkout").FullName;
        Directory.CreateDirectory(Path.Combine(checkout, "src"));
        Directory.CreateDirectory(Path.Combine(checkout, "docs"));
        File.WriteAllText(Path.Combine(checkout, "src", "Parser.cs"), "class Parser\n{\n    void Parse() { }\n}\n");
        File.WriteAllText(Path.Combine(checkout, "docs", "readme.md"), "# Read me\n\nSecond line.\n");
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]));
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
            ("git", ["ls-files", ..]) => Task.FromResult("src/Parser.cs\0docs/readme.md\0"),
            ("gh", ["pr", "list", ..]) => Task.FromResult(
                """[{"number":1,"title":"Parser cleanup","author":{"login":"a"},"isDraft":false}]"""),
            ("gh", ["issue", "list", ..]) => Task.FromResult(
                """[{"number":3,"title":"Crash on empty input","author":{"login":"c"},"labels":[]}]"""),
            ("gh", ["pr", "view", "1", "--repo", "github.com/org/main", "--json", "body"]) =>
                Task.FromResult("""{"body":"Fixes **the parser** loop."}"""),
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {

            var palette = window.FindControl<GoToPalette>("GoTo")!;
            await WaitFor(() => window.FindControl<Grid>("WorkspacePage")!.IsVisible);
            var rail = window.FindControl<ListBox>("WorkspaceRail")!;
            await WaitFor(() => rail.ContainerFromIndex(0) is not null);
            var start = rail.ContainerFromIndex(0)!;
            start.Focus();

            KeyInput.Send(start, ",f");
            Assert.IsTrue(palette.IsOpen);
            Assert.AreEqual(GoToSources.Files, palette.Sources);
            Assert.IsTrue(palette.Query.IsFocused, "Typing goes straight to the query.");
            KeyInput.Send(palette.Query, "<C-h>");
            Assert.IsTrue(palette.IsOpen && palette.Query.IsFocused, "Window keys don't reach behind the palette.");
            await WaitFor(() => Texts(palette).Count == 2);

            palette.Query.Text = "parcs";
            await WaitFor(() => Texts(palette) is ["src/Parser.cs"]);
            await WaitFor(() => palette.CodePreview.Blocks is [CodeBlock { } code] && code.GetRow(0) == "class Parser");
            Assert.AreEqual("src/Parser.cs", palette.PreviewTitle);

            KeyInput.Send(palette.Query, "<M-p>");
            Assert.AreEqual(GoToSources.Files | GoToSources.PullRequests, palette.Sources);
            palette.Query.Text = "parser cleanup";
            await WaitFor(() => Texts(palette) is ["#1 Parser cleanup"]);
            await WaitFor(() => palette.RichPreview.IsVisible && TextsIn(palette.RichPreview).Any(text => text.Contains("the parser")));
            Assert.AreEqual("org/main pull request #1", palette.PreviewTitle);

            palette.Query.Text = "zzz";
            await WaitFor(() => palette.EmptyText == "No matches.");

            KeyInput.Send(palette.Query, "<Esc>");
            Assert.IsFalse(palette.IsOpen);
            Assert.IsTrue(start.IsFocused, "Closing returns focus to where the palette was opened.");

            KeyInput.Send(start, ",,");
            Assert.AreEqual(GoToSources.All, palette.Sources);
            palette.Query.Text = "parser";
            await WaitFor(() => Texts(palette).FirstOrDefault() == "src/Parser.cs");
            // Enter on a new query as an older rank finishes, before its results can consume the pending open.
            palette.ResultsShown += OpenReadme;
            KeyInput.Send(palette.Query, "<M-p>");
            void OpenReadme()
            {
                palette.ResultsShown -= OpenReadme;
                palette.Query.Text = "readme";
                KeyInput.Send(palette.Query, "<CR>");
            }
            var diff = window.FindControl<DocumentSurface>("Diff")!;
            await WaitFor(() => diff.Blocks is [CodeBlock { Title: "docs/readme.md" }]);
            Assert.IsFalse(palette.IsOpen);
            Assert.AreEqual("docs/readme.md", window.FindControl<TextBlock>("DiffTitle")!.Text);
            KeyInput.Send(diff, "j");
            Assert.AreEqual((checkout, "docs/readme.md", 2), window.CurrentLocalFile(), ",n opens the checkout file at the cursor's line.");

            var title = window.FindControl<TextBlock>("DiffTitle")!;
            var status = window.FindControl<TextBlock>("Status")!;
            var readme = Path.Combine(checkout, "docs", "readme.md");
            var trail = new List<string> { $"opened: {DiagnoseUnsaved(window, diff, status)}" };
            KeyInput.Send(diff, "A");
            KeyInput.Type(diff, "added");
            KeyInput.Send(diff, "<Esc>");
            Assert.AreEqual("added", diff.Blocks[0].GetRow(1));
            Assert.AreEqual("docs/readme.md [+]", title.Text);
            KeyInput.Send(diff, "u");
            Assert.AreEqual("", diff.Blocks[0].GetRow(1));
            Assert.AreEqual("docs/readme.md", title.Text, "Undoing back to the file's text leaves it unmodified.");
            KeyInput.Send(diff, "<C-r>");
            KeyInput.Send(diff, ":w<CR>");
            await WaitFor(() => ReadShared(readme) == "# Read me\nadded\nSecond line.\n");
            await WaitFor(() => title.Text == "docs/readme.md");
            trail.Add($"saved: {DiagnoseUnsaved(window, diff, status)}");

            File.WriteAllText(readme, "Changed elsewhere.\n");
            KeyInput.Send(diff, "x");
            KeyInput.Send(diff, ":w<CR>");
            await WaitFor(() => status.Text?.Contains("changed on disk", StringComparison.Ordinal) == true);
            Assert.AreEqual("Changed elsewhere.\n", File.ReadAllText(readme), "Saving doesn't overwrite changes made on disk.");
            trail.Add($"save refused: {DiagnoseUnsaved(window, diff, status)}");
            KeyInput.Send(diff, ":e<CR>");
            Assert.Contains("unsaved changes", status.Text!);
            KeyInput.Send(diff, ":e!<CR>");
            await WaitFor(() => diff.Blocks is [CodeBlock reloaded] && reloaded.GetRow(0) == "Changed elsewhere.");
            Assert.AreEqual("docs/readme.md", title.Text);

            trail.Add($"reloaded: {DiagnoseUnsaved(window, diff, status)}");
            KeyInput.Send(diff, "dd");
            trail.Add($"deleted: {DiagnoseUnsaved(window, diff, status)}");
            window.Close();
            Assert.IsTrue(window.IsVisible, $"Closing with unsaved changes asks first.\n{string.Join('\n', trail)}");
            Assert.Contains("unsaved changes", status.Text!);
            KeyInput.Send(diff, "o<Esc>");
            window.Close();
            Assert.IsTrue(window.IsVisible, "New edits ask again.");
        }
        finally
        {
            window.Close();
            try { Directory.Delete(checkout, recursive: true); }
            catch (IOException) { }
        }

        return true;

        static string DiagnoseUnsaved(ReviewWindow window, DocumentSurface diff, TextBlock status)
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var open = (System.Collections.IDictionary)typeof(ReviewWindow).GetField("_openFiles", flags)!.GetValue(window)!;
            var discard = typeof(ReviewWindow).GetField("_discardUnsaved", flags)!.GetValue(window);
            var registered = open.Values.Cast<CodeBlock>().ToList();
            var shown = string.Join("; ", diff.Blocks.Select(block => block is CodeBlock code
                ? $"Code#{code.GetHashCode()} registered={registered.Contains(code)} editable={code.IsEditable} dirty={code.IsDirty} "
                    + $"collapsed={code.IsCollapsed} rev={code.Document.Revision}/{code.SavedRevision} text={code.Document.Text.Replace("\n", "\\n")} "
                    + $"file={code.File?.Text.Replace("\n", "\\n")}"
                : block.GetType().Name));
            return $"shown=[{shown}] open=[{string.Join("; ", registered.Select(code => $"Code#{code.GetHashCode()} dirty={code.IsDirty}"))}] "
                + $"unsaved={window.UnsavedFiles.Count()} discard={discard} readOnly={diff.IsReadOnly} editable={diff.EditableFile?.GetHashCode()} "
                + $"mode={diff.Vim.Mode} pending={diff.Vim.IsPending} status={status.Text}";
        }

        static List<string> Texts(GoToPalette palette) =>
            [.. palette.Results.Items.OfType<GoToItem>().Select(item => item.Text)];

        static IEnumerable<string> TextsIn(Control root) =>
            Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(root).OfType<TextBlock>()
                .Select(block => block.Inlines?.Text ?? block.Text ?? "");
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task GoToPaletteShowsItemsListedAfterItOpens() => s_session.Dispatch<bool>(async () =>
    {
        var checkout = Directory.CreateTempSubdirectory("goto-late").FullName;
        var database = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var (seed, main) = WorkspaceCatalog.Empty.AddRepository(
            new RepositoryRecord(Guid.NewGuid(), "github.com", "org", "main", checkout));
        seed = seed.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(main.Id)]));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.Save(seed);
        }

        var issues = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new ReviewService((_, program, args, _) => (program, args) switch
        {
            ("git", ["rev-parse", "--show-toplevel"]) => Task.FromResult(checkout + "\n"),
            ("git", ["remote"]) => Task.FromResult("origin\n"),
            ("git", ["remote", "get-url", "origin"]) => Task.FromResult("https://github.com/org/main.git\n"),
            ("gh", ["pr", "list", ..]) => Task.FromResult("[]"),
            ("gh", ["issue", "list", ..]) => issues.Task,
            _ => Task.FromException<string>(new CommandException($"No {program} {string.Join(' ', args)}")),
        });
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database)) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            await WaitFor(() => window.FindControl<Grid>("WorkspacePage")!.IsVisible);
            Assert.IsTrue(window.OpenGoTo(GoToSources.Issues));
            await WaitFor(() => palette.EmptyText == "No issues in this workspace.");

            issues.SetResult("""[{"number":3,"title":"Crash on empty input","author":{"login":"c"},"labels":[]}]""");
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>().Select(item => item.Text).SequenceEqual(["#3 Crash on empty input"]));
        }
        finally
        {
            issues.TrySetCanceled();
            window.Close();
            try { Directory.Delete(checkout, recursive: true); }
            catch (IOException) { }
        }

        return true;
    }, TestContext.CancellationToken);
}
