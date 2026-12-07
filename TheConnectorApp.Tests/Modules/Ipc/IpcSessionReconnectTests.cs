using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

// Three scenario tests for IpcSession.ReconnectAsync real implementation.
// All use ReconnectTestHarness which drives a real IpcSession with injected
// fakes so no real network or FZConnector process is involved.
public class IpcSessionReconnectTests
{
    // Scenario 1: Attempt 0 fires immediately and succeeds. v6.7.0 inverts
    // the original "session_id changes" invariant — SessionId is now PRESERVED
    // across an SSH-transport reconnect (per the 2026-04-27 architecture
    // change documented in IpcSession.DoSingleReconnectAttemptAsync). This
    // test now pins the new contract: the supervisor still sends a fresh
    // OpenSessionFrame on reconnect (so the C++ side gets its handshake-ack
    // and we get the integrity check from the session_ack reply), BUT that
    // frame carries the SAME session_id as the initial launch's frame. The
    // C++ HandleOpenSession is idempotent for an unchanged id (no cache
    // invalidation, no local_dir reset). Tests rely on _reconnectCount to
    // detect that a reconnect actually happened, since SessionId no longer
    // mutates as the signal.
    [Fact(Timeout = 10_000)]
    public async Task ImmediateSuccess_EmitsOneOpenSessionWithSameId()
    {
        await using var harness = new ReconnectTestHarness();
        await harness.StartAsync();

        harness.SetConnectBehavior(ConnectBehaviorValue.AlwaysSucceeds);
        var originalId = harness.OriginalSessionId;

        harness.TriggerFault(new Exception("test transport fault"));

        // Wait for the supervisor to commit the reconnect — _reconnectCount
        // increments inside DoSingleReconnectAttemptAsync's atomic commit.
        await harness.WaitForReconnectCompleteAsync(TimeSpan.FromSeconds(8));

        // SessionId is preserved across reconnect — the load-bearing v6.7
        // invariant. If this fails, either SessionId was mutated (regression
        // to the v6.5/v6.6 behavior) or the harness's wait fired without an
        // actual swap.
        Assert.Equal(originalId, harness.CurrentSessionId);

        // Two OpenSessionFrames total: one from the initial StartAsync, one
        // from the reconnect. BOTH carry the same session_id — the second
        // is the C++-side idempotent re-handshake.
        var opens = harness.SentFrames.OfType<OpenSessionFrame>().ToList();
        Assert.Equal(2, opens.Count);
        Assert.All(opens, f => Assert.Equal(originalId, f.SessionId));
    }

