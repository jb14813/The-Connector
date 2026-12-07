using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using TheConnectorApp;
using TheConnectorApp.Modules;
using Xunit;

namespace TheConnectorApp.Tests.Modules;

// Verifies the v6.5.0 SshModule.RecoveryHeartbeat event added in Task 12.
// The heartbeat is the only periodic signal the now-indefinite recovery loop
// emits — Task 11 stripped per-attempt RecoveryProgress strings, so a future UI
// consumer (e.g. "Reconnecting for 2 min" tooltip) needs this elapsed-time tick
// to render anything at all. These tests pin the three contract guarantees:
//   1. one tick fires immediately on Start (so a recovery cycle that's cancelled
//      within milliseconds still emits at least one event),
//   2. subsequent ticks fire on a 30s cadence,
//   3. Stop kills future ticks — no leaks past the loop's finally.
//
// All three tests drive the fake clock directly without entering the recovery
// loop. The Start/Stop For-test wrappers expose the private heartbeat helpers
// so we don't have to spin up a real RunAutoRecoveryAsync to exercise them.
public class SshRecoveryHeartbeatTests
{
    [Fact(Timeout = 10_000)]
    public async Task RecoveryEnded_QueuedBeforeDispose_IsSuppressedAtUiDispatch()
    {
        var clock = new FakeTimeProvider();
        var syncContext = new QueuedSynchronizationContext();
        using var scope = SshModuleTestFactory.Create(
            clock: clock,
            pingSucceeds: false,
            syncContext: syncContext);
        var module = scope.Module;
        var recoveryEndedCalls = 0;
        module.RecoveryEnded += () => recoveryEndedCalls++;

        using var cts = new CancellationTokenSource();
        var recoveryTask = module.RunAutoRecoveryAsyncForTest("192.0.2.1", cts.Token);
        var pendingBeforeCancel = syncContext.PendingCount;

        try
        {
            cts.Cancel();
            await recoveryTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(pendingBeforeCancel + 1, syncContext.PendingCount);

            module.Dispose();
            syncContext.Drain();

            Assert.Equal(0, recoveryEndedCalls);
        }
        finally
        {
            cts.Cancel();
            try { await recoveryTask.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { /* Preserve the primary test failure. */ }
        }
    }

    [Fact]
    public void Heartbeat_FiresImmediately_OnStart()
    {
        // FakeTimeProvider is the Microsoft.Extensions.TimeProvider.Testing
        // implementation; dueTime=Zero callbacks drain on the first Advance.
        var clock = new FakeTimeProvider();
        using var scope = SshModuleTestFactory.Create(clock: clock);
        var module = scope.Module;
        var ticks = new List<TimeSpan>();
        // Subscribe BEFORE Start so the first Advance cannot outrun the observer.
        module.RecoveryHeartbeat += elapsed => ticks.Add(elapsed);

        module.StartRecoveryHeartbeatForTest();
        // FakeTimeProvider.CreateTimer (Microsoft.Extensions.TimeProvider.Testing
        // 9.0.0) does NOT auto-fire dueTime=Zero callbacks until Advance is
        // called. Drain the immediate tick by advancing zero — semantically a
        // no-op for the wall clock but enough to flush the timer queue.
        clock.Advance(TimeSpan.Zero);

        Assert.Single(ticks);
        // Elapsed should be ~zero — we haven't advanced the clock yet, so the
        // tick observes (now - startedAt) ≈ 0. Allow <1s slack for any
        // FakeTimeProvider quirks where the immediate fire might happen at a
        // tick boundary marginally after capture.
        Assert.True(ticks[0].TotalSeconds < 1);
    }

    [Fact]
    public void Heartbeat_FiresAt30SecondCadence()
    {
        var clock = new FakeTimeProvider();
        using var scope = SshModuleTestFactory.Create(clock: clock);
        var module = scope.Module;
        var ticks = new List<TimeSpan>();
        module.RecoveryHeartbeat += elapsed => ticks.Add(elapsed);

        module.StartRecoveryHeartbeatForTest();
        clock.Advance(TimeSpan.Zero); // drain the immediate tick (see test 1 comment)

        // Each 30s advance synchronously fires one periodic callback.
        clock.Advance(TimeSpan.FromSeconds(30));

        clock.Advance(TimeSpan.FromSeconds(30));

        // 1 immediate + 2 periodic = 3 total ticks observed.
        Assert.Equal(3, ticks.Count);
    }

    [Fact]
    public void Heartbeat_StopsOnStop()
    {
        var clock = new FakeTimeProvider();
        using var scope = SshModuleTestFactory.Create(clock: clock);
        var module = scope.Module;
        var ticks = new List<TimeSpan>();
        module.RecoveryHeartbeat += elapsed => ticks.Add(elapsed);

        module.StartRecoveryHeartbeatForTest();
        clock.Advance(TimeSpan.Zero); // drain the immediate tick

        // Stop disposes the timer and nulls _recoveryStartedUtc. After this,
        // any future Advance must NOT fire callbacks — the timer's been
        // disposed and a stale tick (if any) would early-return on the
        // null _recoveryStartedUtc guard inside RecoveryHeartbeatTick.
        module.StopRecoveryHeartbeatForTest();
        clock.Advance(TimeSpan.FromSeconds(60));

        // Only the immediate tick should have fired — Stop killed the period.
        Assert.Single(ticks);
    }

    // v6.5.0 P2 batch 3 — gap from swarm review. The three tests above call
    // StartRecoveryHeartbeatForTest / StopRecoveryHeartbeatForTest directly,
    // bypassing the actual recovery loop. They verify the heartbeat helpers in
    // isolation but do NOT verify the integration: that RunAutoRecoveryAsync's
    // try-block actually invokes StartRecoveryHeartbeat AND its finally block
    // actually invokes StopRecoveryHeartbeat AND the heartbeat fires while the
    // loop iterates on always-failing pings.
    //
    // This test drives the real RunAutoRecoveryAsync with always-failing ping,
    // observes heartbeats firing on the 30s cadence WHILE the loop is parked
    // in its 5s Task.Delay between ping attempts, then cancels the loop and
    // verifies the finally's StopRecoveryHeartbeat killed future ticks.
    //
    // A regression where RunAutoRecoveryAsync forgets to call Start or Stop
    // (or calls them in the wrong order, or the finally is missed on a path
    // that doesn't throw) would either produce zero heartbeats during the
    // loop OR leak ticks past cancellation — both detected here.
    [Fact(Timeout = 30_000)]
    public async Task RunAutoRecoveryAsync_FiresHeartbeats_DuringIndefiniteLoop()
    {
        // FakeTimeProvider routes BOTH the heartbeat timer (created via
        // _clock.CreateTimer in StartRecoveryHeartbeat) AND the recovery
        // loop's Task.Delay calls (which take _clock as their TimeProvider
        // arg). Advancing the clock simultaneously drives heartbeat ticks
        // and unblocks the loop's 5s sleep — the test exercises the real
        // interleaving, not a synthetic timer-only or loop-only path.
        var clock = new ObservableFakeTimeProvider();

        // pingSucceeds: false makes _pingFunc return false synchronously, so
        // the loop hits the "ping unreachable" branch every iteration and
        // parks on Task.Delay(5s) before the next attempt. The loop never
        // reaches ReconnectSessionAsync (which would require a live
        // SshConnectionManager). Indefinite loop = always-failing ping.
        using var scope = SshModuleTestFactory.Create(clock: clock, pingSucceeds: false);
        var module = scope.Module;

        // Capture every heartbeat. RecoveryHeartbeat is the only periodic
        // signal the loop emits (Task 11 stripped per-attempt RecoveryProgress
        // strings); subscribers like AppCoordinator rely on this for tooltip
        // freshness. Capturing the elapsed value also lets us assert the
        // monotonic advance — each tick after the first reports an elapsed
        // > 0 because the clock has moved forward.
        var heartbeats = new List<TimeSpan>();
        module.RecoveryHeartbeat += elapsed => heartbeats.Add(elapsed);

        using var cts = new CancellationTokenSource();

        // Drive the real recovery loop end-to-end via the existing internal
        // wrapper (used by SshRecoveryIndefiniteLoopTests). This invokes
        // StartRecoveryHeartbeat at top-of-try, runs the always-failing ping
        // loop, and returns only when ct cancels (eventually flowing through
        // the finally's StopRecoveryHeartbeat).
        var recoveryTask = module.RunAutoRecoveryAsyncForTest("192.0.2.1", cts.Token);
        bool recoveryObserved = false;

        try
        {
            // Drain the dueTime=Zero immediate tick. FakeTimeProvider 9.0.0's
            // CreateTimer does NOT auto-fire dueTime=Zero callbacks until Advance
            // is called — Advance(Zero) flushes the queue without moving the
            // wall clock. Same pattern as the three tests above.
            clock.Advance(TimeSpan.Zero);

            // Step through 90s of fake time in 30s chunks. The heartbeat period
            // is 30s, so each chunk should fire exactly one cadence tick (in
            // addition to advancing the loop's Task.Delay which is 5s — multiple
            // ping iterations per chunk, but those don't emit heartbeats).
            //
            // Expected heartbeat count after this loop: 1 immediate + 3 cadence
            // ticks = 4 total. FakeTimeProvider invokes timer callbacks inside
            // Advance, and syncContext:null makes PostToUi invoke the event inline,
            // so the count is final when each Advance returns.
            for (int i = 0; i < 3; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(30));
            }

            Assert.Equal(4, heartbeats.Count);

            // Cancel — the loop's Task.Delay catches OCE locally and returns,
            // RanToCompletion through the try, and the finally invokes
            // StopRecoveryHeartbeat which disposes the timer + bumps generation.
            cts.Cancel();
            await recoveryTask.WaitAsync(TimeSpan.FromSeconds(5));
            recoveryObserved = true;
            Assert.True(recoveryTask.IsCompletedSuccessfully,
                "Recovery loop must exit cleanly on cancellation (RanToCompletion), not faulted or cancelled.");

            // Snapshot the count immediately after cancel — any tick that fires
            // AFTER this point is a leak (Stop was supposed to kill the timer).
            int heartbeatsAfterStop = heartbeats.Count;

            // Advance another 60s — two more cadence boundaries would fire if
            // the timer were still alive. Stop's generation guard + timer
            // dispose means the count must NOT increase.
            clock.Advance(TimeSpan.FromSeconds(60));

            // The finally's StopRecoveryHeartbeat killed future ticks. If a
            // queued-stale callback slipped past Dispose (the race the
            // generation-token guard handles), the count would have grown by 1
            // or 2 and this assertion would fail.
            Assert.Equal(heartbeatsAfterStop, heartbeats.Count);
        }
        finally
        {
            // RunAutoRecoveryAsyncForTest uses this external token, not the
            // module's private session CTS. Always cancel and observe it so a
            // failed setup/assertion cannot leave a fake-time delay pending.
            cts.Cancel();
            if (!recoveryObserved)
            {
                try { await recoveryTask.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch { /* Preserve the primary test failure; normal-path faults are observed above. */ }
            }
        }
    }

    // Race 2 from the v6.5.0 Task 12 hardening pass: ITimer.Dispose() does NOT
    // wait for queued callbacks. A callback that was already in flight when
    // Stop ran can fire AFTER a subsequent Start — observing the NEW cycle's
    // _recoveryStartedUtcTicks and emitting a near-zero elapsed event for the
    // wrong cycle's identity. The fix is a generation token: each Start/Stop
    // bumps _recoveryGeneration via Interlocked.Increment, the Start path
    // captures the post-bump value as the timer's `state`, and the Tick
    // short-circuits when the captured generation doesn't match the live
    // counter. This test simulates the post-Dispose-stale-callback race by
    // directly invoking the Tick with a known-stale generation.
    [Fact]
    public void Heartbeat_StaleCallback_FromDisposedPriorTimer_DoesNotFireUnderNewCycle()
    {
        var clock = new FakeTimeProvider();
        using var scope = SshModuleTestFactory.Create(clock: clock);
        var module = scope.Module;
        var ticks = new List<TimeSpan>();
        module.RecoveryHeartbeat += elapsed => ticks.Add(elapsed);

        // Cycle 1 — start, snapshot the live generation. This is the value a
        // real ITimer would have captured as `state` when it was created.
        module.StartRecoveryHeartbeatForTest();
        clock.Advance(TimeSpan.Zero); // drain cycle-1 immediate tick
        int cycle1Generation = module.RecoveryGenerationForTest;
        Assert.Single(ticks); // sanity — cycle 1's immediate tick fired

        // Cycle 1 ends — Stop bumps generation by 1 (live counter is now
        // cycle1Generation + 1). The disposed-but-still-queued callback from
        // cycle 1 still carries `state == cycle1Generation`.
        module.StopRecoveryHeartbeatForTest();

        // Cycle 2 — start bumps generation again (live counter is now
        // cycle1Generation + 2) and writes a new _recoveryStartedUtcTicks.
        module.StartRecoveryHeartbeatForTest();
        clock.Advance(TimeSpan.Zero); // drain cycle-2 immediate tick
        Assert.Equal(2, ticks.Count); // cycle 1 immediate + cycle 2 immediate

        int countBeforeStaleReplay = ticks.Count;

        // Simulate the stale callback from cycle 1's disposed timer arriving
        // NOW, mid-cycle 2. Without the generation guard this would fire a
        // heartbeat computed against cycle 2's _recoveryStartedUtcTicks (the
        // wrong cycle's identity, near-zero elapsed). With the guard, the
        // captured generation (cycle1Generation) doesn't match the live
        // counter (cycle1Generation + 2) and the callback short-circuits.
        module.RecoveryHeartbeatTickForTest(state: cycle1Generation);

        // The stale call must not have added a tick — count is unchanged.
        Assert.Equal(countBeforeStaleReplay, ticks.Count);
    }

    private sealed class QueuedSynchronizationContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _callbacks = new();

        public int PendingCount => _callbacks.Count;

        public override void Post(SendOrPostCallback d, object? state) =>
            _callbacks.Enqueue((d, state));

        public void Drain()
        {
            while (_callbacks.TryDequeue(out var work))
            {
                work.Callback(work.State);
            }
        }
    }
}

