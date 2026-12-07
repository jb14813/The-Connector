using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp;
using Xunit;

namespace TheConnectorApp.Tests;

[Collection("PortBinding")]
public class PortManagerTests
{
    [Fact]
    public void CreateLease_ReturnsLeaseWithFiveEndpoints()
    {
        var pm = new PortManager();
        using var lease = pm.CreateLease();
        Assert.Equal(5, lease.Endpoints.Count);
        Assert.Contains(lease.Endpoints, e => e.Kind == TunnelKind.Vnc);
        Assert.Contains(lease.Endpoints, e => e.Kind == TunnelKind.Sfcs);
        Assert.Contains(lease.Endpoints, e => e.Kind == TunnelKind.Http8080);
        Assert.Contains(lease.Endpoints, e => e.Kind == TunnelKind.CcsSftp);
        Assert.Contains(lease.Endpoints, e => e.Kind == TunnelKind.CcsFtp);
    }

    [Fact]
    public void CreateLease_CcsFtpEndpoint_IsFtpAlgEndpoint()
    {
        var pm = new PortManager();
        using var lease = pm.CreateLease();
        var ccsFtp = lease.Endpoints.Single(e => e.Kind == TunnelKind.CcsFtp);
        Assert.IsType<FtpAlgEndpoint>(ccsFtp);
    }

    [Fact]
    public void CreateLease_NonCcsFtpEndpoints_AreTunnelEndpoint()
    {
        var pm = new PortManager();
        using var lease = pm.CreateLease();
        var fixedTcp = lease.Endpoints.Where(e => e.Kind != TunnelKind.CcsFtp).ToList();
        Assert.Equal(4, fixedTcp.Count);
        foreach (var ep in fixedTcp)
            Assert.IsType<TunnelEndpoint>(ep);
    }

    [Fact]
    public void CreateLease_DynamicEndpointStartFailure_DisposesEveryRetryInstance()
    {
        var created = new List<StartFailingEndpoint>();
        var pm = new PortManager(spec =>
        {
            var endpoint = new StartFailingEndpoint(spec.Kind);
            created.Add(endpoint);
            return endpoint;
        });

        var error = Assert.Throws<InvalidOperationException>(() => pm.CreateLease());

        Assert.Equal("Injected endpoint start failure.", error.Message);
        Assert.Equal(3, created.Count);
        Assert.All(created, endpoint => Assert.Equal(1, endpoint.DisposeCalls));
    }

    // The pre-v6.6.0 "all ports ephemeral" invariant was rewritten in
    // SfcsAliasTests.NonSfcsDynamic_PortsRemainEphemeral (T5) — SFCS endpoints
    // are now intentionally fixed at port 80 / 8080 per the SFCS multi-tab
    // alias plan, so the old wholesale-ephemeral assertion is no longer
    // correct. The replacement narrows the assertion to the kinds that
    // legitimately stay ephemeral (Vnc, CcsSftp, CcsFtp).

    [Fact]
    public void CreateLease_EndpointKeysAreUnique()
    {
        // Endpoint identity is (LocalHost, LocalPort), not LocalPort alone.
        // After the SFCS multi-tab alias work, two endpoints in the same
        // lease can intentionally share a port if they sit on different
        // alias hosts (today only SFCS uses 80 + 8080 on a per-tab alias,
        // but the ledger key is host-scoped to support that). This test
        // pins the (host, port) uniqueness invariant the new ledger needs.
        var pm = new PortManager();
        using var lease = pm.CreateLease();
        var keys = lease.Endpoints
            .Select(e => (e.LocalHost, e.LocalPort))
            .ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
    }