    // Scenario 2: Multiple reconnect attempts fail before the final one succeeds.
    // The shared counter starts at 1 after the initial StartAsync connect, so
    // FailsUntil(4) causes 3 reconnect failures (counter values 2, 3, 4) before
    // the 4th reconnect attempt (counter=5) succeeds. Total connect calls = 5.
    // Verify ConnectAttempts == 5 and the production backoff loop emitted exactly
    // three "Reconnect failed — retrying in Ns" LogFrames with delays 5s, 15s, 30s
    // in order. The 4th reconnect attempt succeeds, so no 4th "retrying" frame appears.
    [Fact(Timeout = 10_000)]
    public async Task NthAttemptSuccess_FollowsBackoffCadence()
    {
        await using var harness = new ReconnectTestHarness();
        await harness.StartAsync();

        // FailsUntil(4): the shared counter (1-based) already sat at 1 after the
        // initial StartAsync connect (which succeeded). Reconnect attempts increment
        // it to 2, 3, 4 (all fail) then 5 (succeeds). Three reconnect failures total.
        harness.SetConnectBehavior(ConnectBehaviorValue.FailsUntil(4));

        harness.TriggerFault(new Exception("test transport fault"));

        // Each timer registration proves the preceding reconnect attempt ran,
        // failed, emitted its status, and parked on the exact next backoff.
        await harness.WaitForBackoffTimerAsync(1, TimeSpan.FromSeconds(5));
        harness.AdvanceClock(TimeSpan.FromSeconds(5));
        await harness.WaitForBackoffTimerAsync(2, TimeSpan.FromSeconds(15));
        harness.AdvanceClock(TimeSpan.FromSeconds(15));
        await harness.WaitForBackoffTimerAsync(3, TimeSpan.FromSeconds(30));

        // Reconnect attempt 3 succeeds after the 30s wait, so it does not
        // register another timer.
        harness.AdvanceClock(TimeSpan.FromSeconds(30));

        // Wait for the successful reconnect attempt to commit.
        await harness.WaitForReconnectCompleteAsync(TimeSpan.FromSeconds(8));

        // 1 initial + 3 failed reconnects + 1 successful reconnect = 5 total.
        Assert.Equal(5, harness.ConnectAttempts);

        // Verify the production backoff loop's actual "retrying in Ns" LogFrames —
        // not the test's own AdvanceAndYieldAsync inputs. This catches a wrong
        // backoff schedule in production code regardless of what the test advances.
        var retryLogFrames = harness.SentFrames
            .OfType<LogFrame>()
            .Where(f => f.Text.StartsWith("Reconnect failed"))
            .Select(f => f.Text)
            .ToList();
        // Exactly 3 retry-delay frames: one after each of the 3 failed reconnect
        // attempts. The 4th reconnect attempt succeeds, so no 4th frame appears.
        Assert.Equal(3, retryLogFrames.Count);
        Assert.Contains("retrying in 5s",  retryLogFrames[0]);
        Assert.Contains("retrying in 15s", retryLogFrames[1]);
        Assert.Contains("retrying in 30s", retryLogFrames[2]);
    }

    // Scenario 3: Connect always fails; cancel the supervisor CTS after 2 backoff
    // cycles. Verify the supervisor exits cleanly (ReconnectAsync → false), no
    // new worker is constructed, original worker reference has been cleaned up.
    [Fact(Timeout = 10_000)]
    public async Task CancellationMidBackoff_ReturnsFalseNoNewWorker()
    {
        await using var harness = new ReconnectTestHarness();
        await harness.StartAsync();

        harness.SetConnectBehavior(ConnectBehaviorValue.AlwaysFails);

        harness.TriggerFault(new Exception("test transport fault"));

        // Registration 1 proves attempt 0 failed and is waiting 5s. Advancing
        // it, then observing registration 2, proves attempt 1 also failed and
        // is parked on the 15s backoff before cancellation.
        await harness.WaitForBackoffTimerAsync(1, TimeSpan.FromSeconds(5));
        harness.AdvanceClock(TimeSpan.FromSeconds(5));
        await harness.WaitForBackoffTimerAsync(2, TimeSpan.FromSeconds(15));

        // Cancel — supervisor should exit ReconnectWithBackoffAsync cleanly
        // when cancellation releases the pending fake-time delay.
        harness.CancelSupervisor();

        // Wait for supervisor to exit.
        await harness.WaitForSupervisorExitAsync(TimeSpan.FromSeconds(5));

        // No new worker — the original was nulled out during the single
        // DoSingleReconnectAttemptAsync that ran. The session has no live worker.
        Assert.Null(harness.CurrentWorker);
        // One initial connect plus exactly attempts 0 and 1 before cancellation.
        Assert.Equal(3, harness.ConnectAttempts);
    }
}

// -----------------------------------------------------------------------
// ConnectBehaviorValue — describes how MockTransferClient.Connect() behaves.
// Three modes: always succeeds, always fails, or fails the first N calls.
// -----------------------------------------------------------------------

internal enum ConnectBehaviorKind { AlwaysSucceeds, AlwaysFails, FailsUntilN }

internal sealed class ConnectBehaviorValue
{
    public ConnectBehaviorKind Kind { get; init; }
    // For FailsUntilN: fail the first FailCount calls, then succeed.
    public int FailCount { get; init; }

