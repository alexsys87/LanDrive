using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using LanDrive.Core.Remote;

namespace LanDrive.Core.Protocols.WebDav;

/// <summary>WebDAV client (RFC 4918) on HttpClient: PROPFIND, GET with Range, PUT, MKCOL, DELETE, MOVE.</summary>
public sealed class WebDavFileSystem : HttpRemote
{
    private static readonly XNamespace Dav = "DAV:";
    private static readonly MediaTypeHeaderValue XmlType = new("application/xml") { CharSet = "utf-8" };
    private static readonly HttpMethod Propfind = new("PROPFIND");
    private static readonly HttpMethod Mkcol = new("MKCOL");
    private static readonly HttpMethod Move = new("MOVE");

    private const string PropfindBody =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?><D:propfind xmlns:D=\"DAV:\"><D:prop>" +
        "<D:resourcetype/><D:getcontentlength/><D:getlastmodified/></D:prop></D:propfind>";

    private const string QuotaBody =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?><D:propfind xmlns:D=\"DAV:\"><D:prop>" +
        "<D:quota-available-bytes/><D:quota-used-bytes/></D:prop></D:propfind>";

    private readonly bool _readOnly;

    public WebDavFileSystem(Uri baseUri, HttpClient http, bool disposeClient, TimeSpan operationTimeout, bool readOnly = false,
        string transportName = "WebDAV")
        : base(baseUri, http, disposeClient, operationTimeout)
    {
        _readOnly = readOnly;
        TransportName = transportName;
    }

    public override string TransportName { get; }

    public override RemoteCapabilities Capabilities =>
        RemoteCapabilities.RandomAccessRead | RemoteCapabilities.SpaceInfo |
        (_readOnly ? RemoteCapabilities.None : RemoteCapabilities.Write | RemoteCapabilities.SetModifiedTime);

    public override async Task PingAsync(CancellationToken cancellationToken)
    {
        var item = await GetItemAsync(RemotePath.Root, cancellationToken).ConfigureAwait(false);
        if (item is null || !item.IsDirectory)
            throw new RemoteException(RemoteError.NotFound, "The WebDAV folder does not exist.");
    }

    public override async Task<IReadOnlyList<RemoteItem>> ListAsync(string path, CancellationToken cancellationToken)
    {
        path = RemotePath.Normalize(path);
        var entries = await PropfindAsync(path, depth: 1, PropfindBody, directory: true, cancellationToken).ConfigureAwait(false);
        var items = new List<RemoteItem>(entries.Count);
        foreach (var (entryPath, props) in entries)
        {
            if (entryPath == path) continue;
            if (RemotePath.GetParent(entryPath) != path) continue; // depth-infinity servers or odd hrefs
            items.Add(ItemOf(RemotePath.GetName(entryPath), props));
        }
        return items;
    }

    public override async Task<RemoteItem?> GetItemAsync(string path, CancellationToken cancellationToken)
    {
        path = RemotePath.Normalize(path);
        try
        {
            var entries = await PropfindAsync(path, depth: 0, PropfindBody, directory: false, cancellationToken).ConfigureAwait(false);
            foreach (var (entryPath, props) in entries)
                if (entryPath == path) return ItemOf(RemotePath.GetName(path), props);
            return entries.Count > 0 ? ItemOf(RemotePath.GetName(path), entries[0].Props) : null;
        }
        catch (RemoteException ex) when (ex.Error == RemoteError.NotFound)
        {
            return null;
        }
    }

    public override async Task UploadAsync(string path, Stream content, DateTime? lastWriteTimeUtc, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        EnsureWritable(path);
        var request = new HttpRequestMessage(HttpMethod.Put, UriOf(path))
        {
            Content = new ProgressStreamContent(content, progress),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (content.CanSeek) request.Content.Headers.ContentLength = content.Length - content.Position;
        if (lastWriteTimeUtc is { } mtime)
            request.Headers.TryAddWithoutValidation("X-OC-Mtime",
                new DateTimeOffset(DateTime.SpecifyKind(mtime, DateTimeKind.Utc)).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        // Uploads may take long: the timeout is only for the server's answer after the body has been sent.
        using var response = await SendAsync(request, path, cancellationToken).ConfigureAwait(false);
    }

    public override async Task CreateDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        EnsureWritable(path);
        // Some servers (rclone serve webdav) answer 201 to MKCOL of an existing folder instead of 405.
        if (await GetItemAsync(path, cancellationToken).ConfigureAwait(false) is not null)
            throw new RemoteException(RemoteError.AlreadyExists, $"Already exists: {path}");
        using var cts = Timeout(cancellationToken);
        try
        {
            using var response = await SendAsync(new HttpRequestMessage(Mkcol, UriOf(path, directory: true)), path, cts.Token).ConfigureAwait(false);
        }
        catch (RemoteException ex) when (ex.Error == RemoteError.NotSupported)
        {
            throw new RemoteException(RemoteError.AlreadyExists, $"Already exists: {path}", ex);
        }
    }

    public override Task DeleteFileAsync(string path, CancellationToken cancellationToken) => DeleteAsync(path, false, cancellationToken);

    public override async Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        // DELETE of a collection is recursive in WebDAV; keep the file-system meaning (only empty folders).
        if ((await ListAsync(path, cancellationToken).ConfigureAwait(false)).Count > 0)
            throw new RemoteException(RemoteError.DirectoryNotEmpty, $"The folder is not empty: {path}");
        await DeleteAsync(path, true, cancellationToken).ConfigureAwait(false);
    }

