using System.Text.Json;
using CopilotWorkspaces.Core;
using CopilotWorkspaces.Core.Language;
using CopilotWorkspaces.Core.Text;
using CopilotWorkspaces.Desktop.Editor;

namespace CopilotWorkspaces.Desktop;

/// <summary>
/// Keeps a window's file buffers open in the language servers of the checkouts the user trusts, as an editor does:
/// a buffer opens when it's loaded or its checkout is trusted, sends every edit, reports saves, and closes when it's
/// replaced or the window closes. Every view of a file shares its buffer, so the server sees one text per file.
/// Call it on the UI thread, where buffers are edited.
/// </summary>
internal sealed class LanguageDocuments : IAsyncDisposable
{
    private static readonly StringComparer s_paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly LanguageWorkspaces _servers = new();
    private readonly HashSet<string> _trusted = new(s_paths);
    private readonly List<Buffer> _buffers = [];
    private bool _disposed;

    /// <summary>Whether language servers may load the checkout, which can run its build logic.</summary>
    public bool IsTrusted(string root) => _trusted.Contains(Normalize(root));

    /// <summary>Lets language servers load the checkout, and opens its buffers in them.</summary>
    public void Trust(string root)
    {
        if (_disposed || !_trusted.Add(root = Normalize(root)))
            return;
        foreach (var (server, _) in _buffers.Where(buffer => s_paths.Equals(buffer.Root, root))
            .Select(buffer => (buffer.Server, buffer.Root)).Distinct().ToArray())
            _ = ConnectAsync(server, root);
    }

    /// <summary>Starts mirroring a checkout file's buffer.</summary>
    public void Track(CodeBlock block)
    {
        if (_disposed || block.File is not { } file || _buffers.Any(buffer => ReferenceEquals(buffer.Block, block))
            || LanguageServerDefinition.For(file.Path) is not { } server)
            return;

        var buffer = new Buffer(block, server, Normalize(file.Root), file.FullPath);
        _buffers.Add(buffer);
        if (_trusted.Contains(buffer.Root))
            _ = ConnectAsync(server, buffer.Root);
    }

    /// <summary>Stops mirroring a buffer the window no longer keeps, so its server reads the file on disk again.</summary>
    public void Untrack(CodeBlock block)
    {
        var index = _buffers.FindIndex(buffer => ReferenceEquals(buffer.Block, block));
        if (index < 0)
            return;
        Detach(_buffers[index]);
        _buffers.RemoveAt(index);
    }

    /// <summary>Reports that a buffer was written to disk with <paramref name="saved"/> as its text.</summary>
    public void Saved(CodeBlock block, TextSnapshot saved)
    {
        if (_buffers.Find(buffer => ReferenceEquals(buffer.Block, block)) is { Workspace: { } workspace } open)
            workspace.Save(open.Path, saved);
    }

    /// <summary>
    /// The session that serves <paramref name="path"/> in a trusted checkout, with the window's buffers open in it, or
    /// null when no server serves the file or the checkout isn't trusted.
    /// </summary>
    public async Task<LanguageWorkspace?> WorkspaceAsync(string root, string path, CancellationToken token)
    {
        root = Normalize(root);
        if (_disposed || !_trusted.Contains(root) || LanguageServerDefinition.For(path) is not { } server)
            return null;

        var workspace = await _servers.GetAsync(server, root, token);
        Attach(server, root, workspace);
        return _disposed ? null : workspace;
    }

    private async Task ConnectAsync(LanguageServerDefinition server, string root)
    {
        try
        {
            Attach(server, root, await _servers.GetAsync(server, root, CancellationToken.None));
        }
        catch (Exception error) when (error is CommandException or IOException or InvalidDataException or JsonException
            or OperationCanceledException or ObjectDisposedException)
        {
            // Features that use the server report why it's unavailable, and the next one tries again.
        }
    }

    /// <summary>Opens the checkout's buffers in a session, including a restarted one that has none of them yet.</summary>
    private void Attach(LanguageServerDefinition server, string root, LanguageWorkspace workspace)
    {
        if (_disposed)
            return;

        foreach (var buffer in _buffers)
        {
            if (buffer.Server != server || !s_paths.Equals(buffer.Root, root) || ReferenceEquals(buffer.Workspace, workspace))
                continue;

            Detach(buffer);
            var document = buffer.Block.Document;
            // Opening and subscribing together, on the thread that edits, means no edit falls between them.
            workspace.Open(buffer.Path, server.LanguageId, document.Current);
            buffer.Workspace = workspace;
            buffer.Changed = edit => workspace.Change(buffer.Path, edit);
            document.Changed += buffer.Changed;
        }
    }

    private static void Detach(Buffer buffer)
    {
        if (buffer.Changed is { } changed)
            buffer.Block.Document.Changed -= changed;
        if (buffer.Workspace is { IsConnected: true } workspace)
            workspace.Close(buffer.Path);
        buffer.Changed = null;
        buffer.Workspace = null;
    }

    private static string Normalize(string root) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var buffer in _buffers)
            Detach(buffer);
        _buffers.Clear();
        await _servers.DisposeAsync();
    }

    private sealed class Buffer(CodeBlock block, LanguageServerDefinition server, string root, string path)
    {
        public CodeBlock Block { get; } = block;
        public LanguageServerDefinition Server { get; } = server;
        public string Root { get; } = root;
        public string Path { get; } = path;
        public LanguageWorkspace? Workspace { get; set; }
        public Action<DocumentEdit>? Changed { get; set; }
    }
}
