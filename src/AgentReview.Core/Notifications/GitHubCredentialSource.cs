namespace AgentReview.Core.Notifications;

/// <summary>A GitHub.com token from the GitHub CLI. The token is never part of any text this produces.</summary>
public sealed class GitHubCredential
{
    internal GitHubCredential(long generation, string token)
    {
        Generation = generation;
        Token = token;
    }

    /// <summary>The generation it was acquired for; a credential is never used for any other.</summary>
    public long Generation { get; }

    internal string Token { get; }

    public override string ToString() => "GitHub.com credential";
}

/// <summary>
/// Gets the credential gh would use for GitHub.com, following the same token-variable rules as every other gh command.
/// At most one <c>gh auth token</c> runs at a time, and it's never canceled, since gh may be renewing stored credentials.
/// A newer generation waits for an older acquisition and discards its token rather than reusing it.
/// </summary>
public sealed class GitHubCredentialSource(RunCommand run)
{
    internal const string FailureMessage = "Couldn't get a GitHub.com sign-in from the GitHub CLI. Sign in with gh auth login.";

    private readonly Lock _lock = new();
    private Acquisition? _latest;
    private long _acquireCalls;

    /// <summary>The generation of the newest acquisition registered.</summary>
    internal long? LatestGenerationForTesting
    {
        get
        {
            lock (_lock)
                return _latest?.Generation;
        }
    }

    /// <summary>How many acquisitions were asked for, counted before each is registered or rejected.</summary>
    internal long AcquireCallsForTesting
    {
        get
        {
            lock (_lock)
                return _acquireCalls;
        }
    }

    public GitHubCredentialSource() : this((directory, executable, arguments, cancellationToken) => CommandRunner.RunAsync(
        directory, executable, arguments, onErrorLine: null, useStoredGitHubCredentials: false, cancellationToken))
    {
    }

    /// <param name="generation">Increases whenever an earlier credential must no longer be used.</param>
    /// <exception cref="OperationCanceledException">A newer generation superseded this one.</exception>
    public async Task<GitHubCredential> AcquireAsync(long generation, CancellationToken cancellationToken)
    {
        Acquisition acquisition;
        lock (_lock)
        {
            _acquireCalls++;
            // A caller that's already gone never starts or takes over an acquisition.
            cancellationToken.ThrowIfCancellationRequested();
            if (_latest is { } latest && latest.Generation > generation)
                throw new OperationCanceledException("A newer GitHub credential was requested.");
            if (_latest is { } current && (current.Generation == generation && !current.Token.IsFaulted || !current.Started))
            {
                // A newer generation takes over an acquisition that hasn't started yet, so only the latest one runs.
                current.Generation = generation;
                acquisition = current;
            }
            else
            {
                acquisition = new Acquisition(generation);
                var previous = (Task?)_latest?.Token ?? Task.CompletedTask;
                acquisition.Token = Task.Run(() => RunAfterAsync(previous, acquisition), CancellationToken.None);
                _latest = acquisition;
            }
        }

        var token = await acquisition.Token.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_lock)
        {
            if (acquisition.Generation != generation)
                throw new OperationCanceledException("A newer GitHub credential was requested.");
        }
        return new GitHubCredential(generation, token);
    }

    private async Task<string> RunAfterAsync(Task previous, Acquisition acquisition)
    {
        await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (_lock)
            acquisition.Started = true;

        string output;
        try
        {
            output = await run(Environment.CurrentDirectory, "gh", ["auth", "token", "--hostname", "github.com"],
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new GitHubNotificationsException(NotificationFailureKind.Auth, FailureMessage);
        }

        var token = output.TrimEnd('\r', '\n');
        if (token.Length == 0 || token.Any(character => character is < '!' or > '~'))
            throw new GitHubNotificationsException(NotificationFailureKind.Auth, FailureMessage);
        return token;
    }

    private sealed class Acquisition(long generation)
    {
        public long Generation { get; set; } = generation;
        public bool Started { get; set; }
        public Task<string> Token { get; set; } = null!;
    }
}