    [Fact]
    public void CreateLease_TwoLeases_NoEndpointKeyCollisions()
    {
        // Two leases must not share any (LocalHost, LocalPort). They are
        // EXPECTED to share LocalPort 80 / 8080 once SFCS aliasing lands
        // (Task 3) — the alias differentiator is what keeps them distinct.
        // Asserting on full keys means this test stays meaningful before
        // and after the alias allocator becomes real.
        var pm = new PortManager();
        using var lease1 = pm.CreateLease();
        using var lease2 = pm.CreateLease();
        var keys1 = lease1.Endpoints
            .Select(e => (e.LocalHost, e.LocalPort))
            .ToHashSet();
        var keys2 = lease2.Endpoints
            .Select(e => (e.LocalHost, e.LocalPort))
            .ToHashSet();
        Assert.Empty(keys1.Intersect(keys2));
    }

    [Fact]
    public void StablePorts_AllFiveNonZero()
    {
        var pm = new PortManager();
        using var lease = pm.CreateLease();
        var ports = lease.StablePorts;
        Assert.NotEqual(0u, ports.VncPort);
        Assert.NotEqual(0u, ports.SfcsPort);
        Assert.NotEqual(0u, ports.Http8080Port);
        Assert.NotEqual(0u, ports.CcsSftpPort);
        Assert.NotEqual(0u, ports.CcsFtpPort);
    }

    [Fact]
    public void SetTabSlug_PropagatesToEveryEndpointAndCanClear()
    {
        var pm = new PortManager();
        using var lease = pm.CreateLease();

        lease.SetTabSlug("tab-alpha");

        var fixedTcpEndpoints = lease.Endpoints.OfType<TunnelEndpoint>().ToArray();
        var ftpEndpoint = Assert.Single(lease.Endpoints.OfType<FtpAlgEndpoint>());
        Assert.Equal(4, fixedTcpEndpoints.Length);
        Assert.All(fixedTcpEndpoints, endpoint => Assert.Equal("tab-alpha", endpoint.TabSlug));
        Assert.Equal("tab-alpha", ftpEndpoint.TabSlug);

        lease.SetTabSlug(null);

        Assert.All(fixedTcpEndpoints, endpoint => Assert.Null(endpoint.TabSlug));
        Assert.Null(ftpEndpoint.TabSlug);
    }

    [Fact]
    public void Dispose_ReleasesPortsForReuse()
    {
        var pm = new PortManager();
        var lease = pm.CreateLease();
        var releasedEndpoints = lease.Endpoints
            .Select(endpoint => (Address: IPAddress.Parse(endpoint.LocalHost), Port: checked((int)endpoint.LocalPort)))
            .ToArray();
        lease.Dispose();

        var rebound = new List<TcpListener>();
        try
        {
            foreach (var endpoint in releasedEndpoints)
            {
                var listener = new TcpListener(endpoint.Address, endpoint.Port);
                listener.Server.ExclusiveAddressUse = true;
                rebound.Add(listener);
                listener.Start();
            }

            Assert.Equal(releasedEndpoints.Length, rebound.Count);
        }
        finally
        {
            foreach (var listener in rebound)
            {
                listener.Stop();
            }
        }
    }

    [Fact]
    public void Dispose_CalledRepeatedly_DisposesOwnedEndpointsOnce()
    {
        var endpoints = new List<IStableEndpoint>
        {
            new CountingEndpoint(TunnelKind.Sfcs, "127.64.42.1", 80),
            new CountingEndpoint(TunnelKind.Http8080, "127.64.42.1", 8080),
            new CountingEndpoint(TunnelKind.Vnc, "127.0.0.1", 5901),
            new CountingEndpoint(TunnelKind.CcsSftp, "127.0.0.1", 2201),
            new CountingEndpoint(TunnelKind.CcsFtp, "127.0.0.1", 2101)
        };
        using var lease = new TunnelEndpointLease(new PortManager(), endpoints);

        lease.Dispose();
        lease.Dispose();

        Assert.All(endpoints.Cast<CountingEndpoint>(), endpoint => Assert.Equal(1, endpoint.DisposeCalls));
    }

