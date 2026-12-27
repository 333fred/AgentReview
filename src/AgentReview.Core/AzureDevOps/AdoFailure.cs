namespace AgentReview.Core.AzureDevOps;

/// <summary>Why Azure DevOps data couldn't be loaded. Each kind has its own fixed text for the user.</summary>
public enum AdoFailure
{
    CliMissing,
    CliFailed,
    NotSignedIn,
    Expired,
    /// <summary>Azure DevOps refused a freshly issued token, either because the sign-in is stale or because the account lacks access.</summary>
    Rejected,
    PermissionDenied,
    NetworkFailure,
    InvalidResponse,
    Partial,
    AccountChanged,
}

/// <summary>
/// A failure carrying only its kind. It never wraps the exception that caused it or includes command output, response
/// content or tokens, so it's safe to log or show.
/// </summary>
internal sealed class AdoFailureException(AdoFailure failure, bool endsLoad = false)
    : Exception($"Azure DevOps access failed: {failure}.")
{
    public AdoFailure Failure { get; } = failure;

    /// <summary>Whether the failure ends the whole load, rather than leaving the pages already read as partial results.</summary>
    public bool EndsLoad { get; } = endsLoad;
}
