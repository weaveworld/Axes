using System.Security.Cryptography;
using Axes.Sync;

namespace Axes.Sync.Tests;

public sealed partial class SyncTests
{
    [Theory]
    [InlineData(-2)]
    [InlineData(2)]
    public async Task ExpiredOrFutureObservationsCannotHideChangedContents(int days)
    {
        var path = Path.Combine(localFolder, "audit.txt");
        File.WriteAllText(path, "first");
        await engine.SyncOnceAsync();
        await engine.SyncOnceAsync();
        var observed = engine.State.ReadObservations()["audit.txt"];
        File.WriteAllText(path, "other");
        File.SetLastWriteTimeUtc(path, new DateTime(observed.Ticks, DateTimeKind.Utc));
        engine.State.Observe("audit.txt", observed with { CheckedAt = DateTimeOffset.UtcNow.AddDays(days).ToUnixTimeMilliseconds() });
        Assert.Equal(1, (await engine.SyncOnceAsync(backgroundPoll: true)).Uploaded);
        Assert.Equal("other", server.Files["audit.txt"].Content);
    }

    [Fact]
    public async Task ChangedPendingBytesWithPreservedDateEscapeAPermanentRetryHold()
    {
        var path = Path.Combine(localFolder, "pending.txt");
        File.WriteAllText(path, "first");
        var date = File.GetLastWriteTimeUtc(path);
        server.FailPut = true;
        await engine.SyncOnceAsync();
        var revision = engine.State.ReadRetries()["pending.txt"].Revision;
        engine.State.RecordRetry("pending.txt", revision,
            new HttpRequestException("Forbidden", null, System.Net.HttpStatusCode.Forbidden));
        File.WriteAllText(path, "a different revision");
        File.SetLastWriteTimeUtc(path, date);
        server.FailPut = false;
        Assert.Equal(1, (await engine.SyncOnceAsync(respectRetryDelay: true)).Uploaded);
        Assert.Equal("a different revision", server.Files["pending.txt"].Content);
    }

    [Fact]
    public void DeletionReviewSuppressesHistoricalRetryDeadlinesUntilApproved()
    {
        var review = Enumerable.Range(0, 100).Select(i => new DeletionCandidate($"file-{i}", "server", "one")).ToArray();
        engine.State.Queue("file-0", "DeleteRemote");
        engine.State.RecordFailure("file-0", "network error");
        engine.State.RecordRetry("file-0", "one", new HttpRequestException("network error"));
        Assert.NotNull(engine.State.ReadRetries()["file-0"].NextAttempt);
        engine.State.PlanDeletions(review, 100);
        Assert.Null(engine.State.ReadRetries()["file-0"].NextAttempt);
        engine.State.ApproveDeletions(review);
        Assert.NotNull(engine.State.ReadRetries()["file-0"].NextAttempt);
    }

