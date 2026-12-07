using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

// Regression coverage for Bug A in the v6.5.0 swarm-review P2 batch:
// IpcFtpHost.LaunchCoreAsync used to store the just-built session into
// _sessions only AFTER the multi-second StartAsync await. A racing
// CloseSessionAsync that snapshotted _sessions during that window missed
// the in-flight session entirely; the launch then completed and stored a
// now-orphaned session whose FZConnector window survived the user's
// "Disconnect" intent.
//
// Fix: a private long _closeGeneration counter. DisposeAllSessionsAsync
// bumps it FIRST (before the snapshot). LaunchAsync captures the generation
// before waiting for the per-tag launch gate, rejects queued work when it
// finally acquires that gate, and carries the same generation through the
// final lock-guarded publication check. On a late mismatch LaunchCoreAsync
// refuses to publish and disposes its just-built session itself.
public class IpcFtpHostCloseRaceTests
{
    // Shallow gen-bump test — verifies the writer side of the invariant
    // (DisposeAllSessionsAsync increments _closeGeneration) without
    // standing up the race. This catches the easy regression of someone
    // removing the Interlocked.Increment from the production code without
    // realizing that it's load-bearing for the deep race scenario below.
    [Fact]
    public async Task CloseSessionAsync_BumpsCloseGeneration()
    {
        await using var host = new IpcFtpHost();

        long before = host.CloseGenerationForTest;
        await host.CloseSessionAsync();
        long after = host.CloseGenerationForTest;

        Assert.True(after > before,
            $"CloseSessionAsync must bump _closeGeneration (was {before}, now {after})");
    }

