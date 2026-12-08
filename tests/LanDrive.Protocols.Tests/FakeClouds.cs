using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LanDrive.Protocols.Tests;

/// <summary>Case-insensitive in-memory tree shared by the fake cloud APIs.</summary>
internal sealed class FakeCloudStore
{
    private readonly object _lock = new();
    // key: lower-case path; value: display path, data (null = folder), modified time
    private readonly Dictionary<string, (string Path, byte[]? Data, DateTime Modified)> _items = new(StringComparer.Ordinal) { ["/"] = ("/", null, DateTime.UtcNow) };

    private static string Key(string path) => path.Length == 0 ? "/" : path.ToLowerInvariant();
    private static string Parent(string path) { int i = path.LastIndexOf('/'); return i <= 0 ? "/" : path[..i]; }
    public static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];

    public (string Path, byte[]? Data, DateTime Modified)? Get(string path)
    {
        lock (_lock) return _items.TryGetValue(Key(path), out var v) ? v : null;
    }

    public List<(string Path, byte[]? Data, DateTime Modified)> Children(string path)
    {
        lock (_lock)
        {
            string k = Key(path);
            return [.. _items.Where(p => p.Key != "/" && Parent(p.Key) == k).Select(p => p.Value).OrderBy(v => v.Path, StringComparer.Ordinal)];
        }
    }

    public bool ParentExists(string path)
    {
        lock (_lock) return _items.TryGetValue(Key(Parent(path)), out var p) && p.Data is null;
    }

    public void Put(string path, byte[]? data, DateTime? modified)
    {
        lock (_lock)
        {
            var existing = _items.TryGetValue(Key(path), out var e) ? e.Path : path;
            _items[Key(path)] = (existing, data, modified ?? DateTime.UtcNow);
        }
    }

    public bool Delete(string path)
    {
        lock (_lock)
        {
            string k = Key(path);
            var keys = _items.Keys.Where(x => x == k || x.StartsWith(k + "/", StringComparison.Ordinal)).ToList();
            foreach (var key in keys) _items.Remove(key);
            return keys.Count > 0;
        }
    }

    public void Move(string from, string to)
    {
        lock (_lock)
        {
            string fk = Key(from);
            var moved = _items.Where(p => p.Key == fk || p.Key.StartsWith(fk + "/", StringComparison.Ordinal)).ToList();
            foreach (var (key, _) in moved) _items.Remove(key);
            foreach (var (key, value) in moved)
            {
                string newPath = to + value.Path[from.Length..];
                _items[Key(newPath)] = (newPath, value.Data, value.Modified);
            }
        }
    }
}

/// <summary>Common parts: OAuth token endpoint with expiring and (optionally) rotating tokens.</summary>
internal abstract class FakeCloudHandler : HttpMessageHandler
{
    private int _tokenNumber;
    private readonly bool _rotate;

    protected FakeCloudHandler(string refreshToken, bool rotateRefreshTokens)
    {
        RefreshToken = refreshToken;
        _rotate = rotateRefreshTokens;
    }

    public FakeCloudStore Store { get; } = new();
    public string RefreshToken { get; private set; }
    public string? ValidAccessToken { get; private set; }
    public int TokenRequests;
    public int Unauthorized;
    public bool ThrottleNext;

