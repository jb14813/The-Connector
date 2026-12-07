using System.Diagnostics;
using System.Runtime.InteropServices;
using TheConnectorApp.Services;
using TheConnectorApp.Utilities;

namespace TheConnectorApp.Modules.Ipc;

/// <summary>
/// Protocol the IPC session drives to the remote host.
/// </summary>
internal enum TransferProtocol
{
    Sftp,
    Ftp,
}

/// <summary>
/// Per-tab orchestrator. Owns one <see cref="IpcPipeHost"/>, one
/// <see cref="TransferWorker"/> (with its <see cref="ITransferClient"/>), and
/// one FZConnector child process for the lifetime of one device session.
///
/// Lifetime contract:
/// <list type="bullet">
/// <item>One <see cref="IpcSession"/> per <c>ConnectionContext</c>.</item>
/// <item>Lazy: created on first FTP click; reused on subsequent clicks (raise-existing).</item>
/// <item>Disposed only on session teardown paths: explicit disconnect, tail switch,
/// tab close, app shutdown, or <c>ConnectionContext</c> disposal.</item>
/// <item>SSH transport recovery keeps the session and FZConnector process alive;
/// it signals transport detachment so FZConnector retains its visible state while
/// the app-side transfer worker reconnects.</item>
/// </list>
/// </summary>
internal sealed class IpcSession : IAsyncDisposable, IIpcSessionSupervisor
{
    // FZConnector ships in a subfolder next to TheConnector.exe. All its DLLs
    // (libfilezilla, engine, commonui, wxWidgets, sqlite, gcc runtime) live in
    // the same folder so a single PATH entry resolves everything.
    private static readonly string FzConnectorDir =
        Path.Combine(AppPaths.BaseDirectory, "fzconnector");
    private static readonly string FzConnectorExePath =
        Path.Combine(FzConnectorDir, "fzconnector.exe");
    private static readonly string FzConnectorDataDir = FzConnectorDir;

    private readonly string _logTag;
    private readonly string _deviceName;
    private readonly CancellationToken _parentToken;
    private readonly TimeProvider _clock;

    private IIpcPipeHost? _host;
    private ITransferClient? _client;
    // internal so reconnect tests (IpcSessionReconnectTests) can read the
    // current worker reference after a swap without going through a public API.
    internal TransferWorker? _worker;
    private Process? _fzProcess;
    // Windows Job Object that kills fzconnector.exe if TheConnector exits.
    // Created in SpawnFzConnector after Process.Start succeeds; disposed in
    // DisposeAsync. JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE means a parent crash
    // (where Dispose never runs) still terminates the child via kernel handle
    // cleanup — the safety net Dispose alone can't provide.
    private ProcessJob? _job;
    private int _disposed;

    // Supervisor state — all supervisor fields are written once in StartAsync
    // and read by the supervisor task + external signal methods. CTS and task
    // are cancelled/awaited in DisposeAsync before the worker is torn down.
    private LaunchSnapshot? _snapshot;
    // internal so IpcFtpHostTransportSignalTests can observe the side effects of
    // SignalTransportDetached / SignalTransportAttached as the behavioral signal
    // that fan-out reached this session (vs. a "was-called" boolean which would
    // be test-pollution on production code). Detached path sets _transportFault;
    // Attached path sets _transportAttached.
    internal readonly AsyncManualResetEvent _transportFault = new();
    internal readonly AsyncManualResetEvent _transportAttached = new(initialState: true);
    private readonly SemaphoreSlim _reconnectLock = new(1, 1);
    // internal so reconnect tests can cancel the supervisor and poll for its exit.
    internal CancellationTokenSource? _supervisorCts;
    // internal so reconnect tests can poll IsCompleted to know when the supervisor exits.
    internal Task? _supervisorTask;

    // 2026-04-27: incremented on every successful supervisor reconnect (one
    // increment per DoSingleReconnectAttemptAsync that reaches the atomic
    // commit). Tests use this as the "reconnect happened" signal — pre-v6.7
    // the harness watched for SessionId to mutate, but SessionId is now
    // preserved across SSH-transport reconnects (same logical session, same
    // pipe, same C++ device entry — only the ITransferClient is rebuilt).
    // Interlocked.Increment so the read-side (test thread) and write-side
    // (supervisor thread) don't tear, and so concurrent test polls observe
    // a coherent value.
    internal int _reconnectCount;

    // True when the log tag identifies this as a CCS session. CCS sessions
    // gate reconnect on the SSH transport being re-attached (_transportAttached).
    // Main sessions have no such gate — they reconnect immediately.
    internal bool IsCcs => _logTag.StartsWith("ccs-");

    /// <summary>
    /// Factory for the pipe host. Production default constructs the real
    /// <see cref="IpcPipeHost"/>; tests replace this with a fake before
    /// calling <see cref="StartAsync"/> to inject a fake pipe without
    /// subclassing the sealed production class.
    /// </summary>
    internal Func<string, string, CancellationToken, IIpcPipeHost> PipeHostFactory { get; set; } =
        (pipeName, logTag, parentToken) => new IpcPipeHost(pipeName, logTag, parentToken);

