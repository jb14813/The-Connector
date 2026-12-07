using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Services;

namespace TheConnectorApp;

/// <summary>Caller-facing handle for a forwarded stream: the opened result plus a
/// Completion task that finishes when the blocking byte-pump (Bind) ends.</summary>
internal readonly record struct ForwardStream<T>(T Ready, Task Completion);

/// <summary>
/// Per-tab forwarding budget. Runs the blocking SSH channel open + Bind() copy on
/// DEDICATED (non-ThreadPool) threads under a per-tab concurrency cap, so a slow/flaky
/// tail can only ever exhaust its own threads — never the shared ThreadPool, never another
/// tab. One instance per <see cref="SshConnectionManager"/> (i.e. per tab). See
/// docs/superpowers/specs/2026-06-08-per-tab-forwarding-isolation-design.md.
/// </summary>
internal sealed class TabForwardingExecutor : IDisposable
{
    // Default per-tab cap. Generous enough that healthy SFCS (1-3 concurrent, draining in
    // ~1ms) never hits it; finite so a stalled tab caps its dedicated threads. Constant by
    // design — not a user setting.
    private const int DefaultMaxConcurrent = 16;

    private readonly SemaphoreSlim _permits;
    private readonly int _maxConcurrent;
    private readonly Func<string?>? _slugProvider;
    private readonly CancellationTokenSource _stopCts = new();
    private int _started;        // forwards currently holding a permit (running on a thread)
    private int _stopped;        // 0 = accepting, 1 = torn down
    private int _saturatedFlag;  // edge-trigger for saturation logging

    public TabForwardingExecutor(int maxConcurrent = DefaultMaxConcurrent, Func<string?>? slugProvider = null)
    {
        if (maxConcurrent < 1) throw new ArgumentOutOfRangeException(nameof(maxConcurrent));
        _maxConcurrent = maxConcurrent;
        _permits = new SemaphoreSlim(maxConcurrent, maxConcurrent);
        _slugProvider = slugProvider;
    }

    /// <summary>Diagnostics/tests: number of forwards currently holding a permit.</summary>
    internal int StartedCount => Volatile.Read(ref _started);

    /// <summary>
    /// Acquire a permit (cancellable while queued), run a blocking open+bind action on a
    /// dedicated thread, release the permit when it returns. Throws
    /// <see cref="OperationCanceledException"/> if cancelled while queued or after teardown.
    /// </summary>
    public async Task RunForwardAsync(Action blockingOpenAndBind, CancellationToken ct)
    {
        if (blockingOpenAndBind is null) throw new ArgumentNullException(nameof(blockingOpenAndBind));
        ThrowIfStopped();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopCts.Token);
        await AcquireAsync(linked.Token).ConfigureAwait(false);
        try
        {
            await RunOnDedicatedThreadAsync(blockingOpenAndBind).ConfigureAwait(false);
        }
        finally
        {
            ReleaseGuarded();
        }
    }

    /// <summary>
    /// Stream variant. Acquires a permit, runs <paramref name="open"/> (blocking channel
    /// open) on a dedicated thread, returns its result once the channel is open, then
    /// continues running <paramref name="bind"/> (blocking byte-pump) on the SAME dedicated
    /// thread, releasing the permit when bind returns. The returned
    /// <see cref="ForwardStream{T}.Completion"/> completes when bind ends. If
    /// <paramref name="open"/> throws, the permit is released and the returned task faults.
    /// </summary>
    public async Task<ForwardStream<T>> RunForwardStreamAsync<T>(Func<T> open, Action<T> bind, CancellationToken ct)
    {
        if (open is null) throw new ArgumentNullException(nameof(open));
        if (bind is null) throw new ArgumentNullException(nameof(bind));
        ThrowIfStopped();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopCts.Token);
        await AcquireAsync(linked.Token).ConfigureAwait(false);

        var ready = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        var completion = Task.Factory.StartNew(() =>
        {
            T handle;
            try
            {
                handle = open();
            }
            catch (Exception ex)
            {
                ReleaseGuarded();      // open failed → release the permit we took
                ready.SetException(ex);
                return;
            }

            ready.SetResult(handle);   // caller can now use the stream

            try
            {
                bind(handle);
            }
            finally
            {
                ReleaseGuarded();
            }
        }, CancellationToken.None,
           TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
           TaskScheduler.Default);

        var result = await ready.Task.ConfigureAwait(false); // throws if open() threw
        return new ForwardStream<T>(result, completion);
    }

    /// <summary>Teardown (tab close only). Stop accepting new work and cancel queued
    /// waiters. Does NOT abort running binds — those end when their SSH channel is closed by
    /// the disconnect path. The semaphore is intentionally not disposed (in-flight binds
    /// still release; releases are guarded), and _stopCts is left for GC to avoid racing
    /// in-flight linked token sources.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        try { _stopCts.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void ThrowIfStopped()
    {
        if (Volatile.Read(ref _stopped) != 0 || _stopCts.IsCancellationRequested)
            throw new OperationCanceledException("Tab forwarding executor stopped.");
    }

    private async Task AcquireAsync(CancellationToken ct)
    {
        // Honor cancellation/teardown BEFORE the fast path — a permit being immediately
        // available must not let an already-cancelled forward start (which could open a
        // channel on an endpoint/session that is already being torn down).
        ct.ThrowIfCancellationRequested();

        // Cancellation is checked explicitly immediately before and after this
        // non-blocking probe; do not let it cancel inside SemaphoreSlim after a
        // permit has been claimed but before our guarded release path runs.
        if (_permits.Wait(0, CancellationToken.None)) // fast path: a permit was free
        {
            // Re-check AFTER acquiring — cancellation may have won the race with Wait(0).
            // If so, give the permit back and surface cancellation instead of starting.
            if (ct.IsCancellationRequested)
            {
                ReleasePermitGuarded();
                ct.ThrowIfCancellationRequested();
            }
        }
        else
        {
            if (Interlocked.Exchange(ref _saturatedFlag, 1) == 0) LogSaturation();
            await _permits.WaitAsync(ct).ConfigureAwait(false); // throws OCE if cancelled while queued
        }
        Interlocked.Increment(ref _started);
    }

    private void ReleaseGuarded()
    {
        Interlocked.Decrement(ref _started);
        if (Volatile.Read(ref _started) < _maxConcurrent)
            Interlocked.Exchange(ref _saturatedFlag, 0); // re-arm the edge-triggered log
        ReleasePermitGuarded();
    }

    // Release a permit without touching _started — used by the cancellation fast-path race
    // (where _started was never incremented) and by ReleaseGuarded (after it decrements).
    private void ReleasePermitGuarded()
    {
        try { _permits.Release(); }
        catch (ObjectDisposedException) { /* torn down — safe */ }
        catch (SemaphoreFullException) { /* never release more than taken */ }
    }

    private static Task RunOnDedicatedThreadAsync(Action action) =>
        Task.Factory.StartNew(action, CancellationToken.None,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default);

    private void LogSaturation() =>
        NetLog.Warn(NetLogCategory.Tunnel, _slugProvider?.Invoke(), "forward.saturated",
            $"Per-tab forwarding cap ({_maxConcurrent}) reached — new connections on this tab are queuing.");
}
