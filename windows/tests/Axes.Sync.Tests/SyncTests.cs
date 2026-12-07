using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;

namespace Axes.Sync.Tests;

public sealed class SyncTests : IAsyncLifetime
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

    [Fact]
    public async Task OfflineUploadIsDurableAndRetriesAfterRestart()
    {
        File.WriteAllText(Path.Combine(localFolder, "offline.txt"), "survives restart");
        server.FailListing = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => engine.SyncOnceAsync());
        var change = Assert.Single(engine.State.ReadPending()).Value;
        Assert.Equal("Upload", change.Kind);
        Assert.Equal(1, change.Attempts);
        Assert.Equal("survives restart", File.ReadAllText(change.Payload!));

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
        Assert.Equal("local edit", File.ReadAllText(conflict));
        Assert.Equal(1, (await engine.SyncOnceAsync()).Uploaded);
        Assert.Equal("local edit", server.Files[Path.GetFileName(conflict)].Content);
        Assert.Equal("remote edit", server.Files["report.txt"].Content);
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
