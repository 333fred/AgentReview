using SQLitePCL;

namespace AgentReview.Core;

/// <summary>What the user has seen of a pull request: the head of their last visit and the files they marked viewed.</summary>
/// <param name="ViewedFiles">Viewed paths, each with the fingerprint of the change the user viewed.</param>
public sealed record PullRequestReviewState(string? SeenHead, IReadOnlyDictionary<string, string> ViewedFiles)
{
    /// <summary>The worktree the pull request was last reviewed in, which is machine-local.</summary>
    public string? Checkout { get; init; }

    public static PullRequestReviewState Empty { get; } = new(null, new Dictionary<string, string>());
}

/// <summary>
/// Persists per-pull-request review state in its own SQLite database, keyed by the pull request's GitHub identity so
/// it outlives the catalog's repository records. Each change is a targeted upsert or delete, and the last writer wins.
/// </summary>
public sealed class ReviewStateStore(string filePath) : IDisposable
{
    private const int SchemaVersion = 2;

    private const string Schema = """
        CREATE TABLE pull_requests (
            id INTEGER PRIMARY KEY,
            repository TEXT NOT NULL,
            number INTEGER NOT NULL CHECK (number > 0),
            seen_head TEXT,
            checkout TEXT,
            UNIQUE (repository, number)
        );

        CREATE TABLE viewed_files (
            pull_request INTEGER NOT NULL REFERENCES pull_requests (id) ON DELETE CASCADE,
            path TEXT NOT NULL,
            fingerprint TEXT NOT NULL,
            PRIMARY KEY (pull_request, path)
        ) WITHOUT ROWID;
        PRAGMA user_version = 2;
        """;

    private const string Upgrade1 = """
        ALTER TABLE pull_requests ADD COLUMN checkout TEXT;
        PRAGMA user_version = 2;
        """;

    private readonly Lock _gate = new();
    private readonly SqliteDatabase _database = new(Path.GetFullPath(filePath), "review state");
    private bool _hasSchema;
    private bool _disposed;
    internal Action? BeforeLoadForTesting { get; set; }

    public string FilePath => _database.FilePath;

    public static ReviewStateStore CreateDefault() =>
        new(Path.Combine(WorkspaceCatalogStore.DefaultDirectory, "review-state.db"));

    /// <param name="repository">The pull request's repository as host/owner/name.</param>
    public PullRequestReviewState Load(string repository, int number)
    {
        var key = Key(repository, number);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_database.IsOpen && !File.Exists(FilePath) || !EnsureSchema(create: false))
            {
                return PullRequestReviewState.Empty;
            }

