using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

// Three scenario tests for the CCS transport-gating path added in Task 7.
// All use CcsReconnectTestHarness (a CCS-tag variant of ReconnectTestHarness)
// that sets the session tag to "ccs-sftp" so IsCcs == true.
public class CcsTransportGatedReconnectTests
{
    // Scenario 1: sustained outage — _transportAttached starts detached and is
    // NEVER set. Run 10 fake-clock minutes. The supervisor parks in
    // _transportAttached.WaitAsync and never fires a connect attempt.
    // Exactly ONE "Waiting for SSH tunnel..." log must appear; zero
    // "Reconnect failed — retrying" frames and zero ConnectAttempts
    // (beyond the initial StartAsync call which is attempt 0).
    [Fact(Timeout = 10_000)]
    public async Task SustainedOutage_EmitsOneWaitingNotice_NoAttemptSpam()
    {
        await using var harness = new CcsReconnectTestHarness();
        await harness.StartAsync();

        // Detach BEFORE triggering the fault so the CCS wait block fires on
        // attempt 0. Uses the test seam that bypasses the supervisor-wakeup
        // side-effect of SignalTransportDetached.
        harness.ResetTransportAttached();

        // Capture initial connect count (1 from StartAsync).
        int initialConnects = harness.ConnectAttempts;

        harness.TriggerFault(new Exception("test transport fault"));

        // The status frame is emitted immediately before the supervisor awaits
        // _transportAttached, so it is the exact proof that the outage gate is
        // active before fake time is advanced.
        await harness.WaitForLogFrameAsync(
            "Waiting for SSH tunnel...",
            TimeSpan.FromSeconds(5));

        // Advance 10 fake minutes — if gating is broken the loop would spin
        // through many attempts. With correct gating, the supervisor parks in
        // WaitAsync and no attempts fire.
        for (int i = 0; i < 12; i++)
        {
            harness.AdvanceClock(TimeSpan.FromSeconds(60));
            // Advance executes timer callbacks synchronously, but a regressed
            // reconnect may queue Task.Run work. Yield lets that work surface
            // before the negative assertions without guessing a wall duration.
            await Task.Yield();
        }

        // Zero additional connect attempts beyond the initial StartAsync call.
        Assert.Equal(initialConnects, harness.ConnectAttempts);

        // Exactly one "Waiting for SSH tunnel..." log frame.
        var waitFrames = harness.SentFrames
            .OfType<LogFrame>()
            .Where(f => f.Text == "Waiting for SSH tunnel...")
            .ToList();
        Assert.Single(waitFrames);

        // Zero "Reconnect failed — retrying" frames.
        var retryFrames = harness.SentFrames
            .OfType<LogFrame>()
            .Where(f => f.Text.StartsWith("Reconnect failed"))
            .ToList();
        Assert.Empty(retryFrames);
    }

    // Scenario 2: wake on attach — CCS session starts with transport detached,
    // AlwaysSucceeds client. Trigger fault. Advance 5s (the first backoff) so
    // the Task.WhenAny race's delay arm completes. Then signal transport attached.
    // Verify "Waiting for SSH tunnel..." AND "SSH tunnel restored - reconnecting"
    // appear in the log, and ConnectAttempts == 1 beyond the initial connect
    // (i.e. exactly one reconnect connect call).
    [Fact(Timeout = 10_000)]
    public async Task WakeOnAttach_EmitsRestoredFrame_FiresConnect()
    {
        await using var harness = new CcsReconnectTestHarness();
        await harness.StartAsync();

        harness.SetConnectBehavior(ConnectBehaviorValue.AlwaysSucceeds);
        int initialConnects = harness.ConnectAttempts;

        // Detach transport before triggering fault.
        harness.ResetTransportAttached();
        harness.TriggerFault(new Exception("test transport fault"));

        // Attempt 0 fires immediately, emits this status at the detached gate,
        // then parks. Observe that branch instead of sleeping for its continuation.
        await harness.WaitForLogFrameAsync(
            "Waiting for SSH tunnel...",
            TimeSpan.FromSeconds(5));

        // Signal transport attached — wakes the WaitAsync in the wait block
        // (attempt 0, no delay yet ran). This should trigger connect.
        harness.SignalTransportAttached();

        // Wait for the reconnect to complete (session_id should change).
        await harness.WaitForReconnectCompleteAsync(TimeSpan.FromSeconds(8));

        // Exactly one reconnect connect call beyond the initial.
        Assert.Equal(initialConnects + 1, harness.ConnectAttempts);

        var logTexts = harness.SentFrames
            .OfType<LogFrame>()
            .Select(f => f.Text)
            .ToList();

        // Must include both the waiting and restored notices.
        Assert.Contains("Waiting for SSH tunnel...", logTexts);
        Assert.Contains("SSH tunnel restored - reconnecting", logTexts);
    }

