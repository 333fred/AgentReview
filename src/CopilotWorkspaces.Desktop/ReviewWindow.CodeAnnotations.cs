using System.Text.Json;
using Avalonia.Threading;
using CopilotWorkspaces.Core;
using CopilotWorkspaces.Core.Language;
using CopilotWorkspaces.Core.Text;
using CopilotWorkspaces.Desktop.Editor;
using CopilotWorkspaces.Desktop.Input;

namespace CopilotWorkspaces.Desktop;

/// <summary>
/// The rest of a language server's services in a trusted checkout: inlay hints, call and type hierarchies,
/// formatting, and snippet completions with tabstops.
/// </summary>
public sealed partial class ReviewWindow
{
    private const string SnippetLayer = "snippet";

    private readonly HashSet<CodeBlock> _annotationsDue = [];
    private readonly Dictionary<CodeBlock, CancellationTokenSource> _annotationRequests = [];
    private readonly Dictionary<CodeBlock, Action<DocumentEdit>> _annotationTrackers = [];
    private DispatcherTimer? _annotationsTimer;
    private CancellationTokenSource? _typeFormatting;
    private SnippetSession? _snippet;

    /// <summary>Whether inlay hints are shown; off by default, as in Neovim, until <c>,ch</c> turns them on.</summary>
    private bool _showInlayHints;

    private static void MapAnnotationKeys()
    {
        void Map(string keys, string description, Func<ReviewWindow, bool> run) =>
            KeyMap.Map<Avalonia.Controls.Control>("code", keys, description, (_, request) => WindowOf(request) is { } window && run(window));

        Map(",cf", "Format document", window => window.FormatDocument());
        Map("<S-A-f>", "Format document", window => window.FormatDocument());
        Map(",ci", "Incoming calls", window => window.ShowHierarchy(calls: true, up: true));
        Map(",co", "Outgoing calls", window => window.ShowHierarchy(calls: true, up: false));
        Map(",ct", "Supertypes", window => window.ShowHierarchy(calls: false, up: true));
        Map(",cT", "Subtypes", window => window.ShowHierarchy(calls: false, up: false));
        Map(",ch", "Toggle inlay hints", window => window.ToggleInlayHints());
    }

    // ---- Inlay hints ----

    private void AnnotateSoon(CodeBlock buffer)
    {
        if (!_showInlayHints)
            return;
        _annotationsDue.Add(buffer);
        Restart(ref _annotationsTimer, 700, AnnotateDue);
    }

    private void AnnotateShown()
    {
        if (!_showInlayHints)
            return;
        foreach (var buffer in ShownBuffers())
            _annotationsDue.Add(buffer);
        AnnotateDue();
    }

    private void AnnotateDue()
    {
        var due = _annotationsDue.ToList();
        _annotationsDue.Clear();
        if (!_showInlayHints)
            return;
        foreach (var buffer in due)
        {
            // Hints draw in files' own views, not in diffs.
            if (buffer.File is not { } file || !_languages.IsTrusted(file.Root) || LanguageServerDefinition.For(file.FullPath) is null
                || !EditorSurfaces.Any(surface => surface.Blocks.Contains(buffer)))
                continue;
            _ = AnnotateAsync(buffer, file.Root, file.FullPath);
        }
    }

