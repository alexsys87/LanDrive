using LanDrive.Core.Connections;
using LanDrive.Core.Protocols;
using LanDrive.Core.Protocols.Cloud;
using LanDrive.Core.Protocols.Rclone;
using LanDrive.Core.Protocols.LanMirror;
using LanDrive.Core.Protocols.WebDav;
using LanDrive.Core.Remote;

namespace LanDrive.Protocols;

/// <summary>Creates the file system for a profile: SFTP, SCP, FTP/FTPS, WebDAV, LanMirror (any of its transports), Dropbox, OneDrive.</summary>
/// <param name="secrets">Decrypts passwords and tokens.</param>
/// <param name="refreshTokenChanged">Called with the profile and the new (protected) refresh token when a cloud rotates it.</param>
/// <param name="rclone">Which rclone and configuration file to use for rclone connections.</param>
public sealed class RemoteFileSystemFactory(ISecretProtector secrets, Action<ConnectionProfile, string>? refreshTokenChanged = null,
    Func<RcloneSettings>? rclone = null) : IRemoteFileSystemFactory
{
    public IRemoteFileSystem Create(ConnectionProfile profile, ConnectionOptions options)
    {
        string? password = Unprotect(profile.ProtectedPassword);
        string? passphrase = Unprotect(profile.ProtectedKeyPassphrase);
        return profile.Protocol switch
        {
            RemoteProtocol.Sftp => new SftpFileSystem(profile, password, passphrase, options),
            RemoteProtocol.Scp => new ScpFileSystem(profile, password, passphrase, options),
            RemoteProtocol.Ftp => new FtpFileSystem(profile, password, options),
            RemoteProtocol.WebDav => CreateWebDav(profile, password, options, "WebDAV"),
            RemoteProtocol.LanMirror => CreateLanMirror(profile, password, passphrase, options),
            RemoteProtocol.Dropbox => CreateCloud(profile, options, OAuthProvider.Dropbox, (session, http) => new DropboxFileSystem(session, http, profile.RemotePath)),
            RemoteProtocol.Rclone => CreateRclone(profile, options),
            RemoteProtocol.OneDrive => CreateCloud(profile, options, OAuthProvider.OneDrive, (session, http) => new OneDriveFileSystem(session, http, profile.RemotePath)),
            _ => throw new RemoteException(RemoteError.NotSupported, $"Unknown protocol {profile.Protocol}"),
        };
    }

    private static IRemoteFileSystem CreateLanMirror(ConnectionProfile profile, string? password, string? passphrase, ConnectionOptions options) =>
        profile.LanMirrorTransport switch
        {
            LanMirrorTransport.Sftp => new SftpFileSystem(profile, password, passphrase, options, "LanMirror SFTP"),
            LanMirrorTransport.Ftp => new FtpFileSystem(profile, password, options, "LanMirror FTP"),
            LanMirrorTransport.WebDav => CreateWebDav(profile, password, options, "LanMirror WebDAV"),
            LanMirrorTransport.Http => CreateLanMirrorHttp(profile, password, options),
            _ => CreateLanMirrorAuto(profile, password, options),
        };

    private static WebDavFileSystem CreateWebDav(ConnectionProfile profile, string? password, ConnectionOptions options, string name)
    {
        var capture = new CertificateCapture();
        return new WebDavFileSystem(BaseUri(profile), CreateHttp(profile, password, options, capture), true, options.OperationTimeout,
            profile.ReadOnly, name) { Certificates = capture };
    }

    private static LanMirrorHttpFileSystem CreateLanMirrorHttp(ConnectionProfile profile, string? password, ConnectionOptions options)
    {
        var capture = new CertificateCapture();
        return new LanMirrorHttpFileSystem(BaseUri(profile), CreateHttp(profile, password, options, capture), true, options.OperationTimeout)
        {
            Certificates = capture,
        };
    }

    private static LanMirrorAutoFileSystem CreateLanMirrorAuto(ConnectionProfile profile, string? password, ConnectionOptions options)
    {
        var capture = new CertificateCapture();
        return new LanMirrorAutoFileSystem(BaseUri(profile), CreateHttp(profile, password, options, capture), options.OperationTimeout, capture);
    }

    private CloudFileSystem CreateCloud(ConnectionProfile profile, ConnectionOptions options, OAuthProvider provider,
        Func<OAuthSession, HttpClient, CloudFileSystem> create)
    {
        string? refresh = Unprotect(profile.ProtectedRefreshToken);
        if (string.IsNullOrEmpty(refresh) || string.IsNullOrEmpty(profile.OAuthClientId))
            throw new RemoteException(RemoteError.AuthenticationFailed, $"Not signed in to {provider.Name}: open the connection settings and sign in.");
        var http = CloudFileSystem.CreateHttpClient(options.ConnectTimeout);
        var session = new OAuthSession(provider, profile.OAuthClientId, refresh, http);
        if (refreshTokenChanged is not null)
            session.RefreshTokenChanged += (_, token) => refreshTokenChanged(profile, secrets.Protect(token));
        return create(session, http);
    }

    private RcloneFileSystem CreateRclone(ConnectionProfile profile, ConnectionOptions options)
    {
        var settings = rclone?.Invoke() ?? new RcloneSettings(RcloneTool.Find(null, null), null);
        if (string.IsNullOrEmpty(settings.Executable))
            throw new RemoteException(RemoteError.NotFound, "rclone is not installed: download it in Settings → rclone.");
        if (string.IsNullOrWhiteSpace(profile.RcloneRemote))
            throw new RemoteException(RemoteError.NotFound, "Choose an rclone remote in the connection settings.");
        return new RcloneFileSystem(new RcloneOptions(settings.Executable, settings.ConfigFile, profile.RcloneRemote, profile.RemotePath,
            profile.ReadOnly, options.OperationTimeout, TimeSpan.FromSeconds(30)));
    }

    private string? Unprotect(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        try { return secrets.Unprotect(value); }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException)
        {
            throw new RemoteException(RemoteError.AuthenticationFailed, "The saved password cannot be decrypted; enter it again.", ex);
        }
    }

    /// <summary>http(s)://host:port/remote-path/ of a WebDAV or LanMirror profile.</summary>
    public static Uri BaseUri(ConnectionProfile profile)
    {
        string scheme = profile.UseHttps ? "https" : "http";
        string host = profile.Host.Contains(':') && !profile.Host.StartsWith('[') ? $"[{profile.Host}]" : profile.Host;
        string path = RemotePath.Normalize(profile.RemotePath);
        string escaped = path == RemotePath.Root ? "/" : string.Join('/', path.Split('/').Select(Uri.EscapeDataString)) + "/";
        return new Uri($"{scheme}://{host}:{profile.EffectivePort}{escaped}");
    }

    private static HttpClient CreateHttp(ConnectionProfile profile, string? password, ConnectionOptions options, CertificateCapture capture)
    {
        var handler = HttpRemote.CreateHandler(profile.UserName, password, profile.IgnoreCertificateErrors, profile.TrustedCertificate,
            options.ConnectTimeout, capture);
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan, // per-request timeouts; downloads may take long
            DefaultRequestHeaders = { { "User-Agent", "LanDrive" } },
        };
    }
}
