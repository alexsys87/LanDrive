using System.Text;
using LanDrive.Core.Connections;
using LanDrive.Core.Remote;
using LanDrive.Core.Vfs;

namespace LanDrive.Protocols.Tests;

/// <summary>The same contract for every protocol, run against real servers (see the project file).</summary>
public class LiveServerTests
{
    private static readonly ConnectionOptions Options = new() { ConnectTimeout = TimeSpan.FromSeconds(10), OperationTimeout = TimeSpan.FromSeconds(30) };

    private static ConnectionProfile? Profile(string variable, RemoteProtocol protocol)
    {
        string? value = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (protocol == RemoteProtocol.WebDav)
        {
            var uri = new Uri(value);
            return new ConnectionProfile { Protocol = protocol, Host = uri.Host, Port = uri.Port, UseHttps = uri.Scheme == "https", RemotePath = uri.AbsolutePath };
        }
        var p = value.Split(':', 4);
        return new ConnectionProfile
        {
            Protocol = protocol, Host = p[0], Port = int.Parse(p[1]), UserName = p[2],
            ProtectedPassword = p.Length > 3 ? p[3] : null,
        };
    }

    /// <summary>Connects, trusting the host key or certificate the first time (the flow the app asks the user about).</summary>
    private static async Task<IRemoteFileSystem> ConnectAsync(ConnectionProfile profile)
    {
        var factory = new RemoteFileSystemFactory(new PlainSecretProtector());
        var fs = factory.Create(profile, Options);
        try
        {
            await fs.ConnectAsync(CancellationToken.None);
            return fs;
        }
        catch (RemoteException ex) when (ex.Error == RemoteError.UntrustedHost && ex.Fingerprint is not null)
        {
            fs.Dispose();
            if (profile.Protocol is RemoteProtocol.Sftp or RemoteProtocol.Scp) profile.TrustedHostKey = ex.Fingerprint;
            else profile.TrustedCertificate = ex.Fingerprint;
            fs = factory.Create(profile, Options);
            await fs.ConnectAsync(CancellationToken.None);
            return fs;
        }
    }

    [Fact] public Task Sftp() => RunAsync("LANDRIVE_TEST_SFTP", RemoteProtocol.Sftp);
    [Fact] public Task Scp() => RunAsync("LANDRIVE_TEST_SCP", RemoteProtocol.Scp);
    [Fact] public Task Ftp() => RunAsync("LANDRIVE_TEST_FTP", RemoteProtocol.Ftp);

    [Fact]
    public Task Ftps() => RunAsync("LANDRIVE_TEST_FTPS", RemoteProtocol.Ftp, p => p.FtpSecurity = FtpSecurity.Explicit);

    [Fact] public Task WebDav() => RunAsync("LANDRIVE_TEST_WEBDAV", RemoteProtocol.WebDav);

    private static async Task RunAsync(string variable, RemoteProtocol protocol, Action<ConnectionProfile>? configure = null)
    {
        var profile = Profile(variable, protocol);
        if (profile is null) return; // no server for this protocol here
        configure?.Invoke(profile);
        await using var fs = await ConnectAsync(profile);
        await ContractAsync(fs);
        await DriveVolumeAsync(fs);
    }

    internal static async Task ContractAsync(IRemoteFileSystem fs)
    {
        var ct = CancellationToken.None;
        await fs.PingAsync(ct);
        string dir = "/landrive-test-" + Guid.NewGuid().ToString("N")[..8];
        await fs.CreateDirectoryAsync(dir, ct);
        try
        {
            var item = await fs.GetItemAsync(dir, ct);
            Assert.NotNull(item);
            Assert.True(item!.IsDirectory);
            await Assert.ThrowsAsync<RemoteException>(() => fs.CreateDirectoryAsync(dir, ct));

            // Names that need escaping in URLs and shells.
            string sub = dir + "/папка с 'кавычкой' & $(x)";
            await fs.CreateDirectoryAsync(sub, ct);
            var data = new byte[300_000];
            new Random(1).NextBytes(data);
            var mtime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            string file = sub + "/данные #1.bin";
            await fs.UploadAsync(file, new MemoryStream(data), mtime, null, ct);

            var listing = await fs.ListAsync(sub, ct);
            var listed = Assert.Single(listing);
            Assert.Equal("данные #1.bin", listed.Name);
            Assert.Equal(data.LongLength, listed.Length);
            Assert.False(listed.IsDirectory);
            if (fs.TransportName is "SFTP" or "SCP" or "Dropbox" or "OneDrive")
                Assert.Equal(mtime, listed.LastWriteTimeUtc);

            Assert.Equal(data, await ReadAllAsync(await fs.OpenReadAsync(file, 0, ct)));
            Assert.Equal(data[123_456..], await ReadAllAsync(await fs.OpenReadAsync(file, 123_456, ct)));

            // Closing a stream early must leave the connection usable.
            await using (var partial = await fs.OpenReadAsync(file, 0, ct))
            {
                var buffer = new byte[1000];
                Assert.True(await partial.ReadAsync(buffer, ct) > 0);
            }
            Assert.NotNull(await fs.GetItemAsync(file, ct));

            string other = sub + "/other.txt";
            await fs.UploadAsync(other, new MemoryStream(Encoding.UTF8.GetBytes("other")), null, null, ct);
            string moved = sub + "/moved.bin";
            await fs.MoveAsync(file, moved, overwrite: false, ct);
            Assert.Null(await fs.GetItemAsync(file, ct));
            var ex = await Assert.ThrowsAsync<RemoteException>(() => fs.MoveAsync(other, moved, overwrite: false, ct));
            Assert.Equal(RemoteError.AlreadyExists, ex.Error);
            await fs.MoveAsync(other, moved, overwrite: true, ct);
            Assert.Equal("other", Encoding.UTF8.GetString(await ReadAllAsync(await fs.OpenReadAsync(moved, 0, ct))));

            await Assert.ThrowsAsync<RemoteException>(() => fs.DeleteDirectoryAsync(sub, ct));
            Assert.Null(await fs.GetItemAsync(sub + "/missing", ct));
            await fs.DeleteFileAsync(moved, ct);
            await fs.DeleteDirectoryAsync(sub, ct);
            Assert.Empty(await fs.ListAsync(dir, ct));
            _ = await fs.GetSpaceAsync(ct);
        }
        catch
        {
            await DeleteTreeAsync(fs, dir); // leave the server clean, keep the original error
            throw;
        }
        await fs.DeleteDirectoryAsync(dir, ct);
        Assert.Null(await fs.GetItemAsync(dir, ct));
    }

