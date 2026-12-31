using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Axes.Sync;

public sealed record SyncedFile(string Path, string Hash, string? ETag, string? FileId, long? Modified = null);
public sealed record PendingChange(string Path, string Kind, string? Hash, string? Payload,
    int Attempts, string? Error, long? Modified = null);
public sealed record SyncResult(int Uploaded, int Downloaded, int Deleted, int Conflicts, int Failed);

public sealed partial class SyncState : IDisposable
{
    // Serialize commands on this connection while independent HTTP transfers run outside these locks.
    private readonly SqliteConnection connection;
    private readonly bool hasDates;
    private readonly bool hasPendingDates;

    public static void CheckStorage(string directory)
    {
        foreach (var name in new[] { "", "lock", "state.db", "state.db-wal", "state.db-shm", "state.db-journal",
            "transfers", "recovery", "cloud" })
        {
            var path = Path.Combine(directory, name);
            var attributes = new FileInfo(path).Attributes;
            if (attributes != (FileAttributes)(-1) && (attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Sync storage cannot be a symbolic link or junction: {path}");
        }
    }

    public SyncState(string filename, string identity, bool readOnly = false)
    {
        CheckStorage(Path.GetDirectoryName(filename)!);
        connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = filename,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            connection.CreateCollation("PATH", StringComparer.OrdinalIgnoreCase.Compare);
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = FULL;
                CREATE TABLE IF NOT EXISTS metadata (identity TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS files (
                    path TEXT PRIMARY KEY COLLATE PATH, hash TEXT NOT NULL, etag TEXT);
                CREATE TABLE IF NOT EXISTS file_ids (path TEXT PRIMARY KEY COLLATE PATH, id TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS file_dates (path TEXT PRIMARY KEY COLLATE PATH, modified INTEGER);
                CREATE TABLE IF NOT EXISTS directories (path TEXT PRIMARY KEY COLLATE PATH);
                CREATE TABLE IF NOT EXISTS pending (
                    path TEXT PRIMARY KEY COLLATE PATH, kind TEXT NOT NULL, hash TEXT, payload TEXT,
                    attempts INTEGER NOT NULL DEFAULT 0, error TEXT);
                CREATE TABLE IF NOT EXISTS remote_collections (
                    path TEXT PRIMARY KEY COLLATE PATH, token TEXT, exclusions TEXT);
                CREATE TABLE IF NOT EXISTS remote_entries (
                    path TEXT PRIMARY KEY COLLATE PATH, directory INTEGER NOT NULL, etag TEXT,
                    length INTEGER, modified TEXT);
                CREATE TABLE IF NOT EXISTS retry_state (path TEXT PRIMARY KEY COLLATE PATH,
                    revision TEXT NOT NULL, next_attempt INTEGER);
                CREATE TABLE IF NOT EXISTS deletion_review (path TEXT PRIMARY KEY COLLATE PATH,
                    side TEXT NOT NULL, version TEXT NOT NULL, approved INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE IF NOT EXISTS local_observations (path TEXT PRIMARY KEY COLLATE PATH,
                    length INTEGER NOT NULL, ticks INTEGER NOT NULL, id TEXT, hash TEXT NOT NULL, checked_at INTEGER NOT NULL);
                CREATE TABLE IF NOT EXISTS file_moves (source TEXT PRIMARY KEY COLLATE PATH,
                    target TEXT NOT NULL, hash TEXT NOT NULL, etag TEXT NOT NULL, id TEXT, modified INTEGER);
                """;
            if (!readOnly)
                command.ExecuteNonQuery();
            command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'file_dates';";
            hasDates = (long)command.ExecuteScalar()! != 0;
            command.CommandText = "SELECT count(*) FROM pragma_table_info('pending') WHERE name = 'modified';";
            hasPendingDates = (long)command.ExecuteScalar()! != 0;
            if (!readOnly && !hasPendingDates)
            {
                // Additive migration leaves existing upload payloads and retry state untouched.
                command.CommandText = "ALTER TABLE pending ADD COLUMN modified INTEGER;";
                command.ExecuteNonQuery();
                hasPendingDates = true;
            }
            if (!readOnly)
            {
                // A cached listing for the exact synchronized version can restore date history during upgrade.
                command.CommandText = """
                    INSERT OR IGNORE INTO file_dates (path, modified)
                    SELECT f.path, CAST(strftime('%s', r.modified) AS INTEGER)
                    FROM files f JOIN remote_entries r USING(path)
                    WHERE f.etag = r.etag AND f.etag NOT LIKE 'W/%' AND strftime('%s', r.modified) IS NOT NULL;
                    """;
                command.ExecuteNonQuery();
            }
            command.CommandText = "SELECT identity FROM metadata;";
            var storedIdentity = command.ExecuteScalar() as string;
            if (storedIdentity is not null && storedIdentity != identity)
                throw new InvalidOperationException("This local folder belongs to a different WebDAV connection.");
            if (storedIdentity is null)
            {
                command.CommandText = "INSERT INTO metadata VALUES ($identity);";
                command.Parameters.AddWithValue("$identity", identity);
                command.ExecuteNonQuery();
            }
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    // Explorer hydrates on a separate thread. Only replace the marker for this exact remote version.
    public static void RecordHydration(string directory, string path, string etag, string hash)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "state.db"),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        db.Open();
        db.CreateCollation("PATH", StringComparer.OrdinalIgnoreCase.Compare);
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE files SET hash = $hash WHERE path = $path AND hash = 'cloud:' || $etag AND etag = $etag";
        command.Parameters.AddWithValue("$hash", hash);
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$etag", etag);
        command.ExecuteNonQuery();
    }

    private const string RemoteListingVersion = "1\n";

    public RemoteListing? ReadRemoteListing(string exclusions)
    {
        lock (connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT exclusions FROM remote_collections WHERE path = '';";
            if (command.ExecuteScalar() as string != RemoteListingVersion + exclusions)
                return null;
            var tokens = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            command.CommandText = "SELECT path, token FROM remote_collections;";
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                    tokens.Add(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
            var entries = new Dictionary<string, RemoteEntry>(StringComparer.OrdinalIgnoreCase);
            command.CommandText = "SELECT path, directory, etag, length, modified FROM remote_entries;";
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                {
                    var path = reader.GetString(0);
                    entries.Add(path, new RemoteEntry(path, reader.GetBoolean(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetInt64(3),
                        reader.IsDBNull(4) ? null : DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture)));
                }
            return new RemoteListing(entries, tokens);
        }
    }

    public void SaveRemoteListing(RemoteListing listing, string exclusions, RemoteListing? previous)
    {
        lock (connection)
        {
            // A token is only useful with the exact listing it describes. Publish both in one durable transaction.
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            if (previous is null)
            {
                command.CommandText = "DELETE FROM remote_entries; DELETE FROM remote_collections;";
                command.ExecuteNonQuery();
            }
            else
            {
                command.CommandText = "DELETE FROM remote_entries WHERE path = $path;";
                foreach (var path in previous.Entries.Keys.Except(listing.Entries.Keys, StringComparer.OrdinalIgnoreCase))
                {
                    command.Parameters.Clear();
                    command.Parameters.AddWithValue("$path", path);
                    command.ExecuteNonQuery();
                }
                command.CommandText = "DELETE FROM remote_collections WHERE path = $path;";
                foreach (var path in previous.Tokens.Keys.Except(listing.Tokens.Keys, StringComparer.OrdinalIgnoreCase))
                {
                    command.Parameters.Clear();
                    command.Parameters.AddWithValue("$path", path);
                    command.ExecuteNonQuery();
                }
            }
            command.CommandText = """
            INSERT INTO remote_entries VALUES ($path, $directory, $etag, $length, $modified)
            ON CONFLICT(path) DO UPDATE SET path = excluded.path, directory = excluded.directory, etag = excluded.etag,
                length = excluded.length, modified = excluded.modified;
            """;
            foreach (var entry in listing.Entries.Values)
            {
                if (previous?.Entries.GetValueOrDefault(entry.Path) == entry)
                    continue;
                command.Parameters.Clear();
                command.Parameters.AddWithValue("$path", entry.Path);
                command.Parameters.AddWithValue("$directory", entry.IsDirectory);
                command.Parameters.AddWithValue("$etag", (object?)entry.ETag ?? DBNull.Value);
                command.Parameters.AddWithValue("$length", (object?)entry.Length ?? DBNull.Value);
                command.Parameters.AddWithValue("$modified",
                    (object?)entry.Modified?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
                command.ExecuteNonQuery();
            }
            command.CommandText = """
            INSERT INTO remote_collections VALUES ($path, $token, $exclusions)
            ON CONFLICT(path) DO UPDATE SET path = excluded.path, token = excluded.token, exclusions = excluded.exclusions;
            """;
            foreach (var (path, token) in listing.Tokens)
            {
                if (previous is not null && previous.Tokens.TryGetValue(path, out var old) && old == token)
                    continue;
                command.Parameters.Clear();
                command.Parameters.AddWithValue("$path", path);
                command.Parameters.AddWithValue("$token", (object?)token ?? DBNull.Value);
                command.Parameters.AddWithValue("$exclusions",
                    path.Length == 0 ? RemoteListingVersion + exclusions : DBNull.Value);
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    public HashSet<string> ReadDirectories()
    {
        lock (connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT path FROM directories;";
            using var reader = command.ExecuteReader();
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read())
                paths.Add(reader.GetString(0));
            return paths;
        }
    }

    public void SetDirectory(string path, bool present)
    {
        lock (connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = present ? "INSERT OR IGNORE INTO directories VALUES ($path);" :
                "DELETE FROM directories WHERE path = $path;";
            command.Parameters.AddWithValue("$path", path);
            command.ExecuteNonQuery();
        }
    }

    public Dictionary<string, SyncedFile> ReadFiles()
    {
        lock (connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT path, hash, etag, id, " + (hasDates ? "modified" : "NULL") +
                " FROM files LEFT JOIN file_ids USING(path)" + (hasDates ? " LEFT JOIN file_dates USING(path);" : ";");
            using var reader = command.ExecuteReader();
            var files = new Dictionary<string, SyncedFile>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read())
                files.Add(reader.GetString(0), new SyncedFile(reader.GetString(0), reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetInt64(4)));
            return files;
        }
    }

    public Dictionary<string, PendingChange> ReadPending()
    {
        lock (connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT path, kind, hash, payload, attempts, error, " +
                (hasPendingDates ? "modified" : "NULL") + " FROM pending ORDER BY path;";
            using var reader = command.ExecuteReader();
            var pending = new Dictionary<string, PendingChange>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read())
                pending.Add(reader.GetString(0), new PendingChange(reader.GetString(0), reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetInt32(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetInt64(6)));
            var transfers = Path.Combine(Path.GetDirectoryName(connection.DataSource)!, "transfers");
            foreach (var change in pending.Values)
                if (change.Payload is { } path)
                {
                    var attributes = new FileInfo(path).Attributes;
                    if (!transfers.Equals(Path.GetDirectoryName(path), StringComparison.OrdinalIgnoreCase) ||
                        Path.GetExtension(path) != ".upload" ||
                        !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out _) ||
                        attributes != (FileAttributes)(-1) && (attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException($"Invalid transfer snapshot for {change.Path}.");
                }
            return pending;
        }
    }

    public event Action<string, bool>? PendingChanged;

    public void Queue(string path, string kind, string? hash = null, string? payload = null, long? modified = null)
    {
        lock (connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
            INSERT INTO pending (path, kind, hash, payload, modified) VALUES ($path, $kind, $hash, $payload, $modified)
            ON CONFLICT(path) DO UPDATE SET kind = excluded.kind, hash = excluded.hash, payload = excluded.payload,
                modified = excluded.modified,
                attempts = CASE WHEN (pending.kind = excluded.kind OR
                    pending.kind IN ('Upload', 'Uploading') AND excluded.kind IN ('Upload', 'Uploading'))
                    AND pending.hash IS excluded.hash AND pending.modified IS excluded.modified
                    THEN pending.attempts ELSE 0 END,
                error = CASE WHEN pending.kind = excluded.kind AND pending.hash IS excluded.hash
                    AND pending.modified IS excluded.modified
                    THEN pending.error ELSE NULL END;
            """;
            command.Parameters.AddWithValue("$path", path);
            command.Parameters.AddWithValue("$kind", kind);
            command.Parameters.AddWithValue("$hash", (object?)hash ?? DBNull.Value);
            command.Parameters.AddWithValue("$payload", (object?)payload ?? DBNull.Value);
            command.Parameters.AddWithValue("$modified", (object?)modified ?? DBNull.Value);
            command.ExecuteNonQuery();
            PendingChanged?.Invoke(path, true);
        }
    }

    public void RecordFailure(string path, string error)
    {
        lock (connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
            INSERT INTO pending (path, kind, attempts, error) VALUES ($path, 'ReadLocal', 1, $error)
            ON CONFLICT(path) DO UPDATE SET attempts = pending.attempts + 1, error = excluded.error;
            """;
            command.Parameters.AddWithValue("$path", path);
            command.Parameters.AddWithValue("$error", error);
            command.ExecuteNonQuery();
            PendingChanged?.Invoke(path, true);
        }
    }

    public void Complete(string path, string? hash, string? etag, string? fileId = null, long? modified = null)
    {
        lock (connection)
        {
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = hash is null ? "DELETE FROM files WHERE path = $path;" : """
            INSERT INTO files VALUES ($path, $hash, $etag)
            ON CONFLICT(path) DO UPDATE SET hash = excluded.hash, etag = excluded.etag;
            """;
            command.Parameters.AddWithValue("$path", path);
            if (hash is not null)
            {
                command.Parameters.AddWithValue("$hash", hash);
                command.Parameters.AddWithValue("$etag", (object?)etag ?? DBNull.Value);
            }
            command.ExecuteNonQuery();
            command.CommandText = hash is null ? "DELETE FROM file_dates WHERE path = $path;" : """
                INSERT INTO file_dates VALUES ($path, $modified)
                ON CONFLICT(path) DO UPDATE SET modified = excluded.modified;
                """;
            if (hash is not null)
                command.Parameters.AddWithValue("$modified", (object?)modified ?? DBNull.Value);
            command.ExecuteNonQuery();
            command.CommandText = fileId is null ? "DELETE FROM file_ids WHERE path = $path;" :
                "INSERT OR REPLACE INTO file_ids VALUES ($path, $id);";
            if (fileId is not null)
                command.Parameters.AddWithValue("$id", fileId);
            command.ExecuteNonQuery();
            command.CommandText = "DELETE FROM pending WHERE path = $path;";
            command.ExecuteNonQuery();
            command.CommandText = "DELETE FROM retry_state WHERE path = $path; DELETE FROM deletion_review WHERE path = $path;";
            command.ExecuteNonQuery();
            if (hash is null)
            {
                command.CommandText = "DELETE FROM local_observations WHERE path = $path;";
                command.ExecuteNonQuery();
            }
            transaction.Commit();
            PendingChanged?.Invoke(path, false);
        }
    }

    public void Dispose()
    {
        lock (connection)
        {
            connection.Dispose();
        }
    }
}
