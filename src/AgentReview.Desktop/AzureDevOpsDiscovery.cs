using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using AgentReview.Core.AzureDevOps;
using Avalonia.Controls;

namespace AgentReview.Desktop;

/// <summary>Azure DevOps data for one discovery page, tied to the Azure CLI account it was loaded for.</summary>
internal abstract record AdoSnapshot : DiscoverySnapshot
{
    protected AdoSnapshot(string identityKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(identityKey);
        IdentityKey = identityKey;
    }

    /// <summary>The account the data is for. It's only compared with the account of the next load, never shown or logged.</summary>
    public string IdentityKey { get; }

    private int _accountChanged;

    /// <summary>
    /// Whether content showing this snapshot found that Azure CLI switched to another account. The page's next load then
    /// drops it before asking for a token, since a token that can't be had would otherwise leave it shown as stale.
    /// </summary>
    public bool AccountChangeSeen => Volatile.Read(ref _accountChanged) != 0;

    /// <summary>Only the content showing this snapshot calls this, on the UI thread.</summary>
    public void SeeAccountChange() => Volatile.Write(ref _accountChanged, 1);

    protected override bool PrintMembers(StringBuilder builder) => base.PrintMembers(builder);
}

/// <summary>What a provider's load reads through. It reads only as the account <see cref="IdentityKey"/> names.</summary>
internal sealed class AdoLoad(AdoClient client, string identityKey)
{
    public string IdentityKey { get; } = identityKey;

    public Task<AdoPages> GetAllAsync(string url, CancellationToken cancellationToken) =>
        client.GetAllAsync(url, cancellationToken);

    /// <summary>Reads one page of <paramref name="url"/>, ignoring any continuation it returns.</summary>
    public async Task<ImmutableArray<JsonElement>> GetPageAsync(string url, CancellationToken cancellationToken) =>
        (await client.SendAsync(HttpMethod.Get, url, cancellationToken).ConfigureAwait(false)).Items;
}

/// <summary>The only text an Azure DevOps page shows about a failure. None of it comes from Azure CLI or Azure DevOps.</summary>
internal static class AzureDevOpsText
{
    public const string AccountChanged = "The Azure CLI account changed. Refresh to load data for the current account.";
    public const string RenderFailed = "Couldn't display Azure DevOps results.";

    public static string For(AdoFailure failure) => failure switch
    {
        AdoFailure.CliMissing => "Azure CLI isn't installed. Install it, run \"az login\" in a terminal outside AgentReview, then refresh.",
        AdoFailure.CliFailed => "Azure CLI couldn't provide an Azure DevOps token. Check Azure CLI in a terminal outside AgentReview, then refresh.",
        AdoFailure.NotSignedIn => "Azure CLI needs you to sign in. Run \"az login\" in a terminal outside AgentReview, then refresh.",
        AdoFailure.Expired => "Your Azure DevOps sign-in expired. Run \"az login\" in a terminal outside AgentReview, then refresh.",
        AdoFailure.Rejected => "Azure DevOps didn't accept your Azure CLI sign-in. Run \"az login\" in a terminal outside AgentReview, or check that this account can access the organization, then refresh.",
        AdoFailure.PermissionDenied => "Your Azure CLI account doesn't have access to this Azure DevOps data.",
        AdoFailure.NetworkFailure => "Couldn't reach Azure DevOps. Check your connection, then refresh.",
        AdoFailure.InvalidResponse => "Azure DevOps returned something AgentReview couldn't read.",
        AdoFailure.Partial => "Azure DevOps returned only part of the results. Refresh to try again.",
        AdoFailure.AccountChanged => AccountChanged,
        _ => "Couldn't load Azure DevOps data.",
    };
}

/// <summary>
/// A discovery page backed by Azure DevOps. It maps every failure to fixed text, and drops what the page showed when
/// Azure CLI has switched to another account, before anything is requested as the new one.
/// </summary>
internal abstract class AzureDevOpsDiscoveryProvider<TSnapshot>(IAdoTokenSource tokens, HttpClient http, TimeProvider time)
    : DiscoveryProvider<TSnapshot> where TSnapshot : AdoSnapshot
{
    private static readonly Lazy<HttpClient> s_http = new(AdoClient.CreateHttpClient);

    protected AzureDevOpsDiscoveryProvider() : this(new AzureCliTokenSource(), s_http.Value, TimeProvider.System)
    {
    }

    /// <summary>The client requests go through, for reads a provider makes with tokens of its own.</summary>
    protected HttpClient Http => http;

    /// <param name="previous">What the page showed for the same account, which a load may keep as stale where it fails.</param>
    protected abstract Task<TSnapshot> LoadAdoAsync(AdoLoad load, TSnapshot? previous, CancellationToken cancellationToken);

    protected abstract Control CreateAdoContent(TSnapshot snapshot, IDiscoveryHost host);

    public sealed override async Task<DiscoveryResult> LoadAsync(DiscoveryContext context, CancellationToken cancellationToken)
    {
        var session = new AdoTokenSession(tokens, time);
        try
        {
            // Only this provider's snapshots are expected; anything else can't be tied to an account, so it's dropped.
            if (context.Current is { } current && current is not AdoSnapshot)
                return AccountChanged();
            if (context.Current is AdoSnapshot { AccountChangeSeen: true })
                return AccountChanged();
            await session.GetAsync(cancellationToken).ConfigureAwait(false);
            if (session.IdentityKey is not { } identity)
                return Failed(AdoFailure.InvalidResponse);
            if (context.Current is AdoSnapshot shown && shown.IdentityKey != identity)
                return AccountChanged();
            var snapshot = await LoadAdoAsync(new AdoLoad(new AdoClient(http, session), identity), context.Current as TSnapshot,
                cancellationToken).ConfigureAwait(false);
            return snapshot?.IdentityKey == identity ? new DiscoveryResult.Loaded(snapshot) : Failed(AdoFailure.InvalidResponse);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (AdoFailureException failure) when (failure.Failure == AdoFailure.AccountChanged
            || context.Current is AdoSnapshot earlier && session.IdentityKey is { } known && earlier.IdentityKey != known)
        {
            return AccountChanged();
        }
        catch (AdoFailureException failure)
        {
            return Failed(failure.Failure);
        }
        // Anything else could describe a request or carry a token, so only fixed text is shown.
        catch (Exception)
        {
            return Failed(AdoFailure.InvalidResponse);
        }
    }

    protected sealed override Control CreateContent(TSnapshot snapshot, IDiscoveryHost host)
    {
        try
        {
            return CreateAdoContent(snapshot, host);
        }
        catch (Exception)
        {
            throw new InvalidOperationException(AzureDevOpsText.RenderFailed);
        }
    }

    private static DiscoveryResult Failed(AdoFailure failure) => new DiscoveryResult.Failed(AzureDevOpsText.For(failure));

    private static DiscoveryResult AccountChanged() =>
        new DiscoveryResult.Failed(AzureDevOpsText.AccountChanged, DiscardSnapshot: true);
}
