namespace TheConnectorApp;

/// <summary>
/// Snapshot of all stable local endpoints for one connected tab. Carries the
/// SFCS local host alongside the port count so consumers can build the right
/// browser URL (http://{SfcsHost}/) without inferring it from a flat 127.0.0.1
/// + dynamic port. SfcsHost is the entry endpoint's bound address; the spec
/// guarantees the Http8080 endpoint shares the same host so SFCS frontend
/// follow-up traffic to :8080 lands on the same tab tunnel.
/// </summary>
internal sealed record TunnelPorts(
    uint VncPort,
    string SfcsHost,
    uint SfcsPort,
    uint Http8080Port,
    uint CcsSftpPort,
    uint CcsFtpPort);
