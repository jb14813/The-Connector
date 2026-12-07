using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using TheConnectorApp;
using Xunit;

namespace TheConnectorApp.Tests;

/// <summary>
/// Regression coverage for the SFCS multi-tab loopback alias contract.
/// Each tab owns fixed ports 80 and 8080 on its own 127.64.x.y address,
/// while non-SFCS endpoints remain ephemeral on 127.0.0.1.
/// </summary>
[Collection("PortBinding")]
public class SfcsAliasTests
{
    // ── T1 ───────────────────────────────────────────────────────────
    // Catches a regression where the SFCS entry endpoint slips back to an
    // OS-assigned port — the SFCS frontend would then look for content at
    // :8080 of the random page-host, missing the tunnel.
    [Fact]
    public void Sfcs_LocalPort_IsHttpDefault()
    {
        var pm = new PortManager();
        using var lease = pm.CreateLease();

        // Single SFCS endpoint per lease — the entry channel that the browser
        // hits at http://{alias}/.
        var sfcs = lease.Endpoints.Single(e => e.Kind == TunnelKind.Sfcs);

        // Plan §"Detailed Code Plan" 4: SFCS entry binds local port 80.
        Assert.Equal(80u, sfcs.LocalPort);
    }

    // ── T2 ───────────────────────────────────────────────────────────
    // Catches a regression where the SFCS content channel slides off the
    // fixed :8080 the browser-hosted frontend hits after the page loads.
    [Fact]
    public void Http8080_LocalPort_IsFixed()
    {
        var pm = new PortManager();
        using var lease = pm.CreateLease();

        var http = lease.Endpoints.Single(e => e.Kind == TunnelKind.Http8080);

        // Plan §"Detailed Code Plan" 4: SFCS content binds local port 8080.
        Assert.Equal(8080u, http.LocalPort);
    }

    // ── T3 ───────────────────────────────────────────────────────────
    // Catches a regression where SFCS and Http8080 land on different alias
    // hosts (which would split the per-tab origin and break content traffic
    // routing) or fall back to flat 127.0.0.1 (which would re-introduce the
    // single-tab-only behavior the plan eliminates).
    [Fact]
    public void Sfcs_And_Http8080_ShareLocalHost_AndAreLoopbackAlias()
    {
        var pm = new PortManager();
        using var lease = pm.CreateLease();

        var sfcs = lease.Endpoints.Single(e => e.Kind == TunnelKind.Sfcs);
        var http = lease.Endpoints.Single(e => e.Kind == TunnelKind.Http8080);

        // Same host: SFCS frontend derives content URL from page origin.
        Assert.Equal(sfcs.LocalHost, http.LocalHost);

        // Not flat loopback: alias must be a 127.64.x.y address so two tabs
        // can each own port 80 + 8080 simultaneously without colliding.
        Assert.NotEqual("127.0.0.1", sfcs.LocalHost);

        // Inside the configured 127.64.0.0/16 alias range — narrows the
        // assertion beyond "not 127.0.0.1" so accidentally falling onto
        // some other 127.x address is also caught.
        var bytes = IPAddress.Parse(sfcs.LocalHost).GetAddressBytes();
        Assert.Equal(127, bytes[0]);
        Assert.Equal(64, bytes[1]);
    }

    // ── T4 ───────────────────────────────────────────────────────────
    // Catches a regression where TunnelPorts.SfcsHost loses its derivation
    // from the bound SFCS endpoint — UI / launchers would then send the
    // user to the wrong origin even if the listeners were correct.
    [Fact]
    public void StablePorts_SfcsUsesAliasAndFixedPorts()
    {
        var pm = new PortManager();
        using var lease = pm.CreateLease();

        var ports = lease.StablePorts;

        // Host present and parseable as an IP literal.
        Assert.False(string.IsNullOrEmpty(ports.SfcsHost));
        Assert.True(IPAddress.TryParse(ports.SfcsHost, out var parsed));
        Assert.NotNull(parsed);

        // Inside 127.64.0.0/16 alias range, not flat 127.0.0.1.
        Assert.NotEqual("127.0.0.1", ports.SfcsHost);
        var bytes = parsed!.GetAddressBytes();
        Assert.Equal(127, bytes[0]);
        Assert.Equal(64, bytes[1]);

        // Fixed ports drive the URL shape the browser/SFCS frontend expects.
        Assert.Equal(80u, ports.SfcsPort);
        Assert.Equal(8080u, ports.Http8080Port);
    }

