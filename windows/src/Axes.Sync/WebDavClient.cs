using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Axes.Sync;

public sealed record RemoteEntry(string Path, bool IsDirectory, string? ETag,
    long? Length = null, DateTimeOffset? Modified = null);
public sealed record DownloadedFile(string Filename, string Hash, string? ETag, DateTimeOffset? Modified = null);
public sealed record UploadedFile(string? ETag, DateTimeOffset? Modified, string? Checksum = null);
public sealed record RemoteListing(Dictionary<string, RemoteEntry> Entries, Dictionary<string, string?> Tokens);

public sealed class FileTransfer(string action, string path, long? total, long start = 0)
{
    public string Action { get; } = action;
    public string Path { get; } = path;
    public long? Total { get; } = total;
    private long bytes = start;
    public long Bytes => Interlocked.Read(ref bytes);

    internal async Task CopyAsync(Stream source, Stream destination, CancellationToken cancellationToken,
        TransferPolicy? policy = null, Action<int>? copied = null)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            int count;
            long nextSpaceCheck = 0;
            while ((count = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                if (policy is not null && destination is FileStream file && Bytes >= nextSpaceCheck)
                {
                    policy.CheckFreeSpace(file.Name, count);
                    nextSpaceCheck = Bytes + (16L << 20);
                }
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                Interlocked.Add(ref bytes, count);
                copied?.Invoke(count);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}

public sealed class WebDavClient
{
    private readonly HttpClient http;
    // Explorer hydration can overlap a sync transfer on the same connection.
    private readonly ConcurrentDictionary<FileTransfer, byte> transfers = new();
    public FileTransfer? CurrentTransfer => transfers.IsEmpty ? null : transfers.Keys.FirstOrDefault();
    private long uploadedBytes;
    public long UploadedBytes => Interlocked.Read(ref uploadedBytes);

    private sealed class UploadContent(Stream source, FileTransfer transfer, Action<int> copied) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = source.Length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context,
            CancellationToken cancellationToken) =>
            transfer.CopyAsync(source, stream, cancellationToken, copied: copied);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            transfer.CopyAsync(source, stream, CancellationToken.None, copied: copied);
    }
    public Uri Root { get; }
    public string Account { get; }
    public TransferPolicy Transfers { get; set; } = TransferPolicy.Shared;