    public static ConnectBehaviorValue AlwaysSucceeds => new() { Kind = ConnectBehaviorKind.AlwaysSucceeds };
    public static ConnectBehaviorValue AlwaysFails    => new() { Kind = ConnectBehaviorKind.AlwaysFails };
    public static ConnectBehaviorValue FailsUntil(int n) =>
        new() { Kind = ConnectBehaviorKind.FailsUntilN, FailCount = n };
}

// -----------------------------------------------------------------------
// SharedCounter — boxed int so MockTransferClient can share an attempt
// counter with the harness across multiple per-reconnect client instances.
// -----------------------------------------------------------------------

internal sealed class SharedCounter
{
    private int _value;
    // Atomically increments and returns the new value (1-based).
    public int Increment() => Interlocked.Increment(ref _value);
    public int Current    => Volatile.Read(ref _value);
}

// -----------------------------------------------------------------------
// MockTransferClient — programmable Connect() for reconnect tests.
// Uses a SharedCounter so FailsUntilN checks the harness-level attempt
// number across all per-reconnect MockTransferClient instances, not a
// per-instance counter that resets to zero on each new client creation.
// -----------------------------------------------------------------------

internal sealed class MockTransferClient : ITransferClient
{
    private readonly ConnectBehaviorValue _behavior;
    private readonly Action<int>? _beforeConnectResult;
    // Shared with the harness — incremented on every Connect() call regardless
    // of which MockTransferClient instance this is (one per reconnect attempt).
    private readonly SharedCounter _globalCounter;

    // The harness passes a SharedCounter that persists across all per-reconnect
    // client instances. This ensures FailsUntilN uses the global attempt number.
    public MockTransferClient(
        ConnectBehaviorValue behavior,
        SharedCounter globalCounter,
        Action<int>? beforeConnectResult = null)
    {
        _behavior            = behavior;
        _globalCounter       = globalCounter;
        _beforeConnectResult = beforeConnectResult;
    }

    public bool IsConnected { get; private set; }

    public void Connect()
    {
        int attempt = _globalCounter.Increment();
        _beforeConnectResult?.Invoke(attempt);
        switch (_behavior.Kind)
        {
            case ConnectBehaviorKind.AlwaysSucceeds:
                IsConnected = true;
                return;
            case ConnectBehaviorKind.AlwaysFails:
                throw new Exception("MockTransferClient: forced connect failure");
            case ConnectBehaviorKind.FailsUntilN:
                // Fail the first FailCount global attempts; succeed afterwards.
                if (attempt <= _behavior.FailCount)
                    throw new Exception($"MockTransferClient: forced connect failure (attempt {attempt}/{_behavior.FailCount})");
                IsConnected = true;
                return;
        }
    }

    public void Disconnect() => IsConnected = false;
    public void Dispose() { }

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

// -----------------------------------------------------------------------
// CapturingClient — decorator wrapping a production-built ITransferClient.
// Used by ReconnectTestHarness's ClientFactory override to intercept Connect()
// (so no real network call) while preserving the inner real client for type
// assertions (Assert.IsType<FtpTransferClient>(harness.LastConstructedClient)).
//
// The decorator forwards Dispose() to the inner real client because
// SftpTransferClient and FtpTransferClient both treat dispose-without-connect
// as safe (Renci's SftpClient ctor and FluentFTP's FtpClient ctor are lazy —
// neither opens a socket on construction).
//
// All non-Connect ITransferClient members forward to the inner client. None of
// the existing reconnect tests exercise file-op methods (ListDirectory,
// DownloadFile, etc.) — those tests focus on the supervisor's reconnect loop
// and only call Connect() / Dispose() through the worker. The forwards exist
// for completeness so future tests that DO exercise file ops on the harness
// can rely on the wrapper being a transparent decorator.
// -----------------------------------------------------------------------

internal sealed class CapturingClient : ITransferClient
{
    // The production-built inner client (e.g. SftpTransferClient or
    // FtpTransferClient). Tests assert on this via
    // ReconnectTestHarness.LastConstructedClient.
    private readonly ITransferClient _inner;
    // Connect-time behavior — controls whether Connect() succeeds, fails, or
    // fails-until-N. Same ConnectBehaviorValue used by MockTransferClient.
    private readonly ConnectBehaviorValue _behavior;
    // Shared counter — Connect() increments this exactly once per call so
    // FailsUntilN logic spans all per-reconnect CapturingClient instances.
    private readonly SharedCounter _globalCounter;
    // Tracks whether Connect() was successful so IsConnected returns the
    // right value without delegating to _inner.IsConnected (which would
    // require the inner client to have actually connected).
    private bool _isConnected;

