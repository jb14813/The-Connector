using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

// Task 9 of v6.5.0 session-survival plan. IpcFtpHost.NotifyTransport*() must
// fan out to every session in _sessions, but only CCS sessions should ACT on
// the signal (Main sessions early-return inside IpcSession.SignalTransport*).
//
// Observability strategy: rather than instrumenting IpcSession with "was-called"
// booleans (test-pollution on production code), we observe the behavioral side
// effects of the signal:
//   - SignalTransportDetached on a CCS session sets _transportFault (false → true).
//   - SignalTransportAttached on a CCS session sets _transportAttached (false → true).
// Both signals early-return on Main sessions (IsCcs == false), so the events
// stay in their pre-fan-out state. This is the same observability pattern used
// by CcsTransportGatedReconnectTests.
//
// _transportAttached starts in IsSet==true (its constructor's initialState),
// which makes the post-Attached observation a no-op. The CreateInHost helper
// calls ResetTransportAttachedForTest() so it starts false; only an effective
// SignalTransportAttached flips it back to true.
public class IpcFtpHostTransportSignalTests
{
    [Fact]
    public async Task NotifyTransportDetached_ActsOnCcsSessionsOnly()
    {
        // Host is IAsyncDisposable; await using guarantees session disposal even
        // on assertion failure. Sessions never call StartAsync so DisposeAsync
        // walks the null-guarded path (no worker, no host, no FZ process).
        await using var host = new IpcFtpHost();

        // Three sessions with three different log tags. IsCcs derives from
        // _logTag.StartsWith("ccs-") — "main" → false, "ccs-sftp"/"ccs-ftp" → true.
        var mainSession    = TestSessionFactory.CreateInHost(host, "main");
        var ccsSftpSession = TestSessionFactory.CreateInHost(host, "ccs-sftp");
        var ccsFtpSession  = TestSessionFactory.CreateInHost(host, "ccs-ftp");

        // Fan-out is synchronous (no await) — the production method just iterates
        // and calls each SignalTransportDetached. By the time NotifyTransportDetached
        // returns, every session's signal handler has run to completion.
        host.NotifyTransportDetached();

        // Main session: SignalTransportDetached early-returned on !IsCcs, so
        // _transportFault never got Set(). Still in initial false state.
        Assert.False(mainSession.SignalTransportDetachedActed);
        // CCS sessions: SignalTransportDetached ran past the IsCcs guard and
        // called _transportFault.Set(). IsSet flipped false → true.
        Assert.True(ccsSftpSession.SignalTransportDetachedActed);
        Assert.True(ccsFtpSession.SignalTransportDetachedActed);

        // Suppress xUnit "async with no await" warning for tests that don't await.
        await Task.CompletedTask;
    }

    [Fact]
    public async Task NotifyTransportAttached_ActsOnCcsSessionsOnly()
    {
        await using var host = new IpcFtpHost();

        // For the Attached observation, _transportAttached must start false so we
        // can detect a flip to true. The factory calls ResetTransportAttachedForTest
        // when resetTransportAttached: true is passed.
        var mainSession    = TestSessionFactory.CreateInHost(host, "main",        resetTransportAttached: true);
        var ccsSftpSession = TestSessionFactory.CreateInHost(host, "ccs-sftp",    resetTransportAttached: true);

        host.NotifyTransportAttached();

        // Main session's SignalTransportAttached early-returned (!IsCcs); the reset
        // we did above leaves _transportAttached at IsSet==false.
        Assert.False(mainSession.SignalTransportAttachedActed);
        // CCS session's SignalTransportAttached ran past the IsCcs guard and
        // called _transportAttached.Set(). IsSet flipped false → true.
        Assert.True(ccsSftpSession.SignalTransportAttachedActed);

        await Task.CompletedTask;
    }

