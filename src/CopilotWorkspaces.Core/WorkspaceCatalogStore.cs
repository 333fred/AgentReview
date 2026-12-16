using SQLitePCL;

namespace CopilotWorkspaces.Core;

/// <summary>
/// Persists the workspace catalog in SQLite through one long-lived connection. Saves write only the rows that changed
/// since the last load or save, and refuse to overwrite changes another process committed in the meantime.
/// </summary>
public sealed class WorkspaceCatalogStore(string filePath, string? legacyFilePath = null) : IDisposable
{
    private const int SchemaVersion = 1;

    // Ids are 16-byte big-endian GUID blobs. Items are clustered by (workspace_id, position) so a load reads them in
    // order without sorting. Foreign keys are deferred so a save can replace rows in any order within its transaction.
    private const string Schema = """
        CREATE TABLE repositories (
            id BLOB PRIMARY KEY NOT NULL CHECK (length(id) = 16),
            host TEXT,
            owner TEXT,
            name TEXT,
            local_path TEXT UNIQUE,
            position INTEGER NOT NULL,
            CHECK ((host IS NULL) = (owner IS NULL) AND (owner IS NULL) = (name IS NULL)),
            CHECK (host IS NOT NULL OR local_path IS NOT NULL)
        ) WITHOUT ROWID;
        CREATE UNIQUE INDEX repositories_identity ON repositories (host COLLATE NOCASE, owner COLLATE NOCASE,
            name COLLATE NOCASE) WHERE host IS NOT NULL;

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
        PRAGMA user_version = 1;
        """;

    private static readonly Lock s_initialization = new();
    private static bool s_initialized;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, sqlite3_stmt> _statements = [];
    private sqlite3? _connection;
    private WorkspaceCatalog _saved = WorkspaceCatalog.Empty;
    private long _dataVersion = -1;
    private bool _synchronized;
    private bool _disposed;

    public string FilePath { get; } = Path.GetFullPath(filePath);

    public string? LegacyFilePath { get; } = legacyFilePath is null ? null : Path.GetFullPath(legacyFilePath);

    /// <summary>Rows written by the most recent save.</summary>
    internal int LastSaveChanges { get; private set; }