    public CapturingClient(ITransferClient inner, ConnectBehaviorValue behavior, SharedCounter globalCounter)
    {
        _inner         = inner;
        _behavior      = behavior;
        _globalCounter = globalCounter;
    }

    public bool IsConnected => _isConnected;

    public void Connect()
    {
        // Increment the shared counter on every Connect() call, regardless of
        // outcome. Existing FailsUntilN tests count global attempts across all
        // per-reconnect client instances.
        int attempt = _globalCounter.Increment();
        switch (_behavior.Kind)
        {
            case ConnectBehaviorKind.AlwaysSucceeds:
                _isConnected = true;
                return;
            case ConnectBehaviorKind.AlwaysFails:
                throw new Exception("CapturingClient: forced connect failure");
            case ConnectBehaviorKind.FailsUntilN:
                // Fail the first FailCount global attempts; succeed afterwards.
                if (attempt <= _behavior.FailCount)
                    throw new Exception($"CapturingClient: forced connect failure (attempt {attempt}/{_behavior.FailCount})");
                _isConnected = true;
                return;
        }
    }

    public void Disconnect() => _isConnected = false;

    // Forward Dispose() to the real inner client. Both SftpTransferClient and
    // FtpTransferClient handle Dispose-without-Connect safely:
    //   - SftpTransferClient.Dispose() → Disconnect() (idempotent IsConnected check)
    //     then _client.Dispose() (Renci SftpClient with no live connection — safe)
    //   - FtpTransferClient.Dispose() → Disconnect() (idempotent IsConnected check)
    //     then _client.Dispose() (FluentFTP FtpClient with no live connection — safe)
    public void Dispose()
    {
        try { _inner.Dispose(); } catch { }
    }

    // File-op methods forward to the real inner client. None of the existing
    // reconnect tests call these — they exist for completeness so the wrapper
    // is a transparent decorator if future tests exercise file ops.
    public IReadOnlyList<TransferFileInfo> ListDirectory(string path, CancellationToken ct)
        => _inner.ListDirectory(path, ct);
    public (long Size, DateTime LastWriteUtc)? GetFileInfo(string path, CancellationToken ct)
        => _inner.GetFileInfo(path, ct);
    public void DownloadFile(string remotePath, System.IO.Stream stream, long resumeFrom, Action<long> onProgress, CancellationToken ct)
        => _inner.DownloadFile(remotePath, stream, resumeFrom, onProgress, ct);
    public void UploadFile(System.IO.Stream stream, string remotePath, bool canOverride, long resumeFrom, Action<long> onProgress, CancellationToken ct)
        => _inner.UploadFile(stream, remotePath, canOverride, resumeFrom, onProgress, ct);
    public void DeleteFile(string remotePath)        => _inner.DeleteFile(remotePath);
    public void DeleteDirectory(string remotePath)   => _inner.DeleteDirectory(remotePath);
    public void CreateDirectory(string remotePath)   => _inner.CreateDirectory(remotePath);
    public void EnsureDirectory(string remotePath)   => _inner.EnsureDirectory(remotePath);
    public void Rename(string fromPath, string toPath) => _inner.Rename(fromPath, toPath);
    public void ChangePermissions(string remotePath, short octalMode)
        => _inner.ChangePermissions(remotePath, octalMode);
}

// -----------------------------------------------------------------------
// ReconnectTestHarness — drives a real IpcSession with all fakes injected.
// -----------------------------------------------------------------------

internal sealed class ReconnectTestHarness : IAsyncDisposable
{
    private readonly ObservableFakeTimeProvider _clock = new();
    private IpcSession? _session;
    private ConnectBehaviorValue _behaviorValue = ConnectBehaviorValue.AlwaysSucceeds;

