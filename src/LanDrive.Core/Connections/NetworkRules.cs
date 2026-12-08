using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace LanDrive.Core.Connections;

/// <summary>One active network adapter as the rules see it.</summary>
public sealed record NetworkAdapterInfo(string Name, string Description, IReadOnlyList<(IPAddress Address, int PrefixLength)> Addresses,
    IReadOnlyList<IPAddress> Gateways, string DnsSuffix);

/// <summary>The networks the computer is in right now.</summary>
public sealed record NetworkSnapshot(IReadOnlyList<NetworkAdapterInfo> Adapters, IReadOnlyList<string> NetworkNames)
{
    public static NetworkSnapshot Empty { get; } = new([], []);
}

/// <summary>Tells which networks the computer is in.</summary>
public interface INetworkEnvironment
{
    NetworkSnapshot Current();
}

/// <summary>
/// Adapters, addresses and gateways from <see cref="NetworkInterface"/>; network names (Wi-Fi SSIDs, Windows network
/// profile names) come from a platform-specific provider.
/// </summary>
public sealed class SystemNetworkEnvironment(Func<IReadOnlyList<string>>? networkNames = null) : INetworkEnvironment
{
    public NetworkSnapshot Current()
    {
        var adapters = new List<NetworkAdapterInfo>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var props = nic.GetIPProperties();
                adapters.Add(new NetworkAdapterInfo(nic.Name, nic.Description,
                    [.. props.UnicastAddresses.Select(a => (a.Address, a.PrefixLength))],
                    [.. props.GatewayAddresses.Select(g => g.Address).Where(a => !a.Equals(IPAddress.Any) && !a.Equals(IPAddress.IPv6Any))],
                    SafeDnsSuffix(props)));
            }
        }
        catch (NetworkInformationException) { }
        IReadOnlyList<string> names = [];
        try { names = networkNames?.Invoke() ?? []; }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException) { }
        return new NetworkSnapshot(adapters, names);
    }

    private static string SafeDnsSuffix(IPInterfaceProperties props)
    {
        try { return props.DnsSuffix ?? ""; }
        catch (PlatformNotSupportedException) { return ""; }
    }
}

public enum NetworkRuleKind
{
    /// <summary>Wi-Fi SSID or Windows network name (exact, any letter case; '*' wildcards).</summary>
    Network,
    /// <summary>An own address in the subnet "192.168.1.0/24" (or equal to a single address).</summary>
    Subnet,
    /// <summary>The default gateway's address.</summary>
    Gateway,
    /// <summary>The adapter's connection-specific DNS suffix ("corp.local").</summary>
    DnsSuffix,
    /// <summary>The adapter's name or description ("Ethernet", "*VPN*").</summary>
    Adapter,
}

/// <summary>
/// A condition of "connect only in these networks". Written as "kind:value" — network:, ssid:, subnet:, gateway:,
/// dns:, adapter: — or without a kind: an address or CIDR is a subnet, anything else a network name.
/// "!" in front turns it into "never in this network".
/// </summary>
public sealed record NetworkRule(NetworkRuleKind Kind, string Value, bool Negated)
{
    public static bool TryParse(string? text, out NetworkRule? rule)
    {
        rule = null;
        text = text?.Trim();
        if (string.IsNullOrEmpty(text) || text.StartsWith('#')) return false;
        bool negated = text.StartsWith('!');
        if (negated) text = text[1..].Trim();
        NetworkRuleKind kind;
        string value = text;
        int colon = text.IndexOf(':', StringComparison.Ordinal);
        string prefix = colon > 0 ? text[..colon].Trim().ToLowerInvariant() : "";
        switch (prefix)
        {
            case "network" or "ssid" or "wifi" or "name": kind = NetworkRuleKind.Network; value = text[(colon + 1)..].Trim(); break;
            case "subnet" or "ip" or "net": kind = NetworkRuleKind.Subnet; value = text[(colon + 1)..].Trim(); break;
            case "gateway" or "gw": kind = NetworkRuleKind.Gateway; value = text[(colon + 1)..].Trim(); break;
            case "dns" or "domain": kind = NetworkRuleKind.DnsSuffix; value = text[(colon + 1)..].Trim(); break;
            case "adapter" or "interface": kind = NetworkRuleKind.Adapter; value = text[(colon + 1)..].Trim(); break;
            default:
                kind = ParseSubnet(text) is not null ? NetworkRuleKind.Subnet : NetworkRuleKind.Network;
                break;
        }
        if (value.Length == 0) return false;
        if (kind is NetworkRuleKind.Subnet && ParseSubnet(value) is null) return false;
        if (kind is NetworkRuleKind.Gateway && !IPAddress.TryParse(value, out _)) return false;
        rule = new NetworkRule(kind, value, negated);
        return true;
    }