    // ── T5 ───────────────────────────────────────────────────────────
    // Catches a regression where the alias work accidentally promotes the
    // dynamic endpoints (VNC / CCS SFTP / FTP ALG) to fixed ports — those
    // must stay ephemeral on flat 127.0.0.1 so multiple tabs can host them
    // without an alias allocator.
    [Fact]
    public void NonSfcsDynamic_PortsRemainEphemeral()
    {
        var pm = new PortManager();
        using var lease = pm.CreateLease();

        // The three kinds the spec keeps dynamic: Vnc, CcsSftp, CcsFtp.
        var dynamicKinds = new[] { TunnelKind.Vnc, TunnelKind.CcsSftp, TunnelKind.CcsFtp };

        foreach (var kind in dynamicKinds)
        {
            var ep = lease.Endpoints.Single(e => e.Kind == kind);

            // Ephemeral range — same pre-existing invariant from PortManagerTests.
            Assert.InRange(ep.LocalPort, 49152u, 65535u);

            // Stays on flat loopback — alias is SFCS-only.
            Assert.Equal("127.0.0.1", ep.LocalHost);
        }
    }

    // ── T6 ───────────────────────────────────────────────────────────
    // Catches a regression where two leases share an alias — that would
    // collide on (host, port) and break the multi-tab guarantee. Also
    // catches a regression where SFCS / Http8080 stop being fixed at 80 /
    // 8080 once the alias allocator is wired.
    [Fact]
    public void TwoLeases_DifferentSfcsHosts_BothHavePort80And8080()
    {
        var pm = new PortManager();
        using var lease1 = pm.CreateLease();
        using var lease2 = pm.CreateLease();

        var ports1 = lease1.StablePorts;
        var ports2 = lease2.StablePorts;

        // Different aliases — one per tab.
        Assert.NotEqual(ports1.SfcsHost, ports2.SfcsHost);

        // Both leases legitimately own port 80 (entry) and port 8080
        // (content) because their LocalHost differs.
        Assert.Equal(80u, ports1.SfcsPort);
        Assert.Equal(80u, ports2.SfcsPort);
        Assert.Equal(8080u, ports1.Http8080Port);
        Assert.Equal(8080u, ports2.Http8080Port);

        // Full (LocalHost, LocalPort) keys must not collide — this is the
        // post-Task-3 ledger invariant the plan hardens.
        var keys1 = lease1.Endpoints
            .Select(e => (e.LocalHost, e.LocalPort))
            .ToHashSet();
        var keys2 = lease2.Endpoints
            .Select(e => (e.LocalHost, e.LocalPort))
            .ToHashSet();
        Assert.Empty(keys1.Intersect(keys2));
    }

    // ── T7 ───────────────────────────────────────────────────────────
    // Catches a regression where _leasedSfcsHosts accumulates phantom
    // entries on Dispose, exhausting the allocator and starving future
    // leases. The N+1 round-trip exercises both the dispose path and
    // re-allocation path.
    [Fact]
    public void Dispose_ReleasesSfcsAliasForFutureLease_NoLeak()
    {
        var pm = new PortManager();
        const int rounds = 10;

        // Loop create+dispose: each round must release the alias so the next
        // create can advance / reuse without a false collision.
        for (int i = 0; i < rounds; i++)
        {
            using var lease = pm.CreateLease();
            Assert.NotNull(lease);
            Assert.False(string.IsNullOrEmpty(lease.StablePorts.SfcsHost));
        }

        // Stronger variant: hold N leases concurrently, dispose them, then
        // create N+1 — proves the ledger empties cleanly under fan-out.
        var batch = new TunnelEndpointLease[rounds];
        for (int i = 0; i < rounds; i++)
            batch[i] = pm.CreateLease();
        for (int i = 0; i < rounds; i++)
            batch[i].Dispose();

        for (int i = 0; i < rounds + 1; i++)
        {
            using var lease = pm.CreateLease();
            Assert.NotNull(lease);
        }
    }

