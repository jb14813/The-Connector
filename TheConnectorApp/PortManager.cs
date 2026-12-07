using System.Net;
using System.Net.Sockets;

namespace TheConnectorApp;

/// <summary>
/// App-scoped singleton. Atomic lease factory + cross-tab uniqueness ledger.
///
/// v6.6.0 (task 3) — the ledger is keyed on (host, port) tuples instead of
/// raw ports because two leases legitimately share LocalPort 80 / 8080 once
/// SFCS endpoints bind per-tab 127.64.x.y aliases. Two simultaneous tabs of
/// the same aircraft each own their own (alias:80, alias:8080) pair without
/// colliding because the alias differentiates them.
/// </summary>
internal sealed class PortManager
{
    private readonly object _lock = new();
    // Endpoint identity is the full (host, port) tuple — see class summary.
    private readonly HashSet<LocalEndpointKey> _leasedEndpoints = new();
    // Track which 127.64.x.y aliases are currently in use so the SFCS allocator
    // skips them during concurrent-duplicate / multi-tab scenarios.
    private readonly HashSet<string> _leasedSfcsHosts = new();

    // Best-effort sticky-alias preferences per tab slug. Runtime-only: not
    // persisted across process restarts (per spec risk note — restart is its
    // own clean state). Lets a same-tab reconnect (lease disposed but slug
    // unchanged) prefer the previous alias so already-open SFCS browser
    // windows still resolve to the right tab.
    private readonly Dictionary<string, string> _sfcsHostBySlug = new();
    private readonly Func<TunnelKindSpec, IStableEndpoint> _createDynamicEndpoint;

    private const int MaxRetries = 3;

    // Hard cap on alias-allocation attempts per CreateLease. The /16 alias
    // range has 65,534 usable addresses; iterating all of them on every lease
    // creation would mask a real fault. Past 1024 occupied aliases something
    // else is fundamentally wrong with the box (test harness leak, kernel
    // exhaustion, etc.) and throwing is the correct signal.
    private const int MaxAliasCandidates = 1024;

    public PortManager()
        : this(CreateDynamicEndpoint)
    {
    }

    internal PortManager(Func<TunnelKindSpec, IStableEndpoint> createDynamicEndpoint)
    {
        _createDynamicEndpoint = createDynamicEndpoint
            ?? throw new ArgumentNullException(nameof(createDynamicEndpoint));
    }

    private static IStableEndpoint CreateDynamicEndpoint(TunnelKindSpec spec)
    {
        return spec.Type == EndpointType.FtpAlg
            ? new FtpAlgEndpoint(spec.Kind, spec.RemoteHost, spec.RemotePort)
            : new TunnelEndpoint(spec.Kind, spec.RemoteHost, spec.RemotePort);
    }

    /// <summary>
    /// Composite ledger key for an endpoint binding. Endpoint identity is
    /// (LocalHost, LocalPort) once SFCS multi-tab aliasing is live —
    /// LocalPort alone is no longer unique because two tabs each own port
    /// 80 / 8080 on different alias hosts.
    /// </summary>
    internal readonly record struct LocalEndpointKey(string Host, uint Port);

