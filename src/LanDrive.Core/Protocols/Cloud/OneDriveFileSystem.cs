using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LanDrive.Core.Remote;

namespace LanDrive.Core.Protocols.Cloud;

/// <summary>
/// OneDrive through Microsoft Graph (personal, work and school accounts): items addressed by path
/// ("/me/drive/root:/a/b:"), downloads from the pre-authenticated link with Range, large files in upload sessions.
/// </summary>
public sealed class OneDriveFileSystem : CloudFileSystem
{
    public const string ApiHost = "graph.microsoft.com";
    private const string Graph = "https://graph.microsoft.com/v1.0";
    private const string Select = "name,size,folder,file,lastModifiedDateTime,fileSystemInfo";

    public OneDriveFileSystem(OAuthSession session, HttpClient http, string? rootPath) : base(session, http, rootPath) { }

    /// <summary>Simple upload limit and session chunk size (a multiple of 320 KiB, as Graph requires).</summary>
    internal int ChunkSize { get; set; } = 32 * 320 * 1024;

    public override string TransportName => "OneDrive";

    public override RemoteCapabilities Capabilities =>
        RemoteCapabilities.Write | RemoteCapabilities.RandomAccessRead | RemoteCapabilities.SetModifiedTime | RemoteCapabilities.SpaceInfo;

    /// <summary>"/me/drive/root" or "/me/drive/root:/a/b:" with every segment escaped.</summary>
    internal string ItemUrl(string path)
    {
        string full = Full(path);
        if (full == RemotePath.Root) return Graph + "/me/drive/root";
        return Graph + "/me/drive/root:" + string.Join('/', full.Split('/').Select(Uri.EscapeDataString)) + ":";
    }

    private string ChildrenUrl(string path)
    {
        string item = ItemUrl(path);
        return item + "/children?$top=1000&$select=" + Select;
    }

    public override async Task ConnectAsync(CancellationToken cancellationToken)
    {
        using var response = await GetAsync(Graph + "/me/drive?$select=id,owner,quota", "/", cancellationToken).ConfigureAwait(false);
        var drive = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        AccountName = drive?["owner"]?["user"]?["email"]?.GetValue<string>() ?? drive?["owner"]?["user"]?["displayName"]?.GetValue<string>();
        if (RootPath.Length > 0)
        {
            var root = await GetItemAsync(RemotePath.Root, cancellationToken).ConfigureAwait(false);
            if (root is null || !root.IsDirectory) throw new RemoteException(RemoteError.NotFound, $"Not a folder in OneDrive: {RootPath}");
        }
    }

    public override async Task PingAsync(CancellationToken cancellationToken)
    {
        using var response = await GetAsync(Graph + "/me/drive?$select=id", "/", cancellationToken).ConfigureAwait(false);
    }

