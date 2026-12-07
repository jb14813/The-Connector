// TheConnectorApp/TunnelKindSpec.cs
namespace TheConnectorApp;

internal enum EndpointType { FixedTcp, FtpAlg }

internal sealed record TunnelKindSpec(
    TunnelKind Kind,
    string RemoteHost,
    uint RemotePort,
    EndpointType Type)
{
    /// <summary>All endpoint kinds — 4 fixed-TCP listeners + 1 FTP ALG.</summary>
    public static IReadOnlyList<TunnelKindSpec> All { get; } = new[]
    {
        new TunnelKindSpec(TunnelKind.Vnc,      "127.0.0.1",              5901,                            EndpointType.FixedTcp),
        new TunnelKindSpec(TunnelKind.Sfcs,     "127.0.0.1",  (uint)NetworkConstants.HttpPort,            EndpointType.FixedTcp),
        new TunnelKindSpec(TunnelKind.Http8080, "127.0.0.1",              8080,                            EndpointType.FixedTcp),
        new TunnelKindSpec(TunnelKind.CcsSftp,  NetworkConstants.CcsHost, (uint)NetworkConstants.SshPort, EndpointType.FixedTcp),
        new TunnelKindSpec(TunnelKind.CcsFtp,   NetworkConstants.CcsHost, 21,                              EndpointType.FtpAlg),
    };
}
