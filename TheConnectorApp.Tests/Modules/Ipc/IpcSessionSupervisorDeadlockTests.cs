using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

public class IpcSessionSupervisorDeadlockTests
{
    // Regression guard: if the supervisor awaits WaitForExitAsync on a worker
    // whose drain tasks haven't been cancelled, it waits forever. §5.3.3 fix.
    //
    // We simulate the external-detach path by constructing a minimal session
    // harness, starting a worker with tasks that idle (inbound-frame await),
    // calling the equivalent of SignalTransportDetached, and asserting the
    // worker's tasks complete within a bounded wait after the signal.
    [Fact(Timeout = 5000)]
    public async Task SignalTransportDetached_CancelsIdleWorker_WithoutDeadlock()
    {
        using var harness = new SupervisorTestHarness();
        await harness.StartAsync();

        // Worker is idle — no op in flight. Before the fix, WaitForExitAsync
        // would hang forever. After: RequestReconnect cancels _workerCts
        // BEFORE the supervisor starts waiting, so exit is prompt.
        harness.SignalExternalDetach();

        await harness.WaitForWorkerExitAsync(TimeSpan.FromMilliseconds(500));

        Assert.True(harness.WorkerReconnectRequested,
            "Worker's _reconnectRequested flag must be true after external detach");
    }
}

// Minimal test harness. Constructs a real TransferWorker directly with a
// FakePipeHost (which implements the full IIpcPipeHost interface from Task 4b)
// and a fake IIpcSessionSupervisor. This test exercises the worker-side
// RequestReconnect → _workerCts.Cancel → drain-loop-exit path without
// spinning up an IpcSession. The full-IpcSession injection path (via
// PipeHostFactory) is exercised in Task 6's ReconnectTestHarness.
internal sealed class SupervisorTestHarness : IDisposable
{
    private FakeSupervisor? _supervisor;
    private TransferWorker? _worker;
    private FakePipeHost? _host;
    private CancellationTokenSource? _parentCts;

    // Reads the worker's actual internal flag rather than the harness's own
    // bookkeeping. This ensures the assertion verifies that RequestReconnect()
    // correctly set the field on the worker, not merely that the harness method
    // ran. If the worker's implementation ever silently failed to set the flag,
    // this property would return false and the test would catch the regression.
    public bool WorkerReconnectRequested => _worker!._reconnectRequested;

    public async Task StartAsync()
    {
        _parentCts = new CancellationTokenSource();
        _host = new FakePipeHost();
        await _host.StartAsync(); // flips IsConnected to true
        _supervisor = new FakeSupervisor();
        _worker = new TransferWorker(
            _host,                              // IIpcPipeHost — Task 4b
            new NullTransferClient(),
            sessionId: "test_session",
            logTag: "test",
            parentToken: _parentCts.Token);
        _worker._supervisor = _supervisor;
        _worker.Start();
    }

    public void SignalExternalDetach() => _worker!.RequestReconnect();

    public async Task WaitForWorkerExitAsync(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        await _worker!.WaitForExitAsync(cts.Token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        try { _parentCts?.Cancel(); } catch { }
        try { _worker?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(1)); } catch { }
        try { _host?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(1)); } catch { }
        _parentCts?.Dispose();
    }
}

internal sealed class FakeSupervisor : IIpcSessionSupervisor
{
    public Exception? LastFault { get; private set; }
    public void SignalTransportFault(Exception ex) => LastFault = ex;
}

// Implements the full IIpcPipeHost interface extracted in Task 4b (including
// lifecycle: StartAsync, IsConnected, DisposeAsync). No reliance on the
// sealed concrete class. SentFrames is List<object> because outbound frame
// records don't share a base type — tests filter via .OfType<LogFrame>()
// etc. Inbound is unbounded and fed by tests via FeedInbound(json).
internal sealed class FakePipeHost : IIpcPipeHost
{
    private readonly System.Threading.Channels.Channel<System.Text.Json.JsonDocument> _inbound =
        System.Threading.Channels.Channel.CreateUnbounded<System.Text.Json.JsonDocument>();
    private readonly CancellationTokenSource _cts = new();
    private readonly System.Collections.Generic.List<object> _sentFrames = new();
    private readonly object _sentGate = new();
    private int _disposed;

    public System.Threading.Channels.ChannelReader<System.Text.Json.JsonDocument> Inbound => _inbound.Reader;
    public CancellationToken HostToken => _cts.Token;
    public bool IsConnected { get; private set; }

    /// <summary>Mimics the real host's handshake — flips IsConnected to true
    /// and returns. Tests that want to simulate a handshake failure can set
    /// <see cref="StartAsyncOverride"/>.</summary>
    public Func<Task>? StartAsyncOverride { get; set; }
    public Task StartAsync()
    {
        if (StartAsyncOverride is not null) return StartAsyncOverride();
        IsConnected = true;
        return Task.CompletedTask;
    }

