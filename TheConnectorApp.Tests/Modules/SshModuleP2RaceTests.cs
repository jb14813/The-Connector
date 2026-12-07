using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using TheConnectorApp;
using TheConnectorApp.Modules;
using Xunit;

namespace TheConnectorApp.Tests.Modules;

// Regression tests for two SshModule lifecycle races flagged P2 in the
// v6.5.0 swarm review:
//
//   Bug A — RecoveryHeartbeatTick validates the generation BEFORE PostToUi,
//   but the posted delegate runs on the UI thread later. Between Tick
//   enqueueing the delegate and the UI thread executing it, Stop / a new
//   recovery cycle may bump _recoveryGeneration, while terminal Dispose sets
//   _disposed without bumping that counter. Without both callback-time checks,
//   RecoveryHeartbeat can fire after its lifecycle ended and AppCoordinator
//   can re-raise SessionHeartbeat to UI subscribers during teardown.
//
//   Bug B — HealthTimerCallback's loss branch (line ~380) resets SSH/CCS
//   state without bumping _sessionGeneration. RefreshCcsAsync captures
//   _sessionGeneration before its async probe and drops the result if the
//   counter changed; the loss path leaves the counter unchanged, so an
//   in-flight probe republishes stale CCS availability AFTER ConnectionLost
//   fired. Fix is Interlocked.Increment(ref _sessionGeneration) as the
//   FIRST line in the loss branch — invalidating any in-flight capture.
//
// Both tests pin the fix behaviour, not the bug behaviour: each one would
// fail (loudly, deterministically) on the pre-fix code.
public class SshModuleP2RaceTests
{
    [Fact(Timeout = 10_000)]
    public async Task CcsRefresh_ImmediateAndTimerShareOneSingleFlightGate()
    {
        using var scope = SshModuleTestFactory.Create(clock: TimeProvider.System);
        var module = scope.Module;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        module.ConnectTransportAsyncForTest = (_, _, _) =>
            Task.FromResult(new SshConnectResult(true, null));
        module.DisconnectTransportAsyncForTest = () => Task.CompletedTask;
        await module.ConnectAsync("192.0.2.1", "user", "password");
        module.ProbeCcsAvailabilityAsyncForTest = async (_, _, _, _) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task;
            return (SftpAvailable: true, FtpAvailable: false);
        };

        var ports = TestPorts();
        var immediate = module.RefreshCcsAvailabilityAsync(ports);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var timer = module.RefreshCcsForTestAsync(ports);
        try
        {
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(immediate, timer).WaitAsync(TimeSpan.FromSeconds(3));
        }

