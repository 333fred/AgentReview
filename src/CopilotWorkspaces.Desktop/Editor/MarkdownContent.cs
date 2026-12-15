using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using HtmlAgilityPack;
using Markdig;

namespace CopilotWorkspaces.Desktop.Editor;

internal static partial class MarkdownContent
{
    private static readonly MarkdownPipeline s_pipeline = new MarkdownPipelineBuilder()
        .UseEmphasisExtras(Markdig.Extensions.EmphasisExtras.EmphasisExtraOptions.Strikethrough)
        .UsePipeTables()
        .UseTaskLists()
        .UseAutoLinks()
        .Build();

    internal static StackPanel Render(string markdown)
    {
        var document = new HtmlDocument();
        document.LoadHtml(Markdig.Markdown.ToHtml(markdown, s_pipeline));
        return RenderFlow(document.DocumentNode.ChildNodes);
    }

    private static StackPanel RenderFlow(IEnumerable<HtmlNode> nodes, int spacing = 8)
    {
        var panel = new StackPanel { Spacing = spacing };
        SelectableTextBlock? text = null;
        foreach (var node in nodes)
        {
            if (Ignore(node))
                continue;
            var block = RenderBlock(node);
            if (block is not null)
            {
                text = null;
                panel.Children.Add(block);
            }
            else if (text is not null || node is not HtmlTextNode literal || !string.IsNullOrWhiteSpace(literal.Text))
            {
                if (text is null)
                {
                    text = Text();
                    panel.Children.Add(text);
                }
                AppendInline(node, text.Inlines!);
            }
        }
        return panel;
    }

    private static Control? RenderBlock(HtmlNode node) => node.Name switch
    {
        "p" => RenderText(node),
        "div" or "section" or "article" => RenderFlow(node.ChildNodes),
        "h1" or "h2" or "h3" or "h4" or "h5" or "h6" => RenderHeading(node),
        "pre" => new Border
        {
            Classes = { "markdown-code" },
            Child = new SelectableTextBlock
            {
                Classes = { "markdown", "code" },
                Text = WebUtility.HtmlDecode(node.InnerText).ReplaceLineEndings("\n").TrimEnd('\n'),
                TextWrapping = TextWrapping.Wrap,
            },
        },
        "blockquote" => new Border { Classes = { "markdown-quote" }, Child = RenderFlow(node.ChildNodes) },
        "ol" or "ul" => RenderList(node),
        "table" => RenderTable(node),
        "details" => RenderDetails(node),
        "hr" => new Border { Classes = { "markdown-rule" } },
        _ => null,
    };

    private static SelectableTextBlock RenderText(HtmlNode node)
    {
        var text = Text();
        foreach (var child in node.ChildNodes)
            AppendInline(child, text.Inlines!);
        return text;
    }

    private static SelectableTextBlock RenderHeading(HtmlNode node)
    {
        var text = RenderText(node);
        text.Classes.Add("heading");
        text.FontSize = Math.Max(14, 24 - 2 * (node.Name[1] - '0'));
        text.FontWeight = FontWeight.SemiBold;
        return text;
    }

    private static Expander RenderDetails(HtmlNode node)
    {
        var summary = node.ChildNodes.FirstOrDefault(child => child.Name == "summary");
        return new Expander
        {
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            Header = summary is null ? "Details" : HtmlWhitespace().Replace(WebUtility.HtmlDecode(summary.InnerText), " ").Trim(),
            IsExpanded = node.Attributes["open"] is not null,
            Content = RenderFlow(node.ChildNodes.Where(child => child != summary)),
        };
    }

