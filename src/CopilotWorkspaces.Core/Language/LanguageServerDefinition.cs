namespace CopilotWorkspaces.Core.Language;

/// <summary>How to start a language server, and which files it serves.</summary>
/// <param name="ReadyNotification">
/// A notification the server sends once its workspace is loaded, or null when it's ready after <c>initialized</c>.
/// </param>
internal sealed record LanguageServerDefinition(
    string Name, string Executable, string Arguments, string LanguageId, IReadOnlyList<string> Extensions,
    string? ReadyNotification)
{
    /// <summary>
    /// Roslyn's thin client in daemon mode, so sessions share one server process per user and version while each
    /// keeps its own workspace. The server loads the checkout's projects, which can run their build logic.
    /// </summary>
    public static LanguageServerDefinition Roslyn { get; } = new(
        "Roslyn", "roslyn-language-server",
        "--stdio --daemon-mode --autoLoadProjects --telemetryLevel off --logLevel Warning",
        "csharp", [".cs"], "workspace/projectInitializationComplete");

    public static IReadOnlyList<LanguageServerDefinition> All { get; } = [Roslyn];

    /// <summary>The server for a file, or null when none serves it.</summary>
    public static LanguageServerDefinition? For(string path)
    {
        var extension = System.IO.Path.GetExtension(path);
        return All.FirstOrDefault(server => server.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase));
    }
}
