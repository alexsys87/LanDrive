using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using FluentFTP;
using FluentFTP.Exceptions;
using LanDrive.Core.Connections;
using LanDrive.Core.Protocols;
using LanDrive.Core.Remote;

namespace LanDrive.Protocols;

/// <summary>
/// FTP and FTPS on FluentFTP. FTP carries one transfer per control connection, so a small pool of
/// connections lets Explorer read several files at once; a reading stream holds its connection until closed.
/// </summary>
public sealed class FtpFileSystem(ConnectionProfile profile, string? password, ConnectionOptions options, string transportName = "FTP") : IRemoteFileSystem
{
    private readonly ConcurrentBag<AsyncFtpClient> _idle = [];
    private readonly SemaphoreSlim _slots = new(Math.Clamp(options.MaxConnections, 1, 16));
    private string _root = "/";
    private string? _rejectedCertificate;
    private volatile bool _disposed;

    public RemoteCapabilities Capabilities => RemoteCapabilities.Write | RemoteCapabilities.RandomAccessRead | RemoteCapabilities.SetModifiedTime;

    public string TransportName => profile.FtpSecurity == FtpSecurity.None ? transportName : transportName + "S";

    private string Full(string path) => RemotePath.Join(_root, path);

    private AsyncFtpClient CreateClient()
    {
        var config = new FtpConfig
        {
            EncryptionMode = profile.FtpSecurity switch
            {
                FtpSecurity.Explicit => FtpEncryptionMode.Explicit,
                FtpSecurity.Implicit => FtpEncryptionMode.Implicit,
                _ => FtpEncryptionMode.None,
            },
            DataConnectionType = profile.FtpMode == FtpMode.Active ? FtpDataConnectionType.AutoActive : FtpDataConnectionType.AutoPassive,
            ValidateAnyCertificate = profile.IgnoreCertificateErrors,
            ConnectTimeout = (int)options.ConnectTimeout.TotalMilliseconds,
            ReadTimeout = (int)options.OperationTimeout.TotalMilliseconds,
            DataConnectionConnectTimeout = (int)options.ConnectTimeout.TotalMilliseconds,
            DataConnectionReadTimeout = (int)options.OperationTimeout.TotalMilliseconds,
            SocketKeepAlive = true,
        };
        string user = string.IsNullOrEmpty(profile.UserName) ? "anonymous" : profile.UserName;
        string pass = password ?? (user == "anonymous" ? "landrive@" : "");
        var client = new AsyncFtpClient(profile.Host, user, pass, profile.EffectivePort, config);
        if (!string.IsNullOrWhiteSpace(profile.FtpEncoding))
            client.Encoding = Encoding.GetEncoding(profile.FtpEncoding);
        if (!profile.IgnoreCertificateErrors)
        {
            client.ValidateCertificate += (_, e) =>
            {
                if (e.PolicyErrors == System.Net.Security.SslPolicyErrors.None) { e.Accept = true; return; }
                if (e.Certificate is null) { e.Accept = false; return; }
                using var cert = new X509Certificate2(e.Certificate);
                string hash = HttpRemote.CertificateHash(cert);
                e.Accept = string.Equals(hash, profile.TrustedCertificate, StringComparison.OrdinalIgnoreCase);
                if (!e.Accept) _rejectedCertificate = hash;
            };
        }
        return client;
    }

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        var client = CreateClient();
        try
        {
            await client.Connect(cancellationToken).ConfigureAwait(false);
            string home = await client.GetWorkingDirectory(cancellationToken).ConfigureAwait(false);
            _root = SftpFileSystem.ResolveRoot(profile.RemotePath, string.IsNullOrEmpty(home) ? "/" : home);
            if (!await client.DirectoryExists(_root, cancellationToken).ConfigureAwait(false))
                throw new RemoteException(RemoteError.NotFound, $"Not a folder: {_root}");
        }
        catch (Exception ex)
        {
            await DisposeClientAsync(client).ConfigureAwait(false);
            throw Map(ex, profile.RemotePath);
        }
        _idle.Add(client);
    }

    private RemoteException Map(Exception ex, string? path = null)
    {
        switch (ex)
        {
            case RemoteException r:
                return r;
            case FtpAuthenticationException:
                return new RemoteException(RemoteError.AuthenticationFailed, "The server rejected the user name or password.", ex);
            case FtpInvalidCertificateException:
            case AuthenticationException when _rejectedCertificate is not null:
                return new RemoteException(RemoteError.UntrustedHost, "The server's TLS certificate is not trusted.", ex) { Fingerprint = _rejectedCertificate };
            case FtpCommandException cmd:
                return cmd.CompletionCode switch
                {
                    "550" or "450" => new RemoteException(RemoteError.NotFound, $"{cmd.Message} ({path})", ex),
                    "553" or "532" or "530" => new RemoteException(RemoteError.AccessDenied, $"{cmd.Message} ({path})", ex),
                    "421" or "426" => new RemoteException(RemoteError.ConnectionLost, cmd.Message, ex),
                    "552" => new RemoteException(RemoteError.Other, "Not enough space on the server.", ex),
                    _ => new RemoteException(RemoteError.Other, cmd.Message, ex),
                };
            case FtpMissingSocketException:
            case SocketException:
            case IOException:
                return new RemoteException(RemoteError.ConnectionLost, ex.Message, ex);
            case TimeoutException:
            case OperationCanceledException:
                return new RemoteException(RemoteError.Timeout, "The server did not answer in time.", ex);
            case FtpException when ex.InnerException is not null:
                return Map(ex.InnerException, path);
            default:
                return RemoteException.From(ex, path);
        }
    }

    /// <summary>Takes a connected client from the pool (connecting a new one if needed).</summary>
    private async Task<AsyncFtpClient> LeaseAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _slots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (_idle.TryTake(out var client))
            {
                if (client.IsConnected) return client;
                await DisposeClientAsync(client).ConfigureAwait(false);
            }
            var fresh = CreateClient();
            try
            {
                await fresh.Connect(ct).ConfigureAwait(false);
            }
            catch
            {
                await DisposeClientAsync(fresh).ConfigureAwait(false);
                throw;
            }
            return fresh;
        }
        catch
        {
            _slots.Release();
            throw;
        }
    }

    private async Task ReturnAsync(AsyncFtpClient client, bool healthy)
    {
        if (healthy && client.IsConnected && !_disposed) _idle.Add(client);
        else await DisposeClientAsync(client).ConfigureAwait(false);
        _slots.Release();
    }

    private async Task<T> WithClientAsync<T>(string path, Func<AsyncFtpClient, Task<T>> action, CancellationToken ct)
    {
        AsyncFtpClient client;
        try { client = await LeaseAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not ObjectDisposedException) { throw Map(ex, path); }
        bool healthy = true;
        try
        {
            return await action(client).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var mapped = Map(ex, path);
            healthy = !mapped.IsConnectionProblem;
            throw mapped;
        }
        finally
        {
            await ReturnAsync(client, healthy).ConfigureAwait(false);
        }
    }

    public Task PingAsync(CancellationToken cancellationToken) =>
        WithClientAsync("/", async c =>
        {
            var reply = await c.Execute("NOOP", cancellationToken).ConfigureAwait(false);
            if (!reply.Success) throw new RemoteException(RemoteError.ConnectionLost, reply.ErrorMessage ?? "NOOP failed");
            return true;
        }, cancellationToken);

    public Task<IReadOnlyList<RemoteItem>> ListAsync(string path, CancellationToken cancellationToken) =>
        WithClientAsync(path, async c =>
        {
            var listing = await c.GetListing(Full(path), FtpListOption.AllFiles, cancellationToken).ConfigureAwait(false);
            var items = new List<RemoteItem>(listing.Length);
            foreach (var i in listing)
            {
                if (i.Name is "." or ".." || string.IsNullOrEmpty(i.Name)) continue;
                bool dir = i.Type == FtpObjectType.Directory || (i.Type == FtpObjectType.Link && i.LinkObject?.Type == FtpObjectType.Directory);
                var modified = i.Modified == DateTime.MinValue ? DateTime.UnixEpoch
                    : i.Modified.Kind == DateTimeKind.Local ? i.Modified.ToUniversalTime() : DateTime.SpecifyKind(i.Modified, DateTimeKind.Utc);
                items.Add(new RemoteItem(i.Name, dir, dir ? 0 : Math.Max(0, i.Size), modified) { IsLink = i.Type == FtpObjectType.Link });
            }
            return (IReadOnlyList<RemoteItem>)items;
        }, cancellationToken);

    public async Task<RemoteItem?> GetItemAsync(string path, CancellationToken cancellationToken)
    {
        if (RemotePath.IsRoot(path)) return RemoteItem.Directory("");
        try
        {
            var siblings = await ListAsync(RemotePath.GetParent(path), cancellationToken).ConfigureAwait(false);
            string name = RemotePath.GetName(path);
            return siblings.FirstOrDefault(i => i.Name == name);
        }
        catch (RemoteException ex) when (ex.Error == RemoteError.NotFound)
        {
            return null;
        }
    }

    public async Task<Stream> OpenReadAsync(string path, long offset, CancellationToken cancellationToken)
    {
        AsyncFtpClient client;
        try { client = await LeaseAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not ObjectDisposedException) { throw Map(ex, path); }
        try
        {
            var stream = await client.OpenRead(Full(path), FtpDataType.Binary, offset, checkIfFileExists: false, cancellationToken).ConfigureAwait(false);
            return new LeasedStream(this, client, stream, path);
        }
        catch (Exception ex)
        {
            var mapped = Map(ex, path);
            await ReturnAsync(client, !mapped.IsConnectionProblem).ConfigureAwait(false);
            throw mapped;
        }
    }

    public Task UploadAsync(string path, Stream content, DateTime? lastWriteTimeUtc, IProgress<long>? progress, CancellationToken cancellationToken) =>
        WithClientAsync(path, async c =>
        {
            var ftpProgress = progress is null ? null : new Progress<FtpProgress>(p => progress.Report(p.TransferredBytes));
            var status = await c.UploadStream(content, Full(path), FtpRemoteExists.Overwrite, false, ftpProgress, cancellationToken).ConfigureAwait(false);
            if (status == FtpStatus.Failed) throw new RemoteException(RemoteError.Other, $"Upload failed: {path}");
            if (lastWriteTimeUtc is { } mtime)
            {
                try { await c.SetModifiedTime(Full(path), DateTime.SpecifyKind(mtime, DateTimeKind.Utc), cancellationToken).ConfigureAwait(false); }
                catch (FtpCommandException) { } // MFMT is optional
            }
            return true;
        }, cancellationToken);

    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken) =>
        WithClientAsync(path, async c =>
        {
            if (await c.DirectoryExists(Full(path), cancellationToken).ConfigureAwait(false))
                throw new RemoteException(RemoteError.AlreadyExists, $"Already exists: {path}");
            await c.CreateDirectory(Full(path), false, cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    public Task DeleteFileAsync(string path, CancellationToken cancellationToken) =>
        WithClientAsync(path, async c =>
        {
            await c.DeleteFile(Full(path), cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    public Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken) =>
        WithClientAsync(path, async c =>
        {
            // FluentFTP's DeleteDirectory is recursive; RMD keeps the meaning "only an empty folder".
            var reply = await c.Execute("RMD " + Full(path), cancellationToken).ConfigureAwait(false);
            if (!reply.Success)
                throw new RemoteException(reply.Code == "550" ? RemoteError.DirectoryNotEmpty : RemoteError.Other, $"{reply.Message} ({path})");
            return true;
        }, cancellationToken);

    public Task MoveAsync(string fromPath, string toPath, bool overwrite, CancellationToken cancellationToken) =>
        WithClientAsync(fromPath, async c =>
        {
            string from = Full(fromPath), to = Full(toPath);
            if (await c.FileExists(to, cancellationToken).ConfigureAwait(false))
            {
                if (!overwrite) throw new RemoteException(RemoteError.AlreadyExists, $"Already exists: {toPath}");
                await c.DeleteFile(to, cancellationToken).ConfigureAwait(false);
            }
            await c.Rename(from, to, cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    public Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken) => Task.FromResult<SpaceInfo?>(null);

    private static async Task DisposeClientAsync(AsyncFtpClient client)
    {
        try
        {
            if (client.IsConnected)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await client.Disconnect(cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception) { }
        try { await client.DisposeAsync().ConfigureAwait(false); }
        catch (Exception) { }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        while (_idle.TryTake(out var client)) await DisposeClientAsync(client).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _disposed = true;
        while (_idle.TryTake(out var client))
        {
            try { client.Dispose(); } catch (Exception) { }
        }
    }

    /// <summary>A download stream that gives its connection back to the pool when closed.</summary>
    private sealed class LeasedStream(FtpFileSystem owner, AsyncFtpClient client, Stream inner, string path) : Stream
    {
        private int _closed;
        private bool _failed;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            try { return inner.Read(buffer, offset, count); }
            catch (Exception ex) { _failed = true; throw owner.Map(ex, path); }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try { return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) { _failed = true; throw owner.Map(ex, path); }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask DisposeAsync()
        {
            await CloseAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }

        private async Task CloseAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            bool healthy = !_failed;
            try
            {
                // Closing the data stream reads the transfer result from the control connection.
                await inner.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                healthy = false; // e.g. "426 transfer aborted" after closing early: start with a fresh connection
            }
            await owner.ReturnAsync(client, healthy).ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) CloseAsync().GetAwaiter().GetResult();
            base.Dispose(disposing);
        }
    }
}
