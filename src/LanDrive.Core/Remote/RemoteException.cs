namespace LanDrive.Core.Remote;

public enum RemoteError
{
    Other,
    NotFound,
    AlreadyExists,
    AccessDenied,
    DirectoryNotEmpty,
    NotSupported,
    /// <summary>The connection broke during the operation: the server or the network is gone.</summary>
    ConnectionLost,
    /// <summary>There is no connection right now (the drive stays mounted while reconnecting).</summary>
    Offline,
    /// <summary>The user name, password or key was rejected.</summary>
    AuthenticationFailed,
    /// <summary>The server's host key or certificate is not trusted.</summary>
    UntrustedHost,
    Timeout,
}

/// <summary>An error from a remote file system, classified so that callers can react without knowing the protocol.</summary>
public sealed class RemoteException : IOException
{
    public RemoteException(RemoteError error, string message, Exception? inner = null) : base(message, inner) => Error = error;

    public RemoteError Error { get; }

    /// <summary>For <see cref="RemoteError.UntrustedHost"/>: fingerprint of the key or certificate the server presented.</summary>
    public string? Fingerprint { get; init; }

    /// <summary>The connection must be reestablished before the next operation.</summary>
    public bool IsConnectionProblem => Error is RemoteError.ConnectionLost or RemoteError.Offline or RemoteError.Timeout;

    /// <summary>Retrying without user action will not help.</summary>
    public bool IsFatalForConnect => Error is RemoteError.AuthenticationFailed or RemoteError.UntrustedHost;

    public static RemoteException NotFound(string path) => new(RemoteError.NotFound, $"Not found: {path}");
    public static RemoteException ReadOnly(string path) => new(RemoteError.AccessDenied, $"Read-only: {path}");
    public static RemoteException Offline() => new(RemoteError.Offline, "The server is not connected.");

    /// <summary>Maps BCL exceptions (sockets, timeouts, IO) to a <see cref="RemoteException"/>.</summary>
    public static RemoteException From(Exception ex, string? path = null)
    {
        switch (ex)
        {
            case RemoteException r:
                return r;
            case OperationCanceledException:
            case TimeoutException:
                return new RemoteException(RemoteError.Timeout, "The operation timed out.", ex);
            case System.Net.Sockets.SocketException:
            case System.Net.Http.HttpRequestException { StatusCode: null }:
            case EndOfStreamException:
            case ObjectDisposedException:
                return new RemoteException(RemoteError.ConnectionLost, ex.Message, ex);
            case IOException io when io.InnerException is System.Net.Sockets.SocketException:
                return new RemoteException(RemoteError.ConnectionLost, ex.Message, ex);
            case UnauthorizedAccessException:
                return new RemoteException(RemoteError.AccessDenied, ex.Message, ex);
            case FileNotFoundException:
            case DirectoryNotFoundException:
                return new RemoteException(RemoteError.NotFound, path is null ? ex.Message : $"Not found: {path}", ex);
            default:
                return new RemoteException(RemoteError.Other, ex.Message, ex);
        }
    }
}
