using System.Text.Json;
using LanDrive.Core.Connections;
using LanDrive.Core.Remote;

namespace LanDrive.Core.Vfs;

/// <summary>A file written through the drive and waiting to be sent to the server.</summary>
public sealed record PendingUpload(string Id, string RemotePath, long Length, DateTime? LastWriteTimeUtc, DateTime QueuedUtc)
{
    public string RemotePath { get; set; } = RemotePath;
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public DateTime NextAttemptUtc { get; set; }
}

/// <summary>
/// Write-back of the drive: closed files are moved here at once (the program that saved them does not wait for the
/// network) and a worker uploads them one by one. While the server is away they wait; on other errors they are retried
/// with growing pauses and finally saved to the failed-uploads folder. The queue lives on disk and survives restarts.
/// </summary>
public sealed class BackgroundUploader : IDisposable
{
    private static readonly JsonSerializerOptions Json = new();
    private readonly object _lock = new();
    private readonly List<PendingUpload> _items = [];
    private readonly IRemoteSession _session;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly Task _worker;
    private PendingUpload? _current;
    private CancellationTokenSource? _currentCts;
    private bool _currentRemoved;
    private readonly List<string> _held = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public BackgroundUploader(string folder, IRemoteSession session, int maxAttempts = 5, TimeSpan? retryDelay = null, TimeSpan? pollInterval = null)
    {
        Folder = folder;
        _session = session;
        MaxAttempts = maxAttempts;
        RetryDelay = retryDelay ?? TimeSpan.FromSeconds(30);
        PollInterval = pollInterval ?? TimeSpan.FromSeconds(2);
        Directory.CreateDirectory(folder);
        foreach (var meta in Directory.EnumerateFiles(folder, "*.json"))
        {
            try
            {
                var item = JsonSerializer.Deserialize<PendingUpload>(File.ReadAllText(meta), Json);
                if (item is not null && File.Exists(DataPath(item))) _items.Add(item);
                else TryDelete(meta);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                TryDelete(meta);
            }
        }
        _items.Sort((a, b) => a.QueuedUtc.CompareTo(b.QueuedUtc));
        _worker = Task.Run(RunAsync);
    }

    public string Folder { get; }
    public int MaxAttempts { get; }
    public TimeSpan RetryDelay { get; }
    public TimeSpan PollInterval { get; }

    /// <summary>Called right before a file is sent.</summary>
    public Action<PendingUpload>? Starting { get; set; }

    /// <summary>Called after a successful upload, before the data file is deleted (it may be moved away, e.g. into the read cache).</summary>
    public Func<PendingUpload, string, Task>? Uploaded { get; set; }

    /// <summary>Called when a file is given up after <see cref="MaxAttempts"/>; the data file is still there.</summary>
    public Func<PendingUpload, string, Task>? GivenUp { get; set; }

    /// <summary>The queue changed (added, uploaded, failed).</summary>
    public event EventHandler? Changed;

    public IReadOnlyList<PendingUpload> Items { get { lock (_lock) return [.. _items]; } }

    public int Count { get { lock (_lock) return _items.Count; } }

    public long TotalBytes { get { lock (_lock) return _items.Sum(i => i.Length); } }

    public string DataPath(PendingUpload item) => Path.Combine(Folder, item.Id + ".data");
    private string MetaPath(PendingUpload item) => Path.Combine(Folder, item.Id + ".json");

    /// <summary>
    /// Queues <paramref name="file"/> (moved into the queue) for <paramref name="remotePath"/>. A newer version replaces
    /// an older one that has not started uploading.
    /// </summary>
    public PendingUpload Enqueue(string file, string remotePath, DateTime? lastWriteTimeUtc)
    {
        var item = new PendingUpload(Guid.NewGuid().ToString("N"), remotePath, new FileInfo(file).Length, lastWriteTimeUtc, DateTime.UtcNow);
        File.Move(file, DataPath(item));
        lock (_lock)
        {
            foreach (var old in _items.Where(i => i != _current && i.RemotePath == remotePath).ToList()) Drop(old);
            _items.Add(item);
            Save(item);
        }
        Signal();
        return item;
    }

    /// <summary>The newest queued version of a file (the one readers must see), or null.</summary>
    public PendingUpload? Find(string remotePath)
    {
        lock (_lock) return _items.LastOrDefault(i => i.RemotePath == remotePath);
    }

    /// <summary>Queued files directly inside <paramref name="directory"/>.</summary>
    public IReadOnlyList<PendingUpload> InDirectory(string directory)
    {
        lock (_lock) return [.. _items.Where(i => RemotePath.GetParent(i.RemotePath) == directory)];
    }

    /// <summary>
    /// Forgets queued files at or below <paramref name="path"/> (they were deleted or replaced). An upload in progress
    /// is cancelled; wait for it with <see cref="WaitForUploadAsync"/> before deleting a partly written file.
    /// </summary>
    public void Remove(string path)
    {
        lock (_lock)
        {
            foreach (var item in _items.Where(i => RemotePath.IsSameOrInside(i.RemotePath, path)).ToList())
            {
                if (item == _current)
                {
                    _currentRemoved = true;
                    _currentCts?.Cancel();
                }
                else
                {
                    Drop(item);
                }
            }
        }
        RaiseChanged();
    }

