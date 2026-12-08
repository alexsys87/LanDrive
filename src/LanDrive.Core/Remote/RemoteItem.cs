namespace LanDrive.Core.Remote;

/// <summary>A file or directory on a remote server.</summary>
public sealed record RemoteItem(string Name, bool IsDirectory, long Length, DateTime LastWriteTimeUtc)
{
    /// <summary>The server reports that the item cannot be changed.</summary>
    public bool IsReadOnly { get; init; }

    /// <summary>The item is a symbolic link (already resolved to its target type when possible).</summary>
    public bool IsLink { get; init; }

    public static RemoteItem Directory(string name, DateTime? modifiedUtc = null) =>
        new(name, true, 0, modifiedUtc ?? DateTime.UnixEpoch);
}

/// <summary>Total and free space of the remote volume.</summary>
public sealed record SpaceInfo(long TotalBytes, long FreeBytes);

[Flags]
public enum RemoteCapabilities
{
    None = 0,
    /// <summary>Files and folders can be created, changed and deleted.</summary>
    Write = 1,
    /// <summary>Reading can start at any offset without downloading the beginning.</summary>
    RandomAccessRead = 2,
    /// <summary>The modification time of an uploaded file can be set.</summary>
    SetModifiedTime = 4,
    /// <summary><see cref="IRemoteFileSystem.GetSpaceAsync"/> returns real numbers.</summary>
    SpaceInfo = 8,
}
