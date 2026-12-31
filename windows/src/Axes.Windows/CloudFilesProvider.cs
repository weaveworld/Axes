using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Axes.Sync;
using Vanara.Extensions;
using Vanara.PInvoke;
using Windows.Storage;
using Windows.Storage.Provider;
using static Vanara.PInvoke.CldApi;
using static Vanara.PInvoke.Kernel32;
using FileAccess = System.IO.FileAccess;
using FileAttributes = System.IO.FileAttributes;

namespace Axes.Windows;

public sealed class CloudFilesProvider : ICloudFiles, IDisposable
{
    private readonly string root;
    private readonly string nativeRoot;
    private readonly WebDavClient remote;
    private readonly string name;
    private readonly Action<string>? log;
    private readonly CancellationToken lifetime;
    private readonly CF_CALLBACK_REGISTRATION[] callbacks;
    private readonly ConcurrentDictionary<(CF_TRANSFER_KEY, CF_REQUEST_KEY), CancellationTokenSource> active = new();
    private readonly ConcurrentDictionary<long, Task> transfers = new();
    // Stripes bound memory while duplicate callbacks for one file share a single download checkpoint.
    private readonly SemaphoreSlim[] hydrationLocks = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private long transferSequence;
    private CF_CONNECTION_KEY connection;
    private bool connected;
    public string RegistrationId { get; }

    private sealed record FileIdentity(string Path, string? ETag);

