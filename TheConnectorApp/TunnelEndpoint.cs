using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using TheConnectorApp.Services;

namespace TheConnectorApp;

/// <summary>
/// A single stable TCP listener/proxy for one tunnel kind.
/// Accepts connections and forwards them through ITunnelTransport.
/// Listener stays alive for the tab's lifetime — only the transport is swapped.
/// </summary>
internal sealed class TunnelEndpoint : IStableEndpoint
{
    private readonly TcpListener _listener;
    private readonly string _remoteHost;
    private readonly uint _remotePort;
    private readonly CancellationTokenSource _cts = new();
    private ITunnelTransport? _transport;
    private readonly object _transportLock = new();
    private int _disposed;

    public TunnelKind Kind { get; }

    /// <summary>Tab slug used to tag log records. Settable because the slug is
    /// only known after ConnectionContext binds tail+IP; endpoints are created
    /// upfront by PortManager.</summary>
    public string? TabSlug { get; set; }

    /// <summary>
    /// Creates a tunnel endpoint listener.
    /// </summary>
    /// <param name="kind">Endpoint kind (Vnc, Sfcs, Http8080, CcsSftp, ...).</param>
    /// <param name="remoteHost">Remote forwarding host on the SSH-side.</param>
    /// <param name="remotePort">Remote forwarding port on the SSH-side.</param>
    /// <param name="localAddress">
    /// Local interface to bind. Defaults to <see cref="IPAddress.Loopback"/>
    /// (127.0.0.1) when null — matches pre-v6.6.0 behavior for VNC / CCS-SFTP /
    /// CCS-FTP endpoints. SFCS endpoints (Task 3) pass a per-tab 127.64.x.y
    /// alias so two tabs can each own port 80 + 8080 without colliding.
    /// </param>
    /// <param name="localPort">
    /// Bind port. Defaults to 0 (OS-assigned) — matches pre-v6.6.0 behavior
    /// for dynamic endpoints. SFCS endpoints (Task 3) pass 80 / 8080 to lock
    /// the URL shape the browser-hosted SFCS frontend expects.
    /// </param>
    public TunnelEndpoint(
        TunnelKind kind,
        string remoteHost,
        uint remotePort,
        IPAddress? localAddress = null,
        int localPort = 0)
    {
        Kind = kind;
        _remoteHost = remoteHost;
        _remotePort = remotePort;
        // Default to flat loopback when caller didn't pick an alias — every
        // pre-v6.6.0 call site relies on this implicit binding.
        var bindAddress = localAddress ?? IPAddress.Loopback;
        // localPort 0 ⇒ OS-assigned ephemeral port (the dynamic-endpoint case);
        // a fixed value (80 / 8080) is the SFCS case and only succeeds because
        // the alias guarantees a unique (host, port) tuple per tab.
        _listener = new TcpListener(bindAddress, localPort);
    }

    /// <summary>Reads bound port from listener. Only valid after Start().</summary>
    public uint LocalPort => (uint)((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Reads bound IP literal from the listener. Only valid after
    /// Start() — the listener doesn't expose its endpoint until bind. SFCS
    /// endpoints report their per-tab 127.64.x.y alias here; dynamic endpoints
    /// report the default 127.0.0.1.</summary>
    public string LocalHost => ((IPEndPoint)_listener.LocalEndpoint).Address.ToString();

    public void Start()
    {
        _listener.Start();
        // Gap #1: the OS-assigned local port was previously not logged anywhere.
        // With stable endpoints this port is the only handle a user / operator
        // sees when something in the tunnel goes wrong, so it must land in the
        // traffic stream immediately after bind.
        // local_host is the per-tab alias for SFCS endpoints (Task 3); for
        // dynamic kinds it's flat 127.0.0.1. Logging both keeps the frame
        // useful when two tabs each own their own :80/:8080 alias pair.
        NetLog.Traffic(NetLogCategory.Tunnel, TabSlug, "bind", new Dictionary<string, object?>
        {
            ["kind"] = Kind.ToString(),
            ["local_host"] = LocalHost,
            ["local_port"] = (int)LocalPort,
            ["remote_host"] = _remoteHost,
            ["remote_port"] = (int)_remotePort,
        });
        _ = AcceptLoopAsync(_cts.Token);
    }

    public void AttachTransport(ITunnelTransport transport)
    {
        lock (_transportLock) { _transport = transport; }
    }

    public void DetachTransport()
    {
        lock (_transportLock) { _transport = null; }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                NetLog.Traffic(NetLogCategory.Tunnel, TabSlug, "accept", new Dictionary<string, object?>
                {
                    ["kind"] = Kind.ToString(),
                    ["local_host"] = LocalHost,
                    ["local_port"] = (int)LocalPort,
                    ["peer"] = client.Client.RemoteEndPoint?.ToString(),
                });
                _ = HandleClientAsync(client, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                NetLog.TrafficError(NetLogCategory.Tunnel, TabSlug, "accept.error", ex,
                    new Dictionary<string, object?>
                    {
                        ["kind"] = Kind.ToString(),
                        // local_host on errors too: spec §7 wants the alias in
                        // the log so an operator can map a failed bind / accept
                        // back to the owning tab without the lease ledger.
                        ["local_host"] = LocalHost,
                        ["local_port"] = (int)LocalPort,
                        ["remote_host"] = _remoteHost,
                        ["remote_port"] = (int)_remotePort,
                    });
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            ITunnelTransport? transport;
            lock (_transportLock) { transport = _transport; }

            if (transport is null)
            {
                // Detached: accept then close immediately. Log so an operator
                // chasing a "why did my FTP connection die instantly" can see
                // the lease was detached (tail change, disconnect, etc.).
                NetLog.Traffic(NetLogCategory.Tunnel, TabSlug, "detached.drop",
                    new Dictionary<string, object?>
                    {
                        ["kind"] = Kind.ToString(),
                        ["local_host"] = LocalHost,
                        ["local_port"] = (int)LocalPort,
                    });
                client.Close();
                return;
            }

            await transport.ForwardConnectionAsync(
                client.Client, _remoteHost, _remotePort, null, ct);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (IOException) { } // expected: peer disconnect
        catch (Exception ex)
        {
            NetLog.TrafficError(NetLogCategory.Tunnel, TabSlug, "client.error", ex,
                new Dictionary<string, object?>
                {
                    ["kind"] = Kind.ToString(),
                    // Same rationale as accept.error: error frames need the
                    // (local_host, local_port) tuple for cross-tab triage.
                    ["local_host"] = LocalHost,
                    ["local_port"] = (int)LocalPort,
                    ["remote_host"] = _remoteHost,
                    ["remote_port"] = (int)_remotePort,
                });
        }
        finally
        {
            try { client.Close(); } catch { }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
    }
}
