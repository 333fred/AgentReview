using CopilotWorkspaces.Core.Search;

namespace CopilotWorkspaces.Core.Tests;

[TestClass]
public sealed class CodeSymbolsTests
{
    [TestMethod]
    public void ParsesCapturesPerFile()
    {
        var output = """
            src\A.cs
                pattern:  1, capture: 0 - namespace, start: (0, 10), end: (0, 32), text: `Copilot.Core`
                pattern:  6, capture: 5 - record, start: (11, 21), end: (11, 37), text: `RepositoryRecord`
            src\B.cs
                pattern:  8, capture: 7 - method, start: (24, 16), end: (24, 22), text: `Equals`
                pattern:  8, capture: 7 - method, start: (1, 1), end: (2, 0), text: `Broken
            """;

        var symbols = CodeSymbols.Parse(output);

        CollectionAssert.AreEqual(
            new[]
            {
                new CodeSymbol("Copilot.Core", "namespace", "src/A.cs", 0),
                new CodeSymbol("RepositoryRecord", "record", "src/A.cs", 11),
                new CodeSymbol("Equals", "method", "src/B.cs", 24),
            },
            symbols.ToArray());
    }

    [TestMethod]
    public async Task FindsDeclarationsWithTheTreeSitterCli()
    {
        IReadOnlyList<CodeSymbol> symbols;
        try
        {
            symbols = await CodeSymbols.ForTextAsync("src/Shapes.cs", """
                namespace Geometry;

                public sealed class Circle
                {
                    private readonly double _radius;
                    public double Area => 3.14 * _radius * _radius;
                    public Circle(double radius) => _radius = radius;
                    public void Scale(double factor) { }
                }
                """, TestContext.CancellationToken);
        }
        catch (CommandException error) when (error.Message.StartsWith("Couldn't start", StringComparison.Ordinal))
        {
            Assert.Inconclusive("The Tree-sitter CLI isn't installed.");
            return;
        }

        CollectionAssert.AreEqual(
            new[] { "namespace Geometry", "class Circle", "field _radius", "property Area", "constructor Circle", "method Scale" },
            symbols.Select(symbol => $"{symbol.Kind} {symbol.Name}").ToArray());
        Assert.IsTrue(symbols.All(symbol => symbol.Path == "src/Shapes.cs"));
        Assert.AreEqual(7, symbols.Single(symbol => symbol.Name == "Scale").Line);
    }

    [TestMethod]
    public async Task RetriesAFailedBatchFileByFileAndCountsWhatItSkipped()
    {
        var root = Directory.CreateTempSubdirectory("symbols-test-").FullName;
        try
        {
            RunCommand run = (_, _, arguments, _) =>
                arguments.Contains("--paths") || arguments[^1] == "Bad.cs"
                    ? throw new CommandException("Parse error")
                    : Task.FromResult($"{arguments[^1]}\n    pattern: 1, capture: 0 - class, start: (2, 0), end: (2, 4), text: `Good`\n");

            var batches = new List<CodeSymbolBatch>();
            await foreach (var batch in CodeSymbols.ForFilesAsync(root, ["Good.cs", "Bad.cs", "notes.md"],
                TestContext.CancellationToken, run))
                batches.Add(batch);

            var only = batches.Single();
            Assert.AreEqual(1, only.Skipped);
            Assert.AreEqual(new CodeSymbol("Good", "class", "Good.cs", 2), only.Symbols.Single());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ReportsATreeSitterThatCantRunAtAll()
    {
        var root = Directory.CreateTempSubdirectory("symbols-test-").FullName;
        try
        {
            RunCommand run = (_, _, _, _) => throw new CommandException("Couldn't start tree-sitter");
            await Assert.ThrowsExactlyAsync<CommandException>(async () =>
            {
                await foreach (var _ in CodeSymbols.ForFilesAsync(root, ["A.cs", "B.cs"], TestContext.CancellationToken, run))
                {
                }
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    public TestContext TestContext { get; set; } = null!;
}
