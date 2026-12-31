using System.Collections.Immutable;
using System.Text.Json;
using AgentReview.Core.AzureDevOps;

namespace AgentReview.Desktop;

/// <param name="Source">The normalized source repository.</param>
/// <param name="Target">The normalized target repository.</param>
/// <param name="Frequency">The update frequency as Maestro gave it, or null when it gave none.</param>
/// <param name="SourceUrl">The source repository's address without credentials, query or fragment, when Maestro gave a URL.</param>
/// <param name="TargetUrl">The target repository's address, in the same form.</param>
internal sealed record MaestroSubscription(string Source, string Target, string? Branch, string Channel, bool Enabled, string? Frequency,
    Uri? SourceUrl = null, Uri? TargetUrl = null)
{
    /// <summary>As in vs-insertions, a missing or blank frequency is none: Maestro never opens update pull requests.</summary>
    public bool FrequencyNone => string.IsNullOrWhiteSpace(Frequency) || Frequency.Trim().Equals("none", StringComparison.OrdinalIgnoreCase);
}

/// <param name="Branch">The branch the mapping publishes from, as Maestro gave it, or null when it gave none usable.</param>
internal sealed record MaestroDefaultChannel(string Repository, string Channel, bool Enabled, string? Branch = null);

/// <summary>The default channel a subscription's source publishes through, as far as the read could tell.</summary>
internal enum DefaultChannelState { None, Enabled, Disabled, Unknown }

internal sealed record MaestroFlow(MaestroSubscription Subscription, DefaultChannelState DefaultChannel)
{
    /// <summary>Whether Maestro flows it, with the subscription's state taking priority over the default channel's.</summary>
    public string State => !Subscription.Enabled ? "disabled"
        : Subscription.FrequencyNone ? "frequency: none — effectively disabled"
        : DefaultChannel switch
        {
            DefaultChannelState.Disabled => "default channel disabled — effectively disabled",
            DefaultChannelState.Unknown => "enabled state unknown",
            _ => "enabled",
        };

    public bool Active => Subscription.Enabled && !Subscription.FrequencyNone && DefaultChannel is not DefaultChannelState.Disabled;
}

