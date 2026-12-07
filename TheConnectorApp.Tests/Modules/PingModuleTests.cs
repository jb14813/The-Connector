using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using TheConnectorApp.Modules;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Modules;

public class PingModuleTests
{
    [Fact]
    public void Start_SetsIsPinging()
    {
        using var module = CreateOfflineModule();
        Assert.False(module.IsPinging);

        module.Start("192.168.1.1", isWindowsTail: false);

        Assert.True(module.IsPinging);
    }

    [Fact]
    public void Stop_ClearsState()
    {
        using var module = CreateOfflineModule();
        module.Start("192.168.1.1", isWindowsTail: false);

        module.Stop();

        Assert.False(module.IsPinging);
        Assert.False(module.OnlineButNotReady);
        Assert.False(module.IsReady);
        Assert.Null(module.LastPingMs);
    }

    [Fact]
    public void Start_WithEmptyIp_RaisesFailure()
    {
        using var module = CreateOfflineModule();
        string? failureMessage = null;
        module.PingFailed += msg => failureMessage = msg;

        module.Start("", isWindowsTail: false);

        Assert.NotNull(failureMessage);
        Assert.False(module.IsPinging);
    }

    [Fact]
    public void Reset_ClearsAllState()
    {
        using var module = CreateOfflineModule();
        module.Start("192.168.1.1", isWindowsTail: false);

        module.Reset();

        Assert.False(module.IsPinging);
        Assert.False(module.OnlineButNotReady);
        Assert.False(module.IsReady);
        Assert.Null(module.LastPingMs);
    }

    [Fact]
    public void ShouldRestartAfterPing_WhenDisconnectedAndFailed_ReturnsTrue()
    {
        Assert.True(PingModule.ShouldRestartAfterPing(isConnected: false, pingSucceeded: false));
    }

    [Fact]
    public void ShouldRestartAfterPing_WhenConnected_ReturnsFalse()
    {
        Assert.False(PingModule.ShouldRestartAfterPing(isConnected: true, pingSucceeded: false));
    }

    [Fact]
    public void ShouldRestartAfterPort_WhenDisconnectedAndPortDown_ReturnsTrue()
    {
        Assert.True(PingModule.ShouldRestartAfterPort(isConnected: false, portReady: false));
    }

    [Fact]
    public void ShouldRestartAfterPort_WhenPortReady_ReturnsFalse()
    {
        Assert.False(PingModule.ShouldRestartAfterPort(isConnected: false, portReady: true));
    }

    [Fact]
    public void Dispose_StopsPinging()
    {
        using var module = CreateOfflineModule();
        module.Start("192.168.1.1", isWindowsTail: false);

        module.Dispose();

        Assert.False(module.IsPinging);
    }

    // ── OnlineButNotReadyEntered regression coverage ────────────────────
    //
    // Guards against the v6 PingModule-extraction regression: pre-refactor
    // Form1 called UpdateSessionButtons() directly after _onlineButNotReady=true.
    // The refactor lost that refresh trigger; this event restores equivalent
    // plumbing through the module boundary. ConnectionContext subscribes and
    // publishes a coordinator snapshot so button visibility reflects the
    // "Online!" phase between ping-reply and Ready.
    //
    [Fact]
    public void RestartPingSweep_TransitionToOnlineButNotReady_FiresEvent()
    {
        using var module = CreateOfflineModule();
        int fireCount = 0;
        module.OnlineButNotReadyEntered += () => fireCount++;

        // Previous state is false (default); new state is true → transition → fire.
        // Note: not asserting on module.OnlineButNotReady after the call because
        // RestartPingSweep kicks off an async ping that self-fails when _targetIp
        // is unset (no prior Start()), and SetFailure resets OnlineButNotReady=false.
        // The event assertion itself is the regression guard — it fires inside
        // RestartPingSweep before the async continuation can race the state back.
        module.RestartPingSweep(onlineButNotReady: true);

        Assert.Equal(1, fireCount);
    }

    [Fact]
    public void RestartPingSweep_NoTransition_DoesNotFireEvent()
    {
        using var module = CreateOfflineModule();
        int fireCount = 0;
        module.OnlineButNotReadyEntered += () => fireCount++;

        // Previous false, new false → no transition → no fire.
        module.RestartPingSweep(onlineButNotReady: false);

        Assert.Equal(0, fireCount);
    }