    [StructLayout(LayoutKind.Sequential)]
    private struct DispositionInfo
    {
        [MarshalAs(UnmanagedType.Bool)] public bool DeleteFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ReadOverlapped
    {
        public IntPtr Internal;
        public IntPtr InternalHigh;
        public uint Offset;
        public uint OffsetHigh;
        public IntPtr Event;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(IntPtr handle, IntPtr buffer, uint size, out uint read, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOverlappedResult(IntPtr handle, IntPtr overlapped, out uint transferred,
        [MarshalAs(UnmanagedType.Bool)] bool wait);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(IntPtr handle, int informationClass,
        ref DispositionInfo information, uint size);

    public CloudFilesProvider(string root, WebDavClient remote, Guid profileId, string name, Action<string>? log = null,
        CancellationToken lifetime = default)
    {
        this.root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        nativeRoot = this.root.StartsWith(@"\\?\", StringComparison.Ordinal) ? this.root :
            this.root.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + this.root[2..] : @"\\?\" + this.root;
        this.remote = remote;
        this.name = name;
        this.log = log;
        this.lifetime = lifetime;
        RegistrationId = "Axes!" + WindowsIdentity.GetCurrent().User!.Value + "!" + profileId;
        callbacks =
        [
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_DATA, Callback = FetchData },
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_CANCEL_FETCH_DATA, Callback = CancelFetch },
            CF_CALLBACK_REGISTRATION.CF_CALLBACK_REGISTRATION_END
        ];
    }

    public async Task ConnectAsync()
    {
        Directory.CreateDirectory(root);
        var info = new StorageProviderSyncRootInfo
        {
            Id = RegistrationId,
            Path = await StorageFolder.GetFolderFromPathAsync(root),
            DisplayNameResource = "Axes — " + name,
            IconResource = Environment.ProcessPath + ",0",
            Version = "1.0.0",
            HydrationPolicy = StorageProviderHydrationPolicy.Full,
            PopulationPolicy = StorageProviderPopulationPolicy.AlwaysFull,
            InSyncPolicy = StorageProviderInSyncPolicy.FileLastWriteTime | StorageProviderInSyncPolicy.FileCreationTime,
            AllowPinning = true,
            ShowSiblingsAsGroup = false
        };
        StorageProviderSyncRootManager.Register(info);
        var stateDirectory = Path.Combine(root, ".axes-sync");
        File.SetAttributes(stateDirectory, File.GetAttributes(stateDirectory) | FileAttributes.Hidden);
        CfConnectSyncRoot(nativeRoot, callbacks, IntPtr.Zero, 0, out connection).ThrowIfFailed();
        connected = true;
        log?.Invoke("Files on demand connected.");
    }

    public CloudFileInfo Inspect(string filename)
    {
        filename = Path.GetFullPath(filename);
        using var search = FindFirstFile(filename.StartsWith(@"\\?\", StringComparison.Ordinal) ? filename :
            filename.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + filename[2..] : @"\\?\" + filename,
            out var data);
        if (search.IsInvalid)
        {
            if (Marshal.GetLastWin32Error() is 2 or 3)
                return default;
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        var state = CfGetPlaceholderStateFromFindData(data);
        return new CloudFileInfo(
            (state & CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_PLACEHOLDER) != 0,
            (state & CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_IN_SYNC) != 0,
            (state & CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_PARTIAL) != 0,
            ((uint)data.dwFileAttributes & 0x80000) != 0);
    }

    public bool Publish(string path, RemoteEntry file)
    {
        if (file.Length is null || file.ETag is null || file.ETag.StartsWith("W/", StringComparison.Ordinal))
            return false;
        var filename = Path.Combine(nativeRoot, path.Replace('/', Path.DirectorySeparatorChar));
        var state = Inspect(filename);
        if (state.IsPinned || File.Exists(filename) && (!state.IsPlaceholder || !state.IsInSync))
            return false;
        Directory.CreateDirectory(Path.GetDirectoryName(filename)!);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new FileIdentity(path, file.ETag));
        var identity = Marshal.AllocCoTaskMem(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, identity, bytes.Length);
            var metadata = new CF_FS_METADATA
            {
                FileSize = file.Length.Value,
                BasicInfo = new FILE_BASIC_INFO
                {
                    FileAttributes = FileFlagsAndAttributes.FILE_ATTRIBUTE_NORMAL,
                    CreationTime = DateTime.UtcNow.ToFileTimeStruct(),
                    LastWriteTime = (file.Modified?.UtcDateTime ?? DateTime.UtcNow).ToFileTimeStruct(),
                    LastAccessTime = DateTime.UtcNow.ToFileTimeStruct(),
                    ChangeTime = DateTime.UtcNow.ToFileTimeStruct()
                }
            };
            if (state.IsPlaceholder)
            {
                using (var handle = CreateFile(filename, Kernel32.FileAccess.FILE_WRITE_DATA |
                    Kernel32.FileAccess.FILE_READ_ATTRIBUTES, System.IO.FileShare.None, null,
                    FileMode.Open, FileFlagsAndAttributes.FILE_FLAG_OPEN_REPARSE_POINT, HFILE.NULL))
                {
                    if (handle.IsInvalid)
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    long usn = 0;
                    CfUpdatePlaceholder(handle, metadata, identity, (uint)bytes.Length, null, 0,
                        CF_UPDATE_FLAGS.CF_UPDATE_FLAG_VERIFY_IN_SYNC | CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC |
                        CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DEHYDRATE, ref usn, IntPtr.Zero).ThrowIfFailed();
                }
            }
            else
            {
                var placeholders = new[] { new CF_PLACEHOLDER_CREATE_INFO
                {
                    RelativeFileName = Path.GetFileName(filename),
                    FsMetadata = metadata,
                    FileIdentity = identity,
                    FileIdentityLength = (uint)bytes.Length,
                    Flags = CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC
                } };
                CfCreatePlaceholders(Path.GetDirectoryName(filename)!, placeholders, 1,
                    CF_CREATE_FLAGS.CF_CREATE_FLAG_STOP_ON_ERROR, out _).ThrowIfFailed();
                placeholders[0].Result.ThrowIfFailed();
            }
            return true;
        }
        finally { Marshal.FreeCoTaskMem(identity); }
    }

    public void PublishDirectory(string path)
    {
        var filename = Path.Combine(nativeRoot, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(filename);
        if (Inspect(filename).IsPlaceholder)
            return;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new FileIdentity(path, null));
        var identity = Marshal.AllocCoTaskMem(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, identity, bytes.Length);
            CfOpenFileWithOplock(filename, CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_WRITE_ACCESS,
                out var handle).ThrowIfFailed();
            using (handle)
                CfConvertToPlaceholder(handle, identity, (uint)bytes.Length,
                    CF_CONVERT_FLAGS.CF_CONVERT_FLAG_MARK_IN_SYNC, out _, IntPtr.Zero).ThrowIfFailed();
        }
        finally { Marshal.FreeCoTaskMem(identity); }
    }

