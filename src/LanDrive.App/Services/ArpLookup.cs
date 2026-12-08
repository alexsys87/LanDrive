using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace LanDrive.App.Services;

/// <summary>Finds the MAC address of a computer in the local network (for Wake-on-LAN) with an ARP request.</summary>
public static partial class ArpLookup
{
    /// <summary>The MAC address of <paramref name="host"/>, or null if it is not on or not in this network.</summary>
    public static async Task<byte[]?> FindMacAsync(string host, CancellationToken ct)
    {
        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(host, out var ip) ? [ip] : await Dns.GetHostAddressesAsync(host, ct);
        }
        catch (SocketException)
        {
            return null;
        }
        foreach (var address in addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork))
        {
            var mac = await Task.Run(() => Send(address), ct);
            if (mac is not null) return mac;
        }
        return null;
    }

    private static byte[]? Send(IPAddress address)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var mac = new byte[6];
        int length = mac.Length;
        int destination = BitConverter.ToInt32(address.GetAddressBytes(), 0); // network byte order, as SendARP wants
        return SendARP(destination, 0, mac, ref length) == 0 && length == 6 ? mac : null;
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial int SendARP(int destIp, int srcIp, [Out] byte[] macAddress, ref int physicalAddressLength);
}
