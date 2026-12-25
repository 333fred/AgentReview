using System.Security.Cryptography;
using System.Text;

namespace AgentReview.Core;

/// <summary>Raised when a file changed on disk since it was loaded or last saved.</summary>
public sealed class LocalFileChangedException(string message) : IOException(message);

public enum LocalFileDiskState
{
    Unchanged,
    Changed,
    Missing,
    Unreadable,
}

public sealed record LocalFileDiskCheck(LocalFileDiskState State, Exception? Error = null);

/// <summary>
/// A checkout file as editable text. The text uses <c>\n</c> and omits the final line break; saving restores the
/// file's encoding, byte order mark, line breaks, and final line break, and refuses to overwrite changes made on disk.
/// </summary>
public sealed class LocalTextFile
{
    private const int WindowsSharingViolation = unchecked((int)0x80070020);
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly byte[] _preamble;
    private byte[] _hash;

    private LocalTextFile(string root, string path, string fullPath, Encoding encoding, byte[] preamble,
        string newLine, bool finalNewLine, bool mixedNewLines, string text, byte[] hash)
    {
        Root = root;
        Path = path;
        FullPath = fullPath;
        Encoding = encoding;
        _preamble = preamble;
        NewLine = newLine;
        HasFinalNewLine = finalNewLine;
        HasMixedNewLines = mixedNewLines;
        Text = text;
        _hash = hash;
    }

    public string Root { get; }

    /// <summary>The path relative to <see cref="Root"/>.</summary>
    public string Path { get; }

    public string FullPath { get; }

    public Encoding Encoding { get; }

    /// <summary>The byte order mark the file starts with, if any.</summary>
    public ReadOnlySpan<byte> Preamble => _preamble;

    /// <summary>The line break saving writes: the file's most common one, or the platform's for a file without any.</summary>
    public string NewLine { get; }

    public bool HasFinalNewLine { get; }

    /// <summary>True when the file mixes line breaks, which saving makes uniform.</summary>
    public bool HasMixedNewLines { get; }

    /// <summary>The text as loaded, or as last saved.</summary>
    public string Text { get; private set; }

    /// <summary>Loads a checkout file, or fails when it's outside the checkout, too large, or not valid text in its encoding.</summary>
    public static async Task<LocalTextFile> LoadAsync(string root, string path, int maximumBytes, CancellationToken cancellationToken)
    {
        var full = CheckoutPaths.Resolve(root, path) ?? throw new IOException("The file is outside its checkout.");
        var bytes = await CheckoutPaths.ReadBytesAsync(root, path, maximumBytes, cancellationToken).ConfigureAwait(false);
        return Parse(root, path, full, bytes);
    }

    internal static LocalTextFile Parse(string root, string path, string full, byte[] bytes)
    {
        var (encoding, preamble) = Detect(bytes);
        string decoded;
        try
        {
            decoded = encoding.GetString(bytes, preamble.Length, bytes.Length - preamble.Length);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("This file isn't valid UTF-8 text.");
        }

        if (decoded.Contains('\0'))
            throw new InvalidDataException("This file is binary.");

        var (crlf, lf, cr) = (0, 0, 0);
        for (var i = 0; i < decoded.Length; i++)
        {
            if (decoded[i] == '\r')
            {
                if (i + 1 < decoded.Length && decoded[i + 1] == '\n')
                {
                    crlf++;
                    i++;
                }
                else
                {
                    cr++;
                }
            }
            else if (decoded[i] == '\n')
            {
                lf++;
            }
        }

        var newLine = crlf + lf + cr == 0 ? Environment.NewLine
            : crlf >= lf && crlf >= cr ? "\r\n" : lf >= cr ? "\n" : "\r";
        var mixed = (crlf > 0 ? 1 : 0) + (lf > 0 ? 1 : 0) + (cr > 0 ? 1 : 0) > 1;
        // Only CR and LF break lines here; other Unicode separators are text, as they are to Git and compilers.
        var text = decoded.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var final = text.EndsWith('\n');
        if (final)
            text = text[..^1];
        return new(root, path, full, encoding, preamble, newLine, final, mixed, text, SHA256.HashData(bytes));
    }