    // v6.5.0 P2 batch 3 — gap from swarm review. The two tests above use
    // freshly-constructed IpcSessions that never ran StartAsync; the fan-out
    // only flips event flags (_transportFault.Set / _transportAttached.Reset)
    // without exercising any live worker, supervisor, or pipe handshake. In
    // production the fan-out target is a session with a running TransferWorker
    // and an active _supervisorTask watching _transportFault — so a regression
    // in the chain (host fan-out → SignalTransportDetached → worker
    // RequestReconnect + _transportFault.Set → supervisor wakes → reconnect
    // commits) would not be caught by the dead-session unit tests.
    //
    // This test stands up a real started session via ReconnectTestHarness
    // (pipe handshake completed, worker running, supervisor parked on
    // _transportFault.WaitAsync), inserts it into a real IpcFtpHost, then
    // calls host.NotifyTransportDetached(). The end-to-end production chain
    // must drive a reconnect attempt that commits a fresh SessionId — proving
    // the fan-out's signal actually reaches the supervisor of a live session,
    // not just the inert event flags of a dead one.
    [Fact(Timeout = 10_000)]
    public async Task LiveCcsSession_NotifyTransportDetached_TriggersWorkerReconnect()
    {
        // Build a live CCS session via the existing reconnect harness — this
        // gives us a started session with pipe handshake done, worker running,
        // and supervisor parked on _transportFault.WaitAsync. sessionTag
        // "ccs-sftp" makes IsCcs == true so SignalTransportDetached's IsCcs
        // guard passes.
        await using var harness = new ReconnectTestHarness(
            protocol:   TransferProtocol.Sftp,
            sessionTag: "ccs-sftp");
        await harness.StartAsync();

        // Sanity — the harness's StartAsync wires up the pipe handshake and
        // starts the worker; IsActive is the public "Start has succeeded and
        // worker is running" predicate that gates this whole test.
        Assert.True(harness.Session.IsActive,
            "Harness session must be active (worker running) before triggering live fan-out.");

        // Real IpcFtpHost — NotifyTransportDetached's fan-out will iterate
        // _sessions and call SignalTransportDetached on this entry. The host's
        // gate semantics (snapshot-and-release) match production exactly.
        await using var host = new IpcFtpHost();

        // Insert via the same internal seam the dead-session tests use. Tag
        // matches the session's _logTag so a future fan-out implementation
        // that filters by tag still sees this entry.
        host.TryInsertSessionForTest("ccs-sftp", harness.Session);

        // Reconnect attempt should succeed — we want the SessionId to commit
        // and change from the original. Default behavior was AlwaysSucceeds,
        // make it explicit so the intent is clear.
        harness.SetConnectBehavior(ConnectBehaviorValue.AlwaysSucceeds);
        var originalSessionId = harness.OriginalSessionId;

        // Production fan-out — host.NotifyTransportDetached calls
        // session.SignalTransportDetached which:
        //   (a) resets _transportAttached (so the supervisor will park in the
        //       CCS WaitAsync gate at line 612 of IpcSession.cs)
        //   (b) calls _worker.RequestReconnect (cancels worker drain loops,
        //       sets _reconnectRequested)
        //   (c) sets _transportFault (wakes the supervisor's outer WaitAsync)
        host.NotifyTransportDetached();

        // The CCS gate parks attempt 0 in WaitAsync because (a) above
        // detached transport. We must signal attach so reconnect can proceed
        // past line 619 — this also exercises the OTHER half of the fan-out
        // (NotifyTransportAttached), so the test covers the full
        // detach→attach→reconnect chain that production sees during a tunnel
        // bounce.
        //
        // Wait for the supervisor's own gate-entry status frame rather than
        // guessing how long its continuation needs to run. This proves the
        // live session consumed the detach and actually parked for transport.
        await harness.WaitForLogFrameAsync(
            "Waiting for SSH tunnel...",
            TimeSpan.FromSeconds(5));
        host.NotifyTransportAttached();

        // Wait for the reconnect commit. Pre-v6.7 this watched SessionId
        // mutation; v6.7 preserves SessionId so the harness watches the
        // _reconnectCount delta against the baseline captured at TriggerFault
        // (here, the live-session detach-signal stands in for TriggerFault).
        // 5s wall-clock bound; in practice the commit happens within tens of
        // ms because there are no fake-clock delays to advance through
        // (attempt 0 has no pre-delay; the WaitAsync park resolves on the
        // attach signal we already fired).
        await harness.WaitForReconnectCompleteAsync(TimeSpan.FromSeconds(5));

        // The chain end-to-end:
        //   host.NotifyTransportDetached
        //     → session.SignalTransportDetached (IsCcs guard passed)
        //       → _worker.RequestReconnect + _transportFault.Set
        //         → supervisor wakes from _transportFault.WaitAsync
        //           → ReconnectAsync → ReconnectWithBackoffAsync
        //             → CCS gate: _transportAttached parked until
        //               NotifyTransportAttached signalled
        //             → DoSingleReconnectAttemptAsync commits new client + worker
        //
        // v6.7.0 invariant: SessionId is PRESERVED across an SSH-transport
        // reconnect (FZ-side HandleOpenSession idempotent for unchanged id).
        // The harness's WaitForReconnectCompleteAsync above already proved
        // the chain ran end-to-end by waiting for _reconnectCount to bump —
        // so this is the complementary load-bearing check: the supervisor
        // ran a reconnect, and the SessionId stayed the same. A regression
        // either fails the wait above (chain didn't run) or fails this
        // assertion (chain ran but SessionId mutated — re-introducing the
        // pre-v6.7 bugs of router-filter dropped auto-retries and
        // local_dir resets).
        Assert.Equal(originalSessionId, harness.CurrentSessionId);
    }
}