    /// <summary>Points queued files at or below <paramref name="from"/> to <paramref name="to"/> (renamed before upload).</summary>
    public void Rename(string from, string to)
    {
        lock (_lock)
        {
            foreach (var item in _items.Where(i => i != _current))
            {
                if (item.RemotePath == from) item.RemotePath = to;
                else if (item.RemotePath.StartsWith(from + "/", StringComparison.Ordinal)) item.RemotePath = to + item.RemotePath[from.Length..];
                else continue;
                Save(item);
            }
        }
    }

    /// <summary>True while a file at or below <paramref name="path"/> is being uploaded.</summary>
    public bool IsUploading(string path)
    {
        lock (_lock) return _current is { } c && RemotePath.IsSameOrInside(c.RemotePath, path);
    }

    /// <summary>
    /// Keeps the worker away from files at or below <paramref name="path"/> until the result is disposed, after the
    /// upload in progress there (if any) has finished — for renames, which must not race with an upload.
    /// </summary>
    public async Task<IDisposable> HoldAsync(string path, CancellationToken ct)
    {
        lock (_lock) _held.Add(path);
        var hold = new Hold(this, path);
        try
        {
            await WaitForUploadAsync(path, ct).ConfigureAwait(false);
        }
        catch
        {
            hold.Dispose();
            throw;
        }
        return hold;
    }

    private sealed class Hold(BackgroundUploader owner, string path) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (owner._lock) owner._held.Remove(path);
            owner.Signal();
        }
    }

    /// <summary>Waits until the upload in progress at or below <paramref name="path"/> (if any) has finished.</summary>
    public async Task WaitForUploadAsync(string path, CancellationToken ct)
    {
        while (IsUploading(path))
        {
            Task changed;
            lock (_lock) changed = _changed.Task;
            if (!IsUploading(path)) return;
            await changed.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Waits until the queue is empty (tests, unmount with "upload first").</summary>
    public async Task WaitForEmptyAsync(CancellationToken ct)
    {
        while (Count > 0)
        {
            Task changed;
            lock (_lock) changed = _changed.Task;
            if (Count == 0) return;
            Signal();
            await changed.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Wakes the worker (the connection came back).</summary>
    public void Signal()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    private async Task RunAsync()
    {
        var ct = _stop.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(PollInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            while (!ct.IsCancellationRequested && _session.IsOnline && Next() is { } item)
            {
                if (!await UploadAsync(item, ct).ConfigureAwait(false)) break;
            }
        }
    }

    private PendingUpload? Next()
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            _current = _items.FirstOrDefault(i => i.NextAttemptUtc <= now && !_held.Any(h => RemotePath.IsSameOrInside(i.RemotePath, h)));
            _currentRemoved = false;
            return _current;
        }
    }

    /// <summary>Uploads one file; false if the connection is gone (stop until it is back).</summary>
    private async Task<bool> UploadAsync(PendingUpload item, CancellationToken ct)
    {
        string path = item.RemotePath;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_lock) _currentCts = cts;
        Starting?.Invoke(item);
        try
        {
            await _session.ExecuteAsync(async (fs, t) =>
            {
                await using var stream = new FileStream(DataPath(item), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    128 * 1024, FileOptions.SequentialScan | FileOptions.Asynchronous);
                await fs.UploadAsync(path, stream, item.LastWriteTimeUtc, null, t).ConfigureAwait(false);
            }, Timeout.InfiniteTimeSpan, cts.Token).ConfigureAwait(false);
        }
        catch (Exception) when (Removed())
        {
            Finish(item, remove: true); // deleted while uploading
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Finish(item, remove: false);
            return false;
        }
        catch (RemoteException ex) when (ex.IsConnectionProblem)
        {
            item.LastError = ex.Message;
            Finish(item, remove: false);
            return false; // waits for the connection; not counted as an attempt
        }
        catch (Exception ex) when (ex is RemoteException or IOException or UnauthorizedAccessException)
        {
            item.Attempts++;
            item.LastError = ex.Message;
            if (item.Attempts >= MaxAttempts)
            {
                if (GivenUp is { } givenUp)
                {
                    try { await givenUp(item, DataPath(item)).ConfigureAwait(false); }
                    catch (Exception callbackError) when (callbackError is IOException or UnauthorizedAccessException) { }
                }
                Finish(item, remove: true);
            }
            else
            {
                item.NextAttemptUtc = DateTime.UtcNow + RetryDelay * Math.Pow(2, item.Attempts - 1);
                lock (_lock) Save(item);
                Finish(item, remove: false);
            }
            return true;
        }

        if (Uploaded is { } uploaded && !Removed())
        {
            try { await uploaded(item, DataPath(item)).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RemoteException) { }
        }
        Finish(item, remove: true);
        return true;
    }

    private bool Removed()
    {
        lock (_lock) return _currentRemoved;
    }

    private void Finish(PendingUpload item, bool remove)
    {
        lock (_lock)
        {
            if (remove) Drop(item);
            _current = null;
            _currentCts = null;
            _currentRemoved = false;
        }
        RaiseChanged();
    }

    private void Drop(PendingUpload item)
    {
        _items.Remove(item);
        TryDelete(MetaPath(item));
        TryDelete(DataPath(item));
    }

    private void Save(PendingUpload item)
    {
        try { File.WriteAllText(MetaPath(item), JsonSerializer.Serialize(item, Json)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void RaiseChanged()
    {
        TaskCompletionSource old;
        lock (_lock)
        {
            old = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        old.TrySetResult();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _worker.Wait(TimeSpan.FromSeconds(10)); }
        catch (AggregateException) { }
        _stop.Dispose();
        _wake.Dispose();
    }
}
