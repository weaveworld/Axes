using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Axes.Sync;

if (args.Length != 2 || args[0] is not ("sync" or "watch" or "status"))
{
    Console.WriteLine("Usage: Axes.Cli <sync|watch|status> <settings.json>");
    Console.WriteLine("sync: one pass; watch: repeat passes; status: inspect the persistent pending queue.");
    return args.Length == 0 ? 0 : 2;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
var clients = new List<HttpClient>();
var engines = new List<(string Name, SyncEngine Engine)>();
try
{
    var configurationPath = Path.GetFullPath(args[1]);
    var settings = JsonSerializer.Deserialize<Settings>(await File.ReadAllTextAsync(configurationPath),
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    if (settings.Connections.Length == 0 || settings.PollIntervalSeconds < 1)
        throw new ArgumentException("Configure at least one connection and a positive polling interval.");
    var roots = settings.Connections.Select(c => Path.TrimEndingDirectorySeparator(
        Path.GetFullPath(c.LocalFolder, Path.GetDirectoryName(configurationPath)!))).ToArray();
    var transfers = new TransferPolicy(settings.MaximumTransfers, settings.MinimumFreeBytes, settings.MaximumSnapshotBytes);
    for (var i = 0; i < roots.Length; i++)
        for (var j = 0; j < i; j++)
            if (roots[i].Equals(roots[j], StringComparison.OrdinalIgnoreCase) ||
                roots[i].StartsWith(Path.EndsInDirectorySeparator(roots[j]) ? roots[j] : roots[j] +
                    Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                roots[j].StartsWith(Path.EndsInDirectorySeparator(roots[i]) ? roots[i] : roots[i] +
                    Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Connections must use separate, non-overlapping local folders.");

    for (var i = 0; i < settings.Connections.Length; i++)
    {
        var connection = settings.Connections[i];
        var url = new Uri(connection.Url);
        if (url.Scheme is not ("http" or "https") || url.Query.Length != 0 ||
            url.Fragment.Length != 0 || url.UserInfo.Length != 0)
            throw new ArgumentException("Use an HTTP(S) WebDAV folder URL without credentials, query or fragment.");
        if (args[0] == "status")
        {
            var stateDirectory = Path.Combine(roots[i], ".axes-sync");
            if (!File.Exists(Path.Combine(stateDirectory, "state.db")))
            {
                Console.WriteLine($"[{connection.Name}] No synchronization state yet.");
                continue;
            }
            using var state = new SyncState(Path.Combine(stateDirectory, "state.db"),
                new Uri(url.AbsoluteUri.TrimEnd('/') + '/').AbsoluteUri + "\n" + (connection.Username ?? ""), true);
            var pending = state.ReadPending();
            Console.WriteLine($"[{connection.Name}] {pending.Count} pending change(s). State: {stateDirectory}");
            foreach (var change in pending.Values)
                Console.WriteLine($"  {change.Kind}: {change.Path}; attempts={change.Attempts}; {change.Error}");
            continue;
        }
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        clients.Add(http);
        if (connection.Username is not null)
        {
            if (url.Scheme != "https" && !url.IsLoopback)
                throw new ArgumentException("Basic authentication requires HTTPS outside localhost.");
            var password = Environment.GetEnvironmentVariable(connection.PasswordEnvironmentVariable ?? "") ??
                throw new ArgumentException($"Set the password environment variable for {connection.Name}.");
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(connection.Username + ":" + password)));
        }
        engines.Add((connection.Name, new SyncEngine(roots[i],
            new WebDavClient(http, url, connection.Username ?? ""), connection.ExcludedPaths,
            message => Console.WriteLine($"[{connection.Name}] {message}"), transfers: transfers,
            verifyUploads: connection.VerifyUploads)));
    }
    if (args[0] == "status")
        return 0;
    var results = await Task.WhenAll(engines.Select(async item =>
    {
        var (name, engine) = item;
        do
        {
            var failed = false;
            try
            {
                var result = await engine.SyncOnceAsync(cancellation.Token, retryVerification: args[0] == "sync",
                    respectRetryDelay: args[0] == "watch");
                failed |= result.Failed != 0;
                var review = engine.State.ReadDeletionReview();
                if (review.Length > 0)
                {
                    failed = true;
                    Console.WriteLine($"[{name}] {review.Length} deletions await review in the desktop application.");
                }
                Console.WriteLine($"[{name}] Uploaded={result.Uploaded}, downloaded={result.Downloaded}, " +
                    $"deleted={result.Deleted}, conflicts={result.Conflicts}, failed={result.Failed}");
            }
            catch (Exception error) when (!cancellation.IsCancellationRequested)
            {
                failed = true;
                Console.Error.WriteLine($"[{name}] {error.Message}");
            }
            if (args[0] == "sync")
                return failed ? 1 : 0;
            await Task.Delay(TimeSpan.FromSeconds(settings.PollIntervalSeconds), cancellation.Token);
        } while (!cancellation.IsCancellationRequested);
        return 0;
    }));
    return results.Max();
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
finally
{
    foreach (var (_, engine) in engines)
        engine.Dispose();
    foreach (var client in clients)
        client.Dispose();
}

internal sealed record Settings
{
    public int PollIntervalSeconds { get; init; } = 30;
    public int MaximumTransfers { get; init; } = 3;
    public long MinimumFreeBytes { get; init; } = 1L << 30;
    public long MaximumSnapshotBytes { get; init; } = 16L << 30;
    public required Connection[] Connections { get; init; }
}

internal sealed record Connection
{
    public required string Name { get; init; }
    public required string Url { get; init; }
    public required string LocalFolder { get; init; }
    public string? Username { get; init; }
    public string? PasswordEnvironmentVariable { get; init; }
    public string[] ExcludedPaths { get; init; } = [];
    public bool VerifyUploads { get; init; } = true;
}
