using System.Text.Json.Serialization;

namespace LanDrive.Core.Connections;

public enum RemoteProtocol { Sftp, Scp, Ftp, WebDav, LanMirror, Dropbox, OneDrive, Rclone }

public enum FtpSecurity { None, Explicit, Implicit }

public enum FtpMode { Passive, Active }

/// <summary>How a LanMirror server is reached: Auto uses WebDAV when the server has it enabled, otherwise read-only HTTP.</summary>
public enum LanMirrorTransport { Auto, WebDav, Http, Sftp, Ftp }

/// <summary>A saved server. Serialized to JSON; the password is stored only in protected form.</summary>
public sealed class ConnectionProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public RemoteProtocol Protocol { get; set; } = RemoteProtocol.Sftp;

    public string Host { get; set; } = "";
    /// <summary>0 means the protocol's default port.</summary>
    public int Port { get; set; }
    public string UserName { get; set; } = "";
    /// <summary>Password protected by <see cref="ISecretProtector"/> (DPAPI on Windows).</summary>
    public string? ProtectedPassword { get; set; }

    /// <summary>Server folder shown as the root of the drive ("" — the server's root or home).</summary>
    public string RemotePath { get; set; } = "";

    // SSH (SFTP, SCP; also LanMirror over SFTP)
    public string? PrivateKeyPath { get; set; }
    public string? ProtectedKeyPassphrase { get; set; }
    /// <summary>SHA-256 fingerprint of the trusted host key; set after the user accepts the key on first connect.</summary>
    public string? TrustedHostKey { get; set; }

    // FTP
    public FtpSecurity FtpSecurity { get; set; } = FtpSecurity.None;
    public FtpMode FtpMode { get; set; } = FtpMode.Passive;
    /// <summary>Text encoding of file names on old FTP servers ("" — UTF-8 with automatic detection).</summary>
    public string? FtpEncoding { get; set; }

    // WebDAV / LanMirror (HTTP)
    public bool UseHttps { get; set; }
    public LanMirrorTransport LanMirrorTransport { get; set; } = LanMirrorTransport.Auto;

    /// <summary>TLS certificates (FTPS, HTTPS) that fail validation are accepted if their SHA-256 hash matches.</summary>
    public string? TrustedCertificate { get; set; }
    /// <summary>Accept any TLS certificate (self-signed servers in a home network).</summary>
    public bool IgnoreCertificateErrors { get; set; }

    // Clouds (Dropbox, OneDrive)
    /// <summary>OAuth refresh token, protected like the password; set by signing in.</summary>
    public string? ProtectedRefreshToken { get; set; }
    /// <summary>App key / client ID the refresh token was issued to (refreshing needs the same one).</summary>
    public string? OAuthClientId { get; set; }
    /// <summary>Signed-in account shown in the program (e-mail or name).</summary>
    public string? CloudAccount { get; set; }

    // rclone
    /// <summary>Remote of the rclone configuration ("gdrive"), or an on-the-fly remote such as ":local:".</summary>
    public string RcloneRemote { get; set; } = "";

    // Drive
    public bool MountDrive { get; set; } = true;
    /// <summary>Drive letter such as "Z"; empty — first free letter.</summary>
    public string DriveLetter { get; set; } = "";
    public string VolumeLabel { get; set; } = "";
    public bool ReadOnly { get; set; }
    public bool OpenExplorerOnMount { get; set; }

    /// <summary>Connect when the program starts.</summary>
    public bool AutoConnect { get; set; } = true;
    /// <summary>Keep trying when the server is unreachable and reconnect after the connection breaks.</summary>
    public bool AutoReconnect { get; set; } = true;

    /// <summary>
    /// Connect only in these networks: one <see cref="NetworkRule"/> per line (network name or SSID, subnet,
    /// gateway, DNS suffix, adapter; "!" in front — never there). Empty — everywhere.
    /// </summary>
    public string NetworkRules { get; set; } = "";

    // Wake-on-LAN
    /// <summary>MAC address of the server's network card ("" — Wake-on-LAN off).</summary>
    public string WakeOnLanMac { get; set; } = "";
    /// <summary>Where to send the packet: a broadcast address or a host ("" — every local network).</summary>
    public string WakeOnLanAddress { get; set; } = "";
    public int WakeOnLanPort { get; set; } = WakeOnLanPacket.DefaultPort;
    /// <summary>Wake the server when connecting finds it off (program start, "Connect", arriving in an allowed network).</summary>
    public bool WakeOnConnect { get; set; } = true;
    /// <summary>How long to keep checking often after waking it (the server boots), seconds.</summary>
    public int WakeWaitSeconds { get; set; } = 180;

    /// <summary>Port actually used: <see cref="Port"/> or the protocol default.</summary>
    [JsonIgnore]
    public int EffectivePort => Port > 0 ? Port : DefaultPort(Protocol, FtpSecurity, UseHttps, LanMirrorTransport);

    [JsonIgnore]
    public string DisplayName => !string.IsNullOrWhiteSpace(Name) ? Name : IsCloud ? Protocol.ToString()
        : Protocol == RemoteProtocol.Rclone ? RcloneRemote : Host;

    [JsonIgnore]
    public bool IsCloud => Protocol is RemoteProtocol.Dropbox or RemoteProtocol.OneDrive;

    /// <summary>Host checked for reachability before connecting (the API host for clouds; null — no check, e.g. rclone).</summary>
    [JsonIgnore]
    public string? ProbeHost => Protocol switch
    {
        RemoteProtocol.Dropbox => Protocols.Cloud.DropboxFileSystem.ApiHost,
        RemoteProtocol.OneDrive => Protocols.Cloud.OneDriveFileSystem.ApiHost,
        RemoteProtocol.Rclone => null,
        _ => Host,
    };

    public static int DefaultPort(RemoteProtocol protocol, FtpSecurity ftpSecurity = FtpSecurity.None, bool https = false,
        LanMirrorTransport transport = LanMirrorTransport.Auto) => protocol switch
    {
        RemoteProtocol.Sftp or RemoteProtocol.Scp => 22,
        RemoteProtocol.Ftp => ftpSecurity == FtpSecurity.Implicit ? 990 : 21,
        RemoteProtocol.WebDav => https ? 443 : 80,
        RemoteProtocol.Dropbox or RemoteProtocol.OneDrive => 443,
        RemoteProtocol.LanMirror => transport switch
        {
            LanMirrorTransport.Sftp => 2222,
            LanMirrorTransport.Ftp => 2121,
            _ => 8080,
        },
        _ => 0,
    };

    public ConnectionProfile Clone()
    {
        var copy = (ConnectionProfile)MemberwiseClone();
        return copy;
    }
}

/// <summary>Encrypts secrets for storage (DPAPI in the app; identity in tests).</summary>
public interface ISecretProtector
{
    string Protect(string plain);
    string Unprotect(string protectedValue);
}

/// <summary>Stores secrets as is. Only for tests and non-Windows tools.</summary>
public sealed class PlainSecretProtector : ISecretProtector
{
    public string Protect(string plain) => plain;
    public string Unprotect(string protectedValue) => protectedValue;
}
