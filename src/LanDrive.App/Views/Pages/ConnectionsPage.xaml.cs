using System.Windows.Controls;
using LanDrive.App.ViewModels;

namespace LanDrive.App.Views.Pages;

public partial class ConnectionsPage : Page
{
    public ConnectionsPage(ConnectionsPageViewModel vm)
    {
        DataContext = vm;
        InitializeComponent();
    }
}
