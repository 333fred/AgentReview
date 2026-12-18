using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using CopilotWorkspaces.Core;
using CopilotWorkspaces.Core.Editing;
using CopilotWorkspaces.Core.Text;

namespace CopilotWorkspaces.Desktop.Editor;

internal enum DecorationKind
{
    /// <summary>A reference to the symbol under the cursor, as Neovim's <c>LspReferenceText</c> marks it.</summary>
    Reference,
    Error,
    Warning,
    Information,
    Hint,

    /// <summary>A code lens, shown after the end of its line as Neovim does; its message is the lens's title.</summary>
    Lens,

    /// <summary>A snippet placeholder that typing replaces, marked as selected text is.</summary>
    Placeholder,
}

/// <summary>A span of one line of a file that the surface marks.</summary>
internal readonly record struct LineDecoration(int Start, int Length, DecorationKind Kind, string? Message = null);

/// <summary>A scope that sticky scroll can pin, by its zero-based first and last lines.</summary>
internal readonly record struct StickyScope(int Start, int End);

/// <summary>
/// Where the caret is in a file's text: the block showing it, the file's editable buffer when there is one, and the
/// zero-based line and UTF-16 column. For diffs, the line is on the right side.
/// </summary>
internal readonly record struct CodeCaret(SurfaceBlock Block, CodeBlock? File, int Line, int Column);

/// <summary>
/// Code intelligence on the surface: positions in files, edits from language services, decorations such as
/// reference highlights and diagnostics, a card beside the caret, and sticky scroll.
/// </summary>
public sealed partial class DocumentSurface
{
    private static readonly IBrush ReferenceBrush = Brush.Parse("#43556A");
    private static readonly IBrush StickyBrush = Brush.Parse("#252932");
    private static readonly Pen StickyPen = new(Brush.Parse("#1A1D23"));
    private static readonly IBrush ErrorBrush = Brush.Parse("#BF616A");
    private static readonly IBrush WarningBrush = Brush.Parse("#EBCB8B");
    private static readonly IBrush InformationBrush = Brush.Parse("#8FA1B3");
    private static readonly IBrush HintBrush = Brush.Parse("#96B5B4");
    private const int MaximumStickyLines = 6;

    private readonly Dictionary<(object Key, string Layer), IReadOnlyDictionary<int, List<LineDecoration>>> _decorations = [];
    private readonly Dictionary<object, IReadOnlyList<StickyScope>> _scopes = [];
    private Control? _assist;

    /// <summary>Raised when the caret or selection moves, after the surface has caught up with it.</summary>
    internal event Action? CaretMoved;

    /// <summary>Raised when the surface shows other blocks, or a diff gains or loses its file's buffer.</summary>
    internal event Action? BlocksChanged;

    /// <summary>Raised after Insert mode handled a key or typed text in an editable file, with the key or the text.</summary>
    internal event Action<string>? InsertKeyHandled;

    /// <summary>Formats a range of the editable file's lines for <c>gq</c>; false when nothing formats it.</summary>
    internal Func<int, int, bool>? FormatRequested { get; set; }

    /// <summary>Sees each key before the Vim engine does; true when it was consumed, as an open completion list does.</summary>
    internal Func<string, bool>? KeyFilter { get; set; }

    internal bool IsInsertMode => InInsertMode;

    /// <summary>The key decorations and scopes of a block are stored under: its file's buffer when it has one.</summary>
    internal static object DecorationKey(SurfaceBlock block) => block is DiffBlock { File: { } file } ? file : block;

