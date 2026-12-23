namespace AgentReview.Core;

/// <summary>Item kinds. The numeric values are stored in the catalog database and must not change.</summary>
public enum WorkspaceItemKind
{
    Repository = 0,
    PullRequest = 1,
    Issue = 2,
    Session = 3,
}

public sealed record RepositoryRecord(string Id, string? Owner = null, string? Name = null,
    string? LocalPath = null)
{
    public static RepositoryRecord Local(string path) => new($"local/{Guid.NewGuid():N}", LocalPath: path);

    public string? Host => Id.StartsWith("local/", StringComparison.Ordinal) ? null : Id.Split('/')[0];

    /// <summary>
    /// Other checkouts of the repository, such as worktrees, after <see cref="LocalPath"/>, which reviews run in.
    /// Sessions are listed from every checkout.
    /// </summary>
    public string[] OtherCheckouts { get; init; } = [];

    public IEnumerable<string> Checkouts => LocalPath is null ? [] : [LocalPath, .. OtherCheckouts];

    public string? Slug => Host is null || Owner is null || Name is null ? null : $"{Host}/{Owner}/{Name}";

    public bool Equals(RepositoryRecord? other) => other is not null && Id == other.Id && Host == other.Host
        && Owner == other.Owner && Name == other.Name && LocalPath == other.LocalPath
        && OtherCheckouts.SequenceEqual(other.OtherCheckouts);

    public override int GetHashCode() => HashCode.Combine(Id, Host, Owner, Name, LocalPath, OtherCheckouts.Length);

    /// <summary>Whether the path is one of the repository's checkouts.</summary>
    public bool HasCheckout(string path)
    {
        var normalized = NormalizePath(path);
        return Checkouts.Any(checkout => WorkspaceStore.PathComparer.Equals(checkout, normalized));
    }

    internal bool HasValidIdentity => Id.Split('/') switch
    {
        ["local", var id] => Guid.TryParseExact(id, "N", out _) && Owner is null && Name is null,
        [var host, var id] => GitHubRepository.IsHost(host) && host == host.ToLowerInvariant()
            && long.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                out var number) && number > 0 && id[0] != '0'
            && Owner is not null && Name is not null && IsComponent(Owner) && IsComponent(Name),
        _ => false,
    };

    internal static string NormalizePath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal static bool IsComponent(string value) => value.Length > 0 && value is not ("." or "..") &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}

