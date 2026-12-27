using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentReview.Core.Hotlist;

/// <summary>A GitHub.com repository by its numeric ID, which survives renames and transfers.</summary>
public readonly record struct HotlistRepositoryKey
{
    public HotlistRepositoryKey(string host, long id)
    {
        Host = host.ToLowerInvariant();
        Id = id;
    }

    public string Host { get; }

    public long Id { get; }

    public override string ToString() => Host + "/" + Id.ToString(CultureInfo.InvariantCulture);
}

/// <summary>A GitHub team written as <c>org/slug</c>, compared case-insensitively.</summary>
public sealed partial record HotlistTeam(string Organization, string Slug)
{
    public bool Equals(HotlistTeam? other) => other is not null &&
        string.Equals(Organization, other.Organization, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Slug, other.Slug, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() => HashCode.Combine(
        StringComparer.OrdinalIgnoreCase.GetHashCode(Organization), StringComparer.OrdinalIgnoreCase.GetHashCode(Slug));

    public override string ToString() => Organization + "/" + Slug;

    public static bool TryParse(string? text, out HotlistTeam team)
    {
        team = null!;
        if (text?.Split('/') is not [var organization, var slug] ||
            !OrganizationPattern().IsMatch(organization) || !SlugPattern().IsMatch(slug))
            return false;
        team = new(organization, slug);
        return true;
    }

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?\z", RegexOptions.CultureInvariant)]
    private static partial Regex OrganizationPattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();
}

public enum HotlistTitleMatch
{
    /// <summary>The title starts with the entry.</summary>
    Prefix,

    /// <summary>The title is the entry.</summary>
    Whole,
}

public sealed record HotlistTitleEntry(string Text, HotlistTitleMatch Match);

/// <summary>A field of a rule set and why its value can't be saved.</summary>
/// <param name="Field">The field, with an index for list entries, as in <c>AutomatedTitles[1]</c>.</param>
public sealed record HotlistRuleError(string Field, string Message);

public sealed class HotlistRulesValidationException(ImmutableArray<HotlistRuleError> errors)
    : Exception("The hotlist rules aren't valid: " + string.Join(" ", errors.Select(error => $"{error.Field}: {error.Message}")))
{
    public ImmutableArray<HotlistRuleError> Errors { get; } = errors;
}

/// <summary>
/// How one repository's pull request notifications are filtered: whose reviews decide whether the viewer is still
/// needed, whose mentions are highlighted, and which automated updates are left out.
/// </summary>
public sealed partial class HotlistRuleSet
{
    public const string GitHubHost = "github.com";

    internal const string UnknownMatch = "The entry must match the start of a title or the whole title.";

    private HotlistRuleSet(HotlistRepositoryKey key, string repository, HotlistTeam eligibilityTeam,
        ImmutableArray<HotlistTeam> mentionAuthorTeams, ImmutableArray<HotlistTitleEntry> automatedTitles)
    {
        Key = key;
        Repository = repository;
        EligibilityTeam = eligibilityTeam;
        MentionAuthorTeams = mentionAuthorTeams;
        AutomatedTitles = automatedTitles;
    }

    public HotlistRepositoryKey Key { get; }

    /// <summary>The repository's <c>owner/name</c>, for display only.</summary>
    public string Repository { get; }

    /// <summary>The team whose reviews and comments decide whether a pull request still needs the viewer.</summary>
    public HotlistTeam EligibilityTeam { get; }

    /// <summary>Teams whose members' mentions of the viewer are highlighted.</summary>
    public ImmutableArray<HotlistTeam> MentionAuthorTeams { get; }

    public ImmutableArray<HotlistTitleEntry> AutomatedTitles { get; }

    /// <summary>The rules for dotnet/roslyn.</summary>
    public static HotlistRuleSet Roslyn { get; } = Create(GitHubHost, 29078997, "dotnet/roslyn", "dotnet/roslyn-compiler",
        ["dotnet/roslyn-compiler", "dotnet/roslyn-ide"],
        [
            new("Localized file check-in by OneLocBuild Task:", HotlistTitleMatch.Prefix),
            new("Update dependencies from dotnet/arcade", HotlistTitleMatch.Whole),
        ], out _)!;