    public WebDavClient(HttpClient http, Uri root, string account = "")
    {
        this.http = http;
        Root = new Uri(root.AbsoluteUri.TrimEnd('/') + '/');
        Account = account;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        try { return await http.SendAsync(request, completion, timeout.Token); }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException($"WebDAV {request.Method} timed out waiting for a response.",
                error, HttpStatusCode.RequestTimeout);
        }
    }

    public async Task<RemoteListing> ListAsync(Regex excluded, CancellationToken cancellationToken,
        RemoteListing? previous = null, Func<string, bool>? include = null, IReadOnlyList<string>? probe = null)
    {
        XNamespace dav = "DAV:";
        var entries = new Dictionary<string, RemoteEntry>(StringComparer.OrdinalIgnoreCase);
        var tokens = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var folders = new List<string> { "" };
        var cached = previous?.Entries.Values.ToLookup(e =>
            e.Path.Contains('/') ? e.Path[..e.Path.LastIndexOf('/')] : "", StringComparer.Ordinal);
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken };
        if (probe is not null && previous is not null)
        {
            // An idle probe can only confirm an unchanged snapshot. Any difference requires a full walk
            // so that a rename between two collections cannot look like an isolated deletion.
            await Parallel.ForEachAsync(probe, options, async (path, token) =>
            {
                var page = await ListFolderAsync(path, token);
                var old = cached![path];
                if (old.Count() == page.Children.Count && old.All(e => page.Children.GetValueOrDefault(e.Path) == e))
                    lock (tokens)
                        tokens.Add(path, page.Token);
            });
            if (tokens.Count == probe.Count)
            {
                foreach (var pair in previous.Tokens)
                    tokens.TryAdd(pair.Key, pair.Value);
                return new RemoteListing(previous.Entries, tokens);
            }
            tokens.Clear();
        }
        while (folders.Count != 0)
        {
            var next = new List<string>();
            await Parallel.ForEachAsync(folders, options, async (folderPath, token) =>
            {
                var page = await ListFolderAsync(folderPath, token);
                lock (entries)
                {
                    tokens.Add(folderPath, page.Token);
                    foreach (var entry in page.Children.Values)
                    {
                        if (include is not null && !include(entry!.Path))
                            continue;
                        if (!entries.TryAdd(entry!.Path, entry))
                            throw new IOException($"Remote names collide on Windows: {entry.Path}");
                        if (entry.IsDirectory)
                            next.Add(entry.Path);
                    }
                }
            });
            folders = next;
        }
        return new RemoteListing(entries, tokens);

        async Task<(Dictionary<string, RemoteEntry?> Children, string? Token)> ListFolderAsync(
            string folderPath, CancellationToken cancellationToken)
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
            var restarted = false;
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
                using var response = await SendAsync(request, cancellationToken);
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
                        // A second expiry in this collection falls back to one full PROPFIND.
                        report = !restarted;
                        restarted = true;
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
            return (children, token);
        }
    }

    private (Dictionary<string, RemoteEntry?> Children, bool SupportsSync, bool More, string? Token) ReadListing(
        XDocument document, Uri folder, bool report, Regex? excluded, bool includeFileSelf = false)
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
            if (self && !includeFileSelf)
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
            if (excluded?.IsMatch(path) == true)
                continue;
            var expectedParent = path.Contains('/') ? path[..path.LastIndexOf('/')] + '/' : "";
            var actualParent = Uri.UnescapeDataString(Root.MakeRelativeUri(folder).ToString());
            if (!self && !expectedParent.Equals(actualParent, StringComparison.Ordinal))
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
        if (!report && !foundSelf && !includeFileSelf)
            throw new IOException("Incomplete WebDAV directory listing; synchronization was stopped.");
        return (children, supportsSync, more, document.Root.Element(dav + "sync-token")?.Value);
    }

    public async Task<DownloadedFile> DownloadAsync(string path, string filename, string? etag,
        CancellationToken cancellationToken, string action = "Downloading", long? expectedLength = null, bool resume = false)
    {
        var journal = filename + ".resume";
        var identity = JsonSerializer.Serialize(new { Url = Root.AbsoluteUri, Account, Path = path, ETag = etag, Length = expectedLength });
        var strong = etag is not null && !etag.StartsWith("W/", StringComparison.Ordinal);
        var offset = resume && strong && File.Exists(filename) && File.Exists(journal) &&
            File.ReadAllText(journal) == identity ? new FileInfo(filename).Length : 0;
        if (expectedLength is not null && offset >= expectedLength)
            offset = 0;
        if (resume)
        {
            if (offset == 0)
                File.Delete(filename);
            // The on-disk length is the checkpoint. An incomplete journal only causes a fresh download.
            File.WriteAllText(journal, identity);
        }
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(Root, string.Join('/', path.Split('/').Select(Uri.EscapeDataString))));
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        if (strong)
            request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag!));
        if (offset > 0)
            request.Headers.Range = new RangeHeaderValue(offset, null);
        using var response = await SendAsync(request, cancellationToken, HttpCompletionOption.ResponseHeadersRead);
        if (response.Content.Headers.ContentEncoding.Any(e => !e.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("A byte-range download requires an unencoded representation.");
        if (response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentRange is null)
            offset = 0; // A server can ignore Range. Replace the partial copy rather than append a full response.
        else if (offset <= 0 || response.StatusCode != HttpStatusCode.PartialContent ||
            response.Headers.ETag?.ToString() != etag || response.Content.Headers.ContentRange is not { Unit: "bytes" } range ||
            range.From != offset || range.To < range.From || range.Length is null ||
            expectedLength is not null && range.Length != expectedLength || range.To != range.Length - 1 ||
            response.Content.Headers.ContentLength is { } count && count != range.To - range.From + 1)
            throw new HttpRequestException($"Expected a complete download for {path}, got HTTP {(int)response.StatusCode}.",
                null, response.StatusCode);
        expectedLength ??= response.Content.Headers.ContentRange?.Length;
        var transfer = new FileTransfer(action, path, expectedLength ?? response.Content.Headers.ContentLength + offset, offset);
        using var disk = Transfers.ReserveDisk(filename, response.Content.Headers.ContentLength ?? Math.Max(0, (expectedLength ?? 0) - offset));
        transfers.TryAdd(transfer, 0);
        try
        {
            await using var destination = new FileStream(filename, resume ? FileMode.OpenOrCreate : FileMode.CreateNew,
                FileAccess.Write, FileShare.None);
            destination.SetLength(offset);
            destination.Position = offset;
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
            await transfer.CopyAsync(source, destination, cancellationToken, Transfers);
            if (expectedLength is not null && destination.Length != expectedLength)
            {
                // A completed but malformed response cannot extend the trusted checkpoint.
                destination.SetLength(offset);
                destination.Flush(true);
                throw new IOException($"Download length differs from the DAV listing for {path}.");
            }
            destination.Flush(true);
        }
        finally { transfers.TryRemove(transfer, out _); }
        if (resume)
            File.Delete(journal);
        var modified = response.Content.Headers.LastModified;
        if (modified is not null)
            File.SetLastWriteTimeUtc(filename, modified.Value.UtcDateTime);
        await using var downloaded = File.OpenRead(filename);
        return new DownloadedFile(filename,
            Convert.ToHexString(await SHA256.HashDataAsync(downloaded, cancellationToken)),
            response.Headers.ETag?.ToString() ?? request.Headers.IfMatch.SingleOrDefault()?.ToString(), modified);
    }

    public async Task<(string Hash, string? ETag, DateTimeOffset? Modified)> HashAsync(string path, string? etag,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(Root, string.Join('/', path.Split('/').Select(Uri.EscapeDataString))));
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        if (etag is not null && !etag.StartsWith("W/", StringComparison.Ordinal))
            request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await SendAsync(request, cancellationToken, HttpCompletionOption.ResponseHeadersRead);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentRange is not null)
            throw new HttpRequestException($"Verification read for {path} failed: HTTP {(int)response.StatusCode}.",
                null, response.StatusCode);
        var transfer = new FileTransfer("Verifying upload", path, response.Content.Headers.ContentLength);
        transfers.TryAdd(transfer, 0);
        try
        {
            // Hash the response as it arrives; verification does not need another full-size disk copy.
            using var hash = SHA256.Create();
            await using var sink = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
            await transfer.CopyAsync(source, sink, cancellationToken);
            await sink.FlushFinalBlockAsync(cancellationToken);
            return (Convert.ToHexString(hash.Hash!), response.Headers.ETag?.ToString() ??
                request.Headers.IfMatch.SingleOrDefault()?.ToString(), response.Content.Headers.LastModified);
        }
        finally { transfers.TryRemove(transfer, out _); }
    }

    public async Task CreateDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        var folder = new Uri(Root, string.Join('/', path.Split('/').Select(Uri.EscapeDataString)) + '/');
        using var request = new HttpRequestMessage(new HttpMethod("MKCOL"), folder);
        using var response = await SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task DeleteEmptyDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        // DELETE is recursive. Hold an exclusive subtree lock from the unfiltered listing through DELETE.
        var folder = new Uri(Root, string.Join('/', path.Split('/').Select(Uri.EscapeDataString)) + '/');
        using var acquire = new HttpRequestMessage(new HttpMethod("LOCK"), folder);
        acquire.Headers.Add("Depth", "infinity");
        acquire.Headers.Add("Timeout", "Second-60");
        acquire.Content = new StringContent("""
            <d:lockinfo xmlns:d="DAV:"><d:lockscope><d:exclusive/></d:lockscope>
            <d:locktype><d:write/></d:locktype></d:lockinfo>
            """, Encoding.UTF8, "application/xml");
        using var locked = await SendAsync(acquire, cancellationToken);
        if (locked.StatusCode != HttpStatusCode.OK || !locked.Headers.TryGetValues("Lock-Token", out var values) ||
            values.SingleOrDefault() is not { } token || !token.StartsWith('<') || !token.EndsWith('>'))
            throw new IOException($"Cannot safely delete {path}: exclusive WebDAV LOCK failed (HTTP {(int)locked.StatusCode}).");
        var deleted = false;
        try
        {
            using var check = new HttpRequestMessage(new HttpMethod("PROPFIND"), folder);
            check.Headers.Add("Depth", "1");
            check.Content = new StringContent("""
                <d:propfind xmlns:d="DAV:"><d:prop><d:resourcetype/></d:prop></d:propfind>
                """, Encoding.UTF8, "application/xml");
            using var listing = await SendAsync(check, cancellationToken);
            listing.EnsureSuccessStatusCode();
            var document = XDocument.Parse(await listing.Content.ReadAsStringAsync(cancellationToken));
            if (ReadListing(document, folder, false, null).Children.Count != 0)
                throw new IOException($"Remote directory is no longer empty: {path}");
            using var request = new HttpRequestMessage(HttpMethod.Delete, folder);
            request.Headers.Add("If", $"({token})");
            using var response = await SendAsync(request, cancellationToken);
            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NoContent))
                throw new HttpRequestException($"WebDAV directory deletion failed: HTTP {(int)response.StatusCode}.",
                    null, response.StatusCode);
            deleted = true;
        }
        finally
        {
            // Successful DELETE removes the lock. Otherwise release it even when the pass was cancelled.
            if (!deleted)
            {
                using var release = new HttpRequestMessage(new HttpMethod("UNLOCK"), folder);
                release.Headers.Add("Lock-Token", token);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { using var response = await SendAsync(release, timeout.Token); }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
            }
        }
    }

    public async Task<UploadedFile> UploadAsync(string path, Stream source, string? etag, bool exists,
        CancellationToken cancellationToken, DateTimeOffset? modified = null)
    {
        if (exists && (etag is null || etag.StartsWith("W/", StringComparison.Ordinal)))
            throw new IOException("A strong ETag is required to safely overwrite a remote file.");
        var segments = path.Split('/');
        using var request = new HttpRequestMessage(HttpMethod.Put,
            new Uri(Root, string.Join('/', segments.Select(Uri.EscapeDataString))));
        request.Headers.TryAddWithoutValidation("Want-Repr-Digest", "sha-256=10");
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        // Let servers reject oversized requests before the client starts writing a multi-gigabyte body.
        request.Headers.ExpectContinue = source.Length >= (1L << 30);
        if (exists)
            request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag!));
        else
            request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        var transfer = new FileTransfer("Uploading", path, source.Length);
        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stalled.CancelAfter(TimeSpan.FromMinutes(5));
        request.Content = new UploadContent(source, transfer, count =>
        {
            Interlocked.Add(ref uploadedBytes, count);
            stalled.CancelAfter(TimeSpan.FromMinutes(5));
        });
        if (modified is not null)
            request.Content.Headers.LastModified = modified.Value;
        transfers.TryAdd(transfer, 0);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stalled.Token);
            if (!response.IsSuccessStatusCode)
            {
                using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(stalled.Token));
                var text = new char[1024];
                var count = await reader.ReadAsync(text.AsMemory(), stalled.Token);
                throw new HttpRequestException($"Upload rejected: HTTP {(int)response.StatusCode} " +
                    $"({response.ReasonPhrase}). " +
                    new string(text, 0, count).Trim(), null, response.StatusCode);
            }
            string? checksum = null;
            // A receipt's digest is not the stored file's digest. Require an explicit matching Content-Location.
            if (response.Content.Headers.ContentLocation is { } location && new Uri(request.RequestUri!, location) == request.RequestUri &&
                response.Content.Headers.ContentEncoding.All(e => e.Equals("identity", StringComparison.OrdinalIgnoreCase)) &&
                response.Headers.TryGetValues("Repr-Digest", out var values))
            {
                var match = Regex.Match(string.Join(',', values).Trim(), @"^sha-256=:([A-Za-z0-9+/]{43}=):$");
                if (match.Success)
                    checksum = Convert.ToHexString(Convert.FromBase64String(match.Groups[1].Value));
            }
            return new UploadedFile(response.Headers.ETag?.ToString(), response.Content.Headers.LastModified, checksum);
        }
        catch (OperationCanceledException error) when (stalled.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("Upload stopped after five minutes without progress.", error,
                HttpStatusCode.RequestTimeout);
        }
        finally { transfers.TryRemove(transfer, out _); }
    }

    public async Task<RemoteEntry?> StatAsync(string path, CancellationToken cancellationToken)
    {
        var uri = new Uri(Root, string.Join('/', path.Split('/').Select(Uri.EscapeDataString)));
        using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), uri);
        request.Headers.Add("Depth", "0");
        request.Content = new StringContent("""
            <d:propfind xmlns:d="DAV:"><d:prop><d:resourcetype/><d:getetag/>
            <d:getcontentlength/><d:getlastmodified/></d:prop></d:propfind>
            """, Encoding.UTF8, "application/xml");
        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        return ReadListing(XDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken)),
            uri, false, null, true).Children.GetValueOrDefault(path);
    }

    public async Task MoveAsync(string source, string destination, string etag, CancellationToken cancellationToken)
    {
        if (etag.StartsWith("W/", StringComparison.Ordinal))
            throw new IOException("A strong ETag is required to safely rename a remote file.");
        var target = new Uri(Root, string.Join('/', destination.Split('/').Select(Uri.EscapeDataString)));
        // Some reverse proxies reject their public origin in Destination; the relative form stays on this server.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(new HttpMethod("MOVE"),
                new Uri(Root, string.Join('/', source.Split('/').Select(Uri.EscapeDataString))));
            request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
            request.Headers.Add("Destination", attempt == 0 ? target.AbsoluteUri : target.PathAndQuery);
            request.Headers.Add("Overwrite", "F");
            using var response = await SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.BadGateway && attempt == 0)
                continue;
            response.EnsureSuccessStatusCode();
            return;
        }
    }

    public async Task DeleteAsync(string path, string? etag, CancellationToken cancellationToken)
    {
        if (etag is null || etag.StartsWith("W/", StringComparison.Ordinal))
            throw new IOException("A strong ETag is required to safely delete a remote file.");
        using var request = new HttpRequestMessage(HttpMethod.Delete,
            new Uri(Root, string.Join('/', path.Split('/').Select(Uri.EscapeDataString))));
        request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NoContent or HttpStatusCode.NotFound))
            throw new HttpRequestException($"WebDAV deletion failed: HTTP {(int)response.StatusCode}.",
                null, response.StatusCode);
    }
}
