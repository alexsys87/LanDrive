using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace LanDrive.App.Services;

public enum LogLevel { Info, Warning, Error }

public sealed record LogEntry(DateTime Time, LogLevel Level, string Source, string Message)
{
    public string TimeText => Time.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
    public override string ToString() => $"{Time:yyyy-MM-dd HH:mm:ss} [{Level}] {Source}: {Message}";
}

/// <summary>Program log: the last entries for the Log page and, if enabled, a daily file.</summary>
public sealed class LogService
{
    private const int MaxEntries = 2000;
    private readonly SettingsService _settings;
    private readonly object _fileLock = new();

    public LogService(SettingsService settings) => _settings = settings;

    public ObservableCollection<LogEntry> Entries { get; } = [];

    public static string LogFolder => Path.Combine(SettingsService.DataFolder, "logs");

    public void Info(string source, string message) => Write(LogLevel.Info, source, message);
    public void Warning(string source, string message) => Write(LogLevel.Warning, source, message);
    public void Error(string source, string message) => Write(LogLevel.Error, source, message);

    public void Write(LogLevel level, string source, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, source, message);
        if (_settings.Settings.LogToFile) AppendToFile(entry);
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Entries.Add(entry);
            while (Entries.Count > MaxEntries) Entries.RemoveAt(0);
        });
    }

    public void Clear() => Entries.Clear();

    private void AppendToFile(LogEntry entry)
    {
        try
        {
            lock (_fileLock)
            {
                Directory.CreateDirectory(LogFolder);
                File.AppendAllText(Path.Combine(LogFolder, $"landrive-{entry.Time:yyyyMMdd}.log"), entry + Environment.NewLine);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
