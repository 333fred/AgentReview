using CopilotWorkspaces.Core.Text;

namespace CopilotWorkspaces.Core.Editing;

/// <summary>Lets a <see cref="VimEngine"/> edit a <see cref="VersionedDocument"/>, keeping the document's line breaks.</summary>
public sealed class VimDocumentBuffer(VersionedDocument document, bool isReadOnly = false) : IVimBuffer
{
    private VersionedDocument.UndoGroup? _change;

    public VersionedDocument Document { get; } = document;

    public bool IsReadOnly { get; set; } = isReadOnly;

    public int LineCount => Document.LineCount;

    public string GetLine(int line)
    {
        var info = Document.GetLineByNumber(line + 1);
        return Document.GetText(info.Offset, info.Length);
    }

    /// <summary>The line break that inserted text uses: the document's first one, or <c>\n</c>.</summary>
    public string NewLine => Document.LineCount > 1 && Document.GetLineByNumber(1).DelimiterLength == 2 ? "\r\n" : "\n";

    public int ToOffset(VimPosition position)
    {
        if (position.Line >= Document.LineCount)
            return Document.TextLength;

        var info = Document.GetLineByNumber(Math.Max(0, position.Line) + 1);
        return info.Offset + Math.Clamp(position.Column, 0, info.Length);
    }

    public VimPosition ToPosition(int offset)
    {
        offset = Math.Clamp(offset, 0, Document.TextLength);
        var info = Document.GetLineByOffset(offset);
        return new(info.Number - 1, Math.Min(offset - info.Offset, info.Length));
    }

    public void Replace(VimPosition start, VimPosition end, string text)
    {
        if (IsReadOnly)
            throw new InvalidOperationException("The buffer is read-only.");
        var from = ToOffset(start);
        var to = Math.Max(from, ToOffset(end));
        var newLine = NewLine;
        if (newLine != "\n")
            text = text.Replace("\n", newLine, StringComparison.Ordinal);
        Document.Replace(from, to - from, text);
    }

    public IDisposable BeginChange(VimPosition caret)
    {
        var group = Document.BeginUndoGroup(ToOffset(caret));
        var outer = _change;
        _change = group;
        return new Change(this, group, outer);
    }

    public void SetChangeCaret(VimPosition caret)
    {
        if (_change is { } change)
            change.CaretAfter = ToOffset(caret);
    }

    public bool Undo(out VimPosition? caret)
    {
        caret = null;
        if (IsReadOnly || !Document.CanUndo)
            return false;
        caret = Document.Undo() is { } offset ? ToPosition(offset) : null;
        return true;
    }

    public bool Redo(out VimPosition? caret)
    {
        caret = null;
        if (IsReadOnly || !Document.CanRedo)
            return false;
        caret = Document.Redo() is { } offset ? ToPosition(offset) : null;
        return true;
    }

    private sealed class Change(VimDocumentBuffer owner, VersionedDocument.UndoGroup group, VersionedDocument.UndoGroup? outer) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            owner._change = outer;
            group.Dispose();
        }
    }
}
