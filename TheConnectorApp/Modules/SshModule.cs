using System.Diagnostics;
using TheConnectorApp;
using TheConnectorApp.Services;

namespace TheConnectorApp.Modules;

/// <summary>
/// Owns SSH connection lifecycle, health monitoring, auto-recovery, and CCS probe.
/// Wraps SshConnectionManager — does not replace it.
/// </summary>
internal sealed class SshModule : IFtpSshContext, IDisposable
{
    private readonly SshConnectionManager _sshManager;
    private readonly CcsProbeService _ccsProbe;
    private readonly SynchronizationContext? _syncContext;
    private readonly CancellationToken _lifetimeToken;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private CancellationTokenSource? _sessionCts;
    private System.Threading.Timer? _healthTimer;
    private bool _sshActive;
    private bool _autoRecovering;
    private bool _isConnecting;
    private int _ccsRefreshRunning;
    private volatile bool _disposed;
    private int _sessionGeneration;
    private TunnelPorts? _lastKnownPorts;
    private string? _savedTargetIp;
    private string? _savedUsername;
    private string? _savedPassword;

    // Test seams. Production defaults: real wall clock + the static
    // PingService.CheckPingAsync. Tests override these BEFORE calling
    // StartAutoRecovery so they can avoid real ping/network and drive
    // backoff delays through FakeTimeProvider. Mirrors the same pattern
    // already used in IpcSession (TimeProvider injection).
    internal TimeProvider _clock = TimeProvider.System;
    internal Func<string, Task<bool>> _pingFunc = PingService.CheckPingAsync;
    internal Func<string, string, string, Task<SshConnectResult>>? ConnectTransportAsyncForTest { get; set; }
    internal Func<Task>? DisconnectTransportAsyncForTest { get; set; }
    internal Func<
        TunnelPorts,
        bool,
        string?,
        CancellationToken,
        Task<(bool SftpAvailable, bool FtpAvailable)>>?
        ProbeCcsAvailabilityAsyncForTest { get; set; }
    internal Action? BeforeCcsRefreshGenerationCaptureForTest { get; set; }

    // Recovery heartbeat infrastructure (Task 12).
    //
    // Concurrency model: Start and Stop are called only from the recovery
    // loop's awaiter thread (top-of-try and finally of RunAutoRecoveryAsync).
    // The timer callback (RecoveryHeartbeatTick) runs on a thread pool thread
    // or — under FakeTimeProvider — synchronously on the test thread that
    // called Advance. Dispose can be called from any thread (typically the UI
    // thread, on app shutdown).
    //
    // Two race classes are explicitly handled:
    //   1. Stop-races-with-in-flight-Tick. ITimer.Dispose() does not wait for
    //      queued callbacks; a Tick may run after Stop has nulled out state.
    //      Atomic Volatile.Read of _recoveryStartedUtcTicks against the 0
    //      sentinel handles the timestamp-cleared case.
    //   2. Stale-callback-from-prior-cycle. A callback queued under
    //      generation N that runs after a Stop/Start cycle would observe the
    //      new cycle's timestamp. The captured-generation token in `state`
    //      against the live _recoveryGeneration counter handles this —
    //      mismatched callbacks drop.
    //
    // long is used for ticks (atomic on 64-bit aligned reads) instead of an
    // earlier DateTime? (16 bytes, not torn-read safe).

    // 0 = "not started" sentinel. long is atomic on .NET (64-bit aligned
    // reads/writes via Volatile.Read/Write). Replaces an earlier DateTime?
    // field whose 16-byte nullable struct is not torn-read safe under
    // concurrent Stop/Tick.
    private long _recoveryStartedUtcTicks;

    // Generation token bumped each Start AND each Stop. The current
    // generation is captured at Start and passed as the timer's `state`
    // argument. The Tick reads `state` and short-circuits if it doesn't match
    // the live counter — so a callback queued from a disposed prior cycle
    // (whose generation no longer matches) drops silently rather than
    // emitting a heartbeat for the WRONG cycle.
    private int _recoveryGeneration;

    private System.Threading.ITimer? _recoveryHeartbeatTimer;
    // Heartbeat cadence — fires once on Start (dueTime: Zero) then every 30s.
    // Chosen as a balance between snappy UI freshness and idle-loop cost.
    private const int HeartbeatPeriodMs = 30_000;

    public SshModule(SshConnectionManager sshManager, SynchronizationContext? syncContext, CancellationToken lifetimeToken)
    {
        _sshManager = sshManager ?? throw new ArgumentNullException(nameof(sshManager));
        _ccsProbe = new CcsProbeService();
        _syncContext = syncContext;
        _lifetimeToken = lifetimeToken;
    }

