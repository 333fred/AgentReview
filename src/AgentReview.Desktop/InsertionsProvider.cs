using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Text.Json;
using AgentReview.Core;
using AgentReview.Core.AzureDevOps;
using AgentReview.Core.Notifications;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgentReview.Desktop;

/// <summary>How far one account's insertion pull requests have been read.</summary>
/// <param name="Read">How many pull requests Azure DevOps returned, before any were filtered or merged.</param>
/// <param name="Done">Whether a page shorter than a full one was returned, so nothing is left to read.</param>
internal sealed record InsertionCursor(string Creator, int Read, bool Done);

/// <summary>
/// The checks loaded for one account's insertion pull requests, kept across that account's loads so each page shows the
/// newest. Only the content on screen writes to it, on the UI thread.
/// </summary>
internal sealed class InsertionChecksStore
{
    public Dictionary<int, InsertionDetails> ById { get; } = [];
}

/// <summary>
/// The pull requests a page lists, including those loaded later, kept so a list that can't be read again still shows every
/// row the page showed. Only the content on screen writes it, on the UI thread.
/// </summary>
internal sealed class InsertionRowsStore(ImmutableArray<InsertionRow> rows)
{
    public ImmutableArray<InsertionRow> Rows { get; set; } = rows;
}

/// <summary>
/// The Maestro flows one account's pages last read whole, with the load that read them. Only the content on screen writes
/// it, on the UI thread.
/// </summary>
internal sealed class MaestroStore
{
    public MaestroFlows? Last { get; private set; }

    private long _sequence;

    public void Keep(MaestroFlows flows, long sequence)
    {
        if (sequence < _sequence)
            return;
        Last = flows;
        _sequence = sequence;
    }
}

internal sealed record InsertionsSnapshot : AdoSnapshot
{
    public InsertionsSnapshot(string identityKey, InsertionRowsStore shown, ImmutableArray<InsertionCursor> cursors,
        string? error, InsertionProductChoice choice, long choiceVersion, InsertionChecksStore checks, AdoLoad load,
        MaestroLoad maestro, MaestroStore flows, CodeflowStore codeflow, long sequence)
        : base(identityKey)
    {
        Shown = shown;
        Cursors = cursors;
        Error = error;
        Choice = choice;
        ChoiceVersion = choiceVersion;
        Checks = checks;
        Load = load;
        Maestro = maestro;
        Flows = flows;
        Codeflow = codeflow;
        Sequence = sequence;
    }

    /// <summary>The rows; when the list couldn't be read, those of the page before, which only the UI thread may read.</summary>
    public InsertionRowsStore Shown { get; }

    /// <summary>Where loading more continues; empty when the list couldn't be read.</summary>
    public ImmutableArray<InsertionCursor> Cursors { get; }

    /// <summary>Why the list couldn't be read; with <see cref="Stale"/>, the rows are from before.</summary>
    public string? Error { get; }

    public bool Stale => Error is not null && !Shown.Rows.IsEmpty;

    /// <summary>The product choices as read from the file when this snapshot was loaded.</summary>
    public InsertionProductChoice Choice { get; }

    /// <summary>How many choices this app had saved before <see cref="Choice"/> was read.</summary>
    public long ChoiceVersion { get; }

    public InsertionChecksStore Checks { get; }

    /// <summary>What the page's later requests read through, so they stay with this load's account and its token.</summary>
    public AdoLoad Load { get; }

    /// <summary>The Maestro reads the content makes once it's shown, so they never hold up the insertion list.</summary>
    public MaestroLoad Maestro { get; }

    /// <summary>The flows the account's pages last read, shown while this page's own read is pending or failed.</summary>
    public MaestroStore Flows { get; }

    /// <summary>The codeflow pull requests the pages last read, by GitHub.com account, shown while a read is pending or failed.</summary>
    public CodeflowStore Codeflow { get; }

    /// <summary>The order the provider's loads started in, so an older page never replaces a newer page's flows.</summary>
    public long Sequence { get; }

    // The product picker stays on the page even when nothing is listed.
    public override bool IsEmpty => false;
}

/// <summary>
/// Insertion pull requests into the Visual Studio repository, read only, from the accounts that create them. Like
/// jjonescz/vs-insertions, the list is shown first and the most recent pull requests' checks then load one by one; the rest
/// load on request, and older pull requests a page at a time.
/// </summary>
internal sealed class InsertionsProvider : AzureDevOpsDiscoveryProvider<InsertionsSnapshot>
{
    internal const string RepositoryId = "a290117c-5a8a-40f7-bc2c-f14dbe3acf6d";
    internal const string ProjectId = "0bdbc590-a062-4c3f-b0f6-9383f67865ee";
    internal static readonly ImmutableArray<string> CreatorIds =
        ["122d5278-3e55-4868-9d40-1e28c2515fc4", "ab734427-f175-6827-b257-5bd7b61f13a6"];
    internal const int PageSize = 100;
    internal const int RecentChecks = 10;
    private const string Api = "https://dev.azure.com/devdiv/devdiv/_apis";
    private const string Web = "https://dev.azure.com/devdiv/DevDiv";
    private const string SectionName = "VS insertions";
    private const int DetailRequests = 4;

    private readonly InsertionProducts _products;
    private readonly IAdoTokenSource _maestroTokens;
    private readonly CodeflowSource _codeflow;
    private readonly TimeProvider _time;
    private long _loads;

    public InsertionsProvider(InsertionProducts products)
    {
        _products = products;
        _maestroTokens = new AzureCliTokenSource(AzureCliCommand.MaestroArguments);
        _codeflow = new(new GitHubCredentialSource(), new GitHubNotificationsClient());
        _time = TimeProvider.System;
    }

    internal InsertionsProvider(InsertionProducts products, IAdoTokenSource tokens, IAdoTokenSource maestroTokens, HttpClient http,
        TimeProvider time, CodeflowSource codeflow)
        : base(tokens, http, time)
    {
        _products = products;
        _maestroTokens = maestroTokens;
        _codeflow = codeflow;
        _time = time;
    }

    public override string Kind => "insertions";
    public override string Name => "Insertions and flows";
    public override string Icon => "I";

    protected override async Task<InsertionsSnapshot> LoadAdoAsync(AdoLoad load, InsertionsSnapshot? previous,
        CancellationToken cancellationToken)
    {
        // Read before the file, so a choice saved while this load reads it is never older than what this snapshot holds.
        var choiceVersion = Volatile.Read(ref _saved).Version;
        var sequence = Interlocked.Increment(ref _loads);
        var choice = _products.Load();
        InsertionRowsStore shown;
        ImmutableArray<InsertionCursor> cursors;
        string? error = null;
        try
        {
            var read = new List<InsertionRow>();
            var reached = new List<InsertionCursor>();
            foreach (var creator in CreatorIds)
            {
                var items = await load.GetPageAsync(ListUrl(creator, 0), cancellationToken).ConfigureAwait(false);
                read.AddRange(Parse(items));
                reached.Add(new(creator, items.Length, items.Length < PageSize));
            }
            shown = new([.. read.DistinctBy(row => row.Id)]);
            cursors = [.. reached];
        }
        catch (AdoFailureException failure) when (Local(failure))
        {
            error = AzureDevOpsText.For(failure.Failure);
            // The same store, so rows loaded later into the page before are kept too, up to when this content is shown.
            shown = previous?.Shown ?? new([]);
            cursors = [];
        }

        // The base never passes a snapshot of another account, so rows, checks and flows never carry from one to another.
        return new(load.IdentityKey, shown, cursors, error, choice, choiceVersion, previous?.Checks ?? new(), load,
            new MaestroLoad(_maestroTokens, Http, _time), previous?.Flows ?? new(), previous?.Codeflow ?? new(), sequence);
    }

    /// <summary>The last choice this app saved, numbered so content can tell it from an older read of the file.</summary>
    private sealed record SavedChoice(long Version, ImmutableArray<string> Excluded, ImmutableArray<string> Favorites);

    // Written only on the UI thread, after a save succeeds; read by loads before they read the file.
    private SavedChoice _saved = new(0, [], []);

    /// <summary>
    /// Runs on the thread that resolves each load's flows, just before it does; what it returns runs once that load has
    /// shown or dropped them.
    /// </summary>
    internal Func<Action?>? ResolvingForTesting { get; set; }

    /// <summary>Runs on the UI thread once a favorite's codeflow read has shown, kept or dropped what it read.</summary>
    internal Action<string>? CodeflowEndedForTesting { get; set; }

    /// <summary>Runs on the UI thread once a favorite's automated pull request read has shown, kept or dropped what it read.</summary>
    internal Action<string>? AutomatedEndedForTesting { get; set; }

    /// <summary>Runs on the UI thread once a favorite's source-manifest read has shown, kept or dropped what it read.</summary>
    internal Action<string>? ManifestEndedForTesting { get; set; }

    /// <summary>
    /// A GitHub sign-in codeflow reads share, and the account it verified. Each visit to the page gets its own, as
    /// Notifications does, which is how a sign-in changed outside the app is noticed; within a visit, one that failed or
    /// that GitHub refused is asked for again only once the page starts another load.
    /// </summary>
    private sealed class CodeflowSignIn(IDiscoveryHost host, long visit, long showing, long epoch)
    {
        public IDiscoveryHost Host { get; } = host;
        public long Visit { get; } = visit;
        public long Showing { get; } = showing;
        public long Epoch { get; } = epoch;
        public Task Task { get; set; } = Task.CompletedTask;

        /// <summary>
        /// Ends the sign-in's requests once its visit ends or a newer sign-in replaces it. Only the UI thread releases it,
        /// once, when either happens or the sign-in ends.
        /// </summary>
        public CancellationTokenSource? Source { get; set; } = CancellationTokenSource.CreateLinkedTokenSource(host.VisitLifetime);

        /// <summary>The token of <see cref="Source"/>, which stays usable once it's released.</summary>
        public CancellationToken Lifetime { get; set; }

