using System.Diagnostics;
using System.Text;
using System.Text.Json;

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
