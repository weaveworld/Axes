using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Axes.Sync;

if (args.Length is < 1 or > 2 || args.Length == 2 && args[1] != "--preserve-dates")
{
    Console.WriteLine("Usage: Axes.WebDavChecks <WebDAV server URL> [--preserve-dates]");
    return 2;
}
using var transport = new ListingCounterHandler(new HttpClientHandler { AllowAutoRedirect = false });
using var http = new HttpClient(transport);
http.Timeout = TimeSpan.FromSeconds(30);
var username = Environment.GetEnvironmentVariable("AXES_TEST_DAV_USERNAME");
if (!string.IsNullOrEmpty(username))
{
    if (!args[0].StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        throw new ArgumentException("Authenticated tests require HTTPS.");
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(
        Encoding.UTF8.GetBytes(username + ":" + Environment.GetEnvironmentVariable("AXES_TEST_DAV_PASSWORD"))));
}
var preserveDates = args.Length == 2;
var originalDate = DateTimeOffset.Parse("2001-02-03T04:05:06Z");
var id = "axes-test-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8];
var endpoint = new Uri(new Uri(args[0].TrimEnd('/') + '/'), id + '/');
var local = Path.GetFullPath(Path.Combine("artifacts", "webdav-checks", id));
Directory.CreateDirectory(local);
var checks = new List<string>();
using (var request = new HttpRequestMessage(new HttpMethod("MKCOL"), endpoint))
using (var response = await http.SendAsync(request))
    response.EnsureSuccessStatusCode();