    internal CodeCaret? CaretInCode()
    {
        if (!HasRows)
            return null;
        if (_linesStale)
            RebuildLines();
        var (position, column) = _engineStale ? (_cursor, _cursorColumn) : (_caret, _caretColumn);
        if (position.Block >= _blocks.Count || _blocks[position.Block] is not { IsCollapsed: false } block)
            return null;

        switch (block)
        {
            case CodeBlock code:
                return new(code, code, Math.Min(position.Row, code.RowCount - 1), column);
            case DiffBlock diff when position.Row < diff.Lines.Count && !diff.Lines[position.Row].IsHeader:
                if (ReferenceEquals(diff, EditableDiff) && !_engineStale && _vim is { } engine
                    && _lines[Math.Clamp(engine.Cursor.Line, 0, _lines.Count - 1)] is { Length: FileLine } entry)
                    return new(diff, diff.File, entry.Offset, engine.Cursor.Column);
                var line = diff.Lines[position.Row];
                return ReadSide(diff) != 0 && line.RightNumber is { } number ? new(diff, diff.File, number - 1, column) : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// The Visual selection in the caret's file as zero-based line and column pairs, the end exclusive, or null outside
    /// Visual mode or where rows aren't file lines.
    /// </summary>
    internal ((int Line, int Column) Start, (int Line, int Column) End)? CodeSelection()
    {
        if (_vim is not { IsVisual: true } engine || _engineStale || CaretInCode() is not { } caret)
            return null;
        var (start, end) = engine.Selection;
        if (FileLineOf(caret.Block, start.Line) is not { } first || FileLineOf(caret.Block, end.Line) is not { } last)
            return null;
        return engine.Mode == VimMode.VisualLine ? ((first, 0), (last + 1, 0)) : ((first, start.Column), (last, end.Column + 1));
    }

    private int? FileLineOf(SurfaceBlock block, int line)
    {
        var index = IndexOf(block);
        if (index < 0)
            return null;
        if (block is CodeBlock)
            return line - _blockFirstLine[index];
        return line < _lines.Count && _lines[line] is { Length: FileLine } entry ? entry.Offset : null;
    }

    /// <summary>Moves the caret to a line and column of a file the surface shows, leaving Visual mode.</summary>
    internal bool MoveCaretTo(SurfaceBlock block, int line, int column)
    {
        var index = IndexOf(block);
        if (index < 0)
            return false;
        if (block.IsCollapsed)
        {
            block.IsCollapsed = false;
            ContentChanged(block);
        }

        if (_linesStale)
            RebuildLines();
        VimPosition target;
        if (block is CodeBlock code)
        {
            target = new(_blockFirstLine[index] + Math.Clamp(line, 0, code.RowCount - 1), Math.Max(0, column));
        }
        else if (block is DiffBlock diff && ReferenceEquals(diff, EditableDiff) && _lines[_blockFirstLine[index]].Length == FileLine)
        {
            target = new(_blockFirstLine[index] + Math.Clamp(line, 0, diff.File!.Document.LineCount - 1), Math.Max(0, column));
        }
        else if (block is DiffBlock shown)
        {
            var row = -1;
            for (var candidate = 0; candidate < shown.Lines.Count; candidate++)
            {
                if (shown.Lines[candidate].RightNumber is { } number && number - 1 >= line)
                {
                    row = candidate;
                    break;
                }
            }

            if (row < 0)
                return false;
            if (ReadSide(shown) == 0)
                SwitchReadSide(1);
            target = ToVim(new(index, row), shown.Lines[row].RightNumber == line + 1 ? Math.Max(0, column) : 0);
        }
        else
        {
            return false;
        }

        var engine = Vim;
        _engineDepth++;
        try
        {
            EnsureEngine();
            if (engine.IsVisual)
                engine.Handle("<Esc>");
            engine.Cursor = target;
        }
        finally
        {
            _engineDepth--;
        }

        SyncFromEngine();
        return true;
    }

    /// <summary>Moves the caret within the shown file: the only code block, or the diff of one.</summary>
    internal bool MoveCaretToLine(int line, int column) =>
        _blocks.FirstOrDefault(block => block is CodeBlock or DiffBlock) is { } block && MoveCaretTo(block, line, column);

    /// <summary>
    /// Edits a file's buffer as one undo step, as language services do: through the editor when the surface is editing
    /// it, so its rows, diff, and caret follow, and directly otherwise. Then moves the caret to <paramref name="caret"/>.
    /// </summary>
    internal void EditFile(CodeBlock file, Action<VersionedDocument> edit, int? caret = null) =>
        EditFile(file, edit, caret is null ? null : () => caret);

    /// <param name="caret">Where the caret goes, asked once the edit is made.</param>
    internal void EditFile(CodeBlock file, Action<VersionedDocument> edit, Func<int?>? caret)
    {
        if (!ReferenceEquals(file, EditableFile))
        {
            using var group = file.Document.BeginUndoGroup();
            edit(file.Document);
            return;
        }

        var engine = Vim;
        _engineDepth++;
        try
        {
            EnsureEngine();
            var index = IndexOf(_blocks.First(block => block is CodeBlock or DiffBlock));
            int? before = null;
            if (caret is not null && engine.Cursor.Line - _blockFirstLine[index] + 1 is var number && number >= 1
                && number <= file.Document.LineCount)
            {
                var line = file.Document.GetLineByNumber(number);
                before = line.Offset + Math.Min(engine.Cursor.Column, line.Length);
            }

            int? target = null;
            EditCode(_ =>
            {
                // Undo and redo put the caret back where it was, and where the edit left it.
                using var group = file.Document.BeginUndoGroup(before);
                edit(file.Document);
                target = caret?.Invoke() is { } after ? Math.Clamp(after, 0, file.Document.TextLength) : null;
                if (target is not null)
                    group.CaretAfter = target;
            });
            if (_linesStale)
                RebuildLines();
            if (target is { } offset)
            {
                var line = file.Document.GetLineByOffset(Math.Clamp(offset, 0, file.Document.TextLength));
                engine.Cursor = new(_blockFirstLine[index] + line.Number - 1, offset - line.Offset);
            }
        }
        finally
        {
            _engineDepth--;
        }

        SyncFromEngine();
    }

    /// <summary>Sets or clears one layer of decorations, such as diagnostics, on a file's lines.</summary>
    internal void SetDecorations(object key, string layer, IReadOnlyDictionary<int, List<LineDecoration>>? lines)
    {
        if (lines is null or { Count: 0 })
        {
            if (!_decorations.Remove((key, layer)))
                return;
        }
        else
        {
            _decorations[(key, layer)] = lines;
        }

        OverviewInvalidated();
        InvalidateVisual();
    }

    internal IReadOnlyDictionary<int, List<LineDecoration>>? Decorations(object key, string layer) =>
        _decorations.GetValueOrDefault((key, layer));

    /// <summary>The layer language services put diagnostics in, which the overview ruler also marks.</summary>
    internal const string DiagnosticsLayer = "diagnostics";

    private void AddDiagnosticMarks(List<OverviewMark> marks)
    {
        for (var index = 0; index < _blocks.Count; index++)
        {
            var block = _blocks[index];
            if (block.IsCollapsed || block is not (CodeBlock or DiffBlock)
                || !_decorations.TryGetValue((DecorationKey(block), DiagnosticsLayer), out var lines))
                continue;

            Dictionary<int, int>? rows = null;
            if (block is DiffBlock diff)
            {
                rows = [];
                for (var row = 0; row < diff.Lines.Count; row++)
                {
                    if (diff.Lines[row].RightNumber is { } number)
                        rows.TryAdd(number - 1, row);
                }
            }

            foreach (var (line, decorations) in lines)
            {
                var kind = decorations.Any(decoration => decoration.Kind == DecorationKind.Error) ? OverviewKind.Error
                    : decorations.Any(decoration => decoration.Kind == DecorationKind.Warning) ? OverviewKind.Warning : (OverviewKind?)null;
                if (kind is null)
                    continue;
                var row = rows is null ? line : rows.TryGetValue(line, out var shown) ? shown : -1;
                if (row < 0 || row > LastRow(index))
                    continue;
                var (top, height) = RowExtent(index, row);
                marks.Add(new(index, row, top, height, kind.Value));
            }
        }
    }

    private List<LineDecoration>? LineDecorations(object key, int line)
    {
        List<LineDecoration>? found = null;
        foreach (var ((owner, _), lines) in _decorations)
        {
            if (ReferenceEquals(owner, key) && lines.TryGetValue(line, out var decorations))
                (found ??= []).AddRange(decorations);
        }

        return found;
    }

    /// <summary>The scopes sticky scroll pins for a file, such as its types and members.</summary>
    internal void SetScopes(object key, IReadOnlyList<StickyScope>? scopes)
    {
        if (scopes is null or { Count: 0 })
            _scopes.Remove(key);
        else
            _scopes[key] = scopes;
        InvalidateVisual();
    }

    internal IReadOnlyList<StickyScope>? Scopes(object key) => _scopes.GetValueOrDefault(key);

    /// <summary>Shows a card beside the caret, such as hover information or completions, in place of any other.</summary>
    internal void ShowAssist(Control? content)
    {
        if (ReferenceEquals(_assist, content))
        {
            InvalidateMeasure();
            return;
        }

        if (_assist is not null)
            RemoveChild(_assist);
        _assist = content;
        if (content is not null)
            AddChild(content);
        InvalidateMeasure();
    }

    internal Control? Assist => _assist;

    private void MeasureAssist(Size size) =>
        _assist?.Measure(new Size(Math.Max(120, Math.Min(760, size.Width - 24)), Math.Max(80, Math.Min(380, size.Height * 0.55))));

    private void ArrangeAssist(Size size)
    {
        if (_assist is null)
            return;
        var desired = _assist.DesiredSize;
        var caret = CaretRect() ?? new Rect(Gutter, 0, _characterWidth, LineHeight);
        var below = caret.Bottom + 2;
        var top = below + desired.Height <= size.Height || caret.Y - desired.Height - 2 < 0 ? below : caret.Y - desired.Height - 2;
        var left = Math.Clamp(caret.X - 6, 4, Math.Max(4, size.Width - desired.Width - 4));
        _assist.Arrange(new Rect(left, Math.Max(0, top), desired.Width, desired.Height));
    }

    private void HandledInInsert(string key)
    {
        if (EditableFile is not null)
            InsertKeyHandled?.Invoke(key);
    }

    /// <param name="column">The drawn column of a column of <paramref name="text"/>, and whether it ends a span.</param>
    private void DrawDecorations(DrawingContext context, TextLayout layout, Point origin, string text, int start,
        List<LineDecoration>? decorations, bool underlines, Func<int, bool, int> column)
    {
        if (decorations is null)
            return;
        foreach (var decoration in decorations)
        {
            if (decoration.Kind == DecorationKind.Lens)
                continue;
            var isReference = decoration.Kind is DecorationKind.Reference or DecorationKind.Placeholder;
            if (isReference == underlines)
                continue;
            var length = Math.Max(1, decoration.Length);
            var from = Math.Max(decoration.Start, start) - start;
            var to = Math.Min(decoration.Start + length, start + text.Length + (decoration.Length == 0 ? 1 : 0)) - start;
            if (to <= from && !(underlines && from == text.Length))
                continue;
            if (isReference)
            {
                DrawTextHighlight(context, layout, origin, column(from, false), column(to, true),
                    decoration.Kind == DecorationKind.Placeholder ? SelectionBrush : ReferenceBrush);
                continue;
            }

            var left = origin.X + column(from, false) * _characterWidth;
            var right = origin.X + Math.Max(column(to, true), column(from, false) + 1) * _characterWidth;
            DrawSquiggle(context, left, right, origin.Y + LineHeight - 3, SeverityBrush(decoration.Kind));
        }
    }

    /// <summary>
    /// Neovim's virtual text after the end of a line: the first warning or error's message, then the line's code
    /// lenses, separated by bars.
    /// </summary>
    private void DrawVirtualText(DrawingContext context, double x, double rowY, List<LineDecoration>? decorations, double right)
    {
        if (decorations is null || x >= right)
            return;
        using var clip = context.PushClip(new Rect(x, rowY, Math.Max(0, right - x), LineHeight));
        if (decorations.Where(decoration => decoration.Kind is DecorationKind.Error or DecorationKind.Warning && decoration.Message is not null)
            .OrderBy(decoration => decoration.Kind).FirstOrDefault() is { Message: { } message } shown)
        {
            using var layout = CreateText($"■ {message.Split('\n')[0]}", SeverityBrush(shown.Kind));
            using (context.PushOpacity(0.8))
                layout.Draw(context, new Point(x, rowY));
            x += layout.Width + 2 * _characterWidth;
        }

        var lenses = decorations.Where(decoration => decoration.Kind == DecorationKind.Lens && !string.IsNullOrEmpty(decoration.Message))
            .Select(decoration => decoration.Message!).ToList();
        if (lenses.Count > 0)
        {
            using var layout = CreateText(string.Join(" | ", lenses), InlayBrush);
            layout.Draw(context, new Point(x, rowY));
        }
    }

    private static IBrush SeverityBrush(DecorationKind kind) => kind switch
    {
        DecorationKind.Error => ErrorBrush,
        DecorationKind.Warning => WarningBrush,
        DecorationKind.Information => InformationBrush,
        _ => HintBrush,
    };

    private static void DrawSquiggle(DrawingContext context, double left, double right, double y, IBrush brush)
    {
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(new Point(left, y), false);
            var up = true;
            for (var x = left + 2; x <= right; x += 2)
            {
                path.LineTo(new Point(x, up ? y - 1.5 : y + 0.5));
                up = !up;
            }

            path.EndFigure(false);
        }

        context.DrawGeometry(null, new Pen(brush, 1), geometry);
    }

    /// <summary>
    /// Pins the first lines of the scopes around the caret, or around the top line when the caret is elsewhere, while
    /// those lines are scrolled off the top, as <c>treesitter-context</c> does.
    /// </summary>
    private void RenderSticky(DrawingContext context)
    {
        if (_blocks is not [{ IsCollapsed: false } block] || block is not (CodeBlock or DiffBlock)
            || !_scopes.TryGetValue(DecorationKey(block), out var scopes))
            return;

        var section = GetSectionBounds(0);
        var bodyTop = section.Y + BodyOffset(block);
        if (bodyTop >= 0)
            return;

        // The file line at the top of the view, and how to draw one line of the file.
        int topLine;
        Func<int, (string Text, IReadOnlyList<SyntaxSpan>? Syntax)> lineOf;
        var (x, width) = (section.X, section.Width);
        switch (block)
        {
            case CodeBlock code:
                topLine = (int)Math.Floor(-bodyTop / LineHeight);
                lineOf = line => (code.GetRow(line), code.Syntax?.GetValueOrDefault(line));
                break;
            case DiffBlock diff:
            {
                var tops = DiffTops(diff);
                var row = RowAtVisualLine(tops, (int)Math.Floor(-bodyTop / LineHeight));
                while (row < diff.Lines.Count && diff.Lines[row].RightNumber is null)
                    row++;
                if (row >= diff.Lines.Count)
                    return;
                topLine = diff.Lines[row].RightNumber!.Value - 1;
                if (!diff.IsInline)
                    (x, width) = (x + width / 2, width / 2);
                var rows = new Dictionary<int, int>();
                for (var candidate = 0; candidate < diff.Lines.Count; candidate++)
                {
                    if (diff.Lines[candidate].RightNumber is { } number)
                        rows.TryAdd(number - 1, candidate);
                }

                lineOf = line => diff.File is { } file && line < file.RowCount
                    ? (file.GetRow(line), rows.TryGetValue(line, out var shown) ? diff.Syntax(shown, 1) : null)
                    : rows.TryGetValue(line, out var at) ? (diff.Lines[at].Right, diff.Syntax(at, 1)) : ("", null);
                break;
            }
            default:
                return;
        }

        var focus = CaretInCode() is { } caret && ReferenceEquals(caret.Block, block) && caret.Line >= topLine ? caret.Line : topLine;
        var pinned = new List<StickyScope>();
        for (var pass = 0; pass < MaximumStickyLines; pass++)
        {
            var top = topLine + pinned.Count;
            var line = Math.Max(focus, top);
            var next = scopes.Where(scope => scope.Start < top && scope.End >= line)
                .OrderBy(scope => scope.Start).Take(MaximumStickyLines).ToList();
            if (next.Count == pinned.Count)
                break;
            pinned = next;
        }

        if (pinned.Count == 0)
            return;

        var height = pinned.Count * LineHeight;
        context.FillRectangle(StickyBrush, new Rect(x, 0, width, height));
        context.DrawLine(StickyPen, new Point(x, height - 0.5), new Point(x + width, height - 0.5));
        for (var index = 0; index < pinned.Count; index++)
        {
            var y = index * LineHeight;
            var (text, syntax) = lineOf(pinned[index].Start);
            using var number = CreateText((pinned[index].Start + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), MutedBrush);
            number.Draw(context, new Point(x + Gutter - number.Width - 12, y));
            var shown = text.Length > WindowCharacters ? text[..WindowCharacters] : text;
            using var layout = CreateText(shown.Replace("\t", "    "), ForegroundBrush,
                styles: syntax is { Count: > 0 } ? SyntaxStyles(shown, 0, syntax) : null);
            using (context.PushClip(new Rect(x + Gutter, y, Math.Max(0, width - Gutter), LineHeight)))
                layout.Draw(context, new Point(x + Gutter - (block is CodeBlock ? Offset.X : 0), y));
        }
    }
}
