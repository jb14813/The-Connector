using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

// P1.1 (v6.5.0): inbound frames must be filtered by session_id before dispatch.
//
// After a supervisor-driven reconnect, the new TransferWorker reads the same
// IpcPipeHost.Inbound channel as the disposed old worker. Frames queued before
// the swap (transfer_done, list_result, file_exists_reply, etc.) can still be
// sitting in the channel; without a filter they would dispatch against the
// fresh _sessionId's handlers and corrupt the new session's pending state
// (completing wrong TCS values, double-incrementing progress for the wrong
// file, etc.).
//
// These tests use a minimal harness — a real TransferWorker driven by a
// FakePipeHost (defined in IpcSessionSupervisorDeadlockTests.cs) and a
// NullTransferClient. We assert dispatch via the worker's internal
// _dispatchedFrameCount seam (incremented at every IpcInboundReader.Dispatch
// call site), which is the simplest deterministic observable for this
// scenario.
public class TransferWorkerSessionScopingTests
{
    [Fact]
    public void FormatReceivedFrameLog_WithoutPayload_OmitsRawJson()
    {
        using var doc = JsonDocument.Parse("""{"msg":"list","path":"/secret/device/logs"}""");

        var message = TransferWorker.FormatReceivedFrameLog("list", doc, includePayload: false);

        Assert.Equal("router: received frame msg='list'", message);
        Assert.DoesNotContain("raw=", message);
        Assert.DoesNotContain("/secret/device/logs", message);
    }

    [Fact]
    public void FormatReceivedFrameLog_WithPayload_IncludesRawJsonPreview()
    {
        using var doc = JsonDocument.Parse("""{"msg":"list","path":"/device/logs"}""");

        var message = TransferWorker.FormatReceivedFrameLog("list", doc, includePayload: true);

        Assert.Contains("raw=", message);
        Assert.Contains("/device/logs", message);
    }

    // Worker A reads frames carrying session_id="session-B"; the router must
    // drop them before dispatch. After feeding the stale frame we feed a
    // matching frame to confirm the loop is still running and the worker
    // recovers — the drop must not crash the loop.
    [Fact(Timeout = 5000)]
    public async Task RouterDropsFrameWithMismatchedSessionId()
    {
        // Arrange — worker bound to session-A.
        await using var harness = new SessionScopingHarness("session-A");
        await harness.StartAsync();

        // Feed a stale OOB frame, followed by a valid matching list operation.
        // The ListResult is a positive FIFO barrier: it cannot be emitted until
        // the router has consumed the earlier stale frame and the control loop
        // has dispatched the matching list frame.
        harness.FeedFrame(BuildFrame("session_ack", sessionId: "session-B"));
        harness.FeedFrame(BuildListFrame(sessionId: "session-A", id: 42));
        await harness.WaitForListResultAsync(id: 42, TimeSpan.FromSeconds(1));

        // Exactly the matching list frame reached dispatch. A regressed stale
        // dispatch would make this 2 after the FIFO barrier completes.
        Assert.Equal(1, harness.DispatchedFrameCount);
    }

    // Worker A reads a frame matching session-A — must dispatch through to
    // the visitor handler (counter ticks).
    [Fact(Timeout = 5000)]
    public async Task RouterDispatchesFrameWithMatchingSessionId()
    {
        // Arrange — worker bound to session-A.
        await using var harness = new SessionScopingHarness("session-A");
        await harness.StartAsync();

        // Act — feed a session_ack carrying session-A. session_ack is OOB so
        // dispatch happens directly on the router thread (no channel hop).
        harness.FeedFrame(BuildFrame("session_ack", sessionId: "session-A"));

        // Assert — dispatch ran.
        await harness.WaitForDispatchAsync(expected: 1, TimeSpan.FromSeconds(1));
        Assert.Equal(1, harness.DispatchedFrameCount);
    }

    // 2026-04-26 regression: empty-string session_id MUST pass through. The
    // fzconnector C++ side serializes some op frames (notably `upload`) with
    // `"session_id": ""`. Treating empty as "explicitly mismatched" silently
    // dropped every upload, surfacing as "stuck at starting upload" in the FZ
    // window. The router is per-pipe and only one worker owns a pipe at a time,
    // so a frame with no specified session_id can only belong to the current
    // worker — empty must dispatch, not drop.
    [Fact(Timeout = 5000)]
    public async Task RouterDispatchesFrameWithEmptySessionId()
    {
        // Arrange — worker bound to session-A.
        await using var harness = new SessionScopingHarness("session-A");
        await harness.StartAsync();

        // Act — feed a session_ack carrying empty session_id (mimics what
        // fzconnector sends for `upload` per the v6.6.0 prod log line at
        // 2026-04-26 11:41:47.798).
        harness.FeedFrame(BuildFrame("session_ack", sessionId: ""));

        // Assert — dispatch ran (empty != stale).
        await harness.WaitForDispatchAsync(expected: 1, TimeSpan.FromSeconds(1));
        Assert.Equal(1, harness.DispatchedFrameCount);
    }

