using System.Text.Json;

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
}

public sealed record DesktopSettings
{
    public int PollIntervalSeconds { get; init; } = 15;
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
