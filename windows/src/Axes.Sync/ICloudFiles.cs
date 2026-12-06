namespace Axes.Sync;

public readonly record struct CloudFileInfo(bool IsPlaceholder, bool IsInSync, bool IsPartial, bool IsPinned);

public interface ICloudFiles
{
    CloudFileInfo Inspect(string filename);
    void PublishDirectory(string path);
    bool Publish(string path, RemoteEntry file);
    void MarkInSync(string path, string? etag, string hash, bool pinned);
    bool DeleteInSync(string path, string recoveryFilename);
    void KeepLocal(string filename);
}
