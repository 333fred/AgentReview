using SQLitePCL;

namespace AgentReview.Core;

/// <summary>
/// Persists the workspace catalog in SQLite through one long-lived connection. Saves write only the rows that changed
/// since the last load or save, and refuse to overwrite changes another process committed in the meantime.
/// </summary>
public sealed class WorkspaceCatalogStore(string filePath, string? legacyFilePath = null) : IDisposable
{
    // Older catalogs identified repositories by name alone, so they're discarded rather than migrated.
    private const int SchemaVersion = 4;

    // Ids are 16-byte big-endian GUID blobs. Items are clustered by (workspace_id, position) so a load reads them in
    // order without sorting. Foreign keys are deferred so a save can replace rows in any order within its transaction.
    // Names aren't unique, since a repository can take over a name another one had before a rename; GitHub's ids are.
    private static readonly string s_schema = $"""
        CREATE TABLE repositories (
            id BLOB PRIMARY KEY NOT NULL CHECK (length(id) = 16),
            host TEXT,
            owner TEXT,
            name TEXT,
            github_id INTEGER CHECK (github_id > 0),
            local_path TEXT UNIQUE,
            position INTEGER NOT NULL,
            CHECK ((host IS NULL) = (owner IS NULL) AND (owner IS NULL) = (name IS NULL)),
            CHECK (github_id IS NULL OR host IS NOT NULL),
            CHECK (host IS NOT NULL OR local_path IS NOT NULL)
        ) WITHOUT ROWID;
        CREATE UNIQUE INDEX repositories_github_id ON repositories (host COLLATE NOCASE, github_id)
            WHERE github_id IS NOT NULL;

        CREATE TABLE workspaces (
            id BLOB PRIMARY KEY NOT NULL CHECK (length(id) = 16),
            name TEXT NOT NULL CHECK (trim(name) <> ''),
            position INTEGER NOT NULL
        ) WITHOUT ROWID;

        CREATE TABLE workspace_items (
            workspace_id BLOB NOT NULL REFERENCES workspaces (id) DEFERRABLE INITIALLY DEFERRED,
            position INTEGER NOT NULL,
            id BLOB NOT NULL UNIQUE CHECK (length(id) = 16),
            kind INTEGER NOT NULL CHECK (kind BETWEEN 0 AND 3),
            repository_id BLOB REFERENCES repositories (id) DEFERRABLE INITIALLY DEFERRED,
            number INTEGER CHECK (number > 0),
            session_id TEXT,
            checkout TEXT,
            PRIMARY KEY (workspace_id, position),
            CHECK (CASE kind
                WHEN 0 THEN repository_id IS NOT NULL AND number IS NULL AND session_id IS NULL
                WHEN 3 THEN session_id IS NOT NULL AND number IS NULL
                ELSE repository_id IS NOT NULL AND number IS NOT NULL AND session_id IS NULL END)
        ) WITHOUT ROWID;
        CREATE UNIQUE INDEX workspace_items_target ON workspace_items (workspace_id, kind, repository_id,
            ifnull(number, 0)) WHERE kind <> 3;
        CREATE UNIQUE INDEX workspace_items_session ON workspace_items (workspace_id, session_id) WHERE kind = 3;
        CREATE INDEX workspace_items_repository ON workspace_items (repository_id) WHERE repository_id IS NOT NULL;

        -- A repository's checkouts after its local_path. Path uniqueness across both is validated before saving.
        CREATE TABLE checkouts (
            repository_id BLOB NOT NULL REFERENCES repositories (id) ON DELETE CASCADE,
            position INTEGER NOT NULL,
            path TEXT NOT NULL UNIQUE,
            PRIMARY KEY (repository_id, position)
        ) WITHOUT ROWID;
        PRAGMA user_version = {SchemaVersion};
        """;

    // This optional table doesn't change the schema version, so builds that don't know the preference can still read
    // the catalog.
    private const string HiddenFinishedItems = """
        CREATE TABLE IF NOT EXISTS hide_finished_items (
            workspace_id BLOB PRIMARY KEY NOT NULL REFERENCES workspaces (id) ON DELETE CASCADE
        ) WITHOUT ROWID;
        """;

    private readonly Lock _gate = new();
    private readonly SqliteDatabase _database = new(Path.GetFullPath(filePath), "workspace catalog");
    private WorkspaceCatalog _saved = WorkspaceCatalog.Empty;
    private long _dataVersion = -1;
    private bool _synchronized;
    private bool _disposed;