    public static WorkspaceCatalogStore CreateDefault()
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CopilotWorkspaces");
        return new(Path.Combine(directory, "catalog.db"), Path.Combine(directory, "workspaces.json"));
    }

    /// <summary>
    /// Loads the catalog. Before the first save, legacy workspaces are imported in memory and the legacy file is left
    /// untouched, so an older build can still read it.
    /// </summary>
    public WorkspaceCatalog Load()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_connection is null && !File.Exists(FilePath))
            {
                return LoadLegacy();
            }

            var connection = Connect(create: false);
            Exec(connection, "BEGIN");
            WorkspaceCatalog catalog;
            long dataVersion;
            try
            {
                if (!HasSchema(connection))
                {
                    Exec(connection, "COMMIT");
                    return LoadLegacy();
                }

                catalog = Read(connection);
                catalog.Validate();
                dataVersion = DataVersion(connection);
                Check(raw.sqlite3_exec(connection, "COMMIT"), connection);
            }
            catch
            {
                raw.sqlite3_exec(connection, "ROLLBACK");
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
            var connection = Connect(create: true);
            Exec(connection, "BEGIN IMMEDIATE");
            long dataVersion;
            int changes;
            try
            {
                dataVersion = DataVersion(connection);
                if (!HasSchema(connection))
                {
                    if (!_synchronized || _dataVersion >= 0)
                    {
                        throw Unsynchronized();
                    }

                    Exec(connection, Schema);
                }
                else if (_dataVersion >= 0 ? dataVersion != _dataVersion
                    : !_synchronized || Scalar(connection,
                        "SELECT EXISTS (SELECT 1 FROM repositories) OR EXISTS (SELECT 1 FROM workspaces)") != 0)
                {
                    throw Unsynchronized();
                }

                var before = raw.sqlite3_total_changes(connection);
                Write(connection, _saved, catalog);
                changes = raw.sqlite3_total_changes(connection) - before;
                Check(raw.sqlite3_exec(connection, "COMMIT"), connection);
            }
            catch
            {
                raw.sqlite3_exec(connection, "ROLLBACK");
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
            foreach (var statement in _statements.Values)
            {
                statement.Dispose();
            }

            _statements.Clear();
            _connection?.Dispose();
            _connection = null;
        }
    }

    /// <summary>Runs SQL on the store's connection so tests can corrupt or inspect the database.</summary>
    internal void ExecuteForTesting(string sql)
    {
        lock (_gate)
        {
            Check(raw.sqlite3_exec(Connect(create: false), sql), _connection);
        }
    }

    private sqlite3 Connect(bool create)
    {
        if (_connection is not null)
        {
            return _connection;
        }

        lock (s_initialization)
        {
            if (!s_initialized)
            {
                Batteries_V2.Init();
                s_initialized = true;
            }
        }

        var flags = raw.SQLITE_OPEN_READWRITE | raw.SQLITE_OPEN_NOMUTEX | (create ? raw.SQLITE_OPEN_CREATE : 0);
        var rc = raw.sqlite3_open_v2(FilePath, out var connection, flags, null);
        try
        {
            Check(rc, connection);
            Check(raw.sqlite3_busy_timeout(connection, 2000), connection);
            Exec(connection, "PRAGMA foreign_keys = ON; PRAGMA synchronous = NORMAL;");
            if (create)
            {
                Exec(connection, "PRAGMA journal_mode = WAL");
            }
        }
        catch
        {
            connection.Dispose();
            throw;
        }

        return _connection = connection;
    }

    /// <summary>Whether the database holds this build's schema. An empty database has none yet.</summary>
    private static bool HasSchema(sqlite3 connection)
    {
        var version = Scalar(connection, "PRAGMA user_version");
        if (version == SchemaVersion)
        {
            return true;
        }

        if (version == 0 && Scalar(connection, "SELECT count(*) FROM sqlite_schema") == 0)
        {
            return false;
        }

        throw new InvalidDataException(
            $"The workspace catalog uses schema version {version}; this build supports version {SchemaVersion}.");
    }

    private WorkspaceCatalog Read(sqlite3 connection)
    {
        var repositories = new List<RepositoryRecord>();
        Query(connection, "SELECT id, host, owner, name, local_path FROM repositories ORDER BY position", statement =>
            repositories.Add(new(ReadId(statement, 0), ReadText(statement, 1), ReadText(statement, 2),
                ReadText(statement, 3), ReadText(statement, 4))));

        var items = new Dictionary<Guid, List<WorkspaceItem>>();
        Query(connection, """
            SELECT workspace_id, id, kind, repository_id, number, session_id FROM workspace_items
            ORDER BY workspace_id, position
            """, statement =>
        {
            var workspace = ReadId(statement, 0);
            if (!items.TryGetValue(workspace, out var list))
            {
                items[workspace] = list = [];
            }

            var number = IsNull(statement, 4) ? (long?)null : raw.sqlite3_column_int64(statement, 4);
            list.Add(new(ReadId(statement, 1), (WorkspaceItemKind)raw.sqlite3_column_int(statement, 2),
                IsNull(statement, 3) ? null : ReadId(statement, 3),
                number is null ? null : number is > 0 and <= int.MaxValue ? (int)number
                    : throw new InvalidDataException("Invalid workspace catalog: item number out of range."),
                ReadText(statement, 5)));
        });

        var workspaces = new List<WorkspaceRecord>();
        Query(connection, "SELECT id, name FROM workspaces ORDER BY position", statement =>
        {
            var id = ReadId(statement, 0);
            workspaces.Add(new(id, ReadText(statement, 1)!, items.Remove(id, out var list) ? [.. list] : []));
        });

        if (items.Count != 0)
        {
            throw new InvalidDataException("Invalid workspace catalog: items belong to a missing workspace.");
        }

        return new([.. repositories], [.. workspaces]);
    }

    private void Query(sqlite3 connection, string sql, Action<sqlite3_stmt> row)
    {
        var statement = Prepare(connection, sql);
        try
        {
            while (Step(connection, statement))
            {
                row(statement);
            }
        }
        finally
        {
            raw.sqlite3_reset(statement);
        }
    }

    /// <summary>
    /// Writes the difference between two catalogs. Changed repositories and item lists are deleted before anything is
    /// inserted, so moving a path or identity between records can't trip a uniqueness constraint mid-transaction.
    /// </summary>
    private void Write(sqlite3 connection, WorkspaceCatalog before, WorkspaceCatalog after)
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
                Run(connection, "DELETE FROM workspace_items WHERE workspace_id = ?1", id);
            }

            if (current.workspace is null)
            {
                Run(connection, "DELETE FROM workspaces WHERE id = ?1", id);
            }
        }

        foreach (var (id, (repository, _)) in oldRepositories)
        {
            if (!newRepositories.TryGetValue(id, out var current) || current.repository != repository)
            {
                Run(connection, "DELETE FROM repositories WHERE id = ?1", id);
            }
        }

        foreach (var (id, (repository, position)) in newRepositories)
        {
            var existed = oldRepositories.TryGetValue(id, out var previous);
            if (!existed || previous.repository != repository)
            {
                Run(connection, """
                    INSERT INTO repositories (id, host, owner, name, local_path, position) VALUES (?1, ?2, ?3, ?4, ?5, ?6)
                    """, id, repository.Host, repository.Owner, repository.Name, repository.LocalPath, position);
            }
            else if (previous.position != position)
            {
                Run(connection, "UPDATE repositories SET position = ?2 WHERE id = ?1", id, position);
            }
        }

        foreach (var (id, (workspace, position)) in newWorkspaces)
        {
            var existed = oldWorkspaces.TryGetValue(id, out var previous);
            if (!existed)
            {
                Run(connection, "INSERT INTO workspaces (id, name, position) VALUES (?1, ?2, ?3)", id, workspace.Name,
                    position);
            }
            else if (previous.workspace.Name != workspace.Name || previous.position != position)
            {
                Run(connection, "UPDATE workspaces SET name = ?2, position = ?3 WHERE id = ?1", id, workspace.Name,
                    position);
            }

            if (!existed || !previous.workspace.Items.SequenceEqual(workspace.Items))
            {
                for (var index = 0; index < workspace.Items.Length; index++)
                {
                    var item = workspace.Items[index];
                    Run(connection, """
                        INSERT INTO workspace_items (workspace_id, position, id, kind, repository_id, number, session_id)
                        VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)
                        """, id, index, item.Id, (int)item.Kind, item.RepositoryId, item.Number, item.SessionId);
                }
            }
        }
    }

    private sqlite3_stmt Prepare(sqlite3 connection, string sql)
    {
        if (!_statements.TryGetValue(sql, out var statement))
        {
            Check(raw.sqlite3_prepare_v3(connection, sql, raw.SQLITE_PREPARE_PERSISTENT, out statement), connection);
            _statements[sql] = statement;
        }
        else
        {
            raw.sqlite3_reset(statement);
            raw.sqlite3_clear_bindings(statement);
        }

        return statement;
    }

    private void Run(sqlite3 connection, string sql, params ReadOnlySpan<object?> values)
    {
        var statement = Prepare(connection, sql);
        Span<byte> id = stackalloc byte[16];
        for (var index = 0; index < values.Length; index++)
        {
            var parameter = index + 1;
            var rc = values[index] switch
            {
                null => raw.sqlite3_bind_null(statement, parameter),
                Guid guid => guid.TryWriteBytes(id, bigEndian: true, out _)
                    ? raw.sqlite3_bind_blob(statement, parameter, id)
                    : raw.SQLITE_ERROR,
                int number => raw.sqlite3_bind_int64(statement, parameter, number),
                string text => raw.sqlite3_bind_text(statement, parameter, text),
                _ => throw new ArgumentException("Unsupported parameter type.", nameof(values)),
            };
            Check(rc, connection);
        }

        while (Step(connection, statement))
        {
        }

        raw.sqlite3_reset(statement);
    }

    private static bool Step(sqlite3 connection, sqlite3_stmt statement)
    {
        var rc = raw.sqlite3_step(statement);
        if (rc == raw.SQLITE_ROW)
        {
            return true;
        }

        if (rc != raw.SQLITE_DONE)
        {
            raw.sqlite3_reset(statement);
            Check(rc, connection);
        }

        return false;
    }

    private static long Scalar(sqlite3 connection, string sql)
    {
        Check(raw.sqlite3_prepare_v2(connection, sql, out var statement), connection);
        using (statement)
        {
            return Step(connection, statement) ? raw.sqlite3_column_int64(statement, 0) : 0;
        }
    }

    private static long DataVersion(sqlite3 connection) => Scalar(connection, "PRAGMA data_version");

    private static void Exec(sqlite3 connection, string sql) => Check(raw.sqlite3_exec(connection, sql), connection);

    private static bool IsNull(sqlite3_stmt statement, int column) =>
        raw.sqlite3_column_type(statement, column) == raw.SQLITE_NULL;

    private static string? ReadText(sqlite3_stmt statement, int column) =>
        IsNull(statement, column) ? null : raw.sqlite3_column_text(statement, column).utf8_to_string();

    private static Guid ReadId(sqlite3_stmt statement, int column)
    {
        var bytes = raw.sqlite3_column_blob(statement, column);
        return bytes.Length == 16
            ? new Guid(bytes, bigEndian: true)
            : throw new InvalidDataException("Invalid workspace catalog: malformed id.");
    }

    private static void Check(int rc, sqlite3? connection)
    {
        if (rc is not (raw.SQLITE_OK or raw.SQLITE_ROW or raw.SQLITE_DONE))
        {
            var message = connection is null ? raw.sqlite3_errstr(rc).utf8_to_string()
                : raw.sqlite3_errmsg(connection).utf8_to_string();
            throw rc is raw.SQLITE_CORRUPT or raw.SQLITE_NOTADB or raw.SQLITE_CONSTRAINT
                ? new InvalidDataException($"Invalid workspace catalog: {message}")
                : new IOException($"Workspace catalog storage failed: {message}");
        }
    }
}
