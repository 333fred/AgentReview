using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentReview.Core.Hotlist;

/// <summary>The rules a load found, or why the saved rules couldn't be used.</summary>
/// <param name="Rules">The saved rules, or the defaults when none were ever saved; null when <see cref="Error"/> is set.</param>
public sealed record HotlistRulesLoad(HotlistRules? Rules, string? Error);

/// <summary>
/// Persists hotlist rules as a versioned JSON file. A file this build can't read is reported and kept as it is, so
/// a newer build's rules or a hand edit aren't lost. The last save wins.
/// </summary>
public sealed class HotlistRulesStore(string filePath)
{
    private const int Version = 1;

    public string FilePath { get; } = Path.GetFullPath(filePath);

    public static HotlistRulesStore CreateDefault() =>
        new(Path.Combine(WorkspaceCatalogStore.DefaultDirectory, "hotlist-rules.json"));

    public HotlistRulesLoad Load()
    {
        string json;
        try
        {
            json = File.ReadAllText(FilePath);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(HotlistRules.Default, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new(null, $"The hotlist rules in {FilePath} couldn't be read: {error.Message}");
        }

        return Parse(json);
    }

    /// <summary>Saves the rules, unless the file holds rules this build couldn't load.</summary>
    /// <exception cref="InvalidDataException">The existing file couldn't be loaded, so it's left as it is.</exception>
    public void Save(HotlistRules rules)
    {
        if (File.Exists(FilePath) && Load().Error is { } error)
            throw new InvalidDataException(error);

        var file = new RulesFile
        {
            Version = Version,
            RuleSets = [.. rules.RuleSets.Select(ruleSet => new RuleSetEntry
            {
                Host = GitHubDotCom.Host,
                RepositoryId = ruleSet.Key.Id,
                Repository = ruleSet.Repository,
                EligibilityTeam = ruleSet.EligibilityTeam.ToString(),
                MentionAuthorTeams = [.. ruleSet.MentionAuthorTeams.Select(team => team.ToString())],
                AutomatedTitles = [.. ruleSet.AutomatedTitles.Select(title => new TitleEntry
                {
                    Text = title.Text,
                    Match = title.Match == HotlistTitleMatch.Whole ? "whole" : "prefix",
                })],
            })],
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(file, HotlistRulesJsonContext.Default.RulesFile);

        var directory = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(FilePath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private HotlistRulesLoad Parse(string json)
    {
        RulesFile? file;
        try
        {
            // The version is read on its own first, since a newer file's shape may not deserialize.
            using (var document = JsonDocument.Parse(json))
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("version", out var version) || version.ValueKind == JsonValueKind.Null)
                    return Invalid("it has no version.");
                // Read from the text, since conversions round fractions and reject numbers that are merely large.
                var text = version.ValueKind == JsonValueKind.Number ? version.GetRawText() : "";
                if (text.Length == 0 || text[0] == '0' || !text.All(char.IsAsciiDigit))
                    return Invalid("its version must be a positive whole number, such as 1.");
                if (text.Length > 9 || int.Parse(text, CultureInfo.InvariantCulture) > Version)
                {
                    return new(null, $"The hotlist rules in {FilePath} were saved by a newer version of AgentReview " +
                        $"(format {text}); this version reads format {Version}.");
                }
            }

            file = JsonSerializer.Deserialize(json, HotlistRulesJsonContext.Default.RulesFile);
        }
        catch (JsonException error)
        {
            return Invalid(error.Message);
        }

        if (file?.RuleSets is not { } entries)
            return Invalid("it has no rule sets.");

        var ruleSets = new List<HotlistRuleSet>();
        foreach (var (entry, index) in entries.Select((entry, index) => (entry, index)))
        {
            // An unknown match keeps its text, so validation reports the match rather than an empty title.
            static HotlistTitleEntry? Title(TitleEntry? title) => title is null ? null : new(title.Text ?? "",
                title.Match switch
                {
                    "prefix" => HotlistTitleMatch.Prefix,
                    "whole" => HotlistTitleMatch.Whole,
                    _ => (HotlistTitleMatch)(-1),
                });

            if (entry is null)
                return Invalid($"rule set {index} is empty.");
            string[] missing =
            [
                .. entry.Host is null ? ["host"] : Array.Empty<string>(),
                .. entry.RepositoryId is null ? ["repositoryId"] : Array.Empty<string>(),
                .. entry.Repository is null ? ["repository"] : Array.Empty<string>(),
                .. entry.EligibilityTeam is null ? ["eligibilityTeam"] : Array.Empty<string>(),
                .. entry.MentionAuthorTeams is null ? ["mentionAuthorTeams"] : Array.Empty<string>(),
                .. entry.AutomatedTitles is null ? ["automatedTitles"] : Array.Empty<string>(),
            ];
            if (missing.Length != 0)
                return Invalid($"rule set {index} has no {string.Join(", ", missing)}.");
            var ruleSet = HotlistRuleSet.Create(entry.Host, entry.RepositoryId!.Value, entry.Repository, entry.EligibilityTeam,
                entry.MentionAuthorTeams!, entry.AutomatedTitles!.Select(Title), out var errors);
            if (ruleSet is null)
            {
                return Invalid($"rule set {index} is invalid. " +
                    string.Join(" ", errors.Select(error => $"{JsonName(error.Field)}: {(error.Message == HotlistRuleSet.UnknownMatch
                        ? "match must be \"prefix\" or \"whole\"." : error.Message)}")));
            }
            ruleSets.Add(ruleSet);
        }

        return HotlistRules.Create(ruleSets, out var duplicates) is { } rules
            ? new(rules, null)
            : Invalid(string.Join(" ", duplicates.Select(error => $"{JsonName(error.Field)}: {error.Message}")));
    }

    /// <summary>A rule field as the file names it, such as <c>automatedTitles[1]</c>.</summary>
    private static string JsonName(string field) => char.ToLowerInvariant(field[0]) + field[1..];

    private HotlistRulesLoad Invalid(string reason) =>
        new(null, $"The hotlist rules in {FilePath} couldn't be read: {reason}");

    internal sealed class RulesFile
    {
        public int Version { get; set; }

        public RuleSetEntry?[]? RuleSets { get; set; }
    }

    internal sealed class RuleSetEntry
    {
        public string? Host { get; set; }

        public long? RepositoryId { get; set; }

        public string? Repository { get; set; }

        public string? EligibilityTeam { get; set; }

        public string?[]? MentionAuthorTeams { get; set; }

        public TitleEntry?[]? AutomatedTitles { get; set; }
    }

    internal sealed class TitleEntry
    {
        public string? Text { get; set; }

        public string? Match { get; set; }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(HotlistRulesStore.RulesFile))]
internal sealed partial class HotlistRulesJsonContext : JsonSerializerContext;
