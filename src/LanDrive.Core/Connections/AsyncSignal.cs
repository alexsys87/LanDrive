namespace LanDrive.Core.Connections;

/// <summary>Wakes everybody who waits right now; later waiters wait for the next <see cref="Set"/>.</summary>
internal sealed class AsyncSignal
{
    private TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _pending;

    public Task WaitAsync() => Volatile.Read(ref _tcs).Task;

    /// <summary>True if <see cref="Set"/> was called since the last call (and clears the flag).</summary>
    public bool Consume() => Interlocked.Exchange(ref _pending, 0) != 0;

    public void Set()
    {
        Volatile.Write(ref _pending, 1);
        Interlocked.Exchange(ref _tcs, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }
}