    private static (Encoding Encoding, byte[] Preamble) Detect(byte[] bytes)
    {
        ReadOnlySpan<byte> span = bytes;
        if (span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            return (StrictUtf8, [0xEF, 0xBB, 0xBF]);
        if (span.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0xFE, 0xFF]))
            return (new UTF32Encoding(bigEndian: true, byteOrderMark: false, throwOnInvalidCharacters: true), [0x00, 0x00, 0xFE, 0xFF]);
        if (span.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE, 0x00, 0x00]))
            return (new UTF32Encoding(bigEndian: false, byteOrderMark: false, throwOnInvalidCharacters: true), [0xFF, 0xFE, 0x00, 0x00]);
        if (span.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
            return (new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true), [0xFF, 0xFE]);
        if (span.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
            return (new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true), [0xFE, 0xFF]);
        return (StrictUtf8, []);
    }

    /// <summary>The file's bytes for <paramref name="text"/>, in its encoding and line breaks.</summary>
    public byte[] Encode(string text)
    {
        var content = NewLine == "\n" ? text : text.Replace("\n", NewLine, StringComparison.Ordinal);
        if (HasFinalNewLine)
            content += NewLine;
        var body = Encoding.GetBytes(content);
        var bytes = new byte[_preamble.Length + body.Length];
        _preamble.CopyTo(bytes, 0);
        body.CopyTo(bytes, _preamble.Length);
        return bytes;
    }

    /// <summary>Compares the file on disk with the content it was loaded or saved with.</summary>
    public async Task<LocalFileDiskCheck> CheckOnDiskAsync(int maximumBytes, CancellationToken cancellationToken)
    {
        try
        {
            var bytes = await CheckoutPaths.ReadBytesAsync(Root, Path, maximumBytes, cancellationToken).ConfigureAwait(false);
            return new(SHA256.HashData(bytes).AsSpan().SequenceEqual(_hash)
                ? LocalFileDiskState.Unchanged : LocalFileDiskState.Changed);
        }
        catch (FileNotFoundException)
        {
            return new(LocalFileDiskState.Missing);
        }
        catch (DirectoryNotFoundException)
        {
            return new(LocalFileDiskState.Missing);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new(LocalFileDiskState.Unreadable, error);
        }
    }

    /// <summary>True when the file on disk still has the content it was loaded or saved with.</summary>
    public async Task<bool> IsUnchangedOnDiskAsync(int maximumBytes, CancellationToken cancellationToken)
    {
        var check = await CheckOnDiskAsync(maximumBytes, cancellationToken).ConfigureAwait(false);
        if (check.State == LocalFileDiskState.Unreadable)
            throw check.Error!;
        return check.State == LocalFileDiskState.Unchanged;
    }

    /// <summary>
    /// Writes <paramref name="text"/>, replacing the file in one step. Unless <paramref name="force"/> is set, fails with
    /// <see cref="LocalFileChangedException"/> when the file changed on disk since it was loaded or last saved. Another
    /// process can still change the file between the final check and the replacement; nothing locks it.
    /// </summary>
    public Task SaveAsync(string text, bool force, int maximumBytes, CancellationToken cancellationToken) =>
        SaveAsync(text, force, maximumBytes, TimeProvider.System, cancellationToken);

    internal async Task SaveAsync(string text, bool force, int maximumBytes, TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        for (var retries = 0; ; retries++)
        {
            try
            {
                await SaveOnceAsync(text, force, maximumBytes, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (IOException error) when (OperatingSystem.IsWindows() && error.HResult == WindowsSharingViolation && retries < 3)
            {
                // Retry the whole attempt so a file changed while blocked is checked again.
                await Task.Delay(TimeSpan.FromMilliseconds(50), timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task SaveOnceAsync(string text, bool force, int maximumBytes, CancellationToken cancellationToken)
    {
        if (CheckoutPaths.Resolve(Root, Path) is not { } full || !string.Equals(full, FullPath, StringComparison.Ordinal))
            throw new IOException("The file is no longer inside its checkout.");
        var before = await CheckOnDiskAsync(maximumBytes, cancellationToken).ConfigureAwait(false);
        if (before.State == LocalFileDiskState.Unreadable)
            throw before.Error!;
        if (!force && before.State != LocalFileDiskState.Unchanged)
            throw new LocalFileChangedException("The file changed on disk since it was opened.");

        var bytes = Encode(text);
        // Saving past the read limit would leave a file this editor can't reopen or check for changes.
        if (bytes.Length > maximumBytes)
            throw new IOException("The file would be too large to open again.");

        var directory = System.IO.Path.GetDirectoryName(full)!;
        var temporary = System.IO.Path.Combine(directory, $".{System.IO.Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(temporary, options))
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);

            var onDisk = await CheckOnDiskAsync(maximumBytes, cancellationToken).ConfigureAwait(false);
            if (onDisk.State == LocalFileDiskState.Unreadable)
                throw onDisk.Error!;
            if (!force && onDisk.State != LocalFileDiskState.Unchanged)
                throw new LocalFileChangedException("The file changed on disk while it was being saved.");
            if (onDisk.State != LocalFileDiskState.Missing)
            {
                if ((File.GetAttributes(full) & FileAttributes.ReadOnly) != 0)
                    throw new UnauthorizedAccessException("The file is read-only.");
                // Replacing renames over the original, so carry its permissions; Windows keeps them itself.
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temporary, File.GetUnixFileMode(full));
                File.Replace(temporary, full, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temporary, full);
            }
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }

        Text = text;
        _hash = SHA256.HashData(bytes);
    }
}
