namespace AgentReview.Core.Layout;

/// <summary>
/// Persists each workspace's pane layout in its own SQLite database, as the JSON <see cref="DockLayout.ToJson"/> writes,
/// along with the layout last arranged in any workspace, which workspaces without their own start from. The last
/// writer wins.
/// </summary>
public sealed class WorkspaceLayoutStore(string filePath) : IDisposable
{
    private const int SchemaVersion = 1;

    /// <summary>The key of the layout last arranged, which no workspace identity can collide with.</summary>
    private const string LastKey = "last";

    private const string Schema = """
        CREATE TABLE layouts (
            key TEXT PRIMARY KEY,
            layout TEXT NOT NULL
        ) WITHOUT ROWID;
        PRAGMA user_version = 1;
        """;

    private readonly Lock _gate = new();
    private readonly SqliteDatabase _database = new(Path.GetFullPath(filePath), "window layouts");
    private bool _hasSchema;
    private bool _disposed;
    internal Action? BeforeSaveForTesting { get; set; }

    public string FilePath => _database.FilePath;

    public static WorkspaceLayoutStore CreateDefault() =>
        new(Path.Combine(WorkspaceCatalogStore.DefaultDirectory, "layouts.db"));

    /// <summary>The workspace's layout, or else the one last arranged, or null when there's neither or it can't be read.</summary>
    public DockLayout? Load(Guid workspace)
    {
        var (own, last) = LoadSaved(workspace);
        return own ?? last;
    }

    /// <summary>The workspace's own layout and the one last arranged in any workspace, each null when missing or unreadable.</summary>
    public (DockLayout? Own, DockLayout? Last) LoadSaved(Guid workspace)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_database.IsOpen && !File.Exists(FilePath) || !EnsureSchema(create: false))
                return default;

            string? own = null;
            string? last = null;
            var db = _database;
            db.Query("SELECT key, layout FROM layouts WHERE key IN (?1, ?2)", statement =>
            {
                if (db.ReadText(statement, 0) == LastKey)
                    last = db.ReadText(statement, 1);
                else
                    own = db.ReadText(statement, 1);
            }, Key(workspace), LastKey);
            return (own is null ? null : DockLayout.FromJson(own), last is null ? null : DockLayout.FromJson(last));
        }
    }

    /// <summary>Saves a workspace's layout, which also becomes the one new workspaces start from.</summary>
    public void Save(Guid workspace, DockLayout layout)
    {
        var json = layout.ToJson();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            _database.Connect(create: true);
            _database.Exec("BEGIN IMMEDIATE");
            try
            {
                BeforeSaveForTesting?.Invoke();
                EnsureSchema(create: true);
                const string upsert = "INSERT INTO layouts (key, layout) VALUES (?1, ?2) ON CONFLICT (key) DO UPDATE SET layout = excluded.layout";
                _database.Run(upsert, Key(workspace), json);
                _database.Run(upsert, LastKey, json);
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

    public void Forget(Guid workspace)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_database.IsOpen && !File.Exists(FilePath) || !EnsureSchema(create: false))
                return;
            _database.Run("DELETE FROM layouts WHERE key = ?1", Key(workspace));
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

    internal void ExecuteForTesting(string sql)
    {
        lock (_gate)
        {
            _database.Connect(create: false);
            _database.Exec(sql);
        }
    }

    private static string Key(Guid workspace) => workspace.ToString("D");

    private bool EnsureSchema(bool create)
    {
        if (_hasSchema)
            return true;

        _database.Connect(create: false);
        var version = _database.Scalar("PRAGMA user_version");
        if (version == 0 && _database.Scalar("SELECT count(*) FROM sqlite_schema") == 0)
        {
            if (!create)
                return false;
            _database.Exec(Schema);
            version = SchemaVersion;
        }

        if (version != SchemaVersion)
        {
            throw new InvalidDataException(
                $"The window layouts use schema version {version}; this build supports version {SchemaVersion}.");
        }

        return _hasSchema = true;
    }
}