    private async Task AnnotateAsync(CodeBlock buffer, string root, string full)
    {
        if (_annotationRequests.Remove(buffer, out var previous))
            previous.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_goToLifetime.Token);
        _annotationRequests[buffer] = request;
        var token = request.Token;
        try
        {
            if (await _languages.WorkspaceAsync(root, full, token) is not { } workspace)
                return;
            Bind(new(workspace, full, Loose: false));
            if (!_showInlayHints || !workspace.Ready.IsCompletedSuccessfully || !LanguageFeatures.Supports(workspace, "inlayHintProvider"))
                return;
            var document = buffer.Document;
            var revision = document.Revision;
            var last = document.GetLineByNumber(document.LineCount);
            var range = new TextRange(new(0, 0), new(document.LineCount - 1, last.Length));
            TrackAnnotations(buffer);
            var hints = await LanguageFeatures.InlayHintsAsync(workspace, full, range, token);
            // An edit since asking marks the file due again, and that pass's answer is the one to show.
            if (_showInlayHints && !token.IsCancellationRequested && document.Revision == revision && !_closed)
                ShowInlayHints(buffer, hints);
        }
        catch (Exception error) when (error is OperationCanceledException or CommandException or IOException or JsonException
            or InvalidDataException or ObjectDisposedException)
        {
            // The next edit or refresh asks again.
        }
        finally
        {
            if (_annotationRequests.TryGetValue(buffer, out var current) && ReferenceEquals(current, request))
                _annotationRequests.Remove(buffer);
        }
    }

    private void ShowInlayHints(CodeBlock buffer, IReadOnlyList<InlayHintInfo> hints)
    {
        var lines = new Dictionary<int, IReadOnlyList<Inlay>>();
        foreach (var line in hints.GroupBy(hint => hint.Position.Line))
        {
            lines[line.Key] = [.. line.OrderBy(hint => hint.Position.Character).Select(hint => new Inlay(hint.Position.Character,
                (hint.PaddingLeft ? " " : "") + hint.Label + (hint.PaddingRight ? " " : "")))];
        }

        SetInlaysEverywhere(buffer, lines);
    }

    /// <summary>Moves a file's inlay hints with its edits until the server's next answer replaces them.</summary>
    private void TrackAnnotations(CodeBlock buffer)
    {
        if (_annotationTrackers.ContainsKey(buffer))
            return;
        Action<DocumentEdit> tracker = edit => ShiftAnnotations(buffer, edit);
        _annotationTrackers[buffer] = tracker;
        buffer.Document.Changed += tracker;
    }

    private void UntrackAnnotations()
    {
        foreach (var (buffer, tracker) in _annotationTrackers)
            buffer.Document.Changed -= tracker;
        _annotationTrackers.Clear();
    }

    /// <summary>
    /// Where an annotation on line <paramref name="at"/> goes after an edit starting on <paramref name="line"/> that
    /// removed and added line breaks: null when the edit removed or changed its line.
    /// </summary>
    /// <param name="wholeLines">Whether the edit replaced whole lines starting at <paramref name="line"/>, leaving the rest intact.</param>
    internal static int? MovedLine(int at, int line, int removed, int added, bool wholeLines) =>
        at < line ? at
        : wholeLines ? at < line + removed ? null : at + added - removed
        : at <= line + removed ? null
        : at + added - removed;

    private void ShiftAnnotations(CodeBlock buffer, DocumentEdit edit)
    {
        var document = buffer.Document;
        // Undo replaces a span wider than what it changes; only the lines that really changed lose their hints.
        var removedText = edit.RemovedText.AsSpan();
        var insertedText = edit.InsertedText.AsSpan();
        var prefix = removedText.CommonPrefixLength(insertedText);
        removedText = removedText[prefix..];
        insertedText = insertedText[prefix..];
        var suffix = 0;
        while (suffix < removedText.Length && suffix < insertedText.Length
            && removedText[^(suffix + 1)] == insertedText[^(suffix + 1)])
            suffix++;
        removedText = removedText[..^suffix];
        insertedText = insertedText[..^suffix];
        var offset = edit.Offset + prefix;
        var start = document.GetLineByOffset(Math.Min(offset, document.TextLength));
        var line = start.Number - 1;
        var removed = removedText.Count('\n');
        var added = insertedText.Count('\n');
        // Lines inserted or deleted whole, as opening or deleting lines does, move what's after them intact.
        var wholeLines = offset == start.Offset && (removedText.Length > 0 || insertedText.Length > 0)
            && (removedText.Length == 0 || removedText.EndsWith('\n')) && (insertedText.Length == 0 || insertedText.EndsWith('\n'));
        if (removed == added && !wholeLines)
        {
            if (InlaysOf(buffer) is { } edited && edited.Keys.Any(at => at >= line && at <= line + removed))
                SetInlaysEverywhere(buffer, edited.Where(entry => entry.Key < line || entry.Key > line + removed).ToDictionary());
            return;
        }

        if (InlaysOf(buffer) is { } hints)
        {
            var moved = new Dictionary<int, IReadOnlyList<Inlay>>();
            foreach (var (at, inlays) in hints)
            {
                if (MovedLine(at, line, removed, added, wholeLines) is { } to)
                    moved[to] = inlays;
            }

            SetInlaysEverywhere(buffer, moved);
        }
    }

    private bool ToggleInlayHints()
    {
        _showInlayHints = !_showInlayHints;
        if (_showInlayHints)
        {
            Status.Text = ActiveEditor.Blocks.Any(block => block is DiffBlock) ? "Inlay hints on; they show in files opened from the checkout." : "Inlay hints on.";
            AnnotateShown();
        }
        else
        {
            Status.Text = "Inlay hints off.";
            foreach (var buffer in _openFiles.Values.Concat(ShownBuffers()).Distinct())
                SetInlaysEverywhere(buffer, null);
        }

        return true;
    }

    // ---- Call and type hierarchies ----

    /// <param name="up">Incoming calls or supertypes, rather than outgoing calls or subtypes.</param>
    private bool ShowHierarchy(bool calls, bool up)
    {
        if (CodeTargetAtCaret() is not { } target)
            return false;
        var what = calls ? up ? "incoming calls" : "outgoing calls" : up ? "supertypes" : "subtypes";
        _ = RunCodeAsync($"find {what}", async token =>
        {
            if (await SessionAsync(target, ask: true, token) is not { } session)
            {
                Status.Text = NoServer(target);
                return;
            }

            if (!LanguageFeatures.Supports(session.Workspace, calls ? "callHierarchyProvider" : "typeHierarchyProvider"))
            {
                Status.Text = $"The language server has no {(calls ? "call" : "type")} hierarchy.";
                return;
            }

            Status.Text = $"Finding {what}…";
            var items = await LanguageFeatures.PrepareHierarchyAsync(session.Workspace, session.Path, At(target), calls, token);
            if (items.Count == 0)
            {
                Status.Text = $"No {(calls ? "call" : "type")} hierarchy here.";
                return;
            }

            // Several symbols can start a hierarchy at one place, such as a partial method's two parts; each one's results count.
            var item = items[0];
            var entries = new List<(CodeLocation Location, string Name)>();
            foreach (var root in items)
            {
                if (calls)
                {
                    foreach (var call in await LanguageFeatures.CallsAsync(session.Workspace, root, up, token))
                    {
                        // An incoming call's ranges are in its caller; an outgoing call's are in the item asked about.
                        var (path, uri) = up ? (call.Item.Path, call.Item.Uri) : (root.Path, root.Uri);
                        if (call.Ranges.Count == 0)
                            entries.Add((new(call.Item.Path, call.Item.Uri, call.Item.SelectionRange), call.Item.Name));
                        foreach (var range in call.Ranges)
                            entries.Add((new(path, uri, range), call.Item.Name));
                    }
                }
                else
                {
                    foreach (var type in await LanguageFeatures.TypesAsync(session.Workspace, root, up, token))
                        entries.Add((new(type.Path, type.Uri, type.SelectionRange), type.Detail is { Length: > 0 } detail ? $"{type.Name} ({detail})" : type.Name));
                }
            }

            entries = [.. entries.DistinctBy(entry => (entry.Location.Path, entry.Location.Uri, entry.Location.Range))];

            if (session.Loose)
                entries = [.. entries.Where(entry => entry.Location.Path is { } path && s_codePaths.Equals(path, session.Path))];
            Status.Text = "";
            NoteLoading(session);
            if (entries.Count == 0)
            {
                Status.Text = $"No {what} of {item.Name}.";
                return;
            }

            var results = await ResultItemsAsync(target, session, entries.Select(entry => (entry.Location, (string?)entry.Name)).ToList(), token);
            if (!token.IsCancellationRequested)
                OpenResults(results, $"{results.Count} {what} of {item.Name}");
        });
        return true;
    }

    // ---- Formatting ----

    private bool FormatDocument()
    {
        if (CodeTargetAtCaret() is not { Buffer: { } buffer } target)
            return false;
        var revision = buffer.Document.Revision;
        _ = RunCodeAsync("format", token => FormatAsync(target, buffer, null, revision, token));
        return true;
    }

    /// <summary>Formats lines for <c>gq</c>, through the language server as Neovim's <c>formatexpr</c> does.</summary>
    private bool FormatLines(int first, int last)
    {
        if (CodeTargetAtCaret() is not { Buffer: { } buffer } target || LanguageServerDefinition.For(target.Path) is null)
            return false;
        var document = buffer.Document;
        last = Math.Clamp(last, first, document.LineCount - 1);
        var end = last + 1 < document.LineCount ? new TextPoint(last + 1, 0) : new TextPoint(last, document.GetLineByNumber(last + 1).Length);
        var revision = document.Revision;
        _ = RunCodeAsync("format", token => FormatAsync(target, buffer, new TextRange(new(first, 0), end), revision, token));
        return true;
    }

    /// <param name="revision">The file's revision when the range and caret were read, which the edits must still fit.</param>
    private async Task FormatAsync(CodeTarget target, CodeBlock buffer, TextRange? range, long revision, CancellationToken token)
    {
        if (await SessionAsync(target, ask: true, token) is not { Loose: false } session)
        {
            Status.Text = NoServer(target);
            return;
        }

        if (!LanguageFeatures.Supports(session.Workspace, range is null ? "documentFormattingProvider" : "documentRangeFormattingProvider"))
        {
            Status.Text = range is null ? "The language server doesn't format files." : "The language server doesn't format ranges.";
            return;
        }

        if (buffer.Document.Revision != revision)
        {
            Status.Text = "The file changed before the language server could format it. Try again.";
            return;
        }

        var (tabSize, insertSpaces) = Indentation(buffer.Document);
        var edits = range is { } lines
            ? await LanguageFeatures.FormatRangeAsync(session.Workspace, session.Path, lines, tabSize, insertSpaces, token)
            : await LanguageFeatures.FormatAsync(session.Workspace, session.Path, tabSize, insertSpaces, token);
        if (token.IsCancellationRequested)
            return;
        var before = buffer.Document.Text;
        Status.Text = ApplyFormatting(buffer, edits, revision) ?? (before == buffer.Document.Text ? "Already formatted." : "Formatted.");
    }

    /// <summary>The indentation a file uses, for formatting options: tabs only where tabs indent more lines than spaces.</summary>
    private static (int TabSize, bool InsertSpaces) Indentation(VersionedDocument document)
    {
        int tabs = 0, spaces = 0;
        for (var number = 1; number <= Math.Min(document.LineCount, 500); number++)
        {
            var line = document.GetLineByNumber(number);
            if (line.Length == 0)
                continue;
            var first = document.GetCharAt(line.Offset);
            if (first == '\t')
                tabs++;
            else if (first == ' ')
                spaces++;
        }

        return (4, tabs <= spaces);
    }

    /// <summary>
    /// Applies formatting edits to a file as one undo step, keeping the caret by the same text, or returns why it
    /// couldn't: the file changed since the edits were asked for, or they don't fit it.
    /// </summary>
    private string? ApplyFormatting(CodeBlock buffer, IReadOnlyList<TextChange> edits, long revision)
    {
        if (edits.Count == 0)
            return null;
        var document = buffer.Document;
        if (document.Revision != revision)
            return "The file changed while the language server was formatting it. Try again.";
        if (buffer.File is { } file && _openFiles.TryGetValue(file.FullPath, out var registered) && !ReferenceEquals(registered, buffer))
            return "The file was reloaded while the language server was formatting it. Try again.";
        IReadOnlyList<(int Start, int End, string NewText)> spans;
        try
        {
            spans = [.. LanguageFeatures.EditSpans(document.Text, edits)
                .Where(span => !document.Text.AsSpan(span.Start, span.End - span.Start).SequenceEqual(span.NewText))];
        }
        catch (InvalidDataException error)
        {
            return error.Message;
        }

        if (spans.Count == 0)
            return null;
        int? caret = ActiveEditor.CaretInCode() is { } at && ReferenceEquals(at.File, buffer) ? MapOffset(CaretOffset(document, at), spans) : null;
        EditBuffer(buffer, edited =>
        {
            for (var index = spans.Count - 1; index >= 0; index--)
                edited.Replace(spans[index].Start, spans[index].End - spans[index].Start, spans[index].NewText);
        }, caret is null ? null : () => caret);
        _diagnosticsDue.Add(buffer);
        Restart(ref _diagnosticsTimer, 600, PullDueDiagnostics);
        UpdateFileTitles();
        return null;
    }

    /// <summary>Where an offset is after edits in order: moved by those before it, and kept within one it falls inside.</summary>
    internal static int MapOffset(int offset, IReadOnlyList<(int Start, int End, string NewText)> spans)
    {
        var shift = 0;
        foreach (var (start, end, text) in spans)
        {
            if (end <= offset)
                shift += text.Length - (end - start);
            else if (start < offset)
                return start + shift + Math.Min(text.Length, offset - start);
            else
                break;
        }

        return offset + shift;
    }

    /// <summary>Formats after typing a character the server asks to format on, such as Roslyn's <c>;</c> and <c>}</c>.</summary>
    private void FormatOnType(string typed)
    {
        if (CodeTargetAtCaret() is not { Buffer: { } buffer } target || !ReferenceEquals(ActiveEditor.EditableFile, buffer)
            || LanguageServerDefinition.For(target.Path) is null)
            return;
        _typeFormatting?.Cancel();
        var request = _typeFormatting = CancellationTokenSource.CreateLinkedTokenSource(_goToLifetime.Token);
        var revision = buffer.Document.Revision;
        _ = FormatAsync();

        async Task FormatAsync()
        {
            try
            {
                if (await SessionAsync(target, ask: false, request.Token) is not { Loose: false } session
                    || !session.Workspace.Ready.IsCompletedSuccessfully
                    || !LanguageFeatures.OnTypeFormattingTriggers(session.Workspace).Contains(typed)
                    || buffer.Document.Revision != revision)
                    return;
                var (tabSize, insertSpaces) = Indentation(buffer.Document);
                var edits = await LanguageFeatures.FormatOnTypeAsync(session.Workspace, session.Path, At(target), typed,
                    tabSize, insertSpaces, request.Token);
                // Typing on means the edits were for older text; the next trigger formats again.
                if (!request.IsCancellationRequested && buffer.Document.Revision == revision && ActiveEditor.IsInsertMode
                    && ReferenceEquals(ActiveEditor.EditableFile, buffer))
                    ApplyFormatting(buffer, edits, revision);
            }
            catch (Exception error) when (error is OperationCanceledException or CommandException or IOException or JsonException
                or InvalidDataException or ObjectDisposedException)
            {
                // Formatting as you type is a convenience; typing goes on without it.
            }
            finally
            {
                Release(ref _typeFormatting, request);
            }
        }
    }

    // ---- Snippets ----

    /// <summary>A tabstop of an inserted snippet, by its current offsets in the file.</summary>
    internal sealed class SnippetMark(int index, int start, int end)
    {
        public int Index { get; } = index;

        /// <summary>The placeholder this one is inside, which grows with what's typed in it.</summary>
        public SnippetMark? Parent { get; set; }

        /// <summary>Where it comes in the snippet's text, which says which side of another at the same offset it's on.</summary>
        public int Sequence { get; init; }
        public int Start { get; set; } = start;
        public int End { get; set; } = end;
    }

    /// <summary>
    /// A snippet being filled in: Tab and Shift+Tab move between its tabstops, and typing on a placeholder replaces
    /// it, as Neovim's <c>vim.snippet</c> does. It ends at <c>$0</c>, on Escape, or when the caret leaves the tabstop.
    /// </summary>
    private sealed class SnippetSession(CodeBlock buffer, SurfaceBlock block, List<SnippetMark> marks)
    {
        public CodeBlock Buffer { get; } = buffer;
        public SurfaceBlock Block { get; } = block;
        public List<SnippetMark> Marks { get; } = marks;

        /// <summary>The tabstop numbers in the order Tab visits them, ending with 0.</summary>
        public List<int> Order { get; } = [.. marks.Select(mark => mark.Index).Distinct()];

        public IEnumerable<SnippetMark> CurrentAndAround()
        {
            for (var mark = CurrentMark; mark is not null; mark = mark.Parent)
                yield return mark;
        }
        public int Current { get; set; }

        /// <summary>Whether the current placeholder hasn't been typed over, so typing replaces it.</summary>
        public bool Fresh { get; set; } = true;

        /// <summary>Set while the session moves the caret or edits, so that isn't taken as leaving the tabstop.</summary>
        public bool Moving { get; set; }

        /// <summary>The mirror being written while copying a tabstop, which owns that edit instead of the current one.</summary>
        public SnippetMark? Writing { get; set; }

        /// <summary>Whether copying the current tabstop to its mirrors is already posted.</summary>
        public bool SyncPosted { get; set; }

        /// <summary>The file's revision when the session ended, after which its tabstops are no longer tracked.</summary>
        public long? EndedAt { get; set; }
        public Action<DocumentEdit>? Tracker { get; set; }

        public SnippetMark CurrentMark => Marks.First(mark => mark.Index == Order[Current]);
    }

    /// <summary>Starts filling in a snippet just inserted at <paramref name="insertedAt"/>, unless it has only its final stop.</summary>
    private void StartSnippet(CodeBlock buffer, SurfaceBlock block, Snippet snippet, int insertedAt)
    {
        EndSnippet();
        if (snippet.Stops.All(stop => stop.Index == 0))
            return;
        var marks = snippet.Stops.Select((stop, i) => new SnippetMark(stop.Index, insertedAt + stop.Start, insertedAt + stop.Start + stop.Length)
        {
            Sequence = i < snippet.Sequence.Count ? snippet.Sequence[i] : i,
        }).ToList();
        for (var i = 0; i < marks.Count && i < snippet.Parents.Count; i++)
            marks[i].Parent = snippet.Parents[i] >= 0 ? marks[snippet.Parents[i]] : null;
        var session = _snippet = new SnippetSession(buffer, block, marks);
        session.Tracker = edit =>
        {
            TrackSnippetEdit(session.Marks, session.Writing ?? session.CurrentMark, edit);
            // Mirrors follow what's typed, as in Neovim, once the edit that's happening is done.
            if (session.Writing is null && !session.Moving && !session.SyncPosted)
            {
                session.SyncPosted = true;
                Dispatcher.UIThread.Post(() =>
                {
                    session.SyncPosted = false;
                    // A session that ended since still has its places right if nothing was edited after.
                    if (ReferenceEquals(_snippet, session) || session.EndedAt == session.Buffer.Document.Revision && !_closed)
                        SyncMirrors(session);
                }, DispatcherPriority.Background);
            }
        };
        buffer.Document.Changed += session.Tracker;
        ShowPlaceholder(session);
    }

    /// <summary>
    /// Moves tabstops with an edit. Text typed at the edges of the tabstop being filled in, or of one around it, joins
    /// it; text typed at the edges of others goes outside them.
    /// </summary>
    internal static void TrackSnippetEdit(IReadOnlyList<SnippetMark> marks, SnippetMark current, DocumentEdit edit)
    {
        var (at, removed, inserted) = (edit.Offset, edit.RemovedText.Length, edit.InsertedText.Length);
        var owners = new HashSet<SnippetMark>();
        for (var owner = current; owner is not null; owner = owner.Parent)
            owners.Add(owner);
        foreach (var mark in marks)
        {
            var owns = owners.Contains(mark);
            // Another tabstop that comes before this one in the text stays before what's typed at their shared offset.
            var before = !owns && mark.Sequence < current.Sequence;
            var start = Map(mark.Start, after: !owns && !before, inside: at);
            var end = Map(mark.End, after: owns || mark.Start == mark.End && !before, inside: at + inserted);
            (mark.Start, mark.End) = (start, Math.Max(start, end));
        }

        int Map(int offset, bool after, int inside)
        {
            if (offset < at || offset == at && (removed > 0 || !after))
                return offset;
            if (offset >= at + removed)
                return offset + inserted - removed;
            return inside;
        }
    }

    private void ShowPlaceholder(SnippetSession session)
    {
        if (!ReferenceEquals(_snippet, session))
            return;
        var key = DocumentSurface.DecorationKey(session.Block);
        var mark = session.CurrentMark;
        if (!session.Fresh || mark.End <= mark.Start)
        {
            ActiveEditor.SetDecorations(key, SnippetLayer, null);
            return;
        }

        var document = session.Buffer.Document;
        var lines = new Dictionary<int, List<LineDecoration>>();
        AddRange(lines, new TextRange(PointOf(document, mark.Start), PointOf(document, mark.End)), DecorationKind.Placeholder, null);
        ActiveEditor.SetDecorations(key, SnippetLayer, lines);
    }

    /// <param name="sync">Whether to copy the tabstops being filled in to their mirrors first; not when the window is closing or another snippet starts.</param>
    private void EndSnippet(bool sync = false)
    {
        if (_snippet is not { } session)
            return;
        if (sync)
            SyncMirrors(session);
        _snippet = null;
        session.Buffer.Document.Changed -= session.Tracker;
        session.EndedAt = session.Buffer.Document.Revision;
        ActiveEditor.SetDecorations(DocumentSurface.DecorationKey(session.Block), SnippetLayer, null);
    }

    /// <summary>Keys a snippet being filled in takes: Tab and Shift+Tab, and typing over a placeholder.</summary>
    private bool SnippetKey(string key)
    {
        if (_snippet is not { } session)
            return false;
        if (!ActiveEditor.IsInsertMode || !ReferenceEquals(ActiveEditor.EditableFile, session.Buffer))
        {
            EndSnippet();
            return false;
        }

        if (key is "<Esc>" or "<C-c>")
        {
            EndSnippet(sync: true);
            return false;
        }

        switch (key)
        {
            case "<Tab>":
                return JumpSnippet(session, 1);
            case "<S-Tab>":
                return JumpSnippet(session, -1);
        }

        var mark = session.CurrentMark;
        if (!session.Fresh || mark.End <= mark.Start)
            return false;
        var typing = key.Length == 1 || key is "<Space>" or "<lt>" or "<Bar>" or "<Bslash>";
        if (!typing && key is not ("<BS>" or "<Del>"))
            return false;
        ClearPlaceholder(session);
        return !typing;
    }

    /// <summary>Text from an input method replaces a fresh placeholder too, as typed keys do.</summary>
    private void SnippetTextTyped()
    {
        if (_snippet is { Fresh: true } session && ReferenceEquals(ActiveEditor.EditableFile, session.Buffer)
            && session.CurrentMark is { } mark && mark.End > mark.Start)
            ClearPlaceholder(session);
    }

    private void ClearPlaceholder(SnippetSession session)
    {
        var mark = session.CurrentMark;
        session.Fresh = false;
        session.Moving = true;
        try
        {
            ActiveEditor.EditFile(session.Buffer, document => document.Replace(mark.Start, mark.End - mark.Start, ""), mark.Start);
        }
        finally
        {
            session.Moving = false;
        }

        // Tabstops inside the placeholder went with it.
        session.Marks.RemoveAll(each => !ReferenceEquals(each, mark) && Within(each, mark));
        session.Order.RemoveAll(index => index != mark.Index && session.Marks.All(each => each.Index != index));
        session.Current = session.Order.IndexOf(mark.Index);
        SyncMirrors(session);
        ShowPlaceholder(session);
    }

    private bool JumpSnippet(SnippetSession session, int direction)
    {
        var next = session.Current + direction;
        if (next < 0)
            return true;
        session.Moving = true;
        try
        {
            SyncMirrors(session);
            if (next >= session.Order.Count)
            {
                EndSnippet();
                return true;
            }

            session.Current = next;
            session.Fresh = true;
            var point = PointOf(session.Buffer.Document, session.CurrentMark.Start);
            ActiveEditor.MoveCaretTo(session.Block, point.Line, point.Character);
        }
        finally
        {
            session.Moving = false;
        }

        if (session.Order[next] == 0)
            EndSnippet();
        else
            ShowPlaceholder(session);
        return true;
    }

    private static bool Within(SnippetMark mark, SnippetMark ancestor)
    {
        for (var parent = mark.Parent; parent is not null; parent = parent.Parent)
        {
            if (ReferenceEquals(parent, ancestor))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Copies the tabstop being filled in, and the placeholders around it, to the other places their numbers appear.
    /// Each copy is tracked as the mirror's own edit, so the tabstop it copies doesn't grow over it.
    /// </summary>
    private void SyncMirrors(SnippetSession session)
    {
        var document = session.Buffer.Document;
        var current = session.CurrentMark;
        bool Stale(SnippetMark source, SnippetMark mirror) => document.GetText(mirror.Start, mirror.End - mirror.Start)
            != document.GetText(source.Start, source.End - source.Start);
        var sources = session.CurrentAndAround().ToList();
        if (!sources.Any(source => session.Marks.Any(mark => mark.Index == source.Index && !ReferenceEquals(mark, source)
            && !sources.Contains(mark) && Stale(source, mark))))
            return;
        // The caret stays in the current tabstop by its place within it, and elsewhere moves with the copies before it.
        var caretAt = ActiveEditor.CaretInCode() is { } at && ReferenceEquals(at.File, session.Buffer) ? CaretOffset(document, at) : (int?)null;
        var within = caretAt is { } offset && offset >= current.Start && offset <= current.End ? offset - current.Start : (int?)null;
        var caretMark = caretAt is { } outside && within is null ? new SnippetMark(-1, outside, outside) { Sequence = int.MaxValue } : null;
        if (caretMark is not null)
            session.Marks.Add(caretMark);
        var tracked = ReferenceEquals(_snippet, session);
        if (!tracked)
            document.Changed += session.Tracker;
        session.Moving = true;
        try
        {
            ActiveEditor.EditFile(session.Buffer, edited =>
            {
                foreach (var source in sources)
                {
                    foreach (var mirror in session.Marks.Where(mark => mark.Index == source.Index && !ReferenceEquals(mark, source)
                        && !sources.Contains(mark)).ToList())
                    {
                        if (!Stale(source, mirror))
                            continue;
                        var text = document.GetText(source.Start, source.End - source.Start);
                        session.Writing = mirror;
                        try
                        {
                            edited.Replace(mirror.Start, mirror.End - mirror.Start, text);
                        }
                        finally
                        {
                            session.Writing = null;
                        }
                    }
                }
            }, () => within is { } place ? current.Start + Math.Clamp(place, 0, current.End - current.Start) : caretMark?.Start);
        }
        finally
        {
            session.Moving = false;
            if (caretMark is not null)
                session.Marks.Remove(caretMark);
            if (!tracked)
                document.Changed -= session.Tracker;
        }
    }

    /// <summary>Ends the snippet once the caret leaves the tabstop being filled in.</summary>
    private void SnippetCaretMoved()
    {
        if (_snippet is not { Moving: false } session)
            return;
        var mark = session.CurrentMark;
        if (!ActiveEditor.IsInsertMode || ActiveEditor.CaretInCode() is not { } caret || !ReferenceEquals(caret.File, session.Buffer)
            || CaretOffset(session.Buffer.Document, caret) is var offset && (offset < mark.Start || offset > mark.End))
        {
            // Copying now would edit from inside whatever moved the caret; the copy posted after the last edit still runs.
            EndSnippet();
        }
    }
}
