using SQLitePCL;

namespace CopilotWorkspaces.Core;

/// <summary>
/// One long-lived SQLite connection with a cache of persistent prepared statements, over SQLitePCLRaw's raw API. Not
/// thread-safe; owners serialize access.
/// </summary>
internal sealed class SqliteDatabase(string filePath, string description) : IDisposable
{
    private static readonly Lock s_initialization = new();
    private static bool s_initialized;

    private readonly Dictionary<string, sqlite3_stmt> _statements = [];
    private sqlite3? _connection;

    public string FilePath { get; } = filePath;

    public bool IsOpen => _connection is not null;

    /// <summary>Opens the connection on first use. Without <paramref name="create"/>, a missing file fails.</summary>
    public sqlite3 Connect(bool create)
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

    public void Dispose()
    {
        foreach (var statement in _statements.Values)
        {
            statement.Dispose();
        }

        _statements.Clear();
        _connection?.Dispose();
        _connection = null;
    }

    public void Exec(string sql) => Exec(Connection, sql);

    public void Rollback() => raw.sqlite3_exec(Connection, "ROLLBACK");

    public int TotalChanges => raw.sqlite3_total_changes(Connection);

    public long Scalar(string sql)
    {
        Check(raw.sqlite3_prepare_v2(Connection, sql, out var statement), Connection);
        using (statement)
        {
            return Step(statement) ? raw.sqlite3_column_int64(statement, 0) : 0;
        }
    }

    /// <summary>Runs a cached statement for each row it returns.</summary>
    public void Query(string sql, Action<sqlite3_stmt> row, params ReadOnlySpan<object?> values)
    {
        var statement = Bind(sql, values);
        try
        {
            while (Step(statement))
            {
                row(statement);
            }
        }
        finally
        {
            raw.sqlite3_reset(statement);
        }
    }

    public void Run(string sql, params ReadOnlySpan<object?> values)
    {
        var statement = Bind(sql, values);
        try
        {
            while (Step(statement))
            {
            }
        }
        finally
        {
            raw.sqlite3_reset(statement);
        }
    }

    public bool IsNull(sqlite3_stmt statement, int column) =>
        raw.sqlite3_column_type(statement, column) == raw.SQLITE_NULL;

    public string? ReadText(sqlite3_stmt statement, int column) =>
        IsNull(statement, column) ? null : raw.sqlite3_column_text(statement, column).utf8_to_string();

    public Guid ReadId(sqlite3_stmt statement, int column)
    {
        var bytes = raw.sqlite3_column_blob(statement, column);
        return bytes.Length == 16
            ? new Guid(bytes, bigEndian: true)
            : throw new InvalidDataException($"Invalid {description}: malformed id.");
    }

    public void Check(int rc) => Check(rc, _connection);

    private sqlite3 Connection => _connection ?? throw new InvalidOperationException("The database isn't open.");

    private sqlite3_stmt Bind(string sql, ReadOnlySpan<object?> values)
    {
        if (!_statements.TryGetValue(sql, out var statement))
        {
            Check(raw.sqlite3_prepare_v3(Connection, sql, raw.SQLITE_PREPARE_PERSISTENT, out statement), Connection);
            _statements[sql] = statement;
        }
        else
        {
            raw.sqlite3_reset(statement);
            raw.sqlite3_clear_bindings(statement);
        }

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
                long number => raw.sqlite3_bind_int64(statement, parameter, number),
                string text => raw.sqlite3_bind_text(statement, parameter, text),
                _ => throw new ArgumentException("Unsupported parameter type.", nameof(values)),
            };
            Check(rc, Connection);
        }

        return statement;
    }

    private bool Step(sqlite3_stmt statement)
    {
        var rc = raw.sqlite3_step(statement);
        if (rc == raw.SQLITE_ROW)
        {
            return true;
        }

        if (rc != raw.SQLITE_DONE)
        {
            raw.sqlite3_reset(statement);
            Check(rc, Connection);
        }

        return false;
    }

    private void Exec(sqlite3 connection, string sql) => Check(raw.sqlite3_exec(connection, sql), connection);

    private void Check(int rc, sqlite3? connection)
    {
        if (rc is not (raw.SQLITE_OK or raw.SQLITE_ROW or raw.SQLITE_DONE))
        {
            var message = connection is null ? raw.sqlite3_errstr(rc).utf8_to_string()
                : raw.sqlite3_errmsg(connection).utf8_to_string();
            throw rc is raw.SQLITE_CORRUPT or raw.SQLITE_NOTADB or raw.SQLITE_CONSTRAINT
                ? new InvalidDataException($"Invalid {description}: {message}")
                : new IOException($"{char.ToUpperInvariant(description[0])}{description[1..]} storage failed: {message}");
        }
    }
}
