using System.Collections.Concurrent;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Axes.Sync.Tests;

internal sealed record ServerFile(string Content)
{
    public string ETag { get; } = $"\"{Guid.NewGuid():N}\"";
    public DateTimeOffset? Modified { get; init; }
}
internal sealed record ServerEntry(bool IsDirectory, string? ETag, long? Length, DateTimeOffset? Modified);

// Test-only loopback server: exercises real HTTP, XML, conditional requests and dropped connections.
internal sealed class WebDavServer : IAsyncDisposable
{
    private WebApplication application = null!;
    public Uri Root { get; private set; } = null!;
    public ConcurrentDictionary<string, ServerFile> Files { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, byte> Directories { get; } = new(StringComparer.Ordinal);
    public ConcurrentQueue<string> Requests { get; } = [];
    public ConcurrentQueue<string> DownloadRanges { get; } = [];
    public bool IgnoreRanges { get; set; }
    public bool SupportsMove { get; set; } = true;
    public bool DropMoveResponse { get; set; }
    public bool RejectAbsoluteMoveDestination { get; set; }
    public bool SupportsLocks { get; set; } = true;
    public Action<string>? BeforeLock { get; set; }
    private readonly ConcurrentDictionary<string, string> locks = new();
    public bool SupportsSync { get; set; } = true;
    public bool ExpireToken { get; set; }
    public int ReportError { get; set; }
    public int ReportPageSize { get; set; } = int.MaxValue;
    public bool FailFullListing { get; set; }
    public Action<XDocument, string>? AlterReport { get; set; }
    private readonly ConcurrentDictionary<string, (string Folder, Dictionary<string, ServerEntry> Entries)> snapshots = [];
    public bool FailListing { get; set; }
    public bool FailPut { get; set; }
    public DateTimeOffset? DefaultModified { get; set; }
    public bool OmitGetModified { get; set; }
    public Action<string, string?, string?>? UploadedDate { get; set; }
    public bool DropPutResponse { get; set; }
    public bool PartialDownload { get; set; }
    public bool TruncateDownload { get; set; }
    public Func<Task>? AfterPartialDownload { get; set; }
    public bool ShortBody { get; set; }
    public bool OmitGetETag { get; set; }
    public bool OmitETags { get; set; }
    public bool WeakETags { get; set; }
    public bool OmitFileResourceType { get; set; }
    public string? FailGetPath { get; set; }
    public string? FailListingPath { get; set; }
    public string? AdditionalHref { get; set; }
    public string? RequiredAuthorization { get; set; }
    public Action<string>? BeforePut { get; set; }
    public Func<string, string, string>? TransformUpload { get; set; }
    public bool ReturnUploadDigest { get; set; }
    public bool DigestOfAnotherResource { get; set; }
    public bool WrongUploadDigest { get; set; }
    public Action<string>? DuringGet { get; set; }
    public Func<string, Task>? BeforeListing { get; set; }
    public Action? DuringListing { get; set; }
    public Action<string>? BeforeDelete { get; set; }

    public async Task StartAsync()
    {
        Directories[""] = 0;
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        application = builder.Build();
        application.Run(async context =>
        {
            var path = Uri.UnescapeDataString(context.Request.Path.Value![5..].TrimEnd('/'));
            var method = context.Request.Method;
            Requests.Enqueue(method + " " + path);
            if (RequiredAuthorization is not null &&
                context.Request.Headers.Authorization != RequiredAuthorization)
            {
                context.Response.StatusCode = 401;
                return;
            }
            if (method == "LOCK")
            {
                BeforeLock?.Invoke(path);
                var token = $"<urn:uuid:{Guid.NewGuid()}>";
                if (!SupportsLocks || context.Request.Headers["Depth"] != "infinity")
                    context.Response.StatusCode = 405;
                else if (!locks.TryAdd(path, token))
                    context.Response.StatusCode = 423;
                else
                    context.Response.Headers["Lock-Token"] = token;
                return;
            }
            if (method == "UNLOCK")
            {
                context.Response.StatusCode = locks.TryRemove(new(path, context.Request.Headers["Lock-Token"].ToString()))
                    ? 204 : 409;
                return;
            }
            if (method == "DELETE" && Directories.ContainsKey(path) &&
                (!locks.TryGetValue(path, out var held) || context.Request.Headers["If"] != $"({held})"))
            {
                context.Response.StatusCode = 423;
                return;
            }
            if (method is "PROPFIND" or "REPORT")
            {
                if (method == "PROPFIND" && context.Request.Headers["Depth"] == "0" && Files.TryGetValue(path, out var stat))
                {
                    context.Response.StatusCode = 207;
                    await context.Response.WriteAsync(new XElement(XName.Get("multistatus", "DAV:"),
                        new XElement(XName.Get("response", "DAV:"),
                            new XElement(XName.Get("href", "DAV:"), context.Request.Path.Value),
                            new XElement(XName.Get("propstat", "DAV:"),
                                new XElement(XName.Get("prop", "DAV:"), new XElement(XName.Get("resourcetype", "DAV:")),
                                    new XElement(XName.Get("getetag", "DAV:"), stat.ETag),
                                    new XElement(XName.Get("getcontentlength", "DAV:"), Encoding.UTF8.GetByteCount(stat.Content)),
                                    new XElement(XName.Get("getlastmodified", "DAV:"), stat.Modified?.UtcDateTime.ToString("R"))),
                                new XElement(XName.Get("status", "DAV:"), "HTTP/1.1 200 OK")))).ToString());
                    return;
                }
                if (BeforeListing is not null)
                    await BeforeListing(path);
                DuringListing?.Invoke();
                if (method == "PROPFIND" && context.Request.Headers["Depth"] == "1" && FailFullListing)
                {
                    context.Response.StatusCode = 507;
                    return;
                }
                if (FailListing || FailListingPath == path || !Directories.ContainsKey(path))
                {
                    context.Response.StatusCode = FailListing || FailListingPath == path ? 503 : 404;
                    return;
                }
                XNamespace dav = "DAV:";
                var prefix = path.Length == 0 ? "" : path + '/';
                var children = Directories.Keys.Where(p => p.StartsWith(prefix, StringComparison.Ordinal) &&
                    p != path && !p[prefix.Length..].Contains('/'))
                    .Select(p => (Path: p, Directory: true, ETag: (string?)null))
                    .Concat(Files.Where(p => p.Key.StartsWith(prefix, StringComparison.Ordinal) &&
                        !p.Key[prefix.Length..].Contains('/'))
                        .Select(p => (Path: p.Key, Directory: false,
                            ETag: OmitETags ? null : (WeakETags ? "W/" : "") + p.Value.ETag))).ToList();
                var requestedToken = "";
                string? nextToken = null;
                var more = false;
                var removed = Array.Empty<string>();
                if (method == "REPORT")
                {
                    if (!SupportsSync || ReportError != 0)
                    {
                        context.Response.StatusCode = ReportError == 0 ? 405 : ReportError;
                        return;
                    }
                    var query = await XDocument.LoadAsync(context.Request.Body, LoadOptions.None,
                        context.RequestAborted);
                    if (query.Root?.Name != dav + "sync-collection" ||
                        query.Root.Element(dav + "sync-level")?.Value != "1" || context.Request.Headers["Depth"] != "0")
                    {
                        context.Response.StatusCode = 400;
                        return;
                    }
                    requestedToken = query.Root.Element(dav + "sync-token")!.Value;
                    var old = new Dictionary<string, ServerEntry>(StringComparer.Ordinal);
                    if (requestedToken.Length > 0)
                    {
                        if (ExpireToken || !snapshots.TryGetValue(requestedToken, out var saved) || saved.Folder != path)
                        {
                            ExpireToken = false;
                            context.Response.StatusCode = 403;
                            context.Response.ContentType = "application/xml";
                            await context.Response.WriteAsync(new XElement(dav + "error",
                                new XElement(dav + "valid-sync-token")).ToString());
                            return;
                        }
                        old = new Dictionary<string, ServerEntry>(saved.Entries, StringComparer.Ordinal);
                    }
                    var current = children.ToDictionary(c => c.Path, c => new ServerEntry(c.Directory, c.ETag,
                        c.Directory ? null : Encoding.UTF8.GetByteCount(Files[c.Path].Content),
                        c.Directory ? null : Files[c.Path].Modified), StringComparer.Ordinal);
                    var changes = current.Keys.Union(old.Keys).Where(p =>
                        !current.TryGetValue(p, out var value) || old.GetValueOrDefault(p) != value)
                        .OrderBy(p => p, StringComparer.Ordinal).ToArray();
                    var page = changes.Take(ReportPageSize).ToArray();
                    more = changes.Length > page.Length;
                    removed = page.Where(p => !current.ContainsKey(p)).ToArray();
                    children = children.Where(c => page.Contains(c.Path, StringComparer.Ordinal)).ToList();
                    foreach (var changed in page)
                        if (current.TryGetValue(changed, out var value))
                            old[changed] = value;
                        else
                            old.Remove(changed);
                    nextToken = requestedToken.Length > 0 && changes.Length == 0 ? requestedToken :
                        "urn:test:sync:" + Guid.NewGuid().ToString("N");
                    snapshots[nextToken] = (path, old);
                }
                else
                {
                    if (context.Request.Headers["Depth"] == "0")
                        children.Clear();
                    children.Insert(0, (path, true, null));
                }
                var document = new XDocument(new XElement(dav + "multistatus",
                    children.Select(child => new XElement(dav + "response",
                        new XElement(dav + "href", "/dav/" + string.Join('/', child.Path.Split('/')
                            .Select(Uri.EscapeDataString)).Replace("%40", "@", StringComparison.Ordinal) +
                            (child.Directory && child.Path.Length > 0 ? "/" : "")),
                        new XElement(dav + "propstat", new XElement(dav + "prop",
                            child.Directory || !OmitFileResourceType ? new XElement(dav + "resourcetype",
                                child.Directory ? new XElement(dav + "collection") : null) : null,
                            child.Directory && SupportsSync ? new XElement(dav + "supported-report-set",
                                new XElement(dav + "supported-report",
                                    new XElement(dav + "report", new XElement(dav + "sync-collection")))) : null,
                            child.Directory ? null : new XElement(dav + "getcontentlength",
                                Encoding.UTF8.GetByteCount(Files[child.Path].Content)),
                            child.Directory || Files[child.Path].Modified is null ? null : new XElement(dav + "getlastmodified",
                                Files[child.Path].Modified!.Value.UtcDateTime.ToString("R")),
                            child.ETag is null ? null : new XElement(dav + "getetag", child.ETag)),
                            new XElement(dav + "status", "HTTP/1.1 200 OK"))))));
                foreach (var deleted in removed)
                    document.Root!.Add(new XElement(dav + "response", new XElement(dav + "href",
                        "/dav/" + string.Join('/', deleted.Split('/').Select(Uri.EscapeDataString))),
                        new XElement(dav + "status", "HTTP/1.1 404 Not Found")));
                if (method == "REPORT")
                {
                    if (more)
                        document.Root!.Add(new XElement(dav + "response", new XElement(dav + "href",
                            "/dav/" + (path.Length == 0 ? "" : string.Join('/', path.Split('/')
                                .Select(Uri.EscapeDataString)) + '/')),
                            new XElement(dav + "status", "HTTP/1.1 507 Insufficient Storage"),
                            new XElement(dav + "error", new XElement(dav + "number-of-matches-within-limits"))));
                    document.Root!.Add(new XElement(dav + "sync-token", nextToken));
                    AlterReport?.Invoke(document, requestedToken);
                }
                if (AdditionalHref is not null && path.Length == 0)
                    document.Root!.Add(new XElement(dav + "response",
                        new XElement(dav + "href", AdditionalHref),
                        new XElement(dav + "propstat", new XElement(dav + "prop",
                            new XElement(dav + "resourcetype")),
                            new XElement(dav + "status", "HTTP/1.1 200 OK"))));
                context.Response.StatusCode = 207;
                context.Response.ContentType = "application/xml";
                await context.Response.WriteAsync(document.ToString());
                return;
            }
            if (method == "MKCOL")
            {
                context.Response.StatusCode = Directories.TryAdd(path, 0) ? 201 : 405;
                return;
            }
            if (method == "PUT")
            {
                BeforePut?.Invoke(path);
                if (FailPut)
                {
                    context.Response.StatusCode = 503;
                    return;
                }
                var parent = path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
                if (!Directories.ContainsKey(parent) || Directories.ContainsKey(path))
                {
                    context.Response.StatusCode = 409;
                    return;
                }
                Files.TryGetValue(path, out var existing);
                if ((context.Request.Headers.IfNoneMatch == "*" && existing is not null) ||
                    (context.Request.Headers.IfMatch.Count > 0 && context.Request.Headers.IfMatch != existing?.ETag))
                {
                    context.Response.StatusCode = 412;
                    return;
                }
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                var modified = context.Request.Headers.LastModified.ToString();
                UploadedDate?.Invoke(path, modified, context.Request.Headers["X-OC-Mtime"].ToString());
                var body = await reader.ReadToEndAsync();
                Files[path] = new ServerFile(TransformUpload?.Invoke(path, body) ?? body)
                {
                    Modified = DateTimeOffset.TryParse(modified, out var date) ? date : DefaultModified
                };
                if (DropPutResponse)
                {
                    DropPutResponse = false;
                    context.Abort();
                    return;
                }
                context.Response.StatusCode = 201;
                if (!OmitETags)
                    context.Response.Headers.ETag = (WeakETags ? "W/" : "") + Files[path].ETag;
                if (Files[path].Modified is not null)
                    context.Response.Headers.LastModified = Files[path].Modified!.Value.UtcDateTime.ToString("R");
                if (ReturnUploadDigest)
                {
                    context.Response.Headers.ContentLocation = DigestOfAnotherResource ? "/receipt" : context.Request.Path.Value;
                    context.Response.Headers["Repr-Digest"] = "sha-256=:" + Convert.ToBase64String(
                        System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(
                            WrongUploadDigest ? "other bytes" : Files[path].Content))) + ":";
                }
                return;
            }
            if (method == "MOVE")
            {
                if (!SupportsMove) { context.Response.StatusCode = 405; return; }
                var destination = context.Request.Headers["Destination"].ToString();
                if (RejectAbsoluteMoveDestination && destination.StartsWith("http", StringComparison.Ordinal))
                { context.Response.StatusCode = 502; return; }
                var target = Uri.UnescapeDataString(new Uri(Root, destination).AbsolutePath[5..]);
                if (!Files.TryGetValue(path, out var source)) { context.Response.StatusCode = 404; return; }
                if (context.Request.Headers.IfMatch != source.ETag || context.Request.Headers["Overwrite"] != "F" ||
                    !Files.TryAdd(target, source)) { context.Response.StatusCode = 412; return; }
                Files.TryRemove(path, out _);
                if (DropMoveResponse) { DropMoveResponse = false; context.Abort(); return; }
                context.Response.StatusCode = 201;
                return;
            }
            if (method == "DELETE")
                BeforeDelete?.Invoke(path);
            if (method == "DELETE" && Directories.TryRemove(path, out _))
            {
                locks.TryRemove(path, out _);
                foreach (var child in Files.Keys.Where(p => p.StartsWith(path + '/', StringComparison.Ordinal)))
                    Files.TryRemove(child, out _);
                context.Response.StatusCode = 204;
                return;
            }
            if (!Files.TryGetValue(path, out var file))
            {
                context.Response.StatusCode = 404;
                return;
            }
            if (context.Request.Headers.IfMatch.Count > 0 && context.Request.Headers.IfMatch != file.ETag)
            {
                context.Response.StatusCode = 412;
                return;
            }
            if (method == "DELETE")
            {
                Files.TryRemove(path, out _);
                context.Response.StatusCode = 204;
                return;
            }
            if (method == "GET")
            {
                DownloadRanges.Enqueue(context.Request.Headers.Range.ToString());
                DuringGet?.Invoke(path);
                if (FailGetPath == path)
                {
                    context.Response.StatusCode = 503;
                    return;
                }
                if (!OmitETags && !OmitGetETag)
                    context.Response.Headers.ETag = (WeakETags ? "W/" : "") + file.ETag;
                if (!OmitGetModified && file.Modified is not null)
                    context.Response.Headers.LastModified = file.Modified.Value.UtcDateTime.ToString("R");
                if (PartialDownload)
                {
                    context.Response.StatusCode = 206;
                    context.Response.Headers.ContentRange = $"bytes 0-3/{Encoding.UTF8.GetByteCount(file.Content)}";
                    await context.Response.WriteAsync(file.Content[..4]);
                    return;
                }
                if (!IgnoreRanges && context.Request.Headers.Range.ToString() is { Length: > 0 } range)
                {
                    var bytes = Encoding.UTF8.GetBytes(file.Content);
                    var start = int.Parse(range[6..^1]);
                    context.Response.StatusCode = 206;
                    if (!ShortBody) context.Response.ContentLength = bytes.Length - start;
                    context.Response.Headers.ContentRange = $"bytes {start}-{bytes.Length - 1}/{bytes.Length}";
                    await context.Response.Body.WriteAsync(bytes.AsMemory(start, ShortBody ? 3 : bytes.Length - start));
                    return;
                }
                if (TruncateDownload)
                {
                    context.Response.ContentLength = Encoding.UTF8.GetByteCount(file.Content) + 10;
                    await context.Response.WriteAsync(file.Content[..(file.Content.Length / 2)]);
                    await context.Response.Body.FlushAsync();
                    if (AfterPartialDownload is not null) await AfterPartialDownload();
                    context.Abort();
                    return;
                }
                await context.Response.WriteAsync(ShortBody ? file.Content[..3] : file.Content);
                return;
            }
            context.Response.StatusCode = 405;
        });
        await application.StartAsync();
        Root = new Uri(application.Urls.Single() + "/dav/");
    }

    public async ValueTask DisposeAsync()
    {
        await application.StopAsync();
        await application.DisposeAsync();
    }
}
