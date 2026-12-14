using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CopilotWorkspaces.Core;

public sealed record SavedWorkspace(string Directory, string Name)
{
    [JsonIgnore]
    public string Icon => StringInfo.GetNextTextElement(Name).ToUpperInvariant();
}

public sealed class WorkspaceStore(string filePath)
{
    public string FilePath { get; } = Path.GetFullPath(filePath);

    public static StringComparer PathComparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static WorkspaceStore CreateDefault() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CopilotWorkspaces", "workspaces.json"));

    public async Task<SavedWorkspace[]> LoadAsync()
    {
        try
        {
            await using var stream = File.OpenRead(FilePath);
            var workspaces = await JsonSerializer.DeserializeAsync(stream, WorkspaceJsonContext.Default.SavedWorkspaceArray)
                .ConfigureAwait(false);
            if (workspaces is null || workspaces.Any(workspace => workspace is null ||
                    string.IsNullOrWhiteSpace(workspace.Name) || string.IsNullOrEmpty(workspace.Directory) ||
                    !Path.IsPathFullyQualified(workspace.Directory)) ||
                workspaces.Select(workspace => workspace.Directory).Distinct(PathComparer).Count() != workspaces.Length)
            {
                throw new JsonException("Invalid or duplicate workspace entries.");
            }

            return workspaces;
        }
        catch (FileNotFoundException)
        {
            return [];
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    public async Task SaveAsync(SavedWorkspace[] workspaces)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, workspaces, WorkspaceJsonContext.Default.SavedWorkspaceArray)
                    .ConfigureAwait(false);
            }

            File.Move(temporary, FilePath, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(SavedWorkspace[]))]
internal sealed partial class WorkspaceJsonContext : JsonSerializerContext;
