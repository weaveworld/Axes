using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Axes.Sync;

public sealed record RemoteEntry(string Path, bool IsDirectory, string? ETag,
    long? Length = null, DateTimeOffset? Modified = null);
public sealed record DownloadedFile(string Filename, string Hash, string? ETag);
public sealed record RemoteListing(Dictionary<string, RemoteEntry> Entries, Dictionary<string, string?> Tokens);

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

    public async Task<RemoteListing> ListAsync(Regex excluded, CancellationToken cancellationToken,
        RemoteListing? previous = null)
    {
        XNamespace dav = "DAV:";
        var entries = new Dictionary<string, RemoteEntry>(StringComparer.OrdinalIgnoreCase);
        var tokens = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var folders = new Queue<string>();
        var cached = previous?.Entries.Values.ToLookup(e =>
            e.Path.Contains('/') ? e.Path[..e.Path.LastIndexOf('/')] : "", StringComparer.Ordinal);
        folders.Enqueue("");
        while (folders.TryDequeue(out var folderPath))
        {
            var folder = folderPath.Length == 0 ? Root : new Uri(Root,
                string.Join('/', folderPath.Split('/').Select(Uri.EscapeDataString)) + '/');
            var token = previous?.Tokens.GetValueOrDefault(folderPath);
            var discover = previous?.Tokens.ContainsKey(folderPath) != true;
            if (token is not null && folderPath.Length > 0 && previous!.Entries[folderPath].Path != folderPath)
            {
                token = null;
                discover = true;
            }
            var report = token is not null;
            var triedReport = report;
            var pageTokens = new HashSet<string>(StringComparer.Ordinal);
            if (token is not null)
                pageTokens.Add(token);
            var children = new Dictionary<string, RemoteEntry?>(StringComparer.Ordinal);
            if (report)
                foreach (var entry in cached![folderPath])
                    children.Add(entry.Path, entry);
            while (true)
            {
                using var request = new HttpRequestMessage(new HttpMethod(report ? "REPORT" : "PROPFIND"), folder);
                request.Headers.Add("Depth", report || discover ? "0" : "1");
                request.Content = new StringContent(report ?
                    new XElement(dav + "sync-collection", new XElement(dav + "sync-token", token ?? ""),
                        new XElement(dav + "sync-level", "1"), new XElement(dav + "prop",
                            new XElement(dav + "resourcetype"), new XElement(dav + "getetag"),
                            new XElement(dav + "getcontentlength"), new XElement(dav + "getlastmodified"))).ToString() :
                    """
                    <d:propfind xmlns:d="DAV:"><d:prop><d:resourcetype/><d:getetag/>
                    <d:getcontentlength/><d:getlastmodified/><d:supported-report-set/></d:prop></d:propfind>
                    """, Encoding.UTF8, "application/xml");
                using var response = await http.SendAsync(request, cancellationToken);
                if (report && response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
                {
                    report = false;
                    token = null;
                    children.Clear();
                    continue;
                }
                var content = await response.Content.ReadAsStringAsync(cancellationToken);
                if (report && token is not null && response.StatusCode == HttpStatusCode.Forbidden)
                {
                    XElement? error = null;
                    try { error = XDocument.Parse(content).Root; }
                    catch (XmlException) { }
                    if (error?.Name == dav + "error" && error.Element(dav + "valid-sync-token") is not null)
                    {
                        token = null;
                        children.Clear();
                        pageTokens.Clear();
                        continue;
                    }
                }
                response.EnsureSuccessStatusCode();
                var page = ReadListing(XDocument.Parse(content), folder, report, excluded);
                if (!report)
                {
                    children = page.Children;
                    if (page.SupportsSync && !triedReport)
                    {
                        report = triedReport = true;
                        discover = false;
                        children.Clear();
                        continue;
                    }
                    if (discover)
                    {
                        discover = false;
                        continue;
                    }
                    token = null;
                    break;
                }
                foreach (var (path, entry) in page.Children)
                    if (entry is null)
                        children.Remove(path);
                    else
                        children[path] = entry;
                if (string.IsNullOrWhiteSpace(page.Token))
                    throw new IOException("The WebDAV synchronization response has no sync token.");
                if (page.More && !pageTokens.Add(page.Token))
                    throw new IOException("The WebDAV synchronization page did not advance its token.");
                token = page.Token;
                if (!page.More)
                    break;
            }
            tokens.Add(folderPath, token);
            foreach (var entry in children.Values)
            {
                if (!entries.TryAdd(entry!.Path, entry))
                    throw new IOException($"Remote names collide on Windows: {entry.Path}");
                if (entry.IsDirectory)
                    folders.Enqueue(entry.Path);
            }
        }
        return new RemoteListing(entries, tokens);
    }

    private (Dictionary<string, RemoteEntry?> Children, bool SupportsSync, bool More, string? Token) ReadListing(
        XDocument document, Uri folder, bool report, Regex excluded)
    {
        XNamespace dav = "DAV:";
        if (document.Root?.Name != dav + "multistatus")
            throw new IOException("The WebDAV directory response is not a multistatus document.");
        // DAV URLs remain case-sensitive until the complete collection is checked against Windows path rules.
        var children = new Dictionary<string, RemoteEntry?>(StringComparer.Ordinal);
        var foundSelf = false;
        var supportsSync = false;
        var more = false;
        foreach (var item in document.Root.Elements(dav + "response"))
        {
            var href = new Uri(folder, item.Element(dav + "href")!.Value);
            if (!Root.IsBaseOf(href) && href != new Uri(Root.AbsoluteUri.TrimEnd('/')))
                throw new IOException("The WebDAV response points outside the configured remote folder.");
            var relative = Root.MakeRelativeUri(href).ToString().TrimEnd('/');
            var path = string.Join('/', relative.Split('/').Select(Uri.UnescapeDataString));
            var self = Uri.UnescapeDataString(href.AbsolutePath).TrimEnd('/') ==
                Uri.UnescapeDataString(folder.AbsolutePath).TrimEnd('/');
            var status = item.Element(dav + "status")?.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];
            if (report && self && status == "507" &&
                item.Element(dav + "error")?.Element(dav + "number-of-matches-within-limits") is not null)
            {
                more = true;
                continue;
            }
            if (status is not null && status != "200" && !(report && !self && status == "404"))
                throw new IOException($"Cannot list WebDAV resource {path}: HTTP {status}.");
            var properties = item.Elements(dav + "propstat")
                .Where(p => p.Element(dav + "status")!.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1] == "200")
                .SelectMany(p => p.Element(dav + "prop")!.Elements()).ToList();
            if (self)
            {
                foundSelf = true;
                if (!properties.Any(p => p.Name == dav + "resourcetype" && p.Element(dav + "collection") is not null))
                    throw new IOException("The WebDAV sync root must remain a directory.");
                supportsSync = properties.Where(p => p.Name == dav + "supported-report-set")
                    .Any(p => p.Descendants(dav + "sync-collection").Any());
                continue;
            }
            // Both full listings and deltas must map to distinct, contained Windows paths.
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
            if (properties.Count == 0 && status != "404")
                throw new IOException($"Cannot read WebDAV resource properties: {path}");
            var entry = status == "404" ? null : new RemoteEntry(path,
                properties.Any(p => p.Name == dav + "resourcetype" && p.Element(dav + "collection") is not null),
                properties.FirstOrDefault(p => p.Name == dav + "getetag")?.Value,
                long.TryParse(properties.FirstOrDefault(p => p.Name == dav + "getcontentlength")?.Value,
                    out var length) ? length : null,
                DateTimeOffset.TryParse(properties.FirstOrDefault(p => p.Name == dav + "getlastmodified")?.Value,
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var modified) ? modified : null);
            if (!children.TryAdd(path, entry))
                throw new IOException($"Remote names collide on Windows: {path}");
        }
        if (!report && !foundSelf)
            throw new IOException("Incomplete WebDAV directory listing; synchronization was stopped.");
        return (children, supportsSync, more, document.Root.Element(dav + "sync-token")?.Value);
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