        /// <summary>Set once a newer sign-in replaces this one, so reads waiting for it use that one instead.</summary>
        public TaskCompletionSource Replaced { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Ended { get; set; }
        public GitHubCredential? Credential { get; set; }
        public GitHubAccount? Account { get; set; }
        public string? Error { get; set; }
        public bool Reported { get; set; }

        /// <summary>The latest load a read GitHub refused this sign-in for started during, if any.</summary>
        public long? RefusedIn { get; set; }

        public bool Reusable(IDiscoveryHost now) => Host == now && Visit == now.Visit && Epoch == now.AccountEpoch
            && (!Ended || Account is not null && (RefusedIn is not { } refused || refused == now.Showing)
                || Account is null && Showing == now.Showing);
    }

    // Only the UI thread uses these. The sign-in is the newest asked for; older ones still running are never used again.
    private CodeflowSignIn? _signIn;
    private InsertionsView? _view;
    private event Action? SignInChanged;

    private readonly record struct HandoffKey(long AccountEpoch, string Host, long RepositoryId, WorkspaceItemKind Kind, int Number)
    {
        public HandoffKey(long epoch, GitHubItemTarget target) : this(epoch, target.Host, target.RepositoryId, target.Kind, target.Number)
        {
        }
    }

    // Kept by the provider, as each load replaces the content that started them while they carry on; a key from before the
    // account changed no longer matches any row. Only the UI thread reads or changes them.
    private readonly Dictionary<HandoffKey, PrHandoff> _handoffs = [];
    private event Action? HandoffsChanged;

    private PrHandoff? HandoffOf(long epoch, GitHubItemTarget target) => _handoffs.GetValueOrDefault(new(epoch, target));

    /// <summary>
    /// Runs one handoff of the pull request, shown on every row of it until another replaces it. A second one for the same
    /// pull request is ignored while the first is pending, even from a menu or row built before it started.
    /// </summary>
    private async Task HandOffAsync(long epoch, GitHubItemTarget target, string pending, Func<Task<DiscoveryHandoffResult>> handoff)
    {
        var key = new HandoffKey(epoch, target);
        if (_handoffs.TryGetValue(key, out var existing) && existing.Pending)
            return;
        foreach (var earlier in _handoffs.Keys.Where(earlier => earlier.AccountEpoch < epoch).ToArray())
            _handoffs.Remove(earlier);
        var started = new PrHandoff(pending, Pending: true, Failed: false);
        _handoffs[key] = started;
        HandoffsChanged?.Invoke();
        var result = await handoff();
        if (!_handoffs.TryGetValue(key, out var current) || !ReferenceEquals(current, started))
            return;
        if (result.Message is { } message)
            _handoffs[key] = new(message, Pending: false, result.Outcome == DiscoveryHandoffOutcome.Failed);
        else
            _handoffs.Remove(key);
        HandoffsChanged?.Invoke();
    }

    /// <summary>The sign-in codeflow reads on <paramref name="host"/> use now, asking for a new one if this one can't be.</summary>
    private CodeflowSignIn SignIn(IDiscoveryHost host)
    {
        if (_signIn is { } current && (current.Reusable(host) || host.VisitLifetime.IsCancellationRequested))
            return current;
        var previous = _signIn;
        var signIn = new CodeflowSignIn(host, host.Visit, host.Showing, host.AccountEpoch);
        signIn.Lifetime = signIn.Source!.Token;
        _signIn = signIn;
        // Taken here rather than where the sign-in is acquired, so a sign-in asked for earlier can never replace this one.
        signIn.Task = ProbeAsync(signIn, _codeflow.NextGeneration());
        if (previous is not null)
        {
            previous.Replaced.TrySetResult();
            Release(previous);
        }
        SignInChanged?.Invoke();
        return signIn;
    }

    /// <summary>Ends what's left of the sign-in's requests; only the UI thread does, and only once.</summary>
    private static void Release(CodeflowSignIn signIn)
    {
        if (signIn.Source is not { } source)
            return;
        signIn.Source = null;
        source.Cancel();
        source.Dispose();
    }

    private async Task ProbeAsync(CodeflowSignIn signIn, long generation)
    {
        try
        {
            var lifetime = signIn.Lifetime;
            (signIn.Credential, signIn.Account) = await Task.Run(() => _codeflow.ProbeAsync(generation, lifetime));
        }
        // Its visit ended or a newer sign-in replaced it, so nothing is left that it could show for.
        catch (OperationCanceledException) when (signIn.Lifetime.IsCancellationRequested)
        {
        }
        catch (GitHubNotificationsException failure)
        {
            signIn.Error = CodeflowData.Text(failure);
        }
        // Otherwise only a newer sign-in's acquisition cancels this one's, which should never happen to the newest; if it
        // does, it's a sign-in that couldn't be used.
        catch (OperationCanceledException)
        {
            signIn.Error = CodeflowData.Text(new GitHubNotificationsException(NotificationFailureKind.Auth, "Sign-in canceled."));
        }
        // Anything else could describe a request, so only fixed text is shown.
        catch (Exception)
        {
            signIn.Error = CodeflowData.Text(CodeflowData.Unreadable());
        }
        Release(signIn);
        signIn.Ended = true;
        Report(signIn);
        SignInChanged?.Invoke();
        SignInEndedForTesting?.Invoke();
    }

    /// <summary>Runs on the UI thread once a sign-in has ended and been reported, if it reports.</summary>
    internal Action? SignInEndedForTesting { get; set; }

    /// <summary>
    /// Reports the account the sign-in verified to the window, which resets every page when it's another one than earlier
    /// loads verified. Only the newest sign-in reports, for the visit and account it was asked for during, while content
    /// that can request is shown.
    /// </summary>
    private void Report(CodeflowSignIn signIn)
    {
        if (signIn.Reported || signIn.Account is not { } account || _signIn != signIn || _view is not { } view
            || view.Host != signIn.Host || view.Requestable is null || signIn.Host.Visit != signIn.Visit
            || signIn.Host.AccountEpoch != signIn.Epoch)
            return;
        signIn.Reported = true;
        signIn.Host.GitHubAccountSeen(account.Key);
    }

    /// <summary>
    /// GitHub refused the sign-in a read used. It's marked even when the read is no longer shown, and only while no newer
    /// sign-in has replaced it.
    /// </summary>
    private void Refuse(CodeflowSignIn signIn, long showing)
    {
        if (_signIn == signIn)
            signIn.RefusedIn = Math.Max(signIn.RefusedIn ?? showing, showing);
    }

    /// <summary>Failures that leave the rest of the page to show. Sign-in failures and account changes end the whole load.</summary>
    private static bool Local(AdoFailureException failure) => !failure.EndsLoad
        && failure.Failure is AdoFailure.PermissionDenied or AdoFailure.NetworkFailure or AdoFailure.InvalidResponse;

    private static string ListUrl(string creator, int skip) => $"{Api}/git/repositories/{RepositoryId}/pullrequests"
        + $"?searchCriteria.creatorId={creator}&searchCriteria.status=all&$top={PageSize}&$skip={skip}&api-version=6.0";

    private static IEnumerable<InsertionRow> Parse(ImmutableArray<JsonElement> items) => items
        .Where(item => CreatorIds.Contains(InsertionData.Creator(item), StringComparer.OrdinalIgnoreCase))
        .Select(InsertionData.Row).ToArray();

    private static async Task<InsertionChecks> ChecksAsync(AdoLoad load, int id, CancellationToken cancellationToken)
    {
        var artifact = Uri.EscapeDataString($"vstfs:///CodeReview/CodeReviewId/{ProjectId}/{id}");
        var threads = (await load.GetAllAsync($"{Api}/git/repositories/{RepositoryId}/pullrequests/{id}/threads?api-version=6.0",
            cancellationToken).ConfigureAwait(false)).EnsureComplete();
        var policies = (await load.GetAllAsync($"{Api}/policy/evaluations?artifactId={artifact}&api-version=6.0-preview.1",
            cancellationToken).ConfigureAwait(false)).EnsureComplete();
        var builds = (await load.GetAllAsync($"{Api}/build/builds?repositoryId={RepositoryId}&repositoryType=TfsGit"
            + $"&branchName=refs/pull/{id}/merge&reasonFilter=pullRequest&api-version=6.0", cancellationToken).ConfigureAwait(false))
            .EnsureComplete();
        return new(InsertionData.FailingPolicies(policies), InsertionData.FailingBuilds(builds), builds.Length,
            InsertionData.Validation(threads));
    }

    protected override Control CreateAdoContent(InsertionsSnapshot snapshot, IDiscoveryHost host) =>
        RenderThrowsForTesting ? throw new InvalidOperationException("Rendering failed for testing.")
        : new InsertionsView(this, snapshot, host).Control;

    /// <summary>Makes building content fail, as the page reports and survives when it does.</summary>
    internal bool RenderThrowsForTesting { get; set; }

    internal sealed record ListHeader;

    internal sealed record ListRow(InsertionRow Row, InsertionDetails? Details, bool Loading);

    internal sealed record ListFooter(bool More, bool Loading, string? Error);

    /// <param name="Status">What the read is doing or why it failed, or null when the flows shown are its own.</param>
    /// <param name="Failed">Whether <paramref name="Status"/> is a failure rather than progress.</param>
    /// <param name="GitHubError">Why no favorite's codeflow pull requests could be read with the GitHub sign-in.</param>
    /// <param name="GitHubStatus">What the GitHub sign-in is doing while favorites show what they read before.</param>
    internal sealed record FlowsHeader(string? Status, bool Failed, string? ChannelsError, bool NoFavorites, string? GitHubError = null,
        string? GitHubStatus = null);

    /// <param name="Unnamed">Whether the flows shown name the repository nowhere.</param>
    /// <param name="Codeflow">What reading the repository's codeflow pull requests is doing, or why it failed or wasn't done.</param>
    internal sealed record FlowsGroup(string Repository, bool Unnamed, string? Codeflow = null, bool CodeflowFailed = false);

    /// <param name="Direction">Incoming, including a repository flowing to itself, or Outgoing.</param>
    /// <param name="Codeflow">The flow's codeflow pull request as last read, when it was looked up.</param>
    /// <param name="Handoff">How handing the codeflow pull request to a workspace is going or ended.</param>
    internal sealed record FlowsRow(string Repository, MaestroFlow Flow, string Direction, CodeflowCell? Codeflow = null,
        PrHandoff? Handoff = null);

    /// <summary>A pull request's handoff to a workspace, shown on its row until another replaces it.</summary>
    internal sealed record PrHandoff(string Text, bool Pending, bool Failed);