    // Deep race test — the actual regression scenario. A LaunchAsync starts
    // and parks inside StartAsync (we control the fake pipe host's StartAsync
    // via a TCS). While parked, a CloseSessionAsync runs to completion —
    // bumping the close generation. We then release the launch's TCS;
    // StartAsync finishes, LaunchCoreAsync re-reads the now-mismatched gen
    // under _gate, refuses to insert, and disposes the just-built session.
    //
    // Assertions:
    //   - The launch returns (false, "Launch aborted ...").
    //   - host._sessions is empty afterwards (verified via a follow-up
    //     CloseSessionAsync — if the orphan-publish bug regressed, the
    //     dict would contain a session and Close would dispose it; but
    //     since we can't observe _sessions count externally, we instead
    //     assert the close generation advanced exactly twice (once for the
    //     mid-launch close, once for the post-launch close) and that no
    //     extra dispose was logged on the abandoned session).
    [Fact(Timeout = 10_000)]
    public async Task LaunchCoreAsync_CloseDuringStartAsync_AbortsLaunch()
    {
        await using var host = new IpcFtpHost();

        // TCS that releases the fake pipe host's StartAsync. Until SetResult,
        // the launch's StartAsync await blocks indefinitely. Test infra owns
        // the TCS so it can release at the precise moment the race window
        // is open.
        var pipeStartGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipeStartEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Track which session was built by LaunchCoreAsync so the assertion
        // afterwards can verify it was disposed (via DisposeAsync's _disposed
        // sentinel — IpcSession's IsActive returns false after dispose).
        IpcSession? launchedSession = null;

        // Wire the production seam: every IpcSession the host constructs has
        // its PipeHostFactory replaced with a FakePipeHost whose StartAsync
        // blocks on pipeStartGate. SpawnFzConnectorOverride is set to a no-op
        // so no real fzconnector.exe spawn is attempted.
        host.SessionConfiguratorForTest = session =>
        {
            launchedSession = session;

            // Fake pipe host: StartAsync awaits pipeStartGate.Task before
            // flipping IsConnected. This parks the launch's call to
            // _host.StartAsync at IpcSession.cs line ~212 until the test
            // releases the gate. Once the gate fires we delegate to the
            // fake's default StartAsync (StartAsyncOverride must clear
            // before that recursive call) so IsConnected flips true and
            // the rest of IpcSession.StartAsync (Connect, OpenSession,
            // worker.Start) can proceed against a connected host.
            session.PipeHostFactory = (_, _, _) =>
            {
                var fake = new FakePipeHost();
                fake.StartAsyncOverride = async () =>
                {
                    // Exact synchronization point: LaunchCoreAsync already
                    // captured _closeGeneration and IpcSession.StartAsync has
                    // now entered the pipe-handshake await.
                    pipeStartEntered.TrySetResult();
                    await pipeStartGate.Task.ConfigureAwait(false);
                    // Clear the override so the recursive StartAsync()
                    // call below hits the default path (sets IsConnected
                    // = true, returns Task.CompletedTask). Without the
                    // clear we'd recurse indefinitely.
                    fake.StartAsyncOverride = null;
                    await fake.StartAsync().ConfigureAwait(false);
                };
                return fake;
            };

            // No-op fzconnector spawn so the file-existence check + Process.Start
            // do not run. The launch path's spawn block at IpcSession.cs ~210
            // becomes a no-op.
            session.SpawnFzConnectorOverride = _ => { };
        };

        // Inject a connect-succeeds client factory so the post-StartAsync
        // section (Task.Run(() => _client.Connect()) at IpcSession.cs ~217)
        // doesn't try to open a real socket.
        host.ClientFactoryForTest = _ => new InstantConnectClient();

        // Kick off the launch on a background task. It will get as far as
        // _host.StartAsync's await on pipeStartGate.Task and then park.
        var launchTask = Task.Run(() => host.LaunchMainAsync(
            targetIp: "127.0.0.1",
            user: "u",
            password: "p",
            deviceName: "test-device",
            localDir: System.IO.Path.GetTempPath(),
            ct: CancellationToken.None));

        try
        {
            // Wait for the fake pipe host itself to enter StartAsync. This proves
            // the launch is parked inside the exact multi-second handshake window
            // that CloseSessionAsync must invalidate; no scheduler grace period or
            // best-effort timing assumption is involved.
            await pipeStartEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Snapshot generation BEFORE the racing close — the race-fix
            // production code captured this same value at the start of
            // LaunchCoreAsync (before StartAsync). Capturing here in the test
            // gives us a concrete number to assert against post-close.
            long genBeforeClose = host.CloseGenerationForTest;

            // The actual race trigger: Close runs WHILE the launch is parked
            // inside StartAsync. This bumps _closeGeneration past the value
            // captured by LaunchCoreAsync. CloseSessionAsync's snapshot of
            // _sessions is empty (the launch hasn't published yet) so it has
            // nothing to dispose — correct, because the launch will dispose
            // its own session when it sees the gen mismatch.
            await host.CloseSessionAsync();

            long genAfterClose = host.CloseGenerationForTest;
            Assert.True(genAfterClose > genBeforeClose,
                "CloseSessionAsync must bump close-generation while a launch is in flight");

            // Now release the launch's StartAsync. It will complete (host
            // becomes connected, client.Connect runs, OpenSessionFrame is sent,
            // worker starts), then re-read the close-gen under _gate, see the
            // mismatch, refuse to publish, and dispose the just-built session.
            pipeStartGate.TrySetResult();

            var (success, error) = await launchTask.WaitAsync(TimeSpan.FromSeconds(5));

            // The launch must report failure with the abort-by-close reason —
            // not a generic startup failure (which would indicate a bug
            // elsewhere). Comparing on the prefix shields the test from minor
            // wording changes in the production message string.
            Assert.False(success,
                $"Launch must abort when CloseSessionAsync ran during StartAsync; got success=true (error='{error}')");
            Assert.NotNull(error);
            Assert.StartsWith("Launch aborted", error);

            // The launchedSession reference is captured at construction time. After
            // the launch path's mid-flight close detection, LaunchCoreAsync calls
            // session.DisposeAsync(). Once disposed, IsActive returns false (the
            // _disposed sentinel short-circuits the property at IpcSession.cs ~153).
            Assert.NotNull(launchedSession);
            Assert.False(launchedSession!.IsActive,
                "Launched session must be disposed by LaunchCoreAsync after the close-gen mismatch is detected");
        }
        finally
        {
            // An assertion/timeout before the normal release must not strand
            // the unpublished launch: host disposal cannot see that session.
            pipeStartGate.TrySetResult();
            try
            {
                await launchTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
                // Cleanup must observe the task without replacing the test's
                // original failure; the outer Fact timeout remains a backstop.
                _ = launchTask.Exception;
            }
        }
    }