    // Cross-reconnect scenario: build worker A, dispose it, then build worker
    // B against the SAME FakePipeHost. A stale frame for session-A queued
    // before the swap must NOT dispatch against worker B (which holds
    // session-B). This is the original bug from the swarm review.
    [Fact(Timeout = 5000)]
    public async Task RouterDropsStaleFrame_AcrossReconnectSimulation()
    {
        // Phase 1 — worker A bound to session-A processes a matching frame.
        await using var host = new FakePipeHost();
        await host.StartAsync();
        using var parentCts = new CancellationTokenSource();
        await using var workerA = new TransferWorker(
            host, new NullTransferClient(),
            sessionId: "session-A", logTag: "test-A",
            parentToken: parentCts.Token);
        workerA.Start();
        host.FeedInbound(BuildFrame("session_ack", sessionId: "session-A"));
        await WaitForCounterAsync(() => workerA._dispatchedFrameCount, expected: 1, TimeSpan.FromSeconds(1));
        Assert.Equal(1, workerA._dispatchedFrameCount);

        // Phase 2 — "reconnect": dispose worker A. Its router task exits on
        // _workerCts cancel; any frames already in the channel are NOT drained
        // by worker A's exit logic.
        await workerA.DisposeAsync();

        // Phase 3 — feed a STALE frame for session-A into the same host. This
        // simulates a frame that was queued by the C++ side before the
        // reconnect swap completed.
        host.FeedInbound(BuildFrame("session_ack", sessionId: "session-A"));

        // Phase 4 — start worker B bound to session-B reading the SAME host.
        await using var workerB = new TransferWorker(
            host, new NullTransferClient(),
            sessionId: "session-B", logTag: "test-B",
            parentToken: parentCts.Token);
        workerB.Start();

        // A matching list operation behind the stale frame is the FIFO barrier.
        // Its reply proves worker B consumed the stale frame and stayed alive.
        host.FeedInbound(BuildListFrame(sessionId: "session-B", id: 73));
        await host.WaitForSentFrameAsync<ListResultFrame>(
            frame => frame.Id == 73,
            TimeSpan.FromSeconds(1),
            "list_result id=73");

        // Only the matching list frame dispatched. If session-A leaked through,
        // the count would be 2 by the time list_result id=73 was emitted.
        Assert.Equal(1, workerB._dispatchedFrameCount);
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    // Build a minimal JSON frame with msg + session_id (+ optional id). The
    // filter inspects only "session_id"; other fields are present so the
    // dispatch path (if reached) can deserialize without throwing.
    private static JsonDocument BuildFrame(string msg, string sessionId, int id = 0)
    {
        var json = id == 0
            ? $"{{\"msg\":\"{msg}\",\"session_id\":\"{sessionId}\"}}"
            : $"{{\"msg\":\"{msg}\",\"id\":{id},\"session_id\":\"{sessionId}\"}}";
        return JsonDocument.Parse(json);
    }

    private static JsonDocument BuildListFrame(string sessionId, int id) =>
        JsonDocument.Parse(
            $"{{\"msg\":\"list\",\"id\":{id},\"path\":\"/\",\"session_id\":\"{sessionId}\"}}");

    // Polls a counter delegate until it reaches the expected value, with a
    // hard timeout. Used in lieu of a deterministic event because the router
    // runs on the thread pool and we need to give it scheduling time.
    private static async Task WaitForCounterAsync(Func<int> getter, int expected, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (getter() < expected && DateTime.UtcNow < deadline)
            await Task.Delay(10);
    }
}

// Per-test harness mirroring SupervisorTestHarness's lifecycle but parameterized
// on session_id so tests can build worker A vs worker B against distinct ids.
internal sealed class SessionScopingHarness : IAsyncDisposable
{
    private readonly string _sessionId;
    private readonly FakePipeHost _host = new();
    private readonly CancellationTokenSource _parentCts = new();
    private TransferWorker? _worker;

    public SessionScopingHarness(string sessionId) => _sessionId = sessionId;

    public int DispatchedFrameCount => _worker!._dispatchedFrameCount;

    public async Task StartAsync()
    {
        await _host.StartAsync();
        _worker = new TransferWorker(
            _host, new NullTransferClient(),
            sessionId: _sessionId, logTag: "test",
            parentToken: _parentCts.Token);
        _worker.Start();
    }

    public void FeedFrame(JsonDocument doc) => _host.FeedInbound(doc);

    public Task<ListResultFrame> WaitForListResultAsync(int id, TimeSpan timeout) =>
        _host.WaitForSentFrameAsync<ListResultFrame>(
            frame => frame.Id == id,
            timeout,
            $"list_result id={id}");

    // Polls the worker's internal counter until it hits the expected value or
    // the timeout fires. Mirrors the helper in the test file but operates on
    // the harness-owned worker.
    public async Task WaitForDispatchAsync(int expected, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (_worker!._dispatchedFrameCount < expected && DateTime.UtcNow < deadline)
            await Task.Delay(10);
    }

    public async ValueTask DisposeAsync()
    {
        try { _parentCts.Cancel(); } catch { }
        if (_worker is not null)
        {
            try { await _worker.DisposeAsync(); } catch { }
        }
        try { await _host.DisposeAsync(); } catch { }
        _parentCts.Dispose();
    }
}