    /// <param name="Status">What reading the favorite's automated pull requests is doing, or why it failed or wasn't done.</param>
    internal sealed record AutomatedItem(string Repository, string? Status, bool Failed, AutomatedResult? Result);

    /// <summary>A group of a favorite's automated pull requests, listed after its <see cref="AutomatedItem"/>.</summary>
    internal sealed record AutomatedGroupItem(string Repository, AutomatedGroup Group);

    internal sealed record AutomatedRowItem(string Repository, AutomatedRow Row, PrHandoff? Handoff = null);

    /// <param name="Status">What reading the favorite's source-manifest freshness is doing, or why it failed or wasn't done.</param>
    internal sealed record ManifestItem(string Repository, string? Status, bool Failed, ManifestResult? Result);

    /// <summary>
    /// One snapshot's content. It requests checks and older pull requests only while it's on screen as the page's current
    /// content, and drops results it asked for before it was replaced or removed.
    /// </summary>
    private sealed class InsertionsView
    {
        private readonly InsertionsProvider _provider;
        private readonly InsertionsSnapshot _snapshot;
        private readonly IDiscoveryHost _host;
        private readonly IDiscoveryOpener? _opener;
        private readonly ObservableCollection<object> _items = [];
        private readonly InsertionCursor[] _cursors;
        private readonly HashSet<int> _loading = [];
        private readonly WrapPanel _boxes = new();
        private readonly Button _all;
        private readonly SelectableTextBlock _saveFailure = Colored("", "Red");
        private readonly List<string> _offered = [];
        private readonly Dictionary<string, CheckBox> _boxByProduct = new(StringComparer.Ordinal);
        private CancellationTokenSource? _attached;
        private SemaphoreSlim _gate = new(DetailRequests);
        private ImmutableArray<string> _choice;
        private ImmutableArray<string> _favorites;
        private const double MinimumListHeight = 120;

        private readonly ComboBox _repositories = new() { MinWidth = 260, PlaceholderText = "Repository" };
        private readonly ObservableCollection<string> _offeredRepositories = [];
        private readonly Button _addFavorite = new() { Content = "Add favorite", IsEnabled = false };
        private readonly StackPanel _favoriteList = new() { Spacing = 4 };
        private readonly Dictionary<string, Control> _favoriteByRepository = new(StringComparer.OrdinalIgnoreCase);
        private MaestroFlows? _flows;
        private string? _flowsError;
        private bool _flowsLoading;
        // Each favorite's GitHub reads, by part and repository; removing a favorite drops its reads with it.
        private readonly Part _codeflow;
        private readonly Part _automated;
        private readonly Part _manifest;
        private readonly Part[] _parts;
        // The manifests the newest load reads with the current sign-in; only the UI thread replaces it.
        private ManifestShare? _manifests;
        private readonly IDiscoveryWorkspaces? _workspaces;
        private string? _saveError;
        private bool _seeded;
        private bool _rendering;
        private bool _started;
        private bool _loadingMore;
        private string? _moreError;

        public InsertionsView(InsertionsProvider provider, InsertionsSnapshot snapshot, IDiscoveryHost host)
        {
            _provider = provider;
            _snapshot = snapshot;
            _host = host;
            _epoch = host.AccountEpoch;
            _opener = host as IDiscoveryOpener;
            _workspaces = host as IDiscoveryWorkspaces;
            _cursors = [.. snapshot.Cursors];
            var client = provider._codeflow.Client;
            _codeflow = new("codeflow", "codeflow PRs", "codeflow pull requests", CodeflowData.FlowsPendingNote, CodeflowData.FlowsFailedNote,
                () => provider.CodeflowEndedForTesting)
            {
                Plan = (favorite, flows) => CodeflowData.Plan(favorite, flows) is var plan && plan.Searches ? new(null, plan) : new(plan.Note, null),
                Read = async (work, credential, account, token) =>
                    await provider._codeflow.ReadAsync((CodeflowPlan)work, credential, account, token).ConfigureAwait(false),
            };
            _automated = new("automated", "automated PRs", "automated pull requests", "Automated PRs are read once Maestro flows load.",
                "Automated PRs weren't read because Maestro flows couldn't be loaded.", () => provider.AutomatedEndedForTesting)
            {
                Plan = (favorite, flows) => CodeflowData.Locate(favorite, flows) switch
                {
                    (_, { } repository) => new(null, repository),
                    var (location, _) => new(LocationNote(location, "its automated PRs aren't looked up"), null),
                },
                Read = async (work, credential, account, token) =>
                    await AutomatedSource.ReadAsync(client, (string)work, credential, account, token).ConfigureAwait(false),
            };
            _manifest = new("manifest", "source-manifest freshness", "dotnet/dotnet's source manifest",
                "Source-manifest freshness is read once Maestro flows load.",
                "Source-manifest freshness wasn't read because Maestro flows couldn't be loaded.", () => provider.ManifestEndedForTesting)
            {
                Plan = (favorite, flows) =>
                {
                    var (location, repository) = CodeflowData.Locate(favorite, flows);
                    if (repository is null)
                        return new(LocationNote(location, "its source-manifest freshness isn't checked"), null);
                    var targets = AutomatedData.Targets(favorite, flows);
                    // With nothing to compare, nothing is read.
                    return targets.All(target => target.Unknown is not null)
                        ? new(null, null, new ManifestResult([.. targets.Select(target => AutomatedData.Unknown(target.Branch, target.Unknown!, target.Channel))]))
                        : new(null, new ManifestPlan(repository, targets));
                },
                Share = (work, signIn, showing) => Manifests(signIn, showing) is { } share ? ((ManifestPlan)work, share) : null,
                Read = async (work, credential, account, token) => work is (ManifestPlan plan, ManifestShare share)
                    ? await AutomatedSource.ReadManifestAsync(client, plan, share, credential, account, token).ConfigureAwait(false)
                    : throw new InvalidOperationException("A manifest read needs its load's share."),
            };
            _parts = [_codeflow, _automated, _manifest];
            var list = new ItemsControl
            {
                ItemsSource = _items,
                ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
                ItemTemplate = new FuncDataTemplate<object?>((item, _) => item switch
                {
                    ListHeader => Header(),
                    ListRow row => Row(row),
                    ListFooter footer => Footer(footer),
                    FlowsHeader header => FlowsTitle(header),
                    FlowsGroup group => FlowsGroupTitle(group),
                    FlowsRow row => FlowRow(row),
                    AutomatedItem automated => Automated(automated),
                    AutomatedGroupItem group => AutomatedGroupTitle(group),
                    AutomatedRowItem row => AutomatedPr(row),
                    ManifestItem manifest => Manifest(manifest),
                    _ => new Panel(),
                }),
            };
            var scroll = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                Content = list,
            };
            // Failures stay above the controls, so scrolling through many favorites never hides them.
            var failures = new StackPanel { Spacing = 4, [DockPanel.DockProperty] = Dock.Top };
            if (snapshot.Choice.Error is { } error)
                failures.Children.Add(Colored(error, "Red"));
            failures.Children.Add(_saveFailure);
            var picker = new StackPanel { Spacing = 6, Margin = new(0, 0, 0, 8) };
            picker.Children.Add(new SelectableTextBlock { Text = "Products", FontWeight = FontWeight.SemiBold });
            _all = new Button { Content = "Show all products", Classes = { "ghost" }, Margin = new(0, 0, 12, 0) };
            AutomationProperties.SetName(_all, "Show all products");
            _all.Click += (_, _) => Choose([]);
            _boxes.Children.Add(_all);
            picker.Children.Add(_boxes);
            picker.Children.Add(new SelectableTextBlock { Text = "Favorite repositories", FontWeight = FontWeight.SemiBold });
            AutomationProperties.SetName(_repositories, "Favorite repository");
            _repositories.ItemsSource = _offeredRepositories;
            _repositories.SelectionChanged += (_, _) => _addFavorite.IsEnabled = _repositories.SelectedItem is not null;
            AutomationProperties.SetName(_addFavorite, "Add favorite repository");
            _addFavorite.Click += (_, _) => AddFavorite();
            _repositories.Margin = new(0, 0, 8, 4);
            _repositories.ItemTemplate = new FuncDataTemplate<string>((repository, _) =>
                new TextBlock { Text = repository, TextTrimming = TextTrimming.CharacterEllipsis });
            // Wrapping keeps Add and each Remove on the page however long the repository name is.
            picker.Children.Add(new WrapPanel { Children = { _repositories, _addFavorite } });
            picker.Children.Add(_favoriteList);
            _choice = snapshot.Choice.Excluded;
            _favorites = snapshot.Choice.Favorites;
            // However many products and favorites there are, the controls scroll within half of what the failures leave, and
            // never take the room the list needs to show a few rows.
            var controls = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                Content = picker,
                [DockPanel.DockProperty] = Dock.Top,
            };
            Control = new DockPanel { Tag = snapshot, Children = { failures, controls, scroll } };
            void Fit()
            {
                var rest = Control.Bounds.Height - failures.Bounds.Height;
                controls.MaxHeight = Math.Max(0, Math.Min(rest / 2, rest - MinimumListHeight));
            }
            Control.SizeChanged += (_, _) => Fit();
            failures.SizeChanged += (_, _) => Fit();
            Control.AttachedToVisualTree += (_, _) => Attach();
            Control.DetachedFromVisualTree += (_, _) => Stop();
        }

        public DockPanel Control { get; }

        private InsertionChecksStore Checks => _snapshot.Checks;

        private ImmutableArray<InsertionRow> Rows => _snapshot.Shown.Rows;

        private IEnumerable<InsertionRow> Visible => Rows.Where(row => row.Product is null || !_choice.Contains(row.Product))
            .OrderByDescending(row => row.Created).ThenByDescending(row => row.Id);

