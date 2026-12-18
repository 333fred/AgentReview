using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotWorkspaces.Core.Text;

namespace CopilotWorkspaces.Core.Language;

/// <summary>
/// One language server session over a checkout, and the documents the app has open in it. As in any editor, an open
/// document is the app's buffer: the server reads it instead of the disk until it's closed. Document notifications and
/// requests are sent in the order they're made, so a request always sees the edits made before it.
/// </summary>
internal sealed class LanguageWorkspace : IAsyncDisposable
{
    private static readonly StringComparer s_paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly WatchedFileRegistrations? _watchedFiles;
    private readonly LanguageServerConnection _connection;
    private readonly object _gate = new();
    private readonly Dictionary<string, Document> _documents = new(s_paths);
    private readonly SemaphoreSlim _transient = new(1, 1);
    private readonly int _syncKind;
    private readonly bool _saveIncludesText;
    private Task _sent = Task.CompletedTask;
    private int _version;

    public LanguageWorkspace(LanguageServerConnection connection, string root, JsonElement capabilities, Task ready,
        WatchedFileRegistrations? watchedFiles = null)
    {
        _connection = connection;
        _watchedFiles = watchedFiles;
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        Capabilities = capabilities;
        Ready = ready;
        (_syncKind, _saveIncludesText) = SyncOptions(capabilities);
        _connection.Notification += (method, parameters) => Notification?.Invoke(method, parameters);
    }

    public string Root { get; }

    /// <summary>The server's capabilities from <c>initialize</c>, which say which requests it answers.</summary>
    public JsonElement Capabilities { get; }

    /// <summary>Completes once the server has loaded the checkout's projects; requests before then see less.</summary>
    public Task Ready { get; }

    public bool IsConnected => _connection.IsConnected;

    /// <summary>Applies edits the server asks for, such as a code action's command makes; see <see cref="LanguageServerConnection.ApplyEdit"/>.</summary>
    public Func<WorkspaceChanges, Task<string?>>? ApplyEdit
    {
        set => _connection.ApplyEdit = value is null ? null : edit => value(LanguageFeatures.ParseWorkspaceEdit(edit));
    }

    /// <summary>Server notifications such as <c>textDocument/publishDiagnostics</c>, raised on a background thread.</summary>
    public event Action<string, JsonElement>? Notification;

    /// <summary>The version the server last saw of an open buffer, or null when it isn't open.</summary>
    public int? VersionOf(string path)
    {
        lock (_gate)
            return _documents.TryGetValue(DocumentUri(path), out var document) && !document.Transient ? document.Version : null;
    }

    public bool IsOpen(string path)
    {
        lock (_gate)
            return _documents.TryGetValue(DocumentUri(path), out var document) && !document.Transient;
    }

    /// <summary>Opens a buffer; until <see cref="Close"/>, the server reads it instead of the file on disk.</summary>
    public void Open(string path, string languageId, TextSnapshot text)
    {
        var uri = DocumentUri(path);
        lock (_gate)
        {
            if (_documents.TryGetValue(uri, out var open))
            {
                // A transient read of the same file becomes this buffer.
                open.Transient = false;
                Replace(uri, open, text);
                return;
            }

            var document = new Document(++_version, text);
            _documents.Add(uri, document);
            Notify("textDocument/didOpen", new JsonObject
            {
                ["textDocument"] = new JsonObject
                {
                    ["uri"] = uri, ["languageId"] = languageId, ["version"] = document.Version, ["text"] = text.Text,
                },
            });
        }
    }

