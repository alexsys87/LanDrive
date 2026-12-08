using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using LanDrive.Core.Protocols.Rclone;
using LanDrive.Core.Remote;

namespace LanDrive.Core.Tests;

public class RcloneTests
{
    private static readonly string[] SortedRemotes = ["b2", "Drive", "s3"];

    [Theory]
    [InlineData("rclone v1.68.2\n- os/version: windows 11", "1.68.2")]
    [InlineData("rclone v1.60.1-DEV", "1.60.1")]
    public void ParsesVersions(string text, string expected) => Assert.Equal(Version.Parse(expected), RcloneTool.ParseVersion(text));

    [Fact]
    public void ParsesRemotesAndBuildsSpecs()
    {
        Assert.Equal(SortedRemotes, RcloneTool.ParseRemotes("s3:\nDrive:\r\nb2:\n\n").ToArray());
        Assert.Equal("gdrive:", RcloneTool.RemoteSpec("gdrive", ""));
        Assert.Equal("gdrive:Backup/2024", RcloneTool.RemoteSpec("gdrive:", "Backup\\2024\\"));
        Assert.Equal("nas:/srv/data", RcloneTool.RemoteSpec("nas", "/srv/data"));
        Assert.Equal(":local:/tmp/x", RcloneTool.RemoteSpec(":local:", "/tmp/x"));
    }

    [Theory]
    [InlineData("Failed to create file system: didn't find section in config file", RemoteError.NotFound)]
    [InlineData("couldn't fetch token: oauth2: \"invalid_grant\"", RemoteError.AuthenticationFailed)]
    [InlineData("Get \"https://x\": dial tcp: lookup x: no such host", RemoteError.ConnectionLost)]
    public void ClassifiesRcloneErrors(string log, RemoteError error) => Assert.Equal(error, RcloneFileSystem.Classify(log, null).Error);

    private sealed class FakeDownloads : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Files.TryGetValue(request.RequestUri!.AbsolutePath, out var data)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static byte[] Zip(string tag, string content)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var w = new StreamWriter(zip.CreateEntry($"rclone-{tag}-{RcloneInstaller.Platform}/{RcloneTool.ExeName}").Open())) w.Write(content);
            using (var w = new StreamWriter(zip.CreateEntry($"rclone-{tag}-{RcloneInstaller.Platform}/README.txt").Open())) w.Write("readme");
        }
        return ms.ToArray();
    }

    private static void Publish(FakeDownloads d, string tag, byte[] zip, string? hash = null)
    {
        string name = $"rclone-{tag}-{RcloneInstaller.Platform}.zip";
        d.Files[$"/{tag}/{name}"] = zip;
        string sums = "-----BEGIN PGP SIGNED MESSAGE-----\nHash: SHA1\n\n" +
                      $"{(hash ?? Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant())}  {name}\n" +
                      $"{new string('0', 64)}  rclone-{tag}-other.zip\n-----BEGIN PGP SIGNATURE-----\nxyz\n-----END PGP SIGNATURE-----\n";
        d.Files[$"/{tag}/SHA256SUMS"] = System.Text.Encoding.ASCII.GetBytes(sums);
    }

    [Fact]
    public async Task DownloadsVerifiesAndSwitchesVersions()
    {
        using var dir = new TempDir();
        var downloads = new FakeDownloads();
        downloads.Files["/version.txt"] = "rclone v1.70.1\n"u8.ToArray();
        Publish(downloads, "v1.70.1", Zip("v1.70.1", "old"));
        Publish(downloads, "v1.71.0", Zip("v1.71.0", "new"));
        var installer = new RcloneInstaller(new HttpClient(downloads), dir.File("rclone"), "https://downloads.example/");

        Assert.Null(installer.CurrentExe);
        Assert.Equal(new Version(1, 70, 1), await installer.GetLatestVersionAsync(CancellationToken.None));
        string first = await installer.InstallAsync(new Version(1, 70, 1), null, CancellationToken.None);
        Assert.Equal(first, installer.CurrentExe);
        Assert.Equal("old", File.ReadAllText(first));

        string second = await installer.InstallAsync(new Version(1, 71, 0), null, CancellationToken.None);
        Assert.Equal("new", File.ReadAllText(installer.CurrentExe!));
        Assert.NotEqual(first, second);
        Assert.False(File.Exists(first)); // the old version folder is removed
        Assert.Empty(Directory.EnumerateFiles(dir.File("rclone"), "*.part"));
    }

    [Fact]
    public async Task RejectsADamagedDownload()
    {
        using var dir = new TempDir();
        var downloads = new FakeDownloads();
        Publish(downloads, "v1.70.1", Zip("v1.70.1", "x"), hash: new string('a', 64));
        var installer = new RcloneInstaller(new HttpClient(downloads), dir.File("rclone"), "https://downloads.example/");
        await Assert.ThrowsAsync<InvalidDataException>(() => installer.InstallAsync(new Version(1, 70, 1), null, CancellationToken.None));
        Assert.Null(installer.CurrentExe);
        Assert.Empty(Directory.EnumerateFiles(dir.File("rclone"), "*", SearchOption.AllDirectories));
    }
}
