using System.Windows;
using LanDrive.App.ViewModels;
using LanDrive.App.Views;
using LanDrive.Core.Connections;
using LanDrive.Core.Protocols.LanMirror;
using Microsoft.Win32;

namespace LanDrive.App.Services;

/// <summary>Modal windows and system pickers used by view models.</summary>
public sealed class WindowService(IServiceProvider services, SettingsService settings)
{
    private static Window? Owner => Application.Current?.MainWindow is { IsVisible: true } w ? w : null;

    /// <summary>Shows the connection editor; returns the edited profile or null if cancelled.</summary>
    public ConnectionProfile? EditConnection(ConnectionProfile profile, bool isNew)
    {
        var manager = (ConnectionManager)services.GetService(typeof(ConnectionManager))!;
        var cloudApps = (CloudApps)services.GetService(typeof(CloudApps))!;
        var rclone = (RcloneService)services.GetService(typeof(RcloneService))!;
        var vm = new ConnectionEditorViewModel(profile, isNew, manager, this, cloudApps, rclone);
        var window = new ConnectionEditorWindow(vm) { Owner = Owner };
        return window.ShowDialog() == true ? window.Result : null;
    }

    /// <summary>Searches the local network for LanMirror servers; returns the chosen one.</summary>
    public DiscoveredServer? DiscoverLanMirror()
    {
        var vm = new DiscoveryViewModel(settings.Settings.LanMirrorPortList());
        var window = new DiscoveryWindow(vm) { Owner = Owner };
        return window.ShowDialog() == true ? vm.SelectedServer : null;
    }

    public string? PickFile(string title)
    {
        var dialog = new OpenFileDialog { Title = title, CheckFileExists = true };
        return Show(dialog) ? dialog.FileName : null;
    }

    public string[] PickFiles(string title)
    {
        var dialog = new OpenFileDialog { Title = title, Multiselect = true, CheckFileExists = true };
        return Show(dialog) ? dialog.FileNames : [];
    }

    public string? PickFolder(string title)
    {
        var dialog = new OpenFolderDialog { Title = title };
        return Show(dialog) ? dialog.FolderName : null;
    }

    private static bool Show(CommonDialog dialog) => (Owner is { } owner ? dialog.ShowDialog(owner) : dialog.ShowDialog()) == true;
}
