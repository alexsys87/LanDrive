using System.Net;
using System.Net.Http.Headers;
using LanDrive.Core.Remote;

namespace LanDrive.Core.Protocols.Cloud;

/// <summary>
/// Shared plumbing of the cloud APIs: bearer token from <see cref="OAuthSession"/> (renewed on 401), back-off on 429/503
/// with Retry-After, error mapping, ranged downloads.
/// </summary>
public abstract class CloudFileSystem : IRemoteFileSystem
{
    private const int MaxAttempts = 5;

    protected CloudFileSystem(OAuthSession session, HttpClient http, string? rootPath)
    {
        Session = session;
        Http = http;
        RootPath = string.IsNullOrWhiteSpace(rootPath) ? "" : RemotePath.Normalize(rootPath);
    }

    protected OAuthSession Session { get; }
    protected HttpClient Http { get; }

    /// <summary>Folder of the cloud shown as the root ("" — the whole drive).</summary>
    protected string RootPath { get; }

    /// <summary>Signed-in account (name or e-mail), known after <see cref="ConnectAsync"/>.</summary>
    public string? AccountName { get; protected set; }

    public abstract RemoteCapabilities Capabilities { get; }
    public abstract string TransportName { get; }

    /// <summary>Absolute cloud path of a path relative to the root: "/a/b", or "/" for the cloud root.</summary>
    protected string Full(string path) => RootPath.Length == 0 ? RemotePath.Normalize(path) : RemotePath.Join(RootPath, path);

    /// <summary>Waits used for back-off; replaced by tests.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    protected async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> create, string path, CancellationToken ct,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead, bool authorize = true)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var request = create();
            string? token = null;
            if (authorize)
            {
                token = await Session.GetAccessTokenAsync(ct).ConfigureAwait(false);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            HttpResponseMessage response;
            try
            {
                response = await Http.SendAsync(request, completion, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw new RemoteException(RemoteError.ConnectionLost, ex.Message, ex);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new RemoteException(RemoteError.Timeout, "The server did not answer in time.", ex);
            }
            catch (IOException ex)
            {
                throw new RemoteException(RemoteError.ConnectionLost, ex.Message, ex);
            }

            if (response.IsSuccessStatusCode || (int)response.StatusCode is >= 300 and < 400) return response;

            if (response.StatusCode == HttpStatusCode.Unauthorized && token is not null && attempt == 0)
            {
                Session.Invalidate(token);
                response.Dispose();
                continue;
            }
            if ((response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable) && attempt < MaxAttempts - 1)
            {
                var wait = response.Headers.RetryAfter?.Delta
                    ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null)
                    ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
                response.Dispose();
                await Delay(TimeSpan.FromSeconds(Math.Clamp(wait.TotalSeconds, 0.5, 60)), ct).ConfigureAwait(false);
                continue;
            }
            RemoteException error;
            try { error = await MapErrorAsync(response, path, ct).ConfigureAwait(false); }
            finally { response.Dispose(); }
            throw error;
        }
    }

    /// <summary>Turns an error answer into a <see cref="RemoteException"/>; the response is disposed by the caller.</summary>
    protected abstract Task<RemoteException> MapErrorAsync(HttpResponseMessage response, string path, CancellationToken ct);

    protected static RemoteException StatusError(HttpStatusCode status, string path, string? detail) => (int)status switch
    {
        401 => new RemoteException(RemoteError.AuthenticationFailed, "The cloud rejected the sign-in; sign in again in the connection settings."),
        403 => new RemoteException(RemoteError.AccessDenied, $"Access denied: {path}{Suffix(detail)}"),
        404 => RemoteException.NotFound(path),
        409 => new RemoteException(RemoteError.AlreadyExists, $"Conflict: {path}{Suffix(detail)}"),
        423 => new RemoteException(RemoteError.AccessDenied, $"Locked: {path}"),
        429 or 503 or 502 or 504 => new RemoteException(RemoteError.ConnectionLost, $"The cloud is busy ({(int)status}){Suffix(detail)}"),
        507 => new RemoteException(RemoteError.Other, "Not enough space in the cloud."),
        _ => new RemoteException(RemoteError.Other, $"HTTP {(int)status}: {path}{Suffix(detail)}"),
    };

    private static string Suffix(string? detail) => string.IsNullOrEmpty(detail) ? "" : $" ({detail})";

    /// <summary>Reads up to <paramref name="size"/> bytes (fewer only at the end of the stream).</summary>
    protected static async Task<int> FillAsync(Stream stream, byte[] buffer, int size, CancellationToken ct)
    {
        int total = 0;
        while (total < size)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, size - total), ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    public virtual async Task ConnectAsync(CancellationToken cancellationToken) => await PingAsync(cancellationToken).ConfigureAwait(false);
    public abstract Task PingAsync(CancellationToken cancellationToken);
    public abstract Task<IReadOnlyList<RemoteItem>> ListAsync(string path, CancellationToken cancellationToken);
    public abstract Task<RemoteItem?> GetItemAsync(string path, CancellationToken cancellationToken);
    public abstract Task<Stream> OpenReadAsync(string path, long offset, CancellationToken cancellationToken);
    public abstract Task UploadAsync(string path, Stream content, DateTime? lastWriteTimeUtc, IProgress<long>? progress, CancellationToken cancellationToken);
    public abstract Task CreateDirectoryAsync(string path, CancellationToken cancellationToken);
    public abstract Task DeleteFileAsync(string path, CancellationToken cancellationToken);
    public abstract Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken);
    public abstract Task MoveAsync(string fromPath, string toPath, bool overwrite, CancellationToken cancellationToken);
    public abstract Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken);

    public ValueTask DisposeAsync()
    {
        Dispose();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        Http.Dispose();
        Session.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Creates the HTTP client of a cloud connection (no automatic redirects, per-request timeouts).</summary>
    public static HttpClient CreateHttpClient(TimeSpan connectTimeout, HttpMessageHandler? handler = null) =>
        new(handler ?? new SocketsHttpHandler
        {
            ConnectTimeout = connectTimeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(10) : connectTimeout,
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        }, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestHeaders = { { "User-Agent", "LanDrive" } },
        };

    /// <summary>A response body that disposes the response and maps read errors to <see cref="RemoteException"/>.</summary>
    protected sealed class BodyStream(HttpResponseMessage response, Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            try { return inner.Read(buffer, offset, count); }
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

        /// <summary>Skips bytes when the server ignored the Range header.</summary>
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
