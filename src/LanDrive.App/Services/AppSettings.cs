using LanDrive.Core.Connections;

namespace LanDrive.App.Services;

/// <summary>
/// Theme choice. Not named "ThemeMode": .NET 9+ WPF has System.Windows.ThemeMode,
/// and the two clash in files that import System.Windows.
/// </summary>
public enum AppTheme
{
    System,
    Light,
    Dark,
}

public enum LanguageMode
{
    System,
    English,
    Russian,
}

/// <summary>User preferences persisted between runs (settings.json).</summary>
public sealed class AppSettings
{
    /// <summary>Format version of settings.json, see <see cref="SettingsService"/> migrations.</summary>
    public const int CurrentVersion = 1;

    public int Version { get; set; }

    public AppTheme Theme { get; set; } = AppTheme.System;

    public LanguageMode Language { get; set; } = LanguageMode.System;

    public WindowPlacement? Window { get; set; }

    /// <summary>Look for a new release on GitHub at startup (at most about once a day).</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>Also offer releases marked as pre-release. Off by default.</summary>
    public bool IncludePrereleaseUpdates { get; set; }

    /// <summary>When the last successful update check happened.</summary>
    public DateTimeOffset? LastUpdateCheck { get; set; }

    /// <summary>Saved servers.</summary>
    public List<ConnectionProfile> Connections { get; set; } = [];

    // Program
    public bool CloseToTray { get; set; } = true;
    public bool StartMinimized { get; set; }
    public bool ShowNotifications { get; set; } = true;
    public bool TrayHintShown { get; set; }
    public bool LogToFile { get; set; }

    // Connection (seconds)
    public int ConnectTimeoutSeconds { get; set; } = 10;
    public int OperationTimeoutSeconds { get; set; } = 30;
    public int RetryInitialSeconds { get; set; } = 2;
    public int RetryMaxSeconds { get; set; } = 60;
    public int HealthCheckSeconds { get; set; } = 20;
    public int KeepAliveSeconds { get; set; } = 30;
    public int MaxFtpConnections { get; set; } = 4;

    // Drive
    public bool KeepDriveWhenOffline { get; set; } = true;
    public int DirectoryCacheSeconds { get; set; } = 10;
    public bool HideDotFiles { get; set; } = true;
    public bool BlockWindowsSystemFiles { get; set; } = true;
    /// <summary>Upload saved files in the background (also while the server is away).</summary>
    public bool BackgroundUploads { get; set; } = true;
    /// <summary>List open folders again regularly and tell Explorer about changes made on the server by others.</summary>
    public bool WatchServerChanges { get; set; } = true;
    public int WatchIntervalSeconds { get; set; } = 15;
    /// <summary>Read cache per connection, MB (0 — off).</summary>
    public long ReadCacheMegabytes { get; set; } = 2048;

    // Clouds: app key / client ID of the registered apps (empty — the ones built into the release, if any)
    public string DropboxAppKey { get; set; } = "";
    public string OneDriveClientId { get; set; } = "";

    // rclone
    /// <summary>rclone to use instead of the downloaded one ("" — downloaded copy, else rclone on PATH).</summary>
    public string RclonePath { get; set; } = "";
    /// <summary>rclone configuration file ("" — rclone's default, shared with the rclone command line and Rclone UI).</summary>
    public string RcloneConfigFile { get; set; } = "";
    /// <summary>Download new rclone versions automatically (only the copy LanDrive manages).</summary>
    public bool RcloneAutoUpdate { get; set; } = true;
    public DateTimeOffset? RcloneLastCheck { get; set; }

    // LanMirror
    /// <summary>HTTP ports searched for LanMirror servers, comma-separated.</summary>
    public string LanMirrorPorts { get; set; } = "8080";

    public ConnectionOptions ToConnectionOptions() => new()
    {
        ConnectTimeout = TimeSpan.FromSeconds(Math.Clamp(ConnectTimeoutSeconds, 2, 120)),
        OperationTimeout = TimeSpan.FromSeconds(Math.Clamp(OperationTimeoutSeconds, 5, 600)),
        RetryInitialDelay = TimeSpan.FromSeconds(Math.Clamp(RetryInitialSeconds, 1, 600)),
        RetryMaxDelay = TimeSpan.FromSeconds(Math.Clamp(RetryMaxSeconds, 1, 3600)),
        HealthCheckInterval = TimeSpan.FromSeconds(Math.Clamp(HealthCheckSeconds, 5, 600)),
        KeepAliveInterval = TimeSpan.FromSeconds(Math.Clamp(KeepAliveSeconds, 0, 600)),
        KeepDriveWhenOffline = KeepDriveWhenOffline,
        MaxConnections = Math.Clamp(MaxFtpConnections, 1, 16),
    };

    /// <summary>Ports for the LanMirror search, from <see cref="LanMirrorPorts"/>.</summary>
    public IReadOnlyList<int> LanMirrorPortList()
    {
        var ports = LanMirrorPorts.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(p => int.TryParse(p, out int v) ? v : 0).Where(v => v is > 0 and < 65536).Distinct().ToList();
        return ports.Count > 0 ? ports : [8080];
    }
}

/// <summary>Main window bounds (in the "normal" state) and whether it was maximized.</summary>
public sealed class WindowPlacement
{
    public double Left { get; set; }

    public double Top { get; set; }

    public double Width { get; set; }

    public double Height { get; set; }

    public bool Maximized { get; set; }
}
