using System.Collections.Generic;
using TheConnectorApp.Services;

namespace TheConnectorApp;

/// <summary>
/// Per-tab owner of stable bound endpoints. Created atomically by PortManager.
/// Listeners are alive from creation until Dispose (tab close).
/// </summary>
internal sealed class TunnelEndpointLease : IDisposable
{
    private readonly PortManager _owner;
    private readonly List<IStableEndpoint> _endpoints;
    private string? _tabSlug;
    private bool _disposed;

    /// <summary>
    /// Endpoints must arrive already started (bound + accepting) from PortManager.CreateLease().
    /// </summary>
    internal TunnelEndpointLease(PortManager owner, List<IStableEndpoint> endpoints)
    {
        _owner = owner;
        _endpoints = endpoints;
        // Endpoints are already started — PortManager.CreateLease() binds and starts them atomically.
        // Gap #2: emit a single line showing the full port map so an operator can correlate
        // "SFCS can't connect on port 54322" with "what tab/aircraft owns 54322".
        // Tab slug is assigned later via SetTabSlug() — lease creation precedes tail selection.
        var ports = StablePorts;
        NetLog.Info(NetLogCategory.Tunnel, null, "lease.create", fields: new Dictionary<string, object?>
        {
            ["sfcs_host"] = ports.SfcsHost,
            ["vnc"] = (int)ports.VncPort,
            ["sfcs"] = (int)ports.SfcsPort,
            ["http8080"] = (int)ports.Http8080Port,
            ["ccs_sftp"] = (int)ports.CcsSftpPort,
            ["ccs_ftp"] = (int)ports.CcsFtpPort,
        });
    }

    public IReadOnlyList<IStableEndpoint> Endpoints => _endpoints;

    /// <summary>Stable port snapshot — all 5 stable ports, no zeros.</summary>
    public TunnelPorts StablePorts
    {
        get
        {
            // Pull host + port from the underlying endpoint list once each so
            // the invariant checks below and the final record both see the
            // same values (FindHost / FindPort are O(N) loops over endpoints).
            var sfcsHost = FindHost(TunnelKind.Sfcs);
            var http8080Host = FindHost(TunnelKind.Http8080);
            var sfcsPort = FindPort(TunnelKind.Sfcs);
            var http8080Port = FindPort(TunnelKind.Http8080);

            // ── SFCS routing invariants — fail fast ──────────────────────
            // These three checks protect against silent multi-tab routing
            // bugs that would otherwise show up as "SFCS opens but content
            // never loads" or "user A's SFCS shows user B's data". The SFCS
            // browser-hosted frontend identifies the content channel by
            // host alone (the page derives the :8080 follow-up traffic
            // from its own origin), so any deviation from
            //   sfcs.LocalHost == http8080.LocalHost && sfcsPort == 80 && http8080Port == 8080
            // routes the content channel to a different tab's listener or
            // breaks the URL contract the SFCS frontend depends on.
            //
            // Throwing at the FIRST StablePorts read surfaces the bug
            // immediately (TunnelEndpointLease's own constructor reads
            // StablePorts to emit the lease.create log) instead of leaving
            // it as a delayed, user-visible "SFCS sometimes broken" bug.

            // Invariant 1: SFCS entry and content endpoints must share a
            // LocalHost. A divergent host here means a future PortManager
            // refactor accidentally allocated two aliases for the same
            // tab — the user's browser would land on alias A:80 but its
            // content traffic on alias B:8080 wouldn't reach this tab.
            if (sfcsHost != http8080Host)
                throw new InvalidOperationException(
                    $"SFCS invariant violated: Sfcs LocalHost '{sfcsHost}' != Http8080 LocalHost '{http8080Host}' — multi-tab routing would be ambiguous.");

            // Invariant 2: SFCS entry must be on port 80. The SFCS frontend
            // is hard-coded to expect a default-port HTTP origin so it
            // can build correctly-shaped relative content URLs. A non-80
            // entry port silently breaks the URL contract.
            if (sfcsPort != 80)
                throw new InvalidOperationException(
                    $"SFCS invariant violated: Sfcs LocalPort is {sfcsPort}, must be 80.");

            // Invariant 3: SFCS content channel must be on port 8080. The
            // browser-hosted SFCS code reaches the content channel via a
            // hard-coded :8080 — drifting off this port would silently
            // 404 the content traffic on every tab.
            if (http8080Port != 8080)
                throw new InvalidOperationException(
                    $"SFCS invariant violated: Http8080 LocalPort is {http8080Port}, must be 8080.");

            return new TunnelPorts(
                VncPort:      FindPort(TunnelKind.Vnc),
                // Derive SfcsHost from the actual SFCS endpoint's LocalHost so the
                // per-tab 127.64.x.y alias allocated by PortManager.AllocateSfcsAndHttpEndpoints
                // reaches LaunchSfcs / UI consumers. Falls back to flat loopback only
                // if no SFCS endpoint is present in the lease (defensive — every lease
                // is built with one). Used by T3 / T6 / T9 to assert the alias differs
                // per tab and lives inside the 127.64.0.0/16 range.
                SfcsHost:     sfcsHost ?? "127.0.0.1",
                SfcsPort:     sfcsPort,
                Http8080Port: http8080Port,
                CcsSftpPort:  FindPort(TunnelKind.CcsSftp),
                CcsFtpPort:   FindPort(TunnelKind.CcsFtp));
        }
    }

