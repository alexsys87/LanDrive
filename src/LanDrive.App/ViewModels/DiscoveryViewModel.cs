using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LanDrive.App.Localization;
using LanDrive.Core.Protocols.LanMirror;

namespace LanDrive.App.ViewModels;

public sealed partial class DiscoveryViewModel(IReadOnlyList<int> ports) : LocalizedViewModel
{
    private CancellationTokenSource? _cts;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand))]
    private bool _isScanning;

    [ObservableProperty] private double _progress;
    [ObservableProperty] private string? _status;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private DiscoveredServer? _selectedServer;

    public ObservableCollection<DiscoveredServer> Servers { get; } = [];

    public bool HasSelection => SelectedServer is not null;

    public string PortsText => Loc.Format("Discovery_Ports", string.Join(", ", ports));

    private bool CanScan() => !IsScanning;

    [RelayCommand(CanExecute = nameof(CanScan))]
    public async Task ScanAsync()
    {
        _cts = new CancellationTokenSource();
        IsScanning = true;
        Servers.Clear();
        Status = Loc.Get("Discovery_Scanning");
        try
        {
            var progress = new Progress<double>(p => Progress = p * 100);
            var found = await LanMirrorDiscovery.ScanAsync(ports, progress, cancellationToken: _cts.Token);
            foreach (var s in found) Servers.Add(s);
            Status = found.Count == 0 ? Loc.Get("Discovery_NothingFound") : Loc.Format("Discovery_Found", found.Count);
            SelectedServer = Servers.FirstOrDefault();
        }
        catch (OperationCanceledException)
        {
            Status = Loc.Get("Discovery_Cancelled");
        }
        finally
        {
            IsScanning = false;
        }
    }

    public void Cancel() => _cts?.Cancel();
}