/// <summary>One read's subscriptions, resolved against the default channels read with them, never against earlier ones.</summary>
/// <param name="ChannelsError">Why the default channels couldn't be read, leaving enabled subscriptions' state unknown.</param>
/// <param name="Channels">The default channels read with the subscriptions, in Maestro's order, or default when they couldn't be.</param>
internal sealed record MaestroFlows(ImmutableArray<MaestroFlow> Flows, string? ChannelsError,
    ImmutableArray<MaestroDefaultChannel> Channels = default)
{
    /// <summary>Every repository the subscriptions name, sorted, as vs-insertions offers them.</summary>
    public ImmutableArray<string> Repositories { get; } = [.. Flows
        .SelectMany(flow => new[] { flow.Subscription.Source, flow.Subscription.Target })
        .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
}

/// <summary>
/// What Maestro returned, read as vs-insertions reads its configuration. Fields that decide matching or whether a flow is
/// enabled are required, so a malformed entry fails the read rather than showing as enabled.
/// </summary>
internal static class MaestroData
{
    public static MaestroSubscription Subscription(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object
            || Text(item, "sourceRepository") is not { } source
            || Text(item, "targetRepository") is not { } target
            || !item.TryGetProperty("channel", out var channel) || channel.ValueKind != JsonValueKind.Object
            || Text(channel, "name") is not { } name
            || Flag(item, "enabled") is not { } enabled
            || !Optional(item, "targetBranch", out var branch))
            throw Invalid();
        string? frequency = null;
        if (item.TryGetProperty("policy", out var policy) && policy.ValueKind != JsonValueKind.Null
            && (policy.ValueKind != JsonValueKind.Object || !Optional(policy, "updateFrequency", out frequency)))
            throw Invalid();
        var (sourceName, sourceUrl) = Location(source);
        var (targetName, targetUrl) = Location(target);
        return new(sourceName, targetName, branch, name, enabled, frequency, sourceUrl, targetUrl);
    }

    public static MaestroDefaultChannel DefaultChannel(JsonElement item) =>
        item.ValueKind == JsonValueKind.Object && Text(item, "repository") is { } repository
            && item.TryGetProperty("channel", out var channel) && channel.ValueKind == JsonValueKind.Object
            && Text(channel, "name") is { } name && Flag(item, "enabled") is { } enabled
            ? new(Repo(repository), name, enabled, Text(item, "branch")) : throw Invalid();

    /// <param name="channels">The default channels, or default when they couldn't be read.</param>
    public static MaestroFlows Resolve(ImmutableArray<MaestroSubscription> subscriptions, ImmutableArray<MaestroDefaultChannel> channels,
        string? channelsError)
    {
        Dictionary<string, bool>? anyEnabled = null;
        if (!channels.IsDefault)
        {
            anyEnabled = new(StringComparer.OrdinalIgnoreCase);
            foreach (var channel in channels)
            {
                var key = Key(channel.Repository, channel.Channel);
                anyEnabled[key] = anyEnabled.GetValueOrDefault(key) || channel.Enabled;
            }
        }
        return new([.. subscriptions.Select(subscription => new MaestroFlow(subscription,
            anyEnabled is null ? DefaultChannelState.Unknown : Resolve(subscription, anyEnabled)))], channelsError, channels);
    }

    /// <summary>
    /// The mapping ResolveDefaultChannel in jjonescz/vs-insertions picks for the subscription's source: its channel or
    /// validation channel, enabled before disabled, then the exact channel, then the first listed. vs-insertions lists
    /// mappings in its configuration's file order, which Maestro's API doesn't promise to keep, so equally ranked mappings
    /// may be picked differently.
    /// </summary>
    public static MaestroDefaultChannel? Mapping(MaestroSubscription subscription, ImmutableArray<MaestroDefaultChannel> channels) =>
        channels.Where(channel => channel.Repository.Equals(subscription.Source, StringComparison.OrdinalIgnoreCase)
                && (channel.Channel.Equals(subscription.Channel, StringComparison.OrdinalIgnoreCase)
                    || channel.Channel.Equals(subscription.Channel + " - Validation", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(channel => !channel.Enabled)
            .ThenBy(channel => !channel.Channel.Equals(subscription.Channel, StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();

    /// <summary>
    /// Adapted from ResolveDefaultChannel in jjonescz/vs-insertions: the source repository's default channel for the
    /// subscription's channel or its validation channel, preferring enabled mappings, then the exact channel. Only whether a
    /// mapping is enabled reaches the result, so any enabled mapping of either channel decides it.
    /// </summary>
    private static DefaultChannelState Resolve(MaestroSubscription subscription, Dictionary<string, bool> anyEnabled)
    {
        var exact = anyEnabled.TryGetValue(Key(subscription.Source, subscription.Channel), out var enabled) ? enabled : (bool?)null;
        var validation = anyEnabled.TryGetValue(Key(subscription.Source, subscription.Channel + " - Validation"), out enabled) ? enabled : (bool?)null;
        return exact is true || validation is true ? DefaultChannelState.Enabled
            : exact is not null || validation is not null ? DefaultChannelState.Disabled
            : DefaultChannelState.None;
    }

    // Repositories never contain control characters, so the first line break ends the repository.
    private static string Key(string repository, string channel) => repository + "\n" + channel;

    /// <summary>
    /// A repository's short name, as NormalizeRepoName in jjonescz/vs-insertions makes it, from a URL with its credentials,
    /// query and fragment dropped, since the name is shown and saved. A value that might hide credentials elsewhere, such
    /// as an '@' Uri didn't read as ending them, fails the read rather than being guessed at.
    /// </summary>
    public static string Repo(string repo) => Location(repo).Name;

    /// <summary>
    /// The repository's short name, with the address it was read from when that was a URL, both from the same checks so
    /// the address never carries anything the name dropped.
    /// </summary>
    public static (string Name, Uri? Url) Location(string repo)
    {
        Uri? url = null;
        if (repo.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\'))
            throw Invalid();
        if (repo.Contains("://", StringComparison.Ordinal))
        {
            // Only one '@', ending the credentials Uri parsed, is unambiguous: a credential holding '/', '?' or '#' moves
            // its '@' after the authority, which leaves what came before it parsed as the host.
            var ats = repo.Count(c => c == '@');
            if (ats > 1
                || !Uri.TryCreate(repo, UriKind.Absolute, out var uri)
                || ats == 1 && uri.UserInfo.Length == 0
                || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)
                || Uri.UnescapeDataString(uri.AbsolutePath).Contains('@'))
                throw Invalid();
            repo = uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped) + uri.AbsolutePath;
            url = new Uri(repo);
        }
        else if (repo.IndexOfAny(['@', ':', '?', '#']) >= 0)
        {
            throw Invalid();
        }
        const string GitHub = "https://github.com/";
        const string AzureDevOps = "https://dev.azure.com/";
        var name = repo;
        if (repo.StartsWith(GitHub, StringComparison.OrdinalIgnoreCase))
            name = repo[GitHub.Length..].TrimEnd('/');
        else if (repo.StartsWith(AzureDevOps, StringComparison.OrdinalIgnoreCase)
            && repo[AzureDevOps.Length..].Split('/') is { Length: >= 4 } parts && parts[2] == "_git")
            name = $"{parts[0]}/{parts[3]}";
        return name.Length != 0 ? (name, url) : throw Invalid();
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text : null;

    private static bool? Flag(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.ValueKind == JsonValueKind.True : null;

    /// <summary>Reads a string that may be absent or null, failing only when it's something else.</summary>
    private static bool Optional(JsonElement item, string name, out string? value)
    {
        value = null;
        if (!item.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
            return true;
        value = element.ValueKind == JsonValueKind.String ? element.GetString() : null;
        return element.ValueKind == JsonValueKind.String;
    }

    private static AdoFailureException Invalid() => new(AdoFailure.InvalidResponse);
}

/// <summary>
/// The Maestro reads of one load. They get their own Azure CLI token for Maestro, and their client can only make the two
/// fixed reads, so neither token is ever sent to the other service.
/// </summary>
internal sealed class MaestroLoad
{
    private readonly AdoTokenSession _session;
    private readonly AdoClient _client;

    public MaestroLoad(IAdoTokenSource tokens, HttpClient http, TimeProvider time)
    {
        _session = new(tokens, time);
        _client = new(http, _session, MaestroRequestGuard.Check);
    }

    /// <summary>The account Maestro's token is for, or null when the token doesn't say.</summary>
    public async Task<string?> IdentityAsync(CancellationToken cancellationToken)
    {
        await _session.GetAsync(cancellationToken).ConfigureAwait(false);
        return _session.IdentityKey;
    }

    public async Task<ImmutableArray<MaestroSubscription>> SubscriptionsAsync(CancellationToken cancellationToken) =>
        [.. (await ReadAsync(MaestroRequestGuard.Subscriptions, cancellationToken).ConfigureAwait(false)).Select(MaestroData.Subscription)];

    public async Task<ImmutableArray<MaestroDefaultChannel>> DefaultChannelsAsync(CancellationToken cancellationToken) =>
        [.. (await ReadAsync(MaestroRequestGuard.DefaultChannels, cancellationToken).ConfigureAwait(false)).Select(MaestroData.DefaultChannel)];

    /// <summary>Reads a list Maestro returns whole, as a JSON array. A response that says there's more is partial.</summary>
    private async Task<IEnumerable<JsonElement>> ReadAsync(string url, CancellationToken cancellationToken)
    {
        var page = await _client.SendAsync(HttpMethod.Get, url, cancellationToken).ConfigureAwait(false);
        if (page.Root != JsonValueKind.Array)
            throw new AdoFailureException(AdoFailure.InvalidResponse);
        if (page.Continuation is not null || page.UnfollowedNextPage)
            throw new AdoFailureException(AdoFailure.Partial);
        return page.Items[0].EnumerateArray();
    }
}

/// <summary>The only text the page shows about a Maestro failure. None of it comes from Azure CLI or Maestro.</summary>
internal static class MaestroText
{
    public const string UnknownAccount = "Couldn't tell which Azure CLI account Maestro would use, so nothing was read from it.";

    public static string For(AdoFailure failure) => failure switch
    {
        AdoFailure.CliMissing => "Azure CLI isn't installed. Install it, run \"az login\" in a terminal outside AgentReview, then refresh.",
        AdoFailure.CliFailed => "Azure CLI couldn't provide a Maestro token. Check Azure CLI in a terminal outside AgentReview, then refresh.",
        AdoFailure.NotSignedIn => "Maestro needs you to sign in. Run \"az login\" in a terminal outside AgentReview, then refresh.",
        AdoFailure.Expired => "Your Maestro sign-in expired. Run \"az login\" in a terminal outside AgentReview, then refresh.",
        AdoFailure.Rejected => "Maestro didn't accept your Azure CLI sign-in. Run \"az login\" in a terminal outside AgentReview, or check that this account can use Maestro, then refresh.",
        AdoFailure.PermissionDenied => "Your Azure CLI account doesn't have access to Maestro.",
        AdoFailure.NetworkFailure => "Couldn't reach Maestro. Check your connection, then refresh.",
        AdoFailure.Partial => "Maestro returned only part of the results. Refresh to try again.",
        AdoFailure.AccountChanged => AzureDevOpsText.AccountChanged,
        _ => "Maestro returned something AgentReview couldn't read.",
    };
}
