using System.Globalization;
using System.Net;
using System.Text.Json;
using LanDrive.Core.Remote;

namespace LanDrive.Core.Protocols.LanMirror;

/// <summary>
/// Read-only access to a LanMirror server through its HTTP listing (<c>?format=json</c>) and ranged GET.
/// Used when WebDAV is switched off on the server.
/// </summary>
public sealed class LanMirrorHttpFileSystem(Uri baseUri, HttpClient http, bool disposeClient, TimeSpan operationTimeout)
    : HttpRemote(baseUri, http, disposeClient, operationTimeout)
{
    public override string TransportName => "LanMirror HTTP";

    public override RemoteCapabilities Capabilities => RemoteCapabilities.RandomAccessRead;

    public override async Task PingAsync(CancellationToken cancellationToken) =>
        await ListAsync(RemotePath.Root, cancellationToken).ConfigureAwait(false);

    public override async Task<IReadOnlyList<RemoteItem>> ListAsync(string path, CancellationToken cancellationToken)
    {
        path = RemotePath.Normalize(path);
        var uri = new Uri(UriOf(path, directory: true) + "?format=json");
        using var cts = Timeout(cancellationToken);
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, uri), path, cts.Token).ConfigureAwait(false);
        string type = response.Content.Headers.ContentType?.MediaType ?? "";
        if (!type.Contains("json", StringComparison.OrdinalIgnoreCase))
            throw new RemoteException(RemoteError.NotFound, $"Not a folder: {path}");
        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        return ParseListing(stream);
    }

    internal static List<RemoteItem> ParseListing(Stream json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var items = new List<RemoteItem>();
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                string? name = e.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (string.IsNullOrEmpty(name)) continue;
                bool dir = e.TryGetProperty("type", out var t) && t.GetString() == "directory";
                long size = e.TryGetProperty("size", out var s) && s.TryGetInt64(out long v) ? v : 0;
                var mtime = e.TryGetProperty("mtime", out var m)
                    && DateTime.TryParse(m.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)
                    ? dt : DateTime.UnixEpoch;
                items.Add(new RemoteItem(name, dir, dir ? 0 : size, mtime) { IsReadOnly = true });
            }
            return items;
        }
        catch (JsonException ex)
        {
            throw new RemoteException(RemoteError.Other, "Invalid LanMirror listing: " + ex.Message, ex);
        }
    }

    public override async Task<RemoteItem?> GetItemAsync(string path, CancellationToken cancellationToken)
    {
        path = RemotePath.Normalize(path);
        if (path == RemotePath.Root) return RemoteItem.Directory("");
        try
        {
            var siblings = await ListAsync(RemotePath.GetParent(path), cancellationToken).ConfigureAwait(false);
            string name = RemotePath.GetName(path);
            return siblings.FirstOrDefault(i => i.Name == name)
                ?? siblings.FirstOrDefault(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));
        }
        catch (RemoteException ex) when (ex.Error == RemoteError.NotFound)
        {
            return null;
        }
    }
}

/// <summary>What a LanMirror server answered to OPTIONS.</summary>
public sealed record LanMirrorServerInfo(bool IsLanMirror, bool WebDav, bool WebDavWritable, bool RequiresPassword);

public static class LanMirrorProbe
{
    /// <summary>Sends OPTIONS / to learn whether WebDAV is on (LanMirror answers it without a password).</summary>
    public static async Task<LanMirrorServerInfo> ProbeAsync(HttpClient http, Uri baseUri, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Options, baseUri);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            bool isLanMirror = response.Headers.Server.ToString().Contains("LanMirror", StringComparison.OrdinalIgnoreCase);
            string dav = response.Headers.TryGetValues("DAV", out var v) ? string.Join(",", v) : "";
            string allow = string.Join(",", response.Content.Headers.Allow);
            bool webDav = dav.Length > 0;
            bool writable = dav.Contains('2', StringComparison.Ordinal) || allow.Contains("PUT", StringComparison.OrdinalIgnoreCase);
            return new LanMirrorServerInfo(isLanMirror, webDav, writable, response.StatusCode == HttpStatusCode.Unauthorized);
        }
        catch (HttpRequestException ex)
        {
            throw new RemoteException(ex.InnerException is System.Security.Authentication.AuthenticationException
                ? RemoteError.UntrustedHost : RemoteError.ConnectionLost, ex.Message, ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new RemoteException(RemoteError.Timeout, "The server did not answer in time.", ex);
        }
    }
}
