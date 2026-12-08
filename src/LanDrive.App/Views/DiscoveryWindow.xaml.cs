using System.Windows;
using LanDrive.App.ViewModels;
using Wpf.Ui.Controls;

namespace LanDrive.App.Views;

public partial class DiscoveryWindow : FluentWindow
{
    private readonly DiscoveryViewModel _vm;

    public DiscoveryWindow(DiscoveryViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        InitializeComponent();
        Loaded += async (_, _) => await vm.ScanAsync();
        Closed += (_, _) => vm.Cancel();
    }

    private void OnSelect(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedServer is null) return;
        DialogResult = true;
    }

    private void OnDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => OnSelect(sender, e);

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