    /// <summary>
    /// When set, overrides the FZConnector existence check and process spawn in
    /// <see cref="StartAsync"/>. Tests set this to a no-op delegate to bypass
    /// the real exe check (which would throw FileNotFoundException in a test
    /// environment without fzconnector.exe) and the real Process.Start call.
    /// Production code leaves this null — the default spawn path runs.
    /// </summary>
    internal Action<string>? SpawnFzConnectorOverride { get; set; }

    public string SessionId { get; private set; }
    public string LocalDir { get; }
    public string RemoteDir { get; }
    internal ISshHostKeyVerifier? HostKeyVerifier { get; set; }
    internal SshHostKeyIdentity? PendingHostKeyIdentity { get; set; }

    public IpcSession(
        string deviceName,
        string sessionId,
        string localDir,
        string remoteDir,
        string logTag,
        CancellationToken parentToken,
        TimeProvider? clock = null)
    {
        _deviceName = deviceName;
        SessionId = sessionId;
        LocalDir = localDir;
        RemoteDir = remoteDir;
        _logTag = logTag;
        _parentToken = parentToken;
        // Defaults to real wall-clock. Tests inject FakeTimeProvider so backoff
        // delays execute in zero wall-clock time (FakeTimeProvider.Advance drives them).
        _clock = clock ?? TimeProvider.System;
        ClientFactory = CreateDefaultClient;
    }

    /// <summary>
    /// Factory for both the initial transfer client (built inside StartAsync)
    /// and every reconnect attempt's client (built inside
    /// DoSingleReconnectAttemptAsync). Defaults to real constructors using the
    /// originally-captured LaunchSnapshot parameters. Tests override this
    /// BEFORE calling StartAsync to avoid real network calls during the
    /// initial connect and all subsequent reconnects.
    /// </summary>
    internal Func<LaunchSnapshot, ITransferClient> ClientFactory { get; set; }

    private ITransferClient CreateDefaultClient(LaunchSnapshot snapshot)
    {
        return snapshot.Protocol switch
        {
            TransferProtocol.Sftp => new SftpTransferClient(
                snapshot.Host,
                snapshot.Port,
                snapshot.User,
                snapshot.Password,
                HostKeyVerifier,
                snapshot.HostKeyIdentity),
            TransferProtocol.Ftp => new FtpTransferClient(
                snapshot.Host,
                snapshot.Port,
                snapshot.User,
                snapshot.Password,
                snapshot.SessionTag),
            _ => throw new InvalidOperationException($"Unknown protocol {snapshot.Protocol}"),
        };
    }

    // Backoff intervals for reconnect attempts. Attempt 0 fires immediately
    // (no pre-delay). Attempt 1 waits _backoffIntervals[0] = 5s, attempt 2
    // waits _backoffIntervals[1] = 15s, attempt 3 waits _backoffIntervals[2]
    // = 30s, all subsequent attempts wait _steadyBackoff = 60s.
    private static readonly TimeSpan[] _backoffIntervals =
    {
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
    };
    private static readonly TimeSpan _steadyBackoff = TimeSpan.FromSeconds(60);

    /// <summary>True once Start has succeeded and the worker is running.</summary>
    public bool IsActive => Volatile.Read(ref _disposed) == 0
                            && _host?.IsConnected == true
                            && _worker?.IsRunning == true;

