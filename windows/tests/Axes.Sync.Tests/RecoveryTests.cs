using System.Security.Cryptography;
using Axes.Sync;

namespace Axes.Sync.Tests;

public sealed partial class SyncTests
{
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
