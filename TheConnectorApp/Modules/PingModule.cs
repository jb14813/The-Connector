using System.Net.NetworkInformation;
using TheConnectorApp.Services;

namespace TheConnectorApp.Modules;

/// <summary>
/// Owns the ping loop lifecycle, port readiness checks, and ready monitor.
/// Reports results via events. No UI references.
/// </summary>
internal sealed class PingModule : IDisposable
{
    private readonly SynchronizationContext? _syncContext;
    private readonly IPingProbe _probe;
    private readonly Func<TimeSpan, Task> _delay;
    private readonly TimeProvider _clock;
    private System.Threading.ITimer? _pingTimer;
    private System.Threading.ITimer? _readyMonitorTimer;
    private int _pingOperationCounter;
    private int _activePingId;
    private int _pingTickRunCounter;
    private int _activePingTickRunId;
    private string? _targetIp;
    private bool _isWindowsTail;
    private int _readyMonitorGeneration;
    private int _readyMonitorRunCounter;
    private int _activeReadyMonitorRunId;
    private bool _disposed;

    private sealed class PingTimerState
    {
        public PingTimerState(int pingId) => PingId = pingId;

        public int PingId { get; }
        public System.Threading.ITimer? Timer { get; set; }
    }

    public PingModule(SynchronizationContext? syncContext)
        : this(syncContext, new SystemPingProbe(), delay: null)
    {
    }

    internal PingModule(
        SynchronizationContext? syncContext,
        IPingProbe probe,
        Func<TimeSpan, Task>? delay = null,
        TimeProvider? clock = null)
    {
        _syncContext = syncContext;
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _delay = delay ?? (duration => Task.Delay(duration));
        _clock = clock ?? TimeProvider.System;
    }

    // ── State ───────────────────────────────────────────────────────

    public bool IsPinging { get; private set; }
    public bool OnlineButNotReady { get; private set; }
    public bool IsReady { get; private set; }
    public bool IsWindowsTail => _isWindowsTail;
    public long? LastPingMs { get; private set; }
    /// <summary>Tab slug for log correlation. Set by ConnectionContext when tail binds.</summary>
    public string? TabSlug { get; set; }

    // ── Events ──────────────────────────────────────────────────────

    /// <summary>Host is reachable and port is open. Coordinator should transition to Ready.</summary>
    public event Action? PingSucceeded;

    /// <summary>Ping loop failed or host unreachable.</summary>
    public event Action<string>? PingFailed;

    /// <summary>Ready monitor detected loss of readiness.</summary>
    public event Action<bool>? ReadyLost; // bool = onlineButNotReady

    /// <summary>
    /// Host responded to ping but port check hasn't confirmed open yet — the
    /// "Online!" phase between ping-reply and Ready. Coordinator subscribers
    /// should publish a fresh snapshot so button visibility reflects this
    /// intermediate state. Without this event, routerVis stays frozen at
    /// the pre-ping value until PingSucceeded fires a transition (which can
    /// be many seconds later while the port is being probed).
    /// Regression from the v6 PingModule extraction — the pre-refactor code
    /// called UpdateSessionButtons() directly after _onlineButNotReady=true;
    /// this event restores equivalent plumbing through the module boundary.
    /// </summary>
    public event Action? OnlineButNotReadyEntered;

    /// <summary>Ping RTT changed (null = no response).</summary>
    public event Action<long?>? PingTimeChanged;

    /// <summary>
    /// A successful ICMP reply from the current ping operation. Unlike
    /// PingTimeChanged, this never represents UI reset/null state or a port
    /// result; application-level observers can safely treat it as real
    /// reachability evidence without influencing this tab's state machine.
    /// </summary>
    public event Action<string, long>? PingReplyObserved;

    /// <summary>Working animation should start with given prefix.</summary>
    public event Action<string>? WorkingAnimationRequested;

    /// <summary>Working animation should stop.</summary>
    public event Action? WorkingAnimationStopped;

    /// <summary>Status text changed (text, kind). Form1 maps StatusKind to presentation color.</summary>
    public event Action<string, StatusKind>? StatusChanged;