        await module.RefreshCcsForTestAsync(ports).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact(Timeout = 10_000)]
    public async Task CcsRefresh_ProbeException_ReleasesSingleFlightGate()
    {
        using var scope = SshModuleTestFactory.Create(clock: TimeProvider.System);
        var module = scope.Module;
        var calls = 0;
        module.ProbeCcsAvailabilityAsyncForTest = (_, _, _, _) =>
        {
            var call = Interlocked.Increment(ref calls);
            return call == 1
                ? Task.FromException<(bool SftpAvailable, bool FtpAvailable)>(
                    new InvalidOperationException("expected test failure"))
                : Task.FromResult((SftpAvailable: true, FtpAvailable: false));
        };
        await EstablishFakeSessionAsync(module);

        await module.RefreshCcsAvailabilityAsync(TestPorts());
        await module.RefreshCcsAvailabilityAsync(TestPorts());

        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.True(module.CcsSftpAvailable);
        Assert.False(module.CcsFtpAvailable);
    }

    [Fact(Timeout = 10_000)]
    public async Task CcsRefresh_MissingPorts_ReleasesSingleFlightGate()
    {
        using var scope = SshModuleTestFactory.Create(clock: TimeProvider.System);
        var module = scope.Module;
        var calls = 0;
        module.ProbeCcsAvailabilityAsyncForTest = (_, _, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult((SftpAvailable: true, FtpAvailable: false));
        };
        await EstablishFakeSessionAsync(module);

        await module.RefreshCcsForTestAsync(null!);
        await module.RefreshCcsAvailabilityAsync(TestPorts());

        Assert.Equal(1, Volatile.Read(ref calls));
    }

    [Fact(Timeout = 10_000)]
    public async Task CcsRefresh_FalseResult_ReleasesSingleFlightGate()
    {
        using var scope = SshModuleTestFactory.Create(clock: TimeProvider.System);
        var module = scope.Module;
        var calls = 0;
        module.ProbeCcsAvailabilityAsyncForTest = (_, _, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult((SftpAvailable: false, FtpAvailable: false));
        };
        await EstablishFakeSessionAsync(module);

        await module.RefreshCcsAvailabilityAsync(TestPorts());
        await module.RefreshCcsAvailabilityAsync(TestPorts());

        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.False(module.CcsSftpAvailable);
        Assert.False(module.CcsFtpAvailable);
    }

    [Fact(Timeout = 10_000)]
    public async Task ExplicitDisconnect_CancelsCcsProbeAndDropsLateState()
    {
        using var scope = SshModuleTestFactory.Create(clock: TimeProvider.System);
        var module = scope.Module;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var availabilityEvents = new List<(bool Sftp, bool Ftp)>();
        CancellationToken observedToken = default;
        bool? observedPriorSftp = null;
        module.ConnectTransportAsyncForTest = (_, _, _) =>
            Task.FromResult(new SshConnectResult(true, null));
        module.DisconnectTransportAsyncForTest = () => Task.CompletedTask;
        await module.ConnectAsync("192.0.2.1", "user", "password");
        module.ProbeCcsAvailabilityAsyncForTest = async (_, priorSftp, _, token) =>
        {
            observedPriorSftp = priorSftp;
            observedToken = token;
            entered.TrySetResult();
            try
            {
                await release.Task.WaitAsync(token);
            }
            catch (OperationCanceledException)
            {
                // Expected once the owning session disconnects.
            }

            return (SftpAvailable: true, FtpAvailable: true);
        };
        module.CcsAvailabilityChanged += (sftp, ftp) => availabilityEvents.Add((sftp, ftp));

        var refresh = module.RefreshCcsAvailabilityAsync(TestPorts());
        var refreshObserved = false;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            module.Disconnect();

            Assert.False(observedPriorSftp);
            Assert.True(observedToken.IsCancellationRequested);
            await refresh.WaitAsync(TimeSpan.FromSeconds(3));
            refreshObserved = true;
            Assert.False(module.CcsSftpAvailable);
            Assert.False(module.CcsFtpAvailable);
            Assert.Empty(availabilityEvents);
        }
        finally
        {
            release.TrySetResult();
            if (!refreshObserved)
            {
                try { await refresh.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch { /* Preserve the primary test failure. */ }
            }
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task LifetimeCancellation_DropsLateCcsProbeStateAndEvent()
    {
        using var lifetimeCts = new CancellationTokenSource();
        using var scope = SshModuleTestFactory.Create(
            clock: TimeProvider.System,
            lifetimeToken: lifetimeCts.Token);
        var module = scope.Module;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var availabilityEvents = new List<(bool Sftp, bool Ftp)>();
        module.DisconnectTransportAsyncForTest = () => Task.CompletedTask;
        await EstablishFakeSessionAsync(module);
        module.ProbeCcsAvailabilityAsyncForTest = async (_, _, _, token) =>
        {
            entered.TrySetResult();
            try
            {
                await release.Task.WaitAsync(token);
            }
            catch (OperationCanceledException)
            {
                // Simulate a dependency that completes late despite cancellation.
            }

            return (SftpAvailable: true, FtpAvailable: true);
        };
        module.CcsAvailabilityChanged += (sftp, ftp) => availabilityEvents.Add((sftp, ftp));

        var refresh = module.RefreshCcsAvailabilityAsync(TestPorts());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        lifetimeCts.Cancel();
        await refresh.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(module.CcsSftpAvailable);
        Assert.False(module.CcsFtpAvailable);
        Assert.Empty(availabilityEvents);
    }

    [Fact(Timeout = 10_000)]
    public async Task Reconnect_CcsRefreshStartsFromResetDiscoveryState()
    {
        using var scope = SshModuleTestFactory.Create(clock: TimeProvider.System);
        var module = scope.Module;
        module.DisconnectTransportAsyncForTest = () => Task.CompletedTask;
        await EstablishFakeSessionAsync(module);
        module.SetCcsSftpAvailable(true);

        module.Disconnect();
        await EstablishFakeSessionAsync(module);

        bool? observedPriorSftp = null;
        module.ProbeCcsAvailabilityAsyncForTest = (_, priorSftp, _, _) =>
        {
            observedPriorSftp = priorSftp;
            return Task.FromResult((SftpAvailable: false, FtpAvailable: true));
        };

        await module.RefreshCcsAvailabilityAsync(TestPorts());

        Assert.False(observedPriorSftp);
        Assert.False(module.CcsSftpAvailable);
        Assert.True(module.CcsFtpAvailable);
    }

    // Bug A regression. The challenge: in tests _syncContext is null and
    // PostToUi degrades to direct-invoke, so the queued-delegate race
    // simply doesn't manifest. To reproduce the production WinForms
    // behaviour (Post queues onto a message pump that hasn't pumped yet)
    // we inject a CapturingSyncContext that records each posted delegate
    // into a list instead of running it. The test then ends the recovery
    // cycle (which bumps the generation) and only THEN drains the captured
    // delegates — exactly the production sequence.
    [Fact]
    public void RecoveryHeartbeat_QueuedUiDelegate_DropsIfRecoveryEndedBeforeDelegateRuns()
    {
        // Capturing sync context — Post pushes the (delegate, state) pair
        // onto our list as a captured Action; nothing runs until the test
        // explicitly drains the list. Send still runs inline (matches
        // SynchronizationContext default Send behaviour and never appears
        // in SshModule's PostToUi path).
        var captured = new List<Action>();
        var ctx = new CapturingSyncContext(action => captured.Add(action));

        // FakeTimeProvider drives the heartbeat timer's dueTime=Zero
        // immediate-fire deterministically — Advance(Zero) drains the
        // pending callback without waiting on a real wall-clock tick.
        var clock = new FakeTimeProvider();
        using var scope = SshModuleTestFactory.Create(clock: clock, syncContext: ctx);
        var module = scope.Module;
        var ticks = new List<TimeSpan>();
        // Subscribe BEFORE Start so we'd catch any tick the production code
        // mistakenly emits — silence is what we're asserting.
        module.RecoveryHeartbeat += elapsed => ticks.Add(elapsed);

        // Cycle 1 — start. RecoveryHeartbeatTick runs on the timer thread,
        // computes elapsed, and PostToUi-queues a delegate onto our
        // CapturingSyncContext. The delegate is sitting in `captured`,
        // waiting to be drained — exactly the state the production WinForms
        // pump would be in just after Post returned but before the message
        // loop pumped.
        module.StartRecoveryHeartbeatForTest();
        clock.Advance(TimeSpan.Zero); // drain timer queue → Tick runs → delegate captured
        Assert.NotEmpty(captured); // sanity: a delegate WAS posted; nothing's run yet.
        Assert.Empty(ticks); // sanity: the captured delegate hasn't run, so no event yet.

        // End the recovery cycle BEFORE running the captured delegates.
        // StopRecoveryHeartbeat bumps _recoveryGeneration via Interlocked.
        // Increment — exactly the lifecycle event that, on the pre-fix
        // code, the queued delegate failed to observe.
        module.StopRecoveryHeartbeatForTest();

        // Drain the captured delegates. Each one is the body of PostToUi's
        // posted lambda — under the pre-fix code, that body unconditionally
        // invoked RecoveryHeartbeat with the elapsed value computed at Tick
        // time. Under the fix, the body re-reads _recoveryGeneration via
        // Volatile.Read and compares against the captured callbackGeneration
        // closure — mismatch => return without firing the event.
        foreach (var action in captured)
        {
            action();
        }

        // The fix is correct: every drained delegate dropped because the
        // generation moved on between Tick and dispatch. ticks remains
        // empty.
        Assert.Empty(ticks);
    }

    [Fact]
    public void RecoveryHeartbeat_QueuedUiDelegate_DropsIfModuleDisposedBeforeDelegateRuns()
    {
        var captured = new List<Action>();
        var ctx = new CapturingSyncContext(action => captured.Add(action));
        var clock = new FakeTimeProvider();
        using var scope = SshModuleTestFactory.Create(clock: clock, syncContext: ctx);
        var module = scope.Module;
        var ticks = new List<TimeSpan>();
        module.RecoveryHeartbeat += elapsed => ticks.Add(elapsed);

        module.StartRecoveryHeartbeatForTest();
        clock.Advance(TimeSpan.Zero);

        Assert.Single(captured);
        Assert.Empty(ticks);

        module.Dispose();
        captured[0]();

        Assert.Empty(ticks);
    }

    // Bug B generation prerequisite. The behavioural stale-result contract
    // is exercised independently below because suppressing the event is not
    // enough: the shared availability flags must remain reset as well.
    [Fact]
    public void HealthLoss_BumpsSessionGeneration()
    {
        // FakeTimeProvider isn't strictly required (the test invokes the
        // health callback directly, no timers fire), but the factory wants
        // a clock and FakeTimeProvider keeps the construction shape
        // identical to the heartbeat tests for grep-ability.
        var clock = new FakeTimeProvider();
        // syncContext: null — HealthTimerCallback's body is wrapped in a
        // PostToUi; with null context the body runs inline so post-call
        // state assertions are deterministic. With a real context the
        // bump-generation check would happen on the UI thread later, which
        // would force the test into Task.Delay polling — undesirable.
        using var scope = SshModuleTestFactory.Create(clock: clock);
        var module = scope.Module;

        // Engineer the loss-branch precondition. The branch fires when:
        //   _sshActive == true            — session is live (we set it)
        //   _sshManager.IsConnected == false — fresh SshConnectionManager
        //                                       has _client == null, so
        //                                       IsConnected returns false
        //   _autoRecovering == false      — default state, not yet started
        // Setting _sshActive via the seam puts us in the loss-detect
        // window without requiring a real ConnectAsync (which needs a live
        // network target).
        module.SshActiveForTest = true;

        // Snapshot _sessionGeneration BEFORE the loss is detected. The fix
        // makes Interlocked.Increment(ref _sessionGeneration) the FIRST
        // line of the loss branch, so genAfter must be exactly genBefore+1.
        // Pre-fix, the branch reset state without touching the counter, so
        // genAfter would equal genBefore — and any in-flight RefreshCcsAsync
        // capture-of-gen would still match, allowing the stale CCS
        // availability to publish.
        int genBefore = module.SessionGenerationForTest;

        // Direct-invoke the timer callback. Because syncContext is null,
        // PostToUi runs the body inline — by the time this call returns,
        // the loss branch has executed (or not) and _sessionGeneration is
        // in its post-call state.
        module.HealthTimerCallbackForTest();

        int genAfter = module.SessionGenerationForTest;

        // The fix bumps the generation by exactly 1 (single Interlocked.
        // Increment). Use > rather than == to keep the assertion robust
        // if a future fix path adds additional bumps inside the same
        // branch — what we care about is "the counter moved", not "the
        // counter moved by exactly 1".
        Assert.True(
            genAfter > genBefore,
            $"Health-detected loss must bump _sessionGeneration to invalidate in-flight RefreshCcsAsync (before={genBefore}, after={genAfter})");
    }

    [Theory(Timeout = 10_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HealthLoss_DropsLateCcsProbeStateAndEvent(bool initialRefresh)
    {
        var clock = new FakeTimeProvider();
        using var scope = SshModuleTestFactory.Create(clock: clock);
        var module = scope.Module;
        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TunnelPorts? observedPorts = null;
        var availabilityEvents = new List<(bool Sftp, bool Ftp)>();

        module.DisconnectTransportAsyncForTest = () => Task.CompletedTask;
        module.ProbeCcsAvailabilityAsyncForTest = async (ports, _, _, _) =>
        {
            observedPorts = ports;
            probeEntered.TrySetResult();
            await releaseProbe.Task;
            return (SftpAvailable: true, FtpAvailable: true);
        };
        module.CcsAvailabilityChanged += (sftp, ftp) => availabilityEvents.Add((sftp, ftp));
        await EstablishFakeSessionAsync(module);

        var ports = new TunnelPorts(
            VncPort: 5900,
            SfcsHost: "127.64.0.1",
            SfcsPort: 80,
            Http8080Port: 8080,
            CcsSftpPort: 2022,
            CcsFtpPort: 2121);

        Task? refreshTask = null;
        var refreshObserved = false;
        try
        {
            refreshTask = initialRefresh
                ? module.RefreshCcsAvailabilityAsync(ports)
                : module.RefreshCcsForTestAsync(ports);
            await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(ports, observedPorts);

            module.SshActiveForTest = true;
            module.HealthTimerCallbackForTest();

            Assert.False(module.CcsSftpAvailable);
            Assert.False(module.CcsFtpAvailable);

            releaseProbe.TrySetResult();
            await refreshTask.WaitAsync(TimeSpan.FromSeconds(3));
            refreshObserved = true;

            Assert.False(module.CcsSftpAvailable);
            Assert.False(module.CcsFtpAvailable);
            Assert.DoesNotContain((true, true), availabilityEvents);
        }
        finally
        {
            releaseProbe.TrySetResult();
            if (refreshTask is not null && !refreshObserved)
            {
                try { await refreshTask.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch { /* Preserve the primary test failure. */ }
            }
        }
    }

    [Fact]
    public async Task DisposeBeforeCcsGenerationCapture_DoesNotStartProbe()
    {
        using var scope = SshModuleTestFactory.Create(clock: TimeProvider.System);
        var module = scope.Module;
        var probeCalls = 0;
        var availabilityEvents = 0;

        module.ProbeCcsAvailabilityAsyncForTest = (_, _, _, _) =>
        {
            Interlocked.Increment(ref probeCalls);
            return Task.FromResult((SftpAvailable: true, FtpAvailable: true));
        };
        module.BeforeCcsRefreshGenerationCaptureForTest = module.Dispose;
        module.CcsAvailabilityChanged += (_, _) => Interlocked.Increment(ref availabilityEvents);

        var ports = new TunnelPorts(
            VncPort: 5900,
            SfcsHost: "127.64.0.1",
            SfcsPort: 80,
            Http8080Port: 8080,
            CcsSftpPort: 2022,
            CcsFtpPort: 2121);

        await module.RefreshCcsForTestAsync(ports);

        Assert.Equal(0, Volatile.Read(ref probeCalls));
        Assert.False(module.CcsSftpAvailable);
        Assert.False(module.CcsFtpAvailable);
        Assert.Equal(0, Volatile.Read(ref availabilityEvents));
    }

    [Fact(Timeout = 10_000)]
    public async Task HealthLoss_DoesNotWaitForTransportDisconnectToFinish()
    {
        var clock = new FakeTimeProvider();
        using var scope = SshModuleTestFactory.Create(clock: clock);
        var module = scope.Module;
        var disconnectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnectFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectionLostRaised = false;

        module.DisconnectTransportAsyncForTest = () =>
        {
            disconnectStarted.TrySetResult();
            return disconnectFinished.Task;
        };
        module.ConnectionLost += () => connectionLostRaised = true;
        module.SshActiveForTest = true;

        var callback = Task.Run(module.HealthTimerCallbackForTest);
        var callbackObserved = false;
        try
        {
            await disconnectStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(disconnectFinished.Task.IsCompleted);

            await callback.WaitAsync(TimeSpan.FromSeconds(3));
            callbackObserved = true;
            Assert.True(connectionLostRaised);
        }
        finally
        {
            disconnectFinished.TrySetResult();
            if (!callbackObserved)
            {
                try { await callback.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch { /* Preserve the primary test failure. */ }
            }
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task ExplicitDisconnect_DoesNotWaitForTransportDisconnectToFinish()
    {
        var clock = new FakeTimeProvider();
        using var scope = SshModuleTestFactory.Create(clock: clock);
        var module = scope.Module;
        var disconnectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnectFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        module.DisconnectTransportAsyncForTest = () =>
        {
            disconnectStarted.TrySetResult();
            return disconnectFinished.Task;
        };

        var disconnect = Task.Run(module.Disconnect);
        var disconnectObserved = false;
        try
        {
            await disconnectStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(disconnectFinished.Task.IsCompleted);

            await disconnect.WaitAsync(TimeSpan.FromSeconds(3));
            disconnectObserved = true;
        }
        finally
        {
            disconnectFinished.TrySetResult();
            if (!disconnectObserved)
            {
                try { await disconnect.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch { /* Preserve the primary test failure. */ }
            }
        }
    }

    // Custom SynchronizationContext used by Bug A's regression test. Posted
    // delegates are captured into a caller-supplied list instead of being
    // dispatched, so the test can deterministically observe the queued-but-
    // not-yet-run state that production code reaches every time PostToUi
    // marshals onto a real WinForms UI thread.
    private sealed class CapturingSyncContext : SynchronizationContext
    {
        // Capture callback — invoked once per Post with the bound delegate
        // wrapped as an Action. The test passes `action => captured.Add(action)`
        // to push delegates into a List<Action> drained later.
        private readonly Action<Action> _capture;

        public CapturingSyncContext(Action<Action> capture)
        {
            _capture = capture;
        }

        // SshModule.PostToUi calls Post (never Send), so this is the only
        // method that needs deferral semantics. Wrap the (delegate, state)
        // pair into an Action closure so the test can drain by calling
        // each entry's () operator.
        public override void Post(SendOrPostCallback d, object? state)
        {
            _capture(() => d(state));
        }

        // Send isn't used by SshModule today, but a default impl that
        // throws would be a footgun if a future code path picks Send.
        // Run inline — this matches what AsyncOperationManager does with
        // default Send and what tests would observe under a null context.
        public override void Send(SendOrPostCallback d, object? state)
        {
            d(state);
        }
    }

    private static TunnelPorts TestPorts() => new(
        VncPort: 5900,
        SfcsHost: "127.64.0.1",
        SfcsPort: 80,
        Http8080Port: 8080,
        CcsSftpPort: 2022,
        CcsFtpPort: 2121);

    private static async Task EstablishFakeSessionAsync(SshModule module)
    {
        module.ConnectTransportAsyncForTest = (_, _, _) =>
            Task.FromResult(new SshConnectResult(true, null));
        await module.ConnectAsync("192.0.2.1", "user", "password");
    }
}