    // ── T8 ───────────────────────────────────────────────────────────
    // Catches a regression where same-tab reconnect (the lease was
    // disposed but the slug is unchanged) drifts onto a new alias — that
    // would break already-open SFCS browser windows pointed at the prior
    // 127.64.x.y, which the plan explicitly preserves.
    [Fact]
    public void CreateLease_SameTabSlug_PrefersPreviousSfcsAlias()
    {
        var pm = new PortManager();
        const string slug = "abc";

        string firstAlias;
        using (var first = pm.CreateLease(slug))
        {
            firstAlias = first.StablePorts.SfcsHost;
        }

        // Recreate with the same slug — preference must stick.
        using var second = pm.CreateLease(slug);
        Assert.Equal(firstAlias, second.StablePorts.SfcsHost);
    }

    // ── T9 ───────────────────────────────────────────────────────────
    // Catches a regression where a "concurrent duplicate" of the same slug
    // (two simultaneous tabs of the same aircraft) overwrites the slug's
    // remembered alias. The original tab should keep its sticky preference
    // even after a duplicate forces a different alias mid-flight.
    [Fact]
    public void CreateLease_SameTabSlugConcurrentDuplicate_GetsDifferentAlias_PreferenceUnchanged()
    {
        var pm = new PortManager();
        const string slug = "abc";

        var lease1 = pm.CreateLease(slug);
        var aliasA = lease1.StablePorts.SfcsHost;

        // lease2 created BEFORE lease1 disposes — must take a different
        // alias because aliasA is still actively bound.
        var lease2 = pm.CreateLease(slug);
        var aliasB = lease2.StablePorts.SfcsHost;
        Assert.NotEqual(aliasA, aliasB);

        // Endpoint keys must not collide either.
        var keys1 = lease1.Endpoints.Select(e => (e.LocalHost, e.LocalPort)).ToHashSet();
        var keys2 = lease2.Endpoints.Select(e => (e.LocalHost, e.LocalPort)).ToHashSet();
        Assert.Empty(keys1.Intersect(keys2));

        // Dispose the duplicate, leaving lease1 still holding aliasA.
        lease2.Dispose();
        // Now dispose the original — slug preference is for aliasA, not aliasB.
        lease1.Dispose();

        // Recreate with the same slug — the slug preference must still
        // point at aliasA. If the duplicate clobbered it, lease3 would
        // come up on aliasB and this assert would fire.
        using var lease3 = pm.CreateLease(slug);
        Assert.Equal(aliasA, lease3.StablePorts.SfcsHost);
    }

    // ── T13 (v6.6.0 SFCS multi-tab plan) ─────────────────────────────
    // Catches a regression where a future PortManager refactor binds the
    // SFCS entry endpoint and the Http8080 content endpoint on different
    // alias hosts. The browser-hosted SFCS frontend identifies content
    // traffic by page origin; mismatched hosts would silently route
    // content to a different tab. The invariant in
    // TunnelEndpointLease.StablePorts surfaces this at the FIRST read
    // (which is inside the lease constructor itself) instead of leaving
    // it as a delayed user-visible "SFCS sometimes broken" bug.
    [Fact]
    public void StablePorts_FailsFastWhenSfcsAndHttp8080HostsDiverge()
    {
        // Build two endpoints on DIFFERENT alias hosts but the correct fixed
        // ports (80 and 8080). The host-mismatch invariant must fire before
        // either of the port-equality invariants gets a chance to.
        var sfcs = new TunnelEndpoint(
            TunnelKind.Sfcs, remoteHost: "127.0.0.1", remotePort: 0,
            localAddress: IPAddress.Parse("127.64.99.1"), localPort: 80);
        var http = new TunnelEndpoint(
            TunnelKind.Http8080, remoteHost: "127.0.0.1", remotePort: 0,
            localAddress: IPAddress.Parse("127.64.99.2"), localPort: 8080);

        try
        {
            sfcs.Start();
            http.Start();

            var pm = new PortManager();
            Assert.Throws<InvalidOperationException>(() =>
                new TunnelEndpointLease(pm, new List<IStableEndpoint> { sfcs, http }));
        }
        finally
        {
            sfcs.Dispose();
            http.Dispose();
        }
    }