    // The invariant the original inline Debug.Assert stated: UI-facing events
    // are raised on the context this module was constructed with. Scoped to
    // "an owner exists" because a headless caller passes syncContext: null and
    // PostToUi then runs inline by design — that is the only ownerless case.
    // Where an owner exists this is exactly the original check.
    [Conditional("DEBUG")]
    private void AssertOnOwningContext()
    {
        Debug.Assert(
            _syncContext is null || SynchronizationContext.Current is not null,
            "Expected UI thread");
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
                    NetLog.Error(NetLogCategory.Ssh, _sshManager.TabSlug, "ui.callback.fail",
                        "SshModule UI callback failed", ex);
                }
            }, null);
        }
        else
        {
            action();
        }
    }

    private void QueueTransportDisconnect(string reason)
    {
        try
        {
            var task = DisconnectTransportAsyncForTest?.Invoke()
                ?? _sshManager.DisconnectInBackgroundAsync();
            _ = task.ContinueWith(t => NetLog.Error(NetLogCategory.Ssh, _sshManager.TabSlug,
                    "disconnect.background.fail",
                    $"Background SSH disconnect failed during {reason}",
                    t.Exception?.InnerException ?? t.Exception),
                TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (Exception ex)
        {
            NetLog.Error(NetLogCategory.Ssh, _sshManager.TabSlug,
                "disconnect.queue.fail",
                $"Failed to queue SSH disconnect during {reason}", ex);
        }
    }

    private async Task DisconnectTransportForRollbackAsync()
    {
        try
        {
            var testDisconnect = DisconnectTransportAsyncForTest;
            if (testDisconnect is not null)
            {
                await testDisconnect();
                return;
            }

            await Task.Run(
                () => { try { _sshManager.Disconnect(); } catch { } },
                CancellationToken.None);
        }
        catch
        {
            // Rollback is best-effort and must not replace the setup failure
            // that explains why the newly connected session was rejected.
        }
    }

    // ── Events ─────────────────────────────────────────────────────

    public event Action? Connected;
    public event Action<string>? ConnectionFailed;
    public event Action? ConnectionLost;
    public event Action<bool, bool>? CcsAvailabilityChanged;
    public event Action? RecoveryEnded;

    /// <summary>
    /// Fires once immediately when the recovery loop enters Recovering, and then
    /// every 30 s thereafter. Carries elapsed time since the loop entered. Stops
    /// firing the moment the loop exits — success, cancellation, or disposal.
    /// AppCoordinator subscribes and re-raises as SessionHeartbeat for any future
    /// UI consumer (e.g. a "reconnecting for X min" tooltip).
    /// </summary>
    public event Action<TimeSpan>? RecoveryHeartbeat;

    // ── Properties ─────────────────────────────────────────────────

    public bool IsConnected => _sshManager.IsConnected;
    public bool IsActive => _sshActive;
    public bool IsConnecting => _isConnecting;
    public bool IsAutoRecovering => _autoRecovering;
    /// <summary>Tab slug inherited from the underlying SshConnectionManager so
    /// sibling modules (FtpModule, ConnectionContext) can tag their log records
    /// with the same per-tab identifier without holding the context directly.</summary>
    public string? TabSlug => _sshManager.TabSlug;
    public bool CcsSftpAvailable => _ccsProbe.SftpAvailable;
    public bool CcsFtpAvailable => _ccsProbe.FtpAvailable;
    public CancellationToken SessionToken => _sessionCts?.Token ?? CancellationToken.None;

    // ── Public API ─────────────────────────────────────────────────

    public async Task ConnectAsync(string targetIp, string username, string password)
    {
        var gen = Volatile.Read(ref _sessionGeneration);
        if (_disposed) return;

        await _connectGate.WaitAsync();
        try
        {
            // Calls admitted before Disconnect/Dispose may have waited behind
            // an older connect. They belong to the old lifecycle and must not
            // start transport work after the gate becomes available.
            if (_disposed || Volatile.Read(ref _sessionGeneration) != gen) return;

            _isConnecting = true;
            _savedTargetIp = targetIp;
            _savedUsername = username;
            _savedPassword = password;

            // Close the check-to-assignment window: if Disconnect/Dispose
            // interleaved above, remove the just-written credentials before
            // any transport call starts. If it happens after this check, that
            // lifecycle path clears them itself.
            if (_disposed || Volatile.Read(ref _sessionGeneration) != gen)
            {
                _savedTargetIp = null;
                _savedUsername = null;
                _savedPassword = null;
                _isConnecting = false;
                return;
            }

            try
            {
                _sessionCts?.Cancel();
                _sessionCts?.Dispose();
                _sessionCts = null;

                var result = await (ConnectTransportAsyncForTest?.Invoke(targetIp, username, password)
                    ?? _sshManager.ConnectAsync(targetIp, username, password));

                // Failure completions need the same lifecycle gate as success.
                // Otherwise a connect rejected after tail switch/tab close raises
                // a stale ConnectionFailed message against the replacement UI.
                if (_disposed || Volatile.Read(ref _sessionGeneration) != gen)
                {
                    if (result.Success)
                        QueueTransportDisconnect("stale-connect");
                    return;
                }

                if (result.Success)
                {
                    var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
                    var healthTimer = new System.Threading.Timer(HealthTimerCallback, null,
                        TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
                    _sessionCts = sessionCts;
                    _sshActive = true;

                    _healthTimer?.Dispose();
                    _healthTimer = healthTimer;

                    // If teardown interleaved with publication, clean up the
                    // state this attempt just created before the gate admits a
                    // replacement attempt.
                    if (_disposed || Volatile.Read(ref _sessionGeneration) != gen)
                    {
                        try { healthTimer.Dispose(); } catch { }
                        try { sessionCts.Cancel(); } catch (ObjectDisposedException) { }
                        try { sessionCts.Dispose(); } catch { }
                        if (ReferenceEquals(_healthTimer, healthTimer)) _healthTimer = null;
                        if (ReferenceEquals(_sessionCts, sessionCts)) _sessionCts = null;
                        _sshActive = false;
                        QueueTransportDisconnect("stale-connect");
                        return;
                    }

                    // 2026-09-09 (v7.10.0): marshal onto the owning context before
                    // raising Connected. Handlers allocate the tunnel lease and touch
                    // UI state, but the transport await above resumes on a pool thread
                    // (an upstream ConfigureAwait(false) drops the captured context),
                    // so raising inline ran UI-facing handlers off the UI thread. The
                    // reconnect path in RunAutoRecoveryAsync already used this
                    // PostToUi + TaskCompletionSource idiom; the first connect now
                    // matches it. The TCS carries a setup failure back to this frame
                    // so the rollback below is unchanged.
                    var setupTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    PostToUi(() =>
                    {
                        AssertOnOwningContext();
                        try { Connected?.Invoke(); setupTcs.TrySetResult(); }
                        catch (Exception ex) { setupTcs.TrySetException(ex); }
                    });

                    try
                    {
                        await setupTcs.Task;
                    }
                    catch (Exception setupEx)
                    {
                        // Post-auth setup failed (lease allocation, endpoint creation, etc.)
                        // Rollback: disconnect the live SSH session to prevent leaked connections
                        NetLog.Error(NetLogCategory.Ssh, _sshManager.TabSlug, "postconnect.setup.fail",
                            "Post-connect setup failed, rolling back SSH session", setupEx);
                        _healthTimer?.Dispose();
                        _healthTimer = null;
                        _sshActive = false;
                        _sessionCts?.Cancel();
                        _sessionCts?.Dispose();
                        _sessionCts = null;
                        await DisconnectTransportForRollbackAsync();
                        if (_disposed || Volatile.Read(ref _sessionGeneration) != gen)
                            return;
                        PostToUi(() => ConnectionFailed?.Invoke($"Setup failed: {setupEx.Message}"));
                        return;
                    }
                }
                else
                {
                    PostToUi(() => ConnectionFailed?.Invoke(result.Error ?? "Unknown error"));
                }
            }
            catch (Exception ex)
            {
                if (_disposed || Volatile.Read(ref _sessionGeneration) != gen) return;
                PostToUi(() => ConnectionFailed?.Invoke(ex.Message));
            }
            finally
            {
                _isConnecting = false;
            }
        }
        finally
        {
            _connectGate.Release();
        }
    }

    public void Disconnect()
    {
        if (_disposed) return;
        Interlocked.Increment(ref _sessionGeneration);
        _healthTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        _healthTimer?.Dispose();
        _healthTimer = null;
        _sessionCts?.Cancel();
        _sessionCts?.Dispose();
        _sessionCts = null;
        _sshActive = false;
        _autoRecovering = false;
        _lastKnownPorts = null;
        _savedTargetIp = null;
        _savedUsername = null;
        _savedPassword = null;
        _ccsProbe.Reset();
        QueueTransportDisconnect("explicit-disconnect");
    }

    /// <summary>
    /// Updates the saved credentials used for auto-recovery reconnection.
    /// Call when the user changes credentials while connected.
    /// </summary>
    public void UpdateSavedCredentials(string username, string password)
    {
        if (_savedUsername is not null) _savedUsername = username;
        if (_savedPassword is not null) _savedPassword = password;
    }

    public void Reset()
    {
        Disconnect();
    }

    private async Task<SshConnectResult?> ReconnectSessionAsync(CancellationToken ct = default)
    {
        var gen = Volatile.Read(ref _sessionGeneration);
        try
        {
            await _connectGate.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return new SshConnectResult(false, "Cancelled");
        }

        try
        {
            // The incoming token belongs to the old session and is
            // intentionally cancelled immediately below when the successful
            // replacement session is published. From that swap onward,
            // terminal/lifecycle invalidation is represented by _disposed or
            // _sessionGeneration, not by this old token.
            if (_disposed || Volatile.Read(ref _sessionGeneration) != gen)
                return new SshConnectResult(false, "Cancelled");

            var targetIp = _savedTargetIp;
            var username = _savedUsername;
            var password = _savedPassword;
            if (targetIp is null || username is null || password is null)
                return null;

            NetLog.Info(NetLogCategory.Ssh, _sshManager.TabSlug, "reconnect.start",
                fields: new Dictionary<string, object?> { ["host"] = targetIp });
            var result = await (ConnectTransportAsyncForTest?.Invoke(targetIp, username, password)
                ?? _sshManager.ConnectAsync(targetIp, username, password));

            if (!result.Success) return result;

            if (_disposed || ct.IsCancellationRequested ||
                Volatile.Read(ref _sessionGeneration) != gen)
            {
                QueueTransportDisconnect("stale-reconnect");
                return new SshConnectResult(false, "Cancelled");
            }

            _sessionCts?.Cancel();
            _sessionCts?.Dispose();
            var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
            var healthTimer = new System.Threading.Timer(HealthTimerCallback, null,
                TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
            _sessionCts = sessionCts;
            _sshActive = true;
            _healthTimer?.Dispose();
            _healthTimer = healthTimer;

            if (_disposed || Volatile.Read(ref _sessionGeneration) != gen)
            {
                try { healthTimer.Dispose(); } catch { }
                try { sessionCts.Cancel(); } catch (ObjectDisposedException) { }
                try { sessionCts.Dispose(); } catch { }
                if (ReferenceEquals(_healthTimer, healthTimer)) _healthTimer = null;
                if (ReferenceEquals(_sessionCts, sessionCts)) _sessionCts = null;
                _sshActive = false;
                QueueTransportDisconnect("stale-reconnect");
                return new SshConnectResult(false, "Cancelled");
            }

            // Invoke Connected on UI thread but DO NOT swallow exceptions —
            // if post-connect setup fails, rollback the session. Re-check the
            // lifecycle inside the posted callback because dispatch is deferred
            // under the production WinForms synchronization context.
            var setupTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            PostToUi(() =>
            {
                if (_disposed || Volatile.Read(ref _sessionGeneration) != gen)
                {
                    setupTcs.TrySetResult();
                    return;
                }

                AssertOnOwningContext();
                try { Connected?.Invoke(); setupTcs.TrySetResult(); }
                catch (Exception ex) { setupTcs.TrySetException(ex); }
            });

            try
            {
                await setupTcs.Task;
            }
            catch (Exception setupEx)
            {
                NetLog.Error(NetLogCategory.Ssh, _sshManager.TabSlug, "recovery.postconnect.fail",
                    "Recovery post-connect setup failed, rolling back", setupEx);
                _healthTimer?.Dispose();
                _healthTimer = null;
                _sshActive = false;
                _sessionCts?.Cancel();
                _sessionCts?.Dispose();
                _sessionCts = null;
                // Rollback must run even though the recovery token may already be
                // cancelled; cancellation governs the attempt, not its cleanup.
                await DisconnectTransportForRollbackAsync();
                if (_disposed || Volatile.Read(ref _sessionGeneration) != gen)
                    return new SshConnectResult(false, "Cancelled");
                return new SshConnectResult(false, $"Setup failed: {setupEx.Message}");
            }

            if (_disposed || Volatile.Read(ref _sessionGeneration) != gen)
            {
                try { healthTimer.Dispose(); } catch { }
                try { sessionCts.Cancel(); } catch (ObjectDisposedException) { }
                try { sessionCts.Dispose(); } catch { }
                if (ReferenceEquals(_healthTimer, healthTimer)) _healthTimer = null;
                if (ReferenceEquals(_sessionCts, sessionCts)) _sessionCts = null;
                _sshActive = false;
                QueueTransportDisconnect("stale-reconnect");
                return new SshConnectResult(false, "Cancelled");
            }

            return result;
        }
        finally
        {
            _connectGate.Release();
        }
    }

    public void StartAutoRecovery(string targetIp)
    {
        if (_autoRecovering) return;
        if (_sessionCts is null) return; // module is disconnecting — don't start recovery
        _autoRecovering = true;

        var ct = _sessionCts.Token;
        _ = RunAutoRecoveryAsync(targetIp, ct)
            .ContinueWith(t => NetLog.Error(NetLogCategory.Ssh, _sshManager.TabSlug,
                "recovery.fail", "Auto-recovery failed", t.Exception?.InnerException),
                          TaskContinuationOptions.OnlyOnFaulted);
    }

    public async Task<bool> ProbeCcsSftpAsync(uint port, int timeoutMs)
    {
        var result = await _ccsProbe.ProbeSftpAsync(port, timeoutMs, _sshManager.TabSlug);
        _ccsProbe.SftpAvailable = result;
        return result;
    }

    public async Task<bool> ProbeCcsFtpAsync(uint port, int timeoutMs)
    {
        var result = await _ccsProbe.ProbeFtpAsync(port, timeoutMs, _sshManager.TabSlug);
        _ccsProbe.FtpAvailable = result;
        return result;
    }

    public void SetCcsSftpAvailable(bool value) => _ccsProbe.SftpAvailable = value;
    public void SetCcsFtpAvailable(bool value) => _ccsProbe.FtpAvailable = value;

    public async Task<(bool Success, string Error)> EnsureCcsHostKeyTrustedAsync(
        string ccsUser,
        string ccsPass,
        uint ccsSftpPort,
        SshHostKeyIdentity identity,
        string source,
        TimeSpan? timeout = null)
    {
        return await _sshManager.EnsureHostKeyTrustedOnPortAsync(
            "127.0.0.1",
            checked((int)ccsSftpPort),
            ccsUser,
            ccsPass,
            identity,
            timeout ?? TimeSpan.FromSeconds(15),
            source);
    }

    public async Task RefreshCcsAvailabilityAsync(TunnelPorts ports)
    {
        var gen = Volatile.Read(ref _sessionGeneration);
        if (_disposed) return;

        _lastKnownPorts = ports;
        if (_disposed || Volatile.Read(ref _sessionGeneration) != gen)
        {
            Interlocked.CompareExchange(ref _lastKnownPorts, null, ports);
            return;
        }

        if (!TryBeginCcsRefresh()) return;
        try
        {
            await RefreshCcsForGenerationAsync(
                ports,
                gen,
                dispatchToUi: false,
                notifyOnFailure: true,
                errorEvent: "probe.fail",
                errorMessage: "CCS probe failed");
        }
        finally
        {
            EndCcsRefresh();
        }
    }

    // ── Health Timer ───────────────────────────────────────────────

    private void HealthTimerCallback(object? state)
    {
        PostToUi(() =>
        {
            if (_disposed) return;

            if (!_sshActive)
            {
                _healthTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                return;
            }

            if (!_sshManager.IsConnected && !_autoRecovering)
            {
                // Bump _sessionGeneration FIRST, before any state reset. An
                // in-flight CCS refresh captured _sessionGeneration BEFORE
                // the loss; RefreshCcsForGenerationAsync compares that value
                // again before applying late-arriving probe results. Without
                // this bump the probe completes against an unchanged
                // generation and republishes stale CCS availability to UI
                // subscribers AFTER ConnectionLost already fired. Keeping
                // this consistent with explicit disconnect invalidates every
                // refresh started by a session that has ended.
                Interlocked.Increment(ref _sessionGeneration);

                _healthTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                _sshActive = false;
                _ccsProbe.Reset();

                _sessionCts?.Cancel();
                _sessionCts?.Dispose();
                _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);

                QueueTransportDisconnect("health-loss");
                ConnectionLost?.Invoke();
                return;
            }

            if (TryBeginCcsRefresh())
            {
                _ = RefreshCcsAsync()
                    .ContinueWith(t => NetLog.Error(NetLogCategory.Ccs, _sshManager.TabSlug,
                        "refresh.fail", "CCS refresh failed", t.Exception?.InnerException),
                                   TaskContinuationOptions.OnlyOnFaulted);
            }
        });
    }

    private async Task RefreshCcsAsync()
    {
        try
        {
            BeforeCcsRefreshGenerationCaptureForTest?.Invoke();
            // Capture the lifecycle before reading the saved ports. Teardown
            // invalidates the generation and clears the ports in that order,
            // so this cannot pair a pre-teardown port snapshot with the new
            // generation and start obsolete work.
            var gen = Volatile.Read(ref _sessionGeneration);
            var ports = Volatile.Read(ref _lastKnownPorts);
            if (ports is null) return;
            await RefreshCcsForGenerationAsync(
                ports,
                gen,
                dispatchToUi: true,
                notifyOnFailure: false,
                errorEvent: "probe.refresh.fail",
                errorMessage: "CCS probe refresh failed");
        }
        finally
        {
            EndCcsRefresh();
        }
    }

    private async Task RefreshCcsForGenerationAsync(
        TunnelPorts ports,
        int generation,
        bool dispatchToUi,
        bool notifyOnFailure,
        string errorEvent,
        string errorMessage)
    {
        if (_disposed || Volatile.Read(ref _sessionGeneration) != generation) return;

        CancellationToken sessionToken;
        try
        {
            var sessionCts = _sessionCts;
            if (sessionCts is null) return;
            sessionToken = sessionCts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        bool isTunnelConnected;
        (bool SftpAvailable, bool FtpAvailable) availability;
        try
        {
            isTunnelConnected = ProbeCcsAvailabilityAsyncForTest is not null || _sshManager.IsConnected;
            var sftpWasAvailable = _ccsProbe.SftpAvailable;
            availability = isTunnelConnected
                ? await (ProbeCcsAvailabilityAsyncForTest?.Invoke(
                        ports,
                        sftpWasAvailable,
                        _sshManager.TabSlug,
                        sessionToken)
                    ?? _ccsProbe.ProbeAvailabilityAsync(
                        ports,
                        sftpWasAvailable,
                        _sshManager.TabSlug,
                        sessionToken))
                : (SftpAvailable: false, FtpAvailable: false);
        }
        catch (OperationCanceledException) when (sessionToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            NetLog.Error(NetLogCategory.Ccs, _sshManager.TabSlug, errorEvent, errorMessage, ex);
            if (notifyOnFailure)
            {
                void NotifyIfCurrent()
                {
                    if (_disposed || sessionToken.IsCancellationRequested ||
                        Volatile.Read(ref _sessionGeneration) != generation) return;
                    CcsAvailabilityChanged?.Invoke(
                        _ccsProbe.SftpAvailable, _ccsProbe.FtpAvailable);
                }

                if (dispatchToUi)
                    PostToUi(NotifyIfCurrent);
                else
                    NotifyIfCurrent();
            }

            return;
        }

        void ApplyIfCurrent()
        {
            if (_disposed || sessionToken.IsCancellationRequested ||
                Volatile.Read(ref _sessionGeneration) != generation) return;
            if (isTunnelConnected)
            {
                _ccsProbe.ApplyAvailability(
                    ports,
                    availability.SftpAvailable,
                    availability.FtpAvailable,
                    _sshManager.TabSlug);
            }
            else
            {
                _ccsProbe.Reset();
            }

            CcsAvailabilityChanged?.Invoke(
                _ccsProbe.SftpAvailable, _ccsProbe.FtpAvailable);
        }

        if (dispatchToUi)
            PostToUi(ApplyIfCurrent);
        else
            ApplyIfCurrent();
    }

    internal Task RefreshCcsForTestAsync(TunnelPorts ports)
    {
        _lastKnownPorts = ports;
        return TryBeginCcsRefresh()
            ? RefreshCcsAsync()
            : Task.CompletedTask;
    }

    private bool TryBeginCcsRefresh() =>
        Interlocked.CompareExchange(ref _ccsRefreshRunning, 1, 0) == 0;

    private void EndCcsRefresh() =>
        Volatile.Write(ref _ccsRefreshRunning, 0);

    // ── Auto-Recovery ──────────────────────────────────────────────

    // Heartbeat for the indefinite recovery loop. Filled in by Task 12 — Task 11
    // left the empty stubs here so RunAutoRecoveryAsync's start/stop pairing in
    // try/finally compiled cleanly. The timer fires once on Start (dueTime=Zero)
    // and every 30s thereafter; Stop disposes it and nulls the timestamp. Both
    // are private — the public surface is the RecoveryHeartbeat event above.
    private void StartRecoveryHeartbeat()
    {
        // Defensive — release any prior timer (e.g. if Start is somehow
        // re-entered before Stop runs in a future bug). Disposing a not-yet-
        // existing timer is a no-op via ?. Disposing an in-flight timer
        // doesn't wait for queued callbacks — that is the precise race the
        // generation guard handles.
        _recoveryHeartbeatTimer?.Dispose();

        // Bump generation BEFORE the new timer is wired up. Atomic increment
        // so a concurrent Tick from any prior cycle observes the bump and
        // short-circuits.
        int generation = Interlocked.Increment(ref _recoveryGeneration);

        // Publish the start timestamp BEFORE creating the timer — the
        // dueTime=Zero immediate callback may run before CreateTimer returns,
        // and Volatile.Write forces this write to be visible to that
        // callback's Volatile.Read.
        Volatile.Write(ref _recoveryStartedUtcTicks, _clock.GetUtcNow().UtcDateTime.Ticks);

        // Box the generation int once and pass it as the timer's `state`. The
        // Tick unboxes and compares against the live counter to detect stale
        // callbacks. One allocation per Start cycle is acceptable (recovery
        // cycles are rare).
        _recoveryHeartbeatTimer = _clock.CreateTimer(
            callback: RecoveryHeartbeatTick,
            state: generation,
            // dueTime=Zero guarantees the first tick fires immediately so a
            // recovery cycle cancelled within milliseconds still emits at
            // least one event for observers to react to.
            dueTime: TimeSpan.Zero,
            period: TimeSpan.FromMilliseconds(HeartbeatPeriodMs));
    }

    private void StopRecoveryHeartbeat()
    {
        // Bump generation FIRST so any callback already in flight observes
        // the mismatch as soon as it runs. Order matters: Dispose returning
        // doesn't mean queued callbacks have run — they may run after
        // Dispose, after this method returns, even after another Start. The
        // generation bump is what makes those stragglers harmless.
        Interlocked.Increment(ref _recoveryGeneration);

        _recoveryHeartbeatTimer?.Dispose();
        _recoveryHeartbeatTimer = null;

        // Clear the timestamp last — even if a stale callback slips past the
        // generation check via some future regression, the 0-sentinel is a
        // belt-and-suspenders backstop.
        Volatile.Write(ref _recoveryStartedUtcTicks, 0L);
    }

    private void RecoveryHeartbeatTick(object? state)
    {
        // First gate — was this callback queued from the current cycle? If
        // `state` is null or not an int, something is wrong (or the timer
        // was created outside our Start path); drop. If it doesn't match the
        // live generation, a Stop/Start cycle happened between callback
        // enqueue and dispatch — drop.
        if (state is not int callbackGeneration) return;
        if (Volatile.Read(ref _recoveryGeneration) != callbackGeneration) return;

        // Second gate — was the start timestamp cleared? Volatile.Read forces
        // a fresh read across threads (the Stop path may have just nulled it
        // out).
        long startedTicks = Volatile.Read(ref _recoveryStartedUtcTicks);
        if (startedTicks == 0L) return;

        var elapsed = _clock.GetUtcNow().UtcDateTime - new DateTime(startedTicks, DateTimeKind.Utc);

        // Callback-time gates — between Tick computing elapsed and the posted
        // delegate running, Stop / a new recovery cycle may have bumped
        // _recoveryGeneration, or terminal Dispose may have set _disposed
        // without bumping that counter. Re-check both states here so a queued
        // delegate cannot publish RecoveryHeartbeat after its lifecycle ended.
        // The earlier gates run before PostToUi and cannot close this window.
        //
        // The captured local `callbackGeneration` is what the timer was
        // created for; the live `_recoveryGeneration` reflects current state.
        // Mismatch means the cycle moved on; _disposed handles terminal teardown.
        // `callbackGeneration` and `elapsed` are immutable closure captures.
        //
        // In tests _syncContext is null and PostToUi degrades to a direct
        // synchronous invoke, so the callback-time gates are redundant there
        // (the first/second gates are still authoritative). The Bug-A
        // regression test injects a CapturingSyncContext to actually defer
        // the delegate and exercise this gate.
        PostToUi(() =>
        {
            if (_disposed) return;
            if (Volatile.Read(ref _recoveryGeneration) != callbackGeneration) return;
            RecoveryHeartbeat?.Invoke(elapsed);
        });
    }

    // Test-only wrappers — internal so [InternalsVisibleTo] grants access from
    // the test assembly without making the heartbeat helpers public on the
    // module's surface. Mirrors the RunAutoRecoveryAsyncForTest pattern Task 11
    // used for the same reason.
    internal void StartRecoveryHeartbeatForTest() => StartRecoveryHeartbeat();
    internal void StopRecoveryHeartbeatForTest() => StopRecoveryHeartbeat();

    // Test-only — directly invokes the timer callback with the supplied
    // state. Used by SshRecoveryHeartbeatTests to simulate a stale callback
    // from a disposed prior timer firing under a new recovery cycle (the
    // generation token is what makes that scenario harmless).
    internal void RecoveryHeartbeatTickForTest(object? state) => RecoveryHeartbeatTick(state);

    // Test-only — exposes the live generation counter so tests can capture
    // and later replay a known-stale generation as the callback's state
    // argument.
    internal int RecoveryGenerationForTest => Volatile.Read(ref _recoveryGeneration);

    // Test-only — exposes the per-session generation counter used by
    // ConnectAsync / Disconnect / RefreshCcsAsync to drop stale async
    // probe results. SshModuleP2RaceTests.HealthLoss_BumpsSessionGeneration
    // reads it before and after invoking HealthTimerCallback to assert the
    // health-loss path bumps the counter (Bug B fix). Volatile.Read forces
    // a fresh read in case the timer callback ran on another thread.
    internal int SessionGenerationForTest => Volatile.Read(ref _sessionGeneration);

    // Test-only — drives _sshActive so a test can put the module into the
    // "session is live" precondition that HealthTimerCallback's loss branch
    // checks (line ~374 `if (!_sshActive)` early-out). Without this the
    // health-loss test would have to spin up a real ConnectAsync, which
    // requires a live network target.
    internal bool SshActiveForTest
    {
        get => _sshActive;
        set => _sshActive = value;
    }

    // Test-only — directly invokes the private HealthTimerCallback so a
    // test can exercise the loss branch (Bug B) without waiting for the
    // 2-second timer cadence. The callback's body PostToUi-marshals onto
    // _syncContext; tests pass syncContext=null to keep the body inline so
    // post-callback state assertions are deterministic.
    internal void HealthTimerCallbackForTest() => HealthTimerCallback(null);

    private async Task RunAutoRecoveryAsync(string targetIp, CancellationToken ct)
    {
        // Begin heartbeat ticks (no-op until Task 12). Mirrors StopRecoveryHeartbeat
        // in the finally so a paired start/stop holds even on cancellation paths.
        StartRecoveryHeartbeat();
        try
        {
            // Indefinite recovery loop — no attempt ceiling. Per spec G6, retry
            // forever until either:
            //   (a) ct cancels — explicit user disconnect, tail switch, tab close,
            //       app shutdown, or module disposal all flow through SessionCts
            //       cancellation, OR
            //   (b) ReconnectSessionAsync returns Success.
            // Pre-v6.5.0 this had a `for (attempt < 6)` ceiling; on exhaustion it
            // fell into the finally → RecoveryEnded → AppCoordinator.OnSshRecoveryEnded
            // → SshDisconnected → CloseSessionAsync, which killed every FZ window
            // after roughly 30s of SSH being down. The supervisor pattern (Tasks
            // 5-7) lets active sessions survive arbitrary outages, so giving up
            // on the SSH side no longer matches user intent.
            while (!ct.IsCancellationRequested)
            {
                // Defensive — Dispose flips _disposed before cancelling the CTS,
                // so this short-circuits before we touch any disposed state.
                if (_disposed) return;
                // Health timer might race ahead of us and reconnect; in that case
                // bail without firing another reconnect attempt.
                if (_sshManager.IsConnected) return;

                // Probe with the injected ping seam (production: PingService.CheckPingAsync).
                // No ConfigureAwait in the test override matters because the seam returns
                // a completed Task; we keep ConfigureAwait(false) to avoid forcing a UI
                // resume in the production path (the loop only PostToUi's via the finally).
                bool pingOk = await _pingFunc(targetIp).ConfigureAwait(false);
                if (!pingOk)
                {
                    // Host unreachable — wait 5s and retry. Catch the OCE locally so the
                    // loop's exit on cancel is explicit ("return") instead of bubbling
                    // through a broad outer catch.
                    try { await Task.Delay(TimeSpan.FromSeconds(5), _clock, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    continue;
                }

                // Host is reachable — attempt SSH reconnect. ReconnectSessionAsync handles
                // its own UI marshaling on success and returns null when no saved creds
                // are available (which would only happen if Disconnect ran mid-loop).
                var result = await ReconnectSessionAsync(ct).ConfigureAwait(false);
                if (result?.Success == true) return;

                // Ping reachable but SSH connect failed (auth still settling, sshd not up
                // yet, transient TCP RST, etc.) — wait then retry. Same local-OCE pattern
                // as the unreachable branch above.
                try { await Task.Delay(TimeSpan.FromSeconds(5), _clock, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
        finally
        {
            // StopRecoveryHeartbeat is paired with the StartRecoveryHeartbeat above —
            // even on cancellation we must clear any future heartbeat ticks.
            StopRecoveryHeartbeat();
            // RecoveryEnded fires regardless of success vs. cancel; AppCoordinator's
            // phase guard (OnSshRecoveryEnded) is what distinguishes the two:
            // success path already transitioned _phase to Connected, so the guard
            // suppresses SshDisconnected. Cancel path leaves _phase as Recovering,
            // so the guard transitions to Disconnected and fires SshDisconnected
            // (the G8 user-intent disconnect → CloseSessionAsync flow).
            if (!_disposed)
                PostToUi(() =>
                {
                    if (_disposed) return;
                    _autoRecovering = false;
                    RecoveryEnded?.Invoke();
                });
            else
                _autoRecovering = false;
        }
    }

    // Test-only wrapper — exposes the private RunAutoRecoveryAsync to
    // SshRecoveryIndefiniteLoopTests without reflection. Internal so only the
    // test assembly (granted via [InternalsVisibleTo]) can call it.
    internal Task RunAutoRecoveryAsyncForTest(string targetIp, CancellationToken ct)
        => RunAutoRecoveryAsync(targetIp, ct);

    // ── Dispose ────────────────────────────────────────────────────

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Bump generation so any in-flight ConnectAsync that completes after
        // Dispose will detect the mismatch and discard the result, preventing
        // zombie SSH sessions from surviving tab close.
        Interlocked.Increment(ref _sessionGeneration);
        _lastKnownPorts = null;
        _savedTargetIp = null;
        _savedUsername = null;
        _savedPassword = null;
        _healthTimer?.Dispose();
        // Defense in depth — RunAutoRecoveryAsync's finally invokes
        // StopRecoveryHeartbeat which already disposes this, so under normal
        // teardown this is a no-op. The disposal is here to cover the case
        // where Dispose runs while the loop hasn't reached its finally yet
        // (e.g. host process is forcibly shutting down): we don't want to
        // leak the timer past module disposal.
        _recoveryHeartbeatTimer?.Dispose();
        _recoveryHeartbeatTimer = null;
        // Clear the timestamp sentinel — same belt-and-suspenders backstop
        // StopRecoveryHeartbeat applies. We don't bump the generation here
        // because Dispose is terminal; nothing will start a new cycle.
        Volatile.Write(ref _recoveryStartedUtcTicks, 0L);
        _sessionCts?.Cancel();
        _sessionCts?.Dispose();
        _sessionCts = null;
        _ccsProbe.Reset();
    }
}