    protected async Task<HttpResponseMessage?> TokenAsync(HttpRequestMessage request)
    {
        var form = (await request.Content!.ReadAsStringAsync()).Split('&').Select(p => p.Split('='))
            .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p.Length > 1 ? p[1].Replace('+', ' ') : ""));
        Interlocked.Increment(ref TokenRequests);
        if (form["grant_type"] == "refresh_token" && form["refresh_token"] != RefreshToken)
            return Json(HttpStatusCode.BadRequest, new { error = "invalid_grant", error_description = "bad refresh token" });
        if (form["grant_type"] == "authorization_code" && form["code"] != "the-code")
            return Json(HttpStatusCode.BadRequest, new { error = "invalid_grant" });
        int n = Interlocked.Increment(ref _tokenNumber);
        ValidAccessToken = "access-" + n;
        if (_rotate || form["grant_type"] == "authorization_code") RefreshToken = "refresh-" + n;
        return Json(HttpStatusCode.OK, new { access_token = ValidAccessToken, refresh_token = RefreshToken, expires_in = 3600, token_type = "bearer" });
    }

    /// <summary>Checks the bearer token; the first request with a valid one may be throttled once.</summary>
    protected HttpResponseMessage? Authorize(HttpRequestMessage request)
    {
        if (request.Headers.Authorization?.Parameter != ValidAccessToken || ValidAccessToken is null)
        {
            Interlocked.Increment(ref Unauthorized);
            return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") };
        }
        if (ThrottleNext)
        {
            ThrottleNext = false;
            var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
            return r;
        }
        return null;
    }

    /// <summary>Makes the current access token invalid (as if it expired on the server).</summary>
    public void ExpireAccessToken() => ValidAccessToken = "expired-" + Guid.NewGuid();

    protected static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    protected static HttpResponseMessage Bytes(byte[] data, long offset, string? range)
    {
        if (range is null) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        if (offset >= data.Length) return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
        return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(data, (int)offset, data.Length - (int)offset) };
    }

    protected static long RangeStart(HttpRequestMessage request) => request.Headers.Range?.Ranges.First().From ?? 0;

    protected static DateTime? Time(string? value) => value is null ? null : DateTime.Parse(value, System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
}

/// <summary>Enough of Dropbox API v2 for the contract: paging, Range, upload sessions, 409 error summaries.</summary>
internal sealed class FakeDropbox(string refreshToken) : FakeCloudHandler(refreshToken, rotateRefreshTokens: false)
{
    private readonly Dictionary<string, MemoryStream> _sessions = [];
    public int SessionUploads;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string url = request.RequestUri!.GetLeftPart(UriPartial.Path);
        if (url == "https://api.dropboxapi.com/oauth2/token") return (await TokenAsync(request))!;
        if (Authorize(request) is { } denied) return denied;

