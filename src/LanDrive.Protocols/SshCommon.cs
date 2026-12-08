using System.Net.Sockets;
using LanDrive.Core.Connections;
using LanDrive.Core.Remote;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace LanDrive.Protocols;

/// <summary>Connection settings, host key check and error mapping shared by SFTP and SCP.</summary>
internal static class SshCommon
{
    public static ConnectionInfo CreateConnectionInfo(ConnectionProfile profile, string? password, string? keyPassphrase, ConnectionOptions options)
    {
        var methods = new List<AuthenticationMethod>();
        if (!string.IsNullOrWhiteSpace(profile.PrivateKeyPath))
        {
            try
            {
                var key = string.IsNullOrEmpty(keyPassphrase)
                    ? new PrivateKeyFile(profile.PrivateKeyPath)
                    : new PrivateKeyFile(profile.PrivateKeyPath, keyPassphrase);
                methods.Add(new PrivateKeyAuthenticationMethod(profile.UserName, key));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new RemoteException(RemoteError.AuthenticationFailed, $"Cannot read the private key {profile.PrivateKeyPath}: {ex.Message}", ex);
            }
            catch (SshException ex)
            {
                throw new RemoteException(RemoteError.AuthenticationFailed, $"Cannot load the private key: {ex.Message}", ex);
            }
        }
        if (password is not null)
        {
            methods.Add(new PasswordAuthenticationMethod(profile.UserName, password));
            var interactive = new KeyboardInteractiveAuthenticationMethod(profile.UserName);
            interactive.AuthenticationPrompt += (_, e) =>
            {
                foreach (var prompt in e.Prompts) prompt.Response = password;
            };
            methods.Add(interactive);
        }
        if (methods.Count == 0) methods.Add(new NoneAuthenticationMethod(profile.UserName));

        var info = new ConnectionInfo(profile.Host, profile.EffectivePort, profile.UserName, [.. methods])
        {
            Timeout = options.ConnectTimeout,
        };
        return info;
    }

    /// <summary>
    /// Accepts the host key only if it matches the trusted fingerprint. The rejected fingerprint is returned
    /// through <paramref name="rejected"/>, so that the user can be asked.
    /// </summary>
    public static void VerifyHostKey(BaseClient client, ConnectionProfile profile, Action<string> rejected)
    {
        client.HostKeyReceived += (_, e) =>
        {
            string fingerprint = "SHA256:" + e.FingerPrintSHA256;
            e.CanTrust = string.Equals(Normalize(profile.TrustedHostKey), Normalize(fingerprint), StringComparison.Ordinal);
            if (!e.CanTrust) rejected(fingerprint);
        };
    }

    private static string Normalize(string? fingerprint)
    {
        if (string.IsNullOrEmpty(fingerprint)) return "";
        string f = fingerprint.Trim();
        if (f.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase)) f = f[7..];
        return f.TrimEnd('=');
    }

    public static RemoteException Map(Exception ex, string? path = null, string? rejectedHostKey = null) => ex switch
    {
        RemoteException r => r,
        SftpPathNotFoundException => RemoteException.NotFound(path ?? ex.Message),
        SftpPermissionDeniedException => new RemoteException(RemoteError.AccessDenied, $"Access denied: {path}", ex),
        SshAuthenticationException => new RemoteException(RemoteError.AuthenticationFailed, "The server rejected the user name, password or key.", ex),
        SshConnectionException when rejectedHostKey is not null =>
            new RemoteException(RemoteError.UntrustedHost, "The server's host key is not trusted yet.", ex) { Fingerprint = rejectedHostKey },
        SshConnectionException or SocketException or ProxyException => new RemoteException(RemoteError.ConnectionLost, ex.Message, ex),
        SshOperationTimeoutException or TimeoutException => new RemoteException(RemoteError.Timeout, "The server did not answer in time.", ex),
        ObjectDisposedException => new RemoteException(RemoteError.ConnectionLost, "The connection is closed.", ex),
        InvalidOperationException when ex.Message.Contains("not connected", StringComparison.OrdinalIgnoreCase) =>
            new RemoteException(RemoteError.ConnectionLost, "The connection is closed.", ex),
        OperationCanceledException => new RemoteException(RemoteError.Timeout, "The server did not answer in time.", ex),
        SshException => new RemoteException(RemoteError.Other, ex.Message, ex),
        _ => RemoteException.From(ex, path),
    };
}
