using System.Net;
using LanDrive.Core.Connections;

namespace LanDrive.Core.Tests;

internal sealed class FakeNetwork : INetworkEnvironment
{
    public volatile NetworkSnapshot Snapshot = NetworkSnapshot.Empty;
    public NetworkSnapshot Current() => Snapshot;

    public static NetworkSnapshot Home => new(
        [new NetworkAdapterInfo("Wi-Fi", "Intel Wireless", [(IPAddress.Parse("192.168.1.23"), 24)], [IPAddress.Parse("192.168.1.1")], "home.lan")],
        ["HomeWiFi"]);

    public static NetworkSnapshot Cafe => new(
        [new NetworkAdapterInfo("Wi-Fi", "Intel Wireless", [(IPAddress.Parse("10.5.0.7"), 16)], [IPAddress.Parse("10.5.0.1")], "")],
        ["Cafe Guest"]);
}

public class NetworkRuleTests
{
    private static readonly string[] InvalidLines = ["subnet:300.1.1.1/8", "gateway:home"];
    private static readonly string[] HomeRules = ["network:HomeWiFi", "subnet:192.168.1.0/24"];

    [Theory]
    [InlineData("HomeWiFi", true)]
    [InlineData("homewifi", true)]
    [InlineData("ssid:Home*", true)]
    [InlineData("network:Cafe Guest", false)]
    [InlineData("192.168.1.0/24", true)]
    [InlineData("subnet:192.168.0.0/16", true)]
    [InlineData("192.168.2.0/24", false)]
    [InlineData("192.168.1.23", true)]
    [InlineData("gateway:192.168.1.1", true)]
    [InlineData("gw:10.5.0.1", false)]
    [InlineData("dns:HOME.lan", true)]
    [InlineData("adapter:*wireless*", true)]
    [InlineData("adapter:Ethernet", false)]
    public void RulesMatchTheCurrentNetwork(string text, bool expected)
    {
        Assert.True(NetworkRule.TryParse(text, out var rule));
        Assert.Equal(expected, rule!.Matches(FakeNetwork.Home));
    }

    [Fact]
    public void ParsesListsAndRejectsNonsense()
    {
        var rules = NetworkRules.Parse("# office and home\nHomeWiFi\r\n!adapter:*VPN*; subnet:10.0.0.0/8\n\n");
        Assert.Equal(3, rules.Count);
        Assert.True(rules[1].Negated);
        Assert.Equal(NetworkRuleKind.Subnet, rules[2].Kind);
        Assert.Equal("!adapter:*VPN*", rules[1].ToString());
        Assert.Equal(InvalidLines, NetworkRules.Invalid("ok\nsubnet:300.1.1.1/8\ngateway:home"));
        Assert.False(NetworkRule.TryParse("subnet:10.0.0.0/33", out _));
    }

    [Fact]
    public void AllowedWhenAPositiveRuleMatchesAndNoNegativeOne()
    {
        Assert.True(NetworkRules.Allows([], FakeNetwork.Cafe));
        var homeOnly = NetworkRules.Parse("HomeWiFi\n192.168.50.0/24");
        Assert.True(NetworkRules.Allows(homeOnly, FakeNetwork.Home));
        Assert.False(NetworkRules.Allows(homeOnly, FakeNetwork.Cafe));
        var notCafe = NetworkRules.Parse("!Cafe*");
        Assert.True(NetworkRules.Allows(notCafe, FakeNetwork.Home));
        Assert.False(NetworkRules.Allows(notCafe, FakeNetwork.Cafe));
    }

    [Fact]
    public void DescribesTheCurrentNetwork()
    {
        Assert.Equal(HomeRules, NetworkRules.Describe(FakeNetwork.Home));
        Assert.Contains("HomeWiFi", NetworkRules.Summary(FakeNetwork.Home));
    }

    [Fact]
    public async Task SupervisorConnectsOnlyInAllowedNetworks()
    {
        using var dir = new TempDir();
        var network = new FakeNetwork { Snapshot = FakeNetwork.Cafe };
        var factory = new FakeFactory(() => new MemoryFileSystem());
        var profile = new ConnectionProfile { Name = "t", Host = "server", NetworkRules = "HomeWiFi" };
        var options = new ConnectionOptions
        {
            ConnectTimeout = TimeSpan.FromSeconds(1),
            OperationTimeout = TimeSpan.FromSeconds(1),
            RetryInitialDelay = TimeSpan.FromMilliseconds(20),
            HealthCheckInterval = TimeSpan.FromMilliseconds(50),
        };
        await using var s = new ConnectionSupervisor(profile, factory, new FakeReachability(), null, () => options, network: network)
        {
            NetworkRecheckInterval = TimeSpan.FromMinutes(5),
        };
        s.Start();
        await Wait.UntilAsync(() => s.State == ConnectionState.WaitingForNetwork);
        await Task.Delay(100);
        Assert.Empty(factory.Created);

        network.Snapshot = FakeNetwork.Home;
        s.NetworkChanged();
        await Wait.UntilAsync(() => s.State == ConnectionState.Connected);

        // Leaving the network disconnects and waits again.
        network.Snapshot = FakeNetwork.Cafe;
        s.NetworkChanged();
        await Wait.UntilAsync(() => s.State == ConnectionState.WaitingForNetwork);
        Assert.False(s.IsOnline);
        Assert.Single(factory.Created);
    }
}
