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

    /// <summary>Space reported when the server cannot tell (bytes).</summary>
    public long FallbackTotalBytes { get; init; } = 1L << 40;
}

/// <summary>Raised when a file written through the drive could not be uploaded.</summary>
public sealed record UploadFailure(string RemotePath, string SavedCopy, string Error);
