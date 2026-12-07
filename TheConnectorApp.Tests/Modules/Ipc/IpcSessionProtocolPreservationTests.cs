using System;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

// Two scenario tests that verify IpcSession.ReconnectAsync rebuilds the
// correct ITransferClient concrete type for the captured LaunchSnapshot.Protocol
// after a transport fault.
//
// CRITICAL design constraint:
// These tests must prove protocol preservation through the REAL
// LaunchSnapshot.Protocol → ITransferClient switch in production code at
// IpcSession.cs:121-127, NOT through a mock factory that duplicates the
// production switch in test code. A tautological harness like
// `_session.ClientFactory = snapshot => snapshot.Protocol switch { Ftp => new
// FtpTransferClient(...), Sftp => new SftpTransferClient(...) }` would PASS
// even if production rebuilt SFTP by mistake — the test would just exercise
// its own duplicated switch.
//
// ReconnectTestHarness wires this correctly: it captures production's default
// ClientFactory BEFORE overriding, then its override invokes the captured
// default to build the real client (exercising production's switch), wraps
// the real client in a CapturingClient that intercepts Connect() so no real
// network call occurs, and exposes the inner real client as
// LastConstructedClient for type assertions. If a future bug changes
// production's switch (e.g. Ftp → new SftpTransferClient(...) by mistake),
// LastConstructedClient becomes the wrong type and these tests fail.
//
// For CCS-FTP sessions (Test 1), the User/Password fields carry per-session
// FTP-ALG tokens minted by FtpAlgEndpoint.PrepareSession — NOT the user's SSH
// credentials. The reconnect path must reuse those exact tokens. The test
// asserts on User/Password values to prove the snapshot was passed through
// unmodified.
public class IpcSessionProtocolPreservationTests
{
    // Test 1 — CCS-FTP reconnect. Simulates a CCS device whose SFTP probe
    // failed and fell back to the FTP-ALG path: session_tag "ccs-ftp",
    // protocol Ftp, user/password are ALG session tokens (not SSH creds).
    // After a transport fault, ReconnectAsync must build a FtpTransferClient
    // (NOT an SftpTransferClient) and pass the same ALG-token user/password
    // through unchanged.
    [Fact(Timeout = 10_000)]
    public async Task CcsFtpReconnect_BuildsFtpTransferClient_NotSftp()
    {
        // Harness configured for CCS-FTP: tag triggers IsCcs=true so the CCS
        // gating path is exercised, protocol Ftp drives the production switch
        // toward FtpTransferClient, and the user/password strings simulate
        // FTP-ALG session tokens that PrepareSession would have minted.
        await using var harness = new ReconnectTestHarness(
            protocol: TransferProtocol.Ftp,
            sessionTag: "ccs-ftp",
            user: "s_fakeSessionUser",
            password: "alg-session-pass-123");
        await harness.StartAsync();

        // Snapshot the client built by the initial StartAsync factory call
        // BEFORE we trigger a fault. We assert later that LastConstructedClient
        // is a different reference after the reconnect — proves reconnect
        // produced a freshly-constructed client instead of reusing _client.
        // Without this snapshot, a regression where reconnect skipped the
        // factory and reused the existing client would still leave a
        // FtpTransferClient sitting in LastConstructedClient (set by the
        // initial connect) and the IsType assertion below would falsely pass.
        var initialClient = harness.LastConstructedClient;

        // Make the next reconnect connect succeed — we want to inspect what
        // production's factory built, not exercise the failure path.
        harness.SetConnectBehavior(ConnectBehaviorValue.AlwaysSucceeds);

        // Use a SocketException to simulate a real-world transport fault —
        // this is the exception type the production worker's catch block
        // sees when the FTP-ALG endpoint goes away.
        harness.TriggerFault(new System.Net.Sockets.SocketException());

        // Wait for the reconnect to commit (SessionId changes once the new
        // worker is wired). 5s wall-clock is plenty: the harness uses a fake
        // clock so backoff is instant on attempt 0 (no pre-delay).
        await harness.WaitForReconnectCompleteAsync(TimeSpan.FromSeconds(5));

        // ASSERTION 1 — reconnect produced a NEW client instance. Catches a
        // regression where DoSingleReconnectAttemptAsync skipped the
        // ClientFactory(snapshot) call and reused the existing _client field
        // while sending a fresh OpenSessionFrame. In that bug LastConstructedClient
        // would still equal the initial-StartAsync reference and NotSame fails.
        Assert.NotSame(initialClient, harness.LastConstructedClient);

        // ASSERTION 2 — ClientFactory was invoked exactly twice (once by
        // initial StartAsync, once by the reconnect). Catches a sneakier
        // regression where reconnect builds a new client through a path that
        // bypasses the harness ClientFactory override entirely — NotSame
        // alone would not catch that, but a missing factory invocation would.
        Assert.Equal(2, harness.ClientFactoryInvocations);

        // ASSERTION 3 — protocol preservation. LastConstructedClient is the
        // INNER real client built by production's default ClientFactory. If
        // production's switch ever maps Ftp → SftpTransferClient by mistake,
        // this IsType check fails because realClient would be SftpTransferClient.
        Assert.IsType<FtpTransferClient>(harness.LastConstructedClient);

        // ASSERTION 4 — credential pass-through. The FTP-ALG session tokens
        // captured at StartAsync must flow through unchanged into the snapshot
        // that the reconnect factory consumes. Any mutation of User/Password
        // between StartAsync and the reconnect would break ALG auth.
        Assert.Equal("s_fakeSessionUser",     harness.LastSnapshotPassedToFactory!.User);
        Assert.Equal("alg-session-pass-123",  harness.LastSnapshotPassedToFactory!.Password);
    }

