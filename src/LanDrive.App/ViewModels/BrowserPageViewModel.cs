using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LanDrive.App.Localization;
using LanDrive.App.Services;
using LanDrive.Core.Connections;
using LanDrive.Core.Remote;

namespace LanDrive.App.ViewModels;

/// <summary>A row of the file list.</summary>
public sealed class BrowserItem(RemoteItem item, string path)
{
    public RemoteItem Item { get; } = item;
    public string Path { get; } = path;
    public string Name => Item.Name;
    public bool IsDirectory => Item.IsDirectory;
    public string SizeText => Item.IsDirectory ? "" : Formatting.Size(Item.Length);
    public string ModifiedText => Item.LastWriteTimeUtc <= DateTime.UnixEpoch ? "" : Item.LastWriteTimeUtc.ToLocalTime().ToString("g", Loc.Instance.Culture);
    public Wpf.Ui.Controls.SymbolRegular Icon => Item.IsDirectory ? Wpf.Ui.Controls.SymbolRegular.Folder24 : Wpf.Ui.Controls.SymbolRegular.Document24;
}

/// <summary>File browser of a connected server: navigate, upload, download, rename, delete.</summary>
public sealed partial class BrowserPageViewModel : LocalizedViewModel
{
    private readonly ConnectionManager _manager;
    private readonly DialogService _dialogs;
    private readonly WindowService _windows;
    private readonly LogService _log;
    private CancellationTokenSource? _transfer;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConnection))]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand), nameof(UpCommand), nameof(NewFolderCommand), nameof(UploadCommand))]
    private ConnectionSupervisor? _connection;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UpCommand))]
    private string _currentPath = "/";

    [ObservableProperty] private string? _statusText;
    [ObservableProperty] private double _progress;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelTransferCommand))]
    private bool _isBusy;

    public BrowserPageViewModel(ConnectionManager manager, DialogService dialogs, WindowService windows, LogService log)
    {
        _manager = manager;
        _dialogs = dialogs;
        _windows = windows;
        _log = log;
    }

    public ObservableCollection<ConnectionSupervisor> Connections { get; } = [];
    public ObservableCollection<BrowserItem> Items { get; } = [];

    /// <summary>Selected rows (set by the page).</summary>
    public IList<BrowserItem> Selection { get; set; } = [];

    public bool HasConnection => Connection is not null;

    /// <summary>Refreshes the list of connected servers (when the page is shown).</summary>
    public void RefreshConnections()
    {
        var connected = _manager.Supervisors.Where(s => s.State == ConnectionState.Connected).ToList();
        Connections.Clear();
        foreach (var s in connected) Connections.Add(s);
        if (Connection is null || !connected.Contains(Connection)) Connection = connected.FirstOrDefault();
    }

    /// <summary>Opens the browser on a connection (from the Connections page).</summary>
    public void Open(ConnectionSupervisor supervisor)
    {
        RefreshConnections();
        if (!Connections.Contains(supervisor)) Connections.Add(supervisor);
        Connection = supervisor;
    }

    partial void OnConnectionChanged(ConnectionSupervisor? value)
    {
        CurrentPath = "/";
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        Items.Clear();
        if (Connection is not { } c) return;
        string path = CurrentPath;
        try
        {
            var items = await c.ExecuteAsync((fs, ct) => fs.ListAsync(path, ct));
            if (path != CurrentPath || c != Connection) return;
            foreach (var i in items.OrderByDescending(i => i.IsDirectory).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase))
                Items.Add(new BrowserItem(i, RemotePath.Combine(path, i.Name)));
            StatusText = Loc.Format("Browser_Items", items.Count);
        }
        catch (RemoteException ex)
        {
            StatusText = Loc.Format("Browser_Error", ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(HasConnection))]
    private Task RefreshAsync()
    {
        Connection?.Volume?.Invalidate(CurrentPath);
        return LoadAsync();
    }

    private bool CanGoUp() => HasConnection && !RemotePath.IsRoot(CurrentPath);

    [RelayCommand(CanExecute = nameof(CanGoUp))]
    private Task UpAsync()
    {
        CurrentPath = RemotePath.GetParent(CurrentPath);
        return LoadAsync();
    }

    /// <summary>Navigates to a path typed into the address box.</summary>
    [RelayCommand]
    private Task GoToAsync(string? path)
    {
        CurrentPath = RemotePath.Normalize(path);
        return LoadAsync();
    }

    [RelayCommand]
    private Task OpenAsync(BrowserItem? item)
    {
        if (item is null) return Task.CompletedTask;
        if (item.IsDirectory)
        {
            CurrentPath = item.Path;
            return LoadAsync();
        }
        return DownloadItemsAsync([item], Path.GetTempPath(), openAfter: true);
    }

    [RelayCommand(CanExecute = nameof(HasConnection))]
    private async Task NewFolderAsync()
    {
        if (Connection is not { } c) return;
        string? name = await _dialogs.PromptAsync(Loc.Get("Browser_NewFolder"), Loc.Get("Browser_NewFolderName"), Loc.Get("Browser_Create"));
        if (name is null) return;
        string path = RemotePath.Combine(CurrentPath, name);
        await RunAsync(() => c.ExecuteAsync((fs, ct) => fs.CreateDirectoryAsync(path, ct)));
        Changed(path);
    }

    [RelayCommand]
    private async Task RenameAsync()
    {
        if (Connection is not { } c || Selection.Count != 1) return;
        var item = Selection[0];
        string? name = await _dialogs.PromptAsync(Loc.Get("Browser_Rename"), item.Name, Loc.Get("Browser_Rename"));
        if (name is null || name == item.Name) return;
        string target = RemotePath.Combine(CurrentPath, name);
        await RunAsync(() => c.ExecuteAsync((fs, ct) => fs.MoveAsync(item.Path, target, false, ct)));
        Changed(item.Path);
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (Connection is not { } c || Selection.Count == 0) return;
        var items = Selection.ToList();
        string what = items.Count == 1 ? items[0].Name : Loc.Format("Browser_NItems", items.Count);
        if (!await _dialogs.ConfirmAsync(Loc.Format("Browser_DeleteTitle", what), Loc.Get("Browser_DeleteMessage"), Loc.Get("Delete"), destructive: true))
            return;
        await TransferAsync(async ct =>
        {
            foreach (var item in items) await DeleteTreeAsync(c, item.Path, item.IsDirectory, ct);
        });
        Changed(CurrentPath + "/x");
    }

    private async Task DeleteTreeAsync(ConnectionSupervisor c, string path, bool directory, CancellationToken ct)
    {
        StatusText = Loc.Format("Browser_Deleting", RemotePath.GetName(path));
        if (directory)
        {
            var children = await c.ExecuteAsync((fs, t) => fs.ListAsync(path, t), cancellationToken: ct);
            foreach (var child in children) await DeleteTreeAsync(c, RemotePath.Combine(path, child.Name), child.IsDirectory, ct);
            await c.ExecuteAsync((fs, t) => fs.DeleteDirectoryAsync(path, t), cancellationToken: ct);
        }
        else
        {
            await c.ExecuteAsync((fs, t) => fs.DeleteFileAsync(path, t), cancellationToken: ct);
        }
    }

    [RelayCommand(CanExecute = nameof(HasConnection))]
    private Task UploadAsync() => UploadPathsAsync(_windows.PickFiles(Loc.Get("Browser_Upload")));

    /// <summary>Uploads files and folders (also dropped from Explorer) into the current folder.</summary>
    public async Task UploadPathsAsync(IReadOnlyList<string> paths)
    {
        if (Connection is not { } c || paths.Count == 0) return;
        string target = CurrentPath;
        await TransferAsync(async ct =>
        {
            foreach (var local in paths) await UploadTreeAsync(c, local, RemotePath.Combine(target, Path.GetFileName(local.TrimEnd('\\'))), ct);
        });
        Changed(target + "/x");
    }

    private async Task UploadTreeAsync(ConnectionSupervisor c, string local, string remote, CancellationToken ct)
    {
        if (Directory.Exists(local))
        {
            try { await c.ExecuteAsync((fs, t) => fs.CreateDirectoryAsync(remote, t), cancellationToken: ct); }
            catch (RemoteException ex) when (ex.Error is RemoteError.AlreadyExists or RemoteError.Other) { }
            foreach (var entry in Directory.EnumerateFileSystemEntries(local))
                await UploadTreeAsync(c, entry, RemotePath.Combine(remote, Path.GetFileName(entry)), ct);
            return;
        }
        var info = new FileInfo(local);
        string name = info.Name;
        long total = info.Length;
        var progress = new Progress<long>(done =>
        {
            Progress = total > 0 ? done * 100.0 / total : 0;
            StatusText = Loc.Format("Browser_Uploading", name, Formatting.Size(done), Formatting.Size(total));
        });
        StatusText = Loc.Format("Browser_Uploading", name, Formatting.Size(0), Formatting.Size(total));
        await c.ExecuteAsync(async (fs, t) =>
        {
            await using var stream = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await fs.UploadAsync(remote, stream, info.LastWriteTimeUtc, progress, t);
        }, Timeout.InfiniteTimeSpan, ct);
    }

    [RelayCommand]
    private async Task DownloadAsync()
    {
        if (Selection.Count == 0) return;
        var items = Selection.ToList();
        string? folder = _windows.PickFolder(Loc.Get("Browser_DownloadTo"));
        if (folder is null) return;
        await DownloadItemsAsync(items, folder, openAfter: false);
    }

    private async Task DownloadItemsAsync(IReadOnlyList<BrowserItem> items, string folder, bool openAfter)
    {
        if (Connection is not { } c) return;
        string? last = null;
        await TransferAsync(async ct =>
        {
            foreach (var item in items)
            {
                last = Path.Combine(folder, item.Name);
                await DownloadTreeAsync(c, item.Path, item.IsDirectory, item.Item.Length, last, ct);
            }
        });
        if (last is not null && File.Exists(last) && openAfter) SystemIntegration.OpenInExplorer(last);
        else if (last is not null && !openAfter) SystemIntegration.OpenInExplorer(folder);
    }

    private async Task DownloadTreeAsync(ConnectionSupervisor c, string remote, bool directory, long length, string local, CancellationToken ct)
    {
        if (directory)
        {
            Directory.CreateDirectory(local);
            var children = await c.ExecuteAsync((fs, t) => fs.ListAsync(remote, t), cancellationToken: ct);
            foreach (var child in children)
                await DownloadTreeAsync(c, RemotePath.Combine(remote, child.Name), child.IsDirectory, child.Length, Path.Combine(local, SafeName(child.Name)), ct);
            return;
        }
        string name = RemotePath.GetName(remote);
        string partial = local + ".part";
        await c.ExecuteAsync(async (fs, t) =>
        {
            await using (var source = await fs.OpenReadAsync(remote, 0, t))
            await using (var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous))
            {
                var buffer = new byte[128 * 1024];
                long done = 0;
                int n;
                var lastReport = DateTime.MinValue;
                while ((n = await source.ReadAsync(buffer, t)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, n), t);
                    done += n;
                    if ((DateTime.UtcNow - lastReport).TotalMilliseconds > 200)
                    {
                        lastReport = DateTime.UtcNow;
                        Progress = length > 0 ? done * 100.0 / length : 0;
                        StatusText = Loc.Format("Browser_Downloading", name, Formatting.Size(done), Formatting.Size(length));
                    }
                }
            }
            File.Move(partial, local, overwrite: true);
        }, Timeout.InfiniteTimeSpan, ct);
    }

    private static string SafeName(string name)
    {
        foreach (char ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch, '_');
        return name;
    }

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void CancelTransfer() => _transfer?.Cancel();

    private async Task TransferAsync(Func<CancellationToken, Task> work)
    {
        _transfer = new CancellationTokenSource();
        IsBusy = true;
        Progress = 0;
        try
        {
            await work(_transfer.Token);
            StatusText = Loc.Get("Browser_Done");
        }
        catch (OperationCanceledException)
        {
            StatusText = Loc.Get("Browser_Cancelled");
        }
        catch (Exception ex) when (ex is RemoteException or IOException or UnauthorizedAccessException)
        {
            StatusText = Loc.Format("Browser_Error", ex.Message);
            _log.Error(Connection?.Profile.DisplayName ?? "", ex.Message);
        }
        finally
        {
            IsBusy = false;
            _transfer.Dispose();
            _transfer = null;
        }
    }

    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (RemoteException ex) { StatusText = Loc.Format("Browser_Error", ex.Message); }
    }

    private void Changed(string path)
    {
        // Lists the folder again through the drive too, so that Explorer shows the change.
        if (Connection?.Volume is { } volume) _ = volume.ChangedOutsideAsync(path);
        _ = LoadAsync();
    }
}
