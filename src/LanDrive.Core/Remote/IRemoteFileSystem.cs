namespace LanDrive.Core.Remote;

/// <summary>
/// One connection to a server. Paths are absolute, use '/', and are relative to the root folder chosen in
/// the connection profile ("/" is that folder). Implementations must be safe to call from several threads.
/// Errors are thrown as <see cref="RemoteException"/>.
/// </summary>
public interface IRemoteFileSystem : IAsyncDisposable, IDisposable
{
    RemoteCapabilities Capabilities { get; }

    /// <summary>Short description of the actual transport, e.g. "WebDAV" or "SFTP" (LanMirror chooses one).</summary>
    string TransportName { get; }

    Task ConnectAsync(CancellationToken cancellationToken);

    /// <summary>Cheap request that proves the connection still works.</summary>
    Task PingAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<RemoteItem>> ListAsync(string path, CancellationToken cancellationToken);

    /// <summary>Returns the item or <c>null</c> if it does not exist.</summary>
    Task<RemoteItem?> GetItemAsync(string path, CancellationToken cancellationToken);

    /// <summary>Opens a forward-only stream of the file starting at <paramref name="offset"/>.</summary>
    Task<Stream> OpenReadAsync(string path, long offset, CancellationToken cancellationToken);

    /// <summary>Creates or replaces a file with the content of <paramref name="content"/> (read to its end).</summary>
    Task UploadAsync(string path, Stream content, DateTime? lastWriteTimeUtc, IProgress<long>? progress, CancellationToken cancellationToken);

    Task CreateDirectoryAsync(string path, CancellationToken cancellationToken);

    Task DeleteFileAsync(string path, CancellationToken cancellationToken);

    /// <summary>Deletes an empty directory.</summary>
    Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken);

    Task MoveAsync(string fromPath, string toPath, bool overwrite, CancellationToken cancellationToken);

    /// <summary>Space of the remote volume, or <c>null</c> when the protocol cannot tell.</summary>
    Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken);
}
