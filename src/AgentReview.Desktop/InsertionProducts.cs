using System.Collections.Immutable;
using System.Text.Json;
using AgentReview.Core;

namespace AgentReview.Desktop;

/// <param name="Excluded">
/// The products the user turned off. Choices are kept as exclusions, so a product a load didn't happen to list stays shown.
/// </param>
/// <param name="Error">Why the saved choices couldn't be read; all products are shown meanwhile.</param>
internal sealed record InsertionProductChoice(ImmutableArray<string> Excluded, string? Error)
{
    /// <summary>Stands for titles no product was found in. Product names are never empty, so it can't name one.</summary>
    public const string Unknown = "";

    public bool Includes(string? product) => !Excluded.Contains(product ?? Unknown);
}

/// <summary>
/// The insertion products the user chose, kept as a versioned JSON file apart from the workspace catalog. A file this
/// build can't read is reported and left as it is.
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
                || version.ValueKind != JsonValueKind.Number || version.GetRawText() != "1")
                return Unreadable();
            if (!root.TryGetProperty("excluded", out var excluded))
                return new([], null);
            if (excluded.ValueKind != JsonValueKind.Array || excluded.EnumerateArray().Any(product => product.ValueKind != JsonValueKind.String))
                return Unreadable();
            return new([.. excluded.EnumerateArray().Select(product => product.GetString()!).Distinct(StringComparer.Ordinal)], null);
        }
        catch (JsonException)
        {
            return Unreadable();
        }
    }

    /// <summary>Saves the choice, unless the file holds choices this build couldn't read.</summary>
    /// <exception cref="InvalidDataException">The existing file couldn't be read, so it's left as it is.</exception>
    public void Save(ImmutableArray<string> excluded)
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
        new([], $"The product choices in {FilePath} couldn't be read, so every product is shown. The file was left unchanged.");
}