    // ── T14 (v6.6.0 SFCS multi-tab plan) ─────────────────────────────
    // Catches a regression where the SFCS entry endpoint drifts off the
    // fixed :80. The SFCS frontend builds relative URLs assuming a
    // default-port HTTP origin — a non-80 port silently corrupts those
    // URLs. The invariant guarantees this surfaces at lease creation
    // instead of as a runtime browser failure.
    [Fact]
    public void StablePorts_FailsFastWhenSfcsPortIsNot80()
    {
        // Same alias host so the host-mismatch invariant doesn't fire
        // first. SFCS bound to 81 (not 80); Http8080 correctly on 8080.
        var alias = IPAddress.Parse("127.64.99.3");
        var sfcs = new TunnelEndpoint(
            TunnelKind.Sfcs, remoteHost: "127.0.0.1", remotePort: 0,
            localAddress: alias, localPort: 81);
        var http = new TunnelEndpoint(
            TunnelKind.Http8080, remoteHost: "127.0.0.1", remotePort: 0,
            localAddress: alias, localPort: 8080);

        try
        {
            sfcs.Start();
            http.Start();

            var pm = new PortManager();
            Assert.Throws<InvalidOperationException>(() =>
                new TunnelEndpointLease(pm, new List<IStableEndpoint> { sfcs, http }));
        }
        finally
        {
            sfcs.Dispose();
            http.Dispose();
        }
    }

    // ── T15 (v6.6.0 SFCS multi-tab plan) ─────────────────────────────
    // Catches a regression where the Http8080 content endpoint drifts
    // off the fixed :8080. The browser-hosted SFCS code has a hard-coded
    // :8080 in its content-fetch URL, so any drift silently 404s every
    // tab's content traffic. Same fail-fast guarantee as T14.
    [Fact]
    public void StablePorts_FailsFastWhenHttp8080PortIsNot8080()
    {
        // Same alias host; SFCS correctly on 80; Http8080 on 8081 (wrong).
        var alias = IPAddress.Parse("127.64.99.4");
        var sfcs = new TunnelEndpoint(
            TunnelKind.Sfcs, remoteHost: "127.0.0.1", remotePort: 0,
            localAddress: alias, localPort: 80);
        var http = new TunnelEndpoint(
            TunnelKind.Http8080, remoteHost: "127.0.0.1", remotePort: 0,
            localAddress: alias, localPort: 8081);

        try
        {
            sfcs.Start();
            http.Start();

            var pm = new PortManager();
            Assert.Throws<InvalidOperationException>(() =>
                new TunnelEndpointLease(pm, new List<IStableEndpoint> { sfcs, http }));
        }
        finally
        {
            sfcs.Dispose();
            http.Dispose();
        }
    }

    // ── T10 ──────────────────────────────────────────────────────────
    // Catches a regression where the allocator hands out an alias whose
    // :80 bind would fail (e.g. another local app already owns it). The
    // allocator must skip and try the next candidate, not crash or loop
    // forever.
    [Fact]
    public void CreateLease_SkipsOccupiedSfcsAlias()
    {
        // An independent manager holds real listeners on the first available
        // alias. This also works while the installed app owns 127.64.0.1.
        // The second manager has no shared ledger and must detect the occupied
        // address through the OS bind, just as it would for another process.
        using var occupiedLease = new PortManager().CreateLease();
        var occupied = occupiedLease.StablePorts.SfcsHost;
        using var lease = new PortManager().CreateLease();

        Assert.NotEqual(occupied, lease.StablePorts.SfcsHost);
        var bytes = IPAddress.Parse(lease.StablePorts.SfcsHost).GetAddressBytes();
        Assert.Equal(127, bytes[0]);
        Assert.Equal(64, bytes[1]);
    }
}
