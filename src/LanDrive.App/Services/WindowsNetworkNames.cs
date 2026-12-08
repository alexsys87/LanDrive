using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using LanDrive.Core.Connections;

namespace LanDrive.App.Services;

/// <summary>
/// Names of the networks the computer is connected to: Windows network profile names (Network List Manager,
/// usually the Wi-Fi SSID or the domain) and the SSIDs from "netsh wlan show interfaces" (Windows 11 24H2 shows them
/// only when location access is allowed). Cached for a few seconds; never throws.
/// </summary>
public static partial class WindowsNetworkNames
{
    private static readonly object Lock = new();
    private static (IReadOnlyList<string> Names, DateTime Until)? _cache;

    public static INetworkEnvironment CreateEnvironment() => new SystemNetworkEnvironment(Get);

    /// <summary>Forgets the cached names (the network changed).</summary>
    public static void Invalidate()
    {
        lock (Lock) _cache = null;
    }

    public static IReadOnlyList<string> Get()
    {
        lock (Lock)
        {
            if (_cache is { } c && c.Until > DateTime.UtcNow) return c.Names;
        }
        var names = new List<string>();
        foreach (var name in ProfileNames().Concat(WifiSsids()))
            if (!string.IsNullOrWhiteSpace(name) && !names.Contains(name, StringComparer.OrdinalIgnoreCase)) names.Add(name.Trim());
        lock (Lock) _cache = (names, DateTime.UtcNow.AddSeconds(5));
        return names;
    }

    /// <summary>Connected networks from the Network List Manager (COM, late bound).</summary>
    private static List<string> ProfileNames()
    {
        var result = new List<string>();
        if (!OperatingSystem.IsWindows()) return result;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"), throwOnError: false);
            if (type is null) return result;
            object? manager = Activator.CreateInstance(type);
            if (manager is null) return result;
            // NLM_ENUM_NETWORK_CONNECTED = 1
            if (type.InvokeMember("GetNetworks", BindingFlags.InvokeMethod, null, manager, [1], System.Globalization.CultureInfo.InvariantCulture)
                is System.Collections.IEnumerable networks)
            {
                foreach (object network in networks)
                {
                    if (network.GetType().InvokeMember("GetName", BindingFlags.InvokeMethod, null, network, null, System.Globalization.CultureInfo.InvariantCulture)
                        is string name) result.Add(name);
                }
            }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or TargetInvocationException or MissingMethodException
            or InvalidCastException or NotSupportedException or ArgumentException or UnauthorizedAccessException
            or System.Runtime.InteropServices.InvalidComObjectException)
        {
        }
        return result;
    }

    private static List<string> WifiSsids()
    {
        var result = new List<string>();
        if (!OperatingSystem.IsWindows()) return result;
        try
        {
            using var process = Process.Start(new ProcessStartInfo("netsh", "wlan show interfaces")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (process is null) return result;
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(3000))
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                return result;
            }
            foreach (Match m in SsidLine().Matches(output.GetAwaiter().GetResult())) result.Add(m.Groups[1].Value.Trim());
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
        }
        return result;
    }

    [GeneratedRegex(@"^\s*SSID\s*:\s*(.+?)\s*$", RegexOptions.Multiline)]
    private static partial Regex SsidLine();
}