    public string FilePath => _database.FilePath;

    public string? LegacyFilePath { get; } = legacyFilePath is null ? null : Path.GetFullPath(legacyFilePath);

    /// <summary>Rows written by the most recent save.</summary>
    internal int LastSaveChanges { get; private set; }

    public static string DefaultDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentReview");

    public static WorkspaceCatalogStore CreateDefault() =>
        new(Path.Combine(DefaultDirectory, "catalog.db"), Path.Combine(DefaultDirectory, "workspaces.json"));

    /// <summary>
    /// Loads the catalog. Before the first save, legacy workspaces are imported in memory and the legacy file is left
    /// untouched, so an older build can still read it.
    /// </summary>
    public WorkspaceCatalog Load()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_database.IsOpen && !File.Exists(FilePath))
            {
                return LoadLegacy();
            }

            _database.Connect(create: false);
            _database.Exec("BEGIN");
            WorkspaceCatalog catalog;
            long dataVersion;
            try
            {
                if (ReadSchema() is var schema && schema != SchemaState.Current)
                {
                    _database.Exec("COMMIT");
                    return schema == SchemaState.Empty ? LoadLegacy() : Discard();
                }

                catalog = Read();
                catalog.Validate();
                dataVersion = DataVersion();
                _database.Exec("COMMIT");
            }
            catch
            {
                _database.Rollback();
                throw;
            }

            _saved = catalog;
            _synchronized = true;
            _dataVersion = dataVersion;
            return catalog.Copy();
        }
    }

    public void Save(WorkspaceCatalog catalog)
    {
        // Callers own their arrays, so the store keeps a copy to diff the next save against.
        catalog = catalog.Copy();
        catalog.Validate();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            _database.Connect(create: true);
            _database.Exec("BEGIN IMMEDIATE");
            long dataVersion;
            int changes;
            try
            {
                dataVersion = DataVersion();
                if (ReadSchema() is var schema && schema != SchemaState.Current)
                {
                    if (!_synchronized || _dataVersion >= 0)
                    {
                        throw Unsynchronized();
                    }

                    if (schema == SchemaState.Old)
                    {
                        // Tables that reference others go first, so dropping them can't break a foreign key.
                        _database.Exec("""
                            DROP TABLE IF EXISTS hide_finished_items;
                            DROP TABLE IF EXISTS workspace_items;
                            DROP TABLE IF EXISTS checkouts;
                            DROP TABLE IF EXISTS workspaces;
                            DROP TABLE IF EXISTS repositories;
                            """);
                    }

                    _database.Exec(s_schema);
                }
                else if (_dataVersion >= 0 ? dataVersion != _dataVersion
                    : !_synchronized || _database.Scalar(
                        "SELECT EXISTS (SELECT 1 FROM repositories) OR EXISTS (SELECT 1 FROM workspaces)") != 0)
                {
                    throw Unsynchronized();
                }

                var before = _database.TotalChanges;
                Write(_saved, catalog);
                changes = _database.TotalChanges - before;
                _database.Exec("COMMIT");
            }
            catch
            {
                _database.Rollback();
                throw;
            }

            // A connection's own commits don't change its data_version, so the token read under the write lock
            // still describes the database this save produced.
            _saved = catalog;
            _synchronized = true;
            _dataVersion = dataVersion;
            LastSaveChanges = changes;
        }
    }

    private WorkspaceCatalog LoadLegacy()
    {
        _saved = WorkspaceCatalog.Empty;
        _synchronized = true;
        _dataVersion = -1;
        return LegacyFilePath is null
            ? WorkspaceCatalog.Empty
            : Import(new WorkspaceStore(LegacyFilePath).LoadAsync().GetAwaiter().GetResult());
    }

    /// <summary>Starts over from an older catalog, which this build discards rather than migrating.</summary>
    private WorkspaceCatalog Discard()
    {
        _saved = WorkspaceCatalog.Empty;
        _synchronized = true;
        _dataVersion = -1;
        return WorkspaceCatalog.Empty;
    }

    private static InvalidOperationException Unsynchronized() =>
        new("The workspace catalog changed in another process or hasn't been loaded. Load it before saving.");

    public static WorkspaceCatalog Import(IEnumerable<SavedWorkspace> legacy)
    {
        var catalog = WorkspaceCatalog.Empty;
        foreach (var saved in legacy)
        {
            (catalog, var repository) = catalog.AddRepository(new RepositoryRecord(Guid.NewGuid(),
                LocalPath: Path.GetFullPath(saved.Directory)));
            catalog = catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), saved.Name,
                [WorkspaceItem.ForRepository(repository.Id)]));
        }

        catalog.Validate();
        return catalog;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _database.Dispose();
        }
    }

    /// <summary>Runs SQL on the store's connection so tests can corrupt or inspect the database.</summary>
    internal void ExecuteForTesting(string sql)
    {
        lock (_gate)
        {
            _database.Connect(create: false);
            _database.Exec(sql);
        }
    }

    private enum SchemaState { Empty, Old, Current }

    /// <summary>Whether the database is empty, holds an older schema to discard, or holds this build's.</summary>
    private SchemaState ReadSchema()
    {
        var version = _database.Scalar("PRAGMA user_version");
        if (version == SchemaVersion)
        {
            return SchemaState.Current;
        }

        if (version is >= 1 and < SchemaVersion)
        {
            return SchemaState.Old;
        }

        if (version == 0 && _database.Scalar("SELECT count(*) FROM sqlite_schema") == 0)
        {
            return SchemaState.Empty;
        }

        throw new InvalidDataException(
            $"The workspace catalog uses schema version {version}; this build supports version {SchemaVersion}.");
    }

    private long DataVersion() => _database.Scalar("PRAGMA data_version");

    private HashSet<Guid> ReadHiddenFinishedItems()
    {
        var hidden = new HashSet<Guid>();
        if (_database.Scalar("SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name = 'hide_finished_items'") != 0)
        {
            _database.Query("SELECT workspace_id FROM hide_finished_items", statement =>
                hidden.Add(_database.ReadId(statement, 0)));
        }

        return hidden;
    }

    private WorkspaceCatalog Read()
    {
        var db = _database;
        var repositories = new List<RepositoryRecord>();
        var checkouts = new Dictionary<Guid, List<string>>();
        db.Query("SELECT repository_id, path FROM checkouts ORDER BY repository_id, position", statement =>
        {
            var repository = db.ReadId(statement, 0);
            if (!checkouts.TryGetValue(repository, out var list))
            {
                checkouts[repository] = list = [];
            }

            list.Add(db.ReadText(statement, 1)!);
        });

        db.Query("SELECT id, host, owner, name, github_id, local_path FROM repositories ORDER BY position", statement =>
        {
            var id = db.ReadId(statement, 0);
            repositories.Add(new(id, db.ReadText(statement, 1), db.ReadText(statement, 2), db.ReadText(statement, 3),
                db.ReadText(statement, 5))
            {
                GitHubId = db.IsNull(statement, 4) ? null : raw.sqlite3_column_int64(statement, 4),
                OtherCheckouts = checkouts.Remove(id, out var others) ? [.. others] : [],
            });
        });
        if (checkouts.Count != 0)
        {
            throw new InvalidDataException("Invalid workspace catalog: checkouts belong to a missing repository.");
        }

        var items = new Dictionary<Guid, List<WorkspaceItem>>();
        db.Query("""
            SELECT workspace_id, id, kind, repository_id, number, session_id, checkout
            FROM workspace_items
            ORDER BY workspace_id, position
            """, statement =>
        {
            var workspace = db.ReadId(statement, 0);
            if (!items.TryGetValue(workspace, out var list))
            {
                items[workspace] = list = [];
            }

            var number = db.IsNull(statement, 4) ? (long?)null : raw.sqlite3_column_int64(statement, 4);
            list.Add(new(db.ReadId(statement, 1), (WorkspaceItemKind)raw.sqlite3_column_int(statement, 2),
                db.IsNull(statement, 3) ? null : db.ReadId(statement, 3),
                number is null ? null : number is > 0 and <= int.MaxValue ? (int)number
                    : throw new InvalidDataException("Invalid workspace catalog: item number out of range."),
                db.ReadText(statement, 5)) { Checkout = db.ReadText(statement, 6) });
        });

        var hidden = ReadHiddenFinishedItems();
        var workspaces = new List<WorkspaceRecord>();
        db.Query("SELECT id, name FROM workspaces ORDER BY position", statement =>
        {
            var id = db.ReadId(statement, 0);
            workspaces.Add(new(id, db.ReadText(statement, 1)!, items.Remove(id, out var list) ? [.. list] : [])
            {
                HideFinishedItems = hidden.Remove(id),
            });
        });

        if (items.Count != 0)
        {
            throw new InvalidDataException("Invalid workspace catalog: items belong to a missing workspace.");
        }

        if (hidden.Count != 0)
        {
            throw new InvalidDataException("Invalid workspace catalog: finished-item preferences belong to a missing workspace.");
        }

        return new([.. repositories], [.. workspaces]);
    }

    /// <summary>
    /// Writes the difference between two catalogs. Changed repositories and item lists are deleted before anything is
    /// inserted, so moving a path or identity between records can't trip a uniqueness constraint mid-transaction.
    /// </summary>
    private void Write(WorkspaceCatalog before, WorkspaceCatalog after)
    {
        var oldRepositories = before.Repositories.Select((repository, position) => (repository, position))
            .ToDictionary(entry => entry.repository.Id);
        var newRepositories = after.Repositories.Select((repository, position) => (repository, position))
            .ToDictionary(entry => entry.repository.Id);
        var oldWorkspaces = before.Workspaces.Select((workspace, position) => (workspace, position))
            .ToDictionary(entry => entry.workspace.Id);
        var newWorkspaces = after.Workspaces.Select((workspace, position) => (workspace, position))
            .ToDictionary(entry => entry.workspace.Id);

        foreach (var (id, (workspace, _)) in oldWorkspaces)
        {
            if (!newWorkspaces.TryGetValue(id, out var current) || !current.workspace.Items.SequenceEqual(workspace.Items))
            {
                _database.Run("DELETE FROM workspace_items WHERE workspace_id = ?1", id);
            }

            if (current.workspace is null)
            {
                _database.Run("DELETE FROM workspaces WHERE id = ?1", id);
            }
        }

        foreach (var (id, (repository, _)) in oldRepositories)
        {
            if (!newRepositories.TryGetValue(id, out var current) || current.repository != repository)
            {
                _database.Run("DELETE FROM repositories WHERE id = ?1", id);
            }
        }

        foreach (var (id, (repository, position)) in newRepositories)
        {
            var existed = oldRepositories.TryGetValue(id, out var previous);
            if (!existed || previous.repository != repository)
            {
                _database.Run("""
                    INSERT INTO repositories (id, host, owner, name, github_id, local_path, position)
                    VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)
                    """, id, repository.Host, repository.Owner, repository.Name, repository.GitHubId, repository.LocalPath,
                    position);
                for (var index = 0; index < repository.OtherCheckouts.Length; index++)
                {
                    _database.Run("INSERT INTO checkouts (repository_id, position, path) VALUES (?1, ?2, ?3)", id, index,
                        repository.OtherCheckouts[index]);
                }
            }
            else if (previous.position != position)
            {
                _database.Run("UPDATE repositories SET position = ?2 WHERE id = ?1", id, position);
            }
        }

        foreach (var (id, (workspace, position)) in newWorkspaces)
        {
            var existed = oldWorkspaces.TryGetValue(id, out var previous);
            if (!existed)
            {
                _database.Run("INSERT INTO workspaces (id, name, position) VALUES (?1, ?2, ?3)", id, workspace.Name,
                    position);
            }
            else if (previous.workspace.Name != workspace.Name || previous.position != position)
            {
                _database.Run("UPDATE workspaces SET name = ?2, position = ?3 WHERE id = ?1", id, workspace.Name,
                    position);
            }

            if (workspace.HideFinishedItems && (!existed || !previous.workspace.HideFinishedItems))
            {
                _database.Exec(HiddenFinishedItems);
                _database.Run("INSERT INTO hide_finished_items (workspace_id) VALUES (?1)", id);
            }
            else if (!workspace.HideFinishedItems && existed && previous.workspace.HideFinishedItems)
            {
                _database.Run("DELETE FROM hide_finished_items WHERE workspace_id = ?1", id);
            }

            if (!existed || !previous.workspace.Items.SequenceEqual(workspace.Items))
            {
                for (var index = 0; index < workspace.Items.Length; index++)
                {
                    var item = workspace.Items[index];
                    _database.Run("""
                        INSERT INTO workspace_items (workspace_id, position, id, kind, repository_id, number, session_id, checkout)
                        VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)
                        """, id, index, item.Id, (int)item.Kind, item.RepositoryId, item.Number, item.SessionId, item.Checkout);
                }
            }
        }
    }
}
