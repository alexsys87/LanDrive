using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.RegularExpressions;
using LanDrive.Core.Connections;
using LanDrive.Core.Remote;
using Renci.SshNet;

namespace LanDrive.Protocols;

/// <summary>
/// SCP: files are transferred with the scp protocol, folders are listed and changed with shell commands
/// over the same SSH server (find/stat, mkdir, rm, mv, df), like WinSCP's SCP mode. For servers without
/// the SFTP subsystem (routers, embedded Linux). Reads cannot start in the middle of a file.
/// </summary>
public sealed partial class ScpFileSystem(ConnectionProfile profile, string? password, string? keyPassphrase, ConnectionOptions options) : IRemoteFileSystem
{
    private SshClient? _ssh;
    private ScpClient? _scp;
    private string _root = "/";
    private string? _rejectedHostKey;
    private bool _useStat; // no "find -printf" (BusyBox)

    public RemoteCapabilities Capabilities => RemoteCapabilities.Write | RemoteCapabilities.SetModifiedTime | RemoteCapabilities.SpaceInfo;

    public string TransportName => "SCP";

    private SshClient Ssh => _ssh is { IsConnected: true } s ? s : throw new RemoteException(RemoteError.ConnectionLost, "The SSH connection is closed.");
    private ScpClient Scp => _scp is { IsConnected: true } s ? s : throw new RemoteException(RemoteError.ConnectionLost, "The SCP connection is closed.");

    private string Full(string path) => RemotePath.Join(_root, path);

