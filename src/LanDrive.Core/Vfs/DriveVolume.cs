using System.Collections.Concurrent;
using LanDrive.Core.Connections;
using LanDrive.Core.Remote;

namespace LanDrive.Core.Vfs;

/// <summary>
/// File-system semantics of a mounted drive on top of an <see cref="IRemoteSession"/>, independent of the
/// driver: case-insensitive path resolution, a short-lived folder cache (reused while offline), ranged reads with a
/// reusable stream, an optional on-disk read cache, and writes into a local copy that is uploaded when the file is
/// closed — right away, or in the background through an <see cref="BackgroundUploader"/>.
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
    private readonly BackgroundUploader? _uploads;
    private readonly ReadCache? _readCache;
    private (SpaceInfo Space, DateTime Until)? _space;
    private readonly ConcurrentDictionary<string, DateTime> _watched = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _pollWake = new(0);
    private readonly Task? _poller;
    private long _generation; // bumped by own changes: a listing fetched meanwhile is not compared

    public DriveVolume(IRemoteSession session, DriveVolumeOptions options)
    {
        _session = session;
        Options = options;
        Directory.CreateDirectory(options.CacheDirectory);
        foreach (var stale in Directory.EnumerateFiles(options.CacheDirectory, "*.part"))
        {
            try { File.Delete(stale); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        if (options.ReadCacheBytes > 0)
        {
            long maxFile = options.ReadCacheMaxFileBytes > 0 ? options.ReadCacheMaxFileBytes : options.ReadCacheBytes / 4;
            _readCache = new ReadCache(Path.Combine(options.CacheDirectory, "read"), options.ReadCacheBytes, maxFile);
        }
        if (options.BackgroundUploads)
        {
            _uploads = new BackgroundUploader(Path.Combine(options.CacheDirectory, "uploads"), session, options.UploadAttempts,
                options.UploadRetryDelay, options.UploadPollInterval)
            {
                Starting = _ => Interlocked.Increment(ref _generation),
                Uploaded = OnUploadedAsync,
                GivenUp = OnUploadGivenUpAsync,
            };
            _uploads.Changed += (_, _) => UploadsChanged?.Invoke(this, EventArgs.Empty);
        }
        if (options.ChangePollInterval > TimeSpan.Zero) _poller = Task.Run(() => PollAsync(_stop.Token));
    }

    public DriveVolumeOptions Options { get; }

    public bool IsOnline => _session.IsOnline;

    public bool IsReadOnly => Options.ReadOnly || (_session.IsOnline && !_session.Capabilities.HasFlag(RemoteCapabilities.Write));

    public event EventHandler<UploadFailure>? UploadFailed;

    /// <summary>
    /// Files or folders changed on the server in folders the drive has shown (raised from background threads, also
    /// while a file system operation runs: handlers must not call back into the drive synchronously).
    /// </summary>
    public event EventHandler<IReadOnlyList<DriveChange>>? ChangesDetected;

    /// <summary>Folders currently watched for changes on the server.</summary>
    public IReadOnlyCollection<string> WatchedFolders => [.. _watched.Keys];

    /// <summary>The background upload queue changed (a file was queued, uploaded or given up).</summary>
    public event EventHandler? UploadsChanged;

    /// <summary>Files waiting to be uploaded (empty without background uploads).</summary>
    public IReadOnlyList<PendingUpload> PendingUploads => _uploads?.Items ?? [];

    public int PendingUploadCount => _uploads?.Count ?? 0;

    public long PendingUploadBytes => _uploads?.TotalBytes ?? 0;

    /// <summary>The read cache, or null when it is off.</summary>
    public ReadCache? Cache => _readCache;

    /// <summary>Waits until every queued file has been uploaded (or given up).</summary>
    public Task WaitForUploadsAsync(CancellationToken ct = default) => _uploads?.WaitForEmptyAsync(ct) ?? Task.CompletedTask;

    /// <summary>The connection is back: start uploading without waiting for the next check.</summary>
    public void ResumeUploads() => _uploads?.Signal();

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
        if (_poller is not null) _watched[resolved.Path] = DateTime.UtcNow;
        return await ListMergedAsync(resolved.Path, ct).ConfigureAwait(false);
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
        var parts = path.TrimStart('/').Split('/');
        string current = RemotePath.Root;
        for (int i = 0; i < parts.Length; i++)
        {
            var listing = await ListMergedAsync(current, ct).ConfigureAwait(false);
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

    /// <summary>The server's listing (cached; while offline the last one known, however old).</summary>
    private async Task<IReadOnlyList<RemoteItem>> ListActualAsync(string path, CancellationToken ct)
    {
        if (_listings.TryGetValue(path, out var cached) && (cached.Until > DateTime.UtcNow || !_session.IsOnline)) return cached.Items;
        if (!_session.IsOnline) throw RemoteException.Offline();
        long generation = Interlocked.Read(ref _generation);
        var items = await _session.ExecuteAsync((fs, t) => fs.ListAsync(path, t), null, ct).ConfigureAwait(false);
        _listings[path] = new CachedListing(items, DateTime.UtcNow + Options.DirectoryCacheTtl);
        if (cached is not null && generation == Interlocked.Read(ref _generation)) Report(path, cached.Items, items);
        return items;
    }

    /// <summary>Lists a folder on the server now (whatever the cache says) and reports what changed.</summary>
    private async Task RefreshListingAsync(string path, CancellationToken ct)
    {
        long generation = Interlocked.Read(ref _generation);
        _listings.TryGetValue(path, out var cached);
        var items = await _session.ExecuteAsync((fs, t) => fs.ListAsync(path, t), null, ct).ConfigureAwait(false);
        if (generation != Interlocked.Read(ref _generation)) return; // changed by the drive meanwhile
        _listings[path] = new CachedListing(items, DateTime.UtcNow + Options.DirectoryCacheTtl);
        if (cached is not null) Report(path, cached.Items, items);
    }

    /// <summary>Compares two listings of a folder and raises <see cref="ChangesDetected"/>.</summary>
    private void Report(string directory, IReadOnlyList<RemoteItem> before, IReadOnlyList<RemoteItem> after)
    {
        if (ChangesDetected is not { } handler || ReferenceEquals(before, after)) return;
        var old = new Dictionary<string, RemoteItem>(StringComparer.Ordinal);
        foreach (var item in before) old.TryAdd(item.Name, item);
        var changes = new List<DriveChange>();
        foreach (var item in after)
        {
            string path = RemotePath.Combine(directory, item.Name);
            if (!old.Remove(item.Name, out var previous))
            {
                changes.Add(new DriveChange(path, DriveChangeKind.Added, item.IsDirectory));
            }
            else if (previous.IsDirectory != item.IsDirectory)
            {
                changes.Add(new DriveChange(path, DriveChangeKind.Removed, previous.IsDirectory));
                changes.Add(new DriveChange(path, DriveChangeKind.Added, item.IsDirectory));
            }
            else if (!item.IsDirectory && (previous.Length != item.Length || previous.LastWriteTimeUtc != item.LastWriteTimeUtc))
            {
                changes.Add(new DriveChange(path, DriveChangeKind.Modified, false));
            }
        }
        foreach (var gone in old.Values) changes.Add(new DriveChange(RemotePath.Combine(directory, gone.Name), DriveChangeKind.Removed, gone.IsDirectory));
        if (changes.Count == 0) return;
        foreach (var change in changes.Where(c => c.Kind != DriveChangeKind.Added))
        {
            _readCache?.Remove(change.Path);
            if (change.IsDirectory || change.Kind == DriveChangeKind.Removed)
            {
                foreach (var key in _listings.Keys)
                    if (RemotePath.IsSameOrInside(key, change.Path)) _listings.TryRemove(key, out _);
            }
        }
        handler(this, changes);
    }

    /// <summary>Looks for changes on the server now (the connection came back).</summary>
    public void CheckForChanges()
    {
        if (_poller is not null && _pollWake.CurrentCount == 0) _pollWake.Release();
    }

    /// <summary>
    /// Something at <paramref name="path"/> was changed past the drive (the file browser): forget what is cached
    /// below it and list its folder again, so that Explorer hears about it.
    /// </summary>
    public async Task ChangedOutsideAsync(string path, CancellationToken ct = default)
    {
        path = RemotePath.Normalize(path);
        string parent = RemotePath.GetParent(path);
        foreach (var key in _listings.Keys)
            if (key != parent && RemotePath.IsSameOrInside(key, path)) _listings.TryRemove(key, out _);
        _readCache?.Remove(path);
        _space = null;
        if (!_session.IsOnline) return;
        try { await RefreshListingAsync(parent, ct).ConfigureAwait(false); }
        catch (RemoteException) { _listings.TryRemove(parent, out _); }
    }

    private async Task PollAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _pollWake.WaitAsync(Options.ChangePollInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (!_session.IsOnline) continue;
            var cutoff = DateTime.UtcNow - Options.WatchWindow;
            foreach (var (path, seen) in _watched)
                if (seen < cutoff) _watched.TryRemove(path, out _);
            var folders = _watched.OrderByDescending(kv => kv.Value).Take(Math.Max(1, Options.WatchedFolderLimit)).Select(kv => kv.Key).ToList();
            foreach (var folder in folders)
            {
                if (ct.IsCancellationRequested || !_session.IsOnline) break;
                try
                {
                    await RefreshListingAsync(folder, ct).ConfigureAwait(false);
                }
                catch (RemoteException ex) when (ex.Error == RemoteError.NotFound)
                {
                    _watched.TryRemove(folder, out _); // reported by its parent's listing
                }
                catch (RemoteException ex) when (ex.IsConnectionProblem)
                {
                    break;
                }
                catch (RemoteException)
                {
                    // Access denied and the like: try again next time.
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>The server's listing with files that exist only locally so far: queued uploads and new open files.</summary>
    private async Task<IReadOnlyList<RemoteItem>> ListMergedAsync(string path, CancellationToken ct) =>
        Overlay(path, await ListActualAsync(path, ct).ConfigureAwait(false));

    private IReadOnlyList<RemoteItem> Overlay(string directory, IReadOnlyList<RemoteItem> items)
    {
        if (_uploads is null) return items;
        var pending = _uploads.InDirectory(directory);
        List<VfsHandle> created;
        lock (_openLock)
            created = [.. _open.Where(h => h.IsNew && h.Local is not null && !h.Closed && RemotePath.GetParent(h.Path) == directory)];
        if (pending.Count == 0 && created.Count == 0) return items;

        var result = new List<RemoteItem>(items);
        void Put(string name, long length, DateTime modified)
        {
            int i = result.FindIndex(x => x.Name == name);
            if (i < 0) result.Add(new RemoteItem(name, false, length, modified));
            else if (!result[i].IsDirectory) result[i] = result[i] with { Length = length, LastWriteTimeUtc = modified };
        }
        foreach (var p in pending) Put(RemotePath.GetName(p.RemotePath), p.Length, p.LastWriteTimeUtc ?? p.QueuedUtc);
        foreach (var h in created) Put(RemotePath.GetName(h.Path), h.Length, h.LastWriteTimeUtc);
        return result;
    }

    /// <summary>The file exists on the server (not only in the upload queue).</summary>
    private async Task<bool> ExistsOnServerAsync(string path, CancellationToken ct)
    {
        var listing = await ListActualAsync(RemotePath.GetParent(path), ct).ConfigureAwait(false);
        string name = RemotePath.GetName(path);
        return listing.Any(i => i.Name == name);
    }

    /// <summary>Forgets cached listings of <paramref name="path"/>'s parent (and of the path itself and below).</summary>
    public void Invalidate(string path)
    {
        Interlocked.Increment(ref _generation);
        path = RemotePath.Normalize(path);
        _listings.TryRemove(RemotePath.GetParent(path), out _);
        foreach (var key in _listings.Keys)
            if (RemotePath.IsSameOrInside(key, path)) _listings.TryRemove(key, out _);
        _space = null;
    }

    public void InvalidateAll()
    {
        Interlocked.Increment(ref _generation);
        _listings.Clear();
    }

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
        Interlocked.Increment(ref _generation);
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

        if (_uploads is not null)
        {
            // Exists locally until it is closed and uploaded; works while the server is away.
            var created = new VfsHandle(actual, new RemoteItem(name, false, 0, now)) { IsNew = true, Dirty = true };
            StartLocalCopy(created);
            return Track(created);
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
                await DeleteAsync(handle, ct).ConfigureAwait(false);
                return;
            }
            if (_uploads is not null) Enqueue(handle);
            else await UploadIfDirtyAsync(handle, ct).ConfigureAwait(false);
        }
        finally
        {
            handle.Lock.Release();
        }
    }

    private async Task DeleteAsync(VfsHandle handle, CancellationToken ct)
    {
        EnsureWritable(handle.Path);
        Interlocked.Increment(ref _generation);
        string path = handle.Path;
        if (_uploads is not null)
        {
            _uploads.Remove(path);
            await _uploads.WaitForUploadAsync(path, ct).ConfigureAwait(false);
        }
        bool onServer = handle.IsDirectory || (!handle.IsNew && await ExistsOnServerAsync(path, ct).ConfigureAwait(false));
        if (onServer)
        {
            if (handle.IsDirectory)
                await _session.ExecuteAsync((fs, t) => fs.DeleteDirectoryAsync(path, t), null, ct).ConfigureAwait(false);
            else
                await _session.ExecuteAsync((fs, t) => fs.DeleteFileAsync(path, t), null, ct).ConfigureAwait(false);
            Invalidate(path);
        }
        _readCache?.Remove(path);
        handle.Dirty = false;
        handle.IsNew = false;
    }

    /// <summary>Releases the handle and its local copy. Never throws.</summary>
    public void Close(VfsHandle handle)
    {
        lock (_openLock)
        {
            handle.Closed = true;
            _open.Remove(handle);
        }
        if (handle.Dirty)
        {
            // Paging writes after cleanup (memory-mapped files) or a cleanup that failed.
            if (_uploads is not null) Enqueue(handle);
            else SaveFailedUpload(handle, "The file was closed before its changes could be uploaded.");
        }
        handle.Dispose();
    }

    public async Task FlushAsync(VfsHandle handle, CancellationToken ct = default)
    {
        await handle.Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_uploads is not null)
            {
                // The local copy is the safe place until the file is closed and queued.
                if (handle.Local is { } local) await local.FlushAsync(ct).ConfigureAwait(false);
            }
            else
            {
                await UploadIfDirtyAsync(handle, ct).ConfigureAwait(false);
            }
        }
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
            if (handle.Local is null && !handle.SourceChecked)
            {
                handle.SourceChecked = true;
                handle.Source = OpenLocalSource(handle);
            }
            if (handle.Local is null && handle.Source is { } source)
            {
                source.Position = offset;
                return await ReadFullyAsync(source, buffer, ct).ConfigureAwait(false);
            }
            if (handle.Local is null && !_session.Capabilities.HasFlag(RemoteCapabilities.RandomAccessRead) && offset != handle.ReadPosition)
                await DownloadLocalCopyAsync(handle, cache: true, ct).ConfigureAwait(false);

            if (handle.Local is { } local)
            {
                local.Position = offset;
                return await ReadFullyAsync(local, buffer, ct).ConfigureAwait(false);
            }

            if (offset == 0 && _readCache is not null && handle.Fill is not { IsActive: true } && handle.FillStarts < 2)
            {
                handle.FillStarts++;
                handle.Fill = _readCache.BeginFill(handle.Path, handle.Item);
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
            handle.Fill?.Append(offset, buffer.Span[..read]);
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
        string path = handle.Path;
        if (!handle.IsDirectory)
        {
            // A file that exists only in the upload queue can be deleted offline; one on the server cannot.
            if (!_session.IsOnline && !handle.IsNew && await ExistsOnServerAsync(path, ct).ConfigureAwait(false))
                throw RemoteException.Offline();
            return;
        }
        var items = Overlay(path, await _session.ExecuteAsync((fs, t) => fs.ListAsync(path, t), null, ct).ConfigureAwait(false));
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
        bool replacing = false;
        if (!sameItem)
        {
            var existing = Find(await ListMergedAsync(toParent, ct).ConfigureAwait(false), RemotePath.GetName(to));
            if (existing is not null)
            {
                if (!replace) throw new RemoteException(RemoteError.AlreadyExists, $"Already exists: {toPath}");
                if (existing.IsDirectory) throw new RemoteException(RemoteError.AccessDenied, $"Cannot replace a folder: {toPath}");
                to = RemotePath.Combine(toParent, existing.Name);
                replacing = true;
            }
        }

        if (_uploads is null)
        {
            await MoveAsync(from, to, replace && !sameItem, replacing: false, onServer: true, ct).ConfigureAwait(false);
        }
        else
        {
            using var holdFrom = await _uploads.HoldAsync(from, ct).ConfigureAwait(false);
            using var holdTo = await _uploads.HoldAsync(to, ct).ConfigureAwait(false);
            bool onServer = item.IsDirectory || await ExistsOnServerAsync(from, ct).ConfigureAwait(false);
            await MoveAsync(from, to, replace && !sameItem, replacing, onServer, ct).ConfigureAwait(false);
        }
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

    private async Task MoveAsync(string from, string to, bool overwrite, bool replacing, bool onServer, CancellationToken ct)
    {
        Interlocked.Increment(ref _generation);
        if (onServer)
        {
            await _session.ExecuteAsync((fs, t) => fs.MoveAsync(from, to, overwrite, t), null, ct).ConfigureAwait(false);
            Invalidate(from);
            Invalidate(to);
        }
        else if (replacing && _session.IsOnline && await ExistsOnServerAsync(to, ct).ConfigureAwait(false))
        {
            // The queued file will overwrite it; remove the old one now so that nobody sees it under the new name.
            await _session.ExecuteAsync((fs, t) => fs.DeleteFileAsync(to, t), null, ct).ConfigureAwait(false);
            Invalidate(to);
        }
        if (_uploads is not null)
        {
            if (replacing) _uploads.Remove(to); // an older queued version of the replaced file
            _uploads.Rename(from, to);
        }
        _readCache?.Remove(from);
        _readCache?.Remove(to);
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
        if (download && handle.Item.Length > 0) await DownloadLocalCopyAsync(handle, cache: false, ct).ConfigureAwait(false);
        else StartLocalCopy(handle);
        handle.ResetSource();
    }

    /// <summary>A queued upload or a matching read-cache copy of the file, or null.</summary>
    private FileStream? OpenLocalSource(VfsHandle handle)
    {
        if (_uploads?.Find(handle.Path) is { } pending)
        {
            try
            {
                return new FileStream(_uploads.DataPath(pending), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    64 * 1024, FileOptions.RandomAccess);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Uploaded meanwhile (and possibly moved into the read cache).
            }
        }
        return _readCache?.TryOpen(handle.Path, handle.Item);
    }

    /// <summary>
    /// Fills the local copy with the whole file (protocols without random access, edits of existing files): from a
    /// queued upload or the read cache when possible, otherwise downloaded.
    /// </summary>
    private async Task DownloadLocalCopyAsync(VfsHandle handle, bool cache, CancellationToken ct)
    {
        handle.ReadStream?.Dispose();
        handle.ReadStream = null;
        StartLocalCopy(handle);
        string path = handle.Path;
        var local = handle.Local!;
        try
        {
            var source = handle.Source ?? OpenLocalSource(handle);
            if (source is not null)
            {
                await using (source.ConfigureAwait(false))
                {
                    source.Position = 0;
                    await source.CopyToAsync(local, 256 * 1024, ct).ConfigureAwait(false);
                }
                handle.Source = null;
                handle.SourceChecked = true;
            }
            else
            {
                await _session.ExecuteAsync(async (fs, t) =>
                {
                    await using var remote = await fs.OpenReadAsync(path, 0, t).ConfigureAwait(false);
                    await remote.CopyToAsync(local, 256 * 1024, t).ConfigureAwait(false);
                }, Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                if (cache) _readCache?.Store(path, local, handle.Item);
            }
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

    /// <summary>Moves a changed local copy into the upload queue (the handle reads the queued data from now on).</summary>
    private void Enqueue(VfsHandle handle)
    {
        if (!handle.Dirty || handle.Local is null || handle.LocalPath is null) return;
        var local = handle.Local;
        string file = handle.LocalPath;
        try
        {
            local.Flush();
            long length = local.Length;
            local.Dispose();
            handle.Local = null;
            _uploads!.Enqueue(file, handle.Path, handle.PendingWriteTimeUtc);
            handle.LocalPath = null;
            handle.Dirty = false;
            handle.IsNew = false;
            handle.Item = handle.Item with { Length = length, LastWriteTimeUtc = handle.PendingWriteTimeUtc ?? DateTime.UtcNow };
            handle.ResetSource();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SaveFailedCopy(handle.Path, file, ex.Message);
            handle.Dirty = false;
        }
    }

    private async Task OnUploadedAsync(PendingUpload item, string file)
    {
        Invalidate(item.RemotePath);
        if (_readCache is null) return;
        var listing = await ListActualAsync(RemotePath.GetParent(item.RemotePath), CancellationToken.None).ConfigureAwait(false);
        string name = RemotePath.GetName(item.RemotePath);
        if (listing.FirstOrDefault(i => i.Name == name) is { IsDirectory: false } uploaded) _readCache.Adopt(item.RemotePath, file, uploaded);
    }

    private Task OnUploadGivenUpAsync(PendingUpload item, string file)
    {
        SaveFailedCopy(item.RemotePath, file, item.LastError ?? "The server rejected the file.");
        Invalidate(item.RemotePath);
        return Task.CompletedTask;
    }

    private async Task UploadIfDirtyAsync(VfsHandle handle, CancellationToken ct)
    {
        if (!handle.Dirty || handle.Local is null) return;
        Interlocked.Increment(ref _generation);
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

    private void SaveFailedCopy(string remotePath, string file, string error)
    {
        try
        {
            Directory.CreateDirectory(Options.FailedUploadsDirectory);
            string target = Path.Combine(Options.FailedUploadsDirectory, $"{DateTime.Now:yyyyMMdd-HHmmss} {SafeName(RemotePath.GetName(remotePath))}");
            File.Copy(file, target, overwrite: true);
            UploadFailed?.Invoke(this, new UploadFailure(remotePath, target, error));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            UploadFailed?.Invoke(this, new UploadFailure(remotePath, "", error + " " + ex.Message));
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
            if (h.Dirty)
            {
                if (_uploads is not null) Enqueue(h);
                else SaveFailedUpload(h, "The drive was unmounted before the file was uploaded.");
            }
            h.Dispose();
        }
        _uploads?.Dispose(); // an upload in progress stays queued and continues next time
        _stop.Cancel();
        try { _poller?.Wait(TimeSpan.FromSeconds(5)); }
        catch (AggregateException) { }
        _stop.Dispose();
        _pollWake.Dispose();
        _listings.Clear();
    }

    private sealed record CachedListing(IReadOnlyList<RemoteItem> Items, DateTime Until);
}
