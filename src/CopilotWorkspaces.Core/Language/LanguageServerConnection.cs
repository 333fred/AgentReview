using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CopilotWorkspaces.Core.Language;

/// <summary>
/// A JSON-RPC connection to a language server over a process's standard streams. Requests may overlap; responses are
/// matched by id, and the server's own requests are answered for the capabilities the client advertises.
/// </summary>

internal sealed class LanguageServerConnection : IAsyncDisposable
{
    private readonly Process? _process;
    private readonly Stream _input;
    private readonly BufferedStream _output;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly Task _reader;
    private readonly Task? _stderr;
    private readonly string _workspaceUri;
    private int _nextId;

    public LanguageServerConnection(Process process, string workspaceUri, OutputChannel? log = null)
        : this(process.StandardInput.BaseStream, process.StandardOutput.BaseStream, workspaceUri, log)
    {
        _process = process;
        _stderr = ReadErrorsAsync(process.StandardError);
    }

    /// <summary>A connection over streams to a server the caller runs; disposing it closes <paramref name="toServer"/>.</summary>
    public LanguageServerConnection(Stream toServer, Stream fromServer, string workspaceUri, OutputChannel? log = null)
    {
        _workspaceUri = workspaceUri;
        _input = toServer;
        _output = new BufferedStream(fromServer);
        Log = log;
        _reader = ReadMessagesAsync();
    }

    /// <summary>Where the server's standard error, log messages, and the connection's failures are written.</summary>
    public OutputChannel? Log { get; }

    /// <summary>
    /// Raised on the reader thread for each notification, and for refresh requests such as
    /// <c>workspace/semanticTokens/refresh</c>, which ask the client to request again.
    /// </summary>
    public event Action<string, JsonElement>? Notification;
    public bool IsConnected => !_lifetime.IsCancellationRequested;

    /// <summary>
    /// Applies a server's <c>workspace/applyEdit</c>, returning why it couldn't, or null once applied. Without it, edits
    /// are refused.
    /// </summary>
    public Func<JsonElement, Task<string?>>? ApplyEdit { get; set; }

    /// <summary>What <c>workspace/configuration</c> answers from; sections it doesn't have are null.</summary>
    public JsonObject? Settings { get; set; }

    internal JsonNode? Setting(string section)
    {
        if (Settings is null)
            return null;
        JsonNode? node = Settings;
        foreach (var key in section.Split('.'))
        {
            if (node is not JsonObject scope || !scope.TryGetPropertyValue(key, out node))
                return null;
        }

        return node?.DeepClone();
    }

    /// <summary>Serves the server's file watch registrations; without it, they're accepted and ignored.</summary>
    public WatchedFileRegistrations? WatchedFiles { get; set; }
    public Task Disconnected => _reader;

    public Task NotifyAsync(string method, JsonNode? parameters, CancellationToken token) =>
        SendAsync(new JsonObject { ["method"] = method, ["params"] = parameters }, token);

    public async Task<JsonElement> RequestAsync(string method, JsonNode? parameters, CancellationToken token) =>
        await (await StartRequestAsync(method, parameters, token).ConfigureAwait(false)).ConfigureAwait(false);

    /// <summary>
    /// Sends a request and returns once it's written, with the task for its response, so a caller can order later
    /// messages after this one without waiting for the server to answer.
    /// </summary>
    public async Task<Task<JsonElement>> StartRequestAsync(string method, JsonNode? parameters, CancellationToken token)
    {
        var id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        try
        {
            await SendAsync(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters }, token)
                .ConfigureAwait(false);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }

        return ResponseAsync(id, completion.Task, token);
    }

    private async Task<JsonElement> ResponseAsync(int id, Task<JsonElement> response, CancellationToken token)
    {
        try
        {
            return await response.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = CancelRequestAsync(id);
            throw;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task CancelRequestAsync(int id)
    {
        try
        {
            await NotifyAsync("$/cancelRequest", new JsonObject { ["id"] = id }, _lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException)
        {
            // The connection is closed; outstanding callers are failed by the reader.
        }
    }

    private async Task SendAsync(JsonObject message, CancellationToken token)
    {
        await _writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!IsConnected)
                throw new EndOfStreamException("The language server disconnected.");
            message["jsonrpc"] = "2.0";
            var payload = Encoding.UTF8.GetBytes(message.ToJsonString());
            // Caller cancellation must not leave a partial frame on the shared stream.
            await _input.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n"), _lifetime.Token)
                .ConfigureAwait(false);
            await _input.WriteAsync(payload, _lifetime.Token).ConfigureAwait(false);
            await _input.FlushAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            throw new EndOfStreamException("The language server disconnected.");
        }
        finally
        {
            _writer.Release();
        }
    }

    private async Task ReadMessagesAsync()
    {
        Exception failure = new EndOfStreamException("The language server disconnected.");
        try
        {
            while (true)
            {
                using var message = await ReadFrameAsync(_lifetime.Token).ConfigureAwait(false);
                var root = message.RootElement;
                var hasId = root.TryGetProperty("id", out var id);
                if (root.TryGetProperty("method", out var method))
                {
                    var name = method.GetString() ?? throw new JsonException("Missing language server method.");
                    root.TryGetProperty("params", out var parameters);
                    if (name is "window/logMessage" or "window/showMessage" or "window/showMessageRequest")
                        LogMessage(parameters);
                    if (hasId)
                        await RespondAsync(name, id, parameters).ConfigureAwait(false);
                    else
                        Notification?.Invoke(name, parameters.ValueKind == JsonValueKind.Undefined ? default : parameters.Clone());
                }
                else if (hasId && id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var number)
                    && _pending.TryRemove(number, out var completion))
                {
                    if (root.TryGetProperty("error", out var error))
                        completion.TrySetException(new CommandException($"Language server: {error.GetProperty("message").GetString()}"));
                    else if (root.TryGetProperty("result", out var result))
                        completion.TrySetResult(result.Clone());
                    else
                        completion.TrySetException(new JsonException("Missing language server result."));
                }
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or InvalidOperationException
            or KeyNotFoundException or OperationCanceledException)
        {
            if (!_lifetime.IsCancellationRequested)
                failure = error;
        }
        finally
        {
            if (!_lifetime.IsCancellationRequested)
                Log?.Write($"[client] Disconnected: {failure.Message}");
            await _lifetime.CancelAsync().ConfigureAwait(false);
            foreach (var request in _pending.Values)
                request.TrySetException(failure);
        }
    }

    private void LogMessage(JsonElement parameters)
    {
        if (Log is null || parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.String)
            return;
        var level = parameters.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Number ? type.GetInt32() : 4;
        Log.Write($"[{level switch { 1 => "error", 2 => "warning", 3 => "info", 5 => "debug", _ => "log" }}] {message.GetString()}");
    }

    private async Task ReadErrorsAsync(StreamReader errors)
    {
        while (await errors.ReadLineAsync().ConfigureAwait(false) is { } line)
            Log?.Write($"[stderr] {line}");
    }

    private async Task RespondAsync(string method, JsonElement id, JsonElement parameters)
    {
        var response = new JsonObject { ["id"] = JsonNode.Parse(id.GetRawText()) };
        switch (method)
        {
            case "workspace/configuration":
                response["result"] = new JsonArray([.. parameters.GetProperty("items").EnumerateArray()
                    .Select(item => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("section", out var section)
                        && section.ValueKind == JsonValueKind.String ? Setting(section.GetString()!) : null)]);
                break;
            case "workspace/workspaceFolders":
                response["result"] = new JsonArray(new JsonObject
                {
                    ["uri"] = _workspaceUri,
                    ["name"] = "Workspace",
                });
                break;
            case "client/registerCapability" or "client/unregisterCapability":
                try
                {
                    if (method == "client/registerCapability")
                        WatchedFiles?.Register(parameters);
                    else
                        WatchedFiles?.Unregister(parameters);
                    response["result"] = null;
                }
                catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException
                    or ArgumentException or UriFormatException or IOException)
                {
                    response["error"] = new JsonObject { ["code"] = -32602, ["message"] = error.Message };
                }

                break;
            case "window/workDoneProgress/create" or "window/showMessageRequest" or "window/showDocument":
                response["result"] = null;
                break;
            case "workspace/semanticTokens/refresh" or "workspace/diagnostic/refresh" or "workspace/inlayHint/refresh"
                or "workspace/codeLens/refresh":
                response["result"] = null;
                Notification?.Invoke(method, default);
                break;
            case "workspace/applyEdit":
                string? failure;
                try
                {
                    failure = ApplyEdit is { } apply && parameters.ValueKind == JsonValueKind.Object
                        && parameters.TryGetProperty("edit", out var edit)
                        ? await apply(edit.Clone()).ConfigureAwait(false)
                        : "The client can't apply edits here.";
                }
                catch (Exception error) when (error is InvalidDataException or IOException or JsonException)
                {
                    failure = error.Message;
                }

                response["result"] = failure is null
                    ? new JsonObject { ["applied"] = true }
                    : new JsonObject { ["applied"] = false, ["failureReason"] = failure };
                break;
            default:
                response["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Client method not supported." };
                break;
        }

        await SendAsync(response, _lifetime.Token).ConfigureAwait(false);
    }

    private async Task<JsonDocument> ReadFrameAsync(CancellationToken token)
    {
        var header = new StringBuilder();
        var next = new byte[1];
        do
        {
            if (header.Length >= 4096)
                throw new InvalidDataException("Invalid language server message header.");
            await _output.ReadExactlyAsync(next, token).ConfigureAwait(false);
            header.Append((char)next[0]);
        } while (header.Length < 4 || header[^4] != '\r' || header[^3] != '\n' || header[^2] != '\r' || header[^1] != '\n');

        const string prefix = "Content-Length:";
        var lengthHeader = header.ToString().Split("\r\n")
            .FirstOrDefault(line => line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        if (lengthHeader is null || !int.TryParse(lengthHeader.AsSpan(prefix.Length), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var length) || length is <= 0 or > 32 * 1024 * 1024)
            throw new InvalidDataException("Invalid language server message length.");

        var payload = new byte[length];
        await _output.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        return JsonDocument.Parse(payload);
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        // A write to a server that stopped reading may not observe cancellation; ending the client unblocks it.
        if (!await _writer.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
        {
            if (_process is { HasExited: false })
                _process.Kill();
            else
                _input.Dispose();
            await _writer.WaitAsync().ConfigureAwait(false);
        }

        try
        {
            _input.Dispose();
        }
        finally
        {
            _writer.Release();
        }

        if (_process is null)
        {
            await _reader.ConfigureAwait(false);
            _output.Dispose();
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await _process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            // Only terminate the client. The daemon may serve other editors.
            if (!_process.HasExited)
                _process.Kill();
            await _process.WaitForExitAsync().ConfigureAwait(false);
        }

        await _reader.ConfigureAwait(false);
        _output.Dispose();
        _process.StandardError.Dispose();
        try
        {
            await _stderr!.ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            // The client has exited and its log stream has been closed.
        }
        _process.Dispose();
    }
}