    /// <summary>Builds a rule set, or reports every field that's invalid.</summary>
    public static HotlistRuleSet? Create(string? host, long repositoryId, string? repository, string? eligibilityTeam,
        IEnumerable<string?> mentionAuthorTeams, IEnumerable<HotlistTitleEntry?> automatedTitles,
        out ImmutableArray<HotlistRuleError> errors)
    {
        var problems = ImmutableArray.CreateBuilder<HotlistRuleError>();
        if (!string.Equals(host, GitHubHost, StringComparison.OrdinalIgnoreCase))
            problems.Add(new("Host", "Only github.com repositories are supported."));
        if (repositoryId <= 0)
            problems.Add(new("RepositoryId", "The repository ID must be a positive number."));
        if (repository?.Split('/') is not [var owner, var name] ||
            !new RepositoryRecord(Guid.Empty, GitHubHost, owner, name).HasValidName)
            problems.Add(new("Repository", "Use the repository's owner/name."));
        if (!HotlistTeam.TryParse(eligibilityTeam, out var eligibility))
            problems.Add(new("EligibilityTeam", "Use a team written as org/team."));

        var teams = ImmutableArray.CreateBuilder<HotlistTeam>();
        var index = 0;
        foreach (var text in mentionAuthorTeams)
        {
            var field = $"MentionAuthorTeams[{index++}]";
            if (!HotlistTeam.TryParse(text, out var team))
                problems.Add(new(field, "Use a team written as org/team."));
            else if (teams.Contains(team))
                problems.Add(new(field, $"{team} is already listed."));
            else
                teams.Add(team);
        }

        var titles = ImmutableArray.CreateBuilder<HotlistTitleEntry>();
        index = 0;
        foreach (var entry in automatedTitles)
        {
            var field = $"AutomatedTitles[{index++}]";
            if (entry is null || string.IsNullOrWhiteSpace(entry.Text))
                problems.Add(new(field, "The title can't be empty."));
            else if (entry.Text.Trim().Length != entry.Text.Length)
                problems.Add(new(field, "The title can't start or end with spaces."));
            else if (!Enum.IsDefined(entry.Match))
                problems.Add(new(field, UnknownMatch));
            else if (titles.Any(title => title.Match == entry.Match &&
                string.Equals(title.Text, entry.Text, StringComparison.OrdinalIgnoreCase)))
                problems.Add(new(field, $"'{entry.Text}' is already listed."));
            else
                titles.Add(entry);
        }

        errors = problems.ToImmutable();
        return errors.IsEmpty
            ? new(new(host!, repositoryId), repository!, eligibility, teams.ToImmutable(), titles.ToImmutable())
            : null;
    }

    /// <summary>
    /// Whether the title is an automated update, ignoring one leading bracketed branch name such as <c>[main]</c>.
    /// </summary>
    public bool IsAutomatedUpdate(string title)
    {
        title = BranchPrefix().Replace(title, "", 1);
        return AutomatedTitles.Any(entry => entry.Match == HotlistTitleMatch.Whole
            ? string.Equals(title, entry.Text, StringComparison.OrdinalIgnoreCase)
            : title.StartsWith(entry.Text, StringComparison.OrdinalIgnoreCase));
    }

    [GeneratedRegex(@"^\[[^\]]+\]\s*", RegexOptions.CultureInvariant)]
    private static partial Regex BranchPrefix();
}

/// <summary>The rule sets for every configured repository.</summary>
public sealed class HotlistRules
{
    private HotlistRules(ImmutableArray<HotlistRuleSet> ruleSets) => RuleSets = ruleSets;

    public ImmutableArray<HotlistRuleSet> RuleSets { get; }

    /// <summary>The rules that apply until any are saved.</summary>
    public static HotlistRules Default { get; } = new([HotlistRuleSet.Roslyn]);

    public static HotlistRules Empty { get; } = new([]);

    public static HotlistRules? Create(IEnumerable<HotlistRuleSet> ruleSets, out ImmutableArray<HotlistRuleError> errors)
    {
        var problems = ImmutableArray.CreateBuilder<HotlistRuleError>();
        var sets = new List<HotlistRuleSet>();
        var index = 0;
        foreach (var ruleSet in ruleSets)
        {
            var earlier = sets.FindIndex(existing => existing.Key == ruleSet.Key);
            if (earlier >= 0)
            {
                problems.Add(new($"RuleSets[{index}]",
                    $"Repository {ruleSet.Key} already has rules in RuleSets[{earlier}] ({sets[earlier].Repository})."));
            }

            sets.Add(ruleSet);
            index++;
        }

        errors = problems.ToImmutable();
        return errors.IsEmpty ? new([.. sets]) : null;
    }

    public HotlistRuleSet? Find(HotlistRepositoryKey key) => RuleSets.FirstOrDefault(ruleSet => ruleSet.Key == key);
}
