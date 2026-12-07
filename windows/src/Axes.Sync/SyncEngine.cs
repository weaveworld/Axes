using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Axes.Sync;

public sealed class SyncEngine : IDisposable
{
    private readonly WebDavClient remote;
    private readonly Regex excluded;
    private readonly Action<string>? log;
    private readonly ICloudFiles? cloud;
    private readonly FileStream folderLock;
    private readonly SemaphoreSlim gate = new(1, 1);
    public string LocalFolder { get; }
    public string StateDirectory { get; }
    public SyncState State { get; }

    public SyncEngine(string localFolder, WebDavClient remote, IEnumerable<string>? excludedPaths = null,
        Action<string>? log = null, ICloudFiles? cloud = null)
    {
        LocalFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localFolder));
        this.remote = remote;
        this.log = log;
        this.cloud = cloud;
        excluded = new Regex("^(?:" + string.Join('|', (excludedPaths ?? []).Prepend(".axes-sync")
            .Select(p => Regex.Escape(p.Replace('\\', '/').Trim('/')))) + ")(?:/|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Directory.CreateDirectory(LocalFolder);
        if ((File.GetAttributes(LocalFolder) & FileAttributes.ReparsePoint) != 0 &&
            cloud?.Inspect(LocalFolder).IsPlaceholder != true)
            throw new IOException("The local sync root cannot be a symbolic link or junction.");
        StateDirectory = Path.Combine(LocalFolder, ".axes-sync");
        Directory.CreateDirectory(StateDirectory);
        if ((File.GetAttributes(StateDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The sync state directory cannot be a symbolic link or junction.");
        folderLock = new FileStream(Path.Combine(StateDirectory, "lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            State = new SyncState(Path.Combine(StateDirectory, "state.db"),
                remote.Root.AbsoluteUri + "\n" + remote.Account);
            Directory.CreateDirectory(Path.Combine(StateDirectory, "transfers"));
            Directory.CreateDirectory(Path.Combine(StateDirectory, "recovery"));
            var retained = State.ReadPending().Values.Select(p => p.Payload).ToHashSet(StringComparer.Ordinal);
            foreach (var filename in Directory.EnumerateFiles(Path.Combine(StateDirectory, "transfers")))
                if (!retained.Contains(filename))
                    File.Delete(filename);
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

    public async Task<SyncResult> SyncOnceAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var files = State.ReadFiles();
            var pending = State.ReadPending();
            var local = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var localDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var folders = new Stack<string>();
            folders.Push(LocalFolder);
            while (folders.TryPop(out var folder))
                foreach (var filename in Directory.EnumerateFileSystemEntries(folder))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var path = Path.GetRelativePath(LocalFolder, filename).Replace('\\', '/');
                    if (excluded.IsMatch(path))
                        continue;
                    var attributes = File.GetAttributes(filename);
                    var cloudInfo = cloud?.Inspect(filename) ?? default;
                    if ((attributes & FileAttributes.ReparsePoint) != 0 && !cloudInfo.IsPlaceholder)
                        throw new IOException($"Symbolic links and junctions are not synchronized: {path}");
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (!localDirectories.Add(path))
                            throw new IOException($"Local directory names collide on Windows: {path}");
                        folders.Push(filename);
                    }
                    else
                    {
                        if (cloudInfo.IsPinned && cloudInfo.IsPartial)
                            cloud!.KeepLocal(filename);
                        if (cloudInfo.IsPlaceholder && cloudInfo.IsInSync && files.TryGetValue(path, out var baseline))
                        {
                            local.Add(path, baseline.Hash);
                            continue;
                        }
                        await using var stream = new FileStream(filename, FileMode.Open,
                            FileAccess.Read, FileShare.Read);
                        local.Add(path, Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)));
                    }
                }

            // Capture local intent before contacting the server. Upload payloads are immutable, durable snapshots.
            foreach (var path in local.Keys.Union(files.Keys, StringComparer.OrdinalIgnoreCase)
                .Union(pending.Keys, StringComparer.OrdinalIgnoreCase).ToArray())
            {
                if (excluded.IsMatch(path))
                    continue;
                var previous = files.GetValueOrDefault(path);
                var change = pending.GetValueOrDefault(path);
                if (!local.TryGetValue(path, out var hash))
                {
                    if (previous is not null)
                        State.Queue(path, "DeleteRemote");
                    else if (change?.Kind == "Upload")
                    {
                        State.Complete(path, null, null);
                        if (change.Payload is not null)
                            File.Delete(change.Payload);
                    }
                }
                else if (hash != previous?.Hash && (change?.Kind != "Upload" || change.Hash != hash ||
                    change.Payload is null || !File.Exists(change.Payload)))
                {
                    var payload = Path.Combine(StateDirectory, "transfers", Guid.NewGuid() + ".upload");
                    await using (var source = new FileStream(GetLocalPath(path), FileMode.Open,
                        FileAccess.Read, FileShare.Read))
                    await using (var destination = new FileStream(payload, FileMode.CreateNew,
                        FileAccess.Write, FileShare.None))
                    {
                        await source.CopyToAsync(destination, cancellationToken);
                        destination.Flush(true);
                    }
                    await using var staged = File.OpenRead(payload);
                    local[path] = Convert.ToHexString(await SHA256.HashDataAsync(staged, cancellationToken));
                    State.Queue(path, "Upload", local[path], payload);
                    if (change?.Payload is not null)
                        File.Delete(change.Payload);
                }
                else if (hash == previous?.Hash && change?.Kind is "Upload" or "DeleteRemote")
                {
                    State.Complete(path, previous.Hash, previous.ETag);
                    if (change.Payload is not null)
                        File.Delete(change.Payload);
                }
            }
            pending = State.ReadPending();

            Dictionary<string, RemoteEntry> remoteEntries;
            try
            {
                var previousListing = State.ReadRemoteListing(excluded.ToString());
                var listing = await remote.ListAsync(excluded, cancellationToken, previousListing);
                State.SaveRemoteListing(listing, excluded.ToString(), previousListing);
                remoteEntries = listing.Entries;
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                foreach (var path in pending.Keys.Where(p => !excluded.IsMatch(p)))
                    State.RecordFailure(path, error.Message);
                throw;
            }
            foreach (var entry in remoteEntries.Values)
            {
                if ((entry.IsDirectory && local.ContainsKey(entry.Path)) ||
                    (!entry.IsDirectory && localDirectories.Contains(entry.Path)))
                    throw new IOException($"File/directory type conflict requires manual resolution: {entry.Path}");
                if (entry.IsDirectory)
                    cloud?.PublishDirectory(entry.Path);
            }

            var uploaded = 0;
            var downloaded = 0;
            var deleted = 0;
            var conflicts = 0;
            var failed = 0;
            // Process present files before deletions: a rename is copied successfully before its old name is removed.
            var paths = files.Keys.Union(local.Keys, StringComparer.OrdinalIgnoreCase)
                .Union(remoteEntries.Values.Where(e => !e.IsDirectory).Select(e => e.Path),
                    StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => files.ContainsKey(p) && (!local.ContainsKey(p) || !remoteEntries.ContainsKey(p)))
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (excluded.IsMatch(path))
                    continue;
                var previous = files.GetValueOrDefault(path);
                var localHash = local.GetValueOrDefault(path);
                var entry = remoteEntries.GetValueOrDefault(path);
                var remotePath = entry?.Path ?? path;
                if (entry?.IsDirectory == true)
                    throw new IOException($"A tracked remote file became a directory: {path}");
                var change = pending.GetValueOrDefault(path);
                var localChanged = localHash != previous?.Hash;
                var cloudInfo = cloud?.Inspect(GetLocalPath(path)) ?? default;
                var remoteChanged = previous is null ? entry is not null : entry is null || entry.ETag != previous.ETag;
                var temporary = Path.Combine(StateDirectory, "transfers", Guid.NewGuid() + ".download");
                DownloadedFile? content = null;
                try
                {
                    if (entry is not null && remoteChanged && !localChanged && cloud is not null)
                    {
                        State.Queue(path, "Download", localHash, change?.Payload);
                        if (cloud.Publish(path, entry))
                        {
                            State.Complete(path, "cloud:" + entry.ETag, entry.ETag);
                            log?.Invoke($"Available on demand: {path}");
                            continue;
                        }
                    }
                    if (entry is not null && (entry.ETag is null ||
                        entry.ETag.StartsWith("W/", StringComparison.Ordinal)))
                    {
                        State.Queue(path, localChanged ? "Reconcile" : "Download", localHash, change?.Payload);
                        content = await remote.DownloadAsync(remotePath, temporary, entry.ETag, cancellationToken);
                        remoteChanged = content.Hash != previous?.Hash;
                    }
                    if (!localChanged && !remoteChanged)
                    {
                        if (entry is not null)
                            cloud?.MarkInSync(path, entry.ETag, previous!.Hash, cloudInfo.IsPinned);
                        if (change is not null || content is not null)
                            State.Complete(path, previous?.Hash, content?.ETag ?? previous?.ETag);
                        if (change?.Payload is not null)
                            File.Delete(change.Payload);
                        continue;
                    }
                    if (entry is null && localHash is null)
                    {
                        State.Complete(path, null, null);
                        if (change?.Payload is not null)
                            File.Delete(change.Payload);
                        continue;
                    }
                    if (entry is not null && remoteChanged)
                    {
                        State.Queue(path, localChanged ? "Reconcile" : "Download", localHash, change?.Payload);
                        var previousHash = previous?.Hash;
                        if (previousHash?.StartsWith("cloud:", StringComparison.Ordinal) == true &&
                            cloudInfo.IsInSync && !cloudInfo.IsPartial)
                        {
                            await using var cached = File.OpenRead(GetLocalPath(path));
                            previousHash = Convert.ToHexString(await SHA256.HashDataAsync(cached, cancellationToken));
                        }
                        content ??= await remote.DownloadAsync(remotePath, temporary, entry.ETag, cancellationToken);
                        if (localHash != content.Hash)
                        {
                            var filename = GetLocalPath(path);
                            Directory.CreateDirectory(Path.GetDirectoryName(filename)!);
                            if (File.Exists(filename))
                            {
                                var backup = Path.Combine(StateDirectory, "recovery", Guid.NewGuid().ToString(), path);
                                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                                // Atomic replacement retains the actual old bytes, even if an editor saved during GET.
                                File.Replace(content.Filename, filename, backup);
                                await using var old = File.OpenRead(backup);
                                if (Convert.ToHexString(await SHA256.HashDataAsync(old, cancellationToken)) !=
                                    previousHash)
                                {
                                    var conflict = Path.Combine(Path.GetDirectoryName(filename)!,
                                        Path.GetFileNameWithoutExtension(filename) + " (conflict " +
                                        Guid.NewGuid().ToString("N") + ")" + Path.GetExtension(filename));
                                    File.Copy(backup, conflict);
                                    conflicts++;
                                    log?.Invoke($"Conflict preserved: {Path.GetRelativePath(LocalFolder, conflict)}");
                                }
                            }
                            else
                                File.Move(content.Filename, filename);
                            downloaded++;
                            log?.Invoke($"Downloaded: {path}");
                        }
                        State.Complete(path, content.Hash, content.ETag);
                        cloud?.MarkInSync(path, content.ETag, content.Hash, cloudInfo.IsPinned);
                    }
                    else if (localHash is not null && localChanged)
                    {
                        State.Queue(path, "Upload", localHash, change!.Payload);
                        await remote.UploadAsync(remotePath, change.Payload!, entry?.ETag,
                            entry is not null, cancellationToken);
                        if (content is not null)
                            File.Delete(temporary);
                        content = await remote.DownloadAsync(remotePath, temporary, null, cancellationToken);
                        if (content.Hash != localHash)
                            throw new IOException("The remote file changed before the upload could be confirmed.");
                        // The confirmed remote version survives a deferred local metadata update.
                        State.Complete(path, localHash, content.ETag);
                        cloud?.MarkInSync(path, content.ETag, localHash, cloudInfo.IsPinned);
                        uploaded++;
                        log?.Invoke($"Uploaded: {path}");
                    }
                    else if (localHash is null)
                    {
                        State.Queue(path, "DeleteRemote");
                        if (failed != 0)
                            continue;
                        if (File.Exists(GetLocalPath(path)))
                            throw new IOException("Local file was recreated; deletion is deferred.");
                        await remote.DeleteAsync(remotePath, entry!.ETag, cancellationToken);
                        State.Complete(path, null, null);
                        deleted++;
                        log?.Invoke($"Deleted remotely: {path}");
                    }
                    else
                    {
                        State.Queue(path, "DeleteLocal", localHash);
                        if (failed != 0)
                            continue;
                        var filename = GetLocalPath(path);
                        var backup = Path.Combine(StateDirectory, "recovery", Guid.NewGuid().ToString(), path);
                        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                        if (cloud?.DeleteInSync(path, backup) == true)
                        {
                            State.Complete(path, null, null);
                            deleted++;
                            log?.Invoke($"Removed synchronized cloud file: {path}");
                            continue;
                        }
                        if (File.Exists(filename))
                        {
                            File.Move(filename, backup);
                            string oldHash;
                            await using (var old = File.OpenRead(backup))
                                oldHash = Convert.ToHexString(await SHA256.HashDataAsync(old, cancellationToken));
                            if (oldHash != previous!.Hash)
                            {
                                File.Move(backup, filename);
                                throw new IOException("The local file changed; remote deletion was not applied.");
                            }
                        }
                        State.Complete(path, null, null);
                        deleted++;
                        log?.Invoke($"Deleted locally (retained in recovery): {path}");
                    }
                    if (change?.Payload is not null)
                        File.Delete(change.Payload);
                }
                catch (Exception error) when (error is IOException or HttpRequestException or
                    UnauthorizedAccessException or System.ComponentModel.Win32Exception or
                    System.Runtime.InteropServices.COMException ||
                    error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    State.RecordFailure(path, error.Message);
                    failed++;
                    log?.Invoke($"Failed: {path}: {error.Message}");
                }
                finally
                {
                    File.Delete(temporary);
                }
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
        folderLock.Dispose();
        gate.Dispose();
    }
}
