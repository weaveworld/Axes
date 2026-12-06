using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using Axes.Sync;

namespace Axes.Windows;

public sealed record SessionStatus(string Phase, DateTimeOffset? LastSync = null,
    SyncResult? Result = null, int Pending = 0, string? Error = null);

public sealed class SyncSession : IAsyncDisposable
{
    private readonly CancellationTokenSource cancellation = new();
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly ConcurrentQueue<string> messages = new();
    private readonly Task worker;
    private SessionStatus status = new("Starting");
    public ConnectionProfile Profile { get; }
    public SessionStatus Status => Volatile.Read(ref status);
    public string[] Messages => messages.ToArray();
    public bool Paused { get; set; }
    public CloudFilesProvider? Cloud { get; private set; }

    public SyncSession(ConnectionProfile profile, int pollIntervalSeconds)
    {
        Profile = profile;
        worker = Task.Run(async () =>
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromMinutes(10)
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
                var remote = new WebDavClient(http, url, profile.Username ?? "");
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
                }, Cloud);
                if (Cloud is not null)
                    await Cloud.ConnectAsync();
                var forced = true;
                do
                {
                    if (!Paused || forced)
                    {
                        status = status with { Phase = "Synchronizing" };
                        try
                        {
                            var result = await engine.SyncOnceAsync(cancellation.Token);
                            var pending = engine.State.ReadPending();
                            status = new SessionStatus(result.Failed == 0 ? "Up to date" : "Needs attention",
                                DateTimeOffset.Now, result, pending.Count,
                                pending.Values.FirstOrDefault(p => p.Error is not null)?.Error);
                        }
                        catch (Exception error) when (!cancellation.IsCancellationRequested)
                        {
                            status = new SessionStatus("Connection error", status.LastSync,
                                status.Result, engine.State.ReadPending().Count, error.Message);
                            messages.Enqueue(DateTime.Now.ToString("HH:mm:ss ") + error.Message);
                            while (messages.Count > 200)
                                messages.TryDequeue(out _);
                        }
                    }
                    forced = await wake.WaitAsync(TimeSpan.FromSeconds(pollIntervalSeconds), cancellation.Token);
                } while (!cancellation.IsCancellationRequested);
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
        if (!cancellation.IsCancellationRequested)
            try
            {
                wake.Release();
            }
            catch (SemaphoreFullException) { }
    }

    public async ValueTask DisposeAsync()
    {
        cancellation.Cancel();
        await worker;
        wake.Dispose();
        cancellation.Dispose();
    }
}