    private Task<HttpResponseMessage> GetAsync(string url, string path, CancellationToken ct) =>
        SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), path, ct);

    private Task<HttpResponseMessage> JsonAsync(HttpMethod method, string url, object body, string path, CancellationToken ct) =>
        SendAsync(() => new HttpRequestMessage(method, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        }, path, ct);

    public override async Task<IReadOnlyList<RemoteItem>> ListAsync(string path, CancellationToken cancellationToken)
    {
        var items = new List<RemoteItem>();
        string? url = ChildrenUrl(path);
        while (url is not null)
        {
            using var response = await GetAsync(url, path, cancellationToken).ConfigureAwait(false);
            var page = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false))!;
            foreach (var entry in page["value"]!.AsArray())
                if (ItemOf(entry!) is { } item) items.Add(item);
            url = page["@odata.nextLink"]?.GetValue<string>();
        }
        return items;
    }

    internal static RemoteItem? ItemOf(JsonNode node)
    {
        string name = node["name"]?.GetValue<string>() ?? "";
        var modified = ParseTime(node["fileSystemInfo"]?["lastModifiedDateTime"]?.GetValue<string>())
            ?? ParseTime(node["lastModifiedDateTime"]?.GetValue<string>()) ?? DateTime.UnixEpoch;
        if (node["folder"] is not null) return RemoteItem.Directory(name, modified);
        if (node["file"] is null) return null; // OneNote notebooks and other packages
        return new RemoteItem(name, false, node["size"]?.GetValue<long>() ?? 0, modified);
    }

    private static DateTime? ParseTime(string? value) =>
        value is not null && DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)
            ? t : null;

    public override async Task<RemoteItem?> GetItemAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await GetAsync(ItemUrl(path) + "?$select=" + Select, path, cancellationToken).ConfigureAwait(false);
            var node = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false))!;
            var item = ItemOf(node);
            return item is null ? null : RemotePath.IsRoot(path) ? item with { Name = "" } : item;
        }
        catch (RemoteException ex) when (ex.Error == RemoteError.NotFound)
        {
            return null;
        }
    }

    public override async Task<Stream> OpenReadAsync(string path, long offset, CancellationToken cancellationToken)
    {
        // /content answers 302 with a short-lived pre-authenticated URL; the bytes come from there without the token.
        Uri location;
        using (var redirect = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, ItemUrl(path) + "/content"), path, cancellationToken,
                   HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
        {
            if (redirect.Headers.Location is null)
            {
                // Some deployments stream the content directly.
                throw new RemoteException(RemoteError.Other, $"OneDrive did not return a download link: {path}");
            }
            location = redirect.Headers.Location;
        }
        var response = await SendAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, location);
            if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
            return request;
        }, path, cancellationToken, HttpCompletionOption.ResponseHeadersRead, authorize: false).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            response.Dispose();
            return Stream.Null;
        }
        var body = new BodyStream(response, await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false));
        if (offset > 0 && response.StatusCode != HttpStatusCode.PartialContent) await body.SkipAsync(offset, cancellationToken).ConfigureAwait(false);
        return body;
    }

    public override async Task UploadAsync(string path, Stream content, DateTime? lastWriteTimeUtc, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        string? mtime = lastWriteTimeUtc is { } t
            ? DateTime.SpecifyKind(t, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) : null;
        var buffer = new byte[ChunkSize];
        int n = await FillAsync(content, buffer, ChunkSize, cancellationToken).ConfigureAwait(false);
        if (n < ChunkSize)
        {
            using (var put = await SendAsync(() => new HttpRequestMessage(HttpMethod.Put,
                       ItemUrl(path) + "/content?@microsoft.graph.conflictBehavior=replace") { Content = Octets(buffer, n) }, path, cancellationToken).ConfigureAwait(false))
            {
            }
            progress?.Report(n);
            if (mtime is not null)
            {
                using var patch = await JsonAsync(HttpMethod.Patch, ItemUrl(path), new { fileSystemInfo = new { lastModifiedDateTime = mtime } }, path,
                    cancellationToken).ConfigureAwait(false);
            }
            return;
        }

        // Upload session: the total size must be known; take it from the stream or spool to a temporary file.
        Stream source = content;
        string? spool = null;
        long total;
        if (content.CanSeek)
        {
            total = n + (content.Length - content.Position);
        }
        else
        {
            spool = Path.GetTempFileName();
            source = new FileStream(spool, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
            await content.CopyToAsync(source, cancellationToken).ConfigureAwait(false);
            total = n + source.Length;
            source.Position = 0;
        }
        try
        {
            var item = new Dictionary<string, object> { ["@microsoft.graph.conflictBehavior"] = "replace" };
            if (mtime is not null) item["fileSystemInfo"] = new { lastModifiedDateTime = mtime };
            string uploadUrl;
            using (var create = await JsonAsync(HttpMethod.Post, ItemUrl(path) + "/createUploadSession", new { item }, path, cancellationToken)
                       .ConfigureAwait(false))
            {
                uploadUrl = JsonNode.Parse(await create.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false))!["uploadUrl"]!.GetValue<string>();
            }
            long offset = 0;
            while (n > 0)
            {
                long from = offset;
                int count = n;
                using (var put = await SendAsync(() =>
                       {
                           var request = new HttpRequestMessage(HttpMethod.Put, uploadUrl) { Content = Octets(buffer, count) };
                           request.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, from + count - 1, total);
                           return request;
                       }, path, cancellationToken, authorize: false).ConfigureAwait(false))
                {
                }
                offset += n;
                progress?.Report(offset);
                n = offset < total ? await FillAsync(source, buffer, (int)Math.Min(ChunkSize, total - offset), cancellationToken).ConfigureAwait(false) : 0;
            }
            if (offset != total) throw new RemoteException(RemoteError.Other, $"The file changed while it was uploaded: {path}");
        }
        finally
        {
            if (spool is not null) await source.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static ByteArrayContent Octets(byte[] data, int count)
    {
        var content = new ByteArrayContent(data, 0, count);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return content;
    }

    public override async Task CreateDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        string parent = RemotePath.GetParent(path);
        string url = ItemUrl(parent) + "/children";
        var body = new Dictionary<string, object>
        {
            ["name"] = RemotePath.GetName(path),
            ["folder"] = new Dictionary<string, object>(),
            ["@microsoft.graph.conflictBehavior"] = "fail",
        };
        using var response = await JsonAsync(HttpMethod.Post, url, body, path, cancellationToken).ConfigureAwait(false);
    }

    public override async Task DeleteFileAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Delete, ItemUrl(path)), path, cancellationToken).ConfigureAwait(false);
    }

    public override async Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        if ((await ListAsync(path, cancellationToken).ConfigureAwait(false)).Count > 0)
            throw new RemoteException(RemoteError.DirectoryNotEmpty, $"The folder is not empty: {path}");
        await DeleteFileAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public override async Task MoveAsync(string fromPath, string toPath, bool overwrite, CancellationToken cancellationToken)
    {
        bool sameName = string.Equals(Full(fromPath), Full(toPath), StringComparison.OrdinalIgnoreCase);
        if (!sameName && await GetItemAsync(toPath, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            if (!overwrite) throw new RemoteException(RemoteError.AlreadyExists, $"Already exists: {toPath}");
            if (existing.IsDirectory) throw new RemoteException(RemoteError.AccessDenied, $"Cannot replace a folder: {toPath}");
            await DeleteFileAsync(toPath, cancellationToken).ConfigureAwait(false);
        }
        string parentId;
        using (var parent = await GetAsync(ItemUrl(RemotePath.GetParent(toPath)) + "?$select=id", toPath, cancellationToken).ConfigureAwait(false))
        {
            parentId = JsonNode.Parse(await parent.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false))!["id"]!.GetValue<string>();
        }
        var body = new { parentReference = new { id = parentId }, name = RemotePath.GetName(toPath) };
        using var response = await JsonAsync(HttpMethod.Patch, ItemUrl(fromPath), body, fromPath, cancellationToken).ConfigureAwait(false);
    }

    public override async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        using var response = await GetAsync(Graph + "/me/drive?$select=quota", "/", cancellationToken).ConfigureAwait(false);
        var quota = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false))?["quota"];
        long total = quota?["total"]?.GetValue<long>() ?? 0;
        long remaining = quota?["remaining"]?.GetValue<long>() ?? 0;
        return total <= 0 ? null : new SpaceInfo(total, Math.Max(0, remaining));
    }

    protected override async Task<RemoteException> MapErrorAsync(HttpResponseMessage response, string path, CancellationToken ct)
    {
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        string code = "", message = "";
        try
        {
            var error = JsonNode.Parse(body)?["error"];
            code = error?["code"]?.GetValue<string>() ?? "";
            message = error?["message"]?.GetValue<string>() ?? "";
        }
        catch (JsonException) { }
        return code switch
        {
            "itemNotFound" => RemoteException.NotFound(path),
            "nameAlreadyExists" => new RemoteException(RemoteError.AlreadyExists, $"Already exists: {path}"),
            "accessDenied" => new RemoteException(RemoteError.AccessDenied, $"Access denied: {path}"),
            "quotaLimitReached" or "insufficientStorage" => new RemoteException(RemoteError.Other, "Not enough space in OneDrive."),
            "resourceModified" or "notAllowed" or "invalidRequest" when response.StatusCode == HttpStatusCode.Conflict =>
                new RemoteException(RemoteError.AlreadyExists, $"Conflict: {path} ({message})"),
            _ => StatusError(response.StatusCode, path, string.IsNullOrEmpty(message) ? code : message),
        };
    }
}