        /// <summary>
        /// Shows the account's rows and checks as they are now and starts this content's requests. Content is attached only
        /// once the page commits its snapshot, and detaching cancels its requests, so only the content on screen writes them.
        /// </summary>
        private void Attach()
        {
            if (!_seeded)
            {
                // A choice saved after this snapshot read the file is newer than what it read.
                _seeded = true;
                if (Volatile.Read(ref _provider._saved) is { } saved && saved.Version > _snapshot.ChoiceVersion)
                {
                    _choice = saved.Excluded;
                    _favorites = saved.Favorites;
                }
            }
            _attached = new();
            _gate = new(DetailRequests);
            _host.LoadEnded -= LoadEnded;
            _host.LoadEnded += LoadEnded;
            _provider.SignInChanged -= SignInUpdated;
            _provider.SignInChanged += SignInUpdated;
            _provider.HandoffsChanged -= UpdateHandoffs;
            _provider.HandoffsChanged += UpdateHandoffs;
            _provider._view = this;
            Rebuild();
            if (_started)
            {
                ShowAgain();
                return;
            }
            _started = true;
            LoadRecentChecks(automatic: true);
            _ = LoadFlowsAsync(_attached.Token);
        }

        /// <summary>Loads checks for the most recent shown rows that have none, as vs-insertions does.</summary>
        private void LoadRecentChecks(bool automatic = false)
        {
            foreach (var row in Visible.Take(RecentChecks).Where(row => !Checks.ById.ContainsKey(row.Id)).ToArray())
                _ = LoadChecksAsync(row, automatic);
        }

        private void Stop()
        {
            _host.LoadEnded -= LoadEnded;
            _provider.SignInChanged -= SignInUpdated;
            _provider.HandoffsChanged -= UpdateHandoffs;
            if (_provider._view == this)
                _provider._view = null;
            _attached?.Cancel();
            _attached = null;
            _manifests?.Close();
            _manifests = null;
            // What was loading can be asked for again once the content is back.
            _loading.Clear();
            _loadingMore = false;
            _flowsLoading = false;
            // Reads under way are read again once the content is shown again.
            foreach (var part in _parts)
            {
                foreach (var state in part.States.Values)
                    Cancel(state);
            }
        }

        /// <summary>The page kept this content through a load, as when it failed, which shows it again.</summary>
        private void LoadEnded()
        {
            if (Requestable is not null)
                ShowAgain();
        }

        // Requests start only from content that can be seen, not from a page covered by Settings or an opened item, and not
        // once the content found that its account changed.
        public CancellationToken? Requestable => _attached is { } attached && Control.IsEffectivelyVisible
            && !_snapshot.AccountChangeSeen ? attached.Token : null;

        public IDiscoveryHost Host => _host;

        private void Rebuild()
        {
            RenderPicker();
            _items.Clear();
            _items.Add(new ListHeader());
            foreach (var row in Visible)
                _items.Add(new ListRow(row, Checks.ById.GetValueOrDefault(row.Id), _loading.Contains(row.Id)));
            _items.Add(new ListFooter(_cursors.Any(cursor => !cursor.Done), _loadingMore, _moreError));
            AddFlows();
        }

        /// <summary>The flows this page read, or while its read is pending or failed, the account's earlier ones.</summary>
        private MaestroFlows? ShownFlows => _flows ?? _snapshot.Flows.Last;

