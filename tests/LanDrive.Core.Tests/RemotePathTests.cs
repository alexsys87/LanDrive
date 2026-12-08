using LanDrive.Core.Connections;
using LanDrive.Core.Protocols.LanMirror;
using LanDrive.Core.Remote;

namespace LanDrive.Core.Tests;

public class RemotePathTests
{
    [Theory]
    [InlineData("", "/")]
    [InlineData("\\", "/")]
    [InlineData("\\a\\b\\", "/a/b")]
    [InlineData("a//b/./c/../d", "/a/b/d")]
    [InlineData("/../..", "/")]
    public void Normalize(string input, string expected) => Assert.Equal(expected, RemotePath.Normalize(input));

    [Fact]
    public void ParentNameCombine()
    {
        Assert.Equal("/a", RemotePath.GetParent("/a/b"));
        Assert.Equal("/", RemotePath.GetParent("/a"));
        Assert.Equal("b", RemotePath.GetName("/a/b"));
        Assert.Equal("/x", RemotePath.Combine("/", "x"));
        Assert.Equal("/a/x", RemotePath.Combine("/a", "x"));
    }

    [Theory]
    [InlineData("", "/a", "/a")]
    [InlineData("/srv/data", "/", "/srv/data")]
    [InlineData("srv/data/", "/x", "/srv/data/x")]
    [InlineData("C:/Users", "/x", "/C:/Users/x")]
    public void Join(string basePath, string path, string expected) => Assert.Equal(expected, RemotePath.Join(basePath, path));

    [Fact]
    public void SameOrInsideIgnoresCaseAndPrefixes()
    {
        Assert.True(RemotePath.IsSameOrInside("/A/b", "/a"));
        Assert.False(RemotePath.IsSameOrInside("/ab", "/a"));
        Assert.True(RemotePath.IsSameOrInside("/anything", "/"));
    }

    [Fact]
    public void RetryDelayGrowsAndIsCapped()
    {
        var o = new ConnectionOptions { RetryInitialDelay = TimeSpan.FromSeconds(2), RetryMaxDelay = TimeSpan.FromSeconds(60) };
        Assert.Equal(TimeSpan.FromSeconds(2), o.RetryDelay(0));
        Assert.Equal(TimeSpan.FromSeconds(8), o.RetryDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(60), o.RetryDelay(10));
        Assert.Equal(TimeSpan.FromSeconds(60), o.RetryDelay(1000));
    }

    [Theory]
    [InlineData(RemoteProtocol.Sftp, LanMirrorTransport.Auto, 22)]
    [InlineData(RemoteProtocol.LanMirror, LanMirrorTransport.Auto, 8080)]
    [InlineData(RemoteProtocol.LanMirror, LanMirrorTransport.Sftp, 2222)]
    [InlineData(RemoteProtocol.LanMirror, LanMirrorTransport.Ftp, 2121)]
    public void DefaultPorts(RemoteProtocol protocol, LanMirrorTransport transport, int port) =>
        Assert.Equal(port, new ConnectionProfile { Protocol = protocol, LanMirrorTransport = transport }.EffectivePort);

    [Fact]
    public void SubnetHostsOfSlash24AndLarger()
    {
        var hosts = LanMirrorDiscovery.SubnetHosts(System.Net.IPAddress.Parse("192.168.1.77"), 24).ToList();
        Assert.Equal(254, hosts.Count);
        Assert.Equal("192.168.1.1", hosts[0].ToString());
        Assert.Equal("192.168.1.254", hosts[^1].ToString());
        // A /16 is narrowed to the /24 around the address.
        var big = LanMirrorDiscovery.SubnetHosts(System.Net.IPAddress.Parse("10.5.6.7"), 16).ToList();
        Assert.Equal(254, big.Count);
        Assert.Equal("10.5.6.1", big[0].ToString());
        Assert.Empty(LanMirrorDiscovery.SubnetHosts(System.Net.IPAddress.Parse("169.254.3.4"), 16));
    }

    [Fact]
    public void ServerNameFromTitle()
    {
        Assert.Equal("Home PC", LanMirrorDiscovery.ServerNameFromTitle("<html><title>Index of / — Home PC</title>"));
        Assert.Equal("A & B", LanMirrorDiscovery.ServerNameFromTitle("<TITLE>Индекс / — A &amp; B</TITLE>"));
        Assert.Null(LanMirrorDiscovery.ServerNameFromTitle("<title>Other</title>"));
    }
}
