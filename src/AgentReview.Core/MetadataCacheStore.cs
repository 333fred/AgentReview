using SQLitePCL;

namespace AgentReview.Core;

/// <summary>A repository's open pull requests and issues as last listed, for showing before a fresh listing arrives.</summary>
public sealed record CachedReview(ReviewWorkspace Workspace, DateTimeOffset FetchedAt);

/// <summary>
/// Caches each listed repository's open pull requests and issues in a disposable SQLite database, so a workspace can
/// show its lists at startup while they refresh. A checkout is cached by its path, with the remote it was listed from,
/// and a repository without one by its GitHub identity. Pinned pull requests and issues that aren't listed, such as
/// closed ones, are cached individually by repository and number. Deleting the file only costs the next startup its
/// head start.
/// </summary>
public sealed class MetadataCacheStore : IDisposable
{
    private const int SchemaVersion = 4;

    private const string Schema = """
        CREATE TABLE sources (
            id INTEGER PRIMARY KEY,
            key TEXT NOT NULL UNIQUE,
            directory TEXT NOT NULL,
            remote TEXT NOT NULL,
            repository TEXT NOT NULL,
            has_checkout INTEGER NOT NULL,
            fetched_at INTEGER NOT NULL
        );

        CREATE TABLE items (
            source INTEGER NOT NULL REFERENCES sources (id) ON DELETE CASCADE,
            kind INTEGER NOT NULL CHECK (kind IN (1, 2)),
            position INTEGER NOT NULL,
            number INTEGER NOT NULL CHECK (number > 0),
            title TEXT NOT NULL,
            author TEXT NOT NULL,
            is_draft INTEGER NOT NULL,
            labels TEXT,
            head_branch TEXT,
            head_owner TEXT,
            head_commit TEXT,
            PRIMARY KEY (source, kind, position)
        ) WITHOUT ROWID;

        CREATE TABLE details (
            repository TEXT NOT NULL,
            kind INTEGER NOT NULL CHECK (kind IN (1, 2)),
            number INTEGER NOT NULL CHECK (number > 0),
            title TEXT NOT NULL,
            author TEXT NOT NULL,
            is_draft INTEGER NOT NULL,
            labels TEXT,
            state TEXT,
            head_branch TEXT,
            head_owner TEXT,
            head_commit TEXT,
            PRIMARY KEY (repository, kind, number)
        ) WITHOUT ROWID;
        PRAGMA user_version = 4;
        """;

    // Label names are free text; the unit separator can't be typed into one.
    private const char LabelSeparator = '\u001f';

    private readonly Lock _gate = new();
    private readonly SqliteDatabase _database;
    private readonly Func<string, FileAttributes> _getAttributes;
    private bool _hasSchema;
    private bool _disposed;
    internal Action? BeforeReadForTesting { get; set; }

    public MetadataCacheStore(string filePath) : this(filePath, File.GetAttributes)
    {
    }

    internal MetadataCacheStore(string filePath, Func<string, FileAttributes> getAttributes)
    {
        _database = new(Path.GetFullPath(filePath), "metadata cache");
        _getAttributes = getAttributes;
    }

    public string FilePath => _database.FilePath;

    public static MetadataCacheStore CreateDefault() =>
        new(Path.Combine(WorkspaceCatalogStore.DefaultDirectory, "cache.db"));

    /// <summary>The cached listing of a checkout, or of a repository without one.</summary>
    public CachedReview? Load(string? checkout, string? repository)
    {
        var key = Key(checkout, repository);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_database.IsOpen && !StorageExists() || !EnsureSchema(create: false))
            {
                return null;
            }