    public bool Matches(NetworkSnapshot network) => Kind switch
    {
        NetworkRuleKind.Network => network.NetworkNames.Any(n => Wildcard(Value, n)),
        NetworkRuleKind.Subnet => ParseSubnet(Value) is { } subnet
            && network.Adapters.Any(a => a.Addresses.Any(x => InSubnet(x.Address, subnet.Network, subnet.Prefix))),
        NetworkRuleKind.Gateway => IPAddress.TryParse(Value, out var gw) && network.Adapters.Any(a => a.Gateways.Any(g => g.Equals(gw))),
        NetworkRuleKind.DnsSuffix => network.Adapters.Any(a => a.DnsSuffix.Length > 0
            && (string.Equals(a.DnsSuffix, Value, StringComparison.OrdinalIgnoreCase) || Wildcard(Value, a.DnsSuffix))),
        NetworkRuleKind.Adapter => network.Adapters.Any(a => Wildcard(Value, a.Name) || Wildcard(Value, a.Description)),
        _ => false,
    };

    public override string ToString() => (Negated ? "!" : "") + Kind switch
    {
        NetworkRuleKind.Network => "network:",
        NetworkRuleKind.Subnet => "subnet:",
        NetworkRuleKind.Gateway => "gateway:",
        NetworkRuleKind.DnsSuffix => "dns:",
        _ => "adapter:",
    } + Value;

    internal static (IPAddress Network, int Prefix)? ParseSubnet(string text)
    {
        int slash = text.IndexOf('/', StringComparison.Ordinal);
        string address = slash < 0 ? text : text[..slash];
        if (!IPAddress.TryParse(address, out var ip)) return null;
        int max = ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        int prefix = max;
        if (slash >= 0 && (!int.TryParse(text[(slash + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out prefix)
            || prefix > max)) return null;
        return (ip, prefix);
    }

    internal static bool InSubnet(IPAddress address, IPAddress network, int prefix)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != network.AddressFamily) return false;
        var a = address.GetAddressBytes();
        var n = network.GetAddressBytes();
        int full = prefix / 8, rest = prefix % 8;
        for (int i = 0; i < full; i++)
            if (a[i] != n[i]) return false;
        if (rest == 0) return true;
        int mask = 0xFF << (8 - rest) & 0xFF;
        return (a[full] & mask) == (n[full] & mask);
    }

    /// <summary>Case-insensitive match where '*' stands for any text.</summary>
    internal static bool Wildcard(string pattern, string text)
    {
        if (!pattern.Contains('*', StringComparison.Ordinal)) return string.Equals(pattern, text, StringComparison.OrdinalIgnoreCase);
        var parts = pattern.Split('*');
        int pos = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part.Length == 0) continue;
            int found = text.IndexOf(part, pos, StringComparison.OrdinalIgnoreCase);
            if (found < 0 || (i == 0 && found != 0)) return false;
            pos = found + part.Length;
        }
        return parts[^1].Length == 0 || text.EndsWith(parts[^1], StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>The rules of a profile: allowed when no "!" rule matches and (if there are any) a positive rule matches.</summary>
public static class NetworkRules
{
    public static IReadOnlyList<NetworkRule> Parse(string? text)
    {
        var rules = new List<NetworkRule>();
        if (string.IsNullOrWhiteSpace(text)) return rules;
        foreach (var line in text.Split(['\r', '\n', ';'], StringSplitOptions.RemoveEmptyEntries))
            if (NetworkRule.TryParse(line, out var rule)) rules.Add(rule!);
        return rules;
    }

    /// <summary>Lines that are not valid rules (for the editor).</summary>
    public static IReadOnlyList<string> Invalid(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        return [.. text.Split(['\r', '\n', ';'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#') && !NetworkRule.TryParse(l, out _))];
    }

    public static bool Allows(IReadOnlyList<NetworkRule> rules, NetworkSnapshot network)
    {
        if (rules.Count == 0) return true;
        if (rules.Any(r => r.Negated && r.Matches(network))) return false;
        var positive = rules.Where(r => !r.Negated).ToList();
        return positive.Count == 0 || positive.Any(r => r.Matches(network));
    }

    /// <summary>Rules describing the current network: its names, else the gateway's subnet (for "Add current network").</summary>
    public static IReadOnlyList<string> Describe(NetworkSnapshot network)
    {
        var lines = new List<string>();
        foreach (var name in network.NetworkNames.Distinct(StringComparer.OrdinalIgnoreCase)) lines.Add("network:" + name);
        foreach (var adapter in network.Adapters.Where(a => a.Gateways.Count > 0))
        {
            foreach (var (address, prefix) in adapter.Addresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork))
            {
                var bytes = address.GetAddressBytes();
                int p = prefix is > 0 and <= 32 ? prefix : 24;
                uint value = (uint)(bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3]);
                uint mask = p == 0 ? 0 : uint.MaxValue << (32 - p);
                value &= mask;
                var network4 = new IPAddress([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);
                string line = $"subnet:{network4}/{p}";
                if (!lines.Contains(line)) lines.Add(line);
            }
        }
        return lines;
    }

    /// <summary>One-line summary of the current network for the editor.</summary>
    public static string Summary(NetworkSnapshot network)
    {
        var parts = new List<string>();
        parts.AddRange(network.NetworkNames.Distinct(StringComparer.OrdinalIgnoreCase));
        foreach (var adapter in network.Adapters.Where(a => a.Gateways.Count > 0))
        {
            var v4 = adapter.Addresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => $"{a.Address}/{a.PrefixLength}");
            parts.Add($"{adapter.Name} ({string.Join(", ", v4)}; gw {string.Join(", ", adapter.Gateways)})");
        }
        return parts.Count == 0 ? "—" : string.Join(" · ", parts);
    }
}