// Test factory for SshModule. Centralises the boilerplate of constructing
// a real SshConnectionManager + module with the fake clock injected, so the
// heartbeat tests don't have to duplicate the setup. pingSucceeds is here for
// future tests that drive the recovery loop end-to-end; the heartbeat tests
// don't run the loop, so the default false value is irrelevant to them.
internal static class SshModuleTestFactory
{
    public static SshModuleTestScope Create(
        TimeProvider clock,
        bool pingSucceeds = false,
        SynchronizationContext? syncContext = null,
        CancellationToken lifetimeToken = default)
    {
        // Real SshConnectionManager — parameterless ctor, no network I/O until
        // ConnectAsync is called. The returned scope owns both it and the module.
        var sshMgr = new SshConnectionManager();
        // syncContext defaults to null — PostToUi degrades to direct-invoke,
        // so the heartbeat callback runs synchronously on the timer's thread
        // without requiring a WinForms message pump. SshModuleP2RaceTests
        // overrides this with a CapturingSyncContext to exercise the queued-
        // delegate race that only manifests when Post is actually deferred.
        var module = new SshModule(sshMgr, syncContext: syncContext, lifetimeToken: lifetimeToken);
        module._clock = clock;
        // Inject a deterministic ping seam — heartbeat tests never invoke it,
        // but if a test expands to drive the loop later this gives them a
        // single knob without needing to reach into the module's internals.
        module._pingFunc = _ => Task.FromResult(pingSucceeds);
        return new SshModuleTestScope(sshMgr, module);
    }
}

internal sealed class SshModuleTestScope : IDisposable
{
    private readonly SshConnectionManager _sshManager;
    private int _disposed;

    public SshModule Module { get; }

    public SshModuleTestScope(SshConnectionManager sshManager, SshModule module)
    {
        _sshManager = sshManager;
        Module = module;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Module.Dispose();
        _sshManager.Dispose();
    }
}
