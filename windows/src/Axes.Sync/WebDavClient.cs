using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Axes.Sync;

public sealed record RemoteEntry(string Path, bool IsDirectory, string? ETag,
    long? Length = null, DateTimeOffset? Modified = null);
public sealed record DownloadedFile(string Filename, string Hash, string? ETag);

public sealed class WebDavClient
{
    private readonly HttpClient http;
    public Uri Root { get; }
    public string Account { get; }

    public WebDavClient(HttpClient http, Uri root, string account = "")
    {
        this.http = http;
        Root = new Uri(root.AbsoluteUri.TrimEnd('/') + '/');
        Account = account;
    }

    public async Task<Dictionary<string, RemoteEntry>> ListAsync(Regex excluded, CancellationToken cancellationToken)
    {
        XNamespace dav = "DAV:";
        var entries = new Dictionary<string, RemoteEntry>(StringComparer.OrdinalIgnoreCase);
        var folders = new Queue<Uri>();
        folders.Enqueue(Root);
        while (folders.TryDequeue(out var folder))
        {
            using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), folder);
            request.Headers.Add("Depth", "1");
            request.Content = new StringContent("""
                <d:propfind xmlns:d="DAV:"><d:prop><d:resourcetype/><d:getetag/>
                <d:getcontentlength/><d:getlastmodified/></d:prop></d:propfind>
                """, Encoding.UTF8, "application/xml");
            using var response = await http.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            var document = XDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.Root?.Name != dav + "multistatus")
                throw new IOException("The WebDAV directory response is not a multistatus document.");
            var foundSelf = false;
            foreach (var item in document.Root.Elements(dav + "response"))
            {
                var href = new Uri(folder, item.Element(dav + "href")!.Value);
                if (!Root.IsBaseOf(href) && href != new Uri(Root.AbsoluteUri.TrimEnd('/')))
                    throw new IOException("The WebDAV response points outside the configured remote folder.");
                var relative = Root.MakeRelativeUri(href).ToString().TrimEnd('/');
                var path = string.Join('/', relative.Split('/').Select(Uri.UnescapeDataString));
                if (Uri.UnescapeDataString(href.AbsolutePath).TrimEnd('/') ==
                    Uri.UnescapeDataString(folder.AbsolutePath).TrimEnd('/'))
                {
                    foundSelf = true;
                    path = "";
                }
                var properties = item.Elements(dav + "propstat")
                    .Where(p => p.Element(dav + "status")!.Value.Split(' ')[1] == "200")
                    .SelectMany(p => p.Element(dav + "prop")!.Elements()).ToList();
                if (properties.Count == 0)
                    throw new IOException($"Cannot read WebDAV resource properties: {path}");
                if (path.Length == 0)
                {
                    if (!properties.Any(p => p.Name == dav + "resourcetype" &&
                        p.Element(dav + "collection") is not null))
                        throw new IOException("The WebDAV sync root must remain a directory.");
                    continue;
                }

                // Remote names must map to distinct, ordinary Windows paths without escaping the sync root.
                foreach (var segment in relative.Split('/').Select(Uri.UnescapeDataString))
                    if (segment.Length == 0 || segment is "." or ".." || segment.EndsWith('.') ||
                        segment.EndsWith(' ') || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                        segment.Contains('\\') || segment.Contains('/') ||
                        Regex.IsMatch(segment, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)",
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                        throw new IOException($"Remote name cannot be represented safely on Windows: {path}");
                if (excluded.IsMatch(path))
                    continue;
                var expectedParent = path.Contains('/') ? path[..path.LastIndexOf('/')] + '/' : "";
                var actualParent = Uri.UnescapeDataString(Root.MakeRelativeUri(folder).ToString());
                if (!expectedParent.Equals(actualParent, StringComparison.Ordinal))
                    throw new IOException($"WebDAV returned a resource outside the requested directory: {path}");
                var isDirectory = properties.Any(p => p.Name == dav + "resourcetype" &&
                    p.Element(dav + "collection") is not null);
                if (!entries.TryAdd(path, new RemoteEntry(path, isDirectory,
                    properties.FirstOrDefault(p => p.Name == dav + "getetag")?.Value,
                    long.TryParse(properties.FirstOrDefault(p => p.Name == dav + "getcontentlength")?.Value,
                        out var length) ? length : null,
                    DateTimeOffset.TryParse(properties.FirstOrDefault(p => p.Name == dav + "getlastmodified")?.Value,
                        out var modified) ? modified : null)))
                    throw new IOException($"Remote names collide on Windows: {path}");
                if (isDirectory)
                    folders.Enqueue(new Uri(Root,
                        string.Join('/', path.Split('/').Select(Uri.EscapeDataString)) + '/'));
            }
            if (!foundSelf)
                throw new IOException("Incomplete WebDAV directory listing; synchronization was stopped.");
        }
        return entries;
    }

    public async Task<DownloadedFile> DownloadAsync(string path, string filename, string? etag,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(Root, string.Join('/', path.Split('/').Select(Uri.EscapeDataString))));
        if (etag is not null && !etag.StartsWith("W/", StringComparison.Ordinal))
            request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using (var destination = new FileStream(filename, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await response.Content.CopyToAsync(destination, cancellationToken);
            destination.Flush(true);
        }
        await using var downloaded = File.OpenRead(filename);
        return new DownloadedFile(filename,
            Convert.ToHexString(await SHA256.HashDataAsync(downloaded, cancellationToken)),
            response.Headers.ETag?.ToString());
    }

    public async Task UploadAsync(string path, string filename, string? etag, bool exists,
        CancellationToken cancellationToken)
    {
        if (exists && (etag is null || etag.StartsWith("W/", StringComparison.Ordinal)))
            throw new IOException("A strong ETag is required to safely overwrite a remote file.");
        var segments = path.Split('/');
        for (var depth = 1; depth < segments.Length; depth++)
        {
            using var mkdir = new HttpRequestMessage(new HttpMethod("MKCOL"),
                new Uri(Root, string.Join('/', segments.Take(depth).Select(Uri.EscapeDataString)) + '/'));
            using var result = await http.SendAsync(mkdir, cancellationToken);
            if (result.StatusCode != HttpStatusCode.MethodNotAllowed)
                result.EnsureSuccessStatusCode();
        }
        using var request = new HttpRequestMessage(HttpMethod.Put,
            new Uri(Root, string.Join('/', segments.Select(Uri.EscapeDataString))));
        if (exists)
            request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag!));
        else
            request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        request.Content = new StreamContent(File.OpenRead(filename));
        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task DeleteAsync(string path, string? etag, CancellationToken cancellationToken)
    {
        if (etag is null || etag.StartsWith("W/", StringComparison.Ordinal))
            throw new IOException("A strong ETag is required to safely delete a remote file.");
        using var request = new HttpRequestMessage(HttpMethod.Delete,
            new Uri(Root, string.Join('/', path.Split('/').Select(Uri.EscapeDataString))));
        request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NoContent or HttpStatusCode.NotFound))
            throw new HttpRequestException($"WebDAV deletion failed: HTTP {(int)response.StatusCode}.",
                null, response.StatusCode);
    }
}