/// <summary>
/// Wraps an <see cref="IpcSession"/> so the test can name the behavioral
/// observations (Acted, not Called — we're observing whether the session
/// took action on the signal, not whether the method was syntactically invoked).
/// </summary>
internal sealed class TestSession
{
    private readonly IpcSession _session;
    public TestSession(IpcSession session) { _session = session; }

    // Observable side effect of a successful SignalTransportDetached:
    // _transportFault.Set() flips IsSet false → true.
    public bool SignalTransportDetachedActed => _session._transportFault.IsSet;

    // Observable side effect of a successful SignalTransportAttached:
    // _transportAttached.Set() flips IsSet false → true. Requires the factory
    // to have called ResetTransportAttachedForTest, since the constructor sets
    // _transportAttached's initial state to true.
    public bool SignalTransportAttachedActed => _session._transportAttached.IsSet;
}

/// <summary>
/// Builds an <see cref="IpcSession"/> with the requested log tag and inserts it
/// into the host's <c>_sessions</c> dict via the test seam
/// <c>TryInsertSessionForTest</c>. Sessions are NEVER started — DisposeAsync's
/// null-guards make this safe; <c>await using</c> on the host walks them all.
/// </summary>
internal static class TestSessionFactory
{
    public static TestSession CreateInHost(
        IpcFtpHost host,
        string tag,
        bool resetTransportAttached = false)
    {
        // CTS for parentToken — never cancelled in the test, just satisfies the
        // ctor signature. No need to dispose: IpcSession's parent token is held
        // by reference but never observed beyond StartAsync (which we don't call).
        var session = new IpcSession(
            deviceName:  "test",
            sessionId:   $"{tag}_test",
            localDir:    System.IO.Path.GetTempPath(),
            remoteDir:   "/",
            logTag:      tag,
            parentToken: CancellationToken.None);

        // Caller sets this for the Attached test to put _transportAttached in a
        // known-false state; the Detached test leaves it true (default).
        if (resetTransportAttached) session.ResetTransportAttachedForTest();

        // Production seam — host.TryInsertSessionForTest is the public-internal
        // way to populate _sessions without going through LaunchMainAsync /
        // LaunchCcsAsync (both of which would spawn fzconnector.exe).
        host.TryInsertSessionForTest(tag, session);

        return new TestSession(session);
    }
}
