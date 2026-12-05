namespace DiskPulse.Sync;

/// <summary>Cooperatively pauses asynchronous sync work without blocking a thread.</summary>
public sealed class SyncPauseController
{
    private readonly object _gate = new();
    private TaskCompletionSource? _resumeSignal;

    public bool IsPaused
    {
        get
        {
            lock (_gate) return _resumeSignal is not null;
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            _resumeSignal ??= new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void Resume()
    {
        TaskCompletionSource? resumeSignal;
        lock (_gate)
        {
            resumeSignal = _resumeSignal;
            _resumeSignal = null;
        }
        resumeSignal?.TrySetResult();
    }

    public Task WaitIfPausedAsync(CancellationToken cancellationToken = default)
    {
        Task waitTask;
        lock (_gate)
        {
            waitTask = _resumeSignal?.Task ?? Task.CompletedTask;
        }
        return waitTask.IsCompleted
            ? Task.CompletedTask
            : waitTask.WaitAsync(cancellationToken);
    }
}
