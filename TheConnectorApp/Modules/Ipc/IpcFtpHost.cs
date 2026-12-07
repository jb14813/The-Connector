using System.Collections.Concurrent;
using TheConnectorApp.Services;

namespace TheConnectorApp.Modules.Ipc;

/// <summary>
/// Per-tab host that manages <see cref="IpcSession"/> lifetimes. One instance
/// lives on the <see cref="ConnectionContext"/> and is reused across FTP /
/// CCS-FTP button clicks.
///
/// Sessions are keyed by <c>sessionTag</c> ("main", "ccs-sftp", "ccs-ftp") so
/// each role gets its own FileZilla window. A second click on the same role
/// raises the existing window; a click on a different role spawns a new one
/// alongside the first. Previously all roles shared a single <c>_current</c>
/// slot which meant clicking CCS FTP after Main FTP just raised the Main
/// window — you could never have Main and CCS open simultaneously.
///
/// Two launch paths:
/// <list type="bullet">
/// <item><see cref="LaunchMainAsync"/> — direct SFTP to device:22 with the
/// user's SSH credentials. Session tag "main".</item>
/// <item><see cref="LaunchCcsAsync"/> — CCS via the loopback tunnel. Tries
/// SFTP first on <c>CcsSftpPort</c> (tag "ccs-sftp"); if that fails and
/// FTP-ALG credentials are supplied, falls back to FTP on <c>CcsFtpPort</c>
/// (tag "ccs-ftp"). The CCS device name is prefixed with "CCS-" so the
/// FileZilla title distinguishes it from the Main window.</item>
/// </list>
/// </summary>
internal sealed class IpcFtpHost : IFtpIpcHost, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, IpcSession> _sessions = new();
    // Per-tag launch semaphore: serializes the dispose-existing → create-new → StartAsync
    // → store sequence so a second click during StartAsync (which takes seconds for pipe
    // connect + SFTP connect) can't create a duplicate session whose FZ process leaks.
    // Main and CCS launches use separate semaphores so they don't block each other.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _launchGates = new();
    private int _disposed;
    private ISshHostKeyVerifier? _hostKeyVerifier;

    // Bumped at the START of every DisposeAllSessionsAsync (CloseSessionAsync /
    // DisposeAsync) so any LaunchCoreAsync currently parked inside the multi-second
    // StartAsync await can detect that a Close ran during its launch and refuse
    // to publish its session. Without this generation token, a Close that snapshots
    // _sessions WHILE a launch is mid-StartAsync would miss the in-flight session
    // (it isn't in _sessions yet); the launch then completes and stores a now-orphaned
    // session whose FZ window survives the user's Disconnect intent. The launch
    // captures this value BEFORE StartAsync and re-reads it under _gate immediately
    // before storing — the lock makes the read-and-store atomic against another
    // Close racing to bump the generation.
    private long _closeGeneration;

    // Test seam — exposes _closeGeneration for the regression test that verifies
    // DisposeAllSessionsAsync bumps the counter. Volatile read pairs with the
    // Interlocked.Increment writer so the test sees the published value without
    // needing a barrier of its own.
    internal long CloseGenerationForTest => Volatile.Read(ref _closeGeneration);

    public void RegisterHostKeyVerifier(ISshHostKeyVerifier verifier) =>
        _hostKeyVerifier = verifier ?? throw new ArgumentNullException(nameof(verifier));

    /// <summary>
    /// Launch (or raise) a FileZilla session for the main SSH connection.
    /// SFTP over port 22 with the stored user+password.
    /// </summary>
    public async Task<(bool Success, string? Error)> LaunchMainAsync(
        string targetIp,
        string user,
        string password,
        string deviceName,
        string localDir,
        SshHostKeyIdentity? hostKeyIdentity = null,
        CancellationToken ct = default)
    {
        return await LaunchAsync(
            protocol: TransferProtocol.Sftp,
            sftpHost: targetIp,
            sftpPort: 22,
            sftpUser: user,
            sftpPass: password,
            deviceName: deviceName,
            localDir: localDir,
            remoteDir: "/",
            sessionTag: "main",
            hostKeyIdentity: hostKeyIdentity,
            ct: ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Launch (or raise) a FileZilla session for the CCS path.
    /// Tries SFTP on <paramref name="loopbackSftpPort"/> using the real CCS
    /// credentials. If <paramref name="sftpAvailable"/> is false and
    /// <paramref name="ftpSession"/> is non-null, falls back to FTP on
    /// <paramref name="loopbackFtpPort"/> with the session-token credentials
    /// minted by <c>FtpAlgEndpoint.PrepareSession</c>.
    ///
    /// The displayed <paramref name="deviceName"/> is prefixed with "CCS-"
    /// so FileZilla's window title shows e.g. "CCS-N54810" instead of
    /// "N54810", distinguishing the CCS window from the Main window when
    /// both are open for the same tail.
    /// </summary>
    public async Task<(bool Success, string? Error)> LaunchCcsAsync(
        bool sftpAvailable,
        uint loopbackSftpPort,
        uint loopbackFtpPort,
        string ccsUser,
        string ccsPass,
        (string SessionUser, string SessionPass)? ftpSession,
        string deviceName,
        string localDir,
        SshHostKeyIdentity? ccsSftpHostKeyIdentity = null,
        CancellationToken ct = default)
    {
        // Prefix the CCS device name so the FZ window title is visually
        // distinct from the Main window for the same tail.
        var ccsDeviceName = $"CCS-{deviceName}";

        if (sftpAvailable)
        {
            return await LaunchAsync(
                protocol: TransferProtocol.Sftp,
                sftpHost: "127.0.0.1",
                sftpPort: (int)loopbackSftpPort,
                sftpUser: ccsUser,
                sftpPass: ccsPass,
                deviceName: ccsDeviceName,
                localDir: localDir,
                remoteDir: "/",
                sessionTag: "ccs-sftp",
                hostKeyIdentity: ccsSftpHostKeyIdentity,
                ct: ct).ConfigureAwait(false);
        }

        if (ftpSession is null)
        {
            return (false, "CCS FTP session credentials not available");
        }

        return await LaunchAsync(
            protocol: TransferProtocol.Ftp,
            sftpHost: "127.0.0.1",
            sftpPort: (int)loopbackFtpPort,
            sftpUser: ftpSession.Value.SessionUser,
            sftpPass: ftpSession.Value.SessionPass,
            deviceName: ccsDeviceName,
            localDir: localDir,
            remoteDir: "/",
            sessionTag: "ccs-ftp",
            hostKeyIdentity: null,
            ct: ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await DisposeAllSessionsAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Tear down every live session without disposing the host itself. Used
    /// by ConnectionContext only on explicit user disconnect (Disconnect button /
    /// tail switch / tab close / app shutdown) — per spec G8, user intent
    /// kills every FZConnector window, Main and CCS alike. Recovery-driven SSH
    /// drops route through NotifyTransportDetached (signal, not dispose).
    /// </summary>
    public async ValueTask CloseSessionAsync()
    {
        await DisposeAllSessionsAsync().ConfigureAwait(false);
    }

    private async ValueTask DisposeAllSessionsAsync()
    {
        // Bump the close generation BEFORE snapshotting _sessions. Any
        // LaunchCoreAsync currently inside StartAsync (which can take seconds
        // for pipe connect + SFTP/FTP handshake) captured the OLD generation;
        // on completing it will compare against the new value and refuse to
        // store its session in _sessions, then dispose the just-launched
        // session itself. Without this bump, a launch that completes between
        // our snapshot and Close's return would insert a live FZ window into
        // _sessions AFTER we cleared it — surviving the user's "Disconnect"
        // intent and producing the orphaned-FZ-window bug from the swarm review.
        Interlocked.Increment(ref _closeGeneration);

        IpcSession[] toDispose;
        lock (_gate)
        {
            toDispose = _sessions.Values.ToArray();
            _sessions.Clear();
        }
        foreach (var s in toDispose)
        {
            try { await s.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }

    /// <summary>
    /// Remove one specific session from the dictionary and dispose it.
    /// Safe to call when spawning a fresh session in the same slot — only
    /// touches the entry if it still points at <paramref name="session"/>.
    /// </summary>
    private async ValueTask DisposeOneSessionAsync(string sessionTag, IpcSession session)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionTag, out var current) && ReferenceEquals(current, session))
            {
                _sessions.Remove(sessionTag);
            }
        }
        try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
    }

    /// <summary>
    /// Signal every live session that the SSH transport detached. Each
    /// session's <see cref="IpcSession.SignalTransportDetached"/> filters on
    /// <c>IsCcs</c> internally — Main sessions ignore the signal because they
    /// use a direct socket, not the loopback tunnel. Routing here is blind by
    /// design so the IsCcs filter has exactly one home and the two layers can't
    /// drift apart.
    ///
    /// Snapshot under <c>_gate</c>, then iterate without holding the lock —
    /// <see cref="IpcSession.SignalTransportDetached"/> calls
    /// <c>_worker.RequestReconnect()</c> which takes its own locks. Holding
    /// <c>_gate</c> during the fan-out would risk deadlock against
    /// <see cref="LaunchCoreAsync"/> / <see cref="DisposeOneSessionAsync"/>
    /// which also acquire <c>_gate</c>. Per-session exceptions are swallowed
    /// so one bad session can't break the fan-out for the rest.
    /// </summary>
    public void NotifyTransportDetached()
    {
        IpcSession[] snapshot;
        // Hold _gate only long enough to copy the values out — release before
        // iterating so the fan-out can take per-session locks safely.
        lock (_gate) snapshot = _sessions.Values.ToArray();
        foreach (var session in snapshot)
        {
            try { session.SignalTransportDetached(); }
            catch (Exception ex)
            {
                // One bad session cannot break the fan-out — log and continue.
                NetLog.Warn(NetLogCategory.Ipc, "host", "host.notify_detached.fail",
                    $"SignalTransportDetached threw: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Signal every live session that the SSH transport reattached. Wakes any
    /// pending <c>_transportAttached</c> waiters in the CCS backoff loop. As
    /// with <see cref="NotifyTransportDetached"/>, Main sessions early-return
    /// inside <see cref="IpcSession.SignalTransportAttached"/>.
    ///
    /// Same snapshot-and-release pattern: copy under <c>_gate</c>, iterate
    /// outside.
    /// </summary>
    public void NotifyTransportAttached()
    {
        IpcSession[] snapshot;
        lock (_gate) snapshot = _sessions.Values.ToArray();
        foreach (var session in snapshot)
        {
            try { session.SignalTransportAttached(); }
            catch (Exception ex)
            {
                NetLog.Warn(NetLogCategory.Ipc, "host", "host.notify_attached.fail",
                    $"SignalTransportAttached threw: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Test seam — populates <c>_sessions</c> directly without going through
    /// <see cref="LaunchMainAsync"/> / <see cref="LaunchCcsAsync"/>, both of
    /// which spawn fzconnector.exe. Used by IpcFtpHostTransportSignalTests to
    /// verify the fan-out routing without standing up real FZConnector
    /// processes. Not part of the public surface.
    /// </summary>
    internal void TryInsertSessionForTest(string tag, IpcSession session)
    {
        // Same _gate that LaunchCoreAsync / DisposeOneSessionAsync use, so the
        // dict insert is consistent with production paths.
        lock (_gate) _sessions[tag] = session;
    }

    /// <summary>
    /// Test seam — invoked immediately after LaunchCoreAsync constructs a fresh
    /// IpcSession but BEFORE calling StartAsync. The hook lets the close-
    /// generation race test wire <see cref="IpcSession.PipeHostFactory"/> and
    /// <see cref="IpcSession.SpawnFzConnectorOverride"/> on the actual session
    /// the production path is about to launch — without those overrides the
    /// real fzconnector.exe would be required. Production leaves this null.
    /// </summary>
    internal Action<IpcSession>? SessionConfiguratorForTest { get; set; }

    /// <summary>
    /// Test seam — also inject the ITransferClient factory the launched session
    /// uses for both initial connect and reconnect. Set by the close-generation
    /// race test so no real network call is attempted. Production leaves null.
    /// </summary>
    internal Func<LaunchSnapshot, ITransferClient>? ClientFactoryForTest { get; set; }

    private async Task<(bool Success, string? Error)> LaunchAsync(
        TransferProtocol protocol,
        string sftpHost, int sftpPort, string sftpUser, string sftpPass,
        string deviceName, string localDir, string remoteDir,
        string sessionTag, SshHostKeyIdentity? hostKeyIdentity, CancellationToken ct)
    {
        // Capture before waiting for the per-tag gate. A Close/Dispose that
        // runs while this launch is queued must invalidate the queued work;
        // capturing inside LaunchCoreAsync would instead see the already-new
        // generation and let the launch publish after teardown completed.
        long capturedCloseGen = Volatile.Read(ref _closeGeneration);
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "IPC host disposed");

        // Per-tag semaphore serializes the full dispose → create → StartAsync → store
        // sequence. Without this, a second click during StartAsync (which takes seconds
        // for pipe connect + SFTP connect) could create a duplicate session whose FZ
        // process leaks. Main and CCS use separate semaphores so they don't block each other.
        var gate = _launchGates.GetOrAdd(sessionTag, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return (false, "IPC host disposed");
            if (Volatile.Read(ref _closeGeneration) != capturedCloseGen)
                return (false, "Launch aborted — session was closed before startup");

            return await LaunchCoreAsync(protocol, sftpHost, sftpPort, sftpUser, sftpPass,
                deviceName, localDir, remoteDir, sessionTag, hostKeyIdentity,
                capturedCloseGen).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(bool Success, string? Error)> LaunchCoreAsync(
        TransferProtocol protocol,
        string sftpHost, int sftpPort, string sftpUser, string sftpPass,
        string deviceName, string localDir, string remoteDir,
        string sessionTag, SshHostKeyIdentity? hostKeyIdentity,
        long capturedCloseGen)
    {
        // Look up the session for THIS role only. Other roles stay untouched.
        IpcSession? existing;
        lock (_gate) { _sessions.TryGetValue(sessionTag, out existing); }

        if (existing is { IsActive: true })
        {
            if (existing.RaiseExistingWindow())
            {
                NetLog.Info(NetLogCategory.Ipc, sessionTag, "ipc", $"raised existing FZConnector window");
                return (true, null);
            }
            // Window gone (user X'd it) — tear down this slot and spawn fresh.
            await DisposeOneSessionAsync(sessionTag, existing).ConfigureAwait(false);
        }
        else if (existing is not null)
        {
            // Stale half-dead session — clean up this slot before relaunch.
            await DisposeOneSessionAsync(sessionTag, existing).ConfigureAwait(false);
        }

        // LaunchAsync captured the close generation before waiting for the
        // per-tag semaphore. Keep that same admission generation through the
        // slow StartAsync below so both queued and already-running launches are
        // invalidated by any intervening CloseSessionAsync / DisposeAsync.

        var sessionId = $"{sessionTag}_{DateTime.UtcNow:yyyyMMddHHmmssfff}";
        // 2026-04-26: parentToken MUST be CancellationToken.None — NOT `ct`.
        // The caller (FtpModule) passes `_sshModule.SessionToken` as `ct`. That
        // token cancels the moment SshModule.HealthTimerCallback observes loss
        // of the SSH transport (SshModule.cs:388 _sessionCts.Cancel() on the
        // health-loss branch). Pre-v6.5.0, that was correct because each SSH
        // drop tore down the IpcSession entirely. Post-v6.5.0, the supervisor
        // pattern is supposed to OUTLIVE SSH drops — its whole reason for
        // existence is to reconnect across them. Plumbing SessionToken into
        // IpcSession.parentToken cancels _supervisorCts (CreateLinkedTokenSource
        // of _parentToken at IpcSession.cs:252) the instant SSH drops, which
        // exits the supervisor's reconnect loop via the OperationCanceledException
        // catch at IpcSession.cs:502 — silently, no log.
        //
        // Production symptom: after one SSH drop mid-transfer, the FZ window
        // accepts new transfers but the C# router never dispatches them; user
        // sees "stuck at process queue" forever.
        //
        // Lifecycle now driven solely by:
        //   - DisposeAsync → cancels _supervisorCts (IpcSession.cs:289)
        //   - CloseSessionAsync (G8 user-intent) → DisposeAllSessionsAsync → DisposeAsync
        //   - Tab close / app shutdown → ConnectionContext.Dispose chain
        //
        // The original `ct` is still honored for the launch-gate semaphore
        // wait above (cancel a queued launch). The close generation captured
        // before that wait is carried through the final publication check, so
        // a CloseSessionAsync racing this launch still aborts the publish step.
        IpcSession? session = null;
        try
        {
            session = new IpcSession(
                deviceName: deviceName,
                sessionId: sessionId,
                localDir: localDir,
                remoteDir: remoteDir,
                logTag: sessionTag,
                parentToken: CancellationToken.None);

            session.HostKeyVerifier = _hostKeyVerifier;
            session.PendingHostKeyIdentity = hostKeyIdentity;

            // Test seam: lets a test wire PipeHostFactory + SpawnFzConnectorOverride
            // (and optionally ClientFactory) BEFORE StartAsync runs. In production
            // both hooks are null and StartAsync proceeds against the real pipe
            // host and the real fzconnector.exe spawn path.
            SessionConfiguratorForTest?.Invoke(session);
            if (ClientFactoryForTest is not null) session.ClientFactory = ClientFactoryForTest;

            await session.StartAsync(protocol, sftpHost, sftpPort, sftpUser, sftpPass).ConfigureAwait(false);

            // Re-check close generation INSIDE the lock that mutates _sessions.
            // The lock makes the gen-read and the dict-store atomic against a
            // racing DisposeAllSessionsAsync — if that racing Close has not yet
            // bumped the gen at this moment, it must wait for the lock and
            // will then snapshot a _sessions that already contains our session
            // (so it disposes it correctly). If it HAS already bumped, our
            // captured value is stale and we refuse to insert.
            bool acceptIntoDict;
            lock (_gate)
            {
                if (Volatile.Read(ref _closeGeneration) != capturedCloseGen)
                {
                    // A Close ran during our StartAsync. Refuse to publish —
                    // the user's Disconnect intent must win. Dispose happens
                    // OUTSIDE the lock below because IpcSession.DisposeAsync
                    // is async (awaits supervisor exit, fzconnector teardown,
                    // pipe drain) and holding _gate across an await would
                    // deadlock other host operations.
                    acceptIntoDict = false;
                }
                else
                {
                    _sessions[sessionTag] = session;
                    // The dictionary now owns the session. Clear this local so
                    // the failure-safe finally does not dispose the live launch.
                    session = null;
                    acceptIntoDict = true;
                }
            }

            if (!acceptIntoDict)
            {
                NetLog.Info(NetLogCategory.Ipc, sessionTag, "ipc.launch.aborted_by_close",
                    "CloseSessionAsync ran during StartAsync — disposing in-flight launch instead of storing.");
                // Dispose the just-launched session ourselves. The Close that
                // bumped the gen never saw our session in _sessions (we hadn't
                // stored it yet), so it can't dispose it for us — we own the
                // cleanup. Swallow exceptions: DisposeAsync is best-effort and
                // we're already on the failure path.
                return (false, "Launch aborted — session was closed during startup");
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            NetLog.Error(NetLogCategory.Ipc, sessionTag, "ipc", $"launch failed", ex);
            return (false, ex.Message);
        }
        finally
        {
            if (session is not null)
                try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }
}
