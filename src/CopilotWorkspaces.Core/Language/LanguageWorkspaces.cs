using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotWorkspaces.Core.FileWatching;

namespace CopilotWorkspaces.Core.Language;

/// <summary>
/// The language server sessions the app has open, one per server and checkout, kept for the owner's lifetime and
/// restarted when one disconnects.
/// </summary>
internal sealed class LanguageWorkspaces(FileWatchService watchers) : IAsyncDisposable
{
    public LanguageWorkspaces() : this(FileWatchService.Shared)
    {
    }

    // Everything later features use is negotiated now, so servers answer in the shapes the client reads.
    private const string ClientCapabilities = """
        {
          "general": { "positionEncodings": ["utf-16"] },
          "window": { "workDoneProgress": true, "showDocument": { "support": false } },
          "workspace": {
            "workspaceFolders": true,
            "configuration": true,
            "applyEdit": true,
            "workspaceEdit": { "documentChanges": true, "resourceOperations": [] },
            "executeCommand": { "dynamicRegistration": false },
            "didChangeWatchedFiles": { "dynamicRegistration": true, "relativePatternSupport": true },
            "symbol": { "dynamicRegistration": false },
            "semanticTokens": { "refreshSupport": true },
            "diagnostics": { "refreshSupport": true },
            "codeLens": { "refreshSupport": true },
            "inlayHint": { "refreshSupport": true }
          },
          "textDocument": {
            "synchronization": { "dynamicRegistration": false, "didSave": true, "willSave": false, "willSaveWaitUntil": false },
            "hover": { "contentFormat": ["markdown", "plaintext"] },
            "completion": {
              "contextSupport": true,
              "completionItem": {
                "snippetSupport": true,
                "documentationFormat": ["markdown", "plaintext"],
                "labelDetailsSupport": true,
                "resolveSupport": { "properties": ["documentation", "detail", "additionalTextEdits"] }
              }
            },
            "signatureHelp": {
              "contextSupport": true,
              "signatureInformation": {
                "documentationFormat": ["markdown", "plaintext"],
                "parameterInformation": { "labelOffsetSupport": true },
                "activeParameterSupport": true
              }
            },
            "declaration": { "linkSupport": true },
            "definition": { "linkSupport": true },
            "typeDefinition": { "linkSupport": true },
            "implementation": { "linkSupport": true },
            "references": {},
            "documentHighlight": {},
            "codeAction": {
              "codeActionLiteralSupport": {
                "codeActionKind": { "valueSet": ["", "quickfix", "refactor", "refactor.extract", "refactor.inline",
                  "refactor.rewrite", "source", "source.organizeImports", "source.fixAll"] }
              },
              "isPreferredSupport": true,
              "disabledSupport": true,
              "dataSupport": true,
              "resolveSupport": { "properties": ["edit"] }
            },
            "rename": { "prepareSupport": true },
            "formatting": {},
            "rangeFormatting": {},
            "onTypeFormatting": {},
            "codeLens": { "resolveSupport": { "properties": ["command"] } },
            "inlayHint": {},
            "callHierarchy": {},
            "typeHierarchy": {},
            "documentSymbol": { "hierarchicalDocumentSymbolSupport": true },
            "diagnostic": { "dynamicRegistration": false, "relatedDocumentSupport": false },
            "publishDiagnostics": { "relatedInformation": true, "versionSupport": true },
            "semanticTokens": {
              "requests": { "range": true, "full": { "delta": false } },
              "tokenTypes": ["namespace", "type", "class", "enum", "interface", "struct", "typeParameter", "parameter",
                "variable", "property", "enumMember", "event", "function", "method", "macro", "keyword", "modifier",
                "comment", "string", "number", "regexp", "operator", "decorator"],
              "tokenModifiers": ["declaration", "definition", "readonly", "static", "deprecated", "abstract", "async",
                "modification", "documentation", "defaultLibrary"],
              "formats": ["relative"],
              "overlappingTokenSupport": false,
              "multilineTokenSupport": false
            }
          }
        }
        """;

    private readonly Dictionary<(string Server, string Root), Task<LanguageWorkspace>> _sessions = new();
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;

