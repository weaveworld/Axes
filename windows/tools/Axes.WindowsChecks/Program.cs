using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Axes.Sync;
using Axes.Windows;
using Windows.Storage.Provider;

if (args.Length != 1)
{
    Console.WriteLine("Usage: Axes.WindowsChecks <dedicated WebDAV test folder URL>");
    return 2;
}
var profileId = Guid.NewGuid();
var credentialId = Guid.NewGuid();
var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
try
{
    var account = new ConnectionProfile { Url = "https://example.org/dav/", Username = "user" };
    if (!account.CanReusePassword(new Uri("https://EXAMPLE.org:443/other"), "user") ||
        account.CanReusePassword(new Uri("https://example.net/dav/"), "user") ||
        account.CanReusePassword(new Uri("http://example.org/dav/"), "user") ||
        account.CanReusePassword(new Uri("https://example.org:8443/dav/"), "user") ||
        account.CanReusePassword(new Uri(account.Url), "other"))
        throw new Exception("Saved password reuse crossed an account or server boundary.");
    Console.WriteLine("PASS: saved password scoped to origin and username");
    WindowsCredentials.Save(credentialId, "test-user", secret);
    if (WindowsCredentials.Read(credentialId) != secret)
        throw new Exception("Windows Credential Manager round trip failed.");
    Console.WriteLine("PASS: Windows Credential Manager round trip");
    var credentialSettings = Path.GetFullPath(Path.Combine("artifacts", "windows-checks",
        "credentials-" + profileId.ToString("N") + ".json"));
    new DesktopSettings
    {
        Connections = [new ConnectionProfile
    {
        Id = profileId, CredentialId = credentialId, Username = "test-user", Enabled = false
    }]
    }.Save(credentialSettings);
    var savedProfile = DesktopSettings.Load(credentialSettings).Connections.Single();
    if (savedProfile.CredentialId != credentialId || WindowsCredentials.Read(credentialId) != secret ||
        File.ReadAllText(credentialSettings).Contains(secret, StringComparison.Ordinal))
        throw new Exception("A saved credential reference lost its identity or serialized the password.");
    Console.WriteLine("PASS: settings retain a separate credential reference without storing its password");
}
finally { WindowsCredentials.Delete(credentialId); }

using var transport = new CountingHandler(new HttpClientHandler { AllowAutoRedirect = false });
using var http = new HttpClient(transport);
var folderName = "axes-test-" + profileId.ToString("N")[..8];
var endpoint = new Uri(new Uri(args[0].TrimEnd('/') + '/'), folderName + '/');
using (var request = new HttpRequestMessage(new HttpMethod("MKCOL"), endpoint))
using (var response = await http.SendAsync(request))
    response.EnsureSuccessStatusCode();
var root = Path.GetFullPath(Path.Combine("artifacts", "windows-checks", folderName));
var filename = Path.Combine(root, "on-demand.txt");
var payload = "Remote file, downloaded on demand.\r\n" + new string('x', 100_003);
using (var response = await http.PutAsync(new Uri(endpoint, "on-demand.txt"), new StringContent(payload)))
    response.EnsureSuccessStatusCode();
using (var request = new HttpRequestMessage(new HttpMethod("MKCOL"), new Uri(endpoint, "documents/")))
using (var response = await http.SendAsync(request))
    response.EnsureSuccessStatusCode();
using (var response = await http.PutAsync(new Uri(endpoint, "documents/nested.txt"), new StringContent("nested file")))
    response.EnsureSuccessStatusCode();
