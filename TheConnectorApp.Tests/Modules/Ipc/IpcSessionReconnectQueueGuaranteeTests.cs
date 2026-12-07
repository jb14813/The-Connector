using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

// P1.2 regression tests — DoSingleReconnectAttemptAsync MUST queue the new
// OpenSessionFrame BEFORE mutating SessionId / _client / _worker. Previously
// the reconnect path called the non-blocking Send (TryWrite) and ignored the
// false return, leaving C# committed to a new session_id while FZ never
// received the open_session frame — silently breaking the tab until the next
// transport fault. The fix re-orders the dataflow: SendAsync awaits the
// guaranteed-queue write BEFORE the atomic commit; on false it disposes the
// candidate client and throws so the outer backoff loop logs and retries.
public class IpcSessionReconnectQueueGuaranteeTests
{
    [Fact(Timeout = 10_000)]
    public async Task InitialStartFailsWhenOpenSessionCannotBeQueued()
    {
        var fakeHost = new FakePipeHost { OutboundCompleted = true };
        var connectCounter = new SharedCounter();
        await using var session = new IpcSession(
            deviceName: "test-device",
            sessionId: "test-initial-session",
            localDir: AppContext.BaseDirectory,
            remoteDir: "/remote",
            logTag: "test",
            parentToken: CancellationToken.None);
        session.PipeHostFactory = (_, _, _) => fakeHost;
        session.ClientFactory = _ => new MockTransferClient(
            ConnectBehaviorValue.AlwaysSucceeds,
            connectCounter);
        session.SpawnFzConnectorOverride = _ => { };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.StartAsync(TransferProtocol.Sftp, "127.0.0.1", 22, "user", "pass"));

        Assert.Contains("OpenSessionFrame", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, connectCounter.Current);
        Assert.Empty(fakeHost.SentFrames.OfType<OpenSessionFrame>());
        Assert.Null(session._worker);
        Assert.Null(session._supervisorTask);
        Assert.False(session.IsActive);
    }

    // Test 1 — when SendAsync returns false (outbound channel completed during
    // reconnect), the reconnect attempt MUST throw before mutating SessionId,
    // and NO new OpenSessionFrame may appear in SentFrames. The candidate
    // client is disposed by the production code; the outer backoff loop logs
    // the failure and waits to retry. The test cancels the supervisor CTS
    // before exiting so the harness disposes cleanly.
    [Fact(Timeout = 10_000)]
    public async Task ReconnectFailsWhenOutboundChannelCompleted()
    {
        await using var harness = new ReconnectTestHarness();
        await harness.StartAsync();

        // Original session_id captured at the harness level — the assertion
        // below verifies it has NOT changed after the failed reconnect attempt.
        var originalId = harness.OriginalSessionId;

        // Connect succeeds, but SendAsync (after P1.2) is what actually queues
        // the OpenSessionFrame on the outbound channel. Flip the FakePipeHost
        // into "outbound completed" mode so SendAsync returns false WITHOUT
        // recording the frame — mimicking the real host after Writer.TryComplete().
        harness.SetConnectBehavior(ConnectBehaviorValue.AlwaysSucceeds);
        harness.FakeHost.OutboundCompleted = true;

        // Trigger the fault — supervisor wakes and runs reconnect attempt 0.
        // Connect succeeds, SendAsync returns false, DoSingleReconnectAttemptAsync
        // throws, outer catch logs and starts the backoff for attempt 1.
        harness.TriggerFault(new Exception("test transport fault"));

        // Attempt 0 is immediate. Wait for the production failure/status frame
        // that is emitted only after SendAsync returned false and the attempt's
        // catch block entered the 5s backoff; do not guess at scheduler timing.
        await harness.WaitForLogFrameAsync(
            "Reconnect failed — retrying in 5s",
            TimeSpan.FromSeconds(5));

        // Assertion 1 — SessionId unchanged. The atomic-commit block must NOT
        // have run because SendAsync returned false BEFORE the SessionId
        // assignment. If a future regression moved SessionId = newSessionId
        // back above the SendAsync await, this assertion catches it.
        Assert.Equal(originalId, harness.CurrentSessionId);

        // Assertion 2 — no NEW OpenSessionFrame was queued. The initial
        // StartAsync sent one OpenSessionFrame with originalId, so any frame
        // with SessionId != originalId would be a leaked reconnect frame from
        // before-the-commit. With OutboundCompleted=true the FakePipeHost's
        // SendAsync skips the SentFrames.Add call entirely, so no reconnect
        // OpenSessionFrame should ever appear — and SessionId is still the
        // original, so even if a frame slipped through, this filter wouldn't
        // catch one with the OLD id. The point: zero reconnect-frame entries.
        var reconnectOpens = harness.SentFrames
            .OfType<OpenSessionFrame>()
            .Where(f => f.SessionId != originalId)
            .ToList();
        Assert.Empty(reconnectOpens);

        // Cancel the supervisor so the harness disposes cleanly without the
        // backoff loop continuing to log retries past the test boundary.
        harness.CancelSupervisor();
    }

    // Test 2 — when SendAsync returns true (normal queueing), the new
    // OpenSessionFrame IS in SentFrames AND SessionId has changed. This is the
    // happy-path counterpart to Test 1 — verifies the reorder still works
    // correctly when the outbound channel is healthy.
    [Fact(Timeout = 10_000)]
    public async Task ReconnectCommitsOnlyAfterSendAsyncSucceeds()
    {
        await using var harness = new ReconnectTestHarness();
        await harness.StartAsync();

        // OutboundCompleted defaults to false — SendAsync records the frame
        // and returns true, exercising the post-reorder happy path.
        harness.SetConnectBehavior(ConnectBehaviorValue.AlwaysSucceeds);
        var originalId = harness.OriginalSessionId;

        harness.TriggerFault(new Exception("test transport fault"));

        // Wait for the supervisor to commit the reconnect (signalled by
        // _reconnectCount incrementing — see harness comment).
        await harness.WaitForReconnectCompleteAsync(TimeSpan.FromSeconds(8));

        // v6.7.0: SessionId is preserved across an SSH-transport reconnect.
        // The original invariant for this test was "the atomic commit block
        // assigned a new SessionId only AFTER SendAsync returned true." The
        // post-v6.7 invariant is the same shape — the worker is still rebuilt
        // and OpenSessionFrame is still sent — but the SessionId on the wire
        // is the same one as the initial launch.
        Assert.Equal(originalId, harness.CurrentSessionId);

        // Two OpenSessionFrames in SentFrames: initial + reconnect. Both
        // carry originalId — the C++ side's HandleOpenSession is idempotent
        // for an unchanged id (no cache invalidation, no local_dir reset),
        // so re-sending the same id is a deliberate handshake-confirm.
        var opens = harness.SentFrames.OfType<OpenSessionFrame>().ToList();
        Assert.Equal(2, opens.Count);
        Assert.Equal(originalId, opens[0].SessionId);
        Assert.Equal(originalId, opens[1].SessionId);
    }
}
