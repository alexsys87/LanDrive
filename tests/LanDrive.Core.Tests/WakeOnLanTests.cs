using System.Net;
using System.Net.Sockets;
using LanDrive.Core.Connections;

namespace LanDrive.Core.Tests;

internal sealed class FakeWakeOnLan : IWakeOnLan
{
    public int Sent;
    public Action? OnSend;

    public Task SendAsync(byte[] mac, string? address, int port, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Sent);
        OnSend?.Invoke();
        return Task.CompletedTask;
    }
}

public class WakeOnLanTests
{
    private static readonly byte[] Mac = [0x00, 0x11, 0x32, 0xAB, 0xCD, 0xEF];

    [Theory]
    [InlineData("00:11:32:AB:CD:EF")]
    [InlineData("00-11-32-ab-cd-ef")]
    [InlineData("001132abcdef")]
    [InlineData("0011.32ab.cdef")]
    public void ParsesMacAddresses(string text)
    {
        Assert.True(WakeOnLanPacket.TryParseMac(text, out var mac));
        Assert.Equal(Mac, mac);
        Assert.Equal("00:11:32:AB:CD:EF", WakeOnLanPacket.Format(mac));
    }

    [Theory]
    [InlineData("")]
    [InlineData("00:11:32:AB:CD")]
    [InlineData("00:11:32:AB:CD:EG")]
    [InlineData("FF:FF:FF:FF:FF:FF")]
    [InlineData("00:00:00:00:00:00")]
    public void RejectsBadMacAddresses(string text) => Assert.False(WakeOnLanPacket.TryParseMac(text, out _));

    [Fact]
    public void BuildsTheMagicPacket()
    {
        var packet = WakeOnLanPacket.Build(Mac);
        Assert.Equal(102, packet.Length);
        Assert.True(packet.AsSpan(0, 6).ToArray().All(b => b == 0xFF));
        for (int i = 0; i < 16; i++) Assert.Equal(Mac, packet.AsSpan(6 + i * 6, 6).ToArray());
        Assert.Equal(IPAddress.Parse("192.168.1.255"), UdpWakeOnLan.DirectedBroadcast(IPAddress.Parse("192.168.1.23"), 24));
        Assert.Equal(IPAddress.Parse("10.5.255.255"), UdpWakeOnLan.DirectedBroadcast(IPAddress.Parse("10.5.0.7"), 16));
    }

    [Fact]
    public async Task SendsToTheGivenAddress()
    {
        using var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)listener.Client.LocalEndPoint!).Port;
        var receive = listener.ReceiveAsync();
        await new UdpWakeOnLan().SendAsync(Mac, "127.0.0.1", port, CancellationToken.None);
        var result = await receive.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(WakeOnLanPacket.Build(Mac), result.Buffer);
    }

    [Fact]
    public async Task SupervisorWakesTheServerWhenConnectingAndChecksOften()
    {
        var reach = new FakeReachability { Reachable = false };
        var wol = new FakeWakeOnLan();
        wol.OnSend = () => Task.Delay(300).ContinueWith(_ => reach.Reachable = true, TaskScheduler.Default);
        var profile = new ConnectionProfile { Name = "nas", Host = "nas", WakeOnLanMac = "00:11:32:AB:CD:EF" };
        var options = new ConnectionOptions
        {
            ConnectTimeout = TimeSpan.FromSeconds(1),
            OperationTimeout = TimeSpan.FromSeconds(1),
            RetryInitialDelay = TimeSpan.FromMinutes(5), // without waking it would wait this long
            RetryMaxDelay = TimeSpan.FromMinutes(5),
        };
        await using var s = new ConnectionSupervisor(profile, new FakeFactory(() => new MemoryFileSystem()), reach, null, () => options)
        {
            WakeOnLan = wol,
            WakeRetryInterval = TimeSpan.FromMilliseconds(50),
        };
        Assert.True(s.CanWake);
        s.Start();
        await Wait.UntilAsync(() => s.State == ConnectionState.Connected);
        Assert.Equal(1, wol.Sent);
        Assert.NotNull(s.WakeSentUtc);
        Assert.False(s.IsWaking);
    }

    [Fact]
    public async Task BackgroundRetriesDoNotWakeTheServer()
    {
        var reach = new FakeReachability { Reachable = false };
        var wol = new FakeWakeOnLan();
        var profile = new ConnectionProfile { Name = "nas", Host = "nas", WakeOnLanMac = "001132ABCDEF", WakeOnConnect = false };
        var options = new ConnectionOptions { RetryInitialDelay = TimeSpan.FromMilliseconds(20), RetryMaxDelay = TimeSpan.FromMilliseconds(20) };
        await using var s = new ConnectionSupervisor(profile, new FakeFactory(() => new MemoryFileSystem()), reach, null, () => options)
        {
            WakeOnLan = wol,
            WakeRetryInterval = TimeSpan.FromMilliseconds(20),
        };
        s.Start();
        await Wait.UntilAsync(() => reach.Checks > 5);
        Assert.Equal(0, wol.Sent); // WakeOnConnect is off

        await s.WakeAsync(); // the "Wake up" button
        Assert.Equal(1, wol.Sent);
        Assert.True(s.IsWaking);
        int checks = reach.Checks;
        await Wait.UntilAsync(() => reach.Checks > checks + 5);
        Assert.Equal(1, wol.Sent);
    }
}