    // Shared connect-attempt counter across all client instances created by
    // this harness. Each Connect() call increments this once so FailsUntilN
    // logic uses the global count, not a per-instance counter that resets to
    // zero on each new client.
    private readonly SharedCounter _connectCounter = new();

    // Captured ctor params — control which protocol/credentials the harness
    // runs StartAsync against and which session tag (CCS vs main) the IpcSession
    // constructs. Defaults preserve the original parameterless behavior so the
    // existing 8 tests in this assembly continue to work without modification.
    private readonly TransferProtocol _protocol;
    private readonly string _sessionTag;
    private readonly string _user;
    private readonly string _password;

    // Captured production default for the ClientFactory. Read BEFORE the
    // harness overrides ClientFactory so the override can invoke this and
    // exercise the real LaunchSnapshot.Protocol → ITransferClient switch in
    // production code. If a future bug changes the production switch (e.g.
    // Ftp → SftpTransferClient by mistake), assertions on
    // LastConstructedClient catch it because realClient is what production
    // built, not what the test mocked.
    private Func<LaunchSnapshot, ITransferClient>? _productionDefaultFactory;

    public string OriginalSessionId { get; private set; } = "";
    public TransferWorker? OriginalWorker { get; private set; }
    public FakePipeHost FakeHost { get; } = new();

    // Test seam — exposes the wrapped IpcSession so tests that need to insert
    // it into an external host's session dict (e.g. IpcFtpHostTransportSignalTests'
    // live fan-out test) can do so via host.TryInsertSessionForTest. Throws if
    // StartAsync hasn't run yet — _session is built inside StartAsync.
    internal IpcSession Session => _session
        ?? throw new InvalidOperationException("Call StartAsync before reading Session.");

    // Read current session state.
    public string CurrentSessionId  => _session!.SessionId;
    public TransferWorker? CurrentWorker => _session!._worker;
    public int ConnectAttempts => _connectCounter.Current;
    public IReadOnlyList<object> SentFrames => FakeHost.SentFrames;

    // Set on every ClientFactory invocation by the harness's CapturingClient
    // wiring. Tests assert on these to verify production's default factory
    // built the right concrete type and saw the right snapshot fields.
    // LastConstructedClient is the inner real client (production-built, e.g.
    // SftpTransferClient or FtpTransferClient), NOT the CapturingClient wrapper.
    public ITransferClient? LastConstructedClient { get; private set; }
    public LaunchSnapshot? LastSnapshotPassedToFactory { get; private set; }

    // Count of ClientFactory invocations seen by the harness override lambda.
    // Each call to production's ClientFactory(snapshot) increments this exactly
    // once. Protocol-preservation tests assert this == 2 after a single reconnect
    // (1 from the initial StartAsync factory call + 1 from the reconnect factory
    // call) — catches a regression where reconnect bypasses the factory entirely
    // and reuses the existing _client reference, which would leave this at 1.
    public int ClientFactoryInvocations { get; private set; }

    // Default ctor preserves existing behavior — TransferProtocol.Sftp,
    // sessionTag "test" (non-CCS), user/password "user"/"pass". The 4 tests
    // in IpcSessionReconnectTests + 1 in BackoffIntervalReportingTests all
    // use this overload.
    public ReconnectTestHarness()
        : this(TransferProtocol.Sftp, sessionTag: "test", user: "user", password: "pass") { }

