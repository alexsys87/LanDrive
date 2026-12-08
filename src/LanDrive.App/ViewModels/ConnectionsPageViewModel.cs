using System.Collections.ObjectModel;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LanDrive.App.Localization;
using LanDrive.App.Services;
using LanDrive.App.Views.Pages;
using LanDrive.Core.Connections;
using LanDrive.Mount;

namespace LanDrive.App.ViewModels;

public sealed partial class ConnectionsPageViewModel : LocalizedViewModel
{
    private readonly ConnectionManager _manager;
    private readonly DialogService _dialogs;
    private readonly WindowService _windows;
    private readonly Navigator _navigator;
    private readonly BrowserPageViewModel _browser;
    private readonly HttpClient _http;
    private readonly LogService _log;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WinFspMissing))]
    private bool _winFspInstalled;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallWinFspCommand))]
    private bool _isInstallingWinFsp;

    [ObservableProperty]
    private string? _winFspStatus;

    public ConnectionsPageViewModel(ConnectionManager manager, DialogService dialogs, WindowService windows, Navigator navigator,
        BrowserPageViewModel browser, HttpClient http, LogService log)
    {
        _manager = manager;
        _dialogs = dialogs;
        _windows = windows;
        _navigator = navigator;
        _browser = browser;
        _http = http;
        _log = log;
        _winFspInstalled = WinFspSetup.IsInstalled;
        manager.CollectionChanged += (_, _) => System.Windows.Application.Current?.Dispatcher.BeginInvoke(Rebuild);
        Rebuild();
    }

    public ObservableCollection<ConnectionItemViewModel> Items { get; } = [];

    public bool IsEmpty => Items.Count == 0;

    public bool WinFspMissing => !WinFspInstalled;

    public string SummaryText
    {
        get
        {
            int connected = Items.Count(i => i.IsConnected);
            return Items.Count == 0 ? Loc.Get("Connections_Empty") : Loc.Format("Connections_Summary", connected, Items.Count);
        }
    }

    private void Rebuild()
    {
        foreach (var item in Items) item.Dispose();
        Items.Clear();
        foreach (var s in _manager.Supervisors) Items.Add(new ConnectionItemViewModel(s, this));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(SummaryText));
    }

    internal void OnItemStateChanged() => OnPropertyChanged(nameof(SummaryText));

    [RelayCommand]
    private async Task AddAsync()
    {
        var profile = _windows.EditConnection(new ConnectionProfile(), isNew: true);
        if (profile is null) return;
        var supervisor = _manager.Add(profile);
        if (profile.AutoConnect) supervisor.Start();
        await Task.CompletedTask;
    }

    [RelayCommand]
    private void Discover()
    {
        var server = _windows.DiscoverLanMirror();
        if (server is null) return;
        var profile = new ConnectionProfile
        {
            Protocol = RemoteProtocol.LanMirror,
            Name = server.Name ?? server.Address,
            Host = server.Address,
            Port = server.Port == 8080 ? 0 : server.Port,
        };
        profile = _windows.EditConnection(profile, isNew: true);
        if (profile is null) return;
        var supervisor = _manager.Add(profile);
        if (profile.AutoConnect) supervisor.Start();
    }

    [RelayCommand]
    private void ConnectAll() => _manager.ConnectAll();

    [RelayCommand]
    private Task DisconnectAllAsync() => _manager.StopAllAsync();

    private bool CanInstallWinFsp() => !IsInstallingWinFsp;

    [RelayCommand(CanExecute = nameof(CanInstallWinFsp))]
    private async Task InstallWinFspAsync()
    {
        IsInstallingWinFsp = true;
        WinFspStatus = Loc.Get("WinFsp_Downloading");
        try
        {
            var progress = new Progress<double>(p => WinFspStatus = Loc.Format("WinFsp_DownloadingProgress", (int)(p * 100)));
            bool ok = await WinFspSetup.DownloadAndInstallAsync(_http, progress, CancellationToken.None);
            WinFspInstalled = ok;
            WinFspStatus = ok ? Loc.Get("WinFsp_Installed") : Loc.Get("WinFsp_NotInstalled");
            if (ok)
            {
                _log.Info("WinFsp", Loc.Format("WinFsp_InstalledVersion", WinFspSetup.InstalledVersion ?? "?"));
                // Reconnect so that the drives get mounted.
                foreach (var item in Items.Where(i => i.IsConnected && i.Supervisor.Profile.MountDrive))
                {
                    await item.Supervisor.StopAsync();
                    item.Supervisor.Start();
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.IO.IOException or System.ComponentModel.Win32Exception)
        {
            WinFspStatus = Loc.Format("WinFsp_InstallFailed", ex.Message);
            _log.Error("WinFsp", ex.Message);
        }
        finally
        {
            IsInstallingWinFsp = false;
        }
    }

    [RelayCommand]
    private void RefreshWinFsp() => WinFspInstalled = WinFspSetup.IsInstalled;

    internal void Browse(ConnectionItemViewModel item)
    {
        _browser.Open(item.Supervisor);
        _navigator.Navigate(typeof(BrowserPage));
    }

    internal async Task EditAsync(ConnectionItemViewModel item)
    {
        var edited = _windows.EditConnection(item.Supervisor.Profile.Clone(), isNew: false);
        if (edited is not null) await _manager.UpdateAsync(edited);
    }

    internal Task DuplicateAsync(ConnectionItemViewModel item)
    {
        var copy = item.Supervisor.Profile.Clone();
        copy.Id = Guid.NewGuid();
        copy.Name = Loc.Format("Connections_CopyName", item.Name);
        copy.DriveLetter = "";
        var edited = _windows.EditConnection(copy, isNew: true);
        if (edited is not null) _manager.Add(edited);
        return Task.CompletedTask;
    }

    /// <summary>Disconnects; asks first while saved files are still waiting to be uploaded.</summary>
    internal async Task DisconnectAsync(ConnectionItemViewModel item)
    {
        var s = item.Supervisor;
        if (s.PendingUploadCount > 0
            && !await _dialogs.ConfirmAsync(Loc.Get("Connections_PendingTitle"),
                Loc.Format("Connections_PendingMessage", s.PendingUploadCount, Formatting.Size(s.PendingUploadBytes)), Loc.Get("Connections_Disconnect")))
            return;
        await s.StopAsync();
    }

    internal async Task DeleteAsync(ConnectionItemViewModel item)
    {
        if (await _dialogs.ConfirmAsync(Loc.Format("Connections_DeleteTitle", item.Name), Loc.Get("Connections_DeleteMessage"),
                Loc.Get("Delete"), destructive: true))
            await _manager.RemoveAsync(item.Supervisor.Profile.Id);
    }

    internal async Task TrustAsync(ConnectionItemViewModel item)
    {
        if (item.UntrustedFingerprint is { } fp
            && await _dialogs.ConfirmAsync(Loc.Get("Trust_Title"), Loc.Format("Trust_Message", item.Name, fp), Loc.Get("Trust_Accept")))
            await _manager.TrustAndConnectAsync(item.Supervisor, fp);
    }
}
