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
/// Persists per-pull-request review state in its own SQLite database, keyed by GitHub's id for the pull request's
/// repository so it outlives the catalog's repository records and follows the repository through renames. Each change
/// is a targeted upsert or delete, and the last writer wins.
/// </summary>
public sealed class ReviewStateStore(string filePath) : IDisposable
{
    // Older review state was keyed by repository name, which a different repository can take over after a rename, so
    // it's discarded rather than migrated.
    private const int SchemaVersion = 3;

    private static readonly string s_schema = $"""
        CREATE TABLE pull_requests (
            id INTEGER PRIMARY KEY,
            host TEXT NOT NULL,
            repository_id INTEGER NOT NULL CHECK (repository_id > 0),
            number INTEGER NOT NULL CHECK (number > 0),
            seen_head TEXT,
            checkout TEXT,
            UNIQUE (host, repository_id, number)
        );

        CREATE TABLE viewed_files (
            pull_request INTEGER NOT NULL REFERENCES pull_requests (id) ON DELETE CASCADE,
            path TEXT NOT NULL,
            fingerprint TEXT NOT NULL,
            PRIMARY KEY (pull_request, path)
        ) WITHOUT ROWID;
        PRAGMA user_version = {SchemaVersion};
        """;

    private readonly Lock _gate = new();
    private readonly SqliteDatabase _database = new(Path.GetFullPath(filePath), "review state");
    private bool _hasSchema;
    private bool _disposed;

    public string FilePath => _database.FilePath;

    public static ReviewStateStore CreateDefault() =>
        new(Path.Combine(WorkspaceCatalogStore.DefaultDirectory, "review-state.db"));

    public PullRequestReviewState Load(GitHubRepositoryKey repository, int number)
    {
        Check(repository, number);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_database.IsOpen && !File.Exists(FilePath) || !EnsureSchema(create: false))
            {
                return PullRequestReviewState.Empty;
            }

            string? head = null;
            string? checkout = null;
            var viewed = new Dictionary<string, string>(StringComparer.Ordinal);
            var db = _database;
            db.Query("""
                SELECT p.seen_head, p.checkout, v.path, v.fingerprint FROM pull_requests p
                LEFT JOIN viewed_files v ON v.pull_request = p.id
                WHERE p.host = ?1 AND p.repository_id = ?2 AND p.number = ?3
                """, statement =>
            {
                head = db.ReadText(statement, 0);
                checkout = db.ReadText(statement, 1);
                if (db.ReadText(statement, 2) is { } path)
                {
                    viewed[path] = db.ReadText(statement, 3)!;
                }
            }, repository.Host, repository.Id, number);
            return new(head, viewed) { Checkout = checkout };
        }
    }

    /// <summary>Reads the visit heads without loading any per-file review state.</summary>
    public Dictionary<(GitHubRepositoryKey Repository, int Number), string> LoadSeenHeads()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var heads = new Dictionary<(GitHubRepositoryKey Repository, int Number), string>();
            if ((_database.IsOpen || File.Exists(FilePath)) && EnsureSchema(create: false))
            {
                _database.Query(
                    "SELECT host, repository_id, number, seen_head FROM pull_requests WHERE seen_head IS NOT NULL",
                    statement => heads.Add((new(_database.ReadText(statement, 0)!, raw.sqlite3_column_int64(statement, 1)),
                        raw.sqlite3_column_int(statement, 2)), _database.ReadText(statement, 3)!));
            }

            return heads;
        }
    }

    public void SetSeenHead(GitHubRepositoryKey repository, int number, string head)
    {
        ArgumentException.ThrowIfNullOrEmpty(head);
        Check(repository, number);
        Change(() => _database.Run("""
            INSERT INTO pull_requests (host, repository_id, number, seen_head) VALUES (?1, ?2, ?3, ?4)
            ON CONFLICT (host, repository_id, number) DO UPDATE SET seen_head = excluded.seen_head
            """, repository.Host, repository.Id, number, head));
    }

    /// <summary>Remembers the worktree the pull request is reviewed in, or forgets it when null.</summary>
    public void SetCheckout(GitHubRepositoryKey repository, int number, string? checkout)
    {
        Check(repository, number);
        Change(() => _database.Run("""
            INSERT INTO pull_requests (host, repository_id, number, checkout) VALUES (?1, ?2, ?3, ?4)
            ON CONFLICT (host, repository_id, number) DO UPDATE SET checkout = excluded.checkout
            """, repository.Host, repository.Id, number, checkout));
    }

    /// <summary>Marks files viewed at the given fingerprints, or clears them where the fingerprint is null.</summary>
    public void SetViewed(GitHubRepositoryKey repository, int number, IEnumerable<(string Path, string? Fingerprint)> files)
    {
        Check(repository, number);
        var changes = files.ToArray();
        if (changes.Any(change => string.IsNullOrEmpty(change.Path) || change.Path.Contains('\0')
            || change.Fingerprint?.Length == 0))
        {
            throw new ArgumentException("Viewed files need a path and a nonempty fingerprint.", nameof(files));
        }

        Change(() =>
        {
            _database.Run("""
                INSERT INTO pull_requests (host, repository_id, number) VALUES (?1, ?2, ?3) ON CONFLICT DO NOTHING
                """, repository.Host, repository.Id, number);
            foreach (var (path, fingerprint) in changes)
            {
                if (fingerprint is null)
                {
                    _database.Run("""
                        DELETE FROM viewed_files WHERE path = ?4 AND pull_request =
                            (SELECT id FROM pull_requests WHERE host = ?1 AND repository_id = ?2 AND number = ?3)
                        """, repository.Host, repository.Id, number, path);
                }
                else
                {
                    _database.Run("""
                        INSERT INTO viewed_files (pull_request, path, fingerprint)
                        SELECT id, ?4, ?5 FROM pull_requests WHERE host = ?1 AND repository_id = ?2 AND number = ?3
                        ON CONFLICT (pull_request, path) DO UPDATE SET fingerprint = excluded.fingerprint
                        """, repository.Host, repository.Id, number, path, fingerprint);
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

    /// <summary>
    /// Whether the database has this build's schema. When asked, an empty database gets it, and an older one is
    /// replaced by it.
    /// </summary>
    private bool EnsureSchema(bool create)
    {
        if (_hasSchema)
        {
            return true;
        }

        _database.Connect(create: false);
        // A reader takes both values from one snapshot, so a schema another connection is creating isn't seen half done;
        // writes already hold the write lock.
        if (!create)
            _database.Exec("BEGIN");
        long version;
        bool empty;
        try
        {
            version = _database.Scalar("PRAGMA user_version");
            empty = version == 0 && _database.Scalar("SELECT count(*) FROM sqlite_schema") == 0;
        }
        finally
        {
            if (!create)
                _database.Exec("COMMIT");
        }

        if (version == SchemaVersion)
        {
            return _hasSchema = true;
        }

        if (!empty && version is not (>= 1 and < SchemaVersion))
        {
            throw new InvalidDataException(
                $"The review state uses schema version {version}; this build supports version {SchemaVersion}.");
        }

        if (!create)
        {
            return false;
        }

        // Writes already hold the write lock.
        _database.Exec("DROP TABLE IF EXISTS viewed_files; DROP TABLE IF EXISTS pull_requests;");
        _database.Exec(s_schema);
        return _hasSchema = true;
    }

    private static void Check(GitHubRepositoryKey repository, int number)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);
        if (repository.Host is null || repository.Host.Contains('\0'))
            throw new ArgumentException("Repositories are identified by host and GitHub id.", nameof(repository));
    }
}
