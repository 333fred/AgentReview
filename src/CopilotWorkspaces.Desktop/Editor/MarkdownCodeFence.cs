using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Markup.Xaml.MarkupExtensions;
using CopilotWorkspaces.Core;
using System.Xml;

namespace CopilotWorkspaces.Desktop.Editor;

internal sealed record MarkdownCodeFence(string Path, string Source, SelectableTextBlock Text)
{
    internal static async Task<string?> HighlightAsync(List<MarkdownCodeFence> fences, CancellationToken token)
    {
        if (fences.Count == 0)
            return null;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        var unavailable = new HashSet<string>();
        string? notice = null;
        foreach (var fence in fences)
        {
            if (unavailable.Contains(fence.Path))
                continue;
            try
            {
                var spans = await Task.Run(() => SyntaxHighlighting.TreeSitterAsync(fence.Path, fence.Source, limit.Token), limit.Token);
                limit.Token.ThrowIfCancellationRequested();
                fence.Apply(spans);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return "Some code fences are plain text because syntax highlighting timed out.";
            }
            catch (CommandException error)
            {
                if (error.InnerException is System.ComponentModel.Win32Exception)
                    return "Tree-sitter is unavailable; code fences are shown as plain text.";
                unavailable.Add(fence.Path);
                notice = "Some code fences are plain text because Tree-sitter could not highlight their language.";
            }
            catch (Exception error) when (error is IOException or XmlException or InvalidDataException or UnauthorizedAccessException)
            {
                notice = "Some code fences are plain text because their syntax highlighting could not be read.";
            }
        }
        return notice;
    }

    internal static string? PathFor(string? language) => language?.ToLowerInvariant() switch
    {
        "c#" or "cs" or "csharp" or "c-sharp" => "snippet.cs",
        "js" or "javascript" => "snippet.js",
        "ts" or "typescript" => "snippet.ts",
        "py" or "python" => "snippet.py",
        "sh" or "bash" or "shell" => "snippet.sh",
        "ps1" or "powershell" => "snippet.ps1",
        "json" => "snippet.json",
        "yaml" or "yml" => "snippet.yaml",
        "xml" or "msbuild" or "csproj" or "props" or "targets" => "snippet.xml",
        "html" => "snippet.html",
        "css" => "snippet.css",
        "c" => "snippet.c",
        "cpp" or "c++" => "snippet.cpp",
        "go" => "snippet.go",
        "rust" or "rs" => "snippet.rs",
        "java" => "snippet.java",
        "sql" => "snippet.sql",
        _ => null,
    };

    internal void Apply(IReadOnlyDictionary<int, List<SyntaxSpan>> styles)
    {
        if (styles.Count == 0)
            return;

        var inlines = new InlineCollection();
        var lines = Source.Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            if (index > 0)
                inlines.Add(new Run("\n"));
            var line = lines[index];
            var offset = 0;
            if (styles.TryGetValue(index, out var spans))
            {
                foreach (var span in spans)
                {
                    if (span.Start < offset || span.Start > line.Length || span.Length <= 0 || span.Length > line.Length - span.Start)
                        continue;
                    if (span.Start > offset)
                        inlines.Add(new Run(line[offset..span.Start]));
                    offset = span.Start + span.Length;
                    var run = new Run(line[span.Start..offset]);
                    run.Bind(TextElement.ForegroundProperty, new DynamicResourceExtension(span.Kind switch
                    {
                        SyntaxKind.Comment => "Base04",
                        SyntaxKind.Keyword => "Magenta",
                        SyntaxKind.String => "Green",
                        SyntaxKind.Type => "Yellow",
                        SyntaxKind.Function => "Blue",
                        SyntaxKind.Property => "Cyan",
                        _ => "Orange",
                    }));
                    inlines.Add(run);
                }
            }
            if (offset < line.Length)
                inlines.Add(new Run(line[offset..]));
        }

        var start = Text.SelectionStart;
        var end = Text.SelectionEnd;
        Text.Text = null;
        Text.Inlines = inlines;
        Text.SelectionStart = start;
        Text.SelectionEnd = end;
    }
}
