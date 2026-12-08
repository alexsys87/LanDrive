using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using LanDrive.App.Localization;
using LanDrive.Core.Protocols.Rclone;

namespace LanDrive.App.Services;

/// <summary>
/// rclone for the "rclone" connections: the copy LanDrive downloads into %LOCALAPPDATA%\LanDrive\rclone (verified by
/// SHA-256, updated automatically) or the one given in the settings or found on PATH.
/// </summary>
public sealed partial class RcloneService : ObservableObject
{
    private readonly SettingsService _settings;
    private readonly LogService _log;
    private readonly RcloneInstaller _installer;
    private CancellationTokenSource? _cts;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(IsInstalled), nameof(CanUpdate), nameof(ActionText))]
    private Version? _installedVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(CanUpdate), nameof(ActionText))]
    private Version? _latestVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private bool _isBusy;

    [ObservableProperty] private double _progress;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private string? _message;

    public RcloneService(SettingsService settings, LogService log, HttpClient http)
    {
        _settings = settings;
        _log = log;
        _installer = new RcloneInstaller(http, InstallFolder);
    }

    public static string InstallFolder => Path.Combine(SettingsService.DataFolder, "rclone");

    /// <summary>The rclone that connections use, or null.</summary>
    public string? Executable => RcloneTool.Find(NonEmpty(_settings.Settings.RclonePath), _installer.CurrentExe);

    /// <summary>The rclone in use is the copy LanDrive downloaded (and may update).</summary>
    public bool IsManaged => Executable is { } exe && exe == _installer.CurrentExe;

    public bool IsInstalled => Executable is not null;

    public bool CanUpdate => !IsInstalled || (IsManaged && LatestVersion is { } latest && (InstalledVersion is null || latest > InstalledVersion));

    public string ActionText => !IsInstalled ? Loc.Get("Rclone_Download")
        : LatestVersion is { } v && CanUpdate ? Loc.Format("Rclone_UpdateTo", v.ToString(3)) : Loc.Get("Rclone_Check");

    public string StatusText
    {
        get
        {
            if (IsBusy) return Message ?? Loc.Get("Rclone_Working");
            if (Executable is not { } exe) return Loc.Get("Rclone_NotInstalled");
            string version = InstalledVersion?.ToString(3) ?? "?";
            string where = IsManaged ? Loc.Get("Rclone_Managed") : exe;
            string text = Loc.Format("Rclone_Installed", version, where);
            if (LatestVersion is { } latest && InstalledVersion is { } installed && latest > installed)
                text += " · " + Loc.Format("Rclone_NewVersion", latest.ToString(3));
            return text;
        }
    }

    /// <summary>For the connection factory.</summary>
    public RcloneSettings Settings => new(Executable, NonEmpty(_settings.Settings.RcloneConfigFile));

    private static string? NonEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Reads the version of the rclone in use.</summary>
    public async Task RefreshAsync()
    {
        InstalledVersion = Executable is { } exe ? await RcloneTool.GetVersionAsync(exe, CancellationToken.None) : null;
        OnPropertyChanged(nameof(IsManaged));
        OnPropertyChanged(nameof(StatusText));
    }

    /// <summary>Asks downloads.rclone.org for the latest version.</summary>
    public async Task CheckAsync()
    {
        try
        {
            LatestVersion = await _installer.GetLatestVersionAsync(CancellationToken.None);
            _settings.Settings.RcloneLastCheck = DateTimeOffset.UtcNow;
            _settings.Save();
            Message = null;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or TaskCanceledException)
        {
            Message = Loc.Format("Rclone_CheckFailed", ex.Message);
            _log.Warning("rclone", Message);
        }
        OnPropertyChanged(nameof(StatusText));
    }

    /// <summary>Downloads rclone (first time) or the latest version. Running connections keep their rclone until they reconnect.</summary>
    public async Task<bool> InstallOrUpdateAsync()
    {
        if (IsBusy) return false;
        _cts = new CancellationTokenSource();
        IsBusy = true;
        try
        {
            Message = Loc.Get("Rclone_Checking");
            var latest = await _installer.GetLatestVersionAsync(_cts.Token);
            LatestVersion = latest;
            Message = Loc.Format("Rclone_Downloading", latest.ToString(3));
            var progress = new Progress<double>(p =>
            {
                Progress = p * 100;
                Message = Loc.Format("Rclone_DownloadingProgress", latest.ToString(3), (int)(p * 100));
                OnPropertyChanged(nameof(StatusText));
            });
            await _installer.InstallAsync(latest, progress, _cts.Token);
            _log.Info("rclone", Loc.Format("Rclone_InstalledLog", latest.ToString(3)));
            Message = null;
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Message = null;
            _log.Error("rclone", Loc.Format("Rclone_InstallFailed", ex.Message));
            if (!App.IsSmokeTest) MessageBox.Show(Loc.Format("Rclone_InstallFailed", ex.Message), "rclone", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        catch (OperationCanceledException)
        {
            Message = null;
            return false;
        }
        finally
        {
            IsBusy = false;
            Progress = 0;
            _cts.Dispose();
            _cts = null;
            await RefreshAsync();
        }
    }

    public void Cancel() => _cts?.Cancel();

    /// <summary>At startup: version of rclone, and (at most once a day) a check for a new one; the managed copy updates itself.</summary>
    public async Task CheckOnStartupAsync()
    {
        _installer.RemoveOldVersions();
        await RefreshAsync();
        if (!IsManaged || !_settings.Settings.RcloneAutoUpdate) return;
        if (_settings.Settings.RcloneLastCheck is { } last && DateTimeOffset.UtcNow - last < TimeSpan.FromHours(20)) return;
        await CheckAsync();
        if (LatestVersion is { } latest && InstalledVersion is { } installed && latest > installed)
            await InstallOrUpdateAsync();
    }

    public async Task<IReadOnlyList<string>> ListRemotesAsync(CancellationToken ct)
    {
        if (Executable is not { } exe) return [];
        return await RcloneTool.ListRemotesAsync(exe, Settings.ConfigFile, ct);
    }

    /// <summary>Opens "rclone config" in a console window: adding Google Drive, S3 and other remotes is done there.</summary>
    public void OpenConfig()
    {
        if (Executable is not { } exe) return;
        string config = Settings.ConfigFile is { } c ? $" --config \"{c}\"" : "";
        try
        {
            Process.Start(new ProcessStartInfo("cmd.exe", $"/k \"\"{exe}\" config{config}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _log.Error("rclone", ex.Message);
        }
    }
}
