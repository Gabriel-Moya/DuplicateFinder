using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace DuplicateFinder.Core;

/// <summary>
/// Persistent SQLite cache of partial/full hashes, keyed by (volume id, relative path)
/// and validated by exact size + last-write time. Lets a rescan of a huge drive skip
/// re-reading every file that hasn't changed, and makes an interrupted scan resumable:
/// writes are committed in small batches, so work done before a cancel/crash survives.
///
/// Not thread-safe — the scanner uses it from a single sequential pipeline.
/// </summary>
public sealed class HashCache : IDisposable
{
    private const string SchemaVersion = "1";
    private const int CommitEveryWrites = 100;
    private static readonly TimeSpan CommitEveryInterval = TimeSpan.FromSeconds(5);

    private readonly SqliteConnection _connection;
    private readonly SqliteCommand _select;
    private readonly SqliteCommand _upsertPartial;
    private readonly SqliteCommand _upsertFull;
    private readonly VolumeIdentity _volumes = new();
    private readonly Stopwatch _sinceCommit = new();

    private SqliteTransaction? _transaction;
    private int _pendingWrites;
    private bool _disposed;

    /// <summary>Absolute path of the backing database file.</summary>
    public string DatabasePath { get; }

    private HashCache(string databasePath, SqliteConnection connection)
    {
        DatabasePath = databasePath;
        _connection = connection;

        _select = CreateCommand("""
            SELECT size, mtime_ticks, partial_hash, full_hash
            FROM file_hash
            WHERE volume_id = $vol AND rel_path = $rel;
            """, "$vol", "$rel");

        // SET expressions see the *old* row, so the CASE compares the stored size/mtime
        // with the incoming ones: if the file changed, the other stage's hash is dropped.
        _upsertPartial = CreateCommand("""
            INSERT INTO file_hash (volume_id, rel_path, size, mtime_ticks, partial_hash, full_hash, updated_utc)
            VALUES ($vol, $rel, $size, $mtime, $hash, NULL, $now)
            ON CONFLICT(volume_id, rel_path) DO UPDATE SET
                full_hash    = CASE WHEN size = excluded.size AND mtime_ticks = excluded.mtime_ticks
                                    THEN full_hash ELSE NULL END,
                size         = excluded.size,
                mtime_ticks  = excluded.mtime_ticks,
                partial_hash = excluded.partial_hash,
                updated_utc  = excluded.updated_utc;
            """, "$vol", "$rel", "$size", "$mtime", "$hash", "$now");

        _upsertFull = CreateCommand("""
            INSERT INTO file_hash (volume_id, rel_path, size, mtime_ticks, partial_hash, full_hash, updated_utc)
            VALUES ($vol, $rel, $size, $mtime, NULL, $hash, $now)
            ON CONFLICT(volume_id, rel_path) DO UPDATE SET
                partial_hash = CASE WHEN size = excluded.size AND mtime_ticks = excluded.mtime_ticks
                                    THEN partial_hash ELSE NULL END,
                size         = excluded.size,
                mtime_ticks  = excluded.mtime_ticks,
                full_hash    = excluded.full_hash,
                updated_utc  = excluded.updated_utc;
            """, "$vol", "$rel", "$size", "$mtime", "$hash", "$now");
    }

    /// <summary>
    /// Opens (creating if needed) the cache database at <paramref name="databasePath"/>.
    /// Throws <see cref="InvalidOperationException"/> with a readable message if the
    /// database can't be opened (corrupt, locked, no permission...).
    /// </summary>
    public static HashCache Open(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        string fullPath = Path.GetFullPath(databasePath);

        SqliteConnection? connection = null;
        try
        {
            string? directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = fullPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false // release the file as soon as we're disposed (Clear needs it).
            }.ToString());
            connection.Open();

            InitializeSchema(connection);

