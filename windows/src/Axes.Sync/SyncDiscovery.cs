namespace Axes.Sync;

public sealed record LocalObservation(long Length, long Ticks, string? FileId, string Hash, long CheckedAt);
public sealed record FileMove(string Source, string Target, string Hash, string ETag, string? FileId, long? Modified);

public sealed partial class SyncState
{
    public Dictionary<string, LocalObservation> ReadObservations()
    {
        lock (connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT path, length, ticks, id, hash, checked_at FROM local_observations;";
            using var reader = command.ExecuteReader();
            var result = new Dictionary<string, LocalObservation>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read())
                result.Add(reader.GetString(0), new LocalObservation(reader.GetInt64(1), reader.GetInt64(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4), reader.GetInt64(5)));
            return result;
        }
    }

    public void Observe(string path, LocalObservation observation)
    {
        lock (connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT OR REPLACE INTO local_observations VALUES ($path, $length, $ticks, $id, $hash, $at);";
            command.Parameters.AddWithValue("$path", path);
            command.Parameters.AddWithValue("$length", observation.Length);
            command.Parameters.AddWithValue("$ticks", observation.Ticks);
            command.Parameters.AddWithValue("$id", (object?)observation.FileId ?? DBNull.Value);
            command.Parameters.AddWithValue("$hash", observation.Hash);
            command.Parameters.AddWithValue("$at", observation.CheckedAt);
            command.ExecuteNonQuery();
        }
    }

    public FileMove[] ReadMoves()
    {
        lock (connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT source, target, hash, etag, id, modified FROM file_moves;";
            using var reader = command.ExecuteReader();
            var result = new List<FileMove>();
            while (reader.Read())
                result.Add(new FileMove(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetInt64(5)));
            return result.ToArray();
        }
    }

    public void QueueMove(FileMove move)
    {
        lock (connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT OR REPLACE INTO file_moves VALUES ($source, $target, $hash, $etag, $id, $modified);";
            command.Parameters.AddWithValue("$source", move.Source);
            command.Parameters.AddWithValue("$target", move.Target);
            command.Parameters.AddWithValue("$hash", move.Hash);
            command.Parameters.AddWithValue("$etag", move.ETag);
            command.Parameters.AddWithValue("$id", (object?)move.FileId ?? DBNull.Value);
            command.Parameters.AddWithValue("$modified", (object?)move.Modified ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
    }

    public void FinishMove(FileMove move, string? etag, bool completed)
    {
        lock (connection)
        {
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.Parameters.AddWithValue("$source", move.Source);
            command.Parameters.AddWithValue("$target", move.Target);
            if (completed)
            {
                command.CommandText = """
                    DELETE FROM files WHERE path = $source;
                    DELETE FROM file_ids WHERE path = $source;
                    DELETE FROM file_dates WHERE path = $source;
                    INSERT OR REPLACE INTO files VALUES ($target, $hash, $etag);
                    INSERT OR REPLACE INTO file_dates VALUES ($target, $modified);
                    DELETE FROM pending WHERE path IN ($source, $target);
                    DELETE FROM retry_state WHERE path IN ($source, $target);
                    DELETE FROM deletion_review WHERE path IN ($source, $target);
                    DELETE FROM local_observations WHERE path IN ($source, $target);
                    """;
                command.Parameters.AddWithValue("$hash", move.Hash);
                command.Parameters.AddWithValue("$etag", (object?)etag ?? DBNull.Value);
                command.Parameters.AddWithValue("$modified", (object?)move.Modified ?? DBNull.Value);
                command.ExecuteNonQuery();
                if (move.FileId is not null)
                {
                    command.CommandText = "INSERT OR REPLACE INTO file_ids VALUES ($target, $id);";
                    command.Parameters.AddWithValue("$id", move.FileId);
                    command.ExecuteNonQuery();
                }
            }
            command.CommandText = "DELETE FROM file_moves WHERE source = $source;";
            command.ExecuteNonQuery();
            transaction.Commit();
            if (completed)
            {
                PendingChanged?.Invoke(move.Source, false);
                PendingChanged?.Invoke(move.Target, false);
            }
        }
    }
}
