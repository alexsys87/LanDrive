using LanDrive.Core.Connections;
using LanDrive.Core.Remote;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace LanDrive.Protocols;

/// <summary>SFTP (SSH File Transfer Protocol) on SSH.NET: random-access reads, writes, statvfs.</summary>
public sealed class SftpFileSystem(ConnectionProfile profile, string? password, string? keyPassphrase, ConnectionOptions options,
    string transportName = "SFTP") : IRemoteFileSystem
{
    private SftpClient? _client;
    private string _root = "/";
    private string? _rejectedHostKey;

    public RemoteCapabilities Capabilities =>
        RemoteCapabilities.Write | RemoteCapabilities.RandomAccessRead | RemoteCapabilities.SetModifiedTime | RemoteCapabilities.SpaceInfo;

    public string TransportName => transportName;

    private SftpClient Client => _client is { IsConnected: true } c ? c : throw new RemoteException(RemoteError.ConnectionLost, "The SFTP connection is closed.");

    private string Full(string path) => RemotePath.Join(_root, path);

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        var client = new SftpClient(SshCommon.CreateConnectionInfo(profile, password, keyPassphrase, options))
        {
            OperationTimeout = options.OperationTimeout,
        };
        if (options.KeepAliveInterval > TimeSpan.Zero) client.KeepAliveInterval = options.KeepAliveInterval;
        SshCommon.VerifyHostKey(client, profile, fp => _rejectedHostKey = fp);
        try
        {
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            _root = ResolveRoot(profile.RemotePath, client.WorkingDirectory);
            var attributes = await client.GetAttributesAsync(_root, cancellationToken).ConfigureAwait(false);
            if (!attributes.IsDirectory) throw new RemoteException(RemoteError.NotFound, $"Not a folder: {_root}");
        }
        catch (Exception ex)
        {
            client.Dispose();
            throw SshCommon.Map(ex, profile.RemotePath, _rejectedHostKey);
        }
        _client = client;
    }

    /// <summary>"" — the home folder; "~/x" — inside it; anything else is absolute.</summary>
    internal static string ResolveRoot(string? configured, string home)
    {
        string c = (configured ?? "").Trim().Replace('\\', '/');
        if (c.Length == 0 || c == "~") return string.IsNullOrEmpty(home) ? "/" : home;
        if (c.StartsWith("~/", StringComparison.Ordinal)) return RemotePath.Join(home, c[1..]);
        return RemotePath.Normalize(c);
    }

    public async Task PingAsync(CancellationToken cancellationToken)
    {
        try { await Client.GetAttributesAsync(_root, cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) { throw SshCommon.Map(ex, "/"); }
    }

    public async Task<IReadOnlyList<RemoteItem>> ListAsync(string path, CancellationToken cancellationToken)
    {
        var client = Client;
        string full = Full(path);
        try
        {
            var items = new List<RemoteItem>();
            await foreach (var f in client.ListDirectoryAsync(full, cancellationToken).ConfigureAwait(false))
            {
                if (f.Name is "." or "..") continue;
                bool isDir = f.IsDirectory;
                long length = f.Length;
                var modified = f.LastWriteTimeUtc;
                if (f.IsSymbolicLink)
                {
                    try
                    {
                        // STAT follows the link: show it as what it points to.
                        var target = await client.GetAttributesAsync(f.FullName, cancellationToken).ConfigureAwait(false);
                        isDir = target.IsDirectory;
                        length = target.Size;
                        modified = target.LastWriteTimeUtc;
                    }
                    catch (SshException)
                    {
                        // A broken link stays a small file.
                    }
                }
                if (!isDir && !f.IsRegularFile && !f.IsSymbolicLink) continue; // sockets, devices, pipes
                items.Add(new RemoteItem(f.Name, isDir, isDir ? 0 : Math.Max(0, length), modified)
                {
                    IsLink = f.IsSymbolicLink,
                    IsReadOnly = !f.OwnerCanWrite,
                });
            }
            return items;
        }
        catch (Exception ex)
        {
            throw SshCommon.Map(ex, path);
        }
    }

    public async Task<RemoteItem?> GetItemAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            var a = await Client.GetAttributesAsync(Full(path), cancellationToken).ConfigureAwait(false);
            return new RemoteItem(RemotePath.GetName(path), a.IsDirectory, a.IsDirectory ? 0 : Math.Max(0, a.Size), a.LastWriteTimeUtc);
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
        catch (Exception ex)
        {
            throw SshCommon.Map(ex, path);
        }
    }

    public async Task<Stream> OpenReadAsync(string path, long offset, CancellationToken cancellationToken)
    {
        try
        {
            var stream = await Client.OpenAsync(Full(path), FileMode.Open, FileAccess.Read, cancellationToken).ConfigureAwait(false);
            if (offset > 0) stream.Seek(offset, SeekOrigin.Begin);
            return new MappedStream(stream, path);
        }
        catch (Exception ex)
        {
            throw SshCommon.Map(ex, path);
        }
    }

    public async Task UploadAsync(string path, Stream content, DateTime? lastWriteTimeUtc, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        var client = Client;
        string full = Full(path);
        try
        {
            await using (var target = await client.OpenAsync(full, FileMode.Create, FileAccess.Write, cancellationToken).ConfigureAwait(false))
            {
                var buffer = new byte[128 * 1024];
                long total = 0;
                int n;
                while ((n = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
                    total += n;
                    progress?.Report(total);
                }
            }
            if (lastWriteTimeUtc is { } mtime)
            {
                try { await Task.Run(() => client.SetLastWriteTimeUtc(full, mtime), cancellationToken).ConfigureAwait(false); }
                catch (SshException) { } // some servers do not allow setting times; the content is what matters
            }
        }
        catch (Exception ex)
        {
            throw SshCommon.Map(ex, path);
        }
    }

    public async Task CreateDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        try { await Client.CreateDirectoryAsync(Full(path), cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) { throw SshCommon.Map(ex, path); }
    }

    public async Task DeleteFileAsync(string path, CancellationToken cancellationToken)
    {
        try { await Client.DeleteFileAsync(Full(path), cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) { throw SshCommon.Map(ex, path); }
    }

    public async Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        try { await Client.DeleteDirectoryAsync(Full(path), cancellationToken).ConfigureAwait(false); }
        catch (SshException ex) when (ex is not SftpPathNotFoundException and not SftpPermissionDeniedException and not SshConnectionException)
        {
            // SFTP reports a non-empty folder only as a generic failure.
            throw new RemoteException(RemoteError.DirectoryNotEmpty, $"Cannot delete the folder (not empty?): {path}", ex);
        }
        catch (Exception ex) { throw SshCommon.Map(ex, path); }
    }

    public async Task MoveAsync(string fromPath, string toPath, bool overwrite, CancellationToken cancellationToken)
    {
        var client = Client;
        string from = Full(fromPath), to = Full(toPath);
        try
        {
            bool exists = await client.ExistsAsync(to, cancellationToken).ConfigureAwait(false);
            if (exists && !overwrite && !string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
                throw new RemoteException(RemoteError.AlreadyExists, $"Already exists: {toPath}");
            if (exists && overwrite)
            {
                try
                {
                    // posix-rename@openssh.com replaces the target atomically.
                    await Task.Run(() => client.RenameFile(from, to, isPosix: true), cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch (SshException ex) when (ex is not SshConnectionException)
                {
                    await client.DeleteFileAsync(to, cancellationToken).ConfigureAwait(false);
                }
            }
            await client.RenameFileAsync(from, to, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw SshCommon.Map(ex, fromPath);
        }
    }

    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        try
        {
            var s = await Client.GetStatusAsync(_root, cancellationToken).ConfigureAwait(false);
            ulong block = s.FileSystemBlockSize != 0 ? s.FileSystemBlockSize : s.BlockSize;
            if (block == 0 || s.TotalBlocks == 0) return null;
            return new SpaceInfo((long)Math.Min(long.MaxValue, s.TotalBlocks * block), (long)Math.Min(long.MaxValue, s.AvailableBlocks * block));
        }
        catch (SshException ex) when (ex is not SshConnectionException)
        {
            return null; // statvfs@openssh.com not supported
        }
        catch (Exception ex)
        {
            throw SshCommon.Map(ex);
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        var client = Interlocked.Exchange(ref _client, null);
        if (client is null) return;
        try { if (client.IsConnected) client.Disconnect(); }
        catch (Exception) { }
        client.Dispose();
    }

    /// <summary>Maps SSH.NET exceptions thrown while reading.</summary>
    private sealed class MappedStream(Stream inner, string path) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            try { return inner.Read(buffer, offset, count); }
            catch (Exception ex) { throw SshCommon.Map(ex, path); }
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try { return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) { throw SshCommon.Map(ex, path); }
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { inner.Dispose(); }
                catch (Exception) { } // closing a handle on a dead connection
            }
            base.Dispose(disposing);
        }
    }
}
