using System.Net;
using LanDrive.Core.Connections;
using LanDrive.Core.Protocols.Cloud;
using LanDrive.Core.Remote;

namespace LanDrive.Protocols.Tests;

/// <summary>Dropbox and OneDrive against in-memory fakes of their APIs, plus the live accounts when configured:
/// LANDRIVE_TEST_DROPBOX / LANDRIVE_TEST_ONEDRIVE = clientId:refreshToken.</summary>
public class CloudTests
{
    private static (DropboxFileSystem Fs, FakeDropbox Api) Dropbox(string? root = null)
    {
        var api = new FakeDropbox("refresh-0");
        var http = new HttpClient(api);
        var fs = new DropboxFileSystem(new OAuthSession(OAuthProvider.Dropbox, "app-key", "refresh-0", http), http, root)
        {
            ChunkSize = 64 * 1024, // exercise upload sessions with the contract's 300 KB file
            Delay = (_, _) => Task.CompletedTask,
        };
        return (fs, api);
    }

    private static (OneDriveFileSystem Fs, FakeGraph Api, OAuthSession Session) OneDrive(string? root = null)
    {
        var api = new FakeGraph("refresh-0");
        var http = new HttpClient(api);
        var session = new OAuthSession(OAuthProvider.OneDrive, "client-id", "refresh-0", http);
        var fs = new OneDriveFileSystem(session, http, root) { ChunkSize = 64 * 1024, Delay = (_, _) => Task.CompletedTask };
        return (fs, api, session);
    }

    [Fact]
    public void PkceChallengeMatchesRfc7636()
    {
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", OAuthLogin.Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));
        string verifier = OAuthLogin.CreateVerifier();
        Assert.True(verifier.Length is >= 43 and <= 128);
        Assert.DoesNotContain(verifier, c => c is '+' or '/' or '=');
    }