        bool content = url.StartsWith("https://content.dropboxapi.com/2/", StringComparison.Ordinal);
        string endpoint = url[(content ? "https://content.dropboxapi.com/2/" : "https://api.dropboxapi.com/2/").Length..];
        JsonNode? arg = content
            ? JsonNode.Parse(request.Headers.GetValues("Dropbox-API-Arg").Single())
            : JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));

        switch (endpoint)
        {
            case "users/get_current_account":
                return Json(HttpStatusCode.OK, new { email = "user@example.com", name = new { display_name = "User" } });
            case "users/get_space_usage":
                return Json(HttpStatusCode.OK, new { used = 100, allocation = new Dictionary<string, object> { [".tag"] = "individual", ["allocated"] = 1000 } });
            case "files/list_folder":
            {
                string path = arg!["path"]!.GetValue<string>();
                if (Store.Get(path) is not { Data: null }) return NotFound("path");
                return Page(path, 0);
            }
            case "files/list_folder/continue":
            {
                var parts = arg!["cursor"]!.GetValue<string>().Split('|');
                return Page(parts[0], int.Parse(parts[1]));
            }
            case "files/get_metadata":
            {
                string path = arg!["path"]!.GetValue<string>();
                return Store.Get(path) is { } item ? Json(HttpStatusCode.OK, Entry(item)) : NotFound("path");
            }
            case "files/download":
            {
                string path = arg!["path"]!.GetValue<string>();
                if (Store.Get(path) is not { Data: { } data }) return NotFound("path");
                return Bytes(data, RangeStart(request), request.Headers.Range?.ToString());
            }
            case "files/upload":
                return Commit(arg!, await request.Content!.ReadAsByteArrayAsync(cancellationToken));
            case "files/upload_session/start":
            {
                string id = Guid.NewGuid().ToString("N");
                var ms = new MemoryStream();
                await ms.WriteAsync(await request.Content!.ReadAsByteArrayAsync(cancellationToken), cancellationToken);
                lock (_sessions) _sessions[id] = ms;
                return Json(HttpStatusCode.OK, new { session_id = id });
            }
            case "files/upload_session/append_v2":
            case "files/upload_session/finish":
            {
                var cursor = arg!["cursor"]!;
                MemoryStream ms;
                lock (_sessions) ms = _sessions[cursor["session_id"]!.GetValue<string>()];
                if (ms.Length != cursor["offset"]!.GetValue<long>())
                    return Json(HttpStatusCode.Conflict, new { error_summary = "incorrect_offset/.." });
                await ms.WriteAsync(await request.Content!.ReadAsByteArrayAsync(cancellationToken), cancellationToken);
                if (endpoint.EndsWith("finish", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref SessionUploads);
                    return Commit(arg["commit"]!, ms.ToArray());
                }
                return Json(HttpStatusCode.OK, new { });
            }
            case "files/create_folder_v2":
            {
                string path = arg!["path"]!.GetValue<string>();
                if (Store.Get(path) is not null) return Json(HttpStatusCode.Conflict, new { error_summary = "path/conflict/folder/.." });
                if (!Store.ParentExists(path)) return NotFound("path");
                Store.Put(path, null, null);
                return Json(HttpStatusCode.OK, new { metadata = Entry(Store.Get(path)!.Value) });
            }
            case "files/delete_v2":
                return Store.Delete(arg!["path"]!.GetValue<string>()) ? Json(HttpStatusCode.OK, new { }) : NotFound("path_lookup");
            case "files/move_v2":
            {
                string from = arg!["from_path"]!.GetValue<string>(), to = arg["to_path"]!.GetValue<string>();
                if (Store.Get(from) is null) return NotFound("from_lookup");
                if (!string.Equals(from, to, StringComparison.OrdinalIgnoreCase) && Store.Get(to) is not null)
                    return Json(HttpStatusCode.Conflict, new { error_summary = "to/conflict/file/.." });
                Store.Move(from, to);
                return Json(HttpStatusCode.OK, new { });
            }
            default:
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("unknown endpoint " + endpoint) };
        }
    }

    private HttpResponseMessage Commit(JsonNode commit, byte[] data)
    {
        string path = commit["path"]!.GetValue<string>();
        if (commit["mode"]?.GetValue<string>() != "overwrite") return Json(HttpStatusCode.BadRequest, new { error_summary = "mode" });
        if (!Store.ParentExists(path)) return NotFound("path");
        Store.Put(path, data, Time(commit["client_modified"]?.GetValue<string>()));
        return Json(HttpStatusCode.OK, Entry(Store.Get(path)!.Value));
    }

    private HttpResponseMessage Page(string path, int start)
    {
        const int pageSize = 2;
        var children = Store.Children(path);
        var page = children.Skip(start).Take(pageSize).Select(Entry).ToList();
        bool more = start + pageSize < children.Count;
        return Json(HttpStatusCode.OK, new { entries = page, has_more = more, cursor = $"{path}|{start + pageSize}" });
    }

    private static Dictionary<string, object> Entry((string Path, byte[]? Data, DateTime Modified) item)
    {
        var e = new Dictionary<string, object> { [".tag"] = item.Data is null ? "folder" : "file", ["name"] = FakeCloudStore.Name(item.Path), ["path_display"] = item.Path };
        if (item.Data is not null)
        {
            e["size"] = item.Data.Length;
            e["client_modified"] = item.Modified.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
            e["server_modified"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        }
        return e;
    }

    private static HttpResponseMessage NotFound(string what) =>
        Json(HttpStatusCode.Conflict, new { error_summary = $"{what}/not_found/.." });
}

/// <summary>Enough of Microsoft Graph (OneDrive) for the contract: path addressing, paging, 302 downloads, upload sessions.</summary>
internal sealed class FakeGraph(string refreshToken) : FakeCloudHandler(refreshToken, rotateRefreshTokens: true)
{
    private const string Root = "https://graph.microsoft.com/v1.0/me/drive";
    private readonly Dictionary<string, (string Path, MemoryStream Data, long Total, DateTime? Modified)> _sessions = [];
    public int SessionUploads;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        string url = uri.GetLeftPart(UriPartial.Path);
        if (url == "https://login.microsoftonline.com/common/oauth2/v2.0/token") return (await TokenAsync(request))!;