    // Scenario 3: mid-delay attach — CCS session starts detached, AlwaysSucceeds.
    // Trigger fault. Attempt 0 has no backoff delay (immediate-first policy),
    // so the supervisor immediately enters the post-backoff WaitAsync park at
    // the transport-gate block (IpcSession.cs:520-531). Signal transport
    // attached at t=2s of fake clock. The WaitAsync returns and connect fires
    // well before any backoff delay would have elapsed.
    //
    // This test exercises the post-backoff WaitAsync park path. The
    // Task.WhenAny race path (IpcSession.cs:490-498) is exercised by
    // MidBackoffAttach_CutsBackoffShort_ViaTaskWhenAny instead.
    [Fact(Timeout = 10_000)]
    public async Task MidDelayAttach_CutsDelayShort_FiresConnectImmediately()
    {
        await using var harness = new CcsReconnectTestHarness();
        await harness.StartAsync();

        harness.SetConnectBehavior(ConnectBehaviorValue.AlwaysSucceeds);
        int initialConnects = harness.ConnectAttempts;

        // Detach transport before fault.
        harness.ResetTransportAttached();
        harness.TriggerFault(new Exception("test transport fault"));

        await harness.WaitForLogFrameAsync(
            "Waiting for SSH tunnel...",
            TimeSpan.FromSeconds(5));

        // Advance only 2s — attempt 0 is already parked in WaitAsync (no delay
        // on attempt 0). The 2s advance doesn't satisfy any delay because the
        // supervisor is blocked in WaitAsync, not Task.Delay at this point.
        harness.AdvanceClock(TimeSpan.FromSeconds(2));

        // Record time before signalling attach.
        var before = DateTime.UtcNow;
        harness.SignalTransportAttached();

        // The connect should fire quickly (within 1s wall-clock) after attach.
        await harness.WaitForReconnectCompleteAsync(TimeSpan.FromSeconds(5));
        var elapsed = DateTime.UtcNow - before;

        // If gating is correct, connect fires in well under 1 second of wall time
        // after the attach signal — NOT after the full 5s delay elapses.
        Assert.True(elapsed < TimeSpan.FromSeconds(2),
            $"Expected reconnect within 2s of attach, took {elapsed.TotalSeconds:F2}s");

        // At least one reconnect connect occurred.
        Assert.True(harness.ConnectAttempts > initialConnects,
            $"Expected at least one reconnect connect, got {harness.ConnectAttempts}");
    }