public sealed record WorkspaceItem(Guid Id, WorkspaceItemKind Kind, string? RepositoryId = null,
    int? Number = null, string? SessionId = null)
{
    public string? Checkout { get; init; }

    internal bool CheckoutMissingFrom(RepositoryRecord repository) =>
        Checkout is { } path && !repository.HasCheckout(path);

    internal string? ResolveCheckout(RepositoryRecord repository) =>
        CheckoutMissingFrom(repository) ? repository.LocalPath : Checkout ?? repository.LocalPath;

    public static WorkspaceItem ForRepository(string repository) =>
        new(Guid.NewGuid(), WorkspaceItemKind.Repository, repository);

    public static WorkspaceItem ForPullRequest(string repository, int number) =>
        new(Guid.NewGuid(), WorkspaceItemKind.PullRequest, repository, number);

    public static WorkspaceItem ForIssue(string repository, int number) =>
        new(Guid.NewGuid(), WorkspaceItemKind.Issue, repository, number);

    public static WorkspaceItem ForSession(string sessionId, string? repository = null) =>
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

    public RepositoryRecord? FindRepository(string id) => Repositories.FirstOrDefault(repository => repository.Id == id);

    /// <summary>The repository a workspace opens by default: its first repository item with a checkout, else its first.</summary>
    public RepositoryRecord? PrimaryRepository(WorkspaceRecord workspace)
    {
        var repositories = workspace.Items.Where(item => item.Kind == WorkspaceItemKind.Repository)
            .Select(item => FindRepository(item.RepositoryId!)).OfType<RepositoryRecord>().ToArray();
        return repositories.FirstOrDefault(repository => repository.LocalPath is not null) ?? repositories.FirstOrDefault();
    }

    /// <summary>The repository with the path as any of its checkouts.</summary>
    public RepositoryRecord? FindRepositoryByPath(string path) =>
        Repositories.FirstOrDefault(repository => repository.HasCheckout(path));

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
        var byId = FindRepository(repository.Id);
        if (byPath is { Host: null } localOnly && repository.Host is not null)
        {
            return IdentifyLocalRepository(localOnly, repository, byId);
        }

        if (byPath is not null && byPath.Id != repository.Id
            && (byPath.Host is not null || repository.Host is not null))
        {
            throw new InvalidOperationException(
                $"{repository.LocalPath ?? repository.Slug} conflicts with a repository already in the catalog.");
        }

        if ((byPath ?? byId) is { } existing)
        {
            // The existing record keeps its name: a name read for the add may be older than the one it has.
            var merged = existing;
            merged = repository.LocalPath is not { } added || merged.HasCheckout(added) ? merged
                : merged.LocalPath is null ? merged with { LocalPath = added }
                : merged with { OtherCheckouts = [.. merged.OtherCheckouts, added] };
            return (this with { Repositories = [.. Repositories.Select(r => r.Id == existing.Id ? merged : r)] }, merged);
        }

        return (this with { Repositories = [.. Repositories, repository] }, repository);
    }

    /// <summary>
    /// Moves a local-only repository, its checkouts and the workspace items pointing at it to the GitHub repository its
    /// checkout now has as a remote, joining that repository's record if the catalog already has one.
    /// </summary>
    public (WorkspaceCatalog Catalog, RepositoryRecord Repository) IdentifyLocalRepository(
        RepositoryRecord local, RepositoryRecord remote, RepositoryRecord? existing = null)
    {
        existing ??= FindRepository(remote.Id);
        // An existing record keeps its name: the one read for the checkout may be older than the one it has.
        var merged = existing ?? remote with { LocalPath = null, OtherCheckouts = [] };
        foreach (var checkout in local.Checkouts.Where(checkout => !merged.HasCheckout(checkout)))
        {
            merged = merged.LocalPath is null ? merged with { LocalPath = checkout }
                : merged with { OtherCheckouts = [.. merged.OtherCheckouts, checkout] };
        }

        var repositories = Repositories.Where(repository => repository.Id != merged.Id)
            .Select(repository => repository.Id == local.Id ? merged : repository);
        var workspaces = Workspaces.Select(workspace =>
        {
            var items = new List<WorkspaceItem>();
            foreach (var item in workspace.Items.Select(item => item.RepositoryId == local.Id ? item with { RepositoryId = merged.Id } : item))
            {
                if (item.Kind == WorkspaceItemKind.Session || !items.Any(other => SameTarget(other, item)))
                    items.Add(item);
            }

            return workspace with { Items = [.. items] };
        });
        return (new([.. repositories], [.. workspaces]), merged);
    }

    /// <summary>
    /// Forgets one of a repository's checkouts. Forgetting the checkout reviews run in moves them to the next one, or
    /// leaves the repository remote-only.
    /// </summary>
    public WorkspaceCatalog RemoveCheckout(string id, string path)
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
    public WorkspaceCatalog SetPrimaryCheckout(string id, string path)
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
    public WorkspaceCatalog RemoveRepository(string id) => new(
        [.. Repositories.Where(repository => repository.Id != id)],
        [.. Workspaces.Select(workspace => workspace with
        {
            Items = [.. workspace.Items
                .Where(item => item.Kind == WorkspaceItemKind.Session || item.RepositoryId != id)
                .Select(item => item.RepositoryId == id ? item with { RepositoryId = null } : item)],
        })]);

    /// <summary>Workspaces with any item that points at the repository.</summary>
    public IEnumerable<WorkspaceRecord> WorkspacesUsing(string repository) =>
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

    public IEnumerable<WorkspaceRecord> WorkspacesContaining(WorkspaceItemKind kind, string? repository,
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

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var repository in Repositories)
        {
            if (string.IsNullOrEmpty(repository.Id) || !ids.Add(repository.Id))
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

        var checkouts = Repositories.SelectMany(r => r.Checkouts).ToArray();
        if (checkouts.Distinct(WorkspaceStore.PathComparer).Count() != checkouts.Length)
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
