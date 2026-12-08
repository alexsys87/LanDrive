using System.IO;
using LanDrive.App.ViewModels;
using LanDrive.App.Views;
using LanDrive.App.Views.Pages;

namespace LanDrive.App.Services;

/// <summary>
/// "--smoke-test": exercises the real UI (every page, both themes, both languages) and exits with a code:
/// 0 = passed. Used by build.yml on the Windows runner; writes %LOCALAPPDATA%\LanDrive\smoke.log.
/// Add every new page to <see cref="Pages"/>.
/// </summary>
public static class SmokeTest
{
    public const string Argument = "--smoke-test";

    private static readonly Type[] Pages = [typeof(ConnectionsPage), typeof(BrowserPage), typeof(LogPage), typeof(SettingsPage)];

    public static string LogPath => Path.Combine(SettingsService.DataFolder, "smoke.log");

    public static async Task<int> RunAsync(MainWindow window, AppearanceService appearance, IServiceProvider services)
    {
        var log = new List<string>();
        void Step(string text) => log.Add($"{DateTime.Now:HH:mm:ss.fff} {text}");

        try
        {
            await Task.Delay(1000);
            foreach (var page in Pages)
            {
                window.ShowPage(page);
                await Task.Delay(400);
                Step($"page {page.Name}");
            }

            // Windows that pages open: XAML errors only show up when they are created.
            var manager = (ConnectionManager)services.GetService(typeof(ConnectionManager))!;
            var windows = (WindowService)services.GetService(typeof(WindowService))!;
            var editorVm = new ConnectionEditorViewModel(new LanDrive.Core.Connections.ConnectionProfile(), true, manager, windows,
                (CloudApps)services.GetService(typeof(CloudApps))!, (RcloneService)services.GetService(typeof(RcloneService))!);
            var editor = new ConnectionEditorWindow(editorVm) { Owner = window };
            editor.Show();
            foreach (var protocol in editorVm.Protocols)
            {
                editorVm.SelectedProtocol = protocol;
                foreach (var transport in editorVm.Transports)
                {
                    editorVm.SelectedTransport = transport;
                    await Task.Delay(50);
                }
            }
            editorVm.UseHttps = true;
            await Task.Delay(100);
            editor.Close();
            Step("editor window");
            var discovery = new DiscoveryWindow(new DiscoveryViewModel([8080])) { Owner = window };
            discovery.Show();
            await Task.Delay(500);
            discovery.Close();
            Step("discovery window");

            foreach (var language in new[] { LanguageMode.English, LanguageMode.Russian })
            {
                AppearanceService.ApplyLanguage(language);
                await Task.Delay(300);
                Step($"language {language}");
            }

            foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark, AppTheme.System })
            {
                appearance.ApplyTheme(theme);
                await Task.Delay(300);
                Step($"theme {theme}");
            }

            Step("done");
            return 0;
        }
        catch (Exception ex)
        {
            Step("FAILED: " + ex);
            return 1;
        }
        finally
        {
            Directory.CreateDirectory(SettingsService.DataFolder);
            await File.WriteAllLinesAsync(LogPath, log);
        }
    }
}