    [Fact]
    public void DropboxArgIsAscii()
    {
        string arg = DropboxFileSystem.Arg(new { path = "/Папка/файл 'x' & \"y\".txt" });
        Assert.True(arg.All(c => c < 128), arg);
        Assert.Contains("\\u041F", arg, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DropboxContract()
    {
        var (fs, api) = Dropbox();
        await using var _ = fs;
        await fs.ConnectAsync(CancellationToken.None);
        Assert.Equal("user@example.com", fs.AccountName);
        await LiveServerTests.ContractAsync(fs);
        Assert.True(api.SessionUploads > 0);
        await LiveServerTests.DriveVolumeAsync(fs);
        var space = await fs.GetSpaceAsync(CancellationToken.None);
        Assert.Equal(new SpaceInfo(1000, 900), space);
    }

    [Fact]
    public async Task OneDriveContract()
    {
        var (fs, api, session) = OneDrive();
        await using var _ = fs;
        string? rotated = null;
        session.RefreshTokenChanged += (_, t) => rotated = t;
        await fs.ConnectAsync(CancellationToken.None);
        Assert.Equal("user@example.com", fs.AccountName);
        Assert.Equal(api.RefreshToken, rotated); // Microsoft rotates refresh tokens: the new one must be kept
        await LiveServerTests.ContractAsync(fs);
        Assert.True(api.SessionUploads > 0);
        await LiveServerTests.DriveVolumeAsync(fs);
        Assert.Equal(new SpaceInfo(1000, 600), await fs.GetSpaceAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ExpiredTokensAreRenewedAndThrottlingIsRetried()
    {
        var (fs, api) = Dropbox();
        await using var _ = fs;
        await fs.ConnectAsync(CancellationToken.None);
        int tokens = api.TokenRequests;
        api.ExpireAccessToken();
        api.ThrottleNext = true;
        Assert.Empty(await fs.ListAsync("/", CancellationToken.None));
        Assert.Equal(tokens + 1, api.TokenRequests);

        var (od, graph, _) = OneDrive();
        await using var __ = od;
        await od.ConnectAsync(CancellationToken.None);
        graph.ExpireAccessToken();
        graph.ThrottleNext = true;
        Assert.Empty(await od.ListAsync("/", CancellationToken.None));
    }

    [Fact]
    public async Task RevokedRefreshTokenNeedsSignIn()
    {
        var api = new FakeDropbox("refresh-0");
        var http = new HttpClient(api);
        await using var fs = new DropboxFileSystem(new OAuthSession(OAuthProvider.Dropbox, "key", "revoked", http), http, null);
        var ex = await Assert.ThrowsAsync<RemoteException>(() => fs.ConnectAsync(CancellationToken.None));
        Assert.Equal(RemoteError.AuthenticationFailed, ex.Error);
        Assert.True(ex.IsFatalForConnect);
    }

    [Fact]
    public async Task RootFolderInsideTheCloud()
    {
        var (setup, api) = Dropbox();
        await using (setup)
        {
            await setup.ConnectAsync(CancellationToken.None);
            await setup.CreateDirectoryAsync("/Backup", CancellationToken.None);
        }
        var http = new HttpClient(api);
        await using var fs = new DropboxFileSystem(new OAuthSession(OAuthProvider.Dropbox, "k", "refresh-0", http), http, "/backup");
        await fs.ConnectAsync(CancellationToken.None);
        await fs.UploadAsync("/a.txt", new MemoryStream([1, 2, 3]), null, null, CancellationToken.None);
        Assert.NotNull(api.Store.Get("/Backup/a.txt"));
        Assert.Equal("a.txt", Assert.Single(await fs.ListAsync("/", CancellationToken.None)).Name);

        await using var missing = new DropboxFileSystem(new OAuthSession(OAuthProvider.Dropbox, "k", "refresh-0", http), http, "/nope");
        Assert.Equal(RemoteError.NotFound, (await Assert.ThrowsAsync<RemoteException>(() => missing.ConnectAsync(CancellationToken.None))).Error);
    }

    [Fact]
    public void OneDriveUrlsEscapeEverySegment()
    {
        var (fs, _, _) = OneDrive("/Docs");
        using var _ = fs;
        Assert.Equal("https://graph.microsoft.com/v1.0/me/drive/root:/Docs:", fs.ItemUrl("/"));
        Assert.Equal("https://graph.microsoft.com/v1.0/me/drive/root:/Docs/a%20b/%23c%3Fd:", fs.ItemUrl("/a b/#c?d"));
        var (rootFs, _, _) = OneDrive();
        using var __ = rootFs;
        Assert.Equal("https://graph.microsoft.com/v1.0/me/drive/root", rootFs.ItemUrl("/"));
    }

    /// <summary>The whole sign-in: authorize URL, the browser's redirect to the loopback listener, code exchange.</summary>
    [Fact]
    public async Task SignInThroughTheLoopbackRedirect()
    {
        var api = new FakeDropbox("unused");
        using var http = new HttpClient(api);
        using var browser = new HttpClient();
        int port = FreePort();
        Task? redirect = null;
        var tokens = await OAuthLogin.LoginAsync(OAuthProvider.Dropbox, "app-key", http, uri =>
        {
            var q = OAuthLogin.ParseQuery(uri.Query.TrimStart('?'));
            Assert.Equal("app-key", q["client_id"]);
            Assert.Equal("S256", q["code_challenge_method"]);
            Assert.Equal("offline", q["token_access_type"]);
            Assert.Equal($"http://localhost:{port}/", q["redirect_uri"]);
            redirect = Task.Run(async () =>
            {
                // A browser asks for the favicon too; then follows the redirect.
                using (await browser.GetAsync($"http://127.0.0.1:{port}/favicon.ico")) { }
                using var r = await browser.GetAsync($"http://127.0.0.1:{port}/?code=the-code&state={Uri.EscapeDataString(q["state"])}");
                Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            });
        }, CancellationToken.None, port);
        await redirect!;
        Assert.Equal(api.ValidAccessToken, tokens.AccessToken);
        Assert.Equal(api.RefreshToken, tokens.RefreshToken);
    }

    [Fact]
    public async Task SignInRejectsAForeignState()
    {
        var api = new FakeDropbox("unused");
        using var http = new HttpClient(api);
        using var browser = new HttpClient();
        int port = FreePort();
        var ex = await Assert.ThrowsAsync<RemoteException>(() => OAuthLogin.LoginAsync(OAuthProvider.Dropbox, "k", http, uri =>
            {
                _ = Task.Run(async () => { using var r = await browser.GetAsync($"http://127.0.0.1:{port}/?code=the-code&state=evil"); });
            },
            CancellationToken.None, port));
        Assert.Equal(RemoteError.AuthenticationFailed, ex.Error);
    }

    [Fact]
    public async Task FactoryNeedsASignIn()
    {
        var factory = new RemoteFileSystemFactory(new PlainSecretProtector());
        var profile = new ConnectionProfile { Protocol = RemoteProtocol.Dropbox };
        Assert.Equal(RemoteError.AuthenticationFailed, Assert.Throws<RemoteException>(() => factory.Create(profile, new ConnectionOptions())).Error);
        Assert.Equal("api.dropboxapi.com", profile.ProbeHost);
        Assert.Equal(443, profile.EffectivePort);
        Assert.True(profile.IsCloud);
        profile.OAuthClientId = "k";
        profile.ProtectedRefreshToken = "r";
        using var fs = factory.Create(profile, new ConnectionOptions());
        Assert.IsType<DropboxFileSystem>(fs);
    }

    [Fact] public Task LiveDropbox() => LiveAsync("LANDRIVE_TEST_DROPBOX", RemoteProtocol.Dropbox);
    [Fact] public Task LiveOneDrive() => LiveAsync("LANDRIVE_TEST_ONEDRIVE", RemoteProtocol.OneDrive);

    private static async Task LiveAsync(string variable, RemoteProtocol protocol)
    {
        string? value = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(value)) return;
        int colon = value.IndexOf(':');
        var profile = new ConnectionProfile
        {
            Protocol = protocol, OAuthClientId = value[..colon], ProtectedRefreshToken = value[(colon + 1)..],
            RemotePath = "", // the contract works in its own temporary folder
        };
        await using var fs = new RemoteFileSystemFactory(new PlainSecretProtector()).Create(profile, new ConnectionOptions { OperationTimeout = TimeSpan.FromSeconds(60) });
        await fs.ConnectAsync(CancellationToken.None);
        await LiveServerTests.ContractAsync(fs);
        await LiveServerTests.DriveVolumeAsync(fs);
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}

/// <summary>rclone serve webdav with the on-the-fly local backend (LANDRIVE_TEST_RCLONE = path of rclone).</summary>
public class RcloneLiveTests
{
    [Fact]
    public async Task RcloneLocalRemote()
    {
        string? exe = Environment.GetEnvironmentVariable("LANDRIVE_TEST_RCLONE");
        if (string.IsNullOrWhiteSpace(exe)) return;
        string root = Path.Combine(Path.GetTempPath(), "landrive-rclone-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var profile = new ConnectionProfile { Protocol = RemoteProtocol.Rclone, RcloneRemote = ":local:", RemotePath = root };
            Assert.Null(profile.ProbeHost);
            var factory = new RemoteFileSystemFactory(new PlainSecretProtector(), rclone: () => new LanDrive.Core.Protocols.Rclone.RcloneSettings(exe, null));
            await using var fs = factory.Create(profile, new ConnectionOptions());
            await fs.ConnectAsync(CancellationToken.None);
            Assert.StartsWith("rclone", fs.TransportName, StringComparison.Ordinal);
            await LiveServerTests.ContractAsync(fs);
            await LiveServerTests.DriveVolumeAsync(fs);
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task UnknownRemoteIsReported()
    {
        string? exe = Environment.GetEnvironmentVariable("LANDRIVE_TEST_RCLONE");
        if (string.IsNullOrWhiteSpace(exe)) return;
        string config = Path.Combine(Path.GetTempPath(), "landrive-empty-" + Guid.NewGuid().ToString("N") + ".conf");
        File.WriteAllText(config, "");
        try
        {
            var fs = new LanDrive.Core.Protocols.Rclone.RcloneFileSystem(new(exe, config, "nosuchremote", "", false, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)));
            var ex = await Assert.ThrowsAsync<RemoteException>(() => fs.ConnectAsync(CancellationToken.None));
            Assert.Equal(RemoteError.NotFound, ex.Error);
            fs.Dispose();
        }
        finally
        {
            File.Delete(config);
        }
    }
}
