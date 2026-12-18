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
        "csharp", [".cs"], "workspace/projectInitializationComplete")
    {
        // roslyn.nvim's suggested hints, and the references lens; test lenses run through an editor's test explorer.
        Settings = """
            {
              "csharp|inlay_hints": {
                "csharp_enable_inlay_hints_for_implicit_object_creation": true,
                "csharp_enable_inlay_hints_for_implicit_variable_types": true,
                "csharp_enable_inlay_hints_for_lambda_parameter_types": true,
                "csharp_enable_inlay_hints_for_types": true,
                "dotnet_enable_inlay_hints_for_indexer_parameters": true,
                "dotnet_enable_inlay_hints_for_literal_parameters": true,
                "dotnet_enable_inlay_hints_for_object_creation_parameters": true,
                "dotnet_enable_inlay_hints_for_other_parameters": true,
                "dotnet_enable_inlay_hints_for_parameters": true,
                "dotnet_suppress_inlay_hints_for_parameters_that_differ_only_by_suffix": true,
                "dotnet_suppress_inlay_hints_for_parameters_that_match_argument_name": true,
                "dotnet_suppress_inlay_hints_for_parameters_that_match_method_intent": true
              },
              "csharp|code_lens": {
                "dotnet_enable_references_code_lens": true,
                "dotnet_enable_tests_code_lens": false
              }
            }
            """,
    };

    /// <summary>
    /// The settings the server reads through <c>workspace/configuration</c>, as JSON whose keys are sections; a
    /// dotted section such as <c>a.b</c> reads key <c>b</c> under <c>a</c>, as Neovim's client does.
    /// </summary>
    public string? Settings { get; init; }

    public static IReadOnlyList<LanguageServerDefinition> All { get; } = [Roslyn];

    /// <summary>The server for a file, or null when none serves it.</summary>
    public static LanguageServerDefinition? For(string path)
    {
        var extension = System.IO.Path.GetExtension(path);
        return All.FirstOrDefault(server => server.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase));
    }
}
