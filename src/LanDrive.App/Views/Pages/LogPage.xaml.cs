using System.Windows.Controls;
using LanDrive.App.ViewModels;

namespace LanDrive.App.Views.Pages;

public partial class LogPage : Page
{
    public LogPage(LogPageViewModel vm)
    {
        DataContext = vm;
        InitializeComponent();
    }
}
