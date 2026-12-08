using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace LanDrive.Core.Protocols.LanMirror;

/// <summary>A LanMirror server found in the local network.</summary>
public sealed record DiscoveredServer(string Address, int Port, string? Name, bool WebDav, bool RequiresPassword)
{
    public string Url => $"http://{(Address.Contains(':') ? $"[{Address}]" : Address)}:{Port}/";
}

/// <summary>
/// Finds LanMirror servers: tries a TCP connection to the given ports on every address of the local IPv4
/// networks (at most a /24 around each adapter address) and checks the "Server: LanMirror" header.
/// </summary>
public static partial class LanMirrorDiscovery
{
    public static IReadOnlyList<int> DefaultPorts { get; } = [8080];

    public static async Task<IReadOnlyList<DiscoveredServer>> ScanAsync(IEnumerable<int> ports, IProgress<double>? progress = null,
        TimeSpan? connectTimeout = null, CancellationToken cancellationToken = default)
    {
        var targets = (from address in CandidateAddresses() from port in ports.Distinct() select (address, port)).ToList();
        var found = new ConcurrentBag<DiscoveredServer>();
        var timeout = connectTimeout ?? TimeSpan.FromMilliseconds(400);
        int done = 0;
        using var http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(2), UseCookies = false, AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(4),
        };
        await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 64, CancellationToken = cancellationToken },
            async (target, ct) =>
            {
                try
                {
                    if (await IsPortOpenAsync(target.address, target.port, timeout, ct).ConfigureAwait(false))
                    {
                        var server = await IdentifyAsync(http, target.address.ToString(), target.port, ct).ConfigureAwait(false);
                        if (server is not null) found.Add(server);
                    }
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // An unreachable or foreign host is not an error of the scan.
                }
                progress?.Report((double)Interlocked.Increment(ref done) / Math.Max(1, targets.Count));
            }).ConfigureAwait(false);
        return [.. found.OrderBy(s => IPAddress.Parse(s.Address).GetAddressBytes(), ByteArrayComparer.Instance).ThenBy(s => s.Port)];
    }

    /// <summary>Asks one address: returns the server if it is LanMirror, otherwise null.</summary>
    public static async Task<DiscoveredServer?> IdentifyAsync(HttpClient http, string host, int port, CancellationToken ct)
    {
        var baseUri = new Uri($"http://{(host.Contains(':') ? $"[{host}]" : host)}:{port}/");
        var info = await LanMirrorProbe.ProbeAsync(http, baseUri, ct).ConfigureAwait(false);
        if (!info.IsLanMirror) return null;
        string? name = null;
        try
        {
            using var response = await http.GetAsync(baseUri, ct).ConfigureAwait(false);
            string html = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            name = ServerNameFromTitle(html);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
        }
        return new DiscoveredServer(host, port, name, info.WebDav, info.RequiresPassword);
    }

    /// <summary>LanMirror titles look like "Index of / — Server name".</summary>
    internal static string? ServerNameFromTitle(string html)
    {
        var m = TitleRegex().Match(html);
        if (!m.Success) return null;
        string title = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
        int dash = title.LastIndexOf(" — ", StringComparison.Ordinal);
        return dash >= 0 ? title[(dash + 3)..].Trim() : null;
    }

    [GeneratedRegex("<title>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TitleRegex();

    private static async Task<bool> IsPortOpenAsync(IPAddress address, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await socket.ConnectAsync(address, port, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>IPv4 addresses of the local networks (including this computer), at most 254 per adapter.</summary>
    public static IEnumerable<IPAddress> CandidateAddresses()
    {
        var result = new HashSet<IPAddress>();
        NetworkInterface[] adapters;
        try { adapters = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (NetworkInformationException) { return result; }
        foreach (var nic in adapters)
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                foreach (var a in SubnetHosts(ua.Address, ua.PrefixLength)) result.Add(a);
            }
        }
        return result;
    }

    /// <summary>Host addresses of the subnet; subnets larger than /24 are narrowed to the /24 of the address.</summary>
    internal static IEnumerable<IPAddress> SubnetHosts(IPAddress address, int prefixLength)
    {
        byte[] b = address.GetAddressBytes();
        if (b[0] == 169 && b[1] == 254) yield break; // APIPA: nobody to find
        int prefix = Math.Clamp(prefixLength, 24, 30);
        uint ip = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
        uint mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
        uint network = ip & mask;
        uint broadcast = network | ~mask;
        for (uint h = network + 1; h < broadcast; h++)
            yield return new IPAddress(new[] { (byte)(h >> 24), (byte)(h >> 16), (byte)(h >> 8), (byte)h });
    }

    private sealed class ByteArrayComparer : IComparer<byte[]>
    {
        public static readonly ByteArrayComparer Instance = new();
        public int Compare(byte[]? x, byte[]? y)
        {
            if (x is null || y is null) return Comparer<object?>.Default.Compare(x, y);
            for (int i = 0; i < Math.Min(x.Length, y.Length); i++)
                if (x[i] != y[i]) return x[i].CompareTo(y[i]);
            return x.Length.CompareTo(y.Length);
        }
    }
}
