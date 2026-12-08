using System.Windows.Controls;
using LanDrive.App.ViewModels;

namespace LanDrive.App.Views.Pages;

public partial class SettingsPage : Page
{
    public SettingsPage(SettingsPageViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) viewModel.RefreshCacheSize();
        };
    }
}
