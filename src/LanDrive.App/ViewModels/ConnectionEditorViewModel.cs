using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LanDrive.App.Localization;
using LanDrive.App.Services;
using LanDrive.Core.Connections;
using LanDrive.Core.Protocols.Cloud;
using LanDrive.Core.Remote;
using LanDrive.Mount;

namespace LanDrive.App.ViewModels;

/// <summary>Fields of the connection editor; <see cref="ToProfile"/> builds the result.</summary>
public sealed partial class ConnectionEditorViewModel : LocalizedViewModel
{
    private readonly ConnectionProfile _original;
    private readonly ConnectionManager _manager;
    private readonly WindowService _windows;
    private readonly CloudApps _cloudApps;
    private readonly RcloneService _rclone;
    private CancellationTokenSource? _signIn;
    private string? _protectedRefreshToken;
    private string? _oauthClientId;
    private RemoteProtocol? _tokenProtocol;

    [ObservableProperty] private string _name;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSsh), nameof(IsFtp), nameof(IsHttp), nameof(IsLanMirror), nameof(PortPlaceholder), nameof(UsesTls),
        nameof(RemotePathHint), nameof(IsCloud), nameof(IsServer), nameof(CloudStatus), nameof(SignInText), nameof(IsSignedIn), nameof(IsRclone))]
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
    [ObservableProperty] private string _networkRules = "";
    [ObservableProperty] private string _wakeOnLanMac = "";
    [ObservableProperty] private string _wakeOnLanAddress = "";
    [ObservableProperty] private string _wakeOnLanPort = "";
    [ObservableProperty] private bool _wakeOnConnect;
    [ObservableProperty] private string _wakeOnLanStatus = "";
    [ObservableProperty] private string _currentNetworkText = "";
    [ObservableProperty] private bool _autoReconnect;
    [ObservableProperty] private string? _testResult;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestCommand))]
    private bool _isTesting;
    [ObservableProperty] private string? _validationError;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSignedIn), nameof(CloudStatus))]
    private string? _cloudAccount;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand), nameof(CancelSignInCommand))]
    [NotifyPropertyChangedFor(nameof(CloudStatus))]
    private bool _isSigningIn;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CloudStatus))]
    private string? _signInError;
    [ObservableProperty] private string _rcloneRemote;
    [ObservableProperty] private string? _rcloneStatus;

    public ConnectionEditorViewModel(ConnectionProfile profile, bool isNew, ConnectionManager manager, WindowService windows, CloudApps cloudApps,
        RcloneService rclone)
    {
        _rclone = rclone;
        _rcloneRemote = profile.RcloneRemote;
        if (profile.Protocol == RemoteProtocol.Rclone) _ = LoadRemotesAsync();
        rclone.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(RcloneService.IsInstalled) or nameof(RcloneService.InstalledVersion)) OnPropertyChanged(nameof(RcloneMissing));
        };
        _original = profile;
        _manager = manager;
        _windows = windows;
        _cloudApps = cloudApps;
        _protectedRefreshToken = profile.ProtectedRefreshToken;
        _oauthClientId = profile.OAuthClientId;
        _tokenProtocol = profile.ProtectedRefreshToken is not null ? profile.Protocol : null;
        _cloudAccount = profile.CloudAccount;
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
        _networkRules = profile.NetworkRules;
        _wakeOnLanMac = profile.WakeOnLanMac;
        _wakeOnLanAddress = profile.WakeOnLanAddress;
        _wakeOnLanPort = profile.WakeOnLanPort is > 0 and not WakeOnLanPacket.DefaultPort
            ? profile.WakeOnLanPort.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
        _wakeOnConnect = profile.WakeOnConnect;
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
    public bool IsCloud => Protocol is RemoteProtocol.Dropbox or RemoteProtocol.OneDrive;
    public bool IsRclone => Protocol == RemoteProtocol.Rclone;
    public bool IsServer => !IsCloud && !IsRclone;

    public RcloneService Rclone => _rclone;
    public bool RcloneMissing => !_rclone.IsInstalled;
    public System.Collections.ObjectModel.ObservableCollection<string> RcloneRemotes { get; } = [];

    partial void OnSelectedProtocolChanged(LocalizedOption<RemoteProtocol> value)
    {
        if (value.Value == RemoteProtocol.Rclone && RcloneRemotes.Count == 0) _ = LoadRemotesAsync();
    }

    [RelayCommand]
    private async Task LoadRemotesAsync()
    {
        if (!_rclone.IsInstalled)
        {
            RcloneStatus = Loc.Get("Rclone_NotInstalled");
            return;
        }
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var remotes = await _rclone.ListRemotesAsync(cts.Token);
            RcloneRemotes.Clear();
            foreach (var r in remotes) RcloneRemotes.Add(r);
            RcloneStatus = remotes.Count == 0 ? Loc.Get("Editor_RcloneNoRemotes") : Loc.Format("Editor_RcloneRemotes", remotes.Count);
            if (string.IsNullOrWhiteSpace(RcloneRemote) && remotes.Count > 0) RcloneRemote = remotes[0];
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception or IOException)
        {
            RcloneStatus = Loc.Format("Editor_RcloneListFailed", ex.Message);
        }
    }

    [RelayCommand]
    private async Task DownloadRcloneAsync()
    {
        if (await _rclone.InstallOrUpdateAsync()) await LoadRemotesAsync();
        OnPropertyChanged(nameof(RcloneMissing));
    }

    [RelayCommand]
    private void ConfigureRclone() => _rclone.OpenConfig();

    /// <summary>Signed in to the cloud of the selected protocol (switching the protocol needs a new sign-in).</summary>
    public bool IsSignedIn => _protectedRefreshToken is not null && _tokenProtocol == Protocol;

    public string SignInText => Loc.Format("Editor_SignIn", Protocol.ToString());

    public string CloudStatus =>
        IsSigningIn ? Loc.Get("Editor_SigningIn")
        : SignInError is { } e ? Loc.Format("Editor_SignInFailed", e)
        : IsSignedIn ? Loc.Format("Editor_SignedIn", CloudAccount ?? Protocol.ToString())
        : _cloudApps.ClientId(Protocol) is null ? Loc.Format("Editor_SignInNeedsKey", Protocol.ToString())
        : Loc.Get("Editor_NotSignedIn");
    public bool IsSsh => Protocol is RemoteProtocol.Sftp or RemoteProtocol.Scp || (IsLanMirror && Transport == LanMirrorTransport.Sftp);
    public bool IsFtp => Protocol == RemoteProtocol.Ftp || (IsLanMirror && Transport == LanMirrorTransport.Ftp);
    public bool IsHttp => Protocol == RemoteProtocol.WebDav || (IsLanMirror && !IsSsh && !IsFtp);
    public bool UsesTls => (IsHttp && UseHttps) || (IsFtp && SelectedFtpSecurity.Value != FtpSecurity.None);

    public string PortPlaceholder => ConnectionProfile.DefaultPort(Protocol, SelectedFtpSecurity.Value, UseHttps, Transport)
        .ToString(System.Globalization.CultureInfo.InvariantCulture);

    public string RemotePathHint => Loc.Get(IsRclone ? "Editor_RemotePathRcloneHint" : IsCloud ? "Editor_RemotePathCloudHint" : IsHttp ? "Editor_RemotePathHttpHint" : "Editor_RemotePathHint");

    public bool WinFspMissing => !WinFspSetup.IsInstalled;

    private string Decrypt(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        try { return _manager.Secrets.Unprotect(value); }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException) { return ""; }
    }

    /// <summary>Lines of <see cref="NetworkRules"/> that are not understood (shown under the box).</summary>
    public string NetworkRulesError
    {
        get
        {
            var invalid = LanDrive.Core.Connections.NetworkRules.Invalid(NetworkRules);
            return invalid.Count == 0 ? "" : Loc.Format("Editor_NetworkRulesInvalid", string.Join(", ", invalid));
        }
    }

    public bool HasNetworkRulesError => NetworkRulesError.Length > 0;

    partial void OnNetworkRulesChanged(string value)
    {
        OnPropertyChanged(nameof(NetworkRulesError));
        OnPropertyChanged(nameof(HasNetworkRulesError));
    }

    /// <summary>Asks the network for the server's MAC address (it must be on and in this network).</summary>
    [RelayCommand]
    private async Task DetectMacAsync()
    {
        string host = CleanHost(Host);
        if (string.IsNullOrWhiteSpace(host))
        {
            WakeOnLanStatus = Loc.Get("Editor_HostRequired");
            return;
        }
        WakeOnLanStatus = Loc.Get("Editor_WolDetecting");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var mac = await ArpLookup.FindMacAsync(host, cts.Token);
        if (mac is null)
        {
            WakeOnLanStatus = Loc.Get("Editor_WolNotFound");
            return;
        }
        WakeOnLanMac = WakeOnLanPacket.Format(mac);
        WakeOnLanStatus = Loc.Format("Editor_WolFound", WakeOnLanMac);
    }

    /// <summary>Shows the current network (computed on demand: it may start netsh).</summary>
    [RelayCommand]
    private void RefreshCurrentNetwork() =>
        CurrentNetworkText = Loc.Format("Editor_CurrentNetwork", LanDrive.Core.Connections.NetworkRules.Summary(_manager.Network.Current()));

    /// <summary>Appends rules for the network the computer is in now.</summary>
    [RelayCommand]
    private void AddCurrentNetwork()
    {
        var snapshot = _manager.Network.Current();
        CurrentNetworkText = Loc.Format("Editor_CurrentNetwork", LanDrive.Core.Connections.NetworkRules.Summary(snapshot));
        var existing = NetworkRules.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToList();
        var added = LanDrive.Core.Connections.NetworkRules.Describe(snapshot).Where(l => !existing.Contains(l, StringComparer.OrdinalIgnoreCase)).ToList();
        if (added.Count == 0) return;
        existing.AddRange(added);
        NetworkRules = string.Join(Environment.NewLine, existing);
    }

    /// <summary>The edited profile, or null with <see cref="ValidationError"/> set.</summary>
    public ConnectionProfile? ToProfile()
    {
        ValidationError = null;
        string host = IsServer ? CleanHost(Host) : "";
        if (IsRclone && string.IsNullOrWhiteSpace(RcloneRemote))
        {
            ValidationError = Loc.Get("Editor_RcloneRemoteRequired");
            return null;
        }
        if (IsCloud && !IsSignedIn)
        {
            ValidationError = Loc.Format("Editor_SignInRequired", Protocol.ToString());
            return null;
        }
        if (IsServer && string.IsNullOrWhiteSpace(host))
        {
            ValidationError = Loc.Get("Editor_HostRequired");
            return null;
        }
        if (IsServer && !string.IsNullOrWhiteSpace(WakeOnLanMac) && !WakeOnLanPacket.TryParseMac(WakeOnLanMac, out _))
        {
            ValidationError = Loc.Get("Editor_WolMacInvalid");
            return null;
        }
        int wolPort = WakeOnLanPacket.DefaultPort;
        if (!string.IsNullOrWhiteSpace(WakeOnLanPort) && (!int.TryParse(WakeOnLanPort, out wolPort) || wolPort is < 1 or > 65535))
        {
            ValidationError = Loc.Get("Editor_PortInvalid");
            return null;
        }
        int port = 0;
        if (!string.IsNullOrWhiteSpace(Port) && (!int.TryParse(Port, out port) || port is < 1 or > 65535))
        {
            ValidationError = Loc.Get("Editor_PortInvalid");
            return null;
        }
        var p = _original.Clone();
        p.Name = string.IsNullOrWhiteSpace(Name) && IsCloud ? $"{Protocol} {CloudAccount}".Trim()
            : string.IsNullOrWhiteSpace(Name) && IsRclone ? RcloneRemote.Trim().TrimEnd(':') : Name.Trim();
        p.RcloneRemote = IsRclone ? RcloneRemote.Trim() : "";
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
        p.WakeOnLanMac = IsServer && WakeOnLanPacket.TryParseMac(WakeOnLanMac, out var macBytes) ? WakeOnLanPacket.Format(macBytes) : "";
        p.WakeOnLanAddress = IsServer ? WakeOnLanAddress.Trim() : "";
        p.WakeOnLanPort = wolPort;
        p.WakeOnConnect = WakeOnConnect;
        p.NetworkRules = string.Join(Environment.NewLine,
            NetworkRules.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => l.Length > 0));
        p.ProtectedRefreshToken = IsCloud ? _protectedRefreshToken : null;
        p.OAuthClientId = IsCloud ? _oauthClientId : null;
        p.CloudAccount = IsCloud ? CloudAccount : null;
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

    private bool CanSignIn() => !IsSigningIn;

    /// <summary>Opens the cloud's sign-in page in the browser and waits for the answer on http://localhost:53681/.</summary>
    [RelayCommand(CanExecute = nameof(CanSignIn))]
    private async Task SignInAsync()
    {
        var protocol = Protocol;
        var provider = CloudApps.Provider(protocol);
        string? clientId = _cloudApps.ClientId(protocol);
        SignInError = null;
        if (provider is null) return;
        if (clientId is null)
        {
            SignInError = Loc.Format("Editor_SignInNeedsKey", protocol.ToString());
            return;
        }
        _signIn = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        IsSigningIn = true;
        try
        {
            using var http = CloudFileSystem.CreateHttpClient(TimeSpan.FromSeconds(15));
            var tokens = await OAuthLogin.LoginAsync(provider, clientId, http, uri => SystemIntegration.OpenUrl(uri.AbsoluteUri), _signIn.Token,
                successHtml: SignedInPage());
            if (string.IsNullOrEmpty(tokens.RefreshToken))
                throw new RemoteException(RemoteError.AuthenticationFailed, "The cloud did not issue a refresh token.");

            // Learn the account name with the new token (also proves that it works).
            var probe = _original.Clone();
            probe.Protocol = protocol;
            probe.OAuthClientId = clientId;
            probe.ProtectedRefreshToken = _manager.Secrets.Protect(tokens.RefreshToken);
            probe.RemotePath = "";
            string refresh = tokens.RefreshToken;
            var factory = new LanDrive.Protocols.RemoteFileSystemFactory(_manager.Secrets, (_, t) => refresh = _manager.Secrets.Unprotect(t));
            await using (var fs = factory.Create(probe, new ConnectionOptions()))
            {
                await fs.ConnectAsync(_signIn.Token);
                CloudAccount = (fs as CloudFileSystem)?.AccountName;
            }
            _protectedRefreshToken = _manager.Secrets.Protect(refresh);
            _oauthClientId = clientId;
            _tokenProtocol = protocol;
            OnPropertyChanged(nameof(IsSignedIn));
            OnPropertyChanged(nameof(CloudStatus));
            if (string.IsNullOrWhiteSpace(Name)) Name = $"{protocol} {CloudAccount}".Trim();
        }
        catch (OperationCanceledException)
        {
            SignInError = Loc.Get("Editor_SignInCancelled");
        }
        catch (RemoteException ex)
        {
            SignInError = ex.Message;
        }
        finally
        {
            IsSigningIn = false;
            _signIn.Dispose();
            _signIn = null;
        }
    }

    [RelayCommand(CanExecute = nameof(IsSigningIn))]
    private void CancelSignIn() => _signIn?.Cancel();

    private static string SignedInPage() =>
        "<!doctype html><meta charset=utf-8><title>LanDrive</title><body style=\"font-family:Segoe UI,sans-serif;padding:40px\"><h2>LanDrive</h2><p>"
        + System.Net.WebUtility.HtmlEncode(Loc.Get("Editor_SignInPage")) + "</p></body>";

    /// <summary>Stops a sign-in in progress (the editor is closing).</summary>
    public void CancelPendingSignIn() => _signIn?.Cancel();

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
