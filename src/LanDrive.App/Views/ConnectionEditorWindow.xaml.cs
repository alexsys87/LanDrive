using System.Windows;
using LanDrive.App.ViewModels;
using LanDrive.Core.Connections;
using Wpf.Ui.Controls;

namespace LanDrive.App.Views;

public partial class ConnectionEditorWindow : FluentWindow
{
    private readonly ConnectionEditorViewModel _vm;

    public ConnectionEditorWindow(ConnectionEditorViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        InitializeComponent();
        Closed += (_, _) => vm.CancelPendingSignIn();
    }

    public ConnectionProfile? Result { get; private set; }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        Result = _vm.ToProfile();
        if (Result is not null) DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