        if (url.StartsWith("https://download.fake/", StringComparison.Ordinal))
        {
            if (request.Headers.Authorization is not null) return new HttpResponseMessage(HttpStatusCode.BadRequest); // must not leak the token
            string file = Uri.UnescapeDataString(uri.AbsolutePath);
            return Store.Get(file) is { Data: { } data } ? Bytes(data, RangeStart(request), request.Headers.Range?.ToString()) : Error(HttpStatusCode.NotFound, "itemNotFound");
        }
        if (url.StartsWith("https://upload.fake/", StringComparison.Ordinal))
        {
            if (request.Headers.Authorization is not null) return new HttpResponseMessage(HttpStatusCode.BadRequest);
            return await UploadChunkAsync(uri.AbsolutePath.Trim('/'), request, cancellationToken);
        }

        if (Authorize(request) is { } denied) return denied;
        if (!url.StartsWith(Root, StringComparison.Ordinal)) return Error(HttpStatusCode.BadRequest, "invalidRequest");
        string rest = uri.AbsoluteUri[Root.Length..];
        int q = rest.IndexOf('?');
        string query = q < 0 ? "" : Uri.UnescapeDataString(rest[(q + 1)..]);
        rest = q < 0 ? rest : rest[..q];
        if (rest == "") return Json(HttpStatusCode.OK, new { id = "drive", owner = new { user = new { displayName = "User", email = "user@example.com" } }, quota = new { total = 1000, remaining = 600 } });

        // /root, /root/children, /root:/a/b:, /root:/a/b:/children, …
        string path = "/", suffix;
        if (rest.StartsWith("/root:", StringComparison.Ordinal))
        {
            int end = rest.IndexOf(':', 6);
            path = Uri.UnescapeDataString(rest[6..end]);
            suffix = rest[(end + 1)..];
        }
        else if (rest.StartsWith("/root", StringComparison.Ordinal)) suffix = rest[5..];
        else return Error(HttpStatusCode.BadRequest, "invalidRequest");