    /// <summary>Distributes the tab slug to every endpoint so per-channel log
    /// records can be tagged with the owning tab.</summary>
    public void SetTabSlug(string? slug)
    {
        _tabSlug = slug;
        foreach (var ep in _endpoints)
        {
            if (ep is TunnelEndpoint te) te.TabSlug = slug;
            else if (ep is FtpAlgEndpoint alg) alg.TabSlug = slug;
        }
        var ports = StablePorts;
        NetLog.Info(NetLogCategory.Tunnel, slug, "lease.tagged", fields: new Dictionary<string, object?>
        {
            ["sfcs_host"] = ports.SfcsHost,
            ["vnc"] = (int)ports.VncPort,
            ["sfcs"] = (int)ports.SfcsPort,
            ["http8080"] = (int)ports.Http8080Port,
            ["ccs_sftp"] = (int)ports.CcsSftpPort,
            ["ccs_ftp"] = (int)ports.CcsFtpPort,
        });
    }

    public void AttachTransport(ITunnelTransport transport)
    {
        foreach (var ep in _endpoints)
            ep.AttachTransport(transport);
        NetLog.Info(NetLogCategory.Tunnel, _tabSlug, "transport.attach");
    }

    public void DetachTransport()
    {
        foreach (var ep in _endpoints)
            ep.DetachTransport();
        NetLog.Info(NetLogCategory.Tunnel, _tabSlug, "transport.detach");
    }

    private uint FindPort(TunnelKind kind)
    {
        foreach (var ep in _endpoints)
            if (ep.Kind == kind) return ep.LocalPort;
        return 0;
    }

    /// <summary>Looks up the bound LocalHost for the given kind. Returns null
    /// when the lease has no endpoint of that kind so callers can pick a
    /// sensible fallback. Used by StablePorts.SfcsHost to surface the per-tab
    /// alias to launchers / UI.</summary>
    private string? FindHost(TunnelKind kind)
    {
        foreach (var ep in _endpoints)
            if (ep.Kind == kind) return ep.LocalHost;
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Release ports BEFORE disposing endpoints. TcpListener.LocalEndpoint.Port
        // returns 0 after Stop(), so ReleaseLease must read ports while listeners
        // are still alive. Otherwise the PortManager ledger accumulates phantom
        // entries that can cause false port-collision failures.
        _owner.ReleaseLease(this);
        foreach (var ep in _endpoints)
            ep.Dispose();
        NetLog.Info(NetLogCategory.Tunnel, _tabSlug, "lease.dispose");
    }
}