    /// <summary>
    /// Creates a fully-bound lease with started listeners for all stable tunnel kinds.
    /// Atomic: binds real listeners inside this method. No discover-then-bind gap.
    /// On partial failure, disposes all endpoints and retries with a fresh set.
    /// </summary>
    /// <param name="tabSlug">
    /// Optional caller-stable identifier of the requesting tab. Drives the
    /// SFCS alias allocator's sticky-by-slug preference: when a tab disposes
    /// its lease and creates a new one with the same slug, the allocator
    /// prefers the previously-used alias (if still free). See
    /// AllocateSfcsAndHttpEndpoints + the preference-update block below.
    /// </param>
    public TunnelEndpointLease CreateLease(string? tabSlug = null)
    {
        for (int attempt = 0; attempt < MaxRetries; attempt++)
        {
            var endpoints = new List<IStableEndpoint>();
            // Tracks whether the SFCS alias has been added to the ledger yet
            // for THIS attempt — guards rollback so a partial-failure retry
            // doesn't leave a phantom alias in _leasedSfcsHosts.
            string? committedAlias = null;
            try
            {
                lock (_lock)
                {
                    // Allocate the SFCS alias + bind both fixed-port SFCS
                    // endpoints (alias:80 + alias:8080) FIRST. They drive the
                    // whole lease: if the allocator can't find any usable
                    // alias there's no point creating the dynamic endpoints.
                    var (alias, sfcsEp, httpEp) = AllocateSfcsAndHttpEndpoints(tabSlug);
                    endpoints.Add(sfcsEp);
                    endpoints.Add(httpEp);

                    // Build the dynamic endpoints (Vnc / CcsSftp / CcsFtp) on
                    // flat 127.0.0.1 with OS-assigned ports — same behavior
                    // as pre-v6.6.0 because the alias scheme is SFCS-only.
                    foreach (var spec in TunnelKindSpec.All)
                    {
                        // Skip the two SFCS kinds: already created by allocator.
                        if (spec.Kind == TunnelKind.Sfcs || spec.Kind == TunnelKind.Http8080) continue;

                        var ep = _createDynamicEndpoint(spec);
                        // Take ownership before Start so a bind/listen failure
                        // still reaches the attempt cleanup below.
                        endpoints.Add(ep);
                        ep.Start();

                        // Verify (host, port) uniqueness against other leases.
                        // Ephemeral 127.0.0.1 ports almost never collide, but
                        // we still check the ledger because the OS could in
                        // theory hand back the same port we just released.
                        var key = new LocalEndpointKey(ep.LocalHost, ep.LocalPort);
                        if (_leasedEndpoints.Contains(key))
                        {
                            throw new InvalidOperationException(
                                $"Endpoint key collision: {key.Host}:{key.Port} already leased.");
                        }
                    }

                    // Commit to ledger atomically: alias + every endpoint key.
                    // The alias is committed AFTER the dynamic endpoints
                    // succeed so a dynamic-endpoint failure rolls back cleanly
                    // (the catch block below frees the alias only when it was
                    // actually committed — see committedAlias guard).
                    _leasedSfcsHosts.Add(alias);
                    committedAlias = alias;
                    foreach (var ep in endpoints)
                        _leasedEndpoints.Add(new LocalEndpointKey(ep.LocalHost, ep.LocalPort));

                    // Sticky preference rules (spec §"Alias Lifetime and Stickiness"):
                    //   1. Same-slug reconnect → prefer the previous alias.
                    //   2. Concurrent-duplicate slug → second tab gets a
                    //      DIFFERENT alias because the original is leased; the
                    //      original tab's preference must NOT be clobbered.
                    //
                    // Pragmatic decision: never overwrite an existing
                    // preference. This satisfies rule #4 (concurrent-duplicate
                    // stability) strictly. The asymmetric cost is rule #5: if a
                    // slug's preferred alias becomes permanently externally-
                    // blocked, the allocator will keep trying it FIRST on
                    // every subsequent lease and falling through. The fall-
                    // through still works — it's just slightly wasteful.
                    // Distinguishing "preferred is leased by another tab"
                    // (don't overwrite) from "preferred is externally blocked"
                    // (should overwrite) requires more state than the simpler
                    // invariant gives, and the wasteful path is acceptable.
                    if (tabSlug is not null)
                    {
                        var existing = _sfcsHostBySlug.GetValueOrDefault(tabSlug);
                        // Only set the preference when:
                        //   (a) no preference exists for this slug yet, OR
                        //   (b) the existing preference equals what we just
                        //       allocated (so we're a no-op confirming it).
                        // If they differ we're in the concurrent-duplicate
                        // case (or the externally-blocked case) — leave the
                        // original preference alone so the original tab gets
                        // its preferred alias back when it reconnects.
                        if (existing is null || existing == alias)
                            _sfcsHostBySlug[tabSlug] = alias;
                    }
                }

                // Lease takes ownership of already-started endpoints.
                return new TunnelEndpointLease(this, endpoints);
            }
            catch
            {
                // Cleanup any partially created endpoints. Dispose silently —
                // the original exception is what we want to surface.
                foreach (var ep in endpoints)
                {
                    try { ep.Dispose(); } catch { }
                }
                // Roll back the alias commit only if we actually got that far.
                // Without this guard, a retry could double-release an alias
                // that was never committed in the first place.
                if (committedAlias is not null)
                {
                    lock (_lock)
                    {
                        _leasedSfcsHosts.Remove(committedAlias);
                        // Endpoint keys committed earlier in this attempt are
                        // also stale — strip them so a retry starts clean.
                        foreach (var ep in endpoints)
                            _leasedEndpoints.Remove(new LocalEndpointKey(ep.LocalHost, ep.LocalPort));
                    }
                }
                if (attempt == MaxRetries - 1)
                    throw;
            }
        }

        throw new InvalidOperationException("Failed to allocate ports after maximum retries.");
    }

