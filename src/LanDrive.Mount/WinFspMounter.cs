using System.Text;
using Fsp;
using LanDrive.Core.Connections;
using LanDrive.Core.Vfs;
using Microsoft.Win32;

namespace LanDrive.Mount;

/// <summary>Mounts <see cref="DriveVolume"/>s as Windows drives through WinFsp.</summary>
public sealed class WinFspMounter : IDriveMounter
{
    public bool IsAvailable => WinFspSetup.IsInstalled;

    /// <summary>Path of the program for the drive icon in Explorer (null — WinFsp's default icon).</summary>
    public string? DriveIconPath { get; set; }

    /// <summary>Errors of file operations on mounted drives (for the program log).</summary>
    public event EventHandler<Exception>? OperationFailed;

    public IMountedDrive Mount(DriveVolume volume, MountRequest request)
    {
        if (!IsAvailable) throw new InvalidOperationException("WinFsp is not installed.");
        try
        {
            return MountCore(volume, request);
        }
        catch (TypeInitializationException ex)
        {
            throw new InvalidOperationException("WinFsp could not be loaded: " + (ex.InnerException?.Message ?? ex.Message), ex);
        }
    }

    // Separate method: WinFsp types are touched (and winfsp-x64.dll loaded) only when WinFsp exists.
    private MountedDrive MountCore(DriveVolume volume, MountRequest request)
    {
        string label = Truncate(request.VolumeLabel, 32);
        var fs = new WinFspFileSystem(volume, label);
        fs.OperationFailed += (_, e) => OperationFailed?.Invoke(this, e);
        var host = new FileSystemHost(fs)
        {
            FileSystemName = "LanDrive",
        };
        if (request.NetworkDrive) host.Prefix = $@"\LanDrive\{ShareName(request.Name)}";

        string? letter = NormalizeLetter(request.DriveLetter);
        int status = host.Mount(letter, null, false, 0);
        if (status < 0 && letter is not null && IsLetterBusy(letter))
            throw new InvalidOperationException($"The drive letter {letter} is already in use.");
        if (status < 0)
        {
            host.Dispose();
            throw new InvalidOperationException($"WinFsp could not mount the drive (NTSTATUS 0x{status:X8}).");
        }
        string mountPoint = host.MountPoint();
        DriveIcons.Set(mountPoint, DriveIconPath, label);
        return new MountedDrive(host, mountPoint);
    }

    private static string? NormalizeLetter(string? letter)
    {
        if (string.IsNullOrWhiteSpace(letter)) return null;
        char c = char.ToUpperInvariant(letter.Trim()[0]);
        return c is >= 'A' and <= 'Z' ? $"{c}:" : null;
    }

    private static bool IsLetterBusy(string letter) =>
        DriveInfo.GetDrives().Any(d => d.Name.StartsWith(letter, StringComparison.OrdinalIgnoreCase));

    /// <summary>Letters A–Z that are not used by any drive now.</summary>
    public static IReadOnlyList<string> FreeLetters()
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        return [.. Enumerable.Range('D', 'Z' - 'D' + 1).Select(c => (char)c).Where(c => !used.Contains(c)).Select(c => c.ToString())];
    }

    /// <summary>UNC share component: letters, digits, '-', '_', '.'.</summary>
    internal static string ShareName(string name)
    {
        var sb = new StringBuilder();
        foreach (char c in name)
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        string s = sb.ToString().Trim('.', '_');
        return s.Length == 0 ? "drive" : Truncate(s, 64);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    private sealed class MountedDrive(FileSystemHost host, string mountPoint) : IMountedDrive
    {
        private int _disposed;

        public string MountPoint { get; } = mountPoint;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            DriveIcons.Remove(MountPoint);
            host.Unmount();
            host.Dispose();
        }
    }
}

/// <summary>Per-user drive icon and label in Explorer (HKCU\Software\Classes\Applications\Explorer.exe\Drives).</summary>
internal static class DriveIcons
{
    private const string Root = @"Software\Classes\Applications\Explorer.exe\Drives";

    public static void Set(string mountPoint, string? iconPath, string label)
    {
        if (mountPoint.Length < 1 || !char.IsLetter(mountPoint[0])) return;
        try
        {
            string key = $@"{Root}\{char.ToUpperInvariant(mountPoint[0])}";
            if (iconPath is not null)
            {
                using var icon = Registry.CurrentUser.CreateSubKey(key + @"\DefaultIcon");
                icon.SetValue("", $"\"{iconPath}\",0");
            }
            using var lbl = Registry.CurrentUser.CreateSubKey(key + @"\DefaultLabel");
            lbl.SetValue("", label);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            // Cosmetic only.
        }
    }

    public static void Remove(string mountPoint)
    {
        if (mountPoint.Length < 1 || !char.IsLetter(mountPoint[0])) return;
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"{Root}\{char.ToUpperInvariant(mountPoint[0])}", throwOnMissingSubKey: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
        }
    }
}
