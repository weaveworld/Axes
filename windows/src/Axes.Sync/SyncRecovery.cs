using System.Net;

namespace Axes.Sync;

public sealed record RetryState(string Revision, long? NextAttempt);
public sealed record DeletionCandidate(string Path, string Side, string Version);

public sealed partial class SyncState
{
    public Dictionary<string, RetryState> ReadRetries()
    {
        lock (connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM sqlite_master WHERE name = 'retry_state';";
            var result = new Dictionary<string, RetryState>(StringComparer.OrdinalIgnoreCase);
            if ((long)command.ExecuteScalar()! == 0)
                return result;
            // Manual holds must not turn an expired historical deadline into a busy background loop.
            command.CommandText = """
                SELECT r.path, r.revision, CASE WHEN p.kind = 'VerificationFailed' OR d.approved = 0
                    THEN NULL ELSE r.next_attempt END
                FROM retry_state r JOIN pending p USING(path) LEFT JOIN deletion_review d USING(path);
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
                result.Add(reader.GetString(0), new RetryState(reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetInt64(2)));
            return result;
        }
    }

    public void RecordRetry(string path, string revision, Exception error)
    {
        lock (connection)
        {
            var temporary = error is not UnauthorizedAccessException &&
                (error is not HttpRequestException request || request.StatusCode is null or
                    HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.Locked or
                    HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound or >= (HttpStatusCode)500);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT attempts FROM pending WHERE path = $path;";
            command.Parameters.AddWithValue("$path", path);
            var attempts = Convert.ToInt32(command.ExecuteScalar());
            // Wall-clock deadlines survive process restarts; the revision makes a fresh edit immediately eligible.
            long? next = temporary ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() +
                Math.Min(300_000, 1000L << Math.Min(attempts, 8)) + Random.Shared.Next(500) : null;
            command.CommandText = "INSERT OR REPLACE INTO retry_state VALUES ($path, $revision, $next);";
            command.Parameters.AddWithValue("$revision", revision);
            command.Parameters.AddWithValue("$next", (object?)next ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
    }

    public HashSet<string> PlanDeletions(DeletionCandidate[] candidates, int trackedCount, Func<string, bool>? included = null)
    {
        lock (connection)
        {
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT path FROM deletion_review;";
            var old = new List<string>();
            var currentPaths = candidates.Select(c => c.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            using (var reader = command.ExecuteReader())
                while (reader.Read()) old.Add(reader.GetString(0));
            foreach (var path in old.Where(p => (included is null || included(p)) &&
                !currentPaths.Contains(p)))
            {
                command.CommandText = "DELETE FROM deletion_review WHERE path = $path;";
                command.Parameters.Clear();
                command.Parameters.AddWithValue("$path", path);
                command.ExecuteNonQuery();
            }
            var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var large = candidates.Length >= 100 || candidates.Length >= 20 && candidates.Length >= trackedCount;
            foreach (var item in candidates)
            {
                command.Parameters.Clear();
                command.Parameters.AddWithValue("$path", item.Path);
                command.CommandText = "SELECT side || char(10) || version FROM deletion_review WHERE path = $path AND approved = 1;";
                if (command.ExecuteScalar() as string == item.Side + "\n" + item.Version)
                    continue;
                command.CommandText = "SELECT count(*) FROM deletion_review WHERE path = $path;";
                if (!large && (long)command.ExecuteScalar()! == 0)
                    continue;
                command.CommandText = "INSERT OR REPLACE INTO deletion_review VALUES ($path, $side, $version, 0);";
                command.Parameters.AddWithValue("$side", item.Side);
                command.Parameters.AddWithValue("$version", item.Version);
                command.ExecuteNonQuery();
                blocked.Add(item.Path);
            }
            transaction.Commit();
            return blocked;
        }
    }

    public DeletionCandidate[] ReadDeletionReview()
    {
        lock (connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT path, side, version FROM deletion_review WHERE approved = 0 ORDER BY path;";
            using var reader = command.ExecuteReader();
            var result = new List<DeletionCandidate>();
            while (reader.Read())
                result.Add(new DeletionCandidate(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            return result.ToArray();
        }
    }

    public void ApproveDeletions(IEnumerable<DeletionCandidate> reviewed)
    {
        lock (connection)
        {
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE deletion_review SET approved = 1 WHERE path = $path AND side = $side AND version = $version;";
            foreach (var item in reviewed)
            {
                command.Parameters.Clear();
                command.Parameters.AddWithValue("$path", item.Path);
                command.Parameters.AddWithValue("$side", item.Side);
                command.Parameters.AddWithValue("$version", item.Version);
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }
}
