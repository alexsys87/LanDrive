using System.Net;
using System.Text;
using LanDrive.Core.Protocols;
using LanDrive.Core.Protocols.LanMirror;
using LanDrive.Core.Protocols.WebDav;
using LanDrive.Core.Remote;

namespace LanDrive.Core.Tests;

public class HttpProtocolTests
{
    private const string MultiStatus = """
        <?xml version="1.0" encoding="utf-8"?>
        <D:multistatus xmlns:D="DAV:">
          <D:response><D:href>/dav/%D0%BF%D0%B0%D0%BF%D0%BA%D0%B0/</D:href>
            <D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>
          <D:response><D:href>http://host:8080/dav/%D0%BF%D0%B0%D0%BF%D0%BA%D0%B0/a%20b.txt</D:href>
            <D:propstat><D:prop><D:resourcetype/><D:getcontentlength>42</D:getcontentlength>
              <D:getlastmodified>Wed, 02 Jan 2019 03:04:05 GMT</D:getlastmodified></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat>
            <D:propstat><D:prop><D:quota-used-bytes/></D:prop><D:status>HTTP/1.1 404 Not Found</D:status></D:propstat></D:response>
          <D:response><D:href>/dav/%D0%BF%D0%B0%D0%BF%D0%BA%D0%B0/sub/</D:href>
            <D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>
        </D:multistatus>
        """;

    [Fact]
    public void ParsesMultiStatusWithEncodedAndAbsoluteHrefs()
    {
        using var dav = new WebDavFileSystem(new Uri("http://host:8080/dav/"), new HttpClient(), true, TimeSpan.FromSeconds(5));
        var entries = dav.ParseMultiStatus(new MemoryStream(Encoding.UTF8.GetBytes(MultiStatus)));
        Assert.Equal(3, entries.Count);
        Assert.Equal("/папка", entries[0].Path);
        Assert.Equal("/папка/a b.txt", entries[1].Path);
        var file = WebDavFileSystem.ItemOf("a b.txt", entries[1].Props);
        Assert.False(file.IsDirectory);
        Assert.Equal(42L, file.Length);
        Assert.Equal(new DateTime(2019, 1, 2, 3, 4, 5, DateTimeKind.Utc), file.LastWriteTimeUtc);
        Assert.True(WebDavFileSystem.ItemOf("sub", entries[2].Props).IsDirectory);
    }

    [Fact]
    public void RejectsDtd()
    {
        using var dav = new WebDavFileSystem(new Uri("http://host/"), new HttpClient(), true, TimeSpan.FromSeconds(5));
        const string evil = "<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/passwd\">]><D:multistatus xmlns:D=\"DAV:\">&e;</D:multistatus>";
        Assert.Throws<RemoteException>(() => dav.ParseMultiStatus(new MemoryStream(Encoding.UTF8.GetBytes(evil))));
    }

    [Fact]
    public void UrlsAreEscapedPerSegment()
    {
        using var dav = new WebDavFileSystem(new Uri("http://h/base"), new HttpClient(), true, TimeSpan.FromSeconds(5));
        Assert.Equal("http://h/base/", dav.BaseUri.ToString());
        Assert.Equal("http://h/base/a%20b/%23c%3F", dav.UriOf("/a b/#c?").AbsoluteUri);
        Assert.Equal("http://h/base/dir/", dav.UriOf("/dir", directory: true).AbsoluteUri);
    }

