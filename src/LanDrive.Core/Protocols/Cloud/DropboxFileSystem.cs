using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LanDrive.Core.Remote;

namespace LanDrive.Core.Protocols.Cloud;

/// <summary>Dropbox API v2: paths are case-insensitive like Windows; reads with Range, large files in upload sessions.</summary>
public sealed class DropboxFileSystem : CloudFileSystem
{
    public const string ApiHost = "api.dropboxapi.com";
    private const string Api = "https://api.dropboxapi.com/2/";
    private const string Content = "https://content.dropboxapi.com/2/";

    public DropboxFileSystem(OAuthSession session, HttpClient http, string? rootPath) : base(session, http, rootPath) { }

    /// <summary>Upload chunk size (also the limit of a single-request upload).</summary>
    internal int ChunkSize { get; set; } = 8 * 1024 * 1024;

    public override string TransportName => "Dropbox";

    public override RemoteCapabilities Capabilities =>
        RemoteCapabilities.Write | RemoteCapabilities.RandomAccessRead | RemoteCapabilities.SetModifiedTime | RemoteCapabilities.SpaceInfo;

    /// <summary>Dropbox API path: "" for the root, otherwise "/a/b".</summary>
    private string ApiPath(string path)
    {
        string full = Full(path);
        return full == RemotePath.Root ? "" : full;
    }

    /// <summary>JSON for the Dropbox-API-Arg header: System.Text.Json escapes every non-ASCII character as \uXXXX.</summary>
    internal static string Arg(object value) => JsonSerializer.Serialize(value);

    public override async Task ConnectAsync(CancellationToken cancellationToken)
    {
        using var response = await RpcAsync("users/get_current_account", null, "/", cancellationToken).ConfigureAwait(false);
        var account = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        AccountName = account?["email"]?.GetValue<string>() ?? account?["name"]?["display_name"]?.GetValue<string>();
        if (RootPath.Length > 0)
        {
            var root = await GetItemAsync(RemotePath.Root, cancellationToken).ConfigureAwait(false);
            if (root is null || !root.IsDirectory) throw new RemoteException(RemoteError.NotFound, $"Not a folder in Dropbox: {RootPath}");
        }
    }

    public override async Task PingAsync(CancellationToken cancellationToken)
    {
        using var response = await RpcAsync("users/get_current_account", null, "/", cancellationToken).ConfigureAwait(false);
    }

