using System.Collections.Immutable;
using System.Text.Json;
using AgentReview.Core;

namespace AgentReview.Desktop;

/// <param name="Excluded">
/// The products the user turned off. Choices are kept as exclusions, so a product a load didn't happen to list stays shown.
/// </param>
/// <param name="Error">
/// That the saved choices couldn't be read when this choice was loaded. It says nothing of the rows or the file since, as a
/// choice saved later may be in effect.
/// </param>
internal sealed record InsertionProductChoice(ImmutableArray<string> Excluded, string? Error)
{
    /// <summary>The repositories whose Maestro flows the page shows, by normalized name.</summary>
    public ImmutableArray<string> Favorites { get; init; } = [];
}

/// <summary>
/// The insertion products and favorite repositories the user chose, kept as a versioned JSON file apart from the workspace
/// catalog. A file this build can't read is reported and left as it is.
/// </summary>
internal sealed class InsertionProducts(string filePath)
{
    private const int Version = 1;

    public string FilePath { get; } = Path.GetFullPath(filePath);

    public static InsertionProducts CreateDefault() =>
        new(Path.Combine(WorkspaceCatalogStore.DefaultDirectory, "insertion-products.json"));

    public InsertionProductChoice Load()
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(FilePath);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new([], null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Unreadable();
        }

        try
        {
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var version)
                || version.ValueKind != JsonValueKind.Number || version.GetRawText() != "1"
                || Strings(root, "excluded") is not { } excluded || Strings(root, "favorites") is not { } favorites)
                return Unreadable();
            return new([.. excluded.Distinct(StringComparer.Ordinal)], null)
            {
                Favorites = [.. favorites.Distinct(StringComparer.OrdinalIgnoreCase)],
            };
        }
        catch (JsonException)
        {
            return Unreadable();
        }
    }

    /// <summary>A list of strings, empty when absent, or null when it's anything else.</summary>
    private static string[]? Strings(JsonElement root, string name) =>
        !root.TryGetProperty(name, out var values) ? []
        : values.ValueKind == JsonValueKind.Array && values.EnumerateArray().All(value => value.ValueKind == JsonValueKind.String)
            ? [.. values.EnumerateArray().Select(value => value.GetString()!)] : null;

    /// <summary>Saves the whole choice, unless the file holds choices this build couldn't read.</summary>
    /// <exception cref="InvalidDataException">The existing file couldn't be read, so it's left as it is.</exception>
    public void Save(ImmutableArray<string> excluded, ImmutableArray<string> favorites)
    {
        if (Load().Error is { } error)
            throw new InvalidDataException(error);

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", Version);
            writer.WriteStartArray("excluded");
            foreach (var product in excluded)
                writer.WriteStringValue(product);
            writer.WriteEndArray();
            writer.WriteStartArray("favorites");
            foreach (var repository in favorites)
                writer.WriteStringValue(repository);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        var directory = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(FilePath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temporary, buffer.ToArray());
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private InsertionProductChoice Unreadable() =>
        new([], $"Couldn't read the product choices in {FilePath} when this page loaded.");
}
