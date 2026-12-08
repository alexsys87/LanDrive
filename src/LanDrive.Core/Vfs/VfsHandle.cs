using LanDrive.Core.Remote;

namespace LanDrive.Core.Vfs;

/// <summary>An open file or directory of a <see cref="DriveVolume"/>.</summary>
public sealed class VfsHandle : IDisposable
{
    internal VfsHandle(string path, RemoteItem item)
    {
        Path = path;
        Item = item;
    }

    /// <summary>Remote path with the server's letter case; updated by renames.</summary>
    public string Path { get; internal set; }

    /// <summary>Snapshot of the remote item when opened (length and time change locally while writing).</summary>
    public RemoteItem Item { get; internal set; }

    public bool IsDirectory => Item.IsDirectory;

    internal SemaphoreSlim Lock { get; } = new(1, 1);

    /// <summary>Local copy (written or fully downloaded); when set, all reads and writes go to it.</summary>
    internal FileStream? Local { get; set; }
    internal string? LocalPath { get; set; }

    /// <summary>The local copy differs from the server and must be uploaded on flush/cleanup.</summary>
    internal bool Dirty { get; set; }
    internal DateTime? PendingWriteTimeUtc { get; set; }

    /// <summary>Sequential remote read stream and its position, reused while reads continue where they ended.</summary>
    internal Stream? ReadStream { get; set; }
    internal long ReadPosition { get; set; }

    internal bool Closed { get; set; }

    /// <summary>Created through the drive with background uploads: exists only locally until it is uploaded.</summary>
    internal bool IsNew { get; set; }

    /// <summary>Local data to read from instead of the server: a queued upload or the read cache.</summary>
    internal FileStream? Source { get; set; }
    internal bool SourceChecked { get; set; }

    /// <summary>Copy into the read cache collected while the file is read from its beginning.</summary>
    internal ReadCache.Fill? Fill { get; set; }
    internal int FillStarts { get; set; }

    /// <summary>Forgets the local read source (the content changed).</summary>
    internal void ResetSource()
    {
        Source?.Dispose();
        Source = null;
        SourceChecked = false;
        Fill?.Abort();
        Fill = null;
    }

    /// <summary>Current length: the local copy's while one exists.</summary>
    public long Length => Local?.Length ?? Item.Length;

    public DateTime LastWriteTimeUtc => PendingWriteTimeUtc ?? Item.LastWriteTimeUtc;

    public void Dispose()
    {
        ReadStream?.Dispose();
        ReadStream = null;
        ResetSource();
        Local?.Dispose();
        Local = null;
        if (LocalPath is not null)
        {
            try { File.Delete(LocalPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            LocalPath = null;
        }
        Lock.Dispose();
    }
}
