using Microsoft.Data.Sqlite;

namespace Axes.Sync;

public sealed record SyncedFile(string Path, string Hash, string? ETag);
public sealed record PendingChange(string Path, string Kind, string? Hash, string? Payload,
    int Attempts, string? Error);
public sealed record SyncResult(int Uploaded, int Downloaded, int Deleted, int Conflicts, int Failed);

public sealed class SyncState : IDisposable
{
    private readonly SqliteConnection connection;

    public SyncState(string filename, string identity, bool readOnly = false)
    {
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
                CREATE TABLE IF NOT EXISTS pending (
                    path TEXT PRIMARY KEY COLLATE PATH, kind TEXT NOT NULL, hash TEXT, payload TEXT,
                    attempts INTEGER NOT NULL DEFAULT 0, error TEXT);
                """;
            if (!readOnly)
                command.ExecuteNonQuery();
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

    public Dictionary<string, SyncedFile> ReadFiles()
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT path, hash, etag FROM files;";
        using var reader = command.ExecuteReader();
        var files = new Dictionary<string, SyncedFile>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
            files.Add(reader.GetString(0), new SyncedFile(reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2)));
        return files;
    }

    public Dictionary<string, PendingChange> ReadPending()
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT path, kind, hash, payload, attempts, error FROM pending ORDER BY path;";
        using var reader = command.ExecuteReader();
        var pending = new Dictionary<string, PendingChange>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
            pending.Add(reader.GetString(0), new PendingChange(reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetInt32(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
        return pending;
    }

    public void Queue(string path, string kind, string? hash = null, string? payload = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO pending (path, kind, hash, payload) VALUES ($path, $kind, $hash, $payload)
            ON CONFLICT(path) DO UPDATE SET kind = excluded.kind, hash = excluded.hash, payload = excluded.payload,
                attempts = CASE WHEN pending.kind = excluded.kind AND pending.hash IS excluded.hash
                    THEN pending.attempts ELSE 0 END,
                error = CASE WHEN pending.kind = excluded.kind AND pending.hash IS excluded.hash
                    THEN pending.error ELSE NULL END;
            """;
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$hash", (object?)hash ?? DBNull.Value);
        command.Parameters.AddWithValue("$payload", (object?)payload ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public void RecordFailure(string path, string error)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE pending SET attempts = attempts + 1, error = $error WHERE path = $path;";
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$error", error);
        command.ExecuteNonQuery();
    }

    public void Complete(string path, string? hash, string? etag)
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
        command.CommandText = "DELETE FROM pending WHERE path = $path;";
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public void Dispose()
    {
        connection.Dispose();
    }
}
