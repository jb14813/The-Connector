// TheConnectorApp.Tests/FtpAlgEndpointTests.cs
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp;
using Xunit;

namespace TheConnectorApp.Tests;

public class FtpAlgEndpointTests : IDisposable
{
    private readonly FtpAlgEndpoint _endpoint;
    private readonly int _port;

    public FtpAlgEndpointTests()
    {
        _endpoint = new FtpAlgEndpoint(TunnelKind.CcsFtp, "10.0.0.11", 21);
        _endpoint.Start();
        _port = (int)_endpoint.LocalPort;
    }

    public void Dispose() => _endpoint.Dispose();

    [Fact]
    public async Task Detached_AcceptsThenClosesImmediately()
    {
        // No transport attached — connection should be accepted then closed
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var stream = client.GetStream();
        var buffer = new byte[1];
        var read = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, read);
    }

    [Fact]
    public async Task ControlChannel_ForwardsBidirectionally()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = _endpoint.PrepareSession("testuser", "testpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();

        var tunnelPair = await transport.WaitForOpenCallAsync();

        // Complete auth preamble
        await PerformClientAuthAsync(clientStream, sessUser, sessPass);

        // Post-auth: client sends NOOP, server should receive it
        await WriteLineAsync(clientStream, "NOOP\r\n");
        var serverCmd = await ReadLineAsync(tunnelPair.ServerReader);
        Assert.Equal("NOOP", serverCmd);

        // Server sends reply, client should receive it
        await WriteLineAsync(tunnelPair.ServerWriter, "200 OK\r\n");
        var clientReply = await ReadLineAsync(clientStream);
        Assert.Equal("200 OK", clientReply);
    }

    [Fact]
    public async Task PasvRewriting_RewritesResponseWithLocalPort()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = _endpoint.PrepareSession("testuser", "testpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();

        var tunnelPair = await transport.WaitForOpenCallAsync();

        await PerformClientAuthAsync(clientStream, sessUser, sessPass);

        // Server sends PASV response (post-auth)
        await WriteLineAsync(tunnelPair.ServerWriter, "227 Entering Passive Mode (10,0,0,11,195,80)\r\n");

        var reply = await ReadLineAsync(clientStream);
        Assert.StartsWith("227 Entering Passive Mode (127,0,0,1,", reply);
        Assert.EndsWith(")", reply);

        var portPart = reply.Substring(reply.LastIndexOf('(') + 1).TrimEnd(')');
        var parts = portPart.Split(',');
        Assert.Equal(6, parts.Length);
        var p1 = int.Parse(parts[4]);
        var p2 = int.Parse(parts[5]);
        var ephPort = p1 * 256 + p2;
        Assert.InRange(ephPort, 1, 65535);
    }

    [Fact(Timeout = 30_000)]
    public async Task PasvDataListenerStartFailure_DisposesUnpublishedListener()
    {
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Server.ExclusiveAddressUse = true;
        occupied.Start();
        var occupiedPort = ((IPEndPoint)occupied.LocalEndpoint).Port;
        TcpListener? attemptedListener = null;
        Socket? attemptedSocket = null;

        await using var transport = new AlgFakeTransport();
        using var endpoint = new FtpAlgEndpoint(
            TunnelKind.CcsFtp,
            "10.0.0.11",
            21,
            () =>
            {
                attemptedListener = new TcpListener(IPAddress.Loopback, occupiedPort);
                attemptedListener.Server.ExclusiveAddressUse = true;
                attemptedSocket = attemptedListener.Server;
                return attemptedListener;
            });
        endpoint.Start();
        endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = endpoint.PrepareSession("testuser", "testpass");

        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, checked((int)endpoint.LocalPort));
            var clientStream = client.GetStream();
            var tunnelPair = await transport.WaitForOpenCallAsync();
            await PerformClientAuthAsync(clientStream, sessUser, sessPass);

            await WriteLineAsync(tunnelPair.ServerWriter, "227 Entering Passive Mode (10,0,0,11,195,80)\r\n");

            var buffer = new byte[1];
            var read = await clientStream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, read);
            Assert.NotNull(attemptedListener);
            Assert.NotNull(attemptedSocket);
            Assert.True(attemptedSocket!.SafeHandle.IsClosed);
        }
        finally
        {
            attemptedListener?.Dispose();
            attemptedListener?.Server.Dispose();
        }
    }

    [Fact]
    public async Task PasvDataForwarding_ConnectsToDataChannel()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = _endpoint.PrepareSession("testuser", "testpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();

        var tunnelPair = await transport.WaitForOpenCallAsync();

        await PerformClientAuthAsync(clientStream, sessUser, sessPass);

        await WriteLineAsync(tunnelPair.ServerWriter, "227 Entering Passive Mode (10,0,0,11,195,80)\r\n");

        var reply = await ReadLineAsync(clientStream);
        var portPart = reply.Substring(reply.LastIndexOf('(') + 1).TrimEnd(')');
        var parts = portPart.Split(',');
        var ephPort = int.Parse(parts[4]) * 256 + int.Parse(parts[5]);

        using var dataClient = new TcpClient();
        await dataClient.ConnectAsync(IPAddress.Loopback, ephPort);

        await transport.WaitForForwardCallAsync();

        Assert.True(transport.ForwardWasCalled);
        Assert.Equal("10.0.0.11", transport.LastForwardRemoteHost);
        Assert.Equal(50000u, transport.LastForwardRemotePort);
    }

    [Fact]
    public async Task EpsvRewriting_RewritesResponseWithLocalPort()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = _endpoint.PrepareSession("testuser", "testpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();

        var tunnelPair = await transport.WaitForOpenCallAsync();

        await PerformClientAuthAsync(clientStream, sessUser, sessPass);

        await WriteLineAsync(tunnelPair.ServerWriter, "229 Entering Extended Passive Mode (|||43210|)\r\n");

        var reply = await ReadLineAsync(clientStream);
        Assert.StartsWith("229 Entering Extended Passive Mode (|||", reply);
        Assert.EndsWith("|)", reply);

        var inner = reply.Substring(reply.IndexOf("(|||") + 4);
        inner = inner.Substring(0, inner.IndexOf("|)"));
        var ephPort = int.Parse(inner);
        Assert.InRange(ephPort, 1, 65535);
    }

    [Fact]
    public async Task AuthTls_Rejected()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = _endpoint.PrepareSession("testuser", "testpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();

        var tunnelPair = await transport.WaitForOpenCallAsync();

        await PerformClientAuthAsync(clientStream, sessUser, sessPass);

        await WriteLineAsync(clientStream, "AUTH TLS\r\n");

        var reply = await ReadLineAsync(clientStream);
        Assert.Equal("502 Command not implemented.", reply);

        // Verify server stream still clean
        await WriteLineAsync(clientStream, "NOOP\r\n");
        var serverCmd = await ReadLineAsync(tunnelPair.ServerReader);
        Assert.Equal("NOOP", serverCmd);
    }

    [Fact(Timeout = 10_000)]
    public async Task AuthTls_PipelinedWithPass_IsRejectedInsteadOfForwarded()
    {
        var authReader = new ExactChunkAuthReader();
        await using var transport = new AlgFakeTransport();
        using var endpoint = new FtpAlgEndpoint(
            TunnelKind.CcsFtp,
            "10.0.0.11",
            21,
            () => new TcpListener(IPAddress.Loopback, 0),
            authReader.ReadAsync);
        endpoint.Start();
        endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = endpoint.PrepareSession("testuser", "testpass");
        var userCommand = $"USER {sessUser}\r\n";
        var passAndCommand = $"PASS {sessPass}\r\nAUTH TLS\r\n";
        authReader.Enqueue(Encoding.ASCII.GetByteCount(userCommand));
        authReader.Enqueue(Encoding.ASCII.GetByteCount(passAndCommand));

        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, (int)endpoint.LocalPort);
        var clientStream = client.GetStream();

        var tunnelPair = await transport.WaitForOpenCallAsync();

        var banner = await ReadLineAsync(clientStream);
        Assert.StartsWith("220 ", banner);
        await WriteLineAsync(clientStream, userCommand);
        Assert.Equal("331 Password required.", await ReadLineAsync(clientStream));

        // The injected reader consumes this exact byte count in one production
        // auth read, independent of how TCP segments the client write.
        await WriteLineAsync(clientStream, passAndCommand);
        Assert.Equal("230 Login successful.", await ReadLineAsync(clientStream));
        Assert.Equal("502 Command not implemented.", await ReadLineAsync(clientStream));

        await WriteLineAsync(clientStream, "NOOP\r\n");
        Assert.Equal("NOOP", await ReadLineAsync(tunnelPair.ServerReader));
    }

    [Fact(Timeout = 10_000)]
    public async Task AllowedCommand_PipelinedWithPass_IsForwarded()
    {
        var authReader = new ExactChunkAuthReader();
        await using var transport = new AlgFakeTransport();
        using var endpoint = new FtpAlgEndpoint(
            TunnelKind.CcsFtp,
            "10.0.0.11",
            21,
            () => new TcpListener(IPAddress.Loopback, 0),
            authReader.ReadAsync);
        endpoint.Start();
        endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = endpoint.PrepareSession("testuser", "testpass");
        var userCommand = $"USER {sessUser}\r\n";
        var passAndCommand = $"PASS {sessPass}\r\nNOOP\r\n";
        authReader.Enqueue(Encoding.ASCII.GetByteCount(userCommand));
        authReader.Enqueue(Encoding.ASCII.GetByteCount(passAndCommand));

        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, (int)endpoint.LocalPort);
        var clientStream = client.GetStream();

        var tunnelPair = await transport.WaitForOpenCallAsync();

        Assert.StartsWith("220 ", await ReadLineAsync(clientStream));
        await WriteLineAsync(clientStream, userCommand);
        Assert.Equal("331 Password required.", await ReadLineAsync(clientStream));

        await WriteLineAsync(clientStream, passAndCommand);
        Assert.Equal("230 Login successful.", await ReadLineAsync(clientStream));
        Assert.Equal("NOOP", await ReadLineAsync(tunnelPair.ServerReader));
    }

    [Fact(Timeout = 15_000)]
    public async Task OversizedPostAuthClientCommand_ClosesSession()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = _endpoint.PrepareSession("testuser", "testpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();
        _ = await transport.WaitForOpenCallAsync();
        await PerformClientAuthAsync(clientStream, sessUser, sessPass);

        var oversizedLine = new byte[65_537];
        Array.Fill(oversizedLine, (byte)'A');
        await clientStream.WriteAsync(oversizedLine);
        await clientStream.FlushAsync();

        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var read = await clientStream.ReadAsync(new byte[1], readCts.Token);
        Assert.Equal(0, read);
    }

    [Fact(Timeout = 15_000)]
    public async Task OversizedPostAuthServerReply_ClosesSession()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = _endpoint.PrepareSession("testuser", "testpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();
        var tunnelPair = await transport.WaitForOpenCallAsync();
        await PerformClientAuthAsync(clientStream, sessUser, sessPass);

        var oversizedLine = new byte[65_537];
        Array.Fill(oversizedLine, (byte)'B');
        await tunnelPair.ServerWriter.WriteAsync(oversizedLine);
        await tunnelPair.ServerWriter.FlushAsync();

        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var read = await clientStream.ReadAsync(new byte[1], readCts.Token);
        Assert.Equal(0, read);
    }

    [Fact]
    public async Task AuthSsl_Rejected()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = _endpoint.PrepareSession("testuser", "testpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();

        var tunnelPair = await transport.WaitForOpenCallAsync();

        await PerformClientAuthAsync(clientStream, sessUser, sessPass);

        await WriteLineAsync(clientStream, "auth ssl\r\n");

        var reply = await ReadLineAsync(clientStream);
        Assert.Equal("502 Command not implemented.", reply);
    }

    [Fact]
    public async Task AuthSecurityMechanism_OtherThanTls_IsRejected()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = _endpoint.PrepareSession("testuser", "testpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();

        var tunnelPair = await transport.WaitForOpenCallAsync();

        await PerformClientAuthAsync(clientStream, sessUser, sessPass);

        await WriteLineAsync(clientStream, "AUTH GSSAPI\r\n");

        var reply = await ReadLineAsync(clientStream);
        Assert.Equal("502 Command not implemented.", reply);

        await WriteLineAsync(clientStream, "NOOP\r\n");
        Assert.Equal("NOOP", await ReadLineAsync(tunnelPair.ServerReader));
    }

    [Fact]
    public async Task CommandWithAuthPrefix_IsForwarded()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = _endpoint.PrepareSession("testuser", "testpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();

        var tunnelPair = await transport.WaitForOpenCallAsync();

        await PerformClientAuthAsync(clientStream, sessUser, sessPass);

        await WriteLineAsync(clientStream, "AUTHX GSSAPI\r\n");

        Assert.Equal("AUTHX GSSAPI", await ReadLineAsync(tunnelPair.ServerReader));
    }

    [Fact]
    public async Task PortCommand_Rejected()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = _endpoint.PrepareSession("testuser", "testpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();

        var tunnelPair = await transport.WaitForOpenCallAsync();

        await PerformClientAuthAsync(clientStream, sessUser, sessPass);

        await WriteLineAsync(clientStream, "PORT 192,168,1,1,4,1\r\n");

        var reply = await ReadLineAsync(clientStream);
        Assert.Equal("502 Command not implemented.", reply);
    }

    [Fact]
    public async Task EprtCommand_Rejected()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = _endpoint.PrepareSession("testuser", "testpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();

        var tunnelPair = await transport.WaitForOpenCallAsync();

        await PerformClientAuthAsync(clientStream, sessUser, sessPass);

        await WriteLineAsync(clientStream, "EPRT |1|192.168.1.1|1025|\r\n");

        var reply = await ReadLineAsync(clientStream);
        Assert.Equal("502 Command not implemented.", reply);
    }

    [Fact]
    public async Task LprtCommand_Rejected()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = _endpoint.PrepareSession("testuser", "testpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();

        var tunnelPair = await transport.WaitForOpenCallAsync();

        await PerformClientAuthAsync(clientStream, sessUser, sessPass);

        await WriteLineAsync(clientStream, "LPRT 4,4,192,168,1,1,2,4,1\r\n");

        var reply = await ReadLineAsync(clientStream);
        Assert.Equal("502 Command not implemented.", reply);

        await WriteLineAsync(clientStream, "NOOP\r\n");
        Assert.Equal("NOOP", await ReadLineAsync(tunnelPair.ServerReader));
    }

    [Fact]
    public async Task NonPasvReplies_ForwardedVerbatim()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = _endpoint.PrepareSession("testuser", "testpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();

        var tunnelPair = await transport.WaitForOpenCallAsync();

        await PerformClientAuthAsync(clientStream, sessUser, sessPass);

        // Post-auth: server sends various non-PASV replies
        await WriteLineAsync(tunnelPair.ServerWriter, "250 Directory successfully changed.\r\n");
        var reply1 = await ReadLineAsync(clientStream);
        Assert.Equal("250 Directory successfully changed.", reply1);

        await WriteLineAsync(tunnelPair.ServerWriter, "150 Opening data connection.\r\n");
        var reply2 = await ReadLineAsync(clientStream);
        Assert.Equal("150 Opening data connection.", reply2);

        await WriteLineAsync(tunnelPair.ServerWriter, "226 Transfer complete.\r\n");
        var reply3 = await ReadLineAsync(clientStream);
        Assert.Equal("226 Transfer complete.", reply3);
    }

    [Fact]
    public async Task PriorUnusedListener_DisposedOnNextPasv()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = _endpoint.PrepareSession("testuser", "testpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();

        var tunnelPair = await transport.WaitForOpenCallAsync();

        await PerformClientAuthAsync(clientStream, sessUser, sessPass);

        // First PASV
        await WriteLineAsync(tunnelPair.ServerWriter, "227 Entering Passive Mode (10,0,0,11,195,80)\r\n");
        var reply1 = await ReadLineAsync(clientStream);
        var port1Parts = reply1.Substring(reply1.LastIndexOf('(') + 1).TrimEnd(')').Split(',');
        var ephPort1 = int.Parse(port1Parts[4]) * 256 + int.Parse(port1Parts[5]);
        Assert.Equal(1, _endpoint.ActiveDataListenerCountForTest);

        // Second PASV — should dispose first listener
        await WriteLineAsync(tunnelPair.ServerWriter, "227 Entering Passive Mode (10,0,0,11,195,81)\r\n");
        var reply2 = await ReadLineAsync(clientStream);
        var port2Parts = reply2.Substring(reply2.LastIndexOf('(') + 1).TrimEnd(')').Split(',');
        var ephPort2 = int.Parse(port2Parts[4]) * 256 + int.Parse(port2Parts[5]);

        Assert.Equal(1, _endpoint.ActiveDataListenerCountForTest);
        AssertPortReleased(ephPort1);

        using var okClient = new TcpClient();
        await okClient.ConnectAsync(IPAddress.Loopback, ephPort2);
    }

    [Fact]
    public async Task SessionCleanup_DisposesAllDataListeners()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = _endpoint.PrepareSession("testuser", "testpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();

        var tunnelPair = await transport.WaitForOpenCallAsync();

        await PerformClientAuthAsync(clientStream, sessUser, sessPass);

        await WriteLineAsync(tunnelPair.ServerWriter, "227 Entering Passive Mode (10,0,0,11,195,80)\r\n");
        var reply = await ReadLineAsync(clientStream);
        var portParts = reply.Substring(reply.LastIndexOf('(') + 1).TrimEnd(')').Split(',');
        var ephPort = int.Parse(portParts[4]) * 256 + int.Parse(portParts[5]);

        tunnelPair.ServerWriter.Close();
        await WaitUntilAsync(
            () => _endpoint.ActiveDataListenerCountForTest == 0,
            "FTP session data listeners to be released");
        Assert.Equal(0, _endpoint.ActiveDataListenerCountForTest);
        AssertPortReleased(ephPort);
    }

    [Fact(Timeout = 30_000)]
    public async Task Dispose_ClosesAuthenticatedSessionAndPendingDataListener()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = _endpoint.PrepareSession("testuser", "testpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();
        var tunnelPair = await transport.WaitForOpenCallAsync();
        await PerformClientAuthAsync(clientStream, sessUser, sessPass);

        await WriteLineAsync(tunnelPair.ServerWriter, "227 Entering Passive Mode (10,0,0,11,195,80)\r\n");
        var reply = await ReadLineAsync(clientStream);
        var portParts = reply.Substring(reply.LastIndexOf('(') + 1).TrimEnd(')').Split(',');
        var dataPort = int.Parse(portParts[4]) * 256 + int.Parse(portParts[5]);
        Assert.Equal(1, _endpoint.ActiveDataListenerCountForTest);

        _endpoint.Dispose();

        await WaitUntilAsync(
            () => _endpoint.ActiveDataListenerCountForTest == 0,
            "FTP endpoint disposal to release pending data listeners");
        AssertPortReleased(dataPort);
        var buffer = new byte[1];
        var read = await clientStream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, read);
    }

    [Fact]
    public async Task MultiplePasvThenSessionClose_ClosesClientCleanly()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = _endpoint.PrepareSession("testuser", "testpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();

        var tunnelPair = await transport.WaitForOpenCallAsync();
        await PerformClientAuthAsync(clientStream, sessUser, sessPass);

        await WriteLineAsync(tunnelPair.ServerWriter, "227 Entering Passive Mode (10,0,0,11,195,80)\r\n");
        _ = await ReadLineAsync(clientStream);

        await WriteLineAsync(tunnelPair.ServerWriter, "227 Entering Passive Mode (10,0,0,11,195,81)\r\n");
        _ = await ReadLineAsync(clientStream);

        tunnelPair.ServerWriter.Close();

        var buffer = new byte[1];
        var read = await clientStream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, read);
    }

    [Fact]
    public async Task TransportFailure_TearsDownSessionCleanly()
    {
        await using var transport = new AlgFakeTransport { OpenShouldThrow = true };
        _endpoint.AttachTransport(transport);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var stream = client.GetStream();

        // Connection should be closed since OpenForwardStreamAsync fails
        var buf = new byte[1];
        var read = await stream.ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, read);
    }

    [Fact]
    public async Task AlgFakeTransport_Disposed_RejectsLateOpen()
    {
        var transport = new AlgFakeTransport();
        await transport.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            transport.OpenForwardStreamAsync("10.0.0.11", 21, CancellationToken.None));
    }

    [Fact]
    public void PrepareSession_GeneratesTokens()
    {
        var (sessUser, sessPass) = _endpoint.PrepareSession("admin", "secret");

        Assert.StartsWith("s_", sessUser);
        Assert.Equal(10, sessUser.Length); // "s_" + 8 chars
        Assert.Equal(16, sessPass.Length);
        Assert.NotEqual("admin", sessUser);
        Assert.NotEqual("secret", sessPass);
    }

    [Fact]
    public void PrepareSession_ReusesTokensIfSameCredentials()
    {
        var (user1, pass1) = _endpoint.PrepareSession("admin", "secret");
        var (user2, pass2) = _endpoint.PrepareSession("admin", "secret");

        Assert.Equal(user1, user2);
        Assert.Equal(pass1, pass2);
    }

    [Fact]
    public void PrepareSession_RotatesTokensIfCredentialsChange()
    {
        var (user1, pass1) = _endpoint.PrepareSession("admin", "secret");
        var (user2, pass2) = _endpoint.PrepareSession("admin", "newsecret");

        Assert.NotEqual(user1, user2);
        Assert.NotEqual(pass1, pass2);
    }

    [Fact]
    public void PrepareSession_ThrowsOnNullOrEmptyUser()
    {
        Assert.Throws<ArgumentException>(() => _endpoint.PrepareSession("", "secret"));
        Assert.Throws<ArgumentException>(() => _endpoint.PrepareSession(null!, "secret"));
    }

    [Fact]
    public void PrepareSession_ThrowsOnNullOrEmptyPass()
    {
        Assert.Throws<ArgumentException>(() => _endpoint.PrepareSession("admin", ""));
        Assert.Throws<ArgumentException>(() => _endpoint.PrepareSession("admin", null!));
    }

    [Theory]
    [InlineData("admin\rPORT 192,168,1,1,4,1", "secret", "realUser")]
    [InlineData("admin\nPORT 192,168,1,1,4,1", "secret", "realUser")]
    [InlineData("admin", "secret\rPORT 192,168,1,1,4,1", "realPass")]
    [InlineData("admin", "secret\nPORT 192,168,1,1,4,1", "realPass")]
    public void PrepareSession_RejectsLineBreakingCredentials(
        string user,
        string pass,
        string expectedParameter)
    {
        var error = Assert.Throws<ArgumentException>(() => _endpoint.PrepareSession(user, pass));

        Assert.Equal(expectedParameter, error.ParamName);
    }

    [Fact]
    public void ClearSession_RegeneratesTokensForSameCredentials()
    {
        // PrepareSession with same creds normally reuses tokens
        var (user1, pass1) = _endpoint.PrepareSession("admin", "secret");
        var (user1b, pass1b) = _endpoint.PrepareSession("admin", "secret");
        Assert.Equal(user1, user1b);
        Assert.Equal(pass1, pass1b);

        // After ClearSession, same creds generate NEW tokens
        _endpoint.ClearSession();
        var (user2, pass2) = _endpoint.PrepareSession("admin", "secret");
        Assert.StartsWith("s_", user2);
        // Old tokens should not match new tokens (proves invalidation)
        Assert.NotEqual(user1, user2);
        Assert.NotEqual(pass1, pass2);
    }

    [Fact]
    public async Task NoSession_EmptyUserAndPassword_Returns530WithoutUpstreamAuth()
    {
        await using var transport = new AlgFakeTransport
        {
            AutoRespondAuth = false,
            CaptureControlWrites = true,
        };
        _endpoint.AttachTransport(transport);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();
        var tunnelPair = await transport.WaitForOpenCallAsync();

        await WriteLineAsync(tunnelPair.ServerWriter, "220 FTP Server Ready\r\n");
        Assert.Equal("220 FTP Server Ready", await ReadLineAsync(clientStream));

        await WriteLineAsync(clientStream, "USER \r\n");
        Assert.Equal("331 Password required.", await ReadLineAsync(clientStream));

        // A vulnerable endpoint sends an empty upstream USER and consumes this
        // sentinel as a successful USER response instead of rejecting locally.
        await WriteLineAsync(tunnelPair.ServerWriter, "230 User logged in.\r\n");
        await WriteLineAsync(clientStream, "PASS \r\n");

        Assert.Equal("530 Login incorrect.", await ReadLineAsync(clientStream));
        Assert.Empty(transport.ControlWrites);
    }

    [Fact]
    public async Task ClearSession_BeforePasswordValidation_RejectsOldToken()
    {
        await using var transport = new AlgFakeTransport { AutoRespondAuth = false };
        _endpoint.AttachTransport(transport);
        var (oldSessionUser, oldSessionPass) =
            _endpoint.PrepareSession("old-real-user", "old-real-pass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();
        var tunnelPair = await transport.WaitForOpenCallAsync();

        await WriteLineAsync(tunnelPair.ServerWriter, "220 FTP Server Ready\r\n");
        Assert.Equal("220 FTP Server Ready", await ReadLineAsync(clientStream));

        await WriteLineAsync(clientStream, $"USER {oldSessionUser}\r\n");
        Assert.Equal("331 Password required.", await ReadLineAsync(clientStream));

        _endpoint.ClearSession();
        _endpoint.PrepareSession("new-real-user", "new-real-pass");

        // If the endpoint retained its connection-time credential snapshot, it
        // would send the old real USER upstream and forward this sentinel 230.
        await WriteLineAsync(tunnelPair.ServerWriter, "230 User logged in.\r\n");
        await WriteLineAsync(clientStream, $"PASS {oldSessionPass}\r\n");

        Assert.Equal("530 Login incorrect.", await ReadLineAsync(clientStream));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidatingSession_DuringUpstreamAuthentication_ClosesPendingClient(
        bool replaceCredentials)
    {
        await using var transport = new AlgFakeTransport { AutoRespondAuth = false };
        _endpoint.AttachTransport(transport);
        var (sessionUser, sessionPass) =
            _endpoint.PrepareSession("old-real-user", "old-real-pass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();
        var tunnelPair = await transport.WaitForOpenCallAsync();

        await WriteLineAsync(tunnelPair.ServerWriter, "220 FTP Server Ready\r\n");
        Assert.Equal("220 FTP Server Ready", await ReadLineAsync(clientStream));

        await WriteLineAsync(clientStream, $"USER {sessionUser}\r\n");
        Assert.Equal("331 Password required.", await ReadLineAsync(clientStream));

        await WriteLineAsync(clientStream, $"PASS {sessionPass}\r\n");
        Assert.Equal("USER old-real-user", await ReadLineAsync(tunnelPair.ServerReader));
        await WriteLineAsync(tunnelPair.ServerWriter, "331 Password required.\r\n");
        Assert.Equal("PASS old-real-pass", await ReadLineAsync(tunnelPair.ServerReader));

        if (replaceCredentials)
            _endpoint.PrepareSession("new-real-user", "new-real-pass");
        else
            _endpoint.ClearSession();

        var buffer = new byte[1];
        var read = await clientStream.ReadAsync(buffer)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, read);
    }

    [Fact]
    public async Task ReusingSameCredentials_DuringUpstreamAuthentication_PreservesPendingClient()
    {
        await using var transport = new AlgFakeTransport { AutoRespondAuth = false };
        _endpoint.AttachTransport(transport);
        var (sessionUser, sessionPass) =
            _endpoint.PrepareSession("real-user", "real-pass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();
        var tunnelPair = await transport.WaitForOpenCallAsync();

        await WriteLineAsync(tunnelPair.ServerWriter, "220 FTP Server Ready\r\n");
        Assert.Equal("220 FTP Server Ready", await ReadLineAsync(clientStream));

        await WriteLineAsync(clientStream, $"USER {sessionUser}\r\n");
        Assert.Equal("331 Password required.", await ReadLineAsync(clientStream));

        await WriteLineAsync(clientStream, $"PASS {sessionPass}\r\n");
        Assert.Equal("USER real-user", await ReadLineAsync(tunnelPair.ServerReader));
        await WriteLineAsync(tunnelPair.ServerWriter, "331 Password required.\r\n");
        Assert.Equal("PASS real-pass", await ReadLineAsync(tunnelPair.ServerReader));

        var reused = _endpoint.PrepareSession("real-user", "real-pass");
        Assert.Equal((sessionUser, sessionPass), reused);

        await WriteLineAsync(tunnelPair.ServerWriter, "230 Login successful.\r\n");
        Assert.Equal("230 Login successful.", await ReadLineAsync(clientStream));
    }

    [Fact]
    public void PrepareSession_AfterDispose_Throws()
    {
        _endpoint.Dispose();

        Assert.Throws<ObjectDisposedException>(() =>
            _endpoint.PrepareSession("real-user", "real-pass"));
    }

    // ── New Auth Tests ─────────────────────────────────────────────────

    [Fact]
    public async Task ValidToken_AuthenticatesSuccessfully()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, sessPass) = _endpoint.PrepareSession("realadmin", "realpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();

        var tunnelPair = await transport.WaitForOpenCallAsync();

        // Full auth flow
        await PerformClientAuthAsync(clientStream, sessUser, sessPass);

        // Post-auth: verify normal command proxying works
        await WriteLineAsync(clientStream, "PWD\r\n");
        var serverCmd = await ReadLineAsync(tunnelPair.ServerReader);
        Assert.Equal("PWD", serverCmd);
    }

    [Fact]
    public async Task InvalidToken_Returns530AndCloses()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        _endpoint.PrepareSession("realadmin", "realpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();

        await transport.WaitForOpenCallAsync();

        // Read 220 banner
        var banner = await ReadLineAsync(clientStream);
        Assert.StartsWith("220 ", banner);

        // Send wrong USER
        await WriteLineAsync(clientStream, "USER wronguser\r\n");
        var reply331 = await ReadLineAsync(clientStream);
        Assert.Equal("331 Password required.", reply331);

        // Send wrong PASS
        await WriteLineAsync(clientStream, "PASS wrongpass\r\n");
        var reply530 = await ReadLineAsync(clientStream);
        Assert.Equal("530 Login incorrect.", reply530);

        // Connection should be closed
        var buf = new byte[1];
        var read = await clientStream.ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, read);
    }

    [Fact]
    public async Task InvalidPassword_CorrectUser_Returns530()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        var (sessUser, _) = _endpoint.PrepareSession("realadmin", "realpass");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();

        await transport.WaitForOpenCallAsync();

        var banner = await ReadLineAsync(clientStream);
        Assert.StartsWith("220 ", banner);

        // Correct session user
        await WriteLineAsync(clientStream, $"USER {sessUser}\r\n");
        var reply331 = await ReadLineAsync(clientStream);
        Assert.Equal("331 Password required.", reply331);

        // Wrong password
        await WriteLineAsync(clientStream, "PASS wrongpassword\r\n");
        var reply530 = await ReadLineAsync(clientStream);
        Assert.Equal("530 Login incorrect.", reply530);

        var buf = new byte[1];
        var read = await clientStream.ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, read);
    }

    [Fact]
    public async Task NoSession_RejectsAllClients()
    {
        await using var transport = new AlgFakeTransport();
        _endpoint.AttachTransport(transport);
        // Do NOT call PrepareSession

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var clientStream = client.GetStream();

        await transport.WaitForOpenCallAsync();

        // Read 220 banner
        var banner = await ReadLineAsync(clientStream);
        Assert.StartsWith("220 ", banner);

        // Send USER — should still get 331 (server always asks for password)
        await WriteLineAsync(clientStream, "USER anything\r\n");
        var reply331 = await ReadLineAsync(clientStream);
        Assert.Equal("331 Password required.", reply331);

        // Send PASS — should get 530 (no session prepared, so no valid tokens)
        await WriteLineAsync(clientStream, "PASS anything\r\n");
        var reply530 = await ReadLineAsync(clientStream);
        Assert.Equal("530 Login incorrect.", reply530);

        // Connection should be closed
        var buf = new byte[1];
        var read = await clientStream.ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, read);
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    /// <summary>
    /// Performs the client-side auth preamble: read 220 banner, send session USER/PASS, read 230.
    /// Call after connecting and getting the TunnelPair.
    /// </summary>
    private static async Task PerformClientAuthAsync(Stream clientStream, string sessionUser, string sessionPass)
    {
        // Read 220 banner
        var banner = await ReadLineAsync(clientStream);
        Assert.StartsWith("220 ", banner);

        // Send session USER
        await WriteLineAsync(clientStream, $"USER {sessionUser}\r\n");
        var reply331 = await ReadLineAsync(clientStream);
        Assert.Equal("331 Password required.", reply331);

        // Send session PASS
        await WriteLineAsync(clientStream, $"PASS {sessionPass}\r\n");
        var reply230 = await ReadLineAsync(clientStream);
        Assert.Equal("230 Login successful.", reply230);
    }

    private static async Task WriteLineAsync(Stream stream, string line)
    {
        var bytes = Encoding.ASCII.GetBytes(line);
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    private sealed class ExactChunkAuthReader
    {
        private readonly Queue<int> _chunkLengths = new();

        public void Enqueue(int length) => _chunkLengths.Enqueue(length);

        public async ValueTask<int> ReadAsync(
            NetworkStream stream,
            Memory<byte> buffer,
            CancellationToken ct)
        {
            if (!_chunkLengths.TryDequeue(out var length))
                throw new InvalidOperationException("No auth read chunk was configured.");
            if (length > buffer.Length)
                throw new InvalidOperationException("Configured auth read chunk exceeds the production buffer.");

            await stream.ReadExactlyAsync(buffer[..length], ct);
            return length;
        }
    }

    private static async Task<string> ReadLineAsync(Stream stream)
    {
        var sb = new StringBuilder();
        var buf = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            if (read == 0) throw new Exception("Connection closed before line complete");
            var ch = (char)buf[0];
            if (ch == '\n')
            {
                var line = sb.ToString();
                if (line.EndsWith('\r'))
                    line = line.Substring(0, line.Length - 1);
                return line;
            }
            sb.Append(ch);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string description)
    {
        var timeout = Stopwatch.StartNew();
        while (!condition())
        {
            if (timeout.Elapsed >= TimeSpan.FromSeconds(5))
                throw new TimeoutException($"Timed out waiting for {description}.");

            await Task.Delay(10);
        }
    }

    private static void AssertPortReleased(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            var bindException = Record.Exception(listener.Start);
            Assert.Null(bindException);
        }
        finally
        {
            listener.Stop();
        }
    }

    // ── Test Tunnel Pair ────────────────────────────────────────────────

    /// <summary>
    /// Represents both ends of a fake tunnel: the "server" end the test controls,
    /// and the TunnelStream that FtpAlgEndpoint reads/writes.
    /// </summary>
    private sealed class TunnelPair : IDisposable
    {
        private readonly TcpClient _clientSide;
        private readonly TcpClient _serverSide;
        private int _disposed;

        /// <summary>Test writes here to simulate server output -> ALG reads from TunnelStream.Stream</summary>
        public Stream ServerWriter { get; }
        /// <summary>Test reads here to see what ALG forwarded -> ALG writes to TunnelStream.Stream</summary>
        public Stream ServerReader { get; }
        public Task AutoResponder { get; set; } = Task.CompletedTask;

        public TunnelPair(TcpClient clientSide, TcpClient serverSide)
        {
            _clientSide = clientSide;
            _serverSide = serverSide;
            ServerWriter = serverSide.GetStream();
            ServerReader = ServerWriter;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _serverSide.Dispose(); } catch { }
            try { _clientSide.Dispose(); } catch { }
        }
    }

    private sealed class WriteRecordingStream : Stream
    {
        private readonly Stream _inner;
        private readonly Action<string> _record;

        public WriteRecordingStream(Stream inner, Action<string> record)
        {
            _inner = inner;
            _record = record;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) =>
            _inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) =>
            _inner.Read(buffer, offset, count);
        public override Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count)
        {
            _record(Encoding.Latin1.GetString(buffer, offset, count));
            _inner.Write(buffer, offset, count);
        }

        public override Task WriteAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            _record(Encoding.Latin1.GetString(buffer, offset, count));
            return _inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _record(Encoding.Latin1.GetString(buffer.Span));
            return _inner.WriteAsync(buffer, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    // ── FakeTransport ───────────────────────────────────────────────────

    private sealed class AlgFakeTransport : ITunnelTransport, IAsyncDisposable
    {
        private readonly ConcurrentBag<TunnelPair> _pairs = new();
        private readonly object _ownershipGate = new();
        private readonly TaskCompletionSource<TunnelPair> _openCalled =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _forwardCalled =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposed;
        public bool OpenShouldThrow { get; init; }
        public bool ForwardWasCalled { get; private set; }
        public string? LastForwardRemoteHost { get; private set; }
        public uint LastForwardRemotePort { get; private set; }
        public bool CaptureControlWrites { get; init; }
        public ConcurrentQueue<string> ControlWrites { get; } = new();

        /// <summary>When true, the fake server auto-responds to USER with 331 and PASS with 230.</summary>
        public bool AutoRespondAuth { get; init; } = true;

        public Task<TunnelPair> WaitForOpenCallAsync() =>
            _openCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public Task WaitForForwardCallAsync() =>
            _forwardCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public Task<TunnelStream> OpenForwardStreamAsync(string remoteHost, uint remotePort, CancellationToken ct)
        {
            lock (_ownershipGate)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                if (OpenShouldThrow)
                    throw new InvalidOperationException("Simulated OpenForwardStreamAsync failure");

                TcpClient? clientSide = null;
                TcpClient? serverSide = null;
                var listener = new TcpListener(IPAddress.Loopback, 0);
                try
                {
                    listener.Start();
                    var listenerPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                    clientSide = new TcpClient();
                    clientSide.Connect(IPAddress.Loopback, listenerPort);
                    serverSide = listener.AcceptTcpClient();

                    var pair = new TunnelPair(clientSide, serverSide);
                    Stream controlStream = clientSide.GetStream();
                    if (CaptureControlWrites)
                    {
                        controlStream = new WriteRecordingStream(
                            controlStream,
                            value => ControlWrites.Enqueue(value));
                    }

                    var tunnelStream = TunnelStream.CreateForTest(
                        controlStream, Task.Delay(Timeout.Infinite, ct));

                    if (AutoRespondAuth)
                    {
                        // Send the banner and upstream auth replies from the fake server.
                        pair.AutoResponder = Task.Run(async () =>
                        {
                            try
                            {
                                await WriteLineAsync(pair.ServerWriter, "220 FTP Server Ready\r\n");
                                await AutoRespondToAuthAsync(pair.ServerWriter);
                            }
                            catch { /* test may close early */ }
                        });
                    }

                    _pairs.Add(pair);
                    _openCalled.TrySetResult(pair);
                    return Task.FromResult(tunnelStream);
                }
                catch
                {
                    serverSide?.Dispose();
                    clientSide?.Dispose();
                    throw;
                }
                finally
                {
                    listener.Stop();
                }
            }
        }

        private static async Task AutoRespondToAuthAsync(Stream serverStream)
        {
            // Read USER line from ALG
            var userLine = await ReadLineFromStreamAsync(serverStream);
            if (userLine != null && userLine.StartsWith("USER ", StringComparison.OrdinalIgnoreCase))
            {
                await WriteLineAsync(serverStream, "331 Password required.\r\n");
            }

            // Read PASS line from ALG
            var passLine = await ReadLineFromStreamAsync(serverStream);
            if (passLine != null && passLine.StartsWith("PASS ", StringComparison.OrdinalIgnoreCase))
            {
                await WriteLineAsync(serverStream, "230 Login successful.\r\n");
            }
        }

        private static async Task<string?> ReadLineFromStreamAsync(Stream stream)
        {
            var sb = new StringBuilder();
            var buf = new byte[1];
            while (true)
            {
                var read = await stream.ReadAsync(buf);
                if (read == 0) return null;
                var ch = (char)buf[0];
                if (ch == '\n')
                {
                    var line = sb.ToString();
                    if (line.EndsWith('\r'))
                        line = line.Substring(0, line.Length - 1);
                    return line;
                }
                sb.Append(ch);
            }
        }

        public Task ForwardConnectionAsync(Socket clientSocket, string remoteHost, uint remotePort,
            Func<CancellationToken, ValueTask>? onChannelReady, CancellationToken ct)
        {
            ForwardWasCalled = true;
            LastForwardRemoteHost = remoteHost;
            LastForwardRemotePort = remotePort;
            clientSocket.Close();
            _forwardCalled.TrySetResult();
            return Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            TunnelPair[] pairs;
            lock (_ownershipGate)
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                pairs = _pairs.ToArray();
            }

            foreach (var pair in pairs)
                pair.Dispose();

            foreach (var pair in pairs)
            {
                try { await pair.AutoResponder.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch { /* socket teardown is expected to end a pending responder */ }
            }
        }
    }
}