    /// <summary>
    /// Build an <see cref="ITransferClient"/> for the requested protocol, spawn
    /// FileZilla, perform the IPC handshake, and start the worker.
    /// Throws on any failure — the caller should dispose the session in a catch block.
    /// </summary>
    public async Task StartAsync(TransferProtocol protocol, string host, int port, string user, string password)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(IpcSession));

        // Capture FIRST — before any client/host construction. Task 6's
        // ClientFactory consumes this for both initial and reconnect paths;
        // the supervisor task started below also depends on _snapshot being
        // non-null on its first iteration.
        _snapshot = new LaunchSnapshot(
            Protocol: protocol,
            SessionTag: _logTag,
            Host: host,
            Port: port,
            User: user,
            Password: password,
            DeviceName: _deviceName,
            LocalDir: LocalDir,
            RemoteDir: RemoteDir,
            HostKeyIdentity: PendingHostKeyIdentity);

        // Generate the pipe name once — used by both the host factory and the
        // spawn path. Single variable eliminates the testPipeName vs pipeName
        // divergence that existed when each branch declared its own local.
        var pipeName = $"TheConnector_FZ_{Guid.NewGuid():N}";

        // Construct the pipe server FIRST so it's listening before any child
        // tries to connect. PipeHostFactory only constructs the
        // NamedPipeServerStream (the server endpoint); it does NOT call
        // StartAsync (which is the await below that blocks for the child
        // handshake). The server endpoint must exist before we spawn the
        // child — fzconnector.exe tries to open the pipe immediately on
        // start, and a missing server causes an instant connect failure.
        _host = PipeHostFactory(pipeName, _logTag, _parentToken);
        _client = ClientFactory(_snapshot!);
        Directory.CreateDirectory(LocalDir);

        // NOW spawn the child. By the time fzconnector.exe runs and tries
        // to connect to the named pipe, the server is already listening.
        if (SpawnFzConnectorOverride is not null)
        {
            // Test path — no file check, no real process.
            SpawnFzConnectorOverride(pipeName);
        }
        else
        {
            if (!File.Exists(FzConnectorExePath))
                throw new FileNotFoundException($"FZConnector not found at: {FzConnectorExePath}");
            ExecutableTrustVerifier.EnsureTrustedAppChildExecutable(FzConnectorExePath, "FZConnector");
            SpawnFzConnector(pipeName);
        }

        await _host.StartAsync().ConfigureAwait(false);

        try
        {
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"{protocol} connect -> {host}:{port} as '{user}'");
            await Task.Run(() => _client.Connect()).ConfigureAwait(false);
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"{protocol} connect OK");
        }
        catch (Exception ex)
        {
            // Full exception including inner + stack goes to AssistantLogger so
            // we have the diagnostics when the connect fails. FZ's log pane
            // only gets the one-liner.
            NetLog.Error(NetLogCategory.Ipc, _logTag, "ipc", $"{protocol} connect failed: {ex.GetType().Name}: {ex.Message}", ex);
            SendLog(IpcLogLevel.Error, $"{protocol} connect failed: {ex.Message}");
            throw;
        }

        // Log the exact device_name about to go on the wire so we can prove
        // what our side sends when FZ's tab label isn't matching.
        NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"open_session device_name='{_deviceName}' session_id='{SessionId}' local='{LocalDir}' remote='{RemoteDir}'");
        bool openQueued = await _host.SendAsync(
            new OpenSessionFrame(
                SessionId: SessionId,
                DeviceName: _deviceName,
                LocalDir: LocalDir,
                RemoteDir: RemoteDir),
            _host.HostToken).ConfigureAwait(false);
        if (!openQueued)
        {
            throw new InvalidOperationException(
                "Failed to enqueue initial OpenSessionFrame — host outbound channel completed");
        }

        _worker = new TransferWorker(_host, _client, SessionId, _logTag, _host.HostToken);
        // Wire the session as the supervisor so transport faults in the
        // worker's op handlers route back to SignalTransportFault here.
        _worker._supervisor = this;
        NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"about to start TransferWorker, inbound channel has items: {_host.Inbound.TryPeek(out _)}");
        _worker.Start();
        NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"TransferWorker started");

        SendLog(IpcLogLevel.Status, $"Session ready ({_deviceName}) via {protocol}");
        NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"session started ({_deviceName} -> {host}:{port}, {protocol})");

        // Start the supervisor after the worker is running. The supervisor
        // loops forever waiting on _transportFault until the CTS is cancelled.
        _supervisorCts = CancellationTokenSource.CreateLinkedTokenSource(_parentToken);
        _supervisorTask = Task.Run(() => RunSupervisorAsync(_supervisorCts.Token));
    }

    public bool RaiseExistingWindow()
    {
        var p = _fzProcess;
        if (p is null || p.HasExited) return false;

        try
        {
            for (int i = 0; i < 10 && p.MainWindowHandle == IntPtr.Zero; i++)
            {
                Thread.Sleep(50);
                p.Refresh();
            }
            var hwnd = p.MainWindowHandle;
            if (hwnd == IntPtr.Zero) return false;

            if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
            return SetForegroundWindow(hwnd);
        }
        catch (Exception ex)
        {
            NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc", $"RaiseExistingWindow failed: {ex.Message}");
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        // Cancel supervisor first so it stops mid-WaitForExitAsync if it's there.
        // Bounded wait (2s) ensures Dispose itself doesn't hang on a stuck loop.
        // MUST happen before worker teardown — otherwise the supervisor may be
        // mid-WaitForExitAsync while we dispose the worker out from under it.
        try { _supervisorCts?.Cancel(); } catch { }
        if (_supervisorTask is not null)
        {
            try { await _supervisorTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch { }
        }

        // Do not send session_state(disconnected) for teardown or recovery.
        // FZConnector handles that state by closing its control socket, which is
        // destructive to the visible queue/status context we preserve during SSH
        // recovery. Explicit user-intent teardown is represented by closing the
        // pipe and child process below.

        if (_worker is not null)
        {
            try { await _worker.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        if (_host is not null)
        {
            try { await _host.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        // The worker disposes _client; this is only for the StartAsync-threw path.
        if (_worker is null && _client is not null)
        {
            try { _client.Dispose(); } catch { }
        }

        var fz = _fzProcess;
        if (fz is not null)
        {
            try
            {
                if (!fz.HasExited)
                {
                    using var gracefulExitCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    try
                    {
                        await fz.WaitForExitAsync(gracefulExitCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (gracefulExitCts.IsCancellationRequested)
                    {
                        try { fz.Kill(entireProcessTree: true); } catch { }
                    }
                }
            }
            catch { }
            try { fz.Dispose(); } catch { }
        }

        try { _job?.Dispose(); } catch { }
        _job = null;

        NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"session disposed");

        // Dispose the supervisor CTS and reconnect semaphore after everything
        // else is torn down — no code path can reference them past this point.
        try { _supervisorCts?.Dispose(); } catch { }
        try { _reconnectLock.Dispose(); } catch { }
    }

    // -----------------------------------------------------------------------
    // Supervisor — IIpcSessionSupervisor implementation + signal methods
    // -----------------------------------------------------------------------

    // Called from TransferWorker's transport-failure catch block (Task 4).
    // Invariant: by the time this method fires, the worker has already
    // cancelled its own _workerCts via RequestReconnect() — see
    // TransferWorker.IsTransportFailure path. So the supervisor's later
    // WaitForExitAsync will return promptly without any extra cancel here.
    public void SignalTransportFault(Exception ex)
    {
        NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc.supervisor.fault_signalled",
            $"Worker reported transport fault: {ex.GetType().Name}: {ex.Message}");
        _transportFault.Set();
    }

    // External-detach path — called from IpcFtpHost.NotifyTransportDetached in Task 8.
    // Invariant: cancel the worker's drain loops BEFORE setting the fault
    // event. Without this, an idle worker (no op in flight) is parked in
    // its inbound-frame await; supervisor's WaitForExitAsync would hang
    // forever. RequestReconnect() sets _reconnectRequested + cancels
    // _workerCts, satisfying both the idle-worker exit and the cancellation
    // attribution invariant from Task 4.
    public void SignalTransportDetached()
    {
        if (!IsCcs) return;
        _transportAttached.Reset();
        _worker?.RequestReconnect();
        _transportFault.Set();
    }

    // External-attach path — called from IpcFtpHost.NotifyTransportAttached in Task 8.
    // Wakes any pending _transportAttached waiters in the CCS backoff loop (Task 7).
    public void SignalTransportAttached()
    {
        if (!IsCcs) return;
        _transportAttached.Set();
    }

    // Test seam — bypasses the supervisor wakeup that SignalTransportDetached
    // triggers. Used by CCS reconnect tests that need _transportAttached to
    // be in the detached state before triggering a fault. Production code
    // has no use for this — only SignalTransportDetached / SignalTransportAttached.
    internal void ResetTransportAttachedForTest() => _transportAttached.Reset();

    private async Task RunSupervisorAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _transportFault.WaitAsync(ct).ConfigureAwait(false);
                // Reset BEFORE the reconnect work so a second fault arriving
                // during reconnect re-arms the event for the next iteration.
                _transportFault.Reset();
                if (ct.IsCancellationRequested) return;

                // Wait for the (already-cancelled) worker's drain loops to exit.
                // RequestReconnect() was called either inside the worker's own
                // catch (Task 4) or by SignalTransportDetached() above before
                // _transportFault.Set(); either way _workerCts is cancelled and
                // WaitForExitAsync should return within ms.
                //
                // BUT: the drain loops live inside library calls (Renci.SshNet's
                // SSH read loop, FluentFTP's FTP read loop) that don't always
                // observe _workerCts promptly — they can be parked inside a
                // native socket read on a half-dead TCP connection that takes
                // tens of seconds to honor a TCP keepalive timeout. Without a
                // bound here, supervisor reconnect stalls until that library
                // timeout fires. Bound the wait at 5s; on timeout, force-unblock
                // by disposing the old client (see fallback block below). The
                // bound is a backstop — under healthy conditions the worker
                // exits in microseconds; we never hit the timeout path.
                if (_worker is not null)
                {
                    const int WorkerExitTimeoutMs = 5_000;
                    using var timeoutCts = new CancellationTokenSource(WorkerExitTimeoutMs);
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

                    try
                    {
                        await _worker.WaitForExitAsync(linked.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        // Outer cancel — the supervisor itself is shutting down
                        // (DisposeAsync cancelled _supervisorCts). Bail out of
                        // the loop entirely; reconnect would be pointless.
                        return;
                    }
                    catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
                    {
                        // Worker did not exit within the 5s bound — its drain
                        // loops are stuck inside a library call that ignores
                        // our cancellation token (typically a native socket
                        // read on a slowly-failing TCP connection). Force the
                        // unblock by disposing the old client now: closing the
                        // client closes its socket, the library's blocking
                        // read throws SocketException, and the drain loop's
                        // catch handler completes the loop task.
                        //
                        // We deliberately tolerate the second dispose in
                        // DoSingleReconnectAttemptAsync below — both transfer
                        // clients (SftpTransferClient, FtpTransferClient) use
                        // Interlocked.Exchange(ref _disposed, 1) != 0 to
                        // short-circuit re-entry, so a second Dispose() call
                        // is a confirmed no-op. Verified at SftpTransferClient.cs
                        // line ~352 and FtpTransferClient.cs line ~210.
                        NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc.supervisor.worker_stalled",
                            $"Worker did not exit within {WorkerExitTimeoutMs}ms — disposing old client to force-unblock");
                        try { _client?.Dispose(); } catch { }

                        // After the dispose-cascade, the worker's drain loops
                        // MUST exit shortly (microseconds in practice — the
                        // SocketException propagates up through Renci/FluentFTP,
                        // out of the op handler, into the worker's own catch).
                        // Wait once more with a smaller bound (1s); if the
                        // worker STILL hangs, we proceed with reconnect anyway
                        // — the orphaned worker task will be GC-reclaimed when
                        // its (now-disposed) client's resources finalize.
                        try
                        {
                            using var fallbackCts = new CancellationTokenSource(1_000);
                            using var fallbackLinked = CancellationTokenSource.CreateLinkedTokenSource(ct, fallbackCts.Token);
                            await _worker.WaitForExitAsync(fallbackLinked.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            // Outer cancel during the fallback wait. Bail.
                            return;
                        }
                        catch (OperationCanceledException)
                        {
                            // Worker still stuck even after the client's socket
                            // was closed — this is exceptional. Log and proceed
                            // with reconnect; the worker task will eventually
                            // exit when the GC reclaims the underlying handles,
                            // and meanwhile DoSingleReconnectAttemptAsync's own
                            // dispose of oldWorker / oldClient is idempotent so
                            // there is no harm in continuing.
                            NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc.supervisor.worker_orphaned",
                                "Worker did not exit even after client dispose — proceeding with reconnect");
                        }
                    }
                }

                bool success = await ReconnectAsync(ct).ConfigureAwait(false);
                if (!success) return;
                // Successful reconnect — Task 6 will populate this branch with
                // a real client + worker swap. Loop back and wait for the next fault.
            }
        }
        catch (OperationCanceledException) { /* normal exit on explicit cancel */ }
        catch (Exception ex)
        {
            NetLog.Error(NetLogCategory.Ipc, _logTag, "ipc.supervisor.crash",
                $"Supervisor loop crashed: {ex.GetType().Name}: {ex.Message}", ex);
        }
    }

    internal async Task<bool> ReconnectAsync(CancellationToken ct)
    {
        if (_snapshot is null)
            throw new InvalidOperationException("ReconnectAsync called before StartAsync captured a LaunchSnapshot");

        // Idempotency guard — if a reconnect is already in progress, return
        // immediately. The in-progress attempt handles the situation; queuing
        // a second reconnect would consolidate redundantly with the first
        // or race against it during the swap. Per spec §5.3.2: "if already
        // held, returns immediately."
        //
        // WaitAsync(0, ct) returns false synchronously when the lock is held,
        // rather than queuing an awaiter. Two concurrent fault signals
        // consolidate into a single reconnect attempt rather than queuing
        // two back-to-back attempts.
        //
        // Returning `true` (not `false`) means the supervisor loops back to
        // wait for the next _transportFault signal rather than exiting.
        bool acquired = await _reconnectLock.WaitAsync(0, ct).ConfigureAwait(false);
        if (!acquired) return true;

        try
        {
            return await ReconnectWithBackoffAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            // Release only when we acquired the lock. If WaitAsync(0, ct) threw
            // OCE (ct already cancelled at entry), `acquired` is false and we
            // never entered this try block — belt-and-suspenders against future
            // restructuring.
            if (acquired) _reconnectLock.Release();
        }
    }

    /// <summary>
    /// Reconnect backoff loop with CCS transport-gating. Immediate-first
    /// cadence: attempt 0 fires with no pre-delay; subsequent attempts wait
    /// 5s/15s/30s/60s/60s... Loops indefinitely until <paramref name="ct"/>
    /// is cancelled or a reconnect attempt succeeds.
    ///
    /// CCS sessions additionally gate each attempt on <c>_transportAttached</c>:
    /// the backoff delay races the SSH tunnel re-attach signal so a mid-wait
    /// reattach cuts the delay short; and if transport is still detached after
    /// the delay, the loop blocks on WaitAsync rather than burning Renci's
    /// 30 s connect timeout against a dead loopback listener.
    ///
    /// Main sessions use a plain Task.Delay — no gating, no racing.
    /// </summary>
    private async Task<bool> ReconnectWithBackoffAsync(CancellationToken ct)
    {
        bool isCcs = IsCcs;
        // emit "Waiting for SSH tunnel..." at most once per outage
        bool ccsWaitNoticeEmitted = false;

        for (int attempt = 0; !ct.IsCancellationRequested; attempt++)
        {
            // Attempt 0 (first attempt): no backoff — the fault was just observed,
            // retry immediately. Attempts 1+ wait _backoffIntervals[attempt-1] or
            // _steadyBackoff. Backoff applies UNIFORMLY between failed attempts
            // regardless of attach state — CCS attach only cuts a wait SHORT if
            // mid-wait, never skips the wait entirely. This prevents a hot-loop
            // when transport is attached but connect fails quickly.
            if (attempt > 0)
            {
                int idx = attempt - 1;
                var wait = idx < _backoffIntervals.Length
                    ? _backoffIntervals[idx]
                    : _steadyBackoff;

                try
                {
                    if (isCcs && !_transportAttached.IsSet)
                    {
                        // Race the scheduled delay against the tunnel-reattach signal.
                        // Whichever completes first wins. Both tasks are bounded by ct,
                        // so leaving the loser running is safe — ct cancellation will
                        // clean it up at end of scope.
                        var delayTask  = Task.Delay(wait, _clock, ct);
                        var attachTask = _transportAttached.WaitAsync(ct);
                        await Task.WhenAny(delayTask, attachTask).ConfigureAwait(false);
                    }
                    else
                    {
                        // Main OR (CCS + transport already attached): plain delay.
                        // Note we DO still wait the backoff even when transport is
                        // attached — see comment above on hot-loop prevention.
                        await Task.Delay(wait, _clock, ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { return false; }
            }

            if (ct.IsCancellationRequested) return false;

            // For CCS: if transport is still detached at this point (attempt 0
            // with a dead tunnel, or attempt N where the delay finished before
            // attach fired), block on _transportAttached before attempting. This
            // covers the "sustained outage" case where the supervisor parks in
            // WaitAsync indefinitely until attach signals or ct cancels. Emit a
            // single user-facing notice the first time we enter this state so
            // FZ's log pane shows SOMETHING instead of silent-waiting-for-an-hour.
            if (isCcs && !_transportAttached.IsSet)
            {
                if (!ccsWaitNoticeEmitted)
                {
                    SendLog(IpcLogLevel.Status, "Waiting for SSH tunnel...");
                    ccsWaitNoticeEmitted = true;
                }
                try { await _transportAttached.WaitAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
                // Attach fired — tell the user.
                SendLog(IpcLogLevel.Status, "SSH tunnel restored - reconnecting");
            }

            try
            {
                await DoSingleReconnectAttemptAsync(ct).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex)
            {
                NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc.reconnect_attempt_failed",
                    $"Reconnect attempt {attempt + 1} failed: {ex.GetType().Name}: {ex.Message}");

                // Compute the NEXT delay for reporting. After attempt N fails,
                // the next wait index is N, which maps to:
                //   attempt 0 fails → _backoffIntervals[0] = 5s next
                //   attempt 1 fails → _backoffIntervals[1] = 15s next
                //   attempt 2 fails → _backoffIntervals[2] = 30s next
                //   attempt 3+ fails → _steadyBackoff = 60s next
                var nextWait = attempt < _backoffIntervals.Length
                    ? _backoffIntervals[attempt]
                    : _steadyBackoff;
                SendLog(IpcLogLevel.Status,
                    $"Reconnect failed — retrying in {(int)nextWait.TotalSeconds}s");
            }
        }
        return false;
    }

    /// <summary>
    /// Executes one reconnect attempt: disposes the old worker and client in
    /// that order, builds a new client via <see cref="ClientFactory"/>, calls
    /// <see cref="ITransferClient.Connect"/>, and on success atomically commits
    /// the new SessionId / client / OpenSessionFrame / TransferWorker. On
    /// connect failure, disposes the candidate client and rethrows so the
    /// outer backoff loop can log and wait before the next attempt.
    /// </summary>
    private async Task DoSingleReconnectAttemptAsync(CancellationToken ct)
    {
        // Step 1: Sever and dispose the old worker (cancels _workerCts +
        // per-op CTSes inside it). Supervisor already awaited WaitForExitAsync
        // before calling ReconnectAsync, so the drain-loop tasks are done —
        // but the worker still owns internal CTSes that need explicit disposal.
        // WaitForExitAsync does not dispose — caller owns disposal.
        var oldWorker = _worker;
        _worker = null;
        if (oldWorker is not null)
        {
            try { await oldWorker.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        // Step 2: Dispose the old client. Safe now — the old worker's _client
        // reference is severed by DisposeAsync above; no code path can be
        // issuing an op against it.
        var oldClient = _client;
        _client = null;
        if (oldClient is not null)
        {
            try { oldClient.Dispose(); } catch { }
        }

        var snapshot = _snapshot!;

        // Step 3: Build a fresh candidate client via the injectable factory.
        // On success this becomes _client; on failure it is disposed here and
        // the rethrow propagates to the outer backoff loop — the candidate
        // never leaks as _client.
        ITransferClient newClient = ClientFactory(snapshot);

        // Important: Task.Run(action, ct) consults ct only at scheduling time —
        // once Connect() starts running, cancelling ct does NOT abort the action;
        // Connect() runs to completion (success) or its own internal timeout
        // (failure). Without the safeguards below, a slow-but-successful Connect
        // that completes AFTER DisposeAsync gives up its 2s supervisor wait would
        // run the commit block (assign _client/SessionId, send OpenSessionFrame,
        // start new worker) against a session whose _host may already be disposed —
        // racy and crash-prone.
        //
        // Safeguard 1: register a cancellation handler that disposes the candidate
        // when ct fires. Closing the socket from outside causes Renci's in-flight
        // Connect to throw a SocketException, which propagates out of Task.Run and
        // into the await as a faulted task — caught below as a normal connect
        // failure. The `using` disposes the registration promptly on success so no
        // lingering lambda holds a reference to newClient past the commit.
        //
        // Safeguard 2: after Connect returns, re-check ct before committing. If the
        // cancellation arrived in the small TOCTOU window between Connect's success
        // and our check, throw OCE so the catch block disposes the candidate and the
        // commit block never runs.
        using (ct.Register(() => { try { newClient.Dispose(); } catch { } }))
        {
            try
            {
                // Run blocking Connect() off the caller's thread to avoid blocking
                // the supervisor task (which is a Task.Run thread-pool task, but
                // Connect can block for several seconds on SSH negotiation).
                await Task.Run(() => newClient.Connect(), ct).ConfigureAwait(false);
            }
            catch
            {
                // Candidate failed to connect (or was disposed by the registration
                // above). Dispose is idempotent — safe to call again.
                try { newClient.Dispose(); } catch { }
                throw;
            }
        }

        // Post-connect cancellation check — see Safeguard 2 above. If ct fired in
        // the window between Connect's success and here, dispose and throw OCE
        // before the commit block runs.
        if (ct.IsCancellationRequested)
        {
            try { newClient.Dispose(); } catch { }
            ct.ThrowIfCancellationRequested();
        }

        // 2026-04-27 (v6.7.0): preserve SessionId across an SSH-transport
        // reconnect. The pre-v6.7 design minted a fresh session_id here on
        // every reconnect attempt, on the assumption that the C++ side
        // wanted a marker for "transport rebound." In practice the C++
        // process never broke (same pipe, same fzconnector.exe, same device
        // tab in its UI), and HandleOpenSession() on the C++ side is
        // idempotent for an unchanged id (no cache invalidation, no
        // local_dir reset, no UI flicker — confirmed by the FZ dev with
        // citations to connector_socket.cpp:797-836).
        //
        // Two real bugs flowed from minting a new id:
        //   (1) C++ side auto-retried the failed-mid-transfer upload by
        //       re-pumping its queued upload frame with the OLD session_id.
        //       Our router's session_id filter (v6.5.0 P1.1) dropped it as
        //       a session mismatch — auto-resume never reached the new
        //       worker. User had to manually re-trigger the upload and
        //       answer a file_exists prompt.
        //   (2) The OpenSessionFrame's local_dir was the launch-time path
        //       captured in LaunchSnapshot. Sending it under a new id
        //       caused the C++ side to treat the session as a fresh one,
        //       resetting the local pane to the launch-time logs path.
        //
        // Using the same SessionId solves both: (1) the auto-retry's frame
        // matches the live worker's _sessionId so the router dispatches it,
        // (2) HandleOpenSession sees session_changed=false and leaves
        // local_dir / cache state alone.
        //
        // The router's session_id filter still does its job for its actual
        // original purpose: catching frames from a genuinely DIFFERENT
        // session (e.g. user opened a new tab, frames for the old session
        // leaked in). That correctness story is preserved because session_id
        // only changes on launch / device-switch / cred-change — not on
        // SSH-transport reconnect.
        NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc.reconnect.open_session",
            $"Re-emitting OpenSession with preserved session_id='{SessionId}' device='{snapshot.DeviceName}'");

        // P1.2: queue the new OpenSessionFrame on the outbound channel using
        // the GUARANTEED-QUEUE path (SendAsync) BEFORE any state mutation. The
        // pre-P1.2 code called the non-blocking Send (TryWrite) inside the
        // commit block and ignored the false return — when the bounded
        // outbound channel was full or completed at the moment of reconnect,
        // the OpenSessionFrame was silently dropped while C# proceeded to
        // commit the new SessionId / _client / _worker. FZ never received the
        // new open_session and silently dropped every subsequent op against
        // the unknown session_id. The fix: await SendAsync HERE, before the
        // commit block. SendAsync waits for capacity (FullMode=Wait) and
        // returns false ONLY if the channel was completed (host disposed
        // concurrently). On false: dispose the candidate client and throw —
        // the outer backoff catch in ReconnectWithBackoffAsync logs and
        // schedules the next attempt. We CANNOT do this after the commit
        // block: a dropped frame leaves C# committed to a session FZ never
        // heard about. The commit block itself remains await-free per the
        // design rule that new SessionId, _client, _worker, and (the now-
        // already-queued) OpenSessionFrame all transition together without
        // yielding the thread.
        //
        // OpenSessionFrame carries the NEW session_id. DeviceName/LocalDir/
        // RemoteDir come from the snapshot — the canonical source of truth —
        // not the IpcSession fields (equal at construction but snapshot wins
        // on reconnect).
        bool queued;
        try
        {
            queued = await _host!.SendAsync(
                new OpenSessionFrame(
                    SessionId:  SessionId,                // unchanged — same logical session
                    DeviceName: snapshot.DeviceName,
                    LocalDir:   snapshot.LocalDir,
                    RemoteDir:  snapshot.RemoteDir),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // ct fired mid-queue. Dispose the candidate so we don't leak a
            // connected client, then rethrow OCE for the outer backoff loop
            // to recognize as cancellation (returns false from the supervisor).
            try { newClient.Dispose(); } catch { }
            throw;
        }

        if (!queued)
        {
            // SendAsync returned false → the outbound channel is completed
            // (host is disposed or shutting down concurrently). Dispose the
            // candidate so the connected socket isn't leaked, then throw so
            // the outer backoff catch handler logs and waits before the next
            // attempt. The session_id field is still the OLD value — no
            // commit has occurred yet, so C# remains coherent with FZ.
            try { newClient.Dispose(); } catch { }
            throw new InvalidOperationException(
                "Failed to enqueue OpenSessionFrame during reconnect — host outbound channel completed");
        }

        // Step 4: Atomic commit — no awaits below this line. _client and
        // _worker transition together; SessionId is INTENTIONALLY unchanged
        // across this reconnect (see the rationale block before the SendAsync
        // call). The new worker is built referencing the preserved SessionId
        // so its router dispatches frames carrying that id (including the
        // C++ side's auto-retried upload from before the transport drop).
        // The OpenSessionFrame is already in the outbound queue from above.
        _client = newClient;

        _worker = new TransferWorker(_host, _client, SessionId, _logTag, _host.HostToken);
        // Wire this session as the supervisor so subsequent faults route back here.
        _worker._supervisor = this;
        _worker.Start();

        // Tests poll _reconnectCount instead of watching SessionId mutate.
        // Increment after the worker is fully wired so a test that observes
        // count > 0 can rely on _worker, _client, and the SessionId-on-the-
        // wire all being in their post-commit state.
        Interlocked.Increment(ref _reconnectCount);

        SendLog(IpcLogLevel.Status,
            $"Reconnected. Session ready ({snapshot.DeviceName}) via {snapshot.Protocol}");
        NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc.reconnect.complete",
            $"session reconnected ({snapshot.DeviceName}, {snapshot.Protocol}) session_id={SessionId} (preserved)");
    }

    // -----------------------------------------------------------------------
    // FZConnector spawn
    // -----------------------------------------------------------------------

    private void SpawnFzConnector(string pipeName)
    {
        var psi = new ProcessStartInfo
        {
            FileName = FzConnectorExePath,
            UseShellExecute = false,
            CreateNoWindow = false,
        };
        // FZConnector passes the --ipc-pipe value straight into CreateFileW with no
        // prefixing, so we must hand it the full UNC pipe path, not the bare token.
        psi.ArgumentList.Add($@"--ipc-pipe=\\.\pipe\{pipeName}");
        psi.ArgumentList.Add($"--connector-local={LocalDir}");

        // All FZConnector DLLs ship in the same folder as fzconnector.exe.
        // Prepend it to PATH so Windows finds them before any system copies.
        var existingPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        psi.Environment["PATH"] = $"{FzConnectorDir};{existingPath}";
        psi.Environment["FZ_DATADIR"] = FzConnectorDataDir;

        _fzProcess = Process.Start(psi)
            ?? throw new InvalidOperationException("Process.Start returned null for fzconnector.exe");

        try
        {
            _job = ProcessJob.Create();
            _job.AssignProcess(_fzProcess);
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc.spawn.job_bound",
                $"fzconnector pid={_fzProcess.Id} bound to Job Object for crash-cleanup");
        }
        catch (Exception ex)
        {
            // Job Object setup failed — log and continue without it. FZ will still
            // run, just won't get auto-killed on parent crash. Not fatal — orphan
            // fzconnector.exe is recoverable (user can kill via Task Manager); a
            // failed launch is not.
            NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc.spawn.job_failed",
                $"Failed to bind fzconnector to Job Object: {ex.GetType().Name}: {ex.Message}");
        }

        NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"spawned fzconnector.exe pid={_fzProcess.Id} pipe={pipeName}");
    }

    private void SendLog(string level, string text)
    {
        try
        {
            _host?.Send(new LogFrame(SessionId, level, text));
        }
        catch (Exception ex)
        {
            NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc", $"SendLog failed: {ex.Message}");
        }
    }

    // -----------------------------------------------------------------------
    // Win32 raise-existing-window
    // -----------------------------------------------------------------------

    private const int SW_RESTORE = 9;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
}
