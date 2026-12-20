using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;
using AgentReview.Core.Text;

namespace AgentReview.Desktop.Editor;

/// <summary>Text shown within a line that isn't in the file, such as an inlay hint, before the character at its column.</summary>
internal readonly record struct Inlay(int Column, string Text);

/// <summary>
/// Inlays in code files' lines, as Neovim draws inlay hints: muted text between the characters, which the caret,
/// selection, and edits pass over as if it weren't there.
/// </summary>
public sealed partial class DocumentSurface
{
    private static readonly IBrush InlayBrush = Brush.Parse("#8C96A6");
    private static readonly IBrush InlayBackground = Brush.Parse("#2B313B");

    private readonly Dictionary<object, IReadOnlyDictionary<int, IReadOnlyList<Inlay>>> _inlays = [];

    /// <summary>Sets or clears a file's inlays, by zero-based line, each line's in column order.</summary>
    internal void SetInlays(object key, IReadOnlyDictionary<int, IReadOnlyList<Inlay>>? lines)
    {
        if (lines is null or { Count: 0 })
        {
            if (!_inlays.Remove(key))
                return;
        }
        else
        {
            _inlays[key] = lines;
        }

        ClearLayouts();
        // Inlays widen their lines, and the view scrolls as far as the widest.
        RebuildHeights();
    }

    /// <summary>The most columns a file's inlays add to one line.</summary>
    private int InlayColumns(CodeBlock code) =>
        _inlays.TryGetValue(code, out var lines) ? lines.Values.Select(inlays => inlays.Sum(inlay => inlay.Text.Length)).DefaultIfEmpty(0).Max() : 0;

    internal IReadOnlyDictionary<int, IReadOnlyList<Inlay>>? Inlays(object key) => _inlays.GetValueOrDefault(key);

    private IReadOnlyList<Inlay>? InlaysOn(CodeBlock code, int row) =>
        _inlays.TryGetValue(code, out var lines) && lines.TryGetValue(row, out var inlays) && inlays.Count > 0 ? inlays : null;

    private IReadOnlyDictionary<int, IReadOnlyList<Inlay>>? DiffInlays(DiffBlock diff) =>
        !_readOnly && _blocks is [DiffBlock { IsEditable: true } only] && ReferenceEquals(diff, only)
            ? Inlays(diff.File!) : null;

    private IReadOnlyList<Inlay>? DiffInlaysOn(DiffBlock diff, int row, int side) =>
        side is 1 or InlineSide ? DiffBlock.RightInlays(diff.Lines[row], DiffInlays(diff),
            side == InlineSide ? DiffInlineColumns(diff, Viewport.Width) : DiffColumns(diff, Viewport.Width)) : null;

    private static InlayLine? SegmentInlays(string segment, int start, int lineLength, IReadOnlyList<Inlay>? inlays) =>
        inlays is null ? null : new InlayLine(segment, start, inlays, includeEnd: start + segment.Length == lineLength);

    /// <summary>How many columns the inlays before <paramref name="column"/> take, and those at it unless it's an end.</summary>
    private static int InlayWidth(IReadOnlyList<Inlay>? inlays, int column, bool end = false)
    {
        var width = 0;
        foreach (var inlay in inlays ?? [])
        {
            if (inlay.Column < column || inlay.Column == column && !end)
                width += inlay.Text.Length;
        }

        return width;
    }

    /// <summary>
    /// One drawn window of a line with the inlays inside it: where each falls among the window's display columns,
    /// and how columns map between the line's own text and the text drawn.
    /// </summary>
    private sealed class InlayLine
    {
        private readonly List<(int Display, string Text)> _inserted = [];

        public InlayLine(string text, int start, IReadOnlyList<Inlay> inlays, bool includeEnd = true)
        {
            Text = text;
            foreach (var inlay in inlays)
            {
                if (inlay.Column >= start && (inlay.Column < start + text.Length || includeEnd && inlay.Column == start + text.Length))
                    _inserted.Add((DisplayColumn(text, inlay.Column - start), inlay.Text));
            }
        }

        public string Text { get; }

        /// <summary>The display column, among drawn columns, of a column of <see cref="Text"/>.</summary>
        public int Map(int column, bool end = false) => Shift(DisplayColumn(Text, column), end);

        /// <summary>Moves a display column of the text alone past the inlays drawn before it.</summary>
        public int Shift(int display, bool end = false)
        {
            var shifted = display;
            foreach (var (at, text) in _inserted)
            {
                if (at < display || at == display && !end)
                    shifted += text.Length;
            }

            return shifted;
        }

        /// <summary>The display column of the text alone at a drawn column; within an inlay, the column it's before.</summary>
        public int Unmap(int drawn)
        {
            var removed = 0;
            foreach (var (at, text) in _inserted)
            {
                var inlayStart = at + removed;
                if (drawn < inlayStart)
                    break;
                if (drawn < inlayStart + text.Length)
                    return at;
                removed += text.Length;
            }

            return drawn - removed;
        }

        /// <summary>Inserts each inlay's text, or as many spaces, into display text of the line alone.</summary>
        public string Splice(string display, bool blank)
        {
            var builder = new System.Text.StringBuilder(display.Length + _inserted.Sum(inlay => inlay.Text.Length));
            var copied = 0;
            foreach (var (at, text) in _inserted)
            {
                var to = Math.Min(at, display.Length);
                builder.Append(display, copied, to - copied).Append(blank ? new string(' ', text.Length) : text);
                copied = to;
            }

            return builder.Append(display, copied, display.Length - copied).ToString();
        }

        /// <summary>Drawn spans of each inlay.</summary>
        public IEnumerable<(int Start, int Length)> Spans()
        {
            var added = 0;
            foreach (var (at, text) in _inserted)
            {
                yield return (at + added, text.Length);
                added += text.Length;
            }
        }

        /// <summary>Syntax styles for the text alone, moved and split around the inlays, plus the inlays' own.</summary>
        public List<ValueSpan<TextRunProperties>> Styles(List<ValueSpan<TextRunProperties>>? syntax, TextRunProperties inlay)
        {
            var styles = new List<ValueSpan<TextRunProperties>>();
            foreach (var span in syntax ?? [])
            {
                var from = span.Start;
                // Several inlays at one column split the span there once.
                foreach (var at in _inserted.Select(inserted => inserted.Display).Distinct()
                    .Where(at => at > span.Start && at < span.Start + span.Length))
                {
                    styles.Add(new(Shift(from), Shift(at, end: true) - Shift(from), span.Value));
                    from = at;
                }

                var end = span.Start + span.Length;
                if (end > from)
                    styles.Add(new(Shift(from), Shift(end, end: true) - Shift(from), span.Value));
            }

            styles.AddRange(Spans().Select(drawn => new ValueSpan<TextRunProperties>(drawn.Start, drawn.Length, inlay)));
            styles.Sort((left, right) => left.Start.CompareTo(right.Start));
            return styles;
        }
    }

    private TextRunProperties InlayRun() => new GenericTextRunProperties(_codeFont, 13, foregroundBrush: InlayBrush);
}