    /// <summary>The session for a server over a checkout, starting it, or a replacement for a lost one, if needed.</summary>
    public async Task<LanguageWorkspace> GetAsync(LanguageServerDefinition server, string root, CancellationToken token)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var key = (server.Name, OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root);
        Task<LanguageWorkspace> session;
        lock (_sessions)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_sessions.TryGetValue(key, out session!) || session.IsFaulted || session.IsCanceled)
                _sessions[key] = session = StartAsync(server, root);
            else if (session.IsCompletedSuccessfully && !session.Result.IsConnected)
                _sessions[key] = session = RestartAsync(server, root, session.Result);
        }

        return await session.WaitAsync(token).ConfigureAwait(false);
    }

    private async Task<LanguageWorkspace> RestartAsync(LanguageServerDefinition server, string root, LanguageWorkspace lost)
    {
        await lost.DisposeAsync().ConfigureAwait(false);
        return await StartAsync(server, root).ConfigureAwait(false);
    }

    private async Task<LanguageWorkspace> StartAsync(LanguageServerDefinition server, string root)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var uri = new Uri(root + Path.DirectorySeparatorChar).AbsoluteUri;
        var start = new ProcessStartInfo
        {
            // Tool shims are .cmd files on Windows, which only cmd starts.
            FileName = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : server.Executable,
            Arguments = OperatingSystem.IsWindows() ? $"/d /c {server.Executable} {server.Arguments}" : server.Arguments,
            // Not the checkout: cmd would look for the server there first, and a daemon would hold the directory open.
            WorkingDirectory = OperatingSystem.IsWindows() ? Environment.SystemDirectory : "/",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (OperatingSystem.IsWindows())
            start.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";

        var log = OutputChannels.Shared.Get(ChannelName(server, root));
        log.Write($"[client] Starting {server.Executable} {server.Arguments} for {root}");
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new CommandException($"Couldn't start {server.Executable}.");
        }
        catch (Win32Exception error)
        {
            log.Write($"[client] Couldn't start {server.Executable}: {error.Message}");
            throw new CommandException($"Couldn't start {server.Executable}: {error.Message}", error);
        }

        var connection = new LanguageServerConnection(process, uri, log);
        // Servers that can delegate file watching, as Roslyn does, then share the app's watchers instead of opening their own.
        var watched = new WatchedFileRegistrations(watchers, root,
            changes => connection.NotifyAsync(WatchedFileRegistrations.Method, changes, CancellationToken.None));
        connection.WatchedFiles = watched;
        connection.Settings = server.Settings is { } settings ? JsonNode.Parse(settings)!.AsObject() : null;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (server.ReadyNotification is { } readyNotification)
        {
            connection.Notification += (method, _) =>
            {
                if (method == readyNotification && ready.TrySetResult())
                    log.Write($"[client] {server.Name} loaded the workspace.");
            };
            _ = connection.Disconnected.ContinueWith(_ => ready.TrySetException(
                new EndOfStreamException($"{server.Name} disconnected before it loaded the workspace.")), TaskScheduler.Default);
        }

        try
        {
            var result = await connection.RequestAsync("initialize", new JsonObject
            {
                ["processId"] = Environment.ProcessId,
                ["clientInfo"] = new JsonObject { ["name"] = "Copilot Workspaces" },
                ["rootUri"] = uri,
                ["workspaceFolders"] = new JsonArray(new JsonObject { ["uri"] = uri, ["name"] = Path.GetFileName(root) }),
                ["capabilities"] = JsonNode.Parse(ClientCapabilities),
            }, token).ConfigureAwait(false);
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("capabilities", out var capabilities)
                || capabilities.ValueKind != JsonValueKind.Object)
                throw new JsonException($"{server.Name} returned no server capabilities.");

            await connection.NotifyAsync("initialized", new JsonObject(), token).ConfigureAwait(false);
            if (server.ReadyNotification is null)
                ready.TrySetResult();
            log.Write($"[client] Initialized; waiting for {server.Name} to load the workspace.");
            return new(connection, root, capabilities, ready.Task, watched);
        }
        catch (Exception error)
        {
            log.Write($"[client] Initialization failed: {error.Message}");
            ready.TrySetCanceled(CancellationToken.None);
            watched.Dispose();
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Each server session writes to its own channel, named for the server and checkout.</summary>
    internal static string ChannelName(LanguageServerDefinition server, string root) =>
        $"{server.Name} · {Path.GetFileName(root)}";

    public async ValueTask DisposeAsync()
    {
        Task<LanguageWorkspace>[] sessions;
        lock (_sessions)
        {
            if (_disposed)
                return;
            _disposed = true;
            sessions = [.. _sessions.Values];
            _sessions.Clear();
        }

        await _lifetime.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(sessions.Select(CloseAsync)).ConfigureAwait(false);
        _lifetime.Dispose();

        static async Task CloseAsync(Task<LanguageWorkspace> session)
        {
            LanguageWorkspace workspace;
            try
            {
                workspace = await session.ConfigureAwait(false);
            }
            catch (Exception error) when (error is CommandException or IOException or InvalidDataException
                or JsonException or OperationCanceledException)
            {
                // Startup failed and already stopped its process.
                return;
            }

            await workspace.DisposeAsync().ConfigureAwait(false);
        }
    }
}