            BeforeReadForTesting?.Invoke();
            var db = _database;
            _database.Exec("BEGIN");
            try
            {
                long? source = null;
                ReviewWorkspace? workspace = null;
                var fetchedAt = DateTimeOffset.MinValue;
                db.Query("SELECT id, directory, remote, repository, has_checkout, fetched_at FROM sources WHERE key = ?1",
                    statement =>
                    {
                        source = raw.sqlite3_column_int64(statement, 0);
                        workspace = new(db.ReadText(statement, 1)!, db.ReadText(statement, 2)!, db.ReadText(statement, 3)!,
                            [], [], raw.sqlite3_column_int(statement, 4) != 0);
                        fetchedAt = DateTimeOffset.FromUnixTimeMilliseconds(raw.sqlite3_column_int64(statement, 5));
                    }, key);
                if (source is null)
                {
                    return null;
                }

                var requests = new List<PullRequest>();
                var issues = new List<Issue>();
                var repositoryName = workspace!.Repository;
                db.Query("""
                    SELECT kind, number, title, author, is_draft, labels, head_branch, head_owner, head_commit
                    FROM items WHERE source = ?1
                    ORDER BY kind, position
                    """, statement =>
                {
                    var number = (int)raw.sqlite3_column_int64(statement, 1);
                    var title = db.ReadText(statement, 2)!;
                    var author = db.ReadText(statement, 3)!;
                    if (raw.sqlite3_column_int(statement, 0) == (int)WorkspaceItemKind.PullRequest)
                    {
                        requests.Add(new(number, title, author, raw.sqlite3_column_int(statement, 4) != 0)
                        {
                            Repository = repositoryName,
                            HeadBranch = db.ReadText(statement, 6),
                            HeadOwner = db.ReadText(statement, 7),
                            HeadCommit = db.ReadText(statement, 8),
                        });
                    }
                    else
                    {
                        issues.Add(new(number, title, author,
                            db.ReadText(statement, 5) is { Length: > 0 } labels ? labels.Split(LabelSeparator) : [])
                        {
                            Repository = repositoryName,
                        });
                    }
                }, source.Value);
                return new(workspace with { PullRequests = requests, Issues = issues }, fetchedAt);
            }
            finally
            {
                _database.Exec("COMMIT");
            }
        }
    }

    /// <summary>Replaces the cached listing of a checkout, or of a repository without one.</summary>
    public void Save(string? checkout, ReviewWorkspace workspace, DateTimeOffset fetchedAt)
    {
        var key = Key(checkout, checkout is null ? workspace.Repository : null);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            _database.Connect(create: true);
            _database.Exec("BEGIN IMMEDIATE");
            try
            {
                EnsureSchema(create: true);
                _database.Run("DELETE FROM sources WHERE key = ?1", key);
                _database.Run("""
                    INSERT INTO sources (key, directory, remote, repository, has_checkout, fetched_at)
                    VALUES (?1, ?2, ?3, ?4, ?5, ?6)
                    """, key, workspace.Directory, workspace.Remote, workspace.Repository, workspace.HasCheckout ? 1 : 0,
                    fetchedAt.ToUnixTimeMilliseconds());
                const string insert = """
                    INSERT INTO items (source, kind, position, number, title, author, is_draft, labels, head_branch, head_owner, head_commit)
                    VALUES ((SELECT id FROM sources WHERE key = ?1), ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11)
                    """;
                for (var index = 0; index < workspace.PullRequests.Count; index++)
                {
                    var request = workspace.PullRequests[index];
                    _database.Run(insert, key, (int)WorkspaceItemKind.PullRequest, index, request.Number, request.Title,
                        request.Author, request.IsDraft ? 1 : 0, null, request.HeadBranch, request.HeadOwner, request.HeadCommit);
                }

                for (var index = 0; index < workspace.Issues.Count; index++)
                {
                    var issue = workspace.Issues[index];
                    _database.Run(insert, key, (int)WorkspaceItemKind.Issue, index, issue.Number, issue.Title, issue.Author,
                        0, string.Join(LabelSeparator, issue.Labels), null, null, null);
                }

                _database.Exec("COMMIT");
            }
            catch
            {
                // A rolled-back write also undoes a schema it created.
                _hasSchema = false;
                _database.Rollback();
                throw;
            }
        }
    }

    /// <summary>The cached details of a repository's pull requests among <paramref name="numbers"/>.</summary>
    public Dictionary<int, PullRequest> LoadPullRequestDetails(string repository, IEnumerable<int> numbers) =>
        LoadDetails(repository, WorkspaceItemKind.PullRequest, numbers, (statement, number) =>
            new PullRequest(number, _database.ReadText(statement, 0)!, _database.ReadText(statement, 1)!,
                raw.sqlite3_column_int(statement, 2) != 0, _database.ReadText(statement, 4))
            {
                Repository = repository,
                HeadBranch = _database.ReadText(statement, 5),
                HeadOwner = _database.ReadText(statement, 6),
                HeadCommit = _database.ReadText(statement, 7),
            });

    /// <summary>The cached details of a repository's issues among <paramref name="numbers"/>.</summary>
    public Dictionary<int, Issue> LoadIssueDetails(string repository, IEnumerable<int> numbers) =>
        LoadDetails(repository, WorkspaceItemKind.Issue, numbers, (statement, number) =>
            new Issue(number, _database.ReadText(statement, 0)!, _database.ReadText(statement, 1)!,
                _database.ReadText(statement, 3) is { Length: > 0 } labels ? labels.Split(LabelSeparator) : [],
                _database.ReadText(statement, 4))
            {
                Repository = repository,
            });

    /// <summary>Records the newest known heads of a repository's pull requests in every cached listing and detail.</summary>
    public void SetLatestHeads(string repository, IReadOnlyCollection<(int Number, string Head)> heads)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!(_database.IsOpen || StorageExists()) || !EnsureSchema(create: false))
                return;

            _database.Exec("BEGIN IMMEDIATE");
            try
            {
                foreach (var (number, head) in heads)
                {
                    _database.Run("""
                        UPDATE items SET head_commit = ?1
                        WHERE source IN (SELECT id FROM sources WHERE repository = ?2 COLLATE NOCASE)
                          AND kind = ?3 AND number = ?4 AND head_commit IS NOT NULL
                        """, head, repository, (int)WorkspaceItemKind.PullRequest, number);
                    _database.Run("""
                        UPDATE details SET head_commit = ?1
                        WHERE repository = ?2 AND kind = ?3 AND number = ?4 AND head_commit IS NOT NULL
                        """, head, repository.ToLowerInvariant(), (int)WorkspaceItemKind.PullRequest, number);
                }

                _database.Exec("COMMIT");
            }
            catch
            {
                _hasSchema = false;
                _database.Rollback();
                throw;
            }
        }
    }
    /// <summary>Replaces the cached details of individual pull requests and issues of a repository.</summary>
    public void SaveDetails(string repository, IEnumerable<PullRequest> requests, IEnumerable<Issue> issues)
    {
        var key = repository.ToLowerInvariant();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            _database.Connect(create: true);
            _database.Exec("BEGIN IMMEDIATE");
            try
            {
                EnsureSchema(create: true);
                const string upsert = """
                    INSERT OR REPLACE INTO details (repository, kind, number, title, author, is_draft, labels, state,
                        head_branch, head_owner, head_commit)
                    VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11)
                    """;
                foreach (var request in requests)
                {
                    _database.Run(upsert, key, (int)WorkspaceItemKind.PullRequest, request.Number, request.Title,
                        request.Author, request.IsDraft ? 1 : 0, null, request.State, request.HeadBranch, request.HeadOwner, request.HeadCommit);
                }

                foreach (var issue in issues)
                {
                    _database.Run(upsert, key, (int)WorkspaceItemKind.Issue, issue.Number, issue.Title, issue.Author, 0,
                        string.Join(LabelSeparator, issue.Labels), issue.State, null, null, null);
                }

                _database.Exec("COMMIT");
            }
            catch
            {
                _hasSchema = false;
                _database.Rollback();
                throw;
            }
        }
    }

    /// <summary>Keeps listings for cataloged checkouts and repositories, and details for items pinned in any workspace.</summary>
    public void Prune(Func<WorkspaceCatalog> loadCatalog)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_database.IsOpen && !StorageExists() || !EnsureSchema(create: false))
            {
                return;
            }

            _database.Exec("BEGIN IMMEDIATE");
            try
            {
                // Read the catalog after reserving the cache writer slot, so a newer cache write can't outrun it.
                var catalog = loadCatalog();
                var checkouts = catalog.Repositories
                    .SelectMany(repository => repository.Checkouts.Select(path => (Key: Key(path, null), repository.Id)))
                    .ToDictionary(checkout => checkout.Key, checkout => checkout.Id, WorkspaceStore.PathComparer);
                var repositories = catalog.Repositories.Where(repository => repository.Slug is not null)
                    .ToDictionary(repository => repository.Id, repository => repository.Slug!.ToLowerInvariant());
                var listings = repositories.Values.Select(repository => Key(null, repository)).ToHashSet(StringComparer.Ordinal);
                var checkoutRemotes = new Dictionary<Guid, HashSet<string>>();
                var staleListings = new List<long>();
                _database.Query("SELECT id, key, repository FROM sources", statement =>
                {
                    var key = _database.ReadText(statement, 1)!;
                    if (checkouts.TryGetValue(key, out var id))
                    {
                        if (!checkoutRemotes.TryGetValue(id, out var remotes))
                        {
                            checkoutRemotes.Add(id, remotes = new(StringComparer.Ordinal));
                        }
                        remotes.Add(_database.ReadText(statement, 2)!.ToLowerInvariant());
                    }
                    else if (!listings.Contains(key))
                    {
                        staleListings.Add(raw.sqlite3_column_int64(statement, 0));
                    }
                });

                var pinned = new HashSet<(string Repository, int Kind, long Number)>();
                foreach (var item in catalog.Workspaces.SelectMany(workspace => workspace.Items))
                {
                    if (item.Kind is not (WorkspaceItemKind.PullRequest or WorkspaceItemKind.Issue) ||
                        item.RepositoryId is not { } id || item.Number is not { } number)
                    {
                        continue;
                    }

                    if (repositories.TryGetValue(id, out var repository))
                    {
                        pinned.Add((repository, (int)item.Kind, number));
                    }

                    // Details are saved under the checkout's listed remote, which can differ from its catalog
                    // identity or be its only one.
                    if (checkoutRemotes.TryGetValue(id, out var remotes))
                    {
                        foreach (var remote in remotes)
                        {
                            pinned.Add((remote, (int)item.Kind, number));
                        }
                    }
                }

                foreach (var id in staleListings)
                {
                    _database.Run("DELETE FROM sources WHERE id = ?1", id);
                }

                var staleDetails = new List<(string Repository, int Kind, long Number)>();
                _database.Query("SELECT repository, kind, number FROM details", statement =>
                {
                    var repository = _database.ReadText(statement, 0)!;
                    var kind = raw.sqlite3_column_int(statement, 1);
                    var number = raw.sqlite3_column_int64(statement, 2);
                    if (!pinned.Contains((repository, kind, number)))
                    {
                        staleDetails.Add((repository, kind, number));
                    }
                });
                foreach (var (repository, kind, number) in staleDetails)
                {
                    _database.Run("DELETE FROM details WHERE repository = ?1 AND kind = ?2 AND number = ?3",
                        repository, kind, number);
                }

                _database.Exec("COMMIT");
            }
            catch
            {
                _database.Rollback();
                throw;
            }
        }
    }

    private Dictionary<int, T> LoadDetails<T>(string repository, WorkspaceItemKind kind, IEnumerable<int> numbers,
        Func<sqlite3_stmt, int, T> read)
    {
        var found = new Dictionary<int, T>();
        var key = repository.ToLowerInvariant();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_database.IsOpen && !StorageExists() || !EnsureSchema(create: false))
            {
                return found;
            }

            BeforeReadForTesting?.Invoke();
            _database.Exec("BEGIN");
            try
            {
                foreach (var number in numbers)
                {
                    _database.Query("""
                        SELECT title, author, is_draft, labels, state, head_branch, head_owner, head_commit FROM details
                        WHERE repository = ?1 AND kind = ?2 AND number = ?3
                        """, statement => found[number] = read(statement, number), key, (int)kind, number);
                }
            }
            finally
            {
                _database.Exec("COMMIT");
            }
        }

        return found;
    }

    /// <summary>Drops the cached listings of a checkout and of its repository, if any.</summary>
    public void Forget(string? checkout, string? repository)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!StorageExists() || !EnsureSchema(create: false))
            {
                return;
            }

            if (checkout is not null)
            {
                _database.Run("DELETE FROM sources WHERE key = ?1", Key(checkout, null));
            }

            if (repository is not null)
            {
                _database.Run("DELETE FROM sources WHERE key = ?1", Key(null, repository));
                _database.Run("DELETE FROM details WHERE repository = ?1", repository.ToLowerInvariant());
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _database.Dispose();
        }
    }

    /// <summary>
    /// Whether the cache has this build's schema. Saving creates it, replacing another version's cache, since the cache
    /// only holds what a fresh listing restores.
    /// </summary>
    private bool EnsureSchema(bool create)
    {
        if (_hasSchema)
        {
            return true;
        }

        _database.Connect(create: false);
        var version = _database.Scalar("PRAGMA user_version");
        if (version != SchemaVersion)
        {
            if (!create)
            {
                return false;
            }

            _database.Exec("DROP TABLE IF EXISTS details; DROP TABLE IF EXISTS items; DROP TABLE IF EXISTS sources;");
            _database.Exec(Schema);
        }

        return _hasSchema = true;
    }

    private bool StorageExists()
    {
        try
        {
            _ = _getAttributes(FilePath);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static string Key(string? checkout, string? repository) =>
        checkout is not null ? "path:" + RepositoryRecord.NormalizePath(checkout)
        : repository is not null ? "repo:" + repository.ToLowerInvariant()
        : throw new ArgumentException("A cached listing needs a checkout or a repository.");
}
