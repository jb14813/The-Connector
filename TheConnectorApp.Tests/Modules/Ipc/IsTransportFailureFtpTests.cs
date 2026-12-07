using System;
using System.IO;
using System.Net.Sockets;
using FluentFTP.Exceptions;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

// Sibling file to CancellationAttributionTests.TransportFailureClassifierTests.
// Kept separate so the FluentFTP-specific cases (and the new inner-chain walker
// behaviour they exercise) are easy to find by filename when triaging future
// CCS-FTP outages. The Renci/socket cases continue to live in the existing
// TransportFailureClassifierTests class — together the two cover both halves of
// IsTransportFailure's classification surface.
public class IsTransportFailureFtpTests
{
    // FluentFTP throws a bare FtpException for "Disconnected" / "Connection
    // lost" when the underlying socket gives up without a recognisable inner.
    // Without classifying this as transport, a CCS-FTP outage would skip the
    // supervisor's reconnect path entirely and leave the queue in a confused
    // half-broken state. Server-protocol subclasses (Command/Auth) are handled
    // by their own dedicated tests below.
    [Fact]
    public void FtpException_PlainTopLevel_ClassifiesAsTransport()
    {
        var ex = new FtpException("connection lost");
        Assert.True(TransferWorker.IsTransportFailure(ex));
    }

    // FluentFTP wraps SocketException at depth 2 in real outage traces:
    // FtpException -> IOException -> SocketException. The walker must descend
    // through the inner chain rather than only checking ex.InnerException once.
    [Fact]
    public void FtpException_WithSocketInnerAtDepth2_ClassifiesAsTransport()
    {
        // Depth 0 = FtpException, depth 1 = IOException, depth 2 = SocketException.
        // The walker terminates when InnerException is null, so this also
        // implicitly verifies the loop exits cleanly past the SocketException.
        var inner = new IOException("io layer", new SocketException());
        var ex = new FtpException("ftp layer", inner);
        Assert.True(TransferWorker.IsTransportFailure(ex));
    }

    // Auth failures must NOT trigger the supervisor — wrong-creds is a user
    // problem, not a transport problem. Reconnecting in a tight loop with bad
    // credentials would churn the FTP-ALG endpoint and rate-limit the user.
    // FluentFTP raises FtpAuthenticationException via FtpReply for 530 codes.
    [Fact]
    public void FtpAuthenticationException_DoesNOTClassifyAsTransport()
    {
        // FtpAuthenticationException's only public ctors take (string,string)
        // or (FtpReply). The (code, message) form is the simplest that compiles
        // without constructing a full FtpReply via FluentFTP internals.
        var ex = new FtpAuthenticationException("530", "bad password");
        Assert.False(TransferWorker.IsTransportFailure(ex));
    }

    // Server-protocol errors (550 file-not-found, 4xx temporary, 5xx fatal)
    // are application-level and reconnecting won't fix them. FluentFTP raises
    // FtpCommandException for any non-OK reply code that isn't auth-specific.
    [Fact]
    public void FtpCommandException_DoesNOTClassifyAsTransport()
    {
        var ex = new FtpCommandException("550", "file not found");
        Assert.False(TransferWorker.IsTransportFailure(ex));
    }

    // FluentFTP's data-channel read/write timeouts surface as bare
    // TimeoutException (no inner). The walker handles this at depth 0.
    [Fact]
    public void TimeoutException_ClassifiesAsTransport()
    {
        var ex = new TimeoutException();
        Assert.True(TransferWorker.IsTransportFailure(ex));
    }

    // Pathological deep wrap: SocketException at depth 3. Verifies the walker
    // truly descends and isn't accidentally limited to two levels. Real-world
    // wrap depth is typically <=2, but the contract is "any depth" so the test
    // pins that down.
    [Fact]
    public void IOException_WithSocketInnerAtDepth3_ClassifiesAsTransport()
    {
        // Depth 0 = outer IOException, 1 = middle IOException, 2 = inner
        // IOException, 3 = SocketException.
        var deepest = new SocketException();
        var middleInner = new IOException("layer 2", deepest);
        var middleOuter = new IOException("layer 1", middleInner);
        var outer = new IOException("layer 0", middleOuter);
        Assert.True(TransferWorker.IsTransportFailure(outer));
    }

    // Catch-all: an exception type the walker doesn't recognise (and that
    // isn't a Renci/FluentFTP transport class at the top) returns false.
    // Without this guard, a stray InvalidOperationException from app code
    // would falsely trigger reconnect.
    [Fact]
    public void RandomException_NotInWalker_ReturnsFalse()
    {
        var ex = new InvalidOperationException("unrelated");
        Assert.False(TransferWorker.IsTransportFailure(ex));
    }

    // Defensive: FluentFTP 52.1.0 doesn't populate this inner today, but a
    // future version could. The classifier's invariant is "explicit
    // exclusions ALWAYS win regardless of inner chain" — without that, bad
    // creds carrying any socket-class inner would erroneously trigger the
    // supervisor's reconnect loop. This test pins the invariant in code.
    //
    // FtpAuthenticationException's only public ctors are (string code, string
    // message) and (FtpReply reply) — neither accepts an inner exception, and
    // none of its bases up to System.Exception expose a chainable ctor either
    // (FtpCommandException blocks the (message, inner) ctor). So we construct
    // via the public (code, message) ctor and inject the SocketException into
    // Exception._innerException via reflection. That field is the canonical
    // backing store on .NET 9 for the InnerException property.
    [Fact]
    public void FtpAuthenticationException_WithSocketInner_DoesNOTClassifyAsTransport()
    {
        var inner = new System.Net.Sockets.SocketException();
        var ex = new FtpAuthenticationException("530", "bad password");

        // _innerException lives on Exception (private instance field). Walk up
        // to the System.Exception declaring type explicitly so we don't rely on
        // GetField traversing inheritance for non-public fields.
        var field = typeof(Exception).GetField("_innerException",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(field);
        field!.SetValue(ex, inner);

        // Sanity check the injection actually worked — without this the test
        // could silently degrade into "auth without inner returns false" which
        // is already covered by FtpAuthenticationException_DoesNOTClassifyAsTransport.
        Assert.NotNull(ex.InnerException);
        Assert.IsType<System.Net.Sockets.SocketException>(ex.InnerException);

        Assert.False(TransferWorker.IsTransportFailure(ex));
    }
}
