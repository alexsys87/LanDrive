using LanDrive.Core.Remote;
using LanDrive.Core.Vfs;

namespace LanDrive.Core.Connections;

public enum ConnectionState
{
    /// <summary>Not connected and not trying.</summary>
    Disconnected,
    /// <summary>The server cannot be reached; trying again in the background.</summary>
    WaitingForServer,
    /// <summary>The computer is not in a network where this connection is allowed (profile network rules).</summary>
    WaitingForNetwork,
    Connecting,
    Connected,
    /// <summary>Stopped after an error that needs the user (wrong password, untrusted key).</summary>
    Error,
}

/// <summary>Timeouts and retry policy, from the program settings.</summary>
public sealed record ConnectionOptions
{
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan OperationTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan RetryInitialDelay { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan RetryMaxDelay { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan HealthCheckInterval { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>SSH keep-alive and FTP NOOP interval (zero — off).</summary>
    public TimeSpan KeepAliveInterval { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Leave the drive letter in place while the server is away; operations fail fast until it is back.</summary>
    public bool KeepDriveWhenOffline { get; init; } = true;
    /// <summary>Parallel connections per FTP server (FTP can do one transfer per connection).</summary>
    public int MaxConnections { get; init; } = 4;

    /// <summary>Delay before retry number <paramref name="attempt"/> (0-based): exponential, capped.</summary>
    public TimeSpan RetryDelay(int attempt)
    {
        double ms = RetryInitialDelay.TotalMilliseconds * Math.Pow(2, Math.Min(attempt, 16));
        return TimeSpan.FromMilliseconds(Math.Min(ms, Math.Max(RetryInitialDelay.TotalMilliseconds, RetryMaxDelay.TotalMilliseconds)));
    }
}

/// <summary>Creates a not yet connected file system for a profile.</summary>
public interface IRemoteFileSystemFactory
{
    IRemoteFileSystem Create(ConnectionProfile profile, ConnectionOptions options);
}

/// <summary>Checks that something listens on the server's port before a full (slow to fail) connect.</summary>
public interface IReachability
{
    Task<bool> IsReachableAsync(string host, int port, TimeSpan timeout, CancellationToken cancellationToken);
}

public sealed class TcpReachability : IReachability
{
    public async Task<bool> IsReachableAsync(string host, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}

/// <summary>Mounts drives (WinFsp in the app).</summary>
public interface IDriveMounter
{
    /// <summary>The driver is installed and usable.</summary>
    bool IsAvailable { get; }

    /// <summary>Mounts the volume; <see cref="MountRequest.DriveLetter"/> empty — first free letter.</summary>
    IMountedDrive Mount(DriveVolume volume, MountRequest request);
}

public sealed record MountRequest(string DriveLetter, string VolumeLabel, string Name, bool NetworkDrive);

public interface IMountedDrive : IDisposable
{
    /// <summary>"Z:".</summary>
    string MountPoint { get; }
}

/// <summary>Remote access shared by the mounted drive and the file browser: fails fast while offline.</summary>
public interface IRemoteSession
{
    bool IsOnline { get; }
    RemoteCapabilities Capabilities { get; }

    /// <summary>
    /// Runs an operation on the current connection. <paramref name="timeout"/>: null — the operation timeout,
    /// <see cref="Timeout.InfiniteTimeSpan"/> — none (uploads, downloads). Connection errors are reported
    /// to the supervisor, which checks the connection and reconnects.
    /// </summary>
    Task<T> ExecuteAsync<T>(Func<IRemoteFileSystem, CancellationToken, Task<T>> operation, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);
}

public static class RemoteSessionExtensions
{
    public static Task ExecuteAsync(this IRemoteSession session, Func<IRemoteFileSystem, CancellationToken, Task> operation,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        session.ExecuteAsync(async (fs, ct) =>
        {
            await operation(fs, ct).ConfigureAwait(false);
            return true;
        }, timeout, cancellationToken);
}
