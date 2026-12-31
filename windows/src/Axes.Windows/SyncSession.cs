using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using Axes.Sync;

namespace Axes.Windows;

public sealed record SessionStatus(string Phase, DateTimeOffset? LastSync = null,
    SyncResult? Result = null, int Pending = 0, string? Error = null, FileTransfer? Transfer = null,
    double UploadBytesPerSecond = 0, DeletionCandidate[]? Deletions = null);

public sealed class SyncSession : IAsyncDisposable
{
    private readonly CancellationTokenSource cancellation = new();
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly ConcurrentQueue<string> messages = new();
    private readonly Task worker;
    private SessionStatus status = new("Starting");
    public ConnectionProfile Profile { get; }
    private WebDavClient? remote;
    private DeletionCandidate[] deletionReview = [];
    private readonly List<DeletionCandidate> approvals = [];
    private readonly HashSet<string> queued = new(StringComparer.OrdinalIgnoreCase);
    private long speedSampleAt = Stopwatch.GetTimestamp();
    private long speedSampleBytes;
    private double uploadSpeed;
    public SessionStatus Status
    {
        get
        {
            lock (wake)
            {
                // Sample cumulative bytes so files finishing between UI refreshes still contribute to the total rate.
                var now = Stopwatch.GetTimestamp();
                var seconds = Stopwatch.GetElapsedTime(speedSampleAt, now).TotalSeconds;
                if (seconds >= 1)
                {
                    var sent = remote?.UploadedBytes ?? 0;
                    uploadSpeed = (sent - speedSampleBytes) / seconds;
                    speedSampleBytes = sent;
                    speedSampleAt = now;
                }
                var current = Volatile.Read(ref status);
                var transfer = remote?.CurrentTransfer;
                var phase = transfer?.Action ?? (current.Phase == "Up to date" && queued.Count > 0 ?
                    "Changes pending" : current.Phase);
                return current with { Phase = phase, Pending = queued.Count, Transfer = transfer,
                    UploadBytesPerSecond = uploadSpeed, Deletions = Volatile.Read(ref deletionReview) };
            }
        }
    }
    public string[] Messages => messages.ToArray();
    private volatile bool paused;
    public bool Paused
    {
        get => paused;
        set => paused = value;
    }

    private bool manual;
    private bool rescan;
    private HashSet<string> changed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> renames = new(StringComparer.OrdinalIgnoreCase);
    private long readyAt;
    private CancellationTokenSource? polling;