    // Parameterized ctor — used by IpcSessionProtocolPreservationTests to
    // launch the harness against an FTP-tagged session OR a different SFTP
    // session-tag/credential pairing. Defaults match the parameterless ctor.
    public ReconnectTestHarness(
        TransferProtocol protocol,
        string sessionTag = "test",
        string user = "user",
        string password = "pass")
    {
        _protocol   = protocol;
        _sessionTag = sessionTag;
        _user       = user;
        _password   = password;
    }

    // Single entry-point for changing connect behavior at any point.
    // Tests call this before TriggerFault to set up what the reconnect loop
    // will see when it calls ClientFactory → CapturingClient.Connect().
    public void SetConnectBehavior(ConnectBehaviorValue behavior) => _behaviorValue = behavior;

    public async Task StartAsync()
    {
        // Build session_id from the harness's session tag so the original
        // SessionId reflects whatever tag the test chose (e.g. "ccs-ftp_..."
        // for CCS-FTP). The fixed timestamp keeps the ID deterministic for
        // the initial session — the reconnect path generates a fresh one.
        _session = new IpcSession(
            deviceName: "test-device",
            sessionId: $"{_sessionTag}_20260424000000000",
            localDir: System.IO.Path.GetTempPath(),
            remoteDir: "/remote",
            logTag: _sessionTag,
            parentToken: CancellationToken.None,
            clock: _clock);

        // Inject fake pipe host — prevents real named-pipe construction.
        _session.PipeHostFactory = (_, _, _) => FakeHost;

        // STEP 1 — capture production's actual default ClientFactory BEFORE
        // overriding it. This delegate is what production code uses for the
        // real protocol → ITransferClient dispatch (the switch at IpcSession.cs
        // lines 122-127). Tests invoke it via the override below so a bug in
        // the production switch surfaces as a wrong LastConstructedClient type.
        _productionDefaultFactory = _session.ClientFactory;

        // STEP 2 — override ClientFactory with the CapturingClient pattern.
        // The lambda:
        //   (a) records the snapshot for later assertion
        //   (b) calls the captured production default — this is the line
        //       that exercises the real LaunchSnapshot.Protocol switch
        //   (c) records the inner concrete client (e.g. FtpTransferClient
        //       for protocol=Ftp) so tests can IsType-check it
        //   (d) returns a CapturingClient wrapper that intercepts Connect()
        //       with the harness's ConnectBehaviorValue (so no real network
        //       call), forwards Dispose() to the inner real client, and
        //       routes increment of _connectCounter through the same shared
        //       counter the existing FailsUntilN tests rely on
        _session.ClientFactory = snapshot =>
        {
            // Bump the invocation counter so protocol-preservation tests can
            // assert ClientFactoryInvocations == 2 after a single reconnect
            // (initial StartAsync factory call + reconnect factory call). If a
            // regression made reconnect skip the factory and reuse _client, this
            // would stay at 1 and the assertion fails. Increment order vs. the
            // recording lines below does not matter — exactly one increment per
            // ClientFactory call is what the assertion measures.
            ClientFactoryInvocations++;

            // (a) Record the snapshot for assertion. Tests verify
            // LaunchSnapshot.User / Password match the ALG-token strings (or
            // SSH-credential strings) passed to StartAsync.
            LastSnapshotPassedToFactory = snapshot;

            // (b) Invoke production's real factory with the snapshot. THIS is
            // the load-bearing line: if production's switch ever returns the
            // wrong concrete type for snapshot.Protocol, realClient will be
            // that wrong type and the test assertion below will fail.
            var realClient = _productionDefaultFactory!(snapshot);

            // (c) Record the inner real client for assertion. Tests use
            // Assert.IsType<FtpTransferClient>(harness.LastConstructedClient)
            // to verify production built the right concrete type.
            LastConstructedClient = realClient;

            // (d) Wrap the real client in a CapturingClient. The wrapper
            // intercepts Connect() with the harness's behavior value so no
            // real network call ever occurs against realClient. Dispose()
            // forwards to realClient — Renci/FluentFTP both treat
            // dispose-without-connect as safe (verified for SftpTransferClient
            // and FtpTransferClient).
            return new CapturingClient(realClient, _behaviorValue, _connectCounter);
        };

        // Bypass the fzconnector.exe existence check and real process spawn.
        // SpawnFzConnectorOverride = no-op: the FakePipeHost.StartAsync()
        // already flips IsConnected without a real pipe handshake.
        _session.SpawnFzConnectorOverride = _ => { /* no-op: no real process needed */ };

        // Launch with the harness's protocol + credentials. The host/port
        // are loopback-ish placeholders — they only matter as constructor
        // arguments to SftpClient/FtpClient (lazy, no socket on ctor) since
        // CapturingClient short-circuits Connect().
        await _session.StartAsync(_protocol, "127.0.0.1", 22, _user, _password);
        OriginalSessionId = _session.SessionId;
        OriginalWorker    = _session._worker;
    }

