using System.Collections.Concurrent;
using LanDrive.Core.Connections;
using LanDrive.Core.Remote;

namespace LanDrive.Core.Tests;

/// <summary>In-memory remote file system with switchable failures.</summary>
internal sealed class MemoryFileSystem : IRemoteFileSystem
{
    private readonly ConcurrentDictionary<string, (byte[]? Data, DateTime Modified)> _items = new(StringComparer.Ordinal);

    public MemoryFileSystem(RemoteCapabilities capabilities = RemoteCapabilities.Write | RemoteCapabilities.RandomAccessRead | RemoteCapabilities.SetModifiedTime)
    {
        Capabilities = capabilities;
        _items["/"] = (null, DateTime.UtcNow);
    }

    public RemoteCapabilities Capabilities { get; }
    public string TransportName => "Memory";
    public bool Broken { get; set; }
    /// <summary>Uploads fail with this error (the server rejects the file).</summary>
    public RemoteError? UploadError { get; set; }
    public RemoteError? ConnectError { get; set; }
    public int Connects;
    public int Pings;
    public int Uploads;
    public int OpenReads;
    public bool Disposed;

    public IReadOnlyDictionary<string, (byte[]? Data, DateTime Modified)> Items => _items;

    public void AddFile(string path, byte[] data) => _items[RemotePath.Normalize(path)] = (data, DateTime.UtcNow);
    public void AddDirectory(string path) => _items[RemotePath.Normalize(path)] = (null, DateTime.UtcNow);
    public byte[]? Read(string path) => _items.TryGetValue(path, out var v) ? v.Data : null;

    private void Check()
    {
        if (Broken) throw new RemoteException(RemoteError.ConnectionLost, "broken");
    }

    public Task ConnectAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Connects);
        if (ConnectError is { } e) throw new RemoteException(e, "connect failed");
        Check();
        return Task.CompletedTask;
    }

    public Task PingAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Pings);
        Check();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RemoteItem>> ListAsync(string path, CancellationToken cancellationToken)
    {
        Check();
        path = RemotePath.Normalize(path);
        if (!_items.TryGetValue(path, out var dir) || dir.Data is not null) throw RemoteException.NotFound(path);
        IReadOnlyList<RemoteItem> list = [.. _items.Where(kv => kv.Key != "/" && RemotePath.GetParent(kv.Key) == path)
            .Select(kv => new RemoteItem(RemotePath.GetName(kv.Key), kv.Value.Data is null, kv.Value.Data?.Length ?? 0, kv.Value.Modified))];
        return Task.FromResult(list);
    }

    public Task<RemoteItem?> GetItemAsync(string path, CancellationToken cancellationToken)
    {
        Check();
        path = RemotePath.Normalize(path);
        return Task.FromResult(_items.TryGetValue(path, out var v)
            ? new RemoteItem(RemotePath.GetName(path), v.Data is null, v.Data?.Length ?? 0, v.Modified) : null);
    }

    public Task<Stream> OpenReadAsync(string path, long offset, CancellationToken cancellationToken)
    {
        Check();
        Interlocked.Increment(ref OpenReads);
        var data = Read(RemotePath.Normalize(path)) ?? throw RemoteException.NotFound(path);
        if (offset > 0 && !Capabilities.HasFlag(RemoteCapabilities.RandomAccessRead)) throw new InvalidOperationException("no random access");
        return Task.FromResult<Stream>(new MemoryStream(data, (int)Math.Min(offset, data.Length), data.Length - (int)Math.Min(offset, data.Length)));
    }

    public async Task UploadAsync(string path, Stream content, DateTime? lastWriteTimeUtc, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        Check();
        if (UploadError is { } uploadError) throw new RemoteException(uploadError, "upload rejected");
        path = RemotePath.Normalize(path);
        if (!_items.TryGetValue(RemotePath.GetParent(path), out var parent) || parent.Data is not null) throw RemoteException.NotFound(path);
        var ms = new MemoryStream();
        await content.CopyToAsync(ms, cancellationToken);
        Interlocked.Increment(ref Uploads);
        _items[path] = (ms.ToArray(), lastWriteTimeUtc ?? DateTime.UtcNow);
    }

    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        Check();
        path = RemotePath.Normalize(path);
        if (!_items.TryAdd(path, (null, DateTime.UtcNow))) throw new RemoteException(RemoteError.AlreadyExists, path);
        return Task.CompletedTask;
    }

    public Task DeleteFileAsync(string path, CancellationToken cancellationToken)
    {
        Check();
        if (!_items.TryRemove(RemotePath.Normalize(path), out _)) throw RemoteException.NotFound(path);
        return Task.CompletedTask;
    }

    public Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        Check();
        path = RemotePath.Normalize(path);
        if (_items.Keys.Any(k => k != path && RemotePath.IsSameOrInside(k, path))) throw new RemoteException(RemoteError.DirectoryNotEmpty, path);
        if (!_items.TryRemove(path, out _)) throw RemoteException.NotFound(path);
        return Task.CompletedTask;
    }

    public Task MoveAsync(string fromPath, string toPath, bool overwrite, CancellationToken cancellationToken)
    {
        Check();
        fromPath = RemotePath.Normalize(fromPath);
        toPath = RemotePath.Normalize(toPath);
        if (!overwrite && _items.ContainsKey(toPath) && !string.Equals(fromPath, toPath, StringComparison.OrdinalIgnoreCase))
            throw new RemoteException(RemoteError.AlreadyExists, toPath);
        foreach (var key in _items.Keys.Where(k => k == fromPath || k.StartsWith(fromPath + "/", StringComparison.Ordinal)).ToList())
        {
            _items.TryRemove(key, out var v);
            _items[toPath + key[fromPath.Length..]] = v;
        }
        return Task.CompletedTask;
    }

    public Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken) => Task.FromResult<SpaceInfo?>(new SpaceInfo(1000, 400));

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }

    public void Dispose() => Disposed = true;
}

