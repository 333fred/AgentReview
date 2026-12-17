namespace CopilotWorkspaces.Core.Language;

/// <summary>Conversions between file paths and the <c>file:</c> URIs language servers use.</summary>
internal static class FileUris
{
    public static string FromPath(string path) => new Uri(Path.GetFullPath(path)).AbsoluteUri;

    /// <summary>
    /// The local path of a <c>file:</c> URI, or null for other URIs. Servers such as Roslyn percent-encode the drive
    /// colon (<c>file:///c%3A/...</c>), which <see cref="Uri.LocalPath"/> leaves as <c>/c:/...</c>.
    /// </summary>
    public static string? ToPath(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || !parsed.IsFile)
            return null;
        if (parsed.IsUnc)
            return parsed.LocalPath;

        var path = Uri.UnescapeDataString(parsed.AbsolutePath);
        if (OperatingSystem.IsWindows())
        {
            if (path.Length >= 3 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':')
                path = path[1..];
            path = path.Replace('/', '\\');
        }

        return Path.GetFullPath(path);
    }
}