    // Captured at TriggerFault time so WaitForReconnectCompleteAsync can detect
    // the supervisor's NEXT reconnect commit. Must NOT be captured at wait-time:
    // FailsUntil-style tests advance the fake clock through several backoff
    // stages BEFORE awaiting the wait, by which point the supervisor has
    // already incremented the count and a wait-time baseline would never see
    // a delta. v6.7.0 (2026-04-27) added this when SessionId stopped mutating
    // across reconnect — pre-v6.7 the wait watched SessionId, which was
    // captured-at-StartAsync and stable, so this baseline-on-fault dance
    // wasn't needed.
    internal int _reconnectCountAtFault;

    public void TriggerFault(Exception ex)
    {
        // In production the worker calls RequestReconnect() then SignalTransportFault()
        // from inside its op-handler catch block. The harness mimics that ordering:
        // cancel the worker's drain loops first so WaitForExitAsync returns promptly,
        // then signal the fault so the supervisor picks it up.
        _reconnectCountAtFault = Volatile.Read(ref _session!._reconnectCount);
        _session._worker?.RequestReconnect();
        _session.SignalTransportFault(ex);
    }

    public async Task WaitForBackoffTimerAsync(
        int registrationNumber,
        TimeSpan expectedDueTime,
        TimeSpan? timeout = null)
    {
        await _clock.WaitForTimerRegistrationAsync(
            registrationNumber,
            timeout ?? TimeSpan.FromSeconds(1));
        Assert.Equal(expectedDueTime, _clock.GetTimerDueTime(registrationNumber));
    }

    public void AdvanceClock(TimeSpan span) => _clock.Advance(span);

    public async Task WaitForReconnectCompleteAsync(TimeSpan timeout)
    {
        // 2026-04-27 (v6.7.0): pre-v6.7 this watched for _session.SessionId
        // to mutate. v6.7 preserves SessionId across an SSH-transport
        // reconnect so the FZ-side C++ HandleOpenSession sees an unchanged
        // id and stays idempotent (no local_dir reset, no cache invalidation,
        // and the C++ side's auto-retried upload frame — which carries the
        // pre-reconnect session_id — passes through the router filter
        // because there is no swap). Tests now watch _reconnectCount which
        // is incremented inside DoSingleReconnectAttemptAsync's atomic
        // commit block.
        //
        // The baseline is captured at TriggerFault time (not here) so a
        // FailsUntil-style test that advances the fake clock through several
        // backoff stages between TriggerFault and the wait still observes a
        // strict-greater-than delta — capturing here would miss the supervisor's
        // reconnect that already committed during the clock advance.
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

    public async Task WaitForSupervisorExitAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (_session!._supervisorTask?.IsCompleted == true) return;
            await Task.Delay(10);
        }
        throw new TimeoutException($"Supervisor did not exit within {timeout}");
    }

    public void CancelSupervisor() => _session!._supervisorCts?.Cancel();

    public async ValueTask DisposeAsync()
    {
        if (_session is not null)
        {
            try { await _session.DisposeAsync(); } catch { }
        }
        FakeHost.DisposeAsync().AsTask().Wait(100);
    }
}