/// <summary>Session that always uses one file system (no reconnects).</summary>
internal sealed class DirectSession(IRemoteFileSystem fs) : IRemoteSession
{
    public bool IsOnline { get; set; } = true;
    public RemoteCapabilities Capabilities => fs.Capabilities;

    public async Task<T> ExecuteAsync<T>(Func<IRemoteFileSystem, CancellationToken, Task<T>> operation, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsOnline) throw RemoteException.Offline();
        return await operation(fs, cancellationToken);
    }
}

internal sealed class FakeFactory(Func<MemoryFileSystem> create) : IRemoteFileSystemFactory
{
    public List<MemoryFileSystem> Created { get; } = [];

    public IRemoteFileSystem Create(ConnectionProfile profile, ConnectionOptions options)
    {
        var fs = create();
        lock (Created) Created.Add(fs);
        return fs;
    }
}

internal sealed class FakeReachability : IReachability
{
    public volatile bool Reachable = true;
    public int Checks;

    public Task<bool> IsReachableAsync(string host, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Checks);
        return Task.FromResult(Reachable);
    }
}

internal sealed class FakeMounter : IDriveMounter
{
    public bool IsAvailable { get; set; } = true;
    public int Mounts;
    public int Unmounts;

    public IMountedDrive Mount(Vfs.DriveVolume volume, MountRequest request)
    {
        Interlocked.Increment(ref Mounts);
        return new Drive(this);
    }

    private sealed class Drive(FakeMounter owner) : IMountedDrive
    {
        public string MountPoint => "Z:";
        public void Dispose() => Interlocked.Increment(ref owner.Unmounts);
    }
}

internal static class Wait
{
    /// <summary>Polls until the condition holds (fails after the timeout).</summary>
    public static async Task UntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("Condition not reached");
            await Task.Delay(10);
        }
    }
}
