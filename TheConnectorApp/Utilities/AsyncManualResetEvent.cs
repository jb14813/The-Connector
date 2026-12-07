namespace TheConnectorApp.Utilities;

/// <summary>
/// Async manual reset event. BCL doesn't ship one — this is the canonical
/// TCS-based implementation.
///
/// Semantics:
///   - WaitAsync: returns when the event is Set. Multiple concurrent waiters
///     all return when Set() fires.
///   - Set: puts event in signalled state. Subsequent WaitAsync returns immediately.
///   - Reset: puts event back in non-signalled state. Future WaitAsync blocks again.
///   - IsSet: snapshot of current state.
///
/// Thread-safe: all state mutation goes through a single lock.
/// </summary>
internal sealed class AsyncManualResetEvent
{
    private readonly object _gate = new();
    private TaskCompletionSource<bool> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public AsyncManualResetEvent(bool initialState = false)
    {
        if (initialState) _tcs.TrySetResult(true);
    }

    public bool IsSet
    {
        get { lock (_gate) return _tcs.Task.IsCompleted; }
    }

    public Task WaitAsync(CancellationToken ct = default)
    {
        Task signalTask;
        lock (_gate) signalTask = _tcs.Task;
        if (signalTask.IsCompleted) return signalTask;
        if (!ct.CanBeCanceled) return signalTask;
        return signalTask.WaitAsync(ct);
    }

    public void Set()
    {
        TaskCompletionSource<bool> toComplete;
        lock (_gate) toComplete = _tcs;
        toComplete.TrySetResult(true);
    }

    public void Reset()
    {
        lock (_gate)
        {
            if (_tcs.Task.IsCompleted)
                _tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
