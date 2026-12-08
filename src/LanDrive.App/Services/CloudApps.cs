using System.Reflection;
using LanDrive.Core.Connections;
using LanDrive.Core.Protocols.Cloud;

namespace LanDrive.App.Services;

/// <summary>Which registered app (client ID) signs in to a cloud: the one from Settings, else the one built into the program.</summary>
public sealed class CloudApps(SettingsService settings)
{
    private static string? BuiltIn(string key) =>
        typeof(CloudApps).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value is { Length: > 0 } v ? v : null;

    public static string? BuiltInDropboxAppKey => BuiltIn("DropboxAppKey");
    public static string? BuiltInOneDriveClientId => BuiltIn("OneDriveClientId");

    public string? ClientId(RemoteProtocol protocol) => protocol switch
    {
        RemoteProtocol.Dropbox => NonEmpty(settings.Settings.DropboxAppKey) ?? BuiltInDropboxAppKey,
        RemoteProtocol.OneDrive => NonEmpty(settings.Settings.OneDriveClientId) ?? BuiltInOneDriveClientId,
        _ => null,
    };

    public static OAuthProvider? Provider(RemoteProtocol protocol) => protocol switch
    {
        RemoteProtocol.Dropbox => OAuthProvider.Dropbox,
        RemoteProtocol.OneDrive => OAuthProvider.OneDrive,
        _ => null,
    };

    private static string? NonEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