        var method = request.Method.Method;
        switch (method, suffix)
        {
            case ("GET", ""):
                return Store.Get(path) is { } item ? Json(HttpStatusCode.OK, Item(item, path == "/")) : Error(HttpStatusCode.NotFound, "itemNotFound");
            case ("GET", "/children"):
            {
                if (Store.Get(path) is not { Data: null }) return Error(HttpStatusCode.NotFound, "itemNotFound");
                int skip = query.Contains("$skiptoken=", StringComparison.Ordinal) ? int.Parse(query[(query.IndexOf("$skiptoken=", StringComparison.Ordinal) + 11)..].Split('&')[0]) : 0;
                var children = Store.Children(path);
                var page = new Dictionary<string, object> { ["value"] = children.Skip(skip).Take(2).Select(c => Item(c, false)).ToList() };
                if (skip + 2 < children.Count) page["@odata.nextLink"] = uri.GetLeftPart(UriPartial.Path) + $"?$skiptoken={skip + 2}";
                return Json(HttpStatusCode.OK, page);
            }
            case ("GET", "/content"):
            {
                if (Store.Get(path) is not { Data: not null } file) return Error(HttpStatusCode.NotFound, "itemNotFound");
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("https://download.fake" + string.Join('/', file.Path.Split('/').Select(Uri.EscapeDataString)));
                return r;
            }
            case ("PUT", "/content"):
            {
                if (!Store.ParentExists(path)) return Error(HttpStatusCode.NotFound, "itemNotFound");
                Store.Put(path, await request.Content!.ReadAsByteArrayAsync(cancellationToken), null);
                return Json(HttpStatusCode.Created, Item(Store.Get(path)!.Value, false));
            }
            case ("POST", "/children"):
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                string child = (path == "/" ? "" : path) + "/" + body["name"]!.GetValue<string>();
                if (Store.Get(path) is not { Data: null }) return Error(HttpStatusCode.NotFound, "itemNotFound");
                if (Store.Get(child) is not null) return Error(HttpStatusCode.Conflict, "nameAlreadyExists");
                Store.Put(child, null, null);
                return Json(HttpStatusCode.Created, Item(Store.Get(child)!.Value, false));
            }
            case ("DELETE", ""):
                return Store.Delete(path) ? new HttpResponseMessage(HttpStatusCode.NoContent) : Error(HttpStatusCode.NotFound, "itemNotFound");
            case ("PATCH", ""):
            {
                if (Store.Get(path) is not { } patched) return Error(HttpStatusCode.NotFound, "itemNotFound");
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                if (body["fileSystemInfo"]?["lastModifiedDateTime"]?.GetValue<string>() is { } mtime)
                    Store.Put(path, patched.Data, Time(mtime));
                if (body["parentReference"]?["id"]?.GetValue<string>() is { } parentId)
                {
                    string target = (parentId == "id:/" ? "" : parentId[3..]) + "/" + body["name"]!.GetValue<string>();
                    if (!string.Equals(target, patched.Path, StringComparison.OrdinalIgnoreCase) && Store.Get(target) is not null)
                        return Error(HttpStatusCode.Conflict, "nameAlreadyExists");
                    Store.Move(patched.Path, target);
                }
                return Json(HttpStatusCode.OK, new { });
            }
            case ("POST", "/createUploadSession"):
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                string id = Guid.NewGuid().ToString("N");
                lock (_sessions) _sessions[id] = (path, new MemoryStream(), -1, Time(body["item"]?["fileSystemInfo"]?["lastModifiedDateTime"]?.GetValue<string>()));
                return Json(HttpStatusCode.OK, new { uploadUrl = "https://upload.fake/" + id });
            }
            default:
                return Error(HttpStatusCode.BadRequest, "invalidRequest");
        }
    }

    private async Task<HttpResponseMessage> UploadChunkAsync(string id, HttpRequestMessage request, CancellationToken ct)
    {
        (string Path, MemoryStream Data, long Total, DateTime? Modified) s;
        lock (_sessions) s = _sessions[id];
        var range = request.Content!.Headers.ContentRange!;
        if (range.From != s.Data.Length) return Error(HttpStatusCode.RequestedRangeNotSatisfiable, "invalidRange");
        if (range.Length % 1 != 0) return Error(HttpStatusCode.BadRequest, "invalidRange");
        await s.Data.WriteAsync(await request.Content.ReadAsByteArrayAsync(ct), ct);
        if (s.Data.Length == range.Length)
        {
            Interlocked.Increment(ref SessionUploads);
            Store.Put(s.Path, s.Data.ToArray(), s.Modified);
            return Json(HttpStatusCode.Created, Item(Store.Get(s.Path)!.Value, false));
        }
        return Json(HttpStatusCode.Accepted, new { nextExpectedRanges = new[] { $"{s.Data.Length}-" } });
    }

    private static Dictionary<string, object> Item((string Path, byte[]? Data, DateTime Modified) item, bool root)
    {
        string mtime = item.Modified.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        var d = new Dictionary<string, object>
        {
            ["id"] = "id:" + item.Path,
            ["name"] = root ? "root" : FakeCloudStore.Name(item.Path),
            ["lastModifiedDateTime"] = DateTime.UtcNow.ToString("O"),
            ["fileSystemInfo"] = new { lastModifiedDateTime = mtime },
        };
        if (item.Data is null) d["folder"] = new { childCount = 0 };
        else
        {
            d["file"] = new { mimeType = "application/octet-stream" };
            d["size"] = item.Data.Length;
        }
        return d;
    }

    private static HttpResponseMessage Error(HttpStatusCode status, string code) => Json(status, new { error = new { code, message = code } });
}
