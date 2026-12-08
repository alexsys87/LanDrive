namespace LanDrive.Core.Vfs;

public enum DriveChangeKind { Added, Removed, Modified }

/// <summary>A change found on the server (by someone else) in a folder the drive has shown.</summary>
public sealed record DriveChange(string Path, DriveChangeKind Kind, bool IsDirectory);