var remote = new WebDavClient(http, endpoint);
CloudFilesProvider? provider = null;
SyncEngine? engine = null;
var checks = new List<string>();
try
{
    provider = new CloudFilesProvider(root, remote, profileId, "Windows integration test", Console.WriteLine);
    engine = new SyncEngine(root, remote, log: Console.WriteLine, cloud: provider);
    Console.WriteLine("Connecting native Cloud Files provider...");
    await provider.ConnectAsync();
    await engine.SyncOnceAsync();
    var info = provider.Inspect(filename);
    if (!info.IsPlaceholder || !info.IsPartial || !info.IsInSync || transport.Gets != 0)
        throw new Exception("Initial remote content was not published as an online-only placeholder: " + info);
    checks.Add("online-only placeholder uses no hydration");
    Console.WriteLine("PASS: " + checks[^1]);

    await engine.SyncOnceAsync();
    if (!provider.Inspect(filename).IsPartial || transport.Gets != 0)
        throw new Exception("A repeated synchronization pass hydrated an untouched online-only file.");
    checks.Add("repeated polling leaves untouched files online-only");
    Console.WriteLine("PASS: " + checks[^1]);

    provider.KeepLocal(Path.Combine(root, "documents"));
    var nested = Path.Combine(root, "documents", "nested.txt");
    if (!provider.Inspect(nested).IsPinned || provider.Inspect(nested).IsPartial ||
        File.ReadAllText(nested) != "nested file")
        throw new Exception("A folder's always-local policy did not apply to its files.");
    provider.FreeSpace(Path.Combine(root, "documents"));
    if (!provider.Inspect(nested).IsPartial || provider.Inspect(nested).IsPinned)
        throw new Exception("A folder's free-space policy did not apply to its files.");
    checks.Add("folder policies apply recursively");
    Console.WriteLine("PASS: " + checks[^1]);

    Console.WriteLine("Opening placeholder through ordinary File.ReadAllText...");
    if (await Task.Run(() => File.ReadAllText(filename)).WaitAsync(TimeSpan.FromSeconds(30)) != payload)
        throw new Exception("Opening a placeholder did not return the remote content.");
    await Task.Delay(100);
    if (provider.Inspect(filename).IsPartial || transport.Gets < 1)
        throw new Exception("The downloaded file did not become locally available.");
    if (engine.State.ReadFiles()["on-demand.txt"].Hash != Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))))
        throw new Exception("Hydration did not record the content baseline.");
    checks.Add("ordinary file open hydrates exact remote bytes and records their hash");
    Console.WriteLine("PASS: " + checks[^1]);

    using (var reader = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read))
        if ((await engine.SyncOnceAsync()).Failed != 0)
            throw new Exception("A clean file held open by an application blocked synchronization.");
    checks.Add("clean files held open by applications remain synchronized");
    Console.WriteLine("PASS: " + checks[^1]);

    provider.FreeSpace(filename);
    if (!provider.Inspect(filename).IsPartial || !File.Exists(filename))
        throw new Exception("Freeing local space removed the file name or left data resident.");
    checks.Add("free up space retains the placeholder");
    Console.WriteLine("PASS: " + checks[^1]);
    var beforeFree = transport.Gets;
    provider.FreeSpace(filename);
    if (transport.Gets != beforeFree || !provider.Inspect(filename).IsPartial)
        throw new Exception("Freeing an already online-only file downloaded its contents.");
    provider.KeepLocal(filename);
    if (!provider.Inspect(filename).IsPinned || provider.Inspect(filename).IsPartial)
        throw new Exception("Always available locally did not pin and hydrate the file.");
    checks.Add("always available locally pins and hydrates");
    Console.WriteLine("PASS: " + checks[^1]);

    using (var response = await http.PutAsync(new Uri(endpoint, "on-demand.txt"),
        new StringContent("remote update after pinning")))
        response.EnsureSuccessStatusCode();
    var pinnedUpdate = await engine.SyncOnceAsync();
    if (pinnedUpdate.Failed != 0 || pinnedUpdate.Conflicts != 0 ||
        File.ReadAllText(filename) != "remote update after pinning" || !provider.Inspect(filename).IsPinned ||
        Directory.GetFiles(root, "*conflict*").Length != 0)
        throw new Exception("A clean pinned file produced a false conflict during a remote update.");
    checks.Add("a remote edit updates a clean pinned placeholder without a false conflict");
    Console.WriteLine("PASS: " + checks[^1]);

    var remoteDate = (await remote.ListAsync(new System.Text.RegularExpressions.Regex("^$"), default))
        .Entries["on-demand.txt"].Modified;
    if (remoteDate is not null)
    {
        if (File.GetLastWriteTimeUtc(filename) != remoteDate.Value.UtcDateTime)
            throw new Exception("A pinned download lost the server's modification date.");
        File.SetLastWriteTimeUtc(filename, remoteDate.Value.UtcDateTime.AddDays(1));
        var dateEditResult = await engine.SyncOnceAsync();
        if (dateEditResult.Failed != 0 || dateEditResult.Uploaded != 1 ||
            File.GetLastWriteTimeUtc(filename) != remoteDate.Value.UtcDateTime.AddDays(1) ||
            !provider.Inspect(filename).IsInSync || !provider.Inspect(filename).IsPinned)
            throw new Exception("A date-only upload lost its timestamp, cloud identity or pin policy.");
        checks.Add("pinned downloads preserve dates and date-only uploads retain cloud state");
        Console.WriteLine("PASS: " + checks[^1]);
    }

    provider.FreeSpace(filename);
    using (var reader = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        using (var response = await http.PutAsync(new Uri(endpoint, "on-demand.txt"),
            new StringContent("remote edit while a reader is open")))
            response.EnsureSuccessStatusCode();
        using (var response = await http.PutAsync(new Uri(endpoint, "z-independent.txt"),
            new StringContent("another file still synchronizes")))
            response.EnsureSuccessStatusCode();
        if ((await engine.SyncOnceAsync()).Failed != 1 ||
            engine.State.ReadPending().GetValueOrDefault("on-demand.txt")?.Error is null ||
            !File.Exists(Path.Combine(root, "z-independent.txt")))
            throw new Exception("A busy cloud file did not retain its error while other files synchronized.");
    }
    if ((await engine.SyncOnceAsync()).Failed != 0 ||
        File.ReadAllText(filename) != "remote edit while a reader is open" || engine.State.ReadPending().Count != 0)
        throw new Exception("A busy cloud file did not recover when its reader closed.");
    provider.KeepLocal(filename);
    checks.Add("a busy cloud file stays pending, allows other files to sync and retries after closing");
    Console.WriteLine("PASS: " + checks[^1]);

    File.WriteAllText(filename, "local edit from a Windows cloud file");
    if (provider.Inspect(filename).IsInSync)
        throw new Exception("Windows did not mark a local write as out of sync.");
    try { provider.FreeSpace(filename); throw new Exception("Dirty local data was allowed to dehydrate."); }
    catch (IOException) { }
    if ((await engine.SyncOnceAsync()).Failed != 0 ||
        await http.GetStringAsync(new Uri(endpoint, "on-demand.txt")) != "local edit from a Windows cloud file")
        throw new Exception("Local edits in cloud files did not upload.");
    if (!provider.Inspect(filename).IsInSync || !provider.Inspect(filename).IsPinned)
        throw new Exception("Upload completion did not restore in-sync/pinned state.");
    checks.Add("local writes upload; dirty files cannot be evicted");
    Console.WriteLine("PASS: " + checks[^1]);

    File.WriteAllText(filename, "local competing edit");
    using (var response = await http.PutAsync(new Uri(endpoint, "on-demand.txt"),
        new StringContent("remote competing edit")))
        response.EnsureSuccessStatusCode();
    if ((await engine.SyncOnceAsync()).Conflicts != 1)
        throw new Exception("A cloud-file conflict was not preserved.");
    var conflict = Directory.GetFiles(root, "*conflict*").Single();
    if (File.ReadAllText(conflict) != "local competing edit")
        throw new Exception("The cloud conflict copy lost the local bytes.");
    await engine.SyncOnceAsync();
    provider.FreeSpace(conflict);
    if (await Task.Run(() => File.ReadAllText(conflict)).WaitAsync(TimeSpan.FromSeconds(30)) != "local competing edit")
        throw new Exception("The conflict placeholder retained the wrong remote identity.");
    var renamed = Path.Combine(root, "renamed.txt");
    File.Move(conflict, renamed);
    if ((await engine.SyncOnceAsync()).Failed != 0)
        throw new Exception("Cloud-file rename did not synchronize.");
    provider.FreeSpace(renamed);
    if (await Task.Run(() => File.ReadAllText(renamed)).WaitAsync(TimeSpan.FromSeconds(30)) != "local competing edit")
        throw new Exception("The renamed placeholder retained its old remote identity.");
    checks.Add("conflict copies and renames keep their own remote identities");
    Console.WriteLine("PASS: " + checks[^1]);

    var longDirectory = "long-path";
    foreach (var segment in new[] { new string('a', 90), new string('b', 90), new string('c', 50) })
    {
        await remote.CreateDirectoryAsync(longDirectory, default);
        longDirectory += "/" + segment;
    }
    await remote.CreateDirectoryAsync(longDirectory, default);
    var longPath = longDirectory + "/report.txt";
    var longFilename = Path.Combine(root, longPath.Replace('/', Path.DirectorySeparatorChar));
    using (var response = await http.PutAsync(new Uri(endpoint, longPath), new StringContent("long path base")))
        response.EnsureSuccessStatusCode();
    if (longFilename.Length <= 260 || (await engine.SyncOnceAsync()).Failed != 0 ||
        !provider.Inspect(longFilename).IsPlaceholder ||
        await Task.Run(() => File.ReadAllText(longFilename)).WaitAsync(TimeSpan.FromSeconds(30)) != "long path base")
        throw new Exception("A long path was not recognized and hydrated as a cloud placeholder.");
    File.WriteAllText(longFilename, "long path local edit");
    using (var response = await http.PutAsync(new Uri(endpoint, longPath), new StringContent("long path remote edit")))
        response.EnsureSuccessStatusCode();
    var longResult = await engine.SyncOnceAsync();
    var longConflict = Path.Combine(Path.GetDirectoryName(longFilename)!, "report.conflict.txt");
    if (longResult.Failed != 0 || longResult.Conflicts != 1 ||
        File.ReadAllText(longFilename) != "long path remote edit" ||
        File.ReadAllText(longConflict) != "long path local edit" || (await engine.SyncOnceAsync()).Failed != 0)
        throw new Exception("A long-path conflict did not preserve and synchronize both versions.");
    provider.FreeSpace(longConflict);
    if (await Task.Run(() => File.ReadAllText(longConflict)).WaitAsync(TimeSpan.FromSeconds(30)) != "long path local edit")
        throw new Exception("The long-path conflict did not hydrate its own remote content.");
    checks.Add("long paths retain cloud identities, hydrate and synchronize short conflict copies");
    Console.WriteLine("PASS: " + checks[^1]);

    using (var response = await http.PutAsync(new Uri(endpoint, "on-demand.txt"), new StringContent("remote edit")))
        response.EnsureSuccessStatusCode();
    if ((await engine.SyncOnceAsync()).Failed != 0 || File.ReadAllText(filename) != "remote edit")
        throw new Exception("A pinned file did not receive a remote update.");
    if (!provider.Inspect(filename).IsPinned)
        throw new Exception("A remote update lost the file's pinned policy.");
    checks.Add("remote updates retain always-local policy");
    Console.WriteLine("PASS: " + checks[^1]);

    provider.FreeSpace(filename);
    using (var response = await http.PutAsync(new Uri(endpoint, "on-demand.txt"),
        new StringContent("new online version")))
        response.EnsureSuccessStatusCode();
    var beforeUpdate = transport.Gets;
    await engine.SyncOnceAsync();
    if (!provider.Inspect(filename).IsPartial || transport.Gets != beforeUpdate)
        throw new Exception("An online-only remote update downloaded file contents.");
    if (await Task.Run(() => File.ReadAllText(filename)).WaitAsync(TimeSpan.FromSeconds(30)) != "new online version")
        throw new Exception("An updated placeholder returned an obsolete remote version.");
    provider.FreeSpace(filename);
    engine.Dispose();
    engine = null;
    provider.Dispose();
    provider = new CloudFilesProvider(root, remote, profileId, "Windows integration test", Console.WriteLine);
    engine = new SyncEngine(root, remote, log: Console.WriteLine, cloud: provider);
    await provider.ConnectAsync();
    if (await Task.Run(() => File.ReadAllText(filename)).WaitAsync(TimeSpan.FromSeconds(30)) != "new online version")
        throw new Exception("A persisted placeholder could not hydrate after reconnect.");
    checks.Add("updated and restarted placeholders hydrate the correct version");
    Console.WriteLine("PASS: " + checks[^1]);

    var resumeBytes = new string('r', 200_000);
    using (var response = await http.PutAsync(new Uri(endpoint, "resume-native.txt"), new StringContent(resumeBytes)))
        response.EnsureSuccessStatusCode();
    await engine.SyncOnceAsync();
    transport.BreakDownloads = true;
    try
    {
        await Task.Run(() => File.ReadAllText(Path.Combine(root, "resume-native.txt"))).WaitAsync(TimeSpan.FromSeconds(15));
        throw new Exception("A broken hydration unexpectedly succeeded.");
    }
    catch (IOException) { }
    engine.Dispose();
    provider.Dispose();
    if (!Directory.GetFiles(Path.Combine(root, ".axes-sync", "cloud"), "*.part").Any(p => new FileInfo(p).Length > 0))
        throw new Exception("Interrupted hydration did not retain its checkpoint.");
    transport.BreakDownloads = false;
    var rangesBefore = transport.RangeRequests.Count;
    provider = new CloudFilesProvider(root, remote, profileId, "Windows integration test", Console.WriteLine);
    engine = new SyncEngine(root, remote, log: Console.WriteLine, cloud: provider);
    await provider.ConnectAsync();
    if (await Task.Run(() => File.ReadAllText(Path.Combine(root, "resume-native.txt"))).WaitAsync(TimeSpan.FromSeconds(15)) != resumeBytes ||
        transport.RangeRequests.Count <= rangesBefore)
        throw new Exception("Hydration did not resume correctly after reconnect.");
    checks.Add("Explorer hydration resumes its verified HTTP checkpoint after reconnect");
    Console.WriteLine("PASS: " + checks[^1]);

    provider.FreeSpace(filename);
    using (var response = await http.DeleteAsync(new Uri(endpoint, "on-demand.txt")))
        response.EnsureSuccessStatusCode();
    var beforeDelete = transport.Gets;
    if ((await engine.SyncOnceAsync()).Failed != 0 || File.Exists(filename) || transport.Gets != beforeDelete)
        throw new Exception("A remotely deleted online-only placeholder was not removed.");
    checks.Add("remote deletion removes an online-only placeholder without hydration");
    Console.WriteLine("PASS: " + checks[^1]);

    using (var response = await http.DeleteAsync(new Uri(endpoint, "renamed.txt")))
        response.EnsureSuccessStatusCode();
    if ((await engine.SyncOnceAsync()).Failed != 0 || File.Exists(renamed) ||
        !Directory.EnumerateFiles(Path.Combine(root, ".axes-sync", "recovery"), "renamed.txt",
            SearchOption.AllDirectories).Any(p => File.ReadAllText(p) == "local competing edit"))
        throw new Exception("Deleting a cached cloud file did not retain its recovery bytes.");
    checks.Add("cached cloud-file deletion preserves recovery bytes");
    Console.WriteLine("PASS: " + checks[^1]);

    engine.Dispose();
    engine = null;
    provider.Dispose();
    using var shutdown = new CancellationTokenSource();
    provider = new CloudFilesProvider(root, remote, profileId, "Windows integration test", Console.WriteLine,
        shutdown.Token);
    await provider.ConnectAsync();
    transport.BlockGets = true;
    var blocked = Task.Run(() => provider.KeepLocal(Path.Combine(root, "z-independent.txt")));
    try
    {
        await transport.GetStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        shutdown.Cancel();
        try
        {
            await blocked.WaitAsync(TimeSpan.FromSeconds(5));
            throw new Exception("A cancelled download unexpectedly hydrated the placeholder.");
        }
        catch (Exception error) when (shutdown.IsCancellationRequested && error is IOException or
            System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception or
            OperationCanceledException)
        { }
    }
    finally { transport.BlockGets = false; }
    checks.Add("session cancellation promptly stops a stalled on-demand download");
    Console.WriteLine("PASS: " + checks[^1]);

    provider.Dispose();
    await using (var session = new SyncSession(new ConnectionProfile
    {
        Id = profileId,
        Name = "Windows integration test",
        Url = endpoint.AbsoluteUri,
        LocalFolder = root
    }, 60))
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (session.Status.Phase != "Up to date")
            await Task.Delay(50, deadline.Token);
        // The 60-second polling interval exceeds this deadline, so only notifications can pass these checks.
        async Task WaitForChangeAsync(Action change)
        {
            var last = session.Status.LastSync;
            change();
            while (session.Status.LastSync == last)
            {
                if (session.Status.Error is not null)
                    throw new Exception(session.Status.Error);
                await Task.Delay(50, deadline.Token);
            }
        }

        var watched = Path.Combine(root, "watched");
        var movedFolder = Path.Combine(root, "moved");
        var all = new System.Text.RegularExpressions.Regex("^$");
        await WaitForChangeAsync(() => Directory.CreateDirectory(watched));
        if (!(await remote.ListAsync(all, deadline.Token)).Entries["watched"].IsDirectory)
            throw new Exception("The watcher did not publish an empty folder.");
        await WaitForChangeAsync(() => File.WriteAllText(Path.Combine(watched, "sample.txt"), "watch"));
        if (await http.GetStringAsync(new Uri(endpoint, "watched/sample.txt")) != "watch")
            throw new Exception("The watcher did not upload a new file.");
        await WaitForChangeAsync(() => Directory.Move(watched, movedFolder));
        if (await http.GetStringAsync(new Uri(endpoint, "moved/sample.txt")) != "watch" ||
            (await remote.ListAsync(all, deadline.Token)).Entries.ContainsKey("watched"))
            throw new Exception("A watched folder rename did not propagate.");
        await WaitForChangeAsync(() => Directory.Delete(movedFolder, true));
        if ((await remote.ListAsync(all, deadline.Token)).Entries.ContainsKey("moved"))
            throw new Exception("The watcher did not delete the folder.");
        checks.Add("desktop notifications synchronize empty folders, files, renames and deletions before polling");
        Console.WriteLine("PASS: " + checks[^1]);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var busy = Path.Combine(root, "locked.txt");
        File.WriteAllText(busy, "retry after unlocking");
        using (File.Open(busy, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            File.WriteAllText(Path.Combine(root, "independent.txt"), "not blocked");
            // Metadata repair can enqueue one final watcher event for the completed independent upload.
            while (session.Status.Error is null || session.Status.Pending != 1)
                await Task.Delay(50, deadline.Token);
            if (await http.GetStringAsync(new Uri(endpoint, "independent.txt")) != "not blocked")
                throw new Exception("A locked file blocked an unrelated upload or was not queued.");
        }
        while (session.Status.Pending != 0 || session.Status.Error is not null)
            await Task.Delay(50, deadline.Token);
        if (await http.GetStringAsync(new Uri(endpoint, "locked.txt")) != "retry after unlocking")
            throw new Exception("The locked file was not retried before the next poll.");
        checks.Add("a locked local file is retried independently and does not block another upload");
        Console.WriteLine("PASS: " + checks[^1]);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var destination = Path.Combine(root, "renamed-locked.txt");
        File.Move(busy, destination);
        File.AppendAllText(destination, " and edited");
        using (File.Open(destination, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            while (session.Status.Error is null)
                await Task.Delay(50, deadline.Token);
            if (await http.GetStringAsync(new Uri(endpoint, "locked.txt")) != "retry after unlocking")
                throw new Exception("A locked rename lost its original before upload.");
        }
        while (session.Status.Pending != 0 || session.Status.Error is not null)
            await Task.Delay(50, deadline.Token);
        if (await http.GetStringAsync(new Uri(endpoint, "renamed-locked.txt")) != "retry after unlocking and edited" ||
            (await remote.ListAsync(all, deadline.Token)).Entries.ContainsKey("locked.txt"))
            throw new Exception("Unlocking did not complete both sides of the rename before polling.");
        checks.Add("a locked rename retains the original until the edited destination uploads");
        Console.WriteLine("PASS: " + checks[^1]);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        session.Paused = true;
        var beforeRecovery = session.Status.LastSync;
        var pausedFilename = Path.Combine(root, "paused-local.txt");
        File.WriteAllText(pausedFilename, "uploaded only by the manual pass");
        var nestedFilename = Path.Combine(root, "documents", "nested.txt");
        session.Cloud!.FreeSpace(nestedFilename);
        using (var response = await http.PutAsync(new Uri(endpoint, "documents/nested.txt"),
            new StringContent("remote edit while paused")))
            response.EnsureSuccessStatusCode();
        try
        {
            await Task.Run(() => File.ReadAllText(nestedFilename)).WaitAsync(TimeSpan.FromSeconds(5));
            throw new Exception("A stale placeholder unexpectedly opened without a metadata refresh.");
        }
        catch (IOException) { }
        await Task.Delay(500);
        if (session.Status.Error is null || session.Status.LastSync != beforeRecovery ||
            session.Status.Phase == "Checking for changes")
            throw new Exception("A paused download error was hidden or started an automatic synchronization pass.");
        using (var response = await http.GetAsync(new Uri(endpoint, "paused-local.txt")))
            if (response.StatusCode != System.Net.HttpStatusCode.NotFound)
                throw new Exception(
                    "A failed file open triggered an automatic upload while synchronization was paused.");
        var beforeManual = session.Status.LastSync;
        session.RequestSync();
        while (session.Status.LastSync <= beforeManual)
            await Task.Delay(50, deadline.Token);
        if (await http.GetStringAsync(new Uri(endpoint, "paused-local.txt")) != "uploaded only by the manual pass")
            throw new Exception("A manual pass did not synchronize the paused connection.");
    }
    checks.Add("pause blocks automatic recovery passes while allowing an explicit manual sync");
    Console.WriteLine("PASS: " + checks[^1]);

    using (var response = await http.PutAsync(new Uri(endpoint, "swap-a.txt"), new StringContent("alpha")))
        response.EnsureSuccessStatusCode();
    using (var response = await http.PutAsync(new Uri(endpoint, "swap-b.txt"), new StringContent("beta")))
        response.EnsureSuccessStatusCode();
    provider = new CloudFilesProvider(root, remote, profileId, "Windows integration test", Console.WriteLine);
    engine = new SyncEngine(root, remote, log: Console.WriteLine, cloud: provider);
    await provider.ConnectAsync();
    await engine.SyncOnceAsync();
    var first = Path.Combine(root, "swap-a.txt");
    var second = Path.Combine(root, "swap-b.txt");
    var moved = Path.Combine(root, "swap-temp.txt");
    File.Move(first, moved);
    File.Move(second, first);
    File.Move(moved, second);
    Console.WriteLine("Swapped placeholder states: " + provider.Inspect(first) + "; " + provider.Inspect(second));
    var swapped = await engine.SyncOnceAsync();
    if (swapped.Failed != 0 || await http.GetStringAsync(new Uri(endpoint, "swap-a.txt")) != "beta" ||
        await http.GetStringAsync(new Uri(endpoint, "swap-b.txt")) != "alpha")
        throw new Exception("Swapping tracked placeholders did not synchronize the contents at their new paths.");
    checks.Add("swapping tracked placeholders synchronizes the content at both paths");
    Console.WriteLine("PASS: " + checks[^1]);

    var vanished = Path.Combine(root, "deleted-during-upload.txt");
    File.WriteAllText(vanished, "removed while the upload completes");
    transport.AfterPut = request =>
    {
        if (request.RequestUri!.AbsolutePath.EndsWith("/deleted-during-upload.txt", StringComparison.Ordinal))
            File.Delete(vanished);
    };
    try { await engine.SyncOnceAsync(); }
    finally { transport.AfterPut = null; }
    await engine.SyncOnceAsync();
    using (var response = await http.GetAsync(new Uri(endpoint, "deleted-during-upload.txt")))
        if (File.Exists(vanished) || response.StatusCode != System.Net.HttpStatusCode.NotFound)
            throw new Exception("A file deleted during its upload was resurrected on the next pass.");
    checks.Add("deletion during a committed upload stays deleted on the next pass");
    Console.WriteLine("PASS: " + checks[^1]);

    var busyUpload = Path.Combine(root, "busy-after-upload.txt");
    File.WriteAllText(busyUpload, "first uploaded version");
    FileStream? heldUpload = null;
    transport.AfterPut = request =>
    {
        if (request.RequestUri!.AbsolutePath.EndsWith("/busy-after-upload.txt", StringComparison.Ordinal))
            heldUpload = new FileStream(busyUpload, FileMode.Open, FileAccess.Read, FileShare.Read);
    };
    try { await engine.SyncOnceAsync(); }
    finally { transport.AfterPut = null; heldUpload?.Dispose(); }
    File.WriteAllText(busyUpload, "a subsequent local edit");
    var busyResult = await engine.SyncOnceAsync();
    if (busyResult.Failed != 0 || busyResult.Conflicts != 0 ||
        await http.GetStringAsync(new Uri(endpoint, "busy-after-upload.txt")) != "a subsequent local edit")
        throw new Exception("A locked metadata update turned the client's own upload into a false conflict.");
    checks.Add("a local metadata lock after upload does not cause a false conflict on the next edit");
    Console.WriteLine("PASS: " + checks[^1]);

    var unsynchronized = Path.Combine(root, "keep-after-uninstall.txt");
    File.WriteAllText(unsynchronized, "unsynchronized local bytes");
    provider.FreeSpace(Path.Combine(root, "swap-a.txt"));
    engine.Dispose();
    engine = null;
    provider.Dispose();
    new ConnectionProfile { Id = profileId, LocalFolder = root }.DetachLocalFolder();
    if (StorageProviderSyncRootManager.GetCurrentSyncRoots().Any(p => p.Id == provider.RegistrationId) ||
        File.ReadAllText(unsynchronized) != "unsynchronized local bytes" ||
        File.Exists(Path.Combine(root, ".axes-sync", "state.db")) ||
        Directory.GetFiles(Path.Combine(root, ".axes-sync", "recovery"), "state.db",
            SearchOption.AllDirectories).Length == 0)
        throw new Exception("Detaching lost local data, kept a stale baseline or left an Explorer registration.");
    engine = new SyncEngine(root, remote);
    var reconnected = await engine.SyncOnceAsync();
    using (var response = await http.GetAsync(new Uri(endpoint, "swap-a.txt")))
        if (reconnected.Failed != 0 || response.StatusCode != System.Net.HttpStatusCode.OK ||
            !File.Exists(Path.Combine(root, "swap-a.txt")))
            throw new Exception("Reconnecting after detachment propagated a placeholder removal as a deletion.");
    checks.Add("uninstall detachment preserves local bytes and recovery state; reconnect keeps remote files");
    Console.WriteLine("PASS: " + checks[^1]);

    var report = new { endpoint = endpoint.AbsoluteUri, root, checks, completed = DateTimeOffset.UtcNow };
    File.WriteAllText(Path.Combine(Directory.GetParent(root)!.FullName, folderName + ".json"),
        JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}

catch (Exception error)
{
    Console.Error.WriteLine(error);
    if (engine is not null)
        foreach (var pending in engine.State.ReadPending().Values)
            Console.Error.WriteLine($"Pending {pending.Path}: {pending.Error}");
    return 1;
}
finally
{
    try { engine?.Dispose(); }
    finally
    {
        try { provider?.Dispose(); }
        finally
        {
            if (provider is not null &&
                StorageProviderSyncRootManager.GetCurrentSyncRoots().Any(p => p.Id == provider.RegistrationId))
                StorageProviderSyncRootManager.Unregister(provider.RegistrationId);
        }
    }
}

internal sealed class CountingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private int gets;
    public int Gets => Volatile.Read(ref gets);
    public bool BlockGets { get; set; }
    public bool BreakDownloads { get; set; }
    public System.Collections.Concurrent.ConcurrentQueue<string> RangeRequests { get; } = new();
    public Action<HttpRequestMessage>? AfterPut { get; set; }
    public TaskCompletionSource GetStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.Method == HttpMethod.Get)
        {
            Interlocked.Increment(ref gets);
            if (request.Headers.Range is not null) RangeRequests.Enqueue(request.Headers.Range.ToString());
            if (BlockGets)
            {
                GetStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
        }
        var response = await base.SendAsync(request, token);
        if (BreakDownloads && request.Method == HttpMethod.Get)
        {
            var original = response.Content;
            var bytes = await original.ReadAsByteArrayAsync(token);
            var modified = original.Headers.LastModified;
            original.Dispose();
            response.Content = new StreamContent(new InterruptedReadStream(bytes));
            response.Content.Headers.ContentLength = bytes.Length;
            response.Content.Headers.LastModified = modified;
        }
        if (request.Method == HttpMethod.Put)
            AfterPut?.Invoke(request);
        return response;
    }
}

internal sealed class InterruptedReadStream(byte[] bytes) : Stream
{
    private readonly MemoryStream source = new(bytes);
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => source.Length;
    public override long Position { get => source.Position; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        if (source.Position >= 32768) throw new IOException("Simulated connection loss after a partial body");
        return await source.ReadAsync(buffer[..(int)Math.Min(buffer.Length, 32768 - source.Position)], token);
    }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) source.Dispose(); base.Dispose(disposing); }
}
