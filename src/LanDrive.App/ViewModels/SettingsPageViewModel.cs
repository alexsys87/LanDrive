using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LanDrive.App.Localization;
using LanDrive.App.Services;

namespace LanDrive.App.ViewModels;

public sealed partial class SettingsPageViewModel : LocalizedViewModel
{
    private readonly SettingsService _settings;
    private readonly AppearanceService _appearance;
    private readonly DialogService _dialogs;
    private readonly UpdateService _updates;
    private readonly LogService _log;
    private readonly ConnectionManager _manager;

    [ObservableProperty]
    private LocalizedOption<AppTheme> _selectedTheme;

    [ObservableProperty]
    private LocalizedOption<LanguageMode> _selectedLanguage;

    public SettingsPageViewModel(SettingsService settings, AppearanceService appearance, DialogService dialogs, UpdateService updates,
        ConnectionsPageViewModel connections, LogService log, RcloneService rclone, ConnectionManager manager)
    {
        _manager = manager;
        _settings = settings;
        _appearance = appearance;
        _dialogs = dialogs;
        _updates = updates;
        _log = log;
        Updates = updates;
        Connections = connections;
        Rclone = rclone;
        connections.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConnectionsPageViewModel.WinFspInstalled)) OnPropertyChanged(nameof(WinFspText));
        };
        updates.PropertyChanged += OnUpdatesChanged;

        Themes = Enum.GetValues<AppTheme>().Select(t => new LocalizedOption<AppTheme>(t, $"Theme_{t}")).ToList();
        Languages =
        [
            new LocalizedOption<LanguageMode>(LanguageMode.System, "Language_System"),
            new LocalizedOption<LanguageMode>(LanguageMode.English, "Language_English"),
            new LocalizedOption<LanguageMode>(LanguageMode.Russian, "Language_Russian"),
        ];

        _selectedTheme = Themes.First(t => t.Value == settings.Settings.Theme);
        _selectedLanguage = Languages.First(l => l.Value == settings.Settings.Language);
    }

    public UpdateService Updates { get; }

    public IReadOnlyList<LocalizedOption<AppTheme>> Themes { get; }

    public IReadOnlyList<LocalizedOption<LanguageMode>> Languages { get; }

    public string VersionText => Loc.Format(
        "Settings_Version",
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?",
        RuntimeInformation.FrameworkDescription.Replace(".NET ", string.Empty, StringComparison.Ordinal));

    private bool CanCheckForUpdates() => !_updates.IsBusy;

    private bool CanDownloadUpdate() => _updates.CanDownload;

    private bool CanInstallUpdate() => _updates.HasDownload;

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private Task CheckForUpdatesAsync() => _updates.CheckAsync();

    [RelayCommand(CanExecute = nameof(CanDownloadUpdate))]
    private Task DownloadUpdateAsync() => _updates.DownloadAsync();

    [RelayCommand]
    private void CancelUpdate() => _updates.Cancel();

    [RelayCommand]
    private void OpenReleasePage() => _updates.OpenReleasePage();

    [RelayCommand]
    private void ShowUpdateInFolder() => _updates.ShowDownloadInFolder();

    /// <summary>Runs the downloaded MSI and closes the app so the installer can replace it.</summary>
    [RelayCommand(CanExecute = nameof(CanInstallUpdate))]
    private async Task InstallUpdateAsync()
    {
        if (await _dialogs.ConfirmAsync(Loc.Get("Update_InstallConfirmTitle"), Loc.Get("Update_InstallConfirmMessage"), Loc.Get("Update_Install"))
            && _updates.StartInstaller())
        {
            System.Windows.Application.Current.Shutdown();
        }
    }

    private void OnUpdatesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(UpdateService.State) or nameof(UpdateService.LastCheck) or nameof(UpdateService.Download))
        {
            CheckForUpdatesCommand.NotifyCanExecuteChanged();
            DownloadUpdateCommand.NotifyCanExecuteChanged();
            InstallUpdateCommand.NotifyCanExecuteChanged();
        }
    }

    partial void OnSelectedThemeChanged(LocalizedOption<AppTheme> value)
    {
        _settings.Settings.Theme = value.Value;
        _settings.Save();
        _appearance.ApplyTheme(value.Value);
    }

    partial void OnSelectedLanguageChanged(LocalizedOption<LanguageMode> value)
    {
        _settings.Settings.Language = value.Value;
        _settings.Save();
        AppearanceService.ApplyLanguage(value.Value);
    }

    public ConnectionsPageViewModel Connections { get; }

    private AppSettings S => _settings.Settings;

    private void Save([System.Runtime.CompilerServices.CallerMemberName] string? property = null)
    {
        _settings.Save();
        OnPropertyChanged(property);
    }

    public bool StartWithWindows
    {
        get
        {
            try { return SystemIntegration.IsAutostartEnabled; }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException) { return false; }
        }
        set
        {
            try { SystemIntegration.SetAutostart(value); }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
            {
                _log.Error("Autostart", ex.Message);
            }
            OnPropertyChanged();
        }
    }

    public bool StartMinimized { get => S.StartMinimized; set { S.StartMinimized = value; Save(); } }
    public bool CloseToTray { get => S.CloseToTray; set { S.CloseToTray = value; Save(); } }
    public bool ShowNotifications { get => S.ShowNotifications; set { S.ShowNotifications = value; Save(); } }
    public bool LogToFile { get => S.LogToFile; set { S.LogToFile = value; Save(); } }

    public double ConnectTimeout { get => S.ConnectTimeoutSeconds; set { S.ConnectTimeoutSeconds = (int)Math.Clamp(value, 2, 120); Save(); } }
    public double OperationTimeout { get => S.OperationTimeoutSeconds; set { S.OperationTimeoutSeconds = (int)Math.Clamp(value, 5, 600); Save(); } }
    public double RetryInitial { get => S.RetryInitialSeconds; set { S.RetryInitialSeconds = (int)Math.Clamp(value, 1, 600); Save(); } }
    public double RetryMax { get => S.RetryMaxSeconds; set { S.RetryMaxSeconds = (int)Math.Clamp(value, 1, 3600); Save(); } }
    public double HealthCheck { get => S.HealthCheckSeconds; set { S.HealthCheckSeconds = (int)Math.Clamp(value, 5, 600); Save(); } }
    public double KeepAlive { get => S.KeepAliveSeconds; set { S.KeepAliveSeconds = (int)Math.Clamp(value, 0, 600); Save(); } }
    public double MaxFtpConnections { get => S.MaxFtpConnections; set { S.MaxFtpConnections = (int)Math.Clamp(value, 1, 16); Save(); } }

    public bool KeepDriveWhenOffline { get => S.KeepDriveWhenOffline; set { S.KeepDriveWhenOffline = value; Save(); } }
    public double DirectoryCache { get => S.DirectoryCacheSeconds; set { S.DirectoryCacheSeconds = (int)Math.Clamp(value, 0, 3600); Save(); } }
    public bool HideDotFiles { get => S.HideDotFiles; set { S.HideDotFiles = value; Save(); } }
    public bool BlockWindowsSystemFiles { get => S.BlockWindowsSystemFiles; set { S.BlockWindowsSystemFiles = value; Save(); } }
    public bool BackgroundUploads { get => S.BackgroundUploads; set { S.BackgroundUploads = value; Save(); } }
    public bool WatchServerChanges { get => S.WatchServerChanges; set { S.WatchServerChanges = value; Save(); } }
    public double WatchInterval { get => S.WatchIntervalSeconds; set { S.WatchIntervalSeconds = (int)Math.Clamp(value, 2, 3600); Save(); } }
    public double ReadCacheMegabytes { get => S.ReadCacheMegabytes; set { S.ReadCacheMegabytes = (long)Math.Clamp(value, 0, 1 << 20); Save(); } }

    public string ReadCacheUsedText => Loc.Format("Settings_ReadCacheUsed", Formatting.Size(ConnectionManager.ReadCacheSize()));

    [RelayCommand]
    private void ClearReadCache()
    {
        long freed = _manager.ClearReadCaches();
        _log.Info("LanDrive", Loc.Format("Log_ReadCacheCleared", Formatting.Size(freed)));
        OnPropertyChanged(nameof(ReadCacheUsedText));
    }

    /// <summary>Refreshes the cache size shown when the page is opened.</summary>
    public void RefreshCacheSize() => OnPropertyChanged(nameof(ReadCacheUsedText));

    public string LanMirrorPorts
    {
        get => S.LanMirrorPorts;
        set
        {
            S.LanMirrorPorts = string.Join(", ", new AppSettings { LanMirrorPorts = value }.LanMirrorPortList());
            Save();
        }
    }

    public string WinFspText => LanDrive.Mount.WinFspSetup.IsInstalled
        ? Loc.Format("WinFsp_InstalledVersion", LanDrive.Mount.WinFspSetup.InstalledVersion ?? "?")
        : Loc.Get("WinFsp_NotInstalled");

    [RelayCommand]
    private void OpenFailedUploads()
    {
        System.IO.Directory.CreateDirectory(ConnectionManager.FailedUploadsFolder);
        SystemIntegration.OpenInExplorer(ConnectionManager.FailedUploadsFolder);
    }

    [RelayCommand]
    private void OpenDataFolder()
    {
        System.IO.Directory.CreateDirectory(SettingsService.DataFolder);
        SystemIntegration.OpenInExplorer(SettingsService.DataFolder);
    }

    [RelayCommand]
    private void OpenWinFspSite() => SystemIntegration.OpenUrl("https://winfsp.dev/");

    [RelayCommand]
    private void OpenWinFspRepository() => SystemIntegration.OpenUrl("https://github.com/winfsp/winfsp");

    [RelayCommand]
    private void OpenRepository() => SystemIntegration.OpenUrl("https://github.com/alexsys87/LanDrive");

    public string DropboxAppKey { get => S.DropboxAppKey; set { S.DropboxAppKey = (value ?? "").Trim(); Save(); } }
    public string OneDriveClientId { get => S.OneDriveClientId; set { S.OneDriveClientId = (value ?? "").Trim(); Save(); } }

    public string DropboxKeyPlaceholder => CloudApps.BuiltInDropboxAppKey is null ? Loc.Get("Settings_KeyNotSet") : Loc.Get("Settings_KeyBuiltIn");
    public string OneDriveIdPlaceholder => CloudApps.BuiltInOneDriveClientId is null ? Loc.Get("Settings_KeyNotSet") : Loc.Get("Settings_KeyBuiltIn");
    public string DropboxKeyDescription => Loc.Format("Settings_DropboxKeyDescription", LanDrive.Core.Protocols.Cloud.OAuthProvider.RedirectUri(LanDrive.Core.Protocols.Cloud.OAuthProvider.RedirectPort));
    public string OneDriveIdDescription => Loc.Format("Settings_OneDriveIdDescription", LanDrive.Core.Protocols.Cloud.OAuthProvider.RedirectUri(LanDrive.Core.Protocols.Cloud.OAuthProvider.RedirectPort));

    [RelayCommand]
    private void OpenDropboxConsole() => SystemIntegration.OpenUrl("https://www.dropbox.com/developers/apps");

    [RelayCommand]
    private void OpenEntraConsole() => SystemIntegration.OpenUrl("https://entra.microsoft.com/#view/Microsoft_AAD_RegisteredApps/ApplicationsListBlade/quickStartType~/null/sourceType/Microsoft_AAD_IAM");

    public RcloneService Rclone { get; }

    public bool RcloneAutoUpdate { get => S.RcloneAutoUpdate; set { S.RcloneAutoUpdate = value; Save(); } }
    public string RcloneConfigFile { get => S.RcloneConfigFile; set { S.RcloneConfigFile = (value ?? "").Trim().Trim('"'); Save(); } }

    public string RclonePath
    {
        get => S.RclonePath;
        set
        {
            S.RclonePath = (value ?? "").Trim().Trim('"');
            Save();
            _ = Rclone.RefreshAsync();
        }
    }

    /// <summary>Download (first time), update to the newer version, or check for one.</summary>
    [RelayCommand]
    private async Task RcloneActionAsync()
    {
        if (Rclone.CanUpdate) await Rclone.InstallOrUpdateAsync();
        else await Rclone.CheckAsync();
    }

    [RelayCommand]
    private void RcloneConfig() => Rclone.OpenConfig();

    [RelayCommand]
    private void RcloneCancel() => Rclone.Cancel();

    [RelayCommand]
    private void OpenRcloneSite() => SystemIntegration.OpenUrl("https://rclone.org/");
}
