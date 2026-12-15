namespace CopilotWorkspaces.Core.Text;

public readonly record struct DocumentLine(int Number, int Offset, int Length, int DelimiterLength);

public sealed class TextSnapshot
{
    private const int LeafSize = 1024;
    private readonly Node? _root;
    private string? _text;

    public TextSnapshot(string text) : this(Build(text, 0, text.Length))
    {
    }

    private TextSnapshot(Node? root) => _root = root;

    public int TextLength => _root?.Length ?? 0;
    public int LineCount => (_root?.Breaks ?? 0) + 1;
    public string Text => Volatile.Read(ref _text) ?? CacheText();

    public char GetCharAt(int offset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(offset, TextLength);
        var node = _root!;
        while (node.Left is { } left)
        {
            if (offset < left.Length)
            {
                node = left;
            }
            else
            {
                offset -= left.Length;
                node = node.Right!;
            }
        }

        return node.Buffer![node.Start + offset];
    }

    public string GetText(int offset, int length)
    {
        ValidateRange(offset, length);
        return string.Create(length, (Snapshot: this, Offset: offset),
            static (span, state) => Copy(state.Snapshot._root, state.Offset, span));
    }

    public TextSnapshot Replace(int offset, int length, string text)
    {
        ValidateRange(offset, length);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(text.Length, int.MaxValue - (TextLength - length));
        var (before, rest) = Split(_root, offset);
        var (_, after) = Split(rest, length);
        return new(Join(Join(before, Build(text, 0, text.Length)), after));
    }

