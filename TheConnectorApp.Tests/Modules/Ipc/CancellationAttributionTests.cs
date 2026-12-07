using System;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

public class CancellationAttributionTests
{
    // User clicking Cancel on an op via FZ's Cancel button cancels the per-op
    // CTS (not _workerCts) and leaves _reconnectRequested false. The OCE
    // branch must route the error as "Cancelled".
    [Fact]
    public void PerOpCancel_RoutesAs_Cancelled()
    {
        // The routing logic itself lives in TransferWorker's catch block; we
        // test it indirectly via the RoutedCancellationError helper which
        // mirrors the branch.
        var error = TransferWorker.RoutedCancellationError(reconnectRequested: false);
        Assert.Equal("Cancelled", error);
    }

    // External SSH detach path: IpcSession.SignalTransportDetached calls
    // RequestReconnect which sets _reconnectRequested = true before cancelling
    // _workerCts. In-flight ops that throw OCE as a consequence must route
    // the error as "Connection lost - retrying" so FZ's queue survives.
    [Fact]
    public void ExternalDetachCancel_RoutesAs_ConnectionLost()
    {
        var error = TransferWorker.RoutedCancellationError(reconnectRequested: true);
        Assert.Equal("Connection lost - retrying", error);
    }

    // Worker-detected transport failure inside an op handler: same flag is
    // set by RequestReconnect(), routed the same way for any sibling op
    // that's also in flight.
    [Fact]
    public void WorkerDetectedFaultCancel_RoutesAs_ConnectionLost()
    {
        var error = TransferWorker.RoutedCancellationError(reconnectRequested: true);
        Assert.Equal("Connection lost - retrying", error);
    }
}

public class TransportFailureClassifierTests
{
    // The #1 production SSH-drop exception: channel closes mid-op.
    // Renci throws bare SshException with message "Channel was closed" —
    // not SshConnectionException. Without this branch, the entire
    // supervisor pattern never fires on the most common failure mode.
    [Fact]
    public void ChannelClosed_BareSshException_IsTransportFailure()
    {
        var ex = new Renci.SshNet.Common.SshException("Channel was closed");
        Assert.True(TransferWorker.IsTransportFailure(ex));
    }

    [Fact]
    public void SshConnectionException_IsTransportFailure()
    {
        var ex = new Renci.SshNet.Common.SshConnectionException("dropped");
        Assert.True(TransferWorker.IsTransportFailure(ex));
    }

    [Fact]
    public void SshOperationTimeoutException_IsTransportFailure()
    {
        var ex = new Renci.SshNet.Common.SshOperationTimeoutException("timeout");
        Assert.True(TransferWorker.IsTransportFailure(ex));
    }

    [Fact]
    public void SocketException_IsTransportFailure()
    {
        var ex = new System.Net.Sockets.SocketException();
        Assert.True(TransferWorker.IsTransportFailure(ex));
    }

    [Fact]
    public void ObjectDisposedException_IsTransportFailure()
    {
        var ex = new ObjectDisposedException("obj");
        Assert.True(TransferWorker.IsTransportFailure(ex));
    }

    [Fact]
    public void IOException_WithSocketInner_IsTransportFailure()
    {
        var inner = new System.Net.Sockets.SocketException();
        var ex = new System.IO.IOException("wrapped", inner);
        Assert.True(TransferWorker.IsTransportFailure(ex));
    }

    // Exclusion: auth failures must NOT trigger the supervisor. The user
    // typed the wrong password; they'll correct it and retry manually.
    // v6.4.3 fixed a regression where CCS auth failures blocked everything;
    // misrouting these as transport failures would reintroduce churn.
    [Fact]
    public void SshAuthenticationException_IsNotTransportFailure()
    {
        var ex = new Renci.SshNet.Common.SshAuthenticationException("bad password");
        Assert.False(TransferWorker.IsTransportFailure(ex));
    }

    // Exclusion: file-level SFTP errors (path not found, permission denied)
    // are application errors, not transport drops. Reconnecting won't help.
    [Fact]
    public void SftpPathNotFoundException_IsNotTransportFailure()
    {
        var ex = new Renci.SshNet.Common.SftpPathNotFoundException("no such file");
        Assert.False(TransferWorker.IsTransportFailure(ex));
    }

    [Fact]
    public void SftpPermissionDeniedException_IsNotTransportFailure()
    {
        var ex = new Renci.SshNet.Common.SftpPermissionDeniedException("denied");
        Assert.False(TransferWorker.IsTransportFailure(ex));
    }

    // Non-Renci / non-socket exceptions always return false.
    [Fact]
    public void InvalidOperationException_IsNotTransportFailure()
    {
        var ex = new InvalidOperationException("unrelated");
        Assert.False(TransferWorker.IsTransportFailure(ex));
    }

    [Fact]
    public void IOException_WithoutSocketInner_IsNotTransportFailure()
    {
        var ex = new System.IO.IOException("disk error");
        Assert.False(TransferWorker.IsTransportFailure(ex));
    }
}