    // Test-only seam — flips this fake into "outbound channel completed" mode.
    // When true, SendAsync returns false WITHOUT recording the frame, mimicking
    // the production behavior of IpcPipeHost.SendAsync after _outbound.Writer
    // has been TryComplete()'d (host disposing or torn down concurrently).
    // Send and SendBlocking still record frames so other tests that flip this
    // mid-run only affect the SendAsync code path (which is what reconnect
    // relies on after P1.2's await-before-commit reorder).
    public bool OutboundCompleted { get; set; }

    // Test-only seam for distinguishing advisory/best-effort Send calls from
    // required SendBlocking/SendAsync control frames. When enabled, Send
    // behaves like a full bounded queue and does not record the frame.
    public bool RejectNonBlockingSends { get; set; }

    public Func<object, IpcSendStatus>? SendBlockingStatusOverride { get; set; }

    public System.Collections.Generic.IReadOnlyList<object> SentFrames
    {
        get
        {
            lock (_sentGate) return _sentFrames.ToArray();
        }
    }

    public void ClearSentFrames()
    {
        lock (_sentGate) _sentFrames.Clear();
    }

    public async Task WaitForLogFrameAsync(string text, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (SentFrames.OfType<LogFrame>().Any(frame => frame.Text == text)) return;
            await Task.Delay(10);
        }

        var observed = SentFrames
            .OfType<LogFrame>()
            .Select(frame => frame.Text)
            .ToArray();
        throw new TimeoutException(
            $"Log frame '{text}' was not emitted within {timeout}. Observed: [{string.Join(" | ", observed)}]");
    }

    public async Task<T> WaitForSentFrameAsync<T>(
        Func<T, bool> predicate,
        TimeSpan timeout,
        string description)
        where T : class
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var match = SentFrames.OfType<T>().FirstOrDefault(predicate);
            if (match is not null) return match;
            await Task.Delay(10);
        }

        throw new TimeoutException(
            $"Sent frame '{description}' was not observed within {timeout}. " +
            $"Observed frame types: [{string.Join(" | ", SentFrames.Select(frame => frame.GetType().Name))}]");
    }

    public bool Send<T>(T frame) where T : class
    {
        if (RejectNonBlockingSends) return false;
        lock (_sentGate) _sentFrames.Add(frame);
        return true;
    }
    public bool SendBlocking<T>(T frame, CancellationToken ct) where T : class
        => SendBlockingWithStatus(frame, ct) == IpcSendStatus.Sent;

    public IpcSendStatus SendBlockingWithStatus<T>(T frame, CancellationToken ct) where T : class
    {
        var status = SendBlockingStatusOverride?.Invoke(frame) ?? IpcSendStatus.Sent;
        if (status == IpcSendStatus.Sent)
        {
            lock (_sentGate) _sentFrames.Add(frame);
        }
        return status;
    }
    public ValueTask<bool> SendAsync<T>(T frame, CancellationToken ct) where T : class
    {
        // Channel-completed simulation: do NOT record the frame and return false.
        // The reconnect path in IpcSession must dispose the candidate client and
        // throw — this lets the regression test verify both behaviors.
        if (OutboundCompleted) return ValueTask.FromResult(false);
        lock (_sentGate) _sentFrames.Add(frame);
        return ValueTask.FromResult(true);
    }

    public void FeedInbound(System.Text.Json.JsonDocument frame) => _inbound.Writer.TryWrite(frame);
    public void CompleteInbound() => _inbound.Writer.TryComplete();
    public void Cancel() { try { _cts.Cancel(); } catch { } }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        IsConnected = false;
        try { _cts.Cancel(); } catch { }
        _cts.Dispose();
        try { _inbound.Writer.TryComplete(); } catch { }
        return ValueTask.CompletedTask;
    }
}

internal sealed class NullTransferClient : ITransferClient
{
    public bool IsConnected => true;
    public void Connect() { }
    public void Disconnect() { }
    public System.Collections.Generic.IReadOnlyList<TransferFileInfo> ListDirectory(string path, CancellationToken ct)
        { ct.ThrowIfCancellationRequested(); return System.Array.Empty<TransferFileInfo>(); }
    public (long Size, DateTime LastWriteUtc)? GetFileInfo(string path, CancellationToken ct)
        { ct.ThrowIfCancellationRequested(); return null; }
    public void DownloadFile(string remotePath, System.IO.Stream stream, long resumeFrom, Action<long> onProgress, CancellationToken ct)
        { ct.WaitHandle.WaitOne(); ct.ThrowIfCancellationRequested(); }
    public void UploadFile(System.IO.Stream stream, string remotePath, bool canOverride, long resumeFrom, Action<long> onProgress, CancellationToken ct)
        { ct.WaitHandle.WaitOne(); ct.ThrowIfCancellationRequested(); }
    public void DeleteFile(string remotePath) { }
    public void DeleteDirectory(string remotePath) { }
    public void CreateDirectory(string remotePath) { }
    public void EnsureDirectory(string remotePath) { }
    public void Rename(string fromPath, string toPath) { }
    public void ChangePermissions(string remotePath, short octalMode) { }
    public void Dispose() { }
}