    public void MarkInSync(string path, string? etag, string hash, bool pinned)
    {
        try
        {
            var filename = Path.Combine(nativeRoot, path.Replace('/', Path.DirectorySeparatorChar));
            var state = Inspect(filename);
            if (state.IsPlaceholder && state.IsInSync)
            {
                using (var reader = CreateFile(filename, Kernel32.FileAccess.FILE_READ_ATTRIBUTES,
                    System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete, null,
                    FileMode.Open, FileFlagsAndAttributes.FILE_FLAG_OPEN_REPARSE_POINT, HFILE.NULL))
                {
                    if (reader.IsInvalid)
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    var information = Marshal.AllocHGlobal(4096 + Marshal.SizeOf<CF_PLACEHOLDER_BASIC_INFO>());
                    try
                    {
                        CfGetPlaceholderInfo(reader, CF_PLACEHOLDER_INFO_CLASS.CF_PLACEHOLDER_INFO_BASIC,
                            information, (uint)(4096 + Marshal.SizeOf<CF_PLACEHOLDER_BASIC_INFO>()),
                            out _).ThrowIfFailed();
                        var basic = Marshal.PtrToStructure<CF_PLACEHOLDER_BASIC_INFO>(information);
                        var data = new byte[basic.FileIdentityLength];
                        Marshal.Copy(information + (int)Marshal.OffsetOf<CF_PLACEHOLDER_BASIC_INFO>(
                            nameof(CF_PLACEHOLDER_BASIC_INFO.FileIdentity)), data, 0, data.Length);
                        var current = JsonSerializer.Deserialize<FileIdentity>(data)!;
                        if (current.Path == path && current.ETag == etag)
                            return;
                    }
                    finally { Marshal.FreeHGlobal(information); }
                }
            }
            CfOpenFileWithOplock(filename, CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_EXCLUSIVE |
                CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_WRITE_ACCESS, out var handle).ThrowIfFailed();
            using (handle)
            {
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                if (!CfReferenceProtectedHandle(handle))
                    throw new IOException("The file changed during synchronization.");
                try
                {
                    ReadFileContents(CfGetWin32HandleFromProtectedHandle(handle).DangerousGetHandle(),
                        (bytes, count) => digest.AppendData(bytes, 0, count));
                }
                finally { CfReleaseProtectedHandle(handle); }
                if (Convert.ToHexString(digest.GetHashAndReset()) != hash)
                    return;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new FileIdentity(path, etag));
                var identity = Marshal.AllocCoTaskMem(bytes.Length);
                try
                {
                    Marshal.Copy(bytes, 0, identity, bytes.Length);
                    if (state.IsPlaceholder)
                        CfUpdatePlaceholder(handle, IntPtr.Zero, identity, (uint)bytes.Length, null, 0,
                            CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC, IntPtr.Zero, IntPtr.Zero).ThrowIfFailed();
                    else
                        CfConvertToPlaceholder(handle, identity, (uint)bytes.Length,
                            CF_CONVERT_FLAGS.CF_CONVERT_FLAG_MARK_IN_SYNC, out _, IntPtr.Zero).ThrowIfFailed();
                    if (pinned)
                        CfSetPinState(handle, CF_PIN_STATE.CF_PIN_STATE_PINNED, 0, IntPtr.Zero).ThrowIfFailed();
                }
                finally { Marshal.FreeCoTaskMem(identity); }
            }
        }
        catch (Exception error) when (error is Win32Exception { NativeErrorCode: 2 or 3 or 32 or 33 } ||
            (uint)error.HResult is 0x80070002 or 0x80070003 or 0x80070020 or 0x80070021)
        {
            // A later pass retries metadata for a busy file or observes its new name/deletion.
            log?.Invoke($"Cloud metadata update deferred: {path}");
        }
    }