Console.WriteLine($"Remote test folder: {endpoint}");
Console.WriteLine($"Local test folder: {local}");
var remote = new WebDavClient(http, endpoint);
SyncEngine? engine = null;
try
{
    engine = new SyncEngine(local, remote);
    File.WriteAllText(Path.Combine(local, "local.txt"), "first local version");
    if (preserveDates)
        File.SetLastWriteTimeUtc(Path.Combine(local, "local.txt"), originalDate.UtcDateTime);
    var result = await engine.SyncOnceAsync();
    if (result.Uploaded != 1 || await http.GetStringAsync(new Uri(endpoint, "local.txt")) != "first local version")
        throw new Exception("Initial upload failed.");
    checks.Add("upload");
    if (preserveDates)
    {
        if ((await remote.ListAsync(new Regex("^$"), default)).Entries["local.txt"].Modified != originalDate)
            throw new Exception("The server did not retain the upload's Last-Modified date.");
        var earlier = originalDate.AddYears(-1);
        File.SetLastWriteTimeUtc(Path.Combine(local, "local.txt"), earlier.UtcDateTime);
        engine.Dispose();
        engine = null;
        using (var offline = new HttpClient(new OfflineHandler()))
        using (var interrupted = new SyncEngine(local, new WebDavClient(offline, endpoint)))
        {
            try { await interrupted.SyncOnceAsync(); } catch (HttpRequestException) { }
            if (interrupted.State.ReadPending()["local.txt"].Modified != earlier.ToUnixTimeSeconds())
                throw new Exception("A date-only edit was not persisted while offline.");
        }
        engine = new SyncEngine(local, remote);
        result = await engine.SyncOnceAsync();
        if (result.Uploaded != 1 || result.Failed != 0 ||
            File.GetLastWriteTimeUtc(Path.Combine(local, "local.txt")) != earlier.UtcDateTime ||
            (await remote.ListAsync(new Regex("^$"), default)).Entries["local.txt"].Modified != earlier)
            throw new Exception("An earlier date-only upload did not recover after an offline restart.");
        checks.Add("earlier date-only uploads survive an offline restart and preserve their date");
    }

    var supportsSync = transport.Reports > 0;
    var propFinds = transport.PropFinds;
    var reports = transport.Reports;
    result = await engine.SyncOnceAsync();
    if (result != new SyncResult(0, 0, 0, 0, 0) || supportsSync &&
        (transport.PropFinds != propFinds || transport.Reports <= reports))
        throw new Exception("An idle pass did not use incremental reports or the full-listing fallback correctly.");
    engine.Dispose();
    engine = null;
    engine = new SyncEngine(local, remote);
    reports = transport.Reports;
    result = await engine.SyncOnceAsync();
    if (result != new SyncResult(0, 0, 0, 0, 0) || supportsSync &&
        (transport.PropFinds != propFinds || transport.Reports <= reports))
        throw new Exception("The remote listing and synchronization token did not survive restart.");
    checks.Add(supportsSync ? "DAV Sync reports and cached listings survive restart without PROPFIND" :
        "ordinary WebDAV full-listing fallback");

    using (var body = new StringContent("first remote version"))
    {
        if (preserveDates)
            body.Headers.LastModified = originalDate.AddDays(1);
        using (var response = await http.PutAsync(new Uri(endpoint, "remote.txt"), body))
            response.EnsureSuccessStatusCode();
    }
    result = await engine.SyncOnceAsync();
    if (result.Downloaded != 1 || File.ReadAllText(Path.Combine(local, "remote.txt")) != "first remote version")
        throw new Exception("Initial download failed.");
    checks.Add("download");
    if (preserveDates)
    {
        if (File.GetLastWriteTimeUtc(Path.Combine(local, "remote.txt")) != originalDate.AddDays(1).UtcDateTime)
            throw new Exception("A download did not retain its server date.");
        checks.Add("download retains server date");
    }

    var originalTag = (await remote.ListAsync(new Regex("^$"), default)).Entries["local.txt"].ETag;
    using (var request = new HttpRequestMessage(HttpMethod.Put, new Uri(endpoint, "local.txt")))
    {
        request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse("\"deliberately-stale\""));
        request.Content = new StringContent("must never overwrite");
        using var response = await http.SendAsync(request);
        if (response.StatusCode != HttpStatusCode.PreconditionFailed)
            throw new Exception($"The server ignored If-Match: HTTP {(int)response.StatusCode}.");
    }
    if (await http.GetStringAsync(new Uri(endpoint, "local.txt")) != "first local version")
        throw new Exception("A rejected write changed the resource.");
    checks.Add("stale conditional write rejected");

    File.WriteAllText(Path.Combine(local, "local.txt"), "second local version");
    result = await engine.SyncOnceAsync();
    if (result.Uploaded != 1 || await http.GetStringAsync(new Uri(endpoint, "local.txt")) != "second local version")
        throw new Exception("Local edit was not uploaded.");
    var updatedTag = (await remote.ListAsync(new Regex("^$"), default)).Entries["local.txt"].ETag;
    if (originalTag == updatedTag)
        throw new Exception("The ETag did not change after a content update.");
    checks.Add("local edit and ETag update");

    using (var response = await http.PutAsync(new Uri(endpoint, "remote.txt"),
        new StringContent("second remote version")))
        response.EnsureSuccessStatusCode();
    result = await engine.SyncOnceAsync();
    if (result.Downloaded != 1 || File.ReadAllText(Path.Combine(local, "remote.txt")) != "second remote version")
        throw new Exception("Remote edit was not downloaded.");
    checks.Add("remote edit");

    File.WriteAllText(Path.Combine(local, "local.txt"), "conflicting local edit");
    using (var response = await http.PutAsync(new Uri(endpoint, "local.txt"),
        new StringContent("conflicting remote edit")))
        response.EnsureSuccessStatusCode();
    result = await engine.SyncOnceAsync();
    var conflict = Directory.GetFiles(local, "*conflict*").Single();
    if (result.Conflicts != 1 || File.ReadAllText(conflict) != "conflicting local edit" ||
        File.ReadAllText(Path.Combine(local, "local.txt")) != "conflicting remote edit")
        throw new Exception("Conflict versions were not preserved.");
    await engine.SyncOnceAsync();
    if (await http.GetStringAsync(new Uri(endpoint, Uri.EscapeDataString(Path.GetFileName(conflict)))) !=
        "conflicting local edit")
        throw new Exception("Conflict copy was not uploaded.");
    checks.Add("concurrent edits preserve both versions");

    File.Delete(Path.Combine(local, "local.txt"));
    result = await engine.SyncOnceAsync();
    using (var response = await http.GetAsync(new Uri(endpoint, "local.txt")))
        if (result.Deleted != 1 || response.StatusCode != HttpStatusCode.NotFound)
            throw new Exception("Local deletion did not propagate.");
    using (var response = await http.DeleteAsync(new Uri(endpoint, "remote.txt")))
        response.EnsureSuccessStatusCode();
    result = await engine.SyncOnceAsync();
    if (result.Deleted != 1 || File.Exists(Path.Combine(local, "remote.txt")))
        throw new Exception("Remote deletion did not propagate.");
    checks.Add("deletion in both directions");

    engine.Dispose();
    engine = null;
    File.WriteAllText(Path.Combine(local, "restart.txt"), "queued before restart");
    using (var offline = new HttpClient(new OfflineHandler()))
    using (var interrupted = new SyncEngine(local, new WebDavClient(offline, endpoint)))
    {
        try { await interrupted.SyncOnceAsync(); }
        catch (HttpRequestException) { }
        if (!interrupted.State.ReadPending().ContainsKey("restart.txt"))
            throw new Exception("The interrupted upload was not persisted.");
    }
    engine = new SyncEngine(local, remote);
    result = await engine.SyncOnceAsync();
    if (result.Uploaded != 1 || engine.State.ReadPending().Count != 0 ||
        await http.GetStringAsync(new Uri(endpoint, "restart.txt")) != "queued before restart")
        throw new Exception("Restart recovery failed.");
    checks.Add("persisted upload recovers after offline restart");

    engine.Dispose();
    engine = null;
    File.WriteAllText(Path.Combine(local, "lost-response.txt"), "committed before response was lost");
    using (var flaky = new HttpClient(new LostResponseHandler(new HttpClientHandler { AllowAutoRedirect = false })))
    {
        flaky.DefaultRequestHeaders.Authorization = http.DefaultRequestHeaders.Authorization;
        using var interrupted = new SyncEngine(local, new WebDavClient(flaky, endpoint));
        if ((await interrupted.SyncOnceAsync()).Failed != 1)
            throw new Exception("Lost-response scenario did not retain the upload.");
    }
    engine = new SyncEngine(local, remote);
    result = await engine.SyncOnceAsync();
    if (result.Failed != 0 || result.Conflicts != 0 || engine.State.ReadPending().Count != 0)
        throw new Exception("A committed upload did not reconcile after restart.");
    checks.Add("lost upload response reconciles after restart");

    Directory.CreateDirectory(Path.Combine(local, "Documents ő @"));
    File.WriteAllBytes(Path.Combine(local, "Documents ő @", "binary.bin"), RandomNumberGenerator.GetBytes(100_003));
    result = await engine.SyncOnceAsync();
    var bytes = await http.GetByteArrayAsync(new Uri(endpoint,
        Uri.EscapeDataString("Documents ő @") + "/binary.bin"));
    if (result.Uploaded != 1 || !bytes.AsSpan().SequenceEqual(
        File.ReadAllBytes(Path.Combine(local, "Documents ő @", "binary.bin"))))
        throw new Exception("Nested binary round trip failed.");
    checks.Add("nested Unicode names and exact binary content");

    File.WriteAllText(Path.Combine(local, "rename-source.txt"), "preserve through rename");
    await engine.SyncOnceAsync();
    File.Move(Path.Combine(local, "rename-source.txt"), Path.Combine(local, "rename-target.txt"));
    engine.Dispose();
    engine = new SyncEngine(local, remote);
    result = await engine.SyncOnceAsync();
    if (result.Failed != 0 || transport.Moves == 0 ||
        await remote.StatAsync("rename-source.txt", default) is not null ||
        await http.GetStringAsync(new Uri(endpoint, "rename-target.txt")) != "preserve through rename")
        throw new Exception("A verified file rename did not recover after restart.");
    checks.Add("conditional file rename survives restart");

    File.WriteAllText(Path.Combine(local, "welcome.txt"), "Axes live WebDAV test completed successfully.\r\n");
    await engine.SyncOnceAsync();
    var report = new
    {
        endpoint = endpoint.AbsoluteUri,
        localFolder = local,
        passed = checks,
        completed = DateTimeOffset.UtcNow
    };
    File.WriteAllText(Path.Combine(Directory.GetParent(local)!.FullName, id + ".json"),
        JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    foreach (var check in checks)
        Console.WriteLine("PASS: " + check);
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    if (engine is not null)
        foreach (var pending in engine.State.ReadPending().Values)
            Console.Error.WriteLine($"Pending {pending.Path}: {pending.Error}");
    foreach (var check in checks)
        Console.WriteLine("PASS: " + check);
    return 1;
}
finally { engine?.Dispose(); }

internal sealed class ListingCounterHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    public int Reports { get; private set; }
    public int PropFinds { get; private set; }
    public int Moves { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var response = await base.SendAsync(request, token);
        if (request.Method.Method == "REPORT" && response.StatusCode == HttpStatusCode.MultiStatus)
            Reports++;
        if (request.Method.Method == "PROPFIND")
            PropFinds++;
        if (request.Method.Method == "MOVE")
            Moves++;
        return response;
    }
}

internal sealed class OfflineHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        throw new HttpRequestException("Simulated offline connection.");
    }
}

internal sealed class LostResponseHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private bool dropped;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var response = await base.SendAsync(request, token);
        if (!dropped && request.Method == HttpMethod.Put)
        {
            dropped = true;
            response.Dispose();
            throw new HttpRequestException("Simulated response loss after the real server committed the upload.");
        }
        return response;
    }
}