    [Fact]
    public async Task ResumedDownloadChecksTheRangeTotalWhenTheListingHadNoLength()
    {
        server.Files["unknown.bin"] = new ServerFile(new string('x', 100_000));
        var client = new WebDavClient(http, server.Root);
        var part = Path.Combine(engine.StateDirectory, "unknown.part");
        var etag = server.Files["unknown.bin"].ETag;
        server.AfterPartialDownload = async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!File.Exists(part) || new FileInfo(part).Length == 0) await Task.Delay(10, timeout.Token);
        };
        server.TruncateDownload = true;
        await Assert.ThrowsAnyAsync<IOException>(() => client.DownloadAsync("unknown.bin", part, etag, default, resume: true));
        var offset = new FileInfo(part).Length;
        server.TruncateDownload = false;
        server.ShortBody = true;
        await Assert.ThrowsAsync<IOException>(() => client.DownloadAsync("unknown.bin", part, etag, default, resume: true));
        Assert.True(File.Exists(part + ".resume"));
        Assert.Equal(offset, new FileInfo(part).Length);
        server.ShortBody = false;
        await client.DownloadAsync("unknown.bin", part, etag, default, resume: true);
        Assert.Equal(new string('x', 100_000), File.ReadAllText(part));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task VerifiedFileRenameUsesMoveAndRecoversOrFallsBack(bool dropResponse, bool unsupported, bool reverseProxy)
    {
        File.WriteAllText(Path.Combine(localFolder, "old.bin"), new string('x', 100_000));
        await engine.SyncOnceAsync();
        File.Move(Path.Combine(localFolder, "old.bin"), Path.Combine(localFolder, "new.bin"));
        server.DropMoveResponse = dropResponse;
        server.SupportsMove = !unsupported;
        server.RejectAbsoluteMoveDestination = reverseProxy;
        server.Requests.Clear();
        await engine.SyncOnceAsync();
        if (dropResponse)
        {
            Assert.Single(engine.State.ReadMoves());
            engine.Dispose();
            engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
            await engine.SyncOnceAsync();
        }
        Assert.Equal("new.bin", Assert.Single(server.Files).Key);
        Assert.Equal("new.bin", Assert.Single(engine.State.ReadFiles()).Key);
        Assert.Empty(engine.State.ReadMoves());
        Assert.Empty(engine.State.ReadPending());
        Assert.Contains("MOVE old.bin", server.Requests);
        if (!unsupported) Assert.DoesNotContain("PUT new.bin", server.Requests);
    }

    [Fact]
    public async Task ChangedContentAfterRenameUsesTheExistingUploadFlow()
    {
        File.WriteAllText(Path.Combine(localFolder, "old.txt"), "first");
        await engine.SyncOnceAsync();
        File.Move(Path.Combine(localFolder, "old.txt"), Path.Combine(localFolder, "new.txt"));
        File.WriteAllText(Path.Combine(localFolder, "new.txt"), "edited");
        server.Requests.Clear();
        await engine.SyncOnceAsync();
        Assert.Equal("edited", server.Files["new.txt"].Content);
        Assert.DoesNotContain("MOVE old.txt", server.Requests);
    }

    [Fact]
    public async Task MetadataFastPathKeepsDailyAuditsAndManualVerification()
    {
        var path = Path.Combine(localFolder, "scan.txt");
        File.WriteAllText(path, "first");
        await engine.SyncOnceAsync();
        await engine.SyncOnceAsync();
        var observed = engine.State.ReadObservations()["scan.txt"];
        Assert.Equal(0, (await engine.SyncOnceAsync(backgroundPoll: true)).Uploaded);
        Assert.Equal(observed, engine.State.ReadObservations()["scan.txt"]);
        File.WriteAllText(path, "other");
        File.SetLastWriteTimeUtc(path, new DateTime(observed.Ticks, DateTimeKind.Utc));
        await engine.SyncOnceAsync(backgroundPoll: true);
        Assert.Equal("first", server.Files["scan.txt"].Content);
        engine.State.Observe("scan.txt", observed with { CheckedAt = 0 });
        Assert.Equal(1, (await engine.SyncOnceAsync(backgroundPoll: true)).Uploaded);
        Assert.Equal("other", server.Files["scan.txt"].Content);
        File.WriteAllText(path, "third");
        File.SetLastWriteTimeUtc(path, new DateTime(observed.Ticks, DateTimeKind.Utc));
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Equal("third", server.Files["scan.txt"].Content);
        File.Delete(path);
        await engine.SyncOnceAsync();
        Assert.DoesNotContain("scan.txt", engine.State.ReadObservations().Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedDownloadResumesAfterRestartOrSafelyReplacesWhenRangeIgnored(bool ignoreRange)
    {
        var contents = new string('a', 200_000) + new string('b', 200_000);
        server.Files["large.bin"] = new ServerFile(contents);
        server.TruncateDownload = true;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        var part = Assert.Single(Directory.GetFiles(Path.Combine(engine.StateDirectory, "transfers"), "*.part"));
        var length = new FileInfo(part).Length;
        Assert.InRange(length, 1, contents.Length - 1);
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        server.TruncateDownload = false;
        server.IgnoreRanges = ignoreRange;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
        Assert.Equal(contents, File.ReadAllText(Path.Combine(localFolder, "large.bin")));
        Assert.Contains($"bytes={length}-", server.DownloadRanges);
        Assert.Empty(Directory.GetFiles(Path.Combine(engine.StateDirectory, "transfers"), "*.part*"));
    }

    [Fact]
    public async Task ChangedRemoteVersionNeverAppendsToAnOldPartialDownload()
    {
        server.Files["large.bin"] = new ServerFile(new string('a', 300_000));
        server.TruncateDownload = true;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        server.TruncateDownload = false;
        server.Files["large.bin"] = new ServerFile(new string('z', 300_000));
        server.DownloadRanges.Clear();
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
        Assert.Equal("", Assert.Single(server.DownloadRanges));
        Assert.Equal(new string('z', 300_000), File.ReadAllText(Path.Combine(localFolder, "large.bin")));
    }

    [Fact]
    public async Task RetryDeadlineAndPendingPayloadSurviveRestartAndManualRetryOverridesDelay()
    {
        File.WriteAllText(Path.Combine(localFolder, "pending.txt"), "keep these bytes");
        server.FailPut = true;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        var pending = engine.State.ReadPending()["pending.txt"];
        var retry = engine.State.ReadRetries()["pending.txt"];
        Assert.True(retry.NextAttempt > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        Assert.Equal(retry, engine.State.ReadRetries()["pending.txt"]);
        server.FailPut = false;
        server.Requests.Clear();
        await engine.SyncOnceAsync(respectRetryDelay: true);
        Assert.DoesNotContain("PUT pending.txt", server.Requests);
        Assert.Equal(pending.Payload, engine.State.ReadPending()["pending.txt"].Payload);
        Assert.Equal("keep these bytes", File.ReadAllText(pending.Payload!));
        Assert.Equal(1, (await engine.SyncOnceAsync(retryVerification: true, respectRetryDelay: true)).Uploaded);
        Assert.Empty(engine.State.ReadRetries());
    }

    [Fact]
    public async Task LargeDeletionBatchWaitsAcrossRestartWhileOtherUploadsContinue()
    {
        for (var index = 0; index < 20; index++) server.Files[$"remove-{index}.txt"] = new ServerFile("old bytes");
        Assert.Equal(20, (await engine.SyncOnceAsync()).Downloaded);
        foreach (var file in Directory.GetFiles(localFolder)) File.Delete(file);
        File.WriteAllText(Path.Combine(localFolder, "new.txt"), "new bytes");
        var result = await engine.SyncOnceAsync();
        Assert.Equal(1, result.Uploaded);
        Assert.Equal(0, result.Deleted);
        Assert.Equal(20, engine.State.ReadDeletionReview().Length);
        var review = engine.State.ReadDeletionReview();
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        Assert.Equal(review, engine.State.ReadDeletionReview());
        Assert.Equal(0, (await engine.SyncOnceAsync()).Deleted);
        engine.State.ApproveDeletions(review);
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        Assert.Equal(20, (await engine.SyncOnceAsync()).Deleted);
        Assert.Equal("new.txt", Assert.Single(server.Files).Key);
        Assert.Empty(engine.State.ReadDeletionReview());
    }

    [Fact]
    public void DeletionApprovalCannotAuthorizeAnotherRevision()
    {
        var review = Enumerable.Range(0, 100).Select(i => new DeletionCandidate($"file-{i}", "server", "version-1")).ToArray();
        Assert.Equal(100, engine.State.PlanDeletions(review, 100).Count);
        engine.State.ApproveDeletions(review);
        Assert.Empty(engine.State.PlanDeletions(review.Take(5).ToArray(), 100));
        var changed = review.Take(5).Select(p => p with { Version = "version-2" }).ToArray();
        Assert.Equal(5, engine.State.PlanDeletions(changed, 100).Count);
    }
}