    private Task<HttpResponseMessage> RpcAsync(string endpoint, object? body, string path, CancellationToken ct) =>
        SendAsync(() => new HttpRequestMessage(HttpMethod.Post, Api + endpoint)
        {
            Content = new StringContent(body is null ? "null" : JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        }, path, ct);

    public override async Task<IReadOnlyList<RemoteItem>> ListAsync(string path, CancellationToken cancellationToken)
    {
        var items = new List<RemoteItem>();
        using (var first = await RpcAsync("files/list_folder", new { path = ApiPath(path), limit = 2000, include_non_downloadable_files = false }, path,
            cancellationToken).ConfigureAwait(false))
        {
            string? cursor = await ReadPageAsync(first, items, cancellationToken).ConfigureAwait(false);
            while (cursor is not null)
            {
                using var next = await RpcAsync("files/list_folder/continue", new { cursor }, path, cancellationToken).ConfigureAwait(false);
                cursor = await ReadPageAsync(next, items, cancellationToken).ConfigureAwait(false);
            }
        }
        return items;
    }

    private static async Task<string?> ReadPageAsync(HttpResponseMessage response, List<RemoteItem> items, CancellationToken ct)
    {
        var page = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false))!;
        foreach (var entry in page["entries"]!.AsArray())
            if (ItemOf(entry!) is { } item) items.Add(item);
        return page["has_more"]?.GetValue<bool>() == true ? page["cursor"]!.GetValue<string>() : null;
    }

    internal static RemoteItem? ItemOf(JsonNode entry)
    {
        string tag = entry[".tag"]?.GetValue<string>() ?? "";
        string name = entry["name"]?.GetValue<string>() ?? "";
        if (tag == "folder") return RemoteItem.Directory(name);
        if (tag != "file") return null; // "deleted"
        long size = entry["size"]?.GetValue<long>() ?? 0;
        var modified = ParseTime(entry["client_modified"]?.GetValue<string>()) ?? ParseTime(entry["server_modified"]?.GetValue<string>()) ?? DateTime.UnixEpoch;
        return new RemoteItem(name, false, size, modified);
    }

    private static DateTime? ParseTime(string? value) =>
        value is not null && DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)
            ? t : null;

    public override async Task<RemoteItem?> GetItemAsync(string path, CancellationToken cancellationToken)
    {
        string apiPath = ApiPath(path);
        if (apiPath.Length == 0) return RemoteItem.Directory("");
        try
        {
            using var response = await RpcAsync("files/get_metadata", new { path = apiPath }, path, cancellationToken).ConfigureAwait(false);
            var node = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false))!;
            return ItemOf(node);
        }
        catch (RemoteException ex) when (ex.Error == RemoteError.NotFound)
        {
            return null;
        }
    }

    public override async Task<Stream> OpenReadAsync(string path, long offset, CancellationToken cancellationToken)
    {
        string arg = Arg(new { path = ApiPath(path) });
        var response = await SendAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, Content + "files/download");
            request.Headers.TryAddWithoutValidation("Dropbox-API-Arg", arg);
            if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
            return request;
        }, path, cancellationToken, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        var body = new BodyStream(response, await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false));
        if (offset > 0 && response.StatusCode != HttpStatusCode.PartialContent) await body.SkipAsync(offset, cancellationToken).ConfigureAwait(false);
        return body;
    }

    public override async Task UploadAsync(string path, Stream content, DateTime? lastWriteTimeUtc, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        var commit = new Dictionary<string, object>
        {
            ["path"] = ApiPath(path),
            ["mode"] = "overwrite",
            ["autorename"] = false,
            ["mute"] = true,
            ["strict_conflict"] = false,
        };
        if (lastWriteTimeUtc is { } mtime)
            commit["client_modified"] = DateTime.SpecifyKind(mtime, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

        var buffer = new byte[ChunkSize];
        int n = await FillAsync(content, buffer, ChunkSize, cancellationToken).ConfigureAwait(false);
        if (n < ChunkSize)
        {
            using var single = await ContentAsync("files/upload", Arg(commit), buffer, n, path, cancellationToken).ConfigureAwait(false);
            progress?.Report(n);
            return;
        }

        // Upload session: start with the first chunk, append the rest, finish with the commit.
        string sessionId;
        using (var start = await ContentAsync("files/upload_session/start", Arg(new { close = false }), buffer, n, path, cancellationToken).ConfigureAwait(false))
        {
            sessionId = JsonNode.Parse(await start.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false))!["session_id"]!.GetValue<string>();
        }
        long offset = n;
        progress?.Report(offset);
        while ((n = await FillAsync(content, buffer, ChunkSize, cancellationToken).ConfigureAwait(false)) > 0)
        {
            using var append = await ContentAsync("files/upload_session/append_v2",
                Arg(new { cursor = new { session_id = sessionId, offset }, close = false }), buffer, n, path, cancellationToken).ConfigureAwait(false);
            offset += n;
            progress?.Report(offset);
        }
        using var finish = await ContentAsync("files/upload_session/finish",
            Arg(new { cursor = new { session_id = sessionId, offset }, commit }), buffer, 0, path, cancellationToken).ConfigureAwait(false);
    }

    private Task<HttpResponseMessage> ContentAsync(string endpoint, string arg, byte[] data, int count, string path, CancellationToken ct) =>
        SendAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, Content + endpoint)
            {
                Content = new ByteArrayContent(data, 0, count),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            request.Headers.TryAddWithoutValidation("Dropbox-API-Arg", arg);
            return request;
        }, path, ct);

    public override async Task CreateDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await RpcAsync("files/create_folder_v2", new { path = ApiPath(path), autorename = false }, path, cancellationToken)
            .ConfigureAwait(false);
    }

    public override async Task DeleteFileAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await RpcAsync("files/delete_v2", new { path = ApiPath(path) }, path, cancellationToken).ConfigureAwait(false);
    }

    public override async Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        // delete_v2 removes a folder with everything in it; keep the file-system meaning.
        if ((await ListAsync(path, cancellationToken).ConfigureAwait(false)).Count > 0)
            throw new RemoteException(RemoteError.DirectoryNotEmpty, $"The folder is not empty: {path}");
        await DeleteFileAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public override async Task MoveAsync(string fromPath, string toPath, bool overwrite, CancellationToken cancellationToken)
    {
        string from = ApiPath(fromPath), to = ApiPath(toPath);
        bool sameName = string.Equals(from, to, StringComparison.OrdinalIgnoreCase);
        if (!sameName && await GetItemAsync(toPath, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            if (!overwrite) throw new RemoteException(RemoteError.AlreadyExists, $"Already exists: {toPath}");
            if (existing.IsDirectory) throw new RemoteException(RemoteError.AccessDenied, $"Cannot replace a folder: {toPath}");
            await DeleteFileAsync(toPath, cancellationToken).ConfigureAwait(false);
        }
        using var response = await RpcAsync("files/move_v2", new { from_path = from, to_path = to, autorename = false }, fromPath, cancellationToken)
            .ConfigureAwait(false);
    }

    public override async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        using var response = await RpcAsync("users/get_space_usage", null, "/", cancellationToken).ConfigureAwait(false);
        var node = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false))!;
        long used = node["used"]?.GetValue<long>() ?? 0;
        long allocated = node["allocation"]?["allocated"]?.GetValue<long>() ?? 0;
        return allocated <= 0 ? null : new SpaceInfo(allocated, Math.Max(0, allocated - used));
    }

    protected override async Task<RemoteException> MapErrorAsync(HttpResponseMessage response, string path, CancellationToken ct)
    {
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        string summary = "";
        try { summary = JsonNode.Parse(body)?["error_summary"]?.GetValue<string>() ?? ""; }
        catch (JsonException) { summary = body.Length > 200 ? body[..200] : body; }

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            // error_summary looks like "path/not_found/..", "path/conflict/folder/..", "to/conflict/..".
            if (summary.Contains("not_found", StringComparison.Ordinal)) return RemoteException.NotFound(path);
            if (summary.Contains("conflict", StringComparison.Ordinal)) return new RemoteException(RemoteError.AlreadyExists, $"Already exists: {path}");
            if (summary.Contains("insufficient_space", StringComparison.Ordinal)) return new RemoteException(RemoteError.Other, "Not enough space in Dropbox.");
            if (summary.Contains("no_write_permission", StringComparison.Ordinal) || summary.Contains("disallowed_name", StringComparison.Ordinal))
                return new RemoteException(RemoteError.AccessDenied, $"Dropbox refused: {path} ({summary})");
            return new RemoteException(RemoteError.Other, $"Dropbox: {summary}");
        }
        return StatusError(response.StatusCode, path, summary);
    }
}