            BeforeLoadForTesting?.Invoke();
            string? head = null;
            string? checkout = null;
            var viewed = new Dictionary<string, string>(StringComparer.Ordinal);
            var db = _database;
            db.Query("""
                SELECT p.seen_head, p.checkout, v.path, v.fingerprint FROM pull_requests p
                LEFT JOIN viewed_files v ON v.pull_request = p.id
                WHERE p.repository = ?1 AND p.number = ?2
                """, statement =>
            {
                head = db.ReadText(statement, 0);
                checkout = db.ReadText(statement, 1);
                if (db.ReadText(statement, 2) is { } path)
                {
                    viewed[path] = db.ReadText(statement, 3)!;
                }
            }, key, number);
            return new(head, viewed) { Checkout = checkout };
        }
    }

    /// <summary>Reads the visit heads without loading any per-file review state.</summary>
    public Dictionary<(string Repository, int Number), string> LoadSeenHeads()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var heads = new Dictionary<(string Repository, int Number), string>();
            if ((_database.IsOpen || File.Exists(FilePath)) && EnsureSchema(create: false))
            {
                _database.Query("SELECT repository, number, seen_head FROM pull_requests WHERE seen_head IS NOT NULL",
                    statement => heads.Add((_database.ReadText(statement, 0)!, raw.sqlite3_column_int(statement, 1)),
                        _database.ReadText(statement, 2)!));
            }

            return heads;
        }
    }

    public void SetSeenHead(string repository, int number, string head)
    {
        ArgumentException.ThrowIfNullOrEmpty(head);
        var key = Key(repository, number);
        Change(() => _database.Run("""
            INSERT INTO pull_requests (repository, number, seen_head) VALUES (?1, ?2, ?3)
            ON CONFLICT (repository, number) DO UPDATE SET seen_head = excluded.seen_head
            """, key, number, head));
    }

    /// <summary>Remembers the worktree the pull request is reviewed in, or forgets it when null.</summary>
    public void SetCheckout(string repository, int number, string? checkout)
    {
        var key = Key(repository, number);
        Change(() => _database.Run("""
            INSERT INTO pull_requests (repository, number, checkout) VALUES (?1, ?2, ?3)
            ON CONFLICT (repository, number) DO UPDATE SET checkout = excluded.checkout
            """, key, number, checkout));
    }

    /// <summary>Marks files viewed at the given fingerprints, or clears them where the fingerprint is null.</summary>
    public void SetViewed(string repository, int number, IEnumerable<(string Path, string? Fingerprint)> files)
    {
        var key = Key(repository, number);
        var changes = files.ToArray();
        if (changes.Any(change => string.IsNullOrEmpty(change.Path) || change.Path.Contains('\0')
            || change.Fingerprint?.Length == 0))
        {
            throw new ArgumentException("Viewed files need a path and a nonempty fingerprint.", nameof(files));
        }

        Change(() =>
        {
            _database.Run("INSERT INTO pull_requests (repository, number) VALUES (?1, ?2) ON CONFLICT DO NOTHING",
                key, number);
            foreach (var (path, fingerprint) in changes)
            {
                if (fingerprint is null)
                {
                    _database.Run("""
                        DELETE FROM viewed_files WHERE path = ?3
                        AND pull_request = (SELECT id FROM pull_requests WHERE repository = ?1 AND number = ?2)
                        """, key, number, path);
                }
                else
                {
                    _database.Run("""
                        INSERT INTO viewed_files (pull_request, path, fingerprint)
                        SELECT id, ?3, ?4 FROM pull_requests WHERE repository = ?1 AND number = ?2
                        ON CONFLICT (pull_request, path) DO UPDATE SET fingerprint = excluded.fingerprint
                        """, key, number, path, fingerprint);
                }
            }
        });
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _database.Dispose();
        }
    }

    private void Change(Action write)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            _database.Connect(create: true);
            _database.Exec("BEGIN IMMEDIATE");
            try
            {
                EnsureSchema(create: true);
                write();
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

    /// <summary>Whether the database has this build's schema, creating it in an empty database when asked.</summary>
    private bool EnsureSchema(bool create)
    {
        if (_hasSchema)
        {
            return true;
        }

        _database.Connect(create: false);
        var version = _database.Scalar("PRAGMA user_version");
        if (version == 0 && _database.Scalar("SELECT count(*) FROM sqlite_schema") == 0)
        {
            if (!create)
            {
                return false;
            }

            _database.Exec(Schema);
            version = SchemaVersion;
        }

        if (version == 1)
        {
            if (create)
            {
                // Writes already hold the write lock.
                _database.Exec(Upgrade1);
            }
            else
            {
                _database.Exec("BEGIN IMMEDIATE");
                try
                {
                    if (_database.Scalar("PRAGMA user_version") == 1)
                        _database.Exec(Upgrade1);
                    _database.Exec("COMMIT");
                }
                catch
                {
                    _database.Rollback();
                    throw;
                }
            }

            version = SchemaVersion;
        }

        if (version != SchemaVersion)
        {
            throw new InvalidDataException(
                $"The review state uses schema version {version}; this build supports version {SchemaVersion}.");
        }

        return _hasSchema = true;
    }

    private static string Key(string repository, int number)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);
        return repository.Count(c => c == '/') == 2 && !repository.Contains('\0')
            ? repository.ToLowerInvariant()
            : throw new ArgumentException("Repositories are identified as host/owner/name.", nameof(repository));
    }
}