    private void OnChange(object sender, FileSystemEventArgs args)
    {
        if (Paused || args.ChangeType == WatcherChangeTypes.Changed && Directory.Exists(args.FullPath))
            return;
        lock (wake)
        {
            if (cancellation.IsCancellationRequested || rescan)
                return;
            string? source = null;
            foreach (var name in args is RenamedEventArgs rename ? new[] { rename.OldName, args.Name } : [args.Name])
            {
                var path = name!.Replace('\\', '/');
                if (path.Equals(".axes-sync", StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith(".axes-sync/", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (changed.Count == 0)
                    polling?.CancelAfter(1000);
                if (source is not null)
                {
                    // Preserve the link even if an editor replaces the destination with a different NTFS file.
                    foreach (var old in renames.Keys.Where(k => renames[k].Equals(source, StringComparison.OrdinalIgnoreCase)).ToArray())
                        renames[old] = path;
                    renames[source] = path;
                }
                source = path;
                changed.Add(path);
                queued.Add(path);
                readyAt = Environment.TickCount64 + 1000;
                if (wake.CurrentCount == 0)
                    wake.Release();
            }
        }
    }

    public CloudFilesProvider? Cloud { get; private set; }

    public SyncSession(ConnectionProfile profile, int pollIntervalSeconds, TransferPolicy? transfers = null)
    {
        Profile = profile;
        worker = Task.Run(async () =>
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            SyncEngine? engine = null;
            try
            {
                var url = new Uri(profile.Url);
                if (profile.Username is not null)
                {
                    if (url.Scheme != "https" && !url.IsLoopback)
                        throw new InvalidOperationException("Password authentication requires an HTTPS WebDAV URL.");
                    var password = WindowsCredentials.Read(profile.CredentialId ?? profile.Id) ??
                        throw new InvalidOperationException("No saved password. Enter it in the server settings.");
                    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                        Convert.ToBase64String(Encoding.UTF8.GetBytes(profile.Username + ":" + password)));
                }
                remote = new WebDavClient(http, url, profile.Username ?? "");
                if (profile.UseCloudFiles)
                    Cloud = new CloudFilesProvider(profile.LocalFolder, remote, profile.Id, profile.Name, message =>
                    {
                        messages.Enqueue(DateTime.Now.ToString("HH:mm:ss ") + message);
                        while (messages.Count > 200)
                            messages.TryDequeue(out _);
                        if (!cancellation.IsCancellationRequested &&
                            message.StartsWith("Could not open", StringComparison.Ordinal))
                        {
                            status = status with { Phase = "Needs attention", Error = message };
                            if (!Paused)
                                RequestSync();
                        }
                    }, cancellation.Token);
                engine = new SyncEngine(profile.LocalFolder, remote, profile.ExcludedPaths, message =>
                {
                    messages.Enqueue(DateTime.Now.ToString("HH:mm:ss ") + message);
                    while (messages.Count > 200)
                        messages.TryDequeue(out _);
                }, Cloud, transfers, profile.VerifyUploads);
                engine.ProgressChanged += phase => status = status with { Phase = phase };
                var initialPending = engine.State.ReadPending();
                lock (wake)
                    queued.UnionWith(initialPending.Keys);
                engine.State.PendingChanged += (path, pending) =>
                {
                    lock (wake)
                    {
                        if (pending)
                            queued.Add(path);
                        else if (!changed.Contains(path))
                            queued.Remove(path);
                    }
                };
                if (Cloud is not null)
                    await Cloud.ConnectAsync();
                using var watcher = new FileSystemWatcher(engine.LocalFolder)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                        NotifyFilters.LastWrite | NotifyFilters.Size
                };
                watcher.Created += OnChange;
                watcher.Deleted += OnChange;
                watcher.Renamed += OnChange;
                watcher.Changed += OnChange;
                watcher.Error += (_, _) =>
                {
                    lock (wake)
                    {
                        rescan = true;
                        if (!cancellation.IsCancellationRequested && wake.CurrentCount == 0)
                            wake.Release();
                    }
                };
                watcher.EnableRaisingEvents = true;
                var nextPoll = Environment.TickCount64;
                var interrupted = false;
                var retryAt = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                while (!cancellation.IsCancellationRequested)
                {
                    HashSet<string>? paths = null;
                    Dictionary<string, string>? moves = null;
                    bool retryVerification;
                    long delay;
                    lock (wake)
                    {
                        retryVerification = manual;
                        var now = Environment.TickCount64;
                        var nextRetry = retryAt.Count == 0 ? long.MaxValue : retryAt.Values.Min();
                        var nextLocal = changed.Count == 0 ? nextRetry : Math.Min(readyAt, nextRetry);
                        var local = !manual && !rescan && (interrupted || nextLocal < nextPoll);
                        delay = manual ? 0 : Paused ? Timeout.Infinite : rescan ? 0 :
                            Math.Max(0, Math.Min(nextLocal, nextPoll) - now);
                        if (delay == 0)
                        {
                            if (local)
                            {
                                if (changed.Count > 0 && (readyAt <= now || interrupted))
                                {
                                    paths = changed;
                                    changed = new(StringComparer.OrdinalIgnoreCase);
                                }
                                else
                                    paths = new(StringComparer.OrdinalIgnoreCase);
                                foreach (var retry in retryAt.Where(r => r.Value <= now).ToArray())
                                {
                                    paths.Add(retry.Key);
                                    retryAt.Remove(retry.Key);
                                }
                            }
                            else
                            {
                                changed.Clear();
                                retryAt.Clear();
                                if (!manual && !rescan && !interrupted && status.LastSync is not null)
                                    polling = new CancellationTokenSource();
                            }
                            if (renames.Count > 0)
                            {
                                moves = new(renames, StringComparer.OrdinalIgnoreCase);
                                // Retrying a destination must also finish the deferred deletion of its old name.
                                if (paths is not null)
                                    foreach (var (old, target) in moves)
                                        if (paths.Contains(old) || paths.Contains(target) ||
                                            paths.Any(p => p.StartsWith(target + "/", StringComparison.OrdinalIgnoreCase)))
                                        {
                                            paths.Add(old);
                                            paths.Add(target);
                                        }
                            }
                            manual = rescan = false;
                        }
                    }
                    if (delay != 0)
                    {
                        await wake.WaitAsync(TimeSpan.FromMilliseconds(delay), cancellation.Token);
                        continue;
                    }
                    try
                    {
                        status = status with { Phase = "Checking for changes" };
                        DeletionCandidate[] reviewed;
                        lock (wake)
                        {
                            reviewed = approvals.ToArray();
                            approvals.Clear();
                        }
                        // Keep database work on the worker: state notifications acquire wake while holding the database lock.
                        if (reviewed.Length > 0) engine.State.ApproveDeletions(reviewed);
                        var result = await engine.SyncOnceAsync(cancellation.Token, paths, polling?.Token ?? default,
                            backgroundPoll: polling is not null, renames: moves, retryVerification: retryVerification,
                            respectRetryDelay: true);
                        var pending = engine.State.ReadPending();
                        lock (wake)
                        {
                            if (moves is not null)
                                foreach (var (old, target) in moves)
                                    if ((paths is null || paths.Contains(old)) && renames.GetValueOrDefault(old) == target &&
                                        !pending.Keys.Any(p => p.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                                            p.StartsWith(target + "/", StringComparison.OrdinalIgnoreCase)))
                                        renames.Remove(old);
                            queued.Clear();
                            queued.UnionWith(changed);
                            queued.UnionWith(pending.Keys);
                        }
                        retryAt.Clear();
                        var retryStates = engine.State.ReadRetries();
                        foreach (var (path, retry) in retryStates)
                            if (pending.ContainsKey(path) && retry.NextAttempt is { } next)
                                retryAt[path] = Environment.TickCount64 + Math.Max(0, next - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                        var issue = pending.Values.FirstOrDefault(p => p.Error is not null);
                        var review = engine.State.ReadDeletionReview();
                        Volatile.Write(ref deletionReview, review);
                        status = new SessionStatus(pending.Count == 0 ? "Up to date" : "Needs attention",
                            DateTimeOffset.Now, result, Error: review.Length > 0 ?
                                $"Review {review.Length} planned deletions before they continue." : issue is null ? null :
                                $"{issue.Path} — {issue.Error}" + (retryStates.GetValueOrDefault(issue.Path)?.NextAttempt is { } at ?
                                    $" Next attempt: {DateTimeOffset.FromUnixTimeMilliseconds(at).ToLocalTime():HH:mm:ss}." : ""));
                    }
                    catch (OperationCanceledException) when (polling?.IsCancellationRequested == true)
                    {
                        // Prioritize one local batch, then finish a full poll even under continuous writes.
                        interrupted = true;
                        nextPoll = Environment.TickCount64 + 1000;
                        continue;
                    }
                    catch (Exception error) when (!cancellation.IsCancellationRequested)
                    {
                        if (TransferPolicy.IsDiskFull(error))
                            Paused = true;
                        status = new SessionStatus(Paused ? "Paused: insufficient disk space" : "Connection error", status.LastSync,
                            status.Result, Error: error.Message);
                        messages.Enqueue(DateTime.Now.ToString("HH:mm:ss ") + error.Message);
                        while (messages.Count > 200)
                            messages.TryDequeue(out _);
                    }
                    finally
                    {
                        lock (wake)
                        {
                            polling?.Dispose();
                            polling = null;
                        }
                    }
                    if (paths is not null && interrupted)
                    {
                        lock (wake)
                            rescan = true;
                    }
                    if (paths is null)
                    {
                        interrupted = false;
                        nextPoll = Environment.TickCount64 + pollIntervalSeconds * 1000L;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error)
            {
                status = new SessionStatus("Cannot start", Error: error.Message);
                messages.Enqueue(error.Message);
            }
            finally
            {
                Cloud?.Dispose();
                Cloud = null;
                engine?.Dispose();
            }
        });
    }

    public void RequestSync()
    {
        lock (wake)
        {
            manual = true;
            if (!cancellation.IsCancellationRequested && wake.CurrentCount == 0)
                wake.Release();
        }
    }

    public void ApproveDeletions(DeletionCandidate[] reviewed)
    {
        lock (wake)
            approvals.AddRange(reviewed);
        RequestSync();
    }

    public async ValueTask DisposeAsync()
    {
        cancellation.Cancel();
        await worker;
        wake.Dispose();
        cancellation.Dispose();
    }
}
