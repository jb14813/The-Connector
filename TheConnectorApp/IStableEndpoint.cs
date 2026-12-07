using System.Net.Sockets;

namespace TheConnectorApp;

/// <summary>
/// Shared interface for stable tunnel endpoints (TunnelEndpoint, FtpAlgEndpoint).
/// TunnelEndpointLease holds List&lt;IStableEndpoint&gt; and operates uniformly.
/// </summary>
internal interface IStableEndpoint : IDisposable
{
    TunnelKind Kind { get; }

    /// <summary>
    /// Local IP literal the listener is bound to (e.g. "127.0.0.1" for the
    /// default loopback, or a per-tab "127.64.x.y" alias once SFCS multi-tab
    /// aliasing lands in Task 2/3 of the v6.6.0 plan). Endpoint identity is
    /// (LocalHost, LocalPort), not LocalPort alone — two SFCS-bearing tabs
    /// will both legitimately bind LocalPort 80 on different alias hosts.
    /// </summary>
    string LocalHost { get; }

    uint LocalPort { get; }
    void Start();
    void AttachTransport(ITunnelTransport transport);
    void DetachTransport();
}
