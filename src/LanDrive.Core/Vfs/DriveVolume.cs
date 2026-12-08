using System.Collections.Concurrent;
using LanDrive.Core.Connections;
using LanDrive.Core.Remote;

namespace LanDrive.Core.Vfs;

/// <summary>
/// File-system semantics of a mounted drive on top of an <see cref="IRemoteSession"/>, independent of the
/// driver: case-insensitive path resolution, a short-lived folder cache, ranged reads with a reusable
/// stream, and writes into a local copy that is uploaded when the file is closed or flushed.
/// The WinFsp adapter translates its callbacks into these methods and exceptions into NTSTATUS.
/// </summary>
public sealed class DriveVolume : IDisposable
{
    private static readonly HashSet<string> WindowsSystemFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop.ini", "Thumbs.db", "ehthumbs.db", "autorun.inf", "$RECYCLE.BIN", "System Volume Information", "RECYCLER",
    };

    private readonly IRemoteSession _session;
    private readonly ConcurrentDictionary<string, CachedListing> _listings = new(StringComparer.Ordinal);
    private readonly List<VfsHandle> _open = [];
    private readonly object _openLock = new();
    private (SpaceInfo Space, DateTime Until)? _space;

    public DriveVolume(IRemoteSession session, DriveVolumeOptions options)
    {
        _session = session;
        Options = options;
        Directory.CreateDirectory(options.CacheDirectory);
        foreach (var stale in Directory.EnumerateFiles(options.CacheDirectory, "*.part"))
        {
            try { File.Delete(stale); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public DriveVolumeOptions Options { get; }

    public bool IsOnline => _session.IsOnline;

    public bool IsReadOnly => Options.ReadOnly || (_session.IsOnline && !_session.Capabilities.HasFlag(RemoteCapabilities.Write));

    public event EventHandler<UploadFailure>? UploadFailed;

    /// <summary>Number of open handles (for diagnostics and tests).</summary>
    public int OpenHandleCount { get { lock (_openLock) return _open.Count; } }

    // ---------------------------------------------------------------- names and metadata

    public bool IsHidden(string name) => Options.HideDotFiles && name.StartsWith('.') && name != "." && name != "..";

    public static bool IsWindowsSystemName(string name) => WindowsSystemFiles.Contains(name);

    public async Task<SpaceInfo> GetSpaceAsync(CancellationToken ct = default)
    {
        if (_space is { } cached && cached.Until > DateTime.UtcNow) return cached.Space;
        SpaceInfo? space = null;
        if (_session.IsOnline && _session.Capabilities.HasFlag(RemoteCapabilities.SpaceInfo))
        {
            try { space = await _session.ExecuteAsync((fs, t) => fs.GetSpaceAsync(t), null, ct).ConfigureAwait(false); }
            catch (RemoteException) { }
        }
        space ??= new SpaceInfo(Options.FallbackTotalBytes, IsReadOnly ? 0 : Options.FallbackTotalBytes);
        _space = (space, DateTime.UtcNow.AddSeconds(30));
        return space;
    }

    /// <summary>Folder content, served from the cache while it is fresh.</summary>
    public async Task<IReadOnlyList<RemoteItem>> ListAsync(string path, CancellationToken ct = default)
    {
        var resolved = await ResolveAsync(path, ct).ConfigureAwait(false);
        if (resolved.Item is null) throw RemoteException.NotFound(path);
        if (!resolved.Item.IsDirectory) throw new RemoteException(RemoteError.NotFound, $"Not a folder: {path}");
        return await ListActualAsync(resolved.Path, ct).ConfigureAwait(false);
    }

    /// <summary>The item at a Windows path (any letter case) or null if it does not exist.</summary>
    public async Task<RemoteItem?> GetItemAsync(string path, CancellationToken ct = default)
    {
        var resolved = await ResolveAsync(path, ct).ConfigureAwait(false);
        if (resolved.Item is null) return null;
        // A file being written reports its local length.
        lock (_openLock)
        {
            var open = _open.FirstOrDefault(h => h.Local is not null && h.Path == resolved.Path && !h.Closed);
            if (open is not null)
                return resolved.Item with { Length = open.Length, LastWriteTimeUtc = open.LastWriteTimeUtc };
        }
        return resolved.Item;
    }

    /// <summary>
    /// Maps a path to the server's letter case. Item is null when the last component does not exist;
    /// a missing intermediate folder throws NotFound.
    /// </summary>
    public async Task<(string Path, RemoteItem? Item)> ResolveAsync(string path, CancellationToken ct = default)
    {
        path = RemotePath.Normalize(path);
        if (path == RemotePath.Root) return (path, RemoteItem.Directory(""));
        if (!_session.IsOnline) throw RemoteException.Offline();
        var parts = path.TrimStart('/').Split('/');
        string current = RemotePath.Root;
        for (int i = 0; i < parts.Length; i++)
        {
            var listing = await ListActualAsync(current, ct).ConfigureAwait(false);
            var match = Find(listing, parts[i]);
            if (match is null)
            {
                if (i == parts.Length - 1) return (RemotePath.Combine(current, parts[i]), null);
                throw new RemoteException(RemoteError.NotFound, $"Folder not found: {RemotePath.Combine(current, parts[i])}");
            }
            current = RemotePath.Combine(current, match.Name);
            if (i == parts.Length - 1) return (current, match);
            if (!match.IsDirectory) throw new RemoteException(RemoteError.NotFound, $"Not a folder: {current}");
        }
        return (current, null);
    }

    private static RemoteItem? Find(IReadOnlyList<RemoteItem> items, string name)
    {
        RemoteItem? insensitive = null;
        foreach (var item in items)
        {
            if (item.Name == name) return item;
            if (insensitive is null && string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)) insensitive = item;
        }
        return insensitive;
    }

    private async Task<IReadOnlyList<RemoteItem>> ListActualAsync(string path, CancellationToken ct)
    {
        if (_listings.TryGetValue(path, out var cached) && cached.Until > DateTime.UtcNow) return cached.Items;
        var items = await _session.ExecuteAsync((fs, t) => fs.ListAsync(path, t), null, ct).ConfigureAwait(false);
        _listings[path] = new CachedListing(items, DateTime.UtcNow + Options.DirectoryCacheTtl);
        return items;
    }

    /// <summary>Forgets cached listings of <paramref name="path"/>'s parent (and of the path itself and below).</summary>
    public void Invalidate(string path)
    {
        path = RemotePath.Normalize(path);
        _listings.TryRemove(RemotePath.GetParent(path), out _);
        foreach (var key in _listings.Keys)
            if (RemotePath.IsSameOrInside(key, path)) _listings.TryRemove(key, out _);
        _space = null;
    }

    public void InvalidateAll() => _listings.Clear();

    // ---------------------------------------------------------------- open, create, close

    public async Task<VfsHandle> OpenAsync(string path, CancellationToken ct = default)
    {
        var (actual, item) = await ResolveAsync(path, ct).ConfigureAwait(false);
        if (item is null) throw RemoteException.NotFound(path);
        return Track(new VfsHandle(actual, item));
    }

    public async Task<VfsHandle> CreateAsync(string path, bool directory, CancellationToken ct = default)
    {
        EnsureWritable(path);
        var (actual, existing) = await ResolveAsync(path, ct).ConfigureAwait(false);
        if (existing is not null) throw new RemoteException(RemoteError.AlreadyExists, $"Already exists: {path}");
        string name = RemotePath.GetName(actual);
        if (Options.BlockWindowsSystemFiles && IsWindowsSystemName(name))
            throw new RemoteException(RemoteError.AccessDenied, $"Windows system files are not created on the server: {name}");

        var now = DateTime.UtcNow;
        if (directory)
        {
            await _session.ExecuteAsync((fs, t) => fs.CreateDirectoryAsync(actual, t), null, ct).ConfigureAwait(false);
            Invalidate(actual);
            return Track(new VfsHandle(actual, RemoteItem.Directory(name, now)));
        }

        // Create the empty file right away, so that it is visible and can be renamed before it is written.
        await _session.ExecuteAsync((fs, t) => fs.UploadAsync(actual, Stream.Null, null, null, t), null, ct).ConfigureAwait(false);
        Invalidate(actual);
        var handle = Track(new VfsHandle(actual, new RemoteItem(name, false, 0, now)));
        StartLocalCopy(handle);
        return handle;
    }

    /// <summary>Uploads pending changes, or deletes the item if <paramref name="delete"/> (Windows "delete on close").</summary>
    public async Task CleanupAsync(VfsHandle handle, bool delete, CancellationToken ct = default)
    {
        await handle.Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            handle.ReadStream?.Dispose();
            handle.ReadStream = null;
            if (delete)
            {
                EnsureWritable(handle.Path);
                string path = handle.Path;
                if (handle.IsDirectory)
                    await _session.ExecuteAsync((fs, t) => fs.DeleteDirectoryAsync(path, t), null, ct).ConfigureAwait(false);
                else
                    await _session.ExecuteAsync((fs, t) => fs.DeleteFileAsync(path, t), null, ct).ConfigureAwait(false);
                handle.Dirty = false;
                Invalidate(path);
                return;
            }
            await UploadIfDirtyAsync(handle, ct).ConfigureAwait(false);
        }
        finally
        {
            handle.Lock.Release();
        }
    }

    /// <summary>Releases the handle and its local copy. Never throws.</summary>
    public void Close(VfsHandle handle)
    {
        lock (_openLock)
        {
            handle.Closed = true;
            _open.Remove(handle);
        }
        if (handle.Dirty) SaveFailedUpload(handle, "The file was closed before its changes could be uploaded.");
        handle.Dispose();
    }

    public async Task FlushAsync(VfsHandle handle, CancellationToken ct = default)
    {
        await handle.Lock.WaitAsync(ct).ConfigureAwait(false);
        try { await UploadIfDirtyAsync(handle, ct).ConfigureAwait(false); }
        finally { handle.Lock.Release(); }
    }

    // ---------------------------------------------------------------- read and write

    public async Task<int> ReadAsync(VfsHandle handle, long offset, Memory<byte> buffer, CancellationToken ct = default)
    {
        if (handle.IsDirectory) throw new RemoteException(RemoteError.AccessDenied, "Cannot read a folder.");
        await handle.Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (offset >= handle.Length) return 0;
            if (handle.Local is null && !_session.Capabilities.HasFlag(RemoteCapabilities.RandomAccessRead) && offset != handle.ReadPosition)
                await DownloadLocalCopyAsync(handle, ct).ConfigureAwait(false);

            if (handle.Local is { } local)
            {
                local.Position = offset;
                return await ReadFullyAsync(local, buffer, ct).ConfigureAwait(false);
            }

            if (handle.ReadStream is null || handle.ReadPosition != offset)
            {
                handle.ReadStream?.Dispose();
                handle.ReadStream = null;
                string path = handle.Path;
                handle.ReadStream = await _session.ExecuteAsync((fs, t) => fs.OpenReadAsync(path, offset, t), null, ct).ConfigureAwait(false);
                handle.ReadPosition = offset;
            }
            var stream = handle.ReadStream;
            int read;
            try
            {
                read = await _session.ExecuteAsync((_, t) => ReadFullyAsync(stream, buffer, t), null, ct).ConfigureAwait(false);
            }
            catch
            {
                handle.ReadStream?.Dispose();
                handle.ReadStream = null;
                throw;
            }
            handle.ReadPosition += read;
            if (read < buffer.Length)
            {
                // End of the remote stream: do not keep the connection busy.
                handle.ReadStream.Dispose();
                handle.ReadStream = null;
            }
            return read;
        }
        finally
        {
            handle.Lock.Release();
        }
    }

    /// <summary>Writes into the local copy (downloaded first for an existing file). Returns the bytes written.</summary>
    public async Task<int> WriteAsync(VfsHandle handle, long offset, ReadOnlyMemory<byte> data, bool writeToEndOfFile, bool constrainedIo,
        CancellationToken ct = default)
    {
        EnsureWritable(handle.Path);
        await handle.Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLocalCopyAsync(handle, ct).ConfigureAwait(false);
            var local = handle.Local!;
            if (writeToEndOfFile) offset = local.Length;
            if (constrainedIo)
            {
                // Paging I/O must not extend the file.
                if (offset >= local.Length) return 0;
                if (offset + data.Length > local.Length) data = data[..(int)(local.Length - offset)];
            }
            local.Position = offset;
            await local.WriteAsync(data, ct).ConfigureAwait(false);
            handle.Dirty = true;
            handle.PendingWriteTimeUtc = DateTime.UtcNow;
            return data.Length;
        }
        finally
        {
            handle.Lock.Release();
        }
    }

    public async Task SetLengthAsync(VfsHandle handle, long length, CancellationToken ct = default)
    {
        EnsureWritable(handle.Path);
        await handle.Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (length == handle.Length && handle.Local is not null) return;
            // Truncating to zero does not need the old content.
            await EnsureLocalCopyAsync(handle, ct, download: length > 0).ConfigureAwait(false);
            handle.Local!.SetLength(length);
            handle.Dirty = true;
            handle.PendingWriteTimeUtc = DateTime.UtcNow;
        }
        finally
        {
            handle.Lock.Release();
        }
    }

    /// <summary>Remembers a modification time to send with the next upload (ignored for unchanged files).</summary>
    public void SetLastWriteTime(VfsHandle handle, DateTime lastWriteTimeUtc)
    {
        if (!IsReadOnly && handle.Local is not null) handle.PendingWriteTimeUtc = lastWriteTimeUtc;
    }

    // ---------------------------------------------------------------- delete and rename

    /// <summary>Throws if the item cannot be deleted (folders must be empty).</summary>
    public async Task CheckCanDeleteAsync(VfsHandle handle, CancellationToken ct = default)
    {
        EnsureWritable(handle.Path);
        if (!handle.IsDirectory) return;
        string path = handle.Path;
        var items = await _session.ExecuteAsync((fs, t) => fs.ListAsync(path, t), null, ct).ConfigureAwait(false);
        if (items.Count > 0) throw new RemoteException(RemoteError.DirectoryNotEmpty, $"The folder is not empty: {path}");
    }

    public async Task RenameAsync(string fromPath, string toPath, bool replace, CancellationToken ct = default)
    {
        EnsureWritable(fromPath);
        var (from, item) = await ResolveAsync(fromPath, ct).ConfigureAwait(false);
        if (item is null) throw RemoteException.NotFound(fromPath);
        var (toParent, parentItem) = await ResolveAsync(RemotePath.GetParent(toPath), ct).ConfigureAwait(false);
        if (parentItem is null || !parentItem.IsDirectory) throw RemoteException.NotFound(RemotePath.GetParent(toPath));
        string to = RemotePath.Combine(toParent, RemotePath.GetName(toPath));

        bool sameItem = string.Equals(from, to, StringComparison.OrdinalIgnoreCase);
        if (!sameItem)
        {
            var existing = Find(await ListActualAsync(toParent, ct).ConfigureAwait(false), RemotePath.GetName(to));
            if (existing is not null)
            {
                if (!replace) throw new RemoteException(RemoteError.AlreadyExists, $"Already exists: {toPath}");
                if (existing.IsDirectory) throw new RemoteException(RemoteError.AccessDenied, $"Cannot replace a folder: {toPath}");
                to = RemotePath.Combine(toParent, existing.Name);
            }
        }
        await _session.ExecuteAsync((fs, t) => fs.MoveAsync(from, to, replace && !sameItem, t), null, ct).ConfigureAwait(false);
        Invalidate(from);
        Invalidate(to);
        lock (_openLock)
        {
            foreach (var h in _open)
            {
                if (h.Path == from) h.Path = to;
                else if (RemotePath.IsSameOrInside(h.Path, from) && h.Path.StartsWith(from + "/", StringComparison.Ordinal))
                    h.Path = to + h.Path[from.Length..];
            }
        }
    }

    // ---------------------------------------------------------------- helpers

    private VfsHandle Track(VfsHandle handle)
    {
        lock (_openLock) _open.Add(handle);
        return handle;
    }

    private void EnsureWritable(string path)
    {
        if (IsReadOnly) throw RemoteException.ReadOnly(path);
    }

    private void StartLocalCopy(VfsHandle handle)
    {
        string file = Path.Combine(Options.CacheDirectory, Guid.NewGuid().ToString("N") + ".part");
        handle.LocalPath = file;
        handle.Local = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 64 * 1024,
            FileOptions.RandomAccess);
    }

    private async Task EnsureLocalCopyAsync(VfsHandle handle, CancellationToken ct, bool download = true)
    {
        if (handle.Local is not null) return;
        if (download && handle.Item.Length > 0) await DownloadLocalCopyAsync(handle, ct).ConfigureAwait(false);
        else StartLocalCopy(handle);
    }

    /// <summary>Downloads the whole file into the local copy (protocols without random access, edits of existing files).</summary>
    private async Task DownloadLocalCopyAsync(VfsHandle handle, CancellationToken ct)
    {
        handle.ReadStream?.Dispose();
        handle.ReadStream = null;
        StartLocalCopy(handle);
        string path = handle.Path;
        var local = handle.Local!;
        try
        {
            await _session.ExecuteAsync(async (fs, t) =>
            {
                await using var remote = await fs.OpenReadAsync(path, 0, t).ConfigureAwait(false);
                await remote.CopyToAsync(local, 256 * 1024, t).ConfigureAwait(false);
            }, Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            await local.FlushAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            local.Dispose();
            try { File.Delete(handle.LocalPath!); } catch (IOException) { }
            handle.Local = null;
            handle.LocalPath = null;
            throw;
        }
    }

    private async Task UploadIfDirtyAsync(VfsHandle handle, CancellationToken ct)
    {
        if (!handle.Dirty || handle.Local is null) return;
        var local = handle.Local;
        await local.FlushAsync(ct).ConfigureAwait(false);
        string path = handle.Path;
        var mtime = handle.PendingWriteTimeUtc;
        try
        {
            await _session.ExecuteAsync(async (fs, t) =>
            {
                local.Position = 0;
                await fs.UploadAsync(path, local, mtime, null, t).ConfigureAwait(false);
            }, Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }
        catch (RemoteException ex)
        {
            SaveFailedUpload(handle, ex.Message);
            handle.Dirty = false;
            Invalidate(path);
            throw;
        }
        handle.Dirty = false;
        handle.Item = handle.Item with { Length = local.Length, LastWriteTimeUtc = mtime ?? DateTime.UtcNow };
        Invalidate(path);
    }

    private void SaveFailedUpload(VfsHandle handle, string error)
    {
        if (handle.Local is null) return;
        try
        {
            Directory.CreateDirectory(Options.FailedUploadsDirectory);
            string name = $"{DateTime.Now:yyyyMMdd-HHmmss} {SafeName(RemotePath.GetName(handle.Path))}";
            string target = Path.Combine(Options.FailedUploadsDirectory, name);
            handle.Local.Flush();
            handle.Local.Position = 0;
            using (var copy = File.Create(target)) handle.Local.CopyTo(copy);
            handle.Dirty = false;
            UploadFailed?.Invoke(this, new UploadFailure(handle.Path, target, error));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            UploadFailed?.Invoke(this, new UploadFailure(handle.Path, "", error + " " + ex.Message));
        }
    }

    private static string SafeName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name.Length == 0 ? "file" : name;
    }

    private static async Task<int> ReadFullyAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer[total..], ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    public void Dispose()
    {
        VfsHandle[] handles;
        lock (_openLock)
        {
            handles = [.. _open];
            _open.Clear();
        }
        foreach (var h in handles)
        {
            if (h.Dirty) SaveFailedUpload(h, "The drive was unmounted before the file was uploaded.");
            h.Dispose();
        }
        _listings.Clear();
    }

    private sealed record CachedListing(IReadOnlyList<RemoteItem> Items, DateTime Until);
}