    /// <summary>Quotes a value for a POSIX shell.</summary>
    internal static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        var ssh = new SshClient(SshCommon.CreateConnectionInfo(profile, password, keyPassphrase, options));
        var scp = new ScpClient(SshCommon.CreateConnectionInfo(profile, password, keyPassphrase, options), RemotePathTransformation.ShellQuote)
        {
            OperationTimeout = Timeout.InfiniteTimeSpan,
        };
        if (options.KeepAliveInterval > TimeSpan.Zero)
        {
            ssh.KeepAliveInterval = options.KeepAliveInterval;
            scp.KeepAliveInterval = options.KeepAliveInterval;
        }
        SshCommon.VerifyHostKey(ssh, profile, fp => _rejectedHostKey = fp);
        SshCommon.VerifyHostKey(scp, profile, fp => _rejectedHostKey = fp);
        try
        {
            await ssh.ConnectAsync(cancellationToken).ConfigureAwait(false);
            await scp.ConnectAsync(cancellationToken).ConfigureAwait(false);
            _ssh = ssh;
            _scp = scp;
            string home = (await RunAsync("pwd", cancellationToken).ConfigureAwait(false)).Trim();
            _root = SftpFileSystem.ResolveRoot(profile.RemotePath, home);
            var probe = await RunRawAsync("LC_ALL=C find " + Quote(_root) + " -maxdepth 0 -printf '%Y'", cancellationToken).ConfigureAwait(false);
            if (probe.Exit != 0 || probe.Output.Length == 0)
            {
                _useStat = true;
                var item = await GetItemAsync(RemotePath.Root, cancellationToken).ConfigureAwait(false);
                if (item is null) throw RemoteException.NotFound(_root);
            }
            else if (probe.Output.Trim() != "d")
            {
                throw new RemoteException(RemoteError.NotFound, $"Not a folder: {_root}");
            }
        }
        catch (Exception ex)
        {
            _ssh = null;
            _scp = null;
            ssh.Dispose();
            scp.Dispose();
            throw SshCommon.Map(ex, profile.RemotePath, _rejectedHostKey);
        }
    }

    public async Task PingAsync(CancellationToken cancellationToken) => await RunAsync("echo ok", cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<RemoteItem>> ListAsync(string path, CancellationToken cancellationToken)
    {
        string dir = Full(path);
        string command = _useStat
            ? $"cd {Quote(dir)} && for f in * .[!.]* ..?*; do [ -e \"$f\" ] || [ -L \"$f\" ] || continue; LC_ALL=C stat -L -c '%F|%s|%Y|%n' -- \"$f\" 2>/dev/null; done"
            : $"LC_ALL=C find {Quote(dir)} -mindepth 1 -maxdepth 1 -printf '%Y\\t%s\\t%T@\\t%f\\0'";
        var result = await RunRawAsync(command, cancellationToken).ConfigureAwait(false);
        if (result.Exit != 0 && result.Output.Length == 0) throw CommandError(result.Error, path);
        return _useStat ? ParseStat(result.Output) : ParseFind(result.Output);
    }

    internal static List<RemoteItem> ParseFind(string output)
    {
        var items = new List<RemoteItem>();
        foreach (var record in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = record.TrimStart('\n').Split('\t', 4);
            if (f.Length < 4) continue;
            bool dir = f[0] == "d";
            if (!dir && f[0] is not ("f" or "N" or "L")) continue; // devices, sockets, pipes
            long.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long size);
            items.Add(new RemoteItem(f[3], dir, dir ? 0 : size, UnixTime(f[2])));
        }
        return items;
    }

    internal static List<RemoteItem> ParseStat(string output)
    {
        var items = new List<RemoteItem>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.Split('|', 4);
            if (f.Length < 4) continue;
            bool dir = f[0] == "directory";
            if (!dir && !f[0].Contains("regular", StringComparison.Ordinal)) continue;
            long.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long size);
            string name = f[3].Contains('/') ? f[3][(f[3].LastIndexOf('/') + 1)..] : f[3];
            items.Add(new RemoteItem(name, dir, dir ? 0 : size, UnixTime(f[2])));
        }
        return items;
    }

    private static DateTime UnixTime(string seconds) =>
        double.TryParse(seconds, NumberStyles.Float, CultureInfo.InvariantCulture, out double s)
            ? DateTime.UnixEpoch.AddSeconds(s) : DateTime.UnixEpoch;

    public async Task<RemoteItem?> GetItemAsync(string path, CancellationToken cancellationToken)
    {
        string full = Full(path);
        string command = _useStat
            ? $"LC_ALL=C stat -L -c '%F|%s|%Y|%n' -- {Quote(full)}"
            : $"LC_ALL=C find {Quote(full)} -maxdepth 0 -printf '%Y\\t%s\\t%T@\\t%f\\0'";
        var result = await RunRawAsync(command, cancellationToken).ConfigureAwait(false);
        if (result.Exit != 0) return null;
        var items = _useStat ? ParseStat(result.Output) : ParseFind(result.Output);
        return items.Count == 0 ? null : items[0] with { Name = RemotePath.GetName(path) };
    }

    public Task<Stream> OpenReadAsync(string path, long offset, CancellationToken cancellationToken)
    {
        var scp = Scp;
        string full = Full(path);
        var pipe = new AnonymousPipeServerStream(PipeDirection.Out);
        var reader = new AnonymousPipeClientStream(PipeDirection.In, pipe.ClientSafePipeHandle);
        var download = Task.Run(() =>
        {
            try { scp.Download(full, pipe); }
            finally { pipe.Dispose(); }
        }, CancellationToken.None);
        Stream stream = new DownloadStream(reader, download, path);
        return Task.FromResult(offset > 0 ? Skip(stream, offset) : stream);
    }

    private static Stream Skip(Stream stream, long offset)
    {
        var buffer = new byte[81920];
        while (offset > 0)
        {
            int n = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, offset));
            if (n == 0) break;
            offset -= n;
        }
        return stream;
    }

    public async Task UploadAsync(string path, Stream content, DateTime? lastWriteTimeUtc, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        var scp = Scp;
        string full = Full(path);
        void OnUploading(object? sender, Renci.SshNet.Common.ScpUploadEventArgs e) => progress?.Report(e.Uploaded);
        try
        {
            if (progress is not null) scp.Uploading += OnUploading;
            await Task.Run(() => scp.Upload(content, full), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw SshCommon.Map(ex, path);
        }
        finally
        {
            if (progress is not null) scp.Uploading -= OnUploading;
        }
        if (lastWriteTimeUtc is { } mtime)
        {
            long seconds = new DateTimeOffset(DateTime.SpecifyKind(mtime, DateTimeKind.Utc)).ToUnixTimeSeconds();
            await RunRawAsync($"touch -c -m -d @{seconds} -- {Quote(full)}", cancellationToken).ConfigureAwait(false);
        }
    }

    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken) =>
        RunCheckedAsync($"mkdir -- {Quote(Full(path))}", path, cancellationToken);

    public Task DeleteFileAsync(string path, CancellationToken cancellationToken) =>
        RunCheckedAsync($"rm -- {Quote(Full(path))}", path, cancellationToken);

    public Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken) =>
        RunCheckedAsync($"rmdir -- {Quote(Full(path))}", path, cancellationToken);

    public async Task MoveAsync(string fromPath, string toPath, bool overwrite, CancellationToken cancellationToken)
    {
        if (!overwrite && await GetItemAsync(toPath, cancellationToken).ConfigureAwait(false) is not null)
            throw new RemoteException(RemoteError.AlreadyExists, $"Already exists: {toPath}");
        await RunCheckedAsync($"mv -f -- {Quote(Full(fromPath))} {Quote(Full(toPath))}", fromPath, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        var result = await RunRawAsync($"LC_ALL=C df -Pk -- {Quote(_root)}", cancellationToken).ConfigureAwait(false);
        return result.Exit == 0 ? ParseDf(result.Output) : null;
    }

    internal static SpaceInfo? ParseDf(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 2) return null;
        var m = DfRegex().Match(string.Join(' ', lines.Skip(1)));
        if (!m.Success) return null;
        long total = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 1024;
        long free = long.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) * 1024;
        return new SpaceInfo(total, free);
    }

    [GeneratedRegex(@"\s(\d+)\s+(\d+)\s+(\d+)\s+\d+%")]
    private static partial Regex DfRegex();

    private async Task RunCheckedAsync(string command, string path, CancellationToken ct)
    {
        var result = await RunRawAsync(command, ct).ConfigureAwait(false);
        if (result.Exit != 0) throw CommandError(result.Error, path);
    }

    private async Task<string> RunAsync(string command, CancellationToken ct)
    {
        var result = await RunRawAsync(command, ct).ConfigureAwait(false);
        if (result.Exit != 0) throw CommandError(result.Error, command);
        return result.Output;
    }

    private async Task<(int Exit, string Output, string Error)> RunRawAsync(string command, CancellationToken ct)
    {
        try
        {
            using var cmd = Ssh.CreateCommand(command, Encoding.UTF8);
            cmd.CommandTimeout = options.OperationTimeout;
            await cmd.ExecuteAsync(ct).ConfigureAwait(false);
            return (cmd.ExitStatus ?? -1, cmd.Result, cmd.Error);
        }
        catch (Exception ex)
        {
            throw SshCommon.Map(ex);
        }
    }

    internal static RemoteException CommandError(string stderr, string path)
    {
        string e = stderr.Trim();
        if (e.Contains("No such file", StringComparison.OrdinalIgnoreCase)) return RemoteException.NotFound(path);
        if (e.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) || e.Contains("Read-only", StringComparison.OrdinalIgnoreCase))
            return new RemoteException(RemoteError.AccessDenied, $"Access denied: {path}");
        if (e.Contains("File exists", StringComparison.OrdinalIgnoreCase)) return new RemoteException(RemoteError.AlreadyExists, $"Already exists: {path}");
        if (e.Contains("not empty", StringComparison.OrdinalIgnoreCase)) return new RemoteException(RemoteError.DirectoryNotEmpty, $"The folder is not empty: {path}");
        return new RemoteException(RemoteError.Other, e.Length > 0 ? e : $"The command failed: {path}");
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        foreach (var client in new BaseClient?[] { Interlocked.Exchange(ref _ssh, null), Interlocked.Exchange(ref _scp, null) })
        {
            if (client is null) continue;
            try { if (client.IsConnected) client.Disconnect(); }
            catch (Exception) { }
            client.Dispose();
        }
    }

    /// <summary>Reading end of the download pipe; reports a failed download instead of a silently short file.</summary>
    private sealed class DownloadStream(Stream pipe, Task download, string path) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = pipe.Read(buffer, offset, count);
            if (n == 0 && count > 0) Complete();
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int n = await pipe.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (n == 0 && buffer.Length > 0) Complete();
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private void Complete()
        {
            try { download.GetAwaiter().GetResult(); }
            catch (Exception ex) { throw SshCommon.Map(ex, path); }
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                pipe.Dispose(); // the writer then fails and the download ends
                download.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            }
            base.Dispose(disposing);
        }
    }
}