    /// <summary>The drive logic over the real protocol: create, write in parts, rename, read back, delete.</summary>
    internal static async Task DriveVolumeAsync(IRemoteFileSystem fs)
    {
        await DriveVolumeAsync(fs, background: false);
        await DriveVolumeAsync(fs, background: true);
    }

    private static async Task DriveVolumeAsync(IRemoteFileSystem fs, bool background)
    {
        string temp = Path.Combine(Path.GetTempPath(), "landrive-live-" + Guid.NewGuid().ToString("N"));
        using var volume = new DriveVolume(new Session(fs), new DriveVolumeOptions
        {
            CacheDirectory = Path.Combine(temp, "cache"),
            FailedUploadsDirectory = Path.Combine(temp, "failed"),
            BackgroundUploads = background,
            ReadCacheBytes = background ? 1 << 20 : 0,
            UploadPollInterval = TimeSpan.FromMilliseconds(100),
        });
        try
        {
            string dir = "/landrive-vol-" + Guid.NewGuid().ToString("N")[..8];
            var d = await volume.CreateAsync(dir.ToUpperInvariant(), directory: true);
            volume.Close(d);
            var h = await volume.CreateAsync(dir + "/Doc.txt", directory: false);
            await volume.WriteAsync(h, 0, Encoding.UTF8.GetBytes("Hello, "), false, false);
            await volume.WriteAsync(h, 0, Encoding.UTF8.GetBytes("drive!"), true, false);
            await volume.CleanupAsync(h, false);
            volume.Close(h);

            await volume.RenameAsync(dir + "/doc.TXT", dir + "/renamed.txt", false);
            var r = await volume.OpenAsync(dir + "/RENAMED.txt");
            var buffer = new byte[100];
            int n = await volume.ReadAsync(r, 0, buffer);
            Assert.Equal("Hello, drive!", Encoding.UTF8.GetString(buffer, 0, n));
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30))) await volume.WaitForUploadsAsync(cts.Token);
            Assert.Equal("Hello, drive!", Encoding.UTF8.GetString(await ReadAllAsync(await fs.OpenReadAsync(r.Path, 0, CancellationToken.None))));
            await volume.CheckCanDeleteAsync(r);
            await volume.CleanupAsync(r, delete: true);
            volume.Close(r);

            var folder = await volume.OpenAsync(dir);
            await volume.CheckCanDeleteAsync(folder);
            await volume.CleanupAsync(folder, delete: true);
            volume.Close(folder);
            Assert.Null(await volume.GetItemAsync(dir));
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (IOException) { }
        }
    }

    private static async Task DeleteTreeAsync(IRemoteFileSystem fs, string dir)
    {
        try
        {
            foreach (var item in await fs.ListAsync(dir, CancellationToken.None))
            {
                string path = dir + "/" + item.Name;
                if (item.IsDirectory) await DeleteTreeAsync(fs, path);
                else await fs.DeleteFileAsync(path, CancellationToken.None);
            }
            await fs.DeleteDirectoryAsync(dir, CancellationToken.None);
        }
        catch (RemoteException)
        {
        }
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        await using (stream)
        {
            var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            return ms.ToArray();
        }
    }

    private sealed class Session(IRemoteFileSystem fs) : IRemoteSession
    {
        public bool IsOnline => true;
        public RemoteCapabilities Capabilities => fs.Capabilities;
        public Task<T> ExecuteAsync<T>(Func<IRemoteFileSystem, CancellationToken, Task<T>> operation, TimeSpan? timeout = null,
            CancellationToken cancellationToken = default) => operation(fs, cancellationToken);
    }
}
