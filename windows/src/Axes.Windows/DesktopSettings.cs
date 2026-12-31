using Axes.Sync;
using System.Security.Principal;
using System.Text.Json;
using Windows.Storage.Provider;

namespace Axes.Windows;

public sealed record ConnectionProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "New server";
    public string Url { get; init; } = "";
    public string LocalFolder { get; init; } = "";
    public string? Username { get; init; }
    public Guid? CredentialId { get; init; }
    public bool UseCloudFiles { get; init; } = true;
    public bool Enabled { get; init; } = true;
    public string[] ExcludedPaths { get; init; } = [];
    public bool VerifyUploads { get; init; } = true;

    public bool CanReusePassword(Uri endpoint, string username) =>
        Username == username && Uri.TryCreate(Url, UriKind.Absolute, out var saved) &&
        saved.Scheme == endpoint.Scheme && saved.IdnHost == endpoint.IdnHost && saved.Port == endpoint.Port;

    public void DetachLocalFolder()
    {
        var stateDirectory = Path.Combine(LocalFolder, ".axes-sync");
        SyncState.CheckStorage(stateDirectory);
        using var folderLock = Directory.Exists(stateDirectory) ? new FileStream(
            Path.Combine(stateDirectory, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) : null;
        if (File.Exists(Path.Combine(stateDirectory, "state.db")))
        {
            var recovery = Path.Combine(stateDirectory, "recovery", "removed-connection-" + Guid.NewGuid());
            Directory.CreateDirectory(recovery);
            // Unregistering removes online-only names. Retire the baseline to prevent remote deletions on reconnect,
            // and keep the previous queue and staged bytes available for recovery.
            foreach (var name in new[] { "state.db", "state.db-wal", "state.db-shm" })
                if (File.Exists(Path.Combine(stateDirectory, name)))
                    File.Move(Path.Combine(stateDirectory, name), Path.Combine(recovery, name));
            if (Directory.Exists(Path.Combine(stateDirectory, "transfers")))
                Directory.Move(Path.Combine(stateDirectory, "transfers"), Path.Combine(recovery, "transfers"));
        }
        if (UseCloudFiles)
        {
            var registrationId = "Axes!" + WindowsIdentity.GetCurrent().User!.Value + "!" + Id;
            if (StorageProviderSyncRootManager.GetCurrentSyncRoots().Any(p => p.Id == registrationId))
                StorageProviderSyncRootManager.Unregister(registrationId);
        }
    }
}

public sealed record DesktopSettings
{
    public int PollIntervalSeconds { get; init; } = 15;
    public int MaximumTransfers { get; init; } = 3;
    public long MinimumFreeBytes { get; init; } = 1L << 30;
    public long MaximumSnapshotBytes { get; init; } = 16L << 30;
    public List<ConnectionProfile> Connections { get; init; } = [];
    public static string Filename { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Axes", "settings.json");

    public static DesktopSettings Load(string? filename = null)
    {
        filename ??= Filename;
        if (!File.Exists(filename))
            return new DesktopSettings();
        return JsonSerializer.Deserialize<DesktopSettings>(File.ReadAllText(filename),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }

    public void Save(string? filename = null)
    {
        filename ??= Filename;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filename))!);
        var temporary = filename + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this,
            new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, filename, true);
    }
}