    // Scenario 4: mid-backoff Task.WhenAny race — the ONLY test that exercises
    // IpcSession.cs:490-498 (the WhenAny branch in the pre-delay block).
    //
    // Setup: CCS session starts. Transport is detached before the fault.
    // FailsUntil(2): counter 1 (StartAsync, already succeeded); counter 2 =
    // first reconnect attempt (fails); counter 3 = second reconnect attempt
    // (succeeds).
    //
    // Step 1 — attempt 0 parks in the post-backoff WaitAsync (IpcSession.cs:527):
    //   transport is detached, attempt 0 has no pre-delay, so the supervisor
    //   enters the WaitAsync park immediately.
    //
    // Step 2 — Set remains sticky until attempt 0 demonstrably enters Connect:
    //   the test blocks Connect at a barrier, resets transport while that attempt
    //   cannot advance, then releases it to fail (counter=2). This avoids the
    //   lost-wake race of an immediate Signal+Reset around WaitAsync registration.
    //
    // Step 3 — attempt 1 enters the WhenAny race (IpcSession.cs:490-498):
    //   attempt > 0, isCcs, !_transportAttached.IsSet → TRUE. The observable
    //   fake clock confirms the 5s delay timer is registered before the test
    //   advances time or signals attach.
    //
    // Step 4 — advance clock 2s, then signal attach:
    //   delayTask has 3s fake-clock remaining. SignalTransportAttached() sets
    //   the event → attachTask resolves → WhenAny returns via attachTask.
    //   Post-backoff check (line 520): transport IS attached → skip park.
    //   Connect fires (counter=3, succeeds). Reconnect completes.
    //
    // The other three CCS tests all hit attempt 0 (no pre-delay), so they
    // reach the post-backoff WaitAsync park (line 527) rather than the
    // WhenAny block (line 498). This test is the only one that covers line 498.
    [Fact(Timeout = 10_000)]
    public async Task MidBackoffAttach_CutsBackoffShort_ViaTaskWhenAny()
    {
        await using var harness = new CcsReconnectTestHarness();
        await harness.StartAsync();

        // Counter == 1 after StartAsync (initial connect succeeded with default
        // AlwaysSucceeds behavior set before fault).
        int initialConnects = harness.ConnectAttempts;

        // FailsUntil(2): counter ≤ 2 → fail, counter > 2 → succeed.
        harness.SetConnectBehavior(ConnectBehaviorValue.FailsUntil(2));

        // Detach transport BEFORE triggering fault — ensures attempt 0 parks
        // in the post-backoff WaitAsync (line 527) rather than firing connect.
        harness.ResetTransportAttached();

        harness.TriggerFault(new Exception("test transport fault"));

        // Observe the attempt-0 gate before resolving it. This removes the
        // first scheduler guess; the later attempt-1 backoff race is kept
        // separate because it needs a different synchronization condition.
        await harness.WaitForLogFrameAsync(
            "Waiting for SSH tunnel...",
            TimeSpan.FromSeconds(5));

        var reconnectAttemptEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseReconnectAttempt = new ManualResetEventSlim();
        harness.BeforeConnectResult = attempt =>
        {
            if (attempt != initialConnects + 1) return;
            reconnectAttemptEntered.TrySetResult();
            if (!releaseReconnectAttempt.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Test did not release the first reconnect attempt.");
        };

        try
        {
            // Keep Set sticky until the supervisor has demonstrably passed its
            // WaitAsync and entered attempt 0's Connect. Only then reset, while
            // Connect is held at the test barrier, so attempt 1 must see detached.
            harness.SignalTransportAttached();
            await reconnectAttemptEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            harness.ResetTransportAttached();

            int timerRegistrations = harness.TimerRegistrations;
            releaseReconnectAttempt.Set(); // attempt 0 now fails (FailsUntil(2))

            // Task.Delay registers its fake timer before Task.WhenAny awaits it.
            // Once that registration is observed, signalling attach is safe even
            // if the attach WaitAsync has not yet captured the event: Set is sticky.
            await harness.WaitForTimerRegistrationAsync(
                timerRegistrations + 1,
                TimeSpan.FromSeconds(5));
            Assert.Equal(
                TimeSpan.FromSeconds(5),
                harness.GetTimerDueTime(timerRegistrations + 1));

            // Two seconds into the five-second fake backoff, attach wins the race.
            harness.AdvanceClock(TimeSpan.FromSeconds(2));
            Assert.Equal(initialConnects + 1, harness.ConnectAttempts);
            harness.SignalTransportAttached();

            // No further clock advance: success proves attach, not the remaining
            // three seconds of delay, released Task.WhenAny.
            await harness.WaitForReconnectCompleteAsync(TimeSpan.FromSeconds(8));
        }
        finally
        {
            releaseReconnectAttempt.Set();
        }

        // Two reconnect connect calls total: counter 2 (attempt 0, failed) and
        // counter 3 (attempt 1, succeeded).
        Assert.Equal(initialConnects + 2, harness.ConnectAttempts);
    }
}

// -----------------------------------------------------------------------
// CcsReconnectTestHarness — like ReconnectTestHarness but uses tag "ccs-sftp"
// so IsCcs == true. Adds transport-attach/detach control methods.
// Reuses FakePipeHost, MockTransferClient, SharedCounter, ConnectBehaviorValue
// from IpcSessionSupervisorDeadlockTests / IpcSessionReconnectTests (same namespace).
// -----------------------------------------------------------------------

internal sealed class CcsReconnectTestHarness : IAsyncDisposable
{
    private readonly ObservableFakeTimeProvider _clock = new();
    private IpcSession? _session;
    private ConnectBehaviorValue _behaviorValue = ConnectBehaviorValue.AlwaysSucceeds;
    private readonly SharedCounter _connectCounter = new();

