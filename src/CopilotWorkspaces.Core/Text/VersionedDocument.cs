namespace CopilotWorkspaces.Core.Text;

public sealed record DocumentSnapshot(Guid DocumentId, long Revision, TextSnapshot Text);
public sealed record DocumentEdit(DocumentSnapshot Snapshot, int Offset, string RemovedText, string InsertedText);

public sealed class VersionedDocument(string text)
{
    private readonly object _gate = new();
    private readonly Guid _id = Guid.NewGuid();
    private readonly Stack<History> _undo = new();
    private readonly Stack<History> _redo = new();
    private State _state = new(new(text), 0);
    private bool _notifying;

    public event Action<DocumentEdit>? Changed;
    public long Revision => Volatile.Read(ref _state).Revision;
    public int TextLength => Current.TextLength;
    public int LineCount => Current.LineCount;
    public TextSnapshot Current => Volatile.Read(ref _state).Text;
    public bool CanUndo { get { lock (_gate) { return _undo.Count > 0; } } }
    public bool CanRedo { get { lock (_gate) { return _redo.Count > 0; } } }
    public string Text
    {
        get => Current.Text;
        set
        {
            lock (_gate)
            {
                Replace(0, TextLength, value);
            }
        }
    }

    public DocumentSnapshot CaptureSnapshot()
    {
        var state = Volatile.Read(ref _state);
        return new(_id, state.Revision, state.Text);
    }

    public bool IsCurrent(DocumentSnapshot snapshot)
    {
        var state = Volatile.Read(ref _state);
        return snapshot.DocumentId == _id && snapshot.Revision == state.Revision
            && ReferenceEquals(snapshot.Text, state.Text);
    }

    public DocumentLine GetLineByNumber(int number) => Current.GetLineByNumber(number);
    public DocumentLine GetLineByOffset(int offset) => Current.GetLineByOffset(offset);
    public string GetText(int offset, int length) => Current.GetText(offset, length);
    public char GetCharAt(int offset) => Current.GetCharAt(offset);
    public void Insert(int offset, string text) => Replace(offset, 0, text);

    public void Replace(int offset, int length, string text)
    {
        lock (_gate)
        {
            VerifyNotNotifying();
            var before = Current;
            var after = before.Replace(offset, length, text);
            if (length == 0 && text.Length == 0)
            {
                return;
            }

            var removed = before.GetText(offset, length);
            _undo.Push(new(before, after, offset, removed, text));
            _redo.Clear();
            Publish(after, offset, removed, text);
        }
    }

    public void Undo()
    {
        lock (_gate)
        {
            VerifyNotNotifying();
            if (_undo.TryPop(out var history))
            {
                _redo.Push(history);
                Publish(history.Before, history.Offset, history.Inserted, history.Removed);
            }
        }
    }

    public void Redo()
    {
        lock (_gate)
        {
            VerifyNotNotifying();
            if (_redo.TryPop(out var history))
            {
                _undo.Push(history);
                Publish(history.After, history.Offset, history.Removed, history.Inserted);
            }
        }
    }

    private void VerifyNotNotifying()
    {
        if (_notifying)
        {
            throw new InvalidOperationException("Document edits cannot be nested inside change notifications.");
        }
    }

    private void Publish(TextSnapshot text, int offset, string removed, string inserted)
    {
        // Undo reuses the rope, but not its version: an old analysis result must stay stale.
        var revision = Revision + 1;
        Volatile.Write(ref _state, new(text, revision));
        _notifying = true;
        try
        {
            Changed?.Invoke(new(new(_id, revision, text), offset, removed, inserted));
        }
        finally
        {
            _notifying = false;
        }
    }

    private sealed record State(TextSnapshot Text, long Revision);
    private sealed record History(TextSnapshot Before, TextSnapshot After, int Offset, string Removed, string Inserted);
}