    /// <summary>
    /// Picks an unused 127.64.x.y alias and binds (alias:80, alias:8080) for
    /// the SFCS entry + content channels. Caller MUST hold <see cref="_lock"/>.
    ///
    /// Iteration:
    ///   - If <paramref name="tabSlug"/> has a saved preference and that
    ///     preference is not currently leased, try it FIRST (sticky rule #2/#3).
    ///   - Otherwise walk 127.64.0.1 upward, skipping aliases already in
    ///     <see cref="_leasedSfcsHosts"/> (skip rule for concurrent duplicates).
    ///   - For each candidate, attempt to bind both endpoints; if either bind
    ///     throws SocketException (external listener, address-not-available,
    ///     etc.) dispose the partially-bound one and try the next candidate
    ///     (sticky rule #5: external listener blocking → fall back).
    ///
    /// Range bounds:
    ///   - First usable: 127.64.0.1 (skip 127.64.0.0 — network address).
    ///   - Last usable:  127.64.255.254 (skip 127.64.255.255 — broadcast).
    ///   The convention is borrowed from real /16 subnets; loopback semantics
    ///   make it academic but the convention keeps the iteration tidy.
    ///
    /// Hard cap: <see cref="MaxAliasCandidates"/> attempts before throwing.
    /// </summary>
    private (string alias, TunnelEndpoint sfcs, TunnelEndpoint http8080) AllocateSfcsAndHttpEndpoints(string? tabSlug)
    {
        // Step 1: try the sticky preference if it's eligible.
        if (tabSlug is not null
            && _sfcsHostBySlug.TryGetValue(tabSlug, out var preferred)
            && !_leasedSfcsHosts.Contains(preferred))
        {
            // Best-effort: preferred alias may STILL fail to bind (someone
            // else's listener showed up between leases). If it does, fall
            // through to the deterministic walk below.
            if (TryBindSfcsPair(preferred, out var sfcsEp, out var httpEp))
                return (preferred, sfcsEp!, httpEp!);
        }

        // Step 2: deterministic walk from 127.64.0.1 upward. Deterministic
        // ordering is what makes T10 (skip-occupied-alias) reproducible.
        int tried = 0;
        // Outer byte (third octet of 127.64.X.Y): 0..255.
        for (int x = 0; x <= 255; x++)
        {
            // Inner byte (fourth octet): 1..254 when x == 0 (skip .0.0
            // network address) and 0..254 when x == 255 (skip .255.255
            // broadcast address). For all other x, 0..255 inclusive.
            int yStart = (x == 0) ? 1 : 0;
            int yEnd   = (x == 255) ? 254 : 255;
            for (int y = yStart; y <= yEnd; y++)
            {
                // Build the candidate "127.64.x.y" literal.
                var candidate = $"127.64.{x}.{y}";

                // Skip aliases currently leased by another tab — this is the
                // mechanism that produces "concurrent duplicates get a
                // different alias" (T9) and "skip occupied aliases on
                // restart-style overlap" generally.
                if (_leasedSfcsHosts.Contains(candidate))
                {
                    tried++;
                    if (tried >= MaxAliasCandidates)
                        throw new InvalidOperationException(
                            $"SFCS alias allocator exhausted after {MaxAliasCandidates} candidates.");
                    continue;
                }

                // Attempt to bind alias:80 + alias:8080. On success, return.
                if (TryBindSfcsPair(candidate, out var sfcsEp, out var httpEp))
                    return (candidate, sfcsEp!, httpEp!);

                // Bind failed (e.g. external listener owns alias:80) — try
                // the next candidate. TryBindSfcsPair already disposed any
                // partially-bound endpoint for this candidate.
                tried++;
                if (tried >= MaxAliasCandidates)
                    throw new InvalidOperationException(
                        $"SFCS alias allocator exhausted after {MaxAliasCandidates} candidates.");
            }
        }

        // Walking the entire /16 without success means every loopback alias
        // is either leased here or externally bound — an environmental fault.
        throw new InvalidOperationException(
            "SFCS alias allocator exhausted entire 127.64.0.0/16 range without binding.");
    }

