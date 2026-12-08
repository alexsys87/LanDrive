using LanDrive.Core.Connections;
using LanDrive.Core.Remote;
using LanDrive.Core.Vfs;

namespace LanDrive.Core.Tests;

public class ConnectionSupervisorTests
{
    private static readonly bool[] OnlineOfflineOnline = [true, false, true];

    private static readonly ConnectionOptions Fast = new()
    {
        ConnectTimeout = TimeSpan.FromSeconds(1),
        OperationTimeout = TimeSpan.FromSeconds(1),
        RetryInitialDelay = TimeSpan.FromMilliseconds(20),
        RetryMaxDelay = TimeSpan.FromMilliseconds(100),
        HealthCheckInterval = TimeSpan.FromMilliseconds(50),
    };

    private static (ConnectionSupervisor Supervisor, FakeFactory Factory, FakeReachability Reach, FakeMounter Mounter, TempDir Dir) Create(
        Func<MemoryFileSystem>? create = null, ConnectionOptions? options = null)
    {
        var dir = new TempDir();
        var factory = new FakeFactory(create ?? (() => new MemoryFileSystem()));
        var reach = new FakeReachability();
        var mounter = new FakeMounter();
        var o = options ?? Fast;
        var profile = new ConnectionProfile { Name = "test", Host = "server", Protocol = RemoteProtocol.Sftp };
        var supervisor = new ConnectionSupervisor(profile, factory, reach, mounter, () => o,
            s => new DriveVolume(s, new DriveVolumeOptions { CacheDirectory = dir.File("c"), FailedUploadsDirectory = dir.File("f") }));
        return (supervisor, factory, reach, mounter, dir);
    }

    [Fact]
    public async Task ConnectsMountsAndStops()
    {
        var (s, factory, _, mounter, dir) = Create();
        using var _ = dir;
        s.Start();
        await Wait.UntilAsync(() => s.State == ConnectionState.Connected && s.MountPoint is not null);
        Assert.Equal(1, mounter.Mounts);
        Assert.Equal("Z:", s.MountPoint);
        Assert.True(s.IsOnline);
        var items = await s.ExecuteAsync((fs, ct) => fs.ListAsync("/", ct));
        Assert.Empty(items);
        await s.StopAsync();
        Assert.Equal(ConnectionState.Disconnected, s.State);
        Assert.Equal(1, mounter.Unmounts);
        Assert.True(factory.Created[0].Disposed);
        await Assert.ThrowsAsync<RemoteException>(() => s.ExecuteAsync((fs, ct) => fs.ListAsync("/", ct)));
    }

    [Fact]
    public async Task WaitsForUnreachableServerAndConnectsWhenNetworkChanges()
    {
        var (s, factory, reach, _, dir) = Create(options: Fast with { RetryInitialDelay = TimeSpan.FromSeconds(30), RetryMaxDelay = TimeSpan.FromSeconds(30) });
        using var _ = dir;
        reach.Reachable = false;
        s.Start();
        await Wait.UntilAsync(() => s.State == ConnectionState.WaitingForServer);
        Assert.Empty(factory.Created);
        Assert.NotNull(s.NextRetryUtc);
        reach.Reachable = true;
        s.NetworkChanged(); // would otherwise wait 30 s
        await Wait.UntilAsync(() => s.State == ConnectionState.Connected);
        await s.StopAsync();
    }

    [Fact]
    public async Task ReconnectsAfterTheConnectionBreaksAndKeepsTheDrive()
    {
        var (s, factory, _, mounter, dir) = Create();
        using var _ = dir;
        var online = new List<bool>();
        s.OnlineChanged += (_, v) => { lock (online) online.Add(v); };
        s.Start();
        await Wait.UntilAsync(() => s.State == ConnectionState.Connected && s.MountPoint is not null);
        factory.Created[0].Broken = true;
        var ex = await Assert.ThrowsAsync<RemoteException>(() => s.ExecuteAsync((fs, ct) => fs.ListAsync("/", ct)));
        Assert.True(ex.IsConnectionProblem);
        await Wait.UntilAsync(() => factory.Created.Count >= 2 && s.State == ConnectionState.Connected);
        await Wait.UntilAsync(() => { lock (online) return online.Count >= 3; });
        Assert.Equal(1, mounter.Mounts);
        Assert.Equal(0, mounter.Unmounts);
        Assert.True(factory.Created[0].Disposed);
        lock (online) Assert.Equal(OnlineOfflineOnline, online.Take(3).ToArray());
        await s.StopAsync();
    }

    [Fact]
    public async Task UnmountsWhileOfflineWhenConfigured()
    {
        var (s, factory, reach, mounter, dir) = Create(options: Fast with { KeepDriveWhenOffline = false });
        using var _ = dir;
        s.Start();
        await Wait.UntilAsync(() => s.State == ConnectionState.Connected);
        reach.Reachable = false;
        factory.Created[0].Broken = true;
        await Wait.UntilAsync(() => s.State == ConnectionState.WaitingForServer);
        Assert.Equal(1, mounter.Unmounts);
        Assert.Null(s.MountPoint);
        reach.Reachable = true;
        await Wait.UntilAsync(() => s.State == ConnectionState.Connected && mounter.Mounts == 2);
        await s.StopAsync();
    }

    [Fact]
    public async Task WrongPasswordStopsRetrying()
    {
        var (s, factory, _, _, dir) = Create(() => new MemoryFileSystem { ConnectError = RemoteError.AuthenticationFailed });
        using var _ = dir;
        s.Start();
        await Wait.UntilAsync(() => s.State == ConnectionState.Error);
        await Task.Delay(200);
        Assert.Single(factory.Created);
        Assert.Equal(RemoteError.AuthenticationFailed, s.LastException!.Error);
        Assert.False(s.IsRunning);
    }

    [Fact]
    public async Task KeepsRetryingTransientConnectErrors()
    {
        int attempts = 0;
        var (s, factory, _, _, dir) = Create(() => new MemoryFileSystem
        {
            ConnectError = Interlocked.Increment(ref attempts) < 3 ? RemoteError.ConnectionLost : null,
        });
        using var _ = dir;
        s.Start();
        await Wait.UntilAsync(() => s.State == ConnectionState.Connected);
        Assert.Equal(3, factory.Created.Count);
        Assert.True(factory.Created[0].Disposed);
        await s.StopAsync();
    }

    [Fact]
    public async Task WithoutWinFspTheConnectionStillWorks()
    {
        var (s, _, _, mounter, dir) = Create();
        using var _ = dir;
        mounter.IsAvailable = false;
        s.Start();
        await Wait.UntilAsync(() => s.State == ConnectionState.Connected && s.MountError is not null);
        Assert.Null(s.MountPoint);
        await s.StopAsync();
    }

    [Fact]
    public async Task TcpReachabilitySeesListeningPorts()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var reachability = new TcpReachability();
        try
        {
            Assert.True(await reachability.IsReachableAsync("127.0.0.1", port, TimeSpan.FromSeconds(5), CancellationToken.None));
            Assert.True(await reachability.IsReachableAsync("localhost", port, TimeSpan.FromSeconds(5), CancellationToken.None));
        }
        finally
        {
            listener.Stop();
        }
        Assert.False(await reachability.IsReachableAsync("127.0.0.1", port, TimeSpan.FromSeconds(2), CancellationToken.None));
    }
}