    /// <summary>Sends one edit of an open buffer, as the change from its previous text.</summary>
    public void Change(string path, DocumentEdit edit)
    {
        var uri = DocumentUri(path);
        lock (_gate)
        {
            if (!_documents.TryGetValue(uri, out var document) || document.Transient)
                return;

            var after = edit.Snapshot.Text;
            if (_syncKind != 2 || document.Text.TextLength - edit.RemovedText.Length + edit.InsertedText.Length != after.TextLength
                || edit.RemovedText.Contains('\r') || edit.InsertedText.Contains('\r')
                || (edit.Offset > 0 && after.GetCharAt(edit.Offset - 1) == '\r'))
            {
                // Without incremental sync, or when the edit could split a CR LF pair, send the whole text.
                Replace(uri, document, after);
                return;
            }

            // The text before the edit is unchanged, so its start is the same position in the new text.
            var line = after.GetLineByOffset(edit.Offset);
            var start = (Line: line.Number - 1, Character: edit.Offset - line.Offset);
            var breaks = edit.RemovedText.Count(c => c == '\n');
            var end = breaks == 0
                ? (start.Line, Character: start.Character + edit.RemovedText.Length)
                : (Line: start.Line + breaks, Character: edit.RemovedText.Length - edit.RemovedText.LastIndexOf('\n') - 1);
            document.Text = after;
            document.Version = ++_version;
            Notify("textDocument/didChange", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri, ["version"] = document.Version },
                ["contentChanges"] = new JsonArray(new JsonObject
                {
                    ["range"] = Range(start, end),
                    ["text"] = edit.InsertedText,
                }),
            });
        }
    }

    /// <summary>Tells the server a buffer was written to disk with <paramref name="saved"/> as its text.</summary>
    public void Save(string path, TextSnapshot saved)
    {
        var uri = DocumentUri(path);
        lock (_gate)
        {
            if (!_documents.TryGetValue(uri, out var document) || document.Transient)
                return;

            var parameters = new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } };
            if (_saveIncludesText && ReferenceEquals(document.Text, saved))
                parameters["text"] = saved.Text;
            Notify("textDocument/didSave", parameters);
        }
    }

    /// <summary>Closes a buffer, so the server reads the file on disk again.</summary>
    public void Close(string path)
    {
        var uri = DocumentUri(path);
        lock (_gate)
        {
            if (!_documents.TryGetValue(uri, out var document) || document.Transient)
                return;

            _documents.Remove(uri);
            Notify("textDocument/didClose", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } });
        }
    }

    /// <summary>Sends a request after every document change made before it.</summary>
    public Task<JsonElement> RequestAsync(string method, JsonObject? parameters, CancellationToken token)
    {
        Task<JsonElement>? response = null;
        var sent = Enqueue(async () => response = await _connection.StartRequestAsync(method, parameters, token)
            .ConfigureAwait(false));
        return Respond();

        async Task<JsonElement> Respond()
        {
            await sent.ConfigureAwait(false);
            return await response!.ConfigureAwait(false);
        }
    }

    /// <summary>Sends a request about <paramref name="path"/>, which reads its open buffer or the file on disk.</summary>
    public Task<JsonElement> RequestDocumentAsync(string path, string method, JsonObject parameters, CancellationToken token)
    {
        parameters["textDocument"] = new JsonObject { ["uri"] = DocumentUri(path) };
        return RequestAsync(method, parameters, token);
    }

    /// <summary>
    /// Sends a request about <paramref name="path"/> as if its text were <paramref name="text"/>, such as the file at
    /// a commit. An open buffer answers when it has that text; otherwise the text is opened only for the request.
    /// Returns null when the file's buffer is open with other text, which the request mustn't replace.
    /// </summary>
    public async Task<JsonElement?> RequestTextAsync(string path, string languageId, string text, string method,
        JsonObject parameters, CancellationToken token)
    {
        var uri = DocumentUri(path);
        parameters["textDocument"] = new JsonObject { ["uri"] = uri };
        // Each request is queued under the lock that checked the text, so no edit can be sent between them.
        Task<JsonElement>? buffered = null;
        lock (_gate)
        {
            if (_documents.TryGetValue(uri, out var open) && !open.Transient)
            {
                if (open.Text.Text != text)
                    return null;
                buffered = RequestAsync(method, parameters, token);
            }
        }

        if (buffered is not null)
            return await buffered.ConfigureAwait(false);

        // One file read this way at a time, since two of them could want different text for one path.
        await _transient.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Task<JsonElement> response;
            lock (_gate)
            {
                if (_documents.TryGetValue(uri, out var open))
                {
                    if (open.Text.Text != text)
                        return null;
                }
                else
                {
                    var document = new Document(++_version, new TextSnapshot(text)) { Transient = true };
                    _documents.Add(uri, document);
                    Notify("textDocument/didOpen", new JsonObject
                    {
                        ["textDocument"] = new JsonObject
                        {
                            ["uri"] = uri, ["languageId"] = languageId, ["version"] = document.Version, ["text"] = text,
                        },
                    });
                }

                response = RequestAsync(method, parameters, token);
            }

            try
            {
                return await response.ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    // A buffer opened during the request took the document over; it stays open.
                    if (_documents.TryGetValue(uri, out var document) && document.Transient)
                    {
                        _documents.Remove(uri);
                        Notify("textDocument/didClose", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } });
                    }
                }
            }
        }
        finally
        {
            _transient.Release();
        }
    }
    /// <summary>The <c>file:</c> URI of a path in the checkout; paths outside it are refused.</summary>
    public string DocumentUri(string path)
    {
        var full = Path.GetFullPath(path, Root);
        var relative = Path.GetRelativePath(Root, full);
        if (Path.IsPathRooted(relative) || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("The document is outside the language workspace.");
        return new Uri(full).AbsoluteUri;
    }

    public static JsonObject Position(int line, int character) => new() { ["line"] = line, ["character"] = character };

    public static JsonObject Range((int Line, int Character) start, (int Line, int Character) end) => new()
    {
        ["start"] = Position(start.Line, start.Character),
        ["end"] = Position(end.Line, end.Character),
    };

    /// <summary>The range of a whole text, in LSP positions.</summary>
    public static JsonObject WholeRange(string text)
    {
        var snapshot = new TextSnapshot(text);
        var last = snapshot.GetLineByNumber(snapshot.LineCount);
        return Range((0, 0), (snapshot.LineCount - 1, last.Length));
    }

    private void Replace(string uri, Document document, TextSnapshot text)
    {
        document.Text = text;
        document.Version = ++_version;
        if (_syncKind == 0)
            return;
        Notify("textDocument/didChange", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri, ["version"] = document.Version },
            ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = text.Text }),
        });
    }

    private void Notify(string method, JsonObject parameters) =>
        _ = Enqueue(async () =>
        {
            try
            {
                await _connection.NotifyAsync(method, parameters, CancellationToken.None).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // The session is gone; whoever opens the next one sends the open buffers again.
            }
        });

    private Task Enqueue(Func<Task> send)
    {
        lock (_gate)
            return _sent = Next(_sent, send);

        static async Task Next(Task previous, Func<Task> send)
        {
            await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await send().ConfigureAwait(false);
        }
    }

    private static (int Kind, bool IncludeText) SyncOptions(JsonElement capabilities)
    {
        if (!capabilities.TryGetProperty("textDocumentSync", out var sync))
            return (0, false);
        if (sync.ValueKind == JsonValueKind.Number)
            return (sync.GetInt32(), false);
        if (sync.ValueKind != JsonValueKind.Object)
            return (0, false);

        var kind = sync.TryGetProperty("change", out var change) && change.ValueKind == JsonValueKind.Number ? change.GetInt32() : 0;
        var includeText = sync.TryGetProperty("save", out var save) && save.ValueKind == JsonValueKind.Object
            && save.TryGetProperty("includeText", out var include) && include.ValueKind == JsonValueKind.True;
        return (kind, includeText);
    }

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            // The wait is bounded as a whole, since shutdown is queued behind writes a stuck server may never read.
            await GoodbyeAsync().WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is CommandException or IOException or OperationCanceledException)
        {
            // A stopped or unresponsive session is torn down below.
        }
        finally
        {
            _watchedFiles?.Dispose();
            await _connection.DisposeAsync().ConfigureAwait(false);
        }

        async Task GoodbyeAsync()
        {
            await RequestAsync("shutdown", null, timeout.Token).ConfigureAwait(false);
            await _connection.NotifyAsync("exit", null, timeout.Token).ConfigureAwait(false);
        }
    }

    private sealed class Document(int version, TextSnapshot text)
    {
        public int Version { get; set; } = version;
        public TextSnapshot Text { get; set; } = text;
        public bool Transient { get; set; }
    }
}