    public bool DeleteInSync(string path, string recoveryFilename)
    {
        var filename = Path.Combine(nativeRoot, path.Replace('/', Path.DirectorySeparatorChar));
        if (!Inspect(filename).IsPlaceholder)
            return false;
        var partial = Inspect(filename).IsPartial;
        // DELETE access; requesting read-data access would recall an online-only file before deletion.
        using (var handle = CreateFile(filename, (Kernel32.FileAccess)0x10000 |
            (partial ? 0 : Kernel32.FileAccess.FILE_READ_DATA) |
            Kernel32.FileAccess.FILE_READ_ATTRIBUTES, System.IO.FileShare.None, null, FileMode.Open,
            FileFlagsAndAttributes.FILE_FLAG_OPEN_REPARSE_POINT | FileFlagsAndAttributes.FILE_FLAG_OVERLAPPED,
            HFILE.NULL))
        {
            if (handle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (CfGetPlaceholderInfo<CF_PLACEHOLDER_BASIC_INFO>(handle).InSyncState !=
                CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC)
                throw new IOException("The local file changed; deletion is deferred.");
            if (!partial)
            {
                using var output = new FileStream(recoveryFilename, FileMode.CreateNew, FileAccess.Write);
                ReadFileContents(handle.DangerousGetHandle(), (bytes, count) => output.Write(bytes, 0, count));
                output.Flush(true);
            }
            var disposition = new DispositionInfo { DeleteFile = true };
            if (!SetFileInformationByHandle(handle.DangerousGetHandle(), 4,
                ref disposition, (uint)Marshal.SizeOf<DispositionInfo>()))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        return true;
    }

    private static void ReadFileContents(IntPtr native, Action<byte[], int> consume)
    {
        using var completed = new EventWaitHandle(false, EventResetMode.AutoReset);
        var buffer = new byte[65536];
        var memory = Marshal.AllocHGlobal(buffer.Length);
        var overlapped = Marshal.AllocHGlobal(Marshal.SizeOf<ReadOverlapped>());
        try
        {
            for (long offset = 0; ;)
            {
                // The low event bit avoids rebinding the Cloud Files handle's existing completion port.
                Marshal.StructureToPtr(new ReadOverlapped
                {
                    Offset = (uint)offset,
                    OffsetHigh = (uint)(offset >> 32),
                    Event = new IntPtr(completed.SafeWaitHandle.DangerousGetHandle().ToInt64() | 1)
                }, overlapped, false);
                if (!ReadFile(native, memory, (uint)buffer.Length, out var read, overlapped))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == 38)
                        break;
                    if (error != 997)
                        throw new Win32Exception(error);
                    if (!GetOverlappedResult(native, overlapped, out read, true))
                    {
                        if (Marshal.GetLastWin32Error() == 38)
                            break;
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    }
                }
                if (read == 0)
                    break;
                Marshal.Copy(memory, buffer, 0, (int)read);
                consume(buffer, (int)read);
                offset += read;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(overlapped);
            Marshal.FreeHGlobal(memory);
        }
    }

    public void KeepLocal(string filename)
    {
        if (!Path.GetFullPath(filename).StartsWith(root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase) && !Path.GetFullPath(filename).Equals(root,
                StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a file or folder inside this connection's local folder.");
        var nativeFilename = nativeRoot + Path.GetFullPath(filename)[root.Length..];
        if (Directory.Exists(filename))
        {
            CfOpenFileWithOplock(nativeFilename, CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_WRITE_ACCESS,
                out var directory).ThrowIfFailed();
            using (directory)
                CfSetPinState(directory, CF_PIN_STATE.CF_PIN_STATE_PINNED,
                    CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_RECURSE, IntPtr.Zero).ThrowIfFailed();
            foreach (var child in Directory.EnumerateFiles(filename, "*", SearchOption.AllDirectories))
                if (!Path.GetRelativePath(root, child).StartsWith(".axes-sync", StringComparison.OrdinalIgnoreCase) &&
                    Inspect(child).IsPlaceholder)
                    KeepLocal(child);
            return;
        }
        CfOpenFileWithOplock(nativeFilename, CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_WRITE_ACCESS,
            out var handle).ThrowIfFailed();
        using (handle)
        {
            CfSetPinState(handle, CF_PIN_STATE.CF_PIN_STATE_PINNED, 0, IntPtr.Zero).ThrowIfFailed();
            CfHydratePlaceholder(handle).ThrowIfFailed();
        }
    }

    public void FreeSpace(string filename)
    {
        if (!Path.GetFullPath(filename).StartsWith(root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase) && !Path.GetFullPath(filename).Equals(root,
                StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a file or folder inside this connection's local folder.");
        var nativeFilename = nativeRoot + Path.GetFullPath(filename)[root.Length..];
        if (Directory.Exists(filename))
        {
            CfOpenFileWithOplock(nativeFilename, CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_WRITE_ACCESS,
                out var directory).ThrowIfFailed();
            using (directory)
                CfSetPinState(directory, CF_PIN_STATE.CF_PIN_STATE_UNPINNED,
                    CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_RECURSE, IntPtr.Zero).ThrowIfFailed();
            foreach (var child in Directory.EnumerateFiles(filename, "*", SearchOption.AllDirectories))
                if (!Path.GetRelativePath(root, child).StartsWith(".axes-sync", StringComparison.OrdinalIgnoreCase) &&
                    Inspect(child).IsPlaceholder)
                    FreeSpace(child);
            return;
        }
        if (!Inspect(filename).IsInSync)
            throw new IOException("This file has local changes. Synchronize it before freeing space.");
        // WRITE_DAC allows changing the pin policy without read-data access and an unnecessary recall.
        using (var handle = CreateFile(nativeFilename, (Kernel32.FileAccess)0x40000 |
            Kernel32.FileAccess.FILE_WRITE_DATA | Kernel32.FileAccess.FILE_READ_ATTRIBUTES,
            System.IO.FileShare.None, null, FileMode.Open,
            FileFlagsAndAttributes.FILE_FLAG_OPEN_REPARSE_POINT, HFILE.NULL))
        {
            if (handle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (CfGetPlaceholderInfo<CF_PLACEHOLDER_BASIC_INFO>(handle).InSyncState !=
                CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC)
                throw new IOException("This file changed. Synchronize it before freeing space.");
            CfSetPinState(handle, CF_PIN_STATE.CF_PIN_STATE_UNPINNED, 0, IntPtr.Zero).ThrowIfFailed();
            CfDehydratePlaceholder(handle, 0, -1, 0, IntPtr.Zero).ThrowIfFailed();
        }
    }

    private void FetchData(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        var bytes = new byte[info.FileIdentityLength];
        Marshal.Copy(info.FileIdentity, bytes, 0, bytes.Length);
        var identity = JsonSerializer.Deserialize<FileIdentity>(bytes)!;
        var operation = new CF_OPERATION_INFO
        {
            StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
            Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA,
            ConnectionKey = info.ConnectionKey,
            TransferKey = info.TransferKey,
            RequestKey = info.RequestKey
        };
        var fileSize = info.FileSize;
        var requested = parameters.FetchData;
        var key = (info.TransferKey, info.RequestKey);
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        active[key] = cancellation;
        var sequence = Interlocked.Increment(ref transferSequence);
        var task = Task.Run(async () =>
        {
            string? staging = null;
            var hydrationLock = hydrationLocks[StringComparer.OrdinalIgnoreCase.GetHashCode(identity.Path) & 31];
            var locked = false;
            var completed = false;
            try
            {
                await hydrationLock.WaitAsync(cancellation.Token);
                locked = true;
                var stateDirectory = Path.Combine(root, ".axes-sync");
                SyncState.CheckStorage(stateDirectory);
                var folder = Directory.CreateDirectory(Path.Combine(stateDirectory, "cloud"));
                staging = Path.Combine(folder.FullName,
                    Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity.Path.ToUpperInvariant()))) + ".part");
                using var slot = await remote.Transfers.EnterAsync(cancellation.Token);
                using var hydration = remote.Transfers.ReserveDisk(staging, fileSize);
                var downloaded = await remote.DownloadAsync(identity.Path, staging, identity.ETag, cancellation.Token,
                    expectedLength: fileSize, resume: true);
                if (new FileInfo(staging).Length != fileSize || downloaded.ETag is not null &&
                    identity.ETag is not null && downloaded.ETag != identity.ETag)
                    throw new IOException(
                        "The remote version changed. Synchronize the folder and open the file again.");
                if (identity.ETag is not null && !identity.ETag.StartsWith("W/", StringComparison.Ordinal))
                    SyncState.RecordHydration(stateDirectory, identity.Path, identity.ETag, downloaded.Hash);
                await using var input = File.OpenRead(staging);
                var buffer = new byte[65536];
                var memory = Marshal.AllocHGlobal(buffer.Length);
                try
                {
                    for (long offset = 0; offset < fileSize;)
                    {
                        var count = (int)Math.Min(buffer.Length, fileSize - offset);
                        await input.ReadExactlyAsync(buffer.AsMemory(0, count), cancellation.Token);
                        Marshal.Copy(buffer, 0, memory, count);
                        var transfer = CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.TRANSFERDATA
                        {
                            Buffer = memory,
                            Offset = offset,
                            Length = count
                        });
                        CfExecute(operation, ref transfer).ThrowIfFailed();
                        offset += count;
                    }
                }
                finally { Marshal.FreeHGlobal(memory); }
                log?.Invoke($"Downloaded on opening: {identity.Path}");
                completed = true;
            }
            catch (Exception error)
            {
                var failure = CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.TRANSFERDATA
                {
                    CompletionStatus = new NTStatus(unchecked((int)0xC0000001)),
                    Offset = requested.RequiredFileOffset,
                    Length = requested.RequiredLength
                });
                CfExecute(operation, ref failure);
                log?.Invoke($"Could not open {identity.Path}: {error.Message}");
            }
            finally
            {
                try
                {
                    if (completed && staging is not null)
                    {
                        File.Delete(staging);
                        File.Delete(staging + ".resume");
                    }
                }
                finally
                {
                    if (locked) hydrationLock.Release();
                    active.TryRemove(key, out _);
                    cancellation.Dispose();
                }
            }
        });
        transfers[sequence] = task;
        _ = task.ContinueWith(completed =>
        {
            transfers.TryRemove(sequence, out _);
            if (completed.IsFaulted)
                log?.Invoke("Cloud transfer cleanup failed: " + completed.Exception!.GetBaseException().Message);
        }, TaskScheduler.Default);
    }

    private void CancelFetch(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        var transferKey = info.TransferKey;
        foreach (var item in active.Where(p => p.Key.Item1.Equals(transferKey)))
            try { item.Value.Cancel(); }
            catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        foreach (var cancellation in active.Values)
            try { cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        if (connected)
        {
            CfDisconnectSyncRoot(connection).ThrowIfFailed();
            connected = false;
        }
        Task.WhenAll(transfers.Values).GetAwaiter().GetResult();
    }
}
