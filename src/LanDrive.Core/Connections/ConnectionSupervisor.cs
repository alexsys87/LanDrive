using LanDrive.Core.Remote;
using LanDrive.Core.Vfs;

namespace LanDrive.Core.Connections;

/// <summary>
/// Keeps one server connected: waits until the server is reachable, connects, mounts the drive, checks the
/// connection periodically and reconnects after it breaks (immediately when the network changes).
/// The drive stays mounted while offline (configurable); its operations then fail fast instead of hanging.
/// </summary>
public sealed class ConnectionSupervisor : IRemoteSession, IAsyncDisposable, IDisposable
{
    private readonly IRemoteFileSystemFactory _factory;
    private readonly IReachability _reachability;
    private readonly IDriveMounter? _mounter;
    private readonly Func<ConnectionOptions> _options;
    private readonly Func<ConnectionSupervisor, DriveVolume>? _volumeFactory;
    private readonly INetworkEnvironment? _network;
    private readonly IReadOnlyList<NetworkRule> _rules;
    private readonly AsyncSignal _retry = new();
    private readonly AsyncSignal _suspect = new();
    private readonly object _gate = new();

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile IRemoteFileSystem? _current;
    private DriveVolume? _volume;
    private IMountedDrive? _drive;

    public ConnectionSupervisor(ConnectionProfile profile, IRemoteFileSystemFactory factory, IReachability reachability,
        IDriveMounter? mounter, Func<ConnectionOptions> options, Func<ConnectionSupervisor, DriveVolume>? volumeFactory = null,
        INetworkEnvironment? network = null)
    {
        Profile = profile;
        _factory = factory;
        _reachability = reachability;
        _mounter = mounter;
        _options = options;
        _volumeFactory = volumeFactory;
        _network = network;
        _rules = NetworkRules.Parse(profile.NetworkRules);
    }

    /// <summary>How often the network is checked against the rules while waiting for an allowed one.</summary>
    public TimeSpan NetworkRecheckInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Files of the mounted drive waiting to be uploaded.</summary>
    public int PendingUploadCount => _volume?.PendingUploadCount ?? 0;

    public long PendingUploadBytes => _volume?.PendingUploadBytes ?? 0;

    /// <summary>The profile's network rules allow connecting in the current network.</summary>
    public bool IsNetworkAllowed()
    {
        if (_rules.Count == 0 || _network is null) return true;
        NetworkSnapshot snapshot;
        try { snapshot = _network.Current(); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Net.NetworkInformation.NetworkInformationException)
        {
            return true;
        }
        return NetworkRules.Allows(_rules, snapshot);
    }

    public ConnectionProfile Profile { get; }
    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;
    /// <summary>Why the last attempt failed or the connection broke.</summary>
    public string? LastError { get; private set; }
    public RemoteException? LastException { get; private set; }
    /// <summary>Set when the drive could not be mounted (the connection itself works).</summary>
    public string? MountError { get; private set; }
    public string? MountPoint => _drive?.MountPoint;
    public string? Transport { get; private set; }
    public DateTime? ConnectedSinceUtc { get; private set; }
    public DateTime? NextRetryUtc { get; private set; }
    public int Attempt { get; private set; }
    public bool IsRunning => _loop is { IsCompleted: false };
    public DriveVolume? Volume => _volume;

    public bool IsOnline => _current is not null && State == ConnectionState.Connected;
    public RemoteCapabilities Capabilities => _current?.Capabilities ?? RemoteCapabilities.None;

    /// <summary>Raised from background threads whenever a property above changes.</summary>
    public event EventHandler? Changed;

    /// <summary>Raised when the connection is established (true) or lost (false) after having been established.</summary>
    public event EventHandler<bool>? OnlineChanged;

