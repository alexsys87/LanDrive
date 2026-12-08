using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using LanDrive.App.Localization;
using LanDrive.App.Services;
using LanDrive.Core.Connections;
using LanDrive.Core.Remote;

namespace LanDrive.App.ViewModels;

/// <summary>One card on the Connections page: status of a <see cref="ConnectionSupervisor"/> and its actions.</summary>
public sealed partial class ConnectionItemViewModel : LocalizedViewModel, IDisposable
{
    private readonly ConnectionsPageViewModel _owner;
    private readonly DispatcherTimer _timer;

    public ConnectionItemViewModel(ConnectionSupervisor supervisor, ConnectionsPageViewModel owner)
    {
        Supervisor = supervisor;
        _owner = owner;
        supervisor.Changed += OnSupervisorChanged;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => OnPropertyChanged(nameof(StatusText));
        UpdateTimer();
    }

    public ConnectionSupervisor Supervisor { get; }
    private ConnectionProfile Profile => Supervisor.Profile;

    public string Name => Profile.DisplayName;

    public string Address
    {
        get
        {
            if (Profile.Protocol == RemoteProtocol.Rclone)
                return LanDrive.Core.Protocols.Rclone.RcloneTool.RemoteSpec(Profile.RcloneRemote, Profile.RemotePath);
            if (Profile.IsCloud)
                return (Profile.CloudAccount ?? Profile.Protocol.ToString()) + (string.IsNullOrWhiteSpace(Profile.RemotePath) ? "" : " · " + Profile.RemotePath);
            bool http = Profile.Protocol == RemoteProtocol.WebDav
                || (Profile.Protocol == RemoteProtocol.LanMirror && Profile.LanMirrorTransport is LanMirrorTransport.Auto or LanMirrorTransport.WebDav or LanMirrorTransport.Http);
            if (http) return Protocols.RemoteFileSystemFactory.BaseUri(Profile).ToString();
            string user = string.IsNullOrEmpty(Profile.UserName) ? "" : Profile.UserName + "@";
            string path = string.IsNullOrWhiteSpace(Profile.RemotePath) ? "" : " " + Profile.RemotePath;
            return $"{user}{Profile.Host}:{Profile.EffectivePort}{path}";
        }
    }

    public string ProtocolText => Profile.Protocol switch
    {
        RemoteProtocol.Ftp when Profile.FtpSecurity != FtpSecurity.None => "FTPS",
        RemoteProtocol.LanMirror => "LanMirror",
        RemoteProtocol.Dropbox => "Dropbox",
        RemoteProtocol.OneDrive => "OneDrive",
        RemoteProtocol.Rclone => "rclone",
        RemoteProtocol.WebDav => Profile.UseHttps ? "WebDAV (HTTPS)" : "WebDAV",
        _ => Profile.Protocol.ToString().ToUpperInvariant(),
    };

    public ConnectionState State => Supervisor.State;
    public bool IsConnected => Supervisor.State == ConnectionState.Connected;
    public bool IsActive => Supervisor.IsRunning || IsConnected;
    public bool IsWaiting => Supervisor.State is ConnectionState.WaitingForServer or ConnectionState.Connecting or ConnectionState.WaitingForNetwork;
    public bool IsError => Supervisor.State == ConnectionState.Error;
    public string? MountPoint => Supervisor.MountPoint;

    /// <summary>The "Wake up" button: Wake-on-LAN is set up and the server is not connected.</summary>
    public bool ShowWake => Supervisor.CanWake && !IsConnected;
    public bool HasDrive => MountPoint is not null;

    /// <summary>Fingerprint offered for trust after the server's key or certificate was rejected.</summary>
    public string? UntrustedFingerprint =>
        Supervisor.State == ConnectionState.Error && Supervisor.LastException is { Error: RemoteError.UntrustedHost, Fingerprint: { } fp } ? fp : null;

    public bool NeedsTrust => UntrustedFingerprint is not null;

