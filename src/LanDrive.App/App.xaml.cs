using System.IO;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using LanDrive.App.Localization;
using LanDrive.App.Services;
using LanDrive.App.ViewModels;
using LanDrive.App.Views;
using LanDrive.App.Views.Pages;
using LanDrive.Core.Connections;
using LanDrive.Mount;
using Microsoft.Extensions.DependencyInjection;
using Wpf.Ui;

namespace LanDrive.App;

public partial class App : Application
{
    private ServiceProvider? _services;
    private SingleInstance? _instance;
    private TrayIcon? _tray;

    /// <summary>Started by CI with <see cref="SmokeTest.Argument"/>: no dialogs, the exit code is the result.</summary>
    public static bool IsSmokeTest { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        IsSmokeTest = e.Args.Contains(SmokeTest.Argument, StringComparer.OrdinalIgnoreCase);
        DispatcherUnhandledException += OnUnhandledException;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); // FTP servers with windows-1251, cp866, koi8-r names

        int mountTest = Array.FindIndex(e.Args, a => string.Equals(a, MountTest.Argument, StringComparison.OrdinalIgnoreCase));
        if (mountTest >= 0 && mountTest + 1 < e.Args.Length)
        {
            IsSmokeTest = true; // no dialogs
            string spec = e.Args[mountTest + 1];
            Dispatcher.BeginInvoke(async () => Shutdown(await Task.Run(() => MountTest.RunAsync(spec))));
            return;
        }

        if (!IsSmokeTest)
        {
            _instance = new SingleInstance();
            if (!_instance.IsFirst)
            {
                _instance.SignalFirst();
                _instance.Dispose();
                _instance = null;
                Shutdown(0);
                return;
            }
        }

        _services = ConfigureServices();
        var settings = _services.GetRequiredService<SettingsService>();

        // Language first: windows and pages created below read their texts at construction.
        AppearanceService.ApplyLanguage(settings.Settings.Language);

        var window = _services.GetRequiredService<MainWindow>();
        var appearance = _services.GetRequiredService<AppearanceService>();
        appearance.Attach(window);
        appearance.ApplyTheme(settings.Settings.Theme);
        MainWindow = window;

        if (IsSmokeTest)
        {
            window.Show();
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, async () => Shutdown(await SmokeTest.RunAsync(window, appearance, _services)));
            return;
        }

        var manager = _services.GetRequiredService<ConnectionManager>();
        _tray = new TrayIcon(window.ShowFromTray, manager.ConnectAll, manager.StopAllAsync, ExitApplication);
        manager.Notification += (_, n) => Dispatcher.BeginInvoke(() => _tray?.Notify(n.Title, n.Text));
        window.HiddenToTray += (_, _) =>
        {
            if (settings.Settings.TrayHintShown) return;
            settings.Settings.TrayHintShown = true;
            settings.Save();
            _tray.Notify("LanDrive", Loc.Get("Tray_StillRunning"));
        };
        _instance!.ListenForShow(window.ShowFromTray);
        SystemIntegration.RepairAutostart();

        bool minimized = e.Args.Contains(SystemIntegration.AutostartArgument, StringComparer.OrdinalIgnoreCase)
            || e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase)
            || settings.Settings.StartMinimized;
        if (!minimized) window.Show();

        var log = _services.GetRequiredService<LogService>();
        log.Info("LanDrive", WinFspSetup.IsInstalled
            ? Loc.Format("WinFsp_InstalledVersion", WinFspSetup.InstalledVersion ?? "?")
            : Loc.Get("WinFsp_NotInstalled"));
        manager.StartAutoConnect();
        _ = _services.GetRequiredService<UpdateService>().CheckOnStartupAsync();
        _ = _services.GetRequiredService<RcloneService>().CheckOnStartupAsync();
    }

    /// <summary>Exit from the tray menu: unmount drives, then quit.</summary>
    private void ExitApplication()
    {
        if (MainWindow is MainWindow window)
        {
            window.IsExiting = true;
            window.Close();
        }
        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _services?.Dispose(); // ConnectionManager unmounts every drive
        _instance?.Dispose();
        base.OnExit(e);
    }

    private static ServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();

        services.AddSingleton(_ =>
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(100) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("LanDrive/1.0");
            return client;
        });

        services.AddSingleton<SettingsService>();
        services.AddSingleton<AppearanceService>();
        services.AddSingleton<IContentDialogService, ContentDialogService>();
        services.AddSingleton<DialogService>();
        services.AddSingleton<UpdateService>();
        services.AddSingleton<LogService>();
        services.AddSingleton<ISecretProtector, SecretProtector>();
        services.AddSingleton<WinFspMounter>();
        services.AddSingleton<ConnectionManager>();
        services.AddSingleton<Navigator>();
        services.AddSingleton<WindowService>();
        services.AddSingleton<CloudApps>();
        services.AddSingleton<RcloneService>();

        services.AddSingleton<ConnectionsPageViewModel>();
        services.AddSingleton<BrowserPageViewModel>();
        services.AddSingleton<LogPageViewModel>();
        services.AddSingleton<SettingsPageViewModel>();
        services.AddSingleton<ConnectionsPage>();
        services.AddSingleton<BrowserPage>();
        services.AddSingleton<LogPage>();
        services.AddSingleton<SettingsPage>();
        services.AddSingleton<MainWindow>();

        return services.BuildServiceProvider();
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var log = WriteErrorLog(e.Exception);
        var message = e.Exception.Message;
        if (log != null)
        {
            message += Environment.NewLine + Environment.NewLine + log;
        }

        e.Handled = true;
        if (IsSmokeTest)
        {
            // No dialog on a CI runner: the error is in error.log and the exit code fails the step.
            Shutdown(2);
            return;
        }

        MessageBox.Show(message, Loc.Get("Error_Title"), MessageBoxButton.OK, MessageBoxImage.Error);
    }

    /// <summary>Appends the full exception to %LOCALAPPDATA%\LanDrive\error.log; returns the log path.</summary>
    private static string? WriteErrorLog(Exception exception)
    {
        try
        {
            var path = Path.Combine(SettingsService.DataFolder, "error.log");
            Directory.CreateDirectory(SettingsService.DataFolder);
            File.AppendAllText(path, $"[{DateTime.Now:O}] {exception}{Environment.NewLine}{Environment.NewLine}");
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
