using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using LanDrive.Core.Protocols.WebDav;
using LanDrive.Core.Remote;

namespace LanDrive.Core.Protocols.Rclone;

/// <summary>Where and how rclone runs for a connection.</summary>
public sealed record RcloneOptions(string Executable, string? ConfigFile, string Remote, string? RemotePath, bool ReadOnly,
    TimeSpan OperationTimeout, TimeSpan StartTimeout)
{
    /// <summary>How long rclone itself caches folder listings (LanDrive caches on top of it).</summary>
    public TimeSpan DirectoryCacheTime { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Any rclone remote (Google Drive, S3, Mega, pCloud, Yandex, …): runs <c>rclone serve webdav</c> for the remote on a free
/// loopback port with a random password and talks to it with the WebDAV client. The rclone process lives as long as the
/// connection; if it dies, operations fail as a lost connection and the supervisor starts a new one.
/// </summary>
public sealed class RcloneFileSystem(RcloneOptions options) : IRemoteFileSystem
{
    private Process? _process;
    private WebDavFileSystem? _webDav;
    private readonly StringBuilder _log = new();

    public RemoteCapabilities Capabilities => _webDav?.Capabilities ?? RemoteCapabilities.None;

    public string TransportName => "rclone " + RcloneTool.RemoteSpec(options.Remote, null);

    /// <summary>Address of the local WebDAV server (for diagnostics).</summary>
    public Uri? ServerUri { get; private set; }

    private WebDavFileSystem WebDav
    {
        get
        {
            if (_process is { HasExited: true }) throw new RemoteException(RemoteError.ConnectionLost, "rclone stopped: " + LastLog());
            return _webDav ?? throw RemoteException.Offline();
        }
    }

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(options.Executable)) throw new RemoteException(RemoteError.NotFound, $"rclone not found: {options.Executable}");
        int port = FreePort();
        string user = "landrive";
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var psi = new ProcessStartInfo(options.Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "serve", "webdav", RcloneTool.RemoteSpec(options.Remote, options.RemotePath), "--addr", $"127.0.0.1:{port}",
                     "--dir-cache-time", $"{Math.Max(1, (int)options.DirectoryCacheTime.TotalSeconds)}s", "--log-level", "NOTICE" })
            psi.ArgumentList.Add(a);
        foreach (var a in RcloneTool.ConfigArgs(options.ConfigFile)) psi.ArgumentList.Add(a);
        if (options.ReadOnly) psi.ArgumentList.Add("--read-only");
        // Credentials through the environment, not the command line.
        psi.Environment["RCLONE_USER"] = user;
        psi.Environment["RCLONE_PASS"] = password;

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new RemoteException(RemoteError.Other, "rclone did not start.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new RemoteException(RemoteError.NotFound, $"rclone cannot be started: {ex.Message}", ex);
        }
        _process = process;
        process.ErrorDataReceived += (_, e) => Append(e.Data);
        process.OutputDataReceived += (_, e) => Append(e.Data);
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();

        try
        {
            await WaitForPortAsync(process, port, cancellationToken).ConfigureAwait(false);
            ServerUri = new Uri($"http://127.0.0.1:{port}/");
            var handler = HttpRemote.CreateHandler(user, password, false, null, TimeSpan.FromSeconds(5));
            var http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
            _webDav = new WebDavFileSystem(ServerUri, http, true, options.OperationTimeout, options.ReadOnly, TransportName);
            await _webDav.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (RemoteException ex) when (process.HasExited || ex.Error == RemoteError.Other)
        {
            Kill();
            throw Classify(LastLog(), ex);
        }
        catch
        {
            Kill();
            throw;
        }
    }

    private async Task WaitForPortAsync(Process process, int port, CancellationToken ct)
    {
        var until = DateTime.UtcNow + options.StartTimeout;
        while (true)
        {
            if (process.HasExited)
            {
                await Task.Delay(100, ct).ConfigureAwait(false); // let the last lines of the log arrive
                throw Classify(LastLog(), null);
            }
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false);
                return;
            }
            catch (SocketException)
            {
            }
            if (DateTime.UtcNow > until) throw new RemoteException(RemoteError.Timeout, "rclone did not start in time: " + LastLog());
            await Task.Delay(150, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Turns rclone's last log lines into an error the supervisor can act on.</summary>
    internal static RemoteException Classify(string log, Exception? inner)
    {
        string text = string.IsNullOrWhiteSpace(log) ? inner?.Message ?? "rclone stopped." : log;
        string l = text.ToLowerInvariant();
        if (l.Contains("didn't find section in config file") || l.Contains("not found in config") || l.Contains("config file not found"))
            return new RemoteException(RemoteError.NotFound, "rclone: " + text, inner);
        if (l.Contains("invalid_grant") || l.Contains("unauthorized") || l.Contains("token expired") || l.Contains("couldn't fetch token")
            || l.Contains("authentication failed") || l.Contains("401") || l.Contains("403 forbidden"))
            return new RemoteException(RemoteError.AuthenticationFailed, "rclone: " + text + " (renew the remote with \"rclone config reconnect\")", inner);
        if (l.Contains("no such host") || l.Contains("dial tcp") || l.Contains("connection refused") || l.Contains("i/o timeout")
            || l.Contains("network is unreachable") || l.Contains("context deadline exceeded") || l.Contains("connectex"))
            return new RemoteException(RemoteError.ConnectionLost, "rclone: " + text, inner);
        return new RemoteException(inner is RemoteException r ? r.Error : RemoteError.ConnectionLost, "rclone: " + text, inner);
    }

    private void Append(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (_log)
        {
            _log.AppendLine(line.Trim());
            if (_log.Length > 8000) _log.Remove(0, _log.Length - 4000);
        }
    }

    /// <summary>The last few lines rclone wrote (errors end up there).</summary>
    public string LastLog()
    {
        lock (_log)
        {
            var lines = _log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return string.Join(" | ", lines.TakeLast(3));
        }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public Task PingAsync(CancellationToken cancellationToken) => WebDav.PingAsync(cancellationToken);
    public Task<IReadOnlyList<RemoteItem>> ListAsync(string path, CancellationToken cancellationToken) => WebDav.ListAsync(path, cancellationToken);
    public Task<RemoteItem?> GetItemAsync(string path, CancellationToken cancellationToken) => WebDav.GetItemAsync(path, cancellationToken);
    public Task<Stream> OpenReadAsync(string path, long offset, CancellationToken cancellationToken) => WebDav.OpenReadAsync(path, offset, cancellationToken);
    public Task UploadAsync(string path, Stream content, DateTime? lastWriteTimeUtc, IProgress<long>? progress, CancellationToken cancellationToken) =>
        WebDav.UploadAsync(path, content, lastWriteTimeUtc, progress, cancellationToken);
    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken) => WebDav.CreateDirectoryAsync(path, cancellationToken);
    public Task DeleteFileAsync(string path, CancellationToken cancellationToken) => WebDav.DeleteFileAsync(path, cancellationToken);
    public Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken) => WebDav.DeleteDirectoryAsync(path, cancellationToken);
    public Task MoveAsync(string fromPath, string toPath, bool overwrite, CancellationToken cancellationToken) =>
        WebDav.MoveAsync(fromPath, toPath, overwrite, cancellationToken);
    public Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken) => WebDav.GetSpaceAsync(cancellationToken);

    private void Kill()
    {
        var process = Interlocked.Exchange(ref _process, null);
        if (process is null) return;
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        process.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        _webDav?.Dispose();
        _webDav = null;
        Kill();
    }
}
