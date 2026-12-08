using System.IO;
using System.Security.Cryptography;
using LanDrive.Core.Connections;
using LanDrive.Core.Vfs;
using LanDrive.Mount;
using LanDrive.Protocols;

namespace LanDrive.App.Services;

/// <summary>
/// "--mount-test &lt;server&gt;": mounts a server through WinFsp without UI and exercises the drive with ordinary
/// file APIs (create, write, random read, append, rename, list, delete), then unmounts. Used by CI with
/// WsgiDAV and pyftpdlib. Server: "webdav:http://host:port/", "ftp:host:port:user:password" (also "sftp:") or
/// "rclone:remote|path" (rclone is downloaded from rclone.org first if LanDrive has no copy yet).
/// Writes %LOCALAPPDATA%\LanDrive\mount-test.log; the exit code is the result (0 = passed).
/// </summary>
public static class MountTest
{
    public const string Argument = "--mount-test";

    public static string LogPath => Path.Combine(SettingsService.DataFolder, "mount-test.log");

    public static ConnectionProfile Parse(string spec)
    {
        int colon = spec.IndexOf(':');
        string kind = spec[..colon].ToLowerInvariant();
        string rest = spec[(colon + 1)..];
        if (kind == "rclone")
        {
            int bar = rest.LastIndexOf('|');
            return new ConnectionProfile
            {
                Name = "Mount test", Protocol = RemoteProtocol.Rclone,
                RcloneRemote = bar < 0 ? rest : rest[..bar], RemotePath = bar < 0 ? "" : rest[(bar + 1)..],
            };
        }
        if (kind == "webdav")
        {
            var uri = new Uri(rest);
            return new ConnectionProfile { Name = "Mount test", Protocol = RemoteProtocol.WebDav, Host = uri.Host, Port = uri.Port, UseHttps = uri.Scheme == "https", RemotePath = uri.AbsolutePath };
        }
        var p = rest.Split(':', 4);
        return new ConnectionProfile
        {
            Name = "Mount test",
            Protocol = kind switch { "sftp" => RemoteProtocol.Sftp, "scp" => RemoteProtocol.Scp, _ => RemoteProtocol.Ftp },
            Host = p[0], Port = int.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture), UserName = p[2],
            ProtectedPassword = p.Length > 3 ? p[3] : null,
        };
    }

    public static async Task<int> RunAsync(string spec)
    {
        var log = new List<string>();
        void Step(string text) => log.Add($"{DateTime.Now:HH:mm:ss.fff} {text}");
        string temp = Path.Combine(Path.GetTempPath(), "landrive-mount-test");
        ConnectionSupervisor? supervisor = null;
        try
        {
            if (!WinFspSetup.IsInstalled) throw new InvalidOperationException("WinFsp is not installed");
            Step($"WinFsp {WinFspSetup.InstalledVersion}");
            var profile = Parse(spec);
            var mounter = new WinFspMounter();
            mounter.OperationFailed += (_, ex) => Step("drive error: " + ex.Message);
            LanDrive.Core.Protocols.Rclone.RcloneSettings? rclone = null;
            if (profile.Protocol == RemoteProtocol.Rclone)
            {
                using var http = new System.Net.Http.HttpClient();
                http.DefaultRequestHeaders.UserAgent.ParseAdd("LanDrive");
                var installer = new LanDrive.Core.Protocols.Rclone.RcloneInstaller(http, RcloneService.InstallFolder);
                string exe = installer.CurrentExe ?? await installer.InstallAsync(await installer.GetLatestVersionAsync(CancellationToken.None), null, CancellationToken.None);
                Step($"rclone {await LanDrive.Core.Protocols.Rclone.RcloneTool.GetVersionAsync(exe, CancellationToken.None)} at {exe}");
                rclone = new LanDrive.Core.Protocols.Rclone.RcloneSettings(exe, null);
            }
            foreach (bool background in new[] { true, false })
            {
                Step(background ? "--- background uploads, read cache" : "--- uploads on close");
                supervisor = new ConnectionSupervisor(profile, new RemoteFileSystemFactory(new PlainSecretProtector(), rclone: rclone is null ? null : () => rclone),
                    new TcpReachability(), mounter,
                    () => new ConnectionOptions(), s => new DriveVolume(s, new DriveVolumeOptions
                    {
                        CacheDirectory = Path.Combine(temp, "cache"),
                        FailedUploadsDirectory = Path.Combine(temp, "failed"),
                        DirectoryCacheTtl = TimeSpan.FromSeconds(2),
                        BackgroundUploads = background,
                        ReadCacheBytes = background ? 64L << 20 : 0,
                        UploadPollInterval = TimeSpan.FromMilliseconds(200),
                        ChangePollInterval = TimeSpan.FromSeconds(1),
                    }));
                await RunSuiteAsync(supervisor, Step);
                supervisor = null;
            }
            Step("PASSED");
            return 0;
        }
        catch (Exception ex)
        {
            Step("FAILED: " + ex);
            return 1;
        }
        finally
        {
            if (supervisor is not null) await supervisor.StopAsync();
            Directory.CreateDirectory(SettingsService.DataFolder);
            await File.WriteAllLinesAsync(LogPath, log);
        }
    }

    private static async Task RunSuiteAsync(ConnectionSupervisor supervisor, Action<string> step)
    {
        supervisor.Start();
        var until = DateTime.UtcNow.AddSeconds(60);
        while (supervisor.MountPoint is null)
        {
            if (supervisor.State == ConnectionState.Error || supervisor.MountError is not null || DateTime.UtcNow > until)
                throw new InvalidOperationException($"Not mounted: {supervisor.State} {supervisor.LastError} {supervisor.MountError}");
            await Task.Delay(200);
        }
        string root = supervisor.MountPoint + "\\";
        step($"mounted {root} over {supervisor.Transport}");

        var drive = new DriveInfo(root);
        step($"drive: {drive.DriveFormat}, {drive.TotalSize} bytes, label \"{drive.VolumeLabel}\"");

        string dir = Path.Combine(root, "landrive-mount-test-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        Check(Directory.Exists(dir), "folder created");

        var data = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 123);
        string file = Path.Combine(dir, "Данные файла.bin");
        await File.WriteAllBytesAsync(file, data);
        Check(new FileInfo(file).Length == data.Length, "length after write");
        Check((await File.ReadAllBytesAsync(file)).AsSpan().SequenceEqual(data), "content read back");
        step("write and read back");

        using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read))
        {
            var buffer = new byte[4096];
            fs.Position = 2_000_000;
            int n = await fs.ReadAtLeastAsync(buffer, buffer.Length);
            Check(n == buffer.Length && buffer.AsSpan().SequenceEqual(data.AsSpan(2_000_000, 4096)), "random read");
        }
        step("random read");

        using (var fs = new FileStream(file, FileMode.Append, FileAccess.Write))
            await fs.WriteAsync("tail"u8.ToArray());
        var appended = await File.ReadAllBytesAsync(file);
        Check(appended.Length == data.Length + 4 && appended.AsSpan(data.Length).SequenceEqual("tail"u8), "append");
        step("append");

        string renamed = Path.Combine(dir, "renamed.bin");
        File.Move(file, renamed);
        Check(!File.Exists(file) && File.Exists(renamed), "rename");
        File.WriteAllText(Path.Combine(dir, "small.txt"), "hello");
        var names = Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(n => n).ToArray();
        Check(names.SequenceEqual(new[] { "renamed.bin", "small.txt" }), "listing: " + string.Join(", ", names));
        Check(File.ReadAllText(Path.Combine(dir, "SMALL.TXT")) == "hello", "case-insensitive open");
        step("rename, list, case-insensitive names");

        // What the drive shows must be on the server (after the background queue has drained).
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
            await (supervisor.Volume?.WaitForUploadsAsync(cts.Token) ?? Task.CompletedTask);
        string remoteDir = "/" + Path.GetFileName(dir);
        var onServer = await supervisor.ExecuteAsync((fs, ct) => fs.GetItemAsync(remoteDir + "/renamed.bin", ct));
        Check(onServer?.Length == data.Length + 4, $"uploaded to the server: {onServer?.Length}");
        var tmp = await supervisor.ExecuteAsync((fs, ct) => fs.ListAsync(remoteDir, ct));
        Check(tmp.Count == 2, "server listing: " + string.Join(", ", tmp.Select(i => i.Name)));
        if (supervisor.Volume?.Cache is { } cache) step($"read cache: {cache.Count} files, {cache.TotalBytes} bytes");
        step("server has the files");

        // A file added on the server by someone else: Explorer (here a FileSystemWatcher) must hear about it.
        using (var watcher = new FileSystemWatcher(dir) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size })
        {
            var created = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            watcher.Created += (_, e) => created.TrySetResult(e.Name ?? "");
            watcher.EnableRaisingEvents = true;
            _ = Directory.GetFiles(dir); // the folder is shown, so it is watched
            await supervisor.ExecuteAsync((fs, ct) => fs.UploadAsync(remoteDir + "/from-server.txt", new MemoryStream("remote"u8.ToArray()), null, null, ct));
            string name = await created.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Check(name == "from-server.txt", "change notification: " + name);
            Check(File.ReadAllText(Path.Combine(dir, "from-server.txt")) == "remote", "file added on the server is readable");
            File.Delete(Path.Combine(dir, "from-server.txt"));
        }
        step("change made on the server reached Explorer");

        File.Delete(renamed);
        File.Delete(Path.Combine(dir, "small.txt"));
        Directory.Delete(dir);
        Check(!Directory.Exists(dir), "folder deleted");
        step("delete");

        await supervisor.StopAsync();
        Check(!Directory.Exists(root), "unmounted");
        step("unmounted");
    }

    private static void Check(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException("Check failed: " + what);
    }
}