        /// <summary>
        /// Lists the favorites' flows from the flows shown and the favorites now, so a favorite changed while a read is
        /// pending applies to what it returns.
        /// </summary>
        private void AddFlows()
        {
            var shown = ShownFlows;
            _items.Add(FlowsHeaderItem());
            foreach (var repository in _favorites.Order(StringComparer.OrdinalIgnoreCase))
            {
                FlowsRow[] rows = [.. (shown?.Flows ?? []).Select(flow => new FlowsRow(repository, flow, Direction(flow, repository)))
                    .Where(row => row.Direction.Length != 0)
                    .OrderBy(row => row.Direction == "Outgoing")
                    .ThenBy(row => row.Direction == "Outgoing" ? row.Flow.Subscription.Target : row.Flow.Subscription.Source, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(row => row.Flow.Subscription.Channel, StringComparer.OrdinalIgnoreCase)
                    .Select(row => row with { Codeflow = Cell(repository, row.Flow) })
                    .Select(WithHandoff)];
                _items.Add(Group(repository, shown is not null && rows.Length == 0));
                foreach (var row in rows)
                    _items.Add(row);
                foreach (var item in AutomatedItems(AutomatedOf(repository)))
                    _items.Add(item);
                _items.Add(ManifestOf(repository));
            }
            RenderFavorites();
        }

        private FlowsHeader FlowsHeaderItem()
        {
            var shown = ShownFlows;
            var earlier = _flows is null && shown is not null;
            var status = _flowsLoading ? earlier ? "Refreshing Maestro flows; showing earlier results." : "Loading Maestro flows..."
                : _flowsError is { } error ? earlier ? $"Couldn't refresh Maestro flows; showing earlier results. {error}"
                    : $"Couldn't load Maestro flows. {error}"
                : shown is null ? "Maestro flows not loaded." : null;
            return new(status, _flowsError is not null, shown?.ChannelsError, _favorites.IsEmpty, SignInError,
                SignInPending && _codeflow.States.Values.Any(state => state.Result is not null)
                    ? "Checking your GitHub.com sign-in; showing earlier codeflow results." : null);
        }

        /// <summary>The sign-in this visit's codeflow reads use, if one was asked for.</summary>
        private CodeflowSignIn? VisitSignIn => _provider._signIn is { } signIn && signIn.Host == _host && signIn.Visit == _host.Visit
            && signIn.Epoch == _host.AccountEpoch ? signIn : null;

        private bool SignInPending => VisitSignIn is { Ended: false };

        /// <summary>Why the visit's sign-in failed, which the section shows once for every favorite it stopped.</summary>
        private string? SignInError => VisitSignIn?.Error;

        private FlowsGroup Group(string repository, bool unnamed)
        {
            var (text, failed) = Status(_codeflow, repository, unnamed);
            return new(repository, unnamed, text, failed);
        }

        private AutomatedItem AutomatedOf(string repository)
        {
            var (text, failed) = Status(_automated, repository, false);
            return new(repository, text, failed, _automated.States.GetValueOrDefault(repository)?.Result as AutomatedResult);
        }

        /// <summary>The favorite's automated pull requests as list items, each group and row its own so the list virtualizes them.</summary>
        private IEnumerable<object> AutomatedItems(AutomatedItem item)
        {
            yield return item;
            foreach (var group in item.Result?.Groups ?? [])
            {
                yield return new AutomatedGroupItem(item.Repository, group);
                foreach (var row in group.Rows)
                    yield return new AutomatedRowItem(item.Repository, row, HandoffOf(row.Pr.Target));
            }
        }

        // The account the content was made for; it never shows or starts handoffs of a later one.
        private readonly long _epoch;

        // Only the account the content was made for; handoffs from before it changed are dropped with the rows they were about.
        private PrHandoff? HandoffOf(GitHubItemTarget target) => _provider.HandoffOf(_epoch, target);

        private FlowsRow WithHandoff(FlowsRow row) =>
            row with { Handoff = row.Codeflow?.Primary is { } pr ? HandoffOf(pr.Target) : null };

        // A menu the content showed before the account changed can still be chosen from, but it no longer speaks for the page.
        private Task HandOffAsync(GitHubItemTarget target, string pending, Func<Task<DiscoveryHandoffResult>> handoff) =>
            _epoch == _host.AccountEpoch ? _provider.HandOffAsync(_epoch, target, pending, handoff) : Task.CompletedTask;

        /// <summary>Replaces only the pull request rows whose handoff changed.</summary>
        private void UpdateHandoffs()
        {
            for (var i = 0; i < _items.Count; i++)
            {
                switch (_items[i])
                {
                    case FlowsRow row when WithHandoff(row) is var now && now != row:
                        _items[i] = now;
                        break;
                    case AutomatedRowItem row when HandoffOf(row.Row.Pr.Target) is var handoff && handoff != row.Handoff:
                        _items[i] = row with { Handoff = handoff };
                        break;
                }
            }
        }

        private ManifestItem ManifestOf(string repository)
        {
            var (text, failed) = Status(_manifest, repository, false);
            return new(repository, text, failed, _manifest.States.GetValueOrDefault(repository)?.Result as ManifestResult);
        }

        /// <summary>What the favorite's read of the part is doing, or why it failed or wasn't done.</summary>
        private (string? Text, bool Failed) Status(Part part, string repository, bool unnamed) =>
            part.States.GetValueOrDefault(repository) switch
            {
                { Note: { } note } => (note, false),
                // Codeflow's are shown above every favorite while they're the section's, and by the favorite once they aren't.
                { Read: null, SignInFailed: true, Error: var error } when part == _codeflow && error == SignInError => ((string?)null, false),
                { Read: null, Error: { } error, Result: not null } => ($"Couldn't refresh {part.Label}; showing earlier results. {error}", true),
                { Read: null, Error: { } error } => ($"Couldn't load {part.Label}. {error}", true),
                { Final: true } => (null, false),
                // Until its read ends, or while it waits to be read again.
                { Result: not null } => ($"Refreshing {part.Label}; showing earlier results.", false),
                not null => ($"Loading {part.Label}...", false),
                // Favorites are read once the page has flows. Without any, the section says so; with the account's earlier
                // ones shown, each favorite does, since nothing is read for them.
                null when unnamed && part == _codeflow || _flows is null && ShownFlows is null => (null, false),
                null when _flows is null && _flowsError is not null => (part.FailedNote, true),
                null when _flows is null => (part.PendingNote, false),
                null => ($"Loading {part.Label}...", false),
            };

        private CodeflowCell? Cell(string repository, MaestroFlow flow) =>
            (_codeflow.States.GetValueOrDefault(repository)?.Result as CodeflowResult)?.For(flow.Subscription);

        /// <summary>Replaces only the favorite's group and rows, so the rest of the list keeps its focus and scroll.</summary>
        private void UpdateFavorite(string favorite)
        {
            bool Mine(string repository) => repository.Equals(favorite, StringComparison.OrdinalIgnoreCase);
            for (var i = 0; i < _items.Count; i++)
            {
                switch (_items[i])
                {
                    case FlowsGroup group when Mine(group.Repository):
                        if (Group(group.Repository, group.Unnamed) is var updated && updated != group)
                            _items[i] = updated;
                        break;
                    case FlowsRow row when Mine(row.Repository):
                        if (WithHandoff(row with { Codeflow = Cell(row.Repository, row.Flow) }) is var shownRow && shownRow != row)
                            _items[i] = shownRow;
                        break;
                    case AutomatedItem automated when Mine(automated.Repository):
                        if (AutomatedOf(automated.Repository) is var now && now != automated)
                        {
                            var end = i + 1;
                            while (end < _items.Count && _items[end] is AutomatedGroupItem or AutomatedRowItem)
                                end++;
                            if (now.Result == automated.Result)
                            {
                                _items[i] = now;
                                i = end - 1;
                                break;
                            }
                            for (var at = end - 1; at > i; at--)
                                _items.RemoveAt(at);
                            _items[i] = now;
                            foreach (var item in AutomatedItems(now).Skip(1))
                                _items.Insert(++i, item);
                        }
                        break;
                    case ManifestItem manifest when Mine(manifest.Repository):
                        if (ManifestOf(manifest.Repository) is var current && current != manifest)
                            _items[i] = current;
                        break;
                }
            }
        }

        private void UpdateHeader()
        {
            for (var i = 0; i < _items.Count; i++)
            {
                if (_items[i] is FlowsHeader header && FlowsHeaderItem() is var updated && updated != header)
                    _items[i] = updated;
            }
        }

        /// <summary>Favorites the sign-in stopped show why once the section doesn't.</summary>
        private void SignInUpdated()
        {
            UpdateHeader();
            foreach (var favorite in _parts.SelectMany(part => part.States.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToArray())
                UpdateFavorite(favorite);
        }

        /// <summary>
        /// One favorite's read of a part on this content: what it last read, and the read under way, which is the only one
        /// that may change it. It's kept until the favorite is removed, so a favorite always shows a result or why it has none.
        /// </summary>
        private sealed class FavoriteRead
        {
            public CancellationTokenSource? Read { get; set; }

            /// <summary>Whether a read succeeded or found nothing to search for, so this content doesn't read it again.</summary>
            public bool Final { get; set; }

            /// <summary>Whether the last read ended because the visit's sign-in failed, which the section shows once.</summary>
            public bool SignInFailed { get; set; }

            /// <summary>
            /// The page's load during which the read that failed started, or null when the last read didn't fail, as when
            /// it was dropped. A failure isn't read again until the page starts a later load.
            /// </summary>
            public long? FailedIn { get; set; }

            public object? Result { get; set; }

            /// <summary>Whether <see cref="Result"/> needed nothing read, so no sign-in confirmed it.</summary>
            public bool Unsigned { get; set; }

            /// <summary>Whether the read under way waits for the sign-in, which a new visit then asks for again.</summary>
            public bool AwaitingSignIn { get; set; }

            public string? Error { get; set; }
            public string? Note { get; set; }
        }

        /// <param name="Note">Why nothing is read, shown instead of a result.</param>
        /// <param name="Work">What to read with the sign-in, or null when nothing is.</param>
        /// <param name="Done">The result when it needs nothing read.</param>
        private sealed record PartPlan(string? Note, object? Work, object? Done = null);

        /// <summary>
        /// One kind of GitHub read every favorite gets once the content has flows. Parts share the sign-in but nothing
        /// else, so one failing or waiting never holds back another.
        /// </summary>
        private sealed class Part(string key, string label, string reading, string pendingNote, string failedNote, Func<Action<string>?> ended)
        {
            /// <summary>What the account's results are kept under.</summary>
            public string Key => key;

            public string Label => label;

            /// <summary>What GitHub is asked for, as a permission failure names it.</summary>
            public string Reading => reading;
            public string PendingNote => pendingNote;
            public string FailedNote => failedNote;
            public Action<string>? Ended => ended();
            public Dictionary<string, FavoriteRead> States { get; } = new(StringComparer.OrdinalIgnoreCase);

            /// <summary>Works out what to read; it grows with the flows, so it runs off the UI thread.</summary>
            public required Func<string, MaestroFlows, PartPlan> Plan { get; init; }

            public required Func<object, GitHubCredential, GitHubAccount, CancellationToken, Task<object?>> Read { get; init; }

            /// <summary>
            /// Joins the work to what the load shares with the sign-in, on the UI thread; null when the load or sign-in
            /// was replaced, so the favorite is read in the newer one. A read giving null was replaced the same way.
            /// </summary>
            public Func<object, CodeflowSignIn, long, object?>? Share { get; init; }
        }

        private static string LocationNote(RepositoryLocation location, string skipped) => location switch
        {
            RepositoryLocation.Conflicting => $"Flows name this repository at more than one location, so {skipped}.",
            RepositoryLocation.AzureDevOps => $"This repository is in Azure DevOps, so {skipped}.",
            RepositoryLocation.Elsewhere => $"This repository isn't on github.com, so {skipped}.",
            _ => $"Flows don't say where this repository is, so {skipped}.",
        };

        /// <summary>
        /// Starts reading favorites that have no read under way and no final result: ones never read, ones whose last read
        /// was dropped, and ones whose last read failed during an earlier load of the page. Every caller goes through this,
        /// so a failure is asked again once per load the page starts, however many times the content is shown during it.
        /// Flows load at most once for content, before any of its favorites is read, so their loading can't retry one.
        /// </summary>
        private void StartCodeflow(IEnumerable<string> favorites)
        {
            if (_flows is not { } flows || Requestable is not { } token)
                return;
            foreach (var part in _parts)
            {
                foreach (var favorite in favorites)
                {
                    if (!part.States.TryGetValue(favorite, out var state))
                        part.States[favorite] = state = new();
                    else if (state.Read is not null || state.Final || state.FailedIn >= _host.Showing)
                        continue;
                    var read = CancellationTokenSource.CreateLinkedTokenSource(token);
                    state.Read = read;
                    state.Error = null;
                    state.SignInFailed = false;
                    state.FailedIn = null;
                    UpdateFavorite(favorite);
                    _ = ReadPartAsync(part, favorite, state, read, flows, _host.Showing);
                }
            }
        }

        /// <summary>
        /// The content is shown again, or the page kept it through a load: favorites without a final result are read
        /// again. Reads still under way carry on. A new visit checks the sign-in again even when every favorite is final, so
        /// a sign-in changed to another account outside the app resets the page as on other pages.
        /// </summary>
        private void ShowAgain()
        {
            // Flows a detached page didn't finish reading are read once it's shown, which can be after it's attached, as
            // when it's attached under an opened item that then closes. Flows that failed wait for a refresh.
            if (_flows is null && _flowsError is null && Requestable is { } token)
                _ = LoadFlowsAsync(token);
            if (Requestable is not null && _parts.Any(part => part.States.Values.Any(state => state.Result is not null && !state.Unsigned
                    || state.Read is not null && state.AwaitingSignIn)))
                _provider.SignIn(_host);
            SignInUpdated();
            StartCodeflow(_favorites);
        }

        /// <summary>
        /// Whether the read is still the favorite's on content that can be seen. A read that isn't is dropped rather than
        /// shown; content shown again, or kept through the page's next load, reads it again.
        /// </summary>
        private bool Current(Part part, string favorite, FavoriteRead state, CancellationTokenSource read) => !read.IsCancellationRequested
            && state.Read == read && part.States.TryGetValue(favorite, out var current) && current == state && Requestable is not null;

        /// <summary>Ends the read, keeping what the favorite showed before it so it shows that it's read again.</summary>
        private void Drop(Part part, string favorite, FavoriteRead state, CancellationTokenSource read)
        {
            if (state.Read != read)
                return;
            Cancel(state);
            if (part.States.TryGetValue(favorite, out var current) && current == state)
                UpdateFavorite(favorite);
        }

        private static void Cancel(FavoriteRead state)
        {
            if (state.Read is not { } read)
                return;
            state.Read = null;
            read.Cancel();
            read.Dispose();
        }

        private static void Finish(FavoriteRead state)
        {
            state.Read?.Dispose();
            state.Read = null;
        }

        /// <summary>
        /// The manifests shared by reads of the newest load with the current sign-in, or null for a read of an older one,
        /// which never starts a request or adds to them.
        /// </summary>
        private ManifestShare? Manifests(CodeflowSignIn signIn, long showing)
        {
            if (showing != _host.Showing || signIn != _provider._signIn || _attached is not { } attached)
                return null;
            if (_manifests is { } current && current.SignIn == signIn && current.Showing == showing && current.Lifetime == attached.Token)
                return current;
            _manifests?.Close();
            return _manifests = new(signIn, showing, attached.Token);
        }

        /// <summary>The read belonged to a load or sign-in since replaced, so the favorite is read in the current one.</summary>
        private void Replaced(Part part, string favorite, FavoriteRead state, CancellationTokenSource read)
        {
            Drop(part, favorite, state, read);
            StartCodeflow([favorite]);
        }

        /// <summary>
        /// Whether a part's read still answers for the current load: one that isn't shared always does, and a shared one only
        /// while its share is still the content's, as a newer load or sign-in replaces it.
        /// </summary>
        private bool Shared(Part part, object work) => part.Share is null || work is (ManifestPlan, ManifestShare share) && share == _manifests;

        private async Task ReadPartAsync(Part part, string favorite, FavoriteRead state, CancellationTokenSource read, MaestroFlows flows,
            long showing)
        {
            try
            {
                await ReadPartCoreAsync(part, favorite, state, read, flows, showing);
            }
            finally
            {
                part.Ended?.Invoke(favorite);
            }
        }

        private async Task ReadPartCoreAsync(Part part, string favorite, FavoriteRead state, CancellationTokenSource read,
            MaestroFlows flows, long showing)
        {
            var token = read.Token;
            var sequence = _provider._codeflow.NextRead();
            PartPlan plan;
            try
            {
                plan = await Task.Run(() => part.Plan(favorite, flows), token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (!Current(part, favorite, state, read))
            {
                Drop(part, favorite, state, read);
                return;
            }
            if (plan.Work is not { } work)
            {
                Finish(state);
                state.Note = plan.Note;
                if (plan.Done is not null)
                {
                    state.Result = plan.Done;
                    state.Unsigned = true;
                }
                state.Final = true;
                UpdateFavorite(favorite);
                return;
            }
            CodeflowSignIn signIn;
            state.AwaitingSignIn = true;
            while (true)
            {
                signIn = _provider.SignIn(_host);
                await Task.WhenAny(signIn.Task, signIn.Replaced.Task);
                if (!Current(part, favorite, state, read))
                {
                    state.AwaitingSignIn = false;
                    Drop(part, favorite, state, read);
                    return;
                }
                // A newer visit or load replaced the sign-in while this read waited, or it ended in a way this load
                // doesn't use, so the read uses the one asked for now instead.
                if (signIn.Ended && _provider._signIn == signIn && signIn.Reusable(_host))
                    break;
            }
            state.AwaitingSignIn = false;
            if (signIn.Error is { } failed)
            {
                // Why shows once, above every favorite, as it's the same for all of them.
                Finish(state);
                state.SignInFailed = true;
                state.Error = failed;
                state.FailedIn = showing;
                UpdateFavorite(favorite);
                return;
            }
            if (signIn.RefusedIn is not null)
            {
                Finish(state);
                state.Error = CodeflowData.Text(new GitHubNotificationsException(NotificationFailureKind.Auth, "Sign-in refused."));
                state.FailedIn = showing;
                UpdateFavorite(favorite);
                return;
            }
            // Content replacing what the sign-in was asked for reports its account before using it.
            _provider.Report(signIn);
            if (!signIn.Reported || !Current(part, favorite, state, read))
            {
                Drop(part, favorite, state, read);
                return;
            }
            var (credential, account) = (signIn.Credential!, signIn.Account!);
            if (state.Result is null && _snapshot.Codeflow.Get(part.Key, account.Key, favorite) is { } earlier)
            {
                state.Result = earlier;
                UpdateFavorite(favorite);
            }

            object? result = null;
            string? error = null;
            if (part.Share is { } join)
            {
                if (join(work, signIn, showing) is not { } joined)
                {
                    Replaced(part, favorite, state, read);
                    return;
                }
                work = joined;
            }
            try
            {
                result = await Task.Run(() => part.Read(work, credential, account, token), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (GitHubNotificationsException failure)
            {
                error = CodeflowData.Text(failure, part.Reading);
                // GitHub refused the sign-in this read used, which is asked for again at the page's next load. A shared read
                // a newer one replaced isn't this load's answer, so it refuses nothing.
                if (failure.Kind == NotificationFailureKind.Auth && Shared(part, work))
                    _provider.Refuse(signIn, showing);
            }
            // Anything else could describe a request, so only fixed text is shown.
            catch (Exception)
            {
                error = CodeflowData.Text(CodeflowData.Unreadable());
            }
            if (!Current(part, favorite, state, read))
            {
                Drop(part, favorite, state, read);
                return;
            }
            if (result is null && error is null || !Shared(part, work))
            {
                Replaced(part, favorite, state, read);
                return;
            }
            Finish(state);
            state.Final = error is null;
            state.Error = error;
            state.FailedIn = error is null ? null : showing;
            if (result is not null)
            {
                state.Result = result;
                _snapshot.Codeflow.Keep(part.Key, account.Key, favorite, result, sequence);
            }
            UpdateFavorite(favorite);
        }
        /// <summary>As vs-insertions lists them: a flow into the repository is incoming, and one to itself is listed once.</summary>
        private static string Direction(MaestroFlow flow, string repository)
        {
            var into = flow.Subscription.Target.Equals(repository, StringComparison.OrdinalIgnoreCase);
            var from = flow.Subscription.Source.Equals(repository, StringComparison.OrdinalIgnoreCase);
            return into ? "Incoming" : from ? "Outgoing" : "";
        }

        /// <summary>
        /// Brings every product control in line with the one choice the rows are filtered by. Boxes are kept by product, so
        /// the one with focus keeps it when boxes for products loaded later are added beside it.
        /// </summary>
        private void RenderPicker()
        {
            _rendering = true;
            try
            {
                foreach (var product in Rows.Select(row => row.Product).OfType<string>().Concat(_choice))
                {
                    if (_boxByProduct.ContainsKey(product))
                        continue;
                    var at = _offered.BinarySearch(product, StringComparer.CurrentCultureIgnoreCase);
                    at = at < 0 ? ~at : at;
                    _offered.Insert(at, product);
                    var box = Box(product);
                    box.IsCheckedChanged += (_, _) =>
                    {
                        if (!_rendering)
                            Choose(box.IsChecked == true ? _choice.Remove(product) : [.. _choice.Append(product).Distinct()]);
                    };
                    _boxByProduct.Add(product, box);
                    _boxes.Children.Insert(at + 1, box);
                }
                foreach (var (product, box) in _boxByProduct)
                    box.IsChecked = !_choice.Contains(product);
                var focused = _all.IsFocused;
                _all.IsEnabled = !_choice.IsEmpty;
                // Show all can't keep focus once it's disabled, so focus moves to the choices it changed.
                if (focused && !_all.IsEnabled && _offered.Count > 0)
                    _boxByProduct[_offered[0]].Focus(NavigationMethod.Tab);
                _saveFailure.Text = _saveError;
                _saveFailure.IsVisible = _saveError is not null;
            }
            finally
            {
                _rendering = false;
            }
        }

        /// <summary>
        /// Applies a choice to the rows at once, as nothing needs to be read again, and saves it. A choice that couldn't be
        /// saved stays in effect on this content until the page next loads, and shows the error.
        /// </summary>
        private void Choose(ImmutableArray<string> excluded)
        {
            _choice = excluded;
            Save();
            Rebuild();
            // Rows the choice now shows among the most recent load their checks, as on first showing.
            LoadRecentChecks();
        }

        /// <summary>
        /// Saves the products and favorites together, so saving one never drops the other. A choice that couldn't be saved
        /// stays in effect on this content until the page next loads, and shows the error.
        /// </summary>
        private void Save()
        {
            try
            {
                _provider._products.Save(_choice, _favorites);
                _saveError = null;
                Volatile.Write(ref _provider._saved, new(_provider._saved.Version + 1, _choice, _favorites));
            }
            catch (Exception saving) when (saving is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                _saveError = $"Couldn't save the product choices to {_provider._products.FilePath}.";
            }
        }

        private void AddFavorite()
        {
            if (_repositories.SelectedItem is not string repository)
                return;
            _favorites = _favorites.Add(repository);
            Save();
            Rebuild();
            StartCodeflow([repository]);
            // The chosen repository leaves the choices and Add can't keep focus, so focus goes back to the choices.
            _repositories.Focus(NavigationMethod.Tab);
        }

        private void RemoveFavorite(string repository)
        {
            var ordered = _favorites.Order(StringComparer.OrdinalIgnoreCase).ToList();
            var at = ordered.FindIndex(favorite => favorite.Equals(repository, StringComparison.OrdinalIgnoreCase));
            var next = at + 1 < ordered.Count ? ordered[at + 1] : at > 0 ? ordered[at - 1] : null;
            _favorites = [.. _favorites.Where(favorite => !favorite.Equals(repository, StringComparison.OrdinalIgnoreCase))];
            // Reads still under way for it are dropped, and adding it back reads it again from the start.
            foreach (var part in _parts)
            {
                if (part.States.Remove(repository, out var reading))
                    Cancel(reading);
            }
            Save();
            Rebuild();
            // Focus moves to a neighboring favorite's Remove, as its own button is gone, or to the choices after the last.
            if (next is not null && _favoriteByRepository.TryGetValue(next, out var neighbor))
                ((Panel)neighbor).Children.OfType<Button>().Single().Focus(NavigationMethod.Tab);
            else
                _repositories.Focus(NavigationMethod.Tab);
        }

        /// <summary>
        /// Brings the favorite controls in line with the favorites and the flows shown. Controls are kept by repository, and
        /// the selected choice by name, so the control with focus keeps it and the selection stays on the same repository.
        /// </summary>
        private void RenderFavorites()
        {
            var selected = _repositories.SelectedItem as string;
            // Sets, so a rebuild with nothing changed takes time in proportion to the repositories rather than their square.
            // Each repository that's really inserted still moves the ones after it.
            var favorite = new HashSet<string>(_favorites, StringComparer.OrdinalIgnoreCase);
            string[] offered = [.. (ShownFlows?.Repositories ?? []).Where(repository => !favorite.Contains(repository))];
            var keep = new HashSet<string>(offered, StringComparer.Ordinal);
            for (var i = _offeredRepositories.Count - 1; i >= 0; i--)
            {
                if (!keep.Contains(_offeredRepositories[i]))
                    _offeredRepositories.RemoveAt(i);
            }
            for (var i = 0; i < offered.Length; i++)
            {
                if (i >= _offeredRepositories.Count || _offeredRepositories[i] != offered[i])
                    _offeredRepositories.Insert(i, offered[i]);
            }
            _repositories.SelectedItem = offered.FirstOrDefault(repository => repository.Equals(selected, StringComparison.OrdinalIgnoreCase));
            _addFavorite.IsEnabled = _repositories.SelectedItem is not null;

            string[] favorites = [.. _favorites.Order(StringComparer.OrdinalIgnoreCase)];
            foreach (var removed in _favoriteByRepository.Keys.Where(key => !favorite.Contains(key)).ToArray())
            {
                _favoriteList.Children.Remove(_favoriteByRepository[removed]);
                _favoriteByRepository.Remove(removed);
            }
            for (var i = 0; i < favorites.Length; i++)
            {
                if (_favoriteByRepository.ContainsKey(favorites[i]))
                    continue;
                var repository = favorites[i];
                var remove = new Button { Content = "Remove", Classes = { "ghost" }, FontSize = 12 };
                AutomationProperties.SetName(remove, $"Remove favorite {repository}");
                remove.Click += (_, _) => RemoveFavorite(repository);
                var entry = new WrapPanel
                {
                    Children =
                    {
                        new SelectableTextBlock
                        {
                            Text = repository, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
                            Margin = new(0, 0, 8, 0),
                        },
                        remove,
                    },
                };
                _favoriteByRepository.Add(repository, entry);
                _favoriteList.Children.Insert(i, entry);
            }
        }

        /// <summary>
        /// Reads the flows once the page is shown. Only an Azure CLI account change leaves the section: it drops the page as
        /// a request for the insertion list would. Anything else Maestro or Azure CLI fails with shows in the section.
        /// </summary>
        private async Task LoadFlowsAsync(CancellationToken token)
        {
            Action? finished = null;
            try
            {
                await ReadFlowsAsync(token, done => finished = done);
            }
            finally
            {
                finished?.Invoke();
            }
        }

        private async Task ReadFlowsAsync(CancellationToken token, Action<Action?> resolving)
        {
            if (_flowsLoading)
                return;
            _flowsLoading = true;
            Rebuild();
            var maestro = _snapshot.Maestro;
            MaestroFlows? flows = null;
            string? error = null;
            try
            {
                var identity = await maestro.IdentityAsync(token);
                if (identity is null)
                {
                    error = MaestroText.UnknownAccount;
                }
                else if (identity != _snapshot.IdentityKey)
                {
                    throw new AdoFailureException(AdoFailure.AccountChanged);
                }
                else
                {
                    var subscriptions = await maestro.SubscriptionsAsync(token);
                    ImmutableArray<MaestroDefaultChannel> channels = default;
                    string? channelsError = null;
                    try
                    {
                        channels = await maestro.DefaultChannelsAsync(token);
                    }
                    catch (AdoFailureException failure) when (failure.Failure != AdoFailure.AccountChanged && !token.IsCancellationRequested)
                    {
                        channelsError = MaestroText.For(failure.Failure);
                    }
                    // Resolving grows with both lists, so it stays off the UI thread like the reads.
                    var forTesting = _provider.ResolvingForTesting;
                    flows = await Task.Run(() =>
                    {
                        resolving(forTesting?.Invoke());
                        return MaestroData.Resolve(subscriptions, channels, channelsError);
                    }, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (AdoFailureException failure)
            {
                if (token.IsCancellationRequested)
                    return;
                if (failure.Failure == AdoFailure.AccountChanged)
                {
                    Failure(failure, token);
                    return;
                }
                error = MaestroText.For(failure.Failure);
            }

            if (token.IsCancellationRequested)
                return;
            _flowsLoading = false;
            _flows = flows;
            _flowsError = error;
            if (flows is not null)
                _snapshot.Flows.Keep(flows, _snapshot.Sequence);
            Rebuild();
            StartCodeflow(_favorites);
        }

        private void Update(InsertionRow row)
        {
            for (var i = 0; i < _items.Count; i++)
            {
                if (_items[i] is ListRow { Row.Id: var id } && id == row.Id)
                    _items[i] = new ListRow(row, Checks.ById.GetValueOrDefault(row.Id), _loading.Contains(row.Id));
            }
        }

        private async Task LoadChecksAsync(InsertionRow row, bool automatic = false)
        {
            if ((automatic ? _attached?.Token : Requestable) is not { } token || !_loading.Add(row.Id))
                return;
            var gate = _gate;
            Update(row);
            InsertionDetails result;
            try
            {
                await gate.WaitAsync(token);
                try
                {
                    result = new(await ChecksAsync(_snapshot.Load, row.Id, token), null);
                }
                finally
                {
                    gate.Release();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                result = new(null, Failure(error, token));
            }

            if (token.IsCancellationRequested)
                return;
            _loading.Remove(row.Id);
            Checks.ById[row.Id] = result.Error is null ? result : result with { Checks = Checks.ById.GetValueOrDefault(row.Id)?.Checks };
            Update(row);
        }

        private async Task LoadMoreAsync()
        {
            if (Requestable is not { } token || _loadingMore)
                return;
            _loadingMore = true;
            _moreError = null;
            Rebuild();
            string? error = null;
            for (var i = 0; i < _cursors.Length; i++)
            {
                var cursor = _cursors[i];
                if (cursor.Done)
                    continue;
                ImmutableArray<JsonElement> items;
                InsertionRow[] read;
                try
                {
                    items = await _snapshot.Load.GetPageAsync(ListUrl(cursor.Creator, cursor.Read), token);
                    read = [.. Parse(items)];
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception failure)
                {
                    if (token.IsCancellationRequested)
                        return;
                    error = Failure(failure, token);
                    if (token.IsCancellationRequested)
                        return;
                    continue;
                }

                if (token.IsCancellationRequested)
                    return;
                // An account's place moves only with a page that was kept, by all it returned, so a failure never skips one.
                var known = Rows.Select(row => row.Id).ToHashSet();
                _snapshot.Shown.Rows = Rows.AddRange(read.Where(row => known.Add(row.Id)));
                _cursors[i] = cursor with { Read = cursor.Read + items.Length, Done = items.Length < PageSize };
            }

            _loadingMore = false;
            _moreError = error;
            Rebuild();
            // Older pages can still bring the most recent shown rows, when the choice hid every earlier one.
            LoadRecentChecks();
        }

        private string Failure(Exception error, CancellationToken token)
        {
            // Content that's still the page's marks its snapshot, so the page's next load drops it even if no token can be had
            // then, and stops asking as this account. Refreshing is ignored while the page is covered, until it's shown again.
            if (error is AdoFailureException { Failure: AdoFailure.AccountChanged } && !token.IsCancellationRequested)
            {
                _snapshot.SeeAccountChange();
                Stop();
                Rebuild();
                _host.Refresh();
            }
            // Anything else could describe a request or carry a token, so only fixed text is shown.
            return AzureDevOpsText.For(error is AdoFailureException failure ? failure.Failure : AdoFailure.InvalidResponse);
        }

        private Control Header()
        {
            var shown = Visible.Count();
            var panel = new StackPanel { Spacing = 4, Margin = new(0, 12, 0, 6) };
            panel.Children.Add(new SelectableTextBlock { Text = $"{SectionName} ({shown})", FontWeight = FontWeight.SemiBold });
            if (_snapshot.Error is { } error)
            {
                panel.Children.Add(Colored(_snapshot.Stale ? $"Couldn't refresh {SectionName}; showing earlier results. {error}"
                    : $"Couldn't load {SectionName}. {error}", "Red"));
            }
            else if (shown == 0)
            {
                panel.Children.Add(Colored("No insertion PRs for the selected products.", "Base04"));
            }
            return panel;
        }

        private Control Footer(ListFooter footer)
        {
            var panel = new StackPanel { Spacing = 4, Margin = new(0, 8, 0, 0) };
            if (footer.Error is { } error)
                panel.Children.Add(Colored($"Couldn't load more. {error}", "Red"));
            if (footer.More)
            {
                var more = new Button { Content = footer.Loading ? "Loading more..." : "Load more", IsEnabled = !footer.Loading,
                    HorizontalAlignment = HorizontalAlignment.Left };
                AutomationProperties.SetName(more, "Load more insertions");
                more.Click += (_, _) => _ = LoadMoreAsync();
                panel.Children.Add(more);
            }
            return panel;
        }

        private Control FlowsTitle(FlowsHeader header)
        {
            var panel = new StackPanel { Spacing = 4, Margin = new(0, 16, 0, 6) };
            panel.Children.Add(new SelectableTextBlock { Text = "Maestro flows", FontWeight = FontWeight.SemiBold });
            if (header.Status is { } status)
                panel.Children.Add(Colored(status, header.Failed ? "Red" : "Base04"));
            if (header.ChannelsError is { } channels)
                panel.Children.Add(Colored($"Couldn't load Maestro default channels, so whether enabled flows are effectively disabled is unknown. {channels}", "Red"));
            if (header.NoFavorites)
                panel.Children.Add(Colored("Add a favorite repository to see its Maestro flows.", "Base04"));
            if (header.GitHubError is { } github)
                panel.Children.Add(Colored($"Couldn't load codeflow PRs. {github}", "Red"));
            if (header.GitHubStatus is { } checking)
                panel.Children.Add(Colored(checking, "Base04"));
            return panel;
        }

        private static Control FlowsGroupTitle(FlowsGroup group)
        {
            var panel = new StackPanel { Spacing = 2, Margin = new(0, 8, 0, 2) };
            var title = Colored(group.Repository, "Base06");
            title.FontWeight = FontWeight.SemiBold;
            panel.Children.Add(title);
            if (group.Unnamed)
                panel.Children.Add(Colored("No subscriptions name this repository.", "Base04"));
            if (group.Codeflow is { } codeflow)
                panel.Children.Add(Colored(codeflow, group.CodeflowFailed ? "Red" : "Base04"));
            return panel;
        }

        private Control FlowRow(FlowsRow row)
        {
            var subscription = row.Flow.Subscription;
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(Colored($"{row.Direction}: {subscription.Source} → {subscription.Target}"
                + (string.IsNullOrEmpty(subscription.Branch) ? "" : $" ({subscription.Branch})"), "Base06"));
            var frequency = subscription.FrequencyNone ? "" : $" · frequency: {subscription.Frequency!.Trim()}";
            text.Children.Add(Colored($"Channel: {subscription.Channel}{frequency} · {row.Flow.State}",
                row.Flow.DefaultChannel == DefaultChannelState.Unknown && row.Flow.Active ? "Yellow"
                : row.Flow.Active ? "Green" : "Orange"));
            var side = new StackPanel { Spacing = 4, [Grid.ColumnProperty] = 1 };
            if (row.Codeflow is { } cell)
                Codeflow(row.Flow, cell, row.Handoff, text, side);
            if (_opener is { } opener && CodeflowData.AzureDevOps(subscription.TargetUrl) is { } azureDevOps)
            {
                var browse = new Button { Content = "Open in browser", Classes = { "ghost" }, FontSize = 12 };
                AutomationProperties.SetName(browse, $"Open {subscription.Target} in the browser");
                browse.Click += async (_, _) => await opener.OpenInBrowserAsync(azureDevOps.IdnHost, azureDevOps, $"repository {subscription.Target}");
                side.Children.Add(browse);
            }
            var grid = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 10, Children = { text, side } };
            var border = new Border { Padding = new(12, 6), BorderThickness = new(0, 0, 0, 1), Child = grid };
            border.Bind(Border.BorderBrushProperty, border.GetResourceObservable("Line"));
            return border;
        }

        /// <summary>The flow's codeflow pull request, as vs-insertions shows it, with what can be done with it.</summary>
        private void Codeflow(MaestroFlow flow, CodeflowCell cell, PrHandoff? handoff, StackPanel text, StackPanel side)
        {
            var now = _provider._time.GetUtcNow();
            if (cell.Primary is not { } pr)
            {
                // GitHub failing to return results leaves even the ones it did return uncertain.
                text.Children.Add(Colored(cell.Incomplete ? CodeflowData.IncompleteNote
                    : cell.Truncated ? $"No match in the first {CodeflowData.SearchSize} codeflow PRs GitHub returned; there may be one beyond them."
                    : "No codeflow PR found.", "Base04"));
            }
            else
            {
                var state = pr.State.ToString().ToLowerInvariant();
                var more = cell.MoreOpen > 0 ? $" · +{cell.MoreOpen} more open" : "";
                text.Children.Add(Colored($"PR {pr.Repository}#{pr.Number} · {state}{more} · {cell.Checks}", "Base06"));
                text.Children.Add(Colored(pr.Title, "Base04"));
                text.Children.Add(Colored($"PR activity: opened {ReviewWindow.Ago(now - pr.CreatedAt)} · updated {ReviewWindow.Ago(now - pr.UpdatedAt)}", "Base04"));
                PrActions($"codeflow PR {pr.Repository}#{pr.Number}", pr.Target, handoff, text, side);
            }
            if (CodeflowData.Stuck(flow, cell, now) is { } warning)
                text.Children.Add(Colored(warning, "Yellow"));
        }

        /// <summary>The favorite's open automated pull requests, by kind and group, as vs-insertions lists them.</summary>
        private Control Automated(AutomatedItem item)
        {
            var panel = new StackPanel { Spacing = 2, Margin = new(12, 6, 0, 2) };
            var title = Colored("Automated PRs", "Base06");
            title.FontWeight = FontWeight.SemiBold;
            panel.Children.Add(title);
            if (item.Status is { } status)
                panel.Children.Add(Colored(status, item.Failed ? "Red" : "Base04"));
            if (item.Result is not { } result)
                return panel;
            if (result.ChecksError is { } checks)
                panel.Children.Add(Colored($"Couldn't load checks for some automated PRs. {checks}", "Red"));
            foreach (var note in result.Notes)
                panel.Children.Add(Colored(note, "Yellow"));
            if (result.Rows.IsEmpty)
                panel.Children.Add(Colored("No open automated PRs.", "Base04"));
            return panel;
        }

        private static Control AutomatedGroupTitle(AutomatedGroupItem item)
        {
            var group = item.Group;
            var source = group.Source is { } branch ? $" · from dotnet/sdk {branch}" : "";
            var title = Colored($"{AutomatedData.Heading(group.Kind)}: {group.Label}{source}", "Base05");
            title.Margin = new(12, 4, 0, 0);
            return title;
        }

        private Control AutomatedPr(AutomatedRowItem item)
        {
            var row = item.Row;
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(Colored($"PR {row.Pr.Repository}#{row.Pr.Number} · open · {row.Checks}", "Base06"));
            text.Children.Add(Colored(row.Pr.Title, "Base04"));
            var side = new StackPanel { Spacing = 4, [Grid.ColumnProperty] = 1 };
            PrActions($"{AutomatedData.Label(row.Kind)} PR {row.Pr.Repository}#{row.Pr.Number}", row.Pr.Target, item.Handoff, text, side);
            return new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 10, Margin = new(12, 2, 0, 2), Children = { text, side } };
        }

        /// <summary>Whether dotnet/dotnet's source manifest has the favorite's current commit, for each branch it flows into.</summary>
        private Control Manifest(ManifestItem item)
        {
            var panel = new StackPanel { Spacing = 2, Margin = new(12, 6, 0, 8) };
            var title = Colored("Source manifest", "Base06");
            title.FontWeight = FontWeight.SemiBold;
            panel.Children.Add(title);
            if (item.Status is { } status)
                panel.Children.Add(Colored(status, item.Failed ? "Red" : "Base04"));
            foreach (var branch in item.Result?.Branches ?? [])
            {
                var text = Colored(branch.Text, branch.State switch
                {
                    ManifestState.Current => "Green",
                    ManifestState.Behind => "Orange",
                    ManifestState.Failed => "Red",
                    _ => "Yellow",
                });
                if (branch.Compare is not { } compare)
                {
                    panel.Children.Add(text);
                    continue;
                }
                var open = new Button { Content = "Compare", Classes = { "ghost" }, FontSize = 12, IsEnabled = _opener is not null, [Grid.ColumnProperty] = 1 };
                AutomationProperties.SetName(open, $"Compare {item.Repository} {branch.Source} with dotnet/dotnet {branch.Branch}");
                open.Click += async (_, _) => await _opener!.OpenInBrowserAsync("github.com", compare, $"comparison of {item.Repository}");
                panel.Children.Add(new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 10, Children = { text, open } });
            }
            return panel;
        }

        /// <summary>What can be done with a pull request a favorite shows, as with any discovered item, and how its handoff went.</summary>
        private void PrActions(string name, GitHubItemTarget target, PrHandoff? handoff, StackPanel text, StackPanel side)
        {
            if (handoff is not null)
                text.Children.Add(Colored(handoff.Text, handoff.Failed ? "Red" : "Base04"));
            if (_opener is { } opener)
            {
                var open = new Button { Content = "Open", Classes = { "ghost" }, FontSize = 12 };
                AutomationProperties.SetName(open, $"Open {name}");
                open.Click += async (_, _) => await opener.OpenAsync(target);
                side.Children.Add(open);
            }
            if (_workspaces is { } workspaces)
            {
                var free = handoff is not { Pending: true };
                var add = new Button { Content = "Add to workspace", IsEnabled = free, Classes = { "ghost" }, FontSize = 12 };
                AutomationProperties.SetName(add, $"Add {name} to a workspace");
                // Listed when clicked, so the choice is among the workspaces there are then. The menu is filled before
                // it's shown, since one filled while opening shows no items.
                add.Click += (_, _) =>
                {
                    var menu = new MenuFlyout();
                    foreach (var (id, workspace) in workspaces.Workspaces)
                    {
                        // A text header, so underscores in the name aren't taken as access keys.
                        var choice = new MenuItem { Header = new TextBlock { Text = workspace } };
                        AutomationProperties.SetName(choice, $"Add to {workspace}");
                        choice.Click += async (_, _) => await HandOffAsync(target, $"Adding to {workspace}...",
                            () => workspaces.AddAsync(id, target));
                        menu.Items.Add(choice);
                    }
                    if (menu.Items.Count == 0)
                        menu.Items.Add(new MenuItem { Header = "No workspaces yet", IsEnabled = false });
                    menu.ShowAt(add);
                };
                side.Children.Add(add);
                var create = new Button { Content = "New workspace", IsEnabled = free, Classes = { "ghost" }, FontSize = 12 };
                AutomationProperties.SetName(create, $"Create a workspace from {name}");
                create.Click += async (_, _) => await HandOffAsync(target, "Creating a workspace...",
                    () => workspaces.CreateWorkspaceAsync(target));
                side.Children.Add(create);
            }
        }

        private Control Row(ListRow item)
        {
            var row = item.Row;
            var text = new StackPanel { Spacing = 2 };
            var title = Colored(row.Title, "Base06");
            title.FontWeight = FontWeight.SemiBold;
            text.Children.Add(title);
            var status = row.Status.ToString().ToLowerInvariant();
            text.Children.Add(Colored($"{row.Product ?? "Unknown product"} · {status} · {ReviewWindow.Ago(_provider._time.GetUtcNow() - row.Created)}", "Base04"));
            var side = new StackPanel { Spacing = 4, [Grid.ColumnProperty] = 1 };
            side.Children.Add(Link($"Open insertion PR {row.Id}", "Open", $"insertion PR {row.Id}",
                new Uri($"{Web}/_git/VS/pullrequest/{row.Id}"), _opener));
            if (item.Details?.Checks is { } checks)
            {
                if (checks.FailingPolicies.Length > 0)
                    text.Children.Add(Colored($"Failing policies: {string.Join(", ", checks.FailingPolicies)}", "Red"));
                foreach (var build in checks.FailingBuilds)
                {
                    text.Children.Add(Colored($"Failing build: {build.Definition} {build.Number}", "Red"));
                    side.Children.Add(Link($"Open build {build.Definition} {build.Number}", "Open build", $"build {build.Id}",
                        new Uri($"{Web}/_build/results?buildId={build.Id}"), _opener));
                }
                if (checks.FailingPolicies.Length == 0 && checks.FailingBuilds.Length == 0)
                    text.Children.Add(Colored(checks.Builds == 0 ? "No failing policies; no builds found." : "No failing policies or builds.", "Base04"));
                text.Children.Add(Colored($"Validation: {checks.Validation}", "Base04"));
            }
            if (item.Details?.Error is { } error)
            {
                text.Children.Add(Colored(item.Details.IsStale ? $"Couldn't refresh checks; showing earlier ones. {error}"
                    : $"Couldn't load checks. {error}", "Red"));
            }
            if (item.Loading)
                text.Children.Add(Colored("Loading checks...", "Base04"));
            else if (item.Details is null)
                text.Children.Add(Colored("Checks not loaded.", "Base04"));
            var verb = item.Details?.Checks is null ? "Load checks" : "Refresh checks";
            var load = new Button { Content = verb, Classes = { "ghost" }, FontSize = 12, IsEnabled = !item.Loading };
            AutomationProperties.SetName(load, $"{verb} for insertion PR {row.Id}");
            load.Click += (_, _) => _ = LoadChecksAsync(row);
            side.Children.Add(load);
            var grid = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 10, Children = { text, side } };
            var border = new Border { Padding = new(12, 10), BorderThickness = new(0, 0, 0, 1), Child = grid };
            border.Bind(Border.BorderBrushProperty, border.GetResourceObservable("Line"));
            return border;
        }
    }

    private static CheckBox Box(string label)
    {
        // A text header, so underscores in a product's name aren't taken as access keys.
        var box = new CheckBox { Content = new TextBlock { Text = label }, Margin = new(0, 0, 12, 0) };
        AutomationProperties.SetName(box, label);
        return box;
    }


    private static Button Link(string name, string content, string label, Uri url, IDiscoveryOpener? opener)
    {
        var button = new Button { Content = content, Classes = { "ghost" }, FontSize = 12, IsEnabled = opener is not null };
        AutomationProperties.SetName(button, name);
        button.Click += async (_, _) => await opener!.OpenInBrowserAsync("dev.azure.com", url, label);
        return button;
    }

    private static SelectableTextBlock Colored(string text, string color)
    {
        var block = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        block.Bind(TextBlock.ForegroundProperty, block.GetResourceObservable(color));
        return block;
    }
}