    [Fact(Timeout = 30_000)]
    public async Task AttachDetach_CyclesRouteOnlyWhileTransportAttached()
    {
        var pm = new PortManager();
        using var lease = pm.CreateLease();
        var transport = new RecordingTransport();

        lease.AttachTransport(transport);
        await ConnectToEveryEndpointAsync(lease, transport, assertRouting: true);
        await transport.WaitForCallCountAsync(5);

        lease.DetachTransport();
        await ConnectToEveryEndpointAsync(lease, transport, assertRouting: false);
        Assert.Equal(5, transport.CallCount);

        lease.AttachTransport(transport);
        await ConnectToEveryEndpointAsync(lease, transport, assertRouting: true);
        await transport.WaitForCallCountAsync(10);

        Assert.Equal(10, transport.CallCount);
        lease.DetachTransport();
    }

    private static async Task ConnectToEveryEndpointAsync(
        TunnelEndpointLease lease,
        RecordingTransport transport,
        bool assertRouting)
    {
        var expectedByKind = new Dictionary<TunnelKind, string>
        {
            [TunnelKind.Vnc] = "127.0.0.1:5901",
            [TunnelKind.Sfcs] = "127.0.0.1:80",
            [TunnelKind.Http8080] = "127.0.0.1:8080",
            [TunnelKind.CcsSftp] = "10.0.0.11:22",
            [TunnelKind.CcsFtp] = "10.0.0.11:21"
        };

        foreach (var endpoint in lease.Endpoints)
        {
            var before = transport.CallCount;
            using var client = new TcpClient();
            using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await client.ConnectAsync(
                IPAddress.Parse(endpoint.LocalHost),
                checked((int)endpoint.LocalPort),
                connectCts.Token);

            var buffer = new byte[1];
            using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            Assert.Equal(0, await client.GetStream().ReadAsync(buffer, readCts.Token));

            if (assertRouting)
            {
                Assert.Equal(before + 1, transport.CallCount);
                Assert.Equal(expectedByKind[endpoint.Kind], transport.Calls[^1]);
            }
            else
            {
                Assert.Equal(before, transport.CallCount);
            }
        }
    }

    private sealed class RecordingTransport : ITunnelTransport
    {
        private readonly ConcurrentQueue<string> _calls = new();

        public int CallCount => _calls.Count;
        public string[] Calls => _calls.ToArray();

        public Task<TunnelStream> OpenForwardStreamAsync(string remoteHost, uint remotePort, CancellationToken ct)
        {
            Record(remoteHost, remotePort);
            return Task.FromException<TunnelStream>(new IOException("Stop the test FTP control session after routing is observed."));
        }

        public Task ForwardConnectionAsync(System.Net.Sockets.Socket clientSocket, string remoteHost, uint remotePort,
            Func<CancellationToken, ValueTask>? onChannelReady, CancellationToken ct)
        {
            Record(remoteHost, remotePort);
            return Task.CompletedTask;
        }

        public async Task WaitForCallCountAsync(int expected)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (CallCount < expected)
            {
                await Task.Delay(10, timeout.Token);
            }
        }

        private void Record(string remoteHost, uint remotePort) =>
            _calls.Enqueue($"{remoteHost}:{remotePort}");
    }

    private sealed class StartFailingEndpoint(TunnelKind kind) : IStableEndpoint
    {
        public TunnelKind Kind { get; } = kind;
        public string LocalHost => "127.0.0.1";
        public uint LocalPort => 0;
        public int DisposeCalls { get; private set; }

        public void Start() => throw new InvalidOperationException("Injected endpoint start failure.");
        public void AttachTransport(ITunnelTransport transport) { }
        public void DetachTransport() { }
        public void Dispose() => DisposeCalls++;
    }

    private sealed class CountingEndpoint(TunnelKind kind, string localHost, uint localPort) : IStableEndpoint
    {
        public TunnelKind Kind { get; } = kind;
        public string LocalHost { get; } = localHost;
        public uint LocalPort { get; } = localPort;
        public int DisposeCalls { get; private set; }

        public void Start() { }
        public void AttachTransport(ITunnelTransport transport) { }
        public void DetachTransport() { }
        public void Dispose() => DisposeCalls++;
    }
}
