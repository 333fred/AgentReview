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
    private UndoGroup? _group;

    public event Action<DocumentEdit>? Changed;
    public long Revision => Volatile.Read(ref _state).Revision;
    public int TextLength => Current.TextLength;
    public int LineCount => Current.LineCount;
    public TextSnapshot Current => Volatile.Read(ref _state).Text;
    public bool CanUndo { get { lock (_gate) { return _undo.Count > 0 || _group is { Edits: > 0 }; } } }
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
            _redo.Clear();
            if (_group is { } group)
            {
                group.Record(before.TextLength, offset, length);
            }
            else
            {
                _undo.Push(new(before, after, offset, removed, text, null, null));
            }

            Publish(after, offset, removed, text);
        }
    }

    /// <summary>
    /// Groups the edits made until the returned scope is disposed into one undo step. Groups nest; only the outermost
    /// records a step, and an empty group records nothing.
    /// </summary>
    /// <param name="caretBefore">The caret to restore when the group is undone.</param>
    public UndoGroup BeginUndoGroup(int? caretBefore = null)
    {
        lock (_gate)
        {
            if (_group is { } open)
            {
                open.Depth++;
                return open;
            }

            _group = new(this, Current, caretBefore);
            return _group;
        }
    }

    /// <summary>Undoes the last step and returns the caret recorded before it, if any.</summary>
    public int? Undo()
    {
        lock (_gate)
        {
            VerifyNotNotifying();
            FlushGroup();
            if (_undo.TryPop(out var history))
            {
                _redo.Push(history);
                Publish(history.Before, history.Offset, history.Inserted, history.Removed);
                _group?.Restart(Current, history.CaretBefore);
                return history.CaretBefore;
            }

            return null;
        }
    }

    /// <summary>Redoes the last undone step and returns the caret recorded after it, if any.</summary>
    public int? Redo()
    {
        lock (_gate)
        {
            VerifyNotNotifying();
            FlushGroup();
            if (_redo.TryPop(out var history))
            {
                _undo.Push(history);
                Publish(history.After, history.Offset, history.Removed, history.Inserted);
                _group?.Restart(Current, history.CaretAfter);
                return history.CaretAfter;
            }

            return null;
        }
    }

    /// <summary>Records the open group's edits so far as a step; later edits in the group start a new one.</summary>
    private void FlushGroup()
    {
        if (_group is not { } group || group.Edits == 0)
        {
            return;
        }

        var before = group.Start;
        var after = Current;
        var prefix = group.Prefix;
        var suffix = group.Suffix;
        _undo.Push(new(before, after, prefix, before.GetText(prefix, before.TextLength - suffix - prefix),
            after.GetText(prefix, after.TextLength - suffix - prefix), group.CaretBefore, group.CaretAfter));
        group.Restart(after, group.CaretAfter ?? group.CaretBefore);
    }

    private void EndGroup(UndoGroup group)
    {
        lock (_gate)
        {
            if (_group != group || --group.Depth > 0)
            {
                return;
            }

            FlushGroup();
            _group = null;
        }
    }

    /// <summary>An open undo group; dispose it to record its edits as one step.</summary>
    public sealed class UndoGroup : IDisposable
    {
        private readonly VersionedDocument _owner;

        internal UndoGroup(VersionedDocument owner, TextSnapshot start, int? caretBefore)
        {
            _owner = owner;
            Restart(start, caretBefore);
        }

        internal int Depth { get; set; } = 1;
        internal TextSnapshot Start { get; private set; } = null!;
        internal int Edits { get; private set; }

        // Every edit so far left [0, Prefix) and the last Suffix characters of the group's start text unchanged.
        internal int Prefix { get; private set; }
        internal int Suffix { get; private set; }
        internal int? CaretBefore { get; private set; }

        /// <summary>The caret to restore when the group is redone.</summary>
        public int? CaretAfter { get; set; }

        internal void Record(int lengthBefore, int offset, int removed)
        {
            Prefix = Math.Min(Prefix, offset);
            Suffix = Math.Min(Suffix, lengthBefore - offset - removed);
            Edits++;
        }

        internal void Restart(TextSnapshot start, int? caret)
        {
            Start = start;
            Prefix = Suffix = start.TextLength;
            Edits = 0;
            CaretBefore = caret;
            CaretAfter = null;
        }

        public void Dispose() => _owner.EndGroup(this);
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
    private sealed record History(TextSnapshot Before, TextSnapshot After, int Offset, string Removed, string Inserted,
        int? CaretBefore, int? CaretAfter);
}
