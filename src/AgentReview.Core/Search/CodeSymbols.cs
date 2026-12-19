using System.Runtime.CompilerServices;

namespace AgentReview.Core.Search;

/// <summary>A declaration found in a source file. <see cref="Line"/> is zero-based.</summary>
public sealed record CodeSymbol(string Name, string Kind, string Path, int Line);

/// <summary>Symbols from a batch of files, and how many files in it couldn't be read.</summary>
public sealed record CodeSymbolBatch(IReadOnlyList<CodeSymbol> Symbols, int Skipped);

/// <summary>Finds declarations with the Tree-sitter CLI and an app-owned query, so only names are captured.</summary>
public static class CodeSymbols
{
    private const int BatchSize = 400;

    private const string CSharpQuery = """
        (namespace_declaration name: (_) @namespace)
        (file_scoped_namespace_declaration name: (_) @namespace)
        (class_declaration name: (identifier) @class)
        (struct_declaration name: (identifier) @struct)
        (interface_declaration name: (identifier) @interface)
        (enum_declaration name: (identifier) @enum)
        (record_declaration name: (identifier) @record)
        (delegate_declaration name: (identifier) @delegate)
        (method_declaration name: (identifier) @method)
        (constructor_declaration name: (identifier) @constructor)
        (property_declaration name: (identifier) @property)
        (enum_member_declaration name: (identifier) @enum_member)
        (field_declaration (variable_declaration (variable_declarator name: (identifier) @field)))
        (event_field_declaration (variable_declaration (variable_declarator name: (identifier) @event)))
        """;

    public static bool Supports(string path) => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    /// <summary>Symbols in unsaved or remote text, reported against <paramref name="path"/>.</summary>
    public static async Task<IReadOnlyList<CodeSymbol>> ForTextAsync(
        string path, string text, CancellationToken cancellationToken)
    {
        if (!Supports(path))
        {
            return [];
        }

        var temp = Directory.CreateTempSubdirectory("agent-review-symbols-");
        try
        {
            var name = System.IO.Path.GetFileName(path);
            await File.WriteAllTextAsync(System.IO.Path.Combine(temp.FullName, name), text, cancellationToken)
                .ConfigureAwait(false);
            var query = System.IO.Path.Combine(temp.FullName, "symbols.scm");
            await File.WriteAllTextAsync(query, CSharpQuery, cancellationToken).ConfigureAwait(false);
            var output = await CommandRunner.RunAsync(temp.FullName, "tree-sitter",
                ["query", "--captures", query, name], cancellationToken).ConfigureAwait(false);
            return [.. Parse(output).Select(symbol => symbol with { Path = path })];
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Symbols in checkout files, a batch at a time. Paths are relative to <paramref name="root"/>; links and paths
    /// outside it are skipped. Throws when a whole batch fails, which means Tree-sitter or its grammar isn't usable.
    /// </summary>
    public static async IAsyncEnumerable<CodeSymbolBatch> ForFilesAsync(
        string root, IEnumerable<string> relativePaths, [EnumeratorCancellation] CancellationToken cancellationToken,
        RunCommand? run = null)
    {
        run ??= CommandRunner.RunAsync;
        var temp = Directory.CreateTempSubdirectory("agent-review-symbols-");
        try
        {
            var query = System.IO.Path.Combine(temp.FullName, "symbols.scm");
            await File.WriteAllTextAsync(query, CSharpQuery, cancellationToken).ConfigureAwait(false);
            var list = System.IO.Path.Combine(temp.FullName, "paths.txt");
            foreach (var candidates in relativePaths.Where(Supports).Chunk(BatchSize))
            {
                var batch = candidates.Where(path => CheckoutPaths.Resolve(root, path) is not null).ToArray();
                var skipped = candidates.Length - batch.Length;
                if (batch.Length == 0)
                {
                    yield return new([], skipped);
                    continue;
                }

                await File.WriteAllLinesAsync(list, batch, cancellationToken).ConfigureAwait(false);
                string? output = null;
                CommandException? failure = null;
                try
                {
                    output = await run(root, "tree-sitter",
                        ["query", "--captures", query, "--paths", list], cancellationToken).ConfigureAwait(false);
                }
                catch (CommandException error)
                {
                    failure = error;
                }

                if (failure is not null)
                {
                    // One unreadable file fails its whole batch, so retry the files one at a time to find it.
                    var symbols = new List<CodeSymbol>();
                    var failed = 0;
                    foreach (var path in batch)
                    {
                        try
                        {
                            symbols.AddRange(Parse(await run(root, "tree-sitter",
                                ["query", "--captures", query, path], cancellationToken).ConfigureAwait(false)));
                        }
                        catch (CommandException)
                        {
                            failed++;
                        }
                    }

                    if (failed == batch.Length)
                    {
                        throw new CommandException(failure.Message, failure);
                    }

                    yield return new(symbols, skipped + failed);
                    continue;
                }

                yield return new(Parse(output!), skipped);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Reads <c>tree-sitter query --captures</c> output: an unindented path line, then one indented line per capture
    /// such as <c>pattern: 2, capture: 1 - class, start: (3, 12), end: (3, 20), text: `Name`</c>.
    /// </summary>
    internal static IReadOnlyList<CodeSymbol> Parse(string output)
    {
        var symbols = new List<CodeSymbol>();
        string? path = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            if (!char.IsWhiteSpace(line[0]))
            {
                path = line.Replace('\\', '/');
                continue;
            }

            if (path is null)
            {
                continue;
            }

            var capture = line.IndexOf("capture: ", StringComparison.Ordinal);
            var dash = capture < 0 ? -1 : line.IndexOf(" - ", capture, StringComparison.Ordinal);
            var kindEnd = dash < 0 ? -1 : line.IndexOf(", start: (", dash, StringComparison.Ordinal);
            var textStart = kindEnd < 0 ? -1 : line.IndexOf("text: `", kindEnd, StringComparison.Ordinal);
            if (textStart < 0 || line[^1] != '`')
            {
                continue;
            }

            var rowStart = kindEnd + ", start: (".Length;
            var comma = line.IndexOf(',', rowStart);
            if (comma < 0 || !int.TryParse(line.AsSpan(rowStart, comma - rowStart), out var row))
            {
                continue;
            }

            var name = line[(textStart + "text: `".Length)..^1];
            symbols.Add(new CodeSymbol(name, line[(dash + 3)..kindEnd], path, row));
        }

        return symbols;
    }
}