    [Fact(Timeout = 10_000)]
    public async Task Stop_WhilePortProbeIsPending_StaleSuccessCannotRestoreReadyState()
    {
        var probe = new GatedPortProbe();
        using var module = new PingModule(syncContext: null, probe);
        int succeeded = 0;
        module.PingSucceeded += () => succeeded++;

        var run = module.Start("192.0.2.10", isWindowsTail: false);
        try
        {
            await probe.SshProbeEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            module.Stop();
            probe.SshProbeResult.TrySetResult(true);
            await run.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(0, succeeded);
            Assert.False(module.IsPinging);
            Assert.False(module.IsReady);
            Assert.False(module.OnlineButNotReady);
            Assert.Null(module.LastPingMs);
        }
        finally
        {
            module.Stop();
            probe.SshProbeResult.TrySetResult(false);
            try { await run.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { }
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task Stop_WhileOnlineRecheckIsPending_StaleStatusCannotSurface()
    {
        var probe = new GatedOnlineRecheckProbe();
        using var module = new PingModule(
            syncContext: null,
            probe,
            delay: _ => Task.CompletedTask);
        var statuses = new List<(string Text, StatusKind Kind)>();
        module.StatusChanged += (text, kind) => statuses.Add((text, kind));

        var run = module.Start("192.0.2.20", isWindowsTail: false);
        try
        {
            await probe.OnlineRecheckEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            module.Stop();
            int statusCountAfterStop = statuses.Count;
            probe.OnlineRecheckResult.TrySetResult(false);
            await run.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(statusCountAfterStop, statuses.Count);
            Assert.False(module.IsPinging);
            Assert.False(module.IsReady);
            Assert.False(module.OnlineButNotReady);
        }
        finally
        {
            module.Stop();
            probe.OnlineRecheckResult.TrySetResult(false);
            try { await run.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Start_SuccessfulProbe_UsesTailProtocolAndPublishesReadyState(
        bool isWindowsTail)
    {
        var probe = new RecordingProbe
        {
            PingHandler = (_, _, _) => Task.FromResult<PingProbeReply?>(
                new PingProbeReply(IPStatus.Success, RoundtripTime: 73)),
            SshHandler = _ => Task.FromResult(!isWindowsTail),
            RdpHandler = _ => Task.FromResult(true),
        };
        using var module = new PingModule(
            syncContext: null,
            probe,
            delay: _ => throw new InvalidOperationException("Success path must not delay."));
        var statuses = new List<(string Text, StatusKind Kind)>();
        int onlineEntered = 0;
        int succeeded = 0;
        module.StatusChanged += (text, kind) => statuses.Add((text, kind));
        module.OnlineButNotReadyEntered += () => onlineEntered++;
        module.PingSucceeded += () => succeeded++;

        await module.Start("192.0.2.30", isWindowsTail);

        Assert.Equal(1, probe.PingCalls);
        Assert.Equal(1, probe.SshCalls);
        Assert.Equal(isWindowsTail ? 1 : 0, probe.RdpCalls);
        Assert.Equal(0, probe.OnlineCheckCalls);
        Assert.Equal(TimeSpan.FromMilliseconds(2000), probe.LastHardTimeout);
        Assert.Equal(1, onlineEntered);
        Assert.Equal(1, succeeded);
        Assert.Equal(
            isWindowsTail
                ? ("Online! Checking connection..", StatusKind.CheckingRdp)
                : ("Online! Checking SSH..", StatusKind.CheckingSsh),
            Assert.Single(statuses));
        Assert.Equal(isWindowsTail, module.IsWindowsTail);
        Assert.False(module.IsPinging);
        Assert.True(module.IsReady);
        Assert.False(module.OnlineButNotReady);
        Assert.Equal(73, module.LastPingMs);
    }

    [Fact(Timeout = 10_000)]
    public async Task Start_RdpCandidate_SshSuccessWinsAndCancelsRdpProbe()
    {
        var probe = new RdpSshRaceProbe();
        using var module = new PingModule(syncContext: null, probe);

        var run = module.Start("192.0.2.90", isWindowsTail: true);
        await probe.BothEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        probe.SshResult.TrySetResult(true);
        await run.WaitAsync(TimeSpan.FromSeconds(3));
        await probe.RdpCanceled.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(module.IsReady);
        Assert.False(module.IsWindowsTail);
        Assert.Equal(1, probe.SshCalls);
        Assert.Equal(1, probe.RdpCalls);
    }

    [Fact(Timeout = 10_000)]
    public async Task Start_RdpCandidate_RdpSuccessWinsAndCancelsSshProbe()
    {
        var probe = new RdpSshRaceProbe();
        using var module = new PingModule(syncContext: null, probe);

        var run = module.Start("192.0.2.91", isWindowsTail: true);
        await probe.BothEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        probe.RdpResult.TrySetResult(true);
        await run.WaitAsync(TimeSpan.FromSeconds(3));
        await probe.SshCanceled.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(module.IsReady);
        Assert.True(module.IsWindowsTail);
        Assert.Equal(1, probe.SshCalls);
        Assert.Equal(1, probe.RdpCalls);
    }

    [Fact(Timeout = 10_000)]
    public async Task Start_RdpCandidate_FastRdpFailureWaitsForSshSuccess()
    {
        var probe = new RdpSshRaceProbe();
        using var module = new PingModule(syncContext: null, probe);

        var run = module.Start("192.0.2.92", isWindowsTail: true);
        await probe.BothEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        probe.RdpResult.TrySetResult(false);
        await Task.Yield();
        Assert.False(run.IsCompleted);
        Assert.False(module.IsReady);

        probe.SshResult.TrySetResult(true);
        await run.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(module.IsReady);
        Assert.False(module.IsWindowsTail);
    }

    [Fact(Timeout = 10_000)]
    public async Task Start_RdpCandidate_BothFailuresReachExistingRetryDelayAfterOnePairedAttempt()
    {
        var probe = new RdpSshRaceProbe();
        var delayEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDelay = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var module = new PingModule(
            syncContext: null,
            probe,
            delay: duration =>
            {
                Assert.Equal(TimeSpan.FromMilliseconds(800), duration);
                delayEntered.TrySetResult();
                return releaseDelay.Task;
            });

        var run = module.Start("192.0.2.93", isWindowsTail: true);
        try
        {
            await probe.BothEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            probe.RdpResult.TrySetResult(false);
            probe.SshResult.TrySetResult(false);
            await delayEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(1, probe.SshCalls);
            Assert.Equal(1, probe.RdpCalls);
            Assert.False(module.IsReady);
        }
        finally
        {
            module.Stop();
            releaseDelay.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task Stop_RdpCandidateWhileBothProbesPending_CannotRestoreReadyState()
    {
        var probe = new RdpSshRaceProbe();
        using var module = new PingModule(syncContext: null, probe);
        int succeeded = 0;
        module.PingSucceeded += () => succeeded++;

        var run = module.Start("192.0.2.94", isWindowsTail: true);
        await probe.BothEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        module.Stop();
        probe.SshResult.TrySetResult(true);
        await run.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(0, succeeded);
        Assert.False(module.IsPinging);
        Assert.False(module.IsReady);
        Assert.False(module.OnlineButNotReady);
    }

    [Theory(Timeout = 10_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadyMonitor_AfterRdpCandidateDetection_UsesOnlyWinningProtocol(
        bool rdpWins)
    {
        var probe = new RdpSshRaceProbe();
        using var module = new PingModule(syncContext: null, probe);
        module.SetConnectionCheck(() => false);

        var run = module.Start("192.0.2.95", isWindowsTail: true);
        await probe.BothEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (rdpWins)
        {
            probe.RdpResult.TrySetResult(true);
            await probe.SshCanceled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        else
        {
            probe.SshResult.TrySetResult(true);
            await probe.RdpCanceled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        await run.WaitAsync(TimeSpan.FromSeconds(3));

        module.StartReadyMonitor();
        await module.RunReadyMonitorCheckForTestAsync()
            .WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(rdpWins ? 1 : 2, probe.SshCalls);
        Assert.Equal(rdpWins ? 2 : 1, probe.RdpCalls);
        Assert.Equal(rdpWins, module.IsWindowsTail);
        Assert.True(module.IsReady);
    }

    [Fact]
    public async Task Start_SuccessfulCurrentPingPublishesOneReachabilityObservationBeforePortResult()
    {
        var observations = new List<(string Ip, long LatencyMs)>();
        var probe = new RecordingProbe
        {
            PingHandler = (_, _, _) => Task.FromResult<PingProbeReply?>(
                new PingProbeReply(IPStatus.Success, RoundtripTime: 73)),
            SshHandler = _ =>
            {
                Assert.Equal([("192.0.2.33", 73L)], observations);
                return Task.FromResult(true);
            }
        };
        using var module = new PingModule(syncContext: null, probe);
        module.PingReplyObserved += (ip, latencyMs) => observations.Add((ip, latencyMs));

        await module.Start("192.0.2.33", isWindowsTail: false);

        Assert.Equal([("192.0.2.33", 73L)], observations);
        Assert.Equal(1, probe.SshCalls);
    }

    [Fact]
    public async Task Start_ThrowingReachabilityObserverCannotChangeSuccessfulPingFlow()
    {
        var probe = new RecordingProbe
        {
            PingHandler = (_, _, _) => Task.FromResult<PingProbeReply?>(
                new PingProbeReply(IPStatus.Success, RoundtripTime: 73)),
            SshHandler = _ => Task.FromResult(true)
        };
        using var module = new PingModule(syncContext: null, probe);
        int succeeded = 0;
        module.PingReplyObserved += (_, _) => throw new InvalidOperationException("Fleet observer failed.");
        module.PingSucceeded += () => succeeded++;

        await module.Start("192.0.2.36", isWindowsTail: false);

        Assert.Equal(1, succeeded);
        Assert.True(module.IsReady);
        Assert.Equal(1, probe.SshCalls);
    }

    [Fact]
    public async Task ReadyMonitor_SuccessfulCurrentPingPublishesReachabilityObservation()
    {
        var roundtripTimes = new Queue<long>([64, 92]);
        var probe = new RecordingProbe
        {
            PingHandler = (_, _, _) => Task.FromResult<PingProbeReply?>(
                new PingProbeReply(IPStatus.Success, roundtripTimes.Dequeue())),
            SshHandler = _ => Task.FromResult(true)
        };
        using var module = new PingModule(
            syncContext: null,
            probe,
            clock: new FakeTimeProvider());
        module.SetConnectionCheck(() => true);
        var observations = new List<(string Ip, long LatencyMs)>();
        module.PingReplyObserved += (ip, latencyMs) => observations.Add((ip, latencyMs));
        await module.Start("192.0.2.34", isWindowsTail: false);
        module.StartReadyMonitor();

        await module.RunReadyMonitorCheckForTestAsync();

        Assert.Equal(
            [("192.0.2.34", 64L), ("192.0.2.34", 92L)],
            observations);
    }

    [Fact]
    public async Task ReadyMonitor_ThrowingReachabilityObserverCannotReportConnectionLoss()
    {
        var roundtripTimes = new Queue<long>([64, 92]);
        var probe = new RecordingProbe
        {
            PingHandler = (_, _, _) => Task.FromResult<PingProbeReply?>(
                new PingProbeReply(IPStatus.Success, roundtripTimes.Dequeue())),
            SshHandler = _ => Task.FromResult(true)
        };
        using var module = new PingModule(
            syncContext: null,
            probe,
            clock: new FakeTimeProvider());
        module.SetConnectionCheck(() => true);
        module.PingReplyObserved += (_, _) => throw new InvalidOperationException("Fleet observer failed.");
        await module.Start("192.0.2.37", isWindowsTail: false);
        int readyLost = 0;
        module.ReadyLost += _ => readyLost++;
        module.StartReadyMonitor();

        await module.RunReadyMonitorCheckForTestAsync();

        Assert.Equal(0, readyLost);
        Assert.True(module.IsReady);
        Assert.Equal(92, module.LastPingMs);
    }

    [Fact]
    public async Task FailedOrNullPingPublishesNoReachabilityObservation()
    {
        var probe = new RecordingProbe
        {
            PingHandler = (_, _, _) => Task.FromResult<PingProbeReply?>(null)
        };
        using var module = new PingModule(syncContext: null, probe);
        var observations = new List<(string Ip, long LatencyMs)>();
        module.PingReplyObserved += (ip, latencyMs) => observations.Add((ip, latencyMs));

        await module.Start("192.0.2.35", isWindowsTail: false);

        Assert.Empty(observations);
    }

    [Fact]
    public async Task ClearReadyState_StartReadyMonitor_ResumesSameTargetAfterRecovery()
    {
        var roundtripTimes = new Queue<long>([73, 91]);
        var probe = new RecordingProbe
        {
            PingHandler = (ip, _, _) =>
            {
                Assert.Equal("192.0.2.31", ip);
                return Task.FromResult<PingProbeReply?>(
                    new PingProbeReply(IPStatus.Success, roundtripTimes.Dequeue()));
            },
            SshHandler = _ => Task.FromResult(true),
        };
        using var module = new PingModule(
            syncContext: null,
            probe,
            delay: _ => throw new InvalidOperationException("Success path must not delay."),
            clock: new FakeTimeProvider());
        module.SetConnectionCheck(() => true);

        await module.Start("192.0.2.31", isWindowsTail: false);
        Assert.True(module.IsReady);
        Assert.Equal(73, module.LastPingMs);

        module.ClearReadyState();
        Assert.False(module.IsReady);
        Assert.False(module.OnlineButNotReady);
        Assert.False(module.IsPinging);
        Assert.Null(module.LastPingMs);

        module.StartReadyMonitor();
        await module.RunReadyMonitorCheckForTestAsync();

        Assert.True(module.IsReady);
        Assert.False(module.OnlineButNotReady);
        Assert.False(module.IsPinging);
        Assert.Equal(91, module.LastPingMs);
        Assert.Equal(2, probe.PingCalls);
        Assert.Empty(roundtripTimes);
    }

    [Fact]
    public async Task StartReadyMonitor_FiresAfterFiveSecondsAndRepeats()
    {
        var clock = new FakeTimeProvider();
        var roundtripTimes = new Queue<long>([73, 91, 104]);
        var probe = new RecordingProbe
        {
            PingHandler = (ip, _, _) =>
            {
                Assert.Equal("192.0.2.32", ip);
                return Task.FromResult<PingProbeReply?>(
                    new PingProbeReply(IPStatus.Success, roundtripTimes.Dequeue()));
            },
            SshHandler = _ => Task.FromResult(true),
        };
        using var module = new PingModule(
            syncContext: null,
            probe,
            delay: _ => throw new InvalidOperationException("Success path must not delay."),
            clock: clock);
        module.SetConnectionCheck(() => true);

        await module.Start("192.0.2.32", isWindowsTail: false);
        module.StartReadyMonitor();

        clock.Advance(TimeSpan.FromMilliseconds(4_999));
        Assert.Equal(1, probe.PingCalls);
        Assert.Equal(73, module.LastPingMs);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, probe.PingCalls);
        Assert.Equal(91, module.LastPingMs);

        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(3, probe.PingCalls);
        Assert.Equal(104, module.LastPingMs);
        Assert.Empty(roundtripTimes);
    }

    [Fact]
    public async Task Start_PortNeverOpensAndHostGoesOfflineTwice_FailsAfterBoundedRetries()
    {
        var probe = new RecordingProbe
        {
            PingHandler = (_, _, _) => Task.FromResult<PingProbeReply?>(
                new PingProbeReply(IPStatus.Success, RoundtripTime: 84)),
            SshHandler = _ => Task.FromResult(false),
            RdpHandler = _ => throw new InvalidOperationException("RDP probe should not run."),
            OnlineHandler = _ => Task.FromResult(false),
        };
        int delays = 0;
        using var module = new PingModule(
            syncContext: null,
            probe,
            delay: duration =>
            {
                Assert.Equal(TimeSpan.FromMilliseconds(800), duration);
                delays++;
                return Task.CompletedTask;
            });
        var statuses = new List<(string Text, StatusKind Kind)>();
        var failures = new List<string>();
        module.StatusChanged += (text, kind) => statuses.Add((text, kind));
        module.PingFailed += failures.Add;

        await module.Start("192.0.2.40", isWindowsTail: false);

        Assert.Equal(1, probe.PingCalls);
        Assert.Equal(10, probe.SshCalls);
        Assert.Equal(0, probe.RdpCalls);
        Assert.Equal(2, probe.OnlineCheckCalls);
        Assert.Equal(10, delays);
        Assert.Equal(
            ("Waiting for host...", StatusKind.Info),
            Assert.Single(statuses.FindAll(status => status.Kind == StatusKind.Info)));
        Assert.Equal(
            "Could not start ping: host unreachable.",
            Assert.Single(failures));
        Assert.False(module.IsPinging);
        Assert.False(module.IsReady);
        Assert.False(module.OnlineButNotReady);
        Assert.Null(module.LastPingMs);
    }

    [Theory(Timeout = 10_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopReadyMonitor_WhilePingIsPending_StaleReplyCannotRestorePingTime(
        bool oldProbeThrows)
    {
        var probe = new GatedReadyMonitorPingProbe();
        using var module = new PingModule(syncContext: null, probe);
        var pingTimes = new List<long?>();
        var observations = new List<(string Ip, long LatencyMs)>();
        int readyLost = 0;
        module.PingTimeChanged += pingTimes.Add;
        module.PingReplyObserved += (ip, latencyMs) => observations.Add((ip, latencyMs));
        module.ReadyLost += _ => readyLost++;

        await module.Start("192.0.2.50", isWindowsTail: false);
        module.StartReadyMonitor();
        var check = module.RunReadyMonitorCheckForTestAsync();
        try
        {
            await probe.ReadyPingEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            module.Stop();
            if (oldProbeThrows)
            {
                probe.ReadyPingResult.TrySetException(
                    new InvalidOperationException("Synthetic stale ready-monitor failure."));
            }
            else
            {
                probe.ReadyPingResult.TrySetResult(
                    new PingProbeReply(IPStatus.Success, RoundtripTime: 99));
            }
            await check.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Null(module.LastPingMs);
            Assert.DoesNotContain(99, pingTimes);
            Assert.Equal([("192.0.2.50", 64L)], observations);
            Assert.Equal(0, readyLost);
        }
        finally
        {
            module.Stop();
            probe.ReadyPingResult.TrySetResult(null);
            try { await check.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { }
        }
    }

    [Fact]
    public async Task QueuedOldPingTimerCallback_CannotPauseReplacementTimer()
    {
        var clock = new FakeTimeProvider();
        var syncContext = new QueuedSynchronizationContext();
        var probe = new TimerPendingProbe();
        using var module = new PingModule(
            syncContext,
            probe,
            clock: clock);

        await module.Start("192.0.2.80", isWindowsTail: false);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, syncContext.PendingCount);

        await module.Start("192.0.2.81", isWindowsTail: false);
        syncContext.RunNext();
        Assert.Equal(0, syncContext.PendingCount);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, syncContext.PendingCount);
        syncContext.RunNext();

        Assert.Equal(
            new[] { "192.0.2.80", "192.0.2.81", "192.0.2.81" },
            probe.PingIps);
    }

    [Fact(Timeout = 10_000)]
    public async Task RestartReadyMonitor_WhileOldPortProbeIsPending_StaleFailureCannotRaiseReadyLost()
    {
        var probe = new GatedOldReadyPortProbe();
        using var module = new PingModule(syncContext: null, probe);
        int readyLost = 0;
        module.ReadyLost += _ => readyLost++;

        await module.Start("192.0.2.60", isWindowsTail: false);
        module.StartReadyMonitor();
        var oldCheck = module.RunReadyMonitorCheckForTestAsync();
        try
        {
            await probe.OldReadyPortEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            await module.Start("192.0.2.61", isWindowsTail: false);
            module.StartReadyMonitor();
            probe.OldReadyPortResult.TrySetResult(false);
            await oldCheck.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(0, readyLost);
            Assert.True(module.IsReady);
            Assert.Equal(66, module.LastPingMs);
        }
        finally
        {
            module.Stop();
            probe.OldReadyPortResult.TrySetResult(true);
            try { await oldCheck.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { }
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task RestartReadyMonitor_OldCheckFinallyCannotReleaseNewerCheckGuard()
    {
        var probe = new GatedOldReadyPortProbe();
        using var module = new PingModule(syncContext: null, probe);

        await module.Start("192.0.2.62", isWindowsTail: false);
        module.StartReadyMonitor();
        var oldCheck = module.RunReadyMonitorCheckForTestAsync();
        Task? newCheck = null;
        try
        {
            await probe.OldReadyPortEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            await module.Start("192.0.2.63", isWindowsTail: false);
            module.StartReadyMonitor();
            newCheck = module.RunReadyMonitorCheckForTestAsync();
            await probe.NewReadyPingEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            probe.OldReadyPortResult.TrySetResult(true);
            await oldCheck.WaitAsync(TimeSpan.FromSeconds(3));

            await module.RunReadyMonitorCheckForTestAsync()
                .WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(4, probe.PingCalls);
        }
        finally
        {
            module.Stop();
            probe.OldReadyPortResult.TrySetResult(true);
            probe.NewReadyPingResult.TrySetResult(null);
            try { await oldCheck.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { }
            if (newCheck is not null)
            {
                try { await newCheck.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch { }
            }
        }
    }

    [Theory(Timeout = 10_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewStart_WhileOldInitialProbeIsPending_StaleCompletionCannotClearNewState(
        bool oldProbeThrows)
    {
        var probe = new GatedOldInitialProbe();
        using var module = new PingModule(syncContext: null, probe);

        var oldRun = module.Start("192.0.2.70", isWindowsTail: false);
        try
        {
            await probe.OldInitialEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await module.Start("192.0.2.71", isWindowsTail: false)
                .WaitAsync(TimeSpan.FromSeconds(3));

            if (oldProbeThrows)
            {
                probe.OldInitialResult.TrySetException(
                    new InvalidOperationException("Synthetic stale probe failure."));
            }
            else
            {
                probe.OldInitialResult.TrySetResult(null);
            }
            await oldRun.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.True(module.IsReady);
            Assert.False(module.IsPinging);
            Assert.Equal(71, module.LastPingMs);
        }
        finally
        {
            module.Stop();
            probe.OldInitialResult.TrySetResult(null);
            try { await oldRun.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { }
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task NewStart_WhileOldInitialProbeIsPending_StaleSuccessCannotPublishObservation()
    {
        var probe = new GatedOldInitialProbe();
        using var module = new PingModule(syncContext: null, probe);
        var observations = new List<(string Ip, long LatencyMs)>();
        module.PingReplyObserved += (ip, latencyMs) => observations.Add((ip, latencyMs));

        var oldRun = module.Start("192.0.2.70", isWindowsTail: false);
        try
        {
            await probe.OldInitialEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await module.Start("192.0.2.71", isWindowsTail: false)
                .WaitAsync(TimeSpan.FromSeconds(3));

            probe.OldInitialResult.TrySetResult(
                new PingProbeReply(IPStatus.Success, RoundtripTime: 70));
            await oldRun.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal([("192.0.2.71", 71L)], observations);
        }
        finally
        {
            module.Stop();
            probe.OldInitialResult.TrySetResult(null);
            try { await oldRun.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { }
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task Stop_DuringFinalRetryDelay_DoesNotLaunchStaleOnlineProbe()
    {
        var probe = new RecordingProbe
        {
            PingHandler = (_, _, _) => Task.FromResult<PingProbeReply?>(
                new PingProbeReply(IPStatus.Success, RoundtripTime: 72)),
            SshHandler = _ => Task.FromResult(false),
        };
        var finalDelayEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFinalDelay = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int delayCalls = 0;
        using var module = new PingModule(
            syncContext: null,
            probe,
            delay: _ =>
            {
                if (Interlocked.Increment(ref delayCalls) < 5) return Task.CompletedTask;
                finalDelayEntered.TrySetResult();
                return releaseFinalDelay.Task;
            });

        var run = module.Start("192.0.2.72", isWindowsTail: false);
        try
        {
            await finalDelayEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            module.Stop();
            releaseFinalDelay.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(5, probe.SshCalls);
            Assert.Equal(0, probe.OnlineCheckCalls);
        }
        finally
        {
            module.Stop();
            releaseFinalDelay.TrySetResult();
            try { await run.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { }
        }
    }

    private static PingModule CreateOfflineModule() => new(
        syncContext: null,
        new RecordingProbe
        {
            PingHandler = (_, _, _) => Task.FromResult<PingProbeReply?>(
                new PingProbeReply(IPStatus.TimedOut, RoundtripTime: 0)),
        });

    private sealed class RdpSshRaceProbe : IPingProbe
    {
        private int _enteredCount;
        private int _sshCalls;
        private int _rdpCalls;

        public TaskCompletionSource BothEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> SshResult { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> RdpResult { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource SshCanceled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource RdpCanceled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int SshCalls => Volatile.Read(ref _sshCalls);
        public int RdpCalls => Volatile.Read(ref _rdpCalls);

        public Task<PingProbeReply?> SendPingAsync(
            string ip,
            int timeoutMs,
            TimeSpan? hardTimeout = null) =>
            Task.FromResult<PingProbeReply?>(
                new PingProbeReply(IPStatus.Success, RoundtripTime: 90));

        public Task<bool> CheckPingAsync(string ip) => Task.FromResult(true);

        public Task<bool> CheckSshPortAsync(
            string ip,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _sshCalls);
            SignalEntered();
            return AwaitResultAsync(SshResult.Task, SshCanceled, cancellationToken);
        }

        public Task<bool> CheckRdpPortAsync(
            string ip,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _rdpCalls);
            SignalEntered();
            return AwaitResultAsync(RdpResult.Task, RdpCanceled, cancellationToken);
        }

        private void SignalEntered()
        {
            if (Interlocked.Increment(ref _enteredCount) >= 2)
            {
                BothEntered.TrySetResult();
            }
        }

        private static async Task<bool> AwaitResultAsync(
            Task<bool> result,
            TaskCompletionSource canceled,
            CancellationToken cancellationToken)
        {
            try
            {
                return await result.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                canceled.TrySetResult();
                throw;
            }
        }
    }

    private sealed class GatedPortProbe : IPingProbe
    {
        public TaskCompletionSource SshProbeEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> SshProbeResult { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<PingProbeReply?> SendPingAsync(
            string ip,
            int timeoutMs,
            TimeSpan? hardTimeout = null)
        {
            Assert.Equal("192.0.2.10", ip);
            Assert.Equal(1500, timeoutMs);
            Assert.Equal(TimeSpan.FromMilliseconds(2000), hardTimeout);
            return Task.FromResult<PingProbeReply?>(
                new PingProbeReply(IPStatus.Success, RoundtripTime: 42));
        }

        public Task<bool> CheckSshPortAsync(
            string ip,
            CancellationToken cancellationToken = default)
        {
            Assert.Equal("192.0.2.10", ip);
            SshProbeEntered.TrySetResult();
            return SshProbeResult.Task;
        }

        public Task<bool> CheckRdpPortAsync(
            string ip,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("RDP probe should not run for an SSH tail.");

        public Task<bool> CheckPingAsync(string ip) =>
            throw new InvalidOperationException("Online recheck should not run after a successful port probe.");
    }

    private sealed class GatedOnlineRecheckProbe : IPingProbe
    {
        public TaskCompletionSource OnlineRecheckEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> OnlineRecheckResult { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int SshProbeCalls { get; private set; }

        public Task<PingProbeReply?> SendPingAsync(
            string ip,
            int timeoutMs,
            TimeSpan? hardTimeout = null) =>
            Task.FromResult<PingProbeReply?>(
                new PingProbeReply(IPStatus.Success, RoundtripTime: 52));

        public Task<bool> CheckSshPortAsync(
            string ip,
            CancellationToken cancellationToken = default)
        {
            SshProbeCalls++;
            return Task.FromResult(false);
        }

        public Task<bool> CheckRdpPortAsync(
            string ip,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("RDP probe should not run for an SSH tail.");

        public Task<bool> CheckPingAsync(string ip)
        {
            Assert.Equal(5, SshProbeCalls);
            OnlineRecheckEntered.TrySetResult();
            return OnlineRecheckResult.Task;
        }
    }

    private sealed class RecordingProbe : IPingProbe
    {
        public Func<string, int, TimeSpan?, Task<PingProbeReply?>> PingHandler { get; set; } =
            (_, _, _) => Task.FromResult<PingProbeReply?>(
                new PingProbeReply(IPStatus.Success, RoundtripTime: 1));

        public Func<string, Task<bool>> OnlineHandler { get; set; } =
            _ => Task.FromResult(true);

        public Func<string, Task<bool>> SshHandler { get; set; } =
            _ => Task.FromResult(true);

        public Func<string, Task<bool>> RdpHandler { get; set; } =
            _ => Task.FromResult(true);

        public int PingCalls { get; private set; }
        public int OnlineCheckCalls { get; private set; }
        public int SshCalls { get; private set; }
        public int RdpCalls { get; private set; }
        public TimeSpan? LastHardTimeout { get; private set; }

        public Task<PingProbeReply?> SendPingAsync(
            string ip,
            int timeoutMs,
            TimeSpan? hardTimeout = null)
        {
            PingCalls++;
            LastHardTimeout = hardTimeout;
            return PingHandler(ip, timeoutMs, hardTimeout);
        }

        public Task<bool> CheckPingAsync(string ip)
        {
            OnlineCheckCalls++;
            return OnlineHandler(ip);
        }

        public Task<bool> CheckSshPortAsync(
            string ip,
            CancellationToken cancellationToken = default)
        {
            SshCalls++;
            return SshHandler(ip);
        }

        public Task<bool> CheckRdpPortAsync(
            string ip,
            CancellationToken cancellationToken = default)
        {
            RdpCalls++;
            return RdpHandler(ip);
        }
    }

    private sealed class GatedReadyMonitorPingProbe : IPingProbe
    {
        private int _pingCalls;

        public TaskCompletionSource ReadyPingEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<PingProbeReply?> ReadyPingResult { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<PingProbeReply?> SendPingAsync(
            string ip,
            int timeoutMs,
            TimeSpan? hardTimeout = null)
        {
            if (Interlocked.Increment(ref _pingCalls) == 1)
            {
                return Task.FromResult<PingProbeReply?>(
                    new PingProbeReply(IPStatus.Success, RoundtripTime: 64));
            }

            ReadyPingEntered.TrySetResult();
            return ReadyPingResult.Task;
        }

        public Task<bool> CheckPingAsync(string ip) => Task.FromResult(true);
        public Task<bool> CheckSshPortAsync(
            string ip,
            CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<bool> CheckRdpPortAsync(
            string ip,
            CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class TimerPendingProbe : IPingProbe
    {
        public List<string> PingIps { get; } = new();

        public Task<PingProbeReply?> SendPingAsync(
            string ip,
            int timeoutMs,
            TimeSpan? hardTimeout = null)
        {
            PingIps.Add(ip);
            return Task.FromResult<PingProbeReply?>(null);
        }

        public Task<bool> CheckPingAsync(string ip) => Task.FromResult(false);
        public Task<bool> CheckSshPortAsync(
            string ip,
            CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task<bool> CheckRdpPortAsync(
            string ip,
            CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class QueuedSynchronizationContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _work = new();

        public int PendingCount
        {
            get
            {
                lock (_work) return _work.Count;
            }
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_work) _work.Enqueue((d, state));
        }

        public void RunNext()
        {
            (SendOrPostCallback Callback, object? State) work;
            lock (_work) work = _work.Dequeue();
            work.Callback(work.State);
        }
    }

    private sealed class GatedOldInitialProbe : IPingProbe
    {
        private int _pingCalls;

        public TaskCompletionSource OldInitialEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<PingProbeReply?> OldInitialResult { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<PingProbeReply?> SendPingAsync(
            string ip,
            int timeoutMs,
            TimeSpan? hardTimeout = null)
        {
            if (Interlocked.Increment(ref _pingCalls) == 1)
            {
                OldInitialEntered.TrySetResult();
                return OldInitialResult.Task;
            }

            Assert.Equal("192.0.2.71", ip);
            return Task.FromResult<PingProbeReply?>(
                new PingProbeReply(IPStatus.Success, RoundtripTime: 71));
        }

        public Task<bool> CheckPingAsync(string ip) => Task.FromResult(true);
        public Task<bool> CheckSshPortAsync(
            string ip,
            CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<bool> CheckRdpPortAsync(
            string ip,
            CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class GatedOldReadyPortProbe : IPingProbe
    {
        private int _pingCalls;
        private int _sshCalls;

        public TaskCompletionSource OldReadyPortEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> OldReadyPortResult { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource NewReadyPingEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<PingProbeReply?> NewReadyPingResult { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int PingCalls => Volatile.Read(ref _pingCalls);

        public Task<PingProbeReply?> SendPingAsync(
            string ip,
            int timeoutMs,
            TimeSpan? hardTimeout = null)
        {
            var call = Interlocked.Increment(ref _pingCalls);
            if (call == 4)
            {
                NewReadyPingEntered.TrySetResult();
                return NewReadyPingResult.Task;
            }

            var roundtripTime = call switch
            {
                1 => 65,
                2 => 65,
                _ => 66,
            };
            return Task.FromResult<PingProbeReply?>(
                new PingProbeReply(IPStatus.Success, roundtripTime));
        }

        public Task<bool> CheckPingAsync(string ip) => Task.FromResult(true);

        public Task<bool> CheckSshPortAsync(
            string ip,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _sshCalls) == 2)
            {
                OldReadyPortEntered.TrySetResult();
                return OldReadyPortResult.Task;
            }

            return Task.FromResult(true);
        }

        public Task<bool> CheckRdpPortAsync(
            string ip,
            CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

}