            var cache = new HashCache(fullPath, connection);
            cache.BeginTransaction();
            return cache;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            connection?.Dispose();
            throw new InvalidOperationException(
                $"Não foi possível abrir o cache de hashes \"{fullPath}\": {ex.Message}", ex);
        }
    }

    /// <summary>Deletes the cache database and its WAL/SHM side files, if present.</summary>
    public static void Clear(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        string fullPath = Path.GetFullPath(databasePath);

        SqliteConnection.ClearAllPools();
        foreach (var path in GetDatabaseFiles(fullPath))
            if (File.Exists(path))
                File.Delete(path);
    }

    /// <summary>The database file plus every side file SQLite may create next to it.</summary>
    public static IEnumerable<string> GetDatabaseFiles(string databasePath)
    {
        string fullPath = Path.GetFullPath(databasePath);
        yield return fullPath;
        yield return fullPath + "-wal";
        yield return fullPath + "-shm";
        yield return fullPath + "-journal";
    }

    /// <summary>
    /// Looks up a file. Returns true only when a row exists AND its size and last-write
    /// time match exactly; either hash may still be null if that stage never ran.
    /// </summary>
    public bool TryGet(string fullPath, long sizeBytes, DateTime lastWriteTimeUtc,
        out string? partialHash, out string? fullHash)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        partialHash = null;
        fullHash = null;

        var (volumeId, relativePath) = _volumes.Resolve(fullPath);
        _select.Parameters["$vol"].Value = volumeId;
        _select.Parameters["$rel"].Value = relativePath;

        using var reader = _select.ExecuteReader();
        if (!reader.Read())
            return false;

        if (reader.GetInt64(0) != sizeBytes || reader.GetInt64(1) != lastWriteTimeUtc.Ticks)
            return false; // file changed since it was cached.

        partialHash = reader.IsDBNull(2) ? null : reader.GetString(2);
        fullHash = reader.IsDBNull(3) ? null : reader.GetString(3);
        return true;
    }

    public void SetPartial(string fullPath, long sizeBytes, DateTime lastWriteTimeUtc, string hash) =>
        Upsert(_upsertPartial, fullPath, sizeBytes, lastWriteTimeUtc, hash);

    public void SetFull(string fullPath, long sizeBytes, DateTime lastWriteTimeUtc, string hash) =>
        Upsert(_upsertFull, fullPath, sizeBytes, lastWriteTimeUtc, hash);

    /// <summary>Commits pending writes immediately and starts a new batch.</summary>
    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _transaction?.Commit();
        _transaction?.Dispose();
        _transaction = null;
        BeginTransaction();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // Hashes already computed are valid even if the scan was cancelled or failed,
        // so we always try to keep them. Never throw from Dispose: it may be running
        // while another exception is unwinding.
        try
        {
            _transaction?.Commit();
        }
        catch (SqliteException)
        {
            // best effort — losing the last batch only costs re-hashing it.
        }

        _transaction?.Dispose();
        _select.Dispose();
        _upsertPartial.Dispose();
        _upsertFull.Dispose();
        _connection.Dispose();
    }

    // ---------------------------------------------------------------------
    // Internals
    // ---------------------------------------------------------------------
    private void Upsert(SqliteCommand command, string fullPath, long sizeBytes,
        DateTime lastWriteTimeUtc, string hash)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var (volumeId, relativePath) = _volumes.Resolve(fullPath);
        command.Parameters["$vol"].Value = volumeId;
        command.Parameters["$rel"].Value = relativePath;
        command.Parameters["$size"].Value = sizeBytes;
        command.Parameters["$mtime"].Value = lastWriteTimeUtc.Ticks;
        command.Parameters["$hash"].Value = hash;
        command.Parameters["$now"].Value = DateTime.UtcNow.Ticks;
        command.ExecuteNonQuery();

        _pendingWrites++;
        if (_pendingWrites >= CommitEveryWrites || _sinceCommit.Elapsed >= CommitEveryInterval)
            Flush();
    }

    private void BeginTransaction()
    {
        _transaction = _connection.BeginTransaction();
        _select.Transaction = _transaction;
        _upsertPartial.Transaction = _transaction;
        _upsertFull.Transaction = _transaction;
        _pendingWrites = 0;
        _sinceCommit.Restart();
    }

    private SqliteCommand CreateCommand(string sql, params string[] parameterNames)
    {
        var command = _connection.CreateCommand();
        command.CommandText = sql;
        foreach (var name in parameterNames)
            command.Parameters.Add(new SqliteParameter { ParameterName = name });
        return command;
    }

    private static void InitializeSchema(SqliteConnection connection)
    {
        Execute(connection, """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;

            CREATE TABLE IF NOT EXISTS meta (
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            """);

        string? storedVersion = GetMeta(connection, "schema_version");
        if (storedVersion is not null && storedVersion != SchemaVersion)
            Execute(connection, "DROP TABLE IF EXISTS file_hash;"); // unknown layout: start fresh.

        Execute(connection, """
            CREATE TABLE IF NOT EXISTS file_hash (
                volume_id    TEXT    NOT NULL,
                rel_path     TEXT    NOT NULL COLLATE NOCASE,
                size         INTEGER NOT NULL,
                mtime_ticks  INTEGER NOT NULL,
                partial_hash TEXT,
                full_hash    TEXT,
                updated_utc  INTEGER NOT NULL,
                PRIMARY KEY (volume_id, rel_path)
            ) WITHOUT ROWID;
            """);
        SetMeta(connection, "schema_version", SchemaVersion);

        // A partial hash computed over a different prefix length is not comparable.
        string currentLength = FileHasher.PartialHashLength.ToString();
        if (GetMeta(connection, "partial_hash_length") != currentLength)
        {
            Execute(connection, "UPDATE file_hash SET partial_hash = NULL;");
            SetMeta(connection, "partial_hash_length", currentLength);
        }
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string? GetMeta(SqliteConnection connection, string key)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM meta WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    private static void SetMeta(SqliteConnection connection, string key, string value)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO meta (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }
}