    // Test 2 — main SFTP reconnect. Mirror image of Test 1 for the non-CCS
    // SFTP path: session_tag "main", protocol Sftp, real-shaped SSH user and
    // password. After a transport fault, ReconnectAsync must build an
    // SftpTransferClient. This catches a regression that flipped the switch's
    // Sftp arm to FtpTransferClient (the inverse failure mode of Test 1).
    [Fact(Timeout = 10_000)]
    public async Task MainSftpReconnect_BuildsSftpTransferClient()
    {
        // Harness configured for main SFTP: tag "main" → IsCcs=false (the
        // tag does not start with "ccs-"), protocol Sftp drives production's
        // switch toward SftpTransferClient, and the user/password strings
        // simulate real SSH credentials.
        await using var harness = new ReconnectTestHarness(
            protocol: TransferProtocol.Sftp,
            sessionTag: "main",
            user: "operator",
            password: "ssh-real-pass");
        await harness.StartAsync();

        // Snapshot the initial-StartAsync client reference — same reasoning as
        // the CCS-FTP test. Without this, a reconnect that reused _client would
        // leave the SftpTransferClient from the initial connect in
        // LastConstructedClient and the IsType assertion would falsely pass.
        var initialClient = harness.LastConstructedClient;

        harness.SetConnectBehavior(ConnectBehaviorValue.AlwaysSucceeds);

        // SocketException — same simulated transport fault as Test 1.
        harness.TriggerFault(new System.Net.Sockets.SocketException());

        await harness.WaitForReconnectCompleteAsync(TimeSpan.FromSeconds(5));

        // ASSERTION 1 — reconnect produced a NEW client instance. Catches a
        // regression where reconnect skipped ClientFactory and reused _client.
        Assert.NotSame(initialClient, harness.LastConstructedClient);

        // ASSERTION 2 — ClientFactory was invoked exactly twice (initial
        // StartAsync + reconnect). Catches a regression where reconnect built
        // a new client via a path that bypassed the harness override.
        Assert.Equal(2, harness.ClientFactoryInvocations);

        // ASSERTION 3 — protocol preservation for the SFTP arm. Catches a
        // bug that flipped Sftp → FtpTransferClient in production's switch.
        Assert.IsType<SftpTransferClient>(harness.LastConstructedClient);

        // ASSERTION 4 — credential pass-through for the SFTP user. The plan
        // does not require asserting Password here (only User), but
        // LastSnapshotPassedToFactory.User is sufficient to prove the
        // snapshot threading is intact for the main-SFTP path.
        Assert.Equal("operator", harness.LastSnapshotPassedToFactory!.User);
    }
}
