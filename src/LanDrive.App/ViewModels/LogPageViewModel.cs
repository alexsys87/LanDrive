using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using LanDrive.App.Services;

namespace LanDrive.App.ViewModels;

public sealed partial class LogPageViewModel(LogService log) : LocalizedViewModel
{
    public ObservableCollection<LogEntry> Entries => log.Entries;

    [RelayCommand]
    private void Clear() => log.Clear();

    [RelayCommand]
    private void Copy()
    {
        try { Clipboard.SetText(string.Join(Environment.NewLine, log.Entries)); }
        catch (System.Runtime.InteropServices.ExternalException) { }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        System.IO.Directory.CreateDirectory(LogService.LogFolder);
        SystemIntegration.OpenInExplorer(LogService.LogFolder);
    }
}
