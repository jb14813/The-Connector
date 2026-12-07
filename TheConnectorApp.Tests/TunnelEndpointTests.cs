using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp;
using Xunit;

namespace TheConnectorApp.Tests;

public class TunnelEndpointTests : IDisposable
{
    private readonly TunnelEndpoint _endpoint;
    private readonly int _port;

    public TunnelEndpointTests()
    {
        _endpoint = new TunnelEndpoint(TunnelKind.Vnc, "127.0.0.1", 5901);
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
        // Should get 0 bytes (connection closed by server).
        // Use bounded timeout so a regression causes fast failure, not a runner hang.
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var read = await stream.ReadAsync(buffer, readCts.Token);
        Assert.Equal(0, read);
    }

    [Fact]
    public async Task Attached_ForwardsToTransport()
    {
        var transport = new FakeTransport();
        _endpoint.AttachTransport(transport);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);

        await transport.WaitForCallAsync();
        await AssertPeerClosedAsync(client);

        Assert.True(transport.WasCalled);
        Assert.Equal(1, transport.CallCount);
        Assert.Equal("127.0.0.1", transport.LastRemoteHost);
        Assert.Equal(5901u, transport.LastRemotePort);
    }

    [Fact]
    public async Task AttachTransport_ReplacementReceivesNewConnectionExactlyOnce()
    {
        var first = new FakeTransport();
        var replacement = new FakeTransport();
        _endpoint.AttachTransport(first);
        _endpoint.AttachTransport(replacement);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        await replacement.WaitForCallAsync();
        await AssertPeerClosedAsync(client);

        Assert.Equal(0, first.CallCount);
        Assert.Equal(1, replacement.CallCount);
    }

    [Fact(Timeout = 30_000)]
    public async Task Dispose_CancelsActiveForwardAndClosesClient()
    {
        var transport = new CancellationObservingTransport();
        _endpoint.AttachTransport(transport);

        using var client = new TcpClient();
        bool completionObserved = false;
        try
        {
            using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await client.ConnectAsync(IPAddress.Loopback, _port, connectCts.Token);
            await transport.WaitForEntryAsync();

            _endpoint.Dispose();

            await transport.WaitForCancellationAsync();
            Assert.True(transport.CapturedToken.IsCancellationRequested);
            await transport.WaitForCompletionAsync();
            completionObserved = true;
            await AssertPeerClosedAsync(client);
        }
        finally
        {
            try { _endpoint.Dispose(); }
            catch { /* preserve the primary assertion or timeout */ }
            transport.Release();
            if (!completionObserved)
            {
                try { await transport.WaitForCompletionAsync(); }
                catch { /* preserve the primary assertion or timeout */ }
            }
        }
    }

    [Fact]
    public async Task DetachTransport_SubsequentConnectionsClosedImmediately()
    {
        var transport = new FakeTransport();
        _endpoint.AttachTransport(transport);
        _endpoint.DetachTransport();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port);
        var stream = client.GetStream();
        var buffer = new byte[1];
        // Bounded timeout prevents runner hang if endpoint regresses
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var read = await stream.ReadAsync(buffer, readCts.Token);
        Assert.Equal(0, read);
    }

    [Fact]
    public void Port_ReturnsConfiguredPort()
    {
        Assert.Equal((uint)_port, _endpoint.LocalPort);
    }

    // Proves Task 2 wiring: localAddress + localPort flow through to the
    // TcpListener, and LocalHost / LocalPort are derived from the actual
    // bound endpoint (not literals). Task 3 will rely on this when allocating
    // 127.64.x.y aliases for SFCS endpoints.
    [Fact]
    public void TunnelEndpoint_BindsToProvidedLocalAddressAndPort()
    {
        // Pick an alias unlikely to clash with anything else on the test box.
        // Port 0 lets the OS pick — what we're really testing is that the
        // local address is honored, since binding 80 from a unit test is
        // unreliable (privileged on some hosts, occupied on others).
        var alias = IPAddress.Parse("127.64.99.99");
        TunnelEndpoint? endpoint = null;
        try
        {
            endpoint = new TunnelEndpoint(
                TunnelKind.Vnc, "127.0.0.1", 5901,
                localAddress: alias, localPort: 0);
            endpoint.Start();
            Assert.Equal("127.64.99.99", endpoint.LocalHost);
            // LocalPort is OS-assigned because we passed 0; just assert non-zero.
            Assert.NotEqual(0u, endpoint.LocalPort);
        }
        finally
        {
            endpoint?.Dispose();
        }
    }

    private sealed class FakeTransport : ITunnelTransport
    {
        private readonly TaskCompletionSource _called =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);
        public bool WasCalled => CallCount > 0;
        public string? LastRemoteHost { get; private set; }
        public uint LastRemotePort { get; private set; }
        public Task WaitForCallAsync() => _called.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public Task<TunnelStream> OpenForwardStreamAsync(string remoteHost, uint remotePort, CancellationToken ct)
        {
            throw new NotImplementedException("FakeTransport does not support OpenForwardStreamAsync");
        }

        public Task ForwardConnectionAsync(Socket clientSocket, string remoteHost, uint remotePort,
            Func<CancellationToken, ValueTask>? onChannelReady, CancellationToken ct)
        {
            Interlocked.Increment(ref _callCount);
            LastRemoteHost = remoteHost;
            LastRemotePort = remotePort;
            _called.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class CancellationObservingTransport : ITunnelTransport
    {
        private readonly TaskCompletionSource _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _canceled =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken CapturedToken { get; private set; }

        public Task WaitForEntryAsync() => _entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        public Task WaitForCancellationAsync() => _canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        public Task WaitForCompletionAsync() => _completed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        public void Release() => _release.TrySetResult();

        public Task<TunnelStream> OpenForwardStreamAsync(string remoteHost, uint remotePort, CancellationToken ct)
        {
            throw new NotImplementedException("CancellationObservingTransport does not support OpenForwardStreamAsync");
        }

        public async Task ForwardConnectionAsync(
            Socket clientSocket,
            string remoteHost,
            uint remotePort,
            Func<CancellationToken, ValueTask>? onChannelReady,
            CancellationToken ct)
        {
            CapturedToken = ct;
            _entered.TrySetResult();
            try
            {
                var cancellation = Task.Delay(Timeout.InfiniteTimeSpan, ct);
                var winner = await Task.WhenAny(cancellation, _release.Task);
                if (winner == cancellation)
                {
                    _canceled.TrySetResult();
                    await cancellation;
                }

                await _release.Task;
            }
            finally
            {
                _completed.TrySetResult();
            }
        }
    }

    private static async Task AssertPeerClosedAsync(TcpClient client)
    {
        var buffer = new byte[1];
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var read = await client.GetStream().ReadAsync(buffer, readCts.Token);
        Assert.Equal(0, read);
    }
}
