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
}

// Test-only loopback server: exercises real HTTP, XML, conditional requests and dropped connections.
internal sealed class WebDavServer : IAsyncDisposable
{
    private WebApplication application = null!;
    public Uri Root { get; private set; } = null!;
    public ConcurrentDictionary<string, ServerFile> Files { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, byte> Directories { get; } = new(StringComparer.Ordinal);
    public ConcurrentQueue<string> Requests { get; } = [];
    public bool FailListing { get; set; }
    public bool FailPut { get; set; }
    public bool DropPutResponse { get; set; }
    public bool TruncateDownload { get; set; }
    public bool OmitETags { get; set; }
    public bool WeakETags { get; set; }
    public bool OmitFileResourceType { get; set; }
    public string? FailGetPath { get; set; }
    public string? FailListingPath { get; set; }
    public string? AdditionalHref { get; set; }
    public string? RequiredAuthorization { get; set; }
    public Action<string>? BeforePut { get; set; }
    public Action<string>? DuringGet { get; set; }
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
            if (method == "PROPFIND")
            {
                DuringListing?.Invoke();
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
                            ETag: OmitETags ? null : (WeakETags ? "W/" : "") + p.Value.ETag)))
                    .Prepend((Path: path, Directory: true, ETag: (string?)null));
                var document = new XDocument(new XElement(dav + "multistatus",
                    children.Select(child => new XElement(dav + "response",
                        new XElement(dav + "href", "/dav/" + string.Join('/', child.Path.Split('/')
                            .Select(Uri.EscapeDataString)).Replace("%40", "@", StringComparison.Ordinal) +
                            (child.Directory && child.Path.Length > 0 ? "/" : "")),
                        new XElement(dav + "propstat", new XElement(dav + "prop",
                            child.Directory || !OmitFileResourceType ? new XElement(dav + "resourcetype",
                                child.Directory ? new XElement(dav + "collection") : null) : null,
                            child.Directory ? null : new XElement(dav + "getcontentlength",
                                Encoding.UTF8.GetByteCount(Files[child.Path].Content)),
                            child.ETag is null ? null : new XElement(dav + "getetag", child.ETag)),
                            new XElement(dav + "status", "HTTP/1.1 200 OK"))))));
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
                Files[path] = new ServerFile(await reader.ReadToEndAsync());
                if (DropPutResponse)
                {
                    DropPutResponse = false;
                    context.Abort();
                    return;
                }
                context.Response.StatusCode = 201;
                return;
            }
            if (method == "DELETE")
                BeforeDelete?.Invoke(path);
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
                DuringGet?.Invoke(path);
                if (FailGetPath == path)
                {
                    context.Response.StatusCode = 503;
                    return;
                }
                if (!OmitETags)
                    context.Response.Headers.ETag = (WeakETags ? "W/" : "") + file.ETag;
                if (TruncateDownload)
                {
                    context.Response.ContentLength = Encoding.UTF8.GetByteCount(file.Content) + 10;
                    await context.Response.WriteAsync(file.Content[..(file.Content.Length / 2)]);
                    await context.Response.Body.FlushAsync();
                    context.Abort();
                    return;
                }
                await context.Response.WriteAsync(file.Content);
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