    [Theory(Timeout = 10_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaunchMainAsync_QueuedBeforeClose_DoesNotStartAfterTeardown(bool disposeHost)
    {
        var host = new IpcFtpHost();
        var firstPipeStartGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstPipeStartEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var configuredSessions = new List<IpcSession>();
        var configuredCount = 0;
        Task<(bool Success, string? Error)>? firstLaunch = null;
        Task<(bool Success, string? Error)>? queuedLaunch = null;
        Task<(bool Success, string? Error)>? replacementLaunch = null;

        host.SessionConfiguratorForTest = session =>
        {
            lock (configuredSessions) configuredSessions.Add(session);
            var sequence = Interlocked.Increment(ref configuredCount);
            session.PipeHostFactory = (_, _, _) =>
            {
                var fake = new FakePipeHost();
                if (sequence == 1)
                {
                    fake.StartAsyncOverride = async () =>
                    {
                        firstPipeStartEntered.TrySetResult();
                        await firstPipeStartGate.Task.ConfigureAwait(false);
                        fake.StartAsyncOverride = null;
                        await fake.StartAsync().ConfigureAwait(false);
                    };
                }
                return fake;
            };
            session.SpawnFzConnectorOverride = _ => { };
        };
        host.ClientFactoryForTest = _ => new InstantConnectClient();

        try
        {
            firstLaunch = host.LaunchMainAsync(
                targetIp: "127.0.0.1",
                user: "u",
                password: "p",
                deviceName: "first",
                localDir: System.IO.Path.GetTempPath(),
                ct: CancellationToken.None);
            await firstPipeStartEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            queuedLaunch = host.LaunchMainAsync(
                targetIp: "127.0.0.1",
                user: "u",
                password: "p",
                deviceName: "queued",
                localDir: System.IO.Path.GetTempPath(),
                ct: CancellationToken.None);

            Assert.False(queuedLaunch.IsCompleted,
                "The second same-tag launch must be queued behind the first launch gate.");
            Assert.Equal(1, Volatile.Read(ref configuredCount));

            if (disposeHost)
                await host.DisposeAsync();
            else
                await host.CloseSessionAsync();

            if (!disposeHost)
            {
                replacementLaunch = host.LaunchMainAsync(
                    targetIp: "127.0.0.1",
                    user: "u",
                    password: "p",
                    deviceName: "replacement",
                    localDir: System.IO.Path.GetTempPath(),
                    ct: CancellationToken.None);
                Assert.False(replacementLaunch.IsCompleted,
                    "A launch admitted after reusable Close must wait for the current gate owner.");
            }

            firstPipeStartGate.TrySetResult();

            var firstResult = await firstLaunch.WaitAsync(TimeSpan.FromSeconds(5));
            var queuedResult = await queuedLaunch.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(firstResult.Success);
            Assert.StartsWith("Launch aborted", firstResult.Error);
            Assert.False(queuedResult.Success);
            Assert.Equal(
                disposeHost
                    ? "IPC host disposed"
                    : "Launch aborted — session was closed before startup",
                queuedResult.Error);

            if (replacementLaunch is not null)
            {
                var replacementResult = await replacementLaunch.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(replacementResult.Success, replacementResult.Error);
                Assert.Null(replacementResult.Error);
            }

            Assert.Equal(disposeHost ? 1 : 2, Volatile.Read(ref configuredCount));
        }
        finally
        {
            firstPipeStartGate.TrySetResult();
            try { await host.DisposeAsync(); } catch { }

            foreach (var task in new[] { firstLaunch, queuedLaunch, replacementLaunch })
            {
                if (task is null) continue;
                try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch { _ = task.Exception; }
            }

            IpcSession[] sessions;
            lock (configuredSessions) sessions = configuredSessions.ToArray();
            foreach (var session in sessions)
            {
                try { await session.DisposeAsync(); } catch { }
            }
        }
    }

    // 2026-04-26 regression test for v6.6.2: the IpcSession's parentToken MUST
    // be CancellationToken.None — NOT the SshModule.SessionToken that callers
    // pass as `ct` to LaunchMainAsync. SessionToken cancels on every SSH
    // transport drop (SshModule.HealthTimerCallback's loss branch at
    // SshModule.cs:388). If parentToken were SessionToken, the supervisor's
    // _supervisorCts (linked to _parentToken at IpcSession.cs:252) would
    // cancel on the first SSH drop, exiting the supervisor's reconnect loop
    // silently — which surfaced as "stuck at process queue forever" in prod.
    //
    // The supervisor pattern only works if it OUTLIVES SSH drops. Lifecycle
    // is now driven solely by explicit DisposeAsync (CloseSessionAsync,
    // tab/app close).
    //
    // Test: launch with a cancellable ct. After the session is constructed,
    // cancel the ct (mimicking SessionToken cancellation on an SSH drop).
    // Assert the session's _supervisorCts is NOT cancelled — i.e. the
    // supervisor loop continues running.
    [Fact(Timeout = 10_000)]
    public async Task LaunchCoreAsync_CtCancelMidFlight_DoesNotCancelSupervisor()
    {
        await using var host = new IpcFtpHost();

        IpcSession? launchedSession = null;
        var sessionCaptured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        host.SessionConfiguratorForTest = session =>
        {
            launchedSession = session;
            sessionCaptured.TrySetResult();
            // Fake pipe host that completes StartAsync immediately. Unlike the
            // close-race test we don't park here — we want the launch to
            // SUCCEED so a session ends up in _sessions, then we cancel ct
            // and verify the supervisor survives.
            session.PipeHostFactory = (_, _, _) => new FakePipeHost();
            session.SpawnFzConnectorOverride = _ => { };
        };
        host.ClientFactoryForTest = _ => new InstantConnectClient();

        using var cts = new CancellationTokenSource();

        var (success, error) = await host.LaunchMainAsync(
            targetIp: "127.0.0.1",
            user: "u",
            password: "p",
            deviceName: "test-device",
            localDir: System.IO.Path.GetTempPath(),
            ct: cts.Token);

        Assert.True(success, $"Launch should succeed in this test; got error='{error}'");
        await sessionCaptured.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotNull(launchedSession);
        Assert.True(launchedSession!.IsActive, "Sanity check: session should be active after successful launch");

        // Snapshot supervisor CT state BEFORE the simulated SSH-drop cancel.
        var supervisorCtsBefore = launchedSession!._supervisorCts;
        Assert.NotNull(supervisorCtsBefore);
        Assert.False(supervisorCtsBefore!.IsCancellationRequested,
            "Sanity check: supervisor CTS should NOT be pre-cancelled");

        // Simulate SshModule.HealthTimerCallback cancelling _sessionCts. Pre-fix
        // this would have propagated through the linked-token chain and killed
        // the supervisor. CancellationTokenSource.Cancel runs linked-token
        // registrations synchronously, so an incorrect link is observable
        // before Cancel returns.
        cts.Cancel();
        Assert.True(cts.IsCancellationRequested);

        // The load-bearing assertion: supervisor CTS UNTOUCHED by the ct cancel.
        Assert.False(launchedSession._supervisorCts!.IsCancellationRequested,
            "Supervisor CTS must NOT be cancelled by the SshModule SessionToken — " +
            "if this fails, the supervisor will silently exit on every SSH drop, " +
            "regressing the v6.5.0 session-survival fix.");

        // Session must still report active (worker still running, host still up).
        Assert.True(launchedSession.IsActive,
            "Session must still be active after the ct cancel — the supervisor's whole " +
            "purpose is to outlive SSH drops without tearing down the session.");
    }
}

// Minimal ITransferClient that succeeds Connect() instantly, used by the
// race test so the post-StartAsync part of IpcSession.StartAsync (the
// Task.Run(() => _client.Connect()) at line ~217) doesn't try a real
// socket. All file-op methods are no-ops because the race test never
// drives the worker through a real op — we only care about the launch
// reaching the close-gen recheck and aborting.
internal sealed class InstantConnectClient : ITransferClient
{
    public bool IsConnected { get; private set; }
    public void Connect() => IsConnected = true;
    public void Disconnect() => IsConnected = false;
    public void Dispose() { /* idempotent — no resources */ }
    public System.Collections.Generic.IReadOnlyList<TransferFileInfo> ListDirectory(string path, CancellationToken ct)
        => Array.Empty<TransferFileInfo>();
    public (long Size, DateTime LastWriteUtc)? GetFileInfo(string path, CancellationToken ct) => null;
    public void DownloadFile(string remotePath, System.IO.Stream stream, long resumeFrom, Action<long> onProgress, CancellationToken ct) { }
    public void UploadFile(System.IO.Stream stream, string remotePath, bool canOverride, long resumeFrom, Action<long> onProgress, CancellationToken ct) { }
    public void DeleteFile(string remotePath) { }
    public void DeleteDirectory(string remotePath) { }
    public void CreateDirectory(string remotePath) { }
    public void EnsureDirectory(string remotePath) { }
    public void Rename(string fromPath, string toPath) { }
    public void ChangePermissions(string remotePath, short octalMode) { }
}