    private async Task DeleteAsync(string path, bool directory, CancellationToken cancellationToken)
    {
        EnsureWritable(path);
        using var cts = Timeout(cancellationToken);
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Delete, UriOf(path, directory)), path, cts.Token).ConfigureAwait(false);
    }

    public override async Task MoveAsync(string fromPath, string toPath, bool overwrite, CancellationToken cancellationToken)
    {
        EnsureWritable(fromPath);
        var item = await GetItemAsync(fromPath, cancellationToken).ConfigureAwait(false) ?? throw RemoteException.NotFound(fromPath);
        var request = new HttpRequestMessage(Move, UriOf(fromPath, item.IsDirectory));
        request.Headers.TryAddWithoutValidation("Destination", UriOf(toPath, item.IsDirectory).AbsoluteUri);
        request.Headers.TryAddWithoutValidation("Overwrite", overwrite ? "T" : "F");
        using var cts = Timeout(cancellationToken);
        using var response = await SendAsync(request, toPath, cts.Token).ConfigureAwait(false);
    }

    public override async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        try
        {
            var entries = await PropfindAsync(RemotePath.Root, 0, QuotaBody, true, cancellationToken).ConfigureAwait(false);
            if (entries.Count == 0) return null;
            var props = entries[0].Props;
            if (!long.TryParse(props.Element(Dav + "quota-available-bytes")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long free))
                return null;
            long.TryParse(props.Element(Dav + "quota-used-bytes")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long used);
            if (free < 0) return null;
            return new SpaceInfo(free + Math.Max(0, used), free);
        }
        catch (RemoteException ex) when (!ex.IsConnectionProblem)
        {
            return null;
        }
    }

    private void EnsureWritable(string path)
    {
        if (_readOnly) throw RemoteException.ReadOnly(path);
    }

    private async Task<List<(string Path, XElement Props)>> PropfindAsync(string path, int depth, string body, bool directory, CancellationToken ct)
    {
        var request = new HttpRequestMessage(Propfind, UriOf(path, directory))
        {
            Content = new StringContent(body, Encoding.UTF8),
        };
        request.Content.Headers.ContentType = XmlType;
        request.Headers.TryAddWithoutValidation("Depth", depth.ToString(CultureInfo.InvariantCulture));
        using var cts = Timeout(ct);
        using var response = await SendAsync(request, path, cts.Token, HttpCompletionOption.ResponseContentRead,
            HttpStatusCode.MovedPermanently, HttpStatusCode.Redirect, HttpStatusCode.TemporaryRedirect, HttpStatusCode.PermanentRedirect).ConfigureAwait(false);
        if ((int)response.StatusCode is >= 300 and < 400)
        {
            // A folder requested without the trailing slash: ask again with it.
            if (!directory) return await PropfindAsync(path, depth, body, true, ct).ConfigureAwait(false);
            throw new RemoteException(RemoteError.NotSupported, $"Unexpected redirect from the WebDAV server: {path}");
        }
        if (response.StatusCode != HttpStatusCode.MultiStatus)
            throw new RemoteException(RemoteError.NotSupported, "The server is not a WebDAV server (no 207 Multi-Status answer).");
        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        return ParseMultiStatus(stream);
    }

    /// <summary>Parses a 207 Multi-Status body: (decoded path relative to the base, merged props with status 200).</summary>
    internal List<(string Path, XElement Props)> ParseMultiStatus(Stream stream)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, Async = false };
        XDocument doc;
        try
        {
            using var reader = XmlReader.Create(stream, settings);
            doc = XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new RemoteException(RemoteError.Other, "Invalid WebDAV answer: " + ex.Message, ex);
        }
        var result = new List<(string, XElement)>();
        foreach (var response in doc.Root?.Elements(Dav + "response") ?? [])
        {
            string? href = response.Element(Dav + "href")?.Value;
            if (href is null) continue;
            string? path = PathOfHref(href);
            if (path is null) continue;
            var merged = new XElement(Dav + "prop");
            foreach (var propstat in response.Elements(Dav + "propstat"))
            {
                string status = propstat.Element(Dav + "status")?.Value ?? "";
                if (!status.Contains(" 200", StringComparison.Ordinal)) continue;
                foreach (var prop in propstat.Element(Dav + "prop")?.Elements() ?? [])
                    merged.Add(prop);
            }
            result.Add((path, merged));
        }
        return result;
    }

    internal static RemoteItem ItemOf(string name, XElement props)
    {
        bool isDir = props.Element(Dav + "resourcetype")?.Element(Dav + "collection") is not null;
        long.TryParse(props.Element(Dav + "getcontentlength")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long length);
        var modified = ParseHttpDate(props.Element(Dav + "getlastmodified")?.Value) ?? DateTime.UnixEpoch;
        return new RemoteItem(name, isDir, isDir ? 0 : Math.Max(0, length), modified);
    }

    internal static DateTime? ParseHttpDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        if (DateTimeOffset.TryParseExact(value, "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)
            || DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out dto))
            return dto.UtcDateTime;
        return null;
    }

    /// <summary>Stream content that reports how many bytes were sent.</summary>
    private sealed class ProgressStreamContent(Stream source, IProgress<long>? progress) : HttpContent
    {
        private readonly long _start = source.CanSeek ? source.Position : 0;

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            await SerializeToStreamAsync(stream, context, CancellationToken.None).ConfigureAwait(false);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            if (source.CanSeek) source.Position = _start; // resent after an authentication challenge
            var buffer = new byte[128 * 1024];
            long total = 0;
            int n;
            while ((n = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await stream.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
                total += n;
                progress?.Report(total);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            if (source.CanSeek)
            {
                length = source.Length - _start;
                return true;
            }
            length = 0;
            return false;
        }
    }
}