    public DocumentLine GetLineByNumber(int number)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, LineCount);
        var start = number == 1 ? 0 : BreakEnd(_root!, number - 1);
        var end = number == LineCount ? TextLength : BreakEnd(_root!, number);
        var delimiter = 0;
        if (number < LineCount)
        {
            delimiter = end >= 2 && GetCharAt(end - 2) == '\r' && GetCharAt(end - 1) == '\n' ? 2 : 1;
        }

        return new(number, start, end - start - delimiter, delimiter);
    }

    public DocumentLine GetLineByOffset(int offset)
    {
        ValidateRange(offset, 0);
        var breaks = Prefix(_root, offset).Breaks;
        if (offset > 0 && offset < TextLength && GetCharAt(offset - 1) == '\r' && GetCharAt(offset) == '\n')
        {
            breaks--;
        }

        return GetLineByNumber(breaks + 1);
    }

    private void ValidateRange(int offset, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offset, TextLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, TextLength - offset);
    }

    private string CacheText()
    {
        var text = GetText(0, TextLength);
        return Interlocked.CompareExchange(ref _text, text, null) ?? text;
    }

    private static void Copy(Node? node, int offset, Span<char> destination)
    {
        if (destination.IsEmpty)
        {
            return;
        }

        if (node!.Left is not { } left)
        {
            node.Buffer.AsSpan(node.Start + offset, destination.Length).CopyTo(destination);
        }
        else if (offset >= left.Length)
        {
            Copy(node.Right, offset - left.Length, destination);
        }
        else
        {
            var count = Math.Min(destination.Length, left.Length - offset);
            Copy(left, offset, destination[..count]);
            Copy(node.Right, 0, destination[count..]);
        }
    }

    private static Node? Build(string text, int start, int length)
    {
        if (length == 0)
        {
            return null;
        }

        if (length <= LeafSize)
        {
            return new(text, start, length);
        }

        var half = length / 2;
        return new(Build(text, start, half)!, Build(text, start + half, length - half)!);
    }

    private static (Node? Before, Node? After) Split(Node? node, int offset)
    {
        if (offset == 0)
        {
            return (null, node);
        }

        if (offset == node!.Length)
        {
            return (node, null);
        }

        if (node.Left is not { } left)
        {
            return (new(node.Buffer!, node.Start, offset),
                new(node.Buffer!, node.Start + offset, node.Length - offset));
        }

        if (offset < left.Length)
        {
            var split = Split(left, offset);
            return (split.Before, Join(split.After, node.Right));
        }

        var right = Split(node.Right, offset - left.Length);
        return (Join(left, right.Before), right.After);
    }

    private static Node? Join(Node? left, Node? right)
    {
        if (left is null)
        {
            return right;
        }

        if (right is null)
        {
            return left;
        }

        if (left.Height > right.Height + 1)
        {
            return Balance(left.Left!, Join(left.Right, right)!);
        }

        if (right.Height > left.Height + 1)
        {
            return Balance(Join(left, right.Left)!, right.Right!);
        }

        return new(left, right);
    }

    private static Node Balance(Node left, Node right)
    {
        if (left.Height > right.Height + 1)
        {
            var a = left.Left!;
            var b = left.Right!;
            return a.Height >= b.Height
                ? new(a, new(b, right))
                : new(new(a, b.Left!), new(b.Right!, right));
        }

        if (right.Height > left.Height + 1)
        {
            var b = right.Left!;
            var c = right.Right!;
            return c.Height >= b.Height
                ? new(new(left, b), c)
                : new(new(left, b.Left!), new(b.Right!, c));
        }

        return new(left, right);
    }

    private static int BreakEnd(Node node, int number)
    {
        if (node.Left is { } left)
        {
            var joinedBreak = left.EndsWithCr && node.Right!.StartsWithLf;
            if (joinedBreak && number == left.Breaks)
            {
                return left.Length + 1;
            }

            return number <= left.Breaks
                ? BreakEnd(left, number)
                : left.Length + BreakEnd(node.Right!, number - left.Breaks + (joinedBreak ? 1 : 0));
        }

        var span = node.Buffer.AsSpan(node.Start, node.Length);
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] is '\r' or '\n')
            {
                if (span[i] == '\r' && i + 1 < span.Length && span[i + 1] == '\n')
                {
                    i++;
                }

                if (--number == 0)
                {
                    return i + 1;
                }
            }
        }

        throw new InvalidOperationException("The text tree's line index is inconsistent.");
    }

    private static Summary Prefix(Node? node, int length)
    {
        if (node is null || length == 0)
        {
            return default;
        }

        if (length == node.Length)
        {
            return node.Summary;
        }

        if (node.Left is not { } left)
        {
            return Summary.Measure(node.Buffer.AsSpan(node.Start, length));
        }

        return length <= left.Length ? Prefix(left, length)
            : Summary.Combine(left.Summary, Prefix(node.Right, length - left.Length));
    }

    private readonly record struct Summary(int Length, int Breaks, bool StartsWithLf, bool EndsWithCr)
    {
        public static Summary Measure(ReadOnlySpan<char> text)
        {
            var breaks = 0;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] is '\r' or '\n')
                {
                    breaks++;
                    if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        i++;
                    }
                }
            }

            return text.IsEmpty ? default : new(text.Length, breaks, text[0] == '\n', text[^1] == '\r');
        }

        public static Summary Combine(Summary left, Summary right) =>
            left.Length == 0 ? right : right.Length == 0 ? left
            : new(left.Length + right.Length,
                left.Breaks + right.Breaks - (left.EndsWithCr && right.StartsWithLf ? 1 : 0),
                left.StartsWithLf, right.EndsWithCr);
    }

    private sealed class Node
    {
        public Node(string buffer, int start, int length)
        {
            Buffer = buffer;
            Start = start;
            Summary = Summary.Measure(buffer.AsSpan(start, length));
            Height = 1;
        }

        public Node(Node left, Node right)
        {
            Left = left;
            Right = right;
            Summary = Summary.Combine(left.Summary, right.Summary);
            Height = 1 + Math.Max(left.Height, right.Height);
        }

        public string? Buffer { get; }
        public int Start { get; }
        public Node? Left { get; }
        public Node? Right { get; }
        public Summary Summary { get; }
        public int Height { get; }
        public int Length => Summary.Length;
        public int Breaks => Summary.Breaks;
        public bool StartsWithLf => Summary.StartsWithLf;
        public bool EndsWithCr => Summary.EndsWithCr;
    }
}
