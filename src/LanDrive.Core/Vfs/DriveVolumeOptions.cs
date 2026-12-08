namespace LanDrive.Core.Vfs;

public sealed record DriveVolumeOptions
{
    /// <summary>Folder for files being written and files read by protocols without random access.</summary>
    public required string CacheDirectory { get; init; }

    /// <summary>Where files are kept when their upload failed, so the data is not lost.</summary>
    public required string FailedUploadsDirectory { get; init; }

    /// <summary>How long a folder listing is reused before asking the server again.</summary>
    public TimeSpan DirectoryCacheTtl { get; init; } = TimeSpan.FromSeconds(10);

    public bool ReadOnly { get; init; }

    /// <summary>Files and folders whose name starts with '.' get the Hidden attribute.</summary>
    public bool HideDotFiles { get; init; } = true;

    /// <summary>Do not create desktop.ini, Thumbs.db and similar Windows files on the server.</summary>
    public bool BlockWindowsSystemFiles { get; init; } = true;

    /// <summary>
    /// Closed files are queued (in CacheDirectory\uploads) and uploaded in the background instead of making the
    /// program that saves them wait; files can also be saved while the server is away.
    /// </summary>
    public bool BackgroundUploads { get; init; }

    /// <summary>Attempts before a queued file that the server keeps rejecting is moved to the failed uploads.</summary>
    public int UploadAttempts { get; init; } = 5;

    /// <summary>Pause after the first failed attempt; doubles with every further attempt.</summary>
    public TimeSpan UploadRetryDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often the upload worker checks for work and for the connection coming back.</summary>
    public TimeSpan UploadPollInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Size of the read cache in CacheDirectory\read (bytes, 0 — off): files read completely or uploaded are kept
    /// and opened again without the network, also while the server is away.
    /// </summary>
    public long ReadCacheBytes { get; init; }

    /// <summary>Larger files are not cached (0 — a quarter of the cache).</summary>
    public long ReadCacheMaxFileBytes { get; init; }

    /// <summary>
    /// How often folders shown recently are listed again to find changes made on the server by others, which are
    /// reported through <see cref="DriveVolume.ChangesDetected"/> (Explorer refreshes). Zero — off.
    /// </summary>
    public TimeSpan ChangePollInterval { get; init; }

    /// <summary>At most this many of the most recently shown folders are watched.</summary>
    public int WatchedFolderLimit { get; init; } = 16;

    /// <summary>A folder is watched for this long after it was last shown.</summary>
    public TimeSpan WatchWindow { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Space reported when the server cannot tell (bytes).</summary>
    public long FallbackTotalBytes { get; init; } = 1L << 40;
}

/// <summary>Raised when a file written through the drive could not be uploaded.</summary>
public sealed record UploadFailure(string RemotePath, string SavedCopy, string Error);
