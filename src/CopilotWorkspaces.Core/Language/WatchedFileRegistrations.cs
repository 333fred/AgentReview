using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotWorkspaces.Core.FileWatching;

namespace CopilotWorkspaces.Core.Language;

/// <summary>
/// Serves a language server's <c>workspace/didChangeWatchedFiles</c> registrations from the app's shared watchers, so
/// the server doesn't open its own. Changes are batched briefly, since a checkout or build touches many files at once.
/// </summary>
internal sealed class WatchedFileRegistrations : IDisposable
{
    public const string Method = "workspace/didChangeWatchedFiles";

    private readonly Lock _gate = new();
    private readonly FileWatchService _watchers;
    private readonly string _root;
    private readonly Func<JsonObject, Task> _send;
    private readonly Dictionary<string, List<IDisposable>> _registrations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _pending = new(StringComparer.Ordinal);
    private readonly TimeSpan _delay;
    private bool _flushScheduled;
    private bool _disposed;

    public WatchedFileRegistrations(FileWatchService watchers, string root, Func<JsonObject, Task> send, TimeSpan? delay = null)
    {
        _watchers = watchers;
        _root = root;
        _send = send;
        _delay = delay ?? TimeSpan.FromMilliseconds(100);
    }

    /// <summary>The registrations held, for diagnostics.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
                return _registrations.Count;
        }
    }

    /// <summary>Handles <c>client/registerCapability</c>, ignoring registrations for other methods.</summary>
    public void Register(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("registrations", out var registrations) || registrations.ValueKind != JsonValueKind.Array)
            return;

        foreach (var registration in registrations.EnumerateArray())
        {
            if (registration.GetProperty("method").GetString() != Method)
                continue;
            var id = registration.GetProperty("id").GetString() ?? throw new JsonException("Registration without an id.");
            var leases = new List<IDisposable>();
            if (registration.TryGetProperty("registerOptions", out var options)
                && options.TryGetProperty("watchers", out var watchers) && watchers.ValueKind == JsonValueKind.Array)
            {
                foreach (var watcher in watchers.EnumerateArray())
                {
                    if (Parse(watcher) is { } entry)
                        leases.Add(_watchers.Watch(entry.Base, entry.Recursive, change => Changed(entry, change)));
                }
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    leases.ForEach(lease => lease.Dispose());
                    return;
                }

                if (_registrations.Remove(id, out var replaced))
                    replaced.ForEach(lease => lease.Dispose());
                _registrations[id] = leases;
            }
        }
    }

    /// <summary>Handles <c>client/unregisterCapability</c>.</summary>
    public void Unregister(JsonElement parameters)
    {
        // The protocol spells the property "unregisterations".
        if (!parameters.TryGetProperty("unregisterations", out var unregistrations) && !parameters.TryGetProperty("unregistrations", out unregistrations)
            || unregistrations.ValueKind != JsonValueKind.Array)
            return;

        foreach (var unregistration in unregistrations.EnumerateArray())
        {
            if (unregistration.GetProperty("method").GetString() != Method || unregistration.GetProperty("id").GetString() is not { } id)
                continue;
            List<IDisposable>? leases;
            lock (_gate)
                _registrations.Remove(id, out leases);
            leases?.ForEach(lease => lease.Dispose());
        }
    }

    private Entry? Parse(JsonElement watcher)
    {
        var kind = watcher.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind == JsonValueKind.Number
            ? kindElement.GetInt32() : 7;
        if (!watcher.TryGetProperty("globPattern", out var glob))
            return null;

        string directory;
        string pattern;
        if (glob.ValueKind == JsonValueKind.String)
        {
            directory = _root;
            pattern = glob.GetString()!;
        }
        else if (glob.ValueKind == JsonValueKind.Object && glob.TryGetProperty("baseUri", out var baseUri)
            && glob.TryGetProperty("pattern", out var relative))
        {
            var uri = baseUri.ValueKind == JsonValueKind.String ? baseUri.GetString() : baseUri.GetProperty("uri").GetString();
            if (uri is null || FileUris.ToPath(uri) is not { } local)
                return null;
            directory = local;
            pattern = relative.GetString()!;
        }
        else
        {
            return null;
        }

        return new(FileWatchService.Normalize(directory), pattern.Contains('/') || pattern.Contains("**", StringComparison.Ordinal),
            new GlobPattern(pattern), kind);
    }

    private void Changed(Entry entry, FileChange change)
    {
        var type = (int)change.Kind;
        // WatchKind is a bit set: 1 created, 2 changed, 4 deleted.
        if ((entry.Kind & (1 << (type - 1))) == 0 || !entry.Pattern.IsMatch(Path.GetRelativePath(entry.Base, change.Path)))
            return;

        var uri = FileUris.FromPath(change.Path);
        lock (_gate)
        {
            if (_disposed)
                return;
            // A file created and then written in one batch is still new to the server.
            _pending[uri] = _pending.TryGetValue(uri, out var earlier) && earlier == 1 && type == 2 ? 1 : type;
            if (_flushScheduled)
                return;
            _flushScheduled = true;
        }

        _ = FlushAsync();
    }

    private async Task FlushAsync()
    {
        await Task.Delay(_delay).ConfigureAwait(false);
        JsonArray changes;
        lock (_gate)
        {
            _flushScheduled = false;
            if (_disposed || _pending.Count == 0)
                return;
            changes = new JsonArray([.. _pending.Select(JsonNode? (change) => new JsonObject { ["uri"] = change.Key, ["type"] = change.Value })]);
            _pending.Clear();
        }

        try
        {
            await _send(new JsonObject { ["changes"] = changes }).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // The session ended; its replacement registers again.
        }
    }

    public void Dispose()
    {
        List<IDisposable>[] leases;
        lock (_gate)
        {
            _disposed = true;
            leases = [.. _registrations.Values];
            _registrations.Clear();
            _pending.Clear();
        }

        foreach (var lease in leases.SelectMany(list => list))
            lease.Dispose();
    }

    private sealed record Entry(string Base, bool Recursive, GlobPattern Pattern, int Kind);
}
