using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;

namespace Axes.Sync.Tests;

public sealed partial class SyncTests : IAsyncLifetime
{
    private readonly string sandbox = Path.Combine(Path.GetTempPath(), "Axes.Tests", Guid.NewGuid().ToString());
    private readonly WebDavServer server = new();
    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false });
    private string localFolder = null!;
    private SyncEngine engine = null!;

    public async Task InitializeAsync()
    {
        localFolder = Path.Combine(sandbox, "local");
        await server.StartAsync();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
    }

    public async Task DisposeAsync()
    {
        engine.Dispose();
        http.Dispose();
        await server.DisposeAsync();
        var testRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "Axes.Tests")) +
            Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(sandbox).StartsWith(testRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to delete outside the test sandbox.");
        Directory.Delete(sandbox, true);
    }

    [Fact]
    public async Task UploadDateSurvivesQueueAndRestartAtHttpPrecision()
    {
        var date = DateTimeOffset.Parse("2001-02-03T09:35:06.789+05:30");
        var path = Path.Combine(localFolder, "dated.txt");
        File.WriteAllText(path, "original bytes");
        File.SetLastWriteTimeUtc(path, date.UtcDateTime);
        server.FailPut = true;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        var payload = engine.State.ReadPending()["dated.txt"].Payload!;
        Assert.Equal(date.UtcDateTime, File.GetLastWriteTimeUtc(payload));
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        server.FailPut = false;
        server.UploadedDate = (_, modified, nextcloud) =>
        {
            Assert.Equal("Sat, 03 Feb 2001 04:05:06 GMT", modified);
            Assert.True(string.IsNullOrEmpty(nextcloud));
        };
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        var expected = DateTimeOffset.FromUnixTimeSeconds(date.ToUnixTimeSeconds());
        Assert.Equal(expected, server.Files["dated.txt"].Modified);
        Assert.Equal(expected.UtcDateTime, File.GetLastWriteTimeUtc(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadsAndReplacementsPreserveServerDates(bool omitGetModified)
    {
        var date = DateTimeOffset.Parse("2001-02-03T04:05:06Z");
        server.OmitGetModified = omitGetModified;
        server.Files["dated.txt"] = new ServerFile("first") { Modified = date };
        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
        var path = Path.Combine(localFolder, "dated.txt");
        Assert.Equal(date.UtcDateTime, File.GetLastWriteTimeUtc(path));
        server.Files["dated.txt"] = new ServerFile("second") { Modified = date.AddDays(1) };
        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
        Assert.Equal("second", File.ReadAllText(path));
        Assert.Equal(date.AddDays(1).UtcDateTime, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public async Task LocalDateEditsUploadAndRemoteDateEditsAreApplied()
    {
        var date = DateTimeOffset.Parse("2001-02-03T04:05:06Z");
        server.Files["dated.txt"] = new ServerFile("same bytes") { Modified = date };
        await engine.SyncOnceAsync();
        var path = Path.Combine(localFolder, "dated.txt");
        var localDate = date.AddDays(-1);
        File.SetLastWriteTimeUtc(path, localDate.UtcDateTime);
        server.Requests.Clear();
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Equal(localDate, server.Files["dated.txt"].Modified);
        Assert.Equal(localDate.UtcDateTime, File.GetLastWriteTimeUtc(path));
        Assert.Contains("PUT dated.txt", server.Requests);
        server.Files["dated.txt"] = new ServerFile("same bytes") { Modified = date.AddDays(1) };
        Assert.Equal(new SyncResult(0, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.Equal(date.AddDays(1).UtcDateTime, File.GetLastWriteTimeUtc(path));
        server.Requests.Clear();
        server.Files["dated.txt"] = server.Files["dated.txt"] with { Modified = date.AddDays(2) };
        Assert.Equal(new SyncResult(0, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.Equal(date.AddDays(2).UtcDateTime, File.GetLastWriteTimeUtc(path));
        Assert.DoesNotContain("GET dated.txt", server.Requests);
        Assert.DoesNotContain("PUT dated.txt", server.Requests);
    }

    [Theory]
    [InlineData(2001)]
    [InlineData(2035)]
    public async Task DateOnlyUploadKeepsItsIntentAndSnapshotAcrossRestart(int year)
    {
        server.Files["dated.txt"] = new ServerFile("same bytes") { Modified = DateTimeOffset.Parse("2024-01-02T03:04:05Z") };
        await engine.SyncOnceAsync();
        var path = Path.Combine(localFolder, "dated.txt");
        var date = new DateTimeOffset(year, 2, 3, 4, 5, 6, TimeSpan.Zero);
        File.SetLastWriteTimeUtc(path, date.UtcDateTime);
        server.FailPut = true;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        var pending = engine.State.ReadPending()["dated.txt"];
        Assert.Equal(date.ToUnixTimeSeconds(), pending.Modified);
        Assert.Equal("same bytes", File.ReadAllText(pending.Payload!));
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        Assert.Equal(pending, engine.State.ReadPending()["dated.txt"]);
        server.FailPut = false;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Equal(date, server.Files["dated.txt"].Modified);
        Assert.Equal(date.ToUnixTimeSeconds(), engine.State.ReadFiles()["dated.txt"].Modified);
        Assert.Empty(engine.State.ReadPending());
        server.Requests.Clear();
        Assert.Equal(new SyncResult(0, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.DoesNotContain("PUT dated.txt", server.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DateOnlyLostResponseAndLocalUndoRecoverAfterRestart(bool undo)
    {
        var original = DateTimeOffset.Parse("2024-01-02T03:04:05Z");
        var earlier = DateTimeOffset.Parse("2001-02-03T04:05:06Z");
        server.Files["dated.txt"] = new ServerFile("same bytes") { Modified = original };
        await engine.SyncOnceAsync();
        var path = Path.Combine(localFolder, "dated.txt");
        File.SetLastWriteTimeUtc(path, earlier.UtcDateTime);
        server.DropPutResponse = true;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        Assert.Equal("Uploading", engine.State.ReadPending()["dated.txt"].Kind);
        if (undo) File.SetLastWriteTimeUtc(path, original.UtcDateTime);
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        server.Requests.Clear();
        var result = await engine.SyncOnceAsync();
        Assert.Equal(undo ? 1 : 0, result.Uploaded);
        Assert.Equal(0, result.Conflicts);
        Assert.Equal(undo ? original : earlier, server.Files["dated.txt"].Modified);
        Assert.Empty(engine.State.ReadPending());
        if (!undo) Assert.DoesNotContain("PUT dated.txt", server.Requests);
    }

    [Fact]
    public async Task AnotherDateEditDuringUploadIsKeptForTheNextPass()
    {
        server.Files["dated.txt"] = new ServerFile("same bytes") { Modified = DateTimeOffset.Parse("2024-01-02T03:04:05Z") };
        await engine.SyncOnceAsync();
        var path = Path.Combine(localFolder, "dated.txt");
        var first = DateTimeOffset.Parse("2001-02-03T04:05:06Z");
        var latest = first.AddDays(-1);
        File.SetLastWriteTimeUtc(path, first.UtcDateTime);
        server.BeforePut = _ => File.SetLastWriteTimeUtc(path, latest.UtcDateTime);
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Equal(first, server.Files["dated.txt"].Modified);
        Assert.Equal(latest.UtcDateTime, File.GetLastWriteTimeUtc(path));
        server.BeforePut = null;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Equal(latest, server.Files["dated.txt"].Modified);
        Assert.Equal(0, (await engine.SyncOnceAsync()).Uploaded);
    }

    [Fact]
    public async Task DateOnlyEditDoesNotOverwriteConcurrentRemoteContent()
    {
        var date = DateTimeOffset.Parse("2024-01-02T03:04:05Z");
        server.Files["dated.txt"] = new ServerFile("original") { Modified = date };
        await engine.SyncOnceAsync();
        File.SetLastWriteTimeUtc(Path.Combine(localFolder, "dated.txt"), date.AddYears(-10).UtcDateTime);
        server.Files["dated.txt"] = new ServerFile("remote edit") { Modified = date.AddDays(1) };
        var result = await engine.SyncOnceAsync();
        Assert.Equal(1, result.Downloaded);
        Assert.Equal(0, result.Uploaded);
        Assert.Equal(0, result.Conflicts);
        Assert.Equal("remote edit", File.ReadAllText(Path.Combine(localFolder, "dated.txt")));
        Assert.Equal(0, (await engine.SyncOnceAsync()).Uploaded);
    }

    [Fact]
    public async Task MillisecondsWithinTheSameHttpSecondDoNotUpload()
    {
        var date = DateTimeOffset.Parse("2024-01-02T03:04:05Z");
        server.Files["dated.txt"] = new ServerFile("same bytes") { Modified = date };
        await engine.SyncOnceAsync();
        File.SetLastWriteTimeUtc(Path.Combine(localFolder, "dated.txt"), date.AddMilliseconds(500).UtcDateTime);
        server.Requests.Clear();
        Assert.Equal(0, (await engine.SyncOnceAsync()).Uploaded);
        Assert.DoesNotContain("PUT dated.txt", server.Requests);
    }

    [Fact]
    public async Task DateMigrationPreservesLegacyPendingUploadsAndSeedsUnchangedFiles()
    {
        server.Files["same.txt"] = new ServerFile("same bytes") { Modified = DateTimeOffset.Parse("2024-01-02T03:04:05Z") };
        await engine.SyncOnceAsync();
        File.WriteAllText(Path.Combine(localFolder, "pending.txt"), "pending bytes");
        server.FailPut = true;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        var pending = engine.State.ReadPending()["pending.txt"];
        var statePath = Path.Combine(engine.StateDirectory, "state.db");
        engine.Dispose();
        using (var db = new SqliteConnection($"Data Source={statePath};Pooling=False"))
        {
            db.Open();
            db.CreateCollation("PATH", StringComparer.OrdinalIgnoreCase.Compare);
            using var command = db.CreateCommand();
            command.CommandText = "DROP TABLE file_dates; ALTER TABLE pending DROP COLUMN modified;";
            command.ExecuteNonQuery();
        }
        using (var readOnly = new SyncState(statePath, server.Root.AbsoluteUri + "\n", readOnly: true))
        {
            Assert.Null(readOnly.ReadFiles()["same.txt"].Modified);
            Assert.Equal(pending with { Modified = null }, readOnly.ReadPending()["pending.txt"]);
        }
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        Assert.Equal(pending with { Modified = null }, engine.State.ReadPending()["pending.txt"]);
        Assert.Equal("pending bytes", File.ReadAllText(pending.Payload!));
        server.FailPut = false;
        server.Requests.Clear();
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.DoesNotContain("PUT same.txt", server.Requests);
        Assert.NotNull(engine.State.ReadFiles()["same.txt"].Modified);
        Assert.Empty(engine.State.ReadPending());
    }

    [Fact]
    public async Task UpgradeUsesTheCachedVersionDateBeforeTheFirstNewScan()
    {
        var original = DateTimeOffset.Parse("2024-01-02T03:04:05Z");
        var earlier = DateTimeOffset.Parse("2001-02-03T04:05:06Z");
        server.Files["dated.txt"] = new ServerFile("same bytes") { Modified = original };
        await engine.SyncOnceAsync();
        var database = Path.Combine(engine.StateDirectory, "state.db");
        engine.Dispose();
        File.SetLastWriteTimeUtc(Path.Combine(localFolder, "dated.txt"), earlier.UtcDateTime);
        using (var db = new SqliteConnection($"Data Source={database};Pooling=False"))
        {
            db.Open();
            db.CreateCollation("PATH", StringComparer.OrdinalIgnoreCase.Compare);
            using var command = db.CreateCommand();
            command.CommandText = "DROP TABLE file_dates; ALTER TABLE pending DROP COLUMN modified;";
            command.ExecuteNonQuery();
        }
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        Assert.Equal(original.ToUnixTimeSeconds(), engine.State.ReadFiles()["dated.txt"].Modified);
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Equal(earlier, server.Files["dated.txt"].Modified);
    }

    [Fact]
    public async Task DateRepairDoesNotStampAnEditMadeAfterTheLocalScan()
    {
        var date = DateTimeOffset.Parse("2001-02-03T04:05:06Z");
        server.Files["dated.txt"] = new ServerFile("same bytes") { Modified = date };
        await engine.SyncOnceAsync();
        var path = Path.Combine(localFolder, "dated.txt");
        var edited = date.AddYears(10).UtcDateTime;
        server.DuringListing = () => { File.WriteAllText(path, "new edit"); File.SetLastWriteTimeUtc(path, edited); };
        await engine.SyncOnceAsync();
        Assert.Equal("new edit", File.ReadAllText(path));
        Assert.Equal(edited, File.GetLastWriteTimeUtc(path));
        Assert.Equal("same bytes", server.Files["dated.txt"].Content);
    }

    [Fact]
    public async Task EditDuringUploadKeepsItsOwnModificationDate()
    {
        var path = Path.Combine(localFolder, "dated.txt");
        File.WriteAllText(path, "staged");
        File.SetLastWriteTimeUtc(path, DateTimeOffset.Parse("2001-02-03T04:05:06Z").UtcDateTime);
        var edited = DateTimeOffset.Parse("2011-02-03T04:05:06Z").UtcDateTime;
        server.BeforePut = _ => { File.WriteAllText(path, "later edit"); File.SetLastWriteTimeUtc(path, edited); };
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Equal("staged", server.Files["dated.txt"].Content);
        Assert.Equal(edited, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public async Task DeleteRechecksChildrenUnderLockAndReleasesItOnFailure()
    {
        server.Directories["folder"] = 0;
        await engine.SyncOnceAsync();
        Directory.Delete(Path.Combine(localFolder, "folder"));
        server.BeforeLock = path => server.Files[path + "/late.txt"] = new ServerFile("concurrent");
        await Assert.ThrowsAsync<IOException>(() => engine.SyncOnceAsync());
        Assert.Contains("UNLOCK folder", server.Requests);
        Assert.DoesNotContain("DELETE folder", server.Requests);
        Assert.Equal("concurrent", server.Files["folder/late.txt"].Content);
        await engine.SyncOnceAsync();
        Assert.Equal("concurrent", File.ReadAllText(Path.Combine(localFolder, "folder", "late.txt")));
    }

    [Fact]
    public async Task MissingLockSupportNeverFallsBackToRecursiveDelete()
    {
        server.SupportsLocks = false;
        Directory.CreateDirectory(Path.Combine(localFolder, "folder"));
        await engine.SyncOnceAsync();
        Directory.Delete(Path.Combine(localFolder, "folder"));
        await Assert.ThrowsAsync<IOException>(() => engine.SyncOnceAsync());
        Assert.DoesNotContain("DELETE folder", server.Requests);
        Assert.Contains("folder", engine.State.ReadDirectories());
        server.SupportsLocks = true;
        await engine.SyncOnceAsync();
        Assert.DoesNotContain("folder", server.Directories.Keys);
    }

    [Fact]
    public void StartupOnlyCleansOwnedSnapshotsAndRejectsExternalPayloads()
    {
        var transfers = Path.Combine(engine.StateDirectory, "transfers");
        var orphan = Path.Combine(transfers, Guid.NewGuid() + ".download");
        var other = Path.Combine(transfers, "notes.upload");
        var external = Path.Combine(sandbox, Guid.NewGuid() + ".upload");
        File.WriteAllText(orphan, "partial");
        File.WriteAllText(other, "keep");
        File.WriteAllText(external, "keep");
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        Assert.False(File.Exists(orphan));
        Assert.True(File.Exists(other));
        engine.State.Queue("bad.txt", "Upload", "hash", external);
        Assert.Throws<IOException>(() => engine.State.ReadPending());
        Assert.Equal("keep", File.ReadAllText(external));
    }

    [Fact]
    public async Task DisappearingDownloadRetiresTheQueueEntryAfterRestart()
    {
        server.Files["ghost.txt"] = new ServerFile("gone");
        server.FailGetPath = "ghost.txt";
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        engine.Dispose();
        server.Files.Clear();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        await engine.SyncOnceAsync();
        Assert.Empty(engine.State.ReadPending());
        Assert.Empty(engine.State.ReadFiles());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewDescendantsUseServerParentSpelling(bool supportsSync)
    {
        server.SupportsSync = supportsSync;
        server.Directories["Folder"] = 0;
        var folder = Directory.CreateDirectory(Path.Combine(localFolder, "folder", "Child"));
        File.WriteAllText(Path.Combine(folder.FullName, "file.txt"), "new");
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Contains("Folder/Child", server.Directories.Keys);
        Assert.Equal("new", server.Files["Folder/Child/file.txt"].Content);
        Assert.Equal(new SyncResult(0, 0, 0, 0, 0), await engine.SyncOnceAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task LocalDeleteAfterLostPutResponseChecksRemoteBytes(bool overwrite, bool edited)
    {
        var file = Path.Combine(localFolder, "file.txt");
        if (overwrite)
        {
            server.Files["file.txt"] = new ServerFile("before");
            await engine.SyncOnceAsync();
        }
        File.WriteAllText(file, "uploaded");
        server.DropPutResponse = true;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        File.Delete(file);
        server.FailGetPath = "file.txt";
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        server.FailGetPath = null;
        if (edited)
            server.Files["file.txt"] = new ServerFile("later");
        var result = await engine.SyncOnceAsync();
        var preserve = !overwrite || edited;
        Assert.Equal(preserve ? 0 : 1, result.Deleted);
        Assert.Equal(preserve, File.Exists(file));
        Assert.Equal(preserve, server.Files.ContainsKey("file.txt"));
        if (preserve)
            Assert.Equal(edited ? "later" : "uploaded", File.ReadAllText(file));
        Assert.Empty(engine.State.ReadPending());
        Assert.Empty(Directory.GetFiles(Path.Combine(engine.StateDirectory, "transfers")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnconfirmedUploadAndParentDeletionConverge(bool remoteEdit)
    {
        var folder = Directory.CreateDirectory(Path.Combine(localFolder, "folder"));
        var file = Path.Combine(folder.FullName, "file");
        File.WriteAllText(file, "mine");
        server.DropPutResponse = true;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        Directory.Delete(folder.FullName, true);
        if (remoteEdit)
            server.Files["folder/file"] = new ServerFile("theirs");
        await engine.SyncOnceAsync();
        Assert.True(Directory.Exists(folder.FullName));
        Assert.True(server.Directories.ContainsKey("folder"));
        Assert.Equal(remoteEdit ? "theirs" : "mine", File.ReadAllText(file));
        Assert.Empty(engine.State.ReadPending());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnsentOrRejectedUploadCannotDeleteAnIndependentRemoteCreation(bool offline)
    {
        var file = Path.Combine(localFolder, "file.txt");
        File.WriteAllText(file, "same");
        if (offline)
        {
            server.FailListing = true;
            await Assert.ThrowsAsync<HttpRequestException>(() => engine.SyncOnceAsync());
            server.FailListing = false;
        }
        else
        {
            server.FailPut = true;
            for (var i = 1; i <= 3; i++)
            {
                Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
                Assert.Equal(i, engine.State.ReadPending()["file.txt"].Attempts);
            }
            server.FailPut = false;
        }
        File.Delete(file);
        server.Files["file.txt"] = new ServerFile("same");
        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
        Assert.Equal("same", File.ReadAllText(file));
        Assert.Empty(engine.State.ReadPending());
    }

    private sealed class OfflinePutHandler() : DelegatingHandler(new HttpClientHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            request.Method == HttpMethod.Put ? throw new HttpRequestException("Offline") : base.SendAsync(request, token);
    }

    [Fact]
    public async Task FailedFirstPutCannotDeleteAnIdenticalRemoteCreation()
    {
        engine.Dispose();
        using var offline = new HttpClient(new OfflinePutHandler());
        engine = new SyncEngine(localFolder, new WebDavClient(offline, server.Root));
        var file = Path.Combine(localFolder, "draft");
        File.WriteAllText(file, "");
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        File.Delete(file);
        server.Files["draft"] = new ServerFile("");
        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
        Assert.True(server.Files.ContainsKey("draft"));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task DamagedSnapshotIsNeverSentAndIsRestagedOnRetry()
    {
        var file = Path.Combine(localFolder, "note");
        File.WriteAllText(file, "original");
        await engine.SyncOnceAsync();
        File.WriteAllText(file, "latest");
        server.FailPut = true;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        server.FailPut = false;
        File.WriteAllText(engine.State.ReadPending()["note"].Payload!, "damaged");
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        Assert.Equal("original", server.Files["note"].Content);
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Equal("latest", server.Files["note"].Content);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TouchDoesNotConflictWithLocalEdits(bool omitGetTag)
    {
        server.OmitGetETag = omitGetTag;
        server.Files["note"] = new ServerFile("original");
        await engine.SyncOnceAsync();
        Assert.Equal(server.Files["note"].ETag, engine.State.ReadFiles()["note"].ETag);
        server.Files["note"] = new ServerFile("original");
        File.WriteAllText(Path.Combine(localFolder, "note"), "my edit");
        Assert.Equal(new SyncResult(1, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.Equal("my edit", server.Files["note"].Content);
    }

    [Fact]
    public async Task RepeatedPageExpiryFallsBackToACompleteListing()
    {
        server.ReportPageSize = 1;
        server.Files["a"] = new ServerFile("a");
        server.Files["b"] = new ServerFile("b");
        server.DuringListing = () =>
        {
            server.ExpireToken = true;
            if (server.Requests.Count > 10) server.FailListing = true;
        };
        Assert.Equal(2, (await engine.SyncOnceAsync()).Downloaded);
        Assert.Equal(4, server.Requests.Count(r => r.StartsWith("REPORT ")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PartialResponseNeverReplacesTheLocalFileOrAdvancesItsBaseline(bool shortBody)
    {
        var path = Path.Combine(localFolder, "note");
        File.WriteAllText(path, "original");
        await engine.SyncOnceAsync();
        var baseline = engine.State.ReadFiles()["note"];
        server.Files["note"] = new ServerFile("full-content");
        server.ShortBody = shortBody;
        server.PartialDownload = !shortBody;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        Assert.Equal("original", File.ReadAllText(path));
        Assert.Equal(baseline, engine.State.ReadFiles()["note"]);
        Assert.Single(engine.State.ReadPending());
        server.ShortBody = false;
        server.PartialDownload = false;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
        Assert.Equal("full-content", File.ReadAllText(path));
        Assert.Empty(engine.State.ReadPending());
    }

    [Theory]
    [InlineData("original")]
    [InlineData("third revision")]
    public async Task LocalRevisionAfterLostPutSurvivesVerificationFailureAndRestart(string latest)
    {
        var path = Path.Combine(localFolder, "note");
        File.WriteAllText(path, "original");
        await engine.SyncOnceAsync();
        File.WriteAllText(path, "changed");
        server.DropPutResponse = true;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        Assert.Equal("changed", server.Files["note"].Content);
        File.WriteAllText(path, latest);
        server.FailGetPath = "note";
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        Assert.Equal("changed", File.ReadAllText(engine.State.ReadPending()["note"].Payload!));
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        server.FailGetPath = null;
        Assert.Equal(new SyncResult(1, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.Equal(latest, server.Files["note"].Content);
        Assert.Equal(latest, File.ReadAllText(path));
        Assert.Empty(engine.State.ReadPending());
        Assert.Empty(Directory.GetFiles(Path.Combine(engine.StateDirectory, "transfers")));
    }

    [Fact]
    public async Task UndoAfterLostPutDoesNotOverwriteIndependentRemoteEdit()
    {
        var path = Path.Combine(localFolder, "note");
        File.WriteAllText(path, "original");
        await engine.SyncOnceAsync();
        File.WriteAllText(path, "changed");
        server.DropPutResponse = true;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        File.WriteAllText(path, "original");
        server.Files["note"] = new ServerFile("later remote edit");
        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
        Assert.Equal("later remote edit", server.Files["note"].Content);
        Assert.Equal("later remote edit", File.ReadAllText(path));
    }

    [Fact]
    public async Task LockedFileAllowsUnrelatedDeletesInBothDirections()
    {
        File.WriteAllText(Path.Combine(localFolder, "local.txt"), "local");
        server.Files["remote.txt"] = new ServerFile("remote");
        await engine.SyncOnceAsync();
        File.Delete(Path.Combine(localFolder, "local.txt"));
        server.Files.TryRemove("remote.txt", out _);
        File.WriteAllText(Path.Combine(localFolder, "busy"), "other"); // Same length as the deleted file.
        using var busy = File.Open(Path.Combine(localFolder, "busy"), FileMode.Open, FileAccess.Write, FileShare.None);
        Assert.Equal(new SyncResult(0, 0, 2, 0, 1), await engine.SyncOnceAsync());
        Assert.Empty(server.Files);
        Assert.False(File.Exists(Path.Combine(localFolder, "remote.txt")));
        Assert.Equal("busy", Assert.Single(engine.State.ReadPending()).Key);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdlePollingRotatesLargeTreesAndConfirmsCrossFolderMoves(bool supportsSync)
    {
        server.SupportsSync = supportsSync;
        for (var i = 0; i < 80; i++)
            server.Directories[$"dir{i:D2}"] = 0;
        server.Files["dir00/file"] = new ServerFile("original");
        await engine.SyncOnceAsync();
        server.Requests.Clear();
        await engine.SyncOnceAsync(backgroundPoll: true);
        Assert.Equal(65, server.Requests.Count);
        Assert.DoesNotContain(server.Requests, r => r.EndsWith(" dir79"));
        server.Requests.Clear();
        await engine.SyncOnceAsync(backgroundPoll: true);
        Assert.Equal(17, server.Requests.Count);
        Assert.Contains(server.Requests, r => r.EndsWith(" dir79"));

        server.Files.TryRemove("dir00/file", out _);
        server.Files["dir79/file"] = new ServerFile("original");
        server.FailGetPath = "dir79/file";
        Assert.Equal(1, (await engine.SyncOnceAsync(backgroundPoll: true)).Failed);
        Assert.True(File.Exists(Path.Combine(localFolder, "dir00", "file")));
        server.FailGetPath = null;
        await engine.SyncOnceAsync(backgroundPoll: true);
        Assert.True(File.Exists(Path.Combine(localFolder, "dir79", "file")));
        Assert.False(File.Exists(Path.Combine(localFolder, "dir00", "file")));
        server.Requests.Clear();
        await engine.SyncOnceAsync();
        Assert.Equal(81, server.Requests.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" and edit")]
    public async Task UnreadableRenameKeepsOriginalUntilUpload(string edit)
    {
        var old = Path.Combine(localFolder, "old");
        var renamed = Path.Combine(localFolder, "new");
        File.WriteAllText(old, "preserve");
        await engine.SyncOnceAsync();
        File.Move(old, renamed);
        File.AppendAllText(renamed, edit);
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        using (File.Open(renamed, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
            Assert.Equal("preserve", server.Files["old"].Content);
        }
        await engine.SyncOnceAsync();
        Assert.Equal("preserve" + edit, server.Files["new"].Content);
        Assert.DoesNotContain("old", server.Files.Keys);
    }

    [Fact]
    public async Task WatcherRenameProtectsOriginalWhenEditorReplacesTheDestination()
    {
        var old = Path.Combine(localFolder, "old");
        var target = Path.Combine(localFolder, "new");
        File.WriteAllText(old, "preserve");
        await engine.SyncOnceAsync();
        File.Move(old, target);
        var replacement = Path.Combine(sandbox, "editor-save");
        File.WriteAllText(replacement, "replaced file");
        File.Move(replacement, target, true);
        var moves = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["old"] = "new" };
        using (File.Open(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(1, (await engine.SyncOnceAsync(renames: moves)).Failed);
            Assert.Equal("preserve", server.Files["old"].Content);
        }
        await engine.SyncOnceAsync(renames: moves);
        Assert.Equal("replaced file", server.Files["new"].Content);
        Assert.DoesNotContain("old", server.Files.Keys);
    }

    [Fact]
    public async Task InitialMergeTransfersBothWaysAndSecondPassIsIdle()
    {
        File.WriteAllText(Path.Combine(localFolder, "local.txt"), "local");
        File.WriteAllText(Path.Combine(localFolder, "same.txt"), "same");
        server.Files["remote.txt"] = new ServerFile("remote");
        server.Files["same.txt"] = new ServerFile("same");

        var result = await engine.SyncOnceAsync();

        Assert.Equal(new SyncResult(1, 1, 0, 0, 0), result);
        Assert.Equal("local", server.Files["local.txt"].Content);
        Assert.Equal("remote", File.ReadAllText(Path.Combine(localFolder, "remote.txt")));
        Assert.Equal(3, engine.State.ReadFiles().Count);
        Assert.Empty(engine.State.ReadPending());
        server.Requests.Clear();
        Assert.Equal(new SyncResult(0, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.DoesNotContain(server.Requests, r => r.StartsWith("PUT ") || r.StartsWith("GET "));
        Assert.DoesNotContain(server.Files.Keys, p => p.StartsWith(".axes-sync"));
    }

    [Fact]
    public async Task FileListingsWithoutEmptyResourceTypeStillSynchronize()
    {
        server.OmitFileResourceType = true;
        server.Files["remote.txt"] = new ServerFile("remote content");
        File.WriteAllText(Path.Combine(localFolder, "local.txt"), "local content");

        Assert.Equal(new SyncResult(1, 1, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.Equal("remote content", File.ReadAllText(Path.Combine(localFolder, "remote.txt")));
        Assert.Equal("local content", server.Files["local.txt"].Content);
        Assert.Equal(new SyncResult(0, 0, 0, 0, 0), await engine.SyncOnceAsync());
    }

    [Fact]
    public async Task CollectionHrefsMayUseUnescapedAtSigns()
    {
        server.Directories["@@"] = 0;
        server.Files["@@/remote.txt"] = new ServerFile("nested remote content");

        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
        Assert.Equal("nested remote content", File.ReadAllText(Path.Combine(localFolder, "@@", "remote.txt")));
    }

    [Fact]
    public async Task NestedUnicodeAndReservedUrlCharactersRoundTrip()
    {
        var folder = Path.Combine(localFolder, "ű # %");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a & b!.txt"), "unicode payload");

        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        server.Files["ű # %/a & b!.txt"] = new ServerFile("remote edit");
        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
        Assert.Equal("remote edit", File.ReadAllText(Path.Combine(folder, "a & b!.txt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyFoldersSurviveRestartRenameAndDeleteInBothDirections(bool supportsSync)
    {
        server.SupportsSync = supportsSync;
        Directory.CreateDirectory(Path.Combine(localFolder, "local", "nested"));
        server.Directories["remote"] = 0;
        await engine.SyncOnceAsync();
        Assert.Contains("local/nested", server.Directories.Keys);
        Assert.True(Directory.Exists(Path.Combine(localFolder, "remote")));

        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        Directory.Move(Path.Combine(localFolder, "local"), Path.Combine(localFolder, "moved"));
        server.Directories.TryRemove("remote", out _);
        server.Directories["remote-new"] = 0;
        await engine.SyncOnceAsync();
        Assert.Contains("moved/nested", server.Directories.Keys);
        Assert.DoesNotContain("local", server.Directories.Keys);
        Assert.False(Directory.Exists(Path.Combine(localFolder, "remote")));
        Assert.True(Directory.Exists(Path.Combine(localFolder, "remote-new")));

        Directory.Delete(Path.Combine(localFolder, "moved"), true);
        server.Directories.TryRemove("remote-new", out _);
        await engine.SyncOnceAsync();
        Assert.Empty(engine.State.ReadDirectories());
        Assert.Single(server.Directories);
        Assert.False(Directory.Exists(Path.Combine(localFolder, "remote-new")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TargetedPassLeavesSiblingChangesForTheNextPoll(bool supportsSync)
    {
        server.SupportsSync = supportsSync;
        server.Directories["a"] = server.Directories["b"] = 0;
        server.Files["b/remote.txt"] = new ServerFile("original");
        await engine.SyncOnceAsync();
        File.WriteAllText(Path.Combine(localFolder, "a", "new.txt"), "upload");
        File.WriteAllText(Path.Combine(localFolder, "b", "later.txt"), "local");
        server.Files["b/remote.txt"] = new ServerFile("edited");
        server.Files["root.txt"] = new ServerFile("unrelated");
        server.Requests.Clear();
        server.FailListingPath = "b";
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "a/new.txt" };
        Assert.Equal(1, (await engine.SyncOnceAsync(changes: changed)).Uploaded);
        Assert.DoesNotContain(server.Requests, r => r.EndsWith(" b"));
        Assert.DoesNotContain("b/later.txt", server.Files.Keys);
        Assert.False(File.Exists(Path.Combine(localFolder, "root.txt")));
        Assert.Equal("original", File.ReadAllText(Path.Combine(localFolder, "b", "remote.txt")));

        server.FailListingPath = null;
        Assert.Equal(new SyncResult(1, 2, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.Equal("edited", File.ReadAllText(Path.Combine(localFolder, "b", "remote.txt")));
    }

    [Fact]
    public async Task IndependentFoldersAreListedConcurrentlyWithABound()
    {
        for (var i = 0; i < 10; i++)
            server.Directories[$"child{i}"] = 0;
        var active = 0;
        var maximum = 0;
        var concurrent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.BeforeListing = async path =>
        {
            if (path.Length == 0)
                return;
            lock (concurrent)
            {
                maximum = Math.Max(maximum, ++active);
                if (active >= 2)
                    concurrent.TrySetResult();
            }
            await concurrent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            lock (concurrent)
                active--;
        };
        await engine.SyncOnceAsync();
        Assert.InRange(maximum, 2, 4);
        Assert.Equal(10, engine.State.ReadDirectories().Count);
    }

    [Fact]
    public async Task NotificationsForOurOwnDownloadsDoNotContactTheServer()
    {
        server.Directories["folder"] = 0;
        server.Files["folder/file.txt"] = new ServerFile("original");
        await engine.SyncOnceAsync();
        server.Requests.Clear();
        await engine.SyncOnceAsync(changes: new HashSet<string> { "folder", "folder/file.txt" });
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task DirectoryRemovedWhileListingIsRecheckedFromItsParent()
    {
        server.Directories["vanishing"] = 0;
        await engine.SyncOnceAsync();
        var count = 0;
        server.DuringListing = () =>
        {
            if (++count == 2)
                server.Directories.TryRemove("vanishing", out _);
        };
        await engine.SyncOnceAsync();
        Assert.False(Directory.Exists(Path.Combine(localFolder, "vanishing")));
        Assert.Empty(engine.State.ReadDirectories());
    }

    [Fact]
    public async Task BatchedParentAndDescendantEventsRemoveIntermediateDirectories()
    {
        var folder = Path.Combine(localFolder, "outer");
        Directory.CreateDirectory(Path.Combine(folder, "inner", "empty"));
        await engine.SyncOnceAsync();
        Directory.Delete(folder, true);
        await engine.SyncOnceAsync(changes: new HashSet<string> { "outer", "outer/inner/empty" });
        Assert.Single(server.Directories);
        Assert.Empty(engine.State.ReadDirectories());
    }

    [Fact]
    public async Task InterruptedPollDoesNotPublishPartialTokensOrCountAsAFailedUpload()
    {
        server.Directories["folder"] = 0;
        await engine.SyncOnceAsync();
        server.Files["server.txt"] = new ServerFile("remote");
        File.WriteAllText(Path.Combine(localFolder, "file.txt"), "local");
        using var interrupted = new CancellationTokenSource();
        server.DuringListing = interrupted.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            engine.SyncOnceAsync(interruptListing: interrupted.Token));
        Assert.Equal(0, Assert.Single(engine.State.ReadPending()).Value.Attempts);
        server.DuringListing = null;
        Assert.Equal(1, (await engine.SyncOnceAsync(changes: new HashSet<string> { "file.txt" })).Uploaded);
        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
    }

    [Fact]
    public async Task ExcludedRemoteChildPreventsRecursiveDirectoryDeletion()
    {
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root), ["folder/private"]);
        server.Directories["folder"] = 0;
        server.Files["folder/private"] = new ServerFile("keep");
        await engine.SyncOnceAsync();
        Directory.Delete(Path.Combine(localFolder, "folder"));
        await Assert.ThrowsAsync<IOException>(() => engine.SyncOnceAsync());
        Assert.DoesNotContain("DELETE folder", server.Requests);
        Assert.Equal("keep", server.Files["folder/private"].Content);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChildEditWinsAgainstParentDeletion(bool localEdit)
    {
        server.Directories["folder"] = 0;
        server.Files["folder/file.txt"] = new ServerFile("original");
        await engine.SyncOnceAsync();
        var folder = Path.Combine(localFolder, "folder");
        if (localEdit)
        {
            server.Directories.TryRemove("folder", out _);
            server.Files.Clear();
            File.WriteAllText(Path.Combine(folder, "file.txt"), "edited");
        }
        else
        {
            Directory.Delete(folder, true);
            server.Files["folder/file.txt"] = new ServerFile("edited");
        }
        await engine.SyncOnceAsync();
        Assert.Equal("edited", server.Files["folder/file.txt"].Content);
        Assert.Equal("edited", File.ReadAllText(Path.Combine(folder, "file.txt")));
        Assert.Contains("folder", engine.State.ReadDirectories());
    }

    [Fact]
    public async Task FailedFolderRenamePreservesOriginalUntilCopySucceeds()
    {
        server.SupportsMove = false;
        var folder = Path.Combine(localFolder, "old");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "file.txt"), "preserve");
        await engine.SyncOnceAsync();
        Directory.Move(folder, Path.Combine(localFolder, "new"));
        server.FailPut = true;
        var changed = new HashSet<string> { "old", "new" };
        Assert.Equal(1, (await engine.SyncOnceAsync(changes: changed)).Failed);
        Assert.Equal("preserve", server.Files["old/file.txt"].Content);
        Assert.Contains("old", server.Directories.Keys);
        server.FailPut = false;
        await engine.SyncOnceAsync();
        Assert.Equal("preserve", server.Files["new/file.txt"].Content);
        Assert.DoesNotContain("old", server.Directories.Keys);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LockedFileDoesNotBlockOtherTransfersOrPropagateADeletion(bool tracked)
    {
        var path = Path.Combine(localFolder, "busy.txt");
        File.WriteAllText(path, "old");
        if (tracked)
            await engine.SyncOnceAsync();
        File.WriteAllText(path, "edit");
        File.WriteAllText(Path.Combine(localFolder, "other.txt"), "upload");
        server.Files["from-server.txt"] = new ServerFile("download");
        var retries = new List<string>();
        engine.RetryRequested += retries.Add;
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(new SyncResult(1, 1, 0, 0, 1), await engine.SyncOnceAsync());
            Assert.Equal("upload", server.Files["other.txt"].Content);
            Assert.Equal("download", File.ReadAllText(Path.Combine(localFolder, "from-server.txt")));
            Assert.Equal(tracked ? "old" : null, server.Files.GetValueOrDefault("busy.txt")?.Content);
            Assert.Equal("busy.txt", Assert.Single(retries));
            Assert.Equal("ReadLocal", Assert.Single(engine.State.ReadPending()).Value.Kind);
        }
        Assert.Equal(1, (await engine.SyncOnceAsync(changes: new HashSet<string>(retries))).Uploaded);
        Assert.Equal("edit", server.Files["busy.txt"].Content);
        Assert.Empty(engine.State.ReadPending());
    }

    [Fact]
    public async Task LockedQueuedUploadRetainsItsSnapshotUntilNewContentCanBeRead()
    {
        var path = Path.Combine(localFolder, "queued.txt");
        File.WriteAllText(path, "snapshot");
        server.FailPut = true;
        var retries = new List<string>();
        engine.RetryRequested += retries.Add;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        Assert.Equal("queued.txt", Assert.Single(retries));
        var payload = engine.State.ReadPending()["queued.txt"].Payload!;
        server.FailPut = false;
        File.WriteAllText(path, "newer");
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        Assert.Equal(payload, engine.State.ReadPending()["queued.txt"].Payload);
        Assert.Equal("snapshot", File.ReadAllText(payload));
        Assert.Empty(server.Files);
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Equal("newer", server.Files["queued.txt"].Content);
        Assert.False(File.Exists(payload));
    }

    [Fact]
    public async Task EditDuringUploadIsPickedUpByTheNextWatcherBatch()
    {
        var path = Path.Combine(localFolder, "file.txt");
        File.WriteAllText(path, "staged");
        server.BeforePut = _ => File.WriteAllText(path, "later edit");
        var changed = new HashSet<string> { "file.txt" };
        Assert.Equal(1, (await engine.SyncOnceAsync(changes: changed)).Uploaded);
        Assert.Equal("staged", server.Files["file.txt"].Content);
        Assert.Equal("later edit", File.ReadAllText(path));
        server.BeforePut = null;
        Assert.Equal(1, (await engine.SyncOnceAsync(changes: changed)).Uploaded);
        Assert.Equal("later edit", server.Files["file.txt"].Content);
    }

    [Fact]
    public async Task TransferProgressReportsBytesAndClearsAfterSuccessAndFailure()
    {
        var client = new WebDavClient(http, server.Root);
        var source = Path.Combine(sandbox, "source");
        var destination = Path.Combine(sandbox, "destination");
        File.WriteAllText(source, new string('x', 500000));
        FileTransfer? observed = null;
        server.BeforePut = _ => observed = client.CurrentTransfer;
        await using var input = File.OpenRead(source);
        await client.UploadAsync("sample", input, null, false, default);
        Assert.NotNull(observed);
        Assert.Equal("Uploading", observed.Action);
        Assert.Equal("sample", observed.Path);
        Assert.Equal(500000L, observed.Total);
        Assert.Equal(observed.Total, observed.Bytes);
        Assert.Equal(500000L, client.UploadedBytes);
        Assert.Null(client.CurrentTransfer);
        server.TruncateDownload = true;
        await Assert.ThrowsAnyAsync<IOException>(() => client.DownloadAsync("sample", destination, null, default));
        Assert.Null(client.CurrentTransfer);
        Assert.Equal(500000L, client.UploadedBytes);
    }

    [Fact]
    public async Task UploadByteCountIncludesAllConcurrentFiles()
    {
        var client = new WebDavClient(http, server.Root);
        await Task.WhenAll(Enumerable.Range(0, 3).Select(async index =>
        {
            await using var source = new MemoryStream(new byte[128 * 1024]);
            await client.UploadAsync($"sample-{index}", source, null, false, default);
        }));
        Assert.Equal(3 * 128 * 1024, client.UploadedBytes);
        Assert.Null(client.CurrentTransfer);
    }

    [Fact]
    public async Task OfflineUploadIsDurableAndRetriesAfterRestart()
    {
        File.WriteAllText(Path.Combine(localFolder, "offline.txt"), "survives restart");
        server.FailListing = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => engine.SyncOnceAsync());
        var change = Assert.Single(engine.State.ReadPending()).Value;
        Assert.Equal("Upload", change.Kind);
        Assert.Equal(1, change.Attempts);
        Assert.Null(change.Payload);
        Assert.Equal("survives restart", File.ReadAllText(Path.Combine(localFolder, "offline.txt")));
        Assert.Empty(Directory.GetFiles(Path.Combine(engine.StateDirectory, "transfers")));

        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        server.FailListing = false;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Equal("survives restart", server.Files["offline.txt"].Content);
        Assert.Empty(engine.State.ReadPending());
        Assert.Empty(Directory.GetFiles(Path.Combine(engine.StateDirectory, "transfers")));
    }

    [Fact]
    public async Task TrackedDeletionsPropagateBothWaysAndKeepLocalRecoveryCopy()
    {
        File.WriteAllText(Path.Combine(localFolder, "delete-remote.txt"), "one");
        File.WriteAllText(Path.Combine(localFolder, "delete-local.txt"), "two");
        await engine.SyncOnceAsync();
        File.Delete(Path.Combine(localFolder, "delete-remote.txt"));
        server.Files.TryRemove("delete-local.txt", out _);

        Assert.Equal(2, (await engine.SyncOnceAsync()).Deleted);
        Assert.Empty(server.Files);
        Assert.False(File.Exists(Path.Combine(localFolder, "delete-local.txt")));
        Assert.Empty(engine.State.ReadFiles());
        var recovery = Directory.GetFiles(Path.Combine(engine.StateDirectory, "recovery"), "*",
            SearchOption.AllDirectories);
        Assert.Equal("two", File.ReadAllText(Assert.Single(recovery)));
    }

    [Fact]
    public async Task ConcurrentEditsPreserveLocalConflictAndKeepRemoteVersion()
    {
        File.WriteAllText(Path.Combine(localFolder, "report.txt"), "base");
        await engine.SyncOnceAsync();
        File.WriteAllText(Path.Combine(localFolder, "report.txt"), "local edit");
        server.Files["report.txt"] = new ServerFile("remote edit");

        Assert.Equal(1, (await engine.SyncOnceAsync()).Conflicts);
        Assert.Equal("remote edit", File.ReadAllText(Path.Combine(localFolder, "report.txt")));
        var conflict = Assert.Single(Directory.GetFiles(localFolder, "*conflict*"));
        Assert.Equal("report.conflict.txt", Path.GetFileName(conflict));
        Assert.Equal("local edit", File.ReadAllText(conflict));
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Equal("local edit", server.Files[Path.GetFileName(conflict)].Content);
        Assert.Equal("remote edit", server.Files["report.txt"].Content);
    }

    [Theory]
    [InlineData("report.txt", "report.conflict.3.txt")]
    [InlineData("report.conflict.txt", "report.conflict.3.txt")]
    [InlineData("report.conflict.2.txt", "report.conflict.3.txt")]
    [InlineData("report (conflict ccc646e5e52b4a4e84d869502b021e9b) (conflict b707bb25e9ca461fadf6873b69d2fe92).txt",
        "report.conflict.3.txt")]
    [InlineData("report", "report.conflict.3")]
    [InlineData("report.conflict", "report.conflict.3")]
    public async Task ConflictNamesStayShortAndPreserveExistingCopies(string name, string expected)
    {
        var extension = name.Contains(".txt", StringComparison.Ordinal) ? ".txt" : "";
        File.WriteAllText(Path.Combine(localFolder, "report.conflict" + extension), "older local copy");
        server.Files["report.conflict.2" + extension] = new ServerFile(
            name == "report.conflict.2" + extension ? "base" : "older remote copy");
        File.WriteAllText(Path.Combine(localFolder, name), "base");
        await engine.SyncOnceAsync();
        File.WriteAllText(Path.Combine(localFolder, name), "local edit");
        server.Files[name] = new ServerFile("remote edit");

        Assert.Equal(1, (await engine.SyncOnceAsync()).Conflicts);
        Assert.Equal("local edit", File.ReadAllText(Path.Combine(localFolder, expected)));
        Assert.Equal("remote edit", File.ReadAllText(Path.Combine(localFolder, name)));
        await engine.SyncOnceAsync();
        Assert.Equal("local edit", server.Files[expected].Content);
        if (name != "report.conflict.2" + extension)
            Assert.Equal("older remote copy", server.Files["report.conflict.2" + extension].Content);
        if (name != "report.conflict" + extension)
            Assert.Equal("older local copy", server.Files["report.conflict" + extension].Content);
        Assert.Equal(new SyncResult(0, 0, 0, 0, 0), await engine.SyncOnceAsync());
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task JunctionsAreSkippedWithoutDeletingTrackedFiles(bool tracked, bool incremental, bool queued)
    {
        var folder = Path.Combine(localFolder, "redirect");
        var outside = Directory.CreateDirectory(Path.Combine(sandbox, "outside"));
        File.WriteAllText(Path.Combine(outside.FullName, "external.txt"), "leave alone");
        if (tracked)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "tracked.txt"), "baseline");
            await engine.SyncOnceAsync();
            if (queued)
            {
                File.WriteAllText(Path.Combine(folder, "tracked.txt"), "pending edit");
                server.FailPut = true;
                Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
                server.FailPut = false;
            }
            Directory.Delete(folder, true);
        }
        var start = new ProcessStartInfo("cmd.exe")
            { RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in new[] { "/c", "mklink", "/J", folder, outside.FullName })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await process.StandardOutput.ReadToEndAsync() +
            await process.StandardError.ReadToEndAsync());
        try
        {
            server.Files["redirect/remote.txt"] = new ServerFile("leave remote alone");
            server.Directories["redirect"] = 0;
            File.WriteAllText(Path.Combine(localFolder, "independent.txt"), "synchronize me");
            var changes = incremental ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { "redirect/tracked.txt", "redirect/remote.txt", "independent.txt" } : null;
            Assert.Equal(1, (await engine.SyncOnceAsync(changes: changes)).Uploaded);
            Assert.Equal("synchronize me", server.Files["independent.txt"].Content);
            Assert.False(File.Exists(Path.Combine(outside.FullName, "remote.txt")));
            Assert.False(server.Files.ContainsKey("redirect/external.txt"));
            if (tracked)
            {
                Assert.Equal("baseline", server.Files["redirect/tracked.txt"].Content);
                Assert.Contains("redirect/tracked.txt", engine.State.ReadFiles().Keys);
                if (queued)
                    Assert.Equal("pending edit", File.ReadAllText(engine.State.ReadPending()["redirect/tracked.txt"].Payload!));
                else
                    Assert.DoesNotContain("redirect/tracked.txt", engine.State.ReadPending().Keys);
            }
            Assert.Equal("leave alone", File.ReadAllText(Path.Combine(outside.FullName, "external.txt")));
            Assert.Equal(0, (await engine.SyncOnceAsync()).Failed);
        }
        finally { Directory.Delete(folder); }
        if (queued)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "tracked.txt"), "pending edit");
            engine.Dispose();
            engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
            Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
            Assert.Equal("pending edit", server.Files["redirect/tracked.txt"].Content);
            Assert.Empty(engine.State.ReadPending());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EditWinsAgainstDeletion(bool localEdit)
    {
        File.WriteAllText(Path.Combine(localFolder, "file.txt"), "base");
        await engine.SyncOnceAsync();
        if (localEdit)
        {
            File.WriteAllText(Path.Combine(localFolder, "file.txt"), "edited");
            server.Files.TryRemove("file.txt", out _);
        }
        else
        {
            server.Files["file.txt"] = new ServerFile("edited");
            File.Delete(Path.Combine(localFolder, "file.txt"));
        }

        Assert.Equal(0, (await engine.SyncOnceAsync()).Failed);
        Assert.Equal("edited", server.Files["file.txt"].Content);
        Assert.Equal("edited", File.ReadAllText(Path.Combine(localFolder, "file.txt")));
    }

    [Fact]
    public async Task StaleEtagCannotOverwriteAnEditMadeAfterListing()
    {
        File.WriteAllText(Path.Combine(localFolder, "file.txt"), "base");
        await engine.SyncOnceAsync();
        File.WriteAllText(Path.Combine(localFolder, "file.txt"), "local edit");
        server.BeforePut = path =>
        {
            server.Files[path] = new ServerFile("racing remote edit");
            server.BeforePut = null;
        };

        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        Assert.Equal("racing remote edit", server.Files["file.txt"].Content);
        Assert.Single(engine.State.ReadPending());
        Assert.Equal(1, (await engine.SyncOnceAsync()).Conflicts);
        Assert.Equal("local edit", File.ReadAllText(Assert.Single(Directory.GetFiles(localFolder, "*conflict*"))));
    }

    [Fact]
    public async Task LostUploadResponseConvergesAfterRestartWithoutFalseConflict()
    {
        File.WriteAllText(Path.Combine(localFolder, "file.txt"), "committed remotely");
        server.DropPutResponse = true;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        Assert.Equal("committed remotely", server.Files["file.txt"].Content);
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));

        Assert.Equal(new SyncResult(0, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.Empty(engine.State.ReadPending());
        Assert.Empty(Directory.GetFiles(localFolder, "*conflict*"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingOrWeakEtagsAllowReadsButPreventUnsafeWrites(bool missing)
    {
        server.OmitETags = missing;
        server.WeakETags = !missing;
        server.Files["file.txt"] = new ServerFile("remote");
        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
        await engine.SyncOnceAsync();
        Assert.Empty(engine.State.ReadPending());
        File.WriteAllText(Path.Combine(localFolder, "file.txt"), "local edit");

        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        Assert.Equal("remote", server.Files["file.txt"].Content);
        File.Delete(Path.Combine(localFolder, "file.txt"));
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        Assert.Equal("remote", server.Files["file.txt"].Content);
    }

    [Fact]
    public async Task FailedListingCannotBeMistakenForRemoteDeletion()
    {
        File.WriteAllText(Path.Combine(localFolder, "file.txt"), "base");
        await engine.SyncOnceAsync();
        File.Delete(Path.Combine(localFolder, "file.txt"));
        server.FailListing = true;

        await Assert.ThrowsAsync<HttpRequestException>(() => engine.SyncOnceAsync());
        Assert.True(server.Files.ContainsKey("file.txt"));
        Assert.Single(engine.State.ReadFiles());
        Assert.Single(engine.State.ReadPending());
    }

    [Fact]
    public async Task ExcludingAPreviouslySyncedFolderDoesNotPropagateDeletion()
    {
        Directory.CreateDirectory(Path.Combine(localFolder, "Archive"));
        File.WriteAllText(Path.Combine(localFolder, "Archive", "file.txt"), "base");
        await engine.SyncOnceAsync();
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root), ["Archive"]);
        File.Delete(Path.Combine(localFolder, "Archive", "file.txt"));
        server.Files["Archive/file.txt"] = new ServerFile("new remote content");

        Assert.Equal(new SyncResult(0, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.Equal("new remote content", server.Files["Archive/file.txt"].Content);
        Assert.Single(engine.State.ReadFiles());
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
    }

    [Fact]
    public async Task PartialDownloadDoesNotReplaceTheWorkingCopy()
    {
        server.Files["file.txt"] = new ServerFile("base");
        await engine.SyncOnceAsync();
        server.Files["file.txt"] = new ServerFile("changed remotely");
        server.TruncateDownload = true;

        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        Assert.Equal("base", File.ReadAllText(Path.Combine(localFolder, "file.txt")));
        Assert.Single(engine.State.ReadPending());
        server.TruncateDownload = false;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
    }

    [Fact]
    public async Task LocalSaveDuringDownloadIsPreservedAsConflict()
    {
        server.Files["file.txt"] = new ServerFile("base");
        await engine.SyncOnceAsync();
        server.Files["file.txt"] = new ServerFile("remote edit");
        server.DuringGet = _ =>
        {
            File.WriteAllText(Path.Combine(localFolder, "file.txt"), "saved during transfer");
            server.DuringGet = null;
        };

        Assert.Equal(1, (await engine.SyncOnceAsync()).Conflicts);
        Assert.Equal("remote edit", File.ReadAllText(Path.Combine(localFolder, "file.txt")));
        Assert.Equal("saved during transfer",
            File.ReadAllText(Assert.Single(Directory.GetFiles(localFolder, "*conflict*"))));
    }

    [Fact]
    public async Task ReplacementBeforeDatabaseCommitConvergesAfterRestart()
    {
        server.Files["file.txt"] = new ServerFile("base");
        await engine.SyncOnceAsync();
        server.Files["file.txt"] = new ServerFile("new remote");
        engine.State.Queue("file.txt", "Download");
        File.WriteAllText(Path.Combine(localFolder, "file.txt"), "new remote");
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));

        Assert.Equal(new SyncResult(0, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.Empty(engine.State.ReadPending());
    }

    [Theory]
    [InlineData("/dav/..%2fescape")]
    [InlineData("/dav/%5cescape")]
    [InlineData("/dav/CON")]
    [InlineData("/dav/file%3astream")]
    [InlineData("/dav/trailing.")]
    public async Task UnsafeRemoteNamesAbortThePassBeforeDeletingAnything(string href)
    {
        File.WriteAllText(Path.Combine(localFolder, "tracked.txt"), "keep remote");
        await engine.SyncOnceAsync();
        File.Delete(Path.Combine(localFolder, "tracked.txt"));
        server.AdditionalHref = href;

        await Assert.ThrowsAsync<IOException>(() => engine.SyncOnceAsync());
        Assert.Equal("keep remote", server.Files["tracked.txt"].Content);
        Assert.False(File.Exists(Path.Combine(sandbox, "escape")));
    }

    [Fact]
    public async Task CaseCollisionsAbortRatherThanOverwritingEitherRemoteFile()
    {
        server.Files["File.txt"] = new ServerFile("one");
        server.Files["file.txt"] = new ServerFile("two");

        await Assert.ThrowsAsync<IOException>(() => engine.SyncOnceAsync());
        Assert.Equal(2, server.Files.Count);
        Assert.False(File.Exists(Path.Combine(localFolder, "file.txt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedRenameTransferDefersDeletionOfTheOldName(bool localRename)
    {
        server.SupportsMove = false;
        File.WriteAllText(Path.Combine(localFolder, "old.txt"), "keep until copied");
        await engine.SyncOnceAsync();
        if (localRename)
        {
            File.Move(Path.Combine(localFolder, "old.txt"), Path.Combine(localFolder, "new.txt"));
            server.FailPut = true;
        }
        else
        {
            server.Files["new.txt"] = server.Files["old.txt"];
            server.Files.TryRemove("old.txt", out _);
            server.FailGetPath = "new.txt";
        }

        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        if (localRename)
            Assert.True(server.Files.ContainsKey("old.txt"));
        else
            Assert.True(File.Exists(Path.Combine(localFolder, "old.txt")));
        server.FailPut = false;
        server.FailGetPath = null;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Deleted);
        Assert.Equal("keep until copied", server.Files["new.txt"].Content);
        Assert.False(server.Files.ContainsKey("old.txt"));
        Assert.False(File.Exists(Path.Combine(localFolder, "old.txt")));
    }

    [Fact]
    public async Task FolderLockAndConnectionIdentityPreventAccidentalReassignment()
    {
        Assert.Throws<IOException>(() => new SyncEngine(localFolder, new WebDavClient(http, server.Root)));
        engine.Dispose();
        Assert.Throws<InvalidOperationException>(() => new SyncEngine(localFolder,
            new WebDavClient(http, server.Root, "another account")));
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        Assert.Equal(new SyncResult(0, 0, 0, 0, 0), await engine.SyncOnceAsync());
    }

    [Fact]
    public async Task EditMadeDuringListingIsRestoredInsteadOfDeleted()
    {
        File.WriteAllText(Path.Combine(localFolder, "file.txt"), "base");
        await engine.SyncOnceAsync();
        server.Files.TryRemove("file.txt", out _);
        server.DuringListing = () =>
        {
            File.WriteAllText(Path.Combine(localFolder, "file.txt"), "late local edit");
            server.DuringListing = null;
        };

        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        Assert.Equal("late local edit", File.ReadAllText(Path.Combine(localFolder, "file.txt")));
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Equal("late local edit", server.Files["file.txt"].Content);
    }

    [Fact]
    public async Task StaleDeleteCannotRemoveARemoteEditMadeAfterListing()
    {
        File.WriteAllText(Path.Combine(localFolder, "file.txt"), "base");
        await engine.SyncOnceAsync();
        File.Delete(Path.Combine(localFolder, "file.txt"));
        server.BeforeDelete = path =>
        {
            server.Files[path] = new ServerFile("late remote edit");
            server.BeforeDelete = null;
        };

        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        Assert.Equal("late remote edit", server.Files["file.txt"].Content);
        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
        Assert.Equal("late remote edit", File.ReadAllText(Path.Combine(localFolder, "file.txt")));
    }

    [Fact]
    public async Task PartialDirectoryTreeCannotCauseDeletions()
    {
        Directory.CreateDirectory(Path.Combine(localFolder, "nested"));
        File.WriteAllText(Path.Combine(localFolder, "nested", "file.txt"), "keep remote");
        await engine.SyncOnceAsync();
        File.Delete(Path.Combine(localFolder, "nested", "file.txt"));
        server.FailListingPath = "nested";

        await Assert.ThrowsAsync<HttpRequestException>(() => engine.SyncOnceAsync());
        Assert.Equal("keep remote", server.Files["nested/file.txt"].Content);
    }

    [Fact]
    public async Task CancellationDuringDownloadKeepsOriginalAndCanBeRetried()
    {
        server.Files["file.txt"] = new ServerFile("base");
        await engine.SyncOnceAsync();
        server.Files["file.txt"] = new ServerFile("remote edit");
        using var cancellation = new CancellationTokenSource();
        server.DuringGet = _ => cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.SyncOnceAsync(cancellation.Token));
        Assert.Equal("base", File.ReadAllText(Path.Combine(localFolder, "file.txt")));
        Assert.Single(engine.State.ReadPending());
        server.DuringGet = null;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
    }

    [Fact]
    public async Task SyncTokensSurviveRestartAndDetectChangesInsideUnchangedFolders()
    {
        server.Directories["nested"] = 0;
        server.Files["root.txt"] = new ServerFile("root");
        server.Files["nested/file.txt"] = new ServerFile("first");
        Assert.Equal(2, (await engine.SyncOnceAsync()).Downloaded);
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        server.Requests.Clear();

        Assert.Equal(new SyncResult(0, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.Equal(2, server.Requests.Count(r => r.StartsWith("REPORT ")));
        Assert.DoesNotContain(server.Requests, r => r.StartsWith("PROPFIND ") || r.StartsWith("GET "));

        server.Files["nested/file.txt"] = new ServerFile("second");
        server.Files.TryRemove("root.txt", out _);
        File.WriteAllText(Path.Combine(localFolder, "upload.txt"), "upload");
        var result = await engine.SyncOnceAsync();
        Assert.Equal(new SyncResult(1, 1, 1, 0, 0), result);
        Assert.Equal("second", File.ReadAllText(Path.Combine(localFolder, "nested", "file.txt")));
        Assert.False(File.Exists(Path.Combine(localFolder, "root.txt")));
        Assert.Equal("upload", server.Files["upload.txt"].Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncrementalCaseCollisionsCannotReplaceCachedFiles(bool paged)
    {
        server.Files["A.txt"] = new ServerFile("original");
        await engine.SyncOnceAsync();
        server.Files["a.txt"] = new ServerFile("different remote file");
        server.Files["z.txt"] = new ServerFile("unrelated");
        if (paged)
            server.ReportPageSize = 1;

        await Assert.ThrowsAsync<IOException>(() => engine.SyncOnceAsync());
        Assert.Equal("original", File.ReadAllText(Path.Combine(localFolder, "A.txt")));
        Assert.False(File.Exists(Path.Combine(localFolder, "z.txt")));
        server.Files.TryRemove("a.txt", out _);
        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
        Assert.Equal("original", File.ReadAllText(Path.Combine(localFolder, "A.txt")));
    }

    [Fact]
    public async Task ADeletionForAnUnknownCaseVariantCannotDeleteACachedFile()
    {
        XNamespace dav = "DAV:";
        server.Files["A.txt"] = new ServerFile("original");
        await engine.SyncOnceAsync();
        server.AlterReport = (document, _) => document.Root!.Add(new XElement(dav + "response",
            new XElement(dav + "href", "/dav/a.txt"),
            new XElement(dav + "status", "HTTP/1.1 404 Not Found")));

        Assert.Equal(new SyncResult(0, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.Equal("original", File.ReadAllText(Path.Combine(localFolder, "A.txt")));
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        server.AlterReport = null;
        Assert.Equal(new SyncResult(0, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.Equal("original", File.ReadAllText(Path.Combine(localFolder, "A.txt")));
    }

    [Fact]
    public async Task SyncDiscoveryDoesNotRequireAnUnboundedFullListing()
    {
        server.FailFullListing = true;
        server.ReportPageSize = 1;
        server.Files["a.txt"] = new ServerFile("first");
        server.Files["b.txt"] = new ServerFile("second");

        Assert.Equal(2, (await engine.SyncOnceAsync()).Downloaded);
        Assert.Equal("first", File.ReadAllText(Path.Combine(localFolder, "a.txt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(localFolder, "b.txt")));
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        server.Requests.Clear();
        Assert.Equal(new SyncResult(0, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.DoesNotContain(server.Requests, r => r.StartsWith("PROPFIND "));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(405)]
    [InlineData(501)]
    public async Task PlainOrUnsupportedServersFallBackToCompleteListings(int reportError)
    {
        server.SupportsSync = reportError != 0;
        server.ReportError = reportError;
        server.Files["file.txt"] = new ServerFile("first");
        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
        server.Files["file.txt"] = new ServerFile("second");
        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
        Assert.Equal("second", File.ReadAllText(Path.Combine(localFolder, "file.txt")));
        server.Files.TryRemove("file.txt", out _);
        Assert.Equal(1, (await engine.SyncOnceAsync()).Deleted);
        Assert.False(File.Exists(Path.Combine(localFolder, "file.txt")));
    }

    [Fact]
    public async Task AnExpiredTokenRebuildsTheCollectionWithoutKeepingDeletedEntries()
    {
        server.Files["gone.txt"] = new ServerFile("gone");
        await engine.SyncOnceAsync();
        server.Files.Clear();
        server.Files["new.txt"] = new ServerFile("new");
        server.ExpireToken = true;
        server.Requests.Clear();

        Assert.Equal(new SyncResult(0, 1, 1, 0, 0), await engine.SyncOnceAsync());
        Assert.False(File.Exists(Path.Combine(localFolder, "gone.txt")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(localFolder, "new.txt")));
        Assert.Equal(2, server.Requests.Count(r => r.StartsWith("REPORT ")));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(503)]
    public async Task ReportErrorsDoNotFallBackOrRemoveLocalFiles(int status)
    {
        server.Files["file.txt"] = new ServerFile("keep");
        await engine.SyncOnceAsync();
        server.Files.Clear();
        server.ReportError = status;
        server.Requests.Clear();

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => engine.SyncOnceAsync());
        Assert.Equal(status, (int)error.StatusCode!);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(localFolder, "file.txt")));
        Assert.DoesNotContain(server.Requests, r => r.StartsWith("PROPFIND "));
        server.ReportError = 0;
        Assert.Equal(1, (await engine.SyncOnceAsync()).Deleted);
    }

    [Fact]
    public async Task RenamedAndRemovedCollectionsDiscardTheirPreviousCachedDescendants()
    {
        server.Directories["old"] = 0;
        server.Files["old/file.txt"] = new ServerFile("content");
        await engine.SyncOnceAsync();
        server.Directories.TryRemove("old", out _);
        server.Directories["new"] = 0;
        server.Files.TryRemove("old/file.txt", out var moved);
        server.Files["new/file.txt"] = moved!;

        Assert.Equal(new SyncResult(0, 1, 1, 0, 0), await engine.SyncOnceAsync());
        Assert.False(File.Exists(Path.Combine(localFolder, "old", "file.txt")));
        Assert.Equal("content", File.ReadAllText(Path.Combine(localFolder, "new", "file.txt")));
        server.Requests.Clear();
        Assert.Equal(new SyncResult(0, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.DoesNotContain(server.Requests, r => r.EndsWith(" old") || r.StartsWith("PROPFIND "));
        server.Directories.TryRemove("new", out _);
        server.Files.Clear();
        Assert.Equal(1, (await engine.SyncOnceAsync()).Deleted);
        Assert.False(File.Exists(Path.Combine(localFolder, "new", "file.txt")));
    }

    [Fact]
    public async Task PagedReportsAccumulateFullSnapshotsAndIncrementalChanges()
    {
        server.ReportPageSize = 1;
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt" })
            server.Files[name] = new ServerFile(name);
        Assert.Equal(3, (await engine.SyncOnceAsync()).Downloaded);
        Assert.Equal(3, server.Requests.Count(r => r.StartsWith("REPORT ")));
        server.Files["a.txt"] = new ServerFile("changed");
        server.Files.TryRemove("b.txt", out _);
        server.Files["d.txt"] = new ServerFile("added");
        server.Requests.Clear();

        Assert.Equal(new SyncResult(0, 2, 1, 0, 0), await engine.SyncOnceAsync());
        Assert.Equal("changed", File.ReadAllText(Path.Combine(localFolder, "a.txt")));
        Assert.False(File.Exists(Path.Combine(localFolder, "b.txt")));
        Assert.Equal("c.txt", File.ReadAllText(Path.Combine(localFolder, "c.txt")));
        Assert.Equal("added", File.ReadAllText(Path.Combine(localFolder, "d.txt")));
        Assert.Equal(3, server.Requests.Count(r => r.StartsWith("REPORT ")));
        Assert.DoesNotContain(server.Requests, r => r.StartsWith("PROPFIND "));
    }

    [Fact]
    public async Task AFailedChildReportCannotAdvanceAnyPartOfTheCachedTree()
    {
        server.Directories["nested"] = 0;
        server.Files["root.txt"] = new ServerFile("old root");
        server.Files["nested/file.txt"] = new ServerFile("old nested");
        await engine.SyncOnceAsync();
        server.Files["root.txt"] = new ServerFile("new root");
        server.Files["nested/file.txt"] = new ServerFile("new nested");
        server.FailListingPath = "nested";
        await Assert.ThrowsAsync<HttpRequestException>(() => engine.SyncOnceAsync());
        Assert.Equal("old root", File.ReadAllText(Path.Combine(localFolder, "root.txt")));
        Assert.Equal("old nested", File.ReadAllText(Path.Combine(localFolder, "nested", "file.txt")));
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        server.FailListingPath = null;

        Assert.Equal(2, (await engine.SyncOnceAsync()).Downloaded);
        Assert.Equal("new root", File.ReadAllText(Path.Combine(localFolder, "root.txt")));
        Assert.Equal("new nested", File.ReadAllText(Path.Combine(localFolder, "nested", "file.txt")));
    }

    [Fact]
    public async Task CachedChangesAreReplayedAfterRestartEvenWhenTheNextReportIsEmpty()
    {
        server.Files["file.txt"] = new ServerFile("first");
        await engine.SyncOnceAsync();
        server.Files["file.txt"] = new ServerFile("second");
        server.FailGetPath = "file.txt";
        Assert.Equal(1, (await engine.SyncOnceAsync()).Failed);
        Assert.Equal("first", File.ReadAllText(Path.Combine(localFolder, "file.txt")));
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        server.FailGetPath = null;
        server.Requests.Clear();

        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
        Assert.Equal("second", File.ReadAllText(Path.Combine(localFolder, "file.txt")));
        Assert.Single(server.Requests, r => r.StartsWith("REPORT "));
        Assert.DoesNotContain(server.Requests, r => r.StartsWith("PROPFIND "));
    }

    [Fact]
    public async Task ExclusionChangesInvalidateTheFilteredRemoteSnapshot()
    {
        server.Directories["nested"] = 0;
        server.Files["nested/file.txt"] = new ServerFile("first");
        await engine.SyncOnceAsync();
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root), ["nested"]);
        server.Files["nested/file.txt"] = new ServerFile("second");
        Assert.Equal(0, (await engine.SyncOnceAsync()).Downloaded);
        Assert.Equal("first", File.ReadAllText(Path.Combine(localFolder, "nested", "file.txt")));
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));

        Assert.Equal(1, (await engine.SyncOnceAsync()).Downloaded);
        Assert.Equal("second", File.ReadAllText(Path.Combine(localFolder, "nested", "file.txt")));
    }

    [Theory]
    [InlineData("missing token")]
    [InlineData("unsafe href")]
    [InlineData("resource error")]
    [InlineData("stalled page")]
    [InlineData("cyclic pages")]
    public async Task InvalidReportsKeepThePreviousSnapshotAndLocalFiles(string failure)
    {
        XNamespace dav = "DAV:";
        server.Files["keep.txt"] = new ServerFile("keep");
        await engine.SyncOnceAsync();
        server.Files.TryRemove("keep.txt", out _);
        server.Files["new.txt"] = new ServerFile("new");
        if (failure is "stalled page" or "cyclic pages")
            server.ReportPageSize = 1;
        string? firstToken = null;
        server.AlterReport = (document, requestedToken) =>
        {
            if (failure == "missing token")
                document.Root!.Element(dav + "sync-token")!.Remove();
            else if (failure == "stalled page")
                document.Root!.Element(dav + "sync-token")!.Value = requestedToken;
            else if (failure == "cyclic pages")
            {
                if (firstToken is null)
                    firstToken = requestedToken;
                else
                {
                    document.Root!.Element(dav + "sync-token")!.Value = firstToken;
                    document.Root.Add(new XElement(dav + "response", new XElement(dav + "href", "/dav/"),
                        new XElement(dav + "status", "HTTP/1.1 507 Insufficient Storage"),
                        new XElement(dav + "error", new XElement(dav + "number-of-matches-within-limits"))));
                }
            }
            else
                document.Root!.Add(new XElement(dav + "response",
                    new XElement(dav + "href", failure == "unsafe href" ? "/dav/../escape.txt" : "/dav/error.txt"),
                    new XElement(dav + "status", failure == "unsafe href" ?
                        "HTTP/1.1 404 Not Found" : "HTTP/1.1 500 Internal Server Error")));
        };
        await Assert.ThrowsAsync<IOException>(() => engine.SyncOnceAsync());
        Assert.Equal("keep", File.ReadAllText(Path.Combine(localFolder, "keep.txt")));
        Assert.False(File.Exists(Path.Combine(localFolder, "new.txt")));
        engine.Dispose();
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        server.AlterReport = null;

        Assert.Equal(new SyncResult(0, 1, 1, 0, 0), await engine.SyncOnceAsync());
        Assert.Equal("new", File.ReadAllText(Path.Combine(localFolder, "new.txt")));
        Assert.False(File.Exists(Path.Combine(localFolder, "keep.txt")));
    }

    [Fact]
    public async Task ExistingBaselinesUpgradeWithoutReuploadingFiles()
    {
        server.Files["file.txt"] = new ServerFile("existing");
        await engine.SyncOnceAsync();
        engine.Dispose();
        using (var database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(localFolder, ".axes-sync", "state.db"), Pooling = false
        }.ToString()))
        {
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = "DROP TABLE remote_collections; DROP TABLE remote_entries;";
            command.ExecuteNonQuery();
        }
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        server.Requests.Clear();

        Assert.Equal(new SyncResult(0, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.DoesNotContain(server.Requests, r => r.StartsWith("PUT ") || r.StartsWith("GET "));
        Assert.Equal("existing", File.ReadAllText(Path.Combine(localFolder, "file.txt")));
    }

    [Fact]
    public async Task OlderIncompleteCachesAreRebuiltWithoutDeletingLocalFiles()
    {
        server.Files["A.txt"] = new ServerFile("original");
        await engine.SyncOnceAsync();
        engine.Dispose();
        using (var database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(localFolder, ".axes-sync", "state.db"), Pooling = false
        }.ToString()))
        {
            database.Open();
            database.CreateCollation("PATH", StringComparer.OrdinalIgnoreCase.Compare);
            using var command = database.CreateCommand();
            command.CommandText = """
                DELETE FROM remote_entries;
                UPDATE remote_collections SET exclusions = substr(exclusions, instr(exclusions, char(10)) + 1)
                    WHERE path = '';
                """;
            command.ExecuteNonQuery();
        }
        engine = new SyncEngine(localFolder, new WebDavClient(http, server.Root));
        server.Requests.Clear();

        Assert.Equal(new SyncResult(0, 0, 0, 0, 0), await engine.SyncOnceAsync());
        Assert.Equal("original", File.ReadAllText(Path.Combine(localFolder, "A.txt")));
        Assert.DoesNotContain(server.Requests, r => r.StartsWith("PUT ") || r.StartsWith("GET "));
        Assert.Contains("PROPFIND ", server.Requests);
    }

    [Fact]
    public async Task ConsoleHostSynchronizesTwoConnectionsAndStatusWorksWithoutPasswords()
    {
        await using var secondServer = new WebDavServer();
        await secondServer.StartAsync();
        engine.Dispose();
        // Synthetic credentials used only by the loopback test servers and their CLI child process.
        server.RequiredAuthorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("user:password"));
        secondServer.RequiredAuthorization = server.RequiredAuthorization;
        server.Files["first.txt"] = new ServerFile("first server");
        secondServer.Files["second.txt"] = new ServerFile("second server");
        var configuration = Path.Combine(sandbox, "settings.json");
        var firstRoot = Path.Combine(sandbox, "first");
        File.WriteAllText(configuration, JsonSerializer.Serialize(new
        {
            connections = new[]
            {
                new { name = "first", url = server.Root.AbsoluteUri, localFolder = firstRoot,
                    username = "user", passwordEnvironmentVariable = "AXES_TEST_PASSWORD" },
                new { name = "second", url = secondServer.Root.AbsoluteUri,
                    localFolder = Path.Combine(sandbox, "second"),
                    username = "user", passwordEnvironmentVariable = "AXES_TEST_PASSWORD" }
            }
        }));
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        var buildConfiguration = repository.Parent!.Name;
        while (!File.Exists(Path.Combine(repository.FullName, "Axes.slnx")))
            repository = repository.Parent!;
        foreach (var command in new[] { "sync", "status" })
        {
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = repository.FullName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var argument in new[] { "run", "--no-build", "-c", buildConfiguration, "--project",
                "src/Axes.Cli", "--", command, configuration })
                start.ArgumentList.Add(argument);
            if (command == "sync")
                start.Environment["AXES_TEST_PASSWORD"] = "password";
            else
                start.Environment.Remove("AXES_TEST_PASSWORD");
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await process.WaitForExitAsync(timeout.Token); }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
            Assert.True(process.ExitCode == 0, await output + await errors);
            if (command == "sync")
                engine = new SyncEngine(firstRoot, new WebDavClient(http, server.Root, "user"));
        }
        Assert.Equal("first server", File.ReadAllText(Path.Combine(firstRoot, "first.txt")));
        Assert.Equal("second server", File.ReadAllText(Path.Combine(sandbox, "second", "second.txt")));
    }
}
