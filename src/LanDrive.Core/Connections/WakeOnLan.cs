using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace LanDrive.Core.Connections;

/// <summary>Wake-on-LAN "magic packet": 6 × 0xFF followed by the MAC address 16 times.</summary>
public static class WakeOnLanPacket
{
    public const int DefaultPort = 9;

    /// <summary>Accepts "AA:BB:CC:DD:EE:FF", "AA-BB-…", "AABBCCDDEEFF" and "aabb.ccdd.eeff".</summary>
    public static bool TryParseMac(string? text, out byte[] mac)
    {
        mac = [];
        if (string.IsNullOrWhiteSpace(text)) return false;
        var hex = new string([.. text.Where(c => c is not (':' or '-' or '.' or ' '))]);
        if (hex.Length != 12) return false;
        var bytes = new byte[6];
        for (int i = 0; i < 6; i++)
        {
            if (!byte.TryParse(hex.AsSpan(i * 2, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out bytes[i])) return false;
        }
        if (bytes.All(b => b == 0) || bytes.All(b => b == 0xFF)) return false;
        mac = bytes;
        return true;
    }

    /// <summary>"AA:BB:CC:DD:EE:FF".</summary>
    public static string Format(ReadOnlySpan<byte> mac) => string.Join(':', mac.ToArray().Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));

    public static byte[] Build(ReadOnlySpan<byte> mac)
    {
        if (mac.Length != 6) throw new ArgumentException("A MAC address has 6 bytes.", nameof(mac));
        var packet = new byte[6 + 16 * 6];
        packet.AsSpan(0, 6).Fill(0xFF);
        for (int i = 0; i < 16; i++) mac.CopyTo(packet.AsSpan(6 + i * 6));
        return packet;
    }
}

/// <summary>Sends Wake-on-LAN packets.</summary>
public interface IWakeOnLan
{
    /// <summary>
    /// Sends the packet for <paramref name="mac"/> to <paramref name="address"/> (a broadcast address or a host name,
    /// e.g. of a router forwarding the port), or — when empty — to the broadcast address of every local network.
    /// </summary>
    Task SendAsync(byte[] mac, string? address, int port, CancellationToken cancellationToken);
}

public sealed class UdpWakeOnLan : IWakeOnLan
{
    public async Task SendAsync(byte[] mac, string? address, int port, CancellationToken cancellationToken)
    {
        var packet = WakeOnLanPacket.Build(mac);
        if (port is <= 0 or > 65535) port = WakeOnLanPacket.DefaultPort;
        var targets = new List<(IPAddress? Local, IPAddress Target)>();
        if (!string.IsNullOrWhiteSpace(address))
        {
            var addresses = IPAddress.TryParse(address.Trim(), out var ip)
                ? [ip]
                : await Dns.GetHostAddressesAsync(address.Trim(), cancellationToken).ConfigureAwait(false);
            targets.AddRange(addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).Select(a => ((IPAddress?)null, a)));
        }
        else
        {
            foreach (var (local, prefix) in LocalIPv4())
            {
                targets.Add((local, IPAddress.Broadcast));
                if (prefix is > 0 and < 31) targets.Add((local, DirectedBroadcast(local, prefix)));
            }
            if (targets.Count == 0) targets.Add((null, IPAddress.Broadcast));
        }
        if (targets.Count == 0) throw new SocketException((int)SocketError.HostNotFound);

        int sent = 0;
        SocketException? last = null;
        foreach (var group in targets.GroupBy(t => t.Local))
        {
            try
            {
                using var udp = group.Key is { } local ? new UdpClient(new IPEndPoint(local, 0)) : new UdpClient(AddressFamily.InterNetwork);
                udp.EnableBroadcast = true;
                for (int repeat = 0; repeat < 3; repeat++)
                {
                    foreach (var (_, target) in group.Distinct())
                    {
                        await udp.SendAsync(packet, new IPEndPoint(target, port), cancellationToken).ConfigureAwait(false);
                        sent++;
                    }
                }
            }
            catch (SocketException ex)
            {
                last = ex; // an adapter without a route: the others may work
            }
        }
        if (sent == 0 && last is not null) throw last;
    }

    private static List<(IPAddress Address, int Prefix)> LocalIPv4()
    {
        var result = new List<(IPAddress, int)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var a in nic.GetIPProperties().UnicastAddresses)
                    if (a.Address.AddressFamily == AddressFamily.InterNetwork) result.Add((a.Address, a.PrefixLength));
            }
        }
        catch (NetworkInformationException) { }
        return result;
    }

    internal static IPAddress DirectedBroadcast(IPAddress address, int prefix)
    {
        var b = address.GetAddressBytes();
        uint value = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
        uint host = prefix >= 32 ? 0 : uint.MaxValue >> prefix;
        value |= host;
        return new IPAddress([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);
    }
}