    public void Start()
    {
        lock (_gate)
        {
            if (IsRunning) return;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            LastError = null;
            LastException = null;
            _loop = Task.Run(() => RunAsync(token));
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task? loop;
        lock (_gate)
        {
            cts = _cts;
            loop = _loop;
            _cts = null;
        }
        if (cts is null) return;
        await cts.CancelAsync().ConfigureAwait(false);
        if (loop is not null)
        {
            try { await loop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        cts.Dispose();
        Unmount();
        DropConnection(notify: false);
        NextRetryUtc = null;
        SetState(ConnectionState.Disconnected);
    }

    /// <summary>Skips the current wait (the user pressed "Connect now" or the network came up).</summary>
    public void RetryNow()
    {
        _retry.Set();
        if (!IsRunning) Start();
    }

    /// <summary>The network configuration changed: check the connection now and retry if waiting.</summary>
    public void NetworkChanged()
    {
        _retry.Set();
        _suspect.Set();
    }

    /// <summary>An operation failed in a way that may mean the connection is broken.</summary>
    public void ReportProblem(Exception error)
    {
        LastError = error.Message;
        _suspect.Set();
    }

    public async Task<T> ExecuteAsync<T>(Func<IRemoteFileSystem, CancellationToken, Task<T>> operation, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var fs = _current;
        if (fs is null || State != ConnectionState.Connected) throw RemoteException.Offline();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var limit = timeout ?? _options().OperationTimeout;
        if (limit != System.Threading.Timeout.InfiniteTimeSpan) cts.CancelAfter(limit);
        try
        {
            return await operation(fs, cts.Token).ConfigureAwait(false);
        }
        catch (RemoteException ex)
        {
            if (ex.IsConnectionProblem) ReportProblem(ex);
            throw;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            var timeoutError = new RemoteException(RemoteError.Timeout, "The server did not answer in time.", ex);
            ReportProblem(timeoutError);
            throw timeoutError;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var mapped = RemoteException.From(ex);
            if (mapped.IsConnectionProblem) ReportProblem(mapped);
            throw mapped;
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        Attempt = 0;
        bool wasOnline = false;
        while (!ct.IsCancellationRequested)
        {
            var options = _options();
            var profile = Profile;

            if (!IsNetworkAllowed())
            {
                await WaitForNetworkAsync(ct).ConfigureAwait(false);
                continue;
            }

            SetState(Attempt == 0 || State == ConnectionState.WaitingForNetwork ? ConnectionState.Connecting : State);
            bool reachable = profile.ProbeHost is not { } probeHost
                || await _reachability.IsReachableAsync(probeHost, profile.EffectivePort, options.ConnectTimeout, ct).ConfigureAwait(false);
            if (!reachable)
            {
                Fail(new RemoteException(RemoteError.ConnectionLost, $"{profile.ProbeHost}:{profile.EffectivePort} is not reachable."));
                if (!profile.AutoReconnect && !wasOnline) { SetState(ConnectionState.Error); return; }
                await WaitBeforeRetryAsync(options, ct).ConfigureAwait(false);
                continue;
            }

            SetState(ConnectionState.Connecting);
            IRemoteFileSystem fs;
            try
            {
                fs = _factory.Create(profile, options);
            }
            catch (Exception ex)
            {
                Fail(RemoteException.From(ex));
                SetState(ConnectionState.Error);
                return;
            }

            try
            {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(options.ConnectTimeout + options.OperationTimeout);
                await fs.ConnectAsync(connectCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await DisposeQuietlyAsync(fs).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;
                var error = ex is OperationCanceledException
                    ? new RemoteException(RemoteError.Timeout, "The server did not answer in time.", ex)
                    : RemoteException.From(ex);
                Fail(error);
                if (error.IsFatalForConnect || (!profile.AutoReconnect && !wasOnline))
                {
                    SetState(ConnectionState.Error);
                    return;
                }
                await WaitBeforeRetryAsync(options, ct).ConfigureAwait(false);
                continue;
            }

            _current = fs;
            Transport = fs.TransportName;
            ConnectedSinceUtc = DateTime.UtcNow;
            NextRetryUtc = null;
            LastError = null;
            LastException = null;
            Attempt = 0;
            _suspect.Consume();
            SetState(ConnectionState.Connected);
            wasOnline = true;
            EnsureMounted(profile);
            OnlineChanged?.Invoke(this, true); // after mounting: handlers may open the drive

            _volume?.ResumeUploads();

            await MonitorAsync(fs, options, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            // The connection is gone.
            DropConnection(notify: true);
            if (!_options().KeepDriveWhenOffline) Unmount();
            if (!profile.AutoReconnect)
            {
                Unmount();
                SetState(ConnectionState.Disconnected);
                return;
            }
            SetState(ConnectionState.WaitingForServer);
            // First retry right away: often only the session dropped (server restart, Wi-Fi roaming).
        }
    }

    private async Task MonitorAsync(IRemoteFileSystem fs, ConnectionOptions options, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (!_suspect.Consume())
            {
                var wake = _suspect.WaitAsync();
                try
                {
                    await Task.WhenAny(Task.Delay(options.HealthCheckInterval, ct), wake).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
                if (ct.IsCancellationRequested) return;
                _suspect.Consume();
            }

            if (!IsNetworkAllowed())
            {
                Fail(new RemoteException(RemoteError.ConnectionLost, "The computer left the networks this connection is allowed in."));
                return;
            }

            try
            {
                using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                pingCts.CancelAfter(options.OperationTimeout);
                await fs.PingAsync(pingCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) return;
                Fail(ex is OperationCanceledException
                    ? new RemoteException(RemoteError.Timeout, "The server stopped answering.", ex)
                    : RemoteException.From(ex));
                return;
            }
        }
    }

    /// <summary>Waits (without counting attempts) until the network changes or the next periodic check.</summary>
    private async Task WaitForNetworkAsync(CancellationToken ct)
    {
        Attempt = 0;
        NextRetryUtc = null;
        LastError = null;
        LastException = null;
        SetState(ConnectionState.WaitingForNetwork);
        if (_retry.Consume()) await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false); // let the change settle
        var wake = _retry.WaitAsync();
        try
        {
            await Task.WhenAny(Task.Delay(NetworkRecheckInterval, ct), wake).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        _retry.Consume();
    }

    private async Task WaitBeforeRetryAsync(ConnectionOptions options, CancellationToken ct)
    {
        var delay = options.RetryDelay(Attempt++);
        NextRetryUtc = DateTime.UtcNow + delay;
        SetState(ConnectionState.WaitingForServer);
        if (_retry.Consume()) return;
        var wake = _retry.WaitAsync();
        try
        {
            await Task.WhenAny(Task.Delay(delay, ct), wake).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        _retry.Consume();
        NextRetryUtc = null;
    }

    private void EnsureMounted(ConnectionProfile profile)
    {
        if (!profile.MountDrive || _mounter is null || _volumeFactory is null) return;
        if (_drive is not null) return;
        if (!_mounter.IsAvailable)
        {
            MountError = "WinFsp is not installed.";
            RaiseChanged();
            return;
        }
        try
        {
            if (_volume is null)
            {
                _volume = _volumeFactory(this);
                _volume.UploadsChanged += (_, _) => RaiseChanged();
            }
            string label = string.IsNullOrWhiteSpace(profile.VolumeLabel) ? profile.DisplayName : profile.VolumeLabel;
            _drive = _mounter.Mount(_volume, new MountRequest(profile.DriveLetter, label, profile.DisplayName, NetworkDrive: true));
            MountError = null;
        }
        catch (Exception ex)
        {
            MountError = ex.Message;
        }
        RaiseChanged();
    }

    private void Unmount()
    {
        var drive = Interlocked.Exchange(ref _drive, null);
        if (drive is not null)
        {
            try { drive.Dispose(); }
            catch (Exception ex) { MountError = ex.Message; }
        }
        var volume = Interlocked.Exchange(ref _volume, null);
        volume?.Dispose();
        RaiseChanged();
    }

    private void DropConnection(bool notify)
    {
        var fs = Interlocked.Exchange(ref _current, null);
        ConnectedSinceUtc = null;
        Transport = null;
        if (fs is null) return;
        _ = DisposeQuietlyAsync(fs);
        if (notify) OnlineChanged?.Invoke(this, false);
    }

    private static async Task DisposeQuietlyAsync(IRemoteFileSystem fs)
    {
        try { await fs.DisposeAsync().ConfigureAwait(false); }
        catch (Exception) { }
    }

    private void Fail(RemoteException error)
    {
        LastException = error;
        LastError = error.Message;
        RaiseChanged();
    }

    private void SetState(ConnectionState state)
    {
        State = state;
        RaiseChanged();
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    public void Dispose() => StopAsync().GetAwaiter().GetResult();
}
