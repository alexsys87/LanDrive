using LanDrive.Core.Protocols.WebDav;
using LanDrive.Core.Remote;

namespace LanDrive.Core.Protocols.LanMirror;

/// <summary>
/// LanMirror over HTTP: WebDAV when the server has it enabled (read-write if allowed there),
/// otherwise the read-only JSON listing. The choice is made again on every connect, so switching
/// WebDAV on the server takes effect after a reconnect.
/// </summary>
public sealed class LanMirrorAutoFileSystem(Uri baseUri, HttpClient http, TimeSpan operationTimeout, CertificateCapture? certificates = null,
    bool preferWebDav = true) : IRemoteFileSystem
{
    private IRemoteFileSystem? _inner;

    public LanMirrorServerInfo? ServerInfo { get; private set; }

    private IRemoteFileSystem Inner => _inner ?? throw RemoteException.Offline();

    public RemoteCapabilities Capabilities => _inner?.Capabilities ?? RemoteCapabilities.None;

    public string TransportName => _inner is null ? "LanMirror" : "LanMirror " + (_inner is WebDavFileSystem ? "WebDAV" : "HTTP");

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(operationTimeout);
        LanMirrorServerInfo info;
        try
        {
            info = await LanMirrorProbe.ProbeAsync(http, baseUri, cts.Token).ConfigureAwait(false);
        }
        catch (RemoteException ex) when (ex.Error == RemoteError.UntrustedHost)
        {
            throw new RemoteException(ex.Error, ex.Message, ex) { Fingerprint = certificates?.RejectedHash };
        }
        ServerInfo = info;
        IRemoteFileSystem inner = preferWebDav && info.WebDav
            ? new WebDavFileSystem(baseUri, http, false, operationTimeout, readOnly: !info.WebDavWritable, transportName: "LanMirror WebDAV")
            {
                Certificates = certificates,
            }
            : new LanMirrorHttpFileSystem(baseUri, http, false, operationTimeout) { Certificates = certificates };
        await inner.ConnectAsync(cancellationToken).ConfigureAwait(false);
        _inner = inner;
    }

    public Task PingAsync(CancellationToken cancellationToken) => Inner.PingAsync(cancellationToken);
    public Task<IReadOnlyList<RemoteItem>> ListAsync(string path, CancellationToken cancellationToken) => Inner.ListAsync(path, cancellationToken);
    public Task<RemoteItem?> GetItemAsync(string path, CancellationToken cancellationToken) => Inner.GetItemAsync(path, cancellationToken);
    public Task<Stream> OpenReadAsync(string path, long offset, CancellationToken cancellationToken) => Inner.OpenReadAsync(path, offset, cancellationToken);
    public Task UploadAsync(string path, Stream content, DateTime? lastWriteTimeUtc, IProgress<long>? progress, CancellationToken cancellationToken) =>
        Inner.UploadAsync(path, content, lastWriteTimeUtc, progress, cancellationToken);
    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken) => Inner.CreateDirectoryAsync(path, cancellationToken);
    public Task DeleteFileAsync(string path, CancellationToken cancellationToken) => Inner.DeleteFileAsync(path, cancellationToken);
    public Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken) => Inner.DeleteDirectoryAsync(path, cancellationToken);
    public Task MoveAsync(string fromPath, string toPath, bool overwrite, CancellationToken cancellationToken) =>
        Inner.MoveAsync(fromPath, toPath, overwrite, cancellationToken);
    public Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken) => Inner.GetSpaceAsync(cancellationToken);

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        _inner?.Dispose();
        http.Dispose();
        GC.SuppressFinalize(this);
    }
}