    // ── Public API ──────────────────────────────────────────────────

    public Task Start(string targetIp, bool isWindowsTail)
    {
        StopTimers();

        if (string.IsNullOrWhiteSpace(targetIp))
        {
            SetFailure("Could not start ping: no IP for that tail.");
            return Task.CompletedTask;
        }

        _targetIp = targetIp;
        _isWindowsTail = isWindowsTail;
        OnlineButNotReady = false;
        IsReady = false;
        LastPingMs = null;
        IsPinging = true;
        _activePingId = Interlocked.Increment(ref _pingOperationCounter);

        RaisePingTimeChanged(null);
        WorkingAnimationRequested?.Invoke("Working");

        var pingId = _activePingId;
        var task = RunInitialPingAsync(pingId);
        _ = task.ContinueWith(t => NetLog.Error(NetLogCategory.Ping, TabSlug, "initial.fail",
                "PingModule initial ping failed", t.Exception?.InnerException),
                           TaskContinuationOptions.OnlyOnFaulted);
        return task;
    }

    public void Stop()
    {
        StopTimers();
        WorkingAnimationStopped?.Invoke();
        IsPinging = false;
        IsReady = false;
        OnlineButNotReady = false;
        _activePingId = 0;
        _targetIp = null;
        LastPingMs = null;
        RaisePingTimeChanged(null);
    }

    public void Reset()
    {
        Stop();
    }

    /// <summary>Start ready monitor (called after SSH connects to keep ping display live).</summary>
    public void StartReadyMonitor()
    {
        // Every caller reaches this boundary only after readiness has been
        // established (successful ping/port check, SSH connect/reconnect, or
        // RDP launch). Recovery deliberately clears IsReady while transport is
        // down but preserves _targetIp, so the replacement monitor must restore
        // readiness before its first tick or that tick immediately stops itself.
        IsReady = true;
        var generation = Interlocked.Increment(ref _readyMonitorGeneration);
        _readyMonitorActive = true;
        _consecutiveReadyPingMisses = 0; // fresh monitor starts with no accumulated misses
        Interlocked.Exchange(ref _activeReadyMonitorRunId, 0);
        _readyMonitorTimer?.Dispose();
        _readyMonitorTimer = _clock.CreateTimer(
            callback: ReadyMonitorTick,
            state: generation,
            dueTime: TimeSpan.FromSeconds(5),
            period: TimeSpan.FromSeconds(5));
    }

    /// <summary>Stop ready monitor.</summary>
    public void StopReadyMonitor()
    {
        _readyMonitorActive = false;
        Interlocked.Increment(ref _readyMonitorGeneration);
        _readyMonitorTimer?.Dispose();
        _readyMonitorTimer = null;
        Interlocked.Exchange(ref _activeReadyMonitorRunId, 0);
    }

    /// <summary>
    /// Clear IsReady and OnlineButNotReady without clearing _targetIp.
    /// Used by the Recovering phase handler — _targetIp must be preserved
    /// for auto-recovery's subsequent StartReadyMonitor call.
    /// </summary>
    public void ClearReadyState()
    {
        IsReady = false;
        OnlineButNotReady = false;
        IsPinging = false;
        _activePingId = 0;
        LastPingMs = null;
        RaisePingTimeChanged(null);
    }

