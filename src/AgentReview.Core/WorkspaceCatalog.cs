namespace AgentReview.Core;

/// <summary>Item kinds. The numeric values are stored in the catalog database and must not change.</summary>
public enum WorkspaceItemKind
{
    Repository = 0,
    PullRequest = 1,
    Issue = 2,
    Session = 3,
}

public sealed record RepositoryRecord(Guid Id, string? Host = null, string? Owner = null, string? Name = null,
    string? LocalPath = null)
{
    /// <summary>
    /// Other checkouts of the repository, such as worktrees, after <see cref="LocalPath"/>, which reviews run in.
    /// Sessions are listed from every checkout.
    /// </summary>
    public string[] OtherCheckouts { get; init; } = [];

    public IEnumerable<string> Checkouts => LocalPath is null ? [] : [LocalPath, .. OtherCheckouts];

    /// <summary>
    /// GitHub's id for the repository, which survives renames, so a repository that takes over an old name stays a
    /// separate repository. Null until GitHub has been asked.
    /// </summary>
    public long? GitHubId { get; init; }

    public string? Slug => Host is null || Owner is null || Name is null ? null : $"{Host}/{Owner}/{Name}";

    /// <summary>The key review state and cached details are stored under, once GitHub's id is known.</summary>
    public GitHubRepositoryKey? GitHubKey => Host is not null && GitHubId is { } id ? new(Host, id) : null;

    public bool Equals(RepositoryRecord? other) => other is not null && Id == other.Id && Host == other.Host
        && Owner == other.Owner && Name == other.Name && GitHubId == other.GitHubId && LocalPath == other.LocalPath
        && OtherCheckouts.SequenceEqual(other.OtherCheckouts);

    public override int GetHashCode() => HashCode.Combine(Id, Host, Owner, Name, GitHubId, LocalPath, OtherCheckouts.Length);

    /// <summary>Whether both name the same GitHub repository: by id when both know it, and otherwise by name.</summary>
    internal bool Identifies(RepositoryRecord other) =>
        Slug is not null && other.Slug is not null && string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase)
        && (GitHubId is { } id && other.GitHubId is { } otherId ? id == otherId
            : string.Equals(Slug, other.Slug, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether the path is one of the repository's checkouts.</summary>
    public bool HasCheckout(string path)
    {
        var normalized = NormalizePath(path);
        return Checkouts.Any(checkout => WorkspaceStore.PathComparer.Equals(checkout, normalized));
    }

    internal bool HasValidIdentity =>
        Host is null && Owner is null && Name is null && GitHubId is null ||
        Slug is not null && System.Text.Ascii.IsValid(Host) && Uri.CheckHostName(Host) == UriHostNameType.Dns &&
        IsComponent(Owner!) && IsComponent(Name!) && GitHubId is null or > 0;

    internal static string NormalizePath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsComponent(string value) => value.Length > 0 && value is not ("." or "..") &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}

/// <summary>A GitHub repository by its host and GitHub's id for it, which survive renames.</summary>
public readonly record struct GitHubRepositoryKey
{
    public GitHubRepositoryKey(string host, long id)
    {
        ArgumentException.ThrowIfNullOrEmpty(host);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(id);
        Host = host.ToLowerInvariant();
        Id = id;
    }

    public string Host { get; }

    public long Id { get; }
}

public sealed record WorkspaceItem(Guid Id, WorkspaceItemKind Kind, Guid? RepositoryId = null,
    int? Number = null, string? SessionId = null)
{
    public string? Checkout { get; init; }

    internal bool CheckoutMissingFrom(RepositoryRecord repository) =>
        Checkout is { } path && !repository.HasCheckout(path);

    internal string? ResolveCheckout(RepositoryRecord repository) =>
        CheckoutMissingFrom(repository) ? repository.LocalPath : Checkout ?? repository.LocalPath;

    public static WorkspaceItem ForRepository(Guid repository) =>
        new(Guid.NewGuid(), WorkspaceItemKind.Repository, repository);

    public static WorkspaceItem ForPullRequest(Guid repository, int number) =>
        new(Guid.NewGuid(), WorkspaceItemKind.PullRequest, repository, number);

    public static WorkspaceItem ForIssue(Guid repository, int number) =>
        new(Guid.NewGuid(), WorkspaceItemKind.Issue, repository, number);

    public static WorkspaceItem ForSession(string sessionId, Guid? repository = null) =>
        new(Guid.NewGuid(), WorkspaceItemKind.Session, repository, SessionId: sessionId);
}

public sealed record WorkspaceRecord(Guid Id, string Name, WorkspaceItem[] Items)
{
    public bool HideFinishedItems { get; init; }
}

public sealed record WorkspaceCatalog(RepositoryRecord[] Repositories, WorkspaceRecord[] Workspaces)
{
    public static WorkspaceCatalog Empty { get; } = new([], []);

    /// <summary>A copy that shares no arrays with this catalog.</summary>
    public WorkspaceCatalog Copy() => new([.. Repositories],
        [.. Workspaces.Select(workspace => workspace with { Items = [.. workspace.Items] })]);

    public RepositoryRecord? FindRepository(Guid id) => Repositories.FirstOrDefault(repository => repository.Id == id);

    /// <summary>The repository a workspace opens by default: its first repository item with a checkout, else its first.</summary>
    public RepositoryRecord? PrimaryRepository(WorkspaceRecord workspace)
    {
        var repositories = workspace.Items.Where(item => item.Kind == WorkspaceItemKind.Repository)
            .Select(item => FindRepository(item.RepositoryId!.Value)).OfType<RepositoryRecord>().ToArray();
        return repositories.FirstOrDefault(repository => repository.LocalPath is not null) ?? repositories.FirstOrDefault();
    }

    /// <summary>The repository with the path as any of its checkouts.</summary>
    public RepositoryRecord? FindRepositoryByPath(string path) =>
        Repositories.FirstOrDefault(repository => repository.HasCheckout(path));

    public RepositoryRecord? FindRepositoryBySlug(string slug) => Repositories.FirstOrDefault(repository =>
        string.Equals(repository.Slug, slug, StringComparison.OrdinalIgnoreCase));

    public RepositoryRecord? FindRepository(GitHubRepositoryKey key) => Repositories.FirstOrDefault(repository =>
        repository.GitHubId == key.Id && string.Equals(repository.Host, key.Host, StringComparison.OrdinalIgnoreCase));

    /// <summary>The record naming the same GitHub repository, preferring one with its id over one with its name.</summary>
    private RepositoryRecord? FindIdentity(RepositoryRecord repository) =>
        (repository.GitHubKey is { } key ? FindRepository(key) : null)
        ?? Repositories.FirstOrDefault(existing => existing.Identifies(repository));

    /// <summary>
    /// Adds a repository, or returns the existing record with the same checkout or remote identity. Another checkout of
    /// a known remote becomes one of its checkouts. A checkout already known as a different remote, or matching a
    /// separate remote-only record, is a conflict the caller must resolve.
    /// </summary>
    public (WorkspaceCatalog Catalog, RepositoryRecord Repository) AddRepository(RepositoryRecord repository)
    {
        if (repository.LocalPath is { } local)
        {
            repository = repository with { LocalPath = RepositoryRecord.NormalizePath(local) };
        }

        if (repository.LocalPath is null && repository.Slug is null || !repository.HasValidIdentity)
        {
            throw new ArgumentException("A repository needs a local path or a complete host, owner, and name.",
                nameof(repository));
        }

        var byPath = repository.LocalPath is { } path ? FindRepositoryByPath(path) : null;
        var byIdentity = FindIdentity(repository);
        if (byPath is not null && byIdentity is not null && byPath.Id != byIdentity.Id ||
            byPath?.Slug is not null && repository.Slug is not null && !byPath.Identifies(repository))
        {
            throw new InvalidOperationException(
                $"{repository.LocalPath ?? repository.Slug} conflicts with a repository already in the catalog.");
        }

        if ((byPath ?? byIdentity) is { } existing)
        {
            // GitHub's id, and the name it has now, replace a name that was never checked against GitHub.
            var merged = repository.Slug is not null
                && (existing.Slug is null || existing.GitHubId is null && repository.GitHubId is not null)
                ? existing with
                {
                    Host = repository.Host, Owner = repository.Owner, Name = repository.Name, GitHubId = repository.GitHubId,
                }
                : existing;
            merged = repository.LocalPath is not { } added || merged.HasCheckout(added) ? merged
                : merged.LocalPath is null ? merged with { LocalPath = added }
                : merged with { OtherCheckouts = [.. merged.OtherCheckouts, added] };
            return (this with { Repositories = [.. Repositories.Select(r => r.Id == existing.Id ? merged : r)] }, merged);
        }

        return (this with { Repositories = [.. Repositories, repository] }, repository);
    }

    /// <summary>
    /// Forgets one of a repository's checkouts. Forgetting the checkout reviews run in moves them to the next one, or
    /// leaves the repository remote-only.
    /// </summary>
    public WorkspaceCatalog RemoveCheckout(Guid id, string path)
    {
        var repository = FindRepository(id) ?? throw new ArgumentException("The repository isn't in the catalog.", nameof(id));
        var remaining = repository.Checkouts.Where(checkout => !WorkspaceStore.PathComparer.Equals(checkout,
            RepositoryRecord.NormalizePath(path))).ToArray();
        if (remaining.Length == repository.Checkouts.Count())
        {
            throw new ArgumentException("The path isn't a checkout of the repository.", nameof(path));
        }

        if (remaining.Length == 0 && repository.Slug is null)
        {
            throw new InvalidOperationException("A repository without a remote needs a checkout.");
        }

        return ReplaceRepository(repository with { LocalPath = remaining.FirstOrDefault(), OtherCheckouts = [.. remaining.Skip(1)] });
    }

    /// <summary>Makes one of a repository's checkouts the one reviews run in.</summary>
    public WorkspaceCatalog SetPrimaryCheckout(Guid id, string path)
    {
        var repository = FindRepository(id) ?? throw new ArgumentException("The repository isn't in the catalog.", nameof(id));
        var primary = repository.Checkouts.FirstOrDefault(checkout => WorkspaceStore.PathComparer.Equals(checkout,
            RepositoryRecord.NormalizePath(path))) ?? throw new ArgumentException("The path isn't a checkout of the repository.", nameof(path));
        return ReplaceRepository(repository with
        {
            LocalPath = primary,
            OtherCheckouts = [.. repository.Checkouts.Where(checkout => checkout != primary)],
        });
    }

    public WorkspaceCatalog AddWorkspace(WorkspaceRecord workspace) =>
        this with { Workspaces = [.. Workspaces, workspace] };

    /// <summary>Replaces the repository with the same id. The catalog validates the result when it's saved.</summary>
    public WorkspaceCatalog ReplaceRepository(RepositoryRecord repository) =>
        this with { Repositories = [.. Repositories.Select(existing => existing.Id == repository.Id ? repository : existing)] };

    /// <summary>
    /// Removes a repository and the repository, pull request, and issue items that point at it. Sessions stay, since
    /// the repository is only their context.
    /// </summary>
    public WorkspaceCatalog RemoveRepository(Guid id) => new(
        [.. Repositories.Where(repository => repository.Id != id)],
        [.. Workspaces.Select(workspace => workspace with
        {
            Items = [.. workspace.Items
                .Where(item => item.Kind == WorkspaceItemKind.Session || item.RepositoryId != id)
                .Select(item => item.RepositoryId == id ? item with { RepositoryId = null } : item)],
        })]);

    /// <summary>Workspaces with any item that points at the repository.</summary>
    public IEnumerable<WorkspaceRecord> WorkspacesUsing(Guid repository) =>
        Workspaces.Where(workspace => workspace.Items.Any(item => item.RepositoryId == repository));

    public WorkspaceCatalog UpdateWorkspace(Guid id, Func<WorkspaceRecord, WorkspaceRecord> update) =>
        this with { Workspaces = [.. Workspaces.Select(workspace => workspace.Id == id ? update(workspace) : workspace)] };

    public WorkspaceCatalog AddItem(Guid workspace, WorkspaceItem item) => UpdateWorkspace(workspace, record =>
        record.Items.Any(existing => SameTarget(existing, item)) ? record : record with { Items = [.. record.Items, item] });

    public WorkspaceCatalog RemoveItem(Guid workspace, Guid item) => UpdateWorkspace(workspace, record =>
        record with { Items = [.. record.Items.Where(existing => existing.Id != item)] });

    /// <summary>Assigns a registered checkout to one item. Null follows the repository's primary checkout.</summary>
    public WorkspaceCatalog SetItemCheckout(Guid workspace, Guid item, string? checkout)
    {
        var record = Workspaces.FirstOrDefault(existing => existing.Id == workspace)
            ?? throw new ArgumentException("The workspace isn't in the catalog.", nameof(workspace));
        var target = record.Items.FirstOrDefault(existing => existing.Id == item)
            ?? throw new ArgumentException("The item isn't in the workspace.", nameof(item));
        if (target.Kind == WorkspaceItemKind.Session || target.RepositoryId is not { } id || FindRepository(id) is not { } repository)
            throw new InvalidOperationException("This item doesn't have a repository checkout.");

        if (checkout is not null)
        {
            var path = RepositoryRecord.NormalizePath(checkout);
            checkout = repository.Checkouts.FirstOrDefault(candidate => WorkspaceStore.PathComparer.Equals(candidate, path))
                ?? throw new ArgumentException("The path isn't a checkout of the item's repository.", nameof(checkout));
        }

        return UpdateWorkspace(workspace, current => current with
        {
            Items = [.. current.Items.Select(existing => existing.Id == item ? target with { Checkout = checkout } : existing)],
        });
    }

    /// <summary>Moves an item to just before or after another item of the same workspace.</summary>
    public WorkspaceCatalog MoveItem(Guid workspace, Guid item, Guid target, bool after) => UpdateWorkspace(workspace, record =>
    {
        var moving = record.Items.FirstOrDefault(existing => existing.Id == item)
            ?? throw new ArgumentException("The item isn't in the workspace.", nameof(item));
        var rest = record.Items.Where(existing => existing.Id != item).ToList();
        var index = rest.FindIndex(existing => existing.Id == target);
        if (index < 0)
        {
            throw new ArgumentException("The target isn't another item of the workspace.", nameof(target));
        }

        rest.Insert(after ? index + 1 : index, moving);
        return record with { Items = [.. rest] };
    });

    public WorkspaceCatalog MoveWorkspace(Guid workspace, Guid target, bool after)
    {
        var moving = Workspaces.FirstOrDefault(existing => existing.Id == workspace)
            ?? throw new ArgumentException("The workspace isn't in the catalog.", nameof(workspace));
        var rest = Workspaces.Where(existing => existing.Id != workspace).ToList();
        var index = rest.FindIndex(existing => existing.Id == target);
        if (index < 0)
        {
            throw new ArgumentException("The target isn't another workspace.", nameof(target));
        }

        rest.Insert(after ? index + 1 : index, moving);
        return this with { Workspaces = [.. rest] };
    }

    public WorkspaceCatalog RemoveWorkspace(Guid id) =>
        this with { Workspaces = [.. Workspaces.Where(workspace => workspace.Id != id)] };

    public IEnumerable<WorkspaceRecord> WorkspacesContaining(WorkspaceItemKind kind, Guid? repository,
        int? number = null, string? session = null) =>
        Workspaces.Where(workspace => workspace.Items.Any(item => SameTarget(item,
            new WorkspaceItem(Guid.Empty, kind, repository, number, session))));

    /// <summary>Sessions are identified by session ID alone; their repository is context, not identity.</summary>
    internal static bool SameTarget(WorkspaceItem left, WorkspaceItem right) =>
        left.Kind == right.Kind && (left.Kind == WorkspaceItemKind.Session
            ? string.Equals(left.SessionId, right.SessionId, StringComparison.Ordinal)
            : left.RepositoryId == right.RepositoryId && left.Number == right.Number);

    internal void Validate()
    {
        if (Repositories is null || Workspaces is null ||
            Repositories.Any(repository => repository is null) || Workspaces.Any(workspace => workspace is null))
        {
            throw Invalid("missing entries");
        }

        var ids = new HashSet<Guid>();
        foreach (var repository in Repositories)
        {
            if (repository.Id == Guid.Empty || !ids.Add(repository.Id))
            {
                throw Invalid("duplicate repository id");
            }

            if (repository.LocalPath is null && repository.Slug is null || !repository.HasValidIdentity ||
                repository.OtherCheckouts is null || repository.LocalPath is null && repository.OtherCheckouts.Length > 0 ||
                repository.Checkouts.Any(path => path is null || HasNul(path) || !Path.IsPathFullyQualified(path) ||
                    path != RepositoryRecord.NormalizePath(path)))
            {
                throw Invalid("repository needs a full local path or a valid host, owner, and name");
            }
        }

        // Names needn't be unique, since a repository can take over the name another one had before a rename.
        var checkouts = Repositories.SelectMany(r => r.Checkouts).ToArray();
        var keys = Repositories.Select(r => r.GitHubKey).OfType<GitHubRepositoryKey>().ToArray();
        if (checkouts.Distinct(WorkspaceStore.PathComparer).Count() != checkouts.Length
            || keys.Distinct().Count() != keys.Length)
        {
            throw Invalid("duplicate repository");
        }

        var workspaceIds = new HashSet<Guid>();
        var itemIds = new HashSet<Guid>();
        foreach (var workspace in Workspaces)
        {
            if (workspace.Id == Guid.Empty || !workspaceIds.Add(workspace.Id) || string.IsNullOrWhiteSpace(workspace.Name) ||
                HasNul(workspace.Name) || workspace.Items is null || workspace.Items.Any(item => item is null))
            {
                throw Invalid("invalid workspace");
            }

            foreach (var item in workspace.Items)
            {
                var repositoryKnown = item.RepositoryId is { } repository && ids.Contains(repository);
                var valid = item.Kind switch
                {
                    WorkspaceItemKind.Repository => repositoryKnown && item.Number is null && item.SessionId is null,
                    WorkspaceItemKind.PullRequest or WorkspaceItemKind.Issue =>
                        repositoryKnown && item.Number > 0 && item.SessionId is null,
                    WorkspaceItemKind.Session => !string.IsNullOrWhiteSpace(item.SessionId) && !HasNul(item.SessionId) &&
                        item.Number is null && (item.RepositoryId is null || repositoryKnown),
                    _ => false,
                };
                // Item ids are unique across the catalog, so copying an item to another workspace needs a new id.
                // A forgotten checkout remains on the item so opening it can explain the fallback.
                if (!valid || item.Id == Guid.Empty || !itemIds.Add(item.Id) ||
                    item.Checkout is { } checkout && (item.Kind == WorkspaceItemKind.Session || HasNul(checkout)
                        || !Path.IsPathFullyQualified(checkout) || checkout != RepositoryRecord.NormalizePath(checkout)))
                {
                    throw Invalid($"invalid {item.Kind} item in {workspace.Name}");
                }
            }

            if (workspace.Items.DistinctBy(item => item.Kind == WorkspaceItemKind.Session
                    ? (item.Kind, null, null, item.SessionId)
                    : (item.Kind, item.RepositoryId, item.Number, (string?)null)).Count() != workspace.Items.Length)
            {
                throw Invalid($"duplicate item in {workspace.Name}");
            }
        }
    }

    // SQLite's text binding stops at an embedded NUL, so such strings can't round-trip.
    private static bool HasNul(string? value) => value?.Contains('\0') == true;

    private static InvalidDataException Invalid(string reason) => new($"Invalid workspace catalog: {reason}.");
}