    /// <summary>
    /// Attempts to construct + Start a TunnelEndpoint pair on the given alias
    /// at fixed ports 80 (Sfcs entry) and 8080 (Http8080 content). Returns
    /// true on full success (both bound + started); on partial failure (one
    /// binds, the other doesn't) the already-bound one is disposed before
    /// returning false so no listener leaks. Caller MUST hold <see cref="_lock"/>.
    /// </summary>
    private static bool TryBindSfcsPair(string alias, out TunnelEndpoint? sfcs, out TunnelEndpoint? http8080)
    {
        sfcs = null;
        http8080 = null;
        // Look up the spec entries so RemoteHost / RemotePort stay sourced
        // from TunnelKindSpec.All instead of being duplicated here.
        var sfcsSpec = TunnelKindSpec.All.Single(s => s.Kind == TunnelKind.Sfcs);
        var httpSpec = TunnelKindSpec.All.Single(s => s.Kind == TunnelKind.Http8080);

        IPAddress aliasAddr;
        // Defensive: a malformed alias literal would crash deep in TcpListener;
        // parse up-front so the allocator can fall through to the next candidate.
        if (!IPAddress.TryParse(alias, out aliasAddr!))
            return false;

        try
        {
            // SFCS entry channel — local port 80 on the per-tab alias.
            sfcs = new TunnelEndpoint(
                TunnelKind.Sfcs,
                sfcsSpec.RemoteHost,
                sfcsSpec.RemotePort,
                aliasAddr,
                (int)NetworkConstants.HttpPort);
            sfcs.Start();
        }
        catch (SocketException)
        {
            // Either the alias itself is unbindable on this OS or :80 is
            // already taken. Either way, this candidate is unusable.
            try { sfcs?.Dispose(); } catch { }
            sfcs = null;
            return false;
        }

        try
        {
            // SFCS content channel — local port 8080 on the SAME alias so
            // the browser-hosted SFCS frontend's content URL stays origin-
            // relative to the entry page.
            http8080 = new TunnelEndpoint(
                TunnelKind.Http8080,
                httpSpec.RemoteHost,
                httpSpec.RemotePort,
                aliasAddr,
                8080);
            http8080.Start();
        }
        catch (SocketException)
        {
            // :80 bound fine but :8080 didn't — dispose the SFCS endpoint we
            // already opened so we don't leak a listener on retry.
            try { sfcs.Dispose(); } catch { }
            try { http8080?.Dispose(); } catch { }
            sfcs = null;
            http8080 = null;
            return false;
        }

        return true;
    }

    internal void ReleaseLease(TunnelEndpointLease lease)
    {
        lock (_lock)
        {
            // Find which alias this lease was using. The SFCS endpoint's
            // LocalHost is the alias; Http8080 shares it but we only need to
            // free it once. Walking endpoints (rather than tracking a separate
            // alias-per-lease field) keeps the lease state minimal.
            string? aliasToFree = null;
            foreach (var ep in lease.Endpoints)
            {
                if (ep.Kind == TunnelKind.Sfcs)
                {
                    aliasToFree = ep.LocalHost;
                    break;
                }
            }
            if (aliasToFree is not null)
                _leasedSfcsHosts.Remove(aliasToFree);

            // Free every (host, port) key — dynamic endpoints (Vnc / CcsSftp /
            // CcsFtp) and the two SFCS endpoints all live in the same ledger.
            foreach (var ep in lease.Endpoints)
                _leasedEndpoints.Remove(new LocalEndpointKey(ep.LocalHost, ep.LocalPort));

            // Sticky preference (_sfcsHostBySlug) is INTENTIONALLY not removed
            // here. The whole point of the sticky map is that a future
            // CreateLease(sameSlug) prefers the alias just freed; clearing it
            // on dispose would defeat that. Preferences die with the process.
        }
    }
}
