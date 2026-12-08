using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LanDrive.Core.Remote;

namespace LanDrive.Core.Protocols;

/// <summary>Shared HTTP plumbing for WebDAV and LanMirror: URLs, credentials, TLS trust, errors, ranged GET.</summary>
public abstract class HttpRemote : IRemoteFileSystem
{
    private readonly HttpClient _http;
    private readonly bool _disposeClient;

    protected HttpRemote(Uri baseUri, HttpClient http, bool disposeClient, TimeSpan operationTimeout)
    {
        string s = baseUri.ToString();
        BaseUri = new Uri(s.EndsWith('/') ? s : s + "/");
        _http = http;
        _disposeClient = disposeClient;
        OperationTimeout = operationTimeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(30) : operationTimeout;
    }

    /// <summary>Root URL, always ending with '/'.</summary>
    public Uri BaseUri { get; }

    public TimeSpan OperationTimeout { get; }

    /// <summary>Receives the hash of a rejected certificate (the handler must have been created with the same object).</summary>
    public CertificateCapture? Certificates { get; init; }

    protected HttpClient Http => _http;

    public abstract RemoteCapabilities Capabilities { get; }
    public abstract string TransportName { get; }

    /// <summary>
    /// Creates a handler with the credentials and certificate policy of a profile.
    /// <paramref name="trustedCertificateSha256"/> pins a self-signed certificate (hex SHA-256 of the DER form).
    /// </summary>
    public static HttpMessageHandler CreateHandler(string? userName, string? password, bool ignoreCertificateErrors,
        string? trustedCertificateSha256, TimeSpan connectTimeout, CertificateCapture? capture = null)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = connectTimeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(10) : connectTimeout,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            MaxConnectionsPerServer = 8,
        };
        if (!string.IsNullOrEmpty(userName))
        {
            handler.Credentials = new NetworkCredential(userName, password ?? "");
            handler.PreAuthenticate = true;
        }
        handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
        {
            if (errors == SslPolicyErrors.None || ignoreCertificateErrors) return true;
            if (cert is null) return false;
            using var c2 = new X509Certificate2(cert);
            if (!string.IsNullOrEmpty(trustedCertificateSha256)
                && string.Equals(CertificateHash(c2), trustedCertificateSha256, StringComparison.OrdinalIgnoreCase))
                return true;
            if (capture is not null) capture.RejectedHash = CertificateHash(c2);
            return false;
        };
        return handler;
    }

    /// <summary>Hex SHA-256 of the certificate (the value stored to trust a self-signed server).</summary>
    public static string CertificateHash(X509Certificate2 certificate) => Convert.ToHexString(SHA256.HashData(certificate.RawData));

    /// <summary>URL of a remote path. Directories get a trailing slash when <paramref name="directory"/> is true.</summary>
    public Uri UriOf(string path, bool directory = false)
    {
        path = RemotePath.Normalize(path);
        if (path == RemotePath.Root) return BaseUri;
        var escaped = string.Join('/', path.TrimStart('/').Split('/').Select(Uri.EscapeDataString));
        return new Uri(BaseUri, escaped + (directory ? "/" : ""));
    }

    /// <summary>Decoded path of <paramref name="href"/> relative to <see cref="BaseUri"/>, or null if outside it.</summary>
    public string? PathOfHref(string href)
    {
        if (!Uri.TryCreate(BaseUri, href.Trim(), out var uri)) return null;
        string basePath = Uri.UnescapeDataString(BaseUri.AbsolutePath);
        string full = Uri.UnescapeDataString(uri.AbsolutePath);
        if (!full.StartsWith(basePath, StringComparison.Ordinal))
        {
            // Some servers return hrefs with different escaping or case of the base; compare loosely.
            if (!full.StartsWith(basePath, StringComparison.OrdinalIgnoreCase)) return null;
        }
        return RemotePath.Normalize(full[basePath.Length..]);
    }

    protected CancellationTokenSource Timeout(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(OperationTimeout);
        return cts;
    }

    /// <summary>Sends a request; the body of an error response is consumed and turned into a <see cref="RemoteException"/>.</summary>
    protected async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string path, CancellationToken ct,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead, params HttpStatusCode[] allowed)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, completion, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            throw new RemoteException(RemoteError.Timeout, "The server did not answer in time.", ex);
        }
        catch (HttpRequestException ex) when (ex.InnerException is System.Security.Authentication.AuthenticationException)
        {
            throw new RemoteException(RemoteError.UntrustedHost, "The server's TLS certificate is not trusted.", ex)
            {
                Fingerprint = Certificates?.RejectedHash,
            };
        }
        catch (HttpRequestException ex)
        {
            throw new RemoteException(RemoteError.ConnectionLost, ex.Message, ex);
        }
        catch (IOException ex)
        {
            throw new RemoteException(RemoteError.ConnectionLost, ex.Message, ex);
        }

        if (response.IsSuccessStatusCode || allowed.Contains(response.StatusCode)) return response;
        var status = response.StatusCode;
        response.Dispose();
        throw ErrorOf(status, path);
    }

    public static RemoteException ErrorOf(HttpStatusCode status, string path) => (int)status switch
    {
        401 => new RemoteException(RemoteError.AuthenticationFailed, "Wrong user name or password."),
        403 => new RemoteException(RemoteError.AccessDenied, $"Access denied: {path}"),
        404 or 410 => RemoteException.NotFound(path),
        405 => new RemoteException(RemoteError.NotSupported, $"The server does not allow this operation: {path}"),
        409 => new RemoteException(RemoteError.NotFound, $"The parent folder does not exist: {path}"),
        412 => new RemoteException(RemoteError.AlreadyExists, $"Already exists: {path}"),
        423 => new RemoteException(RemoteError.AccessDenied, $"Locked: {path}"),
        507 => new RemoteException(RemoteError.Other, "Not enough space on the server."),
        408 or 504 => new RemoteException(RemoteError.Timeout, "The server did not answer in time."),
        502 or 503 => new RemoteException(RemoteError.ConnectionLost, $"The server is unavailable ({(int)status})."),
        _ => new RemoteException(RemoteError.Other, $"HTTP {(int)status} {status}: {path}"),
    };

    /// <summary>GET with a Range header; servers that ignore Range are handled by skipping bytes.</summary>
    protected async Task<Stream> GetRangeAsync(Uri uri, string path, long offset, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
        using var cts = Timeout(ct);
        var response = await SendAsync(request, path, cts.Token, HttpCompletionOption.ResponseHeadersRead,
            HttpStatusCode.RequestedRangeNotSatisfiable).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            response.Dispose();
            return Stream.Null;
        }
        var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var stream = new ResponseStream(response, body);
        if (offset > 0 && response.StatusCode != HttpStatusCode.PartialContent)
            await stream.SkipAsync(offset, ct).ConfigureAwait(false);
        return stream;
    }

    public virtual Task ConnectAsync(CancellationToken cancellationToken) => PingAsync(cancellationToken);
    public abstract Task PingAsync(CancellationToken cancellationToken);
    public abstract Task<IReadOnlyList<RemoteItem>> ListAsync(string path, CancellationToken cancellationToken);
    public abstract Task<RemoteItem?> GetItemAsync(string path, CancellationToken cancellationToken);
    public virtual Task<Stream> OpenReadAsync(string path, long offset, CancellationToken cancellationToken) =>
        GetRangeAsync(UriOf(path), path, offset, cancellationToken);

    public virtual Task UploadAsync(string path, Stream content, DateTime? lastWriteTimeUtc, IProgress<long>? progress, CancellationToken cancellationToken) =>
        throw RemoteException.ReadOnly(path);
    public virtual Task CreateDirectoryAsync(string path, CancellationToken cancellationToken) => throw RemoteException.ReadOnly(path);
    public virtual Task DeleteFileAsync(string path, CancellationToken cancellationToken) => throw RemoteException.ReadOnly(path);
    public virtual Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken) => throw RemoteException.ReadOnly(path);
    public virtual Task MoveAsync(string fromPath, string toPath, bool overwrite, CancellationToken cancellationToken) => throw RemoteException.ReadOnly(fromPath);
    public virtual Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken) => Task.FromResult<SpaceInfo?>(null);

    public ValueTask DisposeAsync()
    {
        Dispose();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposeClient) _http.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Response body that also disposes the response.</summary>
    private sealed class ResponseStream(HttpResponseMessage response, Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Wrap(() => inner.Read(buffer, offset, count));
        public override int Read(Span<byte> buffer)
        {
            try { return inner.Read(buffer); }
            catch (Exception ex) when (ex is IOException or HttpRequestException) { throw new RemoteException(RemoteError.ConnectionLost, ex.Message, ex); }
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try { return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or HttpRequestException) { throw new RemoteException(RemoteError.ConnectionLost, ex.Message, ex); }
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public async Task SkipAsync(long count, CancellationToken ct)
        {
            var buffer = new byte[81920];
            while (count > 0)
            {
                int n = await ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), ct).ConfigureAwait(false);
                if (n == 0) return;
                count -= n;
            }
        }

        private static int Wrap(Func<int> read)
        {
            try { return read(); }
            catch (Exception ex) when (ex is IOException or HttpRequestException) { throw new RemoteException(RemoteError.ConnectionLost, ex.Message, ex); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

/// <summary>Remembers the certificate a TLS handshake rejected, so that the user can be asked to trust it.</summary>
public sealed class CertificateCapture
{
    public string? RejectedHash { get; set; }
}
