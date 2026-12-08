using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LanDrive.App.Localization;
using LanDrive.App.Services;
using LanDrive.Core.Connections;
using LanDrive.Core.Remote;
using LanDrive.Mount;

namespace LanDrive.App.ViewModels;

/// <summary>Fields of the connection editor; <see cref="ToProfile"/> builds the result.</summary>
public sealed partial class ConnectionEditorViewModel : LocalizedViewModel
{
    private readonly ConnectionProfile _original;
    private readonly ConnectionManager _manager;
    private readonly WindowService _windows;

    [ObservableProperty] private string _name;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSsh), nameof(IsFtp), nameof(IsHttp), nameof(IsLanMirror), nameof(PortPlaceholder), nameof(UsesTls),
        nameof(RemotePathHint))]
    private LocalizedOption<RemoteProtocol> _selectedProtocol;
    [ObservableProperty] private string _host;
    [ObservableProperty] private string _port;
    [ObservableProperty] private string _userName;
    [ObservableProperty] private string _password;
    [ObservableProperty] private string _remotePath;
    [ObservableProperty] private string _privateKeyPath;
    [ObservableProperty] private string _keyPassphrase;
    [ObservableProperty] private string _trustedHostKey;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PortPlaceholder), nameof(UsesTls))]
    private LocalizedOption<FtpSecurity> _selectedFtpSecurity;
    [ObservableProperty] private LocalizedOption<FtpMode> _selectedFtpMode;
    [ObservableProperty] private LocalizedOption<string> _selectedEncoding;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PortPlaceholder), nameof(UsesTls))]
    private bool _useHttps;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSsh), nameof(IsFtp), nameof(IsHttp), nameof(PortPlaceholder), nameof(UsesTls))]
    private LocalizedOption<LanMirrorTransport> _selectedTransport;
    [ObservableProperty] private string _trustedCertificate;
    [ObservableProperty] private bool _ignoreCertificateErrors;
    [ObservableProperty] private bool _mountDrive;
    [ObservableProperty] private LocalizedOption<string> _selectedDriveLetter;
    [ObservableProperty] private string _volumeLabel;
    [ObservableProperty] private bool _readOnly;
    [ObservableProperty] private bool _openExplorerOnMount;
    [ObservableProperty] private bool _autoConnect;
    [ObservableProperty] private bool _autoReconnect;
    [ObservableProperty] private string? _testResult;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestCommand))]
    private bool _isTesting;
    [ObservableProperty] private string? _validationError;

    public ConnectionEditorViewModel(ConnectionProfile profile, bool isNew, ConnectionManager manager, WindowService windows)
    {
        _original = profile;
        _manager = manager;
        _windows = windows;
        IsNew = isNew;
        Protocols = Enum.GetValues<RemoteProtocol>().Select(p => new LocalizedOption<RemoteProtocol>(p, $"Protocol_{p}")).ToList();
        FtpSecurities = Enum.GetValues<FtpSecurity>().Select(p => new LocalizedOption<FtpSecurity>(p, $"FtpSecurity_{p}")).ToList();
        FtpModes = Enum.GetValues<FtpMode>().Select(p => new LocalizedOption<FtpMode>(p, $"FtpMode_{p}")).ToList();
        Transports = Enum.GetValues<LanMirrorTransport>().Select(p => new LocalizedOption<LanMirrorTransport>(p, $"Transport_{p}")).ToList();
        Encodings =
        [
            new LocalizedOption<string>("", "Encoding_Auto"),
            new LocalizedOption<string>("windows-1251", "Encoding_1251"),
            new LocalizedOption<string>("cp866", "Encoding_866"),
            new LocalizedOption<string>("koi8-r", "Encoding_Koi8r"),
            new LocalizedOption<string>("iso-8859-1", "Encoding_Latin1"),
        ];
        var free = WinFspMounter.FreeLetters();
        DriveLetters = [new LocalizedOption<string>("", "Drive_Auto"),
            .. Enumerable.Range('D', 'Z' - 'D' + 1).Select(c => ((char)c).ToString())
                .Where(l => free.Contains(l) || l == profile.DriveLetter)
                .Select(l => new LocalizedOption<string>(l, "Drive_Letter", l + ":"))];

        _name = profile.Name;
        _selectedProtocol = Protocols.First(p => p.Value == profile.Protocol);
        _host = profile.Host;
        _port = profile.Port > 0 ? profile.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
        _userName = profile.UserName;
        _password = Decrypt(profile.ProtectedPassword);
        _remotePath = profile.RemotePath;
        _privateKeyPath = profile.PrivateKeyPath ?? "";
        _keyPassphrase = Decrypt(profile.ProtectedKeyPassphrase);
        _trustedHostKey = profile.TrustedHostKey ?? "";
        _selectedFtpSecurity = FtpSecurities.First(p => p.Value == profile.FtpSecurity);
        _selectedFtpMode = FtpModes.First(p => p.Value == profile.FtpMode);
        _selectedEncoding = Encodings.FirstOrDefault(e => string.Equals(e.Value, profile.FtpEncoding ?? "", StringComparison.OrdinalIgnoreCase)) ?? Encodings[0];
        _useHttps = profile.UseHttps;
        _selectedTransport = Transports.First(p => p.Value == profile.LanMirrorTransport);
        _trustedCertificate = profile.TrustedCertificate ?? "";
        _ignoreCertificateErrors = profile.IgnoreCertificateErrors;
        _mountDrive = profile.MountDrive;
        _selectedDriveLetter = DriveLetters.FirstOrDefault(d => string.Equals(d.Value, profile.DriveLetter, StringComparison.OrdinalIgnoreCase)) ?? DriveLetters[0];
        _volumeLabel = profile.VolumeLabel;
        _readOnly = profile.ReadOnly;
        _openExplorerOnMount = profile.OpenExplorerOnMount;
        _autoConnect = profile.AutoConnect;
        _autoReconnect = profile.AutoReconnect;
    }

    public bool IsNew { get; }
    public string Title => Loc.Get(IsNew ? "Editor_TitleNew" : "Editor_TitleEdit");

    public IReadOnlyList<LocalizedOption<RemoteProtocol>> Protocols { get; }
    public IReadOnlyList<LocalizedOption<FtpSecurity>> FtpSecurities { get; }
    public IReadOnlyList<LocalizedOption<FtpMode>> FtpModes { get; }
    public IReadOnlyList<LocalizedOption<LanMirrorTransport>> Transports { get; }
    public IReadOnlyList<LocalizedOption<string>> Encodings { get; }
    public IReadOnlyList<LocalizedOption<string>> DriveLetters { get; }

    private RemoteProtocol Protocol => SelectedProtocol.Value;
    private LanMirrorTransport Transport => SelectedTransport.Value;

    public bool IsLanMirror => Protocol == RemoteProtocol.LanMirror;
    public bool IsSsh => Protocol is RemoteProtocol.Sftp or RemoteProtocol.Scp || (IsLanMirror && Transport == LanMirrorTransport.Sftp);
    public bool IsFtp => Protocol == RemoteProtocol.Ftp || (IsLanMirror && Transport == LanMirrorTransport.Ftp);
    public bool IsHttp => Protocol == RemoteProtocol.WebDav || (IsLanMirror && !IsSsh && !IsFtp);
    public bool UsesTls => (IsHttp && UseHttps) || (IsFtp && SelectedFtpSecurity.Value != FtpSecurity.None);

    public string PortPlaceholder => ConnectionProfile.DefaultPort(Protocol, SelectedFtpSecurity.Value, UseHttps, Transport)
        .ToString(System.Globalization.CultureInfo.InvariantCulture);

    public string RemotePathHint => Loc.Get(IsHttp ? "Editor_RemotePathHttpHint" : "Editor_RemotePathHint");

    public bool WinFspMissing => !WinFspSetup.IsInstalled;

    private string Decrypt(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        try { return _manager.Secrets.Unprotect(value); }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException) { return ""; }
    }

    /// <summary>The edited profile, or null with <see cref="ValidationError"/> set.</summary>
    public ConnectionProfile? ToProfile()
    {
        ValidationError = null;
        string host = CleanHost(Host);
        if (string.IsNullOrWhiteSpace(host))
        {
            ValidationError = Loc.Get("Editor_HostRequired");
            return null;
        }
        int port = 0;
        if (!string.IsNullOrWhiteSpace(Port) && (!int.TryParse(Port, out port) || port is < 1 or > 65535))
        {
            ValidationError = Loc.Get("Editor_PortInvalid");
            return null;
        }
        var p = _original.Clone();
        p.Name = Name.Trim();
        p.Protocol = Protocol;
        p.Host = host;
        p.Port = port;
        p.UserName = UserName.Trim();
        p.ProtectedPassword = string.IsNullOrEmpty(Password) ? null : _manager.Secrets.Protect(Password);
        p.RemotePath = RemotePath.Trim();
        p.PrivateKeyPath = string.IsNullOrWhiteSpace(PrivateKeyPath) ? null : PrivateKeyPath.Trim();
        p.ProtectedKeyPassphrase = string.IsNullOrEmpty(KeyPassphrase) ? null : _manager.Secrets.Protect(KeyPassphrase);
        p.TrustedHostKey = string.IsNullOrWhiteSpace(TrustedHostKey) ? null : TrustedHostKey.Trim();
        p.FtpSecurity = SelectedFtpSecurity.Value;
        p.FtpMode = SelectedFtpMode.Value;
        p.FtpEncoding = string.IsNullOrEmpty(SelectedEncoding.Value) ? null : SelectedEncoding.Value;
        p.UseHttps = UseHttps;
        p.LanMirrorTransport = SelectedTransport.Value;
        p.TrustedCertificate = string.IsNullOrWhiteSpace(TrustedCertificate) ? null : TrustedCertificate.Trim();
        p.IgnoreCertificateErrors = IgnoreCertificateErrors;
        p.MountDrive = MountDrive;
        p.DriveLetter = SelectedDriveLetter.Value;
        p.VolumeLabel = VolumeLabel.Trim();
        p.ReadOnly = ReadOnly;
        p.OpenExplorerOnMount = OpenExplorerOnMount;
        p.AutoConnect = AutoConnect;
        p.AutoReconnect = AutoReconnect;
        return p;
    }

    /// <summary>Accepts "sftp://user@host:port/path" pasted into the host field.</summary>
    private string CleanHost(string host)
    {
        host = host.Trim();
        if (Uri.TryCreate(host, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host) && host.Contains("://", StringComparison.Ordinal))
        {
            if (uri.Port > 0 && string.IsNullOrWhiteSpace(Port) && !uri.IsDefaultPort) Port = uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrWhiteSpace(UserName)) UserName = Uri.UnescapeDataString(uri.UserInfo.Split(':')[0]);
            if (uri.AbsolutePath.Length > 1 && string.IsNullOrWhiteSpace(RemotePath)) RemotePath = Uri.UnescapeDataString(uri.AbsolutePath);
            if (uri.Scheme == "https") UseHttps = true;
            return uri.Host;
        }
        return host;
    }

    private bool CanTest() => !IsTesting;

    [RelayCommand(CanExecute = nameof(CanTest))]
    private async Task TestAsync()
    {
        var profile = ToProfile();
        if (profile is null) return;
        IsTesting = true;
        TestResult = Loc.Get("Editor_Testing");
        try
        {
            var options = new ConnectionOptions { ConnectTimeout = TimeSpan.FromSeconds(10), OperationTimeout = TimeSpan.FromSeconds(20) };
            await using var fs = _manager.Factory.Create(profile, options);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            await fs.ConnectAsync(cts.Token);
            var items = await fs.ListAsync("/", cts.Token);
            string access = fs.Capabilities.HasFlag(RemoteCapabilities.Write) ? Loc.Get("Editor_ReadWrite") : Loc.Get("Editor_ReadOnlyAccess");
            TestResult = Loc.Format("Editor_TestOk", fs.TransportName, items.Count, access);
        }
        catch (RemoteException ex) when (ex.Error == RemoteError.UntrustedHost && ex.Fingerprint is { } fp)
        {
            if (IsSsh) TrustedHostKey = fp;
            else TrustedCertificate = fp;
            TestResult = Loc.Format("Editor_TestTrusted", fp);
        }
        catch (Exception ex)
        {
            TestResult = Loc.Format("Editor_TestFailed", ex.Message);
        }
        finally
        {
            IsTesting = false;
        }
    }

    [RelayCommand]
    private void BrowseKey()
    {
        if (_windows.PickFile(Loc.Get("Editor_PickKey")) is { } path) PrivateKeyPath = path;
    }

    [RelayCommand]
    private void Discover()
    {
        var server = _windows.DiscoverLanMirror();
        if (server is null) return;
        SelectedProtocol = Protocols.First(p => p.Value == RemoteProtocol.LanMirror);
        Host = server.Address;
        Port = server.Port == 8080 ? "" : server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (string.IsNullOrWhiteSpace(Name)) Name = server.Name ?? server.Address;
    }

    [RelayCommand]
    private void ClearTrust()
    {
        TrustedHostKey = "";
        TrustedCertificate = "";
    }
}
