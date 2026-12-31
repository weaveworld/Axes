using Microsoft.Win32.SafeHandles;
using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Axes.Sync;

public sealed class SyncEngine : IDisposable
{
    private const string UnhashedLocal = "local:unhashed";
    private readonly WebDavClient remote;
    private readonly Regex excluded;
    private readonly Action<string>? log;
    private readonly ICloudFiles? cloud;
    private readonly TransferPolicy transfers;
    private readonly bool verifyUploads;
    private readonly FileStream folderLock;
    private readonly SemaphoreSlim gate = new(1, 1);
    private int pollOffset;
    private bool moveSupported = true;
    public string LocalFolder { get; }
    public string StateDirectory { get; }
    public SyncState State { get; }
    public event Action<string>? ProgressChanged;
    public event Action<string>? RetryRequested;

    private void DeferFile(string path, Exception error, string revision = "")
    {
        var busy = error is IOException && (error.HResult & 0xFFFF) is 32 or 33 ||
            error is System.ComponentModel.Win32Exception { NativeErrorCode: 32 or 33 };
        var detail = error.GetBaseException().Message;
        var message = busy ? "File in use." : detail == error.Message ? detail : $"{error.Message} {detail}";
        State.RecordFailure(path, message);
        State.RecordRetry(path, revision, error);
        log?.Invoke($"Deferred: {path}: {message}");
        if (busy || error is HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or
                HttpStatusCode.TooManyRequests or HttpStatusCode.Locked or >= (HttpStatusCode)500 }
            or HttpIOException or OperationCanceledException or System.ComponentModel.Win32Exception or
                System.Runtime.InteropServices.COMException or FileNotFoundException or DirectoryNotFoundException or
                TransferSpaceException)
            RetryRequested?.Invoke(path);
    }

    public SyncEngine(string localFolder, WebDavClient remote, IEnumerable<string>? excludedPaths = null,
        Action<string>? log = null, ICloudFiles? cloud = null, TransferPolicy? transfers = null, bool verifyUploads = true)
    {
        LocalFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localFolder));
        this.remote = remote;
        this.log = log;
        this.cloud = cloud;
        this.transfers = remote.Transfers = transfers ?? TransferPolicy.Shared;
        this.verifyUploads = verifyUploads;
        excluded = new Regex("^(?:" + string.Join('|', (excludedPaths ?? []).Prepend(".axes-sync")
            .Select(p => Regex.Escape(p.Replace('\\', '/').Trim('/')))) +
            @")(?:/|$)|(?:^|/)[^/]*\.ffs_(?:db|lock|tmp)(?:/|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Directory.CreateDirectory(LocalFolder);
        if ((File.GetAttributes(LocalFolder) & FileAttributes.ReparsePoint) != 0 &&
            cloud?.Inspect(LocalFolder).IsPlaceholder != true)
            throw new IOException("The local sync root cannot be a symbolic link or junction.");
        StateDirectory = Path.Combine(LocalFolder, ".axes-sync");
        SyncState.CheckStorage(StateDirectory);
        Directory.CreateDirectory(StateDirectory);
        folderLock = new FileStream(Path.Combine(StateDirectory, "lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            this.transfers.CheckFreeSpace(LocalFolder);
            State = new SyncState(Path.Combine(StateDirectory, "state.db"),
                remote.Root.AbsoluteUri + "\n" + remote.Account);
            Directory.CreateDirectory(Path.Combine(StateDirectory, "transfers"));
            Directory.CreateDirectory(Path.Combine(StateDirectory, "recovery"));
            var retained = State.ReadPending().Values.Select(p => p.Payload).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var filename in Directory.EnumerateFiles(Path.Combine(StateDirectory, "transfers")))
                if (!retained.Contains(filename) && Path.GetExtension(filename) is ".upload" or ".download" &&
                    Guid.TryParseExact(Path.GetFileNameWithoutExtension(filename), "D", out _))
                {
                    if (Path.GetExtension(filename) == ".upload")
                    {
                        var recovery = Path.Combine(StateDirectory, "recovery", "unreferenced-uploads");
                        Directory.CreateDirectory(recovery);
                        File.Move(filename, Path.Combine(recovery, Path.GetFileName(filename)));
                    }
                    else
                        File.Delete(filename);
                }
            this.transfers.RegisterSnapshots(Path.Combine(StateDirectory, "transfers"));
        }
        catch
        {
            State?.Dispose();
            folderLock.Dispose();
            throw;
        }
    }

    private string GetLocalPath(string path)
    {
        var fullPath = Path.GetFullPath(Path.Combine(LocalFolder, path.Replace('/', Path.DirectorySeparatorChar)));
        if (!fullPath.StartsWith(Path.EndsInDirectorySeparator(LocalFolder) ? LocalFolder :
            LocalFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("A file path escapes the local sync folder.");
        var current = LocalFolder;
        foreach (var segment in path.Split('/'))
        {
            current = Path.Combine(current, segment);
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 &&
                cloud?.Inspect(current).IsPlaceholder != true)
                throw new IOException($"Symbolic links and junctions are not synchronized: {path}");
        }
        return fullPath;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong Volume;
        public Guid Id;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileIdInfo info, int size);

    private string? LocalFileId(string path)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        // A metadata-only handle can identify an exclusively locked NTFS file without hydrating a placeholder.
        var filename = GetLocalPath(path);
        using var handle = CreateFileW(filename.StartsWith(@"\\?\", StringComparison.Ordinal) ? filename :
            filename.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + filename[2..] : @"\\?\" + filename,
            0, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, 0x00200000 /* FILE_FLAG_OPEN_REPARSE_POINT */, IntPtr.Zero);
        return !handle.IsInvalid && GetFileInformationByHandleEx(handle, 18 /* FileIdInfo */, out var info,
            Marshal.SizeOf<FileIdInfo>()) ? $"{info.Volume:X}:{info.Id:N}" : null;
    }

    private async Task<(string Hash, string? Payload, FileStream? Source, long Modified)> StageUploadAsync(string path,
        CancellationToken cancellationToken)
    {
        var payload = Path.Combine(StateDirectory, "transfers", Guid.NewGuid() + ".upload");
        var complete = false;
        var snapshot = false;
        var source = new FileStream(GetLocalPath(path), FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            IDisposable? disk = null;
            snapshot = transfers.TryReserveSnapshot(payload, source.Length);
            if (snapshot)
            {
                try { disk = transfers.ReserveDisk(payload, source.Length); }
                catch (TransferSpaceException error) when (!error.Critical)
                {
                    transfers.DeleteSnapshot(payload);
                    snapshot = false;
                }
            }
            if (!snapshot)
            {
                // Deny writes/deletion while streaming; no second full-size local copy is required.
                ProgressChanged?.Invoke($"Checking upload source: {path}");
                var sourceHash = Convert.ToHexString(await SHA256.HashDataAsync(source, cancellationToken));
                source.Position = 0;
                var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(source.SafeFileHandle)).ToUnixTimeSeconds();
                State.Queue(path, "Upload", sourceHash, modified: modified);
                return (sourceHash, null, source, modified);
            }
            using (disk)
            {
                ProgressChanged?.Invoke($"Preparing upload: {path}");
                await using var destination = new FileStream(payload, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await source.CopyToAsync(destination, cancellationToken);
                destination.Flush(true);
                File.SetLastWriteTimeUtc(destination.SafeFileHandle, File.GetLastWriteTimeUtc(source.SafeFileHandle));
            }
            await source.DisposeAsync();
            await using var staged = File.OpenRead(payload);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(staged, cancellationToken));
            var stagedModified = new DateTimeOffset(File.GetLastWriteTimeUtc(staged.SafeFileHandle)).ToUnixTimeSeconds();
            complete = true;
            State.Queue(path, "Upload", hash, payload, stagedModified);
            return (hash, payload, null, stagedModified);
        }
        catch
        {
            // Keep a complete payload if its database commit fails; startup archives unreferenced uploads.
            await source.DisposeAsync();
            if (snapshot && !complete)
                transfers.DeleteSnapshot(payload);
            throw;
        }
    }

    private void RetireSnapshot(string path, PendingChange change, string? confirmedHash)
    {
        if (change.Payload is null)
            return;
        if (change.Hash == confirmedHash || !File.Exists(change.Payload))
            transfers.DeleteSnapshot(change.Payload);
        else
        {
            // A superseded or unconfirmed revision may be the only remaining copy of those bytes.
            var recovery = Path.Combine(StateDirectory, "recovery", "pending-" + Guid.NewGuid(), path);
            Directory.CreateDirectory(Path.GetDirectoryName(recovery)!);
            File.Move(change.Payload, recovery);
            transfers.ForgetSnapshot(change.Payload);
        }
    }

    private async Task<long?> RepairModifiedAsync(string path, string hash, DateTimeOffset? modified,
        CancellationToken cancellationToken, long? expectedModified)
    {
        var filename = GetLocalPath(path);
        if (modified is null || hash.StartsWith("cloud:", StringComparison.Ordinal) || cloud?.Inspect(filename).IsPartial == true)
            return expectedModified;
        var observed = new DateTimeOffset(File.GetLastWriteTimeUtc(filename)).ToUnixTimeSeconds();
        // A date edit made after scanning/staging is another local revision, even if its bytes are identical.
        if (expectedModified is not null && observed != expectedModified)
            return expectedModified;
        if (File.GetLastWriteTimeUtc(filename) == modified.Value.UtcDateTime)
            return observed;
        // Keep the verified file open against writes and replacement until its metadata has been updated.
        using var handle = OperatingSystem.IsWindows()
            ? CreateFileW(filename.StartsWith(@"\\?\", StringComparison.Ordinal) ? filename :
                filename.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + filename[2..] : @"\\?\" + filename,
                0x80000100 /* GENERIC_READ | FILE_WRITE_ATTRIBUTES */, FileShare.Read,
                IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero)
            : File.OpenHandle(filename, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        if (handle.IsInvalid)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        await using var source = new FileStream(handle, FileAccess.Read);
        if (Convert.ToHexString(await SHA256.HashDataAsync(source, cancellationToken)) != hash ||
            new DateTimeOffset(File.GetLastWriteTimeUtc(handle)).ToUnixTimeSeconds() != observed)
            return expectedModified;
        File.SetLastWriteTimeUtc(handle, modified.Value.UtcDateTime);
        return modified.Value.ToUnixTimeSeconds();
    }

    public async Task<SyncResult> SyncOnceAsync(CancellationToken cancellationToken = default,
        IReadOnlySet<string>? changes = null, CancellationToken interruptListing = default, bool backgroundPoll = false,
        IReadOnlyDictionary<string, string>? renames = null, bool retryVerification = false, bool respectRetryDelay = false)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            SyncState.CheckStorage(StateDirectory);
            transfers.CheckFreeSpace(LocalFolder);
            var excluded = this.excluded;
            var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // A watcher pass visits changed subtrees and the chain of folders leading to each one.
            var ancestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (changes is not null)
                foreach (var path in changes)
                    for (var i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
                    {
                        if (changes.Contains(path[..i]))
                            break;
                        ancestors.Add(path[..i]);
                    }

            bool Included(string path)
            {
                if (changes is null || ancestors.Contains(path) || changes.Contains(path))
                    return true;
                for (var i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
                    if (changes.Contains(path[..i]))
                        return true;
                return false;
            }

            var files = State.ReadFiles();
            var directories = State.ReadDirectories();
            var pending = State.ReadPending();
            var retries = State.ReadRetries();
            var observations = State.ReadObservations();
            var blocked = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            var local = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var localModified = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var localDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var folders = new Stack<string>();
            folders.Push(LocalFolder);
            while (folders.TryPop(out var folder))
                foreach (var filename in Directory.EnumerateFileSystemEntries(folder))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var path = Path.GetRelativePath(LocalFolder, filename).Replace('\\', '/');
                    if (excluded.IsMatch(path) || !Included(path))
                        continue;
                    var attributes = File.GetAttributes(filename);
                    var cloudInfo = cloud?.Inspect(filename) ?? default;
                    if ((attributes & FileAttributes.ReparsePoint) != 0 && !cloudInfo.IsPlaceholder)
                    {
                        skipped.Add(path);
                        continue;
                    }
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (!localDirectories.Add(path))
                            throw new IOException($"Local directory names collide on Windows: {path}");
                        folders.Push(filename);
                        continue;
                    }
                    ProgressChanged?.Invoke($"Checking local files ({local.Count + blocked.Count + 1:N0}): {path}");
                    try
                    {
                        if (cloudInfo.IsPinned && cloudInfo.IsPartial)
                            cloud!.KeepLocal(filename);
                        localModified[path] = new DateTimeOffset(File.GetLastWriteTimeUtc(filename)).ToUnixTimeSeconds();
                        if (cloudInfo.IsPlaceholder && cloudInfo.IsInSync && files.TryGetValue(path, out var baseline))
                        {
                            local.Add(path, baseline.Hash);
                            continue;
                        }
                        await using var stream = new FileStream(filename, FileMode.Open,
                            FileAccess.Read, FileShare.Read);
                        var existing = files.GetValueOrDefault(path);
                        var ticks = File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks;
                        var mayReuse = changes is null && !retryVerification && (backgroundPoll && existing is not null ||
                            respectRetryDelay && existing is null && retries.ContainsKey(path));
                        var id = existing is not null || mayReuse ? LocalFileId(path) : null;
                        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        if (mayReuse && id is not null &&
                            observations.TryGetValue(path, out var observed) &&
                            observed.Hash == (existing?.Hash ?? pending.GetValueOrDefault(path)?.Hash) &&
                            observed.Length == stream.Length && observed.Ticks == ticks && observed.FileId == id &&
                            observed.CheckedAt > now - 86_400_000 && observed.CheckedAt <= now)
                            local.Add(path, observed.Hash);
                        else if (existing is null)
                            local.Add(path, UnhashedLocal); // Read new backlog files only when a transfer starts.
                        else
                        {
                            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
                            local.Add(path, hash);
                            State.Observe(path, new LocalObservation(stream.Length, ticks, id, hash,
                                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                        }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                        System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException)
                    {
                        // An unreadable file is neither absent nor safe to overwrite.
                        blocked.TryAdd(path, 0);
                        DeferFile(path, error);
                    }
                }

            // A skipped link is an exclusion, not a local deletion. Keep its remote files and pending work intact.
            if (skipped.Count != 0)
                excluded = new Regex(excluded + "|^(?:" + string.Join('|', skipped.Order(StringComparer.OrdinalIgnoreCase)
                    .Select(Regex.Escape)) + ")(?:/|$)", excluded.Options);

            // Windows also reports our own downloads, placeholder creation and deletions.
            // Compare against the committed baseline before scheduling any DAV requests for those events.
            var idle = blocked.Count == 0 && !pending.Keys.Any(Included) &&
                localDirectories.SetEquals(directories.Where(p => Included(p) && !excluded.IsMatch(p))) &&
                local.All(p => files.GetValueOrDefault(p.Key) is { } file && file.Hash == p.Value &&
                    (file.Modified is null || file.Modified == localModified[p.Key])) &&
                !files.Keys.Any(p => Included(p) && !excluded.IsMatch(p) && !local.ContainsKey(p));
            if (idle && changes is not null)
                return new SyncResult(0, 0, 0, 0, 0);

            // Capture local intent before contacting the server. Upload payloads are immutable, durable snapshots.
            foreach (var path in local.Keys.Union(files.Keys, StringComparer.OrdinalIgnoreCase)
                .Union(pending.Keys, StringComparer.OrdinalIgnoreCase).ToArray())
            {
                if (excluded.IsMatch(path) || !Included(path) || blocked.ContainsKey(path))
                    continue;
                ProgressChanged?.Invoke($"Checking local changes: {path}");
                var previous = files.GetValueOrDefault(path);
                var change = pending.GetValueOrDefault(path);
                var dateChanged = previous?.Modified is not null && localModified.TryGetValue(path, out var date) &&
                    previous.Modified != date;
                if (local.GetValueOrDefault(path) == UnhashedLocal)
                {
                    // Preserve existing retry hashes and payloads until this file's worker reads its current bytes.
                    if (change is null or { Kind: "ReadLocal", Payload: null })
                        State.Queue(path, "Upload");
                    continue;
                }
                if (!local.TryGetValue(path, out var hash))
                {
                    // A lost PUT response can leave the staged version on the server without a baseline.
                    if (change?.Kind is "Uploading" or "DeleteRemote")
                        State.Queue(path, "DeleteRemote", change.Hash, change.Payload, change.Modified);
                    else if (previous is not null)
                        State.Queue(path, "DeleteRemote", payload: change?.Payload);
                }
                else if (change is { Kind: "Uploading" or "DeleteRemote", Hash: not null } &&
                    (change.Hash != hash || change.Modified is not null && change.Modified != localModified[path]))
                    continue; // Verify the previous PUT before replacing its snapshot, including a local undo.
                else if ((hash != previous?.Hash || dateChanged) && (change?.Kind is not ("Upload" or "Uploading") || change.Hash != hash ||
                    change.Payload is null || !File.Exists(change.Payload)))
                {
                    // Queue intent durably; create the immutable copy only when this file starts transferring.
                    if (change?.Payload is null)
                        State.Queue(path, "Upload", hash, modified: localModified[path]);
                }
                else if (hash == previous?.Hash && !dateChanged && change?.Kind is "Upload" or "Uploading" or "DeleteRemote")
                {
                    State.Complete(path, previous.Hash, previous.ETag, LocalFileId(path), localModified[path]);
                    RetireSnapshot(path, change, previous.Hash);
                }
            }
            pending = State.ReadPending();

            Dictionary<string, RemoteEntry> remoteEntries;
            try
            {
                ProgressChanged?.Invoke("Checking server folders");
                var previousListing = State.ReadRemoteListing(excluded.ToString());
                using var discovery = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, interruptListing);
                List<string>? probe = null;
                if (backgroundPoll && changes is null && idle && localDirectories.Count > 64 &&
                    previousListing is not null && previousListing.Entries.Count == local.Count + localDirectories.Count &&
                    previousListing.Entries.Values.All(e => e.IsDirectory ? localDirectories.Contains(e.Path) :
                        e.ETag is not null && !e.ETag.StartsWith("W/", StringComparison.Ordinal) &&
                        local.ContainsKey(e.Path) && files[e.Path].ETag == e.ETag))
                {
                    // Check the root every time and every other collection within four idle polls.
                    var count = Math.Max(64, (localDirectories.Count + 3) / 4);
                    probe = ["", .. previousListing.Entries.Values.Where(e => e.IsDirectory)
                        .Select(e => e.Path).Order(StringComparer.Ordinal).Skip(pollOffset).Take(count)];
                }
                RemoteListing listing;
                try
                {
                    listing = await remote.ListAsync(excluded, discovery.Token, previousListing,
                        changes is null ? null : Included, probe);
                }
                catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
                {
                    // A child may have disappeared after listing its parent. Recheck from the root once.
                    listing = await remote.ListAsync(excluded, discovery.Token, previousListing,
                        changes is null ? null : Included);
                }
                SyncState.CheckStorage(StateDirectory);
                // Never advance a collection token with only a subset of its children.
                if (changes is null)
                    State.SaveRemoteListing(listing, excluded.ToString(), previousListing);
                if (probe is not null && ReferenceEquals(listing.Entries, previousListing!.Entries))
                {
                    pollOffset += probe.Count - 1;
                    if (pollOffset >= localDirectories.Count)
                        pollOffset = 0;
                    return new SyncResult(0, 0, 0, 0, 0);
                }
                pollOffset = 0;
                remoteEntries = listing.Entries;
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
                !interruptListing.IsCancellationRequested)
            {
                foreach (var path in pending.Keys.Where(p => !excluded.IsMatch(p) && Included(p)))
                    State.RecordFailure(path, error.Message);
                throw;
            }

            string RemotePath(string path)
            {
                if (remoteEntries.TryGetValue(path, out var existing))
                    return existing.Path;
                var slash = path.LastIndexOf('/');
                return slash >= 0 && remoteEntries.TryGetValue(path[..slash], out var parent)
                    ? parent.Path + path[slash..] : path;
            }

            // A new child or a file edit wins over a concurrent deletion of its parent.
            var allDirectories = localDirectories.Union(remoteEntries.Values.Where(e => e.IsDirectory)
                .Select(e => e.Path), StringComparer.OrdinalIgnoreCase)
                .Union(directories.Where(p => Included(p) && !excluded.IsMatch(p)), StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p.Length).ToArray();
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in allDirectories)
            {
                if (files.ContainsKey(path) || local.ContainsKey(path) ||
                    remoteEntries.TryGetValue(path, out var item) && !item.IsDirectory)
                    throw new IOException($"File/directory type conflict requires manual resolution: {path}");
                if (!directories.Contains(path) || localDirectories.Contains(path) && remoteEntries.ContainsKey(path))
                    keep.Add(path);
            }
            var edits = local.Where(p => files.GetValueOrDefault(p.Key)?.Hash != p.Value).Select(p => p.Key)
                .Concat(remoteEntries.Values.Where(e => !e.IsDirectory &&
                    pending.GetValueOrDefault(e.Path) is not { Kind: "DeleteRemote", Hash: not null } &&
                    (!files.TryGetValue(e.Path, out var old) || old.ETag != e.ETag)).Select(e => e.Path));
            foreach (var path in edits.Concat(skipped).Concat(allDirectories.Reverse().Where(keep.Contains)))
            {
                var slash = path.LastIndexOf('/');
                if (slash >= 0)
                    keep.Add(path[..slash]);
            }

            foreach (var path in allDirectories.Where(keep.Contains))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var filename = GetLocalPath(path);
                if (localDirectories.Contains(path) && !Directory.Exists(filename))
                    throw new IOException($"Local folder changed during synchronization: {path}");
                if (!remoteEntries.ContainsKey(path))
                {
                    var created = RemotePath(path);
                    await remote.CreateDirectoryAsync(created, cancellationToken);
                    remoteEntries.Add(created, new RemoteEntry(created, true, null));
                    log?.Invoke($"Created remotely: {path}");
                }
                if (cloud is not null)
                    cloud.PublishDirectory(RemotePath(path));
                else if (!localDirectories.Contains(path))
                    Directory.CreateDirectory(filename);
                if (!localDirectories.Contains(path))
                    log?.Invoke($"Created locally: {path}");
                if (!directories.Contains(path))
                    State.SetDirectory(path, true);
            }

            var movesToCheck = State.ReadMoves().ToList();
            if (moveSupported)
            {
                var missingIds = files.Values.Where(p => p.FileId is not null && !local.ContainsKey(p.Path) &&
                        !excluded.IsMatch(p.Path)).GroupBy(p => p.FileId!).Where(g => g.Count() == 1)
                    .ToDictionary(g => g.Key, g => g.Single());
                foreach (var target in local.Keys.Where(p => !files.ContainsKey(p) && !remoteEntries.ContainsKey(p)).ToArray())
                {
                    if (movesToCheck.Any(m => m.Target.Equals(target, StringComparison.OrdinalIgnoreCase)) ||
                        pending.GetValueOrDefault(target)?.Payload is not null ||
                        cloud?.Inspect(GetLocalPath(target)).IsPartial == true ||
                        LocalFileId(target) is not { } id || !missingIds.TryGetValue(id, out var source) ||
                        source.ETag is null || source.ETag.StartsWith("W/", StringComparison.Ordinal) ||
                        source.Hash.StartsWith("cloud:", StringComparison.Ordinal) ||
                        remoteEntries.GetValueOrDefault(source.Path)?.ETag != source.ETag ||
                        pending.GetValueOrDefault(source.Path) is { Payload: not null } ||
                        source.Modified != localModified[target])
                        continue;
                    await using var stream = new FileStream(GetLocalPath(target), FileMode.Open, FileAccess.Read, FileShare.Read);
                    var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
                    local[target] = hash;
                    if (hash != source.Hash)
                        continue;
                    var move = new FileMove(source.Path, target, hash, source.ETag, id, source.Modified);
                    State.QueueMove(move);
                    movesToCheck.Add(move);
                }
            }
            foreach (var move in movesToCheck)
            {
                if (!Included(move.Source) && !Included(move.Target))
                    continue;
                if (respectRetryDelay && !retryVerification && retries.TryGetValue(move.Target, out var moveRetry) &&
                    moveRetry.Revision == "move:" + move.Source + "\n" + move.Target &&
                    (moveRetry.NextAttempt is null || moveRetry.NextAttempt > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                {
                    blocked.TryAdd(move.Source, 0);
                    blocked.TryAdd(move.Target, 0);
                    continue;
                }
                try
                {
                    var source = await remote.StatAsync(move.Source, cancellationToken);
                    var target = await remote.StatAsync(move.Target, cancellationToken);
                    if (source is not null && source.ETag == move.ETag && target is null &&
                        local.ContainsKey(move.Target) && LocalFileId(move.Target) == move.FileId)
                    {
                        await using var stream = new FileStream(GetLocalPath(move.Target), FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)) != move.Hash)
                        {
                            State.FinishMove(move, null, false);
                            continue;
                        }
                        await remote.MoveAsync(move.Source, move.Target, move.ETag, cancellationToken);
                        target = await remote.StatAsync(move.Target, cancellationToken);
                    }
                    else if (source is not null || target is null || target.IsDirectory ||
                        (await remote.HashAsync(move.Target, target.ETag, cancellationToken)).Hash != move.Hash)
                    {
                        State.FinishMove(move, null, false);
                        continue;
                    }
                    if (target is null || target.IsDirectory)
                        throw new IOException("Cannot confirm the renamed remote file.");
                    State.FinishMove(move, target.ETag, true);
                    files.Remove(move.Source);
                    files[move.Target] = new SyncedFile(move.Target, move.Hash, target.ETag, move.FileId, move.Modified);
                    pending.Remove(move.Source);
                    pending.Remove(move.Target);
                    remoteEntries.Remove(move.Source);
                    remoteEntries[move.Target] = target;
                    if (local.GetValueOrDefault(move.Target) == UnhashedLocal)
                    {
                        await using var current = new FileStream(GetLocalPath(move.Target), FileMode.Open, FileAccess.Read, FileShare.Read);
                        local[move.Target] = Convert.ToHexString(await SHA256.HashDataAsync(current, cancellationToken));
                    }
                    cloud?.MarkInSync(move.Target, target.ETag, move.Hash, cloud.Inspect(GetLocalPath(move.Target)).IsPinned);
                    log?.Invoke($"Renamed remotely: {move.Source} → {move.Target}");
                }
                catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
                {
                    moveSupported = false;
                    State.FinishMove(move, null, false);
                }
                catch (Exception error) when (error is IOException or HttpRequestException)
                {
                    blocked.TryAdd(move.Source, 0);
                    blocked.TryAdd(move.Target, 0);
                    DeferFile(move.Target, error, "move:" + move.Source + "\n" + move.Target);
                }
            }

            var uploaded = 0;
            var downloaded = 0;
            var deleted = 0;
            var conflicts = 0;
            var failed = blocked.Count;
            var deferDeletes = pending.Values.Any(p => !Included(p.Path) && p.Error is not null && p.Kind != "ReadLocal" &&
                !excluded.IsMatch(p.Path));
            // NTFS file IDs survive renames, edits and restarts. Never infer a rename from equal lengths.
            var unreadableIds = pending.Values.Where(p => p.Kind == "ReadLocal" && !files.ContainsKey(p.Path) &&
                !excluded.IsMatch(p.Path) && File.Exists(GetLocalPath(p.Path))).Select(p => LocalFileId(p.Path)).ToHashSet();
            var protectedSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (renames is not null)
                foreach (var (source, target) in renames)
                    if (blocked.Keys.Any(p => p.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                        p.StartsWith(target + "/", StringComparison.OrdinalIgnoreCase)))
                        protectedSources.Add(source);
            // Process present files before deletions: a rename is copied successfully before its old name is removed.
            var paths = files.Keys.Where(Included).Union(local.Keys, StringComparer.OrdinalIgnoreCase)
                .Union(pending.Keys.Where(Included), StringComparer.OrdinalIgnoreCase)
                .Union(remoteEntries.Values.Where(e => !e.IsDirectory).Select(e => e.Path),
                    StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => files.ContainsKey(p) && (!local.ContainsKey(p) || !remoteEntries.ContainsKey(p)))
                .ThenBy(p => pending.GetValueOrDefault(p)?.Payload is null)
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
            // Approval is attached to each exact deletion, so a partially completed batch can resume after restart.
            var deletionCandidates = paths.Where(p => !excluded.IsMatch(p) && !blocked.ContainsKey(p) && files.TryGetValue(p, out var old) &&
                    (!local.ContainsKey(p) && remoteEntries.TryGetValue(p, out var entry) && old.ETag == entry.ETag ||
                     !remoteEntries.ContainsKey(p) && local.GetValueOrDefault(p) == old.Hash &&
                     (old.Modified is null || old.Modified == localModified.GetValueOrDefault(p))))
                .Select(p => new DeletionCandidate(p, local.ContainsKey(p) ? "local" : "server",
                    files[p].Hash + "\n" + remoteEntries.GetValueOrDefault(p)?.ETag + "\n" + localModified.GetValueOrDefault(p)))
                .Concat(allDirectories.Where(p => !keep.Contains(p) && !ancestors.Contains(p) &&
                        localDirectories.Contains(p) != remoteEntries.ContainsKey(p))
                    .Select(p => new DeletionCandidate(p, localDirectories.Contains(p) ? "local" : "server", "directory")))
                .ToArray();
            var heldDeletions = State.PlanDeletions(deletionCandidates, files.Count + directories.Count, Included);
            foreach (var item in deletionCandidates.Where(p => heldDeletions.Contains(p.Path) && files.ContainsKey(p.Path)))
                State.Queue(item.Path, item.Side == "local" ? "DeleteLocal" : "DeleteRemote",
                    item.Side == "local" ? files[item.Path].Hash : pending.GetValueOrDefault(item.Path)?.Hash,
                    pending.GetValueOrDefault(item.Path)?.Payload, pending.GetValueOrDefault(item.Path)?.Modified);
            async Task ProcessFileAsync(string path, CancellationToken transferToken)
            {
                transferToken.ThrowIfCancellationRequested();
                if (excluded.IsMatch(path) || blocked.ContainsKey(path))
                    return;
                var previous = files.GetValueOrDefault(path);
                var localHash = local.GetValueOrDefault(path);
                var entry = remoteEntries.GetValueOrDefault(path);
                var remotePath = RemotePath(path);
                if (entry?.IsDirectory == true)
                    throw new IOException($"A tracked remote file became a directory: {path}");
                var change = pending.GetValueOrDefault(path);
                var verifyDeletion = localHash is null && change is { Kind: "DeleteRemote", Hash: not null };
                var localChanged = localHash != previous?.Hash || verifyDeletion;
                long? observedModified = localModified.TryGetValue(path, out var stamp) ? stamp : null;
                var dateChanged = previous?.Modified is not null && observedModified is not null &&
                    previous.Modified != observedModified;
                var remoteChanged = previous is null ? entry is not null : entry is null || entry.ETag != previous.ETag;
                var revision = localHash + "\n" + observedModified + "\n" + entry?.ETag;
                if (heldDeletions.Contains(path))
                    return;
                var temporary = Path.Combine(StateDirectory, "transfers",
                    Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path.ToUpperInvariant()))) + ".part");
                DownloadedFile? content = null;
                FileStream? directSource = null;
                try
                {
                    if (localHash == UnhashedLocal)
                    {
                        ProgressChanged?.Invoke($"Checking file contents: {path}");
                        await using var current = new FileStream(GetLocalPath(path), FileMode.Open,
                            FileAccess.Read, FileShare.Read);
                        localHash = Convert.ToHexString(await SHA256.HashDataAsync(current, transferToken));
                        State.Observe(path, new LocalObservation(current.Length, File.GetLastWriteTimeUtc(current.SafeFileHandle).Ticks,
                            LocalFileId(path), localHash, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                    }
                    // Retry identity uses actual bytes, never the discovery marker for an untracked file.
                    revision = localHash + "\n" + observedModified + "\n" + entry?.ETag;
                    if (respectRetryDelay && !retryVerification && retries.TryGetValue(path, out var retry) &&
                        retry.Revision == revision && (retry.NextAttempt is null || retry.NextAttempt > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                    {
                        deferDeletes = true;
                        return;
                    }
                    // Hold a failed content check until explicit retry or a local edit, avoiding repeated conflict copies.
                    if (change is { Kind: "VerificationFailed" } && localHash == change.Hash && !retryVerification &&
                        (change.Modified is null || change.Modified == observedModified))
                    {
                        blocked.TryAdd(path, 0);
                        Interlocked.Increment(ref failed);
                        deferDeletes = true;
                        return;
                    }
                    var cloudInfo = cloud?.Inspect(GetLocalPath(path)) ?? default;
                    if (dateChanged && !cloudInfo.IsPartial && localHash?.StartsWith("cloud:", StringComparison.Ordinal) == true)
                    {
                        await using var cached = File.OpenRead(GetLocalPath(path));
                        localHash = Convert.ToHexString(await SHA256.HashDataAsync(cached, transferToken));
                        previous = previous! with { Hash = localHash };
                    }
                    if (localHash is not null && change is { Kind: "Uploading" or "DeleteRemote", Hash: not null } &&
                        (localHash != change.Hash || change.Modified is not null && observedModified != change.Modified))
                    {
                        if (entry is not null)
                        {
                            content = await remote.DownloadAsync(remotePath, temporary, entry.ETag, transferToken,
                                expectedLength: entry.Length, resume: true);
                            if (content.Hash == change.Hash)
                            {
                                // The server accepted our earlier PUT. The current local revision supersedes it.
                                State.Complete(path, content.Hash, content.ETag, LocalFileId(path), change.Modified);
                                localChanged = true;
                                remoteChanged = false;
                            }
                            else
                                remoteChanged = content.Hash != previous?.Hash;
                        }
                        if (localChanged && (!remoteChanged || entry is null))
                        {
                            if (change.Payload is not null)
                                RetireSnapshot(path, change, content?.Hash ?? previous?.Hash);
                            var staged = await StageUploadAsync(path, transferToken);
                            directSource = staged.Source;
                            change = change with { Hash = localHash = staged.Hash, Payload = staged.Payload,
                                Modified = staged.Modified };
                        }
                    }
                    if (entry is not null && remoteChanged && !localChanged && cloud is not null &&
                        (!dateChanged || cloudInfo.IsPartial))
                    {
                        State.Queue(path, "Download", localHash, change?.Payload, change?.Modified);
                        if (cloud.Publish(remotePath, entry))
                        {
                            State.Complete(path, "cloud:" + entry.ETag, entry.ETag, LocalFileId(path),
                                new DateTimeOffset(File.GetLastWriteTimeUtc(GetLocalPath(path))).ToUnixTimeSeconds());
                            if (change?.Payload is not null)
                                RetireSnapshot(path, change, previous?.Hash);
                            log?.Invoke($"Available on demand: {path}");
                            return;
                        }
                    }
                    if (entry is not null && verifyDeletion)
                    {
                        content = await remote.DownloadAsync(remotePath, temporary, entry.ETag, transferToken,
                            expectedLength: entry.Length, resume: true);
                        // A failed first PUT may never have reached the server. Equal bytes do not prove ownership.
                        remoteChanged = previous is null || content.Hash != change!.Hash && content.Hash != previous.Hash;
                    }
                    else if (content is null && entry is not null && (entry.ETag is null ||
                        entry.ETag.StartsWith("W/", StringComparison.Ordinal) ||
                        remoteChanged && localHash is not null && (localChanged || dateChanged) && previous is not null))
                    {
                        // A remote touch can change a strong ETag without changing the synchronized bytes.
                        State.Queue(path, localChanged || dateChanged ? "Reconcile" : "Download", localHash,
                            change?.Payload, change?.Modified);
                        content = await remote.DownloadAsync(remotePath, temporary, entry.ETag, transferToken,
                            expectedLength: entry.Length, resume: true);
                        remoteChanged = content.Hash != previous?.Hash;
                    }
                    if (dateChanged && !localChanged && entry is not null && entry.Modified?.ToUnixTimeSeconds() == observedModified &&
                        (content?.Hash == localHash || !remoteChanged && entry.ETag is not null &&
                            !entry.ETag.StartsWith("W/", StringComparison.Ordinal)))
                        dateChanged = false; // A lost response may have already committed this timestamp.
                    if (!localChanged && !remoteChanged && !dateChanged)
                    {
                        if (entry is not null)
                        {
                            observedModified = await RepairModifiedAsync(path, previous!.Hash, content?.Modified ??
                                (entry.ETag is not null && !entry.ETag.StartsWith("W/", StringComparison.Ordinal) ? entry.Modified : null),
                                transferToken, observedModified);
                            cloud?.MarkInSync(remotePath, entry.ETag, previous!.Hash, cloudInfo.IsPinned);
                        }
                        if (change is not null || content is not null || previous is { Modified: null } ||
                            previous?.Modified != observedModified || previous is { FileId: null } && OperatingSystem.IsWindows())
                            State.Complete(path, previous?.Hash, content?.ETag ?? previous?.ETag,
                                previous is null ? null : LocalFileId(path), observedModified);
                        if (change?.Payload is not null)
                            RetireSnapshot(path, change, previous?.Hash);
                        return;
                    }
                    if (entry is null && localHash is null)
                    {
                        State.Complete(path, null, null);
                        if (change?.Payload is not null)
                            RetireSnapshot(path, change, previous?.Hash);
                        return;
                    }
                    if (entry is not null && remoteChanged)
                    {
                        State.Queue(path, localChanged ? "Reconcile" : "Download", localHash, change?.Payload, change?.Modified);
                        var previousHash = previous?.Hash;
                        if (previousHash?.StartsWith("cloud:", StringComparison.Ordinal) == true &&
                            cloudInfo.IsInSync && !cloudInfo.IsPartial)
                        {
                            await using var cached = File.OpenRead(GetLocalPath(path));
                            previousHash = Convert.ToHexString(await SHA256.HashDataAsync(cached, transferToken));
                        }
                        content ??= await remote.DownloadAsync(remotePath, temporary, entry.ETag, transferToken,
                            expectedLength: entry.Length, resume: true);
                        var downloadedModified = new DateTimeOffset(File.GetLastWriteTimeUtc(content.Filename)).ToUnixTimeSeconds();
                        if (localHash != content.Hash)
                        {
                            var filename = GetLocalPath(path);
                            Directory.CreateDirectory(Path.GetDirectoryName(filename)!);
                            if (localHash is null)
                                for (var i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
                                    lock (keep) keep.Add(path[..i]);
                            if (File.Exists(filename))
                            {
                                SyncState.CheckStorage(StateDirectory);
                                var backup = Path.Combine(StateDirectory, "recovery", Guid.NewGuid().ToString(), path);
                                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                                // Atomic replacement retains the actual old bytes, even if an editor saved during GET.
                                File.Replace(content.Filename, filename, backup);
                                await using var old = File.OpenRead(backup);
                                if (Convert.ToHexString(await SHA256.HashDataAsync(old, transferToken)) !=
                                    previousHash)
                                {
                                    var original = Regex.Replace(Path.GetFileName(filename),
                                        @"(?: \(conflict (?:[0-9a-f]{32}|\d+)\))+(?=\.[^.]+$|$)|(?:\.conflict(?:\.\d+)?)+(?=\.[^.]+$|$)",
                                        "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                                    for (var index = 1; ; index++)
                                    {
                                        var conflict = Path.Combine(Path.GetDirectoryName(filename)!,
                                            Path.GetFileNameWithoutExtension(original) + ".conflict" +
                                            (index == 1 ? "" : "." + index) + Path.GetExtension(original));
                                        if (remoteEntries.ContainsKey(Path.GetRelativePath(LocalFolder, conflict)
                                            .Replace('\\', '/')) || File.Exists(conflict) || Directory.Exists(conflict))
                                            continue;
                                        try
                                        {
                                            using var disk = transfers.ReserveDisk(conflict, new FileInfo(backup).Length);
                                            File.Copy(backup, conflict);
                                        }
                                        catch (IOException) when (File.Exists(conflict) || Directory.Exists(conflict))
                                        {
                                            continue;
                                        }
                                        Interlocked.Increment(ref conflicts);
                                        log?.Invoke($"Conflict preserved: {Path.GetRelativePath(LocalFolder, conflict)}");
                                        break;
                                    }
                                }
                            }
                            else
                                File.Move(content.Filename, filename);
                            Interlocked.Increment(ref downloaded);
                            log?.Invoke($"Downloaded: {path}");
                        }
                        observedModified = await RepairModifiedAsync(path, content.Hash, content.Modified ??
                            (content.ETag == entry.ETag && entry.ETag is not null &&
                                !entry.ETag.StartsWith("W/", StringComparison.Ordinal) ? entry.Modified : null), transferToken,
                            localHash == content.Hash ? observedModified : downloadedModified);
                        State.Complete(path, content.Hash, content.ETag, LocalFileId(path), observedModified);
                        cloud?.MarkInSync(remotePath, content.ETag, content.Hash, cloudInfo.IsPinned);
                    }
                    else if (localHash is not null && (localChanged || dateChanged))
                    {
                        if (directSource is null && (change?.Payload is null || change.Kind == "Reconcile" ||
                            change.Hash != localHash || !File.Exists(change.Payload) ||
                            new DateTimeOffset(File.GetLastWriteTimeUtc(change.Payload)).ToUnixTimeSeconds() != observedModified))
                        {
                            if (change is not null)
                                RetireSnapshot(path, change, previous?.Hash);
                            var staged = await StageUploadAsync(path, transferToken);
                            directSource = staged.Source;
                            change = new PendingChange(path, "Upload", localHash = staged.Hash, staged.Payload, 0, null, staged.Modified);
                        }
                        await using var source = directSource ?? File.OpenRead(change!.Payload!);
                        if (directSource is null &&
                            Convert.ToHexString(await SHA256.HashDataAsync(source, transferToken)) != localHash)
                        {
                            State.Queue(path, "Reconcile", localHash, change!.Payload);
                            throw new IOException("Upload snapshot damaged. Retrying from the local file.");
                        }
                        source.Position = 0;
                        var uploadedModified = new DateTimeOffset(File.GetLastWriteTimeUtc(source.SafeFileHandle)).ToUnixTimeSeconds();
                        State.Queue(path, "Uploading", localHash, change!.Payload, uploadedModified);
                        UploadedFile uploadedFile;
                        try
                        {
                            uploadedFile = await remote.UploadAsync(remotePath, source, entry?.ETag,
                                entry is not null, transferToken, File.GetLastWriteTimeUtc(source.SafeFileHandle));
                        }
                        catch (HttpRequestException error) when (error.StatusCode is not null)
                        {
                            // An explicit rejection is not an ambiguous transport failure.
                            State.Queue(path, "Upload", localHash, change.Payload, uploadedModified);
                            throw;
                        }
                        if (content is not null)
                            File.Delete(temporary);
                        if (uploadedFile.Checksum is not null && uploadedFile.Checksum != localHash)
                        {
                            State.Queue(path, "VerificationFailed", localHash, change.Payload, uploadedModified);
                            throw new IOException("Upload verification failed: server checksum differs. Pending bytes are retained; Sync now retries.");
                        }
                        if (verifyUploads && uploadedFile.Checksum is null || uploadedFile.ETag is null ||
                            uploadedFile.ETag.StartsWith("W/", StringComparison.Ordinal))
                        {
                            var verified = await remote.HashAsync(remotePath, uploadedFile.ETag, transferToken);
                            content = new DownloadedFile(temporary, verified.Hash, verified.ETag, verified.Modified);
                        }
                        else
                            content = new DownloadedFile(temporary, localHash,
                                uploadedFile.ETag, uploadedFile.Modified);
                        if (content.Hash != localHash)
                        {
                            State.Queue(path, "VerificationFailed", localHash, change.Payload, uploadedModified);
                            throw new IOException("Upload verification failed: server bytes differ. Pending bytes are retained; Sync now retries.");
                        }
                        await source.DisposeAsync();
                        directSource = null;
                        // The confirmed remote version survives a deferred local metadata update.
                        State.Complete(path, localHash, content.ETag, LocalFileId(path), uploadedModified);
                        var repairedModified = await RepairModifiedAsync(path, localHash, content.Modified, transferToken, uploadedModified);
                        if (repairedModified != uploadedModified)
                            State.Complete(path, localHash, content.ETag, LocalFileId(path), repairedModified);
                        cloud?.MarkInSync(remotePath, content.ETag, localHash, cloudInfo.IsPinned);
                        Interlocked.Increment(ref uploaded);
                        log?.Invoke($"Uploaded: {path}");
                    }
                    else if (localHash is null)
                    {
                        if (deferDeletes || protectedSources.Any(p => path.Equals(p, StringComparison.OrdinalIgnoreCase) ||
                            path.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase)) || unreadableIds.Count != 0 &&
                            (previous?.FileId is null || unreadableIds.Contains(null) || unreadableIds.Contains(previous.FileId)))
                        {
                            blocked.TryAdd(path, 0);
                            return;
                        }
                        if (File.Exists(GetLocalPath(path)))
                            throw new IOException("Local file was recreated; deletion is deferred.");
                        await remote.DeleteAsync(remotePath, entry!.ETag, transferToken);
                        State.Complete(path, null, null);
                        Interlocked.Increment(ref deleted);
                        log?.Invoke($"Deleted remotely: {path}");
                    }
                    else
                    {
                        State.Queue(path, "DeleteLocal", localHash);
                        if (deferDeletes)
                            return;
                        var filename = GetLocalPath(path);
                        var backup = Path.Combine(StateDirectory, "recovery", Guid.NewGuid().ToString(), path);
                        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                        if (cloud?.DeleteInSync(path, backup) == true)
                        {
                            State.Complete(path, null, null);
                            Interlocked.Increment(ref deleted);
                            log?.Invoke($"Removed synchronized cloud file: {path}");
                            return;
                        }
                        if (File.Exists(filename))
                        {
                            File.Move(filename, backup);
                            string oldHash;
                            await using (var old = File.OpenRead(backup))
                                oldHash = Convert.ToHexString(await SHA256.HashDataAsync(old, transferToken));
                            if (oldHash != previous!.Hash)
                            {
                                File.Move(backup, filename);
                                throw new IOException("The local file changed; remote deletion was not applied.");
                            }
                        }
                        State.Complete(path, null, null);
                        Interlocked.Increment(ref deleted);
                        log?.Invoke($"Deleted locally (retained in recovery): {path}");
                    }
                    if (change?.Payload is not null)
                        RetireSnapshot(path, change, content?.Hash ?? previous?.Hash);
                }
                catch (Exception error) when (error is IOException or HttpRequestException or
                    UnauthorizedAccessException or System.ComponentModel.Win32Exception or
                    System.Runtime.InteropServices.COMException ||
                    error is OperationCanceledException && !transferToken.IsCancellationRequested)
                {
                    if (TransferPolicy.IsDiskFull(error))
                        throw;
                    DeferFile(path, error, revision);
                    blocked.TryAdd(path, 0);
                    if (localHash is not null && localChanged || entry is not null && remoteChanged)
                        deferDeletes = true;
                    Interlocked.Increment(ref failed);
                }
                finally
                {
                    if (directSource is not null)
                        await directSource.DisposeAsync();
                    if (content is not null || entry is null)
                    {
                        File.Delete(temporary);
                        File.Delete(temporary + ".resume");
                    }
                }
            }
            var deletions = paths.Where(p => files.ContainsKey(p) &&
                (!local.ContainsKey(p) || !remoteEntries.ContainsKey(p))).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var ordered = paths.Where(p => !deletions.Contains(p)).OrderBy(p => local.ContainsKey(p) ?
                new FileInfo(GetLocalPath(p)).Length : remoteEntries.GetValueOrDefault(p)?.Length ?? 0).ToArray();
            var fairPaths = new List<string>(ordered.Length);
            // Admit a large file every fourth selection; small work remains responsive without starving large files.
            for (int first = 0, last = ordered.Length - 1; first <= last;)
                fairPaths.Add(fairPaths.Count % 4 == 3 ? ordered[last--] : ordered[first++]);
            ProgressChanged?.Invoke("Synchronizing files");
            await Parallel.ForEachAsync(fairPaths, new ParallelOptions
            {
                MaxDegreeOfParallelism = transfers.MaximumTransfers,
                CancellationToken = cancellationToken
            }, async (path, token) =>
            {
                // Shared slots keep other connections and Explorer downloads within the same transfer limit.
                using var slot = await transfers.EnterAsync(token);
                await ProcessFileAsync(path, token);
            });
            foreach (var path in paths.Where(deletions.Contains))
            {
                using var slot = await transfers.EnterAsync(cancellationToken);
                await ProcessFileAsync(path, cancellationToken);
            }
            // Remove children first. A failed transfer must never erase the old side of a rename.
            if (!deferDeletes)
                foreach (var path in allDirectories.Reverse())
                {
                    if (keep.Contains(path) || ancestors.Contains(path) || protectedSources.Contains(path) || heldDeletions.Contains(path) ||
                        blocked.Keys.Any(p => p.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    cancellationToken.ThrowIfCancellationRequested();
                    var filename = GetLocalPath(path);
                    if (remoteEntries.TryGetValue(path, out var directory))
                    {
                        if (Directory.Exists(filename) || File.Exists(filename))
                            throw new IOException($"Local folder was recreated: {path}");
                        await remote.DeleteEmptyDirectoryAsync(directory.Path, cancellationToken);
                        log?.Invoke($"Deleted remotely: {path}/");
                    }
                    else if (localDirectories.Contains(path))
                    {
                        Directory.Delete(filename, recursive: false);
                        log?.Invoke($"Deleted locally: {path}/");
                    }
                    State.SetDirectory(path, false);
                }
            return new SyncResult(uploaded, downloaded, deleted, conflicts, failed);
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose()
    {
        State.Dispose();
        transfers.UnregisterSnapshots(Path.Combine(StateDirectory, "transfers"));
        folderLock.Dispose();
        gate.Dispose();
    }
}
