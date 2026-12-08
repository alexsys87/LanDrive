using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LanDrive.Core.Remote;

namespace LanDrive.Core.Vfs;

/// <summary>
/// Whole files kept on the local disk after they were read completely or uploaded, so that opening them again (and
/// reading them while the server is away) needs no network. An entry is used only while the server reports the same
/// length and modification time. Least recently used files are removed above the size limit.
/// </summary>
public sealed class ReadCache
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public ReadCache(string folder, long maxBytes, long maxFileBytes)
    {
        Folder = folder;
        MaxBytes = maxBytes;
        MaxFileBytes = Math.Min(maxFileBytes, maxBytes);
        Directory.CreateDirectory(folder);
        foreach (var part in Directory.EnumerateFiles(folder, "*.part")) TryDelete(part);
        foreach (var meta in Directory.EnumerateFiles(folder, "*.json"))
        {
            try
            {
                var entry = JsonSerializer.Deserialize<Entry>(File.ReadAllText(meta), Json);
                if (entry is not null && File.Exists(DataPath(entry.Id))) _entries[entry.Path] = entry;
                else TryDelete(meta);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                TryDelete(meta);
            }
        }
        foreach (var data in Directory.EnumerateFiles(folder, "*.data"))
            if (!_entries.Values.Any(e => DataPath(e.Id) == data)) TryDelete(data);
        Evict();
    }

    public string Folder { get; }
    public long MaxBytes { get; }

    /// <summary>Larger files are not cached (default: a quarter of the cache).</summary>
    public long MaxFileBytes { get; }

    public long TotalBytes { get { lock (_lock) return _entries.Values.Sum(e => e.Length); } }
    public int Count { get { lock (_lock) return _entries.Count; } }

    private string DataPath(string id) => Path.Combine(Folder, id + ".data");
    private string MetaPath(string id) => Path.Combine(Folder, id + ".json");

    private static string IdOf(string path) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..32].ToLowerInvariant();

    /// <summary>Same file on the server: same length and (protocols round times) modification time within 2 s.</summary>
    internal static bool Matches(Entry entry, RemoteItem item) =>
        !item.IsDirectory && entry.Length == item.Length && Math.Abs((entry.ModifiedUtc - item.LastWriteTimeUtc).TotalSeconds) <= 2;

    /// <summary>Opens the cached copy if it still matches <paramref name="item"/>.</summary>
    public FileStream? TryOpen(string path, RemoteItem item)
    {
        Entry? entry;
        lock (_lock)
        {
            if (!_entries.TryGetValue(path, out entry)) return null;
            if (!Matches(entry, item))
            {
                RemoveEntry(entry);
                return null;
            }
            entry.LastAccessUtc = DateTime.UtcNow;
        }
        try
        {
            var stream = new FileStream(DataPath(entry.Id), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                FileOptions.RandomAccess);
            if (stream.Length != entry.Length)
            {
                stream.Dispose();
                lock (_lock) RemoveEntry(entry);
                return null;
            }
            SaveMeta(entry);
            return stream;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_lock) RemoveEntry(entry);
            return null;
        }
    }

    /// <summary>The cached entry of a path (whatever the server says now) — for reading while offline.</summary>
    public bool Contains(string path) { lock (_lock) return _entries.ContainsKey(path); }

    /// <summary>Starts collecting a file read sequentially from its beginning; null if it is too big to cache.</summary>
    public Fill? BeginFill(string path, RemoteItem item)
    {
        if (item.IsDirectory || item.Length > MaxFileBytes) return null;
        string id = IdOf(path);
        string partial = Path.Combine(Folder, $"{id}.{Guid.NewGuid():N}.part");
        try
        {
            return new Fill(this, path, item, partial,
                new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Takes over a complete local file (an uploaded one) as the cached copy of <paramref name="item"/>.</summary>
    public bool Adopt(string path, string file, RemoteItem item)
    {
        if (item.IsDirectory || item.Length > MaxFileBytes) return false;
        try
        {
            if (new FileInfo(file).Length != item.Length) return false;
            Commit(path, item, file);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Copies <paramref name="content"/> (from its start) as the cached copy of <paramref name="item"/>.</summary>
    public bool Store(string path, Stream content, RemoteItem item)
    {
        if (item.IsDirectory || item.Length > MaxFileBytes) return false;
        string partial = Path.Combine(Folder, $"{IdOf(path)}.{Guid.NewGuid():N}.part");
        try
        {
            using (var target = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan))
            {
                content.Position = 0;
                content.CopyTo(target);
            }
            if (new FileInfo(partial).Length != item.Length)
            {
                TryDelete(partial);
                return false;
            }
            Commit(path, item, partial);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(partial);
            return false;
        }
    }

    private void Commit(string path, RemoteItem item, string file)
    {
        string id = IdOf(path);
        lock (_lock)
        {
            if (_entries.TryGetValue(path, out var old)) RemoveEntry(old);
            File.Move(file, DataPath(id), overwrite: true);
            var entry = new Entry(id, path, item.Length, item.LastWriteTimeUtc) { LastAccessUtc = DateTime.UtcNow };
            _entries[path] = entry;
            SaveMeta(entry);
        }
        Evict();
    }

    /// <summary>Forgets <paramref name="path"/> and everything below it (deleted or renamed on the server).</summary>
    public void Remove(string path)
    {
        lock (_lock)
        {
            foreach (var entry in _entries.Values.Where(e => RemotePath.IsSameOrInside(e.Path, path)).ToList()) RemoveEntry(entry);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            foreach (var entry in _entries.Values.ToList()) RemoveEntry(entry);
        }
    }

    private void Evict()
    {
        lock (_lock)
        {
            long total = _entries.Values.Sum(e => e.Length);
            foreach (var entry in _entries.Values.OrderBy(e => e.LastAccessUtc).ToList())
            {
                if (total <= MaxBytes) break;
                total -= entry.Length;
                RemoveEntry(entry);
            }
        }
    }

    private void RemoveEntry(Entry entry)
    {
        _entries.Remove(entry.Path);
        TryDelete(MetaPath(entry.Id));
        TryDelete(DataPath(entry.Id));
    }

    private void SaveMeta(Entry entry)
    {
        try { File.WriteAllText(MetaPath(entry.Id), JsonSerializer.Serialize(entry, Json)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    internal sealed record Entry(string Id, string Path, long Length, DateTime ModifiedUtc)
    {
        public DateTime LastAccessUtc { get; set; }
    }

    /// <summary>A file being cached while it is read; committed when every byte arrived in order.</summary>
    public sealed class Fill : IDisposable
    {
        private readonly ReadCache _cache;
        private readonly string _path;
        private readonly RemoteItem _item;
        private readonly string _file;
        private FileStream? _stream;

        internal Fill(ReadCache cache, string path, RemoteItem item, string file, FileStream stream)
        {
            _cache = cache;
            _path = path;
            _item = item;
            _file = file;
            _stream = stream;
        }

        /// <summary>Bytes collected so far; data is accepted only at this offset.</summary>
        public long Position => _stream?.Position ?? -1;

        public bool IsActive => _stream is not null;

        /// <summary>Appends data read at <paramref name="offset"/>; a gap or overlap abandons the fill.</summary>
        public void Append(long offset, ReadOnlySpan<byte> data)
        {
            if (_stream is null) return;
            if (offset != _stream.Position)
            {
                Abort();
                return;
            }
            try
            {
                _stream.Write(data);
                if (_stream.Position == _item.Length) Complete();
            }
            catch (IOException)
            {
                Abort();
            }
        }

        private void Complete()
        {
            var stream = _stream!;
            _stream = null;
            stream.Dispose();
            try { _cache.Commit(_path, _item, _file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { TryDelete(_file); }
        }

        public void Abort()
        {
            if (_stream is null) return;
            _stream.Dispose();
            _stream = null;
            TryDelete(_file);
        }

        public void Dispose() => Abort();
    }
}