    [Fact]
    public void ParsesLanMirrorJson()
    {
        const string json = """[{"name":"ISO","type":"directory","mtime":"2024-05-01T10:00:00.0000000Z"},{"name":"a.txt","type":"file","size":5,"mtime":"2024-05-02T11:00:00.0000000Z"}]""";
        var items = LanMirrorHttpFileSystem.ParseListing(new MemoryStream(Encoding.UTF8.GetBytes(json)));
        Assert.Equal(2, items.Count);
        Assert.True(items[0].IsDirectory);
        Assert.Equal(5L, items[1].Length);
        Assert.Equal(new DateTime(2024, 5, 2, 11, 0, 0, DateTimeKind.Utc), items[1].LastWriteTimeUtc);
        Assert.Equal(DateTimeKind.Utc, items[1].LastWriteTimeUtc.Kind);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, RemoteError.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized, RemoteError.AuthenticationFailed)]
    [InlineData(HttpStatusCode.Forbidden, RemoteError.AccessDenied)]
    [InlineData(HttpStatusCode.ServiceUnavailable, RemoteError.ConnectionLost)]
    public void StatusCodesMapToErrors(HttpStatusCode status, RemoteError error) => Assert.Equal(error, HttpRemote.ErrorOf(status, "/x").Error);

    /// <summary>A LanMirror server with WebDAV off: OPTIONS without DAV, JSON listing, ranged GET.</summary>
    [Fact]
    public async Task LanMirrorWithoutWebDavIsReadOnlyHttp()
    {
        using var server = new FakeHttpServer(async ctx =>
        {
            var res = ctx.Response;
            res.Headers["Server"] = "LanMirror";
            string path = ctx.Request.Url!.AbsolutePath;
            if (ctx.Request.HttpMethod == "OPTIONS")
            {
                res.Headers["Allow"] = "GET, HEAD, OPTIONS";
                res.StatusCode = 200;
                return;
            }
            if (path == "/" && ctx.Request.QueryString["format"] == "json")
            {
                res.ContentType = "application/json; charset=utf-8";
                await res.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("""[{"name":"f.bin","type":"file","size":10,"mtime":"2024-01-01T00:00:00Z"}]"""));
                return;
            }
            if (path == "/f.bin")
            {
                var data = Encoding.ASCII.GetBytes("0123456789");
                string? range = ctx.Request.Headers["Range"];
                int from = range is null ? 0 : int.Parse(range["bytes=".Length..].TrimEnd('-'));
                res.StatusCode = range is null ? 200 : 206;
                await res.OutputStream.WriteAsync(data.AsMemory(from));
                return;
            }
            res.StatusCode = 404;
        });
        using var fs = new LanMirrorAutoFileSystem(server.Uri, new HttpClient(), TimeSpan.FromSeconds(5));
        await fs.ConnectAsync(CancellationToken.None);
        Assert.Equal("LanMirror HTTP", fs.TransportName);
        Assert.False(fs.Capabilities.HasFlag(RemoteCapabilities.Write));
        var items = await fs.ListAsync("/", CancellationToken.None);
        Assert.Equal("f.bin", Assert.Single(items).Name);
        Assert.Equal(10L, (await fs.GetItemAsync("/f.bin", CancellationToken.None))!.Length);
        await using var stream = await fs.OpenReadAsync("/f.bin", 4, CancellationToken.None);
        Assert.Equal("456789", await new StreamReader(stream).ReadToEndAsync());
        await Assert.ThrowsAsync<RemoteException>(() => fs.CreateDirectoryAsync("/x", CancellationToken.None));

        using var http = new HttpClient();
        var found = await LanMirrorDiscovery.IdentifyAsync(http, "127.0.0.1", server.Uri.Port, CancellationToken.None);
        Assert.NotNull(found);
        Assert.False(found!.WebDav);
    }
}

/// <summary>Minimal HTTP server on a free loopback port (HttpListener works on Linux too).</summary>
internal sealed class FakeHttpServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();

    public FakeHttpServer(Func<HttpListenerContext, Task> handler)
    {
        int port = FreePort();
        Uri = new Uri($"http://127.0.0.1:{port}/");
        _listener.Prefixes.Add(Uri.ToString());
        _listener.Start();
        _ = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch (Exception) { return; }
                _ = Task.Run(async () =>
                {
                    try { await handler(ctx); }
                    catch (Exception) { ctx.Response.StatusCode = 500; }
                    finally { ctx.Response.Close(); }
                });
            }
        });
    }

    public Uri Uri { get; }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Close();
    }
}