    public string OriginalSessionId { get; private set; } = "";
    public FakePipeHost FakeHost { get; } = new();

    public string CurrentSessionId    => _session!.SessionId;
    public int ConnectAttempts        => _connectCounter.Current;
    public IReadOnlyList<object> SentFrames => FakeHost.SentFrames;
    public Action<int>? BeforeConnectResult { get; set; }
    public int TimerRegistrations => _clock.TimerRegistrations;

    public void SetConnectBehavior(ConnectBehaviorValue behavior) => _behaviorValue = behavior;

    public async Task StartAsync()
    {
        // Tag "ccs-sftp" makes IsCcs return true — this is the critical distinction
        // from ReconnectTestHarness (which uses tag "test" → non-CCS).
        _session = new IpcSession(
            deviceName: "ccs-device",
            sessionId: "ccs-sftp_20260424000000000",
            localDir: System.IO.Path.GetTempPath(),
            remoteDir: "/remote",
            logTag: "ccs-sftp",
            parentToken: CancellationToken.None,
            clock: _clock);

        // Inject fake pipe host.
        _session.PipeHostFactory = (_, _, _) => FakeHost;

        // Inject mock client factory.
        _session.ClientFactory = _ =>
            new MockTransferClient(_behaviorValue, _connectCounter, BeforeConnectResult);

        // Bypass fzconnector spawn.
        _session.SpawnFzConnectorOverride = _ => { };

        await _session.StartAsync(TransferProtocol.Sftp, "127.0.0.1", 22, "user", "pass");
        OriginalSessionId = _session.SessionId;
    }

    // Resets _transportAttached without triggering the supervisor-wakeup
    // side-effect of SignalTransportDetached. Uses the test seam added in Task 7.
    public void ResetTransportAttached() => _session!.ResetTransportAttachedForTest();

    // Signals transport attached — wakes any pending WaitAsync in the CCS gate.
    public void SignalTransportAttached() => _session!.SignalTransportAttached();

    // Captured at TriggerFault time so the wait detects the NEXT supervisor
    // commit. Pre-v6.7 the wait watched for SessionId mutation (captured
    // once at StartAsync); v6.7 preserves SessionId so we use this counter
    // baseline-on-fault pattern instead. Same shape as the matching field
    // in IpcSessionReconnectTests.ReconnectTestHarness.
    internal int _reconnectCountAtFault;

    public void TriggerFault(Exception ex)
    {
        // Mirror ReconnectTestHarness: cancel the worker drain loops first
        // (so WaitForExitAsync returns promptly), then signal the fault.
        _reconnectCountAtFault = Volatile.Read(ref _session!._reconnectCount);
        _session._worker?.RequestReconnect();
        _session.SignalTransportFault(ex);
    }

    // Advance the injected FakeTimeProvider — drives Task.Delay completions.
    public void AdvanceClock(TimeSpan span) => _clock.Advance(span);

    public async Task WaitForReconnectCompleteAsync(TimeSpan timeout)
    {
        // v6.7.0: SessionId is now preserved across SSH-transport reconnect;
        // watch _reconnectCount instead. Baseline captured at TriggerFault
        // time so a test that advances the fake clock through backoff stages
        // before awaiting still sees a strict delta. See the matching
        // comment in IpcSessionReconnectTests.cs::WaitForReconnectCompleteAsync.
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (Volatile.Read(ref _session!._reconnectCount) > _reconnectCountAtFault) return;
            await Task.Delay(10);
        }
        throw new TimeoutException(
            $"Reconnect did not complete within {timeout}. Baseline={_reconnectCountAtFault}, current={Volatile.Read(ref _session!._reconnectCount)}.");
    }

    public Task WaitForLogFrameAsync(string text, TimeSpan timeout) =>
        FakeHost.WaitForLogFrameAsync(text, timeout);

    public Task WaitForTimerRegistrationAsync(int expectedCount, TimeSpan timeout) =>
        _clock.WaitForTimerRegistrationAsync(expectedCount, timeout);

    public TimeSpan GetTimerDueTime(int registrationNumber) =>
        _clock.GetTimerDueTime(registrationNumber);

    public async ValueTask DisposeAsync()
    {
        if (_session is not null)
        {
            try { await _session.DisposeAsync(); } catch { }
        }
        FakeHost.DisposeAsync().AsTask().Wait(100);
    }
}
