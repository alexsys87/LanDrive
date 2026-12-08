using System.IO;
using System.Net.NetworkInformation;
using LanDrive.App.Localization;
using LanDrive.Core.Connections;
using LanDrive.Core.Remote;
using LanDrive.Core.Vfs;
using LanDrive.Mount;
using LanDrive.Protocols;

namespace LanDrive.App.Services;

/// <summary>
/// Owns the saved connections and their supervisors: auto-connect at startup, reconnect when the network
/// changes, persistence, log and notifications. Unmounts every drive when the program exits.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly SettingsService _settings;
    private readonly ISecretProtector _secrets;
    private readonly LogService _log;
    private readonly WinFspMounter _mounter;
    private readonly IRemoteFileSystemFactory _factory;
    private readonly IReachability _reachability = new TcpReachability();
    private readonly INetworkEnvironment _network = WindowsNetworkNames.CreateEnvironment();
    private readonly IWakeOnLan _wakeOnLan = new UdpWakeOnLan();
    private readonly List<ConnectionSupervisor> _supervisors = [];
    private readonly Dictionary<Guid, ConnectionState> _lastStates = [];
    private readonly Dictionary<Guid, string?> _lastMounts = [];
    private bool _disposed;

    public ConnectionManager(SettingsService settings, ISecretProtector secrets, LogService log, WinFspMounter mounter, RcloneService rclone)
    {
        _settings = settings;
        _secrets = secrets;
        _log = log;
        _mounter = mounter;
        _mounter.DriveIconPath = Environment.ProcessPath;
        _mounter.OperationFailed += (_, ex) => _log.Warning("Drive", ex.Message);
        _factory = new RemoteFileSystemFactory(secrets, OnRefreshTokenChanged, () => rclone.Settings);
        foreach (var profile in settings.Settings.Connections) _supervisors.Add(CreateSupervisor(profile));
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
    }

    public IReadOnlyList<ConnectionSupervisor> Supervisors
    {
        get { lock (_supervisors) return [.. _supervisors]; }
    }

    public bool IsWinFspInstalled => _mounter.IsAvailable;

    public ISecretProtector Secrets => _secrets;

    /// <summary>The networks the computer is in (for "connect only in these networks").</summary>
    public INetworkEnvironment Network => _network;

    public IRemoteFileSystemFactory Factory => _factory;

    /// <summary>The list of connections changed (added, replaced, removed).</summary>
    public event EventHandler? CollectionChanged;

    /// <summary>A message for a tray notification: (title, text).</summary>
    public event EventHandler<(string Title, string Text)>? Notification;

    public static string CacheRoot => Path.Combine(SettingsService.DataFolder, "cache");

    public static string FailedUploadsFolder => Path.Combine(SettingsService.DataFolder, "Failed uploads");

    public ConnectionSupervisor? Find(Guid id)
    {
        lock (_supervisors) return _supervisors.FirstOrDefault(s => s.Profile.Id == id);
    }

    /// <summary>Connects the profiles marked "connect at startup".</summary>
    public void StartAutoConnect()
    {
        foreach (var s in Supervisors.Where(s => s.Profile.AutoConnect)) s.Start();
    }

    public ConnectionSupervisor Add(ConnectionProfile profile)
    {
        _settings.Settings.Connections.Add(profile);
        _settings.Save();
        var supervisor = CreateSupervisor(profile);
        lock (_supervisors) _supervisors.Add(supervisor);
        _log.Info(profile.DisplayName, Loc.Get("Log_Added"));
        CollectionChanged?.Invoke(this, EventArgs.Empty);
        return supervisor;
    }

    /// <summary>Saves a changed profile; a running connection is restarted with the new settings.</summary>
    public async Task UpdateAsync(ConnectionProfile profile)
    {
        var old = Find(profile.Id);
        bool wasRunning = old?.IsRunning == true || old?.State is ConnectionState.Connected;
        if (old is not null)
        {
            await old.StopAsync();
            old.Dispose();
        }
        var list = _settings.Settings.Connections;
        int index = list.FindIndex(p => p.Id == profile.Id);
        if (index >= 0) list[index] = profile;
        else list.Add(profile);
        _settings.Save();
        var supervisor = CreateSupervisor(profile);
        lock (_supervisors)
        {
            int i = old is null ? -1 : _supervisors.IndexOf(old);
            if (i >= 0) _supervisors[i] = supervisor;
            else _supervisors.Add(supervisor);
        }
        CollectionChanged?.Invoke(this, EventArgs.Empty);
        if (wasRunning) supervisor.Start();
    }

    public async Task RemoveAsync(Guid id)
    {
        var supervisor = Find(id);
        if (supervisor is null) return;
        await supervisor.StopAsync();
        supervisor.Dispose();
        lock (_supervisors) _supervisors.Remove(supervisor);
        _settings.Settings.Connections.RemoveAll(p => p.Id == id);
        _settings.Save();
        try { Directory.Delete(Path.Combine(CacheRoot, id.ToString("N")), recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        CollectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Trusts the host key or certificate the server presented and connects again.</summary>
    public async Task TrustAndConnectAsync(ConnectionSupervisor supervisor, string fingerprint)
    {
        var profile = supervisor.Profile.Clone();
        bool ssh = profile.Protocol is RemoteProtocol.Sftp or RemoteProtocol.Scp
            || (profile.Protocol == RemoteProtocol.LanMirror && profile.LanMirrorTransport == LanMirrorTransport.Sftp);
        if (ssh) profile.TrustedHostKey = fingerprint;
        else profile.TrustedCertificate = fingerprint;
        await UpdateAsync(profile);
        Find(profile.Id)?.Start();
    }

    public Task StopAllAsync() => Task.WhenAll(Supervisors.Select(s => s.StopAsync()));

    public void ConnectAll()
    {
        foreach (var s in Supervisors) s.Start();
    }

    /// <summary>A cloud rotated its refresh token (OneDrive does on every refresh): keep the new one.</summary>
    private void OnRefreshTokenChanged(ConnectionProfile profile, string protectedToken)
    {
        lock (_settings)
        {
            profile.ProtectedRefreshToken = protectedToken;
            var saved = _settings.Settings.Connections.FirstOrDefault(p => p.Id == profile.Id);
            if (saved is not null) saved.ProtectedRefreshToken = protectedToken;
            _settings.Save();
        }
    }

    private ConnectionSupervisor CreateSupervisor(ConnectionProfile profile)
    {
        var supervisor = new ConnectionSupervisor(profile, _factory, _reachability, _mounter,
            () => _settings.Settings.ToConnectionOptions(), CreateVolume, _network)
        {
            WakeOnLan = _wakeOnLan,
        };
        supervisor.Changed += OnSupervisorChanged;
        supervisor.WakeSent += (_, error) =>
        {
            if (error is null) _log.Info(profile.DisplayName, Loc.Format("Log_WakeSent", profile.WakeOnLanMac));
            else _log.Warning(profile.DisplayName, Loc.Format("Log_WakeFailed", error.Message));
        };
        supervisor.OnlineChanged += OnOnlineChanged;
        return supervisor;
    }

    private DriveVolume CreateVolume(ConnectionSupervisor supervisor)
    {
        var s = _settings.Settings;
        var volume = new DriveVolume(supervisor, new DriveVolumeOptions
        {
            CacheDirectory = Path.Combine(CacheRoot, supervisor.Profile.Id.ToString("N")),
            FailedUploadsDirectory = FailedUploadsFolder,
            DirectoryCacheTtl = TimeSpan.FromSeconds(Math.Clamp(s.DirectoryCacheSeconds, 0, 3600)),
            ReadOnly = supervisor.Profile.ReadOnly,
            HideDotFiles = s.HideDotFiles,
            BlockWindowsSystemFiles = s.BlockWindowsSystemFiles,
            BackgroundUploads = s.BackgroundUploads,
            ReadCacheBytes = Math.Clamp(s.ReadCacheMegabytes, 0, 1L << 20) * 1024 * 1024,
            ChangePollInterval = s.WatchServerChanges ? TimeSpan.FromSeconds(Math.Clamp(s.WatchIntervalSeconds, 2, 3600)) : TimeSpan.Zero,
        });
        int lastPending = volume.PendingUploadCount;
        volume.UploadsChanged += (_, _) =>
        {
            int now = volume.PendingUploadCount;
            if (Interlocked.Exchange(ref lastPending, now) > 0 && now == 0) _log.Info(supervisor.Profile.DisplayName, Loc.Get("Log_UploadsDone"));
        };
        if (volume.PendingUploadCount > 0)
            _log.Info(supervisor.Profile.DisplayName, Loc.Format("Log_UploadsResumed", volume.PendingUploadCount, Formatting.Size(volume.PendingUploadBytes)));
        volume.UploadFailed += (_, f) =>
        {
            string text = Loc.Format("Notify_UploadFailedText", f.RemotePath, f.Error, f.SavedCopy);
            _log.Error(supervisor.Profile.DisplayName, text);
            Notify(Loc.Get("Notify_UploadFailedTitle"), text);
        };
        return volume;
    }

    private void OnSupervisorChanged(object? sender, EventArgs e)
    {
        if (sender is not ConnectionSupervisor s) return;
        ConnectionState previous;
        lock (_lastStates)
        {
            _lastStates.TryGetValue(s.Profile.Id, out previous);
            if (previous == s.State && s.State != ConnectionState.Connected) return;
            _lastStates[s.Profile.Id] = s.State;
        }
        string name = s.Profile.DisplayName;
        switch (s.State)
        {
            case ConnectionState.Connecting when previous != ConnectionState.Connecting:
                _log.Info(name, Loc.Format("Log_Connecting", $"{s.Profile.Host}:{s.Profile.EffectivePort}"));
                break;
            case ConnectionState.Connected when previous != ConnectionState.Connected:
                _log.Info(name, Loc.Format("Log_Connected", s.Transport ?? "", s.MountPoint ?? "—"));
                break;
            case ConnectionState.Connected when s.MountError is { } mountError:
                _log.Warning(name, Loc.Format("Log_MountFailed", mountError));
                break;
            case ConnectionState.WaitingForNetwork when previous != ConnectionState.WaitingForNetwork:
                _log.Info(name, Loc.Get("Log_WaitingForNetwork"));
                break;
            case ConnectionState.WaitingForServer when previous != ConnectionState.WaitingForServer:
                _log.Warning(name, Loc.Format("Log_Waiting", s.LastError ?? ""));
                break;
            case ConnectionState.Error:
                _log.Error(name, s.LastError ?? "");
                if (previous != ConnectionState.Error) Notify(name, s.LastError ?? Loc.Get("Status_Error"));
                break;
            case ConnectionState.Disconnected when previous != ConnectionState.Disconnected:
                _log.Info(name, Loc.Get("Log_Disconnected"));
                break;
        }
    }

    private void OnOnlineChanged(object? sender, bool online)
    {
        if (sender is not ConnectionSupervisor s) return;
        string name = s.Profile.DisplayName;
        if (online)
        {
            bool newDrive;
            lock (_lastMounts)
            {
                newDrive = s.MountPoint is not null && (!_lastMounts.TryGetValue(s.Profile.Id, out var last) || last != s.MountPoint);
                _lastMounts[s.Profile.Id] = s.MountPoint;
            }
            if (newDrive && s.Profile.OpenExplorerOnMount) SystemIntegration.OpenInExplorer(s.MountPoint + "\\");
        }
        Notify(name, online
            ? Loc.Format("Notify_Connected", s.MountPoint ?? s.Transport ?? "")
            : Loc.Get("Notify_Lost"));
    }

    private void Notify(string title, string text)
    {
        if (_settings.Settings.ShowNotifications) Notification?.Invoke(this, (title, text));
    }

    /// <summary>Deletes the read cache of every connection (pending uploads are kept).</summary>
    public long ClearReadCaches()
    {
        long freed = 0;
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in Supervisors)
        {
            if (s.Volume?.Cache is { } cache)
            {
                freed += cache.TotalBytes;
                cache.Clear();
                active.Add(Path.GetFullPath(cache.Folder));
            }
        }
        if (Directory.Exists(CacheRoot))
        {
            foreach (var folder in Directory.EnumerateDirectories(CacheRoot, "read", SearchOption.AllDirectories).ToList())
            {
                if (active.Contains(Path.GetFullPath(folder))) continue; // in use: emptied above
                try
                {
                    freed += new DirectoryInfo(folder).EnumerateFiles().Where(f => f.Extension == ".data").Sum(f => f.Length);
                    Directory.Delete(folder, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        return freed;
    }

    /// <summary>Size of the read caches on disk.</summary>
    public static long ReadCacheSize()
    {
        if (!Directory.Exists(CacheRoot)) return 0;
        try
        {
            return Directory.EnumerateDirectories(CacheRoot, "read", SearchOption.AllDirectories)
                .SelectMany(d => new DirectoryInfo(d).EnumerateFiles("*.data")).Sum(f => f.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        WindowsNetworkNames.Invalidate();
        foreach (var s in Supervisors) s.NetworkChanged();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
        // Unmount every drive; a pending upload gets a bounded time.
        var stop = StopAllAsync();
        stop.Wait(TimeSpan.FromSeconds(15));
    }
}
