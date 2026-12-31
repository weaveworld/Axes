using System.Security.Cryptography;
using Axes.Sync;

namespace Axes.Sync.Tests;

public sealed partial class SyncTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task VerifiedFileRenameUsesMoveAndRecoversOrFallsBack(bool dropResponse, bool unsupported)
    {
        File.WriteAllText(Path.Combine(localFolder, "old.bin"), new string('x', 100_000));
        await engine.SyncOnceAsync();
        File.Move(Path.Combine(localFolder, "old.bin"), Path.Combine(localFolder, "new.bin"));
        server.DropMoveResponse = dropResponse;
        server.SupportsMove = !unsupported;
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