    public string TrustText => Loc.Format("Connections_TrustText", UntrustedFingerprint ?? "");

    public string StatusText
    {
        get
        {
            string text = BaseStatusText;
            int count = Supervisor.PendingUploadCount;
            if (count > 0)
                text += " · " + Loc.Format("Status_Uploads", count, Formatting.Size(Supervisor.PendingUploadBytes));
            return text;
        }
    }

    private string BaseStatusText
    {
        get
        {
            var s = Supervisor;
            switch (s.State)
            {
                case ConnectionState.Connected:
                    string text = Loc.Format("Status_Connected", s.Transport ?? "");
                    if (s.MountPoint is { } mp) text += " · " + Loc.Format("Status_Drive", mp);
                    else if (s.MountError is { } me) text += " · " + Loc.Format("Status_NoDrive", me);
                    return text;
                case ConnectionState.Connecting:
                    return Loc.Get("Status_Connecting");
                case ConnectionState.WaitingForServer when s.IsWaking:
                    string waking = Loc.Get("Status_Waking");
                    if (s.MountPoint is { } wakingDrive) waking += " · " + Loc.Format("Status_DriveOffline", wakingDrive);
                    return waking;
                case ConnectionState.WaitingForServer:
                    string wait = s.NextRetryUtc is { } next && next > DateTime.UtcNow
                        ? Loc.Format("Status_WaitingRetry", Math.Ceiling((next - DateTime.UtcNow).TotalSeconds))
                        : Loc.Get("Status_Waiting");
                    if (s.MountPoint is { } drive) wait += " · " + Loc.Format("Status_DriveOffline", drive);
                    return string.IsNullOrEmpty(s.LastError) ? wait : wait + " — " + s.LastError;
                case ConnectionState.WaitingForNetwork:
                    string network = Loc.Get("Status_WaitingForNetwork");
                    if (s.MountPoint is { } offlineDrive) network += " · " + Loc.Format("Status_DriveOffline", offlineDrive);
                    return network;
                case ConnectionState.Error:
                    return Loc.Get("Status_Error") + ": " + s.LastError;
                default:
                    return Loc.Get("Status_Disconnected");
            }
        }
    }

    private void OnSupervisorChanged(object? sender, EventArgs e) =>
        Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            OnPropertyChanged(string.Empty);
            UpdateTimer();
            ConnectCommand.NotifyCanExecuteChanged();
            DisconnectCommand.NotifyCanExecuteChanged();
            OpenDriveCommand.NotifyCanExecuteChanged();
            BrowseCommand.NotifyCanExecuteChanged();
            _owner.OnItemStateChanged();
        });

    private void UpdateTimer()
    {
        if (Supervisor.State == ConnectionState.WaitingForServer) _timer.Start();
        else _timer.Stop();
    }

    private bool CanConnect() => !IsActive;
    private bool CanDisconnect() => IsActive;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private void Connect() => Supervisor.Start();

    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    private Task DisconnectAsync() => _owner.DisconnectAsync(this);

    [RelayCommand]
    private void RetryNow() => Supervisor.RetryNow();

    [RelayCommand]
    private Task WakeAsync() => Supervisor.WakeAsync();

    [RelayCommand(CanExecute = nameof(HasDrive))]
    private void OpenDrive()
    {
        if (MountPoint is { } mp) SystemIntegration.OpenInExplorer(mp + "\\");
    }

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private void Browse() => _owner.Browse(this);

    [RelayCommand]
    private Task EditAsync() => _owner.EditAsync(this);

    [RelayCommand]
    private Task DuplicateAsync() => _owner.DuplicateAsync(this);

    [RelayCommand]
    private Task DeleteAsync() => _owner.DeleteAsync(this);

    [RelayCommand]
    private Task TrustAsync() => _owner.TrustAsync(this);

    public void Dispose()
    {
        Supervisor.Changed -= OnSupervisorChanged;
        _timer.Stop();
    }
}
