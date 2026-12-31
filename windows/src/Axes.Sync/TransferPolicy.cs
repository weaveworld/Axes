using Microsoft.Data.Sqlite;

namespace Axes.Sync;

public sealed class TransferSpaceException(string message, bool critical = false) : IOException(message)
{
    public bool Critical { get; } = critical;
}

// Shared by connections: SQLite stays coordinated separately; only file transfers consume these slots.
public sealed class TransferPolicy(int maximumTransfers = 3, long minimumFreeBytes = 1L << 30,
    long maximumSnapshotBytes = 16L << 30)
{
    public static TransferPolicy Shared { get; } = new();
    public int MaximumTransfers { get; } = Math.Max(1, maximumTransfers);
    public long MinimumFreeBytes { get; } = Math.Max(0, minimumFreeBytes);
    public long MaximumSnapshotBytes { get; } = Math.Max(0, maximumSnapshotBytes);
    private readonly SemaphoreSlim slots = new(Math.Max(1, maximumTransfers));
    private readonly object gate = new();
    private readonly Dictionary<string, long> reserved = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> snapshotBytes = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Lease(Action release) : IDisposable
    {
        private Action? release = release;
        public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke();
    }

    public async Task<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        await slots.WaitAsync(cancellationToken);
        return new Lease(() => slots.Release());
    }

    public void RegisterSnapshots(string directory)
    {
        lock (gate)
        {
            UnregisterSnapshots(directory);
            // Count old payloads even above the limit; only new snapshots are refused, so the backlog can drain.
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.upload"))
            {
                snapshots[file.FullName] = file.Length;
                var volume = Path.GetPathRoot(file.FullName)!;
                snapshotBytes[volume] = snapshotBytes.GetValueOrDefault(volume) + file.Length;
            }
        }
    }

    public void UnregisterSnapshots(string directory)
    {
        lock (gate)
            foreach (var filename in snapshots.Keys.Where(p => string.Equals(Path.GetDirectoryName(p), directory,
                StringComparison.OrdinalIgnoreCase)).ToArray())
                ForgetSnapshot(filename);
    }

    public bool TryReserveSnapshot(string filename, long bytes)
    {
        lock (gate)
        {
            var volume = Path.GetPathRoot(filename)!;
            var used = snapshotBytes.GetValueOrDefault(volume);
            // Bound ordinary copies per worker. Larger files use a read lease on the original instead.
            if (bytes > Math.Min(1L << 30, MaximumSnapshotBytes / MaximumTransfers) ||
                bytes > MaximumSnapshotBytes - used)
                return false;
            snapshots.Add(filename, bytes);
            snapshotBytes[volume] = used + bytes;
            return true;
        }
    }

    public void DeleteSnapshot(string filename)
    {
        lock (gate)
        {
            File.Delete(filename);
            ForgetSnapshot(filename);
        }
    }

    public void ForgetSnapshot(string filename)
    {
        lock (gate)
            if (snapshots.Remove(filename, out var bytes))
                snapshotBytes[Path.GetPathRoot(filename)!] -= bytes;
    }

    public void CheckFreeSpace(string filename, long bytes = 0)
    {
        var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(filename))!).AvailableFreeSpace;
        if (free < MinimumFreeBytes || bytes > free - MinimumFreeBytes)
            throw new TransferSpaceException($"Insufficient disk space: need {bytes / 1048576d:N0} MiB plus " +
                $"a {MinimumFreeBytes / 1048576d:N0} MiB reserve; {free / 1048576d:N0} MiB is free. Pending work is retained.",
                free < MinimumFreeBytes);
    }

    public IDisposable ReserveDisk(string filename, long bytes)
    {
        bytes = Math.Max(0, bytes);
        var volume = Path.GetPathRoot(Path.GetFullPath(filename))!;
        lock (gate)
        {
            // Reserve against bytes promised to other workers before any of them starts writing.
            var held = reserved.GetValueOrDefault(volume);
            CheckFreeSpace(filename, checked(bytes + held));
            reserved[volume] = checked(held + bytes);
            return new Lease(() => { lock (gate) reserved[volume] -= bytes; });
        }
    }

    public static bool IsDiskFull(Exception error) => error is TransferSpaceException { Critical: true } or
        SqliteException { SqliteErrorCode: 13 } || error is IOException && (error.HResult & 0xFFFF) is 39 or 112;
}
