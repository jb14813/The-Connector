namespace TheConnectorApp;

/// <summary>
/// Shared network constants — remote service ports and hostnames only.
/// Local tunnel ports are discovered dynamically after SSH connect (see TunnelPorts).
/// </summary>
internal static class NetworkConstants
{
    // CCS topology
    // Documentation-only address; set this to a host in your own environment.
    public const string CcsHost = "192.0.2.1";

    // Remote service ports
    public const int SshPort = 22;
    public const int RdpPort = 3389;
    // 2026-09-10 (v7.11.2): copy stations opened by direct VNC. Display :1,
    // the same station port the SSH tunnel's VNC forward uses (TunnelKindSpec).
    public const int VncPort = 5901;
    public const int HttpPort = 80;
    public const int RouterHttpsPort = 9443;


}
