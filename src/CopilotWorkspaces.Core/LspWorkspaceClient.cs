using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CopilotWorkspaces.Core;

// Owns one stdio connection. Callers must await each operation before starting the next.
internal sealed class LspWorkspaceClient : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Stream _input;
    private readonly BufferedStream _output;
    private readonly Task<string> _errors;
    private readonly string _executable;
    private int _nextId;

    public LspWorkspaceClient(string workspaceRoot, string executable, IReadOnlyList<string> arguments)
    {
        _executable = executable;
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workspaceRoot,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            _process = Process.Start(start) ?? throw new CommandException($"Couldn't start {executable}.");
        }
        catch (Win32Exception error)
        {
            throw new CommandException($"Couldn't start {executable}: {error.Message}", error);
        }

        _input = _process.StandardInput.BaseStream;
        _output = new BufferedStream(_process.StandardOutput.BaseStream);
        _errors = _process.StandardError.ReadToEndAsync();
    }

    public Task NotifyAsync(string method, JsonObject parameters, CancellationToken token) =>
        SendAsync(new JsonObject { ["method"] = method, ["params"] = parameters }, token);

    public async Task<JsonElement> RequestAsync(string method, JsonObject parameters, CancellationToken token)
    {
        var id = ++_nextId;
        await SendAsync(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters }, token)
            .ConfigureAwait(false);
        while (true)
        {
            using var message = await ReadAsync(token).ConfigureAwait(false);
            var root = message.RootElement;
            if (!root.TryGetProperty("id", out var responseId))
            {
                continue;
            }

            if (root.TryGetProperty("method", out var request))
            {
                await RespondAsync(root, request, responseId, token).ConfigureAwait(false);
                continue;
            }

            if (responseId.ValueKind != JsonValueKind.Number || responseId.GetInt32() != id)
            {
                continue;
            }

            if (root.TryGetProperty("error", out var error))
            {
                throw new CommandException($"{_executable} {method}: {error.GetProperty("message").GetString()}");
            }

            return root.GetProperty("result").Clone();
        }
    }

    public async Task WaitForNotificationAsync(string method, CancellationToken token)
    {
        while (true)
        {
            using var message = await ReadAsync(token).ConfigureAwait(false);
            var root = message.RootElement;
            if (!root.TryGetProperty("method", out var received))
            {
                continue;
            }

            if (root.TryGetProperty("id", out var id))
            {
                await RespondAsync(root, received, id, token).ConfigureAwait(false);
            }
            else if (received.GetString() == method)
            {
                return;
            }
        }
    }

    private Task RespondAsync(JsonElement root, JsonElement method, JsonElement id, CancellationToken token)
    {
        var response = new JsonObject { ["id"] = JsonNode.Parse(id.GetRawText()) };
        switch (method.GetString())
        {
            case "workspace/configuration":
                response["result"] = new JsonArray(new JsonNode?[root.GetProperty("params")
                    .GetProperty("items").GetArrayLength()]);
                break;
            case "window/workDoneProgress/create":
                response["result"] = null;
                break;
            default:
                response["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Client method not supported." };
                break;
        }

        return SendAsync(response, token);
    }

    private async Task SendAsync(JsonObject message, CancellationToken token)
    {
        message["jsonrpc"] = "2.0";
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        await _input.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {bytes.Length}\r\n\r\n"), token)
            .ConfigureAwait(false);
        await _input.WriteAsync(bytes, token).ConfigureAwait(false);
        await _input.FlushAsync(token).ConfigureAwait(false);
    }

    private async Task<JsonDocument> ReadAsync(CancellationToken token)
    {
        var header = new StringBuilder();
        var next = new byte[1];
        do
        {
            if (header.Length >= 4096)
            {
                throw new InvalidDataException($"{_executable} sent an invalid message header.");
            }

            if (await _output.ReadAsync(next, token).ConfigureAwait(false) == 0)
            {
                throw new EndOfStreamException($"{_executable} disconnected: {await _errors.WaitAsync(token).ConfigureAwait(false)}");
            }

            header.Append((char)next[0]);
        } while (header.Length < 4 || header[^4] != '\r' || header[^3] != '\n' || header[^2] != '\r' || header[^1] != '\n');

        const string prefix = "Content-Length:";
        var lengthHeader = header.ToString().Split("\r\n")
            .FirstOrDefault(line => line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        if (lengthHeader is null || !int.TryParse(lengthHeader.AsSpan(prefix.Length), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var length) || length is <= 0 or > 32 * 1024 * 1024)
        {
            throw new InvalidDataException($"{_executable} sent an invalid message length.");
        }

        var payload = new byte[length];
        await _output.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        return JsonDocument.Parse(payload);
    }

    public async ValueTask DisposeAsync()
    {
        _input.Dispose();
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException) when (_process.HasExited)
        {
        }

        await _process.WaitForExitAsync().ConfigureAwait(false);
        await _errors.ConfigureAwait(false);
        _output.Dispose();
        _process.Dispose();
    }
}