    /// <summary>Restart ping sweep (called when ready is lost).</summary>
    public Task RestartPingSweep(bool onlineButNotReady)
    {
        StopReadyMonitor();
        // Track whether this call is re-entering the "online but not ready"
        // state from a prior non-online state so we know whether to signal
        // the transition to subscribers.
        bool transitionedToOnlineButNotReady = onlineButNotReady && !OnlineButNotReady;
        OnlineButNotReady = onlineButNotReady;
        IsReady = false;
        IsPinging = true;
        _activePingId = Interlocked.Increment(ref _pingOperationCounter);

        RaisePingTimeChanged(null);
        WorkingAnimationRequested?.Invoke("Working");

        // Fire BEFORE the async ping kickoff. RunInitialPingAsync can run
        // synchronously up to its first real await — if _targetIp is unset,
        // it calls SetFailure synchronously, which resets OnlineButNotReady
        // to false. Firing the event after that race would publish stale
        // state to subscribers. The transition is already captured in
        // transitionedToOnlineButNotReady above, so the event reflects the
        // logical transition regardless of what the async path does next.
        if (transitionedToOnlineButNotReady)
        {
            OnlineButNotReadyEntered?.Invoke();
        }

        var pingId = _activePingId;
        var task = RunInitialPingAsync(pingId);
        _ = task.ContinueWith(t => NetLog.Error(NetLogCategory.Ping, TabSlug, "sweep.fail",
                "PingModule ping sweep failed", t.Exception?.InnerException),
                           TaskContinuationOptions.OnlyOnFaulted);
        return task;
    }

    // ── Static helpers (moved from Form1, keep public for existing tests) ──

    public static bool ShouldRestartAfterPing(bool isConnected, bool pingSucceeded) =>
        !pingSucceeded && !isConnected;

    public static bool ShouldRestartAfterPort(bool isConnected, bool portReady) =>
        !portReady && !isConnected;

    // ── Private: Ping loop ──────────────────────────────────────────

    private bool IsCurrentPing(int pingId) => IsPinging && _activePingId == pingId;

    private async Task RunInitialPingAsync(int pingId)
    {
        var status = await InvokePingAttemptAsync(pingId);
        if (status == "Pending" && IsCurrentPing(pingId))
        {
            _pingTimer?.Dispose();
            var timerState = new PingTimerState(pingId);
            var timer = _clock.CreateTimer(
                callback: PingTimerTick,
                state: timerState,
                dueTime: TimeSpan.FromSeconds(1),
                period: TimeSpan.FromSeconds(1));
            timerState.Timer = timer;
            _pingTimer = timer;
        }
    }

    private async Task<string> InvokePingAttemptAsync(int pingId)
    {
        if (!IsCurrentPing(pingId)) return "Cancelled";
        var ip = _targetIp;
        if (string.IsNullOrWhiteSpace(ip))
        {
            SetFailure("Could not start ping: no target selected.");
            return "StartFailure";
        }

        try
        {
            var reply = await _probe.SendPingAsync(
                ip,
                timeoutMs: 1500,
                hardTimeout: TimeSpan.FromMilliseconds(2000));
            if (!IsCurrentPing(pingId)) return "Cancelled";
            if (reply is null)
            {
                RaisePingTimeChanged(null);
                return "Pending";
            }

            if (!IsCurrentPing(pingId)) return "Cancelled";

            if (reply.Value.Status == IPStatus.Success)
            {
                RaisePingTimeChanged(reply.Value.RoundtripTime);
                LastPingMs = reply.Value.RoundtripTime;
                RaisePingReplyObserved(ip, reply.Value.RoundtripTime);
                await HandlePingSuccessAsync(pingId);
                return "Success";
            }

            RaisePingTimeChanged(null);
            return "Pending";
        }
        catch (Exception ex)
        {
            NetLog.Error(NetLogCategory.Ping, TabSlug, "attempt.exception",
                "Ping exception (treating as pending)", ex);
            if (!IsCurrentPing(pingId)) return "Cancelled";
            RaisePingTimeChanged(null);
            return "Pending";
        }
    }

    private void PingTimerTick(object? state)
    {
        if (state is not PingTimerState timerState) return;
        var pingId = timerState.PingId;
        PostToUi(() =>
        {
            if (_disposed || !IsCurrentPing(pingId)) return;
            var runId = Interlocked.Increment(ref _pingTickRunCounter);
            if (Interlocked.CompareExchange(ref _activePingTickRunId, runId, 0) != 0) return;
            _ = PingAndContinueAsync(pingId, runId, timerState.Timer)
                .ContinueWith(t => NetLog.Error(NetLogCategory.Ping, TabSlug, "tick.fail",
                    "PingModule tick failed", t.Exception?.InnerException),
                               TaskContinuationOptions.OnlyOnFaulted);
        });
    }