    private static StackPanel RenderList(HtmlNode list)
    {
        var panel = new StackPanel { Spacing = 3 };
        var number = list.GetAttributeValue("start", 1);
        foreach (var item in list.ChildNodes.Where(child => child.Name == "li"))
        {
            var content = RenderFlow(item.ChildNodes);
            var row = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 8 };
            var task = item.ChildNodes.SelectMany<HtmlNode, HtmlNode>(child => child.Name == "p" ? child.ChildNodes : [child])
                .FirstOrDefault(child => child.Name == "input" && child.GetAttributeValue("type", "") == "checkbox");
            var marker = list.Name == "ol" ? (number++).ToString(CultureInfo.InvariantCulture) + "." : "•";
            row.Children.Add(new SelectableTextBlock
            {
                Classes = { "markdown" },
                Text = task is null ? marker : task.Attributes["checked"] is not null ? "☑" : "☐",
            });
            Grid.SetColumn(content, 1);
            row.Children.Add(content);
            panel.Children.Add(row);
        }
        return panel;
    }

    private static Border RenderTable(HtmlNode table)
    {
        var grid = new Grid();
        var rows = table.ChildNodes.SelectMany<HtmlNode, HtmlNode>(child => child.Name is "thead" or "tbody" or "tfoot"
            ? child.ChildNodes : [child]).Where(child => child.Name == "tr");
        foreach (var row in rows)
        {
            var rowIndex = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var columnIndex = 0;
            foreach (var cell in row.ChildNodes.Where(child => child.Name is "th" or "td"))
            {
                if (columnIndex == grid.ColumnDefinitions.Count)
                    grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
                var border = new Border { Classes = { "markdown-cell" }, Child = RenderFlow(cell.ChildNodes) };
                if (cell.Name == "th")
                    border.Classes.Add("header");
                Grid.SetRow(border, rowIndex);
                Grid.SetColumn(border, columnIndex++);
                grid.Children.Add(border);
            }
        }
        return new Border { Classes = { "markdown-table" }, Child = grid };
    }

    private static SelectableTextBlock Text() => new()
    {
        Classes = { "markdown" },
        TextWrapping = TextWrapping.Wrap,
    };

    // HTML is projected onto native controls; attributes never become executable or load resources.
    private static bool Ignore(HtmlNode node) => node.Depth > 128 || node.NodeType == HtmlNodeType.Comment ||
        node.Name is "script" or "style" or "iframe" or "object" or "embed" or "template" or "svg" or "input";

    private static void AppendInline(HtmlNode node, InlineCollection target)
    {
        if (Ignore(node))
            return;
        if (node is HtmlTextNode literal)
        {
            var value = WebUtility.HtmlDecode(HtmlWhitespace().Replace(literal.Text, " "));
            if (target.Count == 0)
                value = value.TrimStart(' ');
            if (value.Length > 0)
                target.Add(new Run(value));
            return;
        }
        if (node.Name == "br")
        {
            target.Add(new LineBreak());
            return;
        }

        Span? span = node.Name switch
        {
            "b" or "strong" => new Span { FontWeight = FontWeight.Bold },
            "i" or "em" => new Span { FontStyle = FontStyle.Italic },
            "s" or "del" or "strike" => new Span { TextDecorations = TextDecorations.Strikethrough },
            "u" => new Span { TextDecorations = TextDecorations.Underline },
            "a" or "code" or "kbd" or "samp" => new Span(),
            _ => null,
        };
        if (span is not null)
        {
            if (node.Name == "a")
                span.Bind(TextElement.ForegroundProperty, new DynamicResourceExtension("Blue"));
            else if (node.Name is "code" or "kbd" or "samp")
            {
                span.Bind(TextElement.FontFamilyProperty, new DynamicResourceExtension("CodeFont"));
                span.Bind(TextElement.BackgroundProperty, new DynamicResourceExtension("Base01"));
            }
            target.Add(span);
        }
        foreach (var child in node.ChildNodes)
            AppendInline(child, span?.Inlines ?? target);

        var label = node.Name == "img" ? WebUtility.HtmlDecode(node.GetAttributeValue("alt", "")) : span?.Inlines.Text;
        if (node.Name == "img" && !string.IsNullOrEmpty(label))
            target.Add(new Run(label));
        if (node.Name is "a" or "img")
        {
            var destination = WebUtility.HtmlDecode(node.GetAttributeValue(node.Name == "a" ? "href" : "src", ""));
            if (!string.IsNullOrEmpty(destination) && destination != label)
                target.Add(new Run(string.IsNullOrEmpty(label) ? destination : $" ({destination})"));
        }
    }

    [GeneratedRegex(@"[ \t\r\n\f]+")]
    private static partial Regex HtmlWhitespace();
}
