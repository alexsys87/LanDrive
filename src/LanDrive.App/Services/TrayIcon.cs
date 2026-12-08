using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using LanDrive.App.Localization;
using MenuItem = System.Windows.Controls.MenuItem;
using WinForms = System.Windows.Forms;

namespace LanDrive.App.Services;

/// <summary>Notification-area icon: left click shows the window, right click opens the menu (WPF, styled by WPF-UI).</summary>
public sealed partial class TrayIcon : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly ContextMenu _menu;

    public TrayIcon(Action show, Action connectAll, Func<Task> disconnectAll, Action exit)
    {
        _menu = new ContextMenu();
        _menu.Items.Add(Item("Tray_Open", show));
        _menu.Items.Add(new Separator());
        _menu.Items.Add(Item("Tray_ConnectAll", connectAll));
        _menu.Items.Add(Item("Tray_DisconnectAll", () => _ = disconnectAll()));
        _menu.Items.Add(new Separator());
        _menu.Items.Add(Item("Tray_Exit", exit));

        var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"))?.Stream;
        _icon = new WinForms.NotifyIcon
        {
            Icon = stream is null ? System.Drawing.SystemIcons.Application : new System.Drawing.Icon(stream, WinForms.SystemInformation.SmallIconSize),
            Text = "LanDrive",
            Visible = true,
        };
        _icon.MouseUp += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left) show();
            else if (e.Button == WinForms.MouseButtons.Right) OpenMenu();
        };
    }

    private static MenuItem Item(string key, Action action)
    {
        var item = new MenuItem();
        item.SetBinding(HeaderedItemsControl.HeaderProperty, new Binding($"[{key}]") { Source = Loc.Instance });
        item.Click += (_, _) => action();
        return item;
    }

    private void OpenMenu()
    {
        _menu.IsOpen = true;
        // Without this the menu does not close when clicking elsewhere.
        if (PresentationSource.FromVisual(_menu) is HwndSource source) SetForegroundWindow(source.Handle);
    }

    /// <summary>Tooltip (at most 127 characters).</summary>
    public void SetText(string text) => _icon.Text = text.Length > 127 ? text[..127] : text;

    public void Notify(string title, string text) =>
        _icon.ShowBalloonTip(5000, title, string.IsNullOrEmpty(text) ? " " : text, WinForms.ToolTipIcon.None);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);
}

/// <summary>One running copy: a second start signals the first one to show its window and exits.</summary>
public sealed class SingleInstance : IDisposable
{
    private const string Name = "LanDrive-3f5d7a7e-5c1b-4f53-9d55-2b3a1c0d9e11";
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _show;
    private RegisteredWaitHandle? _wait;

    public SingleInstance()
    {
        _mutex = new Mutex(true, $@"Local\{Name}", out bool created);
        IsFirst = created;
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{Name}-show");
    }

    public bool IsFirst { get; }

    public void SignalFirst() => _show.Set();

    public void ListenForShow(Action show) =>
        _wait = ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => Application.Current?.Dispatcher.BeginInvoke(show), null, Timeout.Infinite, false);

    public void Dispose()
    {
        _wait?.Unregister(null);
        _show.Dispose();
        if (IsFirst) _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}
