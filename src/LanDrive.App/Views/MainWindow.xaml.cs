using System.ComponentModel;
using System.Windows;
using LanDrive.App.Services;
using LanDrive.App.Views.Pages;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace LanDrive.App.Views;

public partial class MainWindow : FluentWindow
{
    private readonly SettingsService _settings;

    public MainWindow(IServiceProvider services, IContentDialogService contentDialogs, SettingsService settings, UpdateService updates, Navigator navigator)
    {
        _settings = settings;
        InitializeComponent();

        updates.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(UpdateService.HasRelease))
            {
                UpdateBadge.Visibility = updates.HasRelease ? Visibility.Visible : Visibility.Collapsed;
            }
        };

        contentDialogs.SetDialogHost(RootContentDialogHost);

        // Pages are resolved from DI (registered in App.ConfigureServices).
        RootNavigation.SetServiceProvider(services);
        RestorePlacement();
        navigator.NavigateRequested += (_, page) => ShowPage(page);
        Loaded += (_, _) => RootNavigation.Navigate(typeof(ConnectionsPage));
    }

    /// <summary>Opens a page (tray menu, smoke test).</summary>
    public void ShowPage(Type page) => RootNavigation.Navigate(page);

    /// <summary>Set before closing for real (exit from the tray menu); otherwise closing may hide the window.</summary>
    public bool IsExiting { get; set; }

    /// <summary>Raised when the window hides to the tray instead of closing.</summary>
    public event EventHandler? HiddenToTray;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        SavePlacement();
        if (!IsExiting && _settings.Settings.CloseToTray && !App.IsSmokeTest)
        {
            e.Cancel = true;
            Hide();
            HiddenToTray?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Shows the window on top of the others (tray, second start).</summary>
    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    /// <summary>Applies the saved size/position if it is still (mostly) on a connected screen.</summary>
    private void RestorePlacement()
    {
        if (_settings.Settings.Window is not { } p || p.Width < MinWidth || p.Height < MinHeight)
        {
            return;
        }

        var bounds = new Rect(p.Left, p.Top, p.Width, p.Height);
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var visible = Rect.Intersect(bounds, screen);
        if (visible.IsEmpty || visible.Width < 200 || visible.Height < 100)
        {
            // The monitor it was on is gone: keep the default centered placement but the size.
            Width = Math.Min(p.Width, SystemParameters.WorkArea.Width);
            Height = Math.Min(p.Height, SystemParameters.WorkArea.Height);
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = p.Left;
            Top = p.Top;
            Width = p.Width;
            Height = p.Height;
        }

        if (p.Maximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void SavePlacement()
    {
        // RestoreBounds holds the normal-state bounds while maximized or minimized.
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        if (bounds.IsEmpty || double.IsNaN(bounds.Width))
        {
            return;
        }

        _settings.Settings.Window = new WindowPlacement
        {
            Left = bounds.Left,
            Top = bounds.Top,
            Width = bounds.Width,
            Height = bounds.Height,
            Maximized = WindowState == WindowState.Maximized,
        };
        _settings.Save();
    }
}
