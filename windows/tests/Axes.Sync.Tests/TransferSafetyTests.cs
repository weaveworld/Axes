using System.Security.Cryptography;
using Axes.Sync;

namespace Axes.Sync.Tests;

public sealed partial class SyncTests
{
    [Fact]
    public async Task OversizedUploadsLockOriginalsAndVerifyWithoutTemporaryCopies()
    {
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root),
            transfers: new TransferPolicy(3, 0, 8));
        for (var index = 0; index < 3; index++)
            File.WriteAllText(Path.Combine(localFolder, $"large-{index}.txt"), new string('x', 32768));
        server.BeforePut = path =>
        {
            Assert.Empty(Directory.GetFiles(Path.Combine(engine.StateDirectory, "transfers")));
            Assert.Null(engine.State.ReadPending()[path].Payload);
            Assert.Throws<IOException>(() =>
            {
                using var writer = File.Open(Path.Combine(localFolder, path), FileMode.Open,
                    FileAccess.Write, FileShare.None);
            });
        };
        server.DuringGet = _ => Assert.Empty(Directory.GetFiles(Path.Combine(engine.StateDirectory, "transfers")));
        Assert.Equal(new SyncResult(3, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.Empty(engine.State.ReadPending());
        for (var index = 0; index < 3; index++)
        {
            using var writable = File.Open(Path.Combine(localFolder, $"large-{index}.txt"), FileMode.Open,
                FileAccess.Write, FileShare.None);
            Assert.Equal(32768, writable.Length);
        }
    }

    [Fact]
    public async Task StreamedUploadRetriesAfterRestartWithoutDiscardingTheOriginal()
    {
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root),
            transfers: new TransferPolicy(1, 0, 1));
        var path = Path.Combine(localFolder, "large.txt");
        File.WriteAllText(path, "original large content");
        server.FailPut = true;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        var pending = engine.State.ReadPending()["large.txt"];
        Assert.Null(pending.Payload);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), pending.Hash);
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root),
            transfers: new TransferPolicy(1, 0, 1));
        server.FailPut = false;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Equal("original large content", server.Files["large.txt"].Content);
        Assert.Empty(engine.State.ReadPending());
    }

    [Fact]
    public async Task StreamedUploadWithLostResponseReconcilesBeforeSendingANewerRevision()
    {
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root),
            transfers: new TransferPolicy(1, 0, 1));
        var path = Path.Combine(localFolder, "large.txt");
        File.WriteAllText(path, "first revision");
        server.DropPutResponse = true;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        var pending = engine.State.ReadPending()["large.txt"];
        Assert.Equal("Uploading", pending.Kind);
        Assert.Null(pending.Payload);
        File.WriteAllText(path, "newer revision");
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root),
            transfers: new TransferPolicy(1, 0, 1));
        server.DropPutResponse = false;
        var result = await engine.SyncOnceAsync();
        Assert.Equal(1, result.Uploaded);
        Assert.Equal(0, result.Conflicts);
        Assert.Equal("newer revision", server.Files["large.txt"].Content);
        Assert.Equal("newer revision", File.ReadAllText(path));
        Assert.Empty(engine.State.ReadPending());
    }

    [Fact]
    public async Task FullSnapshotBudgetStreamsNewWorkAndKeepsUnrelatedQueuedBytes()
    {
        engine.Dispose();
        var policy = new TransferPolicy(1, 0, 4);
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root), ["Archive"], transfers: policy);
        var held = Path.Combine(engine.StateDirectory, "transfers", Guid.NewGuid() + ".upload");
        File.WriteAllText(held, "old!");
        engine.State.Queue("Archive/retained.txt", "Upload",
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(held))), held);
        policy.RegisterSnapshots(Path.Combine(engine.StateDirectory, "transfers"));
        File.WriteAllText(Path.Combine(localFolder, "new.txt"), "new!");
        server.BeforePut = _ => Assert.Equal(held, Assert.Single(
            Directory.GetFiles(Path.Combine(engine.StateDirectory, "transfers"))));
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Equal("old!", File.ReadAllText(held));
        Assert.Equal("Archive/retained.txt", Assert.Single(engine.State.ReadPending()).Key);
    }

    private sealed class HeaderOnlyLargeFile : MemoryStream
    {
        public override long Length => 2L << 30;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The rejected upload body must not be read.");
    }

    [Fact]
    public async Task EarlyLargeUploadRejectionReportsStatusBeforeReadingTheBody()
    {
        server.FailPut = true;
        var client = new WebDavClient(http, server.Root);
        await using var source = new HeaderOnlyLargeFile();
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.UploadAsync("large.bin", source,
            null, false, default));
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.Equal(0, client.UploadedBytes);
        Assert.Null(client.CurrentTransfer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewFileContentsAreReadAfterServerDiscovery(bool matchingRemote)
    {
        var path = Path.Combine(localFolder, "new.txt");
        File.WriteAllText(path, "local bytes");
        if (matchingRemote)
            server.Files["new.txt"] = new ServerFile("local bytes");
        var progress = new System.Collections.Concurrent.ConcurrentQueue<string>();
        engine.ProgressChanged += progress.Enqueue;
        server.BeforeListing = _ =>
        {
            // Metadata discovery must not have hashed or copied the new local content.
            var pending = engine.State.ReadPending()["new.txt"];
            Assert.Null(pending.Hash);
            Assert.Null(pending.Payload);
            return Task.CompletedTask;
        };
        var result = await engine.SyncOnceAsync();
        Assert.Equal(0, result.Failed);
        Assert.Equal(matchingRemote ? 0 : 1, result.Uploaded);
        Assert.Equal("local bytes", server.Files["new.txt"].Content);
        Assert.Empty(engine.State.ReadPending());
        Assert.Contains(progress, p => p.StartsWith("Checking local files (1):"));
        Assert.Contains("Checking server folders", progress);
        Assert.Contains("Checking file contents: new.txt", progress);
    }

    [Fact]
    public async Task LargeQueueOnlySnapshotsTheThreeActiveUploads()
    {
        engine.Dispose();
        const int length = 128 * 1024;
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root),
            transfers: new TransferPolicy(3, 0, 3 * length));
        for (var i = 0; i < 24; i++)
            File.WriteAllBytes(Path.Combine(localFolder, $"file-{i:D2}.bin"), new byte[length]);
        using var started = new CountdownEvent(3);
        using var release = new ManualResetEventSlim();
        server.BeforePut = _ =>
        {
            lock (started) if (started.CurrentCount > 0) started.Signal();
            release.Wait(TimeSpan.FromSeconds(15));
        };
        var sync = engine.SyncOnceAsync();
        try
        {
            Assert.True(await Task.Run(() => started.Wait(TimeSpan.FromSeconds(10))));
            var snapshots = Directory.GetFiles(Path.Combine(engine.StateDirectory, "transfers"), "*.upload");
            Assert.Equal(3, snapshots.Length);
            Assert.Equal(3 * length, snapshots.Sum(p => new FileInfo(p).Length));
            Assert.Equal(24, engine.State.ReadPending().Count);
        }
        finally { release.Set(); }
        Assert.Equal(new SyncResult(24, 0, 0, 0, 0), await sync.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Empty(Directory.GetFiles(Path.Combine(engine.StateDirectory, "transfers")));
    }

    [Fact]
    public async Task ConnectionsShareTheConfiguredTransferLimit()
    {
        engine.Dispose();
        var policy = new TransferPolicy(2, 0);
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root), transfers: policy);
        var otherFolder = Directory.CreateDirectory(Path.Combine(sandbox, "other-connection")).FullName;
        using var other = new SyncEngine(otherFolder, new WebDavClient(http, server.Root), transfers: policy);
        for (var i = 0; i < 8; i++)
        {
            File.WriteAllText(Path.Combine(localFolder, $"first-{i}.txt"), "first");
            File.WriteAllText(Path.Combine(otherFolder, $"second-{i}.txt"), "second");
        }
        using var started = new CountdownEvent(2);
        using var release = new ManualResetEventSlim();
        server.BeforePut = _ =>
        {
            lock (started) if (started.CurrentCount > 0) started.Signal();
            release.Wait(TimeSpan.FromSeconds(15));
        };
        var sync = Task.WhenAll(engine.SyncOnceAsync(), other.SyncOnceAsync());
        try
        {
            Assert.True(await Task.Run(() => started.Wait(TimeSpan.FromSeconds(10))));
            Assert.Equal(2, Directory.GetFiles(Path.Combine(engine.StateDirectory, "transfers"), "*.upload").Length +
                Directory.GetFiles(Path.Combine(other.StateDirectory, "transfers"), "*.upload").Length);
        }
        finally { release.Set(); }
        Assert.All(await sync.WaitAsync(TimeSpan.FromSeconds(20)), result => Assert.Equal(0, result.Failed));
    }

    [Fact]
    public async Task FailedTransfersStopAtTheSnapshotBudgetAndResumeAfterRestart()
    {
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root),
            transfers: new TransferPolicy(1, 0, 4));
        for (var i = 0; i < 3; i++) File.WriteAllText(Path.Combine(localFolder, $"file-{i}.txt"), "data");
        server.FailPut = true;
        Assert.Equal(3, (await engine.SyncOnceAsync()).Failed);
        var pending = engine.State.ReadPending();
        Assert.Equal(3, pending.Count);
        Assert.Single(pending.Values, p => p.Payload is not null);
        Assert.Single(Directory.GetFiles(Path.Combine(engine.StateDirectory, "transfers"), "*.upload"));
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root),
            transfers: new TransferPolicy(1, 0, 4));
        server.FailPut = false;
        Assert.Equal(new SyncResult(3, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.Empty(engine.State.ReadPending());
    }

    [Fact]
    public async Task ExistingSnapshotsDrainEvenWhenTheyExceedTheNewBudget()
    {
        for (var i = 0; i < 4; i++) File.WriteAllText(Path.Combine(localFolder, $"legacy-{i}.txt"), "queued bytes");
        server.FailPut = true;
        Assert.Equal(4, (await engine.SyncOnceAsync()).Failed);
        var pending = engine.State.ReadPending();
        Assert.Equal(4, pending.Count);
        var payloads = pending.Values.Select(p => p.Payload!).ToArray();
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root),
            transfers: new TransferPolicy(3, 0, 1));
        Assert.All(payloads, p => Assert.Equal("queued bytes", File.ReadAllText(p)));
        server.FailPut = false;
        Assert.Equal(new SyncResult(4, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.All(payloads, p => Assert.False(File.Exists(p)));
        Assert.Empty(engine.State.ReadPending());
    }

    [Fact]
    public async Task ClosingAConnectionReleasesItsBudgetAndRetainsItsQueuedBytes()
    {
        engine.Dispose();
        var policy = new TransferPolicy(1, 0, 4);
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root), transfers: policy);
        File.WriteAllText(Path.Combine(localFolder, "old.txt"), "data");
        server.FailPut = true;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        var payload = engine.State.ReadPending()["old.txt"].Payload!;
        engine.Dispose();
        var otherFolder = Directory.CreateDirectory(Path.Combine(sandbox, "other-connection")).FullName;
        engine = new SyncEngine(otherFolder, new WebDavClient(http, server.Root), transfers: policy);
        File.WriteAllText(Path.Combine(otherFolder, "new.txt"), "data");
        server.FailPut = false;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Equal("data", File.ReadAllText(payload));
    }

    [Fact]
    public async Task ACompleteSnapshotSurvivesFailureToCommitItsQueueEntry()
    {
        File.WriteAllText(Path.Combine(localFolder, "note.txt"), "durable bytes");
        using (var database = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={Path.Combine(engine.StateDirectory, "state.db")};Pooling=False"))
        {
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER reject_snapshot BEFORE UPDATE OF payload ON pending WHEN NEW.payload IS NOT NULL
                BEGIN SELECT RAISE(FAIL, 'queue write interrupted'); END;
                """;
            command.ExecuteNonQuery();
            await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => engine.SyncOnceAsync());
            command.CommandText = "DROP TRIGGER reject_snapshot";
            command.ExecuteNonQuery();
        }
        var payload = Assert.Single(Directory.GetFiles(Path.Combine(engine.StateDirectory, "transfers"), "*.upload"));
        Assert.Equal("durable bytes", File.ReadAllText(payload));
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        Assert.Equal("durable bytes", File.ReadAllText(Path.Combine(engine.StateDirectory, "recovery",
            "unreferenced-uploads", Path.GetFileName(payload))));
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
    }

    [Fact]
    public async Task SupersededQueuedBytesRemainInRecovery()
    {
        var filename = Path.Combine(localFolder, "note.txt");
        File.WriteAllText(filename, "older unsent revision");
        server.FailPut = true;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        File.WriteAllText(filename, "latest local revision");
        server.FailPut = false;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Equal("latest local revision", server.Files["note.txt"].Content);
        Assert.Contains(Directory.GetFiles(Path.Combine(engine.StateDirectory, "recovery"), "*", SearchOption.AllDirectories),
            p => File.ReadAllText(p) == "older unsent revision");
    }

    [Fact]
    public void UnreferencedUploadIsArchivedInsteadOfDiscarded()
    {
        var payload = Path.Combine(engine.StateDirectory, "transfers", Guid.NewGuid() + ".upload");
        File.WriteAllText(payload, "possibly unique queued bytes");
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        Assert.False(File.Exists(payload));
        Assert.Equal("possibly unique queued bytes", File.ReadAllText(Path.Combine(engine.StateDirectory,
            "recovery", "unreferenced-uploads", Path.GetFileName(payload))));
    }

    [Fact]
    public void CriticalReserveDoesNotRewriteExistingQueueOrSnapshots()
    {
        engine.Dispose();
        var database = Path.Combine(localFolder, ".axes-sync", "state.db");
        var before = SHA256.HashData(File.ReadAllBytes(database));
        var error = Assert.Throws<TransferSpaceException>(() => new SyncEngine(localFolder,
            new WebDavClient(http, server.Root), transfers: new TransferPolicy(3, long.MaxValue)));
        Assert.True(error.Critical);
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(database)));
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NormalConfirmationUsesTheResponseVersionOrFallsBackToReadback(bool strongPutTag)
    {
        engine.Dispose();
        server.OmitETags = !strongPutTag;
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root), verifyUploads: false);
        File.WriteAllText(Path.Combine(localFolder, "normal.txt"), "normal bytes");
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Equal(!strongPutTag, server.Requests.Contains("GET normal.txt"));
        Assert.Equal("normal bytes", server.Files["normal.txt"].Content);
        Assert.Empty(engine.State.ReadPending());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ServerDigestIsCheckedOnlyForTheUploadedResource(bool anotherResource, bool wrongDigest)
    {
        server.ReturnUploadDigest = true;
        server.DigestOfAnotherResource = anotherResource;
        server.WrongUploadDigest = wrongDigest;
        File.WriteAllText(Path.Combine(localFolder, "digest.txt"), "stored bytes");
        var result = await engine.SyncOnceAsync();
        Assert.Equal(wrongDigest ? 1 : 0, result.Failed);
        Assert.Equal(anotherResource, server.Requests.Contains("GET digest.txt"));
        if (wrongDigest)
            Assert.Equal("stored bytes", File.ReadAllText(engine.State.ReadPending()["digest.txt"].Payload!));
        else Assert.Equal(1, result.Uploaded);
    }

    [Fact]
    public async Task ReplacingAQueuedSnapshotDoesNotRequireTwiceTheSnapshotBudget()
    {
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root), transfers: new TransferPolicy(1, 0, 4));
        var path = Path.Combine(localFolder, "note.txt");
        File.WriteAllText(path, "old!");
        server.FailPut = true;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        File.WriteAllText(path, "new!");
        server.FailPut = false;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Equal("new!", server.Files["note.txt"].Content);
        Assert.Contains(Directory.GetFiles(Path.Combine(engine.StateDirectory, "recovery"), "*", SearchOption.AllDirectories),
            p => File.ReadAllText(p) == "old!");
    }

    [Fact]
    public async Task AlteredServerBytesRetainTheUploadAndDoNotCreateAutomaticConflictCopies()
    {
        var original = "{ \"a\": 1 }";
        var filename = Path.Combine(localFolder, "document.json");
        File.WriteAllText(filename, original);
        server.TransformUpload = (_, text) => text.Replace(" ", "");
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        var pending = engine.State.ReadPending()["document.json"];
        Assert.Equal("VerificationFailed", pending.Kind);
        Assert.Null(engine.State.ReadRetries()["document.json"].NextAttempt);
        Assert.Equal(original, File.ReadAllText(pending.Payload!));
        server.Requests.Clear();
        Assert.Equal(new SyncResult(0, 0, 0, 0, 1), await engine.SyncOnceAsync());
        Assert.DoesNotContain("PUT document.json", server.Requests);
        Assert.DoesNotContain("GET document.json", server.Requests);
        Assert.Empty(Directory.GetFiles(localFolder, "*conflict*"));
        Assert.Equal(original, File.ReadAllText(filename));
        server.TransformUpload = null;
        server.Files["document.json"] = new ServerFile(original);
        Assert.Equal(0, (await engine.SyncOnceAsync(retryVerification: true)).Failed);
        Assert.Empty(engine.State.ReadPending());
    }

    [Fact]
    public async Task FreeFileSyncControlFilesAndTemporaryTreesAreExcludedWithoutRemoteDeletion()
    {
        File.WriteAllText(Path.Combine(localFolder, "sync.ffs_db"), "database");
        File.WriteAllText(Path.Combine(localFolder, "sync.ffs_lock"), "lock");
        Directory.CreateDirectory(Path.Combine(localFolder, "RecycleBin~1.ffs_tmp"));
        File.WriteAllText(Path.Combine(localFolder, "RecycleBin~1.ffs_tmp", "temporary.txt"), "temporary");
        File.WriteAllText(Path.Combine(localFolder, "keep.txt"), "real file");
        server.Files["sync.ffs_db"] = new ServerFile("leave remote control file alone");
        Assert.Equal(new SyncResult(1, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.Equal("leave remote control file alone", server.Files["sync.ffs_db"].Content);
        Assert.DoesNotContain("sync.ffs_lock", server.Files.Keys);
        Assert.DoesNotContain("RecycleBin~1.ffs_tmp", server.Directories.Keys);
    }
}