    private async Task PingAndContinueAsync(
        int pingId,
        int runId,
        System.Threading.ITimer? timer)
    {
        try
        {
            if (!IsCurrentPing(pingId)) return;
            timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); // pause this run's timer
            var status = await InvokePingAttemptAsync(pingId);
            if (status == "Pending" && IsCurrentPing(pingId))
            {
                timer?.Change(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)); // resume this run's timer
            }
        }
        finally
        {
            Interlocked.CompareExchange(ref _activePingTickRunId, 0, runId);
        }
    }

    private async Task HandlePingSuccessAsync(int pingId)
    {
        if (!IsCurrentPing(pingId)) return;

        WorkingAnimationStopped?.Invoke();
        var ip = _targetIp;
        if (string.IsNullOrWhiteSpace(ip))
        {
            SetFailure("Could not verify SSH: no target.");
            return;
        }

        OnlineButNotReady = true;
        // Signal the transition so ConnectionContext can publish a fresh
        // coordinator snapshot → Form1.UpdateSessionButtons picks up the
        // new state → router button becomes visible during "Online!" phase.
        OnlineButNotReadyEntered?.Invoke();

        const int maxAttempts = 5;
        const int maxOuterCycles = 60; // cap total retry to ~5 minutes
        int consecutiveOfflineChecks = 0;
        int outerCycle = 0;
        while (IsCurrentPing(pingId) && outerCycle++ < maxOuterCycles)
        {
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                if (!IsCurrentPing(pingId)) return;
                var dots = new[] { ".", "..", "..." }[attempt % 3];

                if (_isWindowsTail)
                {
                    StatusChanged?.Invoke(
                        $"Online! Checking connection{dots}",
                        StatusKind.CheckingRdp);
                    bool? detectedWindowsTail = await CheckRdpOrSshPortAsync(ip);
                    if (!IsCurrentPing(pingId)) return;
                    if (detectedWindowsTail.HasValue)
                    {
                        _isWindowsTail = detectedWindowsTail.Value;
                        SetSuccess();
                        return;
                    }
                }
                else
                {
                    StatusChanged?.Invoke($"Online! Checking SSH{dots}", StatusKind.CheckingSsh);
                    bool portOk = await _probe.CheckSshPortAsync(ip);
                    if (!IsCurrentPing(pingId)) return;
                    if (portOk)
                    {
                        SetSuccess();
                        return;
                    }
                }

                await _delay(TimeSpan.FromMilliseconds(800));
                if (!IsCurrentPing(pingId)) return;
            }

            var stillOnline = await _probe.CheckPingAsync(ip);
            if (!IsCurrentPing(pingId)) return;
            if (!stillOnline)
            {
                consecutiveOfflineChecks++;
                if (consecutiveOfflineChecks >= 2)
                {
                    SetFailure("Could not start ping: host unreachable.");
                    return;
                }
                StatusChanged?.Invoke("Waiting for host...", StatusKind.Info);
                continue;
            }
            else
            {
                consecutiveOfflineChecks = 0;
            }
        }

        // Exhausted outer retry cap — host is online but port never opened
        if (IsCurrentPing(pingId))
        {
            SetFailure(_isWindowsTail
                ? "Timed out waiting for RDP or SSH port."
                : "Timed out waiting for SSH port.");
        }
    }

    private async Task<bool?> CheckRdpOrSshPortAsync(string ip)
    {
        using var raceCancellation = new CancellationTokenSource();
        Task<bool> rdpTask = _probe.CheckRdpPortAsync(ip, raceCancellation.Token);
        Task<bool> sshTask = _probe.CheckSshPortAsync(ip, raceCancellation.Token);

        try
        {
            Task<bool> firstTask = await Task.WhenAny(rdpTask, sshTask);
            if (await firstTask)
            {
                return ReferenceEquals(firstTask, rdpTask);
            }

            Task<bool> remainingTask = ReferenceEquals(firstTask, rdpTask)
                ? sshTask
                : rdpTask;
            if (await remainingTask)
            {
                return ReferenceEquals(remainingTask, rdpTask);
            }

            return null;
        }
        finally
        {
            raceCancellation.Cancel();
            try
            {
                await Task.WhenAll(rdpTask, sshTask);
            }
            catch (OperationCanceledException) when (raceCancellation.IsCancellationRequested)
            {
                // The successful probe ended this attempt; the losing probe was canceled.
            }
        }
    }

    private void SetSuccess()
    {
        WorkingAnimationStopped?.Invoke();
        StopTimers();
        IsReady = true;
        OnlineButNotReady = false;
        IsPinging = false;
        _activePingId = 0;
        RaisePingTimeChanged(LastPingMs);
        PingSucceeded?.Invoke();
    }

    private void SetFailure(string message)
    {
        WorkingAnimationStopped?.Invoke();
        StopTimers();
        IsReady = false;
        IsPinging = false;
        OnlineButNotReady = false;
        _activePingId = 0;
        LastPingMs = null;
        RaisePingTimeChanged(null);
        PingFailed?.Invoke(message);
    }

    // ── Private: Ready monitor ──────────────────────────────────────

    /// <summary>
    /// External check provided by the coordinator to determine if SSH/RDP is connected.
    /// When connected, ready monitor skips restart logic (matches original Form1 behavior
    /// which called ShouldRestartReadyMonitorAfterPing(_sshManager.IsConnected, ...)).
    /// </summary>
    private Func<bool>? _isConnectedCheck;

    /// <summary>Check if SSH/RDP is currently connecting (avoids ready monitor interference during connect).</summary>
    private Func<bool>? _isConnectingCheck;

    /// <summary>Set the connecting-state check delegate. Called by Form1 at wiring time.</summary>
    public void SetConnectingCheck(Func<bool> check) => _isConnectingCheck = check;

    /// <summary>Set the connection-state check delegate. Called by the coordinator at wiring time.</summary>
    public void SetConnectionCheck(Func<bool> isConnectedCheck)
    {
        _isConnectedCheck = isConnectedCheck;
    }

    private bool _readyMonitorActive;

    // A single slow/timed-out ping under high latency should not blank the ping
    // readout — only blank after this many consecutive misses so the display
    // doesn't flicker on a healthy-but-slow link.
    private const int PingBlankAfterConsecutiveMisses = 2;
    // Ready-monitor ping timeout (ms). Generous so a high-but-alive RTT registers
    // as a real reading instead of a miss. Was 1000 — too tight for satellite/
    // cellular aircraft links, which made the ping number vanish on every slow reply.
    private const int ReadyMonitorPingTimeoutMs = 3000;
    private int _consecutiveReadyPingMisses;

    // Increment the consecutive-miss counter and blank the ping readout only once
    // it crosses the threshold (hysteresis). Below the threshold the last value
    // stays on screen so a single high-latency hiccup doesn't flicker it away.
    private void BlankPingAfterConsecutiveMisses()
    {
        _consecutiveReadyPingMisses++;
        if (_consecutiveReadyPingMisses >= PingBlankAfterConsecutiveMisses)
            RaisePingTimeChanged(null);
    }

    private void ReadyMonitorTick(object? state)
    {
        var generation = state is int value
            ? value
            : Volatile.Read(ref _readyMonitorGeneration);
        PostToUi(() =>
        {
            if (_disposed || !IsCurrentReadyMonitor(generation)) return;
            _ = ReadyMonitorTickAsync(generation)
                .ContinueWith(t => NetLog.Error(NetLogCategory.Ping, TabSlug, "ready.tick.fail",
                    "ReadyMonitor tick failed", t.Exception?.InnerException),
                               TaskContinuationOptions.OnlyOnFaulted);
        });
    }

    private bool IsCurrentReadyMonitor(int generation) =>
        _readyMonitorActive && Volatile.Read(ref _readyMonitorGeneration) == generation;

    private async Task ReadyMonitorTickAsync(int generation)
    {
        if (!IsCurrentReadyMonitor(generation)) return;
        var runId = Interlocked.Increment(ref _readyMonitorRunCounter);
        if (Interlocked.CompareExchange(ref _activeReadyMonitorRunId, runId, 0) != 0) return;
        try
        {
            if (!IsCurrentReadyMonitor(generation)) return;
            if (IsPinging) return;
            // Skip if SSH/RDP connect is in progress (matches original Form1.Ping.cs:305 guard)
            if (_isConnectingCheck?.Invoke() ?? false) return;
            bool isConnected = _isConnectedCheck?.Invoke() ?? false;

            var ip = _targetIp;
            if (!IsReady || string.IsNullOrWhiteSpace(ip))
            {
                StopReadyMonitor();
                return;
            }

            try
            {
                // Generous timeout so a high-but-alive RTT (satellite/cellular aircraft
                // links) registers as a real reading instead of a miss that blanks the readout.
                var reply = await _probe.SendPingAsync(ip, ReadyMonitorPingTimeoutMs);
                if (!IsCurrentReadyMonitor(generation)) return;
                if (reply is null || reply.Value.Status != IPStatus.Success)
                {
                    BlankPingAfterConsecutiveMisses();
                    if (!ShouldRestartAfterPing(isConnected, pingSucceeded: false)) return;
                    if (!_readyMonitorActive) return; // stopped during async gap
                    ReadyLost?.Invoke(false); // host offline
                    return;
                }
                _consecutiveReadyPingMisses = 0; // healthy reply — reset the hysteresis counter
                RaisePingTimeChanged(reply.Value.RoundtripTime);
                LastPingMs = reply.Value.RoundtripTime;
                RaisePingReplyObserved(ip, reply.Value.RoundtripTime);
                if (isConnected) return; // connected — just update ping display
            }
            catch (Exception ex)
            {
                if (!IsCurrentReadyMonitor(generation)) return;
                NetLog.Error(NetLogCategory.Ping, TabSlug, "ready.ping.exception",
                    "ReadyMonitor ping exception", ex);
                BlankPingAfterConsecutiveMisses();
                if (!ShouldRestartAfterPing(isConnected, pingSucceeded: false)) return;
                if (!_readyMonitorActive) return;
                ReadyLost?.Invoke(false);
                return;
            }

            bool portOk = _isWindowsTail
                ? await _probe.CheckRdpPortAsync(ip)
                : await _probe.CheckSshPortAsync(ip);

            if (!IsCurrentReadyMonitor(generation)) return;
            if (!ShouldRestartAfterPort(isConnected, portOk)) return;
            ReadyLost?.Invoke(true); // online but port not ready
        }
        finally
        {
            Interlocked.CompareExchange(ref _activeReadyMonitorRunId, 0, runId);
        }
    }

    internal Task RunReadyMonitorCheckForTestAsync() =>
        ReadyMonitorTickAsync(Volatile.Read(ref _readyMonitorGeneration));

    // ── Helpers ─────────────────────────────────────────────────────

    private void StopTimers()
    {
        _pingTimer?.Dispose();
        _pingTimer = null;
        Interlocked.Exchange(ref _activePingTickRunId, 0);
        StopReadyMonitor();
    }

    private void RaisePingTimeChanged(long? ms)
    {
        LastPingMs = ms;
        PingTimeChanged?.Invoke(ms);
    }

    private void RaisePingReplyObserved(string ip, long latencyMs)
    {
        try
        {
            PingReplyObserved?.Invoke(ip, latencyMs);
        }
        catch (Exception ex)
        {
            // Fleet reachability is advisory. A presentation/integration
            // subscriber must never turn a real successful ping into a retry
            // or a false Ready-lost transition for this connection context.
            NetLog.Error(NetLogCategory.Ping, TabSlug, "observer.fail",
                "Successful ping observer failed", ex);
        }
    }

    private void PostToUi(Action action)
    {
        if (_syncContext != null)
        {
            _syncContext.Post(_ =>
            {
                try { action(); }
                catch (Exception ex)
                {
                    NetLog.Error(NetLogCategory.Ping, TabSlug, "ui.callback.fail",
                        "PingModule UI callback failed", ex);
                }
            }, null);
        }
        else
        {
            action();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
